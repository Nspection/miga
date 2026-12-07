[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Msi,
    [string]$ResultDirectory = (Join-Path $PSScriptRoot 'out'),
    [int]$NormalTimeoutSeconds = 180,
    [int]$TimeoutTimeoutSeconds = 240,
    [switch]$AllowHostRun
)
$ErrorActionPreference = 'Stop'
# Installing an MSI and running its custom actions is a runtime test. It is only
# allowed in a disposable Windows VM, never on the shared build host.
if (-not $AllowHostRun) {
    throw ('BLOCKED: MSI/CA runtime tests must run inside a disposable Windows VM. ' +
           'Copy the test MSI and this folder to the VM and run with -AllowHostRun there. ' +
           'The shared host is build-only (no install, no msiexec /i).')
}
New-Item -ItemType Directory -Path $ResultDirectory -Force | Out-Null
$msiFull = (Resolve-Path -LiteralPath $Msi).ProviderPath
$installDir = Join-Path $env:LOCALAPPDATA 'MIGA-UpdateCA-Test'
$relaunchMarker = Join-Path $installDir 'relaunched.json'

function Invoke-Msi {
    param([string]$Arguments, [int]$TimeoutSeconds)
    $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $Arguments -PassThru
    $exited = $process.WaitForExit($TimeoutSeconds * 1000)
    if (-not $exited) {
        try { $process.Kill() } catch { }
        return [ordered]@{ msi_pid = $process.Id; exited = $false; exit_code = $null }
    }
    return [ordered]@{ msi_pid = $process.Id; exited = $true; exit_code = $process.ExitCode }
}

function Get-ArpEntry {
    Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'MIGA UpdateCA Test' } |
        Select-Object DisplayName, DisplayVersion, PSChildName
}

function Remove-TestProduct {
    Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/x', ('"' + $msiFull + '"'), '/qn', '/norestart') -Wait
}

$results = [ordered]@{ started_at = (Get-Date).ToString('o'); msi = $msiFull; scenarios = @() }

# ---------- normal: GUI exists, CA signals, waits for exit, relaunches in session ----------
Remove-TestProduct | Out-Null
Remove-Item -LiteralPath $installDir -Recurse -Force -ErrorAction SilentlyContinue
$eventName = 'Global\MIGAUpdate-test-' + $PID + '-' + [guid]::NewGuid().ToString('N')
$ready = Join-Path $ResultDirectory 'gui-ready.json'
Remove-Item -LiteralPath $ready -Force -ErrorAction SilentlyContinue
$gui = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass',
    '-File', (Join-Path $PSScriptRoot 'FakeGui.ps1'), '-EventName', $eventName, '-ReadyPath', $ready) -PassThru -WindowStyle Hidden
