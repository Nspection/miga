using System;
using System.IO;
using System.ServiceProcess;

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

    /// <summary>
    /// Success is proven by the installed version and file hashes, never by an exit
    /// code alone (ARCH-B-PRODUCT §2.2). Runs right after the new GUI starts.
    /// </summary>
    public static class UpdateRecovery
    {
        public static PostLaunchReport? EvaluateAndApply(UpdateOptions options)
        {
            var marker = UpdateMarkerStore.Read(options);
            if (marker == null) return null;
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
                (options.PendingRebootOverride ?? InstalledRelease.PendingReboot());
            var previousVersionPresent = marker.From != null &&
                string.Equals(installed.ReleaseVersion, marker.From, StringComparison.Ordinal);
            if (!options.UserCache && marker.WasServiceRunning && recoveryError == null && !pendingReboot && !marker.ServiceMissing &&
                (versionMatches ? filesMatch : previousVersionPresent))
                TryStartService(options.ServiceName);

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
            else if (versionMatches && pendingReboot && (!bootChanged || filesMatch))
            {
                // The service is intentionally left stopped until the reboot; a pending
                // reboot must not be reported as a failed installation.
                outcome = PostLaunchOutcome.RebootRequired;
                title = "Требуется перезагрузка";
                message = UpdateTexts.RebootRequired;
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
            else if (marker.WasServiceRunning && !pendingReboot && !IsServiceRunning(options.ServiceName))
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Служба MIGA не запустилась";
                message = versionMatches ? UpdateTexts.ServiceNotStarted : UpdateTexts.RollbackServiceNotStarted;
                marker.ServiceStartError ??= "start_failed";
            }
            else if (versionMatches)
            {
                outcome = PostLaunchOutcome.Success;
                title = UpdateTexts.Success(marker.To ?? "");
                message = marker.WasTunnelActive ? UpdateTexts.TunnelWasOff : "Настройки и маршруты сохранены.";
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
                           $"service_hash_match={serviceMatches} driver_hash_match={driverMatches}");

            marker.Outcome = outcome switch
            {
                PostLaunchOutcome.Success => UpdateOutcomes.Success,
                PostLaunchOutcome.RebootRequired => UpdateOutcomes.RebootRequired,
                PostLaunchOutcome.Cancelled => UpdateOutcomes.Cancelled,
                PostLaunchOutcome.Busy => UpdateOutcomes.Busy,
                _ => UpdateOutcomes.Failed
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

        public static string? ServiceStartBlockReason(UpdateOptions options)
        {
            var marker = UpdateMarkerStore.Read(options);
            if (marker == null || UpdateMarkerStore.IsSuperseded(marker, InstalledRelease.Read(options).ReleaseVersion))
                return null;
            if ((marker.RebootRequired || marker.InstallerExitCode is 3010 or 1641) && !BootChanged(options, marker))
                return UpdateTexts.RebootRequired;
            return IsRecoveryPending(marker) ? "Дождитесь завершения обновления MIGA." : null;
        }

        public static bool IsRecoveryPending(UpdateOptions options) =>
            IsRecoveryPending(UpdateMarkerStore.Read(options));

        private static bool IsRecoveryPending(UpdateMarker? marker)
        {
            return marker?.RecoveryPath != null && !marker.RecoveryComplete &&
                   marker.RecoveryError == null &&
                   DateTimeOffset.UtcNow - (marker.RecoveryResultAt ?? marker.StartedAt) < TimeSpan.FromMinutes(10);
        }

        private static bool IsServiceRunning(string name)
        {
            try
            {
                using var controller = new ServiceController(name);
                return controller.Status == ServiceControllerStatus.Running;
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        private static void TryStartService(string name)
        {
            try
            {
                using var controller = new ServiceController(name);
                if (controller.Status == ServiceControllerStatus.Running) return;
                UpdateLog.Info($"post-launch start of {name}");
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                or System.TimeoutException)
            {
                UpdateLog.Warn($"post-launch service start failed: {error.Message}");
            }
        }
    }
}
