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
 * B4 review 6: an Android network callback is only a *confirmation* that the current default
 * network currently has INTERNET && VALIDATED. The scheduler itself tracks the continuous
 * validated period of that network on [monotonicClock] (elapsedRealtime in production):
 *  - [onNetworkAvailable] announces a new default network and resets stability, but never
 *    validates it by itself (onAvailable can arrive before capabilities are validated);
 *  - [onNetworkCapabilitiesChanged] confirms or revokes INTERNET && VALIDATED for the current
 *    network. Losing either capability resets the period even when no onLost is delivered;
 *  - [onNetworkLost] resets only the matching current network; events from an old network are
 *    ignored, so a late onLost/onCapabilitiesChanged of a replaced network cannot reset or
 *    validate the new one.
 * A recovery attempt is armed only after the planner is in the network-failure state and a
 * new validated period has started. Its start requires the *continuous* validated period to
 * be at least two seconds old; losing the network or a capability during that window clears
 * the armed attempt and the next confirmation starts a fresh two-second measure. Repeated
 * suitable callbacks on the same continuously validated network are duplicates: they never
 * move the deadline and never arm another recovery. A real loss/capability removal/network
 * switch resets that suppression, so the next genuine validation does arm a fresh attempt.
 *
 * A validation that starts while a check is in flight is remembered. If that attempt ends
 * FAILED_NETWORK, the recovery is armed from the recorded validation instant (already two
 * seconds old or more at once); a successful/non-network result discards it. The save is
 * consumed only by a recovery check that really starts, so a subsequent FAILED_NETWORK on
 * the same already validated network only moves the ordinary 1/5/15/60 minute ladder and
 * cannot produce a tight recovery loop.
 *
 * The state is guarded by [lock] because Android's network callback can signal from another
 * thread. Pure Kotlin: the wall clock, monotonic clock and network availability are injected
 * so the loop is covered by JVM tests with controlled time.
 */
