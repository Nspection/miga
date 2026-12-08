# TESTER-WINDOWS-SCENARIOS-PLAN — 1602 / 1618 / 3010 / FORCED / CONTROL

Цикл: **`b033f31`**, HEAD для новых пакетов: **`584b131`**. Статус: **PLAN / STAND PREP, SHA ожидаются**.
PASS не заявлен: новых baseline/target MSI и seq50 manifest ещё нет; сценарии не запускались.
Common VM **`MIGA-Stage0-20261206` не трогаю**. MSP/public site/Android вне цикла.

## 1. Изоляция VM

- Отдельная VM: **`MIGA-QA-Scenarios-20261208`** (clone/новая, не общая).
- Источник — только dedicated QA VM (`MIGA-Codex-ColdRecovery-20261208`), не `MIGA-Stage0`.
- После установки точного baseline создать snapshot **`QA-1.3.36-clean`**.
- Перед **каждым** сценарием: `VBoxManage snapshot ... restore QA-1.3.36-clean`; проверить ARP 1.3.36, app/service hash, service Running, config hash.
- После сценария — отдельный snapshot/диск не переиспользовать; следующий сценарий только с чистого `QA-1.3.36-clean`.
- Скрипт подготовки: [Prepare-ScenarioVM.ps1](evidence/qa-windows-scenarios-584b131/harness/Prepare-ScenarioVM.ps1) (параметры baseline MSI/SHA; не запускает сценарии).

## 2. Точные входы (заполнить после SHA)

| Вход | SHA-256 | Размер | Путь |
|---|---|---|---|
| Baseline QA 1.3.36 (584b131) | **PENDING** | — | `release-.../MIGA-1.3.36-x64.msi` |
| Target QA 1.3.37 | **PENDING** | — | `release-.../MIGA-1.3.37-x64.msi` |
| Manifest seq50 | **PENDING** | — | test site |
| Test site root | — | — | `round5-test-site` / canonical seq50 |

Перед прогоном: `miga-update verify`, ProductVersion, ProductCode/UpgradeCode, app/service hashes, `git show b033f31/584b131`, clean tree.

## 3. Матрица (экран/действие обязательны)

| ID | Сценарий | Реальное действие | Ожидаемый экран/действие | Первичка PASS | Статус |
|---|---|---|---|---|---|
| **C-1602** | Отмена MSI пользователем | app-driven install → `/qb` окно → UI Automation **Cancel** | «Установка отменена. MIGA работает в прежней версии 1.3.36.» + **«Повторить обновление»**; старая версия/файлы/служба/config целы; marker 1602; retry того же manifest без `UPD_SEQUENCE` | `msiexec.log: MainEngineThread is returning 1602`, `app-result`, marker, UI XML+PNG | PENDING |
| **C-1618** | Чужая транзакция | реальный второй `msiexec` держит installer mutex; app install | «Windows занята другой установкой…», GUI открыт, **«Повторить»**; файлы/служба не тронуты; после освобождения retry success | `1618` log, `app-result`, marker/sequence, UI PNG | PENDING |
| **C-3010** | Реальный 3010 + reboot | build-provided 3010 hook / pending reboot; app install | warning-баннер (не success): «Требуется перезагрузка», **«Перезагрузить сейчас»/«Позже»**; «Подключить туннель» disabled; marker 3010/reboot_required; после reboot — Success | `msiexec.log: 3010`, marker, pre/post screenshots, post-reboot service/hash/config | PENDING |
| **C-FORCED** | 1603/rollback | реальная инъекция (locked file/`MIGA_WAIT_PID=4`) после stop; app install | «Обновление не завершилось…» + **«Повторить обновление»/«Открыть журнал»**; служба восстановлена; версия/файлы/config прежние; retry success | `1603` log, rollback state, marker, UI PNG | PENDING |
| **C-CONTROL** | Cold start PS7 + dirty PSModulePath | запуск MIGA из `pwsh` 7 с `PSModulePath` из PS7+несуществующий путь | до результата — **«Завершаем обновление…»** + spinner/disabled; после — «MIGA обновлена до 1.3.37»/ошибка с действиями; стабильный AutomationProperties marker | PS7 command line, UI XML с marker, screenshots, updater log | PENDING |

**Правило UX:** если текст есть, а требуемой кнопки/экрана нет — **FAIL/BLOCKED UX**, не PASS. PASS только при реальном `msiexec`-коде + проверяемом экране + скриншоте (`JUDGE-ROUND5.md:8-13`, `DESIGNER-ROUND5.md §6`).

