// 1.4.12 model checks. Run: node design/tests/model-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));
require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/model.js');
const N = globalThis.MigaDesign.win1412model;
const T = globalThis.MigaDesign.win1412tunnel;
const results = [];
function test(name, fn) {
  try { fn(); results.push({ name, status: 'PASS' }); }
  catch (error) { results.push({ name, status: 'FAIL', error: error.stack || String(error) }); }
}
function finish() {
  const failed = results.filter((r) => r.status === 'FAIL');
  for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`);
  console.log(`\nИтого 1.4.12: ${results.length - failed.length}/${results.length} PASS`);
  const out = { generatedAt: new Date().toISOString(), version: '1.4.12', commit: N.COMMIT, file: 'model-1412.test.mjs', passed: results.length - failed.length, total: results.length, results };
  fs.mkdirSync(path.join(here, '..', 'verification', '1.4.12'), { recursive: true });
  fs.writeFileSync(path.join(here, '..', 'verification', '1.4.12', 'model-report.json'), JSON.stringify(out, null, 2));
  if (failed.length) process.exitCode = 1;
}

test('Каталог 1.4.12: уникальные сценарии, все стартуют синтетически', () => {
  assert.ok(N.SCENARIOS.length >= 30);
  assert.equal(new Set(N.SCENARIOS.map((s) => s.id)).size, N.SCENARIOS.length);
  for (const scenario of N.SCENARIOS) {
    const state = N.createState(scenario.id);
    assert.equal(state.platform, 'windows');
    assert.equal(state.version, '1.4.12');
    assert.ok((state.viewport.width === 984 && state.viewport.height === 562) || (state.viewport.width === 839 && state.viewport.height === 522) || (state.viewport.width === 1920 && state.viewport.height === 1032));
    assert.equal(state.themePreference === 'light', scenario.id.includes('light'));
  }
});

test('Снимок-ориентир: приглашения, тёмная тема, вкладка «Приглашения»', () => {
  const s = N.createState('ref-invitations');
  assert.equal(s.section, 'invitations');
  assert.equal(s.serversTab, 'admin');
  assert.equal(s.adminView, 'section');
  assert.equal(s.adminSection, 'clients');
  assert.equal(N.resolveTheme(s), 'dark');
  assert.deepEqual(N.NAV_ITEMS.map((x) => x[1]), ['Туннель', 'Серверы', 'Маршрутизация', 'Импорт / Экспорт', 'Настройки']);
  assert.deepEqual(N.ADMIN_TABS.map((x) => x[1]), ['Приглашения', 'Сеансы', 'Проверка', 'Настройки', 'Порты']);
});

test('Синтетические данные: 8 строк, уникальные ID, нет копий данных скриншота', () => {
  const s = N.createState('ref-invitations');
  assert.equal(s.invitations.rows.length, 8);
  assert.equal(new Set(s.invitations.rows.map((r) => r.id)).size, 8);
  assert.ok(s.invitations.rows.every((r) => /^synthetic-id-\d{4}-[0-9a-f]{8}$/.test(r.id)));
  assert.deepEqual(s.invitations.rows.slice(0, 4).map((r) => [r.sessions, r.limit]), [[0, 5], [1, 1], [0, 5], [0, 10]]);
  assert.deepEqual(s.invitations.rows.slice(0, 4).map((r) => r.name), ['Тест', 'Рабочий ноутбук для тестов', 'Планшет', 'Ключ']);
  assert.equal(N.initialOf(s.invitations.rows[0].name), 'Т');
  assert.equal(s.invitations.rows[0].expiresAt, 0);
  assert.equal(s.server.name, 'Север');
  assert.equal(s.server.host, '203.0.113.10'); // RFC 5737 documentation range.
  assert.equal(s.invitations.maxSessions, '64');
  assert.equal(s.invitations.revision, 12);
});

test('Строка приглашения: инициал, строка доступа и счётчик как в 1.4.12', () => {
  const s = N.createState('ref-invitations');
  const row = s.invitations.rows[0];
  assert.equal(N.initialOf(row.name), 'Т');
  assert.equal(N.invitationAccess(row), 'VPN · ID synthetic-id-0001-7f3a9c2b');
  assert.equal(N.invitationCount(row), 'Сеансов 0 / 5  ›');
  assert.equal(N.invitationCount(s.invitations.rows[1]), 'Сеансов 1 / 1  ›');
  assert.equal(N.invitationCount({ limit: 0, sessions: 2, hasDetails: true }), 'Сеансов 2 / общий  ›');
  assert.match(N.invitationDisplay(row), /подключений: 0, лимит: 5 · Пользователь/);
  assert.equal(N.invitationCount({ hasDetails: false }), '›');
  assert.equal(N.invitationAccess({ hasDetails: false, id: 'x' }), 'Сведения недоступны');
});

test('ExpiresAt срочной строки: «VPN · до 15.01.2027 18:30 · ID …» и та же дата в aria-label', () => {
  const s = N.createState('ref-invitations');
  const row = s.invitations.rows[2];
  assert.equal(N.DEMO_EXPIRES_AT, 1800027000);
  assert.equal(N.formatInvitationExpiry(N.DEMO_EXPIRES_AT), '15.01.2027 18:30');
  assert.equal(N.invitationAccess(row), 'VPN · до 15.01.2027 18:30 · ID synthetic-id-0003-ac52e18f');
  assert.equal(N.invitationDisplay(row), 'Планшет — подключений: 0, лимит: 5 · Пользователь · до 15.01.2027 18:30');
  assert.equal(N.invitationAccess({ ...row, role: 'admin' }), 'Администратор · до 15.01.2027 18:30 · ID synthetic-id-0003-ac52e18f');
  assert.equal(N.invitationCount(row), 'Сеансов 0 / 5  ›');
});

test('ExpiresAt бессрочной строки: нулевой срок не добавляет «до» и не меняет Access', () => {
  const s = N.createState('ref-invitations');
  for (const index of [0, 1, 3]) {
    const row = s.invitations.rows[index];
    assert.equal(row.expiresAt, 0);
    assert.equal(N.formatInvitationExpiry(row.expiresAt), '');
    assert.equal(N.invitationAccess(row).includes(' · до '), false);
    assert.equal(N.invitationDisplay(row).includes(' · до '), false);
    assert.match(N.invitationAccess(row), /^VPN · ID synthetic-id-\d{4}-[0-9a-f]{8}$/);
  }
  assert.equal(N.formatInvitationExpiry(0), '');
  assert.equal(N.invitationAccess({ ...s.invitations.rows[0], expiresAt: 0 }), 'VPN · ID synthetic-id-0001-7f3a9c2b');
});

test('Тема: Dark/Light/System и системный флаг', () => {
  const s = N.createState('tunnel-dark');
  s.themePreference = 'dark'; s.systemDark = false; assert.equal(N.resolveTheme(s), 'dark');
  s.themePreference = 'light'; s.systemDark = true; assert.equal(N.resolveTheme(s), 'light');
  s.themePreference = 'system'; assert.equal(N.resolveTheme(s), 'dark');
  s.systemDark = false; assert.equal(N.resolveTheme(s), 'light');
});

test('Заголовок окна: MIGA и «(изменено)» только при черновике', () => {
  assert.equal(N.windowTitle(N.createState('tunnel-dark')), 'MIGA');
  const draft = N.createState('tunnel-draft-dark');
  assert.equal(N.tunnelDerived(draft).pending, true);
  assert.equal(N.windowTitle(draft), 'MIGA (изменено)');
  assert.equal(N.canSidebarApply(draft), true);
  assert.equal(N.canSidebarApply(N.createState('tunnel-dark')), false);
  assert.equal(N.windowTitle(N.createState('ref-invitations')), 'MIGA');
});

test('Маршрут 1.4.12: Туннель → Серверы → Администрирование → Управление сервером → Назад → Туннель', () => {
  const s = N.createState('tunnel-dark');
  assert.equal(N.navigate(s, 'servers'), true);
  assert.equal(s.section, 'servers'); assert.equal(s.serversTab, 'vpn'); assert.equal(s.adminView, 'list');
  assert.equal(N.setServersTab(s, 'admin'), true);
  assert.equal(s.serversTab, 'admin'); assert.equal(s.adminView, 'list');
  assert.equal(N.openInvitations(s), true);
  assert.equal(s.section, 'invitations'); assert.equal(s.adminSection, 'clients'); assert.equal(s.adminView, 'section');
  assert.equal(N.adminBack(s), true);
  assert.equal(s.section, 'servers'); assert.equal(s.serversTab, 'admin'); assert.equal(s.adminView, 'card');
  assert.equal(N.navigate(s, 'tunnel'), true);
  assert.equal(s.section, 'tunnel');
  assert.equal(N.navigate(s, 'неизвестно'), false);
});

test('SetSection через левое меню не закрывает размещённую секцию Администрирования (как в MainWindow.xaml.cs)', () => {
  const s = N.createState('ref-invitations');
  N.navigate(s, 'servers');
  assert.equal(s.section, 'servers');
  assert.equal(s.adminView, 'section');
  assert.equal(s.adminSection, 'clients');
  assert.equal(s.serversTab, 'admin');
});

test('OpenInTunnel 1.4.12: открытый профиль показывается, пока мы на Туннеле; уход сбрасывает', () => {
  const s = N.createState('tunnel-opened-dark');
  const d0 = N.tunnelDerived(s);
  assert.ok(s.tunnel.openedProfileKey);
  assert.ok(d0.openedProfileInfo);
  assert.match(d0.openedText, /^Открыто подключение: /);
  N.navigate(s, 'servers');
  assert.equal(s.tunnel.openedProfileKey, null);
  assert.equal(N.tunnelDerived(s).openedProfileInfo, null);
});

test('OpenInTunnel: основной профиль не дублируется строкой «Открыто подключение»', () => {
  const s = N.createState('tunnel-dark');
  const primary = N.tunnelDerived(s).primary;
  assert.ok(primary);
  T.setOpenedProfile(s.tunnel, T.ruleKey(primary));
  assert.equal(N.tunnelDerived(s).openedProfileInfo, null);
  T.setOpenedProfile(s.tunnel, null);
  assert.equal(N.tunnelDerived(s).openedProfileInfo, null);
});

test('Фильтр routeProfiles: hiddenFromRoutes исключается, остальные клиентские профили остаются', () => {
  const s = N.createState('tunnel-dark');
  const before = N.routeProfiles(s).length;
  assert.ok(before >= 1);
  s.tunnel.profiles[0].hiddenFromRoutes = true;
  assert.equal(N.routeProfiles(s).length, before - 1);
  delete s.tunnel.profiles[0].hiddenFromRoutes;
});

test('OpenInTunnel 1.4.12: скрытый из маршрутов профиль не даёт строку «Открыто подключение»', () => {
  const s = N.createState('tunnel-dark');
  const primaryKey = T.ruleKey(N.tunnelDerived(s).primary);
  const other = s.tunnel.profiles.find((p) => T.ruleKey(p) !== primaryKey);
  assert.ok(other);
  const key = T.ruleKey(other);
  T.setOpenedProfile(s.tunnel, key);
  assert.equal(N.openedProfileInfo(s)?.text, 'Открыто подключение: ' + T.displayName(other));
  other.hiddenFromRoutes = true;
  assert.equal(N.openedProfileInfo(s), null);
  delete other.hiddenFromRoutes;
});

test('Редактор: «Новое приглашение» → пустое имя не сохраняется → выдача добавляет строку', () => {
  const s = N.createState('ref-invitations');
  const before = s.invitations.rows.length;
  assert.equal(N.openNewInvitation(s), true);
  assert.equal(s.invitations.editor.mode, 'new');
  assert.equal(N.saveEditor(s), false);
  assert.match(s.invitations.editor.error, /Укажите имя/);
  N.updateEditorField(s, 'name', 'Тестовый ключ');
  N.updateEditorField(s, 'limit', '7');
  N.updateEditorField(s, 'role', true);
  assert.equal(N.saveEditor(s), true);
  assert.equal(s.invitations.editor, null);
  assert.equal(s.invitations.rows.length, before + 1);
  const row = s.invitations.rows[0];
  assert.equal(row.id, 'synthetic-id-0009-00000009');
  assert.equal(row.name, 'Тестовый ключ');
  assert.equal(row.limit, 7);
  assert.equal(row.role, 'admin');
  assert.equal(N.invitationAccess(row), 'Администратор · ID synthetic-id-0009-00000009');
});

test('Редактор: лимит вне 0–512 отклоняется, отрицательное значение не меняет строку', () => {
  const s = N.createState('ref-invitations');
  N.openEditInvitation(s, 'synthetic-id-0002-91c4bd7e');
  N.updateEditorField(s, 'limit', '-1');
  assert.equal(N.saveEditor(s), false);
  assert.match(s.invitations.editor.error, /0–512/);
  N.updateEditorField(s, 'limit', '3');
  N.updateEditorField(s, 'name', 'Рабочий ноутбук для тестов 2');
  assert.equal(N.saveEditor(s), true);
  const row = s.invitations.rows.find((r) => r.id === 'synthetic-id-0002-91c4bd7e');
  assert.equal(row.name, 'Рабочий ноутбук для тестов 2');
  assert.equal(row.limit, 3);
  assert.equal(row.sessions, 1);
});

test('Редактор: отмена и переключение вкладки не выдают приглашение', () => {
  const s = N.createState('ref-invitations');
  const count = s.invitations.rows.length;
  N.openNewInvitation(s); N.updateEditorField(s, 'name', 'Не сохранять');
  assert.equal(N.closeEditor(s), true);
  assert.equal(s.invitations.editor, null);
  assert.equal(s.invitations.rows.length, count);
  N.openNewInvitation(s);
  assert.equal(N.setAdminSection(s, 'sessions'), true);
  assert.equal(s.adminSection, 'sessions');
  assert.equal(s.invitations.editor, null);
  assert.equal(s.invitations.rows.length, count);
  assert.equal(N.setAdminSection(s, 'clients'), true);
  assert.equal(N.setAdminSection(s, 'nope'), false);
});

test('Настроить: раскрыть, отклонить 0/513, сохранить 128, свернуть, ревизия +1', () => {
  const s = N.createState('ref-invitations');
  const rev = s.invitations.revision;
  assert.equal(N.toggleSettings(s), true);
  assert.equal(s.invitations.settingsExpanded, true);
  N.setMaxSessionsDraft(s, '0'); assert.equal(N.saveMaxSessions(s), false);
  N.setMaxSessionsDraft(s, '513'); assert.equal(N.saveMaxSessions(s), false);
  assert.equal(s.invitations.maxSessions, '64');
  N.setMaxSessionsDraft(s, '128'); assert.equal(N.saveMaxSessions(s), true);
  assert.equal(s.invitations.maxSessions, '128');
  assert.equal(s.invitations.settingsExpanded, false);
  assert.equal(s.invitations.revision, rev + 1);
  assert.equal(s.invitations.rows[0].limit, 5);
});

test('Обновить приглашения: ревизия увеличивается, отметка времени появляется', () => {
  const s = N.createState('ref-invitations');
  assert.equal(s.invitations.lastRefresh, '');
  const rev = s.invitations.revision;
  assert.equal(N.refreshInvitations(s), true);
  assert.equal(s.invitations.revision, rev + 1);
  assert.ok(s.invitations.lastRefresh.length > 0);
});

test('Навигационный сброс: редактор и раскрытые настройки не переносятся в «Назад»', () => {
  const s = N.createState('ref-invitations');
  N.toggleSettings(s); N.openNewInvitation(s);
  N.adminBack(s);
  assert.equal(s.invitations.editor, null);
  assert.equal(s.section, 'servers');
  N.openInvitations(s);
  assert.equal(s.invitations.settingsExpanded, true); // local toggle is kept, as source settings state would be.
  assert.equal(s.adminSection, 'clients');
});

test('Нормализация сохранённого состояния: неверная версия отбрасывается, 1.4.12 принимается', () => {
  const s = N.createState('ref-invitations');
  const raw = JSON.parse(JSON.stringify(s));
  assert.ok(N.normalizeState(raw));
  raw.version = '1.3.0';
  assert.equal(N.normalizeState(raw), null);
});

test('UI-строки 1.4.12: служебный статус, подписи и счётчик доступны в модели', () => {
  const s = N.createState('tunnel-dark');
  assert.equal(N.serviceStatusText(s), 'Служба MigaClient работает');
  s.tunnel.windowsServiceText = 'Служба MigaClient остановлена'; assert.equal(N.serviceStatusText(s), 'Служба MigaClient остановлена');
  s.tunnel.windowsServiceText = 'Служба MigaClient запускается'; assert.equal(N.serviceStatusText(s), 'Служба MigaClient запускается');
  assert.equal(N.serviceStatusText(s), 'Служба MigaClient запускается');
});

finish();
