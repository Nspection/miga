// Windows Tunnel 1.4.12 UI/behaviour checks with real DOM/CSP mouse/keyboard input.
// Run: node design/tests/browser-tunnel-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'tunnel');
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
const disabled = (selector) => page.eval(`((e)=>e ? e.disabled : null)(document.querySelector(${js(selector)}))`);
const box = (selector) => page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) return null; const r=e.getBoundingClientRect(); const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); return {x:+(r.x-a.x).toFixed(2),y:+(r.y-a.y).toFixed(2),w:+r.width.toFixed(2),h:+r.height.toFixed(2),scrollWidth:e.scrollWidth,clientWidth:e.clientWidth}; })()`);
const state = () => page.eval(`MigaDesign.win1412.getState()`);
async function loadScenario(id) {
  await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`);
  await sleep(30);
}
async function setSelect(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('select not found: '+${js(selector)}); e.value=${js(String(value))}; e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(25);
}
async function click(selector) { await page.click(selector); await sleep(25); }
async function shot(name) { await page.screenshot(path.join(outDir, name)); return name; }
async function dismissAlert() {
  if (await exists('[data-testid="tunnel-alert"]')) await click('[data-testid="tunnel-alert-close"]');
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412 && !!document.querySelector('[data-testid="app-frame"]')`, 15000);

  await test('Туннель: split connected — circle, статус, профиль, split, команды', async () => {
    await loadScenario('tunnel-dark');
    assert.equal(await text('.w1412-page-title'), 'Туннель');
    assert.equal(await text('[data-testid="service-status"]'), 'Служба MigaClient работает');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Трафик по правилам');
    assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Отключиться');
    assert.match(await attr('[data-testid="tunnel-circle"]', 'class'), /is-confirmed/);
    assert.equal(await disabled('[data-testid="tunnel-circle"]'), false);
    assert.equal(await text('[data-testid="tunnel-profile-name"]'), 'Стокгольм · тест');
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'true');
    assert.equal(await disabled('[data-testid="tunnel-split"]'), false);
    assert.equal(await exists('[data-testid="sidebar-pending"]'), false);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    assert.equal(await exists('[data-testid="tunnel-compatibility"]'), false);
    assert.equal(await exists('[data-testid="tunnel-open-settings"]'), false);
    await shot('01-split-connected-dark.png');
  });

  await test('Туннель: full connected — «Подключено · имя», split снят', async () => {
    await loadScenario('tunnel-full-connected-dark');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Стокгольм · тест');
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'false');
    assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Отключиться');
    assert.match(await attr('[data-testid="tunnel-circle"]', 'class'), /is-confirmed/);
  });

  await test('Туннель: stopped — «Не подключено», «Подключиться», split доступен', async () => {
    await loadScenario('tunnel-stopped-dark');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Не подключено');
    assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Подключиться');
    assert.equal(await exists('[data-testid="tunnel-circle"].is-confirmed'), false);
    assert.equal(await disabled('[data-testid="tunnel-circle"]'), false);
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'true');
    assert.equal(await disabled('[data-testid="tunnel-split"]'), false);
    assert.equal(await exists('[data-testid="sidebar-pending"]'), false);
  });

  await test('Туннель: пусто — только «Добавить сервер», нет карточки профиля и split', async () => {
    await loadScenario('tunnel-empty-dark');
    assert.equal(await exists('[data-testid="tunnel-add"]'), true);
    assert.equal(await exists('[data-testid="tunnel-circle"]'), false);
    assert.equal(await exists('[data-testid="tunnel-profile-card"]'), false);
    assert.equal(await exists('[data-testid="tunnel-split"]'), false);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Не подключено');
    assert.equal(await text('[data-testid="tunnel-add"] .w1412-home-circle-text'), 'Добавить сервер');
    await shot('02-empty-dark.png');
  });

  await test('Туннель: служба отключена / не установлена — тексты, disabled circle', async () => {
    for (const [id, service, status] of [
      ['tunnel-windows-disabled-dark', 'Служба MigaClient остановлена', 'Включите службу MigaClient в настройках'],
      ['tunnel-not-installed-dark', 'Служба MigaClient не установлена', 'Подключение недоступно']
    ]) {
      await loadScenario(id);
      assert.equal(await text('[data-testid="service-status"]'), service);
      assert.equal(await text('[data-testid="tunnel-status"]'), status);
      assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Подключиться');
      assert.equal(await disabled('[data-testid="tunnel-circle"]'), true);
    }
  });

  await test('Туннель: все состояния сессии отображаются в circle/status', async () => {
    for (const [id, display] of [
      ['tunnel-polling-dark', 'Проверка состояния…'], ['tunnel-connecting-dark', 'Подключение…'],
      ['tunnel-recovering-dark', 'Восстанавливаем сессию'], ['tunnel-unavailable-dark', 'Сервер не подтвердил сессию'],
      ['tunnel-partial-dark', 'Часть маршрутов недоступна'], ['tunnel-error-dark', 'Не удалось проверить сессию'],
      ['tunnel-unpublished-dark', 'Проверка состояния…']
    ]) {
      await loadScenario(id);
      assert.equal(await text('[data-testid="tunnel-status"]'), display, id);
      assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Отключиться', id);
      assert.equal(await exists('[data-testid="tunnel-circle"].is-confirmed'), false, id);
    }
  });

  await test('Туннель: busy/server, busy/invite, protocol_mismatch — точные тексты и ссылка настроек', async () => {
    await loadScenario('tunnel-busy-server-dark');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Сервер занят: достигнут общий лимит сеансов. Повтор через 45 с.');
    assert.equal(await exists('[data-testid="tunnel-compatibility"]'), false);
    assert.equal(await exists('[data-testid="tunnel-open-settings"]'), false);
    await loadScenario('tunnel-busy-invite-dark');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Приглашение уже используется: достигнут лимит одновременных подключений. Повторите подключение позже.');
    await loadScenario('tunnel-protocol-mismatch-dark');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Сервер не поддерживает 3.0. В настройках выберите «Автоматически» и подключитесь снова.');
    assert.equal(await exists('[data-testid="tunnel-open-settings"]'), true);
    await shot('03-protocol-mismatch-dark.png');
    await click('[data-testid="tunnel-open-settings"]');
    assert.equal((await state()).section, 'preferences');
    assert.equal(await exists('[data-testid="preferences-screen"]'), true);
  });

  await test('Туннель: совместимый вход — видимая команда, запуск connecting и авто-подтверждение', async () => {
    await loadScenario('tunnel-compat-dark');
    assert.equal(await text('[data-testid="tunnel-compatibility"]'), 'Попробовать совместимый вход');
    assert.equal(await disabled('[data-testid="tunnel-compatibility"]'), false);
    await click('[data-testid="tunnel-compatibility"]');
    assert.equal((await state()).tunnel.homeBusy, true);
    assert.equal(await exists('[data-testid="tunnel-compatibility"]'), false);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'connecting' && MigaDesign.win1412.getState().tunnel.homeBusy === false`, 2500);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключение…');
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'ready'`, 3000);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Трафик по правилам');
    assert.equal(await exists('[data-testid="tunnel-compatibility"]'), false);
  });

  await test('Туннель: ошибка совместимого входа даёт alert и убирает повторное предложение', async () => {
    await loadScenario('tunnel-compat-dark');
    await setSelect('[data-testid="harness-compat-outcome"]', 'error');
    await click('[data-testid="tunnel-compatibility"]');
    await page.waitFor(`!!document.querySelector('[data-testid="tunnel-alert"]')`, 2500);
    assert.equal(await attr('[data-testid="tunnel-alert"]', 'data-kind'), 'error');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Не удалось передать действие локальной службе.');
    assert.equal((await state()).tunnel.sessionState, 'unavailable');
    await dismissAlert();
    assert.equal(await exists('[data-testid="tunnel-compatibility"]'), false);
  });

  await test('Туннель: применение черновика — «Применяем…», применение и подтверждённый full', async () => {
    await loadScenario('tunnel-draft-dark');
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Переподключение после применения изменений');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    await click('[data-testid="sidebar-apply"]');
    assert.equal((await state()).tunnel.applyingConfiguration, true);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Применяем изменения…');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.applyingConfiguration === false && MigaDesign.win1412.getState().tunnel.saved.routingMode === 'full'`, 3000);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), false);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'ready' && !MigaDesign.win1412.getState().tunnel.homeBusy`, 3000);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Стокгольм · тест');
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'false');
  });

  await test('Туннель: ошибка применения/откат, alert, повтор того же черновика', async () => {
    await loadScenario('tunnel-draft-dark');
    await setSelect('[data-testid="harness-apply-outcome"]', 'error');
    await click('[data-testid="sidebar-apply"]');
    await page.waitFor(`!!document.querySelector('[data-testid="tunnel-alert"]')`, 3000);
    assert.equal((await state()).tunnel.saved.routingMode, 'split');
    assert.equal((await state()).tunnel.routingMode, 'full');
    assert.equal((await state()).tunnel.applyPreparedError, 'Локальная служба не подтвердила применение. Правки остались в открытом окне.');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), (await state()).tunnel.applyPreparedError);
    assert.equal(await text('[data-testid="side-apply-error"]'), (await state()).tunnel.applyPreparedError);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    await shot('04-apply-error-alert.png');
    await dismissAlert();
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Переподключение после применения изменений');
    await setSelect('[data-testid="harness-apply-outcome"]', 'success');
    await click('[data-testid="sidebar-apply"]');
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.applyingConfiguration === false && MigaDesign.win1412.getState().tunnel.saved.routingMode === 'full'`, 3000);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA');
    assert.equal(await exists('[data-testid="side-apply-error"]'), false);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'ready'`, 3000);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Стокгольм · тест');
  });

  await test('Туннель: split-toggle — черновик, отмена, повтор и применение реальными кликами', async () => {
    await loadScenario('tunnel-dark');
    await click('[data-testid="tunnel-split"]');
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'false');
    assert.equal((await state()).tunnel.routingMode, 'full');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Переподключение после применения изменений');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    await click('[data-testid="tunnel-split"]');
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'true');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), false);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA');
    await click('[data-testid="tunnel-split"]');
    await click('[data-testid="sidebar-apply"]');
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.saved.routingMode === 'full' && MigaDesign.win1412.getState().tunnel.applyingConfiguration === false`, 3000);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'ready'`, 3000);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Стокгольм · тест');
  });

  await test('Туннель: full без правил — split недоступен; режим списков различает активные списки', async () => {
    await loadScenario('tunnel-full-norules-dark');
    assert.equal(await disabled('[data-testid="tunnel-split"]'), true);
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'false');
    await loadScenario('tunnel-lists-split-dark');
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'true');
    assert.equal(await disabled('[data-testid="tunnel-split"]'), false);
    await loadScenario('tunnel-lists-full-dark');
    assert.equal(await disabled('[data-testid="tunnel-split"]'), true);
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'false');
  });

  await test('Туннель: выбор основного профиля мышью; pending и возврат; одноимённые — по id', async () => {
    await loadScenario('tunnel-dark');
    await click('[data-testid="tunnel-profile-card"]');
    assert.equal(await exists('[data-testid="tunnel-profile-menu"]'), true);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-profile-option').length`), 2);
    assert.match(await text('[data-testid="tunnel-profile-option-profile-helsinki"]'), /Хельсинки · тест · 198\.51\.100\.24/);
    await click('[data-testid="tunnel-profile-option-profile-helsinki"]');
    assert.equal((await state()).tunnel.splitPrimaryServerId, 'profile-helsinki');
    assert.equal(await text('[data-testid="tunnel-profile-name"]'), 'Хельсинки · тест');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Настройки туннелирования ожидают применения');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    await click('[data-testid="tunnel-profile-card"]');
    await click('[data-testid="tunnel-profile-option-profile-stockholm"]');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), false);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Трафик по правилам');

    await loadScenario('tunnel-same-name-dark');
    await click('[data-testid="tunnel-profile-card"]');
    assert.equal(await page.eval(`Array.from(document.querySelectorAll('.w1412-profile-option')).map(e=>e.textContent.trim()).join('|')`), 'Одинаковый узел · 203.0.113.10|Одинаковый узел · 203.0.113.10');
    await shot('05-same-name-menu.png');
    await click('[data-testid="tunnel-profile-option-profile-same-2"]');
    assert.equal((await state()).tunnel.splitPrimaryServerId, 'profile-same-2');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Настройки туннелирования ожидают применения');
    await click('[data-testid="sidebar-apply"]');
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.applyingConfiguration === false && MigaDesign.win1412.getState().tunnel.saved.routingMode === 'split' && MigaDesign.win1412.getState().tunnel.saved.splitPrimaryServerId === 'profile-same-2'`, 3000);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA');
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'ready'`, 3000);
    assert.equal((await state()).tunnel.splitPrimaryServerId, 'profile-same-2');
  });

  await test('Туннель: длинные имена — ellipsis в карточке, полные подписи в списке, без горизонтального overflow', async () => {
    await loadScenario('tunnel-longnames-dark');
    assert.equal((await state()).viewport.width, 984);
    const card = await box('[data-testid="tunnel-profile-name"]');
    assert.ok(card.scrollWidth > card.clientWidth, 'long name must be visually truncated in the card');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('[data-testid="tunnel-profile-name"]')).textOverflow`), 'ellipsis');
    assert.equal(await page.eval(`document.querySelector('[data-scroll-key="tunnel"]').scrollWidth <= document.querySelector('[data-scroll-key="tunnel"]').clientWidth + 1`), true);
    await click('[data-testid="tunnel-profile-card"]');
    const firstOption = await text('[data-testid="tunnel-profile-option-profile-long-1"]');
    assert.match(firstOption, /Очень длинное имя рабочего ноутбука/);
    assert.match(firstOption, /203\.0\.113\.10/);
    await shot('06-longnames-menu.png');
  });

  await test('Туннель: запуск — Запускается… → Проверка состояния… → подключено; alert ОК; остановка', async () => {
    await loadScenario('tunnel-stopped-dark');
    await click('[data-testid="tunnel-circle"]');
    assert.equal((await state()).tunnel.serviceStatus, 'Запускается…');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключение…');
    assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Запускается…');
    assert.equal(await disabled('[data-testid="tunnel-circle"]'), true);
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.serviceStatus === 'Работает' && MigaDesign.win1412.getState().tunnel.homeBusy === true`, 3000);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Проверка состояния…');
    assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Отключиться');
    assert.equal(await attr('[data-testid="tunnel-alert"]', 'data-kind'), 'info');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Туннель запущен');
    await shot('07-start-alert.png');
    await dismissAlert();
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.sessionState === 'ready' && !MigaDesign.win1412.getState().tunnel.homeBusy`, 3000);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Трафик по правилам');
    assert.match(await attr('[data-testid="tunnel-circle"]', 'class'), /is-confirmed/);
    await click('[data-testid="tunnel-circle"]');
    assert.equal((await state()).tunnel.serviceStatus, 'Останавливается…');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Останавливается…');
    await page.waitFor(`MigaDesign.win1412.getState().tunnel.localState === 'Stopped' && !MigaDesign.win1412.getState().tunnel.homeBusy`, 3000);
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Туннель остановлен');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Не подключено');
    await dismissAlert();
    assert.equal(await text('[data-testid="tunnel-circle"] .w1412-home-circle-text'), 'Подключиться');
  });

  await test('Туннель: запуск при черновике — предупреждение и отсутствие перехода', async () => {
    await loadScenario('tunnel-stopped-dark');
    await click('[data-testid="tunnel-split"]');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    const before = await page.eval(`JSON.stringify(MigaDesign.win1412.getState().tunnel)`);
    await click('[data-testid="tunnel-circle"]');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Перед подключением нажмите «Применить изменения».');
    assert.equal((await state()).tunnel.serviceStatus, 'Остановлена');
    assert.equal((await state()).tunnel.transition, null);
    assert.equal(await page.eval(`JSON.stringify(MigaDesign.win1412.getState().tunnel)`), before);
    await dismissAlert();
  });

  await test('Туннель: ошибка запуска — alert ошибки, состояние снова Stopped', async () => {
    await loadScenario('tunnel-stopped-dark');
    await setSelect('[data-testid="harness-toggle-outcome"]', 'error');
    await click('[data-testid="tunnel-circle"]');
    await page.waitFor(`!!document.querySelector('[data-testid="tunnel-alert"]')`, 2000);
    assert.equal(await attr('[data-testid="tunnel-alert"]', 'data-kind'), 'error');
    assert.equal(await text('[data-testid="tunnel-alert-title"]'), 'Ошибка запуска туннеля');
    assert.equal((await state()).tunnel.localState, 'Stopped');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Не подключено');
    await dismissAlert();
  });

  await test('Туннель: состояние сохраняется при переходах Туннель ↔ Серверы ↔ Туннель', async () => {
    await loadScenario('tunnel-draft-dark');
    const before = await page.eval(`JSON.stringify(MigaDesign.win1412.getState().tunnel)`);
    await click('[data-testid="nav-servers"]');
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await page.eval(`JSON.stringify(MigaDesign.win1412.getState().tunnel)`), before);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    assert.equal(await exists('[data-testid="sidebar-pending"]'), true);
    assert.equal(await attr('[data-testid="tunnel-split"]', 'aria-checked'), 'false');
  });

  await test('Туннель: light theme и minimum 839×522 (dark/light) — без горизонтального overflow', async () => {
    await loadScenario('tunnel-light');
    assert.equal(await attr('[data-testid="app-frame"]', 'data-theme'), 'light');
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-window')).backgroundColor`), 'rgb(243, 243, 243)');
    await shot('08-tunnel-light.png');
    for (const id of ['tunnel-min-dark', 'tunnel-min-light']) {
      await loadScenario(id);
      const b = await box('[data-testid="app-frame"]');
      assert.deepEqual([b.w, b.h], [839, 522]);
      assert.equal(await exists('[data-testid="tunnel-circle"]'), true);
      assert.equal(await page.eval(`(() => { const s=document.querySelector('[data-scroll-key="tunnel"]'); return s.scrollWidth <= s.clientWidth + 1; })()`), true);
      const stack = await box('.w1412-home-stack');
      assert.equal(stack.w, 420);
      const main = await box('[data-testid="win1412-main"]');
      assert.ok(stack.x >= main.x && stack.x + stack.w <= main.x + main.w + 0.5);
      await shot(id === 'tunnel-min-dark' ? '09-tunnel-min-dark.png' : '10-tunnel-min-light.png');
    }
  });

  await test('Туннель: все сценарные снимки без alert; JS-ошибок и сети нет', async () => {
    const ids = (await page.eval(`MigaDesign.win1412.getScenarios().map(s=>s.id)`)).filter((id) => id.startsWith('tunnel-'));
    assert.ok(ids.length >= 25);
    for (const id of ids) {
      await loadScenario(id);
      assert.equal(await exists('[data-testid="tunnel-alert"]'), false, id);
      assert.equal(await exists('[data-testid="tunnel-screen"]'), true, id);
      await shot('scenario-' + id + '.png');
    }
    assert.deepEqual(page.errors, []);
    assert.ok(page.requestUrls.every((url) => /^(file:|data:|about:)/.test(url)));
  });
} finally {
  const passed = checks.filter((c) => c.status === 'PASS').length;
  const report = { generatedAt: new Date().toISOString(), version: '1.4.12', commit: '123449bf484955bc2822dc11f1d0885632a1b7a5', file: 'browser-tunnel-1412.mjs', passed, total: checks.length, checks, networkRequestUrls: page.requestUrls, jsErrors: page.errors };
  fs.writeFileSync(path.join(outDir, 'browser-tunnel-report.json'), JSON.stringify(report, null, 2));
  console.log(`\nИтого браузер Туннеля 1.4.12: ${passed}/${checks.length} PASS`);
  await page.close();
  browser.child.kill();
  if (passed !== checks.length) process.exitCode = 1;
}
