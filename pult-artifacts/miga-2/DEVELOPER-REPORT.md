# MIGA-2 — отчёт разработчика

Задача: MIGA-2 «MIGA-1: исправить неблокирующие находки ревью (UI/evidence/доки)».
Этап: Разработчик. Ветка `deepseek/miga-2-review-fixes` от `c0dd4ae908486b1c7dcf22e40849a2dbd2198743`
(master = origin/master). Рабочая копия `D:\miga-wt\miga-2`.

**Code-freeze SHA (все изменения кода/сборки/тестов, без evidence и этого отчёта):**
`107b018d6f7b0d28a4aad4aeccdfd549f97ba0b9`
**Итоговый SHA MIGA-2, принятый и слитый в master:** `674c853c4e34f0c8cc6d05e3c81aba106325f6ed`.
Коммит `ee91039d3f800fed3ba100952c4bcd8870c78bef` содержит результаты проверки дерева `107b018`.
Полный список коммитов — §2 и [evidence/commits.txt](../miga-1-update-source/evidence/commits.txt).

Решения владельца и команды — `pult-artifacts/miga-2/DECISIONS.md`; визуальный эталон —
`pult-artifacts/miga-2/design/index.html` (+ 29 снимков `design/shots/`), записка
`design/DESIGN-NOTE.md`. Документы совместимости: `AGENTS.md`, `RELEASE_COMPATIBILITY.md`
(не менялись).

---

## 1. Что сделано по пунктам карточки

Легенда: **PASS** — реализовано и проверено прогоном/тестом на этой рабочей копии;
**PASS (код)** — реализовано и покрыто unit-тестом, живой UI-прогон вынесен на стенд;
**BLOCKED** — требуется согласованный внешний стенд (VM/AVD/тестовый VPS), которого нет в этом
этапе; причина указана.

