param(
    [Parameter(Mandatory)][string]$RunId,
    [string]$Scenario = 'control'
)

$ErrorActionPreference = 'Stop'
$share = '\\VBOXSVR\MigaQAOut'
$base = "C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId"
$work = Join-Path $base 'app'
$log = Join-Path $base 'control.log'
New-Item -ItemType Directory -Force -Path $base, $work | Out-Null
$resultPath = Join-Path $base 'result.json'
$result = [ordered]@{
    schema = 1
    run_id = $RunId
    scenario = $Scenario
    status = 'RUNNING'
    started = (Get-Date).ToString('o')
    finished = $null
    user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    session = (Get-Process -Id $PID).SessionId
    admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    share = $share
    steps = @()
    error = $null
    app = $null
    state = $null
    files = @()
}
function Save-Result {
    $result.finished = (Get-Date).ToString('o')
    $json = $result | ConvertTo-Json -Depth 14
    [IO.File]::WriteAllText($resultPath, $json, [Text.UTF8Encoding]::new($false))
}
function Step([string]$Text) {
    $line = (Get-Date).ToString('o') + ' ' + $Text
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
    $result.steps += $line
    Save-Result
}
function CopyIfExists([string]$Source, [string]$Destination) {
    if (Test-Path -LiteralPath $Source -PathType Leaf) {
        Copy-Item -LiteralPath $Source -Destination $Destination -Force
        $result.files += $Destination
        return $true
    }
    return $false
}
function Get-State {
    $arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.' } |
        Select-Object DisplayName, DisplayVersion, PSChildName)
    $svc = Get-Service MigaClient -ErrorAction SilentlyContinue
    $files = @('MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json' | ForEach-Object {
        $path = Join-Path 'C:\Program Files\M.I.G.A' $_
        [ordered]@{
            name = $_
            exists = Test-Path -LiteralPath $path
            sha256 = if (Test-Path -LiteralPath $path) {
                (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            } else { $null }
        }
    })
    $miga = @(Get-Process MIGA -ErrorAction SilentlyContinue |
        Select-Object Id, SessionId, MainWindowTitle, StartTime)
    $markerPath = 'C:\ProgramData\MIGA\updates\state.json'
    $marker = if (Test-Path $markerPath) { [IO.File]::ReadAllText($markerPath) } else { $null }
    [ordered]@{
        at = (Get-Date).ToString('o')
        arp = $arp
        service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start_type = "$($svc.StartType)" } } else { $null }
        files = $files
        miga = $miga
        marker = $marker
    }
}

