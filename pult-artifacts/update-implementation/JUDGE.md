# JUDGE — Stage 1 автономного обновления MIGA

Судья Stage 1. Дата: 2026-12-07. Ветка `update-mechanism-stage1`, HEAD `5c78213`. Прочитаны `BRIEF.md`, `ARCH-A-SECURITY.md`, `ARCH-B-PRODUCT.md`, `DESIGNER-UX.md`, `DEVELOPER-TOOLS.md`, `DEVELOPER-WINDOWS.md`, `DEVELOPER-ANDROID.md`, `REVIEWER.md`, `REVIEWER-RECHECK.md`, `FINAL-REPORT.md`. Код, MSI, APK, сайт и `.git` не менял; писал только этот файл.

**Важно:** `FINAL-REPORT.md` перезаписан (commit `4ecfcae`, status «conditional no-go»), `TBD` в нём больше нет. Вердикт ниже всё равно опирается на артефакты и первичные логи, а не на отчёт.

## 1. Вердикт

Stage 1 — **связный прототип механизма, но не merge-ready**. Архитектура реализована: MSI + immediate CA, подписанный combined-манифест, Android verifier + `PackageInstaller`, publisher/CLI. P0-находки F-01/F-03/F-04/F-13/F-28/F-31/F-34 закрыты; F-02 — partial (provenance F-29/F-30); F-11 — сеть/URL. Combined-манифест seq11 `D1904F1E…` проверен для Windows и Android (exit 0), HTTPS 200; tools 46/46, Android 260/260 после смены пинов/золотого конверта (14:29:47), Windows GUI собран, 20 updater-тестов в логе. **Windows VM (STRUCT-ONLY): W1/W2/W5 PASS** (нумерация FINAL-REPORT: W5 = 3010/reboot; MSP в этой таблице — W5 — остаётся BLOCKED) — upgrade 1.3.35→1.3.36 exit 3010; stop-first repair **exit 0**, `UpdateWaitForGui` **14:51:35→45**, relaunch MIGA **PID 5720 session 1**; `HandshakeTimeout` 120; F-09/F-10/F-36 закрыты.

Но **F-29 остаётся**: `6F9DCEC6…` — STRUCT-ONLY (внутри upstream `miga_server` 15 144 512 байт и рантайм 10.0.13), поэтому это не release-артефакт 1.3.36. Остаются Android runtime 24→25, F-05/F-06/F-07/F-08/F-11, MSP/Kaspersky/VPN. **Codex: не merge в `master`; ветку передать на Android/AVD-приёмку и закрытие P1.**

## 2. Матрица сценариев

Обозначения: **PASS** — измерено в этой ветке или воспроизведено судьёй; **PASS (Stage 0)** — измерено на Stage 0/Codex и принято только как доказательство механизма, не как приёмка Stage 1; **BLOCKED** — нет первичного результата, указан последний шаг; **FAIL** — измеренный отказ/нарушение release-условия.

### 2.1. Windows

