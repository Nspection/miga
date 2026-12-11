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
    [string]$AdminAssets = '',
    [string]$ApkSigner = ''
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
if ([string]::IsNullOrWhiteSpace($RepoRoot)) { $RepoRoot = Split-Path (Split-Path -Parent $PSCommandPath) -Parent }
$android = Join-Path $RepoRoot 'miga_android'
if (!(Test-Path -LiteralPath (Join-Path $android 'gradlew.bat'))) { throw 'miga_android/gradlew.bat not found' }

$arguments = @('--offline', ':app:assembleRelease',
    "-PmigaUpdateSourceOrigin=$origin", "-PmigaVersionCode=$VersionCode", "-PmigaVersionName=$VersionName",
    '-PmigaQaRelease=true')
if ($AdminAssets) { $arguments += "-PmigaAdminAssets=$AdminAssets" }
Push-Location $android
try {
    & .\gradlew.bat @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Gradle release build failed' }
} finally {
    Pop-Location
}

$built = Get-ChildItem -Path (Join-Path $android 'app\build\outputs\apk\release') -Filter '*.apk' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (!$built) { throw 'No release APK was produced' }
$out = [IO.Path]::GetFullPath($OutApk)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $out) | Out-Null
Copy-Item -LiteralPath $built.FullName -Destination $out -Force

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
if ($ApkSigner -and (Test-Path -LiteralPath $ApkSigner)) {
    # One signer, the expected release certificate, not debuggable: the same identity as the
    # shared release APK of this version (otherwise Android rejects the update).
    $verify = & $ApkSigner verify --print-certs $out 2>&1
    if ($LASTEXITCODE -ne 0) { throw "apksigner verify failed: $verify" }
    $certificate = ($verify | Select-String 'SHA-256 digest' | Select-Object -First 1).ToString().Trim()
}

[pscustomobject]@{
    apk = $out
    update_source = $origin
    version_code = $VersionCode
    version_name = $VersionName
    signer_certificate = $certificate
    sha256 = (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant()
    size = (Get-Item -LiteralPath $out).Length
    note = 'The personalized APK must keep the shared release signer and versionCode; updates are installed from the shared signed manifest.'
} | ConvertTo-Json -Depth 4
