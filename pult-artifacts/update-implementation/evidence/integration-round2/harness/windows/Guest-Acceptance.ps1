#Requires -Version 5.1
<#
  Guest-side Windows acceptance case runner for integration-round2.
  Runs elevated in the interactive user session (session 1), started by the
  host orchestrator through a UAC-approved launch. Writes result JSON and
  screenshots; never claims PASS/FAIL, only records measurements.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('probe','verify','upgrade3010','stopfirst','cancel1602','busy1618','fail1603')]
    [string]$Case,
    [Parameter(Mandatory)][string]$WorkDir,
    [string]$Msi = '',
    [string]$ExpectedPath = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$install = 'C:\Program Files\M.I.G.A'
$resultPath = Join-Path $WorkDir 'result.json'
$logPath = Join-Path $WorkDir 'msi.log'
$screenDir = Join-Path $WorkDir 'screens'
New-Item -ItemType Directory -Force -Path $WorkDir, $screenDir | Out-Null

$result = [ordered]@{
    schema = 1
    case = $Case
    started = (Get-Date).ToString('o')
    finished = $null
    when = $null
    session = (Get-Process -Id $PID).SessionId
    user = "$env:USERDOMAIN\$env:USERNAME"
    admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    work_dir = $WorkDir
    msi = $null
    msi_sha256 = $null
    exit_code = $null
    duration_seconds = $null
    before = $null
    after = $null
    checks = @()
    events = @()
    screenshots = @()
    msi_log = $logPath
    errors = @()
}

function Save-Result {
    $result.when = (Get-Date).ToString('o')
    $tmp = "$resultPath.tmp"
    $result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $tmp -Encoding UTF8
    Move-Item -LiteralPath $tmp -Destination $resultPath -Force
}

function Add-Event([string]$Name, $Data = $null) {
    $result.events += [ordered]@{ at = (Get-Date).ToString('o'); name = $Name; data = $Data }
    Save-Result
}

function Get-Sha256([string]$Path) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    return $null
}

function Get-State {
    $arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object {
            $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.'
        } |
        Select-Object DisplayName, DisplayVersion, PSChildName, InstallLocation)
    $service = Get-Service -Name MigaClient -ErrorAction SilentlyContinue
    $driver = Get-Service -Name WinDivert -ErrorAction SilentlyContinue
    $files = @('MIGA.exe','miga_client.exe','WinDivert64.sys','config.json' | ForEach-Object {
        $p = Join-Path $install $_
        [ordered]@{
            name = $_
            exists = Test-Path -LiteralPath $p -PathType Leaf
            sha256 = Get-Sha256 $p
            file_version = if (Test-Path -LiteralPath $p -PathType Leaf) { (Get-Item -LiteralPath $p).VersionInfo.FileVersion } else { $null }
            last_write = if (Test-Path -LiteralPath $p -PathType Leaf) { (Get-Item -LiteralPath $p).LastWriteTime.ToString('o') } else { $null }
        }
    })
    $miga = @(Get-Process -Name MIGA -ErrorAction SilentlyContinue |
        Select-Object Id, SessionId, StartTime, Path)
    $stateJson = $null; $sequenceJson = $null
    $statePath = 'C:\ProgramData\MIGA\updates\state.json'
    $sequencePath = 'C:\ProgramData\MIGA\updates\sequence.json'
    if (Test-Path -LiteralPath $statePath) { $stateJson = [IO.File]::ReadAllText($statePath) }
    if (Test-Path -LiteralPath $sequencePath) { $sequenceJson = [IO.File]::ReadAllText($sequencePath) }
    $caTail = @()
    $caPath = 'C:\ProgramData\MIGA\updates\ca.log'
    if (Test-Path -LiteralPath $caPath) { $caTail = @([IO.File]::ReadAllLines($caPath) | Select-Object -Last 60) }
    $updaterTail = @()
    $updaterPath = 'C:\ProgramData\MIGA\updates\updater.log'
    if (Test-Path -LiteralPath $updaterPath) { $updaterTail = @([IO.File]::ReadAllLines($updaterPath) | Select-Object -Last 120) }
    $acl = $null
    if (Test-Path -LiteralPath 'C:\ProgramData\MIGA') {
        try {
            $a = Get-Acl -LiteralPath 'C:\ProgramData\MIGA'
            $acl = [ordered]@{
                owner = $a.Owner
                are_access_rules_protected = $a.AreAccessRulesProtected
                access = @($a.Access | ForEach-Object { "$($_.IdentityReference) $($_.AccessControlType) $($_.FileSystemRights) inherited=$($_.IsInherited)" })
            }
        } catch { $acl = @{ error = $_.Exception.Message } }
    }
    $pendingRename = @()
    try {
        $sm = Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue
        if ($sm -and $sm.PSObject.Properties.Name -contains 'PendingFileRenameOperations') {
            $pendingRename = @($sm.PendingFileRenameOperations)
        }
    } catch { }
    $pending = [ordered]@{
        cbs = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending'
        windows_update = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\WindowsUpdate\Auto Update\RebootRequired'
        pending_file_rename = $pendingRename
    }
    [ordered]@{
        at = (Get-Date).ToString('o')
        arp = $arp
        service = if ($service) { [ordered]@{ name = $service.Name; status = "$($service.Status)"; start_type = "$($service.StartType)" } } else { $null }
        driver = if ($driver) { [ordered]@{ name = $driver.Name; status = "$($driver.Status)"; start_type = "$($driver.StartType)" } } else { $null }
        files = $files
        miga_processes = $miga
        state_json = $stateJson
        sequence_json = $sequenceJson
        ca_log_tail = $caTail
        updater_log_tail = $updaterTail
        acl = $acl
        pending_reboot = $pending
    }
}

