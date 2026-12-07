using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Miga.UpdateManifest;

public sealed record ManifestSignature(string KeyId, string Alg, byte[] Signature);

public sealed record SignedEnvelope(byte[] PayloadBytes, IReadOnlyList<ManifestSignature> Signatures, int Schema);

/// <summary>
/// Envelope from ARCH-A-SECURITY §2:
/// {"schema":1,"payload":"&lt;base64(canonical payload)&gt;","signatures":[{"key_id","alg","sig"}]}
/// The envelope itself is not signed; key_id/schema are cross-checked against the payload.
/// </summary>
public static class EnvelopeCodec
{
    public const int MaxEnvelopeBytes = 96 * 1024;
    public const int MaxPayloadBytes = CanonicalJson.MaxPayloadBytes;
    public const int MaxSignatures = 2;
    public const string RequiredAlgorithm = "ES256-DER";

    private static readonly Regex KeyIdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    public static SignedEnvelope Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length == 0) throw Envelope("manifest is empty");
        if (json.Length > MaxEnvelopeBytes)
            throw Envelope($"manifest exceeds {MaxEnvelopeBytes} bytes");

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
            throw Envelope("manifest is not valid JSON: " + error.Message, error);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Envelope("manifest root must be an object");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name is not ("schema" or "payload" or "signatures"))
                    throw Envelope($"unknown envelope field '{property.Name}'");
                if (!keys.Add(property.Name)) throw Envelope($"duplicate envelope field '{property.Name}'");
            }
            if (!root.TryGetProperty("schema", out var schemaElement) || schemaElement.ValueKind != JsonValueKind.Number ||
                !schemaElement.TryGetInt32(out var schema) || schema != 1)
                throw Envelope("envelope.schema must be 1");
            if (!root.TryGetProperty("payload", out var payloadElement) || payloadElement.ValueKind != JsonValueKind.String)
                throw Envelope("envelope.payload is missing or not a string");
            var payload = Base64.DecodeStrict(payloadElement.GetString()!, MaxPayloadBytes);
            if (payload.Length == 0) throw Envelope("envelope.payload is empty");

            if (!root.TryGetProperty("signatures", out var signaturesElement) || signaturesElement.ValueKind != JsonValueKind.Array)
                throw Envelope("envelope.signatures is missing or not an array");
            var signatures = new List<ManifestSignature>();
            var keyIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in signaturesElement.EnumerateArray())
            {
                if (signatures.Count >= MaxSignatures)
                    throw Envelope($"envelope.signatures must contain 1..{MaxSignatures} items");
                if (item.ValueKind != JsonValueKind.Object) throw Envelope("signature must be an object");
                var itemKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                {
                    if (property.Name is not ("key_id" or "alg" or "sig"))
                        throw Envelope($"unknown signature field '{property.Name}'");
                    if (!itemKeys.Add(property.Name)) throw Envelope($"duplicate signature field '{property.Name}'");
                }
                var keyId = RequireString(item, "key_id");
                if (!KeyIdPattern.IsMatch(keyId)) throw Envelope("signature.key_id is malformed");
                var alg = RequireString(item, "alg");
                if (!string.Equals(alg, RequiredAlgorithm, StringComparison.Ordinal))
                    throw Envelope($"signature.alg must be {RequiredAlgorithm}");
                var signature = Base64.DecodeStrict(RequireString(item, "sig"), 128);
                if (signature.Length is < 8 or > 80) throw Envelope("signature is not a DER ECDSA P-256 signature");
                if (!keyIds.Add(keyId)) throw Envelope($"duplicate signature key_id '{keyId}'");
                signatures.Add(new ManifestSignature(keyId, alg, signature));
            }
            if (signatures.Count == 0) throw Envelope("envelope.signatures must not be empty");
            return new SignedEnvelope(payload, signatures, schema);
        }
    }

    /// <summary>Creates an envelope without validating the payload; callers must validate first.</summary>
    public static byte[] Create(ReadOnlySpan<byte> payload, IReadOnlyList<ManifestSignature> signatures)
    {
        if (payload.Length is 0 or > MaxPayloadBytes) throw Envelope("payload size is out of range");
        if (signatures.Count is 0 or > MaxSignatures) throw Envelope("signatures count is out of range");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 1);
            writer.WriteString("payload", Convert.ToBase64String(payload));
            writer.WriteStartArray("signatures");
            foreach (var signature in signatures)
            {
                writer.WriteStartObject();
                writer.WriteString("key_id", signature.KeyId);
                writer.WriteString("alg", signature.Alg);
                writer.WriteString("sig", Convert.ToBase64String(signature.Signature));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static string RequireString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw Envelope($"signature.{name} is missing or not a string");

    private static UpdateManifestException Envelope(string message, Exception? inner = null) =>
        new(UpdateErrorCode.UpdEnvelope, message, inner);
}

public static class Base64
{
    /// <summary>Standard alphabet, mandatory padding, no whitespace; re-encode must match.</summary>
    public static byte[] DecodeStrict(string value, int maxBytes)
    {
        if (value.Length == 0 || value.Length % 4 != 0)
            throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 length is invalid");
        var firstPadding = value.IndexOf('=');
        var alphabetLength = firstPadding < 0 ? value.Length : firstPadding;
        if (firstPadding >= 0)
        {
            var padding = value.Length - firstPadding;
            if (padding is < 1 or > 2)
                throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 padding is invalid");
            for (var index = firstPadding; index < value.Length; index++)
                if (value[index] != '=')
                    throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 padding is invalid");
        }
        for (var index = 0; index < alphabetLength; index++)
        {
            var character = value[index];
            if (!(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/'))
                throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 contains a non-alphabet character");
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch (FormatException error)
        {
            throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 is invalid", error);
        }
        if (bytes.Length > maxBytes)
            throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 payload exceeds the limit");
        if (!string.Equals(Convert.ToBase64String(bytes), value, StringComparison.Ordinal))
            throw new UpdateManifestException(UpdateErrorCode.UpdBase64, "base64 is not canonical");
        return bytes;
    }

    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes);
}
