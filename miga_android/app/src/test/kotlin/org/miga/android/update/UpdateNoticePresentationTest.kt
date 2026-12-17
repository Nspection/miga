package org.miga.android.update

import androidx.compose.ui.graphics.Color
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/**
 * MIGA-22 review regressions for the in-app update card (items 3–5):
 *  - the presentation controller (not arithmetic): slow DataStore read, late mark, rejected
 *    and granted reservation, continuation of an open show, key change, background return,
 *    exact 24 h boundary and clock rollback;
 *  - the UI fixes testable on the JVM: mockup palette, shared confirmation texts incl. the
 *    active-tunnel warning, accessible close name/touch target, card → standard Updates
 *    screen confirm ordering and cached-artifact reuse rule.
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
        open.onReservationResult(key("b"), granted = true, storedAfter = now, nowUtcMillis = now)
        assertTrue(open.evaluate(key("b"), true, now + 1))
        open.onStoredMarkObserved(now - 60_000, now + 200)
        assertEquals(key("b"), open.openKey)
        assertTrue(open.evaluate(key("b"), true, now + 300))
    }

    @Test
    fun rejectedReservationHidesTheLosingShowAndAdoptsTheWinningMark() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now + 50))
        c.onReservationResult(key("a"), granted = false, storedAfter = now - 1_000, nowUtcMillis = now + 100)
        assertNull("the losing request must not leave shownOffer set", c.pendingKey)
        assertNull(c.openKey)
        assertNull(c.visibleKey)
        assertEquals(now - 1_000, c.lastShownUtcMillis)
        assertFalse(c.evaluate(key("a"), true, now + 200))
        assertTrue("after 24 h from the winning mark a new admission is allowed",
            c.evaluate(key("a"), true, now - 1_000 + day))
    }

    @Test
    fun successfulReservationContinuesThroughTicksAndIsNotHiddenByItsOwnFreshMark() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        assertTrue(c.evaluate(key("a"), true, now + 500)) // still pending, due still true
        c.onReservationResult(key("a"), granted = true, storedAfter = now, nowUtcMillis = now)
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
    fun keyChangeEndsTheOpenPresentationAndAdmissionNeedsItsOwnInterval() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), granted = true, storedAfter = now, nowUtcMillis = now)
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
        c.onReservationResult(key("a"), granted = true, storedAfter = now, nowUtcMillis = now)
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
    fun noticePaletteMatchesTheAcceptedV2MockupInBothThemes() {
        val light = UpdateNoticePalette.colors(dark = false)
        assertEquals(Color(0xFFEAF4FF), light.tint)
        assertEquals(Color(0xFFC8DFF4), light.line)
        assertEquals(Color(0xFFDEF0FF), light.tile)
        assertEquals(Color(0xFF075EA8), light.accent)
        val dark = UpdateNoticePalette.colors(dark = true)
        assertEquals(Color(0xFF1A324A), dark.tint)
        assertEquals(Color(0xFF315578), dark.line)
        assertEquals(Color(0xFF203B53), dark.tile)
        assertEquals(Color(0xFF69BAFF), dark.accent)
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
    }

    @Test
    fun confirmFromCardDismissesOpensStandardUpdatesThenForwardsTheSameOfferKey() {
        val c = readController(null)
        assertTrue(c.evaluate(key("a"), true, now))
        assertTrue(c.confirmFirstFrames(key("a"), true, now))
        c.onReservationResult(key("a"), granted = true, storedAfter = now, nowUtcMillis = now)
        val order = mutableListOf<String>()
        var forwarded: String? = null
        confirmUpdateFromCard(
            controller = c,
            offerKey = key("a"),
            onOpenUpdates = { order += "open-updates:visible=" + c.visibleKey },
            confirmDownload = { order += "confirm-download"; forwarded = it },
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
}
