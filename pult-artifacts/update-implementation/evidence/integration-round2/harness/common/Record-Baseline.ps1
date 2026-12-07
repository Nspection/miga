#Requires -Version 5.1
<#
.SYNOPSIS
  Records the exact acceptance baseline (commit, package SHA-256, versions,
  environment) for integration-round2. Read-only: never installs anything.
.DESCRIPTION
  All outputs go under -OutDir. Credentials are used only to query the
  disposable Windows VM and are never written to evidence.
#>
[CmdletBinding()]
param(
    [string]$Root = 'D:\miga-dev',
    [string]$PackageDir = 'pult-artifacts\update-implementation\final-site\update',
    [string]$OutDir = 'pult-artifacts\update-implementation\evidence\integration-round2\baseline',
    [string]$Commit = '',
    [string]$VmName = 'MIGA-Stage0-20261206',
    [string]$VmUser = 'pultqa',
    [string]$VmPassword = '',
    [string]$Adb = 'C:\Users\buglo\AppData\Local\Android\Sdk\platform-tools\adb.exe',
    [string]$Aapt2 = 'C:\Users\buglo\AppData\Local\Android\Sdk\build-tools\36.0.0\aapt2.exe',
    [string]$ApkSigner = 'C:\Users\buglo\AppData\Local\Android\Sdk\build-tools\36.0.0\apksigner.bat',
    [string]$Keyring = 'Build\stage1-codex-review\pinned-public-keyring.json'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'

function Resolve-UnderRoot([string]$Path) {
    if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
    return (Join-Path $Root $Path)
}

function Get-Sha256([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-MsiInfo([string]$Path) {
    $wi = New-Object -ComObject WindowsInstaller.Installer
    $db = $wi.OpenDatabase($Path, 0)
    $props = @{}
    $view = $db.OpenView('SELECT Property, Value FROM Property')
    $null = $view.Execute()
    while ($row = $view.Fetch()) { $props[$row.StringData(1)] = $row.StringData(2) }
    $null = $view.Close()
    $summary = @{}
    try {
        $si = $wi.SummaryInformation($Path, 0)
        foreach ($pid in @(1,2,3,4,5,7,9,12,13,14,18)) {
            try {
                $v = $si.Property($pid)
                if ($null -ne $v -and "$v" -ne '') { $summary["$pid"] = "$v" }
            } catch { }
        }
    } catch { }
    $null = $db.Commit()
    [pscustomobject]@{
        product_name    = $props['ProductName']
        product_version = $props['ProductVersion']
        product_code    = $props['ProductCode']
        upgrade_code    = $props['UpgradeCode']
        manufacturer    = $props['Manufacturer']
        language        = $props['ProductLanguage']
        summary         = $summary
        properties      = $props
    }
}

function Get-ApkInfo([string]$Path) {
    $badging = @()
    if (Test-Path -LiteralPath $Aapt2) {
        $badging = @(& $Aapt2 dump badging $Path 2>&1 | ForEach-Object { "$_" })
    }
    $signer = @()
    if (Test-Path -LiteralPath $ApkSigner) {
        $signer = @(& $ApkSigner verify --print-certs $Path 2>&1 | ForEach-Object { "$_" })
    }
    $verbose = @()
    if (Test-Path -LiteralPath $ApkSigner) {
        $verbose = @(& $ApkSigner verify --verbose $Path 2>&1 | ForEach-Object { "$_" })
    }
    $packageLine = $badging | Where-Object { $_ -match '^package:' } | Select-Object -First 1
    $versionCode = $null; $versionName = $null; $minSdk = $null; $targetSdk = $null
    if ($packageLine -match "versionCode='([^']+)'") { $versionCode = $Matches[1] }
    if ($packageLine -match "versionName='([^']+)'") { $versionName = $Matches[1] }
    $sdkLine = $badging | Where-Object { $_ -match '^minSdkVersion:' } | Select-Object -First 1
    if ($sdkLine -match "minSdkVersion:'([^']+)'") { $minSdk = $Matches[1] }
    if (-not $minSdk) {
        $sdkLine = $badging | Where-Object { $_ -match '^sdkVersion:' } | Select-Object -First 1
        if ($sdkLine -match "sdkVersion:'([^']+)'") { $minSdk = $Matches[1] }
    }
    $targetLine = $badging | Where-Object { $_ -match '^targetSdkVersion:' } | Select-Object -First 1
    if ($targetLine -match "targetSdkVersion:'([^']+)'") { $targetSdk = $Matches[1] }
    $certLine = $signer | Where-Object { $_ -match 'certificate SHA-256 digest:' } | Select-Object -First 1
    $certSha256 = $null
    if ($certLine -match 'digest:\s*([0-9a-fA-F]+)') { $certSha256 = $Matches[1].ToLowerInvariant() }
    [pscustomobject]@{
        package_line = $packageLine
        version_code = $versionCode
        version_name = $versionName
        min_sdk = $minSdk
        target_sdk = $targetSdk
        debuggable = [bool]($badging | Where-Object { $_ -match 'application-debuggable' })
        request_install_packages = [bool]($badging | Where-Object { $_ -match 'REQUEST_INSTALL_PACKAGES' })
        certificate_sha256 = $certSha256
        signer_count = @($signer | Where-Object { $_ -match '^Signer #\d+ certificate DN:' }).Count
        signer_output = $signer
        verify_verbose = $verbose
        badging = $badging
    }
}

function Invoke-GuestProbe([string]$Command) {
    $vb = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
    if (-not (Test-Path -LiteralPath $vb) -or [string]::IsNullOrEmpty($VmPassword)) { return $null }
    $args = @(
        'guestcontrol', $VmName, 'run',
        '--exe', 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe',
        '--username', $VmUser, '--password', $VmPassword,
        '--wait-stdout', '--wait-stderr', '--timeout', '60000',
        '--', '-NoProfile', '-Command', $Command
    )
    $out = & $vb @args 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ exit = $LASTEXITCODE; output = ($out -join "`n") }
}

function Invoke-Adb([string[]]$Arguments) {
    if (-not (Test-Path -LiteralPath $Adb)) { return $null }
    $out = & $Adb @Arguments 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ exit = $LASTEXITCODE; output = ($out -join "`n") }
}

$rootAbs = (Resolve-Path -LiteralPath $Root).Path
$pkgDirAbs = Resolve-UnderRoot $PackageDir
$outAbs = Resolve-UnderRoot $OutDir
New-Item -ItemType Directory -Force -Path $outAbs | Out-Null

$msi = Join-Path $pkgDirAbs 'MIGA-1.3.36-x64.msi'
$apk = Join-Path $pkgDirAbs 'MIGA-1.3.19-qa.apk'
$manifest = Join-Path $pkgDirAbs 'manifest.json'
$sums = Join-Path $pkgDirAbs 'SHA256SUMS.txt'
$payloadFile = Join-Path $pkgDirAbs 'payload.json'

$head = (& git -C $rootAbs rev-parse HEAD 2>&1 | Out-String).Trim()
$branch = (& git -C $rootAbs rev-parse --abbrev-ref HEAD 2>&1 | Out-String).Trim()
$status = @(& git -C $rootAbs status --porcelain 2>&1 | ForEach-Object { "$_" })
$log = @(& git -C $rootAbs log --oneline -5 2>&1 | ForEach-Object { "$_" })
$headCommittedAt = (& git -C $rootAbs show -s --format=%cI HEAD 2>&1 | Out-String).Trim()
$rangeLog = @(& git -C $rootAbs log --oneline 3f7721f..HEAD 2>&1 | ForEach-Object { "$_" })
$diffRange = @(& git -C $rootAbs diff --stat 3f7721f..HEAD 2>&1 | ForEach-Object { "$_" })
$trackedDirty = @($status | Where-Object { $_ -notmatch '^\?\?' })
$untracked = @($status | Where-Object { $_ -match '^\?\?' })

$files = [ordered]@{}
foreach ($f in @($msi, $apk, $manifest, $sums, $payloadFile,
                  (Join-Path $pkgDirAbs 'verify-windows.txt'),
                  (Join-Path $pkgDirAbs 'verify-android.txt'),
                  (Join-Path $pkgDirAbs 'https-smoke.txt'))) {
    $files[(Split-Path $f -Leaf)] = [ordered]@{
        path = $f
        exists = Test-Path -LiteralPath $f
        size = if (Test-Path -LiteralPath $f) { (Get-Item -LiteralPath $f).Length } else { $null }
        sha256 = Get-Sha256 $f
        last_write = if (Test-Path -LiteralPath $f) { (Get-Item -LiteralPath $f).LastWriteTime.ToString('o') } else { $null }
    }
}

$msiInfo = Get-MsiInfo $msi
$apkInfo = Get-ApkInfo $apk

$payload = $null
$manifestObj = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
$payloadJson = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([string]$manifestObj.payload))
$payload = $payloadJson | ConvertFrom-Json
$payload | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $outAbs 'manifest-payload.json') -Encoding UTF8

