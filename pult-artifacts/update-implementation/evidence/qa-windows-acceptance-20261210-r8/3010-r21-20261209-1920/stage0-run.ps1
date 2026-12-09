$ErrorActionPreference='Stop'
$base='C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\3010-r21-20261209-1920'
$share='\\VBOXSVR\MigaQAOut'
$result=Join-Path $base 'bootstrap.json'
New-Item -ItemType Directory -Force -Path $base | Out-Null
$local=Join-Path $base 'bootstrap.log'
$rows=@()
function Step([string]$s){ $line=(Get-Date).ToString('o')+' '+$s; Add-Content -LiteralPath $local -Value $line -Encoding UTF8; $script:rows += $line }
Step ('bootstrap user='+[Security.Principal.WindowsIdentity]::GetCurrent().Name+' admin='+([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)+' session='+((Get-Process -Id $PID).SessionId))
Step ('share='+(Test-Path $share))
if(-not (Test-Path $share)){ throw 'share missing' }
$create=& schtasks.exe /create /tn 'MigaAccept-3010-r21-20261209-1920' /tr 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\3010-r21-20261209-1920\control.ps1" -RunId "3010-r21-20261209-1920" -Scenario "install3010"' /sc ONCE /st 23:59 /ru 'pultqa' /rp 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n' /rl HIGHEST /it /f 2>&1
$createExit=$LASTEXITCODE
Step ('create_exit='+$createExit+' '+(($create -join ' ') ))
if($createExit -ne 0){ throw 'schtasks create failed: '+$createExit }
$query=& schtasks.exe /query /tn 'MigaAccept-3010-r21-20261209-1920' /fo LIST /v 2>&1
$queryExit=$LASTEXITCODE
Step ('query_exit='+$queryExit)
if($queryExit -ne 0){ throw 'schtasks query failed: '+$queryExit }
[ordered]@{run_id='3010-r21-20261209-1920';task='MigaAccept-3010-r21-20261209-1920';create_exit=$createExit;query_exit=$queryExit;share=(Test-Path $share);user=[Security.Principal.WindowsIdentity]::GetCurrent().Name;session=((Get-Process -Id $PID).SessionId)} | ConvertTo-Json | Set-Content -LiteralPath $result -Encoding UTF8
Step 'bootstrap done'