using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Updater;
using Miga.UpdateManifest;

namespace MIGA_Agent.Tests;

/// <summary>
/// Standalone checks for the Windows updater core (no test framework, like the other
/// Agent test programs). Every case throws on failure; Program.cs prints the summary.
/// </summary>
internal static class UpdaterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string KeyId = "stage1-client-test-2026a";

    public static Task RunAsync()
    {
        using var fixture = new Fixture();
        var cases = 0;

        // A valid manifest selects the full MSI for 1.3.35 в†’ 1.3.36.
        var candidate = fixture.Verify(fixture.Manifest());
        fixture.Equal("1.3.36", candidate.Windows.ProductVersion, "selected version");
        fixture.Equal("msi", candidate.Artifact.Kind, "artifact kind");
        fixture.Equal(42L, candidate.Payload.Sequence, "sequence");
        cases++;

        // A tampered payload keeps the old signature в†’ UPD_SIG_INVALID.
        var payloadBytes = fixture.PayloadBytes();
        var tamperedPayload = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(payloadBytes).Replace("\"1.3.36\"", "\"1.3.37\""));
        fixture.Expect(fixture.EnvelopeWithOriginalSignatureFor(tamperedPayload), "UPD_SIG_INVALID");
        cases++;

        // A signed but non-canonical payload is rejected by the canonical check.
        fixture.Expect(fixture.Envelope(Encoding.UTF8.GetBytes(" " + Encoding.UTF8.GetString(payloadBytes))),
            "UPD_CANONICAL");
        cases++;

        // A signature by a key that is not embedded is rejected (same key_id, different key).
        using (var otherKey = KeyMaterial.GeneratePrivate())
        {
            var foreign = EnvelopeCodec.Create(payloadBytes,
                [ManifestSigner.Sign(payloadBytes, KeyId, otherKey)]);
            fixture.Expect(foreign, "UPD_SIG_INVALID");
        }
        cases++;

        // Sequence replay: a saved sequence equal to the manifest is rejected.
        var replayOptions = fixture.Options(fixture.NewRoot());
        var replayStore = fixture.Store(replayOptions);
        replayStore.Record("qa", new UpdateSequenceState(42, 0, KeyId, new string('a', 64), Now));
        fixture.ExpectWith(replayOptions, fixture.Manifest(), "UPD_SEQUENCE_CONFLICT", replayStore);
        cases++;

        // R2: the exact same signed bytes may be retried after cancel/1618.
        var retryManifest = fixture.Manifest();
        var retryHash = Convert.ToHexString(SHA256.HashData(retryManifest)).ToLowerInvariant();
        var retryOptions = fixture.Options(fixture.NewRoot());
        var retryStore = fixture.Store(retryOptions);
        retryStore.Record("qa", new UpdateSequenceState(42, 0, KeyId, retryHash, Now));
        var retried = new UpdateVerifier(retryOptions, retryStore, () => Now)
            .Verify(retryManifest, new InstalledProduct(retryOptions.InstalledVersionOverride!, null, "test"));
        fixture.Equal(42L, retried.Payload.Sequence, "retry same hash");
        cases++;

        // A lower sequence is still rejected after a newer manifest was seen.
        var lowerOptions = fixture.Options(fixture.NewRoot());
        var lowerStore = fixture.Store(lowerOptions);
        lowerStore.Record("qa", new UpdateSequenceState(43, 0, KeyId, new string('e', 64), Now));
        fixture.ExpectWith(lowerOptions, fixture.Manifest(), "UPD_SEQUENCE", lowerStore);
        cases++;

        fixture.Expect(fixture.Manifest(notAfter: Now.AddDays(-2), notBefore: Now.AddDays(-5)), "UPD_EXPIRED");
        cases++;
        fixture.Expect(fixture.Manifest(notBefore: Now.AddDays(2), notAfter: Now.AddDays(30)), "UPD_NOT_YET");
        cases++;
        fixture.ExpectWith(fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36"),
            fixture.Manifest(productVersion: "1.3.36"), "UPD_DOWNGRADE");
        cases++;
        fixture.ExpectWith(fixture.Options(fixture.NewRoot(), channel: "stable"), fixture.Manifest(), "UPD_CHANNEL");
        cases++;
        fixture.ExpectWith(fixture.Options(fixture.NewRoot(), installedVersion: "1.3.20"),
            fixture.Manifest(), "UPD_APPLICABILITY");
        cases++;
        fixture.Expect(fixture.Manifest(windowsBlock: false), "UPD_PLATFORM");
        cases++;
        fixture.Expect(fixture.Manifest(packageUrl: "https://evil.example/MIGA.msi"), "UPD_URL");
        cases++;

        // State store: record/read, DPAPI witness, decrease rejection, ACL hardening.
        var stateRoot = fixture.NewRoot();
        var stateOptions = fixture.Options(stateRoot);
        var store = new FileUpdateStateStore(stateOptions, hardenAcl: false, useDpapi: true, useRegistry: false);
        store.Record("qa", new UpdateSequenceState(7, 1, KeyId, new string('b', 64), Now));
        var restored = new FileUpdateStateStore(stateOptions, hardenAcl: false, useDpapi: true, useRegistry: false)
            .Read("qa");
        fixture.Equal(7L, restored!.Sequence, "state sequence");
        fixture.Equal(1L, restored.RevocationSequence, "state revocation sequence");
        store.RecordRevocation("qa", 5, new[] { "key-a" }, new[] { "1.3.35" });
        var revokedState = new FileUpdateStateStore(stateOptions, hardenAcl: false, useDpapi: true, useRegistry: false)
            .Read("qa");
        fixture.Equal(5L, revokedState!.RevocationSequence, "persisted revocation sequence");
        if (revokedState.RevokedKeys == null || !revokedState.RevokedKeys.Contains("key-a") ||
            revokedState.RevokedReleases == null || !revokedState.RevokedReleases.Contains("1.3.35"))
            throw new Exception("revocation was not persisted across store reopen");
        cases++;
        if (!File.Exists(Path.Combine(stateOptions.UpdatesRoot, "sequence.witness")))
            throw new Exception("DPAPI witness was not written");
        try
        {
            store.Record("qa", new UpdateSequenceState(6, 1, KeyId, "", Now));
            throw new Exception("state decrease was accepted");
        }
        catch (UpdateFailure failure) when (failure.WireCode == "UPD_STATE") { }
        cases++;

        // MSI identity is read from a real database without executing the package.
        var msi = FindRepositoryFile(Path.Combine("Build", "MigaInstaller.Wix", "bin", "Release", "ru-RU", "MIGA-1.3.26-x64.msi"))
                  ?? FindRepositoryFile(Path.Combine("Build", "MigaInstaller.Wix", "bin", "Release", "ru-RU", "MIGA-1.3.5-x64.msi"))
                  ?? FindRepositoryFile(Path.Combine("Build", "release-1334", "Windows", "MIGA-1.3.34-x64.msi"));
        if (msi != null)
        {
            var identity = MsiIdentity.Read(msi);
            fixture.Equal("M.I.G.A.", identity.ProductName, "MSI ProductName");
            if (!identity.UpgradeCode.Contains("2654C1FC", StringComparison.OrdinalIgnoreCase))
                throw new Exception($"MSI UpgradeCode differs: {identity.UpgradeCode}");
            if (string.IsNullOrEmpty(identity.ProductVersion))
                throw new Exception("MSI ProductVersion is empty");
            cases++;
        }
        else
        {
            Console.WriteLine("MSI identity: SKIPPED (no built MIGA MSI in Build)");
        }

        // Exact quoted argument line for the CA handshake.
        var arguments = UpdateInstaller.BuildArguments(@"C:\ProgramData\MIGA\updates\1.3.36\MIGA-1.3.36-x64.msi",
            @"C:\ProgramData\MIGA\updates\install-1.3.36.log", patch: false,
            @"Global\MIGAUpdate-123-abc", 4242, 133000000000000000,
            @"C:\Program Files\M.I.G.A\MIGA.exe");
        const string expected = "/i \"C:\\ProgramData\\MIGA\\updates\\1.3.36\\MIGA-1.3.36-x64.msi\" /qb /norestart " +
                                "/l*v \"C:\\ProgramData\\MIGA\\updates\\install-1.3.36.log\" " +
                                "MIGA_WAIT_EVENT=\"Global\\MIGAUpdate-123-abc\" MIGA_WAIT_PID=4242 " +
                                "MIGA_WAIT_START=133000000000000000 MIGA_RELAUNCH=1 " +
                                "MIGA_RELAUNCH_PATH=\"C:\\Program Files\\M.I.G.A\\MIGA.exe\"";
        fixture.Equal(expected, arguments, "msiexec argument line");
        cases++;

        // Exit-code classification: 0/3010/1602/1603/1618.
        fixture.Equal("UPD_INSTALL_CANCELLED", UpdateInstaller.ClassifyExitCode(1602, "1.3.35").WireCode, "1602");
        fixture.Equal("UPD_INSTALL_FAILED", UpdateInstaller.ClassifyExitCode(1603, "1.3.35").WireCode, "1603");
        fixture.Equal("UPD_INSTALL_BUSY", UpdateInstaller.ClassifyExitCode(1618, "1.3.35").WireCode, "1618");
        fixture.Equal("UPD_INSTALL_NO_HANDSHAKE", UpdateInstaller.ClassifyExitCode(0, "1.3.35").WireCode, "0");
        fixture.Equal("UPD_INSTALL_REBOOT_REQUIRED", UpdateInstaller.ClassifyExitCode(3010, "1.3.35").WireCode, "3010");
        cases++;

        // Marker round-trip and post-launch verification by version + hashes.
        var installDirectory = Path.Combine(fixture.NewRoot(), "M.I.G.A");
        Directory.CreateDirectory(installDirectory);
        var appPath = Path.Combine(installDirectory, "MIGA.exe");
        var servicePath = Path.Combine(installDirectory, "miga_client.exe");
        var driverPath = Path.Combine(installDirectory, "WinDivert64.sys");
        File.WriteAllText(appPath, "new-gui");
        File.WriteAllText(servicePath, "new-service");
        File.WriteAllText(driverPath, "driver");
        var recoveryOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36",
            installDirectory: installDirectory);
        UpdateMarkerStore.Write(recoveryOptions, new UpdateMarker
        {
            Stage = "launched",
            From = "1.3.35",
            To = "1.3.36",
            AppSha256 = InstalledRelease.HashFile(appPath),
            ServiceSha256 = InstalledRelease.HashFile(servicePath),
            WindivertSha256 = InstalledRelease.HashFile(driverPath),
            WasServiceRunning = false
        });
        var marker = UpdateMarkerStore.Read(recoveryOptions);
        fixture.Equal("1.3.36", marker!.To, "marker target");
        var report = UpdateRecovery.EvaluateAndApply(recoveryOptions);
        fixture.Equal(PostLaunchOutcome.Success, report!.Outcome, "post-launch success");
        if (UpdateMarkerStore.Read(recoveryOptions) != null)
            throw new Exception("marker was not cleared after success");
        cases++;

        // A failed install keeps the previous version and reports a failure.
        File.WriteAllText(appPath, "old-gui");
        var failedOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.35",
            installDirectory: installDirectory);
        UpdateMarkerStore.Write(failedOptions, new UpdateMarker
        {
            Stage = "launched",
            From = "1.3.35",
            To = "1.3.36",
            AppSha256 = InstalledRelease.HashFile(appPath),
            WasServiceRunning = false
        });
        var failedReport = UpdateRecovery.EvaluateAndApply(failedOptions);
        fixture.Equal(PostLaunchOutcome.Failed, failedReport!.Outcome, "post-launch failure");
        if (UpdateMarkerStore.Read(failedOptions) == null)
            throw new Exception("failure marker must be kept for the next start");
        cases++;

        // WTS preflight returns the current session and does not throw.
        var sessions = UpdatePreflight.EnumerateSessions();
        if (sessions.Count == 0) throw new Exception("WTSEnumerateSessions returned no sessions");
        _ = new UpdatePreflight(fixture.Options(fixture.NewRoot())).FindOtherSessionInstances();
        cases++;

        // Russian text smoke checks.
        if (!UpdateTexts.InstalledVersion("1.3.35").Contains("1.3.35", StringComparison.Ordinal) ||
            UpdateTexts.Authenticity.Length == 0 || UpdateTexts.Busy.Length == 0)
            throw new Exception("update texts are inconsistent");
        cases++;

        Console.WriteLine($"Updater core: {cases} cases passed (manifest, policy, state, MSI identity, args, marker, recovery, preflight)");
        return Task.CompletedTask;
    }

    private static string? FindRepositoryFile(string relative)
    {
        var candidates = new List<string> { Path.Combine(Environment.CurrentDirectory, relative) };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory != null; depth++, directory = directory.Parent)
            candidates.Add(Path.Combine(directory.FullName, relative));
        return candidates.FirstOrDefault(File.Exists);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ECDsa key = KeyMaterial.GeneratePrivate();
        private readonly string root;
        private readonly string keyring;

        public Fixture()
        {
            root = Path.Combine(Path.GetTempPath(), "miga-updater-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            keyring = KeyMaterial.WriteKeyring([(KeyId, key, Now.AddYears(-1), Now.AddYears(5))]);
        }

        public string NewRoot()
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public UpdateOptions Options(string baseRoot, string channel = "qa", string installedVersion = "1.3.35",
            string? installDirectory = null, string? keyring = null) => new()
        {
            Channel = channel,
            TrustKeyringJson = keyring ?? this.keyring,
            UpdatesRoot = Path.Combine(baseRoot, "updates"),
            BackupRoot = Path.Combine(baseRoot, "backup"),
            InstallDirectory = installDirectory ?? Path.Combine(baseRoot, "install"),
            InstalledVersionOverride = installedVersion,
            PendingRebootOverride = false,
            AllowNonStandardHttpsPort = false
        };

        public FileUpdateStateStore Store(UpdateOptions options) =>
            new(options, hardenAcl: false, useDpapi: false, useRegistry: false);

        public byte[] PayloadBytes()
        {
            var payload = Payload(productVersion: "1.3.36", notBefore: Now.AddDays(-1), notAfter: Now.AddDays(30),
                windowsBlock: true, packageUrl: "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msi");
            return PayloadCodec.Write(payload);
        }

        public byte[] Manifest(string productVersion = "1.3.36", DateTimeOffset? notBefore = null,
            DateTimeOffset? notAfter = null, bool windowsBlock = true,
            string packageUrl = "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msi")
        {
            var payload = Payload(productVersion, notBefore, notAfter, windowsBlock, packageUrl);
            return Envelope(PayloadCodec.Write(payload));
        }

        public byte[] Envelope(byte[] payload) =>
            EnvelopeCodec.Create(payload, [ManifestSigner.Sign(payload, KeyId, key)]);

        /// <summary>Signature over the original payload, attached to different bytes.</summary>
        public byte[] EnvelopeWithOriginalSignatureFor(byte[] newPayload) =>
            EnvelopeCodec.Create(newPayload, [ManifestSigner.Sign(PayloadBytes(), KeyId, key)]);

        public UpdateCandidate Verify(byte[] manifest, UpdateOptions? options = null)
        {
            options ??= Options(NewRoot());
            return new UpdateVerifier(options, Store(options), () => Now)
                .Verify(manifest, new InstalledProduct(options.InstalledVersionOverride!, null, "test"));
        }

        public void Expect(byte[] manifest, string wireCode) => ExpectWith(Options(NewRoot()), manifest, wireCode);

        public void ExpectWith(UpdateOptions options, byte[] manifest, string wireCode,
            IUpdateStateStore? store = null)
        {
            try
            {
                _ = new UpdateVerifier(options, store ?? Store(options), () => Now)
                    .Verify(manifest, new InstalledProduct(options.InstalledVersionOverride!, null, "test"));
            }
            catch (UpdateFailure failure)
            {
                if (!string.Equals(failure.WireCode, wireCode, StringComparison.Ordinal))
                    throw new Exception($"expected {wireCode}, got {failure.WireCode}: {failure.Message}");
                return;
            }
            throw new Exception($"expected {wireCode}, but verification succeeded");
        }

        public void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{what}: expected '{expected}', got '{actual}'");
        }

        private static UpdatePayload Payload(string productVersion, DateTimeOffset? notBefore,
            DateTimeOffset? notAfter, bool windowsBlock, string packageUrl)
        {
            var windows = new WindowsRelease(
                ProductVersion: productVersion,
                Url: packageUrl,
                Size: 1024,
                Sha256: new string('a', 64),
                AppSha256: new string('b', 64),
                ServiceSha256: new string('c', 64),
                WindivertSha256: new string('d', 64),
                MinOsBuild: 19041,
                MinSupported: "1.3.30",
                NotesRu: "РСЃРїСЂР°РІР»РµРЅРёСЏ Рё РѕР±РЅРѕРІР»РµРЅРёРµ РјРµС…Р°РЅРёР·РјР°.",
                Msp: null);
            var effectiveNotAfter = notAfter ?? Now.AddDays(30);
            var generatedAt = Now.AddMinutes(-5);
            if (generatedAt >= effectiveNotAfter) generatedAt = effectiveNotAfter.AddMinutes(-1);
            return new UpdatePayload(
                Schema: 1,
                Purpose: PayloadCodec.Purpose,
                Product: PayloadCodec.Product,
                Channel: "qa",
                KeyId: KeyId,
                Sequence: 42,
                GeneratedAt: generatedAt,
                NotBefore: notBefore ?? Now.AddDays(-1),
                NotAfter: effectiveNotAfter,
                Revoked: false,
                RevokedReleases: Array.Empty<string>(),
                RevokedKeys: Array.Empty<string>(),
                RevocationSequence: 0,
                Windows: windowsBlock ? windows : null,
                Android: null);
        }

        public void Dispose()
        {
            key.Dispose();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}

