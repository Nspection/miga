// Windows 1.4.12 Import/Export model checks (codec, matching, plan, selective draft edits, export).
// Run: node design/tests/exchange-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'routing', 'settings', 'exchange', 'model']) require('../src/win1412/' + m + '.js');
const X = globalThis.MigaDesign.win1412exchange;
const N = globalThis.MigaDesign.win1412model;
const S = globalThis.MigaDesign.win1412servers;
let pass = 0, fail = 0;
function test(name, fn) {
  try { fn(); pass++; console.log('PASS  ' + name); }
  catch (e) { fail++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); }
}
const st = (id) => N.createState(id);
const act = (s, a, ds) => X.handleAction(s, a, { dataset: ds || {} });
const ch = (s, kind, key, checked) => X.handleChange(s, { dataset: { change: kind, key }, checked });
const info = (s, kind, k, v) => X.handleChange(s, { dataset: { change: kind, serverId: s.exchange.targets.find((t) => t.kind === kind && t.name === v)?.serverId || '', key: k }, value: v, checked: false });
const target = (s, serverId, value) => X.handleChange(s, { dataset: { change: '1412-ex-import-target', serverId }, value });
const fprint = (s) => X.fingerprintDraft(X.draftOf(s));
const testPackage = (p) => X.encodePackage(p).text;

test('Личное приглашение из файла передаётся общему импорту; пакет с правилами сохраняет предпросмотр', () => {
  const s = st('exchange-import-dark');
  const count = s.tunnel.profiles.length;
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-personal-invite-пример.miga' });
  assert.equal(s.exchange.loaded, false);
  assert.equal(s.exchange.preview, null);
  assert.equal(s.serversAdmin.modal.type, 'invitation-confirm');
  assert.equal(s.serversAdmin.modal.source, 'Exchange');
  assert.equal(s.serversAdmin.modal.parsed.name, 'Осло · личное приглашение');
  S.handleAction(s, '1412-sv-modal-cancel', { dataset: {} });
  assert.equal(s.tunnel.profiles.length, count);
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-invite-пример.miga' });
  assert.equal(s.serversAdmin.modal, null);
  assert.ok(s.exchange.preview);
});

test('Кодек: v2 round-trip, строгий wire и отсутствие реквизитов в выгрузке', () => {
  const s = st('exchange-export-dark');
  const built = X.buildExportSelection(X.draftOf(s), X.allExportSelection(s));
  assert.equal(built.version, 2);
  const decoded = X.decodePackage(built.text);
  assert.equal(decoded.platform, 'windows'); assert.equal(decoded.version, 2);
  assert.deepEqual(decoded.settings, { mss: 1400, log: 'none', dns: true, theme: 'Dark' });
  assert.equal(decoded.routing.split, true);
  assert.equal(decoded.servers.length, 2);
  assert.deepEqual(decoded.servers[0].domains, ['t.me']);
  assert.equal(built.text.includes('"invitation"'), false);
  assert.equal(decoded.servers.every((row) => row.invitation == null), true);
  assert.equal(built.json.settings.theme, 'Dark');
  assert.equal(JSON.stringify(built.json).includes('profileId'), false);
});

