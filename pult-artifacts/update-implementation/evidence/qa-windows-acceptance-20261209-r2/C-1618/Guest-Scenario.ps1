param(
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$Scenario
)

$ErrorActionPreference = 'Stop'
$share = '\\VBOXSVR\MigaQAOut'
$base = "C:\Users\pultqa\AppData\Local\Temp\MigaAcceptance\$RunId"
$work = Join-Path $base 'scenario'
$screens = Join-Path $work 'screens'
New-Item -ItemType Directory -Force -Path $base, $work, $screens | Out-Null
$log = Join-Path $base 'scenario.log'
$resultPath = Join-Path $base 'result.json'
$result = [ordered]@{
    schema = 1; run_id = $RunId; scenario = $Scenario; status = 'RUNNING'
    started = (Get-Date).ToString('o'); finished = $null
    user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    session = (Get-Process -Id $PID).SessionId
    admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    before = $null; after = $null; after_retry = $null; steps = @(); screenshots = @(); ui = @()
    error = $null; marker = $null; marker_after_retry = $null; msi_return = @(); msi_exit = $null
    mutex = $null; retry_button = $null; open_log_button = $null; updater_log = $null
    install_log = $null; install_logs = @(); retry_lines = @(); cache_lines = @(); sequence_conflict = $false
}
function Save-Result {
    # Flat, cycle-free snapshot: the aggregate $result holds UIA/process objects whose
    # serialization can loop, so only scalars and string arrays are written.
    $result.finished = (Get-Date).ToString('o')
    $o = [ordered]@{
        schema = 1
        run_id = [string]$result.run_id
        scenario = [string]$result.scenario
        status = [string]$result.status
        started = [string]$result.started
        finished = $result.finished
        user = [string]$result.user
        session = [int]$result.session
        admin = [bool]$result.admin
        error = [string]$result.error
        mutex = $result.mutex
        retry_button = $result.retry_button
        open_log_button = $result.open_log_button
        msi_exit = $result.msi_exit
        msi_return = @($result.msi_return | ForEach-Object { [string]$_ })
        marker = [string]$result.marker
        marker_after_retry = [string]$result.marker_after_retry
        cache_lines = @($result.cache_lines | ForEach-Object { [string]$_ })
        retry_lines = @($result.retry_lines | ForEach-Object { [string]$_ })
        sequence_conflict = [bool]$result.sequence_conflict
        install_logs = @($result.install_logs | ForEach-Object { [string]$_ })
        screenshots = @($result.screenshots | ForEach-Object { [string]$_ })
        ui = @($result.ui | ForEach-Object { [string]$_ })
        steps = @($result.steps | ForEach-Object { [string]$_.at + ' ' + [string]$_.name })
        version_before = $null
        version_after = $null
        version_after_retry = $null
        service_after = $null
        service_after_retry = $null
        files_before = @()
        files_after = @()
        files_after_retry = @()
    }
    if ($result.before) {
        $o.version_before = [string](@($result.before.arp)[0].DisplayVersion)
        $o.files_before = @($result.before.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
    }
    if ($result.after) {
        $o.version_after = [string](@($result.after.arp)[0].DisplayVersion)
        $o.service_after = [string]$result.after.service.status
        $o.files_after = @($result.after.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
    }
    if ($result.after_retry) {
        $o.version_after_retry = [string](@($result.after_retry.arp)[0].DisplayVersion)
        $o.service_after_retry = [string]$result.after_retry.service.status
        $o.files_after_retry = @($result.after_retry.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
    }
    $json = $o | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($resultPath, $json, [Text.UTF8Encoding]::new($false))
}function Step([string]$Name, $Data = $null) {
    $line = [ordered]@{ at = (Get-Date).ToString('o'); name = $Name; data = $Data }
    $result.steps += $line
    Add-Content -LiteralPath $log -Value ($line.at + ' ' + $Name + ' ' + (($Data | Out-String).Trim())) -Encoding UTF8
    Save-Result
}
function Get-FileSha([string]$Path) {
    if (Test-Path -LiteralPath $Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
    return $null
}
function Get-State {
    $arp = @(try {
        Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
            Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.' } |
            Select-Object DisplayName, DisplayVersion, PSChildName
    } catch { @() })
    $svc = Get-Service MigaClient -ErrorAction SilentlyContinue
    # During an install MIGA.exe is replaced: a hash read can fail with a sharing violation.
    # It must never abort the scenario; the state probe records 'unreadable' and retries later.
    $files = @('MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json' | ForEach-Object {
        $p = Join-Path 'C:\Program Files\M.I.G.A' $_
        $exists = $false
        $hash = $null
        try { $exists = Test-Path $p; if ($exists) { $hash = Get-FileSha $p } } catch { $hash = 'unreadable' }
        [ordered]@{ name = $_; exists = $exists; sha256 = $hash }
    })
    $miga = @(Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object Id, SessionId, MainWindowTitle, StartTime)
    $marker = $null
    $mp = 'C:\ProgramData\MIGA\updates\state.json'
    if (Test-Path $mp) { $marker = [IO.File]::ReadAllText($mp) }
    $lists = @('C:\Program Files\M.I.G.A\config.json' | ForEach-Object {
        [ordered]@{ name = Split-Path -Leaf $_; sha256 = Get-FileSha $_ }
    })
    [ordered]@{
        at = (Get-Date).ToString('o'); arp = $arp
        service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start = "$($svc.StartType)" } } else { $null }
        files = $files; lists = $lists; miga = $miga; marker = $marker
    }
}
function Save-Screen([string]$Name) {
    try {
        Add-Type -AssemblyName System.Drawing
        Add-Type -AssemblyName System.Windows.Forms
        $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
        $p = Join-Path $screens ($Name + '.png')
        $bmp.Save($p, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        $result.screenshots += $p
    } catch { Step 'screenshot-error' $_.Exception.Message }
}
function Save-Ui($Root, [string]$Name) {
    try {
        $lines = @()
        $all = $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($n in $all) {
            try {
                if ($n.Current.Name -or $n.Current.AutomationId) {
                    $lines += ('type=' + $n.Current.ControlType.ProgrammaticName + ' name=' + $n.Current.Name +
                        ' auto=' + $n.Current.AutomationId + ' enabled=' + $n.Current.IsEnabled)
                }
            } catch { }
        }
        $p = Join-Path $work ('ui-' + $Name + '.txt')
        $lines | Set-Content -LiteralPath $p -Encoding UTF8
        $result.ui += $p
    } catch { Step 'ui-error' $_.Exception.Message }
}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$A = [System.Windows.Automation.AutomationElement]
$T = [System.Windows.Automation.TreeScope]
# A relaunched GUI can leave the desktop temporarily unresponsive to a synchronous
# CopyFromScreen/UIA call (observed after the CA relaunch); the whole scenario must not
# block on evidence capture, so these two run in a separate process with a timeout.
function Save-ScreenSafe([string]$Name, [int]$TimeoutSeconds = 25) {
    $target = Join-Path $screens ($Name + '.png')
    $job = Start-Job -ScriptBlock {
        param($path)
        Add-Type -AssemblyName System.Drawing
        Add-Type -AssemblyName System.Windows.Forms
        $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
    } -ArgumentList $target
    $ok = $null -ne (Wait-Job $job -Timeout $TimeoutSeconds)
    if ($ok) { Receive-Job $job -ErrorAction SilentlyContinue | Out-Null } else { Stop-Job $job }
    Remove-Job $job -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $target) { $result.screenshots += $target; Step ('screen-' + $Name) @{ ok = $true } }
    else { Step ('screen-' + $Name + '-SKIPPED') @{ ok = $false } }
}
function Save-UiSafe([string]$Name, [int]$TimeoutSeconds = 30) {
    $target = Join-Path $work ('ui-' + $Name + '.txt')
    $job = Start-Job -ScriptBlock {
        param($path)
        Add-Type -AssemblyName UIAutomationClient
        Add-Type -AssemblyName UIAutomationTypes
        $A = [System.Windows.Automation.AutomationElement]
        $lines = @()
        $all = $A::RootElement.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($n in $all) {
            try {
                if ($n.Current.Name -or $n.Current.AutomationId) {
                    $lines += ('type=' + $n.Current.ControlType.ProgrammaticName + ' name=' + $n.Current.Name +
                        ' auto=' + $n.Current.AutomationId + ' enabled=' + $n.Current.IsEnabled)
                }
            } catch { }
        }
        $lines | Set-Content -LiteralPath $path -Encoding UTF8
    } -ArgumentList $target
    $ok = $null -ne (Wait-Job $job -Timeout $TimeoutSeconds)
    if ($ok) { Receive-Job $job -ErrorAction SilentlyContinue | Out-Null } else { Stop-Job $job }
    Remove-Job $job -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $target) { $result.ui += $target; Step ('ui-' + $Name) @{ ok = $true } }
    else { Step ('ui-' + $Name + '-SKIPPED') @{ ok = $false } }
}
function Find-Id($Root, [string]$Id, [int]$Seconds = 30) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $c = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $Id)
            $n = $Root.FindFirst($T::Descendants, $c)
            if ($n) { return $n }
        } catch { }
        Start-Sleep -Milliseconds 400
    }
    return $null
}
function Find-TopWindow([int]$ProcessId, [string]$Exclude = '') {
    try {
        $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $wins) {
            try { if ($w.Current.ProcessId -eq $ProcessId -and $w.Current.Name -and $w.Current.Name -ne $Exclude) { return $w } } catch { }
        }
    } catch { }
    return $null
}
function Invoke-Element($Element, [string]$Label) {
    if (-not $Element) { throw "element missing: $Label" }
    $p = $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $p.Invoke()
    Step ('invoked-' + $Label) @{ auto = $Element.Current.AutomationId; name = $Element.Current.Name }
}
function Wait-Miga([int]$Seconds = 120) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $p = Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($p -and $p.MainWindowHandle -ne 0) { return $p }
        Start-Sleep 1
    }
    throw 'MIGA window did not appear'
}
function Find-Button($Root, [string]$Pattern) {
    $buttons = $Root.FindAll($T::Descendants, (New-Object System.Windows.Automation.PropertyCondition(
        $A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))
    foreach ($b in $buttons) {
        try {
            if ($b.Current.Name -match $Pattern -and $b.Current.IsEnabled) { return $b }
        } catch { }
    }
    return $null
}
function Find-Action($Root, [string]$Pattern) {
    $all = $Root.FindAll($T::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($n in $all) {
        try { if ($n.Current.Name -match $Pattern -and $n.Current.IsEnabled) { return $n } } catch { }
    }
    return $null
}
function Click-Element($Element, [string]$Label) {
    $r = $Element.Current.BoundingRectangle
    if ($r.Width -le 0 -or $r.Height -le 0) { throw "element has no clickable bounds: $Label" }
    $x = [int]($r.X + $r.Width / 2); $y = [int]($r.Y + $r.Height / 2)
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class MigaUiInput {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    public static void Click(int x, int y) {
        SetCursorPos(x, y);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
    }
}
"@ -ErrorAction SilentlyContinue
    [MigaUiInput]::Click($x, $y)
    Step ('clicked-' + $Label) @{ x = $x; y = $y; auto = $Element.Current.AutomationId; name = $Element.Current.Name }
}
function Invoke-Action($Element, [string]$Label) {
    if (-not $Element) { throw "element missing: $Label" }
    try {
        $p = $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $p.Invoke()
        Step ('invoked-' + $Label) @{ auto = $Element.Current.AutomationId; name = $Element.Current.Name }
        return
    } catch { }
    try {
        $l = $Element.GetCurrentPattern([System.Windows.Automation.LegacyIAccessiblePattern]::Pattern)
        $l.DoDefaultAction()
        Step ('legacy-' + $Label) @{ auto = $Element.Current.AutomationId; name = $Element.Current.Name }
        return
    } catch { }
    try { Click-Element $Element $Label; return } catch { }
    throw "element cannot be invoked: $Label"
}
function Get-MsiLog {
    $logs = @(Get-ChildItem 'C:\ProgramData\MIGA\updates' -Filter '*.log' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    foreach ($l in $logs) {
        $hits = @(Select-String -LiteralPath $l.FullName -Pattern 'MainEngineThread is returning' -ErrorAction SilentlyContinue)
        foreach ($h in $hits) {
            if (@($result.msi_return) -notcontains $h.Line.Trim()) { $result.msi_return += $h.Line.Trim() }
        }
        if ($hits.Count -gt 0) { return $l.FullName }
    }
    return $null
}
function Wait-MsiExit($Process, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $p = Get-Process -Id $Process.Id -ErrorAction SilentlyContinue
        if (-not $p) { return $true }
        Start-Sleep 2
    }
    return $false
}
function Save-InstallLog([string]$Name) {
    # msiexec /l*v overwrites install-<version>.log, so every attempt must be copied out
    # before the next one starts: otherwise the 1602/1618/1603 primary log is lost.
    $path = Get-MsiLog
    if (-not $path) { return $null }
    $target = Join-Path $work ('install-' + $Name + '.log')
    Copy-Item -LiteralPath $path -Destination $target -Force
    $result.install_log = $target
    $result.install_logs += $target
    return $target
}
function Save-UpdaterResult {
    $p = 'C:\ProgramData\MIGA\updates\1.3.37\result.json'
    if (-not (Test-Path $p)) { return }
    Copy-Item -LiteralPath $p -Destination (Join-Path $work 'updater-result.json') -Force
}
function Find-ConfirmButton([int]$ProcessId) {
    try {
        $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $wins) {
            try {
                if ($w.Current.ProcessId -ne $ProcessId) { continue }
                $b = Find-Button $w '^(Да|Yes|OK|ОК|Продолжить|Yes to All)$'
                if ($b) { return $b }
            } catch { }
        }
    } catch { }
    return $null
}
# A real user cancel in the /qb MSI window: the Отмена pane opens a confirmation
# dialog on this Windows build, so the confirmation must be answered as well.
function Invoke-MsiCancel($MsiProcess) {
    $window = $null
    $deadline = (Get-Date).AddSeconds(90)
    do { Start-Sleep 1; $window = Find-TopWindow $MsiProcess.Id } while (-not $window -and (Get-Date) -lt $deadline)
    if (-not $window) { throw 'MSI window missing (cannot cancel)' }
    Save-Ui $window 'msi-1602-before-cancel'
    Save-Screen 'msi-1602-before-cancel'
    $cancel = Find-Action $window '^(Cancel|Отмена|Отменить)$'
    if ($cancel) { Invoke-Action $cancel 'msi-cancel' }
    else { $window.SetFocus(); [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Step 'msi-cancel-escape' }
    Start-Sleep 3
    # Confirmation dialog: answer "Yes/Да" (or ENTER) until msiexec leaves.
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if (-not (Get-Process -Id $MsiProcess.Id -ErrorAction SilentlyContinue)) { break }
        $yes = Find-ConfirmButton $MsiProcess.Id
        if ($yes) { Invoke-Action $yes 'msi-cancel-confirm' }
        else { try { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') } catch { } }
        Start-Sleep 3
    }
    $exited = Wait-MsiExit $MsiProcess 20
    if (-not $exited) {
        Save-Ui $A::RootElement 'msi-cancel-stuck'
        Save-Screen 'msi-cancel-stuck'
        throw 'MSI did not exit after a real cancel action'
    }
    Step 'msi-cancelled'
}
function Wait-Version([string]$Version, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $state = Get-State
        $v = @($state.arp | Select-Object -First 1).DisplayVersion
        if ($v -eq $Version) { return $state }
        Start-Sleep 5
    }
    return (Get-State)
}
function Wait-Installed([string]$Version, [int]$Seconds) {
    # A version-visible install is not a finished install: wait for the installer's final
    # code and a Running service before asserting post-install state.
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        Start-Sleep 5
        $state = Get-State
        $v = @($state.arp | Select-Object -First 1).DisplayVersion
        $log = Get-MsiLog
        $finished = $log -and (@($result.msi_return) -match 'returning 0')
        if ($v -eq $Version -and $state.service.status -eq 'Running' -and $finished) { return $state }
    } while ((Get-Date) -lt $deadline)
    return (Get-State)
}
function Wait-NewMiga([int]$OldPid, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $p = @(Get-Process MIGA -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $OldPid -and $_.MainWindowHandle -ne 0 } |
            Select-Object -First 1)
        if ($p) { return $p }
        Start-Sleep 2
    }
    return $null
}
function Open-UpdateWindow([int]$MigaPid) {
    $win = $null
    try {
        $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $wins) { try { if ($w.Current.ProcessId -eq $MigaPid) { $win = $w; break } } catch { } }
    } catch { }
    if (-not $win) { throw 'MIGA UIA window missing' }
    Save-Ui $win 'main'
    Invoke-Element (Find-Id $win 'GearButton' 30) 'gear'
    Start-Sleep 2
    Invoke-Element (Find-Id $win 'UpdatesEntryButton' 30) 'updates'
    Start-Sleep 3
}
function Read-UpdaterLog {
    $p = 'C:\ProgramData\MIGA\updates\updater.log'
    if (-not (Test-Path $p)) { return @() }
    return @(Get-Content -LiteralPath $p -Encoding UTF8)
}
function Set-FileDenyWrite([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $rights = [System.Security.AccessControl.FileSystemRights]'Write, Delete'
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        'Everyone', $rights, 'None', 'None', 'Deny')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
}
# A directory-level deny makes InstallFiles fail inside the transaction (after the CA
# handshake) without touching the installed files: msiexec must roll back and return 1603.
function Set-DirectoryDenyWrite([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $rights = [System.Security.AccessControl.FileSystemRights]'CreateFiles, DeleteSubdirectoriesAndFiles'
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        'Everyone', $rights, 'None', 'None', 'Deny')))
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Clear-FileDenyWrite([string]$Path, $OriginalAcl) {
    if ($OriginalAcl) { Set-Acl -LiteralPath $Path -AclObject $OriginalAcl }
}

