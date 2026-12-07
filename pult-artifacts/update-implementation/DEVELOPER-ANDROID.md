# DEVELOPER-ANDROID — встроенный updater MIGA (Stage 1)

Ветка `update-mechanism-stage1`, рабочее дерево `D:\miga-dev`. Роль: Developer
(Android). `master`, сайт, VPS и физический телефон не изменялись; релиз не
публиковался. Изменения лежат в рабочем дереве и **не закоммичены** — в этом же
worktree параллельно работает Windows-разработчик; коммит общий, его делает
координатор после ревью (`git status`: `miga_android/**` + новый пакет
`org/miga/android/update`).

## 0. Итог

| Пункт | Статус | Доказательство |
|---|---|---|
| `REQUEST_INSTALL_PACKAGES`, запись в UI «О приложении» | **PASS (код + APK)** | `AndroidManifest.xml:10`, `MigaApp.kt` (About), `UpdateSection.kt`; badging APK |
| Парсер конверта, canonical payload, ECDSA P-256/SHA-256 DER | **PASS (unit)** | 61 unit-тест, 0 падений; `UpdateJson.kt`, `UpdateManifest.kt`, `UpdateVerifier.kt` |
| Sequence/время/платформа/применимость/sha256/signer, pinned trust | **PASS (unit)** | `UpdateVerifierTest` (31 тест), `UpdateJsonTest` (16), golden-конверт (3) |
| Загрузка в кэш, SHA-256/размер, applicationId/versionCode/signer | **PASS (код + unit для identity)** | `UpdateNetwork.kt`, `ApkIdentity.kt`, `ApkIdentityTest` (9) |
| PackageInstaller: сессия, `STATUS_PENDING_USER_ACTION`/`SUCCESS`/`FAILURE_ABORTED` | **Код собран, runtime BLOCKED** | `UpdateInstaller.kt`, `UpdateInstallReceiver`; системный диалог уже подтверждён Codex (Stage 0) |
| versionCode 25 / versionName 1.3.19-qa | **PASS** | `app/build.gradle.kts`; badging APK |
| Подписанный QA debug-сертификатом APK | **PASS** | `Build/update-stage1/MIGA-1.3.19-qa.apk`, SHA-256 `2c6adda0…`, cert `d35c82d7…` |
| Unit-тесты и сборка | **PASS** | `BUILD SUCCESSFUL`, 260 тестов всего / 61 новый, 0 падений |
| Системный диалог, HTTPS к 45.90.16.221, реальный апгрейд на устройстве | **BLOCKED** | см. §9 |

## 1. Файлы

Новый пакет `miga_android/app/src/main/kotlin/org/miga/android/update/`:

| Файл | Назначение |
|---|---|
| `UpdateCodes.kt` | стабильные коды ошибок `UPD_*` + `UpdateException` |
| `UpdateJson.kt` | строгий JSON-парсер и canonical-writer (профиль JCS из ARCH-A §3): только целые, без `null`, без дублей ключей, лимиты глубины/строк/массивов, NFC-проверка, побайтовое сравнение |
| `UpdateManifest.kt` | конверт `{schema,payload,signatures}`, строгий base64, bounded-peek `key_id`, типизированный payload, `android`-блок, allowlist URL |
| `UpdateTrust.kt` | два зашитых SPKI + SHA-256(SPKI) с проверкой перед использованием |
| `UpdateVerifier.kt` | порядок проверок ARCH-A §6: подпись → canonical → схема → канал → sequence → время → отзыв → применимость → signer |
| `ApkIdentity.kt` | `ApkIdentityCheck` (чистая логика) + `ApkInspector` (`getPackageArchiveInfo`, подпись, `FLAG_DEBUGGABLE`, `minSdk`) |
| `UpdateStateStore.kt` | DataStore `sequence` + свидетель `noBackupFilesDir/update/state.bin` с HMAC на ключе Android Keystore; `SequenceGuard` (чистый) |
| `UpdateNetwork.kt` | HTTPS-only, allowlist хоста, без редиректов, таймауты, лимит ответа, потоковый SHA-256, проверка размера, свободного места |
| `UpdateInstaller.kt` | `PackageInstaller` сессия `MODE_FULL_INSTALL`, `commit` с explicit mutable `PendingIntent`, `UpdateInstallReceiver`, маркер результата |
| `UpdateCoordinator.kt` | состояние UI (check → download → verify → permission → install), локальный источник для стенда, восстановление после смерти процесса |
| `UpdateSection.kt` | карточка «Обновления» в «О приложении», тексты A-Txx, диалоги подтверждения/разрешения/чужой подписи |

