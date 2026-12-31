#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$SiteOrigin,
    [Parameter(Mandatory)][string]$GitHubReleaseDir,
    # Trusted v2_manifest_sha256 from the original publish-v2 summary.
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ManifestSha256,
    [Parameter(Mandatory)][string]$KeyFile,
    [Parameter(Mandatory)][string]$Msi,
    [switch]$FullPortal,
    [string]$CertificateThumbprint,
    [string]$ServerAssets,
    [string]$ApkSigner,
    [string]$Cli = "$PSScriptRoot/../update-manifest/src/Miga.UpdateManifest.Cli/bin/Release/net10.0/miga-update.exe"
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/release-version.ps1"
. (Join-Path $PSScriptRoot 'site-bundle.ps1')
$dir = (Resolve-Path -LiteralPath $GitHubReleaseDir).Path
$manifest = Join-Path $dir 'manifest.json'
$mode = if ($FullPortal) { 'full' } else { 'light' }
$ManifestSha256 = $ManifestSha256.ToLowerInvariant()
if (!(Test-Path -LiteralPath $KeyFile -PathType Leaf)) { throw 'Signing key not found' }
$work = Join-Path ([IO.Path]::GetTempPath()) ("miga-site-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $snapshot = Join-Path $work 'manifest.json'
    Copy-Item -LiteralPath $manifest -Destination $snapshot
    if ((Get-FileHash -LiteralPath $snapshot).Hash -ne $ManifestSha256) { throw 'Shared manifest hash mismatch' }
    $inspection = & $Cli inspect --manifest $snapshot
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect shared manifest' }
    $payload = ($inspection | ConvertFrom-Json).payload
    if ($payload.schema -ne 2 -or $payload.revoked -or !$payload.windows -or !$payload.android) {
        throw 'Expected an active schema-2 release for both platforms'
    }
    if ($payload.windows.path -cnotmatch '^/update/releases/([0-9]{1,5}(?:\.[0-9]{1,5}){2,3})/[^/]+\.msi$') {
        throw 'Invalid Windows release path'
    }
    $release = $Matches[1]
    if ($payload.windows.product_version -cne $release -or
        !$payload.android.path.StartsWith("/update/releases/$release/", [StringComparison]::Ordinal)) {
        throw 'Inconsistent release versions'
    }
    Assert-MigaReleaseVersion $release $payload.channel $payload.android
    if ($payload.channel -eq 'stable' -and !$ServerAssets) { throw 'Stable requires reviewed server assets' }
    $msiInput = Join-Path $work 'source.msi'
    Copy-Item -LiteralPath $Msi -Destination $msiInput
    if ((Get-FileHash -LiteralPath $msiInput).Hash -ne $payload.windows.sha256) {
        throw 'MSI does not match shared manifest'
    }

    foreach ($site in $SiteOrigin) {
        $origin = $site.Trim().ToLowerInvariant() -replace '(:443)?/?$', '' -replace '\.$', ''
        if ($origin -cnotmatch '^https://[a-z0-9][a-z0-9.-]{0,251}[a-z0-9]$' -or
            ([uri]$origin).Host -cne $origin.Substring(8)) { throw "Invalid site origin: $site" }
        $digest = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($origin))
        $hash = [Convert]::ToHexString($digest).ToLowerInvariant()
        $asset = Join-Path $dir "miga-site-$hash-$mode.zip"
        if (Test-Path -LiteralPath $asset) { throw "Asset already exists: $asset" }
        $stage = Join-Path $work $hash
        New-Item -ItemType Directory -Path $stage | Out-Null
        $msiPath = Join-Path $stage "MIGA-$release-$mode.msi"
        $apkPath = Join-Path $stage "MIGA-$release-$mode.apk"
        $seed = @{ UpdateSource = $origin; FullPortal = $FullPortal.IsPresent }
        $windows = & "$PSScriptRoot/personalize-msi.ps1" @seed -Msi $msiInput -OutFile $msiPath `
            -CertificateThumbprint $CertificateThumbprint | ConvertFrom-Json
        if ($windows.product_version -cne $release) { throw 'MSI product version mismatch' }
        $android = & "$PSScriptRoot/personalize-apk.ps1" @seed -OutApk $apkPath `
            -VersionCode $payload.android.version_code -VersionName $payload.android.version_name `
            -UpdateChannel $payload.channel -ServerAssets $ServerAssets -ApkSigner $ApkSigner | ConvertFrom-Json
        if (($android.signer_certificate -split ': ')[-1] -ne $payload.android.signer_sha256) {
            throw 'APK signer does not match shared manifest'
        }
        Assert-MigaPackageVersions $msiPath $apkPath $release $payload.android
        $installers = foreach ($platform in 'windows', 'android') {
            $result, $path = if ($platform -eq 'windows') { $windows, $msiPath } else { $android, $apkPath }
            $file = Get-Item -LiteralPath $path
            if ($result.update_source -cne $origin -or $result.full_portal -ne $FullPortal.IsPresent -or
                $file.Length -lt 1 -or $file.Length -gt 250MB -or (Get-FileHash -LiteralPath $path).Hash -ne $result.sha256) {
                throw "Invalid personalized installer: $platform"
            }
            [ordered]@{ platform = $platform; name = $file.Name; size = $file.Length; sha256 = $result.sha256 }
        }
        $bundle = New-MigaSiteBundle -Cli $Cli -KeyFile $KeyFile -KeyId $payload.key_id -Out $stage `
            -Channel $payload.channel -Sequence $payload.sequence -Release $release -SiteOrigin $origin `
            -ManifestSha256 $ManifestSha256 -Installers $installers
        $temp = Join-Path $dir ('.site-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            $zip = [IO.Compression.ZipFile]::Open($temp, 'Create')
            try {
                foreach ($path in $bundle, $msiPath, $apkPath) {
                    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                        $zip, $path, [IO.Path]::GetFileName($path), 'NoCompression')
                }
            } finally { $zip.Dispose() }
            if ((Get-FileHash -LiteralPath $manifest).Hash -ne $ManifestSha256) { throw 'Shared manifest changed' }
            [IO.File]::Move($temp, $asset)
        } finally {
            if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
        }
        [pscustomobject]@{ origin = $origin; mode = $mode; asset = $asset; authenticode = $windows.authenticode }
    }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