| № | Пункт | Что сделано (файлы) | Проверка | Статус |
|---|---|---|---|---|
| 1 | D1 канал в шапке | `Updater/UpdateTexts.cs` — `BuildLine(exeVersion)` без канала; вызов в `Views/UpdateWindow.xaml.cs` | unit: «Сборка приложения 1.3.5.0», нет слова «канал» (`UpdaterTests`) | PASS |
| 2 | D2 `MaxHeight`/200 % | `Updater/UpdateWindowLayout.cs` (формула), `Views/UpdateWindow.xaml`, `Views/UpdateSourceWindow.xaml` — «Закрыть» и ряд действий вынесены в фиксированный футер вне `ScrollViewer`; `SizeToContent=Height` сохранён | unit: `Max(320, Min(720, WorkArea−40))` = 680/440/320; сборка Agent 0 ошибок | PASS (код); визуальный прогон 100/150/200 % — BLOCKED (см. §7) |
| 3 | D4 кнопки источника | `Views/UpdateWindow.xaml` — Grid: вторичные «Изменить…»/«Вернуть официальный» слева (могут переноситься), primary «Проверить сейчас» справа | сборка; разметка | PASS (код); визуальный прогон — BLOCKED |
| 4 | D5 «Требуется перезагрузка» | `Updater/UpdateCoordinator.cs` — приоритет «доступна → перезагрузка → ошибка → нет/не проверялось»; `Updater/UpdateMarker.cs` — `RebootPending(marker, installed)`; то же условие в `Views/UpdateWindow.xaml.cs` | unit: 4 состояния и снятие флага после перезагрузки | PASS |
| 5 | D9 preflight-шаги | `Views/UpdateSourceWindow.xaml.cs` — видимый текст `{маркер} {название}`, статус в `AutomationProperties.Name`; ошибка `Assertive`, список `Polite`; `UpdateSourceWindow.xaml` | unit: `SourcePreflightStep.AutomationName` = «Манифест обновлений: готово» | PASS |
| 6 | D11 точка на Android | `VariantB.kt` — `VariantRow(showDot)`, 8 dp; `update/UpdateSourceSection.kt` — `UpdatesSettingsRow` ставит точку только при доступной версии и снимает после установки | Android unit: 345 тестов зелёные; сборка `:app:testDebugUnitTest` | PASS (код); живой экран — BLOCKED (AVD) |
| 7 | D14 текст отказа подписи | `update/UpdateSourceStore.kt` — `SIGNATURE` = «Подпись данных об обновлении не подтверждена. Источник не сохранён.», `NO_MANIFEST_STEP` | Android unit: текст и отсутствие слова «Установка» | PASS |
| 8 | D12/D13 шаги и 404 | `update/UpdateSourceSection.kt` — будущие шаги остаются «ожидание» (`SKIPPED` удалён); 404/410 → HTTPS «готово», «Манифест обновлений» — ошибка «По этому адресу нет данных об обновлениях MIGA.»; TLS — ошибка HTTPS | Android unit + сборка | PASS (код) |
| 9 | D15/D16 дата и inline | `update/UpdateSourceSection.kt` — «Проверено сегодня…» только для текущей даты, иначе дата; inline-валидация при вводе, пустое поле без ошибки | Android unit + сборка | PASS (код) |
| 10 | D17/D18/D20 админки | `MIGA Admin/DownloadSiteWindow.cs` — «Режим публикации», «Открыть страницу», дни сертификата (`days_left`), чек-лист 4 пунктов с процентом и отменой; подписи/копирование по 04-UX §2.3, подтверждения §2.5. `AdminManagement.kt` — блок «Выпуск» (версия, размеры MSI/APK), прогресс/отмена `mirror_sync` (опрос `mirror_status`), журнал в диалоге, полные тексты подтверждений; `VariantB.kt` — точка | сборка Agent/Admin 0 ошибок; Android unit 345; VPS mirror 25 | PASS (код); живой прогон админки — BLOCKED (тестовый VPS) |
| 11 | D19 страница VPS | `miga_server/miga_site_page.py` — `<summary>SHA-256 файлов (раскрывается)</summary>`; блок предыдущего выпуска только при опубликованном выпуске | `python miga_server/test_miga_mirror.py` — 25/25, включая новые проверки disabled/no-release | PASS |
| 12 | P2-1 отказ подписи на клиентах | Прогон на штатных клиентах в этом этапе недоступен; статусы W-UI-07/A-UI-05 в §6 честно **PARTIAL** | — | PARTIAL |
| 13 | P2-2 ссылка UpToDate | Артефакт `win/flow/win-42-check-result.png` относится к приёмочному набору предыдущего этапа и в git-репозитории отсутствует; правильный путь зафиксирован здесь | — | PASS (текст); артефакт — BLOCKED |
| 14 | P2-3 7 логов + `.gitignore` | `.gitignore` — аддитивное `!pult-artifacts/**/evidence/*.log`; 7 логов перегенерированы `run-evidence.ps1`; `results.json` без PASS без лога | см. §4 | PASS |
| 15 | P2-4 отчёт MIGA-1 | `pult-artifacts/miga-1-update-source/DEVELOPER-REPORT.md` — SHA `d9ae8fa3548cd38f89a42564cc741bab7120340b`; утверждение о «чистом дереве» заменено точным описанием снимка | diff | PASS |
| 16 | P3-1 копия манифеста | `test-publisher-mirror-e2e.ps1` сохраняет байты, отданные локальным HTTPS-стендом, и проверяет их совпадение с подписанным манифестом; `evidence/served-manifest.json` | e2e PASS + `served_manifest_sha256` в `publisher-mirror-e2e.json` | PASS (локальный стенд, TEST-ключи); живой тестовый VPS — BLOCKED |
| 17 | P3-2 `dumpsys` versionCode | Требуется AVD/устройство; AVD в окружении нет, физический телефон запрещён | — | BLOCKED |
| 18 | п.18 adoption seed | `update/UpdateSourceStore.kt` — `saveAdoptedSeed`, маркер `installer-adopted`, `UpdateSourceAdoption`, сохранение приоритета SEED; `UpdateCoordinator.effectiveSource()` зеркалит Windows `AdoptSeed`; `Updater/UpdateSourceStore.cs` — adopted seed + новая персонализация → «Сохранён выбранный источник…» | Android unit `installerSeedIsAdoptedAsADurableChoice`; Windows unit `п.18/P3` | PASS |
| 19 | Остальные P3 | см. §5 | — | PASS / BLOCKED по пунктам |

