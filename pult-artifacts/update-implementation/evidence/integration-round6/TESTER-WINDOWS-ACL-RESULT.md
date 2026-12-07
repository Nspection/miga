# TESTER-WINDOWS-ACL-RESULT — baseline 4DB48D / target 2B7A (seq41)

Дата: 2026-12-07, ~23:20 MSK. Роль: Integration tester (Windows). База цикла `595c5af`; ACL-fix commit `47d0961`.
Работа только в `D:\miga-dev`; Windows — только VM `MIGA-Stage0-20261206`; host-установок нет. MSP/public site не менялись.
**PASS не заявлен.**

## 1. Точные входы

| Объект | SHA-256 / размер |
|---|---|
| Baseline QA 1.3.36 (ACL fix) | `4DB48DD4456234F8F79CEE714C506BE8B4F2931062DFB3DFDF4153ED50C953AD`, 82 456 901 B, `release-acl-baseline1336/MIGA-1.3.36-x64.msi` |
| Target test 1.3.37 | `2B7AF9646F3FB826E8EF8ADE5C0CB035FF51BC3D290BBAAD65FB07F41F53D009`, 82 452 805 B, `release-acl-target1337/MIGA-1.3.37-x64.msi` |
| Test manifest seq41 | `DE9A6728B0691B3EDC9C01F5B188A57B9422C0D9A8E6E4EC7995A6177685C2E2`, `round5-test-site/update/manifest.json` |
| Site | `round5-test-site`, URL `https://localhost:18443/update/manifest.json`; target binds 2B7A |

Файлы: [inputs.sha256](inputs.sha256), [manifest-seq41.json](manifest-seq41.json).

## 2. Baseline install — BLOCKED (VM)

Попытка установки baseline `4DB48D…` на чистую базу 1.3.35:
- MSI запущен elevated; установка дошла до этапа работы `msiexec` (progress window), `MigaClient` был остановлен.
- Затем VM перестала отвечать на guest control: `The guest execution service is not ready`, экран застрял на заставке VirtualBox/чёрном экране; после power-cycle guest control также не восстановился.
- Валидного `result.json` с exit code/ARP/хешами **нет**; [baseline-acl-result.json](baseline-acl-result.json) — частичный результат, не приёмка.
- ACL-error после установки не проверен, потому что baseline не установлен. Это **BLOCKED (VM/guest control)**, не PASS/FAIL ACL-фикса.

Скриншоты: [baseline-progress.png](screens/baseline-progress.png), [baseline-stuck.png](screens/baseline-stuck.png), [recovered.png](screens/recovered.png).

> До коррекции цикла был начат старый baseline `0113…`; он **не использован** для приёмки, его логи не считаются. VM после него пришлось power-cycle/восстанавливать; это и привело к текущему BLOCKED.

## 3. App-driven — не запускался

Из-за отсутствия установленного baseline 1.3.36:
- ACL check и GUI/updater не проверялись;
- target 1.3.37 не скачивался и не устанавливался;
- close GUI/replace/new GUI/session/service Running→Stopped/config/3010 — **BLOCKED**, первичных логов нет.

## 4. Матрица

| ID | Сценарий | Статус | Причина |
|---|---|---|---|
| W-BASE-ACL | Установка baseline 4DB48D + проверка ACL | **BLOCKED** | VM/guest control завис после начала MSI; валидного result нет |
| W-APP-01 | App-driven success Running | **BLOCKED** | baseline не установлен |
| W-APP-02 | App-driven success Stopped | **BLOCKED** | baseline не установлен |
| W-APP-03…07 | cancel/1618/retry/failure/3010/session | **BLOCKED** | baseline не установлен |
| W-DATA | config/lists | **BLOCKED** | установки нет |
| W-EVID | Target/manifest identity | **PASS** | SHA baseline/target/manifest зафиксированы |

## 5. Ограничения

- Manual `0898` на 1.3.35 **не повторялся**.
- MSP/public site не менялись.
- Target 1.3.37 в VM не устанавливался.
- VM после инцидента выключена; snapshot `S0-1.3.35-installed` сохранён.

## 6. Что нужно

1. Восстановить работоспособную disposable VM (guest control/загрузка) и повторить установку baseline `4DB48D…` без старого `0113…`.
2. Проверить, что ACL check больше не блокирует updater.
3. Затем app-driven на target `2B7A…` с signed manifest seq41; сохранить exact SHA/result/логи.
