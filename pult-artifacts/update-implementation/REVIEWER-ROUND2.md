# REVIEWER-ROUND2 — чек-лист приёмки исправлений Codex

Ветка: `update-mechanism-stage1`, база `3f7721f`. Дата подготовки: 2026-12-07, ~17:20 MSK.
Роль: независимый Reviewer. **Код, MSI, APK, сайт, VPS и телефон не менялись**; этот файл — только
чек-лист. **Результаты не выдуманы:** по каждому пункту стоит `PENDING` до финального коммита,
куратор пришлёт его SHA и артефакты; после этого чек-лист заполняется по первичным логам.

## 0. Правила приёмки

1. **Один финальный коммит.** Все проверки выполняются на `FINAL_COMMIT` (SHA фиксируется в
   отчёте). Рабочее дерево должно быть чистым (`git status --porcelain` пуст), кроме
   `pult-artifacts/`; иначе результат недействителен.
2. **Только первичные доказательства.** Для каждого PASS — команда, её вывод/лог, SHA-256
   артефакта, время и машина/снимок. Скриншот без лога, отчёт без команды или «по словам
   разработчика» = **BLOCKED**, не PASS.
3. **Никакой установки на хост.** Windows MSI — только disposable elevated VM (снимок
   `S0-1.3.35-installed`), Android — только AVD (снимок `stage0-ready`). На хосте допустимы
   `dotnet build/test`, `gradlew test`, `apksigner`, `aapt2`, COM-чтение MSI, `Get-FileHash`.
4. **Fail-closed:** любое нарушение инварианта (секрет, downgrade, неподписанный пакет, потеря
   данных) = FAIL, даже если «основной сценарий работает».
5. **Один PASS = один сценарий.** Нельзя объединять success/cancel/retry в один PASS.

## 1. Отзыв ключей (revocation) без обновления

### C-01. Windows: `revoked_keys` сохраняются и применяются после перезапуска
**Codex finding:** отзыв ключа без выпуска новой версии не должен «забываться» после рестарта.
**Как.** В `UpdateVerifier.Record` проверить передачу `payload.RevokedKeys` в `UpdateSequenceState`
(сейчас в базе `3f7721f` — передаётся, `UpdateVerifier.cs:135-143`); `UpdateStateStore.Record`
должен объединять список, `UpdateVerifier` — отклонять манифест, если ранее отозванный ключ
отсутствует в `payload.revoked_keys`.
**Сценарий.** (1) Подписать манифест seq N ключом B с `revoked_keys:["miga-upd-2026a"]`,
`revocation_sequence:1`; подать клиенту через локальный HTTPS (env `MIGA_UPDATE_MANIFEST_URL`,
`MIGA_UPDATE_ALLOWED_HOSTS=localhost`, `MIGA_UPDATE_ALLOW_LOCAL=1`). (2) Проверить, что запись
появилась в HKLM `SOFTWARE\MIGA\Client\Update\RevokedKeys` и в
`%ProgramData%\MIGA\updates\sequence.json`/witness. (3) Перезапустить GUI. (4) Подсунуть seq N+1,
подписанный ключом A **без** списка `revoked_keys` — ожидать отказ `UPD_KEY_REVOKED`/`UPD_REVOKED`.
**Доказательства:** `%ProgramData%\MIGA\updates\updater.log` (коды), дамп ветки реестра, файл
`sequence.json` + `sequence.witness`, оба манифеста и их SHA-256, `Get-FileHash` ключей/подписей.
**PASS:** (4) отклонён, запись отозванного ключа сохранилась и не исчезла после рестарта.
**FAIL:** seq N+1 принят; или после рестарта `RevokedKeys` пуст; или отказ только по сети.

### C-02. Android: `revoked_keys`/`revocation_sequence` сохраняются и применяются
**Codex finding:** то же на Android, с учётом DataStore+witness.
**Как.** В `UpdateCoordinator.kt` проверить, что `stateStore.write(..., revocationSequence,
revokedKeys)` вызывается после hash/identity (сейчас вызывает, `:209-216`), а `UpdateVerifier`
принимает `lastRevokedKeys` и требует присутствия всех ранее отозванных ключей.
**Сценарий.** AVD `stage0-ready`; local-source manifest/APK; (1) seq N ключом B с
`revoked_keys:["miga-upd-2026a"]`; (2) перезапуск приложения; (3) seq N+1 ключом A без списка →
ожидать `UPD_KEY_REVOKED`; (4) проверить `DataStore` файл `miga_update.preferences_pb` и
`noBackupFilesDir/update/state.bin` (adb `run-as` только если сборка debuggable; иначе — UI/лог).
**Доказательства:** logcat `MigaUpdate`, `dumpsys package org.miga.android` (versionCode), файлы
DataStore/witness (или их наличие и mtime), манифесты.
**PASS:** отказ после рестарта; состояние revocation не откатилось.
**FAIL:** принят; или состояние сброшено.

