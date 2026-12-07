# TESTER-ANDROID-PLAN — Stage 1, цикл от `595c5af` (round 4, root AVD)

Дата: **2026-12-07 23:55 MSK**. Роль: Android tester. База цикла:
`595c5af0083c569dfd28c971551c4cfd65a3a818`.
Статус: **ROUND 4 / ROOT AVD RUN.** Exact APK `9EA16EB8…` (v27/1.3.21-qa,
**v2**, Android Debug) установлен через HTTPS updater и штатный
`PackageInstaller` на userdebug AVD с системным тестовым CA. A4-01…A4-06,
A4-08, A4-10 — PASS. A4-07 — **PARTIAL/BLOCKED**: signed `revoked:true`
принят и аннулирует cached install, но cancel→retry на новом коде требует
target >27; отдельный signed v28 не предоставлен. План предыдущего цикла:
[TESTER-ANDROID-PLAN-ROUND3.md](TESTER-ANDROID-PLAN-ROUND3.md).

Работа только в `D:\miga-dev`; Android — только AVD (не физический телефон).
Код, MSP, сайт, `master`, VPS, DNS, сертификаты и телефон **не меняются**.
Play Protect и проверка установки **не отключаются**. Финальный APK ставится
только через встроенный updater и штатный `PackageInstaller`; `adb install`
финального APK запрещён. Финальный HTTPS-путь проверяется **без local import**
(без выбора manifest/APK из файла).

---

## 1. Входы нового цикла и блокирующие зависимости

| Вход | Требование | Статус на 21:35 |
|---|---|---|
| `FREEZE_SHA` | SHA финального коммита цикла от `9c2aa46` | **PENDING** |
| new APK | путь, размер, SHA-256; `applicationId=org.miga.android`; `versionCode > 25`; `versionName`; не debuggable; `REQUEST_INSTALL_PACKAGES`; v2/v3 | **PENDING** (старые `6C1D…` и `D5D3…` не считать новыми) |
| подпись new APK | тот же QA debug cert, что у baseline 25 (`d35c82d7…`), либо документально совместимый ключ | **PENDING**; release-ключ Android отсутствует |
| final HTTPS manifest | подписан, sequence выше текущего, `payload.android` = new APK (SHA/размер/versionCode/Name/signer), URL — HTTPS | **PENDING**; текущий `final-site` seq26 (`A10FBFF4…`) ссылается на **старый** APK `6C1D…` |
| HTTPS stand | URL и TLS-сертификат, которому доверяет **AVD**, а не только Windows VM | **частично**: `serve.py` слушает 18443, но leaf подписан тестовым CA `MIGA Stage0 Offline Test CA`; доверие AVD не подтверждено |
| revoked:true test manifest | отдельный подписанный `revoked:true` без platform-блока, sequence > текущего, HTTPS URL; нужен для регрессии cancel→retry | **PENDING** |
| baseline 25 | `MIGA-1.3.19-qa-baseline.apk`, SHA `d95a9fdf76e2cfd07e047e1db0eff2e88e628ee111a7c0169a2e59d907b40720`, cert `d35c82d7…` | **есть** |
| AVD | `MigaStage0Updater`, API 34; Play Protect включён | **есть**, сейчас не запущен |

**Правило:** без new APK SHA, подписанного HTTPS-манифеста под него и
подтверждённого TLS-доверия AVD запуск не начинается — это **BLOCKED** с
конкретной зависимостью, не PASS. Local import, `adb install` final, отключение
Play Protect, установка старого APK или «похожего» пакета приёмкой не являются.

---

## 2. HTTPS-стенд и TLS: что именно проверяется

1. Стенд: `tools/update-publish/serve.py --root final-site --port 18443`,
   сертификат `Build/stage0-https-strict/keys/leaf.pem` (SAN `localhost`,
   `10.0.2.2`), CA `Build/stage0-https-strict/client/root-ca.pem`
   (`MIGA Stage0 Offline Test CA`).
2. На AVD URL должен быть доступен через `adb reverse tcp:18443 tcp:18443`
   (тогда `https://localhost:18443/update/manifest.json` попадает на host) или
   через `10.0.2.2`; `UpdateNetwork` разрешает localhost/10.0.2.2 и порт 18443
   только при `UPDATE_LOCAL_SOURCE=true`, но TLS проверяется **платформенным**
   trust manager (`UpdateNetwork.kt:14-17,126-153`).
