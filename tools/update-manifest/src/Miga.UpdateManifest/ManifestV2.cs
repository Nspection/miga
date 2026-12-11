using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Miga.UpdateManifest;

// ---------------------------------------------------------------------------------------
// MIGA-1: update manifest payload schema 2 (D1/D2/D10).
//
// The envelope stays schema 1 ("payload" + "signatures", canonical JSON, same trust store,
// same ECDSA P-256/SHA-256 DER algorithm). Only the payload changes:
//   * schema 2, purpose "miga-update-manifest-v2";
//   * artifacts are addressed by an origin-relative `path` instead of an absolute `url`,
//     so one signed manifest can be mirrored on the official host and on any owner VPS;
//   * `path` is exactly one level of decoding (no percent-encoding), starts with
//     "/update/releases/", has no scheme/host/query/fragment/backslash/dot segments and
//     ends with the platform extension.
//
// The official v1 manifest bytes are untouched; schema 1 remains fully supported by the
// library for the legacy channel.
// ---------------------------------------------------------------------------------------

public sealed record MspPatchV2(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("base_product_version")] string BaseProductVersion);

public sealed record WindowsReleaseV2(
    [property: JsonPropertyName("product_version")] string ProductVersion,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("app_sha256")] string AppSha256,
    [property: JsonPropertyName("service_sha256")] string ServiceSha256,
    [property: JsonPropertyName("windivert_sha256")] string WindivertSha256,
    [property: JsonPropertyName("min_os_build")] int MinOsBuild,
    [property: JsonPropertyName("min_supported")] string MinSupported,
    [property: JsonPropertyName("notes_ru")] string? NotesRu,
    [property: JsonPropertyName("msp")] MspPatchV2? Msp);

public sealed record AndroidReleaseV2(
    [property: JsonPropertyName("version_code")] long VersionCode,
    [property: JsonPropertyName("version_name")] string VersionName,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("min_sdk")] int MinSdk,
    [property: JsonPropertyName("min_supported_code")] long MinSupportedCode,
    [property: JsonPropertyName("signer_sha256")] string SignerSha256,
    [property: JsonPropertyName("notes_ru")] string? NotesRu);

public sealed record UpdatePayloadV2(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("product")] string Product,
    [property: JsonPropertyName("channel")] string Channel,
    [property: JsonPropertyName("key_id")] string KeyId,
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("not_before")] DateTimeOffset NotBefore,
    [property: JsonPropertyName("not_after")] DateTimeOffset NotAfter,
    [property: JsonPropertyName("revoked")] bool Revoked,
    [property: JsonPropertyName("revoked_releases")] IReadOnlyList<string> RevokedReleases,
    [property: JsonPropertyName("revoked_keys")] IReadOnlyList<string> RevokedKeys,
    [property: JsonPropertyName("revocation_sequence")] long RevocationSequence,
    [property: JsonPropertyName("windows")] WindowsReleaseV2? Windows,
    [property: JsonPropertyName("android")] AndroidReleaseV2? Android);

/// <summary>
/// Validates the origin-relative artifact path rules of D1. A path is exactly one level of
/// decoding: percent-encoding is rejected outright, so an encoded traversal can never be
/// resolved by a later decoder.
/// </summary>
public static class ArtifactPath
{
    public const string RequiredPrefix = "/update/releases/";
    public const int MaxLength = 512;
    public const int MaxSegmentLength = 128;
    private const string AllowedSegmentCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-";

