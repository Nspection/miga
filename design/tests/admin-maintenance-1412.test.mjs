// Windows 1.4.12 — G-07: server service install/update/reinstall local state machine checks.
// Run: node design/tests/admin-maintenance-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'admin-access', 'admin-maintenance', 'model']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, A = M.win1412adminaccess, W = M.win1412adminmaintenance;

let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id);
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const modal = (s) => s.serversAdmin.modal;
const finish = (s, record, limit = 40) => { let n = 0; while (record.maintenance.status === 'running' && n++ < limit) W.advance(record, s); assert.ok(n < limit, 'operation did not settle'); return record.maintenance; };
const snapshot = (record) => JSON.stringify({ clients: record.access && record.access.source, settings: record.settings });
const startUpdate = (s, r) => { act(s, '1412-sv-admin-open', { id: r.id }); act(s, '1412-sv-admin-action', { id: r.id, act: 'update-miga' }); assert.equal(modal(s).purpose, 'admin-maintenance'); assert.match(modal(s).message, /Установить обновление MIGA из комплекта приложения\?/); act(s, '1412-sv-modal-submit'); assert.equal(r.maintenance.status, 'running'); };

test('SSH-обновление: подтверждение, этапы комплекта/копии/проверки, успех; версия приложения не меняется, настройки/клиенты/второй VPS сохранены', () => {
  const s = state('servers-admin-full-dark'); const [main, installer] = s.serversAdmin.records; const before = snapshot(main); const other = JSON.stringify(installer);
  assert.equal(main.updateAvailable, true); assert.equal(main.hasSsh, true); assert.equal(main.service.version, '1.4.2'); assert.equal(main.availableUpdate, '1.4.4'); assert.equal(s.version, '1.4.12');
  act(s, '1412-sv-admin-open', { id: main.id }); act(s, '1412-sv-admin-action', { id: main.id, act: 'update-miga' });
  assert.equal(modal(s).purpose, 'admin-maintenance'); const job0 = JSON.stringify(main.maintenance);
  act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null); assert.equal(main.maintenance.status, 'idle'); assert.equal(JSON.stringify(main.maintenance), job0); assert.equal(main.service.version, '1.4.2');
  act(s, '1412-sv-admin-action', { id: main.id, act: 'update-miga' }); act(s, '1412-sv-modal-submit');
  const m = main.maintenance; assert.equal(m.status, 'running'); assert.equal(m.kind, 'update'); assert.equal(m.flow, 'ssh'); assert.equal(m.steps.length, 5); assert.equal(W.stepOf(main).key, 'bundle'); assert.match(W.stepOf(main).label, /Проверка комплекта/);
  assert.equal(main.service.version, '1.4.2'); const jobId = m.jobId, attempts = m.attempts; assert.equal(W.begin(s, main, 'update'), false); assert.equal(m.jobId, jobId); assert.equal(m.attempts, attempts);
  W.advance(main, s); assert.equal(W.stepOf(main).key, 'staging'); W.advance(main, s); assert.equal(W.stepOf(main).key, 'upload'); assert.match(W.stepOf(main).label, /Передача и проверка комплекта Linux/);
  W.advance(main, s); assert.equal(W.stepOf(main).key, 'backup'); assert.match(W.stepOf(main).label, /Резервное копирование/); W.advance(main, s); assert.equal(W.stepOf(main).key, 'verify');
  W.advance(main, s); assert.equal(m.status, 'done'); assert.equal(main.service.version, '1.4.4'); assert.equal(main.updateAvailable, false); assert.equal(s.version, '1.4.12');
  assert.match(s.serversAdmin.notice.text, /Служба успешно обновлена/); assert.equal(main.settings.maxSessions, JSON.parse(before).settings.maxSessions);
  assert.equal(JSON.stringify(main.access.source), JSON.stringify(JSON.parse(before).clients)); assert.equal(JSON.stringify(installer), other);
  // Переустановка из того же комплекта 1.4.4 не повышает версию службы.
  assert.equal(W.available(main, 'reinstall'), true); assert.equal(W.available(main, 'update'), false);
  act(s, '1412-sv-admin-action', { id: main.id, act: 'reinstall-miga' }); assert.equal(modal(s).purpose, 'admin-maintenance'); act(s, '1412-sv-modal-submit');
  assert.equal(main.maintenance.kind, 'reinstall'); finish(s, main); assert.equal(main.service.version, '1.4.4'); assert.equal(main.service.version, main.availableUpdate);
  assert.match(s.serversAdmin.notice.text, /Служба переустановлена с сохранением данных/);
});

