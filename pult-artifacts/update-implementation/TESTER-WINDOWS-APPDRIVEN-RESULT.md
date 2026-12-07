# TESTER-WINDOWS-APPDRIVEN-RESULT — target 1.3.37 (3B1DA62…)

Дата: 2026-12-07, ~22:20 MSK. Роль: Integration tester (Windows). База цикла `9c2aa46`; target — **test-only MSI 1.3.37**.
Работа только в `D:\miga-dev`; Windows — только VM `MIGA-Stage0-20261206`; host-установок нет. MSP/public site не менялись.
**PASS не заявлен.**

## 1. Target identity

| Объект | Значение |
|---|---|
| MSI | `release-round4-test1337/MIGA-1.3.37-x64.msi`, 82 452 805 B, SHA-256 `3B1DA62BD78CAF3C504A528758C855ADEF21EFF7978042878EA2CB03238B6C8F` |
| ProductVersion / ProductCode | **1.3.37** / `{9F8772AB-BC71-4E32-855E-AEB5EDC2868B}` |
| App / service hashes (extracted from MSI) | `03EBDA6B…` / `2C9C92F271833DBBF2A59B787F2614FA8A05B1F324AA2C7556CBFB1A417C07D3` |
| Baseline VM | 1.3.36, ProductCode `{042C20BC-45D1-4B0B-B347-16D3C0BF57BF}`, `MigaClient` Running |

## 2. Manifest blocker

- Заявленный **seq28** `49E4F0DC1F6EB51FD890EF6A49E598DBD6A0A443102E63F14408B2F740F084FF` **не найден по URL** `https://localhost:18443/update/manifest.json`.
- На момент проверки `final-site/update/manifest.json` имел **seq29** `C970CFD4…` с `product_version 1.3.36` и MSI `011346F1…` — это **не target 1.3.37**.
- Для проверки harness/ACL был собран **reconstructed test manifest** seq28: target 1.3.37, target SHA, app/service hashes, URL `MIGA-1.3.37-x64-test.msi`, подпись `miga-upd-2026a`. Его SHA-256 `3038169A…`, `miga-update verify` — **OK**. Это **не** заявленный seq28 `49E4…`; для приёмки нужен точный manifest от build-engineer.
- Файлы: [reconstructed-test-manifest.json ](evidence/integration-round4/windows/runs/appdriven-target-3b1da62/reconstructed-test-manifest.json), [verify-target.txt ](evidence/integration-round4/windows/runs/appdriven-target-3b1da62/verify-target.txt), [hashes.txt ](evidence/integration-round4/windows/runs/appdriven-target-3b1da62/hashes.txt).

## 3. App-driven attempt — BLOCKED by ACL

Baseline 1.3.36, GUI запущен elevated через scheduled task `/RL HIGHEST /IT` (session 1), env `MIGA_UPDATE_MANIFEST_URL=https://localhost:18443/update/manifest.json`, `MIGA_UPDATE_ALLOWED_HOSTS=localhost`, `MIGA_UPDATE_ALLOW_LOCAL=1`, test site на 18443.

Проверка `CheckButton` сразу возвращает:
`Каталог обновлений имеет небезопасные права доступа. Обновление отключено до устранения причины.`
Никакого сетевого запроса/скачивания/установки не было; InstallButton не появился.

Первичка: [check-result.json ](evidence/integration-round4/windows/runs/appdriven-target-3b1da62/check-result.json), [ui-check.txt ](evidence/integration-round4/windows/runs/appdriven-target-3b1da62/ui-check.txt). ACL/ручной hardening — [acl-harden.txt ](evidence/integration-round4/windows/logs/acl-harden.txt) (ручной аналог проходит; приложение — нет).

Это **BLOCKED**: app-driven обновление на target 1.3.37 не началось, PASS/FAIL установки отсутствует.

## 4. Матрица

| ID | Сценарий | Статус | Причина |
|---|---|---|---|
| W-APP-01 | App-driven success, service Running | **BLOCKED** | ACL fail-closed до check; target manifest reconstructed не exact; установки нет |
| W-APP-02 | App-driven success, service Stopped | **BLOCKED** | то же; не запускался |
| W-APP-03 | App-driven cancel 1602 | **BLOCKED** | то же |
| W-APP-04 | App-driven 1618/retry | **BLOCKED** | то же |
| W-APP-05 | Forced failure after transaction | **BLOCKED** | то же |
| W-APP-06 | 3010/reboot | **BLOCKED** | то же |
| W-APP-07 | Session/relaunch | **BLOCKED** | то же |
| W-DATA | Config/lists | **BLOCKED** | установки нет |
| W-EVID | Target package identity | **PASS** | MSI SHA/ProductVersion 1.3.37 проверены |
| W-MANIFEST | Exact seq28 manifest | **BLOCKED** | 49E4… отсутствует; public seq29 — target 1.3.36; reconstructed 3038… — не exact |

## 5. Ограничения

- Manual 0898 на 1.3.35 **не повторялся**.
- MSP/public site не менялись; для проверки использован отдельный test-site в evidence, не public final-site.
- Public HTTPS stand возвращён на final-site после проверки.
- App-driven install не запускался; target 1.3.37 в VM не устанавливался.

## 6. Что нужно для продолжения

1. Точный signed manifest seq28 `49E4…` (target 1.3.37) или подтверждение, что reconstructed manifest допустим для механической проверки.
2. Устранение ACL/токен-блокера в baseline 1.3.36 (или подтверждение, что test MSI 1.3.37 исправляет trusted-dir проверку — тогда app-driven возможен только после установки target, что уже не проверка обновления).
3. После этого — один app-driven прогон с exact SHA/логами; без этого PASS невозможен.
