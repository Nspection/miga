[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EventName,
    [Parameter(Mandatory)][string]$ReadyPath,
    [int]$TimeoutSeconds = 120
)
$ErrorActionPreference = 'Stop'
# The GUI stand-in: create the handshake event, publish its PID/start time and wait
# until the CA signals. Then exit so UpdateWaitForGui can proceed before InstallValidate.
$event = [System.Threading.EventWaitHandle]::new($false, [System.Threading.EventResetMode]::ManualReset, $EventName)
$self = Get-Process -Id $PID
$info = [ordered]@{
    pid = $PID
    start = $self.StartTime.ToUniversalTime().ToFileTimeUtc()
    session = $self.SessionId
    when = (Get-Date).ToString('o')
    signaled = $false
}
$info | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $ReadyPath -Encoding UTF8
$signaled = $event.WaitOne([TimeSpan]::FromSeconds($TimeoutSeconds))
$info.signaled = $signaled
$info | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $ReadyPath -Encoding UTF8
$event.Dispose()
if (-not $signaled) { exit 3 }
exit 0
