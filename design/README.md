# MIGA 1.4.12 — интерактивные макеты Windows и Android

## MIGA-39 · Восстановление приглашений

В [общем HTML](MIGA-1.4.12.html) выберите платформу, экран и условие в строке «MIGA-39 · Приглашения». Нажмите «Открыть». Повторное открытие загружает новый набор демоданных.

- «Создать приглашение» → имя → «Создать». Для маршрута через Finland раскройте дополнительные настройки и включите зеркало. Попробуйте «Долгая автопроверка», «Сбой после резерва», «Нет ответа после выдачи», «Одноразовый ключ утерян».
- «Зеркало Finland» → «Алексей» → «Удалить с зеркала». На «Приглашения NewYork» откройте «Дом» → «Отозвать доступ». Для «Незавершённая выдача» действие меняется на «Отменить настройку».
- Откройте эти экраны с условием «Второй сервер недоступен». После подтверждения выберите «Без ошибок» **без повторного открытия**. Так имитируется восстановление связи. Отдельно проверьте «Нет статистики» и «Устройства» → «Одноимённые устройства».
- Проверка из корня — `node design/review/recovery39.mjs`. Путь к временным снимкам выводится в консоль.

## MIGA-37 · Единые приглашения

Откройте [общий HTML](MIGA-1.4.12.html), выберите платформу, в строке «MIGA-39 · Приглашения» выберите экран и нажмите «Открыть». Работа идёт на тестовых данных. «Выйти из MIGA-39» перезагружает макет и сбрасывает изменения.

1. В «Создать приглашение» укажите имя. По умолчанию количество равно 1, выбран прямой MIGA. Для другого варианта раскройте дополнительные настройки, выберите один протокол (MIGA, AmneziaWG 2.0 или AmneziaWG 3.1). Включите «Через зеркало». Справа появится поле поиска. Введите часть имени или IP и выберите Finland. Выключите тумблер для прямого подключения.
2. Для приглашения AmneziaWG откройте «Роутер / AmneziaWG». Версия уже задана приглашением. Для смены протокола замените приглашение, сохранив правила. Проверьте выдачу для одного устройства, смену формата, отказ при смене прав и слишком большой QR. В макете нет действительных ключей и пригодного для подключения файла.
3. Сравните «Профиль» и «Закреплённое зеркало». Проверьте «Совместная работа», «Устройства» и «Обслуживание». Условия в верхней строке предназначены для моделирования ошибок. Повторите для второй платформы.

После сборки из корня выполните `node design/review/windows37.mjs`, `node design/review/android37.mjs` и `node design/review/screens37.mjs --shots`. [Проверка схемы](MIGA37_CHECK.md) · [Проверка Keenetic](KEENETIC_CHECK.md).

## MIGA-33 · зеркало

В [общем макете](MIGA-1.4.12.html) выберите Windows или Android. Откройте «Серверы» → «Администрирование» и карточку VPS. Для демонстрации подойдёт и карточка «Подключить это устройство» из сценария MIGA-30. Условия в строке «MIGA-33 · Зеркало» имитируют доступность серверов только в макете.

1. Включите «Использовать зеркало». Справа от тумблера появится поле. Найдите Finland по имени или IP и выберите его.
2. Снова выберите Finland. Затем выберите Germany и проверьте отмену и подтверждение смены. При выключении тумблера поле скрывается.
3. В «Мои серверы» проверьте «Добавить сервер» и «Изменить приглашение». Зеркало можно поменять без повторного ввода приглашения. Выбор для управления VPS хранится отдельно.

[Проверка и снимки](CHECK_REPORT.md) · [Версии протокола и условия испытаний](verification/miga33/transport.md)

## MIGA-30 · согласование

В [автономном файле](MIGA-1.4.12.html) выберите платформу и условия в строке MIGA-30, нажмите «Открыть заново», прокрутите карточку до «Дополнительных действий». Проверьте добавление и удаление, затем «Мои серверы» и «Перезапуск и синхронизация». «Выйти из MIGA-30» возвращает исходные сценарии. После сборки повторите проверку из каталога design командой `node review/device30.mjs`.

