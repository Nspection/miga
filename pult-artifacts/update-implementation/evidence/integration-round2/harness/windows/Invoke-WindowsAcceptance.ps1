#Requires -Version 5.1
<#
  Host-side Windows acceptance orchestrator for integration-round2.
  Uses only the disposable VM. Packages are copied to the guest, never
  installed on the host. Results are raw measurements; no PASS is claimed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Msi,
    [string]$Manifest = '',
    [string]$Commit = '',
    [string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmmss'),
    [ValidateSet('probe','verify','upgrade3010','stopfirst','cancel1602','busy1618','fail1603')]
    [string[]]$Cases = @('probe'),
    [string]$VmName = 'MIGA-Stage0-20261206',
    [string]$VmUser = 'pultqa',
    [string]$VmPassword = '',
    [string]$BaseSnapshot = 'S0-1.3.35-installed',
    [int]$ResultTimeoutSeconds = 1200,
    [switch]$NoRestore,
    [string]$EvidenceRoot = 'D:\miga-dev\pult-artifacts\update-implementation\evidence\integration-round2'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$vb = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
if (-not (Test-Path -LiteralPath $vb)) { throw 'VBoxManage not found' }
if (-not (Test-Path -LiteralPath $Msi)) { throw "MSI not found: $Msi" }
if ([string]::IsNullOrEmpty($VmPassword)) { throw 'VmPassword is required for guest control' }

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$guestScriptHost = Join-Path $scriptDir 'Guest-Acceptance.ps1'
if (-not (Test-Path -LiteralPath $guestScriptHost)) { throw "Guest script not found: $guestScriptHost" }

$runRoot = Join-Path $EvidenceRoot "runs\$RunId\windows"
New-Item -ItemType Directory -Force -Path $runRoot | Out-Null
$hostScripts = Join-Path $runRoot 'harness'
New-Item -ItemType Directory -Force -Path $hostScripts | Out-Null
Copy-Item -LiteralPath $guestScriptHost -Destination $hostScripts -Force

$guestRoot = "C:\Users\$VmUser\AppData\Local\Temp\MigaRound2\$RunId"
$guestMsi = "$guestRoot\" + (Split-Path -Leaf $Msi)
$guestScript = "$guestRoot\Guest-Acceptance.ps1"
$guestExpected = "$guestRoot\expected.json"

function Invoke-VBox {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Arguments)
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $vb @Arguments 2>&1 | ForEach-Object { "$_" }
        [pscustomobject]@{ exit = $LASTEXITCODE; output = ($out -join "`n") }
    } finally {
        $ErrorActionPreference = $previous
    }
}

function Invoke-VBoxArgs {
    param([Parameter(ValueFromRemainingArguments = $true)][object[]]$Arguments)
    $flat = @()
    foreach ($a in $Arguments) { $flat += $a }
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $vb @flat 2>&1 | ForEach-Object { "$_" }
        [pscustomobject]@{ exit = $LASTEXITCODE; output = ($out -join "`n") }
    } finally {
        $ErrorActionPreference = $previous
    }
}

function Get-VmState {
    $info = Invoke-VBox showvminfo $VmName --machinereadable
    $line = $info.output -split "`n" | Where-Object { $_ -match '^VMState=' } | Select-Object -First 1
    if ($line -match '^VMState="(.+)"') { return $Matches[1] }
    return $null
}

function Wait-VmState([string]$Desired, [int]$TimeoutSeconds = 180) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ((Get-VmState) -eq $Desired) { return $true }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Wait-GuestReady([int]$TimeoutSeconds = 240) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $p = Invoke-VBox guestproperty get $VmName '/VirtualBox/GuestInfo/OS/LoggedInUsersList'
        if ($p.exit -eq 0 -and $p.output -match $VmUser) {
            $probe = Invoke-VBoxArgs @('guestcontrol', $VmName, 'stat',
                '--username', $VmUser, '--password', $VmPassword,
                'C:\Windows\System32\cmd.exe')
            if ($probe.exit -eq 0) { return $true }
        }
        Start-Sleep -Seconds 5
    }
    return $false
}

function Copy-ToGuest([string]$Source, [string]$TargetDirectory) {
    $r = Invoke-VBox guestcontrol $VmName copyto --username $VmUser --password $VmPassword `
        $Source --target-directory $TargetDirectory
    if ($r.exit -ne 0) { throw "copyto failed: $($r.output)" }
}

function Copy-FromGuest([string]$Source, [string]$Target) {
    $r = Invoke-VBox guestcontrol $VmName copyfrom --username $VmUser --password $VmPassword `
        $Source $Target
    return $r
}

function Get-GuestFile([string]$Path, [string]$Target) {
    $r = Copy-FromGuest $Path $Target
    if ($r.exit -ne 0) { return $false }
    return (Test-Path -LiteralPath $Target)
}

function Send-UacYes {
    # UAC consent dialog: Alt+Y activates "Yes" on the secure desktop.
    Invoke-VBox controlvm $VmName keyboardputscancode 38 15 95 b8 | Out-Null
}

