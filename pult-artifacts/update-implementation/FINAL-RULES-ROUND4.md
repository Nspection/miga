# FINAL-RULES-ROUND4 — Windows recovery (readiness/restore) и Android install annulment/pause/single-flight/session

Проект, раунд 1 цикла от `9c2aa46`. Только правила и ревью; код не менялся.
`master`, site, VPS, DNS, сертификаты, телефон — вне работ. Документ уточняет
`ARCH-A-REVOCATION.md`, `FINAL-REVOCATION-RULES.md` и
`RELEASE_COMPATIBILITY.md`. Verdict по финальному коммиту — в §7 (PENDING до
проверки diff).

## 1. Состояние на `9c2aa46`

**Windows.** Recovery уже вынесен из `INSTALLFOLDER`: хост —
`%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`
(`UpdateOptions.cs:40-41`), скрипт — `%ProgramData%\MIGA\recovery\<release>\recover.ps1`
(`UpdateRecoveryHost.cs:32-46`), путь и SHA-256 скрипта/хоста пиннятся в маркере
(`:55-68`), readiness-файл `recovery.ready` (`:99-135`), ожидание msiexec до
30 минут (`:276`), восстановление службы и GUI (`:289-311`), маркерные поля
`installer_exit_code`/`reboot_required`/`boot_time_utc` (`UpdateMarker.cs:27-31`),
пост-проверка с `recoveryPending` и `3010/1641` (`UpdateRecovery.cs:52-57,64-71`).

При этом:
- **`UpdateRecoveryHost.cs:286`** вычисляет boot time через
  `[Environment]::TickCount64`. В Windows PowerShell 5.1 этого свойства нет:
  проверено на `powershell.exe` 5.1.26100.9818 — `[Environment]::TickCount64`
  даёт **пустое значение**, `AddMilliseconds(-$null)` = текущее время, поэтому
  `boot_time_utc` записывается как **время установки**, а не время загрузки.
  Следствие: `UpdateRecovery.cs:34-40` сравнивает реальный boot time с временем
  установки и при аптайме > 2 минут **снимает `RebootRequired` на первом же
  старте**, хотя перезагрузка ещё не была — ложный «успех» после `3010`.
  Дополнительно: `Get-CimInstance Win32_OperatingSystem` в этой сессии вернул
  «Отказано в доступе», поэтому CIM нельзя считать безусловно доступным.
- **`UpdateRecoveryHost.cs:276-280`**: `Wait` возвращает `-1` и при таймауте, и
  при невозможности открыть процесс; ниже (`:289`) при `was_service_running`
  служба всё равно стартует, хотя msiexec мог ещё работать.
- **`UpdateRecoveryHost.cs:126-139`**: readiness проверяется, но после её
  появления живость процесса больше не проверяется — падение сразу после
  `Set-Content` оставляет установку без recovery.
- **`UpdateInstaller.cs`** (ветка `ExitedEarly`): маркер сохраняется для
  `0/3010/1603`, удаляется для остальных — корректно, но при `UPD_RECOVERY`
  маркер удаляется до `AbortPendingInstall`, а откат туннеля выполняет только
  `Install()` (`:74-97`).

**Android.** Правила-примитивы уже описаны, но **не подключены**:
`PauseRules`, `InstallInvalidation`, `SingleFlight`, `SessionRouting`,
`PendingRestoreRules`, `UpdateHandoff` (`UpdateStateRules.kt:82-175`) не
используются `UpdateCoordinator`/`UpdateInstaller`:
- `recordPause`/`clearPause` (`UpdateStateStore.kt:99-111`) не вызываются нигде;
  `pauseSequence` читается (`:41,57,65`), но не пишется;
- `check()` при `NEEDS_PERMISSION` делает ранний выход (`UpdateCoordinator.kt:152`),
  поэтому новый манифест не аннулирует сохранённую установку;
- `onResumed()` (`:281-295`) не имеет single-flight-защиты и не ставит `job`;
  `continueInstall()` (`:301-323`) ставит `job` — два пути могут стартовать
  параллельно;
- приёмник установки (`UpdateInstaller.kt:168-213`) не сверяет identity сессии;
- `loadPendingInstall()` (`:586-614`) восстанавливает установку без проверки
  паузы и установленной версии.

