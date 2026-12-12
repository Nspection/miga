using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MIGA_Agent.Updater
{
    /// <summary>Display-only result of the last completed check (D8). Never used for trust decisions.</summary>
    public sealed record UpdateLastCheck(
        DateTimeOffset CheckedAt,
        string Outcome,
        string? WireCode,
        string? Version,
        string Origin,
        string Channel,
        int? HttpStatus = null)
    {
        public bool IsSourceBusy(UpdateSource source) =>
            Outcome == OutcomeFailed && WireCode == "UPD_SOURCE_UNREACHABLE" &&
            HttpStatus == (int)System.Net.HttpStatusCode.ServiceUnavailable &&
            UpdateOrigin.SameOrigin(Origin, source.Origin) && Channel == source.Channel;

        public const string OutcomeUpToDate = "up_to_date";
        public const string OutcomeAvailable = "available";
        public const string OutcomeFailed = "failed";
        public const string OutcomeCancelled = "cancelled";
    }

    /// <summary>
    /// %ProgramData%\MIGA\updates\last-check.json (D3/D8). Display-only: deleting the file is
    /// safe and it never influences update or trust decisions. The file is written atomically.
    /// </summary>
    public sealed class UpdateLastCheckStore
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        private readonly string path;
        private readonly Func<DateTimeOffset> clock;

        public UpdateLastCheckStore(string path, Func<DateTimeOffset>? clock = null)
        {
            this.path = path;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public static UpdateLastCheckStore Create(UpdateOptions options) =>
            new(Path.Combine(options.UpdatesRoot, "last-check.json"));

        public string FilePath => path;

        public UpdateLastCheck? Read()
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var checkedAt = root.TryGetProperty("checked_at", out var checkedAtText) &&
                                DateTimeOffset.TryParse(checkedAtText.ValueKind == JsonValueKind.String ? checkedAtText.GetString() : null, CultureInfo.InvariantCulture,
                                    DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed
                    : DateTimeOffset.MinValue;
                if (checkedAt == DateTimeOffset.MinValue) return null;
                return new UpdateLastCheck(
                    checkedAt,
                    Text(root, "outcome") ?? string.Empty,
                    Text(root, "wire_code"),
                    Text(root, "version"),
                    Text(root, "origin") ?? string.Empty,
                    Text(root, "channel") ?? string.Empty,
                    root.TryGetProperty("http_status", out var http) && http.ValueKind == JsonValueKind.Number &&
                        http.TryGetInt32(out var status) ? status : null);
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("last-check read failed: " + error.Message);
                return null;
            }
        }

        public void Record(UpdateLastCheck value)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var document = new
                {
                    schema = 1,
                    checked_at = value.CheckedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    outcome = value.Outcome,
                    wire_code = value.WireCode,
                    version = value.Version,
                    origin = value.Origin,
                    channel = value.Channel,
                    http_status = value.HttpStatus
                };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Options);
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Display-only data must never break a check or a start.
                UpdateLog.Warn("last-check write failed: " + error.Message);
            }
        }

        public UpdateLastCheck RecordResult(UpdateCheckResult result, UpdateSource source)
        {
            var value = new UpdateLastCheck(clock(), result.Status switch
                {
                    UpdateCheckStatus.UpdateAvailable => UpdateLastCheck.OutcomeAvailable,
                    UpdateCheckStatus.UpToDate => UpdateLastCheck.OutcomeUpToDate,
                    _ => UpdateLastCheck.OutcomeFailed
                },
                result.Failure?.WireCode,
                result.Candidate?.Windows.ProductVersion ?? result.Installed.ReleaseVersion,
                source.Origin,
                source.Channel,
                result.Failure?.HttpStatus);
            Record(value);
            return value;
        }

        private static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    /// <summary>
    /// 24-hour automatic check (D8): due at startup and then every 24 h while the process is
    /// alive; single-flight; never downloads; a failure does not shorten the interval and a
    /// manual check resets the timer.
    /// </summary>
    public sealed class UpdateCheckSchedule
    {
        public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromHours(24);

        private readonly UpdateLastCheckStore lastCheck;
        private readonly Func<DateTimeOffset> clock;
        private readonly SemaphoreSlim gate = new(1, 1);
        private DateTimeOffset? lastAttempt;

        public UpdateCheckSchedule(UpdateLastCheckStore lastCheck, Func<DateTimeOffset>? clock = null)
        {
            this.lastCheck = lastCheck;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>True when the automatic check is due (no last attempt, or 24 h passed).</summary>
        public bool IsDue()
        {
            var reference = lastAttempt ?? lastCheck.Read()?.CheckedAt;
            if (reference is not { } last) return true;
            return clock() - last >= (lastAttempt is null ? Interval : FailureBackoff);
        }

        /// <summary>Marks the attempt time and returns the single-flight lease (null if busy).</summary>
        public bool TryBegin(out IDisposable? lease)
        {
            if (!gate.Wait(0))
            {
                lease = null;
                return false;
            }
            lastAttempt = clock();
            lease = new Gate(gate);
            return true;
        }

        /// <summary>Called by a manual check so the next automatic check is 24 h later.</summary>
        public void NoteManualCheck() => lastAttempt = clock();

        private sealed class Gate(SemaphoreSlim gate) : IDisposable
        {
            private int released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref released, 1) == 0) gate.Release();
            }
        }
    }

    /// <summary>
    /// Runs the automatic check loop: due at startup, then a timer every 24 h while the app is
    /// open. Failures are logged and shown through the coordinator result; nothing is downloaded.
    /// </summary>
    public sealed class UpdateCheckScheduler : IDisposable
    {
        private readonly UpdateCoordinator coordinator;
        private readonly UpdateCheckSchedule schedule;
        private readonly Func<CancellationToken, Task>? onCompleted;
        private readonly Timer timer;
        private int running;
        private bool disposed;

        public UpdateCheckScheduler(UpdateCoordinator coordinator, UpdateCheckSchedule schedule,
            Func<CancellationToken, Task>? onCompleted = null)
        {
            this.coordinator = coordinator;
            this.schedule = schedule;
            this.onCompleted = onCompleted;
            timer = new Timer(_ => _ = TickAsync(CancellationToken.None), null, Timeout.Infinite, Timeout.Infinite);
        }

        public UpdateCheckResult? LastResult { get; private set; }

        /// <summary>Starts the timer and triggers the startup check when it is due.</summary>
        public void Start()
        {
            if (disposed) return;
            if (schedule.IsDue()) _ = TickAsync(CancellationToken.None);
            timer.Change(UpdateCheckSchedule.Interval, UpdateCheckSchedule.Interval);
        }

        private async Task TickAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref running, 1) == 1) return;
            try
            {
                if (!schedule.TryBegin(out var lease)) return;
                using (lease)
                {
                    var result = await coordinator.CheckAsync(cancellationToken).ConfigureAwait(false);
                    LastResult = result;
                    UpdateLog.Info($"automatic check finished status={result.Status} " +
                                   $"code={result.Failure?.WireCode ?? "OK"} source={coordinator.CurrentSource.Origin}");
                    if (onCompleted != null) await onCompleted(cancellationToken).ConfigureAwait(false);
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

        public void Dispose()
        {
            disposed = true;
            timer.Dispose();
            gateDispose();
        }

        private void gateDispose()
        {
        }
    }
}