test('SSH-установка: «Установить MIGA» запускает этапы, успех открывает dashboard и не меняет данные/второй VPS', () => {
  const s = state('servers-admin-full-dark'); const [main, installer] = s.serversAdmin.records; const before = snapshot(installer);
  act(s, '1412-sv-admin-open', { id: installer.id }); act(s, '1412-sv-admin-action', { id: installer.id, act: 'install-miga' });
  const m = installer.maintenance; assert.equal(m.status, 'running'); assert.equal(m.kind, 'install'); assert.equal(m.flow, 'ssh'); assert.equal(W.stepOf(installer).key, 'bundle'); assert.equal(installer.showInstallation, true); assert.equal(installer.showDashboard, false);
  finish(s, installer); assert.equal(m.status, 'done'); assert.equal(installer.showInstallation, false); assert.equal(installer.showDashboard, true); assert.equal(installer.service.running, true); assert.equal(installer.service.version, '1.4.4');
  assert.match(s.serversAdmin.notice.text, /Служба установлена/); assert.equal(JSON.stringify(installer.access.source), JSON.stringify(JSON.parse(before).clients)); assert.equal(JSON.stringify(installer.settings), JSON.stringify(JSON.parse(before).settings));
  assert.equal(main.updateAvailable, true); assert.equal(main.maintenance.status, 'idle'); assert.equal(installer.updateAvailable, false);
});

test('Отмена: подтверждение безопасно; в кадре нет «Отменить подготовку», только внешняя тестовая инъекция W.cancel; после backup инъекция бессильна; повтор успешен (1.4.2→1.4.4)', () => {
  const s = state('servers-admin-full-dark'); const main = s.serversAdmin.records[0]; const before = snapshot(main);
  startUpdate(s, main); W.advance(main, s); assert.equal(W.stepOf(main).key, 'staging'); assert.equal(main.maintenance.status, 'running');
  assert.equal(W.view(s, main).includes('admin-maintenance-cancel'), false); assert.equal(W.view(s, main).includes('Отменить подготовку'), false);
  assert.equal(W.cancel(s, main), true); assert.equal(main.maintenance.status, 'cancelled'); assert.match(main.maintenance.resultText, /Подготовка отменена\. Изменения не применены/); assert.equal(main.service.version, '1.4.2'); assert.equal(main.updateAvailable, true);
  act(s, '1412-sv-mnt-retry', { id: main.id }); assert.equal(main.maintenance.status, 'running'); W.advance(main, s); W.advance(main, s); W.advance(main, s); assert.equal(W.stepOf(main).key, 'backup');
  assert.equal(W.cancel(s, main), false); assert.equal(main.maintenance.status, 'running'); finish(s, main); assert.equal(main.service.version, '1.4.4');
  assert.equal(JSON.stringify(main.access.source), JSON.stringify(JSON.parse(before).clients));
});

