using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using MIGA_Agent.Services;

namespace MIGA_Agent.Updater
{
    public enum PostLaunchOutcome
    {
        Success,
        RebootRequired,
        Cancelled,
        Busy,
        Failed
    }

    public sealed record PostLaunchReport(PostLaunchOutcome Outcome, string Title, string Message, string? TargetVersion);

    internal enum ServiceRestartDecision
    {
        Ready = 0,
        StateChanged = 3,
        UnknownTunnelMode = 4,
        TunnelOff = 5,
        ConflictingTunnelMode = 6
    }

    internal readonly record struct ServiceRestartPlan(bool ServiceRunning, bool AutoConnect, bool RestoreTunnel);

    /// <summary>
    /// Success is proven by the installed version and file hashes, never by an exit
    /// code alone (ARCH-B-PRODUCT §2.2). Runs right after the new GUI starts.
    /// </summary>
    public static class UpdateRecovery
    {
        public static PostLaunchReport? EvaluateAndApply(UpdateOptions options)
        {
            var marker = UpdateMarkerStore.Read(options);
            if (marker == null || UpdateInstallerGuard.Check(options) != InstallerGuardStatus.Idle ||
                UpdateInstaller.PreviousInstallerStillRunning(marker)) return null;
            var installed = InstalledRelease.Read(options);
            if (UpdateMarkerStore.IsSuperseded(marker, installed.ReleaseVersion)) return null;
            if (marker.ReportedAt != null && marker.Outcome != UpdateOutcomes.RebootRequired)
            {
                if (!options.UserCache && DateTimeOffset.UtcNow - marker.ReportedAt.Value > TimeSpan.FromDays(7))
                    UpdateMarkerStore.Delete(options);
                return null;
            }

            // R4.3: no success, no service change and no marker deletion before the
            // recovery host writes its completed result. A marker older than 10 minutes
            // is resolved by version/hashes instead of deferring forever (A6).
            if (marker.RecoveryPath != null && !marker.RecoveryComplete)
            {
                var markerAge = DateTimeOffset.UtcNow -
                                (marker.RecoveryResultAt ?? marker.StartedAt);
                if (marker.RecoveryError == null && markerAge < TimeSpan.FromMinutes(10))
                {
                    UpdateLog.Info("post-launch: recovery result is not ready; report deferred");
                    return null;
                }
                if (marker.RecoveryError == null)
                    UpdateLog.Warn("post-launch: recovery marker is stuck; resolving by version/hashes");
            }

            var bootChanged = BootChanged(options, marker);
            if (bootChanged)
            {
                marker.RebootRequired = false;
                if (marker.InstallerExitCode is 3010 or 1641)
                {
                    UpdateLog.Info("post-launch: reboot detected; clearing saved 3010/1641");
                    marker.InstallerExitCode = null;
                }
            }
            var appHash = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.ExecutableName));
            var serviceHash = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.ServiceExecutableName));
            var driverHash = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.DriverFileName));

            var versionMatches = !string.IsNullOrEmpty(marker.To) &&
                                 string.Equals(installed.ReleaseVersion, marker.To, StringComparison.Ordinal);
            var appMatches = marker.AppSha256 is not { Length: > 0 } || string.Equals(appHash, marker.AppSha256, StringComparison.OrdinalIgnoreCase);
            var serviceMatches = marker.ServiceSha256 is not { Length: > 0 } || string.Equals(serviceHash, marker.ServiceSha256, StringComparison.OrdinalIgnoreCase);
            var driverMatches = marker.WindivertSha256 is not { Length: > 0 } || string.Equals(driverHash, marker.WindivertSha256, StringComparison.OrdinalIgnoreCase);
            var recoveryError = marker.RecoveryError;
            var filesMatch = appMatches && serviceMatches && driverMatches;
            var pendingReboot = marker.RebootRequired ||
                marker.InstallerExitCode is 3010 or 1641 ||
                (versionMatches && marker.InstallerExitCode is null or 0 && InstalledRelease.PendingReboot(options));
            var previousVersionPresent = marker.From != null &&
                string.Equals(installed.ReleaseVersion, marker.From, StringComparison.Ordinal);

            PostLaunchOutcome outcome;
            string title;
            string message;
            if (!string.IsNullOrEmpty(recoveryError))
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Обновление не завершилось";
                message = recoveryError == "wait_timeout"
                    ? UpdateTexts.RecoveryWaitTimeout
                    : UpdateTexts.RecoveryResultFailed;
            }
            else if (pendingReboot)
            {
                // The service is intentionally left stopped until the reboot; a pending
                // reboot must not be reported as a failed installation.
                outcome = PostLaunchOutcome.RebootRequired;
                title = "Требуется перезагрузка";
                message = RebootMessage(options, marker, installed.ReleaseVersion);
            }
            else if (versionMatches && !filesMatch)
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Обновление не завершилось";
                message = UpdateTexts.FilesMismatch;
            }
            else if (marker.ServiceMissing)
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Служба MIGA не найдена";
                message = UpdateTexts.ServiceMissing;
            }
            else if (marker.Outcome == UpdateOutcomes.HandshakeTimeout && !versionMatches)
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Обновление не завершилось";
                message = UpdateTexts.InstallerHandshakeTimeout;
            }
            else if (marker.WasServiceRunning && (versionMatches || previousVersionPresent) &&
                !ServiceReady(options, marker, previousVersionPresent && !versionMatches,
                    waitForService: bootChanged || !marker.TunnelStateCaptured))
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Не удалось восстановить туннель MIGA";
                marker.ServiceStartError ??= "tunnel_not_ready";
                var restart = CheckServiceRestart(options, marker, installed.ReleaseVersion, out _);
                message = restart == ServiceRestartDecision.Ready
                    ? UpdateTexts.TunnelNotRestored + " " + UpdateTexts.RestartServiceFromUpdates
                    : WithRestartReason(UpdateTexts.TunnelNotRestored, restart);
            }
            else if (versionMatches)
            {
                outcome = PostLaunchOutcome.Success;
                title = UpdateTexts.Success(marker.To ?? "");
                message = marker.TunnelStateCaptured && marker.WasTunnelActive
                    ? UpdateTexts.TunnelRestored : "Настройки и маршруты сохранены.";
            }
            else if (marker.InstallerExitCode == 1602)
            {
                outcome = PostLaunchOutcome.Cancelled;
                title = "Установка отменена";
                message = UpdateTexts.Cancelled(marker.From);
            }
            else if (marker.InstallerExitCode == 1618 || marker.Outcome == UpdateOutcomes.Busy)
            {
                outcome = PostLaunchOutcome.Busy;
                title = "Windows занята другой установкой";
                message = UpdateTexts.Busy;
            }
            else if (marker.InstallerExitCode is 1603 or 1622 or 1625)
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Обновление не завершилось";
                message = UpdateTexts.InstallFailed(marker.From);
            }
            else
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Обновление не завершилось";
                message = UpdateTexts.InstallFailed(marker.From);
            }

            UpdateLog.Info($"post-launch outcome={outcome} from={marker.From} to={marker.To} " +
                           $"installed={installed.ReleaseVersion} app_hash_match={appMatches} " +
                           $"service_hash_match={serviceMatches} driver_hash_match={driverMatches} " +
                           $"exit_code={marker.InstallerExitCode} tunnel_error={marker.ServiceStartError}");

            marker.Outcome = outcome switch
            {
                PostLaunchOutcome.Success => UpdateOutcomes.Success,
                PostLaunchOutcome.RebootRequired => UpdateOutcomes.RebootRequired,
                PostLaunchOutcome.Cancelled => UpdateOutcomes.Cancelled,
                PostLaunchOutcome.Busy => UpdateOutcomes.Busy,
                _ => marker.Outcome == UpdateOutcomes.HandshakeTimeout
                    ? UpdateOutcomes.HandshakeTimeout : UpdateOutcomes.Failed
            };
            marker.RebootRequired = outcome == PostLaunchOutcome.RebootRequired;
            marker.Detail = $"installed={installed.ReleaseVersion} app_match={appMatches} service_match={serviceMatches}";
            marker.ReportedAt = DateTimeOffset.UtcNow;
            if (options.UserCache)
            {
                // Machine recovery belongs to the installer. A user may only acknowledge it locally.
                var receipt = Path.Combine(options.UpdatesRoot, "last-recovery.txt");
                var key = marker.StartedAt.ToUnixTimeMilliseconds() + "/" + marker.Outcome;
                if (outcome != PostLaunchOutcome.RebootRequired && File.Exists(receipt) &&
                    File.ReadAllText(receipt) == key) return null;
                Directory.CreateDirectory(options.UpdatesRoot);
                File.WriteAllText(receipt, key);
                return new PostLaunchReport(outcome, title, message, marker.To);
            }
            UpdateMarkerStore.WriteResult(options, marker, marker.Outcome, marker.Detail);
            if (outcome == PostLaunchOutcome.Success) UpdateMarkerStore.Delete(options);
            else UpdateMarkerStore.Write(options, marker);
            return new PostLaunchReport(outcome, title, message, marker.To);
        }

        internal static bool BootChanged(UpdateOptions options, UpdateMarker marker)
        {
            // A5: reboot is detected by the 32-bit tick counter written by the recovery
            // script. Wall-clock boot time is only diagnostic; CIM/access failures must
            // not clear a saved 3010.
            var currentTick = (uint)(options.CurrentTickOverride ?? unchecked((uint)Environment.TickCount64));
            var bootChanged = false;
            if (marker.BootTickMs is { } storedTickValue)
            {
                var storedTick = unchecked((uint)storedTickValue);
                const uint thirtyDaysMs = 30u * 24u * 60u * 60u * 1000u;
                var elapsed = currentTick >= storedTick
                    ? currentTick - storedTick
                    : (uint)(0xFFFFFFFFu - storedTick) + currentTick + 1u;
                bootChanged = elapsed > thirtyDaysMs;
                UpdateLog.Info($"post-launch boot ticks current={currentTick} stored={storedTick} " +
                               $"elapsed={elapsed} reboot={bootChanged}");
            }
            // The recorded boot instant also distinguishes a quick reboot whose new
            // uptime happens to be greater than the preceding uptime.
            var currentBoot = options.CurrentBootTimeOverride ??
                              DateTimeOffset.UtcNow.AddMilliseconds(0 - (options.CurrentTickOverride ??
                                  Environment.TickCount64));
            if ((marker.BootTimeUtc is { } oldBoot && currentBoot > oldBoot.AddSeconds(5)) ||
                (marker.BootTimeUtc == null && marker.RecoveryResultAt is { } recoveryResultAt &&
                 currentBoot > recoveryResultAt.AddMinutes(2)))
                bootChanged = true;
            return bootChanged;
        }

        internal const string WaitForUpdate = "Дождитесь завершения обновления MIGA.";

        public static string? ServiceStartBlockReason(UpdateOptions options)
        {
            var marker = UpdateMarkerStore.Read(options);
            if (marker == null) return null;
            var installed = InstalledRelease.Read(options).ReleaseVersion;
            if (UpdateMarkerStore.IsSuperseded(marker, installed))
                return null;
            if (UpdateMarkerStore.RebootPending(options, marker, installed) ||
                (marker.InstallerExitCode == 0 && InstalledRelease.PendingReboot(options)))
                return UpdateTexts.RebootRequired;
            return IsRecoveryPending(marker) ? WaitForUpdate : null;
        }

        internal static string? InstallApprovalBlockReason(UpdateOptions options, InstallApprovalContext? approval,
            string? target, bool markerValidatedByHelper = false)
        {
            var marker = UpdateMarkerStore.Read(options);
            var installed = InstalledRelease.Read(options).ReleaseVersion;
            if (UpdateMarkerStore.RebootPending(options, marker, installed) || InstalledRelease.PendingReboot(options))
                return UpdateTexts.RebootRequired;

            if (approval == null || approval.OwnerPid <= 0 || approval.RecoveryPid <= 0 ||
                string.IsNullOrWhiteSpace(approval.EventName) || string.IsNullOrWhiteSpace(approval.OperatorSid) ||
                string.IsNullOrWhiteSpace(target)) return WaitForUpdate;

            // The authenticated elevated helper performs a mandatory read with its own token
            // before sending the approval context and rechecks the marker before releasing MSI.
            if (marker == null) return markerValidatedByHelper ? null : WaitForUpdate;

            return ElevatedUpdate.MatchesOperator(marker, approval.OwnerPid, approval.SessionId, approval.OperatorSid) &&
                marker.Event == approval.EventName && marker.To == target && marker.RecoveryPid == approval.RecoveryPid &&
                marker.InstallerExitCode == null && marker.Outcome == null && IsRecoveryPending(marker)
                ? null : WaitForUpdate;
        }

        public static bool IsRecoveryPending(UpdateOptions options) =>
            IsRecoveryPending(UpdateMarkerStore.Read(options));

        internal static string RebootMessage(UpdateOptions options, UpdateMarker? marker, string? installedVersion)
        {
            if (marker?.InstallerExitCode == 1641) return UpdateTexts.RebootInitiated;
            if (marker is { InstallerExitCode: 3010, ServiceRestarted: true }) return UpdateTexts.ServiceRestartedRebootPending;
            var restart = CheckServiceRestart(options, marker, installedVersion, out _);
            return restart == ServiceRestartDecision.Ready ? UpdateTexts.RestartServiceBeforeReboot :
                WithRestartReason(UpdateTexts.RebootRequired, restart);
        }

        internal static string WithRestartReason(string message, ServiceRestartDecision decision) =>
            decision is ServiceRestartDecision.Ready or ServiceRestartDecision.StateChanged
                ? message : message + " " + RestartRejectionMessage(decision);

        internal static string RestartRejectionMessage(ServiceRestartDecision decision) => decision switch
        {
            ServiceRestartDecision.UnknownTunnelMode => "Не удалось определить режим VPN. Проверьте состояние VPN на главном экране.",
            ServiceRestartDecision.TunnelOff => "VPN отключён. Чтобы снова использовать его, подключите VPN на главном экране.",
            ServiceRestartDecision.ConflictingTunnelMode => "Текущий режим VPN отличается от режима до обновления. Проверьте его на главном экране.",
            _ => "Состояние обновления или службы изменилось. Откройте окно обновления ещё раз и проверьте журнал."
        };

        internal static bool CanRestartService(UpdateOptions options, UpdateMarker? marker, string? installedVersion) =>
            CheckServiceRestart(options, marker, installedVersion, out _) == ServiceRestartDecision.Ready;

        internal static ServiceRestartDecision CheckServiceRestart(UpdateOptions options, UpdateMarker? marker,
            string? installedVersion, out ServiceRestartPlan plan)
        {
            plan = default;
            if (marker is not { WasServiceRunning: true, ServiceMissing: false, ServiceRestarted: false } ||
                marker.RecoveryError != null || (marker.RecoveryPath != null && !marker.RecoveryComplete) ||
                !string.Equals(marker.To, installedVersion, StringComparison.Ordinal) ||
                installedVersion == null || InstalledRelease.PendingRebootState(options) != false)
                return ServiceRestartDecision.StateChanged;
            var restartPending = UpdateMarkerStore.RebootPending(options, marker, installedVersion);
            if ((restartPending && marker.InstallerExitCode != 3010) ||
                !MatchesInstalledFile(options.ExecutableName, marker.AppSha256) ||
                !MatchesInstalledFile(options.ServiceExecutableName, marker.ServiceSha256) ||
                !MatchesInstalledFile(options.DriverFileName, marker.WindivertSha256))
                return ServiceRestartDecision.StateChanged;
            try
            {
                var (status, startupMode, autoConnect, confirmedOff) =
                    options.RestartServiceStateOverride?.Invoke() ?? ReadRestartServiceState(options);
                if (startupMode is not (ServiceStartMode.Automatic or ServiceStartMode.Manual) ||
                    status is not (ServiceControllerStatus.Running or ServiceControllerStatus.Stopped))
                    return ServiceRestartDecision.StateChanged;
                if (autoConnect is not { } connect) return ServiceRestartDecision.UnknownTunnelMode;
                if (marker.TunnelStateCaptured && !marker.WasTunnelActive && connect)
                    return ServiceRestartDecision.ConflictingTunnelMode;
                if (marker.TunnelStateCaptured && marker.WasTunnelActive && confirmedOff && !connect)
                    return ServiceRestartDecision.TunnelOff;
                if (!restartPending && marker.ServiceStartError == null &&
                    ServiceReady(options, marker, rolledBack: false, waitForService: false))
                    return ServiceRestartDecision.StateChanged;
                plan = new ServiceRestartPlan(status == ServiceControllerStatus.Running, connect,
                    marker.TunnelStateCaptured ? marker.WasTunnelActive && (!marker.TunnelModeWasRunning || connect) : connect);
                return ServiceRestartDecision.Ready;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
                or System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                UpdateLog.Warn("could not read service restart state: " + error.Message);
                return ServiceRestartDecision.StateChanged;
            }

            bool MatchesInstalledFile(string name, string? expected) => expected is { Length: 64 } &&
                string.Equals(InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, name)), expected, StringComparison.OrdinalIgnoreCase);
        }

        private static (ServiceControllerStatus? Status, ServiceStartMode? StartupMode, bool? AutoConnect, bool ConfirmedOff)
            ReadRestartServiceState(UpdateOptions options)
        {
            var manager = new LocalServiceManager();
            var status = manager.GetWindowsServiceStatus();
            var mode = LocalServiceManager.ReadWindowsServiceStartMode();
            var autoConnect = LocalServiceManager.ReadTunnelStartupMode();
            var confirmedOff = false;
            if (status == ServiceControllerStatus.Running && autoConnect == false)
            {
                try
                {
                    confirmedOff = manager.IsReadyAfterUpdateAsync(Path.Combine(options.InstallDirectory, "config.json"), false)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidOperationException) { /* No current receipt during failed service initialization. */ }
            }
            return (status, mode, autoConnect, confirmedOff);
        }

        private static bool IsRecoveryPending(UpdateMarker? marker)
        {
            return marker?.RecoveryPath != null && !marker.RecoveryComplete &&
                   marker.RecoveryError == null &&
                   DateTimeOffset.UtcNow - (marker.RecoveryResultAt ?? marker.StartedAt) < TimeSpan.FromMinutes(10);
        }

        private static bool ServiceReady(UpdateOptions options, UpdateMarker marker, bool rolledBack, bool waitForService)
        {
            if (options.TunnelReadinessOverride is { } readiness) return readiness(ExpectedTunnelAfterUpdate(marker, null));
            var service = new LocalServiceManager();
            // Boot and older recovery hosts can open the GUI before the tunnel is ready.
            // The current recovery host already waited on the normal post-install path.
            var deadline = Stopwatch.StartNew();
            var wait = waitForService ? TimeSpan.FromSeconds(15) : TimeSpan.Zero;
            do
            {
                try
                {
                    if (rolledBack && marker.LegacyServiceRestored && !LocalServiceManager.HasTunnelControls())
                        return service.GetWindowsServiceStatus() == ServiceControllerStatus.Running;
                    var startupMode = LocalServiceManager.ReadTunnelStartupMode();
                    var expected = ExpectedTunnelAfterUpdate(marker, startupMode);
                    if (marker.TunnelModeWasRunning && startupMode == false) marker.WasTunnelActive = false;
                    if (service.IsReadyAfterUpdateAsync(Path.Combine(options.InstallDirectory, "config.json"), expected)
                        .GetAwaiter().GetResult()) return true;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                    or UnauthorizedAccessException or IOException or OperationCanceledException)
                {
                    UpdateLog.Warn("post-launch tunnel readiness unavailable: " + error.Message);
                }
                if (deadline.Elapsed >= wait) break;
                Thread.Sleep(250);
            } while (true);

            return false;
        }

        internal static bool ExpectedTunnelAfterUpdate(UpdateMarker marker, bool? startupMode) =>
            !(marker.TunnelModeWasRunning && startupMode == false) &&
            ((marker.TunnelStateCaptured && !marker.ServiceRestarted && marker.WasTunnelActive) ||
             (startupMode ?? marker.WasTunnelActive));
    }
}
