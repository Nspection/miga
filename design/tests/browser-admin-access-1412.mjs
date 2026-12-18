// Windows 1.4.12 — modern admin roles/invitations/sessions browser checks (CDP clicks only).
// Run: node design/tests/browser-admin-access-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'servers', 'admin-access');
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
const load = async (id) => { await page.eval(`MigaDesign.win1412.loadScenario(${js(id || 'servers-admin-clients-dark')})`); await sleep(35); };
const click = async (selector, wait = 35) => { await page.click(selector); await sleep(wait); };
async function setInput(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('not found: ' + ${js(selector)}); e.focus(); e.value=${js(String(value))}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(30);
}
const snapshot = () => page.eval('MigaDesign.win1412.getState()');
const accessState = (expr) => page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records[0]; const a=r.access; return ${expr}; })()`);
async function setView(theme, w, h) {
  await page.eval(`(() => { const api=MigaDesign.win1412, s=api.getState(); s.viewport={width:${w},height:${h}}; s.windowMaximized=false; api.setTheme(${js(theme)}, true); return true; })()`);
  await sleep(30);
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412`, 15000);

  await test('Современный экран приглашений: per-VPS список, pending-администратор, роли и общий лимит', async () => {
    await load();
    assert.equal(await text('[data-testid="admin-context"]'), 'Север · SSH');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-client-"]').length`), 5);
    assert.match(await text('[data-testid="adm-client-client-pending"]'), /Администратор · ожидает активации/);
    assert.match(await text('[data-testid="adm-client-client-admin"]'), /Администратор · ID/);
    assert.match(await text('[data-testid="adm-client-client-hidden"]'), /Сведения недоступны/);
    assert.match(await text('[data-testid="adm-clients-general-limit"]'), /Общий лимит · 64/);
    await shot('01-roles-list-dark.png');
    await click('[data-testid="adm-clients-configure"]');
    assert.equal(await exists('[data-testid="adm-clients-settings-controls"]'), true);
    await setInput('[data-testid="adm-max-sessions"]', '128');
    await click('[data-testid="adm-clients-save-limit"]');
    assert.match(await text('[data-testid="adm-clients-general-limit"]'), /128/);
    assert.match(await text('[data-testid="sv-notice"]'), /Общий лимит сервера сохранён: 128/);
    await click('[data-testid="adm-clients-configure"]');
    await shot('02-roles-list-limit-dark.png');
  });

  await test('Реальное повышение роли: подтверждение → отдельный pending-администратор; исходный VPN не меняется', async () => {
    await load();
    await click('[data-testid="adm-client-client-alpha"]');
    assert.equal(await text('[data-testid="adm-editor-title"]'), 'Изменить приглашение');
    assert.equal(await text('[data-testid="adm-role-hint"]'), 'Только подключение к VPN.');
    assert.equal(await text('[data-testid="adm-client-save"]'), 'Сохранить изменения');
    await shot('03-role-editor-dark.png');
    await click('[data-testid="adm-role"]');
    assert.equal(await text('[data-testid="adm-client-save"]'), 'Новое приглашение администратора…');
    assert.match(await text('[data-testid="adm-role-hint"]'), /отдельное одноразовое приглашение/);
    await click('[data-testid="adm-client-save"]');
    assert.equal(await exists('[data-testid="adm-confirm-dialog"]'), true);
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Создать отдельное приглашение администратора для одного устройства? Исходный VPN и его параметры останутся без изменений.');
    await shot('04-promote-confirm-dark.png');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await text('[data-testid="adm-editor-title"]'), 'Изменить приглашение');
    assert.equal(await accessState('a.source.clients.length'), 5);
    assert.equal(await accessState(`a.source.clients.find(c=>c.id==='client-alpha').role`), 'user');
    await click('[data-testid="adm-client-save"]'); await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await text('[data-testid="adm-editor-title"]'), 'Новое приглашение');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Тестовый ноутбук');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-limit"]').value`), '1');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-days"]').value`), '7');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-role"]').checked`), true);
    assert.equal(await accessState('a.source.clients.length'), 5);
    await shot('05-new-admin-draft-dark.png');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
    assert.equal(await accessState('a.source.clients.length'), 6);
    const placed = await accessState(`a.clients.find(c=>c.id.startsWith('client-new-'))`);
    assert.equal(placed.role, 'admin'); assert.equal(placed.pending, true); assert.equal(placed.sessions, 0);
    const alpha = await accessState(`a.clients.find(c=>c.id==='client-alpha')`);
    assert.equal(alpha.role, 'user'); assert.equal(alpha.sessions, 1);
    assert.equal(await exists(`[data-testid="adm-client-${placed.id}"]`), true);
    assert.match(await text(`[data-testid="adm-client-${placed.id}"]`), /Администратор · ожидает активации/);
    await shot('06-after-admin-invitation-dark.png');
  });

  await test('Несохранённый черновик: «Назад» и чужая вкладка спрашивают, «Отмена» сохраняет поля, подтверждение переходит', async () => {
    await load();
    await click('[data-testid="adm-client-client-alpha"]');
    await setInput('[data-testid="adm-client-name"]', 'Локальный черновик');
    await click('[data-testid="adm-client-back"]');
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отказаться от несохранённых изменений приглашения?');
    await shot('07-discard-confirm-dark.png');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Локальный черновик');
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await exists('[data-testid="adm-confirm-dialog"]'), true);
    await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await snapshot().then((s) => s.adminSection), 'sessions');
    assert.equal(await accessState(`a.source.clients.find(c=>c.id==='client-alpha').name`), 'Тестовый ноутбук');
    await click('[data-testid="admin-tab-clients"]');
    assert.equal(await exists('[data-testid="invitations-root"]'), true);
  });

  await test('Pending-администратор: снятие роли превращает сохранение в отзыв одноразового приглашения', async () => {
    await load();
    await click('[data-testid="adm-client-client-pending"]');
    await click('[data-testid="adm-role"]');
    assert.equal(await text('[data-testid="adm-client-save"]'), 'Отозвать приглашение…');
    assert.match(await text('[data-testid="adm-role-hint"]'), /Отзовите это приглашение до активации/);
    assert.equal(await exists('[data-testid="adm-client-disconnect"]'), false);
    await click('[data-testid="adm-client-save"]');
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отозвать одноразовое приглашение? Активировать его больше не получится. При необходимости выдайте новое приглашение VPN.');
    await shot('08-pending-revoke-confirm-dark.png');
    await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await accessState(`a.clients.some(c=>c.id==='client-pending')`), false);
    assert.equal(await accessState('a.source.clients.length'), 4);
    assert.equal(await accessState('a.sessions.length'), 3);
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
  });

  await test('«Отключить текущие сеансы» оставляет доступ, «Отозвать доступ» закрывает сеансы и удаляет приглашение', async () => {
    await load();
    await click('[data-testid="adm-client-client-alpha"]');
    await click('[data-testid="adm-client-disconnect"]');
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отключить текущие сеансы? Устройство сможет подключиться снова.');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await accessState('a.sessions.length'), 3);
    await click('[data-testid="adm-client-disconnect"]'); await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await accessState(`a.clients.find(c=>c.id==='client-alpha').sessions`), 0);
    assert.equal(await accessState(`a.clients.some(c=>c.id==='client-alpha')`), true);
    assert.equal(await accessState('a.sessions.length'), 2);
    assert.equal(await exists('[data-testid="adm-client-editor"]'), true);
    assert.equal(await disabled('[data-testid="adm-client-disconnect"]'), true);
    await shot('09-after-disconnect-sessions-dark.png');
    await click('[data-testid="adm-client-back"]');
    assert.match(await text('[data-testid="adm-client-client-alpha"]'), /Сеансов 0 \/ 1/);
    await click('[data-testid="adm-client-client-beta"]');
    await click('[data-testid="adm-client-revoke"]');
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отозвать доступ и закрыть все его подключения? Повторный вход по этому приглашению станет невозможен.');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await accessState(`a.clients.some(c=>c.id==='client-beta')`), true);
    await click('[data-testid="adm-client-revoke"]'); await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await accessState(`a.clients.some(c=>c.id==='client-beta')`), false);
    assert.equal(await accessState(`a.sessions.some(x=>x.clientId==='client-beta')`), false);
    assert.equal(await accessState('a.sessions.length'), 1);
    assert.equal(await accessState('a.sessions[0].self'), true);
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
    await shot('10-after-revoke-dark.png');
  });

  await test('Сеансы: «Сеансы · N», постранично, self защищён, отключение и обновление с ошибкой/повтором', async () => {
    await load();
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await text('[data-testid="sv-sessions-heading"]'), 'Сеансы · 3');
    assert.equal(await text('[data-testid="adm-sessions-page"]'), 'Страница 1 из 2');
    assert.equal(await exists('[data-testid="adm-session-sess-alpha"]'), true);
    assert.equal(await exists('[data-testid="adm-session-sess-self"]'), false);
    await shot('11-sessions-page1-dark.png');
    await click('[data-testid="adm-sessions-next"]');
    assert.equal(await text('[data-testid="adm-sessions-page"]'), 'Страница 2 из 2');
    assert.equal(await exists('[data-testid="adm-session-sess-self"]'), true);
    assert.equal(await exists('[data-testid="adm-session-disconnect-sess-self"]'), false);
    await shot('12-sessions-page2-dark.png');
    await click('[data-testid="adm-sessions-prev"]');
    await click('[data-testid="adm-session-disconnect-sess-alpha"]');
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отключить выбранный сеанс?');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal(await accessState('a.sessions.length'), 3);
    await click('[data-testid="adm-session-disconnect-sess-alpha"]'); await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await text('[data-testid="sv-sessions-heading"]'), 'Сеансы · 2');
    assert.equal(await exists('[data-testid="adm-session-sess-alpha"]'), false);
    assert.equal(await accessState('a.sessions.length'), 2);
    assert.equal(await accessState(`a.clients.find(c=>c.id==='client-alpha').sessions`), 0);
    await shot('13-sessions-after-disconnect-dark.png');
    await page.eval(`(() => { MigaDesign.win1412.getState().serversAdmin.records[0].access.failNextRefresh=true; return true; })()`);
    await click('[data-testid="adm-sessions-refresh"]');
    assert.match(await text('[data-testid="adm-sessions-error"]'), /Не удалось обновить список сеансов/);
    await shot('14-sessions-refresh-error-dark.png');
    await click('[data-testid="adm-sessions-refresh"]');
    assert.equal(await exists('[data-testid="adm-sessions-error"]'), false);
    assert.match(await text('[data-testid="sv-notice"]'), /Список сеансов обновлён/);
  });

  await test('Конфликт ревизий: сохранение не применяет устаревшую правку, поля сохранены; повтор применяет', async () => {
    await load();
    await click('[data-testid="adm-client-client-alpha"]');
    await setInput('[data-testid="adm-client-name"]', 'Локальное имя');
    await page.eval(`(() => { const c = MigaDesign.win1412.getState().serversAdmin.records[0].access.source.clients.find(x=>x.id==='client-alpha'); c.revision=9; c.name='Сервер обновил имя'; return true; })()`);
    await click('[data-testid="adm-client-save"]');
    assert.match(await text('[data-testid="sv-notice"]'), /На сервере изменилось приглашение\. Актуальная ревизия 9/);
    assert.match(await text('[data-testid="sv-notice"]'), /Ваши правки сохранены в полях/);
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Локальное имя');
    assert.equal(await exists('[data-testid="adm-client-editor"]'), true);
    assert.equal(await accessState(`a.clients.find(c=>c.id==='client-alpha').name`), 'Сервер обновил имя');
    await shot('15-revision-conflict-dark.png');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await accessState(`a.clients.find(c=>c.id==='client-alpha').name`), 'Локальное имя');
    assert.equal(await accessState(`a.clients.find(c=>c.id==='client-alpha').revision`), 10);
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
  });

  await test('Валидация формы и скрытая строка: ошибки не меняют источник, readonly не сохраняется', async () => {
    await load();
    await click('[data-testid="adm-client-new"]');
    await setInput('[data-testid="adm-client-name"]', '   ');
    await click('[data-testid="adm-client-save"]');
    assert.match(await text('[data-testid="adm-editor-error"]'), /Укажите имя/);
    assert.equal(await accessState('a.source.clients.length'), 5);
    await setInput('[data-testid="adm-client-name"]', 'Гость по приглашению');
    await setInput('[data-testid="adm-client-limit"]', '513');
    await click('[data-testid="adm-client-save"]');
    assert.match(await text('[data-testid="adm-editor-error"]'), /Лимит подключений/);
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Гость по приглашению');
    await setInput('[data-testid="adm-client-limit"]', '0');
    await setInput('[data-testid="adm-client-days"]', '0');
    await click('[data-testid="adm-client-save"]');
    assert.match(await text('[data-testid="adm-editor-error"]'), /Укажите срок действия приглашения/);
    await shot('16-form-validation-dark.png');
    await setInput('[data-testid="adm-client-days"]', '3');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await accessState('a.source.clients.length'), 6);
    assert.equal(await accessState(`a.clients.some(c=>c.name==='Гость по приглашению' && c.role==='user' && !c.pending)`), true);
    await click('[data-testid="adm-client-client-hidden"]');
    assert.equal(await text('[data-testid="adm-editor-title"]'), 'Сведения недоступны');
    assert.equal(await disabled('[data-testid="adm-client-name"]'), true);
    assert.equal(await disabled('[data-testid="adm-client-limit"]'), true);
    assert.equal(await exists('[data-testid="adm-client-save"]'), false);
    await shot('17-hidden-details-readonly-dark.png');
  });

  await test('Роль по SSH недоступна при остановленной службе; после запуска приглашение снова выдаётся', async () => {
    await load();
    await page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records[0]; r.service.running=false; return true; })()`);
    await click('[data-testid="adm-client-new"]');
    assert.equal(await disabled('[data-testid="adm-role"]'), true);
    assert.match(await text('[data-testid="adm-role-hint"]'), /Изменение роли по SSH доступно при запущенной службе MIGA/);
    await shot('18-role-restricted-dark.png');
    await page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records[0]; r.service.running=true; return true; })()`);
    await click('[data-testid="admin-tab-clients"]').catch(() => {});
    await click('[data-testid="adm-client-back"]');
    await click('[data-testid="adm-client-new"]');
    await setInput('[data-testid="adm-client-name"]', 'Администратор после запуска');
    await setInput('[data-testid="adm-client-days"]', '3');
    await click('[data-testid="adm-role"]');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await accessState('a.source.clients.length'), 6);
    assert.equal(await accessState(`a.clients.find(c=>c.name==='Администратор после запуска').pending`), true);
  });

  await test('Обе темы × обычное/минимальное окно: роли, редактор и сеансы без горизонтального overflow', async () => {
    const cases = [['dark', 984, 562, 'dark-normal'], ['light', 984, 562, 'light-normal'], ['dark', 839, 522, 'dark-min'], ['light', 839, 522, 'light-min']];
    for (const [theme, w, h, tag] of cases) {
      await load(); await setView(theme, w, h);
      assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), theme);
      let g = await page.eval(`(() => { const e=document.querySelector('.w1412-inv-frame'), r=e.getBoundingClientRect(); return {w:r.width,h:r.height,sw:e.scrollWidth,cw:e.clientWidth}; })()`);
      assert.ok(g.sw <= g.cw + 1, tag + ' roles horizontal overflow: ' + g.sw + '/' + g.cw);
      await shot('20-roles-' + tag + '.png');
      await click('[data-testid="adm-client-client-alpha"]');
      assert.equal(await exists('[data-testid="adm-client-editor"]'), true);
      g = await page.eval(`(() => { const e=document.querySelector('.w1412-editor'), r=e.getBoundingClientRect(); return {w:r.width,h:r.height,sw:e.scrollWidth,cw:e.clientWidth}; })()`);
      assert.ok(g.sw <= g.cw + 1, tag + ' editor horizontal overflow: ' + g.sw + '/' + g.cw);
      await shot('21-role-editor-' + tag + '.png');
      await click('[data-testid="adm-client-back"]');
      await click('[data-testid="admin-tab-sessions"]');
      assert.equal(await text('[data-testid="sv-sessions-heading"]'), 'Сеансы · 3');
      g = await page.eval(`(() => { const e=document.querySelector('.w1412-inv-frame'), r=e.getBoundingClientRect(); return {w:r.width,h:r.height,sw:e.scrollWidth,cw:e.clientWidth}; })()`);
      assert.ok(g.sw <= g.cw + 1, tag + ' sessions horizontal overflow: ' + g.sw + '/' + g.cw);
      await shot('22-sessions-' + tag + '.png');
    }
  });

  await test('Обычная навигация и независимость VPS: из списка администрирования открывается modern-слой, данные двух серверов не смешиваются', async () => {
    await load('servers-admin-list-dark');
    assert.equal(await page.eval(`document.querySelectorAll('.w1412-sv-admin-row').length`), 3);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records.every(r=>!!r.access)`), true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.sessions.length`), 3);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[1].access.sessions.length`), 1);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[2].access.sessions.length`), 0);
    const southBefore = await page.eval(`JSON.stringify(MigaDesign.win1412.getState().serversAdmin.records[1].access.source)`);
    await click('[data-testid="admin-row-vps-north"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await exists('[data-testid="adm-client-client-alpha"]'), true);
    await click('[data-testid="adm-client-new"]');
    await setInput('[data-testid="adm-client-name"]', 'Только для Севера');
    await setInput('[data-testid="adm-client-days"]', '4');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.source.clients.some(c=>c.name==='Только для Севера')`), true);
    assert.equal(await page.eval(`JSON.stringify(MigaDesign.win1412.getState().serversAdmin.records[1].access.source)`), southBefore);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[1].access.source.clients.some(c=>c.name==='Только для Севера')`), false);
    // Назад в карточку Севера, затем в список и в карточку Юга.
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    assert.equal(await exists('[data-testid="admin-row-vps-south"]'), true);
    await click('[data-testid="admin-row-vps-south"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.selectedId`), 'vps-south');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().server.name`), 'Юг');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[1].access.sessions[0].id`), 'sess-south');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[1].access.source.clients.some(c=>c.name==='Только для Севера')`), false);
    // В Юге свои сеансы: после вкладки — «Сеансы · 1».
    await click('[data-testid="admin-tab-sessions"]');
    assert.equal(await text('[data-testid="sv-sessions-heading"]'), 'Сеансы · 1');
    assert.equal(await exists('[data-testid="adm-session-sess-south"]'), true);
    assert.equal(await exists('[data-testid="adm-session-sess-alpha"]'), false);
  });

  await test('Обычное открытие макета: modern-список из 8 строк с первого кадра; Сеансы→Приглашения не подменяют данные; все 3 VPS доступны', async () => {
    await load('ref-invitations');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await exists('[data-testid="invitations-list"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records.length`), 3);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records.every(r=>!!r.access && r.access.source.clients.length>0)`), true);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
    const shapeBefore = await page.eval(`JSON.stringify(MigaDesign.win1412.getState().serversAdmin.records[0].access.clients.map(c=>({id:c.id,name:c.name,role:c.role,expiryAt:c.expiryAt,limit:c.limit,sessions:c.sessions})))`);
    await click('[data-testid="admin-tab-sessions"]'); await click('[data-testid="admin-tab-clients"]');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
    assert.equal(await page.eval(`JSON.stringify(MigaDesign.win1412.getState().serversAdmin.records[0].access.clients.map(c=>({id:c.id,name:c.name,role:c.role,expiryAt:c.expiryAt,limit:c.limit,sessions:c.sessions})))`), shapeBefore);
    await click('[data-testid="admin-back"]');
    assert.equal(await exists('[data-testid="admin-card"]'), true);
    await click('[data-testid="open-server-management"]');
    assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.selectedId`), 'vps-north');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
    assert.match(await text('[data-testid="adm-clients-list"]'), /Рабочий ноутбук для тестов/);
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    for (const [id, name] of [['vps-south', 'Юг'], ['vps-west', 'Запад']]) {
      await click(`[data-testid="admin-row-${id}"] .w1412-sv-admin-open`);
      await click('[data-testid="open-server-management"]');
      assert.equal(await exists('[data-testid="adm-clients-list"]'), true);
      assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.selectedId`), id);
      assert.equal(await page.eval(`MigaDesign.win1412.getState().server.name`), name);
      assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records.every(r=>r.access && Array.isArray(r.access.clients))`), true);
      assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-synthetic-id-"]').length`), 8);
      assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[${id === 'vps-south' ? 1 : 2}].access.clients[0].name`), 'Тест');
      await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    }
  });

  await test('Два одноимённых VPS с общими id клиентов: реальные правки/отключение на первом не меняют второй; лимиты, ревизии и сеансы изолированы', async () => {
    const record = (id, expr) => page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id===${js(id)}); return ${expr}; })()`);
    await load('servers-admin-same-name-dark');
    assert.deepEqual(await page.eval(`Array.from(document.querySelectorAll('.w1412-sv-admin-row-name')).map(e=>e.textContent.trim())`), ['Одинаковый узел', 'Одинаковый узел']);
    assert.equal(await page.eval(`(() => { const rs=MigaDesign.win1412.getState().serversAdmin.records; return rs[0].access.source.clients[0].id===rs[1].access.source.clients[0].id && rs[0].access.source.clients[0].id==='client-alpha'; })()`), true);
    assert.equal(await record('vps-same-vpn', 'r.access.capabilities.client_roles && r.access.capabilities.admin_claim && r.access.capabilities.client_expiry'), true);
    await click('[data-testid="admin-row-vps-same-ssh"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.selectedId`), 'vps-same-ssh');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="adm-client-client-"]').length`), 5);
    const secondBefore = await record('vps-same-vpn', 'JSON.stringify(r.access.source)');
    await click('[data-testid="adm-client-client-alpha"]');
    await setInput('[data-testid="adm-client-name"]', 'Первый VPS — имя');
    await setInput('[data-testid="adm-client-limit"]', '2');
    await click('[data-testid="adm-client-save"]');
    await click('[data-testid="adm-client-client-alpha"]');
    await click('[data-testid="adm-client-disconnect"]'); await click('[data-testid="adm-confirm-submit"]');
    await click('[data-testid="adm-client-back"]');
    await click('[data-testid="adm-clients-configure"]'); await setInput('[data-testid="adm-max-sessions"]', '48'); await click('[data-testid="adm-clients-save-limit"]');
    assert.match(await text('[data-testid="adm-clients-general-limit"]'), /48/);
    const firstAfter = await record('vps-same-ssh', `JSON.stringify(r.access.clients.find(c=>c.id==='client-alpha'))`);
    assert.equal(await record('vps-same-ssh', `r.settings.maxSessions`), 48);
    assert.equal(await record('vps-same-ssh', `r.access.clients.find(c=>c.id==='client-alpha').sessions`), 0);
    assert.match(firstAfter, /Первый VPS — имя/); assert.match(firstAfter, /"revision":5/);
    assert.equal(await record('vps-same-vpn', 'JSON.stringify(r.access.source)'), secondBefore, 'первый VPS не изменил данные второго');
    await shot('24-same-name-first-vps-dark.png');
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    assert.equal(await exists('[data-testid="admin-row-vps-same-vpn"]'), true);
    await click('[data-testid="admin-row-vps-same-vpn"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.selectedId`), 'vps-same-vpn');
    assert.equal(await record('vps-same-vpn', `r.access.clients.find(c=>c.id==='client-alpha').name`), 'Тестовый ноутбук');
    assert.equal(await record('vps-same-vpn', `r.access.clients.find(c=>c.id==='client-alpha').sessions`), 1);
    // Второй: имя/лимит + повышение (создаёт отдельное pending-приглашение, исходную запись не меняет), затем отключение его сеанса и свой лимит сервера.
    await click('[data-testid="adm-client-client-alpha"]');
    await setInput('[data-testid="adm-client-name"]', 'Второй VPS — имя');
    await setInput('[data-testid="adm-client-limit"]', '3');
    await click('[data-testid="adm-role"]');
    await click('[data-testid="adm-client-save"]');
    assert.match(await text('[data-testid="adm-confirm-message"]'), /Создать отдельное приглашение администратора/);
    await click('[data-testid="adm-confirm-submit"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Второй VPS — имя');
    await click('[data-testid="adm-client-save"]');
    assert.equal(await record('vps-same-vpn', 'r.access.clients.length'), 6);
    assert.equal(await record('vps-same-vpn', `r.access.clients.some(c=>c.pending && c.name==='Второй VPS — имя')`), true);
    await click('[data-testid="adm-client-client-alpha"]');
    await click('[data-testid="adm-client-disconnect"]'); await click('[data-testid="adm-confirm-submit"]');
    await click('[data-testid="adm-client-back"]');
    await click('[data-testid="adm-clients-configure"]'); await setInput('[data-testid="adm-max-sessions"]', '77'); await click('[data-testid="adm-clients-save-limit"]');
    assert.equal(await record('vps-same-vpn', 'r.settings.maxSessions'), 77);
    assert.equal(await record('vps-same-vpn', `r.access.clients.find(c=>c.id==='client-alpha').sessions`), 0);
    assert.equal(await record('vps-same-vpn', `r.access.clients.find(c=>c.id==='client-alpha').revision`), 4);
    assert.equal(await record('vps-same-vpn', `r.access.clients.find(c=>c.id==='client-alpha').name`), 'Тестовый ноутбук');
    const secondAfter = await record('vps-same-vpn', 'JSON.stringify(r.access.source)');
    await shot('25-same-name-second-vps-dark.png');
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]');
    await click('[data-testid="admin-row-vps-same-ssh"] .w1412-sv-admin-open');
    await click('[data-testid="open-server-management"]');
    assert.equal(await record('vps-same-ssh', 'JSON.stringify(r.access.clients.find(c=>c.id===\'client-alpha\'))'), firstAfter);
    assert.equal(await record('vps-same-ssh', 'r.settings.maxSessions'), 48);
    assert.equal(await record('vps-same-ssh', 'r.access.clients.length'), 5);
    assert.equal(await record('vps-same-ssh', `r.access.clients.some(c=>c.pending && c.name==='Второй VPS — имя')`), false);
    assert.equal(await record('vps-same-vpn', 'JSON.stringify(r.access.source)'), secondAfter);
  });

  await test('Несохранённый черновик при уходе через боковую панель: отмена сохраняет поля, подтверждение переходит и отбрасывает правку', async () => {
    await load('admin-card-dark');
    await click('[data-testid="open-server-management"]');
    await click('[data-testid="adm-client-client-alpha"]');
    await setInput('[data-testid="adm-client-name"]', 'Черновик для боковой панели');
    await click('[data-testid="nav-tunnel"]');
    assert.equal(await exists('[data-testid="adm-confirm-dialog"]'), true);
    assert.equal(await text('[data-testid="adm-confirm-message"]'), 'Отказаться от несохранённых изменений приглашения?');
    assert.equal((await snapshot()).section, 'invitations');
    await shot('26-sidebar-draft-guard-dark.png');
    await click('[data-testid="adm-confirm-cancel"]');
    assert.equal((await snapshot()).section, 'invitations');
    assert.equal(await page.eval(`document.querySelector('[data-testid="adm-client-name"]').value`), 'Черновик для боковой панели');
    await click('[data-testid="nav-tunnel"]'); await click('[data-testid="adm-confirm-submit"]');
    assert.equal((await snapshot()).section, 'tunnel');
    assert.equal(await exists('[data-testid="tunnel-screen"]'), true);
    assert.equal(await exists('[data-testid="adm-client-editor"]'), false);
    assert.equal(await page.eval(`MigaDesign.win1412.getState().serversAdmin.records[0].access.source.clients.find(c=>c.id==='client-alpha').name`), 'Тестовый ноутбук');
  });

  await test('Только локальные ресурсы, без JS-исключений', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер администрирования (роли и сеансы) 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-admin-access-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) { /* browser may close before replying */ }
  try { browser.child.kill(); } catch (_) { /* already closed */ }
}