$sumsCheck = @()
if (Test-Path -LiteralPath $sums) {
    foreach ($line in Get-Content -LiteralPath $sums) {
        if ($line -notmatch '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') { continue }
        $expected = $Matches[1].ToLowerInvariant()
        $name = $Matches[2]
        $path = Join-Path $pkgDirAbs $name
        $actual = Get-Sha256 $path
        $sumsCheck += [ordered]@{ file = $name; expected = $expected; actual = $actual; ok = ($expected -eq $actual) }
    }
}

$migaUpdate = Join-Path $rootAbs 'tools\update-manifest\src\Miga.UpdateManifest.Cli\bin\Release\net10.0\miga-update.exe'
$verifyOut = @()
$verifyWindows = @()
$verifyAndroid = @()
if (Test-Path -LiteralPath $migaUpdate) {
    $keyringAbs = Resolve-UnderRoot $Keyring
    $contextWin = Join-Path $rootAbs 'pult-artifacts\update-implementation\key-unify\context-windows.json'
    $contextAnd = Join-Path $rootAbs 'pult-artifacts\update-implementation\key-unify\context-android.json'
    if (Test-Path -LiteralPath $keyringAbs) {
        $verifyWindows = @(& $migaUpdate verify --manifest $manifest --keyring $keyringAbs --context $contextWin `
                --now (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') --allowed-host localhost --artifact $msi 2>&1 |
                ForEach-Object { "$_" })
        $verifyOut += [ordered]@{ context = 'windows'; exit = $LASTEXITCODE; output = $verifyWindows }
        $verifyAndroid = @(& $migaUpdate verify --manifest $manifest --keyring $keyringAbs --context $contextAnd `
                --now (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') --allowed-host localhost --artifact $apk 2>&1 |
                ForEach-Object { "$_" })
        $verifyOut += [ordered]@{ context = 'android'; exit = $LASTEXITCODE; output = $verifyAndroid }
    }
}

$vmInfo = $null
$vb = 'C:\Program Files\Oracle\VirtualBox\VBoxManage.exe'
if (Test-Path -LiteralPath $vb) {
    $vmList = @(& $vb list vms 2>&1 | ForEach-Object { "$_" })
    $vmDetail = @(& $vb showvminfo $VmName --machinereadable 2>&1 | ForEach-Object { "$_" })
    $snapshots = @(& $vb snapshot $VmName list 2>&1 | ForEach-Object { "$_" })
    $guest = Invoke-GuestProbe @'
$ErrorActionPreference='SilentlyContinue'
$arp = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' | Where-Object { $_.DisplayName -eq 'M.I.G.A.' } | Select-Object DisplayVersion,PSChildName
$install='C:\Program Files\M.I.G.A'
[ordered]@{
  when=(Get-Date).ToString('o')
  session=(Get-Process -Id $PID).SessionId
  admin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
  arp=@($arp)
  service=(sc.exe query MigaClient 2>&1 | Out-String)
  processes=@(Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object Id,SessionId,StartTime)
  hashes=@('MIGA.exe','miga_client.exe','WinDivert64.sys','config.json' | ForEach-Object { @{name=$_; sha256=if(Test-Path (Join-Path $install $_)){(Get-FileHash (Join-Path $install $_) -Algorithm SHA256).Hash}else{$null}} })
  state=if(Test-Path 'C:\ProgramData\MIGA\updates\state.json'){Get-Content 'C:\ProgramData\MIGA\updates\state.json' -Raw}else{$null}
  sequence=if(Test-Path 'C:\ProgramData\MIGA\updates\sequence.json'){Get-Content 'C:\ProgramData\MIGA\updates\sequence.json' -Raw}else{$null}
  ca_log_tail=@(if(Test-Path 'C:\ProgramData\MIGA\updates\ca.log'){[IO.File]::ReadAllLines('C:\ProgramData\MIGA\updates\ca.log') | Select-Object -Last 12}else{@()})
} | ConvertTo-Json -Depth 6
'@
    $vmInfo = [ordered]@{
        vbox_version = (& $vb --version 2>&1 | Out-String).Trim()
        vms = $vmList
        state = ($vmDetail | Where-Object { $_ -match '^VMState=' } | Select-Object -First 1)
        snapshot_name = ($vmDetail | Where-Object { $_ -match '^SnapshotName=' } | Select-Object -First 1)
        snapshots = $snapshots
        guest_probe = $guest
    }
}

$adbOut = [ordered]@{}
$device = Invoke-Adb @('devices','-l')
$adbOut.devices = $device.output
if ($device.exit -eq 0) {
    $adbOut.avd = (Invoke-Adb @('-s','emulator-5554','shell','getprop','ro.boot.qemu.avd_name')).output
    $adbOut.api = (Invoke-Adb @('-s','emulator-5554','shell','getprop','ro.build.version.sdk')).output
    $adbOut.release = (Invoke-Adb @('-s','emulator-5554','shell','getprop','ro.build.version.release')).output
    $adbOut.boot_completed = (Invoke-Adb @('-s','emulator-5554','shell','getprop','sys.boot_completed')).output
    $adbOut.package = (Invoke-Adb @('-s','emulator-5554','shell','dumpsys','package','org.miga.android')).output
    $adbOut.pm_path = (Invoke-Adb @('-s','emulator-5554','shell','pm','path','org.miga.android')).output
    $adbOut.appops = (Invoke-Adb @('-s','emulator-5554','shell','appops','get','org.miga.android','REQUEST_INSTALL_PACKAGES')).output
    $adbOut.snapshots = (Invoke-Adb @('-s','emulator-5554','emu','avd','snapshot','list')).output
    $adbOut.package_verifier = (Invoke-Adb @('-s','emulator-5554','shell','settings','get','global','package_verifier_enable')).output
    $adbOut.verifier_adb = (Invoke-Adb @('-s','emulator-5554','shell','settings','get','global','verifier_verify_adb_installs')).output
}
$adbVersion = if (Test-Path -LiteralPath $Adb) { (& $Adb version 2>&1 | Out-String).Trim() } else { $null }

$environment = [ordered]@{
    recorded_at = (Get-Date).ToString('o')
    host = $env:COMPUTERNAME
    user = $env:USERNAME
    os = (Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber,OSArchitecture)
    powershell = $PSVersionTable.PSVersion.ToString()
    root = $rootAbs
    git = [ordered]@{
        branch = $branch
        head = $head
        head_committed_at = $headCommittedAt
        requested_commit = $Commit
        base = '3f7721f'
        range_3f7721f_head = $rangeLog
        range_diffstat = $diffRange
        short_log = $log
        status = $status
        tracked_dirty = $trackedDirty
        untracked_count = $untracked.Count
    }
    packages = $files
    msi = $msiInfo
    apk = $apkInfo
    manifest = [ordered]@{
        sha256 = Get-Sha256 $manifest
        envelope_schema = $manifestObj.schema
        payload_sha256 = (Get-Sha256 (Join-Path $outAbs 'manifest-payload.json'))
        sequence = $payload.sequence
        channel = $payload.channel
        key_id = $payload.key_id
        generated_at = $payload.generated_at
        not_before = $payload.not_before
        not_after = $payload.not_after
        windows = $payload.windows
        android = $payload.android
    }
    sha256sums = $sumsCheck
    verify = $verifyOut
    vm = $vmInfo
    android = $adbOut
    adb_version = $adbVersion
    notes = @(
        'Baseline only. No package was installed on the host.',
        'Windows VM and Android AVD are disposable test targets.',
        'The current packages are the pre-final round2 baseline; final packages must be re-recorded when supplied.',
        'Package file timestamps must be compared with the final commit date before claiming provenance.'
    )
}

$environment | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $outAbs 'baseline.json') -Encoding UTF8

