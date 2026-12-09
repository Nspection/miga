param(
    [Parameter(Mandatory)][string]$Scenario,
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$Snapshot,
    [string]$VmName = 'MIGA-QA-Acceptance-20261208',
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$VBox = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
$GuestUser = 'pultqa'
$GuestPassword = 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n'
$Share = '\\VBOXSVR\MigaQAOut'
$hostRoot = Join-Path 'D:\miga-dev\Build\qa-acceptance\runs' $RunId
New-Item -ItemType Directory -Force -Path $hostRoot | Out-Null
$hostLog = Join-Path $hostRoot 'host.log'
function Log([string]$Text) {
    $line = (Get-Date).ToString('o') + ' ' + $Text
    Add-Content -LiteralPath $hostLog -Value $line -Encoding UTF8
    Write-Host $Text
}
function Invoke-VBox([string[]]$Arguments, [switch]$AllowFailure) {
    Log ('vbox ' + ($Arguments -join ' '))
    # VBoxManage writes progress/errors to stderr. Windows PowerShell 5.1 turns redirected
    # native stderr into an ErrorRecord, which would terminate this script because
    # $ErrorActionPreference is Stop. Only the exit code may decide success.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $output = & $VBox @Arguments 2>&1 } finally { $ErrorActionPreference = $previous }
    $exit = $LASTEXITCODE
    foreach ($line in @($output)) { Log ('  ' + $line) }
    if ($exit -ne 0 -and -not $AllowFailure) { throw "VBoxManage failed exit=$exit args=$($Arguments -join ' ')" }
    return [ordered]@{ exit = $exit; output = @($output) }
}
function Get-VmState {
    $out = & $VBox showvminfo $VmName --machinereadable 2>$null | Select-String '^VMState='
    if (-not $out) { return $null }
    return ($out.Line -replace '^VMState="|"$', '')
}
function Copy-ToGuest([string]$Local, [string]$Guest) {
    # The guest execution service occasionally answers "session is starting"; a short retry
    # is deterministic and avoids losing a whole acceptance run to one transient error.
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $r = Invoke-VBox @('guestcontrol', $VmName, 'copyto', '--username', $GuestUser, '--password', $GuestPassword, $Local, $Guest) -AllowFailure
        if ($r.exit -eq 0) { return }
        Log "copyto attempt $attempt failed: $Local -> $Guest"
        Start-Sleep 5
    }
    throw "copyto failed after retries: $Local -> $Guest"
}
function Copy-FromGuest([string]$Guest, [string]$Local) {
    $r = Invoke-VBox @('guestcontrol', $VmName, 'copyfrom', '--username', $GuestUser, '--password', $GuestPassword, $Guest, $Local) -AllowFailure
    return $r.exit -eq 0
}
function Run-GuestCommand([string]$Command) {
    $args = @('guestcontrol', $VmName, 'run', '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
        '--username', $GuestUser, '--password', $GuestPassword, '--wait-stdout', '--wait-stderr', '--timeout', '60000',
        '--', '-NoProfile', '-Command', $Command)
    # "The guest execution service is not ready (yet)" is transient after a restore.
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $r = Invoke-VBox $args -AllowFailure
        if ($r.exit -eq 0) { return $r }
        Log "guest command attempt $attempt failed: $Command"
        Start-Sleep 5
    }
    throw "guest command failed after retries: $Command"
}
function Guest-Mkdir([string]$Path) {
    $r = Invoke-VBox @('guestcontrol', $VmName, 'mkdir', '--username', $GuestUser, '--password', $GuestPassword, '--parents', $Path) -AllowFailure
    if ($r.exit -ne 0) { throw "guest mkdir failed: $Path" }
}
function Wait-GuestReady {
    $deadline = (Get-Date).AddMinutes(6)
    $attempt = 0
    do {
        $attempt++
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        $code = -1
        try {
            $null = & $VBox guestcontrol $VmName run --exe 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' `
                --username $GuestUser --password $GuestPassword --timeout 20000 -- -NoProfile -Command 'exit 0' 2>&1
            $code = $LASTEXITCODE
        } catch {
            $code = -1
        } finally {
            $ErrorActionPreference = $previous
        }
        if ($code -eq 0) { Log "guest ready after $attempt attempt(s)"; return }
        Start-Sleep 5
    } while ((Get-Date) -lt $deadline)
    throw "guest did not become ready (last exit $code)"
}
function Guest-RebootAndCheck([string]$RunId) {
    # 3010 acceptance: after the reboot the pending marker must be cleared and the service
    # must be running again (the installer scheduled the file replacement for this boot).
    Log 'post-3010 reboot and verification'
    Run-GuestCommand '& shutdown.exe /r /t 0 /f' | Out-Null
    Start-Sleep 75
    Wait-GuestReady
    $base = "C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId"
    $probe = @'
$markerPath = 'C:\ProgramData\MIGA\updates\state.json'
$svc = Get-Service MigaClient -ErrorAction SilentlyContinue
$arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -eq 'M.I.G.A.' } | Select-Object DisplayVersion)
$marker = if (Test-Path $markerPath) { [IO.File]::ReadAllText($markerPath) } else { $null }
[ordered]@{ marker = $marker; service = "$($svc.Status)"; version = @($arp)[0].DisplayVersion } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath 'C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\__RUN__\post-reboot.json' -Encoding UTF8
'@
    $probe = $probe.Replace('__RUN__', $RunId)
    $probeLocal = Join-Path $hostRoot 'post-reboot-probe.ps1'
    [IO.File]::WriteAllText($probeLocal, $probe, [Text.UTF8Encoding]::new($false))
    Copy-ToGuest $probeLocal (Join-Path $base 'post-reboot-probe.ps1')
    $r = Run-GuestCommand ('powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $base 'post-reboot-probe.ps1') + '"')
    if ($r.exit -ne 0) { Log "post-reboot probe failed: $($r.exit)" }
    $local = Join-Path $hostRoot 'post-reboot.json'
    if (Copy-FromGuest (Join-Path $base 'post-reboot.json') $local) {
        Log ('post-reboot: ' + (Get-Content -LiteralPath $local -Raw))
    } else {
        Log 'post-reboot result missing'
    }
}
function Restore-Snapshot {
    Log "restore snapshot $Snapshot"
    $state = Get-VmState
    if ($state -eq 'running') {
        # The QA VM is disposable: a hard poweroff is deterministic. ACPI shutdown can
        # block on a guest dialog (observed 2026-12-09: acpipowerbutton never returned),
        # which left the runner silent for the whole timeout.
        Log 'poweroff (hard) before restore'
        Invoke-VBox @('controlvm', $VmName, 'poweroff') | Out-Null
        $deadline = (Get-Date).AddMinutes(2)
        do { Start-Sleep 3; $state = Get-VmState } while ($state -ne 'poweroff' -and (Get-Date) -lt $deadline)
        if ($state -ne 'poweroff') { throw "VM did not power off: $state" }
    }
    Invoke-VBox @('snapshot', $VmName, 'restore', $Snapshot) | Out-Null
    Invoke-VBox @('startvm', $VmName, '--type', 'headless') | Out-Null
    Start-Sleep 35
    Wait-GuestReady
    Log 'guest ready after restore'
}

