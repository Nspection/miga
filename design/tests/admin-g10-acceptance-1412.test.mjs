// Windows 1.4.12 — G-10 acceptance: RightsDenied, NeedsRecoveryConfirmation, ActionKind.Update, HasPending, priority, owner actions.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel','servers','admin-access','admin-maintenance','admin-owners','admin-removal','admin-conditions','admin-direct','admin-operations','admin-diagnostics','model','view','servers-view','admin-access-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, W = M.win1412adminmaintenance, O = M.win1412adminowners, R = M.win1412adminremoval, C = M.win1412adminconditions, D = M.win1412admindirect, P = M.win1412adminoperations, SV = M.win1412serversview;
let passed = 0, failed = 0;
function test(name, fn) { try { fn(); passed++; console.log('PASS  ' + name); } catch (e) { failed++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const state = (id) => N.createState(id || 'servers-admin-full-dark');
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const modal = (s) => s.serversAdmin.modal;
const card = (s, r) => { s.serversAdmin.selectedId = r.id; s.adminView = 'card'; return SV.adminTab(s); };
function renderedRoot(ack) {
  const valueEl = { dataset: { cardId: ack.cardId, issuedId: ack.issuedId }, textContent: ack.value };
  const dialog = { querySelector: (sel) => sel.includes('issued-invitation-value') ? valueEl : null, getBoundingClientRect: () => ({ width: 300, height: 300 }) };
  return { querySelector: (sel) => sel.includes('sv-dialog') ? dialog : null };
}
const makeUpdate = (r) => { r.hasUpdate = true; r.access.capabilities.management = false; r.service.running = true; r.showDashboard = false; r.availableUpdate = '1.4.4'; r.rightsDenied = false; r.requiresRecovery = false; r.recoveryRequired = false; r.requiresStart = false; r.timedOut = false; r.needsRecoveryConfirmation = false; };

test('RightsDenied: NextAction «Изменить реквизиты SSH», клик открывает EditingOwner, отмена сохраняет права-флаг, повтор и сохранение пароля восстанавливают управление; данные целы', () => {
  const s = state(), r = s.serversAdmin.records[0]; r.rightsDenied = true; r.showDashboard = false; const before = JSON.stringify({ settings: r.settings, clients: r.access.source.clients, service: r.service });
  assert.equal(D.nextAction(r).label, 'Изменить реквизиты SSH'); assert.equal(D.offerNextAction(r), true); assert.equal(card(s, r).includes('admin-next-action'), true);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); assert.equal(s.serversAdmin.notice.text, 'Проверьте права владельца и обновите реквизиты SSH.'); assert.equal(r.ownerEditor.mode, 'edit'); assert.equal(r.ownerEditor.id, 'owner-vps-full-0'); assert.equal(r.rightsDenied, true); assert.equal(r.showDashboard, false);
  assert.equal(O.cancelEditor(r), true); assert.equal(r.rightsDenied, true); assert.equal(D.nextAction(r).label, 'Изменить реквизиты SSH'); assert.equal(JSON.stringify({ settings: r.settings, clients: r.access.source.clients, service: r.service }), before);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); r.ownerEditor.password = 'secret'; assert.equal(O.saveEditor(s, r), true); assert.equal(r.rightsDenied, false); assert.equal(r.showDashboard, true); assert.equal(r.actionRightsRestored, true); assert.equal(card(s, r).includes('admin-next-action'), false); assert.equal(JSON.stringify({ settings: r.settings, service: r.service }), JSON.stringify({ settings: JSON.parse(before).settings, service: JSON.parse(before).service }));
});

