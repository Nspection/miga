package org.miga.android.update

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

/**
 * MIGA-22 D1 regressions at the level of the confirmed-render effect, NOT only synchronous
 * controller calls. [UpdateNoticeOwner] and [UpdateLastShownStore] are the production classes
 * used by the coordinator / card; the store's read and write are separately gated so the
 * real coroutines are held exactly where the QA repro (delay.log) held them:
 *
 *   two frames -> confirm (in memory, synchronous) -> slow read -> "Позже" (dismiss) -> write
 *
 * Covered: controlled pauses of the read AND of the write, cancellation of the waiting
 * screen effect after two frames, "Позже"/"×", install confirmation, background/navigation,
 * read/write errors, late Unavailable/AlreadyShown results, competing grabs (monotonic max),
 * return/restart using the persisted mark and the exact 23:59 / 24:00 boundary, and that
 * nothing is charged before the confirmed visible frame nor carried to a changed context.
 */
class UpdateNoticeEffectTest {
    private val now = 1_800_000_000_000L
    private val hour = 60 * 60 * 1000L
    private val day = 24 * hour

    private fun key(name: String) = "key-$name"

    /** Store with independently gated read and write and injectable failures. */
    private class GatedMarkStore(initial: Long? = null) {
        var persisted: Long? = initial
        var reads = 0
        var writes = 0
        var holdReads = false
        var holdWrites = false
        var failReads = false
        var failWrites = false
        val readStarted = CompletableDeferred<Unit>()
        val readRelease = CompletableDeferred<Unit>()
        val writeStarted = CompletableDeferred<Unit>()
        val writeRelease = CompletableDeferred<Unit>()

        val store = UpdateLastShownStore(
            readMark = {
                reads++
                readStarted.complete(Unit)
                if (holdReads) readRelease.await()
                if (failReads) throw IOException("simulated last-shown read failure")
                persisted
            },
            writeMark = { at ->
                writes++
                writeStarted.complete(Unit)
                if (holdWrites) writeRelease.await()
                if (failWrites) throw IOException("simulated last-shown write failure")
                persisted = at
                true
            },
        )
    }

    private fun ownerScope() = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    private suspend fun awaitOwnerWrites(scope: CoroutineScope) {
        withTimeout(5_000) {
            while (true) {
                val children = scope.coroutineContext[Job]!!.children.toList()
                if (children.isEmpty()) break
                children.forEach { it.join() }
            }
        }
    }

