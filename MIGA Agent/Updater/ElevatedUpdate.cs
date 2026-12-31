using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MIGA_Agent.Updater;

internal enum ElevatedFailureReason : byte
{
    None = 0,
    InvalidArgsOrNotAdmin = 1,
    PipePeerMismatch = 2,
    InvalidOrigin = 3,
    StateUnavailable = 4,
    ServiceStartBlocked = 5,
    InvalidArtifact = 6,
    LowDiskSpace = 7,
    PackageHashMismatch = 8,
    OperatorChanged = 9,
    InstallerFailed = 10,
    GuiWaitTimedOut = 11,
    WatchRecoveryFailed = 12,
    UnexpectedError = 13,
    RestartRequired = 14,
    TunnelStateUnavailable = 15,
    TunnelStateChanged = 16,
    InstallerBusy = 17,
    InstallerHandshakeTimedOut = 18,
    PreviousInstallerRunning = 19,
    InstallerGuardUnavailable = 20
}

internal readonly record struct ElevatedStartResult(
    bool Started,
    ElevatedFailureReason Reason = ElevatedFailureReason.None,
    int HelperPid = 0,
    string? Detail = null,
    ElevatedShutdownAcknowledgement? ShutdownAcknowledgement = null);

internal sealed class ElevatedShutdownAcknowledgement(Stream pipe, Process? watcher = null,
    EventWaitHandle? closeIntent = null) : IDisposable
{
    private Stream? channel = pipe;

    internal void Acknowledge()
    {
        using var owned = Interlocked.Exchange(ref channel, null);
        if (owned == null) return;
        try
        {
            // This event only allows the watcher to return the GUI after cancellation.
            // The helper still requires the authenticated ACK before it can approve MSI.
            if (closeIntent != null && !closeIntent.Set())
                throw new IOException("Could not signal deliberate GUI shutdown.");
            owned.WriteByte(1);
        }
        finally
        {
            closeIntent?.Dispose();
            watcher?.Dispose();
        }
    }

    public void Dispose()
    {
        using var owned = Interlocked.Exchange(ref channel, null);
        if (owned == null) return;
        closeIntent?.Dispose();
        if (watcher != null)
        {
            using (watcher) ElevatedUpdate.StopWatcher(watcher);
        }
    }
}

// The GUI sends bytes, never a file name, MSI arguments, or a command to run.
// Only the elevated process writes machine state and opens the staged package.
internal static class ElevatedUpdate
{
    internal static Func<UpdateCandidate, DownloadedPackage, Func<InstallApprovalContext, bool>, Task<ElevatedStartResult>>? StartAsyncOverride { get; set; }
    internal const string Switch = "--install-verified-update";
    internal const string CancelledSwitch = "--update-cancelled-after-close";
    private const string Prefix = "MIGA.Install.";
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    internal static string OperatorSid(Process gui)
    {
        if (gui.SessionId != UpdatePreflight.CurrentSessionId ||
            !string.Equals(gui.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            // WindowsPrincipal.IsInRole duplicates a primary token for its membership check.
            !OpenProcessToken(gui.Handle, (uint)(TokenAccessLevels.Query | TokenAccessLevels.Duplicate), out var token))
            throw new InvalidOperationException("Cannot identify the initiating MIGA process.");
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Restart MIGA as a standard user.");
            return identity.User?.Value ?? throw new InvalidOperationException();
        }
    }

    internal static bool MatchesOperator(UpdateMarker? marker, int pid, int session, string sid) =>
        marker != null && !string.IsNullOrWhiteSpace(marker.Event) && marker.Pid == pid &&
        marker.SessionId == session && marker.OperatorSid == sid;

