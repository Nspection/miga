[CmdletBinding()]
param(
    # MIGA-1 reference publisher (D1/D5/D6): builds the schema-2 update manifest, the
    # official v1+v2 pair, the signed site-bundle and the site folder layout for one release.
    [Parameter(Mandatory)][string]$KeyFile,
    [Parameter(Mandatory)][string]$KeyId,
    [Parameter(Mandatory)][string]$PayloadTemplate,
    [Parameter(Mandatory)][long]$Sequence,
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][string]$Release,
    [string]$Channel = 'qa',
    [string]$WindowsPackage,
    [string]$AndroidPackage,
    [string]$MspPackage,
    [string]$BaseProductVersion,
    [string]$PrimaryMsi,
    [string]$PrimaryApk,
    [string]$SiteOrigin = 'https://localhost:18443',
    # Test stand only: allows the local stand origin with an explicit port.
    [switch]$AllowLocalOrigin,
    [string]$NotesRu,
    [string]$Cli = '',
    [switch]$NoV1,
    [switch]$NoSiteBundle,
    [string]$GitHubReleaseDir,
    [string]$IssuerOrigin = $env:MIGA_ISSUER_ORIGIN,
    [string[]]$FullPortalOrigins,
    [string[]]$LightMirrorOrigins,
    [string]$ServerAssets,
    [string]$ApkSigner,
    [string]$CertificateThumbprint
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (($PrimaryMsi -or $PrimaryApk) -and ($NoSiteBundle -or !$PrimaryMsi -or !$PrimaryApk -or
        $PrimaryMsi -cnotmatch '[.]msi$' -or $PrimaryApk -cnotmatch '[.]apk$')) {
    throw 'Site publication requires both -PrimaryMsi and -PrimaryApk. Use -NoSiteBundle for mirror releases.'
}
if (!(Test-Path -LiteralPath $KeyFile)) { throw "key file not found: $KeyFile" }
if ($Release -notmatch '^[0-9]{1,5}(\.[0-9]{1,5}){2,3}$') { throw 'Release must be a product version' }
if ($Channel -notin @('qa', 'stable')) { throw 'Channel must be qa or stable' }
if ($AllowLocalOrigin) {
    if ($SiteOrigin -notmatch '^https://localhost:[0-9]{2,5}$') {
        throw '-AllowLocalOrigin expects https://localhost:<port> for the developer stand'
    }
} elseif ($SiteOrigin -notmatch '^https://[a-z0-9]([a-z0-9.-]{0,251}[a-z0-9])$') {
    throw 'SiteOrigin must be an https origin without path, port or userinfo'
}
if ([string]::IsNullOrWhiteSpace($Cli)) {
    $Cli = Join-Path (Split-Path -Parent $PSCommandPath) '..\update-manifest\src\Miga.UpdateManifest.Cli\bin\Release\net10.0\miga-update.exe'
}
if (!(Test-Path -LiteralPath $Cli)) { throw 'Build tools/update-manifest first (dotnet build -c Release) or pass -Cli.' }

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Get-Size([string]$Path) { (Get-Item -LiteralPath $Path).Length }
function Get-Now { [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ') }

if (!$IssuerOrigin -and $GitHubReleaseDir -and !$AllowLocalOrigin -and
    !$PSBoundParameters.ContainsKey('FullPortalOrigins') -and
    !$PSBoundParameters.ContainsKey('LightMirrorOrigins')) {
    $targets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'sites.json') -Raw | ConvertFrom-Json
    $FullPortalOrigins = $targets.full
    $LightMirrorOrigins = $targets.light
}
if (($FullPortalOrigins -or $LightMirrorOrigins) -and !$GitHubReleaseDir) {
    throw 'Personalized site lists require -GitHubReleaseDir'
}
if ($GitHubReleaseDir) {
    $githubDir = [IO.Path]::GetFullPath($GitHubReleaseDir)
    if (Test-Path -LiteralPath $githubDir) { throw "Choose a new GitHub release directory: $githubDir" }
}
$out = [IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $out | Out-Null
$releases = Join-Path $out "update\releases\$Release"
$manifestDir = Join-Path $out "update\$Channel\v2"
New-Item -ItemType Directory -Force -Path $releases, $manifestDir | Out-Null

$payload = Get-Content -LiteralPath $PayloadTemplate -Raw -Encoding UTF8 | ConvertFrom-Json
$payload.schema = 2
$payload.purpose = 'miga-update-manifest-v2'
$payload.channel = $Channel
$payload.key_id = $KeyId
$payload.sequence = $Sequence
$payload.generated_at = Get-Now
$payload.not_before = ([DateTimeOffset]::UtcNow.AddMinutes(-5)).ToString('yyyy-MM-ddTHH:mm:ssZ')
$payload.not_after = ([DateTimeOffset]::UtcNow.AddDays(30)).ToString('yyyy-MM-ddTHH:mm:ssZ')
if ($NotesRu) {
    if ($payload.windows) { $payload.windows.notes_ru = $NotesRu }
    if ($payload.android) { $payload.android.notes_ru = $NotesRu }
}

# Paths are origin-relative (D1): /update/releases/<version>/<file>.
function Copy-Shared([string]$Path, [string]$Extension) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "package not found: $Path" }
    $name = Split-Path -Leaf $Path
    if ([IO.Path]::GetExtension($name) -ne $Extension) { throw "expected a $Extension package: $name" }
    $target = Join-Path $releases $name
    Copy-Item -LiteralPath $Path -Destination $target -Force
    $hash = Get-Sha256 $target
    if ((Get-Sha256 $Path) -ne $hash) { throw "package hash changed while staging: $name" }
    return [pscustomobject]@{
        name = $name; size = Get-Size $target; sha256 = $hash
        path = "/update/releases/$Release/$name"
    }
}