test('Кодек: v1 для публичного хоста, v2 при settings/routes_only, строгие отказы', () => {
  const id = X.stableGuid('codec-v1');
  const base = { format: 'miga-user', platform: 'windows', servers: [{ id, name: 'Pub', host: '8.8.8.8', ports: [10000, 15000], apps: [], ipv4: [], domains: ['example.org'] }] };
  const v1 = X.encodePackage(base);
  assert.equal(v1.version, 1); assert.equal(v1.json.settings, undefined); assert.equal(v1.json.routing, undefined);
  assert.equal(X.decodePackage(v1.text).version, 1);
  const v2 = X.encodePackage({ ...base, settings: { mss: 1400, log: 'none', dns: true, theme: 'System' } });
  assert.equal(v2.version, 2); assert.equal(v2.json.settings.theme, 'System');
  const routesOnly = X.encodePackage({ ...base, servers: [{ ...base.servers[0], routes_only: true }] });
  assert.equal(routesOnly.version, 2); assert.equal(routesOnly.json.servers[0].routes_only, true);
  assert.throws(() => X.decodePackage('{bad'), /Некорректный/);
  assert.throws(() => X.decodePackage('x'.repeat(X.MAX_BYTES + 1)), /Некорректный/);
  assert.throws(() => X.decodePackage(JSON.stringify({ ...v1.json, extra: true })), /Некорректный/);
  const badVersion1 = JSON.parse(JSON.stringify(v1.json)); badVersion1.version = 1; badVersion1.settings = { mss: 1400, log: 'none', dns: true, theme: 'System' };
  assert.throws(() => X.decodePackage(JSON.stringify(badVersion1)), /Некорректный/);
  const badApp = JSON.parse(JSON.stringify(v1.json)); badApp.servers[0].apps = ['Not-An-Exe'];
  assert.throws(() => X.encodePackage(badApp), /Некорректный/);
  const badPort = JSON.parse(JSON.stringify(v1.json)); badPort.servers[0].ports = [80, 15000];
  assert.equal(X.encodePackage(badPort).version, 2);
  const badRouting = JSON.parse(JSON.stringify(v1.json)); badRouting.routing = { primary: X.stableGuid('nope'), split: true };
  assert.throws(() => X.encodePackage(badRouting), /Некорректный/);
  const badMss = JSON.parse(JSON.stringify(v2.json)); badMss.settings.mss = 0;
  assert.throws(() => X.encodePackage(badMss), /Некорректный/);
});

test('Сценарий loaded: общий предпросмотр, настройки и несколько серверов', () => {
  const s = st('exchange-import-loaded-dark'), e = s.exchange;
  assert.equal(e.loaded, true); assert.equal(e.file, 'miga-profile-пример.miga');
  assert.ok(e.preview); assert.ok(e.previewChanges > 0);
  const changes = e.groups.find((g) => g.key === 'changes').entries;
  assert.ok(changes.includes('TCP MSS: 1400 байт → 1380 байт'));
  assert.ok(changes.includes('Встроенный DNS-резолвер: включён → выключен'));
  assert.ok(changes.some((line) => line.includes('new.example') && line.includes('Стокгольм')));
  assert.ok(changes.some((line) => line.includes('chatgpt.exe') && line.includes('Хельсинки')));
  assert.ok(e.groups.some((g) => g.key === 'unchanged'));
  assert.deepEqual(e.matching.rows.map((r) => r.target), [0, 1]);
  assert.equal(e.targets.length, 0);
  assert.equal(e.selected.servers[e.source.servers[0].id], true);
  assert.equal(e.selected.settings, true);
});

test('Выбор данных инвалидирует предпросмотр; «снять всё» оставляет пустой выбор', () => {
  const s = st('exchange-import-loaded-dark'), e = s.exchange;
  act(s, '1412-ex-import-all-off');
  assert.equal(e.preview, null); assert.equal(e.groups.length, 0); assert.equal(e.previewChanges, 0);
  assert.equal(e.notice.text, 'Выберите данные для импорта.');
  assert.equal(e.loaded, true); assert.equal(e.file, 'miga-profile-пример.miga');
  ch(s, '1412-ex-import-settings', '', true);
  assert.ok(e.preview);
  assert.deepEqual(e.groups.find((g) => g.key === 'changes').entries, ['TCP MSS: 1400 байт → 1380 байт', 'Встроенный DNS-резолвер: включён → выключен']);
  assert.equal(e.groups.some((g) => g.key === 'changes' && g.entries.some((line) => line.includes('маршрут'))), false);
});

test('Выборочное применение к общему черновику: только настройки, затем отмена', () => {
  const s = st('exchange-import-loaded-dark'), e = s.exchange;
  act(s, '1412-ex-import-all-off');
  ch(s, '1412-ex-import-settings', '', true);
  const profilesBefore = JSON.stringify(s.tunnel.profiles);
  const routesBefore = JSON.stringify(s.routes.lists);
  act(s, '1412-ex-import-save');
  assert.equal(s.preferences.mss, '1380'); assert.equal(s.preferences.dns, false);
  assert.equal(JSON.stringify(s.tunnel.profiles), profilesBefore);
  assert.equal(JSON.stringify(s.routes.lists), routesBefore);
  assert.match(e.notice.text, /Настройки импортированы.*Применить изменения/);
  assert.equal(e.preview, null); assert.equal(e.previewChanges, 0);
  assert.equal(s.tunnel.profileEdits, true);
  const afterSave = fprint(s);
  act(s, '1412-ex-import-cancel');
  assert.equal(e.loaded, false); assert.equal(e.source, null); assert.equal(e.preview, null);
  assert.equal(fprint(s), afterSave);
});

