// Deterministic model checks (Node built-in test runner; no packages).
// Run: node --test tests/model-1412.test.mjs   (from design/android)
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

globalThis.window = globalThis;
await import('../src/model.js');
await import('../src/package-exchange.js');
const model = globalThis.Miga.model;
const exchange = globalThis.Miga.packageExchange;
const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..');

test('baseline identity is pinned to the requested source SHA', () => {
  assert.equal(model.SHA, '123449bf484955bc2822dc11f1d0885632a1b7a5');
  assert.equal(model.VERSION, '1.4.12');
  assert.equal(model.VERSION_CODE, 43);
});

test('working scenario is synthetic, non-empty and internally consistent', () => {
  const { state } = model.scenario('work');
  const route = model.routeProfiles(state.settings);
  assert.equal(route.length, 3);
  assert.equal(model.enabledVpnProfiles(state.settings).length, 2);
  assert.equal(model.primaryProfile(state.settings).name, 'Финляндия · Хельсинки');
  assert.equal(route.some((p) => p.hiddenFromRoutes), false);
  assert.equal(model.routePlan(state.settings).conflicts.length, 0);
  assert.deepEqual(model.routingCounter(state.settings), { servers: 2, active: 2 });
  assert.deepEqual(model.routingLabel(state.settings), { title: '2 из 2 с правилами', detail: 'Раздельное туннелирование' });
  assert.equal(model.hasRoutingRules(state.settings, true), true);
  assert.ok(state.settings.library.lists.some((l) => l.source && l.remoteId === 5002 && l.version === 1));
  assert.ok(model.catalogItems.some((i) => i.id === 5002 && i.version === 2));
});

test('all declared scenarios build without exceptions and have distinct state', () => {
  const ids = ['work', 'clean', 'migration', 'full', 'conflict', 'tunnel', 'servers-errors', 'admin', 'admin-miga', 'admin-server', 'site', 'site-first', 'site-sync', 'site-legacy-sync', 'vps-multi-ssh', 'vps-unknown', 'vps-legacy', 'updates', 'update-download', 'update-permission', 'update-cached', 'update-error', 'update-success', 'routing-manual', 'routing-advanced', 'routing-lists-empty', 'routing-lists-conflict', 'routing-unavailable', 'routing-unavailable-one', 'routing-unavailable-empty', 'routing-ip-domain-conflict', 'routing-legacy-flat', 'rule-editor', 'catalog', 'transfer', 'updates-source', 'diagnostics', 'settings', 'about', 'tools'];
  const hashes = new Set();
  for (const id of ids) {
    const sc = model.scenario(id);
    assert.ok(sc.state && sc.state.settings, id);
    assert.equal(sc.state.meta.scenario, id);
    hashes.add(JSON.stringify(sc.state));
  }
  assert.ok(hashes.size >= ids.length - 2);
  assert.equal(model.scenario('clean').state.settings.profiles.length, 0);
  assert.equal(model.scenario('migration').state.settings.profiles.some((p) => p.requiresInvitation && p.enabled), true);
});

