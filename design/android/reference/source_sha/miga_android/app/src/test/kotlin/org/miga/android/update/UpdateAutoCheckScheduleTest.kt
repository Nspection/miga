package org.miga.android.update

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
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
    private val NET_A = 101L
    private val NET_B = 202L

    private class Harness(initialMs: Long) {
        var nowMs: Long = initialMs
        var networkAvailable: Boolean = true
        var gate: () -> Boolean = { true }
        /**
         * Mirrors UpdateCoordinator.startCheck's own admission check: even when `canStart`
         * reported true, the actual start can still be refused (the attempt is not registered).
         */
        var refuseActualStart: Boolean = false
        var next: () -> UpdateCheckOutcome = { UpdateCheckOutcome.SUCCESS }
        /** Optional suspending body to keep a started attempt in flight while events arrive. */
        var nextSuspending: (suspend () -> UpdateCheckOutcome)? = null
        var automaticStarts: Int = 0
        val schedule = UpdateAutoCheckSchedule(clock = { nowMs }, networkAvailable = { networkAvailable })
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)

        /** One 500 ms loop tick: the gate + startAutomatic callbacks of automaticTick. */
        fun tick() {
            schedule.automaticTick(canStart = { gate() }, startAutomatic = {
                if (refuseActualStart) {
                    false
                } else {
                    automaticStarts++
                    val body: suspend () -> UpdateCheckOutcome = nextSuspending ?: { next() }
                    scope.launch { schedule.runAttempt(manual = false) { body() } }
                    true
                }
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

            // B4 review 6: onAvailable only announces the network. It has no INTERNET/VALIDATED
            // confirmation yet, so it must arm neither a 2 s deadline nor minute suppression.
            h.schedule.onNetworkAvailable(NET_A)
            h.nowMs += 2_500
            h.tick()
            assertEquals("onAvailable without capabilities starts no recovery", 1, h.automaticStarts)
            assertNull("no recovery is armed from onAvailable alone", h.schedule.recoveryArmedAtMs)
            assertNull("no validated period without a capability confirmation", h.schedule.validatedAtMs)
            assertNull("an unvalidated onAvailable is not a recovery signal", h.schedule.lastRecoverySignalAt)

            // The first INTERNET && VALIDATED confirmation for the current network starts the
            // monotonic two-second period; it is not shifted by later duplicate callbacks.
            val validatedAt = h.nowMs
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(validatedAt, h.schedule.validatedAtMs)
            assertEquals(validatedAt, h.schedule.lastRecoverySignalAt)
            assertEquals(validatedAt + 2_000, h.schedule.recoveryArmedAtMs)

            h.nowMs = validatedAt + 1_999
            h.tick()
            assertEquals("no recovery before 2000 ms of continuous validity", 1, h.automaticStarts)
            assertEquals("ticks do not move the armed instant", validatedAt + 2_000,
                h.schedule.recoveryArmedAtMs)

            // Duplicate suitable capabilities and the convenience signal must not shift it.
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertFalse(h.schedule.signalNetworkRestored())
            assertEquals(validatedAt + 2_000, h.schedule.recoveryArmedAtMs)
            assertEquals(validatedAt, h.schedule.validatedAtMs)
            // A repeated onAvailable for the already tracked network is not a switch either.
            h.schedule.onNetworkAvailable(NET_A)
            assertEquals(validatedAt + 2_000, h.schedule.recoveryArmedAtMs)
            assertEquals(validatedAt, h.schedule.validatedAtMs)

            h.nowMs = validatedAt + 2_000
            h.tick()
            assertEquals("exactly one recovery after 2000 ms of continuous validity", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(validatedAt + 2_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            val secondFailureAt = h.nowMs
            assertEquals(secondFailureAt / 1000 + 300, h.schedule.nextCheckAtSeconds())

            // A suitable callback on the same continuously validated network is a duplicate
            // even after the former one-minute window: it never arms another recovery (no
            // cycle on an already stable network) and does not move the ladder deadline.
            h.nowMs += 61_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertFalse(h.schedule.signalNetworkRestored())
            assertNull("no recovery is armed on an already stable validated network",
                h.schedule.recoveryArmedAtMs)
            h.tick()
            assertEquals(2, h.automaticStarts)
            assertEquals(secondFailureAt / 1000 + 300, h.schedule.nextCheckAtSeconds())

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

    /**
     * B-1: a Busy gate after the 2 s recovery instant used to clear `recoveryAtMs` before
     * `canStart()`, so once the gate freed there was no recovery until the 1–60 min backoff.
     * The armed recovery must survive Busy and be consumed only by the check that really
     * starts; that started recovery attempt must not be recorded while Busy/refused.
     */
    @Test
    fun busyGateKeepsArmedRecoveryUntilTheCheckActuallyStartsThenTheNextFailureUsesFiveMinutes() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)
            assertNull("no recovery attempt has started yet", h.schedule.lastRecoveryAttemptAt)
            assertNull(h.schedule.recoveryArmedAtMs)

            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)
            assertEquals("the signal is recorded when the recovery is armed", base, h.schedule.lastRecoverySignalAt)
            assertNull("arming is not a start", h.schedule.lastRecoveryAttemptAt)

            // Several ticks after the 2 s instant with canStart=false (a manual check, download
            // or another operation owns the gate). Nothing may be requested and the deadline is
            // preserved; the recovery stays pending.
            h.gate = { false }
            repeat(10) {
                h.nowMs += 500
                h.tick()
            }
            assertEquals("a Busy gate starts nothing", 1, h.automaticStarts)
            assertEquals("the recovery stays armed after its instant while Busy",
                base + 2_000, h.schedule.recoveryArmedAtMs)
            assertNull("Busy is not a recovery attempt", h.schedule.lastRecoveryAttemptAt)
            assertEquals("the planner deadline is untouched", base / 1000 + 60, h.schedule.retryAtSeconds)
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            assertEquals(0, h.schedule.openAttemptCount)

            // A repeated validated callback while Busy is still a duplicate: no shift.
            assertFalse(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            // The gate frees before retryAt: exactly one preserved recovery check starts.
            h.gate = { true }
            h.nowMs += 500
            h.tick()
            assertEquals("the preserved recovery starts exactly once after the gate frees", 2, h.automaticStarts)
            assertNull("the armed recovery is consumed only by the real start", h.schedule.recoveryArmedAtMs)
            assertEquals("the recovery attempt instant is the actual start", h.nowMs, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            val secondFailureAt = h.nowMs
            assertEquals(secondFailureAt / 1000 + 300, h.schedule.nextCheckAtSeconds())
            assertEquals(0, h.schedule.openAttemptCount)

            // The new network failure moves to the 5 min ladder: no 500 ms loop, no double start.
            var ticks = 0
            val deadlineMs = (secondFailureAt / 1000 + 300) * 1000
            while (h.nowMs + 500 < deadlineMs) {
                h.nowMs += 500
                h.tick()
                ticks++
            }
            assertTrue(ticks > 500)
            assertEquals(2, h.automaticStarts)
            h.nowMs = deadlineMs
            h.tick()
            assertEquals("exactly one retry when the 5 min deadline is reached", 3, h.automaticStarts)
            assertEquals(3, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 900, h.schedule.nextCheckAtSeconds())
        } finally {
            h.close()
        }
    }

    /**
     * The race between admission and the actual start: `canStart()` returned true, but the
     * coordinator's own start gate refused the start (no attempt registered). That is not a
     * started recovery: the armed recovery must stay pending and the attempt instant unset.
     */
    @Test
    fun refusedActualStartAfterAdmissionKeepsTheRecoveryPendingAndRecordsNoAttempt() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            h.nowMs += 2_000
            h.refuseActualStart = true
            h.tick()
            assertEquals("a refused start is not a check request", 1, h.automaticStarts)
            assertEquals("a refused start must not consume the recovery",
                base + 2_000, h.schedule.recoveryArmedAtMs)
            assertNull("a refused start is not a recovery attempt", h.schedule.lastRecoveryAttemptAt)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)
            assertEquals(0, h.schedule.openAttemptCount)
            assertFalse(h.schedule.isDue())

            h.refuseActualStart = false
            h.nowMs += 500
            h.tick()
            assertEquals("the next tick really starts the preserved recovery once", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(h.nowMs, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 300, h.schedule.nextCheckAtSeconds())
        } finally {
            h.close()
        }
    }

    /**
     * P2: before the first start every validated callback re-armed recoveryAtMs = now + 2 s.
     * The suppression instant is now recorded at arming time, so frequent duplicates before
     * the instant and during Busy cannot move the planned recovery; the one-minute window and
     * the 2 s delay are preserved, and a signal after the window never postpones an already
     * armed recovery.
     */
    @Test
    fun repeatedValidatedSignalsBeforeStartAndDuringBusyDoNotMoveTheArmedRecovery() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)

            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base, h.schedule.lastRecoverySignalAt)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoveryAttemptAt)

            // Frequent duplicates before the 2 s instant: all suppressed, nothing moves.
            for (delta in listOf(100L, 500L, 1_000L, 1_500L, 1_900L)) {
                h.nowMs = base + delta
                assertFalse("duplicate signal at +$delta ms must be suppressed", h.schedule.signalNetworkRestored())
                assertEquals("duplicates never move the armed recovery", base + 2_000, h.schedule.recoveryArmedAtMs)
                assertEquals("duplicates never move the planner deadline", base / 1000 + 60, h.schedule.retryAtSeconds)
                assertEquals("the suppression is recorded at arming, before any start", base,
                    h.schedule.lastRecoverySignalAt)
                assertNull(h.schedule.lastRecoveryAttemptAt)
            }

            // The 2 s instant arrives while the gate is Busy.
            h.gate = { false }
            h.nowMs = base + 2_000
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoveryAttemptAt)

            // Duplicates during Busy are still suppressed (the minute is counted from arming).
            for (delta in listOf(2_500L, 10_000L, 30_000L, 59_999L)) {
                h.nowMs = base + delta
                assertFalse(h.schedule.signalNetworkRestored())
                assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)
                assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)
            }
            h.nowMs = base + 59_999
            h.tick()
            assertEquals(1, h.automaticStarts)

            // After the window a new signal is qualified, but the pending recovery is already
            // armed: keep the earliest planned instant (no postponement, no new arm).
            h.nowMs = base + 60_000
            assertFalse(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)
            assertEquals(base, h.schedule.lastRecoverySignalAt)

            // Gate frees: the originally armed recovery runs exactly once.
            h.gate = { true }
            h.nowMs = base + 60_500
            h.tick()
            assertEquals(2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 60_500, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals((base + 60_500) / 1000 + 300, h.schedule.retryAtSeconds)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6: suitable callbacks of the same continuously validated network are
     * duplicates regardless of how much time passed. Before this fix a validated signal after
     * the one-minute window re-armed the recovery again (a retry cycle on an already stable
     * network). A real loss resets the period, so the next validated confirmation arms a fresh
     * two-second recovery from that return.
     */
    @Test
    fun duplicatesOnAStableValidatedNetworkNeverRearmUntilARealLossStartsAFreshPeriod() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertTrue(h.schedule.signalNetworkRestored())
            h.nowMs = base + 2_000
            h.tick()
            assertEquals(2, h.automaticStarts)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals(base / 1000 + 302, h.schedule.retryAtSeconds)
            assertEquals(base + 2_000, h.schedule.lastRecoveryAttemptAt)
            assertNull(h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 10_000
            assertFalse(h.schedule.signalNetworkRestored())
            h.nowMs = base + 59_999
            assertFalse("59.999 s after the accepted signal is still suppressed",
                h.schedule.signalNetworkRestored())
            assertNull(h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 60_000
            assertFalse("the network is still the same continuously validated one: a duplicate",
                h.schedule.signalNetworkRestored())
            assertNull("no fresh recovery and no repeat on the already stable network",
                h.schedule.recoveryArmedAtMs)
            assertEquals("the accepted signal instant is not moved", base, h.schedule.lastRecoverySignalAt)
            assertEquals("the planner deadline stays unchanged", base / 1000 + 302,
                h.schedule.retryAtSeconds)
            h.tick()
            assertEquals("no automatic retry at the old one-minute signal boundary", 2, h.automaticStarts)

            // Real loss: the current validated period ends and the next validation starts a
            // fresh two-second measure, not an immediate start at the old deadline.
            h.nowMs = base + 70_000
            h.networkAvailable = false
            h.schedule.onNetworkLost()
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            h.tick()
            assertEquals(2, h.automaticStarts)

            h.networkAvailable = true
            h.nowMs = base + 71_000
            assertTrue("after a real loss the next validated confirmation arms a fresh recovery",
                h.schedule.signalNetworkRestored())
            assertEquals(base + 73_000, h.schedule.recoveryArmedAtMs)
            assertEquals(base + 71_000, h.schedule.lastRecoverySignalAt)
            h.nowMs = base + 72_999
            h.tick()
            assertEquals("no check before the fresh two seconds", 2, h.automaticStarts)

            h.nowMs = base + 73_000
            h.tick()
            assertEquals(3, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 73_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(3, h.schedule.consecutiveNetworkFailures)
            assertEquals((base + 73_000) / 1000 + 900, h.schedule.nextCheckAtSeconds())
        } finally {
            h.close()
        }
    }

    /**
     * A real loss inside the 2 s stability window drops the armed recovery. The next validated
     * signal after the loss is not treated as a duplicate of the pre-loss signal: it arms a
     * fresh 2 s recovery. A later real loss also resets the one-minute suppression, while a
     * validated callback without a loss stays suppressed.
     */
    @Test
    fun realLossDropsTheArmedRecoveryAndTheNextValidatedSignalRearmsAfterTwoSeconds() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            // Real loss inside the 2 s window: networkAvailable false + the callback.
            h.nowMs = base + 1_000
            h.networkAvailable = false
            h.schedule.onNetworkLost()
            assertNull("a real loss drops the armed recovery", h.schedule.recoveryArmedAtMs)

            // The tick after the old 2 s instant sends nothing.
            h.nowMs = base + 2_000
            h.tick()
            assertEquals(1, h.automaticStarts)

            // Validated network returns: a fresh 2 s window starts now, not at the old instant.
            h.networkAvailable = true
            h.nowMs = base + 4_000
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 6_000, h.schedule.recoveryArmedAtMs)
            h.nowMs = base + 5_500
            h.tick()
            assertEquals("no check before the fresh 2 s window", 1, h.automaticStarts)
            h.nowMs = base + 6_000
            h.tick()
            assertEquals("exactly one check 2 s after the restored validated link", 2, h.automaticStarts)
            assertEquals(base + 6_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals((base + 6_000) / 1000 + 300, h.schedule.retryAtSeconds)

            // The recovery attempt itself failed again: a validated duplicate within the same
            // minute is suppressed and does not re-arm a recovery.
            h.nowMs = base + 10_000
            assertFalse(h.schedule.signalNetworkRestored())
            assertNull(h.schedule.recoveryArmedAtMs)

            // A real loss resets the suppression: the next restore arms 2 s later.
            h.networkAvailable = false
            h.schedule.onNetworkLost()
            h.nowMs = base + 12_000
            h.networkAvailable = true
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 14_000, h.schedule.recoveryArmedAtMs)
            h.nowMs = base + 14_000
            h.tick()
            assertEquals(3, h.automaticStarts)
            assertEquals(3, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 900, h.schedule.nextCheckAtSeconds())
        } finally {
            h.close()
        }
    }

    /**
     * A successful manual result ("Проверить сейчас") is a real outcome accounted once. It
     * ends the network-failure state, so an armed recovery becomes unnecessary and must not
     * produce a second automatic request at its old instant.
     */
    @Test
    fun successfulManualResultDropsAnArmedRecoveryAndStartsNoDuplicate() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 1_000
            h.gate = { false } // the automatic gate is Busy while the manual result arrives
            var manualOutcome: UpdateCheckOutcome? = null
            h.scope.launch {
                manualOutcome = h.schedule.runAttempt(manual = true) { UpdateCheckOutcome.SUCCESS }
            }
            assertEquals(UpdateCheckOutcome.SUCCESS, manualOutcome)
            assertNull("the manual success makes the pending recovery unnecessary",
                h.schedule.recoveryArmedAtMs)
            assertFalse(h.schedule.lastWasNetworkFailure)
            assertEquals(0, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000, h.schedule.dailyAnchorSeconds)
            assertEquals(h.nowMs / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())
            assertFalse("no recovery signal is accepted after a success", h.schedule.signalNetworkRestored())

            // The old 2 s recovery instant passes with the gate free again: no duplicate.
            h.gate = { true }
            var ticks = 0
            while (h.nowMs < base + dayMs) {
                h.nowMs += 500
                h.tick()
                ticks++
                if (h.automaticStarts > 1) break
            }
            assertTrue(ticks > 100)
            assertEquals("a manual success does not lead to an automatic duplicate", 1, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
        } finally {
            h.close()
        }
    }

    /**
     * While the gate is Busy another (manual) check may report its real result. If that result
     * ends the network-failure state the pending recovery is no longer needed: it is dropped,
     * and after the gate frees nothing is started at the old instant.
     */
    @Test
    fun anotherChecksSuccessfulResultWhileTheGateIsBusyCancelsThePendingRecovery() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            // Another check owns the shared gate and has already registered its attempt.
            h.gate = { false }
            val other = h.schedule.beginAttempt(manual = true)
            assertEquals(1, h.schedule.openAttemptCount)
            h.nowMs = base + 2_500
            h.tick()
            assertEquals("Busy keeps the recovery armed until the other result arrives",
                base + 2_000, h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoveryAttemptAt)
            assertEquals(1, h.automaticStarts)

            // The other check succeeds while the gate is still Busy; its outcome is accounted
            // exactly once and the pending recovery is dropped by the shared schedule.
            assertTrue(h.schedule.finishAttempt(other, UpdateCheckOutcome.SUCCESS))
            assertFalse("a duplicate report of the same attempt is ignored",
                h.schedule.finishAttempt(other, UpdateCheckOutcome.FAILED_NETWORK))
            assertNull("the successful result makes the repeated recovery unnecessary",
                h.schedule.recoveryArmedAtMs)
            assertFalse(h.schedule.lastWasNetworkFailure)
            assertEquals(0, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000, h.schedule.dailyAnchorSeconds)
            assertEquals(h.nowMs / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())

            h.gate = { true }
            repeat(10) {
                h.nowMs += 500
                h.tick()
            }
            assertEquals("after the gate frees nothing is started at the old recovery instant",
                1, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(0, h.schedule.openAttemptCount)
        } finally {
            h.close()
        }
    }

    /**
     * When the armed recovery instant and the planner retry deadline coincide, one tick
     * starts exactly one check and consumes the recovery; the next tick starts nothing.
     */
    @Test
    fun coincidingRecoveryAndPlannerDeadlinesStartExactlyOneCheck() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)

            h.nowMs = base + 58_000
            assertTrue(h.schedule.signalNetworkRestored())
            assertEquals(base + 60_000, h.schedule.recoveryArmedAtMs)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)

            h.nowMs = base + 60_000
            assertTrue("both deadlines are reached at this millisecond", h.schedule.isDue())
            h.tick()
            assertEquals("the coinciding deadlines must not start two checks", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 60_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 300, h.schedule.nextCheckAtSeconds())
            assertEquals(0, h.schedule.openAttemptCount)

            h.nowMs += 500
            h.tick()
            assertEquals(2, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    /**
     * The install gate must not consume the armed recovery and must not let it start a check
     * during INSTALLING / WAITING_USER / SUCCEEDED: the recovery is only pending. Back in the
     * normal IDLE state it still starts exactly once.
     */
    @Test
    fun activeInstallGateKeepsTheRecoveryPendingWithoutStartingUntilTheInstallFlowEnds() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertTrue(h.schedule.signalNetworkRestored())
            var state = UpdateUiState(stage = UpdateStage.INSTALLING, busy = true)
            h.gate = { !state.busy && UpdateInstallCheckRules.canStart(null, state, preserveInstallResult = true) }

            h.nowMs = base + 2_000
            h.tick()
            assertEquals("no check during INSTALLING", 1, h.automaticStarts)
            assertEquals("the install gate must not consume the recovery", base + 2_000,
                h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoveryAttemptAt)

            h.nowMs += 1_000
            state = UpdateUiState(stage = UpdateStage.WAITING_USER, busy = true)
            h.tick()
            assertEquals("no check while the package installer owns the update", 1, h.automaticStarts)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            h.nowMs += 1_000
            state = UpdateUiState(stage = UpdateStage.SUCCEEDED, busy = false)
            h.tick()
            assertEquals("the install result still gates the automatic check", 1, h.automaticStarts)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            h.nowMs += 500
            state = UpdateUiState(stage = UpdateStage.IDLE, busy = false)
            h.tick()
            assertEquals("after the install flow the pending recovery starts once", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(h.nowMs, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6: onAvailable (and capability callbacks with only one of INTERNET /
     * VALIDATED) is not a validated confirmation. It must neither start a check after two
     * seconds nor consume the recovery-signal suppression: the first real both-capabilities
     * confirmation later still starts its own two-second measure from that instant.
     */
    @Test
    fun capabilitiesWithoutInternetOrValidatedNeverArmOrStart() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(h.nowMs / 1000 + 60, h.schedule.nextCheckAtSeconds())

            h.schedule.onNetworkAvailable(NET_A)
            h.nowMs = base + 3_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = false, validated = true)
            h.tick()
            assertEquals("INTERNET missing is not a validated network", 1, h.automaticStarts)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoverySignalAt)

            h.nowMs = base + 5_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = false)
            h.tick()
            assertEquals("VALIDATED missing is not a validated network", 1, h.automaticStarts)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoverySignalAt)

            h.nowMs = base + 7_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = false, validated = false)
            h.tick()
            assertEquals("no partial capability may arm a timer", 1, h.automaticStarts)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)

            // Only now both capabilities are confirmed; the earlier unsuitable callbacks
            // neither shifted this instant nor suppressed the qualification.
            h.nowMs = base + 9_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 9_000, h.schedule.validatedAtMs)
            assertEquals(base + 9_000, h.schedule.lastRecoverySignalAt)
            assertEquals(base + 11_000, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 10_999
            h.tick()
            assertEquals("still inside the 2000 ms continuous window", 1, h.automaticStarts)
            h.nowMs = base + 11_000
            h.tick()
            assertEquals("one recovery starts two seconds after the first real validation", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 11_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6 (onCapabilitiesChanged without onLost): losing VALIDATED while INTERNET is
     * still reported, or losing INTERNET while VALIDATED is still reported, resets stability
     * and drops the armed recovery. The next both-capabilities confirmation counts two fresh
     * seconds; the old deadline never starts anything.
     */
    @Test
    fun lossOfValidatedOrInternetCapabilityWithoutOnLostRestartsTwoSecondWindow() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base, h.schedule.validatedAtMs)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            // Lose only VALIDATED; no onLost callback is delivered at all.
            h.nowMs = base + 1_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = false)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoverySignalAt)
            h.nowMs = base + 2_000
            h.tick()
            assertEquals("the old 2 s instant must not start after validity was revoked", 1, h.automaticStarts)

            h.nowMs = base + 3_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 3_000, h.schedule.validatedAtMs)
            assertEquals(base + 5_000, h.schedule.recoveryArmedAtMs)

            // Lose only INTERNET; again there is no onLost.
            h.nowMs = base + 4_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = false, validated = true)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            h.nowMs = base + 5_000
            h.tick()
            assertEquals("the revoked period's 2 s instant starts nothing", 1, h.automaticStarts)

            h.nowMs = base + 6_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 8_000, h.schedule.recoveryArmedAtMs)
            h.nowMs = base + 7_999
            h.tick()
            assertEquals("a fresh full two seconds is required after the revocation", 1, h.automaticStarts)
            h.nowMs = base + 8_000
            h.tick()
            assertEquals("exactly one recovery after the fresh continuous period", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 8_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6 (network switch and late events): announcing a different default network
     * resets the previous stability even before the new one is validated. Late capabilities
     * or a late onLost of the old network are ignored and cannot validate, shift or reset the
     * new network's period.
     */
    @Test
    fun networkSwitchResetsStabilityAndIgnoresLateEventsOfTheOldNetwork() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base, h.schedule.validatedAtMs)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            // Switch A -> B: the old armed recovery and the validated period end right now.
            h.nowMs = base + 1_000
            h.schedule.onNetworkAvailable(NET_B)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoverySignalAt)

            // Late capability callbacks of A must not validate the new current network B.
            h.nowMs = base + 1_100
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)

            // B is confirmed only at +1500: its own two seconds start here.
            h.nowMs = base + 1_500
            h.schedule.onNetworkCapabilitiesChanged(NET_B, internet = true, validated = true)
            assertEquals(base + 1_500, h.schedule.validatedAtMs)
            assertEquals(base + 1_500, h.schedule.lastRecoverySignalAt)
            assertEquals(base + 3_500, h.schedule.recoveryArmedAtMs)

            // A late onLost / onCapabilitiesChanged of A cannot reset or validate B.
            h.nowMs = base + 2_500
            h.schedule.onNetworkLost(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 1_500, h.schedule.validatedAtMs)
            assertEquals(base + 3_500, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 3_499
            h.tick()
            assertEquals("no start before B has been continuously validated for two seconds", 1, h.automaticStarts)
            h.nowMs = base + 3_500
            h.tick()
            assertEquals("exactly one recovery for the new network B", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 3_500, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6: the live networkAvailable query stops confirming the validated period
     * even if no callback is delivered. That is treated as a real loss; after the link comes
     * back, a fresh validated confirmation and a full two seconds are required.
     */
    @Test
    fun liveValidationLossWithoutOnLostRequiresFreshConfirmationAndTwoSeconds() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 2_000, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 1_000
            h.networkAvailable = false
            h.tick()
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            h.nowMs = base + 2_000
            h.tick()
            assertEquals("the old instant cannot start after the live query reported a loss", 1,
                h.automaticStarts)

            // Link is back according to the poll, but no validated confirmation has been
            // delivered yet: a tick alone must not start or count a period from nothing.
            h.nowMs = base + 2_500
            h.networkAvailable = true
            h.tick()
            assertNull(h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(1, h.automaticStarts)

            // The next validated capabilities confirmation counts its two seconds from here.
            h.nowMs = base + 3_000
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 3_000, h.schedule.validatedAtMs)
            assertEquals(base + 5_000, h.schedule.recoveryArmedAtMs)
            h.nowMs = base + 4_999
            h.tick()
            assertEquals(1, h.automaticStarts)
            h.nowMs = base + 5_000
            h.tick()
            assertEquals(2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6: a validated restoration that starts while a check is still in flight is
     * remembered. Its FAILED_NETWORK outcome arms the recovery from the recorded validation
     * instant (the two seconds are already fulfilled when the check lost them). The save is
     * consumed by the recovery start, so the next network failure on the same continuously
     * validated network follows the ordinary five-minute ladder and does not loop.
     */
    @Test
    fun validatedRestorationDuringInFlightCheckIsAppliedByItsNetworkFailureWithoutLoop() {
        val h = Harness(base)
        try {
            h.networkAvailable = false
            val inFlight = CompletableDeferred<UpdateCheckOutcome>()
            h.nextSuspending = { inFlight.await() }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(1, h.schedule.openAttemptCount)
            assertTrue(h.schedule.isInitialDue)
            assertFalse(h.schedule.lastWasNetworkFailure)

            // The check is started while no validated network is confirmed yet. The network
            // is restored and validated during the check, before its outcome exists.
            h.nowMs = base + 1_000
            h.networkAvailable = true
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 1_000, h.schedule.validatedAtMs)
            assertNull("nothing starts before the in-flight check has an outcome",
                h.schedule.recoveryArmedAtMs)
            assertEquals(1, h.automaticStarts)

            h.nowMs = base + 1_500
            inFlight.complete(UpdateCheckOutcome.FAILED_NETWORK)
            assertEquals(0, h.schedule.openAttemptCount)
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            assertTrue(h.schedule.lastWasNetworkFailure)
            assertEquals("the restoration is accounted from its own validated instant",
                base + 3_000, h.schedule.recoveryArmedAtMs)

            h.nextSuspending = null
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.nowMs = base + 2_999
            h.tick()
            assertEquals("no recovery before the remembered two seconds elapse", 1, h.automaticStarts)
            assertEquals(base + 3_000, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 3_000
            h.tick()
            assertEquals("the remembered restoration starts exactly one recovery", 2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 3_000, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            val secondFailureAt = h.nowMs
            assertEquals("the recovery consumed the save: the ordinary 5 minute ladder follows",
                secondFailureAt / 1000 + 300, h.schedule.nextCheckAtSeconds())

            // Duplicates and time alone cannot rebuild the consumed save into a retry loop on
            // the already stable validated network.
            h.nowMs += 10_000
            h.tick()
            assertEquals(2, h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertFalse(h.schedule.signalNetworkRestored())
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(secondFailureAt / 1000 + 300, h.schedule.nextCheckAtSeconds())

            val deadlineMs = (secondFailureAt / 1000 + 300) * 1000
            while (h.nowMs + 500 < deadlineMs) {
                h.nowMs += 500
                h.tick()
            }
            assertEquals("no 500 ms loop before the 5 minute deadline", 2, h.automaticStarts)
            h.nowMs = deadlineMs
            h.tick()
            assertEquals("the ordinary ladder starts the next retry once", 3, h.automaticStarts)
            assertEquals(3, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 900, h.schedule.nextCheckAtSeconds())
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6: a restoration during an in-flight check that then SUCCEEDS is discarded.
     * A later network failure on the same still continuously validated network must not use
     * the stale save and arm a recovery; the ordinary ladder is the only backoff.
     */
    @Test
    fun validatedRestorationDuringInFlightCheckIsDiscardedByItsSuccess() {
        val h = Harness(base)
        try {
            h.networkAvailable = false
            val inFlight = CompletableDeferred<UpdateCheckOutcome>()
            h.nextSuspending = { inFlight.await() }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(1, h.schedule.openAttemptCount)

            h.nowMs = base + 1_000
            h.networkAvailable = true
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 1_000, h.schedule.validatedAtMs)
            assertNull(h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 1_500
            inFlight.complete(UpdateCheckOutcome.SUCCESS)
            assertEquals(0, h.schedule.openAttemptCount)
            assertFalse(h.schedule.lastWasNetworkFailure)
            assertEquals(0, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000, h.schedule.dailyAnchorSeconds)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(h.nowMs / 1000 + daySeconds, h.schedule.nextCheckAtSeconds())

            // A later manual network failure on this same validated network must follow the
            // ordinary ladder: the success cleared the earlier restoration save.
            h.nowMs = base + 10_000
            h.nextSuspending = null
            var manualOutcome: UpdateCheckOutcome? = null
            h.scope.launch {
                manualOutcome = h.schedule.runAttempt(manual = true) { UpdateCheckOutcome.FAILED_NETWORK }
            }
            assertEquals(UpdateCheckOutcome.FAILED_NETWORK, manualOutcome)
            assertTrue(h.schedule.lastWasNetworkFailure)
            assertEquals(1, h.schedule.consecutiveNetworkFailures)
            assertNull("a success discarded the restoration remembered during the check",
                h.schedule.recoveryArmedAtMs)
            assertEquals(h.nowMs / 1000 + 60, h.schedule.nextCheckAtSeconds())
            h.nowMs += 1_000
            h.tick()
            assertEquals("no stale automatic recovery after the success", 1, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6 (close deadlines): the ordinary 1 minute retry is already due, then a fresh
     * validated period starts 1.5 s earlier and arms its recovery for +2 s. The overdue retry
     * must not start at its own deadline and bypass the stability window; exactly one request
     * (the recovery) happens when the fresh two seconds are complete, and no second request
     * follows immediately.
     */
    @Test
    fun overdueOrdinaryRetryWaitsForFreshRecoveryWindowAndStartsOnce() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)

            // The link was lost and comes back at +58.5 s: validated period starts here, the
            // recovery is due at +60.5 s while the ordinary retry is due at +60 s.
            h.nowMs = base + 58_500
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 58_500, h.schedule.validatedAtMs)
            assertEquals(base + 60_500, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 60_000
            assertTrue("the ordinary planner retry deadline is due", h.schedule.isDue())
            h.tick()
            assertEquals("the overdue retry must not bypass the fresh 2 s stability window",
                1, h.automaticStarts)
            assertEquals(base + 60_500, h.schedule.recoveryArmedAtMs)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)

            h.nowMs = base + 60_499
            h.tick()
            assertEquals(1, h.automaticStarts)
            h.nowMs = base + 60_500
            h.tick()
            assertEquals("one check (the recovery) starts when the fresh window completes", 2,
                h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(base + 60_500, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals((base + 60_500) / 1000 + 300, h.schedule.nextCheckAtSeconds())

            h.nowMs = base + 60_600
            h.tick()
            assertEquals("no second request immediately after the single recovery", 2, h.automaticStarts)
        } finally {
            h.close()
        }
    }

    /**
     * B4 review 6 (Busy + coinciding deadlines): at the shared recovery/ordinary-retry
     * deadline a Busy gate starts nothing and keeps the ready attempt at its original
     * instant (not moved, not shifted by 2 s, not lost). Once the gate frees, exactly one
     * check starts; its network failure moves the ladder to five minutes.
     */
    @Test
    fun busyGateAtCoincidingRecoveryAndPlannerDeadlinesStartsOnceAfterRelease() {
        val h = Harness(base)
        try {
            h.next = { UpdateCheckOutcome.FAILED_NETWORK }
            h.tick()
            assertEquals(1, h.automaticStarts)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)

            h.nowMs = base + 58_000
            h.schedule.onNetworkAvailable(NET_A)
            h.schedule.onNetworkCapabilitiesChanged(NET_A, internet = true, validated = true)
            assertEquals(base + 60_000, h.schedule.recoveryArmedAtMs)

            h.nowMs = base + 60_000
            assertTrue("both deadlines are due at this instant", h.schedule.isDue())
            h.gate = { false }
            h.tick()
            assertEquals("a Busy gate at the coinciding deadlines starts nothing", 1, h.automaticStarts)
            assertEquals("the ready recovery keeps its original instant while Busy",
                base + 60_000, h.schedule.recoveryArmedAtMs)
            assertNull(h.schedule.lastRecoveryAttemptAt)
            assertEquals(base / 1000 + 60, h.schedule.retryAtSeconds)
            repeat(4) {
                h.nowMs += 500
                h.tick()
                assertEquals(1, h.automaticStarts)
                assertEquals(base + 60_000, h.schedule.recoveryArmedAtMs)
                assertNull(h.schedule.lastRecoveryAttemptAt)
            }
            assertTrue(h.schedule.isDue())

            h.gate = { true }
            h.nowMs += 500
            h.tick()
            assertEquals("after the gate frees exactly one check starts for both deadlines", 2,
                h.automaticStarts)
            assertNull(h.schedule.recoveryArmedAtMs)
            assertEquals(h.nowMs, h.schedule.lastRecoveryAttemptAt)
            assertEquals(2, h.schedule.consecutiveNetworkFailures)
            assertEquals(h.nowMs / 1000 + 300, h.schedule.nextCheckAtSeconds())

            h.nowMs += 500
            h.tick()
            assertEquals("no second request for the coinciding deadlines", 2, h.automaticStarts)
        } finally {
            h.close()
        }
    }
}
