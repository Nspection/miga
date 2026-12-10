# W2 fix — QA pair, runtime, 3010/PFRO, reboot

Status: **PFRO/3010/reboot fix PASS on QA pair; VerifyPackage/GUI runtime evidence present;
RetryButton-after-1603 on the new pair is not captured.**

## Product fix

`MIGA Agent/Updater/UpdateInstaller.cs`:
- removed `/norestart` from the msiexec argument line; MSI now runs `/qb`.
- Regression test asserts `/norestart` is absent.
- Existing tests: **62/62 PASS** under Windows PowerShell 5.1 and under pwsh 7.7
  with a dirty `PSModulePath`.

Commit: `8ec7715` (`stage1: write PFRO on 3010 (remove /norestart) and record QA fix evidence`).

## QA pair (separate from exact e14d, which was not rebuilt)

Built from current source with **private .NET runtime** (`Runtime\host\fxr\10.0.13`,
`Runtime\shared\Microsoft.NETCore.App\10.0.13`, WindowsDesktop runtime), exact target
`miga_client.exe` and exact target identity:

| Package | Size | SHA-256 |
|---|---:|---|
| baseline QA 1.3.36 | 77 168 965 | `72EBBC4F540E69203474C486CAFEB51A82B9C0C1CCBEACB4ED5ECD2C64DF3DFC` |
| target QA 1.3.37 | 77 173 061 | `0C57BF03F313E4E24EFDB139473DBE1F67F4DE25E3DE72D81CEEE2CC17301F6F` |

Paths:
- `Build/qa-fix/baseline-fixed2.msi`
- `Build/qa-fix/target-fixed.msi`

Installed QA baseline (clean uninstall of exact baseline, then QA baseline install):
- version 1.3.36; app `c4e0bd97…` (new updater); service `61d8a80d…`;
- installed file count **531**, runtime present (`hostfxr.dll`, `coreclr.dll`,
  `Microsoft.NETCore.App.runtimeconfig.json` 54 bytes valid JSON);
- MIGA GUI launched successfully (PID 4556, session 1); screenshot `QA-PAIR/gui-after-install.png`.

> The earlier 78.8 MB / 506-file build.ps1 QA MSIs lacked the private runtime and were
> not used for the final runtime test. The 531-file exact-service QA pair above is used.

VerifyPackage:
- `build.ps1` baseline/target pair: PASS (506 files, 1 shortcut) but **without private runtime**;
- exact-service QA pair: `VerifyPackage.ps1` aborted at helper hash lookup because the
  reconstructed verification payload does not contain `ServiceState` helper at the path
  expected by the script. This is a verification-harness gap, not a missing runtime:
  the installed package contains 531 files and launches MIGA.

## 3010 / PFRO / reboot result

Run on `MIGA-QA-Fix-20261210`, clean baseline, holder process in session 1.

Before reboot:
- `PendingFileRenameOperations`:
  - `miga_client.exe` delete entry,
  - `TBM934E.tmp` → `miga_client.exe`;
- `TBM934E.tmp` present;
- `miga_client.exe` still `61d8a80d…` (baseline);
- marker present, `installer_exit_code=3010`, `reboot_required=true`;
- MSI log has the file-in-use path and **3010**; `filesinuse.png` shows the real MSI dialog.

After a real reboot:
- `miga_client.exe` = **`1d65d2b939f80908aa5fb3dccb1896c8e2dde909eeb3bd3a4dfce1f1f7dbb481`**;
- service `MigaClient` = **Running**;
- PFRO empty;
- marker cleared after the target GUI started;
- updater log:
  `post-launch boot ticks current=148109 stored=276062 elapsed=4294839343 reboot=True`
  `post-launch: reboot detected; clearing saved 3010/1641`
  `post-launch outcome=Success from=1.3.36 to=1.3.37 installed=1.3.37 app_hash_match=True service_hash_match=True`.

Config: `config.json` before/after = `5196360295e5324025371481254e6a87c150615f8f15d75af6b9b033ad003748`
(this clean run had no named-list fixture; named-list preservation is not claimed here).

## Evidence

- `QA-3010/msi.log` — real 3010 MSI log;
- `QA-3010/updater.log` — reboot detection and Success;
- `QA-3010/filesinuse.png` — real MSI FilesInUse;
- `QA-3010/after-3010.png` — MSI after 3010;
- `QA-PAIR/gui-after-install.png` — QA baseline GUI;
- `VM/PFRO-PROOF.txt` — earlier exact-target PFRO proof;
- `RESULT.md` — this report.

## RetryButton status

`RetryButton` is present in `MIGA Agent/Views/UpdateWindow.xaml` (line 61) and wired to
`RetryButton_Click`. A new-pair 1603/RetryButton runtime capture is **not yet done**;
prior variant-B 1603 rollback evidence used the old app and did not show the button.
This item remains open for the reviewer/next cycle.

## Verdict

- PFRO root cause confirmed and fixed; QA pair contains private runtime and launches.
- 3010 → PFRO → reboot → exact service hash `1d65d2b9`, Running, marker cleared: **PASS**.
- VerifyPackage exact-service package and RetryButton runtime evidence: **OPEN**.