$lock = $null
$msiMutex = $null
$forcedOriginalAcl = $null
$forcedPath = $null
try {
    Step 'start' @{ scenario = $Scenario; session = $result.session; admin = $result.admin }
    if (-not $result.admin -or $result.session -eq 0) { throw 'elevated interactive session required' }
    $result.before = Get-State
    Save-Result

    if ($Scenario -eq 'busy1618') {
        # Real installer mutex: the Windows Installer service refuses a second transaction
        # with 1618 while Global\_MSIExecute is held. Nothing synthetic is passed to msiexec.
        # The Windows Installer serialises transactions with the _MSIExecute mutex. A
        # session-local name is what an interactive msiexec in this session checks; the
        # global name is held as well so the condition does not depend on the namespace.
        $msiMutexGlobal = New-Object System.Threading.Mutex($false, 'Global\_MSIExecute')
        $acquiredGlobal = $msiMutexGlobal.WaitOne(0)
        $msiMutex = New-Object System.Threading.Mutex($false, '_MSIExecute')
        $acquired = $msiMutex.WaitOne(0)
        $result.mutex = [ordered]@{ local = $acquired; global = $acquiredGlobal }
        Step 'msi-mutex' @{ local = $acquired; global = $acquiredGlobal }
        if (-not $acquired -and -not $acquiredGlobal) { throw 'the installer mutex was already held; scenario cannot start' }
    }
    if ($Scenario -eq 'install3010') {
        # A real "file in use" replacement: the MSI must schedule the file for reboot and
        # return 3010 instead of silently reporting success.
        $lock = [IO.File]::Open('C:\Program Files\M.I.G.A\MIGA.exe', [IO.FileMode]::Open,
            [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
            New-Item -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending' -Force -ErrorAction Stop | Out-Null
        } catch { Step 'cbs-rebootpending-denied' $_.Exception.Message }
        New-Item -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired' -Force | Out-Null
        Step '3010-injection' @{ lock = 'C:\Program Files\M.I.G.A\MIGA.exe'; share = 'Read' }
    }
    if ($Scenario -eq 'forced1603') {
        # A real write failure inside the transaction: InstallFiles cannot create files in
        # INSTALLFOLDER, so msiexec fails after the CA handshake and rolls back (1603).
        $forcedPath = 'C:\Program Files\M.I.G.A'
        $forcedOriginalAcl = Get-Acl -LiteralPath $forcedPath
        Set-DirectoryDenyWrite $forcedPath
        Step 'forced-injection' @{ path = $forcedPath; rule = 'Everyone deny create/delete-child' }
    }

    Get-Process MIGA -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
    $env:MIGA_UPDATE_MANIFEST_URL = 'https://localhost:18443/update/manifest.json'
    $env:MIGA_UPDATE_ALLOWED_HOSTS = 'localhost'
    $env:MIGA_UPDATE_ALLOW_LOCAL = '1'
    Start-Process -FilePath 'C:\Program Files\M.I.G.A\MIGA.exe' -Verb RunAs
    $proc = Wait-Miga 120
    Step 'miga-started' @{ pid = $proc.Id; session = $proc.SessionId }
    Start-Sleep 2
    Open-UpdateWindow $proc.Id
    $check = Find-Id $A::RootElement 'CheckButton' 40
    if (-not $check) { throw 'CheckButton missing' }
    Invoke-Element $check 'check'
    Start-Sleep 3
    $install = Find-Id $A::RootElement 'InstallButton' 90
    if (-not $install) { throw 'InstallButton missing' }
    Save-Ui $A::RootElement 'available'
    Save-Screen 'available'
    Step 'update-available' @{ enabled = $install.Current.IsEnabled }

    Invoke-Element $install 'install'
    Start-Sleep 2
    $confirm = Find-TopWindow $proc.Id 'MIGA'
    if ($confirm) {
        Save-Ui $confirm 'confirm'
        $btn = Find-Button $confirm '^(OK|Да|Установить|Обновить|Yes|Continue)$'
        if ($btn) { Invoke-Element $btn 'confirm' } else { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
    } else { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
    Start-Sleep 2

    if ($Scenario -eq 'cancel1602') {
        $msi = $null
        $deadline = (Get-Date).AddSeconds(120)
        do {
            Start-Sleep 1
            $msi = Get-Process msiexec -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $proc.SessionId } | Select-Object -First 1
        } while (-not $msi -and (Get-Date) -lt $deadline)
        if (-not $msi) { throw 'MSI process did not start' }
        Step 'msi-started' @{ pid = $msi.Id }
        Invoke-MsiCancel $msi
        Start-Sleep 3
        $result.after = Get-State
        $result.marker = $result.after.marker
        $logPath = Get-MsiLog
        $result.install_log = $logPath
        Step 'after-cancel' @{ msi_log = $logPath; exit_1602 = [bool](@($result.msi_return) -match 'returning 1602') }
        Save-InstallLog '1602' | Out-Null
        Save-Screen 'after-1602'
        Save-Ui $A::RootElement 'after-1602'
        $retry = Find-Action $A::RootElement 'Повторить обновление'
        $openLog = Find-Action $A::RootElement 'Открыть журнал'
        $result.retry_button = [bool]$retry
        $result.open_log_button = [bool]$openLog
        Step 'retry-controls' @{ retry = [bool]$retry; open_log = [bool]$openLog }
        if (-not $retry) { throw 'UX FAIL: retry button missing after 1602' }
        if (-not $openLog) { throw 'UX FAIL: open-log button missing after 1602' }
        if ($result.marker -notmatch '"installer_exit_code"\s*:\s*1602') { throw 'MARKER FAIL: installer_exit_code 1602 is not retained' }
        if ($result.marker -notmatch '"outcome"\s*:\s*"cancelled"') { throw 'MARKER FAIL: outcome is not cancelled' }
        $before = $result.before
        $after = $result.after
        if ((@($after.arp | Select-Object -First 1).DisplayVersion) -ne (@($before.arp | Select-Object -First 1).DisplayVersion)) {
            throw 'version changed after a cancelled installation'
        }
        foreach ($file in 'MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json') {
            $b = @($before.files | Where-Object { $_.name -eq $file })[0].sha256
            $a = @($after.files | Where-Object { $_.name -eq $file })[0].sha256
            if ($b -ne $a) { throw "file changed after cancel: $file" }
        }
        if ($after.service.status -ne 'Running') { throw "service is not Running after cancel: $($after.service.status)" }

        # Retry the same verified manifest/package: no download, no UPD_SEQUENCE.
        Invoke-Action $retry 'retry'
        Step 'retry-clicked'
        Save-Screen 'retry-clicked'
        $result.after_retry = Wait-Installed '1.3.37' 600
        $logPath = Get-MsiLog
        $result.install_log = $logPath
        $result.marker_after_retry = $result.after_retry.marker
        Save-InstallLog 'retry' | Out-Null
        Save-UpdaterResult
        $result.updater_log = Read-UpdaterLog
        $result.retry_lines = @($result.updater_log | Where-Object { $_ -match 'retry attempt|cache hit' })
        $result.cache_lines = @($result.updater_log | Where-Object { $_ -match 'package cache hit' })
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        Step 'after-retry' @{
            version = (@($result.after_retry.arp | Select-Object -First 1).DisplayVersion)
            service = $result.after_retry.service.status
            msi_return = @($result.msi_return)
            cache_hits = @($result.cache_lines).Count
            sequence_conflict = $result.sequence_conflict
        }
        # No whole-desktop UIA dump here: after the installer exits and the GUI is relaunched
        # the UIA tree can contain a window of a terminating msiexec process and enumeration
        # blocks. The error-state UIA dump before the retry is the UI evidence for the actions.
        if ((@($result.after_retry.arp | Select-Object -First 1).DisplayVersion) -ne '1.3.37') {
            throw 'retry did not install 1.3.37'
        }
        if ($result.after_retry.service.status -ne 'Running') { throw 'service is not Running after retry' }
        if ($result.sequence_conflict) { throw 'retry produced UPD_SEQUENCE' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'no MainEngineThread is returning 0 after retry' }
        if (@($result.cache_lines).Count -lt 1) { throw 'retry downloaded the package again (no cache hit in updater.log)' }
        $b = @($result.before.files | Where-Object { $_.name -eq 'config.json' })[0].sha256
        $a = @($result.after_retry.files | Where-Object { $_.name -eq 'config.json' })[0].sha256
        if ($b -ne $a) { throw 'config.json changed after the successful retry' }
    }
    elseif ($Scenario -eq 'busy1618') {
        $deadline = (Get-Date).AddSeconds(180)
        $retry = $null
        do { Start-Sleep 3; $retry = Find-Action $A::RootElement 'Повторить обновление' } while (-not $retry -and (Get-Date) -lt $deadline)
        $result.after = Get-State
        $result.marker = $result.after.marker
        $logPath = Get-MsiLog
        $result.install_log = $logPath
        Step 'after-busy' @{ msi_log = $logPath; marker = $result.marker; msi_return = @($result.msi_return) }
        Save-InstallLog '1618' | Out-Null
        Save-Screen 'after-1618'
        Save-Ui $A::RootElement 'after-1618'
        $result.retry_button = [bool]$retry
        $result.open_log_button = [bool](Find-Action $A::RootElement 'Открыть журнал')
        if (-not $retry) { throw 'UX FAIL: retry button missing after 1618' }
        if ($result.marker -notmatch '"installer_exit_code"\s*:\s*1618') { throw 'MARKER FAIL: installer_exit_code 1618 is not retained' }
        if ($result.marker -notmatch '"outcome"\s*:\s*"busy"') { throw 'MARKER FAIL: outcome is not busy' }
        if ((@($result.after.arp | Select-Object -First 1).DisplayVersion) -ne '1.3.36') { throw 'version changed after 1618' }

        # Release the real mutex and retry the same verified package.
        try { $msiMutex.ReleaseMutex() } catch { }
        try { $msiMutex.Dispose() } catch { }
        $msiMutex = $null
        try { $msiMutexGlobal.ReleaseMutex() } catch { }
        try { $msiMutexGlobal.Dispose() } catch { }
        $msiMutexGlobal = $null
        Step 'msi-mutex-released'
        Invoke-Action $retry 'retry'
        $result.after_retry = Wait-Installed '1.3.37' 600
        $result.updater_log = Read-UpdaterLog
        $result.retry_lines = @($result.updater_log | Where-Object { $_ -match 'retry attempt|cache hit' })
        $result.cache_lines = @($result.updater_log | Where-Object { $_ -match 'package cache hit' })
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        $result.marker_after_retry = $result.after_retry.marker
        Step 'after-retry' @{
            version = (@($result.after_retry.arp | Select-Object -First 1).DisplayVersion)
            service = $result.after_retry.service.status; msi_return = @($result.msi_return)
        }
        if ((@($result.after_retry.arp | Select-Object -First 1).DisplayVersion) -ne '1.3.37') { throw 'retry after 1618 did not install 1.3.37' }
        if ($result.after_retry.service.status -ne 'Running') { throw 'service is not Running after retry' }
        if ($result.sequence_conflict) { throw 'retry produced UPD_SEQUENCE' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'no MainEngineThread is returning 0 after retry' }
    }
    elseif ($Scenario -eq 'install3010') {
        $deadline = (Get-Date).AddMinutes(6)
        $exitObserved = $false
        do {
            Start-Sleep 5
            $logPath = Get-MsiLog
            if ($logPath -and (@($result.msi_return) -match 'returning 3010')) { $exitObserved = $true }
        } while (-not $exitObserved -and (Get-Date) -lt $deadline)
        $result.after = Get-State
        $result.marker = $result.after.marker
        $result.install_log = $logPath
        Step 'after-3010' @{ observed = $exitObserved; msi_log = $logPath; marker = $result.marker; msi_return = @($result.msi_return) }
        Save-InstallLog '3010' | Out-Null
        Save-Screen 'after-3010'
        Save-Ui $A::RootElement 'after-3010'
        if ($lock) { $lock.Dispose(); $lock = $null }
        if (-not $exitObserved) { throw 'BLOCKED: MSI did not return 3010 on this target' }
        if ($result.marker -notmatch '"installer_exit_code"\s*:\s*3010') { throw 'MARKER FAIL: installer_exit_code 3010 is missing' }
        if ($result.marker -notmatch '"reboot_required"\s*:\s*true') { throw 'MARKER FAIL: reboot_required is not true' }
        if ($result.marker -notmatch '"outcome"\s*:\s*"reboot-required"') { throw 'MARKER FAIL: outcome is not reboot-required' }
        if ($result.marker -match '"reported_at"') {
            if ($result.marker -match '"installer_exit_code"\s*:\s*0') { throw 'MARKER FAIL: 3010 was rewritten as exit 0' }
        }
        if ((@($result.after.arp | Select-Object -First 1).DisplayVersion) -ne '1.3.37') { throw '3010 did not install 1.3.37' }
        $result.msi_exit = 3010
    }
    elseif ($Scenario -eq 'forced1603') {
        $deadline = (Get-Date).AddMinutes(5)
        $failed = $false
        do {
            Start-Sleep 5
            $logPath = Get-MsiLog
            if ($logPath -and (@($result.msi_return) -match 'returning 1603')) { $failed = $true }
            $result.marker = (Get-State).marker
            if ($result.marker -match '"installer_exit_code"\s*:\s*1603') { $failed = $true }
        } while (-not $failed -and (Get-Date) -lt $deadline)
        $result.after = Get-State
        $result.marker = $result.after.marker
        $result.install_log = $logPath
        Step 'after-forced' @{ failed = $failed; msi_log = $logPath; marker = $result.marker; msi_return = @($result.msi_return) }
        Save-InstallLog '1603' | Out-Null
        if ($forcedOriginalAcl) { Clear-FileDenyWrite $forcedPath $forcedOriginalAcl; $forcedOriginalAcl = $null }
        Save-Screen 'after-forced'
        Save-Ui $A::RootElement 'after-forced'
        if (-not $failed) { throw 'BLOCKED: no real 1603 was produced by the injected write failure' }
        if ($result.marker -notmatch '"recovery_complete"\s*:\s*true') {
            throw 'BLOCKED: 1603 happened before the CA handshake/recovery; not a rollback proof'
        }
        if ((@($result.after.arp | Select-Object -First 1).DisplayVersion) -ne '1.3.36') { throw 'version changed after a failed installation' }
        if ($result.after.service.status -ne 'Running') { throw "service was not restored: $($result.after.service.status)" }
        $newGui = Wait-NewMiga $proc.Id 180
        if (-not $newGui) { throw 'MIGA GUI was not relaunched after the rollback' }
        Step 'gui-relaunched' @{ pid = $newGui.Id }
        Open-UpdateWindow $newGui.Id
        $retry = Find-Action $A::RootElement 'Повторить обновление'
        $result.retry_button = [bool]$retry
        $result.open_log_button = [bool](Find-Action $A::RootElement 'Открыть журнал')
        Start-Sleep 5
        Save-Screen 'forced-error-state'
        Save-Ui $A::RootElement 'forced-error-state'
        if (-not $retry) { throw 'UX FAIL: retry button missing after a forced 1603' }
        Invoke-Action $retry 'retry'
        $result.after_retry = Wait-Installed '1.3.37' 600
        Save-InstallLog 'retry-1603' | Out-Null
        Save-UpdaterResult
        $result.updater_log = Read-UpdaterLog
        $result.cache_lines = @($result.updater_log | Where-Object { $_ -match 'package cache hit' })
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        Step 'after-retry' @{
            version = (@($result.after_retry.arp | Select-Object -First 1).DisplayVersion)
            service = $result.after_retry.service.status; msi_return = @($result.msi_return)
        }
        if ((@($result.after_retry.arp | Select-Object -First 1).DisplayVersion) -ne '1.3.37') { throw 'retry after 1603 did not install 1.3.37' }
        if ($result.sequence_conflict) { throw 'retry produced UPD_SEQUENCE' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'no MainEngineThread is returning 0 after retry' }
    }
    else { throw "unknown scenario: $Scenario" }

    $result.status = 'PASS'
    Save-Result
    # result.done before the last log line: the harness must be able to collect a finished
    # result even if a later evidence/copy step is blocked by the relaunched GUI session.
    [IO.File]::WriteAllText((Join-Path $base 'result.done'), 'PASS', [Text.UTF8Encoding]::new($false))
    Step 'PASS'
}
catch {
    $result.status = 'FAIL'
    $result.error = $_.Exception.ToString()
    Step 'FAIL' $_.Exception.Message
    try { $result.after = Get-State } catch { }
    try { $result.marker = $result.after.marker } catch { }
    try { Save-Screen 'failure' } catch { }
    try { Save-Ui $A::RootElement 'failure' } catch { }
}
finally {
    if ($lock) { try { $lock.Dispose() } catch { } }
    if ($msiMutex) { try { $msiMutex.ReleaseMutex() } catch { }; try { $msiMutex.Dispose() } catch { } }
    if ($forcedOriginalAcl) { try { Clear-FileDenyWrite $forcedPath $forcedOriginalAcl } catch { } }
    try { Save-Result } catch { }
    # The host collects the whole guest run directory itself; a share copy here is
    # redundant and can block the run (observed with large install logs).
    [IO.File]::WriteAllText((Join-Path $base 'result.done'), [string]$result.status, [Text.UTF8Encoding]::new($false))
    if ($result.status -eq 'PASS') { exit 0 }
    exit 2
}
