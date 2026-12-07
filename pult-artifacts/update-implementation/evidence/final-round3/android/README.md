# Final Android acceptance — round 3

**Verdict: FAIL — Play Protect rejected the exact final APK.**

- Final APK: `release-android-round3/MIGA-1.3.20-qa.apk`
- SHA-256: `6c1d5381058cc148c376a0f0eef5b60dd34a5736f0765c8a9f88ce85c4bf9586`
- Manifest: `final-site/update/manifest.json`, SHA-256
  `7efe1ada6fd7289463d706a962fb1ae67c1d56d92074a81ee8980327632bd9a9`, sequence 25
- Baseline: `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720`
- Install attempt: in-app updater → stock `PackageInstaller` → Play Protect
  `App scan recommended` → `Scan app` → **Harmful app blocked**
  (`VerifyApps response=9`, JIT `POTENTIALLY_UNWANTED`).
- After refusal: version **25 / 1.3.19-qa**; installed `base.apk` hash = baseline.
  Theme `Тёмная` preserved. Permission gate, cancel, data and version 25 are
  evidenced; final APK is not installed.

Run: [`manual-final-6c1d538/`](manual-final-6c1d538/)

- [`90-result/RESULT.md`](manual-final-6c1d538/90-result/RESULT.md)
- [`90-result/result.json`](manual-final-6c1d538/90-result/result.json)
- [`06-playprotect/logcat-filtered.log`](manual-final-6c1d538/06-playprotect/logcat-filtered.log)
- [`06-playprotect/harmful-app-blocked.png`](manual-final-6c1d538/06-playprotect/harmful-app-blocked.png)
- [`05-confirm/01-system-dialog-retry.xml`](manual-final-6c1d538/05-confirm/01-system-dialog-retry.xml)
- [`04-cancel/01-after-cancel.xml`](manual-final-6c1d538/04-cancel/01-after-cancel.xml)
