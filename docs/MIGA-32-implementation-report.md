# MIGA-32 — отчёт разработки (незавершённый объём)

**Ветка:** `deepseek/miga-32-immediate-save`
**База:** `a798eaf380bdcc0e55e0cd79db9e68289099a0fa` (`origin/master`, 1.4.12-qa)
**Основной коммит реализации:** `6a10a24f1911074d9f8d01bef65f729b350c618c` (изменения кода/тестов/отчёта); кандидат ветки и его полный SHA — в финальном сообщении и `git rev-parse HEAD`.
**Изолированный worktree:** `D:\miga-dev\.miga32-dev\worktree` (основной checkout не изменялся)
**Статус:** частичная реализация; **не** полная MIGA-32. Не считать готовой к приёмке и не сливать в master.

**Доработка после ревью round1 (в работе):** исправлено сравнение `sameAppliedNetwork` для `activeProfileId`, `dnsProfileId`, `captureMode` (Android); `DiscardNetworkDraft` очищает устаревший `ApplyPreparedError` (Windows). Попытка починить PFX-тест через `EphemeralKeySet`/`MachineKeySet` не удалась (SslStream: «platform does not support ephemeral keys» / «Отказано в доступе»), тест возвращён к исходному импорту; полный Windows ClientUi по-прежнему BLOCKED средой. Остальные 12+ блокеров ревью НЕ закрыты; ветка всё ещё не готова к повторному ревью.

**Блок A (начат, не завершён):** добавлен чистый Windows `NetworkInvariants` (Reasons: BASE/PRIMARY/RULE/MANUAL/desiredEnabled; Validate: primary/full inactive/missing, rule/list on inactive server, full without primary), вызов validator перед Apply; Windows запрет отключения primary/rule-used сервера через `CheckDisable` с конкретным сообщением. Android `setServerEnabled(false)` запрещает отключение основного/rule-used сервера, `snapshot` fail-closed отклоняет legacy-правила на неактивном сервере. Автоактивация правила на выключенном сервере и ручной veto ещё не реализованы; попытка запретить `editRules(add)` сломала существующий UserPackageTest и откатана. Это только базовый срез: полноценные `ActivationFacts`/`DraftJournal`/`PendingProjection`, ручной veto и сворачивание auto-активации в UI, полный набор AC-F1–AC-F6 и остальные пункты B–F ещё не реализованы.

**Дополнение владельца по UI (сохранено):** в Windows под кнопкой «Применить изменения» — компактный список изменений не более 2–3 строк (ItemsControl `MaxHeight=48`, `ClipToBounds`, `NoWrap`+`CharacterEllipsis`), полный текст — по наведению и фокусу (`ToolTip`/`AutomationProperties.HelpText` = `PendingSummaryText`). Android-эквивалент (краткая сводка 2–3 строки + полный список в шторке «Что ожидает применения») пока НЕ реализован; это остаётся в списке C/F.

**Следующий срез (не полный B/C):** Windows `NetworkEditorPlan.Describe` использует исходные имена профилей (не IP), удаление показывает и disabled/hidden/requiresInvitation-профили; `NetworkView` исключает RuleList.Source/RemoteId/Version. Добавлен немедленный CAS rename имени списка (`RenameRuleListImmediatelyAsync`) с отдельным именным путём в `RoutingEditor.Lists.Store`; состав по-прежнему остаётся сетевым draft. Android `LocalDeleteDialog` больше не обещает «при применении» для neutral-удаления (тексты разделены для disconnect/hide/neutral). Windows build PASS, `--miga32` PASS (`win-miga32-describe-list.log`). Полный `AppliedLag`/network_digest, neutral fail-closed, Android RemovalPlan/rotation/UDP/шторка и остальные пункты всё ещё НЕ реализованы.

**AppliedNetwork cache (Windows):** добавлен schema-совместимый локальный кэш `config.json.applied-network.json` (нормализованная сетевая проекция, не draft; при отсутствии — старый fallback `ReconnectRequired/_exchangeNeedsReload`). Успешный Apply/Start-путь сохраняет его, save-on-close — НЕ обновляет. `HasAppliedLag` сравнивает его с `_effectiveConfig` через `NetworkEditorPlan.NetworkEquals`, `PendingChanges` при lag использует `NetworkEditorPlan.Describe(_appliedNetwork, _effectiveConfig)` + `AsAppliedLag`; `ApplyConfigurationCommand` доступен для «Применить сохранённое». Тест `CheckAppliedNetworkCacheAsync` PASS: Apply MSS 1300 → save-on-close MSS 1320 → reopen показывает HasAppliedLag, pending «TCP MSS» с Source PersistedNotApplied, Apply saved → lag исчезает (`win-miga32-appliedlag.log`). Это НЕ C++ receipt `network_digest`; сервисный путь и старые установки без кэша используют fallback, полная сервисная совместимость ещё требует проверки.

**Neutral removal fail-closed (частично):** Windows `IsNeutralRemoval` теперь блокирует Neutral при известном `_appliedNetwork`, отличающемся от Persisted; при `_pendingPackageRouting`, `_pendingInvitations`, `RoutingState.Enabled`, непустых `RuleLists`, применённых redirect/list-binding, Hidden/Invitation/full/draft-ссылках и отличающемся draft-профиле. `--miga32` PASS (`win-miga32-neutral-tight.log`). НЕ сделаны: единый публичный `AnalyzeRemoveProfile/RemovalPlan`, различение CAS/IO ошибки от Affected с «Повторить», тесты hidden/list/unknown applied/CAS/IO; Android RemovalPlan/rotation/UDP/pending UI не изменялись в этом ходе.