### C-03. Отзыв ключа «без обновления» на обеих платформах
**Codex finding:** отзыв не должен требовать выпуска новой версии приложения.
**Как.** Повторить C-01/C-02 без установки нового APK/MSI — только новый подписанный манифест.
**Доказательства:** версия приложения до/после (`ARP`/`PackageInfo`), манифесты, логи.
**PASS:** отзыв применён на текущей версии; версия приложения не менялась.
**FAIL:** для отзыва требуется обновление/переустановка.

## 2. Retry same sequence/hash после cancel/1618

### C-04. Windows: повтор того же манифеста после отмены MSI (`1602`)
**Codex finding:** после отмены/сбоя установки тот же манифест должен оставаться пригодным для
повтора, а не блокироваться `UPD_SEQUENCE`.
**Как.** В `UpdateCoordinator.VerifyDownloadedPackage` запись sequence выполняется до `StopTunnel`;
проверить, что повторный `CheckAsync` с **тем же** `manifest_sha256` и `sequence` разрешён
(исключение same-manifest) либо состояние не продвигается до подтверждённой установки.
**Сценарий (VM).** 1.3.35→1.3.36; в окне MSI `/qb` нажать «Отмена» (или закрыть окно) → `1602`;
GUI не вернулся; проверить `sequence.json`/реестр; запустить MIGA, «Проверить обновления» с тем же
манифестом → ожидать «Доступно 1.3.36»/повтор, не «Данные устарели».
**Доказательства:** `msiexec` exit 1602, `stage1-ca-*.log`, `updater.log` (нет `UPD_SEQUENCE`),
`sequence.json` до/после, SHA-256 манифеста.
**PASS:** повтор того же манифеста предлагается; состояние не потеряно.
**FAIL:** `UPD_SEQUENCE`/«устарело»; или требуется новый seq.

### C-05. Windows: повтор после `1618`/таймаута handshake
**Codex finding:** 1618/таймаут не должны «сжигать» манифест.
**Как.** Запустить параллельную длинную установку (или подделать занятость MSI) → `msiexec`
возвращает 1618 до handshake; приложение остаётся открытым, `UPD_INSTALL_BUSY`; затем повторить
тот же манифест. Отдельно — таймаут 120 с (искусственная задержка CA).
**Доказательства:** `updater.log` (`UPD_INSTALL_BUSY`), `msiexec` exit 1618, `sequence.json`,
маркер `state.json`, отсутствие `UPD_SEQUENCE` при повторе.
**PASS:** повтор проходит, запись sequence не возрастает/разрешается same-manifest.
**FAIL:** повтор блокируется; или GUI закрылся до handshake.

### C-06. Android: повтор после отмены системного диалога
**Codex finding:** A2-cancel не должен делать манифест непригодным.
**Как.** AVD `stage0-ready`, v25, local manifest/APK; в системном диалоге «Отмена» → versionCode 25;
затем «Проверить обновления»/«Повторить» с тем же манифестом; отдельно — убить процесс после
`commit` и запустить снова.
**Доказательства:** `ui-cancel-*.xml`, logcat `PackageInstaller`/`MigaUpdate`, `dumpsys package`
(versionCode 25), DataStore sequence, SHA-256 манифеста.
**PASS:** повтор предлагает то же обновление; данные целы.
**FAIL:** `UPD_SEQUENCE`/«устарело»; или данные потеряны.

### C-07. Retry после сетевого сбоя/битого hash (обе платформы)
**Codex finding:** после `UPD_HASH`/`UPD_SIZE`/обрыва тот же манифест должен приниматься повторно.
**Как.** Оборвать загрузку на 50 %, затем повторить; подменить байт в скачанном файле (не в
манифесте) → `UPD_HASH`, файл удалён; повторить тот же манифест.
**Доказательства:** `updater.log`/logcat с кодами, размер/хэш файла, `sequence.json` до/после,
повторная загрузка.
**PASS:** после ошибки повтор с тем же seq/hash проходит; состояние не продвинуто.
**FAIL:** `UPD_SEQUENCE`; или файл не удалён.

## 3. Отказ lower/different hash

### C-08. Lower sequence (replay)
**Как.** После успешной проверки seq N подать seq N−1 (валидно подписанный) — ожидать
`UPD_SEQUENCE`; установка/скачивание не начинаются; состояние не меняется.
**Доказательства:** `updater.log`/logcat, manifest SHA-256, `sequence.json`/DataStore, отсутствие
новых файлов в `%ProgramData%\MIGA\updates`.
**PASS:** отказ до скачивания; состояние прежнее. **FAIL:** принят/скачан.

