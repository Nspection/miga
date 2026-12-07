# Stage 1 — MIGA update mechanism: curator report

Branch: `update-mechanism-stage1` (not merged to `master`).
Status: **in progress — final matrix below is authoritative only after the
reviewer re-check and judge verdict are filled in.**

## 1. Scope and constraints

Implemented/reviewed in a separate branch. Production site, VPS, `master` and
the physical phone were not touched. Test keys are local and are not committed.
The starting point was the Stage 0 report/evidence
(`pult-artifacts/update-council/stage0/`) and Codex's independent Stage 0
artifacts (`pult-artifacts/update-council/STAGE0-CODEX-LAB.md`,
`Build/stage0-win-codex/`, `Build/stage0-updater-android/`,
`Build/stage0-codex-followup/`, `Build/stage0-https-strict/`).

## 2. Architecture (agent deliverables)

- Security: [ARCH-A-SECURITY.md](ARCH-A-SECURITY.md)
- Product: [ARCH-B-PRODUCT.md](ARCH-B-PRODUCT.md)
- UX: [DESIGNER-UX.md](DESIGNER-UX.md)
- Tools: [DEVELOPER-TOOLS.md](DEVELOPER-TOOLS.md)
- Windows: [DEVELOPER-WINDOWS.md](DEVELOPER-WINDOWS.md) (TBD)
- Android: [DEVELOPER-ANDROID.md](DEVELOPER-ANDROID.md) (TBD)
- Review: [REVIEWER.md](REVIEWER.md), [REVIEWER-RECHECK.md](REVIEWER-RECHECK.md)
- Judge: [JUDGE.md](JUDGE.md)

Key decisions: signed canonical manifest with ES256-DER; HTTPS only; monotonic
sequence + expiry + revocation; Windows MSI + immediate CA wait/relaunch
(no helper); MSP pilot with full-MSI fallback; Android in-app verifier hands a
verified APK to `PackageInstaller`, system dialog remains the authority.

## 3. Implemented code

| Area | Location | Status |
|---|---|---|
| Manifest library/CLI, canonical JSON, ES256-DER, 46 tests | `tools/update-manifest/` | implemented; tests PASS (DEVELOPER-TOOLS) |
| Publisher + local HTTPS stand | `tools/update-publish/` | implemented; signed manifest + HTTPS smoke test PASS |
| Windows updater (verify/download/backup/preflight/install/marker/UI) | `MIGA Agent/Updater/`, `MIGA Agent/Views/Update*` | build PASS; runtime matrix TBD |
| Windows CA/MSI integration | `MigaInstaller.Wix/` | TBD |
| Android in-app updater + PackageInstaller | `miga_android/app/src/main/kotlin/org/miga/android/update/` | build/tests TBD |
| Windows MSP pilot | TBD | TBD |

## 4. Build commands

See `tools/update-manifest/README.md`, `tools/update-publish/README.md`,
`DEVELOPER-WINDOWS.md`, `DEVELOPER-ANDROID.md`. The branch is built only from
the documented commands; no manual binary edits.

## 5. Test matrix

Legend: PASS = measured in this branch; REUSE = measured by Codex/Stage 0 and
referenced, not re-run here; BLOCKED = exact blocker recorded; FAIL = measured
failure.

### 5.1 Manifest/security

| ID | Scenario | Result | Evidence |
|---|---|---|---|
| M1 | Valid Windows MSI/MSP + Android manifest | PASS | tools tests 46/46 |
| M2 | Expired / not-yet / generated future | PASS | tools tests |
| M3 | Replay/lower sequence | PASS | tools tests |
| M4 | Corrupt signature/payload/P1363 | PASS | tools tests |
| M5 | Revoked manifest/key, revocation sequence | PASS | tools tests |
| M6 | Wrong product/channel/platform/applicability | PASS | tools tests |
| M7 | Hash/size/missing artifact | PASS | tools tests |
| M8 | Windows/Android client integration | TBD | DEV reports |

### 5.2 Windows

| ID | Scenario | Result | Evidence |
|---|---|---|---|
| W1 | Full MSI over existing install, data preserved | TBD | |
| W2 | CA waits GUI, relaunch same session | REUSE Stage 0 S3 PASS + TBD | Stage 0 `ca-msi.log` |
| W3 | Cancel before install | REUSE Codex 1602 | `Build/stage0-win-codex/...` |
| W4 | MSI error/rollback restores version/config | REUSE Stage 0 failure PASS + TBD | `fail-rollback.json` |
| W5 | 3010/reboot handling | TBD | |
| W6 | Second session refusal (S5) | REUSE Codex S5 env/TBD | `Build/stage0-win-codex/...` |
| W7 | MSP on 1.3.35, then full MSI | TBD | |
| W8 | WinDivert unchanged not replaced | TBD | |
| W9 | Defender active | REUSE Codex S7 partial | `defender.json` |
| W10 | Kaspersky + real VPN traffic | BLOCKED (license/VM) | no artifact |

### 5.3 Android

| ID | Scenario | Result | Evidence |
|---|---|---|---|
| A1 | Same signer/versionCode growth data preserve | REUSE Codex 1.3.17→1.3.18 | `Build/stage0-codex-followup/android-native-final.log` |
| A2 | System dialog deny preserves version/data | REUSE Codex | `Build/stage0-codex-followup/android-cancel.log` |
| A3 | Different signer rejected | REUSE Stage 0 | `android-results.txt` |
| A4 | In-app updater permission/PackageInstaller callbacks | TBD | DEV-ANDROID |
| A5 | Profile/rules/named lists after update | REUSE Codex list/UDP | `fixture-named-list.xml`, `baseline-tunnel.log` |
| A6 | VPN traffic after update | REUSE Codex UDP | `baseline-tunnel.log` |
| A7 | QA/stable key migration | BLOCKED | different keys; no safe migration |

### 5.4 Local HTTPS/publish

| ID | Scenario | Result | Evidence |
|---|---|---|---|
| H1 | Signed manifest + packages + SHA256SUMS | PASS | `publish-test/` |
| H2 | HTTPS serve with test cert | PASS | `https-test` smoke (200) |
| H3 | Bad root/SAN/signature rejection | REUSE Codex `stage0-https-strict` | Codex logs |
| H4 | Reproducible build from clean checkout | TBD | |

## 6. Reviewer findings and fixes

TBD — fill from `REVIEWER.md` / `REVIEWER-RECHECK.md`.

## 7. Judge verdict

TBD — fill from `JUDGE.md`.

## 8. Blockers / not delivered

TBD — exact last step and error, including MSP, Kaspersky/VPN traffic, Windows
VM acceptance, Android runtime in-app callbacks, QA/stable migration.

## 9. Codex handoff

TBD — commit SHA(s), package paths/SHA-256, commands, matrix links.
