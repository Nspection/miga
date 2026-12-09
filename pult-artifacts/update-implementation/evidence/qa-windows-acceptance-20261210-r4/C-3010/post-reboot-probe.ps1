$markerPath = 'C:\ProgramData\MIGA\updates\state.json'
$svc = Get-Service MigaClient -ErrorAction SilentlyContinue
$arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -eq 'M.I.G.A.' } | Select-Object DisplayVersion)
$marker = if (Test-Path $markerPath) { [IO.File]::ReadAllText($markerPath) } else { $null }
[ordered]@{ marker = $marker; service = "$($svc.Status)"; version = @($arp)[0].DisplayVersion } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath 'C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\install3010-r2-1125-5\post-reboot.json' -Encoding UTF8