# Local emergency log already exists before any share access.
Log "run=$RunId scenario=$Scenario vm=$VmName snapshot=$Snapshot"
if (-not $SkipRestore) { Restore-Snapshot } else { Log 'skip restore (VM already on baseline snapshot)'; Wait-GuestReady }
$guestBase = "C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId"
Guest-Mkdir $guestBase
Copy-ToGuest (Join-Path 'D:\miga-dev\Build\qa-acceptance\harness' 'Guest-Control.ps1') (Join-Path $guestBase 'control.ps1')
Copy-ToGuest (Join-Path 'D:\miga-dev\Build\qa-acceptance\harness' 'Guest-Scenario.ps1') (Join-Path $guestBase 'Guest-Scenario.ps1')
if ($Scenario -eq 'busy1618') {
    # Real second InstallExecute: a guard MSI with a long custom action inside its
    # transaction. No old baseline package is used anywhere in the harness.
    $guardSource = 'D:\miga-dev\Build\Guard\bin\Release\MigaQaGuard.msi'
    if (-not (Test-Path -LiteralPath $guardSource)) { throw "guard MSI missing: $guardSource" }
    Guest-Mkdir 'C:\Users\pultqa\AppData\Local\Temp\MigaGuard'
    Copy-ToGuest $guardSource 'C:\Users\pultqa\AppData\Local\Temp\MigaGuard\MigaQaGuard.msi'
}