$deadline = (Get-Date).AddSeconds(30)
while (-not (Test-Path -LiteralPath $ready) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
if (-not (Test-Path -LiteralPath $ready)) { throw 'Fake GUI did not create the handshake event.' }
$guiInfo = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json
$log = Join-Path $ResultDirectory 'normal-msi.log'
Remove-Item -LiteralPath $log -Force -ErrorAction SilentlyContinue
$arguments = '/i "' + $msiFull + '" /qb /norestart /l*v "' + $log + '"' +
    ' MIGA_WAIT_EVENT="' + $eventName + '"' +
    ' MIGA_WAIT_PID=' + $guiInfo.pid +
    ' MIGA_WAIT_START=' + $guiInfo.start +
    ' MIGA_RELAUNCH=1 MIGA_RELAUNCH_PATH="' + (Join-Path $installDir 'MIGA.exe') + '"'
$normal = Invoke-Msi -Arguments $arguments -TimeoutSeconds $NormalTimeoutSeconds
$gui.WaitForExit(15000) | Out-Null
$guiInfo = Get-Content -LiteralPath $ready -Raw | ConvertFrom-Json
$relaunched = if (Test-Path -LiteralPath $relaunchMarker) { Get-Content -LiteralPath $relaunchMarker -Raw | ConvertFrom-Json } else { $null }
$arp = @(Get-ArpEntry)
$normalResult = [ordered]@{
    scenario = 'normal'
    arg_line = $arguments
    event = $eventName
    event_signaled = $guiInfo.signaled
    gui_pid = $guiInfo.pid
    gui_session = $guiInfo.session
    msi_pid = $normal.msi_pid
    msi_exited = $normal.exited
    exit_code = $normal.exit_code
    log_bytes = if (Test-Path -LiteralPath $log) { (Get-Item -LiteralPath $log).Length } else { 0 }
    install_dir_created = Test-Path -LiteralPath (Join-Path $installDir 'MIGA.exe')
    relaunched = $null -ne $relaunched
    relaunch = $relaunched
    arp = $arp
    expected_session = (Get-Process -Id $PID).SessionId
}
$results.scenarios += $normalResult
Remove-TestProduct | Out-Null
Remove-Item -LiteralPath $relaunchMarker -Force -ErrorAction SilentlyContinue

# ---------- timeout: GUI does not exit, UpdateWaitForGui must fail with 1603 ----------
$eventName2 = 'Global\MIGAUpdate-test-' + $PID + '-' + [guid]::NewGuid().ToString('N')
$event = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $eventName2)
$dummy = Start-Process -FilePath 'powershell.exe' -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 300') -PassThru -WindowStyle Hidden
$log2 = Join-Path $ResultDirectory 'timeout-msi.log'
Remove-Item -LiteralPath $log2 -Force -ErrorAction SilentlyContinue
$arguments2 = '/i "' + $msiFull + '" /qb /norestart /l*v "' + $log2 + '"' +
    ' MIGA_WAIT_EVENT="' + $eventName2 + '"' +
    ' MIGA_WAIT_PID=' + $dummy.Id +
    ' MIGA_RELAUNCH=1 MIGA_RELAUNCH_PATH="' + (Join-Path $installDir 'MIGA.exe') + '"'
$timeout = Invoke-Msi -Arguments $arguments2 -TimeoutSeconds $TimeoutTimeoutSeconds
try { $dummy.Kill() } catch { }
$event.Dispose()
$results.scenarios += [ordered]@{
    scenario = 'timeout'
    arg_line = $arguments2
    event = $eventName2
    dummy_pid = $dummy.Id
    msi_pid = $timeout.msi_pid
    msi_exited = $timeout.exited
    exit_code = $timeout.exit_code
    log_bytes = if (Test-Path -LiteralPath $log2) { (Get-Item -LiteralPath $log2).Length } else { 0 }
    install_dir_created = Test-Path -LiteralPath (Join-Path $installDir 'MIGA.exe')
    arp = @(Get-ArpEntry)
}
$results.finished_at = (Get-Date).ToString('o')
$resultPath = Join-Path $ResultDirectory 'update-ca-result.json'
$results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $resultPath -Encoding UTF8
Write-Output $resultPath
$failed = $false
if ($null -eq $normalResult.exit_code -or $normalResult.exit_code -ne 0) { Write-Warning "normal exit=$($normalResult.exit_code)"; $failed = $true }
if (-not $normalResult.event_signaled) { Write-Warning 'normal: event was not signaled'; $failed = $true }
if (-not $normalResult.install_dir_created) { Write-Warning 'normal: install dir missing'; $failed = $true }
if (-not $normalResult.relaunched) { Write-Warning 'normal: GUI was not relaunched'; $failed = $true }
if ($normalResult.relaunch -and $normalResult.relaunch.session -ne $normalResult.expected_session) {
    Write-Warning "normal: relaunched in session $($normalResult.relaunch.session), expected $($normalResult.expected_session)"; $failed = $true
}
$timeoutResult = $results.scenarios[1]
if ($null -eq $timeoutResult.exit_code -or $timeoutResult.exit_code -ne 1603) { Write-Warning "timeout exit=$($timeoutResult.exit_code)"; $failed = $true }
if ($timeoutResult.install_dir_created) { Write-Warning 'timeout: install dir was created'; $failed = $true }
if ($failed) { exit 1 }
exit 0
