// Windows 1.4.12 — G-09 review: preview→confirm token/binding, no one-click retry, invitation eligibility without vpn_update, plan-only preview.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'admin-access', 'admin-maintenance', 'admin-owners', 'admin-removal', 'admin-conditions', 'admin-diagnostics', 'model', 'view', 'servers-view', 'admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, W = M.win1412adminmaintenance, O = M.win1412adminowners, R = M.win1412adminremoval, C = M.win1412adminconditions, SV = M.win1412serversview;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id);
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const ch = (s, kind, value, checked) => S.handleChange(s, { dataset: { change: kind }, value: value == null ? '' : value, checked: !!checked });
const modal = (s) => s.serversAdmin.modal;
const settle = (s, r, max = 10) => { let n = 0; while (r.removal.status === 'running' && n++ < max) R.advance(r, s); assert.ok(n < max); };
function openConfirm(s, r, host) { act(s, '1412-sv-admin-open', { id: r.id }); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(modal(s).purpose, 'admin-remove-miga'); const m = modal(s); ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', host || r.host); return m; }
function submitConfirmed(s, r) {
  const m = modal(s); act(s, '1412-sv-modal-submit');
  // RemoveMigaWindow (чекбокс+host) → отдельный ShowYesNo источника.
  if (modal(s) && modal(s).purpose === 'admin-remove-miga-yesno') act(s, '1412-sv-modal-submit');
  return m;
}
const card = (s, r) => { s.serversAdmin.selectedId = r.id; s.adminView = 'card'; return SV.adminTab(s); };
function setDirect(r, id, credential) {
  id = id || 'client-admin'; credential = credential || 'cred-direct-g09';
  r.directProfiles = [{ id, clientId: 'client-admin', host: r.host, hiddenFromRoutes: true, storedCredentialId: credential }];
  r.directSession = { connected: true, alive: true, profileId: id, clientId: 'client-admin', storedCredentialId: credential, initiator: 'vpn:client-admin', capabilities: { removal_preview: true, removal_receipt: true } };
}

test('SSH happy path: новый preview при открытии → confirm host/чекбокс → preview/remove → removed; очистка/сохранность; EditingOwner-пароль→install', () => {
  const s = state('servers-admin-full-dark'); const main = s.serversAdmin.records[0];
  assert.equal(R.showRemovalPlan(main), false, 'ShowRemovalPlan=false при HasConfirmedSsh'); assert.equal(card(s, main).includes('admin-removal-plan'), false); assert.equal(card(s, main).includes('admin-remove-miga'), true);
  act(s, '1412-sv-admin-action', { id: main.id, act: 'removal-plan' }); assert.ok(!modal(s));
  act(s, '1412-sv-admin-open', { id: main.id }); const settings = JSON.stringify(main.settings), tunnel = JSON.stringify(s.tunnel.profiles);
  const m = openConfirm(s, main); assert.equal(m.removalFlow, 'ssh'); assert.equal(m.removalAck, true); assert.equal(typeof m.removalToken, 'string'); assert.equal(m.removalToken.length, 64); assert.equal(main.removal.preview.token, m.removalToken); assert.equal(main.removal.preview.ownerId, 'owner-vps-full-0');
  submitConfirmed(s, main); assert.equal(modal(s), null); assert.equal(main.removal.status, 'running'); assert.equal(main.removal.stage, 'preview'); assert.match(main.removal.message, /Проверка состава установки/); assert.equal(main.removal.attempts, 1);
  R.advance(main, s); assert.equal(main.removal.stage, 'remove'); R.advance(main, s); assert.equal(main.removal.status, 'removed'); assert.equal(main.removed, true);
  assert.equal(main.showDashboard, false); assert.equal(main.showInstallation, false); assert.equal(main.siteAvailable, false); assert.equal(main.updateAvailable, false); assert.equal(main.channelLabelOverride, 'MIGA удалена с VPS'); assert.equal(main.service.running, false); assert.equal(main.service.version, '');
  assert.equal(O.hasConfirmedSsh(main), false); assert.equal(main.sshOwners.every((o) => !o.connected && !o.confirmed && !o.savedPassword && !o.bindingFingerprint), true); assert.equal(main.access.enabled, false); assert.equal(main.access.source.clients.length, 0); assert.equal(main.access.source.sessions.length, 0); assert.equal(SV.adminTab(s).includes('admin-remove-miga'), false);
  assert.match(s.serversAdmin.notice.text, /MIGA полностью удалена с VPS/); assert.match(s.serversAdmin.notice.text, /Компоненты и резервные копии MIGA удалены с сервера/); assert.equal(JSON.stringify(main.settings), settings); assert.equal(JSON.stringify(s.tunnel.profiles), tunnel);
  assert.equal(O.ownerSession(main), true); assert.equal(main.ownerEditor.mode, 'edit'); main.ownerEditor.password = 'new-secret'; assert.equal(O.saveEditor(s, main), true); assert.equal(main.removed, false); assert.equal(main.showInstallation, true); assert.equal(W.available(main, 'install'), true);
});

test('Нет one-click повтора после partial/changed/failed/unknown/not_started: retry-кнопки нет; повтор только через новый preview+confirm с host/чекбоксом, attempts растёт', () => {
  for (const outcome of ['partial', 'changed', 'failed', 'unknown', 'not_started']) {
    const s = state('servers-admin-full-dark'); const r = s.serversAdmin.records[0]; r.removal.nextOutcome = outcome;
    openConfirm(s, r); submitConfirmed(s, r); settle(s, r); assert.equal(r.removal.status, outcome); assert.equal(r.removed, false); assert.equal(r.access.enabled, true); assert.equal(s.serversAdmin.notice.kind, 'warning');
    const html = card(s, r); assert.equal(html.includes('admin-removal-retry'), false, outcome + ': прямого повтора нет'); assert.equal(html.includes('admin-removal-reopen-hint'), true); assert.equal(html.includes('admin-remove-miga'), true, outcome + ': доступно заново открыть удаление');
    const attempts = r.removal.attempts;
    act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(modal(s).purpose, 'admin-remove-miga'); assert.equal(r.removal.status, outcome, 'открытие подтверждения само по себе не запускает удаление'); assert.equal(r.removal.attempts, attempts);
    assert.equal(typeof modal(s).removalToken, 'string'); assert.equal(modal(s).removalToken.length, 64); act(s, '1412-sv-modal-cancel'); assert.equal(r.removal.attempts, attempts); assert.equal(r.removed, false); assert.equal(r.removal.preview, null);
    openConfirm(s, r); submitConfirmed(s, r); assert.equal(r.removal.status, 'running'); assert.equal(r.removal.attempts, attempts + 1); settle(s, r); assert.equal(r.removal.status, outcome);
    if (outcome === 'partial') { assert.match(r.removal.message, /Удаление не завершено\. Этап/); assert.equal(r.channelLabelOverride, 'Удаление MIGA не завершено'); }
    if (outcome === 'changed') assert.match(r.removal.message, /План изменился\. Откройте удаление снова/);
    if (outcome === 'unknown') assert.match(r.removal.message, /Результат удаления не получен/);
  }
});

test('Приглашение без vpn_update: eligible = !HasConfirmedSsh && removal_preview && removal_receipt; vpn_update=false не мешает; обратная комбинация только plan; обработчик и UI согласованы', () => {
  const s = state('servers-admin-same-name-dark'); const b = s.serversAdmin.records[1];
  assert.equal(b.access.capabilities.vpn_update, true); b.access.capabilities.vpn_update = false; assert.equal(R.canRemoveByInvitation(b), true); assert.equal(R.showRemovalPlan(b), false);
  let row = S.recordRow(s, b); assert.equal(row.canRemoveByInvitation, true); assert.equal(row.showRemovalPlan, false); let html = card(s, b); assert.equal(html.includes('admin-remove-by-invitation'), true); assert.equal(html.includes('admin-removal-plan'), false);
  const m = openConfirm(s, b); assert.equal(m.removalFlow, 'invitation'); assert.equal(b.removal.status, 'idle'); b.removal.nextOutcome = 'removed'; submitConfirmed(s, b); assert.equal(b.removal.status, 'running'); R.advance(b, s); assert.match(b.removal.message, /Ожидаем подтверждения удаления/); R.advance(b, s); assert.equal(b.removal.status, 'removed'); assert.equal(b.removed, true);
  const s2 = state('servers-admin-same-name-dark'); const p = s2.serversAdmin.records[1]; p.access.capabilities.removal_receipt = false;
  assert.equal(R.canRemoveByInvitation(p), false); assert.equal(R.showRemovalPlan(p), true); row = S.recordRow(s2, p); assert.equal(row.canRemoveByInvitation, false); assert.equal(row.showRemovalPlan, true); html = card(s2, p); assert.equal(html.includes('admin-remove-by-invitation'), false); assert.equal(html.includes('admin-removal-plan'), true);
  act(s2, '1412-sv-admin-open', { id: p.id }); act(s2, '1412-sv-admin-action', { id: p.id, act: 'remove-miga' }); assert.ok(!modal(s2)); assert.equal(p.removal.status, 'idle'); act(s2, '1412-sv-admin-action', { id: p.id, act: 'removal-plan' }); assert.equal(modal(s2).type, 'removal-plan'); assert.match(R.planView(s2, p), /Резервные копии · 3/); act(s2, '1412-sv-modal-cancel');
  p.access.capabilities.removal_receipt = true; assert.equal(R.canRemoveByInvitation(p), true); assert.equal(R.showRemovalPlan(p), false); html = card(s2, p); assert.equal(html.includes('admin-remove-by-invitation'), true); assert.equal(html.includes('admin-removal-plan'), false);
  p.access.capabilities.removal_preview = false; assert.equal(R.canRemoveByInvitation(p), false); assert.equal(R.showRemovalPlan(p), false); html = card(s2, p); assert.equal(html.includes('admin-remove-by-invitation'), false); assert.equal(html.includes('admin-removal-plan'), false); act(s2, '1412-sv-admin-action', { id: p.id, act: 'remove-miga' }); assert.ok(!modal(s2));
  p.access.capabilities.removal_preview = true; p.access.capabilities.removal_receipt = true; assert.equal(R.canRemoveByInvitation(p), true); O.ownerSession(p); p.ownerEditor.host = '203.0.113.71'; p.ownerEditor.user = 'ops'; p.ownerEditor.password = 'secret'; assert.equal(O.saveEditor(s2, p), true); assert.equal(W.hasConfirmedSsh(p), true); assert.equal(R.canRemoveByInvitation(p), false); assert.equal(R.showRemovalPlan(p), false);
});

test('Оба канала: изменение состава при открытом подтверждении меняет токен → changed без очистки/запуска; смена привязки → отказ без очистки; отмена не запускает', () => {
  for (const [id, idx, mutate] of [['servers-admin-full-dark', 0, (r) => { r.site.address = 'https://changed.example.test'; }], ['servers-admin-same-name-dark', 1, (r) => { r.site.address = 'https://changed.example.test'; }]]) {
    const s = state(id), r = s.serversAdmin.records[idx]; r.access.capabilities.removal_preview = true; r.access.capabilities.removal_receipt = true; r.access.capabilities.vpn_update = false;
    act(s, '1412-sv-admin-open', { id: r.id }); openConfirm(s, r); const oldToken = modal(s).removalToken; const before = JSON.stringify({ clients: r.access.source.clients, settings: r.settings, owners: r.sshOwners && r.sshOwners.map((o) => [o.id, o.connected, o.confirmed]) });
    mutate(r); assert.notEqual(R.planFor(r).token, oldToken); submitConfirmed(s, r); assert.equal(modal(s), null); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.equal(r.service.version, idx === 0 ? '1.4.2' : '1.4.4'); assert.equal(r.access.enabled, true); assert.equal(JSON.stringify({ clients: r.access.source.clients, settings: r.settings, owners: r.sshOwners && r.sshOwners.map((o) => [o.id, o.connected, o.confirmed]) }), before); assert.match(r.removal.message, /План изменился/);
  }
  const s = state('servers-admin-full-dark'), m = s.serversAdmin.records[0];
  act(s, '1412-sv-admin-open', { id: m.id }); openConfirm(s, m); act(s, '1412-sv-modal-cancel'); assert.equal(m.removal.preview, null); assert.equal(m.removal.status, 'idle'); assert.equal(m.removal.attempts, 0); assert.equal(m.removed, false);
  openConfirm(s, m); assert.equal(typeof modal(s).removalToken, 'string');
  for (const o of m.sshOwners) { o.connected = false; o.confirmed = false; } O.syncCard(m); assert.equal(W.hasConfirmedSsh(m), false);
  submitConfirmed(s, m); assert.equal(m.removal.status, 'changed'); assert.equal(m.removal.attempts, 0); assert.equal(m.removed, false); assert.equal(m.access.enabled, true); assert.equal(m.service.version, '1.4.2'); assert.equal(m.sshOwners.every((o) => !o.connected), true);
});

test('Живой канал и его возможности: потеря access/management/direct/VPN между preview и confirm (точный дефект) → canRemove=false/confirm false/status changed, запись цела; восстановление живого канала → новый preview/confirm работает', () => {
  const s = state('servers-admin-same-name-dark'), r = s.serversAdmin.records[1];
  assert.equal(C.activeChannel(r).kind, 'vpn'); assert.equal(R.canRemoveByInvitation(r), true);
  const p = R.preview(s, r, 'invitation'); assert.ok(p && p.token && p.token.length === 64); assert.equal(R.canRemoveByInvitation(r), true);
  const before = JSON.stringify({ clients: r.access.source.clients, sessions: r.access.source.sessions, settings: r.settings, owners: r.sshOwners, service: r.service });
  r.access.enabled = false; r.access.capabilities.management = false; r.directSession = { connected: false }; r.hasConfirmedVpn = false;
  assert.equal(C.activeChannel(r), null); assert.equal(C.activeFeatures(r), false); assert.equal(C.supports(r, 'removal_preview'), false);
  assert.equal(R.canRemoveByInvitation(r), false, 'сохранённые removal_preview/receipt без живого канала не дают права'); assert.equal(R.showRemovalPlan(r), false);
  assert.equal(R.preview(s, r, 'invitation'), null);
  assert.equal(R.confirmBegin(s, r, 'invitation', p.token), false); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false);
  assert.equal(JSON.stringify({ clients: r.access.source.clients, sessions: r.access.source.sessions, settings: r.settings, owners: r.sshOwners, service: r.service }), before, 'потеря канала не чистит записи');
  s.serversAdmin.selectedId = r.id; s.adminView = 'card'; assert.equal(S.recordRow(s, r).canRemoveByInvitation, false); assert.equal(SV.adminTab(s).includes('admin-remove-by-invitation'), false);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.ok(!modal(s), 'обработчик при потере канала не открывает подтверждение');
  // Живой VPN-канал восстановлен: сохранённые access.enabled/management=false не мешают (это не признак канала).
  r.hasConfirmedVpn = true; r.removal.nextOutcome = 'removed';
  assert.equal(R.canRemoveByInvitation(r), true); assert.equal(R.showRemovalPlan(r), false);
  const p2 = R.preview(s, r, 'invitation'); assert.ok(p2 && p2.token); assert.notEqual(p2.token, undefined);
  assert.equal(R.confirmBegin(s, r, 'invitation', p2.token), true); assert.equal(r.removal.status, 'running'); assert.equal(r.removal.attempts, 1); assert.equal(r.removed, false);
  R.advance(r, s); R.advance(r, s); assert.equal(r.removal.status, 'removed'); assert.equal(r.removed, true);
});

