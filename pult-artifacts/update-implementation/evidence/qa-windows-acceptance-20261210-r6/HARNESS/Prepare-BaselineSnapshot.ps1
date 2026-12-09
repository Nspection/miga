param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$SnapshotName,
    [Parameter(Mandatory)][string]$ExpectedAppSha256,
    [Parameter(Mandatory)][string]$ExpectedServiceSha256,
    [Parameter(Mandatory)][string]$ExpectedProductCode,
    [string]$ExpectedVersion = '1.3.36',
    [string]$WorkRoot = 'D:\miga-dev\qa-final-20261209-r3\baseline-image',
    [string]$VmName = 'MIGA-QA-Acceptance-20261208'
)

$ErrorActionPreference = 'Stop'
$VBox = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
$GuestUser = 'pultqa'
$GuestPassword = 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n'
$root = $WorkRoot
New-Item -ItemType Directory -Force -Path $root | Out-Null
Remove-Item -LiteralPath (Join-Path $root 'install-result.json') -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath (Join-Path $root 'state-current.json') -Force -ErrorAction SilentlyContinue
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
function GuestRun([string]$Command, [int]$Timeout = 120000) {
    return VBox @('guestcontrol', $VmName, 'run', '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
        '--username', $GuestUser, '--password', $GuestPassword, '--wait-stdout', '--wait-stderr',
        '--timeout', "$Timeout", '--', '-NoProfile', '-Command', $Command) -AllowFailure
}
function GuestCopyTo([string]$Local, [string]$Guest) {
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $r = VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $Local, $Guest) -AllowFailure
        if ($r.exit -eq 0) { return }
        Log "copyto attempt $attempt failed"
        Start-Sleep 5
    }
    throw "copyto failed: $Local -> $Guest"
}
function GuestCopyFrom([string]$Guest, [string]$Local) {
    $r = VBox @('guestcontrol', $VmName, 'copyfrom', '--username', $GuestUser, '--password', $GuestPassword, $Guest, $Local) -AllowFailure
    return $r.exit -eq 0
}
function Wait-Guest([int]$Minutes = 8) {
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
    $exists = $false; $hash = $null
    try { $exists = Test-Path $p; if ($exists) { $hash = (Get-FileHash $p -Algorithm SHA256).Hash.ToLowerInvariant() } } catch { $hash = 'unreadable' }
    [ordered]@{ name = $_; exists = $exists; sha256 = $hash }
})
[ordered]@{
    arp = $arp
    service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start = "$($svc.StartType)" } } else { $null }
    files = $files
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-current.json' -Encoding UTF8
'@
    $probeLocal = Join-Path $root 'state-probe.ps1'
    [IO.File]::WriteAllText($probeLocal, $probe, [Text.UTF8Encoding]::new($false))
    GuestCopyTo $probeLocal 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-probe.ps1'
    GuestRun 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-probe.ps1' 180000 | Out-Null
    $stateLocal = Join-Path $root 'state-current.json'
    if (-not (GuestCopyFrom 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-current.json' $stateLocal)) { return $null }
    return (Get-Content -LiteralPath $stateLocal -Raw | ConvertFrom-Json)
}
function GuestFileHash([string]$Path) {
    $tmp = Join-Path $root 'hash-probe.json'
    $script = @"
`$p='$Path'
`$h=if (Test-Path `$p) { (Get-FileHash `$p -Algorithm SHA256).Hash.ToLowerInvariant() } else { 'missing' }
@{ hash = `$h } | ConvertTo-Json | Set-Content -LiteralPath 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\hash.json' -Encoding UTF8
"@
    [IO.File]::WriteAllText((Join-Path $root 'hash-probe.ps1'), $script, [Text.UTF8Encoding]::new($false))
    GuestCopyTo (Join-Path $root 'hash-probe.ps1') 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\hash-probe.ps1'
    GuestRun 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\hash-probe.ps1' 90000 | Out-Null
    if (-not (GuestCopyFrom 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\hash.json' $tmp)) { return 'missing' }
    return (Get-Content -LiteralPath $tmp -Raw | ConvertFrom-Json).hash
}
function Stop-Miga {
    GuestRun '& { Get-Process MIGA -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue; Stop-Service MigaClient -Force -ErrorAction SilentlyContinue; Stop-Service WinDivert -Force -ErrorAction SilentlyContinue; Start-Sleep 3 }' 120000 | Out-Null
}
function Restart-Guest {
    Log 'reboot guest'
    GuestRun '& shutdown.exe /r /t 0 /f' 30000 | Out-Null
    $deadline = (Get-Date).AddMinutes(4)
    do {
        Start-Sleep 5
        $state = (& $VBox showvminfo $VmName --machinereadable | Select-String '^VMState=') -replace '^VMState="|"$', ''
    } while ($state -ne 'running' -and (Get-Date) -lt $deadline)
    Start-Sleep 30
    Wait-Guest
}

# 1. Restore the original 913B snapshot and boot.
$state = (& $VBox showvminfo $VmName --machinereadable | Select-String '^VMState=') -replace '^VMState="|"$', ''
Log "VM state before: $state"
if ($state -eq 'running') { VBox @('controlvm', $VmName, 'poweroff') | Out-Null }
Start-Sleep 5
VBox @('snapshot', $VmName, 'restore', 'QA-1.3.36-final-913B-share') | Out-Null
VBox @('startvm', $VmName, '--type', 'headless') | Out-Null
Start-Sleep 35
Wait-Guest

# 2. Stop the running product, then install the new baseline.
$guestDir = 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline'
$mk = VBox @('guestcontrol', $VmName, 'mkdir', '--username', $GuestUser, '--password', $GuestPassword, '--parents', $guestDir) -AllowFailure
if ($mk.exit -ne 0) { throw "guest mkdir failed: $($mk.exit)" }
GuestCopyTo $MsiPath (Join-Path $guestDir 'MIGA-1.3.36-x64.msi')
Stop-Miga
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
[IO.File]::WriteAllText((Join-Path $root 'stage0-run.ps1'), $bootstrap, [Text.UTF8Encoding]::new($false))
$stage0Cmd = '@echo off' + "`r`n" +
    'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1" > "C:\Users\pultqa\AppData\Local\Temp\stage0-run.log" 2>&1' + "`r`n"
[IO.File]::WriteAllText((Join-Path $root 'stage0-run.cmd'), $stage0Cmd, [Text.UTF8Encoding]::new($false))
GuestCopyTo (Join-Path $root 'stage0-run.ps1') 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1'
GuestCopyTo (Join-Path $root 'stage0-run.cmd') 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.cmd'
$run = GuestRun '& schtasks.exe /run /tn MIGAStage0Runner' 120000
if ($run.exit -ne 0) { throw "legacy elevated bootstrap task failed: $($run.exit)" }
$resultLocal = Join-Path $root 'install-result.json'
$deadline = (Get-Date).AddMinutes(12)
do {
    Start-Sleep 5
    GuestCopyFrom (Join-Path $guestDir 'install-result.json') $resultLocal | Out-Null
} while (-not (Test-Path $resultLocal) -and (Get-Date) -lt $deadline)
if (-not (Test-Path $resultLocal)) { throw 'baseline install result missing' }
$installResult = Get-Content -LiteralPath $resultLocal -Raw | ConvertFrom-Json
Log ("baseline install exit=" + $installResult.exit_code)
GuestCopyFrom (Join-Path $guestDir 'install.log') (Join-Path $root 'install.log') | Out-Null

# 3. The installer may schedule file replacement for the next boot (3010): reboot and verify
# the installed payload really matches the new baseline MSI before taking the snapshot.
Restart-Guest
$state = GuestState
$state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $root 'state-after-reboot.json') -Encoding UTF8
$appHash = $ExpectedAppSha256.ToLowerInvariant()
$serviceHash = $ExpectedServiceSha256.ToLowerInvariant()
$app = @($state.files | Where-Object name -eq 'MIGA.exe')[0].sha256
$service = @($state.files | Where-Object name -eq 'miga_client.exe')[0].sha256
$product = @($state.arp | Select-Object -First 1).PSChildName
Log ("after reboot: version=" + @($state.arp | Select-Object -First 1).DisplayVersion + " product=" + $product + " app=" + $app + " service=" + $service + " svc=" + $state.service.status)
if ($app -ne $appHash) { throw "baseline app hash mismatch: $app (expected $appHash)" }
if ($service -ne $serviceHash) { throw "baseline service hash mismatch: $service (expected $serviceHash)" }
if ($product -ne $ExpectedProductCode) { throw "baseline ProductCode mismatch: $product (expected $ExpectedProductCode)" }
if ((@($state.arp | Select-Object -First 1).DisplayVersion) -ne $ExpectedVersion) { throw 'baseline version mismatch' }
if ($state.service.status -ne 'Running') { throw "baseline service is not Running: " + $state.service.status }

# 4. Clean shutdown, snapshot, start.
GuestRun '& shutdown.exe /s /t 0 /f' 30000 | Out-Null
$deadline = (Get-Date).AddMinutes(4)
do {
    Start-Sleep 3
    $state = (& $VBox showvminfo $VmName --machinereadable | Select-String '^VMState=') -replace '^VMState="|"$', ''
} while ($state -ne 'poweroff' -and (Get-Date) -lt $deadline)
if ($state -ne 'poweroff') { VBox @('controlvm', $VmName, 'poweroff') | Out-Null; Start-Sleep 5 }
VBox @('snapshot', $VmName, 'take', $SnapshotName, '--description', 'Fixed baseline 1.3.36 (updater UX/marker fixes), verified payload, service Running, writable QA share') | Out-Null
VBox @('startvm', $VmName, '--type', 'headless') | Out-Null
Start-Sleep 35
Wait-Guest
Log "snapshot ready: $SnapshotName"
exit 0
