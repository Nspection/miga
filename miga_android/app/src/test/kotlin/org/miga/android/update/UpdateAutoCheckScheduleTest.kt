package org.miga.android.update

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

/**
 * MIGA-22 D2 regressions at the level of the automatic tick / started check attempt, with a
 * controlled wall clock and the production [UpdateAutoCheckSchedule] used by
 * UpdateCoordinator.automaticTick / startCheck / executeCheck:
 *
 *  - UpdateCoordinator.startCheck registers an attempt through [UpdateAutoCheckSchedule.runAttempt]
 *    and reports its outcome once, whether or not effectiveSource() resolved an origin;
 *  - an exception before the source origin is one outcome: the startup check is not started
 *    again on every 500 ms tick, the normal (bounded) retry policy takes over;
 *  - generic source-read failures use the 1/5/15/60 minute ladder; a later success restores
 *    the daily cadence;
 *  - Busy and cancellation are not results and never move a deadline; install phases gate
 *    starting a check and are not check outcomes;
 *  - the manual ("Проверить сейчас") path is not gated by the automatic backoff and is
 *    accounted exactly once; duplicate reports for one attempt are ignored;
 *  - restored-network recovery still arms exactly one bounded check.
 *
 * The `tick`/`start` bodies below mirror UpdateCoordinator.startCheck -> executeCheck: the
 * source is resolved first (throwing before `origin` is set), its catch maps the failure via
 * the production UpdateCheckOutcome.forFailure, and the result is returned to runAttempt.
 */
class UpdateAutoCheckScheduleTest {
    private val base = 1_800_000_000_000L
    private val secondMs = 1_000L
    private val minuteMs = 60 * secondMs
    private val hourMs = 60 * minuteMs
    private val dayMs = 24 * hourMs
    private val daySeconds = 24 * 60 * 60L

    private class Harness(initialMs: Long) {
        var nowMs: Long = initialMs
        var networkAvailable: Boolean = true
        var gate: () -> Boolean = { true }
        var next: () -> UpdateCheckOutcome = { UpdateCheckOutcome.SUCCESS }
        var automaticStarts: Int = 0
        val schedule = UpdateAutoCheckSchedule(clock = { nowMs }, networkAvailable = { networkAvailable })
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)

        /** One 500 ms loop tick: the gate + startAutomatic callbacks of automaticTick. */
        fun tick() {
            schedule.automaticTick(canStart = { gate() }, startAutomatic = {
                automaticStarts++
                val body = next
                scope.launch { schedule.runAttempt(manual = false) { body() } }
            })
        }

