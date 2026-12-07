# Stage 1 update mechanism — final Codex handoff

Branch: `update-mechanism-stage1`. Base for the review: `3f7721f`.
No merge to `master`; no site/VPS/DNS/certificate/physical-phone changes; no release.
This is the final handoff for independent re-check; Codex decides acceptance.

## 1. Exact commits

| Purpose | Commit |
|---|---|
| Windows updater/security fixes (frozen code) | `ff9f702` |
| Android updater/UX fixes (frozen code) | `aef27c9` |
| Build/installer encoding and MSP PatchBaseline | `9d201ad`, `fc77497`, `a2ead7d` |
| Documentation, evidence, final verdicts | `50ab078` (HEAD at handoff) |

`git diff ff9f702..50ab078 -- MIGA Agent miga_android` is empty: final docs/evidence
do not change the code. Verify with:

```powershell
git log --oneline 3f7721f..50ab078
git diff --stat ff9f702..50ab078 -- "MIGA Agent" miga_android
```

## 2. Packages (built)

| Artifact | Size | SHA-256 |
|---|---:|---|
| `pult-artifacts/update-implementation/release-1336/MIGA-1.3.36-x64.msi` | 82 432 325 | `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` |
| `.../release-1336/MIGA-1.3.36-x64.msp` | 9 703 424 | `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` |
| `.../final-android/MIGA-1.3.20-qa.apk` | 19 286 747 | `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B` |
| `.../final-site/update/manifest.json` seq 23 | — | `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6` |
| published MSP base 1.3.35 | 81 228 002 | `90646EE76B3E0C91D50A420F8341AF7F334F6528B37F121B63A03D9C95BF4B8C` |

