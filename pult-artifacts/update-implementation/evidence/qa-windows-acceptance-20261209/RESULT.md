# Windows updater acceptance — 2026-12-09

Status: **REVIEW REQUIRED — CONTROL PASS; 1602 UX FAIL; 1618/3010/FORCED BLOCKED**.
No product code was changed in this cycle. The exact pair was tested on the
dedicated VM `MIGA-QA-Acceptance-20261208`.

## Inputs

| Input | Value |
|---|---|
| Branch / HEAD | `update-mechanism-stage1` / `84acee5` |
| Baseline MSI 1.3.36 | `913b662034b8213de26a4bc8858d08e8c812a4d78e5527b8577c81939da075ae`, 82 448 709 B |
| Target MSI 1.3.37 | `9d3f7ee48083dfbdde2e896dba8eb5ed01e7e61bde8c4aba8d6f6f5f2328bd7f`, 82 452 805 B |
| Manifest | seq 52, envelope SHA `272e7192f3df3a4ac200c4265ba353fd7cb89e0ac27bf7e7db79c0d8311e6c48` |
| Snapshot | `QA-1.3.36-final-913B-share` |
| VM baseline | ARP 1.3.36, MIGA.exe `79d1b699…`, service `MigaClient` Running, config `51963602…` |
| Guest session | pultqa, session 1, elevated task (`/rl HIGHEST /it`) |

## 1. Test suite under 5.1 and real PowerShell 7

| Runner | Result | Primary log |
|---|---|---|
| Windows PowerShell 5.1 | **62/62 PASS, exit 0** | `TESTS/ps51-updater.log` |
| pwsh 7.7.0 with dirty PSModulePath (`C:\Program Files\PowerShell\7\Modules;…;C:\nonexistent\Modules`) | **62/62 PASS, exit 0** | `TESTS/ps7-dirty-updater.log` |

The child recovery host receives the system-only `PSModulePath`; the tests
include a polluted-path readiness handshake and an actual script-SHA mismatch
which remains blocked.

## 2. Control harness

Implemented in `HARNESS/` and used for the runs:

- unique `RunId`, host directory and guest directory per run;
- local `host.log`/`control.log` written before any share access;
- explicit `\\VBOXSVR\MigaQAOut` existence check (blocks with no share);
- one scheduled task per run, `/rl HIGHEST /it`, checked `/create` and `/query`
  return codes; task recreated after every snapshot restore;
- `/run` return code checked; guest task name/result are unique;
- every result is written to a local result file and to the unique share
  directory; host also copies the guest directory as a fallback;
- `result.done` final marker, so the host never treats a mid-run JSON as final.

Historical control task definitions and fixed-name copies in the old share
script were not reused.

## 3. Matrix

| ID | Real action | MSI / product result | UI / state | Verdict | Evidence |
|---|---|---|---|---|---|
| **C-CONTROL** | App-driven check/install on exact pair | `MainEngineThread is returning 0`; 1.3.37; service Running; readiness 5197 ms; post-launch Success | update available → confirm → new GUI; no errors | **PASS** | `CONTROL/` |
| **C-1602** | `/qb` MSI window → real click on `Отмена` | `MainEngineThread is returning 1602`; exit 1602 | version 1.3.36, files/config hashes unchanged, service Running; UI shows «Установка отменена…»; **no «Повторить обновление», no «Открыть журнал»**; marker `state.json` absent | **FAIL (UX P0)** | `C-1602/` |
| **C-1618** | Foreign full-UI baseline `msiexec /i` before update | no 1618 observed; target update did not complete in the observation window; version remained 1.3.36 | foreign window existed; no busy text/retry action captured | **BLOCKED — NOT OBSERVED** | `C-1618/` |
| **C-3010** | Real pending-reboot state + app-driven install | MSI returned 0, not 3010; `MainEngineThread is returning 0`; installed 1.3.37 | marker present with `installer_exit_code=0`, `reboot_required=false`, but `outcome=reboot-required`; no MSI 3010 | **BLOCKED — 3010 NOT OBSERVED** | `C-3010/` |
| **C-FORCED** | Lock `MIGA.exe` before install | no product result | share-agent task started, no scenario result before guest session timeout | **BLOCKED** | `C-FORCED/BLOCKED.md` |

### C-1602 detail (confirmed product defect)

- Cancellation was a real click at the MSI `Отмена` control (UI Automation pane,
  bounding box click; screenshot `C-1602/msi-1602-before-cancel.png`).
- MSI log:
  `MSI (s) (FC:B4) [00:03:00:123]: MainEngineThread is returning 1602`.
- Updater:
  `[WARN] msiexec exited before the handshake with 1602`,
  `[WARN] install launch failed outcome=ExitedEarly exit=1602 code=UPD_INSTALL_CANCELLED`.
- Recovery restored service `MigaClient` Running; ARP stayed 1.3.36; all four
  app files and config hash unchanged.
- UI text is correct, but `UpdateWindow` has no retry action and no journal
  action; `state.json` was not retained for the cancellation path. This is a
  confirmed P0 UX gap against `DESIGNER-ROUND5.md`.
- Screenshots: `C-1602/available.png`, `C-1602/after-1602.png`,
  `C-1602/msi-1602-before-cancel.png`; UIA dump `C-1602/ui-after-1602.txt`.

### C-1618 exact limitation

The foreign installer was a real second `msiexec /i MIGA-1.3.36-x64.msi` full-UI
window (PID 7300). A full-UI installer sitting at the maintenance dialog did not
hold the installer mutex during the app install, so the target did not return
1618 and did not complete. No 1618 code was fabricated. The next attempt must
hold a real `InstallExecute` transaction (long-running/suspended custom action),
not merely an idle MSI dialog.

### C-3010 exact limitation

A real pending-reboot signal was set (`WindowsUpdate\…\RebootRequired`);
`Component Based Servicing\RebootPending` is TrustedInstaller-protected and was
denied to the elevated pultqa token. The target MSI still returned 0. The marker
shows `installer_exit_code=0` and `reboot_required=false` yet
`outcome=reboot-required`, which is at least a classification inconsistency to
review. A real MSI 3010 was not observed; `BLOCKED`, not PASS.

### C-FORCED exact limitation

Bootstrap task creation and `/run` both returned 0 and the share was available
(`bootstrap.json`), but the guest agent produced no scenario result before the
guest-control session failed with `VERR_TIMEOUT`; no MSI/marker/UI evidence was
captured. This is a harness blocker, not a product forced-path result.

## Reviewer decision

- CONTROL can be accepted.
- 1602 cannot be accepted for UX: confirmed real 1602 but missing required
  retry/journal actions and missing retained marker.
- 1618, 3010 and FORCED are not PASS; the exact blockers are above. A reviewer
  should reject them until a real 1618 transaction, a real MSI 3010 trigger and
  the forced path are captured with primary MSI/marker/UI evidence.

## Primary files

- `CONTROL/result.json`, `CONTROL/updater.log`, `CONTROL/msiexec.log`,
  `CONTROL/ui-*.txt`, `CONTROL/screen-*.png`
- `C-1602/result.json`, `C-1602/msiexec.log`, `C-1602/updater.log`,
  `C-1602/scenario.log`, `C-1602/ui-after-1602.txt`, `C-1602/*.png`
- `C-1618/result.json`, `C-1618/ui-after-1618.txt`, `C-1618/*.png`
- `C-3010/result.json`, `C-3010/marker.json`, `C-3010/scenario.log`
- `TESTS/ps51-updater.log`, `TESTS/ps7-dirty-updater.log`
