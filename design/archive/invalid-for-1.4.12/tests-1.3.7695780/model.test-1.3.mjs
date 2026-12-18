// Dependency-free model checks. Run: node design/tests/model.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));
const E = require('../src/core/engine.js');
const S = require('../src/data/scenarios.js');
const A = E.android, W = E.windows;
const clone = (x) => JSON.parse(JSON.stringify(x));
const results = [];
function test(name, fn) {
  try { fn(); results.push({ name, status: 'PASS' }); }
  catch (error) { results.push({ name, status: 'FAIL', error: error.stack || String(error) }); }
}
function finish() {
  const failed = results.filter((x) => x.status === 'FAIL');
  for (const r of results) console.log(`${r.status}  ${r.name}`);
  console.log(`\nИтого: ${results.length - failed.length}/${results.length} PASS`);
  const out = { generatedAt: new Date().toISOString(), file: 'model.test.mjs', passed: results.length - failed.length, total: results.length, results };
  fs.mkdirSync(path.join(here, '..', 'verification'), { recursive: true });
  fs.writeFileSync(path.join(here, '..', 'verification', 'model-report.json'), JSON.stringify(out, null, 2));
  if (failed.length) process.exitCode = 1;
}

test('Каталог: 50 уникальных сценариев, все создаются и имеют согласованную платформу', () => {
  assert.equal(S.all.length, 50);
  assert.equal(new Set(S.all.map((x) => x.id)).size, S.all.length);
  for (const scenario of S.all) {
    const state = S.create(scenario.id);
    assert.equal(state.platform, scenario.platform);
    assert.equal(state.profiles.length > 0, !/noprofiles/.test(scenario.id));
    assert.ok(state.viewport.width > 0 && state.viewport.height > 0);
  }
});

test('Android: чистое подключение — статус, отсутствие кнопки применения', () => {
  const s = S.create('android-connected');
  const d = A.derived(s);
  assert.equal(s.phase, 'REPLIED');
  assert.equal(d.statusText, 'Подключено · Трафик по правилам');
  assert.equal(d.pending, false);
  assert.equal(d.applyVisible, false);
  assert.equal(d.circleLabel, 'Выключить');
  assert.equal(d.showAdd, false);
  assert.equal(d.theme, 'light');
});

test('Android: тема SYSTEM/LIGHT/DARK и системный флаг', () => {
  const s = S.create('android-connected');
  A.setTheme(s, 'system', true); assert.equal(A.theme(s), 'dark');
  A.setTheme(s, 'light', true); assert.equal(A.theme(s), 'light');
  A.setTheme(s, 'dark', false); assert.equal(A.theme(s), 'dark');
  A.setTheme(s, 'system', false); assert.equal(A.theme(s), 'light');
});

test('Android: черновик при работе показывает «Применить изменения»', () => {
  const s = S.create('android-draft');
  const d = A.derived(s);
  assert.equal(d.pending, true);
  assert.equal(d.applyVisible, true);
  assert.equal(d.applyDisabled, false);
  assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), false);
  assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
});

test('Android: успешное применение переносит черновик в applied и скрывает кнопку', () => {
  const s = S.create('android-draft');
  assert.equal(A.beginApplyDraft(s), true);
  assert.equal(s.applying, true);
  assert.equal(s.operation.kind, 'apply');
  A.completeOperation(s, { ok: true });
  assert.equal(s.applying, false);
  assert.equal(A.routesPending(s), false);
  assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
  assert.equal(A.derived(s).applyVisible, false);
  assert.equal(s.applyError, '');
});

test('Android: ошибка применения сохраняет черновик, applied и текст ошибки; повтор работает', () => {
  const s = S.create('android-draft');
  assert.equal(A.beginApplyDraft(s), true);
  A.completeOperation(s, { ok: false, error: E.APPLY_FAILED_ANDROID });
  assert.equal(A.routesPending(s), true);
  assert.equal(s.applyError, E.APPLY_FAILED_ANDROID);
  assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), false);
  assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
  assert.equal(A.derived(s).applyVisible, true);
  assert.equal(s.applied.rules.domainRules.length, s.applied.rules.domainRules.length);
  assert.equal(A.beginApplyDraft(s), true);
  assert.equal(s.applyError, '');
  A.completeOperation(s, { ok: true });
  assert.equal(A.routesPending(s), false);
  assert.notEqual(s.applied.rules, s.saved.rules);
  assert.deepEqual(s.applied.rules, s.saved.rules);
});