    private static readonly Regex SegmentPattern =
        new("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant);

    /// <summary>Returns null when the path is acceptable, otherwise a stable reason string.</summary>
    public static string? Validate(string? path, string expectedExtension)
    {
        if (string.IsNullOrEmpty(path)) return "path is empty";
        if (path.Length > MaxLength) return $"path is longer than {MaxLength}";
        foreach (var character in path)
        {
            if (character is < (char)0x20 or > (char)0x7e) return "path contains a non-ASCII or control character";
            if (character is '%') return "path must not be percent-encoded";
            if (character is '\\') return "path must not contain a backslash";
            if (character is '?' or '#') return "path must not contain a query or fragment";
        }
        if (!path.StartsWith(RequiredPrefix, StringComparison.Ordinal))
            return $"path must start with '{RequiredPrefix}'";
        if (path.Contains("//", StringComparison.Ordinal)) return "path must not contain an empty segment";
        if (path.Contains("://", StringComparison.Ordinal)) return "path must not contain a scheme";
        var segments = path[1..].Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0) return "path must not contain an empty segment";
            if (segment.Length > MaxSegmentLength) return $"path segment is longer than {MaxSegmentLength}";
            if (segment is "." or "..") return "path must not contain dot segments";
            if (!SegmentPattern.IsMatch(segment)) return $"path segment '{segment}' has invalid characters";
            foreach (var character in segment)
                if (!AllowedSegmentCharacters.Contains(character)) return $"path segment '{segment}' has invalid characters";
        }
        if (!path.EndsWith(expectedExtension, StringComparison.Ordinal))
            return $"path must end with '{expectedExtension}'";
        return null;
    }

    public static void Require(string? path, string expectedExtension, string field)
    {
        var error = Validate(path, expectedExtension);
        if (error is not null) throw SchemaError($"{field} is invalid: {error}");
    }

    /// <summary>Origin + path resolution: the artifact origin is always the manifest origin.</summary>
    public static Uri Resolve(string origin, string path)
    {
        var baseUri = new Uri(origin, UriKind.Absolute);
        if (baseUri.UserInfo.Length != 0 || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0)
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must not contain userinfo/query/fragment");
        if (baseUri.AbsolutePath is not ("" or "/"))
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must not contain a path");
        var builder = new UriBuilder(baseUri) { Path = path };
        return builder.Uri;
    }

    private static UpdateManifestException SchemaError(string message) => new(UpdateErrorCode.UpdSchema, message);
}

/// <summary>Payload parser/writer for schema 2. Closed schema: unknown fields are UPD_SCHEMA.</summary>
public static class PayloadV2Codec
{
    public const string Purpose = "miga-update-manifest-v2";
    public const string Product = "miga";
    public const int Schema = 2;
    public const int MaxArtifactBytes = 250 * 1024 * 1024;
    public const int MaxNotesLength = 2000;
    public const int MaxRevokedReleases = 64;
    public const int MaxRevokedKeys = 32;

