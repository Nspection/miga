package org.miga.android.update

import androidx.compose.ui.graphics.Color
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.File
import java.io.IOException

/**
 * MIGA-22 review regressions for the in-app update card:
 *  - the presentation controller (not arithmetic): slow DataStore read, failed/corrupt read,
 *    late mark, rejected/granted/unavailable reservation, visible frame remembered in memory
 *    after a failed write (no flicker, no write loop), competing show, continuation of an
 *    open show, key change, background return, exact 24 h boundary and clock rollback;
 *  - the store's error paths: read exceptions are returned as Failed (not thrown into a
 *    LaunchedEffect and not an empty history), write failures return false, CancellationException
 *    is never swallowed;
 *  - the Android-specific `.device.android` v2 palette for the card AND its actions;
 *  - the UI fixes testable on the JVM: shared confirmation texts incl. the active-tunnel
 *    warning, accessible close name/touch target, card → standard Updates screen confirm
 *    ordering and cached-artifact reuse rule.
 */
class UpdateNoticePresentationTest {
    private val now = 1_800_000_000_000L
    private val hour = 60 * 60 * 1000L
    private val day = 24 * hour

    private fun key(name: String) = "key-$name"

    private fun readController(lastShown: Long? = null): UpdateNoticeController =
        UpdateNoticeController().also { it.onStoredMarkRead(lastShown, now) }

    @Test
    fun nothingIsShownBeforeThePersistedMarkIsRead() {
        val c = UpdateNoticeController()
        assertFalse(c.readComplete)
        assertFalse("initial null must not admit a show", c.evaluate(key("a"), true, now))
        assertNull(c.visibleKey)
        assertNull(c.pendingKey)
        assertFalse("no frame confirmation while nothing was admitted", c.confirmFirstFrames(key("a"), true, now))
        // A slow DataStore read completes with "no mark": only now admission is allowed.
        c.onStoredMarkRead(null, now + 600)
        assertTrue(c.evaluate(key("a"), true, now + 600))
        assertEquals(key("a"), c.visibleKey)
    }

    @Test
    fun slowReadWithRecentMarkNeverAdmitsTheCardAndUsesTheExact24hBoundary() {
        val c = UpdateNoticeController()
        c.onStoredMarkRead(now - hour, now) // 1 h ago: not due
        assertFalse(c.evaluate(key("a"), true, now + 1_000))
        assertNull(c.pendingKey)
        assertFalse("23:59:59 is still snoozed", c.evaluate(key("a"), true, (now - hour) + day - 1))
        assertTrue("24:00:00 is due", c.evaluate(key("a"), true, (now - hour) + day))
        // A clock moved backwards never shortens the wait: the deadline is absolute UTC.
        val rolled = readController(now)
        assertFalse(rolled.evaluate(key("b"), true, now - 3 * hour))
        assertFalse(rolled.evaluate(key("b"), true, now + day - 1))
        assertTrue(rolled.evaluate(key("b"), true, now + day))
    }

    @Test
    fun failedReadIsNotAnEmptyHistoryAndBlocksAdmissionUntilASuccessfulRead() {
        val c = UpdateNoticeController()
        c.onStoredMarkRead(UpdateLastShownRead.Failed, now)
        assertFalse("a failed read is not a completed read", c.readComplete)
        repeat(20) { tick ->
            assertFalse("tick $tick admitted a card from a failed read", c.evaluate(key("a"), true, now + tick * 500L))
            assertNull(c.pendingKey)
            assertNull(c.visibleKey)
        }
        // A later successful read of "no mark" is the safe point where admission resumes.
        c.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 10_000)
        assertTrue(c.readComplete)
        assertTrue(c.evaluate(key("a"), true, now + 10_000))
        assertEquals(key("a"), c.pendingKey)

