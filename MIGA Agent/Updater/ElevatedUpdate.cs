using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MIGA_Agent.Updater;

// The GUI sends bytes, never a file name, MSI arguments, or a command to run.
// Only the elevated process writes machine state and opens the staged package.
internal static class ElevatedUpdate
{
    internal const string Switch = "--install-verified-update";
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
    private static bool WatchRecovery(int helper)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string? sid = identity.User?.Value;
        var options = new UpdateOptions();
        var marker = UpdateMarkerStore.Read(options);
        if (sid == null || !MatchesOperator(marker, helper, UpdatePreflight.CurrentSessionId, sid) ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        var start = new ProcessStartInfo(options.RecoveryHostPath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory
        };
        start.Environment["MIGA_RECEIPT"] = UpdateMarkerStore.PathFor(options);
        start.Environment["MIGA_EVENT"] = marker!.Event;
        start.Environment["MIGA_GUI"] = Environment.ProcessPath;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(Watcher);
        using var process = Process.Start(start);
        return process != null && !process.HasExited;
    }

    internal const string Watcher = """
$ErrorActionPreference = 'Stop'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$limit = [DateTime]::UtcNow.AddMinutes(20)
while ([DateTime]::UtcNow -lt $limit) {
    Start-Sleep -Milliseconds 750
    try { $m = [IO.File]::ReadAllText($env:MIGA_RECEIPT) | ConvertFrom-Json } catch { continue }
    if ($m.event -ne $env:MIGA_EVENT -or $m.operator_sid -ne $sid -or $m.session_id -ne $session) { exit 1 }
    if (!$m.recovery_complete) { continue }
    if (Test-Path -LiteralPath $env:MIGA_GUI -PathType Leaf) {
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = $env:MIGA_GUI
        $info.WorkingDirectory = [IO.Path]::GetDirectoryName($env:MIGA_GUI)
        $info.UseShellExecute = $false
        [void][Diagnostics.Process]::Start($info)
    }
    exit 0
}
""";

    internal static async Task<bool> StartAsync(UpdateCandidate candidate, DownloadedPackage package,
        Func<int, bool> canClose)
    {
        if (candidate.Envelope == null || candidate.SourceOrigin == null) return false;
        string name = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(Prefix + name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        info.ArgumentList.Add(Switch);
        info.ArgumentList.Add(name);
        using var child = Process.Start(info) ?? throw new InvalidOperationException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        child.EnableRaisingEvents = true;
        child.Exited += (_, _) => { try { timeout.Cancel(); } catch (ObjectDisposedException) { } };
        if (child.HasExited) return false;
        var token = timeout.Token;
        await pipe.WaitForConnectionAsync(token);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != child.Id) return false;
        foreach (var bytes in new[] { Encoding.UTF8.GetBytes(candidate.SourceOrigin), candidate.Envelope })
        {
            await pipe.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
            await pipe.WriteAsync(bytes, token);
        }
        await using (var file = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                         81920, true))
        {
            if (file.Length != candidate.Artifact.Size) return false;
            await file.CopyToAsync(pipe, token);
        }
        var reply = new byte[1];
        await pipe.ReadExactlyAsync(reply, token);
        bool close = reply[0] == 1 && canClose(child.Id) && WatchRecovery(child.Id);
        await pipe.WriteAsync(new byte[] { close ? (byte)1 : (byte)0 }, token);
        return close;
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
        using var identity = WindowsIdentity.GetCurrent();
        if (!Guid.TryParseExact(name, "N", out _) ||
            !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
        using var pipe = new NamedPipeClientStream(".", Prefix + name, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        await pipe.ConnectAsync(10000, token);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var guiPid)) return 1;
        using var gui = Process.GetProcessById(checked((int)guiPid));
        var sid = OperatorSid(gui);
        var source = Encoding.UTF8.GetString(await ReadBlock(pipe, 2048, token));
        if (!UpdateOrigin.TryNormalize(source, out var origin, out _)) return 1;
        var envelope = await ReadBlock(pipe, 4 * 1024 * 1024, token);
        var options = new UpdateOptions();
        using var coordinator = new UpdateCoordinator(options);
        if (coordinator.StateFailure != null) return 1;
        using var machineLease = await PackageMaintenance.AcquireAsync(options, token);
        if (UpdateRecovery.ServiceStartBlockReason(options) != null) return 1;
        var installed = coordinator.Installed;
        var candidate = coordinator.Verifier.Verify(envelope, installed, origin);
        var artifact = candidate.Artifact;
        if (artifact.Kind is not ("msi" or "msp") || artifact.Size <= 0) return 1;
        PackageMaintenance.CleanMachineStaging(options);
        if (!coordinator.Preflight.CheckFreeSpace(candidate).Ok) return 1;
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
            if (!UpdatePackageCache.IsUsable(owned, candidate)) return 1;
            File.Move(owned, path);
            owned = path;
            var package = new DownloadedPackage(path, artifact.Kind, candidate.Windows.ProductVersion,
                artifact.Size, artifact.Sha256);
            coordinator.VerifyDownloadedPackage(candidate, package);
            coordinator.BackupConfiguration(installed.ReleaseVersion, candidate.Windows.ProductVersion);
            token.ThrowIfCancellationRequested();
            if (gui.HasExited || OperatorSid(gui) != sid) return 1;
            coordinator.Installer.OperatorSid = sid;
            var result = coordinator.Installer.Install(package, candidate, installed);
            // Early exits (including 3010/1641) have no recovery host. The
            // verified user cache, not this private pipe copy, supplies retries.
            if (result.Outcome != InstallLaunchOutcome.Handshake) return 1;
            launched = true;
            bool accepted = false;
            try
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await pipe.WriteAsync(new byte[] { 1 }, token);
                var ack = new byte[1];
                await pipe.ReadExactlyAsync(ack, token);
                // MSI waits for this helper. Release it only after the GUI has closed its files.
                accepted = ack[0] == 1 && gui.WaitForExit(8000);
                return accepted ? 0 : 1;
            }
            finally
            {
                if (!accepted)
                {
                    coordinator.Installer.AbortPendingInstall(result.InstallerProcessId);
                    if (result.PreviousTunnel is { } old) coordinator.Installer.RestoreTunnel(old);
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
}
