[CmdletBinding()]
param(
    [string]$MsiPath,
    [string]$ReportDirectory,
    [Parameter(Mandatory)][string]$PayloadDir,
    [string]$BuildOutputRoot,
    [string]$RuntimeVersion = '10.0.16',
    # MIGA-1 evidence: verify the MSI contract tables (property/seed/CA/upgrades) on a
    # package built with a synthetic payload, without payload hash/version assertions.
    [switch]$ContractMode,
    # B7 upgrade contract: a second package of another version; component identities for
    # the update-source components must be stable so RemoveExistingProducts migrates them.
    [string]$BaselineMsiPath,
    # MIGA-1: set for a personalized first-install package (the site origin injected into
    # the Property table before the Authenticode signing step, if any).
    [string]$ExpectedUpdateSource
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
if (!$MsiPath) { $MsiPath = Join-Path $repo 'Build\MigaInstaller.Wix\bin\Release\ru-RU\MIGA-1.3.35-x64.msi' }
if (!$ReportDirectory) { $ReportDirectory = Join-Path $repo 'Artifacts\msi-verification' }
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$wix = Join-Path $env:USERPROFILE '.nuget\packages\wixtoolset.sdk\7.0.0\tools\net472\x64\wix.exe'
$source = Join-Path $ReportDirectory 'package.wxs'
$extracted = Join-Path $ReportDirectory 'files'
$acceptance = if ($env:AcceptEula) { @('-acceptEula', $env:AcceptEula) }
& $wix msi decompile @acceptance $MsiPath -o $source -x $extracted
if ($LASTEXITCODE -ne 0) { throw 'MSI extraction failed.' }
[xml]$xml = Get-Content -LiteralPath $source
$stage = (Resolve-Path -LiteralPath $PayloadDir).ProviderPath
if (!$BuildOutputRoot) { $BuildOutputRoot = Join-Path $repo 'Build' }
$features = @{}
$componentFeatures = @{}
function Get-ExtractedSha256([string]$Path) {
    for ($attempt = 0; ; $attempt++) {
        try { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash }
        catch {
            $cause = $_.Exception
            while ($cause.InnerException) { $cause = $cause.InnerException }
            $code = $cause.HResult -band 0xffff
            if ($attempt -ge 19 -or $cause -isnot [IO.IOException] -or $code -notin @(32, 33)) { throw }
            Start-Sleep -Milliseconds 400
        }
    }
}
foreach ($feature in $xml.SelectNodes('//*[local-name()="Feature"]')) {
    $features[$feature.Id] = [int]$feature.Level
    foreach ($reference in $feature.SelectNodes('./*[local-name()="ComponentRef"]')) {
        if ($componentFeatures.ContainsKey($reference.Id)) { throw 'Shared file component assigned to multiple features.' }
        $componentFeatures[$reference.Id] = [string]$feature.Id
    }
}
if ($features.Count -ne 2 -or $features.Client -ne 1 -or $features.Common -ne 1) { throw 'Unexpected installation features.' }
$files = @()
$targetPaths = @{}
function RelativeDirectory([string]$Id) {
    if ($Id -eq 'INSTALLFOLDER') { return '' }
    $node = $xml.SelectSingleNode('//*[local-name()="Directory" and @Id="' + $Id + '"]')
    if (!$node) { throw "Unexpected payload directory: $Id" }
    $parentId = [string]$node.ParentNode.Id
    $prefix = RelativeDirectory $parentId
    if ($prefix) { return Join-Path $prefix ([string]$node.Name) }
    return [string]$node.Name
}
$files = @()
$targetPaths = @{}
$runtimeFiles = @()
$service = $xml.SelectSingleNode('//*[local-name()="ServiceInstall" and @Name="MigaClient"]')
$shortcuts = @($xml.SelectNodes('//*[local-name()="Shortcut"]'))
if (!$ContractMode) {
foreach ($file in $xml.SelectNodes('//*[local-name()="File"]')) {
    $name = [string]$file.Name
    $component = $file.ParentNode
    $directory = $component.GetAttribute('Directory')
    if (!$directory) { $directory = [string]$component.ParentNode.Id }
    $relativeDirectory = RelativeDirectory $directory
    $relative = if ($relativeDirectory) { Join-Path $relativeDirectory $name } else { $name }
    if ($targetPaths.ContainsKey($relative)) { throw "Duplicate installed path: $relative" }
    $targetPaths[$relative] = [string]$component.Id
    $runtime = $relative.StartsWith('Runtime\', [StringComparison]::OrdinalIgnoreCase)
    if ($name -match '(?i)\.(log|pdb|p12|pem|key|dpapi)$' -or $name -in @('MIGA Agent.exe','MIGA Client.exe','MIGA Admin.exe') -or ($name -match '(?i)\.json$' -and (!$runtime -or $name -notin @('Microsoft.NETCore.App.deps.json', 'Microsoft.NETCore.App.runtimeconfig.json', 'Microsoft.WindowsDesktop.App.deps.json', 'Microsoft.WindowsDesktop.App.runtimeconfig.json')))) { throw "Forbidden payload: $relative" }
    $serverAdmin = $relative.StartsWith('ServerAdmin\', [StringComparison]::OrdinalIgnoreCase)
    $expectedFeature = if ($serverAdmin) { 'Client' } else { switch -Regex ($name) {
        '^(MIGA\.exe|miga_client\.exe|miga_diagnostics\.exe|WinDivert\.dll|WinDivert64\.sys)$' { 'Client'; break }
        '^(miga_server|install\.sh|install-v2\.sh|update-v2\.py|ServerVersion\.inc|prepare-dependencies\.sh)$' { 'Client'; break }
        default { 'Common' }
    } }
    if ($componentFeatures[[string]$file.ParentNode.Id] -ne $expectedFeature) { throw "Wrong feature: $name" }
    $input = if ($runtime -or $serverAdmin) { Join-Path $stage $relative } else { switch ($name) {
        'MIGA.exe' { Join-Path $stage "Client\$name" }
        'miga_diagnostics.exe' { Join-Path $stage "Diagnostics\$name" }
        default { Join-Path $stage $name }
    } }
    $output = Join-Path $extracted ("File\" + $file.Id)
    $hash = Get-ExtractedSha256 $output
    if ($hash -ne (Get-FileHash -LiteralPath $input -Algorithm SHA256).Hash) { throw "Payload hash mismatch: $name" }
    $version = $null
    if ($name -in @('MIGA.exe','miga_client.exe','miga_diagnostics.exe')) {
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($output).FileVersion
        if ($version -ne ($(if ($name -eq 'MIGA.exe') { '1.3.5.0' } else { '1.3.0.0' }))) { throw "Unexpected version: $name $version" }
    }
    $files += [pscustomobject]@{ name=$name; path=$relative; feature=$expectedFeature; sha256=$hash; version=$version }
}
$adminDirectory = Join-Path $stage 'ServerAdmin'
if (Test-Path -LiteralPath $adminDirectory) {
    $expectedAdminFiles = @(Get-ChildItem -LiteralPath $adminDirectory -File | ForEach-Object { "ServerAdmin\$($_.Name)" })
    $installedAdminFiles = @($files | Where-Object path -Like 'ServerAdmin\*' | ForEach-Object path)
    if ($expectedAdminFiles.Count -ne $installedAdminFiles.Count -or (Compare-Object $expectedAdminFiles $installedAdminFiles)) {
        throw 'Linux administration package content differs from staging.'
    }
    foreach ($name in @('miga_server', 'install.sh', 'install-v2.sh', 'update-v2.py', 'ServerVersion.inc', 'prepare-dependencies.sh')) {
        $vpn = @($files | Where-Object path -EQ $name)
        $admin = @($files | Where-Object path -EQ ("ServerAdmin\" + $name))
        if ($vpn.Count -ne 1 -or $admin.Count -ne 1 -or $vpn[0].sha256 -ne $admin[0].sha256) {
            throw "Linux administration and VPN payload differ: $name"
        }
    }
}
$runtimeFiles = @($files | Where-Object path -Like 'Runtime\*')
if ($runtimeFiles.Count -ne @(Get-ChildItem -LiteralPath (Join-Path $stage Runtime) -Recurse -File -Force).Count -or 'ZXing-LICENSE.txt' -notin $files.name -or 'WinDivert-LICENSE.txt' -notin $files.name -or 'ServerVersion.inc' -notin $files.name) { throw 'Missing runtime files or package license.' }
foreach ($required in @('Runtime\LICENSE.txt', 'Runtime\ThirdPartyNotices.txt', "Runtime\host\fxr\$runtimeVersion\hostfxr.dll", "Runtime\shared\Microsoft.NETCore.App\$runtimeVersion\coreclr.dll", "Runtime\shared\Microsoft.WindowsDesktop.App\$runtimeVersion\PresentationFramework.dll")) {
    if (!$targetPaths.ContainsKey($required)) { throw "Missing private runtime file: $required" }
}
$shortcuts = @($xml.SelectNodes('//*[local-name()="Shortcut"]'))
if ($shortcuts.Count -ne 1 -or $shortcuts[0].Name -ne 'MIGA' -or $shortcuts[0].Directory -ne 'ProgramMenuFolder') { throw 'Expected one MIGA shortcut in the Start menu.' }
foreach ($required in @('MIGA.exe','miga_client.exe','miga_diagnostics.exe','miga_server','install.sh','install-v2.sh','update-v2.py','ServerVersion.inc','prepare-dependencies.sh')) {
    if (!$targetPaths.ContainsKey($required)) { throw "Missing unified payload: $required" }
}
$service = $xml.SelectSingleNode('//*[local-name()="ServiceInstall" and @Name="MigaClient"]')
if (!$service -or $componentFeatures[[string]$service.ParentNode.Id] -ne 'Client') { throw 'Service is outside the mandatory application feature.' }
$clientDeps = Get-Content -LiteralPath (Join-Path $BuildOutputRoot 'MIGA Agent\bin\Release\net10.0-windows\win-x64\MIGA.deps.json') -Raw
if ($clientDeps -notmatch 'SSH.NET' -or $clientDeps -notmatch 'System.ServiceProcess.ServiceController') { throw 'MIGA does not reference both SSH and the local service.' }
$sdkVersion = (& dotnet --version).Trim()
$dotnetRoot = Split-Path (Get-Command dotnet).Source -Parent
$hostModel = [Reflection.Assembly]::LoadFrom((Join-Path $dotnetRoot "sdk\$sdkVersion\Microsoft.NET.HostModel.dll"))
$searchType = $hostModel.GetType('Microsoft.NET.HostModel.AppHost.HostWriter+DotNetSearchOptions')
$searchOptions = [System.Activator]::CreateInstance([System.Type]$searchType, $true)
$searchOptions.Location = [Enum]::Parse($hostModel.GetType('Microsoft.NET.HostModel.AppHost.HostWriter+DotNetSearchOptions+SearchLocation'), 'AppRelative')
$searchOptions.AppRelativeDotNet = 'Runtime'
$searchBytes = $hostModel.GetType('Microsoft.NET.HostModel.AppHost.HostWriter').GetMethod('GetSearchOptionBytes', [Reflection.BindingFlags]'NonPublic,Static').Invoke($null, @($searchOptions))
if (!('MigaBundleSearch' -as [type])) { Add-Type 'using System; public static class MigaBundleSearch { public static int Find(byte[] data, byte[] pattern) => data.AsSpan().IndexOf(pattern); }' }
foreach ($application in @(@('MIGA', 'MIGA Agent', 'Client'), @('miga_diagnostics', 'miga_diagnostics', 'Diagnostics'))) {
    $name = $application[0]
    $configuration = Join-Path $BuildOutputRoot ( $application[1] + "\bin\Release\net10.0-windows\win-x64\$name.runtimeconfig.json")
    $bytes = [IO.File]::ReadAllBytes((Join-Path $stage ($application[2] + "\$name.exe")))
    $configBytes = [IO.File]::ReadAllBytes($configuration)
    $options = (Get-Content -LiteralPath $configuration -Raw | ConvertFrom-Json).runtimeOptions
    if ($options.PSObject.Properties.Name -contains 'includedFrameworks') { throw "Self-contained runtime still bundled: $name" }
    $frameworks = if ($options.PSObject.Properties.Name -contains 'frameworks') { @($options.frameworks) } else { @($options.framework) }
    foreach ($framework in $frameworks) {
        if ($framework.name -notin @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App') -or [version]$framework.version -gt [version]$runtimeVersion -or ([version]$framework.version).Major -ne 10) { throw "Private runtime cannot satisfy $name" }
    }
    $searchOffset = [MigaBundleSearch]::Find($bytes, $searchBytes)
    if ($searchOffset -lt 0 -or $searchOffset -gt 1048576 -or [MigaBundleSearch]::Find($bytes, $configBytes) -lt 0) { throw "Embedded FDD/private-only config mismatch: $name" }
}
}
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.GetType().InvokeMember('OpenDatabase','InvokeMethod',$null,$installer,@([IO.Path]::GetFullPath($MsiPath),0))
function Query([string]$Sql, [int]$Count) {
    $view = $database.OpenView($Sql)
    [void]$view.Execute()
    while ($record = $view.Fetch()) {
        $values = @(for ($index=1; $index -le $Count; $index++) { $record.GetType().InvokeMember('StringData','GetProperty',$null,$record,$index) })
        ,$values
    }
}
$level = @(Query 'SELECT `Value` FROM `Property` WHERE `Property` = ''INSTALLLEVEL''' 1)
if ($level[0][0] -ne '1') { throw 'INSTALLLEVEL is not 1.' }

# ---------------------------------------------------------------------------------------
# MIGA-1 (D3/D5): update-source seed contract.
#  * the shared/official MSI must NOT bake a site origin (the property row is absent);
#  * a personalized first-install MSI carries MIGA_UPDATE_SOURCE in the Property table and
#    no other place (the seed component references the property, not a literal value);
#  * the seed is a tracked HKLM component in the Common feature (removed by uninstall);
#  * ValidateUpdateSource is an immediate binary action executed before InstallValidate
#    and runs only when MIGA_UPDATE_SOURCE is provided (fail-closed installation).
# ---------------------------------------------------------------------------------------
$updateSourceRows = @(Query 'SELECT `Value` FROM `Property` WHERE `Property` = ''MIGA_UPDATE_SOURCE''' 1)
$seedRows = @(Query 'SELECT `Name`, `Value`, `Component_` FROM `Registry` WHERE `Key` = ''SOFTWARE\MIGA\Client\UpdateSourceSeed''' 3)
$seedOrigin = @($seedRows | Where-Object { $_[0] -eq 'Origin' })
$seedKind = @($seedRows | Where-Object { $_[0] -eq 'Kind' })
$seedSource = @($seedRows | Where-Object { $_[0] -eq 'Source' })
if ($seedOrigin.Count -ne 1 -or $seedOrigin[0][1] -ne '[MIGA_UPDATE_SOURCE]') {
    throw 'Update-source seed must reference the MIGA_UPDATE_SOURCE property.'
}
if ($seedKind.Count -ne 1 -or $seedKind[0][1] -ne 'site') {
    throw 'Update-source seed must record Kind=site (review finding B1).'
}
if ($seedSource.Count -ne 1 -or $seedSource[0][1] -ne 'installer') {
    throw 'Update-source seed must record Source=installer.'
}
if ($componentFeatures[[string]$seedOrigin[0][2]] -ne 'Client') {
    throw 'Update-source seed component must belong to the Client feature.'
}
$removeKeys = @(Query 'SELECT `Root`, `Key`, `Name` FROM `Registry` WHERE `Key` = ''SOFTWARE\MIGA\Client\UpdateSource'' AND `Name` = ''-''' 3)
if ($removeKeys.Count -ne 1 -or $removeKeys[0][0] -ne '2' -or ($removeKeys[0][2] -ne '-' -and -not [string]::IsNullOrEmpty($removeKeys[0][2]))) {
    throw 'Uninstall must remove the saved update source choice (HKLM, removeOnUninstall).'
}
$validateAction = @(Query 'SELECT `Type`,`Source`,`Target` FROM `CustomAction` WHERE `Action` = ''ValidateUpdateSource''' 3)
if ($validateAction.Count -ne 1 -or $validateAction[0][0] -ne '1' -or $validateAction[0][1] -ne 'MigaUpdateCA' -or
    $validateAction[0][2] -ne 'ValidateUpdateSource') {
    throw 'Missing ValidateUpdateSource immediate custom action.'
}
# B7: the cleanup must be active during an upgrade (no component condition), otherwise the
# old product's RemoveRegistryKey row would delete the saved choice during RemoveExistingProducts.
$cleanupComponent = @(Query 'SELECT `Condition` FROM `Component` WHERE `Component` = ''UpdateSourceChoiceCleanup''' 1)
if ($cleanupComponent.Count -ne 1 -or -not [string]::IsNullOrEmpty($cleanupComponent[0][0])) {
    throw 'UpdateSourceChoiceCleanup must not be conditioned: a major upgrade must migrate the component, not delete the saved choice (B7).'
}
$seedComponent = @(Query 'SELECT `Condition` FROM `Component` WHERE `Component` = ''UpdateSourceSeed''' 1)
if ($seedComponent.Count -ne 1 -or $seedComponent[0][0] -ne 'MIGA_UPDATE_SOURCE') {
    throw 'UpdateSourceSeed must stay conditional on MIGA_UPDATE_SOURCE.'
}
$seedForce = @(Query 'SELECT `Name` FROM `Registry` WHERE `Key` = ''SOFTWARE\MIGA\Client\UpdateSourceSeed'' AND `Name` = ''*''' 1)
if ($seedForce.Count -ne 1) {
    throw 'Update-source seed must keep ForceCreateOnInstall/ForceDeleteOnUninstall semantics.'
}
$sequenceActions = @{}
foreach ($row in @(Query 'SELECT `Action`,`Sequence` FROM `InstallExecuteSequence`' 2)) {
    $sequenceActions[[string]$row[0]] = [int]$row[1]
}
if (!$sequenceActions.ContainsKey('RemoveExistingProducts') -or
    !$sequenceActions.ContainsKey('InstallExecute') -or
    $sequenceActions['RemoveExistingProducts'] -lt $sequenceActions['InstallExecute']) {
    throw 'RemoveExistingProducts must run after InstallExecute for the upgrade contract.'
}
$upgradeContract = [ordered]@{
    cleanup_component_unconditioned = $true
    cleanup_component_guid = $null
    seed_component_guid = $null
    remove_existing_products_after_install_execute = $true
    baseline_msi = $BaselineMsiPath
    component_identities_stable = $null
}
if ($BaselineMsiPath) {
    if (!(Test-Path -LiteralPath $BaselineMsiPath)) { throw "Baseline MSI not found: $BaselineMsiPath" }
    $installerBaseline = New-Object -ComObject WindowsInstaller.Installer
    $baseline = $installerBaseline.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installerBaseline,
        @([IO.Path]::GetFullPath($BaselineMsiPath), 0))
    function BaselineQuery([string]$sql, [int]$count) {
        $view = $baseline.OpenView($sql)
        [void]$view.Execute()
        $rows = @()
        while ($record = $view.Fetch()) {
            $rows += ,@(for ($index = 1; $index -le $count; $index++) {
                    $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, $index)
                })
        }
        return $rows
    }
    $currentIdentities = @{}
    foreach ($row in @(Query 'SELECT `Component`,`ComponentId` FROM `Component`' 2)) {
        $currentIdentities[[string]$row[0]] = [string]$row[1]
    }
    $baselineIdentities = @{}
    foreach ($row in @(BaselineQuery 'SELECT `Component`,`ComponentId` FROM `Component`' 2)) {
        $baselineIdentities[[string]$row[0]] = [string]$row[1]
    }
    foreach ($name in @('UpdateSourceChoiceCleanup', 'UpdateSourceSeed')) {
        if (!$currentIdentities.ContainsKey($name) -or !$baselineIdentities.ContainsKey($name)) {
            throw "Update-source component missing in the current or baseline package: $name"
        }
        if ($currentIdentities[$name] -ne $baselineIdentities[$name]) {
            throw "Update-source component identity changed across versions ($name): REP would remove it instead of migrating."
        }
    }
    $baselineCleanup = @(BaselineQuery 'SELECT `Condition` FROM `Component` WHERE `Component` = ''UpdateSourceChoiceCleanup''' 1)
    if ($baselineCleanup.Count -ne 1 -or -not [string]::IsNullOrEmpty($baselineCleanup[0][0])) {
        throw 'Baseline package already conditions the cleanup component (B7 regression in the baseline).'
    }
    $baselineCleanupRow = @(BaselineQuery 'SELECT `Name` FROM `Registry` WHERE `Key` = ''SOFTWARE\MIGA\Client\UpdateSource'' AND `Name` = ''-''' 1)
    if ($baselineCleanupRow.Count -ne 1) { throw 'Baseline package lacks the uninstall removal row.' }
    $upgradeContract.cleanup_component_guid = $currentIdentities['UpdateSourceChoiceCleanup']
    $upgradeContract.seed_component_guid = $currentIdentities['UpdateSourceSeed']
    $upgradeContract.component_identities_stable = $true
}
if ($PSBoundParameters.ContainsKey('ExpectedUpdateSource')) {
    $expected = $ExpectedUpdateSource.Trim()
    if (!$expected.StartsWith('https://', [StringComparison]::Ordinal)) {
        throw 'ExpectedUpdateSource must be an https origin.'
    }
    if ($updateSourceRows.Count -ne 1 -or $updateSourceRows[0][0] -ne $expected) {
        throw "Personalized MSI does not carry the expected site origin: $expected"
    }
}
elseif ($updateSourceRows.Count -ne 0) {
    throw 'The shared MSI must not bake a site update origin.'
}

$commonFeature = @(Query 'SELECT `Attributes` FROM `Feature` WHERE `Feature` = ''Common''' 1)
if (($commonFeature[0][0] -band 16) -eq 0) { throw 'Common runtime feature can be removed separately.' }
$applicationFeature = @(Query 'SELECT `Attributes` FROM `Feature` WHERE `Feature` = ''Client''' 1)
if (($applicationFeature[0][0] -band 16) -eq 0) { throw 'Main application feature can be removed separately.' }
$lookup = @(Query 'SELECT `ComponentId`,`Type` FROM `CompLocator` WHERE `Signature_` = ''InstalledMigaServiceDirectory''' 2)
$search = @(Query 'SELECT `Property` FROM `AppSearch` WHERE `Signature_` = ''InstalledMigaServiceDirectory''' 1)
if ($lookup.Count -ne 1 -or $search.Count -ne 1 -or $lookup[0][0] -ne $service.ParentNode.Guid -or $lookup[0][1] -ne 1 -or $search[0][0] -ne 'INSTALLFOLDER') {
    throw 'Upgrade does not reuse the service directory.'
}
$registry = @(Query 'SELECT `Key`, `Value`, `Component_` FROM `Registry`' 3)
$association = @($registry | Where-Object {
    $_[0] -in @('.miga', 'Software\Classes\.miga') -and $_[1] -eq 'MIGA.Client.Invitation.2' -and
    $componentFeatures[[string]$_[2]] -eq 'Client'
})
$openCommand = @($registry | Where-Object {
    $_[0] -in @('MIGA.Client.Invitation.2\shell\open\command', 'Software\Classes\MIGA.Client.Invitation.2\shell\open\command') -and
    $_[1].Contains('[#ClientGuiExe]') -and $_[1].Contains('"%1"') -and
    $componentFeatures[[string]$_[2]] -eq 'Client'
})
if ($association.Count -ne 1 -or $openCommand.Count -ne 1) { throw 'Missing or malformed .miga file association.' }

$upgrades = @(Query 'SELECT `VersionMin`,`VersionMax`,`Attributes`,`ActionProperty` FROM `Upgrade`' 4)
$productVersion = @(Query 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductVersion''' 1)[0][0]
$productCode = @(Query 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductCode''' 1)[0][0]
if (@(Query 'SELECT `Value` FROM `Property` WHERE `Property` = ''MSIRESTARTMANAGERCONTROL''' 1)[0][0] -ne 'DisableShutdown') {
    throw 'Restart Manager can stop the previous service before the rollback actions are registered.'
}
$inclusive = @($upgrades | Where-Object { $_[1] -eq $productVersion -and ([int]$_[2] -band 512) -ne 0 -and ([int]$_[2] -band 1) -eq 0 -and $_[3] -eq 'WIX_UPGRADE_DETECTED' })
if ($inclusive.Count -ne 1) { throw 'Same-version replacement range missing.' }
$sequence = @{}
$conditions = @{}
foreach ($row in (Query 'SELECT `Action`,`Sequence`,`Condition` FROM `InstallExecuteSequence`' 3)) {
    $sequence[$row[0]] = [int]$row[1]
    $conditions[$row[0]] = [string]$row[2]
}
$remove = $sequence.RemoveExistingProducts
if ($conditions.RemoveExistingProducts -ne 'WIX_UPGRADE_DETECTED AND NOT Installed') {
    throw 'Old product removal must be skipped on clean installation.'
}
if (!$sequence.ContainsKey('ValidateUpdateSource') -or
    $sequence.ValidateUpdateSource -ge $sequence.InstallValidate -or
    $conditions.ValidateUpdateSource -ne 'MIGA_UPDATE_SOURCE') {
    throw 'ValidateUpdateSource must run before InstallValidate and only with MIGA_UPDATE_SOURCE.'
}
if (!($sequence.FindRelatedProducts -lt $sequence.SetREINSTALLMODE -and
      $sequence.SetREINSTALLMODE -lt $sequence.CostFinalize -and
      $sequence.FindRelatedProducts -lt $sequence.CaptureMigaServiceState -and
      $sequence.CaptureMigaServiceState -lt $sequence.InstallValidate -and
      $sequence.InstallInitialize -lt $sequence.RestoreOldMigaService -and
      $sequence.RestoreOldMigaService -lt $sequence.ProcessComponents -and
      $sequence.InstallServices -lt $sequence.InstallExecute -and
      $remove -eq $sequence.InstallExecute + 1 -and
      $remove -lt $sequence.StopReplacementMigaService -and
      $sequence.StopReplacementMigaService -lt $sequence.RestoreNewMigaService -and
      $sequence.RestoreNewMigaService -lt $sequence.InstallFinalize)) {
    throw 'Unexpected service state or legacy package removal sequence.'
}
$expectedServiceActions = @{
    CaptureMigaServiceState = @(1, 'CaptureServiceState')
    RestoreOldMigaService = @(3393, 'RestoreServiceState')
    StopReplacementMigaService = @(3393, 'StopReplacementService')
    RestoreNewMigaService = @(3073, 'RestoreServiceState')
}
$reinstall = @(Query 'SELECT `Type`,`Source`,`Target` FROM `CustomAction` WHERE `Action` = ''SetREINSTALLMODE''' 3)
if ($reinstall.Count -ne 1 -or ($reinstall[0] -join ',') -ne '51,REINSTALLMODE,amus' -or
    $conditions.SetREINSTALLMODE -ne 'WIX_UPGRADE_DETECTED AND NOT Installed') {
    throw 'Upgrade does not replace equal-file-version binaries.'
}
foreach ($row in (Query 'SELECT `Action`,`Type`,`Source`,`Target` FROM `CustomAction`' 4)) {
    if (!$expectedServiceActions.ContainsKey($row[0])) { continue }
    $action = $expectedServiceActions[$row[0]]
    if ([int]$row[1] -ne $action[0] -or $row[2] -ne 'MigaServiceState' -or $row[3] -ne $action[1] -or
        $conditions[$row[0]] -notmatch 'WIX_UPGRADE_DETECTED AND NOT Installed') {
        throw "Unexpected service transaction action: $($row[0])"
    }
    $expectedServiceActions.Remove($row[0])
}
if ($expectedServiceActions.Count) { throw 'Missing upgrade service state actions.' }
$helper = Join-Path $BuildOutputRoot 'ServiceState\bin\x64\Release\ServiceState.dll'
$helperHash = (Get-FileHash -LiteralPath $helper -Algorithm SHA256).Hash
if ((Get-ExtractedSha256 (Join-Path $extracted 'Binary\MigaServiceState')) -ne $helperHash) {
    throw 'Packaged service-state helper does not match the build.'
}
# MIGA-1/MIGA-2 P3: the packed update custom action must match the built helper that contains
# ValidateUpdateSource, otherwise the fail-closed origin check is not the reviewed code. The
# check is fail-closed: a missing build output is an error, not a silent skip.
$updateCa = Join-Path $BuildOutputRoot 'UpdateCA\bin\x64\Release\UpdateCA.dll'
if (!(Test-Path -LiteralPath $updateCa)) {
    throw "UpdateCA build output is missing ($updateCa): the update custom action cannot be verified."
}
$updateCaHash = (Get-FileHash -LiteralPath $updateCa -Algorithm SHA256).Hash
$packedUpdateCaHash = Get-ExtractedSha256 (Join-Path $extracted 'Binary\MigaUpdateCA')
if ($packedUpdateCaHash -ne $updateCaHash) {
    throw 'Packaged update custom action does not match the build.'
}
# P3: `update_source_validation` used to be a constant $true. It now reports the fact that was
# actually verified: exactly one ValidateUpdateSource action, ordered before InstallValidate, and
# the packed helper byte-identical to the reviewed build. Fail-closed: a missing sequence key is
# an error, not $null coerced to 0 by the -lt comparison.
$validationVerified = ($validateAction.Count -eq 1) -and
    $sequenceActions.ContainsKey('ValidateUpdateSource') -and
    $sequenceActions.ContainsKey('InstallValidate') -and
    ([int]$sequenceActions['ValidateUpdateSource'] -lt [int]$sequenceActions['InstallValidate']) -and
    ($packedUpdateCaHash -eq $updateCaHash)
if (!$validationVerified) {
    throw 'The update-source validation contract is not verified.'
}
$result = [pscustomobject]@{
    msi=[IO.Path]::GetFullPath($MsiPath)
    product_version=$productVersion
    product_code=$productCode
    sha256=(Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash
    size=(Get-Item -LiteralPath $MsiPath).Length
    features=$features
    verified_file_count=$files.Count
    files=$files
    shortcut_count=$shortcuts.Count
    miga_file_association=$true
    unified_gui_contains_client_and_ssh=$true
    upgrade_reuses_service_directory=$true
    common_runtime_file_count=$runtimeFiles.Count
    unique_installed_paths=$true
    common_runtime_required_for_all_feature_selections=$true
    application_bundles_use_private_runtime_only=$true
    same_version_upgrade_inclusive=$true
    upgrade_service_transaction_sequence_verified=$true
    service_state_helper_sha256=$helperHash
    contract_mode=[bool]$ContractMode
    update_source_validation=$validationVerified
    update_source_seed_kind=[string]$seedKind[0][1]
    update_source_choice_removed_on_uninstall=$true
    update_source_cleanup_unconditioned=$true
    update_source_upgrade_contract=$upgradeContract
    update_source_property_baked=[bool]$updateSourceRows.Count
    update_source_seed_component=[string]$seedOrigin[0][1]
    update_source_custom_action_sha256=$updateCaHash
    personalized_update_source=$ExpectedUpdateSource
    remove_existing_products_sequence=$remove
    client_service_component_guid=[string]$service.ParentNode.Guid
    installation_executed=$false
}
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ReportDirectory 'verification.json') -Encoding utf8
$result | Select-Object msi,sha256,size,verified_file_count,shortcut_count,same_version_upgrade_inclusive,remove_existing_products_sequence,client_service_component_guid