**Android apply state в VM (частично):** `MigaViewModel` получил `applying`/`applyError` как `StateFlow`, `performApply` держит их вокруг `applyEdits` и публикует ошибку; `change()` отклоняет новые правки во время Applying; `MainActivity.applySettings` делегирует в `performApply`, Compose читает VM-потоки (состояние переживает поворот Activity, но не process death). `compileDebugKotlin` PASS (`android-apply-state-vm.log`, с `-x verifyProtocolV2Libraries`). НЕ сделаны: полный VM guard для rename/delete/immediate-путей, Rotation/Compose тесты, Android RemovalPlan/dialog dependencies, UDP warmup, pending-шторка/discard/TalkBack.

**Android UDP warmup draft/Apply (начат):** добавлен in-memory draft `udpWarmupDraft` в ProtocolV2Transport (`udpWarmupDraftConfig`, `stageUdpWarmupConfig`, `hasUdpWarmupDraft`, `commitUdpWarmupConfig`, `discardUdpWarmupDraft`); VpnJournal при подтверждении только stage-ит draft, не пишет prefs; MigaViewModel учитывает draft в `mutableDirty`, применяет его в `applyEdits` после успешной записи сети и откатывает в `discardChanges`. При only-warmup `updateVpn` получает неизменный SavedSettings (сравнение без имён) → перезапуска нет; новое значение читается транспортом из prefs при следующем создании. `compileDebugKotlin` PASS (`android-udp-warmup-draft.log`, с -x). НЕ сделаны: явный `PendingChange Kind=UdpWarmup` в UI/шторке, тест prefs до/после/переоткрытия, runtime-проверка отсутствия перезапуска/Session generation, persistence draft за process death. Android RemovalPlan и pending UI по-прежнему НЕ реализованы.

**Android RemovalPlan pure (начат):** добавлен `RemovalPlan.kt` (`AndroidRemovalPlan`, `analyzeRemoveProfile`), fail-closed при `applied == null`/`liveUsesProfile`, учитывает draft и applied: full/active/primary/dns, assignments, ipv4/domain rules, library.assignments, enabled; возвращает `isNeutral`, конкретные `dependencies`, `adminOnly`. JVM-тест в MIGA32Test PASS (`android-removalplan-test.log`, 3m13s, с -x verifyProtocolV2Libraries). НЕ интегрирован в MigaViewModel.deleteConnection/ConfirmProfileRemoval UI и LocalDeleteDialog зависит всё ещё от старых administers/usesProfile; fail-closed AppliedNetwork в VM пока не передаётся.

**Android RemovalPlan integration (следующий слой):** `deleteConnection` теперь вызывает `analyzeRemoveProfile` с `editor.read()` draft, `VpnState.applied.value` и `MigaVpnService.current?.usesProfile(id)`, admin-флагом; Neutral (только при подтверждённом applied) идёт немедленной веткой (admin-only скрытие / обычное удаление через persistent), Affected остаётся draft-веткой. Добавлен `removalPlan(id)` для UI; `ConfirmProfileRemoval` строит план и передаёт `!isNeutral`, `adminOnly` и конкретные `dependencies` в `LocalDeleteDialog`, который показывает перечень зависимостей перед affected-удалением. `compileDebugKotlin` PASS (`android-removal-integration.log`, с -x). НЕ сделаны: CAS/IO retry UI, автоматическое обновление плана после подтверждения, тесты VM/dialog, pending-шторка/discard, UDP тесты/rotation; Windows RemovalPlan/info-UI/координатор/AccessPlan по-прежнему открыты.

**Android pending sheet/discard (добавлено):** `PendingSummary.kt` строит человекочитаемый список из редактора + UdpWarmup; `MigaViewModel.pendingChanges` StateFlow обновляется в publish. В MigaApp добавлены доступные TextButton «Что ожидает применения · N» (туннель и нижняя панель, `liveRegion=Polite`, contentDescription), AlertDialog со списком, строкой сохранённых-неприменённых, кнопкой «Отменить изменения» → `model.discardChanges()`; после отмены snackbar «Несохранённые изменения отменены» при hasAppliedLag, иначе «Изменения отменены». `compileDebugKotlin` PASS (`android-pending-ui.log`), MIGA32Test PASS (`android-pending-ui-test.log`, 2m54s, с -x): добавлен тест pendingSummary UdpWarmup/protocol. НЕ сделаны: Compose/TalkBack прогон, тест реального нажатия/discard UI, полный applied-lag состав в pending-списке (сейчас сохранённый lag отдельной строкой), UDP prefs/runtime/no-restart тесты, rotation VM тест.

**Windows ApplyIssue (начат):** `Models/ApplyIssue.cs` (Kind/HasDraft/HasAppliedLag/CanRetry/CanDiscard/CanApplyPersisted) + `MainViewModel.ApplyIssue` и `ApplyActionLabel` теперь выводятся из структуры, а не только из строки; `--miga32` PASS (`win-miga32-applyissue.log`). Пока это вычисляемая модель без разделения Kind Validation/SaveFailed/ServiceRejected в местах throw и без новых UI-действий; полный Windows RemovalPlan/CAS-retry, info/Popup/Escape/HelpText/reconnect, координатор/expected-document CAS, AccessPlan/durable не начаты.

