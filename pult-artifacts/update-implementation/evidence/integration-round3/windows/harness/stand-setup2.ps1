$ErrorActionPreference='Continue'
$out='C:\Users\pultqa\AppData\Local\Temp\stand-setup2.txt'
"start $(Get-Date -Format o) admin=$(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))" | Set-Content $out
try {
  $ca='C:\Users\pultqa\AppData\Local\Temp\root-ca.pem'
  "ca_exists=$(Test-Path $ca)" | Add-Content $out
  $cert=New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $ca
  "cert_thumb=$($cert.Thumbprint)" | Add-Content $out
  $store=New-Object System.Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine')
  $store.Open('ReadWrite')
  $existing=$store.Certificates | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
  if(-not $existing){ $store.Add($cert); "CA added" | Add-Content $out } else { "CA present" | Add-Content $out }
  $store.Close()
} catch { "CA ERROR: $($_.Exception.Message)" | Add-Content $out }
& netsh interface portproxy delete v4tov4 listenaddress=127.0.0.1 listenport=18443 2>&1 | Add-Content $out
& netsh interface portproxy add v4tov4 listenaddress=127.0.0.1 listenport=18443 connectaddress=10.0.2.2 connectport=18443 2>&1 | Add-Content $out
& netsh interface portproxy show v4tov4 2>&1 | Add-Content $out
Start-Sleep 2
try { $r=Invoke-WebRequest -UseBasicParsing https://localhost:18443/update/manifest.json -TimeoutSec 20; "HTTP $($r.StatusCode) bytes=$($r.RawContentLength)" | Add-Content $out; [IO.File]::WriteAllBytes('C:\Users\pultqa\AppData\Local\Temp\manifest-via-localhost.json',$r.Content) } catch { "HTTP ERROR: $($_.Exception.Message)" | Add-Content $out }
"done $(Get-Date -Format o)" | Add-Content $out
