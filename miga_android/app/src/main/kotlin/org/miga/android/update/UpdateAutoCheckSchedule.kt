package org.miga.android.update

import kotlinx.coroutines.CancellationException

/**
 * Result of one actually started update check attempt (MIGA-22 B4, D2).
 *
 * SUCCESS / NO_UPDATE / FAILED_NETWORK / FAILED_OTHER are real results and move the normal
 * schedule. CANCELLED and BUSY are not results: they never move a deadline.
 */
internal enum class UpdateCheckOutcome {
    /** A verified, fresh, applicable offer is available. */
    SUCCESS,

    /** The source answered with no newer/applicable release (downgrade / platform). */
    NO_UPDATE,

    /** Transport failure: the bounded 1/5/15/60 minute retry ladder. */
    FAILED_NETWORK,

    /** Policy / state / authenticity failure: the normal 24 h non-network postponement. */
    FAILED_OTHER,

    /** The check was cancelled before it produced a result: no deadline may move. */
    CANCELLED,

    /** A check was requested while another operation owns the gate: no deadline may move. */
    BUSY;

    companion object {
        /**
         * Maps the failure code of an actually started check to its schedule outcome. This is
         * the single mapping used by the check-attempt funnel and it does NOT depend on the
         * source origin having been resolved: a failing effectiveSource() is accounted too.
         */
        fun forFailure(code: String?): UpdateCheckOutcome = when {
            code == UpdateCodes.CANCELLED -> CANCELLED
            code == UpdateCodes.DOWNGRADE || code == UpdateCodes.PLATFORM -> NO_UPDATE
            UpdateAutoCheckRules.isNetworkFailure(code) -> FAILED_NETWORK
            else -> FAILED_OTHER
        }

        /** A generic (non-UpdateException) check failure is reported as UPD_FETCH. */
        fun forGenericFailure(): UpdateCheckOutcome = FAILED_NETWORK
    }
}

/**
 * Single long-lived owner of the automatic update check schedule (MIGA-22 B4, D2).
 *
 * The coordinator starts every check (automatic or manual) through [runAttempt] /
 * [beginAttempt] and reports its outcome through [finishAttempt] exactly once. An exception
 * before the source origin is resolved is still one outcome, so the startup check cannot be
 * restarted on every 500 ms tick: the normal planner decides when the next automatic attempt
 * is due (24 h after success / no-update, the 1/5/15/60 minute ladder after network failures,
 * 24 h after a non-network failure, and not before the same policy allows it).
 *
 * Busy (the gate could not be acquired) and cancellation are not results and never move any
 * deadline. A manual check is never gated by this schedule; its real outcome is accounted
 * exactly once like any other started check (same policy as the Windows scheduler).
 *
 * The state is guarded by [lock] because Android's network callback can signal a restored
 * link from another thread. Pure Kotlin: the wall clock and network availability are
 * injected so the loop is covered by JVM tests with controlled time.
 */
