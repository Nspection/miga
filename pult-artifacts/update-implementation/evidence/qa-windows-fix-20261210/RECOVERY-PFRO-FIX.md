# Recovery-side PFRO fix after 3010 (CA8 failure analysis)

## Root cause confirmed
Clean run `3010-clean-20261210-1600`:
- CA `WritePendingFileRename` wrote PFRO and MSI returned 3010;
- **before reboot** `PendingFileRenameOperations` was already absent.
CA runs after InstallFiles, before InstallFinalize; InstallFinalize removes/overwrites
the pending rename. CA after InstallFiles is not a usable mechanism.

## Product fix
`MIGA Agent/Updater/UpdateRecoveryHost.cs`, recovery script:
- after `Wait` returns and `installer_exit_code` is 3010/1641, **before** writing the
  reboot-required marker/GUI relaunch, calls `Write-PendingServiceRename`;
- target: `%INSTALLFOLDER%\miga_client.exe`;
- expected SHA-256: `marker.service_sha256` (for CA8 target `10740F27...`);
- candidate TBM: first try exact TBM named by the MSI `1902` log line, otherwise
  `TBM*.tmp` sorted newest-first; require SHA-256 match;
- idempotent: skips if target already has expected hash, or if the TBM->target pair
  is already in PFRO;
- preserves every existing PFRO string (including unrelated operations) and appends
  delete target + empty + TBM + target;
- writes marker fields `pending_rename_written/source/error` for evidence;
- no-op on 0/1602/1618/1603; errors are logged but do not change the 3010 outcome.

`MigaInstaller.Wix/Package.wxs`:
- CA `SetWritePendingFileRenameData`/`WritePendingFileRename` removed from
  `InstallExecuteSequence`; the CA cannot survive InstallFinalize.

## Builds
- baseline QA 1.3.36 `Build/qa-fix/baseline-rec.msi`:
  77,197,637 B, SHA `FB940B2DF4371B123A86F6E0279EDCE440F3B78EFE1D259A284D8F0CED2A47FA`
- target QA 1.3.37 `Build/qa-fix/target-rec.msi`:
  77,201,733 B, SHA `AC2CEA6A72FC04137E6464A6A84D2CE443A53881C22003435D1B82538DF51746`
- VerifyPackage **PASS**, `verified_file_count=527`, 1 shortcut, for both.
- target service = `10740F27700FCCCCF5DE75B14E0EA98EFF94554312203C5C85C629B1BB3083EE`
- app = `E8C2FA473ACDC3530B9B3AD4E4C309131A0984DA3733861A3936E81BD599063D`.

Tests: 62/62 under PS 5.1 and pwsh 7.7.

## QA status
Runtime QA for this recovery fix is **not yet executed**: VM
`MIGA-QA-Fix-20261210` is running but Guest Additions/guest session is unavailable
(`GuestAdditionsRunLevel=2`, `Error starting guest session`). No PFRO/reboot/hash/
marker/config/lists/RetryButton PASS is claimed for this new pair.

Exact target e14d was not rebuilt. Release not issued.