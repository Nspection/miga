$ErrorActionPreference='Continue'
$out='C:\Users\pultqa\AppData\Local\Temp\create-round4-task.txt'
& schtasks.exe /create /tn MIGARound4Task /tr 'C:\Users\pultqa\AppData\Local\Temp\round4-task-check.cmd' /sc ONCE /st 23:59 /ru pultqa /rp 'Qa1!HtceECQaGXKBqzyT033j8pijANRY/47n' /rl HIGHEST /it /f 2>&1 | Out-String | Set-Content $out
& schtasks.exe /query /tn MIGARound4Task /fo LIST 2>&1 | Add-Content $out
