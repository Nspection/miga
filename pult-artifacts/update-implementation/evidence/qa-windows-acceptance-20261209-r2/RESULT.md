# Windows updater — повторная приёмка после отклонения (2026-12-09, цикл 2)

Статус: **C-1602 PASS (полная первичка). C-1618 / C-3010 / C-FORCED — BLOCKED с точной
причиной. C-CONTROL в этом цикле отдельным прогоном не выполнялся** (см. §6).
Продукт исправлен и пересобран; GO возможен только после закрытия блокеров §5.

## 1. Входы

| Объект | Значение |
|---|---|
| Ветка / коммит продукта | `update-mechanism-stage1` / **`fd1486d`** (база `e183dfe`) |
| Baseline 1.3.36 (пересобран) | 82 465 093 B, `1b1882bacfab4a7647adc1fa8487f8e912512681871fcc9af3fb9b173d250976` |
| Target 1.3.37 (пересобран) | 82 456 901 B, `5b3f2c666d2d7db100148554122c3d9539ced34ebd22cd24a8d640841a652e7c` |
| Manifest | seq **53**, `f8cee463038a7268e560ada527e1b0f3547691094263d1ed0d1ff949af47e2d4` |
| Payload | app `6ffa0952…`, service `11bd7a65…`, driver `8da08533…` |
| ProductCode | baseline `{F78A5FA1-5825-4C3B-97E7-5627D6B3E404}`, target `{AB27FCDD-BC8B-4BAC-8714-51FEEABFF79D}` |
| VerifyPackage | PASS для обоих MSI, 527 файлов, shortcut/service GUID/runtime 10.0.13 |
| VM / снимок | `MIGA-QA-Acceptance-20261208` / **`QA-1.3.36-fixed-1B1882BA-share`** |

### 1.1 Почему baseline пересобран

Сценарий обновления выполняет **updater установленной 1.3.36**. Правки UX (кнопки
«Повторить обновление»/«Открыть журнал») и сохранения marker находятся в её коде, поэтому
без пересборки baseline 1602-retry физически не может пройти. Baseline 1.3.36 и target
1.3.37 собраны из одного дерева `fd1486d`; старый снимок `QA-1.3.36-final-913B-share`
сохранён, но для приёмки использован новый. Старая пара `913B…/9D3F…/seq52` не менялась.

## 2. Исправления продукта (коммит `fd1486d`)

| # | Дефект | Изменение |
|---|---|---|
| 1 | **P0 1602 marker удалялся** | `UpdateInstaller.Launch`: на любом раннем выходе msiexec marker сохраняется и содержит `installer_exit_code`, `outcome`, `from/to`, `package_sha256`; `1602 → outcome=cancelled`, `1618 → busy`, `3010/1641 → reboot-required + reboot_required=true`. `UpdateMarker.WriteResult` дополнен этими полями. |
| 2 | **P0 1602 UX: нет действий** | `UpdateWindow`: добавлена карточка ошибки с кнопками **«Повторить обновление»** (`RetryButton`) и **«Открыть журнал»** (`OpenLogButton`); состояние восстанавливается из marker при открытии окна (`RestoreRetainedAttempt`), т.е. переживает закрытие окна/приложения. |
| 3 | **P0 1602 retry без повторной загрузки** | `RetryButton_Click`: заново проверяет тот же подписанный манифест (sequence/revocation сохраняются, поэтому `UPD_SEQUENCE` нет) и вызывает `PackageDownloader`, который при совпадении размера+SHA-256 возвращает уже проверенный файл **без HTTP-запроса** (в журнал пишется `package cache hit … (no download)`). |
| 4 | **P1 3010: противоречие marker** | `UpdateRecovery`: при `outcome=reboot-required` принудительно выставляется `reboot_required=true`; `PostLaunchOutcome.Cancelled` и `UpdateOutcomes` — единые строки для installer/recovery/UI; `App` показывает отмену как Warning, не Success. |
| 5 | **P1 1618/1603 текст и действия** | `Busy`: «Windows занята другой установкой. Установка не начата — дождитесь завершения и нажмите «Повторить обновление».»; `Cancelled` дополнен «Можно повторить.»; `InstallFailed(from)` передаёт версию и ссылается на существующие кнопки. |
| 6 | **P1 журнал** | `UpdateLog.FindJournal` — «Открыть журнал» открывает свежий `install-<version>.log`, иначе `updater.log`; отсутствие журнала даёт текст, а не молчание. |

