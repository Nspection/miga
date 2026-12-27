using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using MIGA_Agent.Services;

namespace MIGA_Agent.Updater
{
    public sealed record WtsSession(int Id, string? User, string? Domain, int State)
    {
        public bool Interactive => State is 0 or 1; // WTSActive, WTSConnected
    }

    public sealed record OtherMigaInstance(int SessionId, int ProcessId, string? Path, string? User);

    public sealed record TunnelServices(bool ClientRunning, bool DriverRunning, string ClientState, string DriverState,
        bool TunnelActive = false, bool TunnelStateKnown = true, bool LegacyClient = false,
        bool? TunnelStartupMode = null, ServiceStartMode? WindowsStartMode = null, uint? ClientProcessId = null,
        ulong TunnelSequence = 0);

    public sealed record FreeSpaceCheck(bool Ok, long Required, long Available, string? Detail);

    /// <summary>
    /// Cheap preflight checks that must fail before the service is stopped or a file
    /// is changed: another MIGA in a different Windows session, free disk space,
    /// pending reboot and the current tunnel state.
    /// </summary>
    public sealed class UpdatePreflight
    {
        private readonly UpdateOptions options;

        public UpdatePreflight(UpdateOptions options) => this.options = options;

        public static int CurrentSessionId
        {
            get
            {
                try { return Process.GetCurrentProcess().SessionId; }
                catch { return -1; }
            }
        }