**Windows neutral CAS/IO retry (частично):** исчерпание CAS в `RemoveNeutralProfileAsync` теперь бросает IOException (а не возвращает false, что раньше превращало ошибку в Affected); `MainWindow.RemoveVpnProfileAsync` обёрнут в цикл с понятным сообщением и вопросом «Повторить удаление?» при IOException/InvalidDataException/UnauthorizedAccessException/JsonException. `--miga32` PASS (`win-miga32-removal-retry.log`). НЕ сделаны: отдельный публичный `RemovalPlan/Affect` enum, автоматический повтор ограниченно внутри VM без UI-вопроса, тесты hidden/list/unknownApplied/CAS/IO; info-UI/координатор/AccessPlan не начаты.

**Windows pending info button (частично):** в боковой панели добавлена focusable `PendingInfoButton` с `AutomationProperties.Name/HelpText` и ToolTip полного `PendingSummaryText`, обработчик `ShowPendingDetails_Click` показывает полный список через `_dialogService.ShowInfo`; под ней ItemsControl остаётся max 3 строки с tooltip. `--miga32` PASS (`win-miga32-pending-info.log`). НЕ сделан кастомный Popup с закрытием Escape/focus-close, reconnect-указатель и source Draft/Saved в UI; ApplyIssue/координатор/AccessPlan не продвинуты.

**AccessPlan (только типы, НЕ интегрировано):** добавлен `Models/AccessPlan.cs`: `AccessGrant` (TargetProfileId/CredentialRef/OperationId/Invitation/AdminBinding), `NetworkDelta` (Primary/Activity/Rules/Dns/Protocol/Ports + PendingLabels), `PendingNetworkDelta`, `AccessPlan`, `AccessJournalEntry`/`AccessJournal` с атомарной JSON-записью по operationId и поиском для восстановления. Windows build PASS. `_pendingInvitations`/`_pendingPortUpdates` по-прежнему в памяти и в сетевом pending, durable import доступа и отделение сети НЕ выполнены, D1/D6 тесты не добавлены; это заготовка контракта, не закрытие BLOCKER.

Архитектура: `EC139B96E492B9735A33CA4298BB51F4BA13C0CC403D034ADA3A06B96BE966E6`.
Макет v4: `index.html` SHA-256 `6145075274E1439D41854A31B7DB13D438C8BAB75BAFD40C16B38815A195EEA1` (прочитан; использовались тексты и принципы «одна Apply», человеческие подписи, отсутствие постоянного «Применять нечего»).

## Что реально реализовано

### Windows (`MIGA Agent`)

- Добавлен чистый `Models/NetworkEditorPlan.cs`: сетевая проекция без имён профилей/списков, журнала, источника пакетов и local-admin метаданных; человекочитаемые `PendingChange` без секретов.
- `HasUnsavedNetworkDraft` считается по сетевой проекции, а не по полному сравнению конфигурации; `NeedsCloseConfirmation` = только сетевой черновик. `HasAppliedLag` отражает сохранённое-неприменённое (`ReconnectRequired || _exchangeNeedsReload`). `HasPendingVpnChanges` объединяет draft и lag; `WindowTitle` и видимость Apply используют его.
- Переименование VPN-профиля из «Моих серверов» и контекстного меню: немедленная CAS-запись только `connection_name` в свежий Persisted-снимок (без `CaptureClientConfig`, без reload/restart); ввод не теряется при ошибке (диалог открывается повторно с прежним значением); отмена ничего не пишет. Имя исключено из `ServerTabViewModel.ConfigProperties` и `IsDirty`.
- Уровень журнала: немедленная CAS-запись в свежий Persisted-снимок, вне сетевого pending, без reload; при ошибке значение возвращается. Тест может дождаться `LogLevelSaveTask`.
- Тема из импорта: сохраняется сразу через existing preference store (`SaveThemeImmediately`), не хранится в pending и не откатывается отменой сети.
- Удаление неиспользуемого VPN-профиля (Windows): обязательное подтверждение для всех путей; для Neutral при выключенных/неиспользуемых, `Enabled=false`, без ссылок в primary/full/rules/draft и без pending на тот же профиль — немедленная CAS-запись удаления (admin-linked — admin-preserving скрытие) без Apply/reload/VPS/admin; чужие сетевые черновики сохраняются; Discard их откатывает, но не возвращает удалённый Neutral-профиль. Для влияющих случаев используется D-путь.
- Боковая панель Windows: один блок `Apply` + список pending + `Отменить изменения` (только при draft), кнопка Apply скрывается при отсутствии pending; дублирующий блок на экране «Туннель» удалён. Добавлена команда `DiscardChangesCommand`, откатывающая только сетевой черновик.
- Устаревшие ожидания тестов на журнал/имя/AppliedLag обновлены под MIGA-32. Добавлен изолированный запуск `--miga32` и тесты `MIGA32Tests.cs`.

### Android (`miga_android`, Kotlin/Compose)