3. AVD — production build без root. Пользовательский CA для targetSdk 37 без
   `networkSecurityConfig` приложением не доверяется. Если AVD не доверяет
   тестовому CA, а публично доверенного сертификата нет — **BLOCKED:
   dependency = trusted TLS certificate/CA for AVD**. Local import как обход
   запрещён.
4. Признак PASS для HTTPS: приложение без выбора локальных файлов делает
   `GET /update/manifest.json`, получает 200, показывает версию из **нового**
   манифеста; в `logcat` нет `UPD_TLS`/`UPD_FETCH`; в логе стенда есть запрос
   с AVD; манифест SHA/sequence совпадают с ожидаемыми.
5. Проверка `miga-update verify` (host) и `aapt2/apksigner` — только
   read-only; они не заменяют TLS-проверку с AVD.

---

## 3. Подпись baseline/target

- Baseline 25 подписан QA debug cert:
  `d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04`.
- New APK должен иметь **тот же** сертификат (или совместимый upgrade-ключ,
  подтверждённый владельцем). Иначе `PackageManager` отклонит обновление
  `INSTALL_FAILED_UPDATE_INCOMPATIBLE`; данные при удалении/переустановке
  теряются. Это не PASS и не «особенность AVD».
- Проверка до установки: `aapt2 dump badging` (versionCode/Name, package,
  REQUEST_INSTALL_PACKAGES, не debuggable), `apksigner verify --print-certs`
  (v2/v3, SHA-256 cert), сравнение с baseline; SHA APK = `payload.android.sha256`.
- Если new APK подписан другим ключом/без подписи — **BLOCKED** с зависимостью
  «совместимая подпись baseline/target»; установка поверх 25 не выполняется.

---

## 4. Матрица round 2

| ID | Сценарий | PASS | FAIL / BLOCKED |
|---|---|---|---|
| **A4-01** | Identity new APK + baseline/target signature | exact SHA/размер/versionCode>25/Name/package; cert = baseline; v2/v3; manifest binding | mismatch/другой ключ/старый APK → FAIL или BLOCKED (подпись) |
| **A4-02** | Final HTTPS manifest, **no local import** | приложение само делает HTTPS GET; 200; sequence/версия из нового манифеста; в UI нет local-source выбора | TLS/fetch error, local import, старый manifest → FAIL/BLOCKED (стенд) |
| **A4-03** | Permission gate + stock `PackageInstaller` | `REQUEST_INSTALL_PACKAGES=deny` → «Открыть настройки» → allow; системный диалог `Update`; exact APK | обход permission/`adb install`/другой APK → FAIL |
| **A4-04** | Confirm success | установлен exact new APK; versionCode/Name; installed `base.apk` SHA = new SHA; `firstInstallTime` сохранён; данные (тема) целы | Play Protect reject, неверная версия/хеш, потеря данных → FAIL |
| **A4-05** | Cancel | системный `Cancel`; остаётся 25; данные/тема целы; сообщение об отмене; повтор доступен | версия/данные изменились → FAIL |
| **A4-06** | Play Protect | проверка включена; reject → сохранить system log, SHA APK, version after, FAIL | отключение проверки/обход → FAIL; нет стенда → BLOCKED |
| **A4-07** | **Cancel → signed `revoked:true` → Retry → old APK не передаётся** | после Cancel подменить HTTPS-манифест на подписанный `revoked:true` (sequence выше); нажать «Повторить»; **PackageInstaller не открывается**, старый APK/сессия не передаются; UI revoked/paused; версия 25; artifact удалён; logcat без `beginInstall`/session | открылся PackageInstaller / старый APK установлен / старый artifact переиспользован → **FAIL**; нет signed revocation-манифеста/HTTPS → **BLOCKED** |
| **A4-08** | Pause survives restart (опц. B2) | после A4-07 force-stop/restart: пауза активна, установка из кэша запрещена | пауза потеряна → FAIL |
| **A4-09** | **Stale permission screen after success** | после успешной установки/возврата из Settings старый экран `NEEDS_PERMISSION` не появляется; UI показывает success/new version; permission screen очищен | stale permission screen, повторный запрос или старый APK → FAIL; success недостижим (Play Protect) → **BLOCKED** |
| **A4-10** | Installed artifact | `pm path`/`dumpsys`/SHA установленного `base.apk` = new SHA | baseline/другой APK → FAIL |