test('NeedsRecoveryConfirmation: точный диалог, отмена без изменений, повтор+подтверждение→completeRecover; приоритет Recover выше Update/Start/ChannelLost', () => {
  const s = state(), r = s.serversAdmin.records[0]; r.requiresRecovery = true; r.needsRecoveryConfirmation = true; r.showDashboard = false; r.hasUpdate = true; r.access.capabilities.management = false; r.service.running = true; r.requiresStart = true; r.channelLost = true; r.availableUpdate = '1.4.4';
  assert.equal(D.nextAction(r).label, 'Восстановить управление'); act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); assert.equal(modal(s).purpose, 'recover-confirm'); assert.equal(modal(s).title, 'Восстановить управление?'); assert.equal(modal(s).message, 'Подтвердить привязку владельца через SSH на «Север»? Переустановка не требуется.');
  act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null); assert.equal(r.requiresRecovery, true); assert.equal(r.needsRecoveryConfirmation, true); assert.equal(r.showDashboard, false); assert.equal(D.nextAction(r).label, 'Восстановить управление');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(r.requiresRecovery, false); assert.equal(r.recoveryRequired, false); assert.equal(r.needsRecoveryConfirmation, false); assert.equal(r.rightsDenied, false); assert.equal(r.showDashboard, true); assert.equal(s.serversAdmin.notice.title, 'Восстановление управления'); assert.equal(s.serversAdmin.notice.text, 'Управление восстановлено.'); assert.equal(card(s, r).includes('admin-next-action'), false);
  // повтор: снова требуется восстановление → диалог снова, подтверждение снова работает
  r.requiresRecovery = true; r.needsRecoveryConfirmation = true; r.showDashboard = false; act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); assert.equal(modal(s).purpose, 'recover-confirm'); act(s, '1412-sv-modal-cancel'); assert.equal(r.requiresRecovery, true); r.recoveryConfirmed = false;
});

test('ActionKind.Update: gating HasUpdate+HasConfirmedSsh+samed confirmed/action owner+service active+missing management; диалог с target, отмена/повтор, успешное обновление 1.4.4/management=true, данные сохранены', () => {
  const s = state(), r = s.serversAdmin.records[0]; makeUpdate(r); assert.equal(D.canUpdateAction(r), true); assert.equal(D.nextAction(r).label, 'Обновить службу');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); assert.equal(modal(s).purpose, 'service-update'); assert.equal(modal(s).title, 'Обновить службу'); assert.equal(modal(s).message, 'Обновить службу до 1.4.4 на «Север»? Ключи, настройки, клиенты и приглашения сохранятся. Сеансы VPN прервутся.');
  const before = JSON.stringify({ settings: r.settings, clients: r.access.source.clients, version: r.service.version }); act(s, '1412-sv-modal-cancel'); assert.equal(modal(s), null); assert.equal(r.hasUpdate, true); assert.equal(r.service.version, '1.4.2'); assert.equal(r.access.capabilities.management, false); assert.equal(JSON.stringify({ settings: r.settings, clients: r.access.source.clients, version: r.service.version }), before);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); act(s, '1412-sv-modal-submit'); assert.equal(modal(s), null); assert.equal(r.hasUpdate, false); assert.equal(r.service.version, '1.4.4'); assert.equal(r.service.running, true); assert.equal(r.access.capabilities.management, true); assert.equal(r.showDashboard, true); assert.equal(s.serversAdmin.notice.title, 'Обновить службу'); assert.equal(s.serversAdmin.notice.text, 'Служба обновлена до 1.4.4. Ключи, настройки, клиенты и приглашения сохранены.'); assert.equal(JSON.stringify({ settings: r.settings, clients: r.access.source.clients }), JSON.stringify({ settings: JSON.parse(before).settings, clients: JSON.parse(before).clients }));
  // без missing management gating — не Update, а fallback Retry; при остановленной службе — Start имеет приоритет
  makeUpdate(r); r.access.capabilities.management = true; assert.equal(D.canUpdateAction(r), false); assert.equal(D.nextAction(r).label, 'Повторить'); r.access.capabilities.management = false; r.service.running = false; assert.equal(D.nextAction(r).label, 'Запустить службу');
});

test('Приоритет нескольких команд: TimedOut Retry > BlockedKey/RightsDenied Credentials > Recover > Start > Update > ChannelLost Retry; выбор кнопки и обработчик совпадают', () => {
  const s = state(), r = s.serversAdmin.records[0]; makeUpdate(r); r.channelLost = true; r.requiresStart = true; r.requiresRecovery = true; r.rightsDenied = true; r.blockedByKeyChange = true; r.timedOut = true;
  assert.equal(D.nextAction(r).label, 'Повторить'); r.timedOut = false; assert.equal(D.nextAction(r).label, 'Изменить реквизиты SSH'); r.blockedByKeyChange = false; assert.equal(D.nextAction(r).label, 'Изменить реквизиты SSH'); r.rightsDenied = false; assert.equal(D.nextAction(r).label, 'Восстановить управление'); r.requiresRecovery = false; assert.equal(D.nextAction(r).label, 'Запустить службу'); r.requiresStart = false; assert.equal(D.nextAction(r).label, 'Обновить службу'); r.access.capabilities.management = true; assert.equal(D.canUpdateAction(r), false); assert.equal(D.nextAction(r).label, 'Повторить', 'channelLost fallback после недоступного Update');
  // key/timedOut/requiresRecovery и флаги не очищаются при смене карточки и возврате (кроме runtime direct session)
  r.rightsDenied = true; r.showDashboard = false; s.serversAdmin.selectedId = r.id; s.adminView = 'card'; act(s, '1412-sv-admin-open', { id: 'vps-install' }); assert.equal(r.rightsDenied, true); assert.equal(card(s, r).includes('admin-next-action'), true); assert.equal(D.nextAction(r).label, 'Изменить реквизиты SSH');
});

