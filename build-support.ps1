function New-MigaBuildWorkspace([string]$RepositoryRoot) {
    $build = Join-Path $RepositoryRoot 'Build'
    $parent = Join-Path $build '.work'
    New-Item -ItemType Directory -Path $build -Force | Out-Null
    if ((Get-Item -LiteralPath $build -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Build directory is a link: $build" }
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    foreach ($directory in @($build, $parent)) {
        if ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Build directory is a link: $directory"
        }
    }
    # Normal builds clean up in finally. Recover only marked, abandoned runs.
    $cutoff = [DateTime]::UtcNow.AddDays(-7)
    foreach ($run in Get-ChildItem -LiteralPath $parent -Directory -Force) {
        if ($run.Name -notmatch '^[a-f0-9]{32}$' -or $run.LastWriteTimeUtc -ge $cutoff -or
            ($run.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        try {
            $marker = Get-Item -LiteralPath (Join-Path $run.FullName '.miga-build-owner') -Force -ErrorAction SilentlyContinue
            if (!$marker -or $marker.PSIsContainer -or $marker.Length -gt 64 -or
                $marker.LastWriteTimeUtc -ge $cutoff -or ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
            $owner = [IO.File]::ReadAllText($marker.FullName)
            if ($owner -notmatch '^([1-9][0-9]{0,9}):([a-f0-9]{32})$' -or $Matches[2] -ne $run.Name) { continue }
            if (Get-Process -Id ([int]$Matches[1]) -ErrorAction SilentlyContinue) { continue }
            if (Get-ChildItem -LiteralPath $run.FullName -Recurse -Force -ErrorAction Stop |
                Where-Object { $_.LastWriteTimeUtc -ge $cutoff -or $_.Name -eq '.git' -or
                    $_.Extension -in '.vdi','.vbox','.vmdk','.qcow2','.pfx','.jks','.keystore','.key' } |
                Select-Object -First 1) { continue }
            Remove-MigaBuildWorkspace $run.FullName -KeepParent
        } catch { Write-Warning "Skipped old MIGA build $($run.Name): $_" }
    }
    $path = Join-Path $parent ([guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($path)
    [IO.File]::WriteAllText((Join-Path $path '.miga-build-owner'), "${PID}:$(Split-Path $path -Leaf)")
    return $path
}

function Remove-MigaBuildWorkspace([string]$Path, [switch]$KeepParent) {
    for ($attempt = 0; ; $attempt++) {
        if (!(Test-Path -LiteralPath $Path)) { return }
        $resolved = (Resolve-Path -LiteralPath $Path).ProviderPath
        $parent = Split-Path $resolved -Parent
        if ($resolved -ne $Path -or (Split-Path $parent -Leaf) -ne '.work' -or
            (Split-Path (Split-Path $parent -Parent) -Leaf) -ne 'Build' -or
            (Split-Path $resolved -Leaf) -notmatch '^[a-f0-9]{32}$') {
            throw "Unexpected build workspace: $Path"
        }
        foreach ($directory in @((Split-Path $parent -Parent), $parent, $resolved)) {
            if ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Build directory is a link: $directory"
            }
        }
        $ioPath = $resolved
        if ($env:OS -eq 'Windows_NT') {
            # Windows PowerShell's FileSystem provider truncates some Gradle class paths.
            # Use the extended-length Win32 path for both traversal and deletion.
            $ioPath = if ($resolved.StartsWith('\\')) { '\\?\UNC\' + $resolved.Substring(2) }
                      else { '\\?\' + $resolved }
        }
        try {
            $directories = [Collections.Generic.Stack[string]]::new()
            $readOnly = [Collections.Generic.List[string]]::new()
            $directories.Push($ioPath)
            while ($directories.Count -gt 0) {
                foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($directories.Pop())) {
                    $attributes = [IO.File]::GetAttributes($entry)
                    if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw "Build workspace contains a link: $Path"
                    }
                    if ($attributes -band [IO.FileAttributes]::Directory) { $directories.Push($entry) }
                    if ($attributes -band [IO.FileAttributes]::ReadOnly) { $readOnly.Add($entry) }
                }
            }
            foreach ($entry in $readOnly) {
                $attributes = [IO.File]::GetAttributes($entry)
                [IO.File]::SetAttributes($entry, $attributes -band (-bnot [IO.FileAttributes]::ReadOnly))
            }
            [IO.Directory]::Delete($ioPath, $true)
            if (!$KeepParent) { try { [IO.Directory]::Delete($parent, $false) } catch [IO.IOException] {} }
            return
        } catch [IO.IOException], [UnauthorizedAccessException] {
            if ($attempt -ge 4) { throw }
            # Gradle or a scanner may still hold a file after the build process exits.
            Start-Sleep -Milliseconds (200 * (1 -shl $attempt))
        }
    }
}
