# DEVELOPER-WINDOWS — Windows updater Stage 1

Дата: 2026-12-07. Ветка `update-mechanism-stage1`, HEAD `d7d9c05` + незакоммиченные
изменения Stage 1. Роль: Developer (Windows). Документ фиксирует файлы, команды,
точные результаты, хэши и границу «проверено / BLOCKED».

Ограничения задания соблюдены: `master`, сайт, VPS и физический телефон не трогались;
на хосте выполнялись только сборка и unit-тесты. Установка MSI и прогон custom action
на хосте **запрещены** (см. §7); runtime-проверки — только в одноразовой Windows VM.

## 1. Итог

| Пункт | Статус | Доказательство |
|---|---|---|
| Updater core (манифест, подпись, политика, состояние, backup, download, MSI identity, marker) | **PASS (собрано + unit-тесты)** | §3, §4; `Build\updater-tests-output.txt` |
| Preflight (вторая сессия WTS, единственный экземпляр, место, pending reboot) | **PASS (код + smoke)** | `UpdatePreflight.cs`; тест WTS в UpdaterTests |
| UI: карточка «Версия и обновления» + `UpdateWindow` (check/confirm/progress/cancel/success/3010/error) | **PASS (собрано)** | §5; `MIGA Agent\Views\UpdateWindow.*` |
| CA `UpdateSignal` / `UpdateWaitForGui` / `UpdateRelaunch` | **PASS (собрано); runtime — BLOCKED до VM** | §6; `UpdateCA.dll` SHA-256 |
| `Package.wxs`: CA до `InstallValidate` / после `InstallFinalize`, `Global` event, один quoted argument line | **PASS (интеграция в исходниках)** | §6 |
| Полный MSI 1.3.36 | **PASS по сборке (структурно), релиз — BLOCKED по зависимостям** | §8; `Build\update-msi\MIGA-1.3.36-x64.msi` |
| Пилотный MSP 1.3.35 → 1.3.36 | **BLOCKED** | нет `.wixpdb` базовой 1.3.35; §9 |
| Runtime-сценарии (W1–W10, 3010/1602/1618 на реальном MSI) | **BLOCKED до Windows VM** | §7, §10 |

## 2. Файлы

Новые:

- `MIGA Agent/Updater/UpdateOptions.cs` — настройки канала/URL/доверия и dev trust store.
- `MIGA Agent/Updater/UpdateTexts.cs` — русские тексты DESIGNER-UX (`W-T01…W-T33`), `UpdateFailure`.
- `MIGA Agent/Updater/UpdateVerifier.cs` — fail-closed конвейер ARCH-A §6 + выбор MSI/MSP.
- `MIGA Agent/Updater/UpdateStateStore.cs` — `%ProgramData%\MIGA\updates` JSON + DPAPI/HMAC
  witness + HKLM-зеркало, ACL, максимум из источников.
- `MIGA Agent/Updater/UpdateDownload.cs` — HTTPS-only клиент (без редиректов/прокси),
  лимиты, потоковый SHA-256, staging, удаление `.partial`.
- `MIGA Agent/Updater/MsiIdentity.cs` — чтение Property table через `MsiOpenDatabase`
  (READONLY), без запуска пакета.
- `MIGA Agent/Updater/UpdatePreflight.cs` — WTS-сессии, чужие `MIGA.exe`, свободное место,
  состояние `MigaClient`/`WinDivert`.
- `MIGA Agent/Updater/UpdateMarker.cs` — маркер `state.json` + `result.json`.
- `MIGA Agent/Updater/UpdateInstaller.cs` — стоп службы/драйвера, marker, `Global` event,
  msiexec, handshake, классификация `0/3010/1602/1603/1618/1642`.
- `MIGA Agent/Updater/UpdateCoordinator.cs` — check → record state → download → identity →
  backup → install; UI-agnostic.
- `MIGA Agent/Updater/UpdateRecovery.cs` — успех после перезапуска по версии и хэшам,
  восстановление службы, баннер.
