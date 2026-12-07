# BUILD-ENGINEER ROUND 2 — полный MSI 1.3.36 и MSP 1.3.35 → 1.3.36

Дата: 2026-12-07. Ветка: `update-mechanism-stage1`. База: `3f7721f`.
Замороженная точка сборки: **`ff9f702`** (`stage1: complete F-07 ACL recheck, marker preservation and service recovery order`).
Installer-коммиты в её истории: **`9d201ad`** (кодировка + первый `PatchBaseline`) и **`fc77497`** (исправление идентификатора `PatchBaseline` и codepage-текста).
Сборка — из чистого detached worktree `D:\miga-dev\Build\build-1336-clean` на `ff9f702`; рабочее дерево на момент сборки не использовалось. `master`, сайт, VPS, телефон и продуктовый updater-код не менялись.

## 1. Версии и согласованный Linux-комплект

Windows и Linux версионируются отдельно:

| Компонент | Версия | Источник |
|---|---|---|
| Windows MSI / updater | **1.3.36** | `ProductVersion` MSI; точка сборки `ff9f702` |
| Linux-сервер | **1.3.0.8** | `miga_server/ServerVersion.inc` = `"1.3.0.8"`; ELF из опубликованного Linux-комплекта |
| .NET private runtime | **10.0.13** | установленный runtime на build-хосте; `Artifacts\toolchains` пуст, 10.0.14 недоступен |

Linux-сервер **не** пересобирался под номер 1.3.36: это отдельный продукт с собственной версией 1.3.0.8. Опубликованный комплект 1.3.35 уже содержал ELF 1.3.0.8, поэтому MSI 1.3.36 использует тот же проверенный сервер, а не upstream-бинарь 1.3.0.

Контрольные хеши входов:

| Вход | Размер | SHA-256 |
|---|---:|---|
| `Build\release-1335\server-extracted\miga_server` (ELF) | 10 948 096 | `E426935CFA9BB352BDF65619D9FCE85028956CC144586A40C780F7DAACB99CAF` |
| `miga-server-admin-linux-1.3.0.8-x86_64.tar.gz` | 4 324 645 | `B2A4C1CF330A7F51F9C54759FE3DE319D2F98BB6F74B63BB6860DDCF64B5D394` |
| `server-extracted\SHA256SUMS` | — | `DB5629543A512466AE09916ADFAE3BB988D59517CE407A5FA8C9CC02F9F5172B` |
| `server-extracted\ServerVersion.inc` | 10 | `5F7B65162F1B6FCB5ACA90C0A5494C6319F6858777C4111921CBF96AEDAEE57BC` |
| `Build\msi-deps\WinDivert-2.2.2-A.zip` | 405 137 | `63CB41763BB4B20F600B6DE04E991A9C2BE73279E317D4D82F237B150C5F3F15` |
| `host\fxr\10.0.13\hostfxr.dll` | 379 728 | `2E6BF792D54303A54467102FD873A7D7A993F828E8D19C040E13E428E5F2D9C8` |
| `shared\Microsoft.NETCore.App\10.0.13\coreclr.dll` | 4 613 416 | `18EED8C40D05FC455BE95D12CC77EACF379265063B15CA84BD7A11CF29078A22` |
| `shared\Microsoft.WindowsDesktop.App\10.0.13\PresentationFramework.dll` | 15 824 720 | `C6950A0D6ADDFB7A365C11FE0AA82A4677043A263102F1779AA9BE8FD3624019` |

ELF проверен: заголовок `7F 45 4C 46` (x86-64), внутри ровно одна строка `1.3.0.8`, `ServerVersion.inc` = `"1.3.0.8"`, хеш совпадает с `SHA256SUMS` комплекта. Опубликованная 1.3.35 (`90646EE7…`) содержит тот же ELF `E426935C…` в корне и в `ServerAdmin`, то есть Linux-комплект не менялся между 1.3.35 и 1.3.36.

## 2. Состав MSI

`MIGA-1.3.36-x64.msi` — per-machine x64 MSI, `Language=1049`, `Codepage=1251`, UpgradeCode `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`, две обязательные Feature:

- **Common** — приватный .NET runtime 10.0.13 (`host\fxr`, `Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`, лицензии), CRT DLL, лицензии ZXing/OpenSSL/Noise-C/libsodium.
- **Client** — `MIGA.exe` (single-file GUI, `FileVersion 1.3.5.0`), `miga_client.exe` (служба `MigaClient`), `miga_diagnostics.exe`, `WinDivert.dll`/`WinDivert64.sys`, серверные скрипты и **Linux-полезная нагрузка**:
  - `miga_server` — ELF 1.3.0.8;
  - `install.sh`, `install-v2.sh`, `update-v2.py`, `prepare-dependencies.sh`, `ServerVersion.inc`;
  - `ServerAdmin\*` — 21 файл согласованного Linux-комплекта 1.3.0.8 (admin-скрипты, `miga_server`, `SHA256SUMS`, лицензии, `ServerVersion.inc`).

В MSI 527 File-строк, из них 21 — `ServerAdmin`. `miga_server` в корне и в `ServerAdmin` — один и тот же файл, SHA-256 `E426935C…`; `ServerAdmin`-файлы побайтно совпадают с `Build\release-1335\server-extracted` (это проверяет `stage-admin-package.ps1` по `SHA256SUMS`).

Хеши Windows-бинарников в собранном MSI (из `wix msi decompile -x`):

| Файл | Размер | SHA-256 | Версия |
|---|---:|---|---|
| `MIGA.exe` | 21 754 140 | `8009EC09B776B148675B274CC134F512F686F9D1FEE0274BC0B4AB8380827756` | `1.3.5.0`, ProductVersion `1.3.5+ff9f702…` |
| `miga_client.exe` | 1 112 576 | `EAF520CDA5AB08776F18F833FA0F1F5216785707577FF4AEB25D1905485C5292` | `1.3.0.0` |
| `miga_diagnostics.exe` | 275 552 | `AE3F7BE26F220D0F065523F211706875E8094060DD26AE4409DDE1ECF1C6A6FD` | `1.3.0.0`, ProductVersion `1.3.0+ff9f702…` |

Installer custom actions: `MigaServiceState` (capture/restore/stop service state) и `MigaUpdateCA` (`UpdateSignal`, `UpdateWaitForGui`, `UpdateRelaunch`); sequence `UpdateSignal` 1397 → `UpdateWaitForGui` 1398 → `UpdateRelaunch` 6601, как в `Package.wxs`. `MSIRESTARTMANAGERCONTROL=DisableShutdown`.

## 3. Точные команды сборки

### 3.1. Чистый worktree на мороженом коммите

```powershell
git -C D:\miga-dev worktree add --detach `
  D:\miga-dev\Build\build-1336-clean ff9f7023a18303f2ad3382d8fa7021267a3d0f10
# WinDivert не хранится в git: положить архив рядом с clean worktree
Copy-Item D:\miga-dev\Build\msi-deps\WinDivert-2.2.2-A.zip `
  D:\miga-dev\Build\build-1336-clean\Build\msi-deps\ -Force
```

### 3.2. Полный MSI

```powershell
powershell -NoProfile -ExecutionPolicy Bypass `
  -File D:\miga-dev\Build\build-1336-clean\MigaInstaller.Wix\build.ps1 `
  -ProductVersion 1.3.36 `
  -ServerBinary D:\miga-dev\Build\release-1335\server-extracted\miga_server `
  -ServerAdminPackage D:\miga-dev\Build\release-1335\server-extracted `
  -ServerAdminManifestSha256 DB5629543A512466AE09916ADFAE3BB988D59517CE407A5FA8C9CC02F9F5172B `
  -DotNetRuntimeVersion 10.0.13 `
  -OutputDirectory D:\miga-dev\pult-artifacts\update-implementation\release-1336
