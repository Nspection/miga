using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Miga.UpdateManifest;

public sealed record MspPatch(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("base_product_version")] string BaseProductVersion);

public sealed record WindowsRelease(
    [property: JsonPropertyName("product_version")] string ProductVersion,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("app_sha256")] string AppSha256,
    [property: JsonPropertyName("service_sha256")] string ServiceSha256,
    [property: JsonPropertyName("windivert_sha256")] string WindivertSha256,
    [property: JsonPropertyName("min_os_build")] int MinOsBuild,
    [property: JsonPropertyName("min_supported")] string MinSupported,
    [property: JsonPropertyName("notes_ru")] string? NotesRu,
    [property: JsonPropertyName("msp")] MspPatch? Msp);

public sealed record AndroidRelease(
    [property: JsonPropertyName("version_code")] long VersionCode,
    [property: JsonPropertyName("version_name")] string VersionName,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("min_sdk")] int MinSdk,
    [property: JsonPropertyName("min_supported_code")] long MinSupportedCode,
    [property: JsonPropertyName("signer_sha256")] string SignerSha256,
    [property: JsonPropertyName("notes_ru")] string? NotesRu);

public sealed record UpdatePayload(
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
    [property: JsonPropertyName("windows")] WindowsRelease? Windows,
    [property: JsonPropertyName("android")] AndroidRelease? Android);

/// <summary>Payload parser/writer for ARCH-A-SECURITY §2. Closed schema: unknown fields are UPD_SCHEMA.</summary>
public static class PayloadCodec
{
    public const string Purpose = "miga-update-manifest-v1";
    public const string Product = "miga";
    public const int Schema = 1;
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

    public static byte[] Write(UpdatePayload payload)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(payload, SerializerOptions);
        var canonical = CanonicalJson.Canonicalize(serialized);
        _ = Parse(canonical); // self-check: a written payload must satisfy the closed schema
        return canonical;
    }

    public static UpdatePayload Parse(ReadOnlySpan<byte> canonicalPayload)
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

            var payload = new UpdatePayload(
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

    private static WindowsRelease ParseWindows(JsonElement element)
    {
        CheckKeys(element, "product_version", "url", "size", "sha256", "app_sha256", "service_sha256",
            "windivert_sha256", "min_os_build", "min_supported", "notes_ru", "msp");
        return new WindowsRelease(
            ProductVersion: Str(element, "product_version", 32),
            Url: Str(element, "url", 2048),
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

    private static MspPatch ParseMsp(JsonElement element)
    {
        CheckKeys(element, "url", "size", "sha256", "base_product_version");
        return new MspPatch(
            Url: Str(element, "url", 2048),
            Size: Long(element, "size"),
            Sha256: Str(element, "sha256", 64),
            BaseProductVersion: Str(element, "base_product_version", 32));
    }

    private static AndroidRelease ParseAndroid(JsonElement element)
    {
        CheckKeys(element, "version_code", "version_name", "url", "size", "sha256", "min_sdk",
            "min_supported_code", "signer_sha256", "notes_ru");
        return new AndroidRelease(
            VersionCode: Long(element, "version_code"),
            VersionName: Str(element, "version_name", 64),
            Url: Str(element, "url", 2048),
            Size: Long(element, "size"),
            Sha256: Str(element, "sha256", 64),
            MinSdk: Int(element, "min_sdk"),
            MinSupportedCode: Long(element, "min_supported_code"),
            SignerSha256: Str(element, "signer_sha256", 64),
            NotesRu: OptionalString(element, "notes_ru", MaxNotesLength));
    }

    private static void Validate(UpdatePayload payload)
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
            RequireUrl(windows.Url, "windows.url");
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
                RequireUrl(msp.Url, "windows.msp.url");
                RequireHash(msp.Sha256, "windows.msp.sha256");
                RequireVersion(msp.BaseProductVersion, "windows.msp.base_product_version");
                RequireSize(msp.Size, "windows.msp.size");
                if (Version.Parse(msp.BaseProductVersion) >= Version.Parse(windows.ProductVersion))
                    throw SchemaError("windows.msp.base_product_version must be older than product_version");
            }
        }

        if (payload.Android is { } android)
        {
            RequireUrl(android.Url, "android.url");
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

    private static void RequireUrl(string value, string field)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Host.Length == 0 || uri.Host.Length > 255 ||
            uri.AbsolutePath.Length == 0)
            throw SchemaError(field + " must be an absolute https URL without userinfo or fragment");
    }

    private static void CheckKeys(JsonElement element, params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!set.Contains(property.Name)) throw SchemaError($"unknown field '{property.Name}'");
    }

    private static JsonElement Required(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value
            : throw SchemaError($"missing field '{name}'");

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
}

public static class Timestamp
{
    public const string Format = "yyyy-MM-ddTHH:mm:ssZ";

    public static DateTimeOffset Parse(string value)
    {
        if (!DateTimeOffset.TryParseExact(value, Format, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw new UpdateManifestException(UpdateErrorCode.UpdSchema,
                $"timestamp '{value}' must use {Format}");
        if (parsed.Offset != TimeSpan.Zero)
            throw new UpdateManifestException(UpdateErrorCode.UpdSchema, $"timestamp '{value}' must be UTC");
        return parsed;
    }

    public static string FormatValue(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture);
}

internal sealed class TimestampConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Timestamp.Parse(reader.GetString() ?? throw new JsonException("timestamp is null"));

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Timestamp.FormatValue(value));
}
