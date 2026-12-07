# REVIEWER-RECHECK — повторное ревью исправлений (`update-mechanism-stage1`)

Дата: 2026-12-07, ~14:30 MSK (финальная версия после P0-исправлений). Роль: независимый
ревьюер. Проверял **текущее рабочее дерево** (не закоммичено); код/MSI/APK не менял; писал только
в `pult-artifacts/update-implementation/`. Установка на хост не выполнялась.

## 0. Что перепроверено запуском (не по отчётам)

| Проверка | Результат |
|---|---|
| Пины: `UpdateOptions.cs:95,103` vs `UpdateTrust.kt:24,29` | `c2f6bad3…` / `251c8989…` — **совпадают** |
| `tools/update-manifest/check-trust.ps1` | **PASS** (pins match; `git grep` по tracked-файлам не находит `private_key_pkcs8`; `Build/update-dev-keys` нет) |
| `D:\miga-update-keys\stage1-final.key.json` | `spki_sha256 = c2f6bad3…` — приватный ключ соответствует вшитому пину, лежит **вне repo** |
| `miga-update verify` финального манифеста (`final-site/manifest.json`, sha256 `261e7f73…`, seq 10) с `stage1-final.keyring.json`, `--allowed-host localhost` | **OK windows/msi** и **OK android/apk** (воспроизвёл сам) |
| Payload финального манифеста | `app_sha256=96ef4052…`, `service_sha256=04d17f56…`, `windivert_sha256=8da08533…` — **не нули**; MSI `6f9dcec6…` (79 284 599 B), APK `4ff52af5…` (19 260 664 B) |
| Сверка хэшей с реальными файлами сборки | `MIGA.exe` = `96ef4052…` (21 709 084 B, `Build/.work/449b…/payload/Client/MIGA.exe`); `WinDivert64.sys` = `8da08533…` (94 144 B, `…/windivert/WinDivert64.sys`); `miga_client.exe` = `04d17f56…` (1 091 072 B) — **все три совпали** |
| MSI (`final-site/MIGA-1.3.36-x64.msi`, COM) | `ProductVersion=1.3.36`, `UpgradeCode={2654C1FC…}`; CA `UpdateSignal` type 1 seq **1397**, `UpdateWaitForGui` type 1 seq **1398**, `UpdateRelaunch` type **65** seq **6601**; `InstallValidate=1400`, `InstallFinalize=6600` |
| APK `final-site/MIGA-1.3.19-qa.apk` | `versionCode 25`, `1.3.19-qa`, `minSdk 29`, подписант `d35c82d7…`, **v2** (v3 нет), SHA-256 `4ff52af5…` |
| tools-тесты | **46/46 PASS** (пересобрал и прогнал) |
| Windows GUI | `Build/MIGA Agent/bin/Debug/net10.0-windows/MIGA.dll` 14:21:03 содержит `UpdateWindow`/`CloseForUpdate` — собран **после** смены пинов (14:20:27) |
| `Build/updater-tests-output.txt` | `Updater core: 20 cases passed` (лог 14:00; см. F-33 о свежести) |
| Android unit-тесты | XML-отчёты `TEST-org.miga.android.update.*.xml` — **13:42:06**, а пины/золотой конверт изменены **14:20:27/14:20:37**; прогон после смены ключей не подтверждён (F-33) |
| `git status` | `VerifyPackage.ps1` не изменён |

## 1. Статус по ID

