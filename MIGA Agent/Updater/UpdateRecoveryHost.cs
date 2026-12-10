using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MIGA_Agent.Updater
{
    /// <summary>R4.2/R4.3: the pinned recovery file and the exact detached launch line.</summary>
    public sealed record RecoveryPlan(
        string HostPath,
        string ScriptPath,
        string ScriptSha256,
        string HostSha256,
        string Arguments,
        string MarkerPath,
        string ReadyPath,
        string ErrorPath);

    /// <summary>Distinct readiness failures: preparation, access, pid, wait handle, timeout.</summary>
    public sealed record RecoveryStartResult(bool Ok, string WireCode, string UserText, string? Detail,
        int? RecoveryPid = null);

    /// <summary>
    /// R4: recovery runs as a separate executable outside INSTALLFOLDER. The recovery
    /// payload is a generated PowerShell script under %ProgramData%\MIGA\recovery; its
    /// path and SHA-256 (and the host executable's path/hash) are pinned in the marker
    /// and verified before launch. The script must prove that it can open and wait on
    /// the msiexec process and write recovery.ready before the GUI is allowed to close.
    /// It never opens MIGA.exe, miga_client.exe or WinDivert64.sys, so MSI can replace
    /// them without a pending rename caused by recovery.
    /// </summary>
    public static class UpdateRecoveryHost
    {
        public const string ScriptFileName = "recover.ps1";
        public const string ReadyFileName = "recovery.ready";
        public const string ErrorFileName = "recovery.error";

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
            var attempt = Guid.NewGuid().ToString("N");
            var readyPath = Path.Combine(directory, $"recovery-{attempt}.ready");
            var errorPath = Path.Combine(directory, $"recovery-{attempt}.error");
            File.WriteAllText(scriptPath, Script, new UTF8Encoding(false));
            if (!File.Exists(options.RecoveryHostPath))
                throw new UpdateFailure("UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                    "recovery host does not exist: " + options.RecoveryHostPath);
            var scriptHash = Hash(scriptPath) ?? throw new UpdateFailure("UPD_RECOVERY_PREPARE",
                UpdateTexts.RecoveryPrepare, "recovery script cannot be hashed");
            var hostHash = Hash(options.RecoveryHostPath) ?? throw new UpdateFailure("UPD_RECOVERY_PREPARE",
                UpdateTexts.RecoveryPrepare, "recovery host cannot be hashed");

            marker.InstallDir = installDir;
            marker.RecoveryPath = scriptPath;
            marker.RecoverySha256 = scriptHash;
            marker.RecoveryHostPath = options.RecoveryHostPath;
            marker.RecoveryHostSha256 = hostHash;
            marker.RecoveryRelease = release;
            marker.RecoveryPid = null;
            marker.RecoveryComplete = false;
            marker.RecoveryResultAt = null;
            marker.RecoveryError = null;
            marker.ServiceMissing = false;
            marker.ServiceStartError = null;
            marker.BootTickMs = null;
            marker.BootTimeUtc = null;
            marker.InstallerExitCode = null;
            marker.RebootRequired = false;
            if (!UpdateMarkerStore.TryWrite(options, marker, out var markerError))
                throw new UpdateFailure("UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                    "recovery fields cannot be pinned in the marker: " + markerError);
            // R4.2: verify the bytes actually written before the GUI is allowed to close.
            if (!string.Equals(Hash(scriptPath), scriptHash, StringComparison.Ordinal) ||
                !string.Equals(Hash(options.RecoveryHostPath), hostHash, StringComparison.Ordinal))
                throw new UpdateFailure("UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                    "recovery file hash changed while preparing the launch");

            var arguments =
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"" +
                $" --install-dir \"{installDir}\"" +
                $" --marker \"{UpdateMarkerStore.PathFor(options)}\"" +
                $" --ready \"{readyPath}\"" +
                $" --error \"{errorPath}\"" +
                $" --installer-pid {installerPid}" +
                $" --session {sessionId}";
            return new RecoveryPlan(options.RecoveryHostPath, scriptPath, scriptHash, hostHash, arguments,
                UpdateMarkerStore.PathFor(options), readyPath, errorPath);
        }

        public static bool TryStart(UpdateOptions options, UpdateMarker marker, int installerPid, int sessionId,
            out string? detail)
        {
            var result = Start(options, marker, installerPid, sessionId);
            detail = result.Detail;
            return result.Ok;
        }

        internal static bool TryStart(UpdateOptions options, UpdateMarker marker, int installerPid, int sessionId,
            out string? detail, bool hardenDirectory)
        {
            var result = Start(options, marker, installerPid, sessionId, hardenDirectory);
            detail = result.Detail;
            return result.Ok;
        }

        public static RecoveryStartResult Start(UpdateOptions options, UpdateMarker marker, int installerPid,
            int sessionId) => Start(options, marker, installerPid, sessionId, hardenDirectory: true);

        /// <summary>
        /// Launches recovery and waits for a validated recovery.ready. Only then may the
        /// GUI close. Preparation errors, denied access, missing PID, a broken wait handle
        /// and a readiness timeout are reported as distinct codes and texts.
        /// </summary>
        internal static RecoveryStartResult Start(UpdateOptions options, UpdateMarker marker, int installerPid,
            int sessionId, bool hardenDirectory)
        {
            RecoveryPlan plan;
            try
            {
                plan = CreatePlan(options, marker, installerPid, sessionId, hardenDirectory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException or UpdateFailure or
                CryptographicException)
            {
                Cleanup(options, marker);
                return new RecoveryStartResult(false, "UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                    error.Message);
            }

            try
            {
                DeleteIfPresent(plan.ReadyPath);
                DeleteIfPresent(plan.ErrorPath);
                DeleteStaleReadiness(Path.GetDirectoryName(plan.ReadyPath)!, plan);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Cleanup(options, marker);
                return new RecoveryStartResult(false, "UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                    "stale recovery files cannot be removed: " + error.Message);
            }

            Process? process = null;
            var readiness = new Stopwatch();
            try
            {
                var startInfo = CreateStartInfo(plan);
                UpdateLog.Info($"recovery launching installer={installerPid} ready_timeout_ms={options.RecoveryReadyTimeout.TotalMilliseconds:0}");
                readiness.Start();
                process = ProcessStartOverride != null ? ProcessStartOverride(startInfo) : Process.Start(startInfo);
                if (process is null)
                {
                    Cleanup(options, marker);
                    return new RecoveryStartResult(false, "UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                        "recovery process did not start");
                }

                var launchElapsedMs = readiness.ElapsedMilliseconds;
                while (readiness.Elapsed < options.RecoveryReadyTimeout)
                {
                    if (File.Exists(plan.ErrorPath))
                    {
                        var error = ReadError(plan.ErrorPath);
                        return FailureFor(options, marker, error.Code, error.Message, process);
                    }
                    if (File.Exists(plan.ReadyPath))
                    {
                        var ready = ReadReady(plan.ReadyPath);
                        if (ready == null || !ready.WaitOk || ready.InstallerPid != installerPid ||
                            ready.RecoveryPid != process.Id)
                        {
                            return FailureFor(options, marker, "prepare",
                                "recovery.ready does not match the requested installer process", process);
                        }
                        // A1.5: readiness is not enough; confirm the host is still alive
                        // shortly after writing the file. A crash immediately after
                        // readiness must not leave the installation without recovery.
                        Thread.Sleep(250);
                        if (process.HasExited)
                        {
                            var completed = UpdateMarkerStore.Read(options)?.RecoveryComplete == true;
                            if (!completed)
                                return FailureFor(options, marker, "prepare",
                                    "recovery host died immediately after readiness", process);
                        }
                        if (readiness.Elapsed >= options.RecoveryReadyTimeout) break;
                        UpdateLog.Info($"recovery ready pid={process.Id} installer={installerPid} " +
                                       $"launch_ms={launchElapsedMs} ready_ms={readiness.ElapsedMilliseconds} " +
                                       $"host={plan.HostPath} script={plan.ScriptPath} sha256={plan.ScriptSha256}");
                        var recoveryPid = process.Id;
                        process.Dispose();
                        return new RecoveryStartResult(true, "OK", string.Empty, null, recoveryPid);
                    }
                    if (process.HasExited)
                    {
                        if (File.Exists(plan.ErrorPath))
                        {
                            var error = ReadError(plan.ErrorPath);
                            return FailureFor(options, marker, error.Code, error.Message, process);
                        }
                        Cleanup(options, marker);
                        return new RecoveryStartResult(false, "UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                            $"recovery process exited before readiness (code {SafeExitCode(process)})");
                    }
                    Thread.Sleep(100);
                }
                var elapsedMs = readiness.ElapsedMilliseconds;
                UpdateLog.Warn($"recovery readiness timeout pid={process.Id} installer={installerPid} " +
                               $"launch_ms={launchElapsedMs} elapsed_ms={elapsedMs}");
                Kill(process);
                Cleanup(options, marker);
                return new RecoveryStartResult(false, "UPD_RECOVERY_READY_TIMEOUT",
                    UpdateTexts.RecoveryReadyTimeout, "recovery readiness was not validated in time");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException or CryptographicException)
            {
                Kill(process);
                Cleanup(options, marker);
                return new RecoveryStartResult(false, "UPD_RECOVERY_PREPARE", UpdateTexts.RecoveryPrepare,
                    error.Message);
            }
        }

        internal static string MapErrorCode(string? code) => code switch
        {
            "access_denied" => "UPD_RECOVERY_ACCESS",
            "pid_missing" => "UPD_RECOVERY_PID",
            "wait_failed" => "UPD_RECOVERY_WAIT",
            "timeout" => "UPD_RECOVERY_READY_TIMEOUT",
            _ => "UPD_RECOVERY_PREPARE"
        };

        internal static string UserTextFor(string code) => code switch
        {
            "UPD_RECOVERY_ACCESS" => UpdateTexts.RecoveryAccess,
            "UPD_RECOVERY_PID" => UpdateTexts.RecoveryPid,
            "UPD_RECOVERY_WAIT" => UpdateTexts.RecoveryWait,
            "UPD_RECOVERY_READY_TIMEOUT" => UpdateTexts.RecoveryReadyTimeout,
            _ => UpdateTexts.RecoveryPrepare
        };

        private static RecoveryStartResult FailureFor(UpdateOptions options, UpdateMarker marker,
            string? errorCode, string? detail, Process? process)
        {
            var wireCode = MapErrorCode(errorCode);
            Kill(process);
            Cleanup(options, marker);
            return new RecoveryStartResult(false, wireCode, UserTextFor(wireCode),
                string.IsNullOrEmpty(detail) ? errorCode : detail);
        }

        /// <summary>
        /// R4/R5: the recovery host is Windows PowerShell 5.1. A parent launched from
        /// PowerShell 7 can leak the PS7 PSModulePath into the child, making Windows
        /// PowerShell fail to autoload Get-FileHash. Pin the 5.1 system module paths and
        /// never pass user/PS7 module paths to this security-sensitive child.
        /// </summary>
        internal static ProcessStartInfo CreateStartInfo(RecoveryPlan plan)
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var modulePath = string.Join(Path.PathSeparator, new[]
            {
                Path.Combine(system, "WindowsPowerShell", "v1.0", "Modules"),
                Path.Combine(programFiles, "WindowsPowerShell", "Modules")
            });
            var info = new ProcessStartInfo
            {
                FileName = plan.HostPath,
                Arguments = plan.Arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(plan.ScriptPath)!
            };
            foreach (var key in info.Environment.Keys.ToArray())
            {
                if (key.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "PSExecutionPolicyPreference", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "__PSLockDownPolicy", StringComparison.OrdinalIgnoreCase))
                    info.Environment.Remove(key);
            }
            info.Environment["PSModulePath"] = modulePath;
            return info;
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

        private static void Kill(Process? process)
        {
            if (process == null) return;
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                UpdateLog.Warn("recovery termination failed: " + error.Message);
            }
            finally
            {
                process.Dispose();
            }
        }

        private static int? SafeExitCode(Process process)
        {
            try { return process.ExitCode; } catch { return null; }
        }

        private static void DeleteIfPresent(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        /// <summary>A1.4: readiness is unique per attempt; stale attempt files are removed.</summary>
        private static void DeleteStaleReadiness(string directory, RecoveryPlan plan)
        {
            foreach (var file in Directory.GetFiles(directory, "recovery-*.ready"))
                if (!string.Equals(file, plan.ReadyPath, StringComparison.OrdinalIgnoreCase)) File.Delete(file);
            foreach (var file in Directory.GetFiles(directory, "recovery-*.error"))
                if (!string.Equals(file, plan.ErrorPath, StringComparison.OrdinalIgnoreCase)) File.Delete(file);
            DeleteIfPresent(Path.Combine(directory, ReadyFileName));
            DeleteIfPresent(Path.Combine(directory, ErrorFileName));
        }

        /// <summary>A1.3/A7: recovery file, readiness files and an empty recovery directory
        /// are removed when the installation is cancelled.</summary>
        public static void Cleanup(UpdateOptions options, UpdateMarker? marker)
        {
            try
            {
                if (marker?.RecoveryPid is { } recoveryPid)
                {
                    try
                    {
                        using var process = Process.GetProcessById(recoveryPid);
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                        System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // The recovery process already exited or is not accessible.
                    }
                }
                var script = marker?.RecoveryPath;
                if (string.IsNullOrEmpty(script)) return;
                var directory = Path.GetDirectoryName(script)!;
                DeleteIfPresent(script);
                foreach (var pattern in new[] { "recovery-*.ready", "recovery-*.error", ReadyFileName, ErrorFileName })
                    foreach (var file in Directory.GetFiles(directory, pattern)) File.Delete(file);
                if (Directory.Exists(directory) && Directory.GetFileSystemEntries(directory).Length == 0)
                    Directory.Delete(directory, recursive: false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("recovery cleanup failed: " + error.Message);
            }
        }

        private static ReadyDocument? ReadReady(string path)
        {
            try
            {
                return JsonSerializer.Deserialize<ReadyDocument>(File.ReadAllBytes(path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UpdateLog.Warn("recovery.ready is unreadable: " + error.Message);
                return null;
            }
        }

        private static ErrorDocument ReadError(string path)
        {
            try
            {
                return JsonSerializer.Deserialize<ErrorDocument>(File.ReadAllBytes(path)) ??
                       new ErrorDocument { Code = "prepare", Message = "recovery.error is empty" };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return new ErrorDocument { Code = "prepare", Message = error.Message };
            }
        }

        private sealed class ReadyDocument
        {
            [JsonPropertyName("recovery_pid")] public int RecoveryPid { get; set; }
            [JsonPropertyName("installer_pid")] public int InstallerPid { get; set; }
            [JsonPropertyName("wait_ok")] public bool WaitOk { get; set; }
            [JsonPropertyName("already_exited")] public bool AlreadyExited { get; set; }
        }

        private sealed class ErrorDocument
        {
            [JsonPropertyName("code")] public string? Code { get; set; }
            [JsonPropertyName("message")] public string? Message { get; set; }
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
        /// validates the msiexec PID and a working wait handle first, writes recovery.ready,
        /// waits up to 30 minutes, writes installer_exit_code/reboot_required/boot_time_utc,
        /// restores MigaClient only when it was running and the result is not 3010/1641,
        /// then brings the GUI back. recovery_complete is written only at the very end.
        /// </summary>
        public static string Script => """
$ErrorActionPreference = 'SilentlyContinue'
$installDir = $null
$markerPath = $null
$readyPath = $null
$errorPath = $null
$installerPid = 0
$session = -1
for ($i = 0; $i -lt $args.Count; $i++) {
  switch ($args[$i]) {
    '--install-dir' { $installDir = $args[$i + 1]; $i++ }
    '--marker' { $markerPath = $args[$i + 1]; $i++ }
    '--ready' { $readyPath = $args[$i + 1]; $i++ }
    '--error' { $errorPath = $args[$i + 1]; $i++ }
    '--installer-pid' { $installerPid = [int]$args[$i + 1]; $i++ }
    '--session' { $session = [int]$args[$i + 1]; $i++ }
  }
}
$logPath = Join-Path $env:ProgramData 'MIGA\updates\recovery.log'
function Write-Log([string]$text) {
  try { Add-Content -LiteralPath $logPath -Value ((Get-Date).ToString('o') + ' ' + $text) -ErrorAction SilentlyContinue } catch { }
}
function Save-Json([string]$path, $value) {
  try {
    $tmp = $path + '.tmp'
    $json = $value | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tmp -Destination $path -Force
    return $true
  } catch { return $false }
}
function Fail([string]$code, [string]$message) {
  Write-Log ('recovery: ' + $code + ': ' + $message)
  if ($errorPath) {
    $null = Save-Json $errorPath ([ordered]@{
      schema = 1
      code = $code
      message = $message
      recovery_pid = $PID
      installer_pid = $installerPid
      at = (Get-Date).ToUniversalTime().ToString('o')
    })
  }
  exit 10
}
function Save-Marker {
  try {
    $json = $marker | ConvertTo-Json -Depth 10
    $tmp = $markerPath + '.tmp'
    [IO.File]::WriteAllText($tmp, $json, [System.Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tmp -Destination $markerPath -Force
  } catch {
    try { [IO.File]::WriteAllText($markerPath + '.error', $_.Exception.ToString()) } catch { }
    Write-Log 'recovery: marker write failed'
  }
}
function Get-FileSha256([string]$path) {
  try {
    $stream = [IO.File]::OpenRead($path)
    try {
      $sha = [Security.Cryptography.SHA256]::Create()
      try { return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant() }
      finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
  } catch { return $null }
}
function Write-PendingServiceRename([string]$installRoot, [string]$serviceHash) {
  $result = [ordered]@{ written = $false; source = $null; error = $null }
  try {
    if (-not $installRoot -or -not $serviceHash) { $result.error = 'missing-input'; return [pscustomobject]$result }
    $expected = $serviceHash.ToLowerInvariant()
    $target = Join-Path $installRoot 'miga_client.exe'
    if (-not (Test-Path -LiteralPath $target)) { $result.error = 'target-missing'; return [pscustomobject]$result }
    if ((Get-FileSha256 $target) -eq $expected) { $result.error = 'already-target'; return [pscustomobject]$result }
    $candidates = @()
    $installLog = Join-Path $env:ProgramData ('MIGA\updates\install-' + [string]$marker.to + '.log')
    if (Test-Path -LiteralPath $installLog) {
      $line = Select-String -LiteralPath $installLog -Pattern '1902' -ErrorAction SilentlyContinue | Select-Object -Last 1
      if ($line) {
        $match = [regex]::Match($line.Line, '(TBM[0-9A-Fa-f]+\.tmp)')
        if ($match.Success) {
          $logged = Join-Path $installRoot $match.Groups[1].Value
          if (Test-Path -LiteralPath $logged) { $candidates += Get-Item -LiteralPath $logged }
        }
      }
    }
    if ($candidates.Count -eq 0) {
      $candidates = @(Get-ChildItem -LiteralPath $installRoot -Filter 'TBM*.tmp' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    }
    $source = $null
    foreach ($candidate in $candidates) {
      if ((Get-FileSha256 $candidate.FullName) -eq $expected) { $source = $candidate.FullName; break }
    }
    if (-not $source) { $result.error = 'tbm-hash-not-found'; return [pscustomobject]$result }
    $sourceEntry = '\??\' + $source
    $targetEntry = '\??\' + $target
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey(
      'SYSTEM\CurrentControlSet\Control\Session Manager', $true)
    if (-not $key) { $result.error = 'registry-open-failed'; return [pscustomobject]$result }
    try {
      $existing = @($key.GetValue('PendingFileRenameOperations', $null,
        [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames))
      $ops = New-Object System.Collections.Generic.List[string]
      foreach ($item in $existing) { [void]$ops.Add([string]$item) }
      for ($i = 0; $i + 1 -lt $ops.Count; $i += 2) {
        if ($ops[$i] -ieq $sourceEntry -and $ops[$i + 1] -ieq $targetEntry) {
          $result.written = $true
          $result.source = $source
          $result.error = 'already-scheduled'
          return [pscustomobject]$result
        }
      }
      [void]$ops.Add($targetEntry)
      [void]$ops.Add('')
      [void]$ops.Add($sourceEntry)
      [void]$ops.Add($targetEntry)
      $key.SetValue('PendingFileRenameOperations', [string[]]$ops.ToArray(),
        [Microsoft.Win32.RegistryValueKind]::MultiString)
      $result.written = $true
      $result.source = $source
      Write-Log ('recovery: pending rename written source=' + $source + ' target=' + $target)
    } finally { $key.Dispose() }
  } catch { $result.error = $_.Exception.Message }
  return [pscustomobject]$result
}
function Get-BootTickMs {
  $tick = [Environment]::TickCount
  if ($tick -lt 0) { return [int64]$tick + 4294967296 }
  return [int64]$tick
}
if (-not $installDir -or -not $markerPath -or -not $readyPath -or -not $errorPath -or $installerPid -le 0) {
  Fail 'prepare' 'invalid arguments'
}
if (-not (Test-Path -LiteralPath $markerPath)) { Fail 'prepare' 'marker is absent' }
$marker = $null
try { $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json } catch { }
if (-not $marker) { Fail 'prepare' 'marker is unreadable' }
$expected = [string]$marker.install_dir
if (-not $expected) { Fail 'prepare' 'install_dir is not pinned' }
if ([IO.Path]::GetFullPath($installDir).TrimEnd('\') -ne [IO.Path]::GetFullPath($expected).TrimEnd('\')) {
  Fail 'prepare' 'install dir differs from marker'
}
$probePath = [IO.Path]::GetFullPath($installDir)
while ($probePath) {
  $item = Get-Item -LiteralPath $probePath -ErrorAction SilentlyContinue
  if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { Fail 'prepare' 'install dir is a reparse point' }
  $parent = Split-Path -Parent $probePath
  if (-not $parent -or $parent -eq $probePath) { break }
  $probePath = $parent
}
$selfHash = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLower()
if ($marker.recovery_sha256 -and $selfHash -ne ([string]$marker.recovery_sha256).ToLower()) {
  Fail 'prepare' 'recovery script hash mismatch'
}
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
    public static IntPtr Open(int pid, out int error) {
        var handle = OpenProcess(Synchronize | QueryLimited, false, pid);
        error = handle == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        return handle;
    }
    public static uint Probe(IntPtr handle) { return WaitForSingleObject(handle, 0); }
    public static int Wait(IntPtr handle, int timeoutMs) {
        var result = WaitForSingleObject(handle, (uint)timeoutMs);
        if (result == 0) return 0;
        if (result == 258) return -2;
        return -1;
    }
    public static int ExitCode(IntPtr handle) {
        uint code;
        return GetExitCodeProcess(handle, out code) ? unchecked((int)code) : -1;
    }
    public static void Close(IntPtr handle) { CloseHandle(handle); }
}
'@ -ErrorAction Stop
} catch { Fail 'prepare' ('native helper unavailable: ' + $_.Exception.Message) }
$openError = 0
$handle = [MigaRecoveryNative]::Open($installerPid, [ref]$openError)
if ($handle -eq [IntPtr]::Zero) {
  if ($openError -eq 5) { Fail 'access_denied' 'OpenProcess access denied' }
  if ($openError -eq 87) { Fail 'pid_missing' 'installer process does not exist' }
  Fail 'wait_failed' ('OpenProcess failed ' + $openError)
}
$probe = [MigaRecoveryNative]::Probe($handle)
if ($probe -ne 0 -and $probe -ne 258) {
  [MigaRecoveryNative]::Close($handle)
  Fail 'wait_failed' ('WaitForSingleObject probe failed ' + $probe)
}
$alreadyExited = ($probe -eq 0)
$tickMs = Get-BootTickMs
$bootUtc = (Get-Date).ToUniversalTime().AddMilliseconds(-$tickMs)
$ready = [ordered]@{
  schema = 1
  recovery_pid = $PID
  installer_pid = $installerPid
  wait_ok = $true
  already_exited = $alreadyExited
  at = (Get-Date).ToUniversalTime().ToString('o')
}
if (-not (Save-Json $readyPath $ready)) {
  [MigaRecoveryNative]::Close($handle)
  Fail 'prepare' 'recovery.ready cannot be written'
}
Write-Log ('recovery: ready pid=' + $PID + ' installer=' + $installerPid + ' tick_ms=' + $tickMs)
$marker | Add-Member -NotePropertyName recovery_pid -NotePropertyValue $PID -Force
$marker | Add-Member -NotePropertyName recovery_complete -NotePropertyValue $false -Force
Save-Marker
$wait = [MigaRecoveryNative]::Wait($handle, 1800000)
if ($wait -eq -2) {
  [MigaRecoveryNative]::Close($handle)
  $marker | Add-Member -NotePropertyName recovery_pid -NotePropertyValue $PID -Force
  $marker | Add-Member -NotePropertyName installer_exit_code -NotePropertyValue $null -Force
  $marker | Add-Member -NotePropertyName reboot_required -NotePropertyValue $false -Force
  $marker | Add-Member -NotePropertyName boot_tick_ms -NotePropertyValue $tickMs -Force
  $marker | Add-Member -NotePropertyName boot_time_utc -NotePropertyValue ($bootUtc.ToString('o')) -Force
  $marker | Add-Member -NotePropertyName recovery_error -NotePropertyValue 'wait_timeout' -Force
  $marker | Add-Member -NotePropertyName recovery_complete -NotePropertyValue $false -Force
  Save-Marker
  exit 0
}
if ($wait -eq -1) {
  [MigaRecoveryNative]::Close($handle)
  $marker | Add-Member -NotePropertyName recovery_pid -NotePropertyValue $PID -Force
  $marker | Add-Member -NotePropertyName installer_exit_code -NotePropertyValue $null -Force
  $marker | Add-Member -NotePropertyName reboot_required -NotePropertyValue $false -Force
  $marker | Add-Member -NotePropertyName boot_tick_ms -NotePropertyValue $tickMs -Force
  $marker | Add-Member -NotePropertyName boot_time_utc -NotePropertyValue ($bootUtc.ToString('o')) -Force
  $marker | Add-Member -NotePropertyName recovery_error -NotePropertyValue 'wait_failed' -Force
  $marker | Add-Member -NotePropertyName recovery_complete -NotePropertyValue $false -Force
  Save-Marker
  exit 0
}
$code = [MigaRecoveryNative]::ExitCode($handle)
[MigaRecoveryNative]::Close($handle)
$reboot = ($code -eq 3010 -or $code -eq 1641)
Write-Log ('recovery: installer exit=' + $code + ' reboot=' + $reboot)
if ($reboot) {
  $pending = Write-PendingServiceRename $installDir ([string]$marker.service_sha256)
  # MSI finalization can remove a PFRO written immediately after msiexec exits.
  # Re-write after the transaction has settled and verify the value survives.
  if ($pending.written) {
    Start-Sleep 20
    $pending = Write-PendingServiceRename $installDir ([string]$marker.service_sha256)
  }
  $marker | Add-Member -NotePropertyName pending_rename_written -NotePropertyValue ([bool]$pending.written) -Force
  $marker | Add-Member -NotePropertyName pending_rename_source -NotePropertyValue $pending.source -Force
  $marker | Add-Member -NotePropertyName pending_rename_error -NotePropertyValue $pending.error -Force
  if (-not $pending.written) { Write-Log ('recovery: pending rename not written: ' + $pending.error) }
}
$marker | Add-Member -NotePropertyName recovery_pid -NotePropertyValue $PID -Force
$marker | Add-Member -NotePropertyName installer_exit_code -NotePropertyValue $code -Force
$marker | Add-Member -NotePropertyName reboot_required -NotePropertyValue $reboot -Force
$marker | Add-Member -NotePropertyName outcome -NotePropertyValue $(if ($reboot) { 'reboot-required' } else { 'success' }) -Force
$marker | Add-Member -NotePropertyName boot_tick_ms -NotePropertyValue $tickMs -Force
$marker | Add-Member -NotePropertyName boot_time_utc -NotePropertyValue ($bootUtc.ToString('o')) -Force
$marker | Add-Member -NotePropertyName recovery_error -NotePropertyValue $null -Force
Save-Marker
if ($marker.was_service_running -and -not $reboot) {
  $service = Get-Service -Name 'MigaClient' -ErrorAction SilentlyContinue
  if (-not $service) {
    $marker | Add-Member -NotePropertyName service_missing -NotePropertyValue $true -Force
    $marker | Add-Member -NotePropertyName service_start_error -NotePropertyValue 'service_missing' -Force
    Save-Marker
  } else {
    $deadline = (Get-Date).AddSeconds(60)
    $delay = 500
    $lastError = $null
    do {
      try { Start-Service -Name 'MigaClient' -ErrorAction Stop } catch { $lastError = $_ }
      $service = Get-Service -Name 'MigaClient' -ErrorAction SilentlyContinue
      if ($service -and $service.Status -eq 'Running') { break }
      Start-Sleep -Milliseconds $delay
      if ($delay -lt 2000) { $delay = $delay * 2 }
    } while ((Get-Date) -lt $deadline)
    if (-not $service -or $service.Status -ne 'Running') {
      $native = 0
      if ($lastError -and $lastError.Exception -and $lastError.Exception.InnerException) {
        $native = [int]$lastError.Exception.InnerException.NativeErrorCode
      }
      $reason = if ($native -eq 5) { 'access_denied' } elseif ($native -eq 1060 -or $native -eq 1072) { 'service_missing' } else { 'start_failed' }
      $marker | Add-Member -NotePropertyName service_start_error -NotePropertyValue $reason -Force
      if ($reason -eq 'service_missing') { $marker | Add-Member -NotePropertyName service_missing -NotePropertyValue $true -Force }
      Save-Marker
      Write-Log ('recovery: MigaClient start failed: ' + $reason)
    }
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
$marker | Add-Member -NotePropertyName recovery_complete -NotePropertyValue $true -Force
$marker | Add-Member -NotePropertyName recovery_result_at -NotePropertyValue ((Get-Date).ToUniversalTime().ToString('o')) -Force
Save-Marker
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
exit 0
""";
    }
}