## 2. Правило A — Windows: readiness, wait, restore, 3010/1641, PS 5.1

### A1. Подготовка и readiness
- **A1.1.** Recovery готовится **до** закрытия GUI и **после** handshake, но
  **до** возврата `Handshake` в UI. Порядок: каталог `%ProgramData%\MIGA\recovery\<release>`
  (доверенный, `TrustedDirectory.Ensure`) → запись `recover.ps1` → проверка
  хоста и хэшей → запись полей в маркер (атомарно) → повторная сверка хэшей →
  удаление устаревшего `recovery.ready` → запуск хоста с явными
  `--install-dir/--marker/--installer-pid/--session` → ожидание readiness.
- **A1.2.** Ошибки подготовки — отдельные `UPD_RECOVERY` с причиной в журнале:
  хост отсутствует; хэш хоста/скрипта не совпал; каталог недоверенный/ACL;
  маркер не записался; хэш изменился после записи; stale `recovery.ready` не
  удалился; процесс не стартовал; процесс вышел до readiness; readiness не
  появился за 4 с; процесс умер сразу после readiness.
- **A1.3.** При любой ошибке A1.2: `msiexec` снимается (до `InstallValidate`),
  маркер и recovery-каталог очищаются, туннель восстанавливается, GUI остаётся
  открытым; установка не начинается.
- **A1.4.** Readiness-файл создаётся только после проверки pin-полей
  (`install_dir`, `recovery_sha256`) и **до** ожидания msiexec; содержимое —
  метка времени; файл уникален для попытки (release+GUID), старый удаляется.
- **A1.5.** После появления readiness хост обязан подтвердить живость: повторная
  проверка `HasExited` через 150–300 мс; смерть → `UPD_RECOVERY` (как A1.3).

### A2. Ожидание msiexec
- **A2.1.** Ожидание ограничено 30 минутами; результат различает
  `exited(code)`, `timeout`, `open-failed` (процесс уже мёртв/нет прав).
- **A2.2.** При `timeout`/`open-failed` recovery **не трогает службу и не
  поднимает GUI**: пишет `installer_exit_code=null`, `recovery_error`, не
  удаляет маркер; пост-проверка при следующем старте считает такой маркер
  «зависшим» и разрешает его по A6.
- **A2.3.** Пока msiexec жив, старт службы запрещён (иначе старые бинарники
  поднимаются поверх идущей установки).

### A3. Восстановление службы: missing vs stop error
- **A3.1.** Старт выполняется только если `was_service_running == true` и
  `reboot == false` (не 3010/1641), с backoff до 60 с (500 мс → 1 с → 2 с).
- **A3.2.** Классификация: `service_missing` (Win32 1060/1072 — службы нет),
  `access_denied` (5), `start_failed` (1053/1067/1069 — не ответила/умерла),
  `timeout` (60 с). Каждый класс — отдельный текст и поле маркера
  (`service_start_error`, `service_missing=true`); бесконечных повторов нет.
- **A3.3.** `service_missing` после MSI — пост-проверка `FAIL`
  (`UPD_SERVICE_MISSING`), без цикла старта; предложить ремонт `msiexec /fa`.
- **A3.4.** Ошибка **остановки** службы до установки — отказ до `msiexec`,
  восстановление прежнего состояния (уже в `Install()`), установка не начинается.
- **A3.5.** Ошибка старта после установки — `FAIL` с actionable-текстом, маркер
  сохраняется; успех не объявляется.

### A4. `3010`/`1641`
- **A4.1.** `3010` и `1641` — «установка зафиксирована, требуется перезагрузка»,
  не успех и не провал; туннель не поднимается, маркер сохраняется
  (`reboot_required=true`).
- **A4.2.** `1641` может привести к немедленной перезагрузке: маркер обязан быть
  записан **до** запуска msiexec (уже), а пост-проверка обязана корректно
  работать при `installer_exit_code == null` (A2.2/A6).
- **A4.3.** После перезагрузки: подтвердить факт перезагрузки по тикам (A5.2),
  снять `reboot_required`, проверить версию/три хэша/службу; только затем успех.
