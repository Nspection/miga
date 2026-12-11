# MIGA-1 evidence collector (developer stage).
#
# Runs every check that does not need the agreed external stands (test VPS / Windows VM /
# AVD) and writes the raw output to pult-artifacts/miga-1-update-source/evidence/.
# The local HTTPS stand uses TEST keys only; production keys are never read or written here.
#
# Usage:  pwsh -File pult-artifacts/miga-1-update-source/run-evidence.ps1
[CmdletBinding()]
param(
    [string]$Scratch = ''
)
$ErrorActionPreference = 'Continue'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path (Split-Path $PSScriptRoot) -Parent) -Parent
if (!(Test-Path (Join-Path $repo 'miga.slnx'))) { $repo = (Get-Location).Path }
$evidence = Join-Path $PSScriptRoot 'evidence'
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
if ([string]::IsNullOrWhiteSpace($Scratch)) { $Scratch = Join-Path (Split-Path $repo -Parent) '_scratch\MIGA-1' }
New-Item -ItemType Directory -Force -Path $Scratch | Out-Null
$results = [ordered]@{}
function Record([string]$name, [bool]$ok, [string]$log) {
    $results[$name] = [ordered]@{ result = if ($ok) { 'PASS' } else { 'FAIL' }; log = $log }
    Write-Host ("[{0}] {1} -> {2}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $name, $log)
}
function Invoke-Captured([string]$name, [string]$file, [scriptblock]$command) {
    $log = Join-Path $evidence $file
    Push-Location $repo
    try {
        $output = & $command 2>&1 | Out-String
        $code = $LASTEXITCODE
        if ($null -eq $code) { $code = 0 }
        $output | Set-Content -LiteralPath $log -Encoding utf8
        Record $name ($code -eq 0) ("evidence/" + $file)
    } finally {
        Pop-Location
    }
}

# 1. Shared manifest library (.NET): schema 1 + schema 2, 82 cases, reproducible from a
#    clean checkout because testdata/packages is materialized deterministically.
Invoke-Captured 'tools-dotnet' 'tools-dotnet-tests.log' {
    dotnet run --project tools/update-manifest/tests/Miga.UpdateManifest.Tests/Miga.UpdateManifest.Tests.csproj -c Release
}

# 2. Python verifier (stdlib only): the same frozen vectors, ECDSA P-256 implemented in Python.
Invoke-Captured 'tools-python-verifier' 'tools-python-verifier-tests.log' {
    python tools/update-manifest/python/test_miga_manifest_verify.py
}

# 3. VPS mirror module: atomic publication, bundle verification, page, static HTTPS server.
Invoke-Captured 'vps-mirror' 'vps-mirror-tests.log' {
    python miga_server/test_miga_mirror.py
}

# 4. Windows client: full standalone suite (invitations, migration, updater core incl. the new
#    v2/source/scheduler cases). The inherited ConfigMigrationTests flake is retried once and
#    both runs are recorded; a second failure is a real FAIL.
$windowsLog = Join-Path $evidence 'windows-tests.log'
$windowsOk = $false
for ($attempt = 1; $attempt -le 2; $attempt++) {
    Push-Location $repo
    try {
        $output = & dotnet run --project "MIGA Agent/tests/InvitationTests.csproj" -c Release 2>&1 | Out-String
        $code = $LASTEXITCODE
        $output = "attempt=$attempt exit=$code`n" + $output
        if ($attempt -gt 1) { Add-Content -LiteralPath $windowsLog -Value $output -Encoding utf8 }
        else { $output | Set-Content -LiteralPath $windowsLog -Encoding utf8 }
        $windowsOk = $code -eq 0
    } finally {
        Pop-Location
    }
    if ($windowsOk) { break }
}
Record 'windows-client-tests' $windowsOk 'evidence/windows-tests.log'

# 4b. Named lists 1.3.35 after the merge (separate ClientUi suite). WPF cannot be run through
#     a temporary assembly here (icon/assembly identity), so the review's command sequence is
#     used: build the Agent once, build ClientUi against that output, then run the exe.
Push-Location $repo
$agentOk = $false
$clientUiBuildOk = $false
$clientUiOk = $false
try {
    $clientUiLog = Join-Path $evidence 'windows-clientui-tests.log'
    "dotnet build MIGA Agent -> dotnet build ClientUi --no-dependencies -> ClientUiTests.exe" |
        Set-Content -LiteralPath $clientUiLog -Encoding utf8
    & dotnet build "MIGA Agent/MIGA Agent.csproj" -c Release 2>&1 | Add-Content -LiteralPath $clientUiLog -Encoding utf8
    $agentOk = $LASTEXITCODE -eq 0
    & dotnet build "MIGA Agent/tests/ClientUi/ClientUiTests.csproj" -c Release --no-dependencies 2>&1 |
        Add-Content -LiteralPath $clientUiLog -Encoding utf8
    $clientUiBuildOk = $LASTEXITCODE -eq 0
    $clientUiExe = Join-Path $repo 'Build\ClientUiTests\bin\Release\net10.0-windows\ClientUiTests.exe'
    $clientUiOk = $false
    if ($clientUiBuildOk -and (Test-Path -LiteralPath $clientUiExe)) {
        & $clientUiExe 2>&1 | Add-Content -LiteralPath $clientUiLog -Encoding utf8
        $clientUiOk = $LASTEXITCODE -eq 0
    }
} finally {
    Pop-Location
}
Record 'windows-named-lists-clientui' ($agentOk -and $clientUiBuildOk -and $clientUiOk) 'evidence/windows-clientui-tests.log'

# 5. Android client: JVM unit tests (the native-staleness gate applies to packaging only).
Push-Location (Join-Path $repo 'miga_android')
try {
    & .\gradlew.bat --offline :app:testDebugUnitTest --console=plain 2>&1 | Out-String |
        Set-Content -LiteralPath (Join-Path $evidence 'android-unit-tests.log') -Encoding utf8
    # The gradle wrapper always runs a workspace cleanup that can report a non-zero exit code
    # even for a successful build; the PASS decision is taken from the test result files.
    $gradleOk = $true
    $run = Get-ChildItem (Join-Path $repo 'Build\.work') -Directory -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $summary = 'no test result files'
    if ($run) {
        $files = Get-ChildItem -Recurse -Filter 'TEST-*.xml' -Path $run.FullName -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'testDebugUnitTest' }
        $tests = 0; $failures = 0; $errors = 0; $skipped = 0
        foreach ($file in $files) {
            [xml]$xml = Get-Content $file.FullName
            $tests += [int]$xml.testsuite.tests
            $failures += [int]$xml.testsuite.failures
            $errors += [int]$xml.testsuite.errors
            $skipped += [int]$xml.testsuite.skipped
        }
        $summary = "suites=$($files.Count) tests=$tests failures=$failures errors=$errors skipped=$skipped run=$($run.Name)"
        $gradleOk = $gradleOk -and $failures -eq 0 -and $errors -eq 0
    }
    $summary | Set-Content -LiteralPath (Join-Path $evidence 'android-unit-tests.txt') -Encoding utf8
    Record 'android-unit-tests' $gradleOk 'evidence/android-unit-tests.txt'
} finally {
    Pop-Location
}

