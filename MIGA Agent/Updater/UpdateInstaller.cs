using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Threading;
using MIGA_Agent.Services;

namespace MIGA_Agent.Updater
{
    public enum InstallLaunchOutcome
    {
        Handshake,
        ExitedEarly,
        Busy,
        TimedOut,
        LaunchFailed
    }

    public sealed record InstallLaunchResult(
        InstallLaunchOutcome Outcome,
        int? ExitCode,
        UpdateFailure? Failure,
        string? EventName,
        int InstallerProcessId,
        TunnelServices? PreviousTunnel = null);

    /// <summary>
    /// Stops MigaClient/WinDivert, writes the marker, starts msiexec as one quoted
    /// argument line and waits for the CA handshake. The GUI closes only after the
    /// handshake, so an early 1618/1602/1603 keeps the user in the app.
    /// </summary>
    public class UpdateInstaller
    {
        internal string? OperatorSid { get; set; }
        private readonly UpdateOptions options;
        private readonly UpdatePreflight preflight;

        public UpdateInstaller(UpdateOptions options, UpdatePreflight preflight)
        {
            this.options = options;
            this.preflight = preflight;
        }

        /// <summary>Test seam: replaces the msiexec startup (busy/timeout regressions).</summary>
        internal static Func<ProcessStartInfo, Process?>? ProcessStartOverride { get; set; }

        public virtual TunnelServices StopTunnel()
        {
            var previous = preflight.ReadTunnelServices();
            if (!previous.TunnelStateKnown || previous.DriverState == "Unknown")
                throw new UpdateFailure("UPD_TUNNEL_STATE", UpdateTexts.WaitForTunnelBeforeInstall,
                    $"cannot capture tunnel state: service={previous.ClientState}, driver={previous.DriverState}");
            try
            {
                StopService(options.ServiceName, allowMissing: true);
                StopService(options.DriverServiceName, allowMissing: true);
                // The SCM can report Stopped while the service image still holds its files;
                // msiexec would then schedule a reboot (3010) instead of replacing them.
                WaitForServiceExit(previous);
                return previous;
            }
            catch
            {
                // F-09: a partial stop must not leave the user's tunnel off.
                UpdateLog.Warn("tunnel stop failed; restoring previous service state");
                RestoreTunnel(previous);
                throw;
            }
        }

