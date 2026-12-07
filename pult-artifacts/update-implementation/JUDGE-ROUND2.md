# JUDGE-ROUND2 — рамка итогового вердикта Stage 1

Статус: **HOLD / FRAME ONLY**. Это не вердикт и не PASS. Финальные кодовые
коммиты получены: Windows **`46d116a`**, Android **`aef27c9`**; заявлены
23/23 Windows updater и 281/281 Android — это **счётчики, не PASS** до логов на
этих коммитах. MSI/MSP собирает build-engineer; SHA пакетов, VM/AVD-логи на
финальных коммитах ещё не получены. База: `3f7721f`, ветка
`update-mechanism-stage1`, `D:\miga-dev`. Код, `master`, сайт, VPS, физический
телефон не менялись; этот файл — единственное изменение.

## 0. Текущий вход (не доказательство)

| Вход | Значение | Статус для вердикта |
|---|---|---|
| Windows code | `46d116a` | принят как кандидат; нужен `git show --stat`, чистый diff и логи тестов на нём |
| Android code | `aef27c9` | принят как кандидат; нужны JVM-логи 281/281 и `git status` на нём |
| Windows updater tests | 23/23 (заявлено) | HOLD: нет первичного лога на `46d116a` |
| Android tests | 281/281 (заявлено) | HOLD: нет XML/лога на `aef27c9` |
| MSI/MSP | build-engineer, SHA нет | B BLOCKED: пакет не проверен |
| APK/seq/signer | финальный SHA нет | B BLOCKED: provenance не зафиксирован |
| VM/AVD | на финальных коммитах нет | C BLOCKED: старые прогоны не переносятся |

Итог: **ни одна ось не получает PASS**; A — HOLD, B — BLOCKED, C — BLOCKED.

## 1. Что будет оцениваться

Три независимые оси; PASS по одной не означает PASS по другой.

| Ось | Вопрос | Что считается готовностью |
|---|---|---|
| A. Код | Можно ли вливать код в `master`? | точный коммит, чистый diff, P0/P1, тесты, сборка, отсутствие регрессий |
| B. Пакеты | Можно ли отдавать MSI/APK/MSP? | release-grade артефакт, SHA-256, подпись/identity, provenance, manifest |
| C. Сквозные тесты | Работает ли обновление у пользователя? | VM/AVD-логи, сессии, retry, revocation, откат/ошибки |

**Code merge** и **public release** — разные решения. Код может быть готов, а
пакет — нет (STRUCT-ONLY, не тот APK, MSP). Публичный релиз не может быть PASS,
если B или C не выполнены.

## 2. Обязательные доказательства

Без любого пункта ниже соответствующий сценарий — **BLOCKED**, не PASS.

### 2.1. Коммит и дерево

- `git rev-parse HEAD` = финальный коммит; `git status --porcelain` без
  отслеживаемых изменений; база `3f7721f` и точный диапазон `3f7721f..HEAD`.
- Финальный отчёт Reviewer ссылается на тот же коммит; иначе — расхождение
  provenance, вердикт не выдаётся.
- Сборка из чистого checkout по документированным командам; лог сборки.

### 2.2. Пакеты

- `Get-FileHash -Algorithm SHA256` для MSI, APK, MSP; хэши в отчёте/handoff
  совпадают с проверенными файлами.
- MSI: `ProductName`, `ProductVersion`, `ProductCode`, `UpgradeCode`,
  `ProductLanguage`, `MSIRESTARTMANAGERCONTROL`; CA `UpdateSignal`/
  `UpdateWaitForGui`/`UpdateRelaunch` (sequence, type, condition).
- APK: `apksigner verify --print-certs` (cert SHA-256), `aapt2 dump badging`
  (`versionCode`, `versionName`, `minSdk`, `REQUEST_INSTALL_PACKAGES`,
  debuggable), v2/v3 схемы; ровно один подписант.
- MSP: наличие, SHA-256, `base_product_version`, применимость и fallback;
  `WIX0246` — BLOCKED, не PASS.
