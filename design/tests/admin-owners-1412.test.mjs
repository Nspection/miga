// Windows 1.4.12 — G-08 review: Ssh (selected) vs SshActionServer (live connected) vs card fingerprint snapshot.
// Run: node design/tests/admin-owners-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'admin-access', 'admin-maintenance', 'admin-owners', 'admin-diagnostics', 'model', 'view', 'servers-view', 'admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, W = M.win1412adminmaintenance, O = M.win1412adminowners, D = M.win1412admindiagnostics, SV = M.win1412serversview;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id);
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const modal = (s) => s.serversAdmin.modal;
const cardHtml = (s, r) => { s.serversAdmin.selectedId = r.id; s.adminView = 'card'; return SV.adminTab(s); };
const diagHtml = (s, r) => { const old = s.adminSection; s.serversAdmin.selectedId = r.id; s.adminSection = 'diagnostics'; const html = D.view(s, r); s.adminSection = old; return html; };
const suffix = (html) => html.includes('Сервер выберет один свободный порт из диапазона.');
const advanceAll = (s, r, max = 30) => { let n = 0; while (r.maintenance.status === 'running' && n++ < max) W.advance(r, s); assert.ok(n < max); };

test('Ssh vs SshActionServer: выбираем отключённого operator, пока root подключён; OwnerSummary/действия/привязка идут от SshActionServer=root; затем отключаем root → оба отключены → выбор/исход; подтверждение operator после EditingOwner', () => {
  const s = state('servers-admin-same-name-dark'); const [a, b] = s.serversAdmin.records;
  assert.equal(a.displayName, b.displayName); assert.equal(O.owners(a).length, 2); assert.equal(a.activeOwnerId, 'same-ssh-root');
  assert.equal(a.host, '203.0.113.10'); assert.equal(a.sshUser, 'root'); assert.equal(O.actionOwner(a).id, 'same-ssh-root'); assert.equal(O.hasConfirmedSsh(a), true); assert.equal(a.sshConfirmed, true); assert.equal(a.sshConnected, true);
  const bBefore = JSON.stringify({ host: b.host, owners: b.sshOwners, access: b.access.source, settings: b.settings });
  assert.equal(select(a, 'same-ssh-operator'), true);
  // Ssh теперь operator, но SshActionServer остаётся FirstOrDefault(connected) ?? Ssh = root.
  assert.equal(a.host, '203.0.113.19'); assert.equal(a.sshUser, 'operator'); assert.equal(O.activeOwner(a).id, 'same-ssh-operator');
  assert.equal(O.actionOwner(a).id, 'same-ssh-root'); assert.equal(S.recordRow(s, a).ownerSummary, 'root@203.0.113.10:22 · подключён');
  assert.equal(O.hasConfirmedSsh(a), true, 'привязка root к fingerprint карточки живая, несмотря на выбранного отключённого'); assert.equal(a.sshConfirmed, true); assert.equal(a.sshConnected, true);
  assert.equal(cardHtml(s, a).includes('admin-reinstall-miga'), true); assert.equal(diagHtml(s, a).includes('Сервер выберет один свободный порт из диапазона.'), false); assert.equal(a.access.capabilities.ssh_diagnostics, true);
  assert.equal(JSON.stringify({ host: b.host, owners: b.sshOwners, access: b.access.source, settings: b.settings }), bBefore);
  // OwnerSession кликом по «Отключить SSH» работает с SshActionServer=root, а не с выбранным operator.
  assert.equal(O.ownerSession(a), true); assert.equal(O.actionOwner(a).connected, false);
  assert.equal(a.sshConnected, false); assert.equal(O.actionOwner(a).id, 'same-ssh-operator', 'оба отключены → SshActionServer=Ssh=operator'); assert.equal(a.host, '203.0.113.19');
  assert.equal(O.hasConfirmedSsh(a), false); assert.equal(a.sshConfirmed, false); assert.equal(S.recordRow(s, a).ownerSummary, 'operator@203.0.113.19:22 · нет сеанса');
  assert.equal(cardHtml(s, a).includes('admin-reinstall-miga'), false); assert.equal(cardHtml(s, a).includes('admin-update-miga'), false); assert.equal(diagHtml(s, a).includes('Сервер выберет один свободный порт из диапазона.'), true); assert.equal(a.access.capabilities.ssh_diagnostics, false);
  // Повторный клик: operator выбран, отключён и без сохранённого пароля → штатный EditingOwner, а не мгновенное подтверждение.
  assert.equal(O.ownerSession(a), true); assert.equal(a.ownerEditor && a.ownerEditor.mode, 'edit'); assert.equal(a.ownerEditor.id, 'same-ssh-operator'); assert.equal(a.editingOwner, true); assert.equal(O.hasConfirmedSsh(a), false);
  a.ownerEditor.password = 'secret'; assert.equal(O.saveEditor(s, a), true); assert.equal(a.editingOwner, false); assert.equal(O.actionOwner(a).id, 'same-ssh-operator'); assert.equal(O.hasConfirmedSsh(a), true);
  assert.equal(a.sshUser, 'operator'); assert.equal(a.host, '203.0.113.19'); assert.equal(cardHtml(s, a).includes('admin-reinstall-miga'), true); assert.equal(diagHtml(s, a).includes('Сервер выберет один свободный порт из диапазона.'), false);
});