        fun close() = scope.cancel()
    }

    @Test
    fun automaticTickAccountsSourceResolutionExceptionBeforeOriginOnceWithout500msLoop() {
        val h = Harness(base)
        try {
            h.next = {
                try {
                    // UpdateCoordinator.executeCheck: effectiveSource() throws here, BEFORE
                    // `origin = source.origin`; the catch then reports fail(checkOrigin = null).
                    throw UpdateException(UpdateCodes.URL, "invalid update source origin")
                } catch (e: UpdateException) {
                    UpdateCheckOutcome.forFailure(e.code)
                }
            }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertFalse("the outcome must be accounted even though origin was never resolved", h.schedule.isInitialDue)
            assertFalse(h.schedule.lastWasNetworkFailure)
            assertEquals(0, h.schedule.consecutiveNetworkFailures)
            val failedAt = h.nowMs
            assertEquals(failedAt / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())

            var ticks = 0
            while (h.nowMs < failedAt + dayMs - 500) {
                h.nowMs += 500
                h.tick()
                ticks++
            }
            assertTrue(ticks > 100)
            assertEquals("no check and no last-check write may restart every 500 ms tick", 1, h.automaticStarts)
            h.nowMs = failedAt + dayMs - 1
            h.tick()
            assertEquals("still postpones until the exact 24 h deadline", 1, h.automaticStarts)

            h.nowMs = failedAt + dayMs
            h.next = { UpdateCheckOutcome.SUCCESS }
            h.tick()
            assertEquals("after the normal non-network postponement exactly one new attempt starts", 2, h.automaticStarts)
            assertFalse(h.schedule.isInitialDue)
            assertEquals(h.nowMs / 1000, h.schedule.dailyAnchorSeconds)
            assertEquals(h.nowMs / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())
            h.nowMs += 500
            h.tick()
            assertEquals(2, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    @Test
    fun genericSourceResolutionFailureUsesTheBoundedNetworkLadderAndSuccessRestoresDailyCadence() {
        val h = Harness(base)
        try {
            h.next = {
                try {
                    // UpdateCoordinator.executeCheck's generic catch before origin is known:
                    // the exception is logged and mapped to UPD_FETCH (a network failure).
                    throw IOException("update source store unavailable")
                } catch (e: Exception) {
                    UpdateCheckOutcome.forFailure(UpdateCodes.FETCH)
                }
            }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertTrue(h.schedule.lastWasNetworkFailure)
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            var failedAt = h.nowMs

            val expectedDelays = listOf(1 * minuteMs, 5 * minuteMs, 15 * minuteMs, 60 * minuteMs, 60 * minuteMs)
            for ((index, delay) in expectedDelays.withIndex()) {
                h.nowMs = failedAt + delay - 1
                h.tick()
                assertEquals("no retry before the backoff (${delay}ms)", 1 + index, h.automaticStarts)
                h.nowMs = failedAt + delay
                h.tick()
                assertEquals("exactly one retry at the ${delay}ms backoff", 2 + index, h.automaticStarts)
                failedAt = h.nowMs
                assertEquals(index + 2, h.schedule.consecutiveNetworkFailures)
                val nextDelay = expectedDelays[minOf(index + 1, expectedDelays.lastIndex)]
                assertEquals(failedAt / 1000 + nextDelay / 1000, h.schedule.retryAtSeconds)
            }
            // The ladder is capped at 60 minutes and never tightens into a 500 ms loop.
            repeat(20) {
                h.nowMs += 500
                h.tick()
            }
            assertEquals(6, h.automaticStarts)

            // Recovery after the failure: the next allowed attempt succeeds and the normal
            // daily cadence resumes (the retry ladder/counters are cleared).
            h.nowMs = failedAt + 60 * minuteMs
            h.next = { UpdateCheckOutcome.SUCCESS }
            h.tick()
            assertEquals(7, h.automaticStarts)
            assertEquals(0, h.schedule.consecutiveNetworkFailures)
            assertFalse(h.schedule.lastWasNetworkFailure)
            val successAt = h.nowMs
            assertEquals(successAt / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())
            h.nowMs = successAt + dayMs - 1
            h.tick()
            assertEquals(7, h.automaticStarts)
            h.nowMs = successAt + dayMs
            h.tick()
            assertEquals(8, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    @Test
    fun busyGateAndCancelledAttemptsAreNotOutcomesAndMoveNoDeadline() {
        val busy = Harness(base)
        try {
            busy.gate = { false }
            repeat(20) {
                busy.nowMs += 500
                busy.tick()
            }
            assertEquals("a busy gate starts nothing", 0, busy.automaticStarts)
            assertTrue("Busy is not a result: the startup check remains due", busy.schedule.isInitialDue)
            assertTrue(busy.schedule.isDue())
            assertEquals(0, busy.schedule.consecutiveNetworkFailures)

            val busyAttempt = busy.schedule.beginAttempt(manual = false)
            assertTrue(busy.schedule.finishAttempt(busyAttempt, UpdateCheckOutcome.BUSY))
            assertTrue(busy.schedule.isInitialDue)
            assertTrue(busy.schedule.isDue())

            // The gate frees: the very next tick performs the still-due startup check, once.
            busy.gate = { true }
            busy.tick()
            assertEquals(1, busy.automaticStarts)
            assertFalse(busy.schedule.isInitialDue)
            assertEquals(busy.nowMs / 1000 + daySeconds, busy.schedule.nextCheckAtSeconds())
            busy.nowMs += 500
            busy.tick()
            assertEquals(1, busy.automaticStarts)
        } finally {
            busy.close()
        }

        val cancelled = Harness(base)
        try {
            val attempt = cancelled.schedule.beginAttempt(manual = false)
            assertTrue(cancelled.schedule.finishAttempt(attempt, UpdateCheckOutcome.CANCELLED))
            assertTrue("cancellation is not a result: startup is still due", cancelled.schedule.isInitialDue)
            assertTrue(cancelled.schedule.isDue())
            assertEquals(0, cancelled.schedule.consecutiveNetworkFailures)
            // A late/duplicate report of the same attempt is ignored.
            assertFalse(cancelled.schedule.finishAttempt(attempt, UpdateCheckOutcome.FAILED_NETWORK))
            assertEquals(0, cancelled.schedule.consecutiveNetworkFailures)
            // Cancellation arms no retry deadline; the next tick may try again and that real
            // failure uses the normal 1 minute ladder.
            cancelled.next = { UpdateCheckOutcome.FAILED_NETWORK }
            cancelled.tick()
            assertEquals(1, cancelled.automaticStarts)
            assertEquals(1, cancelled.schedule.consecutiveNetworkFailures)
            assertEquals(cancelled.nowMs / 1000 + 60, cancelled.schedule.nextCheckAtSeconds())
        } finally {
            cancelled.close()
        }
    }

    @Test
    fun manualCheckIsNotGatedByBackoffAndItsOutcomeIsAccountedOnce() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            h.nowMs += 5 * secondMs
            assertFalse("automatic backoff is active", h.schedule.isDue())

            // "Проверить сейчас" -> UpdateCoordinator.check() -> startCheck(manual = true):
            // the manual path never consults the planner, so it runs inside the backoff.
            var manualOutcome: UpdateCheckOutcome? = null
            h.scope.launch {
                manualOutcome = h.schedule.runAttempt(manual = true) { UpdateCheckOutcome.SUCCESS }
            }
            assertEquals(UpdateCheckOutcome.SUCCESS, manualOutcome)
            assertEquals("the manual success is a real result for the schedule", h.nowMs / 1000, h.schedule.dailyAnchorSeconds)
            assertEquals(0, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())

            // A manual attempt is flagged as such, and a duplicate finish for the same attempt
            // cannot double-advance the retry ladder.
            val attempt = h.schedule.beginAttempt(manual = true)
            assertTrue(attempt.manual)
            assertTrue(h.schedule.finishAttempt(attempt, UpdateCheckOutcome.FAILED_NETWORK))
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            assertFalse(h.schedule.finishAttempt(attempt, UpdateCheckOutcome.FAILED_NETWORK))
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            assertFalse(h.schedule.finishAttempt(attempt, UpdateCheckOutcome.BUSY))
            assertEquals(1, h.schedule.consecutiveNetworkFailures)

            // The automatic path still respects its own deadline (no 500 ms tick starts early).
            repeat(100) {
                h.nowMs += 500
                h.tick()
            }
            assertEquals("no automatic check during the 1 min ladder", 1, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    @Test
    fun installPhaseGatePreventsAutomaticTicksAndIsNotACheckOutcome() {
        val h = Harness(base)
        try {
            var state = UpdateUiState(stage = UpdateStage.INSTALLING, busy = true)
            h.gate = { !state.busy && UpdateInstallCheckRules.canStart(null, state, preserveInstallResult = true) }
            fun ticks(n: Int) = repeat(n) {
                h.nowMs += 500
                h.tick()
            }

            ticks(20)
            assertEquals("no automatic check during INSTALLING", 0, h.automaticStarts)
            state = UpdateUiState(stage = UpdateStage.WAITING_USER, busy = true)
            ticks(20)
            assertEquals("no automatic check while PackageInstaller owns the update", 0, h.automaticStarts)
            state = UpdateUiState(stage = UpdateStage.SUCCEEDED, busy = false)
            ticks(20)
            assertEquals("the install result preserves the terminal state", 0, h.automaticStarts)
            state = UpdateUiState(stage = UpdateStage.FAILED, busy = false, failurePhase = UpdateFailurePhase.INSTALL)
            ticks(20)
            assertEquals("a failed install is not a check outcome either", 0, h.automaticStarts)
            assertTrue("the startup check stays due; the install phase only gates starting it", h.schedule.isInitialDue)

            state = UpdateUiState(stage = UpdateStage.IDLE, busy = false)
            h.tick()
            assertEquals("after the install phase the normal due check resumes once", 1, h.automaticStarts)
            assertFalse(h.schedule.isInitialDue)
            ticks(20)
            assertEquals(1, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    @Test
    fun restoredNetworkArmsOneBoundedRecoveryCheckAndThenTheNormalBackoffResumes() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 60, h.schedule.nextCheckAtSeconds())

            // Android reported validated connectivity, but the link is not validated yet when
            // the 2 s recovery instant arrives: it stays armed and no check is sent.
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(h.nowMs + 2_000, h.schedule.recoveryArmedAtMs)
            h.networkAvailable = false
            h.nowMs += 2_000
            h.tick()
            assertEquals("no check before connectivity is validated", 1, h.automaticStarts)
            assertNotNull("the recovery stays armed while the link is not validated", h.schedule.recoveryArmedAtMs)

            h.networkAvailable = true
            h.nowMs += 500
            h.tick()
            assertEquals("the armed recovery runs exactly one check", 2, h.automaticStarts)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            val secondFailureAt = h.nowMs
            assertEquals(secondFailureAt / 1000 + 300, h.schedule.nextCheckAtSeconds())
            assertFalse("further restoration signals within the minute are suppressed",
                h.schedule.signalNetworkRestored())

            var ticks = 0
            // The planner works in whole seconds: the 5 min deadline is the second boundary
            // (secondFailureAt rounded down) + 300 s.
            val deadlineMs = (secondFailureAt / 1000 + 300) * 1000
            while (h.nowMs + 500 < deadlineMs) {
                h.nowMs += 500
                h.tick()
                ticks++
            }
            assertTrue(ticks > 100)
            assertEquals("the second failure sits on the 5 min ladder, no 500 ms loop", 2, h.automaticStarts)

            h.nowMs = deadlineMs
            h.tick()
            assertEquals("the normal bounded ladder starts the next retry", 3, h.automaticStarts)
            assertEquals(3, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 900, h.schedule.nextCheckAtSeconds())
        } finally {
            h.close()
        }
    }
}
