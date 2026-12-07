# JUDGE — Stage 1 автономного обновления MIGA

Судья Stage 1. Дата: 2026-12-07. Ветка `update-mechanism-stage1`, HEAD `5c78213`. Прочитаны `BRIEF.md`, `ARCH-A-SECURITY.md`, `ARCH-B-PRODUCT.md`, `DESIGNER-UX.md`, `DEVELOPER-TOOLS.md`, `DEVELOPER-WINDOWS.md`, `DEVELOPER-ANDROID.md`, `REVIEWER.md`, `REVIEWER-RECHECK.md`, `FINAL-REPORT.md`. Код, MSI, APK, сайт и `.git` не менял; писал только этот файл.

**Важно:** `FINAL-REPORT.md` перезаписан (commit `4ecfcae`, status «conditional no-go»), `TBD` в нём больше нет. Вердикт ниже всё равно опирается на артефакты и первичные логи, а не на отчёт.

## 1. Вердикт

Stage 1 — **связный прототип механизма, но не merge-ready**. Архитектура реализована: MSI + immediate CA, подписанный combined-манифест, Android verifier + `PackageInstaller`, publisher/CLI. P0-находки F-01/F-03/F-04/F-13/F-28/F-31 закрыты; F-02 — partial (provenance F-29/F-30); F-11 — сеть/URL. Combined-манифест seq10 `261e7f73…` проверен **мной** для Windows и Android (exit 0), tools 46/46, Android 260/260 после смены пинов/золотого конверта (14:29:47), Windows GUI собран, 20 updater-тестов в логе.

Но **релизного MSI нет**: `6F9DCEC6…` — STRUCT-ONLY (внутри upstream `miga_server` 15 144 512 байт и рантайм 10.0.13), поэтому сценарий «полный MSI» не может быть PASS. CA runtime, Android runtime 24→25, MSP, Kaspersky и VPN-трафик не проверены. P1 F-06/F-07/F-09 остаются в привилегированном пути, F-05 Android/F-08/F-11 — в продуктовом. **Codex: не merge в `master`; ветку передать на VM/AVD-приёмку.**

## 2. Матрица сценариев

Обозначения: **PASS** — измерено в этой ветке или воспроизведено судьёй; **PASS (Stage 0)** — измерено на Stage 0/Codex и принято только как доказательство механизма, не как приёмка Stage 1; **BLOCKED** — нет первичного результата, указан последний шаг; **FAIL** — измеренный отказ/нарушение release-условия.

### 2.1. Windows