. "$PSScriptRoot/release-version.ps1"
if ($GitHubReleaseDir) {
    Assert-MigaReleaseVersion $Release $Channel $payload.android
    foreach ($package in $WindowsPackage, $AndroidPackage) {
        $name = [IO.Path]::GetFileName($package)
        if ($name -match '^MIGA-([0-9]+(?:[.][0-9]+){2,3})(?:-|[.](?:msi|apk)$)' -and $Matches[1] -cne $Release) {
            throw "Package name $name does not match release $Release"
        }
    }
    if ($PrimaryMsi) { Assert-MigaSiteNames $Release $PrimaryMsi $PrimaryApk }
}
$shared = @()
if (!$WindowsPackage -and !$AndroidPackage) { throw 'Supply at least one shared package' }
if ($MspPackage -and !$WindowsPackage) { throw '-MspPackage requires -WindowsPackage' }
if (!$payload.windows) { throw 'Payload template has no windows block' }
if (!$payload.android) { throw 'Payload template has no android block' }

$windowsShared = Copy-Shared $WindowsPackage '.msi'
$shared += $windowsShared
$payload.windows.path = $windowsShared.path
$payload.windows.size = $windowsShared.size
$payload.windows.sha256 = $windowsShared.sha256
$payload.windows.product_version = $Release
if ($MspPackage) {
    $mspShared = Copy-Shared $MspPackage '.msp'
    if (!$BaseProductVersion) { throw '-BaseProductVersion is required with -MspPackage' }
    $shared += $mspShared
    $payload.windows | Add-Member -Force -NotePropertyName msp -NotePropertyValue ([pscustomobject]@{
        path = $mspShared.path; size = $mspShared.size; sha256 = $mspShared.sha256
        base_product_version = $BaseProductVersion
    })
} else {
    $payload.windows.PSObject.Properties.Remove('msp')
}
$androidShared = Copy-Shared $AndroidPackage '.apk'
$shared += $androidShared
$payload.android.path = $androidShared.path
$payload.android.size = $androidShared.size
$payload.android.sha256 = $androidShared.sha256
$payload.android.version_name = if ($payload.android.version_name) { $payload.android.version_name } else { "$Release-qa" }

if ($GitHubReleaseDir) {
    Assert-MigaPackageVersions (Join-Path $releases $windowsShared.name) (Join-Path $releases $androidShared.name) $Release $payload.android
}

# The invariant "v2 sequence is strictly newer than the last v1 sequence" (D2/W-19) is a
# release-process check: the caller passes the next sequence and v1/v2 share the counter.
$canonical = Join-Path $out '.v2-payload.json'
$payload | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $canonical -Encoding utf8
$v2Manifest = Join-Path $manifestDir 'manifest.json'
& $Cli sign --key $KeyFile --in $canonical --out $v2Manifest --schema 2 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'v2 manifest signing failed' }
# Android through 1.4.17 caps each JSON string, including Base64, at 8192.
# Check the signed bytes because Unicode encoding and escaping change the length.
$encodedLength = (Get-Content -LiteralPath $v2Manifest -Raw -Encoding UTF8 | ConvertFrom-Json).payload.Length
if ($encodedLength -gt 8192) {
    throw "Android manifest payload is $encodedLength characters (limit 8192). Shorten release notes before publishing."
}

