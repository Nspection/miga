using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// Identity of one concrete update offer / consent. A changed source, channel, installed
    /// or target version, signed manifest, signature key or artifact (kind/size) is a new
    /// offer and can never inherit the previous consent or its cached package.
    /// </summary>
    public sealed record UpdateOfferContext(
        string Platform,
        string Source,
        string Channel,
        string InstalledVersion,
        string TargetVersion,
        string SigningKeyId,
        string ManifestSha256,
        string ArtifactKind,
        long ArtifactSize,
        bool PreferGitHub = false,
        long SourceGeneration = -1,
        UpdateDeliverySource FoundAt = UpdateDeliverySource.Site,
        string ArtifactSha256 = "",
        long ReleaseId = 0,
        long AssetId = 0)
    {
        public string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            Platform, Source, Channel, InstalledVersion, TargetVersion, SigningKeyId, ManifestSha256,
            ArtifactKind, ArtifactSize.ToString(CultureInfo.InvariantCulture), PreferGitHub.ToString(),
            SourceGeneration.ToString(CultureInfo.InvariantCulture), FoundAt.ToString(), ArtifactSha256,
            ReleaseId.ToString(CultureInfo.InvariantCulture), AssetId.ToString(CultureInfo.InvariantCulture))))).ToLowerInvariant();

        internal bool IsSameSiteOfferOnGitHub(UpdateOfferContext fresh) =>
            FoundAt == UpdateDeliverySource.Site && fresh.FoundAt == UpdateDeliverySource.GitHub &&
            this == (fresh with { FoundAt = UpdateDeliverySource.Site, ReleaseId = 0, AssetId = 0 });

        public static UpdateOfferContext Windows(UpdateCandidate candidate, InstalledProduct installed,
            UpdateSource source, string channel)
        {
            var origin = UpdateOrigin.TryNormalize(source.Origin, out var normalized, out _)
                ? normalized
                : (source.Origin ?? "").Trim().TrimEnd('/').ToLowerInvariant();
            return new UpdateOfferContext(
                "windows",
                origin,
                channel,
                installed.ReleaseVersion ?? "",
                candidate.Windows.ProductVersion,
                candidate.SigningKeyId,
                candidate.ManifestSha256,
                candidate.Artifact.Kind,
                candidate.Artifact.Size,
                source.PreferGitHub,
                candidate.SourceGeneration,
                candidate.FoundAt,
                candidate.Artifact.Sha256,
                candidate.GitHubPackage?.ReleaseId ?? 0,
                candidate.GitHubPackage?.Id ?? 0);
        }
    }

    /// <summary>
    /// In-memory verified proposal. last-check.json is display-only and cannot recreate it:
    /// after a restart the manifest is fetched and verified again before a card is shown.
    /// </summary>
    public sealed record UpdateOffer(
        UpdateCandidate Candidate,
        InstalledProduct Installed,
        UpdateSource Source,
        string Channel,
        UpdateOfferContext Context)
    {
        public DateTimeOffset CheckedAt => Candidate.CheckedAt;
        internal string? ReplacesContextKey { get; init; }

        public static UpdateOffer? Create(UpdateCandidate candidate, InstalledProduct installed,
            UpdateSource source, string channel) =>
            new(candidate, installed, source, channel,
                UpdateOfferContext.Windows(candidate, installed, source, channel));

        public bool MatchesContext(UpdateSource source, InstalledProduct installed, string channel) =>
            Context == UpdateOfferContext.Windows(Candidate, installed, source, channel);

        /// <summary>
        /// Reuse at a window return is allowed for at most 24 h after verification and only
        /// inside the signed validity window (the same 10-minute skew as the verifier).
        /// A clock moved backwards makes the result unusable rather than fresh.
        /// </summary>
        public bool IsFreshAt(DateTimeOffset now)
        {
            if (now < Candidate.CheckedAt) return false;
            if (now - Candidate.CheckedAt > TimeSpan.FromHours(24)) return false;
            var skew = TimeSpan.FromMinutes(10);
            return now >= Candidate.Payload.NotBefore - skew && now <= Candidate.Payload.NotAfter + skew;
        }
    }

    /// <summary>
    /// What one read of the reminder mark observed. A missing file is a legitimate "no mark
    /// yet"; a corrupt/unreadable file is <see cref="Unreadable"/> and must never be treated
    /// as an empty history (that would allow an early reminder after a restart).
    /// </summary>
    public enum UpdateStoredMarkStatus
    {
        Missing = 0,
        Present = 1,
        Unreadable = 2
    }

    public readonly record struct UpdateStoredMark(UpdateStoredMarkStatus Status, DateTimeOffset? LastShownAtUtc)
    {
        public static UpdateStoredMark Missing => new(UpdateStoredMarkStatus.Missing, null);

        public static UpdateStoredMark Unreadable => new(UpdateStoredMarkStatus.Unreadable, null);

        public static UpdateStoredMark Present(DateTimeOffset lastShownAtUtc) =>
            new(UpdateStoredMarkStatus.Present, lastShownAtUtc.ToUniversalTime());

        /// <summary>True when the read produced a definite answer (missing or a value).</summary>
        public bool IsKnown => Status != UpdateStoredMarkStatus.Unreadable;
    }

    /// <summary>
    /// Per-user installation-wide reminder mark: %LocalAppData%\MIGA\update-notification\last-shown.json.
    /// It is outside the channel UpdatesRoot, last-check.json and every trusted update file.
    /// The file is a display preference only and is written atomically (temp + replace).
    /// </summary>
    public sealed class UpdateLastShownStore
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        private readonly object gate = new();
        private readonly string path;
        private readonly Func<DateTimeOffset> clock;

        public UpdateLastShownStore(string path, Func<DateTimeOffset>? clock = null)
        {
            this.path = path;
            this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public static UpdateLastShownStore Create(UpdateOptions options) => new(options.LastShownPath);

        public string FilePath => path;

        public UpdateStoredMark Read()
        {
            lock (gate)
            {
                try
                {
                    if (!File.Exists(path) && !Directory.Exists(path)) return UpdateStoredMark.Missing;
                    using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return UpdateStoredMark.Unreadable;
                    if (!root.TryGetProperty("lastShownAtUtc", out var text) || text.ValueKind != JsonValueKind.String)
                        return UpdateStoredMark.Unreadable;
                    if (!DateTimeOffset.TryParse(text.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out var parsed)) return UpdateStoredMark.Unreadable;
                    // Reject obviously invalid values and always return a UTC instant.
                    if (parsed == DateTimeOffset.MinValue || parsed == DateTimeOffset.MaxValue)
                        return UpdateStoredMark.Unreadable;
                    return UpdateStoredMark.Present(parsed);
                }
                catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                                  or FormatException or ArgumentException)
                {
                    UpdateLog.Warn("last-shown read failed: " + error.Message);
                    return UpdateStoredMark.Unreadable;
                }
            }
        }

        /// <summary>Records the actual first rendered presentation; the reservation is made by the UI thread.</summary>
        public bool RecordShown(DateTimeOffset at)
        {
            lock (gate)
            {
                string? temporary = null;
                try
                {
                    var directory = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    var document = new
                    {
                        schema = 1,
                        lastShownAtUtc = at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    };
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Options);
                    temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, path, overwrite: true);
                    temporary = null;
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or ArgumentException or NotSupportedException)
                {
                    UpdateLog.Warn("last-shown write failed: " + error.Message);
                    return false;
                }
                finally
                {
                    if (temporary != null)
                    {
                        try { if (File.Exists(temporary)) File.Delete(temporary); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
        }

        public DateTimeOffset Now() => clock();
    }

    public static class UpdateNotificationRules
    {
        public static readonly TimeSpan ReminderInterval = TimeSpan.FromHours(24);

        /// <summary>24 h from the actual first presentation, never from a background detection.</summary>
        public static bool IsReminderDue(DateTimeOffset now, DateTimeOffset? lastShownAtUtc) =>
            lastShownAtUtc is not { } last || now >= last + ReminderInterval;

        /// <summary>
        /// Deadline in absolute UTC. A clock moved backwards therefore lengthens, never shortens,
        /// the remaining wait; the deadline is recomputed from the stored instant on every wake.
        /// </summary>
        public static DateTimeOffset? NextReminderDue(DateTimeOffset? lastShownAtUtc) =>
            lastShownAtUtc is { } last ? last + ReminderInterval : null;

        public static bool IsNotOlderThanDay(DateTimeOffset now, DateTimeOffset checkedAt) =>
            now >= checkedAt && now - checkedAt <= TimeSpan.FromDays(1);
    }
}
