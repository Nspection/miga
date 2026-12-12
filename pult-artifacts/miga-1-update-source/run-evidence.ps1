#Requires -Version 7.2
# MIGA-1 evidence collector (developer stage).
#
# Output is local. Review logs for QA access details before publishing any evidence.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Base,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [string]$ServerElf,
    [ValidatePattern('^[a-fA-F0-9]{64}$')] [string]$ServerElfSha256,
    [string]$ServerBuildEnvironment
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).ProviderPath
$sha = (& git -C $repo rev-parse HEAD)
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the candidate commit.' }
$tree = (& git -C $repo rev-parse 'HEAD^{tree}')
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the candidate tree.' }
$baseSha = (& git -C $repo rev-parse --verify --end-of-options "$Base^{commit}")
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the base commit.' }
& git -C $repo merge-base --is-ancestor $baseSha $sha
if ($LASTEXITCODE -ne 0) { throw 'The base commit must be an ancestor of HEAD.' }
$status = & git -C $repo status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $status) { throw 'Start evidence collection from a clean checkout.' }

$bundleInputs = @($ServerElf, $ServerElfSha256, $ServerBuildEnvironment) | Where-Object { $_ }
if (@($bundleInputs).Count -notin 0,3) {
    throw 'Supply ServerElf, the independently recorded ServerElfSha256, and ServerBuildEnvironment together.'
}
if ($ServerElf) { $ServerElf = (Resolve-Path -LiteralPath $ServerElf).ProviderPath }
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $outputPath) -or
    $outputPath.StartsWith("$repo$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory must be a new path outside the checkout.'
}
$evidence = Join-Path $outputPath 'evidence'
$Scratch = Join-Path $outputPath 'scratch'
New-Item -ItemType Directory -Path $outputPath -ErrorAction Stop | Out-Null
New-Item -ItemType Directory -Path $evidence, $Scratch | Out-Null
$started = [DateTime]::UtcNow.ToString('o')
@("commit=$sha", "tree=$tree", "base=$baseSha", "started_utc=$started") |
    Set-Content -LiteralPath (Join-Path $evidence 'candidate.txt') -Encoding utf8
& git -C $repo log --reverse '--format=%H %s' "$baseSha..$sha" |
    Set-Content -LiteralPath (Join-Path $evidence 'commits.txt') -Encoding utf8
if ($LASTEXITCODE -ne 0) { throw 'Cannot record the candidate history.' }
@(
    "utc=$started"
    "powershell=$($PSVersionTable.PSVersion)"
    "os=$([Environment]::OSVersion.VersionString)"
    "dotnet=$(& dotnet --version)"
    "python=$(& python --version)"
    "java=$((& java -version 2>&1 | ForEach-Object { $_.ToString() }) -join ' ')"
) | Set-Content -LiteralPath (Join-Path $evidence 'tools.txt') -Encoding utf8
$results = [ordered]@{}
function Record([string]$name, [bool]$ok, [string]$log, [string]$status) {
    if (!$status) { $status = if ($ok) { 'PASS' } else { 'FAIL' } }
    $results[$name] = [ordered]@{ result = $status; log = $log }
    Write-Host "[$status] $name -> $log"
}
function Invoke-Captured([string]$name, [string]$file, [string]$displayCommand, [scriptblock]$command,
    [string]$directory = $repo) {
    $log = Join-Path $evidence $file
    $startTime = [DateTime]::UtcNow.ToString('o')
    Push-Location $directory
    try {
        $output = & $command 2>&1 | Out-String
        $code = $LASTEXITCODE
        $counts = Select-String -InputObject $output -Pattern '(?m)^[ \t]*(?:(?<warnings>\d+)[ \t]+Warning\(s\)|Предупреждений:[ \t]*(?<warnings>\d+))[ \t]*\r?\n[ \t]*(?:(?<errors>\d+)[ \t]+Error\(s\)|Ошибок:[ \t]*(?<errors>\d+))[ \t]*\r?$'
        @(
            "command=$displayCommand"
            "path=$directory"
            "commit=$sha"
            "tree=$tree"
            "started_utc=$startTime"
            if ($counts) {
                "warnings=$($counts.Matches[0].Groups["warnings"].Value) errors=$($counts.Matches[0].Groups["errors"].Value)"
            } elseif ($name -like 'windows-*-build') {
                'warnings=unavailable errors=unavailable'
            }
            $output.TrimEnd()
            "exit $code"
        ) | Set-Content -LiteralPath $log -Encoding utf8
        Record $name ($code -eq 0) ("evidence/" + $file)
    } finally {
        Pop-Location
    }
}

