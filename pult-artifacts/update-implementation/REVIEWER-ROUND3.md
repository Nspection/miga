# REVIEWER-ROUND3 — чек-лист приёмки Stage 1 (два раунда)

Ветка: `update-mechanism-stage1`. База цикла: **`c5de3fe`**; раунд правил: `57c3c9a`
(`FINAL-REVOCATION-RULES.md`). Роль: независимый Reviewer; **правки не авторствую**, код/пакеты/
сайт/VPS/DNS/сертификаты/телефон не меняю, стенды не запускаю. Дата подготовки: 2026-12-07,
19:20 MSK.

**Статус на момент подготовки:** финального коммита реализации ещё нет (`57c3c9a` добавляет только
правила; `git diff c5de3fe..57c3c9a -- "MIGA Agent" miga_android` пуст). Поэтому все пункты —
`PENDING`; PASS/FAIL будут заполнены после `FINAL_COMMIT` по первичным evidence, а не по отчётам.
Правила — `FINAL-REVOCATION-RULES.md` §2–§7; регрессии — §7; пакеты — `BUILD-ENGINEER-ROUND3.md`,
`CODEX-HANDOFF-FINAL.md`.

## 0. Рамка и доказательства

1. **Freeze.** Проверять только `FINAL_COMMIT` (SHA от координатора), clean checkout/worktree; в
   общем дереве могут быть чужие правки — сборка/тесты из него не считаются. Фиксировать
   `git status --porcelain`, `git show -s --format='%H %ci %s'`.
2. **Diff.** `git diff --stat c5de3fe..FINAL_COMMIT -- "MIGA Agent" miga_android`; ожидаются
   изменения R1–R4, тесты, installer/recovery; docs/evidence не должны маскировать код.
3. **Первичные доказательства.** Для PASS — код-ссылка + тест/лог + состояние до/после. Скриншот
   без лога, `result.txt` без команды, «по словам» = `BLOCKED`, не PASS.
4. **Стенды.** Windows — только disposable elevated VM; Android — только AVD. На хост MSI/APK не
   ставить; сайт/VPS не трогать. Runtime-пункты без VM/AVD-лога — `PENDING/BLOCKED`.
5. **Один PASS = один сценарий.** Нельзя объединять R1 gate и R2 offered, четыре Android-пути,
   recovery/3010.

## 1. R1 — полномочия подписанта до записи состояния

Норма: `FINAL-REVOCATION-RULES.md` §2. Порядок обязателен:
`VerifyAuthentic → Authority gate (read-only) → RecordRevocation → VerifyPolicy`; gate использует
**только сохранённое** состояние, не новые отзывы манифеста; проверяются **все** `signatures`, не
только `payload.key_id`.

| ID | Проверка | PASS | FAIL |
|---|---|---|---|
| R1-01 | Windows: манифест от ключа из сохранённого `revoked_keys` | `UPD_KEY_REVOKED`; state-файл/witness/registry побайтно не изменились; `checked_at` прежний | любая запись/новый `checked_at`; gate после `RecordRevocation` |
| R1-02 | Windows: gate проверяет все `signatures`, не только `payload.key_id` | второй подписант из сохранённого отзыва тоже блокирует | проверяется только `payload.key_id` |
| R1-03 | Windows: K2 (действующий) отзывает K1 | отзыв K1 сохранён; следующий K1-манифест блокируется gate | K1 принимается/отзыв не сохранён |
| R1-04 | Windows: самоотзыв **с** релизом | `UPD_KEY_REVOKED`, ноль записей | самоотзыв принят с установкой |
| R1-05 | Windows: самоотзыв **без** релиза (revocation-only) | отзыв сохранён, установки нет | отказ без записи или установка |
| R1-06 | Android: тот же порядок | `verifyAuthentic → authority gate → recordRevocation → policy`; DataStore/HMAC без изменений при отказе | запись до gate; проверка только `key_id` |
| R1-07 | Android: самоотзыв с/без релиза | с релизом — отказ без записи; без — отзыв сохранён | как R1-04/05 |
| R1-08 | State read failure | fail-closed: полномочия не подтверждены → отказ, записи нет | «нет состояния = всё разрешено» |
| R1-09 | Повтор после отказа | корректный манифест действующего ключа принимается; старый отзыв не «съеден» | состояние испорчено/отзыв потерян |

**Обязательные доказательства R1:** два подписанных манифеста (K1/K2), SHA-256 обоих; state-файл +
witness + registry export до/после (`Get-FileHash`/`Get-ItemProperty`); `updater.log`/logcat с
`UPD_KEY_REVOKED`; для Android — DataStore/witness (или их отсутствие изменения); unit-тесты R1.

## 2. R2 — отзыв предлагаемой версии ≠ отзыв установленной

Норма: §3. Два независимых предиката: `offeredRevoked` (версия, предлагаемая к установке) и
`installedRevoked` (установленная). Проверка после `sequence`/времени, до выбора артефакта.

| ID | Проверка | PASS | FAIL |
|---|---|---|---|
| R2-01 | Установлена отозванная 1.3.34, предлагается 1.3.36 | `UpdateAvailable`; UI-пометка «установленная отозвана»; установка разрешена | отказ `UPD_REVOKED`; нет пометки |
| R2-02 | Предлагается отозванная 1.3.37 | `UPD_REVOKED_OFFERED`, установки нет | установка/общий `UPD_REVOKED` без различия |
| R2-03 | Отозваны и установленная, и предлагаемая | нет установки; различимый текст «обратитесь в поддержку»; downgrade не предлагается | установка/молчаливый UpToDate |
| R2-04 | `revoked:true` revocation-only | отзывы сохранены (R1), установки нет | отзыв потерян/установка |
| R2-05 | `revoked:true` + релиз для платформы | противоречие → `UPD_REVOKED`, установки нет | принят |
| R2-06 | `installedRevoked` ниже `min_supported`, offered выше и не отозван | разрешение только при явном пункте release-матрицы; иначе FAIL | тихий обход `min_supported` без политики |
| R2-07 | Windows/Android коды и логи | `UPD_REVOKED_OFFERED` различим в журнале и тексте | один общий код/текст |
| R2-08 | UI | пометка установленной версии, кнопка «перейти на исправленную»; нет ложного «обновлений нет» | UI скрывает отзыв |
| R2-09 | Регрессии `revoked`/`revoked_releases` | прежние проверки не ослаблены | старый отзыв релиза игнорируется |

**Доказательства R2:** 4 манифеста (installed-revoked/offered-fixed, offered-revoked, both,
revoked-only/contradictory); UI XML/скрин + `updater.log`/logcat; state; версии/хэши; release-матрица
для R2-06.

## 3. R3 — Android revalidation перед `PackageInstaller`

Норма: §4. Один вход `revalidateBeforeInstall(reason)`; **четыре пути**:
1) свежая установка; 2) retry сохранённого APK; 3) возврат из
`ACTION_MANAGE_UNKNOWN_APP_SOURCES`; 4) непосредственно перед `PackageInstaller.commit()`.

| ID | Проверка | PASS | FAIL |
|---|---|---|---|
| R3-01 | Все 4 пути вызывают один метод; `reason` в логе | 4/4 evidenced; нет обходного пути | один путь без revalidation |
| R3-02 | Перечитываются now/state revocation/installed version/APK bytes/`manifestSha256` | свежие значения; не `verified` из кэша | используется только `verified`/identity |
| R3-03 | TTL `MAX_VERIFICATION_AGE` (15 мин) | `now − verifiedAt > TTL` → полный `check()`; установка из кэша запрещена | установка после TTL |
| R3-04 | Проверки §4.3: time window, key revocation, offered release, installed not blocking, versionCode, signer, APK SHA, identity, manifest SHA | все 9; отказ с конкретным кодом | пропущен любой пункт |
| R3-05 | Отказ: `verified=null`, artifact delete, stage FAILED/NEEDS_CHECK, permission reset, сессии нет | всё сброшено; `PackageInstaller` session не создана | сессия/старый artifact/разрешение остались |
| R3-06 | Возврат из settings | `canRequestPackageInstalls()` перепроверен, но не заменяет R3.3 | «разрешение = подтверждение» |
| R3-07 | Успешный путь | установка идёт; данные/отмена; повторный check | регрессия install |
| R3-08 | Повтор после отказа | только новый `check()`, затем установка | retry старого `verified` |