internal class UpdateAutoCheckSchedule(
    private val clock: () -> Long = { System.currentTimeMillis() },
    private val networkAvailable: () -> Boolean = { true },
    private val monotonicClock: () -> Long = clock,
) {
    /** One started check attempt; pass it back to [finishAttempt] exactly once. */
    internal class Attempt internal constructor(val id: Long, val manual: Boolean)

    private val lock = Any()
    private val planner = UpdateAutoCheckPlanner()
    /** Monotonic deadline of the armed recovery attempt (null when none is armed). */
    private var recoveryAtMs: Long? = null
    /** Monotonic instant the current continuous validated period began (B4 review 6). */
    private var validatedSinceMs: Long? = null
    /** Current default network announced by onAvailable; null when no network is tracked. */
    private var currentNetworkId: Long? = null
    /**
     * Monotonic instant the last validated period was confirmed. It is recorded when the
     * period starts, not at the actual start and not on every duplicate callback.
     */
    private var lastRecoverySignalAtMs: Long? = null
    /** Instant the pending recovery was actually admitted and its check started (MIGA-22 B-1). */
    private var lastRecoveryAttemptAtMs: Long? = null
    /**
     * A validated period started while a check attempt was in flight (or while the planner
     * was in a network-failure state). It is consulted by the FAILED_NETWORK outcome and
     * cleared by a recovery start or a real non-network outcome.
     */
    private var restorationPending = false
    private var nextAttemptId = 0L
    private val openAttempts = mutableSetOf<Long>()

    val isInitialDue: Boolean get() = synchronized(lock) { planner.isInitialDue }
    val consecutiveNetworkFailures: Int get() = synchronized(lock) { planner.consecutiveNetworkFailures }
    val lastWasNetworkFailure: Boolean get() = synchronized(lock) { planner.lastWasNetworkFailure }
    val dailyAnchorSeconds: Long? get() = synchronized(lock) { planner.dailyAnchor }
    val retryAtSeconds: Long? get() = synchronized(lock) { planner.retryAt }
    val lastCompletedAtSeconds: Long? get() = synchronized(lock) { planner.lastCompletedAtSeconds }
    /** Monotonic start of the current continuous INTERNET && VALIDATED period (diagnostics/tests). */
    val validatedAtMs: Long? get() = synchronized(lock) { validatedSinceMs }

    /** Number of started attempts whose outcome has not been reported yet (diagnostics/tests). */
    val openAttemptCount: Int get() = synchronized(lock) { openAttempts.size }

    fun nextCheckAtSeconds(): Long = synchronized(lock) { planner.nextCheckAtSeconds(clock() / 1000) }

    fun isDue(): Boolean = synchronized(lock) { planner.isDue(clock() / 1000) }

    /**
     * Android announced a new default network. Its capabilities may not be confirmed yet,
     * so this never validates it and never arms a recovery. A different network resets the
     * stability of the previous one (a switch is a real connectivity change), and any late
     * event of the old network is ignored because its id is no longer the current one.
     */
    fun onNetworkAvailable(networkId: Long) {
        synchronized(lock) {
            if (currentNetworkId == networkId) return@synchronized
            currentNetworkId = networkId
            resetNetworkStabilityLocked()
        }
    }

    /**
     * Capabilities of the current default network. Only a network that was announced by
     * [onNetworkAvailable] and is still current is accepted; a callback of a replaced
     * network is a late event and changes nothing. INTERNET && VALIDATED starts a new
     * continuous period (from the first such confirmation), any missing capability revokes
     * it immediately even without an onLost callback.
     */
    fun onNetworkCapabilitiesChanged(networkId: Long, internet: Boolean, validated: Boolean) {
        synchronized(lock) {
            if (networkId != currentNetworkId) return@synchronized
            if (internet && validated) confirmValidatedLocked(monotonicClock())
            else resetNetworkStabilityLocked()
        }
    }

    /** The current default network was lost; a late onLost of another network is ignored. */
    fun onNetworkLost(networkId: Long) {
        synchronized(lock) {
            if (networkId != currentNetworkId) return@synchronized
            currentNetworkId = null
            resetNetworkStabilityLocked()
        }
    }

    /**
     * Single-network convenience entry (previous contract of this pure class): the current
     * (or an implicit default) network was confirmed as available. It is equivalent to an
     * onCapabilitiesChanged with INTERNET && VALIDATED for the tracked network. Production
     * Android callbacks use the explicit network-id methods above.
     */
    fun signalNetworkRestored(): Boolean = synchronized(lock) {
        if (currentNetworkId == null) currentNetworkId = SINGLE_NETWORK_ID
        confirmValidatedLocked(monotonicClock())
    }

    /** Single-network convenience for [onNetworkLost]: drop the current validated period. */
    fun onNetworkLost() {
        synchronized(lock) {
            currentNetworkId = null
            resetNetworkStabilityLocked()
        }
    }

    /**
     * One tick of the 500 ms wall-clock loop used by [UpdateCoordinator.startAutomaticChecks]:
     *  - a validated network that is no longer suitable according to the live
     *    [networkAvailable] query is treated as lost even without a callback (defensive);
     *  - an armed recovery starts only once the validated period is at least 2 s old on the
     *    monotonic clock and the link is still validated. Its start is cleared only after
     *    [startAutomatic] reports that the check was really started (B-1): a Busy gate or a
     *    refused start keeps it pending for the next tick, and a failed start is not a
     *    recovery attempt;
     *  - while a recovery is armed its 2 s stability window takes precedence over the
     *    ordinary planner retry, so an overdue normal retry cannot bypass the fresh two
     *    seconds or produce a second immediate request;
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
            val nowMono = monotonicClock()
            if (validatedSinceMs != null && !networkAvailable()) {
                // The live query no longer confirms the period: count from a fresh validation.
                resetNetworkStabilityLocked()
            }
            if (recoveryAtMs != null && !planner.lastWasNetworkFailure) {
                // Another real outcome already answered the recovery (e.g. a manual success).
                recoveryAtMs = null
                restorationPending = false
            }
            val recovery = recoveryAtMs
            val stabilityHeld = validatedSinceMs?.let { nowMono - it >= RECOVERY_DELAY_MS } == true
            // Link not validated yet or the 2 s window not yet continuous: keep the armed
            // recovery. Each tick re-evaluates the unchanged deadline and the live query.
            val recoveryReady = recovery != null && nowMono >= recovery && stabilityHeld && networkAvailable()
            // While a fresh validated period is still aging, the recovery will serve as the
            // retry: the planner's overdue deadline must not start an immediate second request.
            val plannerReady = recovery == null && planner.isDue(clock() / 1000)
            if (recoveryReady || plannerReady) {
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
                restorationPending = false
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
     * Busy/cancelled attempts are removed without touching any deadline or pending restoration.
     */
    fun finishAttempt(attempt: Attempt, outcome: UpdateCheckOutcome): Boolean = synchronized(lock) {
        if (!openAttempts.remove(attempt.id)) return false
        val nowSeconds = clock() / 1000
        // A real outcome of a manual check is a real check result for the schedule too (the
        // same policy as the Windows scheduler); `attempt.manual` only records who started
        // it. Manual start itself is never gated by the planner/backoff (UpdateCoordinator.check).
        when (outcome) {
            UpdateCheckOutcome.SUCCESS, UpdateCheckOutcome.NO_UPDATE -> {
                planner.observeSuccess(nowSeconds)
                recoveryAtMs = null
                restorationPending = false
            }
            UpdateCheckOutcome.FAILED_NETWORK -> {
                planner.observeFailure(nowSeconds, network = true)
                // A validation that began during this check is the restoration this failure
                // answers: arm from its recorded instant, not from a new 2 s delay after the
                // result. Without such a restoration the ordinary ladder takes over.
                if (recoveryAtMs == null && restorationPending && validatedSinceMs != null) {
                    armRecoveryLocked()
                }
            }
            UpdateCheckOutcome.FAILED_OTHER -> {
                planner.observeFailure(nowSeconds, network = false)
                recoveryAtMs = null
                restorationPending = false
            }
            UpdateCheckOutcome.CANCELLED, UpdateCheckOutcome.BUSY -> Unit
        }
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

    /** Test/diagnostics view of the armed recovery instant (monotonic clock). */
    val recoveryArmedAtMs: Long? get() = synchronized(lock) { recoveryAtMs }

    /** Test/diagnostics view of the instant the current validated period was accepted. */
    val lastRecoverySignalAt: Long? get() = synchronized(lock) { lastRecoverySignalAtMs }

    /** Test/diagnostics view of the instant the last pending recovery was actually started. */
    val lastRecoveryAttemptAt: Long? get() = synchronized(lock) { lastRecoveryAttemptAtMs }

    private fun confirmValidatedLocked(nowMono: Long): Boolean {
        // A suitable callback for the already validated current network is a duplicate. It
        // must neither move the recorded start nor arm another recovery, regardless of how
        // much time passed: only a real loss/revocation/switch ends this continuous period.
        if (validatedSinceMs != null) return false
        validatedSinceMs = nowMono
        lastRecoverySignalAtMs = nowMono
        restorationPending = planner.lastWasNetworkFailure || openAttempts.isNotEmpty()
        return armRecoveryLocked()
    }

    private fun armRecoveryLocked(): Boolean {
        if (!planner.lastWasNetworkFailure) return false
        val since = validatedSinceMs ?: return false
        if (recoveryAtMs != null) return false
        recoveryAtMs = since + RECOVERY_DELAY_MS
        return true
    }

    /** A real loss, capability revocation or network switch always ends the period. */
    private fun resetNetworkStabilityLocked() {
        validatedSinceMs = null
        recoveryAtMs = null
        lastRecoverySignalAtMs = null
        restorationPending = false
    }

    private companion object {
        const val RECOVERY_DELAY_MS = 2_000L
        const val SINGLE_NETWORK_ID = 0L
    }
}
