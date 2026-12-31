using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using MIGA_Agent.Updater;
using MIGA_Agent.Services;
using Miga.UpdateManifest;

namespace MIGA_Agent.Tests;

/// <summary>
/// Standalone checks for the Windows updater core (no test framework, like the other
/// Agent test programs). Every case throws on failure; Program.cs prints the summary.
/// </summary>
internal static partial class UpdaterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string KeyId = "stage1-client-test-2026a";

    /// <summary>Focused MIGA-22 run for environments where the ACL/process checks are not available.</summary>
    public static async Task RunNotificationTestsAsync()
    {
        using var fixture = new Fixture();
        var cases = await NotificationTestsAsync(fixture);
        Console.WriteLine($"MIGA-22 focused notification run: {cases} case groups passed");
    }

    public static async Task RunCacheTestsAsync()
    {
        using var fixture = new Fixture();
        await DownloaderTestsAsync(fixture);
        TestRebootStaging(fixture);
        Console.WriteLine("MIGA-23 package cache passed");
    }

    public static void RunElevatedWatcherTests()
    {
        using var fixture = new Fixture();
        TestElevatedWatcher(fixture);
        Console.WriteLine("MIGA-48 elevated shutdown watcher passed");
    }

    private static void TestElevatedWatcher(Fixture fixture)
    {
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var scenario in new[]
        {
            "approved", "cancelled-missing", "cancelled-foreign", "cancelled-complete", "unreadable",
            "late-ack-timeout", "ack-disconnected", "cancelled-without-intent"
        })
        {
            var root = fixture.NewRoot();
            var options = fixture.Options(root);
            var name = Guid.NewGuid().ToString("N");
            var readyName = ElevatedUpdate.WatchEventName(name, "Ready");
            var approvedName = ElevatedUpdate.WatchEventName(name, "Approved");
            var cancelledName = ElevatedUpdate.WatchEventName(name, "Cancelled");
            var closeIntentName = ElevatedUpdate.WatchEventName(name, "CloseIntent");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
            using var approved = new EventWaitHandle(false, EventResetMode.ManualReset, approvedName);
            using var cancelled = new EventWaitHandle(false, EventResetMode.ManualReset, cancelledName);
            using var closeIntent = new EventWaitHandle(false, EventResetMode.ManualReset, closeIntentName);
            using var gui = Process.Start(new ProcessStartInfo("cmd.exe", "/d /k")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
            }) ?? throw new InvalidOperationException("Could not start the original GUI fixture.");
            var marker = new UpdateMarker
            {
                Event = "Global\\MIGAUpdate-test-" + name, Pid = Environment.ProcessId,
                OperatorSid = identity.User!.Value, SessionId = gui.SessionId,
            };
            fixture.Equal(true, UpdateMarkerStore.TryWrite(options, marker, out _), $"save watcher receipt: {scenario}");
            string markerPath = UpdateMarkerStore.PathFor(options);
            using var locked = scenario == "unreadable" ? File.Open(markerPath, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            var observed = Path.Combine(root, "launched.txt");
            var script = ElevatedUpdate.Watcher.Replace("[void][Diagnostics.Process]::Start($info)",
                "[IO.File]::WriteAllText($env:MIGA_TEST_WATCH_RESULT, 'launched:' + $info.Arguments)", StringComparison.Ordinal);
            if (scenario == "cancelled-without-intent")
                script = script.Replace("$closeIntent.WaitOne(60000)", "$closeIntent.WaitOne(1000)", StringComparison.Ordinal);
            if (scenario == "late-ack-timeout")
                script = script.Replace("$gui.WaitForExit(60000)", "$gui.WaitForExit(1000)", StringComparison.Ordinal);
            var start = new ProcessStartInfo(options.RecoveryHostPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            start.Environment["MIGA_RECEIPT"] = markerPath;
            start.Environment["MIGA_EVENT"] = marker.Event;
            start.Environment["MIGA_GUI"] = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Environment["MIGA_GUI_PID"] = gui.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["MIGA_HELPER_PID"] = marker.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["MIGA_WATCH_READY"] = readyName;
            start.Environment["MIGA_WATCH_APPROVED"] = approvedName;
            start.Environment["MIGA_WATCH_CANCELLED"] = cancelledName;
            start.Environment["MIGA_WATCH_CLOSE_INTENT"] = closeIntentName;
            start.Environment["MIGA_WATCH_CANCEL_SWITCH"] = ElevatedUpdate.CancelledSwitch;
            start.Environment["MIGA_TEST_WATCH_RESULT"] = observed;
            using var watcher = Process.Start(start) ?? throw new InvalidOperationException("Could not start the watcher fixture.");
            try
            {
                if (scenario == "unreadable")
                {
                    fixture.Equal(true, watcher.WaitForExit(8000), "watcher declines an unreadable machine receipt");
                    fixture.Equal(1, watcher.ExitCode, "watcher exits instead of waiting on an unreadable receipt");
                    fixture.Equal(false, ready.WaitOne(0) || File.Exists(observed) || gui.HasExited,
                        "unreadable machine receipt cannot release the original GUI");
                    continue;
                }
                if (!ready.WaitOne(8000))
                    throw new InvalidOperationException($"Watcher did not confirm readiness: {scenario}, " +
                        (watcher.HasExited ? watcher.StandardError.ReadToEnd() : "still running"));

                if (scenario is "cancelled-missing" or "late-ack-timeout" or "ack-disconnected") UpdateMarkerStore.Delete(options);
                else
                {
                    marker.RecoveryComplete = true;
                    if (scenario == "cancelled-foreign") marker.Event = "foreign-event";
                    fixture.Equal(true, UpdateMarkerStore.TryWrite(options, marker, out _), $"publish watcher receipt: {scenario}");
                }

                if (scenario == "cancelled-without-intent")
                {
                    cancelled.Set();
                    gui.Kill();
                    fixture.Equal(true, watcher.WaitForExit(5000), "ordinary cancellation stops the watcher");
                    fixture.Equal(1, watcher.ExitCode, "watcher expires when the GUI never signals deliberate shutdown");
                    fixture.Equal(false, File.Exists(observed), "ordinary cancellation must not reopen a manually closed GUI");
                    continue;
                }

                if (scenario == "late-ack-timeout")
                {
                    cancelled.Set();
                    fixture.Equal(false, watcher.WaitForExit(1500) || File.Exists(observed),
                        "watcher preserves early cancellation without starting the GUI exit deadline before intent");
                }
                CheckWatcherAcknowledgement(fixture, scenario, watcher, closeIntentName, closeIntent);
                fixture.Equal(false, watcher.HasExited || File.Exists(observed), $"watcher waits for the GUI to exit: {scenario}");
                gui.Kill();
                fixture.Equal(true, gui.WaitForExit(5000), $"original GUI has exited: {scenario}");
                if (scenario is "approved" or "cancelled-complete")
                    fixture.Equal(false, watcher.WaitForExit(1100) || File.Exists(observed),
                        $"completed receipt cannot restart the GUI before the helper decides: {scenario}");
                if (scenario == "approved") approved.Set();
                else cancelled.Set();
                fixture.Equal(true, watcher.WaitForExit(8000), $"watcher handled terminal decision: {scenario}");
                fixture.Equal(0, watcher.ExitCode, watcher.StandardError.ReadToEnd());
                fixture.Equal("launched:" + (scenario == "approved" ? "" : ElevatedUpdate.CancelledSwitch),
                    File.ReadAllText(observed), $"watcher restart mode: {scenario}");
                if (scenario == "cancelled-foreign")
                    fixture.Equal("foreign-event", UpdateMarkerStore.Read(options)?.Event, "watcher preserves the other attempt");
            }
            finally
            {
                if (!watcher.HasExited) watcher.Kill();
                if (!gui.HasExited) gui.Kill();
            }
        }
    }

    private static void CheckWatcherAcknowledgement(Fixture fixture, string scenario, Process watcher,
        string closeIntentName, EventWaitHandle closeIntent)
    {
        var name = "miga-test-ack-" + Guid.NewGuid().ToString("N");
        using var guiPipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        using var helperPipe = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous);
        var connected = guiPipe.WaitForConnectionAsync();
        helperPipe.Connect(5000);
        connected.GetAwaiter().GetResult();
        using var ack = new ElevatedShutdownAcknowledgement(guiPipe, Process.GetProcessById(watcher.Id),
            EventWaitHandleAcl.OpenExisting(closeIntentName, EventWaitHandleRights.Modify));
        if (scenario is "late-ack-timeout" or "ack-disconnected")
        {
            helperPipe.Dispose();
            try
            {
                ack.Acknowledge();
                throw new InvalidOperationException("Expected ACK write to fail after the helper closed the pipe.");
            }
            catch (IOException)
            {
                fixture.Equal(true, closeIntent.WaitOne(0), "GUI records deliberate shutdown before the broken ACK write");
                fixture.Equal(false, watcher.HasExited, "ACK write failure preserves the ready watcher");
            }
            return;
        }

        var buffer = new byte[1];
        var read = helperPipe.ReadAsync(buffer).AsTask();
        ack.Acknowledge();
        fixture.Equal(1, read.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(), "helper received the ACK byte");
        fixture.Equal((byte)1, buffer[0], "authenticated ACK still authorizes the successful route");
        fixture.Equal(true, closeIntent.WaitOne(0), "GUI records deliberate shutdown on successful ACK");
    }

    private static void TestRebootStaging(Fixture fixture)
    {
        foreach (var (code, kind, changed) in new[] { (3010, "msi", false), (1641, "msp", false), (3010, "msi", true) })
        {
            var root = fixture.NewRoot();
            var options = fixture.Options(root);
            Directory.CreateDirectory(options.InstallDirectory);
            Directory.CreateDirectory(options.UpdatesRoot);
            var cache = Path.Combine(root, "user." + kind);
            File.WriteAllText(cache, "verified fixture");
            var hash = InstalledRelease.HashFile(cache)!;
            var copy = Path.Combine(options.UpdatesRoot, $"miga-install-{hash}.{kind}");
            File.Copy(cache, copy);
            if (changed) File.AppendAllText(copy, "changed");
            var readyDirectory = UpdateRecoveryHost.RecoveryDirectory(options, "1.3.36").Replace("'", "''");
            var markerPath = UpdateMarkerStore.PathFor(options).Replace("'", "''");
            // The synthetic installer exits only after the host owns a wait handle.
            var fakeInstaller = $"$deadline = (Get-Date).AddSeconds(20); " +
                $"while (!(Get-ChildItem -LiteralPath '{readyDirectory}' -Filter 'recovery-*.ready' -ErrorAction SilentlyContinue)) {{ " +
                "if ((Get-Date) -ge $deadline) { exit 1603 }; Start-Sleep -Milliseconds 100 }; " +
                $"if (-not ((Get-Content -LiteralPath '{markerPath}' -Raw | ConvertFrom-Json).recovery_pid -gt 0)) {{ exit 1603 }}; " +
                $"exit {code}";
            var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(fakeInstaller));
            using var installer = Process.Start(new ProcessStartInfo(options.RecoveryHostPath,
                $"-NoProfile -NonInteractive -EncodedCommand {encodedCommand}")
            {
                UseShellExecute = false, CreateNoWindow = true
            }) ?? throw new Exception("fixture did not start");
            var marker = new UpdateMarker { From = "1.3.35", To = "1.3.36", Package = copy, PackageSha256 = hash };
            var plan = UpdateRecoveryHost.CreatePlan(options, marker, installer.Id, 1, hardenDirectory: false);
            var info = UpdateRecoveryHost.CreateStartInfo(plan);
            info.Environment["ProgramData"] = root;
            using var recovery = Process.Start(info) ?? throw new Exception("recovery did not start");
            if (!recovery.WaitForExit(30000)) throw new Exception("recovery timed out");
            if (File.Exists(plan.ErrorPath)) throw new Exception(File.ReadAllText(plan.ErrorPath));
            var state = UpdateMarkerStore.Read(options)!;
            if (!state.RecoveryComplete || !state.RebootRequired || state.InstallerExitCode != code ||
                File.Exists(copy) != changed || InstalledRelease.HashFile(cache) != hash)
                throw new Exception($"reboot staging failed {code}, changed={changed}, exit={recovery.ExitCode}");
            Console.WriteLine($"PASS recovery {code} {kind} changed={changed} user cache retained");
        }
    }

    private static void TestInstallApproval(Fixture fixture)
    {
        const string target = "1.3.36";
        var root = fixture.NewRoot();
        var options = fixture.Options(root);
        var approval = new InstallApprovalContext(42, 1, "S-1-5-21-1", "Global\\MIGAUpdate-42-current", 43);
        var marker = new UpdateMarker
        {
            Pid = approval.OwnerPid, SessionId = approval.SessionId, OperatorSid = approval.OperatorSid,
            Event = approval.EventName, To = target, RecoveryPid = approval.RecoveryPid,
            RecoveryPath = Path.Combine(root, "recovery.ps1")
        };
        void Save() => fixture.Equal(true, UpdateMarkerStore.TryWrite(options, marker, out _), "save approval marker");
        void RequireBlocked(string name) => fixture.Equal(UpdateRecovery.WaitForUpdate,
            UpdateRecovery.InstallApprovalBlockReason(options, approval, target)!, name);

        Save();
        fixture.Equal(UpdateRecovery.WaitForUpdate, UpdateRecovery.ServiceStartBlockReason(options)!, "normal preflight still blocks recovery");
        fixture.Equal(true, UpdateRecovery.InstallApprovalBlockReason(options, approval, target) == null, "late guard accepts own ready operation");
        fixture.Equal(UpdateTexts.RebootRequired, UpdateRecovery.InstallApprovalBlockReason(
            fixture.Options(root, pendingReboot: true), approval, target)!, "pending file reboot still blocks own operation");
        fixture.Equal(UpdateRecovery.WaitForUpdate, UpdateRecovery.InstallApprovalBlockReason(options, null, target)!, "missing approval context");

        marker.Event = "Global\\MIGAUpdate-42-earlier";
        Save();
        RequireBlocked("earlier event with same helper PID and target");
        fixture.Equal(UpdateRecovery.WaitForUpdate, UpdateRecovery.InstallApprovalBlockReason(options, approval, target,
            markerValidatedByHelper: true)!, "visible conflicting marker still blocks the GUI");
        marker.Event = approval.EventName;
        marker.To = "1.3.37";
        Save();
        RequireBlocked("wrong target");
        marker.To = target;
        marker.Pid++;
        Save();
        RequireBlocked("wrong owner PID");
        marker.Pid = approval.OwnerPid;
        marker.SessionId++;
        Save();
        RequireBlocked("wrong session");
        marker.SessionId = approval.SessionId;
        marker.OperatorSid = null;
        Save();
        RequireBlocked("missing operator");
        marker.OperatorSid = approval.OperatorSid;
        marker.RecoveryPid = null;
        Save();
        RequireBlocked("recovery has not recorded readiness");
        marker.RecoveryPid = approval.RecoveryPid;
        marker.RecoveryComplete = true;
        Save();
        RequireBlocked("completed recovery");
        marker.RecoveryComplete = false;
        marker.RecoveryError = "wait_failed";
        Save();
        RequireBlocked("failed recovery");
        marker.RecoveryError = null;
        marker.InstallerExitCode = 1603;
        Save();
        RequireBlocked("installer already exited");
        marker.InstallerExitCode = null;
        marker.StartedAt = DateTimeOffset.UtcNow.AddMinutes(-15);
        Save();
        RequireBlocked("stale marker");
        File.WriteAllText(UpdateMarkerStore.PathFor(options), "{");
        RequireBlocked("unreadable marker from machine context");
        UpdateMarkerStore.Delete(options);
        RequireBlocked("missing marker from machine context");
        fixture.Equal(true, UpdateRecovery.InstallApprovalBlockReason(options, approval, target,
            markerValidatedByHelper: true) == null, "unelevated GUI can rely on authenticated helper confirmation");

        using var finished = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c exit 0")
        {
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the short-lived recovery fixture.");
        fixture.Equal(true, finished.WaitForExit(5000), "short-lived recovery process terminated");
        var launch = new InstallLaunchResult(InstallLaunchOutcome.Handshake, null, null, approval.EventName, 1);
        fixture.Equal(false, (launch with
        {
            ApprovalContext = approval with { RecoveryPid = finished.Id }, RecoveryProcess = finished
        }).RecoveryHostIsRunning(),
            "recovery process that ended before acknowledgement cannot approve the install");

        var state = new TunnelServices(true, false, "Running", "NotFound");
        var dead = approval with { RecoveryPid = finished.Id };
        marker.StartedAt = DateTimeOffset.UtcNow;
        marker.RecoveryPid = dead.RecoveryPid;
        Save();
        var shutdown = new RecoveryProbeInstaller(options);
        fixture.Equal(false, shutdown.FinishGuiShutdown(launch with
        {
            ApprovalEvent = new EventWaitHandle(false, EventResetMode.ManualReset),
            ApprovalContext = dead,
            RecoveryProcess = finished,
            PreviousTunnel = state
        }, cleanExit: true, target), "recovery exited after the window guard and before GUI shutdown");
        fixture.Equal(1, shutdown.AbortCount, "shutdown without recovery aborts the waiting MSI");
        fixture.Equal(1, shutdown.RestoreCount, "shutdown without recovery restores the earlier tunnel");

        marker.Event = "Global\\MIGAUpdate-42-foreign";
        File.WriteAllText(marker.RecoveryPath!, "test script");
        using var ownProcess = StartWaitingProcess();
        using var ownRecovery = StartWaitingProcess();
        var running = approval with { RecoveryPid = ownRecovery.Id };
        marker.RecoveryPid = running.RecoveryPid;
        Save();
        try
        {
            var installer = new UpdateInstaller(options, new UpdatePreflight(options));
            installer.AbortPendingInstall(launch with
            {
                ApprovalContext = running, InstallerProcess = ownProcess, RecoveryProcess = ownRecovery,
                InstallerProcessId = ownProcess.Id
            });
            fixture.Equal(true, ownProcess.HasExited, "abort terminates only the retained installer process");
            fixture.Equal(true, ownRecovery.HasExited, "abort stops its own recovery before it can overwrite the foreign marker");
            fixture.Equal(marker.Event, UpdateMarkerStore.Read(options)?.Event, "abort preserves the foreign marker");
            fixture.Equal(true, File.Exists(marker.RecoveryPath), "abort preserves the foreign recovery script");

            marker.Event = running.EventName;
            Save();
            installer.AbortPendingInstall(launch with { ApprovalContext = running });
            fixture.Equal(true, UpdateMarkerStore.Read(options) == null, "abort removes the owned marker");
            fixture.Equal(false, File.Exists(marker.RecoveryPath), "abort removes the owned recovery script");
        }
        finally
        {
            if (!ownProcess.HasExited) ownProcess.Kill();
            if (!ownRecovery.HasExited) ownRecovery.Kill();
        }

        static Process StartWaitingProcess() => Process.Start(new ProcessStartInfo("cmd.exe", "/d /k")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Could not start the waiting process fixture.");
    }

    public static async Task RunAsync()
    {
        using var fixture = new Fixture();
        var cases = 0;
        using (var self = Process.GetCurrentProcess())
        using (var identity = WindowsIdentity.GetCurrent())
        {
            var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            try
            {
                var sid = ElevatedUpdate.OperatorSid(self);
                if (elevated || sid != identity.User?.Value)
                    throw new Exception("Primary process operator check failed");
            }
            catch (InvalidOperationException failure) when (elevated &&
                failure.Message == "Restart MIGA as a standard user.") { }
        }
        cases++;
        var testMarker = new UpdateMarker { Event = "test", SessionId = 17, Pid = 43, OperatorSid = "S-1-5-21-1" };
        if (!ElevatedUpdate.MatchesOperator(testMarker, 43, 17, "S-1-5-21-1") ||
            ElevatedUpdate.MatchesOperator(testMarker, 43, 18, "S-1-5-21-1") ||
            ElevatedUpdate.MatchesOperator(testMarker, 43, 17, "S-1-5-21-2") ||
            ElevatedUpdate.MatchesOperator(testMarker, 44, 17, "S-1-5-21-1") ||
            ElevatedUpdate.MatchesOperator(null, 43, 17, "S-1-5-21-1"))
            throw new Exception("Wrong operator, helper or session accepted");
        cases++;
        var interactive = UpdateOptions.CreateDefault();
        var machine = new UpdateOptions();
        if (!interactive.UserCache || interactive.UpdatesRoot == machine.UpdatesRoot ||
            !machine.HardenDownloadStaging || UpdateMarkerStore.PathFor(interactive) != UpdateMarkerStore.PathFor(machine))
            throw new InvalidOperationException("GUI cache must be separate and observe machine recovery");
        cases++;
        TestInstallApproval(fixture);
        cases++;
        TestElevatedWatcher(fixture);
        cases++;
        foreach (ElevatedFailureReason reason in Enum.GetValues<ElevatedFailureReason>())
        {
            var text = ElevatedUpdate.DescribeFailure(reason);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("Missing Russian description for " + reason);
        }
        fixture.Equal("Windows занята другой установкой. Установка не начата. Дождитесь завершения другой установки и повторите обновление.",
            ElevatedUpdate.DescribeFailure(ElevatedFailureReason.InstallerBusy), "elevated MSI 1618 retry instruction");
        var uacBlock = UpdateBlockInfo.UacCancelled("1.4.15", "1.4.16");
        if (uacBlock.WireCode != "uac-cancel" || !uacBlock.LogSummary.Contains("code=uac-cancel", StringComparison.Ordinal))
            throw new InvalidOperationException("UpdateBlockInfo summary formatting mismatch");
        cases++;
        // Direct recovery-script harnesses must emulate the product's system-only
        // PSModulePath even when the test runner is PowerShell 7.
        var inheritedModulePath = Environment.GetEnvironmentVariable("PSModulePath") ?? "";
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Environment.SetEnvironmentVariable("PSModulePath", string.Join(Path.PathSeparator,
            Path.Combine(system, "WindowsPowerShell", "v1.0", "Modules"),
            Path.Combine(programFiles, "WindowsPowerShell", "Modules")));

        // A valid manifest selects the full MSI for 1.3.35 -> 1.3.36.
        var candidate = fixture.Verify(fixture.Manifest());
        fixture.Equal("1.3.36", candidate.Windows.ProductVersion, "selected version");
        fixture.Equal("msi", candidate.Artifact.Kind, "artifact kind");
        fixture.Equal(42L, candidate.Payload.Sequence, "sequence");
        cases++;

        // A tampered payload with the original signature must fail verification.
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
        fixture.Expect(fixture.Manifest(windowsBlock: false, revoked: true), "UPD_REVOKED");
        fixture.Expect(fixture.Manifest(windowsBlock: false, revokedReleases: new[] { "1.3.35" },
            revocationSequence: 1), "UPD_REVOKED_INSTALLED");
        cases += 2;
        cases++;
        // Path attacks (D1): a validly signed schema-2 payload whose artifact path is unsafe
        // is rejected by the closed schema before any download or install is considered.
        var attackPayload = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(fixture.PayloadBytes())
            .Replace("\"path\":\"/update/releases/1.3.36/MIGA-1.3.36-x64.msi\"",
                "\"path\":\"/update/releases/../MIGA.msi\""));
        fixture.Expect(fixture.Envelope(attackPayload), "UPD_SCHEMA");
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

        CheckChannelState(fixture);
        cases++;

        // MSI identity is read from a real database without executing the package.
        var msi = Environment.GetEnvironmentVariable("MIGA_TEST_MSI")
                  ?? FindRepositoryFile(Path.Combine("Build", "MigaInstaller.Wix", "bin", "Release", "ru-RU", "MIGA-1.3.26-x64.msi"))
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
            "1d65d2b939f80908aa5fb3dccb1896c8e2dde909eeb3bd3a4dfce1f1f7dbb481");
        const string expected = "/i \"C:\\ProgramData\\MIGA\\updates\\1.3.36\\MIGA-1.3.36-x64.msi\" /qb REBOOT=Suppress " +
                                "/l*v \"C:\\ProgramData\\MIGA\\updates\\install-1.3.36.log\" " +
                                "MIGA_WAIT_EVENT=\"Global\\MIGAUpdate-123-abc\" MIGA_WAIT_PID=4242 " +
                                "MIGA_WAIT_START=133000000000000000 " +
                                "MIGA_SERVICE_SHA256=1d65d2b939f80908aa5fb3dccb1896c8e2dde909eeb3bd3a4dfce1f1f7dbb481 MIGA_RECOVER_SERVICE=1";
        fixture.Equal(expected, arguments, "msiexec argument line");
        if (arguments.Contains("/norestart", StringComparison.OrdinalIgnoreCase))
            throw new Exception("3010/W2: /norestart suppresses PendingFileRenameOperations");
        cases++;

        // Exit-code classification: 0/3010/1602/1603/1618.
        fixture.Equal("UPD_INSTALL_CANCELLED", UpdateInstaller.ClassifyExitCode(1602, "1.3.35").WireCode, "1602");
        fixture.Equal("UPD_INSTALL_FAILED", UpdateInstaller.ClassifyExitCode(1603, "1.3.35").WireCode, "1603");
        fixture.Equal("UPD_INSTALL_BUSY", UpdateInstaller.ClassifyExitCode(1618, "1.3.35").WireCode, "1618");
        fixture.Equal("UPD_INSTALL_NO_HANDSHAKE", UpdateInstaller.ClassifyExitCode(0, "1.3.35").WireCode, "0");
        fixture.Equal("UPD_INSTALL_REBOOT_REQUIRED", UpdateInstaller.ClassifyExitCode(3010, "1.3.35").WireCode, "3010");
        fixture.Equal("UPD_INSTALL_REBOOT_REQUIRED", UpdateInstaller.ClassifyExitCode(1641, "1.3.35").WireCode, "1641");
        cases++;

        var backupOptions = fixture.Options(fixture.NewRoot());
        using (var updater = new UpdateCoordinator(backupOptions, fixture.Store(backupOptions)))
        {
            var own = updater.BackupConfiguration("1.3.33", "1.3.34").Directory;
            var foreign = Directory.CreateDirectory(Path.Combine(backupOptions.BackupRoot, "manual")).FullName;
            var mixed = updater.BackupConfiguration("1.3.34", "1.3.35").Directory;
            File.WriteAllText(Path.Combine(mixed, "notes.txt"), "keep");
            foreach (var path in new[] { own, foreign, mixed })
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
            updater.BackupConfiguration("1.3.35", "1.3.36");
            if (Directory.Exists(own) || !Directory.Exists(foreign) || !File.Exists(Path.Combine(mixed, "notes.txt")))
                throw new Exception("backup retention must affect only updater-owned directories");
            cases++;
        }
        // A real 1602/1618/3010 early exit must leave a marker whose outcome matches the code.
        fixture.Equal(UpdateOutcomes.Cancelled, UpdateOutcomes.ForEarlyExit(1602), "1602 marker outcome");
        fixture.Equal(UpdateOutcomes.Busy, UpdateOutcomes.ForEarlyExit(1618), "1618 marker outcome");
        fixture.Equal(UpdateOutcomes.RebootRequired, UpdateOutcomes.ForEarlyExit(3010), "3010 marker outcome");
        fixture.Equal(UpdateOutcomes.Failed, UpdateOutcomes.ForEarlyExit(1603), "1603 marker outcome");
        if (!UpdateTexts.Busy.Contains("Установка не начата", StringComparison.Ordinal))
            throw new Exception("1618 text must say that the installation did not start");
        if (!UpdateTexts.Busy.Contains("Повторить обновление", StringComparison.Ordinal))
            throw new Exception("1618 text must name the retry action");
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
            AppSha256 = InstalledRelease.HashFile(appPath), WasServiceRunning = false,
            PackageSha256 = new string('c', 64), Outcome = UpdateOutcomes.Cancelled
        });
        var cancelReport = UpdateRecovery.EvaluateAndApply(cancelOptions);
        fixture.Equal(PostLaunchOutcome.Cancelled, cancelReport!.Outcome, "1602 outcome");
        fixture.Equal("Установка отменена", cancelReport.Title, "1602 title");
        if (!cancelReport.Message.Contains("1.3.35", StringComparison.Ordinal))
            throw new Exception("1602 text must mention the previous version");
        // The cancelled attempt must stay on disk: it is both the durable record and the
        // source for «Повторить обновление» (same verified package, no repeated download).
        var cancelMarker = UpdateMarkerStore.Read(cancelOptions);
        if (cancelMarker == null) throw new Exception("1602 marker was deleted");
        fixture.Equal(UpdateOutcomes.Cancelled, cancelMarker.Outcome, "1602 marker outcome");
        fixture.Equal(1602, cancelMarker.InstallerExitCode ?? -1, "1602 marker exit code");
        fixture.Equal(false, cancelMarker.RebootRequired, "1602 must not require a reboot");
        fixture.Equal(new string('c', 64), cancelMarker.PackageSha256, "1602 keeps the package hash");
        if (!UpdateMarkerStore.OffersRetry(cancelMarker, "1.3.35"))
            throw new Exception("1602 must offer a retry");
        if (UpdateMarkerStore.OffersRetry(cancelMarker, "1.3.36"))
            throw new Exception("a cancelled attempt must not offer a retry once the target is installed");
        if (!UpdateMarkerStore.RetryText(cancelMarker).Contains("Можно повторить", StringComparison.Ordinal))
            throw new Exception("1602 retry text is missing the retry hint");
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
        var rollbackMarker = UpdateMarkerStore.Read(rollbackOptions)!;
        if (!UpdateMarkerStore.OffersRetry(rollbackMarker, "1.3.35"))
            throw new Exception("a rolled-back 1603 attempt must offer a retry");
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
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var recovery = Process.Start(recoveryStart) ?? throw new Exception("recovery script did not start");
            if (!recovery.WaitForExit(30000)) throw new Exception("recovery script did not finish");
            if (recovery.ExitCode != 0)
            {
                var reason = File.Exists(rerun.ErrorPath) ? File.ReadAllText(rerun.ErrorPath) : "no recovery error file";
                throw new Exception($"recovery script exited with {recovery.ExitCode}: {reason}\n" +
                    recovery.StandardError.ReadToEnd());
            }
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
        if (!scriptState.RecoveryComplete)
            throw new Exception("recovery script did not write recovery_complete");
        if (scriptState.BootTickMs is null || scriptState.BootTimeUtc is null)
            throw new Exception("recovery script did not write boot_tick_ms/boot_time_utc");
        if (File.Exists(scriptPlan.ScriptPath))
            throw new Exception("recovery script did not remove itself");
        cases++;

        // A1: a real readiness handshake with the generated host validates the PID and
        // proves that the host itself writes the completed marker.
        var readyOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(readyOptions.InstallDirectory);
        using (var readyInstaller = Process.Start(new ProcessStartInfo
               {
                   FileName = readyOptions.RecoveryHostPath,
                   Arguments = "-NoProfile -Command \"Start-Sleep -Milliseconds 1200\"",
                   UseShellExecute = false,
                   CreateNoWindow = true
               }) ?? throw new Exception("ready installer did not start"))
        {
            var readyMarker = new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" };
            var readyResult = UpdateRecoveryHost.Start(readyOptions, readyMarker, readyInstaller.Id, 1,
                hardenDirectory: false);
            if (!readyResult.Ok)
                throw new Exception($"readiness handshake failed: {readyResult.WireCode} {readyResult.Detail}");
            readyInstaller.WaitForExit(15000);
            Thread.Sleep(1500);
        }
        var readyState = UpdateMarkerStore.Read(readyOptions);
        if (readyState == null || !readyState.RecoveryComplete ||
            readyState.InstallerExitCode != 0 || readyState.BootTickMs is null)
            throw new Exception("recovery host did not complete its marker after readiness");
        UpdateRecoveryHost.Cleanup(readyOptions, readyState);
        cases++;

        // R5: a PowerShell 7 parent can leak PS7 module paths. The 5.1 child must get
        // system-only PSModulePath, and a real readiness handshake must still run
        // Get-FileHash and prove the script hash.
        var originalModulePath = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            Environment.SetEnvironmentVariable("COR_ENABLE_PROFILING", "1");
            Environment.SetEnvironmentVariable("COMPLUS_ReadyToRun", "0");
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", "1");            Environment.SetEnvironmentVariable("PSModulePath",
                @"C:\Program Files\PowerShell\7\Modules;C:\Users\Public\Documents\PowerShell\Modules");
            var childStart = UpdateRecoveryHost.CreateStartInfo(plan);
            foreach (var dangerous in new[] { "COR_ENABLE_PROFILING", "COMPLUS_ReadyToRun", "DOTNET_EnableDiagnostics" })
                if (childStart.Environment.ContainsKey(dangerous))
                    throw new Exception("recovery child inherited " + dangerous);            var childModulePath = childStart.Environment["PSModulePath"] ?? "";
            if (childModulePath.Contains(@"PowerShell\7", StringComparison.OrdinalIgnoreCase) ||
                childModulePath.Contains(@"Documents\PowerShell", StringComparison.OrdinalIgnoreCase) ||
                !childModulePath.Contains(@"WindowsPowerShell\v1.0\Modules", StringComparison.OrdinalIgnoreCase))
                throw new Exception("unsafe PSModulePath was passed to the 5.1 recovery host: " + childModulePath);
            var safeOptions = fixture.Options(fixture.NewRoot());
            Directory.CreateDirectory(safeOptions.InstallDirectory);
            using (var safeInstaller = Process.Start(new ProcessStartInfo
                   {
                       FileName = safeOptions.RecoveryHostPath,
                       Arguments = "-NoProfile -Command \"Start-Sleep -Milliseconds 1200\"",
                       UseShellExecute = false,
                       CreateNoWindow = true
                   }) ?? throw new Exception("PS7-polluted readiness installer did not start"))
            {
                var safeMarker = new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" };
                var safeResult = UpdateRecoveryHost.Start(safeOptions, safeMarker, safeInstaller.Id, 1,
                    hardenDirectory: false);
                if (!safeResult.Ok)
                    throw new Exception($"readiness failed with polluted PSModulePath: {safeResult.WireCode} {safeResult.Detail}");
                safeInstaller.WaitForExit(15000);
                Thread.Sleep(800);
            }
            var safeState = UpdateMarkerStore.Read(safeOptions);
            if (safeState == null || safeState.BootTickMs is null)
                throw new Exception("polluted-PSModulePath recovery did not complete its marker");
            UpdateRecoveryHost.Cleanup(safeOptions, safeState);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COR_ENABLE_PROFILING", null);
            Environment.SetEnvironmentVariable("COMPLUS_ReadyToRun", null);
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", null);
            Environment.SetEnvironmentVariable("PSModulePath", originalModulePath);
        }
        cases++;

        // R5: changing the script after CreatePlan must fail the SHA-256 self-check and
        // must not be accepted as readiness.
        var tamperOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(tamperOptions.InstallDirectory);
        UpdateRecoveryHost.ProcessStartOverride = info =>
        {
            const string fileSwitch = "-File \"";
            var scriptStart = info.Arguments.IndexOf(fileSwitch, StringComparison.Ordinal) + fileSwitch.Length;
            var scriptEnd = info.Arguments.IndexOf('"', scriptStart);
            var scriptPath = info.Arguments[scriptStart..scriptEnd];
            File.AppendAllText(scriptPath, "\n# tampered after plan");
            return Process.Start(info);
        };
        try
        {
            var tamperResult = UpdateRecoveryHost.Start(tamperOptions,
                new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" }, 1234, 1,
                hardenDirectory: false);
            if (tamperResult.Ok || tamperResult.WireCode != "UPD_RECOVERY_PREPARE")
                throw new Exception($"tampered recovery script was accepted: {tamperResult.WireCode}");
        }
        finally
        {
            UpdateRecoveryHost.ProcessStartOverride = null;
        }
        cases++;

        // A2: a wait-handle failure after readiness is a failure, not a service start.
        var waitFailureOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36");
        Directory.CreateDirectory(waitFailureOptions.InstallDirectory);
        UpdateMarkerStore.Write(waitFailureOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36",
            RecoveryPath = Path.Combine(waitFailureOptions.RecoveryRoot, "1.3.36", "recover.ps1"),
            RecoveryComplete = false, RecoveryError = "wait_failed", StartedAt = DateTimeOffset.UtcNow,
            WasServiceRunning = true
        });
        var waitFailure = UpdateRecovery.EvaluateAndApply(waitFailureOptions);
        fixture.Equal(PostLaunchOutcome.Failed, waitFailure!.Outcome, "wait failure outcome");
        fixture.Equal(UpdateTexts.RecoveryResultFailed, waitFailure.Message, "wait failure text");
        cases++;

        // A2: the recovery script really creates the marker consumed by post-check for
        // 3010 (exit code, reboot flag and a PS 5.1-compatible boot tick).
        var script3010Options = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(script3010Options.InstallDirectory);
        var script3010Marker = new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" };
        var script3010Plan = UpdateRecoveryHost.CreatePlan(script3010Options, script3010Marker, 1234, 1,
            hardenDirectory: false);
        using (var installer3010 = Process.Start(new ProcessStartInfo
               {
                   FileName = script3010Options.RecoveryHostPath,
                   Arguments = "-NoProfile -Command \"exit 3010\"",
                   UseShellExecute = false,
                   CreateNoWindow = true
               }) ?? throw new Exception("3010 installer did not start"))
        {
            var rerun3010 = UpdateRecoveryHost.CreatePlan(script3010Options,
                new UpdateMarker { Stage = "launched", From = "1.3.35", To = "1.3.36" },
                installer3010.Id, 1, hardenDirectory: false);
            using var recovery3010 = Process.Start(new ProcessStartInfo
            {
                FileName = rerun3010.HostPath,
                Arguments = rerun3010.Arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new Exception("3010 recovery did not start");
            if (!recovery3010.WaitForExit(30000)) throw new Exception("3010 recovery did not finish");
        }
        var state3010 = UpdateMarkerStore.Read(script3010Options)!;
        fixture.Equal(3010, state3010.InstallerExitCode ?? -1, "script 3010 exit code");
        fixture.Equal(true, state3010.RebootRequired, "script 3010 reboot flag");
        if (state3010.BootTickMs is null)
            throw new Exception("script 3010 did not write boot_tick_ms");
        var afterScriptOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36",
            currentTick: 1);
        Directory.CreateDirectory(afterScriptOptions.InstallDirectory);
        state3010.BootTickMs = 100000;
        UpdateMarkerStore.Write(afterScriptOptions, state3010);
        var afterScriptReport = UpdateRecovery.EvaluateAndApply(afterScriptOptions);
        fixture.Equal(PostLaunchOutcome.Success, afterScriptReport!.Outcome,
            "script-created 3010 marker after reboot");
        cases++;

        // A1: preparation, missing PID, access and readiness timeout are distinguishable.
        var prepOptions = fixture.Options(fixture.NewRoot(),
            recoveryHostPath: Path.Combine(fixture.NewRoot(), "missing-recovery-host.exe"));
        var prepResult = UpdateRecoveryHost.Start(prepOptions, new UpdateMarker { To = "1.3.36" }, 1, 1,
            hardenDirectory: false);
        fixture.Equal("UPD_RECOVERY_PREPARE", prepResult.WireCode, "recovery preparation code");
        fixture.Equal("UPD_RECOVERY_ACCESS", UpdateRecoveryHost.MapErrorCode("access_denied"),
            "recovery access code");
        fixture.Equal(UpdateTexts.RecoveryAccess, UpdateRecoveryHost.UserTextFor("UPD_RECOVERY_ACCESS"),
            "recovery access text");
        cases++;

        var pidOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(pidOptions.InstallDirectory);
        var pidResult = UpdateRecoveryHost.Start(pidOptions, new UpdateMarker { To = "1.3.36" }, 999999, 1,
            hardenDirectory: false);
        fixture.Equal("UPD_RECOVERY_PID", pidResult.WireCode, "recovery missing pid code");
        cases++;

        var timeoutOptions = fixture.Options(fixture.NewRoot(), recoveryReadyTimeout: TimeSpan.FromMilliseconds(300));
        Directory.CreateDirectory(timeoutOptions.InstallDirectory);
        UpdateRecoveryHost.ProcessStartOverride = _ => Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 5 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        try
        {
            var timeoutResult = UpdateRecoveryHost.Start(timeoutOptions, new UpdateMarker { To = "1.3.36" }, 1, 1,
                hardenDirectory: false);
            fixture.Equal("UPD_RECOVERY_READY_TIMEOUT", timeoutResult.WireCode, "recovery readiness timeout code");
        }
        finally { UpdateRecoveryHost.ProcessStartOverride = null; }
        cases++;

        var delayedReady = StartWithSimulatedReadiness(fixture, TimeSpan.FromMilliseconds(4200));
        fixture.Equal(true, delayedReady.Ok, "valid readiness after a slow process launch");
        cases++;

        var lateReady = StartWithSimulatedReadiness(fixture, TimeSpan.FromMilliseconds(450),
            timeout: TimeSpan.FromMilliseconds(300));
        fixture.Equal("UPD_RECOVERY_READY_TIMEOUT", lateReady.WireCode,
            "the deadline includes process launch even if readiness then exists");
        cases++;

        var mismatchedReady = StartWithSimulatedReadiness(fixture, TimeSpan.Zero, installerPidInReadiness: 1235);
        fixture.Equal("UPD_RECOVERY_PREPARE", mismatchedReady.WireCode, "readiness for another installer is rejected");
        cases++;

        // A6: the CA relaunch may evaluate the marker before recovery completes. It must
        // not declare success, start the service or delete the marker.
        var pendingOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(pendingOptions.InstallDirectory);
        UpdateMarkerStore.Write(pendingOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36",
            RecoveryPath = Path.Combine(pendingOptions.RecoveryRoot, "1.3.36", "recover.ps1"),
            RecoveryComplete = false, StartedAt = DateTimeOffset.UtcNow, WasServiceRunning = false
        });
        if (UpdateRecovery.EvaluateAndApply(pendingOptions) != null)
            throw new Exception("success was declared before recovery completed");
        if (UpdateMarkerStore.Read(pendingOptions) == null)
            throw new Exception("pending recovery marker was deleted");
        if (UpdateMarkerStore.OffersRetry(UpdateMarkerStore.Read(pendingOptions), "1.3.35"))
            throw new Exception("a pending recovery must not offer a retry");
        cases++;

        // A5: 3010 before reboot requires reboot; after a confirmed reboot the saved
        // 3010 must not require it again. Detection uses the 32-bit tick counter.
        var rebootOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36",
            currentTick: 200000);
        Directory.CreateDirectory(rebootOptions.InstallDirectory);
        UpdateMarkerStore.Write(rebootOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 3010,
            BootTickMs = 100000, RebootRequired = true, RecoveryComplete = true, WasServiceRunning = false
        });
        var beforeReboot = UpdateRecovery.EvaluateAndApply(rebootOptions);
        fixture.Equal(PostLaunchOutcome.RebootRequired, beforeReboot!.Outcome, "3010 before reboot");
        var rebootMarker = UpdateMarkerStore.Read(rebootOptions)!;
        fixture.Equal(UpdateOutcomes.RebootRequired, rebootMarker.Outcome, "3010 marker outcome");
        fixture.Equal(true, rebootMarker.RebootRequired, "3010 marker must set reboot_required");
        fixture.Equal(UpdateTexts.RebootRequired, UpdateRecovery.ServiceStartBlockReason(rebootOptions)!,
            "3010 blocks a manual service start");
        if (UpdateMarkerStore.OffersRetry(rebootMarker, "1.3.35"))
            throw new Exception("a reboot-required attempt must not offer a retry");
        cases++;

        // An out-of-band MSI upgrade supersedes a finished attempt without modifying support history.
        var supersededOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.40");
        var superseded = new UpdateMarker
        {
            Stage = "launched", From = "1.3.36", To = "1.3.37", InstallerExitCode = 3010,
            Outcome = UpdateOutcomes.Failed, RebootRequired = true, RecoveryComplete = true,
            ReportedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow
        };
        UpdateMarkerStore.Write(supersededOptions, superseded);
        var history = File.ReadAllText(UpdateMarkerStore.PathFor(supersededOptions));
        fixture.Equal(false, UpdateMarkerStore.OffersRetry(superseded, "1.3.40"), "old package cannot be retried after a newer MSI");
        fixture.Equal(false, UpdateMarkerStore.RebootPending(supersededOptions, superseded, "1.3.40"), "the old 3010 does not appear in D5");
        fixture.Equal(true, UpdateRecovery.ServiceStartBlockReason(supersededOptions) == null, "obsolete 3010 cannot block the new service");
        fixture.Equal(true, UpdateRecovery.EvaluateAndApply(supersededOptions) == null &&
            File.ReadAllText(UpdateMarkerStore.PathFor(supersededOptions)) == history,
            "superseded support history is preserved");
        fixture.Equal(true, UpdateMarkerStore.OffersRetry(superseded, "1.3.36"), "actual rollback still offers retry");
        cases++;

        // The 3010 round evidence showed outcome=reboot-required with installer_exit_code=0
        // and reboot_required=false. A pending reboot found by the post-launch check must be
        // written into the marker instead of contradicting it.
        var pendingReportOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36",
            pendingReboot: true);
        Directory.CreateDirectory(pendingReportOptions.InstallDirectory);
        UpdateMarkerStore.Write(pendingReportOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 0,
            AppSha256 = InstalledRelease.HashFile(appPath), RecoveryComplete = true, WasServiceRunning = false
        });
        var pendingReport = UpdateRecovery.EvaluateAndApply(pendingReportOptions);
        fixture.Equal(PostLaunchOutcome.RebootRequired, pendingReport!.Outcome, "pending reboot outcome");
        var pendingMarker = UpdateMarkerStore.Read(pendingReportOptions)!;
        fixture.Equal(UpdateOutcomes.RebootRequired, pendingMarker.Outcome, "pending reboot outcome string");
        fixture.Equal(true, pendingMarker.RebootRequired, "pending reboot must set reboot_required");
        // Same case: the 3010 classification and its marker consistency are one contract.

        var afterRebootOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36",
            currentTick: 1000);
        Directory.CreateDirectory(afterRebootOptions.InstallDirectory);
        UpdateMarkerStore.Write(afterRebootOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 3010,
            BootTickMs = 100000, RebootRequired = true, RecoveryComplete = true, WasServiceRunning = false
        });
        var afterReboot = UpdateRecovery.EvaluateAndApply(afterRebootOptions);
        fixture.Equal(PostLaunchOutcome.Success, afterReboot!.Outcome, "3010 after reboot");
        if (UpdateRecovery.ServiceStartBlockReason(afterRebootOptions) != null)
            throw new Exception("a completed reboot still blocks manual service start");
        cases++;

        var oldBoot = DateTimeOffset.UtcNow.AddMinutes(-5);
        var partialOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36",
            currentTick: 200000, currentBoot: oldBoot.AddSeconds(20));
        Directory.CreateDirectory(partialOptions.InstallDirectory);
        UpdateMarkerStore.Write(partialOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 3010,
            BootTickMs = 100000, BootTimeUtc = oldBoot, RebootRequired = true, RecoveryComplete = true,
            AppSha256 = new string('a', 64), WindivertSha256 = new string('b', 64),
        });
        var partial = UpdateRecovery.EvaluateAndApply(partialOptions)!;
        fixture.Equal(PostLaunchOutcome.Failed, partial.Outcome, "post-reboot mismatched files need repair");
        fixture.Equal(UpdateTexts.FilesMismatch, partial.Message, "partial update repair text");
        fixture.Equal(false, UpdateMarkerStore.Read(partialOptions)!.RebootRequired, "partial update must not re-arm reboot");
        cases++;

        // A3: a missing service after install is a distinct failure, not a silent stop.
        var missingServiceOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.36");
        Directory.CreateDirectory(missingServiceOptions.InstallDirectory);
        UpdateMarkerStore.Write(missingServiceOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 1603,
            ServiceMissing = true, RecoveryComplete = true, WasServiceRunning = false
        });
        var missingService = UpdateRecovery.EvaluateAndApply(missingServiceOptions);
        fixture.Equal(PostLaunchOutcome.Failed, missingService!.Outcome, "service missing outcome");
        fixture.Equal(UpdateTexts.ServiceMissing, missingService.Message, "service missing text");
        cases++;

        var failedRollbackOptions = fixture.Options(fixture.NewRoot(), installedVersion: "1.3.35");
        Directory.CreateDirectory(failedRollbackOptions.InstallDirectory);
        UpdateMarkerStore.Write(failedRollbackOptions, new UpdateMarker
        {
            Stage = "launched", From = "1.3.35", To = "1.3.36", InstallerExitCode = 1602,
            ServiceMissing = true, RecoveryComplete = true, WasServiceRunning = true,
        });
        var failedRollback = UpdateRecovery.EvaluateAndApply(failedRollbackOptions)!;
        fixture.Equal(PostLaunchOutcome.Failed, failedRollback.Outcome, "cancelled update with missing old service");
        fixture.Equal(UpdateTexts.ServiceMissing, failedRollback.Message, "failed rollback text");
        fixture.Equal(1602, UpdateMarkerStore.Read(failedRollbackOptions)!.InstallerExitCode!.Value,
            "failed rollback keeps native installer result");
        cases++;

        // A3/A7: Win32 1060/1072 means the service is absent (not a stop error), while
        // access denied must abort the installation before Launch.
        if (UpdateInstaller.IsMissingServiceError(new InvalidOperationException()) ||
            !UpdateInstaller.IsMissingServiceError(new InvalidOperationException("fixture", new System.ComponentModel.Win32Exception(1060))) ||
            !UpdateInstaller.IsMissingServiceError(new System.ComponentModel.Win32Exception(1060)) ||
            !UpdateInstaller.IsMissingServiceError(new System.ComponentModel.Win32Exception(1072)) ||
            UpdateInstaller.IsMissingServiceError(new System.ComponentModel.Win32Exception(5)))
            throw new Exception("missing-service classification is wrong");
        var stopProbeOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(stopProbeOptions.InstallDirectory);
        var stopCandidate = fixture.Verify(fixture.Manifest(), stopProbeOptions);
        var stopPackage = new DownloadedPackage(Path.Combine(stopProbeOptions.UpdatesRoot, "fake.msi"), "msi",
            "1.3.36", 1, new string('a', 64));
        var stopProbe = new RecoveryProbeInstaller(stopProbeOptions) { ThrowOnStop = true };
        var stopResult = stopProbe.Install(stopPackage, stopCandidate, fixture.Installed(stopProbeOptions));
        fixture.Equal("UPD_SERVICE", stopResult.Failure?.WireCode, "stop error aborts the installation");
        fixture.Equal(1, stopProbe.LaunchCalls, "the waiting installer was launched before the stop");
        fixture.Equal(1, stopProbe.AbortCount, "stop error aborts the installer while it is still waiting");
        cases++;

        // A launch error happens before stopping the tunnel and releases the app file.
        var probeOptions = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(probeOptions.InstallDirectory);
        var probeApp = Path.Combine(probeOptions.InstallDirectory, "MIGA.exe");
        File.WriteAllText(probeApp, "old-gui");
        var probeCandidate = fixture.Verify(fixture.Manifest(), probeOptions);
        var dummyPackage = new DownloadedPackage(Path.Combine(probeOptions.UpdatesRoot, "fake.msi"), "msi",
            "1.3.36", 1, new string('a', 64));
        var throwingProbe = new RecoveryProbeInstaller(probeOptions) { ThrowOnLaunch = true };
        var throwingResult = throwingProbe.Install(dummyPackage, probeCandidate,
            fixture.Installed(probeOptions));
        fixture.Equal(InstallLaunchOutcome.LaunchFailed, throwingResult.Outcome, "throw during launch outcome");
        fixture.Equal(0, throwingProbe.RestoreCount, "a launch error did not stop the service");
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
        fixture.Equal(0, rollbackProbe.RestoreCount, "1603 before the handshake leaves the service untouched");

        CheckInstallerHandshake(fixture);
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

        // ACL R3: Users ReadAndExecute must pass; concrete write/delete/ACL/owner bits
        // must block. FullControl/Modify may not be used as masks (they contain read bits).
        fixture.Equal(false, FileUpdateStateStore.TrustedDirectory.GrantsUntrustedWrite(
            FileSystemRights.ReadAndExecute), "ReadAndExecute must pass the ACL mask");
        fixture.Equal(false, FileUpdateStateStore.TrustedDirectory.GrantsUntrustedWrite(
            FileSystemRights.Read), "Read must pass the ACL mask");
        foreach (var dangerous in new[]
                 {
                     FileSystemRights.WriteData,
                     FileSystemRights.AppendData,
                     FileSystemRights.WriteExtendedAttributes,
                     FileSystemRights.WriteAttributes,
                     FileSystemRights.DeleteSubdirectoriesAndFiles,
                     FileSystemRights.Delete,
                     FileSystemRights.ChangePermissions,
                     FileSystemRights.TakeOwnership,
                     FileSystemRights.Write,
                     FileSystemRights.Modify,
                     FileSystemRights.FullControl
                 })
        {
            if (!FileUpdateStateStore.TrustedDirectory.GrantsUntrustedWrite(dangerous))
                throw new Exception($"ACL mask accepted write rights {dangerous}");
        }
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var readSecurity = new DirectorySecurity();
        readSecurity.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        if (FileUpdateStateStore.TrustedDirectory.FindUntrustedWriter(readSecurity) != null)
            throw new Exception("Users ReadAndExecute was falsely treated as write");
        var writeSecurity = new DirectorySecurity();
        writeSecurity.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.WriteData,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        var writer = FileUpdateStateStore.TrustedDirectory.FindUntrustedWriter(writeSecurity);
        if (writer == null || !writer.Equals(usersSid))
            throw new Exception("Users WriteData was not rejected by the ACL rule");
        cases++;

        // Russian text smoke checks.
        if (!UpdateTexts.InstalledVersion("1.3.35").Contains("1.3.35", StringComparison.Ordinal) ||
            UpdateTexts.Authenticity.Length == 0 || UpdateTexts.Busy.Length == 0)
            throw new Exception("update texts are inconsistent");
        cases++;

        cases += DownloaderTestsAsync(fixture).GetAwaiter().GetResult();
        cases += Miga1SourceTests(fixture);
        cases += NotificationTestsAsync(fixture).GetAwaiter().GetResult();
        Console.WriteLine($"Updater core: {cases} cases passed (manifest, policy, state, MSI identity, args, marker, " +
                          "recovery, preflight, v2 source/scheduler, in-app update offer/reminder)");
        return;
    }

    /// <summary>
    /// MIGA-1 additions: origin validation, source priority (choice &gt; seed &gt; official),
    /// display-only last-check, 24 h scheduler, UPD_NO_MANIFEST / UPD_SOURCE_UNREACHABLE.
    /// </summary>
    private static int Miga1SourceTests(Fixture fixture)
    {
        var cases = 0;
        void Check(bool condition, string what)
        {
            if (!condition) throw new Exception(what);
        }

        // ---- origin validation (DESIGNER §6.3) -------------------------------------
        Check(UpdateOrigin.TryNormalize("https://vps.example.com", out var normalized, out _) &&
              normalized == "https://vps.example.com", "valid origin");
        Check(UpdateOrigin.TryNormalize("HTTPS://VPS.Example.COM./", out normalized, out _) &&
              normalized == "https://vps.example.com", "origin is lower-cased and de-dotted");
        Check(UpdateOrigin.TryNormalize("https://203.0.113.10", out _, out _), "public IP origin is allowed");
        foreach (var bad in new[]
                 {
                     "", "ftp://vps.example.com", "http://vps.example.com", "vps.example.com",
                     "https://user:pass@vps.example.com", "https://vps.example.com/update",
                     "https://vps.example.com?x=1", "https://vps.example.com#frag",
                     "https://vps.example.com:8443", "https://localhost", "https://127.0.0.1",
                     "https://10.0.0.5", "https://192.168.1.5", "https://169.254.1.1",
                     "https://[::1]", "https://intranet", "https://printer.local"
                 })
            Check(!UpdateOrigin.TryNormalize(bad, out _, out _), $"origin must be rejected: '{bad}'");
        cases++;

        // ---- priority: choice > seed > official ------------------------------------
        var options = fixture.Options(fixture.NewRoot());
        var seedOnly = new InMemoryUpdateSourceStore(seedOrigin: "https://site-a.example");
        var resolved = UpdateSourceResolver.Resolve(seedOnly, options);
        Check(resolved.Kind == UpdateSourceKind.Site && resolved.Priority == UpdateSourcePriority.Seed &&
              resolved.Origin == "https://site-a.example", "seed is used without a saved choice");
        Check(resolved.ManifestUri.ToString() == "https://site-a.example/update/qa/v2/manifest.json",
            "manifest path is fixed per channel");
        foreach (var channel in new[] { "stable", "qa" })
        {
            var configured = fixture.Options(fixture.NewRoot(), channel: channel);
            var official = UpdateSourceResolver.Resolve(new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), configured);
            var mirror = UpdateSourceResolver.Resolve(seedOnly, configured);
            var path = $"/update/{channel}/v2/manifest.json";
            Check(official.ManifestUri.ToString() == configured.OfficialOrigin + path &&
                  mirror.ManifestUri.ToString() == "https://site-a.example" + path,
                  $"official and seeded sources must stay on {channel}");
        }

        var withChoice = new InMemoryUpdateSourceStore(selectionOrigin: "https://site-b.example",
            seedOrigin: "https://site-a.example");
        resolved = UpdateSourceResolver.Resolve(withChoice, options);
        Check(resolved.Origin == "https://site-b.example" && resolved.Priority == UpdateSourcePriority.Selected,
            "saved choice beats the installer seed");

        withChoice.SaveOfficial();
        resolved = UpdateSourceResolver.Resolve(withChoice, options);
        Check(resolved.Kind == UpdateSourceKind.Official && resolved.Priority == UpdateSourcePriority.Selected &&
              resolved.Origin == options.OfficialOrigin,
            "«Вернуть официальный» is an explicit choice and the seed does not come back");
        cases++;

        // An invalid seed is ignored (never blocks or redirects silently to a bad origin).
        var invalidSeed = new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false);
        // Saving through the store validates input, so the invalid value is injected directly.
        var seedProperty = typeof(InMemoryUpdateSourceStore).GetField("seed",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        seedProperty.SetValue(invalidSeed, new UpdateSourceChoice(UpdateSourceKind.Site, null, DateTimeOffset.UtcNow));
        resolved = UpdateSourceResolver.Resolve(invalidSeed, options);
        Check(resolved.Kind == UpdateSourceKind.Official, "an invalid seed falls back to the official origin");
        cases++;

        // ---- last-check is display-only and the 24 h schedule follows it -------------
        var root = fixture.NewRoot();
        var lastCheck = new UpdateLastCheckStore(Path.Combine(root, "last-check.json"));
        Check(lastCheck.Read() == null, "last-check starts empty");
        var stored = new UpdateLastCheck(Now, UpdateLastCheck.OutcomeFailed, "UPD_NO_MANIFEST", "1.3.36",
            "https://site-a.example", "qa");
        lastCheck.Record(stored);
        var read = lastCheck.Read();
        Check(read != null && read.WireCode == "UPD_NO_MANIFEST" && read.Origin == "https://site-a.example",
            "last-check roundtrip");
        cases++;

        var clockNow = Now;
        var freshPlanner = new UpdateAutoCheckPlanner();
        Check(freshPlanner.IsDue(clockNow), "no last-check at all: the startup check is due");
        lastCheck.Record(stored with { CheckedAt = Now.AddHours(-1) });
        Check(new UpdateAutoCheckPlanner().IsDue(clockNow),
            "MIGA-22 B4: fresh last-check stores only a status; startup verifies metadata again");
        lastCheck.Record(stored with { CheckedAt = Now.AddHours(-25) });
        var schedule = new UpdateAutoCheckPlanner();
        Check(schedule.IsDue(clockNow), "a check older than 24 h is due at startup");
        schedule.Observe(new UpdateCheckResult(UpdateCheckStatus.UpToDate, new InstalledProduct("1.3.35", null, "test"),
            null, null), clockNow);
        Check(!schedule.IsDue(clockNow), "after a successful check the next automatic check is 24 h later");
        clockNow = Now.AddHours(23);
        Check(!schedule.IsDue(clockNow), "23 h after the attempt the check is not due");
        clockNow = Now.AddHours(24).AddMinutes(1);
        Check(schedule.IsDue(clockNow), "24 h after the attempt the check is due again");
        schedule.Observe(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, new InstalledProduct("1.3.35", null, "test"),
            fixture.Verify(fixture.Manifest()), null), clockNow);
        Check(!schedule.IsDue(clockNow), "a completed manual check resets the 24 h timer");
        cases++;

        // The display-only file never votes on trust: deleting it cannot change the sequence.
        File.Delete(lastCheck.FilePath);
        Check(lastCheck.Read() == null, "last-check can be deleted without side effects");
        cases++;

        // ---- transport errors: 404/410 is UPD_NO_MANIFEST, no answer is unreachable ----
        var manifestRoot = fixture.NewRoot();
        var transportOptions = fixture.Options(manifestRoot);
        var origin = transportOptions.OfficialOrigin;
        var manifestUri = new Uri(origin + "/update/qa/v2/manifest.json");
        using (var notFound = new HttpClient(new StatusHandler(HttpStatusCode.NotFound)))
        {
            var fetcher = new ManifestFetcher(transportOptions, notFound);
            try
            {
                _ = fetcher.FetchAsync(manifestUri, origin, CancellationToken.None).GetAwaiter().GetResult();
                throw new Exception("404 was accepted as a manifest");
            }
            catch (UpdateFailure failure) when (failure.WireCode == "UPD_NO_MANIFEST") { }
        }
        using (var gone = new HttpClient(new StatusHandler(HttpStatusCode.Gone)))
        {
            var fetcher = new ManifestFetcher(transportOptions, gone);
            try
            {
                _ = fetcher.FetchAsync(manifestUri, origin, CancellationToken.None).GetAwaiter().GetResult();
                throw new Exception("410 was accepted as a manifest");
            }
            catch (UpdateFailure failure) when (failure.WireCode == "UPD_NO_MANIFEST") { }
        }
        using (var unreachable = new HttpClient(new ThrowingHandler()))
        {
            var fetcher = new ManifestFetcher(transportOptions, unreachable);
            try
            {
                _ = fetcher.FetchAsync(manifestUri, origin, CancellationToken.None).GetAwaiter().GetResult();
                throw new Exception("connection failure was accepted as a manifest");
            }
            catch (UpdateFailure failure) when (failure.WireCode == "UPD_SOURCE_UNREACHABLE") { }
        }
        cases++;

        using (var overloaded = new HttpClient(new StatusHandler(HttpStatusCode.ServiceUnavailable)))
        {
            var chooser = new UpdateSource(UpdateSourceKind.Site, origin, UpdateSourcePriority.Selected, "qa");
            var fetcher = new ManifestFetcher(transportOptions, overloaded);
            UpdateFailure? unavailable = null;
            try { _ = fetcher.FetchAsync(manifestUri, origin, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (UpdateFailure failure) { unavailable = failure; }
            Check(unavailable is { WireCode: "UPD_SOURCE_UNREACHABLE", HttpStatus: 503 },
                "503 transport keeps the existing wire code");
            var store = UpdateLastCheckStore.Create(transportOptions);
            store.RecordResult(new UpdateCheckResult(UpdateCheckStatus.Failed, InstalledRelease.Read(transportOptions), null, unavailable), chooser);
            var reopened = UpdateLastCheckStore.Create(transportOptions).Read();
            Check(reopened?.IsSourceBusy(chooser) == true && chooser.ManifestUri == manifestUri,
                "reopening restores overload on the same v2 origin");
            Check(reopened?.IsSourceBusy(chooser with { Origin = "https://elsewhere.example" }) == false,
                "an explicitly changed source does not inherit the overload");
            Check((reopened! with { HttpStatus = null }).IsSourceBusy(chooser) == false,
                "older unreachable records do not imply 503");
        }
        cases++;

        // The artifact origin is re-checked against the manifest origin, not a fixed allowlist.
        fixture.Expect(fixture.Envelope(Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(fixture.PayloadBytes())
                .Replace("\"path\":\"/update/releases/1.3.36/MIGA-1.3.36-x64.msi\"",
                    "\"path\":\"/update/releases//MIGA-1.3.36-x64.msi\""))), "UPD_SCHEMA");
        var candidate = fixture.Verify(fixture.Manifest());
        Check(candidate.Artifact.Url.StartsWith(origin + "/update/releases/", StringComparison.Ordinal),
            "artifact URL is resolved on the configured source origin");
        cases++;


        // ---- B7: auto-adoption keeps the owner site across an MSI upgrade ----------------
        // A personalized first-install MSI writes the seed; a later shared MSI removes that
        // seed component during the major upgrade. Adopting the seed as an explicit choice on
        // first use keeps the owner site (no silent fallback to the official channel).
        var adoptRoot = @"SOFTWARE\\MIGA\\Tests\\" + Guid.NewGuid().ToString("N");
        var adoptSelection = adoptRoot + @"\\UpdateSource";
        var adoptSeed = adoptRoot + @"\\UpdateSourceSeed";
        try
        {
            var adoptOptions = fixture.Options(fixture.NewRoot());
            void WriteSeed()
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
                using var seedKey = baseKey.CreateSubKey(adoptSeed, writable: true);
                seedKey.SetValue("Kind", "site", RegistryValueKind.String);
                seedKey.SetValue("Origin", "https://vps.example.com", RegistryValueKind.String);
                seedKey.SetValue("Source", "installer", RegistryValueKind.String);
            }
            WriteSeed();
            var adoptStore = new RegistryUpdateSourceStore(adoptSelection, adoptSeed, RegistryHive.CurrentUser);
            var adoptCoordinator = new UpdateCoordinator(adoptOptions, fixture.Store(adoptOptions),
                sourceStore: adoptStore, lastCheck: new UpdateLastCheckStore(Path.Combine(adoptOptions.UpdatesRoot, "last-check.json")));
            Check(adoptCoordinator.CurrentSource.Kind == UpdateSourceKind.Site &&
                  adoptCoordinator.CurrentSource.Priority == UpdateSourcePriority.Seed,
                "before adoption the source is the installer seed");
            var adoptedChoice = adoptStore.ReadSelection();
            Check(adoptedChoice is { Kind: UpdateSourceKind.Site, Origin: "https://vps.example.com" } &&
                  adoptedChoice.Source == "installer-adopted",
                "B7: the seed is persisted as an adopted choice on first use");
            // Simulate the major MSI upgrade: the seed component is removed by REP.
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
                baseKey.DeleteSubKeyTree(adoptSeed, throwOnMissingSubKey: false);
            var afterUpgrade = UpdateSourceResolver.Resolve(
                new RegistryUpdateSourceStore(adoptSelection, adoptSeed, RegistryHive.CurrentUser), adoptOptions);
            Check(afterUpgrade.Kind == UpdateSourceKind.Site && afterUpgrade.Origin == "https://vps.example.com" &&
                  afterUpgrade.Priority == UpdateSourcePriority.Seed,
                "B7: after the seed is removed by an upgrade the saved source is still the owner site");
            Check(afterUpgrade.KindText == UpdateTexts.SourceKindSeed,
                "an adopted source keeps the installer-seed user text");
            cases++;

            // An explicit user choice is never overwritten by adoption.
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
            using (var choiceKey = baseKey.CreateSubKey(adoptSelection, writable: true))
            {
                choiceKey.SetValue("Kind", "official", RegistryValueKind.String);
                choiceKey.SetValue("Source", "user", RegistryValueKind.String);
            }
            WriteSeed();
            var explicitStore = new RegistryUpdateSourceStore(adoptSelection, adoptSeed, RegistryHive.CurrentUser);
            _ = new UpdateCoordinator(adoptOptions, fixture.Store(adoptOptions), sourceStore: explicitStore,
                lastCheck: new UpdateLastCheckStore(Path.Combine(adoptOptions.UpdatesRoot, "last-check.json")));
            Check(explicitStore.ReadSelection() is { Kind: UpdateSourceKind.Official },
                "B7: adoption never overrides an explicit official choice");
            cases++;
        }
        finally
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
                baseKey.DeleteSubKeyTree(adoptRoot, throwOnMissingSubKey: false);
            }
            catch (Exception) { }
        }

        // Simulate both hives in isolated HKCU keys. Start the GUI's coordinator and read
        // the catalog just as MainWindow does, then remove the MSI seed and start again.
        foreach (bool full in new[] { false, true })
        {
            var registryRoot = @"SOFTWARE\MIGA\Tests\" + Guid.NewGuid().ToString("N");
            var seed = registryRoot + @"\Machine\UpdateSourceSeed";
            var machine = new RegistryUpdateSourceStore(registryRoot + @"\Machine\UpdateSource", seed, RegistryHive.CurrentUser);
            var user = new RegistryUpdateSourceStore(registryRoot + @"\User\UpdateSource", registryRoot + @"\User\Unused", RegistryHive.CurrentUser);
            var config = fixture.Options(fixture.NewRoot());
            var catalog = Path.Combine(config.UpdatesRoot, "rules-source");
            var expected = full ? "https://portal.example.org" : "https://45.90.16.221";
            UpdateCoordinator StartGui() => new(config, fixture.Store(config),
                sourceStore: new UserUpdateSourceStore(machine, user),
                lastCheck: new UpdateLastCheckStore(Path.Combine(config.UpdatesRoot, "last-check.json")));
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(seed))
                {
                    key.SetValue("Kind", "site");
                    key.SetValue("Source", "installer");
                    key.SetValue("Origin", "https://portal.example.org");
                    key.SetValue("FullPortal", full ? "1" : "0");
                }
                using (var first = StartGui())
                {
                    Check(first.CurrentSource.Origin == "https://portal.example.org" &&
                          RuleCatalog.ReadSource(catalog, machine) == expected &&
                          File.Exists(catalog + ".portal") == full, "personalized first launch, full=" + full);
                }
                var adopted = user.ReadSelection();
                Check(adopted is { Source: "installer-adopted" } && machine.ReadSelection() == null,
                    "only the current user adopts the installer source");
                Registry.CurrentUser.DeleteSubKeyTree(seed);
                using (var next = StartGui())
                {
                    Check(next.CurrentSource.Origin == "https://portal.example.org" &&
                          user.ReadSelection() == adopted && RuleCatalog.ReadSource(catalog, machine) == expected,
                        "shared upgrade keeps both sources and original adoption time, full=" + full);
                    next.SaveOfficialSource();
                }
                Directory.CreateDirectory(config.UpdatesRoot);
                File.WriteAllText(catalog, "https://manual.example.org/rules");
                using var manual = StartGui();
                Check(manual.CurrentSource.IsOfficial && RuleCatalog.ReadSource(catalog, machine) == "https://manual.example.org/rules",
                    "manual choices remain independent after adoption");
                cases += 4;
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(registryRoot, throwOnMissingSubKey: false); }
        }

        // ---- B1: the real registry reading path (CurrentUser test hive) -----------------
        // A personalized first-install MSI writes HKLM\SOFTWARE\MIGA\Client\UpdateSourceSeed
        // with Kind=site, Origin=[MIGA_UPDATE_SOURCE], Source=installer. The client must
        // resolve that seed to the owner site; a seed without Kind is treated as a site seed
        // for backward compatibility, while an explicit saved choice always wins.
        var testRoot = @"SOFTWARE\MIGA\Tests\" + Guid.NewGuid().ToString("N");
        var selectionPath = testRoot + @"\UpdateSource";
        var seedPath = testRoot + @"\UpdateSourceSeed";
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
            using (var seedKey = baseKey.CreateSubKey(seedPath, writable: true))
            {
                seedKey.SetValue("Kind", "site", RegistryValueKind.String);
                seedKey.SetValue("Origin", "https://vps.example.com", RegistryValueKind.String);
                seedKey.SetValue("Source", "installer", RegistryValueKind.String);
            }
            var store = new RegistryUpdateSourceStore(selectionPath, seedPath, RegistryHive.CurrentUser);
            var readSeed = store.ReadSeed();
            Check(readSeed is { Kind: UpdateSourceKind.Site, Origin: "https://vps.example.com" },
                "registry seed with Kind=site is read as a site seed");
            var registryResolved = UpdateSourceResolver.Resolve(store, options);
            Check(registryResolved.Kind == UpdateSourceKind.Site && registryResolved.Priority == UpdateSourcePriority.Seed &&
                  registryResolved.Origin == "https://vps.example.com",
                "a personalized MSI seed routes the first check to the owner site");
            cases++;

            var catalogDir = Directory.CreateTempSubdirectory("miga-catalog-");
            try
            {
                var file = Path.Combine(catalogDir.FullName, "rules-source");
                Check(RuleCatalog.ReadSource(file, store) == "https://45.90.16.221",
                    "legacy update mirror does not supply a catalog");
                using var seedKey = Registry.CurrentUser.OpenSubKey(seedPath, writable: true)!;
                seedKey.SetValue("FullPortal", "0");
                Check(RuleCatalog.ReadSource(file, store) == "https://45.90.16.221",
                    "explicit update-only mirror keeps the default catalog");
                seedKey.SetValue("FullPortal", "1");
                File.WriteAllText(file, "https://manual.example.com/rules");
                Check(RuleCatalog.ReadSource(file, store) == "https://manual.example.com/rules",
                    "existing manual choice wins on a portal install");
                File.WriteAllText(file, "https://miga.exzod.dev");
                Check(RuleCatalog.ReadSource(file, store) == "https://miga.exzod.dev",
                    "explicitly saved old default is never migrated or overwritten");
                File.WriteAllText(file, "");
                Check(RuleCatalog.ReadSource(file, store) == registryResolved.Origin,
                    "reset uses the portal for the catalog and updates");
                Check(RuleCatalog.ReadSource(file, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false)) == registryResolved.Origin,
                    "shared MSI upgrade retains the adopted portal");
                seedKey.DeleteValue("FullPortal");
                cases += 6;
            }
            finally { catalogDir.Delete(recursive: true); }

            // Legacy fallback: a seed without Kind but with a valid origin is a site seed.
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
            using (var seedKey = baseKey.OpenSubKey(seedPath, writable: true))
            {
                Check(seedKey != null, "test seed key exists");
                seedKey!.DeleteValue("Kind", throwOnMissingValue: false);
            }
            var legacyStore = new RegistryUpdateSourceStore(selectionPath, seedPath, RegistryHive.CurrentUser);
            Check(legacyStore.ReadSeed() is { Kind: UpdateSourceKind.Site },
                "seed without Kind falls back to a site seed when the origin is valid");
            Check(UpdateSourceResolver.Resolve(legacyStore, options).Origin == "https://vps.example.com",
                "legacy seed still routes to the owner site");
            cases++;

            // Explicit saved choice wins and the UI explains that the installer suggestion is not applied.
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
            using (var choiceKey = baseKey.CreateSubKey(selectionPath, writable: true))
            {
                choiceKey.SetValue("Kind", "official", RegistryValueKind.String);
                choiceKey.SetValue("Source", "user", RegistryValueKind.String);
            }
            var choiceStore = new RegistryUpdateSourceStore(selectionPath, seedPath, RegistryHive.CurrentUser);
            var choice = UpdateSourceResolver.Resolve(choiceStore, options);
            Check(choice.Kind == UpdateSourceKind.Official && choice.Priority == UpdateSourcePriority.Selected &&
                  choice.SeedSuperseded,
                "an explicit official choice beats the seed and records SeedSuperseded");
            Check(choice.KindText == UpdateTexts.SourceKindSavedOverSeed,
                "the UI shows the 'saved choice over seed' state");
            cases++;

            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
            using (var choiceKey = baseKey.CreateSubKey(selectionPath, writable: true))
            {
                choiceKey.SetValue("Kind", "site", RegistryValueKind.String);
                choiceKey.SetValue("Origin", "https://site-b.example", RegistryValueKind.String);
                choiceKey.SetValue("Source", "user", RegistryValueKind.String);
            }
            var siteChoice = UpdateSourceResolver.Resolve(
                new RegistryUpdateSourceStore(selectionPath, seedPath, RegistryHive.CurrentUser), options);
            Check(siteChoice.Origin == "https://site-b.example" && siteChoice.SeedSuperseded,
                "a saved site choice wins over a different installer seed");
            cases++;
        }
        finally
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
                baseKey.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
            }
            catch (Exception) { }
        }

        // ---- P2: text/indicator/single-flight rules -------------------------------------
        Check(UpdateTexts.UpToDate("1.3.40").StartsWith("У вас последняя версия", StringComparison.Ordinal),
            "the up-to-date text follows DESIGNER §3.4");
        Check(UpdateLog.IsOfferNewer("1.3.39", "1.3.38"), "a newer offer is reported as available");
        Check(!UpdateLog.IsOfferNewer("1.3.38", "1.3.38"), "an equal offer is not available after install");
        Check(!UpdateLog.IsOfferNewer("1.3.37", "1.3.38"), "an older offer is never available");
        Check(!UpdateLog.IsOfferNewer(null, "1.3.38"), "a missing offer version cannot produce a dot");
        cases++;

        // W-UI-11: last-check "available 1.3.36" is presented as up-to-date once installed.
        var indicatorRoot = fixture.NewRoot();
        var indicatorOptions = fixture.Options(indicatorRoot, installedVersion: "1.3.36");
        var indicatorLastCheck = new UpdateLastCheckStore(Path.Combine(indicatorRoot, "last-check.json"));
        indicatorLastCheck.Record(new UpdateLastCheck(Now, UpdateLastCheck.OutcomeAvailable, null, "1.3.36",
            indicatorOptions.OfficialOrigin, indicatorOptions.Channel));
        var indicator = new UpdateCoordinator(indicatorOptions, fixture.Store(indicatorOptions),
            sourceStore: new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), lastCheck: indicatorLastCheck);
        {
            var entry = indicator.EntryStatus();
            Check(!entry.UpdateAvailable, "after install the available dot disappears (W-UI-11)");
            Check(entry.Text.Contains("Обновлений нет", StringComparison.Ordinal),
                "the entry falls back to the up-to-date text");
            Check(indicator.LastResultText().StartsWith("У вас последняя версия", StringComparison.Ordinal),
                "the window last-result text becomes up-to-date after install");
        }
        cases++;

        // Single-flight: a held gate makes a second check return Busy without any network call.
        var gateRoot = fixture.NewRoot();
        var gateOptions = fixture.Options(gateRoot);
        var gated = new UpdateCoordinator(gateOptions, fixture.Store(gateOptions),
            new ThrowingHandler(), new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(gateRoot, "last-check.json")));
        {
            Check(gated.CheckGate.TryBegin(), "first check takes the single-flight gate");
            var busy = gated.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check(busy.Status == UpdateCheckStatus.Busy, "the second concurrent check is refused as Busy");
            gated.CheckGate.End();
            Check(!gated.CheckGate.IsBusy, "the gate is released");
        }
        cases++;

        // ---- MIGA-2 D1: the build line no longer repeats the channel -------------------
        Check(UpdateTexts.BuildLine("1.3.5.0") == "Сборка приложения 1.3.5.0",
            "D1: the build line has no channel");
        Check(!UpdateTexts.BuildLine("1.3.5.0").Contains("канал", StringComparison.OrdinalIgnoreCase),
            "D1: the channel is shown once, in the source block");
        Check(UpdateTexts.BuildLine(null) == "Сборка приложения неизвестна",
            "D1: an unknown exe version stays honest");
        cases++;

        // ---- MIGA-2 D9: the step status lives in the accessible name, not the visible line
        var doneStep = new SourcePreflightStep(UpdateTexts.PreflightManifestStep, SourcePreflightStatus.Done);
        var failedStep = new SourcePreflightStep(UpdateTexts.PreflightTlsStep, SourcePreflightStatus.Failed);
        Check(doneStep.AutomationName == "Манифест обновлений: готово",
            "D9: a done step exposes «{title}: готово» to the screen reader");
        Check(failedStep.AutomationName.EndsWith(": ошибка", StringComparison.Ordinal),
            "D9: a failed step exposes the error status to the screen reader");
        cases++;

        // ---- MIGA-2 D2: MaxHeight = max(320, min(720, WorkArea - 40)) -------------------
        Check(UpdateWindowLayout.MaxHeight(720) == 680, "D2: 100% (720 DIP work area) -> 680 DIP");
        Check(UpdateWindowLayout.MaxHeight(480) == 440, "D2: 150% (480 DIP work area) -> 440 DIP");
        Check(UpdateWindowLayout.MaxHeight(360) == 320, "D2: 200% (360 DIP work area) -> 320 DIP floor");
        Check(UpdateWindowLayout.MaxHeight(100) == 320, "D2: the 320 floor is never undercut");
        Check(UpdateWindowLayout.MaxHeight(10000) == 720, "D2: the 720 cap still applies");
        Check(UpdateWindowLayout.MaxHeight(720) - 40 <= 720 - 40, "D2: the window fits the work area");
        cases++;

        // ---- MIGA-2 D5: settings-entry priority available -> reboot -> failed -> up-to-date
        var priorityRoot = fixture.NewRoot();
        var priorityOptions = fixture.Options(priorityRoot, installedVersion: "1.3.36");
        var priorityLastCheck = new UpdateLastCheckStore(Path.Combine(priorityRoot, "last-check.json"));
        priorityLastCheck.Record(new UpdateLastCheck(Now, UpdateLastCheck.OutcomeFailed, "UPD_FETCH",
            null, priorityOptions.OfficialOrigin, priorityOptions.Channel));
        var priority = new UpdateCoordinator(priorityOptions, fixture.Store(priorityOptions),
            sourceStore: new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), lastCheck: priorityLastCheck);
        {
            var failedEntry = priority.EntryStatus();
            Check(failedEntry.Text == UpdateTexts.EntryFailed,
                "D5: without a reboot marker the failed check keeps its text");
            UpdateMarkerStore.Write(priorityOptions, new UpdateMarker
            {
                To = "1.3.36",
                RebootRequired = true,
                Outcome = UpdateOutcomes.RebootRequired,
                StartedAt = Now
            });
            var rebootEntry = priority.EntryStatus();
            Check(rebootEntry.Text == UpdateTexts.EntryRebootRequired,
                "D5: a completed install with a pending reboot is reachable and outranks the failed check");
            Check(!rebootEntry.UpdateAvailable, "D5: the reboot state has no «update available» dot");
            priorityLastCheck.Record(new UpdateLastCheck(Now, UpdateLastCheck.OutcomeAvailable, null,
                "1.3.37", priorityOptions.OfficialOrigin, priorityOptions.Channel));
            var availableEntry = priority.EntryStatus();
            Check(availableEntry.Text == UpdateTexts.EntryAvailable("1.3.37") && availableEntry.UpdateAvailable,
                "D5: an available version outranks the reboot state");
            // The reboot flag clears after the restart (UpdateRecoveryHost), so the state ends.
            var cleared = UpdateMarkerStore.Read(priorityOptions)!;
            cleared.RebootRequired = false;
            UpdateMarkerStore.Write(priorityOptions, cleared);
            priorityLastCheck.Record(new UpdateLastCheck(Now, UpdateLastCheck.OutcomeUpToDate, null,
                "1.3.36", priorityOptions.OfficialOrigin, priorityOptions.Channel));
            Check(priority.EntryStatus().Text.StartsWith("Обновлений нет", StringComparison.Ordinal),
                "D5: after the reboot flag clears the entry falls back to the last check");
        }
        cases++;

        // ---- MIGA-2 п.18/P3: seed adoption is durable and explains a new personalization ----
        var adoptionOptions = fixture.Options(fixture.NewRoot());
        var adoptionStore = new InMemoryUpdateSourceStore(seedOrigin: "https://vps.example.com");
        var adoptedSource = UpdateSourceResolver.Resolve(adoptionStore, adoptionOptions);
        Check(adoptedSource.Priority == UpdateSourcePriority.Seed &&
              adoptedSource.KindText == UpdateTexts.SourceKindSeed,
            "п.18: the personalized installer seed routes to the owner site");
        adoptionStore.SaveAdoptedSeed(adoptedSource.Origin);
        var adoptedAgain = UpdateSourceResolver.Resolve(adoptionStore, adoptionOptions);
        Check(adoptedAgain.Origin == "https://vps.example.com" &&
              adoptedAgain.Priority == UpdateSourcePriority.Seed &&
              adoptedAgain.KindText == UpdateTexts.SourceKindSeed,
            "п.18: the adopted seed keeps the «задан установщиком» wording");
        adoptionStore.SaveSeed("https://new-owner.example.com");
        var overNewSeed = UpdateSourceResolver.Resolve(adoptionStore, adoptionOptions);
        Check(overNewSeed.Origin == "https://vps.example.com" &&
              overNewSeed.KindText == UpdateTexts.SourceKindSavedOverSeed,
            "P3: a new personalization never silently replaces the saved source");
        cases++;

        return cases;
    }

    /// <summary>
    /// MIGA-22: installation-wide reminder mark, offer/consent identity, verified-only
    /// offers, context-change cancellation and the 1/5/15/60 minute automatic schedule.
    /// Live UI/tray/restore and real installer runs are intentionally not simulated here.
    /// </summary>
    private static async Task<int> NotificationTestsAsync(Fixture fixture)
    {
        var cases = 0;
        void Check(bool condition, string what)
        {
            if (!condition) throw new Exception(what);
        }

        // ---- installation-wide reminder: absolute UTC, 24 h from the actual show ----------
        Check(UpdateNotificationRules.IsReminderDue(Now, null), "first offer is due");
        Check(!UpdateNotificationRules.IsReminderDue(Now.AddHours(23).AddMinutes(59), Now),
            "23:59 is still snoozed");
        Check(UpdateNotificationRules.IsReminderDue(Now.AddHours(24), Now), "24:00 is due");
        Check(!UpdateNotificationRules.IsReminderDue(Now.AddHours(-2), Now),
            "a clock moved backwards never shortens the wait");
        Check(UpdateNotificationRules.NextReminderDue(Now) == Now.AddHours(24),
            "the reminder deadline is absolute UTC");
        cases++;

        var root = fixture.NewRoot();
        var options = fixture.Options(root);
        var manifest = fixture.Manifest();
        var candidate = fixture.Verify(manifest, options);
        var installed = fixture.Installed(options);
        var source = new UpdateSource(UpdateSourceKind.Site, "HTTPS://Site.Example/", UpdateSourcePriority.Selected,
            options.Channel);
        var context = UpdateOfferContext.Windows(candidate, installed, source, options.Channel);
        Check(context.Platform == "windows" && context.Source == "https://site.example" &&
              context.Channel == "qa" && context.InstalledVersion == "1.3.35" &&
              context.TargetVersion == "1.3.36" && context.SigningKeyId == candidate.SigningKeyId &&
              context.ManifestSha256 == candidate.ManifestSha256 && context.ArtifactKind == "msi" &&
              context.ArtifactSize == candidate.Artifact.Size, "normalized offer context fields");
        Check(context.Key != (context with { Source = "https://other.example" }).Key &&
              context.Key != (context with { Channel = "stable" }).Key &&
              context.Key != (context with { InstalledVersion = "1.3.34" }).Key &&
              context.Key != (context with { TargetVersion = "1.3.37" }).Key &&
              context.Key != (context with { SigningKeyId = "other-key" }).Key &&
              context.Key != (context with { ManifestSha256 = new string('f', 64) }).Key &&
              context.Key != (context with { ArtifactKind = "msp" }).Key &&
              context.Key != (context with { ArtifactSize = context.ArtifactSize + 1 }).Key,
            "every offer/consent component changes the key");
        var offer = UpdateOffer.Create(candidate, installed, source, options.Channel);
        Check(offer != null && offer.MatchesContext(source, installed, options.Channel) &&
              !offer.MatchesContext(source with { Origin = "https://other.example" }, installed, options.Channel),
            "offer context is bound to the current source");
        Check(offer!.IsFreshAt(Now.AddHours(23).AddMinutes(59)) && !offer.IsFreshAt(Now.AddHours(24).AddSeconds(1)) &&
              !offer.IsFreshAt(Now.AddSeconds(-1)), "offer reuse is at most 24 h and not fresh after clock rollback");
        var shortLived = candidate with
        {
            Payload = candidate.Payload with { NotBefore = Now.AddMinutes(-1), NotAfter = Now.AddMinutes(5) }
        };
        var shortOffer = UpdateOffer.Create(shortLived, installed, source, options.Channel)!;
        Check(shortOffer.IsFreshAt(Now.AddMinutes(5).AddMinutes(10)) &&
              !shortOffer.IsFreshAt(Now.AddMinutes(5).AddMinutes(10).AddSeconds(1)),
            "offer reuse honours the signed not_after with verifier skew");
        cases++;

        // last-shown lives outside channel UpdatesRoot/last-check and is atomic/private JSON.
        var shown = UpdateLastShownStore.Create(options);
        Check(shown.FilePath.StartsWith(Path.Combine(root, "user"), StringComparison.Ordinal) &&
              !shown.FilePath.StartsWith(options.UpdatesRoot, StringComparison.Ordinal) &&
              shown.FilePath != options.LastCheckPath, "last-shown is outside channel UpdatesRoot and last-check");
        var empty = shown.Read();
        Check(empty.Status == UpdateStoredMarkStatus.Missing && empty.LastShownAtUtc == null && empty.IsKnown,
            "last-shown starts with a known missing mark");
        Check(shown.RecordShown(Now), "last-shown records");
        var persisted = UpdateLastShownStore.Create(options).Read();
        Check(persisted.Status == UpdateStoredMarkStatus.Present && persisted.LastShownAtUtc == Now,
            "last-shown survives a new store instance");
        File.WriteAllText(shown.FilePath, "{");
        var corrupt = shown.Read();
        Check(corrupt.Status == UpdateStoredMarkStatus.Unreadable && corrupt.LastShownAtUtc == null && !corrupt.IsKnown,
            "corrupt last-shown is Unreadable, not the empty history that would allow an early show");
        foreach (var invalid in new[] { "[]", "{\"schema\":1}", "{\"lastShownAtUtc\":\"not-a-date\"}", "{\"lastShownAtUtc\":123}" })
        {
            File.WriteAllText(shown.FilePath, invalid);
            Check(shown.Read().Status == UpdateStoredMarkStatus.Unreadable,
                "malformed last-shown is Unreadable: " + invalid);
        }
        File.Delete(shown.FilePath);
        Directory.CreateDirectory(shown.FilePath);
        Check(shown.Read().Status == UpdateStoredMarkStatus.Unreadable,
            "an unreadable path (directory) at last-shown is not reported as missing");
        Directory.Delete(shown.FilePath);
        Check(shown.Read().Status == UpdateStoredMarkStatus.Missing,
            "after deleting the corrupt store the mark is again a known missing value");
        Check(shown.RecordShown(Now.AddHours(24)), "last-shown overwrites atomically");
        var overwritten = UpdateLastShownStore.Create(options).Read();
        Check(overwritten.Status == UpdateStoredMarkStatus.Present && overwritten.LastShownAtUtc == Now.AddHours(24),
            "overwritten last-shown roundtrips");
        Check(Directory.GetFiles(Path.GetDirectoryName(shown.FilePath)!).All(path => !path.EndsWith(".tmp")),
            "no temporary last-shown files remain");
        var interactive = UpdateOptions.CreateDefault();
        Check(interactive.LastShownPath.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                  StringComparison.Ordinal) &&
              !interactive.LastShownPath.StartsWith(interactive.UpdatesRoot, StringComparison.Ordinal),
            "release reminder mark is in per-user LocalAppData outside the channel UpdatesRoot");
        cases++;

        // ---- automatic schedule: startup, daily anchor, network retry ladder -------------
        var success = new UpdateCheckResult(UpdateCheckStatus.UpToDate, installed, null, null);
        var networkFailure = new UpdateCheckResult(UpdateCheckStatus.Failed, installed, null,
            new UpdateFailure("UPD_SOURCE_UNREACHABLE", "offline"));
        var busy = new UpdateCheckResult(UpdateCheckStatus.Busy, installed, null, null);
        var planner = new UpdateAutoCheckPlanner();
        Check(planner.IsDue(Now), "startup always verifies metadata again");
        planner.Observe(busy, Now);
        Check(planner.IsDue(Now) && planner.ConsecutiveNetworkFailures == 0, "Busy is not a result");
        planner.Observe(success, Now);
        Check(!planner.IsDue(Now.AddHours(24).AddSeconds(-1)) && planner.IsDue(Now.AddHours(24)),
            "success anchors the 24 h daily interval");
        var delays = new[] { 1, 5, 15, 60, 60 };
        var at = Now;
        foreach (var minutes in delays)
        {
            at = at.AddMinutes(1);
            planner.Observe(networkFailure, at);
            Check(planner.NextCheckAt(at) == at.AddMinutes(minutes), $"network retry after {minutes} minutes");
            Check(!planner.IsDue(at.AddMinutes(minutes).AddSeconds(-1)) &&
                  planner.IsDue(at.AddMinutes(minutes)), $"retry deadline {minutes}");
        }
        Check(planner.ConsecutiveNetworkFailures == 5, "network retry counter continues at 60 minutes");
        var busyAt = at.AddSeconds(20);
        var failuresBeforeBusy = planner.ConsecutiveNetworkFailures;
        var deadlineBeforeBusy = planner.NextCheckAt(busyAt);
        planner.Observe(busy, busyAt);
        Check(planner.ConsecutiveNetworkFailures == failuresBeforeBusy && planner.NextCheckAt(busyAt) == deadlineBeforeBusy,
            "Busy changes neither failure counter nor any deadline");
        cases++;

        // A failure never advances the daily anchor; the original daily deadline still fires.
        var anchored = new UpdateAutoCheckPlanner();
        anchored.Observe(success, Now);
        var lateFailure = Now.AddDays(1).AddSeconds(-30);
        for (var i = 0; i < 4; i++) anchored.Observe(networkFailure, lateFailure);
        Check(anchored.DailyAnchor == Now, "network failures do not move the daily anchor");
        Check(anchored.NextCheckAt(lateFailure) == Now.AddDays(1),
            "the original daily deadline is not postponed by failure retries");
        Check(!anchored.IsDue(Now.AddHours(-1)), "clock moved backwards does not make the check due");
        var nonNetwork = new UpdateCheckResult(UpdateCheckStatus.Failed, installed, null,
            new UpdateFailure("UPD_STATE", "state"));
        var other = new UpdateAutoCheckPlanner();
        other.Observe(success, Now);
        other.Observe(nonNetwork, Now.AddMinutes(10));
        Check(other.DailyAnchor == Now && !other.LastWasNetworkFailure && other.ConsecutiveNetworkFailures == 0,
            "a non-network failure is not placed on the fast network retry ladder");
        cases++;

        // ---- verified offer in memory: no disk status can recreate it ---------------------
        var liveOptions = fixture.Options(fixture.NewRoot());
        using var live = new UpdateCoordinator(liveOptions, fixture.Store(liveOptions),
            new BytesHandler(manifest), new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(liveOptions.UpdatesRoot, "last-check.json")));
        Check(live.CurrentOffer == null, "no offer before a verified fetch even with empty last-check");
        var first = await live.CheckAsync(CancellationToken.None);
        Check(first.Status == UpdateCheckStatus.UpdateAvailable && first.Candidate != null &&
              live.CurrentOffer?.Candidate.Windows.ProductVersion == "1.3.36",
            "verified background result becomes the in-memory offer");
        var firstKey = live.CurrentOffer!.Context.Key;
        Check(live.TryBeginInstallOperation() && !live.TryBeginInstallOperation(),
            "only one install operation can be captured");
        live.EndInstallOperation();
        Check(live.TryBeginInstallOperation(), "operation gate is released after failure/cancel");
        live.EndInstallOperation();
        live.SaveSiteSource("https://mirror.example.org");
        Check(live.CurrentOffer == null, "changing the source immediately hides the old offer");
        var moved = await live.CheckAsync(CancellationToken.None);
        Check(moved.Status == UpdateCheckStatus.UpdateAvailable && live.CurrentOffer != null &&
              live.CurrentOffer.Context.Source == "https://mirror.example.org" &&
              live.CurrentOffer.Context.Key != firstKey && live.CurrentOffer.Context.TargetVersion == "1.3.36",
            "the next verified manifest has a new offer/consent key");
        cases++;

        var upOptions = fixture.Options(fixture.NewRoot());
        using var upToDateCoordinator = new UpdateCoordinator(upOptions, fixture.Store(upOptions),
            new BytesHandler(fixture.Manifest(productVersion: "1.3.35")), new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(upOptions.UpdatesRoot, "last-check.json")));
        var none = await upToDateCoordinator.CheckAsync(CancellationToken.None);
        Check(none.Status == UpdateCheckStatus.UpToDate && upToDateCoordinator.CurrentOffer == null,
            "no newer version means no in-memory offer/card");
        cases++;

        // A late response from a source that was replaced while fetching is discarded.
        var lateOptions = fixture.Options(fixture.NewRoot());
        var gate = new GatedHandler(manifest);
        using var late = new UpdateCoordinator(lateOptions, fixture.Store(lateOptions), gate,
            new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
            new UpdateLastCheckStore(Path.Combine(lateOptions.UpdatesRoot, "last-check.json")));
        var pending = late.CheckAsync(CancellationToken.None);
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        late.SaveSiteSource("https://mirror.example.org");
        gate.Release.TrySetResult(true);
        var superseded = await pending;
        Check(superseded.Status == UpdateCheckStatus.Busy && late.CurrentOffer == null && late.LastCheck == null,
            "late response of a replaced source is dropped and is not a result");
        cases++;

        // ---- MIGA-22 review 2: notice presentation controller (behaviour, not arithmetic) ---
        // Fresh offer -> Show; the first rendered frame records the actual show once; later
        // 1 s ticks / reactivations CONTINUE the open card and must not hide it because its
        // own frame just wrote the 24 h mark.
        var notice = new UpdateNoticeController(null);
        Check(notice.Evaluate("offer-a", true, Now) == UpdateNoticeDecision.Show && notice.WantsVisible &&
              notice.IsAwaitingFirstFrame && !notice.IsOpen, "fresh offer is admitted and waits for its first frame");
        Check(notice.Evaluate("offer-a", true, Now.AddMilliseconds(200)) == UpdateNoticeDecision.None &&
              notice.WantsVisible, "tick before the first frame keeps the admitted card");
        Check(notice.CommitFirstFrame("offer-a", true, Now.AddMilliseconds(250)) == UpdateNoticeCommitResult.Recorded &&
              notice.IsOpen && !notice.IsAwaitingFirstFrame && notice.LastShownAtUtc == Now.AddMilliseconds(250),
            "first rendered frame records the actual show exactly once");
        var committedAt = notice.LastShownAtUtc!.Value;
        for (var tick = 1; tick <= 5; tick++)
            Check(notice.Evaluate("offer-a", true, committedAt.AddMilliseconds(250 * tick)) == UpdateNoticeDecision.None &&
                  notice.WantsVisible && notice.IsOpen && notice.LastShownAtUtc == committedAt,
                $"tick {tick} after the first frame continues the open card without a new record");
        Check(notice.CommitFirstFrame("offer-a", true, committedAt.AddSeconds(1)) == UpdateNoticeCommitResult.None &&
              notice.LastShownAtUtc == committedAt, "a duplicate frame callback records nothing");
        Check(notice.Evaluate("offer-a", true, committedAt.AddSeconds(2)) == UpdateNoticeDecision.None &&
              notice.LastShownAtUtc == committedAt, "window activation continues the open card without a new record");
        Check(notice.Evaluate("offer-a", true, committedAt.AddHours(23).AddMinutes(59)) == UpdateNoticeDecision.None &&
              notice.WantsVisible, "still-open card continues at 23:59");
        notice.Dismiss();
        Check(!notice.WantsVisible && !notice.IsOpen, "Позже/× closes the card");
        Check(notice.Evaluate("offer-a", true, committedAt.AddHours(23).AddMinutes(59)) == UpdateNoticeDecision.None &&
              !notice.WantsVisible, "no new admission at 23:59 after dismissal");
        Check(notice.Evaluate("offer-a", true, committedAt.AddHours(24).AddSeconds(-1)) == UpdateNoticeDecision.None &&
              !notice.WantsVisible, "no new admission one second before 24:00");
        Check(notice.Evaluate("offer-a", true, committedAt.AddHours(24)) == UpdateNoticeDecision.Show &&
              notice.WantsVisible && notice.IsAwaitingFirstFrame, "new admission exactly at 24:00");
        Check(notice.CommitFirstFrame("offer-a", true, committedAt.AddHours(24)) == UpdateNoticeCommitResult.Recorded &&
              notice.LastShownAtUtc == committedAt.AddHours(24), "second presentation records its own show time");
        cases++;

        // Dismiss/× before the first frame: nothing is recorded and a stale frame callback
        // cannot commit it later.
        var early = new UpdateNoticeController(null);
        Check(early.Evaluate("offer-b", true, Now) == UpdateNoticeDecision.Show, "offer-b admitted");
        early.Dismiss();
        Check(early.LastShownAtUtc == null && !early.WantsVisible, "dismiss before the first frame records nothing");
        Check(early.CommitFirstFrame("offer-b", true, Now.AddMilliseconds(30)) == UpdateNoticeCommitResult.None &&
              early.LastShownAtUtc == null, "a frame after early dismissal is ignored");
        Check(early.Evaluate("offer-b", true, Now.AddSeconds(1)) == UpdateNoticeDecision.Show &&
              early.LastShownAtUtc == null, "a never-rendered offer is still due for a new admission");
        cases++;

        // A blocker (minimized/dialog/install operation) before the first frame defers without
        // consuming the reminder; unblocking continues the same admission. A blocker after
        // the card is open hides it temporarily and continues the presentation afterwards.
        var blocked = new UpdateNoticeController(null);
        Check(blocked.Evaluate("offer-c", true, Now) == UpdateNoticeDecision.Show, "offer-c admitted");
        Check(blocked.CommitFirstFrame("offer-c", false, Now.AddMilliseconds(10)) == UpdateNoticeCommitResult.Deferred &&
              blocked.LastShownAtUtc == null && blocked.IsAwaitingFirstFrame && !blocked.WantsVisible,
            "blocked before the first frame defers and records nothing");
        Check(blocked.Evaluate("offer-c", false, Now.AddMilliseconds(20)) == UpdateNoticeDecision.None &&
              !blocked.WantsVisible, "still blocked: no card");
        Check(blocked.Evaluate("offer-c", true, Now.AddMilliseconds(30)) == UpdateNoticeDecision.Show &&
              blocked.WantsVisible && blocked.IsAwaitingFirstFrame, "unblocking re-renders the pending card");
        Check(blocked.CommitFirstFrame("offer-c", true, Now.AddMilliseconds(40)) == UpdateNoticeCommitResult.Recorded &&
              blocked.LastShownAtUtc == Now.AddMilliseconds(40), "first eligible frame records");
        var blockedShown = blocked.LastShownAtUtc!.Value;
        Check(blocked.Evaluate("offer-c", false, blockedShown.AddSeconds(1)) == UpdateNoticeDecision.Hide &&
              !blocked.WantsVisible && blocked.IsOpen && blocked.LastShownAtUtc == blockedShown,
            "a blocker hides the open card but keeps the open presentation");
        Check(blocked.Evaluate("offer-c", true, blockedShown.AddSeconds(2)) == UpdateNoticeDecision.Show &&
              blocked.WantsVisible && blocked.IsOpen && blocked.LastShownAtUtc == blockedShown,
            "unblocking continues the open card without a second record");
        cases++;

        // Changing the offer context ends the presentation; the next offer is never admitted
        // inside the 24 h interval, and a stale frame of the replaced offer commits nothing.
        var changed = new UpdateNoticeController(Now);
        Check(changed.Evaluate("offer-x", true, Now.AddHours(23).AddMinutes(59)) == UpdateNoticeDecision.None &&
              !changed.WantsVisible, "context controller is not due yet");
        var dueAt = Now.AddHours(24);
        Check(changed.Evaluate("offer-x", true, dueAt) == UpdateNoticeDecision.Show, "due offer admitted");
        Check(changed.CommitFirstFrame("offer-x", true, dueAt) == UpdateNoticeCommitResult.Recorded, "offer-x open");
        Check(changed.Evaluate("offer-y", true, dueAt.AddSeconds(1)) == UpdateNoticeDecision.None &&
              changed.OfferKey == null && !changed.WantsVisible && changed.LastShownAtUtc == dueAt,
            "a different context ends the open card and is not admitted inside 24 h");
        Check(changed.CommitFirstFrame("offer-x", true, dueAt.AddSeconds(2)) == UpdateNoticeCommitResult.None,
            "stale frame of the replaced offer records nothing");
        Check(changed.Evaluate("offer-y", true, dueAt.AddHours(24)) == UpdateNoticeDecision.Show &&
              changed.OfferKey == "offer-y", "the new context is admitted when the 24 h interval elapses");
        var pendingChange = new UpdateNoticeController(null);
        pendingChange.Evaluate("offer-p", true, Now);
        Check(pendingChange.Evaluate("offer-q", true, Now.AddMilliseconds(10)) == UpdateNoticeDecision.Show &&
              pendingChange.OfferKey == "offer-q" && pendingChange.IsAwaitingFirstFrame,
            "context change before the first frame admits the new offer instead of the old one");
        cases++;

        // ---- R2/R3: failed/absent/unreadable persisted mark vs the in-memory frame ------
        var unreadableNotice = new UpdateNoticeController(UpdateStoredMark.Unreadable);
        Check(!unreadableNotice.IsMarkKnown, "unreadable stored mark starts as unknown history");
        Check(unreadableNotice.Evaluate("offer-u", true, Now) == UpdateNoticeDecision.None &&
              !unreadableNotice.WantsVisible && unreadableNotice.OfferKey == null,
            "corrupt last-shown.json never admits the card");
        unreadableNotice.ObserveStoredMark(UpdateStoredMark.Missing, Now.AddSeconds(1));
        Check(unreadableNotice.IsMarkKnown, "a later successful read makes the history known");
        Check(unreadableNotice.Evaluate("offer-u", true, Now.AddSeconds(1)) == UpdateNoticeDecision.Show &&
              unreadableNotice.IsAwaitingFirstFrame, "after a successful read the reminder is admitted");

        var unreadableBeforeFrame = new UpdateNoticeController((DateTimeOffset?)null);
        Check(unreadableBeforeFrame.Evaluate("offer-v", true, Now) == UpdateNoticeDecision.Show, "offer-v admitted");
        unreadableBeforeFrame.ObserveStoredMark(UpdateStoredMark.Unreadable, Now.AddMilliseconds(10));
        Check(unreadableBeforeFrame.Evaluate("offer-v", true, Now.AddMilliseconds(20)) == UpdateNoticeDecision.Hide &&
              !unreadableBeforeFrame.WantsVisible && unreadableBeforeFrame.OfferKey == null,
            "a failed read before the first frame withdraws the pending card");
        Check(unreadableBeforeFrame.CommitFirstFrame("offer-v", true, Now.AddMilliseconds(30)) == UpdateNoticeCommitResult.None &&
              unreadableBeforeFrame.LastShownAtUtc == null,
            "nothing is recorded after the admission was withdrawn by a failed read");

        var openNotice = new UpdateNoticeController((DateTimeOffset?)null);
        Check(openNotice.Evaluate("offer-w", true, Now) == UpdateNoticeDecision.Show, "offer-w admitted");
        var openAt = Now.AddMilliseconds(50);
        Check(openNotice.CommitFirstFrame("offer-w", true, openAt) == UpdateNoticeCommitResult.Recorded, "offer-w recorded");
        openNotice.ObserveStoredMark(UpdateStoredMark.Unreadable, openAt.AddSeconds(1));
        Check(openNotice.Evaluate("offer-w", true, openAt.AddSeconds(2)) == UpdateNoticeDecision.None &&
              openNotice.WantsVisible && openNotice.IsOpen && openNotice.LastShownAtUtc == openAt,
            "an already-open card is not hidden by a later unreadable read");
        cases++;

        // R2: the first-frame mark lives in memory even when RecordShown fails. A later
        // re-read that is missing/older must not lower it or re-admit the same offer early.
        var recordFailed = new UpdateNoticeController((DateTimeOffset?)null);
        Check(recordFailed.Evaluate("offer-r", true, Now) == UpdateNoticeDecision.Show, "offer-r admitted");
        var frameAt = Now.AddMilliseconds(75);
        Check(recordFailed.CommitFirstFrame("offer-r", true, frameAt) == UpdateNoticeCommitResult.Recorded &&
              recordFailed.LastShownAtUtc == frameAt, "the visible frame is remembered in memory");
        recordFailed.ObserveStoredMark(UpdateStoredMark.Missing, frameAt.AddSeconds(1));
        Check(recordFailed.LastShownAtUtc == frameAt && recordFailed.IsMarkKnown,
            "a missing file (failed RecordShown) does not undo the frame remembered in memory");
        for (var tick = 1; tick <= 20; tick++)
            Check(recordFailed.Evaluate("offer-r", true, frameAt.AddSeconds(tick)) == UpdateNoticeDecision.None &&
                  recordFailed.WantsVisible && recordFailed.IsOpen && recordFailed.LastShownAtUtc == frameAt,
                $"tick {tick} after the failed RecordShown keeps the open card without re-admission");
        recordFailed.Dismiss();
        Check(recordFailed.Evaluate("offer-r", true, frameAt.AddHours(23).AddMinutes(59)) == UpdateNoticeDecision.None &&
              !recordFailed.WantsVisible, "no repeated show inside 24 h after the in-memory frame");
        Check(recordFailed.Evaluate("offer-r", true, frameAt.AddHours(24)) == UpdateNoticeDecision.Show,
            "after 24 h the in-memory frame permits a new admission");

        var observedOlder = new UpdateNoticeController((DateTimeOffset?)null);
        Check(observedOlder.Evaluate("offer-s", true, Now) == UpdateNoticeDecision.Show, "offer-s admitted");
        var writeAt = Now.AddSeconds(1);
        Check(observedOlder.CommitFirstFrame("offer-s", true, writeAt) == UpdateNoticeCommitResult.Recorded, "offer-s recorded");
        observedOlder.ObserveStoredMark(UpdateStoredMark.Present(writeAt.AddHours(-2)), writeAt.AddSeconds(1));
        Check(observedOlder.LastShownAtUtc == writeAt,
            "an older persisted mark observed after a newer write never rolls the interval back");
        observedOlder.Dismiss();
        Check(observedOlder.Evaluate("offer-s", true, writeAt.AddHours(23).AddMinutes(59)) == UpdateNoticeDecision.None &&
              !observedOlder.WantsVisible, "the newer in-memory write still owns the 24 h interval");
        Check(observedOlder.Evaluate("offer-s", true, writeAt.AddHours(24)) == UpdateNoticeDecision.Show,
            "a new admission is due only 24 h after the newest write");
        cases++;

        // A present but older persisted value observed before the first frame is adopted
        // by Evaluate and cancels the pending admission without recording anything.
        var pendingOlder = new UpdateNoticeController((DateTimeOffset?)null);
        Check(pendingOlder.Evaluate("offer-t", true, Now) == UpdateNoticeDecision.Show, "offer-t admitted");
        pendingOlder.ObserveStoredMark(UpdateStoredMark.Present(Now.AddMinutes(-5)), Now.AddMilliseconds(100));
        Check(pendingOlder.Evaluate("offer-t", true, Now.AddMilliseconds(200)) == UpdateNoticeDecision.Hide &&
              !pendingOlder.WantsVisible && pendingOlder.OfferKey == null && pendingOlder.LastShownAtUtc == Now.AddMinutes(-5),
            "a newer persisted mark cancels the pending admission and becomes the anchor");
        cases++;

        // ---- R4: OnPresenceWake is effective (and reusable-offer/due aware) ---------------
        var wakeRoot = fixture.NewRoot();
        var wakeOptions = fixture.Options(wakeRoot);
        var wakeHandler = new CountingUnreachableHandler();
        using (var wakeCoordinator = new UpdateCoordinator(wakeOptions, fixture.Store(wakeOptions),
                   wakeHandler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                   new UpdateLastCheckStore(Path.Combine(wakeRoot, "last-check.json"))))
        using (var notStarted = new UpdateCheckScheduler(wakeCoordinator,
                   clock: () => Now, networkAvailable: () => true,
                   tickInterval: TimeSpan.FromMilliseconds(20), recoveryDelay: TimeSpan.FromMilliseconds(100)))
        {
            notStarted.OnPresenceWake(hasReusableOffer: true);
            Check(wakeHandler.Calls == 0 && notStarted.PresenceWakeSignals == 1,
                "a reusable fresh offer: presence wake does not run another check");
            notStarted.OnPresenceWake(hasReusableOffer: false);
            Check(SpinWait.SpinUntil(() => wakeHandler.Calls == 1, 5000),
                "presence wake without a reusable offer runs the due startup check");
            Check(SpinWait.SpinUntil(() => !notStarted.Planner.InitialCheckDue, 3000),
                "the wake check is a completed result");
            notStarted.OnPresenceWake(hasReusableOffer: false);
            Thread.Sleep(150);
            Check(wakeHandler.Calls == 1 && notStarted.PresenceWakeSignals == 3,
                "a presence wake while the backoff/daily deadline is not due runs no check and no retry loop");
        }
        cases++;

        // ---- R5: restored-network recovery is not lost while the gate is busy --------------
        var recoverRoot = fixture.NewRoot();
        var recoverOptions = fixture.Options(recoverRoot);
        var recoverHandler = new CountingUnreachableHandler();
        var fakeNow = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var linkAvailable = true;
        using (var recoverCoordinator = new UpdateCoordinator(recoverOptions, fixture.Store(recoverOptions),
                   recoverHandler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                   new UpdateLastCheckStore(Path.Combine(recoverRoot, "last-check.json"))))
        using (var recovering = new UpdateCheckScheduler(recoverCoordinator,
                   clock: () => fakeNow, networkAvailable: () => linkAvailable,
                   tickInterval: TimeSpan.FromMilliseconds(20), recoveryDelay: TimeSpan.FromMilliseconds(100)))
        {
            recovering.Start();
            Check(SpinWait.SpinUntil(() => recoverHandler.Calls == 1 && recovering.Planner.LastWasNetworkFailure, 8000),
                "the first automatic check fails on the network and arms the normal backoff");
            var failureAt = fakeNow;
            Check(recovering.Planner.RetryAt == failureAt.AddMinutes(1),
                "the failed check keeps the 1 minute network retry deadline");
            Thread.Sleep(150); // ticks with no recovery armed / not due: no new request
            Check(recoverHandler.Calls == 1, "no tight retry loop after the network failure");

            // Network restored: arm the one recovery attempt, but hold the shared gate (as a
            // concurrent manual check would). The recovery must survive until the gate frees.
            recovering.NotifyNetworkRestored();
            Check(recovering.AvailableSince == failureAt,
                "the first availability confirmation starts the continuous available period");
            Check(recovering.RecoveryArmedAt == failureAt.AddMilliseconds(100),
                "recovery is armed two seconds (100 ms in this test) after the confirmation");
            Check(recoverCoordinator.CheckGate.TryBegin(), "the shared gate is held like another check");
            fakeNow = fakeNow.AddSeconds(2); // well past the 100 ms recovery delay
            Thread.Sleep(400); // many 20 ms ticks while the gate is busy
            Check(recoverHandler.Calls == 1, "a busy gate must not lose or bypass the recovery check");
            Check(recovering.RecoveryArmedAt == failureAt.AddMilliseconds(100),
                "Busy is not a result and does not move the ready recovery instant");
            recoverCoordinator.CheckGate.End();
            Check(SpinWait.SpinUntil(() => recoverHandler.Calls == 2, 8000),
                "after the gate is released the armed recovery runs exactly one check");
            Check(SpinWait.SpinUntil(() => recovering.Planner.ConsecutiveNetworkFailures == 2, 5000),
                "the recovery check result reaches the planner");
            var afterRecovery = fakeNow;
            Check(recovering.Planner.RetryAt == afterRecovery.AddMinutes(5),
                "the failed recovery uses the normal 2nd-failure backoff, not a loop");
            Thread.Sleep(300);
            Check(recoverHandler.Calls == 2, "no immediate repeated check after the recovery also failed");

            // B4 review 6 (Windows): the old code kept an armed recovery while the link went
            // down and fired it immediately when networkAvailable() became true again, with
            // no fresh two seconds. A real loss must end the period and drop the armed save.
            fakeNow = fakeNow.AddMinutes(2);
            linkAvailable = false;
            recovering.ObserveNetworkAvailability(false);
            Check(recovering.AvailableSince == null && recovering.RecoveryArmedAt == null,
                "a real loss ends the available period and drops the armed recovery");
            fakeNow = fakeNow.AddSeconds(10);
            Thread.Sleep(250);
            Check(recoverHandler.Calls == 2, "no check is sent while the link is unavailable");

            linkAvailable = true;
            fakeNow = fakeNow.AddSeconds(1);
            recovering.ObserveNetworkAvailability(true);
            var returnAt = fakeNow;
            Check(recovering.AvailableSince == returnAt,
                "the restored link starts a new continuous available period at its confirmation");
            Check(recovering.RecoveryArmedAt == returnAt.AddMilliseconds(100),
                "the recovery is armed two seconds after the return, not at the old instant");
            fakeNow = returnAt.AddMilliseconds(50);
            Thread.Sleep(250);
            Check(recoverHandler.Calls == 2,
                "no check before the new two seconds of continuous availability complete");
            fakeNow = returnAt.AddMilliseconds(100);
            Check(SpinWait.SpinUntil(() => recoverHandler.Calls == 3, 8000),
                "the fresh recovery fires only after its full stability window");
            Check(SpinWait.SpinUntil(() => recovering.Planner.ConsecutiveNetworkFailures == 3, 5000),
                "the third network failure is observed");
            var afterUnstable = fakeNow;
            Check(recovering.Planner.RetryAt == afterUnstable.AddMinutes(15),
                "the third failure uses the 15 minute backoff");
            Thread.Sleep(300);
            Check(recoverHandler.Calls == 3, "no retry loop after the unstable-link recovery");

            // A presence wake with no reusable offer and the normal backoff not due does not
            // bypass the backoff.
            recovering.OnPresenceWake(hasReusableOffer: false);
            Thread.Sleep(150);
            Check(recoverHandler.Calls == 3, "presence wake respects the network backoff deadline");
        }
        cases++;

        // ---- R6 (B4 review 6, Windows): controlled availability events / close deadlines ---
        // A loss (networkAvailable false) is not Busy: it ends the available period and drops
        // an armed recovery. Two seconds are counted again from the first confirmation of the
        // return. An ordinary retry that is due inside that fresh window must not bypass it,
        // and duplicates on the same continuously available period never re-arm a recovery.
        var steadyRoot = fixture.NewRoot();
        var steadyOptions = fixture.Options(steadyRoot);
        var steadyHandler = new CountingUnreachableHandler();
        var steadyNow = new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero);
        var steadyLink = true;
        using (var steadyCoordinator = new UpdateCoordinator(steadyOptions, fixture.Store(steadyOptions),
                   steadyHandler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                   new UpdateLastCheckStore(Path.Combine(steadyRoot, "last-check.json"))))
        using (var steady = new UpdateCheckScheduler(steadyCoordinator,
                   clock: () => steadyNow, networkAvailable: () => steadyLink,
                   tickInterval: TimeSpan.FromMilliseconds(20), recoveryDelay: TimeSpan.FromMilliseconds(100)))
        {
            steady.Start();
            Check(SpinWait.SpinUntil(() => steadyHandler.Calls == 1 && steady.Planner.LastWasNetworkFailure, 8000),
                "the startup network failure is observed");
            var failedAt = steadyNow;
            Check(steady.AvailableSince == null && steady.RecoveryArmedAt == null,
                "a network failure alone does not create an availability restoration");
            Check(steady.Planner.RetryAt == failedAt.AddMinutes(1),
                "the ordinary 1 minute network retry deadline is armed");
            Thread.Sleep(150);
            Check(steadyHandler.Calls == 1,
                "no tight retry while the link stayed available without a restoration confirmation");

            // Real loss and return at +59.95/59.96 s: the ordinary 1-minute retry is due at +60 s,
            // inside the fresh two-second stability window (100 ms in this test).
            steadyNow = failedAt.AddSeconds(59.95);
            steadyLink = false;
            steady.ObserveNetworkAvailability(false);
            Check(steady.AvailableSince == null && steady.RecoveryArmedAt == null,
                "the loss resets the period and drops any armed recovery");
            steadyNow = failedAt.AddSeconds(59.96);
            steadyLink = true;
            steady.ObserveNetworkAvailability(true);
            var restoredAt = steadyNow;
            Check(steady.AvailableSince == restoredAt,
                "the first confirmation starts the continuous available period");
            Check(steady.RecoveryArmedAt == restoredAt.AddMilliseconds(100),
                "the recovery is due two seconds after the return, not at the old retry instant");

            steadyNow = restoredAt.AddMilliseconds(40);
            steady.ObserveNetworkAvailability(true);
            Check(steady.AvailableSince == restoredAt &&
                  steady.RecoveryArmedAt == restoredAt.AddMilliseconds(100),
                "a duplicate available signal on the same period does not move the deadline");

            steadyNow = failedAt.AddMinutes(1);
            Check(steady.Planner.IsDue(steadyNow), "the ordinary 1 minute retry is due");
            Check(steadyNow < restoredAt.AddMilliseconds(100),
                "the retry deadline is inside the fresh stability window");
            Thread.Sleep(250);
            Check(steadyHandler.Calls == 1,
                "the overdue ordinary retry must not bypass the fresh two-second window");
            Check(steady.RecoveryArmedAt == restoredAt.AddMilliseconds(100),
                "the ready recovery keeps its own later instant while the window is aging");

            steadyNow = restoredAt.AddMilliseconds(99);
            Thread.Sleep(200);
            Check(steadyHandler.Calls == 1, "no request before the new stability window is complete");
            steadyNow = restoredAt.AddMilliseconds(100);
            Check(SpinWait.SpinUntil(() => steadyHandler.Calls == 2, 8000),
                "one request (the recovery) starts when the fresh window completes");
            Check(SpinWait.SpinUntil(() => steady.Planner.ConsecutiveNetworkFailures == 2, 5000),
                "the recovery result is observed");
            var secondFailureAt = steadyNow;
            Check(steady.Planner.RetryAt == secondFailureAt.AddMinutes(5),
                "the failed recovery uses the 5 minute ladder, not a loop");
            Thread.Sleep(300);
            Check(steadyHandler.Calls == 2,
                "no second immediate request for the close retry/recovery deadlines");

            steady.ObserveNetworkAvailability(true);
            Check(steady.AvailableSince == restoredAt && steady.RecoveryArmedAt == null,
                "a later duplicate on the same continuously available period never arms another recovery");
            Thread.Sleep(150);
            Check(steadyHandler.Calls == 2, "no retry loop on the already stable network");

            // A real loss inside the armed stability window cancels it; the next return starts
            // a completely fresh full window instead of firing at the earlier instant.
            steadyNow = restoredAt.AddSeconds(30);
            steadyLink = false;
            steady.ObserveNetworkAvailability(false);
            Check(steady.AvailableSince == null && steady.RecoveryArmedAt == null,
                "the loss before the next restoration clears the saved state");
            steadyNow = restoredAt.AddSeconds(31);
            steadyLink = true;
            steady.ObserveNetworkAvailability(true);
            var restored2 = steadyNow;
            Check(steady.RecoveryArmedAt == restored2.AddMilliseconds(100),
                "the next return arms its own full two-second window");
            steadyNow = restored2.AddMilliseconds(30);
            steadyLink = false;
            steady.ObserveNetworkAvailability(false);
            Check(steady.AvailableSince == null && steady.RecoveryArmedAt == null,
                "a loss inside the stability window drops the armed recovery");
            steadyNow = restored2.AddMilliseconds(500);
            steadyLink = true;
            steady.ObserveNetworkAvailability(true);
            var restored3 = steadyNow;
            Check(steady.RecoveryArmedAt == restored3.AddMilliseconds(100),
                "the next return restarts the full two seconds, not the old deadline");
            steadyNow = restored3.AddMilliseconds(50);
            Thread.Sleep(200);
            Check(steadyHandler.Calls == 2, "no request before the new window after the mid-window loss");
            steadyNow = restored3.AddMilliseconds(100);
            Check(SpinWait.SpinUntil(() => steadyHandler.Calls == 3, 8000),
                "one request after the fresh window completes");
            Check(SpinWait.SpinUntil(() => steady.Planner.ConsecutiveNetworkFailures == 3, 5000),
                "the third recovery result is observed");
            var thirdFailureAt = steadyNow;
            Check(steady.Planner.RetryAt == thirdFailureAt.AddMinutes(15),
                "the third network failure uses the 15 minute backoff");
            Thread.Sleep(200);
            Check(steadyHandler.Calls == 3, "no recovery loop after the fresh-window result");

            // Polled loss/return without an explicit availability event: the live Tick query
            // is authoritative too. false resets; the observed false->true transition starts
            // a fresh period at that instant and arms the full two seconds from there.
            steadyNow = thirdFailureAt.AddSeconds(1);
            steadyLink = false;
            Thread.Sleep(250);
            Check(steady.AvailableSince == null && steady.RecoveryArmedAt == null,
                "a polled loss without an event resets stability and drops the armed recovery");
            steadyLink = true;
            Thread.Sleep(250);
            var polledStart = steady.AvailableSince;
            Check(polledStart != null, "a polled return starts a fresh available period");
            Check(steady.RecoveryArmedAt == polledStart!.Value.AddMilliseconds(100),
                "the recovery is armed two seconds after the polled return");
            steadyNow = polledStart.Value.AddMilliseconds(50);
            Thread.Sleep(150);
            Check(steadyHandler.Calls == 3, "no request before the polled period has lived two seconds");
            steadyNow = polledStart.Value.AddMilliseconds(100);
            Check(SpinWait.SpinUntil(() => steadyHandler.Calls == 4, 8000),
                "one request after the polled-return window");
            Check(SpinWait.SpinUntil(() => steady.Planner.ConsecutiveNetworkFailures == 4, 5000),
                "the fourth recovery result is observed");
            Check(steady.Planner.RetryAt == steadyNow.AddMinutes(60),
                "the fourth consecutive network failure is capped at 60 minutes");
            Thread.Sleep(200);
            Check(steadyHandler.Calls == 4, "no loop after the polled-return recovery");
        }
        cases++;

        // ---- R7 (B4 review 6, Windows): Busy at coinciding ordinary retry + recovery -------
        // The recovery is armed for the exact same instant as the 1 minute ordinary retry.
        // A Busy gate there starts nothing and keeps the ready attempt at its original instant;
        // releasing the gate starts exactly one check and its result moves to the 5 min ladder.
        var busyAtRoot = fixture.NewRoot();
        var busyAtOptions = fixture.Options(busyAtRoot);
        var busyAtHandler = new CountingUnreachableHandler();
        var busyAtNow = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var busyAtLink = true;
        using (var busyAtCoordinator = new UpdateCoordinator(busyAtOptions, fixture.Store(busyAtOptions),
                   busyAtHandler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                   new UpdateLastCheckStore(Path.Combine(busyAtRoot, "last-check.json"))))
        using (var busyScheduler = new UpdateCheckScheduler(busyAtCoordinator,
                   clock: () => busyAtNow, networkAvailable: () => busyAtLink,
                   tickInterval: TimeSpan.FromMilliseconds(20), recoveryDelay: TimeSpan.FromMilliseconds(100)))
        {
            busyScheduler.Start();
            // The result is published before the coordinator releases the gate.
            Check(SpinWait.SpinUntil(() => busyAtHandler.Calls == 1 && busyScheduler.Planner.LastWasNetworkFailure &&
                  !busyAtCoordinator.CheckGate.IsBusy, 8000),
                "the startup network failure is observed and the gate released before the Busy coincidence test");
            var failedAt = busyAtNow;
            Check(busyScheduler.Planner.RetryAt == failedAt.AddMinutes(1),
                "the ordinary retry is due one minute after the first failure");

            busyAtNow = failedAt.AddMilliseconds(59_900);
            busyAtLink = false;
            busyScheduler.ObserveNetworkAvailability(false);
            busyAtLink = true;
            busyScheduler.ObserveNetworkAvailability(true);
            var restoredAt = busyAtNow;
            Check(restoredAt.AddMilliseconds(100) == failedAt.AddMinutes(1) &&
                  busyScheduler.Planner.RetryAt == failedAt.AddMinutes(1),
                $"sanity: the ordinary retry and the recovery coincide exactly " +
                $"(retry={busyScheduler.Planner.RetryAt:O} recovery={busyScheduler.RecoveryArmedAt:O} " +
                $"restored={restoredAt:O} failed={failedAt:O})");
            Check(busyScheduler.RecoveryArmedAt == restoredAt.AddMilliseconds(100),
                "the recovery for the restored period is due at the coinciding instant");

            Check(busyAtCoordinator.CheckGate.TryBegin(), "the shared gate is held like another check");
            busyAtNow = restoredAt.AddMilliseconds(100);
            Thread.Sleep(300);
            Check(busyAtHandler.Calls == 1,
                "Busy at the coinciding deadlines starts nothing and loses no ready recovery");
            Check(busyScheduler.RecoveryArmedAt == restoredAt.AddMilliseconds(100),
                "the ready attempt keeps its original instant while Busy");
            Check(busyScheduler.Planner.RetryAt == restoredAt.AddMilliseconds(100),
                "the ordinary retry deadline is not shifted by Busy");
            busyAtCoordinator.CheckGate.End();
            Check(SpinWait.SpinUntil(() => busyAtHandler.Calls == 2, 8000),
                "after the gate is released exactly one request starts for both deadlines");
            Check(SpinWait.SpinUntil(() => busyScheduler.Planner.ConsecutiveNetworkFailures == 2, 5000),
                "the single recovery result is observed");
            Check(busyScheduler.Planner.RetryAt == busyAtNow.AddMinutes(5),
                "the single result moves the network ladder to five minutes");
            Thread.Sleep(250);
            Check(busyAtHandler.Calls == 2, "no second request for the coinciding deadlines");
        }
        cases++;

        // ---- R8 (B4 review 6, Windows): restoration during an in-flight check ---------------
        // The startup check is held inside the HTTP request while the link is restored. That
        // restoration is remembered; FAILED_NETWORK arms the recovery from its confirmation
        // instant. The recovery consumes the save, so its own failure follows the 5 min ladder
        // and duplicates on the now stable link cannot create a recovery loop.
        var flightRoot = fixture.NewRoot();
        var flightOptions = fixture.Options(flightRoot);
        var flightHandler = new GatedUnreachableHandler();
        var flightNow = new DateTimeOffset(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);
        var flightLink = false;
        using (var flightCoordinator = new UpdateCoordinator(flightOptions, fixture.Store(flightOptions),
                   flightHandler, new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                   new UpdateLastCheckStore(Path.Combine(flightRoot, "last-check.json"))))
        using (var flight = new UpdateCheckScheduler(flightCoordinator,
                   clock: () => flightNow, networkAvailable: () => flightLink,
                   tickInterval: TimeSpan.FromMilliseconds(20), recoveryDelay: TimeSpan.FromMilliseconds(100)))
        {
            flight.Start();
            Check(flightHandler.Started.Task.Wait(5000), "the startup check is held in flight");
            Check(flightHandler.Calls == 1 && flightCoordinator.CheckGate.IsBusy,
                "the startup check is blocked inside the HTTP request");
            Check(!flight.Planner.LastWasNetworkFailure, "no outcome exists yet");

            flightNow = flightNow.AddSeconds(1);
            flightLink = true;
            flight.ObserveNetworkAvailability(true);
            var restoredAt = flightNow;
            Check(flight.AvailableSince == restoredAt,
                "the availability confirmation during the check starts the continuous period");
            Check(flight.RecoveryArmedAt == null,
                "no recovery is armed before the in-flight check has an outcome");

            flightHandler.Release.TrySetResult(true);
            Check(SpinWait.SpinUntil(() => flight.Planner.LastWasNetworkFailure, 5000),
                "the in-flight check ends FAILED_NETWORK");
            Check(flight.RecoveryArmedAt == restoredAt.AddMilliseconds(100),
                "the remembered restoration arms the recovery from its confirmation instant");

            flightNow = restoredAt.AddMilliseconds(50);
            Thread.Sleep(150);
            Check(flightHandler.Calls == 1,
                "no recovery before the remembered period has lived two seconds");
            flightNow = restoredAt.AddMilliseconds(100);
            Check(SpinWait.SpinUntil(() => flightHandler.Calls == 2, 8000),
                "exactly one recovery starts after the remembered two-second window");
            Check(SpinWait.SpinUntil(() => flight.Planner.ConsecutiveNetworkFailures == 2, 5000),
                "the recovery result is observed");
            Check(flight.Planner.RetryAt == flightNow.AddMinutes(5),
                "the recovery failure uses the 5 minute ladder, not a recovery loop");
            Check(flight.RecoveryArmedAt == null,
                "the restoration save is consumed by its recovery start");
            Thread.Sleep(250);
            Check(flightHandler.Calls == 2, "no loop on the now stable validated network");

            flight.ObserveNetworkAvailability(true);
            Check(flight.AvailableSince == restoredAt && flight.RecoveryArmedAt == null,
                "duplicate available signals after the recovery never arm another attempt");
            Thread.Sleep(150);
            Check(flightHandler.Calls == 2, "still no request from duplicates on the stable link");
        }
        cases++;

        // ================= MIGA-22 review 7: B-WIN-FAIL-ACCOUNTING =====================
        // A check that really started must produce exactly one non-Busy outcome that the
        // planner observes: UPD_ENVELOPE from a malformed envelope, an unexpected exception
        // escaping CheckAsync, an exception before the ordinary publication and a failing
        // subscriber must neither be lost (tight tick loop) nor be accounted twice.

        // ---- R9: HTML instead of a signed envelope -> one UPD_ENVELOPE outcome, then 24 h --
        {
            var htmlRoot = fixture.NewRoot();
            var htmlOptions = fixture.Options(htmlRoot);
            var htmlBody = Encoding.UTF8.GetBytes("<!doctype html><html><body>service maintenance</body></html>");
            var htmlHandler = new MutableBytesHandler(htmlBody, "text/html");
            var htmlNow = new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
            var htmlEvents = 0;
            UpdateCheckResult? htmlLast = null;
            using var htmlCoordinator = new UpdateCoordinator(htmlOptions, fixture.Store(htmlOptions), htmlHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                new UpdateLastCheckStore(Path.Combine(htmlRoot, "last-check.json")));
            htmlCoordinator.CheckFinished += result =>
            {
                if (result.Status == UpdateCheckStatus.Busy) return;
                Interlocked.Increment(ref htmlEvents);
                htmlLast = result;
            };
            using var htmlScheduler = new UpdateCheckScheduler(htmlCoordinator, () => htmlNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            htmlScheduler.Start();
            Check(SpinWait.SpinUntil(() => htmlEvents == 1, 8000),
                "HTML instead of a signed envelope: one check outcome is published");
            Check(htmlHandler.Calls == 1 && htmlScheduler.CompletedOutcomes == 1,
                "HTML: exactly one request and one accounted outcome");
            Check(htmlLast is { Status: UpdateCheckStatus.Failed } && htmlLast.Failure?.WireCode == "UPD_ENVELOPE",
                "HTML is the signed-envelope format failure");
            Check(htmlCoordinator.LastCheck is { Outcome: UpdateLastCheck.OutcomeFailed, WireCode: "UPD_ENVELOPE" },
                "the display-only last-check records the UPD_ENVELOPE outcome");
            Check(!htmlScheduler.Planner.LastWasNetworkFailure &&
                  htmlScheduler.Planner.ConsecutiveNetworkFailures == 0 &&
                  htmlScheduler.Planner.LastCompletedAt == htmlNow,
                "UPD_ENVELOPE is not a network failure and completes the attempt at the current clock");
            Check(htmlScheduler.Planner.RetryAt == htmlNow.AddHours(24) &&
                  !htmlScheduler.Planner.IsDue(htmlNow.AddHours(24).AddMilliseconds(-1)) &&
                  htmlScheduler.Planner.IsDue(htmlNow.AddHours(24)),
                "a non-network failure permits exactly the next daily attempt");
            Check(htmlScheduler.LastResult is { Status: UpdateCheckStatus.Failed } htmlResult &&
                  htmlResult.Failure?.WireCode == "UPD_ENVELOPE" && htmlResult.Candidate == null,
                "the scheduler exposes the single failed result");
            Thread.Sleep(400);
            Check(htmlHandler.Calls == 1 && htmlEvents == 1 && htmlScheduler.CompletedOutcomes == 1,
                "many ticks without a new request, event or accounting entry");
            htmlNow = htmlNow.AddHours(24);
            Check(SpinWait.SpinUntil(() => htmlHandler.Calls == 2 && htmlEvents == 2, 8000),
                "the next daily check runs once when the admissible deadline arrives");
            Check(htmlScheduler.CompletedOutcomes == 2 &&
                  htmlScheduler.Planner.RetryAt == htmlNow.AddHours(24),
                "the second UPD_ENVELOPE anchors the following daily deadline");
            Thread.Sleep(200);
            Check(htmlHandler.Calls == 2 && htmlEvents == 2,
                "no loop after the daily retry");
            cases++;
        }

        // ---- R10: a throwing handler is one network failure and follows 1/5/15/60 ----------
        {
            var ladderRoot = fixture.NewRoot();
            var ladderOptions = fixture.Options(ladderRoot);
            var ladderHandler = new CountingUnreachableHandler();
            var ladderNow = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
            var ladderEvents = 0;
            using var ladderCoordinator = new UpdateCoordinator(ladderOptions, fixture.Store(ladderOptions), ladderHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(ladderRoot, "last-check.json")));
            ladderCoordinator.CheckFinished += result =>
            {
                if (result.Status != UpdateCheckStatus.Busy) Interlocked.Increment(ref ladderEvents);
            };
            using var ladderScheduler = new UpdateCheckScheduler(ladderCoordinator, () => ladderNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            ladderScheduler.Start();
            Check(SpinWait.SpinUntil(() =>
                    ladderHandler.Calls == 1 && ladderEvents == 1 && ladderScheduler.CompletedOutcomes == 1, 8000),
                "a throwing handler is one completed network failure");
            Check(ladderScheduler.LastResult is { Status: UpdateCheckStatus.Failed } ladderFirst &&
                  ladderFirst.Failure?.WireCode == "UPD_SOURCE_UNREACHABLE" &&
                  ladderScheduler.Planner.LastWasNetworkFailure &&
                  ladderScheduler.Planner.ConsecutiveNetworkFailures == 1 &&
                  ladderScheduler.Planner.RetryAt == ladderNow.AddMinutes(1),
                "throwing handler: UPD_SOURCE_UNREACHABLE with the first 1 minute retry");
            Thread.Sleep(200);
            Check(ladderHandler.Calls == 1 && ladderScheduler.CompletedOutcomes == 1,
                "a throwing handler is not retried before its deadline");
            var ladderSteps = new (int Expected, int Advance)[] { (5, 1), (15, 5), (60, 15), (60, 60) };
            var ladderFailures = 1;
            foreach (var (expected, advance) in ladderSteps)
            {
                ladderNow = ladderNow.AddMinutes(advance);
                Check(SpinWait.SpinUntil(() =>
                        ladderHandler.Calls == ladderFailures + 1 && ladderScheduler.CompletedOutcomes == ladderFailures + 1, 8000),
                    $"network retry after {advance} minutes is requested once");
                ladderFailures++;
                Check(ladderScheduler.Planner.ConsecutiveNetworkFailures == ladderFailures &&
                      ladderScheduler.Planner.RetryAt == ladderNow.AddMinutes(expected),
                    $"throwing handler: next network retry in {expected} minutes");
                Thread.Sleep(150);
                Check(ladderHandler.Calls == ladderFailures && ladderEvents == ladderFailures,
                    $"no second request or event for the {advance} minute retry");
            }
            cases++;
        }

        // ---- R11: an exception before the ordinary publication keeps the real outcome -------
        {
            var lcRoot = fixture.NewRoot();
            var lcOptions = fixture.Options(lcRoot);
            var lcHandler = new MutableBytesHandler(fixture.Manifest());
            var lcNow = new DateTimeOffset(2026, 12, 19, 11, 0, 0, TimeSpan.Zero);
            var lcEvents = 0;
            UpdateCheckResult? lcLast = null;
            using var lcCoordinator = new UpdateCoordinator(lcOptions, fixture.Store(lcOptions), lcHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false),
                new UpdateLastCheckStore(Path.Combine(lcRoot, "last-check.json"),
                    () => throw new InvalidOperationException("last-check clock failed")));
            lcCoordinator.CheckFinished += result =>
            {
                if (result.Status == UpdateCheckStatus.Busy) return;
                Interlocked.Increment(ref lcEvents);
                lcLast = result;
            };
            using var lcScheduler = new UpdateCheckScheduler(lcCoordinator, () => lcNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            lcScheduler.Start();
            Check(SpinWait.SpinUntil(() => lcEvents == 1, 8000),
                "an exception before the ordinary outcome publication still publishes one outcome");
            Check(lcHandler.Calls == 1 && lcScheduler.CompletedOutcomes == 1 && lcLast != null &&
                  lcLast.Status == UpdateCheckStatus.UpdateAvailable &&
                  lcLast.Candidate?.Windows.ProductVersion == "1.3.36",
                "the verified update stays available when the display-only last-check clock throws");
            Check(lcCoordinator.CurrentOffer != null && lcCoordinator.LastCheck == null,
                "the verified offer is published; the failed display-only write leaves no last-check");
            Check(lcScheduler.Planner.DailyAnchor == lcNow && lcScheduler.Planner.RetryAt == null &&
                  !lcScheduler.Planner.IsDue(lcNow.AddHours(24).AddMilliseconds(-1)) &&
                  lcScheduler.Planner.IsDue(lcNow.AddHours(24)),
                "a successful outcome failed only in its side display write anchors the 24 h interval");
            Thread.Sleep(400);
            Check(lcHandler.Calls == 1 && lcEvents == 1 && lcScheduler.CompletedOutcomes == 1,
                "many ticks after the failing display write: no repeated request, event or accounting");
            cases++;
        }

        // ---- R12: a throwing CheckFinished subscriber is isolated and accounted once ---------
        {
            var subRoot = fixture.NewRoot();
            var subOptions = fixture.Options(subRoot);
            var subHandler = new MutableBytesHandler(fixture.Manifest());
            var subNow = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
            var throwingCalls = 0;
            var laterCalls = 0;
            UpdateCheckResult? laterLast = null;
            using var subCoordinator = new UpdateCoordinator(subOptions, fixture.Store(subOptions), subHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(subRoot, "last-check.json")));
            subCoordinator.CheckFinished += _ =>
            {
                Interlocked.Increment(ref throwingCalls);
                throw new InvalidOperationException("subscriber failed");
            };
            using var subScheduler = new UpdateCheckScheduler(subCoordinator, () => subNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            subCoordinator.CheckFinished += result =>
            {
                Interlocked.Increment(ref laterCalls);
                laterLast = result;
            };
            subScheduler.Start();
            Check(SpinWait.SpinUntil(() => subScheduler.CompletedOutcomes == 1 && laterCalls == 1, 8000),
                "a throwing CheckFinished subscriber does not prevent the scheduler or later subscribers");
            Check(throwingCalls == 1 && laterCalls == 1 && subHandler.Calls == 1,
                "each CheckFinished subscriber is called exactly once and the request is made once");
            Check(laterLast?.Status == UpdateCheckStatus.UpdateAvailable && subCoordinator.CurrentOffer != null &&
                  subCoordinator.LastCheck?.Outcome == UpdateLastCheck.OutcomeAvailable,
                "the real verified outcome is kept: the subscriber exception does not become UPD_INTERNAL");
            Check(subScheduler.Planner.DailyAnchor == subNow && subScheduler.Planner.RetryAt == null,
                "the single outcome anchors the 24 h interval");
            Thread.Sleep(400);
            Check(throwingCalls == 1 && laterCalls == 1 && subHandler.Calls == 1 &&
                  subScheduler.CompletedOutcomes == 1,
                "the throwing subscriber creates no retry loop and no duplicate event");
            cases++;
        }

        // ---- R13: a throwing OfferChanged subscriber does not change the check outcome ------
        {
            var ofRoot = fixture.NewRoot();
            var ofOptions = fixture.Options(ofRoot);
            var ofHandler = new MutableBytesHandler(fixture.Manifest());
            var ofNow = new DateTimeOffset(2026, 12, 19, 12, 30, 0, TimeSpan.Zero);
            var offerSubscriberCalls = 0;
            var ofEvents = 0;
            UpdateCheckResult? ofLast = null;
            using var ofCoordinator = new UpdateCoordinator(ofOptions, fixture.Store(ofOptions), ofHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(ofRoot, "last-check.json")));
            ofCoordinator.OfferChanged += () =>
            {
                Interlocked.Increment(ref offerSubscriberCalls);
                throw new InvalidOperationException("offer subscriber failed");
            };
            ofCoordinator.CheckFinished += result =>
            {
                if (result.Status == UpdateCheckStatus.Busy) return;
                Interlocked.Increment(ref ofEvents);
                ofLast = result;
            };
            using var ofScheduler = new UpdateCheckScheduler(ofCoordinator, () => ofNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            ofScheduler.Start();
            Check(SpinWait.SpinUntil(() => ofEvents == 1, 8000),
                "a throwing OfferChanged subscriber does not lose the check outcome");
            Check(ofHandler.Calls == 1 && offerSubscriberCalls == 1 && ofScheduler.CompletedOutcomes == 1 &&
                  ofLast?.Status == UpdateCheckStatus.UpdateAvailable && ofCoordinator.CurrentOffer != null,
                "the verified offer and its single event survive the failing offer notification");
            Check(ofScheduler.Planner.DailyAnchor == ofNow && ofScheduler.Planner.RetryAt == null,
                "the offer subscriber exception is not a failure outcome");
            Thread.Sleep(400);
            Check(ofHandler.Calls == 1 && ofEvents == 1 && ofScheduler.CompletedOutcomes == 1,
                "no loop after the offer subscriber exception");
            cases++;
        }

        // ---- R14: an exception outside the old try (source refresh) becomes one outcome ------
        {
            var stRoot = fixture.NewRoot();
            var stOptions = fixture.Options(stRoot);
            var stHandler = new MutableBytesHandler(Encoding.UTF8.GetBytes("never fetched"), "text/html");
            var stStore = new ThrowingReadSourceStore();
            var stNow = new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.Zero);
            var stEvents = 0;
            UpdateCheckResult? stLast = null;
            using var stCoordinator = new UpdateCoordinator(stOptions, fixture.Store(stOptions), stHandler, stStore,
                new UpdateLastCheckStore(Path.Combine(stRoot, "last-check.json")));
            stCoordinator.CheckFinished += result =>
            {
                if (result.Status == UpdateCheckStatus.Busy) return;
                Interlocked.Increment(ref stEvents);
                stLast = result;
            };
            using var stScheduler = new UpdateCheckScheduler(stCoordinator, () => stNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            stStore.ThrowOnReadSelection = true;
            stScheduler.Start();
            Check(SpinWait.SpinUntil(() => stEvents == 1, 8000),
                "a source-store exception before the guarded fetch still becomes one outcome");
            Check(stStore.ThrowCount == 1 && stHandler.Calls == 0 && stScheduler.CompletedOutcomes == 1 &&
                  stLast?.Status == UpdateCheckStatus.Failed && stLast.Failure?.WireCode == "UPD_INTERNAL",
                "the outside-try store exception is accounted once as UPD_INTERNAL without any HTTP request");
            Check(!stScheduler.Planner.LastWasNetworkFailure &&
                  stScheduler.Planner.RetryAt == stNow.AddHours(24),
                "the outside-try failure moves the next check to the normal 24 h deadline");
            Thread.Sleep(400);
            Check(stStore.ThrowCount == 1 && stEvents == 1 && stScheduler.CompletedOutcomes == 1 &&
                  stHandler.Calls == 0,
                "no repeated check after the outside-try failure");
            cases++;
        }

        // ---- R15: an exception escaping CheckAsync on the recovery attempt is one failure ----
        {
            var rcRoot = fixture.NewRoot();
            var rcOptions = fixture.Options(rcRoot);
            var rcHandler = new CountingUnreachableHandler();
            var rcNow = new DateTimeOffset(2026, 12, 19, 14, 0, 0, TimeSpan.Zero);
            var rcEvents = 0;
            var rcThrown = 0;
            var throwOnRecovery = false;
            using var rcCoordinator = new UpdateCoordinator(rcOptions, fixture.Store(rcOptions), rcHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(rcRoot, "last-check.json")));
            rcCoordinator.CheckFinished += result =>
            {
                if (result.Status != UpdateCheckStatus.Busy) Interlocked.Increment(ref rcEvents);
            };
            using var rcScheduler = new UpdateCheckScheduler(rcCoordinator, () => rcNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100),
                token =>
                {
                    if (throwOnRecovery)
                    {
                        Interlocked.Increment(ref rcThrown);
                        throw new InvalidOperationException("unexpected check failure");
                    }
                    return rcCoordinator.CheckAsync(token);
                });
            rcScheduler.Start();
            Check(SpinWait.SpinUntil(() =>
                    rcHandler.Calls == 1 && rcEvents == 1 && rcScheduler.Planner.LastWasNetworkFailure, 8000),
                "the startup network failure is observed before the throwing recovery");
            Check(rcScheduler.CompletedOutcomes == 1 && rcScheduler.Planner.RetryAt == rcNow.AddMinutes(1),
                "the startup network failure is accounted once with the 1 minute ladder");
            rcNow = rcNow.AddSeconds(30);
            throwOnRecovery = true;
            rcScheduler.ObserveNetworkAvailability(false);
            rcScheduler.ObserveNetworkAvailability(true);
            Check(rcScheduler.RecoveryArmedAt == rcNow.AddMilliseconds(100),
                "the restored network arms one recovery check at the stability deadline");
            rcNow = rcNow.AddMilliseconds(100);
            Check(SpinWait.SpinUntil(() => rcScheduler.CompletedOutcomes == 2, 8000),
                "the recovery attempt that throws out of CheckAsync is accounted once");
            Check(rcThrown == 1 && rcHandler.Calls == 1 && rcEvents == 1,
                "the throwing recovery produces no HTTP request and no extra event");
            Check(rcScheduler.LastResult is { Status: UpdateCheckStatus.Failed } rcLast &&
                  rcLast.Failure?.WireCode == "UPD_INTERNAL" &&
                  !rcScheduler.Planner.LastWasNetworkFailure &&
                  rcScheduler.Planner.ConsecutiveNetworkFailures == 0 &&
                  rcScheduler.Planner.RetryAt == rcNow.AddHours(24),
                "the escaping exception is one non-network UPD_INTERNAL outcome, not an endless recovery");
            Check(rcScheduler.RecoveryArmedAt == null,
                "the consumed recovery is not restored on top of the accounted failure");
            Thread.Sleep(400);
            Check(rcThrown == 1 && rcHandler.Calls == 1 && rcScheduler.CompletedOutcomes == 2,
                "no recovery retry loop after the throwing attempt");
            rcScheduler.ObserveNetworkAvailability(true);
            Thread.Sleep(100);
            Check(rcThrown == 1 && rcScheduler.RecoveryArmedAt == null,
                "duplicate availability does not re-arm a recovery after the accounted failure");
            cases++;
        }

        // ---- R16: a manual check inside the 24 h deferral is never gated --------------------
        {
            var mcRoot = fixture.NewRoot();
            var mcOptions = fixture.Options(mcRoot);
            var mcHandler = new MutableBytesHandler(
                Encoding.UTF8.GetBytes("<html>not a manifest</html>"), "text/html");
            var mcNow = new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);
            var mcEvents = 0;
            UpdateCheckResult? mcLast = null;
            using var mcCoordinator = new UpdateCoordinator(mcOptions, fixture.Store(mcOptions), mcHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(mcRoot, "last-check.json")));
            mcCoordinator.CheckFinished += result =>
            {
                if (result.Status == UpdateCheckStatus.Busy) return;
                Interlocked.Increment(ref mcEvents);
                mcLast = result;
            };
            using var mcScheduler = new UpdateCheckScheduler(mcCoordinator, () => mcNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            mcScheduler.Start();
            Check(SpinWait.SpinUntil(() => mcEvents == 1 && mcScheduler.CompletedOutcomes == 1 &&
                  !mcCoordinator.CheckGate.IsBusy, 8000) &&
                  mcHandler.Calls == 1 && mcScheduler.Planner.RetryAt == mcNow.AddHours(24),
                "after UPD_INTERNAL the automatic retry is deferred by 24 h and the check has released the gate");
            var failedAt = mcNow;
            mcNow = failedAt.AddMinutes(5);
            mcHandler.Data = fixture.Manifest();
            mcHandler.MediaType = null;
            var manual = await mcCoordinator.CheckAsync(CancellationToken.None);
            Check(manual.Status == UpdateCheckStatus.UpdateAvailable && mcHandler.Calls == 2 &&
                  mcEvents == 2 && mcScheduler.CompletedOutcomes == 2 && mcLast?.Status == UpdateCheckStatus.UpdateAvailable,
                "a manual check inside the 24 h deferral is not gated and is accounted once");
            Check(mcScheduler.Planner.DailyAnchor == mcNow && mcScheduler.Planner.RetryAt == null &&
                  mcScheduler.Planner.NextCheckAt(mcNow) == mcNow.AddHours(24),
                "the manual success anchors the next automatic check 24 h from now");
            mcNow = failedAt.AddHours(24);
            Thread.Sleep(250);
            Check(mcHandler.Calls == 2,
                "the superseded earlier deadline does not start an automatic check");
            mcNow = failedAt.AddMinutes(5).AddHours(24);
            Check(SpinWait.SpinUntil(() => mcHandler.Calls == 3 && mcEvents == 3, 8000),
                "the automatic check runs at the deadline anchored by the manual success");
            Check(mcScheduler.CompletedOutcomes == 3 && mcScheduler.Planner.DailyAnchor == mcNow,
                "the manual-anchored automatic outcome is accounted once");
            cases++;
        }

        // ---- R17: Busy, a stale context and normal cancellation are not error outcomes ------
        {
            var busyRoot = fixture.NewRoot();
            var busyOptions = fixture.Options(busyRoot);
            var busyHandler = new MutableBytesHandler(fixture.Manifest());
            var busyNow = new DateTimeOffset(2026, 12, 19, 16, 0, 0, TimeSpan.Zero);
            var busyEvents = 0;
            using var busyCoord = new UpdateCoordinator(busyOptions, fixture.Store(busyOptions), busyHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(busyRoot, "last-check.json")));
            busyCoord.CheckFinished += result =>
            {
                if (result.Status != UpdateCheckStatus.Busy) Interlocked.Increment(ref busyEvents);
            };
            using var busySch = new UpdateCheckScheduler(busyCoord, () => busyNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            Check(busyCoord.CheckGate.TryBegin(), "the shared gate can be held like a manual check");
            busySch.Start();
            Thread.Sleep(250);
            Check(busyHandler.Calls == 0 && busyEvents == 0 && busySch.CompletedOutcomes == 0 &&
                  busySch.Planner.InitialCheckDue && busySch.LastResult == null,
                "Busy is not an outcome: no request, event, accounting or deadline change");
            busyCoord.CheckGate.End();
            Check(SpinWait.SpinUntil(() =>
                    busyHandler.Calls == 1 && busyEvents == 1 && busySch.CompletedOutcomes == 1, 8000),
                "after the gate is released the due check runs once and is accounted once");
            Check(busySch.Planner.DailyAnchor == busyNow && busySch.Planner.RetryAt == null,
                "the single post-Busy outcome anchors the daily interval");
            cases++;
        }

        {
            var staleRoot = fixture.NewRoot();
            var staleOptions = fixture.Options(staleRoot);
            var staleHandler = new GatedHandler(fixture.Manifest());
            var staleNow = new DateTimeOffset(2026, 12, 19, 17, 0, 0, TimeSpan.Zero);
            var staleEvents = 0;
            UpdateCheckResult? staleLast = null;
            using var staleCoord = new UpdateCoordinator(staleOptions, fixture.Store(staleOptions), staleHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(staleRoot, "last-check.json")));
            staleCoord.CheckFinished += result =>
            {
                if (result.Status == UpdateCheckStatus.Busy) return;
                Interlocked.Increment(ref staleEvents);
                staleLast = result;
            };
            using var staleSch = new UpdateCheckScheduler(staleCoord, () => staleNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            staleSch.Start();
            Check(staleHandler.Started.Task.Wait(5000), "the startup check is held in flight");
            staleCoord.SaveSiteSource("https://mirror.example.org");
            staleHandler.Release.TrySetResult(true);
            Check(SpinWait.SpinUntil(() => staleSch.CompletedOutcomes == 1 && staleEvents == 1, 8000),
                "the superseded Busy result is not an outcome: the next check on the new source is accounted once");
            Check(staleHandler.Calls == 2 && staleLast?.Status == UpdateCheckStatus.UpdateAvailable &&
                  staleLast.Candidate != null && staleSch.Planner.DailyAnchor == staleNow &&
                  !staleSch.Planner.LastWasNetworkFailure,
                "a stale context does not become an error; the fresh check result is the single outcome");
            Thread.Sleep(200);
            Check(staleHandler.Calls == 2 && staleEvents == 1 && staleSch.CompletedOutcomes == 1,
                "no duplicate outcome or request after the stale context result");
            cases++;
        }

        {
            var cancelRoot = fixture.NewRoot();
            var cancelOptions = fixture.Options(cancelRoot);
            var cancelHandler = new GatedHandler(fixture.Manifest());
            var cancelNow = new DateTimeOffset(2026, 12, 19, 18, 0, 0, TimeSpan.Zero);
            var cancelEvents = 0;
            using var cancelCoord = new UpdateCoordinator(cancelOptions, fixture.Store(cancelOptions), cancelHandler,
                new InMemoryUpdateSourceStore(preferGitHubOnOfficial: false), new UpdateLastCheckStore(Path.Combine(cancelRoot, "last-check.json")));
            cancelCoord.CheckFinished += result =>
            {
                if (result.Status != UpdateCheckStatus.Busy) Interlocked.Increment(ref cancelEvents);
            };
            using var cancelScheduler = new UpdateCheckScheduler(cancelCoord, () => cancelNow, () => true,
                TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            using (var cancelCts = new CancellationTokenSource())
            {
                var cancelPending = cancelCoord.CheckAsync(cancelCts.Token);
                Check(cancelHandler.Started.Task.Wait(5000), "the manual check is in flight");
                cancelCts.Cancel();
                try
                {
                    _ = await cancelPending;
                    throw new Exception("a cancelled check must not produce a result");
                }
                catch (OperationCanceledException) { }
            }
            Check(cancelEvents == 0 && cancelCoord.LastCheck == null &&
                  cancelScheduler.CompletedOutcomes == 0 && cancelScheduler.Planner.InitialCheckDue,
                "normal cancellation is not an error outcome, not an event and does not move the schedule");
            Check(!cancelCoord.CheckGate.IsBusy, "the cancelled check releases the shared gate");
            cancelHandler.Release.TrySetResult(true);
            var afterCancel = await cancelCoord.CheckAsync(CancellationToken.None);
            Check(afterCancel.Status == UpdateCheckStatus.UpdateAvailable && cancelEvents == 1 &&
                  cancelScheduler.CompletedOutcomes == 1 && cancelScheduler.Planner.DailyAnchor == cancelNow,
                "a normal check after the cancellation is accounted once as the real outcome");
            cases++;
        }

        // ---- v2 confirmation text: cached package vs download, warnings preserved ----------
        {
            var confirmSize = 12_345_678L;
            var textDownload = UpdateTexts.ConfirmMessage(confirmSize, pendingReboot: false);
            var textCached = UpdateTexts.ConfirmMessage(confirmSize, pendingReboot: false, packageCached: true);
            Check(textDownload.StartsWith($"Скачается {UpdateTexts.FormatSize(confirmSize)}.\n", StringComparison.Ordinal) &&
                  !textDownload.Contains("Пакет уже скачан.", StringComparison.Ordinal),
                "a missing package keeps the download promise and its size");
            Check(textCached.StartsWith("Пакет уже скачан.\n", StringComparison.Ordinal) &&
                  !textCached.Contains("Скачается ", StringComparison.Ordinal),
                "a usable cached package changes the promise to «Пакет уже скачан.» with no download text");
            Check(UpdateTexts.ConfirmAcceptFor(false) == UpdateTexts.ConfirmAccept &&
                  UpdateTexts.ConfirmAcceptFor(false) == "Скачать и установить" &&
                  UpdateTexts.ConfirmAcceptFor(true) == UpdateTexts.ConfirmAcceptCached &&
                  UpdateTexts.ConfirmAcceptFor(true) == "Установить",
                "the explicit action is «Установить» only for a cached package");
            var textDownloadWarn = UpdateTexts.ConfirmMessage(confirmSize, pendingReboot: true);
            var textCachedWarn = UpdateTexts.ConfirmMessage(confirmSize, pendingReboot: true, packageCached: true);
            Check(textDownloadWarn.Contains("Во время обновления VPN может временно отключиться.\n", StringComparison.Ordinal) &&
                  textDownloadWarn.Contains("Windows ожидает перезагрузки", StringComparison.Ordinal) &&
                  textCachedWarn.EndsWith(textDownloadWarn[(textDownloadWarn.IndexOf('\n') + 1)..], StringComparison.Ordinal),
                "tunnel and pending-reboot warnings are identical in both confirmation branches");
            cases++;
        }

        // ---- v2 cache criteria: current candidate + exact size + SHA-256 --------------------
        {
            var cacheRulesRoot = fixture.NewRoot();
            var cacheRulesOptions = fixture.Options(cacheRulesRoot);
            var cacheRulesBytes = Encoding.UTF8.GetBytes("MIGA-22 cached package fixture, not an MSI");
            var cacheRulesSha = Convert.ToHexString(SHA256.HashData(cacheRulesBytes)).ToLowerInvariant();
            var cacheRulesCandidate = fixture.Verify(fixture.Manifest(), cacheRulesOptions) with
            {
                Artifact = new UpdateArtifact("msi",
                    "https://45.90.16.221/update/releases/1.3.36/MIGA-1.3.36-x64.msi",
                    cacheRulesBytes.Length, cacheRulesSha, null)
            };
            var cacheRulesTarget = UpdatePackageCache.TargetPath(cacheRulesCandidate, cacheRulesOptions);
            Check(cacheRulesTarget == Path.Combine(cacheRulesOptions.UpdatesRoot, "1.3.36", "MIGA-1.3.36-x64.msi"),
                "the cache target is the downloader's staging path for the current product version");
            Check(!UpdatePackageCache.HasExpectedFileSize(cacheRulesCandidate, cacheRulesOptions) &&
                  !UpdatePackageCache.IsUsable(cacheRulesCandidate, cacheRulesOptions) &&
                  !await UpdatePackageCache.IsUsableAsync(cacheRulesCandidate, cacheRulesOptions),
                "a missing package is not a cached package");
            Directory.CreateDirectory(Path.GetDirectoryName(cacheRulesTarget)!);
            File.WriteAllBytes(cacheRulesTarget, cacheRulesBytes[..^1]);
            Check(!UpdatePackageCache.HasExpectedFileSize(cacheRulesCandidate, cacheRulesOptions) &&
                  !UpdatePackageCache.IsUsable(cacheRulesCandidate, cacheRulesOptions),
                "a file of the wrong size is not a cached package");
            var cacheRulesWrong = new byte[cacheRulesBytes.Length];
            cacheRulesBytes.CopyTo(cacheRulesWrong, 0);
            cacheRulesWrong[0] ^= 0x7f;
            File.WriteAllBytes(cacheRulesTarget, cacheRulesWrong);
            Check(UpdatePackageCache.HasExpectedFileSize(cacheRulesCandidate, cacheRulesOptions) &&
                  !UpdatePackageCache.IsUsable(cacheRulesCandidate, cacheRulesOptions) &&
                  !await UpdatePackageCache.IsUsableAsync(cacheRulesCandidate, cacheRulesOptions),
                "a same-size file with a wrong SHA-256 is not a cached package");
            File.WriteAllBytes(cacheRulesTarget, cacheRulesBytes);
            Check(UpdatePackageCache.IsUsable(cacheRulesCandidate, cacheRulesOptions) &&
                  await UpdatePackageCache.IsUsableAsync(cacheRulesCandidate, cacheRulesOptions),
                "the exact candidate bytes with the signed size and SHA-256 are a cached package");
            var cacheRulesOtherVersion = cacheRulesCandidate with
            {
                Windows = cacheRulesCandidate.Windows with { ProductVersion = "1.3.37" }
            };
            var cacheRulesOtherKind = cacheRulesCandidate with
            {
                Artifact = cacheRulesCandidate.Artifact with { Kind = "msp" }
            };
            Check(UpdatePackageCache.TargetPath(cacheRulesOtherVersion, cacheRulesOptions) != cacheRulesTarget &&
                  !UpdatePackageCache.IsUsable(cacheRulesOtherVersion, cacheRulesOptions) &&
                  UpdatePackageCache.TargetPath(cacheRulesOtherKind, cacheRulesOptions) != cacheRulesTarget &&
                  !UpdatePackageCache.IsUsable(cacheRulesOtherKind, cacheRulesOptions),
                "a different target version or artifact kind never reuses the file of the current candidate");
            Check(!UpdatePackageCache.IsUsable(cacheRulesCandidate, fixture.Options(fixture.NewRoot())),
                "a file under another updates root is not this candidate's cache");
            cases++;
        }

        // ---- v2 downloader: cached-only consent never turns into a silent download ---------
        {
            var cacheGateRoot = fixture.NewRoot();
            var cacheGateOptions = fixture.Options(cacheGateRoot);
            var cacheGateBytes = Encoding.UTF8.GetBytes("MIGA-22 cached-only consent fixture bytes");
            var cacheGateSha = Convert.ToHexString(SHA256.HashData(cacheGateBytes)).ToLowerInvariant();
            var cacheGateCandidate = fixture.Verify(fixture.Manifest(), cacheGateOptions) with
            {
                Artifact = new UpdateArtifact("msi",
                    "https://45.90.16.221/update/releases/1.3.36/MIGA-1.3.36-x64.msi",
                    cacheGateBytes.Length, cacheGateSha, null)
            };
            var cacheGateTarget = UpdatePackageCache.TargetPath(cacheGateCandidate, cacheGateOptions);
            Directory.CreateDirectory(Path.GetDirectoryName(cacheGateTarget)!);
            File.WriteAllBytes(cacheGateTarget, cacheGateBytes);
            using var cacheGateHttp = new MutableBytesHandler(cacheGateBytes);
            var cacheGateDownloader = new PackageDownloader(cacheGateOptions, new HttpClient(cacheGateHttp));
            var cachedPackage = await cacheGateDownloader.DownloadAsync(cacheGateCandidate, null,
                CancellationToken.None, allowNetworkDownload: false);
            Check(cachedPackage.Path == cacheGateTarget && cachedPackage.Size == cacheGateBytes.Length &&
                  cachedPackage.Sha256 == cacheGateSha && cacheGateHttp.Calls == 0,
                "a cached-only download consent returns the verified cache without any HTTP request");
            var cachedAgain = await cacheGateDownloader.DownloadAsync(cacheGateCandidate, null, CancellationToken.None);
            Check(cachedAgain.Sha256 == cacheGateSha && cacheGateTarget == cachedAgain.Path && cacheGateHttp.Calls == 0,
                "the normal download path reuses exactly the same verified cache without any HTTP request");

            var gateWrong = new byte[cacheGateBytes.Length];
            cacheGateBytes.CopyTo(gateWrong, 0);
            gateWrong[1] ^= 0x55;
            File.WriteAllBytes(cacheGateTarget, gateWrong);
            try
            {
                _ = await cacheGateDownloader.DownloadAsync(cacheGateCandidate, null, CancellationToken.None,
                    allowNetworkDownload: false);
                throw new Exception("cached-only consent downloaded after the cached bytes changed");
            }
            catch (UpdateFailure cacheLost) when (cacheLost.WireCode == UpdatePackageCache.LostWireCode) { }
            Check(cacheGateHttp.Calls == 0 && File.Exists(cacheGateTarget) &&
                  !File.Exists(cacheGateTarget + ".partial"),
                "a corrupted cache is refused without network or partial files when only the cached install was confirmed");
            Check(UpdateTexts.ForWireCode(UpdatePackageCache.LostWireCode) == UpdateTexts.PackageCacheLost,
                "UPD_CACHE_LOST has a user-facing explanation that no download was started");

            File.Delete(cacheGateTarget);
            try
            {
                _ = await cacheGateDownloader.DownloadAsync(cacheGateCandidate, null, CancellationToken.None,
                    allowNetworkDownload: false);
                throw new Exception("cached-only consent downloaded after the cache disappeared");
            }
            catch (UpdateFailure cacheLost) when (cacheLost.WireCode == UpdatePackageCache.LostWireCode) { }
            Check(cacheGateHttp.Calls == 0, "a missing cache is refused without network when only install was confirmed");

            var downloadedAgain = await cacheGateDownloader.DownloadAsync(cacheGateCandidate, null,
                CancellationToken.None);
            Check(cacheGateHttp.Calls == 1 && UpdatePackageCache.IsUsable(cacheGateCandidate, cacheGateOptions) &&
                  downloadedAgain.Sha256 == cacheGateSha && downloadedAgain.Path == cacheGateTarget,
                "after an explicit download consent the same candidate is downloaded and published normally");
            cases++;
        }

        Console.WriteLine($"MIGA-22 notification tests: {cases} case groups passed");
        return cases;
    }

    private sealed class MutableBytesHandler(byte[] data, string? mediaType = null) : HttpMessageHandler
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);
        public byte[] Data { get; set; } = data;
        public string? MediaType { get; set; } = mediaType;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            var content = new ByteArrayContent(Data);
            content.Headers.ContentLength = Data.Length;
            if (MediaType != null)
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(MediaType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>Source store that can be switched to throw on the check-time refresh (outside
    /// the guarded fetch) after the coordinator has been constructed.</summary>
    private sealed class ThrowingReadSourceStore : IUpdateSourceStore
    {
        private readonly InMemoryUpdateSourceStore inner = new();
        private int throwCount;

        public bool ThrowOnReadSelection;
        public int ThrowCount => Volatile.Read(ref throwCount);

        public UpdateSourceChoice? ReadSelection()
        {
            if (ThrowOnReadSelection)
            {
                Interlocked.Increment(ref throwCount);
                throw new InvalidOperationException("update source store is unavailable");
            }
            return inner.ReadSelection();
        }

        public UpdateSourceChoice? ReadSeed() => inner.ReadSeed();
        public void SaveSite(string origin) => inner.SaveSite(origin);
        public void SaveOfficial() => inner.SaveOfficial();
        public void SaveAdoptedSeed(string origin) => inner.SaveAdoptedSeed(origin);
    }

    private sealed class GatedHandler(byte[] data) : HttpMessageHandler
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            var content = new ByteArrayContent(data);
            content.Headers.ContentLength = data.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("no route to host");
    }

    private sealed class CountingUnreachableHandler : HttpMessageHandler
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            throw new HttpRequestException("no route to host");
        }
    }

    /// <summary>
    /// Keeps one check in flight inside its HTTP request until the test releases it, then
    /// fails the request like an unreachable source (a real FAILED_NETWORK outcome).
    /// </summary>
    private sealed class GatedUnreachableHandler : HttpMessageHandler
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Started.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken);
            throw new HttpRequestException("no route to host");
        }
    }

    private static RecoveryStartResult StartWithSimulatedReadiness(Fixture fixture, TimeSpan launchDelay,
        TimeSpan? timeout = null, int installerPidInReadiness = 1234)
    {
        var options = fixture.Options(fixture.NewRoot(), recoveryReadyTimeout: timeout);
        Directory.CreateDirectory(options.InstallDirectory);
        int helperPid = 0;
        UpdateRecoveryHost.ProcessStartOverride = info =>
        {
            var helper = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 20 127.0.0.1 >nul",
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new Exception("test recovery process did not start");
            helperPid = helper.Id;
            Thread.Sleep(launchDelay);
            var readyArgIndex = info.Arguments.IndexOf(" --ready ", StringComparison.Ordinal);
            var readyArgument = info.Arguments[(readyArgIndex + " --ready ".Length)..];
            var readyFile = readyArgument.Split('"')[1];
            File.WriteAllText(readyFile, JsonSerializer.Serialize(new
            {
                recovery_pid = helperPid,
                installer_pid = installerPidInReadiness,
                wait_ok = true
            }));
            return helper;
        };
        try
        {
            return UpdateRecoveryHost.Start(options, new UpdateMarker { To = "1.3.36" }, 1234, 1,
                hardenDirectory: false);
        }
        finally
        {
            UpdateRecoveryHost.ProcessStartOverride = null;
            if (helperPid != 0)
            {
                try
                {
                    using var helper = Process.GetProcessById(helperPid);
                    if (!helper.HasExited) helper.Kill(entireProcessTree: true);
                    helper.WaitForExit(3000);
                }
                catch (ArgumentException) { }
            }
        }
    }

    /// <summary>
    /// Real downloader regressions: the FileStream must be closed before File.Move,
    /// valid bytes publish exactly one MSI with the manifest SHA, a wrong hash publishes
    /// nothing, and a local rename failure is UPD_FILE (not UPD_FETCH) with .partial removed.
    /// </summary>
    private static async Task<int> DownloaderTestsAsync(Fixture fixture)
    {
        var added = 0;
        var bytes = Encoding.UTF8.GetBytes("MIGA-1.3.36-downloader-test");
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var baseCandidate = fixture.Verify(fixture.Manifest());
        var candidate = baseCandidate with
        {
            Artifact = new UpdateArtifact("msi",
                "https://45.90.16.221/miga-1336/MIGA-1.3.36-x64.msi", bytes.Length, sha, null)
        };

        var options = fixture.Options(fixture.NewRoot());
        var target = Path.Combine(options.UpdatesRoot, "1.3.36", "MIGA-1.3.36-x64.msi");
        using (var http = new HttpClient(new BytesHandler(bytes)))
        {
            var downloader = new PackageDownloader(options, http);
            var package = await downloader.DownloadAsync(candidate, null, CancellationToken.None);
            fixture.Equal(target, package.Path, "download package path");
            fixture.Equal(bytes.Length, package.Size, "download package size");
            fixture.Equal(sha, package.Sha256, "download package sha256");
            if (!File.Exists(target))
                throw new Exception("downloaded package was not published");
            fixture.Equal(sha, InstalledRelease.HashFile(target), "published file sha256");
            if (File.Exists(target + ".partial"))
                throw new Exception(".partial remained after a successful publish");
        }
        added++;

        var badOptions = fixture.Options(fixture.NewRoot());
        var badTarget = Path.Combine(badOptions.UpdatesRoot, "1.3.36", "MIGA-1.3.36-x64.msi");
        var badCandidate = candidate with { Artifact = candidate.Artifact with { Sha256 = new string('f', 64) } };
        using (var http = new HttpClient(new BytesHandler(bytes)))
        {
            var downloader = new PackageDownloader(badOptions, http);
            try
            {
                _ = await downloader.DownloadAsync(badCandidate, null, CancellationToken.None);
                throw new Exception("download accepted a wrong hash");
            }
            catch (UpdateFailure failure) when (failure.WireCode == "UPD_HASH") { }
        }
        if (File.Exists(badTarget))
            throw new Exception("wrong-hash download left a final package");
        if (File.Exists(badTarget + ".partial"))
            throw new Exception("wrong-hash download left a .partial file");
        added++;

        var fileOptions = fixture.Options(fixture.NewRoot());
        var blockedTarget = Path.Combine(fileOptions.UpdatesRoot, "1.3.36", "MIGA-1.3.36-x64.msi");
        Directory.CreateDirectory(blockedTarget);
        using (var http = new HttpClient(new BytesHandler(bytes)))
        {
            var downloader = new PackageDownloader(fileOptions, http);
            try
            {
                _ = await downloader.DownloadAsync(candidate, null, CancellationToken.None);
                throw new Exception("download accepted a rename onto a directory");
            }
            catch (UpdateFailure failure) when (failure.WireCode == "UPD_FILE") { }
        }
        if (File.Exists(blockedTarget + ".partial"))
            throw new Exception("local file failure left a .partial file");
        added++;
        await RetentionTestsAsync(fixture, candidate);
        return added + 1;
    }

    private static async Task RetentionTestsAsync(Fixture fixture, UpdateCandidate template)
    {
        var options = fixture.Options(fixture.NewRoot());
        using var handler = new MutableBytesHandler([]);
        using var client = new HttpClient(handler);
        var downloader = new PackageDownloader(options, client);
        var token = CancellationToken.None;

        UpdateCandidate Offer(int build, string kind = "msi")
        {
            var data = handler.Data = Enumerable.Repeat((byte)build, 1000 + build).ToArray();
            return template with
            {
                Windows = template.Windows with { ProductVersion = $"1.3.{build}" },
                Artifact = template.Artifact with
                {
                    Kind = kind, Size = data.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()
                }
            };
        }
        void Inventory(DownloadedPackage expected)
        {
            var files = new DirectoryInfo(options.UpdatesRoot).GetFiles("*", SearchOption.AllDirectories)
                .Where(f => f.Extension is ".msi" or ".msp" or ".partial").ToList();
            if (files.Count != 1 || files[0].FullName != expected.Path || files[0].Length != expected.Size ||
                InstalledRelease.HashFile(expected.Path) != expected.Sha256) throw new Exception("invalid cache inventory");
            Console.WriteLine($"PASS {expected.Version} {expected.Kind} files={files.Count} bytes={expected.Size} sha256={expected.Sha256}");
        }

        var first = await downloader.DownloadAsync(Offer(36), null, token);
        Inventory(first);
        var second = Offer(37, "msp");
        var parallel = await Task.WhenAll(downloader.DownloadAsync(second, null, token),
            new PackageDownloader(options, client).DownloadAsync(second, null, token));
        fixture.Equal(2, handler.Calls, "parallel requests reuse verified bytes");
        Inventory(parallel[0]);
        var third = Offer(38);
        DownloadedPackage latest;
        using (File.Open(parallel[0].Path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            latest = await downloader.DownloadAsync(third, null, token);
            if (!File.Exists(parallel[0].Path)) throw new Exception("deleted busy package");
        }
        var orphan = first.Path + ".partial";
        File.WriteAllBytes(orphan, [0xd0, 0xcf, 0x11]);
        var support = Path.Combine(Path.GetDirectoryName(first.Path)!, "result.json");
        File.WriteAllText(support, "keep");
        await PackageMaintenance.RecoverAsync(options, token);
        Inventory(latest);
        fixture.Equal("keep", File.ReadAllText(support), "support file");
        await downloader.DownloadAsync(third, null, token, false);
        fixture.Equal(3, handler.Calls, "repeat no network");

        var corrupt = Offer(39);
        handler.Data[0]++;
        try { await downloader.DownloadAsync(corrupt, null, token); throw new Exception("corrupt accepted"); }
        catch (UpdateFailure error) when (error.WireCode == "UPD_HASH") { }
        Inventory(latest);
        using (var cancel = new CancellationTokenSource())
        {
            var next = Offer(40);
            try { await downloader.DownloadAsync(next, new CancelProgress(cancel), cancel.Token); throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) { }
        }
        Inventory(latest);
        using (var gate = await PackageMaintenance.AcquireAsync(options, token))
        using (var cancel = new CancellationTokenSource(50))
        {
            try { await downloader.DownloadAsync(third, null, cancel.Token); throw new Exception("lock ignored"); }
            catch (OperationCanceledException) { }
        }
        // The last verified package remains available after a failed installation,
        // including a retry after rollback. The current manifest still controls reuse.
        UpdateMarkerStore.Write(options, new UpdateMarker { Package = latest.Path, PackageSha256 = latest.Sha256,
            To = latest.Version, RecoveryComplete = true, Outcome = UpdateOutcomes.Failed, InstallerExitCode = 1603 });
        await PackageMaintenance.RecoverAsync(options, token);
        var beforeRetry = handler.Calls;
        Inventory(await downloader.DownloadAsync(third, null, token, false));
        fixture.Equal(beforeRetry, handler.Calls, "rollback retry avoids network");
        var truncated = Offer(41);
        handler.Data = handler.Data[..10];
        try { await downloader.DownloadAsync(truncated, null, token); throw new Exception("truncated accepted"); }
        catch (UpdateFailure error) when (error.WireCode == "UPD_SIZE") { }
        Inventory(latest);
        // Inject ERROR_DISK_FULL at the last progress callback, after the
        // partial has been written but before commit. Never fill the host drive.
        try
        {
            await downloader.DownloadAsync(Offer(42), new DiskFullProgress(), token);
            throw new Exception("disk-full error ignored");
        }
        catch (UpdateFailure error) when (error.WireCode == "UPD_FILE") { }
        Inventory(latest);
        var collision = Offer(43);
        var collisionPath = UpdatePackageCache.TargetPath(collision, options);
        Directory.CreateDirectory(Path.GetDirectoryName(collisionPath)!);
        File.WriteAllText(collisionPath, "unrelated");
        File.WriteAllText(orphan, "unrelated");
        try { await downloader.DownloadAsync(collision, null, token); throw new Exception("foreign file replaced"); }
        catch (UpdateFailure error) when (error.WireCode == "UPD_FILE") { }
        await PackageMaintenance.RecoverAsync(options, token);
        fixture.Equal("unrelated", File.ReadAllText(collisionPath), "unknown MSI preserved");
        fixture.Equal("unrelated", File.ReadAllText(orphan), "unknown partial preserved");
        fixture.Equal(latest.Sha256, InstalledRelease.HashFile(latest.Path)!, "failed replacement preserves cache");
        var foreign = Path.Combine(options.UpdatesRoot, Guid.NewGuid().ToString("N") + ".msi");
        var machine = Path.Combine(options.UpdatesRoot, "miga-install-" + latest.Sha256 + ".msi");
        File.WriteAllText(foreign, "foreign");
        File.Copy(latest.Path, machine);
        UpdateMarkerStore.Write(options, new UpdateMarker { Package = machine });
        PackageMaintenance.CleanMachineStaging(options);
        if (!File.Exists(machine)) throw new Exception("removed active machine copy");
        UpdateMarkerStore.Write(options, new UpdateMarker { Package = machine, RecoveryComplete = true });
        PackageMaintenance.CleanMachineStaging(options);
        if (File.Exists(machine) || !File.Exists(foreign)) throw new Exception("machine cleanup ownership");
        fixture.Equal("Сайт обновлений", UpdateTexts.SourceOfficialName, "default source");
    }

    private sealed class DiskFullProgress : IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value) =>
            throw new IOException("simulated disk full", unchecked((int)0x80070070));
    }

    private sealed class CancelProgress(CancellationTokenSource cancel) : IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value) => cancel.Cancel();
    }

    private sealed class BytesHandler(byte[] data) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(data);
            content.Headers.ContentLength = data.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static string? FindRepositoryFile(string relative)
    {
        var candidates = new List<string> { Path.Combine(Environment.CurrentDirectory, relative) };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 8 && directory != null; depth++, directory = directory.Parent)
            candidates.Add(Path.Combine(directory.FullName, relative));
        return candidates.FirstOrDefault(File.Exists);
    }

    public static void RunInstallerHandshakeTests()
    {
        using var fixture = new Fixture();
        CheckInstallerHandshake(fixture);
        Console.WriteLine("MIGA-63 installer handshake passed");
    }

    private const int GuardPipePackageSize = 8 * 1024 * 1024;

    public static async Task RunInstallerGuardTestsAsync()
    {
        using var fixture = new Fixture();
        CheckInstallerGuard(fixture);
        Console.WriteLine("MIGA-63 R11 installer guard passed");
        await CheckInstallerGuardPipeAsync(fixture);
        Console.WriteLine("MIGA-63 R11 IPC elevated installer guard pipe passed");
    }

    private static async Task CheckInstallerGuardPipeAsync(Fixture fixture)
    {
        var options = fixture.Options(fixture.NewRoot());
        var guard = Path.Combine(Path.GetDirectoryName(UpdateMarkerStore.PathFor(options))!, "installer-launch.guard");
        Directory.CreateDirectory(Path.GetDirectoryName(guard)!);
        var failures = new List<string>();
        var packageBytes = new byte[GuardPipePackageSize];
        Array.Fill(packageBytes, (byte)0x5a);
        var packagePath = Path.Combine(options.UpdatesRoot, "test-package.bin");
        File.WriteAllBytes(packagePath, packageBytes);

        async Task CheckAsync(string scenario, ElevatedFailureReason expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var name = "MIGA.GuardTest." + Guid.NewGuid().ToString("N");
            using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
            var command = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                command.ArgumentList.Add(typeof(UpdaterTests).Assembly.Location);
            foreach (var argument in new[] { "--installer-guard-pipe-peer", name, options.UpdatesRoot, scenario })
                command.ArgumentList.Add(argument);
            using var child = Process.Start(command) ?? throw new InvalidOperationException("Could not start the pipe peer.");
            var completedBytes = 0;

            async Task SendPackageAsync(CancellationToken token)
            {
                await using var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                var buffer = new byte[81920];
                int count;
                while ((count = await package.ReadAsync(buffer, token)) != 0)
                {
                    await server.WriteAsync(buffer.AsMemory(0, count), token);
                    completedBytes += count;
                }
            }

            try
            {
                await server.WaitForConnectionAsync(timeout.Token);
                var (reply, length) = await ElevatedUpdate.ExchangeStatusAsync(server, "https://example.test",
                    new byte[] { 0x7b, 0x7d }, SendPackageAsync, timeout.Token);
                if (scenario == "disconnect")
                    fixture.Equal(0, length, "disconnected peer cannot supply a status frame");
                else
                {
                    fixture.Equal(2, length, scenario + " status length");
                    fixture.Equal(expected == ElevatedFailureReason.None ? (byte)1 : (byte)0, reply[0], scenario + " status type");
                    fixture.Equal(expected, (ElevatedFailureReason)reply[1], scenario + " status reason");
                }
                if (expected == ElevatedFailureReason.None)
                    fixture.Equal(GuardPipePackageSize, completedBytes, "success completed every package write");
                else
                    fixture.Equal(true, completedBytes < GuardPipePackageSize, scenario + " ended before full upload");
                await child.WaitForExitAsync(timeout.Token);
                fixture.Equal(0, child.ExitCode, scenario + " peer exit");
                Console.WriteLine($"MIGA-63 R11 IPC {scenario}: {expected}, completed package writes {completedBytes}/{GuardPipePackageSize} bytes");
            }
            catch (IOException error) when (scenario == "disconnect" && error is not EndOfStreamException)
            {
                await child.WaitForExitAsync(timeout.Token);
                fixture.Equal(0, child.ExitCode, "disconnect peer exit");
                fixture.Equal(true, completedBytes < GuardPipePackageSize, "disconnect ended before full upload");
                Console.WriteLine($"MIGA-63 R11 IPC disconnect: IOException, completed package writes {completedBytes}/{GuardPipePackageSize} bytes");
            }
            catch (Exception error)
            {
                failures.Add($"{scenario}: {error.GetType().Name}: {error.Message}");
                Console.WriteLine($"MIGA-63 R11 IPC {failures[^1]}");
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    child.WaitForExit(5000);
                }
            }
        }

        File.WriteAllText(guard, "idle\n");
        using (File.Open(guard, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await CheckAsync("active", ElevatedFailureReason.PreviousInstallerRunning);
        File.Delete(guard);
        Directory.CreateDirectory(guard);
        await CheckAsync("unavailable", ElevatedFailureReason.InstallerGuardUnavailable);
        Directory.Delete(guard);
        await CheckAsync("disconnect", ElevatedFailureReason.UnexpectedError);
        await CheckAsync("success", ElevatedFailureReason.None);
        if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
    }

    internal static async Task RunInstallerGuardPipePeerAsync(string name, string updatesRoot, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000, timeout.Token);
        foreach (var expected in new[] { Encoding.UTF8.GetBytes("https://example.test"), new byte[] { 0x7b, 0x7d } })
        {
            var size = new byte[4];
            await pipe.ReadExactlyAsync(size, timeout.Token);
            if (BitConverter.ToInt32(size) != expected.Length) throw new InvalidDataException("Wrong metadata size.");
            var bytes = new byte[expected.Length];
            await pipe.ReadExactlyAsync(bytes, timeout.Token);
            if (!bytes.SequenceEqual(expected)) throw new InvalidDataException("Wrong metadata.");
        }
        var guardFailure = ElevatedUpdate.GetInstallerGuardFailure(new UpdateOptions { UpdatesRoot = updatesRoot });
        if (guardFailure != ElevatedFailureReason.None)
        {
            await ElevatedUpdate.SendStatusAsync(pipe, false, guardFailure);
            return;
        }
        var buffer = new byte[81920];
        if (scenario == "disconnect")
        {
            await pipe.ReadExactlyAsync(buffer.AsMemory(0, 4096), timeout.Token);
            return;
        }
        for (var remaining = GuardPipePackageSize; remaining > 0;)
        {
            var count = Math.Min(remaining, buffer.Length);
            await pipe.ReadExactlyAsync(buffer.AsMemory(0, count), timeout.Token);
            if (buffer.AsSpan(0, count).ContainsAnyExcept((byte)0x5a))
                throw new InvalidDataException("Package bytes changed in transit.");
            remaining -= count;
        }
        await ElevatedUpdate.SendStatusAsync(pipe, true, ElevatedFailureReason.None);
    }

    private static void CheckInstallerGuard(Fixture fixture)
    {
        var options = fixture.Options(fixture.NewRoot());
        Directory.CreateDirectory(options.InstallDirectory);
        Directory.CreateDirectory(options.UpdatesRoot);
        UpdateLog.Configure(Path.Combine(options.UpdatesRoot, "updater.log"));
        var candidate = fixture.Verify(fixture.Manifest(), options);
        var package = new DownloadedPackage(UpdatePackageCache.TargetPath(candidate, options),
            candidate.Artifact.Kind, candidate.Windows.ProductVersion, candidate.Artifact.Size, candidate.Artifact.Sha256);
        var installed = fixture.Installed(options);
        var installer = new HandshakeProbeInstaller(options);
        var markerPath = UpdateMarkerStore.PathFor(options);
        var guard = Path.Combine(Path.GetDirectoryName(markerPath)!, "installer-launch.guard");
        UpdateMarkerStore.Write(options, new UpdateMarker
        {
            Stage = "launched", From = installed.ReleaseVersion, To = candidate.Windows.ProductVersion,
            StartedAt = DateTimeOffset.UtcNow, Outcome = UpdateOutcomes.HandshakeTimeout
        });
        var marker = File.ReadAllText(markerPath);

        var failures = new List<string>();

        void Check(string expected, string? actual, string description)
        {
            Console.WriteLine($"MIGA-63 R11 {description}: {actual}");
            if (expected != actual) failures.Add($"{description}: expected '{expected}', got '{actual}'");
        }

        void VerifyBlocked(string code, string text, string reason, string preflightReason, string description)
        {
            var preflight = ElevatedUpdate.GetInstallerGuardFailure(options);
            var result = installer.Install(package, candidate, installed);
            fixture.Equal(InstallLaunchOutcome.LaunchFailed, result.Outcome, description + " launch outcome");
            fixture.Equal(marker, File.ReadAllText(markerPath), description + " marker preserved");
            var elevated = ElevatedUpdate.GetInstallFailureReason(result);
            Check(code, result.Failure?.WireCode, description + " direct wire code");
            Check(text, result.Failure?.UserText, description + " direct user text");
            Check(preflightReason, preflight.ToString(), description + " elevated preflight status");
            if (preflight != ElevatedFailureReason.None)
                Check(text, ElevatedUpdate.DescribeFailure(preflight), description + " elevated preflight text");
            Check(reason, elevated.ToString(), description + " elevated install status");
            Check(text, ElevatedUpdate.DescribeFailure(elevated), description + " elevated install text");
        }

        try
        {
            UpdateInstaller.ProcessStartOverride = _ => throw new Exception("blocked guard started an installer");
            File.WriteAllText(guard, "idle\n");
            using (new FileStream(guard, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fixture.Equal<PostLaunchReport?>(null, UpdateRecovery.EvaluateAndApply(options), "busy guard defers recovery");
                VerifyBlocked("UPD_INSTALL_PREVIOUS_RUNNING", UpdateTexts.PreviousInstallerRunning,
                    "PreviousInstallerRunning", "PreviousInstallerRunning", "busy guard");
            }

            File.SetAttributes(guard, FileAttributes.ReadOnly);
            try
            {
                VerifyBlocked("UPD_INSTALL_GUARD", UpdateTexts.InstallerGuardUnavailable,
                    "InstallerGuardUnavailable", "None", "guard readable but not writable");
            }
            finally { File.SetAttributes(guard, FileAttributes.Normal); }

            File.Delete(guard);
            Directory.CreateDirectory(guard);
            fixture.Equal<PostLaunchReport?>(null, UpdateRecovery.EvaluateAndApply(options), "unavailable guard defers recovery");
            VerifyBlocked("UPD_INSTALL_GUARD", UpdateTexts.InstallerGuardUnavailable,
                "InstallerGuardUnavailable", "InstallerGuardUnavailable", "unavailable guard");
            fixture.Equal(0, installer.StopCount, "guard failures leave the tunnel running");
        }
        finally { UpdateInstaller.ProcessStartOverride = null; }
        if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
    }

    private static void CheckInstallerHandshake(Fixture fixture)
    {
        var deadline = new UpdateOptions().HandshakeTimeout;
        fixture.Equal(TimeSpan.FromSeconds(120), deadline, "production handshake budget");

        InstallLaunchOutcome Simulate(TimeSpan? signalAt, TimeSpan? exitAt = null)
        {
            var elapsed = TimeSpan.Zero;
            return UpdateInstaller.WaitForHandshake(deadline, wait =>
            {
                if (wait > deadline - elapsed)
                    throw new Exception("handshake polling must not extend the deadline");
                var signaled = signalAt != null && elapsed >= signalAt;
                elapsed += wait;
                return signaled;
            }, () => exitAt != null && elapsed >= exitAt, () => elapsed);
        }

        fixture.Equal(InstallLaunchOutcome.Handshake, Simulate(TimeSpan.FromSeconds(60)),
            "a slow owned installer can signal after the former 45-second cutoff");
        fixture.Equal(InstallLaunchOutcome.Handshake, Simulate(deadline),
            "a signal racing the final poll is observed at the deadline");
        fixture.Equal(InstallLaunchOutcome.ExitedEarly, Simulate(deadline, deadline),
            "an early exit at the deadline takes precedence over a signal");
        fixture.Equal(InstallLaunchOutcome.TimedOut, Simulate(null), "a live process without a signal times out");

        using (var incomplete = new MemoryStream(System.Text.Encoding.ASCII.GetBytes("123 456")))
        {
            fixture.Equal(false, UpdateInstallerGuard.ReadActive(incomplete, () => []),
                "incomplete guard clears after confirming no MSI process");
            incomplete.Position = 0;
            fixture.Equal(true, UpdateInstallerGuard.ReadActive(incomplete, () => [Process.GetCurrentProcess()]),
                "incomplete guard blocks when an MSI process may still be running");
            incomplete.Position = 0;
            fixture.Equal(true, UpdateInstallerGuard.ReadActive(incomplete,
                () => throw new System.ComponentModel.Win32Exception(5)),
                "incomplete guard blocks when process enumeration cannot be confirmed");
        }

        var options = fixture.Options(fixture.NewRoot(), handshakeTimeout: TimeSpan.FromSeconds(3));
        Directory.CreateDirectory(options.InstallDirectory);
        var configPath = Path.Combine(options.InstallDirectory, "config.json");
        const string config = """{"test":"keep these settings"}""";
        File.WriteAllText(configPath, config);
        var candidate = fixture.Verify(fixture.Manifest(), options);
        var path = UpdatePackageCache.TargetPath(candidate, options);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture package");
        var artifact = candidate.Artifact with { Size = new FileInfo(path).Length, Sha256 = InstalledRelease.HashFile(path)! };
        candidate = candidate with { Artifact = artifact };
        var package = new DownloadedPackage(path, artifact.Kind, candidate.Windows.ProductVersion, artifact.Size, artifact.Sha256);
        var installed = fixture.Installed(options);
        using var coordinator = new UpdateCoordinator(options, fixture.Store(options));
        var backup = coordinator.BackupConfiguration(installed.ReleaseVersion, candidate.Windows.ProductVersion);
        var installer = new HandshakeProbeInstaller(options);
        Process Start(string executable, string arguments) => Process.Start(new ProcessStartInfo
        {
            FileName = executable, Arguments = arguments, UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new Exception("installer test process did not start");

        using var unrelated = Start("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60");
        try
        {
            int? timedOutPid = null;
            UpdateInstaller.ProcessStartOverride = _ =>
            {
                var process = Start("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60");
                timedOutPid = process.Id;
                return process;
            };
            var timeout = installer.Install(package, candidate, installed);
            fixture.Equal(InstallLaunchOutcome.TimedOut, timeout.Outcome, "missing handshake outcome");
            fixture.Equal<int?>(null, timeout.ExitCode, "timeout does not synthesize an MSI exit code");
            fixture.Equal("UPD_INSTALL_HANDSHAKE_TIMEOUT", timeout.Failure!.WireCode, "missing handshake wire code");
            fixture.Equal(timedOutPid!.Value, timeout.InstallerProcessId, "timeout only targets the spawned process");
            fixture.Equal(false, unrelated.HasExited, "timeout leaves other processes alone");

            var timeoutMarker = UpdateMarkerStore.Read(options)!;
            fixture.Equal(UpdateOutcomes.HandshakeTimeout, timeoutMarker.Outcome, "timeout marker outcome");
            fixture.Equal(true, UpdateMarkerStore.OffersRetry(timeoutMarker, installed.ReleaseVersion), "timeout retry");
            fixture.Equal(artifact.Sha256, timeoutMarker.PackageSha256, "timeout pins the verified hash");
            fixture.Equal(UpdateTexts.InstallerHandshakeTimeout, UpdateMarkerStore.RetryText(timeoutMarker), "timeout retry text");

            // Emulate a failed termination across a GUI restart. The marker is the
            // only part reused by the replacement installer instance in this scenario.
            timeoutMarker.PendingInstallerPid = unrelated.Id;
            timeoutMarker.PendingInstallerStartedAt = unrelated.StartTime.ToUniversalTime();
            UpdateMarkerStore.Write(options, timeoutMarker);
            fixture.Equal<PostLaunchReport?>(null, UpdateRecovery.EvaluateAndApply(options), "restart preserves pending installer");
            UpdateInstaller.ProcessStartOverride = _ => throw new Exception("retry spawned a duplicate installer");
            var blocked = new HandshakeProbeInstaller(options).Install(package, candidate, installed);
            fixture.Equal("UPD_INSTALL_PREVIOUS_RUNNING", blocked.Failure!.WireCode, "live installer blocks a repeat");
            fixture.Equal(false, unrelated.HasExited, "blocked retry does not terminate a process");
            timeoutMarker.PendingInstallerStartedAt = timeoutMarker.PendingInstallerStartedAt.Value.AddSeconds(-1);
            UpdateMarkerStore.Write(options, timeoutMarker);
            fixture.Equal(false, UpdateInstaller.PreviousInstallerStillRunning(UpdateMarkerStore.Read(options)),
                "recycled PID does not block retry");
            fixture.Equal(UpdateTexts.InstallerHandshakeTimeout, UpdateRecovery.EvaluateAndApply(options)!.Message,
                "restart reports handshake timeout after the installer exits");
            fixture.Equal(true, UpdateMarkerStore.OffersRetry(UpdateMarkerStore.Read(options), installed.ReleaseVersion),
                "the report preserves the retained timeout retry");

            foreach (var (code, outcome, markerOutcome, wireCode) in new[]
            {
                (1618, InstallLaunchOutcome.Busy, UpdateOutcomes.Busy, "UPD_INSTALL_BUSY"),
                (1602, InstallLaunchOutcome.ExitedEarly, UpdateOutcomes.Cancelled, "UPD_INSTALL_CANCELLED"),
                (1603, InstallLaunchOutcome.ExitedEarly, UpdateOutcomes.Failed, "UPD_INSTALL_FAILED")
            })
            {
                fixture.Equal(true, UpdatePackageCache.IsUsable(candidate, options), $"verified cache before attempt {code}");
                UpdateInstaller.ProcessStartOverride = _ => Start("cmd.exe", $"/d /c exit /b {code}");
                var result = installer.Install(package, candidate, installed);
                fixture.Equal(outcome, result.Outcome, $"launch outcome for {code}");
                fixture.Equal<int?>(code, result.ExitCode, $"real MSI code {code}");
                fixture.Equal(wireCode, result.Failure!.WireCode, $"wire code for {code}");
                var marker = UpdateMarkerStore.Read(options)!;
                fixture.Equal(markerOutcome, marker.Outcome, $"marker outcome for {code}");
                fixture.Equal<int?>(code, marker.InstallerExitCode, $"marker MSI code {code}");
                fixture.Equal(true, UpdateMarkerStore.OffersRetry(marker, installed.ReleaseVersion), $"retry after {code}");
            }

            // The first installer survives the timeout, and a reader blocks replacing
            // state.json. A new launcher must still see the independent process record.
            var processStarts = 0;
            using var first = Start("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60");
            FileStream? markerReader = null;
            try
            {
                UpdateInstaller.ProcessStartOverride = _ =>
                {
                    processStarts++;
                    markerReader = new FileStream(UpdateMarkerStore.PathFor(options), FileMode.Open,
                        FileAccess.Read, FileShare.Read);
                    return Process.GetProcessById(first.Id);
                };
                UpdateInstaller.TerminationOverride = _ => false;
                var leaked = installer.Install(package, candidate, installed);
                fixture.Equal(InstallLaunchOutcome.TimedOut, leaked.Outcome, "timeout with unconfirmed termination");
                fixture.Equal(false, first.HasExited, "first installer survives failed termination");
                var blockedMarker = UpdateMarkerStore.Read(options)!;
                fixture.Equal<string?>(null, blockedMarker.Outcome, "real sharing violation preserved the original marker");
                fixture.Equal<int?>(null, blockedMarker.PendingInstallerPid, "original state has no installer identity");
                markerReader!.Dispose();
                markerReader = null;

                UpdateInstaller.ProcessStartOverride = _ =>
                {
                    processStarts++;
                    return Start("cmd.exe", "/d /c exit /b 1602");
                };
                var replacement = new HandshakeProbeInstaller(options);
                fixture.Equal<PostLaunchReport?>(null, UpdateRecovery.EvaluateAndApply(options), "restart defers live installer state");
                var denied = replacement.Install(package, candidate, installed);
                fixture.Equal("UPD_INSTALL_PREVIOUS_RUNNING", denied.Failure!.WireCode, "retry sees independent identity");
                fixture.Equal(1, processStarts, "zero repeated starts while the first installer lives");
                first.Kill();
                first.WaitForExit();
                var restarted = replacement.Install(package, candidate, installed);
                fixture.Equal<int?>(1602, restarted.ExitCode, "same verified package starts after the previous process exits");
                fixture.Equal(2, processStarts, "exactly one repeated start after exit");
                fixture.Equal(0, replacement.StopCount, "replacement launcher leaves the service running");
            }
            finally
            {
                markerReader?.Dispose();
                UpdateInstaller.TerminationOverride = null;
                if (!first.HasExited)
                {
                    first.Kill();
                    first.WaitForExit();
                }
            }

            fixture.Equal(0, installer.StopCount, "the service stays running on all pre-handshake failures");
            fixture.Equal(0, installer.RestoreCount, "no service recovery is needed before the handshake");
            // Signal the real handshake event, then cancel before approval. Only the
            // watcher and installer executables are replaced by sleeping processes.
            using var pending = Start("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60");
            using var watcher = Start("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60");
            try
            {
                var starts = 0;
                int? attemptedKill = null;
                UpdateInstaller.ProcessStartOverride = _ =>
                {
                    starts++;
                    var marker = UpdateMarkerStore.Read(options)!;
                    using var signal = EventWaitHandle.OpenExisting(marker.Event!);
                    signal.Set();
                    return Process.GetProcessById(pending.Id);
                };
                UpdateInstaller.TerminationOverride = process =>
                {
                    attemptedKill = process.Id;
                    return false;
                };
                var launch = new HandshakeProbeInstaller(options) { Watcher = watcher };
                var cancelled = launch.Install(package, candidate, installed, () => false);
                fixture.Equal("UPD_INSTALL_CANCELLED", cancelled.Failure!.WireCode, "cancel after handshake");
                fixture.Equal<int?>(pending.Id, attemptedKill, "cancellation targets the original installer");
                fixture.Equal(false, pending.HasExited, "installer survives cancellation");
                fixture.Equal(true, watcher.HasExited, "cancellation stops the watcher");
                fixture.Equal<UpdateMarker?>(null, UpdateMarkerStore.Read(options), "cancelled receipt removed");
                fixture.Equal(0, launch.StopCount, "cancel before tunnel shutdown");
                UpdateInstaller.ProcessStartOverride = _ =>
                {
                    starts++;
                    return Start("cmd.exe", "/d /c exit /b 1602");
                };
                var retry = new HandshakeProbeInstaller(options);
                var denied = retry.Install(package, candidate, installed);
                fixture.Equal(1, starts, "MIGA-63 R1: no second start after cancelled handshake");
                fixture.Equal("UPD_INSTALL_PREVIOUS_RUNNING", denied.Failure!.WireCode, "cancelled installer still running");
                var stale = FormattableString.Invariant($"{pending.Id} {pending.StartTime.ToUniversalTime().Ticks - 1} end");
                using var record = new MemoryStream(Encoding.ASCII.GetBytes(stale));
                fixture.Equal(false, UpdateInstallerGuard.ReadActive(record), "reused PID cannot keep guard active");
                pending.Kill();
                pending.WaitForExit();
                fixture.Equal<int?>(1602, retry.Install(package, candidate, installed).ExitCode, "retry after cancelled installer exits");
                fixture.Equal(2, starts, "one retry after cancelled installer exits");
                fixture.Equal(false, unrelated.HasExited, "cancellation leaves unrelated process alone");
            }
            finally
            {
                UpdateInstaller.TerminationOverride = null;
                if (!watcher.HasExited) watcher.Kill();
                if (!pending.HasExited) pending.Kill();
            }
            fixture.Equal(true, UpdatePackageCache.IsUsable(candidate, options), "the final retry still has verified bytes");
            fixture.Equal(config, File.ReadAllText(configPath), "config is unchanged through timeout and repeated failures");
            fixture.Equal(config, File.ReadAllText(Path.Combine(backup.Directory, "config.json")), "config backup is intact");
        }
        finally
        {
            UpdateInstaller.ProcessStartOverride = null;
            if (!unrelated.HasExited)
            {
                unrelated.Kill();
                unrelated.WaitForExit();
            }
        }
    }

    private sealed class HandshakeProbeInstaller : UpdateInstaller
    {
        private readonly UpdateOptions options;

        public HandshakeProbeInstaller(UpdateOptions options) : base(options, new UpdatePreflight(options)) =>
            this.options = options;

        public Process? Watcher { get; init; }

        internal override RecoveryStartResult StartRecovery(UpdateMarker marker, int installerPid)
        {
            var watcher = Watcher ?? throw new Exception("unexpected installer handshake");
            marker.RecoveryPid = watcher.Id;
            UpdateMarkerStore.Write(options, marker);
            return new RecoveryStartResult(true, "", "", null, watcher.Id)
                { RunningProcess = Process.GetProcessById(watcher.Id) };
        }

        public int StopCount { get; private set; }
        public int RestoreCount { get; private set; }

        protected override TunnelServices ReadTunnelServices() => new(true, false, "Running", "Stopped");
        protected override void StopTunnel(TunnelServices previous) => StopCount++;
        public override void RestoreTunnel(TunnelServices previous) => RestoreCount++;
    }

    private sealed class RecoveryProbeInstaller : UpdateInstaller
    {
        private readonly UpdateOptions options;

        public RecoveryProbeInstaller(UpdateOptions options) : base(options, new UpdatePreflight(options))
        {
            this.options = options;
        }

        public int RestoreCount { get; private set; }

        public int LaunchCalls { get; private set; }

        public int AbortCount { get; private set; }
        public bool ThrowOnLaunch { get; init; }

        public bool ThrowOnStop { get; init; }

        public InstallLaunchResult? Result { get; init; }

        protected override TunnelServices ReadTunnelServices() => new(true, false, "Running", "Stopped");

        protected override void StopTunnel(TunnelServices previous)
        {
            if (ThrowOnStop)
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), "access denied");
        }

        public override void AbortPendingInstall(InstallLaunchResult result) => AbortCount++;

        public override void RestoreTunnel(TunnelServices previous) => RestoreCount++;

        protected override InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed, bool wasServiceRunning, bool wasTunnelActive, bool tunnelModeWasRunning)
        {
            LaunchCalls++;
            if (ThrowOnLaunch)
            {
                File.WriteAllText(Path.Combine(options.InstallDirectory, options.ExecutableName), "replacement");
                throw new IOException("MIGA.exe is being replaced by MSI");
            }
            return Result ?? new InstallLaunchResult(InstallLaunchOutcome.Handshake, null, null, null, 1);
        }
    }

    private static void CheckChannelState(Fixture fixture)
    {
        var root = fixture.NewRoot();
        var qa = fixture.Options(root);
        var stable = fixture.Options(root, channel: "stable");
        FileUpdateStateStore Open() => new(qa, hardenAcl: false, useDpapi: true, useRegistry: false);
        void Accept(UpdateOptions options, byte[] manifest)
        {
            var verifier = new UpdateVerifier(options, Open(), () => Now);
            verifier.Record(verifier.Verify(manifest, fixture.Installed(options)));
        }

        var qa20 = fixture.Manifest(sequence: 20, revocationSequence: 7,
            revokedKeys: ["old-qa"], revokedReleases: ["1.3.10"]);
        var stable1 = fixture.Manifest(channel: "stable", sequence: 1, revocationSequence: 2,
            revokedKeys: ["old-stable"], revokedReleases: ["1.3.11"]);
        Accept(qa, qa20);
        fixture.Equal(true, Open().Read("stable") == null, "new channel has no replay floor");
        Accept(stable, stable1);
        Accept(qa, qa20);

        void CheckBoth()
        {
            var a = Open().Read("qa")!;
            var b = Open().Read("stable")!;
            fixture.Equal(20L, a.Sequence, "qa sequence");
            fixture.Equal(1L, b.Sequence, "stable sequence");
            fixture.Equal(7L, a.RevocationSequence, "qa revocation");
            fixture.Equal(2L, b.RevocationSequence, "stable revocation");
            fixture.Equal("old-qa", a.RevokedKeys!.Single(), "qa revoked key");
            fixture.Equal("old-stable", b.RevokedKeys!.Single(), "stable revoked key");
            fixture.Equal("1.3.10", a.RevokedReleases!.Single(), "qa revoked release");
            fixture.Equal("1.3.11", b.RevokedReleases!.Single(), "stable revoked release");
        }

        var json = Open().StatePath;
        var witness = Path.Combine(qa.UpdatesRoot, "sequence.witness");
        File.WriteAllText(json, "{");
        CheckBoth();
        Accept(stable, stable1);
        File.WriteAllText(witness, "damaged");
        CheckBoth();
        Accept(qa, qa20);
        File.Delete(json);
        CheckBoth();

        fixture.ExpectWith(qa, fixture.Manifest(sequence: 19, revocationSequence: 7,
            revokedKeys: ["old-qa"], revokedReleases: ["1.3.10"]), "UPD_SEQUENCE", Open());
        Accept(stable, fixture.Manifest(channel: "stable", sequence: 2, revocationSequence: 2,
            revokedKeys: ["old-stable"], revokedReleases: ["1.3.11"]));
        fixture.ExpectWith(stable, stable1, "UPD_SEQUENCE", Open());
        Accept(qa, qa20);
        foreach (var channel in new[] { "qa", "stable" })
        {
            try
            {
                Open().RecordRevocation(channel, 1, [], []);
                throw new Exception("revocation rollback accepted for " + channel);
            }
            catch (UpdateFailure failure) when (failure.WireCode == "UPD_STATE") { }
        }

        var legacy = fixture.Options(fixture.NewRoot());
        var original = fixture.Store(legacy);
        File.WriteAllText(original.StatePath, """
            {"schema":1,"channels":{"qa":{"sequence":20,"revocation_sequence":3,
            "key_id":"old","manifest_sha256":"abc","revoked_keys":["retired"]}}}
            """);
        fixture.Equal(true, original.Read("stable") == null, "legacy state belongs to qa only");
        Parallel.Invoke(
            () => fixture.Store(legacy).RecordRevocation("qa", 4, ["next"], []),
            () => fixture.Store(legacy).Record("stable", new UpdateSequenceState(1, 0, KeyId, "def", Now)));
        var migrated = fixture.Store(legacy);
        fixture.Equal("abc", migrated.Read("qa")!.ManifestSha256, "legacy manifest retained");
        fixture.Equal("next,retired", string.Join(",", migrated.Read("qa")!.RevokedKeys!), "legacy revocations retained");
        fixture.Equal(1L, migrated.Read("stable")!.Sequence, "concurrent stable write retained");
        using var document = JsonDocument.Parse(File.ReadAllBytes(original.StatePath));
        fixture.Equal(1, document.RootElement.GetProperty("schema").GetInt32(), "schema retained");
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
            string? recoveryHostPath = null, long? currentTick = null, DateTimeOffset? currentBoot = null,
            TimeSpan? recoveryReadyTimeout = null, bool? pendingReboot = null, TimeSpan? handshakeTimeout = null,
            string? lastShownPath = null, Func<bool?, bool>? tunnelReadiness = null, TimeSpan? fetchTimeout = null) => new()
        {
            Channel = channel,
            FetchTimeout = fetchTimeout ?? new UpdateOptions().FetchTimeout,
            TrustKeyringJson = keyring ?? this.keyring,
            UpdatesRoot = Path.Combine(baseRoot, "updates"),
            BackupRoot = Path.Combine(baseRoot, "backup"),
            RecoveryRoot = recoveryRoot ?? Path.Combine(baseRoot, "recovery"),
            RecoveryHostPath = recoveryHostPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"),
            RecoveryReadyTimeout = recoveryReadyTimeout ?? new UpdateOptions().RecoveryReadyTimeout,
            HandshakeTimeout = handshakeTimeout ?? new UpdateOptions().HandshakeTimeout,
            CurrentTickOverride = currentTick,
            CurrentBootTimeOverride = currentBoot,
            InstallDirectory = installDirectory ?? Path.Combine(baseRoot, "install"),
            InstalledVersionOverride = installedVersion,
            PendingRebootOverride = pendingReboot ?? false,
            TunnelReadinessOverride = tunnelReadiness,
            HardenDownloadStaging = false,
            AllowNonStandardHttpsPort = false,
            LastShownPath = lastShownPath ?? Path.Combine(baseRoot, "user", "update-notification", "last-shown.json")
        };

        public FileUpdateStateStore Store(UpdateOptions options) =>
            new(options, hardenAcl: false, useDpapi: false, useRegistry: false);

        public InstalledProduct Installed(UpdateOptions options) =>
            new(options.InstalledVersionOverride!, null, "test");

        public byte[] PayloadBytes() => PayloadV2Codec.Write(Payload(
            productVersion: "1.3.36", notBefore: Now.AddDays(-1), notAfter: Now.AddDays(30),
            windowsBlock: true, packagePath: "/update/releases/1.3.36/MIGA-1.3.36-x64.msi",
            keyId: KeyIdA, sequence: 42, revoked: false, revokedKeys: [], revokedReleases: [],
            revocationSequence: 0));

        public byte[] Manifest(string productVersion = "1.3.36", DateTimeOffset? notBefore = null,
            DateTimeOffset? notAfter = null, bool windowsBlock = true,
            string packagePath = "/update/releases/1.3.36/MIGA-1.3.36-x64.msi",
            string signingKey = "a", long sequence = 42, bool revoked = false,
            string[]? revokedKeys = null, string[]? revokedReleases = null, long revocationSequence = 0,
            string channel = "qa", byte[]? packageBytes = null)
        {
            var signerKeyId = signingKey == "b" ? KeyIdB : KeyIdA;
            var payload = Payload(productVersion, notBefore, notAfter, windowsBlock, packagePath,
                signerKeyId, sequence, revoked, revokedKeys ?? [], revokedReleases ?? [], revocationSequence) with { Channel = channel };
            if (packageBytes != null && payload.Windows is { } windows)
                payload = payload with { Windows = windows with
                {
                    Size = packageBytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(packageBytes)).ToLowerInvariant()
                } };
            var bytes = PayloadV2Codec.Write(payload);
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

        private static UpdatePayloadV2 Payload(string productVersion, DateTimeOffset? notBefore,
            DateTimeOffset? notAfter, bool windowsBlock, string packagePath, string keyId, long sequence,
            bool revoked, string[] revokedKeys, string[] revokedReleases, long revocationSequence)
        {
            var windows = new WindowsReleaseV2(
                ProductVersion: productVersion,
                Path: packagePath,
                Size: 1024,
                Sha256: new string('a', 64),
                AppSha256: new string('b', 64),
                ServiceSha256: new string('c', 64),
                WindivertSha256: new string('d', 64),
                MinOsBuild: 19041,
                MinSupported: "1.3.30",
                NotesRu: "Исправления обновления.",
                Msp: null);
            var effectiveNotAfter = notAfter ?? Now.AddDays(30);
            var generatedAt = Now.AddMinutes(-5);
            if (generatedAt >= effectiveNotAfter) generatedAt = effectiveNotAfter.AddMinutes(-1);
            if (revokedKeys.Length > 0 || revokedReleases.Length > 0)
                revocationSequence = Math.Max(1, revocationSequence);
            return new UpdatePayloadV2(
                Schema: 2,
                Purpose: PayloadV2Codec.Purpose,
                Product: PayloadV2Codec.Product,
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