function Save-Screenshot([string]$Name) {
    try {
        $bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
            $path = Join-Path $screenDir "$Name.png"
            $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
            $result.screenshots += $path
            Save-Result
            return $path
        } finally {
            $g.Dispose(); $bmp.Dispose()
        }
    } catch {
        $result.errors += "screenshot ${Name}: $($_.Exception.Message)"
        Save-Result
        return $null
    }
}

function Ensure-ServiceRunning {
    $s = Get-Service -Name MigaClient -ErrorAction SilentlyContinue
    if ($s -and $s.Status -ne 'Running') {
        Start-Service -Name MigaClient -ErrorAction Stop
        $s.WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    }
}

function Ensure-MigaRunning {
    $p = Get-Process -Name MIGA -ErrorAction SilentlyContinue
    if (-not $p) {
        Start-Process -FilePath (Join-Path $install 'MIGA.exe') | Out-Null
        Start-Sleep -Seconds 4
    }
}

function Stop-TunnelServices {
    foreach ($name in @('MigaClient','WinDivert')) {
        $s = Get-Service -Name $name -ErrorAction SilentlyContinue
        if ($s -and $s.Status -ne 'Stopped') {
            Stop-Service -Name $name -ErrorAction SilentlyContinue
            try { $s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) } catch { }
        }
    }
    Start-Sleep -Seconds 2
}

function Start-Msi([string]$ArgumentLine, [int]$TimeoutSeconds = 600) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath 'C:\Windows\System32\msiexec.exe' -ArgumentList $ArgumentLine -PassThru
    $result.msi_pid = $p.Id
    Add-Event 'msi_started' @{ pid = $p.Id; arguments = $ArgumentLine }
    $exited = $p.WaitForExit($TimeoutSeconds * 1000)
    if (-not $exited) {
        $result.errors += "msiexec timeout after $TimeoutSeconds s"
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    $sw.Stop()
    $result.duration_seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
    if ($p.HasExited) { $result.exit_code = $p.ExitCode }
    Add-Event 'msi_exited' @{ exit_code = $result.exit_code; duration_seconds = $result.duration_seconds }
    return $result.exit_code
}

function Find-MsiWindow([int]$TimeoutSeconds = 40) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $msiPids = @(Get-Process -Name msiexec -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
        $root = [System.Windows.Automation.AutomationElement]::RootElement
        $children = $root.FindAll([System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $children) {
            try {
                $name = $w.Current.Name
                $pid = $w.Current.ProcessId
                if ($msiPids -contains $pid -and $name -match 'M\.I\.G\.A\.|MIGA|\u0423\u0441\u0442\u0430\u043d\u043e\u0432\u043a\u0430|Installation|Setup') {
                    return $w
                }
            } catch { }
        }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

function Invoke-CancelButton($Window) {
    $buttonCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Button)
    $buttons = $Window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $buttonCond)
    $found = @()
    foreach ($b in $buttons) {
        try {
            $name = $b.Current.Name
            $found += $name
            if ($name -match '^(Cancel|\u041e\u0442\u043c\u0435\u043d\u0430|&Cancel|&?\u041e\u0442\u043c\u0435\u043d\u0430)$') {
                $pattern = $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
                $pattern.Invoke()
                return [ordered]@{ clicked = $name; buttons = $found }
            }
        } catch { }
    }
    return [ordered]@{ clicked = $null; buttons = $found }
}

