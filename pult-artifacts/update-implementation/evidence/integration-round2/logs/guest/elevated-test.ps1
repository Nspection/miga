$ErrorActionPreference='Stop'
$o=[ordered]@{when=(Get-Date).ToString('o'); whoami=(whoami); admin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator); session=(Get-Process -Id $PID).SessionId}
$o | ConvertTo-Json | Set-Content 'C:\Users\pultqa\AppData\Local\Temp\elevated-ok.json' -Encoding UTF8
