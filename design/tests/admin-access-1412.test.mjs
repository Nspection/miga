// Windows 1.4.12 modern admin access (roles, pending admin invitations, sessions) model checks.
// Run: node design/tests/admin-access-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'admin-access', 'model', 'view', 'servers-view', 'admin-access-view', 'routing', 'routing-view', 'settings', 'settings-view', 'exchange', 'exchange-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, A = M.win1412adminaccess;
const VIEW = M.win1412adminaccessview;
let pass = 0, fail = 0;
function test(name, fn) { try { fn(); pass++; console.log('PASS  ' + name); } catch (e) { fail++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const st = () => N.createState('servers-admin-clients-dark');
const rec = (s) => s.serversAdmin.records[0];
const acc = (s) => rec(s).access;
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const ch = (s, kind, field, value, checked) => S.handleChange(s, { dataset: { change: kind, field: field || '' }, value: String(value == null ? '' : value), checked: !!checked });
const yes = (s) => act(s, '1412-adm-confirm-yes');
const no = (s) => act(s, '1412-adm-confirm-no');
const edit = (s, id) => act(s, '1412-adm-client-edit', { id });

test('Современный сценарий: per-VPS клиенты, роли, pending-администратор и скрытая строка', () => {
  const s = st(); assert.equal(A.hasModern(s), true); assert.equal(rec(s).id, 'vps-north');
  const a = acc(s); assert.equal(a.clients.length, 5); assert.equal(a.sessions.length, 3);
  assert.equal(VIEW.clientsView(s).includes('adm-clients-list'), true);
  assert.equal(VIEW.clientsView(s).includes('client-pending'), true);
  const pending = a.clients.find((x) => x.id === 'client-pending');
  assert.equal(pending.role, 'admin'); assert.equal(pending.pending, true);
  assert.match(A.accessLabel(pending), /Администратор · ожидает активации/);
  assert.match(A.accessLabel(a.clients.find((x) => x.id === 'client-alpha')), /^VPN · ID client-alpha$/);
  assert.match(A.accessLabel(a.clients.find((x) => x.id === 'client-hidden')), /^Сведения недоступны$/);
  assert.match(A.countLabel(a.clients.find((x) => x.id === 'client-beta')), /Сеансов 1 \/ общий/);
  assert.equal(A.hasModern(N.createState('ref-invitations')), true, 'стартовый экран эталона с первого кадра использует modern-модель и обработчики');
  assert.equal(A.hasModern(N.createState('admin-card-dark')), true, 'обычный вход из карточки теперь modern');
});

test('Редактор: черновик и защита ухода; отмена подтверждения оставляет поля, подтверждение переходит', () => {
  const s = st(), a = acc(s); edit(s, 'client-alpha');
  assert.equal(a.ui.mode, 'edit'); assert.equal(A.hasDraft(rec(s)), false);
  ch(s, '1412-adm-client-name', '', 'Новое имя'); assert.equal(A.hasDraft(rec(s)), true);
  assert.equal(S.setAdminSection(s, 'sessions'), false); assert.equal(a.ui.confirm.kind, 'discard');
  assert.equal(A.confirmMessage(a.ui.confirm, rec(s)), 'Отказаться от несохранённых изменений приглашения?');
  no(s); assert.equal(a.ui.mode, 'edit'); assert.equal(a.ui.draft.name, 'Новое имя'); assert.equal(s.adminSection, 'clients');
  assert.equal(S.setAdminSection(s, 'sessions'), false); yes(s);
  assert.equal(s.adminSection, 'sessions'); assert.equal(a.ui.mode, 'list'); assert.equal(a.ui.draft, null);
  S.setAdminSection(s, 'clients'); edit(s, 'client-alpha'); ch(s, '1412-adm-client-name', '', 'Ещё имя');
  assert.equal(S.adminBack(s), false); assert.equal(a.ui.confirm.kind, 'discard'); no(s); assert.equal(a.ui.mode, 'edit');
  assert.equal(S.adminBack(s), false); yes(s); assert.equal(s.adminView, 'card'); assert.equal(s.section, 'servers');
});

test('Повышение пользователя: подтверждение, отдельное pending-приглашение, исходный VPN не меняется', () => {
  const s = st(), a = acc(s), r = rec(s); const before = JSON.stringify(a.source.clients.find((x) => x.id === 'client-alpha'));
  edit(s, 'client-alpha'); ch(s, '1412-adm-client-role', '', '', true);
  assert.equal(A.promote(rec(s)), true); assert.equal(A.saveLabel(rec(s)), 'Новое приглашение администратора…');
  assert.match(A.roleHint(rec(s)), /отдельное одноразовое приглашение/);
  act(s, '1412-adm-client-save'); assert.equal(a.ui.confirm.kind, 'promote');
  assert.equal(A.confirmMessage(a.ui.confirm, r), 'Создать отдельное приглашение администратора для одного устройства? Исходный VPN и его параметры останутся без изменений.');
  no(s); assert.equal(a.ui.mode, 'edit'); assert.equal(JSON.stringify(a.source.clients.find((x) => x.id === 'client-alpha')), before);
  act(s, '1412-adm-client-save'); yes(s);
  assert.equal(a.ui.mode, 'edit'); assert.equal(a.ui.selectedId, null); assert.equal(a.ui.draft.name, 'Тестовый ноутбук');
  assert.equal(a.ui.draft.role, true); assert.equal(a.ui.draft.limit, '1'); assert.equal(a.ui.draft.days, '7');
  assert.equal(a.source.clients.length, 5, 'подтверждение ещё не выдаёт приглашение');
  act(s, '1412-adm-client-save');
  assert.equal(a.source.clients.length, 6); assert.equal(a.ui.mode, 'list');
  const old = a.clients.find((x) => x.id === 'client-alpha');
  assert.equal(old.role, 'user'); assert.equal(old.sessions, 1);
  const placed = a.clients.find((x) => x.id.startsWith('client-new-'));
  assert.equal(placed.role, 'admin'); assert.equal(placed.pending, true); assert.equal(placed.sessions, 0); assert.equal(placed.name, 'Тестовый ноутбук');
  assert.match(A.accessLabel(placed), /Администратор · ожидает активации/);
});

test('Pending-администратор: снятие роли = отзыв одноразового приглашения; отмена ничего не меняет', () => {
  const s = st(), a = acc(s); edit(s, 'client-pending'); ch(s, '1412-adm-client-role', '', '', false);
  assert.equal(A.cancelClaim(rec(s)), true); assert.equal(A.saveLabel(rec(s)), 'Отозвать приглашение…');
  act(s, '1412-adm-client-save'); assert.equal(a.ui.confirm.kind, 'revoke-pending');
  assert.equal(A.confirmMessage(a.ui.confirm, rec(s)), 'Отозвать одноразовое приглашение? Активировать его больше не получится. При необходимости выдайте новое приглашение VPN.');
  no(s); assert.equal(!!a.source.clients.find((x) => x.id === 'client-pending'), true); assert.equal(a.ui.mode, 'edit');
  act(s, '1412-adm-client-save'); yes(s);
  assert.equal(a.clients.some((x) => x.id === 'client-pending'), false); assert.equal(a.ui.mode, 'list');
  assert.equal(a.sessions.length, 3); assert.equal(rec(s).sessions.length, 3);
  assert.match(s.serversAdmin.notice.text, /Одноразовое приглашение отозвано/);
});

test('Отключить текущие сеансы vs отозвать доступ: приглашение остаётся / удаляется вместе с сеансами', () => {
  const s = st(), a = acc(s); edit(s, 'client-alpha');
  act(s, '1412-adm-client-disconnect'); assert.equal(a.ui.confirm.kind, 'disconnect');
  assert.equal(A.confirmMessage(a.ui.confirm, rec(s)), 'Отключить текущие сеансы? Устройство сможет подключиться снова.');
  no(s); assert.equal(a.sessions.length, 3); yesLaterDisconnect(); function yesLaterDisconnect() {}
  act(s, '1412-adm-client-disconnect'); yes(s);
  assert.equal(a.clients.find((x) => x.id === 'client-alpha').sessions, 0);
  assert.equal(a.clients.some((x) => x.id === 'client-alpha'), true); assert.equal(a.sessions.length, 2);
  assert.equal(rec(s).sessions.length, 2); assert.match(S.serviceLine(rec(s)), /Сеансов 2 из 64/);
  assert.equal(a.ui.mode, 'edit'); assert.equal(S.adminBack(s), true, 'после отключения черновика нет — назад без вопроса');
  edit(s, 'client-beta'); act(s, '1412-adm-client-revoke'); assert.equal(a.ui.confirm.kind, 'revoke');
  assert.equal(A.confirmMessage(a.ui.confirm, rec(s)), 'Отозвать доступ и закрыть все его подключения? Повторный вход по этому приглашению станет невозможен.');
  no(s); assert.equal(a.clients.some((x) => x.id === 'client-beta'), true);
  act(s, '1412-adm-client-revoke'); yes(s);
  assert.equal(a.clients.some((x) => x.id === 'client-beta'), false); assert.equal(a.sessions.some((x) => x.clientId === 'client-beta'), false);
  assert.equal(a.ui.mode, 'list');
  assert.equal(a.sessions.some((x) => x.self), true);
});

test('Валидация: имя, лимит, срок, admin_claim и ограничение роли по SSH — без мутаций и без потери полей', () => {
  const s = st(), a = acc(s), r = rec(s); act(s, '1412-adm-client-new');
  ch(s, '1412-adm-client-name', '', '   '); act(s, '1412-adm-client-save');
  assert.match(a.ui.error, /Укажите имя/); assert.equal(a.source.clients.length, 5);
  ch(s, '1412-adm-client-name', '', 'Новый гость'); ch(s, '1412-adm-client-limit', '', '513'); act(s, '1412-adm-client-save');
  assert.match(a.ui.error, /Лимит подключений/); assert.equal(a.ui.draft.name, 'Новый гость');
  ch(s, '1412-adm-client-limit', '', '0'); ch(s, '1412-adm-client-days', '', '0'); act(s, '1412-adm-client-save');
  assert.match(a.ui.error, /Укажите срок действия приглашения/);
  ch(s, '1412-adm-client-days', '', '3');
  r.access.capabilities.admin_claim = false; ch(s, '1412-adm-client-role', '', '', true); act(s, '1412-adm-client-save');
  assert.equal(a.ui.error, 'Для одноразовых приглашений администратора обновите MIGA на сервере.'); assert.equal(a.source.clients.length, 5);
  r.access.capabilities.admin_claim = true; ch(s, '1412-adm-client-role', '', '', false); ch(s, '1412-adm-client-days', '', '3'); act(s, '1412-adm-client-save');
  const added = a.source.clients.find((x) => x.name === 'Новый гость'); assert.ok(added); assert.equal(added.pending, false); assert.equal(added.role, 'user');
  assert.equal(added.limit, 0); assert.ok(added.expiryAt > 0);
  r.service.running = false; act(s, '1412-adm-client-new'); assert.equal(A.roleDisabled(r), true);
  assert.equal(A.roleRestriction(r), 'Изменение роли по SSH доступно при запущенной службе MIGA.');
  ch(s, '1412-adm-client-name', '', 'Админ-гость'); ch(s, '1412-adm-client-role', '', '', true); act(s, '1412-adm-client-save');
  assert.match(a.ui.error, /Изменение роли по SSH доступно при запущенной службе MIGA/); assert.equal(a.source.clients.length, 6);
  r.service.running = true; ch(s, '1412-adm-client-role', '', '', false); act(s, '1412-adm-client-save'); assert.equal(a.source.clients.length, 7);
});

test('Нет admin_claim/client_roles/client_expiry: соответствующие поля скрываются и не требуются', () => {
  const s = st(), r = rec(s), a = acc(s); r.access.capabilities.client_roles = false; r.access.capabilities.client_expiry = false;
  act(s, '1412-adm-client-new'); assert.equal(A.roleVisible(r), false); assert.equal(A.roleHint(r), 'Только подключение к VPN.');
  ch(s, '1412-adm-client-name', '', 'Без срока'); act(s, '1412-adm-client-save');
  const added = a.source.clients.find((x) => x.name === 'Без срока'); assert.ok(added); assert.equal(added.expiryAt, 0);
  r.access.capabilities.client_roles = true; r.access.capabilities.admin_claim = false;
  act(s, '1412-adm-client-new'); assert.equal(A.roleHint(r), 'Для одноразовых приглашений администратора обновите MIGA на сервере.');
});

test('Скрытая строка: только чтение, без сохранения, отключения и отзыва', () => {
  const s = st(), a = acc(s); edit(s, 'client-hidden'); assert.equal(a.ui.mode, 'edit'); assert.equal(a.ui.selectedId, 'client-hidden');
  assert.equal(A.hasDraft(rec(s)), false); assert.equal(A.validateDraft(rec(s)), 'Сведения недоступны.');
  const html = VIEW.clientsView(s);
  assert.match(html, /data-testid="adm-client-name"[^>]*disabled/); assert.equal(html.includes('data-testid="adm-client-save"'), false);
  const before = JSON.stringify(a.source.clients); act(s, '1412-adm-client-save'); act(s, '1412-adm-client-disconnect'); act(s, '1412-adm-client-revoke');
  assert.equal(JSON.stringify(a.source.clients), before); assert.equal(a.ui.confirm, null); assert.equal(a.ui.mode, 'edit');
});

test('Снятие роли активного администратора идёт через обычное сохранение', () => {
  const s = st(), a = acc(s); edit(s, 'client-admin'); ch(s, '1412-adm-client-role', '', '', false);
  assert.equal(A.hasDraft(rec(s)), true); act(s, '1412-adm-client-save');
  const row = a.clients.find((x) => x.id === 'client-admin'); assert.equal(row.role, 'user'); assert.equal(row.pending, false);
  assert.equal(row.revision, 4); assert.equal(a.ui.mode, 'list');
});

test('Конфликт ревизий при сохранении: актуальный снимок, поля черновика сохранены, повтор применяет правку', () => {
  const s = st(), a = acc(s), src = a.source.clients.find((x) => x.id === 'client-alpha');
  src.revision = 9; src.name = 'Сервер обновил имя';
  edit(s, 'client-alpha'); ch(s, '1412-adm-client-name', '', 'Локальное имя'); act(s, '1412-adm-client-save');
  assert.equal(a.ui.mode, 'edit'); assert.equal(a.ui.draft.name, 'Локальное имя');
  assert.equal(A.currentClient(rec(s)).name, 'Сервер обновил имя'); assert.equal(A.currentClient(rec(s)).revision, 9);
  assert.match(s.serversAdmin.notice.text, /На сервере изменилось приглашение\. Актуальная ревизия 9\./);
  assert.match(s.serversAdmin.notice.text, /Ваши правки сохранены в полях/);
  act(s, '1412-adm-client-save'); const row = a.clients.find((x) => x.id === 'client-alpha');
  assert.equal(row.name, 'Локальное имя'); assert.equal(row.revision, 10); assert.equal(a.ui.mode, 'list');
});

test('Обновление списка читает серверный источник, ошибка не подменяет снимок, повтор очищает ошибку', () => {
  const s = st(), a = acc(s); a.source.clients.push({ id: 'client-remote', name: 'Другой ноутбук', limit: 2, role: 'user', revision: 1, expiryAt: 0, pending: false, hasDetails: true });
  a.failNextRefresh = true; act(s, '1412-adm-client-refresh');
  assert.match(a.ui.refreshError, /Не удалось обновить список приглашений/); assert.equal(a.ui.lastRefresh, ''); assert.equal(a.clients.some((x) => x.id === 'client-remote'), false);
  act(s, '1412-adm-client-refresh');
  assert.equal(a.ui.refreshError, ''); assert.equal(a.clients.some((x) => x.id === 'client-remote'), true); assert.ok(a.ui.lastRefresh);
  a.source.clients = a.source.clients.filter((x) => x.id !== 'client-remote'); a.clients = a.clients.filter((x) => x.id !== 'client-remote');
});

test('Сеансы: пагинация по 2, self защищён, canDisconnect=false защищён, отключение пересчитывает клиента', () => {
  const s = st(), a = acc(s); assert.equal(S.setAdminSection(s, 'sessions'), true); assert.equal(s.adminSection, 'sessions');
  assert.match(VIEW.sessionsView(s, rec(s)), /Сеансы · 3/);
  const p1 = VIEW.sessionsView(s, rec(s)); assert.equal(p1.includes('adm-session-sess-alpha'), true); assert.equal(p1.includes('adm-session-sess-self'), false);
  act(s, '1412-adm-sessions-next'); assert.equal(a.ui.sessionPage, 1);
  const p2 = VIEW.sessionsView(s, rec(s)); assert.equal(p2.includes('adm-session-sess-alpha'), false); assert.equal(p2.includes('adm-session-sess-self'), true);
  assert.match(p2, /Страница 2 из 2/); assert.equal(p2.includes('adm-session-disconnect-sess-self'), false);
  act(s, '1412-adm-session-disconnect', { id: 'sess-self' }); assert.equal(a.ui.confirm, null);
  a.source.sessions.find((x) => x.id === 'sess-beta').canDisconnect = false; act(s, '1412-adm-session-refresh');
  act(s, '1412-adm-session-disconnect', { id: 'sess-beta' }); assert.equal(a.ui.confirm, null);
  act(s, '1412-adm-session-disconnect', { id: 'sess-alpha' }); assert.equal(a.ui.confirm.kind, 'session-disconnect');
  assert.equal(A.confirmMessage(a.ui.confirm, rec(s)), 'Отключить выбранный сеанс?'); yes(s);
  assert.equal(a.sessions.length, 2); assert.equal(a.clients.find((x) => x.id === 'client-alpha').sessions, 0);
  assert.equal(a.clients.find((x) => x.id === 'client-beta').sessions, 1); assert.equal(rec(s).sessions.length, 2);
  a.failNextRefresh = true; act(s, '1412-adm-session-refresh'); assert.match(a.ui.refreshError, /Не удалось обновить список сеансов/);
  act(s, '1412-adm-session-refresh'); assert.equal(a.ui.refreshError, '');
});

test('Общий лимит сервера: валидация 1–512, обновление настроек и ревизии', () => {
  const s = st(), a = acc(s), r = rec(s); act(s, '1412-adm-clients-settings-toggle'); assert.equal(a.ui.settingsOpen, true);
  assert.equal(a.ui.maxSessionsDraft, '64'); ch(s, '1412-adm-max-sessions', '', '0'); act(s, '1412-adm-clients-settings-save');
  assert.match(s.ui.alert.message, /1–512/); assert.equal(r.settings.maxSessions, 64); s.ui.alert = null;
  ch(s, '1412-adm-max-sessions', '', '128'); act(s, '1412-adm-clients-settings-save');
  assert.equal(r.settings.maxSessions, 128); assert.equal(r.settings.revision, 8); assert.match(s.serversAdmin.notice.text, /128/);
  assert.match(VIEW.clientsView(s), /Общий лимит · 128/);
});

test('Обычная навигация: modern включён для рабочих VPS, но их клиенты/сеансы независимы', () => {
  const s = N.createState('servers-admin-list-dark'), rs = s.serversAdmin.records;
  assert.equal(rs.length, 3); assert.equal(rs.every((r) => !!r.access), true);
  assert.notEqual(rs[0].access, rs[1].access); assert.notEqual(rs[0].access.source, rs[1].access.source);
  assert.equal(rs[0].access.sessions.length, 3); assert.equal(rs[1].access.sessions.length, 1); assert.equal(rs[2].access.sessions.length, 0);
  const southBefore = JSON.stringify(rs[1].access.source);
  assert.equal(S.openSection(s, rs[0], 'clients'), true); assert.equal(A.hasModern(s), true);
  act(s, '1412-adm-client-new'); ch(s, '1412-adm-client-name', '', 'Только для Севера'); ch(s, '1412-adm-client-days', '', '4'); act(s, '1412-adm-client-save');
  assert.equal(rs[0].access.source.clients.some((c) => c.name === 'Только для Севера'), true);
  assert.equal(JSON.stringify(rs[1].access.source), southBefore); assert.equal(rs[1].access.source.clients.some((c) => c.name === 'Только для Севера'), false);
  assert.equal(rs[1].access.sessions[0].id, 'sess-south');
  assert.equal(S.openSection(s, rs[1], 'sessions'), true); assert.equal(rs[1].access.ui.mode, 'list'); assert.equal(s.serversAdmin.selectedId, rs[1].id);
  assert.equal(A.hasModern(s), false); assert.equal(A.hasModernSessions(s), true);
  // Эталонный ref-invitations и его светлая копия используют тот же modern-слой с первого кадра:
  // 8 исходных строк — это record.access, после Сеансы→Приглашения они не подменяются на 5 других.
  const ref = N.createState('ref-invitations');
  assert.equal(ref.serversAdmin.records.every((r) => !!r.access), true);
  assert.equal(A.hasModern(ref), true);
  assert.equal(ref.serversAdmin.records.every((r) => r.access.clients.length === 8), true);
  assert.equal(ref.serversAdmin.records[0].access.clients[1].name, 'Рабочий ноутбук для тестов');
  assert.equal(ref.invitations.rows === ref.serversAdmin.records[0].access.clients, true);
  const shape = (r) => JSON.stringify(r.access.clients.map((c) => ({ id: c.id, name: c.name, role: c.role, expiryAt: c.expiryAt, limit: c.limit, sessions: c.sessions })));
  const initialShape = shape(ref.serversAdmin.records[0]);
  const otherServers = structuredClone(ref.serversAdmin.records.slice(1));
  assert.equal(S.setAdminSection(ref, 'sessions'), true); assert.equal(A.hasModernSessions(ref), true);
  assert.equal(S.setAdminSection(ref, 'clients'), true); assert.equal(A.hasModern(ref), true);
  assert.equal(shape(ref.serversAdmin.records[0]), initialShape, 'id/имена/роли/сроки/лимиты/числа сеансов совпадают после Сеансы→Приглашения');
  assert.deepEqual(ref.serversAdmin.records.slice(1), otherServers);
  // Правка с первого экрана идёт modern-обработчиками и сохраняется.
  act(ref, '1412-adm-client-edit', { id: ref.serversAdmin.records[0].access.clients[0].id });
  ch(ref, '1412-adm-client-name', '', 'Переименовано с первого экрана'); ch(ref, '1412-adm-client-limit', '', '2'); act(ref, '1412-adm-client-save');
  assert.equal(ref.serversAdmin.records[0].access.clients.length, 8);
  assert.equal(ref.serversAdmin.records[0].access.clients[0].name, 'Переименовано с первого экрана');
  assert.equal(ref.serversAdmin.records[0].access.clients[0].limit, 2);
  assert.deepEqual(ref.serversAdmin.records.slice(1), otherServers);
  // Возврат через карточку/список: правка сохраняется, Юг/Запад не затронуты.
  assert.equal(S.adminBack(ref), true); assert.equal(A.hasModern(ref), true);
  assert.equal(S.openSection(ref, ref.serversAdmin.records[0], 'clients'), true);
  assert.equal(ref.serversAdmin.records[0].access.clients[0].name, 'Переименовано с первого экрана');
  assert.deepEqual(ref.serversAdmin.records.slice(1), otherServers);
  assert.notEqual(ref.serversAdmin.records[0].access.clients, ref.serversAdmin.records[1].access.clients);
  const light = N.createState('invitations-light');
  assert.equal(light.serversAdmin.records.every((r) => !!r.access), true); assert.equal(A.hasModern(light), true);
  const lightShape = shape(light.serversAdmin.records[0]); const lightPeers = structuredClone(light.serversAdmin.records.slice(1));
  assert.equal(S.setAdminSection(light, 'sessions'), true); assert.equal(A.hasModernSessions(light), true);
  assert.equal(S.setAdminSection(light, 'clients'), true); assert.equal(A.hasModern(light), true);
  assert.equal(shape(light.serversAdmin.records[0]), lightShape);
  assert.equal(light.invitations.rows === light.serversAdmin.records[0].access.clients, true);
  assert.deepEqual(light.serversAdmin.records.slice(1), lightPeers);
});

test('Уход через боковую панель из редактора с черновиком: подтверждение, отмена сохраняет поля, подтверждение переходит', () => {
  const s = st(), r = rec(s), a = r.access; const original = a.source.clients.find((c) => c.id === 'client-alpha').name;
  edit(s, 'client-alpha'); ch(s, '1412-adm-client-name', '', 'Черновик для боковой панели');
  assert.equal(A.blockLeave(s, { kind: 'nav', section: 'tunnel' }), true);
  assert.equal(a.ui.confirm.kind, 'discard'); assert.equal(a.ui.confirm.next.kind, 'nav'); assert.equal(s.section, 'invitations');
  act(s, '1412-adm-confirm-no'); assert.equal(s.section, 'invitations'); assert.equal(a.ui.mode, 'edit');
  assert.equal(a.ui.draft.name, 'Черновик для боковой панели');
  assert.equal(A.blockLeave(s, { kind: 'nav', section: 'tunnel' }), true);
  act(s, '1412-adm-confirm-yes');
  assert.equal(s.section, 'tunnel'); assert.equal(a.ui.mode, 'list'); assert.equal(a.ui.draft, null);
  assert.equal(a.source.clients.find((c) => c.id === 'client-alpha').name, original);
});

test('Два одноимённых VPS с общими id клиентов: записи, лимиты, ревизии и сеансы изолированы; переход туда-обратно сохраняет оба', () => {
  const s = N.createState('servers-admin-same-name-dark'); const [a, b] = s.serversAdmin.records;
  assert.equal(a.displayName, b.displayName); assert.equal(a.displayName, 'Одинаковый узел');
  assert.equal(a.access.source.clients[0].id, 'client-alpha'); assert.equal(b.access.source.clients[0].id, 'client-alpha');
  assert.notEqual(a.access.source.clients, b.access.source.clients); assert.notEqual(a.access, b.access);
  assert.equal(a.accessCapabilities, undefined);
  assert.equal(b.accessCapabilities.client_roles, true); // явная возможность второго (по приглашению) VPS
  assert.equal(b.access.capabilities.client_roles, true); assert.equal(b.access.capabilities.admin_claim, true); assert.equal(b.access.capabilities.client_expiry, true);
  assert.equal(S.openSection(s, a, 'clients'), true); assert.equal(s.serversAdmin.selectedId, 'vps-same-ssh');
  const alphaBefore = JSON.stringify(b.access.source.clients.find((c) => c.id === 'client-alpha')); const bSource0 = JSON.stringify(b.access.source);
  edit(s, 'client-alpha'); ch(s, '1412-adm-client-name', '', 'Первый VPS — имя'); ch(s, '1412-adm-client-limit', '', '2'); act(s, '1412-adm-client-save');
  edit(s, 'client-alpha'); act(s, '1412-adm-client-disconnect'); act(s, '1412-adm-confirm-yes');
  act(s, '1412-adm-clients-settings-toggle'); ch(s, '1412-adm-max-sessions', '', '48'); act(s, '1412-adm-clients-settings-save');
  const firstAfter = JSON.stringify(a.access.source.clients.find((c) => c.id === 'client-alpha'));
  assert.match(firstAfter, /Первый VPS — имя/); assert.equal(a.settings.maxSessions, 48);
  assert.equal(a.access.clients.find((c) => c.id === 'client-alpha').sessions, 0);
  assert.equal(a.access.clients.find((c) => c.id === 'client-alpha').revision, 5);
  assert.equal(a.access.source.sessions.some((x) => x.clientId === 'client-alpha'), false);
  assert.equal(JSON.stringify(b.access.source), bSource0, 'изменения первого VPS не затронули второй');
  assert.equal(JSON.stringify(b.access.source.clients.find((c) => c.id === 'client-alpha')), alphaBefore);
  // Второй VPS с тем же именем и теми же id клиентов: правим имя/лимит, повышаем до отдельного pending-администратора, отключаем сеанс, меняем лимит сервера.
  assert.equal(S.openSection(s, b, 'clients'), true); assert.equal(s.serversAdmin.selectedId, 'vps-same-vpn');
  assert.equal(b.access.clients.find((c) => c.id === 'client-alpha').name, 'Тестовый ноутбук');
  assert.equal(b.access.clients.find((c) => c.id === 'client-alpha').sessions, 1);
  edit(s, 'client-alpha'); ch(s, '1412-adm-client-name', '', 'Второй VPS — имя'); ch(s, '1412-adm-client-limit', '', '3'); ch(s, '1412-adm-client-role', '', '', true);
  act(s, '1412-adm-client-save'); assert.equal(b.access.ui.confirm.kind, 'promote'); act(s, '1412-adm-confirm-yes');
  assert.equal(b.access.ui.draft.name, 'Второй VPS — имя'); act(s, '1412-adm-client-save');
  assert.equal(b.access.clients.length, 6); assert.equal(b.access.clients.find((c) => c.name === 'Второй VPS — имя').pending, true);
  edit(s, 'client-alpha'); act(s, '1412-adm-client-disconnect'); act(s, '1412-adm-confirm-yes');
  act(s, '1412-adm-clients-settings-toggle'); ch(s, '1412-adm-max-sessions', '', '77'); act(s, '1412-adm-clients-settings-save');
  assert.equal(b.settings.maxSessions, 77); assert.equal(b.access.clients.find((c) => c.id === 'client-alpha').sessions, 0);
  assert.equal(b.access.clients.find((c) => c.id === 'client-alpha').revision, 4, 'повышение создаёт отдельное приглашение, не меняя исходную запись пользователя');
  assert.equal(b.access.clients.find((c) => c.id === 'client-alpha').name, 'Тестовый ноутбук');
  assert.equal(b.access.source.clients.some((c) => c.id === 'client-alpha' && c.role === 'user'), true);
  const bAfter = JSON.stringify(b.access.source);
  // Обратно на первый: его данные не перезаписаны вторым.
  assert.equal(S.openSection(s, a, 'clients'), true); assert.equal(s.serversAdmin.selectedId, 'vps-same-ssh');
  assert.equal(JSON.stringify(a.access.source.clients.find((c) => c.id === 'client-alpha')), firstAfter);
  assert.equal(a.access.clients.length, 5); assert.equal(a.access.clients.some((c) => c.pending && c.name === 'Второй VPS — имя'), false);
  assert.equal(a.settings.maxSessions, 48); assert.equal(a.access.clients.find((c) => c.id === 'client-alpha').sessions, 0);
  assert.equal(JSON.stringify(b.access.source), bAfter); assert.notEqual(JSON.stringify(a.access.source), bAfter);
});

console.log(`\nИтого администрирование: роли и сеансы 1.4.12: ${pass}/${pass + fail} PASS`);
if (fail) process.exitCode = 1;
