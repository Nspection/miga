using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Miga.UpdateManifest;

/// <summary>Trusted verification key: SPKI is embedded; its SHA-256 is pinned (ARCH-A-SECURITY §4–§5).</summary>
public sealed class TrustedKey : IDisposable
{
    internal TrustedKey(string keyId, ECDsa key, byte[] spki, string spkiSha256,
        DateTimeOffset? validFrom, DateTimeOffset? validTo)
    {
        KeyId = keyId;
        Key = key;
        Spki = spki;
        SpkiSha256 = spkiSha256;
        ValidFrom = validFrom;
        ValidTo = validTo;
    }

    public string KeyId { get; }
    public ECDsa Key { get; }
    public byte[] Spki { get; }
    public string SpkiSha256 { get; }
    public DateTimeOffset? ValidFrom { get; }
    public DateTimeOffset? ValidTo { get; }

    public void Dispose() => Key.Dispose();
}

public sealed class TrustStore : IDisposable
{
    private readonly Dictionary<string, TrustedKey> keys = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, TrustedKey> Keys => keys;

    public static TrustStore LoadKeyring(ReadOnlySpan<byte> json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 4
            });
        }
        catch (JsonException error)
        {
            throw new UpdateManifestException(UpdateErrorCode.UpdKeyInvalid, "keyring is not valid JSON", error);
        }

        var store = new TrustStore();
        try
        {
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw Invalid("keyring root must be an object");
                foreach (var property in root.EnumerateObject())
                    if (property.Name is not ("schema" or "keys")) throw Invalid($"unknown keyring field '{property.Name}'");
                if (root.GetProperty("schema").GetInt32() != 1) throw Invalid("keyring.schema must be 1");
                if (!root.TryGetProperty("keys", out var keysElement) || keysElement.ValueKind != JsonValueKind.Array)
                    throw Invalid("keyring.keys is missing or not an array");
                var count = 0;
                foreach (var item in keysElement.EnumerateArray())
                {
                    if (++count > 8) throw Invalid("keyring has too many keys");
                    if (item.ValueKind != JsonValueKind.Object) throw Invalid("keyring key must be an object");
                    foreach (var property in item.EnumerateObject())
                        if (property.Name is not ("key_id" or "alg" or "public_key_spki" or "spki_sha256" or "valid_from" or "valid_to"))
                            throw Invalid($"unknown keyring key field '{property.Name}'");
                    var keyId = RequiredString(item, "key_id");
                    if (!KeyMaterial.IsValidKeyId(keyId)) throw Invalid("keyring.key_id is malformed");
                    var alg = RequiredString(item, "alg");
                    if (!string.Equals(alg, EnvelopeCodec.RequiredAlgorithm, StringComparison.Ordinal))
                        throw Invalid("keyring.alg must be ES256-DER");
                    var spki = Base64.DecodeStrict(RequiredString(item, "public_key_spki"), 512);
                    var pin = RequiredString(item, "spki_sha256");
                    if (!Regex.IsMatch(pin, "^[0-9a-f]{64}$")) throw Invalid("keyring.spki_sha256 is malformed");
                    var computed = Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();
                    if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(pin)))
                        throw Invalid($"keyring pin mismatch for '{keyId}'");
                    var key = KeyMaterial.ImportPublic(spki);
                    var validFrom = OptionalTimestamp(item, "valid_from");
                    var validTo = OptionalTimestamp(item, "valid_to");
                    if (validFrom is { } from && validTo is { } to && from >= to)
                        throw Invalid($"keyring validity window for '{keyId}' is empty");
                    if (!store.keys.TryAdd(keyId, new TrustedKey(keyId, key, spki, pin, validFrom, validTo)))
                    {
                        key.Dispose();
                        throw Invalid($"duplicate key_id '{keyId}' in keyring");
                    }
                }
                if (store.keys.Count == 0) throw Invalid("keyring has no keys");
            }
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public bool TryGet(string keyId, out TrustedKey key) => keys.TryGetValue(keyId, out key!);

    public void Dispose()
    {
        foreach (var key in keys.Values) key.Dispose();
        keys.Clear();
    }

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw Invalid($"keyring.{name} is missing or not a string");

    private static DateTimeOffset? OptionalTimestamp(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid($"keyring.{name} must be a timestamp");
        return Timestamp.Parse(value.GetString()!);
    }

    private static UpdateManifestException Invalid(string message) => new(UpdateErrorCode.UpdKeyInvalid, message);
}

public static class KeyMaterial
{
    public const string Algorithm = EnvelopeCodec.RequiredAlgorithm;
    public const string CurveOid = "1.2.840.10045.3.1.7";
    private static readonly Regex KeyIdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    public static bool IsValidKeyId(string value) => KeyIdPattern.IsMatch(value);