| ID | Сценарий | Статус | Первичное доказательство | Что осталось |
|---|---|---|---|---|
| W1 | Полный MSI 1.3.35 → 1.3.36 поверх установки, данные | **PASS (STRUCT-ONLY)** | [stage1-ca-final](evidence/stage1-ca-final.txt): ARP 1.3.36, service RUNNING, GUI PID 7468 session 1, config `5196…`, hashes app `96ef4052`, service `9c9ede0c`, windivert `8da08533`; [stage1-ca-msi.log](evidence/stage1-ca-msi.log): `InstallFinalize` 14:44:12, exit **3010**. | F-29: MSI внутри — upstream `miga_server` 15 144 512 байт и runtime 10.0.13; для релиза нужен настоящий 1.3.36 + 10.0.14. |
| W2 | CA wait/relaunch в сессии пользователя | **PASS (STRUCT-ONLY)** | Run 2 stop-first repair: [stage1-ca2-msi.log](evidence/stage1-ca2-msi.log) — `UpdateSignal` 14:51:34, `UpdateWaitForGui` **14:51:35→45** (real `MIGA_WAIT_START`), `UpdateRelaunch` → MIGA **PID 5720 session 1**, `MainEngineThread` exit **0**; [stage1-ca2-final](evidence/stage1-ca2-final.txt). Run 1 upgrade — 3010. F-10 closed: `HandshakeTimeout` 120. | Повторить на релизном MSI (F-29). |
| W3 | Cancel / error / rollback / `3010` | **PASS (3010) / PASS (Stage 0 cancel/rollback)** | VM: [stage1-ca-msi.log](evidence/stage1-ca-msi.log) → 3010, [stage1-ca-final](evidence/stage1-ca-final.txt) — ARP/хэши/service; Stage 0: [S6Cancel](../../Build/stage0-win-codex/bridge/results/S6Cancel.json) 1602, [fail-rollback](../update-council/stage0/evidence/fail-rollback.json) 1603/config сохранён. | Cancel/rollback на релизном MSI — перед merge; 3010 уже PASS. |
| W4 | Вторая сессия Windows | **BLOCKED** | [S5-two-sessions](../../Build/stage0-win-codex/bridge/results/S5-two-sessions.txt) фиксирует только две сессии; JSON/лога отказа обновления нет. Preflight-код есть, но не исполнялся. | Запустить update при MIGA во второй сессии; ожидать отказ до выхода GUI либо 1603/3010; зафиксировать. |
| W5 | MSP 1.3.35 → 1.3.36 | **BLOCKED** | [DEVELOPER-WINDOWS](DEVELOPER-WINDOWS.md): нет `.wixpdb` 1.3.35, `WIX0246 No transforms`; `UpdateOptions.UseMsp=false`. | Собрать baseline с `/p:DebugType=full`, сохранить `.wixpdb`; либо официально оставить MSP вне Stage 1 (full MSI fallback). |
| W6 | WinDivert: остановка/восстановление, неизменность | **PASS (full MSI) / BLOCKED (MSP)** | [stage1-ca-final](evidence/stage1-ca-final.txt): `WinDivert64.sys` = `8da08533…` после установки; [S2-result](../update-council/stage0/evidence/S2-result.json): stop-first → exit 0; [S6Progress](../../Build/stage0-win-codex/bridge/results/S6Progress.json) — тот же хэш после 3010. | MSP no-replace не проверен (MSP вне Stage 1). |
| W7 | Defender/Tamper Protection | **PASS (Stage 0 partial) / BLOCKED (Stage 1)** | [S7](../../Build/stage0-win-codex/bridge/results/S7.json): Defender `AntivirusEnabled/RealTimeProtection/TamperProtected=true`, событий нет, `msi_exit=0`, dummy GUI в session 1. Это CA-enabled тест, не продуктовый MSI. | Повторить на релизном MSI; проверить CA-файл и `msiexec` на ложные срабатывания. |
| W8 | Kaspersky + реальный VPN-трафик | **BLOCKED** | Артефакта нет; [FINAL-REPORT](FINAL-REPORT.md) W10 — «no license/VM artifact». | VM с Kaspersky, активный туннель до/после, capture трафика, события AV. |

