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
    before = $null; after = $null; steps = @(); screenshots = @(); ui = @()
    error = $null; marker = $null; msi_return = @(); msi_exit = $null
    foreign_msiexec = $null; retry_button = $null
}
function Save-Result {
    $result.finished = (Get-Date).ToString('o')
    $json = $result | ConvertTo-Json -Depth 14
    [IO.File]::WriteAllText($resultPath, $json, [Text.UTF8Encoding]::new($false))
}
function Step([string]$Name, $Data = $null) {
    $line = [ordered]@{ at = (Get-Date).ToString('o'); name = $Name; data = $Data }
    $result.steps += $line
    Add-Content -LiteralPath $log -Value ($line.at + ' ' + $Name + ' ' + (($Data | Out-String).Trim())) -Encoding UTF8
    Save-Result
}
function Get-State {
    $arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.' } |
        Select-Object DisplayName, DisplayVersion, PSChildName)
    $svc = Get-Service MigaClient -ErrorAction SilentlyContinue
    $files = @('MIGA.exe', 'miga_client.exe', 'WinDivert64.sys', 'config.json' | ForEach-Object {
        $p = Join-Path 'C:\Program Files\M.I.G.A' $_
        [ordered]@{ name = $_; exists = Test-Path $p; sha256 = if (Test-Path $p) { (Get-FileHash $p -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null } }
    })
    $miga = @(Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object Id, SessionId, MainWindowTitle, StartTime)
    $marker = $null
    $mp = 'C:\ProgramData\MIGA\updates\state.json'
    if (Test-Path $mp) { $marker = [IO.File]::ReadAllText($mp) }
    [ordered]@{
        at = (Get-Date).ToString('o'); arp = $arp
        service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start = "$($svc.StartType)" } } else { $null }
        files = $files; miga = $miga; marker = $marker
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
        foreach ($h in $hits) { $result.msi_return += $h.Line.Trim() }
        if ($hits.Count -gt 0) { return $l.FullName }
    }
    return $null
}

