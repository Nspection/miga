# REVIEWER — независимое ревью Stage 1 (`update-mechanism-stage1`)

Дата: 2026-12-07. Ветка: `update-mechanism-stage1`, HEAD `d7d9c05`, изменения в рабочем дереве
(не закоммичены). Роль: независимый ревьюер. **Код, MSI, APK, сайт и `.git` я не менял**; все
созданные файлы — только под `pult-artifacts/update-implementation/` (`REVIEWER.md`,
`_review-*`). Установка на хост не выполнялась.

## 0. Что проверено и чем

Документы: `BRIEF.md`, `ARCH-A-SECURITY.md`, `ARCH-B-PRODUCT.md`, `DESIGNER-UX.md`,
`DEVELOPER-TOOLS.md`, `DEVELOPER-ANDROID.md`, `FINAL-REPORT.md`.

Код: `MIGA Agent/Updater/*` (13 файлов, ~2 100 строк), `MIGA Agent/Views/Update*`,
`MIGA Agent/MainWindow.Updates.cs`, `MIGA Agent/App.xaml.cs`, `MigaInstaller.Wix/UpdateCA.cpp`,
`Package.wxs`, `miga_android/.../update/*` (11 файлов), `AndroidManifest.xml`,
`build.gradle.kts`, `tools/update-manifest/**`, `tools/update-publish/**`,
`tools/update-android/UpdateTool.java`.

Запуски/измерения (в этой сессии, не по отчётам):

| Что | Результат | Доказательство |
|---|---|---|
| `dotnet build tools/update-manifest/tests` + прогон | **46/46 PASS**, 0 предупреждений | `all 46 tests passed`, exit 0 |
| Android unit-тесты | **260 тестов, 0 падений; 61 в `update`** | разобраны 31 XML в `Build/.work/update-stage1/app/test-results/testDebugUnitTest/` |
| APK `Build/update-stage1/MIGA-1.3.19-qa.apk` | `versionCode 25`, `1.3.19-qa`, `minSdk 29`, `REQUEST_INSTALL_PACKAGES`, `debuggable` нет; подписант `d35c82d7…` (Android Debug), схемы: **v2 нет, v3 да** | `aapt2 dump badging`, `apksigner verify --print-certs/--verbose`, SHA-256 `2c6adda0…` |
| MSI 1.3.35, таблица Property | 14 свойств; `ProductName=M.I.G.A.`, `ProductVersion=1.3.35`, `ProductCode={CCED2678…}`, **`UpgradeCode={2654C1FC…}` присутствует**; max длина 121 | COM `WindowsInstaller.Installer`, `SELECT Property,Value` |
| Стендовый манифест `Build/update-stage1/manifest-1.3.19-qa.json` | `miga-update inspect` → **`UPD_SCHEMA android.min_supported_code must be positive`** | вывод CLI |
| `.NET HttpClient` с `MaxResponseContentBufferSize=96 КиБ` и `ResponseHeadersRead` на 1 МиБ | **OK, 1 048 576 байт** (лимит не мешает загрузке MSI) | локальный HTTP-стенд + net10.0-проба |
| Сверка `StartTime` .NET с native creation FILETIME (CA-защита от PID reuse) | **равны** (`134411143556532168`) | P/Invoke `GetProcessTimes` |
| Сборка Windows-тестов (линкует все `Updater/*.cs`) | компилируется; `InvitationTests.exe` 13:59:56 | strings DLL: `UpdateVerifier`, `MsiIdentity`, `UpdateCoordinator` |
| Прогон `InvitationTests.exe` | **оборван** до updater-тестов: ACL-ошибка в `ConfigMigrationTests` (среда), updater-тесты не выполнены | лог `_review-windows-tests.log` |
| Сборка GUI/Android в моей сессии | **BLOCKED**: ACL на `Build/.work` (sandbox), `gradlew` пишет в `Build/.work` | логи `_review-*` |

Главный вывод по процессу: **Windows GUI последний раз собирался в 13:35:32, а
`UpdateWindow.xaml.cs` (13:35:39), `MainWindow.Updates.cs` (13:35:51), `UpdateOptions.cs` и
`UpdateRecovery.cs` (13:41) появились позже** — UI-слой в текущем виде ни разу не компилировался
(см. F-13). CA собран (13:42), но MSI с ним ещё не собран.

