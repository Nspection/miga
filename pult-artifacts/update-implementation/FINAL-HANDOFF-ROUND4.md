# Stage 1 РІР‚вЂќ round 4 final handoff

Branch `update-mechanism-stage1`; base **`9c2aa46`**.
Code: Windows **`aea9d7b`**, Android **`a494ce4`**.
No master/site/VPS/DNS/certificate/physical-phone changes; no release.
MSP/site/UDP out of scope.

## Packages

| Artifact | Size | SHA-256 |
|---|---:|---|
| `release-round4-final/MIGA-1.3.36-x64.msi` | 82 456 901 | `011346F1B7A24EC903A7505E083929BF0E1F04959523B97535AB4EF1BE4BB77A` |
| `release-android-round4/MIGA-1.3.21-qa.apk` | 19 293 432 | `9EA16EB8980100816C8ED2E215CE005776138A7D30FD4ADA22BEFA044A760766` |
| `final-site/update/manifest.json` seq29 | РІР‚вЂќ | `C970CFD4686F83CA9D273DA603A1E2D2D2D375DB7E195CFCA9414DBAA11C9045` |
| test-only `release-round4-test1337/MIGA-1.3.37-x64.msi` | 82 452 805 | `3B1DA62BD78CAF3C504A528758C855ADEF21EFF7978042878EA2CB03238B6C8F` |

MSI 1.3.36: app `03EBDA6BРІР‚В¦`, service `258DB4C5РІР‚В¦`, Linux 1.3.0.8, runtime 10.0.13, Authenticode **NotSigned**.
APK: v27 / 1.3.21-qa, same QA debug cert `d35c82d7РІР‚В¦` as baseline 25; v3-only; release key absent.
Test MSI 1.3.37: app `03EBDA6BРІР‚В¦`, service `2C9C92F2РІР‚В¦`; only for app-driven stand, not public.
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
| W-MANUAL-0898 | Codex-confirmed clean 1.3.35 РІвЂ вЂ™ 1.3.36 MSI `0898РІР‚В¦`, 3010, reboot | **PASS** | preserved Codex evidence; not rerun |
| W-NEW-MSI | final MSI `0113РІР‚В¦` on clean VM | **BLOCKED** | new hash not separately installed; old `0898` evidence does not transfer |
| W-APP | app-driven from 1.3.36 to test 1.3.37 | **BLOCKED** | baseline 1.3.36 check stops with РІР‚СљР С™Р В°РЎвЂљР В°Р В»Р С•Р С– Р С•Р В±Р Р…Р С•Р Р†Р В»Р ВµР Р…Р С‘Р в„– Р С‘Р СР ВµР ВµРЎвЂљ Р Р…Р ВµР В±Р ВµР В·Р С•Р С—Р В°РЎРѓР Р…РЎвЂ№Р Вµ Р С—РЎР‚Р В°Р Р†Р В° Р Т‘Р С•РЎРѓРЎвЂљРЎС“Р С—Р В°РІР‚Сњ even elevated; ACL is correct per tester and manual hardening passes; harness/product blocker. Test MSI `3B1DРІР‚В¦` built, not run |
| W-CANCEL/1618/1603/service | exact new MSI | **BLOCKED** | not run on new package |
| A-FINAL | final APK `9EA1РІР‚В¦` via HTTPS/PackageInstaller | **BLOCKED** | runtime not completed in this cycle; previous `6C1DРІР‚В¦` Play Protect FAIL is a different package and not acceptance |
| A-REVOKE-PAUSE | cancel РІвЂ вЂ™ signed revoked:true РІвЂ вЂ™ Retry | **PASS (unit)** | 15 pause/handoff tests; AVD runtime BLOCKED |
| A-SINGLEFLIGHT | settings return/continue double-tap/session | **PASS (unit)** | 316 tests; AVD BLOCKED |
| PACKAGE | build/identity/hash/verify | **PASS** | build logs + manifest verify |
| MSP/site | out of cycle | unchanged | РІР‚вЂќ |

A PASS on unit tests is not a package runtime PASS. A FAIL/BLOCKED row is not converted to PASS.

## Installed vs built

- **Installed:** only test/build activity; final MSI `0113РІР‚В¦` and APK `9EA1РІР‚В¦` were **not installed** in this cycle.
- **Built:** MSI `0113РІР‚В¦`, APK `9EA1РІР‚В¦`, test MSI `3B1DРІР‚В¦`, manifest seq29.
- **Preserved:** Codex clean manual MSI `0898РІР‚В¦` PASS (different hash; use only for that package).
- App-driven Windows is blocked by the catalog ACL check, not by missing target MSI; target test MSI exists.

## Review

Reviewer (`REVIEWER-ROUND3.md` Р’В§16): Windows `aea9d7b` + Android `a494ce4` **GO / PASS-P2**; packages PENDING; public release NO-GO. Residual P2: null-session routing, pause invalidation direct call, 10-min defer, 30-day boot threshold, `InvalidOperationException` classification.

Codex must recheck exact diff `9c2aa46..aea9d7b` / `..a494ce4`, run clean VM app-driven with a synthetic baseline version, resolve the catalog ACL blocker, and test APK `9EA1РІР‚В¦` on AVD with Play Protect. Release remains NO-GO until these and Authenticode/release-key conditions are met.
