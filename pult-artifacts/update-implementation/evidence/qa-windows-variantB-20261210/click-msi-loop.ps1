$ErrorActionPreference='SilentlyContinue'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class QaClick { [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y); [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,uint d,UIntPtr e); public static void Do(int x,int y){SetCursorPos(x,y);mouse_event(0x0002,0,0,0,UIntPtr.Zero);mouse_event(0x0004,0,0,0,UIntPtr.Zero);} }
"@
$A=[System.Windows.Automation.AutomationElement]; $T=[System.Windows.Automation.TreeScope]
for($i=0;$i -lt 240;$i++){
  $wins=$A::RootElement.FindAll($T::Children,[System.Windows.Automation.Condition]::TrueCondition)
  foreach($w in $wins){ try { $p=Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue; if($p.ProcessName -eq 'msiexec'){ $els=$w.FindAll($T::Descendants,[System.Windows.Automation.Condition]::TrueCondition); foreach($n in $els){ try { if($n.Current.Name -match '^(OK|ОК)$'){ $r=$n.Current.BoundingRectangle; if($r.Width -gt 0){ [QaClick]::Do([int]($r.X+$r.Width/2),[int]($r.Y+$r.Height/2)); exit 0 } } } catch{} } } } catch{} }
  Start-Sleep -Milliseconds 500
}