param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$SnapshotName,
    [Parameter(Mandatory)][string]$ExpectedAppSha256,
    [Parameter(Mandatory)][string]$ExpectedServiceSha256,
    [Parameter(Mandatory)][string]$ExpectedProductCode,
    [string]$VmName = 'MIGA-QA-Acceptance-20261208'
)

$ErrorActionPreference = 'Stop'
$VBox = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
$GuestUser = 'pultqa'
$GuestPassword = 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n'
$shareHost = 'D:\miga-dev\Build\qa-vm-share'
$root = 'D:\miga-dev\qa-final-20261209-r3\baseline-image2'
New-Item -ItemType Directory -Force -Path $root, (Join-Path $shareHost 'packages') | Out-Null
$log = Join-Path $root 'prepare.log'
function Log([string]$Text) {
    Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o') + ' ' + $Text) -Encoding UTF8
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
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $r = VBox @('guestcontrol', $VmName, 'run', '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
            '--username', $GuestUser, '--password', $GuestPassword, '--wait-stdout', '--wait-stderr',
            '--timeout', "$Timeout", '--', '-NoProfile', '-Command', $Command) -AllowFailure
        if ($r.exit -eq 0) { return $r }
        Log "guest command attempt $attempt failed"
        Start-Sleep 5
    }
    throw "guest command failed: $Command"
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

# 1. Put the baseline package on the shared folder (fast host-side copy; no guest transfer).
$shareMsi = Join-Path (Join-Path $shareHost 'packages') 'MIGA-1.3.36-x64.msi'
Copy-Item -LiteralPath $MsiPath -Destination $shareMsi -Force
Log "shared package: $shareMsi"

# 2. Elevated bootstrap: stop the product, install from the share, write the result to the share.
$bootstrap = @'
$ErrorActionPreference = 'Stop'
$share = '\\VBOXSVR\MigaQAOut'
$msi = 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\MIGA-1.3.36-x64.msi'
$log = 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\install.log'
New-Item -ItemType Directory -Force -Path 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline' | Out-Null
try { Get-Process MIGA -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue } catch { }
try { Stop-Service MigaClient -Force -ErrorAction Stop } catch { }
try { Stop-Service WinDivert -Force -ErrorAction Stop } catch { }
Start-Sleep 3
$p = Start-Process 'C:\Windows\System32\msiexec.exe' -ArgumentList ('/i "' + $msi + '" /qb /norestart /l*v "' + $log + '"') -Wait -PassThru
[ordered]@{ exit = $p.ExitCode; at = (Get-Date).ToString('o') } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $share 'baseline-result.json') -Encoding UTF8
exit 0
'@
$stage0 = Join-Path $root 'stage0-run.ps1'
[IO.File]::WriteAllText($stage0, $bootstrap, [Text.UTF8Encoding]::new($false))
$stage0Cmd = '@echo off' + "`r`n" +
    'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1" > "C:\Users\pultqa\AppData\Local\Temp\stage0-run.log" 2>&1' + "`r`n"
