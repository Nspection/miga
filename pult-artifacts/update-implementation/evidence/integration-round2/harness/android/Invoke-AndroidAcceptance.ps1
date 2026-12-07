#Requires -Version 5.1
<#
  Android A1 acceptance runner for integration-round2.
  Uses only the dedicated AVD (MigaStage0Updater). Installs the baseline APK
  on the AVD, drives the in-app updater with local manifest+APK, and records
  raw UI XML, screenshots, package state and logcat. No PASS is claimed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FinalApk,
    [Parameter(Mandatory)][string]$BaselineApk,
    [Parameter(Mandatory)][string]$Manifest,
    [string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmmss'),
    [string]$Serial = 'emulator-5554',
    [string]$Adb = 'C:\Users\buglo\AppData\Local\Android\Sdk\platform-tools\adb.exe',
    [string]$EvidenceRoot = 'D:\miga-dev\pult-artifacts\update-implementation\evidence\integration-round2',
    [switch]$SkipSnapshotRestore,
    [switch]$SkipVpn
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$avdName = 'MigaStage0Updater'
$package = 'org.miga.android'
$runRoot = Join-Path $EvidenceRoot "runs\$RunId\android"
New-Item -ItemType Directory -Force -Path $runRoot | Out-Null
$script:step = 0

function Invoke-Adb {
    param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Arguments)
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = & $Adb -s $Serial @Arguments 2>&1 | ForEach-Object { "$_" }
        [pscustomobject]@{ exit = $LASTEXITCODE; output = ($out -join "`n") }
    } finally {
        $ErrorActionPreference = $previous
    }
}

function Assert-Avd {
    $name = (Invoke-Adb shell getprop ro.boot.qemu.avd_name).output.Trim()
    $boot = (Invoke-Adb shell getprop sys.boot_completed).output.Trim()
    if ($name -ne $avdName) { throw "wrong AVD: $name" }
    if ($boot -ne '1') { throw "AVD not booted: $boot" }
}

function Save-Text([string]$Name, [string]$Text) {
    $path = Join-Path $runRoot $Name
    $Text | Set-Content -LiteralPath $path -Encoding UTF8
    return $path
}

function Get-Ui {
    $remote = '/sdcard/round2-ui.xml'
    Invoke-Adb shell uiautomator dump $remote | Out-Null
    $local = Join-Path $runRoot ('ui-' + (Get-Date -Format 'HHmmss-fff') + '.xml')
    $pull = Invoke-Adb pull $remote $local
    if ($pull.exit -ne 0) { throw "uiautomator pull failed: $($pull.output)" }
    return [pscustomobject]@{ path = $local; xml = [xml](Get-Content -LiteralPath $local -Raw -Encoding UTF8) }
}

function Find-Node($Ui, [string]$Pattern, [switch]$ContentDesc) {
    foreach ($n in $Ui.xml.SelectNodes('//node')) {
        $text = if ($ContentDesc) { $n.GetAttribute('content-desc') } else { $n.GetAttribute('text') }
        if ($text -and [regex]::IsMatch($text, $Pattern)) { return $n }
    }
    return $null
}

function Get-Center($Node) {
    if (-not $Node.GetAttribute('bounds') -match '\[(\d+),(\d+)\]\[(\d+),(\d+)\]') {
        throw 'node has no bounds'
    }
    $l = [int]$Matches[1]; $t = [int]$Matches[2]; $r = [int]$Matches[3]; $b = [int]$Matches[4]
    return @([int](($l + $r) / 2), [int](($t + $b) / 2))
}

function Tap-Node($Node) {
    $c = Get-Center $Node
    Invoke-Adb shell input tap $c[0] $c[1] | Out-Null
    Start-Sleep -Milliseconds 700
}

function Wait-Node([string]$Pattern, [int]$TimeoutSeconds = 25, [switch]$ContentDesc) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $ui = Get-Ui
        $n = Find-Node $ui $Pattern -ContentDesc:$ContentDesc
        if ($n) { return [pscustomobject]@{ node = $n; ui = $ui } }
        Start-Sleep -Milliseconds 700
    }
    throw "UI node not found: $Pattern"
}

function Wait-Text([string]$Pattern, [int]$TimeoutSeconds = 25) {
    return Wait-Node $Pattern $TimeoutSeconds
}

function Tap-Text([string]$Pattern, [int]$TimeoutSeconds = 25) {
    $r = Wait-Text $Pattern $TimeoutSeconds
    Save-Ui $r.ui ('tap-' + ($Pattern -replace '[^A-Za-z0-9]+', '_'))
    Tap-Node $r.node
}