Во время ревью в дереве появились артефакты параллельной работы: `MigaInstaller.Wix/patch/`
(pilot MSP, 14:00-14:03) и `MigaInstaller.Wix/tests/UpdateCA/` (харнесс CA). Харнесс я
прочитал по исходникам (F-10), MSP-пилот **не ревьюировал** — он появился после начала проверки
и в отчёты не входит.

## 1. Вердикт

**No-go для merge/релиза в текущем состоянии: 4 P0.** Архитектура в целом реализована
последовательно (fail-closed порядок проверок, canonical/DER, подпись до схемы, session+Marker,
CA с ожиданием процесса и валидацией пути перезапуска), но канал «один манифест на две
платформы» в коде не сходится, а повтор после сбоя загрузки заблокирован. После исправления
P0 и повторного прогона P1-пунктов — условный go.

## 2. P0 — блокируют приёмку

### F-01. P0. Разные ключи под одним `key_id`: один манифест не может провериться на обеих платформах
**Где.** `MIGA Agent/Updater/UpdateOptions.cs:59,84-106` (встроенный keyring: `miga-upd-2026a`
SPKI `…oT48Grjq…`, SHA-256 `c9ed5b94…`; `…b` — `76978803…`);
`miga_android/.../update/UpdateTrust.kt:20-31` (тот же `key_id`, но SPKI `…PoU4zmtt…`,
SHA-256 `a1dff562…`; `…b` — `14399553…`); `Build/update-dev-keys/keyring.json` совпадает с
**Windows**-пинами.
**Доказательство.** Публичные ключи под одинаковым `key_id` различаются; подпись, сделанная
ключом Android (`Build/update-stage1/payload…`, `key_id=miga-upd-2026a`), для Windows-клиента
даст `UPD_SIG_INVALID` (ключ с тем же id, но другим SPKI). Отчёт Android (§4) фиксирует свои
пины, отчёт Windows — встроенный keyring; нигде нет требования «один keypair на обе платформы».
**Почему плохо.** По ARCH-A §2 один конверт содержит и `windows`, и `android`. Сейчас любой
подписанный конверт примет максимум одна платформа; вторая отклонит его как подделку
(«Подлинность не подтверждена»). Это не конфигурационная мелочь, а разрыв якоря доверия.
**Что сделать.** Один офлайн-keypair `miga-upd-2026a` (+ `…b`) и одинаковые SPKI на Windows и
Android; либо явно разделить манифесты по платформам с разными `key_id` и переписать ARCH-A.
Добавить CI-проверку: SPKI(Windows) == SPKI(Android) для каждого `key_id`.

### F-02. P0. Пайплайн публикации не производит манифест, который примут оба клиента
**Где.** `tools/update-publish/payload.example.json:6,34` (`key_id: stage1-local-2026a`,
`min_supported_code: 23`), `publish.ps1:73` (подпись одним ключом из `-KeyFile`);
`tools/update-android/UpdateTool.java:122` (`min-supported-code` по умолчанию **0**);
`tools/update-manifest/.../Payload.cs:229` (`min_supported_code` обязан быть ≥ 1);
`UpdateManifest.kt:185` (Android допускает 0).
**Доказательство.** Стендовый payload содержит `"min_supported_code":0`, и `miga-update inspect`
падает с `UPD_SCHEMA android.min_supported_code must be positive`. Windows-клиент использует
тот же `PayloadCodec`, значит такой манифест он отвергнет **до** проверки платформы. Android
принимает 0. То есть `UpdateTool.java` (единственный инструмент, которым подписан стендовый
Android-манифест) не умеет выпускать `windows`-блок, а `publish.ps1` подписывает тестовым
ключом, которого нет в пинах клиентов.
**Почему плохо.** Нет ни одного documented-способа выпустить комбинированный манифест, который
пройдёт и Windows, и Android; первый же реальный релиз упрётся в это. Дополнительно
`UpdateOptions.cs:15` (`/update/manifest.json`, без канала) и `UpdateManifest.kt:276`
(`/update/qa/manifest.json`) задают разные схемы URL: Windows не сможет выбрать qa/stable.
**Что сделать.** Один издатель (перенести `publish-site`/`publish.ps1` в репозиторий) с
`windows`+`android`, один keypair, единая схема `/update/<channel>/manifest.json`; контрактные
тесты «сгенерированный манифест проходит .NET- и Kotlin-верификатор» на общих векторах.