test('HasPending: PendingStatus/действие/Следующая операция, защита второй операции; обычный «Проверить исход» не shift/успех без подтверждения', () => {
  const s = state(), r = s.serversAdmin.records[0]; makeUpdate(r); const id1 = '11111111111111111111111111111111', id2 = '22222222222222222222222222222222';
  P.addPending(r, { id: id1, scope: 'server', operation: 'restart', initialInstance: 'old-instance', initiator: 'ssh' }); assert.equal(P.pendingStatus(r), 'Исход операции не подтверждён. Идентификатор ' + id1 + '.'); assert.equal(P.pendingAction(r), 'Проверить исход'); let html = card(s, r); assert.equal(html.includes('admin-pending-action'), true); assert.equal(html.includes('admin-pending-next'), false); assert.equal(R.hasPending(r), true); assert.equal(R.canRemoveViaSsh(r), false); assert.equal(R.preview(s, r, 'ssh'), null); assert.equal(W.available(r, 'update'), false); assert.equal(W.available(r, 'reinstall'), false);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'next-action' }); assert.ok(!modal(s)); assert.match(s.serversAdmin.notice.text, /Исход предыдущей операции не подтверждён/); assert.equal(r.hasUpdate, true); assert.equal(P.ops(r).length, 1);
  // сервер ещё не подтвердил restart (instance не изменился/или running=false): не удалять и не считать успехом
  r.service.instanceId = 'old-instance'; r.service.running = true; assert.equal(P.checkOutcome(s, r, {}), false); assert.equal(P.ops(r).length, 1); assert.match(s.serversAdmin.notice.text, /Исход операции не подтверждён/); assert.equal(P.checkOutcome(s, r, {}), false); assert.equal(P.ops(r).length, 1, 'повторный клик без подтверждения тоже не очищает');
  r.service.instanceId = 'new-instance'; assert.equal(P.checkOutcome(s, r, {}), true); assert.equal(P.ops(r).length, 0); assert.equal(s.serversAdmin.notice.text, 'Перезапуск подтверждён. Служба работает.'); assert.equal(R.hasPending(r), false); assert.equal(W.available(r, 'update'), true); assert.equal(P.checkOutcome(s, r, {}), false, 'после последней операции клик no-op');
  P.addPending(r, { id: id1 }); P.addPending(r, { id: id2, issuedInvitation: true }); assert.match(P.pendingStatus(r), /Всего операций для проверки: 2\./); html = card(s, r); assert.equal(html.includes('admin-pending-next'), true); act(s, '1412-sv-admin-action', { id: r.id, act: 'pending-next' }); assert.equal(P.pendingStatus(r), 'Приглашение выдано. Идентификатор ' + id2 + '. Всего операций для проверки: 2.'); assert.equal(P.pendingAction(r), 'Открыть приглашение'); assert.equal(s.serversAdmin.notice.text, 'Выбрана следующая операция для проверки.');
});

