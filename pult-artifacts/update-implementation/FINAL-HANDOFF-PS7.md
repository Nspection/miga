# Stage 1 — PowerShell 7 recovery fix handoff

Base `b033f31`; code **`584b131`** (`cd907ad` fix + tests). Branch `update-mechanism-stage1`.
No MSP/Android/site/VPS/master/phone/release changes.

## Fix

`UpdateRecoveryHost.CreateStartInfo` pins the child Windows PowerShell 5.1
`PSModulePath` to the system 5.1 module directories. A parent PowerShell 7
with its own module path can no longer hide `Get-FileHash` from the recovery
host. SHA-256 script verification, the 30-second validated readiness timeout,
`-NoProfile`, and “close GUI only after validated readiness” are unchanged.

Regressions at `584b131`: polluted `PSModulePath` → child finds `Get-FileHash`
and completes readiness; tampered script → SHA mismatch / `UPD_RECOVERY_PREPARE`,
no readiness. **62/62** updater tests PASS.

## Packages and manifest

| Artifact | Size | SHA-256 |
|---|---:|---|
| QA baseline 1.3.36 `release-ps7-baseline1336/MIGA-1.3.36-x64.msi` | 82 465 093 | `E7612E3D7321C4CAF760635CED6034D777166DF283812F43C23BC31FA77B2D10` |
| QA target 1.3.37 `release-ps7-target1337/MIGA-1.3.37-x64.msi` | 82 460 997 | `49BB0AD2001A184147F51657595AD15B2DE5385633C7E93E38C931CC58FF76AF` |
| QA manifest seq50 | — | `C83C60918E8B64770A58D3482AD88082DED7B4E8D3650EF261872528F26346FC` |

Target app `EAF00F45…`, service `FEC4F8EF…`; baseline app same, service `C67C982A…`.
Manifest seq50 `miga-update verify` OK windows/msi.

**VerifyPackage: BLOCKED (tooling).** The MSI build succeeded, but
`VerifyPackage.ps1` failed in PowerShell 5.1 with “Multiple ambiguous overloads
found for CreateInstance” at line 122. This is a verifier-script defect, not an
observed MSI payload failure. The build log is preserved; no PASS is claimed.

## Scenarios

| ID | Scenario | Result |
|---|---|---|
| C-1602 | real MSI Cancel | **NOT RUN/BLOCKED** — dedicated QA run not started after packages arrived |
| C-1618 | foreign MSI transaction + retry | **NOT RUN/BLOCKED** |
| C-3010 | real 3010 + reboot | **NOT RUN/BLOCKED** |
| C-FORCED | failure after stop/transaction + retry | **NOT RUN/BLOCKED** |
| C-CONTROL | cold GUI from PS7 with dirty PSModulePath | **NOT RUN/BLOCKED** |

The earlier exact run `3DB6EE75…` PASS is preserved but is a **different package**;
it is not evidence for these hashes. Unit/regression PASS is separate from real
Windows Installer scenario PASS.

## Review

Independent Reviewer: code **PASS-P2**; package/VM **BLOCKED** (no 62/62 primary log
and no seq50 VM runs at review time; the 62/62 log is now stored at
`evidence/windows-ps7-584b131.log`). Judge: package/VM **BLOCKED**, public release **NO-GO**.

## Next Codex dependency

1. Fix/run `VerifyPackage.ps1` (or accept a documented equivalent) on `49BB…`.
2. Prepare dedicated clean 1.3.36 snapshot, publish seq50 endpoint with exact
   `C83C…`, run 1602/1618/3010/forced/control; capture MSI `MainEngineThread is
   returning`, marker, before/after, config/lists, service, GUI session.
3. Only then decide package acceptance. Release remains **NO-GO**.