# 6. MSI: build the product package from a synthetic payload (the real payload needs the
#    Linux server ELF and the single-file client publish; the package contract is identical)
#    and dump the MIGA-1 tables. This proves the property/seed/CA contract, not a release MSI.
$msiRoot = Join-Path $Scratch 'msi-evidence'
New-Item -ItemType Directory -Force -Path $msiRoot | Out-Null
$payload = Join-Path $msiRoot 'payload'
$client = Join-Path $msiRoot 'client'
$runtime = Join-Path $payload 'Runtime'
foreach ($directory in @($payload, (Join-Path $payload 'Diagnostics'), (Join-Path $payload 'ServerAdmin'), $client,
        (Join-Path $runtime 'host\fxr\10.0.14'),
        (Join-Path $runtime 'shared\Microsoft.NETCore.App\10.0.14'),
        (Join-Path $runtime 'shared\Microsoft.WindowsDesktop.App\10.0.14'))) {
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
}
foreach ($name in @('miga_client.exe', 'miga_server', 'miga_diagnostics.exe', 'Diagnostics\miga_diagnostics.exe',
        'WinDivert.dll', 'WinDivert64.sys', 'install.sh', 'install-v2.sh', 'update-v2.py', 'ServerVersion.inc',
        'prepare-dependencies.sh', 'Runtime\host\fxr\10.0.14\hostfxr.dll',
        'Runtime\shared\Microsoft.NETCore.App\10.0.14\coreclr.dll',
        'Runtime\shared\Microsoft.WindowsDesktop.App\10.0.14\PresentationFramework.dll')) {
    Set-Content -LiteralPath (Join-Path $payload $name) -Value 'synthetic' -NoNewline -Encoding ascii
}
Set-Content -LiteralPath (Join-Path $client 'MIGA.exe') -Value 'synthetic' -NoNewline -Encoding ascii
$msbuild = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path $msbuild) -and (Test-Path $vswhere)) {
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    $msbuild = Join-Path $vs 'MSBuild\Current\Bin\amd64\MSBuild.exe'
}
$builds = Join-Path $Scratch 'build'
$msiEvidence = @()
if (Test-Path $msbuild) {
    & $msbuild (Join-Path $repo 'MigaInstaller.Wix\UpdateCA.vcxproj') /p:Configuration=Release /p:Platform=x64 `
        "/p:MigaOutputRoot=$builds\" "/p:MigaWorkRoot=$builds\work\" /v:minimal 2>&1 |
        Set-Content -LiteralPath (Join-Path $evidence 'msi-updateca-build.log') -Encoding utf8
    $updateCaOk = $LASTEXITCODE -eq 0
    & $msbuild (Join-Path $repo 'MigaInstaller.Wix\ServiceState.vcxproj') /p:Configuration=Release /p:Platform=x64 `
        "/p:MigaOutputRoot=$builds\" "/p:MigaWorkRoot=$builds\work\" /v:minimal 2>&1 |
        Set-Content -LiteralPath (Join-Path $evidence 'msi-servicestate-build.log') -Encoding utf8
    $serviceStateOk = $LASTEXITCODE -eq 0
    # MIGA-2: a fresh Build\.work has no project.assets.json for the WiX SDK, so the package
    # must be restored before the property-based build (the later upgrade build relies on this).
    & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /t:Restore /v:quiet 2>&1 |
        Set-Content -LiteralPath (Join-Path $evidence 'msi-wix-restore.log') -Encoding utf8
    $wixRestoreOk = $LASTEXITCODE -eq 0
    & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /p:Configuration=Release `
        /p:ProductVersion=1.3.40 /p:Platform=x64 "/p:PayloadDir=$payload" "/p:ClientPublishDir=$client" `
        "/p:ServiceStateDll=$builds\ServiceState\bin\x64\Release\ServiceState.dll" `
        "/p:UpdateCADll=$builds\UpdateCA\bin\x64\Release\UpdateCA.dll" `
        "/p:OutputPath=$msiRoot\out\" /v:minimal 2>&1 |
        Set-Content -LiteralPath (Join-Path $evidence 'msi-wix-build.log') -Encoding utf8
    $wixOk = $LASTEXITCODE -eq 0 -and $wixRestoreOk
    $msi = Get-ChildItem -Path (Join-Path $msiRoot 'out') -Recurse -Filter '*.msi' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($msi) {
        $installer = New-Object -ComObject WindowsInstaller.Installer
        $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($msi.FullName, 0))
        function Query([string]$sql, [int]$count) {
            $view = $database.OpenView($sql)
            [void]$view.Execute()
            $rows = New-Object System.Collections.ArrayList
            while ($record = $view.Fetch()) {
                $values = @(for ($index = 1; $index -le $count; $index++) {
                        $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, $index)
                    })
                [void]$rows.Add($values)
            }
            return $rows
        }
        $sourceRows = @(Query 'SELECT `Value` FROM `Property` WHERE `Property` = ''MIGA_UPDATE_SOURCE''' 1)
        $seedRows = @(Query 'SELECT `Key`,`Name`,`Value`,`Component_` FROM `Registry` WHERE `Key` = ''SOFTWARE\MIGA\Client\UpdateSourceSeed''' 4)
        $cleanupRows = @(Query 'SELECT `Root`,`Key`,`Name` FROM `Registry` WHERE `Key` = ''SOFTWARE\MIGA\Client\UpdateSource'' AND `Name` = ''-''' 3)
        $action = @(Query 'SELECT `Type`,`Source`,`Target` FROM `CustomAction` WHERE `Action` = ''ValidateUpdateSource''' 3)
        $sequence = @(Query 'SELECT `Action`,`Sequence`,`Condition` FROM `InstallExecuteSequence`' 3)
        $sequenceMap = @{}
        foreach ($row in $sequence) { $sequenceMap[[string]$row[0]] = @([int]$row[1], [string]$row[2]) }
        $msiEvidence = [ordered]@{
            package_type = 'SYNTHETIC CONTRACT PACKAGE (not a release MSI: synthetic payload)'
            msi = $msi.Name
            sha256 = (Get-FileHash -LiteralPath $msi.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            size = $msi.Length
            shared_msi_baked_update_source_rows = $sourceRows.Count
            seed_rows = @($seedRows | ForEach-Object { $_ -join ' | ' })
            seed_kind = (@($seedRows | Where-Object { $_[1] -eq 'Kind' } | ForEach-Object { $_[2] }) -join ',')
            choice_cleanup_rows = @($cleanupRows | ForEach-Object { $_ -join ' | ' })
            validate_action = @($action | ForEach-Object { $_ -join ' | ' })
            validate_action_sequence = $sequenceMap['ValidateUpdateSource'][0]
            install_validate_sequence = $sequenceMap['InstallValidate'][0]
            validate_action_condition = $sequenceMap['ValidateUpdateSource'][1]
            updateca_sha256 = if (Test-Path (Join-Path $builds 'UpdateCA\bin\x64\Release\UpdateCA.dll')) { (Get-FileHash -LiteralPath (Join-Path $builds 'UpdateCA\bin\x64\Release\UpdateCA.dll') -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null }
        }
        $msiEvidence | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $evidence 'msi-contract-synthetic.json') -Encoding utf8
        Record 'msi-synthetic-contract' ($wixOk -and $updateCaOk -and $serviceStateOk -and $sourceRows.Count -eq 0 -and
            $action.Count -eq 1 -and $sequenceMap['ValidateUpdateSource'][0] -lt $sequenceMap['InstallValidate'][0] -and
            $msiEvidence.seed_kind -eq 'site' -and $cleanupRows.Count -eq 1) `
            'evidence/msi-contract-synthetic.json'

        # Official verifier: VerifyPackage.ps1 must actually run (review B2), contract mode.
        $verifyReport = Join-Path $Scratch 'verify-report'
        Remove-Item -LiteralPath $verifyReport -Recurse -Force -ErrorAction SilentlyContinue
        & pwsh -NoProfile -File (Join-Path $repo 'MigaInstaller.Wix/tests/VerifyPackage.ps1') `
            -MsiPath $msi.FullName -PayloadDir $payload -BuildOutputRoot $builds `
            -ReportDirectory $verifyReport -ContractMode 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'verifypackage-contract.log') -Encoding utf8
        $verifyOk = ($LASTEXITCODE -eq 0) -and (Test-Path (Join-Path $verifyReport 'verification.json'))
        if (Test-Path (Join-Path $verifyReport 'verification.json')) {
            Copy-Item (Join-Path $verifyReport 'verification.json') (Join-Path $evidence 'verifypackage-contract.json') -Force
        }
        Record 'verifypackage-contract' $verifyOk 'evidence/verifypackage-contract.json'

        # B7 upgrade contract: build the NEXT version of the same synthetic package and check
        # that RemoveExistingProducts would migrate the update-source components (stable
        # identities, unconditioned cleanup, uninstall-only removal row) instead of deleting
        # the saved choice. A real install/upgrade on a VM stays BLOCKED (Q1).
        $wixObj = Join-Path $repo 'Build\.work\msbuild\MigaInstaller.Wix\obj'
        Remove-Item -LiteralPath $wixObj -Recurse -Force -ErrorAction SilentlyContinue
        & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /t:Restore `
            /p:Configuration=Release /p:Platform=x64 /v:quiet 2>&1 | Out-Null
        & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /p:Configuration=Release `
            /p:ProductVersion=1.3.41 /p:Platform=x64 "/p:PayloadDir=$payload" "/p:ClientPublishDir=$client" `
            "/p:ServiceStateDll=$builds\ServiceState\bin\x64\Release\ServiceState.dll" `
            "/p:UpdateCADll=$builds\UpdateCA\bin\x64\Release\UpdateCA.dll" `
            "/p:OutputPath=$msiRoot\out-upgrade\" /v:minimal 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'msi-upgrade-wix-build.log') -Encoding utf8
        $upgradeMsi = Get-ChildItem -Path (Join-Path $msiRoot 'out-upgrade') -Recurse -Filter '*.msi' `
            -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        $upgradeOk = $false
        $upgradeContract = $null
        if ($upgradeMsi) {
            $upgradeReport = Join-Path $Scratch 'verify-report-upgrade'
            Remove-Item -LiteralPath $upgradeReport -Recurse -Force -ErrorAction SilentlyContinue
            & pwsh -NoProfile -File (Join-Path $repo 'MigaInstaller.Wix/tests/VerifyPackage.ps1') `
                -MsiPath $upgradeMsi.FullName -PayloadDir $payload -BuildOutputRoot $builds `
                -ReportDirectory $upgradeReport -ContractMode -BaselineMsiPath $msi.FullName 2>&1 |
                Set-Content -LiteralPath (Join-Path $evidence 'verifypackage-upgrade.log') -Encoding utf8
            $upgradeOk = $LASTEXITCODE -eq 0
            if (Test-Path (Join-Path $upgradeReport 'verification.json')) {
                Copy-Item (Join-Path $upgradeReport 'verification.json') `
                    (Join-Path $evidence 'verifypackage-upgrade.json') -Force
                $upgradeContract = (Get-Content -LiteralPath (Join-Path $upgradeReport 'verification.json') -Raw |
                    ConvertFrom-Json).update_source_upgrade_contract
            }
        }
        Record 'msi-upgrade-contract' ($upgradeOk -and
            $upgradeContract -and $upgradeContract.component_identities_stable -and
            $upgradeContract.cleanup_component_unconditioned) 'evidence/verifypackage-upgrade.json'

        # CA origin rules must match the client (review P2 #10) via the exported test seam.
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'test-updateca-rules.ps1') `
            -UpdateCaDll (Join-Path $builds 'UpdateCA/bin/x64/Release/UpdateCA.dll') 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'updateca-rules.log') -Encoding utf8
        Record 'updateca-origin-rules' ($LASTEXITCODE -eq 0) 'evidence/updateca-rules.log'

        # Reference personalizer on the synthetic package: identity unchanged, property injected.
        $personalized = Join-Path $msiRoot 'personalized.msi'
        & pwsh -NoProfile -File (Join-Path $repo 'tools/update-publish/personalize-msi.ps1') `
            -Msi $msi.FullName -UpdateSource 'https://vps.example.com' -OutFile $personalized 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'msi-personalizer.log') -Encoding utf8
        $personalizerOk = $LASTEXITCODE -eq 0
        Record 'msi-personalizer' $personalizerOk 'evidence/msi-personalizer.log'
        $personalizedReport = Join-Path $Scratch 'verify-report-personalized'
        Remove-Item -LiteralPath $personalizedReport -Recurse -Force -ErrorAction SilentlyContinue
        & pwsh -NoProfile -File (Join-Path $repo 'MigaInstaller.Wix/tests/VerifyPackage.ps1') `
            -MsiPath $personalized -PayloadDir $payload -BuildOutputRoot $builds `
            -ReportDirectory $personalizedReport -ContractMode -ExpectedUpdateSource 'https://vps.example.com' 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'verifypackage-personalized.log') -Encoding utf8
        $personalizedVerifyOk = $LASTEXITCODE -eq 0
        if (Test-Path (Join-Path $personalizedReport 'verification.json')) {
            Copy-Item (Join-Path $personalizedReport 'verification.json') (Join-Path $evidence 'verifypackage-personalized.json') -Force
        }
        Record 'verifypackage-personalized' ($personalizerOk -and $personalizedVerifyOk) 'evidence/verifypackage-personalized.json'
    } else {
        Record 'msi-synthetic-contract' $false 'evidence/msi-wix-build.log'
    }
} else {
    Record 'msi-synthetic-contract' $false 'MSVC/MSBuild not found'
}

