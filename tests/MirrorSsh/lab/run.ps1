param([Parameter(Mandatory)][string]$Bundle, [string]$Candidate)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$archive = (Resolve-Path -LiteralPath $Bundle).Path
Get-FileHash -LiteralPath $archive -Algorithm SHA256
docker build --pull=false -t miga33-isolated:local $PSScriptRoot
$mounts = @('--mount', "type=bind,source=$archive,target=/bundle.dat,readonly")
if ($Candidate) {
    $binary = (Resolve-Path -LiteralPath $Candidate).Path
    Get-FileHash -LiteralPath $binary -Algorithm SHA256
    $mounts += @('--mount', "type=bind,source=$binary,target=/candidate,readonly")
}
docker run --rm --network none @mounts miga33-isolated:local
