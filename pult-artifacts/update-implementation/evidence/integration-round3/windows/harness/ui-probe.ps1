$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root=[System.Windows.Automation.AutomationElement]::RootElement
$cond=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::Window)
$wins=$root.FindAll([System.Windows.Automation.TreeScope]::Children,$cond)
foreach($w in $wins){ try { $p=Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue; if($p.ProcessName -eq 'MIGA'){ "WINDOW name=$($w.Current.Name) pid=$($w.Current.ProcessId) auto=$($w.Current.AutomationId)"; $all=$w.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition); $i=0; foreach($n in $all){ if($n.Current.AutomationId -or $n.Current.Name){ "  {0} type={1} name={2} auto={3} enabled={4}" -f $i,$n.Current.ControlType.ProgrammaticName,$n.Current.Name,$n.Current.AutomationId,$n.Current.IsEnabled; $i++ }; if($i -gt 80){ break } } } } catch {} }