    public static ECDsa GeneratePrivate()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        EnsureP256(key);
        return key;
    }

    public static byte[] ExportPublicSpki(ECDsa key) => key.ExportSubjectPublicKeyInfo();

    public static string SpkiSha256(ReadOnlySpan<byte> spki) =>
        Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();

    public static ECDsa ImportPublic(ReadOnlySpan<byte> spki)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length) throw Invalid("SPKI has trailing bytes");
            EnsureP256(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public static ECDsa ImportPrivate(ReadOnlySpan<byte> pkcs8)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out var read);
            if (read != pkcs8.Length) throw Invalid("PKCS#8 has trailing bytes");
            EnsureP256(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public static void EnsureP256(ECDsa key)
    {
        var parameters = key.ExportParameters(false);
        var oid = parameters.Curve.Oid.Value;
        var named = parameters.Curve.IsNamed &&
                    (string.Equals(oid, CurveOid, StringComparison.Ordinal) ||
                     parameters.Curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" ||
                     (parameters.Curve.Oid.FriendlyName?.Contains("P-256", StringComparison.OrdinalIgnoreCase) ?? false));
        if (key.KeySize != 256 || !named)
            throw new UpdateManifestException(UpdateErrorCode.UpdKeyInvalid, "only ECDSA P-256 keys are supported");
    }

    public static string WritePrivateKeyFile(string keyId, ECDsa key)
    {
        if (!IsValidKeyId(keyId)) throw Invalid("key_id is malformed");
        var spki = ExportPublicSpki(key);
        var document = new
        {
            schema = 1,
            key_id = keyId,
            alg = Algorithm,
            private_key_pkcs8 = Base64.Encode(key.ExportPkcs8PrivateKey()),
            public_key_spki = Base64.Encode(spki),
            spki_sha256 = SpkiSha256(spki)
        };
        return JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
    }

    public static (string KeyId, ECDsa Key) ReadPrivateKeyFile(ReadOnlySpan<byte> json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json.ToArray());
        }
        catch (JsonException error)
        {
            throw Invalid("key file is not valid JSON", error);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid("key file root must be an object");
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("schema" or "key_id" or "alg" or "private_key_pkcs8" or "public_key_spki" or "spki_sha256"))
                    throw Invalid($"unknown key file field '{property.Name}'");
            if (root.GetProperty("schema").GetInt32() != 1) throw Invalid("key file schema must be 1");
            var keyId = root.GetProperty("key_id").GetString()!;
            if (!IsValidKeyId(keyId)) throw Invalid("key file key_id is malformed");
            if (!string.Equals(root.GetProperty("alg").GetString(), Algorithm, StringComparison.Ordinal))
                throw Invalid("key file alg must be ES256-DER");
            var privateKey = Base64.DecodeStrict(root.GetProperty("private_key_pkcs8").GetString()!, 256);
            var key = ImportPrivate(privateKey);
            var spki = ExportPublicSpki(key);
            var expected = root.GetProperty("spki_sha256").GetString()!;
            if (!string.Equals(SpkiSha256(spki), expected, StringComparison.Ordinal))
            {
                key.Dispose();
                throw Invalid("private key does not match its SPKI pin");
            }
            return (keyId, key);
        }
    }

    public static string WriteKeyring(IEnumerable<(string KeyId, ECDsa Key, DateTimeOffset? ValidFrom, DateTimeOffset? ValidTo)> keys)
    {
        var entries = new List<object>();
        foreach (var (keyId, key, validFrom, validTo) in keys)
        {
            if (!IsValidKeyId(keyId)) throw Invalid("key_id is malformed");
            var spki = ExportPublicSpki(key);
            entries.Add(new
            {
                key_id = keyId,
                alg = Algorithm,
                public_key_spki = Base64.Encode(spki),
                spki_sha256 = SpkiSha256(spki),
                valid_from = validFrom is { } from ? Timestamp.FormatValue(from) : null,
                valid_to = validTo is { } to ? Timestamp.FormatValue(to) : null
            });
        }
        return JsonSerializer.Serialize(new { schema = 1, keys = entries },
            new JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
    }

    private static UpdateManifestException Invalid(string message, Exception? inner = null) =>
        new(UpdateErrorCode.UpdKeyInvalid, message, inner);
}

public static class ManifestSigner
{
    public static ManifestSignature Sign(ReadOnlySpan<byte> payload, string keyId, ECDsa key)
    {
        if (!KeyMaterial.IsValidKeyId(keyId))
            throw new UpdateManifestException(UpdateErrorCode.UpdKeyInvalid, "key_id is malformed");
        KeyMaterial.EnsureP256(key);
        var signature = key.SignData(payload.ToArray(), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new ManifestSignature(keyId, KeyMaterial.Algorithm, signature);
    }

    public static byte[] CreateEnvelope(byte[] canonicalPayload, params ManifestSignature[] signatures) =>
        EnvelopeCodec.Create(canonicalPayload, signatures);
}

public static class SignatureVerifier
{
    public static (bool Ok, UpdateErrorCode Code, string Detail) VerifyAll(
        ReadOnlySpan<byte> payload, IReadOnlyList<ManifestSignature> signatures, TrustStore store, DateTimeOffset now)
    {
        foreach (var signature in signatures)
        {
            if (!store.TryGet(signature.KeyId, out var trusted))
                return (false, UpdateErrorCode.UpdKeyUnknown, $"key '{signature.KeyId}' is not trusted");
            if (trusted.ValidFrom is { } from && now < from)
                return (false, UpdateErrorCode.UpdKeyUnknown, $"key '{signature.KeyId}' is not valid yet");
            if (trusted.ValidTo is { } to && now > to)
                return (false, UpdateErrorCode.UpdKeyUnknown, $"key '{signature.KeyId}' has expired");
            bool valid;
            try
            {
                valid = trusted.Key.VerifyData(payload.ToArray(), signature.Signature,
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }
            catch (CryptographicException)
            {
                valid = false;
            }
            if (!valid)
                return (false, UpdateErrorCode.UpdSigInvalid, $"signature by '{signature.KeyId}' is invalid");
        }
        return (true, UpdateErrorCode.None, string.Empty);
    }
}
