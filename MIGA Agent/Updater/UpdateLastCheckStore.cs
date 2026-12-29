using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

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
        int? HttpStatus = null, bool? PreferGitHub = null, string? SourceSummary = null, string? UserText = null)
    {
        public bool IsSourceBusy(UpdateSource source) =>
            Outcome == OutcomeFailed && WireCode == "UPD_SOURCE_UNREACHABLE" &&
            HttpStatus == (int)System.Net.HttpStatusCode.ServiceUnavailable &&
            UpdateOrigin.SameOrigin(Origin, source.Origin) && Channel == source.Channel;

        public const string OutcomeUpToDate = "up_to_date";
        public const string OutcomeAvailable = "available";
        public const string OutcomeFailed = "failed";
        public const string OutcomePartial = "partial";
        public const string OutcomeNoUpdateInWindow = "no_update_in_window";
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
        private readonly object gate = new();
        private UpdateLastCheck? unwritten;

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
            lock (gate)
            {
                return unwritten ?? ReadPersisted();
            }
        }

        private UpdateLastCheck? ReadPersisted()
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
                        http.TryGetInt32(out var status) ? status : null,
                    root.TryGetProperty("prefer_github", out var policy) &&
                        policy.ValueKind is JsonValueKind.True or JsonValueKind.False ? policy.GetBoolean() : null,
                    Text(root, "source_summary"),
                    Text(root, "user_text"));
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("last-check read failed: " + error.Message);
                return null;
            }
        }

        public void Record(UpdateLastCheck value)
        {
            lock (gate)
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
                        http_status = value.HttpStatus,
                        prefer_github = value.PreferGitHub,
                        source_summary = value.SourceSummary,
                        user_text = value.UserText
                    };
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Options);
                    var temporary = path + ".tmp";
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, path, overwrite: true);
                    unwritten = null;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // The current result still belongs in the UI even if the file is stale.
                    unwritten = value;
                    UpdateLog.Warn("last-check write failed: " + error.Message);
                }
            }
        }

        public UpdateLastCheck RecordResult(UpdateCheckResult result, UpdateSource source)
        {
            var value = new UpdateLastCheck(clock(), result.Status switch
                {
                    UpdateCheckStatus.UpdateAvailable => UpdateLastCheck.OutcomeAvailable,
                    UpdateCheckStatus.UpToDate => UpdateLastCheck.OutcomeUpToDate,
                    UpdateCheckStatus.Partial => UpdateLastCheck.OutcomePartial,
                    UpdateCheckStatus.NoUpdateInWindow => UpdateLastCheck.OutcomeNoUpdateInWindow,
                    _ => UpdateLastCheck.OutcomeFailed
                },
                result.Failure?.WireCode,
                result.Candidate?.Windows.ProductVersion ?? result.Installed.ReleaseVersion,
                source.Origin,
                source.Channel,
                result.Failure?.HttpStatus, source.PreferGitHub, result.SourceSummary, result.Failure?.UserText);
            Record(value);
            return value;
        }

        private static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

}