Изменены:

- `app/src/main/AndroidManifest.xml` — `REQUEST_INSTALL_PACKAGES`, `receiver .update.UpdateInstallReceiver` (exported=false).
- `app/build.gradle.kts` — `versionCode 25`, `versionName "1.3.19"`, `buildConfig = true`,
  `buildConfigField UPDATE_LOCAL_SOURCE` (из `-PmigaUpdateLocalSource=true`, только для стенда).
- `MigaViewModel.kt` — `internal val update = UpdateCoordinator(application, viewModelScope)`.
- `MainActivity.kt` — `onResume()` → `model.update.onResumed()` (возврат из настроек «неизвестные источники»).
- `MigaApp.kt` — `UpdateSection(...)` в `Page.ABOUT` после строки версии.

Тесты `miga_android/app/src/test/kotlin/org/miga/android/update/`:
`UpdateVerifierTest` (31), `UpdateJsonTest` (16), `ApkIdentityTest` (9),
`UpdateSequenceTest` (2), `UpdateGoldenEnvelopeTest` (3), `UpdateFixture.kt`.
Golden-конверт: `app/src/test/resources/update-stage1-envelope.json` — подписан
офлайн-ключом `miga-upd-2026a`, приватная часть в репозиторий не входит.

Инструменты (вне git-индекса, положить в коммит при курировании):
`tools/update-android/UpdateTool.java` — генерация ключей, сборка/подпись
манифеста, диагностическая проверка подписи. Запускается одним файлом
(`java UpdateTool.java …`), JDK 17.

## 2. Что именно проверяется

Порядок (fail-closed, ARCH-A §6):

1. конверт ≤ 96 КиБ, UTF-8 без BOM, закрытый набор полей, `schema==1`;
2. payload ≤ 64 КиБ, строгий base64 с padding (`UPD_BASE64`);
3. bounded-peek `schema`/`key_id`; неизвестный ключ → `UPD_KEY_UNKNOWN`;
4. **все** подписи проверяются доверенными ключами, ни одна невалидная не
   прощается (`UPD_SIG_INVALID`); формат — DER `SEQUENCE(r,s)` с ручной
   структурной проверкой, P1363 отклоняется до JCA; хотя бы одна подпись должна
   покрывать `key_id` payload (dual-signing для ротации разрешён);
5. переканонизация payload и побайтовое сравнение + NFC (`UPD_CANONICAL`);
6. закрытая схема, `purpose`, `product=miga` (`UPD_SCHEMA`);
7. канал сборки (`UPD_CHANNEL`);
8. `sequence` строго больше сохранённого (`UPD_SEQUENCE`);
9. `generated_at` не в будущем > 1 ч, `not_before−10 мин ≤ now ≤ not_after+10 мин`
   (`UPD_NOT_YET`/`UPD_EXPIRED`);
10. `revoked`/`revoked_keys`/`revoked_releases` (`UPD_REVOKED`/`UPD_KEY_REVOKED`);
11. `android`-блок, `version_code` > установленного, `min_supported_code`,
    `min_sdk`, `signer_sha256 ==` подписи установленного приложения
    (`UPD_PLATFORM`/`UPD_DOWNGRADE`/`UPD_APPLICABILITY`/`UPD_APK_SIGNER`);
12. только после этого `sequence`/`key_id`/`manifest_sha256` пишутся в
    DataStore+свидетель — до скачивания;
13. скачивание: HTTPS, allowlist, без редиректов, размер и SHA-256, место
    (`UPD_URL`/`UPD_SIZE`/`UPD_HASH`/`UPD_STORAGE`); повторная сверка размера и
    SHA-256 непосредственно перед установкой;
14. identity APK до создания сессии установщика: пакет, `version_code`, ровно
    один подписант, подпись = манифест = установленная, отсутствие
    `FLAG_DEBUGGABLE`, `minSdk` (`UPD_APK_IDENTITY`/`UPD_APK_SIGNER`).