## 3. Downstream-анализ (что затронуто и проверено)

- `UpdateMarker`/`WriteResult` читают `UpdateInstaller`, `UpdateRecovery`, `UpdateWindow`:
  добавленные поля аддитивны, старые marker-файлы читаются (nullable).
- Сохранение marker меняет жизненный цикл: `UpdateRecovery.EvaluateAndApply` теперь видит
  1602/1618 и рапортует `cancelled`/`failed`, **не удаляя** marker (удаление только на
  Success или через 7 дней) — иначе терялся бы источник retry. Проверено тестом 1602
  (marker остаётся, повтор предлагается только пока `installed != to`).
- `OffersRetry` не предлагает повтор, если установлена целевая версия, истекли 7 дней или
  recovery ещё пишет результат (`recovery_complete=false` без ошибки).
- Успешный retry перезаписывает marker, recovery удаляет его на Success — CONTROL-путь не
  изменился (в 1602-retry установка завершилась `MainEngineThread 0`, marker удалён).
- `App.ReportUpdateRecoveryAsync`: отмена больше не красится в Success (Warning).
- Обычный запуск из Explorer/PS7 не затронут: изменения только в окне обновления,
  installer/recovery и текстах; окно без marker ведёт себя как раньше.
- GUI-закрытие: `CloseForUpdate`/`OnClosing` не менялись; ранний выход по-прежнему не
  закрывает GUI (кнопки и текст появляются в открытом окне).
- Sequence: повтор того же манифеста разрешён (R2 в тестах), новый манифест — обычная
  проверка; `UPD_SEQUENCE` в 1602-retry отсутствует (подтверждено логом).

## 4. Тесты: 62/62 дважды

| Runner | Команда | Результат | Лог |
|---|---|---|---|
| Windows PowerShell 5.1.26100.9818 | `InvitationTests.exe --updater-only` | `Updater core: 62 cases passed`, exit 0 | `TESTS/ps51-updater.log` |
| pwsh 7.7.0, PSModulePath `…PowerShell\7\Modules;…;C:\nonexistent\Modules` | то же | `Updater core: 62 cases passed`, exit 0 | `TESTS/ps7-updater.log` |

Exe: `a4e610b8be0708413d62748208d2fb19ff321c9ac986f8756470c2c4dbc5e7e9`; в логах —
$PSVersionTable, PSModulePath до/после, hash exe, время, exit code. Расширены существующие
кейсы (маркер 1602 сохраняется, outcome=cancelled, OffersRetry, 3010 reboot_required=true)
без изменения числа кейсов.

## 5. Матрица

| ID | Реальный сценарий | Результат | Вердикт | Первичка |
|---|---|---|---|---|
| **C-1602** | app-driven install → `/qb` MSI → реальный клик «Отмена» (+ подтверждение) → кнопка «Повторить обновление» | `MainEngineThread is returning 1602`, marker `installer_exit_code=1602/outcome=cancelled`, версия/файлы/config не изменились; после retry — `MainEngineThread is returning 0`, ARP 1.3.37, service Running, config hash тот же, `UPD_SEQUENCE` нет, `package cache hit` | **PASS** | `C-1602/` |
| **C-1618** | удержан mutex установщика (`_MSIExecute` + `Global\_MSIExecute`, session 1) перед app-driven install | msiexec **проигнорировал** удержанный mutex и вернул 0 (обновление установилось); реальный 1618 не получен | **BLOCKED** | `C-1618/` |
| **C-3010** | `MIGA.exe` открыт с `FileShare.Read` (замена файла невозможна) + WindowsUpdate/RebootRequired | MSI вернул 0, 3010 не получен; recovery не завершился (`recovery_complete=false`) | **BLOCKED** | `C-3010/` |
| **C-FORCED** | ACL-deny (`CreateFiles, DeleteSubdirectoriesAndFiles`) на `C:\Program Files\M.I.G.A` перед install | MSI вернул 0, 1603 не получен; recovery не завершился | **BLOCKED** | `C-FORCED/` |
| **C-CONTROL** | отдельный прогон на новой паре | не выполнялся в этом цикле (бюджет времени после четырёх прогонов); путь установки подтверждён внутри 1602-retry: `returning 0`, ARP 1.3.37, service Running, config без изменений, GUI перезапущен | **NOT RUN** | `C-1602/result.json`, `updater-result.json` |