> Нумерация: в `FINAL-REPORT` **W5 — это `3010`/reboot**, он PASS и отражён в нашем W3; в этой таблице **W5 — MSP**, он остаётся BLOCKED. Сообщение «W1/W2/W5 PASS» относится к нумерации FINAL-REPORT.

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
| M1 | Combined-манифест Windows+Android | **PASS** | [final-site/update/manifest](final-site/update/manifest.json) seq11 `D1904F1E…`, post-install hashes `96ef4052/9c9ede0c/8da08533` (F-28 closed); verify `OK windows/msi` и `OK android/apk`, HTTPS 200; [verify-windows](final-site/update/verify-windows.txt), [verify-android](final-site/update/verify-android.txt). | — |
| M2 | Old/expired/not-yet/corrupt | **PASS** | [tools/update-manifest](../../tools/update-manifest/) 46/46 (прогнал сам): stale sequence, expired, not-yet, generated future, bad signature, tampered payload, canonical, P1363, size/hash; [android-tests-final](android-tests-final.log); F-33: [android test XML](evidence/android-tests-20261207/). | — |
| M3 | Replay/sequence | **PASS** | 46/46 + F-04 fixed: sequence пишется после artifact/identity; Windows 20 updater-тестов ([updater-tests-output](../../Build/updater-tests-output.txt)), Android 260. | Проверить повтор после обрыва на реальном клиенте; F-04 остаток — post-download install failure (P2). |
| M4 | Revoked/revocation | **FAIL (client end-to-end)** | Tools-тесты revoked PASS, но F-06 OPEN: [UpdateStateStore.kt](../../miga_android/app/src/main/kotlin/org/miga/android/update/UpdateStateStore.kt) не хранит revoked-список; Android не проверяет `revocation_sequence`; Windows проверяет только `>0`; подпись украденным ключом без `revoked_keys` принимается. | Хранить объединение `revoked_keys` и max `revocation_sequence`, принимать только манифест со всеми отзывами; тест «отозванный ключ подписал новый манифест». |
| M5 | Чужой product/channel/platform/applicability | **PASS** | 46/46; `windows-only on android`/`android-only on windows` = no update; channel/min_supported/minSdk; downgrade. | — |
| M6 | Клиентская интеграция metadata | **PARTIAL/BLOCKED** | 20 Windows updater-тестов (лог `Build/updater-tests-output.txt`), 260 Android; но сетевой путь F-11 не проверен, Windows runtime не в VM. | Прогнать `check()` с HTTPS-стенда на обоих клиентах. |

### 2.4. Local HTTPS / publish

| ID | Сценарий | Статус | Первичное доказательство | Что осталось |
|---|---|---|---|---|
| H1 | Подписанный манифест + пакеты + SHA256SUMS | **PASS** | [final-site/update/SHA256SUMS](final-site/update/SHA256SUMS.txt); manifest `D1904F1E…`, MSI `6F9DCEC6…`, APK `4FF52AF5…`; verify обоих контекстов. | — |
| H2 | HTTPS-раздача финального стенда | **PASS** | GET `https://localhost:18447/update/manifest.json` → **200**; F-36: GET `https://localhost:18443/update/manifest.json` → **200**; sha256 скачанного `D1904F1E…` = [final-site/update/manifest.json](final-site/update/manifest.json), совпадает с [SHA256SUMS](final-site/update/SHA256SUMS.txt). Layout `update/` исправлен. | — |
| H3 | Bad root/SAN/signature/redirect | **PASS (Stage 0)** | [host-dotnet](../../Build/stage0-https-strict/host-dotnet.json): valid=true, corrupt/tampered/redirect rejected, untrusted PartialChain, bad SAN NameMismatch; [host-python](../../Build/stage0-https-strict/host-python.json) — without CA/wrong SAN rejected. | Повторить на финальном стенде; H2 уже PASS по 200/хэшу. |
| H4 | Воспроизводимая сборка | **FAIL/PARTIAL** | MSI `6F9DCEC6…` STRUCT-ONLY; два MSI (`05EEC247…` и `6F9DCEC6…`) и два APK (`2C6ADDA0…`/`4FF52AF5…`) в отчётах — F-30; clean-checkout прогона нет. | Один прогон, один артефакт, хэш после сборки; убрать расхождение provenance. |

## 3. MSI + CA против helper

**Решение остаётся: MSI + immediate CA, helper в Stage 1 не нужен.** VM W2 подтвердил оба режима: upgrade 1.3.35→1.3.36 — Signal/Wait/Relaunch 14:42:01/25/41/44:12/46, exit 3010; stop-first repair — `UpdateWaitForGui` 14:51:35→45, relaunch PID 5720 session 1, `MainEngineThread` exit 0. Старый GUI завершён до `InstallValidate`; helper добавил бы постоянный привилегированный бинарник, ACL/AV/самообновление и новый вектор LPE; CA-путь в VM не провален.

