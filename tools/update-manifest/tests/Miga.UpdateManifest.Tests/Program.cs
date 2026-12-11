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
        if (args is ["--generate-v2-fixtures", var v2Directory])
        {
            FixtureGenerator.GenerateV2(v2Directory);
            Console.WriteLine($"schema-2 fixtures written to {Path.GetFullPath(v2Directory)}");
            return 0;
        }
        if (args is ["--materialize-packages", var testData])
        {
            FixtureGenerator.EnsurePackages(testData);
            Console.WriteLine($"packages materialized in {Path.GetFullPath(testData)}");
            return 0;
        }
        var root = args is ["--testdata", var testDataPath] ? testDataPath : FindTestData();
        return TestRunner.Run(root, FindV2TestData(root));
    }

    private static string FindV2TestData(string root)
    {
        var sibling = Path.Combine(Path.GetDirectoryName(root) ?? root, "testdata-v2");
        if (File.Exists(Path.Combine(sibling, "keyring.json"))) return Path.GetFullPath(sibling);
        throw new InvalidOperationException("schema-2 testdata (testdata-v2) was not found");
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

    public static int Run(string root, string v2Root)
    {
        using var fixtures = FixtureSet.Load(root);
        using var v2Fixtures = FixtureSet.Load(v2Root, materializePackages: false);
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
            ("testdata checksums", () => Checksums(fixtures.Root)),
            ("v2 testdata checksums", () => Checksums(v2Fixtures.Root)),
            // ---- MIGA-1 schema 2 ----
            ("v2 valid windows msi", () => V2ValidWindowsMsi(v2Fixtures)),
            ("v2 valid windows msp", () => V2ValidWindowsMsp(v2Fixtures)),
            ("v2 valid android", () => V2ValidAndroid(v2Fixtures)),
            ("v2 artifact bytes accepted", () => V2ArtifactAccepted(fixtures, v2Fixtures)),
            ("v2 artifact hash rejected", () => V2ArtifactHash(fixtures, v2Fixtures)),
            ("v2 sequence equal is stale", () => V2SequenceStale(v2Fixtures)),
            ("v2 sequence 99 is stale", () => V2SequenceOldStale(v2Fixtures)),
            ("v2 sequence 101 passes saved 100", () => V2SequenceNewer(v2Fixtures)),
            ("v2 downgrade", () => V2Downgrade(v2Fixtures)),
            ("v2 expired", () => V2Expired(v2Fixtures)),
            ("v2 tampered payload", () => V2Tampered(v2Fixtures)),
            ("v2 bad signature", () => V2BadSignature(v2Fixtures)),
            ("v2 unknown key", () => V2UnknownKey(v2Fixtures)),
            ("v2 revoked manifest", () => V2Revoked(v2Fixtures)),
            ("v2 revoked key", () => V2RevokedKey(v2Fixtures)),
            ("v2 android-only on windows is no update", () => V2AndroidOnly(v2Fixtures)),
            ("v2 no platform blocks is no update", () => V2NoPlatform(v2Fixtures)),
            ("v2 channel mismatch", () => V2ChannelMismatch(v2Fixtures)),
            ("v2 path traversal rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-traversal.json")),
            ("v2 path percent-encoding rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-encoded.json")),
            ("v2 path absolute url rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-absolute-url.json")),
            ("v2 path backslash rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-backslash.json")),
            ("v2 path query rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-query.json")),
            ("v2 path double slash rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-double-slash.json")),
            ("v2 path wrong extension rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-wrong-extension.json")),
            ("v2 path outside prefix rejected", () => V2PathAttack(v2Fixtures, "windows-v2-path-outside-prefix.json")),
            ("v2 artifact resolves on manifest origin", () => V2ArtifactOrigin(v2Fixtures)),
            ("v2 non-https origin rejected", () => V2BadOrigin(v2Fixtures, "http://miga-updates.example")),
            ("v2 origin with path rejected", () => V2BadOrigin(v2Fixtures, "https://miga-updates.example/update")),
            ("v2 origin with userinfo rejected", () => V2BadOrigin(v2Fixtures, "https://user@miga-updates.example")),
            ("v2 loopback origin rejected", () => V2BadOrigin(v2Fixtures, "https://127.0.0.1")),
            ("v2 private origin rejected", () => V2BadOrigin(v2Fixtures, "https://192.168.1.10")),
            ("v2 schema 1 manifest rejected by v2 verifier", () => V2RejectsSchema1(fixtures, v2Fixtures)),
            ("v2 record enables replay detection", () => V2RecordReplay(v2Fixtures)),
            ("v2 test vectors file present for KOTLIN/PYTHON parity", () => V2ParityVectorPresent(v2Fixtures))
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

    private const string V2Origin = "https://miga-updates.example";

    private static ManifestV2Verifier.V2Result V2Verify(FixtureSet fixtures, string name, TargetContext context,
        SequenceStore? store = null, string? artifact = null, bool canonical = true, bool record = false,
        string origin = V2Origin, bool allowLocalPort = false) =>
        ManifestV2Verifier.Verify(fixtures.Manifest(name), fixtures.Trust, context, Now, origin,
            requireCanonical: canonical, store: store, recordState: record, artifactPath: artifact,
            allowNonStandardPort: allowLocalPort);

    private static TargetContext V2Windows(string installed = "1.3.38", int osBuild = 19045, string channel = "qa") =>
        new("windows", channel, installed, null, osBuild, null, null);

    private static TargetContext V2Android(long code = 28, int sdk = 34, string channel = "qa") =>
        new("android", channel, "1.3.39-qa", code, null, sdk, "org.miga.android");

    private static void V2ValidWindowsMsi(FixtureSet fixtures)
    {
        var result = V2Verify(fixtures, "windows-v2-valid.json", V2Windows("1.3.38"));
        V2Ok(result);
        Equal("msi", result.Artifact!.Kind, "artifact kind");
        Equal("https://miga-updates.example/update/releases/1.3.40/MIGA-1.3.40-x64.msi",
            result.Artifact.Url, "resolved artifact URL");
        Equal(100L, result.Payload!.Sequence, "sequence");
    }

    private static void V2ValidWindowsMsp(FixtureSet fixtures)
    {
        var result = V2Verify(fixtures, "windows-v2-valid.json", V2Windows("1.3.39"));
        V2Ok(result);
        Equal("msp", result.Artifact!.Kind, "artifact kind");
        Equal("1.3.39", result.Artifact.BaseVersion, "msp base");
    }

    private static void V2ValidAndroid(FixtureSet fixtures)
    {
        var result = V2Verify(fixtures, "windows-v2-valid.json", V2Android());
        V2Ok(result);
        Equal("apk", result.Artifact!.Kind, "artifact kind");
        Equal("https://miga-updates.example/update/releases/1.3.40/MIGA-1.3.40.apk",
            result.Artifact.Url, "resolved artifact URL");
        Equal(29L, result.Payload!.Android!.VersionCode, "versionCode");
    }

    private static void V2ArtifactAccepted(FixtureSet v1Fixtures, FixtureSet v2Fixtures)
    {
        var result = V2Verify(v2Fixtures, "windows-v2-valid.json", V2Windows("1.3.38"),
            artifact: v1Fixtures.PackagePath("windows-1.3.36.bin"));
        V2Ok(result);
    }

    private static void V2ArtifactHash(FixtureSet v1Fixtures, FixtureSet v2Fixtures)
    {
        var corrupted = Path.Combine(Path.GetTempPath(), "miga-update-tests", Guid.NewGuid().ToString("N"),
            "artifact.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(corrupted)!);
        var bytes = v1Fixtures.Package("windows-1.3.36.bin").ToArray();
        bytes[0] ^= 0x5a;
        File.WriteAllBytes(corrupted, bytes);
        var result = V2Verify(v2Fixtures, "windows-v2-valid.json", V2Windows("1.3.38"), artifact: corrupted);
        ExpectFailV2(result, UpdateErrorCode.UpdHash);
    }

    private static void V2SequenceStale(FixtureSet fixtures)
    {
        var store = SequenceStore.Load(TempState());
        store.Record("qa", 100, 0, "stage1-v2-fixture-2026a", new string('a', 64), Now);
        ExpectFailV2(V2Verify(fixtures, "windows-v2-valid.json", V2Windows(), store: store),
            UpdateErrorCode.UpdSequence);
    }

    private static void V2SequenceOldStale(FixtureSet fixtures)
    {
        var store = SequenceStore.Load(TempState());
        store.Record("qa", 100, 0, "stage1-v2-fixture-2026a", new string('a', 64), Now);
        ExpectFailV2(V2Verify(fixtures, "windows-v2-sequence-99.json", V2Windows(), store: store),
            UpdateErrorCode.UpdSequence);
    }

    private static void V2SequenceNewer(FixtureSet fixtures)
    {
        var store = SequenceStore.Load(TempState());
        store.Record("qa", 100, 0, "stage1-v2-fixture-2026a", new string('a', 64), Now);
        V2Ok(V2Verify(fixtures, "windows-v2-sequence-101.json", V2Windows(), store: store));
    }

    private static void V2Downgrade(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-downgrade.json", V2Windows("1.3.39")),
            UpdateErrorCode.UpdDowngrade);

    private static void V2Expired(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-expired.json", V2Windows()), UpdateErrorCode.UpdExpired);

    private static void V2Tampered(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-tampered.json", V2Windows()), UpdateErrorCode.UpdSigInvalid);

    private static void V2BadSignature(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-bad-signature.json", V2Windows()),
            UpdateErrorCode.UpdSigInvalid);

    private static void V2UnknownKey(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-unknown-key.json", V2Windows()), UpdateErrorCode.UpdKeyUnknown);

    private static void V2Revoked(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-revoked.json", V2Windows()), UpdateErrorCode.UpdRevoked);

    private static void V2RevokedKey(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-revoked-key.json", V2Windows()), UpdateErrorCode.UpdKeyRevoked);

    private static void V2AndroidOnly(FixtureSet fixtures)
    {
        var result = V2Verify(fixtures, "windows-v2-android-only.json", V2Windows());
        Equal(VerificationOutcome.NoUpdate, result.Outcome, "outcome");
        Equal(UpdateErrorCode.UpdPlatform, result.Code, "code");
    }

    private static void V2NoPlatform(FixtureSet fixtures)
    {
        var result = V2Verify(fixtures, "windows-v2-no-updates.json", V2Windows());
        Equal(VerificationOutcome.NoUpdate, result.Outcome, "outcome");
        Equal(UpdateErrorCode.UpdPlatform, result.Code, "code");
    }

    private static void V2ChannelMismatch(FixtureSet fixtures) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-valid.json", V2Windows(channel: "stable")),
            UpdateErrorCode.UpdChannel);

    private static void V2PathAttack(FixtureSet fixtures, string name) =>
        ExpectFailV2(V2Verify(fixtures, name, V2Windows()), UpdateErrorCode.UpdSchema);

    private static void V2ArtifactOrigin(FixtureSet fixtures)
    {
        var result = V2Verify(fixtures, "windows-v2-valid.json", V2Windows("1.3.38"));
        V2Ok(result);
        True(result.Artifact!.Url.StartsWith("https://miga-updates.example/update/releases/", StringComparison.Ordinal),
            "artifact URL must stay on the manifest origin");
    }

    private static void V2BadOrigin(FixtureSet fixtures, string origin) =>
        ExpectFailV2(V2Verify(fixtures, "windows-v2-valid.json", V2Windows(), origin: origin),
            UpdateErrorCode.UpdUrl);

    private static void V2RejectsSchema1(FixtureSet v1Fixtures, FixtureSet v2Fixtures) =>
        ExpectFailV2(ManifestV2Verifier.Verify(v1Fixtures.Manifest("windows-valid.json"), v2Fixtures.Trust,
            V2Windows(), Now, V2Origin), UpdateErrorCode.UpdSchema);

    private static void V2RecordReplay(FixtureSet fixtures)
    {
        var path = TempState();
        var store = SequenceStore.Load(path);
        V2Ok(V2Verify(fixtures, "windows-v2-valid.json", V2Windows(), store: store, record: true));
        ExpectFailV2(V2Verify(fixtures, "windows-v2-valid.json", V2Windows(),
            store: SequenceStore.Load(path)), UpdateErrorCode.UpdSequence);
    }

    private static void V2ParityVectorPresent(FixtureSet fixtures)
    {
        var vectors = Path.Combine(fixtures.Root, "vectors.json");
        True(File.Exists(vectors), "testdata-v2/vectors.json is missing");
        using var document = JsonDocument.Parse(File.ReadAllBytes(vectors));
        var root = document.RootElement;
        var manifest = File.ReadAllBytes(Path.Combine(fixtures.Root, root.GetProperty("manifest").GetString()!));
        Equal(root.GetProperty("manifest_sha256").GetString(),
            Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant(), "vectors manifest_sha256");
        var envelope = EnvelopeCodec.Parse(manifest);
        Equal(root.GetProperty("payload_sha256").GetString(),
            Convert.ToHexString(SHA256.HashData(envelope.PayloadBytes)).ToLowerInvariant(), "vectors payload_sha256");
        var payload = PayloadV2Codec.Parse(envelope.PayloadBytes);
        Equal(root.GetProperty("sequence").GetInt64(), payload.Sequence, "vectors sequence");
        Equal(root.GetProperty("windows_path").GetString(), payload.Windows!.Path, "vectors windows path");
    }

    private static void V2Ok(ManifestV2Verifier.V2Result result)
    {
        Equal(VerificationOutcome.Ok, result.Outcome, $"outcome ({result.Code.ToWire()} {result.Detail})");
        Equal(UpdateErrorCode.None, result.Code, "code");
    }

    private static void ExpectFailV2(ManifestV2Verifier.V2Result result, UpdateErrorCode code)
    {
        Equal(VerificationOutcome.Failed, result.Outcome, $"outcome ({result.Code.ToWire()} {result.Detail})");
        Equal(code, result.Code, $"code ({result.Detail})");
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
    private static readonly string[] PackageNames =
        ["windows-1.3.36.bin", "android-1.3.19-qa.bin", "windows-1.3.36.msp.bin"];

    private readonly string? materializedRoot;

    private FixtureSet(string root, TrustStore trust, string? materializedRoot)
    {
        Root = root;
        Trust = trust;
        this.materializedRoot = materializedRoot;
    }

    public string Root { get; }
    public TrustStore Trust { get; }

    public static FixtureSet Load(string root, bool materializePackages = true)
    {
        root = Path.GetFullPath(root);
        // packages/ is excluded from git (`.gitignore:200`), so a clean checkout has no
        // artifact fixtures. Materialize a scratch copy with the deterministic packages
        // instead of depending on untracked files: the test run is then reproducible.
        string materialized = null!;
        if (materializePackages && PackageNames.Any(name => !File.Exists(Path.Combine(root, "packages", name))))
        {
            materialized = Path.Combine(Path.GetTempPath(), "miga-update-testdata",
                Guid.NewGuid().ToString("N"));
            CopyTree(root, materialized);
            FixtureGenerator.EnsurePackages(materialized);
            root = materialized;
        }
        var trust = TrustStore.LoadKeyring(File.ReadAllBytes(Path.Combine(root, "keyring.json")));
        return new FixtureSet(root, trust, materialized);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    public byte[] Manifest(string name) => File.ReadAllBytes(Path.Combine(Root, "manifests", name));

    public byte[] Package(string name) => File.ReadAllBytes(PackagePath(name));

    public string PackagePath(string name) => Path.Combine(Root, "packages", name);

    public void Dispose()
    {
        Trust.Dispose();
        if (materializedRoot is null) return;
        try
        {
            Directory.Delete(materializedRoot, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