**[Открыть оба макета одним файлом](MIGA-1.4.12.html)**. Файл можно перенести отдельно. Для запуска нужен Chrome или Edge. Платформа переключается над окном приложения.

[Сравнение с APK до MIGA-31 и MIGA-32](ANDROID_COMPARISON.html) · [Девять кадров Windows до MIGA-31 и MIGA-32](VISUAL_REVIEW.md) · [Отчёт](CHECK_REPORT.md)

Для повторной сборки выполните из корня проекта `node design/android/tools/pack.mjs`, затем `node design/review/bundle.mjs`. Команда `node design/review/standalone.mjs` проверяет работу итогового файла без дополнительных ресурсов и сетевых запросов.

## Рабочий макет для задач интерфейса

Исходная ревизия приложения в `master` — `123449bf484955bc2822dc11f1d0885632a1b7a5` (MIGA-31 после MIGA-32). Каждый новый интерфейс сначала меняем и согласуем в этом макете. [Порядок работы](AGENTS.md) · [Что проверено и что осталось](CHECK_REPORT.md).

- **Windows.** На стенде откройте «VPN.miga» или «Admin.miga». Для проверки восстановления выберите конфликт при сохранении, подтвердите импорт, нажмите «Позже» и «Продолжить импорт». В настройках измените DNS, нажмите лупу под «Применить изменения» и проверьте отмену черновика.
- **Android.** Начните с чистой установки или рабочего набора. Откройте добавление подключения, затем проверьте обычное приглашение и приглашение администратора. Сравните немедленное сохранение и изменение параметров VPN.
- **История.** Исходная версия макета до этих изменений сохранена в коммите `6acdbab`. Снимки и измерения для `a798eaf` относятся к MIGA-22. Сводки того этапа не подтверждают приёмку изменённых экранов в новой ревизии.

Это локальный **дизайн-прототип** в `design/`, не сборка MIGA. Он не устанавливает пакеты, не запускает агент/службу/Android, не поднимает VPN и не использует сеть. Профили и реквизиты вымышлены. В Android отображаются штатные адреса источников из сборки QA без обращения к ним.

[Общая страница](index.html) открывает обе платформы. Доступна [отдельная страница Android](android/index.html). Для проверки сайта загрузок в Windows откройте «Серверы» → «Администрирование» → «Запад» → «Сайт загрузок».

[Сверка девяти кадров Windows](VISUAL_REVIEW.md) · [Сайт загрузок](DOWNLOAD_SITE_SCENARIOS.md) · [Маршрутизация](ROUTING_SCENARIOS.md) · [Проверки Android](android/docs/MIGA31_MIGA32.md) · [Ограничения Windows](SERVERS_GAPS.md)

Полный повторный прогон Windows выполняется из корня проекта командой `node design/review/regression.mjs`. Для параллельного запуска трёх наборов добавьте `--parallel`. Для браузерных проверок нужен Chrome или Edge, для модельных и браузерных проверок нужен Node 22.

Главный экран — воспроизведение присланного пользователем **переднего плана** 1920×1080: Windows-окно `MIGA` с нативной тёмной рамкой, боковым меню «Серверы» и экраном **«Управление сервером → Приглашения»**.

![Снимок окна 1.4.12, 984×562](verification/1.4.12/01-reference-window.png)

## Открыть и пройти

1. Откройте [index.html](index.html) в Chrome или Edge (файл открывается напрямую, сервер не обязателен).
2. По умолчанию выбран сценарий **«1.4.12-эталон · Управление сервером → Приглашения · тёмная»**. Видимая поверхность окна — 984×562 px при 100% масштабе.
3. Сценарий перехода вручную: **«Туннель» → «Серверы» → вкладка «Администрирование» → «Управление сервером» → экран приглашений**. Обратно: **«‹ Назад» → «Туннель»**. На экране приглашений `Escape` делает то же «Назад» (как закрытие размещённой секции в 1.4.12).
4. В стенде слева: выбор сценария, тема (`Как в системе` / `Светлая` / `Тёмная`), системный флаг темы, тестовый `OpenInTunnel → открытое подключение`, быстрые переходы и журнал действий.
5. Кнопка **«Кадр 1920×1080 для сравнения»** показывает то же окно в точке (522,368) на сплошном тёмном фоне. Фоновой картинки и пользовательского снимка там нет. Выход — `Esc` или повторная кнопка.

