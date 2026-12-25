// MIGA-26 model checks: VPS view/edit/cancel, specific block reasons, cached MSI retry without restart.
// Run: node design/tests/miga26-update-block.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));

require('../src/win1412/tunnel.js');
require('../src/win1412/servers.js');
require('../src/win1412/admin-operations.js');
require('../src/win1412/routing.js');
require('../src/win1412/settings.js');
require('../src/win1412/model.js');

const N = globalThis.MigaDesign.win1412model;
const S = globalThis.MigaDesign.win1412servers;
const P = globalThis.MigaDesign.win1412settings;
const R = globalThis.MigaDesign.win1412routing;
const O = globalThis.MigaDesign.win1412adminoperations;

const results = [];
function test(name, fn) {
  try { fn(); results.push({ name, status: 'PASS' }); }
  catch (e) { results.push({ name, status: 'FAIL', error: e.stack || String(e) }); }
}

const actP = (s, action, data) => P.handleAction(s, action, { dataset: data || {} });
const actS = (s, action, data) => S.handleAction(s, action, { dataset: data || {} });
const chgS = (s, kind, data, value) => S.handleChange(s, { dataset: Object.assign({ change: kind }, data || {}), value });

test('Исходное состояние miga26-update-block-dark: 1.4.15 → 1.4.16, NewYork/London, UpdateNotice', () => {
  const s = N.createState('miga26-update-block-dark');
  const u = s.preferences.updates;
  assert.equal(u.installed, '1.4.15');
  assert.equal(u.version, '1.4.16');
  assert.equal(u.available, true);
  assert.equal(u.noticeVisible, true);
  assert.equal(u.cachedMsi, false);
  assert.equal(P.detectUpdateBlocker(s), null);
  const ny = s.serversAdmin.records.find((r) => r.id === 'vps-newyork');
  assert.ok(ny);
  assert.equal(ny.displayName, 'NewYork');
  assert.equal(ny.host, '203.0.113.42');
});

test('Сценарий 1: просмотр VPS → Назад, сохранение/отмена правок и черновика не вызывают ложную блокировку', () => {
  const s = N.createState('miga26-update-block-dark');
  const u = s.preferences.updates;
  const ny = s.serversAdmin.records.find((r) => r.id === 'vps-newyork');

  // Просмотр карточки NewYork → Назад
  actS(s, '1412-sv-admin-open', { id: ny.id });
  assert.equal(s.adminView, 'card');
  assert.equal(P.detectUpdateBlocker(s), null);
  assert.equal(S.adminBack(s), true);
  assert.equal(P.detectUpdateBlocker(s), null);

  // Редактирование имени + Сохранить
  actS(s, '1412-sv-admin-open', { id: ny.id });
  chgS(s, '1412-sv-miga26-field', { id: ny.id, field: 'draftName' }, 'NewYork-Main');
  assert.equal(ny.cardDirty, true);
  assert.equal(P.detectUpdateBlocker(s).code, 'vps-dirty');
  actS(s, '1412-sv-miga26-card-save', { id: ny.id });
  assert.equal(ny.displayName, 'NewYork-Main');
  assert.equal(ny.cardDirty, false);
  assert.equal(P.detectUpdateBlocker(s), null);

  // Редактирование пароля SSH + Отменить замену
  actS(s, '1412-sv-miga26-ssh-pw-edit', { id: ny.id });
  assert.equal(P.detectUpdateBlocker(s).code, 'vps-ssh-password');
  actS(s, '1412-sv-miga26-ssh-pw-cancel', { id: ny.id });
  assert.equal(P.detectUpdateBlocker(s), null);

  // Новый сервер (черновик) → Назад (отмена)
  actS(s, '1412-sv-admin-add');
  assert.ok(s.serversAdmin.draft);
  assert.equal(P.detectUpdateBlocker(s).code, 'vps-dirty');
  actS(s, '1412-sv-draft-cancel');
  assert.equal(P.detectUpdateBlocker(s), null);

  // Возврат в Настройки → Обновить до 1.4.16 запускает установку с первой попытки
  N.navigate(s, 'preferences');
  actP(s, '1412-pref-updates-open');
  assert.equal(u.dialog.mode, 'offer');
  actP(s, '1412-pref-update-install');
  assert.equal(u.blockInfo, null);
  assert.equal(u.dialog.mode, 'confirm');
});