- **A4.4.** Проверка `3010`/`1641` не должна зависеть от boot-информации: если
  её нет, `reboot_required` из кода `3010/1641` всё равно сохраняется.

### A5. PowerShell 5.1 boot time
- **A5.1.** Запрещено использовать `[Environment]::TickCount64` в скрипте:
  в PS 5.1 он даёт `$null` (проверено), из-за чего boot time становится равным
  времени установки. Допустимо: `boot_tick_ms = [Environment]::TickCount`
  (Int32, 5.1-safe, с обработкой переполнения 49,7 сут) как основной признак и
  `boot_time_utc` из `Get-CimInstance Win32_OperatingSystem` — только как
  вторичный (CIM может быть недоступен, проверено: «Отказано в доступе»).
- **A5.2.** Факт перезагрузки определяется **по тикам, а не по стенным часам**:
  recovery пишет `boot_tick_ms`; пост-проверка сравнивает его с текущим
  `Environment.TickCount64` (младшие 32 бита). Перезагрузка = `current < stored`
  (с учётом переполнения) или `current - stored` неправдоподобно велико
  (> 30 сут). `boot_time_utc` используется только для лога.
- **A5.3.** Поля маркера пишутся независимо: `installer_exit_code` и
  `reboot_required` сохраняются, даже если boot-информацию получить не удалось;
  ошибка boot time не отменяет запись остальных полей и не отменяет
  `reboot_required` из `3010/1641`.
- **A5.4.** Скрипт обязан работать под `powershell.exe` 5.1 (без `pwsh`,
  без `Add-Type`-зависимостей, недоступных в 5.1) и под PowerShell 7; проверка —
  на обеих версиях, с assertion `boot_tick_ms > 0`.
- **A5.5.** Снятие `reboot_required` допускается только при подтверждённом
  факте перезагрузки (A5.2) **и** отсутствии `PendingReboot()`/расхождения
  `windivert`; один лишь `boot_time_utc` не является доказательством.

### A6. Согласование «зависшего» маркера
- **A6.1.** Маркер с `recovery_path` и `installer_exit_code == null` считается
  pending не дольше 10 минут после `started_at`/mtime recovery-файла; затем
  пост-проверка разрешает его по факту: версия равна целевой и хэши совпали →
  `Success`/`RebootRequired`; иначе → `Failed`.
- **A6.2.** `recoveryPending` не должен навсегда подавлять проверку службы
  (`UpdateRecovery.cs:52-71`).

### A7. Ошибки запуска в UI
- **A7.1.** Любой `UPD_RECOVERY`/`UPD_LAUNCH`/`UPD_HASH`/`1602`/`1618` после
  `StopTunnel` → туннель восстановлен, GUI открыт, маркер/recovery-каталог
  очищены, установка не начата.
- **A7.2.** `AbortPendingInstall` (late pre-close guard) очищает маркер и
  recovery-каталог, иначе следующий старт увидит «вечную» установку.

## 3. Правило B — Android: annulment, pause, single-flight, session identity

### B1. Новый манифест аннулирует сохранённую установку
- **B1.1.** Принятие **другого** манифеста (`manifestSha256` ≠ сохранённому или
  `sequence` выше) немедленно аннулирует: `verified`, `artifact` (файл
  удаляется), `handoff`, `activeSessionId` (abandon), pending-prefs и
  `pending-manifest.json`.
- **B1.2.** Проверка нового манифеста не блокируется состоянием
  `NEEDS_PERMISSION`: явный `check()` обязан принять новый манифест и
  аннулировать старую установку; «сохранить pending» допустимо только для того
  же манифеста (тот же `sequence`+`sha`).
- **B1.3.** После аннулирования UI показывает новый релиз или «нет обновлений»;
  старый APK/сессия не переиспользуются.
- **B1.4.** Транспортные ошибки (`FETCH/TLS/STORAGE/CANCELLED`) не аннулируют
  уже проверенный манифест (`InstallInvalidation.keep`), но и не разрешают
  установку без повторной проверки.

### B2. Пауза `revoked:true` и её сохранение между запусками
- **B2.1.** `revoked:true` (без блока платформы) — подписанная пауза: до возврата
  ошибки сохраняется `pauseSequence = payload.sequence` (монотонно, max).