test('Живая привязка к fingerprint: чужой fingerprint отключает HasConfirmedSsh/G-07/диагностику и удаление; восстановление возвращает; оба отключены → удаление недоступно', () => {
  const s = state('servers-admin-full-dark'); const main = s.serversAdmin.records[0];
  assert.equal(main.fingerprint, 'local-fp-vps-full'); assert.equal(main.ownerUsers.join(','), 'root,operator,admin'); assert.equal(O.owners(main).length, 3);
  assert.equal(main.sshConnected, true); assert.equal(O.hasConfirmedSsh(main), true); assert.equal(S.recordRow(s, main).canRemoveViaSsh, true); assert.equal(cardHtml(s, main).includes('admin-update-miga'), true);
  const fp = main.fingerprint; for (const o of O.owners(main)) o.bindingFingerprint = 'local-fp-foreign'; O.syncCard(main);
  assert.equal(O.hasConfirmedSsh(main), false); assert.equal(main.sshConfirmed, false); assert.equal(S.recordRow(s, main).canRemoveViaSsh, false); assert.equal(S.recordRow(s, main).ownerSummary.endsWith('подключён'), true);
  assert.equal(cardHtml(s, main).includes('admin-update-miga'), false); assert.equal(cardHtml(s, main).includes('admin-reinstall-miga'), false); assert.equal(suffix(diagHtml(s, main)), true); assert.equal(main.access.capabilities.ssh_diagnostics, false);
  for (const o of O.owners(main)) { o.bindingFingerprint = fp; } O.syncCard(main);
  assert.equal(O.hasConfirmedSsh(main), true); assert.equal(S.recordRow(s, main).canRemoveViaSsh, true); assert.equal(cardHtml(s, main).includes('admin-update-miga'), true); assert.equal(suffix(diagHtml(s, main)), false);
  // Все три подключены; отключаем по одному через SshActionServer (Owners ordered selected first, then connected).
  for (let i = 0; i < 3; i++) assert.equal(O.ownerSession(main), true);
  assert.equal(O.owners(main).every((o) => !o.connected), true); assert.equal(O.hasConfirmedSsh(main), false); assert.equal(S.recordRow(s, main).canRemoveViaSsh, false); assert.equal(cardHtml(s, main).includes('admin-update-miga'), false);
  assert.equal(suffix(diagHtml(s, main)), true); assert.equal(main.service.version, '1.4.2');
  // Повторный OwnerSession для отключённого root с savedPassword → toggle подключает и восстанавливает привязку.
  assert.equal(O.ownerSession(main), true); assert.equal(O.actionOwner(main).id, 'owner-vps-full-0'); assert.equal(O.hasConfirmedSsh(main), true); assert.equal(S.recordRow(s, main).canRemoveViaSsh, true);
});