test('Android: пустой набор нельзя применить, но в полном режиме можно', () => {
  const s = S.create('android-empty-draft');
  const d = A.derived(s);
  assert.equal(d.pending, true);
  assert.equal(d.applyVisible, true);
  assert.equal(d.canApply, false);
  assert.equal(d.applyDisabled, true);
  assert.equal(d.emptyApply, true);
  assert.equal(A.beginApplyDraft(s), false);
  const full = S.create('android-draft');
  A.requestToggle(full);
  A.completeOperation(full, { ok: true });
  A.clearDraftRules(full);
  assert.equal(A.canApplySet(full, true), true);
});

test('Android: при выключенном VPN черновик не показывает «Применить», запуск применяет его сам', () => {
  const s = S.create('android-off-draft');
  assert.equal(s.phase, 'STOPPED');
  assert.equal(s.applied, null);
  assert.equal(A.routesPending(s), false);
  assert.equal(A.derived(s).applyVisible, false);
  const r = A.requestStart(s);
  assert.equal(r.type, 'start');
  assert.equal(s.phase, 'PREPARING');
  assert.equal(A.advanceConnect(s, 'starting'), 'STARTING');
  assert.equal(A.advanceConnect(s, 'finish'), 'RUNNING');
  assert.ok(s.applied);
  assert.deepEqual(s.applied.rules, s.saved.rules);
  assert.equal(A.routesPending(s), false);
  assert.equal(A.derived(s).applyVisible, false);
  assert.equal(A.advanceConnect(s, 'replied'), 'REPLIED');
  assert.equal(A.derived(s).statusText, 'Подключено · Трафик по правилам');
});

test('Android: отмена ожидания и остановка очищают applied; черновик остаётся сохранённым', () => {
  const a = S.create('android-off-draft');
  A.requestStart(a);
  assert.equal(A.derived(a).circleLabel, 'Отменить');
  assert.equal(A.requestStop(a).type, 'stopped');
  assert.equal(a.phase, 'STOPPED');
  const s = S.create('android-draft');
  assert.equal(A.requestStop(s).type, 'stopping');
  assert.equal(s.phase, 'STOPPING');
  assert.equal(A.derived(s).circleLabel, 'Останавливаем');
  assert.equal(A.derived(s).circleDisabled, true);
  A.completeStop(s);
  assert.equal(s.phase, 'STOPPED');
  assert.equal(s.applied, null);
  assert.equal(A.derived(s).pending, false);
  assert.equal(A.derived(s).applyVisible, false);
  assert.equal(A.derived(s).showLink, true);
});

test('Android: тумблер при работающем VPN применяет к действующей сессии только подтверждённые правила; черновик остаётся', () => {
  const s = S.create('android-draft');
  const appliedRulesBefore = clone(s.applied.rules);
  assert.equal(A.requestToggle(s), true);
  assert.equal(s.applying, true);
  assert.equal(A.derived(s).statusText, 'Применяем режим VPN…');
  assert.equal(A.derived(s).editable, false);
  A.completeOperation(s, { ok: true });
  assert.equal(s.saved.full.enabled, true);
  assert.equal(s.applied.full.enabled, true);
  assert.deepEqual(s.applied.rules, appliedRulesBefore);
  assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
  assert.equal(A.routesPending(s), true);
  const d = A.derived(s);
  assert.equal(d.applyVisible, true);
  assert.equal(d.statusText, 'Подключено · Север · тест');
  assert.match(d.fullScope, /^Публичный IPv4 TCP\/UDP/);
});

test('Android: ошибка смены режима оставляет старый режим и показывает applyError', () => {
  const s = S.create('android-draft');
  A.requestToggle(s);
  A.completeOperation(s, { ok: false, error: E.MODE_ROLLED_BACK });
  assert.equal(s.saved.full.enabled, false);
  assert.equal(s.applied.full.enabled, false);
  assert.equal(s.applying, false);
  assert.equal(s.applyError, E.MODE_ROLLED_BACK);
  assert.equal(A.derived(s).applyVisible, true);
});

test('Android: смена профиля при работающем VPN спрашивает подтверждение; отмена ничего не меняет', () => {
  const s = S.create('android-draft');
  assert.equal(A.requestProfile(s, 'p-south'), 'dialog');
  assert.equal(s.ui.profileDialog, 'p-south');
  assert.equal(A.primary(s, s.applied).id, 'p-north');
  assert.equal(A.confirmProfileDialog(s, false), false);
  assert.equal(s.ui.profileDialog, null);
  assert.equal(A.primary(s, s.applied).id, 'p-north');
});