- `SettingsEditor.networkChanged` — сетевой draft без имени профиля и темы; UI-гейт `mutableDirty` и `applyEdits` переведены на него. `hasChanges` оставлен как legacy-полный diff только для старых editor-тестов.
- `SettingsRepository.renameProfile` больше не требует отключения VPN: это metadata-путь. `MigaViewModel.renameProfile` немедленно пишет через `persistent`, затем синхронизирует `saved/edited` (`renameSavedProfile`) и публикует draft без потери сетевых правок. Отмена сети сохраняет имя.
- `setProtocolLimit` перенесён из немедленной записи в сетевой draft; скрытые admin-сессии больше не отключаются в этом обработчике. Применение/откат — через общий Apply.
- `applyPackage`: тема импорта сохраняется сразу (`savedStore.writeTheme`), затем входит в `saved/edited`; отмена сети её не откатывает.
- Тема/имя больше не включают кнопку Apply и запрос выхода (`dirty` = networkChanged).
- Inline-переименование в `ServerDetails` больше не пишет на каждый символ: поле меняет только локальное состояние, запись — по явной кнопке «Сохранить имя», с ошибкой/ожиданием. Диалог списка продолжает сохранять только по подтверждению.
- Удаление неиспользуемого выключенного профиля без ссылок: немедленная DataStore-транзакция через persistent-репозиторий, с admin-preserving веткой (скрытие только VPN-проекции), без Apply/перезапуска; остальные draft-правки сохраняются. Влияющие случаи остаются в draft.
- Добавлен `ApplyActionState.kt`: единая state-machine подписи/статуса/enabled для `Hidden`, `Применить изменения`, `Применить сохранённое`, `Применяем…`, `Повторить`; видимый label и semantics (`contentDescription`, `stateDescription`, liveRegion) в нижней панели/туннеле читают одно состояние. Сравнение applied-lag игнорирует имена, учитывает протокол/маршруты.
- Добавлены JVM-тесты `MIGA32Test.kt`.

## Что НЕ реализовано / остаётся FAIL или BLOCKED

Это существенная часть утверждённого объёма; ветка не является законченной реализацией MIGA-32:

1. **Нет полного `AccessPlan`/`NetworkDelta`/`PendingNetworkDelta` и durable-импорта доступов.** Импорт/выдача приглашений, pendingSecrets, порты и VPS-операции не разделены на немедленную durable-фиксацию доступа + сетевой draft. Существующая семантика сохранена; тесты MIGA-32 D1/D6 и приглашений не закрыты.
2. **Нет типизированного `DraftJournal`/`PendingProjection`** как в §3.10–3.11. Pending на Windows вычисляется сравнением проекций (это устраняет имя и дубли метаданных, но не маскирует все сценарии auto-activation/удаления). Автоматическая активация по `PRIMARY`/`RULE`/`MANUAL`/`BASE`, ручной veto, сворачивание после последнего правила и валидатор `ValidateNetworkState` в production-код не внесены.
3. **Нет `ValidateNetworkState` fail-closed** для primary-inactive, rule-inactive, delete-primary и legacy-нарушений; R2-проверка правил при отключении сервера не сделана. `snapshot` Android не изменён для правил на неактивный профиль.
4. **Нет полной блокировки всех config-контролов на время долгого Apply** через VM/координатор (`ApplyState`), нет теста внешних/фоновых гонок. На Windows существующая защита `_applyingConfiguration/CanInteract` частично используется, но не покрывает все заявленные пути; Android использует `applying` в UI, но не единый VM guard.
5. **Нет `ApplyIssue`** с отдельными действиями Draft vs PersistedNotApplied и точными текстами частичной отмены («Несохранённые изменения отменены»); на Windows есть команда discard, но уведомление/структурированное состояние не реализовано. Android `applyError` остаётся строкой Activity; `ApplyActionState` использует его эвристически.
6. **AppliedLag неполный:** Windows использует `ReconnectRequired/_exchangeNeedsReload`; сетевой digest `network_digest` в receipt службы C++ не реализован, поэтому сохранённые-неприменённые изменения, не меняющие routing_mode, могут не отображаться. Android applied-lag сравнивает сохранённый снимок с `VpnState.applied` эвристически, без подтверждённого сетевого digest.
7. **UDP warmup Android не перенесён в draft/Apply:** `VpnJournal/ProtocolV2Transport` по-прежнему пишут prefs немедленно; тест A33/AND-02 не закрыт.
8. **Имена списков при немедленном сохранении** не реализованы; состав списков/routing library остаётся draft, но отдельного немедленного rename имени списка нет.
9. **Полный список pending на Android** (шторка «Что ожидает применения» с составом, счётчиком, >48dp, live-region и TalkBack) отсутствует; добавлена только state-machine кнопки/статуса и семантика. На Windows показан простой текстовый ItemsControl без info-кнопки/tooltip/focus-popup из макета.
10. **VPS/сайт/порты/SSH/тема-из-импорта e2e и регрессия D2–D7, E1–E6, AC-F1–AC-F6** не покрыты production-тестами в этом объёме. Существующие серверные пути не переработаны; часть старых тестов может требовать обновления/перепроверки.
11. **Проверка установки/MSI/APK/устройства/живого VPN/VPS не выполнялась.** Новый MSI/APK не собран и не подписан; Android instrumentation/AVD не запускались. П.6 — DEFERRED по решению владельца, не блокер.

