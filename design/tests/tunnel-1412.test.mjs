// Windows Tunnel 1.4.12 source-behaviour checks. Run: node design/tests/tunnel-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));
require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/model.js');
const N = globalThis.MigaDesign.win1412model;
const T = globalThis.MigaDesign.win1412tunnel;
const results = [];
function test(name, fn) {
  try { fn(); results.push({ name, status: 'PASS' }); }
  catch (error) { results.push({ name, status: 'FAIL', error: error.stack || String(error) }); }
}
function finish() {
  const failed = results.filter((r) => r.status === 'FAIL');
  for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`);
  console.log(`\nИтого Туннель 1.4.12: ${results.length - failed.length}/${results.length} PASS`);
  const out = { generatedAt: new Date().toISOString(), version: '1.4.12', commit: N.COMMIT, file: 'tunnel-1412.test.mjs', passed: results.length - failed.length, total: results.length, results };
  fs.mkdirSync(path.join(here, '..', 'verification', '1.4.12'), { recursive: true });
  fs.writeFileSync(path.join(here, '..', 'verification', '1.4.12', 'tunnel-model-report.json'), JSON.stringify(out, null, 2));
  if (failed.length) process.exitCode = 1;
}
const S = (id) => N.createState(id);
const ready = (t, result = 'ready') => T.applySessionOutcome(t, result, {});

test('Пустые профили: HomeNeedsProfile, Add server, HomeToggle недоступен, HomePrimary null', () => {
  const s = S('tunnel-empty-dark');
  const d = T.derived(s.tunnel);
  assert.equal(d.hasProfiles, false);
  assert.equal(T.homeNeedsProfile(s.tunnel), true);
  assert.equal(d.primary, null);
  assert.equal(d.hasMultiple, false);
  assert.equal(d.canToggleHome, false);
  assert.equal(T.homeSessionText(s.tunnel), 'Добавьте сервер для подключения');
  assert.equal(d.actionText, 'Подключиться'); // HomeActionText itself; the button is hidden by HomeShowTunnelAction.
  assert.equal(T.homeShowCompatibility(s.tunnel), false);
});

test('Пусто: второй профиль отключён, первый без приглашения — оба не попадают в HomeProfiles', () => {
  const t = S('tunnel-empty-dark').tunnel;
  assert.equal(t.profiles.length, 2);
  assert.equal(T.homeProfiles(t).length, 0);
  assert.equal(T.savedClientProfiles(t).length >= 1, true);
  assert.equal(T.derived(t).hasProfiles, false);
});

test('Connected split: подтверждение, текст, действия и доступность', () => {
  const s = S('tunnel-dark'); const t = s.tunnel; const d = T.derived(s.tunnel);
  assert.equal(d.confirmed, true); assert.equal(d.split, true);
  assert.equal(d.statusText, 'Подключено · Трафик по правилам');
  assert.equal(d.sessionText, 'Сессия подтверждена сервером');
  assert.equal(d.actionText, 'Отключиться');
  assert.equal(d.canToggleHome, true); assert.equal(d.canToggleSplit, true); assert.equal(d.canApply, false);
  assert.equal(T.hasRoutingRules(t), true); assert.equal(T.homeHasMultipleProfiles(t), true);
  assert.equal(T.homePrimary(t).name, 'Стокгольм · тест');
  assert.equal(T.selectionLabel(T.homePrimary(t)), 'Стокгольм · тест · 203.0.113.10');
  assert.equal(T.homeRoutingLabel(t), 'Раздельное перенаправление');
});

test('Connected full: «Подключено · имя», переключатель split снят, режим доступен для возврата', () => {
  const s = S('tunnel-full-connected-dark'); const t = s.tunnel; const d = T.derived(s.tunnel);
  assert.equal(d.confirmed, true); assert.equal(d.split, false);
  assert.equal(d.statusText, 'Подключено · Стокгольм · тест');
  assert.equal(T.homeRoutingLabel(t), 'Полный режим');
  assert.equal(d.canToggleSplit, true);
  assert.equal(T.homeSplitEnabled(t), false);
});

test('Stopped: «Не подключено», «Подключиться», можно запускать', () => {
  const s = S('tunnel-stopped-dark'); const d = T.derived(s.tunnel);
  assert.equal(d.confirmed, false); assert.equal(d.statusText, 'Не подключено');
  assert.equal(d.sessionText, 'Не подключено'); assert.equal(d.actionText, 'Подключиться');
  assert.equal(d.canToggleHome, true); assert.equal(d.canApply, false);
  assert.equal(T.reconnectRequired(s.tunnel), false);
});

test('Служба MigaClient отключена: призыв включить, команда недоступна', () => {
  const s = S('tunnel-windows-disabled-dark'); const d = T.derived(s.tunnel);
  assert.equal(d.windowsServiceText, 'Служба MigaClient остановлена');
  assert.equal(d.sessionText, 'Включите службу MigaClient в настройках');
  assert.equal(d.statusText, 'Включите службу MigaClient в настройках');
  assert.equal(d.actionText, 'Подключиться'); assert.equal(d.canToggleHome, false);
});

test('Служба MigaClient не установлена: «Подключение недоступно»', () => {
  const s = S('tunnel-not-installed-dark'); const d = T.derived(s.tunnel);
  assert.equal(d.windowsServiceText, 'Служба MigaClient не установлена');
  assert.equal(d.sessionText, 'Подключение недоступно');
  assert.equal(d.statusText, 'Подключение недоступно');
  assert.equal(d.canToggleHome, false);
});

test('Все состояния опроса: connecting/recovering/unavailable/partial/error/unpublished/null', () => {
  const cases = [
    ['tunnel-polling-dark', 'Проверка состояния…', 'Проверка состояния…'],
    ['tunnel-connecting-dark', 'Ожидаем ответа сервера', 'Подключение…'],
    ['tunnel-recovering-dark', 'Восстанавливаем сессию', 'Восстанавливаем сессию'],
    ['tunnel-unavailable-dark', 'Сервер не подтвердил сессию', 'Сервер не подтвердил сессию'],
    ['tunnel-partial-dark', 'Часть маршрутов недоступна', 'Часть маршрутов недоступна'],
    ['tunnel-error-dark', 'Не удалось проверить сессию', 'Не удалось проверить сессию'],
    ['tunnel-unpublished-dark', 'Проверка состояния…', 'Проверка состояния…']
  ];
  for (const [id, text, display] of cases) {
    const s = S(id); const d = T.derived(s.tunnel);
    assert.equal(d.sessionText, text, id); assert.equal(d.statusText, display, id);
    assert.equal(d.confirmed, false, id); assert.equal(d.actionText, 'Отключиться', id);
  }
});

test('unpublished: после третьего опроса становится error, успешный ответ сбрасывает счётчик', () => {
  const t = S('tunnel-unpublished-dark').tunnel;
  assert.equal(T.derived(t).sessionState, 'unpublished');
  T.pollSession(t);
  assert.equal(t.sessionState, 'error');
  assert.equal(t.unpublishedPolls, 3); // счётчик сбрасывается только следующим не-unpublished опросом
  T.applySessionOutcome(t, 'ready', {});
  assert.equal(t.unpublishedPolls, 0);
  t.unpublishedPolls = 0;
  T.applySessionOutcome(t, 'unpublished', {}); T.applySessionOutcome(t, 'unpublished', {});
  assert.equal(t.sessionState, 'unpublished');
  T.applySessionOutcome(t, 'ready', {});
  assert.equal(t.sessionState, 'ready'); assert.equal(t.unpublishedPolls, 0);
});

test('Свёртка состояний сессии повторяет порядок RefreshHomeSessionAsync', () => {
  assert.equal(T.aggregateSessionStates(['ready', 'ready']), 'ready');
  assert.equal(T.aggregateSessionStates(['ready', 'unavailable']), 'partial');
  assert.equal(T.aggregateSessionStates(['ready', 'error']), 'partial');
  assert.equal(T.aggregateSessionStates(['connecting', 'unavailable']), 'connecting');
  assert.equal(T.aggregateSessionStates(['recovering', 'unavailable']), 'recovering');
  assert.equal(T.aggregateSessionStates(['unpublished', 'unavailable']), 'unpublished');
  assert.equal(T.aggregateSessionStates(['unavailable', 'error']), 'unavailable');
  assert.equal(T.aggregateSessionStates(['error']), 'error');
});

test('Занятость: server_busy и invitation_busy с повтором и без; protocol_mismatch', () => {
  assert.equal(T.busyStatusText('server_busy', 45), 'Сервер занят: достигнут общий лимит сеансов. Повтор через 45 с.');
  assert.equal(T.busyStatusText('invitation_busy', 0), 'Приглашение уже используется: достигнут лимит одновременных подключений. Повторите подключение позже.');
  assert.equal(T.busyStatusText('server_busy', 0.2), 'Сервер занят: достигнут общий лимит сеансов. Повтор через 1 с.');
  let d = T.derived(S('tunnel-busy-server-dark').tunnel);
  assert.equal(d.statusText, 'Сервер занят: достигнут общий лимит сеансов. Повтор через 45 с.');
  assert.equal(d.protocolMismatch, false);
  d = T.derived(S('tunnel-busy-invite-dark').tunnel);
  assert.equal(d.statusText, 'Приглашение уже используется: достигнут лимит одновременных подключений. Повторите подключение позже.');
  d = T.derived(S('tunnel-protocol-mismatch-dark').tunnel);
  assert.equal(d.protocolMismatch, true);
  assert.equal(d.statusText, T.PROTOCOL_MISMATCH);
  assert.equal(d.statusText, 'Сервер не поддерживает 3.0. В настройках выберите «Автоматически» и подключитесь снова.');
  assert.equal(d.canRequestCompatibility, false);
});

test('Совместимый вход: виден по try_legacy, запускает connecting, исчезает; конфигурация не меняется', () => {
  const t = S('tunnel-compat-dark').tunnel;
  const before = JSON.stringify(t.saved);
  let d = T.derived(t);
  assert.equal(d.showCompatibility, true); assert.equal(d.canRequestCompatibility, true);
  assert.equal(T.beginCompatibility(t), true);
  assert.equal(t.homeBusy, true); assert.equal(t.homeCanTryLegacy, false);
  d = T.derived(t);
  assert.equal(d.showCompatibility, false); assert.equal(d.canRequestCompatibility, false);
  const done = T.finishCompatibility(t);
  assert.equal(done.ok, true); assert.equal(done.needPoll, true); assert.equal(t.homeBusy, false);
  assert.equal(t.sessionState, 'connecting'); assert.equal(JSON.stringify(t.saved), before);
  assert.equal(T.beginCompatibility(t), false); // stale offer cannot be reused
  ready(t);
  assert.equal(T.homeShowCompatibility(t), false);
  assert.equal(T.canRequestCompatibility(t), false);
  assert.equal(JSON.stringify(t.saved), before);
});

test('Совместимый вход: warning/error-сообщения и снятие предложения', () => {
  for (const outcome of ['warning', 'error']) {
    const t = S('tunnel-compat-dark').tunnel;
    t.stand.compatibilityOutcome = outcome;
    assert.equal(T.beginCompatibility(t), true);
    const done = T.finishCompatibility(t);
    assert.equal(done.ok, false); assert.equal(done.alerts.length, 1);
    assert.match(done.alerts[0].message, outcome === 'warning' ? /Состояние входа изменилось/ : /Не удалось передать действие локальной службе/);
    assert.equal(t.sessionState, 'unavailable'); assert.equal(T.homeShowCompatibility(t), false);
    assert.equal(t.homeBusy, false);
  }
});

test('CompatibilityAction: ready/reset_challenge или try_legacy у не-unavailable не показывает команду', () => {
  for (const [state, action] of [['ready', 'reset_challenge'], ['unavailable', 'none'], ['partial', 'try_legacy']]) {
    const t = S('tunnel-dark').tunnel;
    T.applySessionOutcome(t, state, { compatibilityAction: action });
    assert.equal(t.homeCanTryLegacy, false, state + '/' + action);
    assert.equal(T.homeShowCompatibility(t), false, state + '/' + action);
  }
});

test('Раздельный режим: включение без правил недоступно', () => {
  const t = S('tunnel-full-norules-dark').tunnel;
  assert.equal(T.hasRoutingRules(t), false);
  assert.equal(T.canToggleHomeSplit(t), false);
  assert.equal(T.derived(t).split, false);
  assert.equal(T.setHomeSplit(t, true), false);
  assert.equal(t.routingMode, 'full');
});

test('Переключение split: только черновик, затем отмена восстанавливает подтверждение', () => {
  const t = S('tunnel-dark').tunnel;
  const saved = JSON.stringify(t.saved);
  assert.equal(T.setHomeSplit(t, false), true);
  assert.equal(t.routingMode, 'full'); assert.equal(t.fullRoutingServerId, 'profile-stockholm');
  assert.equal(T.homeSelectionPending(t), true); assert.equal(T.reconnectRequired(t), true);
  assert.equal(T.hasUnsavedChanges(t), true); assert.equal(T.homeSessionConfirmed(t), false);
  assert.equal(T.homeSessionText(t), 'Переподключение после применения изменений');
  assert.equal(JSON.stringify(t.saved), saved);
  assert.equal(T.setHomeSplit(t, true), true);
  assert.equal(t.routingMode, 'split'); assert.equal(t.fullRoutingServerId, null);
  assert.equal(T.homeSelectionPending(t), false); assert.equal(T.reconnectRequired(t), false);
  assert.equal(T.hasUnsavedChanges(t), false); assert.equal(T.homeSessionConfirmed(t), true);
  assert.equal(JSON.stringify(t.saved), saved);
});

test('Выбор профиля: меняется только черновик; повторный выбор того же — no-op; отмена возвращает', () => {
  const t = S('tunnel-dark').tunnel;
  const before = JSON.stringify(t.saved);
  assert.equal(T.selectProfile(t, 'profile-helsinki'), true);
  assert.equal(T.homePrimary(t).id, 'profile-helsinki');
  assert.equal(T.homePrimary(t).name, 'Хельсинки · тест');
  assert.equal(t.routingMode, 'split'); assert.equal(t.fullRoutingServerId, null);
  assert.equal(T.homeSelectionPending(t), true); assert.equal(T.reconnectRequired(t), false);
  assert.equal(T.homeSessionText(t), 'Настройки туннелирования ожидают применения');
  assert.equal(T.homeSessionConfirmed(t), false);
  assert.equal(JSON.stringify(t.saved), before);
  assert.equal(T.selectProfile(t, 'profile-helsinki'), false);
  assert.equal(T.selectProfile(t, 'profile-stockholm'), true);
  assert.equal(T.homeSelectionPending(t), false); assert.equal(T.homeSessionConfirmed(t), true);
});

test('Выбор профиля: в full он становится FullRoutingServer, режим не меняется', () => {
  const t = S('tunnel-full-connected-dark').tunnel;
  assert.equal(T.selectProfile(t, 'profile-helsinki'), true);
  assert.equal(t.routingMode, 'full'); assert.equal(t.fullRoutingServerId, 'profile-helsinki');
  assert.equal(T.homePrimary(t).id, 'profile-helsinki');
  assert.equal(T.homeSelectionPending(t), true); assert.equal(T.reconnectRequired(t), false);
});

test('Выбор профиля недоступен без множественности, при занятости и вне HomeProfiles', () => {
  let t = S('tunnel-dark').tunnel;
  t.profiles = [t.profiles[0]];
  assert.equal(T.homeHasMultipleProfiles(t), false);
  assert.equal(T.selectProfile(t, t.profiles[0].id), false);
  t = S('tunnel-dark').tunnel;
  t.profiles[1].isBusy = true;
  assert.equal(T.selectProfile(t, 'profile-helsinki'), false);
  assert.equal(T.homePrimary(t).id, 'profile-stockholm');
  t.profiles[1].isBusy = false; t.profiles[1].hiddenFromRoutes = true;
  assert.equal(T.homeProfiles(t).length, 1);
  assert.equal(T.selectProfile(t, 'profile-helsinki'), false);
});

test('Одноимённые профили: две опции с одинаковой подписью, выбор различает их по id', () => {
  const t = S('tunnel-same-name-dark').tunnel;
  assert.equal(T.homeHasMultipleProfiles(t), true);
  const [a, b] = T.homeProfiles(t);
  assert.equal(T.selectionLabel(a), T.selectionLabel(b));
  assert.equal(T.selectionLabel(a), 'Одинаковый узел · 203.0.113.10');
  assert.equal(T.selectProfile(t, b.id), true);
  assert.equal(T.homePrimary(t).id, b.id);
  assert.equal(T.homeSelectionPending(t), true);
  assert.equal(T.primaryProfileId(t), t.profiles.find((p) => p.id === 'profile-same-2').profileId);
  assert.equal(T.selectProfile(t, a.id), true);
  assert.equal(T.homeSelectionPending(t), false);
});

test('Одноимённый выбор сохраняется после применения (по profile id, не по отображаемому имени)', () => {
  const t = S('tunnel-same-name-dark').tunnel;
  assert.equal(T.selectProfile(t, 'profile-same-2'), true);
  assert.equal(T.beginApply(t), true); const a = T.finishApply(t);
  assert.equal(a.ok, true);
  assert.equal(t.saved.routingMode, 'split');
  assert.equal(T.homeSelectionPending(t), false);
  assert.equal(t.splitPrimaryServerId, 'profile-same-2');
  assert.equal(T.homePrimary(t).id, 'profile-same-2');
});

test('OpenInTunnel: не-основной профиль показан, primary скрыт, смена primary пересчитывает', () => {
  const t = S('tunnel-opened-dark').tunnel;
  let info = T.openedProfileInfo(t);
  assert.ok(info); assert.equal(info.text, 'Открыто подключение: Хельсинки · тест');
  T.setOpenedProfile(t, T.ruleKey(t.profiles[1]));
  T.selectProfile(t, 'profile-helsinki');
  assert.equal(T.openedProfileInfo(t), null);
  T.selectProfile(t, 'profile-stockholm');
  assert.equal(T.openedProfileInfo(t).text, 'Открыто подключение: Хельсинки · тест');
  t.profiles[1].hiddenFromRoutes = true;
  assert.equal(T.openedProfileInfo(t), null);
  delete t.profiles[1].hiddenFromRoutes;
  t.profiles[1].requiresInvitation = true;
  assert.equal(T.routeClientProfiles(t).length, 2);
  assert.equal(T.openedProfileInfo(t).text, 'Открыто подключение: Хельсинки · тест');
});

test('OpenInTunnel: уход с Туннеля очищает ключ; возврат не восстанавливает сообщение', () => {
  const s = S('tunnel-opened-dark');
  assert.ok(s.tunnel.openedProfileKey);
  N.navigate(s, 'servers');
  assert.equal(s.tunnel.openedProfileKey, null);
  N.navigate(s, 'tunnel');
  assert.equal(s.tunnel.openedProfileKey, null);
  assert.equal(T.derived(s.tunnel).openedProfileInfo, null);
});

test('Применение черновика: «Применяем изменения…», затем отчёт и подтверждённый full', () => {
  const t = S('tunnel-draft-dark').tunnel;
  assert.equal(T.hasUnsavedChanges(t), true); assert.equal(T.canApplyConfiguration(t), true);
  assert.equal(T.beginApply(t), true);
  assert.equal(t.applyingConfiguration, true);
  assert.equal(T.homeSessionText(t), 'Применяем изменения…');
  assert.equal(T.homeDisplaySessionText(t), 'Применяем изменения…');
  assert.equal(T.homeSessionConfirmed(t), false);
  assert.equal(T.canApplyConfiguration(t), false);
  const res = T.finishApply(t);
  assert.equal(res.ok, true); assert.equal(res.needPoll, true);
  assert.equal(t.applyingConfiguration, false); assert.equal(T.hasUnsavedChanges(t), false);
  assert.equal(t.saved.routingMode, 'full'); assert.equal(t.runningRoutingMode, 'full');
  assert.equal(T.homeSessionConfirmed(t), false);
  assert.equal(T.homeDisplaySessionText(t), 'Проверка состояния…');
  ready(t);
  assert.equal(T.homeSessionConfirmed(t), true);
  assert.equal(T.homeDisplaySessionText(t), 'Подключено · Стокгольм · тест');
  assert.equal(T.canApplyConfiguration(t), false);
});

test('Ошибка применения: откат saved/runtime, ошибка на экране, черновик сохраняется', () => {
  const t = S('tunnel-draft-dark').tunnel;
  const before = JSON.stringify(t.saved);
  assert.equal(T.beginApply(t), true);
  t.stand.applyOutcome = 'error';
  const res = T.finishApply(t);
  assert.equal(res.ok, false);
  assert.equal(res.alerts[0].kind, 'warning'); assert.equal(res.alerts[0].message, T.APPLY_FAILED);
  assert.equal(t.applyPreparedError, T.APPLY_FAILED);
  assert.equal(JSON.stringify(t.saved), before);
  assert.equal(t.applyingConfiguration, false); assert.equal(t.runningRoutingMode, 'split');
  assert.equal(t.exchangeNeedsReload, false);
  assert.equal(t.routingMode, 'full'); assert.equal(T.homeSelectionPending(t), true);
  assert.equal(T.hasUnsavedChanges(t), true); assert.equal(T.canApplyConfiguration(t), true);
  assert.equal(T.homeDisplaySessionText(t), 'Переподключение после применения изменений');
  assert.equal(T.homeSessionConfirmed(t), false);
});

test('Повтор после отката: тот же черновик применяется, ошибка очищается', () => {
  const t = S('tunnel-draft-dark').tunnel;
  t.applyPreparedError = T.APPLY_FAILED; t.stand.applyOutcome = 'error';
  assert.equal(T.beginApply(t), true); T.finishApply(t);
  assert.equal(t.applyPreparedError, T.APPLY_FAILED);
  t.stand.applyOutcome = 'success';
  assert.equal(T.beginApply(t), true);
  assert.equal(t.applyPreparedError, ''); // очищается в начале применения
  assert.equal(T.finishApply(t).ok, true);
  assert.equal(t.applyPreparedError, ''); assert.equal(T.hasUnsavedChanges(t), false);
  assert.equal(t.saved.routingMode, 'full'); ready(t);
  assert.equal(T.homeDisplaySessionText(t), 'Подключено · Стокгольм · тест');
});

test('Подключение при черновике остановлено предупреждением «Перед подключением нажмите…»', () => {
  const t = S('tunnel-stopped-dark').tunnel;
  assert.equal(T.setHomeSplit(t, false), true); // full, pending
  const before = JSON.stringify(t);
  const a = T.beginToggle(t);
  assert.equal(a.kind, 'warning');
  assert.equal(a.message, 'Перед подключением нажмите «Применить изменения».');
  assert.equal(t.homeBusy, false); assert.equal(t.serviceTransitionInProgress, false); assert.equal(t.transition, null);
  assert.equal(t.serviceStatus, 'Остановлена'); assert.equal(t.localState, 'Stopped');
  assert.equal(JSON.stringify(t), before);
});

test('Подключение: Запускается… → Подключение… → Проверка состояния… → подтверждено', () => {
  const t = S('tunnel-stopped-dark').tunnel;
  assert.equal(T.beginToggle(t).kind, 'start');
  assert.equal(t.serviceStatus, 'Запускается…'); assert.equal(t.homeBusy, true); assert.equal(t.serviceTransitionInProgress, true);
  let d = T.derived(t);
  assert.equal(d.actionText, 'Запускается…'); assert.equal(d.sessionText, 'Запускается…');
  assert.equal(d.statusText, 'Подключение…'); assert.equal(d.canToggleHome, false); assert.equal(d.canApply, false);
  const res = T.finishToggle(t);
  assert.equal(res.ok, true); assert.equal(res.needPoll, true);
  assert.equal(res.alerts[0].message, 'Туннель запущен');
  assert.equal(t.localState, 'Running'); assert.equal(t.serviceStatus, 'Работает');
  assert.equal(t.homeBusy, true); assert.equal(t.sessionState, null); assert.equal(t.runningRoutingMode, 'split');
  d = T.derived(t);
  assert.equal(d.actionText, 'Отключиться'); assert.equal(d.statusText, 'Проверка состояния…');
  assert.equal(d.canToggleHome, false);
  ready(t);
  assert.equal(t.homeBusy, false); assert.equal(t.sessionState, 'ready');
  assert.equal(T.homeSessionConfirmed(t), true);
  assert.equal(T.homeDisplaySessionText(t), 'Подключено · Трафик по правилам');
});

test('Подключение: ошибка службы возвращает Stopped и показывает заголовок ошибки', () => {
  const t = S('tunnel-stopped-dark').tunnel; t.stand.toggleOutcome = 'error';
  T.beginToggle(t); const res = T.finishToggle(t);
  assert.equal(res.ok, false); assert.equal(res.alerts[0].title, 'Ошибка запуска туннеля');
  assert.equal(t.localState, 'Stopped'); assert.equal(t.serviceStatus, 'Остановлена');
  assert.equal(t.homeBusy, false); assert.equal(t.homeBusyText, null); assert.equal(t.sessionState, null);
  assert.equal(T.homeDisplaySessionText(t), 'Не подключено');
});

test('Подключение: служба не подтвердила конфигурацию → exchangeNeedsReload, Apply доступен, полоса применения скрыта', () => {
  const t = S('tunnel-stopped-dark').tunnel; t.stand.toggleOutcome = 'unconfirmedConfig';
  T.beginToggle(t); const res = T.finishToggle(t);
  assert.equal(res.ok, false); assert.equal(res.needPoll, false);
  assert.equal(res.alerts[0].message, 'Локальная служба не подтвердила загруженную конфигурацию.');
  assert.equal(t.localState, 'Running'); assert.equal(t.serviceStatus, 'Работает'); assert.equal(t.exchangeNeedsReload, true);
  assert.equal(T.homeSessionText(t), 'Настройки сохранены. Примените их к текущему подключению.');
  assert.equal(T.homeDisplaySessionText(t), 'Настройки сохранены. Примените их к текущему подключению.');
  assert.equal(T.hasUnsavedChanges(t), false); assert.equal(T.canApplyConfiguration(t), true);
  assert.equal(T.derived(t).pending, false);
  assert.equal(T.derived(t).canApply, true);
});

test('Подключение: несовпавшая конфигурация отклоняется до запуска (configChanged)', () => {
  const t = S('tunnel-stopped-dark').tunnel; t.stand.toggleOutcome = 'configChanged';
  const before = JSON.stringify(t);
  const r = T.beginToggle(t);
  assert.equal(r.kind, 'warning');
  assert.equal(r.message, 'Конфигурация изменилась. Откройте MIGA заново перед подключением.');
  assert.equal(t.serviceStatus, 'Остановлена'); assert.equal(JSON.stringify(t), before);
});

test('Отключение: Останавливается… → Не подключено; ошибка оставляет Running и проверку', () => {
  let t = S('tunnel-dark').tunnel;
  assert.equal(T.beginToggle(t).kind, 'stop');
  assert.equal(t.serviceStatus, 'Останавливается…'); let d = T.derived(t);
  assert.equal(d.actionText, 'Останавливается…'); assert.equal(d.statusText, 'Останавливается…');
  assert.equal(d.canToggleHome, false);
  let res = T.finishToggle(t);
  assert.equal(res.ok, true); assert.equal(res.alerts[0].message, 'Туннель остановлен');
  assert.equal(t.localState, 'Stopped'); assert.equal(t.serviceStatus, 'Остановлена'); assert.equal(t.runningRoutingMode, null);
  assert.equal(T.homeDisplaySessionText(t), 'Не подключено'); assert.equal(T.homeActionText(t), 'Подключиться');
  t = S('tunnel-dark').tunnel; t.stand.toggleOutcome = 'error';
  T.beginToggle(t); res = T.finishToggle(t);
  assert.equal(res.ok, false); assert.equal(res.alerts[0].title, 'Ошибка остановки туннеля');
  assert.equal(t.localState, 'Running'); assert.equal(t.serviceStatus, 'Работает'); assert.equal(t.homeBusy, false);
  assert.equal(t.sessionState, null); assert.equal(T.homeDisplaySessionText(t), 'Проверка состояния…');
  assert.equal(T.homeActionText(t), 'Отключиться');
});

test('Режим списков: ручные правила не считаются при manualMode=false без активного списка', () => {
  const manual = S('tunnel-full-norules-dark').tunnel;
  assert.equal(T.hasRoutingRules(manual), false);
  const listSplit = S('tunnel-lists-split-dark').tunnel;
  assert.equal(listSplit.usingRoutingLibrary, true); assert.equal(T.hasRoutingRules(listSplit), true);
  assert.equal(T.canToggleHomeSplit(listSplit), true);
  const listFull = S('tunnel-lists-full-dark').tunnel;
  assert.equal(T.hasRoutingRules(listFull), false); assert.equal(T.canToggleHomeSplit(listFull), false);
  assert.equal(T.setHomeSplit(listFull, true), false);
});

test('SwitchRoutingLibrary: включение сеет списки, помечает черновик; выключение не теряет ручные правила', () => {
  const t = S('tunnel-stopped-dark').tunnel;
  assert.equal(T.switchRoutingLibrary(t, true), true);
  assert.equal(t.usingRoutingLibrary, true); assert.equal(t.hasRoutingLibrary, true);
  assert.equal(t.ruleLists.length, 2); assert.equal(T.hasRoutingRules(t), true);
  assert.equal(T.hasUnsavedChanges(t), true);
  assert.equal(T.switchRoutingLibrary(t, true), false);
  assert.equal(T.switchRoutingLibrary(t, false), true);
  assert.equal(t.usingRoutingLibrary, false); assert.equal(T.hasRoutingRules(t), true);
});

test('Раздельный режим в списках: toggle меняет черновик split→full, затем доступен возврат', () => {
  const t = S('tunnel-lists-split-dark').tunnel;
  assert.equal(t.routingMode, 'split'); assert.equal(T.setHomeSplit(t, false), true);
  assert.equal(t.routingMode, 'full'); assert.equal(t.fullRoutingServerId, 'profile-list-1');
  assert.equal(T.homeSelectionPending(t), true); assert.equal(T.reconnectRequired(t), true);
  assert.equal(T.setHomeSplit(t, true), true);
  assert.equal(t.routingMode, 'split'); assert.equal(T.homeSelectionPending(t), false);
});

test('Доступность применения: при занятности профиля и во время перехода/применения — нельзя', () => {
  let t = S('tunnel-draft-dark').tunnel;
  t.profiles[0].isBusy = true;
  assert.equal(T.canApplyConfiguration(t), false);
  t.profiles[0].isBusy = false;
  assert.equal(T.beginApply(t), true);
  assert.equal(T.canApplyConfiguration(t), false);
  // finish to clean the transition, then check service transition locks Apply on a fresh draft.
  T.finishApply(t);
  t = S('tunnel-stopped-dark').tunnel;
  t.profileEdits = true; // draft profile edit when stopped
  assert.equal(T.canApplyConfiguration(t), true);
  T.addRule = undefined;
  t.serviceTransitionInProgress = true;
  assert.equal(T.canApplyConfiguration(t), false);
});

test('Переходы разделов сохраняют объект Tunnel как есть (кроме сброса opened при уходе)', () => {
  const s = S('tunnel-draft-dark');
  const before = JSON.stringify(s.tunnel);
  N.navigate(s, 'servers'); N.navigate(s, 'tunnel');
  assert.equal(JSON.stringify(s.tunnel), before);
  const o = S('tunnel-opened-dark');
  const expected = JSON.parse(JSON.stringify(o.tunnel)); expected.openedProfileKey = null;
  N.navigate(o, 'servers'); N.navigate(o, 'tunnel');
  assert.equal(JSON.stringify(o.tunnel), JSON.stringify(expected));
});

test('MIGA-32: выбор основного временно включает резерв. Отмена выбора не затрагивает исходное подключение', () => {
  const s = S('tunnel-dark'); const t = s.tunnel;
  const first = T.homePrimary(t);
  const reserve = t.profiles.find((p) => p !== first && p.profileId);
  reserve.manualRuleCount = 0;
  reserve.manualRules = { apps: [], domains: [], ips: [] };
  reserve.listBindings = {};
  reserve.enabled = false;
  N.rememberNetwork(s, true);
  assert.equal(T.homeProfiles(t).includes(reserve), false);
  assert.equal(T.selectProfile(t, reserve.id), true);
  assert.equal(reserve.enabled, true);
  assert.equal(T.homePrimary(t), reserve);
  assert.equal(T.selectProfile(t, first.id), true);
  assert.equal(reserve.enabled, false);
  assert.equal(T.homePrimary(t), first);
  assert.equal(T.homeSelectionPending(t), false);
  assert.equal(t.persistedProfiles.find((p) => p.id === reserve.id).enabled, false);
});

test('MIGA-32: явное выключение запрещает выбор основного до явного включения', () => {
  const s = S('tunnel-dark'); const t = s.tunnel;
  const first = T.homePrimary(t);
  const reserve = t.profiles.find((p) => p !== first && p.profileId);
  reserve.manualRuleCount = 0;
  reserve.manualRules = { apps: [], domains: [], ips: [] };
  reserve.listBindings = {};
  reserve.enabled = true;
  N.rememberNetwork(s, true);
  assert.equal(T.vpnActivationChange(t, reserve, false), null);
  assert.equal(T.selectProfile(t, reserve.id), false);
  assert.match(t.activationAlert.message, /отключён вручную.*выбрать его основным/);
  assert.equal(T.homePrimary(t), first);
  assert.equal(reserve.enabled, false);
  assert.equal(T.vpnActivationChange(t, reserve, true), null);
  assert.equal(T.selectProfile(t, reserve.id), true);
  assert.equal(T.homePrimary(t), reserve);
});

test('MIGA-32: единый снимок pending управляет доступностью и началом применения', () => {
  const t = S('tunnel-dark').tunnel;
  assert.equal(T.beginApply(t, false), false);
  assert.equal(T.canApplyConfiguration(t, true), true);
  assert.equal(T.beginApply(t, true), true);
  assert.equal(T.canApplyConfiguration(t, true), false);
});

finish();
