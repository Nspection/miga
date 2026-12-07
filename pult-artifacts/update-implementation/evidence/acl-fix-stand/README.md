# ACL-fix Stage 1 — QA baseline 1.3.36 / target 1.3.37 test stand

Дата: 2026-12-07. Freeze/ACL-fix commit: **`47d0961`** (`stage1: fix ACL write mask for read-only Users ACE`).
Public packages/site/VPS not changed; Android packages not changed; MSP not rebuilt. MSI/APK on host not installed.

## 1. Packages

| Artifact | Size | SHA-256 | ProductVersion / ProductCode |
|---|---:|---|---|
| `packages/MIGA-1.3.36-x64-qa.msi` | 82 456 901 | `4db48dd4456234f8f79cee714c506be8b4f2931062dfb3dfdf4153ed50c953ad` | 1.3.36 / `{CCB45C73-F5B2-4D0A-824D-7954EDD40DD4}` |
| `packages/MIGA-1.3.37-x64-test.msi` | 82 452 805 | `2b7af9646f3fb826e8ef8ade5c0cb035ff51bc3d290bbaad65fb07f41f53d009` | 1.3.37 / `{59FA12F2-ABCE-4F2F-AE46-6E06A6D45E50}` |

Both: UpgradeCode `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`, language 1049, Linux ELF
`E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF` (1.3.0.8),
runtime 10.0.13, Authenticode NotSigned. Target is **test-only**, not for public `packages/`.

Hashes inside MSI:

| File | Baseline 1.3.36 | Target 1.3.37 |
|---|---|---|
| `MIGA.exe` | `fd63c52ce3c2a9e1158dff7d3394d7abf5eb85e7fc2579f6c00157bc1aeb65e4` | `fd63c52ce3c2a9e1158dff7d3394d7abf5eb85e7fc2579f6c00157bc1aeb65e4` |

`MIGA.exe` ProductVersion = `1.3.5+47d0961f8904eae726ef904a6a40bcdd648d058e`
(файл собран из ACL-fix `47d0961`).
| `miga_client.exe` | `309d70a0edf80a87742677a64d8a560951794ce9e9e4aff0e9c96c134c66f913` | `c83be3f5ec1b747753367f179ac75fdfc1c41fb3863c336b7d2b85b8feedd106` |
| `miga_diagnostics.exe` | `3e7ca8caf0451530cc4c283dbdb5c94fdc8ebee94ce2d3f63d6485b601b085e0` | same |
| `WinDivert64.sys` | `8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2` | same |
| `miga_server` | `e426935cfa9bb352bdf65619d9fce85028956cc144586a40c780f7daacb99caf` | same |

## 2. Signed manifest seq 41 (target only)

`seq41/update/manifest.json`:

| Field | Value |
|---|---|
| Size | 1 320 B |
| SHA-256 | **`22b5fa07db7181a1656c0b6b92c14c592c670c92b5bd8ff4630175040bd49ddf`** |
| Payload SHA-256 | `ed143e0281cb3244f3fdee364ccadd494579adcb0f760d17caaa1e033e660222` |
| Sequence / key | **41** / `miga-upd-2026a`, ES256-DER |
| Windows block only | `product_version=1.3.37`, `min_supported=1.3.36`, no Android block |
| Artifact | `https://localhost:18443/update/MIGA-1.3.37-x64-test.msi`, 82 452 805 B, `2b7af964…` |
| Post-install hashes | app `fd63c52c…`, service `c83be3f5…`, driver `8da08533…` |
| Validity | `2026-12-07T19:54:57Z` … `2027-01-06T19:59:57Z` |

`miga-update verify` (keyring `D:\miga-update-keys\stage1-final.keyring.json`, context
`contexts/windows-from-1336.json`, allowed host `localhost`, exact target MSI):
**`OK windows/msi channel=qa sequence=41 key=miga-upd-2026a`**, exit 0.
Evidence: `seq41/update/verify.txt`, `seq41/update/verify.json`, `SHA256SUMS.txt`.

Seq40 baseline manifest is **not created**: baseline 1.3.36 is installed directly; the update
under test is 1.3.36 → 1.3.37, so only seq41 is needed.