| ID | Сценарий | Статус | Первичное доказательство | Что осталось |
|---|---|---|---|---|
| W1 | Полный MSI 1.3.35 → 1.3.36 поверх установки, данные | **BLOCKED** (и **FAIL** как release-артефакт) | [msi-inspect](packages/msi-inspect.txt): ProductVersion 1.3.36, CA есть; но File table MSI: `miga_server` 15 144 512 байт, `coreclr` 10.0.1326.50504 — STRUCT-ONLY (F-29). Установки в VM нет. | Собрать релизный MSI (сервер 1.3.36 + рантайм 10.0.14), прогнать W1 в elevated VM. |
| W2 | CA wait/relaunch в сессии пользователя | **BLOCKED** | [msi-inspect](packages/msi-inspect.txt): `UpdateSignal` seq 1397, `UpdateWaitForGui` 1398, `UpdateRelaunch` 6601, type 1/1/65; [UpdateCA.cpp](../../MigaInstaller.Wix/UpdateCA.cpp) (WaitTimeoutMs, строка 21). Runtime-результата `Test-UpdateCA.ps1` нет; per-user harness ставит relaunch `Before=InstallFinalize`, продукт — `After`. | Прогнать harness в VM (normal/timeout), затем W2 на релизном MSI; замерить время до `UpdateSignal`. |
| W3 | Cancel / error / rollback / `3010` | **PASS (Stage 0) / BLOCKED (Stage 1)** | [S6Cancel](../../Build/stage0-win-codex/bridge/results/S6Cancel.json): 1602, версия/служба/хэши сохранены; [fail-rollback](../update-council/stage0/evidence/fail-rollback.json): 1603, версия 1.3.34, config-хэш сохранён; [S6Progress](../../Build/stage0-win-codex/bridge/results/S6Progress.json): `/qb!` → 3010, ARP 1.3.35, app/service-хэши новые, `WinDivert64.sys` не изменён. На Stage 1 MSI не повторено. | Прогнать S6Cancel/S6Forced/S6Progress на релизном MSI с новым CA. |
| W4 | Вторая сессия Windows | **BLOCKED** | [S5-two-sessions](../../Build/stage0-win-codex/bridge/results/S5-two-sessions.txt) фиксирует только две сессии (`pultqa` session 1, `stage0qasecond` session 2); JSON/лога отказа обновления нет. Preflight-код есть, но не исполнялся. | Запустить update при MIGA во второй сессии; ожидать отказ до выхода GUI либо 1603/3010; зафиксировать. |
| W5 | MSP 1.3.35 → 1.3.36 | **BLOCKED** | [DEVELOPER-WINDOWS](DEVELOPER-WINDOWS.md): нет `.wixpdb` 1.3.35, `WIX0246 No transforms`; `UpdateOptions.UseMsp=false`. | Собрать baseline с `/p:DebugType=full`, сохранить `.wixpdb`; либо официально оставить MSP вне Stage 1 (full MSI fallback). |
| W6 | WinDivert: остановка/восстановление, неизменность | **PASS (Stage 0 S2) / BLOCKED (Stage 1/MSP)** | [S2-result](../update-council/stage0/evidence/S2-result.json): `MigaClient`/`WinDivert` остановлены, `msi_exit=0`, ARP 1.3.35, app/service-хэши новые, `WinDivert64.sys` = `8DA08533…`; [S6Progress](../../Build/stage0-win-codex/bridge/results/S6Progress.json) — тот же хэш после 3010. | Повторить на Stage 1 MSI; проверить MSP не перезаписывает `.sys`. |
| W7 | Defender/Tamper Protection | **PASS (Stage 0 partial) / BLOCKED (Stage 1)** | [S7](../../Build/stage0-win-codex/bridge/results/S7.json): Defender `AntivirusEnabled/RealTimeProtection/TamperProtected=true`, событий нет, `msi_exit=0`, dummy GUI в session 1. Это CA-enabled тест, не продуктовый MSI. | Повторить на релизном MSI; проверить CA-файл и `msiexec` на ложные срабатывания. |
| W8 | Kaspersky + реальный VPN-трафик | **BLOCKED** | Артефакта нет; [FINAL-REPORT](FINAL-REPORT.md) W10 — «no license/VM artifact». | VM с Kaspersky, активный туннель до/после, capture трафика, события AV. |

### 2.2. Android