- `MIGA Agent/Views/UpdateWindow.xaml(.cs)` — минимальное окно обновления.
- `MIGA Agent/Views/UpdateDialog.cs` — диалоги с точными подписями кнопок.
- `MIGA Agent/MainWindow.Updates.cs` — вход из «Настроек» и `CloseForUpdate()`.
- `MIGA Agent/tests/UpdaterTests.cs` — 20 проверок updater core.
- `MigaInstaller.Wix/UpdateCA.cpp`, `UpdateCA.vcxproj` — custom action.
- `MigaInstaller.Wix/tests/UpdateCA/` — per-user тестовый пакет, fake GUI, `Test-UpdateCA.ps1`,
  `README.md` (VM-only).
- `MigaInstaller.Wix/patch/PilotMsp.wxs`, `build-pilot-msp.ps1` — пилотный MSP (BLOCKED).

Изменены:

- `MIGA Agent/MIGA Agent.csproj` — ProjectReference на `tools/update-manifest/...`.
- `MIGA Agent/App.xaml.cs` — DI `UpdateCoordinator` + post-launch проверка.
- `MIGA Agent/MainWindow.xaml`, `MainWindow.xaml.cs` — карточка «Версия и обновления».
- `MIGA Agent/tests/InvitationTests.csproj`, `Program.cs` — линковка updater-файлов и запуск тестов.
- `MigaInstaller.Wix/Package.wxs` — Binary/CustomAction/InstallExecuteSequence.
- `MigaInstaller.Wix/MigaInstaller.Wix.wixproj` — `UpdateCADll`, check payload, **исключение
  `tests\**\*.wxs` и `patch\**\*.wxs` из продукта**.
- `MigaInstaller.Wix/build.ps1` — сборка `UpdateCA.vcxproj`.

## 3. Сборка клиента и unit-тесты

```powershell
cd D:\miga-dev
dotnet build 'MIGA Agent\MIGA Agent.csproj' -c Debug -v q --nologo
dotnet build 'MIGA Agent\tests\InvitationTests.csproj' -c Debug -v q --nologo
Build\InvitationTests\bin\Debug\net10.0-windows\InvitationTests.exe
```

Результат:

- `MIGA Agent`: **0 ошибок**; предупреждения только существующие (`PasswordBoxAssistant`,
  `NU1510` про `System.Text.Json`).
- Тесты: exit 0, полный вывод в `Build\updater-tests-output.txt`, последняя строка:

  `Updater core: 20 cases passed (manifest, policy, state, MSI identity, args, marker, recovery, preflight)`

  Покрыто: валидный манифест; подмена payload (`UPD_SIG_INVALID`); неканонический payload
  (`UPD_CANONICAL`); чужой ключ (`UPD_SIG_INVALID`); replay (`UPD_SEQUENCE`); `UPD_EXPIRED`,
  `UPD_NOT_YET`, `UPD_DOWNGRADE`, `UPD_CHANNEL`, `UPD_APPLICABILITY`, `UPD_PLATFORM`,
  `UPD_URL`; state store (DPAPI witness, запрет уменьшения `UPD_STATE`, ACL); чтение
  identity реального MSI из `Build`; точная строка аргументов msiexec; коды
  `0/3010/1602/1603/1618`; marker; post-launch success/failure по версии и хэшам;
  WTS-сессии.

Замечание: `-c Release` для этого тестового проекта падает в **существующем** `SplitTests`
(нет `named-lists-v1.json` в Release-выходе), к updater не относится. Использован Debug.

## 4. Updater core: что именно проверяется

- **Envelope/canonical/ECDSA.** Разбор конверта и канонизация — общая библиотека
  `tools/update-manifest` (`Miga.UpdateManifest`), на которую ссылается клиент; это тот же
  код, которым подписывается манифест (ARCH-A §3). Клиент: лимиты 96 КиБ/64 КиБ, строгий
  base64, запрет дублей, все подписи обязаны быть валидны, `key_id` конверта = payload,
  переканонизация обязана совпасть побайтово, DER (`DSASignatureFormat.Rfc3279DerSequence`),
  P-256, SHA-256, SPKI-pin.
