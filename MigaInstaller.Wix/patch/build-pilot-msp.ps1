[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseMsi,
    [Parameter(Mandatory)][string]$UpdateMsi,
    [string]$BaseMsiSha256,
    [string]$OutputPath,
    [string]$WiXExe
)
$ErrorActionPreference = 'Stop'
if (!$OutputPath) {
    $OutputPath = Join-Path $PSScriptRoot 'MIGA-1.3.36-x64.msp'
}
if (!$WiXExe) {
    $sdk = Get-ChildItem (Join-Path $env:USERPROFILE '.nuget\packages\wixtoolset.sdk') -Directory -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (!$sdk) { throw 'BLOCKED: WiX SDK is not in the NuGet cache.' }
    $WiXExe = Join-Path $sdk.FullName 'tools\net472\x64\wix.exe'
}
if (!(Test-Path -LiteralPath $WiXExe)) { throw "BLOCKED: wix.exe not found at $WiXExe" }
foreach ($required in @($BaseMsi, $UpdateMsi)) {
    if (!(Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "BLOCKED: pilot MSP requires both exact MSIs. Missing: $required"
    }
}
$base = (Resolve-Path -LiteralPath $BaseMsi).ProviderPath
$update = (Resolve-Path -LiteralPath $UpdateMsi).ProviderPath
if ($BaseMsiSha256) {
    $actual = (Get-FileHash -LiteralPath $base -Algorithm SHA256).Hash
    if ($actual -ne $BaseMsiSha256.ToUpperInvariant()) {
        throw "BLOCKED: baseline MSI hash mismatch. Expected $($BaseMsiSha256.ToUpperInvariant()), got $actual."
    }
}
# WiX 7 resolves the transforms from PatchBaseline/@BaselineFile and
# PatchBaseline/@UpdateFile. -bt/-bu are only content bind paths and do not
# attach transforms; a patch without PatchBaseline fails with WIX0246.
& $WiXExe build (Join-Path $PSScriptRoot 'PilotMsp.wxs') -outputtype patch -o $OutputPath `
    -d "BaselineMsi=$base" -d "UpdateMsi=$update" -pdb ($OutputPath + '.wixpdb')
if ($LASTEXITCODE -ne 0) { throw "BLOCKED: WiX patch build failed with exit code $LASTEXITCODE." }
Write-Output (Resolve-Path -LiteralPath $OutputPath).ProviderPath
