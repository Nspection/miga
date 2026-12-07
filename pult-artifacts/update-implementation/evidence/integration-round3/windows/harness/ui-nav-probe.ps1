$ErrorActionPreference='Stop'
$out='C:\Users\pultqa\AppData\Local\Temp\ui-nav.txt'
"start $(Get-Date -Format o)" | Set-Content $out
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$A=[System.Windows.Automation.AutomationElement]
$T=[System.Windows.Automation.TreeScope]
$root=$A::RootElement
$wins=$root.FindAll($T::Children,[System.Windows.Automation.Condition]::TrueCondition)
$miga=$null
foreach($w in $wins){ try { $pr=Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue; if($pr.ProcessName -eq 'MIGA'){ $miga=$w; break } } catch {} }
if(-not $miga){ 'no MIGA window' | Add-Content $out; exit 1 }
"window=$($miga.Current.Name) pid=$($miga.Current.ProcessId)" | Add-Content $out
function FindId($parent,$id){ $c=New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty,$id); return $parent.FindFirst($T::Descendants,$c) }
function Dump($parent,$label){ "--- $label ---" | Add-Content $out; $all=$parent.FindAll($T::Descendants,[System.Windows.Automation.Condition]::TrueCondition); $i=0; foreach($n in $all){ if($n.Current.AutomationId -or $n.Current.Name){ "  {0} type={1} auto={2} enabled={3}" -f $i,$n.Current.ControlType.ProgrammaticName,$n.Current.AutomationId,$n.Current.IsEnabled | Add-Content $out; $i++ }; if($i -gt 120){ break } } }
$gear=FindId $miga 'GearButton'
if($gear){ $gear.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep 2; "gear invoked" | Add-Content $out } else { 'gear not found' | Add-Content $out }
Dump $miga 'settings'
$upd=FindId $miga 'UpdatesEntryButton'
if($upd){ $upd.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep 3; "updates invoked" | Add-Content $out } else { 'updates entry not found' | Add-Content $out }
$wins2=$root.FindAll($T::Children,[System.Windows.Automation.Condition]::TrueCondition)
foreach($w in $wins2){ try { $pr=Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue; if($pr.ProcessName -eq 'MIGA'){ "WINDOW2 name=$($w.Current.Name) pid=$($w.Current.ProcessId)" | Add-Content $out; Dump $w 'update-window' } } catch {} }
"done $(Get-Date -Format o)" | Add-Content $out
