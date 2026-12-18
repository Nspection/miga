// Smoke-loads every Windows 1.4.12 scenario in a real browser and checks for uncaught errors.
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';
const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const b = await launchBrowser(); const p = b.page;
try {
  await p.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await p.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412`, 15000);
  const ids = await p.eval(`MigaDesign.win1412.getScenarios().map(s=>s.id)`);
  let checked = 0;
  for (const id of ids) {
    const r = await p.eval(`(()=>{ try { MigaDesign.win1412.loadScenario(${JSON.stringify(id)}); const f = document.querySelector('[data-testid="app-frame"]');
      if (!f) return 'no app frame';
      const stub = f.querySelector('.w1412-stub-page,[data-action="1412-boundary"]');
      if (stub) return 'unfinished screen: ' + stub.textContent.trim().slice(0,100);
      return 'ok'; } catch (e) { return String(e.stack || e); } })()`);
    assert.equal(r, 'ok', id + ': ' + r);
    if (p.errors.length) assert.fail(id + ': browser errors: ' + p.errors.join(' | '));
    checked++;
  }
  assert.deepEqual(p.requestUrls.filter(url=>/^https?:/.test(url)),[]);
  console.log(`PASS  Все сценарии 1.4.12 загружаются без JS-ошибок: ${checked}/${ids.length}`);
  } finally {
    try { await Promise.race([p.close(), new Promise((resolve) => setTimeout(resolve, 800))]); } catch (_) { /* browser can exit before replying */ }
    try { b.child.kill(); } catch (_) { /* already closed */ }
  }
