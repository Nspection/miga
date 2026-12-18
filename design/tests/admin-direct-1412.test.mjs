// Windows 1.4.12 — G-10: прямой сеанс MIGA, NextAction, восстановление управления, повтор, очистка при смене карточки.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel','servers','admin-access','admin-maintenance','admin-owners','admin-removal','admin-conditions','admin-direct','admin-diagnostics','model','view','servers-view','admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, W = M.win1412adminmaintenance, O = M.win1412adminowners, R = M.win1412adminremoval, C = M.win1412adminconditions, D = M.win1412admindirect, SV = M.win1412serversview;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id || 'servers-admin-list-dark');
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const card = (s, r) => { s.serversAdmin.selectedId = r.id; s.adminView = 'card'; return SV.adminTab(s); };

test('Обычный список: Юг имеет скрытый профиль-приглашение; до сеанса CanStartDirectSession/ShowDirectSession/DirectSessionAction, старт по кнопке открывает MIGA-управление и G-07/G-09; стоп завершает и возвращает NextAction', () => {
  const s = state(); const r = s.serversAdmin.records.find((x) => x.id === 'vps-south');
  assert.equal(r.hasSsh, true); assert.equal(r.sshConnected, false); assert.equal(r.hasConfirmedVpn, false); assert.equal(D.candidates(r).length, 1);
  assert.equal(D.canStartDirectSession(r), true); assert.equal(D.showDirectSession(r), true); assert.equal(D.directSessionAction(r), 'Подключиться по MIGA'); assert.equal(D.isDirectConnected(r), false);
  act(s, '1412-sv-admin-open', { id: r.id }); let html = SV.adminTab(s); assert.equal(html.includes('admin-direct-session'), true); assert.match(html, /Подключиться по MIGA/);
  assert.equal(D.toggle(s, r), true); assert.equal(D.isDirectConnected(r), true); assert.equal(r.showDashboard, true); assert.equal(r.directSession.profileId, 'direct-south-1'); assert.equal(r.directSession.initiator, 'vpn:client-admin'); assert.equal(D.directSessionAction(r), 'Отключить MIGA');
  assert.equal(C.activeChannel(r).kind, 'direct'); assert.equal(C.supports(r, 'vpn_update'), true); assert.equal(W.isVpnUpdate(r), true); assert.equal(W.available(r, 'update'), true); assert.equal(R.canRemoveByInvitation(r), true);
  html = SV.adminTab(s); assert.equal(html.includes('admin-update-miga'), true); assert.equal(html.includes('admin-remove-by-invitation'), true); assert.equal(html.includes('admin-start-service') || html.includes('admin-remove-by-invitation'), true);
  assert.equal(D.offerNextAction(r), false);
  assert.equal(D.toggle(s, r), true); assert.equal(D.isDirectConnected(r), false); assert.equal(r.showDashboard, false); assert.equal(C.activeChannel(r), null); assert.equal(W.isVpnUpdate(r), false); assert.equal(W.available(r, 'update'), false); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(R.showRemovalPlan(r), false);
  assert.equal(D.directSessionAction(r), 'Подключиться по MIGA'); assert.equal(D.offerNextAction(r), true); assert.equal(D.nextAction(r).label, 'Повторить'); html = SV.adminTab(s); assert.equal(html.includes('admin-direct-session'), true); assert.equal(html.includes('admin-next-action'), true); assert.equal(html.includes('admin-update-miga'), false); assert.equal(html.includes('admin-remove-by-invitation'), false);
});

