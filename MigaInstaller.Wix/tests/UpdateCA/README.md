# UpdateCA runtime tests (Windows VM only)

`Build-UpdateCA-Test.ps1` builds a per-user test package with the **same** `UpdateCA.dll`
that `MigaInstaller.Wix/Package.wxs` embeds:

- `TestCA.wxs` — per-user package (`Scope="perUser"`), installs `MIGA.exe` (the small
  `FakeMiga` stand-in) into `%LOCALAPPDATA%\MIGA-UpdateCA-Test`;
- `FakeGui.ps1` — GUI stand-in: creates `Global\MIGAUpdate-test-*`, publishes PID and
  process start time, waits for the CA signal, exits;
- `Test-UpdateCA.ps1` — starts the handshake, runs `msiexec /i ... /qb /norestart` and
  checks the normal and timeout scenarios.

## Host policy

Installing an MSI or running its custom actions on the shared build host is
**forbidden**. The scripts refuse to run unless `-AllowHostRun` is passed, which is
only appropriate inside a disposable Windows VM. The host is build-only.

## Build (host is allowed)

```powershell
cd D:\miga-dev
powershell -NoProfile -ExecutionPolicy Bypass -File MigaInstaller.Wix\tests\UpdateCA\Build-UpdateCA-Test.ps1
```

Outputs:

- `Build\UpdateCA\bin\x64\Release\UpdateCA.dll`
- `Build\UpdateCAFake\bin\x64\Release\MIGA.exe`
- `Build\TestCA\bin\Release\MIGA-UpdateCA-Test.msi` (copied to `tests\UpdateCA\out`)

## Run (Windows VM only)

1. Snapshot or create a disposable Windows VM. A local administrator is **not**
   required: the test package is per-user.
2. Copy the repository folder `MigaInstaller.Wix\tests\UpdateCA\out\` and this
   directory to the VM (or the whole repo).
3. In the VM:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <path>\Test-UpdateCA.ps1 `
  -Msi <path>\MIGA-UpdateCA-Test.msi `
  -ResultDirectory C:\miga-update-ca-test -AllowHostRun
```

4. Expected (`update-ca-result.json`):

- normal: `exit_code = 0`, `event_signaled = true`, `install_dir_created = true`,
  `relaunched = true`, `relaunch.session` equals the harness session;
- timeout: `exit_code = 1603`, `install_dir_created = false`, no ARP entry.

The timeout scenario waits 120 s inside `UpdateWaitForGui`; total run time is about
three minutes.

## Known limitation of the test package

Windows Installer does not execute custom actions sequenced **after** `InstallFinalize`
for a non-elevated per-user install (observed on the host run: `UpdateRelaunch`
present in the sequence at 6601 but never invoked, MSI exit 0). The test package
therefore schedules the same DLL entry point `Before="InstallFinalize"`, while
`Package.wxs` keeps `After="InstallFinalize"` — that placement was proven by Stage 0
S3 in an elevated per-machine install. The VM test proves the relaunch code path and
session; the placement itself relies on Stage 0 S3 and should be re-confirmed with a
real 1.3.36 MSI in an elevated VM.
