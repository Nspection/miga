#Requires -Version 5.1
<#
  App-driven Windows update harness. The MIGA GUI is started with the local
  manifest environment, navigated via UIAutomation, and the real updater drives
  msiexec. No manual /qn here. Measurements only; no PASS is claimed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('check','install','observe')][string]$Mode,
    [Parameter(Mandatory)][string]$WorkDir,
    [string]$ExpectedVersion = '1.3.36'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$A = [System.Windows.Automation.AutomationElement]
$T = [System.Windows.Automation.TreeScope]
$resultPath = Join-Path $WorkDir 'app-result.json'
New-Item -ItemType Directory -Force -Path $WorkDir, (Join-Path $WorkDir 'screens') | Out-Null
$result = [ordered]@{
    schema = 1
    mode = $Mode
    started = (Get-Date).ToString('o')
    finished = $null
    admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    session = (Get-Process -Id $PID).SessionId
    env = [ordered]@{
        MIGA_UPDATE_MANIFEST_URL = [Environment]::GetEnvironmentVariable('MIGA_UPDATE_MANIFEST_URL')
        MIGA_UPDATE_ALLOWED_HOSTS = [Environment]::GetEnvironmentVariable('MIGA_UPDATE_ALLOWED_HOSTS')
        MIGA_UPDATE_ALLOW_LOCAL = [Environment]::GetEnvironmentVariable('MIGA_UPDATE_ALLOW_LOCAL')
    }
    old_pid = $null
    new_pid = $null
    old_session = $null
    new_session = $null
    msiexec = @()
    before = $null
    after = $null
    steps = @()
    ui_dumps = @()
    screenshots = @()
    errors = @()
}

function Save-Result {
    $result.finished = $null
    $tmp = "$resultPath.tmp"
    $result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $tmp -Encoding UTF8
    Move-Item -LiteralPath $tmp -Destination $resultPath -Force
}

function Add-Step([string]$Name, $Data = $null) {
    $result.steps += [ordered]@{ at = (Get-Date).ToString('o'); name = $Name; data = $Data }
    Save-Result
}

function Get-Sha([string]$Path) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
    return $null
}

function Get-State {
    $install = 'C:\Program Files\M.I.G.A'
    $arp = @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties.Name -contains 'DisplayName' -and $_.DisplayName -eq 'M.I.G.A.' } |
        Select-Object DisplayName,DisplayVersion,PSChildName)
    $files = @('MIGA.exe','miga_client.exe','WinDivert64.sys','config.json' | ForEach-Object {
        $p = Join-Path $install $_
        [ordered]@{ name = $_; exists = Test-Path -LiteralPath $p; sha256 = Get-Sha $p; file_version = if(Test-Path -LiteralPath $p){(Get-Item $p).VersionInfo.FileVersion}else{$null} }
    })
    $svc = Get-Service MigaClient -ErrorAction SilentlyContinue
    $drv = Get-Service WinDivert -ErrorAction SilentlyContinue
    $miga = @(Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object Id,SessionId,StartTime,MainWindowTitle)
    $marker = $null
    $mp = 'C:\ProgramData\MIGA\updates\state.json'
    if (Test-Path $mp) { $marker = [IO.File]::ReadAllText($mp) }
    $updater = @()
    $ul = 'C:\ProgramData\MIGA\updates\updater.log'
    if (Test-Path $ul) { $updater = @([IO.File]::ReadAllLines($ul) | Select-Object -Last 120) }
    $ca = @()
    $cl = 'C:\ProgramData\MIGA\updates\ca.log'
    if (Test-Path $cl) { $ca = @([IO.File]::ReadAllLines($cl) | Select-Object -Last 60) }
    [ordered]@{
        at = (Get-Date).ToString('o')
        arp = $arp
        service = if ($svc) { [ordered]@{ status = "$($svc.Status)"; start_type = "$($svc.StartType)" } } else { $null }
        driver = if ($drv) { [ordered]@{ status = "$($drv.Status)"; start_type = "$($drv.StartType)" } } else { $null }
        files = $files
        miga = $miga
        marker = $marker
        updater_log_tail = $updater
        ca_log_tail = $ca
    }
}

