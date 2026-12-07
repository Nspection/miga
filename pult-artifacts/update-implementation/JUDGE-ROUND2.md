# JUDGE-ROUND2 — рамка итогового вердикта Stage 1

Статус: **HOLD / FRAME ONLY**. Это не вердикт и не PASS. Финальные кодовые
коммиты: Windows **`ff9f702`**, Android **`aef27c9`**. Заявлены 23/23 Windows
updater и 281/281 Android — это **счётчики, не PASS** до логов на этих
коммитах. Пакеты собраны: MSI **`DD98878A…`**, MSP **`F5E5B113…`**, APK
**`D5D3D70D…`** (v26), manifest seq23 **`0EBCE71E…`**; verify
`windows/msi` + `windows/msp` + `android` — OK, HTTPS 200. Но `verify-windows.txt`
содержит **FAIL `UPD_SIZE`** (см. §0), а первичных VM/AVD-логов на этих
пакетах ещё нет. База: `3f7721f`, ветка `update-mechanism-stage1`,
`D:\miga-dev`. Код, `master`, сайт, VPS, физический телефон не менялись;
этот файл — единственное изменение.

## 0. Текущий вход (не доказательство)

| Вход | Значение | Статус для вердикта |
|---|---|---|
| Windows code | `ff9f702` | кандидат; нужны `git show --stat`, чистый diff и логи 23/23 на нём |
| Android code | `aef27c9` | кандидат; нужны JVM-логи 281/281 и `git status` на нём |
| MSI | `DD98878A2ADAF4A3DF5333653640E1A2061478B4573956CF4A16CAACDF7C35A1` | B: пакет есть, verify full OK; VM-установки нет |
| MSP | `F5E5B11325564822C9A9E53C1E62F374284A42D50E52CED90A121B65E79CBBA1` | B: пакет есть, verify MSP OK; VM-применения/fallback нет |
| APK | `D5D3D70DB8801CFBAC7F1195DF1A0D199B7B526E084C11A8B834EC9169AF761B` | B: v26, verify Android OK; runtime A1/A2 на нём нет |
| Manifest | seq23 `0EBCE71E0C7CE071C6481B9EABE298D0559F635E5F9899FDEB4792036F5ABFB6` | verify full/MSP/Android OK; HTTPS 200 |
| `verify-windows.txt` | **FAIL `UPD_SIZE` 82432325 vs 9703424** | противоречие с `verify-windows-full.txt`/`verify-windows-msp.txt`; до объяснения — B не PASS |
| VM/AVD | на финальных коммитах/пакетах нет | C BLOCKED: старые прогоны не переносятся |

Итог: **A — HOLD, B — PARTIAL/HOLD, C — BLOCKED**; PASS нет.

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
| Verify conflict | `verify-windows.txt` FAIL `UPD_SIZE` | `verify-windows-full`/`verify-windows-msp` OK, но старый лог противоречит; нужно объяснить/удалить/перегенерировать до B PASS |
| VM/AVD на финале | нет логов на `ff9f702`/`aef27c9`/DD988…/D5D3… | ось C BLOCKED; старые прогоны не переносятся |
| Test evidence | 23/23 и 281/281 — только счётчики | нужны логи/XML на точных коммитах; иначе A — HOLD |
| F-29 | MSI 1.3.36, Linux 1.3.0.8, runtime 10.0.13 | пакет содержит runtime 10.0.13, не 10.0.14; нужно либо обновить, либо письменно принять политику 10.0.13; VM-установки нет |
| Android provenance | финальный APK `D5D3D70D…` v26/seq23, A1/A2 на нём не прогнаны | доказательство на другом APK не переносится; нужен 24→25/26 именно на этом файле |
| MSP | пакет `F5E5B113…` есть, verify MSP OK | VM-применение, `base_product_version`, fallback и `WinDivert` не проверены; MSP не PASS |
| Kaspersky + VPN | нет артефакта | реальный трафик и AV-события не проверены |
| F-31 | офлайн-ключ/бэкап | без ключа канал не поддерживается |
| P1 residuals | F-05/F-06/F-07/F-08/F-11 | должны быть закрыты или явно приняты Reviewer/заказчиком; без финального отчёта — HOLD |

Дополнительно: `FINAL-REPORT`/`CODEX-HANDOFF` могут быть новее базы
`3f7721f`; до финального отчёта их хэши/seq — **справочные**, не приёмочные.

## 5. Рамка решения

### Code merge

GO только при: точный коммит (`ff9f702`/`aef27c9` или следующий финальный);
нет незакоммиченных изменений; P0 закрыты; P1 закрыты или письменно приняты;
**логи** 23/23 и 281/281 на этих же коммитах; Reviewer recheck на них же;
сборка воспроизводима. Счётчики без логов — HOLD, не GO. Пакетные блокеры
(F-29, MSP) сами по себе не блокируют merge кода, но запрещают публичный релиз.

### Public release

GO только при: release-grade MSI (F-29), APK/seq/подпись/identity provenance,
MSP решён (VM PASS или официально вне релиза), Kaspersky/VPN PASS, F-31
подтверждён, Android stable-ключ/Gate 2 решены. Иначе — NO-GO. Сейчас — NO-GO:
B PARTIAL/HOLD, C BLOCKED.

### Что изменит вердикт

- Логи Windows 23/23 и Android 281/281 на `ff9f702`/`aef27c9` + Reviewer report
  на них же → ось A можно закрыть.
- Объяснение/перегенерация `verify-windows.txt` без `UPD_SIZE`-конфликта →
  B можно двигать к PASS.
- VM-установка MSI/MSP и VM/AVD-логи на финальных пакетах → ось C.
- Решение по runtime 10.0.13 (обновить до 10.0.14 или письменно принять) →
  F-29.
- Финальный APK `D5D3D70D…` = доказанный A1/A2 артефакт (v26/seq23) →
  Android provenance снят.
- Kaspersky/VPN лог → public release gate.
- Любое расхождение коммита/хэша/seq/verify → HOLD, не PASS.

## 6. Что должен содержать финальный отчёт Reviewer

1. Точные коммиты `ff9f702`/`aef27c9` (или финальные) и `git status`; диапазон
   от `3f7721f`; отсутствие незакоммиченных tracked-файлов.
2. Логи тестов на этих коммитах: Windows 23/23, Android 281/281 (XML/лог, не
   только счётчик).
3. Таблица PASS/FAIL/BLOCKED по сценариям с путями к логам и командами.
4. Хэши MSI/APK/MSP и manifest; проверка provenance, F-29 и конфликта
   `verify-windows.txt`.
5. VM/AVD snapshots, сессии, версии, подписанты, retry/revocation.
6. Открытые P1/P2 с решением: fixed / accepted / blocker.
7. Явное решение по F-29/runtime 10.0.13, MSP, Kaspersky/VPN, F-31.
8. Ограничения: что не проверено и почему; что нельзя считать PASS.

До получения этого отчёта итоговый статус остаётся **HOLD**. Ни один сценарий
не получает PASS «по отчёту» без первичного лога/артефакта.
