#Requires -Version 7.2
# Disposable signing key, real publisher and server verifier, simulated platform builds.
param([string]$Cli = "$PSScriptRoot/../update-manifest/src/Miga.UpdateManifest.Cli/bin/Release/net10.0/miga-update.exe")
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $key = "$root/test-key.json"
    $msi = "$root/shared.msi"
    $apk = "$root/shared.apk"
    $dir = "$root/github"
    & $Cli keygen --key-id test-sites --out $key --keyring-out "$root/keyring.json" | Out-Null
    if ($LASTEXITCODE) { throw 'keygen failed' }
    Set-Content $msi 'shared MSI'
    Set-Content $apk 'shared APK'
    $template = Get-Content "$PSScriptRoot/payload-v2.example.json" -Raw | ConvertFrom-Json
    $template.android.version_name = '1.4.2-qa'
    $template.android.version_code = 35
    $template.android.signer_sha256 = 'a' * 64
    $template | ConvertTo-Json -Depth 8 | Set-Content "$root/template.json"
    . "$PSScriptRoot/release-version.ps1"
    Assert-MigaReleaseVersion '1.4.2' qa $template.android
    Assert-MigaSiteNames '1.4.2' 'MIGA-1.4.2-full.msi' 'MIGA-1.4.2-full.apk'
    try {
        Assert-MigaReleaseVersion '1.4.3' qa $template.android
        throw 'Accepted stale Android version'
    } catch { if ($_.Exception.Message -notlike 'Expected Android*') { throw } }
    foreach ($bad in 'MIGA-1.4.1-full.apk','MIGA-1.4.2-light.apk') {
        try {
            Assert-MigaSiteNames '1.4.2' 'MIGA-1.4.2-full.msi' $bad
            throw 'Accepted mixed site installers'
        } catch { if ($_.Exception.Message -notlike 'Expected matching*') { throw } }
    }
    # The mirror tests below use text fixtures instead of native installers.
    Copy-Item "$PSScriptRoot/publish-v2.ps1","$PSScriptRoot/release-version.ps1","$PSScriptRoot/site-bundle.ps1" -Destination $root
    Add-Content "$root/release-version.ps1" 'function Assert-MigaPackageVersions {}'
    $summary = & "$root/publish-v2.ps1" -Cli $Cli -KeyFile $key -KeyId test-sites `
        -PayloadTemplate "$root/template.json" -Sequence 42 -OutDir "$root/out" -Release 1.4.2 `
        -WindowsPackage $msi -AndroidPackage $apk -SiteOrigin https://example.org `
        -GitHubReleaseDir $dir -FullPortalOrigins @() -IssuerOrigin "" | ConvertFrom-Json
    if (!(Test-Path $summary.site_bundle) -or !(Test-Path $summary.v1_manifest)) { throw 'Legacy output missing' }
    $mirrorArgs = @('-B', "$PSScriptRoot/../../miga_server/miga-mirror.py", '--state-dir', "$root/private",
        '--lock', "$root/lock", '--site-root', "$root/www", '--service-dir', "$root/service",
        'publish', '--staging', "$root/out", '--origin', 'https://example.org', '--channel', 'qa',
        '--keyring', "$root/keyring.json")
    $deployed = & python @mirrorArgs | ConvertFrom-Json
    if ($LASTEXITCODE -or !$deployed.published -or $deployed.mode -ne 'pull' -or
        (Get-ChildItem -LiteralPath "$root/www/update/releases/1.4.2" -File -Recurse).Count -ne 2) {
        throw 'Pull release must reuse exactly two shared artifacts'
    }
    try {
        & "$PSScriptRoot/publish-v2.ps1" -Cli $Cli -KeyFile $key -KeyId test-sites -PrimaryMsi $msi `
            -PayloadTemplate "$root/template.json" -Sequence 43 -OutDir "$root/bad" -Release 1.4.3
        throw 'Accepted an incomplete pair'
    } catch { if ($_.Exception.Message -notlike 'Site publication requires*') { throw } }
    Copy-Item "$PSScriptRoot/publish-sites.ps1" -Destination $root
    Set-Content "$root/personalize-msi.ps1" @'
param($Msi,$OutFile,$UpdateSource,[switch]$FullPortal,$CertificateThumbprint)
Set-Content $OutFile "$UpdateSource $FullPortal MSI"
@{ product_version='1.4.2'; update_source=$UpdateSource; full_portal=$FullPortal.IsPresent
   sha256=(Get-FileHash $OutFile).Hash.ToLowerInvariant(); authenticode='none' } | ConvertTo-Json
'@
    Set-Content "$root/personalize-apk.ps1" @'
param($OutApk,$UpdateSource,[switch]$FullPortal,$VersionName,$VersionCode,$UpdateChannel,$ServerAssets,$ApkSigner)
if ($VersionName -cne '1.4.2-qa' -or $VersionCode -ne 35 -or $UpdateChannel -cne 'qa') { throw 'APK version' }
Set-Content $OutApk "$UpdateSource $FullPortal APK"
$digest = if ($ApkSigner) { 'b' * 64 } else { 'a' * 64 }
@{ signer_certificate="Signer #1 certificate SHA-256 digest: $digest"; update_source=$UpdateSource
   full_portal=$FullPortal.IsPresent; sha256=(Get-FileHash $OutApk).Hash.ToLowerInvariant() } | ConvertTo-Json
'@
    Copy-Item "$PSScriptRoot/site_issuer.py" -Destination $root
    $publish = "$root/publish-sites.ps1"
    if (@(Get-ChildItem $dir).Count -ne 3) { throw 'Unexpected assets in legacy export' }
    $dir = "$root/sites"
    $batch = @{
        Cli=$Cli; KeyFile=$key; KeyId='test-sites'; PayloadTemplate="$root/template.json"
        Sequence=42; OutDir="$root/batch"; Release='1.4.2'; WindowsPackage=$msi; AndroidPackage=$apk
        SiteOrigin='https://example.org'; GitHubReleaseDir=$dir; NoSiteBundle=$true
    }
    foreach ($bad in @(
        @{ Release='1.4.3' },
        @{ AndroidPackage='MIGA-1.4.1-qa.apk' },
        @{ PrimaryMsi='MIGA-1.4.2-full.msi'; PrimaryApk='MIGA-1.4.1-full.apk'; NoSiteBundle=$false }
    )) {
        $invalid = $batch.Clone()
        foreach ($entry in $bad.GetEnumerator()) { $invalid[$entry.Key] = $entry.Value }
        $invalid.FullPortalOrigins = @()
        try {
            & "$root/publish-v2.ps1" @invalid
            throw 'Published mixed release'
        } catch {
            if ($_.Exception.Message -notmatch '^(Expected Android|Package name|Expected matching)') { throw }
        }
        if ((Test-Path $dir) -or (Test-Path "$root/batch/update/qa/v2/manifest.json")) {
            throw 'Mixed versions reached signing or export'
        }
    }
    $auto = $batch.Clone()
    $auto.GitHubReleaseDir = "$root/auto"
    $auto.OutDir = "$root/auto-out"
    $auto.IssuerOrigin = 'https://issuer.example.org'
    & "$root/publish-v2.ps1" @auto | Out-Null
    if (!(Test-Path "$root/auto/miga-issuer.json") -or @(Get-ChildItem "$root/auto").Count -ne 4) {
        throw 'New mirror export must work without sites.json'
    }
    $batch.FullPortalOrigins = @('https://ONE.example.org:443/', 'https://two.example.org')
    $batch.LightMirrorOrigins = @('https://one.example.org')
    $batch.IssuerOrigin = 'https://issuer.example.org'
    try {
        & "$root/publish-v2.ps1" @batch -ApkSigner wrong
        throw 'Accepted wrong signer in batch'
    } catch { if ($_.Exception.Message -notlike 'APK signer does not match*') { throw } }
    if (Test-Path $dir) { throw 'Failed batch exported a partial release' }
    $summary = & "$root/publish-v2.ps1" @batch | ConvertFrom-Json
    $options = @{ Cli=$Cli; KeyFile=$key; Msi=$msi; GitHubReleaseDir=$dir; ManifestSha256=$summary.v2_manifest_sha256 }
    try {
        & $publish @options -SiteOrigin 'https://bad.example.org' -ApkSigner wrong
        throw 'Accepted wrong signer'
    } catch { if ($_.Exception.Message -notlike 'APK signer does not match*') { throw } }
    if ((Get-FileHash "$dir/manifest.json").Hash -ne $summary.v2_manifest_sha256) { throw 'Changed manifest' }
    @'
import hashlib, json, pathlib, runpy, sys, zipfile
from datetime import datetime, timezone
mirror = runpy.run_path(sys.argv[1])
root = pathlib.Path(sys.argv[2])
ring = json.loads((root/'keyring.json').read_text())
assets = root/'sites'
digest = lambda data: hashlib.sha256(data).hexdigest()
assert len(list(assets.iterdir())) == 7
for host, mode in [('one','full'), ('two','full'), ('one','light')]:
    origin = f'https://{host}.example.org'
    with zipfile.ZipFile(assets/f'miga-site-{digest(origin.encode())}-{mode}.zip') as archive:
        assert sorted(archive.namelist()) == [f'MIGA-1.4.2-{mode}.apk', f'MIGA-1.4.2-{mode}.msi', 'site-bundle.json']
        doc = mirror['verify_site_bundle'](archive.read('site-bundle.json'), ring, datetime.now(timezone.utc), origin, 'qa')
        assert doc['sequence'] == 42 and doc['release'] == '1.4.2' and doc['origin'] == origin
        # Consume the actual producer output via the GitHub mirror code path.
        import shutil
        reader = mirror['github_installers']
        reader.__globals__['github_fetch'] = lambda url, dest, limit: shutil.copyfile(assets / url, dest)
        stage = root / (host + '-' + mode)
        stage.mkdir()
        signed = mirror['verify_signed_manifest']((assets/'manifest.json').read_bytes(), ring, datetime.now(timezone.utc), 'qa')
        files = {}
        items = reader(stage, mirror['site_asset_name'](origin, mode == 'full'), ring, origin, 'qa',
                       signed, mode == 'full', files)
        assert len(files) == len(items) == 2
        assert doc['update_manifest_sha256'] == digest((assets/'manifest.json').read_bytes())
        assert len(doc['installers']) == 2
        for item in doc['installers']:
            data = archive.read(item['name'])
            assert item['size'] == len(data) and item['sha256'] == digest(data)
            assert data.decode().startswith(f"{origin} {mode == 'full'} ")
from urllib.parse import urlsplit
from unittest.mock import patch
issuer = runpy.run_path(str(root/'site_issuer.py'))
app = issuer['create_app'](assets, signed['manifest_sha256'], root/'shared.msi', root/'test-key.json', sys.argv[3])
def request(url, peer, expected):
    parsed = urlsplit(url)
    status = []
    body = app(dict(REQUEST_METHOD='GET', PATH_INFO=parsed.path, QUERY_STRING=parsed.query,
                    REMOTE_ADDR=peer), lambda code, headers: status.append(code))
    try:
        assert status[0].startswith(expected), status
        return b''.join(body)
    finally:
        if hasattr(body, 'close'):
            body.close()
origin = 'https://new.example.org'
for full in (True, False):
    stage = root / ('dynamic-' + str(full))
    stage.mkdir()
    url = mirror['issuer_url'](stage, '', ring, origin, signed, full)
    assert url.startswith('https://issuer.example.org/v1/installers/')
    with patch('socket.getaddrinfo', return_value=[(None,None,None,None,('8.8.8.8',443))]):
        assert not request(url, '1.1.1.1', '403')
        assert not request(url + '&mode=full', '8.8.8.8', '400')
        raw = request(url, '8.8.8.8', '200')
        with patch('subprocess.run', side_effect=AssertionError('cache miss')):
            assert request(url, '8.8.8.8', '200') == raw
    reader.__globals__['_download'] = lambda url, dest, limit: dest.write_bytes(raw)
    files = {}
    entries = reader(stage, url, ring, origin, 'qa', signed, full, files, direct=True)
    assert len(entries) == len(files) == 2
    for file, _, _ in files.values():
        assert file.read_text().startswith(f'{origin} {full} ')
try:
    mirror['issuer_url'](stage, '', ring, origin, dict(signed, manifest_sha256='0'*64), True)
    raise AssertionError('issuer accepted for wrong release')
except mirror['MirrorError'] as e:
    assert e.code == 'site_issuer_invalid'
'@ | python -B - "$PSScriptRoot/../../miga_server/miga-mirror.py" $root $Cli
    if ($LASTEXITCODE) { throw 'Server verification failed' }
    Add-Content "$dir/manifest.json" 'tampered'
    try {
        & $publish @options -SiteOrigin 'https://bad.example.org'
        throw 'Accepted changed manifest'
    } catch { if ($_.Exception.Message -ne 'Shared manifest hash mismatch') { throw } }
    'PASS publish-sites'
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
