$ErrorActionPreference='Stop'
$out='C:\Users\pultqa\AppData\Local\Temp\ui-probe.txt'
"start $(Get-Date -Format o) admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) session=$((Get-Process -Id $PID).SessionId)" | Set-Content $out
$p=Get-Process MIGA -ErrorAction SilentlyContinue
if(-not $p){ Start-Process 'C:\Program Files\M.I.G.A\MIGA.exe'; Start-Sleep 6 }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root=[System.Windows.Automation.AutomationElement]::RootElement
$cond=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Window)
$wins=$root.FindAll([System.Windows.Automation.TreeScope]::Children,$cond)
foreach($w in $wins){ try { $proc=Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue; if($proc.ProcessName -eq 'MIGA'){ "WINDOW name=$($w.Current.Name) pid=$($w.Current.ProcessId) auto=$($w.Current.AutomationId)" | Add-Content $out; $all=$w.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition); $i=0; foreach($n in $all){ if($n.Current.AutomationId -or $n.Current.Name){ "  {0} type={1} name={2} auto={3} enabled={4}" -f $i,$n.Current.ControlType.ProgrammaticName,$n.Current.Name,$n.Current.AutomationId,$n.Current.IsEnabled | Add-Content $out; $i++ }; if($i -gt 120){ break } } } } catch {} }
"done $(Get-Date -Format o)" | Add-Content $out
