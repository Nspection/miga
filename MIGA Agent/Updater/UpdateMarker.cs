using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// Cross-process marker from ARCH-B-PRODUCT Р’В§2.4. The GUI dies, msiexec works
    /// without it and the CA relaunches a new GUI; the marker is the only memory.
    /// </summary>
    public sealed class UpdateMarker
    {
        [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
        [JsonPropertyName("stage")] public string Stage { get; set; } = "launched";
        [JsonPropertyName("from")] public string? From { get; set; }
        [JsonPropertyName("to")] public string? To { get; set; }
        [JsonPropertyName("package")] public string? Package { get; set; }
        [JsonPropertyName("package_sha256")] public string? PackageSha256 { get; set; }
        [JsonPropertyName("app_sha256")] public string? AppSha256 { get; set; }
        [JsonPropertyName("service_sha256")] public string? ServiceSha256 { get; set; }
        [JsonPropertyName("windivert_sha256")] public string? WindivertSha256 { get; set; }
        [JsonPropertyName("previous_service_sha256")] public string? PreviousServiceSha256 { get; set; }
        [JsonPropertyName("previous_windivert_sha256")] public string? PreviousWindivertSha256 { get; set; }
        [JsonPropertyName("was_service_running")] public bool WasServiceRunning { get; set; }
        [JsonPropertyName("was_tunnel_active")] public bool WasTunnelActive { get; set; }
        [JsonPropertyName("tunnel_mode_was_running")] public bool TunnelModeWasRunning { get; set; }
        [JsonPropertyName("tunnel_state_captured")] public bool TunnelStateCaptured { get; set; }
        [JsonPropertyName("event")] public string? Event { get; set; }
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("operator_sid")] public string? OperatorSid { get; set; }
        [JsonPropertyName("session_id")] public int SessionId { get; set; }
        [JsonPropertyName("install_dir")] public string? InstallDir { get; set; }
        [JsonPropertyName("recovery_path")] public string? RecoveryPath { get; set; }
        [JsonPropertyName("recovery_sha256")] public string? RecoverySha256 { get; set; }
        [JsonPropertyName("recovery_host_path")] public string? RecoveryHostPath { get; set; }
        [JsonPropertyName("recovery_host_sha256")] public string? RecoveryHostSha256 { get; set; }
        [JsonPropertyName("recovery_release")] public string? RecoveryRelease { get; set; }
        [JsonPropertyName("recovery_pid")] public int? RecoveryPid { get; set; }
        [JsonPropertyName("recovery_complete")] public bool RecoveryComplete { get; set; }
        [JsonPropertyName("recovery_result_at")] public DateTimeOffset? RecoveryResultAt { get; set; }
        [JsonPropertyName("recovery_error")] public string? RecoveryError { get; set; }
        [JsonPropertyName("service_missing")] public bool ServiceMissing { get; set; }
        [JsonPropertyName("boot_tick_ms")] public long? BootTickMs { get; set; }
        [JsonPropertyName("service_start_error")] public string? ServiceStartError { get; set; }
        [JsonPropertyName("service_restarted")] public bool ServiceRestarted { get; set; }
        [JsonPropertyName("legacy_service_restored")] public bool LegacyServiceRestored { get; set; }
        [JsonPropertyName("pending_installer_pid")] public int? PendingInstallerPid { get; set; }
        [JsonPropertyName("pending_installer_started_at")] public DateTime? PendingInstallerStartedAt { get; set; }
        [JsonPropertyName("installer_exit_code")] public int? InstallerExitCode { get; set; }
        [JsonPropertyName("reboot_required")] public bool RebootRequired { get; set; }
        [JsonPropertyName("boot_time_utc")] public DateTimeOffset? BootTimeUtc { get; set; }
        [JsonPropertyName("started_at")] public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        [JsonPropertyName("outcome")] public string? Outcome { get; set; }
        [JsonPropertyName("detail")] public string? Detail { get; set; }
        [JsonPropertyName("reported_at")] public DateTimeOffset? ReportedAt { get; set; }
    }

    /// <summary>
    /// Marker outcome values. The installer, the recovery host and the UI must agree on
    /// these strings: a marker whose outcome contradicts installer_exit_code/reboot_required
    /// (for example outcome=reboot-required with reboot_required=false) is not acceptable evidence.
    /// </summary>
    public static class UpdateOutcomes
    {
        public const string Success = "success";
        public const string Cancelled = "cancelled";
        public const string Busy = "busy";
        public const string Failed = "failed";
        public const string HandshakeTimeout = "handshake-timeout";
        public const string RebootRequired = "reboot-required";

        /// <summary>
        /// Terminal outcome of an msiexec exit that happened before the CA handshake. The GUI
        /// is still open in that case, so this is what the marker and the window report.
        /// </summary>
        public static string ForEarlyExit(int? exitCode) => exitCode switch
        {
            1602 => Cancelled,
            1618 => Busy,
            3010 or 1641 => RebootRequired,
            _ => Failed
        };
    }

    public static class UpdateMarkerStore
    {
        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string PathFor(UpdateOptions options) => Path.Combine(options.UserCache ? new UpdateOptions().UpdatesRoot : options.UpdatesRoot, "state.json");

        public static UpdateMarker? Read(UpdateOptions options) => ReadFile(PathFor(options));

        public static UpdateMarker? ReadFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<UpdateMarker>(File.ReadAllBytes(path), Json);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UpdateLog.Warn("marker read failed: " + error.Message);
                return null;
            }
        }

        public static void Write(UpdateOptions options, UpdateMarker marker)
        {
            if (!TryWrite(options, marker, out var detail))
                UpdateLog.Warn("marker write failed: " + detail);
        }

        /// <summary>
        /// Durable marker write. Installation must not start unless this returns true:
        /// after the GUI exits the marker is the only memory of the previous service state.
        /// </summary>
        public static bool TryWrite(UpdateOptions options, UpdateMarker marker, out string? detail)
        {
            detail = null;
            try
            {
                Directory.CreateDirectory(options.UpdatesRoot);
                var path = PathFor(options);
                var temporary = path + ".tmp";
                var bytes = JsonSerializer.SerializeToUtf8Bytes(marker, Json);
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                           4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                detail = error.Message;
                return false;
            }
        }

        public static void Delete(UpdateOptions options)
        {
            try
            {
                var path = PathFor(options);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("marker delete failed: " + error.Message);
            }
        }

        // Keep history and active recovery, but ignore a completed attempt superseded by a later MSI.
        public static bool IsSuperseded(UpdateMarker? marker, string? installedVersion) =>
            marker != null &&
            (marker.ReportedAt != null || marker.RecoveryComplete ||
                (marker.RecoveryPath == null && (marker.InstallerExitCode != null ||
                    marker.Outcome == UpdateOutcomes.HandshakeTimeout))) &&
            Version.TryParse(marker.To, out var target) &&
            Version.TryParse(installedVersion, out var installed) && installed > target;

        /// <summary>
        /// True when the retained marker describes a finished attempt that left the previous
        /// version installed, so «Повторить обновление» can reuse the verified package.
        /// A marker is not offered while the recovery host is still working on this attempt.
        /// </summary>
        public static bool OffersRetry(UpdateMarker? marker, string? installedVersion)
        {
            if (marker == null || string.IsNullOrEmpty(marker.To) || IsSuperseded(marker, installedVersion)) return false;
            // Older versions could write a busy marker without an installer exit code.
            if (marker.InstallerExitCode == null &&
                marker.Outcome is not (UpdateOutcomes.Busy or UpdateOutcomes.HandshakeTimeout)) return false;
            if (string.Equals(installedVersion, marker.To, StringComparison.Ordinal)) return false;
            if (marker.Outcome != null &&
                marker.Outcome is not (UpdateOutcomes.Cancelled or UpdateOutcomes.Busy or UpdateOutcomes.Failed or
                    UpdateOutcomes.HandshakeTimeout))
                return false;
            if (marker.RecoveryPath != null && !marker.RecoveryComplete && marker.RecoveryError == null)
                return false;
            return DateTimeOffset.UtcNow - marker.StartedAt <= TimeSpan.FromDays(7);
        }

        /// <summary>
        /// A retained restart request applies even if the target version will appear only
        /// after reboot. A newer installation supersedes the request.
        /// </summary>
        public static bool RebootPending(UpdateOptions options, UpdateMarker? marker, string? installedVersion) =>
            marker != null && (marker.RebootRequired || marker.InstallerExitCode is 3010 or 1641) &&
            !IsSuperseded(marker, installedVersion) && !UpdateRecovery.BootChanged(options, marker);

        /// <summary>User text for the retained attempt; the window adds the two actions.</summary>
        public static string RetryText(UpdateMarker marker)
        {
            if (marker.ServiceMissing) return UpdateTexts.ServiceMissing;
            if (marker.Outcome == UpdateOutcomes.Failed && marker.ServiceStartError != null)
                return UpdateTexts.RollbackServiceNotStarted;
            if (marker.InstallerExitCode == 1618 || marker.Outcome == UpdateOutcomes.Busy)
                return UpdateTexts.Busy;
            if (marker.Outcome == UpdateOutcomes.HandshakeTimeout) return UpdateTexts.InstallerHandshakeTimeout;
            if (marker.InstallerExitCode == 1602) return UpdateTexts.Cancelled(marker.From);
            return UpdateTexts.InstallFailed(marker.From);
        }

        /// <summary>result.json is the durable report for support (ARCH-B Р’В§2.2 step 10).</summary>
        public static void WriteResult(UpdateOptions options, UpdateMarker marker, string outcome, string? detail)
        {
            try
            {
                var directory = Path.Combine(options.UpdatesRoot, marker.To ?? "unknown");
                Directory.CreateDirectory(directory);
                var document = new
                {
                    schema = 1,
                    from = marker.From,
                    to = marker.To,
                    package = marker.Package,
                    package_sha256 = marker.PackageSha256,
                    app_sha256 = marker.AppSha256,
                    service_sha256 = marker.ServiceSha256,
                    windivert_sha256 = marker.WindivertSha256,
                    installer_exit_code = marker.InstallerExitCode,
                    reboot_required = marker.RebootRequired,
                    recovery_complete = marker.RecoveryComplete,
                    recovery_error = marker.RecoveryError,
                    service_start_error = marker.ServiceStartError,
                    outcome,
                    detail,
                    reported_at = DateTimeOffset.UtcNow.ToString("O")
                };
                var path = Path.Combine(directory, "result.json");
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(document, Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("result.json write failed: " + error.Message);
            }
        }
    }
}