---

## 2. Коммиты MIGA-2 (13)

| SHA | Коммит |
|---|---|
| `169338f` | MIGA-2 Windows client: D1 build line, D2 fixed footer, D4 action row, D5 reboot entry, D9 steps |
| `13bd257` | MIGA-2 Android client: D11 dot, D12/D13 steps, D14 texts, D15 date, D16 inline, п.18 adoption |
| `86d8212` | MIGA-2 admin UIs: D17 Windows site window, D18/D20 Android site admin |
| `1d990f8` | MIGA-2 VPS: D19 page disclosure and previous release; site server and mirror hardening |
| `d0f1917` | MIGA-2 installer/tools: refresh stale v2 checksums, fail-closed VerifyPackage, publish clamp note |
| `9d77ddd` | MIGA-2 docs: DESIGNER-UX 6.1/6.3/7.3/9.6/11; MIGA-1 report SHA and worktree claim |
| `bd66ad0` | MIGA-2 design artifacts: approved mockup, design note and decisions |
| `1867862` | MIGA-2 evidence: regenerate lost logs, add missing checks, honest results.json |
| `af6b489` | MIGA-2 developer report: items 1-19, builds, evidence, compatibility and handoff |
| `1ad7322` | MIGA-2 review round 2: D14 KEY_UNKNOWN/BASE64, semantic dot, fail-closed checks |
| `107b018` | MIGA-2 docs: align 6.3/9.6 and D2 note with code; separate MIGA-1 evidence snapshots |
| `ee91039` | MIGA-2 evidence (повторный прогон round 2): все логи, `results.json`, три build-лога, `candidate.txt` |
| `674c853` | MIGA-2 developer report round 2: D14 blocking fix and review round results |

MIGA-2 слита в `master` fast-forward от `c0dd4ae` до `674c853`.

---

## 3. Сборки и юнит-тесты (отдельно от живого прогона)

| Проверка | Команда | Результат |
|---|---|---|
| tools .NET (v1+v2, frozen vectors) | `dotnet run --project tools/update-manifest/tests/Miga.UpdateManifest.Tests/Miga.UpdateManifest.Tests.csproj -c Release` | **82/82 PASS** (`evidence/tools-dotnet-tests.log`) |
| Python verifier | `python tools/update-manifest/python/test_miga_manifest_verify.py` | **22/22 PASS** (`evidence/tools-python-verifier-tests.log`) |
| VPS mirror + page + static HTTPS | `python miga_server/test_miga_mirror.py` | **25/25 PASS** (`evidence/vps-mirror-tests.log`) |
| Windows Agent | `dotnet build "MIGA Agent/MIGA Agent.csproj" -c Release` | **0 ошибок** (`evidence/windows-agent-build.log`) |
| Windows suite (invitations/migration/updater) | `dotnet run --project "MIGA Agent/tests/InvitationTests.csproj" -c Release` | **PASS**, updater core **85 кейсов** (`evidence/windows-tests.log`) |
| ClientUi named-lists | `dotnet build "MIGA Agent"` → `dotnet build ClientUi --no-dependencies` → `ClientUiTests.exe` | **PASS**, exit 0 (`evidence/windows-clientui-tests.log`) |
| Android unit | `gradlew.bat --offline :app:testDebugUnitTest` | **345 тестов, 0 failures/errors** (`evidence/android-unit-tests.txt`); ненулевой exit кода Gradle — известная гонка очистки `build-support.ps1`, PASS считается по XML (как в MIGA-1) |
| MSI: UpdateCA/ServiceState/WiX (синтетический payload) | `MSBuild` + `dotnet build` (WiX 7.0.0, restore перед сборкой) | **PASS**, MSI собран (`evidence/msi-*.log`, `msi-contract-synthetic.json`) |
| VerifyPackage contract/upgrade/personalized | `MigaInstaller.Wix/tests/VerifyPackage.ps1` | **PASS** (`evidence/verifypackage-*.json`) |
| CA origin rules | `test-updateca-rules.ps1 -UpdateCaDll …` | **PASS** (`evidence/updateca-rules.log`) |
| Локальный стенд (TEST-ключи) | `tools/update-publish/stand-v2.ps1` | **PASS** (`evidence/local-stand.log`) |
| publisher → mirror → HTTPS e2e | `test-publisher-mirror-e2e.ps1` | **PASS**, манифест байт-в-байт (`evidence/publisher-mirror-e2e.log`, `served-manifest.json`) |
| Admin bundle | `miga_server/build-admin-bundle.py` + `tar` проверка `SHA256SUMS` | **PASS** (`evidence/admin-bundle.json`) |