        /// <summary>
        /// Waits until the service process itself is gone, not only until the SCM state is
        /// Stopped. A foreign process that keeps the file open (the 3010 acceptance holder)
        /// does not block the installer: only our own service process does.
        /// </summary>
        private void WaitForServiceExit(TunnelServices previous)
        {
            if (!previous.ClientRunning && !previous.DriverRunning) return;
            var name = Path.GetFileNameWithoutExtension(options.ServiceExecutableName);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    if (Process.GetProcessesByName(name).Length == 0) return;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return;
                }
                Thread.Sleep(200);
            }
            UpdateLog.Warn($"service process '{name}' is still alive after the stop; continuing");
        }

        public virtual void RestoreTunnel(TunnelServices previous)
        {
            if (previous.ClientRunning)
            {
                StartService(options.ServiceName);
                if (previous.LegacyClient) return;
                var service = new LocalServiceManager();
                var deadline = Stopwatch.StartNew();
                bool connectAttempted = false;
                do
                {
                    try
                    {
                        if (service.IsReadyAfterUpdateAsync(Path.Combine(options.InstallDirectory, "config.json"),
                            previous.TunnelActive).GetAwaiter().GetResult()) return;
                        if (previous.TunnelActive && !connectAttempted &&
                            service.GetStatus() == ServiceControllerStatus.Stopped)
                        {
                            connectAttempted = true;
                            service.Start();
                        }
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                        or System.TimeoutException or UnauthorizedAccessException or IOException or OperationCanceledException)
                    {
                        UpdateLog.Warn("early exit tunnel recovery: " + error.Message);
                        if (connectAttempted) break;
                    }
                    Thread.Sleep(250);
                } while (deadline.Elapsed < TimeSpan.FromSeconds(10));
                UpdateLog.Warn("early exit: could not confirm previous tunnel state");
            }
            else if (previous.DriverRunning) StartService(options.DriverServiceName);
        }

        /// <summary>
        /// R4.5/round-1 recovery: runs the whole stop → launch sequence. Any exception or
        /// unsuccessful launch restores the original service state before the GUI sees the
        /// result; 3010/1641 keeps the tunnel stopped until reboot.
        /// </summary>
        public InstallLaunchResult Install(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed)
        {
            var previous = StopTunnel();
            InstallLaunchResult result;
            try
            {
                result = Launch(package, candidate, installed, previous.ClientRunning, previous.TunnelActive);
            }
            catch (Exception error)
            {
                UpdateLog.Error("install launch threw; restoring the previous service state", error);
                RestoreTunnel(previous);
                return new InstallLaunchResult(InstallLaunchOutcome.LaunchFailed, null,
                    new UpdateFailure("UPD_LAUNCH", UpdateTexts.InstallFailed(), error.Message, error),
                    null, 0, previous);
            }
            result = result with { PreviousTunnel = previous };
            if (result.Outcome == InstallLaunchOutcome.Handshake) return result;
            var reboot = result.ExitCode is 3010 or 1641 ||
                         result.Failure?.WireCode == "UPD_INSTALL_REBOOT_REQUIRED";
            if (reboot)
            {
                UpdateLog.Info("3010: the tunnel is not restarted before the reboot");
                return result;
            }
            RestoreTunnel(previous);
            return result;
        }

        private void StopService(string name, bool allowMissing)
        {
            try
            {
                using var controller = new ServiceController(name);
                if (controller.Status == ServiceControllerStatus.StartPending)
                    controller.WaitForStatus(ServiceControllerStatus.Running, options.ServiceStopTimeout);
                if (controller.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
                {
                    if (controller.Status == ServiceControllerStatus.StopPending)
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, options.ServiceStopTimeout);
                    UpdateLog.Info($"service {name} already stopped");
                    return;
                }
                if (controller.Status != ServiceControllerStatus.Running) return;
                UpdateLog.Info($"stopping service {name}");
                controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, options.ServiceStopTimeout);
                UpdateLog.Info($"service {name} stopped");
            }
            catch (InvalidOperationException error)
            {
                if (allowMissing && IsMissingServiceError(error))
                {
                    UpdateLog.Warn($"service {name} is not installed: {error.Message}");
                    return;
                }
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), $"stop {name}: {error.Message}", error);
            }
            catch (System.ComponentModel.Win32Exception error) when (allowMissing && IsMissingServiceError(error))
            {
                UpdateLog.Warn($"service {name} is not installed: {error.Message}");
                return;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), $"stop {name}: {error.Message}", error);
            }
            catch (Exception error) when (error is System.TimeoutException or System.ServiceProcess.TimeoutException)
            {
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), $"stop {name} timed out", error);
            }
        }

        /// <summary>
        /// Missing service is not a stop failure (it is already stopped); access denied,
        /// a broken handle or any other stop error must abort the installation.
        /// </summary>
        internal static bool IsMissingServiceError(Exception error) =>
            (error is InvalidOperationException ? error.InnerException : error) is
                System.ComponentModel.Win32Exception { NativeErrorCode: 1060 or 1072 };

        private void StartService(string name)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var controller = new ServiceController(name);
                    if (controller.Status == ServiceControllerStatus.Running) return;
                    if (controller.Status == ServiceControllerStatus.StopPending)
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    if (controller.Status == ServiceControllerStatus.Stopped)
                    {
                        UpdateLog.Info($"starting service {name}");
                        controller.Start();
                    }
                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    return;
                }
                catch (Exception error) when (IsMissingServiceError(error))
                {
                    UpdateLog.Warn($"service {name} is missing and cannot be restored: {error.Message}");
                    return;
                }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
                {
                    UpdateLog.Error($"service {name} cannot be started: access denied");
                    return;
                }
                catch (Exception error) when (error is InvalidOperationException or
                    System.ComponentModel.Win32Exception or System.TimeoutException or System.ServiceProcess.TimeoutException)
                {
                    UpdateLog.Warn($"service {name} start failed: {error.Message}");
                }
                if (attempt == 0) Thread.Sleep(500);
            }
            UpdateLog.Error($"service {name} was not restored after two attempts");
        }

        public static string BuildArguments(string packagePath, string? logPath, bool patch, string eventName,
            int waitPid, long waitStartFileTime, string serviceSha256)
        {
            var switchName = patch ? "/p" : "/i";
            var arguments =
                $"{switchName} \"{packagePath}\" /qb REBOOT=Suppress";
            if (!string.IsNullOrEmpty(logPath)) arguments += $" /l*v \"{logPath}\"";
            arguments +=
                $" MIGA_WAIT_EVENT=\"{eventName}\"" +
                $" MIGA_WAIT_PID={waitPid}" +
                $" MIGA_WAIT_START={waitStartFileTime}" +
                $" MIGA_SERVICE_SHA256={serviceSha256}" +
                " MIGA_RECOVER_SERVICE=1";
            return arguments;
        }

        public virtual InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed, bool wasServiceRunning, bool wasTunnelActive)
        {
            UpdateLog.Info($"install start kind={package.Kind} target={candidate.Windows.ProductVersion} " +
                           $"installed={installed.ReleaseVersion}");
            var eventName = $"Global\\MIGAUpdate-{Environment.ProcessId}-{Guid.NewGuid():N}";
            EventWaitHandle? handshake = null;
            try
            {
                handshake = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                return Fail("UPD_LAUNCH", UpdateTexts.InstallFailed(),
                    "cannot create the Global handshake event: " + error.Message, null, eventName);
            }

            var logDirectory = options.UpdatesRoot;
            Directory.CreateDirectory(logDirectory);
            var logPath = Path.Combine(logDirectory, $"install-{Sanitize(candidate.Windows.ProductVersion)}.log");
            var marker = new UpdateMarker
            {
                Stage = "launched",
                From = installed.ReleaseVersion,
                To = candidate.Windows.ProductVersion,
                Package = package.Path,
                PackageSha256 = package.Sha256,
                AppSha256 = candidate.Windows.AppSha256,
                ServiceSha256 = candidate.Windows.ServiceSha256,
                WindivertSha256 = candidate.Windows.WindivertSha256,
                PreviousServiceSha256 = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.ServiceExecutableName)),
                PreviousWindivertSha256 = InstalledRelease.HashFile(Path.Combine(options.InstallDirectory, options.DriverFileName)),
                WasServiceRunning = wasServiceRunning,
                WasTunnelActive = wasTunnelActive,
                TunnelStateCaptured = true,
                Event = eventName,
                Pid = Environment.ProcessId,
                OperatorSid = OperatorSid,
                SessionId = UpdatePreflight.CurrentSessionId,
                StartedAt = DateTimeOffset.UtcNow
            };
            // A marker that cannot be flushed is not a reliable recovery record: do not
            // stop the service or start msiexec in that case.
            if (!UpdateMarkerStore.TryWrite(options, marker, out var markerError))
            {
                handshake.Dispose();
                return Fail("UPD_MARKER", UpdateTexts.InstallFailed(),
                    "recovery marker cannot be saved: " + markerError, null, eventName);
            }

            // F-07: re-verify the directory ACL immediately before msiexec opens it.
            // Test seam: temporary test directories cannot carry the production ACL.
            if (options.HardenDownloadStaging)
                FileUpdateStateStore.TrustedDirectory.Ensure(Path.GetDirectoryName(package.Path)!);
            // F-07: keep a read-only handle from the hash check through msiexec
            // startup. A local writer cannot replace or delete the package while
            // the installer opens it.
            FileStream packageGuard;
            try
            {
                packageGuard = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var actual = Convert.ToHexString(SHA256.HashData(packageGuard)).ToLowerInvariant();
                if (!string.Equals(actual, package.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    packageGuard.Dispose();
                    UpdateMarkerStore.Delete(options);
                    handshake.Dispose();
                    return Fail("UPD_HASH", UpdateTexts.InstallFailed(),
                        "package hash changed before msiexec launch", null, eventName);
                }
                packageGuard.Position = 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateMarkerStore.Delete(options);
                handshake.Dispose();
                return Fail("UPD_HASH", UpdateTexts.InstallFailed(),
                    "package cannot be opened for install: " + error.Message, null, eventName);
            }
            using (packageGuard)
            {
            long waitStart;
            try { waitStart = Process.GetCurrentProcess().StartTime.ToUniversalTime().ToFileTimeUtc(); }
            catch { waitStart = 0; }
            var arguments = BuildArguments(package.Path, logPath, package.Kind == "msp", eventName,
                Environment.ProcessId, waitStart, candidate.Windows.ServiceSha256);
            UpdateLog.Info("msiexec " + arguments);

            Process process;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"),
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = options.InstallDirectory
                };
                process = ProcessStartOverride != null
                    ? ProcessStartOverride(startInfo) ?? throw new InvalidOperationException("Process.Start returned null")
                    : Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start returned null");
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                UpdateMarkerStore.Delete(options);
                handshake.Dispose();
                return Fail("UPD_LAUNCH", UpdateTexts.InstallFailed(),
                    "cannot start msiexec: " + error.Message, null, eventName);
            }

            try
            {
                var deadline = DateTime.UtcNow + options.HandshakeTimeout;
                // A live msiexec without a CA handshake usually waits for the installer mutex
                // of another installation. Killing it at the generic timeout would report a
                // bogus GUI timeout and delete the retry source, so the busy state has its own,
                // earlier detection and its own marker outcome.
                var busyDeadline = DateTime.UtcNow + options.BusyTimeout;
                while (DateTime.UtcNow < deadline)
                {
                    if (handshake.WaitOne(100))
                    {
                        UpdateLog.Info($"CA handshake received; msiexec pid={process.Id}");
                        // R4: the GUI is about to exit. A detached recovery host outside
                        // INSTALLFOLDER must prove it can wait for this msiexec and write
                        // recovery.ready. Otherwise the install is cancelled before close.
                        var recovery = UpdateRecoveryHost.Start(options, marker, process.Id,
                            UpdatePreflight.CurrentSessionId);
                        if (!recovery.Ok)
                        {
                            TryKill(process);
                            UpdateMarkerStore.Delete(options);
                            handshake.Dispose();
                            return Fail(recovery.WireCode, recovery.UserText,
                                "recovery cannot be started: " + recovery.Detail, null, eventName);
                        }
                        handshake.Dispose();
                        return new InstallLaunchResult(InstallLaunchOutcome.Handshake, null, null, eventName, process.Id);
                    }
                    if (process.HasExited) break;
                    if (DateTime.UtcNow >= busyDeadline)
                    {
                        UpdateLog.Warn($"msiexec pid={process.Id} is alive without a CA handshake after " +
                                       $"{options.BusyTimeout.TotalSeconds:0} s; another installation holds the installer mutex");
                        TryKill(process);
                        // msiexec may have logged 1618 just before the busy deadline: keep the
                        // real code when it is available instead of losing it.
                        process.WaitForExit(5000);
                        var busyCode = SafeExitCode(process);
                        marker.InstallerExitCode = busyCode;
                        marker.Outcome = UpdateOutcomes.Busy;
                        marker.Detail = "installer did not reach the CA handshake while another installation was running";
                        UpdateMarkerStore.WriteResult(options, marker, UpdateOutcomes.Busy, marker.Detail);
                        if (!UpdateMarkerStore.TryWrite(options, marker, out var busyError))
                            UpdateLog.Warn("busy marker keep failed: " + busyError);
                        handshake.Dispose();
                        return new InstallLaunchResult(InstallLaunchOutcome.Busy, null,
                            new UpdateFailure("UPD_INSTALL_BUSY", UpdateTexts.Busy, marker.Detail), eventName, process.Id);
                    }
                }
                if (process.HasExited)
                {
                    process.WaitForExit(5000);
                    var code = SafeExitCode(process);
                    UpdateLog.Warn($"msiexec exited before the handshake with {code}");
                    // Keep the marker for every early exit. It is the durable record of the
                    // cancelled/failed attempt (installer_exit_code, outcome, from/to and the
                    // pinned package SHA-256) and it pins the verified package that
                    // «Повторить обновление» reuses without downloading again. The GUI is
                    // still open here, so deleting the marker would lose both the record and
                    // the retry source.
                    marker.InstallerExitCode = code;
                    marker.Outcome = UpdateOutcomes.ForEarlyExit(code);
                    marker.RebootRequired = code is 3010 or 1641;
                    if (marker.RebootRequired)
                    {
                        var uptime = Environment.TickCount64;
                        marker.BootTickMs = unchecked((uint)uptime);
                        marker.BootTimeUtc = DateTimeOffset.UtcNow.AddMilliseconds(-uptime);
                    }
                    marker.Detail = $"installer exited before the CA handshake: exit_code={code}";
                    UpdateMarkerStore.WriteResult(options, marker, marker.Outcome, $"exit_code={code}");
                    if (!UpdateMarkerStore.TryWrite(options, marker, out var keepError))
                        UpdateLog.Warn("early-exit marker keep failed: " + keepError);
                    handshake.Dispose();
                    var failure = ClassifyExitCode(code ?? -1, installed.ReleaseVersion);
                    return new InstallLaunchResult(InstallLaunchOutcome.ExitedEarly, code, failure, eventName, process.Id);
                }
                UpdateLog.Warn($"no CA handshake within {options.HandshakeTimeout.TotalSeconds:0} s; terminating msiexec");
                TryKill(process);
                    UpdateMarkerStore.WriteResult(options, marker, "handshake-timeout", null);
                    UpdateMarkerStore.Delete(options);
                    UpdateRecoveryHost.Cleanup(options, marker);
                    handshake.Dispose();
                    return new InstallLaunchResult(InstallLaunchOutcome.TimedOut, null,
                        new UpdateFailure("UPD_GUI_TIMEOUT", UpdateTexts.GuiTimeout,
                            "no CA handshake in time"), eventName, process.Id);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                TryKill(process);
                UpdateMarkerStore.Delete(options);
                handshake.Dispose();
                return Fail("UPD_LAUNCH", UpdateTexts.InstallFailed(),
                    "installer wait failed: " + error.Message, null, eventName);
            }
            finally
            {
                if (process.HasExited) process.Dispose();
            }
            }
        }

        /// <summary>Cancels an installation whose CA handshake already succeeded.</summary>
        public void AbortPendingInstall(int installerProcessId)
        {
            try
            {
                using var process = Process.GetProcessById(installerProcessId);
                if (!process.HasExited)
                {
                    UpdateLog.Warn($"aborting msiexec pid={installerProcessId} before InstallValidate");
                    process.Kill(entireProcessTree: false);
                    process.WaitForExit(5000);
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn("abort msiexec failed: " + error.Message);
            }
            // The recovery watcher reads the marker after msiexec exits; remove the
            // marker and its pinned recovery payload so a deliberate abort is a no-op.
            var activeMarker = UpdateMarkerStore.Read(options);
            UpdateRecoveryHost.Cleanup(options, activeMarker);
            UpdateMarkerStore.Delete(options);
        }

        public static UpdateFailure ClassifyExitCode(int code, string? fromVersion) => code switch
        {
            0 => new UpdateFailure("UPD_INSTALL_NO_HANDSHAKE", UpdateTexts.InstallFailed(),
                "installer completed without the CA handshake"),
            1602 => new UpdateFailure("UPD_INSTALL_CANCELLED", UpdateTexts.Cancelled(fromVersion),
                "installer was cancelled (1602)"),
            1603 => new UpdateFailure("UPD_INSTALL_FAILED", UpdateTexts.InstallFailed(),
                "installer failed (1603)"),
            1618 => new UpdateFailure("UPD_INSTALL_BUSY", UpdateTexts.Busy,
                "another installation is running (1618)"),
            1622 => new UpdateFailure("UPD_INSTALL_POLICY", UpdateTexts.InstallFailed(),
                "installer could not open the log (1622)"),
            1625 => new UpdateFailure("UPD_INSTALL_POLICY", UpdateTexts.InstallFailed(),
                "installation is blocked by policy (1625)"),
            1635 => new UpdateFailure("UPD_INSTALL_FAILED", UpdateTexts.InstallFailed(),
                "patch package could not be opened (1635)"),
            1638 => new UpdateFailure("UPD_MSP_NOT_APPLICABLE", UpdateTexts.InstallFailed(),
                "another version is already installed (1638)"),
            1642 => new UpdateFailure("UPD_MSP_NOT_APPLICABLE", UpdateTexts.InstallFailed(),
                "patch is not applicable (1642)"),
            3010 or 1641 => new UpdateFailure("UPD_INSTALL_REBOOT_REQUIRED", UpdateTexts.RebootRequired,
                $"installer completed with a reboot but without the handshake ({code})"),
            _ => new UpdateFailure("UPD_INSTALL_FAILED", UpdateTexts.InstallFailed(), $"installer exit code {code}")
        };

        private InstallLaunchResult Fail(string code, string text, string detail, int? exitCode, string eventName) =>
            new(InstallLaunchOutcome.LaunchFailed, exitCode,
                new UpdateFailure(code, text, detail), eventName, 0);

        private static int? SafeExitCode(Process process)
        {
            try { return process.ExitCode; }
            catch { return null; }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: false);
                process.WaitForExit(5000);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn("msiexec termination failed: " + error.Message);
            }
        }

        private static string Sanitize(string value)
        {
            foreach (var character in Path.GetInvalidFileNameChars()) value = value.Replace(character, '_');
            return value;
        }
    }
}