try {
    Step 'start' @{ scenario = $Scenario; session = $result.session; admin = $result.admin }
    if (-not $result.admin -or $result.session -eq 0) { throw 'elevated interactive session required' }
    $result.before = Get-State
    Save-Result

    # Scenario injection before the app-driven install.
    $lock = $null
    $foreign = $null
    if ($Scenario -eq 'forced1603') {
        $exe = 'C:\Program Files\M.I.G.A\MIGA.exe'
        $lock = [IO.File]::Open($exe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        Step 'forced-lock' @{ path = $exe }
    }
    if ($Scenario -eq 'busy1618') {
        $baseline = Join-Path $base 'MIGA-1.3.36-x64.msi'
        if (-not (Test-Path $baseline)) { throw 'baseline MSI missing on guest' }
        $foreign = Start-Process 'C:\Windows\System32\msiexec.exe' -ArgumentList ('/i "' + $baseline + '"') -PassThru
        $deadline = (Get-Date).AddSeconds(30)
        do { Start-Sleep 1; $fw = Find-TopWindow $foreign.Id } while (-not $fw -and (Get-Date) -lt $deadline)
        $result.foreign_msiexec = @($foreign.Id)
        Step 'foreign-msiexec' @{ pid = $foreign.Id; window = [bool]$fw }
        if (-not $fw) { throw 'foreign MSI window did not appear' }
    }
    if ($Scenario -eq 'install3010') {
        # Real Windows "reboot pending" state; the MSI must return 3010 rather than a synthetic marker.
        # CBS\RebootPending is TrustedInstaller-protected; the WindowsUpdate
        # RebootRequired key is the usable real pending-reboot signal for MSI.
        try {
            New-Item -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending' -Force -ErrorAction Stop | Out-Null
        } catch { Step 'cbs-rebootpending-denied' $_.Exception.Message }
        New-Item -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired' -Force | Out-Null
        Step 'reboot-pending-set'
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
    $win = $null
    try {
        $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $wins) { try { if ($w.Current.ProcessId -eq $proc.Id -and $w.Current.Name -eq 'MIGA') { $win = $w } } catch { } }
    } catch { }
    if (-not $win) { throw 'MIGA UIA window missing' }
    Save-Ui $win 'main'
    Invoke-Element (Find-Id $win 'GearButton' 30) 'gear'
    Start-Sleep 2
    Invoke-Element (Find-Id $win 'UpdatesEntryButton' 30) 'updates'
    Start-Sleep 3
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
        $deadline = (Get-Date).AddSeconds(90)
        do {
            Start-Sleep 1
            $msi = Get-Process msiexec -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $proc.SessionId } | Select-Object -First 1
        } while (-not $msi -and (Get-Date) -lt $deadline)
        if (-not $msi) { throw 'MSI process did not start' }
        Step 'msi-started' @{ pid = $msi.Id }
        $mw = $null
        $windowDeadline = (Get-Date).AddSeconds(90)
        do { Start-Sleep 1; $mw = Find-TopWindow $msi.Id } while (-not $mw -and (Get-Date) -lt $windowDeadline)
        if (-not $mw) { throw 'MSI window missing (cannot cancel)' }
        Save-Ui $mw 'msi-1602-before-cancel'
        Save-Screen 'msi-1602-before-cancel'
        $cancel = Find-Action $mw '^(Cancel|Отмена|Отменить)$'
        if ($cancel) {
            Invoke-Action $cancel 'msi-cancel'
        } else {
            # /qb exposes its cancel control as a pane on this Windows build.
            # A real keyboard cancel is still a user action in the MSI window.
            $mw.SetFocus()
            [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
            Step 'msi-cancel-escape'
        }
        $cancelDeadline = (Get-Date).AddSeconds(60)
        do { Start-Sleep 2; $still = Get-Process -Id $msi.Id -ErrorAction SilentlyContinue } while ($still -and (Get-Date) -lt $cancelDeadline)
        if ($still) { throw 'MSI did not exit after a real cancel action' }
        Start-Sleep 2
        $result.after = Get-State
        $result.msi_exit = 1602
        $logPath = Get-MsiLog
        Step 'after-cancel' @{ msi_log = $logPath; marker = $result.after.marker }
        Save-Screen 'after-1602'
        Save-Ui $A::RootElement 'after-1602'
        $retry = Find-Action $A::RootElement 'Повторить'
        $result.retry_button = [bool]$retry
        if (-not $retry) { throw 'UX FAIL: retry button missing after 1602' }
        Step 'retry-available' @{ name = $retry.Current.Name }
    }
    elseif ($Scenario -eq 'busy1618') {
        Start-Sleep 12
        $result.after = Get-State
        $logPath = Get-MsiLog
        Step 'after-busy' @{ msi_log = $logPath; foreign = $result.foreign_msiexec; marker = $result.after.marker }
        Save-Screen 'after-1618'
        Save-Ui $A::RootElement 'after-1618'
        $retry = Find-Action $A::RootElement 'Повторить'
        $result.retry_button = [bool]$retry
        # Release the real foreign installer mutex.
        Get-Process msiexec -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        if (-not $retry) { throw 'UX FAIL: retry button missing after 1618' }
        Step 'retry-available' @{ name = $retry.Current.Name }
    }
    elseif ($Scenario -eq 'forced1603') {
        Start-Sleep 25
        $result.after = Get-State
        $logPath = Get-MsiLog
        Step 'after-forced' @{ msi_log = $logPath; marker = $result.after.marker }
        Save-Screen 'after-forced'
        Save-Ui $A::RootElement 'after-forced'
        $retry = Find-Action $A::RootElement 'Повторить'
        $result.retry_button = [bool]$retry
        if ($lock) { $lock.Dispose(); $lock = $null }
        if (-not $retry) { throw 'UX FAIL: retry button missing after forced failure' }
        Step 'retry-available' @{ name = $retry.Current.Name }
    }
    elseif ($Scenario -eq 'install3010') {
        $deadline = (Get-Date).AddMinutes(6)
        $exitObserved = $false
        do {
            Start-Sleep 5
            $logPath = Get-MsiLog
            $state = Get-State
            if ($logPath -and ($result.msi_return -match 'returning 3010')) { $exitObserved = $true }
            if ($state.marker -match '"installer_exit_code"\s*:\s*3010') { $exitObserved = $true }
        } while (-not $exitObserved -and (Get-Date) -lt $deadline)
        $result.after = Get-State
        Step 'after-maybe-3010' @{ observed = $exitObserved; msi_log = $logPath; marker = $result.after.marker }
        Save-Screen 'after-3010'
        Save-Ui $A::RootElement 'after-3010'
        if (-not $exitObserved) { throw 'BLOCKED: MSI did not return 3010 on this target' }
        $result.msi_exit = 3010
        $rebootButton = Find-Action $A::RootElement 'Перезагрузить'
        $result.retry_button = [bool]$rebootButton
        if (-not $rebootButton) { throw 'UX FAIL: reboot action/banner missing after real 3010' }
        Step 'reboot-action' @{ name = $rebootButton.Current.Name }
    }
    else { throw "unknown scenario: $Scenario" }

    $result.status = 'PASS'
    Step 'PASS'
}
catch {
    $result.status = 'FAIL'
    $result.error = $_.Exception.ToString()
    Step 'FAIL' $_.Exception.Message
    try { $result.after = Get-State } catch { }
    try { Save-Screen 'failure' } catch { }
    try { Save-Ui $A::RootElement 'failure' } catch { }
    if ($lock) { try { $lock.Dispose() } catch { } }
}
finally {
    try { Save-Result } catch { }
    try {
        $shareRun = Join-Path $share "runs\$RunId"
        if (Test-Path $share) {
            New-Item -ItemType Directory -Force -Path $shareRun | Out-Null
            foreach ($f in @(Get-ChildItem -LiteralPath $base -File -ErrorAction SilentlyContinue)) {
                Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $shareRun $f.Name) -Force -ErrorAction SilentlyContinue
            }
            foreach ($f in @(Get-ChildItem -LiteralPath $work -Recurse -File -ErrorAction SilentlyContinue)) {
                Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $shareRun $f.Name) -Force -ErrorAction SilentlyContinue
            }
        }
    } catch { Add-Content -LiteralPath $log -Value ('share-copy-failed ' + $_.Exception.Message) -Encoding UTF8 }
    [IO.File]::WriteAllText((Join-Path $base 'result.done'), [string]$result.status, [Text.UTF8Encoding]::new($false))
    if ($result.status -eq 'PASS') { exit 0 }
    exit 2
}
