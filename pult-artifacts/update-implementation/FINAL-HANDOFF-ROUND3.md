# Stage 1 вЂ” final round 3 handoff

Branch: `update-mechanism-stage1`; base `c5de3fe`.
Code freeze: Windows **`18e10e2`**, Android **`7bc5ea8`**.
No master/site/VPS/DNS/certificate/physical-phone changes; no release.
MSP and download-site project are **out of scope** for this cycle and unchanged.

## Packages (built from the frozen code)

| Artifact | Size | SHA-256 |
|---|---:|---|
| `release-round3-final3/MIGA-1.3.36-x64.msi` | 82 444 613 | `0898CFCAEB8FE0E6E7F12C3BA9E0D82911FE4D91CB136D128B7FC7F0D796FADE` |
| `release-android-round3/MIGA-1.3.20-qa.apk` | 19 262 171 | `6C1D5381058CC148C376A0F0EEF5B60DD34A5736F0765C8A9F88CE85C4BF9586` |
| `final-site/update/manifest.json` seq 26 | вЂ” | `A10FBFF4A4884DF58BECEFE8677A41903430C5769FD85F746477B7EA5C6989E1` |

MSI: ProductVersion 1.3.36, Linux `miga_server` 1.3.0.8
(`E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF`),
runtime 10.0.13, app `1CD03000вЂ¦`, service `76E1297CвЂ¦`, WinDivert `8DA08533вЂ¦`.
APK: versionCode 26, `1.3.20-qa`, v3-only, QA debug cert
`d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`; release key absent.
MSI Authenticode: not signed. Manifest verify: OK `windows/msi`, `android`; HTTPS 200.

## Code fixes and tests

1. **Revocation authority (R1):** Windows `AuthorityGate`/Android `verifySignerAuthority` are read-only over the saved `revokedKeys` and check all signature key IDs before any state write. A manifest from a revoked key is rejected with zero mutations; an active key can publish new revocations. Self-revoke is revocation-only; self-revoke with a release is rejected.
2. **Offered vs installed revocation (R2):** `offeredRevoked` в†’ `UPD_REVOKED_OFFERED`; `installedRevoked` no longer blocks moving to an unrevoked fixed release; both revoked/`revoked:true` contradictions are distinct; `min_supported` remains a gate except for the revoked-installed transition.
3. **Android pre-PackageInstaller revalidation:** `revalidateBeforeInstall` on fresh download, cached retry, settings return and immediately before commit; checks TTL/15 min, current key/release revocation, applicability, APK identity and manifest binding; rejection resets verified/artifact/permission/handoff; tests cover expiry, revocation, same-release retry and reset.
4. **Windows recovery:** `UpdateRecoveryHost` uses a hash-pinned script outside `INSTALLFOLDER`; readiness is written beside the script only after marker/install-dir/reparse/self-hash checks; stale readiness is deleted **before** `Process.Start` (fail-closed); any exception/failed launch after `StopTunnel` restores the previous service state; 1602/1603/3010 are distinct; recovery does not hold `MIGA.exe`.

Tests at freeze:
- Windows `InvitationTests --updater-only` вЂ” **42/42 PASS**, log `evidence/windows-round3-7bc5ea8.log` (rerun after 18e10e2).
- Android `:app:testDebugUnitTest` вЂ” **301/301, 0 failures**, 33 XML suites at `miga_android/app/Build/.work/round3-postfreeze-tests/...` (post `7bc5ea8`).
- Manifest/publisher tools: 46/46 (from the Stage 1 tool suite).

## Acceptance matrix

| ID | Scenario | Result | Evidence / reason |
|---|---|---|---|
| R1 | revoked-signer authority, zero state changes | **PASS (unit)**; runtime BLOCKED | Windows/Android tests |
| R2 | offered vs installed revocation | **PASS (unit)**; runtime BLOCKED | Windows/Android tests |
| R3 | Android revalidation 4 paths/reset | **PASS (JVM)**; AVD BLOCKED | 10 new tests |
| R4 | Windows recovery outside install tree/readiness | **PASS (unit/smoke)**; VM BLOCKED | 42/42 includes readiness-exit regression |
| W-APP | real MIGA UI update on exact MSI `0898вЂ¦` | **BLOCKED** | testers did not complete app-driven run on this new hash |
| W-3010 | exact MSI `0898вЂ¦`, service running, 3010 + reboot | **BLOCKED** | old `DD988`/`F5C6` runs are different packages; not reusable |
| W-STOPPED | exact MSI `0898вЂ¦`, service stopped | **BLOCKED** | old run was on `DD988` |
| W-1603 | exact MSI `0898вЂ¦`, forced failure after start | **BLOCKED** | old run was on `DD988` before InstallValidate |
| W-CANCEL/1618 | cancel/retry | **BLOCKED** | UI/harness did not complete |
| A-FINAL | exact APK `6C1DвЂ¦`, PackageInstaller success/cancel/data | **FAIL** | Play Protect `Harmful app blocked`, version stayed 25 |
| A-CANCEL | cancel on exact APK | **PASS** (manual) | version 25/data preserved; final APK still not installed |
| M-SEQ26 | manifest/verify/TLS | **PASS** | verify windows/msi+android, HTTPS 200 |
| BUILD | MSI/APK built from frozen code | **PASS** | build logs/identity |

FAIL = run executed and deviated; BLOCKED = exact package/VM run missing.
Only `MIGA-1.3.36-x64.msi 0898вЂ¦` and `MIGA-1.3.20-qa.apk 6C1DвЂ¦` are candidates for this cycle.
APK `D5D3вЂ¦`/MSI `DD988вЂ¦`/`F5C6вЂ¦` are older packages and are not final evidence.

## Android final APK evidence

Root `evidence/final-round3/android/manual-final-6c1d538/`:
- `06-playprotect/harmful-app-blocked.png`
- `06-playprotect/logcat-filtered.log` (VerifyApps response=9, POTENTIALLY_UNWANTED)
- `06-playprotect/version-after-reject.json` (25/1.3.19-qa)
- `05-confirm/01-system-dialog-retry.xml`, `04-cancel/01-after-cancel.xml`
- `90-result/RESULT.md`, `result.json`

## Independent review / judge

Reviewer (`REVIEWER-ROUND3.md`) verified R1/R2 PASS, R3 PASS-P2, R4 readiness; the last readiness race P1 was fixed in `18e10e2`. Judge (`JUDGE-ROUND3.md`): code conditional GO; MSI VM BLOCKED; APK FAIL; public release NO-GO. Final Codex acceptance is required.

## What Codex should recheck

1. Diff `c5de3fe..18e10e2` for R1/R2/R4, and `c5de3fe..7bc5ea8` for Android R1вЂ“R3.
2. Exact hashes above; install the **new** MSI only in a disposable VM, including app-driven update, service running/stopped, cancel/1618/retry, forced failure after transaction start, 3010/reboot.
3. Run the exact final APK through PackageInstaller; Play Protect is expected to reject this QA/debug APK on the AVD; do not count another APK or a disabled verifier.
4. MSP and download-site project are out of scope; do not change them.
5. Release is NO-GO until VM/AVD, release signing/Authenticode, Play Protect policy and runtime version are accepted.
