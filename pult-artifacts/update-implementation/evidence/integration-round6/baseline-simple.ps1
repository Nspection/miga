$ErrorActionPreference='Stop'
$out='C:\Users\pultqa\AppData\Local\Temp\MigaRound6\baseline-simple\result.json'
$log='C:\Users\pultqa\AppData\Local\Temp\MigaRound6\baseline-simple\msi.log'
New-Item -ItemType Directory -Force -Path (Split-Path $out) | Out-Null
$msi='C:\Users\pultqa\AppData\Local\Temp\MigaRound6\baseline-simple\MIGA-1.3.36-x64.msi'
$sw=[Diagnostics.Stopwatch]::StartNew()
$p=Start-Process 'C:\Windows\System32\msiexec.exe' -ArgumentList "/i `"$msi`" /qn /norestart /l*v `"$log`"" -PassThru
$p.WaitForExit(600000) | Out-Null
$sw.Stop()
$install='C:\Program Files\M.I.G.A'
$arp=@(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object {$_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.'} | Select-Object DisplayName,DisplayVersion,PSChildName)
$svc=Get-Service MigaClient -ErrorAction SilentlyContinue
$files=@('MIGA.exe','miga_client.exe','WinDivert64.sys','config.json' | ForEach-Object { $f=Join-Path $install $_; [ordered]@{name=$_; sha256=if(Test-Path $f){(Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant()}else{$null}} })
[ordered]@{when=(Get-Date).ToString('o'); exit=if($p.HasExited){$p.ExitCode}else{$null}; duration=[math]::Round($sw.Elapsed.TotalSeconds,1); arp=$arp; service=if($svc){$svc.Status.ToString()}else{$null}; files=$files; log=$log} | ConvertTo-Json -Depth 6 | Set-Content $out -Encoding UTF8
