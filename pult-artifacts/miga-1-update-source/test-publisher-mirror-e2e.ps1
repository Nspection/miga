# MIGA-1 e2e: reference publisher -> VPS mirror -> static HTTPS page (test keys only).
#
# Verifies review findings B5/B6 end to end:
#   publish-v2.ps1 produces the staging folder accepted by miga-mirror.py (one release
#   counter: site-bundle sequence == signed manifest sequence), the published page links
#   resolve through miga-site.py (including /update/releases/<v>/site/…), and the served
#   bytes match the published state.
#
# Usage: pwsh -File pult-artifacts/miga-1-update-source/test-publisher-mirror-e2e.ps1 -Scratch <dir>
[CmdletBinding()]
param([string]$Scratch = '')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path (Split-Path (Split-Path $PSScriptRoot) -Parent) -Parent
if (!(Test-Path (Join-Path $repo 'miga.slnx'))) { $repo = (Get-Location).Path }
if ([string]::IsNullOrWhiteSpace($Scratch)) { $Scratch = Join-Path (Split-Path $repo -Parent) '_scratch\MIGA-1' }
$root = Join-Path $Scratch 'e2e-publisher-mirror'
Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $root | Out-Null
$cli = Join-Path $repo 'tools\update-manifest\src\Miga.UpdateManifest.Cli\bin\Release\net10.0\miga-update.exe'
if (!(Test-Path $cli)) { throw 'Build the manifest CLI first: dotnet build tools/update-manifest/src/Miga.UpdateManifest.Cli -c Release' }
$failures = @()
function Check([bool]$condition, [string]$what) {
    if (!$condition) { $script:failures += $what; Write-Host "[FAIL] $what" } else { Write-Host "[PASS] $what" }
}

# 1. Test keys (one-off, outside the repository) and synthetic packages.
$keys = Join-Path $root 'keys'
New-Item -ItemType Directory -Force -Path $keys | Out-Null
$keyFile = Join-Path $keys 'stand-key.json'
$keyring = Join-Path $keys 'stand-keyring.json'
& $cli keygen --out $keyFile --key-id 'e2e-publisher-2026a' --keyring-out $keyring --valid-days 30 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'test key generation failed' }
$packages = Join-Path $root 'packages'
New-Item -ItemType Directory -Force -Path $packages | Out-Null
$windows = Join-Path $packages 'MIGA-1.3.40-x64.msi'
$android = Join-Path $packages 'MIGA-1.3.40.apk'
$primaryMsi = Join-Path $packages 'MIGA-1.3.40-site-x64.msi'
$primaryApk = Join-Path $packages 'MIGA-1.3.40-site.apk'
foreach ($package in @($windows, $android, $primaryMsi, $primaryApk)) {
    [IO.File]::WriteAllBytes($package, [Text.Encoding]::UTF8.GetBytes('e2e fixture ' + (Split-Path -Leaf $package)))
}

# 2. Publish with the reference publisher (push mode, signed site-bundle).
$origin = 'https://vps.example.com'
$publishOut = Join-Path $root 'site'
$publish = & (Join-Path $repo 'tools\update-publish\publish-v2.ps1') -KeyFile $keyFile `
    -KeyId 'e2e-publisher-2026a' -PayloadTemplate (Join-Path $repo 'tools\update-publish\payload-v2.example.json') `
    -Sequence 42 -OutDir $publishOut -Release '1.3.40' -Channel qa -WindowsPackage $windows `
    -AndroidPackage $android -PrimaryMsi $primaryMsi -PrimaryApk $primaryApk -SiteOrigin $origin `
    -NotesRu 'E2E publisher to mirror contract' -Cli $cli
if (!$publish) { throw 'publish-v2.ps1 produced no output' }
$publishSummary = $publish | ConvertFrom-Json
$bundleFile = Get-Content -LiteralPath $publishSummary.site_bundle
$bundlePayload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(($bundleFile | ConvertFrom-Json).payload)) |
    ConvertFrom-Json
Check ($bundlePayload.sequence -eq $publishSummary.sequence_v2) 'B6: site-bundle sequence equals the manifest sequence'
Check ($bundlePayload.update_manifest_sha256 -eq $publishSummary.v2_manifest_sha256) 'site-bundle binds the manifest sha256'

# 3. Deploy to a local mirror state and site tree (no systemd; the developer stand).
$mirrorRoot = Join-Path $root 'mirror'
$stateDir = Join-Path $mirrorRoot 'state'
$siteRoot = Join-Path $mirrorRoot 'www'
$lock = Join-Path $mirrorRoot 'lock'
New-Item -ItemType Directory -Force -Path $stateDir, $siteRoot, (Join-Path $mirrorRoot 'tls') | Out-Null
$deploy = & python (Join-Path $repo 'miga_server\miga-mirror.py') `
    --state-dir $stateDir --site-root $siteRoot --lock $lock `
    deploy --origin $origin --staging $publishOut --channel qa --keyring $keyring 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host $deploy
    throw 'miga-mirror deploy rejected the reference publisher staging (B6 regression)'
}
$deploySummary = $deploy | ConvertFrom-Json
Check ([bool]$deploySummary.ok) 'mirror accepted the reference publisher staging folder'
Check ($deploySummary.sequence -eq 42) 'mirror publishes manifest sequence 42'
$state = Get-Content -LiteralPath (Join-Path $stateDir 'state.json') -Raw | ConvertFrom-Json
$page = Get-Content -LiteralPath (Join-Path $siteRoot 'miga\index.html') -Raw
foreach ($installer in $state.installers) {
    $path = [string]$installer.path
    Check ($path -like "/update/releases/1.3.40/site/*") "installer path uses the site/ folder: $path"
    Check (Test-Path -LiteralPath (Join-Path $siteRoot $path.TrimStart('/'))) "published installer exists: $path"
    Check ($page.Contains($path)) "page links the published installer: $path"
}