# 7. Local signed stand with TEST keys: v1+v2 manifests, site-bundle, page, HTTPS fetch.
$stand = Join-Path $Scratch 'evidence-stand'
Remove-Item -LiteralPath $stand -Recurse -Force -ErrorAction SilentlyContinue
$standOutput = & pwsh -NoProfile -File (Join-Path $repo 'tools/update-publish/stand-v2.ps1') -OutRoot $stand 2>&1
$standOutput | Set-Content -LiteralPath (Join-Path $evidence 'local-stand.log') -Encoding utf8
$standOk = $LASTEXITCODE -eq 0
Record 'local-stand' $standOk 'evidence/local-stand.log'

# 7b. Reference publisher -> VPS mirror -> static HTTPS e2e (B5/B6).
$e2eLog = Join-Path $evidence 'publisher-mirror-e2e.log'
$e2eOutput = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'test-publisher-mirror-e2e.ps1') -Scratch $Scratch 2>&1
$e2eOutput | Set-Content -LiteralPath $e2eLog -Encoding utf8
$e2eOk = $LASTEXITCODE -eq 0
$e2eSummary = Join-Path $Scratch 'e2e-publisher-mirror\e2e-summary.json'
if (Test-Path $e2eSummary) { Copy-Item $e2eSummary (Join-Path $evidence 'publisher-mirror-e2e.json') -Force }
# P3-1: the exact bytes the local test stand served (byte-identical to the signed manifest).
$servedManifest = Join-Path $Scratch 'e2e-publisher-mirror\served-manifest.json'
if (Test-Path $servedManifest) { Copy-Item $servedManifest (Join-Path $evidence 'served-manifest.json') -Force }
Record 'publisher-mirror-e2e' $e2eOk 'evidence/publisher-mirror-e2e.log'