### F-03. P0 (release blocker). В Windows-клиент вшит dev-ключ, приватная половина лежит на диске
**Где.** `UpdateOptions.cs:58-106` (`TrustKeyringJson` с `miga-upd-2026a/b` по умолчанию),
`Build/update-dev-keys/miga-upd-2026a.key.json:5` (`private_key_pkcs8`, 531 байт),
`Build/update-dev-keys/miga-upd-2026b.key.json`.
**Доказательство.** Файл приватного ключа существует и соответствует вшитому SPKI
(`spki_sha256 c9ed5b94…`). `Build/` в `.gitignore:364`, но попадает в handoff/на машину сборки.
**Почему плохо.** Любая сборка из этого дерева принимает манифесты, подписанные ключом, который
лежит рядом в открытом виде; «офлайн-ключ» из ARCH-A §5 не выполнен. Компрометация каталога
`Build` = код с правами администратора у всех.
**Что сделать.** Гейт сборки: релизная сборка падает, если в keyring `key_id` совпадает с
dev-набором или если SPKI совпадает с `Build/update-dev-keys`; production-ключи генерировать
офлайн, в артефакт попадают только SPKI; в handoff — чек-лист «dev-ключи не вшиты».

### F-04. P0. `sequence` записывается до скачивания: любой сбой делает манифест «одноразовым»
**Где.** `UpdateCoordinator.cs:69` (`Verifier.Record(candidate)` сразу после проверки),
`UpdateVerifier.cs:75-78` (`sequence <= saved → UPD_SEQUENCE`); Android:
`UpdateCoordinator.kt:138,280` (`stateStore.write` до загрузки), `UpdateVerifier.kt:55`.
**Доказательство.** В CLI `SequenceStore` пишется только после проверки артефакта
(`Verify.cs:132-134`), а клиенты пишут раньше. Сценарий: обрыв загрузки 81 МБ / `UPD_HASH` /
нехватка места → состояние уже `sequence=1`; повторный `check()` того же манифеста даёт
`UPD_SEQUENCE`, пользователь видит «Данные об обновлении устарели» (Windows) или «Файл
повреждён или устарел» (Android, `UpdateSection.kt:70-74`) и не может повторить до следующей
публикации.
**Почему плохо.** W9/A5 («обрыв/неверный hash → повторить») не выполняется; на плохой связи
обновление становится недоступным навсегда для этой версии манифеста. Это же ломает
«Повторить» в UI (`UpdateCoordinator.kt:255-257` → `check()` → sequence error).
**Что сделать.** Разделить «проверено» и «принято»: писать `sequence` после успешной загрузки и
проверки артефакта (как CLI), либо хранить `last_manifest_sha256` и разрешать повтор того же
манифеста при совпадении байтов; добавить тест «после `UPD_HASH` повтор того же манифеста
проходит».

## 3. P1 — исправить до публичного канала/приёмки

### F-05. P1. Штатное «обновлений нет» показывается как ошибка
**Где.** `UpdateVerifier.cs:117-119` (установленная версия ≥ манифеста → `UPD_DOWNGRADE`),
`UpdateTexts.cs:157,166` (`UPD_DOWNGRADE` → «Для этой версии MIGA нет подходящего пакета…»),
`UpdateCoordinator.cs:62-89` (возвращает только `UpdateAvailable`/`Failed`, `UpToDate` —
мёртвый код), `UpdateWindow.xaml.cs:52-67` (ветка `UpToDate` недостижима). Android:
`UpdateVerifier.kt:151-153`, `UpdateSection.kt:76-78` (DOWNGRADE → «Файл не подходит…»).
**Почему плохо.** Самый частый сценарий — «нажал „Проверить“, обновления нет» — показывает
пользователю ошибку с советом «установите полный пакет с сайта» и кнопку «Повторить». Это
подрывает доверие к кнопке и маскирует реальные ошибки.
**Что сделать.** Трактовка «манифест не новее установленного» и «нет блока платформы» —
`UpToDate`/`NoUpdate` (текст `UpdateTexts.UpToDate`), а не `Failed`; тест на оба состояния.

