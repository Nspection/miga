# MIGA · КТ-1 · отчёт о проверках, пробелах и условиях сверки

**Дата:** 18.12.2026. **Срез:** `76957807699ee8a92fab1b5c32180d6c07246bd1` (HEAD). **Предмет:** [design/index.html](</D:/miga-dev/design/index.html>) — локальный прототип экрана «Туннель» для Android и Windows.

## 1. Короткий результат

Контрольная точка 1 выполнена в границах, разрешённых заданием: составлена карта покрытия; сделан работающий локально прототип «Туннеля» для двух платформ; выполнены доступные проверки; результаты и пробелы перечислены ниже. **Реальные APK/MSI, службы, VPN, SSH-подключения и сетевые клиенты не собирались, не устанавливались и не запускались.** Прототип не является доказательством «1 в 1».

| Проверка | Результат | Доказательство |
|---|---|---|
| Модель состояний и поведения (Node, без браузера) | **PASS 32/32** | [verification/model-report.json](</D:/miga-dev/design/verification/model-report.json>), [tests/model.test.mjs](</D:/miga-dev/design/tests/model.test.mjs>) |
| Реальный браузер (Chrome `159.0.8154.59`, headless, CDP, `file://`) | **PASS 26/26**, 21 скриншот, 0 ошибок JS, 0 HTTP(S)-запросов | [verification/browser-report.json](</D:/miga-dev/design/verification/browser-report.json>), [verification/screenshots/](</D:/miga-dev/design/verification/screenshots/>) |
| Статическая проверка модулей и ресурсов | **PASS 7/7** JS-файлов синтаксически валидны; иконки совпадают по SHA-256 с оригиналами; сетевых API в production-JS нет | [verification/static-checks.json](</D:/miga-dev/design/verification/static-checks.json>), [verification/asset-hashes.json](</D:/miga-dev/design/verification/asset-hashes.json>) |
| Проверка ссылок документов на исходники | **PASS** — 256 ссылок, все ведут к существующим файлам, диапазоны строк в пределах файлов | [verification/doc-links-report.json](</D:/miga-dev/design/verification/doc-links-report.json>), [tests/check-doc-links.mjs](</D:/miga-dev/design/tests/check-doc-links.mjs>) |
| Соответствие исходников опорному коммиту | HEAD = `7695780…`; UI-пути `miga_android/app`, `miga_android/core`, `MIGA Agent`, `MIGA Admin`, `Shared` не имеют diff/status относительно него | [verification/static-checks.json](</D:/miga-dev/design/verification/static-checks.json>), [verification/source-sha256.txt](</D:/miga-dev/design/verification/source-sha256.txt>) |
| Визуальная экспертная проверка скриншотов | Выполнена по ключевым состояниям (Android light/dark, draft, empty, full, dialog, compact 200%; Windows connected, minimum, draft, error, lists, menu) | [verification/screenshots/](</D:/miga-dev/design/verification/screenshots/>) |
| Сверка пиксель-в-пиксель с реальными APK/MSI | **BLOCKED** — реальные сборки не запускались по условию задания | раздел 5 |

## 2. Что именно проверено

### 2.1. Модель поведения (32 проверки)

Проверялись воспроизводимые функции без DOM:

- Android: 16 значений `Phase`; тема SYSTEM/LIGHT/DARK; отсутствие кнопки применения при чистом снимке; черновик и успешное/ошибочное применение с сохранением черновика; повтор; блокировка пустого набора; автоматическое применение черновика при следующем запуске; отмена ожидания и остановка; тумблер при работающем VPN с сохранением черновика; успех/откат смены режима; смена профиля (диалог/отмена/подтверждение/выключенный VPN); блокировка на `STARTING`; переход в «Маршруты» без правил и DIRECT=false; отсутствие профилей; внешние add/clear/revert; счётчик списков и pending.
- Windows: чистая подтверждённая сессия; приоритет и точные тексты статусов; черновик и `Apply`; ошибка применения + warning-уведомление; возврат к действующим правилам; нечувствительность сравнения правил к порядку и регистру; тумблер при работе (только действующие правила, черновик остаётся) и откат; смена профиля в split без перезапуска и в full с применением; смена режима во время `stopped`; запуск из `stopped` с черновиком и ошибка запуска; остановка и очистка applied без потери desired; нет профилей/один профиль; совместимый вход; списки.