```

`build.ps1` сам собирает protocol-v2 (libsodium/noise), публикует `MIGA.exe` и `miga_diagnostics.exe` single-file с `AppHostRelativeDotNet=Runtime` и `RuntimeFrameworkVersion=10.0.13`, собирает `miga_client.exe`, `ServiceState.dll`, `UpdateCA.dll`, затем WiX MSI. Сборка не устанавливает MSI на хост. Итог: `Ошибок: 0`, предупреждения `WIX1152` (канонизация `M.I.G.A.`) и `WIX1076` ICE61 (same-version upgrade range 1.3.36/1.3.36).

### 3.3. MSP 1.3.35 → 1.3.36

```powershell
powershell -NoProfile -ExecutionPolicy Bypass `
  -File D:\miga-dev\Build\build-1336-clean\MigaInstaller.Wix\patch\build-pilot-msp.ps1 `
  -BaseMsi D:\miga-dev\Build\release-1335\miga-1335\MIGA-1.3.35-x64.msi `
  -BaseMsiSha256 90646EE76B3E0C91D50A420F8341AF7F334F6528B37F121B63A03D9C95BF4B8C `
  -UpdateMsi D:\miga-dev\pult-artifacts\update-implementation\release-1336\MIGA-1.3.36-x64.msi `
  -OutputPath D:\miga-dev\pult-artifacts\update-implementation\release-1336\MIGA-1.3.36-x64.msp
```

`PilotMsp.wxs` содержит `Media` + `PatchBaseline` с `BaselineFile`/`UpdateFile` (точные MSI). WiX 7 сам строит transforms; `.wixpdb` baseline для этого не нужен. `PatchFamily` включает `ClientGui` и `ClientService`.

## 4. Артефакты и хеши

| Артефакт | Размер | SHA-256 |
|---|---:|---|
| `pult-artifacts\update-implementation\release-1336\MIGA-1.3.36-x64.msi` | 82 432 325 | `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` |
| `pult-artifacts\update-implementation\release-1336\MIGA-1.3.36-x64.msp` | 9 703 424 | `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` |
| `...\MIGA-1.3.36-x64.msp.wixpdb` (символы MSP) | 7 170 | не является распространяемым пакетом |

MSI: ProductCode `{9EEC1A5F-20A8-4140-B814-1D0349D15C69}`, ProductVersion `1.3.36`, UpgradeCode `{2654C1FC-1389-4A26-8E91-7BC1FEF638DC}`, ProductLanguage `1049`. Оба пакета **не подписаны** Authenticode (как и предыдущие пакеты).

Логи:
- `pult-artifacts\update-implementation\release-1336-build.log` — MSI, exit 0, warnings `WIX1152`/`WIX1076`, errors 0;
- `pult-artifacts\update-implementation\release-1336-msp-build.log` — MSP, exit 0.

## 5. MSP: причина прежнего WIX0246 и результат

Прежний `PilotMsp.wxs` не содержал `PatchBaseline`/`Media`; `build-pilot-msp.ps1` передавал `-bt`/`-bu`, но в WiX это **bind paths для content-файлов**, а не transforms. Без `<PatchBaseline>` WiX не к чему привязать transforms и выдаёт `WIX0246: No transforms were provided to attach to the patch`. Отсутствие `.wixpdb` у опубликованной 1.3.35 было вторичным: даже с пересобранным `.wixpdb` старый подход не создавал `PatchBaseline`.

Исправление (`9d201ad` + `fc77497`):

```xml
<Media Id="1" Cabinet="MIGA-1.3.36.msp.cab" EmbedCab="yes">
  <PatchBaseline Id="RTM_1_3_35"
                 BaselineFile="$(var.BaselineMsi)"
                 UpdateFile="$(var.UpdateMsi)" />
</Media>
```

`PatchBaseline/@Id` не может содержать дефис (`WIX0014`), а `→` отсутствует в codepage 1251 (`WIX0311`) — оба исправления в `fc77497`. После этого MSP собран: **9 703 424 байт**, `F5E5B113…`, без `WIX0246`.

Факты по MSP (SummaryInfo/таблицы, чтение без установки):