test('Полный импорт: настройки, ручные правила, основной сервер и разметка изменений', () => {
  const s = st('exchange-import-loaded-dark'), e = s.exchange;
  act(s, '1412-ex-import-save');
  assert.equal(s.preferences.mss, '1380'); assert.equal(s.preferences.dns, false);
  assert.equal(s.tunnel.profiles[0].manualRules.domains.includes('new.example'), true);
  assert.equal(s.tunnel.profiles[1].manualRules.apps.includes('chatgpt.exe'), true);
  assert.equal(s.tunnel.profiles[0].manualRules.apps.includes('telegram.exe'), true);
  assert.equal(s.tunnel.profiles[1].manualRules.domains.includes('openai.example'), true);
  assert.equal(s.tunnel.splitPrimaryServerId, 'profile-stockholm');
  assert.equal(s.tunnel.routingMode, 'split');
  assert.equal(s.routes.lists.length, 2);
  assert.equal(X.effectiveRoutes(X.draftOf(s)).filter((r) => r.value === 'new.example').length, 1);
  assert.equal(s.tunnel.profileEdits, true);
  assert.equal(s.preferences.dirty, true);
  assert.equal(s.routes.externalDirty, true);
});

test('Неразрешённые цели: без выбора нет предпросмотра, после выбора — план и запоминание сопоставления', () => {
  const s = st('exchange-unresolved-dark'), e = s.exchange;
  assert.deepEqual(e.targets.map((t) => t.name), ['Спорный узел A', 'Спорный узел B']);
  assert.equal(e.preview, null); assert.match(e.notice.text, /Выберите цели/);
  let a = e.targets[0], b = e.targets[1];
  target(s, a.serverId, '0');
  assert.equal(e.preview, null); assert.equal(e.targets.find((t) => t.serverId === a.serverId).choice, 0);
  target(s, b.serverId, 'new');
  assert.ok(e.preview); assert.equal(e.targets.length, 2);
  assert.equal(e.targets.find((t) => t.serverId === a.serverId).choice, 0);
  assert.equal(e.targets.find((t) => t.serverId === b.serverId).choice, X.NEW_TARGET);
  const changes = e.groups.find((g) => g.key === 'changes').entries;
  assert.ok(changes.some((line) => line.includes('Запомнить сопоставление «Спорный узел A»')));
  assert.ok(changes.some((line) => line.includes('Спорный узел B') && line.includes('Добавить сервер')));
  assert.ok(changes.some((line) => line.includes('Осло · тест') && line.includes('Добавить сервер')));
  act(s, '1412-ex-import-save');
  assert.equal(s.tunnel.profiles.length, 4);
  const stock = s.tunnel.profiles.find((p) => p.id === 'profile-stockholm');
  assert.equal(stock.manualRules.apps.includes('shared-a.exe'), true);
  const freshB = s.tunnel.profiles.find((p) => p.name === 'Спорный узел B');
  assert.ok(freshB); assert.equal(freshB.enabled, false); assert.equal(freshB.requiresInvitation, true);
  assert.equal(freshB.manualRules.apps.includes('shared-b.exe'), true);
  assert.equal(freshB.packageImportSources.length, 1);
  // Повторная загрузка того же пакета должна найти запомненную цель A и новые серверы по ID.
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-unresolved-пример.miga' });
  assert.ok(e.matching); assert.equal(e.matching.rows.length, 3);
  assert.equal(e.matching.rows[0].target, 0);
  assert.ok(e.matching.rows[1].target >= 0); assert.ok(e.matching.rows[2].target >= 0);
  assert.equal(e.targets.length, 0);
});