`UpdateInstaller` создаёт сессию `MODE_FULL_INSTALL` с `setAppPackageName`,
пишет APK в `openWrite`, делает `fsync` и `commit` с explicit mutable
`PendingIntent` на `UpdateInstallReceiver`. Обрабатываются
`STATUS_PENDING_USER_ACTION` (запуск системного интента),
`STATUS_SUCCESS`, `STATUS_FAILURE_ABORTED` (отмена → «Установка отменена»),
`STATUS_FAILURE_BLOCKED`, `STATUS_FAILURE_INCOMPATIBLE`,
`STATUS_FAILURE_INVALID`, `STATUS_FAILURE_STORAGE`, `STATUS_FAILURE_CONFLICT`.
Результат пишется в `SharedPreferences` (`commit()`), чтобы пережить смерть
процесса: при следующем старте показывается баннер «MIGA обновлена до …» или
ошибка (A-T15/A-T14/A-T22).

## 3. UI и тексты

«Настройки» → «О приложении»: карточка «Обновления» с `Проверить обновления`
(detail — `Установлена версия 1.3.18`), панель доступного обновления
(версия/размер/дата/примечания, предупреждение про туннель), подтверждение
`Обновить до 1.3.19?` → `Скачать и установить`, прогресс с `Отменить загрузку`,
`Проверяем файл…`, `Подтвердите установку в системном окне.`,
`Нужно разрешение` → `Открыть настройки`/`Отмена`, `Другой ключ подписи`,
баннер успеха `MIGA обновлена до 1.3.19` с `Подключить`, если туннель был
активен. Тексты взяты из `DESIGNER-UX.md` §5.2 (A-T01…A-T22).

Стенд: при `BuildConfig.DEBUG` или `-PmigaUpdateLocalSource=true` в карточке
появляются две строки — «Выбрать манифест из файла» и «Выбрать APK из файла»
(SAF, `ACTION_OPEN_DOCUMENT`). Локальный манифест проходит тот же verifier,
локальный APK — тот же SHA-256/размер/identity; установка идёт через тот же
`PackageInstaller`. Это позволяет проверять стенд без публикации HTTPS.

## 4. Ключи и доверие

| key_id | назначение | SPKI SHA-256 |
|---|---|---|
| `miga-upd-2026a` | active | `a1dff562d8ae202b9df0385e5363155eaa164fdabe2549b8303d7a3e2c81ff30` |
| `miga-upd-2026b` | spare | `1439955331b22b000bfeee3626189c1ed90b9360c22eaafbefae36f8df5da295` |

- В коде только SubjectPublicKeyInfo (base64); перед использованием
  пересчитывается SHA-256(SPKI) и сравнивается с константой.
- Приватные ключи: `%USERPROFILE%\.miga\update-keys\miga-upd-2026{a,b}.pk8`
  (вне репозитория, в git и handoff не попадают; в отчёте не выводятся).
- Генерация/подпись: `tools/update-android/UpdateTool.java` (`keys`,
  `manifest`, `verify`). Ротация: подпись переключается на `…b`, через два
  релиза `…a` отзывается манифестом, следующая сборка убирает его из pin-списка.

Команда подписи манифеста (пример для собранного APK):

```
java tools/update-android/UpdateTool.java manifest ^
  --key %USERPROFILE%\.miga\update-keys\miga-upd-2026a.pk8 --key-id miga-upd-2026a ^
  --apk Build\update-stage1\MIGA-1.3.19-qa.apk ^
  --signer-sha256 d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04 ^
  --version-code 25 --version-name 1.3.19-qa ^
  --url https://45.90.16.221/update/qa/MIGA-1.3.19-qa.apk --sequence 1 --channel qa ^
  --notes-file Build\update-stage1\notes-1.3.19.txt ^
  --out Build\update-stage1\manifest-1.3.19-qa.json
```

## 5. Сборка

Окружение (обязательно, иначе Android SDK не находится — `local.properties` в
репозитории нет):

```powershell
$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
$env:ANDROID_SDK_ROOT = $env:ANDROID_HOME
```

`gradlew.bat` в этом репозитории обёрнут в `gradle-run.ps1` (временный
workspace + копирование артефактов в `Build/android`). В этой сессии удаление
workspace падало (`Remove-Item` на `built_in_kotlin/…class`), поэтому сборка
запускалась напрямую с фиксированным workspace:

