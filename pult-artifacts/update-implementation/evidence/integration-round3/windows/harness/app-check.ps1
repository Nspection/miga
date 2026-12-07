$ErrorActionPreference='Continue'
$out='C:\Users\pultqa\AppData\Local\Temp\app-check.txt'
"start $(Get-Date -Format o) admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) session=$((Get-Process -Id $PID).SessionId)" | Set-Content $out
$env:MIGA_UPDATE_MANIFEST_URL='https://localhost:18443/update/manifest.json'
$env:MIGA_UPDATE_ALLOWED_HOSTS='localhost'
$env:MIGA_UPDATE_ALLOW_LOCAL='1'
Get-Process MIGA -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep 2
Start-Process 'C:\Program Files\M.I.G.A\MIGA.exe'
$deadline=(Get-Date).AddSeconds(60); $proc=$null
while((Get-Date) -lt $deadline){ $proc=Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object -First 1; if($proc -and $proc.MainWindowHandle -ne 0){ break }; Start-Sleep 1 }
if(-not $proc){ 'MIGA not started' | Add-Content $out; exit 1 }
"miga pid=$($proc.Id) session=$($proc.SessionId) hwnd=$($proc.MainWindowHandle)" | Add-Content $out
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$A=[System.Windows.Automation.AutomationElement]; $T=[System.Windows.Automation.TreeScope]
function FindId($p,$id){ $c=New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty,$id); return $p.FindFirst($T::Descendants,$c) }
$root=$A::RootElement
$wins=$root.FindAll($T::Children,[System.Windows.Automation.Condition]::TrueCondition)
$miga=$null
foreach($w in $wins){ try { if($w.Current.ProcessId -eq $proc.Id){ $miga=$w; break } } catch {} }
if(-not $miga){ 'no MIGA UIA window' | Add-Content $out; exit 1 }
"window=$($miga.Current.Name)" | Add-Content $out
$gear=FindId $miga 'GearButton'; if($gear){ $gear.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); 'gear ok' | Add-Content $out } else { 'gear missing' | Add-Content $out }
Start-Sleep 2
$upd=FindId $miga 'UpdatesEntryButton'; if($upd){ $upd.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); 'updates ok' | Add-Content $out } else { 'updates missing' | Add-Content $out }
Start-Sleep 3
$wins=$root.FindAll($T::Children,[System.Windows.Automation.Condition]::TrueCondition)
$updateWin=$null
foreach($w in $wins){ try { if($w.Current.ProcessId -eq $proc.Id -and $w.Current.Name -ne 'MIGA'){ "candidate name=$($w.Current.Name) pid=$($w.Current.ProcessId)" | Add-Content $out; if($w.Current.Name -match 'обновлен|Версия|MIGA'){ $updateWin=$w; break } } } catch {} }
if(-not $updateWin){ 'update window missing' | Add-Content $out } else {
  "update window=$($updateWin.Current.Name)" | Add-Content $out
  $check=FindId $updateWin 'CheckButton'
  if($check){ $check.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); 'check clicked' | Add-Content $out } else { 'CheckButton missing' | Add-Content $out }
  Start-Sleep 15
  $all=$updateWin.FindAll($T::Descendants,[System.Windows.Automation.Condition]::TrueCondition); $i=0
  foreach($n in $all){ if($n.Current.AutomationId -or $n.Current.Name){ "  {0} type={1} auto={2} enabled={3}" -f $i,$n.Current.ControlType.ProgrammaticName,$n.Current.AutomationId,$n.Current.IsEnabled | Add-Content $out; $i++ }; if($i -gt 80){ break } }
}
"--- updater.log ---" | Add-Content $out
Get-Content 'C:\ProgramData\MIGA\updates\updater.log' -Tail 40 -ErrorAction SilentlyContinue | Add-Content $out
"done $(Get-Date -Format o)" | Add-Content $out
