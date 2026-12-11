using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Miga.UpdateManifest;

namespace Miga.UpdateManifest.Cli;

internal static class Program
{
    private const string DefaultHost = "45.90.16.221";

    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }
        try
        {
            return args[0] switch
            {
                "keygen" => Keygen(args[1..]),
                "hash" => Hash(args[1..]),
                "canonicalize" => Canonicalize(args[1..]),
                "sign" => Sign(args[1..]),
                "sign-generic" => SignGeneric(args[1..]),
                "verify" => Verify(args[1..]),
                "inspect" => Inspect(args[1..]),
                _ => throw new UsageException($"unknown command '{args[0]}'")
            };
        }
        catch (UsageException error)
        {
            Console.Error.WriteLine("usage error: " + error.Message);
            PrintUsage();
            return 2;
        }
        catch (UpdateManifestException error)
        {
            WriteError(error.Code, error.Message);
            return 1;
        }
        catch (IOException error)
        {
            WriteError(UpdateErrorCode.IoError, error.Message);
            return 1;
        }
        catch (UnauthorizedAccessException error)
        {
            WriteError(UpdateErrorCode.IoError, error.Message);
            return 1;
        }
    }

    private static int Keygen(string[] args)
    {
        var options = Options.Parse(args,
            valueOptions: ["out", "key-id", "keyring-out", "public-out", "valid-days"],
            flagOptions: ["force"]);
        var output = options.Required("out");
        if (File.Exists(output) && !options.Flag("force"))
            throw new UsageException($"'{output}' already exists; refusing to overwrite a private key");
        var keyId = options.Required("key-id");
        if (!KeyMaterial.IsValidKeyId(keyId)) throw new UsageException("--key-id is malformed");
        using var key = KeyMaterial.GeneratePrivate();
        var validDays = options.OptionalInt("valid-days") ?? 1826;
        if (validDays < 1 || validDays > 3650) throw new UsageException("--valid-days is out of range");
        var now = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, KeyMaterial.WritePrivateKeyFile(keyId, key), new UTF8Encoding(false));
        var spki = KeyMaterial.ExportPublicSpki(key);
        if (options.Value("public-out") is { } publicOutput)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(publicOutput))!);
            File.WriteAllBytes(publicOutput, spki);
        }
        if (options.Value("keyring-out") is { } keyringOutput)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyringOutput))!);
            File.WriteAllText(keyringOutput,
                KeyMaterial.WriteKeyring([(keyId, key, now, now.AddDays(validDays))]),
                new UTF8Encoding(false));
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            key_id = keyId,
            alg = KeyMaterial.Algorithm,
            spki_sha256 = KeyMaterial.SpkiSha256(spki),
            private_key = Path.GetFullPath(output),
            keyring = options.Value("keyring-out"),
            public_key = options.Value("public-out")
        }, JsonOptions));
        return 0;
    }

    private static int Hash(string[] args)
    {
        var options = Options.Parse(args, valueOptions: ["file"], flagOptions: ["json"]);
        var path = options.Required("file");
        var info = new FileInfo(path);
        if (!info.Exists) throw new UpdateManifestException(UpdateErrorCode.IoError, $"file '{path}' does not exist");
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (options.Flag("json"))
            Console.WriteLine(JsonSerializer.Serialize(new { path = info.FullName, size = info.Length, sha256 = hash }, JsonOptions));
        else
            Console.WriteLine($"{hash} {info.Length}");
        return 0;
    }

    private static int Canonicalize(string[] args)
    {
        var options = Options.Parse(args, valueOptions: ["in", "out"], flagOptions: ["check"]);
        var input = File.ReadAllBytes(options.Required("in"));
        var canonical = CanonicalJson.Canonicalize(input);
        if (options.Flag("check"))
        {
            var equal = canonical.AsSpan().SequenceEqual(input);
            Console.WriteLine(equal ? "canonical" : "not-canonical");
            return equal ? 0 : 1;
        }
        var output = options.Required("out");
        File.WriteAllBytes(output, canonical);
        Console.WriteLine($"{Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant()} {canonical.Length}");
        return 0;
    }

    private static int Sign(string[] args)
    {
        var options = Options.Parse(args, valueOptions: ["key", "in", "out", "schema"], flagOptions: []);
        var schema = options.Value("schema") is { } schemaText
            ? (schemaText switch
            {
                "1" => 1,
                "2" => 2,
                _ => throw new UsageException("--schema must be 1 or 2")
            })
            : ManifestSchema.Detect(File.ReadAllBytes(options.Required("in")))
              is var detected && detected is 1 or 2
                ? detected
                : throw new UsageException("payload schema is not supported");
        var (keyId, key) = KeyMaterial.ReadPrivateKeyFile(File.ReadAllBytes(options.Required("key")));
        using (key)
        {
            byte[] payload;
            string payloadSchema;
            if (schema == 2)
            {
                var parsed = PayloadV2Codec.Parse(CanonicalJson.Canonicalize(File.ReadAllBytes(options.Required("in"))));
                if (!string.Equals(parsed.KeyId, keyId, StringComparison.Ordinal))
                    throw new UpdateManifestException(UpdateErrorCode.UpdKeyInvalid,
                        $"payload.key_id '{parsed.KeyId}' differs from key '{keyId}'");
                payload = PayloadV2Codec.Write(parsed);
                payloadSchema = "2";
            }
            else
            {
                var parsed = PayloadCodec.Parse(CanonicalJson.Canonicalize(File.ReadAllBytes(options.Required("in"))));
                if (!string.Equals(parsed.KeyId, keyId, StringComparison.Ordinal))
                    throw new UpdateManifestException(UpdateErrorCode.UpdKeyInvalid,
                        $"payload.key_id '{parsed.KeyId}' differs from key '{keyId}'");
                payload = PayloadCodec.Write(parsed);
                payloadSchema = "1";
            }
            var signature = ManifestSigner.Sign(payload, keyId, key);
            var envelope = EnvelopeCodec.Create(payload, [signature]);
            var output = options.Required("out");
            File.WriteAllBytes(output, envelope);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                manifest = Path.GetFullPath(output),
                manifest_sha256 = Convert.ToHexString(SHA256.HashData(envelope)).ToLowerInvariant(),
                payload_sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(),
                payload_schema = payloadSchema,
                key_id = keyId,
                alg = KeyMaterial.Algorithm,
                signature = Base64.Encode(signature.Signature)
            }, JsonOptions));
            return 0;
        }
    }

    /// <summary>
    /// Signs any canonical JSON payload (used for the signed `miga-site-bundle-v1` release
    /// artifact). The payload must carry `schema` and `key_id`; the signature uses the same
    /// envelope and ECDSA key as the update manifest.
    /// </summary>
    private static int SignGeneric(string[] args)
    {
        var options = Options.Parse(args, valueOptions: ["key", "in", "out"], flagOptions: []);
        var (keyId, key) = KeyMaterial.ReadPrivateKeyFile(File.ReadAllBytes(options.Required("key")));
        using (key)
        {
            var canonical = CanonicalJson.Canonicalize(File.ReadAllBytes(options.Required("in")));
            using var document = JsonDocument.Parse(canonical.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("key_id", out var keyIdElement) ||
                keyIdElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("schema", out _) ||
                !root.TryGetProperty("purpose", out _))
                throw new UsageException("a generic signed payload must be an object with schema, purpose and key_id");
            var payloadKeyId = keyIdElement.GetString()!;
            if (!string.Equals(payloadKeyId, keyId, StringComparison.Ordinal))
                throw new UpdateManifestException(UpdateErrorCode.UpdKeyInvalid,
                    $"payload.key_id '{payloadKeyId}' differs from key '{keyId}'");
            var signature = ManifestSigner.Sign(canonical, keyId, key);
            var envelope = EnvelopeCodec.Create(canonical, [signature]);
            var output = options.Required("out");
            File.WriteAllBytes(output, envelope);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                manifest = Path.GetFullPath(output),
                payload_sha256 = Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant(),
                envelope_sha256 = Convert.ToHexString(SHA256.HashData(envelope)).ToLowerInvariant(),
                key_id = keyId,
                alg = KeyMaterial.Algorithm,
                signature = Base64.Encode(signature.Signature)
            }, JsonOptions));
            return 0;
        }
    }

    private static int Verify(string[] args)
    {
        var options = Options.Parse(args,
            valueOptions: ["manifest", "keyring", "context", "now", "store", "artifact", "allowed-host", "origin", "schema"],
            flagOptions: ["record", "allow-noncanonical", "json", "allow-local-port"]);
        using var trust = TrustStore.LoadKeyring(File.ReadAllBytes(options.Required("keyring")));
        var context = TargetContextJson.Read(File.ReadAllBytes(options.Required("context")));
        var now = options.Value("now") is { } text ? Timestamp.Parse(text) : DateTimeOffset.UtcNow;
        var store = options.Value("store") is { } storePath ? SequenceStore.Load(storePath) : null;
        var manifest = File.ReadAllBytes(options.Required("manifest"));
        var schema = options.Value("schema") is { } schemaText
            ? schemaText
            : ManifestSchema.Detect(manifest).ToString();
        var allowLocalPort = options.Flag("allow-local-port");
        if (schema == "2")
        {
            var origin = options.Required("origin");
            var result = ManifestV2Verifier.Verify(manifest, trust, context, now, origin,
                requireCanonical: !options.Flag("allow-noncanonical"),
                store: store,
                recordState: options.Flag("record"),
                artifactPath: options.Value("artifact"),
                allowNonStandardPort: allowLocalPort);
            WriteV2Result(result, options.Flag("json"));
            return result.Outcome == VerificationOutcome.Failed ? 1 : 0;
        }
        var allowedHosts = options.Values("allowed-host");
        if (allowedHosts.Count == 0) allowedHosts.Add(DefaultHost);
        var legacy = ManifestVerifier.Verify(manifest, trust, context, now,
            requireCanonical: !options.Flag("allow-noncanonical"),
            store: store,
            recordState: options.Flag("record"),
            artifactPath: options.Value("artifact"),
            allowedHosts: allowedHosts);
        WriteResult(legacy, options.Flag("json"));
        return legacy.Outcome == VerificationOutcome.Failed ? 1 : 0;
    }

    private static int Inspect(string[] args)
    {
        var options = Options.Parse(args, valueOptions: ["manifest"], flagOptions: []);
        var envelope = EnvelopeCodec.Parse(File.ReadAllBytes(options.Required("manifest")));
        var preview = CanonicalJson.ReadPreview(envelope.PayloadBytes);
        object payload;
        if (preview.Schema == 2)
        {
            payload = PayloadV2Codec.Parse(CanonicalJson.Canonicalize(envelope.PayloadBytes));
        }
        else
        {
            payload = PayloadCodec.Parse(CanonicalJson.Canonicalize(envelope.PayloadBytes));
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            envelope_schema = envelope.Schema,
            payload_schema = preview.Schema,
            payload_key_id = preview.KeyId,
            channel = preview.Channel,
            signatures = envelope.Signatures.Select(signature => new
            {
                key_id = signature.KeyId,
                alg = signature.Alg,
                sig_sha256 = Convert.ToHexString(SHA256.HashData(signature.Signature)).ToLowerInvariant()
            }),
            payload
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static void WriteV2Result(ManifestV2Verifier.V2Result result, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = result.Outcome switch
                {
                    VerificationOutcome.Ok => "ok",
                    VerificationOutcome.NoUpdate => "no_update",
                    _ => "failed"
                },
                payload_schema = 2,
                code = result.Code.ToWire(),
                detail = result.Detail,
                channel = result.Payload?.Channel,
                sequence = result.Payload?.Sequence,
                key_id = result.Payload?.KeyId,
                manifest_sha256 = result.ManifestSha256,
                artifact = result.Artifact is null ? null : new
                {
                    platform = result.Artifact.Platform,
                    kind = result.Artifact.Kind,
                    url = result.Artifact.Url,
                    size = result.Artifact.Size,
                    sha256 = result.Artifact.Sha256,
                    base_version = result.Artifact.BaseVersion
                }
            }, JsonOptions));
            return;
        }
        if (result.Outcome == VerificationOutcome.Ok)
            Console.WriteLine($"OK {result.Artifact!.Platform}/{result.Artifact.Kind} channel={result.Payload!.Channel} " +
                              $"sequence={result.Payload.Sequence} key={result.Payload.KeyId} sha256={result.ManifestSha256}");
        else if (result.Outcome == VerificationOutcome.NoUpdate)
            Console.WriteLine($"NO_UPDATE {result.Code.ToWire()} {result.Detail}");
        else
            Console.WriteLine($"FAIL {result.Code.ToWire()} {result.Detail}");
    }

    private static void WriteResult(VerificationResult result, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = result.Outcome switch
                {
                    VerificationOutcome.Ok => "ok",
                    VerificationOutcome.NoUpdate => "no_update",
                    _ => "failed"
                },
                code = result.Code.ToWire(),
                detail = result.Detail,
                channel = result.Payload?.Channel,
                sequence = result.Payload?.Sequence,
                key_id = result.Payload?.KeyId,
                manifest_sha256 = result.ManifestSha256,
                artifact = result.Artifact is null ? null : new
                {
                    platform = result.Artifact.Platform,
                    kind = result.Artifact.Kind,
                    url = result.Artifact.Url,
                    size = result.Artifact.Size,
                    sha256 = result.Artifact.Sha256,
                    base_version = result.Artifact.BaseVersion
                }
            }, JsonOptions));
            return;
        }
        if (result.Outcome == VerificationOutcome.Ok)
            Console.WriteLine($"OK {result.Artifact!.Platform}/{result.Artifact.Kind} channel={result.Payload!.Channel} " +
                              $"sequence={result.Payload.Sequence} key={result.Payload.KeyId} sha256={result.ManifestSha256}");
        else if (result.Outcome == VerificationOutcome.NoUpdate)
            Console.WriteLine($"NO_UPDATE {result.Code.ToWire()} {result.Detail}");
        else
            Console.WriteLine($"FAIL {result.Code.ToWire()} {result.Detail}");
    }

    private static void WriteError(UpdateErrorCode code, string detail)
    {
        Console.Error.WriteLine($"{code.ToWire()} {detail}");
    }

    private static void PrintUsage() => Console.Error.WriteLine(
        """
        miga-update <command> [options]

          keygen       --out <key.json> --key-id <id> [--keyring-out <json>] [--public-out <spki.der>]
                       [--valid-days 1826] [--force]
          hash         --file <path> [--json]
          canonicalize --in <payload.json> --out <canonical.json> | --check
          sign         --key <key.json> --in <payload.json> --out <manifest.json> [--schema 1|2]`r`n          sign-generic --key <key.json> --in <payload.json> --out <envelope.json>
          verify       --manifest <manifest.json> --keyring <json> --context <json>
                       [--now <yyyy-MM-ddTHH:mm:ssZ>] [--store <state.json>] [--record]
                       [--artifact <file>] [--allowed-host <host>]... [--allow-noncanonical] [--json]
                       [--schema 1|2] [--origin https://host] [--allow-local-port]
          inspect      --manifest <manifest.json>
        """);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
}