    private static readonly Regex KeyIdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex HashPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new("^[0-9]{1,5}(\\.[0-9]{1,5}){2,3}$", RegexOptions.CultureInvariant);
    private static readonly Regex SdkPattern = new("^[0-9]{1,2}$", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new TimestampConverter() }
    };

    public static byte[] Write(UpdatePayloadV2 payload)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        var canonical = CanonicalJson.Canonicalize(serialized);
        _ = Parse(canonical);
        return canonical;
    }

    public static UpdatePayloadV2 Parse(ReadOnlySpan<byte> canonicalPayload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(canonicalPayload.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = CanonicalJson.MaxDepth
            });
        }
        catch (JsonException error)
        {
            throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload is not valid JSON", error);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw SchemaError("payload root must be an object");
            CheckKeys(root, "schema", "purpose", "product", "channel", "key_id", "sequence", "generated_at",
                "not_before", "not_after", "revoked", "revoked_releases", "revoked_keys", "revocation_sequence",
                "windows", "android");

            var payload = new UpdatePayloadV2(
                Schema: Int(root, "schema"),
                Purpose: Str(root, "purpose", 64),
                Product: Str(root, "product", 32),
                Channel: Str(root, "channel", 16),
                KeyId: Str(root, "key_id", 64),
                Sequence: Long(root, "sequence"),
                GeneratedAt: TimestampField(root, "generated_at"),
                NotBefore: TimestampField(root, "not_before"),
                NotAfter: TimestampField(root, "not_after"),
                Revoked: Bool(root, "revoked"),
                RevokedReleases: StrArray(root, "revoked_releases", MaxRevokedReleases, 64),
                RevokedKeys: StrArray(root, "revoked_keys", MaxRevokedKeys, 64),
                RevocationSequence: Long(root, "revocation_sequence"),
                Windows: OptionalObject(root, "windows") is { } windows ? ParseWindows(windows) : null,
                Android: OptionalObject(root, "android") is { } android ? ParseAndroid(android) : null);

            Validate(payload);
            return payload;
        }
    }

    private static WindowsReleaseV2 ParseWindows(JsonElement element)
    {
        CheckKeys(element, "product_version", "path", "size", "sha256", "app_sha256", "service_sha256",
            "windivert_sha256", "min_os_build", "min_supported", "notes_ru", "msp");
        return new WindowsReleaseV2(
            ProductVersion: Str(element, "product_version", 32),
            Path: Str(element, "path", ArtifactPath.MaxLength),
            Size: Long(element, "size"),
            Sha256: Str(element, "sha256", 64),
            AppSha256: Str(element, "app_sha256", 64),
            ServiceSha256: Str(element, "service_sha256", 64),
            WindivertSha256: Str(element, "windivert_sha256", 64),
            MinOsBuild: Int(element, "min_os_build"),
            MinSupported: Str(element, "min_supported", 32),
            NotesRu: OptionalString(element, "notes_ru", MaxNotesLength),
            Msp: OptionalObject(element, "msp") is { } msp ? ParseMsp(msp) : null);
    }

    private static MspPatchV2 ParseMsp(JsonElement element)
    {
        CheckKeys(element, "path", "size", "sha256", "base_product_version");
        return new MspPatchV2(
            Path: Str(element, "path", ArtifactPath.MaxLength),
            Size: Long(element, "size"),
            Sha256: Str(element, "sha256", 64),
            BaseProductVersion: Str(element, "base_product_version", 32));
    }

    private static AndroidReleaseV2 ParseAndroid(JsonElement element)
    {
        CheckKeys(element, "version_code", "version_name", "path", "size", "sha256", "min_sdk",
            "min_supported_code", "signer_sha256", "notes_ru");
        return new AndroidReleaseV2(
            VersionCode: Long(element, "version_code"),
            VersionName: Str(element, "version_name", 64),
            Path: Str(element, "path", ArtifactPath.MaxLength),
            Size: Long(element, "size"),
            Sha256: Str(element, "sha256", 64),
            MinSdk: Int(element, "min_sdk"),
            MinSupportedCode: Long(element, "min_supported_code"),
            SignerSha256: Str(element, "signer_sha256", 64),
            NotesRu: OptionalString(element, "notes_ru", MaxNotesLength));
    }

    private static void Validate(UpdatePayloadV2 payload)
    {
        if (payload.Schema != Schema) throw SchemaError($"schema must be {Schema}");
        if (!string.Equals(payload.Purpose, Purpose, StringComparison.Ordinal)) throw SchemaError("purpose is not supported");
        if (!string.Equals(payload.Product, Product, StringComparison.Ordinal)) throw SchemaError("product must be 'miga'");
        if (payload.Channel is not ("qa" or "stable")) throw SchemaError("channel must be qa or stable");
        if (!KeyIdPattern.IsMatch(payload.KeyId)) throw SchemaError("key_id is malformed");
        if (payload.Sequence < 1) throw SchemaError("sequence must be positive");
        if (payload.RevocationSequence < 0) throw SchemaError("revocation_sequence must not be negative");
        if (payload.NotBefore >= payload.NotAfter) throw SchemaError("not_before must be earlier than not_after");
        if (payload.GeneratedAt > payload.NotAfter) throw SchemaError("generated_at is later than not_after");
        if ((payload.RevokedReleases.Count > 0 || payload.RevokedKeys.Count > 0) && payload.RevocationSequence < 1)
            throw SchemaError("revocation_sequence must be positive when revocation lists are present");
        foreach (var release in payload.RevokedReleases)
            if (release.Length == 0 || release.Length > 64) throw SchemaError("revoked_releases contains an invalid value");
        foreach (var keyId in payload.RevokedKeys)
            if (!KeyIdPattern.IsMatch(keyId)) throw SchemaError("revoked_keys contains an invalid key id");

        if (payload.Windows is { } windows)
        {
            RequireVersion(windows.ProductVersion, "windows.product_version");
            RequireVersion(windows.MinSupported, "windows.min_supported");
            ArtifactPath.Require(windows.Path, ".msi", "windows.path");
            RequireHash(windows.Sha256, "windows.sha256");
            RequireHash(windows.AppSha256, "windows.app_sha256");
            RequireHash(windows.ServiceSha256, "windows.service_sha256");
            RequireHash(windows.WindivertSha256, "windows.windivert_sha256");
            RequireSize(windows.Size, "windows.size");
            if (windows.MinOsBuild < 1) throw SchemaError("windows.min_os_build must be positive");
            if (Version.Parse(windows.MinSupported) > Version.Parse(windows.ProductVersion))
                throw SchemaError("windows.min_supported is newer than product_version");
            if (windows.NotesRu is { Length: > MaxNotesLength }) throw SchemaError("windows.notes_ru is too long");
            if (windows.Msp is { } msp)
            {
                ArtifactPath.Require(msp.Path, ".msp", "windows.msp.path");
                RequireHash(msp.Sha256, "windows.msp.sha256");
                RequireVersion(msp.BaseProductVersion, "windows.msp.base_product_version");
                RequireSize(msp.Size, "windows.msp.size");
                if (Version.Parse(msp.BaseProductVersion) >= Version.Parse(windows.ProductVersion))
                    throw SchemaError("windows.msp.base_product_version must be older than product_version");
            }
        }

        if (payload.Android is { } android)
        {
            ArtifactPath.Require(android.Path, ".apk", "android.path");
            RequireHash(android.Sha256, "android.sha256");
            RequireHash(android.SignerSha256, "android.signer_sha256");
            RequireSize(android.Size, "android.size");
            if (android.VersionCode < 1) throw SchemaError("android.version_code must be positive");
            if (!SdkPattern.IsMatch(android.MinSdk.ToString(CultureInfo.InvariantCulture)) || android.MinSdk < 21)
                throw SchemaError("android.min_sdk is out of range");
            if (android.MinSupportedCode < 1) throw SchemaError("android.min_supported_code must be positive");
            if (android.MinSupportedCode > android.VersionCode)
                throw SchemaError("android.min_supported_code is newer than version_code");
            if (android.VersionName.Length == 0) throw SchemaError("android.version_name is empty");
            if (android.NotesRu is { Length: > MaxNotesLength }) throw SchemaError("android.notes_ru is too long");
        }
    }

    private static void RequireVersion(string value, string field)
    {
        if (!VersionPattern.IsMatch(value)) throw SchemaError(field + " is not a version");
        _ = Version.Parse(value);
    }

    private static void RequireHash(string value, string field)
    {
        if (!HashPattern.IsMatch(value)) throw SchemaError(field + " must be 64 lowercase hex characters");
    }

    private static void RequireSize(long value, string field)
    {
        if (value < 1 || value > MaxArtifactBytes) throw SchemaError(field + " is out of range");
    }

    private static void CheckKeys(JsonElement element, params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!set.Contains(property.Name)) throw SchemaError($"unknown field '{property.Name}'");
    }

    private static JsonElement Required(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : throw SchemaError($"missing field '{name}'");

    private static JsonElement? OptionalObject(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) throw SchemaError($"field '{name}' must not be null");
        if (value.ValueKind != JsonValueKind.Object) throw SchemaError($"field '{name}' must be an object");
        return value;
    }

    private static string Str(JsonElement element, string name, int maxLength)
    {
        var value = Required(element, name);
        if (value.ValueKind != JsonValueKind.String) throw SchemaError($"field '{name}' must be a string");
        var text = value.GetString()!;
        if (text.Length == 0 || text.Length > maxLength) throw SchemaError($"field '{name}' has an invalid length");
        return text;
    }

    private static string? OptionalString(JsonElement element, string name, int maxLength)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw SchemaError($"field '{name}' must be a string");
        var text = value.GetString()!;
        if (text.Length > maxLength) throw SchemaError($"field '{name}' is too long");
        return text;
    }

    private static int Int(JsonElement element, string name)
    {
        var value = Required(element, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw SchemaError($"field '{name}' must be an integer");
        return number;
    }

    private static long Long(JsonElement element, string name)
    {
        var value = Required(element, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
            throw SchemaError($"field '{name}' must be an int64");
        return number;
    }

    private static bool Bool(JsonElement element, string name)
    {
        var value = Required(element, name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw SchemaError($"field '{name}' must be a boolean")
        };
    }

    private static IReadOnlyList<string> StrArray(JsonElement element, string name, int maxItems, int maxLength)
    {
        var value = Required(element, name);
        if (value.ValueKind != JsonValueKind.Array) throw SchemaError($"field '{name}' must be an array");
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (items.Count >= maxItems) throw SchemaError($"field '{name}' has too many items");
            if (item.ValueKind != JsonValueKind.String) throw SchemaError($"field '{name}' must contain strings");
            var text = item.GetString()!;
            if (text.Length == 0 || text.Length > maxLength) throw SchemaError($"field '{name}' contains an invalid value");
            if (!seen.Add(text)) throw SchemaError($"field '{name}' contains duplicates");
            items.Add(text);
        }
        return items;
    }

    private static DateTimeOffset TimestampField(JsonElement element, string name)
    {
        var value = Required(element, name);
        if (value.ValueKind != JsonValueKind.String) throw SchemaError($"field '{name}' must be a timestamp");
        return Timestamp.Parse(value.GetString()!);
    }

    private static UpdateManifestException SchemaError(string message) => new(UpdateErrorCode.UpdSchema, message);

    internal static string ComputeManifestSha256(ReadOnlySpan<byte> manifest) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifest)).ToLowerInvariant();
}