test('InvitationWindow: issued.Id подтверждается только после успешного показа (ContentRendered); ошибка до показа/несовпадение issued.Id сохраняет элемент; соседние операции целы', () => {
  const s = state(), r = s.serversAdmin.records[0]; const id1 = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', id2 = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
  P.addPending(r, { id: id1, scope: 'client', operation: 'add', idempotentIssuance: true, issuedInvitation: { id: id1, value: '', adminRole: true } }); P.addPending(r, { id: id2 });
  let opened = null; assert.equal(P.checkOutcome(s, r, { openInvitation: (issued) => { opened = issued; return true; } }), false); assert.equal(opened, null, 'окно не вызывается при пустом value'); assert.equal(P.ops(r).length, 2); assert.match(s.serversAdmin.notice.text, /Не удалось показать приглашение/);
  r.pendingOps[0].issuedInvitation.value = 'MIGA-INVITE: fictional'; assert.equal(P.checkOutcome(s, r, { openInvitation: () => { throw new Error('must not open invalid'); } }), false); assert.equal(P.ops(r).length, 2, 'невалидное приглашение отклоняется до показа');
  r.pendingOps[0].issuedInvitation.value = 'MIGA-INVITE:' + JSON.stringify({ name: 'Выданный узел', host: '203.0.113.70', firstPort: 10000, lastPort: 15000, profileId: 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', admin: true, deviceBound: true, claim: true }); assert.equal(P.checkOutcome(s, r, { openInvitation: () => { throw new Error('render failed'); } }), false); assert.equal(P.ops(r).length, 2);
  r.pendingOps[0].issuedInvitation.id = 'cccccccccccccccccccccccccccccccc'; let called = 0;
  const openFake = (issued) => { called++; s.serversAdmin.modal = { type: 'issued-invitation', cardId: r.id, issued }; return true; };
  assert.equal(P.checkOutcome(s, r, { openInvitation: openFake }), true); assert.equal(called, 1); assert.equal(P.ops(r).length, 2, 'до рендера элемент ещё в очереди'); assert.ok(r.pendingInvitationAck); assert.equal(P.afterRender(s, { querySelector: () => null }), false); assert.equal(P.ops(r).length, 2, 'сорванный рендер сохраняет элемент');
  assert.equal(P.checkOutcome(s, r, { openInvitation: openFake }), true); assert.equal(P.afterRender(s, renderedRoot(r.pendingInvitationAck)), false); assert.equal(P.ops(r).length, 2, 'подтверждение идёт по issued.Id, а не по позиции');
  r.pendingOps[0].issuedInvitation.id = id1; let shown = null; const openShown = (issued) => { shown = issued; s.serversAdmin.modal = { type: 'issued-invitation', cardId: r.id, issued }; return true; };
  assert.equal(P.checkOutcome(s, r, { openInvitation: openShown }), true); assert.equal(shown.id, id1); assert.equal(P.ops(r).length, 2, 'до фактической отрисовки не удалено'); assert.equal(P.afterRender(s, renderedRoot(r.pendingInvitationAck)), true); assert.equal(P.ops(r).length, 1); assert.equal(P.ops(r)[0].id, id2, 'соседняя операция сохранена'); assert.equal(P.pendingStatus(r), 'Исход операции не подтверждён. Идентификатор ' + id2 + '.');
});

test('CanRecoverIssuance/RequiredCheckInitiator: подтверждение запроса с прежним Id, отказ/отмена, потеря канала, unknown→повтор; issued window после успешного запроса; соседние операции и UI-модалка', () => {
  const s = state(), r = s.serversAdmin.records[0]; const id1 = 'dddddddddddddddddddddddddddddddd', id2 = 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee';
  P.addPending(r, { id: id1, scope: 'client', operation: 'add', idempotentIssuance: true, initiator: 'ssh', recoverOutcome: 'unknown' }); P.addPending(r, { id: id2 });
  assert.equal(P.canRecoverIssuance(r), true); assert.equal(P.requiredCheckInitiator(r), 'ssh'); assert.equal(P.checkOutcome(s, r, {}), false); assert.equal(P.ops(r).length, 2, 'без подтверждения recover не запускается');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'pending-action' }); assert.equal(modal(s).purpose, 'pending-recover'); assert.equal(modal(s).title, 'Проверить исход'); assert.equal(modal(s).message, 'Запросить результат выдачи в исходном канале с прежним идентификатором?'); act(s, '1412-sv-modal-cancel'); assert.equal(P.ops(r).length, 2); assert.equal(modal(s), null);
  act(s, '1412-sv-admin-action', { id: r.id, act: 'pending-action' }); act(s, '1412-sv-modal-submit'); assert.equal(r.lastAdminOperationRequest.id, id1); assert.equal(P.ops(r).length, 2, 'unknown исход сохранён'); assert.match(s.serversAdmin.notice.text, /Исход операции не подтверждён\. Повторите проверку/); assert.ok(!modal(s));
  r.pendingOps[0].recoverOutcome = 'issued'; // повтор после unknown
  // потеря канала: владельцы отключены
  const saved = r.sshOwners.map((o) => ({ connected: o.connected, confirmed: o.confirmed }));
  r.sshOwners.forEach((o) => { o.connected = false; o.confirmed = false; }); O.syncCard(r); assert.equal(P.currentInitiator(r), null); assert.equal(P.checkOutcome(s, r, { recover: true }), false); assert.equal(P.ops(r).length, 2); assert.match(s.serversAdmin.notice.text, /исходном канале/);
  r.sshOwners.forEach((o, i) => { o.connected = saved[i].connected; o.confirmed = saved[i].confirmed; }); O.syncCard(r); assert.equal(P.currentInitiator(r), 'ssh');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'pending-action' }); act(s, '1412-sv-modal-submit'); assert.equal(modal(s).type, 'issued-invitation'); assert.equal(modal(s).title, 'Поделиться приглашением MIGA'); assert.equal(modal(s).issued.id, id1); assert.match(modal(s).issued.value, /^MIGA-INVITE:/); assert.equal(P.ops(r).length, 2, 'до post-render приглашение ещё в очереди'); assert.ok(r.pendingInvitationAck); assert.equal(P.afterRender(s, renderedRoot(r.pendingInvitationAck)), true); assert.equal(P.ops(r).length, 1, 'после ContentRendered подтверждён именно issued.Id, соседняя операция сохранена'); assert.equal(P.ops(r)[0].id, id2); assert.equal(r.lastAdminOperationRequest.id, id1);
});