function Tap-Desc([string]$Pattern, [int]$TimeoutSeconds = 25) {
    $r = Wait-Node $Pattern $TimeoutSeconds -ContentDesc
    Save-Ui $r.ui ('tap-desc-' + ($Pattern -replace '[^A-Za-z0-9]+', '_'))
    Tap-Node $r.node
}

function Save-Ui($Ui, [string]$Label = 'ui') {
    $script:step++
    $name = '{0:D2}-{1}.xml' -f $script:step, $Label
    Copy-Item -LiteralPath $Ui.path -Destination (Join-Path $runRoot $name) -Force
    return $name
}

function Save-Screen([string]$Label) {
    $script:step++
    $remote = '/sdcard/round2-screen.png'
    Invoke-Adb shell screencap -p $remote | Out-Null
    $local = Join-Path $runRoot ('{0:D2}-{1}.png' -f $script:step, $Label)
    Invoke-Adb pull $remote $local | Out-Null
    Invoke-Adb shell rm $remote | Out-Null
    return $local
}

function Save-Logcat([string]$Label, [switch]$Clear) {
    if ($Clear) { Invoke-Adb logcat -c | Out-Null }
    $text = (Invoke-Adb logcat -d -v threadtime).output
    Save-Text ("{0}-logcat.txt" -f $Label) $text | Out-Null
}

