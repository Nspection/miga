$out='C:\Users\pultqa\AppData\Local\Temp\acl-harden.txt'
$ErrorActionPreference='Continue'
"admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))" | Set-Content $out
$path='C:\ProgramData\MIGA\updates'
try {
  $info=[IO.DirectoryInfo]::new($path); $sec=$info.GetAccessControl()
  $system=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
  $admins=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
  $users=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
  $sec.SetAccessRuleProtection($true,$false); "protect ok" | Add-Content $out
  try { $sec.SetOwner($admins); "setowner ok" | Add-Content $out } catch { "setowner ERR: $($_.Exception.GetType().Name) $($_.Exception.Message)" | Add-Content $out }
  foreach($r in @($sec.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]))){ $sec.RemoveAccessRule($r) | Out-Null }
  $sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($system,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
  $sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($admins,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
  $sec.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
  try { $info.SetAccessControl($sec); "setacl ok" | Add-Content $out } catch { "setacl ERR: $($_.Exception.GetType().Name) $($_.Exception.Message)" | Add-Content $out }
  $probe=Join-Path $path ('.probe-'+[guid]::NewGuid().ToString('N'))
  try { [IO.File]::WriteAllText($probe,'x'); "probe ok" | Add-Content $out; Remove-Item $probe -Force } catch { "probe ERR: $($_.Exception.GetType().Name) $($_.Exception.Message)" | Add-Content $out }
} catch { "outer ERR: $($_.Exception.GetType().Name) $($_.Exception.Message)" | Add-Content $out }
"done" | Add-Content $out