## Выполненные проверки (фактические)

| Проверка | Команда/лог | Результат |
|---|---|---|
| Windows ClientUi, новые тесты MIGA-32 | `dotnet run --project "MIGA Agent\tests\ClientUi\ClientUiTests.csproj" -c Release -- --miga32` → `D:\miga-dev\.miga32-dev\evidence\win-miga32-final.log` | **PASS** (exit 0): проекция сети, немедленные имя/журнал/тема, Neutral-удаление, Discard без возврата профиля, draft isolation, reopen |
| Windows существующие pending-edits | `... -- --pending-edits` → `evidence\win-pending-edits.log` | **PASS** (exit 0) после обновления ожиданий журнала/имени/AppliedLag |
| Windows полный ClientUi | `dotnet run ... -c Release` (без аргументов) → `evidence\win-clientui-full-round1..7.log` | **FAIL/BLOCKED среды**: промежуточные прогоны выявили устаревшие ожидания (имя/журнал, всегда видимая Apply, Discard, подтверждение удаления); они обновлены. В round6/7 прошли все группы до `AdministrationTransportTests` (включая Routing edits, Pending changes, Profile removal, VPS SSH, Unified Servers, Quick VPS, UDP, Removal receipt), затем хост остановил прогон: `ImportPfx` — `CryptographicException: Отказано в доступе`; попытка `EphemeralKeySet` дала «platform does not support ephemeral keys» (SslStream), `MachineKeySet` — снова «Отказано в доступе». Не assertion продукта; полного PASS нет. |
| Windows `--profile-removal` | `evidence\win-profile-removal.log` | **PASS** (exit 0): `Profile removal: stable row routing, exact VPS identity, mixed roles, cancellation and split/full scope passed` |
| Android компиляция Kotlin | `gradlew ... :app:compileDebugKotlin -PmigaServerAssets=D:\miga-dev\Build\MIGA-22\assets -x :app:verifyProtocolV2Libraries` → `evidence\android-compile-round1.log` | **PASS** (BUILD SUCCESSFUL) с обходом проверки stamp нативных библиотек |
| Android unit tests | `gradlew ... :app:testDebugUnitTest ... -x :app:verifyProtocolV2Libraries` → `evidence\android-unit-all-round2.log` | **PASS** (BUILD SUCCESSFUL за 3m03s, exit 0): весь JVM-набор, включая новые `MIGA32Test` |
| Android MIGA32Test после доработки `sameAppliedNetwork` | `:app:testDebugUnitTest --tests org.miga.android.MIGA32Test ... -x verifyProtocolV2Libraries` → `evidence\android-miga32-test.log` | **PASS** повторного прогона (BUILD SUCCESSFUL 2m48s, exit 0); до этого был 1 FAIL из-за неверного тест-ожидания `activeProfileId` |
| Android после блока A | `evidence\android-miga32-invariants.log` (MIGA32Test) | PASS после исправления return type; добавлены тесты запрета выключения rule/full-сервера и legacy snapshot |
| Android полный JVM | `evidence\android-unit-all-round3.log` | 570 tests, 1 FAIL: старый `UserPackageTest` выключал full-primary; после правки теста (сначала `setFullMode(false)`) точечный `UserPackageTest` PASS (`android-userpackage-recheck.log`, 3m11s). Полный набор после этой правки не перезапускался. |

**Примечание по Android-сборке:** `verifyProtocolV2Libraries` падает (`Stale v2 library for arm64-v8a`) на скопированных из `D:\miga-dev\Build\android\jni` артефактах. Для unit-тестов проверка stamp исключалась ключом `-x`; это локальный обход, **не PASS** полной сборки APK. `generateServerAssets` использует переданный `-PmigaServerAssets` из base-артефактов MIGA-22; новый APK не выпускался.

## Команды воспроизведения

```powershell
# Windows
$env:TMP='D:\miga-dev\.miga32-dev\tmp'; $env:TEMP=$env:TMP
dotnet run --project 'D:\miga-dev\.miga32-dev\worktree\MIGA Agent\tests\ClientUi\ClientUiTests.csproj' -c Release -- --miga32
dotnet run --project 'D:\miga-dev\.miga32-dev\worktree\MIGA Agent\tests\ClientUi\ClientUiTests.csproj' -c Release -- --pending-edits

# Android (JDK25 + Android SDK)
$env:JAVA_HOME='C:\Users\buglo\.jdks\liberica-25.0.5.0.3-full'
$env:ANDROID_HOME='C:\Users\buglo\AppData\Local\Android\Sdk'
& 'D:\miga-dev\.miga32-dev\worktree\miga_android\gradlew.bat' -p 'D:\miga-dev\.miga32-dev\worktree\miga_android' `
  :app:testDebugUnitTest '-PmigaServerAssets=D:\miga-dev\Build\MIGA-22\assets' `
  -x :app:verifyProtocolV2Libraries --no-daemon --console=plain
```

## Handoff

- Ветка запушена в `origin` без merge в master; SHA кандидата — в финальном сообщении и `git log -1`.
- Для продолжения нужно реализовать пункты 1–10 выше, добавить Compose/UI/instrumentation проверки и провести приёмочный прогон на выделенном стенде. Ни один production-сценарий из §5 (D/E/AC-F) не отмечен PASS, кроме локально покрытых unit-сценариев, перечисленных в таблице.
- Секреты/реальные данные не вносились; тесты используют синтетические адреса и `testInvitation()`.