# 1. Shared manifest library (.NET): schema 1 + schema 2, 82 cases, reproducible from a
#    clean checkout because testdata/packages is materialized deterministically.
Invoke-Captured 'tools-dotnet' 'tools-dotnet-tests.log' `
    'dotnet run --project tools/update-manifest/tests/Miga.UpdateManifest.Tests/Miga.UpdateManifest.Tests.csproj -c Release' {
    dotnet run --project tools/update-manifest/tests/Miga.UpdateManifest.Tests/Miga.UpdateManifest.Tests.csproj -c Release
}

# 2. Python verifier (stdlib only): the same frozen vectors, ECDSA P-256 implemented in Python.
Invoke-Captured 'tools-python-verifier' 'tools-python-verifier-tests.log' `
    'python tools/update-manifest/python/test_miga_manifest_verify.py' {
    python tools/update-manifest/python/test_miga_manifest_verify.py
}

# 3. VPS mirror module: atomic publication, bundle verification, page, static HTTPS server.
Invoke-Captured 'vps-mirror' 'vps-mirror-tests.log' `
    'python miga_server/test_miga_mirror.py' {
    python miga_server/test_miga_mirror.py
}

# Explicit builds keep the build reports independently attributable to this checkout.
Invoke-Captured 'windows-agent-build' 'windows-agent-build.log' `
    'dotnet build "MIGA Agent/MIGA Agent.csproj" -c Release' {
        dotnet build "MIGA Agent/MIGA Agent.csproj" -c Release
    }
