# Variant B — QA test MSI failing after InstallFiles

Status: **test package built; real 1603 rollback verified; retry to 1.3.37 verified**.
GUI/Retry screenshot is **not captured reliably** — see §7. No product/target MSI was changed.

## 1. Inputs

| Object | Value |
|---|---|
| Branch / HEAD | `update-mechanism-stage1` / `940c17b` (working tree has unrelated WIP) |
| Baseline in VM | 1.3.36, app `1b92e747…`, service Running |
| Exact target (not rebuilt) | `e14d78690df1fc389a621b3e1b7a195615db0b70cad9cdbb513021ff745fdb7d`, 82 456 901 B |
| VM / snapshot | `MIGA-QA-Acceptance-20261208` / `seq59-baseline-clean` |
| Served normal manifest after run | `DB52CD5B97BD666CEA2D03448B0DE0EDEF1FE79B6B03E55E82FABE5D6B03537B` (seq60), test MSI removed |

## 2. QA test package (separate from release/target)

- Path: `Build\qa-acceptance\variantB\MIGA-1.3.37-QA-FAIL-x64.msi`
- SHA-256: **`0787dded7cb4ea9c9d39ae114d38b0a3cce7b2099614616d04726e8b424309a1`**
- Size: 82 457 010 B
- ProductName: `M.I.G.A.`; **ProductVersion 1.3.37**
- UpgradeCode: `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`
- ProductCode: `{9283DB2C-4D87-422F-A0A4-4F0F6F3DE247}` (same identity as exact target)
- QA marker property: `MIGA_QA_TEST_PACKAGE=1`
- Custom action: `MigaQaFailAfterInstallFiles`, `Error` action, InstallExecuteSequence **4001** (InstallFiles is 4000), condition `NOT Installed`
- Source: `BUILD/Package-QA-FAIL.wxs`; test manifest and payload in `BUILD/`.
- The exact target `e14d7869…` was not modified or rebuilt.

Manifest:
- Test manifest seq **61**, SHA-256 `56BCC9A5E528D43E67385FA58326648923B19E74C6AF0C0ED2075B00251E2F67`, URL `MIGA-1.3.37-QA-FAIL-x64.msi`.
- Retry manifest seq **62**, SHA-256 `2eea3857e8dc05dd0fdf3ffe4c31113e592c99d37242a369c8c7bc684de8e26f`, URL normal `MIGA-1.3.37-x64.msi`.

## 3. Test cycle (real 1603)

- Baseline config was seeded with named lists (`routing_lists`: `openai-work` enabled, `berlin-draft` disabled, `later` disabled), while keeping the original server profile.
- MIGA downloaded the QA test MSI, verified its identity and launched real `msiexec` in interactive session 1.
- The QA CA showed the error dialog; OK was pressed in session 1 by a scheduled task (real UI, not synthetic exit).
- MSI log:
  - `InstallInitialize`
  - `InstallFiles`
  - `MigaQaFailAfterInstallFiles` → return code 3
  - `Installation success or error status: 1603`
  - `MainEngineThread is returning 1603`
- Rollback state:

| Check | Before | After |
|---|---|---|
| ARP version | 1.3.36 | **1.3.36** |
| Service `MigaClient` | Running | **Running** |
| `config.json` SHA | `645d42a971ad67d02522e19ef080d66e0adcb47cb0651f2b77c60790b057fcb0` | **same** |
| Named lists | openai-work=true; berlin-draft=false; later=false | **same** |
| Marker | — | `installer_exit_code=1603`, `outcome=failed`, `recovery_complete=true`, `service_missing=false` |

Primary evidence: `C-TEST/msi-install-1.3.37.log`, `marker.json`, `before.json`, `after.json`, `app-result.json`.

## 4. Remove cause and retry

- Test package was removed from the served site; the normal target manifest (seq62, exact target `e14d7869…`) was served.
- Retry through MIGA GUI on the same VM:
  - MSI: `Installation success or error status: 0`, `MainEngineThread is returning 0`.
  - ARP: **1.3.37**; service: **Running**.
  - config SHA and all three named lists unchanged from the pre-test state.
  - Marker: deleted after success.
- Primary evidence: `C-RETRY/msi-install-1.3.37.log`, `result.json`, `before.json`, `after.json`.

## 5. Repeat count

One complete rollback+retry cycle was executed and passed. Two earlier harness iterations were discarded
because the seeded fixture changed the server profile and left `MigaClient` StartPending; they are not
counted as product results. No need for further repeats after the deterministic clean cycle.

## 6. Commands/scripts

- Guest wrapper: `variantB.ps1` (seeds merged config, runs app-driven install, captures before/after/msi/marker).
- Error-dialog dismissal: `click-mouse.ps1` launched by an elevated scheduled task in session 1.
- Task creation/launch used the working legacy `MIGAStage0Runner` elevated task; no product change.
- Build source: `BUILD/Package-QA-FAIL.wxs`; payload reconstructed from the verified exact-target extraction.

## 7. Known evidence gap — GUI/Retry

The app-driven harness recorded `new-gui` PID 1572/session 1, but the `new-gui.png` capture shows the
elevated console instead of the MIGA update window; no `ui-after-failure` dump contains the retry
button. Therefore **Retry-button visual acceptance is NOT claimed**. The rollback and retry behavior are
proven by MSI logs, marker, ARP/service/config/lists. This is a harness capture gap, not a synthetic PASS.

## 8. Primary paths

- `pult-artifacts/update-implementation/evidence/qa-windows-variantB-20261210/`
  - `BUILD/` — test package source, test/retry manifests, payloads
  - `C-TEST/` — before/after, marker, 1603 MSI log, updater log, app-result, UI/screens
  - `C-RETRY/` — retry 0 MSI log, before/after, result, screens
  - `variantB.ps1`, `click-mouse.ps1`, `click-msi-loop.ps1`
- QA MSI: `Build\qa-acceptance\variantB\MIGA-1.3.37-QA-FAIL-x64.msi`
- Exact target untouched: `Build\qa-acceptance\seq59\target\MIGA-1.3.37-x64.msi`