test('SSH: потеря canRemoveViaSsh (ShowVpsActions) при живой привязке между preview и confirm не запускает; UI/preview/confirm согласованы; восстановление capability → новый preview/confirm', () => {
  const s = state('servers-admin-full-dark'), r = s.serversAdmin.records[0];
  assert.equal(W.hasConfirmedSsh(r), true); assert.equal(R.canRemoveViaSsh(r), true); const p = R.preview(s, r, 'ssh'); assert.ok(p);
  const before = JSON.stringify({ clients: r.access.source.clients, settings: r.settings, service: r.service, owners: r.sshOwners.map((o) => [o.id, o.connected, o.confirmed, o.bindingFingerprint]) });
  r.canRemoveViaSsh = false;
  assert.equal(W.hasConfirmedSsh(r), true, 'живая привязка сохранилась'); assert.equal(R.canRemoveViaSsh(r), false, 'но canRemoveViaSsh потерян'); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(R.showRemovalPlan(r), false);
  assert.equal(R.preview(s, r, 'ssh'), null); assert.equal(R.confirmBegin(s, r, 'ssh', p.token), false); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false);
  assert.equal(JSON.stringify({ clients: r.access.source.clients, settings: r.settings, service: r.service, owners: r.sshOwners.map((o) => [o.id, o.connected, o.confirmed, o.bindingFingerprint]) }), before, 'запись/привязка/данные сохранены');
  s.serversAdmin.selectedId = r.id; s.adminView = 'card'; assert.equal(S.recordRow(s, r).canRemoveViaSsh, false); assert.equal(SV.adminTab(s).includes('admin-remove-miga'), false); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.ok(!modal(s));
  r.canRemoveViaSsh = true; assert.equal(R.canRemoveViaSsh(r), true); const p2 = R.preview(s, r, 'ssh'); assert.ok(p2); assert.equal(R.confirmBegin(s, r, 'ssh', p2.token), true); assert.equal(r.removal.status, 'running'); assert.equal(r.removal.attempts, 1); R.advance(r, s); R.advance(r, s); assert.equal(r.removal.status, 'removed'); assert.equal(s.serversAdmin.notice.kind, 'success');
});