### F-06. P1. Отзыв ключа не переживает перезапуск; Android вообще не проверяет `revocation_sequence`
**Где.** `UpdateVerifier.kt:133-146` (проверяются только `revoked`/`revoked_keys` текущего
манифеста; `revocation_sequence` из payload не используется), `UpdateStateStore.kt:40-61`
(хранится только sequence/key_id/hash), `UpdateVerifier.cs:95-98` (проверка только при `>0`),
`UpdateStateStore.cs:17-22,102-114` (revoked-список не хранится).
**Почему плохо.** Владелец украденного ключа A подписывает новый манифест без `revoked_keys` и с
любым `revocation_sequence` — оба клиента его примут: отзыв действует только на текущий
документ. ARCH-A §5 («отозванный ключ не может подписывать новые манифесты») не выполняется.
**Что сделать.** Хранить объединение `revoked_keys` + максимальный `revocation_sequence`;
принимать манифест, только если он содержит все ранее отозванные ключи; на Android добавить
ту же проверку; тест «после отзыва ключа A манифест, подписанный A без списка, отвергнут».

### F-07. P1. `%ProgramData%\MIGA` защищается только добавлением ACE; файл MSI не удерживается
**Где.** `UpdateStateStore.cs:280-301` и `UpdateCoordinator.cs:143-164`
(`AddAccessRule` только добавляет SYSTEM/Administrators/Users; существующий owner/ACE не
удаляется и не проверяется), `UpdateInstaller.cs:120-186` (между хэшем и `msiexec` нет
открытого handle), `Clone`-путь: `UpdateDownload.cs:161-166`.
**Доказательство.** `icacls C:\ProgramData` (проверено): `BUILTIN\Users:(CI)(WD,AD,WEA,WA)` +
`CREATOR OWNER:(OI)(CI)(IO)(F)` — любой пользователь может заранее создать `MIGA` и владеть
ею; `AddAccessRule` его FullControl не отнимет.
**Почему плохо.** На общем ПК пользователь, заранее создавший каталог, сохраняет запись в
`updates`, может подменить `MIGA.msi` между проверкой SHA-256 и `msiexec /i` (или подложить
reparse). Приложение запускает MSI с правами администратора — локальное повышение прав.
**Что сделать.** Создавать/валидировать `MIGA`, `updates`, `backup` с явным DACL, проверять
owner = Administrators/SYSTEM и отсутствие reparse на каждом уровне; открывать MSI с
`FILE_SHARE_READ` и держать handle от хэша до старта `msiexec`, хэшировать из handle.

### F-08. P1. Ошибка создания каталога состояния валит запуск всего приложения
**Где.** `UpdateStateStore.cs:266-278` (`EnsureDirectory` бросает `UPD_IO`),
`UpdateCoordinator.cs:37-48` (конструктор создаёт store), `App.xaml.cs:126`
(`AddSingleton(_ => new UpdateCoordinator(...))`), `MainWindow` требует его в конструкторе.
**Почему плохо.** Если `%ProgramData%\MIGA\updates` недоступен (ACL/диск/политика), DI не
создаёт `MainWindow` — MIGA не запускается вообще, хотя проблема касается только обновлений.
**Что сделать.** Ленивая инициализация updater-состояния; при ошибке — «обновления недоступны»
в UI, приложение работает; тест с недоступным каталогом.

### F-09. P1. Частичная остановка службы/драйвера оставляет туннель выключенным
**Где.** `UpdateInstaller.cs:40-46` (сначала `MigaClient`, затем `WinDivert`),
`:82-85` (`TimeoutException` всегда бросает `UPD_SERVICE`), `UpdateWindow.xaml.cs:236-255`
(catch вызывает `FinishInstallFailure` и `return`, **без** `RestoreTunnel`).
**Почему плохо.** Если сервис остановился, а `sc stop WinDivert` завис/бросил, пользователь
получает ошибку, закрытое окно обновления и остановленный туннель; восстановление — только
вручную. Аналогично при исключении между `StopTunnel` и `Launch`.
**Что сделать.** `try/finally` вокруг `StopTunnel`: при любом выходе без handshake —
`RestoreTunnel(previous)`; отдельный текст «туннель остановлен, включаем обратно».