function Save-UiDump($Root, [string]$Label) {
    $path = Join-Path $WorkDir "ui-$Label.txt"
    $lines = @("at=$(Get-Date -Format o) label=$Label")
    try {
        $all = $Root.FindAll($T::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $i = 0
        foreach ($n in $all) {
            try {
                if ($n.Current.AutomationId -or $n.Current.Name) {
                    $lines += ('{0} type={1} name={2} auto={3} enabled={4}' -f $i, $n.Current.ControlType.ProgrammaticName,
                        $n.Current.Name, $n.Current.AutomationId, $n.Current.IsEnabled)
                    $i++
                }
            } catch { }
            if ($i -gt 300) { break }
        }
    } catch { $lines += "dump error: $($_.Exception.Message)" }
    $lines | Set-Content -LiteralPath $path -Encoding UTF8
    $result.ui_dumps += $path
    Save-Result
    return $path
}

function Save-Screen([string]$Label) {
    try {
        $bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $path = Join-Path $WorkDir "screens\$Label.png"
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        $result.screenshots += $path
        Save-Result
    } catch { $result.errors += "screenshot ${Label}: $($_.Exception.Message)"; Save-Result }
}

function Find-ById($Root, [string]$Id, [int]$TimeoutSeconds = 20) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $cond = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $Id)
            $n = $Root.FindFirst($T::Descendants, $cond)
            if ($n) { return $n }
        } catch { }
        Start-Sleep -Milliseconds 400
    }
    return $null
}

function Find-TopWindow([int]$ProcessId, [string]$ExcludeName = '') {
    try {
        $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $wins) {
            try {
                if ($w.Current.ProcessId -eq $ProcessId -and $w.Current.Name -and $w.Current.Name -ne $ExcludeName) { return $w }
            } catch { }
        }
    } catch { }
    return $null
}

function Invoke-Element($Element, [string]$Label) {
    if (-not $Element) { throw "element missing: $Label" }
    $pattern = $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
    Add-Step "invoked-$Label" @{ auto = $Element.Current.AutomationId; name = $Element.Current.Name }
}

function Wait-MigaWindow([int]$TimeoutSeconds = 120) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $p = Get-Process MIGA -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($p -and $p.MainWindowHandle -ne 0) { return $p }
        Start-Sleep 1
    }
    throw 'MIGA main window did not appear'
}

