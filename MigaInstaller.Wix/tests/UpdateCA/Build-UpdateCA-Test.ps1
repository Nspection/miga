[CmdletBinding()]
param(
    [string]$VisualStudioPath,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'out')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = Split-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) -Parent
if (!$VisualStudioPath) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $VisualStudioPath = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if ($LASTEXITCODE -ne 0 -or !$VisualStudioPath) { throw 'Visual Studio C++ build tools not found.' }
}
$msbuild = Join-Path $VisualStudioPath 'MSBuild\Current\Bin\amd64\MSBuild.exe'
foreach ($project in @('..\..\UpdateCA.vcxproj', 'FakeMiga.vcxproj')) {
    & $msbuild (Join-Path $PSScriptRoot $project) /t:Build /p:Configuration=Release /p:Platform=x64 /p:PreferredToolArchitecture=x64 /v:m /nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
}
& dotnet build (Join-Path $PSScriptRoot 'TestCA.wixproj') --configuration Release --nologo -v:m
if ($LASTEXITCODE -ne 0) { throw 'Test CA package build failed.' }
$msi = Get-ChildItem -LiteralPath (Join-Path $repoRoot 'Build') -Filter 'MIGA-UpdateCA-Test.msi' -Recurse -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (!$msi) {
    $msi = Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'MIGA-UpdateCA-Test.msi' -Recurse -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
}
if (!$msi) { throw 'MIGA-UpdateCA-Test.msi was not produced.' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$target = Join-Path $OutputDirectory $msi.Name
Copy-Item -LiteralPath $msi.FullName -Destination $target -Force
Write-Output $target
