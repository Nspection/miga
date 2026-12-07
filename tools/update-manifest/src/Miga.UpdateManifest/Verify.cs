using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Miga.UpdateManifest;

public enum VerificationOutcome
{
    Ok,
    NoUpdate,
    Failed
}

public sealed record TargetContext(
    string Platform,
    string Channel,
    string InstalledVersion,
    long? InstalledVersionCode,
    int? OsBuild,
    int? Sdk,
    string? ApplicationId);

public sealed record SelectedArtifact(string Platform, string Kind, string Url, long Size, string Sha256, string? BaseVersion);

public sealed record VerificationResult(
    VerificationOutcome Outcome,
    UpdateErrorCode Code,
    string Detail,
    UpdatePayload? Payload = null,
    SelectedArtifact? Artifact = null,
    string? ManifestSha256 = null)
{
    public bool Ok => Outcome == VerificationOutcome.Ok;
    public static VerificationResult Success(UpdatePayload payload, SelectedArtifact artifact, string manifestSha256) =>
        new(VerificationOutcome.Ok, UpdateErrorCode.None, string.Empty, payload, artifact, manifestSha256);
    public static VerificationResult NoUpdate(UpdateErrorCode code, string detail) =>
        new(VerificationOutcome.NoUpdate, code, detail);
    public static VerificationResult Fail(UpdateErrorCode code, string detail) =>
        new(VerificationOutcome.Failed, code, detail);
}

/// <summary>
/// Fail-closed verification pipeline from ARCH-A-SECURITY §6:
/// envelope → bounded payload → signatures → canonical → schema → channel → sequence
/// → time → revocation → applicability → artifact.
/// </summary>
public static class ManifestVerifier
{
    public static VerificationResult Verify(
        byte[] manifest,
        TrustStore trust,
        TargetContext context,
        DateTimeOffset now,
        bool requireCanonical = true,
        SequenceStore? store = null,
        bool recordState = false,
        string? artifactPath = null,
        IReadOnlyCollection<string>? allowedHosts = null)
    {
        try
        {
            // 2. Envelope.
            var envelope = EnvelopeCodec.Parse(manifest);
            // 3. Bounded payload: schema/key_id/channel.
            var preview = CanonicalJson.ReadPreview(envelope.PayloadBytes);
            if (preview.Schema != envelope.Schema)
                return VerificationResult.Fail(UpdateErrorCode.UpdEnvelope, "envelope.schema differs from payload.schema");
            if (!envelope.Signatures.Any(signature => string.Equals(signature.KeyId, preview.KeyId, StringComparison.Ordinal)))
                return VerificationResult.Fail(UpdateErrorCode.UpdEnvelope,
                    "no envelope signature matches payload.key_id");
            // 4. All signatures must verify with trusted keys.
            var signatureCheck = SignatureVerifier.VerifyAll(envelope.PayloadBytes, envelope.Signatures, trust, now);
            if (!signatureCheck.Ok) return VerificationResult.Fail(signatureCheck.Code, signatureCheck.Detail);
            // 5. Canonical check over the signed bytes.
            byte[] canonical;
            try
            {
                canonical = CanonicalJson.Canonicalize(envelope.PayloadBytes);
            }
            catch (UpdateManifestException error)
            {
                return VerificationResult.Fail(error.Code, error.Message);
            }
            if (requireCanonical && !canonical.AsSpan().SequenceEqual(envelope.PayloadBytes))
                return VerificationResult.Fail(UpdateErrorCode.UpdCanonical,
                    "payload is not canonical; re-canonicalization differs");
            // 6. Closed schema.
            var payload = PayloadCodec.Parse(canonical);
            // 7. Channel.
            if (!string.Equals(payload.Channel, context.Channel, StringComparison.Ordinal))
                return VerificationResult.Fail(UpdateErrorCode.UpdChannel,
                    $"manifest channel '{payload.Channel}' does not match '{context.Channel}'");
            // 8. Sequence.
            if (store is not null && store.IsSequenceStale(payload.Channel, payload.Sequence))
                return VerificationResult.Fail(UpdateErrorCode.UpdSequence,
                    $"sequence {payload.Sequence} is not newer than the saved sequence");
            // 9. Time, with the 10-minute skew allowance.
            var skew = TimeSpan.FromMinutes(10);
            if (now < payload.NotBefore - skew)
                return VerificationResult.Fail(UpdateErrorCode.UpdNotYet, "manifest is not valid yet");
            if (now > payload.NotAfter + skew)
                return VerificationResult.Fail(UpdateErrorCode.UpdExpired, "manifest has expired");
            if (payload.GeneratedAt > now + TimeSpan.FromHours(1))
                return VerificationResult.Fail(UpdateErrorCode.UpdNotYet, "generated_at is in the future");
            // 10. Revocation.
            if (payload.Revoked)
                return VerificationResult.Fail(UpdateErrorCode.UpdRevoked, "manifest is revoked");
            var installedIdentities = new[] { context.InstalledVersion, context.InstalledVersionCode?.ToString() };
            if (payload.RevokedReleases.Any(release => installedIdentities.Any(identity =>
                    string.Equals(identity, release, StringComparison.Ordinal))))
                return VerificationResult.Fail(UpdateErrorCode.UpdRevoked, "installed release is revoked");
            if (envelope.Signatures.Any(signature => payload.RevokedKeys.Contains(signature.KeyId, StringComparer.Ordinal)))
                return VerificationResult.Fail(UpdateErrorCode.UpdKeyRevoked, "a signing key is revoked");
            if (payload.RevocationSequence > 0 && store is not null &&
                store.IsRevocationStale(payload.Channel, payload.RevocationSequence))
                return VerificationResult.Fail(UpdateErrorCode.UpdRevoked, "revocation_sequence is not newer than saved");
            // 11. Applicability and downgrade protection.
            SelectedArtifact artifact;
            var applicable = SelectApplicable(payload, context, out artifact, out var applicabilityError);
            if (!applicable) return applicabilityError!;
            // 13. Artifact URL allowlist and file verification.
            if (allowedHosts is { Count: > 0 } && !allowedHosts.Contains(new Uri(artifact.Url).Host, StringComparer.OrdinalIgnoreCase))
                return VerificationResult.Fail(UpdateErrorCode.UpdUrl, "artifact host is not in the allowlist");
            if (artifactPath is not null)
            {
                var artifactCheck = PackageHash.Verify(artifactPath, artifact.Size, artifact.Sha256);
                if (artifactCheck.Code != UpdateErrorCode.None)
                    return VerificationResult.Fail(artifactCheck.Code, artifactCheck.Detail);
            }
            var manifestSha256 = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
            // 12. Persist state only after every check passed.
            if (recordState && store is not null)
                store.Record(payload.Channel, payload.Sequence, payload.RevocationSequence, payload.KeyId,
                    manifestSha256, now);
            return VerificationResult.Success(payload, artifact, manifestSha256);
        }
        catch (UpdateManifestException error)
        {
            return VerificationResult.Fail(error.Code, error.Message);
        }
        catch (IOException error)
        {
            return VerificationResult.Fail(UpdateErrorCode.IoError, error.Message);
        }
        catch (UnauthorizedAccessException error)
        {
            return VerificationResult.Fail(UpdateErrorCode.IoError, error.Message);
        }
    }

