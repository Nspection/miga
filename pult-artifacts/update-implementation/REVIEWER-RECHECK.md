# REVIEWER-RECHECK — повторное ревью исправлений P0 (`update-mechanism-stage1`)

Дата: 2026-12-07, ~14:20 MSK. Роль: независимый ревьюер. Проверял **текущее рабочее дерево**
(не закоммичено), код/MSI/APK не менял; писал только в `pult-artifacts/update-implementation/`.
Установка на хост не выполнялась.

## 0. Что перепроверено запуском (не по отчётам)

| Проверка | Результат |
|---|---|
| `miga-update verify` combined-манифеста (`key-unify/site/manifest.json`, sha256 `68b05d16…`) для windows- и android-контекста с keyring `a1dff562…`, `--allowed-host localhost` | **OK windows/msi** и **OK android/apk**, sequence 8 (воспроизвёл сам) |
| `tools/update-manifest/check-trust.ps1` | **PASS**, exit 0 (`a1dff562…`/`14399553…` есть в обоих клиентах; `Build/update-dev-keys` нет) |
| tools-тесты | **46/46 PASS** (пересобрал и прогнал) |
| MSI `key-unify/site/MIGA-1.3.36-x64.msi` (COM) | `ProductVersion=1.3.36`, `ProductCode={0E1125FB…}`, `UpgradeCode={2654C1FC…}`; CA: `UpdateSignal` type 1 seq **1397**, `UpdateWaitForGui` type 1 seq **1398**, `UpdateRelaunch` type **65** seq **6601**; `InstallValidate=1400`, `InstallFinalize=6600` — размещение корректное |
| APK `key-unify/site/MIGA-1.3.19-qa.apk` | `versionCode 25`, `1.3.19-qa`, `minSdk 29`, подписант `d35c82d7…`, SHA-256 `4bf4d0eb…` = манифест |
| Windows GUI Debug (`Build/MIGA Agent/bin/Debug/net10.0-windows/MIGA.dll`, 14:10:03) | содержит `UpdateWindow`, `CloseForUpdate` — **UI-слой собран**; Release-DLL (13:35) устарела |
| `Build/updater-tests-output.txt` | `Updater core: 20 cases passed` (лог; **сам прогнать не смог** — см. §4) |
| `%USERPROFILE%\.miga\update-keys`, `Build/update-dev-keys` | отсутствуют |
| `git status` | `VerifyPackage.ps1` не изменён |

## 1. Статус по ID