### 4.1. Детально A4-07 (главная регрессия)

Последовательность:

1. baseline 25 + тема «Тёмная»; открыть обновление через HTTPS, дождаться
   нового релиза; системный диалог `PackageInstaller`.
2. Нажать **Cancel**; зафиксировать 25/данные; приложение показывает
   «Повторить» (кэшированный artifact).
3. Опубликовать/подменить **HTTPS**-манифест на подписанный `revoked:true`
   (`payload.revoked=true`, **без** `windows`/`android` блока платформы) с
   `sequence >` текущего; дождаться, что стенд отдаёт его.
4. **Дать приложению принять новый манифест**: нажать «Проверить обновления»
   (check), при необходимости — force-stop/restart и снова check. Это
   обязательный шаг B1/B2: `retry()`/`confirmDownload()` используют
   **кэшированный** manifest и сами по себе не перечитывают HTTPS; без check
   новый `revoked:true` приложению неизвестен. Зафиксировать `pauseSequence`
   и UI «приостановлено/отозвано»; artifact/verified/pending должны быть
   аннулированы.
5. Нажать **«Повторить»** (именно retry кэшированного artifact; если UI
   предлагает «Продолжить установку» — этот контрол). Ожидание: установка не
   начинается.
6. PASS: после Retry **PackageInstaller не появляется**, старый APK не
   передаётся; версия 25; artifact отсутствует; UI paused/revoked; logcat без
   `PackageInstallerSession`/`commit`/`beginInstall`, с `UPD_REVOKED`/
   `pauseSequence`/`RETRY_CACHED`.
7. Отдельно фиксируется вариант «Retry **без** check»: если приложение в этом
   варианте передаёт старый APK — это **FAIL/BLOCKED по продукту** (нельзя
   принимать кэш за отсутствие нового манифеста), но он не подменяет
   обязательный сценарий 3–6. PASS по A4-07 требует явного доказательства,
   что revoked:true был принят до Retry.

Если после Retry открывается PackageInstaller или устанавливается старый APK —
**FAIL A4-07**, независимо от того, что манифест был revoked.

### 4.2. Детально A4-09 (stale permission)

1. На baseline 25 включить `REQUEST_INSTALL_PACKAGES=deny`; открыть HTTPS
   обновление; получить permission screen/«Открыть настройки».
2. Разрешить установку, вернуться; выполнить успешную установку exact APK
   (если Play Protect позволяет).
3. После success/relaunch: старый permission screen не должен оставаться или
   всплывать повторно; UI — новая версия/success; `dumpsys` версия new.
4. Если Play Protect отклоняет new APK, success-ветка **BLOCKED** с
   зависимостью «Play Protect policy/allow для final APK»; stale-permission
   PASS не выдумывается.

---

## 5. Play Protect

- Не отключать `package_verifier_enable`, не менять настройки Play Protect,
  не ставить APK через `adb install`, не подменять пакет.
- Если Play Protect/VerifyApps отклоняет new APK: сохранить **полный system
  logcat**, filtered log, SHA APK (host+device), `dumpsys package` с версией
  после отказа, UI XML/PNG, `version-after-reject.json`; итог **FAIL A4-04/A4-06**.
- Если reject блокирует success-сценарии (A4-04/A4-09), они **BLOCKED** по
  зависимости Play Protect, а не PASS.
- Если стенд/подпись недоступны до запуска — **BLOCKED** с зависимостью; не
  заменять local import или старым APK.

---

## 6. Данные и версия

- Маркер данных: тема «Тёмная» (persisted setting) до обновления; после
  Cancel/Play Protect reject/success — «Тёмная» должна сохраниться.
- `firstInstallTime` до/после success — одинаковый (обновление, не
  переустановка); `lastUpdateTime` меняется.
- Версия: до — 25 / 1.3.19-qa; после успеха — new versionCode/Name; после
  cancel/revoked/Play Protect — 25.
- Установленный `base.apk` SHA после success = SHA new APK; после cancel/refuse
  = baseline SHA.