test('route conflict scenario reports app overlaps and can be cleared by disabling links', () => {
  const s = model.clone(model.scenario('conflict').state.settings);
  const plan = model.routePlan(s);
  assert.ok(plan.conflicts.length >= 2);
  assert.ok(plan.conflicts.some((c) => c.includes('com.example.mail')));
  assert.ok(plan.conflicts.some((c) => c.includes('com.example.notes')));
  const nl = s.profiles.find((p) => p.name.startsWith('Нидерланды'));
  s.library.mode = 'LISTS';
  s.library.assignments[nl.id] = {};
  assert.equal(model.routePlan(s).conflicts.length, 0, 'with the social link removed, the remaining named lists do not overlap');
  delete s.library.assignments[nl.id];
  assert.equal(model.routePlan(s).conflicts.length, 0);
  const ipd = model.scenario('routing-ip-domain-conflict').state.settings;
  const ipdPlan = model.routePlan(ipd);
  assert.deepEqual(ipdPlan.conflicts, ['chat.openai.com · Германия · Франкфурт, Финляндия · Хельсинки', '198.18.0.128/25 · Финляндия · Хельсинки, Германия · Франкфурт']);
  const many = model.clone(model.scenario('work').state.settings);
  const finId = many.profiles[0].id, gerId = many.profiles.find((p) => p.name.startsWith('Германия')).id;
  const manyApps = Array.from({ length: 101 }, (_, i) => 'com.example.many' + i);
  many.assignments = Object.fromEntries(manyApps.map((x) => [x, finId])); many.domainRules = []; many.ipv4Rules = [];
  many.library.lists = [{ id: model.uuid(9999), name: 'Много', apps: manyApps.slice(), domains: [], ips: [], source: '', remoteId: 0, version: 0 }];
  many.library.assignments = { [gerId]: { [many.library.lists[0].id]: true } }; many.library.mode = null;
  const capped = model.routePlan(many).conflicts;
  assert.equal(capped.length, 101);
  assert.equal(capped[100], 'Есть и другие пересечения');
  const w = model.clone(model.scenario('work').state.settings);
  const fin = w.profiles.find((p) => p.name.startsWith('Финляндия')), nl2 = w.profiles.find((p) => p.name.startsWith('Нидерланды'));
  assert.deepEqual(model.usedProfileIds(w).sort(), [fin.id, gerId].sort());
  assert.equal(model.checkWrite(w, model.clone(w), false), true);
  const offLink = model.clone(w); offLink.library.assignments[nl2.id] = { [offLink.library.lists[0].id]: false };
  assert.ok(model.usedProfileIds(offLink).includes(nl2.id), 'even a disabled list link references its server');
  const withoutFin = model.clone(w); withoutFin.profiles = withoutFin.profiles.filter((p) => p.id !== fin.id);
  assert.throws(() => model.checkWrite(w, withoutFin, false), /Сервер используется в сохранённых списках или правилах\. Удаление отменено\./);
  const withoutNl = model.clone(w); withoutNl.profiles = withoutNl.profiles.filter((p) => p.id !== nl2.id);
  assert.equal(model.checkWrite(w, withoutNl, false), true, 'an unreferenced server can be removed');
  const replaced = model.clone(w); replaced.profiles.find((p) => p.id === fin.id).address = '203.0.113.80';
  assert.equal(model.checkWrite(w, replaced, false), true, 'replacement keeps the same profile id and routes');
  const listMode = model.clone(w); listMode.library.mode = 'LISTS';
  const routed = model.clone(listMode); routed.assignments['com.example.mail'] = gerId;
  assert.throws(() => model.checkWrite(listMode, routed, false), /Включены списки\. Для изменения маршрутов выберите обычные правила\./);
  const minor = model.clone(listMode); minor.full.strict = true;
  assert.equal(model.checkWrite(listMode, minor, false), true, 'non-route settings remain writable in LISTS mode');
  assert.throws(() => model.checkWrite(w, model.clone(w), true), /Списки маршрутов недоступны\. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений\./);
  assert.equal(model.scenario('routing-unavailable-one').state.settings.profiles.length, 1);
  assert.equal(model.scenario('routing-unavailable-empty').state.settings.profiles.length, 0);
});