| ID | Статус | Доказательство |
|---|---|---|
| **F-01** | **FIXED** | `UpdateOptions.cs:92-103` — `a1dff562…`/`14399553…`, совпадает с `UpdateTrust.kt:20-31`; `check-trust.ps1` PASS. |
| **F-02** | **PARTIAL** | Combined-манифест есть (windows+android, seq 8, `min_supported_code=23`), URL `/update/qa/manifest.json` в `UpdateOptions.cs:15` совпал с Android; CLI-verify OK. **Но:** `windows.app_sha256/service_sha256/windivert_sha256` = `000…0` (см. F-28), MSI не релизный 1.3.36 (F-29), два разных MSI (F-30). |
| **F-03** | **FIXED (с оговоркой)** | `Build/update-dev-keys` удалён, `%USERPROFILE%\.miga\update-keys` отсутствует, `check-trust` PASS. Оговорка — F-31: приватных половин вшитых ключей больше нет. |
| **F-04** | **FIXED** | Windows: `Verifier.Record` только в `VerifyDownloadedPackage` после hash+MSI identity (`UpdateCoordinator.cs:104-114`); Android: `stateStore.write` после hash/`ApkIdentityCheck` для сети (`UpdateCoordinator.kt:198-205`) и локального APK (`:317-325`). Повтор после `UPD_HASH` больше не блокируется. Остаток: sequence всё ещё списывается после скачивания, до установки — сбой `StopTunnel/Launch` в новом процессе уже не повторить (P2, не P0). |
| **F-05** | **PARTIAL** | Windows исправлен: `UPD_DOWNGRADE`/`UPD_PLATFORM` → `UpToDate` (`UpdateCoordinator.cs:73-79`), UI-ветка достижима. **Android не исправлен:** `UpdateVerifier.kt:152` по-прежнему бросает `DOWNGRADE`, а `UpdateSection.kt:76` показывает его как ошибку «Файл не подходит…»; «Обновлений нет» — только для `PLATFORM` (`:208`). |
| **F-06** | **OPEN (P1)** | `UpdateVerifier.kt:134` проверяет только `revoked_keys` текущего payload; `revocation_sequence` не используется; `UpdateStateStore.kt:40-61` хранит только sequence/key/hash. Windows: `UpdateVerifier.cs:95-98` — только `>0`; `UpdateStateStore.cs` не хранит revoked-список. Отзыв ключа по-прежнему не переживает перезапуск. |
| **F-07** | **OPEN (P1)** | `UpdateStateStore.cs:280-301` и `UpdateCoordinator.cs:154-…` только `AddAccessRule`; нет `SetOwner`/`RemoveAccessRule`/проверки owner; MSI не удерживается handle: `UpdateDownload.cs` закрывает файл, `InstalledRelease.cs:97` открывает с `FileShare.ReadWrite|Delete` (не удерживает), `UpdateInstaller.cs` передаёт путь в `msiexec` без handle. |
| **F-08** | **OPEN (P1)** | `UpdateStateStore.cs:63,266-275` по-прежнему бросает `UPD_IO` из конструктора; `App.xaml.cs:126` — `new UpdateCoordinator(...)` в DI; при недоступном `%ProgramData%` MIGA не стартует. |
| **F-09** | **OPEN (P1)** | `UpdateWindow.xaml.cs:236-255`: `try { Backup; previous = StopTunnel(); } catch { FinishInstallFailure; return; }` — при исключении после фактической остановки службы `RestoreTunnel(previous)` не вызывается; `UpdateInstaller.cs:40-46` останавливает `MigaClient` до `WinDivert`, `:82-85` бросает по таймауту. |
| **F-10** | **PARTIAL** | Размещение CA подтверждено в реальном MSI (1397/1398/6601; type 1/1/65) — это лучше, чем было. **Но** `VerifyPackage.ps1` не расширен (новые CA не проверяются), CA runtime в VM не прогнан, `HandshakeTimeout=30s` (`UpdateOptions.cs:47`) на 81 МБ не измерен. |
| **F-11** | **OPEN (P1)** | Стендовые URL в манифесте — `https://localhost:18443/...`, а `UpdateHttp.Validate`/Android `requireUpdateUrl` разрешают только `45.90.16.221:443`; тестового seam нет. CLI-verify — не клиент; сетевой путь клиентов по-прежнему не проверен. |
| **F-12** | **OPEN (P2)** | `UpdateCoordinator.kt:105` — `marker.clear()` на `Succeeded`; `:402-404` — `STAGE_COMMITTED` без смены версии ничего не делает. |
| **F-13** | **FIXED** | Debug-сборка 14:10:03 содержит `UpdateWindow`/`CloseForUpdate`; `Build/updater-tests-output.txt` — 20 cases. Release-DLL 13:35 устарела, но факт сборки UI есть. |

## 2. Новые находки (введены исправлениями/обнаружены при перепроверке)