function Start-DummyWatcher([string]$EventName) {
    $ready = Join-Path $WorkDir 'dummy.ready'
    if (Test-Path $ready) { Remove-Item -LiteralPath $ready -Force }
    $code = @"
`$ErrorActionPreference='Stop'
`$e=[Threading.EventWaitHandle]::OpenExisting('$EventName')
[IO.File]::WriteAllText('$ready','ready')
if(`$e.WaitOne(180000)){exit 0}
exit 1
"@
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $p = Start-Process -FilePath 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' `
        -ArgumentList "-NoProfile -EncodedCommand $enc" -PassThru
    $deadline = (Get-Date).AddSeconds(20)
    while (-not (Test-Path -LiteralPath $ready) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
    if (-not (Test-Path -LiteralPath $ready)) { throw 'dummy watcher did not become ready' }
    return [ordered]@{
        pid = $p.Id
        start_filetime = $p.StartTime.ToFileTimeUtc()
        process = $p
    }
}

function Invoke-Upgrade([switch]$WithCaWait) {
    if (-not (Test-Path -LiteralPath $Msi)) { throw "MSI not found: $Msi" }
    $result.msi = $Msi
    $result.msi_sha256 = Get-Sha256 $Msi
    $result.before = Get-State
    Save-Result
    Ensure-ServiceRunning
    Ensure-MigaRunning

    if ($WithCaWait) {
        Stop-TunnelServices
        $result.before = Get-State
        Save-Result
        $eventName = 'Global\MIGAUpdateRound2-' + $PID + '-' + [guid]::NewGuid().ToString('N')
        $event = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::AutoReset, $eventName)
        $dummy = Start-DummyWatcher $eventName
        Add-Event 'dummy_watcher' @{ pid = $dummy.pid; event = $eventName }
        $argLine = '/i "' + $Msi + '" /qn /norestart /l*v "' + $logPath + '" ' +
            'MIGA_WAIT_EVENT="' + $eventName + '" ' +
            'MIGA_WAIT_PID=' + $dummy.pid + ' ' +
            'MIGA_WAIT_START=' + $dummy.start_filetime + ' ' +
            'MIGA_RELAUNCH=1 ' +
            'MIGA_RELAUNCH_PATH="C:\Program Files\M.I.G.A\MIGA.exe"'
        try {
            Start-Msi $argLine 600 | Out-Null
        } finally {
            if (-not $dummy.process.HasExited) { Stop-Process -Id $dummy.pid -Force -ErrorAction SilentlyContinue }
            $event.Dispose()
        }
    } else {
        $argLine = '/i "' + $Msi + '" /qn /norestart /l*v "' + $logPath + '"'
        Start-Msi $argLine 600 | Out-Null
    }
    $result.after = Get-State
    Save-Screenshot "after-$Case"
    Save-Result
}

try {
    Add-Event 'started' @{ case = $Case; admin = $result.admin; session = $result.session }
    if (-not $result.admin -or $result.session -eq 0) { throw 'elevated interactive session is required' }
    switch ($Case) {
        'probe' {
            $result.before = Get-State
            Save-Screenshot 'probe'
        }
        'verify' {
            $result.before = Get-State
            if ($ExpectedPath -and (Test-Path -LiteralPath $ExpectedPath)) {
                $expected = Get-Content -LiteralPath $ExpectedPath -Raw | ConvertFrom-Json
                $state = $result.before
                $arpVersion = @($state.arp | Select-Object -First 1)[0].DisplayVersion
                $hashMap = @{}
                foreach ($f in $state.files) { $hashMap[$f.name] = $f.sha256 }
                $checks = @(
                    [ordered]@{ name = 'arp_version'; expected = $expected.product_version; actual = $arpVersion; ok = ($arpVersion -eq $expected.product_version) },
                    [ordered]@{ name = 'MIGA.exe'; expected = $expected.app_sha256; actual = $hashMap['MIGA.exe']; ok = ($hashMap['MIGA.exe'] -eq $expected.app_sha256) },
                    [ordered]@{ name = 'miga_client.exe'; expected = $expected.service_sha256; actual = $hashMap['miga_client.exe']; ok = ($hashMap['miga_client.exe'] -eq $expected.service_sha256) },
                    [ordered]@{ name = 'WinDivert64.sys'; expected = $expected.windivert_sha256; actual = $hashMap['WinDivert64.sys']; ok = ($hashMap['WinDivert64.sys'] -eq $expected.windivert_sha256) }
                )
                $result.checks = $checks
                $result.expected = $expected
            }
            Save-Screenshot 'verify'
        }
        'upgrade3010' {
            Invoke-Upgrade
            $result.after = Get-State
        }
        'stopfirst' {
            Invoke-Upgrade -WithCaWait
            $result.after = Get-State
            $result.after_gui = @(Get-Process -Name MIGA -ErrorAction SilentlyContinue | Select-Object Id, SessionId, StartTime)
        }
        'cancel1602' {
            if (-not (Test-Path -LiteralPath $Msi)) { throw "MSI not found: $Msi" }
            $result.msi = $Msi
            $result.msi_sha256 = Get-Sha256 $Msi
            $result.before = Get-State
            Ensure-ServiceRunning
            Ensure-MigaRunning
            $argLine = '/i "' + $Msi + '" /qb /norestart /l*v "' + $logPath + '"'
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $p = Start-Process -FilePath 'C:\Windows\System32\msiexec.exe' -ArgumentList $argLine -PassThru
            $result.msi_pid = $p.Id
            Add-Event 'msi_started' @{ pid = $p.Id; arguments = $argLine }
            $window = $null
            $deadline = (Get-Date).AddSeconds(120)
            while ((Get-Date) -lt $deadline) {
                $mp = Get-Process -Name msiexec -ErrorAction SilentlyContinue |
                    Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
                if ($mp) {
                    $window = [System.Windows.Automation.AutomationElement]::FromHandle($mp.MainWindowHandle)
                    break
                }
                Start-Sleep -Milliseconds 500
            }
            if (-not $window) {
                $result.errors += 'MSI UI window not found'
                Save-Screenshot 'cancel-no-window'
            } else {
                Save-Screenshot 'cancel-before'
                $click = Invoke-CancelButton $window
                $result.ui = $click
                Add-Event 'cancel_clicked' $click
                Save-Screenshot 'cancel-after'
            }
            $exited = $p.WaitForExit(300000)
            $sw.Stop()
            $result.duration_seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
            if ($p.HasExited) { $result.exit_code = $p.ExitCode }
            Add-Event 'msi_exited' @{ exit_code = $result.exit_code }
            $result.after = Get-State
        }
        'busy1618' {
            if (-not (Test-Path -LiteralPath $Msi)) { throw "MSI not found: $Msi" }
            $result.msi = $Msi
            $result.msi_sha256 = Get-Sha256 $Msi
            $result.before = Get-State
            Ensure-ServiceRunning
            Ensure-MigaRunning
            $sleep = Start-Process -FilePath 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' `
                -ArgumentList '-NoProfile -Command "Start-Sleep -Seconds 300"' -PassThru
            $eventName = 'Global\MIGAUpdateRound2-' + $PID + '-' + [guid]::NewGuid().ToString('N')
            $event = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::AutoReset, $eventName)
            $firstLog = Join-Path $WorkDir 'first.log'
            $firstArgs = '/i "' + $Msi + '" /qb /norestart /l*v "' + $firstLog + '" ' +
                'MIGA_WAIT_EVENT="' + $eventName + '" ' +
                'MIGA_WAIT_PID=' + $sleep.Id + ' ' +
                'MIGA_WAIT_START=' + $sleep.StartTime.ToFileTimeUtc()
            $first = Start-Process -FilePath 'C:\Windows\System32\msiexec.exe' -ArgumentList $firstArgs -PassThru
            Add-Event 'first_started' @{ pid = $first.Id; sleep_pid = $sleep.Id }
            Start-Sleep -Seconds 4
            $secondLog = Join-Path $WorkDir 'second.log'
            $secondArgs = '/i "' + $Msi + '" /qn /norestart /l*v "' + $secondLog + '"'
            $second = Start-Process -FilePath 'C:\Windows\System32\msiexec.exe' -ArgumentList $secondArgs -PassThru
            $second.WaitForExit(120000) | Out-Null
            $result.second_pid = $second.Id
            $result.second_exit = if ($second.HasExited) { $second.ExitCode } else { $null }
            Add-Event 'second_exited' @{ exit_code = $result.second_exit }
            try { Stop-Process -Id $sleep.Id -Force -ErrorAction SilentlyContinue } catch { }
            $first.WaitForExit(600000) | Out-Null
            $result.first_pid = $first.Id
            $result.first_exit = if ($first.HasExited) { $first.ExitCode } else { $null }
            $event.Dispose()
            $result.exit_code = $result.first_exit
            $result.after = Get-State
        }
        'fail1603' {
            if (-not (Test-Path -LiteralPath $Msi)) { throw "MSI not found: $Msi" }
            $result.msi = $Msi
            $result.msi_sha256 = Get-Sha256 $Msi
            $result.before = Get-State
            Ensure-ServiceRunning
            Ensure-MigaRunning
            $argLine = '/i "' + $Msi + '" /qn /norestart /l*v "' + $logPath + '" MIGA_WAIT_PID=4'
            Start-Msi $argLine 300 | Out-Null
            $result.after = Get-State
            Save-Screenshot 'after-fail'
        }
    }
} catch {
    $result.errors += $_.Exception.Message
    try { $result.after = Get-State } catch { }
} finally {
    $result.finished = (Get-Date).ToString('o')
    Save-Result
    Write-Host "RESULT=$resultPath"
}
