# Integration round 2 — clean final matrix

Authoritative details and commands: [CODEX-HANDOFF-FINAL.md](CODEX-HANDOFF-FINAL.md).
Windows code `ff9f702`, Android code `aef27c9`; packages:
MSI `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1`,
MSP `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1`,
APK `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B`,
manifest seq 23 `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6`.

| ID | Scenario | Result | Evidence |
|---|---|---|---|
| W-3010 | full MSI, service running, 3010 + reboot | **PASS** | `evidence/integration-round2/runs/win-final-3010-01/` |
| W-FULL-STOPPED | full MSI, service initially stopped | **PASS** | `evidence/full-stopped.json`, `full-stopped.log`; exit 0, service remains Stopped, hashes/config correct |
| W-1603 | forced MSI failure, config/service restore | **PASS (fail-closed)** | `evidence/fail1603.json`, `fail1603.log`; exit 1603, version/config unchanged, service Running |
| W-CANCEL-1602 | interactive cancel/retry | **BLOCKED** | UIAutomation could not click cancel; no 1602 |
| W-1618 | busy/retry | **BLOCKED** | not run |
| W-SESSION-CA | app-driven handshake/relaunch | **BLOCKED** | full-MSI runs skipped CA |
| W-MSP | MSP runtime chain | **FAIL** | exit 0 but files/version unchanged; `msp-only.json/log` |
| A-FINAL | final APK PackageInstaller | **FAIL** | Play Protect REJECT; remains version 25; `android-final-*` |
| A-OLD | earlier v26 APK A1/A2 | reference only | not final APK |
| M-SEQ23 | manifest/verify/TLS | **PASS** | `verify-*.txt`, HTTPS 200 |
| T-WIN / T-AND / T-TOOLS | tests | **PASS** | 23/23, 281/281, 46/46 |

A FAIL means a run occurred and deviated; BLOCKED is not PASS.
No host install was performed. Windows runs were in a disposable VM; Android in AVD.