function Get-MigaUiWindow([int]$ProcessId) {
    try {
        $wins = $A::RootElement.FindAll($T::Children, [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $wins) {
            try { if ($w.Current.ProcessId -eq $ProcessId -and $w.Current.Name -eq 'MIGA') { return $w } } catch { }
        }
    } catch { }
    return $null
}

try {
    Add-Step 'started' @{ mode = $Mode; session = $result.session; admin = $result.admin }
    if (-not $result.admin -or $result.session -eq 0) { throw 'elevated interactive session required' }
    $result.before = Get-State
    Save-Result

    # Clean start.
    Get-Process MIGA -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
    $env:MIGA_UPDATE_MANIFEST_URL = 'https://localhost:18443/update/manifest.json'
    $env:MIGA_UPDATE_ALLOWED_HOSTS = 'localhost'
    $env:MIGA_UPDATE_ALLOW_LOCAL = '1'
    Start-Process -FilePath 'C:\Program Files\M.I.G.A\MIGA.exe' -Verb RunAs
    $proc = Wait-MigaWindow 120
    $result.old_pid = $proc.Id
    $result.old_session = $proc.SessionId
    Add-Step 'miga-started' @{ pid = $proc.Id; session = $proc.SessionId; hwnd = $proc.MainWindowHandle }
    Start-Sleep 2
    $migaWin = Get-MigaUiWindow $proc.Id
    if (-not $migaWin) { throw 'MIGA UIA window missing' }
    Save-UiDump $migaWin 'main'

    $gear = Find-ById $migaWin 'GearButton' 30
    Invoke-Element $gear 'GearButton'
    Start-Sleep 2
    $updates = Find-ById $migaWin 'UpdatesEntryButton' 30
    if (-not $updates) {
        Save-UiDump $migaWin 'settings-missing-entry'
        throw 'UpdatesEntryButton not found'
    }
    Invoke-Element $updates 'UpdatesEntryButton'
    Start-Sleep 3

    $updateWin = $null
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline) {
        $updateWin = Find-TopWindow $proc.Id 'MIGA'
        if ($updateWin) { break }
        Start-Sleep -Milliseconds 500
    }
    $check = Find-ById $A::RootElement 'CheckButton' 40
    if (-not $check) {
        if ($updateWin) { Save-UiDump $updateWin 'update-check-missing' } else { Save-UiDump $A::RootElement 'update-window-missing' }
        throw 'UpdateWindow/CheckButton not found'
    }
    if (-not $updateWin) { $updateWin = $A::RootElement }
    Save-UiDump $updateWin 'update-window'
    Save-Screen 'update-window'
    if ($Mode -eq 'observe') {
        $result.after = Get-State
        Add-Step 'observe-done'
        return
    }

    Invoke-Element $check 'CheckButton'
    Start-Sleep 3
    $install = Find-ById $A::RootElement 'InstallButton' 90
    if (-not $install) {
        Save-UiDump $updateWin 'no-install-button'
        Save-Screen 'no-install-button'
        throw 'InstallButton not found (check failed or TLS/updater error)'
    }
    $result.after_check = Get-State
    Save-UiDump $updateWin 'available'
    Save-Screen 'available'
    Add-Step 'update-available' @{ install_enabled = $install.Current.IsEnabled }

    if ($Mode -eq 'check') {
        Add-Step 'check-only-done'
        return
    }

    Invoke-Element $install 'InstallButton'
    Start-Sleep 2
    # Confirmation dialog is a new top-level window owned by MIGA; first button is the default accept.
    $confirm = Find-TopWindow $proc.Id 'MIGA'
    if (-not $confirm) { $confirm = Find-TopWindow $proc.Id '' }
    $confirmButton = $null
    if ($confirm) {
        Save-UiDump $confirm 'confirm-dialog'
        Save-Screen 'confirm-dialog'
        $btnCond = New-Object System.Windows.Automation.PropertyCondition($A::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $buttons = $confirm.FindAll($T::Descendants, $btnCond)
        if ($buttons.Count -gt 0) { $confirmButton = $buttons[0] }
    }
    if ($confirmButton) {
        Invoke-Element $confirmButton 'confirm-accept'
    } else {
        # Default button fallback: Enter on the active dialog.
        [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
        Add-Step 'confirm-enter'
    }
    Start-Sleep 3
    Save-Screen 'after-confirm'

    # Wait for old GUI to exit after handshake, then for a new GUI.
    $old = Get-Process -Id $result.old_pid -ErrorAction SilentlyContinue
    if ($old) { $old.WaitForExit(300000) | Out-Null }
    Add-Step 'old-gui-exited' @{ old_pid = $result.old_pid; still_running = [bool](Get-Process -Id $result.old_pid -ErrorAction SilentlyContinue) }
    $newDeadline = (Get-Date).AddSeconds(300)
    $new = $null
    while ((Get-Date) -lt $newDeadline) {
        $new = Get-Process MIGA -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne $result.old_pid -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
        if ($new) { break }
        Start-Sleep 2
    }
    if ($new) {
        $result.new_pid = $new.Id
        $result.new_session = $new.SessionId
        Add-Step 'new-gui' @{ pid = $new.Id; session = $new.SessionId }
        Save-Screen 'new-gui'
    } else {
        $result.errors += 'new MIGA GUI not observed'
    }
    $result.msiexec = @(Get-Process msiexec -ErrorAction SilentlyContinue | Select-Object Id,StartTime,MainWindowTitle)
    $result.after = Get-State
    $result.after.msiexec = $result.msiexec
    Save-Result
} catch {
    $result.errors += $_.Exception.Message
    try { $result.after = Get-State } catch { }
    Save-Result
} finally {
    $result.finished = (Get-Date).ToString('o')
    Save-Result
    Write-Host "APP_RESULT=$resultPath"
}
