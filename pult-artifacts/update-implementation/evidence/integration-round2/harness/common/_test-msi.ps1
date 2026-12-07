Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Get-MsiInfo([string]$Path) {
    $wi = New-Object -ComObject WindowsInstaller.Installer
    $db = $wi.OpenDatabase($Path, 0)
    $props = @{}
    $view = $db.OpenView('SELECT Property, Value FROM Property')
    $view.Execute()
    while ($row = $view.Fetch()) { $props[$row.StringData(1)] = $row.StringData(2) }
    $view.Close()
    $summary = @{}
    try {
        $si = $wi.SummaryInformation($Path, 0)
        foreach ($pid in @(1,2,3,4,5,7,9,12,13,14,18)) {
            try { $v = $si.Property($pid); if ($null -ne $v -and "$v" -ne '') { $summary["$pid"] = "$v" } } catch { }
        }
    } catch { }
    $db.Commit()
    [pscustomobject]@{
        product_name    = $props['ProductName']
        product_version = $props['ProductVersion']
        product_code    = $props['ProductCode']
        upgrade_code    = $props['UpgradeCode']
        manufacturer    = $props['Manufacturer']
        language        = $props['ProductLanguage']
        summary         = $summary
        properties      = $props
    }
}
$x=Get-MsiInfo 'D:\miga-dev\pult-artifacts\update-implementation\final-site\update\MIGA-1.3.36-x64.msi'
$x | Format-List product_name,product_version,product_code