- `Template` = `{CCED2678-4A6D-4987-A335-55DE9C6FF523}` — ProductCode опубликованной 1.3.35;
- `LastSavedBy` = `:RTM_1_3_35.1;:#RTM_1_3_35.1` — transforms присутствуют (обычный и special `#`);
- `MsiPatchSequence`: `MigaPilotFamily1336 | 1.3.36 | attrs=1`;
- `AllowRemoval=1`; `WIX1099` в логе отсутствует. Это **small-update патч на 1.3.35**, ProductCode патч не меняет; полный MSI 1.3.36 (ProductCode `{9EEC1A5F…}`) затем делает major upgrade поверх пропатченной 1.3.35.
- Runtime-проверка «1.3.35 → MSP → полный 1.3.36 поверх MSP» **на хосте не выполнялась** (запрет установки MSI на хост); передаётся на одноразовую VM (`integration-tester`).

## 6. Проверки

- **Кодировка.** В старом private MSI (`99B96FBA…`, `windows-msi-final4`) Feature `Common`/`Client` и оба `LaunchCondition` содержали mojibake (`Р С›Р В±…`); в исходнике было 42 пары `Р<кириллица>`. После `9d201ad` — 0 пар, 129 кириллических символов; в MSI: `Общие компоненты`, `Туннель VPN, правила перенаправления и управление VPS по SSH.`, `Уже установлена более новая версия M.I.G.A.`, `Требуется Windows 10 x64 версии 2004 или новее.`, `Приглашение MIGA`, `Открыть в MIGA`. Повторная проверка на финальной сборке `ff9f702`: mojibake 0, Cyrillic 129.
- **Linux.** ELF в MSI — 10 948 096 байт, `SHA-256 E426935C…`, внутри `1.3.0.8`, `ServerVersion.inc = "1.3.0.8"`; обе копии (`miga_server` и `ServerAdmin\miga_server`) совпадают. Старый private MSI содержал upstream ELF 1.3.0 (`72426A63…`, 15 144 512 байт) и не содержал `ServerAdmin` — это F-29; в новом MSI он устранён.
- **Runtime.** В MSI только `10.0.13` (`host\fxr\10.0.13`, `shared\...\10.0.13`); `hostfxr.dll`/`coreclr.dll`/`PresentationFramework.dll` совпадают с входными хешами. 10.0.14 на build-хосте отсутствует, поэтому фактическая версия — 10.0.13.
- **CA.** `MigaUpdateCA` и `MigaServiceState` присутствуют; sequence/условия соответствуют `Package.wxs`. MSI не устанавливался на хост.
- **MSP.** Собран из точных MSI: база — опубликованная 1.3.35 (`90646EE7…`, путь `Build\release-1335\miga-1335\MIGA-1.3.35-x64.msi`, ProductCode `{CCED2678…}`), обновление — финальный MSI `DD98878A…`. `WIX0246` устранён; transforms и patch sequence присутствуют. Runtime-применение — только на VM.

## 7. Остаточные условия и блокеры

1. **Host install запрещён** — MSI/MSP не устанавливались на build-хост; цепочка upgrade/MSP/over-MSP проверяется на одноразовой VM (`integration-tester`).
2. **MSP — small-update на 1.3.35.** ProductCode не меняется (`AllowRemoval=1`, `Template` = ProductCode 1.3.35, `WIX1099` нет). Полный MSI 1.3.36 с новым ProductCode `{9EEC1A5F…}` — отдельный major upgrade поверх пропатченной 1.3.35. Это и есть проверяемая цепочка; на VM нужно подтвердить applicability MSP и последующий full MSI.
3. **Linux-сервер не пересобирался** — использован согласованный опубликованный ELF 1.3.0.8; его исходники в `ff9f702` соответствуют `ServerVersion.inc`.
4. **Windows 1.3.36 / Linux 1.3.0.8** — разные номера, это ожидаемо; не пытаться «поднять» Linux до 1.3.36.
5. **Authenticode** — MSI/MSP не подписаны (как и предыдущие пакеты); подпись — отдельное release-условие.
6. **WIX1076 ICE61** — существующее условие `UpgradeVersion Maximum=$(ProductVersion) IncludeMaximum=yes`; предупреждение, не ошибка; менять семантику upgrade вне этой задачи.

## 8. Что не делалось

- Не менялись `master`, продуктовый updater-код, сайт, VPS, телефон.
- Не выпускался релиз, не публиковались пакеты, не устанавливался MSI/MSP на хост.
- Не коммитились большие бинарники: MSI/MSP лежат в `pult-artifacts` (в git не входят).
