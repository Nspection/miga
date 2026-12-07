# Codex handoff вЂ” round 2 (review fixes)

Branch: `update-mechanism-stage1`
Base for this round: `3f7721f`
Frozen code: Windows **`ff9f702`**, Android **`aef27c9`**
No merge into `master`; no release, site, VPS, physical phone, or host MSI/APK install.

## Packages (authoritative)

| Artifact | Size | SHA-256 |
|---|---:|---|
| `pult-artifacts/update-implementation/release-1336/MIGA-1.3.36-x64.msi` | 82 432 325 | `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` |
| `.../release-1336/MIGA-1.3.36-x64.msp` | 9 703 424 | `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` |
| `.../final-android/MIGA-1.3.20-qa.apk` | 19 286 747 | `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B` |
| `.../final-site/update/manifest.json` seq 23 | вЂ” | `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6` |

MSI identity: ProductVersion `1.3.36`, ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`,
UpgradeCode `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`, language 1049, CA sequence
`UpdateSignal 1397 -> UpdateWaitForGui 1398 -> UpdateRelaunch 6601`.
Linux payload: `miga_server` 1.3.0.8, 10 948 096 B,
`E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF`.
Runtime: 10.0.13 (10.0.14 was not available on the build host).
MSP: base ProductCode `{CCED2678-4A6D-4987-A335-55DE9C6FF523}` / base 1.3.35,
small update via `PatchBaseline`.

Android: `org.miga.android`, versionCode 26, versionName 1.3.20-qa, v2 signature,
cert SHA-256 `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`.
APK is a QA stand build with `https://localhost:18443/update/manifest.json` and
local-source permission.

## Verification

- `miga-update verify` (seq 23): OK windows/msi, windows/msp (base 1.3.35), android/apk.
- TLS stand: `GET https://localhost:18443/update/manifest.json` = 200; downloaded hash matches.
- Tools: 46/46.
- Windows updater after `ff9f702`: 23/23; Android after `aef27c9`: 281/281 (32 suites, 82 update tests).
- Windows VM (integration round 2, exact MSI `DD988вЂ¦`, base 1.3.35):
  3010 upgrade PASS: ARP 1.3.36, app `8009EC09вЂ¦`, service `EAF520CDвЂ¦`,
  WinDivert `8DA08533вЂ¦`, config `51963602вЂ¦` preserved, service/driver Running.
  Evidence: `evidence/integration-round2/runs/win-final-3010-01/`.
- Cancel/1618/retry, MSI failure/service recovery, MSP chain: **BLOCKED** вЂ” VM
  harness runs did not complete; see `INTEGRATION-ROUND2.md`. Windows 3010 is
  the only exact-package runtime PASS.
- Android final APK: PackageInstaller attempt was rejected by **Play Protect**
  (`INSTALL_FAILED_VERIFICATION_FAILURE`, `VerifyApps REJECT`); version stayed 25.
  Evidence: `evidence/integration-round2/android-final-playprotect.log`,
  `android-final-result.txt`.
  A1/A2 on an earlier v26 test APK passed; that result is **not** final-APK provenance.

## What was fixed vs. review

- R1: revocation persisted immediately after authentication, before any platform /
  applicability / `revoked:true` early return; separate monotonic counter; Windows and
  Android; read-back / witness storage.
- R2: retry matrix keyed by `(channel, sequence, manifest_sha256)`: same seq + same hash
  allowed after cancel/1618; lower seq rejected; same seq + different hash
  `UPD_SEQUENCE_CONFLICT`; tests on both platforms.
- R3 Windows: fail-closed trusted directory (owner, explicit write ACEs, reparse, write
  probe, recheck before msiexec); durable marker before stopping the service; marker
  retained for 0/3010/1603; recovery watchdog restores previous service and starts GUI in
  the initiator session; 3010 retained across the reboot boundary; service/hash/version
  checked before success.
- Android UX: UTF-8 Russian texts restored; no-update mapping.
- MSI: corrected Russian encoding, full Linux 1.3.0.8 payload and ServerAdmin, runtime
  10.0.13; MSP PatchBaseline resolved WIX0246.

## Remaining blockers / conditions

1. **Runtime 10.0.13 vs 10.0.14** вЂ” build host has no 10.0.14; either accept 10.0.13
   explicitly or rebuild with 10.0.14.
2. **MSP runtime chain** (1.3.35 -> MSP -> full 1.3.36 over MSP) вЂ” metadata verified,
   VM chain pending.
3. **Android final APK** вЂ” Play Protect rejects `D5D3D70DвЂ¦`; need allowlist/upload or a
   reproducible test environment policy. A1/A2 final-APK provenance is not established.
4. **Windows W1 full app path / W5 rollback** on final package; integration runs pending.
5. Kaspersky and real VPN were excluded by the owner.
6. Authenticode for MSI/MSP is not configured.
7. P2/P3 residuals: state `WriteAtomic` read-back, backup ACL helper, recovery service
   backoff, `HomeShowApply` check, mojibake comments.

## Role artifacts

- `ARCH-A-REVOCATION.md` вЂ” security rules and final PASS/FAIL for R1/R2; R3 residual list.
- `ARCH-B-COMPAT-RECOVERY.md` вЂ” compatibility matrix and recovery scenarios.
- `DESIGNER-ROUND2.md` вЂ” UX audit (P0 sequence burn, 3010, service failure, Android text).
- `BUILD-ENGINEER-ROUND2.md` вЂ” exact MSI/MSP commands, ELF/runtime/encoding checks.
- `REVIEWER-ROUND2.md` вЂ” independent checklist and verdict.
- `JUDGE-ROUND2.md` вЂ” three-axis verdict frame/final.
- `INTEGRATION-ROUND2.md` вЂ” VM/AVD runs, hashes, PASS/FAIL/BLOCKED.

## Stop rule

Do not merge to `master` or publish until the integration matrix and the final APK
provenance are resolved. Windows runtime tests must remain in a disposable VM; Android
tests in an AVD; never install these packages on the host.