| ID | Сценарий | Статус | Первичное доказательство | Что осталось |
|---|---|---|---|---|
| A1 | Та же подпись, обновление, данные | **PASS (Stage 0) / BLOCKED (Stage 1 24→25)** | [android-native-final](../../Build/stage0-codex-followup/android-native-final.log): `native_install=PASS upgrade=23-to-24`, SHA-256 `756733…`, named list виден, `post_update_udp_echo=PASS`. Финальный APK `4FF52AF5…` — code25, сертификат `d35c82d7…`, v2. | Установить 1.3.19-qa (25) поверх 1.3.18-qa (24) через in-app updater, проверить DataStore/списки/UDP. |
| A2 | Системный диалог / permission / cancel | **PASS (dialog/cancel Stage 0) / BLOCKED (permission + Stage 1)** | [android-native-final](../../Build/stage0-codex-followup/android-native-final.log) — системный диалог и установка; [android-cancel](../../Build/stage0-codex-followup/android-cancel.log) — `native_cancel=PASS`, APK/данные целы. Permission «неизвестные источники» и `STATUS_*` нового кода не исполнялись. | AVD/устройство: `canRequestPackageInstalls=false`, возврат из настроек, отмена, `PENDING_USER_ACTION`, `SUCCESS`, `FAILURE_*`, смерть процесса. |
| A3 | Чужой подписант | **PASS (Stage 0 + unit)** | [android-results](../update-council/stage0/evidence/android-results.txt): другой ключ `0c67069f…` → `INSTALL_FAILED_UPDATE_INCOMPATIBLE`; в Stage 1 `ApkIdentityTest` (9) и verifier-тесты. | Повторить на финальном APK 25 с чужим ключом; проверить отказ **до** системного диалога. |
| A4 | VPN вокруг установки | **BLOCKED** | [baseline-tunnel](../../Build/stage0-updater-android/baseline-tunnel.log) — `route-echo=passed` (Stage 0), но установка с активным VPN в Stage 1 не запускалась. | Включить VPN, обновить, проверить остановку/баннер/восстановление, отсутствие потери данных. |
| A5 | QA/stable миграция | **BLOCKED** | Ключи разные (`d35c82d7…` QA, `301235a6…` stable); `REVIEWER-RECHECK`/Gate 2. | Решение заказчика; без release-ключа и экспорта — reinstall-only. |

### 2.3. Metadata

| ID | Сценарий | Статус | Первичное доказательство | Что осталось |
|---|---|---|---|---|
| M1 | Combined-манифест Windows+Android | **PASS** | [final-site/update/manifest](final-site/update/manifest.json) seq10 `261e7f73…`, post-install hashes `96ef4052/04d17f56/8da08533` (F-28 fixed); мой прогон `miga-update verify` с keyring `c2f6bad3…/251c8989…`: `OK windows/msi` и `OK android/apk`, exit 0, artifact hash проверен; [verify-windows](final-site/update/verify-windows.txt), [verify-android](final-site/update/verify-android.txt). | — |
| M2 | Old/expired/not-yet/corrupt | **PASS** | [tools/update-manifest](../../tools/update-manifest/) 46/46 (прогнал сам): stale sequence, expired, not-yet, generated future, bad signature, tampered payload, canonical, P1363, size/hash; [android-tests-final](android-tests-final.log). | — |
| M3 | Replay/sequence | **PASS** | 46/46 + F-04 fixed: sequence пишется после artifact/identity; Windows 20 updater-тестов ([updater-tests-output](../../Build/updater-tests-output.txt)), Android 260. | Проверить повтор после обрыва на реальном клиенте; F-04 остаток — post-download install failure (P2). |
| M4 | Revoked/revocation | **FAIL (client end-to-end)** | Tools-тесты revoked PASS, но F-06 OPEN: [UpdateStateStore.kt](../../miga_android/app/src/main/kotlin/org/miga/android/update/UpdateStateStore.kt) не хранит revoked-список; Android не проверяет `revocation_sequence`; Windows проверяет только `>0`; подпись украденным ключом без `revoked_keys` принимается. | Хранить объединение `revoked_keys` и max `revocation_sequence`, принимать только манифест со всеми отзывами; тест «отозванный ключ подписал новый манифест». |
| M5 | Чужой product/channel/platform/applicability | **PASS** | 46/46; `windows-only on android`/`android-only on windows` = no update; channel/min_supported/minSdk; downgrade. | — |
| M6 | Клиентская интеграция metadata | **PARTIAL/BLOCKED** | 20 Windows updater-тестов (лог `Build/updater-tests-output.txt`), 260 Android; но сетевой путь F-11 не проверен, Windows runtime не в VM. | Прогнать `check()` с HTTPS-стенда на обоих клиентах. |

### 2.4. Local HTTPS / publish