# Human-readable companions.
@(
    "branch=$branch",
    "head=$head",
    "head_committed_at=$headCommittedAt",
    "requested_commit=$Commit",
    "base=3f7721f",
    "tracked_dirty_count=$($trackedDirty.Count)",
    "untracked_count=$($untracked.Count)",
    "",
    "commits 3f7721f..HEAD:",
    ($rangeLog -join [Environment]::NewLine)
) | Set-Content -LiteralPath (Join-Path $outAbs 'git.txt') -Encoding UTF8
$status | Set-Content -LiteralPath (Join-Path $outAbs 'git-status.txt') -Encoding UTF8

$pkgLines = foreach ($name in $files.Keys) {
    $f = $files[$name]
    if ($f.sha256) { "$($f.sha256) *$name" }
}
$pkgLines | Set-Content -LiteralPath (Join-Path $outAbs 'packages.sha256') -Encoding UTF8

@(
    "MSI ProductName=$($msiInfo.product_name)",
    "MSI ProductVersion=$($msiInfo.product_version)",
    "MSI ProductCode=$($msiInfo.product_code)",
    "MSI UpgradeCode=$($msiInfo.upgrade_code)",
    "MSI ProductLanguage=$($msiInfo.language)",
    "MSI Summary Title=$($msiInfo.summary['2'])",
    "APK package=$($apkInfo.package_line)",
    "APK versionCode=$($apkInfo.version_code)",
    "APK versionName=$($apkInfo.version_name)",
    "APK minSdk=$($apkInfo.min_sdk)",
    "APK targetSdk=$($apkInfo.target_sdk)",
    "APK debuggable=$($apkInfo.debuggable)",
    "APK signer_sha256=$($apkInfo.certificate_sha256)",
    "APK signer_count=$($apkInfo.signer_count)",
    "Manifest sequence=$($payload.sequence)",
    "Manifest key_id=$($payload.key_id)",
    "Manifest windows.product_version=$($payload.windows.product_version)",
    "Manifest windows.app_sha256=$($payload.windows.app_sha256)",
    "Manifest windows.service_sha256=$($payload.windows.service_sha256)",
    "Manifest windows.windivert_sha256=$($payload.windows.windivert_sha256)",
    "Manifest android.version_code=$($payload.android.version_code)",
    "Manifest android.version_name=$($payload.android.version_name)",
    "Manifest android.signer_sha256=$($payload.android.signer_sha256)"
) | Set-Content -LiteralPath (Join-Path $outAbs 'versions.txt') -Encoding UTF8

