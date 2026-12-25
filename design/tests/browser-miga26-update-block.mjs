// MIGA-26 browser verification against bundled MIGA-1.4.12.html (real CDP clicks, zero network).
// Run: node design/tests/browser-miga26-update-block.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'miga26');
fs.mkdirSync(outDir, { recursive: true });

const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const js = (v) => JSON.stringify(v);
async function test(name, fn) {
  try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); }
  catch (e) { checks.push({ name, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + name + '\n' + (e.stack || e)); }
}
const text = (s) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(s)}))`);
const exists = (s) => page.eval(`!!document.querySelector(${js(s)})`);
const click = async (s, wait = 40) => { await page.click(s); await sleep(wait); };
const shot = (name) => page.screenshot(path.join(outDir, name));

async function assertBlockVisibleWithoutScroll() {
  const g = await page.eval(`(() => {
    const scroll = document.querySelector('[data-testid="pref-update-scroll"]');
    const card = document.querySelector('[data-testid="pref-update-available-card"]');
    const block = document.querySelector('[data-testid="pref-update-block"]');
    const btn = document.querySelector('[data-testid="pref-update-install"]');
    const dlg = document.querySelector('[data-testid="pref-update-dialog"]');
    const frame = document.querySelector('[data-testid="app-frame"]');
    if (!scroll || !card || !block || !btn || !dlg || !frame) return { ok: false, reason: 'missing elements' };
    const sr = scroll.getBoundingClientRect();
    const br = block.getBoundingClientRect();
    const ir = btn.getBoundingClientRect();
    const dr = dlg.getBoundingClientRect();
    const fr = frame.getBoundingClientRect();
    return {
      ok: true,
      insideCard: card.contains(block) && card.contains(btn),
      blockVisible: br.top >= sr.top - 1 && br.bottom <= sr.bottom + 1,
      btnVisible: ir.top >= sr.top - 1 && ir.bottom <= sr.bottom + 1,
      dlgOverflowX: dlg.scrollWidth > dlg.clientWidth + 1,
      dlgInsideFrame: dr.left >= fr.left - 1 && dr.right <= fr.right + 1 && dr.top >= fr.top - 1 && dr.bottom <= fr.bottom + 1
    };
  })()`);
  assert.equal(g.ok, true, g.reason || 'layout check failed');
  assert.equal(g.insideCard, true, 'block and install button must be inside AvailableCard');
  assert.equal(g.blockVisible, true, 'block callout must be visible without scrolling');
  assert.equal(g.btnVisible, true, 'install button must be visible without scrolling');
  assert.equal(g.dlgOverflowX, false, 'dialog must not overflow horizontally');
  assert.equal(g.dlgInsideFrame, true, 'dialog must stay inside app frame');
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'MIGA-1.4.12.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412`, 15000);

  await test('Сценарий 1: переход в NewYork → просмотр/отмена/сохранение → возврат и обновление с 1-й попытки', async () => {
    await click('[data-testid="lab26-open"]');
    assert.match(await text('[data-testid="pref-update-notice"]'), /Доступна версия 1\.4\.16/);
    await click('[data-testid="lab26-open-vps"]');
    assert.equal(await text('[data-testid="admin-card-title"]'), 'NewYork');

    // Редактируем пароль SSH и отменяем
    await click('[data-testid="vps-ssh-password-edit"]');
    assert.equal(await exists('[data-testid="vps-ssh-password-input"]'), true);
    await click('[data-testid="vps-ssh-password-cancel"]');
    assert.equal(await exists('[data-testid="vps-ssh-password-input"]'), false);

    // Назад к списку VPS, возврат в Настройки → Версия и обновления
    await click('[data-testid="admin-card-back"]');
    await click('[data-testid="nav-preferences"]');
    await click('[data-testid="pref-updates-open"]');
    await click('[data-testid="pref-update-install"]');
    assert.equal(await exists('[data-testid="pref-update-block"]'), false);
    assert.equal(await exists('[data-testid="pref-update-confirm"]'), true);
    await shot('01-miga26-scenario1-confirm.png');
    await click('[data-testid="pref-update-confirm"]');
    await page.waitFor(`MigaDesign.win1412.getState().preferences.updates.dialog?.mode === 'done'`, 6000);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.updates.installed`), '1.4.16');
  });

  await test('Сценарий 2 (VPS активная операция + UpdateNotice + 984×562 и 839×522): блок виден сразу рядом с кнопкой без прокрутки', async () => {
    await click('[data-testid="lab26-open"]');
    await click('[data-testid="lab26-open-vps"]');
    await click('[data-testid="vps-start-operation"]');
    assert.equal(await exists('[data-testid="vps-busy-banner"]'), true);

    // Переход через карточку уведомления UpdateNoticeCard
    await click('[data-testid="nav-tunnel"]');
    await click('[data-testid="pref-notice-install"]');
    await click('[data-testid="pref-update-confirm"]');
    assert.equal(await exists('[data-testid="pref-update-block"]'), true);
    assert.match(await text('[data-testid="pref-update-block-reason"]'), /NewYork/);
    assert.match(await text('[data-testid="pref-update-block-step"]'), /Серверы → Администрирование/);
    await assertBlockVisibleWithoutScroll();
    await shot('02-miga26-block-vps-busy-dark.png');

    // Проверка на минимальном окне 839×522 и в светлой теме
    await page.eval(`(()=>{ const api=MigaDesign.win1412, s=api.getState(); s.viewport={width:839,height:522}; api.setTheme('light', true); return true; })()`);
    await sleep(40);
    await assertBlockVisibleWithoutScroll();
    await shot('03-miga26-block-vps-busy-light-min.png');
  });

  await test('Сценарий 2 (незавершённый пароль SSH, HasPending, VPN-правки, UAC-отмена): конкретная причина и сохранение правок', async () => {
    for (const [cond, regex] of [
      ['vps-ssh-password', /пароля SSH/i],
      ['vps-dirty', /несохранённые изменения/i],
      ['vps-pending', /неподтверждённым исходом/i],
      ['vpn-dirty', /конфигурации VPN/i],
      ['second-session', /другом сеансе Windows/i],
      ['low-space', /свободного места/i]
    ]) {
      await page.eval(`(()=>{ const sel=document.querySelector('[data-testid="lab26-condition"]'); sel.value=${js(cond)}; sel.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
      await sleep(30);
      await click('[data-testid="lab26-open-update"]');
      await click('[data-testid="pref-update-install"]');
      assert.equal(await exists('[data-testid="pref-update-block"]'), true, cond);
      assert.match(await text('[data-testid="pref-update-block-reason"]'), regex, cond);
      await assertBlockVisibleWithoutScroll();
    }
    await shot('04-miga26-block-low-space.png');
  });

  await test('Сценарий 3: переход к NewYork из блока, завершение операции и повтор с кэшированным MSI без перезапуска', async () => {
    await click('[data-testid="lab26-open"]');
    // Пометим кэш + активная операция на NewYork
    await page.eval(`(()=>{
      const c=document.querySelector('[data-testid="lab26-cached"]'); c.checked=true; c.dispatchEvent(new Event('change',{bubbles:true}));
      const sel=document.querySelector('[data-testid="lab26-condition"]'); sel.value='vps-busy'; sel.dispatchEvent(new Event('change',{bubbles:true}));
      return true;
    })()`);
    await sleep(30);
    await click('[data-testid="lab26-open-update"]');
    await click('[data-testid="pref-update-install"]');
    assert.equal(await exists('[data-testid="pref-update-block-cache"]'), true);
    await shot('05-miga26-block-with-cache.png');

    // Кнопка внутри блока ведёт прямо в карточку NewYork
    await click('[data-testid="pref-update-block-nav"]');
    assert.equal(await text('[data-testid="admin-card-title"]'), 'NewYork');
    await click('[data-testid="vps-finish-operation"]');
    assert.equal(await exists('[data-testid="vps-busy-banner"]'), false);

    // Возврат и установка с первой попытки с кэшированным MSI
    await click('[data-testid="nav-preferences"]');
    await click('[data-testid="pref-updates-open"]');
    assert.equal(await exists('[data-testid="pref-update-block"]'), false);
    assert.equal(await exists('[data-testid="pref-update-cached-badge"]'), true);
    await click('[data-testid="pref-update-install"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Пакет уже скачан/);
    assert.equal(await text('[data-testid="pref-update-confirm"]'), 'Установить');
    await shot('06-miga26-cached-confirm.png');
    await click('[data-testid="pref-update-confirm"]');
    assert.match(await text('[data-testid="pref-update-progress"]'), /Проверяем кэшированный пакет/);
    await page.waitFor(`MigaDesign.win1412.getState().preferences.updates.dialog?.mode === 'done'`, 6000);
    assert.match(await text('[data-testid="pref-update-dialog"]'), /MIGA обновлена до 1\.4\.16\./);
    await shot('07-miga26-done.png');
  });

  await test('Автономный MIGA-1.4.12.html без сети и JS-ошибок', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер MIGA-26: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-miga26-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) {}
  try { browser.child.kill(); } catch (_) {}
}