| ID | Сценарий | Статус | Первичное доказательство | Что осталось |
|---|---|---|---|---|
| H1 | Подписанный манифест + пакеты + SHA256SUMS | **PASS** | [final-site/update/SHA256SUMS](final-site/update/SHA256SUMS.txt); manifest `261e7f73…`, MSI `6F9DCEC6…`, APK `4FF52AF5…`; CLI verify обоих контекстов. | — |
| H2 | HTTPS-раздача финального стенда | **PASS** | GET `https://localhost:18447/update/manifest.json` → **200**; sha256 скачанного `261e7f73…` = [final-site/update/manifest.json](final-site/update/manifest.json), совпадает с [SHA256SUMS](final-site/update/SHA256SUMS.txt). Layout `update/` исправлен. | — |
| H3 | Bad root/SAN/signature/redirect | **PASS (Stage 0)** | [host-dotnet](../../Build/stage0-https-strict/host-dotnet.json): valid=true, corrupt/tampered/redirect rejected, untrusted PartialChain, bad SAN NameMismatch; [host-python](../../Build/stage0-https-strict/host-python.json) — without CA/wrong SAN rejected. | Повторить на финальном стенде; H2 уже PASS по 200/хэшу. |
| H4 | Воспроизводимая сборка | **FAIL/PARTIAL** | MSI `6F9DCEC6…` STRUCT-ONLY; два MSI (`05EEC247…` и `6F9DCEC6…`) и два APK (`2C6ADDA0…`/`4FF52AF5…`) в отчётах — F-30; clean-checkout прогона нет. | Один прогон, один артефакт, хэш после сборки; убрать расхождение provenance. |

## 3. MSI + CA против helper

**Решение остаётся: MSI + immediate CA, helper в Stage 1 не нужен.** Это подтверждается размещением CA (1397/1398 до `InstallValidate`, 6601 после `InstallFinalize`, type 1/1/65) и Stage 0 S3 (normal/timeout, событие, GUI session 1). Helper добавил бы постоянный привилегированный бинарник, ACL/AV/самообновление и новый вектор LPE; пока CA-путь не провален в VM, он не оправдан.

Условие сохранения решения: VM W2 должна показать, что `UpdateRelaunch` после `InstallFinalize` действительно исполняется в elevated per-machine установке, поднимает GUI в session 1 и не оставляет старый процесс. Если CA после `InstallFinalize` не исполняется, GUI не возвращается или доля сбоев >2% — helper становится fallback, но только после отдельного security-review; альтернатива — перенести relaunch в проверенный immediate CA до `InstallFinalize` (не ломая транзакцию) и повторить W2.

## 4. Блокеры и что принять как риск Stage 1

**Блокеры merge/приёмки:**
1. **F-29 / W1:** нет релизного MSI 1.3.36; `6F9DCEC6…` содержит upstream `miga_server` и рантайм 10.0.13. Это не приёмочный артефакт.
2. **W2:** CA runtime на продуктовом MSI не проверен; 30-секундный handshake на 81 МБ не измерен; `UpdateRelaunch` после `InstallFinalize` не подтверждён.
3. **A1/A2/A4:** Android runtime 24→25, permission, callbacks, VPN не проверены; 260 unit-тестов не заменяют устройство.
4. **F-07:** ACL/owner `%ProgramData%\MIGA` только добавляет ACE, MSI не удерживается handle — локальный пользователь может подменить пакет до `msiexec` (LPE в elevated-путь). Это security-блокер.
5. **F-06:** отзыв ключа не переживает перезапуск; Android не проверяет `revocation_sequence` — security-блокер.
6. **F-09:** при частичной остановке службы/драйвера `RestoreTunnel` не вызывается — туннель остаётся выключенным. Блокер до merge.
7. **F-31:** приватные ключи в известных местах отсутствуют (хорошо), но офлайн-бэкап и владелец не подтверждены; без ключа канал не поддерживается. Release-условие.
8. **F-11/F-02 partial:** [final-site/update/payload.json](final-site/update/payload.json) ссылается на `https://localhost:18443/...`, а клиенты разрешают только `45.90.16.221:443`; combined-манифест валиден, но клиенты его не потребят. Нужен тестовый seam/стенд и end-to-end `check()`.