## 3. HTTPS stand

Current detached server (host):

```
python D:\miga-dev\tools\update-publish\serve.py --root <...>\seq41 `
  --cert D:\miga-dev\Build\acl-fix-pki\server-cert.pem `
  --key  D:\miga-dev\Build\acl-fix-pki\server.key --port 18443 --bind 0.0.0.0
```

- Manifest URL: **`https://localhost:18443/update/manifest.json`**
- Package URL: **`https://localhost:18443/update/MIGA-1.3.37-x64-test.msi`**
- Smoke: HTTP 200, downloaded manifest SHA-256 = `22b5fa07…`; package HEAD 200,
  `Content-Length: 82452805` (`seq41/https-headers.txt`, `seq41/downloaded-manifest.json`).
- Previous server on 18443 (final-site root) stopped; **final-site files unchanged**.
  Restart it with the old command when the test stand is no longer needed.

## 4. CA / leaf for Android AVD

Test PKI generated for this stand (private keys outside git):

| File | SHA-256 |
|---|---|
| `pki/root-ca.pem` | `4e47a7cca1e35df3c28b6f79816d84940a64a030ff195518be6009feb073c5cf` |
| `pki/root-ca.der` | `12e57aa787aa8829132ebc8d5f9d99393ee203638658e452e68f16ab188dc9de` |
| `pki/server-cert.pem` | `bf8699399182ced2852fa569d9d597d047439408e54558bb2fc3f267bbe1566c` |

- CA: `CN=MIGA ACL Fix Test CA`; **subject_hash_old `68593eef`** (confirmed by tester-android).
- Leaf: `CN=localhost`, issuer `MIGA ACL Fix Test CA`, SAN
  `DNS:localhost, IP:127.0.0.1, IP:10.0.2.2`; valid until 2027-12-07.
- Android AVD must be **userdebug with writable system** (production AVD cannot add system CA):
  `adb root`, `adb remount`, put PEM as `/system/etc/security/cacerts/68593eef.0`,
  `chmod 644`, `chown root:root`, `restorecon`, reboot; `adb reverse tcp:18443 tcp:18443`.
  System trust stays enabled; TLS is not disabled.
- Full procedure confirmed in tester-android message; if userdebug/root is unavailable, AVD
  TLS is **BLOCKED** (no writable system trust), not bypassed.

## 5. Reproduction commands

```powershell
# Packages were built by lead from 47d0961; not rebuilt by build-engineer:
# baseline: build.ps1 -ProductVersion 1.3.36 ... -OutputDirectory release-acl-baseline1336
# target:   build.ps1 -ProductVersion 1.3.37 ... -OutputDirectory release-acl-target1337

# Manifest seq41
powershell -NoProfile -ExecutionPolicy Bypass -File tools\update-publish\publish.ps1 `
  -PayloadTemplate <evidence>\acl-fix-stand\payloads\target-1337.json `
  -KeyFile D:\miga-update-keys\stage1-final.key.json -KeyId miga-upd-2026a `
  -OutDir <evidence>\acl-fix-stand\seq41\update -Sequence 41 `
  -WindowsPackage <evidence>\acl-fix-stand\seq41\staging\MIGA-1.3.37-x64-test.msi `
  -AppSha256 fd63c52ce3c2a9e1158dff7d3394d7abf5eb85e7fc2579f6c00157bc1aeb65e4 `
  -ServiceSha256 c83be3f5ec1b747753367f179ac75fdfc1c41fb3863c336b7d2b85b8feedd106 `
  -WindivertSha256 8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2 `
  -PublicBaseUrl https://localhost:18443/update
```

## 6. Files

- `packages/` — both MSIs (test target included; do not publish).
- `seq41/update/` — manifest, payload, test MSI, SHA256SUMS, verify.
- `pki/` — public certs only; private keys in `D:\miga-dev\Build\acl-fix-pki`.
- `contexts/windows-from-1336.json` — verify context.
- `https-server.log`, `https-server.err` — stand.
- `SHA256SUMS.txt` — all public test artifacts.
