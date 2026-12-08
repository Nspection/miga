# Windows updater final acceptance handoff

Branch `update-mechanism-stage1`; product env-fix `01e4d96`; handoff HEAD `d1fe26f`.
New final pair built from `84790b7` in `D:\miga-dev\final-acceptance-84790b7` with
PowerShell 7.7 `build.ps1 -Verify`; payload and verification preserved.

## Packages (final, verified)

| Artifact | Size | SHA-256 |
|---|---:|---|
| baseline 1.3.36 | 82 448 709 | `913B662034B8213DE26A4BC8858D08E8C812A4D78E5527B8577C81939DA075AE` |
| target 1.3.37 | 82 452 805 | `9D3F7EE48083DFBDDE2E896DBA8EB5ED01E7E61BDE8C4ABA8D6F6F5F2328BD7F` |
| manifest seq52 | — | `272E7192F3DF3A4AC200C4265BA353FD7CB89E0AC27BF7E7DB79C0D8311E6C48` |

ProductCodes: baseline `{67D04F73-92BE-4794-B7C6-690D86A603E3}`,
target `{5C90EEED-5A9A-4B13-A091-22AADF255F1B}`. Target app `79D1B699…`,
service `F57063F5…`.

VerifyPackage PASS for both under PowerShell 7: 527 files, shortcut, same-version
upgrade, service GUID, runtimeconfig; apphost search-option check executed in the
compatible .NET 10 environment (no PS 5.1 skip).

## P1

1. Env inheritance COR_/COMPLUS_/DOTNET_ — fixed; regression real readiness; 62/62.
2. Add-Type/ConstrainedLanguage — P2 per reviewer; fail-closed, no policy bypass.
3. ready TOCTOU — P2/closed for standard user; ACL + unique path + PID checks.

## VM

Dedicated VM `MIGA-Codex-ColdRecovery-Resume-20261208`. Extreme console runner
confirmed: Win+R → command → Ctrl+Shift+Enter → UAC Yes; session 1, High, exit
23, results in `\\VBOXSVR\MigaQAOut`, repeated after reboot.

CONTROL PASS is on the previous pair `74ED…`/`4F7D…` (readiness 5624 ms, old/new
GUI session 1, MSI exit 0, ARP 1.3.37, hashes/config/service OK, Success). It is
**not** evidence for `913B…`/`9D3F…`.

| Scenario on final pair | Result |
|---|---|
| CONTROL | **BLOCKED / NOT RUN** |
| 1602 | **BLOCKED / NOT RUN** |
| 1618 | **BLOCKED / NOT RUN** |
| 3010 | **BLOCKED / NOT RUN** |
| FORCED | **BLOCKED / NOT RUN** |

Final pair was built after the last VM block; no `MainEngineThread is returning`,
marker or before/after for these hashes. Release NO-GO.
