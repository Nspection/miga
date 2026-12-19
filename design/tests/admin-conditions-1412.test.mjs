// Windows 1.4.12 — G-10 (частично): условные site_transfer и server_restart/start.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'admin-access', 'admin-maintenance', 'admin-owners', 'admin-removal', 'admin-conditions', 'admin-diagnostics', 'model', 'view', 'servers-view', 'admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, C = M.win1412adminconditions, W = M.win1412adminmaintenance, O = M.win1412adminowners, SV = M.win1412serversview;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id);
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const modal = (s) => s.serversAdmin.modal;
const card = (s, r) => { s.serversAdmin.selectedId = r.id; s.adminView = 'card'; return SV.adminTab(s); };

test('site_transfer: только без подтверждённого SSH; подтверждение → передача сайта; после SSH-владельца действие исчезает; клиенты/настройки/VPN целы', () => {
  const s = state('servers-admin-same-name-dark'); const b = s.serversAdmin.records[1];
  assert.equal(b.access.capabilities.site_transfer, true); assert.equal(C.canTransferSite(b), true); assert.equal(C.canRestart(b), false);
  let html = card(s, b); assert.equal(html.includes('admin-transfer-site'), true);
  const before = JSON.stringify({ settings: b.settings, clients: b.access.source, other: s.serversAdmin.records[0] });
  act(s, '1412-sv-admin-action', { id: b.id, act: 'transfer-site' }); assert.equal(modal(s).purpose, 'site-transfer'); assert.match(modal(s).message, /Передать сайт с 203\.0\.113\.10 через приглашение MIGA\?/);
  act(s, '1412-sv-modal-cancel'); assert.equal(b.site.transferred, undefined); assert.equal(modal(s), null);
  act(s, '1412-sv-admin-action', { id: b.id, act: 'transfer-site' }); act(s, '1412-sv-modal-submit');
  assert.equal(b.site.transferred, true); assert.match(b.site.operation, /Сайт передан по приглашению MIGA/); assert.equal(s.serversAdmin.notice.text, 'Передача сайта запущена по приглашению MIGA.');
  assert.equal(JSON.stringify({ settings: b.settings, clients: b.access.source, other: s.serversAdmin.records[0] }), before);
  assert.equal(C.canTransferSite(b), true);
  assert.equal(O.ownerSession(b), true); b.ownerEditor.host = '203.0.113.70'; b.ownerEditor.user = 'ops'; b.ownerEditor.password = 'secret'; assert.equal(O.saveEditor(s, b), true);
  assert.equal(W.hasConfirmedSsh(b), true); assert.equal(C.canTransferSite(b), false); assert.equal(card(s, b).includes('admin-transfer-site'), false);
});

test('ShowRestart/start: server_restart определяется активным каналом (SSH / direct / подтверждённый VPN), не прямой проверкой SSH; parent без ActiveFeatures и без capability — недоступно', () => {
  const s = state('servers-admin-full-dark'); const r = s.serversAdmin.records[0];
  assert.equal(C.canRestart(r), false); assert.equal(card(s, r).includes('admin-restart-server'), false);
  r.access.capabilities.server_restart = true; assert.equal(C.canRestart(r), true); assert.equal(C.canStart(r), false);
  let html = card(s, r); assert.equal(html.includes('admin-restart-server'), true); assert.equal(html.includes('admin-start-service'), false);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' }); assert.equal(r.service.running, true); assert.equal(r.service.restarts, 1); assert.equal(s.serversAdmin.notice.text, 'Служба MIGA перезапущена.');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' }); assert.equal(r.service.restarts, 2);
  r.service.running = false; assert.equal(C.canRestart(r), true); assert.equal(C.canStart(r), true); html = card(s, r); assert.equal(html.includes('admin-restart-server'), true); assert.equal(html.includes('admin-start-service'), true);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'start-service' }); assert.equal(r.service.running, true); assert.equal(s.serversAdmin.notice.text, 'Служба MIGA запущена.');
  r.service.running = false; r.access.capabilities.server_restart = false; assert.equal(C.canStart(r), false); act(s, '1412-sv-admin-action', { id: r.id, act: 'start-service' }); assert.equal(r.service.running, false, 'без capability действие не выполняется');
  O.toggle(r); O.toggle(r); O.toggle(r); // все три legacy-владельца отключены
  assert.equal(W.hasConfirmedSsh(r), false); assert.equal(C.activeFeatures(r), false, 'нет SSH, direct или confirmed VPN → ActiveFeatures=null'); assert.equal(C.canRestart(r), false); assert.equal(C.canStart(r), false); assert.equal(card(s, r).includes('admin-restart-server'), false);
  const restartsBefore = r.service.restarts; act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' }); assert.equal(r.service.restarts, restartsBefore, 'без живого канала обработчик no-op');
  r.access.capabilities.server_restart = true; r.directProfiles = [{ id: 'direct-test-1', clientId: 'client-admin', host: r.host, hiddenFromRoutes: true, storedCredentialId: 'cred-direct-test-1' }]; r.directSession = { connected: true, alive: true, profileId: 'direct-test-1', clientId: 'client-admin', storedCredentialId: 'cred-direct-test-1', initiator: 'vpn:client-admin' }; assert.equal(C.activeChannel(r).kind, 'direct'); assert.equal(C.canRestart(r), true); assert.equal(card(s, r).includes('admin-restart-server'), true); act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' }); assert.equal(r.service.restarts, restartsBefore + 1);
  r.directSession = { connected: false }; assert.equal(C.activeFeatures(r), false); assert.equal(C.canRestart(r), false); r.directSession = null;
  r.hasConfirmedVpn = true; r.access.enabled = false; r.access.capabilities.management = false; r.service.running = false; assert.equal(C.activeChannel(r).kind, 'vpn'); assert.equal(C.canRestart(r), true, 'ShowRestart не требует SSH и не зависит от access.enabled/management: живой VPN-канал + capability'); assert.equal(C.canStart(r), true); assert.equal(card(s, r).includes('admin-restart-server'), true);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' }); assert.equal(r.service.restarts, restartsBefore + 2);
  r.access.capabilities.server_restart = false; assert.equal(C.activeFeatures(r), true); assert.equal(C.canRestart(r), false); assert.equal(card(s, r).includes('admin-restart-server'), false); act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' }); assert.equal(r.service.restarts, restartsBefore + 2, 'канал живой, но capability отсутствует → no-op');
  r.hasConfirmedVpn = false; assert.equal(C.activeFeatures(r), false); assert.equal(C.canRestart(r), false);
});
console.log(`\nИтого G-10 условные команды 1.4.12 (частично): ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