- **B2.2.** Пауза переживает перезапуск: `StoredUpdateState.pauseSequence`
  читается из DataStore+свидетеля; UI показывает паузу, установка из кэша
  запрещена.
- **B2.3.** Пока пауза активна, `PauseRules.blocks(stored, candidate)` истинно для
  любого манифеста с `sequence <= pauseSequence`; `loadPendingInstall()` не
  восстанавливает установку (`PendingRestoreRules.shouldRestore` = false).
- **B2.4.** Пауза снимается только новым доверенным манифестом с
  `sequence > pauseSequence`, `revoked:false`, прошедшим полную политику
  (подпись, canonical, sequence, время, отзывы, применимость); при снятии
  `pauseSequence` обнуляется атомарно.
- **B2.5.** Более новый revocation-only манифест паузу **не** снимает; он лишь
  обновляет отзывы. `revoked:true` с блоком платформы — противоречие
  (`UPD_REVOKED`), пауза не ставится.
- **B2.6.** `revoked:true` не должен «съедать» уже проверенный и разрешённый
  манифест до сохранения паузы: пауза пишется до возврата ошибки.

### B3. Single-flight для settings/continue/confirm
- **B3.1.** Один `SingleFlight` охватывает вход в `beginInstall` из
  `confirmDownload`, `onResumed`, `continueInstall` (и локального APK-пути).
- **B3.2.** Повторный вход (двойной `onResume`, resume+continue, двойной тап)
  не создаёт вторую сессию: первый вход выполняется, второй получает
  no-op/`UPD_INSTALL_BUSY` без изменения состояния.
- **B3.3.** Флаг снимается в `finally` на всех путях (успех, отказ
  revalidation, исключение, отмена).
- **B3.4.** `check()` может прервать pending только через B1 (новый манифест),
  не через параллельный вход.

### B4. Session identity
- **B4.1.** `sessionId` передаётся в callback-интент (data-URI или extra) и
  сверяется с `activeSessionId` в `UpdateInstallReceiver`; несовпадение/`null`
  при активной сессии → событие игнорируется (лог), UI не меняется.
- **B4.2.** Терминальный статус (`SUCCESS`/`FAILURE_*`/`ABORTED`) очищает
  `activeSessionId`; `STATUS_PENDING_USER_ACTION` — нет.
- **B4.3.** После смерти процесса (`activeSessionId == null`) событие
  принимается только если персистентный маркер в стадии `committed` и
  `toVersionCode` совпадает с ожидаемым; иначе игнорируется как stale.
- **B4.4.** `PendingIntent` — explicit component, `FLAG_UPDATE_CURRENT` с
  requestCode = sessionId; при отказе revalidation сессия abandon-ится, и её
  поздние callback-и не могут изменить UI.

## 4. Ожидаемые PASS/FAIL

| ID | Проверка | Ожидание |
|---|---|---|
| A1-01 | recovery-хост/скрипт/каталог | вне `INSTALLFOLDER`, хэши совпали, в логе `recovery started` |
| A1-02 | ошибка подготовки (хост/хэш/ACL/маркер/ready) | `UPD_RECOVERY`, msiexec снят, GUI открыт, туннель восстановлен |
| A1-03 | процесс умер сразу после readiness | `UPD_RECOVERY` (A1.5), установка не начата |
| A2-01 | msiexec не завершился за 30 мин | `installer_exit_code=null`, служба не тронута, маркер pending |
| A2-02 | msiexec жив, recovery решает стартовать службу | запрещено (A2.3) |
| A3-01 | служба отсутствует (1060) | `service_missing`, пост-проверка FAIL, без цикла |
| A3-02 | служба не стартует (1053/1067) | retry ≤60 с, затем FAIL + текст |
| A3-03 | ошибка остановки до MSI | установка не начата, состояние восстановлено |
| A4-01 | `3010` | `reboot_required=true`, туннель не поднят, маркер сохранён |
| A4-02 | `1641` + немедленная перезагрузка | маркер переживает, пост-проверка после reboot |
| A5-01 | `powershell.exe` 5.1 | `boot_tick_ms` записан, exit code/reboot корректны |
| A5-02 | boot-информация недоступна | `reboot_required` из `3010/1641` сохранён |
| A6-01 | маркер pending >10 мин | разрешается по версии/хэшам, не висит вечно |
| A7-01 | `UPD_RECOVERY` после StopTunnel | туннель восстановлен, маркер очищен |
| B1-01 | новый манифест при pending | старый APK/сессия аннулированы, показан новый |
| B1-02 | тот же манифест при pending | pending сохранён, установка возможна |
| B2-01 | `revoked:true` | `pauseSequence` сохранён до ошибки |
| B2-02 | перезапуск после паузы | пауза активна, установка из кэша запрещена |
| B2-03 | новый `revoked:false` `sequence>pause` | пауза снята, установка разрешена |
| B2-04 | новый revocation-only | пауза сохранена |
| B3-01 | двойной `onResume` | одна сессия, второй вход no-op |
| B3-02 | resume + continue одновременно | одна сессия |
| B3-03 | отказ revalidation в сессии | сессия abandon, флаг снят |
| B4-01 | callback от старой сессии | игнорируется |
| B4-02 | callback после смерти процесса | принимается только для committed-маркера |
| B4-03 | SUCCESS/FAILURE | `activeSessionId` очищен |

