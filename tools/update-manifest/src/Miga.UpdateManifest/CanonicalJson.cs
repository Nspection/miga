using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Miga.UpdateManifest;

/// <summary>
/// Canonical JSON profile from ARCH-A-SECURITY §3: ASCII keys sorted by bytes,
/// int64-only numbers, no null, NFC strings, control chars as lowercase \u00xx.
/// The canonical form is the signed payload; envelopes are not canonicalized.
/// </summary>
public static class CanonicalJson
{
    public const int MaxPayloadBytes = 64 * 1024;
    public const int MaxDepth = 8;
    public const int MaxKeysPerObject = 64;
    public const int MaxArrayItems = 64;
    public const int MaxStringBytes = 8 * 1024;

    private static readonly Regex KeyPattern = new("^[a-z0-9_.-]{1,48}$", RegexOptions.CultureInvariant);
    private static readonly Regex IntegerPattern = new("^-?(0|[1-9][0-9]{0,18})$", RegexOptions.CultureInvariant);

    public static byte[] Canonicalize(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 0) throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload is empty");
        if (utf8.Length > MaxPayloadBytes)
            throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, $"payload exceeds {MaxPayloadBytes} bytes");
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
            throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "UTF-8 BOM is not allowed");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxDepth
            });
        }
        catch (JsonException error)
        {
            throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload is not valid JSON: " + error.Message, error);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new UpdateManifestException(UpdateErrorCode.UpdCanonical, "payload root must be an object");
            var builder = new StringBuilder(utf8.Length);
            WriteElement(document.RootElement, builder, depth: 1);
            return Encoding.UTF8.GetBytes(builder.ToString());
        }
    }

    public static bool IsCanonical(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return Canonicalize(utf8).AsSpan().SequenceEqual(utf8);
        }
        catch (UpdateManifestException)
        {
            return false;
        }
    }

    /// <summary>Bounded structural scan used before signature validation (§6 step 3).</summary>
    public static PayloadPreview ReadPreview(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 0) throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload is empty");
        if (utf8.Length > MaxPayloadBytes)
            throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, $"payload exceeds {MaxPayloadBytes} bytes");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxDepth
            });
        }
        catch (JsonException error)
        {
            throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload is not valid JSON: " + error.Message, error);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload root must be an object");
            ScanLimits(root, depth: 1);
            if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out var schemaValue))
                throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload.schema is missing or not an integer");
            if (!root.TryGetProperty("key_id", out var keyId) || keyId.ValueKind != JsonValueKind.String)
                throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload.key_id is missing or not a string");
            if (!root.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.String)
                throw new UpdateManifestException(UpdateErrorCode.UpdEnvelope, "payload.channel is missing or not a string");
            return new PayloadPreview(schemaValue, keyId.GetString()!, channel.GetString()!);
        }
    }

    private static void ScanLimits(JsonElement element, int depth)
    {
        if (depth > MaxDepth) throw Envelope("payload nesting exceeds " + MaxDepth);
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var count = 0;
                foreach (var property in element.EnumerateObject())
                {
                    if (++count > MaxKeysPerObject) throw Envelope("object has more than " + MaxKeysPerObject + " keys");
                    if (!KeyPattern.IsMatch(property.Name)) throw Envelope($"invalid object key '{property.Name}'");
                    if (!seen.Add(property.Name)) throw Envelope($"duplicate object key '{property.Name}'");
                    ScanLimits(property.Value, depth + 1);
                }
                break;
            }
            case JsonValueKind.Array:
            {
                var count = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (++count > MaxArrayItems) throw Envelope("array has more than " + MaxArrayItems + " items");
                    ScanLimits(item, depth + 1);
                }
                break;
            }
            case JsonValueKind.String:
                if (element.GetString()!.Length > MaxStringBytes) throw Envelope("string is too long");
                break;
            case JsonValueKind.Number:
                if (element.GetRawText().Length > 20) throw Envelope("number is too long");
                break;
        }
    }

    private static void WriteElement(JsonElement element, StringBuilder builder, int depth)
    {
        if (depth > MaxDepth) throw Canonical("payload nesting exceeds " + MaxDepth);
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(element, builder, depth);
                break;
            case JsonValueKind.Array:
                WriteArray(element, builder, depth);
                break;
            case JsonValueKind.String:
                WriteString(builder, element.GetString()!);
                break;
            case JsonValueKind.Number:
                WriteInteger(element, builder);
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            case JsonValueKind.Null:
                throw Canonical("null is not allowed; omit the field instead");
            default:
                throw Canonical("unsupported JSON value");
        }
    }

    private static void WriteObject(JsonElement element, StringBuilder builder, int depth)
    {
        var properties = new List<(string Name, JsonElement Value)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!KeyPattern.IsMatch(property.Name)) throw Canonical($"invalid object key '{property.Name}'");
            if (!seen.Add(property.Name)) throw Envelope($"duplicate object key '{property.Name}'");
            properties.Add((property.Name, property.Value));
        }
        if (properties.Count > MaxKeysPerObject) throw Canonical("object has more than " + MaxKeysPerObject + " keys");
        properties.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
        builder.Append('{');
        for (var index = 0; index < properties.Count; index++)
        {
            if (index != 0) builder.Append(',');
            WriteString(builder, properties[index].Name);
            builder.Append(':');
            WriteElement(properties[index].Value, builder, depth + 1);
        }
        builder.Append('}');
    }

    private static void WriteArray(JsonElement element, StringBuilder builder, int depth)
    {
        builder.Append('[');
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (++index > MaxArrayItems) throw Canonical("array has more than " + MaxArrayItems + " items");
            if (index != 1) builder.Append(',');
            WriteElement(item, builder, depth + 1);
        }
        builder.Append(']');
    }

    private static void WriteInteger(JsonElement element, StringBuilder builder)
    {
        var raw = element.GetRawText();
        if (!IntegerPattern.IsMatch(raw) || raw == "-0") throw Canonical($"number '{raw}' is not a canonical integer");
        if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            throw Canonical($"number '{raw}' is outside int64");
        builder.Append(raw);
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormC);
        if (normalized.Length > MaxStringBytes) throw Canonical("string is too long");
        builder.Append('"');
        foreach (var character in normalized)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                default:
                    if (character < 0x20)
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(character);
                    break;
            }
        }
        builder.Append('"');
    }

    private static UpdateManifestException Envelope(string message) => new(UpdateErrorCode.UpdEnvelope, message);
    private static UpdateManifestException Canonical(string message) => new(UpdateErrorCode.UpdCanonical, message);
}

public readonly record struct PayloadPreview(int Schema, string KeyId, string Channel);