        // A failed read after a known recent mark does not erase that mark and does not
        // let a null/older re-read lower it.
        val known = readController(now - hour)
        assertFalse(known.evaluate(key("b"), true, now))
        known.onStoredMarkObserved(UpdateLastShownRead.Failed, now + 100)
        assertFalse(known.readComplete)
        assertFalse(known.evaluate(key("b"), true, now + 200))
        assertEquals(now - hour, known.lastShownUtcMillis)
        known.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 300)
        assertTrue(known.readComplete)
        assertEquals(now - hour, known.lastShownUtcMillis)
        assertFalse("missing file must not lower the known mark", known.evaluate(key("b"), true, now + 400))

        // An already open card continues through a later read failure (the visible card is
        // not hidden by an unreadable reminder store).
        val open = readController(null)
        assertTrue(open.evaluate(key("o"), true, now))
        assertTrue(open.confirmFirstFrames(key("o"), true, now))
        open.onReservationResult(key("o"), UpdateShownReservation.Granted, now)
        open.onStoredMarkObserved(UpdateLastShownRead.Failed, now + 100)
        assertFalse(open.readComplete)
        assertTrue(open.evaluate(key("o"), true, now + 200))
        assertEquals(key("o"), open.openKey)
    }

    @Test
    fun lateMarkCancelsPendingShowButNotAnAlreadyOpenCard() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        // A slow late observation: another instance showed the card a minute ago.
        c.onStoredMarkObserved(now - 60_000, now + 100)
        assertNull("late mark must cancel the pending show", c.pendingKey)
        assertNull(c.visibleKey)
        assertFalse(c.evaluate(key("a"), true, now + 200))

        // A normally opened card: the same late mark never hides it.
        val open = readController(null)
        assertTrue(open.evaluate(key("b"), true, now))
        assertTrue(open.confirmFirstFrames(key("b"), true, now))
        open.onReservationResult(key("b"), UpdateShownReservation.Granted, now)
        assertTrue(open.evaluate(key("b"), true, now + 1))
        open.onStoredMarkObserved(now - 60_000, now + 200)
        assertEquals(key("b"), open.openKey)
        assertTrue(open.evaluate(key("b"), true, now + 300))
    }

    @Test
    fun lateCompetingResultNeverWithdrawsAConfirmedShowOrLowersItsMark() {
        // Two frames were confirmed: the show is a fact and its instant is the in-memory mark
        // before any storage result. A late "another show won" outcome may only raise the
        // mark: it never lowers the later actual show and never hides a card whose frames
        // were already rendered (the card is closed only by dismiss/key change/eligibility).
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now + 50))
        assertEquals("confirmed frames are recorded synchronously", now + 50, c.lastShownUtcMillis)
        assertEquals(key("a"), c.openKey)
        assertNull(c.pendingKey)
        // Older competing mark: must not lower our later actual show.
        c.onReservationResult(key("a"), UpdateShownReservation.AlreadyShown(now - 1_000), now + 100)
        assertEquals(now + 50, c.lastShownUtcMillis)
        assertEquals(key("a"), c.openKey)
        assertTrue(c.evaluate(key("a"), true, now + 200))
        c.dismiss()
        assertNull(c.visibleKey)
        assertFalse(c.evaluate(key("a"), true, now + 50 + day - 1))
        assertTrue("after 24 h from the confirmed show a new admission is allowed",
            c.evaluate(key("a"), true, now + 50 + day))
        assertEquals(key("a"), c.pendingKey)

        // A genuinely NEWER persisted mark (clock rollback or another instance) is adopted,
        // but it still does not hide the already confirmed presentation.
        val newer = readController(null)
        assertTrue(newer.evaluate(key("b"), true, now))
        assertTrue(newer.confirmFirstFrames(key("b"), true, now))
        newer.onReservationResult(key("b"), UpdateShownReservation.AlreadyShown(now + 10_000), now + 100)
        assertEquals(now + 10_000, newer.lastShownUtcMillis)
        assertEquals(key("b"), newer.openKey)
        assertTrue(newer.evaluate(key("b"), true, now + 200))
        newer.dismiss()
        assertFalse(newer.evaluate(key("b"), true, now + 10_000 + day - 1))
        assertTrue(newer.evaluate(key("b"), true, now + 10_000 + day))
    }

    @Test
    fun unavailableReservationKeepsTheRenderedFrameInMemoryWithoutFlickerOrWriteLoop() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        // The write failed and no competing mark exists (stored value is null/old). The two
        // visible frames must still count: the same card stays open, and the following ticks
        // must NOT re-admit it (which previously caused flicker and a write attempt / 500 ms).
        c.onReservationResult(key("a"), UpdateShownReservation.Unavailable, now)
        assertEquals(key("a"), c.openKey)
        assertNull(c.pendingKey)
        assertEquals(key("a"), c.visibleKey)
        assertEquals(now, c.lastShownUtcMillis)
        for (tick in 1..20) {
            assertTrue("tick $tick hid the open card", c.evaluate(key("a"), true, now + tick * 500L))
            assertNull("tick $tick re-admitted the same offer", c.pendingKey)
            assertEquals(now, c.lastShownUtcMillis)
        }
        // Re-reading null or an old mark after the failed write must not lower the frame
        // remembered in memory, and must not lead to a new show after dismissal.
        c.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 10_500)
        c.onStoredMarkObserved(now - hour, now + 10_600)
        assertEquals(now, c.lastShownUtcMillis)
        assertTrue(c.evaluate(key("a"), true, now + 11_000))
        c.dismiss()
        assertNull(c.visibleKey)
        for (tick in 1..100) {
            assertFalse("dismissed card came back after $tick ticks", c.evaluate(key("a"), true, now + 11_000 + tick * 500L))
            assertNull(c.pendingKey)
        }
        assertFalse(c.evaluate(key("a"), true, now + day - 1))
        assertTrue("only the 24 h interval from the in-memory frame permits a new admission",
            c.evaluate(key("a"), true, now + day))
        assertEquals(key("a"), c.pendingKey)

        // A stale observation that arrived at the same time does not change the outcome.
        val racing = readController(null)
        assertTrue(racing.evaluate(key("r"), true, now))
        assertTrue(racing.confirmFirstFrames(key("r"), true, now))
        racing.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 10)
        racing.onReservationResult(key("r"), UpdateShownReservation.Unavailable, now)
        assertEquals(key("r"), racing.openKey)
        assertNull(racing.pendingKey)
        assertEquals(now, racing.lastShownUtcMillis)
    }

    @Test
    fun lateRejectedResultDoesNotEraseAConfirmedShowOrReopenAnything() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), UpdateShownReservation.Rejected, now + 100)
        // The show was confirmed by two real frames; a late storage rejection cannot undo it.
        assertEquals(now, c.lastShownUtcMillis)
        assertEquals(key("a"), c.openKey)
        assertTrue(c.evaluate(key("a"), true, now + 200))
        c.dismiss()
        assertNull(c.visibleKey)
        assertFalse(c.evaluate(key("a"), true, now + 500))
        assertNull(c.pendingKey)
        assertFalse(c.evaluate(key("a"), true, now + day - 1))
        assertTrue(c.evaluate(key("a"), true, now + day))
        assertEquals(key("a"), c.pendingKey)
    }

    @Test
    fun successfulReservationContinuesThroughTicksAndIsNotHiddenByItsOwnFreshMark() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        assertTrue(c.evaluate(key("a"), true, now + 500)) // still pending, due still true
        c.onReservationResult(key("a"), UpdateShownReservation.Granted, now)
        assertEquals(key("a"), c.openKey)
        assertNull(c.pendingKey)
        assertEquals(now, c.lastShownUtcMillis)
        // The next 500 ms tick: due=false because the first frame just wrote now, yet the
        // already-open card continues (the reviewed code hid shownOffer here).
        assertTrue(c.evaluate(key("a"), true, now + 500))
        assertTrue(c.evaluate(key("a"), true, now + day))
        assertEquals(key("a"), c.visibleKey)
        assertFalse("repeated confirmation callback cannot re-record", c.confirmFirstFrames(key("a"), true, now + 1_000))
        c.dismiss()
        assertNull(c.visibleKey)
        assertFalse(c.evaluate(key("a"), true, now + 60_000))
        assertTrue(c.evaluate(key("a"), true, now + day))
    }

    @Test
    fun lateOlderOrNullObservationNeverRollsBackAGrantedMarkNorDismissal() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), UpdateShownReservation.Granted, now)
        assertEquals(now, c.lastShownUtcMillis)
        // Reads started before the reservation (or a slow DataStore emission) return the
        // previous value: null or an older date. They must not lower the fresh write.
        c.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 600)
        assertEquals(now, c.lastShownUtcMillis)
        c.onStoredMarkObserved(UpdateLastShownRead.Known(now - day), now + 700)
        assertEquals(now, c.lastShownUtcMillis)
        assertTrue(c.evaluate(key("a"), true, now + 800))
        assertEquals(key("a"), c.openKey)

        c.dismiss()
        c.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 900)
        c.onStoredMarkObserved(UpdateLastShownRead.Known(now - 10_000), now + 1_000)
        assertEquals(now, c.lastShownUtcMillis)
        assertFalse("no repeated show after dismiss because of a stale/null read", c.evaluate(key("a"), true, now + 1_100))
        for (tick in 1..100) {
            assertFalse(c.evaluate(key("a"), true, now + 1_100 + tick * 500L))
        }
        assertFalse(c.evaluate(key("a"), true, now + day - 1))
        assertTrue(c.evaluate(key("a"), true, now + day))
        assertEquals(key("a"), c.pendingKey)

        // A genuinely newer observed mark still raises the anchor (a competing show).
        val newer = readController(null)
        assertTrue(newer.evaluate(key("n"), true, now))
        assertTrue(newer.confirmFirstFrames(key("n"), true, now))
        newer.onReservationResult(key("n"), UpdateShownReservation.Granted, now)
        assertTrue(newer.evaluate(key("n"), true, now + 100))
        newer.onStoredMarkObserved(UpdateLastShownRead.Known(now + 10_000), now + 10_000)
        assertEquals(now + 10_000, newer.lastShownUtcMillis)
        newer.dismiss()
        assertFalse(newer.evaluate(key("n"), true, now + 10_100))
        assertTrue(newer.evaluate(key("n"), true, now + 10_000 + day))
    }

    @Test
    fun keyChangeEndsTheOpenPresentationAndAdmissionNeedsItsOwnInterval() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), UpdateShownReservation.Granted, now)
        assertFalse("different offer key is not admitted within 24 h", c.evaluate(key("b"), true, now + 1))
        assertNull(c.openKey)
        assertNull(c.pendingKey)
        assertTrue("after 24 h the new key is admitted", c.evaluate(key("b"), true, now + day))
        assertEquals(key("b"), c.pendingKey)

        val premable = readController(null)
        assertTrue(premable.evaluate(key("x"), true, now))
        assertTrue(premable.evaluate(key("y"), true, now + 1))
        assertEquals(key("y"), premable.pendingKey)
        assertFalse(premable.confirmFirstFrames(key("x"), true, now + 2))
    }

    @Test
    fun returnFromBackgroundKeepsOpenPresentationAndLateMarkCancelsPendingShow() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), UpdateShownReservation.Granted, now)
        // Background: not eligible -> hidden, but the open presentation is retained.
        assertFalse(c.evaluate(key("a"), false, now + 100))
        assertEquals(key("a"), c.openKey)
        assertTrue(c.evaluate(key("a"), true, now + 200))
        assertEquals(now, c.lastShownUtcMillis)
        c.onStoredMarkObserved(now - 10_000, now + 300)
        assertTrue("an already-open card is not hidden by a re-read mark", c.evaluate(key("a"), true, now + 400))

        val pending = readController(null)
        assertTrue(pending.evaluate(key("p"), true, now))
        assertFalse(pending.evaluate(key("p"), false, now + 100)) // background hides it
        assertEquals(key("p"), pending.pendingKey)
        pending.onStoredMarkObserved(now - 5_000, now + 200)
        assertNull(pending.pendingKey)
        assertFalse(pending.evaluate(key("p"), true, now + 300))
    }

    @Test
    fun noticePaletteMatchesTheAcceptedV2AndroidMockupInBothThemes() {
        // CSS: .device.android light overrides --accent:#1674c5 and --select:#e6f3ff;
        // .device.dark (later in the cascade) --accent:#69baff --tint:#1a324a etc.
        val light = UpdateNoticePalette.colors(dark = false)
        assertEquals(Color(0xFFEAF4FF), light.tint)
        assertEquals(Color(0xFFC8DFF4), light.line)
        assertEquals(Color(0xFFE6F3FF), light.tile)
        assertEquals(Color(0xFF1674C5), light.accent)
        val dark = UpdateNoticePalette.colors(dark = true)
        assertEquals(Color(0xFF1A324A), dark.tint)
        assertEquals(Color(0xFF315578), dark.line)
        assertEquals(Color(0xFF203B53), dark.tile)
        assertEquals(Color(0xFF69BAFF), dark.accent)
    }

    @Test
    fun actionColorsMatchTheMockupAndDarkLaterHasEnoughContrast() {
        // The previous report only asserted tint/line/tile/glyph. These are the colours the
        // actual Button/TextButton composables receive from UpdateNoticePalette.actions().
        val light = UpdateNoticePalette.actions(dark = false)
        assertEquals(Color(0xFF1674C5), light.primaryBackground)
        assertEquals(Color(0xFFFFFFFF), light.primaryForeground)
        assertEquals(Color(0xFF0B62AC), light.primaryPressed)
        assertEquals(Color(0xFF1674C5), light.quietForeground)
        assertEquals(Color(0xFFE6F3FF), light.quietPressedBackground)
        val dark = UpdateNoticePalette.actions(dark = true)
        assertEquals(Color(0xFF69BAFF), dark.primaryBackground)
        assertEquals(Color(0xFF102237), dark.primaryForeground)
        assertEquals(Color(0xFF9ED5FF), dark.primaryPressed)
        assertEquals(Color(0xFF69BAFF), dark.quietForeground)
        assertEquals(Color(0xFF203B53), dark.quietPressedBackground)
        val darkSurface = UpdateNoticePalette.colors(dark = true).tint
        val lightSurface = UpdateNoticePalette.colors(dark = false).tint

        // The reported defect: dark "Позже" was #008CFF on #1A324A = 3.87:1. The accepted
        // v2 value gives 6.30:1; the dark primary/hover pair stays above 4.5:1 as well.
        assertTrue(contrast(dark.quietForeground, darkSurface) >= 4.5)
        assertTrue(contrast(dark.primaryForeground, dark.primaryBackground) >= 4.5)
        assertTrue(contrast(dark.primaryForeground, dark.primaryPressed) >= 4.5)
        assertTrue(contrast(dark.quietForeground, dark.quietPressedBackground) >= 4.5)
        // Android light values are the ones from .device.android (quiet accent #1674C5 on the
        // #EAF4FF tint is 4.35:1 in the accepted mockup; we do not silently replace it).
        assertTrue(contrast(light.quietForeground, lightSurface) >= 4.3)
        assertTrue(contrast(light.primaryForeground, light.primaryBackground) >= 4.5)
        assertTrue(contrast(light.quietForeground, light.quietPressedBackground) >= 4.0)
    }

    @Test
    fun cardAndSectionUseTheSameConfirmationIncludingActiveTunnelWarning() {
        assertEquals("Обновить MIGA до 1.4.11?", UpdateConfirmTexts.title("1.4.11"))
        val withoutTunnel = UpdateConfirmTexts.lines(23_525_421, tunnelActive = false, cached = false)
        assertTrue(withoutTunnel.first().startsWith("Файл "))
        assertTrue(withoutTunnel.first().endsWith("MIGA закроется на время установки."))
        assertFalse(withoutTunnel.contains(UpdateConfirmTexts.TUNNEL))
        assertEquals("Настройки, правила и списки сохранятся.", withoutTunnel.last())
        val activeTunnel = UpdateConfirmTexts.lines(23_525_421, tunnelActive = true, cached = false)
        assertTrue("active tunnel warning is required", activeTunnel.contains("Туннель отключится."))
        val cached = UpdateConfirmTexts.lines(23_525_421, tunnelActive = true, cached = true)
        assertEquals("Пакет уже скачан.", cached.first())
        assertTrue(cached.contains("Туннель отключится."))
        assertEquals("Установить", UpdateConfirmTexts.confirmLabel(cached = true))
        assertEquals("Скачать и установить", UpdateConfirmTexts.confirmLabel(cached = false))
        assertEquals("Отмена", UpdateConfirmTexts.CANCEL)
    }

    @Test
    fun closeActionHasAccessibleNameAndEnoughTouchArea() {
        assertEquals("Закрыть карточку обновления", UpdateNoticeTexts.CLOSE_LABEL)
        assertFalse(UpdateNoticeTexts.CLOSE_LABEL.contains("×"))
        assertTrue(UpdateNoticeDimensions.CLOSE_TOUCH_TARGET_DP >= 48)
        assertTrue(UpdateNoticeDimensions.CLOSE_TOUCH_TARGET_DP >= UpdateNoticeDimensions.ICON_TILE_DP)
        assertEquals(31, UpdateNoticeDimensions.ICON_TILE_DP)
        assertTrue("failed mark reads must be retried, not tight-looped",
            UpdateNoticeDimensions.READ_RETRY_DELAY_MILLIS >= 1_000L)
    }

    @Test
    fun confirmFromCardDismissesOpensStandardUpdatesThenForwardsTheSameOfferKey() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), UpdateShownReservation.Granted, now)
        val order = mutableListOf<String>()
        var forwarded: String? = null
        confirmUpdateFromCard(
            controller = c,
            offerKey = key("a"),
            consent = UpdateConsent.INSTALL_ONLY,
            onOpenUpdates = { order += "open-updates:visible=" + c.visibleKey },
            confirmDownload = { offer, consent ->
                order += "confirm-download"
                forwarded = offer
                assertEquals(UpdateConsent.INSTALL_ONLY, consent)
            },
        )
        assertEquals(listOf("open-updates:visible=null", "confirm-download"), order)
        assertEquals(key("a"), forwarded)
        assertNull(c.visibleKey)
        assertEquals(now, c.lastShownUtcMillis)
    }

    @Test
    fun cachedArtifactIsReusedOnlyWhenSizeAndHashMatch() {
        val directory = File(System.getProperty("user.dir"), "build/test-tmp/notice-cache-" + System.nanoTime())
        directory.mkdirs()
        try {
            val good = File(directory, "good.apk").apply { writeBytes(byteArrayOf(1, 2, 3, 4)) }
            val sha = "abcd".repeat(16)
            var hashCalls = 0
            assertTrue(UpdateCachedArtifact.matches(good, 4, sha) { hashCalls++; sha })
            assertEquals(1, hashCalls)
            hashCalls = 0
            assertFalse("a wrong size is not reused and is not even hashed",
                UpdateCachedArtifact.matches(good, 5, sha) { hashCalls++; sha })
            assertEquals(0, hashCalls)
            assertFalse("a wrong hash is not reused", UpdateCachedArtifact.matches(good, 4, sha) { "0000" })
            assertFalse(UpdateCachedArtifact.matches(File(directory, "missing.apk"), 4, sha) { sha })
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test
    fun markStoreReturnsReadFailureInsteadOfThrowingItIntoTheUi() = runBlocking {
        val failingRead = UpdateLastShownStore(
            readMark = { throw IOException("Unable to parse preferences proto.") },
            writeMark = { true },
        )
        assertEquals(UpdateLastShownRead.Failed, failingRead.read())

        // An unreadable history is not presented as "no mark": the controller blocks.
        val c = UpdateNoticeController()
        c.onStoredMarkRead(failingRead.read(), now)
        assertFalse(c.readComplete)
        assertFalse(c.evaluate(key("a"), true, now))

        val ok = UpdateLastShownStore(readMark = { now }, writeMark = { true })
        assertEquals(UpdateLastShownRead.Known(now), ok.read())
        val empty = UpdateLastShownStore(readMark = { null }, writeMark = { true })
        assertEquals(UpdateLastShownRead.Known(null), empty.read())
        val nonPositive = UpdateLastShownStore(readMark = { 0L }, writeMark = { true })
        assertEquals("zero/negative is not a usable mark", UpdateLastShownRead.Known(null), nonPositive.read())
    }

    @Test
    fun markStoreWriteFailureReturnsFalseAndCancellationIsNeverSwallowed() = runBlocking {
        val failingWrite = UpdateLastShownStore(
            readMark = { null },
            writeMark = { throw IOException("disk full") },
        )
        assertFalse(failingWrite.recordShown(now))
        assertEquals(UpdateLastShownRead.Known(null), failingWrite.read())

        val failingRead = UpdateLastShownStore(
            readMark = { throw IOException("corrupt") },
            writeMark = { throw IOException("corrupt") },
        )
        assertFalse(failingRead.recordShown(now))

        val cancelledRead = UpdateLastShownStore(readMark = { throw CancellationException("cancelled") }, writeMark = { true })
        try {
            cancelledRead.read()
            fail("CancellationException was swallowed by read()")
        } catch (_: CancellationException) {
            // expected
        }
        val cancelledWrite = UpdateLastShownStore(readMark = { null }, writeMark = { throw CancellationException("cancelled") })
        try {
            cancelledWrite.recordShown(now)
            fail("CancellationException was swallowed by recordShown()")
        } catch (_: CancellationException) {
            // expected
        }
    }

    private fun contrast(foreground: Color, background: Color): Double {
        fun channel(value: Float): Double {
            val c = value.toDouble()
            return if (c <= 0.04045) c / 12.92 else Math.pow((c + 0.055) / 1.055, 2.4)
        }
        fun luminance(color: Color) = 0.2126 * channel(color.red) + 0.7152 * channel(color.green) + 0.0722 * channel(color.blue)
        val a = luminance(foreground)
        val b = luminance(background)
        return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05)
    }
}
