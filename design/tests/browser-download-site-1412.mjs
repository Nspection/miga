import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const out = path.join(root, 'verification', '1.4.12', 'servers', 'download-site');
const browser = await launchBrowser();
const { page } = browser;
const testId = (id) => `[data-testid="${id}"]`;
const click = (id) => page.click(testId(id), { wait: 35 });
const exists = (id) => page.eval(`!!document.querySelector(${JSON.stringify(testId(id))})`);
const text = (id) => page.eval(`document.querySelector(${JSON.stringify(testId(id))})?.textContent.trim()`);
const modalField = async (key, value) => {
  const selector = testId('sv-site-field-' + key);
  await page.eval(`(() => {
    const input = document.querySelector(${JSON.stringify(selector)});
    input.value = ${JSON.stringify(value)};
    input.dispatchEvent(new Event('change', { bubbles: true }));
  })()`);
};
async function typeField(key, value) {
  await click('sv-site-field-' + key);
  await page.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'a', code: 'KeyA', windowsVirtualKeyCode: 65, modifiers: 2, commands: ['selectAll'] });
  await page.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'a', code: 'KeyA', windowsVirtualKeyCode: 65, modifiers: 2 });
  await page.send('Input.insertText', { text: value });
}
const record = (id, expr) => page.eval(`(() => {const r = MigaDesign.win1412.getState().serversAdmin.records.find(r=>r.id === ${JSON.stringify(id)}); return ${expr};})()`);
const waitIdle = () => page.waitFor(`!document.querySelector('.ds-window progress')`, 2500);
const screenshot = (name) => page.screenshot(path.join(out, name));
let passes = 0;
async function check(name, fn) {
  await fn();
  passes++;
  console.log('PASS  ' + name);
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!document.querySelector('[data-testid="admin-back"]')`, 10000);
  await check('Свежий запуск, первоначальная проверка и настройка полного сайта с первым владельцем', async () => {
    await click('admin-back'); await click('admin-card-back');
    await page.click('[data-testid="admin-row-vps-west"] .w1412-sv-admin-open');
    const otherBefore = await record('vps-north', 'JSON.stringify(r.site)');
    await click('admin-open-site');
    assert.equal(await text('sv-dialog-title'), 'Сайт загрузок');
    await screenshot('01-summary-unconfigured-dark.png');
    await click('sv-site-full'); await waitIdle();
    await click('sv-site-full'); assert.equal(await exists('sv-site-tab-site'), true);
    await modalField('mode', 'full');
    await typeField('address', 'https://west.example.test');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.modal.draft.address`), 'https://west.example.test');
    await click('sv-site-preview'); await waitIdle();
    assert.match(await text('sv-site-status'), /https:\/\/west\.example\.test · Сервер готов\. Изменений нет/);
    await click('sv-site-save'); await click('sv-site-dialog-submit');
    assert.match(await text('sv-site-dialog'), /Первый владелец сайта/);
    await screenshot('02-first-owner-dark.png');
    await click('sv-site-dialog-cancel');
    assert.equal(await record('vps-west','r.site.configured'), false);
    await click('sv-site-save'); await click('sv-site-dialog-submit'); await click('sv-site-dialog-submit'); await waitIdle();
    assert.equal(await record('vps-west', 'r.site.mode'), 'full');
    assert.match(await text('sv-site-body'), /После закрытия пароль больше не покажем/);
    await click('sv-site-owner-saved');
    assert.equal(await exists('sv-site-copy-password'), false);
    assert.equal(await record('vps-north', 'JSON.stringify(r.site)'), otherBefore);
  });

  await check('Выбор папки, ошибка неполного комплекта, публикация и обновление сводки', async () => {
    await click('sv-site-tab-updates');
    await modalField('source', 'folder'); await modalField('channel', 'qa');
    await click('sv-site-save'); assert.match(await text('sv-site-dialog'), /Сохранить настройки релизов/);
    await click('sv-site-dialog-submit'); await waitIdle();
    await click('sv-site-probe-release'); await modalField('folder', 'missing'); await click('sv-site-dialog-submit');
    assert.match(await text('sv-dialog'), /Не найден APK для Android/);
    await click('sv-site-probe-release'); await click('sv-site-dialog-submit'); await waitIdle();
    await screenshot('03-updates-offer-dark.png');
    await click('sv-site-publish'); await click('sv-site-dialog-submit'); await waitIdle();
    assert.equal(await record('vps-west', 'r.site.release'), '1.4.12');
    assert.equal(await record('vps-west', 'r.site.publishedChannel'), 'qa');
    await click('sv-modal-cancel'); assert.match(await text('sv-site-body'), /Публикация №1/);
    await click('sv-site-full'); await click('sv-site-tab-owner');
    await click('sv-site-access'); await click('sv-site-dialog-cancel');
    await click('sv-site-access'); await click('sv-site-dialog-submit'); await waitIdle();
    assert.match(await text('sv-site-status'), /Пароль владельца изменён/);
    await click('sv-site-owner-saved');
  });

  await check('Подтверждение отключения, журнал и снятие сайта с публикации', async () => {
    await click('sv-site-tab-advanced');
    await click('sv-site-disable'); await click('sv-site-dialog-cancel');
    assert.equal(await record('vps-west', 'r.site.enabled'), true);
    await click('sv-site-disable'); await click('sv-site-dialog-submit'); await waitIdle();
    assert.equal(await record('vps-west', 'r.site.enabled'), false);
    await click('sv-site-journal'); assert.match(await text('sv-site-dialog'), /Клиенты не получают обновления/);
    await click('sv-site-dialog-submit');
    await click('sv-site-remove');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-site-dialog-submit"]').disabled`), true);
    await typeField('answer', 'https://west.example.test/'); await click('sv-site-dialog-submit'); await waitIdle();
    assert.match(await text('sv-site-status'), /Архив на VPS/);
    assert.equal(await record('vps-west', 'r.site.configured'), false);
    await click('sv-modal-cancel');
  });

  await check('Светлая тема и 839 × 522, проверка переноса и ограничений области окна', async () => {
    await page.eval(`(() => {
      const state = MigaDesign.win1412.getState();
      state.viewport = { width: 839, height: 522 };
      state.windowMaximized = false;
      MigaDesign.win1412.setTheme('light', true);
      return true;
    })()`);
    await click('admin-open-site');
    await click('sv-site-full'); await click('sv-site-tab-site');
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), 'light');
    assert.equal(await page.eval(`(() => {
      const frame = document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const dialog = document.querySelector('.ds-window').getBoundingClientRect();
      const pane = document.querySelector('.ds-body');
      return frame.width === 839 && frame.height === 522 && dialog.width <= frame.width && dialog.height <= frame.height && pane.scrollWidth <= pane.clientWidth;
    })()`), true);
    await screenshot('04-full-light.png');
    assert.ok(page.requestUrls.every((url) => url.startsWith('file:')));
  });
  await check('Переход в Туннель из полной настройки запрашивает подтверждение отказа от черновика', async () => {
    await typeField('address', 'https://draft.example.test');
    await click('nav-tunnel');
    assert.match(await text('sv-site-dialog'), /Выйти без сохранения/);
    await click('sv-site-dialog-cancel');
    assert.equal(await page.eval(`document.querySelector('[data-testid="sv-site-field-address"]').value`), 'https://draft.example.test');
    await click('nav-tunnel'); await click('sv-site-dialog-submit');
    assert.equal(await exists('sv-site-window'), false);
    assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.section`), 'tunnel');
    assert.equal(await record('vps-west','r.site.address'), '');
  });
  console.log(`\nИтого браузер G-06 1.4.12: ${passes}/5 PASS`);
} finally {
  try { await page.close(); } finally { browser.child.kill(); }
}