$taskName = 'MigaAccept-' + ($RunId -replace '[^A-Za-z0-9_.-]', '_')
$controlArgs = "-RunId `"$RunId`" -Scenario `"$Scenario`""
$taskCommand = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $guestBase 'control.ps1') + '" ' + $controlArgs
$bootstrap = @"
`$ErrorActionPreference='Stop'
`$base='C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId'
`$share='\\VBOXSVR\MigaQAOut'
`$result=Join-Path `$base 'bootstrap.json'
New-Item -ItemType Directory -Force -Path `$base | Out-Null
`$local=Join-Path `$base 'bootstrap.log'
`$rows=@()
function Step([string]`$s){ `$line=(Get-Date).ToString('o')+' '+`$s; Add-Content -LiteralPath `$local -Value `$line -Encoding UTF8; `$script:rows += `$line }
Step ('bootstrap user='+[Security.Principal.WindowsIdentity]::GetCurrent().Name+' admin='+([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)+' session='+((Get-Process -Id `$PID).SessionId))
Step ('share='+(Test-Path `$share))
if(-not (Test-Path `$share)){ throw 'share missing' }
`$create=& schtasks.exe /create /tn '$taskName' /tr '$taskCommand' /sc ONCE /st 23:59 /ru '$GuestUser' /rp '$GuestPassword' /rl HIGHEST /it /f 2>&1
`$createExit=`$LASTEXITCODE
Step ('create_exit='+`$createExit+' '+((`$create -join ' ') ))
if(`$createExit -ne 0){ throw 'schtasks create failed: '+`$createExit }
`$query=& schtasks.exe /query /tn '$taskName' /fo LIST /v 2>&1
`$queryExit=`$LASTEXITCODE
Step ('query_exit='+`$queryExit)
if(`$queryExit -ne 0){ throw 'schtasks query failed: '+`$queryExit }
[ordered]@{run_id='$RunId';task='$taskName';create_exit=`$createExit;query_exit=`$queryExit;share=(Test-Path `$share);user=[Security.Principal.WindowsIdentity]::GetCurrent().Name;session=((Get-Process -Id `$PID).SessionId)} | ConvertTo-Json | Set-Content -LiteralPath `$result -Encoding UTF8
Step 'bootstrap done'
"@
$bootstrapPath = Join-Path $hostRoot 'stage0-run.ps1'
[IO.File]::WriteAllText($bootstrapPath, $bootstrap, [Text.UTF8Encoding]::new($false))
$legacyCmd = Join-Path $hostRoot 'stage0-run.cmd'
[IO.File]::WriteAllText($legacyCmd, '@echo off' + "`r`n" +
    'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1" > "C:\Users\pultqa\AppData\Local\Temp\stage0-run.log" 2>&1' + "`r`n",
    [Text.UTF8Encoding]::new($false))
Copy-ToGuest $bootstrapPath 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.ps1'
Copy-ToGuest $legacyCmd 'C:\Users\pultqa\AppData\Local\Temp\stage0-run.cmd'

$runLegacy = Run-GuestCommand '& schtasks.exe /run /tn MIGAStage0Runner'
if ($runLegacy.exit -ne 0) { throw 'legacy bootstrap task run failed' }
$bootstrapLocal = Join-Path $hostRoot 'bootstrap.json'
$deadline = (Get-Date).AddMinutes(3)
do {
    Start-Sleep 3
    Copy-FromGuest (Join-Path $guestBase 'bootstrap.json') $bootstrapLocal | Out-Null
} while (-not (Test-Path $bootstrapLocal) -and (Get-Date) -lt $deadline)
if (-not (Test-Path $bootstrapLocal)) { throw 'bootstrap result missing' }
$bootstrapResult = Get-Content -LiteralPath $bootstrapLocal -Raw | ConvertFrom-Json
if ($bootstrapResult.create_exit -ne 0 -or $bootstrapResult.query_exit -ne 0) {
    throw "schtasks bootstrap failed: create=$($bootstrapResult.create_exit) query=$($bootstrapResult.query_exit)"
}
Log "bootstrap task=$($bootstrapResult.task) create=$($bootstrapResult.create_exit) query=$($bootstrapResult.query_exit)"

$runTask = Run-GuestCommand ("& schtasks.exe /run /tn '" + $taskName + "'")
if ($runTask.exit -ne 0) { throw "schtasks /run failed: $($runTask.exit)" }
Log "task $taskName started"

$resultLocal = Join-Path $hostRoot 'result.json'
$doneLocal = Join-Path $hostRoot 'result.done'
$deadline = (Get-Date).AddMinutes(15)
$result = $null
do {
    Start-Sleep 5
    Copy-FromGuest (Join-Path $guestBase 'result.done') $doneLocal | Out-Null
    if (Test-Path $doneLocal) {
        Copy-FromGuest (Join-Path $guestBase 'result.json') $resultLocal | Out-Null
        if (Test-Path $resultLocal) {
            try { $result = Get-Content -LiteralPath $resultLocal -Raw | ConvertFrom-Json } catch { $result = $null }
        }
    }
} while (-not $result -and (Get-Date) -lt $deadline)
if (-not $result) { throw 'guest result.done missing or result unreadable' }

# Collect the whole guest run directory locally, independently of the share.
$collect = Join-Path $hostRoot 'guest'
New-Item -ItemType Directory -Force -Path $collect | Out-Null
$from = $guestBase
$list = Invoke-VBox @('guestcontrol', $VmName, 'copyfrom', '--username', $GuestUser, '--password', $GuestPassword, '--recursive', $from, $collect) -AllowFailure
if ($list.exit -ne 0) { Log "guest copyfrom directory failed: $($list.exit)" }

if ($Scenario -eq 'install3010') { Guest-RebootAndCheck $RunId }
Write-Host ($result | ConvertTo-Json -Depth 8)
if ($result.status -ne 'PASS') {
    Log "RESULT FAIL status=$($result.status) error=$($result.error)"
    exit 2
}
Log "RESULT PASS run=$RunId scenario=$Scenario"
exit 0