$stage0CmdPath = Join-Path $root 'stage0-run.cmd'
[IO.File]::WriteAllText($stage0CmdPath, $stage0Cmd, [Text.UTF8Encoding]::new($false))
VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $stage0, 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1') | Out-Null
VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $stage0CmdPath, 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.cmd') | Out-Null
VBox @('guestcontrol', $VmName, 'mkdir', '--username', $GuestUser, '--password', $GuestPassword, '--parents', 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline') | Out-Null
VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $MsiPath, 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\MIGA-1.3.36-x64.msi') | Out-Null
Remove-Item -LiteralPath (Join-Path $shareHost 'baseline-result.json') -Force -ErrorAction SilentlyContinue
$run = GuestRun '& schtasks.exe /run /tn MIGAStage0Runner' 120000
Log "legacy bootstrap run exit=$($run.exit)"
$resultHost = Join-Path $shareHost 'baseline-result.json'
$deadline = (Get-Date).AddMinutes(15)
do { Start-Sleep 5 } while (-not (Test-Path $resultHost) -and (Get-Date) -lt $deadline)
if (-not (Test-Path $resultHost)) { throw 'baseline install result missing on share' }
$installResult = Get-Content -LiteralPath $resultHost -Raw | ConvertFrom-Json
Log ("baseline install exit=" + $installResult.exit)
Copy-Item -LiteralPath $resultHost (Join-Path $root 'baseline-result.json') -Force

# 3. Reboot, then verify the installed payload before the snapshot.
Log 'reboot guest'
GuestRun '& shutdown.exe /r /t 0 /f' 30000 | Out-Null
Start-Sleep 75
Wait-Guest
$probe = @'
$arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -eq 'M.I.G.A.' } | Select-Object DisplayVersion, PSChildName)
$svc = Get-Service MigaClient -ErrorAction SilentlyContinue
$files = @('MIGA.exe', 'miga_client.exe', 'config.json' | ForEach-Object {
    $p = Join-Path 'C:\Program Files\M.I.G.A' $_
    [ordered]@{ name = $_; sha256 = if (Test-Path $p) { (Get-FileHash $p -Algorithm SHA256).Hash.ToLowerInvariant() } else { 'missing' } }
})
[ordered]@{ version = @($arp)[0].DisplayVersion; product = @($arp)[0].PSChildName; service = "$($svc.Status)"; files = $files } |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath '\\VBOXSVR\MigaQAOut\baseline-state.json' -Encoding UTF8
'@
$probePath = Join-Path $root 'state-probe.ps1'
[IO.File]::WriteAllText($probePath, $probe, [Text.UTF8Encoding]::new($false))
VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $probePath, 'C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-probe.ps1') | Out-Null
GuestRun 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Users\pultqa\AppData\Local\Temp\MigaBaseline\state-probe.ps1' 180000 | Out-Null
$stateHost = Join-Path $shareHost 'baseline-state.json'
$deadline = (Get-Date).AddMinutes(2)
do { Start-Sleep 3 } while (-not (Test-Path $stateHost) -and (Get-Date) -lt $deadline)
if (-not (Test-Path $stateHost)) { throw 'baseline state probe missing' }
$state = Get-Content -LiteralPath $stateHost -Raw | ConvertFrom-Json
$state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $root 'state-after.json') -Encoding UTF8
$app = @($state.files | Where-Object name -eq 'MIGA.exe')[0].sha256
$service = @($state.files | Where-Object name -eq 'miga_client.exe')[0].sha256
Log ("after reboot: version=" + $state.version + " product=" + $state.product + " app=" + $app + " service=" + $service + " svc=" + $state.service)
if ($app -ne $ExpectedAppSha256.ToLowerInvariant()) { throw "baseline app hash mismatch: $app" }
if ($service -ne $ExpectedServiceSha256.ToLowerInvariant()) { throw "baseline service hash mismatch: $service" }
if ($state.product -ne $ExpectedProductCode) { throw "baseline ProductCode mismatch: $($state.product)" }
if ($state.service -ne 'Running') { throw "baseline service is not Running: $($state.service)" }

# 4. Clean shutdown, snapshot, start.
VBox @('guestcontrol', $VmName, 'run', '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
    '--username', $GuestUser, '--password', $GuestPassword, '--timeout', '30000',
    '--', '-NoProfile', '-Command', '& shutdown.exe /s /t 0 /f') -AllowFailure | Out-Null
$deadline = (Get-Date).AddMinutes(4)
do {
    Start-Sleep 3
    $vmState = (& $VBox showvminfo $VmName --machinereadable | Select-String '^VMState=') -replace '^VMState="|"$', ''
} while ($vmState -ne 'poweroff' -and (Get-Date) -lt $deadline)
if ($vmState -ne 'poweroff') { VBox @('controlvm', $VmName, 'poweroff') | Out-Null; Start-Sleep 5 }
& $VBox snapshot $VmName delete $SnapshotName 2>&1 | Out-Null
VBox @('snapshot', $VmName, 'take', $SnapshotName, '--description', 'Fixed baseline 1.3.36 verified payload, service Running, writable QA share') | Out-Null
VBox @('startvm', $VmName, '--type', 'headless') | Out-Null
Start-Sleep 35
Wait-Guest
Log "snapshot ready: $SnapshotName"
exit 0
