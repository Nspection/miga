# Stage 1 Р Р†Р вЂљРІР‚Сњ PowerShell 7 recovery fix handoff

Base `b033f31`; code **`584b131`** (`cd907ad` fix + tests). Branch `update-mechanism-stage1`.
No MSP/Android/site/VPS/master/phone/release changes.

## Fix

`UpdateRecoveryHost.CreateStartInfo` pins the child Windows PowerShell 5.1
`PSModulePath` to the system 5.1 module directories. A parent PowerShell 7
with its own module path can no longer hide `Get-FileHash` from the recovery
host. SHA-256 script verification, the 30-second validated readiness timeout,
`-NoProfile`, and Р Р†Р вЂљРЎС™close GUI only after validated readinessР Р†Р вЂљРЎСљ are unchanged.

Regressions at `584b131`: polluted `PSModulePath` Р Р†РІР‚В РІР‚в„ў child finds `Get-FileHash`
and completes readiness; tampered script Р Р†РІР‚В РІР‚в„ў SHA mismatch / `UPD_RECOVERY_PREPARE`,
no readiness. **62/62** updater tests PASS.

## Packages and manifest

| Artifact | Size | SHA-256 |
|---|---:|---|
| QA baseline 1.3.36 `evidence/psmodule-584b131/baseline-1336/MIGA-1.3.36-x64.msi` | 82 456 901 | `74EDF33F30338AB3F591C58E5427042D4B468B342AE038B9AD46AE9E75898B1F` |
| QA target 1.3.37 `evidence/psmodule-584b131/target-1337/MIGA-1.3.37-x64.msi` | 82 456 901 | `4F7D6A75EEFA89E1C009766F775A31488C2A127A07374AB30AD4402C2AB40535` |
| QA manifest seq50 | Р Р†Р вЂљРІР‚Сњ | `4530AAC11C98FE54D9BA78D0C9CB9263C35C270CB313C75BC48EF93D58CF7192` |

Target app `EAF00F45Р Р†Р вЂљР’В¦`, service `FEC4F8EFР Р†Р вЂљР’В¦`; baseline app same, service `C67C982AР Р†Р вЂљР’В¦`.
Manifest seq50 `miga-update verify` OK windows/msi.

**VerifyPackage: BLOCKED (tooling).** The MSI build succeeded, but
`VerifyPackage.ps1` failed in PowerShell 5.1 with Р Р†Р вЂљРЎС™Multiple ambiguous overloads
found for CreateInstanceР Р†Р вЂљРЎСљ at line 122. This is a verifier-script defect, not an
observed MSI payload failure. The build log is preserved; no PASS is claimed.

## Scenarios

| ID | Scenario | Result |
|---|---|---|
| C-1602 | real MSI Cancel | **NOT RUN/BLOCKED** Р Р†Р вЂљРІР‚Сњ dedicated QA run not started after packages arrived |
| C-1618 | foreign MSI transaction + retry | **NOT RUN/BLOCKED** |
| C-3010 | real 3010 + reboot | **NOT RUN/BLOCKED** |
| C-FORCED | failure after stop/transaction + retry | **NOT RUN/BLOCKED** |
| C-CONTROL | cold GUI from PS7 with dirty PSModulePath | **NOT RUN/BLOCKED** |

The earlier exact run `3DB6EE75Р Р†Р вЂљР’В¦` PASS is preserved but is a **different package**;
it is not evidence for these hashes. Unit/regression PASS is separate from real
Windows Installer scenario PASS.

## Review

Independent Reviewer: code **PASS-P2**; package/VM **BLOCKED** (no 62/62 primary log
and no seq50 VM runs at review time; the 62/62 log is now stored at
`evidence/windows-ps7-584b131.log`). Judge: package/VM **BLOCKED**, public release **NO-GO**.

## Next Codex dependency

1. Fix/run `VerifyPackage.ps1` (or accept a documented equivalent) on `49BBР Р†Р вЂљР’В¦`.
2. Prepare dedicated clean 1.3.36 snapshot, publish seq50 endpoint with exact
   `C83CР Р†Р вЂљР’В¦`, run 1602/1618/3010/forced/control; capture MSI `MainEngineThread is
   returning`, marker, before/after, config/lists, service, GUI session.
3. Only then decide package acceptance. Release remains **NO-GO**.
