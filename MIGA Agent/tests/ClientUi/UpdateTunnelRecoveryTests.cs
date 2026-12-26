using System.IO;
using System.ServiceProcess;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;

internal static class UpdateTunnelRecoveryTests
{
    internal static void Run(string root)
    {
        foreach (bool tunnelActive in new[] { false, true })
        {
            var installer = new TestInstaller(tunnelActive, null);
            installer.Install(null!, null!, null!);
            Assert(installer.Captured && installer.TunnelActive == tunnelActive && installer.Stops == 0 && installer.Restores == 0,
                "Busy installation records the real tunnel state without interrupting it");
        }

        foreach (int exitCode in new[] { 1602, 1618, 3010, 1641 })
        {
            var installer = new TestInstaller(true, exitCode);
            installer.Install(null!, null!, null!);
            Assert(installer.Stops == 0 && installer.Restores == 0,
                $"MSI exit code {exitCode} before the handshake must leave the tunnel alone");
        }
        var wrongPackage = new TestInstaller(true, null) { BadPackage = true };
        Assert(wrongPackage.Install(null!, null!, null!).Failure?.WireCode == "UPD_HASH" && wrongPackage.Stops == 0,
            "Reject bad package bytes before touching the tunnel");
        var handedOff = new TestInstaller(true, null) { Handshake = true };
        Assert(handedOff.Install(null!, null!, null!).PreviousTunnel?.TunnelActive == true && handedOff.Stops == 1,
            "Stop once after the installer and recovery handshakes");
        var changed = new TestInstaller(true, null) { Handshake = true, ChangedMode = true };
        Assert(changed.Install(null!, null!, null!).Failure?.WireCode == "UPD_TUNNEL_STATE" &&
            changed.Aborts == 1 && changed.Stops == 0 && changed.Restores == 0,
            "A change in saved VPN mode during preparation cancels the waiting installer without touching the VPN");

        foreach (bool cached in new[] { false, true })
        {
            var confirmation = UpdateTexts.ConfirmMessage(1024, pendingReboot: false, packageCached: cached);
            Assert(confirmation.Contains("Во время обновления VPN может временно отключиться.", StringComparison.Ordinal),
                "Both confirmation variants must warn about the pause in VPN protection");
            Assert(cached == confirmation.StartsWith(UpdateTexts.PackageAlreadyDownloaded, StringComparison.Ordinal),
                "A cached package keeps its original confirmation promise");
        }

        var options = Options(root, "matching", false, expected => expected == true);
        var install = options.InstallDirectory;
        Assert(!InstalledRelease.ContainsMigaRename([@"\??\C:\Windows\WindowsUpdate\unrelated.bin", ""], options),
            "A rename for Windows Update must not block MIGA");
        Assert(!InstalledRelease.ContainsMigaRename([@"\??\" + install + "-other\\miga_client.exe"], options),
            "A sibling directory must not block MIGA");
        Assert(InstalledRelease.ContainsMigaRename(["", @"!\??\" + Path.Combine(install, "WinDivert64.sys")], options),
            "A deferred replacement for the MIGA driver must block recovery");

        var oldReceipt = new string('a', 64) + "\n41:2\nrouting_mode=full";
        Assert(!LocalServiceManager.MatchesReceipt(oldReceipt, new string('a', 64), 42), "Reject a previous PID's configuration receipt");
        Assert(!LocalServiceManager.MatchesReceipt(oldReceipt, new string('b', 64), 41), "Reject a different config revision");
        Assert(LocalServiceManager.MatchesReceipt(oldReceipt, new string('a', 64), 41), "Accept the current PID and config revision");
        Assert(!LocalServiceManager.ParseTunnelStatus("41:2:1:1237", 41).Confirms(ServiceControllerStatus.Stopped),
            "A stopped tunnel with unfinished cleanup is not ready");

        Assert(Report(options, active: true).Outcome == PostLaunchOutcome.Success,
            "A running tunnel with a matching config confirms installation");
        Assert(Report(Options(root, "wrong-receipt", false, _ => false), active: true).Outcome == PostLaunchOutcome.Failed,
            "Installation with an unconfirmed tunnel must report a distinct failure");
        Assert(Report(Options(root, "off", false, expected => expected == false), active: false).Outcome == PostLaunchOutcome.Success,
            "A ready service with a disconnected VPN confirms installation");
        Assert(Report(Options(root, "deferred-file", true, _ => throw new Exception("Unexpected readiness probe")), active: true)
            .Outcome == PostLaunchOutcome.RebootRequired, "Recovery waits on a pending MIGA replacement");

        foreach (int exitCode in new[] { 3010, 1641 })
        {
            Assert(Report(Options(root, $"native-{exitCode}", false, _ => throw new Exception("Unexpected readiness probe"),
                    installed: "1.4.15"), active: true, exitCode).Outcome == PostLaunchOutcome.RebootRequired,
                $"MSI exit code {exitCode} is authoritative even before the target version appears");
            Assert(Report(Options(root, $"after-{exitCode}", false, expected => expected == true, rebooted: true),
                    active: true, exitCode).Outcome == PostLaunchOutcome.Success,
                $"After reboot from {exitCode}, report success only after the tunnel is confirmed");
            var machineMarker = new UpdateMarker { To = "1.4.16", InstallerExitCode = exitCode, BootTickMs = 5000 };
            Assert(!UpdateMarkerStore.RebootPending(Options(root, "banner", false, _ => true, rebooted: true),
                    machineMarker, "1.4.16"),
                "A standard user's UI must clear the reboot banner after boot without rewriting the machine marker");
        }

        var restart = Options(root, "restart", false, _ => true);
        Directory.CreateDirectory(restart.InstallDirectory);
        foreach (var file in new[] { restart.ExecutableName, restart.ServiceExecutableName, restart.DriverFileName })
            File.WriteAllText(Path.Combine(restart.InstallDirectory, file), file);
        var restartMarker = new UpdateMarker
        {
            To = "1.4.16",
            WasServiceRunning = true,
            WasTunnelActive = false,
            TunnelStateCaptured = true,
            RecoveryComplete = true,
            InstallerExitCode = 3010,
            AppSha256 = InstalledRelease.HashFile(Path.Combine(restart.InstallDirectory, restart.ExecutableName)),
            ServiceSha256 = InstalledRelease.HashFile(Path.Combine(restart.InstallDirectory, restart.ServiceExecutableName)),
            WindivertSha256 = InstalledRelease.HashFile(Path.Combine(restart.InstallDirectory, restart.DriverFileName))
        };
        Assert(UpdateRecovery.CanRestartService(restart, restartMarker, "1.4.16"),
            "Offer a service restart on 3010 when all installed binaries match and no MIGA replacement is pending");
        Assert(UpdateRecovery.CheckServiceRestart(restart, restartMarker, "1.4.16", out var restartPlan) == ServiceRestartDecision.Ready &&
            !restartPlan.RestoreTunnel,
            "A VPN disabled before update must stay off after an administrator restart");
        Assert(UpdateRecovery.CheckServiceRestart(Options(root, "conflict", false, _ => true, autoConnect: true), restartMarker,
                "1.4.16", out _) == ServiceRestartDecision.ConflictingTunnelMode,
            "Refuse the restart if the service would automatically enable the previously disabled VPN");
        restartMarker.WasTunnelActive = true;
        var explicitlyOff = Options(root, "confirmed-off", false, _ => true, confirmedOff: true);
        Assert(UpdateRecovery.CheckServiceRestart(explicitlyOff, restartMarker, "1.4.16", out _) == ServiceRestartDecision.TunnelOff &&
            !UpdateRecovery.CanRestartService(explicitlyOff, restartMarker, "1.4.16") &&
            UpdateRecovery.RebootMessage(explicitlyOff, restartMarker, "1.4.16").Contains("VPN отключён.", StringComparison.Ordinal),
            "A clean stopped state hides the restart action and explains why");
        var unknown = Options(root, "unknown-mode", false, _ => true, autoConnect: null);
        Assert(UpdateRecovery.CheckServiceRestart(unknown, restartMarker, "1.4.16", out _) == ServiceRestartDecision.UnknownTunnelMode &&
            !UpdateRecovery.CanRestartService(unknown, restartMarker, "1.4.16"),
            "An unknown VPN startup mode hides the restart action");
        Assert(UpdateRecovery.CheckServiceRestart(Options(root, "auto", false, _ => true, autoConnect: true, confirmedOff: true),
                restartMarker, "1.4.16", out restartPlan) == ServiceRestartDecision.Ready && restartPlan.RestoreTunnel,
            "A preserved active startup preference still requires running readiness");
        Assert(!UpdateRecovery.CanRestartService(Options(root, "service-disabled", false, _ => true,
                startMode: ServiceStartMode.Disabled), restartMarker, "1.4.16"),
            "A Windows service manually disabled by the operator must not be offered a restart");
        restartMarker.TunnelStateCaptured = false;
        Assert(!UpdateRecovery.ExpectedTunnelAfterUpdate(restartMarker, false),
            "An old updater's was_tunnel_active cannot override a disabled VPN preference");
        Assert(UpdateRecovery.ExpectedTunnelAfterUpdate(restartMarker, true),
            "An old updater must wait for a VPN with a saved running preference");
        Assert(UpdateRecovery.CheckServiceRestart(restart, restartMarker, "1.4.16", out restartPlan) == ServiceRestartDecision.Ready &&
            !restartPlan.RestoreTunnel,
            "Administrative restart must preserve a disabled preference from an old updater");
        Assert(UpdateMarkerStore.RebootPending(restart, restartMarker, "1.4.16"),
            "Offering a restart must retain the native reboot request");
        Assert(!UpdateRecovery.CanRestartService(Options(root, "rename", true, _ => true), restartMarker, "1.4.16"),
            "A pending MIGA replacement must prevent service restart");
        restartMarker.InstallerExitCode = 1641;
        Assert(!UpdateRecovery.CanRestartService(restart, restartMarker, "1.4.16"),
            "Do not offer service restart after the installer initiated a reboot");
        restartMarker.InstallerExitCode = 0;
        restartMarker.ServiceStartError = "control_not_ready";
        Assert(UpdateRecovery.CanRestartService(restart, restartMarker, "1.4.16"),
            "Offer recovery when the updated service failed to become ready");
        File.AppendAllText(Path.Combine(restart.InstallDirectory, restart.DriverFileName), "old driver");
        Assert(!UpdateRecovery.CanRestartService(restart, restartMarker, "1.4.16"),
            "Do not restart a service with mismatching installed executable or driver bytes");
    }

    private static UpdateOptions Options(string root, string scenario, bool pendingRename, Func<bool?, bool> readiness,
        string installed = "1.4.16", bool rebooted = false, ServiceStartMode startMode = ServiceStartMode.Automatic,
        bool? autoConnect = false, bool confirmedOff = false) => new()
    {
        UpdatesRoot = Path.Combine(root, scenario),
        InstallDirectory = Path.Combine(root, "install"),
        InstalledVersionOverride = installed,
        PendingRebootOverride = pendingRename,
        CurrentTickOverride = rebooted ? 1000 : 10000,
        RestartServiceStateOverride = () => (ServiceControllerStatus.Running, startMode, autoConnect, confirmedOff),
        TunnelReadinessOverride = readiness
    };

    private static PostLaunchReport Report(UpdateOptions options, bool active, int exitCode = 0)
    {
        UpdateMarkerStore.Write(options, new UpdateMarker
        {
            From = "1.4.15",
            To = "1.4.16",
            WasServiceRunning = true,
            WasTunnelActive = active,
            TunnelStateCaptured = true,
            RecoveryComplete = true,
            InstallerExitCode = exitCode,
            BootTickMs = 5000
        });
        return UpdateRecovery.EvaluateAndApply(options) ?? throw new Exception("Expected an update recovery report");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class TestInstaller(bool active, int? code) : UpdateInstaller(new UpdateOptions(), new UpdatePreflight(new UpdateOptions()))
    {
        internal bool Captured;
        internal bool TunnelActive;
        internal int Restores;
        internal int Stops;
        internal int Aborts;
        internal bool Handshake { get; init; }
        internal bool BadPackage { get; init; }
        internal bool ChangedMode { get; init; }

        protected override TunnelServices ReadTunnelServices() => new(true, false, "Running", "Stopped", active,
            TunnelStartupMode: active && !(Captured && ChangedMode));

        protected override void StopTunnel(TunnelServices previous)
        {
            Assert(Captured && Handshake && !BadPackage, "The installer handshake must precede the stop");
            Stops++;
        }

        public override void AbortPendingInstall(int installerProcessId) => Aborts++;

        public override InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate, InstalledProduct installed,
            bool wasServiceRunning, bool wasTunnelActive)
        {
            Captured = wasServiceRunning;
            TunnelActive = wasTunnelActive;
            if (BadPackage) return new InstallLaunchResult(InstallLaunchOutcome.LaunchFailed, null,
                new UpdateFailure("UPD_HASH", "Package hash changed"), null, 0);
            if (Handshake) return new InstallLaunchResult(InstallLaunchOutcome.Handshake, null, null, null, 1);
            return new InstallLaunchResult(code == null ? InstallLaunchOutcome.Busy : InstallLaunchOutcome.ExitedEarly,
                code, null, null, 0);
        }

        public override void RestoreTunnel(TunnelServices previous) => Restores++;
    }
}