| ID | Статус | Доказательство |
|---|---|---|
| **F-01** | **FIXED** | `c2f6bad3…`/`251c8989…` в обоих клиентах; `check-trust` PASS; CLI-verify финального манифеста обоими контекстами OK. |
| **F-02** | **FIXED (пайплайн)** | Combined-манифест seq 10, windows+android, `min_supported_code=23`, единый `/update/qa/manifest.json`; CLI-verify OK. Остаточные F-29/F-30 — про релизность артефакта, не про формат. |
| **F-03** | **FIXED** | `Build/update-dev-keys` нет; `git grep` не находит приватных ключей в tracked-файлах; ключи в `D:\miga-update-keys` вне repo. |
| **F-04** | **FIXED** | Windows: `Record` только в `VerifyDownloadedPackage` после hash+MSI identity (`UpdateCoordinator.cs:104-114`); Android: `stateStore.write` после hash/`ApkIdentityCheck` — сеть (`UpdateCoordinator.kt:198-205`), локальный APK (`:317-325`). Повтор после `UPD_HASH` разблокирован. Остаток P2: sequence списывается после скачивания, до установки — сбой `StopTunnel/Launch` после перезапуска не повторить. |
| **F-05** | **PARTIAL** | Windows исправлен (`UpdateCoordinator.cs:73-79` → `UpToDate`). **Android:** `UpdateVerifier.kt:152` бросает `DOWNGRADE`, `UpdateSection.kt:76` показывает его как ошибку «Файл не подходит…»; «Обновлений нет» — только для `PLATFORM` (`:208`). |
| **F-06** | **OPEN (P1)** | `UpdateVerifier.kt:134` — только `revoked_keys` текущего payload; `revocation_sequence` не используется; `UpdateStateStore.kt:40-61` не хранит revoked-список. Windows: `UpdateVerifier.cs:95-98` — только `>0`; `UpdateStateStore.cs` список не хранит. Отзыв ключа не переживает перезапуск. |
| **F-07** | **OPEN (P1)** | `UpdateStateStore.cs:280-301`, `UpdateCoordinator.cs:154-…` — только `AddAccessRule`; нет `SetOwner`/`RemoveAccessRule`/проверки owner; MSI не удерживается handle (`UpdateDownload.cs` закрывает файл; `InstalledRelease.cs:97` открывает с `FileShare.ReadWrite|Delete`; `UpdateInstaller.cs` передаёт путь без handle). |
| **F-08** | **OPEN (P1)** | `UpdateStateStore.cs:63,266-275` бросает `UPD_IO` из конструктора; `App.xaml.cs:126` создаёт `UpdateCoordinator` в DI — при недоступном `%ProgramData%` MIGA не стартует. |
| **F-09** | **OPEN (P1)** | `UpdateWindow.xaml.cs:236-255` — catch вокруг `Backup+StopTunnel` вызывает `FinishInstallFailure` и `return` без `RestoreTunnel(previous)`; `UpdateInstaller.cs:40-46,82-85` останавливает службу до драйвера и бросает по таймауту. |
| **F-10** | **PARTIAL** | Размещение CA в реальном MSI подтверждено (1397/1398/6601, type 1/1/65). **Но** `VerifyPackage.ps1` не расширен (новые CA не проверяются), CA runtime в VM не прогнан, `HandshakeTimeout=30s` (`UpdateOptions.cs:47`) на 81 МБ не измерен. |
| **F-11** | **OPEN (P1)** | Артефакты в манифесте — `https://localhost:18443/...`; `UpdateHttp.Validate`/Android `requireUpdateUrl` разрешают только `45.90.16.221:443`; seam для стенда нет. CLI-verify — не клиент; сетевой путь клиентов не проверен. |
| **F-12** | **OPEN (P2)** | `UpdateCoordinator.kt:105` — `marker.clear()` на `Succeeded`; `:402-404` — `STAGE_COMMITTED` без смены версии не разрешается. |
| **F-13** | **FIXED** | GUI Debug 14:21:03 (после пинов) содержит `UpdateWindow`/`CloseForUpdate`; лог 20 updater-кейсов есть (с оговоркой F-33). |
| **F-28** | **FIXED (артефакт)** | Финальный payload содержит реальные `96ef4052…`/`04d17f56…`/`8da08533…`, сверенные с файлами сборки; `publish.ps1:12-14,55-57` принимает эти значения. Остаток — F-34 (нет guard от нулей). |
| **F-31** | **FIXED** | Приватные ключи в `D:\miga-update-keys`; SPKI приватного ключа = `c2f6bad3…` (вшитый пин); в handoff не входят. |
| **F-30** | **OPEN (P2)** | `Build/update-msi/MIGA-1.3.36-x64.msi` = `05eec247…`, финальный `final-site/…` = `6f9dcec6…` (оба 79 284 599 B); отчёт `DEVELOPER-WINDOWS.md:253` ссылается на `05eec247…`. Манифест описывает `6f9dcec6…` — provenance нужно свести к одному файлу. |
| **F-29** | **OPEN (P1, release)** | Финальный MSI `6f9dcec6…` — тот же, что собран с upstream-сервером 1.3.0 и рантаймом 10.0.13 (`DEVELOPER-WINDOWS.md:233-242`); не релизный 1.3.36. Для структурной проверки CA допустим, для W1/приёмки — нет. |
| **F-32** | **P3 (уточнён)** | `check-trust.ps1:9-15` теперь `git grep` только по tracked-файлам: приватный ключ в untracked `pult-artifacts`/`Build` не поймает (ключи по политике вне repo — ок, но проверка уже́, чем кажется). |

## 2. Новые находки финального прогона

