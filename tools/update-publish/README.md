# Local update publication (Stage 1)

This folder publishes a signed update manifest and test packages to a local
HTTPS root. It does not touch the production site or VPS.

## Build/sign/publish

```powershell
# tooling (46 tests)
dotnet test tools/update-manifest/tests/Miga.UpdateManifest.Tests/Miga.UpdateManifest.Tests.csproj -c Release

# generate a test key OUTSIDE git
miga-update.exe keygen `
  --out D:\temp\stage1-key.json --key-id stage1-local-2026a `
  --keyring-out D:\temp\keyring.json --public-out D:\temp\manifest-public-key.der

# publish: patches url/size/sha256, signs canonical payload, writes SHA256SUMS
powershell -NoProfile -ExecutionPolicy Bypass -File tools/update-publish/publish.ps1 `
  -PayloadTemplate tools/update-publish/payload.example.json `
  -KeyFile D:\temp\stage1-key.json -KeyId stage1-local-2026a `
  -OutDir D:\temp\update-site -Sequence 1 `
  -WindowsPackage D:\temp\MIGA-1.3.36-x64.msi `
  -AndroidPackage D:\temp\MIGA-1.3.19-qa-code25.apk
```

`publish.ps1` uses the `miga-update` CLI from
`tools/update-manifest/src/Miga.UpdateManifest.Cli/bin/Release/net10.0/`.
The private key is read only from `-KeyFile`; it is not copied into the output.
The script stages and signs a new publication outside the served directory.
It keeps published package filenames immutable and switches the manifest only
after the packages are present. Use a new package filename if the build bytes
changed, and pass every platform package the new manifest should advertise.
To publish a signed pause, use a template with `revoked: true` and omit packages.

## Local HTTPS

Generate a test cert/key (test only, private key outside git):

```powershell
openssl req -x509 -newkey rsa:2048 -nodes -days 30 `
  -keyout D:\temp\stage1-key.pem -out D:\temp\stage1-cert.pem `
  -subj "/CN=localhost" -addext "subjectAltName=DNS:localhost,IP:127.0.0.1,IP:10.0.2.2"
python tools/update-publish/serve.py `
  --root D:\temp\update-site --cert D:\temp\stage1-cert.pem --key D:\temp\stage1-key.pem --port 18443
```

From the host use `https://localhost:18443/update/manifest.json`; from a NAT
guest/emulator use `https://10.0.2.2:18443/update/manifest.json`. The client
must trust the test CA explicitly; do not install it into OS trust stores.

## Status

The publisher was exercised with a test key and the Stage 0 MSI/APK; the
manifest was signed (`ES256-DER`) and `SHA256SUMS.txt` was produced. The
Windows MSI version in that smoke test was not a real 1.3.36 build, so it is a
pipeline test only, not an installable update package.

## Choosing the v2 update channel

Windows Release and the WiX installer default to `stable`. For QA use
`MigaInstaller.Wix/build.ps1 -UpdateChannel qa` or build the client directly
with `-p:MigaUpdateChannel=qa`. Debug defaults to `qa`.

Android debug uses `qa`. Android release uses `stable` unless built with
`-PmigaQaRelease=true` or a version ending in `-qa`. The APK personalization
script keeps its historical QA default. Pass `-UpdateChannel stable` for a
stable APK and provide the reviewed server assets. MSI personalization retains
the channel of the supplied MSI. Changing the source host never changes
the path `/update/<channel>/v2/manifest.json` or the expected signed channel.

## First-install site type

Use `-UpdateSource https://owner.example.org` with either personalizer for an
update mirror. Add `-FullPortal` only when the same site also serves the MIGA
catalog at `/api.php`. The flag requires a portal-aware MSI or Android project
(1.4.1+). No network probe determines the site type. Old seeds and unmarked
mirrors leave the standard catalog unchanged.

The application remembers the first portal default locally on launch, separately
from manual catalog and update settings. Shared upgrades preserve that default.
Downloaded lists keep their own source URL and remote ID.

Keep personalized first-install packages separate from signed update artifacts.
Changing package bytes changes the SHA-256. Continue serving the original shared
MSI/APK referenced by each signed v2 manifest at its original path.

## GitHub release assets for miga-mirror

GitHub export requires PowerShell 7 on Windows, Windows Installer and Android SDK
build-tools (set `ANDROID_HOME` or `ANDROID_SDK_ROOT` for a custom SDK path).
Build both APK variants even for Windows-only fixes. Set Android versionName to
`<Release>-qa` for QA or `<Release>` for stable and increment versionCode.
The publisher checks ProductVersion and the actual APK identity against the
release and manifest. For prebuilt portal assets use matching names
`MIGA-<Release>-full.msi` and `MIGA-<Release>-full.apk` (or both `-light`).

Add `-GitHubReleaseDir D:\temp\miga-1.3.40-assets` to a normal
`publish-v2.ps1` invocation. Choose a new directory outside the served root.
The script reports its path as `github_release_dir` and makes no network calls.
Upload only that directory’s contents as individual assets without renaming them.
It contains the signed v2 `manifest.json`, shared MSI and APK, personalized ZIPs
for configured sites, and the MSP when supplied. Use a prerelease for `-Channel qa` and a regular release for
`-Channel stable`. Keep the signing key and the normal site output private
when preparing the GitHub upload.

### Personalized first installs in the same GitHub release

For automatic packaging, add the following arguments to the existing
`publish-v2.ps1` release job on every build. Both lists are optional.

