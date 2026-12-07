# Codex handoff РІР‚вЂќ MIGA update mechanism Stage 1

Branch: `update-mechanism-stage1` (HEAD at handoff: `112f8d8`).
Do **not** merge to `master` and do **not** publish. This is a STRUCT-ONLY
prototype with conditions, not a release.

## Packages (authoritative hashes)

| Artifact | SHA-256 |
|---|---|
| `packages/MIGA-1.3.36-x64.msi` | `99B96FBAC6BC5AE8BD4621DFD4C09EBBBBAD79E24FE9F38CCD21C5C1DCE84407` |
| `packages/MIGA-1.3.19-qa.apk` | `6EEC66807B439563D19DCBA95876120EA018F0FD7C88312CCBCF1ED68193D123` |
| `final-site/update/manifest.json` (seq 21) | `722D712E9FF5A8A9D97862E66D8D7FE00630D383B17A248087F80B50B6A83B89` |

Payload: app `D4626FE2РІР‚В¦`, service `2E6E3B14РІР‚В¦`, driver `8DA08533РІР‚В¦`.
Android APK: `versionCode 26`, QA build, local-source URL
`https://localhost:18443/update/manifest.json`.
MSI: **STRUCT-ONLY** РІР‚вЂќ upstream `miga_server` 1.3.0 + runtime 10.0.13,
not release 1.3.36 (F-29).

## Already verified

- **Windows VM** (snapshot `S0-1.3.35-installed`): MSI upgrade РІвЂ вЂ™ 3010;
  stop-first repair РІвЂ вЂ™ 0; CA `UpdateSignal`/`UpdateWaitForGui`/`UpdateRelaunch`;
  new MIGA session 1; service/config preserved.
  Evidence `evidence/stage1-ca5-msi.log`, `stage1-ca5-final.txt`.
- **Android AVD** (`MigaStage0Updater`, snapshot `stage0-ready`): v25 РІвЂ вЂ™
  v26 through in-app local manifest/APK and PackageInstaller system dialog;
  cancel keeps v25; data РІР‚Сљ1 Р С‘Р В· 1РІР‚Сњ preserved.
  Evidence `evidence/android-packageinstaller/`.
- Manifest/tool trust: `check-trust` PASS; `miga-update verify` OK for
  Windows and Android; HTTPS GET 200; tools 46/46; Android 260/260;
  Windows updater 20 cases + GUI build.

## Required independent acceptance before merge

1. Rebuild a **release MSI** with real server 1.3.36 + runtime 10.0.14
   (F-29) and repeat W1/W2/W5 on the release package.
2. Install MSI on a disposable elevated VM only; never on the host.
   Verify 3010 vs 0, service/GUI session, config/backup.
3. Restore AVD snapshot, install v25, repeat 24РІвЂ вЂ™25/PackageInstaller
   success **and** cancel, permission UI, VPN/data preservation.
4. Close or explicitly accept F-06/F-07/F-08/F-11 residuals; re-run
   reviewer recheck and judge.
5. Pilot MSP: needs a real published 1.3.35 baseline with symbols;
   current `.wixpdb` probe ends in `WIX0246` (no transforms), so MSP is
   BLOCKED. Full MSI is the fallback.
6. Kaspersky + real VPN traffic remain BLOCKED.
7. Do not hand off private keys: `D:\miga-update-keys` is outside repo.

## Local stand

- HTTPS: `tools/update-publish/serve.py --root final-site --port 18443`
  with the Stage-0 test leaf; `/update/manifest.json` returns 200.
- Point clients via `MIGA_UPDATE_MANIFEST_URL` /
  `MIGA_UPDATE_ALLOWED_HOSTS` / `MIGA_UPDATE_ALLOW_LOCAL=1` (Windows)
  or the Android local-source Gradle property.
- Release/site/VPS/DNS/certificates were not touched.

## Stop conditions

Stop and escalate if the release MSI requires changing UpgradeCode/ProductCode
semantics, if CA relaunch fails on the release MSI, if PackageInstaller
does not show a system dialog, or if any change would touch `master`,
the production site/VPS, or a physical phone.
