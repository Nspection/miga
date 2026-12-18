// Windows 1.4.12 — G-10 (частично): клики site_transfer и restart/start.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';
const here = path.dirname(fileURLToPath(import.meta.url)), root = path.join(here, '..'), outDir = path.join(root, 'verification', '1.4.12', 'servers', 'admin-conditions'); fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser(), page = browser.page, checks = [], sleep = (ms) => new Promise((r) => setTimeout(r, ms)), js = (v) => JSON.stringify(v);
async function test(n, fn) { try { await fn(); checks.push({ n, status: 'PASS' }); console.log('PASS  ' + n); } catch (e) { checks.push({ n, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + n + '\n' + (e.stack || e)); } }
const text = (s) => page.eval(`((e)=>e?e.textContent.trim():null)(document.querySelector(${js(s)}))`);
const exists = (s) => page.eval(`!!document.querySelector(${js(s)})`);
const click = async (s) => { await page.click(s); await sleep(40); };
const shot = (n) => page.screenshot(path.join(outDir, n));
const load = async (id) => { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(40); };
const rec = (id, expr) => page.eval(`(()=>{const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id===${js(id)}); return ${expr};})()`);
try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html'))); await page.waitFor(`!!window.MigaDesign && !!MigaDesign.win1412.getState() && !!document.querySelector('[data-testid="adm-clients-list"]')`, 15000); await sleep(70);
  await test('site_transfer через приглашение: кнопка видна у неподтверждённого VPN-only, подтверждение/отмена/уведомление', async () => {
    await load('servers-admin-same-name-dark'); await click('[data-testid="admin-row-vps-same-vpn"] .w1412-sv-admin-open'); await click('[data-testid="admin-extras"] summary'); assert.equal(await exists('[data-testid="admin-transfer-site"]'), true);
    await click('[data-testid="admin-transfer-site"]'); assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Передать сайт загрузок'); assert.match(await text('[data-testid="sv-confirm-message"]'), /Передать сайт с 203\.0\.113\.10 через приглашение MIGA\?/); await click('[data-testid="sv-modal-cancel"]'); assert.equal(await rec('vps-same-vpn', '!!r.site.transferred'), false); await click('[data-testid="admin-extras"] summary');
    await click('[data-testid="admin-transfer-site"]'); await click('[data-testid="sv-modal-confirm"]'); assert.equal(await rec('vps-same-vpn', 'r.site.transferred'), true); assert.match(await text('[data-testid="sv-notice"]'), /Передача сайта запущена по приглашению MIGA/); assert.equal(await rec('vps-same-vpn', 'r.access.source.clients.length > 0'), true); await shot('01-site-transfer-done-dark.png');
  });
  await test('ShowRestart/start: server_restart от ActiveFeatures, не прямой проверки SSH; клики меняют running/restarts и notice', async () => {
    await load('servers-admin-full-dark'); await page.eval(`(()=>{const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id==='vps-full'); r.access.capabilities.server_restart=true; MigaDesign.win1412.setTheme('dark', true); return true;})()`); await sleep(40); await click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open'); await click('[data-testid="admin-extras"] summary'); assert.equal(await exists('[data-testid="admin-restart-server"]'), true); assert.equal(await exists('[data-testid="admin-start-service"]'), false);
    await click('[data-testid="admin-restart-server"]'); assert.equal(await rec('vps-full', 'r.service.restarts'), 1); assert.match(await text('[data-testid="sv-notice"]'), /Служба MIGA перезапущена/);
    await page.eval(`(()=>{const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id==='vps-full'); r.service.running=false; MigaDesign.win1412.setTheme('dark', true); return true;})()`); await sleep(40); await click('[data-testid="admin-extras"] summary'); assert.equal(await exists('[data-testid="admin-start-service"]'), true); await click('[data-testid="admin-start-service"]'); assert.equal(await rec('vps-full', 'r.service.running'), true); assert.match(await text('[data-testid="sv-notice"]'), /Служба MIGA запущена/); await shot('02-restart-start-done-dark.png');
    await page.eval(`(()=>{const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id==='vps-full'); r.sshOwners.forEach(o=>{o.connected=false;o.confirmed=false;}); MigaDesign.win1412adminowners.syncCard(r); r.hasConfirmedVpn=true; r.access.enabled=false; r.access.capabilities.management=false; MigaDesign.win1412.setTheme('dark', true); return MigaDesign.win1412adminmaintenance.hasConfirmedSsh(r);})()`); await sleep(40); await click('[data-testid="admin-extras"] summary'); assert.equal(await rec('vps-full', 'MigaDesign.win1412adminmaintenance.hasConfirmedSsh(r)'), false); assert.equal(await exists('[data-testid="admin-restart-server"]'), true, 'ShowRestart без прямой проверки SSH при активном канале'); await click('[data-testid="admin-restart-server"]'); assert.equal(await rec('vps-full', 'r.service.restarts'), 2); await shot('03-restart-without-ssh-dark.png');
    await page.eval(`(()=>{const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id==='vps-full'); r.hasConfirmedVpn=false; r.directSession={connected:false}; r.access.enabled=false; r.access.capabilities.management=false; MigaDesign.win1412.setTheme('dark', true); return true;})()`); await sleep(40); await click('[data-testid="admin-extras"] summary'); assert.equal(await exists('[data-testid="admin-restart-server"]'), false, 'при потере живого канала кнопка исчезает, сохранённый management не помогает');
  });
  await test('Только локальные ресурсы и нет JS-исключений', async () => { assert.equal(page.errors.length, 0, page.errors.join(' | ')); assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []); });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL'); console.log(`\nИтого браузер G-10 условные команды 1.4.12 (частично): ${checks.length - failed.length}/${checks.length} PASS`); fs.writeFileSync(path.join(outDir, 'browser-admin-conditions-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2)); if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) {} try { browser.child.kill(); } catch (_) {}
}
