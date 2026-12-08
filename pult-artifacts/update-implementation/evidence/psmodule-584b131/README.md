# PSModulePath cycle — QA MSI 1.3.36 / target 1.3.37 + manifest seq50

Дата: 2026-12-08. Final code HEAD: **`584b131`** (`stage1: add PS7 PSModulePath recovery regressions`, parent `cd907ad`).
Both packages built from one clean worktree at `584b131`; public `packages`/`final-site` not changed; MSP and Android not touched.

## 1. Packages

| Artifact | Size | SHA-256 | ProductVersion / ProductCode |
|---|---:|---|---|
| `baseline-1336/MIGA-1.3.36-x64.msi` | 82 456 901 | `74edf33f30338ab3f591c58e5427042d4b468b342ae038b9ad46ae9e75898b1f` | 1.3.36 / `{417D2548-10DB-4726-9A8F-0BF7EF1CAE6D}` |
| `target-1337/MIGA-1.3.37-x64.msi` | 82 465 093 | `4f7d6a75eefa89e1c009766f775a31488c2a127a07374ab30ad4402c2ab40535` | 1.3.37 / `{34A54C77-D01A-4A75-8B47-E63C81AEBD89}` |

Both: UpgradeCode `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`, language 1049, Linux ELF
`E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF` (1.3.0.8), runtime 10.0.13, Authenticode NotSigned.

Inside MSI (from `verification.json`):

| File | Baseline 1.3.36 | Target 1.3.37 |
|---|---|---|
| `MIGA.exe` | `cd2c3f208e6c51a32cfbe1235a445ad3d74a5f5d9c7e4b251472562dafcca3e8` | same |
| `miga_client.exe` | `8a9eedec0654f192b8c0f608bbfe959c69d6e2d35121f81dd1898cd0d4d6c2ac` | `7c288dfe451c7f1b0217efccaef82fb44de83a191d8b1f0da9fd8dbfd855395b` |
| `miga_diagnostics.exe` | `cd40f9612b75ab727887a487297afcda9e643456cd286c5db3dd1d03d4a2388c` | same |
| `WinDivert64.sys` | `8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2` | same |
| `miga_server` | `e426935cfa9bb352bdf65619d9fce85028956cc144586a40c780f7daacb99caf` | same |

## 2. VerifyPackage

`build.ps1 -Verify` ran `MigaInstaller.Wix\tests\VerifyPackage.ps1` for both builds:
**exit 0**, each `verification.json`: `verified_file_count=527`, 1 shortcut,
same-version upgrade, `remove_existing_products_sequence=6501`,
client service GUID `{E4C5364D-39C7-591B-8569-B3624AA4F584}`.

- `verify-1336.json` — baseline; `apphost_search_check = SKIPPED: PowerShell 5.1 cannot load .NET 10 HostModel`.
- `verify-1337.json` — target; same skip.
- All other checks passed (identity/features/files/hashes/desktop feature/private runtime/CA/service transaction/upgrade).
- The skipped sub-check was the exact `HostWriter.GetSearchOptionBytes` comparison: PS 5.1 cannot load the
  .NET 10 `Microsoft.NET.HostModel` assembly (type loader fails). The build itself passes
  `AppHostDotNetSearch=AppRelative` / `AppHostRelativeDotNet=Runtime`; the embedded runtimeconfig
  bytes check still runs. Exact tooling patch: `VerifyPackage-ps51.patch`.
- Tooling-only PS 5.1 fixes (not product code): constructor reflection instead of ambiguous
  `[Activator]::CreateInstance`, simple C# byte search instead of `AsSpan`, and the HostModel check
  marked skipped with a warning. Product MSI contents are unaffected.

Build logs: `build-1336.log`, `build-1337.log` (WiX `WIX1152`/`WIX1076`, 0 errors).

## 3. Signed QA manifest seq 50

`seq50/update/manifest.json`:

| Field | Value |
|---|---|
| Size | 1 328 B |
| SHA-256 | **`4530aac11c98fe54d9ba78d0c9cb9263c35c270cb313c75bc48ef93d58cf7192`** |
| Payload SHA-256 | `281e2e7ce6c72d3d36e90125b05d2fae70f09ad9da7708c354296f57d17d4a73` |
| Sequence / key | **50** / `miga-upd-2026a`, ES256-DER |
| Platform block | windows only, `product_version=1.3.37`, `min_supported=1.3.36` |
| Artifact | `https://localhost:18443/update/MIGA-1.3.37-x64-test.msi`, 82 465 093 B, `4f7d6a75…` |
| Verify | `OK windows/msi channel=qa sequence=50 key=miga-upd-2026a`, exit 0 |

Evidence: `seq50/update/verify.txt`, `seq50/update/verify.json`, `seq50/update/SHA256SUMS.txt`.

## 4. Test HTTPS endpoint

Detached local server (PID 46672) serves `seq50` on 18443 with the existing test CA/leaf
(`Build\acl-fix-pki`, SAN localhost/127.0.0.1/10.0.2.2):

- URL: **`https://localhost:18443/update/manifest.json`**
- package: `https://localhost:18443/update/MIGA-1.3.37-x64-test.msi`
- smoke: HTTP 200; downloaded manifest SHA-256 = `4530aac1…`; package HEAD 200 / 82 465 093.
- `final-site` files unchanged; MSP/Android untouched.

## 5. Commands

```powershell
git -C D:\miga-dev worktree add --detach D:\miga-dev\Build\build-psmodule-584b131 584b131f140706eab1e05b11b61205a132e33d39
# WinDivert archive copied to <worktree>\Build\msi-deps

powershell -NoProfile -ExecutionPolicy Bypass -File <worktree>\MigaInstaller.Wix\build.ps1 `
  -ProductVersion 1.3.36 -ServerBinary <ELF> -ServerAdminPackage <bundle> `
  -ServerAdminManifestSha256 DB5629543A512466AE09916ADFAE3BB988D59517CE407A5FA8C9CC02F9F5172B `
  -DotNetRuntimeVersion 10.0.13 -OutputDirectory <evidence>\baseline-1336 `
  -Verify -VerificationDirectory <verify-1336>

# same for -ProductVersion 1.3.37 -OutputDirectory <evidence>\target-1337
```

Manifest was signed with `tools/update-publish/publish.ps1` (key `D:\miga-update-keys\stage1-final.key.json`,
key id `miga-upd-2026a`, sequence 50, target MSI renamed `MIGA-1.3.37-x64-test.msi`).

## 6. Limitations

- `apphost_search_check` skipped under PS 5.1 (tooling, not package); all other VerifyPackage checks PASS.
- `MIGA.exe` ProductVersion still `1.3.5+584b131…`; MSI ProductVersion is 1.3.36/1.3.37.
- Authenticode not configured.
- Packages not installed on host; target is stand-only, public release out of scope.
