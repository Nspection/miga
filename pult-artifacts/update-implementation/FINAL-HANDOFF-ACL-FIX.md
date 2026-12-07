# Stage 1 — ACL-fix cycle final handoff

Base `595c5af`; code **`47d0961`**; branch `update-mechanism-stage1`.
No master/site/VPS/DNS/certificate/physical-phone changes; no release.
MSP/site/UDP unchanged.

## ACL fix

`TrustedDirectory.Ensure` no longer uses `FullControl`/`Modify` as masks. It checks
specific mutation rights only: `WriteData`, `AppendData`, `WriteExtendedAttributes`,
`WriteAttributes`, `DeleteSubdirectoriesAndFiles`, `Delete`, `ChangePermissions`,
`TakeOwnership`. `Users ReadAndExecute` passes; Users write/delete/ACL/owner rights are
rejected. Owner SYSTEM/Administrators, protected ACL and reparse-point rejection remain.

Tests: **54/54** (`InvitationTests --updater-only`), including Read/ReadAndExecute PASS
and each concrete write/delete/ACL/owner right blocked.

## Packages

| Artifact | Size | SHA-256 |
|---|---:|---|
| QA baseline 1.3.36 `release-acl-baseline1336/MIGA-1.3.36-x64.msi` | 82 456 901 | `4DB48DD4456234F8F79CEE714C506BE8B4F2931062DFB3DFDF4153ED50C953AD` |
| test target 1.3.37 `release-acl-target1337/MIGA-1.3.37-x64.msi` | 82 452 805 | `2B7AF9646F3FB826E8EF8ADE5C0CB035FF51BC3D290BBAAD65FB07F41F53D009` |
| canonical test manifest seq41 | 1 320 | `22B5FA07DB7181A1656C0B6B92C14C592C670C92B5BD8FF4630175040BD49DDF` |
| Android final APK | 19 293 432 | `9EA16EB8980100816C8ED2E215CE005776138A7D30FD4ADA22BEFA044A760766` |

Baseline ProductCode `{CCB45C73-F5B2-4D0A-824D-7954EDD40DD4}`; target
`{59FA12F2-ABCE-4F2F-AE46-6E06A6D45E50}`; app `FD63C52C…` in both; baseline service
`309D70A0…`, target service `C83BE3F5…`; Linux 1.3.0.8, runtime 10.0.13.
MSI Authenticode: NotSigned.
APK: v27/1.3.21-qa, **v2-only**, QA debug cert `d35c82d7…`, compatible with baseline 25.

A second signed seq41 variant `DE9A6728…` was recorded from an earlier endpoint; it
binds the same target but was never consumed. Canonical is `22B5FA07…`.

## Matrix

| ID | Scenario | Result | Evidence/reason |
|---|---|---|---|
| ACL-1 | Users ReadAndExecute passes | **PASS** | 54/54 tests; ACL probe |
| ACL-2 | Users write/delete/ACL/owner blocked | **PASS** | 54/54 tests |
| ACL-3 | owner/protected/reparse preserved | **PASS** | code review + ACL probe |
| W-MANUAL-0898 | Codex clean 1.3.35→1.3.36 MSI `0898…` | **PASS (preserved)** | not rerun |
| W-BASE | install ACL-fixed baseline `4DB4…` in VM | **BLOCKED (VM/guest control)** | `/qn` started from clean 1.3.35, service stopped, then guest control unavailable; no exit code/ARP/hash result; VM power-cycled, snapshot retained |
| W-APP | app-driven 1.3.36→1.3.37 with manifest seq41 `22B5…` | **BLOCKED** | baseline install did not complete; target verified but not executed |
| A-APK | exact APK `9EA1…` identity/signature | **PASS** | v27/1.3.21-qa, v2-only, cert matches baseline 25 |
| A-HTTPS | exact APK via trusted HTTPS/PackageInstaller | **PASS** | userdebug AVD with system test CA; app fetched signed HTTPS manifest without local import; PackageInstaller update; Play Protect enabled, no reject; installed SHA `9EA1…`; theme preserved |
| A-CANCEL | Cancel in system dialog | **PASS** | remained 25/1.3.19-qa, theme/data preserved |
| A-REVOKE | cancel → signed revoked:true → Retry | **PARTIAL/BLOCKED** | signed revoked:true seq1001 accepted on v27; PAUSED persisted and Retry did not open PackageInstaller. Full cancel→revoked→Retry needs signed v28 test APK; A4-09 not run |
| REVIEW | independent ACL/diff | **PASS (code)** | reviewer verdict |

## Installed vs built

- **Installed:** Android final APK `9EA1…` on userdebug AVD through HTTPS updater
  and PackageInstaller (v27/1.3.21-qa, installed SHA matches); Windows final baseline
  was **not** installed (VM guest-control failure).
- **Built:** baseline `4DB4…`, target `2B7A…`, canonical test manifest `22B5…`,
  Android APK `9EA1…`.
- Codex manual `0898…` PASS is for that package only.

## Review and next steps

Reviewer: ACL code **PASS**, 54/54; Windows package **BLOCKED**; Android exact APK
HTTPS/PackageInstaller **PASS**; public release **NO-GO** (Windows app-driven absent,
Android full revoked-retry needs v28, Authenticode/release key absent).

Codex must:
1. Reinstall ACL-fixed baseline `4DB4…` on a working VM, then app-driven to target
   `2B7A…` using canonical manifest seq41 `22B5…`; record GUI close/reopen, session,
   service Running/Stopped, config, exit code, 3010/reboot.
2. For Android full cancel→revoked→Retry, provide signed v28 test APK + signed
   manifest; A4-09 (stale permission screen) remains not run.
3. Recheck `git diff 595c5af..47d0961` and 54/54 tests.

Release remains **NO-GO**.