test('Сбой и восстановление: ошибка на передаче/проверке комплекта сохраняет версию; повтор с новым комплектом успешен; отсутствие комплекта даёт точную ошибку', () => {
  const s = state('servers-admin-full-dark'); const main = s.serversAdmin.records[0];
  main.maintenance.failAt = 'upload'; startUpdate(s, main); let loops = 0; while (main.maintenance.status === 'running' && loops++ < 20) W.advance(main, s);
  assert.equal(main.maintenance.status, 'error'); assert.match(main.maintenance.error, /Не удалось передать или проверить комплект Linux/); assert.equal(main.service.version, '1.4.2'); assert.equal(main.updateAvailable, true);
  assert.equal(main.maintenance.failAt, ''); act(s, '1412-sv-mnt-retry', { id: main.id }); assert.equal(main.maintenance.status, 'running'); finish(s, main); assert.equal(main.service.version, '1.4.4');
  const s2 = state('servers-admin-full-dark'); const r = s2.serversAdmin.records[0]; r.maintenance.bundleAvailable = false; act(s2, '1412-sv-admin-open', { id: r.id }); act(s2, '1412-sv-admin-action', { id: r.id, act: 'update-miga' }); act(s2, '1412-sv-modal-submit');
  W.advance(r, s2); assert.equal(r.maintenance.status, 'error'); assert.equal(r.maintenance.error, 'В установке MIGA нет комплекта Linux. Установите полный MSI.'); assert.equal(r.service.version, '1.4.2');
  r.maintenance.bundleAvailable = true; act(s2, '1412-sv-mnt-retry', { id: r.id }); finish(s2, r); assert.equal(r.service.version, '1.4.4');
});

test('Обновление по приглашению: условие vpn_update, отдельное подтверждение, неопределённый исход оставляет pending и блокирует повторный запуск; «Проверить исход» завершает', () => {
  const s = state('servers-admin-same-name-dark'); const [a, b] = s.serversAdmin.records; const before = snapshot(b); const other = JSON.stringify(a);
  assert.equal(b.hasSsh, false); assert.equal(b.kind, 'vpn'); assert.equal(b.updateAvailable, false); assert.equal(b.service.version, '1.4.4'); assert.equal(b.access.capabilities.vpn_update, true); assert.equal(W.isVpnUpdate(b), true); assert.equal(W.available(b, 'update'), true); assert.equal(W.available(b, 'reinstall'), true);
  b.maintenance.nextOutcome = 'unknown';
  act(s, '1412-sv-admin-open', { id: b.id }); act(s, '1412-sv-admin-action', { id: b.id, act: 'update-miga' });
  assert.equal(modal(s).purpose, 'admin-vpn-update'); assert.equal(modal(s).message, 'Обновить VPN на Одинаковый узел из официального выпуска MIGA? Сеансы прервутся.');
  act(s, '1412-sv-modal-submit'); const m = b.maintenance; assert.equal(m.flow, 'invitation'); assert.equal(m.status, 'running');
  let n = 0; while (m.status === 'running' && n++ < 20) W.advance(b, s);
  assert.equal(m.status, 'unknown'); assert.equal(m.error, 'Исход обновления неизвестен. Подключитесь по тому же приглашению и проверьте результат.'); assert.ok(m.pending && m.pending.id); assert.equal(m.pending.initiator, 'invitation-admin');
  assert.equal(b.service.version, '1.4.4'); assert.equal(b.updateAvailable, false); const seq = m.jobId, attempts = m.attempts;
  act(s, '1412-sv-admin-action', { id: b.id, act: 'update-miga' }); assert.equal(s.serversAdmin.modal, null); assert.equal(m.jobId, seq); assert.equal(m.attempts, attempts); assert.equal(W.begin(s, b, 'update'), false);
  act(s, '1412-sv-mnt-check-outcome', { id: b.id }); assert.equal(m.status, 'running'); finish(s, b); assert.equal(m.status, 'done'); assert.equal(m.pending, null); assert.equal(b.updateAvailable, false); assert.equal(b.service.version, '1.4.4');
  assert.equal(JSON.stringify(b.access.source), JSON.stringify(JSON.parse(before).clients)); assert.equal(JSON.stringify(b.settings), JSON.stringify(JSON.parse(before).settings)); assert.equal(JSON.stringify(a), other); assert.equal(s.version, '1.4.12');
});

