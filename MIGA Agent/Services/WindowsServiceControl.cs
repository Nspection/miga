using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using MIGA_Agent.Updater;

namespace MIGA_Agent.Services;

// This helper accepts no path, service name, command line or user-supplied configuration.
internal static class WindowsServiceControl
{
    internal const string Switch = "--miga-windows-service";
    private const string Name = "MigaClient";
    private const string Enable = "enable", Disable = "disable", Restart = "restart-after-update";
    private const uint Unchanged = uint.MaxValue;

    internal readonly record struct Snapshot(ServiceControllerStatus? Status, ServiceStartMode? Mode)
    {
        internal bool Running => Status == ServiceControllerStatus.Running;
        internal bool Matches(bool enabled) => enabled
            ? Running && Mode == ServiceStartMode.Automatic
            : Status == ServiceControllerStatus.Stopped && Mode == ServiceStartMode.Disabled;
        internal bool CanChange => Status is ServiceControllerStatus.Running or ServiceControllerStatus.Stopped &&
            Mode is ServiceStartMode.Automatic or ServiceStartMode.Manual or ServiceStartMode.Disabled;
        internal string Description => Mode switch
        {
            ServiceStartMode.Automatic => "Автозапуск включён",
            ServiceStartMode.Manual => "Запуск вручную",
            ServiceStartMode.Disabled => "Автозапуск отключён",
            _ => "Режим запуска неизвестен"
        };
    }

    internal static Snapshot Read(LocalServiceManager manager)
    {
        var status = manager.GetWindowsServiceStatus();
        if (status == null) return default;
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name);
        return new(status, key?.GetValue("Start") is int value ? (ServiceStartMode)value : null);
    }

    internal static Task RequestAsync(bool enable) => RequestAsync(enable ? Enable : Disable);

    internal static Task RequestRestartAsync() => RequestAsync(Restart);

    private static async Task RequestAsync(string action)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Не найден файл MIGA.");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { Switch, action }
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Не удалось открыть запрос администратора.");
        await child.WaitForExitAsync();
        if (child.ExitCode != 0)
            throw new InvalidOperationException((action, child.ExitCode) switch
            {
                (Restart, 3) => "Состояние обновления или службы изменилось. Откройте окно обновления ещё раз и проверьте журнал.",
                (Restart, _) => UpdateTexts.TunnelNotRestored,
                (_, 2) => "Не удалось восстановить параметры службы. Проверьте состояние MigaClient в Windows.",
                _ => "Windows не подтвердила изменение службы MigaClient. Проверьте её состояние."
            });
    }

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", SetLastError = true)]
    private static extern bool ChangeServiceConfig(SafeHandle service, uint type, uint start, uint error,
        IntPtr path, IntPtr group, IntPtr tag, IntPtr dependencies, IntPtr account, IntPtr password, IntPtr displayName);

    private static void Configure(ServiceController service, ServiceStartMode mode)
    {
        using var handle = service.ServiceHandle;
        if (!ChangeServiceConfig(handle, Unchanged, (uint)mode, Unchanged,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
            throw new Win32Exception();
    }

    internal static int Run(string action)
    {
        if (action is not (Enable or Disable or Restart)) return 1;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            using var service = new ServiceController(Name);
            if (action == Restart) return RestartAfterUpdate(ReadState, SetRunning);
            return Transition(action == Enable, ReadState, mode => Configure(service, mode), SetRunning);

            Snapshot ReadState()
            {
                service.Refresh();
                return new Snapshot(service.Status, service.StartType);
            }

            void SetRunning(bool enable)
            {
                if (enable) service.Start();
                else service.Stop(stopDependentServices: false);
                service.WaitForStatus(enable ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped,
                    TimeSpan.FromSeconds(30));
            }
        }
        catch (Exception error)
        {
            if (action == Restart) UpdateLog.Error("service restart failed", error);
            return 1;
        }
    }

    private static int RestartAfterUpdate(Func<Snapshot> read, Action<bool> setRunning)
    {
        var options = new UpdateOptions();
        UpdateLog.Configure(options.LogPath);
        var marker = UpdateMarkerStore.Read(options);
        if (marker == null || !UpdateRecovery.CanRestartService(options, marker, InstalledRelease.Read(options).ReleaseVersion))
            return 3;
        var before = read();
        if (!before.CanChange || before.Mode == ServiceStartMode.Disabled) return 3;

        var manager = new LocalServiceManager();
        var config = Path.Combine(options.InstallDirectory, "config.json");
        bool autoConnect = LocalServiceManager.TunnelStartsWithService();
        bool currentlyOff = false;
        try { currentlyOff = manager.IsReadyAfterUpdateAsync(config, false).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { /* Missing status from a failed service initialization. */ }
        var expectedTunnel = RestartTunnelState(marker, autoConnect, currentlyOff);
        if (expectedTunnel is not { } active) return 3;

        if (before.Running) setRunning(false);
        setRunning(true);
        var timer = Stopwatch.StartNew();
        bool connectSent = false;
        do
        {
            try
            {
                if (manager.IsReadyAfterUpdateAsync(config, active).GetAwaiter().GetResult())
                {
                    marker.ServiceRestarted = true;
                    marker.ServiceStartError = null;
                    if (marker.InstallerExitCode == 0 && !marker.RebootRequired) marker.Outcome = UpdateOutcomes.Success;
                    return UpdateMarkerStore.TryWrite(options, marker, out _) ? 0 : 1;
                }
                if (active && !autoConnect && !connectSent && manager.GetStatus() == ServiceControllerStatus.Stopped)
                {
                    connectSent = true;
                    manager.Start();
                }
            }
            catch (InvalidOperationException) when (!connectSent) { /* Wait for the new PID's status. */ }
            Thread.Sleep(250);
        } while (timer.Elapsed < TimeSpan.FromSeconds(15));

        UpdateLog.Warn("manual service restart: tunnel readiness not confirmed");
        return 1;
    }

    internal static bool? RestartTunnelState(UpdateMarker marker, bool autoConnect, bool confirmedOff)
    {
        var active = (marker.TunnelStateCaptured ? marker.WasTunnelActive : autoConnect) && !confirmedOff;
        return !active && autoConnect ? null : active;
    }

    internal static int Transition(bool enable, Func<Snapshot> read, Action<ServiceStartMode> configure, Action<bool> setRunning)
    {
        var before = read();
        if (!before.CanChange) return 1;
        if (before.Matches(enable)) return 0;
        var mode = enable ? ServiceStartMode.Automatic : ServiceStartMode.Disabled;
        bool configured = before.Mode != mode;
        if (configured) configure(mode);
        try
        {
            if (before.Running != enable) setRunning(enable);
            if (read().Matches(enable)) return 0;
        }
        catch (Exception) { /* Restore the startup policy on failure or timeout. */ }
        if (configured)
        {
            try
            {
                configure(before.Mode!.Value);
                if (read().Mode != before.Mode) return 2;
            }
            catch (Exception) { return 2; }
        }
        return 1;
    }
}
