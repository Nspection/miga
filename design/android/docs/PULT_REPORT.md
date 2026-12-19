# Отчёт через Пульт

Исходное поручение: `job=38e4ff8beb76b90874f7cf1c8edd1b5e0cb743e1a2cfd344513f19f6bcf6ca14`, ссылка отправителя `https://170.168.16.128/#host=owner-pc&harness=codex&chat=01a288d0-bf25-7263-818e-e311d4eafc7a`.
Уточнение о свежем запуске: `job=88328d7d8b1961d91ad64a821c4711325fa6fb3f2f1e4c842d43c2c7890e2c07`.

Хронология:

1. `pult_send` — старт и фиксация SHA; job `c34516155a28e118f1b76778947e4b78649e61187c6837756222f780b05b5bb4` (`sending`/queued).
2. Свежий запуск выявил падение `makeBase` на форме `APP_CATALOG`. Исправлено: каталог оставлен списком пар, `makeBase` и `AppIcon` используют одинаковый формат; перепаковка и все сценарии перепроверены. Об этом сообщено в промежуточном отчёте.
3. `pult_send` — промежуточный итог после 31/31 браузерных, 14/14 модельных тестов и 42 снимков; job `dfbcf34b825601af7f3831f258e9e58b00662e6e371e8880bbf62ac8bd86859d`, статус `queued`, `nativeQueueConfirmed=true`.
4. `pult_reply` — попытка итогового ответа; job `be5564a89ccafd7f6a31ff6bcce6b63d658c6b3a8c32e86932828050346d8f99` завершился `failed`/`CODEX_OWNER_UNAVAILABLE` с указанием отправить итог один раз через `pult_send` на ту же ссылку.
5. `pult_send` — итоговый отчёт отправлен один раз по подсказке; job `f90ba9d405b61e77df5477c69bef110746f6eac42514663f2ff5085088546e25`, статус `queued`, `nativeQueueConfirmed=true`, `deliveryConfirmed=false`.

Содержание итогового сообщения: путь `D:\miga-dev\design\android\index.html`, SHA-256 `33FFB6CBEA8786C6BEF517A41AA8AAE06B29D8752E8038B13A4DD78D75A3C636`, 12 страниц, 31/31 + 14/14 тестов, 42 снимка, ссылки на README/CODE_MAP/TEST_REPORT/SCREENSHOTS, а также явные границы (нет эталона на реальном телефоне; системные операции и криптография имитированы; редкие ветки перечислены в CODE_MAP).

## Второй функциональный блок (job `50db139ce1420d59d21404fde3dc18c204e6f3a73b18aff35e925e7d3aaf3f0e`)

1. `pult_send` — подтверждение приёма и план работ; job `05dca472c7f039962c8a746b3672aa8a6596cfbe7797acaec4d324c2a7020ebd` доставлен (`completed`, `deliveryConfirmed=true`): владелец подтвердил 31/31 прошлых сценариев и попросил продолжать до полного соответствия.
2. Реализованы и проверены: OwnerFirstDialog с нуля (отмена, ошибки, повтор, успех, закрытие с предупреждением), MirrorSync/recover/ack и legacy-pending, несколько SSH-endpoint с добавлением и переключением, lifecycle unknown/busy/failed/not_started с блокировкой повтора и восстановлением по коду.
3. Итог: `index.html` 502 921 байт, SHA-256 `3B858DB503BF2D6C325849141F82E5ABD7EA25166433C06823C4BF09D917F1AB`; 35/35 браузерных, 14/14 модельных, 51 снимок.
4. `pult_reply` — попытка итогового ответа; job `a48d057be0ba60fa5cd3de621cd526b30c2f03cb2135488dd2065fdf91440cc4`, результат `failed`/`CODEX_OWNER_UNAVAILABLE`.
5. `pult_send` — итог по функциональному блоку отправлен один раз по той же ссылке; job `cf64c3234f1b3aeeba5eec547c21df972135b8feb35664bf697ad9926b42162a`, статус `queued`, `nativeQueueConfirmed=true`. В сообщении отдельно перечислены оставшиеся отличия (реальные операции/криптография имитированы; одно pending-действие на карточку и один pending-sync на сайт; занятость логина владельца проверяется QA-флагом/admin, а не сервером; реальные проверки зеркала и чтение папки не выполняются; часть редких веток без отдельных сценариев).

## Третий блок: legacy-служба и ошибки сервера/манифеста (job `702edace15c3189a2559de5a862c1f104452f873ff2c75937c5346c943ec6993`)