Сценарии (всего 59): `ref-invitations` (эталон), 28 состояний Туннеля, серверные сценарии, «Приглашения», пять сценариев «Импорта / Экспорта» и современный админ-сценарий `servers-admin-clients-dark` — полный перечень, источники и условия в [TUNNEL_SCENARIOS.md](TUNNEL_SCENARIOS.md), [SERVERS_SCENARIOS.md](SERVERS_SCENARIOS.md), [EXCHANGE_SCENARIOS.md](EXCHANGE_SCENARIOS.md) и [ADMIN_ACCESS_SCENARIOS.md](ADMIN_ACCESS_SCENARIOS.md). Для Туннеля на стенде есть отдельный блок «Туннель 1.4.12 · состояния стенда».

## Что внутри среза

- **Оболочка 1.4.12:** системный title bar (нарисован CSS/SVG как часть макета), 5 пунктов бокового меню, версия `1.4.12`, GitHub, «Применить изменения», акцентные цвета из `ThemePreference.cs` и `TabPages.xaml`, тёмная и светлая темы.
- **Эталонный экран приглашений:** `‹ Назад`, «Управление сервером», контекст `Север · SSH`, вкладки `Приглашения / Сеансы / Проверка / Настройки / Порты`, кнопки «Новое приглашение» и «Обновить приглашения», прокручиваемый список из 8 синтетических строк (видны 4), нижний блок «Общий лимит · 64» и «Настроить».
- **Интерактив среза:** смена вкладок, прокрутка списка, раскрытие и сохранение общего лимита (1–512), синтетическое обновление, новое приглашение (проверка пустого имени/лимита), редактирование строки, отмена редактора. Все изменения — только в памяти страницы.
- **Итерация после ревью:** возвращены цвета secondary-кнопок `#202020`, неактивной «Применить изменения» `#262626` и края сайдбара `#1D1D1D`; оверлей-ползунок стоит на `x=960`, `y=243`, высота `135`; третья строка — срочная (`VPN · до 15.01.2027 18:30 · ID …`), первая/вторая/четвёртая — бессрочные. Синтетические имена и ID сопоставимы по длине с эталоном; подробности и замеры — в [CHECK_REPORT.md](CHECK_REPORT.md).
- **Туннель 1.4.12 (КТ-2):** активное поведение полностью заменено моделью [tunnel.js](src/win1412/tunnel.js) по XAML, обработчикам и ViewModel указанного SHA. Основной/открытый профиль, пустые и одноимённые профили, split/full, режим списков, черновик и применение, ошибка/откат/повтор, состояния службы и сессии, busy/retry, protocol mismatch, совместимый вход, доступность и порядок команд. Состояние живёт в общем объекте и сохраняется при переходах. Старый `engine.js` в `index.html` больше не подключается. Оригинального снимка Туннеля для 1.4.12 нет, поэтому его снимки — авторские кадры для ревью, а не пиксельная сверка. Кнопка «Добавить сервер» в пустом Туннеле открывает тот же общий сценарий, что и «Мои серверы» (не границу среза). Переходы к конкретным настройкам службы/протокола и карточке обновлений отложены на этап настроек — см. [COVERAGE.md](COVERAGE.md).
- **Серверы 1.4.12 (КТ-3 + уточнения + ревью):** заголовок «Серверы»/`BackToMyServers`/скрытие heading при `VpsDetails` по XAML, MigaListCard, узкое окно, тёмный scrollbar; вся вкладка «Мои серверы» — строки, «Активен», «Поделиться», `⋯` у **каждой** строки; «Добавить сервер» 4 ветви, rename/share/invitation/routing/management/remove; Share copy/save через `serversAdmin.clipboard` и `serversAdmin.files` с повторным импортом; левое меню (`SetSection`) сохраняет черновик настроек без confirm. `PreviewImport` с целью/режимом/повторным preview/отменой и тёмной темой; `parseInvitation` с сырым UTF-16/UTF-8 лимитом 1 МиБ; активация с `RulePlan.Validate/Create/EnsureUnambiguous` для приложений, доменов, IP и списков. В «Администрировании» — VPS-список, карточка, меню, диалоги, все пять вкладок; `servers-admin-full-dark` открывает условные команды: «Сайт загрузок», «Установить MIGA», обновление/переустановка, владельцы, план и полное удаление. Детали — [SERVERS_SCENARIOS.md](SERVERS_SCENARIOS.md), матрица оставшихся пробелов — [SERVERS_GAPS.md](SERVERS_GAPS.md).
- **Маршрутизация 1.4.12 (КТ-4, эталоны 6–7):** [routing.js](src/win1412/routing.js)/[routing-view.js](src/win1412/routing-view.js) — список, редактор, конфликты, перенос, ручные правила; оставшиеся пробелы — [ROUTING_SCENARIOS.md](ROUTING_SCENARIOS.md).
- **Настройки 1.4.12 (эталон 8):** [settings.js](src/win1412/settings.js)/[settings-view.js](src/win1412/settings-view.js) — PreferencesPanel, обновления/UpdateNotice, тема, источник, MSS/протокол/DNS, диагностика. Обновление приложения проходит локальные этапы `download → verify → backup → install → restart` с прогрессом, отменой загрузки без установки, ошибкой проверки подписи с сохранением версии и повтором; 11/11 модель, 13/13 прежний браузер, 5/5 новый update-flow, 12 снимков — [UPDATE_FLOW_SCENARIOS.md](UPDATE_FLOW_SCENARIOS.md). Реальной загрузки/подписи/установки нет; обновление службы на VPS — отдельный локальный G-07, прочие пробелы — [SETTINGS_SCENARIOS.md](SETTINGS_SCENARIOS.md).
- **Импорт / Экспорт:** [exchange.js](src/win1412/exchange.js)/[exchange-view.js](src/win1412/exchange-view.js) — локальный `miga-user` v1/v2, авто/ручное сопоставление и неразрешённые цели, живой предпросмотр с инвалидацией и повтором, выборочное применение к общему черновику, точный состав экспорта, отмена без изменений, обратный импорт виртуального файла; 18/18 модель и 13/13 браузер. Остаются локальные упрощения (нет криптографии/реальных файлов и полной асинхронности); честный список — [EXCHANGE_SCENARIOS.md](EXCHANGE_SCENARIOS.md).
- **Администрирование: роли, приглашения и сеансы (современный слой):** `servers-admin-clients-dark`, [admin-access.js](src/win1412/admin-access.js)/[admin-access-view.js](src/win1412/admin-access-view.js). Per-VPS клиенты, pending-администратор через отдельное приглашение (исходный VPN не меняется), подтверждение повышения, отзыв pending, «Отключить текущие сеансы…» vs «Отозвать доступ…», защита черновика, валидация и ограничение роли по SSH, скрытая readonly-строка, конфликт ревизий, обновление с ошибкой/повтором, постраничные сеансы и единый пересчёт счётчиков. 16/16 модель, 15/15 браузер и 6/6 свежий `file://index.html` без `loadScenario`; 33 + 9 снимков в [verification/1.4.12/servers/admin-access](verification/1.4.12/servers/admin-access). Modern-слой включён в обычной навигации для всех VPS по `capabilitiesFor(record)` с первого кадра, без проверки имени сценария и без отдельного legacy-гейта; стартовые 8 строк — это `record.access` (совместимая ссылка `state.invitations.rows`), исходная пиксельная геометрия сохранена; данные каждого VPS независимы, проверены два одноимённых VPS с общими id клиентов, а черновик защищён и при уходе через боковую панель; реального SSH/сети/claim нет — [ADMIN_ACCESS_SCENARIOS.md](ADMIN_ACCESS_SCENARIOS.md).
- **Администрирование: современная «Проверка»:** [admin-diagnostics.js](src/win1412/admin-diagnostics.js) на вкладке «Проверка» того же modern-сценария. Статус/сеть с полями и счётчиками, NTP `подтверждена/не подтверждена/недоступно`, подтверждение синхронизации, UDP-диапазоны, три вида проверки, прогресс `tested из total` локальными таймерами, disabled-поля, «Отменить»/уход с вкладки, частичный результат, timeout/busy/port_unavailable/expired/socket/no_report, повтор. 9/9 модель и 8/8 браузер; 16 снимков в [verification/1.4.12/servers/admin-diagnostics](verification/1.4.12/servers/admin-diagnostics); без реальных UDP/SSH/NTP, крупные диапазоны ускоренно пачками — [ADMIN_DIAGNOSTICS_SCENARIOS.md](ADMIN_DIAGNOSTICS_SCENARIOS.md).
- **Администрирование: обслуживание службы VPS (G-07):** [admin-maintenance.js](src/win1412/admin-maintenance.js) — SSH update/reinstall/install и приглашенческий `vpn_update`; подтверждения, этапы проверки комплекта/передачи/backup/verify, отмена только модального подтверждения (UI-отмены подготовки нет; W.cancel — только внешняя тест-инъекция), сбой→повтор, `unknown`+pending→«Проверить исход обновления», защита от повторного запуска; версия приложения 1.4.12 не меняется, служба 1.4.2→1.4.4 (переустановка 1.4.4 не повышает версию), версия приложения 1.4.12; настройки/клиенты/второй VPS сверяются. 7/7 модель + 5/5 браузер, 10 снимков — [ADMIN_MAINTENANCE_SCENARIOS.md](ADMIN_MAINTENANCE_SCENARIOS.md); доступно обычным запуском через `vps-west`; без реальных SSH/файлов/установки.
- **Администрирование: SSH-владельцы (G-08):** [admin-owners.js](src/win1412/admin-owners.js) — `sshOwners` (host/user/connected/confirmed/bindingFingerprint), выбранная `Ssh` отдельно от `SshActionServer` (ordered selected-first, first connected ?? Ssh) и `HasConfirmedSsh` по живой привязке к локальному fingerprint карточки; OwnerSession/AddOwner/EditingOwner, пустое поле/дубликат/отмена, `ssh-credentials` для action-владельца; G-07-кнопки, `ssh_diagnostics` и удаление пересчитываются от привязки, pending не сбрасывается. 4/4 модель + 5/5 браузер, 7 снимков — [ADMIN_OWNERS_SCENARIOS.md](ADMIN_OWNERS_SCENARIOS.md); без реального SSH/ключей/credential store.
- **Администрирование: полное удаление MIGA (G-09):** [admin-removal.js](src/win1412/admin-removal.js) — план, confirm с чекбоксом и host, SSH/приглашение этапы, исходы removed/partial/changed/failed/unknown/not_started; повтор только через новый preview/confirm (живой канал/токен/привязка), очистка владельцев/доступов после removed, сохранение settings/VPN, восстановление EditingOwner→install; 10/10 модель + 8/8 браузер, 13 снимков — [ADMIN_REMOVAL_SCENARIOS.md](ADMIN_REMOVAL_SCENARIOS.md).
- **Администрирование: прямой сеанс MIGA, NextAction, legacy SSH-настройки (G-10):** [admin-direct.js](src/win1412/admin-direct.js) — «Подключиться/Отключить MIGA», NextAction «Повторить»/«Восстановить управление»/старт/credentials/update, очистка directSession при смене карточки/назад; [admin-conditions.js](src/win1412/admin-conditions.js) — site_transfer, restart/start, legacy-ssh modal (лог/DNS/лимит, ошибки/отмена); 5/5+3/3 direct, 2/2+3/3 legacy, 5/5+5/5 acceptance, 9+4+3 PNG — [ADMIN_DIRECT_SCENARIOS.md](ADMIN_DIRECT_SCENARIOS.md). Остатки per-owner/полной pending-матрицы — в SERVERS_GAPS. [admin-conditions.js](src/win1412/admin-conditions.js) — site_transfer через приглашение и server_restart/start по живому ActiveFeatures (SSH/direct/confirmed VPN) и capability (SSH не обязателен); 2/2 модель + 3/3 браузер, 3 снимка; остальные команды — в SERVERS_GAPS.
- **Android 1.4.12 (43):** вкладка в стенде загружает уже переданный отдельным чатом `android/index.html` локальным iframe 1100×900 без обрезки; старые предупреждения «на пересверку» удалены. Android-код не редактируется этой оболочкой.