test('NextAction: после потери direct-канала «Повторить» и «Восстановить управление» реально переоткрывают сеанс; notice/attempts; без профиля повтор не удаётся; OfferNextAction скрыт при ShowDashboard/ShowInstallation', () => {
  const s = state(); const r = s.serversAdmin.records.find((x) => x.id === 'vps-south'); D.toggle(s, r); assert.equal(D.isDirectConnected(r), true);
  assert.equal(D.lose(r, 'retry'), true); assert.equal(D.isDirectConnected(r), false); assert.equal(r.showDashboard, false); assert.equal(D.offerNextAction(r), true); assert.equal(D.nextAction(r).label, 'Повторить'); assert.equal(D.continueAccess(s, r), true); assert.equal(D.isDirectConnected(r), true); assert.equal(r.channelLost, false); assert.equal(r.recoveryRequired, false); assert.equal(s.serversAdmin.notice.text, 'Повтор выполнен. Сеанс MIGA открыт.'); assert.equal(r.directUi.attempts, 2); assert.equal(D.nextAction(r).label, 'Повторить'); assert.equal(D.offerNextAction(r), false);
  assert.equal(D.lose(r, 'recover'), true); assert.equal(r.showDashboard, false); assert.equal(r.channelLost, false); assert.equal(r.recoveryRequired, true); assert.equal(D.nextAction(r).label, 'Восстановить управление'); assert.equal(D.offerNextAction(r), true);
  assert.equal(D.continueAccess(s, r), true); assert.equal(D.isDirectConnected(r), true); assert.equal(r.recoveryRequired, false); assert.equal(s.serversAdmin.notice.title, 'Восстановление управления'); assert.equal(s.serversAdmin.notice.text, 'Управление восстановлено. Сеанс MIGA открыт.'); assert.equal(r.directUi.attempts, 3); assert.equal(D.offerNextAction(r), false);
  const q = state(); const z = q.serversAdmin.records.find((x) => x.id === 'vps-south'); D.toggle(q, z); D.lose(z, 'retry'); z.directProfiles = []; assert.equal(D.canStartDirectSession(z), false); assert.equal(D.continueAccess(q, z), false); assert.equal(q.serversAdmin.notice.kind, 'warning'); assert.equal(D.isDirectConnected(z), false);
  z.showInstallation = true; z.showDashboard = false; assert.equal(D.offerNextAction(z), false); z.showInstallation = false; z.showDashboard = true; assert.equal(D.offerNextAction(z), false);
});

