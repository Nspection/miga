# Холодное автообновление Windows 1.3.36 → 1.3.37 — PASS

Дата: 2026-12-08. Ветка `update-mechanism-stage1`; база `9483241`; код с
readiness 30 с — рабочий diff, закоммичен как `2e1bae7`.
Отдельная VM `MIGA-Stage0-Codex-20261207` (не общая `MIGA-Stage0-20261206`).

## Точные входы

| Артефакт | SHA-256 |
|---|---|
| QA baseline 1.3.36 | `FA8938BFC4840E9C3C905E96374B4394E2EFD4AC65F536AB2AC8010D8B41BC77` |
| target 1.3.37 | `2B7AF9646F3FB826E8EF8ADE5C0CB035FF51BC3D290BBAAD65FB07F41F53D009` |
| QA manifest seq42 | `08372CBD6E13B88AD38F18C3D47BA0485B9D67D6BEA602FF7EE6F58ECEB07D15` |

## Холодный первый запуск

- VM загружена холодно; baseline 1.3.36 установлена ранее, служба Running.
- MIGA запущена из интерфейса; **recovery helper до этого не запускался**.
- updater: `recovery launching ... ready_timeout_ms=30000`; readiness:
  `launch_ms=62`, `ready_ms=4809`.
- CA handshake → `handshake complete; closing the GUI for the installer`.
- Старый GUI: PID **3160**, session **1**; новый GUI: PID **3088**, session **1**.
- MSI target: exit **0**; marker `installer_exit_code=0`,
  `recovery_complete=true`, `reboot_required=false`.
- ARP: **1.3.37** `{59FA12F2-ABCE-4F2F-AE46-6E06A6D45E50}`.
- App `FD63C52C…`, service `C83BE3F5…`, driver `8DA08533…`.
- `config.json` до = после: `842C2F4A…`; служба Running до и после.
- Первый post-launch outcome: `RebootRequired` (Windows pending file rename).
- После контролируемой перезагрузки: `post-launch outcome=Success`,
  installed 1.3.37, app/service/driver hashes match; новый GUI PID 4792,
  session 1; служба Running.

## Итог

**PASS** для критерия холодного обновления из интерфейса. 3010 не требовался:
MSI exit 0; post-launch RebootRequired и последующий Success зафиксированы.
Прогретый повтор и восстановление из памяти не учитывались.

## Первичка

- `app-result.json` (old/new PID, sessions, ARP, files, marker, CA tails)
- `updater.log` (readiness, handshake, post-launch)
- `install-1.3.37.log` (MSI, exit 0)
- `updater-tests.log` (60/60)
- `screens/confirm-dialog.png`, `screens/new-gui.png`
