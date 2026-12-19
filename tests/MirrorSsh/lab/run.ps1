param([Parameter(Mandatory)][string]$Bundle)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$archive = (Resolve-Path -LiteralPath $Bundle).Path
Get-FileHash -LiteralPath $archive -Algorithm SHA256
docker build --pull=false -t miga33-isolated:local $PSScriptRoot
docker run --rm --network none --mount "type=bind,source=$archive,target=/bundle.dat,readonly" miga33-isolated:local
