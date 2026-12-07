using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Miga.UpdateManifest;

namespace Miga.UpdateManifest.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--generate-fixtures", var directory])
        {
            FixtureGenerator.Generate(directory);
            Console.WriteLine($"fixtures written to {Path.GetFullPath(directory)}");
            return 0;
        }
        var root = args is ["--testdata", var testData] ? testData : FindTestData();
        return TestRunner.Run(root);
    }

    private static string FindTestData()
    {
        var candidates = new List<string> { Path.Combine(Environment.CurrentDirectory, "tools", "update-manifest", "testdata") };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
            candidates.Add(Path.Combine(directory.FullName, "testdata"));
        foreach (var candidate in candidates)
            if (File.Exists(Path.Combine(candidate, "keyring.json")))
                return Path.GetFullPath(candidate);
        throw new InvalidOperationException("testdata was not found; pass --testdata <dir> or run --generate-fixtures <dir>");
    }
}

internal static class TestRunner
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] Hosts = ["45.90.16.221"];
    private static int failures;

    public static int Run(string root)
    {
        using var fixtures = FixtureSet.Load(root);
        var tests = new (string Name, Action Action)[]
        {
            ("valid windows 1.3.35 selects MSP", () => ValidWindowsMsp(fixtures)),
            ("valid windows 1.3.34 selects MSI", () => ValidWindowsMsi(fixtures)),
            ("valid windows artifact hash", () => ValidWindowsArtifact(fixtures)),
            ("valid android", () => ValidAndroid(fixtures)),
            ("valid android artifact", () => ValidAndroidArtifact(fixtures)),
            ("sequence equal is stale", () => SequenceEqualStale(fixtures)),
            ("sequence 41 is stale", () => SequenceOldStale(fixtures)),
            ("expired", () => Expired(fixtures)),
            ("not yet valid", () => NotYet(fixtures)),
            ("generated_at in future", () => GeneratedFuture(fixtures)),
            ("bad signature", () => BadSignature(fixtures)),
            ("tampered payload", () => Tampered(fixtures)),
            ("unknown key", () => UnknownKey(fixtures)),
            ("revoked key", () => RevokedKey(fixtures)),
            ("revoked manifest", () => RevokedManifest(fixtures)),
            ("stale revocation sequence", () => StaleRevocation(fixtures)),
            ("android-only on windows is no update", () => AndroidOnlyOnWindows(fixtures)),
            ("windows-only on android is no update", () => WindowsOnlyOnAndroid(fixtures)),
            ("manifest without platform blocks is no update", () => NoPlatformBlocks(fixtures)),
            ("installed below min_supported", () => BelowMinSupported(fixtures)),
            ("channel mismatch", () => ChannelMismatch(fixtures)),
            ("downgrade", () => Downgrade(fixtures)),
            ("product other", () => ProductOther(fixtures)),
            ("non-canonical rejected", () => NonCanonicalRejected(fixtures)),
            ("non-canonical allowed explicitly", () => NonCanonicalAllowed(fixtures)),
            ("duplicate payload key", () => DuplicatePayloadKey(fixtures)),
            ("duplicate signatures", () => DuplicateSignatures(fixtures)),
            ("P1363 signature rejected", () => P1363Rejected(fixtures)),
            ("schema mismatch", () => SchemaMismatch(fixtures)),
            ("malformed envelope", () => Malformed(fixtures)),
            ("oversize envelope", () => Oversize(fixtures)),
            ("artifact hash mismatch", () => ArtifactHash(fixtures)),
            ("artifact size mismatch", () => ArtifactSize(fixtures)),
            ("artifact missing", () => ArtifactMissing(fixtures)),
            ("android sdk below min", () => AndroidSdk(fixtures)),
            ("canonical golden bytes", () => CanonicalGolden(fixtures)),
            ("canonical sorts keys", () => CanonicalSortsKeys()),
            ("canonical rejects null", () => CanonicalRejectsNull()),
            ("canonical rejects float", () => CanonicalRejectsFloat()),
            ("canonical rejects duplicate keys", () => CanonicalRejectsDuplicate()),
            ("canonical escapes controls", () => CanonicalEscapesControls()),
            ("canonical normalizes NFC", () => CanonicalNfc()),
            ("keyring pin mismatch", () => KeyringPinMismatch(fixtures)),
            ("sequence store persists", () => SequenceStorePersists()),
            ("record enables replay detection", () => RecordReplay(fixtures)),
            ("testdata checksums", () => Checksums(fixtures.Root))
        };

        foreach (var (name, action) in tests)
        {
            try
            {
                action();
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception error)
            {
                failures++;
                Console.WriteLine($"[FAIL] {name}: {error.Message}");
            }
        }
        Console.WriteLine(failures == 0 ? $"all {tests.Length} tests passed" : $"{failures} of {tests.Length} tests failed");
        return failures == 0 ? 0 : 1;
    }

    private static void ValidWindowsMsp(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Windows("1.3.35"));
        ExpectOk(result);
        Equal("msp", result.Artifact!.Kind, "artifact kind");
        Equal("1.3.35", result.Artifact.BaseVersion, "msp base");
        Equal(42L, result.Payload!.Sequence, "sequence");
    }

    private static void ValidWindowsMsi(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Windows("1.3.34"));
        ExpectOk(result);
        Equal("msi", result.Artifact!.Kind, "artifact kind");
        Equal<string?>(null, result.Artifact.BaseVersion, "msi base");
    }

    private static void ValidWindowsArtifact(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Windows("1.3.34"),
            artifact: fixtures.PackagePath("windows-1.3.36.bin"));
        ExpectOk(result);
    }

    private static void ValidAndroid(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Android());
        ExpectOk(result);
        Equal("apk", result.Artifact!.Kind, "artifact kind");
        Equal(25L, result.Payload!.Android!.VersionCode, "versionCode");
    }

    private static void ValidAndroidArtifact(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Android(),
            artifact: fixtures.PackagePath("android-1.3.19-qa.bin"));
        ExpectOk(result);
    }

    private static void SequenceEqualStale(FixtureSet fixtures)
    {
        var store = SequenceStore.Load(TempState());
        store.Record("qa", 42, 0, "stage1-fixture-2026a", new string('a', 64), Now);
        ExpectFail(Verify(fixtures, "windows-valid.json", Windows(), store: store), UpdateErrorCode.UpdSequence);
    }

    private static void SequenceOldStale(FixtureSet fixtures)
    {
        var store = SequenceStore.Load(TempState());
        store.Record("qa", 42, 0, "stage1-fixture-2026a", new string('a', 64), Now);
        ExpectFail(Verify(fixtures, "windows-sequence-41.json", Windows(), store: store), UpdateErrorCode.UpdSequence);
    }

    private static void Expired(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-expired.json", Windows()), UpdateErrorCode.UpdExpired);

    private static void NotYet(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-not-yet.json", Windows()), UpdateErrorCode.UpdNotYet);

    private static void GeneratedFuture(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-generated-future.json", Windows()), UpdateErrorCode.UpdNotYet);

    private static void BadSignature(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-bad-signature.json", Windows()), UpdateErrorCode.UpdSigInvalid);

    private static void Tampered(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-tampered.json", Windows()), UpdateErrorCode.UpdSigInvalid);

    private static void UnknownKey(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-unknown-key.json", Windows()), UpdateErrorCode.UpdKeyUnknown);

    private static void RevokedKey(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-revoked-key.json", Windows()), UpdateErrorCode.UpdKeyRevoked);

    private static void RevokedManifest(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-revoked.json", Windows()), UpdateErrorCode.UpdRevoked);

    private static void StaleRevocation(FixtureSet fixtures)
    {
        var store = SequenceStore.Load(TempState());
        store.Record("qa", 41, 5, "stage1-fixture-2026a", new string('a', 64), Now);
        ExpectFail(Verify(fixtures, "windows-revocation-sequence.json", Windows(), store: store),
            UpdateErrorCode.UpdRevoked);
    }

    private static void AndroidOnlyOnWindows(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "android-only.json", Windows());
        Equal(VerificationOutcome.NoUpdate, result.Outcome, "outcome");
        Equal(UpdateErrorCode.UpdPlatform, result.Code, "code");
    }

    private static void WindowsOnlyOnAndroid(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-only.json", Android());
        Equal(VerificationOutcome.NoUpdate, result.Outcome, "outcome");
        Equal(UpdateErrorCode.UpdPlatform, result.Code, "code");
    }

    private static void NoPlatformBlocks(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "no-updates.json", Windows());
        Equal(VerificationOutcome.NoUpdate, result.Outcome, "outcome");
        Equal(UpdateErrorCode.UpdPlatform, result.Code, "code");
    }

    private static void BelowMinSupported(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-valid.json", Windows("1.3.20")), UpdateErrorCode.UpdApplicability);

    private static void ChannelMismatch(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-valid.json", Windows(channel: "stable")), UpdateErrorCode.UpdChannel);

    private static void Downgrade(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-downgrade.json", Windows("1.3.35")), UpdateErrorCode.UpdDowngrade);

    private static void ProductOther(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-product-other.json", Windows()), UpdateErrorCode.UpdSchema);

    private static void NonCanonicalRejected(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-noncanonical.json", Windows()), UpdateErrorCode.UpdCanonical);

    private static void NonCanonicalAllowed(FixtureSet fixtures) =>
        ExpectOk(Verify(fixtures, "windows-noncanonical.json", Windows(), canonical: false));

    private static void DuplicatePayloadKey(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-duplicate-key.json", Windows()), UpdateErrorCode.UpdEnvelope);

    private static void DuplicateSignatures(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "duplicate-signatures.json", Windows()), UpdateErrorCode.UpdEnvelope);

    private static void P1363Rejected(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-p1363.json", Windows()), UpdateErrorCode.UpdSigInvalid);

    private static void SchemaMismatch(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-schema2.json", Windows()), UpdateErrorCode.UpdEnvelope);

    private static void Malformed(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "malformed.json", Windows()), UpdateErrorCode.UpdEnvelope);

    private static void Oversize(FixtureSet fixtures)
    {
        var result = ManifestVerifier.Verify(new byte[EnvelopeCodec.MaxEnvelopeBytes + 1], fixtures.Trust,
            Windows(), Now);
        ExpectFail(result, UpdateErrorCode.UpdEnvelope);
    }

    private static void ArtifactHash(FixtureSet fixtures)
    {
        var corrupted = Path.Combine(Path.GetTempPath(), "miga-update-tests", Guid.NewGuid().ToString("N"), "artifact.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(corrupted)!);
        var bytes = fixtures.Package("windows-1.3.36.bin").ToArray();
        bytes[0] ^= 0x5a;
        File.WriteAllBytes(corrupted, bytes);
        var result = Verify(fixtures, "windows-valid.json", Windows("1.3.34"), artifact: corrupted);
        ExpectFail(result, UpdateErrorCode.UpdHash);
    }

    private static void ArtifactSize(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Windows("1.3.34"),
            artifact: fixtures.PackagePath("android-1.3.19-qa.bin"));
        ExpectFail(result, UpdateErrorCode.UpdSize);
    }

    private static void ArtifactMissing(FixtureSet fixtures)
    {
        var result = Verify(fixtures, "windows-valid.json", Windows("1.3.34"),
            artifact: Path.Combine(Path.GetTempPath(), "miga-update-tests", "missing.bin"));
        ExpectFail(result, UpdateErrorCode.UpdSize);
    }

    private static void AndroidSdk(FixtureSet fixtures) =>
        ExpectFail(Verify(fixtures, "windows-valid.json", Android(sdk: 28)), UpdateErrorCode.UpdApplicability);

    private static void CanonicalGolden(FixtureSet fixtures)
    {
        var envelope = EnvelopeCodec.Parse(fixtures.Manifest("windows-valid.json"));
        var canonical = CanonicalJson.Canonicalize(envelope.PayloadBytes);
        True(canonical.AsSpan().SequenceEqual(envelope.PayloadBytes), "fixture payload is not canonical");
    }

    private static void CanonicalSortsKeys()
    {
        var canonical = Canonical(Encoding.UTF8.GetBytes("{\"b\":2,\"a\":1}"));
        Equal("{\"a\":1,\"b\":2}", Encoding.UTF8.GetString(canonical), "sorted output");
    }

    private static void CanonicalRejectsNull() =>
        Throws(UpdateErrorCode.UpdCanonical, () => Canonical(Encoding.UTF8.GetBytes("{\"a\":null}")));

    private static void CanonicalRejectsFloat() =>
        Throws(UpdateErrorCode.UpdCanonical, () => Canonical(Encoding.UTF8.GetBytes("{\"a\":1.5}")));

    private static void CanonicalRejectsDuplicate() =>
        Throws(UpdateErrorCode.UpdEnvelope, () => Canonical(Encoding.UTF8.GetBytes("{\"a\":1,\"a\":2}")));

    private static void CanonicalEscapesControls()
    {
        var canonical = Canonical(Encoding.UTF8.GetBytes("{\"a\":\"\\u0001\"}"));
        Equal("{\"a\":\"\\u0001\"}", Encoding.UTF8.GetString(canonical), "control escaping");
    }

    private static void CanonicalNfc()
    {
        var decomposed = Encoding.UTF8.GetBytes("{\"a\":\"e\u0301\"}");
        var canonical = Canonical(decomposed);
        Equal("{\"a\":\"é\"}", Encoding.UTF8.GetString(canonical), "NFC output");
        True(!CanonicalJson.IsCanonical(decomposed), "decomposed input must not be canonical");
    }

    private static void KeyringPinMismatch(FixtureSet fixtures)
    {
        var json = File.ReadAllText(Path.Combine(fixtures.Root, "keyring.json"));
        var mutated = Regex.Replace(json, "(\"spki_sha256\"\\s*:\\s*\")([0-9a-f])",
            match => match.Groups[1].Value + (match.Groups[2].Value == "0" ? "1" : "0"));
        Throws(UpdateErrorCode.UpdKeyInvalid, () => TrustStore.LoadKeyring(Encoding.UTF8.GetBytes(mutated)).Dispose());
    }

    private static void SequenceStorePersists()
    {
        var path = TempState();
        var store = SequenceStore.Load(path);
        True(!store.IsSequenceStale("qa", 1), "empty store must not be stale");
        store.Record("qa", 42, 0, "key", new string('a', 64), Now);
        var reloaded = SequenceStore.Load(path);
        True(reloaded.IsSequenceStale("qa", 42), "equal sequence must be stale after reload");
        True(!reloaded.IsSequenceStale("qa", 43), "newer sequence must pass");
        Throws(UpdateErrorCode.UpdState, () => reloaded.Record("qa", 41, 0, "key", new string('b', 64), Now));
    }

    private static void RecordReplay(FixtureSet fixtures)
    {
        var path = TempState();
        var store = SequenceStore.Load(path);
        var first = Verify(fixtures, "windows-valid.json", Windows(), store: store, record: true);
        ExpectOk(first);
        var replay = Verify(fixtures, "windows-valid.json", Windows(), store: SequenceStore.Load(path));
        ExpectFail(replay, UpdateErrorCode.UpdSequence);
    }

    private static void Checksums(string root)
    {
        var lines = File.ReadAllLines(Path.Combine(root, "SHA256SUMS"));
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            var parts = line.Split("  ", 2);
            Equal(2, parts.Length, "checksum line format");
            var path = Path.Combine(root, parts[1].Replace('/', Path.DirectorySeparatorChar));
            True(File.Exists(path), $"missing checksummed file {parts[1]}");
            using var stream = File.OpenRead(path);
            Equal(parts[0], Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(), $"checksum {parts[1]}");
            listed.Add(Path.GetFullPath(path));
        }
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFileName(file), "SHA256SUMS", StringComparison.Ordinal)) continue;
            True(listed.Contains(Path.GetFullPath(file)), $"unlisted testdata file {file}");
        }
    }

    private static VerificationResult Verify(FixtureSet fixtures, string name, TargetContext context,
        SequenceStore? store = null, string? artifact = null, bool canonical = true, bool record = false) =>
        ManifestVerifier.Verify(fixtures.Manifest(name), fixtures.Trust, context, Now,
            requireCanonical: canonical, store: store, recordState: record, artifactPath: artifact,
            allowedHosts: Hosts);

    private static TargetContext Windows(string installed = "1.3.35", int osBuild = 19045, string channel = "qa") =>
        new("windows", channel, installed, null, osBuild, null, null);

    private static TargetContext Android(long code = 24, int sdk = 34, string channel = "qa") =>
        new("android", channel, "1.3.18-qa", code, null, sdk, "org.miga.android");

    private static string TempState() =>
        Path.Combine(Path.GetTempPath(), "miga-update-tests", Guid.NewGuid().ToString("N"), "state.json");

    private static byte[] Canonical(byte[] json) => CanonicalJson.Canonicalize(json);

    private static void ExpectOk(VerificationResult result)
    {
        Equal(VerificationOutcome.Ok, result.Outcome, $"outcome ({result.Code.ToWire()} {result.Detail})");
        Equal(UpdateErrorCode.None, result.Code, "code");
    }

    private static void ExpectFail(VerificationResult result, UpdateErrorCode code)
    {
        Equal(VerificationOutcome.Failed, result.Outcome, $"outcome ({result.Code.ToWire()} {result.Detail})");
        Equal(code, result.Code, $"code ({result.Detail})");
    }

    private static void Throws(UpdateErrorCode code, Action action)
    {
        try
        {
            action();
        }
        catch (UpdateManifestException error)
        {
            Equal(code, error.Code, $"exception code ({error.Message})");
            return;
        }
        throw new InvalidOperationException($"expected {code.ToWire()}, nothing was thrown");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{what}: expected '{expected}', got '{actual}'");
    }

    private static void True(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException(what);
    }
}

internal sealed class FixtureSet : IDisposable
{
    private FixtureSet(string root, TrustStore trust)
    {
        Root = root;
        Trust = trust;
    }

    public string Root { get; }
    public TrustStore Trust { get; }

    public static FixtureSet Load(string root)
    {
        root = Path.GetFullPath(root);
        var trust = TrustStore.LoadKeyring(File.ReadAllBytes(Path.Combine(root, "keyring.json")));
        return new FixtureSet(root, trust);
    }

    public byte[] Manifest(string name) => File.ReadAllBytes(Path.Combine(Root, "manifests", name));

    public byte[] Package(string name) => File.ReadAllBytes(PackagePath(name));

    public string PackagePath(string name) => Path.Combine(Root, "packages", name);

    public void Dispose() => Trust.Dispose();
}