test('Android-пакет: приложения не импортируются, строгий режим и назначения пропущены', () => {
  const s = st('exchange-import-dark'), e = s.exchange;
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-android-пример.miga' });
  assert.equal(e.source.platform, 'android'); assert.equal(X.importRuleEntries(e.source).some((r) => r.kind === 'apps'), false);
  const skipped = e.groups.find((g) => g.key === 'skipped').entries;
  assert.ok(skipped.includes('Строгий режим применяется в Android.'));
  assert.ok(skipped.includes('Назначения приложений Android (2)'));
  assert.equal(e.selected.rules[X.ruleKey(e.source.servers[0].id, 'apps', 'org.example.android')], undefined);
  const beforeApps = JSON.stringify(s.tunnel.profiles[1].manualRules.apps);
  act(s, '1412-ex-import-save');
  assert.equal(JSON.stringify(s.tunnel.profiles[1].manualRules.apps), beforeApps);
  assert.ok(s.tunnel.profiles[1].manualRules.domains.includes('android.example'));
  assert.ok(s.tunnel.profiles[1].manualRules.ips.includes('198.51.100.23'));
});

test('Новый сервер с приглашением: AddAccess, включение и перенос в общий черновик', () => {
  const s = st('exchange-import-dark'), e = s.exchange;
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-invite-пример.miga' });
  assert.ok(e.preview); assert.equal(e.targets.length, 0);
  assert.equal(e.matching.rows[0].reason, 'новый сервер'); assert.ok(e.matching.rows[0].target < 0);
  const changes = e.groups[0].entries;
  assert.ok(changes.some((line) => line.includes('Добавить VPN-доступ «Осло · приглашение»')));
  act(s, '1412-ex-import-save');
  const added = s.tunnel.profiles.find((p) => p.name === 'Осло · приглашение');
  assert.ok(added); assert.equal(added.enabled, true); assert.equal(added.requiresInvitation, false);
  assert.equal(added.profileId.length, 32); assert.ok(added.sharedId);
  assert.ok(added.manualRules.domains.includes('oslo.example'));
  assert.ok(s.tunnel.profileEdits);
});

test('Ошибка файла и повтор: битый пакет не меняет черновик', () => {
  const s = st('exchange-import-dark'), e = s.exchange; const before = fprint(s);
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-damaged.miga' });
  assert.equal(e.loaded, false); assert.equal(e.source, null); assert.equal(e.preview, null);
  assert.equal(e.notice.kind, 'error'); assert.match(e.notice.text, /Некорректный/);
  assert.equal(fprint(s), before);
  ch(s, '1412-ex-import-settings', '', false); // no source: safe no-op-like refresh is skipped
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-profile-пример.miga' });
  assert.equal(e.loaded, true); assert.ok(e.preview); assert.equal(e.notice, null);
});

test('Устаревший предпросмотр: изменение черновика на другом экране, отказ, повтор и применение', () => {
  const s = st('exchange-import-loaded-dark'), e = s.exchange;
  // Связанную правилами запись MIGA-32 отключать нельзя. Допустимая правка DNS устаревает предпросмотр.
  s.preferences.dns = false;
  act(s, '1412-ex-import-save');
  assert.match(e.notice.text, /Настройки были изменены/); assert.equal(e.notice.kind, 'error');
  assert.equal(e.preview, null); assert.equal(s.preferences.mss, '1400');
  assert.equal(s.preferences.dns, false);
  assert.equal(e.importSelectionDisabled, true);
  ch(s, '1412-ex-import-settings', '', false);
  assert.equal(e.selected.settings, true, 'после SaveImport_Click ImportSelection заблокирован до нового выбора файла');
  assert.equal(e.preview, null);
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-profile-пример.miga' });
  assert.equal(e.importSelectionDisabled, false);
  assert.ok(e.preview); assert.equal(e.notice, null);
  assert.ok(e.preview && e.previewChanges > 0);
  act(s, '1412-ex-import-save');
  assert.equal(s.preferences.mss, '1380'); assert.equal(s.tunnel.profiles[0].enabled, true);
  assert.match(e.notice.text, /Настройки импортированы/);
  assert.equal(e.importSelectionDisabled, true, 'успешный SaveImport_Click тоже оставляет выбор выключенным до LoadImportAsync');
});

