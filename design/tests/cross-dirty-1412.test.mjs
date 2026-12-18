// Cross-screen draft flags: rename / route / settings / failed apply / retry. Run: node design/tests/cross-dirty-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/routing.js');
require('../src/win1412/settings.js');
require('../src/win1412/model.js');
const { win1412model: N, win1412servers: S, win1412routing: R, win1412settings: P, win1412tunnel: T } = globalThis.MigaDesign;
const results = [];
function test(name, fn) { try { fn(); results.push({ name, status: 'PASS' }); } catch (e) { results.push({ name, status: 'FAIL', error: e.stack || String(e) }); } }
function finish() { const failed = results.filter((r) => r.status === 'FAIL'); for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`); console.log(`\nИтого межэкранный черновик 1.4.12: ${results.length - failed.length}/${results.length} PASS`); if (failed.length) process.exitCode = 1; }
const act = (s, a, dataset) => R.handleAction(s, a, { dataset: dataset || {} });
const rename = (s, name) => { const p = s.tunnel.profiles[0]; S.handleAction(s, '1412-sv-vpn-action', { dataset: { id: p.id, act: 'rename' } }); s.serversAdmin.modal.value = name; S.handleAction(s, '1412-sv-modal-submit', { dataset: {} }); };
const routeEnabled = (s, checked) => R.handleChange(s, { dataset: { change: '1412-rt-enabled', id: s.routes.lists[0].id }, checked });
const mss = (s, value) => P.handleChange(s, { dataset: { change: '1412-pref-mss' }, value });

test('Репро владельца: rename → route flag off/on → rename сохраняется и окно остаётся «изменено»', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  rename(s, 'Другой сервер'); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  routeEnabled(s, !initial); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  routeEnabled(s, initial); assert.equal(N.windowTitle(s), 'MIGA (изменено)'); assert.equal(s.tunnel.profiles[0].name, 'Другой сервер');
  assert.equal(s.routes.dirty, false); assert.equal(s.tunnel.profileEdits, true);
});

test('rename → MSS 1460 → MSS 1400: rename остаётся, dirty не пропадает', () => {
  const s = N.createState('servers-dark'); rename(s, 'Другой сервер');
  mss(s, '1460'); assert.equal(s.preferences.dirty, true); mss(s, '1400'); assert.equal(s.preferences.dirty, false);
  assert.equal(s.tunnel.profileEdits, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
});

test('Перестановка «маршрут → MSS → маршрут обратно → MSS обратно» снимает dirty только когда оба возвращены', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  routeEnabled(s, !initial); mss(s, '1460'); assert.equal(s.tunnel.profileEdits, true);
  routeEnabled(s, initial); assert.equal(s.routes.dirty, false); assert.equal(s.preferences.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  mss(s, '1400'); assert.equal(s.preferences.dirty, false); assert.equal(s.tunnel.profileEdits, false); assert.equal(N.windowTitle(s), 'MIGA');
});

test('Перестановка «MSS → маршрут → MSS обратно → маршрут обратно» сохраняет dirty, пока маршрут изменён', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  mss(s, '1460'); routeEnabled(s, !initial);
  mss(s, '1400'); assert.equal(s.preferences.dirty, false); assert.equal(s.routes.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  routeEnabled(s, initial); assert.equal(s.routes.dirty, false); assert.equal(s.tunnel.profileEdits, false);
});

test('Отмена только одной правки (ошибка ввода MSS) не задевает маршрут; сброс одной категории оставляет другую', () => {
  const s = N.createState('servers-dark'); const initial = s.routes.lists[0].enabled;
  routeEnabled(s, !initial);
  mss(s, 'bad'); assert.equal(s.preferences.mssError.length > 0, true); assert.equal(s.tunnel.profileEdits, true);
  mss(s, '1400'); assert.equal(s.preferences.mssError, ''); assert.equal(s.preferences.dirty, false); assert.equal(s.routes.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  routeEnabled(s, initial); assert.equal(s.tunnel.profileEdits, false);
});

test('Ошибка применения сохраняет изменения; повтор после успеха фиксирует applied и снимает dirty', () => {
  const s = N.createState('servers-dark'); const t = s.tunnel; const initial = s.routes.lists[0].enabled;
  routeEnabled(s, !initial); assert.equal(N.windowTitle(s), 'MIGA (изменено)'); const appliedBefore = JSON.stringify(s.routes.applied);
  t.stand.applyOutcome = 'error'; assert.equal(T.beginApply(t), true); const failed = T.finishApply(t);
  assert.equal(failed.ok, false); assert.equal(t.profileEdits, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)'); assert.equal(JSON.stringify(s.routes.applied), appliedBefore);
  t.stand.applyOutcome = 'success'; assert.equal(T.beginApply(t), true); const ok = T.finishApply(t); assert.equal(ok.ok, true);
  R.apply(s); P.apply(s);
  assert.equal(t.profileEdits, false); assert.equal(s.routes.dirty, false); assert.equal(JSON.stringify(s.routes.applied), JSON.stringify(s.routes.lists)); assert.equal(N.windowTitle(s), 'MIGA');
});

test('После успешного apply новая правка снова включает dirty, повторный возврат её снимает', () => {
  const s = N.createState('servers-dark'); const list = s.routes.lists[0]; const initial = list.enabled;
  routeEnabled(s, !initial); const t = s.tunnel; T.beginApply(t); T.finishApply(t); R.apply(s); P.apply(s);
  assert.equal(s.tunnel.profileEdits, false);
  routeEnabled(s, initial); assert.equal(s.routes.dirty, true); assert.equal(N.windowTitle(s), 'MIGA (изменено)');
  routeEnabled(s, !initial); assert.equal(s.routes.dirty, false); assert.equal(N.windowTitle(s), 'MIGA');
});

finish();