    private static bool SelectApplicable(UpdatePayload payload, TargetContext context, out SelectedArtifact artifact,
        out VerificationResult? failure)
    {
        artifact = null!;
        failure = null;
        if (string.Equals(context.Platform, "windows", StringComparison.Ordinal))
        {
            if (payload.Windows is not { } windows)
            {
                failure = VerificationResult.NoUpdate(UpdateErrorCode.UpdPlatform, "manifest has no windows block");
                return false;
            }
            if (context.OsBuild is not { } osBuild)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability, "windows context has no os_build");
                return false;
            }
            if (osBuild < windows.MinOsBuild)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability,
                    $"windows build {osBuild} is below min_os_build {windows.MinOsBuild}");
                return false;
            }
            if (!MigaVersion.TryParse(context.InstalledVersion, out var installed))
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability, "installed version is not parseable");
                return false;
            }
            if (MigaVersion.Compare(installed, windows.MinSupported) < 0)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability,
                    $"installed version {context.InstalledVersion} is below min_supported {windows.MinSupported}");
                return false;
            }
            if (MigaVersion.Compare(installed, windows.ProductVersion) >= 0)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdDowngrade,
                    $"manifest version {windows.ProductVersion} is not newer than installed {context.InstalledVersion}");
                return false;
            }
            if (windows.Msp is { } msp && string.Equals(context.InstalledVersion, msp.BaseProductVersion, StringComparison.Ordinal))
                artifact = new SelectedArtifact("windows", "msp", msp.Url, msp.Size, msp.Sha256, msp.BaseProductVersion);
            else
                artifact = new SelectedArtifact("windows", "msi", windows.Url, windows.Size, windows.Sha256, null);
            return true;
        }
        if (string.Equals(context.Platform, "android", StringComparison.Ordinal))
        {
            if (payload.Android is not { } android)
            {
                failure = VerificationResult.NoUpdate(UpdateErrorCode.UpdPlatform, "manifest has no android block");
                return false;
            }
            if (context.Sdk is not { } sdk)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability, "android context has no sdk");
                return false;
            }
            if (sdk < android.MinSdk)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability,
                    $"sdk {sdk} is below min_sdk {android.MinSdk}");
                return false;
            }
            if (context.InstalledVersionCode is not { } installedCode)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability, "android context has no version_code");
                return false;
            }
            if (installedCode < android.MinSupportedCode)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability,
                    $"installed versionCode {installedCode} is below min_supported_code {android.MinSupportedCode}");
                return false;
            }
            if (installedCode >= android.VersionCode)
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdDowngrade,
                    $"manifest versionCode {android.VersionCode} is not newer than installed {installedCode}");
                return false;
            }
            if (context.ApplicationId is { } applicationId &&
                !string.Equals(applicationId, "org.miga.android", StringComparison.Ordinal))
            {
                failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability,
                    "installed applicationId is not org.miga.android");
                return false;
            }
            artifact = new SelectedArtifact("android", "apk", android.Url, android.Size, android.Sha256, null);
            return true;
        }
        failure = VerificationResult.Fail(UpdateErrorCode.UpdApplicability, "unknown platform in context");
        return false;
    }
}