test('Очистка привязок: уход на другую карточку/назад сбрасывает directSession и зависимые G-07/G-09/NextAction; ключ блокирует; повторный сеанс возможен', () => {
  const s = state(); const r = s.serversAdmin.records.find((x) => x.id === 'vps-south'); act(s, '1412-sv-admin-open', { id: r.id }); D.toggle(s, r); assert.equal(D.isDirectConnected(r), true);
  act(s, '1412-sv-admin-open', { id: 'vps-west' }); assert.equal(r.directSession, null); assert.equal(r.showDashboard, false); assert.equal(C.activeChannel(r), null); assert.equal(W.isVpnUpdate(r), false); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(s.serversAdmin.selectedId, 'vps-west'); assert.equal(S.recordRow(s, r).showDashboard, false);
  act(s, '1412-sv-admin-open', { id: r.id }); assert.equal(D.canStartDirectSession(r), true); D.toggle(s, r); assert.equal(D.isDirectConnected(r), true); S.adminBack(s); assert.equal(r.directSession, null); assert.equal(r.showDashboard, false); assert.equal(D.offerNextAction(r), true);
  act(s, '1412-sv-admin-open', { id: r.id }); D.toggle(s, r); assert.equal(D.isDirectConnected(r), true);
  // Та же карточка не сбрасывает привязку, другая — сбрасывает; ключ блокирует новый сеанс.
  D.releaseOnCardChange(s, r.id); assert.equal(D.isDirectConnected(r), true);
  r.blockedByKeyChange = true; assert.equal(D.toggle(s, r), false); assert.equal(D.canStartDirectSession(r), false); r.blockedByKeyChange = false; assert.equal(D.toggle(s, r), true, 'после снятия блокировки можно подключиться снова');
});
test('Единый IsDirectConnected: alive=false (connected ещё true) снимает direct-канал и права G-07/G-09/G-10; смена credential, скрытости/включённости/удаление профиля — тоже; клиент access не подменяет профиль; восстановление → true', () => {
  const s = state(), r = s.serversAdmin.records.find((x) => x.id === 'vps-south'); D.toggle(s, r); assert.equal(D.isDirectConnected(r), true); assert.equal(C.activeChannel(r).kind, 'direct');
  const clients = r.access.source.clients.slice(); r.access.source.clients = []; assert.equal(D.isDirectConnected(r), true, 'членство в card.Profiles (directProfiles) не подменяется access.source.clients'); r.access.source.clients = clients;
  r.directSession.alive = false; assert.equal(r.directSession.connected, true); assert.equal(D.isDirectConnected(r), false); assert.equal(C.activeChannel(r), null); assert.equal(W.isVpnUpdate(r), false); assert.equal(W.available(r, 'update'), false); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(R.showRemovalPlan(r), false); assert.equal(C.canRestart(r), false); assert.equal(C.canStart(r), false); assert.equal(C.canTransferSite(r), false); assert.equal(R.preview(s, r, 'invitation'), null);
  r.directSession.alive = true; assert.equal(D.isDirectConnected(r), true);
  const cred = r.directProfiles[0].storedCredentialId; r.directProfiles[0].storedCredentialId = 'changed-cred'; assert.equal(D.isDirectConnected(r), false); assert.equal(C.activeChannel(r), null); r.directProfiles[0].storedCredentialId = cred; assert.equal(D.isDirectConnected(r), true);
  r.directSession.storedCredentialId = 'foreign'; assert.equal(D.isDirectConnected(r), false); r.directSession.storedCredentialId = cred; assert.equal(D.isDirectConnected(r), true);
  r.directProfiles[0].hiddenFromRoutes = false; assert.equal(D.isDirectConnected(r), false); assert.equal(C.activeChannel(r), null); r.directProfiles[0].hiddenFromRoutes = true; assert.equal(D.isDirectConnected(r), true);
  r.directProfiles[0].enabled = false; assert.equal(D.isDirectConnected(r), true, 'источник требует HiddenFromRoutes, не Enabled: скрытый административный профиль обычно Enabled=false'); assert.equal(D.candidates(r).length, 1); r.directProfiles[0].enabled = true; assert.equal(D.isDirectConnected(r), true);
  const saved = r.directProfiles.slice(); r.directProfiles = []; assert.equal(D.isDirectConnected(r), false); assert.equal(C.activeChannel(r), null); r.directProfiles = saved; assert.equal(D.isDirectConnected(r), true);
  r.directProfiles = undefined; assert.equal(D.isDirectConnected(r), false); assert.equal(W.isVpnUpdate(r), false); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(C.activeChannel(r), null); r.directProfiles = null; assert.equal(D.isDirectConnected(r), false); assert.equal(C.activeChannel(r), null); r.directProfiles = saved; assert.equal(D.isDirectConnected(r), true);
});
test('Потеря alive при открытом confirm G-09: preview direct → alive=false → confirm не запускает и не чистит; затем lose retry → NextAction Повторить → клик открывает новый direct → новый preview работает', () => {
  const s = state(), r = s.serversAdmin.records.find((x) => x.id === 'vps-south'); act(s, '1412-sv-admin-open', { id: r.id }); D.toggle(s, r); assert.equal(R.canRemoveByInvitation(r), true); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(s.serversAdmin.modal.purpose, 'admin-remove-miga'); assert.equal(r.removal.preview.channel.kind, 'direct');
  const clients = r.access.source.clients.length; r.directSession.alive = false; S.handleChange(s, { dataset: { change: '1412-sv-removal-ack' }, checked: true }); S.handleChange(s, { dataset: { change: '1412-sv-removal-host' }, value: r.host }); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.equal(r.access.source.clients.length, clients); assert.ok(!s.serversAdmin.modal);
  assert.equal(D.lose(r, 'retry'), true); assert.equal(D.nextAction(r).label, 'Повторить'); assert.equal(D.continueAccess(s, r), true); assert.equal(D.isDirectConnected(r), true); assert.equal(C.activeChannel(r).kind, 'direct'); assert.equal(R.canRemoveByInvitation(r), true); const p = R.preview(s, r, 'invitation'); assert.ok(p && p.channel.kind === 'direct'); r.removal.preview = null;
});
console.log(`\nИтого G-10 прямой сеанс/NextAction 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
