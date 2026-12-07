# MIGA Update Mechanism — implementation brief (branch `update-mechanism-stage1`)

## Goal

Implement the full update mechanism for Windows and Android in a separate branch,
with signed metadata, package verification, MSI/CA + pilot MSP, Android
PackageInstaller updater, local HTTPS publication, reproducible build commands,
tests/logs and a Codex handoff. Do not merge to `master`, do not publish a
release, do not touch the site, production VPS or a physical phone.

## Verified Stage 0 facts (use, do not redo)

- Windows S1 **FAIL**: `msiexec /i 1.3.35 /qn` without waiting leaves GUI
  1.3.34 running, disk 1.3.35, exit **3010**.
- Windows S2 **PASS**: stop `MigaClient` + WinDivert before MSI → exit 0,
  hashes 1.3.35, service/driver restored by service start.
- Windows S3 **PASS normal + timeout** with a test CA-MSI:
  - args must be one quoted line (`MIGA_RELAUNCH_PATH` contains spaces);
  - event must be `Global\...` (CA server cannot open `Local\`);
  - normal: CA Signal/Wait/InstallValidate/Relaunch, exit 0, new GUI in session 1;
  - timeout: exit **1603**, no product/dir created.
- Windows rollback with `routing_lists` fixture `98347595…`: forced MSI failure
  returned **1603**, version returned **1.3.34**, config hash preserved,
  service stopped. Route execution after rollback and Agent 1.3.32 are not yet
  fully proven.
- Codex Windows: two interactive sessions confirmed; `/qb` cancel returned
  **1602** with version/service/hashes preserved; `/qb!` progress has no Cancel
  and upgrade returned **3010**; Defender/Tamper Protection active, no block
  events in the prototype run. Artifacts under `Build/stage0-win-codex/`.
- Codex Android: exact 1.3.18-qa (24) on emulator; system PackageInstaller
  dialog confirmed; cancel preserved installed APK; 1.3.17-qa (23) → 1.3.18-qa
  (24) via system dialog preserved list and two-way UDP. Strict HTTPS with test
  CA passed on Android/.NET; bad root/SAN/signature rejected.
  Artifacts under `Build/stage0-updater-android/`,
  `Build/stage0-codex-followup/`.
- Current QA certificate (published 1.3.18-qa):
  `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`.
- Current published MSI baselines: 1.3.35
  `90646EE76B3E0C91D50A420F8341AF7F334F6528B37F121B63A03D9C95BF4B8C`;
  1.3.34 `53BA8AD2F8E3EE0D39464FCE1D300567DCD1110C46C7B73D0287F85EBC5EA5EA`.

## Decisions already made

- Windows primary path: **MSI + immediate CA wait/relaunch + handshake**.
  Helper is a fallback only if the CA path or edge tests fail.
- Android: one full signed APK; in-app updater verifies package and hands it to
  `PackageInstaller`; user confirms in the system dialog.
- Metadata: canonical JSON, ECDSA P-256/SHA-256 **DER** signature (not P1363),
  HTTPS-only, monotonic `sequence`, `not_before`/`not_after`, platform,
  applicability, SHA-256, key id, optional revocation list.
- MSP: pilot MSP for one explicit base (prefer 1.3.35→1.3.36), full MSI
  fallback; verify WinDivert files are not replaced if unchanged.
- Local HTTPS stand uses test CA/keys; private keys stay outside git and are
  never delivered.

## Code map

- Windows GUI: `MIGA Agent/` (WPF, .NET).
- Windows service: `miga_client/`.
- MSI/WiX/CA: `MigaInstaller.Wix/` (`Package.wxs`, `ServiceState.cpp`).
- Android: `miga_android/` (Kotlin/Compose, applicationId `org.miga.android`).
- Build scripts: `Build/release-*`, `MigaInstaller.Wix/build.ps1`.
- Stage 0 evidence/report: `pult-artifacts/update-council/stage0/`.
- Codex evidence: `Build/stage0-win-codex/`, `Build/stage0-updater-android/`,
  `Build/stage0-codex-followup/`, `Build/stage0-https-strict/`.

## Deliverables

1. Architect A: security design (`ARCH-A-SECURITY.md`).
2. Architect B: product/user flows (`ARCH-B-PRODUCT.md`).
3. Designer: screens/texts (`DESIGNER-UX.md`).
4. Developer: code in branch + build/test commands (`DEVELOPER-REPORT.md`).
5. Reviewer: findings and re-review (`REVIEWER.md`, `REVIEWER-RECHECK.md`).
6. Judge: scenario verdicts/blockers (`JUDGE.md`).
7. Curator: `FINAL-REPORT.md`, package hashes, matrix, handoff.

## Invariants

- No secrets/private keys in git or handoff.
- No `master` merge, no release publication.
- Any unverified scenario must be marked BLOCKED with the exact last step/error,
  never PASS by assumption.
- Builds must be reproducible from documented commands; package hashes recorded.
