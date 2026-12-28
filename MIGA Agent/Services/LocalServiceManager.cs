using System;
using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace MIGA_Agent.Services
{
    public class LocalServiceManager : ILocalServiceManager
    {
        private const string ServiceName = "MigaClient";

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public uint Type;
            public ServiceControllerStatus State;
            public uint AcceptedControls;
            public uint Win32ExitCode;
            public uint ServiceExitCode;
            public uint Checkpoint;
            public uint WaitHint;
            public uint ProcessId;
            public uint Flags;
        }

        [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
        [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
        [DllImport("advapi32", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, int size, out int needed);
        [DllImport("advapi32")]
        private static extern bool CloseServiceHandle(IntPtr service);

        private static ServiceStatus? QueryStatus()
        {
            const uint connect = 1, queryStatus = 4;
            const int serviceMissing = 1060;
            var manager = OpenSCManager(null, null, connect);
            if (manager == IntPtr.Zero) throw new Win32Exception();
            try
            {
                var service = OpenService(manager, ServiceName, queryStatus);
                if (service == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == serviceMissing) return null;
                    throw new Win32Exception(error);
                }
                try
                {
                    if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _))
                        throw new Win32Exception();
                    return status;
                }
                finally { CloseServiceHandle(service); }
            }
            finally { CloseServiceHandle(manager); }
        }

        internal readonly record struct TunnelStatus(ulong Sequence, ServiceControllerStatus State, uint Error)
        {
            // A stopped data path can still have outstanding cleanup in the service.
            internal bool CleanupPending => State == ServiceControllerStatus.Stopped && Error == 1237; // ERROR_RETRY
            internal bool Confirms(ServiceControllerStatus expected) =>
                State == expected && (expected != ServiceControllerStatus.Stopped || Error == 0);
        }

        internal static TunnelStatus ParseTunnelStatus(string? value, uint processId)
        {
            var fields = value?.Split(':');
            if (processId == 0 || fields is not { Length: 4 } ||
                !uint.TryParse(fields[0], out var pid) || pid != processId ||
                !ulong.TryParse(fields[1], out var sequence) || sequence == 0 ||
                !int.TryParse(fields[2], out var state) || state is < 1 or > 4 ||
                !uint.TryParse(fields[3], out var error))
                throw new InvalidOperationException("Нет подтверждения состояния туннеля от текущей службы MIGA. Проверьте версию службы.");
            return new(sequence, (ServiceControllerStatus)state, error);
        }

        private static TunnelStatus ReadTunnel(ServiceStatus service)
        {
            if (service.State != ServiceControllerStatus.Running)
                throw new InvalidOperationException("Локальная служба MIGA недоступна. Проверьте её запуск в Windows.");
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(@"SOFTWARE\MIGA\Tunnel");
            return ParseTunnelStatus(key?.GetValue("Status") as string, service.ProcessId);
        }

        internal ServiceControllerStatus? GetWindowsServiceStatus() => QueryStatus()?.State;
        internal uint? GetWindowsServiceProcessId() => QueryStatus()?.ProcessId;

        internal static ServiceStartMode? ReadWindowsServiceStartMode()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
            return key?.GetValue("Start") is int value ? (ServiceStartMode)value : null;
        }

        internal static bool HasTunnelControls()
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(@"SOFTWARE\MIGA\Tunnel");
            return key?.GetValue("Status") != null || key?.GetValue("Mode") != null;
        }

        internal static string? ReadTunnelModeSetting()
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(@"SOFTWARE\MIGA\Tunnel");
            return key?.GetValue("Mode") as string;
        }

        internal static bool? ReadTunnelStartupMode() => ReadTunnelModeSetting() switch
        {
            "running" => true,
            "stopped" or "" => false,
            _ => null
        };

        internal async Task<bool> IsReadyAfterUpdateAsync(string configPath, bool? tunnelActive)
        {
            if (QueryStatus() is not { State: ServiceControllerStatus.Running, ProcessId: > 0 } service)
                return false;
            var tunnel = ReadTunnel(service);
            var expected = (tunnelActive ?? (tunnel.State == ServiceControllerStatus.Running))
                ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
            if (!tunnel.Confirms(expected) ||
                tunnel.Error != 0) return false;
            if (expected == ServiceControllerStatus.Running)
            {
                var revision = Updater.InstalledRelease.HashFile(configPath);
                if (revision == null) return false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var receipt = await ReadReceiptAsync(configPath, timeout.Token).ConfigureAwait(false);
                if (!MatchesReceipt(receipt, revision, service.ProcessId)) return false;
            }
            return QueryStatus() is { State: ServiceControllerStatus.Running } current &&
                current.ProcessId == service.ProcessId && ReadTunnel(current) == tunnel;
        }

        public ServiceControllerStatus? GetStatus() => GetTunnelState().State;

        public (ServiceControllerStatus? State, bool CleanupPending) GetTunnelState()
            => GetTunnelState(out _);

        internal (ServiceControllerStatus? State, bool CleanupPending) GetTunnelState(out ulong sequence)
        {
            sequence = 0;
            if (QueryStatus() is not { } service) return (null, false);
            if (service.State is ServiceControllerStatus.StartPending or ServiceControllerStatus.StopPending)
                return (service.State, false);
            var tunnel = ReadTunnel(service);
            sequence = tunnel.Sequence;
            return (tunnel.State, tunnel.CleanupPending);
        }

        private static ServiceStatus RequireStatus() => QueryStatus() ??
            throw new InvalidOperationException("Локальная служба не установлена.");

        private static void ChangeTunnel(int command, ServiceControllerStatus expected, bool cleanupOnly = false)
        {
            var service = RequireStatus();
            var before = ReadTunnel(service);
            if (before.Confirms(expected)) return;
            if (cleanupOnly && !before.CleanupPending)
                throw new InvalidOperationException("Состояние туннеля изменилось во время выполнения команды.");
            var pending = expected == ServiceControllerStatus.Running
                ? ServiceControllerStatus.StartPending : ServiceControllerStatus.StopPending;
            if (before.State != pending)
            {
                using var controller = new ServiceController(ServiceName);
                try { controller.ExecuteCommand(command == 129 ? 131 : command); }
                catch (InvalidOperationException ex) when (command == 129 &&
                    ex.InnerException is Win32Exception { NativeErrorCode: 1052 or 120 })
                {
                    // A legacy service explicitly rejected the new control. Never retry on a timeout.
                    controller.ExecuteCommand(129);
                }
            }

            var elapsed = Stopwatch.StartNew();
            do
            {
                var current = RequireStatus();
                if (service.ProcessId != current.ProcessId)
                    throw new InvalidOperationException("Локальная служба перезапустилась во время переключения туннеля.");
                var tunnel = ReadTunnel(current);
                if (tunnel.Sequence > before.Sequence && tunnel.State != pending)
                {
                    if (tunnel.CleanupPending)
                        throw new InvalidOperationException("Не удалось завершить отключение. Нажмите «Отключиться» ещё раз.");
                    if (tunnel.Error != 0) throw new Win32Exception((int)tunnel.Error);
                    if (tunnel.State == expected) return;
                    throw new InvalidOperationException("Состояние туннеля изменилось во время выполнения команды.");
                }
                Thread.Sleep(125);
            } while (elapsed.Elapsed < TimeSpan.FromSeconds(30));
            throw new System.TimeoutException("Локальная служба не подтвердила переключение туннеля за 30 секунд.");
        }

        public void Start() => ChangeTunnel(129, ServiceControllerStatus.Running);
        public void Stop() => ChangeTunnel(130, ServiceControllerStatus.Stopped);
        public void RetryCleanup() => ChangeTunnel(130, ServiceControllerStatus.Stopped, cleanupOnly: true);

        public void ReloadConfig()
        {
            if (GetStatus() != ServiceControllerStatus.Running)
                throw new InvalidOperationException("Туннель не запущен.");
            using var controller = new ServiceController(ServiceName);
            controller.ExecuteCommand(128);
        }

        private static async Task<string?> ReadReceiptAsync(string configPath, CancellationToken token)
        {
            string receipt = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "config.applied.sha256");
            try
            {
                using var stream = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return await reader.ReadToEndAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }

        public async Task<bool> HasAppliedConfigurationAsync(string configPath, string revision)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var value = await ReadReceiptAsync(configPath, timeout.Token).ConfigureAwait(false);
                return QueryStatus() is { State: ServiceControllerStatus.Running } active &&
                    ReadTunnel(active).State == ServiceControllerStatus.Running && MatchesReceipt(value, revision, active.ProcessId);
            }
            catch (OperationCanceledException) { return false; }
        }

        public async Task<string?> ReadAppliedConfigurationRevisionAsync(string configPath)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var value = await ReadReceiptAsync(configPath, timeout.Token).ConfigureAwait(false);
                var revision = value?.Split('\n', 2)[0];
                return revision is { Length: 64 } && revision.All(Uri.IsHexDigit) &&
                    QueryStatus() is { State: ServiceControllerStatus.Running } active &&
                    ReadTunnel(active).State == ServiceControllerStatus.Running && MatchesReceipt(value, revision, active.ProcessId)
                    ? revision : null;
            }
            catch (OperationCanceledException) { return null; }
        }

        public async Task<string?> ReadAppliedRoutingModeAsync(string configPath)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var value = await ReadReceiptAsync(configPath, timeout.Token).ConfigureAwait(false);
                var parts = value?.Split('\n');
                if (parts is not { Length: >= 3 } || QueryStatus() is not { State: ServiceControllerStatus.Running } active ||
                    ReadTunnel(active).State != ServiceControllerStatus.Running || !MatchesReceipt(value, parts[0], active.ProcessId)) return null;
                return parts[2] switch { "routing_mode=full" => "full", "routing_mode=split" => "split", _ => null };
            }
            catch (OperationCanceledException) { return null; }
        }

        public async Task ReloadAndWaitForAppliedConfigurationAsync(string configPath, string revision, CancellationToken token)
        {
            var previous = await ReadReceiptAsync(configPath, token).ConfigureAwait(false);
            await Task.Run(ReloadConfig, token).ConfigureAwait(false);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var value = await ReadReceiptAsync(configPath, token).ConfigureAwait(false);
                var active = RequireStatus();
                if (ReadTunnel(active).State != ServiceControllerStatus.Running)
                    throw new InvalidOperationException("Туннель остановился до подтверждения настроек.");
                if (value != previous && MatchesReceipt(value, revision, active.ProcessId)) return;
                await Task.Delay(150, token).ConfigureAwait(false);
            }
        }

        internal static bool MatchesReceipt(string? value, string revision, uint processId)
        {
            if (processId == 0 || value == null) return false;
            var parts = value.Split('\n');
            if (parts.Length < 2 || (!parts[0].Equals(revision, StringComparison.OrdinalIgnoreCase) &&
                !parts.Skip(2).Contains(revision, StringComparer.OrdinalIgnoreCase))) return false;
            var stamp = parts[1].Split(':');
            return stamp.Length == 2 && uint.TryParse(stamp[0], out var receiptPid) && receiptPid == processId &&
                ulong.TryParse(stamp[1], out var sequence) && sequence != 0;
        }
    }
}