        public static IReadOnlyList<WtsSession> EnumerateSessions()
        {
            var sessions = new List<WtsSession>();
            if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var pointer, out var count)) return sessions;
            try
            {
                var size = Marshal.SizeOf<WtsSessionInfo>();
                for (var index = 0; index < count; index++)
                {
                    var info = Marshal.PtrToStructure<WtsSessionInfo>(pointer + index * size);
                    sessions.Add(new WtsSession(info.SessionId, QueryString(info.SessionId, WtsInfoClass.WtsUserName),
                        QueryString(info.SessionId, WtsInfoClass.WtsDomainName), info.State));
                }
            }
            finally
            {
                WTSFreeMemory(pointer);
            }
            return sessions;
        }

        private static string? QueryString(int sessionId, WtsInfoClass infoClass)
        {
            if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytes) ||
                buffer == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        internal Func<IReadOnlyList<OtherMigaInstance>>? FindOtherSessionInstancesOverride { get; set; }
        internal Func<UpdateCandidate, FreeSpaceCheck>? CheckFreeSpaceOverride { get; set; }

        /// <summary>MIGA.exe from this install directory running in any other session (or twice here).</summary>
        public IReadOnlyList<OtherMigaInstance> FindOtherSessionInstances()
        {
            if (FindOtherSessionInstancesOverride != null) return FindOtherSessionInstancesOverride();
            var result = new List<OtherMigaInstance>();
            var current = CurrentSessionId;
            var currentPid = Environment.ProcessId;
            var installDirectory = Path.GetFullPath(options.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var users = new Dictionary<int, string?>();
            foreach (var session in EnumerateSessions()) users[session.Id] = session.User;
            Process[] processes;
            try { processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(options.ExecutableName)); }
            catch { return result; }
            foreach (var process in processes)
            {
                try
                {
                    if (process.Id == currentPid) continue;
                    string? path = null;
                    try { path = process.MainModule?.FileName; } catch { }
                    var sameDirectory = false;
                    if (!string.IsNullOrEmpty(path))
                    {
                        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!.TrimEnd(Path.DirectorySeparatorChar);
                        sameDirectory = string.Equals(directory, installDirectory, StringComparison.OrdinalIgnoreCase);
                    }
                    if (string.IsNullOrEmpty(path) && process.SessionId == current) continue;
                    if (!sameDirectory && !string.IsNullOrEmpty(path)) continue;
                    users.TryGetValue(process.SessionId, out var user);
                    result.Add(new OtherMigaInstance(process.SessionId, process.Id, path, user));
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The process exited while it was inspected.
                }
                finally
                {
                    process.Dispose();
                }
            }
            return result;
        }

        public FreeSpaceCheck CheckFreeSpace(UpdateCandidate candidate)
        {
            if (CheckFreeSpaceOverride != null) return CheckFreeSpaceOverride(candidate);
            var required = candidate.Artifact.Size + candidate.Artifact.Size / 4;
            var paths = new List<string> { options.UpdatesRoot };
            var installerDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");
            paths.Add(installerDirectory);
            long available = long.MaxValue;
            var details = new List<string>();
            var drives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                try
                {
                    var rootPath = Path.GetPathRoot(Path.GetFullPath(path));
                    if (string.IsNullOrEmpty(rootPath) || !drives.Add(rootPath)) continue;
                    var drive = new DriveInfo(rootPath);
                    if (!drive.IsReady) continue;
                    available = Math.Min(available, drive.AvailableFreeSpace);
                    details.Add($"{rootPath} {UpdateTexts.FormatGigabytes(drive.AvailableFreeSpace)}");
                }
                catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    UpdateLog.Warn("free space probe failed for " + path + ": " + error.Message);
                }
            }
            if (available == long.MaxValue) return new FreeSpaceCheck(true, required, 0, null);
            return new FreeSpaceCheck(available >= required, required, available,
                $"required {required} available {available} ({string.Join(", ", details)})");
        }

        public TunnelServices ReadTunnelServices()
        {
            var client = ReadServiceState(options.ServiceName);
            var driver = ReadServiceState(options.DriverServiceName);
            var service = new LocalServiceManager();
            try
            {
                var windowsStartMode = LocalServiceManager.ReadWindowsServiceStartMode();
                var tunnelStartupMode = LocalServiceManager.ReadTunnelStartupMode();
                if (!client.Running)
                    return new TunnelServices(false, driver.Running, client.State, driver.State,
                        TunnelStateKnown: client.State is "Stopped" or "NotFound",
                        TunnelStartupMode: tunnelStartupMode, WindowsStartMode: windowsStartMode);

                var processId = service.GetWindowsServiceProcessId();
                // Releases preceding the control receipt had one tunnel per service process.
                if (!LocalServiceManager.HasTunnelControls())
                    return new TunnelServices(true, driver.Running, client.State, driver.State, true, LegacyClient: true,
                        TunnelStartupMode: tunnelStartupMode, WindowsStartMode: windowsStartMode, ClientProcessId: processId);

                // Recovery can replace the adapter while both snapshots still say Running.
                var tunnel = service.GetTunnelState(out var sequence);
                return new TunnelServices(true, driver.Running, client.State, driver.State,
                    tunnel.State == ServiceControllerStatus.Running,
                    !tunnel.CleanupPending && tunnel.State is ServiceControllerStatus.Running or ServiceControllerStatus.Stopped,
                    TunnelStartupMode: tunnelStartupMode, WindowsStartMode: windowsStartMode, ClientProcessId: processId,
                    TunnelSequence: sequence);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                or UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                UpdateLog.Warn("pre-install tunnel state unavailable: " + error.Message);
                return new TunnelServices(client.Running, driver.Running, client.State, driver.State, TunnelStateKnown: false);
            }
        }

        private static (bool Running, string State) ReadServiceState(string name)
        {
            try
            {
                using var controller = new ServiceController(name);
                var status = controller.Status;
                return (status == ServiceControllerStatus.Running, status.ToString());
            }
            catch (Exception error) when (UpdateInstaller.IsMissingServiceError(error))
            {
                return (false, "NotFound");
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn($"pre-install service status unavailable for {name}: {error.Message}");
                return (false, "Unknown");
            }
        }

        private const int WtsActive = 0;

        private enum WtsInfoClass
        {
            WtsUserName = 5,
            WtsDomainName = 7
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WtsSessionInfo
        {
            public int SessionId;
            public IntPtr WinStationName;
            public int State;
        }

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, WtsInfoClass infoClass,
            out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);
    }
}