```powershell
-GitHubReleaseDir D:\build\github-assets `
-FullPortalOrigins 'https://a.example.org','https://b.example.org' `
-LightMirrorOrigins 'https://mirror.example.org' `
-ServerAssets D:\build\reviewed-assets
```

The job uses the shared Windows package, Android version, channel, manifest
key and CLI automatically. Optional `-CertificateThumbprint` and `-ApkSigner`
are forwarded to the personalizers. Only after every requested site succeeds
does the complete GitHub asset directory appear. The release job can upload
its contents as before. With neither list the publisher reads `sites.json`.
`-NoSiteBundle` skips only the separate legacy site layout's bundle.

To add sites later on the signing machine (Windows, PowerShell 7.2+, current Release build of
`miga-update.exe`), save the JSON summary of the original `publish-v2.ps1`
run outside the asset directory. Use the trusted summary from that build.
Its `v2_manifest_sha256` pins the exact signed bytes. Never derive that pin
from a downloaded manifest. The following prepares two full portals locally.

```powershell
$release = Get-Content D:\private\publish-summary.json -Raw | ConvertFrom-Json
.\tools\update-publish\publish-sites.ps1 -SiteOrigin 'https://a.example.org','https://b.example.org' `
    -GitHubReleaseDir $release.github_release_dir -ManifestSha256 $release.v2_manifest_sha256 `
    -KeyFile D:\private\manifest-key.json -Msi D:\build\MIGA-1.4.2-x64.msi `
    -ServerAssets D:\build\reviewed-assets -FullPortal
```

Omit `-FullPortal` for light mirrors. Use the same shared MSI bytes, Android
source revision, native libraries, server assets, four `MIGA_RELEASE_*` settings
and manifest signing key as the shared release. The script checks MSI hash,
product version and APK signer. Use the pre-Authenticode MSI as the shared
artifact for this workflow. Pass `-CertificateThumbprint` to sign the personalized
MSI after injection. Without it, only the bundle attests to MSI integrity.

Each successful origin adds one `miga-site-<sha256>-<full|light>.zip` beside
the original assets. The digest is the 64 lowercase hex digits of SHA-256
over UTF-8 `https://host` (lowercase, no port or final slash). Use public DNS
names or public IPv4 addresses accepted by both personalizers. ZIP contents
are limited to signed `site-bundle.json` and the two files named
`MIGA-<release>-<full|light>.msi` and `.apk` at the root. The signed origin is
public. Upload the ZIPs unchanged with the shared release assets. Existing
ZIPs are never replaced. If a batch fails, retry only the remaining origins.

Run `./tools/update-publish/test-publish-sites.ps1` with Python on PATH for
a disposable-key test using simulated installers and the server verifier.

### On-demand first installs for new mirrors

Set `MIGA_ISSUER_ORIGIN` on the publisher to the public HTTPS origin of the
issuer. The normal GitHub export signs `miga-issuer.json` for the exact
manifest and skips sites.json. Upload it alongside the unchanged shared files.
The mirror supplies its configured public origin and full/light mode when
publishing. It checks the descriptor before contacting the issuer and checks
the returned signed bundle against the release, origin and mode. A failed
request aborts publication. The scheduled sync retries on its next run.
Explicit ZIPs still take precedence. Old mirrors ignore the descriptor.

On the isolated Windows build host use the trusted checkout for each release.
Keep its private signing environment and server assets available as for
publish-sites.ps1. Set the following from the release job, never from HTTP:

* MIGA_EXPORT_DIR, MIGA_MANIFEST_SHA256 (publisher summary v2_manifest_sha256)
* MIGA_SHARED_MSI (original input matching the manifest), MIGA_MANIFEST_KEY,
  MIGA_MANIFEST_CLI (absolute paths)
* MIGA_SERVER_ASSETS for stable, MIGA_APK_SIGNER and MIGA_MSI_CERT when used.
  MSI Authenticode needs this certificate. The bundle signature is separate.

Run one WSGI worker per manifest from tools/update-publish, for example with
`waitress-serve --listen=127.0.0.1:9080 --call site_issuer:from_environment`.
Use a dedicated checkout and cache per worker. Route
`/v1/installers/<manifest-sha256>` to the matching worker behind TLS.
Limit requests and concurrent builds at the gateway. Have the gateway
overwrite forwarded headers and configure the WSGI server to trust only
that gateway for REMOTE_ADDR (for Waitress on loopback add
`--trusted-proxy=127.0.0.1 --trusted-proxy-headers=x-forwarded-for`).
Never expose the worker directly or accept client-supplied forwarded IPs.
The request IP must match the public IPv4 or a DNS address of the site.
Shared egress, CDN-only names and IPv6 literals need a prebuilt ZIP.
This is an address check, not proof of exclusive ownership on shared hosting.
Keep signing credentials and the sibling cache outside the public tree.
Warm the Android build cache before rollout. Requests exceeding the mirror's
120-second timeout can be retried after the build finishes.

### Legacy GitHub installer targets

Without an issuer, `publish-v2.ps1` reads `sites.json` by default. Add each public
portal origin to `full` (updates and rule catalog) or `light` (updates only).
Both lists are public release metadata. Explicit target parameters replace
the file for that invocation. For a shared-only test export, pass
`-FullPortalOrigins @()`. Local stand exports skip the default targets.
Upload **all** files in the resulting GitHub directory. A new mirror needs its
own signed ZIP from the original release checkout before it can automatically
configure first installs. Existing application update packages stay shared.