internal sealed class UsageException(string message) : Exception(message);

internal sealed class Options
{
    private readonly Dictionary<string, List<string>> values = new(StringComparer.Ordinal);
    private readonly HashSet<string> flags = new(StringComparer.Ordinal);

    public static Options Parse(string[] args, string[] valueOptions, string[] flagOptions)
    {
        var options = new Options();
        var valueNames = new HashSet<string>(valueOptions, StringComparer.Ordinal);
        var flagNames = new HashSet<string>(flagOptions, StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
                throw new UsageException($"unexpected argument '{argument}'");
            var name = argument[2..];
            if (flagNames.Contains(name))
            {
                if (!options.flags.Add(name)) throw new UsageException($"duplicate flag '--{name}'");
                continue;
            }
            if (!valueNames.Contains(name)) throw new UsageException($"unknown option '--{name}'");
            if (index + 1 >= args.Length) throw new UsageException($"missing value for '--{name}'");
            if (!options.values.TryGetValue(name, out var list)) options.values[name] = list = [];
            list.Add(args[++index]);
        }
        return options;
    }

    public bool Flag(string name) => flags.Contains(name);

    public string Required(string name) =>
        values.TryGetValue(name, out var list) && list.Count > 0
            ? list[^1]
            : throw new UsageException($"missing required option '--{name}'");

