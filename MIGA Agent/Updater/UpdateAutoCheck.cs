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
    /// network failure arms exactly one retry after two seconds of stable connectivity;
    /// further availability signals are suppressed for one minute. Nothing is downloaded.
    /// </summary>
    public sealed class UpdateCheckScheduler : IDisposable
    {
        private readonly UpdateCoordinator coordinator;
        private readonly Func<DateTimeOffset> clock;
        private readonly Func<bool> networkAvailable;
        private readonly Timer timer;
        private readonly object gate = new();
        private readonly UpdateAutoCheckPlanner planner = new();
        private int running;
        private int started;
        private int disposed;
        private DateTimeOffset? recoveryAt;
        private DateTimeOffset? lastRecoverySignalAt;
        private UpdateCheckResult? lastResult;

        public UpdateCheckScheduler(UpdateCoordinator coordinator, Func<DateTimeOffset>? clock = null,
            Func<bool>? networkAvailable = null)
        {
            this.coordinator = coordinator;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
            this.networkAvailable = networkAvailable ?? (() => NetworkInterface.GetIsNetworkAvailable());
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

        public DateTimeOffset NextCheckAt
        {
            get
            {
                lock (gate) return planner.NextCheckAt(clock());
            }
        }

        /// <summary>Starts the startup check and the wall-clock tick. Idempotent.</summary>
        public void Start()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (Interlocked.Exchange(ref started, 1) != 0) return;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            timer.Change(0, 1000);
        }

        /// <summary>
        /// Window shown / restored from the taskbar or Android RESUMED: reuse a fresh verified
        /// offer in memory; otherwise let the scheduler issue a check when one is due. Backoff
        /// and the daily deadline are still respected; an explicit manual check is not gated.
        /// </summary>
        public void OnPresenceWake(bool hasReusableOffer)
        {
            if (hasReusableOffer || Volatile.Read(ref disposed) != 0) return;
            DateTimeOffset now;
            bool due;
            lock (gate)
            {
                now = clock();
                due = planner.IsDue(now);
            }
            if (due) _ = RunCheckAsync();
        }

        private void OnCheckFinished(UpdateCheckResult result)
        {
            if (result.Status == UpdateCheckStatus.Busy) return;
            lock (gate)
            {
                planner.Observe(result, clock());
                lastResult = result;
            }
            UpdateLog.Info($"automatic/handled check finished status={result.Status} " +
                           $"code={result.Failure?.WireCode ?? "OK"} source={coordinator.CurrentSource.Origin}");
        }

        private void Tick()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            DateTimeOffset now;
            bool run = false;
            lock (gate)
            {
                now = clock();
                if (recoveryAt is { } recovery && now >= recovery)
                {
                    recoveryAt = null;
                    // Stable connectivity is checked again at the end of the two-second window.
                    if (planner.LastWasNetworkFailure && networkAvailable()) run = true;
                }
                if (!run && planner.IsDue(now)) run = true;
            }
            if (run) _ = RunCheckAsync();
        }

        private async Task RunCheckAsync()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            if (Interlocked.Exchange(ref running, 1) == 1) return;
            try
            {
                // Busy is not a result and is never handed to the planner. The next tick will
                // try again without moving the daily or retry deadline.
                if (coordinator.CheckGate.IsBusy) return;
                var result = await coordinator.CheckAsync(CancellationToken.None).ConfigureAwait(false);
                if (result.Status != UpdateCheckStatus.Busy)
                {
                    lock (gate) lastResult = result;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                UpdateLog.Warn("automatic update check failed: " + error.Message);
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
            }
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            bool schedule = false;
            lock (gate)
            {
                if (!args.IsAvailable)
                {
                    // The link was not stable for the full two seconds.
                    recoveryAt = null;
                    return;
                }
                if (!planner.LastWasNetworkFailure) return;
                var now = clock();
                if (lastRecoverySignalAt is { } last &&
                    (now < last || now - last < TimeSpan.FromMinutes(1))) return;
                lastRecoverySignalAt = now;
                recoveryAt = now + TimeSpan.FromSeconds(2);
                schedule = true;
            }
            if (schedule) UpdateLog.Info("network restored; one update check armed in 2 s");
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