### F-10. P1. CA не прогнан в рантайме; 30 с на handshake не измерены на 81 МБ; тест-пакет ставит relaunch иначе, чем продукт
**Где.** `UpdateOptions.cs:47` (`HandshakeTimeout=30s`), `UpdateInstaller.cs:190-217`
(по таймауту kill msiexec), `Package.wxs:17-19,33-38` (новые CA),
`MigaInstaller.Wix/UpdateCA.cpp:161-239`; `MigaInstaller.Wix/tests/VerifyPackage.ps1` — **не
изменён** (`git status` чист), новых CA не проверяет (`:205-225` знает только 4 старых).
**Доказательство.** `UpdateCA.dll` собран 13:42, тестовый per-user MSI — 13:48
(`MigaInstaller.Wix/tests/UpdateCA/out/MIGA-UpdateCA-Test.msi`), но `update-ca-result.json`
нет: харнесс `Test-UpdateCA.ps1:13` намеренно отказывается работать на хосте, а в VM не
запускался. **Харнесс ставит `UpdateRelaunch` `Before="InstallFinalize"`
(`tests/UpdateCA/README.md:57-64`), а `Package.wxs:38` — `After="InstallFinalize"`**; сам
README признаёт, что продуктовая последовательность опирается на Stage 0 S3 и требует
ре-подтверждения на реальном 1.3.36 в elevated VM. Продуктового MSI с этими CA нет (в `Build/`
нет `MIGA-1.3.36*.msi`). Время `UpdateSignal` (до `InstallValidate`, после costing/кэширования
81 МБ) не измерено; при выходе за 30 с приложение убьёт msiexec и покажет «Windows занята
другой установкой» — неверный диагноз.
**Почему плохо.** W1/W2 держатся на непроверенном таймауте и непроверенном размещении relaunch;
`VerifyPackage` не поймает, если CA окажется после `InstallValidate` или с неверным `Return`.
**Что сделать.** Прогнать харнесс в disposable VM (обе ветки), затем собрать MSI 1.3.36 с CA и
прогнать S1/S3/S6 на реальном пакете; замерить время до `UpdateSignal`; поднять таймаут (≥120 с)
или показывать «проверяем пакет»; расширить `VerifyPackage.ps1`: порядок
`UpdateSignal`→`UpdateWaitForGui`→`InstallValidate`, `Return=check` для wait, `ignore` для
relaunch, отсутствие relaunch при `MIGA_RELAUNCH≠1`.

### F-11. P1. Сетевой путь Android нельзя направить на стенд: хост/порт зашиты
**Где.** `UpdateManifest.kt:275-277` (`ALLOWED_HOSTS = {"45.90.16.221"}`, `MANIFEST_URL`
фиксирован), `UpdateNetwork.kt:26-33` (порт только 443), `UpdateCoordinator.kt:73`
(`manifestUrl` — параметр, но allowlist всё равно прод-овый).
**Почему плохо.** Стенд (`tools/update-publish/README.md:38-44`) работает на
`localhost:18443`/`10.0.2.2:18443`; Android-клиент отклонит и хост, и порт. Отчёт (§9) честно
пишет «HTTPS-загрузка BLOCKED»; фактически проверен только local-file путь, а не сетевой код
(`open()`, редиректы, таймауты, allowlist). Windows-клиент тоже нельзя навести на стенд из UI
(в `App.xaml.cs:126` — `CreateDefault()`), тесты используют `UpdateOptions` напрямую.
**Что сделать.** Тестовый seam (`-PmigaUpdateStandHost`/BuildConfig или debug-only override
host/port) для стенда; прогон `check()` с реальным HTTPS и отказом редиректа; либо явно
зафиксировать в отчёте, что сетевой путь не проверен.

### F-12. P1. Android: успех/отмена могут потерять баннер «туннель был отключён»
**Где.** `UpdateCoordinator.kt:95-106` (на `Succeeded` — `marker.clear()`),
`:399-403` (`STAGE_COMMITTED`, если версия не изменилась — `else -> Unit`, маркер остаётся,
туннель не восстанавливается), `UpdateInstaller.kt:65-74` (маркер `commit()`).
**Почему плохо.** При успехе система убивает процесс; если `STATUS_SUCCESS` успел прийти,
маркер очищается и при следующем старте нет ни баннера, ни `vpn_was_active` — пользователь не
узнаёт, что туннель выключен (ARCH-B §3.8, A-T22). Если колбэк не пришёл, `committed` без
смены версии не разрешается: ни ошибки, ни восстановления VPN.
**Что сделать.** Не очищать маркер в обработчике успеха до следующего старта (или писать
`stage=succeeded` и очищать после показа баннера); для `committed` без смены версии —
явный failed + `restoreTunnel()`; тест на «процесс убит после commit».

