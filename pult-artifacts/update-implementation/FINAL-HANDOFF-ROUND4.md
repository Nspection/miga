# Stage 1 Р Р†Р вЂљРІР‚Сњ round 4 final handoff

Branch `update-mechanism-stage1`; base **`9c2aa46`**.
Code: Windows **`aea9d7b`**, Android **`a494ce4`**.
No master/site/VPS/DNS/certificate/physical-phone changes; no release.
MSP/site/UDP out of scope.

## Packages

| Artifact | Size | SHA-256 |
|---|---:|---|
| `release-round4-final/MIGA-1.3.36-x64.msi` | 82 456 901 | `011346F1B7A24EC903A7505E083929BF0E1F04959523B97535AB4EF1BE4BB77A` |
| `release-android-round4/MIGA-1.3.21-qa.apk` | 19 293 432 | `9EA16EB8980100816C8ED2E215CE005776138A7D30FD4ADA22BEFA044A760766` |
| `final-site/update/manifest.json` seq29 | Р Р†Р вЂљРІР‚Сњ | `C970CFD4686F83CA9D273DA603A1E2D2D2D375DB7E195CFCA9414DBAA11C9045` |
| test-only `release-round4-test1337/MIGA-1.3.37-x64.msi` | 82 452 805 | `3B1DA62BD78CAF3C504A528758C855ADEF21EFF7978042878EA2CB03238B6C8F` |

MSI 1.3.36: app `03EBDA6BР Р†Р вЂљР’В¦`, service `258DB4C5Р Р†Р вЂљР’В¦`, Linux 1.3.0.8, runtime 10.0.13, Authenticode **NotSigned**.
APK: v27 / 1.3.21-qa, same QA debug cert `d35c82d7Р Р†Р вЂљР’В¦` as baseline 25; v2; release key absent.
Test MSI 1.3.37: app `03EBDA6BР Р†Р вЂљР’В¦`, service `2C9C92F2Р Р†Р вЂљР’В¦`; only for app-driven stand, not public.
Manifest seq29 verify: OK `windows/msi` + `android`; HTTPS 200 at local stand.

## Code fixes

### Windows
- Recovery `Start` waits for a **validated** `recovery.ready`: per-attempt file, JSON with `wait_ok`, `installer_pid`, `recovery_pid`; stale removed before start; 250 ms liveness recheck.
- Script validates msiexec PID with `OpenProcess(SYNCHRONIZE|QUERY_LIMITED)` and a working `WaitForSingleObject` probe **before** writing ready; then waits on the same handle. Distinct prepare/access/PID/wait/ready-timeout outcomes; GUI/service untouched until completion.
- `boot_tick_ms` via PS 5.1 `[Environment]::TickCount`; `UpdateRecovery` handles wrap and clears `RebootRequired`/3010 after proven reboot; before reboot still requires it.
- `recovery_complete` only after restore; success/marker removal wait for completion; App polls; 10-min stuck-marker resolution.
- Stop: missing service (1060/1072) distinct from stop/access errors; error aborts install; service state restored after exception/failed launch; 3010 keeps tunnel stopped.
- 53/53 updater tests.

### Android
- New authenticated manifest with different SHA invalidates cached install/verified/artifact/pending, including failure before stage publication; transport/ordinary cancel keep same-release retry.
- Signed `revoked:true` (revocation-only) becomes persistent `PAUSED` (`pauseSequence`, DataStore+witness); clears only on newer trusted `revoked:false` platform manifest; UI neutral, no old APK at retry/revalidation.
- Single-flight `beginInstall` for confirm/onResume/continue; session id in callback/marker; stale session results ignored; success clears pending; retry after cancel preserves valid artifact.
- 316/316 unit tests (15 new pause/handoff).

## Matrix