# 4. Serve the published tree and fetch the page, manifest and both installers (B5).
$tls = Join-Path $mirrorRoot 'tls'
$openssl = (Get-Command openssl -ErrorAction SilentlyContinue)?.Source
if (!$openssl -and (Test-Path 'C:\Program Files\Git\usr\bin\openssl.exe')) { $openssl = 'C:\Program Files\Git\usr\bin\openssl.exe' }
if (!$openssl) { throw 'openssl is required for the local HTTPS e2e stand' }
& $openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj '/CN=localhost' `
    -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' `
    -keyout (Join-Path $tls 'key.pem') -out (Join-Path $tls 'cert.pem') 2>$null
if ($LASTEXITCODE -ne 0) { throw 'test certificate generation failed' }
$probe = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
$probe.Start()
$port = ([System.Net.IPEndPoint]$probe.LocalEndpoint).Port
$probe.Stop()
$server = Start-Process -FilePath (Get-Command python).Source -ArgumentList @(
    (Join-Path $repo 'miga_server\miga-site.py'), '--root', $siteRoot,
    '--certificate', (Join-Path $tls 'cert.pem'), '--private-key', (Join-Path $tls 'key.pem'),
    '--listen', '127.0.0.1', '--port', $port) -PassThru -WindowStyle Hidden
try {
    Start-Sleep -Seconds 2
    $probePath = Join-Path $root 'fetch.py'
    $fetchScript = @"
import hashlib, json, ssl, sys, urllib.request
context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
context.check_hostname = False
context.verify_mode = ssl.CERT_NONE
base = 'https://127.0.0.1:$port'
results = {}
for path in ('/miga/', '/update/qa/v2/manifest.json',
             '/update/releases/1.3.40/site/MIGA-1.3.40-site-x64.msi',
             '/update/releases/1.3.40/site/MIGA-1.3.40-site.apk'):
    try:
        with urllib.request.urlopen(urllib.request.Request(base + path), context=context, timeout=5) as response:
            body = response.read()
            results[path] = {'status': response.status, 'size': len(body),
                             'sha256': hashlib.sha256(body).hexdigest(),
                             'content_type': response.headers.get('Content-Type')}
            # P3-1: keep the exact bytes the test stand served, so evidence holds a
            # byte-identical manifest instead of a re-serialized copy.
            if path.endswith('/manifest.json'):
                open(sys.argv[2], 'wb').write(body)
    except Exception as error:
        results[path] = {'error': str(error)}
json.dump(results, open(sys.argv[1], 'w', encoding='utf-8'), indent=2)
"@
    Set-Content -LiteralPath $probePath -Value $fetchScript -Encoding utf8
    $resultsFile = Join-Path $root 'fetch-results.json'
    $servedManifest = Join-Path $root 'served-manifest.json'
    & python $probePath $resultsFile $servedManifest
    $fetch = Get-Content -LiteralPath $resultsFile -Raw | ConvertFrom-Json
    Check ($fetch.'/miga/'.status -eq 200) 'B5: page answers 200'
    Check ($fetch.'/update/qa/v2/manifest.json'.status -eq 200) 'manifest answers 200'
    Check ($fetch.'/update/qa/v2/manifest.json'.sha256 -eq $publishSummary.v2_manifest_sha256) `
        'served manifest bytes match the published signed manifest'
    Check (Test-Path -LiteralPath $servedManifest) 'P3-1: served manifest bytes were captured'
    if (Test-Path -LiteralPath $servedManifest) {
        $servedHash = (Get-FileHash -LiteralPath $servedManifest -Algorithm SHA256).Hash.ToLowerInvariant()
        Check ($servedHash -eq $publishSummary.v2_manifest_sha256) `
            'P3-1: captured manifest is byte-identical to the published signed manifest'
    }
    Check ($fetch.'/update/releases/1.3.40/site/MIGA-1.3.40-site-x64.msi'.status -eq 200) `
        'B5: primary Windows installer answers 200'
    Check ($fetch.'/update/releases/1.3.40/site/MIGA-1.3.40-site.apk'.status -eq 200) `
        'B5: primary Android installer answers 200'
} finally {
    if ($server -and !$server.HasExited) { $server.Kill() }
}

$summary = [ordered]@{
    origin = $origin
    release = $publishSummary.release
    sequence = $publishSummary.sequence_v2
    bundle_sequence = $bundlePayload.sequence
    manifest_sha256 = $publishSummary.v2_manifest_sha256
    served_manifest_file = 'served-manifest.json'
    served_manifest_sha256 = if (Test-Path -LiteralPath (Join-Path $root 'served-manifest.json')) {
        (Get-FileHash -LiteralPath (Join-Path $root 'served-manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant()
    } else { $null }
    installers = @($state.installers | ForEach-Object { $_.path })
    checks = if ($failures.Count -eq 0) { 'PASS' } else { 'FAIL' }
    failures = $failures
}
$summary | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $root 'e2e-summary.json') -Encoding utf8
$summary | ConvertTo-Json -Depth 5
if ($failures.Count -ne 0) { exit 1 }
exit 0