---

## 7. Evidence layout

Корень нового цикла: `pult-artifacts/update-implementation/evidence/final-round4/android/`.

- `00-inputs/` — freeze, new APK SHA/size/badging/certs, baseline SHA/certs,
  HTTPS manifest SHA/payload/sequence, URL, `miga-update verify`, TLS trust.
- `01-avd/` — AVD, `adb reverse`, verifier settings, environment.
- `02-baseline/` — install 25, package state, installed SHA.
- `03-data/` — theme dark before.
- `04-https/` — update screen without local import, server access log, 200,
  sequence/version UI, no local picker.
- `05-permission/` — deny/allow, settings, system dialog.
- `06-cancel/` — cancel UI, version 25, data.
- `07-revoked-retry/` — revoked:true manifest SHA/URL, UI before/after Retry,
  logcat, package 25, installed SHA, artifact absence, no PackageInstaller.
- `08-success/` — confirm, system dialog, logs, installed SHA, version, data,
  stale-permission UI.
- `09-playprotect/` — prompt/verdict/system log/hash/version if reject.
- `90-result/` — `RESULT.md`, `result.json`, `SHA256SUMS.txt`.

---

## 8. Порядок round 2 после SHA APK

1. Получить `FREEZE_SHA`, new APK, final HTTPS manifest (new APK), URL,
   revoked:true manifest, подтверждение подписи baseline/target.
2. Проверить SHA/identity/подпись/manifest binding; зафиксировать TLS-доверие
   AVD (`adb reverse`, app HTTPS GET). Если TLS-доверия нет — BLOCKED.
3. Восстановить AVD, baseline 25, тема «Тёмная».
4. A4-01/02: HTTPS-манифест без local import; 200/sequence/version.
5. A4-03/04/05: permission, PackageInstaller confirm, cancel.
6. A4-07: cancel → signed revoked:true → Retry → old APK не передан.
7. A4-09: success + stale permission (если Play Protect позволяет).
8. A4-06: Play Protect reject evidence, если блокирует.
9. `RESULT.md`/`result.json`/`SHA256SUMS`; PASS только по первичке.

---

## 9. Текущий статус и зависимости

- План: **обновлён** (этот файл).
- Новый APK: **PENDING**; старые `6C1D…`/`D5D3…` не являются новым пакетом.
- Финальный HTTPS-манифест под новый APK: **PENDING**; текущий seq26
  (`A10FBFF4…`) ссылается на старый `6C1D…`.
- `revoked:true` signed manifest: **PENDING**.
- TLS-доверие AVD к тестовому CA: **PENDING/проверить**; при отсутствии —
  BLOCKED dependency.
- Совместимая подпись baseline/target: **PENDING**; release-ключ отсутствует.
- Play Protect: включён; ожидается возможный reject QA APK; success-сценарии
  будут BLOCKED/FAIL по факту.

**До появления этих входов runtime не запускается; PASS/BLOCKED не
выдумывается.**

---

## 10. Round 2 preflight (2026-12-07 22:10 MSK) — BLOCKED

Final APK `9EA16EB8…` v27/1.3.21-qa identity, manifest binding (served seq29
`C970…`, lead seq28 `49E4…`; both bind the APK) and cert (`d35c82d7…`) —
**PASS**. HTTPS path is **BLOCKED**: app «Проверить обновления» without local
import returned «Нет подключения к интернету»; server received no GET; TCP
reverse works; AVD system CA store (134 roots) lacks the stand test CA
`MIGA Stage0 Offline Test CA`; app targetSdk 37 has no networkSecurityConfig
and uses platform trust. Root/system CA install is not possible on the
production AVD. PackageInstaller/Play Protect/confirm/cancel/data/version and
the revoked:true Retry regression were not reached. `revoked:true` manifest is
also unavailable.

Evidence: `evidence/final-round4/android/manual-9ea16eb/` (`RESULT.md`,
`result.json`, `02-https/`). Dependency: trusted TLS certificate/CA for AVD;
signed revoked:true manifest; exact intended manifest sequence (28 vs 29).

---

## 11. Round 4 root-AVD run (2026-12-07 23:55 MSK) — PASS, A4-07 partial

### 11.1. Что изменено в окружении

