// Windows «Серверы» 1.4.12 source-behaviour checks. Run: node design/tests/servers-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));
require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/download-site.js');
require('../src/win1412/admin-maintenance.js');
require('../src/win1412/model.js');
const N = globalThis.MigaDesign.win1412model;
const T = globalThis.MigaDesign.win1412tunnel;
const S = globalThis.MigaDesign.win1412servers;
const WM = globalThis.MigaDesign.win1412adminmaintenance;
const results = [];
function test(name, fn) {
  try { fn(); results.push({ name, status: 'PASS' }); }
  catch (error) { results.push({ name, status: 'FAIL', error: error.stack || String(error) }); }
}
function finish() {
  const failed = results.filter((r) => r.status === 'FAIL');
  for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`);
  console.log(`\nИтого Серверы 1.4.12: ${results.length - failed.length}/${results.length} PASS`);
  const out = { generatedAt: new Date().toISOString(), version: '1.4.12', commit: N.COMMIT, file: 'servers-1412.test.mjs', passed: results.length - failed.length, total: results.length, results };
  fs.mkdirSync(path.join(here, '..', 'verification', '1.4.12'), { recursive: true });
  fs.writeFileSync(path.join(here, '..', 'verification', '1.4.12', 'servers-model-report.json'), JSON.stringify(out, null, 2));
  if (failed.length) process.exitCode = 1;
}
const state = (id) => N.createState(id);
const act = (s, action, data) => S.handleAction(s, action, { dataset: data || {} });
const change = (s, kind, data, checked) => S.handleChange(s, { dataset: Object.assign({ change: kind }, data || {}), checked: !!checked });
const modal = (s) => s.serversAdmin.modal;
const token = (extra) => 'MIGA-INVITE:' + JSON.stringify(Object.assign({
  name: 'Импортированный узел', host: '203.0.113.91', firstPort: 10000, lastPort: 15000,
  profileId: S.makeHex('server-test-' + Math.random()), admin: false, deviceBound: false
}, extra || {}));
function previewImport(s, target = 1000) {
  assert.equal(modal(s).type, 'import-preview');
  if (target != null) S.handleChange(s, { dataset: { change: '1412-sv-import-target' }, value: String(target) });
  act(s, '1412-sv-import-review');
  assert.ok(modal(s).preview, 'после «Предпросмотр» должна быть готова цель импорта');
  return modal(s);
}
const packageToken = (rules) => 'MIGA-PACKAGE:' + JSON.stringify({
  version: 1, platform: 'windows', packageId: 'pkg-test',
  servers: [Object.assign({ id: 'pkg-row', name: 'Пакет правил', host: '203.0.113.120', firstPort: 10000, lastPort: 15000 }, rules || {})]
});
function openVpn(s) { act(s, '1412-sv-vpn-action', { id: s.tunnel.profiles[0].id, act: 'invitation' }); }

test('Каталог: добавлены серверные сценарии; по умолчанию две строки «Моих серверов» и два сохранённых VPS', () => {
  const ids = N.SCENARIOS.map((x) => x.id);
  assert.ok(ids.includes('servers-admin-list-dark'));
  assert.ok(ids.includes('servers-admin-same-name-dark'));
  assert.ok(ids.includes('servers-same-name-dark'));
  assert.ok(ids.includes('servers-empty-admin-dark'));
  assert.ok(ids.includes('servers-empty-vpn-dark'));
  const s = state('servers-dark');
  assert.equal(s.section, 'servers'); assert.equal(s.serversTab, 'vpn'); assert.equal(s.serversAdmin.records.length, 3);
});

test('Мои серверы: RouteClientProfiles включает RequiresInvitation, скрытые скрыты; строки, статусы и доступность', () => {
  let s = state('servers-dark');
  assert.deepEqual(T.routeClientProfiles(s.tunnel).map((p) => p.id), ['profile-stockholm', 'profile-helsinki']);
  let row = S.profileRow(s, s.tunnel.profiles[0]);
  assert.equal(row.canShare, true); assert.equal(row.invitationTitle, 'Изменить приглашение');
  assert.equal(row.status, 'Подключение не проверено'); assert.equal(row.canManage, true); assert.equal(row.managementEnabled, true);
  s.tunnel.profiles[0].enabled = false;
  assert.equal(S.profileRow(s, s.tunnel.profiles[0]).status, 'Подключение отключено в настройках');
  s.tunnel.profiles[0].enabled = true; s.tunnel.profiles[0].hiddenFromRoutes = true;
  assert.equal(T.routeClientProfiles(s.tunnel).length, 1);
  s = state('servers-admin-same-name-dark');
  const [first, second] = s.tunnel.profiles;
  assert.equal(first.name, second.name); assert.equal(first.serverIp, second.serverIp);
  assert.equal(first.localAdminOnly, true); assert.equal(second.localAdminOnly, false);
  assert.equal(S.profileRow(s, first).canManage, true); assert.equal(S.profileRow(s, second).canManage, true);
  assert.equal(first.id, 'profile-same-1'); assert.equal(second.id, 'profile-same-2');
  let e = state('tunnel-empty-dark');
  const unconfigured = e.tunnel.profiles.find((p) => p.id === 'tab-unconfigured');
  assert.equal(S.profileRow(e, unconfigured).invitationTitle, 'Добавить приглашение');
  assert.equal(S.profileRow(e, unconfigured).canShare, false);
});

test('Строка «Мои серверы»: меню открывается/закрывается, Escape и outside-click', () => {
  const s = state('servers-dark'); const id = 'profile-stockholm';
  assert.equal(act(s, '1412-sv-vpn-menu', { id }), true);
  assert.deepEqual(s.serversAdmin.rowMenu, { kind: 'vpn', id });
  assert.equal(act(s, '1412-sv-vpn-menu', { id }), true);
  assert.equal(s.serversAdmin.rowMenu, null);
  act(s, '1412-sv-vpn-menu', { id });
  assert.equal(S.handleKey(s, 'Escape'), true); assert.equal(s.serversAdmin.rowMenu, null);
  act(s, '1412-sv-vpn-menu', { id });
  assert.equal(S.closeMenusOnOutsideClick(s, { closest: () => null }), true); assert.equal(s.serversAdmin.rowMenu, null);
  act(s, '1412-sv-vpn-menu', { id });
  assert.equal(S.closeMenusOnOutsideClick(s, { closest: () => ({}) }), false); assert.equal(s.serversAdmin.rowMenu !== null, true);
});

test('Переименовать…: input-диалог, отмена, пустое значение, успех и заголовок «изменено»', () => {
  const s = state('servers-dark'); const p = s.tunnel.profiles[0];
  const before = p.name;
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'rename' });
  assert.equal(modal(s).type, 'input'); assert.equal(modal(s).title, 'Переименовать сервер'); assert.equal(modal(s).label, 'Новое название'); assert.equal(modal(s).value, before);
  change(s, '1412-sv-input', { field: 'value' }, false); modal(s).value = 'Другое имя';
  act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null); assert.equal(p.name, before);
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'rename' }); modal(s).value = '   ';
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(p.name, before); assert.equal(s.tunnel.profileEdits, false);
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'rename' }); modal(s).value = '  Новый узел  ';
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(p.name, 'Новый узел'); assert.equal(s.tunnel.profileEdits, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  assert.equal(s.tunnel.saved.routingMode, 'split'); // rename is a client edit, not a routing-mode change
});

test('Поделиться из строки: диалог; копировать/QR/сохранить дают результат; localAdminOnly блокирует', () => {
  let s = state('servers-dark'); const p = s.tunnel.profiles[0];
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'share' });
  assert.equal(modal(s).type, 'share'); assert.equal(modal(s).title, 'Поделиться текущим доступом');
  act(s, '1412-sv-share-copy'); assert.match(modal(s).notice.text, /VPN-приглашение скопировано/);
  act(s, '1412-sv-share-qr'); assert.equal(modal(s).showQr, true);
  act(s, '1412-sv-share-save'); assert.equal(modal(s), null); assert.equal(s.serversAdmin.notice.title, 'Экспорт .miga'); assert.equal(s.serversAdmin.notice.text, 'Приглашение сохранено.');
  s = state('servers-admin-same-name-dark'); const a = s.tunnel.profiles[0];
  s.serversAdmin.notice = null;
  act(s, '1412-sv-vpn-action', { id: a.id, act: 'share' });
  act(s, '1412-sv-share-copy'); assert.equal(modal(s).notice, null);
  act(s, '1412-sv-share-qr'); assert.equal(modal(s).showQr, false);
  act(s, '1412-sv-share-save'); assert.ok(modal(s)); assert.equal(s.serversAdmin.notice, null);
  act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null);
});

test('Приглашение…: меню источников; пустой/битый текст — ошибка; валидный меняет черновик', () => {
  const s = state('servers-dark'); const p = s.tunnel.profiles[0];
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'invitation' });
  assert.equal(modal(s).type, 'invitation-source'); assert.equal(modal(s).title, 'Изменить приглашение');
  act(s, '1412-sv-invite-source', { kind: 'text' });
  assert.equal(modal(s).type, 'invitation-import'); assert.equal(modal(s).title, 'Применить приглашение MIGA'); assert.equal(modal(s).value, '');
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, S.INVITATION_SIZE_ERROR);
  modal(s).value = 'not-an-invitation'; act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, S.INVALID_INVITATION);
  modal(s).value = token({ name: 'Другой', host: '203.0.113.55', deviceBound: false });
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).done, true); assert.match(modal(s).notice.text, /Приглашение сохранено/);
  assert.equal(p.serverIp, '203.0.113.55'); assert.equal(p.requiresInvitation, false); assert.equal(s.tunnel.profileEdits, true); assert.equal(s.tunnel.saved.routingMode, 'split');
  act(s, '1412-sv-modal-cancel');
});

test('Приглашение…: «Добавить приглашение» для RequiresInvitation и новый профиль', () => {
  const s = state('servers-dark');
  s.tunnel.profiles.push({ id: 'profile-newbie', profileId: null, name: 'Новый сервер', serverIp: '', enabled: true, hiddenFromRoutes: false, requiresInvitation: true, sharedId: null, manualRuleCount: 0, manualMode: true, listBindings: {}, isBusy: false, isDirty: false, localAdminOnly: false, hasAdministrativeAccess: false, controlPortsStart: 10000, controlPortsEnd: 15000, connectionStatus: '' });
  const p = s.tunnel.profiles.at(-1);
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'invitation' });
  assert.equal(modal(s).title, 'Добавить приглашение');
  act(s, '1412-sv-invite-source', { kind: 'qr' });
  assert.equal(modal(s).type, 'invitation-import'); assert.match(modal(s).value, /^MIGA-INVITE:/);
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).done, true); assert.equal(p.requiresInvitation, false); assert.equal(p.serverIp, '203.0.113.61');
  act(s, '1412-sv-modal-cancel');
});

test('Меню сервера: Посмотреть правила → Маршрутизация; выбранный профиль и возврат', () => {
  const s = state('servers-dark'); const p = s.tunnel.profiles[0];
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'routes' });
  assert.equal(s.section, 'routes'); assert.equal(s.routesFocusProfileId, p.id);
  assert.deepEqual(S.rulesForProfile(p), ['example.org', '198.51.100.0/24']);
  act(s, '1412-sv-route-back'); assert.equal(s.section, 'servers'); assert.equal(s.serversTab, 'vpn');
});

test('Открыть управление сервером: выбирает карточку по внутреннему id; без записи — alert', () => {
  let s = state('servers-dark'); const p = s.tunnel.profiles[0];
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'management' });
  assert.equal(s.section, 'servers'); assert.equal(s.serversTab, 'admin'); assert.equal(s.adminView, 'card'); assert.equal(s.serversAdmin.selectedId, 'vps-north');
  let e = state('servers-admin-same-name-dark'); e.serversAdmin.records = []; e.serversAdmin.selectedId = null; const q = e.tunnel.profiles[0];
  act(e, '1412-sv-vpn-action', { id: q.id, act: 'management' });
  assert.equal(e.section, 'servers'); assert.equal(e.serversAdmin.selectedId, null); assert.equal(e.ui.alert.message, 'Карточка сервера недоступна в «Администрировании».');
});

test('Удалить подключение: без управления — сразу; с управлением — подтверждение, отмена, успех', () => {
  let s = state('servers-dark');
  const helsinki = s.tunnel.profiles[1];
  act(s, '1412-sv-vpn-action', { id: helsinki.id, act: 'remove' });
  assert.equal(modal(s), null); assert.equal(s.tunnel.profiles.length, 1); assert.equal(s.tunnel.profileEdits, true);
  s = state('servers-dark'); const p = s.tunnel.profiles[0]; const before = T.routeClientProfiles(s.tunnel).length;
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'remove' });
  assert.equal(modal(s).type, 'confirm'); assert.equal(modal(s).title, 'Удалить подключение с этого устройства');
  assert.match(modal(s).message, /Удалить подключение «Стокгольм · тест»/);
  assert.match(modal(s).message, /Подключение будет скрыто из списка маршрутов/);
  assert.match(modal(s).message, /Текущий туннель изменится/); // Running + primary in use
  act(s, '1412-sv-modal-cancel'); assert.equal(p.hiddenFromRoutes, false); assert.equal(T.routeClientProfiles(s.tunnel).length, before);
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'remove' }); act(s, '1412-sv-modal-submit');
  assert.equal(modal(s), null); assert.equal(p.hiddenFromRoutes, true); assert.equal(T.routeClientProfiles(s.tunnel).length, before - 1); assert.equal(s.tunnel.profileEdits, true);
});

test('Одноимённые в «Моих серверах»: управление и различное право share по id', () => {
  const s = state('servers-same-name-dark'); const [a, b] = s.tunnel.profiles;
  assert.equal(a.name, b.name); assert.equal(!!s.serversAdmin.records.find((r) => r.profileInternalId === a.id), true);
  assert.equal(!!s.serversAdmin.records.find((r) => r.profileInternalId === b.id), false);
  assert.equal(S.profileRow(s, a).canManage, true); assert.equal(S.profileRow(s, b).canManage, false);
  assert.equal(S.profileRow(s, a).canShare, true); assert.equal(S.profileRow(s, b).canShare, true); // CanUseForFullRouting; dialog handles localAdminOnly
  act(s, '1412-sv-vpn-action', { id: a.id, act: 'management' });
  assert.equal(s.serversAdmin.selectedId, 'vps-same-ssh');
});

test('Администрирование: список, строка меню, две одноимённые карточки различаются id/правами', () => {
  const s = state('servers-admin-same-name-dark');
  assert.deepEqual(s.serversAdmin.records.map((r) => r.id), ['vps-same-ssh', 'vps-same-vpn']);
  assert.equal(s.serversAdmin.records[0].displayName, s.serversAdmin.records[1].displayName);
  assert.equal(s.serversAdmin.records[0].hasSsh, true); assert.equal(s.serversAdmin.records[1].hasSsh, false);
  assert.equal(S.recordRow(s, s.serversAdmin.records[0]).channelLabel, 'SSH · Ключ проверен · 1.4.12');
  assert.equal(S.recordRow(s, s.serversAdmin.records[1]).channelLabel, 'По приглашению · Администратор');
  act(s, '1412-sv-admin-menu', { id: 'vps-same-ssh' });
  assert.deepEqual(s.serversAdmin.rowMenu, { kind: 'admin', id: 'vps-same-ssh' });
  act(s, '1412-sv-admin-action', { id: 'vps-same-ssh', act: 'open-miga' });
  assert.equal(s.serversAdmin.selectedId, 'vps-same-vpn');
  assert.equal(s.serversAdmin.records.find((r) => r.id === 'vps-same-ssh').vpnAtSameHostId, 'vps-same-vpn');
});

test('Администрирование: открыть карточку и вернуться к списку', () => {
  const s = state('servers-admin-list-dark');
  act(s, '1412-sv-admin-open', { id: 'vps-south' });
  assert.equal(s.adminView, 'card'); assert.equal(s.serversAdmin.selectedId, 'vps-south'); assert.equal(s.server.name, 'Юг');
  assert.equal(S.adminBack(s), true); assert.equal(s.adminView, 'list'); assert.equal(s.section, 'servers'); assert.equal(s.serversTab, 'admin');
  assert.equal(S.adminBack(s), false);
});

test('Администрирование: переименование — валидация >40; пустое игнорируется; успех обновляет имя', () => {
  const s = state('servers-admin-list-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-admin-action', { id: r.id, act: 'rename' });
  assert.equal(modal(s).title, 'Переименовать'); assert.equal(modal(s).label, 'Название'); assert.equal(modal(s).value, r.displayName);
  modal(s).value = 'X'.repeat(41); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, 'Введите от 1 до 40 символов.'); assert.ok(modal(s));
  modal(s).value = 'Другое'; act(s, '1412-sv-modal-submit');
  assert.equal(modal(s), null); assert.equal(r.displayName, 'Другое'); assert.equal(S.findProfile(s, r.profileInternalId).name, 'Другое'); assert.equal(s.tunnel.profileEdits, true);
});

test('Администрирование: удаление — confirm с чекбоксами; отмена, снятие всех, подтверждение', () => {
  const s = state('servers-admin-list-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove' });
  assert.equal(modal(s).type, 'confirm'); assert.equal(modal(s).purpose, 'remove-admin'); assert.equal(modal(s).options.length, 2);
  assert.match(modal(s).options[1].label, /Только запись администрирования/);
  assert.equal(modal(s).note, 'VPN-профили и маршруты сохранятся. Служба на VPS и доступ других устройств не изменятся.');
  for (const o of modal(s).options) change(s, '1412-sv-confirm-option', { option: o.id }, false);
  act(s, '1412-sv-modal-submit'); assert.ok(modal(s)); assert.equal(s.serversAdmin.records.length, 3); // nothing selected
  act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null); assert.equal(s.serversAdmin.records.length, 3);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'remove' }); act(s, '1412-sv-modal-submit');
  assert.equal(modal(s), null); assert.equal(s.serversAdmin.records.length, 2); assert.equal(s.serversAdmin.records[0].id, 'vps-south');
});

test('Добавить сервер (Администрирование): черновик, ошибки пустых полей и дубля, сохранение', () => {
  const s = state('servers-admin-list-dark');
  act(s, '1412-sv-admin-add');
  assert.equal(s.adminView, 'card'); assert.equal(s.serversAdmin.draft.draft, true); assert.equal(s.serversTab, 'admin');
  act(s, '1412-sv-admin-save'); assert.equal(s.ui.alert.message, 'Укажите адрес сервера и пользователя SSH.'); assert.equal(s.serversAdmin.records.length, 3);
  s.ui.alert = null;
  s.serversAdmin.draft.displayName = 'Новый сервер'; s.serversAdmin.draft.host = '203.0.113.200'; s.serversAdmin.draft.sshUser = 'root'; s.serversAdmin.draft.sshPassword = 'secret';
  act(s, '1412-sv-admin-save'); assert.equal(s.serversAdmin.records.length, 4); assert.equal(s.serversAdmin.draft, null); assert.equal(s.serversAdmin.selectedId.startsWith('vps-new-'), true);
  act(s, '1412-sv-admin-add'); s.serversAdmin.draft.host = '203.0.113.200'; s.serversAdmin.draft.sshUser = 'root'; act(s, '1412-sv-admin-save');
  assert.equal(s.ui.alert.message, 'Сервер с таким адресом и пользователем SSH уже есть в списке.');
  act(s, '1412-sv-draft-cancel'); assert.equal(s.serversAdmin.draft, null); assert.equal(s.adminView, 'list');
});

test('Добавить сервер (Мои серверы): меню способов; «Новый сервер» ведёт в администрирование; из файла — новый профиль', () => {
  let s = state('servers-dark');
  act(s, '1412-sv-open-add-server'); assert.equal(modal(s).type, 'add-server'); assert.equal(modal(s).title, 'Добавить сервер');
  act(s, '1412-sv-add-method', { method: 'new' }); assert.equal(s.adminView, 'card'); assert.equal(s.serversTab, 'admin'); assert.ok(s.serversAdmin.draft);
  s = state('servers-dark'); act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'file' });
  assert.equal(modal(s).type, 'invitation-import'); assert.equal(modal(s).newServer, true); assert.equal(modal(s).confirmLabel, 'Добавить сервер'); assert.match(modal(s).value, /^MIGA-INVITE:/);
  const count = s.tunnel.profiles.length; act(s, '1412-sv-modal-submit');
  assert.equal(modal(s).type, 'import-preview'); previewImport(s); act(s, '1412-sv-modal-submit');
  assert.equal(s.tunnel.profiles.length, count + 1); assert.equal(modal(s), null); assert.match(s.serversAdmin.notice.text, /Настройки импортированы/);
});

test('Импорт административного приглашения: не-админское отклоняется; админское — confirm и новая карточка', () => {
  const s = state('servers-admin-list-dark');
  act(s, '1412-sv-import-admin'); assert.equal(modal(s).type, 'add-server'); assert.equal(modal(s).administrative, true); assert.equal(modal(s).title, 'Импорт административного приглашения');
  act(s, '1412-sv-add-method', { method: 'text' }); assert.equal(modal(s).type, 'add-server'); assert.equal(modal(s).step, 'text'); assert.equal(modal(s).administrative, true);
  modal(s).value = token({ admin: false }); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, 'Сервер не подтвердил права администратора. Для обычного VPN используйте «Мои серверы».');
  const good = token({ admin: true, name: 'Административный узел', host: '203.0.113.93', claim: true, deviceBound: true });
  modal(s).value = good; act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'confirm'); assert.equal(modal(s).purpose, 'admin-import');
  assert.match(modal(s).message, /Добавить «Административный узел» \(203\.0\.113\.93\) в администрирование\? VPN и маршруты не изменятся\. Одноразовый доступ администратора привяжется к этому устройству\./);
  const count = s.serversAdmin.records.length; act(s, '1412-sv-modal-submit');
  assert.equal(modal(s), null); assert.equal(s.serversAdmin.records.length, count + 1); assert.equal(s.serversAdmin.notice.text, 'Приглашение сохранено в администрировании.');
  const rec = s.serversAdmin.records.at(-1); assert.equal(rec.kind, 'vpn'); assert.equal(rec.hasSsh, false); assert.equal(S.findProfile(s, rec.profileInternalId).localAdminOnly, true);
});

test('Карточка: check-status, VPN manager, SSH toggle, Реквизиты SSH (валидация/сохранение), заметка', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-admin-action', { id: r.id, act: 'check-status' });
  assert.equal(s.serversAdmin.notice.text, S.serviceLine(r)); assert.match(s.serversAdmin.notice.text, /Служба запущена\. Версия 1\.4\.12\. Сеансов 3 из 64\./);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'open-vpn' }); assert.equal(modal(s).type, 'vpn-manager');
  act(s, '1412-sv-vpn-pause'); assert.equal(modal(s), null); assert.equal(r.service.paused, true); assert.equal(s.serversAdmin.notice.text, 'VPN остановлен.');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'ssh-toggle' }); assert.equal(r.sshConnected, true); assert.equal(S.recordRow(s, r).ownerAction, 'Отключить SSH');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'ssh-toggle' }); assert.equal(r.sshConnected, false);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'ssh-credentials' });
  assert.equal(modal(s).purpose, 'ssh-credentials'); assert.equal(modal(s).value, r.sshUser); assert.equal(modal(s).host, r.host);
  modal(s).value = ''; act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, 'Укажите адрес сервера и пользователя SSH.');
  modal(s).value = 'ops'; modal(s).host = '203.0.113.44'; act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(r.sshUser, 'ops'); assert.equal(r.host, '203.0.113.44');
});

test('Администрирование: раздел «Управление сервером» → Приглашения; контекст карточки; возврат', () => {
  const s = state('servers-admin-list-dark'); const r = s.serversAdmin.records[1];
  act(s, '1412-sv-admin-open', { id: r.id }); act(s, '1412-sv-open-section', { section: 'clients' });
  assert.equal(s.section, 'invitations'); assert.equal(s.adminView, 'section'); assert.equal(s.adminSection, 'clients'); assert.equal(s.server.name, 'Юг');
  assert.equal(S.adminBack(s), true); assert.equal(s.section, 'servers'); assert.equal(s.adminView, 'card'); assert.equal(s.serversAdmin.selectedId, 'vps-south');
});

test('Сеансы: заголовок «Сеансы · N», обновление, отключение чужого через confirm, self не отключается', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-open-section', { section: 'sessions' });
  assert.equal(s.adminSection, 'sessions'); const n = r.sessions.length;
  act(s, '1412-sv-session-disconnect', { id: 'sess-self' }); assert.equal(modal(s), null); assert.equal(r.sessions.length, n);
  act(s, '1412-sv-session-disconnect', { id: 'sess-alpha' }); assert.equal(modal(s).purpose, 'session-disconnect'); assert.equal(modal(s).message, 'Отключить выбранный сеанс?');
  act(s, '1412-sv-modal-cancel'); assert.equal(r.sessions.length, n);
  act(s, '1412-sv-session-disconnect', { id: 'sess-alpha' }); act(s, '1412-sv-modal-submit'); assert.equal(r.sessions.length, n - 1);
  act(s, '1412-sv-sessions-refresh'); assert.equal(S.adminBack(s), true); assert.equal(s.adminView, 'card');
});

test('Настройки: черновик; валидация DNS/лимита; сохранить/применить; обновить с подтверждением', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-open-section', { section: 'settings' });
  assert.equal(s.adminSection, 'settings'); assert.equal(r.settings.draft.dnsServer, '1.1.1.1');
  change(s, '1412-sv-setting', { field: 'dnsServer' }, false); modal(s); r.settings.draft.dnsServer = '999.1.1.1';
  act(s, '1412-sv-settings-save'); assert.equal(s.ui.alert.message, 'Укажите IPv4-адрес DNS-сервера.'); s.ui.alert = null;
  r.settings.draft.dnsServer = '8.8.8.8'; r.settings.draft.maxSessions = '0'; act(s, '1412-sv-settings-save');
  assert.equal(s.ui.alert.message, 'Укажите лимит сеансов от 1 до 512 и уровень журналирования.'); s.ui.alert = null;
  r.settings.draft.maxSessions = '128'; r.settings.draft.logLevel = 'debug';
  act(s, '1412-sv-settings-save'); assert.equal(r.settings.dnsServer, '8.8.8.8'); assert.equal(r.settings.maxSessions, 128); assert.equal(r.settings.logLevel, 'debug');
  assert.equal(r.settings.revision, 8); assert.equal(r.settings.draft.dnsServer, '8.8.8.8'); assert.equal(s.serversAdmin.notice.text, 'Настройки сохранены и применены.');
  r.settings.draft.dnsServer = '9.9.9.9'; assert.equal(S.settingsDirty(r), true);
  act(s, '1412-sv-settings-refresh'); assert.equal(modal(s).purpose, 'refresh-settings'); assert.equal(modal(s).message, 'Заменить несохранённые настройки данными сервера?');
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(r.settings.draft.dnsServer, '8.8.8.8'); assert.equal(S.settingsDirty(r), false);
});

test('Настройки: уход/вкладка/Назад при несохранённых — подтверждение; отмена остаётся, подтверждение переходит', () => {
  let s = state('admin-card-dark'); let r = s.serversAdmin.records[0];
  act(s, '1412-sv-open-section', { section: 'settings' });
  r.settings.draft.dnsServer = '4.4.4.4';
  assert.equal(S.setAdminSection(s, 'clients'), false); assert.equal(modal(s).purpose, 'leave-settings'); assert.equal(modal(s).message, 'Закрыть без сохранения настроек?');
  act(s, '1412-sv-modal-cancel'); assert.equal(s.adminSection, 'settings'); assert.equal(r.settings.draft.dnsServer, '4.4.4.4');
  act(s, '1412-admin-tab'); // not the model handler; users call the same state transition directly:
  assert.equal(S.setAdminSection(s, 'sessions'), false); act(s, '1412-sv-modal-submit');
  assert.equal(s.adminSection, 'sessions'); assert.equal(modal(s), null);
  s = state('admin-card-dark'); r = s.serversAdmin.records[0]; act(s, '1412-sv-open-section', { section: 'settings' });
  r.settings.draft.dnsServer = '4.4.4.4'; assert.equal(S.adminBack(s), false); assert.equal(modal(s).purpose, 'leave-settings');
  act(s, '1412-sv-modal-submit'); assert.equal(s.adminView, 'card'); assert.equal(s.section, 'servers'); assert.equal(r.settings.draft.dnsServer, r.settings.dnsServer);
});

test('Проверка: состояния, сеть, время, синхронизация с подтверждением, UDP валидный/невалидный', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-open-section', { section: 'diagnostics' });
  assert.equal(s.adminSection, 'diagnostics'); assert.equal(r.diagnostics.statusText, S.serviceLine(r));
  act(s, '1412-sv-diag', { op: 'network' }); assert.match(r.diagnostics.networkText, /Интерфейс MIGA TUN/);
  act(s, '1412-sv-diag', { op: 'time' }); assert.match(r.diagnostics.timeText, /Синхронизация NTP: не подтверждена/);
  act(s, '1412-sv-diag', { op: 'sync-time' }); assert.equal(modal(s).message, 'Запустить синхронизацию часов на сервере?');
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(r.diagnostics.timeText, 'Запрос принят. Нажмите «Проверить время», чтобы узнать результат.');
  act(s, '1412-sv-diag', { op: 'udp-quick' }); assert.match(r.diagnostics.udpText, /Быстрая проверка/); assert.match(r.diagnostics.udpText, /портов проверено 1 из 1/);
  r.diagnostics.udpLow = '5'; r.diagnostics.udpHigh = ''; act(s, '1412-sv-diag', { op: 'udp-windows' });
  assert.match(r.diagnostics.udpText, /Укажите порт или диапазон от 1024 до 65535/);
  r.diagnostics.udpLow = '1000'; r.diagnostics.udpHigh = '2000'; act(s, '1412-sv-diag', { op: 'udp-windows' }); assert.match(r.diagnostics.udpText, /Укажите порт или диапазон/);
  r.diagnostics.udpLow = '2000'; r.diagnostics.udpHigh = '2010'; act(s, '1412-sv-diag', { op: 'udp-windows' }); assert.match(r.diagnostics.udpText, /Порт Windows/);
});

test('Порты: проверка/ошибка, по умолчанию, подтверждение обновления, профиль, пакет', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-open-section', { section: 'ports' });
  assert.equal(s.adminSection, 'ports'); assert.equal(r.ports.start, 10000);
  r.ports.first = '100'; act(s, '1412-sv-ports', { op: 'check' }); assert.equal(s.ui.alert.message, 'Введите диапазон портов от 1024 до 65535.'); s.ui.alert = null;
  act(s, '1412-sv-ports', { op: 'default' }); r.ports.first = '12000'; r.ports.last = '13000';
  act(s, '1412-sv-ports', { op: 'update' }); assert.equal(modal(s).purpose, 'ports-update');
  assert.equal(modal(s).message, 'Сменить управляющие порты после проверки входа через новый диапазон?');
  act(s, '1412-sv-modal-cancel'); assert.equal(r.ports.start, 10000); assert.equal(r.ports.packageAvailable, false);
  act(s, '1412-sv-ports', { op: 'update' }); act(s, '1412-sv-modal-submit');
  assert.equal(r.ports.start, 12000); assert.equal(r.ports.end, 13000); assert.equal(r.ports.packageAvailable, true);
  assert.equal(S.findProfile(s, r.profileInternalId).controlPortsStart, 12000); assert.equal(s.tunnel.profileEdits, true);
  assert.equal(s.serversAdmin.notice.text, 'Новый диапазон подтверждён. Подписанный пакет готов.');
  act(s, '1412-sv-ports', { op: 'save' }); assert.match(s.serversAdmin.notice.text, /Пакет miga-control-ports/);
  act(s, '1412-sv-ports', { op: 'check' }); assert.match(s.serversAdmin.notice.text, /Диапазон доступен/);
  act(s, '1412-sv-ports', { op: 'import' }); assert.equal(modal(s).type, 'ports-import');
  const saved = s.serversAdmin.portFiles[0];
  assert.equal(modal(s).value, saved.content);
  const before = JSON.stringify([r.ports,s.tunnel]);
  modal(s).value = 'MIGA-PORTS:'+JSON.stringify({firstPort:4000,lastPort:5000,host:'other.test'});
  act(s,'1412-sv-modal-submit');
  assert.match(modal(s).error,/другому серверу/);
  assert.equal(JSON.stringify([r.ports,s.tunnel]),before);
    modal(s).value = 'broken'; act(s, '1412-sv-modal-submit'); assert.match(modal(s).error, /Файл обновления портов повреждён/);
  modal(s).value = saved.content; act(s,'1412-sv-modal-submit');
  assert.equal(modal(s),null);
  assert.equal(r.ports.start,12000);
});

test('Импорт обновления портов из карточки/списка: подписанный пакет меняет диапазон', () => {
  const s = state('servers-admin-list-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-admin-action', { id: r.id, act: 'import-ports' }); assert.equal(modal(s).type, 'ports-import');
  modal(s).value = 'MIGA-PORTS:' + JSON.stringify({ firstPort: 14000, lastPort: 14500, host: r.host });
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(r.ports.start, 14000); assert.equal(r.ports.end, 14500);
  assert.equal(S.findProfile(s, r.profileInternalId).controlPortsStart, 14000); assert.equal(s.serversAdmin.notice.text, 'Диапазон из подписанного пакета применён к профилю.');
});

test('Включение сервера меняет Enabled; профиль без invite и скрытый не показываются в RouteClientProfiles', () => {
  const s = state('servers-dark'); const p = s.tunnel.profiles[0];
  change(s, '1412-sv-vpn-enabled', { id: p.id }, false); assert.equal(p.enabled, false); assert.equal(s.tunnel.profileEdits, true);
  assert.equal(S.profileRow(s, p).canShare, false); change(s, '1412-sv-vpn-enabled', { id: p.id }, true); assert.equal(p.enabled, true);
});

test('Скрытие/возвращение скрытого профиля: canConnectDevice и share-hidden', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0]; const p = S.findProfile(s, r.profileInternalId);
  p.hiddenFromRoutes = true; p.enabled = true;
  assert.equal(S.recordRow(s, r).canConnectDevice, true); assert.equal(S.recordRow(s, r).canShareHidden, true);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'connect-device' }); assert.equal(p.hiddenFromRoutes, false); assert.equal(s.serversAdmin.notice.text, 'Устройство подключено к профилю.');
});

test('Заменить приглашение администратора: требует admin-токен, сохраняет VPN/маршруты, обновляет localAdminOnly', () => {
  const s = state('admin-card-dark'); const r = s.serversAdmin.records[0]; const p = S.findProfile(s, r.profileInternalId);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'replace-invite' }); assert.equal(modal(s).type, 'invitation-import'); assert.equal(modal(s).replaceAdmin, true);
  modal(s).value = token({ admin: false }); act(s, '1412-sv-modal-submit'); assert.match(modal(s).error, /не подтвердил права администратора/);
  modal(s).value = token({ admin: true, deviceBound: true, name: 'Север' }); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).done, true);
  assert.equal(p.localAdminOnly, true); assert.equal(p.requiresInvitation, false); assert.equal(s.tunnel.saved.routingMode, 'split');
});

test('Escape: сначала закрывает диалог, затем меню; ошибка не ломает выбор', () => {
  const s = state('servers-dark');
  act(s, '1412-sv-open-add-server'); assert.equal(S.handleKey(s, 'Escape'), true); assert.equal(modal(s), null);
  act(s, '1412-sv-vpn-menu', { id: 'profile-stockholm' }); act(s, '1412-sv-vpn-action', { id: 'profile-stockholm', act: 'invitation' }); assert.equal(s.serversAdmin.rowMenu, null);
  assert.equal(S.handleKey(s, 'Escape'), true); assert.equal(modal(s), null);
});

test('Правка сервера — черновик; применение сохраняет имя и выбранный основной профиль по id', () => {
  const s = state('servers-same-name-dark'); const t = s.tunnel;
  assert.equal(T.selectProfile(t, 'profile-same-2'), true);
  const p = t.profiles.find((x) => x.id === 'profile-same-2');
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'rename' });
  modal(s).value = 'Основной узел после правки'; act(s, '1412-sv-modal-submit');
  assert.equal(t.profileEdits, true); assert.equal(T.hasUnsavedChanges(t), true);
  assert.equal(t.splitPrimaryServerId, 'profile-same-2');
  assert.equal(T.beginApply(t), true); const done = T.finishApply(t);
  assert.equal(done.ok, true); assert.equal(done.needPoll, true);
  assert.equal(t.profileEdits, false); assert.equal(T.hasUnsavedChanges(t), false);
  assert.equal(t.profiles.find((x) => x.id === 'profile-same-2').name, 'Основной узел после правки');
  assert.equal(t.splitPrimaryServerId, 'profile-same-2');
  assert.equal(T.homePrimary(t).id, 'profile-same-2');
});

test('Добавить сервер → Ввести текст: пустой/битый payload, затем preview .miga и новый профиль', () => {
  const s = state('servers-dark'); const before = s.tunnel.profiles.length;
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' });
  assert.equal(modal(s).type, 'add-server'); assert.equal(modal(s).step, 'text'); assert.equal(modal(s).confirmLabel, 'Продолжить');
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, S.INVITATION_SIZE_ERROR); assert.equal(modal(s).notice.title, 'Приглашение');
  modal(s).value = 'битый'; act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, S.INVALID_INVITATION);
  modal(s).value = token({ name: 'Из текста', host: '203.0.113.96' }); act(s, '1412-sv-modal-submit');
  assert.equal(modal(s).type, 'import-preview'); assert.equal(modal(s).title, 'Импорт .miga');
  previewImport(s); assert.equal(modal(s).preview.target, 1000);
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null);
  assert.equal(s.serversAdmin.notice.title, 'Импорт .miga');
  assert.equal(s.serversAdmin.notice.text, 'Настройки импортированы. Чтобы записать их, нажмите «Применить изменения».');
  assert.equal(s.tunnel.profiles.length, before + 1); assert.equal(s.tunnel.profiles.at(-1).name, 'Из текста'); assert.equal(s.tunnel.profileEdits, true);
  act(s, '1412-sv-modal-cancel');
});

test('Добавить по QR: MigaQrScanWindow — камера недоступна, открыть изображение → QR-импорт', () => {
  const s = state('servers-dark'); const before = s.tunnel.profiles.length;
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'qr' });
  assert.equal(modal(s).type, 'qr-scan'); assert.equal(modal(s).title, 'Считать QR-код');
  act(s, '1412-sv-qr-camera'); assert.equal(modal(s).notice.title, 'Сканирование QR-кода'); assert.equal(modal(s).notice.text, 'Камера недоступна. Откройте изображение QR-кода.');
  assert.equal(modal(s).type, 'qr-scan');
  act(s, '1412-sv-qr-open'); assert.equal(modal(s).type, 'invitation-import'); assert.equal(modal(s).source, 'qr'); assert.equal(modal(s).newServer, true);
  assert.equal(modal(s).title, 'Открыть изображение QR-кода'); assert.match(modal(s).value, /^MIGA-INVITE:/);
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'import-preview');
  previewImport(s); act(s, '1412-sv-modal-submit'); assert.equal(s.tunnel.profiles.length, before + 1);
});

test('Добавить сервер → Из файла: невалидный файл даёт исходную ошибку; валидный добавляет профиль', () => {
  const s = state('servers-dark');
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'file' });
  assert.equal(modal(s).type, 'invitation-import'); assert.equal(modal(s).title, 'Открыть файл с данными MIGA или QR-кодом');
  modal(s).value = 'bad'; act(s, '1412-sv-modal-submit'); assert.equal(modal(s).error, 'Выберите файл с одним приглашением MIGA.');
  modal(s).value = token({ name: 'Из файла', host: '203.0.113.97' }); act(s, '1412-sv-modal-submit');
  previewImport(s); act(s, '1412-sv-modal-submit');
  assert.equal(s.tunnel.profiles.at(-1).name, 'Из файла');
});

test('Флажок «Активен»: выключение отражается в HomeProfiles / текстах Туннеля; возврат и черновик', () => {
  const s = state('servers-dark'); const [swe, fin] = s.tunnel.profiles;
  change(s, '1412-sv-vpn-enabled', { id: swe.id }, false);
  assert.equal(swe.enabled, false); assert.equal(s.tunnel.profileEdits, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  assert.deepEqual(T.homeProfiles(s.tunnel).map((p) => p.id), ['profile-helsinki']);
  assert.equal(T.homePrimary(s.tunnel).id, 'profile-helsinki');
  assert.equal(T.homeSessionText(s.tunnel), 'Настройки туннелирования ожидают применения');
  assert.equal(T.derived(s.tunnel).hasMultiple, false);
  change(s, '1412-sv-vpn-enabled', { id: fin.id }, false);
  assert.equal(T.homeProfiles(s.tunnel).length, 0); assert.equal(T.homeNeedsProfile(s.tunnel), true);
  assert.equal(T.homeSessionText(s.tunnel), 'Добавьте сервер для подключения');
  change(s, '1412-sv-vpn-enabled', { id: fin.id }, true);
  assert.deepEqual(T.homeProfiles(s.tunnel).map((p) => p.id), ['profile-helsinki']); assert.equal(swe.enabled, false);
  change(s, '1412-sv-vpn-enabled', { id: swe.id }, true);
  assert.equal(T.homeProfiles(s.tunnel).length, 2); assert.equal(T.homeSessionConfirmed(s.tunnel), true);
});

test('Активен в режиме списков: конфликт одного списка на двух серверах — предупреждение и остаётся выключенным', () => {
  const s = state('tunnel-lists-split-dark'); const [first, second] = s.tunnel.profiles;
  second.enabled = false; second.listBindings['list-main'] = true;
  change(s, '1412-sv-vpn-enabled', { id: second.id }, true);
  assert.equal(second.enabled, false); assert.equal(s.ui.alert.title, 'Конфликты маршрутов');
  assert.match(s.ui.alert.message, /^Сервер «Список · резерв» остался выключенным\. Откройте «Маршрутизация» и отключите конфликтующие списки\./);
  assert.match(s.ui.alert.message, /Список может быть активен только на одном включённом сервере\./);
  s.ui.alert = null; second.listBindings['list-main'] = false;
  change(s, '1412-sv-vpn-enabled', { id: second.id }, true);
  assert.equal(second.enabled, true); assert.equal(s.ui.alert, null);
});

test('Сценарий всех условных команд: сайт, обновление/переустановка, владельцы, полное удаление доступны', () => {
  const s = state('servers-admin-full-dark');
  assert.deepEqual(s.serversAdmin.records.map((r) => r.id), ['vps-full', 'vps-install']);
  const [main, installer] = s.serversAdmin.records;
  let rv = S.recordRow(s, main);
  assert.equal(rv.siteAvailable, true); assert.equal(rv.updateAvailable, true); assert.equal(rv.canRemoveViaSsh, true);
  assert.deepEqual(rv.ownerUsers, ['root', 'operator', 'admin']); assert.equal(rv.showDashboard, true);
  rv = S.recordRow(s, installer);
  assert.equal(rv.showDashboard, false); assert.equal(rv.showInstallation, true);
  assert.equal(rv.channelLabel, 'SSH подключён · MIGA не установлена · Есть права на установку');
  assert.equal(rv.situation, '');
});

test('Сайт загрузок открывается внутри карточки и возвращает к тому же VPS', () => {
  const s = state('servers-admin-full-dark'); const r = s.serversAdmin.records[0];
  act(s, '1412-sv-admin-action', { id: r.id, act: 'open-site' });
  assert.equal(modal(s).type,'site-manager');
  assert.equal(modal(s).cardId,r.id);
  assert.equal(modal(s).page,'summary');
  act(s,'1412-sv-modal-cancel');
  assert.equal(modal(s),null);
  assert.equal(s.serversAdmin.selectedId,r.id);
});

test('Условные команды: установка MIGA, обновление/переустановка, владельцы, план и полное удаление', () => {
  for (const name of ['admin-owners','admin-removal','admin-conditions']) require('../src/win1412/'+name+'.js');
  const s = state('servers-admin-full-dark'); const [main, installer] = s.serversAdmin.records;
  const settle = (r) => { let n = 0; while (r.maintenance.status === 'running' && n++ < 30) WM.advance(r, s); assert.equal(r.maintenance.status, 'done'); };
  act(s, '1412-sv-admin-open', { id: installer.id }); act(s, '1412-sv-admin-action', { id: installer.id, act: 'install-miga' });
  assert.equal(installer.maintenance.status, 'running'); settle(installer);
  assert.equal(installer.showInstallation, false); assert.equal(installer.showDashboard, true); assert.equal(installer.channelLabelOverride, '');
  assert.equal(s.serversAdmin.notice.title, 'Установка службы'); assert.match(s.serversAdmin.notice.text, /Служба установлена/);
  act(s, '1412-sv-admin-open', { id: main.id });
  act(s, '1412-sv-admin-action', { id: main.id, act: 'update-miga' });
  assert.equal(modal(s).purpose, 'admin-maintenance'); assert.equal(modal(s).message, 'Установить обновление MIGA из комплекта приложения?');
  act(s, '1412-sv-modal-submit'); assert.equal(main.maintenance.status, 'running'); settle(main);
  assert.equal(main.service.version, '1.4.4'); assert.equal(main.updateAvailable, false); assert.match(s.serversAdmin.notice.text, /Служба успешно обновлена/);
  const sr = state('servers-admin-full-dark'); const mr = sr.serversAdmin.records[0];
  act(sr, '1412-sv-admin-open', { id: mr.id }); act(sr, '1412-sv-admin-action', { id: mr.id, act: 'reinstall-miga' });
  assert.equal(modal(sr).message, 'Переустановить MIGA из комплекта приложения?'); act(sr, '1412-sv-modal-submit');
  assert.equal(mr.maintenance.status, 'running'); let n = 0; while (mr.maintenance.status === 'running' && n++ < 30) WM.advance(mr, sr);
  assert.match(sr.serversAdmin.notice.text, /Служба переустановлена с сохранением данных/);
  S.handleChange(s, { dataset: { change: '1412-sv-owner' }, value: 'operator' }); assert.equal(main.sshUser, 'operator');
  assert.match(S.recordRow(s, main).ownerSummary, /^operator@/);
  act(s, '1412-sv-admin-action', { id: main.id, act: 'removal-plan' }); assert.ok(!modal(s), 'При подтверждённом SSH отдельный план скрыт');
  act(s, '1412-sv-admin-action', { id: main.id, act: 'remove-miga' }); assert.equal(modal(s).purpose, 'admin-remove-miga');
  S.handleChange(s, {dataset: {change:'1412-sv-removal-ack'},checked:true});
  S.handleChange(s, {dataset: {change:'1412-sv-removal-host'},value:main.host});
  act(s, '1412-sv-modal-submit');
  assert.equal(modal(s).purpose, 'admin-remove-miga-yesno');
  assert.ok(modal(s).message.startsWith('Полностью удалить MIGA на '+main.host+'?'));
  act(s, '1412-sv-modal-submit');
  for (let i=0; i<8 && main.removal.status==='running'; i++) globalThis.MigaDesign.win1412adminremoval.advance(main,s);
  assert.equal(main.removed, true); assert.equal(main.showDashboard, false); assert.equal(main.siteAvailable, false); assert.equal(main.channelLabelOverride, 'MIGA удалена с VPS');
  assert.match(s.serversAdmin.notice.text, /MIGA полностью удалена с VPS/);
});

test('Виртуальные файлы и тестовый буфер: копирование/сохранение дают payload, повторный импорт из файла и буфера', () => {
  const s = state('servers-same-name-dark'); const p = s.tunnel.profiles[1];
  act(s, '1412-sv-vpn-action', { id: p.id, act: 'share' });
  assert.match(modal(s).payload, /^MIGA-INVITE:/);
  act(s, '1412-sv-share-copy'); assert.equal(s.serversAdmin.clipboard, modal(s).payload);
  act(s, '1412-sv-share-save'); assert.equal(s.serversAdmin.files.length, 1); assert.equal(s.serversAdmin.files[0].name, 'miga-invitation.miga'); assert.equal(s.serversAdmin.files[0].content, s.serversAdmin.clipboard);
  const count = s.tunnel.profiles.length;
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'file' });
  assert.equal(modal(s).type, 'invitation-import'); assert.equal(modal(s).value, s.serversAdmin.clipboard); assert.equal(modal(s).fileName, 'miga-invitation.miga');
  act(s, '1412-sv-modal-submit'); previewImport(s); act(s, '1412-sv-modal-submit'); assert.equal(s.tunnel.profiles.length, count + 1);
  assert.equal(s.tunnel.profiles.at(-1).profileId, JSON.parse(s.serversAdmin.clipboard.slice('MIGA-INVITE:'.length)).profileId);
  // Повторный импорт того же profileId автоматически сопоставляется с уже созданным профилем.
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'file' });
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'import-preview');
  previewImport(s, null); assert.equal(modal(s).preview.target, 2);
  act(s, '1412-sv-modal-submit'); assert.equal(s.tunnel.profiles.length, count + 1);
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' });
  assert.equal(modal(s).step, 'text');
  act(s, '1412-sv-paste-buffer'); assert.equal(modal(s).value, s.serversAdmin.clipboard);
});

test('PreviewImport: цель, невалидный/повторный предпросмотр, отмена, авто-сопоставление и применение', () => {
  const s = state('servers-dark'); const before = s.tunnel.profiles.length;
  const raw = token({ name: 'Цель импорта', host: '203.0.113.102' });
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' }); modal(s).value = raw;
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'import-preview'); assert.equal(modal(s).title, 'Импорт .miga');
  assert.equal(modal(s).preview, null); assert.equal(s.tunnel.profiles.length, before);
  act(s, '1412-sv-modal-submit'); assert.equal(s.tunnel.profiles.length, before, 'подтверждение без preview не применяется');
  act(s, '1412-sv-import-review'); assert.equal(modal(s).preview, null); assert.match(modal(s).warning, /Выберите цели для оставшихся строк/); assert.equal(s.tunnel.profiles.length, before);
  S.handleChange(s, { dataset: { change: '1412-sv-import-target' }, value: '1000' });
  act(s, '1412-sv-import-review'); assert.equal(modal(s).preview.target, 1000); assert.ok(modal(s).messages.some((x) => x.includes('Добавить сервер «Цель импорта»'))); assert.ok(modal(s).messages.some((x) => x.includes('Добавить VPN-доступ')));
  S.handleChange(s, { dataset: { change: '1412-sv-import-option', field: 'mode' }, value: '1' });
  assert.equal(modal(s).preview, null, 'смена режима инвалидирует preview'); assert.equal(s.tunnel.profiles.length, before);
  act(s, '1412-sv-import-review'); assert.equal(modal(s).preview.target, 1000); assert.ok(modal(s).messages.some((x) => x.includes('Добавить VPN-доступ')));
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(s.tunnel.profiles.length, before + 1); assert.match(s.serversAdmin.notice.text, /Настройки импортированы/);
  const importedId = s.tunnel.profiles.at(-1).id;
  // Cancel after a ready preview leaves the profile list and clipboard untouched.
  const raw2 = token({ name: 'Отмена импорта', host: '203.0.113.103' });
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' }); modal(s).value = raw2;
  act(s, '1412-sv-modal-submit'); previewImport(s); act(s, '1412-sv-modal-cancel');
  assert.equal(modal(s), null); assert.equal(s.tunnel.profiles.length, before + 1);
  // Re-import of a profile with the same profileId matches automatically and does not duplicate it.
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' }); modal(s).value = raw;
  act(s, '1412-sv-modal-submit'); act(s, '1412-sv-import-review');
  assert.equal(modal(s).preview.target, s.tunnel.profiles.findIndex((p) => p.id === importedId));
  act(s, '1412-sv-modal-submit'); assert.equal(s.tunnel.profiles.length, before + 1);
});

test('ClientFileActivation 55–74: лимит до trim/UTF-8, BOM и пробелы, кириллица на границе, недопустимые символы', () => {
  const max = S.USER_PACKAGE_MAX_BYTES;
  const raw = token({ name: 'Граница ввода', host: '203.0.113.104' });
  assert.equal(S.parseInvitation('\uFEFF \r\n\t' + raw + '  \n').name, 'Граница ввода');
  assert.throws(() => S.parseInvitation(' '.repeat(max + 1)), (e) => e.message === S.INVITATION_SIZE_ERROR);
  assert.throws(() => S.parseInvitation(' '.repeat(max)), (e) => e.message === S.INVALID_INVITATION, 'ровно 1 МиБ байт проходит лимит и падает на формате');
  assert.throws(() => S.parseInvitation('П'.repeat(max / 2)), (e) => e.message === S.INVALID_INVITATION, 'кириллица ровно 1 МиБ байт — не size');
  assert.throws(() => S.parseInvitation('П'.repeat(max / 2 + 1)), (e) => e.message === S.INVITATION_SIZE_ERROR, 'кириллица 1 МиБ + 2 байта — size');
  assert.throws(() => S.parseInvitation('a'.repeat(max + 1)), (e) => e.message === S.INVITATION_SIZE_ERROR);
  assert.throws(() => S.parseInvitation('\uD800' + raw), (e) => e.message === S.INVITATION_TEXT_ERROR);
  // Error is atomic: the same raw/state bytes before and after an oversized Cyrillic attempt.
  const s = state('servers-dark'); const before = JSON.stringify(s.tunnel); const profiles = s.tunnel.profiles.length;
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' }); modal(s).value = 'П'.repeat(max / 2 + 1);
  act(s, '1412-sv-modal-submit');
  assert.equal(modal(s).error, S.INVITATION_SIZE_ERROR); assert.equal(modal(s).notice.text, S.INVITATION_SIZE_ERROR);
  assert.equal(JSON.stringify(s.tunnel), before); assert.equal(s.tunnel.profiles.length, profiles); assert.equal(s.tunnel.profileEdits, false);
  modal(s).value = '\uD800' + raw; act(s, '1412-sv-modal-submit');
  assert.equal(modal(s).error, S.INVITATION_TEXT_ERROR); assert.equal(JSON.stringify(s.tunnel), before); assert.equal(s.tunnel.profiles.length, profiles);
});

test('RulePlan.Validate/Create/EnsureUnambiguous при активации: приложения, домены, IP, список; отказ не меняет состояние', () => {
  const cases = [
    ['tunnel-rules-process-dark', 'Telegram.exe — Стокгольм · тест, Хельсинки · тест'],
    ['tunnel-rules-domain-dark', 'example.org — Стокгольм · тест, Хельсинки · тест'],
    ['tunnel-rules-ip-dark', '203.0.113.10-203.0.113.15 — Хельсинки · тест, Стокгольм · тест'],
    ['tunnel-rules-list-dark', 'Проверьте назначения списков. Список может быть активен только на одном включённом сервере.']
  ];
  for (const [id, warning] of cases) {
    const s = state(id); const before = JSON.stringify(s.tunnel); const p = s.tunnel.profiles[1];
    assert.equal(p.enabled, false);
    S.handleChange(s, { dataset: { change: '1412-sv-vpn-enabled', id: p.id }, checked: true });
    assert.equal(s.ui.alert.title, 'Конфликты маршрутов'); assert.match(s.ui.alert.message, new RegExp('^Сервер «' + p.name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '» остался выключенным\\.'));
    assert.ok(s.ui.alert.message.includes(warning), `${id}: ${s.ui.alert.message}`);
    if (id !== 'tunnel-rules-list-dark') assert.ok(s.ui.alert.message.includes('Разрешите пересечения маршрутов перед применением.'));
    assert.equal(s.tunnel.profiles[1].enabled, false); assert.equal(JSON.stringify(s.tunnel), before, `${id}: отказ должен быть атомарным`);
  }
  const s = state('tunnel-rules-valid-dark'); const before = JSON.stringify(s.tunnel);
  assert.equal(S.routesEnableConflict(s, s.tunnel.profiles[1]), '');
  S.handleChange(s, { dataset: { change: '1412-sv-vpn-enabled', id: s.tunnel.profiles[1].id }, checked: true });
  assert.equal(s.ui.alert, null); assert.equal(s.tunnel.profiles[1].enabled, true); assert.equal(s.tunnel.profileEdits, true);
  assert.notEqual(JSON.stringify(s.tunnel), before);
});

test('Импорт приглашения на существующую цель с другими реквизитами: доступ сохраняется, план и применение ничего не меняют', () => {
  const s = state('servers-dark'); const before = JSON.stringify(s.tunnel); const p = s.tunnel.profiles[0];
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' });
  modal(s).value = token({ name: 'Другая запись', host: '203.0.113.111', firstPort: 12000, lastPort: 12500, profileId: 'dddddddddddddddddddddddddddddddd' });
  act(s, '1412-sv-modal-submit'); previewImport(s, 0);
  assert.equal(modal(s).preview.kind, 'invitation'); assert.equal(modal(s).preview.action, 'skip-access');
  assert.ok(modal(s).messages.some((x) => x === `Приглашение для «${p.name}»: сохраняется текущий доступ.`));
  assert.ok(modal(s).messages.some((x) => x.includes('Имя и адрес сохранённого сервера останутся прежними')));
  act(s, '1412-sv-modal-submit');
  assert.equal(modal(s), null); assert.equal(JSON.stringify(s.tunnel), before);
  assert.equal(p.profileId, 'a1b2c3d4e5f60718293a4b5c6d7e8f90'); assert.equal(p.serverIp, '203.0.113.10'); assert.equal(p.enabled, true); assert.equal(p.controlPortsStart, 10000);
});

test('Пакет правил: «Дополнить» сохраняет старые правила и добавляет новые; «Заменить» удаляет старые; реквизиты не меняются', () => {
  const build = (mode) => {
    const s = state('servers-dark'); const p = s.tunnel.profiles[0];
    p.manualRules = { apps: ['Old.exe'], domains: ['old.example'], ips: ['198.51.100.9'] };
    p.manualRuleCount = 3; s.tunnel.profiles[1].manualRules = { apps: ['Other.exe'], domains: [], ips: [] };
    const before = cloneProfile(s, p);
    act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' });
    modal(s).value = packageToken({ apps: ['Telegram.exe'], domains: ['new.example'], ips: ['203.0.113.0-203.0.113.5'] });
    act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'import-preview'); assert.equal(modal(s).parsed.kind, 'rules');
    S.handleChange(s, { dataset: { change: '1412-sv-import-option', field: 'mode' }, value: String(mode) });
    S.handleChange(s, { dataset: { change: '1412-sv-import-target' }, value: '0' });
    act(s, '1412-sv-import-review'); assert.equal(modal(s).preview.kind, 'rules'); assert.equal(modal(s).preview.action, 'rules-existing');
    return { s, p, before };
  };
  function cloneProfile(state, profile) { return JSON.parse(JSON.stringify(profile)); }
  const append = build(0); const a = append.p;
  assert.ok(modal(append.s).messages.some((x) => x.includes('Добавить маршрут Telegram.exe через «Стокгольм · тест».')));
  assert.equal(modal(append.s).messages.some((x) => x.includes('Удалить Old.exe')), false);
  act(append.s, '1412-sv-modal-submit');
  assert.deepEqual(a.manualRules.apps, ['Old.exe', 'Telegram.exe']); assert.deepEqual(a.manualRules.domains, ['old.example', 'new.example']);
  assert.deepEqual(a.manualRules.ips, ['198.51.100.9', '203.0.113.0-203.0.113.5']);
  for (const key of ['id', 'profileId', 'serverIp', 'controlPortsStart', 'controlPortsEnd', 'enabled', 'requiresInvitation', 'localAdminOnly', 'hasAdministrativeAccess', 'hiddenFromRoutes']) assert.deepEqual(a[key], append.before[key], `дополнение сохраняет ${key}`);
  assert.equal(append.s.tunnel.profiles[1].manualRules.apps[0], 'Other.exe');
  assert.equal(a.manualRuleCount, 6);

  const replace = build(1); const r = replace.p;
  assert.ok(modal(replace.s).messages.some((x) => x.includes('Удалить Old.exe → «Стокгольм · тест»')));
  assert.ok(modal(replace.s).messages.some((x) => x.includes('Удалить old.example → «Стокгольм · тест»')));
  act(replace.s, '1412-sv-modal-submit');
  assert.deepEqual(r.manualRules.apps, ['Telegram.exe']); assert.deepEqual(r.manualRules.domains, ['new.example']); assert.deepEqual(r.manualRules.ips, ['203.0.113.0-203.0.113.5']);
  for (const key of ['id', 'profileId', 'serverIp', 'controlPortsStart', 'controlPortsEnd', 'enabled', 'requiresInvitation', 'localAdminOnly', 'hasAdministrativeAccess', 'hiddenFromRoutes']) assert.deepEqual(r[key], replace.before[key], `замена сохраняет ${key}`);
  assert.equal(replace.s.tunnel.profiles[1].manualRules.apps[0], 'Other.exe');
});

test('Пакет правил: отмена и конфликт при «Заменить» не меняют ни одного байта tunnel', () => {
  const s = state('servers-dark'); const p = s.tunnel.profiles[0];
  p.manualRules = { apps: ['Old.exe'], domains: [], ips: [] };
  s.tunnel.profiles[1].manualRules = { apps: ['Telegram.exe'], domains: [], ips: [] };
  const before = JSON.stringify(s.tunnel);
  act(s, '1412-sv-open-add-server'); act(s, '1412-sv-add-method', { method: 'text' }); modal(s).value = packageToken({ apps: ['Telegram.exe'], domains: [], ips: [] });
  act(s, '1412-sv-modal-submit'); S.handleChange(s, { dataset: { change: '1412-sv-import-option', field: 'mode' }, value: '1' });
  S.handleChange(s, { dataset: { change: '1412-sv-import-target' }, value: '0' });
  act(s, '1412-sv-import-review'); assert.equal(modal(s).preview, null); assert.match(modal(s).warning, /пересекается с сохранённым назначением другого сервера/);
  act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'import-preview'); assert.equal(JSON.stringify(s.tunnel), before);
  S.handleChange(s, { dataset: { change: '1412-sv-import-option', field: 'mode' }, value: '0' }); act(s, '1412-sv-import-review'); assert.equal(modal(s).preview.action, 'rules-existing');
  assert.ok(modal(s).messages.some((x) => x.includes('пересекается с маршрутом Telegram.exe через «Хельсинки · тест»')));
  act(s, '1412-sv-modal-cancel'); assert.equal(JSON.stringify(s.tunnel), before);
});

test('RulePlan: IPv6 и IPv4, смежные сети и пересечение одного адреса', () => {
  const a = {name:'A',enabled:true,manualRules:{ips:['2001:db8::/126','2001:db8::4-2001:db8::7','10.0.0.0/24']}};
  const b = {name:'B',enabled:true,manualRules:{ips:['2001:db8::7-2001:db8::9','10.0.0.128/25']}};
  const state = {tunnel:{profiles:[a,b]}};
  const before = JSON.stringify(state);
  const plan = S.rulePlanForCandidate(state);
  assert.deepEqual(plan.warnings,['10.0.0.128-10.0.0.255 — A, B','2001:db8::7 — A, B']);
  assert.deepEqual(plan.routes[0].ips,['10.0.0.0-10.0.0.127','2001:db8::-2001:db8::6']);
  assert.deepEqual(plan.routes[1].ips,['2001:db8::8-2001:db8::9']);
  assert.equal(JSON.stringify(state),before);
  for (const invalid of ['2001:db8::/2','2001:db8::/129','::1','fe80::1','2001:db8::1-1.2.3.4','2.2.2.2-1.1.1.1']) assert.equal(S.ruleRange(invalid), null);
  const boundary = S.ruleRange('3fff:ffff:ffff:ffff:ffff:ffff:ffff:ffff/3');
  assert.equal(S.ruleAddress(boundary.first,128),'2000::');
  assert.equal(S.ruleAddress(boundary.last,128),'3fff:ffff:ffff:ffff:ffff:ffff:ffff:ffff');
});
test('RulePlan: объединение доменов и ограничение списка предупреждений', () => {
  const apps = Array.from({length:101},(_,i) => 'client'+i+'.exe');
  const plan = S.rulePlanForCandidate({tunnel:{profiles:[
    {enabled:true,name:'A',manualRules:{apps,domains:['*.example.org','www.example.org']}},
    {enabled:true,name:'B',manualRules:{apps:apps.map(x=>x.toUpperCase())}}
  ]}});
  assert.deepEqual(plan.routes[0].domains,['*.example.org']);
  assert.equal(plan.warnings.length,101);
  assert.equal(plan.warnings.at(-1),'Есть и другие пересечения.');
  assert.deepEqual(plan.routes[0].apps,[]);
});
test('Конфликт ревизий сохраняет черновик и позволяет перечитать настройки', () => {
  const s = state('servers-admin-list-dark'), r = s.serversAdmin.records[0];
  act(s,'1412-sv-admin-open',{id:r.id});
  act(s,'1412-sv-open-section',{section:'settings'});
  r.settings.draft.dnsServer = '8.8.8.8';
  r.settings.dnsServer = '9.9.9.9';
  r.settings.revision++;
  const before = JSON.stringify(r.settings);
  act(s,'1412-sv-settings-save');
  assert.match(s.ui.alert.message,/Данные на сервере изменились/);
  assert.equal(JSON.stringify(r.settings),before);
  s.ui.alert = null;
  act(s,'1412-sv-settings-refresh');
  act(s,'1412-sv-modal-submit');
  assert.equal(r.settings.draft.dnsServer,'9.9.9.9');
  r.settings.draft.maxSessions = '88';
  act(s,'1412-sv-settings-save');
  assert.equal(r.settings.maxSessions,88);
});
finish();
