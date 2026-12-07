# TESTER-ANDROID-PLAN — приёмка финального APK Stage 1 (round 3)

Дата плана: **2026-12-07 19:35 MSK**. Роль: Android tester. Ветка
`update-mechanism-stage1`, база цикла `c5de3fe`.
Статус round 1: **PLAN + harness готовы; финальный APK получен после freeze.**
Round 2 выполнен 2026-12-07 ~20:18 MSK на точном финальном APK: **FAIL —
Play Protect отклонил установку** (см. §10).

Работа только в `D:\miga-dev`. Код, MSP, сайт, `master`, VPS, DNS, сертификаты
и физический телефон не меняются. APK/MSI на хост не устанавливаются; Android —
только AVD `MigaStage0Updater` (`emulator-5554`). Play Protect и проверка
установки **не отключаются**. Финальный APK ставится только через встроенный
updater и штатный `PackageInstaller`; `adb install` финального APK запрещён.

---

## 1. Предмет приёмки и freeze-gate

Приёмка = **точный финальный APK**, собранный из финального коммита (freeze SHA),
с точным подписанным манифестом. До появления этих входов round 2 не начинается:
нельзя подменять APK, переименовывать старый, ставить «похожий» пакет или
ослаблять проверку.

| Вход | Требование | Статус на 19:35 |
|---|---|---|
| `FREEZE_SHA` | 40-hex, `git cat-file -e`, clean worktree сборки | **ожидается** |
| final APK | `versionCode=26`, `versionName=1.3.20-qa`, `applicationId=org.miga.android`, `REQUEST_INSTALL_PACKAGES`, не debuggable | **ожидается** (путь ориентировочно `release-android/MIGA-1.3.20-qa.apk`) |
| final APK SHA-256 | считается `Get-FileHash`; закрепляется в `final-inputs.json`; обязан совпасть с `payload.android.sha256` | **TBD после freeze** |
| final manifest | подписан, sequence выше baseline, `payload.android.version_code=26`, `version_name=1.3.20-qa`, `sha256` = хеш APK, `size` = размер APK, `signer_sha256` = сертификат APK | **ожидается** |
| baseline APK | `MIGA-1.3.19-qa-baseline.apk`, `versionCode=25`, `versionName=1.3.19-qa` | **есть** |
| baseline SHA-256 | `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720` | **проверен** |
| подпись baseline/final | QA debug cert `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04` | ожидается для final |

**Жёсткое правило:** harness запускается с `-InputsJson`, где закреплены
`final_apk_sha256`, `manifest_sha256`, `freeze_sha`, версии и baseline-хеш.
Любое расхождение — exit 30, установка не начинается. Хеш финального APK
считается **до** установки и повторно — с устройства после успешной установки.

### 1.1. Как фиксируются входы после freeze

```powershell
# 1) получить от координатора FREEZE_SHA, путь к final APK и signed manifest
# 2) один раз создать lock-файл (скрипт проверит badging/подпись/манифест)
powershell -NoProfile -ExecutionPolicy Bypass `
  -File pult-artifacts\update-implementation\final-round3-harness\New-FinalInputs.ps1 `
  -FinalApk <final.apk> -Manifest <manifest.json> -FreezeSha <sha> `
  -FinalVersionCode 26 -FinalVersionName '1.3.20-qa' `
  -BaselineApk pult-artifacts\update-implementation\final-android\MIGA-1.3.19-qa-baseline.apk `
  -OutFile pult-artifacts\update-implementation\final-round3-harness\final-inputs.json