### 2.2. Браузерные проверки (26 проверок)

Скрипт [tests/browser-smoke.mjs](</D:/miga-dev/design/tests/browser-smoke.mjs>) запускает установленный Chrome в headless-режиме через CDP без npm-пакетов, открывает файл по `file://`, эмулирует мышь/клавиатуру и проверяет:

- загрузку всех локальных ресурсов; отсутствие http(s)-ресурсов и сетевых API;
- размеры кадра Android `412×915`, круглой кнопки `236 dp`, 4 вкладки; тему light → dark реальным изменением контрола стенда;
- черновик → реальный клик «Применить изменения» → ошибка с сохранением черновика и inline-сообщением; повтор → applied обновлён, кнопка исчезла;
- пустой набор: disabled-кнопка и точный текст `EMPTY_SET_CANNOT_APPLY`; клик не меняет состояние;
- тумблер: `applying`/`Применяем режим VPN…`, откат по ошибке, затем успешное применение только к `applied`-правилам с сохранением черновика;
- смену профиля: popup → диалог → «Отмена» → повтор → «Применить»; изменяются applied/saved, черновик сохраняется;
- выключенный VPN + черновик: кнопки нет, после клика по кругу переход `PREPARING → STARTING → RUNNING → REPLIED`, applied включает черновик, кнопка не появляется;
- ошибку запуска: `UNAVAILABLE` + snackbar «Не удалось запустить туннель»;
- Android `360×740`, `fontScale 2`: 2 строки навигации по 2 вкладки, `splitLabel` 26 px, нет горизонтального overflow;
- список на Туннеле: `2 из 3 действует`, pending-подпись, применение;
- внешние add/revert/clear в стенде;
- Windows: `1000×570`, `855×530`, зелёная кнопка, 208 px круг; ошибка Apply с warning-уведомлением, закрытие уведомления, inline-ошибка, успешный повтор; тумблер с режимом `mode`, применением только действующих правил и сохранением черновика; смена профиля в split без busy, popup, single-карточка; запуск из stopped с черновиком и отказ запуска с сохранением черновика; busy/lists/compat; парный цикл stop/start; `BringIntoView` для inline-ошибки; Escape закрывает popup; отсутствие кнопок без доступного имени;
- сохранение темы, сценария и черновика после `location.reload()`;
- все 16 фаз Android рендерятся с непустыми статусом и подписью кнопки;
- после всех сценариев: `pageErrors.length == 0`, среди запросов нет `http://`/`https://`.

Это проверка **прототипа**, а не APK/MSI. Скриншоты — в [verification/screenshots/](</D:/miga-dev/design/verification/screenshots/>), обзор всей страницы стенда — [verification/host-page.png](</D:/miga-dev/design/verification/host-page.png>). Ключевые снимки экрана:

- [01-android-light-connected.png](</D:/miga-dev/design/verification/screenshots/01-android-light-connected.png>), [02-android-dark-connected.png](</D:/miga-dev/design/verification/screenshots/02-android-dark-connected.png>), [04-android-apply-error.png](</D:/miga-dev/design/verification/screenshots/04-android-apply-error.png>), [07-android-profile-dialog.png](</D:/miga-dev/design/verification/screenshots/07-android-profile-dialog.png>), [09-android-compact-200.png](</D:/miga-dev/design/verification/screenshots/09-android-compact-200.png>);
- [11-windows-connected.png](</D:/miga-dev/design/verification/screenshots/11-windows-connected.png>), [12-windows-minimum.png](</D:/miga-dev/design/verification/screenshots/12-windows-minimum.png>), [13-windows-apply-error-notification.png](</D:/miga-dev/design/verification/screenshots/13-windows-apply-error-notification.png>), [14-windows-apply-error-inline.png](</D:/miga-dev/design/verification/screenshots/14-windows-apply-error-inline.png>), [16-windows-profile-menu.png](</D:/miga-dev/design/verification/screenshots/16-windows-profile-menu.png>), [19-windows-lists.png](</D:/miga-dev/design/verification/screenshots/19-windows-lists.png>).

