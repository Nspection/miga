$ErrorActionPreference='Stop'
$share='\\VBOXSVR\MigaQAOut'
$task='MigaVariantB-3test'
$tr='powershell.exe -NoProfile -ExecutionPolicy Bypass -File "'+(Join-Path $share 'agent\variantB.ps1')+'" -RunId "variantb-3" -Phase test'
& schtasks.exe /create /tn $task /tr $tr /sc ONCE /st 23:59 /ru 'pultqa' /rp 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n' /rl HIGHEST /it /f | Out-Null
$c=$LASTEXITCODE
& schtasks.exe /query /tn $task | Out-Null
$q=$LASTEXITCODE
& schtasks.exe /run /tn $task | Out-Null
$r=$LASTEXITCODE
[ordered]@{create=$c;query=$q;run=$r} | ConvertTo-Json | Set-Content (Join-Path $share 'variantB\bootstrap3.json') -Encoding UTF8