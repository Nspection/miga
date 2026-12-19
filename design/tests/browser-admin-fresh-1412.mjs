// Windows 1.4.12 — fresh file:// index.html, NO loadScenario / QA / JS navigation.
// The whole path is real CDP clicks: Приглашения → Сеансы → Проверка → Назад → список → другой VPS → управление → приглашения.
// Run: node design/tests/browser-admin-fresh-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'servers', 'admin-access', 'fresh-start');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const js = (v) => JSON.stringify(v);
async function test(name, fn) { try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); } catch (e) { checks.push({ name, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const text = (selector) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(selector)}))`);
const exists = (selector) => page.eval(`!!document.querySelector(${js(selector)})`);
const shot = (name) => page.screenshot(path.join(outDir, name));
const click = async (selector, wait = 40) => { await page.click(selector); await sleep(wait); };
async function setInput(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('not found: ' + ${js(selector)}); e.focus(); e.value=${js(String(value))}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(30);
}
const st = (expr) => page.eval(`(() => { const s=MigaDesign.win1412.getState(); return ${expr}; })()`);
const rec = (index, expr) => page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records[${index}]; return ${expr}; })()`);
const fprint = (index) => rec(index, 'JSON.stringify(r.access.source)');
const shapeExpr = `JSON.stringify(r.access.clients.map(c=>({id:c.id,name:c.name,role:c.role,expiryAt:c.expiryAt,limit:c.limit,sessions:c.sessions})))`;
let initialShape = null, northAfterEdit = null;