Три Windows build-лога пересняты на чистом принятом SHA `674c853`. Исторические
снимки, UIA и замеры перечислены в [манифесте UI](ui-acceptance/MANIFEST.md).
На 150 % системный `LogPixels=144`, окно 840×636 px. На 200 % нижние 14 px перекрыты
панелью задач, кнопка «Закрыть» видна. Оценки высоты в §1 относятся к формуле и unit-тесту.
[Верификация Linux admin bundle](../miga-3/evidence/admin-bundle.json) переснята при MIGA-3.

Сборка и живой прогон разделены: ни одна установка на VM/устройство, ни один запрос к боевому
VPS/DNS/сертификатам не выполнялись. Установка MSI/APK на стенд — этап приёмки, не этот.

---

## 4. Evidence

`pult-artifacts/miga-1-update-source/evidence/`.

**Точная история (уточнение round 2).** В базе `c0dd4ae` отсутствовали **7 файлов**, на которые
ссылался `results.json`: `windows-clientui-tests.log`, `updateca-rules.log`,
`publisher-mirror-e2e.log`, `msi-upgrade-wix-build.log`, `verifypackage-contract.log`,
`verifypackage-personalized.log`, `verifypackage-upgrade.log`. Ещё **7 `.log` были tracked, но
stale** (не соответствовали ни SHA, ни рабочей копии MIGA-2): `admin-bundle-build.log`,
`android-unit-tests.log`, `local-stand.log`, `msi-personalizer.log`,
`tools-python-verifier-tests.log`, `vps-mirror-tests.log`, `windows-tests.log` — например,
`windows-tests.log` начинался с `attempt=1 exit=-532462766` (падение процесса .NET), а
`android-unit-tests.log` содержал путь `D:\miga-wt\miga-1-update-source`. Причина потери
изменённых логов — правило `.gitignore` `*.log`; добавлено аддитивное исключение
`!pult-artifacts/**/evidence/*.log`.

Все 7 stale-логов и 7 отсутствовавших файлов перегенерированы полным прогоном `run-evidence.ps1`
(round 2). Отдельно перегенерированы из текущей рабочей копии три build-лога, которые ведёт не
`run-evidence.ps1`: `windows-agent-build.log`, `windows-admin-build.log`,
`windows-tests-build.log` (шапка каждого содержит команду, путь рабочей копии и HEAD; все три —
`Ошибок: 0`).

`results.json` для исторического прогона перечислял проверки со ссылками на лог/JSON в `evidence/`.
`msi-synthetic-contract` в первом прогоне был `FAIL` (WiX без restore) и не переписан на PASS до
успешного прогона: исправление — restore перед сборкой в `run-evidence.ps1`, затем полный
повторный прогон; в round 2 все 15 записей — PASS.