public static class PackageHash
{
    public static (UpdateErrorCode Code, string Detail) Verify(string path, long expectedSize, string expectedSha256)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return (UpdateErrorCode.UpdSize, "artifact file is missing");
        if (file.Length != expectedSize)
            return (UpdateErrorCode.UpdSize, $"artifact size {file.Length} differs from {expectedSize}");
        using var stream = File.OpenRead(path);
        var digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return string.Equals(digest, expectedSha256, StringComparison.Ordinal)
            ? (UpdateErrorCode.None, string.Empty)
            : (UpdateErrorCode.UpdHash, $"artifact sha256 {digest} differs from manifest");
    }
}

internal static class MigaVersion
{
    public static bool TryParse(string value, out Version version)
    {
        version = null!;
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, "^[0-9]{1,5}(\\.[0-9]{1,5}){2,3}$"))
            return false;
        version = Version.Parse(value);
        return true;
    }

    public static int Compare(Version left, string right) =>
        left.CompareTo(Version.Parse(right));
}

/// <summary>Per-channel replay state. Windows uses registry+DPAPI, Android DataStore; this file store is for CLI/tests.</summary>
public sealed class SequenceStore
{
    private readonly string path;
    private readonly Dictionary<string, SequenceState> channels = new(StringComparer.Ordinal);
    private readonly object gate = new();

    private SequenceStore(string path) => this.path = path;

    public static SequenceStore Load(string path)
    {
        var store = new SequenceStore(Path.GetFullPath(path));
        if (!File.Exists(store.path)) return store;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(store.path), new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid("state root must be an object");
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("schema" or "channels")) throw Invalid($"unknown state field '{property.Name}'");
            if (root.GetProperty("schema").GetInt32() != 1) throw Invalid("state schema must be 1");
            if (!root.TryGetProperty("channels", out var channelsElement) || channelsElement.ValueKind != JsonValueKind.Object)
                throw Invalid("state.channels is missing or not an object");
            foreach (var channel in channelsElement.EnumerateObject())
            {
                if (channel.Name is not ("qa" or "stable")) throw Invalid($"unknown channel '{channel.Name}'");
                var value = channel.Value;
                var state = new SequenceState(
                    value.GetProperty("sequence").GetInt64(),
                    value.TryGetProperty("revocation_sequence", out var revocation) ? revocation.GetInt64() : 0,
                    value.GetProperty("key_id").GetString()!,
                    value.GetProperty("manifest_sha256").GetString()!,
                    Timestamp.Parse(value.GetProperty("checked_at").GetString()!));
                if (state.Sequence < 1 || state.RevocationSequence < 0) throw Invalid("state sequence is invalid");
                store.channels[channel.Name] = state;
            }
            return store;
        }
        catch (JsonException error)
        {
            throw Invalid("state is not valid JSON", error);
        }
    }

    public bool TryGet(string channel, out SequenceState state)
    {
        lock (gate) return channels.TryGetValue(channel, out state!);
    }

    public bool IsSequenceStale(string channel, long sequence)
    {
        lock (gate) return channels.TryGetValue(channel, out var state) && sequence <= state.Sequence;
    }

    public bool IsRevocationStale(string channel, long revocationSequence)
    {
        lock (gate) return channels.TryGetValue(channel, out var state) &&
                           revocationSequence > 0 && revocationSequence <= state.RevocationSequence;
    }

    public void Record(string channel, long sequence, long revocationSequence, string keyId,
        string manifestSha256, DateTimeOffset checkedAt)
    {
        lock (gate)
        {
            if (channels.TryGetValue(channel, out var existing))
            {
                if (sequence < existing.Sequence)
                    throw new UpdateManifestException(UpdateErrorCode.UpdState, "sequence must not decrease");
                if (revocationSequence < existing.RevocationSequence)
                    throw new UpdateManifestException(UpdateErrorCode.UpdState, "revocation_sequence must not decrease");
            }
            channels[channel] = new SequenceState(sequence, revocationSequence, keyId, manifestSha256, checkedAt);
            var document = new
            {
                schema = 1,
                channels = channels.ToDictionary(pair => pair.Key, pair => new
                {
                    sequence = pair.Value.Sequence,
                    revocation_sequence = pair.Value.RevocationSequence,
                    key_id = pair.Value.KeyId,
                    manifest_sha256 = pair.Value.ManifestSha256,
                    checked_at = Timestamp.FormatValue(pair.Value.CheckedAt)
                }, StringComparer.Ordinal)
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document,
                new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
    }

    private static UpdateManifestException Invalid(string message, Exception? inner = null) =>
        new(UpdateErrorCode.UpdState, message, inner);
}

public sealed record SequenceState(long Sequence, long RevocationSequence, string KeyId, string ManifestSha256, DateTimeOffset CheckedAt);
