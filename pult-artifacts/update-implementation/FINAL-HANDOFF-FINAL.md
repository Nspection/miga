# Windows updater — final handoff

Branch `update-mechanism-stage1`; base `d87300c`.
Code: **`01e4d96`** (env P1 fix) + test cleanup `84790b7`; final HEAD **`84790b7`**.
No master/site/VPS/phone/Android/MSP/release changes.

## Three recovery items

1. **COR_*/COMPLUS_*/DOTNET_* inheritance — FIXED (P1 closed).**
   `CreateStartInfo` removes those prefixes plus `PSExecutionPolicyPreference` and
   `__PSLockDownPolicy`, pins system Windows PowerShell 5.1 `PSModulePath`;
   regression uses polluted env and real readiness. 62/62 tests.
2. **Add-Type / ConstrainedLanguage — P2, not P1 (independent reviewer).**
   Actual VM policy is FullLanguage and CONTROL completed; under machine
   ConstrainedLanguage/WDAC `Add-Type` fails closed (`UPD_RECOVERY_PREPARE`), it
   does not bypass policy. CL support is an explicit P2 feature gap.
3. **ready-file TOCTOU — P2, closed for standard user (independent reviewer).**
   Unique per-attempt path, stale-file deletion, trusted ACL (SYSTEM/Admins only
   write), `wait_ok`/installer_pid/recovery_pid validation. A nonce adds
   defense-in-depth but no boundary for the standard unprivileged user.

## New packages (from env fix)

| Artifact | Size | SHA-256 |
|---|---:|---|
| QA baseline 1.3.36 | 82 452 805 | `67F9F5A343D55AEFFF63B489554C18D8E6A9D9B7AC7E4E7A797BF2BF7F6E93CD` |
| QA target 1.3.37 | 82 452 805 | `6FFB1D884F8E9854A5941F489953AE5B68CBE4A3B266738308C154956EA02624` |
| QA manifest seq51 | — | `7988A64ABA5CF03A5B8C6A445AD9CFDF58206D128BBA36B15EDB12857D875D3A` |

Target app `C3853E1B…`, service `572C2791…`; baseline/target built from env-fix
code. **VerifyPackage for these new hashes was not run**; the earlier
74ED/4F7D VerifyPackage PASS belongs to the previous pair.

## VM results

Dedicated VM `MIGA-Codex-ColdRecovery-Resume-20261208`, snapshots preserved.
Elevated console runner proof PASS: Win+R → command → Ctrl+Shift+Enter → UAC Yes;
session 1, High integrity, exit 23 saved to `\\VBOXSVR\MigaQAOut`, repeated after
reboot.

**CONTROL (74ED/4F7D seq50) — PASS:** readiness 5624 ms, old GUI 4420/session1,
new 3032/session1, MSI exit 0, ARP 1.3.37, hashes matched, config preserved,
service Running, post-launch Success. This is the previous packet pair; it is
**not** evidence for `67F9…`/`6FFB…`/seq51.

| Scenario | Result |
|---|---|
| CONTROL on new seq51 pair | **BLOCKED / NOT RUN** |
| 1602 | **BLOCKED / NOT RUN** |
| 1618 | **BLOCKED / NOT RUN** |
| 3010 | **BLOCKED / NOT RUN** |
| FORCED | **BLOCKED / NOT RUN** |

The VM is functional; the new pair arrived after the CONTROL run. No new
`MainEngineThread is returning`, marker, before/after or GUI evidence for the
new hashes. Release remains NO-GO.