### F-13. P1. UI-слой Windows ни разу не собирался в текущем виде
**Где.** `Build/MIGA Agent/bin/Release/net10.0-windows/MIGA.dll` — 13:35:32;
`UpdateWindow.xaml.cs` — 13:35:39, `MainWindow.Updates.cs` — 13:35:51,
`UpdateOptions.cs`/`UpdateRecovery.cs` — 13:41. `InvitationTests` (13:59) линкует только
`Updater/*.cs`, не `Views/*`/`MainWindow.Updates.cs`.
**Почему плохо.** Ошибка компиляции/несовпадение `x:Name` в UI всплывёт только у следующего
сборщика; ручная сверка имён XAML (16 имён) и сигнатур `UpdateDialog.Confirm/Info` прошла, но
это не заменяет сборку. Сборка GUI в моей сессии **BLOCKED** ACL-ом на `Build/.work` (не код).
**Что сделать.** Собрать GUI из текущего дерева (Release, `dotnet build`), приложить лог;
добавить UI-смоук (открытие окна, `CloseForUpdate`).

## 4. P2 — до публичного канала

- **F-14. MSI не пишет `HKLM\SOFTWARE\MIGA\Client\ReleaseVersion`.** `InstalledRelease.cs:25-27`
  читает ключ, но в `Package.wxs` (diff) нет Registry-компонента; ARCH-B §5/D9 требует запись.
  Сейчас версия всегда из ARP — работает, но заявленный источник истины мёртв. Добавить
  компонент и проверку в `VerifyPackage.ps1`.
- **F-15. Нет проверки `HomeShowApply`.** `UpdateWindow.xaml.cs:200-215` проверяет только
  `HasUnsavedChanges`; ARCH-B §2.2(3) требует и неприменённые изменения. Принудительный выход
  (`CloseForUpdate`) не спросит — черновик останется, но пользователь не предупреждён.
- **F-16. `UpdateRelaunch` после `InstallFinalize` с `Return="ignore"` показывает диалог ошибки
  при сбое.** `UpdateCA.cpp:68-80` (`INSTALLMESSAGE_ERROR`) + `Package.wxs:19`; при пустом
  `INSTALLFOLDER` (`:231-233`) GUI не вернётся, а установка «успешна». Логировать без
  error-диалога; путь по умолчанию выводить из `INSTALLFOLDER`.
- **F-17. Ошибки записи маркера проглатываются.** `UpdateMarker.cs:59-73,75-86` —
  `catch`+log; при недоступном `%ProgramData%` теряется и баннер, и восстановление. Считать
  запись маркера обязательной перед `msiexec` (fail-closed).
- **F-18. Нет сверки часов с `Date` TLS-ответа** (ARCH-A §9). `UpdateDownload.cs:100-125`,
  `UpdateNetwork.kt:35-48` — только локальные часы. Не безопасность (sequence/signature), но
  ложные `UPD_NOT_YET`/`UPD_EXPIRED` при сбитых часах.
- **F-19. Android: запуск системного диалога из `BroadcastReceiver`.** `UpdateInstaller.kt:169-181`
  — `startActivity` из receiver; при фоновом приложении (Android 10+ BAL) диалог может не
  открыться, статус останется `WAITING_USER`. Добавить fallback: уведомление/повторный вход.
- **F-20. `RebootRequired` показывается один раз.** `UpdateRecovery.cs:26-31` — после
  `ReportedAt` маркер игнорируется; ARCH-B §2.3 ждёт «напоминание, пока перезагрузка не
  выполнена». Показывать при каждом старте, пока `PendingReboot()`/драйвер не совпал.
- **F-21. `was_tunnel_active` = «служба запущена».** `UpdateWindow.xaml.cs:258` передаёт
  `previous.ClientRunning` вторым аргументом; текст «Туннель был отключён» появится, даже если
  туннель не был подключён (служба просто работала). Различать `ClientRunning` и активную сессию.