- **Trust store.** В `UpdateTrust.DefaultKeyringJson` зашиты два **dev** публичных ключа
  (`miga-upd-2026a/b`, SPKI SHA-256 `c9ed5b94…` / `76978803…`). Приватные ключи лежат вне
  git: `Build\update-dev-keys\*.key.json` (Build в `.gitignore`); в отчёт и handoff не
  попадают. Перед релизом нужна церемония офлайн-ключей из ARCH-A §5 и замена JSON.
- **Политика.** Канал = `qa`; `sequence` строго больше сохранённого; окно времени ±10 мин,
  `generated_at` не в будущем >1 ч; `revoked`/`revoked_releases`/`revoked_keys`/
  `revocation_sequence`; `min_os_build`, `min_supported`, запрет downgrade; allowlist хоста
  и порт 443; выбор MSP только при `UseMsp` (по умолчанию выключен) и точной базе.
- **State.** `%ProgramData%\MIGA\updates\sequence.json` (atomic replace), `sequence.witness`
  (DPAPI LocalMachine + HMAC-SHA256, ключ в `sequence.key`), HKLM
  `SOFTWARE\MIGA\Client\Update`. При расхождении берётся максимум, пишется
  `UPD_STATE_DIVERGENCE`. ACL: SYSTEM/Administrators Full, Users Read (аддитивно).
