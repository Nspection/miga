# Integration round 2 — acceptance status

Code frozen: Windows `ff9f702`, Android `aef27c9`.
Packages: MSI `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1`,
MSP `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1`,
APK `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B`,
manifest seq 23 `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6`.
No host installation; Windows runs only in disposable VM, Android only in AVD.

## Windows VM

**PASS — exact final MSI, base 1.3.35, upgrade with reboot required (3010).**
Run: `evidence/integration-round2/runs/win-final-3010-01/`.
- MSI SHA matched `DD988…`, 82 432 325 B.
- msiexec exit **3010**, 70 s.
- before: ARP 1.3.35, MigaClient Running, app `b67186fc…`.
- after: ARP **1.3.36**, ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`,
  app `8009ec09…`, service `eaf520cd…`, WinDivert `8da08533…`,
  config `51963602…` preserved; service/driver Running.
- after reboot: ARP 1.3.36, app `8009ec09…`, service `eaf520cd…`, service Running.
- msi.log 3.0 MB, screenshot `after-upgrade3010.png`.

**BLOCKED — cancel/1618/retry, MSI failure/service recovery, full app path,
MSP chain.** VM/VBox harness runs ended with `VM did not power off`, missing
`result.json`, or a probe-only result; these are not PASS. Do not infer success
from old Stage-0 runs. MSP metadata is valid (base 1.3.35, PatchBaseline), but the
runtime chain 1.3.35 → MSP → full 1.3.36 over MSP was not completed.

## Android AVD

**BLOCKED — final APK `D5D3…` rejected by Play Protect.**
- Baseline 25 installed, local manifest/APK selected, system PackageInstaller
  dialogs reached; final confirmation followed by
  `INSTALL_FAILED_VERIFICATION_FAILURE`, `VerifyApps REJECT`; version stayed 25.
- Code/log: `evidence/integration-round2/android-final-playprotect.log`,
  `android-final-result.txt`, `android-final-*.xml`.
- A1/A2 (v25→v26 success and cancel) passed on an **earlier v26 test APK**, not on
  final `D5D3…`; that result is separate and not final-APK provenance.

## Matrix

| Scenario | Status | Evidence |
|---|---|---|
| Windows 3010 upgrade with final MSI | PASS | `runs/win-final-3010-01/` |
| Windows cancel/1618/retry same manifest | BLOCKED | run errors/harness incomplete |
| Windows MSI failure/service recovery | BLOCKED | no completed run |
| Windows full app path/relaunch session | BLOCKED | not completed |
| MSP 1.3.35 → patch → full over patch | BLOCKED | metadata only; VM incomplete |
| Android final APK PackageInstaller | BLOCKED | Play Protect REJECT; log |
| Android A1/A2 on earlier test APK | PASS (separate) | earlier evidence, not final APK |
| Android data/VPN two-way on final APK | BLOCKED | install blocked |
| Old official path / v1 manifest | PASS (code/verify) | seq23 verify; old clients not re-run |
| MSP/base metadata | PASS (metadata) | build log; runtime pending |

## Verdict

Current round2 code/package delivery is ready for Codex **review**, not for a
release. The only runtime PASS on the exact final package is Windows 3010.
Everything else remains BLOCKED/PENDING with the exact reasons above.
