$ErrorActionPreference='Stop'
$out='C:\Users\pultqa\AppData\Local\Temp\token-probe.txt'
"admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))" | Set-Content $out
$code=@"
using System;
using System.Runtime.InteropServices;
public class Tok {
 [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
 [DllImport("advapi32.dll", SetLastError=true)] public static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr t);
 [DllImport("advapi32.dll", SetLastError=true)] public static extern bool GetTokenInformation(IntPtr t, int cls, IntPtr info, int len, out int ret);
 [DllImport("advapi32.dll")] public static extern bool CloseHandle(IntPtr h);
 public static string IL(int pid){
  IntPtr p=OpenProcess(0x1000,false,pid); if(p==IntPtr.Zero) return "openprocess="+Marshal.GetLastWin32Error();
  IntPtr t; if(!OpenProcessToken(p,0x0008,out t)) return "opentoken="+Marshal.GetLastWin32Error();
  IntPtr buf=Marshal.AllocHGlobal(64); int ret;
  bool ok=GetTokenInformation(t,25,buf,64,out ret);
  if(!ok) return "getinfo="+Marshal.GetLastWin32Error();
  int rid=Marshal.ReadInt32(buf,8); // TOKEN_MANDATORY_LABEL: SID at ptr? approximate
  CloseHandle(t); CloseHandle(p); Marshal.FreeHGlobal(buf);
  return "ok rid="+rid+" raw="+BitConverter.ToString(Marshal.ReadBytes(buf,0));
 }
}
"@
Add-Type -TypeDefinition $code -Language CSharp
foreach($p in @(Get-Process MIGA -ErrorAction SilentlyContinue)){ "MIGA pid=$($p.Id) session=$($p.SessionId)" | Add-Content $out; [Tok]::IL($p.Id) | Add-Content $out }
"done" | Add-Content $out