$v1Manifest = $null
if (!$NoV1) {
    # The official v1 channel keeps working for older clients: same release, absolute URLs
    # of the official host. It is published alongside v2 and never replaces it.
    $v1 = $payload | ConvertTo-Json -Depth 8 | ConvertFrom-Json
    $v1.schema = 1
    $v1.purpose = 'miga-update-manifest-v1'
    # The invariant requires v2 sequence > the last v1 sequence. For the first release
    # (Sequence = 1) a v1 sequence of 0 is invalid, so v1 keeps 1; the summary reports
    # sequence_v1_clamped = true. Release checklist (P3): after the clamped first release, use
    # Sequence >= 3 — with Sequence = 2 the derived v1 sequence would also be 1, older v1-only
    # clients would see no newer manifest, and the v1/v2 counter would not strictly increase.
    $v1Sequence = $Sequence - 1
    if ($v1Sequence -lt 1) { $v1Sequence = 1 }
    $v1.sequence = $v1Sequence
    $official = 'https://45.90.16.221'
    $v1.windows | Add-Member -NotePropertyName url -NotePropertyValue "$official$($windowsShared.path)" -Force
    $v1.windows.PSObject.Properties.Remove('path')
    if ($v1.windows.PSObject.Properties['msp']) {
        $v1.windows.msp | Add-Member -NotePropertyName url -NotePropertyValue "$official$($mspShared.path)" -Force
        $v1.windows.msp.PSObject.Properties.Remove('path')
    }
    $v1.android | Add-Member -NotePropertyName url -NotePropertyValue "$official$($androidShared.path)" -Force
    $v1.android.PSObject.Properties.Remove('path')
    $v1Path = Join-Path $out "update\$Channel\manifest.json"
    $v1Payload = Join-Path $out '.v1-payload.json'
    $v1 | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $v1Payload -Encoding utf8
    & $Cli sign --key $KeyFile --in $v1Payload --out $v1Path --schema 1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'v1 manifest signing failed' }
    Remove-Item -LiteralPath $v1Payload -Force
    $v1Manifest = $v1Path
}

# Signed site-bundle (D6): the VPS verifies it with the public key before publishing.
$siteBundle = $null
if (!$NoSiteBundle) {
    $installers = @()
    if ($PrimaryMsi -or $PrimaryApk) {
        $siteDir = Join-Path $releases 'site'
        New-Item -ItemType Directory -Force -Path $siteDir | Out-Null
    }
    if ($PrimaryMsi) {
        $target = Join-Path $releases 'site' (Split-Path -Leaf $PrimaryMsi)
        Copy-Item -LiteralPath $PrimaryMsi -Destination $target -Force
        $installers += [ordered]@{
            platform = 'windows'; name = (Split-Path -Leaf $target)
            size = Get-Size $target; sha256 = Get-Sha256 $target
        }
    }
    if ($PrimaryApk) {
        $target = Join-Path $releases 'site' (Split-Path -Leaf $PrimaryApk)
        Copy-Item -LiteralPath $PrimaryApk -Destination $target -Force
        $installers += [ordered]@{
            platform = 'android'; name = (Split-Path -Leaf $target)
            size = Get-Size $target; sha256 = Get-Sha256 $target
        }
    }
    if ($PrimaryMsi -and $GitHubReleaseDir) {
        Assert-MigaPackageVersions (Join-Path $siteDir $installers[0].name) (Join-Path $siteDir $installers[1].name) $Release $payload.android
    }
    if (!$PrimaryMsi) {
        # Preserve the legacy signed output in pull mode. Reuse the two shared files in place.
        foreach ($artifact in $windowsShared, $androidShared) {
            $installers += [ordered]@{
                platform = if ($artifact.name.EndsWith('.msi')) { 'windows' } else { 'android' }
                name = $artifact.name; size = $artifact.size; sha256 = $artifact.sha256
            }
        }
    }
    . (Join-Path $PSScriptRoot 'site-bundle.ps1')
    $siteBundle = New-MigaSiteBundle -Cli $Cli -KeyFile $KeyFile -KeyId $KeyId -Out $out `
        -Channel $Channel -Sequence $Sequence -Release $Release -SiteOrigin $SiteOrigin `
        -ManifestSha256 (Get-Sha256 $v2Manifest) -Installers $installers
}

Remove-Item -LiteralPath $canonical -Force -ErrorAction SilentlyContinue

