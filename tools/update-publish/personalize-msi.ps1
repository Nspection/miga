[CmdletBinding()]
param(
    # MIGA-1 reference personalizer (D5): injects the owner site origin into the Property
    # table of a PREBUILT first-install MSI. Identity (ProductCode/UpgradeCode/Version/
    # Language) must not change. Run this BEFORE any Authenticode signing step.
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][string]$UpdateSource,
    [Parameter(Mandatory)][string]$OutFile,
    # Optional Authenticode certificate thumbprint. Injection happens first; if no
    # certificate is provided the output stays unsigned (open condition Q3).
    [string]$CertificateThumbprint,
    # Opt in only for a site that serves both /api.php and the update manifest.
    [switch]$FullPortal
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!(Test-Path -LiteralPath $Msi)) { throw "MSI not found: $Msi" }
$origin = $UpdateSource.Trim().TrimEnd('/')
if ($origin -notmatch '^https://[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])(:443)?$') {
    throw 'UpdateSource must be an https origin without path, query, fragment, userinfo or a non-443 port'
}
$hostPart = ([Uri]($origin + '/')).Host.ToLowerInvariant()
if ($hostPart -in @('localhost', '127.0.0.1') -or $hostPart -match '(^10\.)|(^192\.168\.)|(^169\.254\.)|(^172\.(1[6-9]|2[0-9]|3[01])\.)|(\.local$)') {
    throw 'UpdateSource must be a public site, not a local or private address'
}
$out = [IO.Path]::GetFullPath($OutFile)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $out) | Out-Null

# Windows Installer COM can transiently fail while an antivirus scans a freshly written
# MSI; the helper retries the open instead of failing the personalization run.
function Open-MsiDatabase([string]$Path, [int]$Mode) {
    for ($attempt = 0; $attempt -lt 6; $attempt++) {
        try {
            $installer = New-Object -ComObject WindowsInstaller.Installer
            $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, $Mode))
            return [pscustomobject]@{ installer = $installer; database = $database }
        } catch {
            if ($attempt -eq 5) {
                throw "cannot open MSI database '$Path' (mode $Mode): $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds 400
        }
    }
}

function Close-MsiDatabase($handle) {
    if ($handle -and $handle.database) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($handle.database) }
    if ($handle -and $handle.installer) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($handle.installer) }
    [System.GC]::Collect()
    [System.GC]::WaitForPendingFinalizers()
}

# Injects a Property row in a separate open/close cycle so that no view, record or database
# reference can keep the MSI locked for the following verification read.
function Set-MsiProperty([string]$Path, [string]$Name, [string]$Value) {
    $handle = Open-MsiDatabase $Path 1
    $select = $null
    $row = $null
    $statement = $null
    try {
        $database = $handle.database
        $select = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = '$Name'")
        [void]$select.Execute()
        $row = $select.Fetch()
        [void]$select.Close()
        if ($row) {
            $statement = $database.OpenView("UPDATE ``Property`` SET ``Value`` = '$Value' WHERE ``Property`` = '$Name'")
        } else {
            $statement = $database.OpenView("INSERT INTO ``Property`` (``Property``, ``Value``) VALUES ('$Name', '$Value')")
        }
        [void]$statement.Execute()
        [void]$statement.Close()
        [void]$handle.installer.GetType().InvokeMember('Commit', 'InvokeMethod', $null, $database, @())
    } finally {
        foreach ($object in @($select, $row, $statement)) {
            if ($object) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }
        }
        Close-MsiDatabase $handle
    }
}

function Read-Identity([string]$Path) {
    # Read from a private copy next to the output: an open WindowsInstaller database keeps a
    # lock on the file and the transact-mode open below must never race it.
    $copy = $Path + '.identity-' + [guid]::NewGuid().ToString('N') + '.msi'
    Copy-Item -LiteralPath $Path -Destination $copy -Force
    $handle = $null
    try {
        $handle = Open-MsiDatabase $copy 0
        $identity = [ordered]@{}
        foreach ($property in @('ProductCode', 'UpgradeCode', 'ProductVersion', 'ProductLanguage', 'ProductName')) {
            $view = $handle.database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = '$property'")
            [void]$view.Execute()
            $record = $view.Fetch()
            $identity[$property] = if ($record) { $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1) } else { $null }
            [void]$view.Close()
            [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($view)
        }
        return $identity
    } finally {
        Close-MsiDatabase $handle
        Remove-Item -LiteralPath $copy -Force -ErrorAction SilentlyContinue
    }
}