### F-28. P0. В манифесте post-install хэши нулевые; издатель не умеет их заполнять — успешное обновление Windows всегда показывается как «файлы не совпадают»
**Где.** `pult-artifacts/update-implementation/key-unify/site/payload.json` — `windows.app_sha256`,
`service_sha256`, `windivert_sha256` = `000…0`; `tools/update-publish/publish.ps1:2-14` — параметров
для этих хэшей нет, `payload.example.json:19-22` — нули; `UpdateInstaller.cs:148-150` копирует их в
маркер; `UpdateRecovery.cs:40-42,62-66` — `marker.AppSha256 is not { Length: > 0 }` истинно только
для пустой строки, нули — длина 64, поэтому `appMatches=false`; ветка `versionMatches && !appMatches`
→ `RebootRequired` + `UpdateTexts.FilesMismatch`.
**Почему плохо.** После любого *успешного* обновления новая версия видит расхождение хэшей и пишет
«Файлы обновления не совпадают. Завершите перезагрузку или повторите установку»; W1 («MIGA
обновлена») недостижим, пока манифест содержит нули. Это не косметика: текст подталкивает к
повторной установке/перезагрузке.
**Что сделать.** Либо `publish.ps1` считает/принимает `app/service/windivert` SHA-256 из payload
MSI (или из распакованных файлов) и падает на нулях, либо `UpdateRecovery` трактует `000…0`/
отсутствие как «не проверять» (но ARCH-A §7 требует сверку — предпочтителен первый вариант).
Затем — реальный W1 на VM.

### F-29. P1. MSI «1.3.36» собран с upstream-сервером 1.3.0 и рантаймом 10.0.13 — это не релизный 1.3.36
**Где.** `DEVELOPER-WINDOWS.md:233-242` (прямо: ELF из пакета 1.3.0, `miga_server` 15 144 512
байт, «Такой MSI не является релизным 1.3.36»), `:255-260` (флаги `-ServerBinary
Build\msi-deps\miga_server -DotNetRuntimeVersion 10.0.13`).
**Почему плохо.** Манифест объявляет `windows.product_version=1.3.36`, и после установки этот MSI
заменит `miga_server`/рантайм на старые; как «доказательство W1» он невалиден. Для структурной
проверки CA допустимо, но в матрицу приёмки нельзя записывать PASS.
**Что сделать.** Собрать релизный MSI (сервер 1.3.36 + рантайм 10.0.14) или явно маркировать
текущий как STRUCT-ONLY в `FINAL-REPORT`/матрице.

### F-30. P2. Два разных MSI 1.3.36 и два APK: манифест описывает не тот файл, что в отчётах
**Где.** `Build/update-msi/MIGA-1.3.36-x64.msi` — SHA-256 `05eec247…` (так в
`DEVELOPER-WINDOWS.md:253-254`); `key-unify/site/MIGA-1.3.36-x64.msi` — `6f9dcec6…` (так в
манифесте/`SHA256SUMS.txt`), размеры равны. APK: `Build/update-stage1/…` — `2c6adda0…`
(`DEVELOPER-ANDROID.md:208`), `key-unify/site/…` — `4bf4d0eb…` (манифест).
**Почему плохо.** MSI не детерминирован; для релиза «хэш в манифесте» обязан совпадать с
единственным артефактом, который публикуется и передаётся. Сейчас provenance разъезжается.
**Что сделать.** Публиковать ровно тот файл, который хэшируется; фиксировать SHA-256 в отчёте
после подписи; для MSI — один прогон, без пересборки после публикации.

### F-31. P1 (release). Приватных половин вшитых ключей нет в известных местах — канал нечем подписать
**Где.** `check-trust.ps1` PASS; `%USERPROFILE%\.miga\update-keys` — нет; `Build/update-dev-keys` —
нет; `key-unify/keyring.json` — только публичный SPKI `a1dff562…`; манифест подписан до удаления.
**Почему плохо.** Клиенты доверяют только `a1dff562…`/`14399553…`; если офлайн-копии нет, нельзя
выпустить ни исправленный манифест (F-28), ни отзыв, ни следующий APK. Текущий манифест живёт до
`2027-01-06`, но канал не поддерживается. Наличие бэкапа я проверить не могу (вне репозитория).
**Что сделать.** Подтвердить офлайн-копию пары или до любых сборок/раздачи сгенерировать новые
офлайн-ключи, обновить пины в обоих клиентах и зафиксировать бэкап; добавить в `check-trust`
проверку «приватный ключ доступен в офлайн-хранилище» (вне repo).

