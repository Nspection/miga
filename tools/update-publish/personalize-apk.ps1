[CmdletBinding()]
param(
    # MIGA-1 reference APK personalizer (D5). The seed is a build-configuration value
    # (BuildConfig.UPDATE_SOURCE_ORIGIN), so personalization is a Gradle build of the SAME
    # commit with the same versionCode/versionName/applicationId and the SAME release key.
    # This script is a documented wrapper for the MIGA signing system: it never carries a key
    # itself (the four MIGA_RELEASE_* environment variables are provided by that system).
    [Parameter(Mandatory)][string]$UpdateSource,
    [Parameter(Mandatory)][string]$OutApk,
    [Parameter(Mandatory)][int]$VersionCode,
    [Parameter(Mandatory)][string]$VersionName,
    [string]$RepoRoot = '',
    [Alias('AdminAssets')][string]$ServerAssets = '',
    [string]$ApkSigner = '',
    [ValidateSet('qa','stable')][string]$UpdateChannel = 'qa',
    # Opt in only for a site that serves both /api.php and the update manifest.
    [switch]$FullPortal
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$origin = $UpdateSource.Trim().TrimEnd('/')
if ($origin -notmatch '^https://[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])$') {
    throw 'UpdateSource must be an https origin without path, port or userinfo'
}
if ($VersionCode -lt 1) { throw 'VersionCode must be positive' }
$signing = @('MIGA_RELEASE_STORE_FILE', 'MIGA_RELEASE_STORE_PASSWORD', 'MIGA_RELEASE_KEY_ALIAS', 'MIGA_RELEASE_KEY_PASSWORD')
$missing = $signing | Where-Object { [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($_)) }
if ($missing) {
    throw ('Personalization is performed only by the MIGA signing system: missing ' +
        ($missing -join ', ') + '. Production/QA release keys are never passed through this repository.')
}
if (!(Test-Path -LiteralPath $env:MIGA_RELEASE_STORE_FILE)) { throw 'MIGA_RELEASE_STORE_FILE does not exist' }
if ([string]::IsNullOrWhiteSpace($RepoRoot)) { $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path }
$android = Join-Path $RepoRoot 'miga_android'
if (!(Test-Path -LiteralPath (Join-Path $android 'gradlew.bat'))) { throw 'miga_android/gradlew.bat not found' }

# Older Gradle projects silently ignore unknown -P values.
if ($FullPortal -and !(Select-String -LiteralPath (Join-Path $android 'app/build.gradle.kts') -SimpleMatch '"FULL_PORTAL"' -Quiet)) {
    throw 'This Android project does not support a full portal seed'
}

$arguments = @('--offline', ':app:assembleRelease',
    "-PmigaUpdateSourceOrigin=$origin", "-PmigaFullPortal=$($FullPortal.IsPresent.ToString().ToLowerInvariant())", "-PmigaVersionCode=$VersionCode", "-PmigaVersionName=$VersionName",
    "-PmigaQaRelease=$(($UpdateChannel -eq 'qa').ToString().ToLowerInvariant())")
if ($ServerAssets) {
    $assets = (Resolve-Path -LiteralPath $ServerAssets).Path
    if (!(Test-Path -LiteralPath (Join-Path $assets 'vpn-server/server-bundle.dat'))) {
        throw 'Expected the 1.4 VPN archive in vpn-server/server-bundle.dat'
    }
    $arguments += "-PmigaServerAssets=$assets"
}
. (Join-Path $RepoRoot 'build-support.ps1')
$work = New-MigaBuildWorkspace $RepoRoot
$previous = $env:MIGA_ANDROID_WORKSPACE
try {
    $env:MIGA_ANDROID_WORKSPACE = $work
    Push-Location $android
    try {
        & .\gradlew.bat --project-cache-dir (Join-Path $work 'cache') --no-daemon "-Pkotlin.project.persistent.dir=$work\kotlin" @arguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Gradle release build failed' }
    } finally { Pop-Location }

    $built = @(Get-ChildItem -Path (Join-Path $work 'app\outputs\apk\release') -Filter '*.apk' -File)
    if ($built.Count -ne 1) { throw 'Expected one release APK' }
    $built = $built[0]
    $out = [IO.Path]::GetFullPath($OutApk)
    if (!$ApkSigner) {
        $sdk = $env:ANDROID_HOME
        if (!$sdk) { $sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
        $candidate = Join-Path $sdk 'build-tools'
        if (Test-Path $candidate) {
            $ApkSigner = Get-ChildItem -Path $candidate -Directory | Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName 'apksigner.bat' } | Where-Object { Test-Path $_ } |
                Select-Object -First 1
        }
    }
    $certificate = $null
    if (!$ApkSigner -or !(Test-Path -LiteralPath $ApkSigner)) { throw 'apksigner is required' }
    # The signing system compares the printed certificate with the shared release certificate.
    $verify = & $ApkSigner verify --print-certs $built.FullName 2>&1
    if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed: $verify" }
    $digests = @($verify | Select-String '^Signer #\d+ certificate SHA-256 digest:')
    if ($digests.Count -ne 1) { throw 'Expected one APK signer' }
    $certificate = $digests[0].ToString().Trim()
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $out) | Out-Null
    Copy-Item -LiteralPath $built.FullName -Destination $out -Force
} finally {
    $env:MIGA_ANDROID_WORKSPACE = $previous
    Remove-MigaBuildWorkspace $work
}

[pscustomobject]@{
    apk = $out
    update_source = $origin
    full_portal = $FullPortal.IsPresent
    version_code = $VersionCode
    version_name = $VersionName
    signer_certificate = $certificate
    sha256 = (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant()
    size = (Get-Item -LiteralPath $out).Length
    note = 'The personalized APK must keep the shared release signer and versionCode; updates are installed from the shared signed manifest.'
} | ConvertTo-Json -Depth 4