test('VPN-only: OwnerSession → AddOwner (без вымышленной кнопки), пустое поле/дубликат/отмена, валидное добавление; не подтверждён → vpn_update-ветка; после EditingOwner-пароля подтверждён → SSH-ветка; pending не сбрасывается', () => {
  const s = state('servers-admin-same-name-dark'); const [a, b] = s.serversAdmin.records; const before = JSON.stringify({ settings: b.settings, clients: b.access.source, a });
  assert.equal(b.hasSsh, false); assert.equal(O.owners(b).length, 0); assert.equal(b.access.capabilities.vpn_update, true);
  assert.equal(O.ownerSession(b), true); assert.equal(b.ownerEditor.mode, 'add'); assert.equal(b.editingOwner, true); assert.equal(b.ownerEditor.host, b.host);
  b.ownerEditor.host = '203.0.113.50'; b.ownerEditor.user = ''; assert.equal(O.saveEditor(s, b), false); assert.equal(b.ownerEditor.error, 'Укажите адрес сервера и пользователя SSH.');
  b.ownerEditor.host = '203.0.113.10'; b.ownerEditor.user = 'root'; assert.equal(O.saveEditor(s, b), false); assert.equal(b.ownerEditor.error, 'Сервер с таким адресом и пользователем SSH уже есть в списке.');
  b.ownerEditor.host = '203.0.113.50'; b.ownerEditor.user = 'ops'; b.ownerEditor.password = 'x'; assert.equal(O.cancelEditor(b), true); assert.equal(b.editingOwner, false); assert.equal(b.hasSsh, false); assert.equal(O.owners(b).length, 0);
  assert.equal(JSON.stringify({ settings: b.settings, clients: b.access.source, a }), before);
  assert.equal(O.ownerSession(b), true); b.ownerEditor.host = ' 203.0.113.50 '; b.ownerEditor.user = ' ops '; assert.equal(O.saveEditor(s, b), true);
  assert.equal(O.owners(b).length, 1); assert.equal(b.hasSsh, true); assert.equal(b.host, '203.0.113.50'); assert.equal(b.sshUser, 'ops'); assert.equal(O.hasConfirmedSsh(b), false); assert.equal(b.sshConfirmed, false);
  assert.equal(JSON.stringify({ settings: b.settings, clients: b.access.source, a }), before);
  assert.equal(W.isVpnUpdate(b), true); assert.equal(cardHtml(s, b).includes('admin-update-miga'), true); assert.equal(cardHtml(s, b).includes('admin-reinstall-miga'), true); assert.equal(suffix(diagHtml(s, b)), true);
  assert.equal(O.ownerSession(b), true); assert.equal(b.ownerEditor.mode, 'edit'); assert.equal(b.editingOwner, true);
  b.ownerEditor.password = 'secret'; assert.equal(O.saveEditor(s, b), true); assert.equal(O.hasConfirmedSsh(b), true); assert.equal(b.sshConfirmed, true); assert.equal(b.sshConnected, true);
  assert.equal(W.isVpnUpdate(b), false); assert.equal(cardHtml(s, b).includes('admin-update-miga'), false); assert.equal(cardHtml(s, b).includes('admin-reinstall-miga'), true); assert.equal(suffix(diagHtml(s, b)), false); assert.equal(b.access.capabilities.ssh_diagnostics, true);
  assert.equal(JSON.stringify({ settings: b.settings, clients: b.access.source, a }), before, 'VPN-настройки/клиенты/второй VPS не изменились');
});

test('Ожидающий исход приглашения переживает добавление/EditingOwner-подтверждение и смену привязки: только «Проверить исход», затем 1.4.4; чужая запись не подменяется', () => {
  const s = state('servers-admin-same-name-dark'); const [a, b] = s.serversAdmin.records; const other = JSON.stringify(a);
  b.maintenance.nextOutcome = 'unknown';
  act(s, '1412-sv-admin-open', { id: b.id }); act(s, '1412-sv-admin-action', { id: b.id, act: 'update-miga' }); act(s, '1412-sv-modal-submit');
  advanceAll(s, b); assert.equal(b.maintenance.status, 'unknown'); const pending = JSON.stringify(b.maintenance.pending), jobId = b.maintenance.jobId;
  assert.equal(O.ownerSession(b), true); b.ownerEditor.host = '203.0.113.51'; b.ownerEditor.user = 'ops'; b.ownerEditor.password = 'secret'; assert.equal(O.saveEditor(s, b), true);
  assert.equal(O.hasConfirmedSsh(b), true); assert.equal(JSON.stringify(b.maintenance.pending), pending); assert.equal(b.maintenance.jobId, jobId); assert.equal(b.maintenance.status, 'unknown');
  let html = cardHtml(s, b); assert.equal(html.includes('admin-maintenance-check-outcome'), true); assert.equal(html.includes('admin-update-miga'), false); assert.equal(html.includes('admin-reinstall-miga'), false);
  assert.equal(suffix(diagHtml(s, b)), false); assert.equal(b.access.capabilities.ssh_diagnostics, true);
  // Меняем привязку на чужую посреди pending — статус/pending не сбрасываются, но доступность пересчитывается.
  b.sshOwners[0].bindingFingerprint = 'foreign-fp'; O.syncCard(b); assert.equal(O.hasConfirmedSsh(b), false); assert.equal(JSON.stringify(b.maintenance.pending), pending); assert.equal(b.maintenance.status, 'unknown');
  assert.equal(cardHtml(s, b).includes('admin-maintenance-check-outcome'), true); assert.equal(cardHtml(s, b).includes('admin-update-miga'), false); assert.equal(suffix(diagHtml(s, b)), true);
  b.sshOwners[0].bindingFingerprint = b.fingerprint; O.syncCard(b); assert.equal(O.hasConfirmedSsh(b), true); assert.equal(JSON.stringify(b.maintenance.pending), pending);
  act(s, '1412-sv-mnt-check-outcome', { id: b.id }); advanceAll(s, b); assert.equal(b.maintenance.status, 'done'); assert.equal(b.service.version, '1.4.4'); assert.equal(JSON.stringify(a), other);
});

function select(record, value) { return O.selectOwner(record, value); }
console.log(`\nИтого G-08 SSH-владельцы 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
