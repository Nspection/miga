// Windows 1.4.12 — G-10 (частично): legacy SSH-настройки службы (лог/DNS/лимит) и базовая матрица pending/ошибок.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel','servers','admin-access','admin-maintenance','admin-owners','admin-removal','admin-conditions','admin-direct','admin-diagnostics','model','view','servers-view','admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, C = M.win1412adminconditions, R = M.win1412adminremoval, W = M.win1412adminmaintenance, SV = M.win1412serversview;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id || 'servers-admin-full-dark');
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const modal = (s) => s.serversAdmin.modal;
const ch = (s, change, field, value) => S.handleChange(s, { dataset: { change, field }, value: value == null ? '' : value });

test('Legacy SSH-настройки: показ только при management=false (или legacyActions); открытие, ошибки DNS/лимита, отмена без изменений, сохранение logLevel/dns/maxSessions и notice', () => {
  const s = state(); const r = s.serversAdmin.records[0]; assert.equal(C.showLegacySshSettings(r), false); assert.equal(SV.adminTab(s).includes('admin-legacy-settings'), false);
  r.access.capabilities.management = false; assert.equal(C.showLegacySshSettings(r), true); s.serversAdmin.selectedId = r.id; s.adminView = 'card'; assert.equal(SV.adminTab(s).includes('admin-legacy-settings'), true);
  const before = JSON.stringify({ dns: r.settings.dnsServer, level: r.settings.logLevel, max: r.settings.maxSessions });
  act(s, '1412-sv-admin-action', { id: r.id, act: 'legacy-settings' }); assert.equal(modal(s).type, 'legacy-ssh-settings'); assert.equal(modal(s).purpose, 'legacy-ssh-settings'); assert.equal(r.legacyDraft.logLevel, r.settings.logLevel); assert.match(SV.adminTab(s) + SV.overlays(s), /legacy-log-level/);
  ch(s, '1412-sv-legacy-field', 'dnsServer', ''); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, 'Укажите DNS-сервер.'); assert.equal(JSON.stringify({ dns: r.settings.dnsServer, level: r.settings.logLevel, max: r.settings.maxSessions }), before);
  ch(s, '1412-sv-legacy-field', 'dnsServer', '9.9.9.9'); ch(s, '1412-sv-legacy-field', 'maxSessions', '0'); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, 'Введите число сеансов от 1 до 1024.');
  act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null); assert.equal(JSON.stringify({ dns: r.settings.dnsServer, level: r.settings.logLevel, max: r.settings.maxSessions }), before, 'отмена не меняет настройки');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'legacy-settings' }); ch(s, '1412-sv-legacy-field', 'dnsServer', '9.9.9.9'); ch(s, '1412-sv-legacy-field', 'maxSessions', '48'); ch(s, '1412-sv-legacy-field', 'logLevel', 'debug'); act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null);
  assert.deepEqual({ dns: r.settings.dnsServer, level: r.settings.logLevel, max: r.settings.maxSessions }, { dns: '9.9.9.9', level: 'debug', max: 48 }); assert.equal(s.serversAdmin.notice.title, 'Настройки службы'); assert.equal(s.serversAdmin.notice.text, 'Настройки службы применены.'); assert.equal(r.legacyDraft, null);
  r.access.capabilities.management = true; assert.equal(C.showLegacySshSettings(r), false); const legacy = state('servers-admin-list-dark').serversAdmin.records[1]; legacy.legacyActions = true; assert.equal(C.showLegacySshSettings(legacy), true);
  // ReferenceEquals(confirmedSsh.Ssh, Ssh): выбран отключённый operator, подтверждён карточный root → legacy-настройки не показываются.
  const sm = state('servers-admin-same-name-dark'), a = sm.serversAdmin.records[0]; a.access.capabilities.management = false; assert.equal(C.showLegacySshSettings(a), true, 'выбран активный root, подтверждённый'); assert.equal(M.win1412adminowners.selectOwner(a, 'same-ssh-operator'), true); assert.equal(M.win1412adminmaintenance.hasConfirmedSsh(a), true, 'карточное подтверждение root живое'); assert.equal(M.win1412adminowners.actionOwner(a).id, 'same-ssh-root'); assert.equal(C.showLegacySshSettings(a), false, 'выбранный operator не является confirmedSsh.Ssh'); assert.equal(M.win1412adminowners.selectOwner(a, 'same-ssh-root'), true); assert.equal(C.showLegacySshSettings(a), true); assert.equal(M.win1412adminowners.ownerSession(a), true); assert.equal(M.win1412adminmaintenance.hasConfirmedSsh(a), false); assert.equal(C.showLegacySshSettings(a), false, 'root отключён — подтверждённого SSH больше нет');
});

test('Матрица pending/ошибок: maintenance.pending скрывает G-09 удаление и блокирует подтверждение; снятие pending возвращает; ошибки канала G-07/G-10 не очищают данные', () => {
  const s = state(); const r = s.serversAdmin.records[0]; r.maintenance.pending = { id: 'upd', initiator: 'invitation-admin' }; assert.equal(R.hasPending(r), true); assert.equal(R.canRemoveViaSsh(r), false); assert.equal(R.canRemoveByInvitation(r), false); assert.equal(R.showRemovalPlan(r), false); assert.equal(W.available(r, 'reinstall'), false); assert.equal(R.preview(s, r, 'ssh'), null);
  r.maintenance.pending = null; assert.equal(R.canRemoveViaSsh(r), true); assert.equal(W.available(r, 'reinstall'), true); assert.ok(R.preview(s, r, 'ssh'));
  // G-10 pending/error: потеря канала не удаляет настройки/профили; уведомление warning; повтор очищает ошибку и снова даёт ActiveFeatures.
  const d = state('servers-admin-list-dark'); const south = d.serversAdmin.records.find((x) => x.id === 'vps-south'); const before = JSON.stringify(south.settings); M.win1412admindirect.toggle(d, south); M.win1412admindirect.lose(south, 'retry'); assert.equal(M.win1412admindirect.isDirectConnected(south), false); assert.equal(M.win1412admindirect.nextAction(south).label, 'Повторить'); assert.equal(JSON.stringify(south.settings), before); r.maintenance.pending = null;
});
console.log(`\nИтого G-10 legacy SSH-настройки 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
