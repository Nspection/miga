// Cross-screen draft flags: rename / route / settings / failed apply / retry. Run: node design/tests/cross-dirty-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/routing.js');
require('../src/win1412/settings.js');
require('../src/win1412/model.js');
const { win1412model: N, win1412servers: S, win1412routing: R, win1412settings: P, win1412tunnel: T } = globalThis.MigaDesign;
const results = [];
function test(name, fn) { try { fn(); results.push({ name, status: 'PASS' }); } catch (e) { results.push({ name, status: 'FAIL', error: e.stack || String(e) }); } }
function finish() { const failed = results.filter((r) => r.status === 'FAIL'); for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`); console.log(`\nИтого межэкранный черновик 1.4.12: ${results.length - failed.length}/${results.length} PASS`); if (failed.length) process.exitCode = 1; }
const act = (s, a, dataset) => R.handleAction(s, a, { dataset: dataset || {} });
const rename = (s, name) => { const p = s.tunnel.profiles[0]; S.handleAction(s, '1412-sv-vpn-action', { dataset: { id: p.id, act: 'rename' } }); s.serversAdmin.modal.value = name; S.handleAction(s, '1412-sv-modal-submit', { dataset: {} }); };
const routeEnabled = (s, checked) => R.handleChange(s, { dataset: { change: '1412-rt-enabled', id: s.routes.lists[0].id }, checked });
const mss = (s, value) => P.handleChange(s, { dataset: { change: '1412-pref-mss' }, value });
const dns = (s, checked) => P.handleChange(s, { dataset: { change: '1412-pref-dns' }, checked });

test('Репро владельца: rename → route flag off/on → имя сохранено сразу, сетевой черновик пуст', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  rename(s, 'Другой сервер'); assert.equal(N.windowTitle(s), 'MIGA'); assert.equal(s.tunnel.persistedProfiles[0].name,'Другой сервер');
  routeEnabled(s, !initial); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  routeEnabled(s, initial); assert.equal(N.windowTitle(s), 'MIGA'); assert.equal(s.tunnel.profiles[0].name, 'Другой сервер');
  assert.equal(s.routes.dirty, false); assert.equal(s.tunnel.profileEdits, false);
});

test('rename → MSS 1460 → MSS 1400: имя сохраняется, черновик пуст', () => {
  const s = N.createState('servers-dark'); rename(s, 'Другой сервер');
  mss(s, '1460'); assert.equal(s.preferences.dirty, true); mss(s, '1400'); assert.equal(s.preferences.dirty, false);
  assert.equal(s.tunnel.profileEdits, false); assert.equal(N.windowTitle(s), 'MIGA'); assert.equal(s.tunnel.persistedProfiles[0].name,'Другой сервер');
});

test('Перестановка «маршрут → MSS → маршрут обратно → MSS обратно» снимает dirty только когда оба возвращены', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  routeEnabled(s, !initial); mss(s, '1460'); assert.equal(s.tunnel.profileEdits, true);
  routeEnabled(s, initial); assert.equal(s.routes.dirty, false); assert.equal(s.preferences.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  mss(s, '1400'); assert.equal(s.preferences.dirty, false); assert.equal(s.tunnel.profileEdits, false); assert.equal(N.windowTitle(s), 'MIGA');
});

test('Перестановка «MSS → маршрут → MSS обратно → маршрут обратно» сохраняет dirty, пока маршрут изменён', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  mss(s, '1460'); routeEnabled(s, !initial);
  mss(s, '1400'); assert.equal(s.preferences.dirty, false); assert.equal(s.routes.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  routeEnabled(s, initial); assert.equal(s.routes.dirty, false); assert.equal(s.tunnel.profileEdits, false);
});

test('Отмена только одной правки (ошибка ввода MSS) не задевает маршрут; сброс одной категории оставляет другую', () => {
  const s = N.createState('servers-dark'); const initial = s.routes.lists[0].enabled;
  routeEnabled(s, !initial);
  mss(s, 'bad'); assert.equal(s.preferences.mssError.length > 0, true); assert.equal(s.tunnel.profileEdits, true);
  mss(s, '1400'); assert.equal(s.preferences.mssError, ''); assert.equal(s.preferences.dirty, false); assert.equal(s.routes.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  routeEnabled(s, initial); assert.equal(s.tunnel.profileEdits, false);
});

test('Ошибка применения сохраняет изменения; повтор после успеха фиксирует applied и снимает dirty', () => {
  const s = N.createState('servers-dark'); const t = s.tunnel; const initial = s.routes.lists[0].enabled;
  routeEnabled(s, !initial); assert.equal(N.windowTitle(s), 'MIGA (изменено)'); const appliedBefore = JSON.stringify(s.routes.applied);
  t.stand.applyOutcome = 'error'; assert.equal(T.beginApply(t), true); const failed = T.finishApply(t);
  assert.equal(failed.ok, false); assert.equal(t.profileEdits, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)'); assert.equal(JSON.stringify(s.routes.applied), appliedBefore);
  t.stand.applyOutcome = 'success'; assert.equal(T.beginApply(t), true); const ok = T.finishApply(t); assert.equal(ok.ok, true);
  R.apply(s); P.apply(s); N.rememberNetwork(s);
  assert.equal(t.profileEdits, false); assert.equal(s.routes.dirty, false); assert.equal(JSON.stringify(s.routes.applied), JSON.stringify(s.routes.lists)); assert.equal(N.windowTitle(s), 'MIGA');
});

test('После успешного apply новая правка снова включает dirty, повторный возврат её снимает', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  routeEnabled(s, !initial); const t = s.tunnel; T.beginApply(t); T.finishApply(t); R.apply(s); P.apply(s); N.rememberNetwork(s);
  assert.equal(s.tunnel.profileEdits, false);
  routeEnabled(s, initial); assert.equal(s.routes.dirty, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  routeEnabled(s, !initial); assert.equal(s.routes.dirty, false); assert.equal(N.windowTitle(s), 'MIGA');
});

test('Сохранение при закрытии не перезаписывает действующий VPN-доступ в обход применения', () => {
  const s = N.createState('servers-dark');
  const t = s.tunnel;
  const profile = t.profiles[0];
  const saved = structuredClone(t.persistedProfiles);
  const prefix = 'MIGA-INVITE:';
  const sample = S.sampleInvitation('vpn', s, profile);
  const replacement = { ...JSON.parse(sample.slice(prefix.length)), clientId: 'client-vpn-replacement' };
  S.openUnifiedInvitation(s, { value: prefix + JSON.stringify(replacement), source: 'MyServers', choice: profile.id });
  assert.equal(s.serversAdmin.modal.plan.deferred, true);
  S.handleAction(s, '1412-sv-modal-submit', { dataset: {} });
  assert.equal(t.pendingInvitations[profile.id].clientId, replacement.clientId);
  assert.match(N.saveWithoutRestartBlock(s), /Для замены VPN-доступа/);
  assert.equal(N.saveWithoutRestart(s), false);
  assert.deepEqual(t.persistedProfiles, saved);
  assert.equal(t.pendingInvitations[profile.id].clientId, replacement.clientId);
  assert.equal(N.discardNetworkDraft(s), true);
  assert.deepEqual(t.pendingInvitations, {});
  assert.deepEqual(t.profiles, saved);
});

test('Сохранение исходного DNS при закрытии снимает ожидание ранее сохранённого DNS', () => {
  const s = N.createState('settings-small-dark');
  const applied = s.tunnel.appliedSettings.dns;
  dns(s, !applied);
  assert.equal(N.saveWithoutRestart(s), true);
  assert.equal(s.preferences.saved.dns, !applied);
  assert.equal(s.tunnel.appliedSettings.dns, applied);
  assert.equal(N.pendingInfo(s).saved.length, 1);
  dns(s, applied);
  assert.equal(N.saveWithoutRestart(s), true);
  assert.equal(s.preferences.saved.dns, applied);
  assert.deepEqual(N.pendingInfo(s).lines, []);
  assert.equal(N.canSidebarApply(s), false);
});

test('Сохранённый режим правил остаётся в ожидании применения, даже если состав списков не менялся', () => {
  const s = N.createState('settings-small-dark');
  assert.equal(s.tunnel.appliedRoutingLibrary, true);
  P.handleChange(s, { dataset: { change: '1412-pref-library' }, checked: false });
  P.handleAction(s, '1412-pref-modal-confirm', { dataset: {} });
  assert.equal(N.saveWithoutRestart(s), true);
  assert.equal(s.tunnel.persistedLibrary.usingRoutingLibrary, false);
  assert.equal(s.tunnel.appliedRoutingLibrary, true);
  assert.deepEqual(N.pendingInfo(s).saved, ['Режим правил маршрутизации ожидает применения']);
  assert.equal(N.canSidebarApply(s), true);
  assert.equal(T.beginApply(s.tunnel, true), true);
  assert.equal(T.finishApply(s.tunnel).ok, true);
  N.rememberNetwork(s);
  assert.deepEqual(N.pendingInfo(s).lines, []);
});

test('Отмена и сохранение с порожним списком обновлений портов не ломают замену старого доступа', () => {
  const invitation = (fingerprint) => S.parseInvitation('MIGA-INVITE:' + JSON.stringify({
    name: 'Профиль администрирования', host: '203.0.113.88', firstPort: 10000, lastPort: 15000,
    profileId: 'd'.repeat(32), clientId: 'client-admin', fingerprint, admin: true, deviceBound: true, claim: true
  }));
  for (const close of [N.discardNetworkDraft, N.saveWithoutRestart]) {
    const s = N.createState('settings-small-dark');
    const original = invitation('a'.repeat(32));
    assert.equal(S.importAdministrativeInvitationProfile(s, original).ok, true);
    dns(s, false);
    assert.equal(close(s), true);
    assert.deepEqual(s.tunnel.pendingPortUpdates, []);
    const replacement = S.importAdministrativeInvitationProfile(s, invitation('b'.repeat(32)), { replaceObsolete: true });
    assert.equal(replacement.ok, true);
    assert.deepEqual(replacement.obsolete, [original.profileId]);
  }
});

finish();
