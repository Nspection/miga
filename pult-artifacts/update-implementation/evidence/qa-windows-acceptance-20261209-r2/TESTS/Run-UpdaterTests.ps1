param(
    [Parameter(Mandatory)][ValidateSet('PS51','PS7')][string]$Mode,
    [Parameter(Mandatory)][string]$OutFile
)

$ErrorActionPreference = 'Continue'
$exe = 'D:\miga-dev\Build\InvitationTests\bin\Release\net10.0-windows\InvitationTests.exe'
if (!(Test-Path -LiteralPath $exe)) { throw "test binary missing: $exe" }
$dirty = 'C:\Program Files\PowerShell\7\Modules;C:\Users\buglo\Documents\PowerShell\Modules;C:\nonexistent\Modules'
if ($Mode -eq 'PS51') {
    $hostExe = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'
    $modulePath = 'C:\Users\buglo\Documents\WindowsPowerShell\Modules;C:\Program Files\WindowsPowerShell\Modules;C:\WINDOWS\system32\WindowsPowerShell\v1.0\Modules'
} else {
    $hostExe = 'C:\Users\buglo\AppData\Local\Microsoft\WindowsApps\pwsh.exe'
    $modulePath = $dirty
}
$inner = @'
$ErrorActionPreference = 'Continue'
$exe = '__EXE__'
$modulePath = '__MODULEPATH__'
"--- started: " + (Get-Date).ToString('o')
"--- host: " + [Diagnostics.Process]::GetCurrentProcess().Path
"--- command: `$env:PSModulePath='<set>'; & '$exe' --updater-only"
"--- PSVersionTable:"
$PSVersionTable | Out-String
"--- PSModulePath before: " + $env:PSModulePath
$env:PSModulePath = $modulePath
"--- PSModulePath in effect: " + $env:PSModulePath
"--- exe: " + $exe
"--- exe sha256: " + (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
"--- exe last write: " + (Get-Item -LiteralPath $exe).LastWriteTime.ToString('o')
"--- run:"
& $exe --updater-only 2>&1 | ForEach-Object { $_ }
$code = $LASTEXITCODE
"--- exit code: " + $code
"--- PSModulePath after: " + $env:PSModulePath
"--- finished: " + (Get-Date).ToString('o')
exit $code
'@
$inner = $inner.Replace('__EXE__', $exe).Replace('__MODULEPATH__', $modulePath)
$script = Join-Path $env:TEMP ('miga-updater-tests-' + $Mode + '.ps1')
[IO.File]::WriteAllText($script, $inner, [Text.UTF8Encoding]::new($true))
$output = & $hostExe -NoProfile -ExecutionPolicy Bypass -File $script 2>&1
$code = $LASTEXITCODE
$output | ForEach-Object { $_ } | Set-Content -LiteralPath $OutFile -Encoding UTF8
"exit=$code log=$OutFile"
exit $code
