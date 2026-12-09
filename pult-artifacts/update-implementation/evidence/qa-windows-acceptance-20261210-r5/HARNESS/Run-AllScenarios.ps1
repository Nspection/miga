param(
    [string]$Snapshot = 'QA-1.3.36-fixed-1B1882BA-share',
    [string]$Root = 'D:\miga-dev\Build\qa-acceptance',
    [string[]]$Scenarios = @('cancel1602', 'control', 'busy1618', 'forced1603', 'install3010')
)

$ErrorActionPreference = 'Continue'
$harness = Join-Path 'D:\miga-dev\Build\qa-acceptance\harness' 'Invoke-AcceptanceRun.ps1'
$allowed = @('cancel1602', 'control', 'busy1618', 'forced1603', 'install3010')
$results = @()
$index = 0
foreach ($scenario in $Scenarios) {
    # A run id becomes a guest directory and a scheduled task name: it must never contain
    # commas or spaces (a comma-joined list silently produced an invalid run).
    if ($allowed -notcontains $scenario) { throw "unknown scenario '$scenario'; allowed: $($allowed -join ', ')" }
    $index++
    $stamp = Get-Date -Format 'HHmm'
    $runId = "$scenario-r2-$stamp-$index"
    if ($runId -match '[^A-Za-z0-9_.-]') { throw "unsafe run id: $runId" }
    $log = Join-Path $Root "$runId-console.log"
    Write-Host "=== $runId"
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $harness -Scenario $scenario -RunId $runId -Snapshot $Snapshot *> $log
        $exit = $LASTEXITCODE
    } catch {
        $exit = -1
        Add-Content -LiteralPath $log -Value ("harness exception: " + $_.Exception.Message)
    } finally {
        $ErrorActionPreference = $previous
    }
    $status = 'FAIL'
    $resultPath = Join-Path (Join-Path $Root 'runs') (Join-Path $runId 'result.json')
    if (Test-Path -LiteralPath $resultPath) {
        try { $status = (Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json).status } catch { }
    }
    $results += [pscustomobject]@{ scenario = $scenario; run_id = $runId; exit = $exit; status = $status; log = $log }
    Write-Host "=== $scenario exit=$exit status=$status"
}
$results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $Root 'scenario-matrix.json') -Encoding UTF8
$results | Format-Table -AutoSize | Out-String -Width 160