# Reject a legacy MSI before creating or overwriting the requested portal package.
if ($FullPortal) {
    $handle = Open-MsiDatabase ([IO.Path]::GetFullPath($Msi)) 0
    try {
        $view = $handle.database.OpenView("SELECT ``Value`` FROM ``Registry`` WHERE ``Name`` = 'FullPortal' AND ``Value`` = '[MigaFullPortal]'")
        [void]$view.Execute()
        $supported = $null -ne $view.Fetch()
        [void]$view.Close()
        [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
        if (!$supported) { throw 'This MSI does not support a full portal seed' }
    } finally { Close-MsiDatabase $handle }
}
Copy-Item -LiteralPath $Msi -Destination $out -Force
$before = Read-Identity $out
Set-MsiProperty $out 'MIGA_UPDATE_SOURCE' $origin
$portalFlag = if ($FullPortal) { '1' } else { '0' }
Set-MsiProperty $out 'MigaFullPortal' $portalFlag

# Verify: same identity, the property is present and the seed component still references it.
$after = Read-Identity $out
foreach ($name in $before.Keys) {
    if ($before[$name] -ne $after[$name]) { throw "MSI identity changed during personalization: $name" }
}
$check = Read-Identity $out
$handle = Open-MsiDatabase $out 0
$view = $record = $seed = $seedRecord = $null
try {
    $database = $handle.database
    $view = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = 'MIGA_UPDATE_SOURCE'")
    [void]$view.Execute()
    $record = $view.Fetch()
    if (!$record) { throw 'MIGA_UPDATE_SOURCE was not injected' }
    $value = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    if ($value -ne $origin) { throw "Injected origin differs: $value" }
    [void]$view.Close()
    [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)
    [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    $view = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = 'MigaFullPortal'")
    [void]$view.Execute()
    $record = $view.Fetch()
    if (!$record -or $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1) -ne $portalFlag) {
        throw 'Incorrect portal flag in MSI'
    }
    [void]$view.Close()
    # The MSI SQL grammar treats backslash specially inside literals, so the Registry table is
    # read without a WHERE clause on Key and filtered here.
    $seed = $database.OpenView("SELECT ``Key``, ``Name``, ``Value`` FROM ``Registry``")
    [void]$seed.Execute()
    $seedRecord = $null
    $hasPortalFlag = $false
    while ($candidate = $seed.Fetch()) {
        $seedKey = $candidate.GetType().InvokeMember('StringData', 'GetProperty', $null, $candidate, 1)
        $seedName = $candidate.GetType().InvokeMember('StringData', 'GetProperty', $null, $candidate, 2)
        if ($seedKey -eq 'SOFTWARE\MIGA\Client\UpdateSourceSeed' -and $seedName -eq 'Origin') { $seedRecord = $candidate; continue }
        if ($seedKey -eq 'SOFTWARE\MIGA\Client\UpdateSourceSeed' -and $seedName -eq 'FullPortal') {
            $hasPortalFlag = $candidate.GetType().InvokeMember('StringData', 'GetProperty', $null, $candidate, 3) -ceq '[MigaFullPortal]'
        }
        [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($candidate)
    }
    if ($FullPortal -and !$hasPortalFlag) { throw 'This MSI does not support a full portal seed' }
    if (!$seedRecord) { throw 'The seed component is missing: the shared MSI is not a MIGA-1 package' }
    $seedValue = $seedRecord.GetType().InvokeMember('StringData', 'GetProperty', $null, $seedRecord, 3)
    if ($seedValue -ne '[MIGA_UPDATE_SOURCE]') { throw 'The seed component does not reference MIGA_UPDATE_SOURCE' }
    [void]$seed.Close()
} finally {
    foreach ($object in @($view, $record, $seed, $seedRecord)) {
        if ($object) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }
    }
    Close-MsiDatabase $handle
}

$signature = 'none'
if ($CertificateThumbprint) {
    # Signing strictly AFTER the injection (MIGA-1 D5 requirement).
    $result = Set-AuthenticodeSignature -FilePath $out -Certificate (Get-Item "Cert:\LocalMachine\My\$CertificateThumbprint")
    if ($result.Status -ne 'Valid') { throw "Authenticode signing failed: $($result.StatusMessage)" }
    $signature = $CertificateThumbprint
}

[pscustomobject]@{
    source_msi = [IO.Path]::GetFullPath($Msi)
    personalized_msi = $out
    update_source = $origin
    full_portal = $FullPortal.IsPresent
    product_code = $after.ProductCode
    upgrade_code = $after.UpgradeCode
    product_version = $after.ProductVersion
    product_language = $after.ProductLanguage
    identity_unchanged = $true
    seed_references_property = $true
    authenticode = $signature
    sha256 = (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant()
    size = (Get-Item -LiteralPath $out).Length
    note = if ($signature -eq 'none') { 'Unsigned first-install MSI: Authenticode is an open release condition (Q3).' } else { 'Signed after injection.' }
} | ConvertTo-Json -Depth 4