test('Изменение выбора/цели/настроек сразу сбрасывает только предпросмотр, не черновик', () => {
  const s = st('exchange-import-loaded-dark'), e = s.exchange; const fp = fprint(s);
  ch(s, '1412-ex-import-settings', '', false);
  assert.ok(e.preview); assert.equal(fprint(s), fp);
  ch(s, '1412-ex-import-settings', '', true);
  assert.ok(e.preview); assert.equal(fprint(s), fp);
  ch(s, '1412-ex-import-group', 'routes', false);
  assert.ok(e.preview); assert.equal(e.groups[0].entries.some((line) => line.includes('TCP MSS')), true);
  assert.equal(fprint(s), fp);
  act(s, '1412-ex-import-all-off'); assert.equal(e.preview, null); assert.equal(fprint(s), fp);
});

test('Точный состав экспорта: выбранные серверы, маршруты, routes_only, основной сервер, настройки', () => {
  const s = st('exchange-export-dark'), e = s.exchange;
  const all = X.allExportSelection(s);
  const full = X.buildExportSelection(X.draftOf(s), all).package;
  assert.equal(full.servers.length, 2);
  assert.equal(full.servers.every((row) => row.routes_only === false), true);
  assert.equal(full.servers[0].apps.length + full.servers[0].domains.length + full.servers[0].ipv4.length, 3);
  assert.equal(full.settings.mss, 1400); assert.equal(full.routing.primary, full.servers[0].id);
  // Только один домен одного сервера: отдельный сервер не выбран — строка routes_only, без settings/routing.
  const opt = X.allExportSelection(s); for (const id of Object.keys(opt.servers)) opt.servers[id] = false; for (const id of Object.keys(opt.rules)) opt.rules[id] = false;
  opt.settings = false; opt.routingMode = false;
  const h = s.tunnel.profiles[1]; opt.rules[X.ruleKey(h.id, 'domains', 'openai.example')] = true;
  const one = X.buildExportSelection(X.draftOf(s), opt); const oneDecoded = X.decodePackage(one.text);
  assert.equal(one.version, 2); assert.equal(oneDecoded.settings, null); assert.equal(oneDecoded.routing, null);
  assert.equal(oneDecoded.servers.length, 1); assert.equal(oneDecoded.servers[0].routes_only, true);
  assert.deepEqual(oneDecoded.servers[0].domains, ['openai.example']); assert.deepEqual(oneDecoded.servers[0].apps, []); assert.deepEqual(oneDecoded.servers[0].ipv4, []);
  // Только режим маршрутизации: основной сервер обязан попасть строкой routes_only.
  const routingOnly = X.allExportSelection(s); for (const id of Object.keys(routingOnly.servers)) routingOnly.servers[id] = false; for (const id of Object.keys(routingOnly.rules)) routingOnly.rules[id] = false; routingOnly.settings = false; routingOnly.routingMode = true;
  const ro = X.buildExportSelection(X.draftOf(s), routingOnly).package;
  assert.equal(ro.servers.length, 1); assert.equal(ro.servers[0].routes_only, true); assert.equal(ro.routing.primary, ro.servers[0].id);
  assert.deepEqual(ro.servers[0].domains, []); assert.equal(ro.settings, null);
  // Выбранный сервер без его правил даёт пустые правила, но не routes_only.
  const serverOnly = X.allExportSelection(s); for (const id of Object.keys(serverOnly.rules)) serverOnly.rules[id] = false; serverOnly.settings = false; serverOnly.routingMode = false;
  const so = X.buildExportSelection(X.draftOf(s), serverOnly).package;
  assert.equal(so.servers.length, 2); assert.equal(so.servers.every((row) => row.routes_only === false), true);
  assert.equal(so.servers.every((row) => row.apps.length + row.domains.length + row.ipv4.length === 0), true);
  act(s, '1412-ex-export-all-off');
  assert.equal(X.exportSummary(s), 'Выберите данные для экспорта.');
  assert.equal(e.exported.settings, false); assert.equal(Object.values(e.exported.rules).length, 0);
});