test('Сценарий 2: реальные блокировки VPS (активная операция, правки, пароль SSH, HasPending) и VPN/сеанс/место', () => {
  const s = N.createState('miga26-update-block-dark');
  const u = s.preferences.updates;
  const ny = s.serversAdmin.records.find((r) => r.id === 'vps-newyork');

  actP(s, '1412-pref-updates-open');

  // 2.1 Активная операция на NewYork
  actS(s, '1412-sv-miga26-op-start', { id: ny.id });
  actP(s, '1412-pref-update-install');
  assert.equal(u.dialog.mode, 'offer');
  assert.equal(u.blockInfo.code, 'vps-busy');
  assert.match(u.blockInfo.reason, /NewYork/);
  assert.match(u.blockInfo.step, /Серверы → Администрирование/);
  actS(s, '1412-sv-miga26-op-finish', { id: ny.id });

  // 2.2 Замена пароля SSH на NewYork
  actS(s, '1412-sv-miga26-ssh-pw-edit', { id: ny.id });
  actP(s, '1412-pref-update-install');
  assert.equal(u.blockInfo.code, 'vps-ssh-password');
  assert.match(u.blockInfo.reason, /NewYork/);
  assert.match(u.blockInfo.step, /парол/i);
  actS(s, '1412-sv-miga26-ssh-pw-cancel', { id: ny.id });

  // 2.3 Неподтверждённый исход (HasPending)
  O.addPending(ny, { scope: 'server', operation: 'restart', checkResult: 'confirmed', initiator: 'ssh' });
  actP(s, '1412-pref-update-install');
  assert.equal(u.blockInfo.code, 'vps-pending');
  assert.match(u.blockInfo.reason, /NewYork/);
  assert.match(u.blockInfo.step, /проверьте исход/i);
  ny.pendingOps = [];

  // 2.4 Несохранённые изменения VPN
  R.handleChange(s, { dataset: { change: '1412-rt-enabled', id: s.routes.lists[0].id }, checked: !s.routes.lists[0].enabled });
  actP(s, '1412-pref-update-install');
  assert.equal(u.blockInfo.code, 'vpn-dirty');
  assert.match(u.blockInfo.reason, /VPN/i);
  assert.match(u.blockInfo.step, /Применить изменения|Отменить изменения/);
  N.discardNetworkDraft(s);

  // 2.5 Другая сессия и нехватка места
  u.standBlock = 'second-session';
  actP(s, '1412-pref-update-install');
  assert.equal(u.blockInfo.code, 'second-session');
  u.standBlock = 'low-space';
  actP(s, '1412-pref-update-install');
  assert.equal(u.blockInfo.code, 'low-space');
});

test('Сценарий 3: блокировка после скачивания / UAC-отмена сохраняет MSI в кэше; устранение причины запускает из кэша без перезапуска', () => {
  const s = N.createState('miga26-update-block-dark');
  const u = s.preferences.updates;
  const ny = s.serversAdmin.records.find((r) => r.id === 'vps-newyork');

  // Имитация: начали установку, скачали и проверили пакет, но перед msiexec открылась правка на NewYork
  u.standBlockAfterDownload = true;
  actP(s, '1412-pref-updates-open');
  actP(s, '1412-pref-update-install');
  assert.equal(u.dialog.mode, 'confirm');
  actP(s, '1412-pref-update-confirm');
  assert.equal(u.dialog.mode, 'progress');
  assert.equal(u.job.phase, 'download');
  P.advanceUpdate(s); // -> verify
  assert.equal(u.job.phase, 'verify');
  P.advanceUpdate(s); // -> pre-install guard triggers vps-dirty with cachedMsi=true!
  assert.equal(u.dialog.mode, 'offer');
  assert.equal(u.job, null);
  assert.equal(u.cachedMsi, true);
  assert.ok(u.blockInfo);
  assert.equal(u.installed, '1.4.15');

  // Переход из блока на карточку VPS и устранение причины без перезапуска
  actP(s, '1412-pref-update-block-nav');
  assert.equal(u.dialog, null);
  P.resolveAllBlockers(s);
  assert.equal(u.cachedMsi, true);

  // Повторный запуск: пропускает download, идёт с verify (usedCache=true)
  actP(s, '1412-pref-updates-open');
  assert.equal(u.blockInfo, null);
  actP(s, '1412-pref-update-install');
  assert.equal(u.dialog.mode, 'confirm');
  actP(s, '1412-pref-update-confirm');
  assert.equal(u.dialog.mode, 'progress');
  assert.equal(u.job.usedCache, true);
  assert.equal(u.job.phase, 'verify');

  // Проверка отмены UAC на шаге install
  u.standUacCancel = true;
  let guard = 0;
  while (u.job && guard++ < 10) P.advanceUpdate(s);
  assert.equal(u.dialog.mode, 'offer');
  assert.equal(u.blockInfo.code, 'uac-cancel');
  assert.equal(u.cachedMsi, true);
  assert.equal(u.installed, '1.4.15');

  // Повтор без отмены UAC успешно обновляет до 1.4.16
  u.standUacCancel = false;
  actP(s, '1412-pref-update-install');
  assert.equal(u.dialog.mode, 'confirm');
  actP(s, '1412-pref-update-confirm');
  guard = 0;
  while (u.job && guard++ < 10) P.advanceUpdate(s);
  assert.equal(u.dialog.mode, 'done');
  assert.equal(u.installed, '1.4.16');
  assert.equal(u.available, false);
  assert.equal(u.cachedMsi, false);
});

const failed = results.filter((r) => r.status === 'FAIL');
for (const r of results) console.log(`${r.status}  ${r.name}${r.error ? '\n' + r.error : ''}`);
console.log(`\nИтого MIGA-26 (модель): ${results.length - failed.length}/${results.length} PASS`);
fs.mkdirSync(path.join(here, '..', 'verification', '1.4.12', 'miga26'), { recursive: true });
fs.writeFileSync(path.join(here, '..', 'verification', '1.4.12', 'miga26', 'miga26-model-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: results.length - failed.length, total: results.length, results }, null, 2));
if (failed.length) process.exitCode = 1;
