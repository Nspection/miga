function Assert-MigaReleaseVersion($Release, $Channel, $Android) {
    $expected = if ($Channel -eq 'qa') { "$Release-qa" } else { $Release }
    if ($Android.version_name -cne $expected -or $Android.version_code -lt 1) {
        throw "Expected Android $expected with a positive versionCode, got $($Android.version_name) ($($Android.version_code))"
    }
}

function Assert-MigaSiteNames($Release, $Msi, $Apk) {
    $stem = [IO.Path]::GetFileNameWithoutExtension($Msi)
    if ($stem -cnotin @("MIGA-$Release-full", "MIGA-$Release-light") -or
        [IO.Path]::GetFileName($Apk) -cne "$stem.apk") {
        throw "Expected matching MIGA-$Release-full or -light site installers, got $Msi and $Apk"
    }
}

# Read metadata from the actual packages. Renaming an older APK must not pass.
function Assert-MigaPackageVersions([string]$Msi, [string]$Apk, [string]$Release, $Android) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @([IO.Path]::GetFullPath($Msi), 0))
    $view = $db.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = 'ProductVersion'")
    try {
        $view.Execute()
        $row = $view.Fetch()
        $version = $row.GetType().InvokeMember('StringData', 'GetProperty', $null, $row, 1)
        if ($version -cne $Release) { throw "MSI ProductVersion $version does not match $Release in $Msi" }
    } finally {
        $view.Close()
    }
    $sdk = $env:ANDROID_HOME ?? $env:ANDROID_SDK_ROOT ?? "$env:LOCALAPPDATA/Android/Sdk"
    $aapt = Get-ChildItem "$sdk/build-tools/*/aapt.exe" -File | Sort-Object FullName -Descending | Select-Object -First 1
    if (!$aapt) { throw 'Android SDK build-tools (aapt.exe) required for GitHub publication' }
    $info = & $aapt.FullName dump badging $Apk
    if ($LASTEXITCODE -or $info[0] -cnotmatch "^package: name='org\.miga\.android' versionCode='([0-9]+)' versionName='([^']+)'") {
        throw "Cannot read MIGA Android package identity from $Apk"
    }
    if ($Matches[1] -cne [string]$Android.version_code -or $Matches[2] -cne $Android.version_name) {
        throw "APK version mismatch in $Apk. Expected $($Android.version_name) ($($Android.version_code)), got $($Matches[2]) ($($Matches[1]))"
    }
}