### C-09. Different artifact hash/size
**Как.** В манифесте seq N+1 указать hash/размер, не совпадающий с реальным MSI/APK; ожидать
`UPD_SIZE`/`UPD_HASH`; файл удалён; sequence не записан; повтор с исправленным манифестом проходит.
**Доказательства:** логи, `Get-FileHash` артефакта, `sequence.json`, отсутствие `.partial`.
**PASS:** отказ; файл удалён; состояние не продвинуто. **FAIL:** установка начата/sequence записан.

### C-10. APK identity mismatch
**Как.** Подменить package/versionCode/подписанта/`debuggable` в APK (не в манифесте) — ожидать
`UPD_APK_IDENTITY`/`UPD_APK_SIGNER` до создания сессии; системный диалог не появляется.
**Доказательства:** `aapt2 badging`, `apksigner --print-certs`, logcat, отсутствие
`PackageInstallerSession` в `dumpsys package installer`.
**PASS:** отказ до сессии. **FAIL:** диалог/установка.

## 4. Windows: service restore, durable marker, pre-close checks, session

### C-11. Восстановление службы/туннеля после сбоя
**Как.** (1) `StopTunnel` бросает после остановки `MigaClient` (искусственно: остановить драйвер
занятым) — `StopTunnel` должен вызвать `RestoreTunnel` и вернуть службу; (2) сбой `Launch` после
остановки — служба поднята; (3) успех — `UpdateRecovery` поднимает службу, если `wasServiceRunning`.
**Доказательства:** `sc query MigaClient` до/после каждого шага, `updater.log`, `state.json`,
`Get-Service MigaClient`.
**PASS:** служба RUNNING после каждого сбоя/успеха, если была RUNNING. **FAIL:** STOPPED.

### C-12. Durable marker (фазы, kill, reboot)
**Как.** Убить процесс на фазах `launched`, `exited`, `relaunched`, после `InstallFinalize`; после
рестарта GUI должен показать корректный исход (success/reboot/failed), маркер — не потеряться.
**Доказательства:** `%ProgramData%\MIGA\updates\state.json` (phase/поля), `result.json`, лог,
`ARP DisplayVersion`, хэши файлов.
**PASS:** исход восстанавливается после kill/reboot; маркер атомарен. **FAIL:** «тишина»/ложный
success.

### C-13. Pre-close checks: вторая сессия, правки, место, pending reboot
**Как.** (1) Запустить MIGA в другой сессии Windows, нажать «Обновить» — отказ до закрытия GUI,
`UpdateTexts.SecondSession`; (2) несохранённые правки/`HomeShowApply` — «Применить/Отмена»;
(3) мало места — отказ с числами; (4) pending reboot — предупреждение (не блокировка).
**Доказательства:** `UpdatePreflight.FindOtherSessionInstances` лог, WTS-список, скрин/состояние,
`updater.log`, отсутствие `msiexec` при отказе.
**PASS:** все четыре до выхода GUI. **FAIL:** установка начата при второй сессии/правках.

### C-14. Session/relaunch/handshake
**Как.** После handshake новый `MIGA.exe` — `SessionId` пользователя (не 0), один экземпляр;
`UpdateWaitForGui` ждёт реальный процесс; `MIGA_WAIT_START` проверяется (подмена PID → 1603).
**Доказательства:** `Get-Process MIGA | Select Id,SessionId`, `stage1-ca*-msi.log`
(`UpdateSignal`/`WaitForGui`/`Relaunch`), `MIGA_WAIT_START`, exit code.
**PASS:** session 1, wait path, PID-guard. **FAIL:** session 0/нет wait/принят чужой PID.

## 5. F-07, 3010 и проверка успеха

### C-15. Owner + write ACL `%ProgramData%\MIGA`
**Как.** Заранее создать `C:\ProgramData\MIGA` от непривилегированного пользователя (или с
`Users:(F)`), затем запустить обновление; `HardenDirectory` должен `SetAccessRuleProtection(true)`
+ `SetOwner(Administrators)` + убрать наследованных писателей.
**Доказательства:** `Get-Acl` (Owner, Access), `icacls`, попытка записи от `Users`, лог.
**PASS:** owner Administrators/SYSTEM; `Users` без write; обновление продолжается. **FAIL:** owner
пользователь/запись.
**Оговорка:** сбой `HardenDirectory` сейчас только логируется — фиксировать как P2, если ACL не
исправлен, но обновление пошло.