test('original.ordinary protects inactive refs; LISTS compiles and ORDINARY restores; no-routing skips checkWrite', () => {
  const profile = (id) => ({ id, name: id, address: '203.0.113.1', firstPort: 20000, lastPort: 20020, secretRef: id, requiresInvitation: false, enabled: true, hiddenFromRoutes: false });
  const minimal = (ordinary) => ({ profiles: [profile('a'), profile('b'), profile('c')], assignments: {}, ipv4Rules: [], domainRules: [], library: { lists: [], assignments: {}, muted: [], mode: 'LISTS', seeded: false, dormantIpv6: {}, unboundEnabled: [], ordinary } });
  const noB = (s) => { const n = model.clone(s); n.profiles = n.profiles.filter((p) => p.id !== 'b'); return n; };
  const noC = (s) => { const n = model.clone(s); n.profiles = n.profiles.filter((p) => p.id !== 'c'); return n; };
  const onlyApp = minimal({ assignments: { app: 'b' }, ipv4: [], domains: [] });
  assert.deepEqual(model.usedProfileIds(onlyApp), ['b'], 'the reviewer minimal example: active document has no b');
  assert.throws(() => model.checkWrite(onlyApp, noB(onlyApp), false), /Сервер используется в сохранённых списках или правилах\. Удаление отменено\./);
  assert.equal(model.checkWrite(onlyApp, noC(onlyApp), false), true, 'a truly free profile may be deleted');
  const onlyDomains = minimal({ assignments: {}, ipv4: [], domains: [{ id: 'd1', profileId: 'b', pattern: 'inactive.example' }] });
  assert.deepEqual(model.usedProfileIds(onlyDomains), ['b']); assert.throws(() => model.checkWrite(onlyDomains, noB(onlyDomains), false), /Сервер используется/);
  const onlyIp = minimal({ assignments: {}, ipv4: [{ id: 'i1', profileId: 'b', expression: '198.51.100.7' }], domains: [] });
  assert.deepEqual(model.usedProfileIds(onlyIp), ['b']); assert.throws(() => model.checkWrite(onlyIp, noB(onlyIp), false), /Сервер используется/);
  assert.equal(model.checkWrite(onlyApp, noB(onlyApp), false, false), true, 'routing == null && target == null must return before the guard');
  assert.throws(() => model.checkWrite(onlyApp, noB(onlyApp), false, false, true), /Списки маршрутов недоступны/);

  const work = model.clone(model.scenario('work').state.settings);
  const original = { assignments: model.clone(work.assignments), ipv4Rules: model.clone(work.ipv4Rules), domains: model.clone(work.domainRules) };
  const finId = work.profiles.find((p) => p.name.startsWith('Финляндия')).id, gerId = work.profiles.find((p) => p.name.startsWith('Германия')).id, nlId = work.profiles.find((p) => p.name.startsWith('Нидерланды')).id;
  const lists = model.switchRoutes(work, 'LISTS');
  assert.equal(work.library.mode, null, 'switch returns a new draft and does not mutate its input');
  assert.equal(lists.library.mode, 'LISTS');
  assert.deepEqual(lists.library.ordinary, { assignments: original.assignments, ipv4: original.ipv4Rules, domains: original.domains });
  assert.deepEqual(Object.keys(lists.assignments).sort(), ['com.example.browser', 'com.example.messenger', 'org.example.chat', 'org.example.docs']);
  assert.equal(lists.assignments['com.example.messenger'], finId); assert.equal(lists.assignments['org.example.docs'], gerId);
  assert.deepEqual(lists.domainRules.map((r) => r.pattern).sort(), ['*.example.net', 'example.org']); assert.ok(lists.domainRules.every((r) => r.profileId === gerId)); assert.deepEqual(lists.ipv4Rules, []);
  assert.ok(!('com.example.mail' in lists.assignments), 'manual apps are inactive in compiled document');
  const restored = model.switchRoutes(lists, 'ORDINARY');
  assert.equal(restored.library.mode, 'ORDINARY'); assert.deepEqual(restored.assignments, original.assignments); assert.deepEqual(restored.ipv4Rules, original.ipv4Rules); assert.deepEqual(restored.domainRules, original.domains); assert.deepEqual(restored.library.ordinary, lists.library.ordinary);
  const again = model.switchRoutes(restored, 'LISTS'); assert.deepEqual(again.assignments, lists.assignments); assert.deepEqual(again.ipv4Rules, lists.ipv4Rules); assert.deepEqual(again.domainRules, lists.domainRules);
  const reloaded = JSON.parse(JSON.stringify(lists)); assert.equal(reloaded.library.mode, 'LISTS'); assert.deepEqual(reloaded.library.ordinary, lists.library.ordinary); assert.deepEqual(reloaded.assignments, lists.assignments);

  const emptyLists = model.clone(work); emptyLists.library.lists = []; emptyLists.library.assignments = {};
  const switchedEmpty = model.switchRoutes(emptyLists, 'LISTS');
  assert.deepEqual(switchedEmpty.assignments, {}); assert.deepEqual(switchedEmpty.ipv4Rules, []); assert.deepEqual(switchedEmpty.domainRules, []);
  assert.ok(model.usedProfileIds(switchedEmpty).includes(finId) && model.usedProfileIds(switchedEmpty).includes(gerId), 'ordinary apps/domains/IP still reference servers');
  assert.ok(!model.usedProfileIds(switchedEmpty).includes(nlId), 'NL is genuinely free after compiled routes drop active references');
  const noNl = model.clone(switchedEmpty); noNl.profiles = noNl.profiles.filter((p) => p.id !== nlId); assert.equal(model.checkWrite(switchedEmpty, noNl, false), true);
  for (const id of [finId, gerId]) { const without = model.clone(switchedEmpty); without.profiles = without.profiles.filter((p) => p.id !== id); assert.throws(() => model.checkWrite(switchedEmpty, without, false), /Сервер используется в сохранённых списках или правилах\. Удаление отменено\./); }
});