### 2.3. Статика и ресурсы

- `node --check` для всех семи production-модулей — PASS.
- `static-checks.json`: в production-JS нет вызовов `fetch`/`XMLHttpRequest`/`WebSocket`/`EventSource`; в `index.html` и CSS нет http(s)-ссылок; все локальные ссылки страницы ведут к существующим файлам (финальный прогон — PASS).
- `asset-hashes.json`: `design/assets/android/ic_launcher_foreground.png` байт-в-байт равна `miga_android/.../drawable-nodpi/ic_launcher_foreground.png`; `design/assets/windows/miga.ico` равен `MIGA Agent/Icon.ico`.
- `source-sha256.txt`: 29 ключевых файлов-источников с SHA-256 и строкой опорного коммита. Это снимок для воспроизводимости, не подпись релиза.

### 2.4. Что проверено экспертно по скриншотам

Визуально сверены ключевые элементы с исходниками: композиция Android (заголовок `22sp`, круг `236dp`, две панели `14dp`-радиуса, M3 Switch, нижняя навигация 4 вкладок, цвета `variantLight`/`variantDark`), Windows (`1000×570`, `170` навигация, `420` стек, `208×208` круг, `275×56` карточка, track `32×18`, thumb `12×12`, `Apply` под разделителем, тёмные notification-карточки), оба состояния «есть черновик» и «ошибка применения».

Визуальный осмотр **не является** измерением реального рендера. В частности, локально доступен Roboto, но фактический выбор шрифта в конкретном браузере/ОС и метрики строк нужно сверять на реальных устройствах; WPF-контролы используют системный Fluent-ресурс, который в HTML только приближен.

## 3. Известные пробелы и упрощения КТ-1

| Область | Что не реализовано или упрощено | Последствие для приёмки |
|---|---|---|
| Другие экраны | Все остальные разделы/диалоги/редакторы из [COVERAGE.md](</D:/miga-dev/design/COVERAGE.md>) обозначены «только карта»; переходы из «Туннеля» показывают честную заглушку | Их нельзя принимать по этому прототипу |
| Редактор правил | В КТ-1 черновик меняется **внешними** кнопками стенда, а не экраном «Маршрутизация» | Не доказан реальный ввод/валидация/конфликты правил |
| Списки | В «Туннеле» есть отображение, счётчик, pending и применение для синтетической библиотеки; нет редактора списков, конфликтов, серверов в строке, лимитов 100/1000; равенство вкладов упрощено | Полный режим списков не принят |
| Поля конфигурации | Не моделируются `TunnelMaxMss`, `LogLevel`, `DnsResolverEnabled`, `KeepSplitAfterLastProfile`, `PendingPackageRouting`, метаданные профилей и приглашений | Диалоги/валидация этих полей не проверены |
| Черновик Windows | Не моделируются `.draft.json`, конфликты внешних изменений, запросы подтверждения пересечений, ревизии диска; сравнение только правил и списковой библиотеки; ошибка старта — синтетическая строка | Не доказаны конкурентные сценарии и реальные тексты ошибок |
| Android service | Таймерные переходы — синтетические; не моделируются permission denied, `SessionChangedException`, `CommitUnknown`, `RollbackFailed`, legacyChoices, реальные `prepareSnapshot`/`prepareConfirmedSnapshot`, DataStore/KeyStore, kill/restore | Диаграмма состояний упрощена; проверка только логики экрана |
| Android `applyError` | Строка ошибки применения в прототипе — синтетическая (`Не удалось применить настройки VPN: служба не подтвердила изменения`); в исходнике берётся из исключения | Точный текст ошибки требует сверки |
| Windows уведомления | Нет карточки Progress и очереди уведомлений со всеми полями; warning/error/success показаны | Полный NotificationCenter не проверен |
| Темы Windows | Переключателя темы в исходнике нет; прототип только светлый. Системные DynamicResource Fluent-контролы не проверены | Тёмная/контрастная Windows-тема не заявляется |
| Системная оболочка | Не показаны системные бары Android, safe-area/insets, density, IME, край экрана; не показан реальный non-client/DPI Windows | Реальные размеры и системные отступы требуют сверки |
| Анимации/состояния | Ripple, hover/pressed WPF, scroll-бары Compose, анимации перехода фаз, звуковые/тактильные сигналы не воспроизводятся полностью | Не проверять как пиксельный эталон динамики |
| Доступность | Проверены имена кнопок, роли switch/диалогов, Escape, фокус popup; нет полного WCAG-аудита, focus trap, возврата фокуса, TalkBack/Narrator/UIA, контрастной проверки | Требует отдельной доступностной приёмки |
| Сохранение | localStorage стенда; переходные состояния при перезагрузке возвращаются к последнему устойчивому снимку; нет нативных файлов/DataStore | Не доказывает восстановление после kill/сбоя |
| Сборка/выпуск | Не собирались APK/MSI/сервер; нет реальных SHA-256 артефактов, подписей, установки/обновления/отката | Все пункты раздела 5 остаются открытыми |