### C-16. MSI удерживается handle (TOCTOU)
**Как.** Во время окна между hash и `msiexec` попытаться переименовать/удалить MSI из-под
`UpdateInstaller` — должно быть отказано (`FileShare.Read`); после старта MSI handle закрыт.
**Доказательства:** `UpdateInstaller.cs:176` (FileStream), `handle`/`Process.Start` лог, попытка
rename (ошибка 32), `updater.log`.
**PASS:** rename/delete заблокированы; MSI запущен. **FAIL:** файл подменяем.

### C-17. `3010` vs `0` и stop-first
**Как.** (1) Служба RUNNING перед MSI → ожидать `3010` (или `0`, если драйвер выгружен), хэши
совпали; (2) stop-first (служба+драйвер STOPPED) → `0`; (3) классификация: app/service совпали,
driver pending → «требуется перезагрузка».
**Доказательства:** `msiexec` exit code, `stage1-ca*-msi.log`, `sc query`, хэши
`MIGA.exe`/`miga_client.exe`/`WinDivert64.sys`, `ARP`.
**PASS:** 3010 при занятой службе, 0 при stop-first, корректный текст. **FAIL:** 3010 без
пояснения/старый exe.

### C-18. Проверка успеха (hash/ARP/marker)
**Как.** После установки сверить `app/service/windivert` с манифестом, ARP `DisplayVersion`,
`UpdateRecovery` (success/reboot), маркер очищен/result.json; при нулевых хэшах — FAIL publisher.
**Доказательства:** `Get-FileHash`, `ARP`, `state.json`, `updater.log`, manifest payload.
**PASS:** все три хэша+ARP; success/rebooot корректен. **FAIL:** «файлы не совпадают»/нулевые хэши.

## 6. MSI/MSP package provenance

### C-19. MSI provenance
**Как.** `Get-FileHash` опубликованного MSI = `windows.sha256` в манифесте = `SHA256SUMS.txt`;
`publish.ps1` берёт хэш из переданного файла (не из `Build/*`), guard на нули;
`msi-inspect.txt` (ProductVersion/ProductCode/UpgradeCode/CA seq).
**Доказательства:** хэши трёх источников, `SHA256SUMS.txt`, `msi-inspect.txt`, `publish.ps1`
вывод, `miga-update verify`.
**PASS:** один файл — один хэш; verify OK. **FAIL:** расхождение (`05eec247…` vs `6f9dcec6…` и т.п.).

### C-20. MSP
**Как.** Запустить `MigaInstaller.Wix/patch/build-pilot-msp.ps1` с реальным 1.3.35 MSI + `.wixpdb`
(если появится); при `WIX0246` — BLOCKED, не PASS. Проверить, что MSP не заменяет неизменённые
файлы (WinDivert) и fallback на полный MSI при 1642/1603.
**Доказательства:** команда/exit, WIX0246, `.wixpdb` baseline, логи MSP, хэши до/после.
**PASS:** патч применён к 1.3.35, base version совпал, WinDivert не заменён, fallback проверен.
**FAIL/BLOCKED:** WIX0246/нет baseline — фиксировать как BLOCKED (текущий статус).

## 7. Android: финальный APK, permission, cancel, retry, data, VPN

### C-21. Финальный APK: identity, permission, установка
**Как.** `aapt2 badging` (versionCode/Name, minSdk, debuggable), `apksigner` (cert `d35c82d7…`,
v2), `REQUEST_INSTALL_PACKAGES`, receiver exported=false; манифест `signer_sha256`/`versionCode`
совпадают. Установка v25→v26 через системный диалог.
**Доказательства:** badging/apksigner логи, `dumpsys package` до/после, system dialog XML,
manifest payload.
**PASS:** v26, cert/подпись совпали, диалог, установка. **FAIL:** cert/versionCode/диалог.

### C-22. Permission-поток
**Как.** Отозвать «Установка неизвестных приложений» (`appops set ... REQUEST_INSTALL_PACKAGES
deny`/настройки), нажать «Обновить» → экран-объяснение → `ACTION_MANAGE_UNKNOWN_APP_SOURCES`;
после возврата — продолжение с проверенного файла; отказ — приложение работает.
**Доказательства:** UI XML permission, logcat, `appops get`, `dumpsys package`.
**PASS:** диалог/настройки/возврат/продолжение. **FAIL:** установка без разрешения/зависание.

### C-23. Cancel системного диалога + retry
**Как.** A2: отмена → versionCode 25, данные целы; затем C-06 retry.
**Доказательства:** `ui-cancel-*`, logcat, `dumpsys package`, DataStore/UI.
**PASS:** отмена без изменений; retry. **FAIL:** установка/потеря данных.