# Copy the page/state pair into the same layout the mirror publishes.
$siteState = [ordered]@{
    schema = 1; enabled = $true; origin = $SiteOrigin
    host = ([Uri]$SiteOrigin).Host; channel = $Channel; release = $Release
    mode = if ($PrimaryMsi -or $PrimaryApk) { 'push' } else { 'pull' }
    generated_at = Get-Now; notes_ru = $NotesRu
    installers = @()
}
if ($PrimaryMsi -or $PrimaryApk) {
    foreach ($installer in $installers) {
        $siteState.installers += [ordered]@{
            platform = $installer.platform; name = $installer.name; release = $Release
            size = $installer.size; sha256 = $installer.sha256
            path = "/update/releases/$Release/site/$($installer.name)"
        }
    }
}
else {
    foreach ($artifact in $windowsShared, $androidShared) {
        $siteState.installers += [ordered]@{
            platform = if ($artifact.name.EndsWith('.msi')) { 'windows' } else { 'android' }
            name = $artifact.name; release = $Release; path = $artifact.path
            size = $artifact.size; sha256 = $artifact.sha256
        }
    }
}
$siteState | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $out 'page-state.json') -Encoding utf8

# Export only the files authorized by the signed v2 manifest. Publish the
# directory in one rename so a failed copy never leaves a partial release.
if ($GitHubReleaseDir) {
    $parent = Split-Path -Parent $githubDir
    $stage = Join-Path $parent ('.github-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    try {
        foreach ($artifact in $shared) {
            $name = $artifact.name
            if ($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$' -or $artifact.size -gt 250MB) {
                throw "Unsupported mirror artifact: $name"
            }
            $dest = Join-Path $stage $name
            [IO.File]::Copy((Join-Path $releases $name), $dest)
            if ((Get-Sha256 $dest) -ne $artifact.sha256) { throw "GitHub artifact hash mismatch: $name" }
        }
        [IO.File]::Copy($v2Manifest, (Join-Path $stage 'manifest.json'))
        if ($IssuerOrigin) {
            $issuer = $IssuerOrigin.TrimEnd('/').ToLowerInvariant()
            if ($issuer -cnotmatch '^https://[a-z0-9][a-z0-9.-]{0,251}[a-z0-9]$' -or
                ([uri]$issuer).Host -cne $issuer.Substring(8)) { throw 'Invalid issuer origin' }
            $request = Join-Path $stage '.issuer-request.json'
            @{schema=1; purpose='miga-issuer-v1'; issuer=$issuer; manifest=(Get-Sha256 $v2Manifest); key_id=$KeyId} |
                ConvertTo-Json | Set-Content -LiteralPath $request -Encoding utf8
            & $Cli sign-generic --key $KeyFile --in $request --out (Join-Path $stage 'miga-issuer.json') | Out-Null
            if ($LASTEXITCODE) { throw 'Cannot sign installer issuer' }
            Remove-Item -LiteralPath $request
        }
        if ($FullPortalOrigins -or $LightMirrorOrigins) {
            # Keep the entire export private until every requested ZIP succeeds.
            $siteOptions = @{
                GitHubReleaseDir = $stage
                ManifestSha256 = Get-Sha256 $v2Manifest
                KeyFile = $KeyFile
                Msi = Join-Path $stage $windowsShared.name
                Cli = $Cli
                ServerAssets = $ServerAssets
                ApkSigner = $ApkSigner
                CertificateThumbprint = $CertificateThumbprint
            }
            $publisher = Join-Path $PSScriptRoot 'publish-sites.ps1'
            if ($FullPortalOrigins) {
                & $publisher @siteOptions -SiteOrigin $FullPortalOrigins -FullPortal | Out-Null
            }
            if ($LightMirrorOrigins) {
                & $publisher @siteOptions -SiteOrigin $LightMirrorOrigins | Out-Null
            }
        }
        [IO.Directory]::Move($stage, $githubDir)
    } finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    }
}

$summary = [pscustomobject]@{
    release = $Release
    channel = $Channel
    sequence_v2 = $Sequence
    sequence_v1 = if ($v1Manifest) { [long]$v1Sequence } else { $null }
    sequence_v1_clamped = if ($v1Manifest) { $v1Sequence -eq $Sequence } else { $false }
    origin = $SiteOrigin
    v2_manifest = $v2Manifest
    v2_manifest_sha256 = Get-Sha256 $v2Manifest
    v1_manifest = $v1Manifest
    site_bundle = $siteBundle
    site_bundle_sha256 = if ($siteBundle) { Get-Sha256 $siteBundle } else { $null }
    artifacts = $shared
    out_dir = $out
}
if ($GitHubReleaseDir) { $summary | Add-Member -NotePropertyName github_release_dir -NotePropertyValue $githubDir }
$summary | ConvertTo-Json -Depth 6
