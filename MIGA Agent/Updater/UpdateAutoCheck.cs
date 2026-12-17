using System;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// Pure automatic-check schedule (MIGA-22 B4).
    ///  * startup is always due (last-check stores only a status, not a verified offer);
    ///  * a successful check starts the 24 h daily interval;
    ///  * a network failure retries after 1, 5, 15 and then every 60 minutes;
    ///  * a failure never moves the daily anchor forward; Busy is not a result at all.
    /// The reminder schedule (24 h from the rendered card) is a separate clock in the UI.
    /// </summary>
    public sealed class UpdateAutoCheckPlanner
    {
        public static readonly TimeSpan[] NetworkRetryDelays =
        {
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)
        };
        public static readonly TimeSpan DailyInterval = TimeSpan.FromHours(24);

        private DateTimeOffset? dailyAnchor;
        private DateTimeOffset? retryAt;
        private bool initialDue = true;

        public int ConsecutiveNetworkFailures { get; private set; }
        public bool LastWasNetworkFailure { get; private set; }
        public DateTimeOffset? LastCompletedAt { get; private set; }
        public DateTimeOffset? DailyAnchor => dailyAnchor;
        public DateTimeOffset? RetryAt => retryAt;
        public bool InitialCheckDue => initialDue;

        public static TimeSpan RetryDelay(int consecutiveFailures) =>
            NetworkRetryDelays[Math.Clamp(consecutiveFailures - 1, 0, NetworkRetryDelays.Length - 1)];

        public static bool IsNetworkFailure(UpdateCheckResult result) =>
            result.Status == UpdateCheckStatus.Failed && result.Failure is { } failure &&
            failure.WireCode is "UPD_SOURCE_UNREACHABLE" or "UPD_TLS" or "UPD_FETCH";

        /// <summary>Busy is ignored: it is neither a success nor a failure and changes no deadline.</summary>
        public void Observe(UpdateCheckResult result, DateTimeOffset now)
        {
            if (result.Status == UpdateCheckStatus.Busy) return;
            initialDue = false;
            LastCompletedAt = now;
            if (result.Status == UpdateCheckStatus.Failed)
            {
                if (IsNetworkFailure(result))
                {
                    ConsecutiveNetworkFailures++;
                    LastWasNetworkFailure = true;
                    retryAt = now + RetryDelay(ConsecutiveNetworkFailures);
                }
                else
                {
                    ConsecutiveNetworkFailures = 0;
                    LastWasNetworkFailure = false;
                    // A non-network failure is not put on the fast network retry ladder, and
                    // it must not move the daily anchor established by an earlier success.
                    retryAt = now + DailyInterval;
                }
            }
            else
            {
                ConsecutiveNetworkFailures = 0;
                LastWasNetworkFailure = false;
                retryAt = null;
                dailyAnchor = now;
            }
        }

        /// <summary>
        /// Next automatic check. The daily deadline is computed from the last successful check
        /// (or manual success), never from a failure retry; a past daily deadline never causes
        /// a tight loop because the pending retry deadline takes over.
        /// </summary>
        public DateTimeOffset NextCheckAt(DateTimeOffset now)
        {
            if (initialDue) return now;
            DateTimeOffset? next = retryAt;
            if (dailyAnchor is { } anchor)
            {
                var daily = anchor + DailyInterval;
                if (daily > now) next = next is { } existing && existing < daily ? existing : daily;
            }
            if (next is { } value) return value;
            if (LastCompletedAt is { } completed) return completed + DailyInterval;
            return now;
        }

        public bool IsDue(DateTimeOffset now) => now >= NextCheckAt(now);
    }

    /// <summary>
    /// Runs the automatic checks while MIGA is open. The scheduler ticks from the wall clock
    /// (so a clock moved backwards or forwards is handled by the next tick) but only invokes
    /// the coordinator when the planner says a check is due. Network restoration after a
    /// network failure arms exactly one retry after at least two seconds of *continuous*
    /// availability of the current link. Availability is tracked from the first confirmation
    /// (start/available signal) and any observed loss -- an availability event or the live
    /// networkAvailable() query returning false on a tick -- ends the period immediately and
    /// drops an armed recovery; after such a loss the two seconds are counted again from the
    /// next confirmation. Duplicate available signals on the same continuous period never
    /// move the deadline and never arm another recovery. Nothing is downloaded.
    /// </summary>
    public sealed class UpdateCheckScheduler : IDisposable
    {
        private readonly UpdateCoordinator coordinator;
        private readonly Func<DateTimeOffset> clock;
        private readonly Func<bool> networkAvailable;
        private readonly TimeSpan tickInterval;
        private readonly TimeSpan recoveryDelay;
        private readonly Timer timer;
        private readonly object gate = new();
        private readonly UpdateAutoCheckPlanner planner = new();
        private int running;
        private int started;
        private int disposed;
        private DateTimeOffset? recoveryAt;
        private DateTimeOffset? availableSince;
        private bool? observedAvailable;
        private bool restorationPending;
        private long completedOutcomes;
        private UpdateCheckResult? lastResult;
        private int presenceWakeSignals;

        public UpdateCheckScheduler(UpdateCoordinator coordinator, Func<DateTimeOffset>? clock = null,
            Func<bool>? networkAvailable = null, TimeSpan? tickInterval = null, TimeSpan? recoveryDelay = null)
        {
            this.coordinator = coordinator;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
            this.networkAvailable = networkAvailable ?? (() => NetworkInterface.GetIsNetworkAvailable());
            this.tickInterval = tickInterval ?? TimeSpan.FromSeconds(1);
            this.recoveryDelay = recoveryDelay ?? TimeSpan.FromSeconds(2);
            timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
            coordinator.CheckFinished += OnCheckFinished;
        }

        public UpdateCheckResult? LastResult
        {
            get { lock (gate) return lastResult; }
        }

        public UpdateAutoCheckPlanner Planner
        {
            get { lock (gate) return planner; }
        }

        /// <summary>Number of presence-wake notifications delivered (window restored/activated).</summary>
        internal int PresenceWakeSignals => Volatile.Read(ref presenceWakeSignals);

        public DateTimeOffset NextCheckAt
        {
            get
            {
                lock (gate) return planner.NextCheckAt(clock());
            }
        }

        /// <summary>Diagnostics/tests: instant the armed recovery is due, or null.</summary>
        public DateTimeOffset? RecoveryArmedAt
        {
            get
            {
                lock (gate) return recoveryAt;
            }
        }

        /// <summary>Diagnostics/tests: start of the current continuous available period.</summary>
        public DateTimeOffset? AvailableSince
        {
            get
            {
                lock (gate) return availableSince;
            }
        }

        /// <summary>Starts the startup check and the wall-clock tick. Idempotent.</summary>
        public void Start()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (Interlocked.Exchange(ref started, 1) != 0) return;
            lock (gate) observedAvailable = networkAvailable();
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            timer.Change(0, Math.Max(1, (int)Math.Ceiling(tickInterval.TotalMilliseconds)));
        }

        /// <summary>
        /// Window shown / restored from the taskbar or Android RESUMED: reuse a fresh verified
        /// offer in memory; otherwise let the scheduler issue a check when one is due. Backoff
        /// and the daily deadline are still respected; an explicit manual check is not gated.
        /// </summary>
        public void OnPresenceWake(bool hasReusableOffer)
        {
            Interlocked.Increment(ref presenceWakeSignals);
            if (hasReusableOffer || Volatile.Read(ref disposed) != 0) return;
            DateTimeOffset now;
            bool due;
            lock (gate)
            {
                now = clock();
                // A fresh validated-available period has priority over an overdue ordinary
                // retry: it must age two seconds first, and that single recovery serves as
                // the retry. Do not let a presence wake bypass this stability window.
                due = recoveryAt == null && planner.IsDue(now);
            }
            if (due) _ = RunCheckAsync();
        }

        private void OnCheckFinished(UpdateCheckResult result)
        {
            if (result.Status == UpdateCheckStatus.Busy) return;
            lock (gate)
            {
                planner.Observe(result, clock());
                completedOutcomes++;
                lastResult = result;
                if (!planner.LastWasNetworkFailure)
                {
                    recoveryAt = null;
                    restorationPending = false;
                }
                else if (recoveryAt == null && restorationPending && availableSince != null)
                {
                    // A validation that started during the in-flight check answers this
                    // network failure. Its two seconds are counted from that confirmation,
                    // not from the result; without such a restoration the ladder takes over.
                    ArmRecoveryLocked();
                }
            }
            UpdateLog.Info($"automatic/handled check finished status={result.Status} " +
                           $"code={result.Failure?.WireCode ?? "OK"} source={coordinator.CurrentSource.Origin}");
        }

        private void Tick()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            DateTimeOffset now;
            bool recoveryReady = false;
            bool due = false;
            lock (gate)
            {
                now = clock();
                var available = networkAvailable();
                if (!available)
                {
                    if (observedAvailable != false || availableSince != null || recoveryAt != null)
                        ResetAvailabilityLocked();
                    observedAvailable = false;
                }
                else
                {
                    if (observedAvailable == false && availableSince == null)
                        StartAvailablePeriodLocked(now);
                    observedAvailable = true;
                }
                if (recoveryAt is { } recovery)
                {
                    if (!planner.LastWasNetworkFailure)
                    {
                        // A later check already answered the recovery (e.g. a manual success).
                        recoveryAt = null;
                        restorationPending = false;
                    }
                    else if (availableSince != null && now >= recovery && available)
                    {
                        // The recovery is consumed only by RunCheckAsync once it actually
                        // starts a check. A busy gate, an in-flight scheduler check or a
                        // link whose fresh period has not yet lived two seconds keeps it
                        // armed for the next tick.
                        recoveryReady = true;
                    }
                }
                // While a fresh available period is still aging, the armed recovery will
                // serve as the retry: an overdue ordinary retry must not start an immediate
                // second request at (or near) the recovery deadline.
                due = recoveryAt == null && planner.IsDue(now);
            }
            if (recoveryReady) _ = RunCheckAsync(consumeRecovery: true);
            else if (due) _ = RunCheckAsync();
        }

        private async Task RunCheckAsync(bool consumeRecovery = false)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (Interlocked.Exchange(ref running, 1) == 1) return;
            var consumed = false;
            DateTimeOffset? consumedRecovery = null;
            long outcomeEpoch = 0;
            try
            {
                // Busy is not a result and is never handed to the planner. The next tick will
                // try again without moving the daily or retry deadline. A still-armed
                // recovery is kept by Tick when the gate is busy.
                if (coordinator.CheckGate.IsBusy) return;
                if (consumeRecovery)
                {
                    lock (gate)
                    {
                        consumedRecovery = recoveryAt;
                        recoveryAt = null;
                        restorationPending = false;
                        consumed = consumedRecovery != null;
                        outcomeEpoch = completedOutcomes;
                    }
                }
                var result = await coordinator.CheckAsync(CancellationToken.None).ConfigureAwait(false);
                if (result.Status == UpdateCheckStatus.Busy && consumed)
                {
                    // Lost the race for the shared gate after consuming the recovery (a
                    // manual check started in between). Busy is not a result: restore the
                    // ready attempt at its original instant instead of restarting its two
                    // second stability window. The next tick starts it when the gate is free.
                    RestoreConsumedRecovery(consumed, consumedRecovery, outcomeEpoch);
                }
                if (result.Status != UpdateCheckStatus.Busy)
                {
                    lock (gate) lastResult = result;
                }
            }
            catch (OperationCanceledException)
            {
                RestoreConsumedRecovery(consumed, consumedRecovery, outcomeEpoch);
            }
            catch (Exception error)
            {
                RestoreConsumedRecovery(consumed, consumedRecovery, outcomeEpoch);
                UpdateLog.Warn("automatic update check failed: " + error.Message);
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
            }
        }

        /// <summary>
        /// A recovery was consumed just before a check start was refused (Busy race) or did
        /// not produce any result (cancellation/exception). Keep the ready attempt pending at
        /// its original instant when the planner still expects a recovery. A real FAILED_NETWORK
        /// result is observed by OnCheckFinished and does not come here, so the save cannot
        /// become a recovery loop on an already stable network.
        /// </summary>
        private void RestoreConsumedRecovery(bool consumed, DateTimeOffset? consumedRecovery, long outcomeEpoch)
        {
            if (!consumed) return;
            lock (gate)
            {
                // If a real non-Busy outcome was already observed after consuming (the planner
                // epoch changed), that result owns the schedule: never restore a recovery on
                // top of it (a FAILED_NETWORK must only move the ordinary ladder).
                if (completedOutcomes == outcomeEpoch &&
                    planner.LastWasNetworkFailure && recoveryAt == null && availableSince != null)
                {
                    recoveryAt = consumedRecovery ?? availableSince + recoveryDelay;
                    restorationPending = true;
                }
            }
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            ObserveAvailability(args.IsAvailable);
        }

        /// <summary>
        /// Same entry as NetworkChange.NetworkAvailabilityChanged (public for isolated tests).
        /// false is a real availability loss (not Busy): it ends the continuous period and
        /// drops an armed recovery, so the next true starts a fresh two-second measure. true
        /// on an already continuously available period is a duplicate and never moves it.
        /// </summary>
        public void ObserveNetworkAvailability(bool available)
        {
            ObserveAvailability(available);
        }

        private void ObserveAvailability(bool available)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            var schedule = false;
            lock (gate)
            {
                var now = clock();
                observedAvailable = available;
                if (!available)
                {
                    ResetAvailabilityLocked();
                    return;
                }
                if (availableSince == null)
                {
                    StartAvailablePeriodLocked(now);
                    schedule = recoveryAt != null;
                }
            }
            if (schedule) UpdateLog.Info($"network restored; one update check armed in {recoveryDelay.TotalSeconds:0.#} s");
        }

        /// <summary>
        /// Availability confirmation (event or isolated test). A new continuous period starts
        /// only when none is active; repeated true on the same period is ignored. When the
        /// planner is in the network-failure state the recovery is armed at the period start
        /// plus the configured delay; a confirmation during an in-flight check is remembered
        /// for that attempt's FAILED_NETWORK outcome.
        /// </summary>
        public void NotifyNetworkRestored() => ObserveAvailability(true);

        private bool IsCheckInFlightLocked() => Volatile.Read(ref running) != 0 || coordinator.CheckGate.IsBusy;

        private void StartAvailablePeriodLocked(DateTimeOffset now)
        {
            availableSince = now;
            restorationPending = planner.LastWasNetworkFailure || IsCheckInFlightLocked();
            if (planner.LastWasNetworkFailure) ArmRecoveryLocked();
        }

        private void ArmRecoveryLocked()
        {
            if (!planner.LastWasNetworkFailure || availableSince is not { } since || recoveryAt != null) return;
            recoveryAt = since + recoveryDelay;
        }

        private void ResetAvailabilityLocked()
        {
            availableSince = null;
            recoveryAt = null;
            restorationPending = false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            coordinator.CheckFinished -= OnCheckFinished;
            if (Volatile.Read(ref started) != 0)
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            timer.Dispose();
        }
    }
}