### F-32. P3. `check-trust.ps1` проверяет имена файлов, а не содержимое
**Где.** `tools/update-manifest/check-trust.ps1:8-10` — ищет только `*.pk8`/`*.key.json` и
`Build/update-dev-keys`; приватный ключ в `*.json`/`*.bin` с другим именем пройдёт.
**Что сделать.** Искать `private_key_pkcs8`/`BEGIN PRIVATE KEY` по содержимому в `tools/`,
`pult-artifacts/`, `Build/` (вне git) и падать при находке.

## 3. Остаточные P2 (не блокируют recheck, но открыты)

F-14 (`ReleaseVersion` не пишется MSI), F-15 (`HomeShowApply` не проверяется), F-16
(`UpdateRelaunch` сообщает error после успеха), F-17 (ошибки маркера проглатываются), F-18 (нет
`Date`-сверки), F-19 (BAL в receiver), F-20 (баннер перезагрузки один раз), F-21 (`tunnel_active`
= служба), F-22 (нет restore из backup), F-23–F-27 — без изменений (см. `REVIEWER.md`).

## 4. Что нельзя проверить (BLOCKED, как и раньше)

1. CA runtime в VM (`Test-UpdateCA.ps1` требует VM; результат не приложен) и W1–W10 на реальном
   MSI; `3010/1602/1618` на новом CA.
2. Время `UpdateSignal` на 81 МБ (30 с) — не измерено.
3. Мой прогон `InvitationTests.exe` снова оборван на `ConfigMigrationTests` (`File.Replace`,
   ACL среды) — updater-тесты независимо не воспроизведены; принимаю лог
   `Build/updater-tests-output.txt` как свидетельство, но не как свой прогон.
4. Android runtime: системный диалог, возврат из настроек, смерть процесса, VPN, установка
   24→25 — не запускались (нет устройства/AVD); сетевой путь — F-11.
5. MSP: `.wixpdb` 1.3.35 нет — BLOCKED (подтверждаю).

## 5. Новый вердикт

**Условный no-go: 1 P0 (F-28) + 7 P1 (F-05 Android, F-06, F-07, F-08, F-09, F-11, F-31).**
Прогресс существенный: F-01, F-03, F-04, F-13 закрыты; F-02 (combined-манифест, единый URL,
`min_supported_code=23`), F-05 (Windows), F-10 (размещение CA) — частично. Но Windows-путь «успех»
по-прежнему не может быть показан из-за нулевых post-install хэшей; Android-путь «обновлений нет»,
отзыв ключей и устойчивость запуска при недоступном `%ProgramData%` не исправлены; F-07/F-09 —
те же дыры в привилегированном пути; F-11 — сетевой путь клиентов не проверяем на стенде.

**Минимум для go на Stage 1 (прототип, без публикации):**
1. F-28 — заполнить/проверить хэши в `publish.ps1`; тест `UpdateRecovery` с реальными хэшами.
2. F-31 — офлайн-ключи + бэкап + пины (или письменное решение, что сборка не раздаётся).
3. F-06 — персист revoked-ключей; `revocation_sequence` на Android.
4. F-09 — restore в `finally`/на любом отказе; тест «StopTunnel бросил после остановки службы».
5. F-08 — ленивая инициализация updater-состояния, приложение не падает без `%ProgramData%`.
6. F-07 — owner/DACL-check + удержание handle (или явное принятие риска для Stage 1).
7. F-05 Android — DOWNGRADE → «обновлений нет».
8. Прогнать CA runtime в VM и W1/W5/W9 на реальном (не STRUCT-ONLY) MSI; приложить логи.

После этого — `REVIEWER-RECHECK-2.md` по тем же ID; повторять до закрытия P0/P1.