- **Пакет.** Скачивание в `%ProgramData%\MIGA\updates\<version>\`, `.partial` удаляется при
  ошибке/отмене, SHA-256 и размер сверяются дважды, затем `MsiOpenDatabase(READONLY)`:
  `ProductName=M.I.G.A.`, `ProductVersion` = манифесту, `ProductLanguage=1049`,
  `UpgradeCode=2654C1FC-…`, `ProductCode` ≠ установленному.
- **Backup.** `%ProgramData%\MIGA\backup\<from>-<to>-<ts>\config.json` +
  `config.applied.sha256`, ACL, автоудаление старше 7 дней.
- **Preflight.** WTS-сессии + `MIGA.exe` из install dir в другой сессии/второй экземпляр —
  блок; место: размер + 25 % на `%ProgramData%` и `%WINDIR%\Installer`; pending reboot —
  предупреждение; `MigaClient`/`WinDivert` — состояние до остановки.
- **Маркер.** `%ProgramData%\MIGA\updates\state.json` + `updates\<to>\result.json`:
  `from/to`, package/sha, app/service/windivert sha, was_service/tunnel, event, pid, stage,
  outcome. После перезапуска успех = версия из ARP/`ReleaseVersion` равна `to` и хэши
  `MIGA.exe`/`miga_client.exe` совпали; `WinDivert`/pending reboot → «нужна перезагрузка»;
  иначе — «установка не завершилась». Служба поднимается, если работала.

## 5. UI

В «Настройках» добавлена четвёртая строка `Версия и обновления` (стиль `ShellChoiceStyle`,
подпись `1.3.35 · проверка и установка`), открывает `UpdateWindow` (не модальное, `Owner`).
Окно: `Установлена версия …`, мелко `Сборка приложения 1.3.5.0 · канал QA`, дата проверки,
`Проверить обновления`, карточка доступного обновления (`Доступна версия …`, `78 МБ · дата`,
`Важное обновление`, примечания, `Подробнее`, `Обновить до …`), статус, прогресс,
`Отменить загрузку`, `Закрыть`. Подтверждение — диалог с точными текстами `W-T07/W-T08`
(размер, закрытие, туннель, данные, pending reboot) и кнопками `Скачать и установить` /
`Отмена`; вторая сессия (`W-T08`/`W-T12`), неприменённые изменения (`W-T13`,
`Применить изменения`), недостаток места (`W-T14`), установка (`W-T15` + «Не закрывайте окно
установки»), ошибки по кодам (`W-T21…W-T31`). После handshake окно и главное окно
закрываются (`CloseForUpdate`), MSI продолжает установку. Post-launch баннер показывается
через `NotificationCenter` (`W-T16/W-T18/W-T20`).

## 6. CA: UpdateCA.cpp и Package.wxs

`MigaInstaller.Wix/UpdateCA.cpp` (immediate CA, exported as `UpdateSignal`,
`UpdateWaitForGui`, `UpdateRelaunch`):

- `UpdateSignal` — читает `MIGA_WAIT_EVENT` (fallback Stage 0 `MIGA_UPDATE_EVENT`),
  требует префикс `Global\MIGAUpdate-`, открывает событие и сигналит; иначе fail-closed.
- `UpdateWaitForGui` — `MIGA_WAIT_PID` (≥5), опционально `MIGA_WAIT_START` (FILETIME,
  допуск 2 с против повторного использования PID), `OpenProcess(SYNCHRONIZE | QUERY_LIMITED)`,
  ожидание до **120 с**; таймаут → `ERROR_INSTALL_FAILURE` → MSI **1603**, продукт не
  установлен (как Stage 0 S3 timeout).
- `UpdateRelaunch` — только при `MIGA_RELAUNCH=1`; проверяет, что путь = `INSTALLFOLDER\MIGA.exe`
  (никакого произвольного пути из командной строки), затем `CreateProcessW` в текущей сессии;
  если текущая сессия не активная консольная — `WTSQueryUserToken` + `CreateProcessAsUser`
  на `winsta0\default`, иначе fallback в текущую сессию. Возврат `ignore` (установка уже
  закоммичена).
- Лог CA: `%ProgramData%\MIGA\updates\ca.log` (плюс сообщения в MSI verbose-лог). В
  per-user тесте каталог ProgramData недоступен — CA пишет только в MSI-лог; это ожидаемо.

`Package.wxs`:

- `<Binary Id="MigaUpdateCA" SourceFile="$(var.UpdateCADll)" />` и три `CustomAction`.
- `UpdateSignal` — `Before="InstallValidate"` при `MIGA_WAIT_EVENT`.
- `UpdateWaitForGui` — `After="UpdateSignal"` при `MIGA_WAIT_PID` → старый GUI гарантированно
  завершён до `InstallValidate` (S1 не повторяется).
- `UpdateRelaunch` — `After="InstallFinalize"` при `MIGA_RELAUNCH = 1` (проверено Stage 0 S3
  в elevated per-machine).
- Существующие `CaptureMigaServiceState`/`RestoreOldMigaService`/`RemoveExistingProducts`
  сохранены без изменений.
- Строка аргументов (exact, проверена unit-тестом):

  `/i "<msi>" /qb /norestart /l*v "<log>" MIGA_WAIT_EVENT="Global\MIGAUpdate-<pid>-<guid>" MIGA_WAIT_PID=<pid> MIGA_WAIT_START=<FILETIME> MIGA_RELAUNCH=1 MIGA_RELAUNCH_PATH="C:\Program Files\M.I.G.A\MIGA.exe"`

Сборка CA:

```powershell
& 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe' `
  'MigaInstaller.Wix\UpdateCA.vcxproj' /t:Build /p:Configuration=Release /p:Platform=x64
