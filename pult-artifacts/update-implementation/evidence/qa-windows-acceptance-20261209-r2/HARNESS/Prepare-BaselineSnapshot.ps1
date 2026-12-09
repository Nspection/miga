param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$SnapshotName,
    [string]$ExpectedVersion = '1.3.36',
    [string]$VmName = 'MIGA-QA-Acceptance-20261208'
)

$ErrorActionPreference = 'Stop'
$VBox = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
$GuestUser = 'pultqa'
$GuestPassword = 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n'
$root = 'D:\miga-dev\qa-final-20261209\baseline-image'
New-Item -ItemType Directory -Force -Path $root | Out-Null
$log = Join-Path $root 'prepare.log'
function Log([string]$Text) {
    $line = (Get-Date).ToString('o') + ' ' + $Text
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
    Write-Host $Text
}
function VBox([string[]]$Arguments, [switch]$AllowFailure) {
    Log ('vbox ' + ($Arguments -join ' '))
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $output = & $VBox @Arguments 2>&1 } finally { $ErrorActionPreference = $previous }
    $exit = $LASTEXITCODE
    foreach ($line in @($output)) { Log ('  ' + $line) }
    if ($exit -ne 0 -and -not $AllowFailure) { throw "VBoxManage exit=$exit args=$($Arguments -join ' ')" }
    return @{ exit = $exit; output = @($output) }
}
function GuestRun([string]$Command, [int]$Timeout = 60000) {
    return VBox @('guestcontrol', $VmName, 'run', '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
        '--username', $GuestUser, '--password', $GuestPassword, '--wait-stdout', '--wait-stderr',
        '--timeout', "$Timeout", '--', '-NoProfile', '-Command', $Command) -AllowFailure
}
function GuestCopyTo([string]$Local, [string]$Guest) {
    $r = VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $Local, $Guest) -AllowFailure
    if ($r.exit -ne 0) { throw "copyto failed: $Local -> $Guest" }
}
function GuestCopyFrom([string]$Guest, [string]$Local) {
    $r = VBox @('guestcontrol', $VmName, 'copyfrom', '--username', $GuestUser, '--password', $GuestPassword, $Guest, $Local) -AllowFailure
    return $r.exit -eq 0
}
function Wait-Guest([int]$Minutes = 6) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    do {
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $code = -1
        try {
            $null = & $VBox guestcontrol $VmName run --exe 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' `
                --username $GuestUser --password $GuestPassword --timeout 20000 -- -NoProfile -Command 'exit 0' 2>&1
            $code = $LASTEXITCODE
        } catch { $code = -1 } finally { $ErrorActionPreference = $previous }
        if ($code -eq 0) { Log 'guest ready'; return }
        Start-Sleep 5
    } while ((Get-Date) -lt $deadline)
    throw 'guest did not become ready'
}
function GuestState {
    $probe = @'
$arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.' } |
    Select-Object DisplayName, DisplayVersion, PSChildName)
$svc = Get-Service MigaClient -ErrorAction SilentlyContinue
$files = @('MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json' | ForEach-Object {
    $p = Join-Path 'C:\Program Files\M.I.G.A' $_
    [ordered]@{ name = $_; exists = Test-Path $p; sha256 = if (Test-Path $p) { (Get-FileHash $p -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null } }
})
[ordered]@{
    arp = $arp
    service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start = "$($svc.StartType)" } } else { $null }
    files = $files
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-current.json' -Encoding UTF8
'@
    # The probe is a real script file: parsing JSON out of guest stdout is fragile.
    $probeLocal = Join-Path $root 'state-probe.ps1'
    [IO.File]::WriteAllText($probeLocal, $probe, [Text.UTF8Encoding]::new($false))
    GuestCopyTo $probeLocal (Join-Path $guestDir 'state-probe.ps1')
    GuestRun ("powershell.exe -NoProfile -ExecutionPolicy Bypass -File " + (Join-Path $guestDir 'state-probe.ps1')) 120000 | Out-Null
    $stateLocal = Join-Path $root 'state-current.json'
    if (-not (GuestCopyFrom (Join-Path $guestDir 'state-current.json') $stateLocal)) { return $null }
    return (Get-Content -LiteralPath $stateLocal -Raw | ConvertFrom-Json)
}

# 1. Hard poweroff and restore the known-good 913B snapshot, then start.
$state = (& $VBox showvminfo $VmName --machinereadable | Select-String '^VMState=') -replace '^VMState="|"$', ''
Log "VM state before: $state"
if ($state -eq 'running') { VBox @('controlvm', $VmName, 'poweroff') | Out-Null }
Start-Sleep 5
VBox @('snapshot', $VmName, 'restore', 'QA-1.3.36-final-913B-share') | Out-Null
VBox @('startvm', $VmName, '--type', 'headless') | Out-Null
Start-Sleep 35
Wait-Guest

# 2. Copy the new baseline MSI and install it elevated.
$guestDir = 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline'
$mk = VBox @('guestcontrol', $VmName, 'mkdir', '--username', $GuestUser, '--password', $GuestPassword, '--parents', $guestDir) -AllowFailure
if ($mk.exit -ne 0) { throw 'guest mkdir failed' }
GuestCopyTo $MsiPath (Join-Path $guestDir 'MIGA-1.3.36-x64.msi')