test('direct rules affect hasRoutingRules only when DIRECT is available', () => {
  const s = model.clone(model.scenario('work').state.settings);
  s.assignments = {}; s.domainRules = []; s.library.lists = []; s.library.assignments = {};
  assert.equal(model.hasRoutingRules(s, true), true, 'pGer still has an IPv4 rule');
  assert.equal(model.hasRoutingRules(s, false), false);
});

test('IPv4 parser, validator, canonicalization and host normalization', () => {
  const cidr = model.parseIPv4('192.0.2.0/24');
  assert.equal(model.ipv4IntToText(cidr.first), '192.0.2.0');
  assert.equal(model.ipv4IntToText(cidr.last), '192.0.2.255');
  assert.equal(model.canonicalIp('192.0.2.55/32'), '192.0.2.55');
  assert.equal(model.canonicalIp('192.0.2.0/24'), '192.0.2.0/24');
  assert.equal(model.canonicalIp('198.51.100.7-198.51.100.7'), '198.51.100.7');
  assert.equal(model.validIpRule('2001:db8::/32'), true);
  assert.equal(model.validIpRule('999.1.1.1'), false);
  assert.equal(model.validIpRule('not-an-ip'), false);
  assert.equal(model.normDomain('Example.ORG.'), 'example.org');
  assert.equal(model.validDomainPattern('*.example.org'), true);
  assert.equal(model.validDomainPattern('bad domain'), false);
});

test('domain overlap follows base/wildcard semantics', () => {
  assert.equal(model.domainOverlap('*.example.com', 'example.com'), true);
  assert.equal(model.domainOverlap('*.example.com', 'sub.example.com'), true);
  assert.equal(model.domainOverlap('example.com', '*.example.com'), true);
  assert.equal(model.domainOverlap('*.example.com', '*.sub.example.com'), true);
  assert.equal(model.domainOverlap('example.com', 'example.net'), false);
  assert.equal(model.domainOverlap('example.com', 'badexample.com'), false);
});

test('rule transfers and descriptions match the owner map semantics', () => {
  const s = model.scenario('work').state.settings;
  const pFin = s.profiles.find((p) => p.name.startsWith('Финляндия')).id;
  const pGer = s.profiles.find((p) => p.name.startsWith('Германия')).id;
  assert.deepEqual(model.ruleTransfers(s, 'APPS', new Set(['com.example.mail']), pGer), { 'com.example.mail': pFin });
  assert.deepEqual(model.ruleTransfers(s, 'APPS', ['com.example.mail'], pGer), { 'com.example.mail': pFin });
  assert.deepEqual(model.ruleTransfers(s, 'APPS', new Set(['com.example.mail']), pFin), {});
  const desc = model.transferDescription(s, { 'com.example.mail': pFin }, pGer);
  assert.match(desc, /«Финляндия · Хельсинки» → «Германия · Франкфурт»/);
});