```

Результат: `Build\UpdateCA\bin\x64\Release\UpdateCA.dll`, 970 240 байт, SHA-256
`BDAEABAA9FA3D287BE65E9A7404982E9F9490DECC46B09744589DC287208E90A`.

## 7. Политика хоста и VM

На хосте **разрешены только сборка и unit-тесты**. Установка MSI/CA и любые
`msiexec /i`, `/x`, verification — **запрещены**. `MigaInstaller.Wix/build.ps1` сам
установку не выполняет; `-Verify` запускает только чтение/проверку пакета и в этом
прогоне не использовался. `tests/UpdateCA/Build-UpdateCA-Test.ps1` только собирает
per-user тестовый MSI; `Test-UpdateCA.ps1` требует `-AllowHostRun` и без него падает с
`BLOCKED` — запускать только в VM.

VM-команды (точные):

```powershell
# в одноразовой Windows VM (admin не нужен: пакет per-user)
powershell -NoProfile -ExecutionPolicy Bypass -File <путь>\Test-UpdateCA.ps1 `
  -Msi <путь>\MIGA-UpdateCA-Test.msi -ResultDirectory C:\miga-update-ca-test -AllowHostRun
```

Ожидание: normal — `exit_code=0`, `event_signaled=true`, `install_dir_created=true`,
`relaunched=true`, сессия relaunch = сессия harness; timeout — `exit_code=1603`,
`install_dir_created=false`, ARP пуст.

Предварительный прогон **до запрета** (только как наблюдение, не как приёмка): per-user
`MIGA-UpdateCA-Test.msi` на хосте — normal: MSI exit **0**, событие сигнализировано,
`UpdateWaitForGui` дождался выхода GUI до `InstallValidate`, каталог установки создан;
timeout: exit **1603**, каталог/ARP отсутствуют. `UpdateRelaunch` в этом прогоне **не
вызвался**: Windows Installer не выполняет CA с sequence > `InstallFinalize` в
non-elevated per-user установке (в MSI-логе action есть в таблице, seq 6601, но не
запускается). Поэтому тестовый пакет теперь ставит тот же entry point
`Before="InstallFinalize"` (test-only), а продукт сохраняет `After="InstallFinalize"`
(Stage 0 S3). Хост-артефакты: `Build\update-ca-test\update-ca-result.json`,
`normal-msi.log`, `timeout-msi.log`. После запрета прогоны не повторялись; официальный
статус CA runtime — **BLOCKED до VM**.

Тестовый пакет: `MigaInstaller.Wix\tests\UpdateCA\out\MIGA-UpdateCA-Test.msi`,
1 191 936 байт, SHA-256 `21D8831CF0F030E7CA14CF54FB8BFA4F3A51C80B33B8B7944269C058503FA405`.

## 8. Полный MSI 1.3.36

Команда (штатная):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File MigaInstaller.Wix\build.ps1 -ProductVersion 1.3.36
```

Точные блокеры по цепочке:

1. **Нет Linux-бинарника сервера** (штатная зависимость релизной сборки):
   `Build the Linux server first, or specify -ServerBinary with its ELF executable.`
   В репозитории нет `Build\miga_server\bin\x64\Release\miga_server`; собранного 1.3.36
   сервера на этой машине нет (WSL/серверная сборка не выполнялась).
2. **Нет приватного рантайма .NET 10.0.14**, который ждёт `build.ps1`
   (`prepare-runtime.ps1`): на хосте установлен только `10.0.13`, `Artifacts\toolchains`
   пуст. Для проверки структуры MSI использован `-DotNetRuntimeVersion 10.0.13` и
   переиспользован ELF `Build\msi-deps\miga_server` (15 144 512 байт, `7F-45-4C-46` —
   upstream-бинарь из пакета 1.3.0, **не** релизный сервер 1.3.36). Такой MSI не является
   релизным 1.3.36.
3. **WiX**: первый прогон упал на `Package.wxs` из-за того, что default-glob WiX
   подхватывал `tests\UpdateCA\TestCA.wxs` (`Undefined preprocessor variable
   $(var.FakeMigaExe)`) и `patch\PilotMsp.wxs`:
   `error WIX0089: Multiple entry sections '*' and '{0B7C4D8E-…}' found. Only one entry
   section may be present in a single target.` Исправлено: в `MigaInstaller.Wix.wixproj`
   добавлены `<Compile Remove="tests\**\*.wxs" />` и `<Compile Remove="patch\**\*.wxs" />`.
   Это нужно сохранить в ревью: тестовый/патчевый `.wxs` не должен попадать в продукт.

Результат повторной сборки после исправления: **MSI собран, exit 0.**

- Артефакт: `Build\update-msi\MIGA-1.3.36-x64.msi`, 79 284 599 байт,
  SHA-256 `05EEC24786C722B75FC3A9993E8239DF3ED6C711EB344FC555895E7E47132D7B`.
- Команда (non-release зависимости, см. выше):

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File MigaInstaller.Wix\build.ps1 `
    -ProductVersion 1.3.36 -ServerBinary Build\msi-deps\miga_server `
    -DotNetRuntimeVersion 10.0.13 -OutputDirectory Build\update-msi
  ```

