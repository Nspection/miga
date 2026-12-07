using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// Short-lived recovery process started by <see cref="UpdateInstaller"/> immediately
    /// before the GUI closes. If msiexec fails after the handshake there is no GUI left to
    /// restore the service; this process waits for msiexec, restores the previous
    /// MigaClient state and starts MIGA.exe in the initiator session.
    /// </summary>
    public static class UpdateWatchdog
    {
        public const string Switch = "--update-watch";
        private static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan GuiGrace = TimeSpan.FromSeconds(15);

        public static bool IsWatchdogInvocation(string[] args) =>
            args.Length > 0 && string.Equals(args[0], Switch, StringComparison.Ordinal);

        public static int Run(string[] args)
        {
            if (!TryParse(args, out var markerPath, out var installerPid, out var sessionId))
                return 2;
            var installDirectory = (AppContext.BaseDirectory ?? "").TrimEnd(Path.DirectorySeparatorChar);
            var options = new UpdateOptions { InstallDirectory = installDirectory };
            UpdateLog.Configure(options.LogPath);
            UpdateLog.Info($"watchdog start pid={Environment.ProcessId} installer={installerPid} session={sessionId}");
            if (sessionId >= 0 && UpdatePreflight.CurrentSessionId != sessionId)
            {
                UpdateLog.Warn($"watchdog session {UpdatePreflight.CurrentSessionId} differs from initiator {sessionId}");
                return 0;
            }

            var exitCode = WaitForInstaller(installerPid);
            var marker = UpdateMarkerStore.ReadFile(markerPath);
            if (marker is null)
            {
                UpdateLog.Info("watchdog: marker is absent; installation was aborted deliberately");
                return 0;
            }
            UpdateLog.Info($"watchdog: msiexec exit={exitCode} from={marker.From} to={marker.To} " +
                           $"was_service_running={marker.WasServiceRunning}");

            marker.InstallerExitCode = exitCode;
            marker.RebootRequired = exitCode == 3010;
            marker.BootTimeUtc = DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);
            UpdateMarkerStore.TryWrite(options, marker, out _);
            if (marker.WasServiceRunning) TryStartService(options.ServiceName);
            if (exitCode is 0 or 3010)
            {
                // CA relaunches the GUI after InstallFinalize; give it time and start
                // the GUI ourselves only if the relaunch did not happen.
                if (WaitForGui(installDirectory, GuiGrace)) return 0;
                UpdateLog.Warn("watchdog: CA did not relaunch the GUI; starting it in the initiator session");
            }
            StartGui(installDirectory, options.ExecutableName);
            return 0;
        }

        private static int WaitForInstaller(int installerPid)
        {
            try
            {
                using var process = Process.GetProcessById(installerPid);
                if (!process.WaitForExit((int)WaitLimit.TotalMilliseconds))
                {
                    UpdateLog.Warn("watchdog: installer wait timed out");
                    return -1;
                }
                return process.ExitCode;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn("watchdog: installer process is unavailable: " + error.Message);
                return -1;
            }
        }

        private static bool WaitForGui(string installDirectory, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (FindSessionGui(installDirectory) != null) return true;
                Thread.Sleep(250);
            }
            return FindSessionGui(installDirectory) != null;
        }

        private static Process? FindSessionGui(string installDirectory)
        {
            var session = UpdatePreflight.CurrentSessionId;
            foreach (var process in Process.GetProcessesByName("MIGA"))
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.SessionId != session) continue;
                    var path = process.MainModule?.FileName;
                    if (path != null &&
                        string.Equals(Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd(Path.DirectorySeparatorChar),
                            installDirectory, StringComparison.OrdinalIgnoreCase))
                        return process;
                }
                catch (Exception error) when (error is InvalidOperationException
                    or System.ComponentModel.Win32Exception)
                {
                    // The process exited while inspected.
                }
                finally
                {
                    process.Dispose();
                }
            }
            return null;
        }

        private static void StartGui(string installDirectory, string executableName)
        {
            try
            {
                var executable = Path.Combine(installDirectory, executableName);
                if (!File.Exists(executable))
                {
                    UpdateLog.Warn("watchdog: GUI executable is missing: " + executable);
                    return;
                }
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = true,
                    WorkingDirectory = installDirectory
                });
                UpdateLog.Info($"watchdog: GUI started pid={process?.Id}");
            }
            catch (Exception error) when (error is InvalidOperationException
                or System.ComponentModel.Win32Exception or IOException)
            {
                UpdateLog.Warn("watchdog: GUI start failed: " + error.Message);
            }
        }

        private static void TryStartService(string name)
        {
            try
            {
                using var controller = new ServiceController(name);
                if (controller.Status == ServiceControllerStatus.Running) return;
                UpdateLog.Info($"watchdog: starting service {name}");
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            catch (Exception error) when (error is InvalidOperationException
                or System.ComponentModel.Win32Exception or System.TimeoutException)
            {
                UpdateLog.Warn($"watchdog: service {name} start failed: {error.Message}");
            }
        }

        private static bool TryParse(string[] args, out string markerPath, out int installerPid, out int sessionId)
        {
            markerPath = "";
            installerPid = 0;
            sessionId = -1;
            for (var index = 1; index < args.Length; index++)
            {
                switch (args[index])
                {
                    case "--marker" when index + 1 < args.Length:
                        markerPath = args[++index];
                        break;
                    case "--installer-pid" when index + 1 < args.Length:
                        if (!int.TryParse(args[++index], out installerPid)) return false;
                        break;
                    case "--session" when index + 1 < args.Length:
                        if (!int.TryParse(args[++index], out sessionId)) return false;
                        break;
                    default:
                        return false;
                }
            }
            return markerPath.Length > 0 && installerPid > 0;
        }
    }
}