**Доказательства R3:** logcat с `reason`/кодом для 4 путей; DataStore state до/после; UI XML
(settings/permission/cancel); `dumpsys package`/`pm list packages` (versionCode 25/26); artifact
file existence; `PackageInstaller` session list; скрин; TTL задаётся тестовым clock/seam (не ждать
15 минут).

## 4. R4 — Windows recovery вне install tree, hash-pinned

Норма: §5. Recovery — отдельный exe, **вне** `INSTALLFOLDER` (например
`%ProgramData%\MIGA\recovery\<release>\`), не `MIGA.exe`; путь+SHA-256 в маркере; detached до
закрытия GUI; args `--install-dir --marker --installer-pid --session`.

| ID | Проверка | PASS | FAIL |
|---|---|---|---|
| R4-01 | Recovery binary | отдельный exe; путь вне `INSTALLFOLDER`; не открывает/не отображает `MIGA.exe`/`miga_client.exe`/`WinDivert64.sys` | recovery = `MIGA.exe`/внутри install dir |
| R4-02 | Hash pin | SHA-256 в маркере; перед запуском сверен; mismatch → `UPD_RECOVERY` | запуск без сверки/подмена |
| R4-03 | Args/path | `--install-dir` совпадает с ожидаемым, не reparse; не `AppContext.BaseDirectory` | путь из BaseDirectory/чужой install dir |
| R4-04 | Ожидание msiexec | ≤30 мин; читает маркер; пишет `installer_exit_code`/`reboot_required`/`boot_time_utc`; идемпотентен/TTL | зависание/повторный запуск/нет полей |
| R4-05 | Служба | старт только если `was_service_running` и нет `3010`/pending reboot; при неуспехе — прежнее состояние; при `3010` туннель не поднят; ошибка в маркере/логе | служба молча Stopped/туннель при 3010 |
| R4-06 | Recovery не стартовал | `UPD_RECOVERY` **до** закрытия GUI; `msiexec` снят; туннель восстановлен; GUI открыт | GUI закрыт без recovery |
| R4-07 | Lock/3010 | во время MSI recovery не держит `MIGA.exe`; `PendingFileRenameOperations` без `MIGA.exe`; `3010` не из-за recovery | pending rename/lock/3010 от recovery |
| R4-08 | Пакет | recovery exe включён в MSI/подпись/хэш; не создаёт служб/задач/автозапуска; удаляется по TTL | recovery остаётся постоянным компонентом |

**Доказательства R4:** MSI package file list + install path; `state.json` с recovery path/hash;
`updater.log` запуска; `Get-Process`/`PendingFileRenameOperations`; `sc query MigaClient`;
`msiexec` 1603 после handshake; recovery failure injection; 3010; 23+ tests.

## 5. Регрессии (обязательны к PASS)

1. `ARCH-A-REVOCATION.md` R1: отзыв сохраняется до политики, переживает рестарт; `RecordRevocation`
   не двигает `sequence`; state/witness/registry.
2. Retry same manifest (`sequence`+SHA-256) разрешён; lower → `UPD_SEQUENCE`; equal+different SHA →
   `UPD_SEQUENCE_CONFLICT`.
3. `not_before`/`not_after`, `revoked_keys`/`revoked_releases`, `revocation_sequence` — без
   ослаблений; expired/future fail-closed.
4. Windows: `3010` не успех; успех только по версии+хэшам+службе; маркер/пост-проверка; full MSI
   (3010/stopped/1603) как раньше; MSP не входит в цикл.
5. Android: `PackageInstaller` без FileProvider; cancel/аналог 1618; сохранение данных; 281 тест;
   permission/unknown sources; no session on failure.
6. UI: check → available → install; cancel; settings return; retry; пометка отозванной установленной.

**Минимальный набор тестов:** Windows `InvitationTests.exe --updater-only` (23+; новые R1/R2/R4
кейсы), Android `:app:testDebugUnitTest` (281+; новые R3/R1), tools 46/46, manifest verify.
Тесты должны быть **после** FINAL_COMMIT; старые логи 17:xx не считаются.

## 6. Пакеты, хэши и логи

1. **Freeze/clean build:** `FINAL_COMMIT`, clean worktree; `BUILD-ENGINEER-ROUND3.md` §1–§4;
   никакой сборки из общего дерева; MSP не пересобирать.
2. **MSI:** путь, size, SHA-256 (`Get-FileHash`), `ProductVersion`, `ProductCode`, `UpgradeCode`,
   language, CA `UpdateSignal/WaitForGui/Relaunch` (sequence 1397/1398/6601), payload runtime/ELF,
   recovery exe, mojibake 0; Authenticode — отдельное условие (сейчас нет).
3. **MSP:** не менялся в цикле; существующий `F5E5B113…` 9 703 424 B; runtime FAIL/no-op — не
   P0 для full-MSI пути, но не выпускать как patch; fallback в коде нет.
4. **APK:** applicationId, versionCode/Name, min/targetSdk, cert SHA-256, v2/v3,
   `REQUEST_INSTALL_PACKAGES`, no debuggable; QA debug key vs release key — отдельный блокер;
   Play Protect reject — отдельный статус, не PASS.
5. **Manifest:** seq, payload hashes (msi/msp/apk/app/service/driver), `revoked_keys`/
   `revoked_releases`, `verify` для windows/msi, windows/msp, android; HTTPS 200; `SHA256SUMS`.
6. **VM/AVD primary evidence:** JSON+log+screen/XML; exact package hash; commit; no host install.
7. **Запрещено:** считать PASS по `msp-only.json exit0` без проверки файлов/версии; по
   `full-stopped exit0` без указания, что CA/GUI skipped; по старому APK A1/A2 для final APK.

## 7. Матрица приёмки (не запускалась)

| ID | Сценарий | Ожидание | Доказательство | Стенд |
|---|---|---|---|---|
| R1-W-01 | K1 из сохранённого отзыва | `UPD_KEY_REVOKED`, state без изменений | state hash, log | Windows VM |
| R1-W-02 | K2 отзывает K1 | отзыв сохранён; K1 далее блок | state, 2 manifests | Windows VM |
| R1-W-03 | самоотзыв + release | отказ, ноль записей | state, log | Windows VM |
| R1-W-04 | самоотзыв revocation-only | отзыв сохранён, установки нет | state, log | Windows VM |
| R1-A-01 | Android gate | отказ без DataStore-записи; K2→K1 | DataStore, logcat | AVD |
| R2-W-01 | installed revoked + fixed | UpdateAvailable + UI-пометка | UI, log, manifest | Windows VM |
| R2-W-02 | offered revoked | `UPD_REVOKED_OFFERED`, no install | log, state | Windows VM |
| R2-W-03 | both revoked | no install, текст | UI/log | Windows VM |
| R2-A-01 | Android same | same codes/UI | logcat/UI | AVD |
| R2-04 | revoked:true only/contradictory | save/no install; reject | state/log | both |
| R3-01 | fresh install after TTL | block, artifact deleted, no session | logcat, DataStore, session | AVD |
| R3-02 | key revoked after check | block/reset | logcat/state | AVD |
| R3-03 | settings return after TTL | block, no session | UI XML/logcat | AVD |
| R3-04 | retry cache after TTL | block, permission reset | logcat/DataStore | AVD |
| R3-05 | success path | installs, data/cancel/retry | PackageInstaller, UI | AVD |
| R4-01 | recovery path/hash | outside install tree, hash match | package list, marker, log | Windows VM |
| R4-02 | MSI 1603 after handshake | service restored, GUI up | sc query, process, log | Windows VM |
| R4-03 | recovery start failure | `UPD_RECOVERY`, GUI open | log, process | Windows VM |
| R4-04 | 3010 | marker saved, tunnel not up | marker, sc query | Windows VM |
| R4-05 | lock/pending rename | no `MIGA.exe` lock/rename | PendingFileRename, handle | Windows VM |
| REG-01 | full MSI 3010/stopped/1603 | unchanged PASS | old/new evidence | Windows VM |
| REG-02 | retry/sequence/time | unchanged | logs/tests | both |
| PKG-01 | MSI hash/identity/CA | exact | `Get-FileHash`, COM | Linux/host |
| PKG-02 | APK hash/identity/sign | exact; Play Protect status | apksigner/aapt2 | Linux/host |
| PKG-03 | manifest verify/TLS | OK windows/msi+msp+android, 200 | CLI, curl | Linux |
| TST-01 | tests after FINAL | Windows 23+, Android 281+, tools 46 | logs/XML | host |
| E2E-01 | app-driven full path | CA wait/relaunch/GUI | VM screen/log | Windows VM |
| E2E-02 | cancel/1618/retry | pass/fail-closed | VM logs | Windows VM |

## 8. Правило verdict

- **PASS (code):** все R1–R4 пункты подтверждены кодом/тестами; регрессии зелёные; нет P0/P1.
- **PASS (package/runtime):** exact FINAL hash + VM/AVD primary evidence; иначе `PENDING/BLOCKED`.
- **BLOCKED:** нет лога/сценарий невозможен; указать последнюю команду/ошибку. Не превращать
  `BLOCKED` в PASS.
- **Merge:** GO только при PASS R1, R2, R4-code и отсутствии P0; R3 может быть BLOCKED с явным
  решением, но public — нет.
- **Public release:** NO-GO при любом FAIL R1–R4, отсутствии release-подписи/Authenticode,
  Play Protect reject, MSP no-op, открытых cancel/1618/app-driven CA, F-29.

## 9. Текущий статус

`c5de3fe` — база; `57c3c9a` — правила; `9e6af82` — только `BUILD-ENGINEER-ROUND3.md` (план).
В рабочем дереве есть **незакоммиченные** правки R1/R2 (Windows `UpdateVerifier/UpdateTexts`) и
R1/R3 (Android `UpdateVerifier/Coordinator/StateRules`), но **финального коммита нет**; R4
(Windows recovery вне install tree) в коде пока не вижу. Незакоммиченный worktree не считается
финальным кодом. Все пункты — `PENDING`. После `FINAL_COMMIT` проверяю diff
`c5de3fe..FINAL_COMMIT`, тесты и evidence; verdict — отдельно по коду, пакетам, сквозным,
merge/public.

## 10. UX-критерии (DESIGNER-ROUND3, W1–W12 / A1–A11)

Источник: `DESIGNER-ROUND3.md` (аудит по коду/текстам `c5de3fe`, не по живым экранам).
UX-критерии **добавляются к приёмке**; без них сценарии отмены/сбоя/3010/revoked/permission
нельзя считать принятыми даже при зелёных R1–R4. Все пункты ниже — `PENDING` до FINAL_COMMIT
и VM/AVD evidence.

### 10.1. Windows — P0 (merge-блокер)

| ID | Сценарий | Ожидание (текст + действие) | Доказательство | P |
|---|---|---|---|---|
| UX-W1 | Отмена MSI `1602` **после handshake**, GUI возвращён watchdog/CA | Отдельный текст «Установка отменена. MIGA работает в прежней версии 1.3.35.»; действие «Повторить обновление»; **не** `InstallFailed` и **не** «Запустите MIGA с ярлыка» | `marker.installer_exit_code=1602` в `state.json`; `UpdateRecovery` читает его и выбирает ветку; `updater.log`; UI-скрин/баннер; VM | **P0** |
| UX-W2 | Сбой MSI `1603` после handshake | Отдельный текст «Установка не завершилась. MIGA осталась прежней версии 1.3.35.»; действия «Повторить обновление» + «Открыть журнал»; **отличается** от `1602` и `ServiceNotStarted` | `marker.installer_exit_code=1603`; ветка recovery; лог; UI; VM | **P0** |
| UX-W2a | Причина: `UpdateRecovery` не читает `marker.installer_exit_code` | Код-фикс: recovery использует `InstallerExitCode` (записан `UpdateWatchdog.cs:49`), а не только version/hash/service | diff `UpdateRecovery.cs`; unit/VM; `state.json` | **P0** |

**PASS UX-W1/W2:** разные тексты и действия для 1602/1603; причина `installer_exit_code` реально
используется; постоянный баннер/тост с действием, GUI уже открыт; нет совета «с ярлыка».
**FAIL:** один `InstallFailed` на 1602/1603; recovery игнорирует `installer_exit_code`;
сообщение исчезает без действия (тост 5/8/12 с).

### 10.2. Windows — P1

| ID | Сценарий | Ожидание | Доказательство |
|---|---|---|---|
| UX-W3 | Отозванный **ключ** подписи | «Ключ подписи отозван. Обновления с этого канала недоступны. Установите новую версию с официального сайта MIGA.»; действие «Открыть сайт MIGA»; **не** `Stale`/«Проверить снова» | `UPD_KEY_REVOKED` log; UI; code mapping `UpdateTexts`; VM |
| UX-W4 | Отозванная **установленная версия** | «Установленная версия 1.3.35 отозвана. Установите новую версию с официального сайта MIGA.»; постоянная строка; ручное действие | `installedRevoked`/`revoked_releases`; UI; log; VM |
| UX-W5 | Успешная установка, но `ServiceNotStarted` | Заголовок «Обновление установлено, но служба MIGA не запустилась.»; действие «Запустить службу»; повторная проверка статуса | `ServiceNotStarted`; `sc query`; UI; VM |
| UX-W6 | `3010`/pending reboot | Постоянный баннер «Обновление установлено. Для работы туннеля нужна перезагрузка.»; «Перезагрузить сейчас»/«Позже»; кнопка туннеля заблокирована | marker `reboot_required`; UI; tunnel disabled; VM |
| UX-W7 | Recovery-сообщения | Не исчезают через 5/8/12 с; баннер до действия; для reboot — до перезагрузки | `App.xaml.cs`, `NotificationCenter`; UI; VM |
| UX-W8 | `1618`/повтор после 1602/1603 | «Повторить» без повторной загрузки; отдельный текст для `1618` (другая установка) | UI; cache path; VM |
| UX-W9 | Гонка CA relaunch/watchdog | Recovery не даёт ложный `Success` до записи `reboot_required`; переоценка marker | marker timestamps; log; VM |

### 10.3. Android — P1

| ID | Сценарий | Ожидание | Доказательство |
|---|---|---|---|
| UX-A1 | Возврат из «Установка из этого источника» | «Разрешение получено. Продолжаем установку.»; **скачанный APK не теряется**; `Продолжить установку` без сети; `Проверить обновления` не обнуляет artifact в `NEEDS_PERMISSION` | logcat; DataStore/artifact path; UI XML; AVD |
| UX-A1a | Смерть процесса в settings | После возврата — продолжение или честное «Скачайте обновление ещё раз»; нет ложного «уже скачано» | marker/DataStore; logcat; AVD |
| UX-A2 | Отозванная установленная версия при доступном исправлении | Постоянная красная строка «Установленная версия 1.3.19 отозвана. Установите исправление.»; `revokedInstalled` не говорит «обновления недоступны», если они доступны | `installedRevoked` в UI state; UI XML; logcat; AVD |
| UX-A3 | Ошибка подписи/конверта | «Подпись обновления не подтверждена. Установка не начата.»; отдельно от «файл повреждён/устарел» (`ENVELOPE`/`SIG_INVALID`/`KEY_UNKNOWN`/`SCHEMA` ≠ `HASH`/`SIZE`) | `UpdateSection` mapping; UI; logcat; AVD |
| UX-A4 | Отмена/`1618` | Отмена — версия в тексте; конфликт — «другая установка», не Play Protect | UI; logcat; AVD |
| UX-A5 | Доступность | Live-region/`contentDescription` для статусов, прогресса, ошибок | TalkBack/UI XML; AVD |
| UX-A6 | Дубли permission-диалога | Один экран/диалог, без одновременных двух сообщений | UI XML; AVD |

### 10.4. Runtime/evidence — обязательные ограничения

| ID | Проверка | PASS/FAIL |
|---|---|---|
| UX-RT-1 | Финальный APK `d5d3d70d…` **переустановлен** на AVD и проверен | `dumpsys package` versionCode 26; UI XML/скрин; logcat; иначе **BLOCKED** |
| UX-RT-2 | Дампы `android-runtime/ui-*.xml` 16:30–16:41 (до финального APK 17:48) не используются как доказательство текущих строк; в них mojibake прошлой сборки | старые дампы = **не evidence**; для PASS нужен свежий дамп с финального APK |
| UX-RT-3 | Windows recovery-скриншоты | в артефактах отсутствуют; для UX PASS нужен живой VM-скрин/лог, иначе **PENDING** |
| UX-RT-4 | Тексты проверяются на точное совпадение (не «похоже»), с версией и действием | UI XML/скрин + code ref; иначе FAIL |

**PASS UX (Windows):** разные 1602/1603, revoked key/release с «Открыть сайт MIGA»,
`ServiceNotStarted` с «Запустить службу», `3010` с постоянным баннером и блокировкой туннеля,
сообщения не исчезают, действия работают; evidence — VM UI/лог.
**PASS UX (Android):** permission-return сохраняет APK/продолжает, `installedRevoked` виден,
signature/envelope текст отдельный, финальный APK установлен и UI снят с него; иначе BLOCKED.

### 10.5. Приоритеты и verdict

- **UX P0 (W1/W2/W2a) — merge-блокер.** Если recovery не различает 1602/1603, сценарии
  «отмена»/«сбой после handshake» не приняты, независимо от PASS R1–R4.
- **UX P1 (W3–W9, A1–A3) — условие merge:** исправить или явно принять с датой; public release
  без них — NO-GO.
- **UX P2 (версия в отмене, `1618`-текст, `NO_UPDATE` с версией, live-region, дубли диалога,
  глобальный баннер успеха/сбоя, About-only исход) — backlog, не блокирует merge, но входит в
  public UX-приёмку.**
- **Android final:** пока `A1` на `d5d3d70d…` BLOCKED (Play Protect REJECT / version 25), UX-A1/A2/A3
  не могут быть PASS; старые дампы 16:30–16:41 invalid.
- **Windows:** скриншотов recovery нет; UX-W1/W2/W3/W5/W6 без VM-скрина/лога — PENDING, не PASS.

## 11. ROUND 2 freeze review (`22de2d8` / `7bc5ea8`)

Проверен diff `c5de3fe..22de2d8` (Windows) и `c5de3fe..7bc5ea8` (Android); code review без
запуска стендов. `git status` по коду чист; `7bc5ea8` — HEAD. Финальные пакеты/VM/AVD ещё не
присланы — package/runtime `PENDING`.

| ID | Статус кода | Доказательство/замечание |
|---|---|---|
| R1-W | **PASS (code)** | `UpdateVerifier.AuthorityGate` (`:101-116`) read-only по saved state, все `signatureKeyIds`, self-revoke+release → отказ до `RecordRevocation` (`:125-149`); zero-write тест `UpdaterTests.cs:365-381` |
| R1-A | **PASS (code)** | `verifySignerAuthority` (`UpdateVerifier.kt:83-94`), вызов до `recordRevocation` (`UpdateCoordinator.kt:163-164`); 301 тест |
| R2-W | **PASS (code)** | `installedRevoked`/`offeredRevoked` (`UpdateVerifier.cs:187-197`), `UPD_REVOKED_OFFERED`, `min_supported` exception (`:209-216`), UI note `UpdateWindow.xaml.cs:87-88`; тесты `:383-417` |
| R2-A | **PASS (code)** | `verifyPolicy` predicates + `REVOKED_OFFERED` (`UpdateVerifier.kt:118-138`), `revokedInstalledFix`; тесты 10 revalidation + 52 verifier |
| R3-A | **PASS (code), P2 edge** | 4 пути (`FRESH_DOWNLOAD`, `RETRY_CACHED`, `RETURN_FROM_SETTINGS`, `BEFORE_COMMIT`) → `revalidateBeforeInstall` (`UpdateCoordinator.kt:232,236,288,314,506`); TTL 900 с; resetHandoff. **P2:** `verifyInstall` не принимает expected `manifestSha256` отдельным параметром — полагается на sequence/hash state; добавить явную сверку в FINAL или принять |
| R4-W | **PASS/PARTIAL (code), P1** | `UpdateRecoveryHost` вне `INSTALLFOLDER` (`%ProgramData%\MIGA\recovery`), script+host hash в маркере, args, script self-hash, 30 мин wait, service/3010 rules. **P1:** `TryStart` (`UpdateRecoveryHost.cs:95-124`) считает recovery запущенным по `Process.Start != null`; если PowerShell сразу завершился (policy/ConstrainedLanguage/ошибка script), GUI всё равно закрывается, recovery нет. Нужен readiness/exit-check или handshake до `Handshake` return; тест этого не покрывает. **P2:** host hash не перепроверяется после `CreatePlan`; recovery host — системный PowerShell, не отдельный подписанный бинарь |
| R4 tests | **PASS (unit)** | `UpdaterTests` 41/41; recovery path/hash/args/script smoke; missing-host; `ProcessStartOverride`; **нет** теста «process started but exited 1» |
| R1/R2/R4 regressions | **PASS (unit)** | 41/41 Windows, 301/301 Android; tools 46/46 (ранее) |
| UX W1/W2 | **code fixed** | `UpdateRecovery.cs:90-101` читает `marker.InstallerExitCode`: 1602 → «Установка отменена», 1603 → отдельный «Обновление не завершилось»; действия/баннер — VM PENDING |
| UX W3–W9/A1–A3 | **PENDING (UX)** | тексты/кнопки/баннеры не подтверждены живым UI; final APK A1 BLOCKED |

**Тесты/свежесть.** Windows `windows-round3-7bc5ea8.log`: 41/41, mtime 19:34:53 (после
`22de2d8` 19:33:06). Android: 301/301, 33 suite/102 update, XML mtime **19:30:15** —
на 4 минуты **раньше** commit `7bc5ea8` 19:34:36; набор включает `UpdateRevalidationTest` (10) и
`UpdateVerifierTest` (52). Это evidence тестированного дерева, но не строго «после commit»;
для формального PASS нужен rerun/подтверждение, что commit tree = tested tree. Старый
`windows-tests-final.log` 20/20 и Android 260 — **не использовать**.

**Пакеты/VM/AVD.** `release-round3` и build log завершённого MSI/APK ещё нет; hashes/logs не
присланы. MSP в цикле не пересобирается. Поэтому package/VM/AVD — `PENDING`, не PASS.

**Предварительный verdict:** **код — conditional GO**: R1/R2 PASS, R3 PASS с P2, R4 PASS/PARTIAL
с одним P1 (readiness recovery) и P2 (host PowerShell/hash). Merge — conditional GO после
исправления/принятия R4.6 P1; public — NO-GO до пакетов, VM/AVD, release-подписи и закрытия
UX/runtime. Никаких PASS по пакетам/стендам до получения хэшей/логов.

## 12. FINAL FREEZE `3c6efc7` + packages: P0 readiness regression

**Diff.** `3c6efc7` добавляет только 22 строки в `UpdateRecoveryHost.cs` («readiness»);
`git diff 7bc5ea8..3c6efc7 -- miga_android` пуст, Android = `7bc5ea8`. Пакеты: MSI
`F5C61F0A…` 82 432 325 B, ProductCode `{AE5D6837-37F6-4205-A753-24F3D547D266}`, app
`29726555…`, service `5080643B…`, Authenticode **NotSigned**; APK `6C1D5381…` 19 262 171 B,
v26/1.3.20-qa, **v3-only**, QA cert `d35c82d7…`; manifest seq24 `10C6A8A0…` — verify
windows/msi + android OK, HTTPS 200; MSP не пересобирался.

### P0: readiness ищет файл не там, где его пишет script

- `UpdateRecoveryHost.cs:106` ждёт
  `…\MIGA\recovery\<release>\recovery.ready` (`Path.GetDirectoryName(plan.ScriptPath)`).
- `:198` script пишет `Join-Path (Split-Path $markerPath -Parent) 'recovery.ready'`; `--marker`
  передаётся как `UpdateMarkerStore.PathFor(options)` (`:73`) = `…\MIGA\updates\state.json`
  (`UpdateMarker.cs:53`); значит файл появляется в **`…\MIGA\updates\recovery.ready`**, а не в
  каталоге script.
- Следствие: `TryStart` 4 с не видит ready → `process.Kill` → `false` → `UpdateInstaller`
  возвращает `UPD_RECOVERY` и снимает msiexec. **Любой app-driven update после handshake
  падает до закрытия GUI**; full MSI `/qn` без CA этот путь не проверяет.
- Тесты 41/41 это не ловят: readiness-теста нет; `ProcessStartOverride` возвращает `null`
  (выход до ready), а script-smoke запускает script напрямую, не через `TryStart`. Новых тестов
  в `3c6efc7` нет.

### P1: readiness преждевременный и stale

- Script пишет `recovery.ready` **до** проверки args/marker/install-dir/reparse/self-hash; даже
  при исправленном пути ready означает лишь «script начал», а не «recovery готов».
- Ready-файл не удаляется; повторный `TryStart` того же release может принять stale ready.
- `TryStart` не перепроверяет host hash после `CreatePlan` (P2).

### Пакеты и тесты

- **MSI** собран из `3c6efc7` и содержит P0; **не принимать/не устанавливать** как финальный.
  Хэш/identity/CA reading сходятся, но код readiness сломан; Authenticode отсутствует.
- **APK** собран из `7bc5ea8`, v3-only, QA cert; release-подписи нет; runtime/Play Protect —
  PENDING. Android-код R1–R3 не изменён.
- **Manifest seq24** verify/HTTPS PASS; package hashes совпадают с manifest.
- **Тесты после freeze отсутствуют:** Windows 41/41 log mtime 19:34:53 **до** `3c6efc7`
  19:42:41; Android 301/301 XML 19:30:15 **до** `7bc5ea8` 19:34:36. Это stale evidence, не
  «после freeze»; нужен rerun после исправления readiness. Testers VM/AVD — PENDING.

**Final verdict on `3c6efc7`: FAIL P0 (readiness path), merge NO-GO до исправления; MSI не
принят; APK/Android runtime PENDING; public NO-GO.** После фикса: ready path = script dir,
ready после валидации, удаление stale ready, readiness-тест + повторный 41/41 и Android 301/301
после commit; затем VM/AVD evidence и повторная проверка хэшей.

## 13. RE-FREEZE `47f510d`: P0 закрыт, P1 race/test gap открыт

`47f510d` (19:59:38) меняет 5 строк в `UpdateRecoveryHost.cs`; `git diff 3c6efc7..47f510d`
содержит только этот файл, Android не менялся. **P0 path mismatch закрыт:** script пишет
`$PSScriptRoot\recovery.ready` (`UpdateRecoveryHost.cs:232-234`) **после** marker/install-dir/
reparse/self-hash; `TryStart` ищет `Path.GetDirectoryName(plan.ScriptPath)\recovery.ready`
(`:106`) — пути совпадают. Stale ready удаляется (`:107`).

**Остаётся P1 race:** `File.Delete(ready)` стоит **после** `Process.Start` (`:99` vs `:107`).
Script может успеть создать fresh ready до удаления; тогда delete убирает свежий файл, цикл 4 с
не видит ready, recovery убивается → снова `UPD_RECOVERY`. Обратная сторона: если delete
бросит `IOException/UnauthorizedAccessException` и файл останется, stale ready даст ложный
PASS. Правильно: удалить ready **до** `Process.Start`, затем ждать новый файл; ошибку delete —
fail-closed. P2: host hash не перепроверяется после `CreatePlan`.

**Пакеты `47f510d`:** MSI `D1318B80…` 82 444 613 B, ProductCode `{FFD17D88-7F53-43FC-B5ED-30DEA375BA85}`,
ProductVersion 1.3.36, Authenticode **NotSigned**; app `B57E1536…`, service `423781EC…`;
manifest seq25 `7EFE1ADA…` — CLI verify windows/msi OK; APK `6C1D5381…` 19 262 171 B,
v26/1.3.20-qa, v3-only, QA cert; MSP не пересобирался. Хэши/identity/manifest сходятся, но MSI
содержит P1 race; **не принимать как финальный до фикса**.

**Тесты.** Windows 41/41 log — mtime **19:34:53**, до `47f510d` 19:59:38; Android 301/301 XML —
**19:30:15**, до `7bc5ea8` 19:34:36. После re-freeze новых primary-логов нет; 41/41 не содержит
readiness-теста (`ProcessStartOverride` → `null`, script-smoke — прямой запуск). Заявления
«41/41 at code / 301/301 post-freeze» **не подтверждены** файлами; нужен rerun после fix.
Testers VM/AVD — PENDING.

**Final verdict on `47f510d`:** **P0 закрыт; P1 race + отсутствие readiness-теста — merge
conditional GO только после переноса delete до `Process.Start` и rerun 41/41/301/301 после
commit.** MSI/APK собраны и хэши сходятся, но MSI не принят; Android runtime/Play Protect —
PENDING; public release — **NO-GO** (Authenticode отсутствует, QA-cert, нет VM/AVD,
readiness race).

## 14. FINAL `18e10e2`: P1 fixed; Windows code/package, Android FAIL

`18e10e2` (20:14:27) меняет `UpdateRecoveryHost.cs` + `UpdaterTests.cs`: stale ready удаляется
**до** `Process.Start` (`UpdateRecoveryHost.cs:97-107`), ошибка delete — fail-closed; script
пишет ready в `$PSScriptRoot` после marker/install-dir/reparse/self-hash; regression `cmd exit 3`
требует отказа. **P1 закрыт.** Остаётся P2: ready-success путь не тестируется (только exit-3),
4-секундный timeout, host hash не перепроверяется, тестовая строка `NotesRu` в
`UpdaterTests.cs` получила mojibake (debug fixture, не UI; P3).

**Тесты.** Я запустил `InvitationTests.exe --updater-only` на Debug-сборке 20:14:18:
**Updater core 42/42 PASS**. Android 301/301 XML — 19:30:15, но Android-код с `7bc5ea8` не
менялся; это приемлемо как regression, но формально до Windows re-freeze. Новых Android-тестов
после `7bc5ea8` нет.

**Пакеты `18e10e2`.** MSI `0898CFCA…` 82 444 613 B, ProductCode
`{042C20BC-45D1-4B0B-B347-16D3C0BF57BF}`, ProductVersion 1.3.36, **Authenticode NotSigned**;
app `1CD03000…`, service `76E1297C…`; manifest seq26 `A10FBFF4…` — CLI verify windows/msi OK;
APK `6C1D5381…` 19 262 171 B, v26/1.3.20-qa, v3-only, QA cert; MSP не пересобирался.
Provenance/identity/hash сходятся. **Windows runtime нового MSI — PENDING** (тестеры ещё не
прислали VM-лог).

**Android final — FAIL, не BLOCKED.** `evidence/final-round3/android/manual-final-6c1d538/
90-result/result.json`: verdict **FAIL**; final APK `6C1D…` v26 **не установлен**, осталась
v25/1.3.19-qa; Play Protect `VerifyApps response=9`, JIT `POTENTIALLY_UNWANTED` («This app may be
harmful»); checks A-R3-01…05 PASS, A-R3-06 FAIL, A-R3-07 FAIL, A-R3-08 FAIL (installed baseline).
Это FAIL по правилам, не harness limitation; release APK на этом AVD не принимается.

**Final verdict:**
- **Windows code:** PASS-P2 (`18e10e2`); R1–R4 PASS; 42/42 unit; new MSI provenance PASS,
  runtime VM — **PENDING**.
- **Android code:** PASS (7bc5ea8, 301/301), но **final APK FAIL** (Play Protect); release key
  отсутствует, QA v3-only.
- **Merge:** **GO для кода** (Windows/Android R1–R4) с P2 backlog; **package merge Windows —
  conditional GO** после VM-лога нового MSI; Android package/release — **FAIL/NO-GO**.
- **Public release:** **NO-GO** (Android final APK не устанавливается, Authenticode MSI
  отсутствует, QA-cert, F-29 STRUCT-ONLY, VM evidence нового MSI нет).

## 15. FINAL VERDICT (`18e10e2` / MSI `0898CFCA…` / APK `6C1D…` / manifest `A10F…`)

| Объект | Вердикт | Основание |
|---|---|---|
| Windows code `18e10e2` | **PASS-P2** | readiness P1 закрыт: delete до `Process.Start`, fail-closed, script dir, regression; мой запуск 42/42 |
| Android code `7bc5ea8` | **PASS-P2** | R1–R3, 301/301 evidence; runtime отдельно |
| Manifest seq26 `A10F…` | **PASS** | `miga-update verify`: windows/msi + android OK; HTTPS 200 |
| MSI `0898CFCA…` | **PASS (build/provenance); runtime BLOCKED** | hash/size/ProductCode/app/service/Authenticode NotSigned сходятся; **нет** VM-лога нового MSI (`evidence/final-round3/windows` отсутствует) |
| APK `6C1D…` | **build PASS; install FAIL** | Play Protect `POTENTIALLY_UNWANTED`/`VerifyApps=9`, v26 не установлен, осталась v25; `90-result/result.json` verdict FAIL |
| Stage 1 package acceptance | **BLOCKED** | Windows runtime отсутствует; Android final FAIL |
| Public release | **NO-GO** | Android FAIL, Authenticode/QA-cert, F-29, нет Windows VM-лога |

**Итог:** код можно merge (Windows/Android PASS-P2); **финальную приёмку пакетов и public
release нельзя** — Windows MSI runtime **BLOCKED** без VM-лога, Android final APK — **FAIL**.
Это не «PASS с оговоркой»: по правилам приёмки отсутствие первичного VM-лога = BLOCKED, а
Play Protect reject = FAIL. Дальнейших code changes не требуется для этих вердиктов; нужны
VM-лог нового MSI и решение по Android release-подписи/Play Protect.

## 16. NEW CYCLE CODE VERDICT (`aea9d7b` / `a494ce4`, base `9c2aa46`)

Проверен diff/base, не стенды; пакеты ещё собираются, их SHA не получены. **Фактический
code-verdict: PASS-P2, code-блокеров нет.**

| Область | Вердикт | Проверка |
|---|---|---|
| Windows readiness/wait | **PASS** | ready только после args/marker/install-dir/reparse/self-hash, `Add-Type`, `OpenProcess`, `WaitForSingleObject` probe; ready JSON содержит `wait_ok`, `installer_pid`, `recovery_pid`; `Start` сверяет их, 250 мс liveness, error/ready per-attempt; stale удаляется до `Process.Start` |
| 3010 PS5.1 boot tick | **PASS** | script `Get-BootTickMs` использует 32-bit `[Environment]::TickCount` с wrap +2^32; marker `boot_tick_ms`/`boot_time_utc`; `UpdateRecovery` считает elapsed, вторичная проверка boot time; тесты 3010 до/после reboot |
| marker/success/service | **PASS** | `recovery_complete` только в конце; success/service change/marker clear ждут completed; 10-мин defer; `service_missing` отдельно от `service_start_error`; access denied/stop error fail-closed; 60 с backoff старта |
| Android new-manifest invalidation | **PASS** | `check()` сравнивает `manifestSha256` и вызывает `invalidateInstall()`; `handleCheckFailure` инвалидирует кроме FETCH/TLS/CANCELLED/STORAGE; тест `rejectingNewManifest...` |
| signed revoked:true pause | **PASS** | pause только для revocation-only; `pause_sequence` в DataStore+witness; `PauseRules.blocks` в `verifyPolicy`; UI PAUSED; lift только newer trusted `revoked:false`; 15 pause/handoff тестов |
| single-flight/session routing | **PASS-P2** | `SingleFlight` на `beginInstall`, `SessionRouting`/receiver сверяют session id; P2: `accepts` разрешает `eventSessionId == null`, а receiver не проверяет committed session для `PENDING_USER_ACTION` — старый callback без extra может пройти |
| retry after cancel | **PASS** | `CANCELLED` в keep-set, artifact/verified сохраняются, `retry()` идёт в `confirmDownload`; тест `ordinaryCancelKeepsSameReleaseRetryable` |

**Тесты:** Windows — я запустил `InvitationTests.exe --updater-only` (Debug 21:46:45):
**Updater core 53/53 PASS**. Android — 34 suite / **316/316**, update 117, 0 failures
(`UpdatePauseAndHandoffTest` 15); XML/log 21:39:50, commit `a494ce4` 21:40:05 — тесты сняты
за 15 секунд до commit, набор уже содержит новые тесты; формально это не «после commit», но
код после прогона не менялся. **P3:** mojibake в тестовой `NotesRu`/комментариях, не UI.

**Остаточные P2:** `SessionRouting` null-session gap; `recordPauseIfSigned` логирует
«invalidated», но полагается на `check`/`verifyPolicy` (не вызывает `invalidateInstall`
напрямую); `UpdateRecovery` 10-мин defer может разрешить исход при долгом msiexec; boot tick
30-дневный порог; `InvalidOperationException` в `StopTunnel` трактуется как missing service.
Ни один не является code-блокером для merge.

**Вердикт:** **код — GO (PASS-P2)** для Windows `aea9d7b` и Android `a494ce4`; **пакеты —
PENDING** до SHA/сборки; **public release — NO-GO** до пакетов, VM/AVD, Authenticode/release-key
и закрытия P2. MSP/сайт не менялись.

## 17. ONE-CYCLE ACL FIX (`595c5af`): code PASS, deliverable BLOCKED

**Факт:** ACL-фикс **не входит в `595c5af`/HEAD**; он лежит **незакоммиченным** в рабочем дереве:
`MIGA Agent/Updater/UpdateStateStore.cs` и `MIGA Agent/tests/UpdaterTests.cs` (`git status M`).
`595c5af` — только `FINAL-HANDOFF-ROUND4.md`, tester evidence, test-site 1.3.37 MSI.

**Код-фикс — PASS по логике.** `GrantsUntrustedWrite` использует только concrete mutation rights:
`WriteData/AppendData/WriteExtendedAttributes/WriteAttributes/DeleteSubdirectoriesAndFiles/Delete/
ChangePermissions/TakeOwnership`; `FullControl`/`Modify` **не маски**. `ReadAndExecute`/`Read`
проходят; `Write/Delete/ChangePermissions/TakeOwnership` блокируются; `FindUntrustedWriter`
пропускает SYSTEM/Administrators/TrustedInstaller. Owner/`SetAccessRuleProtection`/reparse code
не менялся; `acl-probe.txt`: owner Administrators, `PROTECTED=True`, Users
ReadAndExecute, папки `MIGA`/`updates` — PASS. Тесты добавлены (`UpdaterTests.cs:708-746`),
но **не в собранном 53/53 binary** (bin 21:46:45 до правки 22:40; 53/53 — старый набор).

**Пакеты — FAIL/ BLOCKED как deliverable.** Baseline 1.3.36 `011346F1…` 82 456 901 B и
test target 1.3.37 `3B1DA62…` 82 452 805 B имеют **одинаковый app `03EBDA6B…`**; target
собран 22:03, ACL-фикс появился после (файл 22:40). Значит **ни baseline, ни target не
содержат ACL-фикс**; app-driven baseline 1.3.36 всё ещё падает на каталоге обновлений.
Tester `TESTER-WINDOWS-APPDRIVEN-RESULT.md`: W-EVID target identity PASS; W-APP **BLOCKED by
ACL**, W-MANIFEST **BLOCKED** (exact seq28 `49E4F0DC…` отсутствует; reconstructed `3038169A…`
не exact), W-CANCEL/1618/3010/session/data **BLOCKED**. Manual ACL hardening проходит, но
приложение — нет.

**Android.** APK `9EA16E…` 1.3.21-qa собран; AVD runtime **не запускался** (`ANDROID-ROUND4.md`);
TLS-trust/Play Protect остаются блокерами. AVD PASS нет.

**Вердикт:** **ACL code — PASS**, но **deliverable/one-cycle — BLOCKED/NO-GO**: фикс не
закоммичен, packages собраны до фикса (app hash одинаковый), app-driven update baseline→target
невозможен, exact manifest отсутствует, Android AVD не прогнан. Нужно: commit ACL fix,
пересобрать baseline 1.3.36 + target 1.3.37 из commit, подписать exact manifest, повторить
app-driven VM и AVD; только затем package verdict. MSP/site не менялись.

## 18. ACL COMMIT `47d0961` + rebuilt packages

**ACL code — PASS.** `47d0961` коммитит `GrantsUntrustedWrite`/`FindUntrustedWriter` и ACL-тесты;
маска только concrete mutation rights (`WriteData/AppendData/WriteExtendedAttributes/
WriteAttributes/DeleteSubdirectoriesAndFiles/Delete/ChangePermissions/TakeOwnership`), без
`FullControl/Modify`; `ReadAndExecute`/`Read` PASS, `Write/Delete/ChangePermissions/
TakeOwnership/Modify/FullControl` BLOCK. Owner/protected/reparse code не менялся;
`acl-probe.txt` — owner Administrators, `PROTECTED=True`, Users `ReadAndExecute` на MIGA и
updates, PASS. **Я запустил** `InvitationTests.exe --updater-only`: **54/54 PASS**.

**Packages — build/provenance PASS.** Baseline 1.3.36 `4DB48DD4…` 82 456 901 B; target test
1.3.37 `2B7AF964…` 82 452 805 B; обе собраны из `47d0961`. Target extract: app
`FD63C52C…`, service `C83BE3F5…`; baseline extract app тоже `FD63C52C…` (ACL fix вошёл).
Test manifest seq41 `DE9A6728…` — `miga-update verify` windows/msi **OK**; target URL/size/hash
совпадают. Это уже не старые 0113/3B1D с app `03EBDA6B`.

**VM app-driven — BLOCKED (running).** `integration-round6/baseline-acl-result.json` на
22:58:49 содержит только `msi_started` baseline 1.3.36 `/qn`; target 1.3.37 не запускался,
результата/PASS нет. Testers продолжают; package runtime **не принят**.

**Android — BLOCKED.** exact APK `9EA16E…` (1.3.21-qa); `final-round4/android/manual-9ea16eb/
90-result`: HTTPS не дошёл (`test_ca_present=false`, AVD user build, no writable system trust),
TLS trust blocker; AVD runtime/Play Protect не завершены. Это infrastructure BLOCKED, не PASS.

**Package verdict:** **BLOCKED**, не PASS. ACL code GO; пакеты provenance/identity PASS;
Windows app-driven target и Android AVD не доказаны. Для закрытия: завершить baseline→target
1.3.37 app-driven на VM с seq41/exact logs и AVD с trusted TLS/Play Protect; затем package
verdict. Public release — **NO-GO** (Authenticode/release-key/AVD/VM). MSP/site не менялись.

## 19. DOWNLOAD FIX FROM `d8fe80c`: logic PASS, regression/deliverable BLOCKED

`d8fe80c` — docs only; фактический code-fix лежит **незакоммиченным** в
`MIGA Agent/Updater/UpdateDownload.cs` (modified, 00:58). Проверка:

| Пункт | Вердикт | Деталь |
|---|---|---|
| scope/File.Move | **PASS** | `await using (var output = OpenPartial(partial))` закрывает `FileShare.None` handle до `File.Move(partial,target,overwrite:true)`; иначе move на Windows падал бы |
| UPD_FILE mapping | **PASS** | подготовка staging, OpenPartial, WriteAsync, FlushAsync, File.Move → `UPD_FILE`/`FileWriteFailed`; outer IO fallback также UPD_FILE |
| SHA/size | **PASS** | hash/размер проверяются до move; mismatch → `UPD_SIZE`/`UPD_HASH`; target cache проверяется size+hash |
| partial cleanup | **PASS** | `.partial` удаляется до старта и во всех catch; stale partial не остаётся при ошибке |
| ACL | **PASS** | `TrustedDirectory.Ensure(staging)` под `HardenDownloadStaging` (default true); ошибка → UPD_FILE; target наследует ACL каталога |
| regression test | **FAIL (P1)** | в `UpdaterTests` нет ни одного `DownloadAsync/PackageDownloader` теста; 54/54 не воспроизводит File.Move-баг, partial cleanup или UPD_FILE |
| commit/package | **FAIL/BLOCKED** | фикс не в `d8fe80c`; новых baseline/target MSI из него нет, package SHA отсутствует |

**VM evidence:** `integration-round6/TESTER-WINDOWS-ACL-RESULT.md` — W-BASE-ACL и все app-driven
**BLOCKED** (VM guest control завис после старта MSI; валидного result/exit/ARP нет). Это не
доказательство download-фикса; baseline 1.3.36 `4DB48D…` и target `2B7AF…` относятся к ACL-циклу.

**Вердикт:** download-логика **PASS**, но deliverable **BLOCKED**: нет commit, нет реального
regression, нет нового baseline MSI и VM-прогона. Нужно: закоммитить fix, добавить
`DownloadAsync`-тест (успешный move, SHA/size mismatch, partial cleanup, UPD_FILE на
File.Move/ACL), пересобрать baseline MSI и повторить VM app-driven. MSP/site/Android не
менялись.

## 20. COLD APP-DRIVEN RUN: runtime PASS, final deliverable BLOCKED

**Критерий cold-run: PASS.** `Build/qa-cold-recovery/newvm/app-result.json` + `updater.log` +
`install-1.3.37.log` подтверждают:
- readiness `ready_ms=4809` при `ready_timeout=30000` (30s diff от `9483241`; старые 4s
  действительно не уложились бы); old GUI pid 3160/session1 exited; new GUI pid 3088/session1;
- MSI exit **0**, ARP **1.3.37**, app `FD63C52C…`, service `C83BE3F5…`, driver `8DA08533…`;
  config `842C2F4A…` before=after; service Running before/after; no errors;
- post-launch 13:41:24 `RebootRequired`, после reboot 13:47:59 `Success`; old/new sessions 1;
  install log: UpdateSignal/Wait/Relaunch + `Installation success or error status: 0`.

**Но final deliverable — BLOCKED.** 30s readiness diff **не закоммичен**; baseline `FA8938…`
(app `1FF91F43…`) содержит diff, а target `2B7A…` (app `FD63C52C…`) собран **до** него. То есть
прогон проверяет fixed-baseline → old-target; после обновления в 1.3.37 остаётся 4s readiness,
и следующее обновление снова может упасть (4809ms > 4s). Для финального PASS нужен commit
30s diff, target MSI из этого commit, повтор cold app-driven.

**Тесты:** `updater-tests-ps51.log` — **60/60 PASS** под Windows PowerShell 5.1.
`updater-tests-final.log` и `updater-tests.log` содержат старый fail `recovery script hash
mismatch` (PS7/ранний прогон) — **не использовать** как финальный результат.

**Вердикт:** cold app-driven **PASS**; final package/Stage 1 **BLOCKED** до commit + rebuilt
target + повторного прогона. Это не FAIL ACL/readiness: фактические 30s readiness и успешный
переход подтверждены; блокер — незакоммиченный код и target без фикса.

## 21. PSModulePath/recovery fix from `b033f31`: BLOCKED

**Exact new MSI/run:** `3DB6EE75…` 82 444 613 B, ProductCode `{7A14B345-…}`, app `D0F9C4C1…`,
service `F1D7B6AB…`, manifest seq43 `FB5B6EE4…`. `qa-target-1337-readiness/bridge/app-result.json`
и `exact-run-verification.json`: old 5904→new 6900/session1, readiness **13163 ms** при
`ready_timeout=30000`, MSI exit **0**, ARP 1.3.37, config `5196…` preserved, service Running,
post-launch **Success**, SHA/package check PASS. **Этот exact run — PASS.**

**PSModulePath fix — FAIL (P0, uncommitted/incomplete):**
- В рабочем дереве `UpdateRecoveryHost.cs` modified; замена `new ProcessStartInfo` на
  `CreateStartInfo(plan)` оставила «хвост» initializer:
  `Arguments = plan.Arguments, ... };` после `CreateStartInfo(plan);` — **C# не компилируется**.
- `CreateStartInfo` (system PS5.1 module paths) не входит в `b033f31`/`3DB6`; MSI собран до
  правки. Продуктовый фикс PSModulePath отсутствует; `updater-tests-ps51.log` 60/60 и
  `updater-tests-winps-module-path.log` 60/60 — это тестовое окружение, не product-код.
- Нет regression на `CreateStartInfo`/inherited PS7 PSModulePath; smoke под PS7 всё ещё
  `recovery script hash mismatch`.

**1602/1618/3010/forced/control:** новых VM-логов нет. `qa-target-1337-readiness/RESULT.md`
прямо перечисляет эти сценарии как **открытые**; есть только exact-success. Это **BLOCKED**,
не PASS.

**SHA/30с:** сохранены в exact run (`msi_download=true`, readiness 13163 < 30000); это
подтверждено. Но package 3DB6 не содержит PSModulePath/recovery fix, а текущий fix не
компилируется.

**Вердикт:** exact new-MSI run **PASS**; PSModulePath/recovery fix **FAIL/BLOCKED**, отдельные
VM-сценарии **BLOCKED**. Нужно: исправить malformed `CreateStartInfo` edit, добавить
PSModulePath regression, commit, пересобрать MSI и повторить 1602/1618/3010/forced/control.
MSP/site/Android не менялись.

## 22. COMMITTED `cd907ad`/`584b131`: code PASS, package/VM BLOCKED

**Malformed edit исправлен.** `cd907ad` заменяет initializer на `CreateStartInfo(plan)` целиком;
`584b131` добавляет 70 строк regression: PS7-загрязнённый `PSModulePath` → child system-only
(`WindowsPowerShell\v1.0\Modules`), реальный readiness/`Get-FileHash`, и tamper-block
(append script после плана → `UPD_RECOVERY_PREPARE`). `git status` по коду чист; old malformed
worktree edit больше не висит. **Code verdict: PASS-P2.**

**62/62 — primary log не найден.** В `qa-target-1337-readiness` лежат только 60/60 (pre-fix);
`windows-tests-final.log` — 20 (старый). `584b131`-тестов в сохранённом primary log нет.
Заявленные 62/62 не подтверждены файлом; нужен лог именно `584b131`.

**Seq50/package — BLOCKED.** `qa-windows-scenarios-584b131/STAND-STATUS.md` (~14:50):
«exact baseline/target MSI SHA и manifest seq50 — **не получены**», dedicated VM не создана.
`release-ps7-baseline1336` содержит только build.log; MSI/seq50 в `packages` нет. Package
verdict невозможен.

**VM 1602/1618/3010/forced/control — BLOCKED/NO RUNS.** `STAND-STATUS.md` прямо:
`PLAN/STAND PREP, NO RUNS`; есть только `Prepare-ScenarioVM.ps1`, VM не создана/не запускалась.
Это не PASS; нужны primary `MainEngineThread is returning`, marker, before/after, UI.

**SHA/30с:** код `RecoveryReadyTimeout=30s`, SHA checks не изменены; exact pre-fix run 3DB6
подтвердил 30s/SHA. Для seq50 пакета эти проверки ещё не прогнаны.

**Final verdict:** **code PASS-P2; package/VM acceptance BLOCKED.** Нужны: primary 62/62 log,
MSI seq50 hash/identity/verify, dedicated VM baseline + five scenarios. После изменения пакета —
повтор затронутого. MSP/site/Android не менялись.

## 23. P1 ASSESSMENT: Add-Type/ConstrainedLanguage и ready TOCTOU

### 23.1 Add-Type под ConstrainedLanguage — **P2**, не P1

**Фактическая политика на VM CONTROL:** `vm-control-584b131/control-updater.log` — recovery
`ready_ms=5624`/`13163`, `control-install.log` — `MainEngineThread is returning 0`,
`control-after.json` — 1.3.37/Running. Script (`UpdateRecoveryHost.cs:510-571`) вызывает
`Add-Type` **до** записи `recovery.ready`; успешный ready значит `Add-Type` разрешён, т.е.
фактический language mode — **FullLanguage**; AppLocker/WDAC/ConstrainedLanguage на VM не
включены.

**Решение P2:** на поддерживаемом/default окружении работает; при машинной политике
ConstrainedLanguage/AppLocker/WDAC `Add-Type` будет отклонён и recovery fail-closed
(`UPD_RECOVERY_*`), без обхода политики. Removing `COR_/COMPLUS_/DOTNET_/
PSExecutionPolicyPreference/__PSLockDownPolicy` (`CreateStartInfo:294-303`) — process-env
гигиена/обход env-локдауна, но **не отменяет** машинную AppLocker/WDAC-политику. Это
совместимость/support (P2), не security P1; отдельно задокументировать env-override.
**Если** заказчик требует поддержки ConstrainedLanguage — это отдельная P1-функция (не
уязвимость), но не текущий блокер.

### 23.2 Ready TOCTOU — **P2/closed существующим контролем**, не P1

- `CreatePlan` создаёт **unique per-attempt** `recovery-<guid>.ready`/`.error` (`:56-58`), не
  общий предсказуемый файл; stale удаляется до `Process.Start`.
- Каталог `%ProgramData%\MIGA\recovery\<release>` проходит `TrustedDirectory.Ensure`
  (owner Admin, protected DACL, Users ReadAndExecute; concrete write mask); unprivileged user
  не может создать/подменить ready. `TrustedDirectory.Ensure` failure fail-closed.
- `Start` валидирует `wait_ok`, `installer_pid`, `recovery_pid` и liveness 250 мс; ready без
  nonce не даёт преимущества стандартному пользователю. Атакующий Admin/SYSTEM уже может
  менять install/service/MSI — вне модели.
- **Остаточный риск:** same-admin race/ACL misconfig; это P2, не P1. Nonce не требуется при
  работающем ACL; добавлять только если ACL нельзя гарантировать.

**Итог приоритетов:** Add-Type/ConstrainedLanguage — **P2**; ready TOCTOU — **P2 (closed)**;
P1 по этим двум нет. VM CONTROL PASS на `74ED/4F7D` подтверждает FullLanguage/recovery, но
финальные пакеты после env-фикса ещё не проверены; package verdict остаётся отдельным.
