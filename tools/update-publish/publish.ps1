[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PayloadTemplate,
    [Parameter(Mandatory)][string]$KeyFile,
    [Parameter(Mandatory)][string]$KeyId,
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][long]$Sequence,
    [string]$WindowsPackage,
    [string]$AndroidPackage,
    [string]$MspPackage,
    [string]$BaseProductVersion,
    [string]$AppSha256,
    [string]$ServiceSha256,
    [string]$WindivertSha256,
    [string]$PublicBaseUrl = 'https://localhost:18443/update',
    [string]$Cli = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([string]::IsNullOrWhiteSpace($Cli)) {
    $Cli = Join-Path (Split-Path -Parent $PSCommandPath) '..\update-manifest\src\Miga.UpdateManifest.Cli\bin\Release\net10.0\miga-update.exe'
}

function Get-Sha256([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

$payload = Get-Content -LiteralPath $PayloadTemplate -Raw -Encoding UTF8 | ConvertFrom-Json
$payload.sequence = $Sequence
$payload.generated_at = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
$payload.key_id = $KeyId
$payload.not_before = ([DateTimeOffset]::UtcNow.AddMinutes(-5)).ToString('yyyy-MM-ddTHH:mm:ssZ')
$payload.not_after = ([DateTimeOffset]::UtcNow.AddDays(30)).ToString('yyyy-MM-ddTHH:mm:ssZ')

$out = [IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $out | Out-Null
$parent = Split-Path -Parent $out
if (!$parent) { throw 'OutDir must be a directory below the volume root' }
$stage = Join-Path $parent ('.miga-stage-' + [guid]::NewGuid().ToString('N'))
$stagedManifest = Join-Path $stage 'manifest.json'
$manifestPath = Join-Path $out 'manifest.json'
$artifacts = @()

function Stage-Package([string]$Path, [string]$Extension) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "package not found: $Path" }
    $name = Split-Path -Leaf $Path
    if ([IO.Path]::GetExtension($name) -ne $Extension) { throw "expected a $Extension package: $name" }
    $copy = Join-Path $stage $name
    if (Test-Path -LiteralPath $copy) { throw "duplicate package name: $name" }
    [IO.File]::Copy((Get-Item -LiteralPath $Path).FullName, $copy)
    $hash = Get-Sha256 $copy
    $size = (Get-Item -LiteralPath $copy).Length
    $script:artifacts += [pscustomobject]@{ name = $name; size = $size; sha256 = $hash; url = "$PublicBaseUrl/$name" }
    return [pscustomobject]@{ name = $name; url = "$PublicBaseUrl/$name"; size = $size; sha256 = $hash }
}

function Move-Metadata([string]$Name) {
    $source = Join-Path $stage $Name
    $destination = Join-Path $out $Name
    if (Test-Path -LiteralPath $destination) {
        [IO.File]::Replace($source, $destination, (Join-Path $stage ($Name + '.previous')))
    } else {
        [IO.File]::Move($source, $destination)
    }
}

if ($MspPackage -and !$WindowsPackage) { throw '-MspPackage requires -WindowsPackage' }
if ($payload.revoked -and ($WindowsPackage -or $AndroidPackage)) { throw 'A paused manifest cannot publish packages' }
if (!$payload.revoked -and !$WindowsPackage -and !$AndroidPackage) { throw 'Supply at least one package' }
$lockPath = Join-Path $parent ('.' + (Split-Path -Leaf $out) + '.miga-publish.lock')
$publicationLock = [IO.FileStream]::new($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    New-Item -ItemType Directory -Path $stage | Out-Null
    if (Test-Path -LiteralPath $manifestPath) {
        $previous = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $previousPayload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($previous.payload)) | ConvertFrom-Json
        if ($previousPayload.channel -ne $payload.channel -or $Sequence -le $previousPayload.sequence -or
            $payload.revocation_sequence -lt $previousPayload.revocation_sequence) {
            throw 'Publication must keep the channel and advance sequence without rolling back revocations'
        }
    }
    if (!$WindowsPackage) { $payload.PSObject.Properties.Remove('windows') }
    if (!$AndroidPackage) { $payload.PSObject.Properties.Remove('android') }
    if ($WindowsPackage) {
        $w = Stage-Package $WindowsPackage '.msi'
        if (!$MspPackage) { $payload.windows.PSObject.Properties.Remove('msp') }
        $payload.windows.url = $w.url
        $payload.windows.size = $w.size
        $payload.windows.sha256 = $w.sha256
        if ($AppSha256) { $payload.windows.app_sha256 = $AppSha256 }
        if ($ServiceSha256) { $payload.windows.service_sha256 = $ServiceSha256 }
        if ($WindivertSha256) { $payload.windows.windivert_sha256 = $WindivertSha256 }
        foreach ($field in @('app_sha256','service_sha256','windivert_sha256')) {
            $value = [string]$payload.windows.$field
            if ($value -notmatch '^[0-9a-f]{64}$' -or $value -eq ('0' * 64)) {
                throw "windows.$field must be a non-zero SHA-256; refusing to publish a manifest that would fail post-install recovery"
            }
        }
    }
    if ($AndroidPackage) {
        $a = Stage-Package $AndroidPackage '.apk'
        $payload.android.url = $a.url
        $payload.android.size = $a.size
        $payload.android.sha256 = $a.sha256
    }
    if ($MspPackage) {
        if (!$payload.windows.msp) { throw 'payload template has no windows.msp block' }
        if (!$BaseProductVersion) { throw '-BaseProductVersion is required with -MspPackage' }
        $m = Stage-Package $MspPackage '.msp'
        $payload.windows.msp.url = $m.url
        $payload.windows.msp.size = $m.size
        $payload.windows.msp.sha256 = $m.sha256
        $payload.windows.msp.base_product_version = $BaseProductVersion
    }

    $payloadPath = Join-Path $stage 'payload.json'
    $payloadJson = $payload | ConvertTo-Json -Depth 12
    [IO.File]::WriteAllText($payloadPath, $payloadJson, [Text.UTF8Encoding]::new($false))
    & $Cli sign --key $KeyFile --in $payloadPath --out $stagedManifest
    if ($LASTEXITCODE -ne 0) { throw "manifest signing failed with $LASTEXITCODE" }

    $manifestHash = Get-Sha256 $stagedManifest
    $sums = @("$manifestHash *manifest.json") + ($artifacts | ForEach-Object { "$($_.sha256) *$($_.name)" })
    $sums | Set-Content -LiteralPath (Join-Path $stage 'SHA256SUMS.txt') -Encoding ASCII
    foreach ($artifact in $artifacts) {
        $destination = Join-Path $out $artifact.name
        if ((Test-Path -LiteralPath $destination) -and (Get-Sha256 $destination) -ne $artifact.sha256) {
            throw "package name already published with different contents: $($artifact.name)"
        }
    }
    foreach ($artifact in $artifacts) {
        $destination = Join-Path $out $artifact.name
        if (!(Test-Path -LiteralPath $destination)) {
            [IO.File]::Move((Join-Path $stage $artifact.name), $destination)
        }
    }
    Move-Metadata 'payload.json'
    Move-Metadata 'SHA256SUMS.txt'
    Move-Metadata 'manifest.json'
    [pscustomobject]@{
        out_dir = $out
        manifest = $manifestPath
        manifest_sha256 = $manifestHash
        sequence = $Sequence
        key_id = $KeyId
        artifacts = $artifacts
    } | ConvertTo-Json -Depth 6
} finally {
    $publicationLock.Dispose()
    if (Test-Path -LiteralPath $stage) {
        Get-ChildItem -LiteralPath $stage -File | Remove-Item -Force
        Remove-Item -LiteralPath $stage
    }
}
