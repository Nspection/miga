# Покрытие 1.4.12 — макет Windows

> Базовое описание до MIGA-31 и MIGA-32. Изменения импорта, сохранения и применения настроек приведены в [текущем отчёте](CHECK_REPORT.md).

**Действительно для:** коммита `a798eaf380bdcc0e55e0cd79db9e68289099a0fa` (2026-12-18 09:24:10 +0300), [COMMIT.txt](reference/1.4.12/COMMIT.txt#L1-L3).
**Недействительно:** все проверки и утверждения 1.3.x (`7695780…`). Они лежат в [архиве](archive/invalid-for-1.4.12/README.md) и не являются результатом этого прохода.

Актуальные проверки — [визуальное сравнение](VISUAL_REVIEW.md), [сайт загрузок](DOWNLOAD_SITE_SCENARIOS.md), [маршрутизация](ROUTING_SCENARIOS.md) и [проверки Android](android/docs/TEST_REPORT.md).

## 1. Версии контрольной точки

| Компонент | Значение | Источник в снимке |
|---|---|---|
| MIGA Agent, сборка | `1.4.12.0`, `net10.0-windows` | [MIGA Agent.csproj:9–18](<reference/1.4.12/MIGA Agent/MIGA Agent.csproj#L9-L18>) |
| MSI, версия продукта по умолчанию | `1.4.12` | [MigaInstaller.Wix.wixproj:8–9](reference/1.4.12/MigaInstaller.Wix/MigaInstaller.Wix.wixproj#L8-L9) |
| Android | `versionName 1.4.12`, `versionCode 43` | [build.gradle.kts:14](reference/1.4.12/miga_android/app/build.gradle.kts#L14), [59–62](reference/1.4.12/miga_android/app/build.gradle.kts#L59-L62) |
| Linux-сервер | `1.4.4` | [COMMIT.txt:3](reference/1.4.12/COMMIT.txt#L3) |

Снимок исходников — `design/reference/1.4.12/` (279 файлов, [манифест](reference/1.4.12/source-manifest.json), [SHA-256](reference/1.4.12/SHA256SUMS.txt)). Он получен через `git show` из контрольного коммита; checkout, смена ветки и изменения вне `design/` не выполнялись.

## 2. Что подтверждено для 1.4.12

| Область | Статус | Где проверено |
|---|---|---|
| Точная геометрия и палитра видимой поверхности эталонного окна 984×562 | **подтверждено срезом** | `reference-compare.json`, браузерные проверки, снимок 01 |
| Экран «Управление сервером → Приглашения»: состав, тексты, вкладки, строки, лимит, кнопки | **подтверждено срезом** | `model-1412.test.mjs` 22/22, `browser-1412.mjs` 29/29 |
| Переходы Туннель → Серверы → карточка сервера → Приглашения → Назад → Туннель | **подтверждено срезом** | браузерные проверки, реальные клики |
| Оболочка 1.4.12 и тёмная/светлая тема для Туннеля | **подтверждено исходниками и браузером; не пиксельно** | `tunnel-1412.test.mjs`, `browser-tunnel-1412.mjs`; нет оригинального снимка Туннеля |
| Туннель 1.4.12: служба/сессия/ошибки/busy/compat, split/full, списки, выбор и одноимённые профили, черновик/rollback/повтор | **подтверждено по XAML/обработчикам/ViewModel** | `tunnel-1412.test.mjs` 37/37, `browser-tunnel-1412.mjs` 21/21; карта — [TUNNEL_SCENARIOS.md](TUNNEL_SCENARIOS.md) |
| Серверы → Мои серверы (вся вкладка): заголовок/BackToMyServers/условия VpsDetails, строки, «Активен», «Поделиться», `⋯` у каждой строки; «Добавить сервер» 4 ветви с диалогами/ошибками/отменой; rename/invitation/routing/management/remove; buffer/virtual files; геометрия | **подтверждено по XAML/обработчикам и view-слою; не пиксельно** | `servers-1412.test.mjs` 46/46, `browser-servers-1412.mjs` 35/35; карты — [SERVERS_SCENARIOS.md](SERVERS_SCENARIOS.md), [SERVERS_GAPS.md](SERVERS_GAPS.md) |
| Серверы → Администрирование: список VPS, меню, карточка, действия, диалоги, Назад; вкладки Сеансы/Проверка/Настройки/Порты; условные команды full-сценария (site/update/install/owners/removal) | **подтверждено по исходникам и интерактивно; не пиксельно** | те же 46/46 и 35/35; одноимённые id, черновик/применение, отмена/ошибки, SetSection-черновик; [SERVERS_GAPS.md](SERVERS_GAPS.md) |
| Серверы → Администрирование · современные роли, приглашения и сеансы (`servers-admin-clients-dark`) | **source-shaped современный слой; не пиксельно** | per-VPS клиенты, pending-администратор отдельным приглашением, подтверждение повышения без изменения VPN, отзыв/отключение, защита черновика, валидация роли/срока, конфликт ревизий, refresh с ошибкой/повтором, постраничные сеансы и пересчёт; `admin-access-1412.test.mjs` 16/16, `browser-admin-access-1412.mjs` 15/15, `browser-admin-fresh-1412.mjs` 6/6 (свежий file:// без loadScenario, реальные клики), 2 темы × 2 размера, 33 + 9 снимков. Modern-слой включён с первого кадра в обычной навигации для всех VPS по `capabilitiesFor(record)`, без проверки имени сценария и без отдельного legacy-гейта; стартовые 8 строк — это `record.access` (пиксельная геометрия сохранена), а `1412-adm-*` обрабатывают действия сразу; данные каждого VPS независимы, проверены два одноимённых VPS с общими id клиентов; черновик защищён при уходе и через боковую панель; нет реального SSH/claim/асинхронности — [ADMIN_ACCESS_SCENARIOS.md](ADMIN_ACCESS_SCENARIOS.md) |
| Серверы → Администрирование · современная «Проверка» | **source-shaped современный слой; не пиксельно** | статус/сеть/время, NTP-состояния и подтверждение sync, UDP-диапазоны/три команды/прогресс/«Отменить»/частичный результат/ошибки/повтор, capability-гейты; `admin-diagnostics-1412.test.mjs` 9/9, `browser-admin-diagnostics-1412.mjs` 8/8, обе темы × 2 размера, 16 снимков. Нет реальных UDP/SSH/NTP; крупные диапазоны ускоренно пачками — [ADMIN_DIAGNOSTICS_SCENARIOS.md](ADMIN_DIAGNOSTICS_SCENARIOS.md) |
| Серверы → Администрирование · G-07 обслуживание службы VPS | **локальная модель; не реальный installer** | `admin-maintenance.js`: SSH update/reinstall/install и приглашенческий `vpn_update`, подтверждения, этапы комплекта/передачи/backup/verify, отмена только подтверждения (UI-отмены подготовки нет; W.cancel — тест-инъекция снаружи), fail→retry, unknown+pending→«Проверить исход обновления», защита от повторного запуска; `admin-maintenance-1412.test.mjs` 7/7, `browser-admin-maintenance-1412.mjs` 5/5 (обычный file://, SSH-сбой, приглашение, light 839×522), 10 снимков; версия приложения не меняется, настройки/клиенты/второй VPS сверяются — [ADMIN_MAINTENANCE_SCENARIOS.md](ADMIN_MAINTENANCE_SCENARIOS.md) |
| Серверы → Администрирование · G-08 SSH-владельцы и адреса | **локальная модель; не реальный SSH** | `admin-owners.js` по ревью: `sshOwners`; выбранная `Ssh` (`activeOwnerId`, host/user в карточке) ≠ `SshActionServer` (ordered selected-first, first connected ?? Ssh; summary/toggle/credentials) ≠ `HasConfirmedSsh` (connected && confirmed && bindingFingerprint===record.fingerprint, локальный `local-fp-id`). Проверены выбор отключённого operator при подключённом root, отключение root → оба off, G-07/диагностика/удаление вкл/выкл, чужой fingerprint, EditingOwner-пароль, pending не сбрасывается; VPN-only OwnerSession→AddOwner-форма (пусто/дубликат/отмена/валид); два одноимённых VPS, обычный file:// без QA, light 839×522; `admin-owners-1412.test.mjs` 4/4, `browser-admin-owners-1412.mjs` 5/5, 7 снимков — [ADMIN_OWNERS_SCENARIOS.md](ADMIN_OWNERS_SCENARIOS.md) |
| Серверы → Администрирование · G-09 полное удаление MIGA | **локальная модель; не реальный SSH** | `admin-removal.js`: plan token/host/site/invitations/backups, confirm ack+host, SSH/приглашение этапы, исходы removed/partial/changed/failed/unknown/not_started с сообщениями; повтор только через новый preview/confirm с живым каналом/токеном/привязкой; removed очищает владельцев/доступы и скрывает site/update/quick, сохраняет settings/VPN; восстановление EditingOwner→install; `admin-removal-1412.test.mjs` 10/10, `browser-admin-removal-1412.mjs` 8/8, 13 снимков — [ADMIN_REMOVAL_SCENARIOS.md](ADMIN_REMOVAL_SCENARIOS.md) |
| Серверы → Администрирование · G-10 прямой сеанс MIGA, NextAction, legacy SSH-настройки | **локальная модель** | `admin-direct.js`: Подключиться/Отключить MIGA, directProfiles, NextAction Повторить/Восстановить/старт/credentials/update, очистка при смене карточки; `admin-conditions.js`: site_transfer, restart/start, legacy settings modal; pending/ошибки; direct 5/5 модель + 3/3 браузер, legacy 2/2 + 3/3, 9 PNG direct + 4 PNG legacy — [ADMIN_DIRECT_SCENARIOS.md](ADMIN_DIRECT_SCENARIOS.md); RightsDenied/NeedsRecoveryConfirmation/ActionKind.Update/HasPending/priority/owners — acceptance 8/8 модель + 10/10 браузер, issued-import 9/9 модель, 5 PNG; [SERVERS_GAPS.md](SERVERS_GAPS.md) G-10 |
| OpenInTunnel по `routeProfiles`, скрытые из маршрутов не показываются, смена primary и уход с экрана | **подтверждено моделью и браузером** | `openedProfileInfo` + тесты; 1.4.12-источник ниже |
| Android 1.4.12 (43) | **встроенный автономный макет** | локальный iframe `android/index.html` 1100×900 на вкладке Android; без обрезки; старые предупреждения удалены |
| «Маршрутизация» КТ-4 (эталоны 6–7) | **реализовано синтетически, с оставшимися пробелами** | живой список 3 активных + 2 скрытых, поиск/фильтры, назначение/активность/редактирование/удаление/каталог/создание, вход из меню профиля по id, отдельное окно «Изменить список» 922×772 с вкладками/счётчиками/поиском/выбором/вводом/валидацией. См. [ROUTING_SCENARIOS.md](ROUTING_SCENARIOS.md); полная синхронизация с RulePlan ещё не сделана |
| Импорт / Экспорт | **source-shaped локальная модель; не пиксельно** | `miga-user` v1/v2, несколько серверов, авто/ручное сопоставление и неразрешённые цели, предпросмотр с инвалидацией и повтором, выборочное применение к общему черновику, точный экспорт, отмена без изменений, обратный импорт виртуального файла; `exchange-1412.test.mjs` 18/18, `browser-exchange-1412.mjs` 13/13, 2 темы × 2 размера. Нет криптографии/реальных файлов/полной асинхронности и части `PlanAsync` — [EXCHANGE_SCENARIOS.md](EXCHANGE_SCENARIOS.md) |
| Реальная сборка/установка/запуск/сеть | **не выполнялись** | отдельная приёмка, не дизайн-срез |

### Этап настроек: переходы из Туннеля и UpdateNotice (обновлено)

Этап настроек реализован синтетически: экран `preferences` больше не заглушка темы. Полный список возможностей и пробелов — [SETTINGS_SCENARIOS.md](SETTINGS_SCENARIOS.md).

| Вход в Туннеле | Поведение оригинала 1.4.12 | Где в источнике | Статус в срезе |
|---|---|---|---|
| Кнопка `WindowsServiceText` | `OpenWindowsService_Click`: `SetSection("Preferences"); PreferencesPanel.ScrollToTop(); WindowsServiceSwitch.Focus();` | [MainWindow.xaml:362–364](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L362-L364>), [MainWindow.xaml.cs:119–124](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L119-L124>) | **реализовано**: `1412-open-service-settings` → Preferences, scrollTop=0, фокус на `pref-service-toggle`; проверено browser-settings |
| «Открыть настройки» при `HomeProtocolMismatch` | `OpenProtocolSettings_Click`: `SetSection("Preferences"); ProtocolLimitBox.BringIntoView(); ProtocolLimitBox.Focus();` | [MainWindow.xaml.cs:157–162](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L157-L162>) | **реализовано**: `1412-open-protocol-settings` → Preferences, `pref-protocol.focus()` + `scrollIntoView`; проверено browser-settings |
| `UpdateNoticeCard` | `AutomationProperties.Name="Обновление MIGA"`; `UpdateNoticeText`; «Установить» / «Позже» / `✕` | [MainWindow.xaml:375–426](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L375-L426>) | **синтетически реализовано** в Settings/Tunnel для `settings-update-available-dark`; полная логика `UpdateNoticeController` и реальная установка — пробелы [SETTINGS_SCENARIOS.md](SETTINGS_SCENARIOS.md) |

У Settings также проверены: `settings-max-dark` 1920×1032, `settings-small-dark` со скроллом, maximize/restore по `caption-max`, тема, служба, источник правил (save/reset/error), Маршруты по спискам (confirm), MSS/протокол/DNS/журнал (dirty/apply), подсказки, журнал/диагностика, UpdateNotice. Тесты — `settings-1412.test.mjs` 11/11, `browser-settings-1412.test.mjs` 13/13 и `browser-update-flow-1412.test.mjs` 5/5 (этапы обновления/отмена/ошибка/повтор, 12 снимков в [settings/update-flow](verification/1.4.12/settings/update-flow)). Реальные служба/сеть/файлы/установка не задействованы.
## 3. Эталонное окно: геометрия, цвет, текст, значки

### 3.1. Что именно измерено

Пользовательский PNG 1920×1080 — временный эталон. Он не копируется в проект и не используется как подложка. Видимая поверхность переднего окна в нём: `(522,368)–(1506,930)`, то есть **984×562 px**. Это согласуется с `Width=1000 Height=570` у [MainWindow.xaml:8–10](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L8-L10>): WPF-окно включает невидимые resize-рамки; для сравнения взят видимый прямоугольник.

Эталонный кадр прототипа строится только из DOM: [index.html](index.html) → `MigaDesign.win1412.setReferenceStage(true)` или кнопка стенда. Окно ставится в `(522,368)` на однотонный `#050505`; [снимок 1920×1080](verification/1.4.12/02-reference-stage-1920x1080.png) создан без фонового изображения. Пользовательский снимок в проекте отсутствует.

### 3.2. Геометрия (в пикселях от левого верхнего угла видимой поверхности)

| Элемент | Значение | Источник/подтверждение |
|---|---|---|
| Окно | `984×562`, углы скруглены | измерение видимой поверхности; браузерная проверка |
| Системный title bar | высота `30`; нативный `MIGA`, иконка, `─ □ ×` | [MainWindow.xaml:1–10](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L1-L10>), [ThemePreference.cs:194–212](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L194-L212>); в макете рамка нарисована CSS/SVG |
| Боковая колонка | `x=0..169`, ширина `170` | [MainWindow.xaml:263–267](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L263-L267>) |
| Пункт меню | высота `40`, отступы `6` по бокам, `15` сверху, `4` между | [MainWindow.xaml:14–20](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L14-L20>), [273–310](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L273-L310>); активная «Серверы»: `x=7..161`, `y=90..127` |
| Нижний блок | «Версия 1.4.12», GitHub, «Применить изменения» (144×30) | [MainWindow.xaml:312–356](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L312-L356>), [MainWindow.xaml.cs:63–68](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L63-L68>) |
| `‹ Назад` | `x=194`, `y=57`, `88×38` | [AdminLayout.cs:64–76](<reference/1.4.12/MIGA Agent/Views/Dialogs/AdminLayout.cs#L64-L76>), [AdminPanel.Cards.cs:1264–1268](<reference/1.4.12/MIGA Agent/Administration/AdminPanel.Cards.cs#L1264-L1268>) |
| Заголовок «Управление сервером» | `23px`, bold; контекст `13px`, `VpsSecondaryBrush` | [AdminLayout.cs:64–76](<reference/1.4.12/MIGA Agent/Views/Dialogs/AdminLayout.cs#L64-L76>) |
| Активная вкладка «Приглашения» | заливка `x=195..301`, `y=126..154`; подчёркивание `x=199..297`, `y=153..155` | [AdminPanel.Cards.cs:1269–1280](<reference/1.4.12/MIGA Agent/Administration/AdminPanel.Cards.cs#L1269-L1280>), [TabPages.xaml:212–280](<reference/1.4.12/MIGA Agent/Views/TabPages.xaml#L212-L280>) |
| «Новое приглашение» | `x=186..344`, `y=179..214`, `159×36` | [AdminLayout.cs:27–36](<reference/1.4.12/MIGA Agent/Views/Dialogs/AdminLayout.cs#L27-L36>), [ServerClientsWindow.cs:147–150](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L147-L150>) |
| Строка приглашения | высота `67`, нижняя граница `1px`; четыре разделителя `y=293,360,427,494` | [ServerClientsWindow.cs:339–379](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L339-L379>), [App.xaml:11–25](<reference/1.4.12/MIGA Agent/App.xaml#L11-L25>) |
| Плитка инициала | `38×38`, радиус `10`, слева `12px` до текста | [ServerClientsWindow.cs:357–368](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L357-L368>) |
| «Общий лимит · 64» / «Настроить» | нижний блок в той же колонке; кнопка `Настроить` справа | [ServerClientsWindow.cs:49–53](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L49-L53>), [121–136](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L121-L136>) |

DOM-проверки браузера дополнительно фиксируют координаты элементов (а не только пиксели снимка): `app 984×562`, `titlebar 30`, `sidebar 170`, `back (194,57,88,38)`, `invitations-root (186,179,782,367)`, первая плитка `(200,242,38,38)` и следующие через 67 px.

### 3.3. Цвета

Значения ниже — из исходников 1.4.12 и из совпавших пиксельных проб эталона/макета.

| Роль | HEX | Источник |
|---|---|---|
| Фон окна / `VpsSurfaceBrush` (тёмная) | `#202020` | [ThemePreference.cs:92–93](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L92-L93>), проба `rgb(32,32,32)` |
| Фон сайдбара | `#1C1C1C` | динамический `SolidBackgroundFillColorSecondaryBrush`; проба `rgb(28,28,28)` |
| Активная «Серверы» `VpsSelectionBrush` | `#096CBB` | [ThemePreference.cs:94–95](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L94-L95>) |
| Бренд / primary, `MigaBrandBrush` | `#008CFF` (тёмная) | [TabPages.xaml:3](<reference/1.4.12/MIGA Agent/Views/TabPages.xaml#L3>) |
| Заливка активной вкладки / плитки `VpsTintBrush` | `#183855` | [ThemePreference.cs:90–91](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L90-L91>) |
| Текст вкладок `VpsTabBrush` | `#81CAFF` | [ThemePreference.cs:88–89](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L88-L89>) |
| Контур `VpsOutlineBrush` | `#464E5B` | [ThemePreference.cs:96–97](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L96-L97>) |
| Вторичный текст `VpsSecondaryBrush` | `#BBCBDB` | [ThemePreference.cs:98–99](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L98-L99>) |
| Primary action | `#075EA8` | [TabPages.xaml:71](<reference/1.4.12/MIGA Agent/Views/TabPages.xaml#L71>) |

Совпавшие пиксельные пробы `reference-compare.json`: фон сайдбара `(28,28,28)`, основной фон `(32,32,32)`, выбранная «Серверы» `(9,108,187)`, primary-кнопка `(0,140,255)`, tint вкладки/плитки `(24,56,85)`, разделитель `(70,78,91)` — расхождение 0 по каждому каналу. Светлая тема макета построена по токенам `ThemePreference.cs` (в т. ч. `#F3F3F3`, `#1674C5`, `#ADD4F3`), но светлого эталонного снимка пользователь не присылал; она не участвует в пиксельной метрике.

### 3.4. Тексты и значки

Тексты взяты из 1.4.12-исходников, а не из пользовательского скриншота:

- «Управление сервером», `название · SSH` — [AdminPanel.Cards.cs:1261–1267](<reference/1.4.12/MIGA Agent/Administration/AdminPanel.Cards.cs#L1261-L1267>);
- «Приглашения», «Сеансы», «Проверка», «Настройки», «Порты» — [AdminPanel.Cards.cs:1271–1274](<reference/1.4.12/MIGA Agent/Administration/AdminPanel.Cards.cs#L1271-L1274>);
- «Новое приглашение», «Обновить приглашения», «Общий лимит · {0}», «Настроить»/«Свернуть» — [ServerClientsWindow.cs:122–150](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L122-L150>);
- «Сеансов N / L  ›», `VPN · ID …` и `ExpiresAt` → ` · до <дата время>` перед ` · ID` — [ServerClientsWindow.cs:71–81](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L71-L81>);
- пункты меню и «Импорт / Экспорт» — [MainWindow.xaml:273–310](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L273-L310>); «Версия 1.4.12» — [MainWindow.xaml.cs:63–68](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L63-L68>);
- «Служба MigaClient работает» и родственные статусы — [MainViewModel.cs:621–626](<reference/1.4.12/MIGA Agent/ViewModels/MainViewModel.cs#L621-L626>).

Значки: питание `M 12,0 V 12 M 5,4 A 10,10 0 1 0 19,4` — [MainWindow.xaml:12](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L12>); обмен `M 2,5 …` — [MainWindow.xaml:298–300](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L298-L300>); `▤`, `⑂`, `` (`Segoe MDL2 Assets`) — [MainWindow.xaml:285–307](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L285-L307>). Инициал — первый текстовый элемент имени, `?` для пустого ([ServerClientsWindow.cs:73](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L73>)); в макете используются синтетические имена.

**Кегль и толщина (проверено замером).** `InvitationTemplate` задаёт имени `15px SemiBold`, доступу и счётчику `13px Normal` ([ServerClientsWindow.cs:347–377](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L347-L377>)); `AdminLayout.Action` задаёт подписям кнопок `14px SemiBold` ([AdminLayout.cs:27–36](<reference/1.4.12/MIGA Agent/Views/Dialogs/AdminLayout.cs#L27-L36>)). В CSS это `.w1412-inv-name` 15px/600, `.w1412-inv-access` и `.w1412-inv-count` 13px/400, кнопки среза 14px/600. Пиксельный замер: у четырёх счётчиков высота ink совпала, ширина совпала, масса ink отличается на +0.71…+1.22%; у «Новое приглашение», «Обновить приглашения», «Настроить» высота и ширина ink совпали, масса +3.38%, +0.92%, +4.62% (ClearType против DirectWrite). Подробности — `review.typography` в [reference-compare.json](verification/1.4.12/reference-compare.json).

### 3.5. Синтетика и осознанные отличия

| Что | В эталоне пользователя | В макете |
|---|---|---|
| Имена/ID приглашений | личные значения пользователя (ширина имён 32/201/63/34 px, строки доступа 205/209/326/205 px) | 8 вымышленных строк: «Тест», «Рабочий ноутбук для тестов», «Планшет», «Ключ», …; ширина имён 29/199/62/38 px; ID `synthetic-id-0001-7f3a9c2b`, `…0002-91c4bd7e`, `…0003-ac52e18f`, `…0004-5ed3a062` (26 символов); строки доступа 209/213/334/213 px. Лимиты 5/1/5/10 и сеансы 0/1/0/0 сохранены. |
| `ExpiresAt` третьей строки | личная дата/время пользователя | синтетическая: `ExpiresAt=1800027000`, Europe/Moscow → «VPN · до 15.01.2027 18:30 · ID …». Остальные видимые строки — `expiresAt=0`, без «до» |
| Сервер | реальная подпись | `Север · SSH`, адрес `203.0.113.10` (RFC 5737) |
| Число строк | видны 4; сколько всего — неизвестно | 8 синтетических, видны 4; прокрутка проверена реальным колесом/scrollTop |
| Шрифт/растеризация | WPF/DirectWrite, Windows 11 | Chromium, тот же Segoe UI; отдельные глифы и антиалиасинг отличаются — это основной остаток пиксельной разницы |
| Рамка и подпись окна | нативные DWM-кнопки/тень | нарисованы SVG/CSS в том же месте; без проверки наведения/нажатия и системной тени |
| Скроллбар | WPF-оверлей: x=960, top=243, 2×135 px, `#9A9A9A` | нативный скроллбар прозрачен; DOM-оверлей `#9A9A9A` ровно x=960, top=243, 2×135 px, едет при прокрутке |
| Иконка приложения | MIGA `.ico` | тот же `.ico` (SHA/bлоб совпадают с `a798eaf…`) |
| Дополнительные состояния | их нет на одном снимке | редактор, раскрытые настройки, шестая–восьмая строки, светлая тема — авторский интерактив, не выданный за эталон |

Числовая сверка 1:1 (не OCR, а пиксельная): **MAE 3.584/255**, доля пикселей в пределах ±8 на канал — **95.39%**, ±16 — **95.59%**. Точные bbox-якоря активной «Серверы», primary-кнопки и tint вкладки/плиток совпали с эталоном (дельта 0 по x/y/w/h); четыре разделителя строк совпали (дельта 0). Остаток — антиалиасинг текста, синтетические строки, нативная рамка и скроллбар. Подробности — [reference-compare.json](verification/1.4.12/reference-compare.json).

### 3.6. Итерация 2: возвращённые точки ревью

- Фон «Обновить приглашения» в `(365,190)` и «Настроить» в `(900,520)` — `#202020` (было `#2C2C2C`); фон неактивной «Применить изменения» в `(15,522)` — `#262626` (было `#1C1C1C`); край сайдбара в `(169,280)` — `#1D1D1D` (было `#3A3A3A`). Все четыре точки добавлены в `review.pixel_samples` и совпали с эталоном (дельта каналов 0).
- Ползунок сдвинут с x=966 на **x=960**; проверены top=243 и высота **135 px** — совпали. Он рисуется DOM-оверлеем поверх прозрачного нативного скроллбара, поэтому ширина списка и совпавшие 159×36 / 180×36 кнопок не изменились.
- Третья строка получила синтетический `ExpiresAt`; формат — из `ClientRow.Access` ([ServerClientsWindow.cs:71–81](<reference/1.4.12/MIGA Agent/Views/Dialogs/ServerClientsWindow.cs#L71-L81>)). Модельные тесты: срочный и бессрочный случаи; браузерный — текст строки и `aria-label`.
- Под размеры счётчиков и кнопок добавлены проверки `getComputedStyle` (13px/400 и 14px/600) и пиксельные ink-замеры в `review.typography`.
- `compare-reference-1412.py` больше не имеет пути к PNG по умолчанию: `--reference` обязателен; при невыполнении любой из 14 review-проверок скрипт возвращает код 1.

## 4. Доступный сценарий и переходы

Все органы — `<button>`, `<input>`, `<select>`; у вкладок `role="tab"` + `aria-selected`, у списка `role="listbox"`, у строк `role="option"` с человекочитаемым `aria-label`; активный пункт меню имеет `aria-current="page"`. Фокус-кольцо видно на кнопках/полях; `Enter` на «Настроить» раскрывает настройки (проверено CDP-вводом), `Escape` закрывает границу среза или редактор и на экране приглашений возвращает «Назад».

Проверено реальными DOM-кликами (`browser-1412.mjs`):

1. Старт из эталона → `Туннель` (боковое меню) → `Серверы` → вкладка `Администрирование` → `Управление сервером` → экран приглашений → `‹ Назад` → `Туннель`.
2. `Мои серверы`/`Администрирование` переключаются; «Администрирование» — список VPS с `⋯` у каждой строки, карточка с действиями и «Назад»; вкладки `Приглашения → Сеансы → Проверка → Настройки → Порты` живые, без заглушек.
3. `Настроить` раскрывает поле, `128` сохраняется в «Общий лимит · 128», блок сворачивается; `0`/`513` модель отклоняет.
4. «Новое приглашение»: пустое имя даёт «Укажите имя устройства или получателя.»; после имени и лимита 3 появляется строка `synthetic-id-0009-00000009` с «Сеансов 0 / 3  ›». «К приглашениям»/отмена не меняют список.
5. «Обновить приглашения» увеличивает синтетическую ревизию и показывает время. Прокрутка списка сохраняется при раскрытии настроек.
6. Тема меняется в стенде и в «Настройках» макета; у черновика Туннеля заголовок `MIGA (изменено)`, кнопка применения активна; после синтетического применения заголовок снова `MIGA`.
7. `OpenInTunnel` показывает «Открыто подключение: …» только для не-основного видимого маршрутного профиля; уход с Туннеля сбрасывает ключ (1.4.12: `SetSection` очищает `_openedTunnelProfile`, [MainWindow.xaml.cs:133–149](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L133-L149>)).
8. Вкладка `Android 1.4.12 · 43` показывает локальный iframe с автономным Android-макетом; обратно в Windows — тот же стенд. Сетевых запросов нет, JS-ошибок нет.
9. Третья строка показывает «VPN · до 15.01.2027 18:30 · ID …»; у первой/второй/четвёртой «до» нет. Цвета, ползунок и типографика проверяются автоматически в `review` сравнения (14/14 PASS).

## 5. Что именно изменилось в 1.4.12 относительно прежней модели

- **Системная рамка.** 1.4.12 использует обычное окно с нативным title bar и DWM dark frame; в макете больше нет старой собственной шапки/переключателей тем в ней. См. [MainWindow.xaml:1–10](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L1-L10>), [ThemePreference.cs:194–212](<reference/1.4.12/MIGA Agent/Services/ThemePreference.cs#L194-L212>).
- **Состав оболочки.** 170 px, пять пунктов с «Импорт / Экспорт», `Версия 1.4.12`, GitHub и «Применить изменения» внизу сайдбара. Старая компоновка 1.3 заменена целиком; Туннель перерисован в этих координатах.
- **Туннель (КТ-2).** Активный `index.html` больше не загружает `engine.js`/`scenarios.js` 1.3.x; [tunnel.js](src/win1412/tunnel.js) реализует модель 1.4.12 по [MainWindow.xaml:123–470](<reference/1.4.12/MIGA Agent/MainWindow.xaml#L123-L470>), обработчикам [MainWindow.xaml.cs:133–490](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L133-L490>) и ViewModel. Состояния и сценарии — в [TUNNEL_SCENARIOS.md](TUNNEL_SCENARIOS.md).
- **Применение/тумблер.** `CanToggleHomeSplit` учитывает `HasRoutingRules/HomeSplitEnabled`; переключение split и выбор профиля меняют только черновик; `HasUnsavedChanges/WindowTitle` включают selection pending; `ApplyConfigurationCommand` доступен при `HasPreparedChanges` и условиях службы. Ошибка применения восстанавливает saved/runtime и оставляет черновик с `ApplyPreparedError`; повтор применяет его. Всё проверено в `tunnel-1412.test.mjs` и браузерных сценариях.
- **OpenInTunnel.** `RefreshOpenedTunnelProfile` теперь ищет в `RouteClientProfiles` (не во всех сохранённых), причём ключ сравнивается с `MainViewModel.RuleProfileKey`; `SetSection` не-Tunnel сбрасывает ключ ([MainWindow.xaml.cs:308–315](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L308-L315>), [133–149](<reference/1.4.12/MIGA Agent/MainWindow.xaml.cs#L133-L149>)). В новой модели это реализовано `routeProfiles`/`openedProfileInfo` и проверено, включая случай `hiddenFromRoutes`.
- **Серверы (КТ-3, итерация ревью `b141e4d8…`).** `VpnRows` получил `⋯` у каждой строки; «Администрирование» — Vps-список, карточку, диалоги и все пять вкладок. Исправлено по ревью: `ServersHeading`/`BackToMyServers` и скрытие heading/tabs при VpsDetails по XAML, DOM-метрики и узкое окно, токен-скроллбар без белой полосы, `SetSection` через левое меню сохраняет черновик без произвольного confirm, внутренний clipboard/virtual files с повторным импортом, `servers-admin-full-dark` с условными командами (site/install/update/owners/removal), общий add-server из пустого Туннеля. Матрица результатов и остающихся пробелов — [SERVERS_GAPS.md](SERVERS_GAPS.md); таблицы действий — [SERVERS_SCENARIOS.md](SERVERS_SCENARIOS.md).

## 6. Android 1.4.12 (43) — встроенный автономный макет

`design/android/index.html` (43, `versionName 1.4.12`, SHA серии a798eaf) уже передан отдельным Android-чатом. Оболочка больше **не показывает** предупреждение «на пересверку»: вкладка `platformAndroid` содержит локальный `<iframe src="android/index.html">` без переписывания Android-файлов. Iframe — 1100×900 CSS px, вся страница Android внутри загружается со своим стендом и телефоном 412 dp; Windows-harness при выборе Android скрывается, чтобы не обрезать и не смещать встроенный макет. Ссылка на iframe только локальная (без сети).

| Проверка оболочки | Результат |
|---|---|
| Кнопка Android | текст `Android 1.4.12 · 43` (без warning-класса), при нажатии Windows app-frame скрыт |
| Iframe | `data-testid=android-frame`, `src=android/index.html`, `getBoundingClientRect` 1100×900; `Page.getFrameTree` содержит дочерний `android/index.html` |
| Устаревшие предупреждения | в `document.body.innerText` больше нет `НА ПЕРЕСВЕРКУ`; старый заголовок «ещё не пересобран» удалён |
| Возврат | `platform-windows` возвращает тот же Windows-стенд; старые сценарии/харнесс работают |
| Снимок | [android-embedded-shell.png](verification/1.4.12/android-embedded-shell.png) |

Содержимое Android-макета (8/экраны/проверки) — поставка отдельного чата: в этом проходе проверена только загрузка/встраивание оболочкой; Android-файлы не редактировались. Старые 1.3.x Android-отчёты остаются в архиве и к 1.4.12 не относятся.
## 7. Границы приёмки

- Проверялся только дизайн-прототип в браузере; реальная сборка WPF-приложения, MSI, Android и Linux-сервера не запускалась. Никаких сетевых/VPN-соединений нет.
- Прототип не является пиксельной копией всего приложения: вне среза находятся остальные разделы; «Серверы» сделаны по XAML/обработчикам без оригинального снимка. Условные команды доступны через `servers-admin-full-dark`, но остаются синтетическими упрощениями; полный список несоответствий — [SERVERS_GAPS.md](SERVERS_GAPS.md).
- Не проверялись: High Contrast, масштаб DPI, наведение/фокус/нажатие нативных элементов против Windows, реальный тёмный/светлый системный выбор, локализованные строки вне показанных условий.
- **Туннель не сравнивался пиксельно:** оригинального утверждённого снимка Туннеля для 1.4.12 нет. Покадровое сравнение других экранов приведено в отдельном отчёте. Кадры Туннеля — авторские снимки для ревью по исходникам; WPF-метрики/анимации/нативная рамка не замерялись.
- Старые 44/44 модельные и 32/32 браузерные проверки 1.3.x **недействительны** для 1.4.12 и не суммируются с новыми результатами.