/// <summary>Payload schema detection: schema 1 (legacy) or schema 2 (MIGA-1).</summary>
public static class ManifestSchema
{
    public const int LegacyPayloadSchema = 1;
    public const int UpdatePayloadSchema = 2;

    public static int Detect(ReadOnlySpan<byte> manifest)
    {
        // The envelope is always schema 1; the signed payload carries the version.
        var envelope = EnvelopeCodec.Parse(manifest);
        var preview = CanonicalJson.ReadPreview(envelope.PayloadBytes);
        return preview.Schema switch
        {
            LegacyPayloadSchema => LegacyPayloadSchema,
            UpdatePayloadSchema => UpdatePayloadSchema,
            _ => throw new UpdateManifestException(UpdateErrorCode.UpdSchema,
                $"payload.schema {preview.Schema} is not supported")
        };
    }
}

/// <summary>
/// Fail-closed schema-2 verification pipeline. Same order and same trust anchors as the v1
/// verifier: envelope → signatures → canonical → schema → channel → sequence → time →
/// revocation → applicability → artifact path/origin → artifact bytes.
/// </summary>
public static class ManifestV2Verifier
{
    public sealed record V2Result(
        VerificationOutcome Outcome,
        UpdateErrorCode Code,
        string Detail,
        UpdatePayloadV2? Payload = null,
        SelectedArtifact? Artifact = null,
        string? ManifestSha256 = null)
    {
        public bool Ok => Outcome == VerificationOutcome.Ok;
    }

