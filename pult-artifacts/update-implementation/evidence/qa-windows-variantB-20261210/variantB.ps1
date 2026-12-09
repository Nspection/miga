param([Parameter(Mandatory)][string]$RunId,[Parameter(Mandatory)][ValidateSet('test','retry')][string]$Phase)
$ErrorActionPreference='Stop'
$share='\\VBOXSVR\MigaQAOut'
$base="C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId-$Phase"
$work=Join-Path $base 'app'
$log=Join-Path $base 'variantb.log'
New-Item -ItemType Directory -Force -Path $base,$work | Out-Null
function Step([string]$s){ Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o')+' '+$s) -Encoding UTF8 }
function State {
  $arp=@(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object DisplayName -eq 'M.I.G.A.' | Select-Object DisplayVersion,PSChildName)
  $svc=Get-Service MigaClient -ErrorAction SilentlyContinue
  $cfg=$null; $cp='C:\Program Files\M.I.G.A\config.json'; if(Test-Path $cp){$cfg=Get-Content $cp -Raw | ConvertFrom-Json}
  [ordered]@{at=(Get-Date).ToString('o');arp=$arp;service=if($svc){$svc.Status.ToString()}else{$null};config_sha256=if(Test-Path $cp){(Get-FileHash $cp -Algorithm SHA256).Hash.ToLowerInvariant()}else{$null};routing_lists=$cfg.routing_lists;config=$cfg}
}
try {
  Step "start phase=$Phase"
  if(Test-Path (Join-Path $share 'Guest-AppDriven.ps1')){ Copy-Item (Join-Path $share 'Guest-AppDriven.ps1') (Join-Path $base 'Guest-AppDriven.ps1') -Force } else { throw 'Guest-AppDriven missing' }
  if($Phase -eq 'test'){ Copy-Item '\\VBOXSVR\MigaQAOut\fixtures\lists-merged.json' 'C:\Program Files\M.I.G.A\config.json' -Force; Step 'seeded named lists config' }
  $monitor=Start-Process powershell.exe -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File \\VBOXSVR\MigaQAOut\agent\click-msi-loop.ps1' -PassThru -WindowStyle Hidden
  Step ('monitor pid='+$monitor.Id)
  $before=State
  $before | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $base 'before.json') -Encoding UTF8
  $env:MIGA_UPDATE_MANIFEST_URL='https://localhost:18443/update/manifest.json'
  $env:MIGA_UPDATE_ALLOWED_HOSTS='localhost'
  $env:MIGA_UPDATE_ALLOW_LOCAL='1'
  & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $base 'Guest-AppDriven.ps1') -Mode install -WorkDir $work -ExpectedVersion '1.3.37'
  $exit=$LASTEXITCODE
  Step "app exit=$exit"
  $after=State
  $after | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $base 'after.json') -Encoding UTF8
  $app=Join-Path $work 'app-result.json'; if(Test-Path $app){Copy-Item $app (Join-Path $base 'app-result.json') -Force}
  foreach($f in 'updater.log','ca.log'){ $src=Join-Path $work $f; if(Test-Path $src){Copy-Item $src (Join-Path $base $f) -Force} }
  $marker='C:\ProgramData\MIGA\updates\state.json'; if(Test-Path $marker){Copy-Item $marker (Join-Path $base 'marker.json') -Force}
  $up='C:\ProgramData\MIGA\updates\updater.log'; if(Test-Path $up){Copy-Item $up (Join-Path $base 'updater-global.log') -Force}
  $logd='C:\ProgramData\MIGA\updates'; Get-ChildItem $logd -Filter '*.log' -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 6 | ForEach-Object {Copy-Item $_.FullName (Join-Path $base ('msi-'+$_.Name)) -Force}
  $screens=Join-Path $work 'screens'; if(Test-Path $screens){Get-ChildItem $screens -Filter '*.png' | ForEach-Object {Copy-Item $_.FullName (Join-Path $base $_.Name) -Force}}
  Get-ChildItem $work -Filter 'ui-*.txt' -File -ErrorAction SilentlyContinue | ForEach-Object {Copy-Item $_.FullName (Join-Path $base $_.Name) -Force}
  [ordered]@{schema=1;run_id=$RunId;phase=$Phase;exit=$exit;before=$before;after=$after;msi_return=@();msi_exit=$null;status='OBSERVED'} | ConvertTo-Json -Depth 14 | Set-Content (Join-Path $base 'result.json') -Encoding UTF8
  if($monitor){ Stop-Process -Id $monitor.Id -Force -ErrorAction SilentlyContinue }; Step 'done'
} catch { Step ('FAIL '+$_.Exception.ToString()); [ordered]@{schema=1;run_id=$RunId;phase=$Phase;status='FAIL';error=$_.Exception.ToString()} | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $base 'result.json') -Encoding UTF8 }
finally {
  try { $shareRun=Join-Path $share "variantB\$RunId-$Phase"; New-Item -ItemType Directory -Force $shareRun | Out-Null; Get-ChildItem $base -File | ForEach-Object {Copy-Item $_.FullName (Join-Path $shareRun $_.Name) -Force -ErrorAction SilentlyContinue}; [IO.File]::WriteAllText((Join-Path $base 'result.done'),'done',[Text.UTF8Encoding]::new($false)) } catch { Add-Content $log ('sharefail '+$_.Exception.Message) }
}