| ID | Scenario | Result | Evidence/reason |
|---|---|---|---|
| W-MANUAL-0898 | Codex-confirmed clean 1.3.35 Р Р†РІР‚В РІР‚в„ў 1.3.36 MSI `0898Р Р†Р вЂљР’В¦`, 3010, reboot | **PASS** | preserved Codex evidence; not rerun |
| W-NEW-MSI | final MSI `0113Р Р†Р вЂљР’В¦` on clean VM | **BLOCKED** | new hash not separately installed; old `0898` evidence does not transfer |
| W-APP | app-driven from 1.3.36 to test 1.3.37 | **BLOCKED** | baseline 1.3.36 check stops with Р Р†Р вЂљРЎС™Р В РЎв„ўР В Р’В°Р РЋРІР‚С™Р В Р’В°Р В Р’В»Р В РЎвЂўР В РЎвЂ“ Р В РЎвЂўР В Р’В±Р В Р вЂ¦Р В РЎвЂўР В Р вЂ Р В Р’В»Р В Р’ВµР В Р вЂ¦Р В РЎвЂР В РІвЂћвЂ“ Р В РЎвЂР В РЎВР В Р’ВµР В Р’ВµР РЋРІР‚С™ Р В Р вЂ¦Р В Р’ВµР В Р’В±Р В Р’ВµР В Р’В·Р В РЎвЂўР В РЎвЂ”Р В Р’В°Р РЋР С“Р В Р вЂ¦Р РЋРІР‚в„–Р В Р’Вµ Р В РЎвЂ”Р РЋР вЂљР В Р’В°Р В Р вЂ Р В Р’В° Р В РўвЂР В РЎвЂўР РЋР С“Р РЋРІР‚С™Р РЋРЎвЂњР В РЎвЂ”Р В Р’В°Р Р†Р вЂљРЎСљ even elevated; ACL is correct per tester and manual hardening passes; harness/product blocker. Test MSI `3B1DР Р†Р вЂљР’В¦` built, not run |
| W-CANCEL/1618/1603/service | exact new MSI | **BLOCKED** | not run on new package |
| A-FINAL | final APK `9EA1Р Р†Р вЂљР’В¦` via HTTPS/PackageInstaller | **BLOCKED** | runtime not completed in this cycle; previous `6C1DР Р†Р вЂљР’В¦` Play Protect FAIL is a different package and not acceptance |
| A-REVOKE-PAUSE | cancel Р Р†РІР‚В РІР‚в„ў signed revoked:true Р Р†РІР‚В РІР‚в„ў Retry | **PASS (unit)** | 15 pause/handoff tests; AVD runtime BLOCKED |
| A-SINGLEFLIGHT | settings return/continue double-tap/session | **PASS (unit)** | 316 tests; AVD BLOCKED |
| PACKAGE | build/identity/hash/verify | **PASS** | build logs + manifest verify |
| MSP/site | out of cycle | unchanged | Р Р†Р вЂљРІР‚Сњ |

A PASS on unit tests is not a package runtime PASS. A FAIL/BLOCKED row is not converted to PASS.

## Installed vs built

- **Installed:** only test/build activity; final MSI `0113Р Р†Р вЂљР’В¦` and APK `9EA1Р Р†Р вЂљР’В¦` were **not installed** in this cycle.
- **Built:** MSI `0113Р Р†Р вЂљР’В¦`, APK `9EA1Р Р†Р вЂљР’В¦`, test MSI `3B1DР Р†Р вЂљР’В¦`, manifest seq29.
- **Preserved:** Codex clean manual MSI `0898Р Р†Р вЂљР’В¦` PASS (different hash; use only for that package).
- App-driven Windows is blocked by the catalog ACL check, not by missing target MSI; target test MSI exists.

## Review

Reviewer (`REVIEWER-ROUND3.md` Р вЂ™Р’В§16): Windows `aea9d7b` + Android `a494ce4` **GO / PASS-P2**; packages PENDING; public release NO-GO. Residual P2: null-session routing, pause invalidation direct call, 10-min defer, 30-day boot threshold, `InvalidOperationException` classification.

Codex must recheck exact diff `9c2aa46..aea9d7b` / `..a494ce4`, run clean VM app-driven with a synthetic baseline version, resolve the catalog ACL blocker, and test APK `9EA1Р Р†Р вЂљР’В¦` on AVD with Play Protect. Release remains NO-GO until these and Authenticode/release-key conditions are met.

