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
    $path = Join-Path $parent ([guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($path)
    return $path
}

function Remove-MigaBuildWorkspace([string]$Path) {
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
            return
        } catch [IO.IOException], [UnauthorizedAccessException] {
            if ($attempt -ge 4) { throw }
            # Gradle or a scanner may still hold a file after the build process exits.
            Start-Sleep -Milliseconds (200 * (1 -shl $attempt))
        }
    }
}