test('Direct-session инициатива: Connected direct + caps → preview invitation; обрыв direct при оставшемся hasConfirmedVpn=true → confirm false/status changed/attempts=0, запись цела; новый preview после восстановления → removed', () => {
  const s = state('servers-admin-same-name-dark'), r = s.serversAdmin.records[1];
  r.hasConfirmedVpn = true; setDirect(r);
  act(s, '1412-sv-admin-open', { id: r.id }); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' });
  assert.equal(modal(s).purpose, 'admin-remove-miga'); assert.equal(modal(s).removalFlow, 'invitation'); assert.equal(r.removal.preview.channel.kind, 'direct'); assert.equal(r.removal.preview.channel.profileId, 'client-admin'); assert.equal(r.removal.preview.channel.initiator, 'vpn:client-admin');
  const before = JSON.stringify({ clients: r.access.source.clients, sessions: r.access.source.sessions, settings: r.settings, owners: r.sshOwners, service: r.service });
  const p = r.removal.preview; assert.ok(p);
  // Обрыв direct: hasConfirmedVpn остаётся true, capabilities остаются, но исходный канал уже VPN — не заменяет direct автоматически.
  r.directSession.connected = false; assert.equal(C.activeChannel(r).kind, 'vpn'); assert.equal(R.canRemoveByInvitation(r), true, 'VPN-канал сам по себе доступен, но это не исходный direct');
  ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit');
  assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false);
  assert.equal(modal(s), null, 'после отказа второе окно ShowYesNo не открывается'); assert.equal(JSON.stringify({ clients: r.access.source.clients, sessions: r.access.source.sessions, settings: r.settings, owners: r.sshOwners, service: r.service }), before);
  r.directSession.connected = true; act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(r.removal.preview.channel.kind, 'direct');
  ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).purpose, 'admin-remove-miga-yesno'); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'running'); assert.equal(r.removal.attempts, 1); assert.equal(r.removal.flow, 'invitation'); R.advance(r, s); R.advance(r, s); assert.equal(r.removal.status, 'removed'); assert.equal(r.removed, true);
  // Точный API-репродьюсер: preview при direct, обрыв connected=false, но VPN остаётся живым.
  const s2 = state('servers-admin-same-name-dark'), r2 = s2.serversAdmin.records[1]; r2.hasConfirmedVpn = true; setDirect(r2);
  const p2 = R.preview(s2, r2, 'invitation'); assert.equal(p2.channel.kind, 'direct'); r2.directSession.connected = false; assert.equal(C.activeChannel(r2).kind, 'vpn'); assert.equal(R.confirmBegin(s2, r2, 'invitation', p2.token), false); assert.equal(r2.removal.status, 'changed'); assert.equal(r2.removal.attempts, 0); assert.equal(r2.removed, false);
});