- Итог WiX: `Ошибок: 0`, предупреждений 2 — `WIX1152` (канонизация имени каталога
  `M.I.G.A.`, было и раньше) и `WIX1076 ICE61: Maximum version is not less than the current
  product (1.3.36 1.3.36)` из существующего `UpgradeVersion Maximum=... IncludeMaximum=yes`
  в `Package.wxs` (не связано с updater; при релизе 1.3.36 стоит перепроверить условие).
- Чтение MSI (read-only, без установки):
  - `ProductName=M.I.G.A.`, `ProductVersion=1.3.36`, `ProductLanguage=1049`,
    `UpgradeCode={2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`,
    `ProductCode={0E1125FB-9975-4E2C-90EC-5C752D43BE98}`;
  - `CustomAction`: `UpdateSignal` (type 1, `MigaUpdateCA`), `UpdateWaitForGui` (1),
    `UpdateRelaunch` (65), плюс сохранённые `CaptureMigaServiceState`,
    `RestoreOldMigaService`, `StopReplacementMigaService`, `RestoreNewMigaService`;
  - `InstallExecuteSequence`: `UpdateSignal` seq **1397** (`Before InstallValidate`),
    `UpdateWaitForGui` seq **1398**, `UpdateRelaunch` seq **6601** (`After InstallFinalize`);
  - `Binary`: `MigaUpdateCA` присутствует, размер потока **970 240** байт = размер
    собранного `UpdateCA.dll`; `File` — 507 записей, каталогов/файлов
    `MIGA-UpdateCA-Test`/`FakeMigaExe`/`TestCA` **нет** (тестовый и patch-проекты не
    попали в продукт); в логе сборки нет упоминаний `TestCA`/`PilotMsp`/`FakeMiga`.
- **Релизный статус:** MSI структурно валиден и содержит CA, но это **не релизный 1.3.36**:
  Linux-сервер взят из upstream-пакета (`Build\msi-deps\miga_server`, ELF, 15 144 512 байт,
  не собран из текущего `miga_server`), а приватный рантайм — 10.0.13 вместо 10.0.14.
  Для релиза нужны: собранный Linux-сервер 1.3.36 (та же команда `build.ps1 -ServerBinary
  ...`) и toolchain `Artifacts\toolchains\dotnet-10.0.14` (или установленный рантайм
  10.0.14). Установка/`-Verify` на хосте не запускались.

## 9. Пилотный MSP 1.3.35 → 1.3.36 — BLOCKED

`MigaInstaller.Wix/patch/PilotMsp.wxs` (Patch/PatchFamily, компоненты `ClientGui`,
`ClientService`) + `patch/build-pilot-msp.ps1` (WiX 7, `OutputType=Patch`, baseline через
`-bt`/`-bu`, обязательные `BaseMsi`/`BaseWixpdb`/`TargetWixpdb`).

Точная причина блокера:

- `.wixpdb` опубликованной 1.3.35 в репозитории **нет** (есть только
  `Build\release-1335\miga-1335\MIGA-1.3.35-x64.msi`), а `MigaInstaller.Wix.wixproj`
  собирает релиз с `<DebugType>none</DebugType>`, поэтому символы не создаются и не
  архивируются.
