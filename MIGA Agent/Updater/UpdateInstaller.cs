using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Threading;

namespace MIGA_Agent.Updater
{
    public enum InstallLaunchOutcome
    {
        Handshake,
        ExitedEarly,
        TimedOut,
        LaunchFailed
    }

    public sealed record InstallLaunchResult(
        InstallLaunchOutcome Outcome,
        int? ExitCode,
        UpdateFailure? Failure,
        string? EventName,
        int InstallerProcessId);

    /// <summary>
    /// Stops MigaClient/WinDivert, writes the marker, starts msiexec as one quoted
    /// argument line and waits for the CA handshake. The GUI closes only after the
    /// handshake, so an early 1618/1602/1603 keeps the user in the app.
    /// </summary>
    public sealed class UpdateInstaller
    {
        private readonly UpdateOptions options;
        private readonly UpdatePreflight preflight;

        public UpdateInstaller(UpdateOptions options, UpdatePreflight preflight)
        {
            this.options = options;
            this.preflight = preflight;
        }

        public TunnelServices StopTunnel()
        {
            var previous = preflight.ReadTunnelServices();
            try
            {
                StopService(options.ServiceName, allowMissing: true);
                StopService(options.DriverServiceName, allowMissing: true);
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

        public void RestoreTunnel(TunnelServices previous)
        {
            if (previous.ClientRunning) StartService(options.ServiceName);
            else if (previous.DriverRunning) StartService(options.DriverServiceName);
        }

        private void StopService(string name, bool allowMissing)
        {
            try
            {
                using var controller = new ServiceController(name);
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
                if (allowMissing) { UpdateLog.Warn($"service {name} is not installed: {error.Message}"); return; }
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), $"stop {name}: {error.Message}", error);
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                if (allowMissing) { UpdateLog.Warn($"service {name} open failed: {error.Message}"); return; }
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), $"stop {name}: {error.Message}", error);
            }
            catch (System.TimeoutException error)
            {
                throw new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), $"stop {name} timed out", error);
            }
        }

        private void StartService(string name)
        {
            try
            {
                using var controller = new ServiceController(name);
                if (controller.Status == ServiceControllerStatus.Running) return;
                UpdateLog.Info($"starting service {name}");
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, options.ServiceStopTimeout);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or System.TimeoutException)
            {
                UpdateLog.Warn($"service {name} start failed: {error.Message}");
            }
        }

        public static string BuildArguments(string packagePath, string? logPath, bool patch, string eventName,
            int waitPid, long waitStartFileTime, string relaunchPath)
        {
            var switchName = patch ? "/p" : "/i";
            var arguments =
                $"{switchName} \"{packagePath}\" /qb /norestart";
            if (!string.IsNullOrEmpty(logPath)) arguments += $" /l*v \"{logPath}\"";
            arguments +=
                $" MIGA_WAIT_EVENT=\"{eventName}\"" +
                $" MIGA_WAIT_PID={waitPid}" +
                $" MIGA_WAIT_START={waitStartFileTime}" +
                " MIGA_RELAUNCH=1" +
                $" MIGA_RELAUNCH_PATH=\"{relaunchPath}\"";
            return arguments;
        }

        public InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate,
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
            var relaunchPath = Path.Combine(options.InstallDirectory, options.ExecutableName);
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
                WasServiceRunning = wasServiceRunning,
                WasTunnelActive = wasTunnelActive,
                Event = eventName,
                Pid = Environment.ProcessId,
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
                Environment.ProcessId, waitStart, relaunchPath);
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
                process = Process.Start(startInfo) ??
                    throw new InvalidOperationException("Process.Start returned null");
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
                while (DateTime.UtcNow < deadline)
                {
                    if (handshake.WaitOne(100))
                    {
                        UpdateLog.Info($"CA handshake received; msiexec pid={process.Id}");
                        // The GUI is about to exit. A short-lived watcher restores the
                        // previous service state and the GUI in this session if msiexec
                        // fails after CloseForUpdate.
                        if (!TryStartWatchdog(process.Id, out var watchdogError))
                        {
                            TryKill(process);
                            UpdateMarkerStore.Delete(options);
                            handshake.Dispose();
                            return Fail("UPD_WATCHDOG", UpdateTexts.InstallFailed(),
                                "recovery watcher cannot be started: " + watchdogError, null, eventName);
                        }
                        handshake.Dispose();
                        return new InstallLaunchResult(InstallLaunchOutcome.Handshake, null, null, eventName, process.Id);
                    }
                    if (process.HasExited) break;
                }
                if (process.HasExited)
                {
                    process.WaitForExit(5000);
                    var code = SafeExitCode(process);
                    UpdateLog.Warn($"msiexec exited before the handshake with {code}");
                    UpdateMarkerStore.WriteResult(options, marker, "install-exited-early", $"exit_code={code}");
                    // Keep the marker for 0/3010/1603: the service or reboot state may still
                    // need recovery; the GUI is still open and will restore it otherwise.
                    if (code is not 0 and not 3010 and not 1603) UpdateMarkerStore.Delete(options);
                    handshake.Dispose();
                    var failure = ClassifyExitCode(code ?? -1, installed.ReleaseVersion);
                    return new InstallLaunchResult(InstallLaunchOutcome.ExitedEarly, code, failure, eventName, process.Id);
                }
                UpdateLog.Warn($"no CA handshake within {options.HandshakeTimeout.TotalSeconds:0} s; terminating msiexec");
                TryKill(process);
                UpdateMarkerStore.WriteResult(options, marker, "handshake-timeout", null);
                UpdateMarkerStore.Delete(options);
                handshake.Dispose();
                return new InstallLaunchResult(InstallLaunchOutcome.TimedOut, null,
                    new UpdateFailure("UPD_INSTALL_BUSY", UpdateTexts.Busy, "no CA handshake in time"), eventName, process.Id);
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

        /// <summary>
        /// Starts a detached copy of MIGA.exe that waits for msiexec and restores the
        /// service/GUI if the installation fails after the GUI exited. It inherits the
        /// initiator session, so a relaunched GUI appears on the same desktop.
        /// </summary>
        private bool TryStartWatchdog(int installerPid, out string? detail)
        {
            detail = null;
            try
            {
                var executable = Path.Combine(options.InstallDirectory, options.ExecutableName);
                var markerPath = UpdateMarkerStore.PathFor(options);
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = $"--update-watch --marker \"{markerPath}\" --installer-pid {installerPid} " +
                                $"--session {UpdatePreflight.CurrentSessionId}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = options.InstallDirectory
                };
                var watcher = Process.Start(startInfo);
                if (watcher is null) throw new InvalidOperationException("Process.Start returned null");
                UpdateLog.Info($"recovery watcher pid={watcher.Id} session={UpdatePreflight.CurrentSessionId}");
                watcher.Dispose();
                return true;
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                or IOException or UnauthorizedAccessException)
            {
                detail = error.Message;
                return false;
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
            // The watcher reads the marker after msiexec exits; removing it first makes
            // a deliberate abort a no-op for the watcher.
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
            3010 => new UpdateFailure("UPD_INSTALL_REBOOT_REQUIRED", UpdateTexts.RebootRequired,
                "installer completed with a pending reboot but without the handshake (3010)"),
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