```powershell
$env:MIGA_ANDROID_WORKSPACE = "D:\miga-dev\Build\.work\update-stage1"
New-Item -ItemType Directory $env:MIGA_ANDROID_WORKSPACE -Force | Out-Null
cd D:\miga-dev\miga_android
.\gradlew.bat -p D:\miga-dev\miga_android --offline `
  --project-cache-dir "$env:MIGA_ANDROID_WORKSPACE\cache" `
  "-Pkotlin.project.persistent.dir=$env:MIGA_ANDROID_WORKSPACE\kotlin" `
  :app:testDebugUnitTest --console=plain
```

QA-сборка (release-тип, `-qa`, локальный источник для стенда, admin-assets):

```powershell
python miga_server\build-admin-bundle.py --server Build\miga_server-portable `
  --server-sha256 091232e15bce2d226c64f554f5bea394621a116f5a688d87c25f77781b353a92 `
  --assets-dir Build\update-stage1\admin-assets

$env:MIGA_ANDROID_WORKSPACE = "D:\miga-dev\Build\.work\update-stage1"
cd D:\miga-dev\miga_android
.\gradlew.bat -p D:\miga-dev\miga_android --offline `
  --project-cache-dir "$env:MIGA_ANDROID_WORKSPACE\cache" `
  "-Pkotlin.project.persistent.dir=$env:MIGA_ANDROID_WORKSPACE\kotlin" `
  :app:assembleRelease -PmigaQaRelease=true -PmigaUpdateLocalSource=true `
  "-PmigaAdminAssets=D:\miga-dev\Build\update-stage1\admin-assets" --console=plain
```

Подпись QA debug-сертификатом (как у опубликованного 1.3.18-qa):

```powershell
$apksigner = "$env:LOCALAPPDATA\Android\Sdk\build-tools\36.0.0\apksigner.bat"
& $apksigner sign --ks "$env:USERPROFILE\.android\debug.keystore" `
  --ks-key-alias androiddebugkey --ks-pass pass:android --key-pass pass:android `
  --out Build\update-stage1\MIGA-1.3.19-qa.apk `
  Build\.work\update-stage1\app\outputs\apk\release\app-release-unsigned.apk
& $apksigner verify --print-certs Build\update-stage1\MIGA-1.3.19-qa.apk
```

`assembleRelease` выполняет `lintVitalRelease` и R8 (`isMinifyEnabled=true`).
Без `-PmigaAdminAssets` release-сборка намеренно падает
(`verifyAdminReleaseAssets`).

## 6. Артефакты

| Артефакт | Путь | Размер | SHA-256 |
|---|---|---|---|
| QA APK 1.3.19-qa | `Build/update-stage1/MIGA-1.3.19-qa.apk` | 19 270 363 | `2c6adda07fc0e66234f90f64326e25d9f5af08134d6ba9fc7562da21a05ab3f0` |
| неподписанный release | `Build/.work/update-stage1/app/outputs/apk/release/app-release-unsigned.apk` | 19 254 768 | — |
| подписанный манифест (стенд) | `Build/update-stage1/manifest-1.3.19-qa.json` | 1 339 | `9e4f2ff154f979949f63cd494011274534ec2470940493b11c3777d719ab9177` |
| payload манифеста | `Build/update-stage1/payload-1.3.19-qa.bin` | — | `fbcb35cf1578527ae673c00b3cd835d20493ed1f6a78b64cc400a06e36004104` |
| badging APK | `Build/update-stage1/apk-badging.log` | — | — |

APK (badging): `package: name='org.miga.android' versionCode='25'
versionName='1.3.19-qa'`, `targetSdkVersion:'37'`,
`uses-permission REQUEST_INSTALL_PACKAGES`, receiver
`org.miga.android.update.UpdateInstallReceiver` в манифесте APK,
`FLAG_DEBUGGABLE` отсутствует.

Сертификат подписи (`apksigner verify --print-certs`):
`C=US, O=Android, CN=Android Debug`,
SHA-256 `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`,
SHA-1 `962e4d46bff08ba618af334e6deb84d41ff55ec8` — совпадает с опубликованным
1.3.18-qa (`Build/release-1335/android-signing.log`), значит обновление
24 → 25 сохранит данные (та же подпись).

Подпись стендового манифеста проверена пинованным ключом:
`java UpdateTool.java verify --envelope Build\update-stage1\manifest-1.3.19-qa.json
--spki %USERPROFILE%\.miga\update-keys\miga-upd-2026a.spki.der` →
`signature_valid = true`.