test('Android: подтверждённая смена профиля применяет подтверждённые правила, черновик не теряется', () => {
  const s = S.create('android-draft');
  A.requestProfile(s, 'p-south');
  const appliedBefore = clone(s.applied);
  A.confirmProfileDialog(s, true);
  assert.equal(s.applying, true);
  assert.equal(s.operation.kind, 'mode');
  assert.deepEqual(s.operation.full.profileId, 'p-south');
  A.completeOperation(s, { ok: true });
  assert.equal(s.applied.full.profileId, 'p-south');
  assert.deepEqual(s.applied.rules, appliedBefore.rules);
  assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
  assert.equal(A.routesPending(s), true);
});

test('Android: при выключенном VPN смена профиля меняет сохранённый профиль без диалога', () => {
  const s = S.create('android-off-draft');
  assert.equal(A.requestProfile(s, 'p-south'), 'changed');
  assert.equal(s.ui.profileDialog, null);
  assert.equal(s.saved.full.profileId, 'p-south');
});

test('Android: во время STARTING звонок заблокирован, ожидание отменяемо', () => {
  const s = S.create('android-connecting');
  const d = A.derived(s);
  assert.equal(d.editable, false);
  assert.equal(d.circleLabel, 'Отменить');
  assert.equal(d.circleDisabled, false);
  assert.equal(A.requestToggle(s), false);
  assert.equal(A.requestProfile(s, 'p-south'), 'noop');
  assert.equal(A.requestStop(s).type, 'stopped');
  assert.equal(s.phase, 'STOPPED');
});

test('Android: без правил запуск уводит в «Маршруты» с сообщением; при DIRECT=false домены не считаются', () => {
  const empty = S.create('android-empty-draft');
  A.setPhase(empty, 'STOPPED');
  empty.saved.full.enabled = false;
  A.clearDraftRules(empty);
  let r = A.requestStart(empty);
  assert.equal(r.type, 'navigate-routes');
  assert.equal(r.message, 'Назначьте приложение или добавьте правило IP или домена');
  const noDirect = S.create('android-connected');
  noDirect.phase = 'STOPPED'; noDirect.applied = null; noDirect.directAvailable = false;
  noDirect.saved.rules = { assignments: {}, ipv4Rules: [], domainRules: [{ id: 'd', profileId: 'p-north', pattern: 'x.example.test' }] };
  r = A.requestStart(noDirect);
  assert.equal(r.type, 'navigate-routes');
  assert.equal(r.message, 'Назначьте хотя бы одно приложение');
});

test('Android: без профилей — «Добавить сервер», без круглой кнопки и без HomeRouting', () => {
  const s = S.create('android-noprofiles');
  const d = A.derived(s);
  assert.equal(d.showAdd, true);
  assert.equal(d.circleLabel, 'Подключить');
  assert.equal(s.profiles.length, 0);
  assert.equal(A.requestStart(s).type, 'navigate-add');
});

test('Android: внешнее добавление / очистка / возврат правил работают по фактическому сравнению', () => {
  const s = S.create('android-connected');
  A.addDraftRule(s);
  assert.equal(A.routesPending(s), true);
  assert.equal(A.derived(s).applyVisible, true);
  A.revertDraft(s);
  assert.equal(A.routesPending(s), false);
  assert.equal(A.derived(s).applyVisible, false);
  const e = S.create('android-empty-draft');
  A.revertDraft(e);
  assert.equal(A.routesPending(e), false);
  assert.equal(A.derived(e).applyVisible, false);
});

test('Android: списки — 2 из 3 действует, смена состава создаёт pending и применяется', () => {
  const s = S.create('android-lists');
  let d = A.derived(s);
  assert.equal(d.listsSummary, '2 из 3 действует');
  assert.equal(d.pending, false);
  assert.equal(d.showLink, false);
  assert.equal(A.addDraftRule(s), true);
  d = A.derived(s);
  assert.equal(d.pending, true);
  assert.equal(d.applyVisible, true);
  assert.equal(d.listsMode, true);
  assert.equal(A.beginApplyDraft(s), true);
  A.completeOperation(s, { ok: true });
  assert.equal(A.derived(s).pending, false);
});

test('Windows: чистое подключение — зелёная кнопка, статус и отсутствие Apply', () => {
  const s = S.create('win-connected');
  const d = W.derived(s);
  assert.equal(d.confirmed, true);
  assert.equal(d.circleGreen, true);
  assert.equal(d.statusText, 'Подключено · Трафик по правилам');
  assert.equal(d.actionText, 'Отключиться');
  assert.equal(d.applyVisible, false);
  assert.equal(d.hasMultiple, true);
});

