# Stage 1 РІР‚вЂќ ACL-fix cycle handoff

Base `595c5af`; final code **`47d0961`**. Branch `update-mechanism-stage1`.
No master/site/VPS/phone/release; MSP/site/UDP unchanged.

## ACL fix

`TrustedDirectory.Ensure` no longer uses `FullControl`/`Modify` as masks. It checks
specific mutation rights only:
`WriteData`, `AppendData`, `WriteExtendedAttributes`, `WriteAttributes`,
`DeleteSubdirectoriesAndFiles`, `Delete`, `ChangePermissions`, `TakeOwnership`.
`Users ReadAndExecute` passes; Users write/delete/ACL/owner rights are rejected.
Owner (SYSTEM/Administrators), protected ACL, and reparse-point rejection remain.

Tests: **54/54** (`InvitationTests --updater-only`), including Read/ReadAndExecute
PASS and each concrete write/delete/ACL/owner right blocked.

## Packages

| Artifact | Size | SHA-256 |
|---|---:|---|
| QA baseline 1.3.36 `release-acl-baseline1336/MIGA-1.3.36-x64.msi` | 82 456 901 | `4DB48DD4456234F8F79CEE714C506BE8B4F2931062DFB3DFDF4153ED50C953AD` |
| test target 1.3.37 `release-acl-target1337/MIGA-1.3.37-x64.msi` | 82 452 805 | `2B7AF9646F3FB826E8EF8ADE5C0CB035FF51BC3D290BBAAD65FB07F41F53D009` |
| test manifest seq41 `evidence/acl-fix-stand/seq41/update/manifest.json` | 1 320 | `22B5FA07DB7181A1656C0B6B92C14C592C670C92B5BD8FF4630175040BD49DDF` |
| final Android APK `release-android-round4/MIGA-1.3.21-qa.apk` | 19 293 432 | `9EA16EB8980100816C8ED2E215CE005776138A7D30FD4ADA22BEFA044A760766` |

Baseline ProductCode `{CCB45C73-F5B2-4D0A-824D-7954EDD40DD4}`; target
`{59FA12F2-ABCE-4F2F-AE46-6E06A6D45E50}`; app `FD63C52CРІР‚В¦` in both; baseline service
`309D70A0РІР‚В¦`, target service `C83BE3F5РІР‚В¦`; Linux 1.3.0.8, runtime 10.0.13.
MSI Authenticode: NotSigned.
APK: v27/1.3.21-qa, **v2**, QA debug cert `d35c82d7РІР‚В¦` compatible with baseline 25.
Test manifest sequence 41, windows-only, `miga-update verify` OK; endpoint
`https://localhost:18443/update/manifest.json` was served from the test site.

## Matrix

| ID | Scenario | Result | Evidence |
|---|---|---|---|
| ACL-1 | Users ReadAndExecute passes | **PASS** | 54/54 tests; `acl-probe.txt` |
| ACL-2 | Users write/delete/ACL/owner blocked | **PASS** | 54/54 tests |
| ACL-3 | owner/protected/reparse preserved | **PASS** | code review + acl-probe |
| W-BASE | install ACL-fixed 1.3.36 baseline in VM | **BLOCKED (VM/guest control)** | `/qn` started from clean 1.3.35, service stopped, then guest control became unavailable; no exit code/ARP/hash result. VM power-cycled, snapshot retained; not a PASS |
| W-APP | app-driven 1.3.36 РІвЂ вЂ™ test 1.3.37 | **BLOCKED** | baseline install did not complete; target `2B7AРІР‚В¦` and manifest seq41 `22B5РІР‚В¦` prepared but not executed |
| W-MANUAL-0898 | Codex clean 1.3.35РІвЂ вЂ™1.3.36 MSI `0898РІР‚В¦` | **PASS (preserved)** | not rerun |
| A-APK | APK `9EA1РІР‚В¦` identity/signature | **PASS** | v27/1.3.21-qa, v2, cert matches baseline 25 |
| A-HTTPS | exact APK via trusted HTTPS/PackageInstaller | **BLOCKED** | AVD user build, no writable system trust for test CA; no GET; Play Protect not reached |
| A-REVOKE | cancel РІвЂ вЂ™ signed revoked:true РІвЂ вЂ™ Retry | **BLOCKED** | no signed revocation manifest served; TLS path blocked |
| REVIEW | independent ACL/diff | **PASS (code)** | reviewer verdict |

## Installed vs built

- **Installed:** no final package completed installation; baseline install attempt
  was started but not completed. Codex manual `0898РІР‚В¦` PASS is for that package only.
- **Built:** baseline `4DB4РІР‚В¦`, target `2B7AРІР‚В¦`, manifest seq41 `22B5РІР‚В¦`, final APK `9EA1РІР‚В¦`.

## What Codex must recheck

1. `git diff 595c5af..47d0961` and 54/54 tests.
2. Reinstall the ACL-fixed baseline `4DB4РІР‚В¦` on a clean VM, then app-driven to target
   `2B7AРІР‚В¦` using manifest seq41 `22B5РІР‚В¦`; record close GUI, file replacement, new GUI
   session, service Running/Stopped, config, exit code, 3010/reboot.
3. Android requires an AVD with writable system trust for the test CA
   (`root-ca.der` SHA `12E57AA7РІР‚В¦`, subject_hash_old `68593eef`) or a publicly trusted
   endpoint; then exact APK `9EA1РІР‚В¦` through PackageInstaller with Play Protect.
4. Prepare/serve a signed `revoked:true` manifest seq>41 for the cancelРІвЂ вЂ™Retry regression.
5. Release remains NO-GO until VM/AVD, Authenticode/release key and Play Protect pass.