`candidate.txt` и `commits.txt` фиксируют принятую версию MIGA-2. `worktree-status.txt` относится к отдельному прогону на `107b018`. Прежние снимки MIGA-1 сохранены в `candidate-miga-1.txt` и `worktree-status-miga-1.txt`. Новые прогоны пишут в отдельный внешний каталог.

P3-1: локальный HTTPS-стенд отдаёт байты, сохранённые в `evidence/served-manifest.json`; SHA-256
файла совпадает с `manifest_sha256` подписанного манифеста (`publisher-mirror-e2e.json`,
`served_manifest_sha256`). Копия с боевого/тестового VPS в этом этапе не снималась.

---

## 5. Остальные P3 код-ревью

| Пункт | Что сделано | Статус |
|---|---|---|
| `_default_access_probe` без sudo | `miga_server/miga-mirror.py`: при отсутствии `sudo`/`OSError` — откат на проверку битов режима, CLI возвращает структурированный `site_permissions_invalid`, а не `FileNotFoundError` | PASS |
| 0700 на `/etc/miga-site` → 711 | Комментарий у `_ensure_mode(parent, mode | 0o011)`: каталог становится 0711 (traverse без листинга), путь TLS должен быть известен | PASS (документация) |
| `VerifyPackage.ps1` | `update_source_validation` = фактически проверенная совокупность (одно действие, порядок до `InstallValidate`, совпадение хэша CA); отсутствие build-DLL — ошибка, а не пропуск | PASS |
| ICE61 в синтетических сборках | Остаётся предупреждением `WIX1076` (same-version range 1.3.40/1.3.40) — это ожидаемо для синтетического контрактного пакета; зафиксировано в сообщении коммита | PASS (документация) |
| `miga-site.py`: HEAD читает файл, нет таймаутов/лимита | HEAD отвечает по `stat()`, GET стримится чанками; `timeout=15` на соединение; не более 64 одновременных соединений, при переполнении — 503 | PASS |
| `publish-v2.ps1` Sequence=1 clamp | Комментарий + release-checklist: после первого выпуска использовать `Sequence >= 3`, иначе v1-счётчик не растёт | PASS (документация) |
| adopted seed + новая персонализация | Windows/Android резолверы: сохранённый источник побеждает, текст «Сохранён выбранный источник. Предложение установщика не применяется.»; тесты на обеих платформах | PASS |
| Android «Отменить проверку» не прерывает HTTP | Ограничение задокументировано в коде и здесь: отмена действует между шагами; текущий блокирующий вызов доходит до конца, ничего не сохраняется | PASS (ограничение) |
| CA/клиент `TrimEnd('.')` | `MIGA Admin/AdminConfigService.cs` — явный комментарий о DNS-эквивалентности и обрезке всех точек; тест `AdminAutosaveTests` (совпадение с точкой и несовпадение с чужим хостом) | PASS |
| Python `normalize_origin` IPv4/IPv6 | Python уже канонизировал IPv6; Android **не принимал** публичные IPv6-литералы — добавлены разбор, проверка публичности и RFC 5952-канонизация (`canonicalIpv6`), тест | PASS |
| `stand-v2.ps1` `OutRoot` в temp | Уже по умолчанию `%TEMP%\miga1-stand`, если `-OutRoot` не задан; проверено чтением скрипта, изменений не потребовалось | PASS (проверено) |
| QA-пароли в старых логах | Новые секреты не добавлялись; старые QA-пароли в унаследованных логах — отдельная гигиеническая задача (ротация/вычистка), в этом этапе не тиражируются | Открыто (вне MIGA-2) |

Дополнительно найден и исправлен **дефект базовой ветки**: `tools/update-manifest/testdata-v2/SHA256SUMS`
не совпадал с закоммиченными байтами `keyring.json` (хэш CRLF-варианта `52b76b…` вместо LF
`5eb07c…`) и `vectors.json`; из-за этого tools-набор на `c0dd4ae` падал 1/82. Обновлены две
строки `SHA256SUMS` под закоммиченные подписанные векторы (сами векторы/манифесты не менялись),
итог — 82/82.