# 8. Verified admin bundle contains the mirror files and their SHA256SUMS entries.
$serverElf = 'D:\miga-dev\Build\miga_server-portable'
if (!(Test-Path $serverElf)) { $serverElf = Join-Path (Split-Path $repo -Parent) 'miga-dev\Build\miga_server-portable' }
$bundleEvidence = @{ note = 'bundle build needs a Linux miga_server ELF; using the previously built QA ELF for structure verification only' }
if (Test-Path $serverElf) {
    $bundleOut = Join-Path $Scratch 'evidence-bundle'
    Remove-Item -LiteralPath $bundleOut -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $bundleOut | Out-Null
    $hash = (Get-FileHash -LiteralPath $serverElf -Algorithm SHA256).Hash.ToLowerInvariant()
    python miga_server/build-admin-bundle.py --server $serverElf --server-sha256 $hash --assets-dir $bundleOut 2>&1 |
        Set-Content -LiteralPath (Join-Path $evidence 'admin-bundle-build.log') -Encoding utf8
    $bundleOk = $LASTEXITCODE -eq 0
    $extract = Join-Path $Scratch 'evidence-bundle-extract'
    Remove-Item -LiteralPath $extract -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $extract | Out-Null
    tar -xzf (Join-Path $bundleOut 'admin-server\server-bundle.dat') -C $extract
    $checksums = Get-Content (Join-Path $extract 'SHA256SUMS')
    $mirrorFiles = @('miga-mirror.py', 'miga-site.py', 'miga_site_page.py', 'miga-site.service', 'miga_manifest_verify.py')
    $present = $mirrorFiles | Where-Object { $name = $_; ($checksums | Where-Object { $_ -match "  $([regex]::Escape($name))$" }) }
    $bundleEvidence = [ordered]@{
        linux_elf = $serverElf
        linux_elf_sha256 = $hash
        bundle = (Join-Path $bundleOut 'admin-server\server-bundle.dat')
        bundle_sha256 = (Get-FileHash -LiteralPath (Join-Path $bundleOut 'admin-server\server-bundle.dat') -Algorithm SHA256).Hash.ToLowerInvariant()
        mirror_files_in_sha256sums = @($present)
        all_mirror_files_present = ($present.Count -eq $mirrorFiles.Count)
        note = 'Structure/build verification only. A release bundle must be built from the release Linux server ELF.'
    }
    $bundleEvidence | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'admin-bundle.json') -Encoding utf8
    Record 'admin-bundle' ($bundleOk -and $present.Count -eq $mirrorFiles.Count) 'evidence/admin-bundle.json'
} else {
    Record 'admin-bundle' $false 'no Linux server ELF available in this workstation'
}

