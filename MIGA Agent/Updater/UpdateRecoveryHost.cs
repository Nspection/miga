using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MIGA_Agent.Updater
{
    /// <summary>R4.2/R4.3: the pinned recovery file and the exact detached launch line.</summary>
    public sealed record RecoveryPlan(
        string HostPath,
        string ScriptPath,
        string ScriptSha256,
        string HostSha256,
        string Arguments,
        string MarkerPath);

    /// <summary>
    /// R4: recovery runs as a separate executable outside INSTALLFOLDER. The recovery
    /// payload is a generated PowerShell script under %ProgramData%\MIGA\recovery; its
    /// path and SHA-256 (and the host executable's path/hash) are pinned in the marker
    /// and verified before launch. The recovery process never opens MIGA.exe,
    /// miga_client.exe or WinDivert64.sys, so MSI can replace them without a pending
    /// rename caused by recovery.
    /// </summary>
    public static class UpdateRecoveryHost
    {
        public const string ScriptFileName = "recover.ps1";

        internal static Func<ProcessStartInfo, Process?>? ProcessStartOverride;

        public static string RecoveryDirectory(UpdateOptions options, string release) =>
            Path.Combine(options.RecoveryRoot, SafeSegment(release));

        public static RecoveryPlan CreatePlan(UpdateOptions options, UpdateMarker marker,
            int installerPid, int sessionId, bool hardenDirectory = true)
        {
            var installDir = Path.GetFullPath(options.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var release = string.IsNullOrWhiteSpace(marker.To) ? "unknown" : marker.To!;
            var directory = RecoveryDirectory(options, release);
            Directory.CreateDirectory(directory);
            PruneOldRecoveryDirectories(options);
            if (hardenDirectory) FileUpdateStateStore.TrustedDirectory.Ensure(directory);

            var scriptPath = Path.Combine(directory, ScriptFileName);
            File.WriteAllText(scriptPath, Script, new UTF8Encoding(false));
            if (!File.Exists(options.RecoveryHostPath))
                throw new UpdateFailure("UPD_RECOVERY", UpdateTexts.RecoveryUnavailable,
                    "recovery host does not exist: " + options.RecoveryHostPath);
            var scriptHash = Hash(scriptPath) ?? throw new UpdateFailure("UPD_RECOVERY",
                UpdateTexts.RecoveryUnavailable, "recovery script cannot be hashed");
            var hostHash = Hash(options.RecoveryHostPath) ?? throw new UpdateFailure("UPD_RECOVERY",
                UpdateTexts.RecoveryUnavailable, "recovery host cannot be hashed");

            marker.InstallDir = installDir;
            marker.RecoveryPath = scriptPath;
            marker.RecoverySha256 = scriptHash;
            marker.RecoveryHostPath = options.RecoveryHostPath;
            marker.RecoveryHostSha256 = hostHash;
            marker.RecoveryRelease = release;
            if (!UpdateMarkerStore.TryWrite(options, marker, out var markerError))
                throw new UpdateFailure("UPD_RECOVERY", UpdateTexts.RecoveryUnavailable,
                    "recovery fields cannot be pinned in the marker: " + markerError);
            // R4.2: verify the bytes actually written before the GUI is allowed to close.
            if (!string.Equals(Hash(scriptPath), scriptHash, StringComparison.Ordinal) ||
                !string.Equals(Hash(options.RecoveryHostPath), hostHash, StringComparison.Ordinal))
                throw new UpdateFailure("UPD_RECOVERY", UpdateTexts.RecoveryUnavailable,
                    "recovery file hash changed while preparing the launch");

            var arguments =
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"" +
                $" --install-dir \"{installDir}\"" +
                $" --marker \"{UpdateMarkerStore.PathFor(options)}\"" +
                $" --installer-pid {installerPid}" +
                $" --session {sessionId}";
            return new RecoveryPlan(options.RecoveryHostPath, scriptPath, scriptHash, hostHash, arguments,
                UpdateMarkerStore.PathFor(options));
        }

        public static bool TryStart(UpdateOptions options, UpdateMarker marker, int installerPid, int sessionId,
            out string? detail) =>
            TryStart(options, marker, installerPid, sessionId, out detail, hardenDirectory: true);

        internal static bool TryStart(UpdateOptions options, UpdateMarker marker, int installerPid, int sessionId,
            out string? detail, bool hardenDirectory)
        {
            detail = null;
            try
            {
                var plan = CreatePlan(options, marker, installerPid, sessionId, hardenDirectory);
                var startInfo = new ProcessStartInfo
                {
                    FileName = plan.HostPath,
                    Arguments = plan.Arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(plan.ScriptPath)!
                };
                var ready = Path.Combine(Path.GetDirectoryName(plan.ScriptPath)!, "recovery.ready");
                try
                {
                    if (File.Exists(ready)) File.Delete(ready);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    detail = "stale recovery readiness cannot be removed: " + error.Message;
                    UpdateLog.Warn("UPD_RECOVERY: " + detail);
                    return false;
                }
                var process = ProcessStartOverride != null ? ProcessStartOverride(startInfo) : Process.Start(startInfo);
                if (process is null)
                {
                    detail = "recovery process did not start";
                    UpdateLog.Warn("UPD_RECOVERY: " + detail);
                    return false;
                }
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
                while (DateTime.UtcNow < deadline)
                {
                    if (process.HasExited)
                    {
                        detail = $"recovery process exited before readiness (code {process.ExitCode})";
                        process.Dispose();
                        return false;
                    }
                    if (File.Exists(ready)) break;
                    Thread.Sleep(100);
                }
                if (!File.Exists(ready))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    detail = "recovery process did not become ready";
                    process.Dispose();
                    return false;
                }
                UpdateLog.Info($"recovery started pid={process.Id} host={plan.HostPath} script={plan.ScriptPath} " +
                               $"sha256={plan.ScriptSha256}");
                process.Dispose();
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException or UpdateFailure or
                CryptographicException)
            {
                detail = error.Message;
                UpdateLog.Warn("UPD_RECOVERY: recovery cannot be started: " + error.Message);
                return false;
            }
        }

        private static string? Hash(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>R4.7: recovery is one-shot; old release payloads expire.</summary>
        private static void PruneOldRecoveryDirectories(UpdateOptions options)
        {
            try
            {
                if (!Directory.Exists(options.RecoveryRoot)) return;
                foreach (var directory in Directory.GetDirectories(options.RecoveryRoot))
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) > TimeSpan.FromDays(7))
                        Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("recovery directory prune failed: " + error.Message);
            }
        }

        private static string SafeSegment(string value)
        {
            foreach (var character in Path.GetInvalidFileNameChars()) value = value.Replace(character, '_');
            return string.IsNullOrWhiteSpace(value) ? "unknown" : value;
        }

        /// <summary>
        /// R4.4/R4.5 contract. It receives explicit paths/ids (never AppContext.BaseDirectory),
        /// waits up to 30 minutes, writes installer_exit_code/reboot_required/boot_time_utc,
        /// restores MigaClient only when it was running and the result is not 3010/1641,
        /// then brings the GUI back if the CA did not do it.
        /// </summary>
        public static string Script => """
$ErrorActionPreference = 'SilentlyContinue'
$installDir = $null
$markerPath = $null
$installerPid = 0
$session = -1
for ($i = 0; $i -lt $args.Count; $i++) {
  switch ($args[$i]) {
    '--install-dir' { $installDir = $args[$i + 1]; $i++ }
    '--marker' { $markerPath = $args[$i + 1]; $i++ }
    '--installer-pid' { $installerPid = [int]$args[$i + 1]; $i++ }
    '--session' { $session = [int]$args[$i + 1]; $i++ }
  }
}
$logPath = Join-Path $env:ProgramData 'MIGA\updates\recovery.log'
function Write-Log([string]$text) {
  try { Add-Content -LiteralPath $logPath -Value ((Get-Date).ToString('o') + ' ' + $text) -ErrorAction SilentlyContinue } catch { }
}
function Save-Marker {
  try {
    $tmp = $markerPath + '.tmp'
    $json = $marker | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tmp -Destination $markerPath -Force
  } catch {
    try { [IO.File]::WriteAllText($markerPath + '.error', $_.Exception.ToString()) } catch { }
    Write-Log 'recovery: marker write failed'
  }
}
if (-not $installDir -or -not $markerPath -or $installerPid -le 0) { Write-Log 'recovery: invalid arguments'; exit 2 }
if (-not (Test-Path -LiteralPath $markerPath)) { Write-Log 'recovery: marker is absent'; exit 0 }
$marker = $null
try { $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json } catch { }
if (-not $marker) { Write-Log 'recovery: marker is unreadable'; exit 0 }
$expected = [string]$marker.install_dir
if (-not $expected) { Write-Log 'recovery: install_dir is not pinned'; exit 3 }
if ([IO.Path]::GetFullPath($installDir).TrimEnd('\') -ne [IO.Path]::GetFullPath($expected).TrimEnd('\')) {
  Write-Log 'recovery: install dir differs from marker'; exit 3
}
$probe = [IO.Path]::GetFullPath($installDir)
while ($probe) {
  $item = Get-Item -LiteralPath $probe -ErrorAction SilentlyContinue
  if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { Write-Log 'recovery: reparse point'; exit 4 }
  $parent = Split-Path -Parent $probe
  if (-not $parent -or $parent -eq $probe) { break }
  $probe = $parent
}
$selfHash = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLower()
if ($marker.recovery_sha256 -and $selfHash -ne ([string]$marker.recovery_sha256).ToLower()) {
  Write-Log 'recovery: script hash mismatch'; exit 5
}
$ready = Join-Path $PSScriptRoot 'recovery.ready'
try { Set-Content -LiteralPath $ready -Value (Get-Date).ToString('o') -Encoding ASCII -ErrorAction Stop } catch { exit 6 }
Write-Log ('recovery: waiting installer pid=' + $installerPid)
$code = -1
try {
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class MigaRecoveryNative {
    private const uint Synchronize = 0x00100000;
    private const uint QueryLimited = 0x1000;
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    public static int Wait(int pid, int timeoutMs) {
        var handle = OpenProcess(Synchronize | QueryLimited, false, pid);
        if (handle == IntPtr.Zero) return -1;
        try {
            if (WaitForSingleObject(handle, (uint)timeoutMs) != 0) return -1;
            uint code;
            if (!GetExitCodeProcess(handle, out code)) return -1;
            return unchecked((int)code);
        } finally { CloseHandle(handle); }
    }
}
'@ -ErrorAction Stop
  $code = [MigaRecoveryNative]::Wait($installerPid, 1800000)
} catch {
  Write-Log ('recovery: installer wait failed: ' + $_.Exception.Message)
  $code = -1
}
$reboot = ($code -eq 3010 -or $code -eq 1641)
Write-Log ('recovery: installer exit=' + $code + ' reboot=' + $reboot)
try {
  $marker | Add-Member -NotePropertyName installer_exit_code -NotePropertyValue $code -Force
  $marker | Add-Member -NotePropertyName reboot_required -NotePropertyValue $reboot -Force
  $marker | Add-Member -NotePropertyName boot_time_utc -NotePropertyValue ((Get-Date).ToUniversalTime().AddMilliseconds(-[Environment]::TickCount64).ToString('o')) -Force
  Save-Marker
} catch { Write-Log 'recovery: marker update failed' }
if ($marker.was_service_running -and -not $reboot) {
  $deadline = (Get-Date).AddSeconds(60)
  do {
    Start-Service -Name 'MigaClient' -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
  } while ((Get-Date) -lt $deadline -and (Get-Service -Name 'MigaClient' -ErrorAction SilentlyContinue).Status -ne 'Running')
  if ((Get-Service -Name 'MigaClient' -ErrorAction SilentlyContinue).Status -ne 'Running') {
    Write-Log 'recovery: MigaClient did not start'
    try {
      $marker | Add-Member -NotePropertyName service_start_error -NotePropertyValue 'MigaClient did not start' -Force
      Save-Marker
    } catch { }
  }
} elseif ($reboot) {
  Write-Log 'recovery: 3010/pending reboot, tunnel is not started'
}
$gui = Get-Process -Name 'MIGA' -ErrorAction SilentlyContinue | Where-Object { $session -lt 0 -or $_.SessionId -eq $session } | Select-Object -First 1
if (-not $gui) {
  try {
    Start-Process -FilePath (Join-Path $installDir 'MIGA.exe') -WorkingDirectory $installDir -ErrorAction SilentlyContinue
    Write-Log 'recovery: GUI started'
  } catch { Write-Log 'recovery: GUI start failed' }
}
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
exit 0
""";
    }
}