### 5.1 Review round 2 (правки после код-ревью)

| Пункт | Что сделано (файлы) | Проверка | Статус / доказательство |
|---|---|---|---|
| **D14 (блокирующее)** | `UpdateSourceSection.kt`: сигнатурная ветка `lastResultText` вынесена в `signatureCodes` и включает `KEY_UNKNOWN` и `BASE64` (плюс `ENVELOPE`, `SIG_INVALID`, `CANONICAL`, `SCHEMA`); функция стала `internal` для теста | unit `signatureFailuresFromTheLastCheckUseTheSourceText`: 6 сигнатурных кодов → текст §3.6, контрольные `UPD_SOURCE_UNREACHABLE`/`UPD_FETCH` → свои тексты | PASS, Android 347 тестов |
| P2-3 | `windows-agent-build.log`, `windows-admin-build.log`, `windows-tests-build.log` перегенерированы из `D:\miga-wt\miga-2`; в шапке — команда, путь, HEAD; ссылки в §3 отчёта | три лога: `Ошибок: 0`; путь MIGA-1 в них отсутствует | PASS |
| P2-4 | `evidence/candidate-miga-1.txt`, `evidence/worktree-status-miga-1.txt` восстановлены из `bd66ad0`; отчёт MIGA-1 ссылается на них, `candidate.txt`/`worktree-status.txt` описаны как снимки MIGA-2 | `git show bd66ad0:…` == новые файлы | PASS |
| P3-2 | `VerifyPackage.ps1`: `ContainsKey('ValidateUpdateSource')` и `ContainsKey('InstallValidate')` до `-lt`; `[int]`-приведение | VerifyPackage contract/upgrade/personalized PASS в повторном прогоне | PASS |
| P3-3 | `DESIGNER-UX.md` §6.3 — текст «…этого сайта…» как в Windows/Android; §9.6 — «Включить» default (Enter), «Отключить» → «Отмена» default (Enter/Esc), как в `DownloadSiteWindow` и 04-UX §2.5 | сверка текста/кода | PASS |
| P3-4 | `UpdateSourceStore.kt`: `isOfferNewer` (числовые компоненты, терпит суффикс `-qa`); `UpdatesSettingsRow` использует его вместо строкового `!=` | unit `availableDotUsesASemanticVersionComparison` (9 кейсов) | PASS |
| P3-5 | Комментарий `canonicalIpv6`: RFC 5952-сжатие у Android/Python, .NET сохраняет литерал как введён — сравнение после нормализации, не побайтно | чтение кода | PASS (документация) |
| P3-6 | `DownloadSiteWindow.cs`: `SetChecklist(3, "✓", release ?? "версия неизвестна")` | `windows-admin-build.log`/`windows-agent-build.log`: CS8604 в этой строке отсутствует, `Ошибок: 0` | PASS |
| P3-7 | `DESIGN-NOTE.md` §4/§6/§10: принятая формула `Max(320, Min(720, WorkArea−40))` и фиксированный футер, вариант A помечен как отклонённый | чтение документа | PASS |
| P3-1 (формулировка) | §4 отчёта: 7 файлов отсутствовали, ещё 7 tracked-логов были stale (с примерами `exit=-532462766` и путём MIGA-1) | §4 | PASS |

Повторные прогоны round 2: Android **347** тестов (0 failures), tools **82/82**, Windows updater core
**85** кейсов, VPS **25/25**, Python verifier **22/22**, сборки Agent/Admin/tests — `Ошибок: 0`;
полный `run-evidence.ps1` — 15/15 PASS.

---

## 6. Матрица статусов приёмки (честно)