test('Direct-session: смена профиля и инициатора с теми же возможностями между preview и confirm → отказ без очистки; отказ не запускает; восстановление → новый preview/confirm', () => {
  for (const kind of ['profile', 'initiator']) {
    const s = state('servers-admin-same-name-dark'), r = s.serversAdmin.records[1]; r.hasConfirmedVpn = true; setDirect(r); act(s, '1412-sv-admin-open', { id: r.id }); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); const p = r.removal.preview;
    if (kind === 'profile') r.directSession.profileId = 'client-beta'; else r.directSession.initiator = 'vpn:client-beta';
    ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit');
    assert.equal(r.removal.status, 'changed', kind); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.equal(modal(s), null); assert.equal(r.access.source.clients.length > 0, true); assert.equal(r.removal.preview, null);
    if (kind === 'profile') r.directSession.profileId = 'client-admin'; else r.directSession.initiator = 'vpn:client-admin';
    act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(r.removal.preview.channel.initiator, 'vpn:client-admin'); ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'running'); assert.equal(r.removal.attempts, 1);
  }
});

test('Инициатор/профиль/ключ/HasPending/смена карточки перед отправкой: отказ без запуска и очистки; HasPending блокирует UI/preview/confirm; привязка проверяется', () => {
  const s = state('servers-admin-full-dark'), r = s.serversAdmin.records[0];
  assert.equal(R.hasPending(r), false);
  r.maintenance.pending = { id: 'pending-job', initiator: 'test' };
  assert.equal(R.hasPending(r), true); assert.equal(R.canRemoveViaSsh(r), false); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(R.showRemovalPlan(r), false); assert.equal(R.preview(s, r, 'ssh'), null);
  s.serversAdmin.selectedId = r.id; s.adminView = 'card'; assert.equal(SV.adminTab(s).includes('admin-remove-miga'), false); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.ok(!modal(s));
  r.maintenance.pending = null; assert.equal(R.canRemoveViaSsh(r), true); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(modal(s).purpose, 'admin-remove-miga'); const p = r.removal.preview; const token = modal(s).removalToken;
  r.maintenance.pending = { id: 'late-pending', initiator: 'test' }; ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.ok(!modal(s), 'HasPending перед отправкой не открывает ShowYesNo'); r.maintenance.pending = null;
  // Смена карточки
  act(s, '1412-sv-admin-open', { id: r.id }); act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); s.serversAdmin.selectedId = 'vps-install'; ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.ok(!modal(s)); s.serversAdmin.selectedId = r.id;
  // Блокировка ключа
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); r.blockedByKeyChange = true; ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); r.blockedByKeyChange = false;
  // Смена fingerprint/привязки в открытом подтверждении
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); r.fingerprint = r.fingerprint + ':changed'; r.sshOwners.forEach((o) => { o.bindingFingerprint = r.fingerprint; }); O.syncCard(r); ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'changed'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.equal(r.service.version, '1.4.2');
});