test('Достижимый через UI pending: restart с nextRestartOutcome=unknown создаёт очередь; проверка исхода снимает только после подтверждения; потеря канала/повтор; разблокировка после последней операции и смена VPS', () => {
  const s = state('servers-admin-list-dark'), r = s.serversAdmin.records.find((x) => x.id === 'vps-south'); s.serversAdmin.selectedId = r.id; s.adminView = 'card'; D.toggle(s, r); assert.equal(D.isDirectConnected(r), true); const inst = r.service.instanceId = r.service.instanceId || 'instance-direct-old'; r.nextRestartOutcome = 'unknown'; act(s, '1412-sv-admin-action', { id: r.id, act: 'restart-server' });
  assert.equal(P.ops(r).length, 1); assert.equal(P.ops(r)[0].operation, 'restart'); assert.equal(P.ops(r)[0].initialInstance, inst); assert.notEqual(r.service.instanceId, inst); assert.equal(r.nextRestartOutcome, ''); assert.equal(R.hasPending(r), true); assert.equal(D.continueAccess(s, r), false); assert.match(s.serversAdmin.notice.text, /Исход предыдущей операции не подтверждён/);
  // потеря direct-канала до проверки: проверка исхода не удаляет операцию
  D.lose(r, 'retry'); assert.equal(P.currentInitiator(r), null); assert.equal(R.hasPending(r), true); act(s, '1412-sv-admin-action', { id: r.id, act: 'pending-action' }); assert.equal(P.ops(r).length, 1); assert.match(s.serversAdmin.notice.text, /канал недоступен/);
  assert.equal(D.continueAccess(s, r), false, 'pending защищает NextAction-повтор'); assert.equal(D.toggle(s, r), true); assert.equal(D.isDirectConnected(r), true); assert.equal(P.ops(r).length, 1); assert.match(s.serversAdmin.notice.text, /Сеанс MIGA открыт/);
  // соседняя карточка/возврат сохраняет очередь
  s.serversAdmin.selectedId = r.id; act(s, '1412-sv-admin-open', { id: 'vps-west' }); assert.equal(P.ops(r).length, 1); act(s, '1412-sv-admin-open', { id: r.id }); assert.match(card(s, r), /admin-pending-block/); assert.equal(P.currentInitiator(r), null); assert.equal(D.toggle(s, r), true, 'после смены карточки нужно вновь открыть direct для проверки исхода');
  act(s, '1412-sv-admin-action', { id: r.id, act: 'pending-action' }); assert.equal(P.ops(r).length, 0); assert.equal(s.serversAdmin.notice.text, 'Перезапуск подтверждён. Служба работает.'); assert.equal(R.hasPending(r), false); assert.equal(W.available(r, 'update'), true); assert.equal(P.checkOutcome(s, r, {}), false, 'повторный клик после последней операции ничего не удаляет');
});
console.log(`\nИтого G-10 acceptance NextAction/pending 1.4.12: ${passed}/${passed + failed} PASS`);
if (failed) process.exitCode = 1;