## Доработка a2 (18.12.2026): durable AccessPlan на Windows

**Сделано в этой попытке (поверх `ebaec708…`):**

- `ViewModels/MainViewModel.AccessPlan.cs` — интеграция `AccessPlan`/`AccessJournal` в реальные пути импорта Windows:
  - подтверждение пакета/приглашения (`StageExchangeAsync` с `preview.Access`) → `CommitExchangeAccessAsync`: `IClientProfileAccess.ImportNewAsync` вызывается сразу после подтверждения и получает известные `credentialRef` (идемпотентный импорт по identity), затем CAS-запись persisted-ссылки профиля (`ProfileId`/`CredentialId`, `RequiresInvitation=false`);
  - `AccessJournal` (JSON-lite WAL рядом с config: `operationId`, fingerprint, clientId, targetProfileId, credentialRef, state; **без приглашения/секретов**) — `Prepared → SecretStored → AccessStored → Completed`; `RecoverAccessJournalAsync` на старте закрывает уже записанные операции и освобождает неиспользованный credential прерванной операции; статус enum сериализуется строками;
  - durable-строка **нового** профиля network-neutral: `Enabled=false`, без правил/binding/primary; импорт доступа сам по себе не включает VPN. Реальный сетевой diff (primary/полный режим/правила/адрес/порты/протокол) остаётся в DraftNetwork;
  - `NormalizeNeutralAccessDraft`: если единственное сетевое следствие импорта — включение профиля, не выбранного основным и не используемого правилами (проверяется `NetworkEditorPlan.Describe` + `NetworkInvariants.Validate`), профиль остаётся выключенным (как в макете «новый сервер сохраняется сразу и не активен»); при PRIMARY/RULE активация остаётся в черновике;
  - `RebaseMetadataFromPersisted`: параллельные rename/log/имя списка не откатываются устаревшим снимком preview;
  - `StageInvitationForTabDurablyAsync` — «Добавить/Изменить приглашение» в карточке сервера: credential + ссылка профиля сразу durable; адрес/порты/протокол/активность остаются draft; при замене credential старый освобождается после успеха;
  - `ApplyControlPortUpdateAccessAsync` (из `StageControlPortUpdateAsync`) — подписанный offline-пакет портов сразу пишется в credential службы; диапазон портов в config остаётся сетевым черновиком → pending «Порты VPN: X→Y»; Apply больше не повторяет обновление credential;
  - `CommitPreparedConfigurationAsync` больше не импортирует доступ (`PrepareEditedAccessAsync` удалён); при успешном Apply очищаются только `_pendingPortUpdates`/`_pendingInvitations`;
  - тексты: `ServerTabViewModel.SetInvitationForEditing`, `AdminPanel.Cards`, `ManagedServerViewModel.QuickDevice`, `PackageExchangeWindow` — «доступ сохранён сразу; изменения работы VPN ожидают применения» вместо «нажмите Применить, чтобы сохранить доступ»;
  - `MainWindow.RemoveVpnProfileAsync`: ошибка чтения админ-списка снова даёт отдельное сообщение «Не удалось прочитать список администрируемых серверов…» (регрессия от 13ad300), ошибки удаления/записи — «Повторить»;
  - `NetworkInvariants.Validate`: правила скрытого admin-only профиля (`HiddenFromRoutes`) не считаются активным использованием — скрытие профиля с сохранёнными admin-правилами снова применимо;
  - тестовый harness: CLI `--user-package`; `StagePortUpdate` delegate стал async.
- **Тесты `MIGA32Tests` (в `--miga32`):** `CheckDurableInvitationAsync` (D1-neutral: импорт приглашения → durable строка доступа, нет Apply/«изменено»/close prompt, journal Completed без секрета; reopen без повторного импорта; повтор того же приглашения идемпотентен, ImportCount==1; импорт при существующем сетевом draft оставляет только TCP MSS pending; Discard не откатывает доступ; ошибка импорта → ничего не записано, повтор успешен) и `CheckDurablePortUpdateAsync` (D6: credential обновлён сразу, config-порты только в draft + pending «Порты VPN», Apply применяет без повторного обновления credential, reopen сохраняет, Discard откатывает только config-порты). `--miga32` PASS.
- **Адаптированы устаревшие ожидания** существующих тестов под новую семантику (ImportCount/revision до Apply, durable доступ при neutral existingProfile, failed reload сохраняет durable доступ, applied-lag после online-портов, AfterReload fake, одиночные `.Single()` по серверам): `UserPackageTests`, `PendingOptionTests`, `QuickVpsTests`, `RoutingEditTests` (частично).

