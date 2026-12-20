// Windows 1.4.12 Settings UI checks (PreferencesPanel) — real CDP clicks, local synthetic state only.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'settings');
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
const text = (s) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(s)}))`);
const exists = (s) => page.eval(`!!document.querySelector(${js(s)})`);
const disabled = (s) => page.eval(`((e)=>e ? e.disabled : null)(document.querySelector(${js(s)}))`);
const snapshot = () => page.eval(`MigaDesign.win1412.getState()`);
const shot = async (name) => { await page.screenshot(path.join(outDir, name)); return name; };
async function loadScenario(id) { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(35); }
async function click(sel) { await page.click(sel); await sleep(30); }
async function setInput(sel, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(sel)}); if(!e) throw new Error('not found '+${js(sel)}); e.focus(); e.value=${js(value)}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(30);
}
const setSelect = setInput;
const pressEscape = async () => { await page.key('Escape', 'Escape'); await sleep(30); };

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412 && !!document.querySelector('[data-testid="app-frame"]')`, 15000);

  await test('Развёрнутое окно 1920×1032: заголовок, карточки разных ширин, все подписи', async () => {
    await loadScenario('settings-max-dark');
    const app = await page.eval(`(() => { const r=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); return {w:r.width,h:r.height}; })()`);
    assert.deepEqual([Math.round(app.w), Math.round(app.h)], [1920, 1032]);
    assert.equal(await text('[data-testid="preferences-screen"] .w1412-page-title'), 'Настройки');
    assert.equal(await page.eval(`Math.round(document.querySelector('[data-testid="pref-service-card"]').getBoundingClientRect().width)`), 440);
    assert.equal(await page.eval(`Math.round(document.querySelector('[data-testid="pref-updates-card"]').getBoundingClientRect().width)`), 440);
    assert.equal(await page.eval(`Math.round(document.querySelector('[data-testid="pref-theme-card"]').getBoundingClientRect().width)`), 440);
    assert.equal(await page.eval(`Math.round(document.querySelector('[data-testid="pref-rules-card"]').getBoundingClientRect().width)`), 646);
    assert.equal(await page.eval(`Math.round(document.querySelector('[data-testid="pref-connection-card"]').getBoundingClientRect().width)`), 440);
    assert.match(await text('[data-testid="pref-service-card"]'), /Служба MigaClient работает · Автозапуск включён/);
    assert.match(await text('[data-testid="pref-updates-detail"]'), /Обновлений нет · проверено сегодня в 11:53/);
    assert.equal(await exists('[data-testid="pref-updates-dot"]'), false);
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-library"]').checked`), true);
    assert.match(await text('.w1412-pref-source-label'), /Источник правил/);
    await shot('01-settings-max-dark.png');
  });

  await test('Малое окно 984×562: прокрутка до нижних команд, развёртывание и восстановление', async () => {
    await loadScenario('settings-small-dark');
    const scroll = await page.eval(`(() => { const e=document.querySelector('[data-testid="preferences-screen"]'); return {sh:e.scrollHeight,ch:e.clientHeight}; })()`);
    assert.equal(scroll.sh > scroll.ch, true);
    await page.eval(`document.querySelector('[data-testid="preferences-screen"]').scrollTop = 9999`); await sleep(40);
    const bottom = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="pref-diag-check"]').getBoundingClientRect(); return {bottom:e.bottom-a.top,viewport:a.height}; })()`);
    assert.equal(bottom.bottom <= bottom.viewport + 0.5, true);
    await shot('02-settings-small-scrolled.png');
    await page.eval(`document.querySelector('[data-testid="preferences-screen"]').scrollTop = 0`); await sleep(20);
    await click('[data-testid="caption-max"]');
    let vp = await page.eval(`({...MigaDesign.win1412.getState().viewport})`); assert.deepEqual(vp, { width: 1920, height: 1032 });
    assert.equal((await snapshot()).windowMaximized, true);
    await click('[data-testid="caption-max"]');
    vp = await page.eval(`({...MigaDesign.win1412.getState().viewport})`); assert.deepEqual(vp, { width: 984, height: 562 });
    assert.equal((await snapshot()).windowMaximized, false);
  });

  await test('Тема: три варианта, немедленное применение и сохранение выбора в state', async () => {
    await setSelect('[data-testid="settings-theme"]', 'light');
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), 'light');
    await shot('03-settings-light.png');
    await setSelect('[data-testid="settings-theme"]', 'dark');
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), 'dark');
    await setSelect('[data-testid="settings-theme"]', 'system');
    assert.equal((await snapshot()).themePreference, 'system');
  });

  await test('Служба MigaClient: переключатель снимает/включает через подтверждение', async () => {
    await loadScenario('settings-small-dark');
    await click('[data-testid="pref-service-toggle"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-service-toggle"]').getAttribute('aria-checked')`), 'false');
    assert.match(await text('[data-testid="pref-service-details"]'), /Служба MigaClient остановлена/);
    assert.match(await text('[data-testid="pref-service-notice"]'), /Служба MigaClient остановлена/);
    await click('[data-testid="pref-service-toggle"]');
    assert.equal(await exists('[data-testid="pref-modal"]'), true); assert.match(await text('[data-testid="pref-modal"]'), /Запустить службу MigaClient\?.*права администратора/);
    await click('[data-testid="pref-modal-confirm"]');
    assert.equal(await exists('[data-testid="pref-modal"]'), false);
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-service-toggle"]').getAttribute('aria-checked')`), 'true');
  });

  await test('Источник правил: ошибка HTTPS, сохранение, сброс по умолчанию', async () => {
    await loadScenario('settings-small-dark');
    const def = await page.eval(`MigaDesign.win1412.getState().preferences.defaultRulesUrl`);
    await setInput('[data-testid="pref-rule-source-input"]', 'http://rules.example.test/bad?x=1'); await click('[data-testid="pref-rule-source-save"]');
    assert.equal(await text('[data-testid="pref-source-error"]'), 'Введите HTTPS-адрес репозитория без параметров.');
    await setInput('[data-testid="pref-rule-source-input"]', 'https://rules.example.test/other/'); await click('[data-testid="pref-rule-source-save"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-rule-source-input"]').value`), 'https://rules.example.test/other');
    assert.equal(await text('[data-testid="pref-source-status"]'), 'Источник сохранён.');
    await click('[data-testid="pref-rule-source-reset"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-rule-source-input"]').value`), def);
    assert.match(await text('[data-testid="pref-source-status"]'), /^Выбран источник по умолчанию: https:\/\/rules\.example\.test\//);
  });

  await test('MSS/протокол/DNS: черновик и применение; уровень журнала сохраняется сразу', async () => {
    await loadScenario('settings-small-dark');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    await setSelect('[data-testid="pref-log-level"]', 'info');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.saved.logLevel`), 'info');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    await setInput('[data-testid="pref-mss"]', 'abc');
    assert.match(await text('[data-testid="pref-mss-error"]'), /MSS/);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    await setInput('[data-testid="pref-mss"]', '1400'); assert.equal(await exists('[data-testid="pref-mss-error"]'), false);
    await setSelect('[data-testid="pref-protocol"]', '2.1');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.protocol`), '2.1');
    await click('[data-testid="pref-dns"]'); assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.dns`), false);
    await setSelect('[data-testid="pref-log-level"]', 'debug');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.saved.logLevel`), 'debug');
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), false);
    await click('[data-testid="sidebar-apply"]'); await sleep(900);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profileEdits`), false);
    assert.equal(await disabled('[data-testid="sidebar-apply"]'), true);
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().preferences.saved`), { mss: '1400', protocol: '2.1', dns: false, logLevel: 'debug' });
  });

  await test('Маршруты по спискам: окно подтверждения, отмена, confirm и возврат к обычным правилам', async () => {
    await loadScenario('settings-small-dark');
    await click('[data-testid="pref-library"]');
    assert.equal(await exists('[data-testid="pref-modal"]'), true); assert.match(await text('[data-testid="pref-modal"]'), /Вернуться к обычным правилам\?/);
    await click('[data-testid="pref-modal-cancel"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-library"]').checked`), true);
    await click('[data-testid="pref-library"]'); await click('[data-testid="pref-modal-confirm"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-library"]').checked`), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.usingRoutingLibrary`), false);
    const lists = await page.eval(`MigaDesign.win1412.getState().routes.lists`);
    await click('[data-testid="nav-routes"]');
    assert.equal(await exists('[data-testid="routes-manual-screen"]'), true);
    await click('[data-testid="rt-m-processes"]');
    await click('[data-testid="rt-m-pick-Chrome.exe"]');
    await click('[data-testid="rt-m-processes-add"]');
    await click('[data-testid="nav-preferences"]');
    await click('[data-testid="pref-library"]'); assert.match(await text('[data-testid="pref-modal"]'), /Включить маршруты по спискам\? При первом включении/);
    await click('[data-testid="pref-modal-confirm"]'); assert.equal(await page.eval(`document.querySelector('[data-testid="pref-library"]').checked`), true);
    await click('[data-testid="nav-routes"]');
    assert.equal(await exists('[data-testid="routes-screen"]'), true);
    assert.deepEqual(await page.eval(`MigaDesign.win1412.getState().routes.lists`), lists);
    await click('[data-testid="nav-preferences"]');
    await click('[data-testid="pref-library"]');
    await click('[data-testid="pref-modal-confirm"]');
    await click('[data-testid="nav-routes"]');
    assert.match(await text('[data-testid="routes-manual-screen"]'), /chrome\.exe/i);
  });

  await test('Подсказки MSS/DNS, журнал, диагностика и обновление статуса', async () => {
    await loadScenario('settings-small-dark');
    await click('[data-testid="pref-mss-help"]');
    assert.equal(await text('[data-testid="pref-help-bubble"]'), 'Максимальный объём данных в одном TCP-сегменте×');
    await shot('04-settings-mss-help.png');
    await click('[data-testid="pref-dns-help"]');
    assert.match(await text('[data-testid="pref-help-bubble"]'), /В раздельном режиме выдаёт виртуальные IPv4/);
    await pressEscape(); assert.equal(await exists('[data-testid="pref-help-bubble"]'), false);
    await click('[data-testid="pref-log-open"]');
    assert.equal(await exists('[data-testid="pref-modal"]'), true); assert.match(await text('[data-testid="pref-log-text"]'), /Служба MigaClient запущена/);
    await shot('05-settings-log-dialog.png');
    await click('[data-testid="pref-modal-cancel"]');
    await click('[data-testid="pref-diag-check"]');
    assert.match(await text('[data-testid="pref-diag-text"]'), /Туннель:/);
    await click('[data-testid="pref-modal-confirm"]'); assert.equal(await exists('[data-testid="pref-modal"]'), true);
    await click('[data-testid="pref-modal-cancel"]');
    await click('[data-testid="pref-status-refresh"]');
    assert.match(await text('[data-testid="pref-diag-status"]'), /^Туннель · /);
  });

  await test('Обновления: uptodate, затем available + UpdateNotice с установкой и confirm', async () => {
    await loadScenario('settings-small-dark');
    await click('[data-testid="pref-updates-open"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /У вас последняя версия 1\.4\.12\./);
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Установлена версия 1\.4\.12\s*Сборка приложения 1\.4\.12\.0/);
    assert.match(await text('[data-testid="pref-update-source"]'), /Сайт обновлений.*https:\/\/updates\.example\.test\/miga.*Канал stable/s);
    await shot('06-settings-update-uptodate.png');
    await click('[data-testid="pref-update-close"]');
    await loadScenario('settings-update-available-dark');
    assert.equal(await exists('[data-testid="pref-updates-dot"]'), true);
    assert.equal(await exists('[data-testid="pref-update-notice"]'), true);
    assert.match(await text('[data-testid="pref-updates-detail"]'), /Доступно обновление 1\.4\.13/);
    await shot('07-settings-update-available-notice.png');
    await click('[data-testid="pref-notice-later"]'); assert.equal(await exists('[data-testid="pref-update-notice"]'), false);
    await click('[data-testid="pref-updates-open"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Доступна версия 1\.4\.13\./);
    assert.equal(await text('[data-testid="pref-update-check"]'), 'Проверить сейчас');
    assert.equal(await text('[data-testid="pref-update-install"]'), 'Обновить до 1.4.13');
    await click('[data-testid="pref-update-install"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Скачается обновление 1\.4\.13/);
    await click('[data-testid="pref-update-confirm"]');
    assert.match(await text('[data-testid="pref-update-progress"]'), /Скачиваем обновление…/);
    await page.waitFor(`(() => { const u=MigaDesign.win1412.getState().preferences.updates; return !!u.dialog && u.dialog.mode === 'done'; })()`, 5000);
    assert.match(await text('[data-testid="pref-update-dialog"]'), /MIGA обновлена до 1\.4\.13\./);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.updates.available`), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().preferences.updates.installed`), '1.4.13');
    await click('[data-testid="pref-update-close"]');
  });

  await test('Переходы из Туннеля: Служба → верх и фокус switch; несовместимый протокол → прокрутка и фокус select', async () => {
    await loadScenario('tunnel-dark');
    await click('[data-testid="service-status"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().section`), 'preferences');
    assert.equal(await page.eval(`document.activeElement.dataset.testid`), 'pref-service-toggle');
    assert.equal(await page.eval(`document.querySelector('[data-testid="preferences-screen"]').scrollTop`), 0);
    await loadScenario('tunnel-protocol-mismatch-dark');
    await click('[data-testid="tunnel-open-settings"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().section`), 'preferences');
    assert.equal(await page.eval(`document.activeElement.dataset.testid`), 'pref-protocol');
    await shot('08-settings-protocol-focus.png');
  });

  await test('Ошибка проверки обновлений: карточка error, «Повторить обновление» → uptodate', async () => {
    await loadScenario('settings-update-error-dark');
    await click('[data-testid="pref-updates-open"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /Не удалось проверить обновления\. Проверьте соединение и повторите\./);
    assert.equal(await exists('[data-testid="pref-update-retry"]'), true);
    await shot('09-settings-update-error.png');
    await click('[data-testid="pref-update-retry"]');
    assert.match(await text('[data-testid="pref-update-dialog"]'), /У вас последняя версия 1\.4\.12\./);
    assert.equal(await exists('[data-testid="pref-update-retry"]'), false);
  });

  await test('Источник обновлений в диалоге: Изменить… → сохранить новый HTTPS URL → Вернуть по умолчанию', async () => {
    await loadScenario('settings-small-dark'); await click('[data-testid="pref-updates-open"]');
    await click('[data-testid="pref-update-source-change"]'); assert.equal(await exists('[data-testid="pref-update-source-input"]'), true);
    const address = '[data-testid="pref-update-source-input"]';
    const check = '[data-testid="pref-update-source-check"]';
    const save = '[data-testid="pref-update-source-save"]';
    await setInput(address, 'https://updates.example.test/other');
    assert.match(await text('[data-testid="pref-update-source-error"]'),/без пути/);
    assert.ok(await disabled(save));
    await setInput(address,'https://mirror.example.test');
    await click(check);
    await click(check);
    assert.match(await text('[data-testid="pref-source-result"]'),/отменена/);
    await click(check);
    await page.waitFor(`document.querySelector('${save}').disabled===false`,4000);
    await shot('10-source-checked.png');
    await setInput(address,'https://other.example.test');
    assert.ok(await disabled(save));
    await click(check);
    await page.waitFor(`document.querySelector('${save}').disabled===false`,4000);
    await click(save);
    assert.ok((await text('[data-testid="pref-update-source"]')).includes('https://other.example.test'));
    await click('[data-testid="pref-update-source-reset"]');
    await click('[data-testid="pref-update-source-reset-confirm"]');
    assert.equal(await exists('[data-testid="pref-update-source-reset"]'), false);
    assert.match(await text('[data-testid="pref-update-source"]'), /Сайт обновлений.*https:\/\/updates\.example\.test\/miga.*Источник по умолчанию/s);
  });

  await test('UpdateNotice показывается во всех слотах с обновлением: Настройки, Туннель, Маршрутизация, Импорт/Экспорт', async () => {
    await loadScenario('settings-update-available-dark');
    assert.equal(await exists('[data-testid="pref-update-notice"]'), true);
    for (const section of ['tunnel', 'routes', 'exchange', 'preferences']) {
      await page.eval(`MigaDesign.win1412.navigate(${JSON.stringify(section)})`); await sleep(25);
      assert.equal(await exists('[data-testid="pref-update-notice"]'), true, 'notice missing in ' + section);
    }
    await page.eval(`MigaDesign.win1412.navigate('routes')`); await sleep(25);
    await click('[data-testid="pref-notice-close"]');
    for (const section of ['tunnel', 'routes', 'exchange', 'preferences']) {
      await page.eval(`MigaDesign.win1412.navigate(${JSON.stringify(section)})`); await sleep(25);
      assert.equal(await exists('[data-testid="pref-update-notice"]'), false, 'notice should be closed in ' + section);
    }
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер Настроек 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-settings-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  await page.close(); browser.child.kill();
}