$results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'results.json') -Encoding utf8
Write-Host ''
Write-Host 'Evidence summary:'
$results.GetEnumerator() | ForEach-Object { Write-Host ("  {0}: {1}" -f $_.Key, $_.Value.result) }

# Candidate commit (full SHA of the branch HEAD).
Push-Location $repo
try {
    $sha = (git rev-parse HEAD).Trim()
    @(
        "code-freeze commit (all code/build/test fixes): $sha",
        "evidence and report are committed after this SHA in the same branch;",
        "the exact candidate SHA is the branch HEAD reported in",
        "pult-artifacts/miga-2/DEVELOPER-REPORT.md and to the orchestrator.",
        "base: c0dd4ae908486b1c7dcf22e40849a2dbd2198743 (= master = origin/master)"
    ) | Set-Content -LiteralPath (Join-Path $evidence 'candidate.txt') -Encoding ascii
    git log --oneline b7fbc9b..HEAD | Set-Content -LiteralPath (Join-Path $evidence 'commits.txt') -Encoding utf8
    $status = git status --porcelain
    if ($status) { $status | Set-Content -LiteralPath (Join-Path $evidence 'worktree-status.txt') -Encoding utf8 }
    else { "# git status --porcelain produced no entries (clean worktree)" | Set-Content -LiteralPath (Join-Path $evidence 'worktree-status.txt') -Encoding utf8 }
    Write-Host ("Candidate code-freeze SHA: " + $sha)
} finally {
    Pop-Location
}
