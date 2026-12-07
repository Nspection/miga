using System;
using System.IO;
using System.ServiceProcess;

namespace MIGA_Agent.Updater
{
    public enum PostLaunchOutcome
    {
        Success,
        RebootRequired,
        Failed
    }

    public sealed record PostLaunchReport(PostLaunchOutcome Outcome, string Title, string Message, string? TargetVersion);

    /// <summary>
    /// Success is proven by the installed version and file hashes, never by an exit
    /// code alone (ARCH-B-PRODUCT Р’В§2.2). Runs right after the new GUI starts.
    /// </summary>
    public static class UpdateRecovery
    {
        public static PostLaunchReport? EvaluateAndApply(UpdateOptions options)
        {
            var marker = UpdateMarkerStore.Read(options);
            if (marker == null) return null;
            if (marker.ReportedAt != null && marker.Outcome != "reboot-required")
            {
                if (DateTimeOffset.UtcNow - marker.ReportedAt.Value > TimeSpan.FromDays(7))
                    UpdateMarkerStore.Delete(options);
                return null;
            }

            var installed = InstalledRelease.Read(options);
            var currentBoot = DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);
            if (marker.RebootRequired && marker.BootTimeUtc is { } boot &&
                Math.Abs((currentBoot - boot).TotalMinutes) > 2)
            {
                marker.RebootRequired = false;
                UpdateLog.Info("post-launch: reboot detected, clearing reboot-required marker flag");
            }
            var appHash = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.ExecutableName));
            var serviceHash = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.ServiceExecutableName));
            var driverHash = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.DriverFileName));

            var versionMatches = !string.IsNullOrEmpty(marker.To) &&
                                 string.Equals(installed.ReleaseVersion, marker.To, StringComparison.Ordinal);
            var appMatches = marker.AppSha256 is not { Length: > 0 } || string.Equals(appHash, marker.AppSha256, StringComparison.OrdinalIgnoreCase);
            var serviceMatches = marker.ServiceSha256 is not { Length: > 0 } || string.Equals(serviceHash, marker.ServiceSha256, StringComparison.OrdinalIgnoreCase);
            var driverMatches = marker.WindivertSha256 is not { Length: > 0 } || string.Equals(driverHash, marker.WindivertSha256, StringComparison.OrdinalIgnoreCase);

            PostLaunchOutcome outcome;
            string title;
            string message;
            if (versionMatches && appMatches && serviceMatches)
            {
                var pendingReboot = !driverMatches || marker.RebootRequired ||
                    (options.PendingRebootOverride ?? InstalledRelease.PendingReboot());
                if (pendingReboot)
                {
                    // Re-evaluate after the reboot: the marker stays until the pending
                    // flag is clear, then the same checks can report success.
                    outcome = PostLaunchOutcome.RebootRequired;
                    title = "Р СћРЎР‚Р ВµР В±РЎС“Р ВµРЎвЂљРЎРѓРЎРЏ Р С—Р ВµРЎР‚Р ВµР В·Р В°Р С–РЎР‚РЎС“Р В·Р С”Р В°";
                    message = UpdateTexts.RebootRequired;
                }
                else
                {
                    if (marker.WasServiceRunning && !IsServiceRunning(options.ServiceName))
                    {
                        outcome = PostLaunchOutcome.Failed;
                        title = "Р С›Р В±Р Р…Р С•Р Р†Р В»Р ВµР Р…Р С‘Р Вµ Р Р…Р Вµ Р В·Р В°Р Р†Р ВµРЎР‚РЎв‚¬Р С‘Р В»Р С•РЎРѓРЎРЉ";
                        message = UpdateTexts.ServiceNotStarted;
                    }
                    else
                    {
                        outcome = PostLaunchOutcome.Success;
                        title = UpdateTexts.Success(marker.To ?? "");
                        message = marker.WasTunnelActive ? UpdateTexts.TunnelWasOff : "Р СњР В°РЎРѓРЎвЂљРЎР‚Р С•Р в„–Р С”Р С‘ Р С‘ Р СР В°РЎР‚РЎв‚¬РЎР‚РЎС“РЎвЂљРЎвЂ№ РЎРѓР С•РЎвЂ¦РЎР‚Р В°Р Р…Р ВµР Р…РЎвЂ№.";
                    }
                }
            }
            else if (versionMatches && !appMatches)
            {
                outcome = PostLaunchOutcome.RebootRequired;
                title = "Р СћРЎР‚Р ВµР В±РЎС“Р ВµРЎвЂљРЎРѓРЎРЏ Р С—Р ВµРЎР‚Р ВµР В·Р В°Р С–РЎР‚РЎС“Р В·Р С”Р В°";
                message = UpdateTexts.FilesMismatch;
            }
            else
            {
                outcome = PostLaunchOutcome.Failed;
                title = "Р С›Р В±Р Р…Р С•Р Р†Р В»Р ВµР Р…Р С‘Р Вµ Р Р…Р Вµ Р В·Р В°Р Р†Р ВµРЎР‚РЎв‚¬Р С‘Р В»Р С•РЎРѓРЎРЉ";
                message = UpdateTexts.InstallFailed();
            }

            UpdateLog.Info($"post-launch outcome={outcome} from={marker.From} to={marker.To} " +
                           $"installed={installed.ReleaseVersion} app_hash_match={appMatches} " +
                           $"service_hash_match={serviceMatches} driver_hash_match={driverMatches}");

            if (marker.WasServiceRunning) TryStartService(options.ServiceName);

            marker.Outcome = outcome switch
            {
                PostLaunchOutcome.Success => "success",
                PostLaunchOutcome.RebootRequired => "reboot-required",
                _ => "failed"
            };
            marker.Detail = $"installed={installed.ReleaseVersion} app_match={appMatches} service_match={serviceMatches}";
            marker.ReportedAt = DateTimeOffset.UtcNow;
            UpdateMarkerStore.WriteResult(options, marker, marker.Outcome, marker.Detail);
            if (outcome == PostLaunchOutcome.Success) UpdateMarkerStore.Delete(options);
            else UpdateMarkerStore.Write(options, marker);
            return new PostLaunchReport(outcome, title, message, marker.To);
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
