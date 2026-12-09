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
$script:logFloor = (Get-Date).AddMinutes(-2)
$script:msiLogName = $null

$result = [ordered]@{
    schema = 1; run_id = $RunId; scenario = $Scenario; status = 'RUNNING'
    started = (Get-Date).ToString('o'); finished = $null
    user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    session = (Get-Process -Id $PID).SessionId
    admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    before = $null; after = $null; after_retry = $null; steps = @()
    screenshots = @(); ui = @(); error = $null
    marker = $null; marker_after_retry = $null
    msi_return = @(); msi_return_first = @(); msi_exit = $null; install_logs = @(); install_log = $null
    retry_button = $null; open_log_button = $null; reboot_button = $null
    updater_log = $null; cache_lines = @(); retry_lines = @(); sequence_conflict = $false
    readiness_ms = $null; new_gui_pid = $null; new_gui_session = $null
    version_before = $null; version_after = $null; version_after_retry = $null
    service_after = $null; service_after_retry = $null
    files_before = @(); files_after = @(); files_after_retry = @()
    lists_before = @(); lists_after = @()
    guard = $null; holder_pid = $null; holder_alive = $null; file_locked = $null; files_in_use = $false; error_dialog = $null
}

function Save-Result {
    # Flat, cycle-free snapshot: the aggregate holds UIA/process objects that can make
    # ConvertTo-Json loop, so only scalars and string arrays are written.
    $result.finished = (Get-Date).ToString('o')
    $o = [ordered]@{}
    foreach ($key in @('schema','run_id','scenario','status','started','user','session','admin',
                       'error','msi_exit','retry_button','open_log_button','reboot_button',
                       'sequence_conflict','readiness_ms','install_ms','new_gui_pid','new_gui_session',
                       'version_before','version_after','version_after_retry',
                       'service_after','service_after_retry','files_in_use','error_dialog','guard','holder_pid','holder_alive','file_locked')) {
        $o[$key] = $result[$key]
    }
    $o.finished = $result.finished
    $o.marker = [string]$result.marker
    $o.marker_after_retry = [string]$result.marker_after_retry
    $o.msi_return = @($result.msi_return | ForEach-Object { [string]$_ })
    $o.msi_return_first = @($result.msi_return_first | ForEach-Object { [string]$_ })
    $o.install_logs = @($result.install_logs | ForEach-Object { [string]$_ })
    $o.install_log = [string]$result.install_log
    $o.cache_lines = @($result.cache_lines | ForEach-Object { [string]$_ })
    $o.retry_lines = @($result.retry_lines | ForEach-Object { [string]$_ })
    $o.screenshots = @($result.screenshots | ForEach-Object { [string]$_ })
    $o.ui = @($result.ui | ForEach-Object { [string]$_ })
    $o.steps = @($result.steps | ForEach-Object { [ordered]@{ at = [string]$_.at; name = [string]$_.name } })
    $o.files_before = @($result.files_before | ForEach-Object { [string]$_ })
    $o.files_after = @($result.files_after | ForEach-Object { [string]$_ })
    $o.files_after_retry = @($result.files_after_retry | ForEach-Object { [string]$_ })
    $o.lists_before = @($result.lists_before | ForEach-Object { [string]$_ })
    $o.lists_after_retry = @($result.lists_after_retry | ForEach-Object { [string]$_ })
    $o.lists_after = @($result.lists_after | ForEach-Object { [string]$_ })
    [IO.File]::WriteAllText($resultPath, ($o | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
}
function Step([string]$Name, $Data = $null) {
    $line = [ordered]@{ at = (Get-Date).ToString('o'); name = $Name; data = $Data }
    $result.steps += $line
    $text = ''
    if ($null -ne $Data) { $text = ' ' + (($Data | Out-String).Trim() -replace "`r?`n", ' ') }
    Add-Content -LiteralPath $log -Value ($line.at + ' ' + $Name + $text) -Encoding UTF8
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
    $files = @('MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json' | ForEach-Object {
        $p = Join-Path 'C:\Program Files\M.I.G.A' $_
        $exists = $false; $hash = $null
        try { $exists = Test-Path $p; if ($exists) { $hash = Get-FileSha $p } } catch { $hash = 'unreadable' }
        [ordered]@{ name = $_; exists = $exists; sha256 = $hash }
    })
    $miga = @(try { Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object Id, SessionId, MainWindowTitle, StartTime } catch { @() })
    $marker = $null
    $mp = 'C:\ProgramData\MIGA\updates\state.json'
    if (Test-Path $mp) { try { $marker = [IO.File]::ReadAllText($mp) } catch { } }
    [ordered]@{
        at = (Get-Date).ToString('o'); arp = $arp
        service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start = "$($svc.StartType)" } } else { $null }
        files = $files; lists = @([ordered]@{ name = 'config.json'; sha256 = Get-FileSha 'C:\Program Files\M.I.G.A\config.json' }); miga = $miga; marker = $marker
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
$migaWin32Source = @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class MigaWin32 {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr hDlg, int id);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    public delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc cb, IntPtr lParam);
    public static IntPtr FindFilesInUseOk(uint pid) {
        IntPtr result = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            if (sb.ToString() != "#32770") return true;
            bool hasKeep = false; IntPtr ok = IntPtr.Zero;
            EnumChildWindows(h, (c, l2) => {
                var t = new StringBuilder(256); GetWindowText(c, t, 256);
                var s = t.ToString();
                if (s.IndexOf("закрывать", StringComparison.OrdinalIgnoreCase) >= 0) hasKeep = true;
                var trimmed = s.Trim().TrimEnd('.');
                if (trimmed.Equals("OK", StringComparison.OrdinalIgnoreCase) || trimmed == "ОК") ok = c;
                return true;
            }, IntPtr.Zero);
            if (hasKeep && ok != IntPtr.Zero) { result = ok; return false; }
            return true;
        }, IntPtr.Zero);
        return result;
    }
    public static IntPtr FindDialog(uint pid) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            if (sb.ToString() == "#32770") { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@
try { Add-Type -TypeDefinition $migaWin32Source -ErrorAction Stop } catch { }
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
        $s = $Element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        $s.Select()
        Step ('selected-' + $Label) @{ auto = $Element.Current.AutomationId; name = $Element.Current.Name }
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
# ---------------------------------------------------------------------------
# MSI journals are scoped to the current run: stale install-<version>.log files
# are removed before every attempt and only files written after $script:logFloor
# may contribute "MainEngineThread is returning" lines.
# ---------------------------------------------------------------------------
function Reset-MsiLogs {
    $dir = 'C:\ProgramData\MIGA\updates'
    Get-ChildItem -LiteralPath $dir -Filter 'install-*.log' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $dir '1.3.37\result.json') -Force -ErrorAction SilentlyContinue
    $result.msi_return = @()
    $script:logFloor = (Get-Date).AddSeconds(-2)
}
function Get-MsiLog {
    $logs = @(Get-ChildItem 'C:\ProgramData\MIGA\updates' -Filter 'install-*.log' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -ge $script:logFloor } | Sort-Object LastWriteTime -Descending)
    foreach ($l in $logs) {
        $hits = @(Select-String -LiteralPath $l.FullName -Pattern 'MainEngineThread is returning' -ErrorAction SilentlyContinue)
        foreach ($h in $hits) {
            if (@($result.msi_return) -notcontains $h.Line.Trim()) { $result.msi_return += $h.Line.Trim() }
        }
        if ($hits.Count -gt 0) { return $l.FullName }
    }
    return $null
}
function Save-InstallLog([string]$Name) {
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
function Wait-MsiExit($Process, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        if (-not (Get-Process -Id $Process.Id -ErrorAction SilentlyContinue)) { return $true }
        Start-Sleep 2
    }
    return $false
}
function Wait-Version([string]$Version, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $state = Get-State
        if ((@($state.arp | Select-Object -First 1).DisplayVersion) -eq $Version) { return $state }
        Start-Sleep 5
    }
    return (Get-State)
}
function Wait-Installed([string]$Version, [int]$Seconds) {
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
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if (-not (Get-Process -Id $MsiProcess.Id -ErrorAction SilentlyContinue)) { break }
        $yes = $null
        try {
            $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
            foreach ($w in $wins) {
                try { if ($w.Current.ProcessId -eq $MsiProcess.Id) { $b = Find-Button $w '^(Да|Yes|OK|ОК|Продолжить)$'; if ($b) { $yes = $b; break } } } catch { }
            }
        } catch { }
        if ($yes) { Invoke-Action $yes 'msi-cancel-confirm' }
        else { try { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') } catch { } }
        Start-Sleep 3
    }
    if (-not (Wait-MsiExit $MsiProcess 20)) {
        Save-Ui $A::RootElement 'msi-cancel-stuck'
        Save-Screen 'msi-cancel-stuck'
        throw 'MSI did not exit after a real cancel action'
    }
    Step 'msi-cancelled'
}
# FilesInUse: keep applications open so the installer schedules the replacement for the
# next reboot and returns 3010.
function Confirm-FilesInUseOk([int]$MsiPid) {
    # UIA cannot reach the FilesInUse OK button; the dialog is a plain Win32 #32770 window,
    # so the button is pressed through its control id (IDOK = 1).
    $ok = [MigaWin32]::FindFilesInUseOk([uint32]$MsiPid)
    if ($ok -ne [IntPtr]::Zero) {
        [void][MigaWin32]::PostMessage($ok, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
        Start-Sleep 1
        [void][MigaWin32]::PostMessage($ok, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
        Step 'files-in-use-ok-clicked' @{ ok = $ok.ToInt64() }
        return $true
    }
    $hwnd = [MigaWin32]::FindDialog([uint32]$MsiPid)
    if ($hwnd -eq [IntPtr]::Zero) { Step 'files-in-use-no-dialog-window'; return $false }
    $ok = [MigaWin32]::GetDlgItem($hwnd, 1)
    if ($ok -eq [IntPtr]::Zero) { Step 'files-in-use-no-idok'; return $false }
    $enabled = [MigaWin32]::IsWindowEnabled($ok)
    [void][MigaWin32]::PostMessage($ok, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
    Start-Sleep 1
    [void][MigaWin32]::PostMessage($hwnd, 0x0111, [IntPtr]1, [IntPtr]::Zero)
    Step 'files-in-use-confirmed' @{ hwnd = $hwnd.ToInt64(); ok = $ok.ToInt64(); enabled = $enabled }
    return $true
}
function Invoke-FilesInUse([int]$MsiPid, [int]$Seconds = 240) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        if (-not (Get-Process -Id $MsiPid -ErrorAction SilentlyContinue)) { return $false }
        $win = Find-TopWindow $MsiPid
        if (-not $win) { Start-Sleep 2; continue }
        $lines = ''
        try {
            $all = $win.FindAll($T::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
            foreach ($n in $all) { try { $lines += ' ' + $n.Current.Name } catch { } }
        } catch { }
        if ($lines -match 'Не закрывать|Do not close|перегруз|reboot') {
            $result.files_in_use = $true
            Save-Ui $win 'files-in-use'
            Save-Screen 'files-in-use'
            # The FilesInUse dialog may be a separate top-level window: find the window that
            # actually contains the "do not close" option, select it and press that window's OK.
            $dialog = $null; $keep = $null
            try {
                $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
                foreach ($w in $wins) {
                    try { if ($w.Current.ProcessId -eq $MsiPid) { $c = Find-Action $w 'Не закрывать|Do not close|Может потребоваться перезагрузка'; if ($c) { $dialog = $w; $keep = $c; break } } } catch { }
                }
            } catch { }
            if (-not $dialog) { $dialog = $win }
            if ($keep) {
                try { $keep.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() } catch { }
                Invoke-Action $keep 'files-in-use-keep'
            } else { try { $dialog.SetFocus(); [System.Windows.Forms.SendKeys]::SendWait('{DOWN}{DOWN}') } catch { } }
            Start-Sleep 2
            [void](Confirm-FilesInUseOk $MsiPid)
            $ok = Find-Button $dialog '^(OK|ОК|Да|Yes)$'
            if ($ok) { Invoke-Action $ok 'files-in-use-ok' }
            else { try { $dialog.SetFocus(); [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') } catch { } }
            return $true
        }
        Start-Sleep 2
    }
    return $false
}
# Generic MSI error dialog (for example a failed file write): one retry, then cancel to
# force the rollback and the 1603 exit code.
function Invoke-MsiErrorDialog([int]$MsiPid, [int]$Seconds = 300) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        if (-not (Get-Process -Id $MsiPid -ErrorAction SilentlyContinue)) { return }
        $win = Find-TopWindow $MsiPid
        if (-not $win) { Start-Sleep 2; continue }
        $cancel = Find-Button $win '^(Отмена|Cancel|Закрыть|Close)$'
        if ($cancel) {
            $result.error_dialog = 'cancel'
            Save-Ui $win 'msi-error-cancel'
            Save-Screen 'msi-error-cancel'
            Invoke-Action $cancel 'msi-error-cancel'
            Start-Sleep 3
            continue
        }
        Start-Sleep 2
    }
}
function Clear-RebootPending {
    foreach ($key in @(
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired',
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending')) {
        try { Remove-Item -Path $key -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    }
    try { Remove-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -Force -ErrorAction SilentlyContinue } catch { }
}
function Start-FileHolder([string]$Path, [int]$Seconds = 900) {
    # The holder retries opening the target for up to two minutes: the service still owns
    # miga_client.exe when the scenario starts, and the real lock is acquired once the app
    # stops the service. The path is embedded, and every attempt/exception is written to
    # holder.log so an exit is never silent.
    $exe = Join-Path $work 'MigaFileHolder.exe'
    $holderLog = Join-Path $work 'holder.log'
    Remove-Item -LiteralPath $holderLog -Force -ErrorAction SilentlyContinue
    $literal = $Path.Replace('\', '\\').Replace('"', '\"')
    $logLiteral = $holderLog.Replace('\', '\\').Replace('"', '\"')
    $source = 'using System; using System.IO; using System.Threading; ' +
        'public class MigaFileHolderProgram { public static void Main() { ' +
        'var log = "' + $logLiteral + '"; var path = "' + $literal + '"; ' +
        'try { for (var i = 0; i < 120; i++) { try { ' +
        'var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); ' +
        'File.WriteAllText(log, "locked " + DateTime.UtcNow.ToString("o")); ' +
        'Thread.Sleep(' + [string]($Seconds * 1000) + '); s.Dispose(); return; ' +
        '} catch (Exception e) { File.WriteAllText(log, "wait " + e.GetType().Name + ": " + e.Message); Thread.Sleep(1000); } } ' +
        'File.WriteAllText(log, "failed: no lock"); } catch (Exception e) { File.WriteAllText(log, "fatal " + e); } } }'
    Add-Type -TypeDefinition $source -OutputAssembly $exe -OutputType ConsoleApplication -ErrorAction Stop
    $holder = Start-Process -FilePath $exe -PassThru
    Start-Sleep 3
    $alive = -not $holder.HasExited
    $text = if (Test-Path $holderLog) { (Get-Content -LiteralPath $holderLog -Raw) } else { '' }
    $locked = $text -match '^locked'
    $result.holder_pid = $holder.Id
    $result.holder_alive = $alive
    $result.file_locked = $locked
    Step 'file-holder' @{ pid = $holder.Id; path = $Path; alive = $alive; locked = $locked; log = $text }
    if (-not $alive) { throw ("file holder exited immediately: " + $text) }
    return $holder
}
function Set-DirectoryDenyWrite([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $rights = [System.Security.AccessControl.FileSystemRights]'CreateFiles, DeleteSubdirectoriesAndFiles'
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        'Everyone', $rights, 'None', 'None', 'Deny')))
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function ReadinessMs([DateTimeOffset]$Since) {
    # Readiness: from the CA handshake of this attempt to the recovery host's
    # "recovery ready" line (the same metric as the accepted CONTROL of the previous pair).
    $handshake = $null
    foreach ($line in @(Read-UpdaterLog)) {
        if (-not $handshake -and $line -match 'CA handshake received') {
            $stamp = ($line -split ' ')[0..1] -join ' '
            try { $ts = [DateTimeOffset]::Parse($stamp) } catch { continue }
            if ($ts -ge $Since.AddSeconds(-30)) { $handshake = $ts }
        }
        if ($handshake -and $line -match 'recovery ready') {
            $stamp = ($line -split ' ')[0..1] -join ' '
            try { $ts = [DateTimeOffset]::Parse($stamp) } catch { continue }
            if ($ts -ge $handshake) { return [int]($ts - $handshake).TotalMilliseconds }
        }
    }
    return $null
}
function InstallMs([DateTimeOffset]$Since) {
    $handshake = $null
    foreach ($line in @(Read-UpdaterLog)) {
        if ($line -match 'handshake complete; closing the GUI') {
            $stamp = ($line -split ' ')[0..1] -join ' '
            try { $ts = [DateTimeOffset]::Parse($stamp) } catch { continue }
            if ($ts -ge $Since.AddSeconds(-2)) { $handshake = $ts }
        }
        if ($handshake -and $line -match 'updater started channel=') {
            $stamp = ($line -split ' ')[0..1] -join ' '
            try { $ts = [DateTimeOffset]::Parse($stamp) } catch { continue }
            if ($ts -ge $handshake) { return [int]($ts - $handshake).TotalMilliseconds }
        }
    }
    return $null
}

$lock = $null
$holder = $null
$forcedOriginalAcl = $null
$forcedPath = $null
$guardProcess = $null
try {
    Step 'start' @{ scenario = $Scenario; session = $result.session; admin = $result.admin }
    if (-not $result.admin -or $result.session -eq 0) { throw 'elevated interactive session required' }
    Reset-MsiLogs
    Clear-RebootPending
    $result.before = Get-State
    $result.version_before = @($result.before.arp | Select-Object -First 1).DisplayVersion
    $result.files_before = @($result.before.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
    $result.lists_before = @($result.before.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
    $result.marker = $result.before.marker
    Save-Result

    if ($Scenario -eq 'install3010') {
        # The holder must not be this PowerShell process: it would appear in the Restart
        # Manager list together with the scenario process. A separate holder executable is used.
        $holder = Start-FileHolder 'C:\Program Files\M.I.G.A\miga_client.exe'
    }
    if ($Scenario -eq 'forced1603') {
        $forcedPath = 'C:\Program Files\M.I.G.A\miga_client.exe'
        if (-not (Test-Path -LiteralPath $forcedPath)) { throw ('forced path missing: ' + $forcedPath) }
        # A directory-wide deny hangs the installer without any dialog. A deny on the single
        # payload file makes msiexec report the write failure and offer Retry/Cancel.
        $forcedOriginalAcl = Get-Acl -LiteralPath $forcedPath
        $denyRights = [System.Security.AccessControl.FileSystemRights]'Write, Delete'
        $forcedOriginalAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
            'Everyone', $denyRights, 'None', 'None', 'Deny')))
        Set-Acl -LiteralPath $forcedPath -AclObject $forcedOriginalAcl
        Step 'forced-injection' @{ path = $forcedPath; rule = 'Everyone deny write+delete on miga_client.exe' }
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

    if ($Scenario -eq 'busy1618') {
        # A real second InstallExecute: the guard MSI runs a 150-second custom action inside
        # its transaction, so the installer mutex is held by an actual installation.
        $guardDir = 'C:\Users\pultqa\AppData\Local\Temp\MigaGuard'
        New-Item -ItemType Directory -Force -Path $guardDir | Out-Null
        $guardMsi = Join-Path $guardDir 'MigaQaGuard.msi'
        $guardProcess = Start-Process 'C:\Windows\System32\msiexec.exe' `
            -ArgumentList ('/i "' + $guardMsi + '" /qn /l*v "' + (Join-Path $guardDir 'guard.log') + '"') -PassThru
        $result.guard = $guardProcess.Id
        Step 'guard-started' @{ pid = $guardProcess.Id; msi = $guardMsi }
        # Wait until the guard is inside InstallExecute (the CA has started).
        $deadline = (Get-Date).AddSeconds(60)
        $inTransaction = $false
        do {
            Start-Sleep 2
            if (Test-Path (Join-Path $guardDir 'guard.log')) {
                $hits = @(Select-String -LiteralPath (Join-Path $guardDir 'guard.log') -Pattern 'InstallInitialize|HoldTransaction' -ErrorAction SilentlyContinue)
                if ($hits.Count -gt 0) { $inTransaction = $true }
            }
        } while (-not $inTransaction -and (Get-Date) -lt $deadline)
        if (-not $inTransaction) { throw 'guard installer did not reach InstallExecute' }
        Step 'guard-in-transaction'
    }

        $result.msi_return_first = @($result.msi_return)
    Reset-MsiLogs
    $confirmAt = Get-Date
    Invoke-Element $install 'install'
    Start-Sleep 2
    $confirm = Find-TopWindow $proc.Id 'MIGA'
    if ($confirm) {
        Save-Ui $confirm 'confirm'
        $btn = Find-Button $confirm '^(OK|Да|Установить|Обновить|Yes|Continue|Скачать и установить)$'
        if ($btn) { Invoke-Element $btn 'confirm' } else { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
    } else { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
    $confirmAt = Get-Date
    Start-Sleep 2

    if ($Scenario -eq 'control') {
        $state = Wait-Installed '1.3.37' 600
        $result.readiness_ms = ReadinessMs $confirmAt
        $result.install_ms = InstallMs $confirmAt
        $result.after = $state
        $result.version_after = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after = $state.service.status
        $result.files_after = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker = $state.marker
        Save-InstallLog 'control' | Out-Null
        Save-UpdaterResult
        $result.updater_log = Read-UpdaterLog
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        $newGui = Wait-NewMiga $proc.Id 120
        if ($newGui) { $result.new_gui_pid = $newGui.Id; $result.new_gui_session = $newGui.SessionId }
        Step 'control-result' @{
            version = $result.version_after; service = $result.service_after
            readiness_ms = $result.readiness_ms; new_gui = $result.new_gui_pid
            msi_return = @($result.msi_return)
        }
        Save-Screen 'control-after'
        if ($result.version_after -ne '1.3.37') { throw 'control: 1.3.37 was not installed' }
        if ($result.service_after -ne 'Running') { throw 'control: service is not Running' }
        if ($result.sequence_conflict) { throw 'control: UPD_SEQUENCE present' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'control: no MainEngineThread is returning 0' }
        if ($result.readiness_ms -eq $null) { throw 'control: readiness was not measured' }
        if ($result.readiness_ms -ge 30000) { throw "control: readiness $($result.readiness_ms) ms is not below 30000 ms" }
        if (-not $result.new_gui_pid) { throw 'control: new GUI was not observed' }
        if ($result.new_gui_session -ne 1) { throw "control: new GUI session $($result.new_gui_session)" }
        if ($result.marker -and ($result.marker -match '"recovery_complete"\s*:\s*false')) { throw 'control: recovery did not complete' }
        $b = @($result.files_before | Where-Object { $_ -like 'config.json=*' })[0]
        $a = @($result.files_after | Where-Object { $_ -like 'config.json=*' })[0]
        if ($b -ne $a) { throw 'control: config.json changed' }
    }
    elseif ($Scenario -eq 'cancel1602') {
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
        $state = Get-State
        $result.after = $state
        $result.version_after = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after = $state.service.status
        $result.files_after = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker = $state.marker
        $result.install_log = Get-MsiLog
        Save-InstallLog '1602' | Out-Null
        Step 'after-cancel' @{ exit_1602 = [bool](@($result.msi_return) -match 'returning 1602') }
        Save-Screen 'after-1602'
        Save-Ui $A::RootElement 'after-1602'
        $retry = Find-Id $A::RootElement 'RetryButton' 20
        $openLog = Find-Id $A::RootElement 'OpenLogButton' 10
        $result.retry_button = [bool]$retry
        $result.open_log_button = [bool]$openLog
        Step 'retry-controls' @{ retry = [bool]$retry; open_log = [bool]$openLog }
        if (-not $retry) { throw 'UX FAIL: retry button missing after 1602' }
        if (-not $openLog) { throw 'UX FAIL: open-log button missing after 1602' }
        if ($result.marker -notmatch '"installer_exit_code"\s*:\s*1602') { throw 'MARKER FAIL: installer_exit_code 1602 is not retained' }
        if ($result.marker -notmatch '"outcome"\s*:\s*"cancelled"') { throw 'MARKER FAIL: outcome is not cancelled' }
        if ($result.version_after -ne '1.3.36') { throw 'version changed after a cancelled installation' }
        foreach ($file in 'MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json') {
            $b = @($result.files_before | Where-Object { $_ -like ($file + '=*') })[0]
            $a = @($result.files_after | Where-Object { $_ -like ($file + '=*') })[0]
            if ($b -ne $a) { throw "file changed after cancel: $file" }
        }
        if ($result.service_after -ne 'Running') { throw "service is not Running after cancel: $($result.service_after)" }

        Reset-MsiLogs
        Invoke-Action $retry 'retry'
        Step 'retry-clicked'
        Save-Screen 'retry-clicked'
        $state = Wait-Installed '1.3.37' 600
        $result.after_retry = $state
        $result.version_after_retry = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after_retry = $state.service.status
        $result.files_after_retry = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after_retry = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker_after_retry = $state.marker
        Save-InstallLog 'retry' | Out-Null
        Save-UpdaterResult
        $result.updater_log = Read-UpdaterLog
        $result.retry_lines = @($result.updater_log | Where-Object { $_ -match 'retry attempt|cache hit' })
        $result.cache_lines = @($result.updater_log | Where-Object { $_ -match 'package cache hit' })
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        Step 'after-retry' @{
            version = $result.version_after_retry; service = $result.service_after_retry
            cache_hits = @($result.cache_lines).Count; msi_return = @($result.msi_return)
        }
        if ($result.version_after_retry -ne '1.3.37') { throw 'retry did not install 1.3.37' }
        if ($result.service_after_retry -ne 'Running') { throw 'service is not Running after retry' }
        if ($result.sequence_conflict) { throw 'retry produced UPD_SEQUENCE' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'no MainEngineThread is returning 0 after retry' }
        if (@($result.cache_lines).Count -lt 1) { throw 'retry downloaded the package again (no cache hit)' }
        $b = @($result.files_before | Where-Object { $_ -like 'config.json=*' })[0]
        $a = @($result.files_after_retry | Where-Object { $_ -like 'config.json=*' })[0]
        if ($b -ne $a) { throw 'config.json changed after the successful retry' }
    }
    elseif ($Scenario -eq 'busy1618') {
        $deadline = (Get-Date).AddSeconds(180)
        $retry = $null
        do { Start-Sleep 3; $retry = Find-Id $A::RootElement 'RetryButton' 20 } while (-not $retry -and (Get-Date) -lt $deadline)
        $state = Get-State
        $result.after = $state
        $result.version_after = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after = $state.service.status
        $result.files_after = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker = $state.marker
        Save-InstallLog '1618' | Out-Null
        Step 'after-busy' @{ marker = $result.marker; msi_return = @($result.msi_return); guard = $result.guard }
        Save-Screen 'after-1618'
        Save-Ui $A::RootElement 'after-1618'
        $result.retry_button = [bool]$retry
        $result.open_log_button = [bool](Find-Id $A::RootElement 'OpenLogButton' 10)
        if (-not $retry) { throw 'UX FAIL: retry button missing after 1618' }
        # The busy state is either a real 1618 exit code or the busy outcome recorded when a
        # live msiexec waited for another installation's mutex (no exit code in that case).
        $marker1618 = $result.marker -match '"installer_exit_code"\s*:\s*1618'
        $markerBusy = $result.marker -match '"outcome"\s*:\s*"busy"'
        if (-not $marker1618 -and -not $markerBusy) { throw 'MARKER FAIL: neither 1618 nor busy is retained' }
        if (-not $markerBusy) { throw 'MARKER FAIL: outcome is not busy' }
        if ($result.version_after -ne '1.3.36') { throw 'version changed after 1618' }
        $uiText = ''
        foreach ($dump in @($result.ui)) {
            if ($dump -like '*after-1618.txt') { $uiText = (Get-Content -LiteralPath $dump -Raw -Encoding UTF8) }
        }
        if ($uiText -notmatch 'занята') { throw 'UX FAIL: busy message is missing after 1618' }

        # Release the real second installation, wait until its transaction is gone, then
        # retry the same package. A guard killed mid-transaction can keep the installer
        # mutex for a while, so the retry is repeated until 1.3.37 is installed.
        if ($guardProcess) { Stop-Process -Id $guardProcess.Id -Force -ErrorAction SilentlyContinue }
        $deadline = (Get-Date).AddSeconds(90)
        do {
            Start-Sleep 5
            $foreign = @(Get-Process msiexec -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $guardProcess.Id })
        } while ($foreign.Count -gt 0 -and (Get-Date) -lt $deadline)
        Start-Sleep 10
        $result.msi_return_first = @($result.msi_return)
        $state = Get-State
        for ($attempt = 1; $attempt -le 3; $attempt++) {
            if ((@($state.arp | Select-Object -First 1).DisplayVersion) -eq '1.3.37') { break }
            $retry = Find-Id $A::RootElement 'RetryButton' 20
            if (-not $retry) { break }
            Reset-MsiLogs
            Invoke-Action $retry 'retry'
            $state = Wait-Installed '1.3.37' 240
            Step 'retry-attempt' @{ attempt = $attempt; version = (@($state.arp | Select-Object -First 1).DisplayVersion) }
        }
        $result.after_retry = $state
        $result.version_after_retry = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after_retry = $state.service.status
        $result.files_after_retry = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after_retry = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker_after_retry = $state.marker
        Save-InstallLog 'retry-1618' | Out-Null
        Save-UpdaterResult
        $result.updater_log = Read-UpdaterLog
        $result.cache_lines = @($result.updater_log | Where-Object { $_ -match 'package cache hit' })
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        Step 'after-retry' @{
            version = $result.version_after_retry; service = $result.service_after_retry
            msi_return = @($result.msi_return); cache_hits = @($result.cache_lines).Count
        }
        if ($result.version_after_retry -ne '1.3.37') { throw 'retry after 1618 did not install 1.3.37' }
        if ($result.service_after_retry -ne 'Running') { throw 'service is not Running after retry' }
        if ($result.sequence_conflict) { throw 'retry produced UPD_SEQUENCE' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'no MainEngineThread is returning 0 after retry' }
        $b = @($result.files_before | Where-Object { $_ -like 'config.json=*' })[0]
        $a = @($result.files_after_retry | Where-Object { $_ -like 'config.json=*' })[0]
        if ($b -ne $a) { throw 'config.json changed after the successful retry' }
    }
    elseif ($Scenario -eq 'install3010') {
        $exitObserved = $false
        $deadline = (Get-Date).AddMinutes(8)
        do {
            Start-Sleep 5
            $msi = Get-Process msiexec -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $proc.SessionId } | Select-Object -First 1
            if ($msi) { Invoke-FilesInUse $msi.Id 5 | Out-Null }
            $msiLog = Get-MsiLog
            if ($msiLog -and (@($result.msi_return) -match 'returning 3010')) { $exitObserved = $true }
            if ($state -and $result.marker -match '"installer_exit_code"\s*:\s*3010') { $exitObserved = $true }
            if (-not $exitObserved) { $state = Get-State; $result.marker = $state.marker }
        } while (-not $exitObserved -and (Get-Date) -lt $deadline)
        $state = Get-State
        $result.after = $state
        $result.version_after = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after = $state.service.status
        $result.files_after = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker = $state.marker
        Save-InstallLog '3010' | Out-Null
        $holderLog = Join-Path $work 'holder.log'
        if (Test-Path $holderLog) {
            $holderText = (Get-Content -LiteralPath $holderLog -Raw)
            $result.file_locked = $holderText -match '^locked'
            Step 'holder-after-install' @{ log = $holderText }
        }
        Step 'after-3010' @{ observed = $exitObserved; files_in_use = $result.files_in_use; locked = $result.file_locked; msi_return = @($result.msi_return) }
        Save-Screen 'after-3010'
        Save-Ui $A::RootElement 'after-3010'
        if (-not $exitObserved) { throw 'BLOCKED: MSI did not return 3010 on this target' }
        if (-not (@($result.msi_return) -match 'returning 3010')) { throw 'MARKER FAIL: no MainEngineThread is returning 3010' }
        if ($result.marker -notmatch '"installer_exit_code"\s*:\s*3010') { throw 'MARKER FAIL: installer_exit_code 3010 missing' }
        if ($result.marker -notmatch '"reboot_required"\s*:\s*true') { throw 'MARKER FAIL: reboot_required is not true' }
        if ($result.marker -notmatch '"outcome"\s*:\s*"reboot-required"') { throw 'MARKER FAIL: outcome is not reboot-required' }
        if ($result.version_after -ne '1.3.37') { throw '3010 did not install 1.3.37' }
        # The relaunched GUI must show the pending reboot and must not offer a retry.
        $newGui = Wait-NewMiga $proc.Id 180
        if (-not $newGui) { throw '3010: GUI was not relaunched' }
        $result.new_gui_pid = $newGui.Id
        $result.new_gui_session = $newGui.SessionId
        Open-UpdateWindow $newGui.Id
        Save-Screen 'after-3010-window'
        Save-Ui $A::RootElement 'after-3010-window'
        $text = ''
        foreach ($dump in @($result.ui)) {
            if ($dump -like '*after-3010-window.txt') { $text = (Get-Content -LiteralPath $dump -Raw -Encoding UTF8) }
        }
        $retry = Find-Id $A::RootElement 'RetryButton' 20
        $result.retry_button = [bool]$retry
        if ($retry) { throw 'UX FAIL: retry is offered for a reboot-required result' }
        if ($text -notmatch 'перезагруз') { throw 'UX FAIL: pending reboot message is missing' }
        $result.msi_exit = 3010
    }
    elseif ($Scenario -eq 'forced1603') {
        $failed = $false
        $deadline = (Get-Date).AddMinutes(6)
        do {
            Start-Sleep 5
            $msi = Get-Process msiexec -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $proc.SessionId } | Select-Object -First 1
            if ($msi) { Invoke-MsiErrorDialog $msi.Id 5 | Out-Null }
            $msiLog = Get-MsiLog
            if ($msiLog -and (@($result.msi_return) -match 'returning 1603')) { $failed = $true }
            if (-not $failed) { $result.marker = (Get-State).marker; if ($result.marker -match '"installer_exit_code"\s*:\s*1603') { $failed = $true } }
        } while (-not $failed -and (Get-Date) -lt $deadline)
        $state = Get-State
        $result.after = $state
        $result.version_after = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after = $state.service.status
        $result.files_after = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker = $state.marker
        Save-InstallLog '1603' | Out-Null
        Step 'after-forced' @{ failed = $failed; error_dialog = $result.error_dialog; msi_return = @($result.msi_return) }
        if ($forcedOriginalAcl) { Set-Acl -LiteralPath $forcedPath -AclObject $forcedOriginalAcl; $forcedOriginalAcl = $null }
        Save-Screen 'after-forced'
        if (-not $failed) { throw 'BLOCKED: no real 1603 was produced by the injected write failure' }
        if (-not (@($result.msi_return) -match 'returning 1603')) { throw 'MARKER FAIL: no MainEngineThread is returning 1603' }
        if ($result.marker -notmatch '"recovery_complete"\s*:\s*true') { throw 'BLOCKED: 1603 happened before the CA handshake/recovery; not a rollback proof' }
        if ($result.version_after -ne '1.3.36') { throw 'version changed after a failed installation' }
        if ($result.service_after -ne 'Running') { throw "service was not restored: $($result.service_after)" }
        foreach ($file in 'MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json') {
            $b = @($result.files_before | Where-Object { $_ -like ($file + '=*') })[0]
            $a = @($result.files_after | Where-Object { $_ -like ($file + '=*') })[0]
            if ($b -ne $a) { throw "file changed after rollback: $file" }
        }
        $newGui = Wait-NewMiga $proc.Id 180
        if (-not $newGui) { throw 'MIGA GUI was not relaunched after the rollback' }
        Step 'gui-relaunched' @{ pid = $newGui.Id }
        Open-UpdateWindow $newGui.Id
        $retry = Find-Id $A::RootElement 'RetryButton' 20
        $result.retry_button = [bool]$retry
        $result.open_log_button = [bool](Find-Id $A::RootElement 'OpenLogButton' 10)
        Save-Screen 'forced-error-state'
        Save-Ui $A::RootElement 'forced-error-state'
        if (-not $retry) { throw 'UX FAIL: retry button missing after a forced 1603' }
        $result.msi_return_first = @($result.msi_return)
        Reset-MsiLogs
        Invoke-Action $retry 'retry'
        $state = Wait-Installed '1.3.37' 600
        $result.after_retry = $state
        $result.version_after_retry = @($state.arp | Select-Object -First 1).DisplayVersion
        $result.service_after_retry = $state.service.status
        $result.files_after_retry = @($state.files | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.lists_after_retry = @($state.lists | ForEach-Object { [string]$_.name + '=' + [string]$_.sha256 })
        $result.marker_after_retry = $state.marker
        Save-InstallLog 'retry-1603' | Out-Null
        Save-UpdaterResult
        $result.updater_log = Read-UpdaterLog
        $result.cache_lines = @($result.updater_log | Where-Object { $_ -match 'package cache hit' })
        $result.sequence_conflict = [bool](@($result.updater_log | Where-Object { $_ -match 'UPD_SEQUENCE' }))
        Step 'after-retry' @{
            version = $result.version_after_retry; service = $result.service_after_retry
            msi_return = @($result.msi_return); cache_hits = @($result.cache_lines).Count
        }
        if ($result.version_after_retry -ne '1.3.37') { throw 'retry after 1603 did not install 1.3.37' }
        if ($result.service_after_retry -ne 'Running') { throw 'service is not Running after retry' }
        if ($result.sequence_conflict) { throw 'retry produced UPD_SEQUENCE' }
        if (-not (@($result.msi_return) -match 'returning 0')) { throw 'no MainEngineThread is returning 0 after retry' }
        $b = @($result.files_before | Where-Object { $_ -like 'config.json=*' })[0]
        $a = @($result.files_after_retry | Where-Object { $_ -like 'config.json=*' })[0]
        if ($b -ne $a) { throw 'config.json changed after the successful retry' }
    }
    else { throw "unknown scenario: $Scenario" }

    $result.status = 'PASS'
    Save-Result
    [IO.File]::WriteAllText((Join-Path $base 'result.done'), 'PASS', [Text.UTF8Encoding]::new($false))
    Step 'PASS'
}
catch {
    $result.status = 'FAIL'
    $result.error = $_.Exception.ToString() + ' AT ' + $_.InvocationInfo.PositionMessage
    Step 'FAIL' $_.Exception.Message
    try { $result.after = Get-State } catch { }
    try { if ($result.after) { $result.marker = $result.after.marker; $result.version_after = @($result.after.arp | Select-Object -First 1).DisplayVersion; $result.service_after = $result.after.service.status } } catch { }
    try { Save-Screen 'failure' } catch { }
    try { Save-Ui $A::RootElement 'failure' } catch { }
}
finally {
    if ($lock) { try { $lock.Dispose() } catch { } }
    if ($holder) { try { Stop-Process -Id $holder.Id -Force -ErrorAction SilentlyContinue } catch { } }
    if ($guardProcess) { try { Stop-Process -Id $guardProcess.Id -Force -ErrorAction SilentlyContinue } catch { } }
    if ($forcedOriginalAcl) { try { Set-Acl -LiteralPath $forcedPath -AclObject $forcedOriginalAcl } catch { } }
    # A 3010 injection must not leak a pending-reboot signal into the next run.
    if ($Scenario -eq 'install3010') { Clear-RebootPending }
    try { Save-Result } catch { }
    [IO.File]::WriteAllText((Join-Path $base 'result.done'), [string]$result.status, [Text.UTF8Encoding]::new($false))
    if ($result.status -eq 'PASS') { exit 0 }
    exit 2
}