internal class UpdateAutoCheckSchedule(
    private val clock: () -> Long = { System.currentTimeMillis() },
    private val networkAvailable: () -> Boolean = { true },
) {
    /** One started check attempt; pass it back to [finishAttempt] exactly once. */
    internal class Attempt internal constructor(val id: Long, val manual: Boolean)

    private val lock = Any()
    private val planner = UpdateAutoCheckPlanner()
    private var recoveryAtMs: Long? = null
    /**
     * Instant the last validated-network signal was accepted and the recovery was armed
     * (MIGA-22 P2). It is recorded at arming time, not at the actual start, so repeated
     * validated callbacks inside the one-minute suppression window are ignored and cannot
     * move an already planned recovery.
     */
    private var lastRecoverySignalAtMs: Long? = null
    /** Instant the pending recovery was actually admitted and its check started (MIGA-22 B-1). */
    private var lastRecoveryAttemptAtMs: Long? = null
    private var nextAttemptId = 0L
    private val openAttempts = mutableSetOf<Long>()

    val isInitialDue: Boolean get() = synchronized(lock) { planner.isInitialDue }
    val consecutiveNetworkFailures: Int get() = synchronized(lock) { planner.consecutiveNetworkFailures }
    val lastWasNetworkFailure: Boolean get() = synchronized(lock) { planner.lastWasNetworkFailure }
    val dailyAnchorSeconds: Long? get() = synchronized(lock) { planner.dailyAnchor }
    val retryAtSeconds: Long? get() = synchronized(lock) { planner.retryAt }
    val lastCompletedAtSeconds: Long? get() = synchronized(lock) { planner.lastCompletedAtSeconds }

    /** Number of started attempts whose outcome has not been reported yet (diagnostics/tests). */
    val openAttemptCount: Int get() = synchronized(lock) { openAttempts.size }

    fun nextCheckAtSeconds(): Long = synchronized(lock) { planner.nextCheckAtSeconds(clock() / 1000) }

    fun isDue(): Boolean = synchronized(lock) { planner.isDue(clock() / 1000) }

    /**
     * One tick of the 500 ms wall-clock loop used by [UpdateCoordinator.startAutomaticChecks]:
     *  - an armed network-recovery attempt (2 s after Android reported validated connectivity)
     *    starts once, with the normal start gates. The armed recovery is cleared only after
     *    [startAutomatic] reports that the check was really started (B-1): a Busy gate or a
     *    refused start keeps it pending for the next tick, and a failed start is not a
     *    recovery attempt;
     *  - otherwise the planner decides: startup is due, then the 24 h daily anchor and the
     *    bounded network retry ladder;
     *  - at most one check starts per tick; a Busy gate ([canStart] false) is not an outcome:
     *    nothing is observed and the next tick re-evaluates the same unchanged state.
     *
     * [startAutomatic] returns true only when a check attempt was actually registered
     * (UpdateCoordinator.startCheck has its own admission gate that may still refuse after
     * [canStart] returned true). A refused start leaves the recovery armed and records no
     * recovery attempt.
     */
    fun automaticTick(canStart: () -> Boolean, startAutomatic: () -> Boolean) {
        var start = false
        var recoveryStart = false
        var recoveryCandidate: Long? = null
        synchronized(lock) {
            val nowMs = clock()
            if (recoveryAtMs != null && !planner.lastWasNetworkFailure) {
                // Another real outcome already answered the recovery (e.g. a manual success).
                recoveryAtMs = null
            }
            val recovery = recoveryAtMs
            // Link not validated yet: keep the armed recovery. Each tick re-checks
            // networkAvailable(); no check is sent while the link is down.
            val recoveryReady = recovery != null && nowMs >= recovery && networkAvailable()
            if (recoveryReady || planner.isDue(nowMs / 1000)) {
                if (canStart()) {
                    start = true
                    recoveryStart = recoveryReady
                    recoveryCandidate = recovery
                }
            }
        }
        if (!start) return
        val started = startAutomatic()
        if (started && recoveryStart) {
            synchronized(lock) {
                // Consume the pending recovery only now that the check really started.
                if (recoveryAtMs == recoveryCandidate) recoveryAtMs = null
                lastRecoveryAttemptAtMs = clock()
            }
        }
    }

    /** Registers a started check so its outcome can be accounted exactly once. */
    fun beginAttempt(manual: Boolean): Attempt = synchronized(lock) {
        nextAttemptId += 1
        Attempt(nextAttemptId, manual).also { openAttempts += it.id }
    }

    /**
     * Accounts the outcome of a started attempt. Returns true for the first report of an open
     * attempt; a duplicate/late report for the same attempt is ignored (never double-counted).
     * Busy/cancelled attempts are removed without touching any deadline.
     */
    fun finishAttempt(attempt: Attempt, outcome: UpdateCheckOutcome): Boolean = synchronized(lock) {
        if (!openAttempts.remove(attempt.id)) return false
        val nowSeconds = clock() / 1000
        // A real outcome of a manual check is a real check result for the schedule too (the
        // same policy as the Windows scheduler); `attempt.manual` only records who started
        // it. Manual start itself is never gated by the planner/backoff (UpdateCoordinator.check).
        when (outcome) {
            UpdateCheckOutcome.SUCCESS, UpdateCheckOutcome.NO_UPDATE -> planner.observeSuccess(nowSeconds)
            UpdateCheckOutcome.FAILED_NETWORK -> planner.observeFailure(nowSeconds, network = true)
            UpdateCheckOutcome.FAILED_OTHER -> planner.observeFailure(nowSeconds, network = false)
            UpdateCheckOutcome.CANCELLED, UpdateCheckOutcome.BUSY -> Unit
        }
        // A real outcome that ends the network-failure state makes the pending recovery
        // unnecessary (e.g. a manual check succeeded while the automatic gate was busy).
        if (!planner.lastWasNetworkFailure) recoveryAtMs = null
        true
    }

    /**
     * Runs one check attempt and reports its outcome exactly once, including when the body
     * throws before any source origin was resolved. CancellationException is never swallowed:
     * the attempt is reported as CANCELLED (not a result -> no deadline moves) and rethrown.
     * An unexpected throwable is reported as CANCELLED as well because no completed outcome
     * exists; the caller's job still fails visibly.
     */
    suspend fun runAttempt(manual: Boolean, body: suspend () -> UpdateCheckOutcome): UpdateCheckOutcome {
        val attempt = beginAttempt(manual)
        var outcome = UpdateCheckOutcome.CANCELLED
        try {
            outcome = body()
            return outcome
        } catch (cancelled: CancellationException) {
            throw cancelled
        } finally {
            finishAttempt(attempt, outcome)
        }
    }

    /**
     * Android reported validated connectivity. After a network failure arm exactly one
     * recovery attempt 2 s later. The suppression instant is recorded when the signal is
     * accepted, not at the actual start (P2): repeated validated callbacks within one minute
     * are ignored and never move an already planned recovery. A real loss resets that
     * suppression ([onNetworkLost]) so the next real restoration may arm a fresh 2 s window.
     * A qualified new signal while a recovery is already armed keeps the earliest instant.
     * Returns true only when a new recovery was armed (for the coordinator log).
     */
    fun signalNetworkRestored(): Boolean = synchronized(lock) {
        if (!planner.lastWasNetworkFailure) return false
        if (recoveryAtMs != null) return false
        val now = clock()
        val last = lastRecoverySignalAtMs
        if (last != null && (now < last || now - last < RECOVERY_SIGNAL_INTERVAL_MS)) return false
        lastRecoverySignalAtMs = now
        recoveryAtMs = now + RECOVERY_DELAY_MS
        true
    }

    /**
     * The link was lost: drop an armed (not yet consumed) recovery and forget the signal
     * suppression, so the next validated signal after this real loss may arm a fresh 2 s
     * recovery. Without a loss, validated duplicates stay suppressed for one minute.
     */
    fun onNetworkLost() = synchronized(lock) {
        recoveryAtMs = null
        lastRecoverySignalAtMs = null
    }

    /** Test/diagnostics view of the armed recovery instant. */
    val recoveryArmedAtMs: Long? get() = synchronized(lock) { recoveryAtMs }

    /** Test/diagnostics view of the instant the last validated-network signal was accepted. */
    val lastRecoverySignalAt: Long? get() = synchronized(lock) { lastRecoverySignalAtMs }

    /** Test/diagnostics view of the instant the last pending recovery was actually started. */
    val lastRecoveryAttemptAt: Long? get() = synchronized(lock) { lastRecoveryAttemptAtMs }

    private companion object {
        const val RECOVERY_DELAY_MS = 2_000L
        const val RECOVERY_SIGNAL_INTERVAL_MS = 60_000L
    }
}