### F-33. P1 (доказательность). Android-тесты не перезапускались после смены ключей/золотого конверта
**Где.** `UpdateTrust.kt` — 14:20:27, `app/src/test/resources/update-stage1-envelope.json` —
14:20:37, а XML-отчёты `Build/.work/update-stage1/app/test-results/testDebugUnitTest/TEST-org.miga.android.update.*.xml` — **13:42:05–06** (до смены).
**Почему плохо.** Заявление «Android 260/260» относится к старому keypair; `UpdateGoldenEnvelopeTest`
и проверки пинов на новом конверте не прогонялись. Новый APK собран (14:25) только компиляцией; риск,
что golden-конверт не соответствует новым пинам, не закрыт. Windows-лог 20 кейсов (14:00) тоже старше
смены пинов, но updater-тесты используют тестовый keyring и от вшитых пинов не зависят — для них это
допустимо.
**Что сделать.** Прогнать `:app:testDebugUnitTest` после 14:20:37, приложить XML с датой; при
необходимости пересобрать golden-конверт новым ключом и проверить `verify` на устройстве/в JVM.

### F-34. P2. Publisher не падает на нулевых post-install хэшах — F-28 может вернуться молча
**Где.** `tools/update-publish/publish.ps1:12-14,55-57` — параметры опциональны, проверки
`^0{64}$`/`-notmatch` нет; `Payload.cs:243-246` проверяет только формат hex, не «ненулевость».
**Почему плохо.** Публикация без `-AppSha256`/`-ServiceSha256`/`-WindivertSha256` снова даст нули;
клиент это примет, а `UpdateRecovery` после успешной установки покажет «файлы не совпадают».
**Что сделать.** Требовать три параметра для windows-пакета и падать при `000…0`; тест пайплайна.

## 3. Остаточные P2/P3 (без изменений)

F-14 (`ReleaseVersion` не пишется MSI), F-15 (`HomeShowApply`), F-16 (error-диалог `UpdateRelaunch`
после успеха), F-17 (ошибки маркера), F-18 (нет `Date`-сверки), F-19 (BAL), F-20 (баннер
перезагрузки один раз), F-21 (`tunnel_active` = служба), F-22 (нет restore из backup), F-23–F-27,
F-32 — см. `REVIEWER.md`; в этой итерации не менялись.

## 4. Что нельзя проверить (BLOCKED)

1. **CA runtime в VM:** `Test-UpdateCA.ps1` требует disposable VM; результата нет. W1–W10 на
   реальном MSI, `3010/1602/1618` с новым CA — не проверены.
2. **Время `UpdateSignal` на 81 МБ / 30 с** — не измерено.
3. **Android runtime:** системный диалог, возврат из «неизвестных источников», смерть процесса,
   VPN, установка 24→25 — нет устройства/AVD; сетевой путь — F-11.
4. **Мой прогон `InvitationTests.exe`** снова обрывается на `ConfigMigrationTests`
   (`File.Replace`, ACL среды) — 20 updater-кейсов принимаю только по логу
   `Build/updater-tests-output.txt`, не как свой прогон.
5. **MSP:** `.wixpdb` 1.3.35 отсутствует — BLOCKED (подтверждаю).
6. **Kaspersky/реальный VPN-трафик** — BLOCKED по лицензии/VM (подтверждаю).

## 5. Финальный вердикт

**P0 нет.** Все четыре исходных P0 закрыты: F-01 (единые пины, проверено CLI для обоих
контекстов), F-02 (combined-манифест seq 10, единый URL, реальные хэши), F-03/F-31 (ключи вне
repo, SPKI совпадает), F-04 (sequence после hash/identity). F-28 закрыт по артефакту: хэши
`96ef4052…`/`04d17f56…`/`8da08533…` сверены с файлами сборки, не нули.

- **Stage 1 (прототип, без публикации/раздачи): go with conditions.** Условия — закрыть
  F-05 Android, F-06, F-07, F-08, F-09, F-11 (или письменно принять F-07/F-11 для прототипа) и
  получить свежий Android-прогон (F-33).
- **Публичный релиз/раздача: no-go.** Блокеры: F-29 (MSI не релизный 1.3.36), F-06 (отзыв
  ключей), F-07 (ACL/TOCTOU в привилегированном пути), F-09 (потеря туннеля при сбое),
  F-10 (CA runtime + `VerifyPackage`), F-11 (сетевой путь не проверяем на стенде), а также
  невыполненные VM-сценарии W1–W10 и MSP.

**Точные блокеры для снятия no-go:** (1) релизный MSI 1.3.36 (сервер 1.3.36 + рантайм 10.0.14);
(2) CA runtime + W1/W5/W9 в VM с логами; (3) F-06 persistence; (4) F-07 owner/DACL+handle;
(5) F-09 restore в `finally`; (6) F-05 Android + F-11 seam/стендовая проверка; (7) свежий
Android-прогон после смены ключей; (8) MSP `.wixpdb` или явный отказ от MSP.
