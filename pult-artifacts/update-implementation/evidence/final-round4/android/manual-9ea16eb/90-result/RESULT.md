# Android final acceptance round 4 — BLOCKED (HTTPS TLS trust)

- Date: 2026-12-07, ~22:10 MSK
- Role: Android tester; branch `update-mechanism-stage1`; cycle base `9c2aa46`
- Freeze/build commit: `a494ce413647fb8ae224104dc05b7fc66a2781ea`
- Final APK: `pult-artifacts/update-implementation/release-android-round4/MIGA-1.3.21-qa.apk`
- Final APK SHA-256: `9ea16eb8980100816c8ed2e215ce005776138a7d30fd4ada22befa044a760766` (19 293 432 B)
- APK identity: `org.miga.android`, `versionCode=27`, `versionName=1.3.21-qa`, v2 signature, QA cert `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04` — matches baseline 25 cert.
- Manifest reported by coordinator: seq28 `49E4F0DC1F6EB51FD890EF6A49E598DBD6A0A443102E63F14408B2F740F084FF`.
  At run time the served `final-site/update/manifest.json` was **seq29**
  `C970CFD4686F83CA9D273DA603A1E2D2D2D375DB7E195CFCA9414DBAA11C9045`;
  it binds the same APK (`payload.android.sha256=9ea16eb8…`, versionCode 27, size 19 293 432).
  `miga-update verify` for seq29: `OK android/apk ... sequence=29`.
- Baseline APK: `final-android/MIGA-1.3.19-qa-baseline.apk`, `versionCode=25`,
  `versionName=1.3.19-qa`, SHA-256 `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720`.
- AVD: `MigaStage0Updater`, API 34, 720×1280, build type `user`; Play Protect verified enabled
  (`package_verifier_enable=null`), not changed.

## Verdict

**BLOCKED — dependency: trusted HTTPS certificate/CA for the AVD.**

The exact final APK identity and manifest binding are **PASS**, but the required
**HTTPS updater path (not local import)** cannot reach the local stand. The app
pressed «Проверить обновления» with no local manifest/APK selected and returned
«Нет подключения к интернету. Проверьте сеть и повторите.» No HTTP request
reached the stand. TCP forwarding works, so the failure is TLS chain validation:
the AVD system trust store contains 134 roots and **does not contain** the stand's
test CA `MIGA Stage0 Offline Test CA`; the app targets SDK 37, has no
`networkSecurityConfig`, and `UpdateNetwork` uses the platform default trust
manager. A production AVD without root cannot add a system CA.

Because the HTTPS path is blocked, PackageInstaller confirm/cancel,
Play Protect, data/version and the revoked:true Retry regression were **not
reached**. No local import, no `adb install` of the final APK, no verifier
disable, and no other APK were used as a substitute. The signed `revoked:true`
manifest was also not available; that is a second BLOCKED dependency.

## Checks

| ID | Result | Evidence / reason |
|---|---|---|
| A4-01 identity/signature | **PASS** | `00-inputs/final-apk.sha256.txt`, `apk-badging.txt`, `apk-certs.txt`, `manifest-payload.json`; cert = baseline `d35c82d7…` |
| A4-02 final HTTPS manifest, no local import | **BLOCKED (TLS trust)** | `02-https/ui-error-visible.xml/.png`, `app-error.txt`, `https-server.log.err` (no GET), `system-ca-check.txt`, `README-BLOCKED.txt` |
| A4-03 permission + PackageInstaller | **BLOCKED** | HTTPS update offer never obtained; not entered |
| A4-04 confirm success/version/data | **BLOCKED** | same dependency; Play Protect would still need evaluation |
| A4-05 cancel | **BLOCKED** | no system dialog reached |
| A4-06 Play Protect | **NOT EXERCISED** | verifier settings recorded enabled; no install attempt |
| A4-07 cancel → signed revoked:true → Retry | **BLOCKED** | `revoked:true` manifest unavailable **and** HTTPS path blocked |
| A4-08 pause across restart | **BLOCKED** | depends on A4-07 |
| A4-09 stale permission screen after success | **BLOCKED** | success not reachable |
| A4-10 installed artifact = final | **BLOCKED** | final not installed |

## HTTPS blocker details

- `adb reverse tcp:18443 tcp:18443` is present (`host-18`).
- TCP from the AVD to `127.0.0.1:18443` succeeds (`nc` RC=0), so the reverse
  tunnel itself works.
- The stand is listening on host `0.0.0.0:18443`; its access log has **no**
  `GET /update/manifest.json` for this check.
- AVD `ro.build.type=user`; `adb root` denied (`adbd cannot run as root in
  production builds`); system partition read-only.
- Pulled/decode of `/system/etc/security/cacerts` (134 roots): no subject
  containing `MIGA`/`Stage0`. The test CA is absent.
- App is `targetSdk=37`; manifest has no `networkSecurityConfig`; update
  transport uses the platform default trust manager (`UpdateNetwork.kt:14-17,
  126-153`). User-added CAs are not trusted by default for targetSdk ≥24.
- Therefore TLS validation fails before any HTTP request. This is an
  infrastructure dependency, not a product PASS/FAIL.

## Dependencies needed to unblock

1. Trusted TLS for the AVD: install the test CA into the **system** trust store
   (needs root/writable-system AVD) or serve the stand with a certificate/CA
   already trusted by the AVD. Do not use local import or disable verification.
2. Confirm intended final manifest: lead supplied seq28 `49E4…`; the served
   site is seq29 `C970…`. Both bind final APK `9EA16EB8…`; use the exact final
   sequence agreed by the coordinator and record it.
3. Signed `revoked:true` revocation-only manifest over HTTPS, sequence above the
   current one, for the A4-07 regression.

## Evidence layout

Root: `pult-artifacts/update-implementation/evidence/final-round4/android/manual-9ea16eb/`

- `00-inputs/` — APK SHA/badging/certs, manifest copy + payload + verify,
  provenance (freeze, lead seq28, served seq29, baseline).
- `01-baseline/` — baseline package state, version, installed APK SHA,
  AVD/verifier environment.
- `02-https/` — update screen, HTTPS error UI XML/PNG, logcat, server log,
  `adb reverse`, TCP test, system CA absence, blocker README.
- `90-result/` — `result.json`, `RESULT.md`, `SHA256SUMS.txt`.