### 5.1 C-1602 — детали (PASS)

- Отмена: реальный клик по «Отмена» в `/qb`, затем подтверждение; msiexec завершился с 1602
  (`C-1602/install-1602.log`), GUI остался открыт.
- Marker (`C-1602/result.json`: `marker`): `installer_exit_code=1602`, `outcome=cancelled`,
  `from=1.3.36`, `to=1.3.37`, `package_sha256=5b3f…`, `reboot_required=false`.
- UI после отмены: `retry_button=true`, `open_log_button=true` (`ui-after-1602.txt`).
- Повтор: `cache_lines` содержит `package cache hit … (no download)`; `msi_return` содержит
  `returning 1602` и затем `returning 0`; итог: ARP 1.3.37, service Running,
  `sequence_conflict=false`, `config.json` sha256 до/после совпал (`519636…`).
- Файлы до/после: app `6ffa0952…` → `6ffa0952…` (та же сборка), service `14369739…` →
  `11bd7a65…` (ровно target из манифеста), driver `8da08533…` без изменений.
- Скриншоты: `available.png`, `msi-1602-before-cancel.png`, `after-1602.png`,
  `retry-clicked.png`; UI-dump: `ui-after-1602.txt`, `ui-msi-1602-before-cancel.txt`.

### 5.2 Точные причины блокеров

- **1618.** Удержание `_MSIExecute` и `Global\_MSIExecute` (оба `acquired=true`) не заставляет
  msiexec вернуть 1618 на Windows 11 26100: установка прошла и вернула 0. Для реального 1618
  нужна настоящая вторая транзакция InstallExecute (долгий CA в тестовом MSI); в этом цикле
  такого пакета нет — синтетический код не применялся.
- **3010.** Блокировка `MIGA.exe` (`FileShare.Read`, без delete-share) не привела к
  планированию перезагрузки: MSI вернул 0, 3010 не наблюдался; marker остался с
  `recovery_complete=false`. Ни `installer_exit_code=3010`, ни `reboot_required` в поле не
  появились — противоречие, исправленное в коде, на живом 3010 не подтверждено.
- **FORCED.** ACL-deny на INSTALLFOLDER привёл к тому же: MSI вернул 0, 1603 нет, recovery не
  завершился. Ранний отказ CA (до InstallValidate) как доказательство rollback не годится.
- Общая аномалия этих трёх прогонов: после инъекции msiexec сообщает 0, установка не
  происходит, а recovery-host не пишет `recovery_complete`; это требует отдельного разбора
  (возможно, инъекция ломает CA/логирование). В отчёте не выдаётся за PASS.

## 6. Что нужно для GO (следующий шаг)

1. Реальный 1618: тестовый MSI с длинным CA внутри InstallExecute (или второй настоящий
   установщик), затем повтор того же пакета после освобождения.
2. Реальный 3010: инъекция, при которой MSI сам планирует перезагрузку (занятый файл,
   заменяемый через `MoveFileEx`), с полным `/l*v`; проверить marker
   `installer_exit_code=3010/reboot_required=true/outcome=reboot-required`.
3. Реальный 1603 после handshake с rollback (например, отказ записи в конкретный payload-файл
   без блокировки каталога) и последующим успешным retry.
4. Отдельный C-CONTROL на новой паре (readiness, старая/новая GUI session 1, lists).
5. Authenticode — отдельное release-условие (пакеты не подписаны, как и в предыдущих циклах).

## 7. Первичка

- `00-inputs/hashes.json`, `manifest-seq53.json`, `served-manifest.json`, `SHA256SUMS.txt`,
  `verification-baseline-1336.json`, `verification-target-1337.json`
- `TESTS/ps51-updater.log`, `TESTS/ps7-updater.log`, `TESTS/Run-UpdaterTests.ps1`
- `HARNESS/*.ps1` (Invoke-AcceptanceRun, Guest-Scenario, Guest-Control, Prepare-BaselineSnapshot,
  Run-AllScenarios)
- `C-1602/`: `result.json`, `result.done`, `host.log`, `scenario.log`, `install-1602.log`,
  `install-retry.log`, `updater-result.json`, `ui-*.txt`, `*.png`
- `C-1618/`, `C-3010/`, `C-FORCED/`: `result.json`, `host.log`, `scenario.log` (+ marker в
  `result.json`), точные ошибки в поле `error`
- `BUILD/build.log` — сборка обоих MSI с VerifyPackage
