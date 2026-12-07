[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseMsi,
    [Parameter(Mandatory)][string]$BaseWixpdb,
    [Parameter(Mandatory)][string]$TargetWixpdb,
    [string]$OutputPath,
    [string]$WiXExe
)
$ErrorActionPreference = 'Stop'
if (!$OutputPath) { $OutputPath = Join-Path $PSScriptRoot 'MIGA-1.3.36-x64.msp' }
if (!$WiXExe) {
    $sdk = Get-ChildItem (Join-Path $env:USERPROFILE '.nuget\packages\wixtoolset.sdk') -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if (!$sdk) { throw 'BLOCKED: WiX SDK is not in the NuGet cache.' }
    $WiXExe = Join-Path $sdk.FullName 'tools\net472\x64\wix.exe'
}
if (!(Test-Path -LiteralPath $WiXExe)) { throw "BLOCKED: wix.exe not found at $WiXExe" }
foreach ($required in @($BaseMsi, $BaseWixpdb, $TargetWixpdb)) {
    if (!(Test-Path -LiteralPath $required)) {
        throw ("BLOCKED: pilot MSP requires the published 1.3.35 MSI together with its .wixpdb baseline symbols. " +
               "Missing: $required. Release builds set DebugType=none, so no .wixpdb is archived; build the baseline " +
               "with '/p:DebugType=full' (or wix -pdb ...) and keep the symbols with the release. Without baseline " +
               "transforms WiX reports WIX0246 'No transforms were provided to attach to the patch'.")
    }
}
# WiX binds the patch to the baseline through the database symbols beside the MSI.
$basePdbBesideMsi = [IO.Path]::ChangeExtension((Resolve-Path -LiteralPath $BaseMsi).ProviderPath, '.wixpdb')
if (!(Test-Path -LiteralPath $basePdbBesideMsi)) {
    Copy-Item -LiteralPath $BaseWixpdb -Destination $basePdbBesideMsi -Force
}
$targetSymbols = [IO.Path]::ChangeExtension((Resolve-Path -LiteralPath $TargetWixpdb).ProviderPath, '.wixpdb')
if (!(Test-Path -LiteralPath $targetSymbols)) {
    Copy-Item -LiteralPath $TargetWixpdb -Destination $targetSymbols -Force
}
& $WiXExe build (Join-Path $PSScriptRoot 'PilotMsp.wxs') -outputtype patch -o $OutputPath `
    -bt (Split-Path -LiteralPath (Resolve-Path -LiteralPath $BaseMsi).ProviderPath -Parent) `
    -bu (Split-Path -LiteralPath (Resolve-Path -LiteralPath $TargetWixpdb).ProviderPath -Parent) `
    -pdb ($OutputPath + '.wixpdb')
if ($LASTEXITCODE -ne 0) { throw "BLOCKED: WiX patch build failed with exit code $LASTEXITCODE." }
Write-Output (Resolve-Path -LiteralPath $OutputPath).ProviderPath
