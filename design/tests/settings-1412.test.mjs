// Windows «Настройки» 1.4.12 model checks. Run: node design/tests/settings-1412.test.mjs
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
require('../src/win1412/settings.js');
require('../src/win1412/model.js');
const N = globalThis.MigaDesign.win1412model;
const P = globalThis.MigaDesign.win1412settings;
const results = [];
function test(name, fn) { try { fn(); results.push({ name, status: 'PASS' }); } catch (e) { results.push({ name, status: 'FAIL', error: e.stack || String(e) }); } }
function finish() {
  const failed = results.filter((r) => r.status === 'FAIL');
  for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`);
  console.log(`\nИтого Настройки 1.4.12: ${results.length - failed.length}/${results.length} PASS`);
  fs.mkdirSync(path.join(here, '..', 'verification', '1.4.12'), { recursive: true });
  fs.writeFileSync(path.join(here, '..', 'verification', '1.4.12', 'settings-model-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: results.length - failed.length, total: results.length, results }, null, 2));
  if (failed.length) process.exitCode = 1;
}
const state = (id) => N.createState(id);
const act = (s, action, data) => P.handleAction(s, action, { dataset: data || {} });
const change = (s, kind, data, checked) => P.handleChange(s, { dataset: Object.assign({ change: kind }, data || {}), value: (data && data.value), checked: !!checked });

test('Каталог: settings-max-dark 1920×1032, settings-small-dark 984×562; стартовые значения', () => {
  const s = state('settings-max-dark');
  assert.equal(s.section, 'preferences'); assert.deepEqual(s.viewport, { width: 1920, height: 1032 });
  assert.equal(s.windowMaximized, true); assert.deepEqual(s.restoreViewport, { width: 984, height: 562 });
  assert.equal(s.preferences.serviceEnabled, true); assert.equal(s.preferences.protocol, 'auto'); assert.equal(s.preferences.dns, true); assert.equal(s.preferences.logLevel, 'none'); assert.equal(s.preferences.mss, '1400');
  assert.equal(state('settings-small-dark').viewport.width, 984);
  assert.equal(state('settings-update-available-dark').preferences.updates.available, true);
  assert.equal(state('settings-service-disabled-dark').preferences.serviceEnabled, false);
});

test('Источник правил: HTTPS без параметров; ошибка сохраняет черновик, успех и сброс меняют сохранённый URL', () => {
  assert.equal(P.validSource('https://rules.example.test/miga'), true);
  assert.equal(P.validSource('http://rules.example.test/miga'), false);
  assert.equal(P.validSource('https://rules.example.test/miga?x=1'), false);
  const s = state('settings-small-dark'); const p = s.preferences;
  change(s, '1412-pref-source-input', { value: 'https://rules.example.test/other/?q=1' });
  act(s, '1412-pref-source-save'); assert.equal(p.sourceError, 'Введите HTTPS-адрес репозитория без параметров.'); assert.equal(p.rulesUrl, 'https://rules.example.test/miga');
  change(s, '1412-pref-source-input', { value: 'https://rules.example.test/other/' }); act(s, '1412-pref-source-save');
  assert.equal(p.rulesUrl, 'https://rules.example.test/other'); assert.equal(p.rulesDraft, 'https://rules.example.test/other'); assert.equal(p.sourceStatus, 'Источник сохранён.'); assert.equal(p.sourceError, '');
  act(s, '1412-pref-source-reset'); assert.equal(p.rulesUrl, p.defaultRulesUrl); assert.equal(p.sourceStatus, 'Выбран источник по умолчанию: ' + p.defaultRulesUrl);
  change(s, '1412-pref-source-input', { value: '' }); act(s, '1412-pref-source-save'); assert.equal(p.rulesUrl, p.defaultRulesUrl); assert.equal(p.sourceStatus, 'Выбран источник по умолчанию.');
});

test('MSS: пустое/дробное/0/65536 неверны, 1..65535 верны; dirty и возврат к сохранённому', () => {
  assert.match(P.validateMss(''), /MSS/); assert.match(P.validateMss('12.5'), /MSS/); assert.match(P.validateMss('0'), /MSS/); assert.match(P.validateMss('65536'), /MSS/);
  assert.equal(P.validateMss('1'), ''); assert.equal(P.validateMss('65535'), '');
  const s = state('settings-small-dark'); const p = s.preferences;
  change(s, '1412-pref-mss', { value: 'abc' }); assert.match(p.mssError, /MSS/); assert.equal(s.tunnel.profileEdits, true);
  change(s, '1412-pref-mss', { value: '1460' }); assert.equal(p.mssError, ''); assert.equal(p.dirty, true);
  change(s, '1412-pref-mss', { value: '1400' }); assert.equal(p.dirty, false); assert.equal(s.tunnel.profileEdits, false);
});

test('Протокол и DNS меняют черновик; уровень журнала записывается сразу и сохраняется после отмены', () => {
  const s = state('settings-small-dark'); const p = s.preferences;
  change(s, '1412-pref-log-level', { value: 'info' });
  assert.equal(p.saved.logLevel, 'info'); assert.equal(p.dirty, false); assert.deepEqual(N.pendingInfo(s).lines, []);
  change(s, '1412-pref-protocol', { value: '2.1' }); assert.equal(p.dirty, true); assert.equal(s.tunnel.profileEdits, true);
  change(s, '1412-pref-dns', null, false); assert.equal(p.dns, false); assert.equal(p.dirty, true);
  change(s, '1412-pref-log-level', { value: 'debug' }); assert.equal(p.saved.logLevel, 'debug'); assert.equal(p.dirty, true);
  assert.equal(N.discardNetworkDraft(s), true);
  assert.deepEqual(p.saved, { mss: '1400', protocol: 'auto', dns: true, logLevel: 'debug' });
  assert.equal(p.logLevel, 'debug'); assert.equal(p.dns, true); assert.equal(p.protocol, 'auto');
  assert.equal(p.dirty, false); assert.equal(s.tunnel.profileEdits, false);
  change(s, '1412-pref-protocol', { value: '3.0' }); P.apply(s); assert.equal(p.saved.protocol, '3.0'); assert.equal(p.dirty, false); assert.equal(p.protocol, '3.0');
});

test('Маршруты по спискам: подтверждение перед SwitchRoutingLibrary; отмена не меняет флаг', () => {
  const s = state('settings-small-dark'); const p = s.preferences;
  assert.equal(s.tunnel.usingRoutingLibrary, true);
  change(s, '1412-pref-library', null, false); assert.ok(p.modal); assert.match(p.modal.text, /^Вернуться к обычным правилам\? Списки и их назначения сохранятся\./); assert.equal(s.tunnel.usingRoutingLibrary, true);
  act(s, '1412-pref-modal-cancel'); assert.equal(p.modal, null); assert.equal(s.tunnel.usingRoutingLibrary, true);
  change(s, '1412-pref-library', null, false); act(s, '1412-pref-modal-confirm'); assert.equal(p.modal, null); assert.equal(s.tunnel.usingRoutingLibrary, false);
  assert.ok(s.routes.manual); assert.equal(s.routes.manual.tab, 'apps');
  change(s, '1412-pref-library', null, true); assert.match(p.modal.text, /^Включить маршруты по спискам\? При первом включении/); act(s, '1412-pref-modal-confirm'); assert.equal(s.tunnel.usingRoutingLibrary, true); assert.equal(s.routes.manual, null);
});

test('Служба MigaClient: выключение прямо, включение через подтверждение', () => {
  const s = state('settings-small-dark'); const p = s.preferences;
  act(s, '1412-pref-service'); assert.equal(p.serviceEnabled, false); assert.match(p.serviceNotice, /остановлена/);
  act(s, '1412-pref-service'); assert.equal(p.modal.type, 'service-enable'); assert.equal(p.serviceEnabled, false);
  act(s, '1412-pref-modal-confirm'); assert.equal(p.serviceEnabled, true); assert.equal(p.modal, null); assert.match(p.serviceNotice, /работает/);
});

test('Обновления: uptodate/available/confirm/done, UpdateNotice «Позже»/✕ и повторная проверка', () => {
  const s = state('settings-small-dark'); const u = s.preferences.updates;
  act(s, '1412-pref-updates-open'); assert.equal(u.dialog.mode, 'uptodate'); act(s, '1412-pref-updates-check'); assert.match(u.detail, /Обновлений нет · проверено сегодня/); act(s, '1412-pref-updates-close'); assert.equal(u.dialog, null);
  const a = state('settings-update-available-dark'); const ua = a.preferences.updates;
  assert.equal(ua.noticeVisible, true); assert.equal(ua.available, true); assert.match(ua.detail, /Доступно обновление 1\.4\.13/);
  act(a, '1412-pref-update-notice-later'); assert.equal(ua.noticeVisible, false);
  act(a, '1412-pref-update-notice-install'); assert.equal(ua.dialog.mode, 'confirm'); act(a, '1412-pref-updates-close'); assert.equal(ua.dialog, null);
  act(a, '1412-pref-update-notice-install'); act(a, '1412-pref-update-confirm');
  assert.equal(ua.dialog.mode, 'progress'); assert.equal(ua.installed, '1.4.12'); assert.equal(ua.available, true);
  while (ua.job) P.advanceUpdate(a);
  assert.equal(ua.installed, '1.4.13'); assert.equal(ua.available, false); assert.equal(ua.noticeVisible, false); assert.equal(ua.dialog.mode, 'done'); assert.equal(a.preferences.notice.kind, 'success');
});

test('Обновление приложения: этапы прогресса, отмена загрузки, ошибка проверки подписи и повтор', () => {
  const a = state('settings-update-available-dark'), u = a.preferences.updates;
  act(a, '1412-pref-updates-open'); assert.equal(u.dialog.mode, 'offer');
  u.nextUpdateFailure = 'verify'; act(a, '1412-pref-update-install'); assert.equal(u.dialog.mode, 'confirm');
  act(a, '1412-pref-update-confirm'); assert.equal(u.dialog.mode, 'progress'); assert.equal(u.job.phase, 'download');
  assert.equal(u.installed, '1.4.12');
  let guard = 0; while (u.job && guard++ < 20) P.advanceUpdate(a);
  assert.equal(u.dialog.mode, 'install-error'); assert.equal(u.installed, '1.4.12'); assert.equal(u.available, true); assert.equal(u.job, null);
  assert.match(u.lastUpdateError, /Проверяем подпись/); assert.match(u.lastUpdateError, /1\.4\.12/);
  act(a, '1412-pref-update-install-retry'); assert.equal(u.dialog.mode, 'confirm');
  act(a, '1412-pref-update-confirm'); guard = 0; while (u.job && guard++ < 20) P.advanceUpdate(a);
  assert.equal(u.installed, '1.4.13'); assert.equal(u.available, false); assert.equal(u.dialog.mode, 'done');
  const b = state('settings-update-available-dark'), ub = b.preferences.updates;
  act(b, '1412-pref-updates-open'); act(b, '1412-pref-update-install'); act(b, '1412-pref-update-confirm');
  assert.equal(P.cancelUpdate(b), true); assert.equal(ub.job, null); assert.equal(ub.dialog.mode, 'offer'); assert.equal(ub.cancelled, true);
  assert.equal(ub.installed, '1.4.12'); assert.equal(ub.available, true); assert.equal(P.advanceUpdate(b), false);
});

test('Ошибка проверки обновлений: диалог error, повтор очищает ошибку и показывает uptodate', () => {
  const s = state('settings-update-error-dark'); const u = s.preferences.updates;
  assert.match(u.error, /Не удалось проверить обновления/);
  act(s, '1412-pref-updates-open'); assert.equal(u.dialog.mode, 'error');
  act(s, '1412-pref-updates-check'); assert.equal(u.error, ''); assert.equal(u.dialog.mode, 'uptodate'); assert.match(u.detail, /Обновлений нет · проверено сегодня/);
});

test('Источник обновлений: изменить → ошибка/сохранение URL → вернуть по умолчанию', () => {
  const s = state('settings-small-dark'); const u = s.preferences.updates;
  act(s, '1412-pref-updates-open');
  act(s, '1412-pref-update-source-reset');
  assert.ok(!u.confirmReset);
  assert.equal(u.isOfficial, true);
  assert.equal(u.sourceName, 'Сайт обновлений');
  act(s, '1412-pref-update-source-change'); assert.equal(u.sourceEditing, true);
  for (const value of ['http://mirror.example.test','https://127.0.0.1','https://example.test:8080','https://demo.local','https://user:test@demo.test','https://example.test/path']) {
    change(s,'1412-pref-update-source-input',{value});
    act(s,'1412-pref-update-source-check');
    assert.ok(u.sourceError);
    assert.equal(u.check.status,'idle');
  }
  change(s,'1412-pref-update-source-input',{value:'https://Mirror.example.test:443/'});
  act(s,'1412-pref-update-source-check');
  const old = u.check;
  act(s,'1412-pref-update-source-check');
  assert.equal(old.status,'cancelled');
  u.sourceFailureStep = 2;
  act(s,'1412-pref-update-source-check');
  P.advanceSource(u,old);
  assert.equal(u.check.index,0);
  for (let i=0;i<5;i++) P.advanceSource(u);
  assert.equal(u.check.status,'failed');
  act(s,'1412-pref-update-source-save');
  assert.equal(u.sourceEditing,true);
  act(s,'1412-pref-update-source-check');
  for (let i=0;i<5;i++) P.advanceSource(u);
  act(s,'1412-pref-update-source-save');
  assert.equal(u.sourceUrl,'https://mirror.example.test');
  assert.equal(u.sourceEditing,false);
  act(s, '1412-pref-update-source-reset');
  act(s, '1412-pref-update-source-reset-cancel');
  assert.equal(u.sourceName, 'Сайт владельца: mirror.example.test');
  act(s, '1412-pref-update-source-reset');
  act(s, '1412-pref-update-source-reset-confirm');
  assert.equal(u.sourceUrl, 'https://updates.example.test/miga'); assert.equal(u.sourceName, 'Сайт обновлений'); assert.equal(u.sourceOriginKind, 'Источник по умолчанию.');
});

test('Подсказки, журнал и диагностика открываются/закрываются; статус обновляется', () => {
  const s = state('settings-small-dark'); const p = s.preferences;
  act(s, '1412-pref-help', { help: 'mss' }); assert.equal(p.help, 'mss'); act(s, '1412-pref-help', { help: 'mss' }); assert.equal(p.help, null);
  act(s, '1412-pref-help', { help: 'dns' }); assert.equal(p.help, 'dns'); assert.equal(P.handleKey(s, 'Escape'), true); assert.equal(p.help, null);
  act(s, '1412-pref-log-open'); assert.equal(p.modal.type, 'log'); assert.equal(P.handleKey(s, 'Escape'), true); assert.equal(p.modal, null);
  act(s, '1412-pref-diag-check'); assert.equal(p.modal.type, 'diag'); act(s, '1412-pref-modal-cancel'); assert.equal(p.modal, null);
  act(s, '1412-pref-status-refresh'); assert.match(p.diagText, /^Туннель · /); assert.ok(p.notice);
});

finish();
