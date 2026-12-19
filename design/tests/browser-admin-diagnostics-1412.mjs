// Windows 1.4.12 — modern administration diagnostics browser checks (CDP clicks + real in-page timers).
// Run: node design/tests/browser-admin-diagnostics-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'servers', 'admin-diagnostics');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const js = (v) => JSON.stringify(v);
async function test(name, fn) {
  try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); }
  catch (e) { checks.push({ name, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + name + '\n' + (e.stack || e)); }
}
const text = (selector) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(selector)}))`);
const exists = (selector) => page.eval(`!!document.querySelector(${js(selector)})`);
const disabled = (selector) => page.eval(`((e)=>e ? e.disabled : null)(document.querySelector(${js(selector)}))`);
const shot = (name) => page.screenshot(path.join(outDir, name));
const load = async () => { await page.eval(`MigaDesign.win1412.loadScenario('servers-admin-clients-dark')`); await sleep(35); };
const click = async (selector, wait = 30) => { await page.click(selector); await sleep(wait); };
async function setInput(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('not found: '+${js(selector)}); e.focus(); e.value=${js(String(value))}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(25);
}
const diag = (expr) => page.eval(`(() => { const d=MigaDesign.win1412.getState().serversAdmin.records[0].diag; return ${expr}; })()`);
const udpDone = () => page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records[0].diag.udp.running === false`, 4000);
async function openDiag() { await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await exists('[data-testid="adm-diag-udp-quick"]'), true); }
async function setView(theme, w, h) {
  await page.eval(`(() => { const api=MigaDesign.win1412, s=api.getState(); s.viewport={width:${w},height:${h}}; s.windowMaximized=false; api.setTheme(${js(theme)}, true); return true; })()`);
  await sleep(30);
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412`, 15000);

  await test('Современная «Проверка»: статус/сеть/время читают поля, а не константы; счётчик сеансов общий', async () => {
    await load(); await openDiag();
    assert.match(await text('[data-testid="adm-diag-status"]'), /Служба запущена\. Версия 1\.4\.4\. Сеансов 3 из 64\./);
    await click('[data-testid="adm-diag-network-btn"]');
    assert.match(await text('[data-testid="adm-diag-network"]'), /Интерфейс MIGA TUN/);
    assert.match(await text('[data-testid="adm-diag-network"]'), /Ошибки UDP \(приём \/ отправка\): 0 \/ 2/);
    assert.match(await text('[data-testid="adm-diag-network"]'), /Отправлено UDP · 1234\s+Записано TUN · 2048/);
    await click('[data-testid="adm-diag-time-btn"]');
    assert.match(await text('[data-testid="adm-diag-time"]'), /Время сервера: 2026-12-18 12:00:00Z/);
    assert.match(await text('[data-testid="adm-diag-time"]'), /Синхронизация NTP: состояние недоступно\./);
    await shot('01-diagnostics-status-dark.png');
  });

  await test('Синхронизация времени: подтверждение, отмена, «Запрос принят» ≠ NTP подтверждена; Escape закрывает диалог', async () => {
    await load(); await openDiag(); await click('[data-testid="adm-diag-time-btn"]');
    await click('[data-testid="adm-diag-sync-btn"]');
    assert.equal(await exists('[data-testid="adm-diag-sync-dialog"]'), true);
    assert.equal(await text('[data-testid="adm-diag-sync-message"]'), 'Запустить синхронизацию часов на сервере?');
    await shot('02-ntp-sync-confirm-dark.png');
    await click('[data-testid="adm-diag-sync-cancel"]');
    assert.equal(await exists('[data-testid="adm-diag-sync-dialog"]'), false);
    assert.equal(await diag('d.server.sync_request'), '');
    await click('[data-testid="adm-diag-sync-btn"]'); await page.key('Escape', 'Escape'); await sleep(35);
    assert.equal(await exists('[data-testid="adm-diag-sync-dialog"]'), false);
    await click('[data-testid="adm-diag-sync-btn"]'); await click('[data-testid="adm-diag-sync-confirm"]');
    assert.equal(await text('[data-testid="adm-diag-time"]'), 'Запрос принят. Нажмите «Проверить время», чтобы узнать результат.');
    assert.equal(await diag('d.server.sync_request'), 'requested');
    await shot('03-ntp-request-accepted-dark.png');
    await click('[data-testid="adm-diag-time-btn"]');
    assert.match(await text('[data-testid="adm-diag-time"]'), /Синхронизация NTP: не подтверждена\. Команда синхронизации выполнена\./);
    await page.eval(`(() => { const d=MigaDesign.win1412.getState().serversAdmin.records[0].diag; d.server.ntp_synchronized=true; d.server.sync_request=''; return true; })()`);
    await click('[data-testid="adm-diag-time-btn"]');
    assert.match(await text('[data-testid="adm-diag-time"]'), /Синхронизация NTP: подтверждена\./);
  });

  await test('UDP «Проверить UDP»: running блокирует поля/кнопки, показывает «Отменить», затем итог по таймеру', async () => {
    await load(); await openDiag(); await click('[data-testid="adm-diag-udp-quick"]', 15);
    assert.equal(await text('[data-testid="adm-diag-udp"]'), 'Проверяем UDP · Быстрая проверка · выполнено 0 из 1');
    assert.equal(await exists('[data-testid="adm-diag-udp-cancel"]'), true);
    assert.equal(await disabled('[data-testid="adm-diag-udp-quick"]'), true);
    assert.equal(await disabled('[data-testid="adm-diag-udp-windows"]'), true);
    assert.equal(await disabled('[data-testid="adm-diag-udp-low"]'), true);
    assert.equal(await disabled('[data-testid="adm-diag-udp-high"]'), true);
    await shot('04-udp-quick-running-dark.png');
    await udpDone();
    assert.match(await text('[data-testid="adm-diag-udp"]'), /Быстрая проверка · Windows 51000 ↔ 203\.0\.113\.10:10000 · портов проверено 1 из 1/);
    assert.match(await text('[data-testid="adm-diag-udp"]'), /Клиент → сервер · 1 из 1/);
    assert.match(await text('[data-testid="adm-diag-udp"]'), /Сервер → клиент · 1 из 1/);
    assert.equal(await exists('[data-testid="adm-diag-udp-cancel"]'), false);
    assert.equal(await disabled('[data-testid="adm-diag-udp-windows"]'), false);
    await shot('05-udp-quick-done-dark.png');
  });

  await test('UDP из Windows: неверный диапазон; прогресс N из M, «Отменить» сохраняет частичный результат; поздний таймер не меняет его', async () => {
    await load(); await openDiag();
    await setInput('[data-testid="adm-diag-udp-low"]', '5'); await click('[data-testid="adm-diag-udp-windows"]');
    assert.equal(await text('[data-testid="adm-diag-udp"]'), 'Укажите порт или диапазон от 1024 до 65535. Для автоматического выбора введите 0 без конца диапазона.');
    await setInput('[data-testid="adm-diag-udp-low"]', '1024'); await setInput('[data-testid="adm-diag-udp-high"]', '1040');
    await click('[data-testid="adm-diag-udp-windows"]', 20);
    assert.match(await text('[data-testid="adm-diag-udp"]'), /Проверяем UDP · Порт Windows · выполнено 0 из 17/);
    await page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records[0].diag.udp.tested >= 3`, 2000);
    const mid = await text('[data-testid="adm-diag-udp"]'); assert.match(mid, /портов проверено 3 из 17/);
    await shot('06-udp-windows-running-dark.png');
    await click('[data-testid="adm-diag-udp-cancel"]');
    const cancelled = await text('[data-testid="adm-diag-udp"]'); const tested = await diag('d.udp.tested'); assert.ok(tested >= 3);
    assert.equal(cancelled, 'Проверка отменена. Проверено портов · ' + tested + '.');
    await sleep(500);
    assert.equal(await text('[data-testid="adm-diag-udp"]'), cancelled); assert.equal(await diag('d.udp.tested'), tested);
    assert.equal(await disabled('[data-testid="adm-diag-udp-windows"]'), false);
    await shot('07-udp-windows-cancelled-dark.png');
  });

  await test('UDP: ошибка «probe_busy» и повтор; крупный диапазон завершается ускоренными тиками', async () => {
    await load(); await openDiag(); await setInput('[data-testid="adm-diag-udp-low"]', '1500'); await setInput('[data-testid="adm-diag-udp-high"]', '1501');
    await page.eval(`(() => { MigaDesign.win1412.getState().serversAdmin.records[0].diag.nextUdpOutcome='probe_busy'; return true; })()`);
    await click('[data-testid="adm-diag-udp-windows"]'); await udpDone();
    assert.equal(await text('[data-testid="adm-diag-udp"]'), 'Сервер уже выполняет проверки UDP. Повторите через несколько секунд.');
    assert.equal(await disabled('[data-testid="adm-diag-udp-windows"]'), false);
    await shot('08-udp-probe-busy-dark.png');
    await page.eval(`(() => { MigaDesign.win1412.getState().serversAdmin.records[0].diag.nextUdpOutcome=''; return true; })()`);
    await click('[data-testid="adm-diag-udp-windows"]'); await udpDone();
    assert.match(await text('[data-testid="adm-diag-udp"]'), /портов проверено 2 из 2/);
    await setInput('[data-testid="adm-diag-udp-low"]', '1024'); await setInput('[data-testid="adm-diag-udp-high"]', '65535');
    await click('[data-testid="adm-diag-udp-windows"]');
    assert.match(await text('[data-testid="adm-diag-udp"]'), /выполнено 0 из 64512/);
    await udpDone();
    assert.match(await text('[data-testid="adm-diag-udp"]'), /портов проверено 64512 из 64512/);
  });

  await test('Уход на другую вкладку отменяет активную проверку; возврат показывает отмену и свободные кнопки', async () => {
    await load(); await openDiag(); await setInput('[data-testid="adm-diag-udp-low"]', '1024'); await setInput('[data-testid="adm-diag-udp-high"]', '1040');
    await click('[data-testid="adm-diag-udp-windows"]', 15);
    assert.equal(await diag('d.udp.running'), true);
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await diag('d.udp.running'), false);
    assert.match(await diag('d.udp.report'), /^Проверка отменена\. Проверено портов · 0\.$/);
    await click('[data-testid="admin-tab-diagnostics"]');
    assert.match(await text('[data-testid="adm-diag-udp"]'), /Проверка отменена\. Проверено портов · 0\./);
    assert.equal(await exists('[data-testid="adm-diag-udp-cancel"]'), false);
    assert.equal(await disabled('[data-testid="adm-diag-udp-quick"]'), false);
  });

  await test('Обе темы × обычное/минимальное окно: диагностика и завершённый UDP-отчёт без горизонтального overflow', async () => {
    const cases = [['dark', 984, 562, 'dark-normal'], ['light', 984, 562, 'light-normal'], ['dark', 839, 522, 'dark-min'], ['light', 839, 522, 'light-min']];
    for (const [theme, w, h, tag] of cases) {
      await load(); await setView(theme, w, h); await openDiag();
      const g = await page.eval(`(() => { const e=document.querySelector('.w1412-inv-frame'), r=e.getBoundingClientRect(); return {w:r.width,h:r.height,sw:e.scrollWidth,cw:e.clientWidth}; })()`);
      assert.ok(g.sw <= g.cw + 1, tag + ' diagnostics overflow: ' + g.sw + '/' + g.cw);
      await shot('20-diagnostics-' + tag + '.png');
      await click('[data-testid="adm-diag-network-btn"]'); await click('[data-testid="adm-diag-udp-quick"]'); await udpDone();
      await shot('21-diagnostics-result-' + tag + '.png');
    }
  });

  await test('Только локальные ресурсы, без JS-исключений', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер современной диагностики 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-admin-diagnostics-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) { /* ignore */ }
  try { browser.child.kill(); } catch (_) { /* ignore */ }
}