function Get-PackageState {
    $d = (Invoke-Adb shell dumpsys package $package).output
    $path = (Invoke-Adb shell pm path $package).output.Trim()
    $apkHash = $null
    if ($path -match '^package:(.+)$') {
        $remote = $Matches[1]
        $local = Join-Path $runRoot 'pulled-base.apk'
        if ((Invoke-Adb pull $remote $local).exit -eq 0) {
            $apkHash = (Get-FileHash -LiteralPath $local -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    [ordered]@{
        at = (Get-Date).ToString('o')
        version_code = if ($d -match 'versionCode=(\d+)') { $Matches[1] } else { $null }
        version_name = if ($d -match 'versionName=([^\s]+)') { $Matches[1] } else { $null }
        first_install = if ($d -match 'firstInstallTime=([^\r\n]+)') { $Matches[1].Trim() } else { $null }
        last_update = if ($d -match 'lastUpdateTime=([^\r\n]+)') { $Matches[1].Trim() } else { $null }
        signatures = if ($d -match 'signatures=([^\r\n]+)') { $Matches[1].Trim() } else { $null }
        pm_path = $path
        installed_apk_sha256 = $apkHash
        appops = (Invoke-Adb shell appops get $package REQUEST_INSTALL_PACKAGES).output
    }
}

function Start-App {
    Invoke-Adb shell am force-stop $package | Out-Null
    Invoke-Adb shell am start -n "$package/.MainActivity" | Out-Null
    Start-Sleep -Seconds 2
}

function Open-UpdateScreen {
    Tap-Desc '^Настройки$' 30
    Tap-Text '^О приложении$' 30
    Wait-Text 'Проверить обновления|Обновления' 30 | Out-Null
}

function Select-LocalFiles([string]$ManifestName, [string]$ApkName) {
    Tap-Text 'Выбрать манифест из файла' 30
    Wait-Text $ManifestName 30 | Out-Null
    Tap-Text $ManifestName 30
    Start-Sleep -Seconds 1
    Tap-Text 'Выбрать APK из файла' 30
    Wait-Text $ApkName 30 | Out-Null
    Tap-Text $ApkName 30
    Start-Sleep -Seconds 2
}

function Open-ConfirmDialog {
    Tap-Text 'Обновить до|Скачать и установить' 40
    Start-Sleep -Seconds 1
    Wait-Text 'Скачать и установить|Обновить MIGA' 30 | Out-Null
}

function Accept-SystemDialog {
    $r = Wait-Node 'com\.android\.packageinstaller:id/button1' 40
    Save-Ui $r.ui 'system-dialog'
    Save-Screen 'system-dialog'
    Tap-Node $r.node
}

function Cancel-SystemDialog {
    $r = Wait-Node 'com\.android\.packageinstaller:id/button2' 40
    Save-Ui $r.ui 'system-cancel-dialog'
    Save-Screen 'system-cancel-dialog'
    Tap-Node $r.node
}

function Set-InstallPermission([string]$Mode) {
    Invoke-Adb shell appops set $package REQUEST_INSTALL_PACKAGES $Mode | Out-Null
    Start-Sleep -Milliseconds 500
}

function Capture-DataState([string]$Label) {
    Start-App
    Start-Sleep -Seconds 1
    $ui = Get-Ui
    Save-Ui $ui "$Label-main"
    Save-Screen "$Label-main"
    $texts = @($ui.xml.SelectNodes('//node[@text!=""]') | ForEach-Object { $_.GetAttribute('text') })
    Save-Text "$Label-main.txt" ($texts -join "`n") | Out-Null
    if (Find-Node $ui '^Списки$') {
        Tap-Node (Find-Node $ui '^Списки$')
        Start-Sleep -Seconds 1
        $ui2 = Get-Ui
        Save-Ui $ui2 "$Label-lists"
        Save-Screen "$Label-lists"
        $texts2 = @($ui2.xml.SelectNodes('//node[@text!=""]') | ForEach-Object { $_.GetAttribute('text') })
        Save-Text "$Label-lists.txt" ($texts2 -join "`n") | Out-Null
        Invoke-Adb shell input keyevent 4 | Out-Null
    }
}

function Test-VpnTraffic {
    Start-App
    Start-Sleep -Seconds 1
    Tap-Text '^Туннель$' 20
    Start-Sleep -Seconds 1
    $ui = Get-Ui
    if (Find-Node $ui '^Подключить$') {
        Tap-Text '^Подключить$' 20
        Start-Sleep -Seconds 2
        $ui2 = Get-Ui
        if (Find-Node $ui2 '^OK$|^Allow$|^Разрешить$') {
            Tap-Text '^OK$|^Allow$|^Разрешить$' 20
        }
        Start-Sleep -Seconds 5
    }
    $ui3 = Get-Ui
    Save-Ui $ui3 'vpn-connected'
    Save-Screen 'vpn-connected'
    $texts = @($ui3.xml.SelectNodes('//node[@text!=""]') | ForEach-Object { $_.GetAttribute('text') })
    Save-Text 'vpn-connected.txt' ($texts -join "`n") | Out-Null
    $echo = Invoke-Adb shell am instrument -w -e suite route-echo "$package.devicechecks/org.miga.android.NativeLoadInstrumentation"
    Save-Text 'vpn-route-echo.txt' $echo.output | Out-Null
    return $echo.output
}

# --- provenance -------------------------------------------------------------
$finalHash = (Get-FileHash -LiteralPath $FinalApk -Algorithm SHA256).Hash.ToLowerInvariant()
$baselineHash = (Get-FileHash -LiteralPath $BaselineApk -Algorithm SHA256).Hash.ToLowerInvariant()
$manifestHash = (Get-FileHash -LiteralPath $Manifest -Algorithm SHA256).Hash.ToLowerInvariant()
$manifestObj = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
$payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([string]$manifestObj.payload)) | ConvertFrom-Json
Save-Text '00-provenance.json' (@{
    final_apk = $FinalApk
    final_apk_sha256 = $finalHash
    baseline_apk = $BaselineApk
    baseline_apk_sha256 = $baselineHash
    manifest = $Manifest
    manifest_sha256 = $manifestHash
    sequence = $payload.sequence
    android = $payload.android
    started = (Get-Date).ToString('o')
} | ConvertTo-Json -Depth 8) | Out-Null

Assert-Avd
if (-not $SkipSnapshotRestore) {
    $load = Invoke-Adb emu avd snapshot load stage0-ready
    Save-Text '01-snapshot-load.txt' $load.output | Out-Null
    Start-Sleep -Seconds 8
    for ($i = 0; $i -lt 30; $i++) {
        $b = (Invoke-Adb shell getprop sys.boot_completed).output.Trim()
        if ($b -eq '1') { break }
        Start-Sleep -Seconds 3
    }
    Assert-Avd
}
Save-Text '01-environment.txt' ((Invoke-Adb shell getprop ro.boot.qemu.avd_name).output + "`n" +
    (Invoke-Adb shell getprop ro.build.version.sdk).output + "`n" +
    (Invoke-Adb shell getprop ro.build.version.release).output + "`n" +
    (Invoke-Adb shell appops get $package REQUEST_INSTALL_PACKAGES).output) | Out-Null

# Baseline v25 on the AVD.
$installBaseline = Invoke-Adb install -r -d $BaselineApk
Save-Text '02-baseline-install.txt' $installBaseline.output | Out-Null
if ($installBaseline.exit -ne 0) { throw "baseline install failed: $($installBaseline.output)" }
Start-Sleep -Seconds 3
$baselineState = Get-PackageState
Save-Text '02-baseline-package.json' ($baselineState | ConvertTo-Json -Depth 6) | Out-Null

# Push final files for the local-file picker.
Invoke-Adb push $Manifest /sdcard/Download/final-manifest.json | Out-Null
Invoke-Adb push $FinalApk /sdcard/Download/MIGA-1.3.20-qa.apk | Out-Null
Save-Text '03-pushed.txt' ((Invoke-Adb shell ls -l /sdcard/Download).output) | Out-Null

# Data before update.
Start-App
Capture-DataState '10-data-before'
Save-Logcat '10-logcat-before' -Clear

# Permission-off path.
Set-InstallPermission deny
Start-App
Open-UpdateScreen
Select-LocalFiles 'final-manifest\.json' 'MIGA-1\.3\.20-qa\.apk'
Open-ConfirmDialog
$permUi = Get-Ui
Save-Ui $permUi '20-permission-required'
Save-Screen '20-permission-required'
$permTexts = @($permUi.xml.SelectNodes('//node[@text!=""]') | ForEach-Object { $_.GetAttribute('text') })
Save-Text '20-permission-required.txt' ($permTexts -join "`n") | Out-Null
if (Find-Node $permUi 'Открыть настройки') {
    Tap-Text 'Открыть настройки' 20
    Start-Sleep -Seconds 2
    $settingsUi = Get-Ui
    Save-Ui $settingsUi '21-permission-settings'
    Save-Screen '21-permission-settings'
    $switch = $null
    foreach ($n in $settingsUi.xml.SelectNodes('//node')) {
        if ($n.GetAttribute('checkable') -eq 'true' -or $n.GetAttribute('resource-id') -match 'switch') { $switch = $n; break }
    }
    if ($switch) {
        Tap-Node $switch
        Start-Sleep -Seconds 1
    } else {
        Save-Text '21-permission-settings-error.txt' 'switch not found' | Out-Null
    }
    Invoke-Adb shell input keyevent 4 | Out-Null
    Start-Sleep -Seconds 6
    $afterPerm = Get-Ui
    Save-Ui $afterPerm '22-after-permission'
    Save-Screen '22-after-permission'
    $afterTexts = @($afterPerm.xml.SelectNodes('//node[@text!=""]') | ForEach-Object { $_.GetAttribute('text') })
    Save-Text '22-after-permission.txt' ($afterTexts -join "`n") | Out-Null
    Save-Text '22-appops.txt' (Invoke-Adb shell appops get $package REQUEST_INSTALL_PACKAGES).output | Out-Null
}

# Cancel path: system dialog Cancel, then verify v25/data.
Set-InstallPermission allow
Start-App
Open-UpdateScreen
Select-LocalFiles 'final-manifest\.json' 'MIGA-1\.3\.20-qa\.apk'
Open-ConfirmDialog
Cancel-SystemDialog
Start-Sleep -Seconds 3
$afterCancel = Get-PackageState
Save-Text '30-after-cancel-package.json' ($afterCancel | ConvertTo-Json -Depth 6) | Out-Null
Capture-DataState '31-data-after-cancel'

# Retry after app restart: force-stop, relaunch, select files again, accept.
Start-App
Open-UpdateScreen
Select-LocalFiles 'final-manifest\.json' 'MIGA-1\.3\.20-qa\.apk'
Open-ConfirmDialog
Accept-SystemDialog
Start-Sleep -Seconds 12
$afterSuccess = Get-PackageState
Save-Text '40-after-success-package.json' ($afterSuccess | ConvertTo-Json -Depth 6) | Out-Null
Save-Logcat '40-logcat-success'
Capture-DataState '41-data-after-success'
Save-Screen '42-after-success'

# VPN traffic if the AVD/stand is present. Never claim tunnel success without echo.
if (-not $SkipVpn) {
    try {
        $echo = Test-VpnTraffic
        Save-Text '50-vpn-echo.txt' $echo | Out-Null
    } catch {
        Save-Text '50-vpn-error.txt' $_.Exception.Message | Out-Null
    }
}

Save-Text '99-summary.json' (@{
    run_id = $RunId
    finished = (Get-Date).ToString('o')
    baseline = $baselineState
    after_cancel = $afterCancel
    after_success = $afterSuccess
    final_apk_sha256 = $finalHash
    baseline_apk_sha256 = $baselineHash
    manifest_sha256 = $manifestHash
    sequence = $payload.sequence
} | ConvertTo-Json -Depth 8) | Out-Null
Write-Host "android run: $runRoot"
