# CA PFRO fix — implementation status

## Changes
- Product passes `MIGA_SERVICE_SHA256` to msiexec.
- `UpdateCA.cpp` new deferred CA `WritePendingFileRename`:
  - reads INSTALLFOLDER + manifest service hash from CustomActionData;
  - idempotent: no PFRO if installed miga_client.exe already matches target;
  - scans TBM*.tmp, hashes with BCrypt SHA-256, selects image matching service hash;
  - preserves existing PFRO and appends delete target + TBM -> target;
  - sets MsiSystemRebootPending and returns 3010.
- `Package.wxs`: SetWritePendingFileRenameData after InstallFiles; deferred impersonate=no CA after it.
- `REBOOT=Suppress` retained.
- UpdateCA compiled successfully (x64 Release).
- Tests: 62/62 PASS under pwsh 7.7 (PS 5.1 run pending).

## QA packages (exact target service 1d65, private runtime)
- baseline `Build/qa-fix/baseline-ca.msi` 77,197,821 B
  SHA `64A1EB3732A182A0CBC902F092C76663F8918D888AE52E49264CF7AA9A1872B8`
- target `Build/qa-fix/target-ca.msi` 77,197,821 B
  SHA `B92AFA8ED4B03DE3F6F1BD1CA2B1C6B00F3E8C8110E844780496DC54978C025A`
- manifest sequence 66 signed and served.

## Blocker
VM `MIGA-QA-Fix-20261210` after snapshot restore is running with
`GuestAdditionsRunLevel=0`; guest control cannot start. Therefore the CA runtime test
(PFRO/3010/no prompt/reboot/hash/marker/config/lists) is **not yet executed**.
No PASS is claimed for the CA path.

## Next
- restore VM guest additions, install baseline-ca, run target-ca with holder;
- verify PFRO before reboot, no reboot prompt, 3010; reboot; hash 1D65D2B9, service Running,
  PFRO empty, marker cleared, outcome Success; config + 3 named lists; RetryButton 1603.