test('Сводка экспорта: версия, библиотека, полный режим, IPv6 и запрет неоднозначности', () => {
  const s = st('exchange-export-dark'), e = s.exchange;
  ch(s, '1412-ex-export-settings', '', false);
  let summary = X.exportSummary(s);
  assert.match(summary, /^miga-user v2/); assert.match(summary, /Из списков передаются только выбранные правила/);
  const built = X.buildExportSelection(X.draftOf(s), e.exported);
  assert.equal(built.version, 2); assert.equal(built.package.settings, null);
  s.tunnel.profiles[0].enabled = false; X.onShown(s);
  assert.ok(X.exportModel(s).routes.every((r) => r.serverId !== s.tunnel.profiles[0].id));
  assert.equal(X.exportModel(s).routes.length, X.exportModel(s).routes.filter((r) => r.value !== 'telegram.exe' && r.value !== 't.me' && r.value !== '203.0.113.10').length);
  s.tunnel.profiles[0].enabled = true; X.onShown(s);
  s.routes.lists[0].ips.push('2001:db8::1');
  assert.equal(X.hasIpv6(X.draftOf(s)), true);
  assert.match(X.exportSummary(s), /не передаёт правила IPv6/);
  assert.equal(X.exportModel(s).routes.some((r) => r.value.includes(':')), false);
  s.tunnel.routingMode = 'full'; s.tunnel.fullRoutingServerId = s.tunnel.profiles[0].id; X.onShown(s);
  assert.equal(X.exportModel(s).routes.length, 0);
  assert.match(X.exportSummary(s), /Приостановленные правила раздельного режима не передаются/);
  const fullBuild = X.buildExportSelection(X.draftOf(s), s.exchange.exported);
  assert.equal(fullBuild.version, 2);
  // Пересечение между разными серверами: предпросмотр экспорта честно сообщает ошибку.
  s.tunnel.routingMode = 'split'; s.tunnel.fullRoutingServerId = null;
  s.routes.lists[1].domains.push('t.me');
  assert.match(X.exportSummary(s), /Разрешите пересечения маршрутов/);
  assert.equal(X.exportModel(s).ok, false);
});

test('Экспорт: подтверждение, отмена без изменений, ошибка имени, виртуальный файл', () => {
  const s = st('exchange-export-dark'), e = s.exchange; const before = fprint(s);
  const beforeFiles = e.files.slice();
  act(s, '1412-ex-export-save');
  assert.equal(e.dialog.type, 'confirm-export'); assert.match(e.dialog.text, /^miga-user v2/);
  act(s, '1412-ex-dialog-cancel'); assert.equal(e.dialog, null); assert.equal(e.lastExport, null); assert.deepEqual(e.files, beforeFiles);
  act(s, '1412-ex-export-save'); act(s, '1412-ex-export-confirm'); assert.equal(e.dialog.type, 'save-export');
  e.exportFilename = '../bad.miga'; act(s, '1412-ex-export-save-file');
  assert.equal(e.dialog.type, 'save-export'); assert.match(e.dialog.error, /без пути/); assert.equal(e.lastExport, null);
  e.exportFilename = 'miga-settings.miga'; act(s, '1412-ex-export-save-file');
  assert.equal(e.lastExport, 'miga-settings.miga'); assert.ok(e.documents['miga-settings.miga']); assert.ok(e.files.includes('miga-settings.miga'));
  assert.equal(e.notice.text, 'Сохранён файл «miga-settings.miga».');
  assert.equal(fprint(s), before);
  const decoded = X.decodePackage(e.documents['miga-settings.miga']); assert.equal(decoded.servers.length, 2);
  // Escape убирает только диалог
  act(s, '1412-ex-export-save'); assert.ok(e.dialog); assert.equal(X.handleKey(s, 'Escape'), true); assert.equal(e.dialog, null);
});