@(
    "recorded_at=$($environment.recorded_at)",
    "vbox=$(if($vmInfo){$vmInfo.vbox_version})",
    "vm=$VmName",
    "vm_state=$(if($vmInfo){$vmInfo.state})",
    "vm_snapshot=$(if($vmInfo){$vmInfo.snapshot_name})",
    "adb=$adbVersion",
    "avd=$(if($adbOut.avd){$adbOut.avd.Trim()})",
    "api=$(if($adbOut.api){$adbOut.api.Trim()})"
) | Set-Content -LiteralPath (Join-Path $outAbs 'environment.txt') -Encoding UTF8

if ($verifyOut.Count -gt 0) {
    $verifyOut | ForEach-Object { "$($_.context): exit=$($_.exit) :: $($_.output -join ' ')" } |
        Set-Content -LiteralPath (Join-Path $outAbs 'verify.txt') -Encoding UTF8
}

Write-Host "baseline written to $outAbs"
Write-Host "head=$head branch=$branch"
Write-Host "MSI=$($files['MIGA-1.3.36-x64.msi'].sha256) version=$($msiInfo.product_version)"
Write-Host "APK=$($files['MIGA-1.3.19-qa.apk'].sha256) versionCode=$($apkInfo.version_code) versionName=$($apkInfo.version_name)"
Write-Host "manifest=$($environment.manifest.sha256) sequence=$($payload.sequence)"
$verifyOut | ForEach-Object { Write-Host "verify $($_.context): exit=$($_.exit) $($_.output -join ' ')" }