test('Приглашение: отдельно RemoveMigaWindow и следующий ShowYesNo; отмена на первом и на втором шаге не запускает; подтверждение обоих → running→removed', () => {
  const s = state('servers-admin-same-name-dark'), r = s.serversAdmin.records[1]; act(s, '1412-sv-admin-open', { id: r.id });
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); assert.equal(modal(s).purpose, 'admin-remove-miga'); assert.equal(modal(s).removalStage, 'window'); assert.match(modal(s).message, /^MIGA · 203\.0\.113\.10/); assert.match(modal(s).message, /Подключения оборвутся/); assert.equal(modal(s).removalAck, false); assert.equal(modal(s).removalHost, ''); act(s, '1412-sv-modal-cancel'); assert.equal(r.removal.preview, null); assert.equal(r.removal.status, 'idle'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit');
  assert.equal(modal(s).purpose, 'admin-remove-miga-yesno'); assert.equal(modal(s).title, 'Подтверждение удаления'); assert.equal(modal(s).message, 'Полностью удалить MIGA на 203.0.113.10? Для повторной установки понадобится SSH владельца.'); assert.equal(r.removal.status, 'idle'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.ok(r.removal.preview);
  act(s, '1412-sv-modal-cancel'); assert.equal(r.removal.preview, null); assert.equal(r.removal.status, 'idle'); assert.equal(r.removal.attempts, 0); assert.equal(r.removed, false); assert.equal(r.access.source.clients.length > 0, true);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove-miga' }); ch(s, '1412-sv-removal-ack', '', true); ch(s, '1412-sv-removal-host', r.host); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).purpose, 'admin-remove-miga-yesno'); act(s, '1412-sv-modal-submit'); assert.equal(r.removal.status, 'running'); assert.equal(r.removal.attempts, 1); assert.equal(r.removed, false); R.advance(r, s); R.advance(r, s); assert.equal(r.removal.status, 'removed'); assert.equal(r.removed, true);
  // SSH ShowYesNo имеет источник-сообщение «Восстановление потребует SSH»
  const s2 = state('servers-admin-full-dark'), m = s2.serversAdmin.records[0]; act(s2, '1412-sv-admin-open', { id: m.id }); act(s2, '1412-sv-admin-action', { id: m.id, act: 'remove-miga' }); ch(s2, '1412-sv-removal-ack', '', true); ch(s2, '1412-sv-removal-host', m.host); act(s2, '1412-sv-modal-submit'); assert.equal(modal(s2).purpose, 'admin-remove-miga-yesno'); assert.equal(modal(s2).title, 'Удаление службы'); assert.equal(modal(s2).message, 'Полностью удалить MIGA на 203.0.113.10? Восстановление потребует SSH.'); assert.equal(m.removal.status, 'idle'); act(s2, '1412-sv-modal-cancel'); assert.equal(m.removal.attempts, 0); assert.equal(m.removed, false);
});

console.log(`\nИтого G-09 полное удаление MIGA 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
