# Windows updater acceptance РІР‚вЂќ VM/P1 handoff

Base `d87300c`; code **`584b131`** (PSModulePath fix `cd907ad` + regressions).
Branch `update-mechanism-stage1`; release/merge not performed.

## Packages (from 584b131)

| Artifact | Size | SHA-256 |
|---|---:|---|
| baseline 1.3.36 | 82 456 901 | `74EDF33F30338AB3F591C58E5427042D4B468B342AE038B9AD46AE9E75898B1F` |
| target 1.3.37 | 82 465 093 | `4F7D6A75EEFA89E1C009766F775A31488C2A127A07374AB30AD4402C2AB40535` |
| manifest seq50 | 1 328 | `4530AAC11C98FE54D9BA78D0C9CB9263C35C270CB313C75BC48EF93D58CF7192` |

VerifyPackage PASS for both: 527 files, shortcut, same-version upgrade,
`RemoveExistingProducts=6501`, service GUID. `apphost_search_check` SKIPPED because
PowerShell 5.1 cannot load .NET 10 HostModel; other checks pass.
Updater tests 62/62.

## Dedicated VM

VM `MIGA-Codex-ColdRecovery-Resume-20261208`, 4096 MB/2 vCPU.
Snapshots:
- `original-qa-1337-before-task` UUID `8aaa6a8c-3c7f-4863-88d3-f8d71c089344`.
- `QA-1.3.36-clean-live` UUID `803467a4-6d8b-4e48-b0da-12d447896802`.
- `QA-1.3.36-clean-off` UUID `aeeeff77-3c31-46dd-8fb4-ffbdffb9be65` (poweroff).

QA 1.3.36 (74ED) was installed over the previous 1.3.37; guest reported 1.3.36.
A clean off snapshot was taken. However, guestcontrol remained unstable
(`VERR_TIMEOUT` / РІР‚СљGuest Additions are not readyРІР‚Сњ), so the elevated interactive
runner, result-code return, post-reboot log retrieval, service Running proof,
and named-list fixture were **not verified**. No scenario was started.

The GUI console was reachable; general VM state is functional, but the
automation contract required for scenario evidence is missing.

## P1 decisions

1. **COR_*/COMPLUS_*/DOTNET_* inheritance РІР‚вЂќ OPEN.** `CreateStartInfo` pins only
   `PSModulePath`; dangerous CLR/profiler variables are still inherited by the
   elevated Windows PowerShell 5.1 child. Risk confirmed by code; no fix yet.
2. **Add-Type under ConstrainedLanguage РІР‚вЂќ OPEN/NOT TESTED.** The recovery script
   still compiles `MigaRecoveryNative` via `Add-Type`; no test under the actual
   policy, no fallback. Support policy was not reduced.
3. **ready-file TOCTOU РІР‚вЂќ OPEN/PARTIAL.** Unique per-attempt path and ACL reduce
   risk; no nonce or held handle binds the ready file to the exact launch. A
   write-capable attacker in the recovery directory could still race it.

SHA-256 script verification, 30 s readiness, and close-after-readiness remain in
code; they do not close the three items above.

## Matrix

| ID | Scenario | Result |
|---|---|---|
| C-CONTROL | cold PS7 update | **BLOCKED** РІР‚вЂќ no elevated runner proof / no run |
| C-1602 | real 1602 | **BLOCKED** |
| C-1618 | real 1618 | **BLOCKED** |
| C-3010 | real 3010 + reboot | **BLOCKED** |
| C-FORCED | forced failure after start | **BLOCKED** |

No `MainEngineThread is returning`, updater/MSI log, marker, before/after,
service/config/list proof for the final pair. PASS on `3DB6EE75РІР‚В¦` is a different
package and is not transferred.

## Next dependency

A stable elevated interactive runner on the dedicated VM (console UAC + shared
folder or working Guest Additions) is required; then close/decide the three P1s,
rebuild if code changes, restore `QA-1.3.36-clean-off`, and run the five
scenarios. Release remains NO-GO.

## 2026-12-08 follow-up вЂ” dedicated VM run

- Restored `QA-1.3.36-clean-off`; VM boots to interactive `pultqa` session 1.
- Added writable shared folder `MigaQAOut` (`\\VBOXSVR\MigaQAOut`, host `Build\qa-vm-share`). A guest command wrote `proof.txt` and returned `exit=0`; `query session` shows `pultqa` console session 1.
- The guestcontrol token is **Medium Mandatory Level**, not elevated. An elevated proof via `Start-Process -Verb RunAs` did not produce `elevated-proof.json`; guestcontrol returned `VERR_TIMEOUT`. Console keyboard injection of Win+R did not open the Run dialog; last screen remained the desktop. No UAC confirmation or elevated exit code was obtained.
- QA 1.3.36 is installed (reported 1.3.36); off snapshot `QA-1.3.36-clean-off` exists. Service Running and named lists were not yet proven after the snapshot.
- Five scenarios remain **BLOCKED**; no PASS is claimed.

Exact dependency: one interactive UAC confirmation on the dedicated VM console, or a pre-existing elevated interactive task that can run `\\VBOXSVR\MigaQAOut\elevated-proof.ps1` as `pultqa` in session 1. Without it, the elevated runner contract cannot be demonstrated and matrix runs cannot start.
## CONTROL — PASS (final packages 74ED/4F7D, seq50)

Elevated interactive path confirmed: Win+R → `powershell ...` → Ctrl+Shift+Enter → UAC Yes.
Runner `elevated-proof.ps1` reported `user=pultqa`, `session=1`, `admin=true`,
`integrity=High`; `runner.ps1` returned exit **23** and wrote the result to
`\\VBOXSVR\MigaQAOut`, both before and after reboot. Writable share works.

Cold CONTROL on QA 1.3.36 (74ED) → 1.3.37 (4F7D), manifest seq50 `4530AAC1…`:
old GUI 4420/session1, new GUI 3032/session1, readiness **5624 ms**, MSI exit **0**,
ARP 1.3.37, app `CD2C3F20…`, service `7C288DFE…`, driver `8DA08533…`,
config `51963602…` unchanged, service Running, post-launch **Success**.
Evidence: `evidence/vm-control-584b131/` and `Build/qa-vm-share/control-*`.

1602, 1618, 3010 and FORCED remain **BLOCKED** (not run on final hashes).
The three P1 items remain OPEN. Release NO-GO.