test('Windows: статусный приоритет и тексты сессий', () => {
  assert.equal(W.derived(S.create('win-connecting')).statusText, 'Подключение…');
  assert.equal(W.derived(S.create('win-recovering')).statusText, 'Восстанавливаем сессию');
  assert.equal(W.derived(S.create('win-unavailable')).statusText, 'Сервер не подтвердил сессию');
  assert.equal(W.derived(S.create('win-partial')).statusText, 'Часть маршрутов недоступна');
  assert.equal(W.derived(S.create('win-session-error')).statusText, 'Не удалось проверить сессию');
  assert.match(W.derived(S.create('win-busy')).statusText, /Сервер занят: достигнут общий лимит сеансов\. Повтор через 30 с\./);
  assert.equal(W.derived(S.create('win-start-pending')).statusText, 'Подключение…');
  assert.equal(W.derived(S.create('win-start-pending')).actionText, 'Запускается…');
  assert.equal(W.derived(S.create('win-stop-pending')).actionText, 'Останавливается…');
});

test('Windows: черновик при работе показывает Apply; ошибка сохраняет его; возврат скрывает кнопку', () => {
  const s = S.create('win-draft');
  let d = W.derived(s);
  assert.equal(d.showApply, true);
  assert.equal(d.applyVisible, true);
  assert.equal(d.listsPending, true);
  assert.equal(W.requestApply(s), true);
  assert.equal(W.derived(s).applyDisabled, true);
  W.completeApply(s, false, E.APPLY_FAILED_WINDOWS);
  d = W.derived(s);
  assert.equal(d.applyVisible, true);
  assert.equal(d.applyError, E.APPLY_FAILED_WINDOWS);
  assert.equal(s.notifications.length, 1);
  assert.equal(s.notifications[0].kind, 'warning');
  assert.equal(W.hasPreparedChanges(s), true);
  assert.equal(W.requestApply(s), true);
  W.completeApply(s, true);
  d = W.derived(s);
  assert.equal(d.applyVisible, false);
  assert.equal(d.applyError, '');
  assert.equal(W.hasPreparedChanges(s), false);
  const r = S.create('win-draft');
  W.revertDraft(r);
  assert.equal(W.derived(r).applyVisible, false);
  assert.equal(W.derived(r).applyError, '');
});

test('Windows: порядок и регистр правил не создают ложного черновика', () => {
  const s = S.create('win-connected');
  s.desired.rulesByProfile['w-stockholm'].domains = ['EXAMPLE.TEST'];
  s.desired.rulesByProfile['w-stockholm'].ips = ['203.0.113.0/24'];
  assert.equal(W.hasPreparedChanges(s), false);
  s.desired.rulesByProfile['w-stockholm'].domains.push('draft.example.test');
  assert.equal(W.hasPreparedChanges(s), true);
});