## 5. Регрессии (обязаны остаться PASS)

1. Windows: recovery вне `INSTALLFOLDER`, не `MIGA.exe`, MSI не получает lock на
   `MIGA.exe` (R4 предыдущего цикла).
2. Windows: `3010` не успех; успех только по версии+трём хэшам+службе;
   пост-проверка после перезагрузки.
3. Windows: `1602/1618/1603` — установка не начата/отменена, туннель
   восстановлен, маркер не «вечный».
4. Windows: `UPD_KEY_REVOKED`/`UPD_REVOKED_OFFERED`/`UPD_SEQUENCE_CONFLICT`
   (R1/R2 предыдущего цикла) без изменений.
5. Android: revalidation на 4 путях, `UPD_VERIFICATION_STALE`, сброс
   `verified`/artifact/разрешения (R3 предыдущего цикла).
6. Android: отзыв установленной версии не блокирует переход на исправленную;
   отзыв предложенной — блокирует.
7. Android: 281+ тестов и Windows 23+ зелёные; новые тесты A1–A7/B1–B4.
8. UI-потоки: check → доступно → установка; отмена; возврат из settings;
   continue; повтор после перезапуска.

## 6. Открытые вопросы

1. Классификация кодов службы: считать 1060/1072 `service_missing`, а 5 —
   `access_denied`; нужен ли отдельный текст для каждого?
2. Допустим ли `[Environment]::TickCount` c обработкой переполнения как
   единственный признак перезагрузки, или обязателен CIM `LastBootUpTime`
   (который может быть недоступен)?
3. Порог «зависшего» маркера (10 минут) и что делать, если recovery-файл
   отсутствует (переустановка/чистка `%ProgramData%`)?
4. Аннулирование pending при новом манифесте: показывать новый релиз сразу или
   требовать повторного подтверждения пользователя?
5. Нужен ли отдельный код `UPD_PAUSED` или достаточно `UPD_REVOKED` с признаком
   паузы в состоянии?
6. Переносить ли `activeSessionId` в персистентный маркер (переживание смерти
   процесса) или опираться только на `committed`-стадию?

## 7. Verdict по финальному коммиту — PENDING

Проверяется после финального коммита (diff от `9c2aa46`):
- Windows: `UpdateRecoveryHost.cs` (PS 5.1 boot time, атомарная запись полей,
  классификация wait, liveness после readiness), `UpdateRecovery.cs`
  (A6, `service_missing`, `recoveryPending`), `UpdateInstaller.cs`/`UpdateWindow`
  (A7), тесты A1–A7.
- Android: `UpdateCoordinator.kt` (B1 annulment, B2 pause wiring, B3 single-flight),
  `UpdateStateStore.kt` (`recordPause`/`clearPause` вызовы), `UpdateInstaller.kt`/
  receiver (B4), `UpdateStateRules.kt` (использование примитивов), тесты B1–B4.
- Итог: PASS/FAIL по каждому ID §4 с указанием файла/строки; при FAIL —
  конкретный дефект, без коммита.