- **F-22. Нет пути восстановления из backup в UI.** `UpdateCoordinator.cs:106-124` копирует
  `config.json`, но ни `UpdateRecovery`, ни окно не предлагают «Вернуть настройки?» (ARCH-B
  §2.2(5)); остаётся ручное копирование.

## 5. P3 — гигиена

- **F-23.** `UpdateStateStore.cs:117-131` (`ReadJson` берёт `Channels.Values.FirstOrDefault()`)
  игнорирует запрошенный канал; при появлении stable/qa в одном файле состояние перепутается.
- **F-24.** `publish.ps1:73`/CLI `Sign` создают одну подпись; ротация с перекрытием (ARCH-A §5)
  требует dual-signing — в пайплайне не поддержано.
- **F-25.** `tools/update-publish/README.md:42-44` обещает `/update/manifest.json`, а `serve.py`
  отдаёт `--root` напрямую; `serve.py` не выставляет `no-store`/`Content-Type` (стенд, не прод).
- **F-26.** Мёртвые тексты/код: `UpdateCheckStatus.UpToDate` не возвращается,
  `UpdateTexts.GuiTimeout` не используется (таймаут выдаётся как «Windows занята»).
- **F-27.** APK подписан **v3-only** (v2 отсутствует), тогда как опубликованный 1.3.18-qa — v2;
  для minSdk 29 это работает, но схема подписи сменилась без объяснения в отчёте — зафиксировать
  команду подписи и проверить установку 24→25 на устройстве.

## 6. Что нельзя проверить (BLOCKED) — не считать PASS

1. **CA в реальном MSI:** MSI 1.3.36 с `UpdateCA.dll` не собран; харнесс
   `tests/UpdateCA` собран, но в VM не запускался (результата нет), и он ставит relaunch
   `Before=InstallFinalize` вместо продуктового `After=InstallFinalize`. Не проверены
   `UpdateSignal`/`UpdateWaitForGui`/`UpdateRelaunch` в транзакции, `3010`/`1603`/`1618` с
   новым кодом, session/desktop перезапуска.
2. **Время handshake на реальном 81 МБ MSI** (Defender, HDD, costing) — не измерено.
3. **UI Windows:** сборка/запуск окна, `CloseForUpdate`, диалоги — не собрано (ACL среды).
4. **Windows updater-тесты:** `InvitationTests.exe` оборван на `ConfigMigrationTests`
   (ACL-ошибка среды) до `UpdaterTests.RunAsync()`; сами updater-тесты не выполнены.
5. **Android runtime:** системный диалог, возврат из «неизвестных источников», смерть процесса,
   восстановление VPN, установка 24→25 — не запускались (нет устройства/AVD в сессии; в отчёте
   BLOCKED).
6. **MSP** (выключен `UseMsp=false`), **HTTPS к прод-хосту**, **Defender/Kaspersky**,
   **вторая сессия Windows**, **3010 на реальном пакете** — не проверялись.
7. **`MsiIdentity.Read` P/Invoke** на реальном MSI не исполнялся (я проверил только таблицу
   Property через COM: `UpgradeCode` есть, длина свойств ≤121 — риск цикла `MsiRecordGetString`
   не воспроизводится).
8. **APK на устройстве:** v3-only установка поверх v2, `getPackageArchiveInfo` на API 29/31/36
   с этим APK — только по коду/Stage 0, не на этом артефакте.

## 7. Условия повторного ревью

1. F-01/F-02: один keypair и один издатель; контрактный тест «один манифест проходит .NET и
   Kotlin»; единая схема URL.
2. F-03: гейт «dev-ключи не вшиты» + production SPKI (или явное решение, что Stage 1 не
   релизится).
3. F-04: sequence после артефакта + тест повтора после `UPD_HASH`/обрыва на обеих платформах.
4. F-05: «нет обновлений» — не ошибка (оба клиента, тест).
5. F-06: персист revoked-ключей + `revocation_sequence` на Android.
6. F-07/F-08/F-09: ACL/owner + handle, ленивый updater, restore при любом отказе.
7. F-10/F-13: собрать GUI и MSI с CA, приложить логи; расширить `VerifyPackage.ps1`; замерить
   handshake.
8. F-11/F-12: стенд-хост для Android и разрешение `committed`-маркера.

После этого — `REVIEWER-RECHECK.md` по тем же ID (fixed/not fixed/regressed) с новыми логами.