try {
  // NAVIGATE THE REAL FILE ONLY. No page.eval navigation, no loadScenario, no QA scenario.
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!MigaDesign.win1412.getState() && !!document.querySelector('[data-testid="adm-clients-list"]')`, 15000);
  await sleep(80);

  await test('Свежий file://index.html без loadScenario: modern-список с первого кадра, у всех 3 VPS те же исходные 8 приглашений', async () => {
    assert.equal(await st('s.scenarioId'), 'ref-invitations');
    assert.equal(await st('s.serversAdmin.records.length'), 3);
    assert.equal(await st('s.serversAdmin.records.every(r=>!!r.access && r.access.enabled && r.access.capabilities.client_roles && r.access.source.clients.length===8)'), true);
    assert.equal(await st('s.invitations.rows === s.serversAdmin.records[0].access.clients'), true, 'стартовый список читает единый снимок record.access');
    assert.equal(await st('s.invitations.rows.length'), 8);
    assert.equal(await st('s.serversAdmin.records[0].access.source.sessions.length'), 1);
    assert.equal(await st('MigaDesign.win1412adminaccess.hasModern(s)'), true);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
    assert.equal(await exists('[data-testid="invitations-list"]'), false);
    initialShape = await rec(0, shapeExpr);
    assert.equal(initialShape, await rec(1, shapeExpr)); assert.equal(initialShape, await rec(2, shapeExpr));
    await shot('01-fresh-start-dark.png');
  });

  await test('Свежий старт: Сеансы→Приглашения сохраняют id/имена/роли/сроки/лимиты/числа сеансов; правка с первого экрана сохраняется, затем Проверка доступна', async () => {
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await st('s.adminSection'), 'sessions');
    assert.equal(await exists('[data-testid="admin-section-sessions"]'), true);
    assert.match(await text('[data-testid="sv-sessions-heading"]'), /^Сеансы · 1$/);
    const sessionId = await st('s.serversAdmin.records[0].access.sessions[0].id');
    assert.equal(await exists(`[data-testid="adm-session-${sessionId}"]`), true);
    await shot('02-fresh-sessions-dark.png');
    await click('[data-testid="admin-tab-clients"]');
    assert.equal(await rec(0, shapeExpr), initialShape, 'id/имена/роли/сроки/лимиты/сеансы не подменены после Сеансы→Приглашения');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
    // Правка с первого экрана — modern-обработчиками, без отдельной legacy-модели.
    const firstId = await rec(0, `r.access.clients[0].id`);
    await click(`[data-testid="adm-client-${firstId}"]`);
    await setInput('[data-testid="adm-client-name"]', 'Север с первого экрана');
    await setInput('[data-testid="adm-client-limit"]', '6');
    await click('[data-testid="adm-client-save"]');
    northAfterEdit = await rec(0, shapeExpr);
    assert.notEqual(northAfterEdit, initialShape);
    assert.equal(await rec(0, `r.access.clients.find(c=>c.id===${js(firstId)}).name`), 'Север с первого экрана');
    assert.equal(await rec(0, `r.access.clients.find(c=>c.id===${js(firstId)}).limit`), 6);
    assert.equal(await rec(1, shapeExpr), initialShape, 'правка Севера не меняет Юг');
    assert.equal(await rec(2, shapeExpr), initialShape, 'правка Севера не меняет Запад');
    await click('[data-testid="admin-tab-sessions"]'); await click('[data-testid="admin-tab-clients"]');
    assert.equal(await rec(0, shapeExpr), northAfterEdit, 'правка с первого экрана сохраняется после ухода на Сеансы и возврата');
    await click('[data-testid="admin-tab-sessions"]');
    await click('[data-testid="admin-tab-diagnostics"]');
    assert.equal(await st('s.adminSection'), 'diagnostics');
    assert.equal(await exists('[data-testid="adm-diag-status"]'), true);
    assert.match(await text('[data-testid="adm-diag-status"]'), /Служба запущена\. Версия 1\.4\.4\. Сеансов 1 из 64\./);
    assert.equal(await exists('[data-testid="adm-diag-udp-quick"]'), true);
    await shot('03-fresh-diagnostics-dark.png');
  });

  await test('Назад → список → другой VPS → управление → приглашения: modern-действия и изоляция по общим id клиентов', async () => {
    await click('[data-testid="admin-back"]');
    assert.equal(await st('s.adminView'), 'card');
    await click('[data-testid="admin-card-back"]');
    assert.equal(await st('s.adminView'), 'list');
    assert.equal(await exists('[data-testid="admin-row-vps-south"]'), true);
    await click('[data-testid="admin-row-vps-south"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await st('s.adminView'), 'section');
    assert.equal(await st('s.adminSection'), 'clients');
    assert.equal(await st('s.serversAdmin.selectedId'), 'vps-south');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
    const northId = await rec(0, `r.access.clients[0].id`), southId = await rec(1, `r.access.clients[0].id`);
    assert.equal(northId, southId); assert.equal(String(northId).startsWith('synthetic-id-'), true);
    const northBefore = await fprint(0); const southRev = await rec(1, `r.access.clients[0].revision`);
    await click(`[data-testid="adm-client-${southId}"]`);
    assert.equal(await exists('[data-testid="adm-client-editor"]'), true);
    await setInput('[data-testid="adm-client-name"]', 'Юг после свежего старта');
    await setInput('[data-testid="adm-client-limit"]', '2');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await rec(1, `r.access.clients.find(c=>c.id===${js(northId)}).name`), 'Юг после свежего старта');
    assert.equal(await rec(1, `r.access.clients.find(c=>c.id===${js(northId)}).limit`), 2);
    assert.equal(await rec(1, `r.access.clients.find(c=>c.id===${js(northId)}).revision`), southRev + 1);
    assert.equal(await fprint(0), northBefore, 'изменение южного VPS не меняет северный с тем же id клиента');
    assert.equal(await rec(0, `r.access.clients.find(c=>c.id===${js(northId)}).name`), 'Север с первого экрана');
    await shot('04-fresh-south-clients-dark.png');
  });

  await test('Свежий сценарий: защита несохранённого черновика на вкладке, отмена сохраняет, подтверждение отбрасывает; возврат на первый VPS ничего не перезаписал', async () => {
    const draftId = await rec(1, `r.access.clients[1].id`), draftName = await rec(1, `r.access.clients[1].name`);
    const clientId = await rec(0, `r.access.clients[0].id`);
    await click(`[data-testid="adm-client-${draftId}"]`);
    await setInput('[data-testid="adm-client-name"]', 'Черновик после свежего старта');
    await click('[data-testid="admin-tab-ports"]');
    assert.equal(await exists('[data-testid="adm-confirm-dialog"]'), true);
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отказаться от несохранённых изменений приглашения?');
    assert.equal(await st('s.adminSection'), 'clients');
    await shot('05-fresh-draft-guard-dark.png');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Черновик после свежего старта');
    await click('[data-testid="admin-tab-ports"]'); await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await st('s.adminSection'), 'ports');
    assert.equal(await st('s.adminView'), 'section');
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
    await click('[data-testid="admin-tab-clients"]');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.match(await text('[data-testid="adm-clients-list"]'), /Юг после свежего старта/);
    assert.equal(await rec(1, `r.access.source.clients.find(c=>c.id===${js(draftId)}).name`), draftName, 'подтверждённый отказ не записал черновик');
    assert.equal(await rec(1, `r.access.source.clients.find(c=>c.id===${js(draftId)}).revision`), await rec(1, `r.access.clients.find(c=>c.id===${js(draftId)}).revision`));
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    const northSourceBeforeReturn = await st(`JSON.stringify(s.serversAdmin.records[0].access.source)`);
    await click('[data-testid="admin-row-vps-north"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await st('s.serversAdmin.selectedId'), 'vps-north');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await st(`JSON.stringify(s.serversAdmin.records[0].access.source)`), northSourceBeforeReturn);
    assert.equal(await rec(0, `r.access.clients.find(c=>c.id===${js(draftId)}).name`), draftName);
    assert.equal(await rec(1, `r.access.clients.find(c=>c.id===${js(draftId)}).name`), draftName);
    assert.equal(await rec(1, `r.access.clients.find(c=>c.id===${js(clientId)}).name`), 'Юг после свежего старта', 'изменение Юга сохраняется при обратном переходе');
    assert.equal(await rec(0, `r.access.clients.find(c=>c.id===${js(clientId)}).name`), 'Север с первого экрана');
  });

  await test('Обе темы на свежем старте: переключение Светлая через Настройки → Серверы, современные экраны читаемы, горизонтального overflow нет', async () => {
    await click('[data-testid="nav-preferences"]');
    assert.equal(await st('s.section'), 'preferences');
    assert.equal(await exists('[data-testid="preferences-screen"]'), true);
    await setInput('[data-testid="settings-theme"]', 'light');
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), 'light');
    await click('[data-testid="nav-servers"]');
    assert.equal(await st('s.section'), 'servers');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await rec(0, 'r.access.clients.length'), 8);
    assert.match(await text('[data-testid="adm-clients-list"]'), /Север с первого экрана/);
    const overflow = await page.eval(`(() => { const e=document.querySelector('[data-testid="app-frame"]'); return e.scrollWidth <= e.clientWidth + 1; })()`);
    assert.equal(overflow, true);
    await shot('06-fresh-north-clients-light.png');
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await exists('[data-testid="admin-section-sessions"]'), true);
    await shot('07-fresh-sessions-light.png');
    await click('[data-testid="admin-tab-diagnostics"]');
    assert.equal(await exists('[data-testid="adm-diag-udp-quick"]'), true);
    await shot('08-fresh-diagnostics-light.png');
  });

  await test('Только локальные ресурсы, без JS-исключений и без вызовов loadScenario', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
    assert.equal(await page.eval(`document.body.textContent.includes('QA')`), false);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер администрирования «свежий file://» 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-admin-fresh-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) { /* browser may close before replying */ }
  try { browser.child.kill(); } catch (_) { /* already closed */ }
}