    @Test
    fun slowReadAfterTwoFramesWithLaterDismissKeepsTheMarkAndDoesNotReopenTheCard() = runBlocking {
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        marks.holdReads = true
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            assertEquals(key("a"), controller.pendingKey)

            // The two-frame effect has just finished: confirm synchronously.
            assertTrue("after two frames the owner confirms", owner.confirmFirstFrames(key("a"), true, now))

            // SYNCHRONOUSLY, before the gated read (let alone the write) has completed:
            assertEquals("confirmed visible frames are recorded in memory at once", now, controller.lastShownUtcMillis)
            assertEquals(key("a"), controller.openKey)
            assertNull(controller.pendingKey)
            withTimeout(5_000) { marks.readStarted.await() }
            assertFalse("the write cannot start before its atomic read", marks.writeStarted.isCompleted)
            assertNull("nothing was persisted while the read is paused", marks.persisted)
            assertEquals(0, marks.writes)

            // QA delay.log scenario: "Позже"/"×" while the storage read is suspended.
            controller.dismiss()
            assertNull(controller.visibleKey)
            assertEquals("dismissal never clears a confirmed show", now, controller.lastShownUtcMillis)

            marks.readRelease.complete(Unit)
            withTimeout(5_000) { marks.writeStarted.await() }
            awaitOwnerWrites(scope)
            assertEquals("exactly one write for the one confirmed presentation", 1, marks.writes)
            assertEquals(now, marks.persisted)
            assertEquals(now, controller.lastShownUtcMillis)
            assertNull("a late result must not reopen the dismissed card", controller.visibleKey)

            // The following 500 ms ticks must not re-admit the card: the confirmed show owns 24 h.
            for (tick in 1..100) {
                assertFalse("tick $tick re-admitted the dismissed card",
                    controller.evaluate(key("a"), true, now + tick * 500L))
                assertNull(controller.pendingKey)
            }
            assertFalse("23:59 is still snoozed", controller.evaluate(key("a"), true, now + day - 1))
            assertTrue("24:00 is due", controller.evaluate(key("a"), true, now + day))
            assertEquals(key("a"), controller.pendingKey)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun slowWriteAfterTwoFramesSurvivesDismissAndALateUnavailableResultDoesNotResetTheShow() = runBlocking {
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        marks.holdWrites = true
        marks.failWrites = true
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            assertTrue(owner.confirmFirstFrames(key("a"), true, now))
            withTimeout(5_000) { marks.writeStarted.await() }
            // The read finished, the write is now suspended (the other half of the QA pause).
            assertEquals(now, controller.lastShownUtcMillis)
            assertNull(marks.persisted)

            controller.dismiss() // "Позже" while the write itself is still in flight
            marks.writeRelease.complete(Unit)
            awaitOwnerWrites(scope)

            assertEquals(1, marks.writes)
            assertNull("the failed write changed nothing in the store", marks.persisted)
            // The late Unavailable outcome must not reset the confirmed show nor reopen the card.
            assertEquals(now, controller.lastShownUtcMillis)
            assertNull(controller.visibleKey)
            for (tick in 1..100) {
                assertFalse("tick $tick re-admitted the card after Unavailable",
                    controller.evaluate(key("a"), true, now + tick * 500L))
            }
            // A later observation of the still-null store also never lowers the in-memory mark.
            controller.onStoredMarkObserved(UpdateLastShownRead.Known(null), now + 60_000)
            assertEquals(now, controller.lastShownUtcMillis)
            assertFalse(controller.evaluate(key("a"), true, now + day - 1))
            assertTrue(controller.evaluate(key("a"), true, now + day))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun readFailureAtReservationKeepsTheConfirmedMemoryMarkWithoutWritingOrLooping() = runBlocking {
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        marks.failReads = true
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            assertTrue(owner.confirmFirstFrames(key("a"), true, now))
            assertEquals(now, controller.lastShownUtcMillis)
            awaitOwnerWrites(scope)
            assertEquals("a failed read must not overwrite anything", 0, marks.writes)
            assertNull(marks.persisted)
            controller.dismiss()
            for (tick in 1..50) {
                assertFalse(controller.evaluate(key("a"), true, now + tick * 500L))
            }
            assertEquals(now, controller.lastShownUtcMillis)
            assertFalse(controller.evaluate(key("a"), true, now + day - 1))
            assertTrue(controller.evaluate(key("a"), true, now + day))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun lateAlreadyShownWithANewerPersistedMarkAdoptsItWithoutLoweringOrHiding() = runBlocking {
        val newerStored = now + 5_000
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore(initial = newerStored)
        marks.holdReads = true
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            assertTrue(owner.confirmFirstFrames(key("a"), true, now))
            assertEquals(now, controller.lastShownUtcMillis)
            withTimeout(5_000) { marks.readStarted.await() }
            controller.dismiss() // the outcome arrives after the user closed the card
            marks.readRelease.complete(Unit)
            awaitOwnerWrites(scope)

            assertEquals("a newer persisted mark is never lowered", newerStored, marks.persisted)
            assertEquals("the later stored show is adopted monotonically", newerStored, controller.lastShownUtcMillis)
            assertEquals("a rejected/losing write did not rewrite the store", 0, marks.writes)
            assertNull("late AlreadyShown must not reopen the dismissed card", controller.visibleKey)
            for (tick in 1..50) {
                assertFalse(controller.evaluate(key("a"), true, now + tick * 500L))
            }
            assertFalse(controller.evaluate(key("a"), true, newerStored + day - 1))
            assertTrue(controller.evaluate(key("a"), true, newerStored + day))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun competingShowWithinTheIntervalStillRecordsTheLaterActualShowMonotonically() = runBlocking {
        // Another presentation persisted a recent mark that our stale in-memory view missed.
        // Our card nevertheless rendered its two frames: its later actual show is recorded as
        // the monotonic maximum, the late AlreadyShown result does not reset or hide it.
        val olderStored = now - hour
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore(initial = olderStored)
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            assertTrue(owner.confirmFirstFrames(key("a"), true, now))
            awaitOwnerWrites(scope)

            assertEquals(1, marks.writes)
            assertEquals("the later real show replaces the older mark", now, marks.persisted)
            assertEquals(now, controller.lastShownUtcMillis)
            assertEquals(key("a"), controller.openKey)
            assertTrue("the confirmed open card stays open", controller.evaluate(key("a"), true, now + 100))
            controller.dismiss()
            assertFalse(controller.evaluate(key("a"), true, now + day - 1))
            assertTrue(controller.evaluate(key("a"), true, now + day))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun cancelledScreenEffectAfterTwoFramesDoesNotDropTheWriteOrAllowARepeatShow() = runBlocking {
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        marks.holdWrites = true
        val ownerContext = ownerScope()
        val screenContext = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, ownerContext, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            val frames = CompletableDeferred<Unit>()
            val confirmed = CompletableDeferred<Boolean>()
            // Emulates LaunchedEffect(pendingKey, offerKey, eligible): after the second frame it
            // confirms and then (as in the old implementation) keeps waiting for the storage.
            val screen = screenContext.launch {
                frames.await()
                confirmed.complete(owner.confirmFirstFrames(key("a"), true, now))
                awaitCancellation()
            }
            frames.complete(Unit)
            assertTrue(confirmed.await())
            withTimeout(5_000) { marks.writeStarted.await() }

            // Navigation / background disposes the screen effect while the write is suspended.
            screen.cancel()
            screen.join()

            // A new screen after navigation: pendingKey is already null, the two-frame effect
            // does not run again, the same open presentation continues without a new admission.
            assertTrue(controller.evaluate(key("a"), true, now + 100))
            assertEquals(key("a"), controller.visibleKey)
            assertNull(controller.pendingKey)
            assertFalse("a second confirmation for the same confirmed presentation is refused",
                owner.confirmFirstFrames(key("a"), true, now + 100))

            marks.writeRelease.complete(Unit)
            awaitOwnerWrites(ownerContext)
            assertEquals("the long-lived owner completed the only write", 1, marks.writes)
            assertEquals(now, marks.persisted)
            assertEquals(now, controller.lastShownUtcMillis)

            controller.dismiss()
            for (tick in 1..100) {
                assertFalse(controller.evaluate(key("a"), true, now + 100 + tick * 500L))
            }
            assertTrue(controller.evaluate(key("a"), true, now + day))
        } finally {
            screenContext.cancel()
            ownerContext.cancel()
        }
    }

    @Test
    fun installConfirmationAfterTwoFramesKeepsTheMarkAndTheLongLivedWrite() = runBlocking {
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        marks.holdWrites = true
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))
            assertTrue(owner.confirmFirstFrames(key("a"), true, now))
            withTimeout(5_000) { marks.writeStarted.await() }

            val order = mutableListOf<String>()
            var forwarded: String? = null
            confirmUpdateFromCard(
                controller = controller,
                offerKey = key("a"),
                consent = UpdateConsent.DOWNLOAD_AND_INSTALL,
                onOpenUpdates = { order += "open-updates:visible=${controller.visibleKey}" },
                confirmDownload = { offer, consent ->
                    order += "confirm-download"
                    forwarded = offer
                    assertEquals(UpdateConsent.DOWNLOAD_AND_INSTALL, consent)
                },
            )
            assertEquals(listOf("open-updates:visible=null", "confirm-download"), order)
            assertEquals("consent is forwarded for this exact offer context", key("a"), forwarded)
            assertNull(controller.visibleKey)
            assertEquals(now, controller.lastShownUtcMillis)

            marks.writeRelease.complete(Unit)
            awaitOwnerWrites(scope)
            assertEquals(now, marks.persisted)
            assertEquals(now, controller.lastShownUtcMillis)
            assertNull("the late write result must not reopen the card on the Updates screen",
                controller.visibleKey)
            for (tick in 1..50) {
                assertFalse(controller.evaluate(key("a"), true, now + tick * 500L))
            }
            assertFalse(controller.evaluate(key("a"), true, now + day - 1))
            assertTrue(controller.evaluate(key("a"), true, now + day))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun competingGrabsAreSerializedAndNeverLowerTheNewestMark() = runBlocking {
        val marks = GatedMarkStore()
        marks.holdWrites = true
        val scope = ownerScope()
        try {
            val first = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
            val second = UpdateNoticeController().also { it.onStoredMarkRead(null, now + 500) }
            val ownerFirst = UpdateNoticeOwner(first, scope, marks.store, clock = { now })
            val ownerSecond = UpdateNoticeOwner(second, scope, marks.store, clock = { now + 500 })
            val firstAt = now
            val secondAt = now + 500
            assertTrue(first.evaluate(key("a"), true, firstAt))
            assertTrue(ownerFirst.confirmFirstFrames(key("a"), true, firstAt))
            assertTrue(second.evaluate(key("b"), true, secondAt))
            assertTrue(ownerSecond.confirmFirstFrames(key("b"), true, secondAt))

            withTimeout(5_000) { marks.writeStarted.await() }
            marks.writeRelease.complete(Unit)
            awaitOwnerWrites(scope)

            // Whichever coroutine acquires the store's reservation lock first, the persisted
            // mark is the maximum of the two actual shows and is never lowered.
            assertEquals(secondAt, marks.persisted)
            assertTrue("one atomic compare-and-store per allowed grab", marks.writes in 1..2)
            assertEquals(secondAt, second.lastShownUtcMillis)
            assertTrue(first.lastShownUtcMillis == firstAt || first.lastShownUtcMillis == secondAt)
            assertEquals("an older candidate cannot lower the newest mark",
                UpdateShownReservation.AlreadyShown(secondAt), marks.store.reserve(firstAt - 1))
            assertEquals(secondAt, marks.persisted)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun completedWriteIsUsedAfterRestartWithTheExact24hBoundary() = runBlocking {
        val first = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(first, scope, marks.store, clock = { now })
            assertTrue(first.evaluate(key("a"), true, now))
            assertTrue(owner.confirmFirstFrames(key("a"), true, now))
            awaitOwnerWrites(scope)
            assertEquals(now, marks.persisted)

            // "Restart after the write": a brand new controller reads the same persisted mark.
            val restarted = UpdateNoticeController()
            assertFalse("a slow read is not an empty history", restarted.readComplete)
            assertFalse(restarted.evaluate(key("b"), true, now + 1_000))
            restarted.onStoredMarkRead(marks.store.read(), now + 1_000)
            assertTrue(restarted.readComplete)
            assertEquals(now, restarted.lastShownUtcMillis)
            assertFalse("23:59:59.999 after the confirmed show is still snoozed",
                restarted.evaluate(key("b"), true, now + day - 1))
            assertTrue("24:00:00 is due", restarted.evaluate(key("b"), true, now + day))
            assertEquals(key("b"), restarted.pendingKey)

            // A clock moved backwards never shortens the wait: the deadline stays absolute UTC.
            val rolledBack = UpdateNoticeController().also { it.onStoredMarkRead(now, now + 3 * hour) }
            assertFalse(rolledBack.evaluate(key("b"), true, now + day - 1))
            assertTrue(rolledBack.evaluate(key("b"), true, now + day))
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun nothingIsChargedBeforeTheFramesAndAChangedContextDropsTheOldAdmission() = runBlocking {
        val controller = UpdateNoticeController().also { it.onStoredMarkRead(null, now) }
        val marks = GatedMarkStore()
        val scope = ownerScope()
        try {
            val owner = UpdateNoticeOwner(controller, scope, marks.store, clock = { now })
            assertTrue(controller.evaluate(key("a"), true, now))

            // Dismissed before two frames / confirmation: the time is not charged and no write
            // starts, so the same offer is admissible again on the next tick.
            controller.dismiss()
            assertNull(controller.lastShownUtcMillis)
            assertFalse(owner.confirmFirstFrames(key("a"), true, now))
            assertNull(controller.lastShownUtcMillis)
            assertEquals(0, marks.writes)
            assertTrue(controller.evaluate(key("a"), true, now + 500))
            assertEquals(key("a"), controller.pendingKey)

            // A changed offer context replaces the pending admission; confirming the old key
            // records nothing and writes nothing, while the new key gets its own confirmation.
            assertTrue(controller.evaluate(key("b"), true, now + 600))
            assertEquals(key("b"), controller.pendingKey)
            assertFalse(owner.confirmFirstFrames(key("a"), true, now + 700))
            assertNull(controller.lastShownUtcMillis)
            assertEquals(0, marks.writes)
            assertTrue(owner.confirmFirstFrames(key("b"), true, now + 800))
            assertEquals(now + 800, controller.lastShownUtcMillis)
            awaitOwnerWrites(scope)
            assertEquals(now + 800, marks.persisted)
            assertEquals(1, marks.writes)
        } finally {
            scope.cancel()
        }
    }
}