MSI: ProductVersion 1.3.36, ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`,
UpgradeCode `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`, language 1049; CA sequence
1397/1398/6601; Linux ELF `miga_server` 1.3.0.8 (10 948 096 B,
`E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF`), runtime
10.0.13. MSP: base 1.3.35 ProductCode `{CCED2678-4A6D-4987-A335-55DE9C6FF523}`.
APK: `org.miga.android`, versionCode 26, 1.3.20-qa, v2, cert
`d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`.
Authenticode for MSI/MSP is not configured.

`miga-update verify` (manifest seq 23): OK `windows/msi`, `windows/msp`
(base 1.3.35), `android/apk`. HTTPS local stand returns 200. See
`final-site/update/verify-windows-full.txt`, `verify-windows-msp.txt`,
`verify-android.txt`, `https-smoke.txt`.

## 3. What was actually installed vs only built

**Installed and tested on Windows VM (exact MSI `DD988…`):**

- clean 1.3.35 → full MSI, service initially running: **3010**, reboot, ARP
  1.3.36, app/service/driver hashes correct, config preserved, service Running.
- clean 1.3.35 → full MSI, service initially stopped: **exit 0**, ARP 1.3.36,
  hashes/config correct, service remains Stopped.
- clean 1.3.35 → forced MSI failure: **exit 1603**, version/app/config remain
  1.3.35/old, service remains Running.
- The full-MSI runs above used `/qn` without `MIGA_WAIT_*`, so `UpdateSignal`/
  `UpdateWaitForGui` were skipped; they are installation-level proofs, not the
  full app-driven CA/GUI/relaunch path.

**Not installed:**

- MSP `F5E5…`: `/p` returned **0** and logged “Update installed successfully”,
  but ProductVersion stayed 1.3.35 and `MIGA.exe`/`miga_client.exe` hashes did
  not change. **Runtime FAIL / no-op**, not success. Full MSI is the supported
  fallback; there is no automatic MSP→full fallback.
- final Android APK `D5D3…`: system PackageInstaller reached, then Play Protect
  `VerifyApps REJECT` / `INSTALL_FAILED_VERIFICATION_FAILURE`; app stayed
  versionCode 25. **Install FAIL** on this AVD. A1/A2 on an earlier v26 APK are
  historical only and are not final-APK acceptance.

## 4. Matrix — PASS / FAIL / BLOCKED

| ID | Scenario | Result | Evidence / reason |
|---|---|---|---|
| W-3010 | 1.3.35 → full 1.3.36, service running, reboot required | **PASS** | `evidence/integration-round2/runs/win-final-3010-01/` (result, msi.log, postreboot) |
| W-FULL-STOPPED | 1.3.35 → full 1.3.36, service initially stopped | **PASS** | `evidence/full-stopped.json`, `full-stopped.log`; exit 0, service Stopped, hashes/config correct |
| W-1603 | forced MSI failure, config/service restore | **PASS (fail-closed)** | `evidence/fail1603.json`, `fail1603.log`; exit 1603 before InstallValidate, version/app/config 1.3.35, service Running |
| W-CANCEL-1602 | interactive cancel, retry same manifest | **BLOCKED** | UI Automation could not click the Windows Installer cancel; no 1602. `runs/win-final-cancel-03/...` |
| W-1618 | another installation busy / retry | **BLOCKED** | not run; no primary log |
| W-SESSION-CA | real app-driven handshake, GUI close, CA wait/relaunch | **BLOCKED** | full-MSI `/qn` runs skipped CA; 3010 run not app-driven |
| W-MSP | 1.3.35 → MSP → full over MSP | **FAIL** | MSP exit 0 but no file/version change; `msp-only.json/log`; pilot only |
| A-FINAL | final APK PackageInstaller success/cancel/data | **FAIL** | Play Protect REJECT, app remains 25; `android-final-result.txt`, `android-final-playprotect.log`, UI XML |
| A-OLD | earlier v26 APK A1/A2 | **reference only** | `evidence/android-packageinstaller/`; not final APK |
| M-SEQ23 | manifest/hash/verify/TLS | **PASS** | verify full/MSP/Android; HTTPS 200 |
| T-WIN | Windows updater regressions | **PASS** | `evidence/windows-updater-ff9f702.log`: 23/23 |
| T-AND | Android unit tests | **PASS** | `evidence/android-tests-r1r2/SUMMARY.txt`: 281/281, 0 failures |
| T-TOOLS | manifest/publisher tests | **PASS** | 46/46 |

A FAIL here means the run occurred and deviated. A BLOCKED row is not a PASS.

## 5. Review and verdicts

- Independent Reviewer (`REVIEWER-ROUND2.md`): code **PASS-P2 / conditional GO**;
  Windows full MSI **PASS installed** (3010, stopped-service, 1603 fail-closed);
  MSP excluded from release; Android final not accepted; cancel/1618/full CA open.
  Public release **NO-GO**.
- Judge (`JUDGE-ROUND2.md`): code GO; packages **FAIL partial** (MSI PASS, MSP
  FAIL, APK FAIL); cross-platform partial; public release **NO-GO**.
- Reviewer did not author the fixes; final evidence was reviewed at `c268597`
  and code is unchanged through `50ab078`.

Known remaining gaps: app-driven CA/relaunch, cancel/1618/retry, MSP runtime,
Android final APK install/data/VPN, runtime 10.0.13 vs 10.0.14, Authenticode,
and P2/P3 residuals (state write read-back, backup ACL helper, recovery backoff,
`HomeShowApply`, mojibake comments).

## 6. Verification commands

```powershell
# hashes
Get-FileHash release-1336\MIGA-1.3.36-x64.msi -Algorithm SHA256
Get-FileHash release-1336\MIGA-1.3.36-x64.msp -Algorithm SHA256
Get-FileHash final-android\MIGA-1.3.20-qa.apk -Algorithm SHA256

# manifest
miga-update verify --manifest final-site\update\manifest.json `
  --keyring Build\stage1-codex-review\pinned-public-keyring.json `
  --context Build\stage1-codex-review\context-windows-1.3.35.json `
  --now 2026-12-07T18:20:00Z --allowed-host localhost `
  --artifact final-site\update\MIGA-1.3.36-x64.msp

# Windows VM only
msiexec /i "C:\...\MIGA-1.3.36-x64.msi" /qn /norestart /l*v "C:\...\msi.log"
msiexec /p "C:\...\MIGA-1.3.36-x64.msp" /qn /norestart /l*v "C:\...\msp.log"
```

The exact context/keyring paths used for the checked logs are under
`Evidence/integration-round2/baseline/`; the local HTTPS stand is
`tools/update-publish/serve.py --root final-site --port 18443`.

## 7. Parallel download-site project

Design only, no implementation: `pult-artifacts/download-site-design/`.
Chosen: owner VPS page + v2 relative signed manifest + `miga-mirror`; v1 official
unchanged; Windows managed MSI property / post-install `.miga-source`, Android
post-install `.miga-source`; source separate from VPN; full MSI path, no MSP
dependency. This project did not modify code/site/VPS and does not affect the
Stage 1 handoff above.