- Запуск скрипта с фактическими путями (точный текст):

  `BLOCKED: pilot MSP requires the published 1.3.35 MSI together with its .wixpdb baseline
  symbols. Missing: Build\release-1335\miga-1335\MIGA-1.3.35-x64.wixpdb. Release builds set
  DebugType=none, so no .wixpdb is archived; build the baseline with '/p:DebugType=full' (or
  wix -pdb ...) and keep the symbols with the release. Without baseline transforms WiX
  reports WIX0246 'No transforms were provided to attach to the patch'.`
- Проверка схемы `PilotMsp.wxs` без baseline: `error WIX0246: No transforms were provided
  to attach to the patch.` — это подтверждает, что Patch-проект валиден и требует
  baseline-символы.
- Чтобы MSP стал возможен: собрать 1.3.35 (или следующий baseline) с
  `/p:DebugType=full` (или `wix build -pdb`), сохранить `.wixpdb` вместе с MSI, затем
  `build-pilot-msp.ps1 -BaseMsi … -BaseWixpdb … -TargetWixpdb …`. До этого MSP **BLOCKED**;
  полный MSI остаётся путём по умолчанию (`UpdateOptions.UseMsp=false`).

## 10. Что не проверено (BLOCKED)

| Проверка | Почему BLOCKED |
|---|---|
| Установка тестового CA-MSI и `relaunch` на VM | хост-прогоны MSI запрещены; нужна одноразовая Windows VM (§7) |
| Реальный `1.3.35 → 1.3.36` MSI: exit 0, 3010, хэши, служба | нет релизного MSI 1.3.36 и elevated VM |
| `/qb` cancel (`1602`), второй экземпляр (`1618`), таймаут CA на реальном продукте | нет elevated VM/релизного MSI |
| Вторая сессия Windows (S5) с реальным updater | нет второй сессии/VM |
| MSP и `WinDivert`-хэши после патча | нет baseline `.wixpdb` |
| Defender/Tamper Protection на CA | Stage 0 S7 partial; на VM не повторялось |
| Баннеры/диалоги под Narrator, 200 % масштаб | UI собран, runtime-приёмка — VM |
| HTTPS-загрузка с реального сервера обновлений | нужен стенд с сертификатом/манифестом; unit-тесты используют инъекцию handler |

## 11. Воспроизведение (сводка)

```powershell
# updater + UI
dotnet build 'MIGA Agent\MIGA Agent.csproj' -c Debug
# unit-тесты updater
dotnet build 'MIGA Agent\tests\InvitationTests.csproj' -c Debug
Build\InvitationTests\bin\Debug\net10.0-windows\InvitationTests.exe
# CA
& 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe' `
  'MigaInstaller.Wix\UpdateCA.vcxproj' /t:Build /p:Configuration=Release /p:Platform=x64
# тестовый per-user CA-MSI (только сборка)
powershell -NoProfile -ExecutionPolicy Bypass -File MigaInstaller.Wix\tests\UpdateCA\Build-UpdateCA-Test.ps1
# полный MSI (после появления Linux-сервера и рантайма 10.0.14)
powershell -NoProfile -ExecutionPolicy Bypass -File MigaInstaller.Wix\build.ps1 -ProductVersion 1.3.36
```

## 12. Секреты и целостность

- Приватные ключи подписи: `Build\update-dev-keys\miga-upd-2026a.key.json`,
  `…2026b.key.json` — вне git (Build игнорируется), в отчёт/handoff не включены.
- В коде только публичные SPKI и их SHA-256 (dev-ключи). Перед релизом — замена на
  production trust store (ARCH-A §5).
- Хэши артефактов: `UpdateCA.dll` — `BDAEAB…E90A`; тестовый MSI — `21D883…A405`;
  `Build\update-dev-keys\keyring.json` (публичный) — `1586B8…C2EC`.
