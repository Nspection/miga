# Windows «Туннель» 1.4.12 — карта сценариев и источников

> Базовое описание до MIGA-31 и MIGA-32. Изменения импорта, сохранения и применения настроек приведены в [текущем отчёте](CHECK_REPORT.md).

Контрольная точка: **`a798eaf380bdcc0e55e0cd79db9e68289099a0fa`** ([COMMIT.txt](reference/1.4.12/COMMIT.txt#L1-L3)).
Карта описывает проверяемый **синтетический симулятор** [src/win1412/tunnel.js](src/win1412/tunnel.js), а не реальный запуск службы. Все данные вымышленные; сеть, служба, VPN и файлы пользователя не затрагиваются.

## Что является образцом для Туннеля

Оригинального утверждённого снимка экрана «Туннель» для 1.4.12 у этого прохода **нет**. Фоновая часть пользовательского PNG относится к другому, не выделенному для приёмки окну и не использовалась как эталон. Поэтому:

- **Приглашения** проверяются пиксельно 1:1 по разрешённому эталону — см. [CHECK_REPORT.md](CHECK_REPORT.md).
- **Туннель** проверяется по XAML, обработчикам и ViewModel указанного SHA: тексты, условия видимости/доступности, порядок и поведение. Его снимки — авторские кадры макета для ревью, **не** результат сравнения с оригинальным снимком Туннеля. Цвета/метрики Fluent-контролов взяты из токенов и XAML; пиксельное совпадение WPF не заявляется.

За основу активного поведения взяты [MainWindow.xaml](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L123-L470>), [MainWindow.xaml.cs](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L133-L490>), [MainViewModel.Home.cs](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L34-L316>), [MainViewModel.cs](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.cs#L132-L736>), [MainViewModel.PendingChanges.cs](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.PendingChanges.cs#L123-L335>), [MainViewModel.RoutingAssignments.cs](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.RoutingAssignments.cs#L12-L96>) и [MainViewModel.RoutingLibrary.cs](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.RoutingLibrary.cs#L10-L65>).

Старый движок 1.3.x больше **не подключается** `index.html` и не используется новым `tunnel.js`. Исходники-артефакты 1.3 лежат в [archive/invalid-for-1.4.12](archive/invalid-for-1.4.12/README.md); активная цепочка — `tunnel.js → model.js → view.js/app.js`.

## Поведение и условия (по исходнику)

| Что проверяется | Правило 1.4.12 | Ссылка |
|---|---|---|
| Допустимые профили для Туннеля | `Enabled && !HiddenFromRoutes && !RequiresInvitation && ProfileId != ""`; пустые/скрытые/отключённые не попадают в HomeProfiles | [ServerTabViewModel.cs:270–278](<reference/1.4.12/MIGA Agent/ViewModels/ServerTabViewModel.cs#L270-L278>), [MainViewModel.Home.cs:34–39](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L34-L39>) |
| Подпись ComboBox | Options — `SelectionLabel = DisplayName · ServerIp`, а на самой карточке — только `HomePrimary.DisplayName` с обрезкой | [ServerTabViewModel.cs:335–342](<reference/1.4.12/MIGA Agent/ViewModels/ServerTabViewModel.cs#L335-L342>), [MainWindow.xaml:193–196](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L193-L196>) |
| Пустой Туннель | Нет HomeProfiles → `HomeNeedsProfile`, показывается круглая кнопка «Добавить сервер» вместо Подключиться/Отключиться; HomeToggle недоступен при Stopped+пусто | [MainWindow.xaml:432–437](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L432-L437>), [MainViewModel.Home.cs:46–48](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L46-L48>), [255–258](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L255-L258>) |
| Тумблер раздельного режима | `IsChecked=HomeSplitEnabled` (`RoutingMode=="split" && HasProfiles`), `IsEnabled=CanToggleHomeSplit` — нужны `HasRoutingRules || HomeSplitEnabled`; в full без правил тумблер недоступен | [MainViewModel.Home.cs:39–42](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L39-L42>), [MainWindow.xaml:458–461](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L458-L461>) |
| Переключение режима | `SetHomeSplitAsync(split)` → `EditHomeRouting(HomePrimary, full: !split)`; меняется только `RoutingMode`/черновик, служба не дёргается. Включение split при отсутствии правил отклоняется | [MainViewModel.Home.cs:300–316](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L300-L316>) |
| Выбор основного профиля | `HomeProfile_SelectionChanged`: не реагирует на тот же HomePrimary и при одном профиле; `ChooseHomeProfileAsync(profile)` → `EditHomeRouting(profile, IsFullRouting)`; занятость/применение блокируют | [MainWindow.xaml.cs:476–482](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L476-L482>), [MainViewModel.Home.cs:297–308](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L297-L308>) |
| Раздельное/полное подтверждение | `HomeSessionConfirmed` требует Running, ready, нет exchange reload, применения, selection pending и reconnect; display: split → «Подключено · Трафик по правилам», full → «Подключено · DisplayName» | [MainViewModel.Home.cs:44–45](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L44-L45>), [75–88](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L75-L88>) |
| Ожидание/переподключение | `ReconnectRequired` сравнивает RoutingMode с running/saved; `HomeSelectionPending` — режим и id выбранного профиля с saved; тексты идут в приоритете: exchange reload → reconnect → selection pending | [MainViewModel.Home.cs:49–51](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L49-L51>), [90–111](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L90-L111>) |
| Применение | Кнопка Tunnel и сайдбара привязана к `ApplyConfigurationCommand`; `HasUnsavedChanges` включает клиентские правки/selection pending; `HasPreparedChanges` также exchange reload/ReconnectRequired; при `applyingConfiguration` статус «Применяем изменения…», подтверждение снимается | [MainWindow.xaml:462–468](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L462-L468>), [MainViewModel.cs:155–160](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.cs#L155-L160>), [MainViewModel.PendingChanges.cs:139–142](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.PendingChanges.cs#L139-L142>) |
| Ошибка применения и откат | При неудаче сервиса конфиг восстанавливается из previous, runtime возвращается к прежнему, `ApplyPreparedError = "Локальная служба не подтвердила применение. Правки остались в открытом окне."`, правки остаются и повторяют попытку; при успехе saved становится desired, ошибка очищается | [MainViewModel.PendingChanges.cs:262–323](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.PendingChanges.cs#L262-L323>), [MainViewModel.cs:453–471](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.cs#L453-L471>) |
| Подключение | `HomeToggle`: CanExecute = интерактивный конфиг, не transition/apply/busy, Running либо Stopped+HasProfiles. Из Stopped при `HasClientEdits || exchangeNeedsReload` — warning «Перед подключением нажмите «Применить изменения».»; затем снимок конфига, запуск, `_runningRoutingMode = snapshot.Config.RoutingMode`, refresh сессии | [MainViewModel.Home.cs:255–295](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L255-L295>) |
| Состояния запуска/остановки | `ChangeServiceStateAsync`: `Запускается…`/`Останавливается…`, сброс сессии, Running→«Работает», Stopped→«Остановлена», ошибка службы → alert с заголовком «Ошибка запуска туннеля»/«Ошибка остановки туннеля» | [MainViewModel.cs:692–736](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.cs#L692-L736>) |
| Ошибки сессии | ready → «Сессия подтверждена сервером»; connecting → «Ожидаем ответа сервера» (display «Подключение…»); recovering; unavailable; partial; error; unpublished после третьего опроса → error | [MainViewModel.Home.cs:90–111](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L90-L111>), [180–225](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L180-L225>) |
| Занятость и protocol mismatch | `BusyStatusText`: server_busy/invitation_busy + «Повтор через N с.» либо «Повторите подключение позже.»; protocol_mismatch константа и `HomeProtocolMismatch` → «Открыть настройки» | [MainViewModel.Home.cs:197–199](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L197-L199>), [337–345](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L337-L345>), [MainWindow.xaml:443–448](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L443-L448>) |
| Совместимый вход | Видим при HomeShowCompatibility (canTryLegacy, Running, нет reload/pending/reconnect); запрос `HomeCompatibility` снимает предложение, ставит connecting; ошибка → «Не удалось передать действие локальной службе.», ложный ответ → предупреждение | [MainViewModel.Home.cs:30–32](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L30-L32>), [227–253](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L227-L253>) |
| Служба MigaClient / Windows | WindowsServiceText из снимка службы; при stopped+disabled `ServiceStatus="Служба отключена"` и HomeSessionText «Включите службу MigaClient в настройках»; не установлена → «Подключение недоступно» | [MainViewModel.cs:611–666](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.cs#L611-L666>), [MainViewModel.Home.cs:90–96](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.Home.cs#L90-L96>) |
| Режим списков | `HasRoutingRules`: в списках учитываются только `RuleBinding.Manual` и активные привязанные `RuleLists`; ручные правила при `manualMode=false` не действуют. `UsingRoutingLibrary` влияет на доступность split, но не включает его | [MainViewModel.RoutingAssignments.cs:12–14](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.RoutingAssignments.cs#L12-L14>), [RoutingLibrary.cs:35–65](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.RoutingLibrary.cs#L35-L65>) |
| Открытый профиль | `RefreshOpenedTunnelProfile`: ищет в `RouteClientProfiles`, не показывает для текущего HomePrimary; `SetSection` не-Tunnel очищает ключ; смена HomePrimary пересчитывает | [MainWindow.xaml.cs:308–315](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L308-L315>), [133–149](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L133-L149>) |
| Доступность всего стека | Внутренний StackPanel Туннеля `IsEnabled=CanInteractWithConfiguration` (`!homeBusy && !exchangeBusy && !applyingConfiguration`); поэтому при занятости недоступны и Add, и ссылка настроек, и профили, и split, и Apply | [MainWindow.xaml:429–431](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L429-L431>) |
| Команды верхней части | Кнопка WindowsServiceText открывает «Настройки»; «Открыть настройки» при HomeProtocolMismatch ведёт туда же. В срезе этапа настроек оба входа реализованы: Preferences со скроллом к `WindowsServiceSwitch` / `ProtocolLimitBox` и фокусом (см. [SETTINGS_SCENARIOS.md](SETTINGS_SCENARIOS.md)) | [MainWindow.xaml:362–366](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L362-L366>), [MainWindow.xaml.cs:119–124](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L119-L124>), [157–162](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L157-L162>) |
| Размеры окна | `Width=1000 Height=570 MinWidth=855 MinHeight=530`; видимая поверхность обычного окна измерена 984×562, минимум в макете — 839×522 (те же 16/8 px невидимой рамки) | [MainWindow.xaml:8–10](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L8-L10>) |

## Карта сценариев `index.html`

Все перечисленные ID можно выбрать в `scenarioSelect`. Сценарии `ref-invitations`, `servers-dark`, `admin-card-dark`, `invitations-light` сохранены для регрессий эталонного окна и переходов.

### Подключение, служба и сессия

| ID | Видимое состояние / что проверяется | Источник |
|---|---|---|
| `tunnel-dark` | Running, ready, split, saved split, primary Стокгольм; «Подключено · Трафик по правилам», circle «Отключиться», split включён, Apply недоступен | Home.cs:44–88, XAML:429–468 |
| `tunnel-full-connected-dark` | Running, ready, full; «Подключено · Стокгольм · тест», split снят, но доступен (есть правила) | Home.cs:44–88 |
| `tunnel-stopped-dark` | local Stopped; «Не подключено», circle «Подключиться»; split включён и доступен | Home.cs:53–58, 75–88 |
| `tunnel-windows-disabled-dark` | windows stopped+disabled; WindowsServiceText «Служба MigaClient остановлена», ServiceStatus «Служба отключена»; status «Включите службу MigaClient в настройках»; circle disabled | MainViewModel.cs:611–649, Home.cs:90–111 |
| `tunnel-not-installed-dark` | Windows service неизвестна/не установлена; «Служба MigaClient не установлена», status «Подключение недоступно»; circle disabled | MainViewModel.cs:611–649, Home.cs:90–111 |
| `tunnel-polling-dark` | Running, session не опубликована (`null`); «Проверка состояния…» | Home.cs:102–110 |
| `tunnel-connecting-dark` | session `connecting`; HomeSessionText «Ожидаем ответа сервера», display «Подключение…» | Home.cs:82–85, 104–105 |
| `tunnel-recovering-dark` | session `recovering`; «Восстанавливаем сессию» | Home.cs:106 |
| `tunnel-unavailable-dark` | session `unavailable`; «Сервер не подтвердил сессию»; circle остаётся «Отключиться» | Home.cs:107 |
| `tunnel-partial-dark` | session `partial`; «Часть маршрутов недоступна» | Home.cs:108 |
| `tunnel-error-dark` | session `error`; «Не удалось проверить сессию» | Home.cs:109 |
| `tunnel-unpublished-dark` | `unpublished` при 2 предыдущих опросах; после ещё одного → `error` (счётчик 3) | Home.cs:203–215 |
| `tunnel-busy-server-dark` | `unavailable` + server_busy, RetryAfter=45 с → «Сервер занят: достигнут общий лимит сеансов. Повтор через 45 с.» | Home.cs:197–199, 337–345 |
| `tunnel-busy-invite-dark` | `unavailable` + invitation_busy без retry → «…Повторите подключение позже.» | Home.cs:337–345 |
| `tunnel-protocol-mismatch-dark` | `unavailable` + protocol_mismatch → точный ProtocolMismatchText; видна кнопка «Открыть настройки» | Home.cs:28–32, XAML:447–448 |
| `tunnel-compat-dark` | `unavailable` + CompatibilityAction=`try_legacy`; видна enabled-кнопка «Попробовать совместимый вход»; клик → connecting | Home.cs:30–32, 227–253 |

### Профили, черновик, списки, ошибки и геометрия

| ID | Видимое состояние / что проверяется | Источник |
|---|---|---|
| `tunnel-empty-dark` | нет HomeProfiles (пустой profileId + disabled); только «Добавить сервер», профиль и split скрыты; circle-команда подключения не показана. Кнопка «Добавить сервер» открывает тот же MigaAddServerWindow, что и вкладка «Мои серверы» (см. ниже) | Home.cs:46–48, XAML:432–437, [MainWindow.xaml.cs:375–390](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L375-L390>) |
| `tunnel-same-name-dark` | два HomeProfiles с одинаковыми DisplayName и IP; две одинаковые подписи в меню, выбор различает по id; выбор второго → pending без смены режима | Home.cs:50–52, 297–316; XAML:452–457 |
| `tunnel-longnames-dark` | длинные DisplayName: карточка обрезает с ellipsis, в ComboBox полная `SelectionLabel` (в прототипе с ellipsis в узком popup), без горизонтального overflow | XAML:193–196, ServerTabViewModel.cs:335–342 |
| `tunnel-opened-dark` | split connected, открыт не-основной профиль Хельсинки → «Открыто подключение: Хельсинки · тест»; при выборе его основным сообщение скрывается; уход с Туннеля сбрасывает ключ | MainWindow.xaml.cs:308–315, 133–149; Home.cs:60–66 |
| `tunnel-full-norules-dark` | full, HasRoutingRules=false → CanToggleHomeSplit=false; тумблер disabled и снят | Home.cs:39–42, RoutingAssignments.cs:12–14 |
| `tunnel-lists-split-dark` | UsingRoutingLibrary=true, есть привязанный непустой список → HasRoutingRules=true; split включён и доступен | RoutingAssignments.cs:12–14, RoutingLibrary.cs:35–65 |
| `tunnel-lists-full-dark` | UsingRoutingLibrary=true, активных привязанных списков нет; full; split disabled | RoutingAssignments.cs:12–14 |
| `tunnel-draft-dark` | saved split → draft full; `HasUnsavedChanges` true → заголовок `MIGA (изменено)`, кнопки применения видны; display «Переподключение после применения изменений» | Home.cs:39–52; PendingChanges.cs:139–142; XAML:462–468 |
| `tunnel-apply-error-dark` | результат ошибки применения: saved снова split, running mode split, draft full сохранён; `ApplyPreparedError` и кнопка повтора, заголовок «(изменено)» | PendingChanges.cs:262–323; MainViewModel.cs:451–471 |
| `tunnel-min-dark` / `tunnel-min-light` | тот же Туннель при 839×522; без горизонтального overflow, стек 420 px остаётся в main | MainWindow.xaml:8–10 |
| `tunnel-light` | те же данные и условия в светлых Fluent-токенах | ThemePreference.cs:74–111 |

### Общий вход «Добавить сервер» из пустого Туннеля (КТ-3)

В `tunnel-empty-dark` кнопка круга «Добавить сервер» (`1412-tunnel-add`) открывает **тот же** `MigaAddServerWindow`/модальный сценарий [servers.js](src/win1412/servers.js), что и «Добавить сервер» в «Моих серверах»: `Новый сервер` → черновик VPS в «Администрировании»; `Из файла` / `Ввести текст` / `Добавить по QR` → тот же synthetic invitation import с проверками и preview. Раньше здесь стояла граница среза; теперь `N.setBoundary` не вызывается. «Отмена»/«Закрыть»/Escape не меняют `state.tunnel.profiles` и заголовок; успешный импорт добавляет профиль в `profiles`/`HomeProfiles`/`RouteClientProfiles` — он виден в Туннеле как основной (в пустом состоянии) и строкой в «Моих серверах». Обратно: импорт из «Моих серверов» виден в ComboBox Туннеля. Проверка — `browser-servers-1412.mjs`, тест «Пустой Туннель → «Добавить сервер»…» (снимки `62`–`65`), плюс проверка ComboBox в тесте текстового импорта.

### Где это проверено

- `tests/tunnel-1412.test.mjs` — **37/37**: формулы, приоритеты текстов, все состояния сессии, busy/retry, compatibility, split/list rules, выбор и одноимённость, apply/rollback/retry, переходы.
- `tests/browser-tunnel-1412.mjs` — **21/21** и [снимки состояний](verification/1.4.12/tunnel): реальные клики по circle, split, ComboBox, Apply, compatibility, alert-OK; переходы Туннель ↔ Серверы; темы, минимум, длинные имена; все сценарные снимки.
- `tests/browser-1412.mjs` — **29/29**: приглашения и прежние регрессии; `model-1412.test.mjs` — **22/22**.
- Точные ожидания из тестов 1.4.12 (не входят в `reference/`, читались через `git show` SHA): `HomeRoutingTests.CheckSwitchAndRulesAsync` (черновик, ошибка/откат, повтор, сохранение выбора), `Program.CheckHomeAsync` (пусто/одноимённые/primary/full/split), `Program.CheckLegacyLoginChoiceAsync`, `QuickVpsTests.CheckNavigationAsync` (opened profile, partial split).

## Чего в срезе нет

- Нет реальной службы, сети, VPN, WinDivert, Windows Service Control Manager, записи config. Все исходы асинхронных операций — явные входы стенда (`stand.*`), а не наблюдение системы.
- Карточка обновлений MIGA (`UpdateNotice*`) и переходы к `WindowsServiceSwitch`/`ProtocolLimitBox` (скролл/фокус) реализованы на этапе настроек синтетически; полный перечень пробелов и тестов — [SETTINGS_SCENARIOS.md](SETTINGS_SCENARIOS.md).
- В 1.4.12 XAML Туннеля нет отдельного блока «Списки» / summary (в старом UI_ACCEPTANCE.md он упомянут для прежней оболочки). В этом срезе режим списков влияет на `HasRoutingRules`, доступность split, черновик и применение; это соответствует именно `MainWindow.xaml` контрольного SHA.
- Другие разделы, Android-экраны, реальные диалоги Windows, DPI/High Contrast и пиксельная сверка Туннеля — вне этого прохода.