test('Обратный импорт виртуального пакета: изменили настройки → экспортированный файл возвращает их', () => {
  const s = st('exchange-export-dark'), e = s.exchange;
  act(s, '1412-ex-export-save'); act(s, '1412-ex-export-confirm'); e.exportFilename = 'miga-settings.miga'; act(s, '1412-ex-export-save-file');
  s.preferences.mss = '1500'; s.preferences.dns = false; const changed = fprint(s);
  ch(s, '1412-ex-tab', '', undefined); act(s, '1412-ex-tab', { tab: 'import' });
  act(s, '1412-ex-choose'); act(s, '1412-ex-choose-file', { file: 'miga-settings.miga' });
  assert.ok(e.preview);
  const changes = e.groups.find((g) => g.key === 'changes').entries;
  assert.ok(changes.includes('TCP MSS: 1500 байт → 1400 байт'));
  assert.ok(changes.some((line) => line.includes('DNS-резолвер') && line.includes('выключен')));
  act(s, '1412-ex-import-save');
  assert.equal(s.preferences.mss, '1400'); assert.equal(s.preferences.dns, true);
  assert.notEqual(fprint(s), changed);
  assert.equal(s.tunnel.profiles[0].manualRules.domains.includes('t.me'), true);
  assert.equal(s.tunnel.profiles[1].manualRules.apps.includes('chatgpt.exe'), true);
});

test('Ошибка планирования: одно правило разным целям; конфликт с чужим маршрутом пропускается', () => {
  const s = st('exchange-export-dark'); const d = X.draftOf(s);
  // Encode-as-export rightly rejects this wire; a received file is decoded without
  // the exporting-side cross-server validation, and PlanAsync reports the conflict.
  const packageWith = (ruleA, ruleB) => X.decodePackage(JSON.stringify({ format: 'miga-user', version: 2, platform: 'windows', servers: [
    { id: X.exchangeId(s.tunnel.profiles[0]), name: 'Стокгольм · тест', host: '203.0.113.10', ports: [10000, 15000], apps: [], ipv4: [], domains: [ruleA] },
    { id: X.exchangeId(s.tunnel.profiles[1]), name: 'Хельсинки · тест', host: '198.51.100.24', ports: [10000, 15000], apps: [], ipv4: [], domains: [ruleB] }
  ] }));
  const conflict = packageWith('both.example', 'both.example');
  const matching = X.matchPackage(d, conflict);
  assert.throws(() => X.planImport(d, conflict, [0, 1], matching), /назначено разным целям/);
  d.profiles[0].manualRules.domains.push('existing.example');
  const cross = packageWith('fresh.example', 'existing.example');
  const plan = X.planImport(d, cross, [0, 1], X.matchPackage(d, cross));
  assert.ok(plan.skipped.some((line) => line.includes('пересекается с маршрутом existing.example через «Стокгольм · тест»')));
  assert.equal(plan.changes.some((line) => line.includes('existing.example')), false);
});

test('Вспомогательные проверки выбора и onShown', () => {
  const s = st('exchange-export-dark'), e = s.exchange;
  const c = X.exportCounts(s); assert.equal(c.servers, 2); assert.equal(c.routes, 6); assert.equal(c.settings, 1); assert.equal(c.routingMode, 1);
  assert.equal(X.anyExport(c), true);
  assert.equal(X.importCounts(s).servers, 0);
  ch(s, '1412-ex-export-settings', '', false);
  assert.equal(X.exportCounts(s).settings, 0);
  assert.equal(X.anyExport(X.exportCounts(s)), true);
  e.exported = X.allExportSelection(s);
  s.tunnel.profiles[0].enabled = false;
  X.onShown(s);
  assert.equal(e.exported.rules[X.ruleKey(s.tunnel.profiles[0].id, 'apps', 'telegram.exe')], undefined);
  assert.equal(e.exported.servers[s.tunnel.profiles[0].id], true);
});

test('Экспорт использует действующее назначение дополнительного сервера', () => {
  const draft = X.draftOf(st('exchange-export-dark'));
  const [first, second] = draft.profiles;
  first.enabled = false;
  second.enabled = true;
  draft.usingRoutingLibrary = true;
  draft.routingMode = 'split';
  draft.lists = [{ id:'extra', targetProfileId:first.id, enabled:true, additionalActiveProfileIds:[second.id],
    domains:['extra.example'], apps:[], ips:[] }];
  const rows = () => X.effectiveRoutes(draft).filter(r=>r.value==='extra.example');
  assert.deepEqual(rows().map(r=>r.serverId),[second.id]);
  draft.lists[0].additionalActiveProfileIds = [];
  draft.lists[0].inactiveProfileIds = [second.id];
  assert.deepEqual(rows(),[]);
});

console.log(`\nИтого Импорт/Экспорт 1.4.12: ${pass}/${pass + fail} PASS`);
if (fail) process.exitCode = 1;