| Проверка | Статус | Доказательство / причина |
|---|---|---|
| W-UI-07 «отказ подписи» (Windows UI) | **PARTIAL** | unit/логика и тексты покрыты; живой UI-прогон требует Windows VM (следующий этап) |
| A-UI-05 «отказ подписи» (Android UI) | **PARTIAL** | тексты и preflight покрыты unit-тестами; живой прогон требует AVD/устройство |
| D2 «Закрыть» без прокрутки 100/150/200 % | **PARTIAL** | формула и структура футера покрыты тестом; визуальный замер — на стенде |
| D17/D18 админки | **PARTIAL** | код собран, VPS-модуль покрыт 25 тестами; живой прогон админки — на тестовом VPS |
| Установка/обновление MSI на базе 1.3.35/1.3.36 | **BLOCKED** | запрещено трогать VM `MIGA-QA-Acceptance-20261208`; установка — этап приёмки |
| APK на устройстве, `dumpsys` versionCode | **BLOCKED** | AVD/устройство отсутствуют, физический телефон запрещён |
| Живой тестовый VPS (манифест, HTTPS) | **BLOCKED** | доступ к тестовому VPS не предоставлен в этом этапе |

---

## 7. Совместимость

Не менялись: wire-формат и коды `UPD_*`, схема манифеста v2, `.miga-source`/`.miga`,
`MigaInstaller.Wix/**` (кроме тестового `VerifyPackage.ps1`), `MIGA Agent/Updater/UpdateInstaller.cs`,
персонализаторы, протокол `miga_server/`, официальный v1-канал, `RELEASE_COMPATIBILITY.md`,
VPN-профили/правила/именованные списки. Изменения — тексты, состояния UI, порядок шагов
preflight, хранение выбранного источника (seed adoption) и hardening сервера; формат данных
обновления не менялся. Сочетания «старый клиент ↔ новый сервер» и наоборот не затронуты
(манифест/коды/эндпоинты те же); проверены unit-тестами обеих платформ и 25 тестами VPS-модуля.

---

## 8. Осталось / BLOCKED

1. Живой прогон UI на Windows (100/150/200 %, D2/D4/D17) и Android (D11–D18) — следующий этап
   на согласованном стенде (VM/AVD). Скриншоты — по снимкам макета `design/shots/`.
2. Установка/обновление MSI на заявленных базах, APK на устройстве, `dumpsys versionCode` —
   требуют согласованного экземпляра и окна; в этом этапе запрещены.
3. Копия манифеста с тестового VPS (P3-1) — локальный стенд закрыт; живой VPS недоступен.
4. P2-2: артефакт `win/flow/win-42-check-result.png` находится вне git (приёмочный набор
   предыдущего этапа); ссылку в трекере нужно поправить на этот путь.
5. Старые QA-пароли в унаследованных логах — отдельная гигиеническая задача (ротация).

---

## 9. Handoff

- **Ревьюеру:** смотреть коммиты `169338f..bd66ad0` + evidence/report; ключевые места —
  `UpdateWindowLayout`/`UpdateWindow.xaml` (D2/D4), `UpdateCoordinator.EntryStatus` +
  `UpdateMarkerStore.RebootPending` (D5), `UpdateSourcePreflight`/`UpdateSourceWindow.xaml.cs`
  (D9), `UpdateSourceStore.kt` (D12–D16, п.18, IPv6), `DownloadSiteWindow.cs` (D17),
  `AdminManagement.kt` (D18/D20), `miga_site_page.py` (D19), `VerifyPackage.ps1`/`SHA256SUMS`
  (P3). Прогоны воспроизводятся `pult-artifacts/miga-1-update-source/run-evidence.ps1
  -Scratch <вне репозитория>`.
- **UI-пользователю:** макет `pult-artifacts/miga-2/design/index.html` (29 снимков); тексты —
  `DESIGNER-UX.md` §6.1/§6.3/§7.3/§9.6/§11 и 04-UX.
- Границы: ничего не устанавливалось на VM/устройства, боевой VPS/сайт/DNS/сертификаты не
  затрагивались, секретов в коммитах нет (тестовые ключи — только в scratch вне репозитория).
