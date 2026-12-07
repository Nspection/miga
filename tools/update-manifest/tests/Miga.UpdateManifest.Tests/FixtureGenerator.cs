using System.Security.Cryptography;
using System.Text;
using Miga.UpdateManifest;

namespace Miga.UpdateManifest.Tests;

/// <summary>
/// Writes frozen test vectors. The private keys are generated in memory, used once and
/// never written: testdata contains only the public keyring and signatures.
/// </summary>
internal static class FixtureGenerator
{
    private const string KeyA = "stage1-fixture-2026a";
    private const string KeyB = "stage1-fixture-2026b";
    private const string WindowsUrl = "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msi";
    private const string MspUrl = "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msp";
    private const string AndroidUrl = "https://45.90.16.221/miga-1336/MIGA-1.3.19-qa.apk";
    private const string SignerSha = "d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04";

    public static void Generate(string root)
    {
        root = Path.GetFullPath(root);
        var manifests = Path.Combine(root, "manifests");
        var packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(manifests);
        Directory.CreateDirectory(packages);

        using var keyA = KeyMaterial.GeneratePrivate();
        using var keyB = KeyMaterial.GeneratePrivate();
        var validFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var validTo = new DateTimeOffset(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(root, "keyring.json"),
            KeyMaterial.WriteKeyring([(KeyA, keyA, validFrom, validTo), (KeyB, keyB, validFrom, validTo)]),
            new UTF8Encoding(false));

        var windowsPackage = Pattern(8192, 17);
        var androidPackage = Pattern(4096, 43);
        var mspPackage = Pattern(2048, 71);
        File.WriteAllBytes(Path.Combine(packages, "windows-1.3.36.bin"), windowsPackage);
        File.WriteAllBytes(Path.Combine(packages, "android-1.3.19-qa.bin"), androidPackage);
        File.WriteAllBytes(Path.Combine(packages, "windows-1.3.36.msp.bin"), mspPackage);

        var payload = BuildPayload(KeyA, 42, windowsPackage, androidPackage, mspPackage);
        var payloadBytes = PayloadCodec.Write(payload);
        var signatureA = ManifestSigner.Sign(payloadBytes, KeyA, keyA);
        WriteEnvelope(manifests, "windows-valid.json", payloadBytes, [signatureA]);
        WriteSigned(manifests, "windows-sequence-41.json", payload with { Sequence = 41 }, KeyA, keyA);
        WriteSigned(manifests, "windows-expired.json", payload with
        {
            GeneratedAt = At(2026, 11, 1, 10),
            NotBefore = At(2026, 11, 1, 0),
            NotAfter = At(2026, 12, 1, 0)
        }, KeyA, keyA);
        WriteSigned(manifests, "windows-not-yet.json", payload with
        {
            NotBefore = At(2027, 6, 1, 0),
            NotAfter = At(2027, 7, 1, 0)
        }, KeyA, keyA);
        WriteSigned(manifests, "windows-generated-future.json", payload with
        {
            GeneratedAt = At(2026, 12, 7, 14)
        }, KeyA, keyA);
        WriteSigned(manifests, "windows-downgrade.json", payload with
        {
            Windows = payload.Windows! with { ProductVersion = "1.3.35", Msp = null }
        }, KeyA, keyA);
        WriteSigned(manifests, "windows-revoked.json", payload with
        {
            Revoked = true,
            RevokedReleases = ["1.3.35"],
            RevocationSequence = 1
        }, KeyA, keyA);
        WriteSigned(manifests, "windows-revocation-sequence.json", payload with
        {
            RevocationSequence = 5
        }, KeyA, keyA);
        WriteSigned(manifests, "windows-revoked-key.json", BuildPayload(KeyB, 42,
            windowsPackage, androidPackage, mspPackage) with
        {
            RevokedKeys = [KeyB],
            RevocationSequence = 1
        }, KeyB, keyB);
        WriteSigned(manifests, "windows-only.json", payload with { Android = null }, KeyA, keyA);
        WriteSigned(manifests, "android-only.json", payload with { Windows = null }, KeyA, keyA);
        WriteSigned(manifests, "no-updates.json", payload with { Windows = null, Android = null }, KeyA, keyA);

        // Tampered payload: the old signature must not verify.
        var tampered = Replace(payloadBytes, "\"product_version\":\"1.3.36\"", "\"product_version\":\"1.3.37\"");
        WriteEnvelope(manifests, "windows-tampered.json", tampered, [signatureA]);
        // Unknown key: signature bytes belong to key A, but both payload and envelope claim an unknown id.
        var unknownKeyPayload = Replace(payloadBytes, $"\"key_id\":\"{KeyA}\"", "\"key_id\":\"stage1-fixture-404\"");
        var unknownSignature = ManifestSigner.Sign(unknownKeyPayload, "stage1-fixture-404", keyA);
        WriteEnvelope(manifests, "windows-unknown-key.json", unknownKeyPayload, [unknownSignature]);
        // Corrupted signature bytes.
        var corrupt = (byte[])signatureA.Signature.Clone();
        corrupt[corrupt.Length / 2] ^= 0x5a;
        WriteEnvelope(manifests, "windows-bad-signature.json", payloadBytes,
            [new ManifestSignature(KeyA, KeyMaterial.Algorithm, corrupt)]);
        // P1363 (r||s) must be rejected: only DER is accepted.
        var p1363 = keyA.SignData(payloadBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        WriteEnvelope(manifests, "windows-p1363.json", payloadBytes,
            [new ManifestSignature(KeyA, KeyMaterial.Algorithm, p1363)]);
        // Non-canonical but correctly signed payload.
        var spaced = Spaced(payloadBytes);
        var spacedSignature = ManifestSigner.Sign(spaced, KeyA, keyA);
        WriteEnvelope(manifests, "windows-noncanonical.json", spaced, [spacedSignature]);
        // Duplicate JSON key: parse error before signature validation.
        var duplicateKey = Replace(payloadBytes, "\"schema\":1", "\"schema\":1,\"schema\":1");
        var duplicateKeySignature = ManifestSigner.Sign(duplicateKey, KeyA, keyA);
        WriteEnvelope(manifests, "windows-duplicate-key.json", duplicateKey, [duplicateKeySignature]);
        // Envelope schema/payload schema mismatch.
        var schemaTwo = Replace(payloadBytes, "\"schema\":1", "\"schema\":2");
        var schemaTwoSignature = ManifestSigner.Sign(schemaTwo, KeyA, keyA);
        WriteEnvelope(manifests, "windows-schema2.json", schemaTwo, [schemaTwoSignature]);
        // Closed-schema refusal: product differs from "miga".
        var otherProduct = Replace(payloadBytes, "\"product\":\"miga\"", "\"product\":\"miga-server\"");
        var otherProductSignature = ManifestSigner.Sign(otherProduct, KeyA, keyA);
        WriteEnvelope(manifests, "windows-product-other.json", otherProduct, [otherProductSignature]);
        // Duplicate signature entries are an envelope parse error.
        File.WriteAllBytes(Path.Combine(manifests, "duplicate-signatures.json"),
            EnvelopeCodec.Create(payloadBytes, [signatureA, signatureA]));
        // Malformed envelope; the oversize case is built in-memory by the test.
        File.WriteAllBytes(Path.Combine(manifests, "malformed.json"), Encoding.UTF8.GetBytes("{not-json"));

        WriteChecksums(root);
    }

    private static UpdatePayload BuildPayload(string keyId, long sequence, byte[] windowsPackage,
        byte[] androidPackage, byte[] mspPackage) => new(
        Schema: PayloadCodec.Schema,
        Purpose: PayloadCodec.Purpose,
        Product: PayloadCodec.Product,
        Channel: "qa",
        KeyId: keyId,
        Sequence: sequence,
        GeneratedAt: At(2026, 12, 7, 10),
        NotBefore: At(2026, 12, 7, 0),
        NotAfter: At(2027, 1, 6, 0),
        Revoked: false,
        RevokedReleases: [],
        RevokedKeys: [],
        RevocationSequence: 0,
        Windows: new WindowsRelease(
            ProductVersion: "1.3.36",
            Url: WindowsUrl,
            Size: windowsPackage.Length,
            Sha256: Sha(windowsPackage),
            AppSha256: Sha("app"u8.ToArray()),
            ServiceSha256: Sha("service"u8.ToArray()),
            WindivertSha256: Sha("windivert"u8.ToArray()),
            MinOsBuild: 19041,
            MinSupported: "1.3.30",
            NotesRu: "Stage 1 fixture",
            Msp: new MspPatch(MspUrl, mspPackage.Length, Sha(mspPackage), "1.3.35")),
        Android: new AndroidRelease(
            VersionCode: 25,
            VersionName: "1.3.19-qa",
            Url: AndroidUrl,
            Size: androidPackage.Length,
            Sha256: Sha(androidPackage),
            MinSdk: 29,
            MinSupportedCode: 23,
            SignerSha256: SignerSha,
            NotesRu: "Stage 1 fixture"));

    private static void WriteEnvelope(string directory, string name, byte[] payload,
        IReadOnlyList<ManifestSignature> signatures) =>
        File.WriteAllBytes(Path.Combine(directory, name), EnvelopeCodec.Create(payload, signatures));

    private static void WriteSigned(string directory, string name, UpdatePayload payload,
        string keyId, ECDsa key)
    {
        var bytes = PayloadCodec.Write(payload);
        WriteEnvelope(directory, name, bytes, [ManifestSigner.Sign(bytes, keyId, key)]);
    }

    private static void WriteChecksums(string root)
    {
        var lines = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Select(path => Path.GetFullPath(path))
                     .Where(path => !string.Equals(path, Path.Combine(root, "SHA256SUMS"), StringComparison.Ordinal))
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            using var stream = File.OpenRead(file);
            lines.Add($"{Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()}  {relative}");
        }
        File.WriteAllText(Path.Combine(root, "SHA256SUMS"), string.Join('\n', lines) + "\n", new UTF8Encoding(false));
    }

    private static byte[] Replace(byte[] source, string from, string to)
    {
        var text = Encoding.UTF8.GetString(source);
        if (!text.Contains(from, StringComparison.Ordinal))
            throw new InvalidOperationException($"fixture mutation source not found: {from}");
        return Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal));
    }

    private static byte[] Spaced(byte[] canonical)
    {
        var text = Encoding.UTF8.GetString(canonical);
        return Encoding.UTF8.GetBytes(text.Replace(":\"", ": \"", StringComparison.Ordinal)
            .Replace("\",\"", "\", \"", StringComparison.Ordinal));
    }

    private static byte[] Pattern(int length, byte seed)
    {
        var bytes = new byte[length];
        for (var index = 0; index < bytes.Length; index++)
            bytes[index] = (byte)((index * 31 + seed) % 251);
        return bytes;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static DateTimeOffset At(int year, int month, int day, int hour) =>
        new(year, month, day, hour, 0, 0, TimeSpan.Zero);
}
