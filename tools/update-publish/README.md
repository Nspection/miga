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

Add `-GitHubReleaseDir D:\temp\miga-1.3.40-assets` to a normal
`publish-v2.ps1` invocation. Choose a new directory outside the served root.
The script reports its path as `github_release_dir` and makes no network calls.
Upload only that directory’s contents as individual assets without renaming them.
It contains the signed v2 `manifest.json`, shared MSI and APK, plus the MSP
when supplied. Use a prerelease for `-Channel qa` and a regular release for
`-Channel stable`. Keep the signing key and the normal site output private
when preparing the GitHub upload.