    // This watcher is started by the original GUI. It keeps the operator's token,
    // does not lock the installed files and never executes a path from the marker.
    private static async Task<Process?> WatchRecoveryAsync(InstallApprovalContext approval, string name, CancellationToken token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var options = new UpdateOptions();
        if (identity.User?.Value != approval.OperatorSid ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return null;
        var sid = identity.User!;
        using var ready = CreateWatchEvent(WatchEventName(name, "Ready"), sid);
        var start = new ProcessStartInfo(options.RecoveryHostPath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory
        };
        start.Environment["MIGA_RECEIPT"] = UpdateMarkerStore.PathFor(options);
        start.Environment["MIGA_EVENT"] = approval.EventName;
        start.Environment["MIGA_GUI"] = Environment.ProcessPath;
        start.Environment["MIGA_GUI_PID"] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["MIGA_HELPER_PID"] = approval.OwnerPid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["MIGA_WATCH_READY"] = WatchEventName(name, "Ready");
        start.Environment["MIGA_WATCH_APPROVED"] = WatchEventName(name, "Approved");
        start.Environment["MIGA_WATCH_CANCELLED"] = WatchEventName(name, "Cancelled");
        start.Environment["MIGA_WATCH_CLOSE_INTENT"] = WatchEventName(name, "CloseIntent");
        start.Environment["MIGA_WATCH_CANCEL_SWITCH"] = CancelledSwitch;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(Watcher);
        var process = Process.Start(start);
        if (process == null) return null;
        var confirmed = false;
        try
        {
            confirmed = await Task.Run(() =>
                WaitHandle.WaitAny([ready, token.WaitHandle], 4000) == 0 && !process.HasExited);
            return confirmed ? process : null;
        }
        finally
        {
            if (!confirmed)
            {
                StopWatcher(process);
                process.Dispose();
            }
        }
    }

    internal static string WatchEventName(string pipeName, string suffix) => $@"Local\{Prefix}{pipeName}.{suffix}";

    internal static void StopWatcher(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        { UpdateLog.Warn($"could not stop the update watcher: {error.Message}"); }
    }

    private static EventWaitHandle CreateWatchEvent(string name, SecurityIdentifier owner, SecurityIdentifier? reader = null)
    {
        var acl = new EventWaitHandleSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new EventWaitHandleAccessRule(owner, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        if (reader != null && !reader.Equals(owner))
            acl.AddAccessRule(new EventWaitHandleAccessRule(reader, EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        var handle = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out var created, acl);
        if (created) return handle;
        handle.Dispose();
        throw new IOException("The update watcher event already exists.");
    }

    internal const string Watcher = """
$ErrorActionPreference = 'Stop'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$cancelled = [Threading.EventWaitHandle]::OpenExisting($env:MIGA_WATCH_CANCELLED, [Security.AccessControl.EventWaitHandleRights]::Synchronize)
$approved = [Threading.EventWaitHandle]::OpenExisting($env:MIGA_WATCH_APPROVED, [Security.AccessControl.EventWaitHandleRights]::Synchronize)
$closeIntent = [Threading.EventWaitHandle]::OpenExisting($env:MIGA_WATCH_CLOSE_INTENT, [Security.AccessControl.EventWaitHandleRights]::Synchronize)
$ready = [Threading.EventWaitHandle]::OpenExisting($env:MIGA_WATCH_READY, [Security.AccessControl.EventWaitHandleRights]::Modify)
$gui = [Diagnostics.Process]::GetProcessById([int]$env:MIGA_GUI_PID)
$null = $gui.Handle
function Read-OwnReceipt {
    try { $m = [IO.File]::ReadAllText($env:MIGA_RECEIPT) | ConvertFrom-Json } catch { return }
    if ($m.event -eq $env:MIGA_EVENT -and $m.pid -eq [int]$env:MIGA_HELPER_PID -and
        $m.operator_sid -eq $sid -and $m.session_id -eq $session) { return $m }
}
# Confirm the ordinary operator can read this attempt before allowing the GUI to close.
$receipt = Read-OwnReceipt
if (!$receipt -or $receipt.recovery_complete) { exit 1 }
[void]$ready.Set()
$decision = [Threading.WaitHandle]::WaitAny([Threading.WaitHandle[]]@($cancelled, $approved), 60000)
if ($decision -eq [Threading.WaitHandle]::WaitTimeout) { exit 1 }
$wasCancelled = $decision -eq 0
# The helper can cancel before the GUI reaches OnExit. Remember the decision, but
# never reopen an ordinary cancellation or count the exit wait before OnExit starts.
if (!$closeIntent.WaitOne(60000)) { exit 1 }
$limit = [DateTime]::UtcNow.AddMinutes(20)
while ([DateTime]::UtcNow -lt $limit) {
    if (!$wasCancelled) {
        $receipt = Read-OwnReceipt
        if (!$receipt -or !$receipt.recovery_complete) { Start-Sleep -Milliseconds 750; continue }
    }
    if (!$gui.WaitForExit(60000)) { exit 1 }
    if (Test-Path -LiteralPath $env:MIGA_GUI -PathType Leaf) {
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = $env:MIGA_GUI
        $info.WorkingDirectory = [IO.Path]::GetDirectoryName($env:MIGA_GUI)
        $info.UseShellExecute = $false
        if ($wasCancelled) { $info.Arguments = $env:MIGA_WATCH_CANCEL_SWITCH }
        [void][Diagnostics.Process]::Start($info)
    }
    exit 0
}
""";

    internal static string DescribeFailure(ElevatedFailureReason reason, string? detail = null) => reason switch
    {
        ElevatedFailureReason.InvalidArgsOrNotAdmin => "Помощник установки не получил права администратора.",
        ElevatedFailureReason.PipePeerMismatch => "Не удалось установить защищённый канал с помощником установки.",
        ElevatedFailureReason.InvalidOrigin => "Источник обновления не прошёл проверку в помощнике установки.",
        ElevatedFailureReason.StateUnavailable => "Состояние обновлений недоступно для записи в системный каталог.",
        ElevatedFailureReason.ServiceStartBlocked => "Установка заблокирована ожидающей перезагрузкой или незавершённым восстановлением.",
        ElevatedFailureReason.InvalidArtifact => "Параметры пакета обновления не прошли проверку.",
        ElevatedFailureReason.LowDiskSpace => "Недостаточно свободного места на системном диске для установки обновления.",
        ElevatedFailureReason.PackageHashMismatch => "Контрольная сумма переданного пакета обновления не совпала.",
        ElevatedFailureReason.OperatorChanged => "Не удалось подтвердить исходный процесс MIGA или сеанс пользователя.",
        ElevatedFailureReason.InstallerFailed => "Установщик MSI не подтвердил готовность к закрытию приложения.",
        ElevatedFailureReason.GuiWaitTimedOut => "Окно MIGA не закрылось в отведённое время для запуска установщика.",
        ElevatedFailureReason.WatchRecoveryFailed => "Не удалось запустить наблюдение за восстановлением после установки.",
        ElevatedFailureReason.RestartRequired => UpdateTexts.RebootRequired,
        ElevatedFailureReason.TunnelStateUnavailable => UpdateTexts.WaitForTunnelBeforeInstall,
        ElevatedFailureReason.TunnelStateChanged => UpdateTexts.TunnelChangedBeforeInstall,
        ElevatedFailureReason.InstallerBusy => "Windows занята другой установкой. Установка не начата. Дождитесь завершения другой установки и повторите обновление.",
        ElevatedFailureReason.InstallerHandshakeTimedOut => UpdateTexts.InstallerHandshakeTimeout,
        ElevatedFailureReason.PreviousInstallerRunning => UpdateTexts.PreviousInstallerRunning,
        ElevatedFailureReason.InstallerGuardUnavailable => UpdateTexts.InstallerGuardUnavailable,
        _ => string.IsNullOrWhiteSpace(detail)
            ? "Помощник установки не подтвердил запуск установщика."
            : detail
    };

    internal static ElevatedFailureReason GetInstallerGuardFailure(UpdateOptions options) =>
        UpdateInstaller.CheckPreviousInstaller(options) switch
        {
            InstallerGuardStatus.Idle => ElevatedFailureReason.None,
            InstallerGuardStatus.Active => ElevatedFailureReason.PreviousInstallerRunning,
            _ => ElevatedFailureReason.InstallerGuardUnavailable
        };

    internal static ElevatedFailureReason GetInstallFailureReason(InstallLaunchResult result) => result.ExitCode switch
    {
        3010 or 1641 => ElevatedFailureReason.RestartRequired,
        1618 => ElevatedFailureReason.InstallerBusy,
        _ => result.Failure?.WireCode switch
        {
            "UPD_INSTALL_HANDSHAKE_TIMEOUT" => ElevatedFailureReason.InstallerHandshakeTimedOut,
            "UPD_INSTALL_PREVIOUS_RUNNING" => ElevatedFailureReason.PreviousInstallerRunning,
            "UPD_INSTALL_GUARD" => ElevatedFailureReason.InstallerGuardUnavailable,
            "UPD_TUNNEL_STATE" => ElevatedFailureReason.TunnelStateChanged,
            _ => ElevatedFailureReason.InstallerFailed
        }
    };

    internal static async Task<ElevatedStartResult> StartAsync(UpdateCandidate candidate, DownloadedPackage package,
        Func<InstallApprovalContext, bool> canClose)
    {
        if (StartAsyncOverride != null) return await StartAsyncOverride(candidate, package, canClose);
        if (candidate.Envelope == null || candidate.SourceOrigin == null)
        {
            UpdateLog.Warn("elevated helper skipped: candidate envelope or origin is missing");
            return new ElevatedStartResult(false, ElevatedFailureReason.InvalidArtifact);
        }
        string name = Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(Prefix + name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        EventWaitHandle? closeIntent = null;
        var transferred = false;
        try
        {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        info.ArgumentList.Add(Switch);
        info.ArgumentList.Add(name);
        using var child = Process.Start(info) ?? throw new InvalidOperationException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        child.EnableRaisingEvents = true;
        // Exit can interrupt connection, but an authenticated helper may exit
        // immediately after writing its refusal. Let the pipe deliver that frame.
        using (var connection = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            void OnChildExit(object? sender, EventArgs args)
            {
                try { connection.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            child.Exited += OnChildExit;
            try
            {
                if (child.HasExited)
                {
                    UpdateLog.Warn($"elevated helper exited immediately before pipe connection exit_code={child.ExitCode}");
                    return new ElevatedStartResult(false, ElevatedFailureReason.InvalidArgsOrNotAdmin, child.Id);
                }
                await pipe.WaitForConnectionAsync(connection.Token);
            }
            finally { child.Exited -= OnChildExit; }
        }
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != child.Id)
        {
            UpdateLog.Warn($"elevated helper pipe peer mismatch expected_pid={child.Id}");
            return new ElevatedStartResult(false, ElevatedFailureReason.PipePeerMismatch, child.Id);
        }
        byte[] reply;
        int read;
        try
        {
            (reply, read) = await ExchangeStatusAsync(pipe, candidate.SourceOrigin, candidate.Envelope, async uploadToken =>
            {
                await using var file = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                if (file.Length != candidate.Artifact.Size)
                    throw new InvalidDataException("Local cached package size changed.");
                await file.CopyToAsync(pipe, uploadToken);
            }, token);
        }
        catch (InvalidDataException)
        {
            UpdateLog.Warn("elevated helper aborted: local cached package size changed");
            return new ElevatedStartResult(false, ElevatedFailureReason.PackageHashMismatch, child.Id);
        }
        if (read == 0)
        {
            UpdateLog.Warn("elevated helper closed pipe without a status frame");
            return new ElevatedStartResult(false, ElevatedFailureReason.UnexpectedError, child.Id);
        }
        if (reply[0] != 1)
        {
            var reason = read >= 2 && Enum.IsDefined(typeof(ElevatedFailureReason), reply[1])
                ? (ElevatedFailureReason)reply[1]
                : ElevatedFailureReason.UnexpectedError;
            UpdateLog.Warn($"elevated helper refused start reason={reason}");
            return new ElevatedStartResult(false, reason, child.Id, DescribeFailure(reason));
        }
        if (read != reply.Length) throw new EndOfStreamException("Incomplete installer status frame.");
        var recoveryPid = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(recoveryPid, token);
        var eventName = Encoding.UTF8.GetString(await ReadBlock(pipe, 128, token));
        using var identity = WindowsIdentity.GetCurrent();
        var approval = new InstallApprovalContext(child.Id, UpdatePreflight.CurrentSessionId,
            identity.User?.Value ?? throw new UnauthorizedAccessException("No SID for the initiating update process."),
            eventName, BitConverter.ToInt32(recoveryPid));
        if (!canClose(approval))
        {
            await pipe.WriteAsync(new byte[] { 0 }, token);
            return new ElevatedStartResult(false, ElevatedFailureReason.None, child.Id);
        }
        closeIntent = CreateWatchEvent(WatchEventName(name, "CloseIntent"), identity.User!);
        var watcher = await WatchRecoveryAsync(approval, name, token);
        if (watcher == null)
        {
            UpdateLog.Warn($"elevated helper aborted: WatchRecovery failed helper_pid={child.Id}");
            await pipe.WriteAsync(new byte[] { 0 }, token);
            return new ElevatedStartResult(false, ElevatedFailureReason.WatchRecoveryFailed, child.Id,
                DescribeFailure(ElevatedFailureReason.WatchRecoveryFailed));
        }
        // Keep the authenticated pipe until the GUI's actual shutdown. Closing it
        // before the Exit callback is a refusal from the helper's point of view.
        var acknowledgement = new ElevatedShutdownAcknowledgement(pipe, watcher, closeIntent);
        transferred = true;
        return new ElevatedStartResult(true, ElevatedFailureReason.None, child.Id, ShutdownAcknowledgement: acknowledgement);
        }
        finally
        {
            if (!transferred)
            {
                closeIntent?.Dispose();
                pipe.Dispose();
            }
        }
    }

    internal static async Task<(byte[] Reply, int Length)> ExchangeStatusAsync(Stream pipe,
        string source, byte[] envelope, Func<CancellationToken, Task> sendPackage, CancellationToken token)
    {
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var uploadCancellation = CancellationTokenSource.CreateLinkedTokenSource(exchange.Token);
        // Refusal can arrive at any point in the upload, including while a
        // large write is waiting for space in the pipe.
        var status = ReadStatusAsync(pipe, exchange.Token);
        var upload = WriteRequestAsync(pipe, source, envelope, sendPackage, uploadCancellation.Token);
        try
        {
            if (await Task.WhenAny(status, upload) == status &&
                (!status.IsCompletedSuccessfully || !IsSuccess(status.Result)))
                uploadCancellation.Cancel();

            try { await upload; }
            catch (Exception error) when (error is IOException or OperationCanceledException && !token.IsCancellationRequested)
            {
                // A broken write may be observed before a refusal that is already
                // in flight. Bound the wait in case the local package read failed.
                var received = await status.WaitAsync(TimeSpan.FromSeconds(2), token);
                if (!IsSuccess(received)) return received;
                throw;
            }
            return await status;
        }
        finally { exchange.Cancel(); }

        static bool IsSuccess((byte[] Reply, int Length) result) =>
            result.Length != 0 && result.Reply[0] == 1;
    }

    private static async Task WriteRequestAsync(Stream pipe, string source, byte[] envelope,
        Func<CancellationToken, Task> sendPackage, CancellationToken token)
    {
        foreach (var bytes in new[] { Encoding.UTF8.GetBytes(source), envelope })
        {
            await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
            await pipe.WriteAsync(bytes, token);
        }
        await sendPackage(token);
    }

    private static async Task<(byte[] Reply, int Length)> ReadStatusAsync(Stream pipe, CancellationToken token)
    {
        var reply = new byte[2];
        var read = 0;
        while (read < reply.Length)
        {
            int chunk = await pipe.ReadAsync(reply.AsMemory(read), token);
            if (chunk == 0) break;
            read += chunk;
        }
        return (reply, read);
    }

    private static async Task<byte[]> ReadBlock(Stream pipe, int limit, CancellationToken token)
    {
        var size = new byte[4];
        await pipe.ReadExactlyAsync(size, token);
        int length = BitConverter.ToInt32(size);
        if (length < 1 || length > limit) throw new InvalidDataException();
        var data = new byte[length];
        await pipe.ReadExactlyAsync(data, token);
        return data;
    }

    internal static async Task<int> RunAsync(string name)
    {
        var options = new UpdateOptions();
        UpdateLog.Configure(options.LogPath);
        using var identity = WindowsIdentity.GetCurrent();
        if (!Guid.TryParseExact(name, "N", out _) ||
            !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            UpdateLog.Warn("elevated helper rejected: invalid pipe token or missing administrator role");
            return 1;
        }
        using var pipe = new NamedPipeClientStream(".", Prefix + name, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        try
        {
            await pipe.ConnectAsync(10000, token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var guiPid))
            {
                UpdateLog.Warn("elevated helper rejected: cannot resolve GUI server PID");
                await SendStatusAsync(pipe, false, ElevatedFailureReason.PipePeerMismatch);
                return 1;
            }
            using var gui = Process.GetProcessById(checked((int)guiPid));
            var sid = OperatorSid(gui);
            var source = Encoding.UTF8.GetString(await ReadBlock(pipe, 2048, token));
            if (!UpdateOrigin.TryNormalize(source, out var origin, out _))
            {
                UpdateLog.Warn("elevated helper rejected: invalid update source origin");
                await SendStatusAsync(pipe, false, ElevatedFailureReason.InvalidOrigin);
                return 1;
            }
            var envelope = await ReadBlock(pipe, 4 * 1024 * 1024, token);
            using var coordinator = new UpdateCoordinator(options);
            if (coordinator.StateFailure != null)
            {
                UpdateLog.Warn($"elevated helper rejected: state failure {coordinator.StateFailure.WireCode}");
                await SendStatusAsync(pipe, false, ElevatedFailureReason.StateUnavailable);
                return 1;
            }
            using var machineLease = await PackageMaintenance.AcquireAsync(options, token);
            if (UpdateRecovery.ServiceStartBlockReason(options) is { } blockReason)
            {
                UpdateLog.Warn($"elevated helper rejected: service start block reason=\"{blockReason}\"");
                await SendStatusAsync(pipe, false, ElevatedFailureReason.ServiceStartBlocked);
                return 1;
            }
            var guardFailure = GetInstallerGuardFailure(options);
            if (guardFailure != ElevatedFailureReason.None)
            {
                UpdateLog.Warn($"elevated helper rejected: installer guard status={guardFailure}");
                await SendStatusAsync(pipe, false, guardFailure);
                return 1;
            }
            var installed = coordinator.Installed;
            var candidate = coordinator.Verifier.Verify(envelope, installed, origin);
            var artifact = candidate.Artifact;
            if (artifact.Kind is not ("msi" or "msp") || artifact.Size <= 0)
            {
                UpdateLog.Warn("elevated helper rejected: invalid artifact metadata");
                await SendStatusAsync(pipe, false, ElevatedFailureReason.InvalidArtifact);
                return 1;
            }
            PackageMaintenance.CleanMachineStaging(options);
            var space = coordinator.Preflight.CheckFreeSpace(candidate);
            if (!space.Ok)
            {
                UpdateLog.Warn($"elevated helper rejected: low disk space required={space.Required} available={space.Available}");
                await SendStatusAsync(pipe, false, ElevatedFailureReason.LowDiskSpace);
                return 1;
            }
            string path = Path.Combine(options.UpdatesRoot, "miga-install-" + artifact.Sha256 + "." + artifact.Kind);
            bool launched = false;
            string? owned = null;
            try
            {
                await using (var file = new FileStream(path + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    owned = path + ".partial";
                    var buffer = new byte[81920];
                    for (long left = artifact.Size; left > 0;)
                    {
                        int count = (int)Math.Min(buffer.Length, left);
                        await pipe.ReadExactlyAsync(buffer.AsMemory(0, count), token);
                        await file.WriteAsync(buffer.AsMemory(0, count), token);
                        left -= count;
                    }
                    file.Flush(true);
                }
                if (!UpdatePackageCache.IsUsable(owned, candidate))
                {
                    UpdateLog.Warn("elevated helper rejected: staged package hash mismatch");
                    await SendStatusAsync(pipe, false, ElevatedFailureReason.PackageHashMismatch);
                    return 1;
                }
                File.Move(owned, path);
                owned = path;
                var package = new DownloadedPackage(path, artifact.Kind, candidate.Windows.ProductVersion,
                    artifact.Size, artifact.Sha256);
                coordinator.VerifyDownloadedPackage(candidate, package);
                coordinator.BackupConfiguration(installed.ReleaseVersion, candidate.Windows.ProductVersion);
                token.ThrowIfCancellationRequested();
                if (gui.HasExited || OperatorSid(gui) != sid)
                {
                    UpdateLog.Warn("elevated helper rejected: GUI exited or operator changed before install");
                    await SendStatusAsync(pipe, false, ElevatedFailureReason.OperatorChanged);
                    return 1;
                }
                coordinator.Installer.OperatorSid = sid;
                var result = coordinator.Installer.Install(package, candidate, installed,
                    () => !token.IsCancellationRequested && !gui.HasExited);
                // Early exits (including 3010/1641) have no recovery host. The
                // verified user cache, not this private pipe copy, supplies retries.
                if (result.Outcome != InstallLaunchOutcome.Handshake)
                {
                    UpdateLog.Warn($"elevated helper install did not reach handshake outcome={result.Outcome} exit={result.ExitCode} code={result.Failure?.WireCode}");
                    await SendStatusAsync(pipe, false, GetInstallFailureReason(result));
                    return 1;
                }
                launched = true;
                bool accepted = false;
                bool guiAcknowledged = false;
                EventWaitHandle? cancelled = null;
                EventWaitHandle? approved = null;
                try
                {
                    var approval = result.ApprovalContext;
                    var target = candidate.Windows.ProductVersion;
                    var reason = UpdateRecovery.InstallApprovalBlockReason(options, approval, target);
                    if (approval == null || reason != null || !result.RecoveryHostIsRunning())
                    {
                        UpdateLog.Warn($"elevated helper: update approval invalid before GUI confirmation: {reason}");
                        await SendStatusAsync(pipe, false, reason == UpdateTexts.RebootRequired
                            ? ElevatedFailureReason.RestartRequired : ElevatedFailureReason.WatchRecoveryFailed);
                        return 1;
                    }
                    var operatorSid = new SecurityIdentifier(sid);
                    cancelled = CreateWatchEvent(WatchEventName(name, "Cancelled"), identity.User!, operatorSid);
                    approved = CreateWatchEvent(WatchEventName(name, "Approved"), identity.User!, operatorSid);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var eventName = Encoding.UTF8.GetBytes(approval.EventName);
                    await pipe.WriteAsync(new byte[] { 1, 0 }, token);
                    await pipe.WriteAsync(BitConverter.GetBytes(approval.RecoveryPid), token);
                    await pipe.WriteAsync(BitConverter.GetBytes(eventName.Length), token);
                    await pipe.WriteAsync(eventName, token);
                    var ack = new byte[1];
                    await pipe.ReadExactlyAsync(ack, token);
                    guiAcknowledged = ack[0] == 1;
                    // Do not release the MSI merely by exiting this helper. The
                    // original GUI must consent and close its files first.
                    if (guiAcknowledged && gui.WaitForExit(8000) && gui.ExitCode == 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var finalBlock = UpdateRecovery.InstallApprovalBlockReason(options, approval, target);
                        accepted = finalBlock == null && result.TryApprove();
                        if (accepted)
                        {
                            approved.Set();
                            UpdateLog.Info("elevated helper: clean GUI shutdown acknowledged; MSI approved");
                        }
                        else UpdateLog.Warn($"elevated helper: MSI approval withheld after GUI exit: {finalBlock ?? "recovery is no longer ready"}");
                    }
                    else UpdateLog.Warn($"elevated helper aborting install: gui_ack={ack[0]}");
                    return accepted ? 0 : 1;
                }
                finally
                {
                    using (approved)
                    using (cancelled)
                    {
                        if (accepted) result.CloseApproval();
                        else
                        {
                            try { coordinator.Installer.CancelWaitingInstall(result); }
                            finally
                            {
                                cancelled?.Set();
                            }
                        }
                    }
                }
            }
            finally
            {
                if (!launched && owned != null)
                {
                    try
                    {
                        if (owned != path || UpdatePackageCache.IsUsable(path, candidate))
                            File.Delete(owned);
                        else
                            UpdateLog.Warn("machine package changed; cleanup skipped");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        UpdateLog.Warn("machine package cleanup deferred: " + error.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            UpdateLog.Warn("elevated helper timed out or was cancelled");
            await SendStatusAsync(pipe, false, ElevatedFailureReason.UnexpectedError);
            return 1;
        }
        catch (UpdateFailure failure) when (failure.WireCode == "UPD_TUNNEL_STATE")
        {
            UpdateLog.Warn($"elevated helper: {failure.Message}");
            await SendStatusAsync(pipe, false, ElevatedFailureReason.TunnelStateUnavailable);
            return 1;
        }
        catch (Exception error)
        {
            UpdateLog.Error("elevated helper failed", error);
            await SendStatusAsync(pipe, false, ElevatedFailureReason.UnexpectedError);
            return 1;
        }
    }

    internal static async Task SendStatusAsync(NamedPipeClientStream pipe, bool ok, ElevatedFailureReason reason)
    {
        if (!pipe.IsConnected) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.WriteAsync(new byte[] { ok ? (byte)1 : (byte)0, (byte)reason }, cts.Token);
        }
        catch
        {
            // Pipe may already be closed by the GUI.
        }
    }
}