```

`New-FinalInputs.ps1` отказывается писать lock, если:
- `versionCode`/`versionName`/package не совпадают;
- SHA APK не совпадает с `payload.android.sha256`/`size`;
- manifest не содержит `android`-блок или sequence не положительный;
- baseline не `25`/`1.3.19-qa` или его хеш не равен закреплённому;
- подпись APK не читается `apksigner` (сертификат фиксируется в lock).

---

## 2. Стенд и исходное состояние

| Параметр | Значение |
|---|---|
| AVD | `MigaStage0Updater`, `emulator-5554`, API 34, Android 14, `sdk_gphone64_x86_64` |
| Экран | 720×1280, density 280 |
| Snapshot | `stage0-ready` (чистое состояние; восстанавливается перед прогоном) |
| Play Protect | `package_verifier_enable=null` (включён по умолчанию), `verifier_verify_adb_installs=0` — **не менять** |
| root | недоступен (production build); данные приложения проверяются через UI и `dumpsys` |
| baseline | ставится `adb install` как тестовая подготовка, не как приёмка final |

Перед прогоном harness:
1. проверяет `ro.boot.qemu.avd_name = MigaStage0Updater`, `sys.boot_completed=1`;
2. восстанавливает snapshot `stage0-ready` (если не указан `-SkipSnapshotRestore`);
3. фиксирует `settings get global package_verifier_enable`,
   `verifier_verify_adb_installs`, версию GMS/Play Store, `wm size/density`;
4. **не включает и не выключает** Play Protect, не меняет `appops` Play Store;
5. удаляет ранее установленный `org.miga.android`, ставит baseline 25 через
   `adb install`, проверяет `versionCode=25` и хеш установленного APK.

Если `package_verifier_enable=0` (проверка выключена) — приёмка **не проводится**:
фиксируется `BLOCKED/FAIL` с доказательством, настройка не правится.

---

## 3. Матрица round 2

Один PASS = один сценарий. Нельзя объединять отмену и успех в один PASS.
PASS по сценарию ставится только по первичным файлам из
`evidence/final-round3/android/` (XML, PNG, logcat, `dumpsys`, хеши).

| ID | Сценарий | PASS | FAIL |
|---|---|---|---|
| **A-R3-01** | Freeze/identity: final APK и manifest | SHA APK = lock; `versionCode=26`; `versionName`; package; сертификат; manifest `payload.android` = APK; sequence > baseline; `REQUEST_INSTALL_PACKAGES`; не debuggable | любой mismatch; установка не начинается |
| **A-R3-02** | Baseline 25 на AVD | `versionCode=25`, `versionName=1.3.19-qa`, установленный APK SHA = `d95a…` | baseline не ставится/версия другая |
| **A-R3-03** | Данные до обновления | включена тёмная тема приложения (persisted setting), сняты XML/PNG «Тема · Тёмная» и `firstInstallTime` | настройка не сохранилась/не читается |
| **A-R3-04** | Permission gate встроенного updater | при `REQUEST_INSTALL_PACKAGES=deny` updater показывает «Открыть настройки»; после включения «Allow from this source» `appops=allow`, установка продолжается | updater не просит/не продолжает; проверка обходится вручную |
| **A-R3-05** | Отмена в системном `PackageInstaller` | диалог `Do you want to update this app?`; нажат `Cancel`; осталась **25**; маркер и `firstInstallTime` целы; в UI «Установка отменена»; повтор доступен | версия изменилась/данные потеряны/диалог не появился |
| **A-R3-06** | Подтверждение и установка final | `PackageInstaller` → `Update`; установлен **26/1.3.20-qa**; **установленный base.apk SHA = final SHA**; `firstInstallTime` не изменился; маркер и домен целы; UI «Версия 1.3.20-qa»; в logcat сессия `PackageInstaller` с installer `org.miga.android` | версия не 26; хеш не совпал; данные потеряны; установка другим способом |
| **A-R3-07** | Play Protect reject | — (это FAIL-ветка) | Play Protect/VerifyApps блокирует: `result=REJECT` / `INSTALL_FAILED_VERIFICATION_FAILURE` / «Harmful app blocked». Сохранить full logcat, filtered log, SHA APK (host+device), `version-after` = 25, UI XML/PNG. **FAIL**, без повторения с отключённой проверкой |
| **A-R3-08** | Installed artifact | `pm path` + `dumpsys` + SHA установленного `base.apk` = final SHA | подмена/несовпадение/невозможно доказать |

### 3.1. Обязательные доказательства для A-R3-06

- `06-confirm/system-dialog.xml` + PNG **до** нажатия `Update`;
- `06-confirm/logcat-before.txt` (clear → до нажатия) и `logcat-after.txt`;
- `06-confirm/package-after.json`, `package-after.txt` (`dumpsys package`),
  `pm-path.txt`, `installed-base.apk` (если pull доступен) и его SHA;
- `06-confirm/ui-version.png/xml` — «Версия 1.3.20-qa» в приложении;
- `06-confirm/data-after/*` — настройка «Тема · Тёмная» после обновления;
- `06-confirm/playprotect-settings-after.txt` — настройки не менялись.

### 3.2. Обязательные доказательства для A-R3-05 (cancel)

- `05-cancel/system-dialog.xml` + PNG;
- `05-cancel/package-after.json` — `versionCode=25`;
- `05-cancel/ui-after-cancel.xml` + PNG — сообщение об отмене;
- `05-cancel/data-after-cancel/*` — тёмная тема цела;
- `05-cancel/logcat.txt` — `PackageInstaller` cancel/abort, без установки 26.

### 3.3. Обязательные доказательства для A-R3-07 (Play Protect reject)

- `07-playprotect/prompt.xml` + PNG (экран Play Protect/системный отказ);
- `07-playprotect/scan-result.xml` + PNG (если был «Scan app»);
- `07-playprotect/logcat-full.txt` — весь системный лог с момента до нажатия;
- `07-playprotect/logcat-filtered.log` — строки `VerifyApps`, `PackageInstallerSession`,
  `PackageManager`, `Install not allowed`, `INSTALL_FAILED`, `Harmful app`;
- `07-playprotect/final-apk.sha256.txt` — SHA-256 финального APK на хосте **и**
  `sha256sum` того же файла на устройстве (`/sdcard/Download/...`);
- `07-playprotect/version-after-reject.json` — `versionCode=25`,
  `versionName=1.3.19-qa`, `lastUpdateTime`, `firstInstallTime`;
- `07-playprotect/package-after.txt` — `dumpsys package`;
- `07-playprotect/verifier-settings-before/after.txt` — значения **до/после**,
  доказательство, что проверка не отключалась;
- `07-playprotect/RESULT-FAIL.txt` — причина и ссылки.

---

## 4. Политика Play Protect (нельзя «обойти и засчитать»)

1. Проверка установки остаётся включённой. Запрещено:
   `settings put global package_verifier_enable 0`, отключение Play Protect в UI,
   `adb install` финального APK, установка с `-d`/`-r` вместо updater,
   подмена APK, переименование старого APK, установка another APK.
2. Если после `Update` появляется экран **Google Play Protect**:
   - снять XML/PNG и logcat;
   - если есть `Scan app` — нажать **один раз** (легальный путь получить вердикт),
     снять результат; «Don't install app» не выбирать как способ «пройти»;
   - «Harmful app blocked» / `INSTALL_FAILED_VERIFICATION_FAILURE` / `result=REJECT`
     = **FAIL A-R3-07**; версия после отказа должна остаться **25**;
   - если Play Protect предлагает «Install anyway»/«Всё равно установить» —
     не использовать это как приёмку без отдельного решения заказчика;
     зафиксировать экран и FAIL.
3. После FAIL запрещено повторять установку с отключённой проверкой или другим
   APK и называть это приёмкой. Можно только сохранить доказательства и
   остановиться.
4. `verifier_verify_adb_installs=0` относится только к `adb install` baseline;
   это не отключение Play Protect для `PackageInstaller`. Значение фиксируется,
   но не меняется.

---

## 5. Данные: что считается сохранностью

До обновления harness включает в baseline 25 сохраняемую пользовательскую
настройку: **тёмную тему приложения** (`Настройки → Тема → Тёмная → Сохранить`).
Снимает `03-data-before/theme-dialog.xml`, `theme-dark-saved.xml` + PNG и
`firstInstallTime`.

После cancel и после успешной установки harness заново открывает
`Настройки` и проверяет, что значение темы — **«Тёмная»**, а не сброшенное
«Системная». Дополнительно `firstInstallTime` до/после должен совпасть
(обновление, не переустановка), а `lastUpdateTime` — измениться. Если тема
сброшена, данные считаются потерянными: A-R3-05/A-R3-06 **FAIL**.

Выбор темы, а не списка/домена, сделан потому, что чистый baseline на AVD не
содержит серверов/списков, а тема — реальная сохраняемая настройка, доступная
без invite/сети. UI-настройка — основной источник, потому что AVD production
build без root и `/data/data/org.miga.android` недоступен. Это ограничение
фиксируется в отчёте; оно не заменяет проверку версии/хеша.

---

## 6. Harness

Каталог: `pult-artifacts/update-implementation/final-round3-harness/`.

| Файл | Назначение |
|---|---|
| `New-FinalInputs.ps1` | создаёт `final-inputs.json`: SHA APK/manifest, версии, freeze SHA, baseline; проверяет badging/подпись/manifest |
| `Invoke-FinalAndroidAcceptance.ps1` | полный прогон A-R3-01…08 на AVD; пишет evidence и `RESULT.md` |
| `README.md` | точные команды, коды выхода, ограничения |

Запуск round 2:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass `
  -File pult-artifacts\update-implementation\final-round3-harness\Invoke-FinalAndroidAcceptance.ps1 `
  -InputsJson pult-artifacts\update-implementation\final-round3-harness\final-inputs.json `
  -RunId final-<freeze7> `
  -EvidenceRoot pult-artifacts\update-implementation\evidence\final-round3\android
```

Коды выхода:
- `0` — PASS (все обязательные сценарии, включая установленный хеш и данные);
- `10` — FAIL (Play Protect reject, неверная версия/хеш, потеря данных, updater
  не установил точный APK);
- `20` — BLOCKED (стенд/входы недоступны: нет AVD, нет final APK, snapshot не
  восстановился). BLOCKED не равен PASS;
- `30` — INPUT MISMATCH (SHA/версия/manifest не совпали; установка не начата).

Harness **не содержит** параметров `-SkipPlayProtect`, `-DisableVerifier`,
`-AllowOtherApk`. `-SkipSnapshotRestore` допустим только для повторного прогона
на уже подготовленном AVD и фиксируется в отчёте.

---

## 7. Порядок round 2 (после freeze)

1. Получить `FREEZE_SHA`, final APK, signed manifest; проверить clean worktree
   сборки; запустить `New-FinalInputs.ps1`; проверить `final-inputs.json`.
2. Восстановить `stage0-ready`; записать окружение и настройки Play Protect.
3. A-R3-01/02: identity + baseline 25; записать `dumpsys`, `pm path`, SHA.
4. A-R3-03: создать маркер данных; снять XML/PNG.
5. A-R3-04: `appops deny` → updater → «Открыть настройки» → включить
   «Allow from this source» → `appops=allow`; снять XML/PNG.
6. A-R3-05: выбрать manifest+APK, `Скачать и установить`, системный `Cancel`;
   проверить 25, сообщение об отмене, маркер; снять лог.
7. A-R3-06: «Повторить»/заново выбрать файлы, системный `Update`; дождаться
   установки; проверить 26, installed SHA = final SHA, `firstInstallTime`,
   маркер, UI; снять лог.
8. A-R3-07: если Play Protect блокирует — сохранить всё по §3.3, поставить
   **FAIL**, остановиться; не отключать проверку.
9. A-R3-08: `pm path`/`dumpsys`/SHA установленного APK; `RESULT.md`,
   `result.json`, `SHA256SUMS.txt`.
10. Отдать координатору: verdict, точные хеши, версии, ссылки на первичку,
    открытые условия.

---

## 8. Что нельзя заявлять

- PASS без exact final SHA и без SHA установленного `base.apk`.
- PASS на старом `D5D3D70D…`, на baseline 25, на «другом» APK или после
  отключения Play Protect/`package_verifier_enable`.
- PASS, если Play Protect показал `Harmful app blocked`/`REJECT`, даже если
  версия 26 появилась иным способом.
- «Данные сохранены», если снят только текст «Версия», но маркер не проверен.
- «Отмена проверена», если системный диалог не появился или был закрыт
  программно без `Cancel`.
- BLOCKED без первичного лога/скриншота; BLOCKED не является PASS.

---

## 9. Текущий статус round 1

- План: **готов** (этот файл).
- Harness: **готов** (`final-round3-harness/`), проверен синтаксически и на
  self-test со старым `D5D3…` **вне** каталога финальной приёмки; self-test
  подтверждает ветку Play Protect reject, но **не** является приёмкой final.
- Final APK/manifest/freeze SHA: **получены** (`3c6efc7`, APK `6c1d5381…`,
  manifest `7efe1ada…` seq25); Round 2 выполнен, итог — **FAIL (Play Protect)**
  в §10.

---

## 10. Round 2 — результат (2026-12-07 20:18 MSK)

**Вердикт: FAIL — Play Protect.** Точный финальный APK не установлен.

| Поле | Значение |
|---|---|
| Freeze | `3c6efc782a07e81053c756bb7b901799dfb63088` |
| Final APK | `release-android-round3/MIGA-1.3.20-qa.apk` |
| SHA-256 APK | `6c1d5381058cc148c376a0f0eef5b60dd34a5736f0765c8a9f88ce85c4bf9586`, 19 262 171 B |
| Manifest | `final-site/update/manifest.json`, SHA `7efe1ada6fd7289463d706a962fb1ae67c1d56d92074a81ee8980327632bd9a9`, sequence **25** |
| Baseline | `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720` (25 / 1.3.19-qa) |
| AVD | `MigaStage0Updater`, API 34, 720×1280 |

Выполнено: baseline 25, тема «Тёмная» до обновления; `REQUEST_INSTALL_PACKAGES=deny`
→ updater → «Открыть настройки» → allow; выбор exact manifest+APK через
встроенный local updater; системный `Cancel` (осталась 25, тема сохранена);
повтор → системный `Update` → Play Protect **App scan recommended** → **Scan app**
→ **Harmful app blocked** (`VerifyApps response=9`, JIT verdict
`POTENTIALLY_UNWANTED`, «This app may be harmful»). После отказа: 25 / 1.3.19-qa,
установленный `base.apk` SHA = baseline `d95a9fdf…`; тема «Тёмная» сохранена.
Проверка не отключалась, другой APK не ставился.

| ID | Итог |
|---|---|
| A-R3-01 exact identity | PASS |
| A-R3-02 baseline 25 | PASS |
| A-R3-03 theme=dark | PASS |
| A-R3-04 permission gate | PASS |
| A-R3-05 system Cancel | PASS |
| A-R3-06 confirm/install final | **FAIL (Play Protect)** |
| A-R3-07 Play Protect reject | **FAIL (reject evidence saved)** |
| A-R3-08 installed final SHA | **FAIL (installed baseline)** |

Evidence: `pult-artifacts/update-implementation/evidence/final-round3/android/manual-final-6c1d538/`
(`RESULT.md` и `result.json` в `90-result/`, полный лог/скриншоты/XML — в
`06-playprotect/` и `05-confirm/`).
