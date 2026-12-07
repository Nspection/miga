using System.Diagnostics;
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

        // A valid manifest selects the full MSI for 1.3.35 РІвЂ вЂ™ 1.3.36.
        var candidate = fixture.Verify(fixture.Manifest());
        fixture.Equal("1.3.36", candidate.Windows.ProductVersion, "selected version");
        fixture.Equal("msi", candidate.Artifact.Kind, "artifact kind");
        fixture.Equal(42L, candidate.Payload.Sequence, "sequence");
        cases++;

        // A tampered payload keeps the old signature РІвЂ вЂ™ UPD_SIG_INVALID.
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

        // P0: 1602 (cancel) and 1603 (rollback) after the handshake have distinct texts.
        File.WriteAllText(appPath, "old-gui");
        var cancelOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.35",
            installDirectory: installDirectory);
        UpdateMarkerStore.Write(cancelOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 1602,
            AppSha256 = InstalledRelease.HashFile(appPath), WasServiceRunning = false
        });
        var cancelReport = UpdateRecovery.EvaluateAndApply(cancelOptions);
        fixture.Equal(PostLaunchOutcome.Failed, cancelReport!.Outcome, "1602 outcome");
        fixture.Equal("Установка отменена", cancelReport.Title, "1602 title");
        if (!cancelReport.Message.Contains("1.3.35", StringComparison.Ordinal))
            throw new Exception("1602 text must mention the previous version");
        cases++;

        var rollbackOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.35",
            installDirectory: installDirectory);
        UpdateMarkerStore.Write(rollbackOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 1603,
            AppSha256 = InstalledRelease.HashFile(appPath), WasServiceRunning = false
        });
        var rollbackReport = UpdateRecovery.EvaluateAndApply(rollbackOptions);
        fixture.Equal(PostLaunchOutcome.Failed, rollbackReport!.Outcome, "1603 outcome");
        fixture.Equal("Обновление не завершилось", rollbackReport.Title, "1603 title");
        if (!rollbackReport.Message.Contains("1.3.35", StringComparison.Ordinal))
            throw new Exception("1603 text must mention the previous version");
        cases++;

        // R4.1/R4.2/R4.3: recovery is outside INSTALLFOLDER, its path/hash are pinned in
        // the marker, and the launch line uses explicit arguments.
        var planOptions = fixture.Options(fixture.NewRoot(), installDirectory: installDirectory);
        var planMarker = new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" };
        var plan = UpdateRecoveryHost.CreatePlan(planOptions, planMarker, 1234, 1, hardenDirectory: false);
        if (!plan.ScriptPath.StartsWith(planOptions.RecoveryRoot, StringComparison.OrdinalIgnoreCase))
            throw new Exception("recovery script is not under the recovery root");
        if (plan.ScriptPath.StartsWith(planOptions.InstallDirectory, StringComparison.OrdinalIgnoreCase))
            throw new Exception("recovery script is inside INSTALLFOLDER");
        if (string.Equals(Path.GetFileName(plan.HostPath), "MIGA.exe", StringComparison.OrdinalIgnoreCase))
            throw new Exception("recovery host must not be MIGA.exe");
        foreach (var argument in new[] { "--install-dir", "--marker", "--installer-pid", "--session" })
            if (!plan.Arguments.Contains(argument, StringComparison.Ordinal))
                throw new Exception("recovery arguments are missing " + argument);
        var pinned = UpdateMarkerStore.Read(planOptions)!;
        fixture.Equal(plan.ScriptSha256, pinned.RecoverySha256, "pinned recovery hash");
        fixture.Equal(plan.HostSha256, pinned.RecoveryHostSha256, "pinned recovery host hash");
        fixture.Equal(Path.GetFullPath(planOptions.InstallDirectory).TrimEnd('\\'), pinned.InstallDir,
            "pinned install dir");
        cases++;

        var missingHostOptions = fixture.Options(fixture.NewRoot(),
            recoveryHostPath: Path.Combine(fixture.NewRoot(), "missing-recovery-host.exe"));
        if (UpdateRecoveryHost.TryStart(missingHostOptions, new UpdateMarker { To = "1.3.36" }, 1, 1, out _, hardenDirectory: false))
            throw new Exception("recovery started with a missing host");
        cases++;

        UpdateRecoveryHost.ProcessStartOverride = _ => Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c exit 3",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        try
        {
            if (UpdateRecoveryHost.TryStart(planOptions, new UpdateMarker { To = "1.3.36" }, 1234, 1, out _, hardenDirectory: false))
                throw new Exception("recovery accepted a process that exited before readiness");
        }
        finally { UpdateRecoveryHost.ProcessStartOverride = null; }
        cases++;

        ProcessStartInfo? capturedStart = null;
        UpdateRecoveryHost.ProcessStartOverride = info =>
        {
            capturedStart = info;
            return null;
        };
        try
        {
            _ = UpdateRecoveryHost.TryStart(planOptions, new UpdateMarker { To = "1.3.36" }, 1234, 1, out _, hardenDirectory: false);
        }
        finally
        {
            UpdateRecoveryHost.ProcessStartOverride = null;
        }
        if (capturedStart == null || capturedStart.FileName != plan.HostPath ||
            !capturedStart.Arguments.Contains("--installer-pid 1234", StringComparison.Ordinal))
            throw new Exception("recovery launch line is not the pinned host with explicit arguments");
        cases++;

        // R4.4 script smoke: the generated recovery script really waits for the installer
        // and writes installer_exit_code/reboot_required into the marker, then removes itself.
        var scriptOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(scriptOptions.InstallDirectory);
        var scriptMarker = new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" };
        var scriptPlan = UpdateRecoveryHost.CreatePlan(scriptOptions, scriptMarker, 1234, 1, hardenDirectory: false);
        var installerStart = new ProcessStartInfo
        {
            FileName = scriptOptions.RecoveryHostPath,
            Arguments = "-NoProfile -Command \"Start-Sleep -Milliseconds 2500\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var dummyInstaller = Process.Start(installerStart) ?? throw new Exception("dummy installer did not start"))
        {
            var rerun = UpdateRecoveryHost.CreatePlan(scriptOptions,
                new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" },
                dummyInstaller.Id, 1, hardenDirectory: false);
            var recoveryStart = new ProcessStartInfo
            {
                FileName = rerun.HostPath,
                Arguments = rerun.Arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var recovery = Process.Start(recoveryStart) ?? throw new Exception("recovery script did not start");
            if (!recovery.WaitForExit(30000)) throw new Exception("recovery script did not finish");
            if (recovery.ExitCode != 0)
                throw new Exception($"recovery script exited with {recovery.ExitCode}");
            dummyInstaller.WaitForExit(15000);
        }
        var scriptState = UpdateMarkerStore.Read(scriptOptions)!;
        var scriptErrorPath = Path.Combine(scriptOptions.UpdatesRoot, "state.json.error");
        if (File.Exists(scriptErrorPath))
            throw new Exception("recovery marker write failed: " + File.ReadAllText(scriptErrorPath));
        if (scriptState.InstallerExitCode != 0)
            throw new Exception($"recovery script did not write installer_exit_code=0 (got {scriptState.InstallerExitCode})");
        if (scriptState.RebootRequired)
            throw new Exception("recovery script reported a false reboot requirement");
        if (File.Exists(scriptPlan.ScriptPath))
            throw new Exception("recovery script did not remove itself");
        cases++;

        // Round-1 recovery regression: an exception after StopTunnel restores the
        // previous service state; replacing MIGA.exe is possible and no handle is held.
        var probeOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(probeOptions.InstallDirectory);
        var probeApp = Path.Combine(probeOptions.InstallDirectory, "MIGA.exe");
        File.WriteAllText(probeApp, "old-gui");
        var probeCandidate = fixture.Verify(fixture.Manifest(), probeOptions);
        var dummyPackage = new DownloadedPackage(Path.Combine(probeOptions.UpdatesRoot, "fake.msi"), "msi",
            "1.3.36", 1, new string('a', 64));
        var throwingProbe = new RecoveryProbeInstaller(probeOptions) { ThrowAfterStop = true };
        var throwingResult = throwingProbe.Install(dummyPackage, probeCandidate,
            fixture.Installed(probeOptions));
        fixture.Equal(InstallLaunchOutcome.LaunchFailed, throwingResult.Outcome, "throw after stop outcome");
        fixture.Equal(1, throwingProbe.RestoreCount, "throw after stop restores service");
        if (!File.ReadAllText(probeApp).Contains("replacement", StringComparison.Ordinal))
            throw new Exception("MIGA.exe replacement did not happen");
        using (new FileStream(probeApp, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        cases++;

        var rebootProbe = new RecoveryProbeInstaller(probeOptions)
        {
            Result = new InstallLaunchResult(InstallLaunchOutcome.ExitedEarly, 3010,
                UpdateInstaller.ClassifyExitCode(3010, "1.3.35"), null, 1)
        };
        _ = rebootProbe.Install(dummyPackage, probeCandidate, fixture.Installed(probeOptions));
        fixture.Equal(0, rebootProbe.RestoreCount, "3010 must not restart the tunnel");
        cases++;

        var rollbackProbe = new RecoveryProbeInstaller(probeOptions)
        {
            Result = new InstallLaunchResult(InstallLaunchOutcome.ExitedEarly, 1603,
                UpdateInstaller.ClassifyExitCode(1603, "1.3.35"), null, 1)
        };
        _ = rollbackProbe.Install(dummyPackage, probeCandidate, fixture.Installed(probeOptions));
        fixture.Equal(1, rollbackProbe.RestoreCount, "1603 restores the service");
        cases++;

        // R1.3: a manifest signed by a key from the saved revocation state is refused
        // with zero state writes (sequence, revocation, hash and checked_at unchanged).
        var gateOptions = fixture.Options(fixture.NewRoot());
        var gateStore = fixture.Store(gateOptions);
        var gateBefore = new UpdateSequenceState(41, 1, KeyId, new string('a', 64), Now.AddHours(-1),
            new[] { KeyId }, new[] { "1.3.34" });
        gateStore.Record("qa", gateBefore);
        var gateFailure = fixture.FailureWith(gateOptions, fixture.Manifest(
            signingKey: "a", revokedKeys: new[] { KeyId }, revokedReleases: new[] { "1.3.35" },
            revocationSequence: 2), gateStore);
        fixture.Equal("UPD_KEY_REVOKED", gateFailure.WireCode, "revoked signer wire code");
        var gateAfter = gateStore.Read("qa")!;
        fixture.Equal(gateBefore.Sequence, gateAfter.Sequence, "gate keeps sequence");
        fixture.Equal(gateBefore.RevocationSequence, gateAfter.RevocationSequence, "gate keeps revocation sequence");
        fixture.Equal(gateBefore.CheckedAt.ToUniversalTime(), gateAfter.CheckedAt.ToUniversalTime(), "gate keeps checked_at");
        if (gateAfter.RevokedKeys == null || !gateAfter.RevokedKeys.SequenceEqual(new[] { KeyId }))
            throw new Exception("gate changed revoked_keys");
        cases++;

        // R1.4/R2.3: an active key publishes revocation of another key; the installed
        // version being revoked does not block the move to a trusted fixed version.
        var publisherOptions = fixture.Options(fixture.NewRoot());
        var publisherStore = fixture.Store(publisherOptions);
        var published = new UpdateVerifier(publisherOptions, publisherStore, () => Now).Verify(
            fixture.Manifest(signingKey: "b", revokedKeys: new[] { KeyId },
                revokedReleases: new[] { "1.3.35" }, revocationSequence: 1),
            fixture.Installed(publisherOptions));
        fixture.Equal(true, published.InstalledReleaseRevoked, "installed revoked flag");
        var publisherState = publisherStore.Read("qa")!;
        fixture.Equal(1L, publisherState.RevocationSequence, "published revocation sequence");
        if (publisherState.RevokedKeys == null || !publisherState.RevokedKeys.Contains(KeyId) ||
            publisherState.RevokedReleases == null || !publisherState.RevokedReleases.Contains("1.3.35"))
            throw new Exception("revocation published by active key was not saved");
        cases++;

        // R2.2: an offered revoked version is refused with its own code; revocations are
        // still saved before the refusal (R1.7).
        var offeredOptions = fixture.Options(fixture.NewRoot());
        var offeredStore = fixture.Store(offeredOptions);
        var offeredFailure = fixture.FailureWith(offeredOptions, fixture.Manifest(
            revokedReleases: new[] { "1.3.36" }, revocationSequence: 1), offeredStore);
        fixture.Equal("UPD_REVOKED_OFFERED", offeredFailure.WireCode, "offered revoked wire code");
        var offeredState = offeredStore.Read("qa")!;
        if (offeredState.RevokedReleases == null || !offeredState.RevokedReleases.Contains("1.3.36"))
            throw new Exception("offered revocation was not saved before refusal");
        cases++;

        // R2.4: both installed and offered versions are revoked -> no installation and a
        // distinct text.
        var bothOptions = fixture.Options(fixture.NewRoot());
        var bothFailure = fixture.FailureWith(bothOptions, fixture.Manifest(
            revokedReleases: new[] { "1.3.35", "1.3.36" }, revocationSequence: 1));
        fixture.Equal("UPD_REVOKED_OFFERED", bothFailure.WireCode, "both revoked wire code");
        fixture.Equal(UpdateTexts.ReleaseRevokedBoth, bothFailure.UserText, "both revoked text");
        cases++;

        // R2.5: revoked:true with a release is contradictory; revocations still saved.
        var killOptions = fixture.Options(fixture.NewRoot());
        var killStore = fixture.Store(killOptions);
        var killFailure = fixture.FailureWith(killOptions, fixture.Manifest(
            revoked: true, revokedReleases: new[] { "1.3.35" }, revocationSequence: 1), killStore);
        fixture.Equal("UPD_REVOKED", killFailure.WireCode, "contradictory kill switch wire code");
        var killState = killStore.Read("qa")!;
        if (killState.RevokedReleases == null || !killState.RevokedReleases.Contains("1.3.35"))
            throw new Exception("kill-switch revocation was not saved");
        cases++;

        // R1.5: a key revoking itself may not authorize an installation (zero writes).
        var selfOptions = fixture.Options(fixture.NewRoot());
        var selfStore = fixture.Store(selfOptions);
        var selfFailure = fixture.FailureWith(selfOptions, fixture.Manifest(
            signingKey: "a", revokedKeys: new[] { KeyId }, revocationSequence: 1), selfStore);
        fixture.Equal("UPD_KEY_REVOKED", selfFailure.WireCode, "self-revoke with release wire code");
        if (selfStore.Read("qa") != null)
            throw new Exception("self-revoke with a release wrote state");
        cases++;

        // R1.5: revocation-only self-revoke is accepted, saved and offers no install;
        // the same key is refused afterwards by the saved-state gate.
        var revocationOnlyOptions = fixture.Options(fixture.NewRoot());
        var revocationOnlyStore = fixture.Store(revocationOnlyOptions);
        var revocationOnlyFailure = fixture.FailureWith(revocationOnlyOptions, fixture.Manifest(
            signingKey: "a", windowsBlock: false, revokedKeys: new[] { KeyId }, revocationSequence: 1),
            revocationOnlyStore);
        fixture.Equal("UPD_PLATFORM", revocationOnlyFailure.WireCode, "revocation-only self-revoke");
        var revocationOnlyState = revocationOnlyStore.Read("qa")!;
        fixture.Equal(1L, revocationOnlyState.RevocationSequence, "revocation-only sequence saved");
        if (revocationOnlyState.RevokedKeys == null || !revocationOnlyState.RevokedKeys.Contains(KeyId))
            throw new Exception("revocation-only self-revoke was not saved");
        fixture.ExpectWith(revocationOnlyOptions, fixture.Manifest(signingKey: "a"), "UPD_KEY_REVOKED",
            revocationOnlyStore);
        cases++;

        // R1.7: a manifest that forgets a previously revoked key is refused without writes.
        var dropOptions = fixture.Options(fixture.NewRoot());
        var dropStore = fixture.Store(dropOptions);
        dropStore.Record("qa", new UpdateSequenceState(41, 1, KeyId, new string('d', 64), Now.AddHours(-1),
            new[] { KeyId }, Array.Empty<string>()));
        var dropBefore = dropStore.Read("qa")!;
        var dropFailure = fixture.FailureWith(dropOptions, fixture.Manifest(signingKey: "b",
            revocationSequence: 2), dropStore);
        fixture.Equal("UPD_KEY_REVOKED", dropFailure.WireCode, "dropped revoked key wire code");
        var dropAfter = dropStore.Read("qa")!;
        fixture.Equal(dropBefore.RevocationSequence, dropAfter.RevocationSequence, "drop keeps revocation");
        fixture.Equal(dropBefore.CheckedAt.ToUniversalTime(), dropAfter.CheckedAt.ToUniversalTime(), "drop keeps checked_at");
        cases++;

        // R2.6: a revoked installed version below min_supported may move to a higher
        // trusted fixed version.
        var upgradeFromRevoked = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.20");
        var fixedCandidate = new UpdateVerifier(upgradeFromRevoked, fixture.Store(upgradeFromRevoked), () => Now)
            .Verify(fixture.Manifest(revokedReleases: new[] { "1.3.20" }, revocationSequence: 1),
                fixture.Installed(upgradeFromRevoked));
        fixture.Equal(true, fixedCandidate.InstalledReleaseRevoked, "revoked upgrade flag");
        fixture.Equal("1.3.36", fixedCandidate.Windows.ProductVersion, "revoked upgrade version");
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

    private sealed class RecoveryProbeInstaller : UpdateInstaller
    {
        private readonly UpdateOptions options;

        public RecoveryProbeInstaller(UpdateOptions options) : base(options, new UpdatePreflight(options))
        {
            this.options = options;
        }

        public int RestoreCount { get; private set; }

        public bool ThrowAfterStop { get; init; }

        public InstallLaunchResult? Result { get; init; }

        public override TunnelServices StopTunnel() => new(true, false, "Running", "Stopped");

        public override void RestoreTunnel(TunnelServices previous) => RestoreCount++;

        public override InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed, bool wasServiceRunning, bool wasTunnelActive)
        {
            if (ThrowAfterStop)
            {
                File.WriteAllText(Path.Combine(options.InstallDirectory, options.ExecutableName), "replacement");
                throw new IOException("MIGA.exe is being replaced by MSI");
            }
            return Result ?? new InstallLaunchResult(InstallLaunchOutcome.LaunchFailed, null,
                new UpdateFailure("UPD_TEST", "test"), null, 0);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const string KeyIdB = "stage1-client-test-2026b";
        private static readonly string KeyIdA = KeyId;
        private readonly ECDsa keyA = KeyMaterial.GeneratePrivate();
        private readonly ECDsa keyB = KeyMaterial.GeneratePrivate();
        private readonly string root;
        private readonly string keyring;

        public Fixture()
        {
            root = Path.Combine(Path.GetTempPath(), "miga-updater-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            keyring = KeyMaterial.WriteKeyring(
            [
                (KeyIdA, keyA, Now.AddYears(-1), Now.AddYears(5)),
                (KeyIdB, keyB, Now.AddYears(-1), Now.AddYears(5))
            ]);
        }

        public string NewRoot()
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public UpdateOptions Options(string baseRoot, string channel = "qa", string installedVersion = "1.3.35",
            string? installDirectory = null, string? keyring = null, string? recoveryRoot = null,
            string? recoveryHostPath = null) => new()
        {
            Channel = channel,
            TrustKeyringJson = keyring ?? this.keyring,
            UpdatesRoot = Path.Combine(baseRoot, "updates"),
            BackupRoot = Path.Combine(baseRoot, "backup"),
            RecoveryRoot = recoveryRoot ?? Path.Combine(baseRoot, "recovery"),
            RecoveryHostPath = recoveryHostPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"),
            InstallDirectory = installDirectory ?? Path.Combine(baseRoot, "install"),
            InstalledVersionOverride = installedVersion,
            PendingRebootOverride = false,
            AllowNonStandardHttpsPort = false
        };

        public FileUpdateStateStore Store(UpdateOptions options) =>
            new(options, hardenAcl: false, useDpapi: false, useRegistry: false);

        public InstalledProduct Installed(UpdateOptions options) =>
            new(options.InstalledVersionOverride!, null, "test");

        public byte[] PayloadBytes() => PayloadCodec.Write(Payload(
            productVersion: "1.3.36", notBefore: Now.AddDays(-1), notAfter: Now.AddDays(30),
            windowsBlock: true, packageUrl: "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msi",
            keyId: KeyIdA, sequence: 42, revoked: false, revokedKeys: [], revokedReleases: [],
            revocationSequence: 0));

        public byte[] Manifest(string productVersion = "1.3.36", DateTimeOffset? notBefore = null,
            DateTimeOffset? notAfter = null, bool windowsBlock = true,
            string packageUrl = "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msi",
            string signingKey = "a", long sequence = 42, bool revoked = false,
            string[]? revokedKeys = null, string[]? revokedReleases = null, long revocationSequence = 0)
        {
            var signerKeyId = signingKey == "b" ? KeyIdB : KeyIdA;
            var payload = Payload(productVersion, notBefore, notAfter, windowsBlock, packageUrl,
                signerKeyId, sequence, revoked, revokedKeys ?? [], revokedReleases ?? [], revocationSequence);
            var bytes = PayloadCodec.Write(payload);
            return EnvelopeCodec.Create(bytes,
                [ManifestSigner.Sign(bytes, signerKeyId, signingKey == "b" ? keyB : keyA)]);
        }

        public byte[] Envelope(byte[] payload) =>
            EnvelopeCodec.Create(payload, [ManifestSigner.Sign(payload, KeyIdA, keyA)]);

        /// <summary>Signature over the original payload, attached to different bytes.</summary>
        public byte[] EnvelopeWithOriginalSignatureFor(byte[] newPayload) =>
            EnvelopeCodec.Create(newPayload, [ManifestSigner.Sign(PayloadBytes(), KeyIdA, keyA)]);

        public UpdateCandidate Verify(byte[] manifest, UpdateOptions? options = null)
        {
            options ??= Options(NewRoot());
            return new UpdateVerifier(options, Store(options), () => Now)
                .Verify(manifest, Installed(options));
        }

        public void Expect(byte[] manifest, string wireCode) => ExpectWith(Options(NewRoot()), manifest, wireCode);

        public void ExpectWith(UpdateOptions options, byte[] manifest, string wireCode,
            IUpdateStateStore? store = null)
        {
            try
            {
                _ = new UpdateVerifier(options, store ?? Store(options), () => Now)
                    .Verify(manifest, Installed(options));
            }
            catch (UpdateFailure failure)
            {
                if (!string.Equals(failure.WireCode, wireCode, StringComparison.Ordinal))
                    throw new Exception($"expected {wireCode}, got {failure.WireCode}: {failure.Message}");
                return;
            }
            throw new Exception($"expected {wireCode}, but verification succeeded");
        }

        public UpdateFailure FailureWith(UpdateOptions options, byte[] manifest, IUpdateStateStore? store = null)
        {
            try
            {
                _ = new UpdateVerifier(options, store ?? Store(options), () => Now)
                    .Verify(manifest, Installed(options));
            }
            catch (UpdateFailure failure)
            {
                return failure;
            }
            throw new Exception("expected an update failure, but verification succeeded");
        }

        public void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"{what}: expected '{expected}', got '{actual}'");
        }

        private static UpdatePayload Payload(string productVersion, DateTimeOffset? notBefore,
            DateTimeOffset? notAfter, bool windowsBlock, string packageUrl, string keyId, long sequence,
            bool revoked, string[] revokedKeys, string[] revokedReleases, long revocationSequence)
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
            if (revokedKeys.Length > 0 || revokedReleases.Length > 0)
                revocationSequence = Math.Max(1, revocationSequence);
            return new UpdatePayload(
                Schema: 1,
                Purpose: PayloadCodec.Purpose,
                Product: PayloadCodec.Product,
                Channel: "qa",
                KeyId: keyId,
                Sequence: sequence,
                GeneratedAt: generatedAt,
                NotBefore: notBefore ?? Now.AddDays(-1),
                NotAfter: effectiveNotAfter,
                Revoked: revoked,
                RevokedReleases: revokedReleases,
                RevokedKeys: revokedKeys,
                RevocationSequence: revocationSequence,
                Windows: windowsBlock ? windows : null,
                Android: null);
        }

        public void Dispose()
        {
            keyA.Dispose();
            keyB.Dispose();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