test('По приглашению: failed очищает pending и даёт точную ошибку; повтор после ошибки успешен; чужие capability не открывают обновление', () => {
  const s = state('servers-admin-same-name-dark'); const [a, b] = s.serversAdmin.records; b.maintenance.nextOutcome = 'failed';
  act(s, '1412-sv-admin-open', { id: b.id }); act(s, '1412-sv-admin-action', { id: b.id, act: 'update-miga' }); act(s, '1412-sv-modal-submit');
  let n = 0; while (b.maintenance.status === 'running' && n++ < 20) W.advance(b, s);
  assert.equal(b.maintenance.status, 'error'); assert.equal(b.maintenance.error, 'Сервер сообщил об ошибке обновления. Проверьте журнал MIGA.'); assert.equal(b.maintenance.pending, null); assert.equal(b.service.version, '1.4.4'); assert.equal(b.updateAvailable, false);
  act(s, '1412-sv-mnt-retry', { id: b.id }); assert.equal(b.maintenance.status, 'running'); finish(s, b); assert.equal(b.service.version, '1.4.4'); assert.equal(b.maintenance.status, 'done');
  const ref = state('servers-admin-ref-dark'); const vpn = ref.serversAdmin.records.find((r) => r.kind === 'vpn'); assert.ok(vpn); assert.equal(vpn.updateAvailable, false); assert.equal(W.available(vpn, 'update'), false); assert.equal(W.begin(ref, vpn, 'update'), false); assert.equal(vpn.maintenance.status, 'idle');
  const s3 = state('servers-admin-full-dark'); const main = s3.serversAdmin.records[0]; main.updateAvailable = false; assert.equal(W.available(main, 'update'), false); assert.equal(W.begin(s3, main, 'update'), false); assert.equal(main.maintenance.status, 'idle');
});

test('Отрицательные условия: ShowInstallation зависит от таймаута/EditingOwner/SavedCard/ShowDashboard/подтверждённого SSH; неподтверждённый SSH с актуальной 1.4.4 доступен только при vpn_update', () => {
  const s = state('servers-admin-full-dark'); const installer = s.serversAdmin.records[1];
  assert.equal(W.canInstall(installer), true); assert.equal(W.available(installer, 'install'), true);
  installer.timedOut = true; assert.equal(W.canInstall(installer), false); assert.equal(W.available(installer, 'install'), false); assert.equal(W.begin(s, installer, 'install'), false); installer.timedOut = false;
  installer.editingOwner = true; assert.equal(W.canInstall(installer), false); installer.editingOwner = false;
  installer.savedCard = false; assert.equal(W.canInstall(installer), false); installer.savedCard = true;
  installer.draft = true; assert.equal(W.canInstall(installer), false); installer.draft = false;
  installer.showDashboard = true; assert.equal(W.canInstall(installer), false); installer.showDashboard = false;
  installer.sshConfirmed = false; assert.equal(W.hasConfirmedSsh(installer), false); assert.equal(W.canInstall(installer), false); installer.sshConfirmed = undefined;
  assert.equal(W.canInstall(installer), true);
  const s2 = state('servers-admin-list-dark'); const r = s2.serversAdmin.records[0];
  r.sshConfirmed = false; r.service.version = '1.4.4'; r.updateAvailable = false; r.access.capabilities.vpn_update = true;
  assert.equal(W.hasConfirmedSsh(r), false); assert.equal(r.service.version, r.availableUpdate); assert.equal(W.isVpnUpdate(r), true); assert.equal(W.available(r, 'update'), true); assert.equal(W.available(r, 'reinstall'), true);
  act(s2, '1412-sv-admin-action', { id: r.id, act: 'update-miga' }); assert.equal(modal(s2).purpose, 'admin-vpn-update'); act(s2, '1412-sv-modal-cancel'); assert.equal(modal(s2), null);
  r.access.capabilities.vpn_update = false; assert.equal(W.isVpnUpdate(r), false); assert.equal(W.available(r, 'update'), false); assert.equal(W.available(r, 'reinstall'), false);
  act(s2, '1412-sv-admin-action', { id: r.id, act: 'update-miga' }); assert.equal(modal(s2), null, 'неподтверждённый SSH без vpn_update не открывает обновление');
  r.access.capabilities.vpn_update = true; assert.equal(W.available(r, 'reinstall'), true);
});

console.log(`\nИтого G-07 обслуживание службы VPS 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