**Можно принять как риск Stage 1 (с письменной фиксацией):**
- **MSP** — вне Stage 1, `UseMsp=false`, full MSI fallback; не блокирует merge, если так и остаётся.
- **Kaspersky + реальный VPN** — не проверены; для Stage 1-прототипа это риск, для public stable — обязательная проверка.
- **Stage 0 reuse** для cancel/rollback/3010/Defender — принято как механизм, но не как приёмка Stage 1; перед merge нужен повтор на релизном MSI.
- **F-05 Android** «нет обновлений» показывается как ошибка, **F-08** падение при недоступном `%ProgramData%`, **F-11** отсутствие тестового seam — P1; их можно закрыть в Stage 1.1, но merge с ними нежелателен. F-05/F-08 — продуктовые, F-11 — проверяемость.

## 5. Рекомендация Codex

**Не merge в `master`.** Ветка `update-mechanism-stage1` (`5c78213`) — кандидат на VM/AVD-приёмку, не на релиз. `FINAL-REPORT` обновлён (commit `4ecfcae`), но его матрица всё ещё описывает runtime как BLOCKED; передавать как финальный acceptance нельзя.

**Windows VM (одноразовый снимок, elevated, Win10 22H2 + Win11):**
1. Собрать релизный MSI с реальным сервером 1.3.36 и рантаймом 10.0.14; зафиксировать SHA-256; не использовать STRUCT-ONLY.
2. W1: 1.3.35 → 1.3.36 с GUI, службой и туннелем; проверить exit 0/3010, ARP, хэши app/service/windivert, `config.json`, возврат GUI.
3. W2: замерить `UpdateSignal`, проверить, что старый GUI завершён до `InstallValidate`, новый — session 1; timeout 1603 без продукта/каталога.
4. W3: `/qb` отмена (1602), `/qb!` (3010), forced 1603 (rollback), 1618, вторая сессия, pending reboot.
5. W7/W8: Defender и Kaspersky, реальный трафик до/после, события AV.
6. Обновить `VerifyPackage.ps1` под новые CA (1397/1398/6601, `Return=check/check/ignore`).

**Android AVD/устройство:**
1. 1.3.18-qa (24) → 1.3.19-qa (25) через in-app updater; системный диалог, данные/списки/UDP.
2. Permission «неизвестные источники» off/on, возврат из настроек, отмена, `PENDING_USER_ACTION`, `SUCCESS`, `FAILURE_*`, смерть процесса.
3. VPN активен до/после; баннер и восстановление; чужой подписант; downgrade; нет места; Play Protect.
4. Сетевой путь: тестовый host/port seam, HTTPS 200, redirect reject, финальный manifest.

**Merge-критерий:** W1/W2 PASS на релизном MSI; A1/A2 PASS на устройстве; F-06/F-07/F-09 закрыты; F-31 подтверждён офлайн-бэкапом; F-11/F-02 end-to-end; F-05/F-08 закрыты или явно приняты; Kaspersky/VPN — до public stable. После этого — повторный recheck и merge.

## 6. Что изменит вердикт

- W2 PASS на релизном MSI и A1/A2 PASS → условный go к merge после P1.
- W2 FAIL (relaunch после `InstallFinalize` не работает/нет GUI) → helper fallback или перенос CA; архитектура меняется.
- W1 показывает старый exe/драйвер или `3010` без совпадения хэшей → fail, не release.
- F-06/F-07/F-09 не закрыты → security/robustness no-go, независимо от runtime.
- F-31 не подтверждён → канал нельзя поддерживать; release no-go.