    public string? Value(string name) =>
        values.TryGetValue(name, out var list) && list.Count > 0 ? list[^1] : null;

    public List<string> Values(string name) =>
        values.TryGetValue(name, out var list) ? list : [];

    public int? OptionalInt(string name)
    {
        if (Value(name) is not { } text) return null;
        return int.TryParse(text, out var value) ? value : throw new UsageException($"option '--{name}' must be an integer");
    }
}

internal static class TargetContextJson
{
    public static TargetContext Read(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new UsageException("context must be a JSON object");
        foreach (var property in root.EnumerateObject())
            if (property.Name is not ("platform" or "channel" or "installed_version" or "installed_version_code"
                or "os_build" or "sdk" or "application_id"))
                throw new UsageException($"unknown context field '{property.Name}'");
        return new TargetContext(
            Platform: RequiredString(root, "platform"),
            Channel: RequiredString(root, "channel"),
            InstalledVersion: RequiredString(root, "installed_version"),
            InstalledVersionCode: OptionalLong(root, "installed_version_code"),
            OsBuild: OptionalInt(root, "os_build"),
            Sdk: OptionalInt(root, "sdk"),
            ApplicationId: OptionalString(root, "application_id"));
    }

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new UsageException($"context.{name} is missing or not a string");

    private static string? OptionalString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new UsageException($"context.{name} must be a string");
    }

    private static int? OptionalInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new UsageException($"context.{name} must be an integer");
    }

    private static long? OptionalLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : throw new UsageException($"context.{name} must be an int64");
    }
}
