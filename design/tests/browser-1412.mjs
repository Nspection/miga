// Browser checks of the 1.4.12 Windows reference slice. Run: node design/tests/browser-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
async function test(name, fn) {
  try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); }
  catch (error) { checks.push({ name, status: 'FAIL', error: error.stack || String(error) }); console.log('FAIL  ' + name + '\n' + (error.stack || error)); }
}
const js = (value) => JSON.stringify(value);
const text = (selector) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(selector)}))`);
const exists = (selector) => page.eval(`!!document.querySelector(${js(selector)})`);
const attr = (selector, name) => page.eval(`((e)=>e ? e.getAttribute(${js(name)}) : null)(document.querySelector(${js(selector)}))`);
const box = (selector) => page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) return null; const r=e.getBoundingClientRect(); const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); return {x:+(r.x-a.x).toFixed(2),y:+(r.y-a.y).toFixed(2),w:+r.width.toFixed(2),h:+r.height.toFixed(2),right:+(r.right-a.x).toFixed(2),bottom:+(r.bottom-a.y).toFixed(2)}; })()`);
const state = () => page.eval(`MigaDesign.win1412.getState()`);
async function loadScenario(id) {
  await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`);
  await sleep(25);
}
async function setField(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('field not found: '+${js(selector)}); e.value=${js(String(value))}; e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(20);
}
async function setSelect(selector, value) { return setField(selector, value); }
async function click(selector) { await page.click(selector); await sleep(25); }
async function shot(name) { await page.screenshot(path.join(outDir, name)); return name; }
function near(actual, expected, tolerance, label) {
  assert.ok(Math.abs(actual - expected) <= tolerance, `${label}: expected ${expected}±${tolerance}, got ${actual}`);
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412 && !!document.querySelector('[data-testid="app-frame"]')`, 15000);

  await test('Старт: сценарий 1.4.12-эталона открывается сразу, без 1.3-оболочки', async () => {
    const s = await state();
    assert.equal(s.scenarioId, 'ref-invitations');
    assert.equal(s.section, 'invitations');
    assert.equal(s.version, '1.4.12');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-version'), '1.4.12');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-theme'), 'dark');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-section'), 'invitations');
    assert.equal(await text('.w1412-page-title'), null);
    assert.equal(await text('.w1412-window-title'), 'MIGA');
    assert.equal(await exists('.win-app, .topbar, .win-sidebar'), false);
  });

  await test('Каркас: 984×562, title bar 30, сайдбар 170, пять пунктов и нижний блок', async () => {
    const app = await box('[data-testid="app-frame"]');
    assert.deepEqual([app.x, app.y, app.w, app.h], [0, 0, 984, 562]);
    const title = await box('.w1412-titlebar');
    assert.deepEqual([title.x, title.y, title.w, title.h], [0, 0, 984, 30]);
    const side = await box('.w1412-sidebar');
    assert.deepEqual([side.x, side.y, side.w, side.h], [0, 30, 170, 532]);
    const labels = await page.eval(`Array.from(document.querySelectorAll('.w1412-nav-item .w1412-nav-label')).map(e=>e.textContent.trim())`);
    assert.deepEqual(labels, ['Туннель', 'Серверы', 'Маршрутизация', 'Импорт / Экспорт', 'Настройки']);
    assert.equal(await attr('[data-testid="nav-servers"]', 'aria-current'), 'page');
    assert.match(await attr('[data-testid="nav-servers"]', 'class'), /is-servers.*is-active|is-active.*is-servers/);
    assert.equal(await text('[data-testid="shell-version"]'), 'Версия 1.4.12');
    assert.equal(await text('[data-testid="shell-github"]'), 'GitHub');
    assert.equal(await text('[data-testid="sidebar-apply"]'), 'Применить изменения');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sidebar-apply"]').disabled`), true);
    const style = await page.eval(`(() => { const e=document.querySelector('[data-testid="nav-servers"]'); const s=getComputedStyle(e); return { bg:s.backgroundColor, color:s.color, weight:s.fontWeight }; })()`);
    assert.equal(style.bg, 'rgb(9, 108, 187)');
    assert.equal(style.color, 'rgb(255, 255, 255)');
    assert.equal(style.weight, '700');
  });

  await test('Заголовок экрана: «Управление сервером», контекст, 5 вкладок, назад', async () => {
    assert.equal(await text('.w1412-admin-heading'), 'Управление сервером');
    assert.equal(await text('[data-testid="admin-context"]'), 'Север · SSH');
    assert.equal(await text('[data-testid="admin-back"]'), '‹ Назад');
    const tabs = await page.eval(`Array.from(document.querySelectorAll('.w1412-admin-tab')).map(e=>e.textContent.trim())`);
    assert.deepEqual(tabs, ['Приглашения', 'Сеансы', 'Проверка', 'Настройки', 'Порты']);
    assert.equal(await text('.w1412-admin-tab.is-active'), 'Приглашения');
    assert.equal(await attr('[data-testid="admin-tab-clients"]', 'aria-selected'), 'true');
    assert.equal(await attr('[data-testid="admin-tab-sessions"]', 'aria-selected'), 'false');
    assert.equal(await attr('[data-testid="admin-back"]', 'aria-label'), null);
    const h = await page.eval(`(() => { const e=document.querySelector('.w1412-admin-heading'), s=getComputedStyle(e); return {size:s.fontSize,weight:s.fontWeight}; })()`);
    assert.equal(h.size, '23px'); assert.equal(h.weight, '700');
  });

  await test('Геометрия эталона: header, кнопки, список, 4 видимые строки, лимит', async () => {
    const header = await box('.w1412-admin-header');
    const back = await box('[data-testid="admin-back"]');
    near(header.x, 194, 0, 'header.x'); near(header.y, 54, 0, 'header.y');
    near(back.x, 194, 1, 'back.x'); near(back.y, 57, 1, 'back.y'); near(back.w, 88, 1, 'back.w'); near(back.h, 38, 1, 'back.h');
    const root = await box('[data-testid="invitations-root"]');
    near(root.x, 186, 1, 'root.x'); near(root.y, 179, 1, 'root.y'); near(root.w, 782, 1, 'root.w'); near(root.h, 367, 1, 'root.h');
    const btn = await box('[data-testid="adm-client-new"]');
    near(btn.x, 186, 1, 'new.x'); near(btn.y, 179, 1, 'new.y'); near(btn.h, 36, 0, 'new.h'); near(btn.w, 159, 2, 'new.w');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('[data-testid="adm-client-new"]')).backgroundColor`), 'rgb(0, 140, 255)');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('[data-testid="adm-client-new"]')).color`), 'rgb(0, 0, 0)');
    assert.equal(await text('[data-testid="adm-client-refresh"]'), 'Обновить приглашения');
    assert.equal(await text('[data-testid="adm-clients-general-limit"]'), 'Общий лимит · 64');
    assert.equal(await text('[data-testid="adm-clients-configure"]'), 'Настроить');
    const list = await box('[data-testid="adm-clients-list"]');
    near(list.y, 227, 1, 'list.y'); near(list.bottom, 498, 1, 'list.bottom');
    const rows = await page.eval(`Array.from(document.querySelectorAll('.w1412-inv-row')).slice(0,4).map(e=>{const r=e.getBoundingClientRect(), l=document.querySelector('[data-testid="adm-clients-list"]').getBoundingClientRect(); return {top:r.top-l.top,bottom:r.bottom-l.top,h:r.height,text:e.textContent.trim()}})`);
    assert.equal(rows.length, 4);
    for (const row of rows) { near(row.h, 67, 1, 'row.h'); assert.ok(row.bottom <= rows[0].bottom + 4 * 67 + 1); }
    const tiles = await page.eval(`Array.from(document.querySelectorAll('.w1412-inv-icon')).slice(0,4).map((e,i)=>{const r=e.getBoundingClientRect(), a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); return {x:Math.round(r.x-a.x),y:Math.round(r.y-a.y),w:Math.round(r.width),h:Math.round(r.height)}})`);
    assert.deepEqual(tiles, [{x:200,y:242,w:38,h:38},{x:200,y:309,w:38,h:38},{x:200,y:376,w:38,h:38},{x:200,y:443,w:38,h:38}]);
    assert.equal(await text('[data-testid="adm-client-synthetic-id-0001-7f3a9c2b"] .w1412-inv-count'), 'Сеансов 0 / 5  ›');
    assert.equal(await text('[data-testid="adm-client-synthetic-id-0002-91c4bd7e"] .w1412-inv-count'), 'Сеансов 1 / 1  ›');
    assert.equal(await text('[data-testid="adm-client-synthetic-id-0003-ac52e18f"] .w1412-inv-count'), 'Сеансов 0 / 5  ›');
    assert.equal(await text('[data-testid="adm-client-synthetic-id-0004-5ed3a062"] .w1412-inv-count'), 'Сеансов 0 / 10  ›');
  });

  await test('Строки: синтетические имена/ID, доступная подпись, роль списка, прокрутка', async () => {
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-inv-row').length`), 8);
    assert.equal(await attr('[data-testid="adm-clients-list"]', 'role'), 'listbox');
    assert.equal(await attr('[data-testid="adm-client-synthetic-id-0001-7f3a9c2b"]', 'role'), 'option');
    assert.equal(await attr('[data-testid="adm-client-synthetic-id-0001-7f3a9c2b"]', 'aria-label'), 'Тест — подключений: 0, лимит: 5 · Пользователь');
    assert.equal(await text('[data-testid="adm-client-synthetic-id-0001-7f3a9c2b"] .w1412-inv-access'), 'VPN · ID synthetic-id-0001-7f3a9c2b');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-clients-list"]').scrollHeight > document.querySelector('[data-testid="adm-clients-list"]').clientHeight`), true);
    const scroll = await page.eval(`(() => { const l=document.querySelector('[data-testid="adm-clients-list"]'); l.scrollTop=l.scrollHeight; l.dispatchEvent(new Event('scroll',{bubbles:false})); const rows=[...document.querySelectorAll('.w1412-inv-row')]; const lr=l.getBoundingClientRect(); return {top:l.scrollTop, first:rows[0].getBoundingClientRect().bottom<lr.top, last:rows.at(-1).getBoundingClientRect().bottom<=lr.bottom+1}; })()`);
    assert.ok(scroll.top > 100); assert.equal(scroll.first, true); assert.equal(scroll.last, true);
  });

  await test('Первый снимок 1:1 сохранён (984×562)', async () => {
    await page.eval(`MigaDesign.win1412.loadScenario('ref-invitations')`);
    await shot('01-reference-window.png');
  });

  await test('Срок приглашения: третья строка срочная, первая/вторая/четвёртая — бессрочные', async () => {
    await loadScenario('ref-invitations');
    const s = await state();
    assert.equal(s.invitations.rows[2].expiresAt, 1800027000);
    assert.equal(await text('[data-testid="adm-client-synthetic-id-0003-ac52e18f"] .w1412-inv-access'), 'VPN · до 15.01.2027 18:30 · ID synthetic-id-0003-ac52e18f');
    assert.equal(await attr('[data-testid="adm-client-synthetic-id-0003-ac52e18f"]', 'aria-label'), 'Планшет — подключений: 0, лимит: 5 · Пользователь · до 15.01.2027 18:30');
    for (const [id, access] of [
      ['synthetic-id-0001-7f3a9c2b', 'VPN · ID synthetic-id-0001-7f3a9c2b'],
      ['synthetic-id-0002-91c4bd7e', 'VPN · ID synthetic-id-0002-91c4bd7e'],
      ['synthetic-id-0004-5ed3a062', 'VPN · ID synthetic-id-0004-5ed3a062']
    ]) {
      assert.equal(await text(`[data-testid="adm-client-${id}"] .w1412-inv-access`), access);
      assert.equal(access.includes(' · до '), false);
    }
    assert.equal(await exists('[data-testid="adm-client-synthetic-id-0005-23bbf77a"]'), true);
    assert.equal((await state()).invitations.rows[4].expiresAt, 0);
  });

  await test('Цвета ревью: secondary-кнопки #202020, неактивная Apply #262626, край сайдбара #1D1D1D', async () => {
    await loadScenario('ref-invitations');
    const colours = await page.eval(`(() => {
      const get = (sel) => getComputedStyle(document.querySelector(sel));
      return {
        refresh: get('[data-testid="adm-client-refresh"]').backgroundColor,
        configure: get('[data-testid="adm-clients-configure"]').backgroundColor,
        apply: get('[data-testid="sidebar-apply"]').backgroundColor,
        edge: get('.w1412-sidebar').borderRightColor,
        newBtn: get('[data-testid="adm-client-new"]').backgroundColor
      };
    })()`);
    assert.deepEqual(colours, { refresh: 'rgb(32, 32, 32)', configure: 'rgb(32, 32, 32)', apply: 'rgb(38, 38, 38)', edge: 'rgb(29, 29, 29)', newBtn: 'rgb(0, 140, 255)' });
  });

  await test('Кегль и насыщенность: счётчики 13px/400, подписи кнопок 14px/600', async () => {
    await loadScenario('ref-invitations');
    const styles = await page.eval(`(() => {
      const g = (sel) => { const s=getComputedStyle(document.querySelector(sel)); return {size:s.fontSize, weight:s.fontWeight, family:s.fontFamily}; };
      return {count:g('.w1412-inv-count'), fresh:g('[data-testid="adm-client-new"]'), refresh:g('[data-testid="adm-client-refresh"]'), config:g('[data-testid="adm-clients-configure"]'), name:g('.w1412-inv-name'), access:g('.w1412-inv-access')};
    })()`);
    assert.equal(styles.count.size, '13px'); assert.equal(styles.count.weight, '400');
    for (const key of ['fresh', 'refresh', 'config']) { assert.equal(styles[key].size, '14px'); assert.equal(styles[key].weight, '600'); }
    assert.equal(styles.name.size, '15px'); assert.equal(styles.name.weight, '600');
    assert.equal(styles.access.size, '13px'); assert.equal(styles.access.weight, '400');
    const metrics = await page.eval(`(() => {
      const e=document.querySelector('.w1412-inv-count'); const r=document.createRange(); r.selectNodeContents(e); const b=r.getBoundingClientRect();
      return {h:b.height,w:b.width};
    })()`);
    assert.ok(metrics.h >= 14 && metrics.h <= 18);
  });

  await test('Оверлей-ползунок: #9A9A9A, x=960, y=243, ширина 2, высота 135; едет при прокрутке', async () => {
    await loadScenario('ref-invitations');
    const thumb = await box('[data-testid="adm-clients-scroll-thumb"]');
    assert.deepEqual([thumb.x, thumb.y, thumb.w, thumb.h], [960, 243, 2, 135]);
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('[data-testid="adm-clients-scroll-thumb"]')).backgroundColor`), 'rgb(154, 154, 154)');
    const moved = await page.eval(`(() => { const l=document.querySelector('[data-testid="adm-clients-list"]'); l.scrollTop=l.scrollHeight; l.dispatchEvent(new Event('scroll',{bubbles:false}));const r=document.querySelector('[data-testid="adm-clients-scroll-thumb"]').getBoundingClientRect(); return r.top-document.querySelector('[data-testid="app-frame"]').getBoundingClientRect().top; })()`);
    assert.ok(moved > 243 + 50, 'thumb should move down when list is scrolled');
    await loadScenario('ref-invitations');
  });

  await test('Ползунок: зона захвата, drag вниз/вверх реальной мышью CDP, отпускание вне списка, колесо', async () => {
    await loadScenario('ref-invitations');
    await page.eval(`document.querySelector('[data-testid="app-frame"]').scrollIntoView({block:'center', inline:'center'})`);
    await sleep(50);
    const hit = await page.eval(`(() => { const t=document.querySelector('.w1412-inv-scroll-thumb').getBoundingClientRect(), a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const top=document.elementFromPoint(t.left-3,t.top+45); return {x:Math.round(t.left-3),y:Math.round(t.top+45),appLeft:a.left,appBottom:a.bottom,appTop:a.top,hit:top ? top.className : ''}; })()`);
    assert.match(hit.hit, /w1412-inv-scroll-thumb/);
    const send = (params) => page.send('Input.dispatchMouseEvent', params);
    await send({ type: 'mouseMoved', x: hit.x, y: hit.y });
    await send({ type: 'mousePressed', x: hit.x, y: hit.y, button: 'left', buttons: 1, clickCount: 1 });
    await send({ type: 'mouseMoved', x: hit.x, y: hit.y + 70, button: 'left', buttons: 1 });
    await send({ type: 'mouseMoved', x: Math.round(hit.appLeft + 300), y: Math.round(hit.appBottom - 70), button: 'left', buttons: 1 });
    await send({ type: 'mouseReleased', x: Math.round(hit.appLeft + 300), y: Math.round(hit.appBottom - 70), button: 'left', buttons: 0, clickCount: 1 });
    await sleep(60);
    const down = await page.eval(`(() => { const l=document.querySelector('[data-testid="adm-clients-list"]'), t=document.querySelector('.w1412-inv-scroll-thumb').getBoundingClientRect(); return {scroll:l.scrollTop, y:t.top-document.querySelector('[data-testid="app-frame"]').getBoundingClientRect().top, editor:MigaDesign.win1412.getState().invitations.editor, section:MigaDesign.win1412.getState().section}; })()`);
    assert.ok(down.scroll > 0, 'drag down must scroll the list');
    assert.ok(down.y > 243, 'thumb must move down');
    assert.equal(down.editor, null, 'dragging the scrollbar must not open a row');
    assert.equal(down.section, 'invitations');

    const up = await page.eval(`(() => { const t=document.querySelector('.w1412-inv-scroll-thumb').getBoundingClientRect(), a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); return {x:Math.round(t.left-3),y:Math.round(t.top+55),appLeft:a.left,appTop:a.top}; })()`);
    await send({ type: 'mouseMoved', x: up.x, y: up.y });
    await send({ type: 'mousePressed', x: up.x, y: up.y, button: 'left', buttons: 1, clickCount: 1 });
    await send({ type: 'mouseMoved', x: up.x, y: up.y - 230, button: 'left', buttons: 1 });
    await send({ type: 'mouseReleased', x: Math.round(up.appLeft + 180), y: Math.round(up.appTop + 80), button: 'left', buttons: 0, clickCount: 1 });
    await sleep(60);
    const back = await page.eval(`(() => { const l=document.querySelector('[data-testid="adm-clients-list"]'), t=document.querySelector('.w1412-inv-scroll-thumb').getBoundingClientRect(); return {scroll:l.scrollTop, y:Math.round(t.top-document.querySelector('[data-testid="app-frame"]').getBoundingClientRect().top), editor:MigaDesign.win1412.getState().invitations.editor, section:MigaDesign.win1412.getState().section}; })()`);
    assert.ok(back.scroll < down.scroll, 'drag up must scroll back');
    assert.equal(back.y, 243); assert.equal(back.editor, null); assert.equal(back.section, 'invitations');

    await loadScenario('ref-invitations');
    await page.eval(`document.querySelector('[data-testid="app-frame"]').scrollIntoView({block:'center', inline:'center'})`);
    await sleep(40);
    const wh = await page.eval(`(() => { const t=document.querySelector('.w1412-inv-scroll-thumb').getBoundingClientRect(); const top=document.elementFromPoint(t.left-3,t.top+45); return {x:Math.round(t.left-3),y:Math.round(t.top+45),hit:top?top.className:''}; })()`);
    assert.match(wh.hit, /w1412-inv-scroll-thumb/);
    await send({ type: 'mouseWheel', x: wh.x, y: wh.y, deltaX: 0, deltaY: 120 });
    await sleep(80);
    const wheel = await page.eval(`(() => ({scroll:document.querySelector('[data-testid="adm-clients-list"]').scrollTop, editor:MigaDesign.win1412.getState().invitations.editor, section:MigaDesign.win1412.getState().section}))()`);
    assert.ok(wheel.scroll > 0, 'wheel over the scrollbar hit area must scroll');
    assert.equal(wheel.editor, null); assert.equal(wheel.section, 'invitations');
    await loadScenario('ref-invitations');
  });

  await test('Клик «Туннель» из эталона открывает переработанный Туннель 1.4.12', async () => {
    await click('[data-testid="nav-tunnel"]');
    let s = await state();
    assert.equal(s.section, 'tunnel');
    assert.equal(await attr('[data-testid="nav-tunnel"]', 'aria-current'), 'page');
    assert.equal(await attr('[data-testid="nav-servers"]', 'aria-current'), null);
    assert.equal(await text('.w1412-page-title'), 'Туннель');
    assert.equal(await text('[data-testid="service-status"]'), 'Служба MigaClient работает');
    assert.equal(await exists('[data-testid="tunnel-circle"]'), true);
    assert.equal(await exists('[data-testid="tunnel-profile-card"]'), true);
    assert.equal(await exists('[data-testid="tunnel-split"]'), true);
    assert.equal(await exists('.win-lists-row, [data-testid="win-lists-row"]'), false);
    assert.equal(await text('[data-testid="shell-version"]'), 'Версия 1.4.12');
  });

  await test('Полный маршрут: Туннель → Серверы → Администрирование → Управление сервером → Приглашения', async () => {
    await loadScenario('tunnel-dark');
    await click('[data-testid="nav-servers"]');
    assert.equal((await state()).section, 'servers');
    assert.equal(await text('[data-testid="servers-screen"] .w1412-page-title'), 'Серверы');
    assert.equal(await text('[data-testid="servers-tab-vpn"]'), 'Мои серверы');
    await click('[data-testid="servers-tab-admin"]');
    assert.equal(await text('[data-testid="servers-tab-admin"]'), 'Администрирование');
    assert.equal(await attr('[data-testid="servers-tab-admin"]', 'aria-selected'), 'true');
    assert.equal((await state()).adminView, 'list');
    assert.equal(await exists('[data-testid="servers-back-to-my-servers"]'), true);
    assert.equal(await exists('[data-testid="admin-row-vps-north"]'), true);
    await shot('05-servers-admin-list.png');
    await click('[data-testid="admin-row-vps-north"] .w1412-sv-admin-open');
    assert.equal(await exists('[data-testid="admin-card"]'), true);
    assert.equal(await exists('[data-testid="servers-tab-admin"]'), false); // ServersHeading/ServerTabs hidden while Details is visible
    assert.match(await text('[data-testid="open-server-management"]'), /Управление сервером/);
    await click('[data-testid="open-server-management"]');
    assert.equal((await state()).section, 'invitations');
    assert.equal(await text('.w1412-admin-heading'), 'Управление сервером');
    assert.equal(await text('.w1412-admin-tab.is-active'), 'Приглашения');
    assert.equal(await attr('[data-testid="nav-servers"]', 'aria-current'), 'page');
    await click('[data-testid="admin-back"]');
    assert.equal((await state()).section, 'servers');
    assert.equal(await exists('[data-testid="admin-card"]'), true);
    assert.equal(await exists('[data-testid="servers-tab-admin"]'), false);
    await click('[data-testid="admin-card-back"]');
    assert.equal((await state()).adminView, 'list');
    assert.equal(await attr('[data-testid="servers-tab-admin"]', 'aria-selected'), 'true');
    await click('[data-testid="servers-back-to-my-servers"]');
    assert.equal((await state()).serversTab, 'vpn');
    assert.equal(await attr('[data-testid="servers-tab-admin"]', 'aria-selected'), 'false');
    assert.equal(await attr('[data-testid="servers-tab-vpn"]', 'aria-selected'), 'true');
    await click('[data-testid="nav-tunnel"]');
    assert.equal((await state()).section, 'tunnel');
    assert.equal(await exists('[data-testid="tunnel-screen"]'), true);
  });

  await test('Обратный маршрут из приглашений: Назад и Туннель работают через кнопки', async () => {
    await loadScenario('ref-invitations');
    await click('[data-testid="admin-back"]');
    assert.equal((await state()).section, 'servers');
    assert.equal(await exists('[data-testid="admin-card"]'), true);
    await click('[data-testid="nav-tunnel"]');
    assert.equal((await state()).section, 'tunnel');
    assert.equal(await exists('[data-testid="tunnel-screen"]'), true);
    assert.equal(await attr('[data-testid="nav-tunnel"]', 'aria-current'), 'page');
  });

  await test('Вкладки «Приглашения/Сеансы/…» переключаются, возврат на «Приглашения» работает', async () => {
    await loadScenario('ref-invitations');
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal((await state()).adminSection, 'sessions');
    assert.equal(await attr('[data-testid="admin-tab-sessions"]', 'aria-selected'), 'true');
    assert.match(await text('[data-testid="sv-sessions-heading"]'), /Сеансы/);
    await click('[data-testid="admin-tab-clients"]');
    assert.equal((await state()).adminSection, 'clients');
    assert.equal(await attr('[data-testid="admin-tab-clients"]', 'aria-selected'), 'true');
    assert.equal(await exists('[data-testid="invitations-root"]'), true);
    await click('[data-testid="admin-tab-ports"]');
    assert.equal(await exists('[data-testid="admin-section-ports"]'), true);
    assert.match(await text('[data-testid="sv-ports-current"]'), /Действующий диапазон/);
    await click('[data-testid="admin-tab-clients"]');
  });

  await test('Настроить: реальный клик раскрывает поле, сохранение 128 обновляет «Общий лимит»', async () => {
    await loadScenario('ref-invitations');
    assert.equal(await exists('[data-testid="adm-clients-settings-controls"]'), false);
    await click('[data-testid="adm-clients-configure"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.ui.settingsOpen`), true);
    assert.equal(await exists('[data-testid="adm-clients-settings-controls"]'), true);
    assert.equal(await text('[data-testid="adm-clients-configure"]'), 'Свернуть');
    await setField('[data-testid="adm-max-sessions"]', '128');
    await click('[data-testid="adm-clients-save-limit"]');
    assert.equal(await text('[data-testid="adm-clients-general-limit"]'), 'Общий лимит · 128');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].settings.maxSessions`), 128);
    assert.equal(await exists('[data-testid="adm-clients-settings-controls"]'), false);
    assert.equal(await text('[data-testid="adm-clients-configure"]'), 'Настроить');
  });

  await test('Настроить: клавиатурная активация Enter и закрытие по Escape границы среза', async () => {
    await loadScenario('ref-invitations');
    await page.eval(`document.querySelector('[data-testid="adm-clients-configure"]').focus()`);
    await page.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, nativeVirtualKeyCode: 13 });
    await page.send('Input.dispatchKeyEvent', { type: 'char', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, nativeVirtualKeyCode: 13, text: '\r', unmodifiedText: '\r' });
    await page.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, nativeVirtualKeyCode: 13 });
    await sleep(40);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.ui.settingsOpen`), true);
    await page.key('Escape', 'Escape');
    await sleep(30);
    assert.equal((await state()).section, 'servers'); // Escape — то же «Назад», что и в ServerClientsWindow/AddSectionNavigation.
    await loadScenario('ref-invitations');
    await click('[data-testid="shell-github"]');
    assert.equal(await exists('[data-testid="boundary-dialog"]'), true);
    await page.key('Escape', 'Escape');
    await sleep(25);
    assert.equal(await exists('[data-testid="boundary-dialog"]'), false);
  });

  await test('Новое приглашение: пустое имя отклоняется, затем синтетическая выдача добавляет строку', async () => {
    await loadScenario('ref-invitations');
    await click('[data-testid="adm-client-new"]');
    assert.equal(await text('.w1412-editor-title'), 'Новое приглашение');
    assert.equal(await exists('[data-testid="adm-client-name"]'), true);
    await click('[data-testid="adm-client-save"]');
    assert.equal(await text('[data-testid="adm-editor-error"]'), 'Укажите имя устройства или получателя.');
    assert.equal(await exists('[data-testid="adm-client-editor"]'), true);
    await setField('[data-testid="adm-client-name"]', 'Проверочный ключ');
    await setField('[data-testid="adm-client-limit"]', '3');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
    const added = await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.clients.find(c=>c.name==='Проверочный ключ')`);
    assert.ok(added); assert.equal(added.limit, 3); assert.equal(added.sessions, 0);
    assert.equal(await text(`[data-testid="adm-client-${added.id}"] .w1412-inv-name`), 'Проверочный ключ');
    assert.equal(await text(`[data-testid="adm-client-${added.id}"] .w1412-inv-count`), 'Сеансов 0 / 3  ›');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.clients.length`), 9);
  });

  await test('Редактор приглашения: «К приглашениям» возвращает список без изменений', async () => {
    await loadScenario('ref-invitations');
    await click('[data-testid="adm-client-new"]');
    await click('[data-testid="adm-client-back"]');
    assert.equal(await exists('[data-testid="inv-root"], [data-testid="invitations-root"]'), true);
    assert.equal(await exists('[data-testid="adm-client-new"]'), true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.clients.length`), 8);
  });

  await test('Обновить приглашения: клик даёт синтетическую ревизию и подпись времени', async () => {
    await loadScenario('ref-invitations');
    await click('[data-testid="adm-client-refresh"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.ui.lastRefresh`), 'только что');
    assert.match(await text('[data-testid="adm-clients-refresh-note"]'), /^Обновлено /);
  });

  await test('Туннель 1.4.12: тёмная и светлая темы, тема заголовка/сайдбара меняется', async () => {
    await loadScenario('tunnel-dark');
    await shot('03-tunnel-dark.png');
    const darkBg = await page.eval(`getComputedStyle(document.querySelector('.w1412-window')).backgroundColor`);
    await loadScenario('tunnel-light');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-theme'), 'light');
    await shot('04-tunnel-light.png');
    const lightBg = await page.eval(`getComputedStyle(document.querySelector('.w1412-window')).backgroundColor`);
    assert.notEqual(darkBg, lightBg);
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-window')).backgroundColor`), 'rgb(243, 243, 243)');
  });

  await test('Черновик Туннеля: заголовок «MIGA (изменено)», активная кнопка применения; после клика снова MIGA', async () => {
    await loadScenario('tunnel-draft-dark');
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sidebar-apply"]').disabled`), false);
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    await shot('10-tunnel-draft.png');
    await click('[data-testid="sidebar-apply"]');
    assert.equal((await state()).tunnel.applyingConfiguration, true);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.applyingConfiguration === false && MigaDesign.win1412.getState().tunnel.saved.routingMode === 'full'`, 3000);
    await sleep(50);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sidebar-apply"]').disabled`), true);
    assert.equal(await exists('[data-testid="sidebar-pending"]'), false);
  });

  await test('Тема переключается через «Настройки» макета (реальный change select)', async () => {
    await loadScenario('tunnel-dark');
    await click('[data-testid="nav-preferences"]');
    assert.equal(await text('[data-testid="preferences-screen"] .w1412-page-title'), 'Настройки');
    await setSelect('[data-testid="settings-theme"]', 'light');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-theme'), 'light');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-window')).backgroundColor`), 'rgb(243, 243, 243)');
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await exists('[data-testid="tunnel-screen"]'), true);
  });

  await test('OpenInTunnel 1.4.12: сообщение видно только для не-основного профиля и сбрасывается при уходе', async () => {
    await loadScenario('tunnel-opened-dark');
    assert.equal(await exists('[data-testid="tunnel-opened"]'), true);
    assert.match(await text('[data-testid="tunnel-opened"]'), /^Открыто подключение: /);
    const s = await state();
    assert.ok(s.tunnel.openedProfileKey);
    await setSelect('[data-testid="harness-opened-profile"]', '');
    assert.equal(await exists('[data-testid="tunnel-opened"]'), false);
    const profile = await page.eval(`Array.from(document.querySelectorAll('[data-testid="harness-opened-profile"] option')).map(o => o.value).filter(Boolean).at(-1) || ''`);
    await setSelect('[data-testid="harness-opened-profile"]', profile);
    assert.equal(await exists('[data-testid="tunnel-opened"]'), true);
    await click('[data-testid="nav-servers"]');
    assert.equal((await state()).tunnel.openedProfileKey, null);
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await exists('[data-testid="tunnel-opened"]'), false);
  });

  await test('Переключатель сценария и Android-вкладка: локальный iframe android/index.html без обрезки', async () => {
    await setSelect('#scenarioSelect', 'servers-dark');
    assert.equal((await state()).section, 'servers');
    assert.equal(await text('[data-testid="servers-screen"] .w1412-page-title'), 'Серверы');
    await shot('06-servers-vpn-dark.png');
    await click('[data-testid="platform-android"]');
    assert.equal(await exists('[data-testid="android-embedded"]'), true);
    assert.equal(await exists('[data-testid="android-frame"]'), true);
    const frame = await page.eval(`(() => { const f=document.querySelector('[data-testid="android-frame"]'); const r=f.getBoundingClientRect(); return {src:f.getAttribute('src'),w:r.width,h:r.height}; })()`);
    assert.equal(frame.src, 'android/index.html'); assert.equal(Math.round(frame.w), 1100); assert.equal(Math.round(frame.h), 900);
    const frameTree = await page.send('Page.getFrameTree');
    assert.match(JSON.stringify(frameTree), /android\/index\.html/);
    assert.equal(await page.eval(`document.body.innerText.includes('НА ПЕРЕСВЕРКУ')`), false);
    assert.equal(await text('[data-testid="platform-android"]'), 'Android 1.4.12 · 43');
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]') === null || document.querySelector('[data-testid="app-frame"]').offsetParent === null`), true);
    await click('[data-testid="platform-windows"]');
    assert.equal(await exists('[data-testid="app-frame"]'), true);
    await setSelect('#scenarioSelect', 'ref-invitations');
  });

  await test('Скролл списка сохраняется при локальных действиях; снимок прокрученного списка', async () => {
    await loadScenario('ref-invitations');
    await page.eval(`(() => { const l=document.querySelector('[data-testid="adm-clients-list"]'); l.scrollTop=120; l.dispatchEvent(new Event('scroll')); })()`);
    await sleep(20);
    const before = await page.eval(`document.querySelector('[data-testid="adm-clients-list"]').scrollTop`);
    assert.ok(before > 50);
    await click('[data-testid="adm-clients-configure"]');
    const after = await page.eval(`document.querySelector('[data-testid="adm-clients-list"]').scrollTop`);
    assert.equal(after, before);
    await shot('07-invitations-settings-open.png');
    await click('[data-testid="adm-clients-configure"]');
    await page.eval(`(() => { const l=document.querySelector('[data-testid="adm-clients-list"]'); l.scrollTop=240; l.dispatchEvent(new Event('scroll')); })()`);
    await sleep(20);
    await shot('08-invitations-scrolled.png');
  });

  await test('Светлая тема эталонного экрана сохраняет структуру и контраст токенов', async () => {
    await loadScenario('invitations-light');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-theme'), 'light');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-sidebar')).backgroundColor`), 'rgb(234, 234, 234)');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('[data-testid="adm-client-new"]')).backgroundColor`), 'rgb(22, 116, 197)');
    assert.equal(await text('[data-testid="admin-context"]'), 'Север · SSH');
    await shot('09-invitations-light.png');
  });

  await test('1920×1080 кадр: окно ровно в (522,368), 984×562; фон — сплошной цвет, не снимок', async () => {
    await loadScenario('ref-invitations');
    await page.eval(`MigaDesign.win1412.setReferenceStage(true)`);
    await page.send('Emulation.setDeviceMetricsOverride', { width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false });
    await sleep(80);
    const stage = await page.eval(`(() => { const r=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const b=getComputedStyle(document.body); return {x:r.x,y:r.y,w:r.width,h:r.height,bg:b.backgroundColor,imgs:Array.from(document.images).map(i=>i.getAttribute('src')).filter(Boolean)}; })()`);
    assert.deepEqual([stage.x, stage.y, stage.w, stage.h], [522, 368, 984, 562]);
    assert.equal(stage.bg, 'rgb(5, 5, 5)');
    assert.ok(stage.imgs.every((source) => !/codex-clipboard|AppData|Temp/i.test(source)));
    const capture = await page.send('Page.captureScreenshot', { format: 'png', fromSurface: true, captureBeyondViewport: true, clip: { x: 0, y: 0, width: 1920, height: 1080, scale: 1 } });
    fs.writeFileSync(path.join(outDir, '02-reference-stage-1920x1080.png'), Buffer.from(capture.data, 'base64'));
    await page.eval(`MigaDesign.win1412.setReferenceStage(false)`);
    await page.send('Emulation.setDeviceMetricsOverride', { width: 1700, height: 1400, deviceScaleFactor: 1, mobile: false });
    await sleep(60);
  });

  await test('Сеть не используется; JS-ошибок нет; ссылки только file:', async () => {
    assert.deepEqual(page.errors, []);
    assert.ok(page.requestUrls.length > 0);
    assert.ok(page.requestUrls.every((url) => /^(file:|data:|about:)/.test(url)), page.requestUrls.filter((url) => !/^(file:|data:|about:)/.test(url)).join(', '));
  });
} finally {
  const passed = checks.filter((c) => c.status === 'PASS').length;
  const report = { generatedAt: new Date().toISOString(), version: '1.4.12', commit: '123449bf484955bc2822dc11f1d0885632a1b7a5', file: 'browser-1412.mjs', passed, total: checks.length, checks, networkRequestUrls: page.requestUrls, jsErrors: page.errors };
  fs.writeFileSync(path.join(outDir, 'browser-report.json'), JSON.stringify(report, null, 2));
  console.log(`\nИтого браузер 1.4.12: ${passed}/${checks.length} PASS`);
  await page.close();
  browser.child.kill();
  if (passed !== checks.length) process.exitCode = 1;
}