## Проверки

Команды из корня `D:\miga-dev` (Node.js и встроенный Python с Pillow уже есть в окружении):

```powershell
node design/tests/model-1412.test.mjs
node design/tests/browser-1412.mjs
node design/tests/tunnel-1412.test.mjs
node design/tests/browser-tunnel-1412.mjs
node design/tests/servers-1412.test.mjs
node design/tests/browser-servers-1412.mjs
node design/tests/routing-1412.test.mjs
node design/tests/browser-routing-1412.mjs
node design/tests/settings-1412.test.mjs
node design/tests/browser-settings-1412.mjs
node design/tests/browser-update-flow-1412.mjs
node design/tests/exchange-1412.test.mjs
node design/tests/browser-exchange-1412.mjs
node design/tests/admin-access-1412.test.mjs
node design/tests/browser-admin-access-1412.mjs
node design/tests/admin-diagnostics-1412.test.mjs
node design/tests/browser-admin-diagnostics-1412.mjs
node design/tests/admin-maintenance-1412.test.mjs
node design/tests/browser-admin-maintenance-1412.mjs
node design/tests/admin-owners-1412.test.mjs
node design/tests/browser-admin-owners-1412.mjs
node design/tests/admin-removal-1412.test.mjs
node design/tests/browser-admin-removal-1412.mjs
node design/tests/admin-conditions-1412.test.mjs
node design/tests/browser-admin-conditions-1412.mjs
node design/tests/admin-direct-1412.test.mjs
node design/tests/browser-admin-direct-1412.mjs
node design/tests/admin-legacy-1412.test.mjs
node design/tests/browser-admin-legacy-1412.mjs
node design/tests/admin-g10-acceptance-1412.test.mjs
node design/tests/browser-admin-nextactions-1412.mjs
node design/tests/admin-g10-issued-import-1412.test.mjs
node design/tests/cross-dirty-1412.test.mjs
node design/tests/browser-all-scenarios-1412.mjs
node design/tests/check-doc-links.mjs
python design/tests/compare-reference-1412.py --reference "<путь к временному PNG>" --candidate design/verification/1.4.12/01-reference-window.png --out design/verification/1.4.12/reference-compare.json
```

