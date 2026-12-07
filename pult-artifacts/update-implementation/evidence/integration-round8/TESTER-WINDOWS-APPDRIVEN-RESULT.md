# TESTER-WINDOWS-APPDRIVEN-RESULT — baseline 26BF / target 2B7A / manifest 22B5

Дата: 2026-12-08, ~01:45 MSK. Роль: Integration tester (Windows). База цикла `d8fe80c`; DownloadAsync fix; ACL-fix baseline.
Работа только в `D:\miga-dev`; Windows — только VM `MIGA-Stage0-20261206`; host-установок нет. MSP/public site не менялись.
**PASS заявлен только для фактически выполненного app-driven success; остальные строки — NOT RUN/BLOCKED.**

## 1. Точные входы

| Объект | SHA-256 / размер |
|---|---|
| Baseline QA 1.3.36 (ACL + DownloadAsync) | `26BF3273B13C111A4B36A761A25FC65650A3F23E13B93D96DF3D8AE585FC18A5`, 82 456 901 B, `release-download-baseline1336/MIGA-1.3.36-x64.msi` |
| Target test 1.3.37 | `2B7AF9646F3FB826E8EF8ADE5C0CB035FF51BC3D290BBAAD65FB07F41F53D009`, 82 452 805 B, `release-acl-target1337/MIGA-1.3.37-x64.msi` |
| Canonical test manifest seq41 | `22B5FA07DB7181A1656C0B6B92C14C592C670C92B5BD8FF4630175040BD49DDF`, 1 320 B |
| Site | canonical `evidence/acl-fix-stand/seq41`, served as `https://localhost:18443/update/manifest.json` |

Файлы: [inputs.sha256](inputs.sha256), [manifest-downloaded.json](logs/manifest-downloaded.json).

## 2. Baseline install

- Установка `26BF…` на чистую 1.3.34: exit **3010**, ARP **1.3.36** `{967F8FD3-B6D4-49C2-BBBE-4A0DF26D6CF8}`, service Running; app `00E4F1E6…`, service `AA0A4E11…`.
- 3010 обработан reboot’ом; после reboot ARP 1.3.36, service Running, app hash совпал.
- Первый запуск установки дал 1618 из-за stuck MSI; после reboot/снятия lock установка завершилась 3010. Это учтено как baseline setup, не app-driven.
- Результат: [baseline-result2.json](baseline-result2.json).

## 3. ACL check — фикс подтверждён

Baseline 1.3.36, GUI elevated (scheduled task `/RL HIGHEST /IT`, session 1), canonical seq41:
- `CheckButton` → **нет** сообщения об unsafe ACL;
- manifest seq41 проверен: `sequence=41 key=miga-upd-2026a target=1.3.37 kind=msi`;
- UI показал доступное обновление, `InstallButton` найден.
- Первый check до восстановления portproxy падал `UPD_FETCH` (localhost:18443), после восстановления CA/portproxy — успешно. Это стенд, не ACL.
- UI: [ui-available.txt](runs/app-1336-to-1337/workdir/ui-available.txt), [ui-update-window.txt](runs/app-1336-to-1337/workdir/ui-update-window.txt).

## 4. App-driven success — PASS

| Проверка | Факт |
|---|---|
| check/download | manifest seq41, target SHA `2B7A…`, download MSI |
| install | msiexec CA handshake `pid=6548`; installer exit **0** |
| old GUI | pid **2844**, session **1**, закрыт после handshake |
| new GUI | pid **2232**, session **1**, запущен recovery |
| ARP | **1.3.37** `{59FA12F2-ABCE-4F2F-AE46-6E06A6D45E50}` |
| app/service hashes | `FD63C52C…` / `C83BE3F5…` — target |
| service | **Running** (Automatic), WinDivert Running |
| config | hash `5196360295E5324025371481254E6A87C150615F8F15D75AF6B9B033AD003748` — **до = после** |
| marker | `installer_exit_code=0`, `recovery_complete=true`, `reboot_required=false`, `was_service_running=true` |
| GUI session | old/new обе session **1** |

Result: [install-result.json](runs/app-1336-to-1337/workdir/app-result.json), [updater.log](runs/app-1336-to-1337/updater.log), [install-1.3.37.log](runs/app-1336-to-1337/install-1.3.37.log), screenshots/UI в `runs/app-1336-to-1337/workdir/`.

## 5. Не выполнено / не заявлять PASS

| Сценарий | Статус | Причина |
|---|---|---|
| target 3010 + reboot | **NOT OBSERVED** | фактический installer exit 0, `reboot_required=false`; отдельный 3010-прогон target не выполнялся |
| service Running→Stopped | **NOT RUN** | baseline/after service Running; stopped-сценарий не запускался |
| cancel 1602 | **NOT RUN** | — |
| 1618/retry | **NOT RUN** | — |
| forced failure after transaction | **NOT RUN** | — |
| manual 0898 | **NOT REPEATED** | запрещено; не запускался |

Baseline setup сам дал 3010 и reboot, но это **не** target app-driven 3010; не переношу его на target.

## 6. Итог

- **W-APP-SUCCESS (check→download→installer→close old GUI→new GUI session 1→1.3.37/service/config)** — **PASS** с первичными логами.
- ACL/DownloadAsync baseline — проверен, check не блокируется.
- Target 3010/reboot, stopped-service, cancel/1618/failure — **NOT RUN**, не PASS.
- Manual 0898 не повторял; MSP/public site не менял.