### C-24. Сохранность данных (профили/правила/списки)
**Как.** До обновления зафиксировать состояние: профили, правила, именованные списки, журнал;
после v26 — сравнить (UI/экспорт/`dumpsys`+app-файлы). A1 data preservation должна быть доказана
первичным снимком, не только versionCode.
**Доказательства:** before/after XML/скрин + хэши файлов DataStore (`files/datastore/*.preferences_pb`)
или экспорт, `dumpsys package`.
**PASS:** все перечисленные данные идентичны. **FAIL:** потеря/изменение.

### C-25. VPN вокруг установки
**Как.** С активным VPN: подтверждение установки → VPN остановлен, `vpnWasActive=true`, после
перезапуска баннер «Туннель был отключён» + «Подключить»; подключение работает (UDP-тест).
**Доказательства:** `MigaVpnService` log, `update_marker`/DataStore, UI XML, `dumpsys
connectivity`/VPN, UDP-тест после.
**PASS:** остановлен/восстановлен по кнопке, трафик. **FAIL:** VPN остался/не поднялся/нет баннера.

## 8. Сквозные проверки (обязательны для verdict)

- `tools` 46/46; Windows updater 20 cases; Android 260/260 (61 update) — **после** `FINAL_COMMIT`,
  с логами/XML и датой; текущие логи 14:00/14:24/14:29 старше правок 15:07–16:17 — не считать.
- `miga-update verify` финального манифеста для windows и android; `check-trust` PASS.
- HTTPS `/update/manifest.json` 200 и байтовое совпадение; `SHA256SUMS.txt`.
- `git status` чист; `FINAL_COMMIT` SHA; артефакты `packages/` с хэшами.

## 9. Правило вердикта после финального коммита

Для каждого C: **PASS** — все пункты «Доказательства» приложены и критерий выполнен; **FAIL** —
нарушение; **BLOCKED** — нет первичного лога/сценарий невозможен (указать последнюю команду и
ошибку). Итоговый verdict:
- **merge:** GO только при PASS C-01…C-07, C-11…C-19, C-21; C-20 (MSP) может быть BLOCKED с
  явным отказом; C-08…C-10, C-22…C-25 — PASS или документированный BLOCKED с датой.
- **public release:** NO-GO при любом FAIL в C-01…C-25, отсутствии релизного MSI (F-29) или
  BLOCKED в C-20/C-25.

**Статус на момент подготовки:** runtime-пункты `PENDING` (финальные VM/AVD-логи не получены).
Кодовые статусы — в §10 и §11; §11 уточняет расхождение коммитов.

## 10. Предварительная проверка кода (Windows `46d116a`, Android `aef27c9`)

Статус: **code review выполнен, runtime PENDING** (VM/AVD-логи финальных пакетов ещё не приложены).
Проверено чтением кода и запуском: tools 46/46; Windows `InvitationTests.exe --updater-only` —
23/23 (Debug-сборка 17:50, после `46d116a`); Android XML 32 suite / 281 тест / 0 падений /
82 update (17:40, после `aef27c9`); финальный манифест seq 21 (`722d712e…`) — CLI verify OK
windows+android. Пакеты MSI/APK от build-engineer ещё не получены — provenance PENDING.

**R1 (revocation).** Код: `VerifyAuthentic → RecordRevocation → VerifyPolicy`
(`UpdateVerifier.cs:49-191`), запись до `revoked`/platform/downgrade; `RecordRevocation` не двигает
artifact sequence (`UpdateStateStore.cs:119-139`); key merge/monotonic; тесты есть.
**PASS (code)**, кроме **R1.5**: `WriteAtomic` — temp+move без read-back/сверки
(`UpdateStateStore.cs:422-428`) → **PARTIAL**.

**R2 (retry).** `payload.Sequence < state` → `UPD_SEQUENCE`; равенство разрешено только при
совпадении `manifest_sha256`, иначе `UPD_SEQUENCE_CONFLICT` (`UpdateVerifier.cs:130-143`); запись
sequence после hash+identity (`UpdateCoordinator.cs:115-128`). Тесты 23/23/281.
**PASS (code)**; runtime cancel/1618 — **PENDING**.

**R3 (trusted dir/3010/service).**
- R3.1/3.4 root+staging: `TrustedDirectory.Ensure` — owner/SYSTEM/Administrators, write-ACE,
  reparse, проба (`UpdateStateStore.cs:365-420`); `HardenDirectory` теперь бросает (`:334-363`).
  **PASS (code) для updates/staging**, но см. ниже backup и recheck.