try {
    Step "control start scenario=$Scenario user=$($result.user) admin=$($result.admin) session=$($result.session)"
    if (-not $result.admin -or $result.session -eq 0) { throw 'elevated interactive session 1 is required' }
    if (-not (Test-Path -LiteralPath $share)) { throw "share is missing: $share" }
    $shareRun = Join-Path $share "runs\$RunId"
    New-Item -ItemType Directory -Force -Path $shareRun | Out-Null
    Step "share-ok $share -> $shareRun"

    $ca = Join-Path $share 'root-ca.der'
    if (Test-Path -LiteralPath $ca) {
        Import-Certificate -FilePath $ca -CertStoreLocation Cert:\LocalMachine\Root -ErrorAction Stop | Out-Null
        Step 'root-ca-imported'
    }
    & netsh.exe interface portproxy delete v4tov4 listenaddress=127.0.0.1 listenport=18443 2>$null | Out-Null
    & netsh.exe interface portproxy add v4tov4 listenaddress=127.0.0.1 listenport=18443 connectaddress=10.0.2.2 connectport=18443 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "portproxy add failed: $LASTEXITCODE" }
    Step 'portproxy=18443->10.0.2.2:18443'
    $env:MIGA_UPDATE_MANIFEST_URL = 'https://localhost:18443/update/manifest.json'
    $env:MIGA_UPDATE_ALLOWED_HOSTS = 'localhost'
    $env:MIGA_UPDATE_ALLOW_LOCAL = '1'
    [Environment]::SetEnvironmentVariable('MIGA_UPDATE_MANIFEST_URL', $env:MIGA_UPDATE_MANIFEST_URL, 'Machine')
    [Environment]::SetEnvironmentVariable('MIGA_UPDATE_ALLOWED_HOSTS', 'localhost', 'Machine')
    [Environment]::SetEnvironmentVariable('MIGA_UPDATE_ALLOW_LOCAL', '1', 'Machine')

    # Every scenario, including control, is executed by Guest-Scenario.ps1: it owns the
    # app-driven steps and the primary evidence for the matrix.
    if ($true) {
        $scenarioScript = Join-Path $base 'Guest-Scenario.ps1'
        $scenarioSource = Join-Path $share 'agent\Guest-Scenario.ps1'
        if (Test-Path -LiteralPath $scenarioSource) {
            Copy-Item -LiteralPath $scenarioSource -Destination $scenarioScript -Force
        }
        if (-not (Test-Path -LiteralPath $scenarioScript)) { throw "scenario script missing: $scenarioScript" }
        Step "dispatch-scenario $Scenario"
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $scenarioScript -RunId $RunId -Scenario $Scenario
        # The child owns result.json/result.done. Mark the dispatch so this wrapper's
        # finally does not overwrite the child result with its own RUNNING state.
        $script:childExit = $LASTEXITCODE
        $script:dispatched = $true
        exit $script:childExit
    }

    $harnessSource = Join-Path $share 'Guest-AppDriven.ps1'
    if (-not (Test-Path -LiteralPath $harnessSource)) { throw 'Guest-AppDriven.ps1 missing on share' }
    $harness = Join-Path $base 'Guest-AppDriven.ps1'
    Copy-Item -LiteralPath $harnessSource -Destination $harness -Force
    Step 'harness-copied'

    $result.state = Get-State
    Save-Result
    if ($Scenario -ne 'control') { throw "scenario not implemented by Guest-Control: $Scenario" }

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $harness -Mode install -WorkDir $work -ExpectedVersion '1.3.37'
    $appExit = $LASTEXITCODE
    Step "app-driven exit=$appExit"
    $appPath = Join-Path $work 'app-result.json'
    if (-not (Test-Path -LiteralPath $appPath)) { throw 'app-result.json missing' }
    $result.app = Get-Content -LiteralPath $appPath -Raw | ConvertFrom-Json
    $result.state = Get-State
    Save-Result

    foreach ($name in 'app-result.json', 'updater.log', 'ca.log') {
        $source = Join-Path $work $name
        if (Test-Path -LiteralPath $source) { CopyIfExists $source (Join-Path $base $name) | Out-Null }
    }
    $statePath = 'C:\ProgramData\MIGA\updates\state.json'
    if (Test-Path -LiteralPath $statePath) { CopyIfExists $statePath (Join-Path $base 'marker.json') | Out-Null }
    $updaterPath = 'C:\ProgramData\MIGA\updates\updater.log'
    if (Test-Path -LiteralPath $updaterPath) { CopyIfExists $updaterPath (Join-Path $base 'updater.log') | Out-Null }
    $configPath = 'C:\Program Files\M.I.G.A\config.json'
    if (Test-Path -LiteralPath $configPath) { CopyIfExists $configPath (Join-Path $base 'config-after.json') | Out-Null }
    $logDir = 'C:\ProgramData\MIGA\updates'
    $msiLogs = @(Get-ChildItem -LiteralPath $logDir -Filter '*.log' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 8)
    foreach ($msi in $msiLogs) { CopyIfExists $msi.FullName (Join-Path $base ("msi-" + $msi.Name)) | Out-Null }
    $tempLogs = @(Get-ChildItem -LiteralPath 'C:\Windows\Temp' -Filter 'MSI*.log' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 8)
    foreach ($msi in $tempLogs) { CopyIfExists $msi.FullName (Join-Path $base ("temp-" + $msi.Name)) | Out-Null }
    foreach ($screen in @(Get-ChildItem -LiteralPath (Join-Path $work 'screens') -Filter '*.png' -File -ErrorAction SilentlyContinue)) {
        CopyIfExists $screen.FullName (Join-Path $base ("screen-" + $screen.Name)) | Out-Null
    }
    foreach ($dump in @(Get-ChildItem -LiteralPath $work -Filter 'ui-*.txt' -File -ErrorAction SilentlyContinue)) {
        CopyIfExists $dump.FullName (Join-Path $base $dump.Name) | Out-Null
    }

    $appErrors = @($result.app.errors | Where-Object { $_ })
    $version = @($result.state.arp | Select-Object -First 1).DisplayVersion
    $service = $result.state.service.status
    $markerText = [string]$result.state.marker
    $msiReturn = @()
    foreach ($file in @(Get-ChildItem -LiteralPath $base -Filter 'msi-*.log' -File -ErrorAction SilentlyContinue)) {
        $msiReturn += @(Select-String -LiteralPath $file.FullName -Pattern 'MainEngineThread is returning' -ErrorAction SilentlyContinue |
            ForEach-Object { $_.Line.Trim() })
    }
    $result | Add-Member -NotePropertyName summary -NotePropertyValue ([ordered]@{
        app_exit = $appExit
        app_errors = $appErrors
        version = $version
        service = $service
        marker_1602 = $markerText -match '"installer_exit_code"\s*:\s*1602'
        marker_1603 = $markerText -match '"installer_exit_code"\s*:\s*1603'
        marker_3010 = $markerText -match '"installer_exit_code"\s*:\s*3010'
        msi_return = $msiReturn
    }) -Force

    if ($appErrors.Count -gt 0) { throw ('app errors: ' + ($appErrors -join '; ')) }
    if ($version -ne '1.3.37') { throw "target version not installed: $version" }
    if ($service -ne 'Running') { throw "service is not Running: $service" }
    $result.status = 'PASS'
    Step "PASS version=$version service=$service msi_return=$($msiReturn -join ';')"
} catch {
    $result.status = 'FAIL'
    $result.error = $_.Exception.ToString()
    Step ('FAIL ' + $_.Exception.Message)
} finally {
    if ($script:dispatched) { exit $script:childExit }
    try {
        if ($Scenario -eq 'control') { Save-Result }
        $shareRun = Join-Path $share "runs\$RunId"
        if (Test-Path -LiteralPath $share) {
            New-Item -ItemType Directory -Force -Path $shareRun | Out-Null
            foreach ($file in @(Get-ChildItem -LiteralPath $base -File -ErrorAction SilentlyContinue)) {
                Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $shareRun $file.Name) -Force -ErrorAction SilentlyContinue
            }
            Copy-Item -LiteralPath $log -Destination (Join-Path $shareRun 'control.log') -Force -ErrorAction SilentlyContinue
        }
    } catch {
        Add-Content -LiteralPath $log -Value ((Get-Date).ToString('o') + ' share-copy-failed ' + $_.Exception.Message) -Encoding UTF8
    }
    if ($Scenario -eq 'control') { [IO.File]::WriteAllText((Join-Path $base 'result.done'), [string]$result.status, [Text.UTF8Encoding]::new($false)) }
    if ($result.status -eq 'PASS') { exit 0 }
    if ($result.status -eq 'RUNNING') { exit 99 }
    exit 2
}
