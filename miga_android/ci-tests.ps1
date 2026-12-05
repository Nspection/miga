param(
    [Parameter(Mandatory = $true)] [string] $NdkPath,
    [switch] $SkipNativeBuild
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (-not $SkipNativeBuild) {
        & python (Join-Path $PSScriptRoot 'build-v2.py') --ndk $NdkPath
        if ($LASTEXITCODE -ne 0) { throw 'Protocol v2 JNI build failed.' }
        & (Join-Path $PSScriptRoot 'build-hev.ps1') -NdkPath $NdkPath
        if ($LASTEXITCODE -ne 0) { throw 'HEV native build failed.' }
    }
    # Native verification stays enabled: without the HEV/v2 libraries Gradle would reject the
    # build, so CI builds them first instead of excluding :app:verifyProtocolV2Libraries.
    & (Join-Path $PSScriptRoot 'gradlew.bat') :core:test :app:testDebugUnitTest :app:lintDebug
    if ($LASTEXITCODE -ne 0) { throw 'Android tests failed.' }
}
finally {
    Pop-Location
}