Production AVD `MigaStage0Updater` (user, `adb root` denied) заменён на
**userdebug** AVD `MigaStage0UpdaterRoot` (API 34, `google_apis/x86_64`,
`ro.build.type=userdebug`, `ro.debuggable=1`, запуск с `-writable-system`).
Тестовый CA `MIGA ACL Fix Test CA` (SHA-256
`12E57AA787AA8829132EBC8D5F9D99393EE203638658E452E68F16AB188DC9DE`)
установлен в system trust store как `68593eef.0`; Conscrypt APEX CA store
`/apex/com.android.conscrypt/cacerts` также содержит CA. `adb root` +
`adb remount`; TLS **не отключался**, Play Protect/verifier **не отключались**.
Стенд: `https://localhost:18443/update/manifest.json`, `adb reverse
tcp:18443 tcp:18444`, test root `Build/round4-test-site` (финальный
`final-site` не менялся).

### 11.2. Входы

- APK: `release-android-round4/MIGA-1.3.21-qa.apk`, 19 293 432 B,
  SHA-256 `9EA16EB8980100816C8ED2E215CE005776138A7D30FD4ADA22BEFA044A760766`.
- `apksigner`: **v2=true, v3=false, v3.1=false**; `CN=Android Debug`;
  cert SHA-256 `d35c82d7…`, совпадает с baseline 25. Это **v2**, не v3-only.
- Signed test manifest seq100/1002 (Android block = exact APK) и signed
  `revoked:true` seq1001 (без platform block). Final-site seq41 —
  **windows-only**, для Android-пакета не использовался.

### 11.3. Результаты

| ID | Итог | Первичка |
|---|---|---|
| A4-01 | **PASS** | SHA/размер/versionCode 27/Name 1.3.21-qa/package/cert/v2; manifest binding |
| A4-02 | **PASS** | без local import: HTTPS GET 200, UI «Доступна версия 1.3.21-qa» |
| A4-03 | **PASS** | appops deny → «Открыть настройки» → allow; системный `com.google.android.packageinstaller` |
| A4-04 | **PASS** | `Update` → versionCode 27/1.3.21; installed `base.apk` SHA = `9EA16EB8…`; `firstInstallTime` 20:16:32 сохранён; тема «Тёмная» цела |
| A4-05 | **PASS** | `Cancel` → versionCode 25/1.3.19; тема «Тёмная»; сообщение об отмене |
| A4-06 | **PASS** | verifier `null` (default enabled), `verifier_verify_adb_installs=0`; reject не было; установка разрешена |
| A4-07 | **PARTIAL / BLOCKED** | signed seq1001 принят на v27: `signed pause recorded seq=1001; cached install invalidated`; повторный check — paused, PackageInstaller не открылся. Cancel→Retry с **target >27** не выполнен: нет signed v28/test target |
| A4-08 | **PASS** | pause пережил force-stop/restart; UI «Обновления приостановлены подписанным манифестом» |
| A4-09 | **NOT RUN** | stale permission после success не проверялся (success достигнут, но отдельный сценарий не выполнен) |
| A4-10 | **PASS** | `pm path` + SHA установленного `base.apk` = `9EA16EB8…` |

### 11.4. Точная зависимость A4-07

Для cancel→signed revoked→Retry на **новом коде** нужен подписанный target
APK с `versionCode > 27` (v28/test) и манифест под него. Без target приложение
v27 не создаёт cached artifact, который можно отменить и затем Retry;
подмена на revoked seq1001 проверена отдельно и **не передаёт** cached install.
Если достаточно доказать pause/invalidation без cancel→retry, A4-07 можно
зачесть частично; для полного PASS нужен v28/test target.

### 11.5. Evidence

`pult-artifacts/update-implementation/evidence/final-round4/android/manual-9ea16eb/root-avd/`

- `00-inputs/` — APK SHA/badging/apksigner (v2), test manifests.
- `03-https/` — available UI, screenshot.
- `04-cancel/` — cancel XML/PNG, package 25.
- `05-confirm/` — system dialog, installed 27, installed SHA, UI version/theme.
- `06-revoked/` — signed seq1001, pause UI, invalidation log, pause after restart.
- `06-playprotect/` — verifier settings.
- `90-result/RESULT.md`, `result.json`, `SHA256SUMS.txt`.