- **R3.3 — PARTIAL/FAIL:** `TrustedDirectory.Ensure` вызывается только в `UpdateDownload.cs:163`;
  перед `msiexec` (после handle) повторной проверки нет (`UpdateInstaller.cs:178-190`).
- **R1.5/R3.4 backup:** `UpdateCoordinator.BackupConfiguration` использует старый аддитивный
  `HardenDirectory` (`UpdateCoordinator.cs:130-135,167-190`) — без owner/write-проверки; R3.1 для
  `backup` не выполнен.
- **R3.6 — FAIL (code):** при `ExitedEarly` (включая `0`/`3010`/`1603`) маркер пишется в result.json
  и **удаляется** (`UpdateInstaller.cs:262-267`); R3.6 требует сохранить маркер до разбора.
- **R3.7 — PARTIAL/FAIL:** `UpdateRecovery` проверяет `IsServiceRunning` **до** `TryStartService`
  (`UpdateRecovery.cs:68-73` vs `:99`), без backoff/60 с и повторной проверки; при остановленной
  службе outcome=Failed, хотя службу можно поднять.
- **R3.5:** 3010 не success, `RebootRequired`/`BootTimeUtc` есть; но из-за R3.6 ранний 3010
  теряет маркер → **PARTIAL**.

**Marker/3010/service/session.** `TryWrite` — WriteThrough+atomic (`UpdateMarker.cs:74-97`);
watchdog (`UpdateWatchdog.cs`) ждёт msiexec, ставит `RebootRequired=3010`, поднимает службу и GUI
в session инициатора; `TryStartWatchdog` передаёт `--session` (`UpdateInstaller.cs:297-325`).
Marker durable — **PASS (code)**, но ранняя ветка R3.6 ломает «3010 до handshake».

**Pre-close checks.** `UpdateWindow.InstallAsync` проверяет вторую сессию, `HasUnsavedChanges`,
место (`:190-215`); **`HomeShowApply` не проверяется** → C-13 **PARTIAL**.

**Encoding — FAIL (P1) только в `46d116a`.** В `UpdateRecovery.cs:63,71,78,85,91` пользовательские
строки двойного кодирования (например `"Р СћРЎР‚Р ВµР В±..."`); UI показал бы мусор в
заголовках/сообщениях recovery. `UpdateWindow.xaml.cs` в `46d116a` — корректный UTF-8 (проверено
`git show`), Android `aef27c9` — корректный UTF-8 (`be8c065`). В `ff9f702` строки `UpdateRecovery`
исправлены; в комментариях `UpdateMarker`/`UpdateStateStore` остались единичные артефакты (P3).

**Android.** R1/R2: `verifyAuthentic → recordRevocation → policy` (`UpdateCoordinator.kt:142-148`);
`UpdateStateRules` + `UpdateStateStore` merge/monotonic (`:72-135`); `UPD_SEQUENCE_CONFLICT`;
тесты 82 update/281 total. **PASS (code)**; A1/A2 runtime на финальном APK — **PENDING**.

**Итог предварительного code review:** R1/R2 — PASS (кроме R1.5), R3 — **три code-дефекта в
`46d116a`** (R3.3, R3.6, R3.7), R3 backup — partial, **encoding — P1 в `46d116a`**, тесты — PASS,
runtime — **PENDING**. **НО:** запрошенный `46d116a` — не HEAD.

## 11. Блокер: запрошенный Windows-коммит `46d116a` — не HEAD

`git log`: `46d116a` (17:48) → **`ff9f702` (17:56, HEAD)** «complete F-07 ACL recheck, marker
preservation and service recovery order». Сборка из `46d116a` (как просил лид) **исключает**
четыре исправления, уже имеющиеся в HEAD, и не может считаться финальной:

| Дефект в `46d116a` | Доказательство | Исправление в `ff9f702` |
|---|---|---|
| Кодировка `UpdateRecovery` (5 пользовательских строк) | `git show 46d116a:…UpdateRecovery.cs` строки 63/71/78/85/91 — mojibake | строки переписаны корректным UTF-8 |
| R3.3: нет trusted-dir перед `msiexec` | `TrustedDirectory.Ensure` только в `UpdateDownload.cs:163` | `UpdateInstaller.cs:179` — `Ensure` перед handle |
| R3.6: маркер удаляется на раннем `0/3010/1603` | `UpdateInstaller.cs:265-268` (46d116a) — безусловный `Delete` | `:268` — `if (code is not 0 and not 3010 and not 1603) Delete` |
| R3.7: служба проверяется до попытки старта | `UpdateRecovery.cs` (46d116a) — `IsServiceRunning` до `TryStartService` | `:51` — `TryStartService` до outcome; `:66` — проверка после |

