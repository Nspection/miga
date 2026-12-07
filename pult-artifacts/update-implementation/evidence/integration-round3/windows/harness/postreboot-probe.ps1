$ErrorActionPreference='Stop'
$install='C:\Program Files\M.I.G.A'
$arp=@(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.' } | Select-Object DisplayName,DisplayVersion,PSChildName)
$svc=Get-Service MigaClient -ErrorAction SilentlyContinue
$drv=Get-Service WinDivert -ErrorAction SilentlyContinue
$files=@('MIGA.exe','miga_client.exe','WinDivert64.sys','config.json' | ForEach-Object { $p=Join-Path $install $_; [ordered]@{name=$_; sha256=if(Test-Path $p){(Get-FileHash $p -Algorithm SHA256).Hash.ToLowerInvariant()}else{$null}; version=if(Test-Path $p){(Get-Item $p).VersionInfo.FileVersion}else{$null}} })
$miga=@(Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object Id,SessionId,MainWindowTitle)
[ordered]@{when=(Get-Date).ToString('o'); arp=$arp; service=if($svc){$svc.Status.ToString()}else{$null}; driver=if($drv){$drv.Status.ToString()}else{$null}; files=$files; miga=$miga; user=$env:USERNAME; session=(Get-Process -Id $PID).SessionId} | ConvertTo-Json -Depth 6 | Set-Content 'C:\Users\pultqa\AppData\Local\Temp\postreboot-probe.json' -Encoding UTF8
