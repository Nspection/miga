using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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

    internal sealed record InstallApprovalContext(int OwnerPid, int SessionId, string OperatorSid,
        string EventName, int RecoveryPid);

    public sealed record InstallLaunchResult(
        InstallLaunchOutcome Outcome,
        int? ExitCode,
        UpdateFailure? Failure,
        string? EventName,
        int InstallerProcessId,
        TunnelServices? PreviousTunnel = null)
    {
        internal EventWaitHandle? ApprovalEvent { get; init; }
        internal InstallApprovalContext? ApprovalContext { get; init; }
        internal Process? InstallerProcess { get; init; }
        internal Process? RecoveryProcess { get; init; }

        internal bool TryApprove()
        {
            if (ApprovalEvent == null || !RecoveryHostIsRunning()) return false;
            UpdateInstaller.Approve(ApprovalEvent);
            return true;
        }

        internal bool RecoveryHostIsRunning()
        {
            try
            {
                return RecoveryProcess is { } process && process.Id == ApprovalContext?.RecoveryPid && !process.HasExited;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn($"approval could not confirm recovery process: {error.Message}");
                return false;
            }
        }

        internal void CloseApproval()
        {
            ApprovalEvent?.Dispose();
            InstallerProcess?.Dispose();
            RecoveryProcess?.Dispose();
        }
    }

    /// <summary>
    /// Checks the package and waits for the installer and recovery handshakes before
    /// stopping MigaClient and WinDivert. An early installer exit leaves the tunnel running.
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

        internal static Func<Process, bool>? TerminationOverride { get; set; }

        internal virtual RecoveryStartResult StartRecovery(UpdateMarker marker, int installerPid) =>
            UpdateRecoveryHost.Start(options, marker, installerPid,
                UpdatePreflight.CurrentSessionId, hardenDirectory: true, retainProcess: true);

        public virtual TunnelServices StopTunnel()
        {
            var previous = CaptureTunnelState();
            try
            {
                StopTunnel(previous);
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

        protected virtual TunnelServices ReadTunnelServices() => preflight.ReadTunnelServices();

        private TunnelServices CaptureTunnelState()
        {
            var previous = ReadTunnelServices();
            if (!previous.TunnelStateKnown || previous.DriverState is not ("Running" or "Stopped" or "NotFound"))
                throw new UpdateFailure("UPD_TUNNEL_STATE", UpdateTexts.WaitForTunnelBeforeInstall,
                    $"cannot capture tunnel state: service={previous.ClientState}, driver={previous.DriverState}");
            return previous;
        }

        protected virtual void StopTunnel(TunnelServices previous)
        {
            using var serviceProcess = OpenServiceProcess(previous.ClientProcessId);
            if (previous.ClientRunning) StopService(options.ServiceName, allowMissing: true);
            // The SCM may report Stopped before this process releases its image.
            if (serviceProcess != null && !serviceProcess.WaitForExit(15000))
                UpdateLog.Warn($"service process {serviceProcess.Id} still alive after stop; continuing");
            if (previous.DriverRunning) StopService(options.DriverServiceName, allowMissing: true);
        }

        private static Process? OpenServiceProcess(uint? id)
        {
            if (id is null or 0 || id > int.MaxValue) return null;
            Process? process = null;
            try
            {
                process = Process.GetProcessById((int)id.Value);
                _ = process.Handle;
                return process;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                process?.Dispose();
                return null;
            }
        }

        public virtual void RestoreTunnel(TunnelServices previous)
        {
            if (previous.ClientRunning)
            {
                if (!StartService(options.ServiceName) || previous.LegacyClient) return;
                var service = new LocalServiceManager();
                var deadline = Stopwatch.StartNew();
                bool connectAttempted = false;
                do
                {
                    try
                    {
                        var expected = RestoreTunnelExpected(previous, LocalServiceManager.ReadTunnelModeSetting());
                        if (service.IsReadyAfterUpdateAsync(Path.Combine(options.InstallDirectory, "config.json"),
                            expected).GetAwaiter().GetResult()) return;
                        // A service with a persisted running mode connects at SCM startup.
                        // A manual Connect could overwrite a concurrent Disconnect.
                        if (!connectAttempted && service.GetStatus() == ServiceControllerStatus.Stopped &&
                            CanSendRestoreConnect(previous, LocalServiceManager.ReadTunnelModeSetting()))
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

        internal static bool RestoreTunnelExpected(TunnelServices previous, string? currentMode) =>
            previous.TunnelActive && !(previous.TunnelStartupMode == true && currentMode == "stopped");

        internal static bool CanSendRestoreConnect(TunnelServices previous, string? currentMode) =>
            previous.TunnelActive && previous.TunnelStartupMode != true && currentMode != "stopped";

        /// <summary>
        /// The installer signals before InstallValidate and waits for this process to exit.
        /// Stop the tunnel only after the waiting installer and detached recovery are ready.
        /// </summary>
        public InstallLaunchResult Install(DownloadedPackage package, UpdateCandidate candidate, InstalledProduct installed) =>
            Install(package, candidate, installed, null);

        public InstallLaunchResult Install(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed, Func<bool>? canStopTunnel)
        {
            var previous = CaptureTunnelState();
            InstallLaunchResult result;
            try
            {
                result = Launch(package, candidate, installed, previous.ClientRunning, previous.TunnelActive,
                    previous.TunnelStartupMode == true);
            }
            catch (Exception error)
            {
                UpdateLog.Error("install launch threw before stopping the tunnel", error);
                return new InstallLaunchResult(InstallLaunchOutcome.LaunchFailed, null,
                    new UpdateFailure("UPD_LAUNCH", UpdateTexts.InstallFailed(), error.Message, error),
                    null, 0);
            }
            if (result.Outcome != InstallLaunchOutcome.Handshake) return result;

            var stopStarted = false;
            try
            {
                if (CaptureTunnelState() != previous)
                    throw new UpdateFailure("UPD_TUNNEL_STATE", UpdateTexts.TunnelChangedBeforeInstall, "tunnel state changed after installer launch");
                if (canStopTunnel?.Invoke() == false)
                    throw new UpdateFailure("UPD_INSTALL_CANCELLED", UpdateTexts.Cancelled(installed.ReleaseVersion),
                        "update request was cancelled before stopping the tunnel");
                stopStarted = true;
                StopTunnel(previous);
                return result with { PreviousTunnel = previous };
            }
            catch (Exception error)
            {
                try { AbortPendingInstall(result); }
                finally { result.CloseApproval(); }
                if (stopStarted) RestoreTunnel(previous);
                UpdateLog.Error("installation cancelled before releasing the MSI wait", error);
                var failure = error as UpdateFailure ??
                    new UpdateFailure("UPD_SERVICE", UpdateTexts.InstallFailed(), error.Message, error);
                return new InstallLaunchResult(InstallLaunchOutcome.LaunchFailed, null, failure,
                    result.EventName, result.InstallerProcessId);
            }
        }

        private void StopService(string name, bool allowMissing)
        {
            try
            {
                using var controller = new ServiceController(name);
                if (controller.Status == ServiceControllerStatus.StartPending)
                    throw new UpdateFailure("UPD_TUNNEL_STATE", UpdateTexts.TunnelChangedBeforeInstall, $"{name} started after the state check");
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

        private bool StartService(string name)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var controller = new ServiceController(name);
                    if (controller.Status == ServiceControllerStatus.Running) return true;
                    if (controller.Status == ServiceControllerStatus.StopPending)
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    if (controller.Status == ServiceControllerStatus.Stopped)
                    {
                        if (controller.StartType == ServiceStartMode.Disabled) return false;
                        UpdateLog.Info($"starting service {name}");
                        controller.Start();
                    }
                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    return true;
                }
                catch (Exception error) when (IsMissingServiceError(error))
                {
                    UpdateLog.Warn($"service {name} is missing and cannot be restored: {error.Message}");
                    return false;
                }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
                {
                    UpdateLog.Error($"service {name} cannot be started: access denied");
                    return false;
                }
                catch (Exception error) when (error is InvalidOperationException or
                    System.ComponentModel.Win32Exception or System.TimeoutException or System.ServiceProcess.TimeoutException)
                {
                    UpdateLog.Warn($"service {name} start failed: {error.Message}");
                }
                if (attempt == 0) Thread.Sleep(500);
            }
            UpdateLog.Error($"service {name} was not restored after two attempts");
            return false;
        }

        public static string BuildArguments(string packagePath, string? logPath, bool patch, string eventName,
            int waitPid, long waitStartFileTime, string serviceSha256, bool requireApproval = false)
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
            if (requireApproval) arguments += " MIGA_WAIT_APPROVAL=1";
            return arguments;
        }

        internal static string ApprovalEventName(string handshakeName) => handshakeName + "-approval";

        internal static void Approve(EventWaitHandle? approval)
        {
            if (approval == null || !approval.Set())
                throw new InvalidOperationException("Не удалось передать установщику разрешение на продолжение.");
        }

        internal static EventWaitHandleSecurity UpdateEventSecurity(SecurityIdentifier caller, EventWaitHandleRights installerRights)
        {
            var security = new EventWaitHandleSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new EventWaitHandleAccessRule(caller, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                installerRights, AccessControlType.Allow));
            return security;
        }

        private static EventWaitHandle CreateUpdateEvent(string eventName, SecurityIdentifier caller, EventWaitHandleRights installerRights)
        {
            var signal = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, eventName, out var created,
                UpdateEventSecurity(caller, installerRights));
            if (created) return signal;
            signal.Dispose();
            throw new IOException("The update event name is already in use.");
        }

        public virtual InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed, bool wasServiceRunning, bool wasTunnelActive) =>
            Launch(package, candidate, installed, wasServiceRunning, wasTunnelActive, tunnelModeWasRunning: false);

        protected virtual InstallLaunchResult Launch(DownloadedPackage package, UpdateCandidate candidate,
            InstalledProduct installed, bool wasServiceRunning, bool wasTunnelActive, bool tunnelModeWasRunning)
        {
            var previousInstaller = CheckPreviousInstaller(options);
            if (previousInstaller == InstallerGuardStatus.Unavailable)
                return Fail("UPD_INSTALL_GUARD", UpdateTexts.InstallerGuardUnavailable,
                    "could not read the installer launch guard", null, null);
            if (previousInstaller == InstallerGuardStatus.Active)
                return Fail("UPD_INSTALL_PREVIOUS_RUNNING", UpdateTexts.PreviousInstallerRunning,
                    "previous updater-owned installer has not exited", null, null);

            UpdateLog.Info($"install start kind={package.Kind} target={candidate.Windows.ProductVersion} " +
                           $"installed={installed.ReleaseVersion}");
            var eventName = $"Global\\MIGAUpdate-{Environment.ProcessId}-{Guid.NewGuid():N}";
            EventWaitHandle? handshake = null;
            EventWaitHandle? approval = null;
            string operatorSid;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var caller = identity.User ?? throw new UnauthorizedAccessException("No SID for the update process.");
                operatorSid = OperatorSid ?? caller.Value;
                handshake = CreateUpdateEvent(eventName, caller, EventWaitHandleRights.Modify);
                approval = CreateUpdateEvent(ApprovalEventName(eventName), caller, EventWaitHandleRights.Synchronize);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                handshake?.Dispose();
                approval?.Dispose();
                return Fail("UPD_LAUNCH", UpdateTexts.InstallFailed(),
                    "cannot create the update events: " + error.Message, null, eventName);
            }

            try
            {
            using var launchGuard = UpdateInstallerGuard.Acquire(options);
            if (launchGuard == null)
                return Fail("UPD_INSTALL_PREVIOUS_RUNNING", UpdateTexts.PreviousInstallerRunning,
                    "previous updater-owned installer has not exited", null, eventName);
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
                TunnelModeWasRunning = tunnelModeWasRunning,
                TunnelStateCaptured = true,
                Event = eventName,
                Pid = Environment.ProcessId,
                OperatorSid = operatorSid,
                SessionId = UpdatePreflight.CurrentSessionId,
                StartedAt = DateTimeOffset.UtcNow
            };
            // The marker must survive the subsequent GUI shutdown.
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
                Environment.ProcessId, waitStart, candidate.Windows.ServiceSha256, requireApproval: true);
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
                launchGuard.Reserve();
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

            var retainInstaller = false;
            try
            {
                var stopwatch = Stopwatch.StartNew();
                launchGuard.SetInstaller(process);
                var outcome = WaitForHandshake(options.HandshakeTimeout, handshake.WaitOne,
                    () => process.HasExited, () => stopwatch.Elapsed);
                if (outcome == InstallLaunchOutcome.Handshake)
                {
                    UpdateLog.Info($"CA handshake received; msiexec pid={process.Id}");
                    // R4: the GUI is about to exit. A detached recovery host outside
                    // INSTALLFOLDER must prove it can wait for this msiexec and write
                    // recovery.ready. Otherwise the install is cancelled before close.
                    var recovery = StartRecovery(marker, process.Id);
                    if (!recovery.Ok || recovery.RunningProcess is not { } recoveryProcess || recovery.RecoveryPid is not > 0)
                    {
                        recovery.RunningProcess?.Dispose();
                        if (!TryKill(process)) launchGuard.Keep();
                        UpdateMarkerStore.Delete(options);
                        handshake.Dispose();
                        return Fail(recovery.WireCode, recovery.UserText,
                            "recovery cannot be started: " + recovery.Detail, null, eventName);
                    }
                    handshake.Dispose();
                    if (process.HasExited)
                    {
                        recoveryProcess.Dispose();
                        // The watcher already owns the marker. An installer that has
                        // exited can no longer be waiting for us to stop the tunnel.
                        var code = SafeExitCode(process);
                        return new InstallLaunchResult(InstallLaunchOutcome.ExitedEarly, code,
                            ClassifyExitCode(code ?? -1, installed.ReleaseVersion), eventName, process.Id);
                    }
                    var result = new InstallLaunchResult(InstallLaunchOutcome.Handshake, null, null, eventName, process.Id)
                    {
                        ApprovalEvent = approval,
                        ApprovalContext = new InstallApprovalContext(marker.Pid, marker.SessionId, operatorSid,
                            eventName, recovery.RecoveryPid.Value),
                        InstallerProcess = process,
                        RecoveryProcess = recoveryProcess
                    };
                    approval = null;
                    // Cancellation can fail to stop msiexec after Launch returns.
                    // Preserve its PID and creation time independently of the receipt.
                    launchGuard.Keep();
                    retainInstaller = true;
                    return result;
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
                    return new InstallLaunchResult(code == 1618 ? InstallLaunchOutcome.Busy : InstallLaunchOutcome.ExitedEarly,
                        code, failure, eventName, process.Id);
                }
                UpdateLog.Warn($"no CA handshake within {options.HandshakeTimeout.TotalSeconds:0} s; terminating msiexec pid={process.Id}");
                if (!TryKill(process))
                {
                    launchGuard.Keep();
                    marker.PendingInstallerPid = process.Id;
                    try { marker.PendingInstallerStartedAt = process.StartTime.ToUniversalTime(); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        UpdateLog.Warn("could not read previous installer creation time: " + error.Message);
                    }
                }
                marker.Outcome = UpdateOutcomes.HandshakeTimeout;
                marker.Detail = "no CA handshake in time";
                UpdateMarkerStore.WriteResult(options, marker, marker.Outcome, marker.Detail);
                if (!UpdateMarkerStore.TryWrite(options, marker, out var timeoutError))
                    UpdateLog.Warn("timeout marker keep failed: " + timeoutError);
                return new InstallLaunchResult(InstallLaunchOutcome.TimedOut, null,
                    new UpdateFailure("UPD_INSTALL_HANDSHAKE_TIMEOUT", UpdateTexts.InstallerHandshakeTimeout,
                        marker.Detail), eventName, process.Id);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                if (!TryKill(process)) launchGuard.Keep();
                UpdateMarkerStore.Delete(options);
                handshake.Dispose();
                return Fail("UPD_LAUNCH", UpdateTexts.InstallFailed(),
                    "installer wait failed: " + error.Message, null, eventName);
            }
            finally
            {
                if (!retainInstaller) process.Dispose();
            }
            }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("installer launch guard unavailable: " + error.Message);
                return Fail("UPD_INSTALL_GUARD", UpdateTexts.InstallerGuardUnavailable, error.Message, null, eventName);
            }
            finally
            {
                handshake.Dispose();
                approval?.Dispose();
            }
        }

        internal static InstallLaunchOutcome WaitForHandshake(TimeSpan timeout, Func<TimeSpan, bool> waitForSignal,
            Func<bool> hasExited, Func<TimeSpan> elapsed)
        {
            while (true)
            {
                if (hasExited()) return InstallLaunchOutcome.ExitedEarly;
                var remaining = timeout - elapsed();
                var wait = remaining <= TimeSpan.Zero ? TimeSpan.Zero :
                    remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100);

                // A zero-length check at the deadline observes a signal that arrived
                // during the last wait. A dead installer cannot receive approval.
                var signaled = waitForSignal(wait);
                if (hasExited()) return InstallLaunchOutcome.ExitedEarly;
                if (signaled) return InstallLaunchOutcome.Handshake;
                if (wait == TimeSpan.Zero) return InstallLaunchOutcome.TimedOut;
            }
        }

        internal static InstallerGuardStatus CheckPreviousInstaller(UpdateOptions options)
        {
            var guard = UpdateInstallerGuard.Check(options);
            if (guard == InstallerGuardStatus.Idle && PreviousInstallerStillRunning(UpdateMarkerStore.Read(options)))
                return InstallerGuardStatus.Active;
            return guard;
        }

        internal static bool PreviousInstallerStillRunning(UpdateMarker? marker)
        {
            return marker?.PendingInstallerPid is > 0 &&
                InstallerStillRunning(marker.PendingInstallerPid.Value, marker.PendingInstallerStartedAt);
        }

        internal static bool InstallerStillRunning(int pid, DateTime? startedAt)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited && (startedAt == null || process.StartTime.ToUniversalTime() == startedAt);
            }
            catch (ArgumentException) { return false; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn("could not confirm previous installer exited: " + error.Message);
                return true;
            }
        }

        /// <summary>Cancels an installation whose CA handshake already succeeded.</summary>
        public virtual void AbortPendingInstall(InstallLaunchResult result)
        {
            // Stop the watcher before releasing its installer wait. It must not try
            // to restore the old snapshot when the operator changed the tunnel state.
            if (result.RecoveryProcess is { } recovery) UpdateRecoveryHost.StopOwnedProcess(recovery);
            var activeMarker = UpdateMarkerStore.Read(options);
            if (OwnsRecoveryMarker(activeMarker, result))
                UpdateRecoveryHost.Cleanup(options, activeMarker, stopProcess: false);

            // The original process handle remains owned by the launch result. A later
            // process with a recycled PID must not be terminated by cancellation.
            if (result.InstallerProcess is { } installer)
            {
                UpdateLog.Warn($"aborting msiexec pid={result.InstallerProcessId} before InstallValidate");
                TryKill(installer);
            }

            // Recovery could have updated its receipt while handling the MSI exit.
            // Never delete a receipt for an unrelated event.
            if (OwnsRecoveryMarker(UpdateMarkerStore.Read(options), result)) UpdateMarkerStore.Delete(options);
        }

        private static bool OwnsRecoveryMarker(UpdateMarker? marker, InstallLaunchResult result) =>
            marker != null && result.ApprovalContext is { } approval && marker.Event == approval.EventName &&
            marker.RecoveryPid == approval.RecoveryPid &&
            ElevatedUpdate.MatchesOperator(marker, approval.OwnerPid, approval.SessionId, approval.OperatorSid);

        internal void CancelWaitingInstall(InstallLaunchResult result)
        {
            try { AbortPendingInstall(result); }
            finally
            {
                result.CloseApproval();
                if (result.PreviousTunnel is { } previous) RestoreTunnel(previous);
            }
        }

        internal bool FinishGuiShutdown(InstallLaunchResult result, bool cleanExit, string targetVersion)
        {
            var approved = false;
            try
            {
                approved = cleanExit &&
                    UpdateRecovery.InstallApprovalBlockReason(options, result.ApprovalContext, targetVersion) == null &&
                    result.TryApprove();
                return approved;
            }
            finally
            {
                if (approved) result.CloseApproval();
                else CancelWaitingInstall(result);
            }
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

        private InstallLaunchResult Fail(string code, string text, string detail, int? exitCode, string? eventName) =>
            new(InstallLaunchOutcome.LaunchFailed, exitCode,
                new UpdateFailure(code, text, detail), eventName, 0);

        private static int? SafeExitCode(Process process)
        {
            try { return process.ExitCode; }
            catch { return null; }
        }

        private static bool TryKill(Process process)
        {
            if (TerminationOverride is { } terminate) return terminate(process);
            try
            {
                if (process.HasExited) return true;
                process.Kill(entireProcessTree: false);
                return process.WaitForExit(5000);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn("msiexec termination failed: " + error.Message);
                return false;
            }
        }

        private static string Sanitize(string value)
        {
            foreach (var character in Path.GetInvalidFileNameChars()) value = value.Replace(character, '_');
            return value;
        }
    }
}