## 4. Ограничения проверяющей среды

- Windows-хост, PowerShell, Node.js `v22.19.0`, Google Chrome `159.0.8154.59`; браузерный прогон — headless Chrome via CDP, viewport 1700×1400, масштаб 1. Microsoft Edge в этом прогоне не проверялся, хотя скрипт его поддерживает.
- Все проверки выполнялись локально; сеть не использовалась. Приложение не запускалось, служба не вызывалась, установка не выполнялась.
- Тесты браузера ускоряют синтетические таймеры через `MigaDesign.api.setTimingScale(0.6)`; реальные задержки Android/Windows не измерялись. Ручной просмотр возможен без ускорения через сам `index.html`.
- `localStorage` очищается в новом временном профиле браузера; проверка сохранения выполнялась внутри одного профиля после `location.reload()`.

## 5. Что обязательно требует сверки на реальных сборках

Ниже — не «мелкие замечания», а **непроверенные условия приёмки**. По условию КТ-1 реальные клиенты, установки, подключения и публикации не запускались, поэтому для всех строк статус `BLOCKED`, а не `PASS`. Логи реальных сборок отсутствуют, потому что сборки не создавались; после их появления логи нужно приложить к матрице выпуска по [RELEASE_COMPATIBILITY.md:15–21](</D:/miga-dev/RELEASE_COMPATIBILITY.md#L15-L21>).

| Что сверять | Точная версия/сочетание | Сценарий | Статус КТ-1 |
|---|---|---|---|
| Android: реальный рендер | APK `1.3.19` (`versionCode 25`), `org.miga.android`, `minSdk 29`, Compose BOM `2026.02.01` | «Туннель» в light/dark/system; `412×915`, `360×740`, `480×960`; `fontScale 1.0/1.3/1.75/2.0`; density; статус/навигационные бары, edge-to-edge, поворот; Roboto/line-height/auto-size; M3 Switch/AlertDialog/OutlinedButton; TalkBack | **BLOCKED** — APK не собирался/не запускался |
| Android: VPN и permission | Тот же APK + конкретное устройство/ОС | permission granted/denied; `PREPARING → STARTING → RUNNING → REPLIED`; отмена; `STOPPING → STOPPED`; `UNAVAILABLE/REVOKED`; kill/restore; `SessionChangedException`, `CommitUnknown`, `RollbackFailed` и точные пользовательские тексты | **BLOCKED** |
| Android: сохранение и миграции | `SavedSettings` schema 6, `RoutingLists` v1, DataStore/KeyStore | перезапуск, обновление с предыдущей поддерживаемой базы, повреждённые данные, черновик при следующем запуске, миграция приглашений | **BLOCKED** |
| Windows Agent: визуальные метрики | `MIGA.exe` Agent `1.3.5` (`FileVersion 1.3.5.0`), .NET `10.0.14` runtime, WPF/Fluent | 1000×570, 855×530, 1200×720; 100–200% DPI; реальные размеры Fluent Button/ComboBox/ScrollBar, Popup, тень, focus visual, BringIntoView, длинные имена, клавиатура | **BLOCKED** — WPF-клиент не запускался |
| Windows: служба и сеть | `MigaClient` `1.3.0.0` + WinDivert + Agent `1.3.5` | SCM start/stop, reload с ожиданием ревизии, статусы ready/connecting/recovering/unavailable/partial/error/busy, ошибка Apply и откат, `.draft.json`, повтор, сохранение при закрытии | **BLOCKED** |
| Windows: администрирование | `MIGA Admin` `1.3.0` (отдельное приложение) и встроенная панель в Agent, `ServerAdmin`-пакет при наличии | SSH/панель, приглашения, порты, диагностика; проверить, что отдельный `MIGA Admin.exe` не ожидается в MSI без отдельного условия | **BLOCKED** — реальные подключения запрещены |
| MSI-установка | `MIGA-1.3.34-x64.msi`, `UpgradeCode 2654C1FC-1389-4A26-8E91-7BC1FEF638DC`, `perMachine`, Windows 10 2004+ x64; `ServerAdmin` — только при переданном пакете | чистая установка, обновление с поддерживаемой базы, отмена/сбой/повтор, состояние службы, удаление, сохранение данных, in-app handshake; зафиксировать SHA-256 | **BLOCKED** — MSI не собирался/не устанавливался |
| Сервер и совместимость | Linux-сервер `1.3.0.8`, protocol 2, старые поддерживаемые версии | клиент↔сервер в обе стороны, приглашения, сохранённые/применённые маршруты, форматы данных, откат | **BLOCKED** — реальные подключения запрещены |
| Списки, редакторы, обмен, обновления | Указанные в [COVERAGE.md](</D:/miga-dev/design/COVERAGE.md>) версии | Полная функциональная приёмка соответствующих экранов и диалогов после их реализации | **BLOCKED** / не входит в КТ-1 |
| Доступность | Реальные TalkBack/Android Accessibility и Windows UIA/Narrator/High Contrast | Фокус, порядок обхода, объявления live-region, контраст, масштаб, клавиатура | **BLOCKED** |

Для каждой строки после реальной проверки нужен отдельный результат `PASS/FAIL` с логом и точным сочетанием версий, как требует политика совместимости. Сейчас ни одна из этих строк не может считаться принятой по прототипу.

## 6. Как воспроизвести проверки

```powershell
node design/tests/model.test.mjs
node design/tests/browser-smoke.mjs
node design/tests/check-doc-links.mjs
node design/tests/collect-evidence.mjs
```

Порядок: после `browser-smoke` появятся/обновятся скриншоты и `browser-report.json`; `collect-evidence` пересчитает hashes и `static-checks.json`; `check-doc-links` проверит ссылки этого отчёта и [COVERAGE.md](</D:/miga-dev/design/COVERAGE.md>). Для запуска нужен Node.js 22+ и Chrome/Edge; `CHROME_PATH` позволяет указать свой браузер. Пакеты не устанавливаются.

## 7. Вывод для ревью

КТ-1 можно ревьюить по локальному файлу [design/index.html](</D:/miga-dev/design/index.html>): интерактивный срез «Туннеля» для обеих платформ, внешний стенд состояний, 37 сценариев, воспроизводимые автотесты, 21 скриншот, карта покрытия и явные пробелы. **Заявлять соответствие «1 в 1» оснований нет**: проверены только прототип и исходники, тогда как реальные APK/MSI, системные оболочки, служба, VPN, сеть и матрица совместимости остаются `BLOCKED` до отдельной приёмки. Прошу ревью и решения о следующем этапе; до него работа остановлена.
