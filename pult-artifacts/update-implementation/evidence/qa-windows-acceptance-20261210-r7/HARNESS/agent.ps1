param([Parameter(Mandatory)][string]$RunId,[Parameter(Mandatory)][string]$Scenario)
$ErrorActionPreference='Stop'
$share='\\VBOXSVR\MigaQAOut'
$base="C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId"
New-Item -ItemType Directory -Force -Path $base | Out-Null
$log=Join-Path $base 'agent.log'
Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o')+' agent start '+$Scenario) -Encoding UTF8
try {
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $share 'agent\Guest-Control.ps1') -RunId $RunId -Scenario $Scenario
  $code=$LASTEXITCODE
  Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o')+' agent exit '+$code) -Encoding UTF8
  exit $code
} catch {
  Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o')+' agent error '+$_.Exception.ToString()) -Encoding UTF8
  [IO.File]::WriteAllText((Join-Path $base 'result.done'),'FAIL',[Text.UTF8Encoding]::new($false))
  exit 2
}