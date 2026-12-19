// Windows 1.4.12 — G-07: серверное обслуживание (обновление/установка MIGA на VPS), реальные клики CDP.
// Run: node design/tests/browser-admin-maintenance-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'servers', 'admin-maintenance');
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
const click = async (selector, wait = 45) => { await page.click(selector); await sleep(wait); };
const rec = (id, expr) => page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id===${js(id)}); return ${expr}; })()`);
const waitStatus = (id, status, timeout = 7000) => page.waitFor(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id===${js(id)}); return r && r.maintenance && r.maintenance.status===${js(status)}; })()`, timeout);
const load = async (id) => { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(40); };

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!MigaDesign.win1412.getState() && !!document.querySelector('[data-testid="adm-clients-list"]')`, 15000);
  await sleep(70);

  await test('Обычный запуск file:// без loadScenario: Запад → Администрирование → карточка → обслуживание; отмена подтверждения безопасна; проверка комплекта → успех 1.4.2→1.4.4; переустановка 1.4.4 не повышает; приложение/настройки/клиенты/другие VPS сохранены', async () => {
    assert.equal(await rec('vps-west', 'r.updateAvailable'), true);
    assert.equal(await rec('vps-west', 'r.hasSsh'), true);
    assert.equal(await rec('vps-west', 'r.service.version'), '1.4.2'); assert.equal(await rec('vps-west', 'r.availableUpdate'), '1.4.4');
    const appVersion = await page.eval(`MigaDesign.win1412.getState().version`);
    const before = await page.eval(`(() => { const rs=MigaDesign.win1412.getState().serversAdmin.records; const w=rs.find(r=>r.id==='vps-west'); return JSON.stringify({ settings:w.settings, clients:w.access.source, others:rs.filter(r=>r.id!=='vps-west').map(r=>({id:r.id,version:r.service.version,update:r.updateAvailable,clients:r.access.source})) }); })()`);
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    await click('[data-testid="admin-row-vps-west"] .w1412-sv-admin-open');
    await click('[data-testid="admin-extras"] summary');
    assert.equal(await exists('[data-testid="admin-update-miga"]'), true);
    await click('[data-testid="admin-update-miga"]');
    assert.equal(await text('[data-testid="sv-confirm-message"]'), 'Установить обновление MIGA из комплекта приложения?');
    await shot('02-fresh-west-confirm-dark.png');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.modal`), null);
    assert.equal(await rec('vps-west', 'r.maintenance.status'), 'idle'); assert.equal(await rec('vps-west', 'r.service.version'), '1.4.2');
    if (await page.eval(`document.querySelector('[data-testid="admin-extras"]').open`) === false) await click('[data-testid="admin-extras"] summary');
    await click('[data-testid="admin-update-miga"]'); await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="admin-maintenance"]'), true);
    assert.equal(await rec('vps-west', 'r.maintenance.status'), 'running');
    assert.match(await text('[data-testid="admin-maintenance-stage"]'), /^Проверка комплекта и доступности обновления…$/);
    assert.equal(await exists('[data-testid="admin-maintenance-progress"]'), true);
    assert.equal(await exists('[data-testid="admin-maintenance-cancel"]'), false, 'в кадре нет команды отмены подготовки');
    assert.equal((await text('[data-testid="admin-maintenance"]')).includes('Отменить подготовку'), false);
    await shot('01-fresh-west-progress-dark.png');
    await waitStatus('vps-west', 'done', 8000);
    await sleep(70);
    assert.equal(await rec('vps-west', 'r.service.version'), '1.4.4');
    assert.equal(await rec('vps-west', 'r.updateAvailable'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().version`), appVersion);
    assert.equal(await text('[data-testid="shell-version"]'), 'Версия 1.4.12');
    assert.match(await text('[data-testid="sv-notice"]'), /Служба успешно обновлена/);
    const after = await page.eval(`(() => { const rs=MigaDesign.win1412.getState().serversAdmin.records; const w=rs.find(r=>r.id==='vps-west'); return JSON.stringify({ settings:w.settings, clients:w.access.source, others:rs.filter(r=>r.id!=='vps-west').map(r=>({id:r.id,version:r.service.version,update:r.updateAvailable,clients:r.access.source})) }); })()`);
    assert.equal(after, before, 'настройки/клиенты Запада и все данные Севера/Юга не изменились');
    await shot('03-fresh-west-done-dark.png');
    if (await page.eval(`document.querySelector('[data-testid="admin-extras"]').open`) === false) await click('[data-testid="admin-extras"] summary');
    assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true, 'переустановка доступна и после обновления');
    await click('[data-testid="admin-reinstall-miga"]');
    assert.equal(await text('[data-testid="sv-confirm-message"]'), 'Переустановить MIGA из комплекта приложения?');
    await click('[data-testid="sv-modal-confirm"]'); await waitStatus('vps-west', 'running', 1500); await waitStatus('vps-west', 'done', 8000); await sleep(70);
    assert.equal(await rec('vps-west', 'r.service.version'), '1.4.4', 'переустановка той же версии 1.4.4 не повышает её');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().version`), '1.4.12');
  });

  await test('SSH-обновление: ошибка проверки комплекта (failAt=upload) сохраняет версию; «Повторить обновление» реальным кликом восстанавливает и завершает', async () => {
    await load('servers-admin-full-dark');
    const before = await page.eval(`(() => { const s=MigaDesign.win1412.getState(); const r=s.serversAdmin.records[0]; return JSON.stringify({settings:r.settings,clients:r.access.source,other:s.serversAdmin.records[1].service.version}); })()`);
    await click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open');
    await click('[data-testid="admin-extras"] summary');
    await click('[data-testid="admin-update-miga"]');
    await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].maintenance.failAt='upload'; true`);
    await click('[data-testid="sv-modal-confirm"]');
    await waitStatus('vps-full', 'running', 1500);
    await shot('04-ssh-progress-dark.png');
    await waitStatus('vps-full', 'error', 8000);
    assert.match(await text('[data-testid="admin-maintenance-error"]'), /Не удалось передать или проверить комплект Linux\. Проверьте SSH и повторите\./);
    assert.equal(await rec('vps-full', 'r.service.version'), '1.4.2'); assert.equal(await rec('vps-full', 'r.updateAvailable'), true);
    await shot('05-ssh-error-dark.png');
    await click('[data-testid="admin-maintenance-retry"]');
    await waitStatus('vps-full', 'running', 1500);
    await waitStatus('vps-full', 'done', 8000); await sleep(70);
    assert.equal(await rec('vps-full', 'r.service.version'), '1.4.4'); assert.equal(await rec('vps-full', 'r.updateAvailable'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().version`), '1.4.12');
    const after = await page.eval(`(() => { const s=MigaDesign.win1412.getState(); const r=s.serversAdmin.records[0]; return JSON.stringify({settings:r.settings,clients:r.access.source,other:s.serversAdmin.records[1].service.version}); })()`);
    assert.equal(after, before);
    await shot('06-ssh-done-dark.png');
  });

  await test('Приглашение (vpn_update): отдельное подтверждение, неизвестный исход → pending, повторный запуск недоступен, «Проверить исход обновления» → успех; настройки/клиенты/второй VPS и версия приложения не тронуты', async () => {
    await load('servers-admin-same-name-dark');
    const before = await page.eval(`(() => { const rs=MigaDesign.win1412.getState().serversAdmin.records; const b=rs.find(r=>r.id==='vps-same-vpn'); return JSON.stringify({settings:b.settings,clients:b.access.source,other:rs.find(r=>r.id==='vps-same-ssh')}); })()`);
    assert.equal(await rec('vps-same-vpn', 'r.access.capabilities.vpn_update'), true);
    assert.equal(await rec('vps-same-vpn', 'r.updateAvailable'), false);
    assert.equal(await rec('vps-same-vpn', 'r.service.version'), '1.4.4');
    await click('[data-testid="admin-row-vps-same-vpn"] .w1412-sv-admin-open');
    await click('[data-testid="admin-extras"] summary');
    await page.eval(`MigaDesign.win1412.getState().serversAdmin.records.find(r=>r.id==='vps-same-vpn').maintenance.nextOutcome='unknown'; true`);
    await click('[data-testid="admin-update-miga"]');
    assert.equal(await text('[data-testid="sv-confirm-message"]'), 'Обновить VPN на Одинаковый узел из официального выпуска MIGA? Сеансы прервутся.');
    await click('[data-testid="sv-modal-confirm"]');
    await waitStatus('vps-same-vpn', 'running', 1500);
    await waitStatus('vps-same-vpn', 'unknown', 5000);
    assert.match(await text('[data-testid="admin-maintenance-error"]'), /Исход обновления неизвестен\. Подключитесь по тому же приглашению и проверьте результат\./);
    assert.equal(await rec('vps-same-vpn', '!!r.maintenance.pending'), true);
    assert.equal(await exists('[data-testid="admin-update-miga"]'), false, 'пока pending есть только «Проверить исход обновления», повторный запуск недоступен');
    const job = await rec('vps-same-vpn', 'r.maintenance.jobId');
    await shot('07-vpn-unknown-dark.png');
    await click('[data-testid="admin-maintenance-check-outcome"]');
    await waitStatus('vps-same-vpn', 'done', 5000); await sleep(70);
    assert.equal(await rec('vps-same-vpn', 'r.service.version'), '1.4.4'); assert.equal(await rec('vps-same-vpn', 'r.updateAvailable'), false);
    assert.ok((await rec('vps-same-vpn', 'r.maintenance.jobId')) > job);
    const after = await page.eval(`(() => { const rs=MigaDesign.win1412.getState().serversAdmin.records; const b=rs.find(r=>r.id==='vps-same-vpn'); return JSON.stringify({settings:b.settings,clients:b.access.source,other:rs.find(r=>r.id==='vps-same-ssh')}); })()`);
    assert.equal(after, before); assert.equal(await page.eval(`MigaDesign.win1412.getState().version`), '1.4.12');
    await shot('08-vpn-done-dark.png');
  });

  await test('Светлая тема и минимальное окно 839×522: этапы обновления и успех читаемы, горизонтального overflow нет', async () => {
    await load('servers-admin-full-dark');
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.viewport={width:839,height:522}; s.windowMaximized=false; MigaDesign.win1412.setTheme('light', true); return true; })()`);
    await sleep(60);
    await click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open');
    await click('[data-testid="admin-extras"] summary');
    await click('[data-testid="admin-update-miga"]'); await click('[data-testid="sv-modal-confirm"]');
    await waitStatus('vps-full', 'running', 1500);
    assert.match(await text('[data-testid="admin-maintenance-stage"]'), /Проверка комплекта/);
    const fit = await page.eval(`(() => { const e=document.querySelector('[data-testid="admin-maintenance"]'), a=document.querySelector('[data-testid="app-frame"]'), r=e.getBoundingClientRect(), ar=a.getBoundingClientRect(); return {inside:r.left>=ar.left-1 && r.right<=ar.right+1, scroll:a.scrollWidth<=a.clientWidth+1}; })()`);
    assert.deepEqual(fit, { inside: true, scroll: true });
    await shot('09-light-min-progress.png');
    await waitStatus('vps-full', 'done', 8000); await sleep(70);
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), 'light');
    assert.match(await text('[data-testid="admin-maintenance-result"]'), /Служба успешно обновлена/);
    await shot('10-light-min-done.png');
  });

  await test('Только локальные file://-ресурсы и нет JS-исключений', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер G-07 обслуживания службы VPS 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-admin-maintenance-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) { /* ignore */ }
  try { browser.child.kill(); } catch (_) { /* ignore */ }
}
