# Снимки HTML-копии

Все файлы — PNG, снятые в изолированном headless Chrome с `file://design/android/index.html` скриптом [`tests/capture-1412.mjs`](../tests/capture-1412.mjs), затем кадрированы по рамке `[data-testid="app-frame"]`. Это **снимки HTML-копии**, а не фотографии реального телефона и не эталон Android 1.4.12. Размер по умолчанию 412×892 CSS px; вариации 360/480 и `fontScale` отмечены отдельно.

| Файл | Что показывает |
|---|---|
| [01-tunnel-light-412.png](../screenshots/01-tunnel-light-412.png) | `TUNNEL`, рабочий сценарий, светлая тема MIGA brand, 412 dp: круг подключения, состояние VPN, «2 из 2 с правилами», раздельное туннелирование. |
| [02-tunnel-dark-412.png](../screenshots/02-tunnel-dark-412.png) | Тот же экран в тёмной теме. |
| [03-tunnel-360.png](../screenshots/03-tunnel-360.png) | Туннель при ширине 360 dp. |
| [04-tunnel-480-font150.png](../screenshots/04-tunnel-480-font150.png) | Ширина 480 dp и `fontScale=1.50`: автоуменьшение подписи круглой кнопки, переносы в нижней навигации. |
| [05-tunnel-full-strict.png](../screenshots/05-tunnel-full-strict.png) | Полный строгий режим: `REPLIED`, основная строка, пояснение строгого охвата. |
| [06-tunnel-migration.png](../screenshots/06-tunnel-migration.png) | Профиль с `requiresInvitation`: памятка о сохранённых правилах и необходимости приглашения miga2. |
| [07-primary-server.png](../screenshots/07-primary-server.png) | `PRIMARY_SERVER`: выбор основного сервера радиокнопками. |
| [08-servers-errors.png](../screenshots/08-servers-errors.png) | `SERVERS`: несколько статусов (лимит сервера, нет ответа, лимит приглашения) и меню действий. |
| [09-server-details.png](../screenshots/09-server-details.png) | `SERVER_DETAILS`: имя, адрес, переключатель активности, счётчик правил, действия. |
| [10-share-qr.png](../screenshots/10-share-qr.png) | Диалог «Поделиться доступом»: визуальный QR, пояснение, «Копировать текст», сохранить `.miga`/PNG, отправить, закрыть. |
| [11-routes-conflict.png](../screenshots/11-routes-conflict.png) | `ROUTES`: конфликтующие назначения, счётчик конфликтов и кнопка «Показать конфликты». |
| [12-routes-lists.png](../screenshots/12-routes-lists.png) | `ROUTES` в обычном рабочем наборе: ручные и именованные списки, переключатели, фильтр, создание/каталог. |
| [13-routes-simple.png](../screenshots/13-routes-simple.png) | Простые правила выбранного сервера: вкладки «Приложения/Домены/IP», список правил, «Добавить правило», меню «⋮». |
| [14-routes-advanced.png](../screenshots/14-routes-advanced.png) | Расширенный экран маршрутов: поиск, фильтры, список приложений и назначение сервера. |
| [15-rule-editor.png](../screenshots/15-rule-editor.png) | Полноэкранный редактор именованного списка (собственная палитра RuleEditor.kt). |
| [16-catalog.png](../screenshots/16-catalog.png) | Диалог каталога списков: поиск, страница 1, выбор элементов, просмотр. |
| [17-transfer-export.png](../screenshots/17-transfer-export.png) | `TRANSFER`, вкладка «Экспорт»: выбор серверов/маршрутов/правил, копия доступа, формат и кнопка «Выгрузить». |
| [18-transfer-import-preview.png](../screenshots/18-transfer-import-preview.png) | Предпросмотр импорта пакета: настройки, серверы, маршруты, правила и назначения. |
| [19-settings.png](../screenshots/19-settings.png) | `SETTINGS`: источник правил, тема, строгий режим, параметры соединения (протокол, DNS, MSS), переходы. |
| [20-diagnostics.png](../screenshots/20-diagnostics.png) | `DIAGNOSTICS`: локальное состояние, счётчики пакетов/DIRECT/DNS/отбросов, журнал и UDP-прогрев. |
| [21-about.png](../screenshots/21-about.png) | `ABOUT`: версия, автор, Nspection, MIT, GitHub-строка. |
| [22-updates-available.png](../screenshots/22-updates-available.png) | `UPDATES`: источник, последняя проверка, доступное 1.4.13, кнопка обновления. |
| [23-update-confirm.png](../screenshots/23-update-confirm.png) | Диалог подтверждения установки: размер, закрытие MIGA, сохранение настроек. |
| [24-update-source.png](../screenshots/24-update-source.png) | `UPDATE_SOURCE`: ввод адреса, подсказка, кнопка проверки, список из пяти шагов preflight. |
| [25-update-permission.png](../screenshots/25-update-permission.png) | Стадия `NEEDS_PERMISSION`: запрос разрешения установки. |
| [26-vps-directory.png](../screenshots/26-vps-directory.png) | `VPS`: вкладка «Администрирование», карточки серверов, добавление/импорт приглашения. |
| [27-vps-detail-ssh.png](../screenshots/27-vps-detail-ssh.png) | VPS-детали под SSH владельца: управление сервером/VPN/сайтом, SSH-карточка, локальные действия. |
| [28-service-vpn.png](../screenshots/28-service-vpn.png) | «Управление VPN»: состояние, перезапуск, пауза/возобновление, обслуживание и обновление. |
| [29-server-admin-invitations.png](../screenshots/29-server-admin-invitations.png) | «Управление сервером → Приглашения»: роли, лимиты, сроки, сеансы, одноразовые приглашения. |
| [30-server-admin-sessions.png](../screenshots/30-server-admin-sessions.png) | Вкладка «Сеансы»: список, состояние, протокол, client_id, отключение. |
| [31-server-admin-check.png](../screenshots/31-server-admin-check.png) | Вкладка «Проверка»: состояние/версия, сеть, время, UDP-диагностика. |
| [32-server-admin-settings.png](../screenshots/32-server-admin-settings.png) | Вкладка «Настройки»: DNS, журналирование, максимум сеансов. |
| [33-server-admin-ports.png](../screenshots/33-server-admin-ports.png) | Вкладка «Порты»: диапазон, проверка, смена, исход, пакет, импорт. |
| [34-site-summary.png](../screenshots/34-site-summary.png) | «Сайт загрузок»: включённость, URL, публикация, проверка обновлений, модуль сайта. |
| [35-site-settings-site.png](../screenshots/35-site-settings-site.png) | Полная настройка → «Сайт»: адрес HTTPS, режим, проверка HTTPS/состояния/preflight. |
| [36-site-settings-updates.png](../screenshots/36-site-settings-updates.png) | Полная настройка → «Обновления»: источник, канал, проверка и публикация, адрес обновлений. |
| [37-site-settings-owner.png](../screenshots/37-site-settings-owner.png) | Полная настройка → «Доступ владельца»: логин, адрес входа, «Получить доступ». |
| [38-site-settings-advanced.png](../screenshots/38-site-settings-advanced.png) | Полная настройка → «Дополнительно»: вкл/выкл, кэш, журнал, удаление сайта. |
| [39-clean-install.png](../screenshots/39-clean-install.png) | Сценарий «Чистая установка»: пустой туннель, «Добавить сервер» вместо круга. |
| [40-servers-dark.png](../screenshots/40-servers-dark.png) | `SERVERS` в тёмной теме. |
| [41-settings-dark.png](../screenshots/41-settings-dark.png) | `SETTINGS` в тёмной теме. |
| [42-routes-dark.png](../screenshots/42-routes-dark.png) | `ROUTES` в тёмной теме. |
| [43-owner-first-360-font130.png](../screenshots/43-owner-first-360-font130.png) | `OwnerFirstDialog` первичного создания сайта при ширине 360 px и `fontScale=1.30`: сгенерированные логин/пароль, подсказки, показать/копировать, «Отмена»/«Создать сайт». |
| [44-owner-first-retry-after-unknown.png](../screenshots/44-owner-first-retry-after-unknown.png) | Тот же диалог после неизвестного результата: «Результат неизвестен. Проверьте состояние сайта и повторите», пароль перегенерирован, доступен повтор. |
| [45-owner-first-success-360-font130.png](../screenshots/45-owner-first-success-360-font130.png) | `OwnerSuccessDialog` при 360 px/`fontScale=1.30`: адрес входа, логин, скрытый пароль, показать/копировать, «Данные сохранены» и «Войти на сайт». |
| [46-site-sync-unknown.png](../screenshots/46-site-sync-unknown.png) | Полная настройка → «Дополнительно»: журнал и блок синхронизации с неизвестным исходом, «Проверить результат синхронизации», «Завершить проверку после просмотра журнала». |
| [47-site-sync-recover-error.png](../screenshots/47-site-sync-recover-error.png) | Результат recovery-ошибки по коду: pending снят, показано сообщение «На VPS обнаружены изменения штатной установки…», журнал обновлён. |
| [48-site-legacy-sync.png](../screenshots/48-site-legacy-sync.png) | Legacy-ожидание синхронизации: пояснение прежней версии, только «Завершить проверку…», без кнопки recover. |
| [49-vps-multi-ssh.png](../screenshots/49-vps-multi-ssh.png) | VPS с двумя SSH-endpoint: активный `root@198.51.100.10:22` и резервный `ops@198.51.100.10:2222`, выбор строки и «Добавить SSH-адрес». |
| [50-vps-unknown-lifecycle.png](../screenshots/50-vps-unknown-lifecycle.png) | «Управление VPN» с незавершённым lifecycle-действием: «Получить результат», номер попытки, «повтор заблокирован до подтверждения», предупреждение о неизвестном результате. |
| [51-vps-lifecycle-recovered.png](../screenshots/51-vps-lifecycle-recovered.png) | После успешного получения результата: pending снят, показано «Перезапуск службы подтверждён», обслуживание снова доступно. |
| [52-vps-legacy-dark-360.png](../screenshots/52-vps-legacy-dark-360.png) | Legacy-служба 1.4.2 при 360 px в тёмной теме: «Установленная служба не поддерживает управление сервером. Доступно обновление до 1.4.4.», кнопка «Обновить службу», нет пункта «Управление сервером». |
| [53-vps-legacy-update-confirm-dark-360.png](../screenshots/53-vps-legacy-update-confirm-dark-360.png) | Подтверждение «Обновить службу · Хельсинки · владелец» с точным текстом о временном прерывании подключений и сохранении настроек, ключей, клиентов и приглашений; «Отмена»/«Подтвердить». |
| [54-vps-legacy-candidate-failed-dark-360.png](../screenshots/54-vps-legacy-candidate-failed-dark-360.png) | После `candidate_failed`: сообщение «Комплект MIGA не прошёл проверку на VPS… Службу не останавливали», версия 1.4.2 и кнопка повтора остаются. |
| [55-vps-legacy-unknown-dark-360.png](../screenshots/55-vps-legacy-unknown-dark-360.png) | После unknown-исхода обновления: «Действие ещё не подтверждено… Получить результат», верхняя кнопка обновления скрыта до восстановления. |
| [56-vps-legacy-recovery-dark-360.png](../screenshots/56-vps-legacy-recovery-dark-360.png) | Legacy service details в pending: «Получить результат», номер попытки, сообщение о неизвестном результате; maintenance-кнопки «Обновить MIGA», «Переустановить…», «Остановить службу» disabled. |
| [57-vps-legacy-recovered-dark-360.png](../screenshots/57-vps-legacy-recovered-dark-360.png) | После recover: «Служба обновлена», MIGA 1.4.4, «Встроенное управление доступно», обслуживание снова доступно (современные возможности). |
| [58-server-error-invite-dark-360.png](../screenshots/58-server-error-invite-dark-360.png) | Серверная ошибка `revision_conflict` в редакторе приглашения: точный `adminMessage`, введённое имя остаётся в форме, кнопка «Сохранить» доступна для повтора. |
| [59-server-error-settings-dark-360.png](../screenshots/59-server-error-settings-dark-360.png) | Ошибка `dns_apply_failed` в настройках службы: «Сервер не подтвердил применение DNS. Обновите состояние службы.», черновик DNS 9.9.9.9 виден, «Сохранить» для повтора. После исправления приоритета admin-палитры «‹ Назад» использует onSecondaryContainer (#83CAFF) и читается на тёмном фоне. |
| [60-manifest-sequence-conflict-dark-360.png](../screenshots/60-manifest-sequence-conflict-dark-360.png) | Ошибка манифеста `UPD_SEQUENCE_CONFLICT` при 360 px/тёмной теме: точный текст UpdateTexts.error, «Повторить»/«Позже», установленная версия 1.4.12 не изменилась. |
| [61-manifest-storage-error-dark-360.png](../screenshots/61-manifest-storage-error-dark-360.png) | Ошибка манифеста `UPD_STORAGE`: «Недостаточно места. Нужно 0 МБ на диске.» (release пуст), точный текст и действия повтора/отмены. |
| [62-update-download-error-dark-360.png](../screenshots/62-update-download-error-dark-360.png) | DOWNLOAD-ошибка `UPD_FETCH`: «Нет подключения к интернету. Проверьте сеть и повторите.», предложение повторить или отложить; версия 1.4.12 и настройки не изменены. |
| [63-update-verify-signature-dark-360.png](../screenshots/63-update-verify-signature-dark-360.png) | VERIFY-ошибка подписи `UPD_SIG_INVALID`: отдельный экран «Подготовка обновления остановлена», точный текст и кнопка «Проверить снова». |
| [64-update-install-error-dark-360.png](../screenshots/64-update-install-error-dark-360.png) | INSTALL-ошибка `UPD_INSTALL_INVALID`: «Установка не завершилась», «MIGA осталась прежней версии 1.4.12.», «Система отклонила файл обновления как недействительный.», кнопка «Повторить обновление». |
| [65-update-install-retried-success-dark-360.png](../screenshots/65-update-install-retried-success-dark-360.png) | Успешный повтор после install-ошибки: «MIGA обновлена до 1.4.13», кнопка «Закрыть». |
| [66-routing-mode-switch-lists-dark-360-font130.png](../screenshots/66-routing-mode-switch-lists-dark-360-font130.png) | Штатный переход из combined/null: ручной список → `RoutingView`, draft LISTS, pending-текст «Сейчас — Обычные правила / Черновик — Правила из списков…», «Применить изменения». |
| [67-routing-mode-lists-dark-360-font130.png](../screenshots/67-routing-mode-lists-dark-360-font130.png) | После apply: LISTS, режимная строка «Правила из списков / Перейти к обычным правилам», compiled-список активных списков с правилами. |
| [68-routing-mode-banner-dark-360-font130.png](../screenshots/68-routing-mode-banner-dark-360-font130.png) | Списковый экран после reload в LISTS: баннер «Правила из списков. Ручные правила сохранены.», переключатель режима виден только при `mode != null`. |
| [69-routing-lists-empty-dark-360-font130.png](../screenshots/69-routing-lists-empty-dark-360-font130.png) | Пустая библиотека списков после draft-перехода в LISTS: точное сообщение «Библиотека списков пуста. Чтобы вернуть обычные правила…» и режимная строка для возврата. |
| [70-routing-mode-conflict-dark-360-font130.png](../screenshots/70-routing-mode-conflict-dark-360-font130.png) | Конфликт списков блокирует переключение в LISTS: snackbar с точным `ListConflict.describe`/`conflictSummary`, draft остаётся в combined. |
| [71-routing-unavailable-dark-360-font130.png](../screenshots/71-routing-unavailable-dark-360-font130.png) | `routing.unavailable` после ручной строки (manualOpen): настоящая «← Назад к маршрутам», точный `LISTS_UNAVAILABLE_NOTICE` и сохранённые правила основного документа; панель режима и вымышленные кнопки отсутствуют. |
| [72-routing-ip-domain-conflicts-dark-360-font130.png](../screenshots/72-routing-ip-domain-conflicts-dark-360-font130.png) | `RoutePlan` с пересечениями IP и доменов: «Конфликты маршрутов · 2», первая строка точного Kotlin-сообщения, «Показать конфликты». |
| [73-routing-conflict-dialog-dark-360-font130.png](../screenshots/73-routing-conflict-dialog-dark-360-font130.png) | Модалка конфликтов: обе точные строки — `chat.openai.com · Германия · Франкфурт, Финляндия · Хельсинки` и `198.18.0.128/25 · Финляндия · Хельсинки, Германия · Франкфурт` — и «Закрыть». |
| [74-routing-unavailable-list-dark-360-font130.png](../screenshots/74-routing-unavailable-list-dark-360-font130.png) | `routing.unavailable`, корень Routes: сначала настоящий `RuleListsScreen` из fallback-документа (поиск, фильтр, «＋ Создать», «Из каталога…», три ручные строки), без предупреждения и подмены. |
| [75-routing-unavailable-list-light-360-font130.png](../screenshots/75-routing-unavailable-list-light-360-font130.png) | Тот же корневой `RuleListsScreen` в светлой теме при 360 px/fontScale 1.3. |
| [76-routing-unavailable-manual-light-360-font130.png](../screenshots/76-routing-unavailable-manual-light-360-font130.png) | `routing.unavailable` в светлой теме после открытия ручного списка: notice, Back и сохранённые правила. |
| [77-routing-unavailable-one-dark-360-font130.png](../screenshots/77-routing-unavailable-one-dark-360-font130.png) | `routing-unavailable-one`: один route profile (FIN), `RuleListsScreen` с одной ручной строкой; предупреждение ещё не показано. |
| [78-routing-unavailable-empty-dark-360-font130.png](../screenshots/78-routing-unavailable-empty-dark-360-font130.png) | `routing-unavailable-empty`: 0 профилей, настоящий `RuleListsScreen` с «Добавьте сервер, чтобы назначить списки.», «Добавить подключение», созданием и каталогом. |
| [79-routing-used-server-delete-blocked-dark-360-font130.png](../screenshots/79-routing-used-server-delete-blocked-dark-360-font130.png) | Исправная библиотека: удаление используемого FIN отклонено сообщением «Сервер используется в сохранённых списках или правилах. Удаление отменено.», профили/маршруты целы. |

### Сохранённые обычные правила

| Снимок | Что показано |
|---|---|
| [Списки после компиляции](../screenshots/80-ordinary-compiled-lists-dark-360-font130.png) | Список активных назначений в режиме LISTS. |
| [Восстановленные обычные правила](../screenshots/81-ordinary-restored-after-lists-dark-360-font130.png) | Возврат ранее сохранённых правил в ORDINARY. |
| [Защита используемого сервера](../screenshots/82-ordinary-inactive-server-delete-blocked-dark-360-font130.png) | Удаление отклонено при ссылке из сохранённых обычных правил. |

### Обмен и приглашения

Текущая сборка, ширина 360 px, тёмная тема, масштаб шрифта 1,3.

| Снимок | Что показано |
|---|---|
| [Сохранение пакета](../screenshots/83-exchange-save-file-dark-360-font130.png) | Диалог имени файла и отмена экспорта. |
| [Повторное открытие пакета](../screenshots/84-exchange-saved-file-dark-360-font130.png) | Сохранённый файл доступен в списке импорта. |
| [Приглашение с QR](../screenshots/85-share-invitation-qr-dark-360-font130.png) | Вымышленное приглашение закодировано автономным генератором. |

Контрольные суммы всех снимков — [`screenshots/SHA256SUMS.txt`](../screenshots/SHA256SUMS.txt).

Граница: сравнивать эти изображения можно с кодом SHA и между прогонами копии; **сверять их с фотографией реального устройства нельзя, потому что такой фотографии/эталона в работе не было**.