**Фактические прогоны a2 (логи в `D:\miga-dev\.miga32-dev\evidence\`):**

| Набор | Лог | Результат |
|---|---|---|
| `--miga32` | `win-a2--miga32.log`, `win-miga32-access-tests.log` | **PASS** |
| `--user-package` (новый CLI) | `win-a2--user-package.log` | **PASS** |
| `--pending-edits` | `win-a2--pending-edits.log` | **PASS** |
| `--profile-removal` | `win-a2--profile-removal.log` | **PASS** |
| `--configuration-policy` | `win-a2--configuration-policy.log` | **PASS** (один прогон упал на transient cleanup temp ~RF…TMP; повтор PASS) |
| `--unified-servers` | `win-a2--unified-servers.log` | **PASS** |
| `--miga-file-activation` | `win-a2--miga-file-activation.log` | **PASS** |
| `--quick-vps` | `win-a2--quick-vps.log` | **FAIL** после исправления reissue: `close could not apply route hiding disabled` — legacy-фикстура с правилом на выключенном сервере теперь отклоняется `NetworkInvariants.Validate` перед Apply; нужно решение/следующий проход |
| `--routing-editor` | `win-a2--routing-editor.log` | **FAIL**: `Enabling a server with conflicting lists was allowed` (обход CheckDisable в тесте уже добавлен частично) затем `Assigning a list enabled a server` — auto-активация RULE для списка ещё не реализована; ожидания теста старые |
| `--admin-cards` | `win-a2--admin-cards.log` | **FAIL/BLOCKED среды**: `X509CertificateLoader.LoadPkcs12` / PFX ACL (как в round1) |
| полный ClientUi | — | **не PASS** (останавливается на `--routing-editor`/`--admin-cards`; `AdministrationTransportTests` PFX) |

**Остаётся (следующий проход):** Android в этой попытке не менялся (durable access/приглашения на Android, UDP-тесты, Compose/TalkBack, rotation — по предыдущему отчёту); Windows: R2 auto-активация RULE/PRIMARY/MANUAL + сворачивание (AC-F1…AC-F6), QuickVps/`--routing-editor` регрессии, полный `DraftJournal`/`PendingProjection`, координатор на всё Apply, полный info-popup/Escape/reconnect-указатель, `network_digest` в службе, полный ClientUi и D/E/AC-матрица, MSI/APK/device — BLOCKED. `AccessPlan` на Windows закрывает только durable-часть импорта приглашений/портов (D1/D6 unit), не полный §3.1–3.11.

### a2, второй проход (18.12.2026, HEAD 3318886 + этот коммит)

- `--quick-vps` **PASS**: legacy-фикстура `CheckRouteVisibilityOnCloseAsync` (сценарий `disabled`) больше не кладёт правило на выключенный профиль — конфигурация валидна по R2, fail-closed `NetworkInvariants.Validate` сохранён.
- `--routing-editor` частично адаптирован под R2: «нельзя выключить сервер, используемый правилами» (CheckDisable), назначение списка rule-used серверу сохраняет его активным; тест больше не ждёт старый невалидный статус «выключен + правило». Следующее падение — `Program.CheckRoutingWindowAsync`: `changing the active checkbox did not stage the configuration` (не-primary сервер в фикстуре используется правилами → CheckDisable теперь блокирует его выключение; фикстуру/шаги нужно переработать под R2).
- Полный Windows ClientUi: доходит до `Program.CheckClientAsync` → `disabled tab did not update validation, title or dirty state` (новый draft-таб с правилом `demo.exe` больше нельзя выключить по R2; старые ожидания теста конфликтуют с инвариантом).
- **R2-модель activation reasons (PRIMARY/RULE/MANUAL/BASE, auto-activation правила/списка, сворачивание последней причины, manual veto) в этом проходе НЕ реализована** — есть только запреты CheckDisable/Validate и счётчик Reasons в `NetworkInvariants` (без production-интеграции); AC-F1–AC-F6 остаются NOT DONE. Android в этом проходе не изменялся.

### a2, третий проход (18.12.2026): production R2-активация на Windows

- Новый `ViewModels/MainViewModel.Activation.cs`: `_manualOverrides` (profileId → bool), `ReconcileActivation()`: `desired = manual ?? (BASE || PRIMARY || RULE)`; причина RULE = redirects (Processes/Domains/Ips) или активный Binding.Lists; PRIMARY = выбранный основной (FullRoutingServer/SplitPrimaryServer); BASE = Enabled из `_effectiveConfig`. Авто-включение выключенного сервера при появлении причины (вызов из `UpdatePendingEdits`), авто-сворачивание при исчезновении последней причины (если manual не задан). Новые (несохранённые) вкладки без строки baseline не трогаются.
- `CanEnableRoutes`/`CanDisableRoutes`: явное включение/разрешённое выключение записывает manual override; во время reconcile проверки обходятся. Overrides очищаются при ShowClientConfig/успешном Apply/Discard.
- `SetRoutingSelection` вызывает reconcile (PRIMARY включает выбранный сервер); `EditHomeRouting` теперь допускает выбор выключенного доступного профиля основным (раньше требовал CanUseForFullRouting/Enabled).
- `MIGA32Tests.CheckActivationFlowAsync` (PASS в `--miga32`): AC-F1 (правило на выключенном резерве → RULE auto-enable → выбор основным → удаление правила → остаётся активен по PRIMARY → Apply сохраняет primary+enabled), AC-F2 (выбор резерва основным → возврат прежнего → авто-выключение, 0 pending, Apply недоступен), AC-F3 (ручное включение сохраняется после удаления правила; ручное выключение фиксируется и не пересиливается автоматикой), AC-F4 (два правила: снятие одного оставляет активным, последнего — сворачивает и очищает pending).
- Прогоны после изменений: `--miga32` PASS, `--pending-edits` PASS, `--user-package` PASS. `--routing-editor` падает на `Program.CheckRoutingWindowAsync`: `changing the active checkbox did not stage the configuration` — не-primary сервер фикстуры используется правилами, CheckDisable блокирует выключение (нужны валидные шаги: снять/переназначить правила перед выключением). Полный ClientUi — аналогично упирается в `Program.CheckClientAsync` (disabled tab с правилом demo.exe). Android в этом проходе не менялся.

### a2, четвёртый проход (18.12.2026, HEAD ed6ed72 + этот коммит)

- **Старые фикстуры приведены к R2 (без ослабления инварианта), полный Windows ClientUi доходит до PFX ACL среды:**
  - `Program.CheckRoutingWindowAsync`: перед снятием active checkbox правила `editableServer` временно снимаются через `DeleteServerRoutingRules`, после пере-включения восстанавливаются через `AssignRoutingRules`; переименование проверяется как немедленное (ожидание persist в config, возврат имени через `RenameProfileImmediatelyAsync`).
  - `Program.CheckClientAsync`: `second` освобождается от правила `demo.exe` (`Clear`) перед `Enabled=false`; конфликт-флаги проверяются через `Any(IsConflicting)`; после пере-включения правило `demo.exe` возвращается для проверки конфликтов; «split со всеми выключенными» заменено на «split только с активным основным» (R2 запрещает выключать основной).
  - `CheckHomeAsync` (вызывается из CheckClientAsync?/CheckLegacyLoginChoiceAsync): первый импорт приглашения — durable (сервер сразу в Persisted), применяется явно; второй импорт нейтрален, резерв включается вручную и применяется; повторное приглашение не дублируется.
  - `RoutingEditTests`: ранее адаптированные R2-ожидания (нельзя выключить rule-used; назначение списка rule-used серверу сохраняет активность); тест проходит.
  - `--routing-editor` PASS; полный ClientUi PASS до `AdministrationCardTests → AdministrationTransportTests.VerifyTransferAsync`: `CryptographicException: Отказано в доступе` в `X509CertificateLoader.ImportPfx`. Тестовый импорт: `UserKeySet` не помог (тот же отказ ImportPfx); прямой `generated` cert без PFX даёт `Win32Exception 0x8009030E` в SslStream. Изменение откатано (тест снова импортирует PFX) — это FAIL среды, не продукта.
- Добавлен test CLI `--miga32-screenshot <dir>` (RenderTargetBitmap, продукт не менялся): сняты реальные WPF-скриншоты `D:\miga-dev\.miga32-dev\evidence\ui-shots\apply-summary.png` (левая панель: Apply, info-кнопка, компактный список max 3 строки с многоточием, отмена) и `apply-summary-full.png` (полный `PendingSummaryText`, 6 строк).
- Android R2-активация и Android durable AccessPlan в этом проходе НЕ реализованы; UDP/rotation/RemovalPlan VM-тесты не добавлялись.

### a2, пятый проход (18.12.2026): Android R2-активация (production)

- `SettingsRepository.kt`: `manualOverrides` (profileId→bool) и `SavedSettings.activationReconciled(baseline, manual)` — `desiredEnabled = manual ?? (BASE || PRIMARY || RULE)`; RULE = `assignments.values` ∪ `ipv4Rules.profileId` ∪ `domainRules.profileId` ∪ активные `library.assignments`; PRIMARY = `full.profileId == id || activeProfileId == id`. Вызывается в `mutate` для draft-хранилища (`SettingsEditor`), т.е. через все VM-мутации (`change`): RULE/PRIMARY включают выключенный сервер в draft, исчезновение последней auto-причины снимает только auto-часть, manual override сохраняется; при активной причине автоматически выключить нельзя.
- `configureRouting` принимает выключенный резерв как основной (PRIMARY его включает); `setServerEnabled` записывает manual override (с откатом при ошибке); `resetActivationOverrides()` вызывается в VM `discardChanges`/`applyEdits`.
- `MIGA32Test.activationReasonsRuleThenPrimaryThenManualVetoFollowV4` (AC-F1: правило→RULE auto-enable→configureRouting основным→удаление правила→активен по PRIMARY; AC-F2: выбор резерва основным→возврат прежнего→auto-выключение, draft чист; AC-F3: manual включение сохраняется после удаления правила, manual-off veto не пересиливается; AC-F4: два правила→снятие одного оставляет активным, последнего сворачивает, draft чист).
- Прогоны: `:app:testDebugUnitTest --tests org.miga.android.MIGA32Test -x :app:verifyProtocolV2Libraries` **PASS** (`android-miga32-activation.log`, 3m17s); полный Android JVM `:app:testDebugUnitTest -x :app:verifyProtocolV2Libraries` **PASS** (`android-unit-all-a2.log`, 4m48s); `:app:compileDebugKotlin -x ...` PASS после финальной VM-правки (`android-compile-a2-r2.log`). Без `-x` native stamp по-прежнему FAIL (нет NDK/stamp).
- НЕ сделано в этом проходе: Android durable AccessPlan/импорт приглашений и портов (D1/D6 JVM, operationId/credentialRef/восстановление), UDP prefs/no-restart/reopen тесты, rotation VM-тест, RemovalPlan VM/dialog тесты; Windows AC-F5/F6 тесты и PFX temp store.