- Manifest: `miga-update verify` для Windows и Android, sequence, `key_id`,
  `signer_sha256`, `app/service/windivert` hashes; HTTPS 200 и sha256
  скачанного = файлу; `SHA256SUMS` из того же генератора.
- **Provenance:** один и тот же файл, который хэшируется, публикуется и
  устанавливается. Разные MSI/APK в отчётах — FAIL provenance, даже если каждый
  по отдельности валиден.

### 2.3. Windows VM

- Одноразовый elevated snapshot; имя snapshot, сессия, пользователь.
- `msiexec` exit code; для `3010` — какие файлы не заменены; для `0` — хэши
  `MIGA.exe`, `miga_client.exe`, `WinDivert64.sys`, ARP `DisplayVersion`,
  состояние службы, `config.json`.
- CA: `UpdateSignal`, `UpdateWaitForGui` (wait, timeout), `UpdateRelaunch`
  (PID, session), `InstallValidate`/`InstallFinalize`, старый GUI до
  `InstallValidate`, новый — session 1.
- Сценарии: upgrade, stop-first repair, `/qb` cancel (1602), forced 1603
  (rollback), 1618, вторая сессия, pending reboot, Defender.
- Логи: MSI verbose, CA log, marker/result, event log; время и коды.

### 2.4. Android AVD/устройство

- Snapshot `stage0-ready` (или точное имя), AVD/device, API, сборка.
- До/после: `versionCode`, `versionName`, `dumpsys package`, подписант,
  `pm path`, SHA-256 установленного APK.
- `PackageInstaller`: системный диалог, `PENDING_USER_ACTION`, `SUCCESS`,
  `FAILURE_*`, cancel, permission-off/return, process death.
- Данные: профили, правила, именованные списки; VPN до/после; чужой подписант.
- XML/скриншоты UI и logcat; не только пересказ.

### 2.5. Retry и revocation

- Обрыв загрузки/`UPD_HASH`/`UPD_SIZE`: повтор **того же** манифеста проходит;
  sequence не «сгорает» до успешной проверки артефакта.
- `sequence` монотонен; replay старого манифеста отвергается после перезапуска.
- `revoked_keys`/`revocation_sequence`: отозванный ключ не подписывает новый
  манифест; отзыв переживает перезапуск; Android и Windows ведут себя одинаково.
- Нет «предупреждения вместо отказа» для подписи/политики.

## 3. Как разрешаются разногласия

Приоритет доказательств:

1. **Исходники на точном коммите** — что код делает; `file:line` и diff.
2. **Первичный лог/артефакт** — что наблюдалось; команда, время, exit code,
   хэш, PID/сессия. Лог без команды/пути — слабее.
3. **Отчёт** — только навигация; утверждение без лога не PASS.
4. **Мнение/план** — не доказательство.

Правила:

- Если код и лог расходятся — фиксировать оба: код объясняет поведение, лог
  доказывает runtime; сценарий BLOCKED до воспроизведения.
- Если хэши/версии расходятся — выбирается артефакт, который реально
  публикуется/передаётся; при двух артефактах — FAIL provenance.
- Любой PASS должен быть воспроизводим независимо (Reviewer/Judge): команда,
  лог, хэш. «Я запускал» без артефакта — не PASS.
- Host-прогоны установки MSI не считаются приёмкой; только одноразовая VM.
- Изменённые после прогона файлы/коммит аннулируют прогон.
- Разногласие «работает/не работает» решается повтором на том же snapshot и
  артефакте; разные snapshots — разные сценарии.
- Итоговый статус: **PASS / FAIL / BLOCKED**; «частично» допустимо только с
  явным перечнем PASS-частей и BLOCKED-частей.

## 4. Известные блокеры на момент рамки

Это не приговор финальному коммиту; это то, что обязано быть закрыто или
письменно принято до вердикта.

