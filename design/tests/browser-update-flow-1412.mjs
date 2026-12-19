// Windows 1.4.12 — application update progress, cancel, failure/retry and theme/size checks.
// Run: node design/tests/browser-update-flow-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'settings', 'update-flow');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const js = (v) => JSON.stringify(v);
async function test(name, fn) { try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); } catch (e) { checks.push({ name, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const text = (s) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(s)}))`);
const exists = (s) => page.eval(`!!document.querySelector(${js(s)})`);
const shot = (name) => page.screenshot(path.join(outDir, name));
const load = async (id = 'settings-update-available-dark') => { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(30); };
const click = async (s, wait = 25) => { await page.click(s); await sleep(wait); };
const updates = (expr) => page.eval(`(() => { const u=MigaDesign.win1412.getState().preferences.updates; return ${expr}; })()`);
const waitDone = () => page.waitFor(`(() => { const u=MigaDesign.win1412.getState().preferences.updates; return !!u.dialog && u.dialog.mode === 'done'; })()`, 5000);
async function setView(theme, w, h) {
  await page.eval(`(() => { const api=MigaDesign.win1412, s=api.getState(); s.viewport={width:${w},height:${h}}; s.windowMaximized=false; api.setTheme(${js(theme)}, true); return true; })()`);
  await sleep(30);
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412`, 15000);

  await test('Подтверждение обновления показывает этапы прогресса, версия не меняется до конца, прогресс нельзя закрыть Escape', async () => {
    await load(); await click('[data-testid="pref-updates-open"]'); await click('[data-testid="pref-update-install"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Скачается обновление 1\.4\.13/);
    await click('[data-testid="pref-update-confirm"]');
    assert.match(await text('[data-testid="pref-update-progress"]'), /Скачиваем обновление…/);
    assert.equal(await exists('[data-testid="pref-update-progressbar"]'), true);
    assert.equal(await exists('[data-testid="pref-update-cancel-progress"]'), true);
    assert.equal(await exists('[data-testid="pref-update-confirm"]'), false);
    assert.equal(await updates('u.installed'), '1.4.12'); assert.equal(await updates('u.available'), true);
    await page.key('Escape', 'Escape'); await sleep(30);
    assert.equal(await exists('[data-testid="pref-update-dialog"]'), true);
    await shot('01-update-progress-download-dark.png');
    await page.waitFor(`(() => { const u=MigaDesign.win1412.getState().preferences.updates; return !!u.job && u.job.phase === 'verify'; })()`, 3000);
    assert.match(await text('[data-testid="pref-update-progress"]'), /Проверяем подпись…/);
    assert.equal(await exists('[data-testid="pref-update-cancel-progress"]'), false);
    assert.equal(await updates('u.installed'), '1.4.12');
    await waitDone();
    assert.match(await text('[data-testid="pref-update-dialog"]'), /MIGA обновлена до 1\.4\.13\./);
    assert.equal(await updates('u.installed'), '1.4.13'); assert.equal(await updates('u.available'), false);
    await shot('02-update-done-dark.png');
  });

  await test('Отмена загрузки не устанавливает версию и возвращает предложение; можно снова начать и завершить', async () => {
    await load(); await click('[data-testid="pref-updates-open"]'); await click('[data-testid="pref-update-install"]'); await click('[data-testid="pref-update-confirm"]');
    await click('[data-testid="pref-update-cancel-progress"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Обновление отменено\. Версия не изменилась\./);
    assert.equal(await updates('u.installed'), '1.4.12'); assert.equal(await updates('u.available'), true); assert.equal(await updates('u.job'), null);
    await shot('03-update-cancelled-dark.png');
    await click('[data-testid="pref-update-install"]'); await click('[data-testid="pref-update-confirm"]'); await waitDone();
    assert.equal(await updates('u.installed'), '1.4.13');
  });

  await test('Ошибка на этапе проверки подписи сохраняет старую версию и показывает «Повторить обновление»', async () => {
    await load(); await page.eval(`(() => { MigaDesign.win1412.getState().preferences.updates.nextUpdateFailure='verify'; return true; })()`);
    await click('[data-testid="pref-updates-open"]'); await click('[data-testid="pref-update-install"]'); await click('[data-testid="pref-update-confirm"]');
    await page.waitFor(`(() => { const u=MigaDesign.win1412.getState().preferences.updates; return !!u.dialog && u.dialog.mode === 'install-error'; })()`, 5000);
    assert.match(await text('[data-testid="pref-update-install-error"]'), /Проверяем подпись/);
    assert.match(await text('[data-testid="pref-update-install-error"]'), /версия 1\.4\.12 сохранена/);
    assert.equal(await updates('u.installed'), '1.4.12'); assert.equal(await updates('u.available'), true); assert.equal(await updates('u.job'), null);
    await shot('04-update-verify-error-dark.png');
    await click('[data-testid="pref-update-install-retry"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Скачается обновление 1\.4\.13/);
    await click('[data-testid="pref-update-confirm"]'); await waitDone();
    assert.equal(await updates('u.installed'), '1.4.13'); assert.equal(await updates('u.available'), false);
  });

  await test('Обе темы × обычное/минимальное окно: прогресс и завершение обновления без overflow', async () => {
    const cases = [['dark', 984, 562, 'dark-normal'], ['light', 984, 562, 'light-normal'], ['dark', 839, 522, 'dark-min'], ['light', 839, 522, 'light-min']];
    for (const [theme, w, h, tag] of cases) {
      await load(); await setView(theme, w, h); await click('[data-testid="pref-updates-open"]'); await click('[data-testid="pref-update-install"]'); await click('[data-testid="pref-update-confirm"]');
      const g = await page.eval(`(() => { const e=document.querySelector('[data-testid="pref-update-dialog"]'), r=e.getBoundingClientRect(), f=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); return {sw:e.scrollWidth,cw:e.clientWidth,x:r.x,right:r.right,fx:f.x,fright:f.right}; })()`);
      assert.ok(g.sw <= g.cw + 1, tag + ' update dialog horizontal overflow: ' + g.sw + '/' + g.cw);
      assert.ok(g.x >= g.fx - 1 && g.right <= g.fright + 1, tag + ' update dialog outside frame');
      await shot('20-update-progress-' + tag + '.png');
      await waitDone(); await shot('21-update-done-' + tag + '.png');
    }
  });

  await test('Только локальные ресурсы, без JS-исключений', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер обновления приложения 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-update-flow-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) { /* ignore */ }
  try { browser.child.kill(); } catch (_) { /* ignore */ }
}