function Start-ElevatedGuest([string]$Case, [string]$WorkDirGuest, [string]$MsiOnGuest, [string]$ExpectedOnGuest) {
    $launcher = Join-Path $hostScripts "launch-$Case.ps1"
    $argLine = "-NoProfile -ExecutionPolicy Bypass -File `"$guestScript`" -Case $Case -WorkDir `"$WorkDirGuest`" -Msi `"$MsiOnGuest`" -ExpectedPath `"$ExpectedOnGuest`""
    $escaped = $argLine.Replace("'", "''")
    @"
Start-Process -FilePath 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -ArgumentList '$escaped' -Verb RunAs
"@ | Set-Content -LiteralPath $launcher -Encoding UTF8
    Copy-ToGuest $launcher "$guestRoot\" | Out-Null
    $launchGuest = "$guestRoot\launch-$Case.ps1"
    $cmdArgs = @('guestcontrol', $VmName, 'start',
        '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
        '--username', $VmUser, '--password', $VmPassword,
        '--', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $launchGuest)
    $r = Invoke-VBoxArgs @cmdArgs
    Start-Sleep -Seconds 3
    Send-UacYes
    Start-Sleep -Seconds 4
    Send-UacYes
    return $r
}

function Get-GuestResult([string]$Case, [string]$GuestCaseRoot) {
    $resultHost = Join-Path $runRoot "$Case\result.json"
    New-Item -ItemType Directory -Force -Path (Split-Path $resultHost -Parent) | Out-Null
    $guestResult = "$GuestCaseRoot\result.json"
    $deadline = (Get-Date).AddSeconds($ResultTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Get-GuestFile $guestResult $resultHost) {
            try {
                $j = Get-Content -LiteralPath $resultHost -Raw | ConvertFrom-Json
                if ($j.finished) { return $j }
            } catch { }
        }
        Start-Sleep -Seconds 5
    }
    throw "timed out waiting for guest result for case $Case"
}

function Save-GuestEvidence([string]$Case, [string]$GuestCaseRoot) {
    $caseDir = Join-Path $runRoot $Case
    New-Item -ItemType Directory -Force -Path $caseDir | Out-Null
    foreach ($name in @('result.json','msi.log','first.log','second.log')) {
        $src = "$GuestCaseRoot\$name"
        $dst = Join-Path $caseDir $name
        if (-not (Get-GuestFile $src $dst)) { }
    }
    $screensGuest = "$GuestCaseRoot\screens"
    $screensHost = Join-Path $caseDir 'screens'
    New-Item -ItemType Directory -Force -Path $screensHost | Out-Null
    $r = Invoke-VBoxArgs @('guestcontrol', $VmName, 'copyfrom', '--username', $VmUser, '--password', $VmPassword, '--recursive',
        $screensGuest, $screensHost)
    foreach ($log in @('ca.log','updater.log','state.json','sequence.json')) {
        $src = "C:\ProgramData\MIGA\updates\$log"
        $dst = Join-Path $caseDir $log
        Get-GuestFile $src $dst | Out-Null
    }
}

function Restore-Base {
    if ((Get-VmState) -ne 'poweredoff') {
        Invoke-VBox controlvm $VmName poweroff | Out-Null
        if (-not (Wait-VmState 'poweredoff' 120)) { throw 'VM did not power off' }
    }
    $snap = Invoke-VBox snapshot $VmName restore $BaseSnapshot
    if ($snap.exit -ne 0) { throw "snapshot restore failed: $($snap.output)" }
    $start = Invoke-VBox startvm $VmName --type headless
    if ($start.exit -ne 0) { throw "startvm failed: $($start.output)" }
    if (-not (Wait-GuestReady 300)) { throw 'guest did not become ready after snapshot restore' }
}

function Reboot-And-Wait {
    Invoke-VBox controlvm $VmName acpipowerbutton | Out-Null
    if (-not (Wait-VmState 'poweredoff' 180)) {
        Invoke-VBox controlvm $VmName poweroff | Out-Null
        Wait-VmState 'poweredoff' 120 | Out-Null
    }
    Invoke-VBox startvm $VmName --type headless | Out-Null
    if (-not (Wait-GuestReady 300)) { throw 'guest did not become ready after reboot' }
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# --- host-side provenance snapshot -----------------------------------------
$hostPackage = [ordered]@{
    path = (Resolve-Path -LiteralPath $Msi).Path
    sha256 = Get-Sha256 $Msi
    size = (Get-Item -LiteralPath $Msi).Length
    last_write = (Get-Item -LiteralPath $Msi).LastWriteTime.ToString('o')
}
$manifestInfo = $null
if ($Manifest -and (Test-Path -LiteralPath $Manifest)) {
    $m = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
    $payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([string]$m.payload)) | ConvertFrom-Json
    $manifestInfo = [ordered]@{
        path = (Resolve-Path -LiteralPath $Manifest).Path
        sha256 = Get-Sha256 $Manifest
        sequence = $payload.sequence
        key_id = $payload.key_id
        windows = $payload.windows
        android = $payload.android
        msi_hash_matches = ($payload.windows.sha256 -eq $hostPackage.sha256)
    }
}

$commands = @()
$run = [ordered]@{
    schema = 1
    run_id = $RunId
    started = (Get-Date).ToString('o')
    commit = $Commit
    host_package = $hostPackage
    manifest = $manifestInfo
    vm = [ordered]@{ name = $VmName; base_snapshot = $BaseSnapshot; restored = (-not $NoRestore) }
    cases = @()
    commands = $commands
    error = $null
    notes = @(
        'Only the disposable VM was used; no host installation.',
        'Results are measurements; PASS/FAIL is decided by the reviewer from logs.',
        'UAC was approved by sending Alt+Y to the disposable VM console.'
    )
}

try {
    $commands += "$vb guestcontrol $VmName copyto ..."
    if (-not $NoRestore) { Restore-Base }
    elseif ((Get-VmState) -ne 'running') {
        Invoke-VBox startvm $VmName --type headless | Out-Null
        if (-not (Wait-GuestReady 300)) { throw 'guest not ready' }
    }
    if (-not (Wait-GuestReady 300)) { throw 'guest not ready before staging' }
    Write-Host 'stage: guest ready'

    $mkdir = Invoke-VBox guestcontrol $VmName mkdir --username $VmUser --password $VmPassword --parents $guestRoot
    Write-Host "stage: mkdir exit=$($mkdir.exit)"
    if ($mkdir.exit -ne 0) { throw "guest mkdir failed: $($mkdir.output)" }
    Copy-ToGuest $Msi "$guestRoot\" | Out-Null
    Write-Host 'stage: msi copied'
    Copy-ToGuest $guestScriptHost "$guestRoot\" | Out-Null
    Write-Host 'stage: guest script copied'
    $msiSha = Get-Sha256 $Msi
    $expected = [ordered]@{
        product_version = if ($manifestInfo) { $manifestInfo.windows.product_version } else { '' }
        app_sha256 = if ($manifestInfo) { $manifestInfo.windows.app_sha256 } else { '' }
        service_sha256 = if ($manifestInfo) { $manifestInfo.windows.service_sha256 } else { '' }
        windivert_sha256 = if ($manifestInfo) { $manifestInfo.windows.windivert_sha256 } else { '' }
        msi_sha256 = $msiSha
        sequence = if ($manifestInfo) { $manifestInfo.sequence } else { $null }
        key_id = if ($manifestInfo) { $manifestInfo.key_id } else { $null }
    }
    $expected | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $runRoot 'expected.json') -Encoding UTF8
    Copy-ToGuest (Join-Path $runRoot 'expected.json') "$guestRoot\" | Out-Null

    foreach ($case in $Cases) {
        $caseRecord = [ordered]@{
            case = $case
            started = (Get-Date).ToString('o')
            launch = $null
            result = $null
            extra = $null
        }
        $caseDir = Join-Path $runRoot $case
        New-Item -ItemType Directory -Force -Path $caseDir | Out-Null
        $guestCaseRoot = "$guestRoot\$case"
        $mkCase = Invoke-VBoxArgs @('guestcontrol', $VmName, 'mkdir', '--username', $VmUser, '--password', $VmPassword, '--parents', $guestCaseRoot)
        if ($mkCase.exit -ne 0) { throw "guest mkdir failed: $($mkCase.output)" }
        $caseRecord.launch = Start-ElevatedGuest $case $guestCaseRoot $guestMsi $guestExpected
        $j = Get-GuestResult $case $guestCaseRoot
        Save-GuestEvidence $case $guestCaseRoot
        $caseRecord.result = $j
        if ($case -eq 'upgrade3010') {
            $caseRecord.extra = [ordered]@{ reboot_started = (Get-Date).ToString('o') }
            Reboot-And-Wait
            $caseRecord.extra.reboot_finished = (Get-Date).ToString('o')
            # Post-reboot verification is a separate read-only case.
            $postCase = 'postreboot-verify'
            $guestPostRoot = "$guestRoot\$postCase"
            Invoke-VBoxArgs @('guestcontrol', $VmName, 'mkdir', '--username', $VmUser, '--password', $VmPassword, '--parents', $guestPostRoot) | Out-Null
            Start-ElevatedGuest 'verify' $guestPostRoot $guestMsi $guestExpected | Out-Null
            $post = Get-GuestResult 'verify' $guestPostRoot
            Save-GuestEvidence 'verify' $guestPostRoot
            $caseRecord.extra.postreboot_verify = $post
        }
        $caseRecord.finished = (Get-Date).ToString('o')
        $run.cases += $caseRecord
        $caseRecord | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $caseDir 'case.json') -Encoding UTF8
    }
} catch {
    $run.error = $_.Exception.Message
    Write-Host "CAUGHT: $($_.Exception.Message)"
    Write-Host $_.ScriptStackTrace
} finally {
    $run.finished = (Get-Date).ToString('o')
    $run | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $runRoot 'run.json') -Encoding UTF8
    $commands | Set-Content -LiteralPath (Join-Path $runRoot 'commands.txt') -Encoding UTF8
    Write-Host "windows run: $runRoot"
    if ($run.error) { Write-Host "ERROR: $($run.error)"; exit 1 }
}

