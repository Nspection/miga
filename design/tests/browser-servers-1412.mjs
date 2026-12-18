// Windows «Серверы» 1.4.12 UI checks: real CDP mouse clicks, row menus, VPS administration, dialogs.
// Run: node design/tests/browser-servers-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'servers');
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
const snapshot = () => page.eval(`MigaDesign.win1412.getState()`);
async function loadScenario(id) {
  await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`);
  await sleep(25);
}
async function click(selector) { await page.click(selector); await sleep(25); }
async function shot(name) { await page.screenshot(path.join(outDir, name)); return name; }
async function setInput(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('input not found: '+${js(selector)}); e.focus(); e.value=${js(value)}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(25);
}
async function setSelect(selector, value) { await setInput(selector, value); }
async function resetScroll() {
  await page.eval(`(() => { document.querySelectorAll('.w1412-servers-page,.w1412-sv-section,.w1412-clients-root,.w1412-inv-frame').forEach(e=>{ if(e.scrollTop) e.scrollTop=0; }); return true; })()`);
  await sleep(15);
}
async function dismissAlert() { if (await exists('[data-testid="tunnel-alert"]')) await click('[data-testid="tunnel-alert-close"]'); }
async function dismissNotice() { if (await exists('[data-testid="sv-notice"]')) await click('[data-testid="sv-notice-close"]'); }
async function menuItems(menuSelector) {
  return page.eval(`Array.from(document.querySelectorAll(${js(menuSelector + ' button')})).map(b=>b.textContent.trim())`);
}
async function pressEscape() { await page.key('Escape', 'Escape'); await sleep(25); }
const token = (extra) => 'MIGA-INVITE:' + JSON.stringify(Object.assign({
  name: 'Сервер из браузерного теста', host: '203.0.113.87', firstPort: 10000, lastPort: 15000,
  profileId: '1234567890abcdef1234567890abcdef', admin: false, deviceBound: false
}, extra || {}));
const packageToken = (rules) => 'MIGA-PACKAGE:' + JSON.stringify({
  version: 1, platform: 'windows', packageId: 'pkg-browser-test',
  servers: [Object.assign({ id: 'pkg-row', name: 'Пакет правил', host: '203.0.113.120', firstPort: 10000, lastPort: 15000 }, rules || {})]
});
async function completeImportPreview(target = 1000) {
  assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
  if (await exists('[data-testid="sv-import-target"]')) await setSelect('[data-testid="sv-import-target"]', String(target));
  await click('[data-testid="sv-import-review"]');
  assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), false);
  await click('[data-testid="sv-modal-confirm"]');
  await sleep(30);
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412 && !!document.querySelector('[data-testid="app-frame"]')`, 15000);

  await test('Мои серверы (dark): обе строки, чекбоксы, «Поделиться», «⋯»; меню открывается у каждой строки', async () => {
    await loadScenario('servers-dark');
    assert.equal(await text('[data-testid="servers-screen"] .w1412-page-title'), 'Серверы');
    assert.equal(await text('[data-testid="vpn-row-name-profile-stockholm"]'), 'Стокгольм · тест');
    assert.equal(await text('[data-testid="vpn-row-address-profile-stockholm"]'), '203.0.113.10 · Подключение не проверено');
    assert.equal(await text('[data-testid="vpn-row-name-profile-helsinki"]'), 'Хельсинки · тест');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-vpn-row').length`), 2);
    assert.equal(await disabled('[data-testid="vpn-row-share-profile-stockholm"]'), false);
    assert.equal(await disabled('[data-testid="vpn-row-share-profile-helsinki"]'), false);
    assert.equal(await page.eval(`document.querySelector('[data-testid="vpn-row-enabled-profile-stockholm"]').checked`), true);
    await shot('01-vpn-rows-dark.png');
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    assert.equal(await exists('[data-testid="vpn-menu-profile-stockholm"]'), true);
    assert.deepEqual(await menuItems('[data-testid="vpn-menu-profile-stockholm"]'), ['Переименовать…', 'Поделиться', 'Изменить приглашение…', 'Посмотреть правила маршрутизации', 'Открыть управление сервером', 'Удалить подключение с этого устройства']);
    await shot('02-vpn-row-menu-stockholm.png');
    await pressEscape();
    await click('[data-testid="vpn-row-menu-profile-helsinki"]');
    assert.equal(await exists('[data-testid="vpn-menu-profile-stockholm"]'), false);
    assert.equal(await exists('[data-testid="vpn-menu-profile-helsinki"]'), true);
    assert.deepEqual(await menuItems('[data-testid="vpn-menu-profile-helsinki"]'), ['Переименовать…', 'Поделиться', 'Изменить приглашение…', 'Посмотреть правила маршрутизации', 'Удалить подключение с этого устройства']);
    await shot('03-vpn-row-menu-helsinki.png');
    await click('.w1412-servers-title');
    assert.equal(await exists('[data-testid="vpn-menu-profile-helsinki"]'), false);
  });

  await test('Мои серверы: одноимённые строки различаются id и правами; меню первой открывает управление', async () => {
    await loadScenario('servers-same-name-dark');
    const names = await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-vpn-main .w1412-vpn-name')).map(e=>e.textContent.trim())`);
    assert.deepEqual(names, ['Одинаковый узел', 'Одинаковый узел']);
    assert.equal(await text('[data-testid="vpn-row-address-profile-same-1"]'), '203.0.113.10 · Подключение не проверено');
    assert.equal(await text('[data-testid="vpn-row-address-profile-same-2"]'), '203.0.113.10 · Подключение не проверено');
    await click('[data-testid="vpn-row-menu-profile-same-1"]');
    assert.equal((await menuItems('[data-testid="vpn-menu-profile-same-1"]')).includes('Открыть управление сервером'), true);
    await shot('04-same-name-menu-admin-only.png');
    await pressEscape();
    await click('[data-testid="vpn-row-menu-profile-same-2"]');
    assert.equal((await menuItems('[data-testid="vpn-menu-profile-same-2"]')).includes('Открыть управление сервером'), false);
    await shot('05-same-name-menu-shareable.png');
    await pressEscape();
    await click('[data-testid="vpn-row-menu-profile-same-1"]');
    await click('[data-testid="vpn-menu-profile-same-1"] [data-act="management"]');
    assert.equal(await attr('[data-testid="admin-card"]', 'data-card-id'), 'vps-same-ssh');
    assert.equal(await text('[data-testid="admin-card-title"]'), 'Одинаковый узел');
  });

  await test('Поделиться: localAdminOnly — disabled-команды и пояснение; обычный — copy/QR/save', async () => {
    await loadScenario('servers-same-name-dark');
    await click('[data-testid="vpn-row-share-profile-same-1"]');
    assert.equal(await text('[data-testid="sv-share-line"]'), 'Одинаковый узел · 203.0.113.10:10000–15000');
    assert.match(await text('[data-testid="sv-dialog"]'), /Доступ привязан к устройству\. Для другого устройства создайте новое приглашение\./);
    assert.equal(await disabled('[data-testid="sv-share-copy"]'), true);
    assert.equal(await disabled('[data-testid="sv-share-qr-button"]'), true);
    assert.equal(await disabled('[data-testid="sv-share-save"]'), true);
    await shot('06-share-local-admin-disabled.png');
    await click('[data-testid="sv-modal-cancel"]');
    await click('[data-testid="vpn-row-share-profile-same-2"]');
    const shareGeo = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const d=document.querySelector('[data-testid="sv-dialog"]').getBoundingClientRect(); const cs=getComputedStyle(document.querySelector('[data-testid="sv-dialog"]')); return {x:d.x-a.x,y:d.y-a.y,w:d.width,h:d.height,bg:cs.backgroundColor}; })()`);
    // Reference 5: the share window starts at desktop x=46, app frame at x=23.
    assert.equal(Math.round(shareGeo.x), 23); assert.equal(Math.round(shareGeo.y), 274); assert.equal(Math.round(shareGeo.w), 726); assert.equal(Math.round(shareGeo.h), 160);
    assert.equal(shareGeo.bg, 'rgb(32, 32, 32)');
    await click('.w1412-sv-share-caption button[aria-label="Закрыть"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    await click('[data-testid="vpn-row-share-profile-same-2"]');
    assert.match(await text('[data-testid="sv-dialog"]'), /QR, текст и файл \.miga передают доступ/);
    assert.equal(await disabled('[data-testid="sv-share-copy"]'), false);
    await click('[data-testid="sv-share-copy"]');
    assert.match(await text('[data-testid="sv-dialog-notice"]'), /VPN-приглашение скопировано/);
    await click('[data-testid="sv-share-qr-button"]');
    assert.equal(await exists('[data-testid="sv-share-qr"]'), true);
    assert.ok(await exists('[data-testid="sv-share-qr"] svg path'));
        await shot('07-share-regular-qr.png');
    await click('[data-testid="sv-share-save"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.match(await text('[data-testid="sv-notice"]'), /Экспорт \.miga.*Приглашение сохранено\./);
  });

  await test('Share → внутренний тестовый буфер и виртуальный файл: повторный импорт из «Добавить сервер»', async () => {
    await loadScenario('servers-same-name-dark');
    await click('[data-testid="vpn-row-share-profile-same-2"]');
    await click('[data-testid="sv-share-copy"]');
    const copied = await page.eval(`MigaDesign.win1412.getState().serversAdmin.clipboard`);
    assert.match(copied, /^MIGA-INVITE:\{/);
    assert.match(await text('[data-testid="sv-dialog-notice"]'), /VPN-приглашение скопировано\./);
    await shot('05b-share-copied-to-test-buffer.png');
    await click('[data-testid="sv-share-save"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.files.length`), 1);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.files[0].name`), 'miga-invitation.miga');
    // Re-import the copied invitation from the internal test buffer via «Добавить сервер → Ввести текст».
    await click('[data-testid="sv-add-server-button"]');
    await click('[data-testid="sv-add-text"]');
    assert.equal(await exists('[data-testid="sv-paste-buffer"]'), true);
    await click('[data-testid="sv-paste-buffer"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-invite-text"]').value`), copied);
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
    await completeImportPreview();
    assert.match((await snapshot()).serversAdmin.notice.text, /Настройки импортированы/);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), 3);
    // Re-import the saved virtual .miga through the file branch.
    await click('[data-testid="sv-add-server-button"]');
    await click('[data-testid="sv-add-file"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Открыть файл с данными MIGA или QR-кодом');
    assert.match(await text('[data-testid="sv-dialog"]'), /Файл miga-invitation\.miga/);
    assert.equal(await exists('[data-testid="sv-virtual-files"]'), true);
    assert.equal(await exists('[data-testid="sv-file-vfile-1"]'), true);
    await shot('05c-virtual-file-reimport-dialog.png');
    const before = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`);
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
    assert.equal(await exists('[data-testid="sv-import-target"]'), false, 'auto matching hides the target picker');
    await completeImportPreview();
    assert.match(await text('[data-testid="sv-notice"]'), /Конфигурация уже совпадает с файлом/);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), before); // the same access does not duplicate the profile
  });

  await test('Переименовать…: реальный ввод, отмена, пустое имя и успех с заголовком «изменено»', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-profile-stockholm"] .w1412-sv-vpn-main');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Переименовать сервер');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-dialog-input"]').value`), 'Стокгольм · тест');
    await shot('08-rename-vpn-dialog.png');
    await setInput('[data-testid="sv-dialog-input"]', 'Новое имя');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal(await text('[data-testid="vpn-row-name-profile-stockholm"]'), 'Стокгольм · тест');
    await click('[data-testid="vpn-row-profile-stockholm"] .w1412-sv-vpn-main');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal(await text('[data-testid="vpn-row-name-profile-stockholm"]'), 'Стокгольм · тест');
    await click('[data-testid="vpn-row-profile-stockholm"] .w1412-sv-vpn-main');
    await setInput('[data-testid="sv-dialog-input"]', 'Новый узел');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="vpn-row-name-profile-stockholm"]'), 'Новый узел');
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    await shot('09-vpn-renamed.png');
  });

  await test('Приглашение…: меню из трёх источников, пустой текст и ошибка, затем валидный текст', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    await click('[data-testid="vpn-menu-profile-stockholm"] [data-act="invitation"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Изменить приглашение');
    assert.equal(await text('[data-testid="sv-invite-source-file"]'), 'Открыть файл…');
    assert.equal(await text('[data-testid="sv-invite-source-text"]'), 'Вставить текст…');
    assert.equal(await text('[data-testid="sv-invite-source-qr"]'), 'Изображение QR…');
    await shot('10-invitation-source-menu.png');
    await click('[data-testid="sv-invite-source-text"]');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await shot('11-invitation-paste-dialog.png');
    await setInput('[data-testid="sv-invite-text"]', 'ошибка');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-error"]'), 'Проверьте текст приглашения. Вставьте его целиком (до 1 МиБ).');
    await setInput('[data-testid="sv-invite-text"]', token({}));
    await click('[data-testid="sv-modal-confirm"]');
    assert.match(await text('[data-testid="sv-dialog-notice"]'), /Приглашение сохранено, правила сохранены/);
    await shot('12-invitation-applied.png');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal((await snapshot()).tunnel.profiles[0].serverIp, '203.0.113.87');
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
  });

  await test('Удалить подключение: confirm, отмена и подтверждение; без управления — удаляет без диалога', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    await click('[data-testid="vpn-menu-profile-stockholm"] [data-act="remove"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), true);
    assert.match(await text('[data-testid="sv-confirm-message"]'), /Удалить подключение «Стокгольм · тест» с этого устройства\?/);
    assert.match(await text('[data-testid="sv-confirm-message"]'), /Текущий туннель изменится при применении конфигурации\./);
    await shot('13-remove-vpn-confirm.png');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await exists('[data-testid="vpn-row-profile-stockholm"]'), true);
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    await click('[data-testid="vpn-menu-profile-stockholm"] [data-act="remove"]');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="vpn-row-profile-stockholm"]'), false);
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-menu-profile-helsinki"]');
    await click('[data-testid="vpn-menu-profile-helsinki"] [data-act="remove"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal(await exists('[data-testid="vpn-row-profile-helsinki"]'), false);
  });

  await test('Посмотреть правила маршрутизации: живой экран КТ-4, выбранный профиль по id и возврат', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-menu-profile-helsinki"]');
    await click('[data-testid="vpn-menu-profile-helsinki"] [data-act="routes"]');
    assert.match(await text('[data-testid="rt-profile-scope"]'), /Хельсинки · тест/);
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-rt-row-name')).map(e=>e.textContent.trim())`), ['OpenAI', 'GoogleAI']);
    await shot('14-route-profile-preview.png');
    await click('[data-testid="rt-clear-focus"]');
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-rt-row-name')).map(e=>e.textContent.trim())`), ['Telegram', 'OpenAI', 'GoogleAI']);
    await click('[data-testid="nav-servers"]');
    assert.equal(await exists('[data-testid="vpn-servers"]'), true);
  });

  await test('Добавить сервер: диалог из четырёх способов; «Новый сервер» → редактор VPS; пустой Save → alert', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="sv-add-server-button"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Добавить сервер');
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-source')).map(e=>e.textContent.trim())`), ['Новый сервер', 'Из файла', 'Ввести текст', 'Добавить по QR']);
    await shot('15-add-server-methods.png');
    await click('[data-testid="sv-add-new"]');
    assert.equal(await exists('[data-testid="admin-card"][data-draft="true"]'), true);
    await shot('16-admin-add-draft.png');
    await click('[data-testid="sv-admin-save"]');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Укажите адрес сервера и пользователя SSH.');
    await dismissAlert();
    await setInput('[data-testid="sv-draft-name"]', 'Новый VPS');
    await setInput('[data-testid="sv-draft-host"]', '203.0.113.201');
    await setInput('[data-testid="sv-draft-user"]', 'root');
    await setInput('[data-testid="sv-draft-password"]', 'synthetic');
    await click('[data-testid="sv-admin-save"]');
    assert.equal(await text('[data-testid="admin-card-title"]'), 'Новый VPS');
    assert.equal((await snapshot()).serversAdmin.records.some((r) => r.displayName === 'Новый VPS'), true);
    await shot('17-admin-added.png');
  });

  await test('Заголовок «Серверы» и карточка списка: отступы/оформление по XAML; заполненное и пустое состояния', async () => {
    await loadScenario('servers-dark');
    const m = await page.eval(`(() => {
      const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const q=s=>{ const e=document.querySelector(s); if(!e) return null; const r=e.getBoundingClientRect(); const c=getComputedStyle(e); return {x:r.x-a.x,y:r.y-a.y,w:r.width,h:r.height,font:c.fontSize,weight:c.fontWeight,radius:c.borderRadius,padding:c.padding,bg:c.backgroundColor}; };
      return {heading:q('.w1412-servers-heading'), title:q('.w1412-servers-title'), tabs:q('.w1412-page-tabs'), body:q('.w1412-servers-body'), add:q('[data-testid="sv-add-server-button"]'), row:q('[data-testid="vpn-row-profile-stockholm"]'), avatar:q('[data-testid="vpn-row-profile-stockholm"] .w1412-vpn-avatar'), name:q('[data-testid="vpn-row-name-profile-stockholm"]'), share:q('[data-testid="vpn-row-share-profile-stockholm"]'), dots:q('[data-testid="vpn-row-menu-profile-stockholm"]'), check:q('[data-testid="vpn-row-enabled-profile-stockholm"]')};
    })()`);
    const near = (a, b, why) => assert.ok(Math.abs(a - b) <= 0.7, `${why}: ${a} != ${b}`);
    near(m.heading.x, 194, 'heading x'); near(m.heading.y, 54, 'heading y'); near(m.heading.w, 766, 'heading w'); near(m.heading.h, 44, 'heading min-height');
    near(m.title.x, 194, 'title x'); near(m.title.y, 54, 'title y'); near(m.title.h, 44, 'title min-height');
    assert.equal(m.title.font, '23px'); assert.equal(m.title.weight, '700');
    near(m.tabs.x, 194, 'tabs x'); near(m.tabs.y, 114, 'tabs y'); near(m.tabs.w, 766, 'tabs w');
    near(m.body.x, 194, 'list-card x'); near(m.body.w, 766, 'list-card w');
    assert.equal(m.body.radius, '12px'); assert.equal(m.body.padding, '16px'); assert.equal(m.body.bg, 'rgb(44, 44, 44)');
    near(m.add.x, 211, 'add x'); near(m.add.w, 134.3, 'add width'); near(m.add.h, 36, 'add height'); assert.equal(m.add.radius, '7px');
    // Reference 3: the corresponding points in the first and second rows are 71px apart.
    near(m.row.h, 71, 'row height'); near(m.avatar.w, 40, 'initial width'); near(m.avatar.h, 40, 'initial height'); assert.equal(m.avatar.radius, '12px'); assert.equal(m.avatar.font, '18px');
    assert.equal(m.name.weight, '700'); assert.equal(m.name.font, '14px');
    // Reference 3: Share spans x=811..909, the checkbox x=721..740.
    near(m.share.h, 36, 'share height'); near(m.share.w, 99, 'share width'); near(m.dots.w, 48, 'dots width'); near(m.check.w, 20, 'checkbox size');
    await shot('49-vpn-layout-dark.png');
    await loadScenario('servers-empty-vpn-dark');
    assert.equal(await text('[data-testid="sv-vpn-empty"]'), 'Нет VPN-профилей. Добавьте сервер по приглашению.');
    assert.equal(await exists('.w1412-vpn-row'), false); assert.equal(await exists('[data-testid="sv-vpn-list"]'), false);
    const empty = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="sv-vpn-empty"]').getBoundingClientRect(); const b=document.querySelector('[data-testid="sv-add-server-button"]').getBoundingClientRect(); return {x:e.x-a.x,y:e.y-a.y,w:e.width,addBottom:b.bottom-a.y}; })()`);
    near(empty.x, 211, 'empty x'); assert.ok(empty.y >= empty.addBottom - 0.5, 'empty sits below the Add server button'); near(empty.w, 732, 'empty width');
    await shot('50-vpn-empty-dark.png');
    await page.eval(`MigaDesign.win1412.setTheme('light')`); await sleep(30);
    assert.equal(await page.eval(`getComputedStyle(document.querySelector('.w1412-servers-body')).backgroundColor`), 'rgb(255, 255, 255)');
    await shot('51-vpn-empty-light.png');
    await loadScenario('servers-admin-list-dark');
    const adm = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const q=s=>{const e=document.querySelector(s); if(!e) return null; const r=e.getBoundingClientRect(); return {x:r.x-a.x,y:r.y-a.y,w:r.width,h:r.height};}; const b=document.querySelector('.w1412-servers-body').getBoundingClientRect(); return {title:q('.w1412-servers-title'),back:q('[data-testid="servers-back-to-my-servers"]'),bx:b.x-a.x,by:b.y-a.y,bw:b.width,bg:getComputedStyle(document.querySelector('.w1412-servers-body')).backgroundColor}; })()`);
    assert.ok(adm.back, 'BackToMyServers is visible while ManagedServersPane is in list view');
    near(adm.back.x, 194, 'back x'); near(adm.back.y, 57, 'back y'); near(adm.back.w, 88, 'Back min-width'); near(adm.back.h, 38, 'Back height');
    near(adm.title.x, 298, 'admin title x after Back button (24 + 88 + 16)'); near(adm.title.y, 54, 'admin title y'); near(adm.bx, 170, 'admin body x'); near(adm.bw, 814, 'admin body width (popup-list has no reserved scrollbar width)'); assert.equal(adm.bg, 'rgba(0, 0, 0, 0)');
    await click('[data-testid="servers-back-to-my-servers"]');
    assert.equal((await snapshot()).serversTab, 'vpn');
    assert.equal(await exists('[data-testid="servers-back-to-my-servers"]'), false);
    await click('[data-testid="servers-tab-admin"]');
    assert.equal((await snapshot()).adminView, 'list');
    assert.equal(await exists('[data-testid="servers-back-to-my-servers"]'), true);
    await loadScenario('admin-card-dark');
    assert.equal(await exists('.w1412-servers-heading'), false);
    assert.equal(await exists('.w1412-page-tabs'), false);
    assert.equal(await exists('[data-testid="servers-back-to-my-servers"]'), false);
    assert.equal(await exists('[data-testid="admin-card"]'), true);
    // Minimum window size: heading, BackToMyServers and tabs remain inside the app, no horizontal overflow.
    await loadScenario('servers-admin-list-dark');
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.viewport={width:839,height:522}; MigaDesign.win1412.setTheme('dark'); return true; })()`);
    await sleep(30);
    const narrow = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const p=document.querySelector('[data-testid="servers-screen"]'); const q=s=>{const e=document.querySelector(s); if(!e) return null; const r=e.getBoundingClientRect(); return {x:r.x-a.x,y:r.y-a.y,w:r.width,h:r.height,right:r.right-a.x,bottom:r.bottom-a.y};}; return {app:q('[data-testid="app-frame"]'), heading:q('.w1412-servers-heading'), back:q('[data-testid="servers-back-to-my-servers"]'), tabs:q('.w1412-page-tabs'), scrollW:p.scrollWidth, clientW:p.clientWidth}; })()`);
    assert.equal(narrow.app.w, 839); assert.equal(narrow.app.h, 522);
    assert.ok(narrow.heading && narrow.heading.right <= narrow.app.w + 0.5 && narrow.heading.bottom <= narrow.app.h + 0.5);
    assert.ok(narrow.back && narrow.back.right <= narrow.heading.right + 0.5);
    assert.ok(narrow.tabs && narrow.tabs.right <= narrow.app.w + 0.5);
    assert.equal(narrow.scrollW <= narrow.clientW + 1, true);
    await shot('78-narrow-admin-list.png');
  });

  await test('Эталонный список Администрирования: 3 строки, выбранная строка, стрелки и отдельная строка импорта портов', async () => {
    await loadScenario('servers-admin-ref-dark');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row').length`), 3);
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-admin-row-name')).map(e=>e.textContent.trim())`), ['Север', 'Юг', 'Запад']);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-chevron').length`), 3);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row.is-selected').length`), 1);
    assert.equal(await text('[data-testid="admin-row-ref-north"] .w1412-sv-admin-row-note'), '203.0.113.10 · SSH владельца');
    assert.equal(await text('[data-testid="admin-row-ref-south"] .w1412-sv-admin-row-note'), '198.51.100.24 · Нет подключения');
    assert.match(await text('[data-testid="sv-admin-port-import"]'), /Импорт обновления портов.*Подписанный пакет \.miga-ports/);
    await shot('88-admin-reference-list.png');
  });

  await test('Меню ⋯ — отдельный слой выше окна: выходит за рамку приложения и не обрезано, ширина как в эталоне', async () => {
    await loadScenario('servers-admin-ref-dark');
    await click('[data-testid="admin-row-menu-ref-north"]');
    let m = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const t=document.querySelector('[data-testid="admin-row-menu-ref-north"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="admin-menu-ref-north"]'); const r=e.getBoundingClientRect(); return {left:r.x-a.x,top:r.y-a.y,w:r.width,right:r.right-a.x,appW:a.width,parent:e.parentElement.className,clippedWind:e.closest('.w1412-window')!==null,triggerLeft:t.x-a.x}; })()`);
    assert.equal(await exists('[data-testid="admin-menu-ref-north"]'), true);
    assert.equal(m.parent.includes('w1412-sv-menu-layer'), true); assert.equal(m.clippedWind, false);
    // Reference 2: the complete popup includes x=902..1230 on the desktop.
    assert.ok(m.right > m.appW + 50, 'меню выходит за правую рамку app-frame'); assert.equal(Math.round(m.w), 329); assert.ok(m.left < m.triggerLeft, 'anchored at the ⋯ button when viewport allows, clamped when not');
    await page.screenshotFull(path.join(outDir, '89-admin-menu-outside.png'));
    await pressEscape();
    assert.equal(await exists('[data-testid="admin-menu-ref-north"]'), false);
    await loadScenario('servers-dark'); await click('[data-testid="vpn-row-menu-profile-helsinki"]');
    m = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="vpn-menu-profile-helsinki"]'); const r=e.getBoundingClientRect(); return {right:r.right-a.x,appW:a.width,w:r.width,h:r.height,count:e.querySelectorAll('button').length,white:e.querySelector('button').claim?e.querySelector('button').style.whiteSpace:getComputedStyle(e.querySelector('button')).whiteSpace,parent:e.parentElement.className,clippedWind:e.closest('.w1412-window')!==null}; })()`);
    // Reference 4: x=918..1324, including the one-pixel border.
    assert.ok(m.right > m.appW + 50); assert.equal(Math.round(m.w), 407); assert.equal(m.count, 5); assert.equal(m.white, 'nowrap'); assert.equal(m.parent.includes('w1412-sv-menu-layer-vpn'), true); assert.equal(m.clippedWind, false);
    await page.screenshotFull(path.join(outDir, '90-vpn-menu-outside.png'));
  });

  await test('Скроллбар списка в dark/light — не белая полоса; нижние команды доступны прокруткой', async () => {
    await loadScenario('admin-card-dark');
    const bar = await page.eval(`(() => { const p=document.querySelector('[data-testid="servers-screen"]'); const cs=getComputedStyle(p); const track=getComputedStyle(p,'::-webkit-scrollbar-track').backgroundColor; const thumb=getComputedStyle(p,'::-webkit-scrollbar-thumb').backgroundColor; return {track, thumb, color:cs.scrollbarColor, scrollH:p.scrollHeight, clientH:p.clientHeight}; })()`);
    assert.equal(bar.track, 'rgb(32, 32, 32)'); // not the white OS default in dark theme
    assert.equal(bar.color, 'rgb(154, 154, 154) rgb(32, 32, 32)');
    await click('[data-testid="admin-extras"] summary');
    const after = await page.eval(`(() => { const p=document.querySelector('[data-testid="servers-screen"]'); return {scrollH:p.scrollHeight, clientH:p.clientHeight}; })()`);
    assert.equal(after.scrollH > after.clientH, true);
    await page.eval(`document.querySelector('[data-testid="servers-screen"]').scrollTop = 9999`); await sleep(30);
    const bottom = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); const e=document.querySelector('[data-testid="admin-replace-invite"]'); if(!e) return null; e.scrollIntoView({block:'center'}); const r=e.getBoundingClientRect(); return {top:r.top-a.top,bottom:r.bottom-a.top,viewport:a.height}; })()`);
    assert.ok(bottom && bottom.bottom <= bottom.viewport + 0.5 && bottom.top >= 0, 'нижняя команда доступна в видимой области после прокрутки');
    await click('[data-testid="admin-replace-invite"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), true);
    await click('[data-testid="sv-modal-cancel"]');
    await loadScenario('admin-card-dark');
    await page.eval(`MigaDesign.win1412.setTheme('light')`); await sleep(30);
    const lightTrack = await page.eval(`getComputedStyle(document.querySelector('[data-testid="servers-screen"]'),'::-webkit-scrollbar-track').backgroundColor`);
    assert.equal(lightTrack, 'rgb(243, 243, 243)');
    await shot('68-light-scrollbar-and-card.png');
  });

  await test('Добавить сервер → Ввести текст: disabled Продолжить, Назад, ошибка, preview .miga, успех', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="sv-add-server-button"]');
    await click('[data-testid="sv-add-text"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Добавить сервер');
    assert.equal(await exists('[data-testid="sv-invite-text"]'), true);
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await shot('52-add-server-text-empty.png');
    await click('[data-testid="sv-add-back"]');
    assert.equal(await exists('[data-testid="sv-add-file"]'), true);
    await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', 'не приглашение');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), false);
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-error"]'), 'Проверьте текст приглашения. Вставьте его целиком (до 1 МиБ).');
    await shot('53-add-server-text-error.png');
    const unique = token({ name: 'Сервер из текста', host: '203.0.113.88', profileId: 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa' });
    await setInput('[data-testid="sv-invite-text"]', unique);
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
    assert.equal(await exists('[data-testid="sv-import-preview"]'), true);
    assert.match(await text('[data-testid="sv-import-summary"]'), /Серверов: 1 · пакет windows/);
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await shot('54-add-server-preview.png');
    await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-warning"]'), /Выберите цели для оставшихся строк и снова откройте предпросмотр\./);
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), 2);
    await setSelect('[data-testid="sv-import-target"]', '1000');
    await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-details"]'), /Добавить сервер «Сервер из текста»/);
    await shot('55-import-preview-ready.png');
    await click('[data-testid="sv-modal-confirm"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Настройки импортированы\. Чтобы записать их, нажмите «Применить изменения»\./);
    assert.equal(await exists('[data-testid="vpn-row-profile-import-1"]'), true);
    assert.equal(await text('[data-testid="vpn-row-name-profile-import-1"]'), 'Сервер из текста');
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    // The same imported profile is visible in the Tunnel selector on the other screen.
    await click('[data-testid="nav-tunnel"]');
    await click('[data-testid="tunnel-profile-card"]');
    assert.equal(await exists('[data-testid="tunnel-profile-option-profile-import-1"]'), true);
    assert.match(await text('[data-testid="tunnel-profile-option-profile-import-1"]'), /Сервер из текста/);
    await pressEscape();
  });

  await test('PreviewImport: цель, повторный предпросмотр после смены режима/сопоставления, отмена, тёмное окно', async () => {
    await loadScenario('servers-dark');
    const importToken = token({ name: 'Цель тёмного preview', host: '203.0.113.55', profileId: 'cccccccccccccccccccccccccccccccc' });
    await click('[data-testid="sv-add-server-button"]');
    await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', importToken);
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
    const dark = await page.eval(`(() => { const d=document.querySelector('[data-testid="sv-dialog"]'); const s=document.querySelector('[data-testid="sv-import-mode"]'); const t=document.querySelector('[data-testid="sv-import-target"]'); const cs=getComputedStyle(d); return {bg:cs.backgroundColor,color:cs.color,selectBg:getComputedStyle(s).backgroundColor, target:!!t}; })()`);
    assert.equal(dark.bg, 'rgb(32, 32, 32)'); assert.equal(dark.color, 'rgb(242, 242, 242)'); assert.equal(dark.selectBg, 'rgb(45, 45, 45)'); assert.equal(dark.target, true);
    await shot('79-import-preview-dark.png');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-warning"]'), /Выберите цели для оставшихся строк и снова откройте предпросмотр\./);
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), 2);
    await setSelect('[data-testid="sv-import-target"]', '1000');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true); // выбор цели инвалидирует preview
    await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-details"]'), /Добавить сервер «Цель тёмного preview»/);
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), false);
    await setSelect('[data-testid="sv-import-mode"]', '1');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-details"]'), /Добавить VPN-доступ «Цель тёмного preview»/);
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), false);
    await setSelect('[data-testid="sv-import-mode"]', '0');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await setSelect('[data-testid="sv-import-matching"]', '1');
    await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-details"]'), /Добавить VPN-доступ «Цель тёмного preview»/);
    await setSelect('[data-testid="sv-import-matching"]', '0');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await click('[data-testid="sv-import-review"]');
    await shot('80-import-preview-reviewed.png');
    await click('[data-testid="sv-modal-confirm"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Настройки импортированы/);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), 3);
    // Cancel with an explicitly chosen local target changes nothing.
    await loadScenario('servers-dark');
    const originalProfileId = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].profileId`);
    await click('[data-testid="sv-add-server-button"]'); await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', importToken); await click('[data-testid="sv-modal-confirm"]');
    await setSelect('[data-testid="sv-import-target"]', '0'); await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-details"]'), /Приглашение для «Стокгольм · тест»: сохраняется текущий доступ\./);
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), 2);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].profileId`), originalProfileId);
    // Choosing the existing local target with different credentials preserves the saved access (PlanAsync skip).
    await click('[data-testid="sv-add-server-button"]'); await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', importToken); await click('[data-testid="sv-modal-confirm"]');
    await setSelect('[data-testid="sv-import-target"]', '0'); await click('[data-testid="sv-import-review"]');
    await click('[data-testid="sv-modal-confirm"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Конфигурация уже совпадает с файлом/);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`), 2);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[0].profileId`), originalProfileId);
  });

  await test('Пакет правил: «Дополнить» и «Заменить» дают разные правила, реквизиты профиля сохраняются', async () => {
    const rules = { apps: ['Telegram.exe'], domains: ['new.example'], ips: ['203.0.113.0-203.0.113.5'] };
    const setup = async () => {
      await loadScenario('servers-dark');
      await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.tunnel.profiles[0].manualRules={apps:['Old.exe'],domains:['old.example'],ips:['198.51.100.9']}; s.tunnel.profiles[0].manualRuleCount=3; s.tunnel.profiles[1].manualRules={apps:['Other.exe'],domains:[],ips:[]}; return true; })()`);
      return page.eval(`(() => { const p=MigaDesign.win1412.getState().tunnel.profiles[0]; return JSON.stringify({id:p.id,profileId:p.profileId,serverIp:p.serverIp,controlPortsStart:p.controlPortsStart,controlPortsEnd:p.controlPortsEnd,enabled:p.enabled,requiresInvitation:p.requiresInvitation,localAdminOnly:p.localAdminOnly,hasAdministrativeAccess:p.hasAdministrativeAccess,hiddenFromRoutes:p.hiddenFromRoutes}); })()`);
    };
    const before0 = await setup();
    await click('[data-testid="sv-add-server-button"]'); await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', packageToken(rules)); await click('[data-testid="sv-modal-confirm"]');
    await setSelect('[data-testid="sv-import-target"]', '0'); await click('[data-testid="sv-import-review"]');
    assert.match(await text('[data-testid="sv-import-details"]'), /Добавить маршрут Telegram\.exe через «Стокгольм · тест»\./);
    assert.doesNotMatch(await text('[data-testid="sv-import-details"]'), /Удалить Old\.exe/);
    await shot('86-rules-package-append-preview.png');
    await click('[data-testid="sv-modal-confirm"]');
    let res = await page.eval(`(() => { const p=MigaDesign.win1412.getState().tunnel.profiles[0]; return {rules:p.manualRules, header:JSON.stringify({id:p.id,profileId:p.profileId,serverIp:p.serverIp,controlPortsStart:p.controlPortsStart,controlPortsEnd:p.controlPortsEnd,enabled:p.enabled,requiresInvitation:p.requiresInvitation,localAdminOnly:p.localAdminOnly,hasAdministrativeAccess:p.hasAdministrativeAccess,hiddenFromRoutes:p.hiddenFromRoutes}), other:MigaDesign.win1412.getState().tunnel.profiles[1].manualRules.apps[0]}; })()`);
    assert.deepEqual(res.rules, { apps: ['Old.exe', 'Telegram.exe'], domains: ['old.example', 'new.example'], ips: ['198.51.100.9', '203.0.113.0-203.0.113.5'] });
    assert.equal(res.header, before0); assert.equal(res.other, 'Other.exe');

    const before1 = await setup();
    await click('[data-testid="sv-add-server-button"]'); await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', packageToken(rules)); await click('[data-testid="sv-modal-confirm"]');
    await setSelect('[data-testid="sv-import-mode"]', '1'); await setSelect('[data-testid="sv-import-target"]', '0'); await click('[data-testid="sv-import-review"]');
    const details = await text('[data-testid="sv-import-details"]');
    assert.match(details, /Удалить Old\.exe → «Стокгольм · тест»/); assert.match(details, /Удалить old\.example → «Стокгольм · тест»/);
    await shot('87-rules-package-replace-preview.png');
    await click('[data-testid="sv-modal-confirm"]');
    res = await page.eval(`(() => { const p=MigaDesign.win1412.getState().tunnel.profiles[0]; return {rules:p.manualRules, header:JSON.stringify({id:p.id,profileId:p.profileId,serverIp:p.serverIp,controlPortsStart:p.controlPortsStart,controlPortsEnd:p.controlPortsEnd,enabled:p.enabled,requiresInvitation:p.requiresInvitation,localAdminOnly:p.localAdminOnly,hasAdministrativeAccess:p.hasAdministrativeAccess,hiddenFromRoutes:p.hiddenFromRoutes}), other:MigaDesign.win1412.getState().tunnel.profiles[1].manualRules.apps[0]}; })()`);
    assert.deepEqual(res.rules, rules); assert.equal(res.header, before1); assert.equal(res.other, 'Other.exe');
  });

  await test('Добавить по QR: MigaQrScanWindow — камера недоступна, открыть изображение → QR-импорт', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="sv-add-server-button"]');
    await click('[data-testid="sv-add-qr"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Считать QR-код');
    assert.match(await text('[data-testid="sv-dialog"]'), /Наведите камеру на QR-код VPN-приглашения MIGA либо откройте изображение QR-кода\./);
    assert.equal(await text('[data-testid="sv-qr-camera"]'), 'Считать с камеры');
    assert.equal(await text('[data-testid="sv-qr-open"]'), 'Открыть изображение…');
    await shot('56-qr-scan-dialog.png');
    await click('[data-testid="sv-qr-camera"]');
    assert.match(await text('[data-testid="sv-dialog-notice"]'), /Сканирование QR-кода.*Камера недоступна\. Откройте изображение QR-кода\./);
    await click('[data-testid="sv-qr-open"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Открыть изображение QR-кода');
    await shot('57-qr-image-preview.png');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
    await completeImportPreview();
    assert.match((await snapshot()).serversAdmin.notice.text, /Настройки импортированы/);
    assert.equal(await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-vpn-main .w1412-vpn-name')).some(e=>e.textContent.trim()==='Сервер из QR')`), true);
  });

  await test('Флажок «Активен»: отражение в Туннеле; оба выключены → «Добавить сервер»; возврат', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-enabled-profile-stockholm"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="vpn-row-enabled-profile-stockholm"]').checked`), false);
    assert.equal((await snapshot()).tunnel.profiles[0].enabled, false);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    await shot('58-vpn-checkbox-off.png');
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Настройки туннелирования ожидают применения');
    assert.equal(await text('[data-testid="tunnel-profile-name"]'), 'Хельсинки · тест');
    await shot('59-tunnel-after-disable-primary.png');
    await click('[data-testid="nav-servers"]');
    await click('[data-testid="vpn-row-enabled-profile-helsinki"]');
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await exists('[data-testid="tunnel-add"]'), true);
    assert.equal(await exists('[data-testid="tunnel-circle"]'), false);
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Добавьте сервер для подключения');
    await shot('60-tunnel-no-active-servers.png');
    await click('[data-testid="nav-servers"]');
    await click('[data-testid="vpn-row-enabled-profile-helsinki"]');
    await click('[data-testid="vpn-row-enabled-profile-stockholm"]');
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await text('[data-testid="tunnel-status"]'), 'Подключено · Трафик по правилам');
    assert.equal(await text('[data-testid="tunnel-profile-name"]'), 'Стокгольм · тест');
    assert.equal((await snapshot()).tunnel.profiles.every((p) => p.enabled), true);
  });

  await test('Флажок «Активен» в режиме списков: конфликт — alert «Конфликты маршрутов», сервер остаётся выключен', async () => {
    await loadScenario('tunnel-lists-split-dark');
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.tunnel.profiles[1].enabled=false; s.tunnel.profiles[1].listBindings['list-main']=true; MigaDesign.win1412.navigate('servers'); return true; })()`);
    await sleep(30);
    await click('[data-testid="vpn-row-enabled-profile-list-2"]');
    assert.equal(await exists('[data-testid="tunnel-alert"]'), true);
    assert.equal(await text('[data-testid="tunnel-alert-title"]'), 'Конфликты маршрутов');
    assert.match(await text('[data-testid="tunnel-alert-message"]'), /^Сервер «Список · резерв» остался выключенным\. Откройте «Маршрутизация» и отключите конфликтующие списки\./);
    assert.match(await text('[data-testid="tunnel-alert-message"]'), /Список может быть активен только на одном включённом сервере\./);
    assert.equal((await snapshot()).tunnel.profiles[1].enabled, false);
    await shot('61-active-conflict-alert.png');
  });

  await test('RulePlan при активации: приложения, домен+поддомен, IP-диапазоны, общий список; отказ атомарен', async () => {
    const cases = [
      ['tunnel-rules-process-dark', 'Telegram.exe — Стокгольм · тест, Хельсинки · тест', '81-ruleplan-process.png'],
      ['tunnel-rules-domain-dark', 'example.org — Стокгольм · тест, Хельсинки · тест', '82-ruleplan-domain.png'],
      ['tunnel-rules-ip-dark', '203.0.113.10-203.0.113.15 — Хельсинки · тест, Стокгольм · тест', '83-ruleplan-ip.png'],
      ['tunnel-rules-list-dark', 'Проверьте назначения списков. Список может быть активен только на одном включённом сервере.', '84-ruleplan-list.png']
    ];
    for (const [id, fragment, shotName] of cases) {
      await loadScenario(id);
      await page.eval(`MigaDesign.win1412.navigate('servers')`); await sleep(25);
      const before = await page.eval(`JSON.stringify(MigaDesign.win1412.getState().tunnel)`);
      const pid = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[1].id`);
      await click(`[data-testid="vpn-row-enabled-${pid}"]`);
      assert.equal(await exists('[data-testid="tunnel-alert"]'), true);
      assert.equal(await text('[data-testid="tunnel-alert-title"]'), 'Конфликты маршрутов');
      const message = await text('[data-testid="tunnel-alert-message"]');
      assert.match(message, /остался выключенным\. Откройте «Маршрутизация» и отключите конфликтующие списки\./);
      assert.ok(message.includes(fragment), `${id}: ${message}`);
      if (id !== 'tunnel-rules-list-dark') assert.ok(message.includes('Разрешите пересечения маршрутов перед применением.'));
      assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[1].enabled`), false);
      assert.equal(await page.eval(`JSON.stringify(MigaDesign.win1412.getState().tunnel)`), before, `${id}: состояние не должно меняться после отказа`);
      await shot(shotName);
    }
    await loadScenario('tunnel-rules-valid-dark');
    await page.eval(`MigaDesign.win1412.navigate('servers')`); await sleep(25);
    const pid = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[1].id`);
    await click(`[data-testid="vpn-row-enabled-${pid}"]`);
    assert.equal(await exists('[data-testid="tunnel-alert"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profiles[1].enabled`), true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().tunnel.profileEdits`), true);
    await shot('85-ruleplan-valid-enabled.png');
  });

  await test('Пустой Туннель → «Добавить сервер»: тот же общий сценарий; отмена и успешный профиль на обоих экранах', async () => {
    await loadScenario('tunnel-empty-dark');
    assert.equal(await exists('[data-testid="tunnel-add"]'), true);
    const before = await page.eval(`MigaDesign.win1412.getState().tunnel.profiles.length`);
    await click('[data-testid="tunnel-add"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Добавить сервер');
    assert.equal(await exists('[data-testid="boundary-dialog"]'), false);
    assert.equal((await snapshot()).section, 'tunnel');
    await shot('62-tunnel-add-server-dialog.png');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal((await snapshot()).tunnel.profiles.length, before);
    assert.equal(await exists('[data-testid="tunnel-add"]'), true);
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA');
    // Successful text import via the very same add-server scenario.
    await click('[data-testid="tunnel-add"]');
    await click('[data-testid="sv-add-text"]');
    await setInput('[data-testid="sv-invite-text"]', token({ name: 'Профиль из Туннеля', host: '203.0.113.99', profileId: 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb' }));
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт .miga');
    await completeImportPreview();
    assert.match((await snapshot()).serversAdmin.notice.text, /Настройки импортированы/);
    assert.equal((await snapshot()).tunnel.profiles.length, before + 1);
    assert.equal((await snapshot()).section, 'tunnel');
    assert.equal(await exists('[data-testid="tunnel-circle"]'), true);
    assert.equal(await text('[data-testid="tunnel-profile-name"]'), 'Профиль из Туннеля');
    assert.equal(await text('[data-testid="win1412-window-title"]'), 'MIGA (изменено)');
    await shot('63-tunnel-after-add-server.png');
    await click('[data-testid="nav-servers"]');
    assert.equal(await exists('[data-testid="vpn-row-profile-import-1"]'), true);
    assert.equal(await text('[data-testid="vpn-row-name-profile-import-1"]'), 'Профиль из Туннеля');
    await shot('64-my-servers-after-tunnel-add.png');
    // The same modal is also the entry point to the admin VPS draft.
    await loadScenario('tunnel-empty-dark');
    await click('[data-testid="tunnel-add"]');
    await click('[data-testid="sv-add-new"]');
    assert.equal(await exists('[data-testid="admin-card"][data-draft="true"]'), true);
    assert.equal((await snapshot()).serversTab, 'admin');
    await shot('65-tunnel-add-new-server-draft.png');
  });

  await test('Администрирование: список VPS, меню строки, карточка и «Дополнительные действия»', async () => {
    await loadScenario('servers-admin-list-dark');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row').length`), 3);
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-admin-row-name')).map(e=>e.textContent.trim())`), ['Север', 'Юг', 'Запад']);
    await shot('18-admin-list-dark.png');
    await click('[data-testid="admin-row-menu-vps-north"]');
    assert.deepEqual(await menuItems('[data-testid="admin-menu-vps-north"]'), ['Открыть управление', 'Переименовать', 'Удалить из администрирования']);
    await shot('19-admin-list-row-menu.png');
    await click('[data-testid="admin-menu-vps-north"] [data-act="open"]');
    assert.equal(await attr('[data-testid="admin-card"]', 'data-card-id'), 'vps-north');
    assert.equal(await text('[data-testid="admin-card-title"]'), 'Север');
    assert.equal(await text('[data-testid="admin-card-channel"]'), 'SSH · Ключ проверен · 1.4.12');
    assert.match(await text('[data-testid="admin-owner-summary"]'), /root@203\.0\.113\.10:22 · нет сеанса/);
    assert.equal(await disabled('[data-testid="admin-open-site"]'), true);
    await shot('20-admin-card-dark.png');
    await click('[data-testid="admin-extras"] summary');
    await shot('21-admin-card-extras.png');
    assert.equal(await exists('[data-testid="admin-import-ports"]'), true);
    assert.equal(await exists('[data-testid="admin-replace-invite"]'), true);
    assert.match(await text('[data-testid="admin-extras"]'), /При замене приглашения администратора VPN и маршруты сохранятся\./);
  });

  await test('Администрирование: два одноимённых VPS различаются id; меню «по SSH» и «по MIGA» открывают разные карточки', async () => {
    await loadScenario('servers-admin-same-name-dark');
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-admin-row-name')).map(e=>e.textContent.trim())`), ['Одинаковый узел', 'Одинаковый узел']);
    await click('[data-testid="admin-row-menu-vps-same-ssh"]');
    assert.deepEqual(await menuItems('[data-testid="admin-menu-vps-same-ssh"]'), ['Открыть управление по SSH', 'Открыть управление по MIGA', 'Переименовать', 'Удалить из администрирования']);
    await shot('22-admin-same-name-menu.png');
    await click('[data-testid="admin-menu-vps-same-ssh"] [data-act="open-miga"]');
    assert.equal(await attr('[data-testid="admin-card"]', 'data-card-id'), 'vps-same-vpn');
    assert.equal(await text('[data-testid="admin-card-channel"]'), 'По приглашению · Администратор');
    assert.equal(await text('[data-testid="admin-ssh-toggle"]'), 'Подключиться по SSH');
    assert.equal(await disabled('[data-testid="admin-ssh-toggle"]'), false, 'OwnerAction на VPN-only ведёт в штатный AddOwner_Click, а не disabled');
    await shot('23-admin-same-name-vpn-card.png');
    await click('[data-testid="admin-card-back"]');
    await click('[data-testid="admin-row-vps-same-ssh"] .w1412-sv-admin-open');
    assert.equal(await attr('[data-testid="admin-card"]', 'data-card-id'), 'vps-same-ssh');
    await shot('24-admin-same-name-ssh-card.png');
  });

  await test('Администрирование: переименование с ошибкой >40, затем успех; удаление с чекбоксами', async () => {
    await loadScenario('servers-admin-list-dark');
    await click('[data-testid="admin-row-menu-vps-north"]');
    await click('[data-testid="admin-menu-vps-north"] [data-act="rename"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Переименовать');
    await shot('25-admin-rename-dialog.png');
    await setInput('[data-testid="sv-dialog-input"]', 'X'.repeat(41));
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-error"]'), 'Введите от 1 до 40 символов.');
    await setInput('[data-testid="sv-dialog-input"]', 'Север-2');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="admin-row-vps-north"] .w1412-sv-admin-row-name'), 'Север-2');
    await click('[data-testid="admin-row-menu-vps-north"]');
    await click('[data-testid="admin-menu-vps-north"] [data-act="remove"]');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid="sv-dialog"] input[type=checkbox]').length`), 2);
    await shot('26-admin-remove-confirm.png');
    for (let i = 0; i < 2; i++) {
      await page.eval(`(() => { const e=document.querySelector('[data-testid="sv-dialog"] input[type=checkbox]:checked'); if (e) e.click(); return true; })()`);
      await sleep(25);
    }
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true);
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await exists('[data-testid="admin-row-vps-north"]'), true);
    await click('[data-testid="admin-row-menu-vps-north"]');
    await click('[data-testid="admin-menu-vps-north"] [data-act="remove"]');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="admin-row-vps-north"]'), false);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row').length`), 2);
  });

  await test('Администрирование: «Импорт приглашения» → admin-токен → подтверждение → новая карточка', async () => {
    await loadScenario('servers-admin-list-dark');
    await click('[data-testid="sv-admin-import"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт административного приглашения');
    assert.equal(await exists('[data-testid="sv-add-new"]'), false);
    await click('[data-testid="sv-add-text"]');
    assert.equal(await exists('[data-testid="sv-invite-text"]'), true);
    await setInput('[data-testid="sv-invite-text"]', token({ admin: true, deviceBound: true, claim: true, name: 'Админ из текста', host: '203.0.113.94', profileId: 'abcdef1234567890abcdef1234567890' }));
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт приглашения');
    assert.match(await text('[data-testid="sv-confirm-message"]'), /Добавить «Админ из текста» \(203\.0\.113\.94\) в администрирование\? VPN и маршруты не изменятся\. Одноразовый доступ администратора привяжется к этому устройству\./);
    await shot('27-admin-import-confirm.png');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.match(await text('[data-testid="sv-notice"]'), /Приглашение сохранено в администрировании\./);
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row').length`), 4);
    await shot('28-admin-imported.png');
  });

  await test('Карточка: Проверить состояние, Управление VPN, SSH toggle, Реквизиты SSH (ошибка/сохранение)', async () => {
    await loadScenario('admin-card-dark');
    await click('[data-testid="admin-check-status"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Служба запущена\. Версия 1\.4\.12\. Сеансов 3 из 64\./);
    await dismissNotice();
    await click('[data-testid="admin-open-vpn"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Управление VPN');
    await shot('29-admin-vpn-manager.png');
    await click('[data-testid="sv-vpn-pause"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.match(await text('[data-testid="sv-notice"]'), /VPN остановлен\./);
    await dismissNotice();
    await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await text('[data-testid="admin-ssh-toggle"]'), 'Отключить SSH');
    await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await text('[data-testid="admin-ssh-toggle"]'), 'Подключиться по SSH');
    await click('[data-testid="admin-ssh-credentials"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Реквизиты SSH');
    await shot('30-admin-ssh-credentials.png');
    await setInput('[data-testid="sv-dialog-input"]', '');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-error"]'), 'Укажите адрес сервера и пользователя SSH.');
    await setInput('[data-testid="sv-dialog-input"]', 'ops');
    await setInput('[data-testid="sv-dialog-host"]', '203.0.113.45');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.match(await text('[data-testid="admin-owner-summary"]'), /ops@203\.0\.113\.45:22/);
  });

  await test('Раздел «Управление сервером»: Приглашения → Сеансы; отключение сеанса, подтверждение', async () => {
    await loadScenario('admin-card-dark');
    await click('[data-testid="open-server-management"]');
    assert.equal(await exists('[data-testid="invitations-root"]'), true);
    await shot('31-admin-clients.png');
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await text('[data-testid="sv-sessions-heading"]'), 'Сеансы · 3');
    assert.equal(await exists('[data-testid="adm-session-disconnect-sess-self"]'), false);
    await shot('32-admin-sessions.png');
    await click('[data-testid="adm-session-disconnect-sess-alpha"]');
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отключить выбранный сеанс?');
    await shot('33-session-disconnect-confirm.png');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await exists('[data-testid="adm-session-sess-alpha"]'), true);
    await click('[data-testid="adm-session-disconnect-sess-alpha"]');
    await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await exists('[data-testid="adm-session-sess-alpha"]'), false);
    assert.equal(await text('[data-testid="sv-sessions-heading"]'), 'Сеансы · 2');
  });

  await test('Настройки: поля и темы; ошибка DNS/лимита, сохранение и сообщение; уход с подтверждением', async () => {
    await loadScenario('admin-card-dark');
    await click('[data-testid="open-server-management"]');
    await click('[data-testid="admin-tab-settings"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-setting-dns"]').value`), '1.1.1.1');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-setting-limit"]').value`), '64');
    await shot('34-admin-settings.png');
    await setInput('[data-testid="sv-setting-dns"]', '999.1.1.1');
    await click('[data-testid="sv-settings-save"]');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Укажите IPv4-адрес DNS-сервера.');
    await dismissAlert();
    await setInput('[data-testid="sv-setting-limit"]', '0');
    await click('[data-testid="sv-settings-save"]');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Укажите лимит сеансов от 1 до 512 и уровень журналирования.');
    await dismissAlert();
    await setInput('[data-testid="sv-setting-dns"]', '8.8.8.8');
    await setInput('[data-testid="sv-setting-limit"]', '128');
    await setSelect('[data-testid="sv-setting-log"]', 'debug');
    await click('[data-testid="sv-settings-save"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Настройки сохранены и применены\./);
    assert.equal((await snapshot()).serversAdmin.records[0].settings.maxSessions, 128);
    await shot('35-admin-settings-saved.png');
    await dismissNotice();
    await setInput('[data-testid="sv-setting-dns"]', '9.9.9.9');
    await click('[data-testid="admin-tab-diagnostics"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), true);
    assert.equal(await text('[data-testid="sv-dialog"] .w1412-sv-confirm-message'), 'Закрыть без сохранения настроек?');
    await shot('36-settings-leave-confirm.png');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await attr('[data-testid="admin-tab-settings"]', 'aria-selected'), 'true');
    await click('[data-testid="admin-tab-diagnostics"]');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await attr('[data-testid="admin-tab-diagnostics"]', 'aria-selected'), 'true');
  });

  await test('SetSection через левое меню: несохранённые настройки сохраняют черновик без произвольного confirm', async () => {
    await loadScenario('admin-card-dark');
    await click('[data-testid="open-server-management"]');
    await click('[data-testid="admin-tab-settings"]');
    await setInput('[data-testid="sv-setting-dns"]', '8.8.4.4');
    await setInput('[data-testid="sv-setting-limit"]', '111');
    assert.equal((await snapshot()).adminView, 'section');
    assert.equal((await snapshot()).adminSection, 'settings');
    assert.equal((await snapshot()).serversAdmin.records[0].settings.draft.dnsServer, '8.8.4.4');
    // SetSection only changes Visibility: it neither closes nor confirms the hosted settings draft.
    await click('[data-testid="nav-tunnel"]');
    assert.equal((await snapshot()).section, 'tunnel');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal(await exists('[data-testid="tunnel-alert"]'), false);
    assert.equal((await snapshot()).adminView, 'section');
    assert.equal((await snapshot()).adminSection, 'settings');
    assert.equal((await snapshot()).serversAdmin.records[0].settings.draft.dnsServer, '8.8.4.4');
    await shot('66-left-menu-from-settings-to-tunnel.png');
    await click('[data-testid="nav-servers"]');
    assert.equal((await snapshot()).section, 'servers');
    assert.equal((await snapshot()).adminView, 'section');
    assert.equal((await snapshot()).adminSection, 'settings');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false); // no confirm on return either
    assert.equal(await exists('[data-testid="admin-section-settings"]'), true);
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-setting-dns"]').value`), '8.8.4.4');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-setting-limit"]').value`), '111');
    assert.equal(await attr('[data-testid="admin-tab-settings"]', 'aria-selected'), 'true');
    await shot('67-settings-draft-preserved-after-left-menu.png');
    // A second SetSection round trip preserves the same in-memory draft as well.
    await click('[data-testid="nav-tunnel"]');
    await click('[data-testid="nav-servers"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-setting-dns"]').value`), '8.8.4.4');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-setting-limit"]').value`), '111');
  });

  await test('Проверка: статус, сеть, время/синхронизация, UDP — видимые результаты', async () => {
    await loadScenario('admin-card-dark');
    await click('[data-testid="open-server-management"]');
    await click('[data-testid="admin-tab-diagnostics"]');
    assert.match(await text('[data-testid="adm-diag-status"]'), /Служба запущена\. Версия 1\.4\.12\./);
    await click('[data-testid="adm-diag-network-btn"]');
    assert.match(await text('[data-testid="adm-diag-network"]'), /Интерфейс MIGA TUN/);
    await click('[data-testid="adm-diag-time-btn"]');
    assert.match(await text('[data-testid="adm-diag-time"]'), /Синхронизация NTP: состояние недоступно\./);
    await click('[data-testid="adm-diag-sync-btn"]');
    assert.equal(await text('[data-testid="adm-diag-sync-message"]'), 'Запустить синхронизацию часов на сервере?');
    await shot('37-admin-diagnostics-sync-confirm.png');
    await click('[data-testid="adm-diag-sync-confirm"]');
    assert.match(await text('[data-testid="adm-diag-time"]'), /Запрос принят\. Нажмите «Проверить время», чтобы узнать результат\./);
    await click('[data-testid="adm-diag-udp-quick"]');
    await page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records[0].diag.udp.running === false`, 3000);
    assert.match(await text('[data-testid="adm-diag-udp"]'), /Быстрая проверка/);
    assert.match(await text('[data-testid="adm-diag-udp"]'), /портов проверено 1 из 1/);
    await shot('38-admin-diagnostics.png');
  });

  await test('Порты: ошибка, По умолчанию, подтверждение, пакет и «Обновить профиль»', async () => {
    await loadScenario('admin-card-dark');
    await click('[data-testid="open-server-management"]');
    await click('[data-testid="admin-tab-ports"]');
    assert.equal(await text('[data-testid="sv-ports-current"]'), 'Действующий диапазон: 10000–15000');
    await shot('39-admin-ports.png');
    await setInput('[data-testid="sv-ports-first"]', '100');
    await click('[data-testid="sv-ports-update"]');
    assert.equal(await text('[data-testid="tunnel-alert-message"]'), 'Введите диапазон портов от 1024 до 65535.');
    await dismissAlert();
    await click('[data-testid="sv-ports-default"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-ports-first"]').value`), '10000');
    await setInput('[data-testid="sv-ports-first"]', '12000');
    await setInput('[data-testid="sv-ports-last"]', '13000');
    await click('[data-testid="sv-ports-check"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Диапазон доступен\. Резерв портов для сеансов:/);
    await dismissNotice();
    await click('[data-testid="sv-ports-update"]');
    assert.equal(await text('[data-testid="sv-confirm-message"]'), 'Сменить управляющие порты после проверки входа через новый диапазон?');
    await shot('40-ports-update-confirm.png');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-ports-current"]'), 'Действующий диапазон: 12000–13000');
    assert.match(await text('[data-testid="sv-notice"]'), /Новый диапазон подтверждён\. Подписанный пакет готов\./);
    assert.equal(await exists('[data-testid="sv-ports-save"]'), true);
    assert.equal(await exists('[data-testid="sv-ports-apply"]'), true);
    await shot('41-admin-ports-updated.png');
    await click('[data-testid="sv-ports-save"]');
    await click('[data-testid="sv-ports-import"]');
    assert.ok(await page.eval(`document.querySelector('[data-testid="sv-ports-import-text"]').value.includes('"firstPort":12000')`));
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-ports-current"]'), 'Действующий диапазон: 12000–13000');
    await dismissNotice();
    await click('[data-testid="sv-ports-apply"]');
    assert.match(await text('[data-testid="sv-notice"]'), /Новый диапазон сохранён в VPN-профиле\./);
  });

  await test('Условные команды: Сайт загрузок в карточке VPS и возврат', async () => {
    await loadScenario('servers-admin-full-dark');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row').length`), 2);
    await click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open');
    assert.equal(await disabled('[data-testid="admin-open-site"]'), false);
    await shot('69-full-capabilities-card.png');
    await click('[data-testid="admin-open-site"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Сайт загрузок');
    await shot('70-site-download-manager.png');
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
  });

  await test('Условные команды: установка MIGA, обновление/переустановка, владельцы, план и полное удаление', async () => {
    await loadScenario('servers-admin-full-dark');
    await click('[data-testid="admin-row-vps-install"] .w1412-sv-admin-open');
    assert.equal(await text('[data-testid="admin-card-channel"]'), 'SSH подключён · MIGA не установлена · Есть права на установку');
    assert.equal(await exists('[data-testid="admin-install-miga"]'), true);
    assert.equal(await exists('[data-testid="admin-open-site"]'), false);
    await shot('73-install-miga-card.png');
    await click('[data-testid="admin-install-miga"]');
    await page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records.find(r=>r.id==='vps-install').maintenance.status==='done'`, 5000);
    assert.match(await text('[data-testid="sv-notice"]'), /Установка службы.*Служба установлена\. Проверьте выдачу приглашения/);
    assert.equal(await exists('[data-testid="open-server-management"]'), true);
    assert.equal(await exists('[data-testid="admin-install-miga"]'), false);
    await click('[data-testid="admin-card-back"]');
    await click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open');
    await click('[data-testid="admin-extras"] summary');
    assert.equal(await exists('[data-testid="admin-update-miga"]'), true);
    assert.equal(await exists('[data-testid="admin-remove-miga"]'), true);
    assert.equal(await exists('[data-testid="admin-removal-plan"]'), false, 'ShowRemovalPlan=false при подтверждённом SSH; план доступен только для preview без receipt');
    await shot('74-full-extras.png');
    await click('[data-testid="admin-update-miga"]');
    assert.equal(await text('[data-testid="sv-confirm-message"]'), 'Установить обновление MIGA из комплекта приложения?');
    await click('[data-testid="sv-modal-confirm"]');
    await page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records.find(r=>r.id==='vps-full').maintenance.status==='done'`, 5000);
    assert.match(await text('[data-testid="sv-notice"]'), /Служба успешно обновлена\./);
    assert.equal((await snapshot()).serversAdmin.records[0].service.version, '1.4.4');
    // Reload to exercise the reinstall branch and the multi-owner selector on the fresh capable record.
    await loadScenario('servers-admin-full-dark');
    await click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open');
    assert.equal(await exists('[data-testid="admin-owner-select"]'), true);
    await setSelect('[data-testid="admin-owner-select"]', 'operator');
    assert.match(await text('[data-testid="admin-owner-summary"]'), /^operator@203\.0\.113\.10:22/);
    await click('[data-testid="admin-extras"] summary');
    await click('[data-testid="admin-reinstall-miga"]');
    assert.equal(await text('[data-testid="sv-confirm-message"]'), 'Переустановить MIGA из комплекта приложения?');
    await click('[data-testid="sv-modal-confirm"]');
    await page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records.find(r=>r.id==='vps-full').maintenance.status==='done'`, 5000);
    assert.match(await text('[data-testid="sv-notice"]'), /Служба переустановлена с сохранением данных\./);
    await click('[data-testid="admin-extras"] summary');
    await click('[data-testid="admin-remove-miga"]');
    assert.match(await text('[data-testid="sv-confirm-message"]'), /^SSH: 203\.0\.113\.10 · VPN: 203\.0\.113\.10\nПодключения оборвутся/);
    await shot('76-remove-miga-confirm.png');
    assert.equal(await disabled('[data-testid="sv-modal-confirm"]'), true, 'без чекбокса и введённого host удаление не подтверждается');
    await click('[data-testid="sv-removal-ack"]');
    await setInput('[data-testid="sv-removal-host"]', '203.0.113.10');
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Удаление службы');
    assert.match(await text('[data-testid="sv-confirm-message"]'), /^Полностью удалить MIGA на 203\.0\.113\.10\? Восстановление потребует SSH\.$/);
    await click('[data-testid="sv-modal-confirm"]');
    await page.waitFor(`MigaDesign.win1412.getState().serversAdmin.records.find(r=>r.id==='vps-full').removal.status==='removed'`, 5000);
    assert.match(await text('[data-testid="sv-notice"]'), /MIGA полностью удалена с VPS\./);
    assert.equal(await text('[data-testid="admin-card-channel"]'), 'MIGA удалена с VPS');
    assert.equal(await exists('[data-testid="admin-open-site"]'), false);
    await shot('77-after-remove-miga.png');
  });

  await test('Escape закрывает меню и диалог; ошибки JS/сети отсутствуют', async () => {
    await loadScenario('servers-dark');
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    await pressEscape();
    assert.equal(await exists('[data-testid="vpn-menu-profile-stockholm"]'), false);
    await click('[data-testid="sv-add-server-button"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), true);
    await pressEscape();
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.deepEqual(page.errors, []);
  });

  await test('Обе темы и оставшиеся начальные сценарии серверов — снимки для ревью', async () => {
    await loadScenario('servers-dark');
    await page.eval(`MigaDesign.win1412.setTheme('light')`);
    await sleep(30);
    assert.equal(await attr('[data-testid="app-frame"]', 'data-theme'), 'light');
    await shot('42-vpn-rows-light.png');
    await click('[data-testid="vpn-row-menu-profile-stockholm"]');
    await shot('43-vpn-row-menu-light.png');
    await loadScenario('servers-admin-list-dark');
    await page.eval(`MigaDesign.win1412.setTheme('light')`);
    await sleep(30);
    await shot('44-admin-list-light.png');
    await loadScenario('admin-card-dark');
    await page.eval(`MigaDesign.win1412.setTheme('light')`);
    await sleep(30);
    await shot('47-admin-card-light.png');
    await click('[data-testid="open-server-management"]');
    await click('[data-testid="admin-tab-settings"]');
    await shot('48-admin-settings-light.png');
    await loadScenario('servers-empty-admin-dark'); await shot('45-admin-empty.png');
    await loadScenario('servers-empty-vpn-dark'); await shot('46-vpn-empty.png');
    for (const id of ['servers-dark', 'servers-admin-list-dark', 'servers-admin-same-name-dark', 'servers-same-name-dark', 'admin-card-dark']) {
      await loadScenario(id); await resetScroll(); await shot('scenario-' + id + '.png');
    }
    assert.ok(page.requestUrls.every((url) => /^(file:|data:|about:)/.test(url)));
  });
} finally {
  const passed = checks.filter((c) => c.status === 'PASS').length;
  const report = { generatedAt: new Date().toISOString(), version: '1.4.12', commit: 'a798eaf380bdcc0e55e0cd79db9e68289099a0fa', file: 'browser-servers-1412.mjs', passed, total: checks.length, checks, networkRequestUrls: page.requestUrls, jsErrors: page.errors };
  fs.writeFileSync(path.join(outDir, 'browser-servers-report.json'), JSON.stringify(report, null, 2));
  console.log(`\nИтого браузер Серверов 1.4.12: ${passed}/${checks.length} PASS`);
  // Chrome can close the debugging socket before acknowledging Browser.close.
  try { await Promise.race([page.close(), sleep(1000)]); } finally { browser.child.kill(); }
  if (passed !== checks.length) process.exitCode = 1;
}