| ID | Блокер | Почему |
|---|---|---|
| Package build | MSI/MSP/APK SHA не получены | build-engineer ещё не отдал финальные пакеты; без SHA/identity ось B — BLOCKED |
| Final-commit runtime | VM/AVD на `46d116a`/`aef27c9` не получены | прежние логи относятся к другим коммитам/пакетам; PASS не переносится |
| Test evidence | 23/23 и 281/281 — только счётчики | нужны логи/XML на точных коммитах; иначе A — HOLD |
| F-29 | MSI STRUCT-ONLY | upstream `miga_server`/runtime, не релизный 1.3.36; нужен реальный сервер 1.3.36 + runtime 10.0.14 |
| Android provenance | финальный APK и доказательство A1 должны быть одним артефактом | ранее v25/1.3.19 и v26/1.3.20 расходились; финальный коммит/APK/seq должны совпасть |
| MSP | `WIX0246` | baseline `.wixpdb` не даёт transforms; MSP вне Stage 1, full MSI fallback |
| Kaspersky + VPN | нет артефакта | реальный трафик и AV-события не проверены |
| F-31 | офлайн-ключ/бэкап | без ключа канал не поддерживается |
| P1 residuals | F-05/F-06/F-07/F-08/F-11 | должны быть закрыты или явно приняты Reviewer/заказчиком; без финального отчёта — HOLD |

Дополнительно: `FINAL-REPORT`/`CODEX-HANDOFF` могут быть новее базы
`3f7721f`; до финального коммита их хэши/seq — **справочные**, не приёмочные.

## 5. Рамка решения

### Code merge

GO только при: точный коммит (`46d116a`/`aef27c9` или следующий финальный);
нет незакоммиченных изменений; P0 закрыты; P1 закрыты или письменно приняты;
**логи** 23/23 и 281/281 на этих же коммитах; Reviewer recheck на них же;
сборка воспроизводима. Счётчики без логов — HOLD, не GO. Пакетные блокеры
(F-29, MSP) сами по себе не блокируют merge кода, но запрещают публичный релиз.

### Public release

GO только при: release-grade MSI (F-29), APK/seq/подпись/identity provenance,
MSP решён (PASS или официально вне релиза), Kaspersky/VPN PASS, F-31
подтверждён, Android stable-ключ/Gate 2 решены. Иначе — NO-GO. Сейчас — NO-GO
по B/C; финальный verdict не выдан.

### Что изменит вердикт

- Логи Windows 23/23 и Android 281/281 на `46d116a`/`aef27c9` + Reviewer report
  на них же → ось A можно закрыть.
- Build-engineer отдал MSI/MSP/APK с SHA-256, identity и manifest → ось B можно
  оценивать; F-29 остаётся, если MSI STRUCT-ONLY.
- VM/AVD-логи на финальных пакетах → ось C; без них PASS невозможен.
- Финальный APK = доказанный A1/A2 артефакт (versionCode/seq/signer) → Android
  provenance снят.
- MSP baseline с transforms → MSP можно оценивать; иначе full MSI.
- Kaspersky/VPN лог → public release gate.
- Любое расхождение коммита/хэша/seq → HOLD, не PASS.

## 6. Что должен содержать финальный отчёт Reviewer

1. Точные коммиты `46d116a`/`aef27c9` (или финальные) и `git status`; диапазон
   от `3f7721f`; отсутствие незакоммиченных tracked-файлов.
2. Логи тестов на этих коммитах: Windows 23/23, Android 281/281 (XML/лог, не
   только счётчик).
3. Таблица PASS/FAIL/BLOCKED по сценариям с путями к логам и командами.
4. Хэши MSI/APK/MSP и manifest; проверка provenance и F-29.
5. VM/AVD snapshots, сессии, версии, подписанты, retry/revocation.
6. Открытые P1/P2 с решением: fixed / accepted / blocker.
7. Явное решение по F-29, MSP, Kaspersky/VPN, F-31.
8. Ограничения: что не проверено и почему; что нельзя считать PASS.

До получения этого отчёта итоговый статус остаётся **HOLD**. Ни один сценарий
не получает PASS «по отчёту» без первичного лога/артефакта.