test('routing rows and manual/named list counts follow the current mode', () => {
  const { state } = model.scenario('work');
  const rows = model.routingRows(state.settings);
  assert.equal(rows.filter((r) => r.manual).length, 3);
  assert.equal(rows.filter((r) => !r.manual && r.server).length, 2);
  assert.equal(rows.filter((r) => !r.manual && !r.server).length, 1);
  assert.equal(rows.find((r) => r.server && r.server.id === state.settings.profiles[2].id && r.manual).active, true, 'active is independent of the server enabled flag; the server label says it is off');
  assert.equal(model.manualList(state.settings, state.settings.profiles[0]).apps.length, 2);
  const empty = model.scenario('routing-lists-empty').state.settings;
  assert.equal(model.listConflictSummary(empty, empty.library), '');
  const conflicting = model.scenario('routing-lists-conflict').state.settings;
  assert.match(model.listConflictSummary(conflicting, conflicting.library), /^На «Финляндия · Хельсинки» список «Мессенджеры» пересекается с «Пересечение списков» → Германия · Франкфурт: 1 общих элементов\. Один элемент не может идти сразу на два сервера\.$/);
});

test('update origin validation covers empty, scheme, userinfo, path, port, local and public origins', () => {
  assert.equal(model.updateOriginError(''), null);
  assert.match(model.updateOriginError('http://example.org'), /HTTPS/);
  assert.match(model.updateOriginError('ftp://example.org'), /https:\/\//);
  assert.match(model.updateOriginError('https://user@example.org'), /имени пользователя/);
  assert.match(model.updateOriginError('https://example.org/path'), /без пути/);
  assert.match(model.updateOriginError('https://example.org/?q=1'), /без пути/);
  assert.match(model.updateOriginError('https://example.org:8443'), /443/);
  assert.match(model.updateOriginError('https://localhost'), /локальный/);
  assert.match(model.updateOriginError('https://192.168.1.1'), /локальный/);
  assert.equal(model.updateOriginError('https://updates.example.org'), null);
  assert.equal(model.updateOriginError('https://updates.example.org:443'), null);
  assert.equal(model.normalizeUpdateOrigin('https://Updates.Example.org/'), 'https://updates.example.org');
  assert.equal(model.normalizeUpdateOrigin('http://updates.example.org'), null);
});

test('source validation and warm-up labels', () => {
  assert.equal(model.validRuleSource('https://lists.example.org/catalog/rules.json'), true);
  assert.equal(model.validRuleSource('http://lists.example.org/x'), false);
  assert.equal(model.validRuleSource('https://lists.example.org/x?y=1'), false);
  assert.equal(model.warmupLabel({ count: 0 }), 'выключена');
  assert.equal(model.warmupLabel({ count: 1, size: 1000, fill: 0, pauseMs: 150, content: 0 }), '1×1000 Б, 0x00');
  assert.equal(model.warmupLabel({ count: 6, size: 1200, fill: 0, pauseMs: 90, content: 1 }), '6×1200 Б, 90 мс, handshake');
  assert.equal(model.warmupLabel({ count: 6, size: 1200, fill: 15, pauseMs: 90, content: 0 }), '6×1200 Б, 90 мс, 0x0f');
});

test('phase and connection labels cover every source phase', () => {
  for (const p of ['IDLE', 'STOPPED', 'PREPARING', 'STARTING', 'RUNNING', 'REPLIED', 'LEGACY_REPLY', 'PARTIAL', 'NO_RESPONSE', 'BUSY', 'NETWORK_LOST', 'WAITING', 'RETRYING', 'STOPPING', 'UNAVAILABLE', 'REVOKED']) {
    assert.ok(model.statusPhaseLabel(p) && !model.statusPhaseLabel(p).includes('undefined'), p);
  }
  assert.equal(model.editsLocked('PREPARING'), true);
  assert.equal(model.editsLocked('REPLIED'), true);
  assert.equal(model.tunnelOn('REPLIED'), true);
  assert.equal(model.tunnelOn('IDLE'), false);
  assert.match(model.busyDescription(1, 3100), /Повтор через 4 с/);
  assert.match(model.busyDescription(2, 5200), /Приглашение уже используется/);
  assert.equal(model.connectionLabel('RUNNING'), 'Локальный VPN запущен');
});

test('the only delivered entry is a self-contained index.html with no external or network code', () => {
  const html = fs.readFileSync(path.join(root, 'index.html'), 'utf8');
  assert.match(html, /<style>[\s\S]*<\/style>/);
  assert.match(html, /<script>[\s\S]*<\/script>/);
  assert.equal(/<script[^>]+\bsrc\s*=/i.test(html), false, 'external script tag');
  assert.equal(/<link\b/i.test(html), false, 'external stylesheet or other link');
  assert.equal(/<(?:img|iframe|audio|video|source)\b[^>]+\bsrc\s*=\s*["']https?:/i.test(html), false);
  assert.equal(/\bfetch\s*\(/.test(html), false, 'fetch() found in standalone bundle');
  assert.equal(/\bXMLHttpRequest\b/.test(html), false, 'XMLHttpRequest found in standalone bundle');
  assert.equal(/\bnew\s+WebSocket\b/.test(html), false, 'WebSocket found in standalone bundle');
  assert.equal(/\bsendBeacon\s*\(/.test(html), false, 'sendBeacon found in standalone bundle');
  assert.equal(/\bimportScripts\s*\(/.test(html), false);
  assert.equal(/https?:\/\/(?!45\.90\.16\.221|updates\.miga\.example|lists\.miga\.example|files\.example\.org|github\.com\/exzod-ik\/miga|www\.w3\.org\/2000\/svg|www\.apache\.org\/licenses|\.|["'<\s])/.test(html), false, 'unexpected external URL');
  assert.match(html, /@font-face\{font-family:Roboto;src:url\(data:font\/ttf;base64,/);
  assert.match(html, /Roboto license notice[\s\S]+?Copyright 2011 Google Inc\./);
});

test('the bundle embeds all maintenance modules and no server path', () => {
  const html = fs.readFileSync(path.join(root, 'index.html'), 'utf8');
  for (const name of ['model.js', 'package-exchange.js', 'components.js', 'context.js', 'screens-core.js', 'screens-transfer-updates.js', 'screens-routes.js', 'screens-admin.js', 'main.js']) assert.match(html, new RegExp('===== ' + name.replace('.', '\\.') + ' ====='));
  assert.equal(html.length > 400000, true);
});

test('miga-user selection preserves route-only rows and the same JSON can be reimported', () => {
  const original = model.baseSettings();
  const profile = original.profiles[0];
  const rule = Object.entries(model.routePlan(original).apps).find(([, id]) => id === profile.id);
  const selection = { settings: false, servers: [], routing: false, rules: [exchange.ruleKey({ server: profile.id, type: 'app', value: rule[0] })], access: null };
  const json = exchange.encode(original, 'DARK', selection);
  const decoded = JSON.parse(json);
  assert.equal(decoded.version, 2);
  assert.deepEqual(decoded.servers.map((row) => [row.id, row.routes_only, row.apps, row.invitation]), [
    [profile.id, true, [rule[0]], undefined]
  ]);
  const pack = exchange.decode(json, () => null);
  const old = model.clone(original);
  delete old.assignments[rule[0]];
  const plan = exchange.planImport(old, 'DARK', pack, selection, {});
  assert.equal(plan.configurationChanged, true);
  assert.equal(plan.next.assignments[rule[0]], profile.id);
  assert.deepEqual(plan.next.profiles, old.profiles);
  assert.equal(old.assignments[rule[0]], undefined);
  const empty = model.emptySettings();
  const skipped = exchange.planImport(empty, 'DARK', pack, selection, {});
  assert.equal(skipped.configurationChanged, false);
  assert.match(skipped.changes[0], /Пропустить маршруты/);
  const list = { id: model.uuid(9920), name: 'Диапазон', apps: [], domains: [], ips: ['192.0.2.0/28'] };
  original.library.lists.push(list, { ...list, id: model.uuid(9921) });
  original.library.assignments[profile.id] = { [list.id]: true, [model.uuid(9921)]: true };
  const ipRule = { server: profile.id, type: 'ip', value: list.ips[0] };
  const withIp = exchange.encode(original, 'DARK', { ...selection, rules: [exchange.ruleKey(ipRule)] });
  assert.deepEqual(exchange.decode(withIp).servers[0].ips, list.ips, 'the same range in two lists appears only once in the package');
  for (const [theme, tag] of [['LIGHT', 'Light'], ['DARK', 'Dark'], ['SYSTEM', 'System']]) {
    const withTheme = JSON.parse(exchange.encode(original, theme, { ...selection, settings: true }));
    assert.equal(withTheme.settings.theme, tag);
  }
});

test('miga-user v2 checks endpoint, versions, route-only invitations and rule ownership', () => {
  const old = model.baseSettings(), profile = old.profiles[0], other = old.profiles[1];
  const packageRow = {
    id: model.uuid(9985), name: 'Импортируемый сервер', host: profile.address, ports: [profile.firstPort, profile.lastPort],
    apps: [], ipv4: [], domains: ['case.example'], routes_only: true
  };
  const raw = { format: 'miga-user', version: 2, platform: 'android', servers: [packageRow] };
  assert.throws(() => exchange.decode(JSON.stringify({ ...raw, version: 1 })), /Некорректный/);
  assert.throws(() => exchange.decode(JSON.stringify({ ...raw, servers: [{ ...packageRow, ports: [8000, 7999] }] })), /Некорректный/);
  assert.throws(() => exchange.decode(JSON.stringify({ ...raw, servers: [{ ...packageRow, invitation: 'miga2:demo' }] }), () => null), /Некорректный/);
  const pack = exchange.decode(JSON.stringify(raw));
  const selection = { settings: false, servers: [], routing: false, rules: pack.rules.map(exchange.ruleKey) };
  old.domainRules.push({ id: model.uuid(9986), profileId: other.id, pattern: '*.example' });
  const before = model.clone(old), ambiguous = exchange.planImport(old, 'DARK', pack, selection, {});
  assert.equal(ambiguous.unresolved[0].id, packageRow.id);
  const planned = exchange.planImport(old, 'DARK', pack, selection, { [packageRow.id]: 'local:' + profile.id });
  assert.equal(planned.unresolved.length, 0);
  assert.match(planned.changes.at(-1), /оставить локальный маршрут/);
  assert.deepEqual(planned.next, before);
  assert.deepEqual(old, before);
});


test('MIGA-47: all 7 AutoRestoreFailureReason and reboot WAITING/RUNNING scenarios are valid', () => {
  const reasons = [
    ['reboot-no-profile', 'NO_PROFILE', 'Нет активного сервера для подключения'],
    ['reboot-invitation-required', 'INVITATION_REQUIRED', 'обновить приглашение MIGA'],
    ['reboot-invalid-routing', 'INVALID_ROUTING', 'Проверьте правила маршрутизации'],
    ['reboot-permission-revoked', 'PERMISSION_REVOKED', 'Разрешение VPN было отозвано'],
    ['reboot-other-vpn', 'OTHER_VPN_ACTIVE', 'Сейчас активен другой VPN'],
    ['reboot-bg-restricted', 'BACKGROUND_START_RESTRICTED', 'ограничила автозапуск MIGA в фоне'],
    ['reboot-start-failed', 'START_FAILED', 'Не удалось автоматически запустить VPN']
  ];
  for (const [id, reason, fragment] of reasons) {
    const sc = model.scenario(id);
    assert.equal(sc.ui.page, 'tunnel');
    assert.equal(sc.state.autoRestoreFailure, reason);
    assert.equal(model.autoRestoreReason(sc.state), reason);
    assert.equal(model.tunnelOn(sc.state.status.phase), false);
    assert.ok(model.AUTO_RESTORE_REASONS[reason].message.includes(fragment), reason);
  }
  const waiting = model.scenario('reboot-waiting');
  assert.equal(waiting.state.status.phase, 'WAITING');
  assert.equal(model.tunnelOn(waiting.state.status.phase), true);
  assert.equal(waiting.state.autoRestoreFailure, null);
  const running = model.scenario('reboot-running');
  assert.equal(running.state.status.phase, 'RUNNING');
  assert.equal(model.tunnelOn(running.state.status.phase), true);
  assert.equal(running.state.autoRestoreFailure, null);
  assert.equal(running.state.settings.full.enabled, false);
  assert.ok(model.hasRoutingRules(running.state.settings, true));
});