**Следствие:** MSI/MSP нельзя собирать из `46d116a`; нужен `ff9f702` (или cherry-pick этих
правок). `packages/MIGA-1.3.36-x64.msi` имеет mtime **16:51** — старше и `46d116a`, и `ff9f702`,
provenance **PENDING**, к нему применим F-29 (STRUCT-ONLY). Android-пакет
`packages/MIGA-1.3.19-qa.apk` (17:53, versionCode 26, cert `d35c82d7…`) соответствует `aef27c9`;
runtime всё равно PENDING.

**Что осталось в `ff9f702`:**
1. **R1.5 — PARTIAL:** `UpdateStateStore.WriteAtomic:425` — temp+move без read-back/сверки.
2. **R3.1 backup — PARTIAL:** `UpdateCoordinator.BackupConfiguration` использует старый аддитивный
   `HardenDirectory` (`UpdateCoordinator.cs:135,167-190`) — без owner/write-проверки и удаления
   наследованных ACE; R3.1 распространяется и на `backup`.
3. **R3.7 — PARTIAL:** порядок исправлен (`UpdateRecovery.cs:51` — старт до outcome), но
   `TryStartService` делает одну попытку с ожиданием 30 с (`:136`), без backoff/60 с и повторной
   проверки, как требует R3.7.
4. **C-13 — PARTIAL:** `UpdateWindow.InstallAsync` проверяет вторую сессию и `HasUnsavedChanges`
   (`:200,263-269`), но **не `HomeShowApply`**.
5. **P3:** mojibake-артефакты в комментариях `UpdateMarker.cs`/`UpdateStateStore.cs`.

**Тесты.** Windows: `updater --updater-only` — **23/23 PASS** (я запустил Debug-сборку
`InvitationTests.exe` 17:59:13, уже после `ff9f702`). Android: **281/0**, 32 suite, 82 update —
XML `17:40:44` после `aef27c9`; PASS. `tools` — 46/46; финальный манифест seq 23
(`0ebce71e…`) — CLI verify OK windows/msi, windows/msp, android.

## 12. Финальные кандидаты и итоговый вердикт (Windows `ff9f702`, Android `aef27c9`)

**Код.** `ff9f702` — HEAD; после него `d098161`/`a2ead7d` меняют только документы/provenance
(`git diff ff9f702..HEAD -- MIGA Agent/Updater MIGA Agent/Views miga_android/.../update` пуст).
P1-дефекты `46d116a` в `ff9f702` закрыты: encoding `UpdateRecovery`, R3.3 (`UpdateInstaller.cs:179`),
R3.6 (`:268`), R3.7-порядок (`UpdateRecovery.cs:51,66`). Остаются P2/P3: R1.5 read-back,
backup-ACL, R3.7 30 с без backoff, `HomeShowApply`, mojibake-комментарии. **Код: PASS (PASS-P2).**

**Пакеты.** MSI `dd98878a…` 82 432 325 B, `ProductVersion=1.3.36`, `ProductCode={9EEC1A5F…}`,
CA `UpdateSignal` 1397 / `Wait` 1398 / `Relaunch` 6601 (type 1/1/65); MSP `f5e5b113…` 9 703 424 B,
в манифесте `base_product_version=1.3.35`; APK `d5d3d70d…` 19 286 747 B, v26/`1.3.20-qa`, cert
`d35c82d7…`; манифест seq 23 `0ebce71e…` — CLI verify **OK windows/msi + windows/msp + android**;
HTTPS `/update/manifest.json` 200. Пакеты собраны из `ff9f702` (mtime 18:01/18:02).
**Пакеты: PASS по hash/provenance/identity**, но MSI — **STRUCT-ONLY** (Linux `miga_server`
1.3.0.8 + runtime 10.0.13; F-29), а применение MSP к 1.3.35 в рантайме **PENDING**.

**Сквозные.** FATAL: VM/AVD-логи от integration-tester ещё не получены. A1/A2 на v25→v26
(`evidence/android-packageinstaller/`) относятся к предыдущему APK; финальный `d5d3d70d…` на AVD
не устанавливался. **Сквозной статус: PENDING** — не PASS.

**Итог:**
- **Код merge — conditional GO:** `ff9f702`; принять/закрыть R1.5, backup-ACL, R3.7-30s,
  `HomeShowApply` (или записать как P2 с датой); код-блокеров нет.
- **Пакеты — условно PASS:** hashes/identity/verify сходятся; F-29 (STRUCT-ONLY) и MSP-runtime
  остаются release-условиями.
- **Public release — NO-GO:** F-29, MSP/1.3.35 runtime, финальный APK AVD 24→25/данные/VPN,
  Kaspersky/VPN; до получения VM/AVD-логов сквозной PASS невозможен.