Остаточное условие: W2/W5 повторить на **релизном** MSI после F-29. F-10 закрыт run 2 (wait 14:51:35→45, timeout 120); F-09 закрыт кодом: `UpdateInstaller.cs:49-54` восстанавливает туннель в catch, UI — `UpdateWindow.xaml.cs:266` при ошибке запуска. Если релизный MSI или timeout/вторая сессия провалят relaunch, helper становится fallback после отдельного security-review; альтернатива — перенести relaunch в проверенный immediate CA до `InstallFinalize` (не ломая транзакцию) и повторить W2.

## 4. Блокеры и что принять как риск Stage 1

**Блокеры merge/приёмки:**
1. **F-29:** W1/W2/W5 PASS только на STRUCT-ONLY MSI; внутри upstream `miga_server` 15 144 512 байт и runtime 10.0.13. Нужен релизный MSI 1.3.36 + 10.0.14, иначе release/приёмка недействительны.
2. **A1/A2/A4:** Android runtime 24→25, permission, callbacks, VPN не проверены; 260 unit-тестов не заменяют устройство.
3. **F-07:** ACL/owner `%ProgramData%\MIGA` только добавляет ACE, MSI не удерживается handle — локальный пользователь может подменить пакет до `msiexec` (LPE в elevated-путь). Security-блокер.
4. **F-06:** отзыв ключа не переживает перезапуск; Android не проверяет `revocation_sequence` — security-блокер.
5. **F-05 Android:** «нет обновлений» показывается как ошибка; исправить до merge.
6. **F-08:** при недоступном `%ProgramData%` падает запуск приложения; исправить до merge.
7. **F-11/F-02 partial:** [final-site/update/payload.json](final-site/update/payload.json) ссылается на `https://localhost:18443/...`, а клиенты разрешают только `45.90.16.221:443`; combined-манифест валиден, но клиенты его не потребят. Нужен тестовый seam/стенд и end-to-end `check()`.
8. **MSP / Kaspersky / VPN:** MSP — BLOCKED (нет `.wixpdb`), Kaspersky и реальный VPN-трафик — BLOCKED (нет артефакта). MSP можно оставить вне Stage 1; Kaspersky/VPN обязательны до public stable.

**F-31** — не merge-блокер, но release-условие: офлайн-бэкап ключа подписи и владелец должны быть подтверждены до релиза.
**F-09/F-10/F-36 закрыты:** F-09 — восстановление в catch (`UpdateInstaller.cs:49-54`); F-10 — run 2 wait 14:51:35→45 и timeout 120; F-36 — HTTPS 18443 200.

**Можно принять как риск Stage 1 (с письменной фиксацией):**
- **MSP как отдельная функция** — вне Stage 1, `UseMsp=false`, full MSI fallback; если заказчик требует MSP в Stage 1, это остаётся блокером #8.
- **Kaspersky + реальный VPN** — не проверены; для Stage 1-прототипа риск, для public stable — обязательная проверка.
- **Stage 0 reuse** для cancel/rollback/Defender — механизм принят, но перед merge нужен повтор на релизном MSI.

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

**Merge-критерий:** W1/W2/W5 на **релизном** MSI (F-29) — сейчас PASS только STRUCT-ONLY; A1/A2/A4 PASS на устройстве; F-05/F-06/F-07/F-08/F-11 закрыты; F-31 подтверждён офлайн-бэкапом (release); Kaspersky/VPN — до public stable; MSP — вне Stage 1. После этого — повторный recheck и merge.

## 6. Что изменит вердикт

- W1/W2/W5 уже PASS на STRUCT-ONLY; W2 run 2 — wait/relaunch/exit 0; A1/A2/A4 PASS и P1 закрыты → условный go к merge после релизного MSI F-29.
- Если W2/W5 на релизном MSI провалят relaunch/3010 → helper fallback или перенос CA; архитектура меняется.
- Если W1 на релизном MSI покажет старый exe/драйвер или `3010` без совпадения хэшей → fail, не release.
- F-05/F-06/F-07/F-08/F-11 не закрыты → Android/security/robustness no-go, независимо от Windows PASS.
- F-29 не закрыт → нет релизного MSI; release no-go.
- F-31 не подтверждён → канал нельзя поддерживать; release no-go.
