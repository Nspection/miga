# QA fix pair and status

## Product fix
- `UpdateInstaller.BuildArguments`: removed `/norestart`; now `/qb` so Windows Installer writes PendingFileRenameOperations on 3010.
- Tests: 62/62 under Windows PowerShell 5.1 and pwsh 7.7 with dirty PSModulePath.
- No exact target e14d7869 rebuild.

## PFRO proof
`VM/PFRO-PROOF.txt`: exact target + persistent holder + FilesInUse "Не закрывать" -> PFRO contains TBM -> miga_client.exe; after reboot hash `1d65d2b9...`, service Running, PFRO empty.

## QA pair built with VerifyPackage
- baseline 1.3.36: `Build/qa-fix/baseline/MIGA-1.3.36-x64.msi`, 78 858 615 B,
  SHA-256 `B1692EBD07DCB39B8E81EAEEF740DEEF9CD06C33836D4BDCB83D55BED948E028`,
  VerifyPackage PASS (506 files, 1 shortcut).
- target 1.3.37: `Build/qa-fix/target/MIGA-1.3.37-x64.msi`, 78 866 807 B,
  SHA-256 `8ADAE843C6330214B2DAD215BBF6A1161E4AA1C1C64A02767596D5CDE421A7F1`,
  VerifyPackage PASS (506 files, 1 shortcut).
- Exact-service QA variants (exact target service `1d65d2b9`) also built:
  baseline 77 168 965 B, SHA `5F57E1A16591A5E3EFD5D9DF91A37228EB889E4531ED0861849A282819DB928F`;
  target 77 173 061 B, SHA `0C57BF03F313E4E24EFDB139473DBE1F67F4DE25E3DE72D81CEEE2CC17301F6F`.

## Runtime status
- QA baseline 1.3.36 was installed: app `c4e0bd97…` (new updater), service `61d8a80d…`, Running.
- The app-driven target launch in this harness did not start MIGA (app-result old_pid/new_pid null; no MIGA process), so the final MIGA 3010/reboot/marker-clean run on the new QA pair is **not claimed**. Exact blocker: `VM/baseline-app-launch-blocker.json`.
- RetryButton is present in XAML (`RetryButton`), but new-QA 1603 visual retry is not captured; previous variant B 1603 rollback evidence remains.

## Status
Installer fix and PFRO proof are complete. Final QA-pair runtime acceptance and visual RetryButton evidence are pending the harness app-launch issue.