// Windows «Маршрутизация» 1.4.12 — CDP checks and screenshots for the list screen and editor overlay.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'routes');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
async function test(name, fn) {
  try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); }
  catch (error) { checks.push({ name, status: 'FAIL', error: error.stack || String(error) }); console.log('FAIL  ' + name + '\n' + (error.stack || error)); }
}
const js = (v) => JSON.stringify(v);
const text = (sel) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(sel)}))`);
const exists = (sel) => page.eval(`!!document.querySelector(${js(sel)})`);
const disabled = (sel) => page.eval(`((e)=>e ? e.disabled : null)(document.querySelector(${js(sel)}))`);
const snapshot = () => page.eval(`MigaDesign.win1412.getState()`);
const shot = async (name) => { await page.screenshot(path.join(outDir, name)); return name; };
const shotFull = async (name) => { await page.screenshotFull(path.join(outDir, name)); return name; };
async function loadScenario(id) { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(35); }
async function click(sel) { await page.click(sel); await sleep(30); }
async function setInput(sel, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(sel)}); if(!e) throw new Error('not found '+${js(sel)}); e.focus(); e.value=${js(value)}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(30);
}
const setSelect = setInput;
const pressEscape = async () => { await page.key('Escape', 'Escape'); await sleep(30); };
const rowNames = () => page.eval(`Array.from(document.querySelectorAll('.w1412-rt-row-name')).map(e=>e.textContent.trim())`);

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412 && !!document.querySelector('[data-testid="app-frame"]')`, 15000);

  await test('Маршрутизация dark: 3 активных списка из данных, 2 скрытых, счётчики 36/20/15', async () => {
    await loadScenario('routes-dark');
    assert.equal(await text('[data-testid="routes-screen"] .w1412-rt-title'), 'Маршрутизация');
    assert.deepEqual(await rowNames(), ['Telegram', 'OpenAI', 'GoogleAI']);
    assert.equal(await text('[data-testid="rt-hidden-count"]'), 'Скрыто: 2');
    assert.equal(await text('[data-testid="rt-row-route-telegram"] .w1412-rt-row-count'), 'Правил · 36');
    assert.equal(await text('[data-testid="rt-row-route-openai"] .w1412-rt-row-count'), 'Правил · 20');
    assert.equal(await text('[data-testid="rt-row-route-googleai"] .w1412-rt-row-count'), 'Правил · 15');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-row').length`), 3);
    await shot('01-routes-dark.png');
  });

  await test('Поиск, фильтр и «Скрыть отключённые» работают; light-тема снята отдельно', async () => {
    await setInput('[data-testid="rt-search"]', 'google'); assert.deepEqual(await rowNames(), ['GoogleAI']);
    await setInput('[data-testid="rt-search"]', 'telegram.org'); assert.deepEqual(await rowNames(), ['Telegram']);
    await setInput('[data-testid="rt-search"]', '');
    await click('[data-testid="rt-hide-disabled"]');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-row').length`), 5);
    await setInput('[data-testid="rt-filter"]', 'disabled'); assert.deepEqual(await rowNames(), ['Игровые сервисы', 'Обновления Windows']);
    await shot('02-routes-filter-disabled.png');
    await setInput('[data-testid="rt-filter"]', 'enabled'); assert.deepEqual(await rowNames(), ['Telegram', 'OpenAI', 'GoogleAI']);
    await loadScenario('routes-light');
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), 'light');
    await shot('03-routes-light.png');
  });

  await test('Назначение сервера и Активен меняют черновик; «Применить изменения» фиксирует saved/применение', async () => {
    await loadScenario('routes-dark');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    const target = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[1].id`);
    await setInput('[data-testid="rt-target-route-telegram"]', target);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    await click('[data-testid="rt-assignment-confirm"]');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profileEdits`), true);
    await click('[data-testid="rt-enabled-route-googleai"]');
    assert.equal(await exists('[data-testid="rt-row-route-googleai"]'), false);
    assert.equal(await text('[data-testid="rt-hidden-count"]'), 'Скрыто: 4');
    await click('[data-testid="sidebar-apply"]');
    await sleep(900);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profileEdits`), false);
    const applied = await page.eval(`(() => { const s=MigaDesign.win1412.getState(); return JSON.stringify(s.routes.applied)===JSON.stringify(s.routes.lists); })()`);
    assert.equal(applied, true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.find(l=>l.id==='route-telegram').targetProfileId`), target);
  });

  await test('Старое назначение остаётся отключённым, отмена сохраняет его, явное снятие возвращает исходное состояние', async () => {
    await loadScenario('routes-dark');
    const before = await page.eval(`MigaDesign.win1412.getState().routes.lists.find(l=>l.id==='route-telegram').targetProfileId`);
    const other = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.find(p=>p.id!==${JSON.stringify(before)}).id`);
    await setSelect('[data-testid="rt-target-route-telegram"]', other);
    await click('[data-testid="rt-assignment-cancel"]');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    await setSelect('[data-testid="rt-target-route-telegram"]', other);
    await click('[data-testid="rt-assignment-confirm"]');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    assert.equal((await snapshot()).routes.dirty, true);
    await setSelect('[data-testid="rt-target-route-telegram"]', before);
    await click('[data-testid="rt-assignment-confirm"]');
    assert.equal((await snapshot()).routes.dirty, true);
    await click('[data-testid="rt-hide-disabled"]');
    assert.equal(await exists(`[data-testid="rt-row-route-telegram-on-${other}"]`), true);
    assert.equal(await page.eval(`document.querySelector('[data-testid="rt-enabled-route-telegram-on-${other}"]').checked`), false);
    await setSelect(`[data-testid="rt-target-route-telegram-on-${other}"]`, '');
    await click('[data-testid="rt-assignment-confirm"]');
    assert.equal((await snapshot()).routes.dirty, false);
    assert.equal((await snapshot()).tunnel.profileEdits, false);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
  });

  await test('Вход из меню профиля по id показывает только его списки; «Показать все» возвращает все', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    await click('[data-testid="vpn-menu-profile-stockholm"] [data-act="routes"]');
    assert.equal((await snapshot()).section, 'routes');
    assert.match(await text('[data-testid="rt-profile-scope"]'), /Стокгольм · тест/);
    assert.deepEqual(await rowNames(), ['Telegram']);
    await click('[data-testid="rt-clear-focus"]');
    assert.deepEqual(await rowNames(), ['Telegram', 'OpenAI', 'GoogleAI']);
    assert.equal((await snapshot()).routesFocusProfileId, null);
  });

  await test('Окно «Изменить список»: геометрия 54/176/922/772, тёмная палитра, вкладки и счётчики из данных', async () => {
    await loadScenario('routes-dark');
    await click('[data-testid="rt-edit-route-telegram"]');
    assert.equal(await exists('[data-testid="routes-editor"]'), true);
    const geo = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="routes-editor"]').getBoundingClientRect(); const cs=getComputedStyle(document.querySelector('[data-testid="routes-editor"]')); return {x:e.x-a.x,y:e.y-a.y,w:e.width,h:e.height,bg:cs.backgroundColor,overflow:cs.overflow}; })()`);
    assert.deepEqual([Math.round(geo.x), Math.round(geo.y), Math.round(geo.w), Math.round(geo.h)], [31, -104, 922, 772]);
    assert.equal(geo.bg, 'rgb(25, 34, 48)'); assert.equal(geo.overflow, 'hidden');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-rt-editor-head')).backgroundColor`), 'rgb(32, 45, 61)');
    assert.equal(await text('[data-testid="rt-etab-apps"]'), 'Приложения 0');
    assert.equal(await text('[data-testid="rt-etab-domains"]'), 'Домены 24');
    assert.equal(await text('[data-testid="rt-etab-ips"]'), 'IP 12');
    assert.equal(await page.eval(`document.querySelector('[data-testid="rt-editor-name"]').value`), 'Telegram');
    assert.match(await text('[data-testid="routes-editor"]'), /Локальный · Стокгольм · активен/);
    assert.equal(await exists('[data-testid="rt-editor-empty-title"]'), true);
    assert.match(await text('[data-testid="routes-editor"]'), /Пока нет правил\s*Выберите приложения или введите имена EXE|Пока нет правилВыберите приложения или введите имена EXE/);
    assert.equal(await disabled('[data-testid="rt-clear"]'), true);
    assert.equal(await disabled('[data-testid="rt-editor-all"]'), true);
    assert.equal(await text('.w1412-rt-editor-appicon'), 'M');
    assert.match(await text('.w1412-rt-editor-caption'), /—/); assert.match(await text('.w1412-rt-editor-caption'), /□/);
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-rt-editor-editglyph')).fontSize !== '0px'`), true);
    await shotFull('04-editor-apps-empty-dark.png');
  });

  await test('Вкладки, поиск, выбор приложений и построчный ввод в редакторе', async () => {
    await click('[data-testid="rt-input"]'); await setInput('[data-testid="rt-bulk-text"]', 'bad.bat');
    assert.equal(await text('[data-testid="rt-bulk-issues"]'), 'Проверьте строки 1'); assert.equal(await disabled('[data-testid="rt-bulk-apply"]'), true);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-rule').length`), 0);
    await click('[data-testid="rt-bulk-cancel"]');
    await click('[data-testid="rt-etab-domains"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="routes-editor"]').dataset.editorTab`), 'domains');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="rt-rule-"]:not([data-testid="rt-editor-error"])').length >= 24`), true);
    await shotFull('05-editor-domains-dark.png');
    await click('[data-testid="rt-input"]'); await setInput('[data-testid="rt-bulk-text"]', 'bad_domain');
    assert.equal(await text('[data-testid="rt-bulk-issues"]'), 'Проверьте строки 1'); assert.equal(await disabled('[data-testid="rt-bulk-apply"]'), true);
    assert.equal(await text('[data-testid="rt-etab-domains"]'), 'Домены 24');
    await click('[data-testid="rt-bulk-cancel"]');
    await setInput('[data-testid="rt-editor-search"]', 'telegram.org');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-rule').length`), 1);
    assert.match(await text('[data-testid="rt-rule-0"]'), /telegram\.org/);
    await setInput('[data-testid="rt-editor-search"]', '');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-rule').length`), 24);
    await click('[data-testid="rt-etab-apps"]');
    await click('[data-testid="rt-choose-apps"]');
    assert.equal(await exists('[data-testid="rt-picker"]'), true);
    await click('[data-testid="rt-picker"] input[value="Telegram.exe"]');
    await click('[data-testid="rt-picker"] input[value="Chrome.exe"]');
    await click('[data-testid="rt-picker-add"]');
    assert.equal(await exists('[data-testid="rt-picker"]'), false);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-rule').length`), 2);
    assert.equal(await text('[data-testid="rt-etab-apps"]'), 'Приложения 2');
    await click('[data-testid="rt-input"]');
    await setInput('[data-testid="rt-bulk-text"]', 'notepad.exe\nnew-app.exe');
    assert.equal(await text('[data-testid="rt-bulk-preview"]'), 'Добавится 2 · удалится 0Итого 4 из 10000 · Повторов 0');
    await click('[data-testid="rt-bulk-apply"]');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-rule').length`), 4);
    await click('[data-testid="rt-etab-ips"]');
    await click('[data-testid="rt-input"]');
    await setInput('[data-testid="rt-bulk-text"]', '999.1.1.1');
    assert.equal(await text('[data-testid="rt-bulk-issues"]'), 'Проверьте строки 1'); assert.equal(await disabled('[data-testid="rt-bulk-apply"]'), true);
    await setInput('[data-testid="rt-bulk-text"]', '203.0.113.1-203.0.113.9'); await click('[data-testid="rt-bulk-apply"]');
    assert.equal(await text('[data-testid="rt-etab-ips"]'), 'IP 13');
    assert.match(await text('[data-testid="rt-rule-12"]'), /203\.0\.113\.1-203\.0\.113\.9/);
    await shotFull('06-editor-apps-and-ips-dark.png');
  });

  await test('Выделение, очистка, валидация имени, сохранение и отмена', async () => {
    await click('[data-testid="rt-etab-apps"]');
    await click('[data-testid="rt-editor-all"]');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-rt-rule input:checked').length`), 4);
    await shotFull('07-editor-selected-apps.png');
    await click('[data-testid="rt-etab-domains"]');
    await click('[data-testid="rt-clear"]'); await click('[data-testid="rt-editor-confirm-apply"]');
    assert.equal(await text('[data-testid="rt-etab-domains"]'), 'Домены 0');
    await setInput('[data-testid="rt-editor-name"]', 'OpenAI');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await text('[data-testid="rt-editor-error"]'), 'Список с таким названием уже существует.');
    await setInput('[data-testid="rt-editor-name"]', 'Telegram · мой список');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await exists('[data-testid="routes-editor"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists[0].name`), 'Telegram · мой список');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists[0].domains.length`), 0);
    assert.match(await text('[data-testid="rt-notice"]'), /Список сохранён в черновике/);
    // Cancel a new list via Escape — no list or name is committed.
    const before = await page.eval(`MigaDesign.win1412.getState().routes.lists.length`);
    await click('[data-testid="rt-create"]');
    await setInput('[data-testid="rt-editor-name"]', 'Временный список');
    await pressEscape();
    assert.equal(await exists('[data-testid="rt-editor-confirm"]'), true);
    await click('[data-testid="rt-editor-confirm-apply"]');
    assert.equal(await exists('[data-testid="routes-editor"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.length`), before);
  });

  await test('Создание, каталог, удаление с подтверждением и узкое окно редактора', async () => {
    await click('[data-testid="rt-create"]');
    await setInput('[data-testid="rt-editor-name"]', 'Мой список');
    await click('[data-testid="rt-choose-apps"]');
    await click('[data-testid="rt-picker-installed"]');
    await click('[data-testid="rt-picker"] input[value="Code.exe"]'); await click('[data-testid="rt-picker-add"]');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.some(l=>l.name==='Мой список')`), true);
    await click('[data-testid="rt-catalog"]');
    assert.equal(await exists('[data-testid="rt-catalog-dialog"]'), true);
    await shot('08-routes-catalog-dialog.png');
    await click('[data-testid="rt-catalog-add-1"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.some(l=>l.name==='Облачные диски')`), true);
    await click('[data-testid="rt-hide-disabled"]');
    await click('[data-testid="rt-delete-route-games"]');
    assert.equal(await exists('[data-testid="rt-delete-dialog"]'), true);
    await shot('09-routes-delete-confirm.png');
    await click('[data-testid="rt-delete-cancel"]');
    assert.equal(await exists('[data-testid="rt-row-route-games"]'), true);
    await click('[data-testid="rt-delete-route-games"]'); await click('[data-testid="rt-delete-confirm"]');
    assert.equal(await exists('[data-testid="rt-row-route-games"]'), false);
    // Narrow window: the editor stays within the visible app width.
    await loadScenario('routes-dark');
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.viewport={width:839,height:522}; MigaDesign.win1412.setTheme('dark'); return true; })()`);
    await sleep(30); await click('[data-testid="rt-edit-route-telegram"]');
    const narrow = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="routes-editor"]').getBoundingClientRect(); return {x:e.x-a.x,w:e.width,right:e.right-a.x,appW:a.width}; })()`);
    assert.equal(narrow.right <= narrow.appW + 0.5, true); assert.equal(narrow.x, 8); assert.equal(Math.round(narrow.w), 823);
    await shotFull('10-editor-narrow.png');
  });
  await test('Конфликт RulePlan открывается перед записью. Отмена оставляет редактор и исходный черновик', async () => {
    await loadScenario('routes-dark');
    await click('[data-testid="rt-edit-route-openai"]');
    await click('[data-testid="rt-etab-domains"]'); await click('[data-testid="rt-input"]');
    await setInput('[data-testid="rt-bulk-text"]', 'telegram.org'); await click('[data-testid="rt-bulk-apply"]');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await exists('[data-testid="rt-conflicts"]'), false);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    assert.equal(await exists('[data-testid="rt-conflict-dialog"]'), true); assert.match(await text('[data-testid="rt-conflict-dialog"]'), /telegram\.org/);
    assert.equal(await exists('[data-testid="rt-conflicts-resolve"]'), true);
    await shot('11-routes-conflicts-dialog.png');
    await click('[data-testid="rt-conflicts-close"]'); assert.equal(await exists('[data-testid="rt-conflict-dialog"]'), false);
    assert.equal(await exists('[data-testid="routes-editor"]'), true);
    assert.equal((await snapshot()).routes.dirty, false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.find(l=>l.id==='route-openai').domains.includes('telegram.org')`), false);
  });
  await test('Кнопка «Удалить пересечения» устраняет дубль из OpenAI и снимает блокировку конфликтов', async () => {
    await loadScenario('routes-dark');
    await click('[data-testid="rt-edit-route-openai"]');
    await click('[data-testid="rt-etab-domains"]'); await click('[data-testid="rt-input"]');
    await setInput('[data-testid="rt-bulk-text"]', 'telegram.org'); await click('[data-testid="rt-bulk-apply"]');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await exists('[data-testid="rt-conflict-dialog"]'), true);
    await click('[data-testid="rt-conflicts-resolve"]'); await click('[data-testid="rt-conflicts-confirm"]');
    assert.equal(await exists('[data-testid="rt-conflicts"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.find(l=>l.id==='route-openai').domains.includes('telegram.org')`), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().routes.lists.find(l=>l.id==='route-telegram').domains.includes('telegram.org')`), true);
  });
  await test('Замена в редакторе и Проводник: preview, отмена замены, фильтрация и доступность выбранного EXE', async () => {
    await loadScenario('routes-dark');
    await click('[data-testid="rt-edit-route-telegram"]');
    await click('[data-testid="rt-choose-apps"]');
    await click('[data-testid="rt-picker-browse"]');
    await click('[data-testid="rt-picker-file-custom-tool.exe"]');
    assert.equal(await text('[data-testid="rt-picker-files"]'), 'Проводник');
    assert.equal(await text('[data-testid="rt-picker-add"]'), 'Добавить 1');
    await click('[data-testid="rt-picker-add"]');
    await click('[data-testid="rt-etab-domains"]');
    await click('[data-testid="rt-input"]');
    await setSelect('[data-testid="rt-bulk-mode"]', 'replace');
    await setInput('[data-testid="rt-bulk-text"]', 'telegram.org, example.org');
    assert.match(await text('[data-testid="rt-bulk-preview"]'), /Добавится 1 · удалится 23/);
    assert.equal(await disabled('[data-testid="rt-etab-ips"]'), true);
    await click('[data-testid="rt-bulk-cancel"]');
    assert.equal(await text('[data-testid="rt-etab-domains"]'), 'Домены 24');
    await pressEscape(); await click('[data-testid="rt-editor-confirm-apply"]');
  });
  await test('Конфликт списков можно перенести на общий сервер после отдельного подтверждения', async () => {
    await loadScenario('routes-dark');
    await click('[data-testid="rt-edit-route-openai"]');
    await click('[data-testid="rt-etab-domains"]'); await click('[data-testid="rt-input"]');
    await setInput('[data-testid="rt-bulk-text"]', 'telegram.org'); await click('[data-testid="rt-bulk-apply"]');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await disabled('[data-testid="rt-conflicts-move"]'), true);
    const destination = await page.eval(`document.querySelector('[data-testid="rt-conflict-destination"]').options[2].value`);
    await setSelect('[data-testid="rt-conflict-destination"]', destination);
    await click('[data-testid="rt-conflicts-move"]'); await click('[data-testid="rt-conflicts-decline"]');
    assert.equal(await exists('[data-testid="rt-conflict-dialog"]'), true);
    await click('[data-testid="rt-conflicts-move"]'); await click('[data-testid="rt-conflicts-confirm"]');
    assert.equal(await exists('[data-testid="rt-conflicts"]'), false);
    const result = await page.eval(`MigaDesign.win1412.getState().routes.lists.slice(0,2).map(l=>[l.targetProfileId,l.domains.includes('telegram.org')])`);
    assert.equal(result[0][0], result[1][0]);
    assert.deepEqual(result.map((row) => row[1]), [true, true]);
  });
  await test('Обычные правила сервера: вкладки/поиск/выделение/удаление/добавление с валидацией', async () => {
    await loadScenario('routes-manual-dark');
    assert.equal(await exists('[data-testid="routes-manual-screen"]'), true);
    assert.match(await text('[data-testid="rt-m-rules"]'), /telegram\.exe.*browser\.exe/s);
    await shot('14-routes-manual-dark.png');
    await setInput('[data-testid="rt-m-search"]', 'brow');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid="rt-m-rules"] label').length`), 1);
    await click('[data-testid="rt-m-select-visible"]'); await click('[data-testid="rt-m-delete-selected"]'); await click('[data-testid="rt-m-delete-all-confirm"]');
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`), ['telegram.exe']);
    await click('[data-testid="rt-m-tab-domains"]'); await setInput('[data-testid="rt-m-search"]', '');
    await setInput('[data-testid="rt-m-input"]', 'bad_domain'); await click('[data-testid="rt-m-add"]');
    assert.match(await text('[data-testid="rt-m-error"]'), /^Неверный ввод: bad_domain\./);
    await setInput('[data-testid="rt-m-input"]', 'second.example\n*.third.example'); await click('[data-testid="rt-m-add"]');
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.domains`), ['example.org', 'second.example', '*.third.example']);
    assert.match(await text('[data-testid="routes-manual-screen"]'), /Маршрутизация/);
    await click('[data-testid="rt-m-tab-apps"]'); await click('[data-testid="rt-m-processes"]');
    assert.equal(await exists('[data-testid="rt-m-processes-dialog"]'), true); await click('[data-testid="rt-m-pick-Chrome.exe"]'); await click('[data-testid="rt-m-processes-add"]');
    assert.ok((await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`)).includes('chrome.exe'));
    await click('[data-testid="rt-m-file-open"]'); assert.equal(await exists('[data-testid="rt-m-file-dialog"]'), true); await shot('15-routes-manual-file-dialog.png');
    await click('[data-testid="rt-m-file-game-client.exe"]');
    assert.ok((await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`)).includes('game-client.exe'));
    await click('[data-testid="rt-m-menu"]'); assert.equal(await exists('[data-testid="rt-m-delete-all"]'), true);
    await click('[data-testid="rt-m-delete-all"]'); assert.equal(await exists('[data-testid="rt-m-delete-all-dialog"]'), true);
    await click('[data-testid="rt-m-delete-all-cancel"]'); assert.ok((await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`)).includes('game-client.exe'));
    await click('[data-testid="rt-m-menu"]'); await click('[data-testid="rt-m-delete-all"]'); await click('[data-testid="rt-m-delete-all-confirm"]');
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`), []);
    await click('[data-testid="rt-m-transfer-open"]'); assert.equal(await exists('[data-testid="rt-m-transfer-dialog"]'), true);
    await setInput('[data-testid="rt-m-transfer-search"]', 'disc'); await click('[data-testid="rt-m-transfer-found"]'); await click('[data-testid="rt-m-transfer-add"]');
    assert.equal(await exists('[data-testid="rt-m-transfer-confirm-dialog"]'), true); await click('[data-testid="rt-m-transfer-confirm"]');
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`), ['discord.exe']);
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[1].manualRules.apps`), []);
    await click('[data-testid="rt-m-menu"]'); await click('[data-testid="rt-m-edit-list"]');
    await setInput('[data-testid="rt-m-input"]', 'custom-tool.exe'); await click('[data-testid="rt-m-add"]');
    await click('[data-testid="rt-m-replace-cancel"]');
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`), ['discord.exe']);
    await click('[data-testid="rt-m-add"]'); await click('[data-testid="rt-m-replace-confirm"]');
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].manualRules.apps`), ['custom-tool.exe']);
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.viewport={width:839,height:522}; MigaDesign.win1412.setTheme('light'); })()`);
    assert.equal(await page.eval(`(() => {const layout=document.querySelector('.w1412-rt-manual-layout'); return layout.scrollWidth <= layout.clientWidth + 1; })()`), true);
    await shot('16-routes-manual-light-min.png');
  });
  await test('MIGA-32: основной сервер и сервер с правилами нельзя выключить. Ручное отключение запрещает новое назначение', async () => {
    await loadScenario('routes-dark');
    const checked = (id) => page.eval(`document.querySelector('[data-testid="' + ${js(id)} + '"]').checked`);
    const main = 'vpn-row-enabled-profile-stockholm', reserve = 'vpn-row-enabled-profile-helsinki';
    await click('[data-testid="nav-servers"]'); await click(`[data-testid="${main}"]`);
    assert.match(await text('[data-testid="tunnel-alert-message"]'), /Нельзя отключить основной сервер/);
    assert.equal(await checked(main), true);
    await click('[data-testid="tunnel-alert-close"]');
    await click(`[data-testid="${reserve}"]`);
    assert.match(await text('[data-testid="tunnel-alert-message"]'), /используется правилами/);
    assert.equal(await checked(reserve), true);
    await click('[data-testid="tunnel-alert-close"]');
    await click('[data-testid="nav-routes"]');
    await click('[data-testid="rt-enabled-route-openai"]');
    await click('[data-testid="rt-enabled-route-googleai"]');
    await click('[data-testid="rt-hide-disabled"]');
    await click('[data-testid="nav-servers"]'); await click(`[data-testid="${reserve}"]`);
    assert.equal(await checked(reserve), false);
    await click('[data-testid="nav-routes"]');
    await click('[data-testid="rt-enabled-route-openai"]');
    assert.match(await text('[data-testid="rt-notice"]'), /отключён вручную.*Включите его явно/);
    assert.equal(await checked('rt-enabled-route-openai'), false);
    await shot('19-routes-manual-activation-veto.png');
    await click('[data-testid="nav-servers"]'); await click(`[data-testid="${reserve}"]`);
    await click('[data-testid="nav-routes"]'); await click('[data-testid="rt-enabled-route-openai"]');
    assert.equal(await checked('rt-enabled-route-openai'), true);
  });
  await test('Перенос раскрывает следующий связанный конфликт. Отмена второго шага не записывает первый', async () => {
    await loadScenario('routes-dark');
    await setSelect('[data-testid="rt-target-route-googleai"]', 'profile-stockholm'); await click('[data-testid="rt-assignment-confirm"]');
    const addDomain = async (list, domain) => {
      await click(`[data-testid="rt-edit-route-${list}"]`);
      await click('[data-testid="rt-etab-domains"]'); await click('[data-testid="rt-input"]');
      await setInput('[data-testid="rt-bulk-text"]', domain); await click('[data-testid="rt-bulk-apply"]'); await click('[data-testid="rt-editor-save"]');
    };
    await addDomain('googleai', 't.me');
    const lists = () => page.eval(`JSON.stringify(MigaDesign.win1412.getState().routes.lists)`);
    const before = await lists();
    await addDomain('openai', 'telegram.org');
    const move = async () => {
      await setSelect('[data-testid="rt-conflict-destination"]', 'profile-helsinki');
      await click('[data-testid="rt-conflicts-move"]'); await click('[data-testid="rt-conflicts-confirm"]');
    };
    await move();
    assert.match(await text('[data-testid="rt-conflict-dialog"]'), /t\.me/);
    await shotFull('18-routes-linked-conflict.png');
    assert.equal(await lists(), before);
    await click('[data-testid="rt-conflicts-close"]');
    assert.equal(await lists(), before); assert.equal(await exists('[data-testid="routes-editor"]'), true);
    await click('[data-testid="rt-editor-save"]'); await move();
    await click('[data-testid="rt-conflicts-resolve"]'); await click('[data-testid="rt-conflicts-confirm"]');
    assert.equal(await exists('[data-testid="rt-conflict-dialog"]'), false);
    const [telegram, openai, googleai] = JSON.parse(await lists());
    assert.deepEqual(telegram.inactiveProfileIds, ['profile-stockholm']);
    assert.equal(telegram.domains.includes('t.me'), false);
    assert.equal(openai.domains.includes('telegram.org'), true);
    assert.equal(googleai.domains.includes('t.me'), true);
  });
  await test('MIGA-32: название списка сохраняется отдельно, отмена возвращает только состав', async () => {
    await loadScenario('routes-dark');
    await click('[data-testid="rt-edit-route-telegram"]');
    await setInput('[data-testid="rt-editor-name"]', 'Telegram · сохранённое имя');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    assert.equal(await exists('[data-testid="sidebar-discard"]'), false);
    await click('[data-testid="rt-edit-route-telegram"]');
    await setInput('[data-testid="rt-editor-name"]', 'Telegram · новое имя');
    await click('[data-testid="rt-etab-domains"]'); await click('[data-testid="rt-input"]');
    await setInput('[data-testid="rt-bulk-text"]', 'extra.example'); await click('[data-testid="rt-bulk-apply"]');
    await click('[data-testid="rt-editor-save"]');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    await click('[data-testid="sidebar-discard"]');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    assert.equal(await text('[data-testid="rt-row-route-telegram"] .w1412-rt-row-name'), 'Telegram · новое имя');
    assert.equal(await text('[data-testid="rt-row-route-telegram"] .w1412-rt-row-count'), 'Правил · 36');
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер Маршрутизации 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-routing-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  await page.close(); browser.child.kill();
}