Для последней команды нужен Python с Pillow (`numpy`, `Pillow` уже есть в окружении стенда). Пользовательский временный PNG передаётся **только через обязательный параметр `--reference`**: в тесте, документации и прототипе его пути по умолчанию нет. Скрипт читает его в память и **не записывает ни кроп, ни diff-картинку** в проект. Проверки и результаты — в [CHECK_REPORT.md](CHECK_REPORT.md), карта покрытия — в [COVERAGE.md](COVERAGE.md), карта Туннеля — в [TUNNEL_SCENARIOS.md](TUNNEL_SCENARIOS.md), карта Серверов — в [SERVERS_SCENARIOS.md](SERVERS_SCENARIOS.md).

## Файлы

- [src/win1412/model.js](src/win1412/model.js) — сценарии, приглашения, маршрут, тема, 1.4.12-правило `openedProfileInfo` по `routeProfiles`.
- [src/win1412/tunnel.js](src/win1412/tunnel.js) — источник-ориентированная модель Туннеля 1.4.12: состояния, команды, переходы и apply/rollback.
- [src/win1412/servers.js](src/win1412/servers.js) и [servers-view.js](src/win1412/servers-view.js) — модель/вид «Серверов» 1.4.12: строки, меню, VPS-карточка, вкладки, диалоги.
- [src/win1412/routing.js](src/win1412/routing.js) / [routing-view.js](src/win1412/routing-view.js) — маршрутизация, редактор списков, конфликты, ручные правила и перенос.
- [src/win1412/settings.js](src/win1412/settings.js) / [settings-view.js](src/win1412/settings-view.js) — настройки, обновления и их диалоги.
- [src/win1412/exchange.js](src/win1412/exchange.js) / [exchange-view.js](src/win1412/exchange-view.js) — `miga-user` v1/v2, сопоставление, план, выборочный импорт в общий черновик и экспорт.
- [src/win1412/admin-access.js](src/win1412/admin-access.js) / [admin-access-view.js](src/win1412/admin-access-view.js) — современный слой ролей администратора, приглашений, подтверждений, ревизий и сеансов.
- [src/win1412/admin-diagnostics.js](src/win1412/admin-diagnostics.js) — современная in-memory диагностика: детали, NTP, UDP-прогресс/отмена/ошибки.
- [src/win1412/view.js](src/win1412/view.js) — разметка всех экранов среза.
- [src/win1412/app.js](src/win1412/app.js) — обработчики, синтетические ответы, журнал, API `MigaDesign.win1412`.
- [src/win1412/harness.js](src/win1412/harness.js) — панель стенда.
- [styles/win1412.css](styles/win1412.css) — геометрия/цвета окна 1.4.12; [styles/host.css](styles/host.css) — только внешний стенд.
- [reference/1.4.12/source-manifest.json](reference/1.4.12/source-manifest.json) — 279 файлов, извлечённых через `git show` из контрольного коммита; `COMMIT.txt` и `SHA256SUMS.txt` лежат рядом.
- [tests/extract-reference-1.4.12.mjs](tests/extract-reference-1.4.12.mjs) — воспроизводимое извлечение снимка без checkout/изменения Git.
- [verification/1.4.12](verification/1.4.12) — отчёты и снимки этой контрольной точки; [tunnel](verification/1.4.12/tunnel) — кадры состояний Туннеля.
- [verification/1.4.12/servers](verification/1.4.12/servers) — снимки КТ-3: меню обеих строк, карточки, вкладки, диалоги, light/dark.
- [ADMIN_ACCESS_SCENARIOS.md](ADMIN_ACCESS_SCENARIOS.md) — карта современного среза ролей/приглашений/сеансов и его честные ограничения.
- [ADMIN_DIAGNOSTICS_SCENARIOS.md](ADMIN_DIAGNOSTICS_SCENARIOS.md) / [UPDATE_FLOW_SCENARIOS.md](UPDATE_FLOW_SCENARIOS.md) — карты диагностики и этапов обновления приложения.
- [ADMIN_MAINTENANCE_SCENARIOS.md](ADMIN_MAINTENANCE_SCENARIOS.md) — G-07: карта локального обслуживания службы VPS и его честные отличия.
- [ADMIN_OWNERS_SCENARIOS.md](ADMIN_OWNERS_SCENARIOS.md) — G-08: SSH-владельцы/адреса, активный SSH и межэкранный пересчёт.
- [ADMIN_REMOVAL_SCENARIOS.md](ADMIN_REMOVAL_SCENARIOS.md) — G-09 полное удаление и G-10 (частично) условные команды.
- [ADMIN_DIRECT_SCENARIOS.md](ADMIN_DIRECT_SCENARIOS.md) — G-10: прямой сеанс MIGA, NextAction, восстановление и legacy SSH-настройки.
- [SERVERS_GAPS.md](SERVERS_GAPS.md) — отдельная матрица результатов и оставшихся пробелов КТ-3/всего Windows.

## Старые проверки

Всё, что относится к ветке 1.3.x (`7695780…`), перенесено в [archive/invalid-for-1.4.12](archive/invalid-for-1.4.12/README.md) и **недействительно для MIGA 1.4.12**. Прежние числа 44/44 и 32/32 относятся только к той архивной контрольной точке и здесь не повторяются как результат.

## Границы

Макеты хранятся в `design/`. Android сверялся с APK 1.4.12-qa (43) на эмуляторе, Windows — с девятью эталонными кадрами. Операции с VPN, VPS и установкой в макетах имитируются. Известные расхождения перечислены в [отчёте Windows](SERVERS_GAPS.md) и [карте Android](android/docs/CODE_MAP.md).








