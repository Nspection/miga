# Windows updater — Variant B final report

Date: 2026-12-10. Branch `update-mechanism-stage1`, evidence HEAD `8d8ef06`
(plus variant B evidence `6c2b97d`). Exact target `e14d7869…` was not rebuilt.

## B — PASS as surrogate

QA MSI: `Build/qa-acceptance/variantB/MIGA-1.3.37-QA-FAIL-x64.msi`
SHA-256 `0787dded7cb4ea9c9d39ae114d38b0a3cce7b2099614616d04726e8b424309a1`,
ProductCode `{9283DB2C-4D87-422F-A0A4-4F0F6F3DE247}` (same identity as exact
target), CA `MigaQaFailAfterInstallFiles` Error, sequence 4001 after
`InstallFiles` 4000.

Real failure: `InstallInitialize` → `InstallFiles` → CA return 3 →
`Installation success or error status: 1603` → `MainEngineThread is returning 1603`.

Rollback: ARP 1.3.36, service Running, config `645d42a9…` unchanged, three named
lists (`openai-work`, `berlin-draft`, `later`) unchanged; marker
`installer_exit_code=1603`, `outcome=failed`, `recovery_complete=true`.

Cause removed, normal manifest seq62 served; retry via MIGA: `returning 0`,
ARP 1.3.37, service Running, config/lists unchanged, marker deleted.

Evidence: `pult-artifacts/update-implementation/evidence/qa-windows-variantB-20261210/`.

## Exact pair

CONTROL r24, 1602 r25, 1618 r25, 3010 r21 — all on target `e14d7869…`,
app `1b92e747…`, service `1d65d2b9…`. Evidence committed at
`evidence/qa-windows-acceptance-20261210-r8/` (`8d8ef06`).

## Review verdicts

- Code reviewer: CONDITIONAL. B acceptable for the 1603/rollback leg.
- UX reviewer: CONDITIONAL. 4 PASS on one pair; remaining tails listed.
- Architect (max): CONDITIONAL QA-only, NOT APPROVED for public.

## Open conditions

W2 — 3010 post-reboot hash `miga_client.exe=1d65d2b9…` and marker cleanup after
GUI start. Mandatory; the reprobe failed because the guest task ran in session 0
and produced no `result.done`.

W3 — RetryButton click after 1603 (retry in B used Check → Install). Card and
retained-attempt are evidenced; screenshot is console, not MIGA.

W4 — `OffersRetry` ignores legacy marker `reboot_required`; fix/guard required
for public, waiver possible for QA.

W1 — B is a surrogate; public release still needs exact-target C or an explicit
support reduction in the specification.

W5 — evidence committed (`8d8ef06`).

## Status

Public release: NO-GO. Merge/release not performed. Master, site, VPS, phone,
Android and MSP untouched. QA-only conditional acceptance is possible only after
W2 and owner-signed W1/W3/W4.