Invoke-Captured 'windows-admin-build' 'windows-admin-build.log' `
    'dotnet build "MIGA Admin/MIGA Admin.csproj" -c Release' {
        dotnet build "MIGA Admin/MIGA Admin.csproj" -c Release
    }
Invoke-Captured 'windows-tests-build' 'windows-tests-build.log' `
    'dotnet build "MIGA Agent/tests/InvitationTests.csproj" -c Release' {
        dotnet build "MIGA Agent/tests/InvitationTests.csproj" -c Release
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
Invoke-Captured 'android-unit-tests' 'android-unit-tests.log' `
    '.\\gradlew.bat --offline :app:testDebugUnitTest --console=plain' {
        .\\gradlew.bat --offline :app:testDebugUnitTest --console=plain
    } (Join-Path $repo 'miga_android')

# 6. MSI: build the product package from a synthetic payload (the real payload needs the
#    Linux server ELF and the single-file client publish; the package contract is identical)
#    and dump the MIGA-1 tables. This proves the property/seed/CA contract, not a release MSI.
$msiRoot = Join-Path $Scratch 'msi-evidence'
New-Item -ItemType Directory -Force -Path $msiRoot | Out-Null
$payload = Join-Path $msiRoot 'payload'
$client = Join-Path $msiRoot 'client'
$runtime = Join-Path $payload 'Runtime'
foreach ($directory in @($payload, (Join-Path $payload 'Diagnostics'), (Join-Path $payload 'ServerAdmin'), $client,
        (Join-Path $runtime 'host\fxr\10.0.16'),
        (Join-Path $runtime 'shared\Microsoft.NETCore.App\10.0.16'),
        (Join-Path $runtime 'shared\Microsoft.WindowsDesktop.App\10.0.16'))) {
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
}
foreach ($name in @('miga_client.exe', 'miga_server', 'miga_diagnostics.exe', 'Diagnostics\miga_diagnostics.exe',
        'WinDivert.dll', 'WinDivert64.sys', 'install.sh', 'install-v2.sh', 'update-v2.py', 'ServerVersion.inc',
        'prepare-dependencies.sh', 'Runtime\host\fxr\10.0.16\hostfxr.dll',
        'Runtime\shared\Microsoft.NETCore.App\10.0.16\coreclr.dll',
        'Runtime\shared\Microsoft.WindowsDesktop.App\10.0.16\PresentationFramework.dll')) {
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
    # Isolate incremental WiX state for each product version and each evidence run.
    $wixWorkRoot = Join-Path $builds 'wix-base'
    & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /t:Restore /v:quiet `
        /p:Configuration=Release /p:Platform=x64 "/p:MigaWorkRoot=$wixWorkRoot\" 2>&1 |
        Set-Content -LiteralPath (Join-Path $evidence 'msi-wix-restore.log') -Encoding utf8
    $wixRestoreOk = $LASTEXITCODE -eq 0
    & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /p:Configuration=Release `
        /p:ProductVersion=1.3.40 /p:Platform=x64 "/p:PayloadDir=$payload" "/p:ClientPublishDir=$client" "/p:MigaWorkRoot=$wixWorkRoot\" `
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
        $wixWorkRoot = Join-Path $builds 'wix-upgrade'
        & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /t:Restore `
            /p:Configuration=Release /p:Platform=x64 "/p:MigaWorkRoot=$wixWorkRoot\" /v:quiet 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'msi-upgrade-wix-restore.log') -Encoding utf8
        $upgradeRestoreOk = $LASTEXITCODE -eq 0
        & $msbuild (Join-Path $repo 'MigaInstaller.Wix\MigaInstaller.Wix.wixproj') /p:Configuration=Release `
            /p:ProductVersion=1.3.41 /p:Platform=x64 "/p:PayloadDir=$payload" "/p:ClientPublishDir=$client" "/p:MigaWorkRoot=$wixWorkRoot\" `
            "/p:ServiceStateDll=$builds\ServiceState\bin\x64\Release\ServiceState.dll" `
            "/p:UpdateCADll=$builds\UpdateCA\bin\x64\Release\UpdateCA.dll" `
            "/p:OutputPath=$msiRoot\out-upgrade\" /v:minimal 2>&1 |
            Set-Content -LiteralPath (Join-Path $evidence 'msi-upgrade-wix-build.log') -Encoding utf8
        $upgradeBuildOk = $LASTEXITCODE -eq 0
        $upgradeMsi = Get-ChildItem -Path (Join-Path $msiRoot 'out-upgrade') -Recurse -Filter '*.msi' `
            -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        $upgradeOk = $false
        $upgradeContract = $null
        if ($upgradeMsi) {
            $upgradeReport = Join-Path $Scratch 'verify-report-upgrade'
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
        Record 'msi-upgrade-contract' ($upgradeRestoreOk -and $upgradeBuildOk -and $upgradeOk -and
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

Invoke-Captured 'tools-manifest-cli-build' 'tools-manifest-cli-build.log' `
    'dotnet build tools/update-manifest/src/Miga.UpdateManifest.Cli -c Release' {
        dotnet build tools/update-manifest/src/Miga.UpdateManifest.Cli -c Release
    }

# 7. Local signed stand with TEST keys: v1+v2 manifests, site-bundle, page, HTTPS fetch.
$stand = Join-Path $Scratch 'evidence-stand'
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

# 8. Build only with the approved ELF and digest recorded by the release build.
if ($ServerElf) {
    $bundleOut = Join-Path $Scratch 'evidence-bundle'
    $bundle = Join-Path $bundleOut 'admin-server/server-bundle.dat'
    $resultJson = Join-Path $evidence 'admin-bundle.json'
    $bundleLog = Join-Path $evidence 'admin-bundle-build.log'
    & python (Join-Path $repo 'miga_server/build-admin-bundle.py') --server $ServerElf `
        --server-sha256 $ServerElfSha256 --assets-dir $bundleOut 2>&1 |
        Set-Content -LiteralPath $bundleLog -Encoding utf8
    $bundleCode = $LASTEXITCODE
    if ($bundleCode -eq 0) {
        & python (Join-Path $PSScriptRoot 'verify-admin-bundle.py') $bundle $ServerElfSha256 `
            $ServerBuildEnvironment $resultJson 2>&1 | Add-Content -LiteralPath $bundleLog -Encoding utf8
        $bundleCode = $LASTEXITCODE
    }
    Add-Content -LiteralPath $bundleLog -Value "exit $bundleCode"
    Record 'admin-bundle' ($bundleCode -eq 0) $(if ($bundleCode -eq 0) {
        'evidence/admin-bundle.json'
    } else {
        'evidence/admin-bundle-build.log'
    })
} else {
    Record 'admin-bundle' $false 'Approved Linux ELF, independently recorded SHA-256, and build environment are required.' 'BLOCKED'
}

$finalStatus = & git -C $repo status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $finalStatus -or (& git -C $repo rev-parse HEAD) -ne $sha) {
    throw 'The checkout changed during verification. Do not use this run as evidence.'
}
'clean before and after the run' | Set-Content -LiteralPath (Join-Path $evidence 'worktree-status.txt') -Encoding utf8
$results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $evidence 'results.json') -Encoding utf8
Get-ChildItem -LiteralPath $evidence -File | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
} | Set-Content -LiteralPath (Join-Path $evidence 'SHA256SUMS') -Encoding ascii
if (@($results.Values | Where-Object result -eq 'FAIL').Count) { exit 1 }
if (@($results.Values | Where-Object result -eq 'BLOCKED').Count) { exit 2 }
exit 0