## 13. Новые первичные доказательства (`c268597`, код `ff9f702`)

`c268597` меняет только `CODEX-HANDOFF-ROUND2.md`, `INTEGRATION-ROUND2.md` и evidence;
`git diff ff9f702..c268597 -- MIGA Agent miga_android` пуст — код тот же `ff9f702`.

**13.1. Full MSI, служба изначально Stopped.** `evidence/full-stopped.json`: exit **0**,
ARP **1.3.36** (`{9EEC1A5F…}`), app `8009EC09…`, client/service `EAF520CD…`, driver
`8DA08533…`, config `51963602…`; `service.Status=1` до и после (служба осталась Stopped).
`full-stopped.log` содержит `InstallExecute`/`RemoveExistingProducts`, но
`UpdateSignal`/`UpdateWaitForGui` **пропущены** (`condition is false` — harness без
`MIGA_WAIT_*`). Вывод: **full MSI реально установлен**, но это install-level доказательство,
а не app-driven CA/GUI/relaunch. Stopped-сервис — ожидаемо (был Stopped); автозапуск не
проверялся.

**13.2. Forced `1603`.** `evidence/fail1603.json`: exit **1603**, ARP остался **1.3.35**,
app `B67186FC…` и config без изменений, `service.Status=4` (Running) до/после. `fail1603.log`:
`UpdateSignal` вернул 1603 **до** `InstallValidate` (`MainEngineThread is returning 1603`).
Вывод: **fail-closed PASS** для раннего сбоя; это **не** доказательство отката уже
записанных файлов/середины транзакции (InstallExecute не начинался).

**13.3. MSP.** `evidence/msp-only.json`: exit **0**, ARP до/после **1.3.35**, service
Status 1; хэши app/config не изменились. `msp-only.log` — 317 КБ, exit 0. Вывод:
**MSP runtime FAIL**: патч не применился, exit 0 — no-op. В коде `MsiIdentity.cs:131`
вообще отклоняет MSP-identity; `UseMsp` по умолчанию `false` (`UpdateOptions.cs:71-72`);
`SelectArtifact` выбирает **один** артефакт, автоматического fallback MSP→full MSI нет.
Full MSI — поддерживаемый путь; MSP — только собран и проверен метаданными, **не установлен**.

**13.4. Android final APK.** `android-final-result.txt`: version **25**, final APK
`d5d3d70d…`; `PackageInstaller: INSTALL_FAILED_VERIFICATION_FAILURE / VerifyApps REJECT`
(`android-final-playprotect.log`). APK **собран/подписан/верифицирован**, но **не установлен**;
A1/A2 ранее — на предыдущем APK. Android runtime **BLOCKED/FAIL**, не PASS.

**13.5. Что реально установлено vs только собрано.**

| Компонент | Статус | Что реально |
|---|---|---|
| Full MSI 1.3.36 `DD988…` | **PASS (install)** | установлен на VM: ARP 1.3.36, app/client/driver/config совпали; служба Stopped; CA/GUI — PENDING |
| MSI `1603` | **PASS fail-closed / PARTIAL rollback** | exit 1603 до InstallExecute; 1.3.35, app/config/service сохранены |
| MSI `3010` | **PASS** (ранее) | установлен+reboot, хэши/ARP после reboot |
| MSP `F5E5…` | **FAIL (runtime)** | exit 0, но 1.3.35/файлы без изменений; не установлен; fallback в коде нет |
| APK `D5D3…` | **PASS build/sign/verify; FAIL install** | Play Protect REJECT, version 25; не установлен |
| Manifest seq23 `0EBC…` | **PASS verify** | windows/msi, windows/msp, android; HTTPS 200 |

**13.6. Последний verdict.**
- **Код:** PASS-P2 (`ff9f702`; `c268597` код не менял).
- **Windows full MSI:** **PASS installed** + 3010 PASS + 1603 fail-closed; **open:** app-driven
  full-stopped (CA/GUI/relaunch не покрыты), cancel `1602`/busy `1618` — BLOCKED.
- **MSP:** **FAIL/не выпускать**; default `UseMsp=false`; fallback только ручной.
- **Android final APK:** **BLOCKED на установке**; сборка/подпись — PASS, runtime — нет.
- **Merge:** **conditional GO** для кода и full-MSI Windows-пути; MSP исключить из релиза,
  Android final не считать принятым до установки/Play Protect.
- **Public release:** **NO-GO** (F-29 STRUCT-ONLY MSI, MSP no-op, Android final не устанавливается,
  cancel/1618/full GUI открыты).