## 4. Процедуры

### C-1602
1. Restore `QA-1.3.36-clean`; verify baseline.
2. App-driven install, target seq50; дождаться MSI `/qb`.
3. UI Automation: найти top-level msiexec window, кнопку `Cancel`/`Отмена`; invoke.
4. Ждать exit; зафиксировать `MainEngineThread is returning 1602`; marker 1602.
5. Проверить ARP/app/service/config до=после; GUI существует.
6. Проверить текст + кнопку «Повторить обновление»; нажать; убедиться, что тот же manifest принят без `UPD_SEQUENCE`; повторный install можно не завершать (фиксировать принятие).
7. Скриншоты: MSI cancel, post-cancel GUI, retry screen.

### C-1618
1. Restore baseline.
2. Запустить **реальную** чужую транзакцию: отдельный MSI с long-running CA/`/qb` (не target), удерживать installer mutex; подтвердить, что второй msiexec получает 1618.
3. App-driven install target; ожидать 1618; GUI не закрыт; marker/sequence не испорчены.
4. Проверить текст/кнопку «Повторить», файлы/службу.
5. Освободить mutex; нажать retry; дождаться success target; exit 0.
6. Скриншоты: busy GUI, retry success.

### C-3010
1. Restore baseline; включить **реальный** 3010-trigger (точный hook от build-engineer; если natural pending reboot — зафиксировать).
2. App-driven install; ждать exit **3010**, не 0.
3. Проверить marker `installer_exit_code=3010`, `reboot_required=true`; GUI warning, баннер/кнопки, туннель disabled; НЕ success до reboot.
4. Реальный reboot; после login/launch проверить post-launch Success, ARP/хеши/service/config.
5. Если target возвращает 0 — **BLOCKED/NOT OBSERVED**, не подменять 3010.

### C-FORCED
1. Restore baseline.
2. Инъекция после stop/начала: locked file/ACL/`MIGA_WAIT_PID=4` (реальный отказ MSI).
3. App-driven install; ждать **1603**; rollback: версия/файлы/config прежние; service restored; GUI вернулся.
4. Проверить текст/«Повторить»/«Открыть журнал»; скриншоты.
5. Убрать инъекцию; retry; success.

### C-CONTROL
1. Restore baseline (или post-reboot state для recovery pending).
2. В VM установить PS7; выставить `PSModulePath` с PS7-путями + несуществующий путь; запустить `pwsh -NoProfile -Command "Start-Process ...MIGA.exe"`.
3. Проверить: GUI стартует, recovery pending экран «Завершаем обновление…», действия disabled; после результата — success/error с действиями.
4. UI Automation: стабильный `AutomationProperties.Name`/marker, не только toast; скриншоты.
5. Если экрана нет — UX FAIL/BLOCKED, не PASS по логу.

## 5. Evidence layout

```
evidence/qa-windows-scenarios-584b131/
  inputs.sha256
  vm-snapshot.txt
  C-1602/{app-result.json,msiexec.log,marker.json,ui-*.txt,*.png,config-before/after.json}
  C-1618/...
  C-3010/...
  C-FORCED/...
  C-CONTROL/...
  TESTER-WINDOWS-SCENARIOS-RESULT.md
```

Каждый PASS: `msiexec.log` с `MainEngineThread is returning <code>`, marker, state before/after, UI XML, PNG, exact MSI SHA. Без этого — BLOCKED.

## 6. Текущий статус

- [x] План и матрица с колонкой «экран/действие».
- [x] Учтены DESIGNER-ROUND5 P0/P1: 1602/1618 retry, 3010 banner/tunnel block, forced actions, cold pending marker.
- [ ] Новые baseline/target SHA и seq50 manifest — жду.
- [ ] Dedicated VM clone/baseline snapshot — подготовить после SHA (common VM не трогаю).
- [ ] Все пять сценариев — PENDING; PASS нет.

## 7. Ограничения

- 3010 trigger должен быть реальным; synthetic marker/exit code — BLOCKED.
- 1602/1618/forced — только реальный `msiexec`; unit/mock не PASS.
- Если UI-экран/кнопка отсутствует — UX FAIL/BLOCKED, даже при правильном exit code.
- MSP/public site/Android/общая VM — вне цикла.