## 7. Тесты

```
:app:testDebugUnitTest — BUILD SUCCESSFUL, 260 тестов, 0 падений
(из них 61 новый в org.miga.android.update)
```

Покрыто: canonical-запись/порядок ключей/экранирование/NFC; отказ на дублях
ключей, `null`, дробные числа, ведущие нули, хвостовые данные, глубокая
вложенность, >64 ключей, неканонический ключ; строгий base64 (пробелы, padding);
подпись (чужой ключ, P1363, изменённый payload, dual-signing); `UPD_CANONICAL`
даже при валидной подписи; `UPD_SEQUENCE`, `UPD_EXPIRED`, `UPD_NOT_YET`
(два случая), `UPD_CHANNEL`, `UPD_SCHEMA` (лишнее поле, чужой product, дубль,
float, null), `UPD_DOWNGRADE`, `UPD_APPLICABILITY` (min_supported, minSdk),
`UPD_APK_SIGNER`, `UPD_PLATFORM`, `UPD_REVOKED` (revoked и revoked_releases),
`UPD_KEY_REVOKED`, `UPD_KEY_UNKNOWN`, `UPD_ENVELOPE` (schema, размер),
`UPD_BASE64`, `UPD_URL` (http, чужой хост); identity APK (пакет, versionCode,
несколько подписантов, чужой подписант, debuggable, minSdk, downgrade);
`SequenceGuard` (максимум из двух хранилищ, строгая монотонность); golden-конверт
против production-pin и отказ чужого trust store.

Логи: `pult-artifacts/update-implementation/android-update-tests.log`,
`.../android-release-build.log`, `.../baseline-android-tests.log` (базовый прогон
до изменений: 199 тестов, PASS).

## 8. Проверка APK на стенде (локальный источник)

1. Установить `Build/update-stage1/MIGA-1.3.19-qa.apk` (versionCode 25) или
   предыдущий 1.3.18-qa (24) на AVD `MigaStage0Updater` (Codex, ADB 5086).
2. Положить на устройство `manifest-1.3.19-qa.json` и APK.
3. «О приложении» → «Выбрать манифест из файла» → «Выбрать APK из файла» →
   «Обновить до 1.3.19» → «Скачать и установить» → системный диалог.

При старте с 1.3.18-qa (24) манифест проходит все проверки; при старте с 1.3.19
(25) verifier вернёт `UPD_DOWNGRADE`, что и является ожидаемым отрицательным
тестом.

## 9. BLOCKED / не проверено

| Что | Почему | Что нужно |
|---|---|---|
| Системный диалог `PackageInstaller`, `STATUS_PENDING_USER_ACTION`, `SUCCESS`, `FAILURE_ABORTED` в рантайме | по указанию координатора рантайм на эмуляторе не автоматизировался; системный диалог и отмена **уже подтверждены Codex** на опубликованном 1.3.18-qa (`Build/stage0-codex-followup/android-cancel.log`, `android-native-final.log`) | один прогон на AVD по §8 |
| HTTPS-загрузка с `45.90.16.221/update/qa/manifest.json` | Stage 1 ничего не публикует; реальный сервер обновлений отсутствует | публикация манифеста + APK на стенде, прогон `check()` |
| Возврат из системного экрана «неизвестные источники» и продолжение установки | требует устройства | прогон A-05/A-06 |
| Остановка/восстановление туннеля вокруг установки | код есть, устройство не использовалось | прогон с активным VPN |
| Сохранность данных при обновлении той же подписью | Stage 0 PASS (Codex), эта сборка апгрейд не выполняла | прогон 24→25 |
| `lintRelease` (полный), `connectedAndroidTest` | не запускались | `:app:lintRelease`, инструментальные тесты |
| Подпись release-ключом (Gate 2), stable-канал | вне Stage 1 | решение заказчика |

Ограничения, зафиксированные в коде: allowlist хоста — только `45.90.16.221`
(домена нет); artifact URL обязан быть HTTPS/443; локальный источник файлов
включается только `BuildConfig.DEBUG` или `-PmigaUpdateLocalSource=true`;
`FLAG_DEBUGGABLE` в обновляемом APK запрещён (поэтому debug-APK не может быть
целью обновления — стенд использует release-тип, подписанный debug-сертификатом).
