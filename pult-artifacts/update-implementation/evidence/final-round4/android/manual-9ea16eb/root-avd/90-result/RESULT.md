# Android final acceptance — round 4 root AVD

- Date: 2026-12-07 23:55 MSK
- Cycle base: `595c5af0083c569dfd28c971551c4cfd65a3a818`
- APK: `pult-artifacts/update-implementation/release-android-round4/MIGA-1.3.21-qa.apk`
- APK SHA-256: `9EA16EB8980100816C8ED2E215CE005776138A7D30FD4ADA22BEFA044A760766`
  (19 293 432 B)
- Identity: `org.miga.android`, `versionCode=27`, `versionName=1.3.21-qa`,
  **APK Signature Scheme v2 only** (`v2=true`, `v3=false`, `v3.1=false`),
  `CN=Android Debug`, cert SHA-256
  `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`
  (matches baseline 25). This is **v2**, not v3-only.
- Baseline: `MIGA-1.3.19-qa-baseline.apk`, 25 / 1.3.19-qa,
  SHA-256 `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720`.

## Verdict

**PASS for A4-01…A4-06, A4-08, A4-10.** The exact final APK was offered by a
signed HTTPS manifest, downloaded by the app, and installed through the stock
PackageInstaller; installed `base.apk` SHA equals the final APK SHA, version is
27/1.3.21-qa, `firstInstallTime` and the dark-theme data survive.

**A4-07 is PARTIAL / BLOCKED for the cancel→retry sequence on the new code.**
The signed `revoked:true` manifest was accepted by v27, recorded a pause and
invalidated the cached install; a repeated check did not open PackageInstaller.
However, a cancel→retry run on v27 needs a signed target APK with
`versionCode > 27`. No such v28/test target was provided. The earlier cancel
was performed on baseline 25 (old updater code), so it does not prove the new
retry path. Dependency: **signed v28/test APK + manifest**.

A4-09 (stale permission after success) was **not run**; success itself was
reached and the app showed the new version normally.

## Environment

- AVD `MigaStage0UpdaterRoot`: API 34, `google_apis/x86_64`,
  `ro.build.type=userdebug`, `ro.debuggable=1`, started with
  `-writable-system -no-snapshot`; `adb root` and `adb remount` work.
- Test CA `MIGA ACL Fix Test CA`, DER SHA-256
  `12E57AA787AA8829132EBC8D5F9D99393EE203638658E452E68F16AB188DC9DE`,
  installed as `/system/etc/security/cacerts/68593eef.0` and in the Conscrypt
  APEX CA store. TLS was **not** disabled.
- HTTPS stand: `https://localhost:18443/update/manifest.json`, served from a
  test root on host port 18444 via `adb reverse tcp:18443 tcp:18444`; the
  production `final-site` was not modified.
- Signed test manifests: seq100 and seq1002 (Android block binds the exact APK);
  signed `revoked:true` seq1001 (no platform block). The build-engineer’s
  seq41 final-site is **windows-only**, so it cannot serve an Android package;
  this run used the signed Android test manifest, not seq41.
- Play Protect/verifier were not disabled: `package_verifier_enable=null`
  (default enabled), `verifier_verify_adb_installs=0`; `com.android.vending`
  and GMS are present.

## Results

| ID | Result | Evidence |
|---|---|---|
| A4-01 | PASS | `00-inputs/apksigner.txt`, `badging.txt`, SHA |
| A4-02 | PASS | no local import; app displayed “Доступна версия 1.3.21-qa”; test stand HTTPS GET 200 |
| A4-03 | PASS | appops deny → “Открыть настройки” → allow; system PackageInstaller `Update` dialog |
| A4-04 | PASS | `Update`; version 27/1.3.21-qa; installed SHA `9EA16E…`; `firstInstallTime` preserved; dark theme preserved |
| A4-05 | PASS | `Cancel`; version 25/1.3.19-qa; dark theme; “Установка отменена” |
| A4-06 | PASS | verifier not disabled; no Play Protect rejection |
| A4-07 | PARTIAL / BLOCKED | signed seq1001 accepted: `signed pause recorded seq=1001; cached install invalidated`; paused UI; no PackageInstaller on recheck. No v28/test target for cancel→retry |
| A4-08 | PASS | pause persists after force-stop/restart; paused UI remains |
| A4-09 | NOT RUN | stale permission screen after success not exercised |
| A4-10 | PASS | `pm path` + `sha256sum` of installed `base.apk` = `9EA16E…` |

## Key evidence

- `00-inputs/final-apk.sha256.txt`, `final-apk.size.txt`, `apksigner.txt`,
  `badging.txt`, `test-ca.pem`, `test-leaf.pem`, `verify-seq1002-baseline25.txt`
  (OK), `verify-revoked-seq1001.txt` (`UPD_REVOKED` — expected).
- `03-https/available.png`, `available.xml` — “Доступна версия 1.3.21-qa”.
- `04-cancel/after-cancel.png`, `.xml`, `package.txt` — version 25.
- `05-confirm/system-dialog.png`, `.xml`; `after-update.png`;
  `package.txt` — version 27; `installed-apk.sha256.txt`.
- `05-confirm/ui-version.png` — “Версия 1.3.21-qa”;
  `ui-settings.xml` — “Тёмная”.
- `06-revoked/v27-after-check.png`, `.xml`;
  `v27-pause-recheck-log.txt` — `signed pause recorded seq=1001; cached install invalidated`;
  `pause-after-restart.png`.
- `06-playprotect/verifier-enable.txt`, `verifier-adb.txt`, `packages.txt`.

## Constraints observed

No local import; no `adb install` of the final APK; no Play Protect/verifier
disable; no code, MSP, site, `master`, VPS, DNS, certificate or phone changes.
The final APK was delivered only through the in-app HTTPS updater and the stock
PackageInstaller.
