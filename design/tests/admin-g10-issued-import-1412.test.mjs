import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel','servers','exchange','exchange-view','admin-access','admin-maintenance','admin-owners','admin-removal','admin-conditions','admin-direct','admin-operations','admin-diagnostics','model','view','servers-view','admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, P = M.win1412adminoperations, X = M.win1412exchange, T = M.win1412tunnel, D = M.win1412admindirect;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id || 'servers-admin-full-dark');
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const TEXT = 'MIGA-INVITE:' + JSON.stringify({ name: 'Один и тот же текст', host: '203.0.113.91', firstPort: 10000, lastPort: 15000, profileId: '1234567890abcdef1234567890abcdef', fingerprint: 'feedfacefeedfacefeedfacefeedface', clientId: 'client-imported-text', admin: true, deviceBound: true, claim: true });
function renderedRoot(ack) { const valueEl = { dataset: { cardId: ack.cardId, issuedId: ack.issuedId }, textContent: ack.value }; const dialog = { querySelector: (sel) => sel.includes('issued-invitation-value') ? valueEl : null, getBoundingClientRect: () => ({ width: 300, height: 300 }) }; return { querySelector: (sel) => sel.includes('sv-dialog') ? dialog : null }; }
function openIssuedWithText(s, text) {
  const r = s.serversAdmin.records[0], id = 'acacacacacacacacacacacacacacacac';
  P.addPending(r, { id, scope: 'client', operation: 'add', idempotentIssuance: true, initiator: 'ssh', recoverOutcome: 'issued' });
  assert.equal(P.checkOutcome(s, r, { recover: true, openInvitation: (issued) => { s.serversAdmin.modal = { type: 'issued-invitation', cardId: r.id, issued }; return true; } }), true);
  assert.equal(P.afterRender(s, renderedRoot(r.pendingInvitationAck)), true);
  s.serversAdmin.modal.issued.value = text;
  return s.serversAdmin.modal;
}
function adminImportText(s, text, confirm = true) {
  act(s, '1412-sv-import-admin'); assert.equal(s.serversAdmin.modal.type, 'add-server');
  act(s, '1412-sv-add-method', { method: 'text' }); s.serversAdmin.modal.value = text;
  act(s, '1412-sv-modal-submit');
  if (s.serversAdmin.modal?.type === 'invitation-confirm' && confirm) act(s, '1412-sv-modal-submit');
}
function variant(patch = {}) {
  return 'MIGA-INVITE:' + JSON.stringify({ ...JSON.parse(TEXT.slice('MIGA-INVITE:'.length)), ...patch });
}
test('InvitationWindow: один диалог, отмена, сохранение скрытого доступа и повтор без дубля', () => {
  const s = state(), outer = openIssuedWithText(s, TEXT), before = structuredClone(s.tunnel);
  const count = s.serversAdmin.records.length, revision = s.configRevision || 1;
  act(s, '1412-sv-issued-op', { op: 'add' });
  const m = s.serversAdmin.modal;
  assert.equal(m.type, 'invitation-confirm'); assert.equal(m.outer, outer);
  assert.deepEqual([m.plan.addAdministration, m.plan.addVpn], [true, false]);
  act(s, '1412-sv-modal-cancel');
  assert.equal(s.serversAdmin.modal, outer); assert.deepEqual(s.tunnel, before);
  assert.equal(s.serversAdmin.records.length, count);
  act(s, '1412-sv-issued-op', { op: 'add' }); act(s, '1412-sv-modal-submit');
  assert.equal(s.serversAdmin.modal, outer); assert.equal(s.serversAdmin.notice.text, 'Доступ сохранён.');
  assert.equal(s.configRevision, revision + 1); assert.equal(s.serversAdmin.records.length, count + 1);
  assert.equal(s.serversAdmin.hiddenProfiles[0].hasAdministrativeAccess, true); assert.deepEqual(s.tunnel, before);
  act(s, '1412-sv-issued-op', { op: 'add' });
  assert.equal(s.serversAdmin.modal, outer); assert.equal(s.serversAdmin.notice.text, 'Доступ уже добавлен.');
  assert.equal(s.serversAdmin.records.length, count + 1);
});
test('Администрирование: скрытый профиль сразу сохранён, существующий VPN и черновик не изменены', () => {
  const s = state(); s.configRevision = 7; s.tunnel.profileEdits = true;
  s.tunnel.profiles[0].name = 'Посторонний черновик';
  const before = structuredClone(s.tunnel), rev = s.exchange.revision, count = s.serversAdmin.records.length;
  adminImportText(s, TEXT);
  assert.equal(s.serversAdmin.notice.text, 'Доступ сохранён.'); assert.equal(s.configRevision, 8);
  assert.deepEqual(s.tunnel, before); assert.equal(s.exchange.revision, rev);
  const rec = s.serversAdmin.records.at(-1), hp = S.findProfile(s, rec.profileInternalId);
  assert.equal(s.serversAdmin.records.length, count + 1); assert.equal(s.serversAdmin.selectedId, rec.id);
  assert.equal(hp.hiddenFromRoutes, true); assert.equal(hp.enabled, false);
  assert.equal(hp.profileId, S.parseInvitation(TEXT).profileId);
  assert.equal(T.homeProfiles(s.tunnel).includes(hp), false);
  assert.equal(T.routeClientProfiles(s.tunnel).includes(hp), false);
  adminImportText(s, TEXT);
  assert.equal(s.serversAdmin.notice.text, 'Доступ уже добавлен.'); assert.equal(s.configRevision, 8);
});
test('Отмена, битый текст, чужая привязка и конфликт ревизии не меняют доступы; повтор сохраняет один раз', () => {
  const s = state(); s.configRevision = 7;
  const before = structuredClone(s.tunnel), count = s.serversAdmin.records.length;
  adminImportText(s, TEXT, false);
  assert.equal(s.serversAdmin.modal.type, 'invitation-confirm');
  act(s, '1412-sv-modal-cancel'); assert.deepEqual(s.tunnel, before);
  adminImportText(s, 'not an invitation'); assert.ok(s.serversAdmin.modal.error);
  adminImportText(s, variant({ claim: false }));
  assert.match(s.serversAdmin.modal.error, /не подтверждён на данном устройстве/);
  s.configSaveConflict = true; adminImportText(s, TEXT);
  assert.equal(s.serversAdmin.modal.type, 'invitation-recovery');
  assert.match(s.serversAdmin.modal.message, /Настройки изменились/);
  assert.deepEqual(s.tunnel, before); assert.equal(s.serversAdmin.records.length, count); assert.equal(s.configRevision, 7);
  act(s, '1412-sv-modal-submit');
  assert.equal(s.serversAdmin.notice.text, 'Доступ сохранён.');
  assert.equal(s.serversAdmin.records.length, count + 1); assert.equal(s.configRevision, 8);
});
test('Из Администрирования одноразовое приглашение даёт управление, из Моих серверов — обе роли', () => {
  const a = state(), b = state(); adminImportText(a, TEXT);
  S.openUnifiedInvitation(b, { value: TEXT, source: 'MyServers' });
  assert.deepEqual([b.serversAdmin.modal.plan.addVpn, b.serversAdmin.modal.plan.addAdministration], [true, true]);
  act(b, '1412-sv-modal-submit');
  const visible = b.tunnel.profiles.at(-1);
  assert.equal(visible.hiddenFromRoutes, false); assert.equal(visible.enabled, false);
  assert.equal(visible.hasAdministrativeAccess, true);
  assert.equal(b.tunnel.persistedProfiles.some((p) => p.id === visible.id), true);
  assert.equal(b.serversAdmin.records.at(-1).profileInternalId, visible.id);
  assert.equal(a.serversAdmin.hiddenProfiles[0].hiddenFromRoutes, true);
  assert.equal(a.tunnel.profiles.some((p) => p.id === a.serversAdmin.hiddenProfiles[0].id), false);
});
test('Скрытый доступ: прямой сеанс, управление, завершение, повтор и отмена включения VPN', () => {
  const s = state(); adminImportText(s, TEXT);
  const r = s.serversAdmin.records.at(-1), hp = s.serversAdmin.hiddenProfiles[0]; M.win1412adminaccess.attach(r);
  assert.equal(r.hasConfirmedVpn, false); assert.equal(r.fingerprint, hp.fingerprint);
  const candidate = D.candidates(r)[0];
  assert.equal(candidate.id, hp.profileId); assert.equal(candidate.clientId, hp.clientId);
  assert.equal(candidate.storedCredentialId, hp.storedCredentialId);
  const action = (verb) => act(s, '1412-sv-admin-action', { id: r.id, act: verb });
  action('direct-session'); assert.equal(D.isDirectConnected(r), true);
  assert.equal(r.directSession.initiator, 'vpn:client-imported-text');
  assert.equal(M.win1412adminconditions.supports(r, 'server_restart'), true);
  const restarts = r.service.restarts || 0;
  action('restart-server'); assert.equal(r.service.restarts, restarts + 1);
  action('direct-session'); assert.equal(D.isDirectConnected(r), false);
  action('direct-session'); assert.equal(D.isDirectConnected(r), true); assert.equal(r.directUi.attempts, 2);
  action('connect-device');
  assert.equal(s.serversAdmin.hiddenProfiles.includes(hp), true); assert.equal(hp.hiddenFromRoutes, true);
  assert.equal(D.candidates(r).length, 0); assert.equal(T.homeProfiles(s.tunnel).some((row) => row.id === hp.id), true);
  assert.equal(N.discardNetworkDraft(s), true); assert.equal(S.findProfile(s, hp.id), hp);
  assert.equal(D.candidates(r).length, 1);
});
test('Применение включает сохранённый доступ в маршрутизацию, тот же текст не дублирует профиль', () => {
  const s = state(); adminImportText(s, TEXT);
  const r = s.serversAdmin.records.at(-1), hp = s.serversAdmin.hiddenProfiles[0];
  const count = s.serversAdmin.records.length, rev = s.configRevision;
  act(s, '1412-sv-admin-action', { id: r.id, act: 'connect-device' });
  assert.equal(s.tunnel.profileEdits, true);
  assert.equal(s.tunnel.persistedProfiles.some((row) => row.id === hp.id), false);
  adminImportText(s, TEXT); assert.equal(s.serversAdmin.notice.text, 'Доступ уже добавлен.');
  assert.equal(T.beginApply(s.tunnel), true); assert.equal(T.finishApply(s.tunnel).ok, true);
  N.rememberNetwork(s);
  assert.equal(s.serversAdmin.hiddenProfiles.length, 0);
  assert.equal(s.tunnel.persistedProfiles.find((row) => row.id === hp.id).enabled, true);
  adminImportText(s, TEXT); assert.equal(s.serversAdmin.notice.text, 'Доступ уже добавлен.');
  assert.equal(s.serversAdmin.records.length, count); assert.equal(s.configRevision, rev);
});
test('Посторонний черновик и подготовленная замена другого VPN сохранены при новом административном доступе', () => {
  const s = state(), p = s.tunnel.profiles[0];
  p.manualRuleCount = 1; s.tunnel.profileEdits = true;
  s.tunnel.pendingInvitations = { [p.id]: { fingerprint: 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', clientId: 'client-other' } };
  const before = structuredClone(s.tunnel);
  adminImportText(s, TEXT);
  assert.equal(s.serversAdmin.notice.text, 'Доступ сохранён.');
  assert.equal(s.serversAdmin.hiddenProfiles.length, 1); assert.deepEqual(s.tunnel, before);
});
test('Разные fingerprint/clientId с тем же profileId не переиспользуют запись; одинаковые host+fingerprint+clientId с другим profileId переиспользуют existing; карточка/hidden/кандидат согласованы', () => {
  const variant = (fields) => 'MIGA-INVITE:' + JSON.stringify(Object.assign({ name: 'Вариант', host: '203.0.113.91', firstPort: 10000, lastPort: 15000, profileId: '1234567890abcdef1234567890abcdef', fingerprint: 'feedfacefeedfacefeedfacefeedface', clientId: 'client-imported-text', admin: true, deviceBound: true, claim: true }, fields || {}));
  const s = state(); adminImportText(s, TEXT); const oldRec = s.serversAdmin.records[s.serversAdmin.records.length - 1], oldHp = s.serversAdmin.hiddenProfiles[0], rev1 = s.configRevision; const newFp = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
  adminImportText(s, variant({ fingerprint: newFp, name: 'Новый ключ' })); assert.equal(s.serversAdmin.hiddenProfiles.length, 2); assert.equal(s.serversAdmin.records.length, state().serversAdmin.records.length + 2); const newHp = s.serversAdmin.hiddenProfiles[1], newRec = s.serversAdmin.records[s.serversAdmin.records.length - 1]; assert.notEqual(newHp.id, oldHp.id); assert.notEqual(newHp.profileId, oldHp.profileId, 'коллизия profileId с другим ключом получает отдельный локальный профиль'); assert.equal(newHp.fingerprint, newFp); assert.equal(newHp.clientId, 'client-imported-text'); assert.equal(newRec.fingerprint, newFp); assert.equal(newRec.profileInternalId, newHp.id); assert.equal(newRec.directProfiles.length, 1); assert.equal(newRec.directProfiles[0].id, newHp.profileId); assert.equal(newRec.directProfiles[0].fingerprint, newFp); assert.equal(oldRec.fingerprint, 'feedfacefeedfacefeedfacefeedface'); assert.equal(oldHp.fingerprint, 'feedfacefeedfacefeedfacefeedface'); assert.equal(oldRec.profileInternalId, oldHp.id); assert.equal(oldRec.directProfiles[0].id, oldHp.profileId); assert.equal(s.configRevision, rev1 + 1);
  const s2 = state(); adminImportText(s2, TEXT); adminImportText(s2, variant({ clientId: 'client-other', name: 'Другой клиент' })); assert.equal(s2.serversAdmin.hiddenProfiles.length, 2); const otherHp = s2.serversAdmin.hiddenProfiles[1], otherRec = s2.serversAdmin.records[s2.serversAdmin.records.length - 1]; assert.equal(otherHp.clientId, 'client-other'); assert.notEqual(otherHp.profileId, s2.serversAdmin.hiddenProfiles[0].profileId); assert.equal(otherRec.directProfiles[0].clientId, 'client-other'); assert.equal(s2.serversAdmin.records[s2.serversAdmin.records.length - 2].directProfiles[0].clientId, 'client-imported-text');
  const s3 = state(); adminImportText(s3, TEXT); const rev3 = s3.configRevision; adminImportText(s3, variant({ profileId: 'ffffffffffffffffffffffffffffffff' })); assert.equal(s3.serversAdmin.hiddenProfiles.length, 1, 'same host+fingerprint+clientId reuses existing независимо от incoming profileId'); assert.equal(s3.serversAdmin.records.length, state().serversAdmin.records.length + 1); assert.equal(s3.serversAdmin.hiddenProfiles[0].profileId, '1234567890abcdef1234567890abcdef'); assert.equal(s3.serversAdmin.records[s3.serversAdmin.records.length - 1].directProfiles[0].id, '1234567890abcdef1234567890abcdef'); assert.equal(s3.serversAdmin.records[s3.serversAdmin.records.length - 1].fingerprint, 'feedfacefeedfacefeedfacefeedface'); assert.equal(s3.configRevision, rev3);
});
test('replaceObsolete: удаляет только AdministrationOnly-профиль с тем же host и другим fingerprint, совпадающими портами, без pending/active/rules; защищённые профили не удаляются', () => {
  const pbase = S.parseInvitation(TEXT), pnew = S.parseInvitation('MIGA-INVITE:' + JSON.stringify({ name: 'Новый ключ', host: pbase.host, firstPort: 10000, lastPort: 15000, profileId: pbase.profileId, fingerprint: 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', clientId: pbase.clientId, admin: true, deviceBound: true, claim: true }));
  const s = state(); S.importAdministrativeInvitationProfile(s, pbase); const oldHp = s.serversAdmin.hiddenProfiles[0], oldRec = s.serversAdmin.records[s.serversAdmin.records.length - 1]; assert.equal(oldHp.fingerprint, pbase.fingerprint); let r = S.importAdministrativeInvitationProfile(s, pnew, { replaceObsolete: true }); assert.equal(r.ok, true); assert.deepEqual(r.obsolete, [oldHp.profileId]); assert.equal(s.serversAdmin.hiddenProfiles.length, 1); assert.notEqual(s.serversAdmin.hiddenProfiles[0].fingerprint, oldHp.fingerprint); assert.equal(s.serversAdmin.records.some((x) => x.id === oldRec.id), false); assert.equal(s.serversAdmin.records[s.serversAdmin.records.length - 1].fingerprint, pnew.fingerprint); assert.equal(s.serversAdmin.records[s.serversAdmin.records.length - 1].directProfiles[0].fingerprint, pnew.fingerprint);
  const fresh = () => { const x = state(); S.importAdministrativeInvitationProfile(x, pbase); return { x, hp: x.serversAdmin.hiddenProfiles[0], rec: x.serversAdmin.records[x.serversAdmin.records.length - 1] }; };
  { const { x, hp } = fresh(); r = S.importAdministrativeInvitationProfile(x, pnew, { replaceObsolete: false }); assert.equal(r.obsolete.length, 0); assert.equal(x.serversAdmin.hiddenProfiles.length, 2); }
  { const { x, hp } = fresh(); hp.manualRuleCount = 1; hp.manualRules.apps = ['telegram.exe']; r = S.importAdministrativeInvitationProfile(x, pnew, { replaceObsolete: true }); assert.equal(x.serversAdmin.hiddenProfiles.includes(hp), true, 'rules защищает от obsolete'); assert.deepEqual(x.serversAdmin.hiddenProfiles.length, 2); }
  { const { x, hp } = fresh(); x.tunnel.splitPrimaryServerId = hp.id; r = S.importAdministrativeInvitationProfile(x, pnew, { replaceObsolete: true }); assert.equal(x.serversAdmin.hiddenProfiles.includes(hp), true, 'active primary защищён'); assert.equal(x.serversAdmin.hiddenProfiles.length, 2); }
  { const { x, hp } = fresh(); hp.controlPortsEnd = 16000; r = S.importAdministrativeInvitationProfile(x, pnew, { replaceObsolete: true }); assert.equal(x.serversAdmin.hiddenProfiles.includes(hp), true, 'порты не совпадают — не obsolete'); assert.equal(x.serversAdmin.hiddenProfiles.length, 2); }
  { const { x, hp } = fresh(); x.tunnel.pendingInvitations = { [hp.profileId]: { fingerprint: pbase.fingerprint, clientId: pbase.clientId } }; r = S.importAdministrativeInvitationProfile(x, pnew, { replaceObsolete: true }); assert.equal(x.serversAdmin.hiddenProfiles.includes(hp), true, 'pending invitation защищает'); assert.equal(x.serversAdmin.hiddenProfiles.length, 2); }
  { const { x, hp } = fresh(); hp.enabled = true; hp.hiddenFromRoutes = false; r = S.importAdministrativeInvitationProfile(x, pnew, { replaceObsolete: true }); assert.equal(x.serversAdmin.hiddenProfiles.includes(hp), true, 'не AdministrationOnly — не obsolete'); assert.equal(x.serversAdmin.hiddenProfiles.length, 2); }
});
console.log(`\nИтого G-10 issued invitation import 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
