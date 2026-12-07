# Android final acceptance — FAIL (Play Protect)

- Date: 2026-12-07, ~20:18 MSK
- Role: Android tester, branch `update-mechanism-stage1`
- Freeze: `3c6efc782a07e81053c756bb7b901799dfb63088`
- Final APK: `pult-artifacts/update-implementation/release-android-round3/MIGA-1.3.20-qa.apk`
- Final APK SHA-256: `6c1d5381058cc148c376a0f0eef5b60dd34a5736f0765c8a9f88ce85c4bf9586`
- Final APK size: `19 262 171` bytes; `org.miga.android`; `versionCode=26`, `versionName=1.3.20-qa`; v3 signature; QA debug cert `d35c82d7…`
- Final manifest: `pult-artifacts/update-implementation/final-site/update/manifest.json`
- Final manifest SHA-256: `7efe1ada6fd7289463d706a962fb1ae67c1d56d92074a81ee8980327632bd9a9`; sequence **25**; android artifact SHA-256 matches final APK
- Baseline APK: `pult-artifacts/update-implementation/final-android/MIGA-1.3.19-qa-baseline.apk`
- Baseline SHA-256: `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720`; `versionCode=25`, `versionName=1.3.19-qa`
- AVD: `MigaStage0Updater`, emulator-5554, API 34, 720×1280; only AVD used, no physical phone

## Verdict

**FAIL — A-R3-06 / A-R3-07.** The exact final APK was selected through the in-app
local updater and the stock `PackageInstaller` dialog, but Google Play Protect
returned **Harmful app blocked** (`VerifyApps response=9`, JIT verdict
`POTENTIALLY_UNWANTED`, description "This app may be harmful"). Installation did
not complete; the installed version remained **25 / 1.3.19-qa** and the installed
`base.apk` SHA-256 remained the baseline `d95a9fdf…`. Verification was not
disabled and no other APK was substituted.

## What was executed

| ID | Сценарий | Результат | Первичное доказательство |
|---|---|---|---|
| A-R3-01 | Exact final APK + manifest identity, SHA, version, signer, manifest binding | **PASS** | `00-inputs/final-inputs.json`, `00-inputs/final-apk.sha256.txt`, `00-inputs/manifest.sha256.txt`, `00-inputs/device-hashes.txt` |
| A-R3-02 | Baseline 25 installed on AVD; installed APK SHA | **PASS** | `01-baseline/adb-install.txt`, `01-baseline/package.txt`, `01-baseline/installed-apk.sha256.txt` |
| A-R3-03 | Persisted user setting before update: theme = dark | **PASS** | `02-data/02-theme-dialog.xml`, `02-data/03-theme-dark-selected.xml`, `02-data/04-theme-dark-saved.xml/.png` |
| A-R3-04 | Permission gate: `REQUEST_INSTALL_PACKAGES=deny` → updater → Settings → allow | **PASS** | `03-permission/08-permission-required.xml/.png`, `09-install-permission-settings.xml/.png`, `appops-before.txt` (deny), `appops-after.txt` (allow) |
| A-R3-05 | System `Cancel` in `PackageInstaller`; version remains 25; data preserved | **PASS** | `04-cancel/01-after-cancel.xml/.png`, `04-cancel/package-after.txt`, `04-cancel/02-settings-after-cancel.xml/.png` ("Тёмная"), `04-cancel/logcat.txt` |
| A-R3-06 | Confirm/`Update` installs final APK 26 and preserves data | **FAIL** | `05-confirm/01-system-dialog-retry.xml/.png`, `05-confirm/02-after-update.xml/.png` (Play Protect), `05-confirm/03-playprotect-result.xml/.png`, `05-confirm/logcat.txt`, `06-playprotect/*` |
| A-R3-07 | Play Protect reject evidence | **FAIL (reject)** | `06-playprotect/app-scan-recommended.xml/.png`, `06-playprotect/harmful-app-blocked.xml/.png`, `06-playprotect/logcat-full.txt`, `06-playprotect/logcat-filtered.log`, `06-playprotect/final-apk.sha256.txt`, `06-playprotect/version-after-reject.json` |
| A-R3-08 | Installed artifact is final APK | **FAIL** | `06-playprotect/installed-after.sha256.txt` = baseline `d95a9fdf…`, not final `6c1d5381…`; `06-playprotect/pm-path.txt` |

## Play Protect details

1. After the system dialog **Update** was tapped, Play Protect showed
   **App scan recommended** for `M.I.G.A.` (`05-confirm/02-after-update.*`).
2. The tester pressed **Scan app** once (the only path that could produce a
   verdict). Google Play Protect uploaded/scanned the APK and returned
   **Harmful app blocked / This app may be harmful**
   (`05-confirm/03-playprotect-result.*`, `06-playprotect/harmful-app-blocked.*`).
3. System log confirms:
   - `VerifyApps: Verification package=org.miga.android, id=10, response=9`
   - `VerifyApps: JIT scan response: {"verdict":"POTENTIALLY_UNWANTED", ... "This app may be harmful."}`
   - `logcat-filtered.log` in `06-playprotect/`.
4. After dismissing the Play Protect screen, the app still shows
   **version 1.3.19-qa** and the cancellation message
   (`06-playprotect/app-after-dismiss.xml/.png`,
   `06-playprotect/app-version-after.xml/.png`).
5. `package_verifier_enable` was **not** changed (`null` = default enabled after
   the run); no `settings put`, Play Protect toggle, `adb install` of the final
   APK, or other APK was used.

## Data preservation

- Before update: `Настройки → Тема → Тёмная → Сохранить`; Settings shows
  `Тёмная` (`02-data/04-theme-dark-saved.*`).
- After `Cancel`: Settings still shows `Тёмная`
  (`04-cancel/02-settings-after-cancel.*`), version still 25.
- After Play Protect reject: Settings still shows `Тёмная`
  (`06-playprotect/theme-after-reject.*`), version still 25.
- `firstInstallTime` before/after: `2026-12-07 17:12:38` (unchanged);
  installed `base.apk` SHA-256 `d95a9fdf…` (baseline).

## Why this is FAIL, not PASS/BLOCKED

- The final APK (`6c1d5381…`, v26) was **not installed**. The installed package
  is baseline `d95a9fdf…` v25.
- Play Protect returned a harmful-app verdict; per the acceptance rule this is
  **FAIL**, not a harness limitation. The primary system log and UI are saved.
- Do not retry with verification disabled or with another APK as acceptance.

## Evidence index

Root: `pult-artifacts/update-implementation/evidence/final-round3/android/manual-final-6c1d538/`

- `00-inputs/` — final-inputs lock, exact APK/manifest hashes, device hashes,
  provenance, AVD.
- `01-baseline/` — baseline adb install, `dumpsys package`, installed APK hash.
- `02-data/` — theme = dark before update (XML/PNG).
- `03-permission/` — About, file pickers, both files selected, app confirm,
  permission required, Settings allow, `appops` before/after, system dialog.
- `04-cancel/` — system Cancel result, version 25, theme preserved, logcat.
- `05-confirm/` — retry system dialog, Update, Play Protect prompt/result,
  full logcat, package after.
- `06-playprotect/` — harmful-app screen, full/filtered system log, final APK
  SHA host+device, version after reject, installed hash, theme after reject.
- `90-result/` — `result.json`, `RESULT.md`, `SHA256SUMS.txt`.