1. `pult_send` — подтверждение приёма; job `ad082fb8006fb2e1255917fc39a7a09d59daada788b2a071847c17f6789338a2` доставлен: владелец подтвердил начало этапа.
2. Реализованы: legacy-служба 1.4.2 (доступность обновления, точное подтверждение, отмена, candidate_failed, unknown → recover, успех 1.4.4 и современные capabilities, legacy service details); полная карта `adminMessage()` и однократные серверные ошибки для приглашений/настроек/портов/UDP; полная карта `UpdateTexts.error()` на стадии CHECK с возвратом конфигурации и повтором.
3. Проверки: 38/38 браузерных сценариев (новые 35–37 — реальные клики при 360 px в тёмной теме), 14/14 модельных, 61 снимок, 32 сценария QA, iframe 480×800. Итог: `index.html` 523 385 байт, SHA-256 `6565F929ECF24DAA0B8E6F54A87061AAEEA03E88B8C3D8C98EA6F76F53A79E56`.
4. `pult_reply` — попытка итогового ответа; job `f90dccad9db5d56a5ae46a11ed94613ee99c20e92c03579d21f510e9fbb714ae`, результат `failed`/`CODEX_OWNER_UNAVAILABLE`.
5. `pult_send` — итог отправлен один раз по той же ссылке; job `d77932beb12bb889b6e5cf69853937929c33f1aa33b5b91d98be94d5f9352e8a`, статус `queued`, `nativeQueueConfirmed=true`. В отчёте отдельно перечислены оставшиеся отличия (имитации транспорта/криптографии; QA-код вместо реального сервера/манифеста; CHECK-стадия ошибок; не все коды с отдельным кликом; legacy только для активной службы 1.4.2; одно pending-действие на карточку).

## Четвёртый блок: контраст VpsHeader и ошибки обновления на стадиях (job `b6cc20d87eb1cd7e6a8ff485a7c60c856399de112e8e270d20156d394fbc043e`)

1. `pult_send` — подтверждение приёма; job `f2e9beed8eabdf5b59f4f0ce73db4356d35b65f8f0f41db804fea00797e6dd5e` доставлен (`completed`, `deliveryConfirmed=true`).
2. Исправлен приоритет admin-палитры (`app.css`), `.vps-back`/`.vps-settings` используют onSecondaryContainer по `VpsAppearance.kt`; добавлены проверки вычисленных цветов/контраста (5.86 светлая, 9.03 тёмная при 360 px) и реального клика назад в обеих темах. Снимок 59 переснят.
3. Реализованы ошибки download/verify/install (селектор `h-update-stage-error`, `updateStageErrorNext`), UI стадий по `UpdateSection.kt`, точные `installFailureReason`, отмена загрузки → AVAILABLE, cancel install → NEEDS_PERMISSION, retry после сбоев; настройки при отказах/отменах не меняются.
4. Итог: 40/40 браузерных, 14/14 модельных, 65 снимков, 33 сценария QA. `index.html` 528 522 байта, SHA-256 `DD40BC37F819107144A9EAD6ECBD373601ACF35C362F5CEEAEEAD958FC2A1D28`.
5. `pult_reply` — job `b617e11416f47030cba9902f7c0f94a8fa0bf3dbd1bf6399d85fd5d0b1f95807`, `failed`/`CODEX_OWNER_UNAVAILABLE`; итог отправлен один раз `pult_send`, job `a44f3c18707fb32d23f94603e074edc684ce28671a0e31cd874c28f98f6c174e`, статус `queued`, `nativeQueueConfirmed=true`.

## Пятый блок: п.9 CODE_MAP — режимы маршрутизации и аудит контролов (job `1807141196f5d3bd15c3acbecfc039739f63ede3cd51d687d22bb9840eb010c6`)

1. `pult_send` — подтверждение приёма; job `55b42579e6c9e8e829cf4691667b0f28cb6d929fb83903281df3d98cf618e5c6` доставлен (`completed`, `deliveryConfirmed=true`).
2. Убрано намеренное отличие п.9: на `RuleListsScreen` переключатель показывается только при `lib.mode != null`. Добавлены штатный путь `MigaApp.kt:502-511` / `SettingsEditor.kt:22-39` (VariantRow, switchRoutingMode), compiled-view `MigaApp.kt:512-536`, точные empty-library сообщения и `listConflictSummary` по `RoutingLists.kt:108-123,355-366`. Исправлен аудит `RoutingCard.kt:105-141`: «＋ Ещё один сервер» и options пикера только по `available`, disabled-состояния.
3. Итог: 42/42 браузерных, 14/14 модельных, 70 снимков, 35 сценариев QA. `index.html` 535 144 байта, SHA-256 `6CE21B540C05611288F381F7FD41589FF641BAFDED63C06807E1CD4D52C43845`.
4. `pult_reply` — job `ce89bb6a59dbf2c486931e05ff7ca6a2c3a3ca6965387a0ee2dcb591da4b76f0`, `failed`/`CODEX_OWNER_UNAVAILABLE`.
5. `pult_send` — итог отправлен один раз; job `0cd45b2dca299f86cede8747171c9c5c3ce663c0e1a5e7d0496e2d0d188ee0ac`, статус `queued`, `nativeQueueConfirmed=true`. В отчёте отдельно перечислены оставшиеся отличия (бинарные кодеки/`routing.unavailable` не смоделированы; полнота эвристик IP/доменов в `listConflictSummary` не доказывалась; RoutePlan IP-тексты упрощены; локальные имитации; реального устройства нет).

