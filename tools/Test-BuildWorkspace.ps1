$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'build-support.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ("miga-test-" + [guid]::NewGuid().ToString('N'))
$old = [DateTime]::UtcNow.AddDays(-8)
try {
    $runs = @{}
    foreach ($kind in 'expired','active','unmarked','recent','protected') {
        $path = New-MigaBuildWorkspace $root
        $runs[$kind] = $path
        $marker = Join-Path $path '.miga-build-owner'
        if ($kind -eq 'unmarked') {
            Remove-Item -LiteralPath $marker
        } else {
            if ($kind -ne 'active') {
                [IO.File]::WriteAllText($marker, "2147483647:$(Split-Path $path -Leaf)")
            }
            [IO.File]::SetLastWriteTimeUtc($marker, $old)
        }
        if ($kind -eq 'protected') {
            $key = Join-Path $path 'test.key'
            [IO.File]::WriteAllText($key, 'fixture')
            [IO.File]::SetLastWriteTimeUtc($key, $old)
        }
        if ($kind -eq 'recent') { [IO.File]::WriteAllText((Join-Path $path 'fresh.txt'), 'fixture') }
        [IO.Directory]::SetLastWriteTimeUtc($path, $old)
    }
    $last = New-MigaBuildWorkspace $root
    foreach ($kind in $runs.Keys) {
        if ((Test-Path -LiteralPath $runs[$kind]) -ne ($kind -ne 'expired')) { throw "Unexpected retention: $kind" }
    }
    Remove-MigaBuildWorkspace $last
    if (Test-Path -LiteralPath $last) { throw 'Normal cleanup failed' }
    'Workspace retention tests passed'
} finally {
    if ((Test-Path -LiteralPath $root) -and (Resolve-Path -LiteralPath $root).ProviderPath -eq $root -and
        (Split-Path $root -Leaf) -match '^miga-test-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $root -Force -Recurse
    }
}