test('Windows: тумблер при работающем VPN применяет режим к подтверждённым правилам, черновик сохраняется', () => {
  const s = S.create('win-draft');
  const effectiveRulesBefore = clone(s.effective.rulesByProfile);
  assert.equal(W.requestMode(s, 'full'), true);
  assert.equal(s.busy, 'mode');
  let d = W.derived(s);
  assert.equal(d.statusText, 'Применяем режим туннелирования…');
  assert.equal(d.confirmed, false);
  assert.equal(d.canInteract, false);
  assert.equal(d.split, true);
  W.completeMode(s, true);
  d = W.derived(s);
  assert.equal(s.effective.mode, 'full');
  assert.equal(s.effective.fullProfileId, 'w-stockholm');
  assert.deepEqual(s.effective.rulesByProfile, effectiveRulesBefore);
  assert.equal(s.desired.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
  assert.equal(W.hasPreparedChanges(s), true);
  assert.equal(d.applyVisible, true);
  assert.equal(d.confirmed, true);
  assert.equal(d.statusText, 'Подключено · Стокгольм · тест');
});

test('Windows: ошибка смены режима возвращает прежний режим и показывает warning-уведомление', () => {
  const s = S.create('win-connected');
  W.requestMode(s, 'full');
  W.completeMode(s, false, E.MODE_FAILED_WINDOWS);
  assert.equal(s.effective.mode, 'split');
  assert.equal(s.busy, null);
  assert.equal(s.notifications.at(-1).kind, 'warning');
  assert.equal(s.notifications.at(-1).title, 'Настройки туннеля');
  assert.equal(s.notifications.at(-1).message, E.MODE_FAILED_WINDOWS);
});

test('Windows: смена профиля в split при работе не перезапускает сессию; в full — применяется с ожиданием', () => {
  const split = S.create('win-connected');
  const appliedBefore = clone(split.applied);
  assert.equal(W.requestProfile(split, 'w-helsinki'), true);
  assert.equal(split.busy, null);
  assert.equal(split.effective.primaryProfileId, 'w-helsinki');
  assert.deepEqual(split.applied.rulesByProfile, appliedBefore.rulesByProfile);
  assert.equal(W.derived(split).confirmed, true);
  const full = S.create('win-full');
  assert.equal(W.requestProfile(full, 'w-helsinki'), true);
  assert.equal(full.busy, 'mode');
  W.completeMode(full, true);
  assert.equal(full.effective.fullProfileId, 'w-helsinki');
  assert.equal(full.desired.fullProfileId, 'w-helsinki');
  assert.equal(W.primary(full, full.effective).id, 'w-helsinki');
  assert.equal(W.requestProfile(S.create('win-single'), 'w-helsinki'), false);
});

test('Windows: режим при остановленной службе сохраняется сразу, без busy и без перезапуска', () => {
  const s = S.create('win-off');
  assert.equal(W.requestMode(s, 'full'), true);
  assert.equal(s.busy, null);
  assert.equal(s.effective.mode, 'full');
  assert.equal(s.desired.mode, 'full');
  assert.equal(W.derived(s).statusText, 'Не подключено');
  assert.equal(W.requestMode(s, 'split'), true);
  assert.equal(s.effective.mode, 'split');
});

test('Windows: запуск из stopped с черновиком применяет его; ошибка запуска сохраняет черновик', () => {
  const s = S.create('win-off-draft');
  assert.equal(W.derived(s).applyVisible, false);
  assert.equal(W.derived(s).actionText, 'Подключиться');
  assert.equal(W.requestToggle(s), true);
  assert.equal(s.serviceStatus, 'startPending');
  assert.equal(s.busy, 'connect');
  W.completeConnectStart(s, true);
  assert.equal(s.serviceStatus, 'running');
  assert.equal(W.derived(s).statusText, 'Подключение…');
  assert.equal(s.desired.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
  assert.equal(s.effective.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
  W.completeConnectPoll(s, 'ready');
  assert.equal(W.derived(s).confirmed, true);
  assert.equal(W.derived(s).applyVisible, false);
  const fail = S.create('win-off-draft');
  W.requestToggle(fail);
  W.completeConnectStart(fail, false, 'Синтетическая ошибка запуска');
  assert.equal(fail.serviceStatus, 'stopped');
  assert.equal(fail.busy, null);
  assert.equal(fail.effective.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), false);
  assert.equal(fail.desired.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
  assert.equal(fail.notifications.at(-1).kind, 'error');
});

test('Windows: остановка с Running → stopPending → stopped очищает applied, но не desired', () => {
  const s = S.create('win-draft');
  assert.equal(W.requestToggle(s), true);
  assert.equal(s.serviceStatus, 'stopPending');
  assert.equal(s.busy, 'stop');
  assert.equal(W.derived(s).statusText, 'Останавливается…');
  assert.equal(W.derived(s).actionText, 'Останавливается…');
  W.completeStop(s);
  assert.equal(s.serviceStatus, 'stopped');
  assert.equal(s.applied, null);
  assert.equal(s.desired.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
  assert.equal(W.derived(s).applyVisible, false);
  assert.equal(W.derived(s).statusText, 'Не подключено');
});

test('Windows: без профилей — Add и пустой статус; один профиль — статичная карточка', () => {
  const none = S.create('win-noprofiles');
  let d = W.derived(none);
  assert.equal(d.hasProfiles, false);
  assert.equal(d.actionText, 'Добавить сервер');
  assert.equal(d.statusText, 'Не подключено');
  assert.equal(W.requestToggle(none), false);
  const one = S.create('win-single');
  d = W.derived(one);
  assert.equal(d.hasMultiple, false);
  assert.equal(d.profileDisabled, true);
  assert.equal(d.profileLabel, 'Стокгольм · тест');
});

test('Windows: совместимый вход показывается по состоянию и исчезает после запроса', () => {
  const s = S.create('win-compat');
  let d = W.derived(s);
  assert.equal(d.showCompatibility, true);
  assert.equal(d.compatibilityText, 'Попробовать защищённый вход');
  assert.equal(W.requestCompatibility(s), true);
  assert.equal(s.busy, 'compat');
  assert.equal(s.compatibilityAction, null);
  W.completeCompatibility(s, true);
  assert.equal(s.busy, null);
  assert.equal(s.sessionState, 'connecting');
  assert.equal(W.derived(s).showCompatibility, false);
});

test('Windows: списки — строка «Маршруты по спискам» и pending после внешнего изменения', () => {
  const s = S.create('win-lists');
  let d = W.derived(s);
  assert.equal(d.showListsRow, true);
  assert.equal(d.listSummary.text, '2 списка · 2 действует');
  assert.equal(d.applyVisible, false);
  assert.equal(W.addDraftRule(s), true);
  d = W.derived(s);
  assert.equal(d.libraryDirty, true);
  assert.equal(d.applyVisible, true);
  assert.equal(d.listsPending, true);
  W.requestApply(s);
  W.completeApply(s, true);
  assert.equal(W.derived(s).applyVisible, false);
});

test('Android: openedProfile показывает ненадлежащее основному подключение и сохраняется при смене Phase', () => {
  const s = S.create('android-opened');
  let d = A.derived(s);
  assert.equal(d.primary.id, 'p-north');
  assert.equal(d.openedProfileInfo.profile.id, 'p-south');
  assert.equal(d.openedText, 'Открыто подключение: Юг · тест');
  A.setPhase(s, 'STOPPED');
  d = A.derived(s);
  assert.equal(s.openedProfile, 'p-south');
  assert.equal(d.openedProfileInfo.profile.id, 'p-south');
  A.setPhase(s, 'REPLIED');
  assert.equal(A.derived(s).openedText, 'Открыто подключение: Юг · тест');
});

test('Android: openedProfile скрыт для основного, отсутствующего и несовпадающего ID', () => {
  assert.equal(A.derived(S.create('android-opened-main')).openedProfileInfo, null);
  assert.equal(A.derived(S.create('android-opened-missing')).openedProfileInfo, null);
  assert.equal(A.derived(S.create('android-connected')).openedProfileInfo, null);
  const s = S.create('android-connected');
  A.setOpenedProfile(s, 'p-south');
  assert.equal(A.derived(s).openedText, 'Открыто подключение: Юг · тест');
  A.setOpenedProfile(s, 'p-north');
  assert.equal(A.derived(s).openedProfileInfo, null);
  A.setOpenedProfile(s, 'p-missing');
  assert.equal(A.derived(s).openedProfileInfo, null);
  A.setOpenedProfile(s, null);
  assert.equal(A.derived(s).openedProfileInfo, null);
});

test('Android: одноимённые профили различаются по ID; возврат основного скрывает и снова показывает openedProfile', () => {
  const s = S.create('android-opened-same-name');
  assert.equal(s.profiles.length, 2);
  assert.equal(s.profiles[0].name, s.profiles[1].name);
  assert.notEqual(s.profiles[0].id, s.profiles[1].id);
  assert.equal(s.profiles[0].name, 'Одинаковый · тест');
  assert.equal(A.derived(s).primary.id, 'p-same-a');
  assert.equal(A.derived(s).openedText, 'Открыто подключение: Одинаковый · тест');
  const rulesBefore = clone(s.saved.rules);
  assert.equal(A.requestProfile(s, 'p-same-b'), 'dialog');
  assert.equal(A.confirmProfileDialog(s, true), true);
  A.completeOperation(s, { ok: true });
  assert.equal(A.primary(s, s.saved).id, 'p-same-b');
  assert.equal(A.derived(s).openedProfileInfo, null);
  assert.deepEqual(s.saved.rules, rulesBefore);
  assert.equal(A.requestProfile(s, 'p-same-a'), 'dialog');
  assert.equal(A.confirmProfileDialog(s, true), true);
  A.completeOperation(s, { ok: true });
  assert.equal(A.primary(s, s.saved).id, 'p-same-a');
  assert.equal(A.derived(s).openedProfileInfo.profile.id, 'p-same-b');
  assert.equal(A.derived(s).openedText, 'Открыто подключение: Одинаковый · тест');
  assert.deepEqual(s.saved.rules, rulesBefore);
});

test('Android: переключение openedProfile не меняет черновик, смена основного его сохраняет', () => {
  const s = S.create('android-opened-draft');
  const desired = clone(s.saved.rules);
  assert.equal(A.derived(s).pending, true);
  assert.equal(A.derived(s).applyVisible, true);
  assert.equal(A.derived(s).openedProfileInfo.profile.id, 'p-south');
  A.setOpenedProfile(s, 'p-north');
  assert.equal(A.derived(s).openedProfileInfo, null);
  assert.deepEqual(s.saved.rules, desired);
  assert.equal(A.derived(s).pending, true);
  A.setOpenedProfile(s, 'p-south');
  assert.equal(A.derived(s).openedProfileInfo.profile.id, 'p-south');
  assert.equal(A.requestProfile(s, 'p-south'), 'dialog');
  A.confirmProfileDialog(s, true);
  A.completeOperation(s, { ok: true });
  assert.equal(A.derived(s).openedProfileInfo, null);
  assert.deepEqual(s.saved.rules, desired);
  assert.equal(A.derived(s).pending, true);
  assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), false);
  assert.equal(A.requestProfile(s, 'p-north'), 'dialog');
  A.confirmProfileDialog(s, true);
  A.completeOperation(s, { ok: true });
  assert.equal(A.derived(s).openedProfileInfo.profile.id, 'p-south');
  assert.deepEqual(s.saved.rules, desired);
  assert.equal(A.derived(s).pending, true);
});

test('Android: legacyChoices выводит сообщение и действие на каждый профиль, удаляет выбор по нажатию', () => {
  const s = S.create('android-legacy-choices');
  let d = A.derived(s);
  assert.deepEqual(d.legacyProfiles.map((x) => x.id), ['p-north', 'p-south']);
  assert.equal(d.legacyProfiles[0].message, 'Сервер «Север · тест» пока не подтвердил подключение.');
  assert.equal(d.legacyProfiles[1].message, 'Сервер «Юг · тест» пока не подтвердил подключение.');
  assert.equal(d.legacyProfiles[0].label, 'Подключиться к серверу прежней версии');
  assert.equal(d.legacyProfiles.every((x) => x.disabled === false), true);
  assert.equal(A.tryLegacy(s, 'removed-id'), false);
  assert.deepEqual(s.legacyChoices, ['p-north', 'p-south']);
  assert.equal(A.tryLegacy(s, 'p-north'), true);
  assert.equal(s.phase, 'RETRYING');
  assert.deepEqual(s.legacyChoices, ['p-south']);
  assert.deepEqual(s.legacyPending, ['p-north']);
  assert.equal(A.tryLegacy(s, 'p-north'), false);
  assert.deepEqual(A.derived(s).legacyProfiles.map((x) => x.id), ['p-south']);
  assert.equal(A.completeLegacyRetry(s, 'p-north', true), 'PARTIAL');
  assert.deepEqual(s.legacyConfirmed, ['p-north']);
  assert.equal(A.derived(s).legacyProfiles.length, 1);
  assert.equal(A.tryLegacy(s, 'p-south'), true);
  assert.equal(s.phase, 'RETRYING');
  assert.equal(A.completeLegacyRetry(s, 'p-south', true), 'LEGACY_REPLY');
  assert.equal(s.phase, 'LEGACY_REPLY');
  d = A.derived(s);
  assert.equal(d.statusText, 'Есть ответ от старого сервера без подтверждения подлинности');
  assert.equal(d.on, true);
  assert.equal(d.circleLabel, 'Выключить');
  assert.deepEqual(d.legacyProfiles, []);
  assert.deepEqual(s.legacyChoices, []);
  assert.deepEqual(s.legacyPending, []);
});

test('Android: legacy-действия disabled при applying; попытка в applying не меняет выбор', () => {
  const s = S.create('android-legacy-choices');
  assert.equal(A.requestToggle(s), true);
  assert.equal(s.applying, true);
  const d = A.derived(s);
  assert.equal(d.legacyProfiles.length, 2);
  assert.equal(d.legacyProfiles.every((x) => x.disabled === true), true);
  assert.equal(A.tryLegacy(s, 'p-north'), false);
  assert.deepEqual(s.legacyChoices, ['p-north', 'p-south']);
  A.completeOperation(s, { ok: true });
  assert.equal(A.derived(s).legacyProfiles.every((x) => x.disabled === false), true);
});

test('Android: LEGACY_REPLY — отдельное активное состояние, не REPLIED', () => {
  const s = S.create('android-legacy');
  const d = A.derived(s);
  assert.equal(s.phase, 'LEGACY_REPLY');
  assert.equal(s.phase === 'REPLIED', false);
  assert.equal(d.on, true);
  assert.equal(d.circleLabel, 'Выключить');
  assert.equal(d.statusText, 'Есть ответ от старого сервера без подтверждения подлинности');
  assert.equal(d.legacyProfiles.length, 0);
});

test('Android: migration_rules_kept показывается при requiresInvitation; смешанный набор остаётся рабочим', () => {
  const s = S.create('android-mixed-invites');
  const d = A.derived(s);
  assert.equal(E.MIGRATION_RULES_KEPT,
    'Правила приложений, IP и доменов сохранены. Для подключения к профилю без доступа добавьте действующее приглашение miga2.');
  assert.equal(d.migrationRulesKept, E.MIGRATION_RULES_KEPT);
  assert.equal(d.noUsableNote, '');
  assert.equal(d.usable.length, 2);
  assert.deepEqual(d.usable.map((p) => p.id), ['p-north', 'p-south']);
  assert.equal(d.usable.some((p) => p.requiresInvitation), false);
  assert.equal(d.primary.id, 'p-north');
  assert.equal(d.showAdd, false);
  assert.equal(d.pending, false);
  assert.equal(s.profiles.some((p) => p.requiresInvitation), true);
  assert.equal(A.derived(S.create('android-connected')).migrationRulesKept, '');
});

test('Android: полностью недоступный набор — «Добавить сервер», оба текста, без HomeRouting', () => {
  const s = S.create('android-all-invites');
  const d = A.derived(s);
  assert.equal(d.usable.length, 0);
  assert.equal(d.primary, null);
  assert.equal(d.showAdd, true);
  assert.equal(d.migrationRulesKept, E.MIGRATION_RULES_KEPT);
  assert.equal(d.noUsableNote, 'Добавьте приглашение MIGA, чтобы подключиться к VPN.');
  assert.equal(d.pending, false);
  assert.equal(A.requestStart(s).type, 'navigate-add');
  assert.equal(A.derived(s).legacyProfiles.length, 0);
  const none = S.create('android-noprofiles');
  assert.equal(A.derived(none).noUsableNote, 'Добавьте приглашение MIGA, чтобы подключиться к VPN.');
  assert.equal(A.derived(none).migrationRulesKept, '');
});

test('Windows: openedProfile показывает ненадлежащий основному и скрывается для основного/отсутствующего', () => {
  let d = W.derived(S.create('win-opened'));
  assert.equal(d.primary.id, 'w-stockholm');
  assert.equal(d.openedProfileInfo.profile.id, 'w-helsinki');
  assert.equal(d.openedText, 'Открыто подключение: Хельсинки · тест');
  assert.equal(W.derived(S.create('win-opened-main')).openedProfileInfo, null);
  assert.equal(W.derived(S.create('win-opened-missing')).openedProfileInfo, null);
  assert.equal(W.derived(S.create('win-connected')).openedProfileInfo, null);
  const s = S.create('win-connected');
  assert.equal(W.setOpenedProfile(s, 'vpn:w-helsinki'), true);
  assert.equal(W.derived(s).openedProfileInfo.profile.id, 'w-helsinki');
  W.setOpenedProfile(s, 'vpn:w-stockholm');
  assert.equal(W.derived(s).openedProfileInfo, null);
  assert.equal(W.setOpenedProfile(s, 'vpn:removed'), true);
  assert.equal(W.derived(s).openedProfileInfo, null);
  W.setOpenedProfile(s, null);
  assert.equal(W.derived(s).openedProfileInfo, null);
});

test('Windows: одноимённые профили различаются по ID/key; возврат основного скрывает и снова показывает openedProfile', () => {
  const s = S.create('win-opened-same-name');
  assert.equal(s.profiles[0].name, s.profiles[1].name);
  assert.notEqual(s.profiles[0].id, s.profiles[1].id);
  assert.notEqual(W.ruleProfileKey(s.profiles[0]), W.ruleProfileKey(s.profiles[1]));
  assert.equal(W.derived(s).primary.id, 'w-same-a');
  assert.equal(W.derived(s).openedText, 'Открыто подключение: Одинаковый · тест');
  assert.equal(W.requestProfile(s, 'w-same-b'), true);
  assert.equal(s.busy, null);
  assert.equal(W.derived(s).primary.id, 'w-same-b');
  assert.equal(W.derived(s).openedProfileInfo, null);
  assert.equal(W.requestProfile(s, 'w-same-a'), true);
  assert.equal(W.derived(s).primary.id, 'w-same-a');
  assert.equal(W.derived(s).openedProfileInfo.profile.id, 'w-same-b');
});

test('Windows: openedProfile со сменой основного сохраняет черновик; очистка открытого не трогает желаемые правила', () => {
  const s = S.create('win-opened-draft');
  const draft = clone(s.desired.rulesByProfile);
  assert.equal(W.derived(s).openedProfileInfo.profile.id, 'w-helsinki');
  assert.equal(W.derived(s).pending, true);
  assert.equal(W.derived(s).applyVisible, true);
  assert.equal(W.requestProfile(s, 'w-helsinki'), true);
  assert.equal(W.derived(s).openedProfileInfo, null);
  assert.equal(W.derived(s).pending, true);
  assert.deepEqual(s.desired.rulesByProfile, draft);
  assert.equal(W.requestProfile(s, 'w-stockholm'), true);
  assert.equal(W.derived(s).openedProfileInfo.profile.id, 'w-helsinki');
  assert.equal(W.derived(s).pending, true);
  assert.deepEqual(s.desired.rulesByProfile, draft);
  const beforeEffective = clone(s.effective.rulesByProfile);
  W.setOpenedProfile(s, null);
  assert.equal(W.derived(s).openedProfileInfo, null);
  assert.deepEqual(s.effective.rulesByProfile, beforeEffective);
  assert.deepEqual(s.desired.rulesByProfile, draft);
});

finish();