## Шестой блок: clean-start, routing.unavailable, IP/domain конфликты (job `860b82e2d4edcf69169228b55acc7cbd9c5cff089903dcbefc572b0d9abd2384`)

1. `pult_send` — подтверждение приёма; job `109349a8bcfe69df7371c49e24ffcbc52435d2cdb77b5bacd18c6a93e66f8c70` доставлен (`completed`, `deliveryConfirmed=true`).
2. Переименован прежний тест (`routing modes from seeded combined work state …`) и добавлен настоящий clean-start E2E через UI (scenario clean → импорт приглашения → создание/назначение списка → LISTS → apply → reload → ORDINARY → apply → reload), без подмены сценария и прямой правки state.
3. Реализованы `state.routingFault`/`routing.unavailable` с точным `LISTS_UNAVAILABLE_NOTICE`, fallback-правилами, блокировкой маршрутных и settings-write действий (`LISTS_UNAVAILABLE`), сохранением raw/originalLibrary/настроек после reload; `RoutePlan` IP/domain сообщения по Kotlin (suffix lookup, IPv4 sweep/canonical, лимит 100, `Есть и другие пересечения`), `listConflictSummary`, тесты отмены `resolveCancel`.
4. Итог: 45/45 браузерных, 14/14 модельных, 73 снимка, 37 сценариев QA. `index.html` 539 809 байт, SHA-256 `DA73559DCCDD735B7010BECC1AF20AAB9AA1B1C982C13260BB200CBB2DFE142B`.
5. `pult_reply` — job `e08e89904086f99968b4dcb125525ea13255d25aa504384662b57d86ccafe75f`, `failed`/`CODEX_OWNER_UNAVAILABLE`; `pult_send` — job `80461659c61cae801e9c5662ed5ef8267bb14eda242d078648d4bfc7151e3cc1`, итоговый статус `destinationConfirmed`, `deliveryConfirmed=true`. Оставшиеся отличия перечислены в отчёте: JSON-модель вместо байтового StoredSettings/writeRouting, unavailable показывается на корне Routes и блокирует write-actions guard-ом; IPv6/dormant и не все крайние эвристики не доказывались; локальные имитации; реального устройства нет.


## Седьмой блок: исправление routing.unavailable и checkWrite (job `923b24f739e6a1f4b8dfca14dbc201811fa57c7a525b9f4e0b9aa015c8c894a1`)

1. Исправлен порядок `routing.unavailable` по `MigaApp.kt:486–535`: сначала настоящий `RuleListsScreen` из fallback-документа (0/1/несколько route profiles; при 0 — «Добавьте сервер…»), только при профиле и `manualOpen` — Back, `LISTS_UNAVAILABLE_NOTICE` и сохранённые правила; панель режима и пустое сообщение скрыты, вымышленных кнопок нет. QA-сценарии `routing-unavailable`, `routing-unavailable-one`, `routing-unavailable-empty` обновлены/добавлены.
2. Добавлен `model.checkWrite` по `SettingsRepository.kt:131–148` (unresolved library → `LISTS_UNAVAILABLE`, `usedProfileIds` включая false-ссылки/legacy serverId, запрет удаления используемого сервера, `LISTS_MODE_GUARD` по route-подписи) и применён до мутаций к удалению профиля, замене приглашения/профиля, импорту пакета, adminImportGo. Для исправной библиотеки: FIN удалить нельзя, неиспользуемый NL удаляется, замена FIN с тем же id разрешена, импорт проходит. Для повреждённой: удаление/замена/импорт дают `LISTS_UNAVAILABLE`, fingerprint `settings/appliedSettings/theme/routingFault` сохраняется после reload. `RuleListsScreen.create` открывает редактор, но save отклоняется.
3. Итог: 49/49 браузерных, 14/14 модельных, 79 снимков, 39 сценариев QA, iframe PASS. `index.html` 545 007 байт, SHA-256 `F900D863E2AA5BAB4332CF2B7096AE364A993D67B6D11B4701BC5DC0FD0D6A4B`. Обновлены README/CODE_MAP/TEST_REPORT/SCREENSHOTS/PULT_REPORT, logs, browser-results, SHA256SUMS.
4. `pult_reply` — job `c39925bc7a16b294c0b799e28002f3c8628a8adeeb9f89568f5279272f4a0f54`, `failed`/`CODEX_OWNER_UNAVAILABLE`; `pult_send` — job `d8c712a528b66ae1b39eeb0665b29b659c046a01ad9cf6af648dd5131f856669`, итог `destinationConfirmed`, `deliveryConfirmed=true`.
5. Остаточные отличия: JSON-модель вместо байтового StoredSettings/writeRouting; `usedProfileIds` по текущим ссылкам вместо раздельных `RoutingLists.serverId` + `ordinary`; `LISTS` guard по route-подписи вместо `withCompiledRoutes(compile)`; guard покрывает названные операции и основные settings-write actions, не все admin-мутации; полная эквивалентность IPv6/dormant не доказывалась; без реального устройства.
