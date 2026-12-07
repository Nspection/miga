$out='C:\Users\pultqa\AppData\Local\Temp\acl-probe.txt'
"admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) session=$((Get-Process -Id $PID).SessionId)" | Set-Content $out
foreach($p in @('C:\ProgramData\MIGA','C:\ProgramData\MIGA\updates')){
  try { $a=Get-Acl $p; "PATH=$p OWNER=$($a.Owner) PROTECTED=$($a.AreAccessRulesProtected)" | Add-Content $out; $a.Access | ForEach-Object { "  $($_.IdentityReference) $($_.AccessControlType) $($_.FileSystemRights) inherited=$($_.IsInherited)" | Add-Content $out } } catch { "PATH=$p ERROR $($_.Exception.Message)" | Add-Content $out }
}
"done" | Add-Content $out