    public static V2Result Verify(
        byte[] manifest,
        TrustStore trust,
        TargetContext context,
        DateTimeOffset now,
        string origin,
        bool requireCanonical = true,
        SequenceStore? store = null,
        bool recordState = false,
        string? artifactPath = null,
        bool allowNonStandardPort = false)
    {
        try
        {
            var originUri = NormalizeOrigin(origin, allowNonStandardPort);
            var envelope = EnvelopeCodec.Parse(manifest);
            var preview = CanonicalJson.ReadPreview(envelope.PayloadBytes);
            if (preview.Schema != PayloadV2Codec.Schema)
                return Fail(UpdateErrorCode.UpdSchema,
                    $"payload.schema {preview.Schema} is not {PayloadV2Codec.Schema}; a MIGA-1 client reads schema 2 only");
            if (!envelope.Signatures.Any(signature => string.Equals(signature.KeyId, preview.KeyId, StringComparison.Ordinal)))
                return Fail(UpdateErrorCode.UpdEnvelope, "no envelope signature matches payload.key_id");
            var signatureCheck = SignatureVerifier.VerifyAll(envelope.PayloadBytes, envelope.Signatures, trust, now);
            if (!signatureCheck.Ok) return Fail(signatureCheck.Code, signatureCheck.Detail);

            byte[] canonical;
            try
            {
                canonical = CanonicalJson.Canonicalize(envelope.PayloadBytes);
            }
            catch (UpdateManifestException error)
            {
                return Fail(error.Code, error.Message);
            }
            if (requireCanonical && !canonical.AsSpan().SequenceEqual(envelope.PayloadBytes))
                return Fail(UpdateErrorCode.UpdCanonical, "payload is not canonical; re-canonicalization differs");

            var payload = PayloadV2Codec.Parse(canonical);
            if (!string.Equals(payload.Channel, context.Channel, StringComparison.Ordinal))
                return Fail(UpdateErrorCode.UpdChannel,
                    $"manifest channel '{payload.Channel}' does not match '{context.Channel}'");

            var sequenceStore = store as SequenceStore;
            if (sequenceStore is not null && sequenceStore.IsSequenceStale(payload.Channel, payload.Sequence))
                return Fail(UpdateErrorCode.UpdSequence,
                    $"sequence {payload.Sequence} is not newer than the saved sequence");

            var skew = TimeSpan.FromMinutes(10);
            if (now < payload.NotBefore - skew) return Fail(UpdateErrorCode.UpdNotYet, "manifest is not valid yet");
            if (now > payload.NotAfter + skew) return Fail(UpdateErrorCode.UpdExpired, "manifest has expired");
            if (payload.GeneratedAt > now + TimeSpan.FromHours(1))
                return Fail(UpdateErrorCode.UpdNotYet, "generated_at is in the future");

            if (payload.Revoked) return Fail(UpdateErrorCode.UpdRevoked, "manifest is revoked");
            var installedIdentities = new[] { context.InstalledVersion, context.InstalledVersionCode?.ToString() };
            if (payload.RevokedReleases.Any(release => installedIdentities.Any(identity =>
                    string.Equals(identity, release, StringComparison.Ordinal))))
                return Fail(UpdateErrorCode.UpdRevoked, "installed release is revoked");
            if (envelope.Signatures.Any(signature => payload.RevokedKeys.Contains(signature.KeyId, StringComparer.Ordinal)))
                return Fail(UpdateErrorCode.UpdKeyRevoked, "a signing key is revoked");
            if (payload.RevocationSequence > 0 && sequenceStore is not null &&
                sequenceStore.IsRevocationStale(payload.Channel, payload.RevocationSequence))
                return Fail(UpdateErrorCode.UpdRevoked, "revocation_sequence is not newer than saved");

            var selected = SelectApplicable(payload, context, originUri, out var artifact, out var failure);
            if (!selected) return failure!;

            if (artifactPath is not null)
            {
                var artifactCheck = PackageHash.Verify(artifactPath, artifact.Size, artifact.Sha256);
                if (artifactCheck.Code != UpdateErrorCode.None) return Fail(artifactCheck.Code, artifactCheck.Detail);
            }

            var manifestSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifest))
                .ToLowerInvariant();
            if (recordState && sequenceStore is not null)
                sequenceStore.Record(payload.Channel, payload.Sequence, payload.RevocationSequence, payload.KeyId,
                    manifestSha256, now);
            return new V2Result(VerificationOutcome.Ok, UpdateErrorCode.None, string.Empty, payload, artifact,
                manifestSha256);
        }
        catch (UpdateManifestException error)
        {
            return Fail(error.Code, error.Message);
        }
        catch (IOException error)
        {
            return Fail(UpdateErrorCode.IoError, error.Message);
        }
        catch (UnauthorizedAccessException error)
        {
            return Fail(UpdateErrorCode.IoError, error.Message);
        }
        catch (UriFormatException error)
        {
            return Fail(UpdateErrorCode.UpdUrl, error.Message);
        }
    }

    /// <summary>
    /// Canonical source origin: https, no userinfo/query/fragment/path, public host, port 443
    /// (non-standard ports are only honoured by test builds).
    /// </summary>
    public static Uri NormalizeOrigin(string origin, bool allowNonStandardPort = false)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin is not an absolute URI");
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must use https");
        if (uri.UserInfo.Length != 0) throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must not contain userinfo");
        if (uri.Query.Length != 0) throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must not contain a query");
        if (uri.Fragment.Length != 0) throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must not contain a fragment");
        if (uri.AbsolutePath is not ("" or "/"))
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin must not contain a path");
        if (!allowNonStandardPort && uri.Port != 443)
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, $"origin port {uri.Port} is not 443");
        if (uri.Host.Length == 0 || uri.Host.Length > 253)
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin host is out of range");
        if (!uri.Host.Equals(uri.Host.ToLowerInvariant(), StringComparison.Ordinal))
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin host must be lower case");
        if (uri.Host.EndsWith('.')) throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin host has a trailing dot");
        var host = uri.Host;
        // allowNonStandardPort is the developer-stand switch: it permits a local test origin
        // with an explicit port. Production verification never sets it.
        if (!allowNonStandardPort &&
            (host is "localhost" || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
             host == "::1" || host == "[::1]" || host.StartsWith("127.", StringComparison.Ordinal) ||
             host.StartsWith("10.", StringComparison.Ordinal) || host.StartsWith("192.168.", StringComparison.Ordinal) ||
             host.StartsWith("169.254.", StringComparison.Ordinal) || host.StartsWith("0.", StringComparison.Ordinal)))
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin host is local or non-public");
        if (System.Net.IPAddress.TryParse(host, out var address) && IsPrivate(address) && !allowNonStandardPort)
            throw new UpdateManifestException(UpdateErrorCode.UpdUrl, "origin address is private");
        return new Uri($"https://{host}{(allowNonStandardPort && uri.Port != 443 ? ":" + uri.Port : string.Empty)}/",
            UriKind.Absolute);
    }

    private static bool IsPrivate(System.Net.IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) || bytes[0] == 127 || bytes[0] == 0 ||
                   (bytes[0] == 169 && bytes[1] == 254);
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || System.Net.IPAddress.IsLoopback(address);
    }

    private static bool SelectApplicable(UpdatePayloadV2 payload, TargetContext context, Uri origin,
        out SelectedArtifact artifact, out V2Result? failure)
    {
        artifact = null!;
        failure = null;
        if (string.Equals(context.Platform, "windows", StringComparison.Ordinal))
        {
            if (payload.Windows is not { } windows)
            {
                failure = NoUpdate(UpdateErrorCode.UpdPlatform, "manifest has no windows block");
                return false;
            }
            if (context.OsBuild is not { } osBuild)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability, "windows context has no os_build");
                return false;
            }
            if (osBuild < windows.MinOsBuild)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability,
                    $"windows build {osBuild} is below min_os_build {windows.MinOsBuild}");
                return false;
            }
            if (!MigaVersion.TryParse(context.InstalledVersion, out var installed))
            {
                failure = Fail(UpdateErrorCode.UpdApplicability, "installed version is not parseable");
                return false;
            }
            if (MigaVersion.Compare(installed, windows.MinSupported) < 0)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability,
                    $"installed version {context.InstalledVersion} is below min_supported {windows.MinSupported}");
                return false;
            }
            if (MigaVersion.Compare(installed, windows.ProductVersion) >= 0)
            {
                failure = Fail(UpdateErrorCode.UpdDowngrade,
                    $"manifest version {windows.ProductVersion} is not newer than installed {context.InstalledVersion}");
                return false;
            }
            if (windows.Msp is { } msp && string.Equals(context.InstalledVersion, msp.BaseProductVersion, StringComparison.Ordinal))
            {
                var mspUri = ArtifactPath.Resolve(origin.ToString(), msp.Path);
                failure = CheckArtifactOrigin(mspUri, origin);
                if (failure is not null) return false;
                artifact = new SelectedArtifact("windows", "msp", mspUri.ToString(), msp.Size, msp.Sha256,
                    msp.BaseProductVersion);
            }
            else
            {
                var msiUri = ArtifactPath.Resolve(origin.ToString(), windows.Path);
                failure = CheckArtifactOrigin(msiUri, origin);
                if (failure is not null) return false;
                artifact = new SelectedArtifact("windows", "msi", msiUri.ToString(), windows.Size, windows.Sha256, null);
            }
            return true;
        }
        if (string.Equals(context.Platform, "android", StringComparison.Ordinal))
        {
            if (payload.Android is not { } android)
            {
                failure = NoUpdate(UpdateErrorCode.UpdPlatform, "manifest has no android block");
                return false;
            }
            if (context.Sdk is not { } sdk)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability, "android context has no sdk");
                return false;
            }
            if (sdk < android.MinSdk)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability,
                    $"sdk {sdk} is below min_sdk {android.MinSdk}");
                return false;
            }
            if (context.InstalledVersionCode is not { } installedCode)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability, "android context has no version_code");
                return false;
            }
            if (installedCode < android.MinSupportedCode)
            {
                failure = Fail(UpdateErrorCode.UpdApplicability,
                    $"installed versionCode {installedCode} is below min_supported_code {android.MinSupportedCode}");
                return false;
            }
            if (installedCode >= android.VersionCode)
            {
                failure = Fail(UpdateErrorCode.UpdDowngrade,
                    $"manifest versionCode {android.VersionCode} is not newer than installed {installedCode}");
                return false;
            }
            if (context.ApplicationId is { } applicationId &&
                !string.Equals(applicationId, "org.miga.android", StringComparison.Ordinal))
            {
                failure = Fail(UpdateErrorCode.UpdApplicability, "installed applicationId is not org.miga.android");
                return false;
            }
            var apkUri = ArtifactPath.Resolve(origin.ToString(), android.Path);
            failure = CheckArtifactOrigin(apkUri, origin);
            if (failure is not null) return false;
            artifact = new SelectedArtifact("android", "apk", apkUri.ToString(), android.Size, android.Sha256, null);
            return true;
        }
        failure = Fail(UpdateErrorCode.UpdApplicability, "unknown platform in context");
        return false;
    }

    private static V2Result? CheckArtifactOrigin(Uri artifact, Uri origin)
    {
        if (!string.Equals(artifact.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return Fail(UpdateErrorCode.UpdUrl, "artifact URL must use https");
        if (!string.Equals(artifact.Host, origin.Host, StringComparison.OrdinalIgnoreCase) || artifact.Port != origin.Port)
            return Fail(UpdateErrorCode.UpdUrl, "artifact origin differs from manifest origin");
        return null;
    }

    private static V2Result Fail(UpdateErrorCode code, string detail) =>
        new(VerificationOutcome.Failed, code, detail);

    private static V2Result NoUpdate(UpdateErrorCode code, string detail) =>
        new(VerificationOutcome.NoUpdate, code, detail);
}
