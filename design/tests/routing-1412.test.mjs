// Windows «Маршрутизация» 1.4.12 model checks. Run: node design/tests/routing-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));
require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/routing.js');
require('../src/win1412/model.js');
const N = globalThis.MigaDesign.win1412model;
const R = globalThis.MigaDesign.win1412routing;
const S = globalThis.MigaDesign.win1412servers;
const T = globalThis.MigaDesign.win1412tunnel;
const results = [];
function test(name, fn) { try { fn(); results.push({ name, status: 'PASS' }); } catch (e) { results.push({ name, status: 'FAIL', error: e.stack || String(e) }); } }
function finish() {
  const failed = results.filter((r) => r.status === 'FAIL');
  for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`);
  console.log(`\nИтого Маршрутизация 1.4.12: ${results.length - failed.length}/${results.length} PASS`);
  fs.mkdirSync(path.join(here, '..', 'verification', '1.4.12'), { recursive: true });
  fs.writeFileSync(path.join(here, '..', 'verification', '1.4.12', 'routing-model-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: results.length - failed.length, total: results.length, results }, null, 2));
  if (failed.length) process.exitCode = 1;
}
const state = (id) => N.createState(id);
const act = (s, action, data) => R.handleAction(s, action, { dataset: data || {} });
const change = (s, kind, data, checked) => R.handleChange(s, { dataset: Object.assign({ change: kind }, data || {}), value: (data && data.value), checked: !!checked });
const names = (s) => R.visibleLists(s).map((l) => l.name);

test('Каталог: routes-dark и routes-light; 5 списков, 3 активных, счётчики из данных', () => {
  const s = state('routes-dark');
  assert.equal(s.section, 'routes'); assert.equal(s.routes.lists.length, 5);
  assert.equal(s.routes.lists.filter((l) => l.enabled).length, 3);
  assert.deepEqual(s.routes.lists.slice(0, 3).map((l) => R.count(l)), [36, 20, 15]);
  assert.deepEqual(names(s), ['Telegram', 'OpenAI', 'GoogleAI']);
  assert.equal(state('routes-light').themePreference, 'light');
});

test('Поиск, фильтр и «Скрыть отключённые»; счётчик скрытых', () => {
  const s = state('routes-dark');
  change(s, '1412-rt-search', { value: 'google' }); assert.deepEqual(names(s), ['GoogleAI']);
  change(s, '1412-rt-search', { value: 'telegram.org' }); assert.deepEqual(names(s), ['Telegram']);
  change(s, '1412-rt-search', { value: '' }); change(s, '1412-rt-hide-disabled', null, false); assert.equal(R.visibleLists(s).length, 5);
  change(s, '1412-rt-filter', { value: 'disabled' }); assert.deepEqual(names(s), ['Игровые сервисы', 'Обновления Windows']);
  change(s, '1412-rt-filter', { value: 'enabled' }); assert.deepEqual(names(s), ['Telegram', 'OpenAI', 'GoogleAI']);
  change(s, '1412-rt-filter', { value: 'all' });
});

test('Активность и назначение сервера — черновик; смена target и enabled помечает изменения', () => {
  const s = state('routes-dark'); const list = s.routes.lists[2]; const target = s.tunnel.profiles[0].id;
  assert.equal(s.tunnel.profileEdits, false);
  const previous = list.targetProfileId;
  change(s, '1412-rt-target', { id: list.id, value: target }); assert.equal(list.targetProfileId, previous);
  act(s, '1412-rt-assignment-confirm'); assert.equal(list.targetProfileId, target); assert.equal(s.tunnel.profileEdits, true);
  assert.deepEqual(list.inactiveProfileIds, [previous]);
  assert.equal(s.tunnel.profiles.find((p) => p.id === previous).listBindings[list.id], false);
  change(s, '1412-rt-enabled', { id: list.id }, false); assert.equal(list.enabled, false); assert.equal(names(s).includes('GoogleAI'), false);
  change(s, '1412-rt-enabled', { id: list.id }, true); assert.equal(names(s).includes('GoogleAI'), true);
  R.apply(s); assert.deepEqual(s.routes.applied, s.routes.lists);
});

test('Вход из меню профиля по id: фильтр по targetProfileId, «Показать все» снимает ограничение', () => {
  const s = state('routes-dark'); s.routesFocusProfileId = 'profile-helsinki';
  assert.deepEqual(names(s), ['OpenAI', 'GoogleAI']);
  act(s, '1412-rt-clear-focus'); assert.equal(s.routesFocusProfileId, null); assert.equal(names(s).length, 3);
});

test('Редактор: вкладки и счётчики, поиск, выбор приложений, ввод, очистка, сохранение и отмена', () => {
  const s = state('routes-dark'); const list = s.routes.lists[0];
  act(s, '1412-rt-edit', { id: list.id }); const e = s.routes.editor;
  assert.equal(e.id, list.id); assert.equal(e.tab, 'apps'); assert.deepEqual([e.apps.length, e.domains.length, e.ips.length], [0, 24, 12]);
  act(s, '1412-rt-tab', { tab: 'domains' }); assert.equal(e.tab, 'domains'); act(s, '1412-rt-tab', { tab: 'apps' });
  act(s, '1412-rt-choose-apps'); assert.ok(s.routes.picker);
  change(s, '1412-rt-pick-toggle', { value: 'Telegram.exe' }, true); change(s, '1412-rt-pick-toggle', { value: 'Chrome.exe' }, true);
  act(s, '1412-rt-picker-add'); assert.deepEqual(e.apps, ['telegram.exe', 'chrome.exe']); assert.equal(s.routes.picker, null);
  act(s, '1412-rt-input'); e.bulkText = 'notepad.exe\ntelegram.exe'; act(s, '1412-rt-bulk-apply');
  assert.deepEqual(e.apps, ['telegram.exe', 'chrome.exe', 'notepad.exe']);
  act(s, '1412-rt-tab', { tab: 'ips' }); act(s, '1412-rt-input'); e.bulkText = '999.0.113.1'; act(s, '1412-rt-bulk-apply');
  assert.equal(R.bulkPreview(s).issue, 'Проверьте строки 1'); e.bulkText = '203.0.113.1-203.0.113.9'; act(s, '1412-rt-bulk-apply'); assert.equal(e.ips.at(-1), '203.0.113.1-203.0.113.9');
  act(s, '1412-rt-tab', { tab: 'domains' }); change(s, '1412-rt-editor-search', { value: 'telegram.org' });
  // The filter is a view concern: name and counts remain data-backed.
  assert.equal(e.domains.length, 24);
  act(s, '1412-rt-clear'); assert.equal(e.domains.length, 24); act(s, '1412-rt-confirm-apply'); assert.deepEqual(e.domains, []);
  change(s, '1412-rt-editor-name', { value: 'Telegram · мой' }); act(s, '1412-rt-editor-save');
  assert.equal(s.routes.editor, null); assert.equal(s.routes.lists[0].name, 'Telegram · мой'); assert.equal(s.routes.lists[0].domains.length, 0);
  assert.equal(s.tunnel.profileEdits, true);
  // Cancel a new list without touching persisted draft lists.
  const count = s.routes.lists.length; act(s, '1412-rt-create'); s.routes.editor.name = 'Временный'; s.routes.editor.apps.push('X.exe'); act(s, '1412-rt-editor-cancel'); assert.equal(s.routes.editor.confirm, 'discard'); act(s, '1412-rt-confirm-apply');
  assert.equal(s.routes.editor, null); assert.equal(s.routes.lists.length, count);
});

test('Валидация: пустое и повторяющееся имя; создание, каталог, удаление', () => {
  const s = state('routes-dark'); const before = s.routes.lists.length;
  act(s, '1412-rt-create'); s.routes.editor.name = '   '; act(s, '1412-rt-editor-save'); assert.match(s.routes.editor.error, /название списка/);
  s.routes.editor.name = 'Telegram'; act(s, '1412-rt-editor-save'); assert.equal(s.routes.editor.error, 'Список с таким названием уже существует.');
  s.routes.editor.name = 'Новый тестовый'; act(s, '1412-rt-editor-save'); assert.equal(s.routes.lists.length, before + 1); assert.equal(s.routes.editor, null);
  act(s, '1412-rt-catalog'); assert.ok(s.routes.catalog); act(s, '1412-rt-catalog-add', { index: 1 }); assert.equal(s.routes.catalog, null);
  assert.equal(s.routes.lists.at(-1).name, 'Облачные диски'); assert.equal(s.routes.lists.at(-1).state, undefined);
  act(s, '1412-rt-delete', { id: 'route-games' }); assert.ok(s.routes.confirmDelete); act(s, '1412-rt-confirm-delete');
  assert.equal(s.routes.lists.some((l) => l.id === 'route-games'), false); assert.equal(s.routes.confirmDelete, null);
});

test('Escape закрывает picker, каталог, подтверждение и редактор', () => {
  const s = state('routes-dark'); act(s, '1412-rt-edit', { id: 'route-telegram' });
  assert.equal(R.handleKey(s, 'Escape'), true); assert.equal(s.routes.editor, null);
  act(s, '1412-rt-catalog'); assert.equal(R.handleKey(s, 'Escape'), true); assert.equal(s.routes.catalog, null);
  act(s, '1412-rt-delete', { id: 'route-telegram' }); assert.equal(R.handleKey(s, 'Escape'), true); assert.equal(s.routes.confirmDelete, null);
});

test('RoutingRuleInput: нормализация EXE/домена/IPv4, диапазоны и CIDR; неверные значения отклоняются', () => {
  assert.equal(R.normalizeRule('apps', '  Browser.EXE '), 'browser.exe');
  assert.equal(R.normalizeRule('apps', '.exe'), null); assert.equal(R.normalizeRule('apps', 'bad.bat'), null);
  assert.equal(R.normalizeRule('apps', 'a b.exe'), 'a b.exe'); assert.equal(R.normalizeRule('apps', 'a/b.exe'), null);
  assert.equal(R.normalizeRule('domains', ' Example.COM. '), 'example.com');
  assert.equal(R.normalizeRule('domains', '*.Example.ORG'), '*.example.org');
  assert.equal(R.normalizeRule('domains', 'bad_domain.example'), null);
  assert.equal(R.normalizeRule('domains', 'localhost'), null);
  assert.equal(R.normalizeRule('domains', '1.2.3.4'), null);
  assert.equal(R.normalizeRule('domains', 'bad-.example'), null);
  assert.equal(R.normalizeRule('ips', '203.0.113.7'), '203.0.113.7');
  assert.equal(R.normalizeRule('ips', '203.0.113.1 - 203.0.113.9'), '203.0.113.1-203.0.113.9');
  assert.equal(R.normalizeRule('ips', '203.0.113.0/24'), '203.0.113.0-203.0.113.255');
  assert.equal(R.normalizeRule('ips', '203.0.113.5/32'), '203.0.113.5');
  assert.equal(R.normalizeRule('ips', '999.0.113.1'), null);
  assert.equal(R.normalizeRule('ips', '203.0.113.9-203.0.113.1'), null);
  assert.equal(R.normalizeRule('ips', '2001:0DB8:0:0:0:0:0:1'), '2001:db8::1');
  assert.equal(R.normalizeRule('ips', '2001:db8::1/64'), '2001:db8::-2001:db8::ffff:ffff:ffff:ffff');
  assert.equal(R.normalizeRule('ips', '2001:db8::1–2001:db8::9'), '2001:db8::1-2001:db8::9');
  assert.equal(R.normalizeRule('ips', '2001:db8::1/129'), null);
  assert.equal(R.normalizeRule('ips', 'не::адрес'), null);
});

test('Редактор отклоняет неверные APP/домен/IP до применения и не меняет rules или applied', () => {
  const s = state('routes-dark'); const before = JSON.stringify(s.routes.lists); const applied = JSON.stringify(s.routes.applied);
  act(s, '1412-rt-edit', { id: 'route-telegram' }); const e = s.routes.editor;
  act(s, '1412-rt-input'); e.bulkText = 'bad.bat'; act(s, '1412-rt-bulk-apply');
  assert.equal(R.bulkPreview(s).issue, 'Проверьте строки 1'); assert.deepEqual(e.apps, []);
  act(s, '1412-rt-bulk-cancel'); act(s, '1412-rt-tab', { tab: 'domains' }); act(s, '1412-rt-input');
  e.bulkText = 'bad_domain'; act(s, '1412-rt-bulk-apply');
  assert.equal(R.bulkPreview(s).issue, 'Проверьте строки 1'); assert.equal(e.domains.length, 24);
  act(s, '1412-rt-bulk-cancel'); act(s, '1412-rt-tab', { tab: 'ips' }); act(s, '1412-rt-input');
  e.bulkText = '999.0.113.1'; act(s, '1412-rt-bulk-apply');
  assert.equal(R.bulkPreview(s).issue, 'Проверьте строки 1'); assert.equal(e.ips.length, 12);
  assert.equal(JSON.stringify(s.routes.lists), before); assert.equal(JSON.stringify(s.routes.applied), applied);
  act(s, '1412-rt-editor-cancel'); assert.equal(JSON.stringify(s.routes.lists), before); assert.equal(JSON.stringify(s.routes.applied), applied);
});

test('Отмена назначения не меняет черновик; возврат оставляет выключенные назначения до явного снятия', () => {
  const s = state('routes-dark'); const list = s.routes.lists[2]; const t0 = list.targetProfileId;
  assert.equal(s.tunnel.profileEdits, false);
  const other = s.tunnel.profiles[0].id;
  change(s, '1412-rt-target', { id: list.id, value: other }); act(s, '1412-rt-assignment-cancel'); assert.equal(s.routes.dirty, false);
  change(s, '1412-rt-target', { id: list.id, value: other }); act(s, '1412-rt-assignment-confirm'); assert.equal(s.routes.dirty, true);
  change(s, '1412-rt-target', { id: list.id, value: t0 }); act(s, '1412-rt-assignment-confirm'); assert.deepEqual(list.inactiveProfileIds, [other]); assert.equal(s.routes.dirty, true);
  change(s, '1412-rt-target', { id: list.id, owner: other, value: '' }); act(s, '1412-rt-assignment-confirm'); assert.equal(s.routes.dirty, false); assert.equal(s.tunnel.profileEdits, false);
  assert.equal(R.syncToTunnel(s), undefined);
});

test('Ручные правила сервера: вкладки, поиск, выбор/удаление, добавление с валидацией и dirty', () => {
  const s = state('routes-manual-dark'); const m = s.routes.manual; const p = s.tunnel.profiles[0];
  assert.equal(s.tunnel.usingRoutingLibrary, false); assert.equal(m.tab, 'apps'); assert.equal(R.manualVisible(s).length, 2);
  change(s, '1412-rt-m-search', { value: 'brow' }); assert.deepEqual(R.manualVisible(s), ['browser.exe']);
  act(s, '1412-rt-m-select-visible'); assert.deepEqual(m.selected, ['browser.exe']);
  act(s, '1412-rt-m-delete-selected'); assert.equal(p.manualRules.apps.length, 2); act(s, '1412-rt-m-confirm-delete-all'); assert.deepEqual(p.manualRules.apps, ['telegram.exe']); assert.equal(p.manualRuleCount, 3);
  act(s, '1412-rt-m-tab', { tab: 'domains' }); change(s, '1412-rt-m-input', { value: 'bad_domain' }); act(s, '1412-rt-m-add');
  assert.match(m.error, /^Неверный ввод: bad_domain\./); assert.deepEqual(p.manualRules.domains, ['example.org']);
  change(s, '1412-rt-m-input', { value: 'second.example\n*.third.example' }); act(s, '1412-rt-m-add');
  assert.deepEqual(p.manualRules.domains, ['example.org', 'second.example', '*.third.example']); assert.equal(m.input, ''); assert.equal(s.tunnel.profileEdits, true);
  change(s, '1412-rt-m-search', { value: 'third' }); act(s, '1412-rt-m-select-visible'); assert.deepEqual(m.selected, ['*.third.example']);
  act(s, '1412-rt-m-clear-selection'); assert.deepEqual(m.selected, []);
  act(s, '1412-rt-m-tab', { tab: 'apps' }); act(s, '1412-rt-m-processes'); assert.ok(m.picker);
  change(s, '1412-rt-m-pick-toggle', { value: 'Chrome.exe' }, true); act(s, '1412-rt-m-pick-add');
  assert.ok(p.manualRules.apps.includes('chrome.exe')); assert.equal(m.picker, null);
  act(s, '1412-rt-m-file-open'); assert.ok(m.fileDialog); act(s, '1412-rt-m-file-add', { file: 'game-client.exe' });
  assert.ok(p.manualRules.apps.includes('game-client.exe')); assert.equal(m.fileDialog, null);
  act(s, '1412-rt-m-menu'); assert.equal(m.menuOpen, true); act(s, '1412-rt-m-delete-all'); assert.ok(m.confirmDeleteAll);
  act(s, '1412-rt-m-cancel-delete-all'); assert.equal(m.confirmDeleteAll, false); assert.ok(p.manualRules.apps.includes('game-client.exe'));
  act(s, '1412-rt-m-delete-all'); act(s, '1412-rt-m-confirm-delete-all'); assert.deepEqual(p.manualRules.apps, []); assert.equal(m.confirmDeleteAll, false); assert.equal(p.manualRuleCount, 4);
  act(s, '1412-rt-m-transfer-open'); const tr = m.transfer; assert.deepEqual(tr.values, ['discord.exe']);
  change(s, '1412-rt-m-transfer-search', { value: 'disc' }); act(s, '1412-rt-m-transfer-found'); assert.deepEqual(tr.selected, ['discord.exe']);
  act(s, '1412-rt-m-transfer-add'); assert.equal(m.transfer.confirm, true); assert.deepEqual(p.manualRules.apps, []);
  act(s, '1412-rt-m-transfer-confirm'); assert.deepEqual(p.manualRules.apps, ['discord.exe']); assert.equal(m.transfer, null); assert.equal(p.manualRuleCount, 5); assert.deepEqual(s.tunnel.profiles[1].manualRules.apps, []);
});

test('Удаление пересечений: изменяется только редактируемый список независимо от порядка', () => {
  for (const reverse of [false, true]) {
  const s = state('routes-dark'); const tg = s.routes.lists.find((x) => x.id === 'route-telegram'); const oa = s.routes.lists.find((x) => x.id === 'route-openai');
  const before = structuredClone(s.routes.lists);
  act(s, '1412-rt-edit', { id: reverse ? tg.id : oa.id });
  s.routes.editor.domains.push(reverse ? oa.domains[0] : 'telegram.org');
  act(s, '1412-rt-editor-save');
  assert.deepEqual(s.routes.lists, before);
  assert.equal(R.conflicts(R.conflictState(s)).length, 1);
  act(s, '1412-rt-conflicts-resolve'); act(s, '1412-rt-conflicts-confirm');
  assert.deepEqual(s.routes.lists, before);
  assert.ok(tg.domains.includes('telegram.org')); assert.ok(!oa.domains.includes('telegram.org')); assert.equal(R.conflicts(s).length, 0);
  assert.equal(R.resolveConflicts(s), 0);
  }
});

test('Preview состава правил (RuleCompositionWindow): added/duplicates/invalid/total', () => {
  const s = state('routes-dark'); act(s, '1412-rt-edit', { id: 'route-telegram' }); const e = s.routes.editor; act(s, '1412-rt-tab', { tab: 'domains' });
  change(s, '1412-rt-editor-bulk', { value: 'telegram.org\nnew.example\nbad_domain\ntelegram.org' });
  const { added, invalid, duplicates, total, issue } = R.bulkPreview(s); assert.deepEqual([added, invalid, duplicates, total, issue], [1, 1, 2, 25, 'Проверьте строки 3']);
  change(s, '1412-rt-editor-bulk', { value: '' }); assert.equal(R.bulkPreview(s).total, 24); assert.equal(R.bulkPreview(s).canApply, false);
  e.domains = Array.from({ length: 10000 }, (_, i) => `d${i}.example`);
  change(s, '1412-rt-editor-bulk', { value: 'one-more.example' }); assert.equal(R.bulkPreview(s).total, 10001);
  act(s, '1412-rt-bulk-apply'); assert.equal(R.bulkPreview(s).issue, 'Превышен лимит на 1'); assert.equal(e.domains.length, 10000);
});

test('Замена сохраняет другие вкладки, принимает строки и запятые и требует подтверждения закрытия', () => {
  const s = state('routes-dark'); act(s, '1412-rt-edit', { id: 'route-telegram' });
  const e = s.routes.editor, ips = [...e.ips], before = JSON.stringify(s.routes.lists);
  act(s, '1412-rt-tab', { tab: 'domains' }); act(s, '1412-rt-input');
  change(s, '1412-rt-editor-bulk-mode', { value: 'replace' });
  e.bulkText = 'example.org, telegram.org\r\nexample.org';
  const preview = R.bulkPreview(s);
  assert.deepEqual([preview.added, preview.removed, preview.duplicates], [1, 23, 2]);
  act(s, '1412-rt-bulk-apply');
  assert.deepEqual(e.domains, ['example.org', 'telegram.org']); assert.deepEqual(e.ips, ips);
  act(s, '1412-rt-editor-close'); assert.equal(e.confirm, 'discard');
  act(s, '1412-rt-confirm-cancel'); assert.equal(s.routes.editor, e);
  act(s, '1412-rt-editor-close'); act(s, '1412-rt-confirm-apply');
  assert.equal(JSON.stringify(s.routes.lists), before);
});

test('Ручной конфликт IPv6 сохраняет края диапазона, соседний сервер и другие категории', () => {
  const s = state('routes-manual-dark'), [current, peer] = s.tunnel.profiles;
  peer.manualRules.ips = ['2001:db8::3-2001:db8::7']; peer.manualRuleCount = R.count(peer.manualRules);
  const snapshot = JSON.stringify(peer.manualRules);
  act(s, '1412-rt-m-tab', { tab: 'ips' });
  change(s, '1412-rt-m-input', { value: '2001:db8::1 – 2001:db8::9' });
  act(s, '1412-rt-m-add');
  assert.match(R.conflicts(R.conflictState(s)).join('\n'), /2001:db8::3-2001:db8::7/);
  assert.deepEqual(R.conflictResolution(R.conflictState(s)).targets, []);
  act(s, '1412-rt-conflicts-resolve');
  act(s, '1412-rt-conflicts-decline');
  assert.deepEqual(current.manualRules.ips, ['203.0.113.10-203.0.113.20']);
  act(s, '1412-rt-conflicts-resolve'); act(s, '1412-rt-conflicts-confirm');
  assert.deepEqual(current.manualRules.ips, ['203.0.113.10-203.0.113.20', '2001:db8::1-2001:db8::2', '2001:db8::8-2001:db8::9']);
  assert.equal(JSON.stringify(peer.manualRules), snapshot); assert.deepEqual(R.conflicts(s), []);
});

test('routes синхронизирован с tunnel.ruleLists и RulePlan: правка списка создаёт и снимает пересечение', () => {
  const s = state('routes-dark'); const t = s.tunnel;
  assert.equal(t.usingRoutingLibrary, true); assert.equal(t.ruleLists.length, 5);
  assert.equal(t.ruleLists.find((x) => x.id === 'route-telegram').domains.length, 24);
  assert.equal(t.profiles[0].listBindings['route-telegram'], true);
  assert.equal(t.profiles[0].listBindings['route-openai'], undefined);
  assert.equal(S.routesEnableConflict(s, t.profiles[0]), '');
  act(s, '1412-rt-edit', { id: 'route-openai' }); const e = s.routes.editor;
  act(s, '1412-rt-tab', { tab: 'domains' }); act(s, '1412-rt-input'); e.bulkText = 'telegram.org'; act(s, '1412-rt-bulk-apply'); act(s, '1412-rt-editor-save');
  assert.equal(s.routes.lists.find((x) => x.id === 'route-openai').domains.includes('telegram.org'), false);
  assert.equal(t.ruleLists.find((x) => x.id === 'route-openai').domains.includes('telegram.org'), false);
  assert.equal(t.profiles[1].listBindings['route-openai'], true);
  const conflict = S.routesEnableConflict(R.conflictState(s), t.profiles[1]);
  assert.match(conflict, /Разрешите пересечения маршрутов перед применением\./); assert.match(conflict, /telegram\.org — /);
  assert.equal(R.conflicts(R.conflictState(s)).length, 1); assert.ok(R.conflicts(R.conflictState(s))[0].includes('telegram.org'));
  assert.equal(N.canSidebarApply(s), false);
  assert.equal(s.routes.conflictDialog, true); assert.equal(R.handleKey(s, 'Escape'), true); assert.equal(s.routes.conflictDialog, false);
  assert.equal(s.routes.dirty, false); assert.equal(t.profileEdits, false);
  // Remove the added rule in the editor: the list and RulePlan are clean again.
  const e2 = s.routes.editor;
  act(s, '1412-rt-tab', { tab: 'domains' }); e2.selected = [String(e2.domains.indexOf('telegram.org'))]; act(s, '1412-rt-remove-selected'); act(s, '1412-rt-editor-save');
  assert.equal(s.routes.lists.find((x) => x.id === 'route-openai').domains.includes('telegram.org'), false);
  assert.equal(S.routesEnableConflict(s, t.profiles[1]), '');
  assert.equal(R.conflicts(s).length, 0); assert.equal(s.routes.conflictDialog, false);
  assert.equal(N.canSidebarApply(s), false); // после удаления конфликта список снова равен applied — изменений нет
  assert.equal(s.routes.dirty, false); assert.equal(t.profileEdits, false);
});

test('После снятия конфликта оставшуюся правку можно применить', () => {
  const s = state('routes-dark');
  const edit = () => {
    act(s, '1412-rt-edit', { id: 'route-openai' });
    act(s, '1412-rt-tab', { tab: 'domains' });
    return s.routes.editor;
  };
  const editor = edit();
  act(s, '1412-rt-input');
  editor.bulkText = 'telegram.org\nkeep.example';
  act(s, '1412-rt-bulk-apply');
  act(s, '1412-rt-editor-save');
  assert.equal(R.conflicts(R.conflictState(s)).length, 1);
  assert.equal(N.canSidebarApply(s), false);
  act(s, '1412-rt-conflicts-resolve');
  act(s, '1412-rt-conflicts-confirm');
  assert.equal(R.conflicts(s).length, 0);
  assert.ok(s.routes.lists.find(l => l.id === 'route-openai').domains.includes('keep.example'));
  assert.equal(N.canSidebarApply(s), true);
  assert.equal(N.tunnelDerived(s).canApply, true);
});

test('MIGA-32: основной сервер и сервер с правилами защищены. Явное ручное отключение запрещает новые назначения', () => {
  const s = state('routes-dark'), [stockholm, helsinki] = s.tunnel.profiles;
  const list = s.routes.lists.find((l) => l.id === 'route-openai');
  assert.match(T.vpnActivationChange(s.tunnel, stockholm, false).message, /Нельзя отключить основной/);
  assert.match(T.vpnActivationChange(s.tunnel, helsinki, false).message, /используется правилами/);
  for (const id of ['route-openai', 'route-googleai']) change(s, '1412-rt-enabled', { id }, false);
  assert.equal(T.vpnActivationChange(s.tunnel, helsinki, false), null);
  change(s, '1412-rt-enabled', { id: list.id, owner: helsinki.id }, true);
  assert.match(s.routes.notice.text, /отключён вручную/);
  assert.equal(helsinki.enabled, false);
  assert.equal(list.enabled, false);
  assert.equal(T.vpnActivationChange(s.tunnel, helsinki, true), null);
  change(s, '1412-rt-enabled', { id: list.id, owner: helsinki.id }, true);
  assert.equal(list.enabled, true);
});

test('MIGA-32: RULE includes a reserve until its last rule is removed. PRIMARY or manual-on keeps it enabled', () => {
  const s = state('routes-manual-dark'), [first, reserve] = s.tunnel.profiles;
  s.routes.lists = [];
  reserve.enabled = false; reserve.manualRules = { apps: [], domains: [], ips: [] }; reserve.manualRuleCount = 0;
  R.syncToTunnel(s); R.apply(s); s.tunnel.profileEdits = false; N.rememberNetwork(s, true);
  change(s, '1412-rt-m-profile', { value: reserve.id }); act(s, '1412-rt-m-tab', { tab: 'domains' });
  const add = (value) => { change(s, '1412-rt-m-input', { value }); act(s, '1412-rt-m-add'); };
  const removeAll = () => { act(s, '1412-rt-m-delete-all'); act(s, '1412-rt-m-confirm-delete-all'); };
  add('one.example'); add('two.example'); assert.equal(reserve.enabled, true);
  change(s, '1412-rt-m-select', { value: 'one.example' }, true);
  act(s, '1412-rt-m-delete-selected'); act(s, '1412-rt-m-confirm-delete-all');
  assert.equal(reserve.enabled, true); assert.deepEqual(reserve.manualRules.domains, ['two.example']);
  removeAll(); assert.equal(reserve.enabled, false); assert.equal(s.tunnel.profileEdits, false);
  add('primary.example'); assert.equal(T.selectProfile(s.tunnel, reserve.id), true);
  removeAll(); assert.equal(reserve.enabled, true);
  assert.equal(T.selectProfile(s.tunnel, first.id), true); assert.equal(reserve.enabled, false);
  assert.equal(T.vpnActivationChange(s.tunnel, reserve, true), null);
  add('manual.example'); removeAll(); assert.equal(reserve.enabled, true);
});

test('MIGA-32: имя сохранённого списка записывается отдельно и переживает отмену состава', () => {
  const s = state('routes-dark'), saved = s.routes.applied[0];
  const before = [...saved.domains];
  act(s, '1412-rt-edit', { id: 'route-telegram' });
  s.routes.editor.name = 'Переименованный список';
  s.routes.editor.domains.push('new.example');
  act(s, '1412-rt-editor-save');
  assert.equal(saved.name, 'Переименованный список');
  assert.deepEqual(saved.domains, before);
  assert.equal(s.routes.dirty, true);
  assert.equal(N.discardNetworkDraft(s), true);
  assert.equal(s.routes.lists[0].name, 'Переименованный список');
  assert.deepEqual(s.routes.lists[0].domains, before);
  assert.equal(s.routes.dirty, false);
});

test('Связанная цепочка конфликтов проверяется целиком. Отмена второго шага возвращает исходные назначения и правила', () => {
  const s = state('routes-dark'), [stockholm, helsinki] = s.tunnel.profiles;
  const [telegram, openai, googleai] = s.routes.lists;
  googleai.targetProfileId = stockholm.id;
  googleai.domains.push('t.me');
  R.syncToTunnel(s); R.apply(s);
  const saved = JSON.stringify(s.routes.lists);
  const moveToHelsinki = () => {
    change(s, '1412-rt-conflict-destination', { value: helsinki.id });
    act(s, '1412-rt-conflicts-move'); act(s, '1412-rt-conflicts-confirm');
  };
  act(s, '1412-rt-edit', { id: openai.id });
  s.routes.editor.domains.push('telegram.org');
  act(s, '1412-rt-editor-save');
  assert.equal(R.conflictResolution(R.conflictState(s)).current.id, openai.id);
  moveToHelsinki();
  assert.equal(JSON.stringify(s.routes.lists), saved);
  assert.equal(R.conflictResolution(R.conflictState(s)).current.id, telegram.id);
  assert.match(R.conflicts(R.conflictState(s)).join('\n'), /t\.me/);
  act(s, '1412-rt-conflicts-close');
  assert.equal(JSON.stringify(s.routes.lists), saved);
  assert.equal(s.routes.editor.id, openai.id);
  act(s, '1412-rt-editor-save'); moveToHelsinki();
  act(s, '1412-rt-conflicts-resolve'); act(s, '1412-rt-conflicts-confirm');
  assert.equal(s.routes.editor, null);
  assert.equal(s.routes.pendingRoutingEdit, null);
  assert.equal(R.listAssignments(telegram).get(stockholm.id), false);
  assert.equal(R.listAssignments(telegram).get(helsinki.id), true);
  assert.equal(telegram.domains.includes('t.me'), false);
  assert.equal(googleai.domains.includes('t.me'), true);
  assert.equal(openai.domains.includes('telegram.org'), true);
  assert.deepEqual(R.conflicts(s), []);
});

finish();