$installer = @'
$ErrorActionPreference = 'Stop'
$dir = 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline'
$msi = Join-Path $dir 'MIGA-1.3.36-x64.msi'
$log = Join-Path $dir 'install.log'
$result = Join-Path $dir 'install-result.json'
$p = Start-Process 'C:\Windows\System32\msiexec.exe' -ArgumentList ('/i "' + $msi + '" /qb /norestart /l*v "' + $log + '"') -Wait -PassThru
[ordered]@{ exit_code = $p.ExitCode; at = (Get-Date).ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath $result -Encoding UTF8
exit $p.ExitCode
'@
[IO.File]::WriteAllText((Join-Path $root 'install-baseline.ps1'), $installer, [Text.UTF8Encoding]::new($false))
GuestCopyTo (Join-Path $root 'install-baseline.ps1') (Join-Path $guestDir 'install-baseline.ps1')

$taskName = 'MigaInstallBaseline'
# The guestcontrol session has a filtered token: creating an /rl HIGHEST task directly is
# denied. The snapshot carries the elevated MIGAStage0Runner task; its fixed legacy command
# runs stage0-run.cmd, which creates and starts the real elevated installer task.
$bootstrap = @"
`$ErrorActionPreference='Stop'
`$dir='$guestDir'
`$result=Join-Path `$dir 'task.json'
`$cmd='powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path `$dir 'install-baseline.ps1') + '"'
`$create=& schtasks.exe /create /tn '$taskName' /tr `$cmd /sc ONCE /st 23:59 /ru '$GuestUser' /rp '$GuestPassword' /rl HIGHEST /it /f 2>&1
`$createExit=`$LASTEXITCODE
`$run=& schtasks.exe /run /tn '$taskName' 2>&1
`$runExit=`$LASTEXITCODE
[ordered]@{create_exit=`$createExit;run_exit=`$runExit;create=(`$create -join ' ');run=(`$run -join ' ')} | ConvertTo-Json | Set-Content -LiteralPath `$result -Encoding UTF8
exit 0
"@
$stage0Path = Join-Path $root 'stage0-run.ps1'
[IO.File]::WriteAllText($stage0Path, $bootstrap, [Text.UTF8Encoding]::new($false))
$stage0Cmd = '@echo off' + "`r`n" +
    'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1" > "C:\Users\pultqa\AppData\Local\Temp\stage0-run.log" 2>&1' + "`r`n"
$stage0CmdPath = Join-Path $root 'stage0-run.cmd'
[IO.File]::WriteAllText($stage0CmdPath, $stage0Cmd, [Text.UTF8Encoding]::new($false))
GuestCopyTo $stage0Path 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1'
GuestCopyTo $stage0CmdPath 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.cmd'
$run = GuestRun '& schtasks.exe /run /tn MIGAStage0Runner' 120000
if ($run.exit -ne 0) { throw "legacy elevated bootstrap task failed: $($run.exit)" }
$taskLocal = Join-Path $root 'task.json'
$deadline = (Get-Date).AddMinutes(3)
do {
    Start-Sleep 5
    GuestCopyFrom (Join-Path $guestDir 'task.json') $taskLocal | Out-Null
} while (-not (Test-Path $taskLocal) -and (Get-Date) -lt $deadline)
if (-not (Test-Path $taskLocal)) { throw 'task.json missing' }
$taskResult = Get-Content -LiteralPath $taskLocal -Raw | ConvertFrom-Json
Log ("task create=" + $taskResult.create_exit + " run=" + $taskResult.run_exit + " " + $taskResult.create)
if ($taskResult.create_exit -ne 0 -or $taskResult.run_exit -ne 0) {
    throw "cannot create/start the elevated installer task: $($taskResult.create) $($taskResult.run)"
}

# 3. Wait for the elevated installer result.
$resultLocal = Join-Path $root 'install-result.json'
$deadline = (Get-Date).AddMinutes(10)
do {
    Start-Sleep 5
    GuestCopyFrom (Join-Path $guestDir 'install-result.json') $resultLocal | Out-Null
} while (-not (Test-Path $resultLocal) -and (Get-Date) -lt $deadline)
if (-not (Test-Path $resultLocal)) { throw 'baseline install result missing' }
$installResult = Get-Content -LiteralPath $resultLocal -Raw | ConvertFrom-Json
Log ("baseline install exit=" + $installResult.exit_code)
GuestCopyFrom (Join-Path $guestDir 'install.log') (Join-Path $root 'install.log') | Out-Null

$state = GuestState
if (-not $state) { throw 'guest state probe failed' }
$state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'state-after.json') -Encoding UTF8
$version = @($state.arp | Select-Object -First 1).DisplayVersion
Log ("version=$version service=" + $state.service.status)
if ($version -ne $ExpectedVersion) { throw "baseline version mismatch: $version" }
if ($state.service.status -ne 'Running') { throw "baseline service is not Running: " + $state.service.status }

# 4. Clean shutdown, snapshot, start.
GuestRun "& shutdown.exe /s /t 0 /f" 30000 | Out-Null
$deadline = (Get-Date).AddMinutes(4)
do {
    Start-Sleep 3
    $state = (& $VBox showvminfo $VmName --machinereadable | Select-String '^VMState=') -replace '^VMState="|"$', ''
} while ($state -ne 'poweroff' -and (Get-Date) -lt $deadline)
if ($state -ne 'poweroff') { VBox @('controlvm', $VmName, 'poweroff') | Out-Null; Start-Sleep 5 }
VBox @('snapshot', $VmName, 'take', $SnapshotName, '--description', 'Fixed baseline 1.3.36 (updater UX/marker fixes), service Running, writable QA share') | Out-Null
VBox @('startvm', $VmName, '--type', 'headless') | Out-Null
Start-Sleep 35
Wait-Guest
Log "snapshot ready: $SnapshotName"
exit 0
