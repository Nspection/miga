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
$artifacts = @()

function Publish-Package([string]$Path, [string]$UrlName) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "package not found: $Path" }
    $name = Split-Path -Leaf $Path
    $hash = Get-Sha256 $Path
    $size = (Get-Item -LiteralPath $Path).Length
    Copy-Item -LiteralPath $Path -Destination (Join-Path $out $name) -Force
    $script:artifacts += [pscustomobject]@{ name = $name; size = $size; sha256 = $hash; url = "$PublicBaseUrl/$name" }
    return [pscustomobject]@{ name = $name; url = "$PublicBaseUrl/$name"; size = $size; sha256 = $hash }
}

if ($WindowsPackage) {
    $w = Publish-Package $WindowsPackage 'windows'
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
    $a = Publish-Package $AndroidPackage 'android'
    $payload.android.url = $a.url
    $payload.android.size = $a.size
    $payload.android.sha256 = $a.sha256
}
if ($MspPackage) {
    if (!$payload.windows.msp) { throw 'payload template has no windows.msp block' }
    if (!$BaseProductVersion) { throw '-BaseProductVersion is required with -MspPackage' }
    $m = Publish-Package $MspPackage 'msp'
    $payload.windows.msp.url = $m.url
    $payload.windows.msp.size = $m.size
    $payload.windows.msp.sha256 = $m.sha256
    $payload.windows.msp.base_product_version = $BaseProductVersion
}

$payloadPath = Join-Path $out 'payload.json'
$payloadJson = $payload | ConvertTo-Json -Depth 12
[IO.File]::WriteAllText($payloadPath, $payloadJson, [Text.UTF8Encoding]::new($false))
$manifestPath = Join-Path $out 'manifest.json'
& $Cli sign --key $KeyFile --in $payloadPath --out $manifestPath
if ($LASTEXITCODE -ne 0) { throw "manifest signing failed with $LASTEXITCODE" }

$manifestHash = Get-Sha256 $manifestPath
$sums = @("$manifestHash *manifest.json") + ($artifacts | ForEach-Object { "$($_.sha256) *$($_.name)" })
$sums | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ASCII
[pscustomobject]@{
    out_dir = $out
    manifest = $manifestPath
    manifest_sha256 = $manifestHash
    sequence = $Sequence
    key_id = $KeyId
    artifacts = $artifacts
} | ConvertTo-Json -Depth 6
