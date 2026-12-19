// Windows 1.4.12 Import/Export real-browser checks (CDP mouse/keyboard, virtual files only).
// Run: node design/tests/browser-exchange-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'exchange');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const js = (value) => JSON.stringify(value);

async function test(name, fn) {
  try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); }
  catch (e) { checks.push({ name, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + name + '\n' + (e.stack || e)); }
}
const text = (selector) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(selector)}))`);
const exists = (selector) => page.eval(`!!document.querySelector(${js(selector)})`);
const disabled = (selector) => page.eval(`((e)=>e ? e.disabled : null)(document.querySelector(${js(selector)}))`);
const shot = (name) => page.screenshot(path.join(outDir, name));
const load = async (id) => { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(35); };
const click = async (selector, wait = 35) => { await page.click(selector); await sleep(wait); };
const setSelect = async (selector, value) => {
  const out = await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('not found: ' + ${js(selector)}); e.value=${js(String(value))}; e.dispatchEvent(new Event('change',{bubbles:true})); return e.value; })()`);
  await sleep(30); return out;
};
const setInput = async (selector, value) => {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('not found: ' + ${js(selector)}); e.focus(); e.value=${js(String(value))}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(30);
};
const draft = () => page.eval(`(() => { const s=MigaDesign.win1412.getState(); const x=MigaDesign.win1412exchange; return x.fingerprintDraft(x.draftOf(s)); })()`);
const state = (expr) => page.eval(`(() => { const s=MigaDesign.win1412.getState(); return ${expr}; })()`);
async function setView(theme, width, height) {
  await page.eval(`(() => { const api=MigaDesign.win1412, s=api.getState(); s.viewport={width:${width},height:${height}}; s.windowMaximized=false; api.setTheme(${js(theme)}, true); return true; })()`);
  await sleep(30);
}
async function geometryCheck(w, h, label) {
  const g = await page.eval(`(() => {
    const q=s=>{const e=document.querySelector(s);if(!e)return null;const r=e.getBoundingClientRect();return {x:r.x,y:r.y,w:r.width,h:r.height,right:r.right,bottom:r.bottom,cw:e.clientWidth,ch:e.clientHeight,sw:e.scrollWidth,sh:e.scrollHeight};};
    return { frame:q('[data-testid="app-frame"]'), page:q('[data-testid="exchange-screen"]'), panel:q('.w1412-ex-panel'), footer:q('.w1412-ex-footer'), main:q('[data-testid="win1412-main"]') };
  })()`);
  assert.equal(Math.round(g.frame.w), w, label + ': frame width'); assert.equal(Math.round(g.frame.h), h, label + ': frame height');
  assert.ok(g.footer, label + ': footer exists');
  assert.ok(g.footer.bottom <= g.frame.bottom + 1, label + ': footer clipped below frame');
  assert.ok(g.footer.y >= g.frame.y, label + ': footer above frame');
  assert.ok(g.page.sw <= g.page.cw + 1, label + ': horizontal page overflow ' + g.page.sw + '/' + g.page.cw);
  assert.ok(g.footer.sw <= g.footer.cw + 1, label + ': horizontal footer overflow ' + g.footer.sw + '/' + g.footer.cw);
  return g;
}

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!window.MigaDesign.win1412`, 15000);

  await test('Импорт: пустой экран, файловый диалог, отмена и загрузка v2-пакета', async () => {
    await load('exchange-import-dark');
    assert.equal(await text('[data-testid="ex-file-name"]'), 'Файл не выбран');
    assert.equal(await exists('[data-testid="ex-import-empty"]'), true);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), true);
    await shot('01-exchange-import-empty-dark.png');
    await click('[data-testid="ex-file-choose"]'); assert.equal(await exists('[data-testid="ex-file-dialog"]'), true);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-file-option-"]').length`), 7);
    await shot('02-exchange-file-dialog-dark.png');
    await click('[data-testid="ex-file-dialog-cancel"]'); assert.equal(await exists('[data-testid="ex-file-dialog"]'), false);
    assert.equal(await state('s.exchange.loaded'), false);
    await click('[data-testid="ex-file-choose"]');
    await click('[data-testid="ex-file-option-miga-profile-пример.miga"]');
    assert.equal(await exists('[data-testid="ex-import-content"]'), true);
    assert.equal(await text('[data-testid="ex-file-name"]'), 'miga-profile-пример.miga');
    assert.equal(await exists('[data-testid="ex-preview-changes"]'), true);
    assert.match(await text('[data-testid="ex-preview"]'), /TCP MSS: 1400 байт → 1380 байт/);
    assert.match(await text('[data-testid="ex-preview"]'), /new\.example →|new\.example.*Стокгольм/);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), false);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-import-server-"]').length`), 2);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-import-rule-"]').length`), 7);
    await shot('03-exchange-import-preview-dark.png');
  });

  await test('Живой выбор опций инвалидирует предпросмотр; выборочный импорт только настроек переносится в Настройки', async () => {
    await load('exchange-import-loaded-dark');
    await click('[data-testid="ex-import-settings"]');
    assert.doesNotMatch(await text('[data-testid="ex-preview"]'), /TCP MSS/);
    await click('[data-testid="ex-import-clear-all"]');
    assert.equal(await exists('[data-testid="ex-preview"]'), false);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), true);
    assert.match(await text('[data-testid="ex-notice"]'), /Выберите данные для импорта/);
    await shot('04-exchange-import-cleared-notice-dark.png');
    await click('[data-testid="ex-import-select-all"]'); assert.equal(await disabled('[data-testid="ex-import-save"]'), false);
    await click('[data-testid="ex-import-clear-all"]'); await click('[data-testid="ex-import-settings"]');
    assert.equal(await disabled('[data-testid="ex-import-save"]'), false);
    assert.equal(await exists('[data-testid="ex-preview-unchanged"]'), true);
    assert.doesNotMatch(await text('[data-testid="ex-preview"]'), /Добавить маршрут/);
    await shot('05-exchange-import-settings-only-dark.png');
    const before = await state('JSON.stringify(s.tunnel.profiles)');
    const beforeRoutes = await state('JSON.stringify(s.routes.lists)');
    await click('[data-testid="ex-import-save"]');
    assert.match(await text('[data-testid="ex-notice"]'), /Настройки импортированы.*Применить изменения/);
    assert.equal(await state('s.preferences.mss'), '1380'); assert.equal(await state('s.preferences.dns'), false);
    assert.equal(await state('JSON.stringify(s.tunnel.profiles)'), before);
    assert.equal(await state('JSON.stringify(s.routes.lists)'), beforeRoutes);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), true);
    await shot('06-exchange-import-applied-dark.png');
    await click('[data-testid="nav-preferences"]');
    assert.equal(await state('s.section'), 'preferences');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-mss"]').value`), '1380');
    assert.equal(await page.eval(`document.querySelector('[data-testid="pref-dns"]').checked`), false);
  });

  await test('Отмена файлового диалога не сбрасывает загруженный файл и не меняет общий черновик', async () => {
    await load('exchange-import-loaded-dark');
    const before = await draft();
    await click('[data-testid="ex-file-choose"]'); await page.key('Escape', 'Escape'); await sleep(40);
    assert.equal(await exists('[data-testid="ex-file-dialog"]'), false);
    assert.equal(await text('[data-testid="ex-file-name"]'), 'miga-profile-пример.miga');
    assert.equal(await exists('[data-testid="ex-import-content"]'), true);
    assert.equal(await draft(), before);
  });

  await test('Перенос между экранами: изменение DNS устаревает предпросмотр → ошибка → повтор → импорт', async () => {
    await load('exchange-import-loaded-dark');
    await click('[data-testid="nav-preferences"]');
    await click('[data-testid="pref-dns"]');
    assert.equal(await state('s.preferences.dns'), false);
    await click('[data-testid="nav-exchange"]');
    assert.equal(await state('!!s.exchange.preview'), true);
    await click('[data-testid="ex-import-save"]');
    assert.match(await text('[data-testid="ex-notice"]'), /Настройки были изменены/);
    assert.equal(await state('s.preferences.mss'), '1400');
    assert.equal(await disabled('[data-testid="ex-import-save"]'), true);
    assert.equal(await exists('[data-testid="ex-import-retry"]'), false);
    assert.equal(await exists('[data-testid="ex-import-cancel"]'), false);
    assert.equal(await disabled('[data-testid="ex-import-settings"]'), true);
    assert.equal(await disabled('[data-testid="ex-import-select-all"]'), true);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid="ex-import-matching"]').length`), 0);
    await shot('07-exchange-import-stale-error-dark.png');
    // ConfigurationExchangePage.xaml.cs: после SaveImport_Click выбор заблокирован,
    // повтор — обычный выбор файла заново → LoadImportAsync → RefreshImportSelectionAsync.
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-profile-пример.miga"]');
    assert.equal(await state('!!s.exchange.preview'), true);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), false);
    assert.equal(await disabled('[data-testid="ex-import-settings"]'), false);
    await shot('08-exchange-import-retried-dark.png');
    await click('[data-testid="ex-import-save"]');
    assert.equal(await state('s.preferences.mss'), '1380');
    assert.equal(await state('s.tunnel.profiles[0].enabled'), true);
    assert.equal(await disabled('[data-testid="ex-import-settings"]'), true);
    await click('[data-testid="nav-servers"]');
    assert.equal(await page.eval(`document.querySelector('[data-testid="vpn-row-enabled-profile-stockholm"]').checked`), true);
  });

  await test('Неразрешённые цели: предпросмотр закрыт до ручного выбора, затем два сервера и новый узел применяются', async () => {
    await load('exchange-unresolved-dark');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-import-target-"]').length`), 2);
    assert.equal(await exists('[data-testid="ex-preview"]'), false);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), true);
    assert.match(await text('[data-testid="ex-notice"]'), /Выберите цели для неоднозначных записей/);
    await shot('09-exchange-unresolved-initial-dark.png');
    await setSelect('[data-testid="ex-import-target-0"]', '0');
    assert.equal(await exists('[data-testid="ex-preview"]'), false);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), true);
    await setSelect('[data-testid="ex-import-target-1"]', 'new');
    assert.equal(await state('!!s.exchange.preview'), true);
    assert.equal(await disabled('[data-testid="ex-import-save"]'), false);
    assert.equal(await page.eval(`document.querySelector('[data-testid="ex-import-target-0"]').value`), '0');
    assert.equal(await page.eval(`document.querySelector('[data-testid="ex-import-target-1"]').value`), 'new');
    assert.match(await text('[data-testid="ex-preview-changes"]'), /Спорный узел B.*Добавить сервер/);
    assert.match(await text('[data-testid="ex-preview-changes"]'), /Добавить сервер «Осло · тест»/);
    await shot('10-exchange-unresolved-resolved-dark.png');
    await click('[data-testid="ex-import-save"]');
    assert.equal(await state('s.tunnel.profiles.length'), 4);
    assert.equal(await state(`s.tunnel.profiles.find(p=>p.name==='Спорный узел B').manualRules.apps.includes('shared-b.exe')`), true);
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-unresolved-пример.miga"]');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-import-target-"]').length`), 0);
    assert.equal(await state('s.exchange.matching.rows.every(r=>r.target!==null)'), true);
  });

  await test('Android-пакет показывает пропуск приложений и строгого режима; приложения не попадают в черновик', async () => {
    await load('exchange-import-dark');
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-android-пример.miga"]');
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-import-rule-"]').length`), 2);
    assert.equal(await page.eval(`document.querySelectorAll('[data-testid^="ex-import-rule-"] span').length > 0 && Array.from(document.querySelectorAll('[data-testid^="ex-import-rule-"]')).some(x=>x.textContent.includes('org.example'))`), false);
    assert.match(await text('[data-testid="ex-preview-skipped"]'), /Строгий режим применяется в Android/);
    assert.match(await text('[data-testid="ex-preview-skipped"]'), /Назначения приложений Android \(2\)/);
    await shot('11-exchange-android-skipped-dark.png');
    const beforeApps = await state('JSON.stringify(s.tunnel.profiles[1].manualRules.apps)');
    await click('[data-testid="ex-import-save"]');
    assert.equal(await state('JSON.stringify(s.tunnel.profiles[1].manualRules.apps)'), beforeApps);
    assert.equal(await state(`s.tunnel.profiles[1].manualRules.domains.includes('android.example')`), true);
  });

  await test('Битый .miga: ошибка без изменений, затем выбор исправного файла повторно строит предпросмотр', async () => {
    await load('exchange-import-dark'); const before = await draft();
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-damaged.miga"]');
    assert.equal(await state('s.exchange.loaded'), false); assert.equal(await state('s.exchange.source'), null);
    assert.match(await text('[data-testid="ex-notice"]'), /Некорректный или неподдерживаемый/);
    assert.equal(await text('[data-testid="ex-file-name"]'), 'miga-damaged.miga');
    assert.equal(await draft(), before);
    await shot('12-exchange-invalid-file-dark.png');
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-profile-пример.miga"]');
    assert.equal(await state('s.exchange.loaded'), true); assert.equal(await exists('[data-testid="ex-preview-changes"]'), true);
  });

  await test('Новый сервер с приглашением: предпросмотр AddAccess и включение в общем черновике', async () => {
    await load('exchange-import-dark');
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-invite-пример.miga"]');
    assert.match(await text('[data-testid="ex-preview-changes"]'), /Добавить VPN-доступ «Осло · приглашение»/);
    await shot('13-exchange-invite-preview-dark.png');
    await click('[data-testid="ex-import-save"]');
    assert.equal(await state(`(() => { const p=s.tunnel.profiles.find(x=>x.name==='Осло · приглашение'); return !!p && p.enabled && !p.requiresInvitation && p.profileId.length===32; })()`), true);
  });

  await test('Личный файл без правил открывает общий импорт приглашения и сохраняет неактивный профиль', async () => {
    await load('exchange-import-dark');
    const before = await draft();
    const choose = async () => {
      await click('[data-testid="ex-file-choose"]');
      await click('[data-testid="ex-file-option-miga-personal-invite-пример.miga"]');
      assert.equal(await text('[data-testid="sv-dialog-title"]'), 'Импорт приглашения');
      assert.match(await text('[data-testid="sv-unified-server"]'), /Осло · личное приглашение/);
      assert.equal(await exists('[data-testid="ex-import-content"]'), false);
    };
    await choose();
    await click('[data-testid="sv-modal-cancel"]');
    assert.equal(await draft(), before);
    await choose();
    await click('[data-testid="sv-modal-confirm"]');
    assert.equal(await exists('[data-testid="sv-dialog"]'), false);
    assert.equal(await state(`(() => {
      const server = s.tunnel.profiles.find((p) => p.name === 'Осло · личное приглашение');
      return !!server && !server.enabled && !server.requiresInvitation &&
        s.tunnel.persistedProfiles.some((p) => p.id === server.id && !p.enabled);
    })()`), true);
  });

  await test('Экспорт: сводка, снятие всех опций, подтверждение/отмена, диалог имени и виртуальный файл', async () => {
    await load('exchange-export-dark');
    const initialFiles = await state('s.exchange.files');
    assert.match(await text('[data-testid="ex-export-summary"]'), /miga-user v2 ·/);
    assert.match(await text('[data-testid="ex-export-summary"]'), /Из списков передаются только выбранные правила/);
    assert.equal(await disabled('[data-testid="ex-export-save"]'), false);
    await shot('14-exchange-export-dark.png');
    await click('[data-testid="ex-export-settings"]');
    assert.equal(await state('s.exchange.exported.settings'), false);
    assert.match(await text('[data-testid="ex-export-summary"]'), /^miga-user v2/);
    await click('[data-testid="ex-export-clear-all"]');
    assert.equal(await text('[data-testid="ex-export-summary"]'), 'Выберите данные для экспорта.');
    assert.equal(await disabled('[data-testid="ex-export-save"]'), true);
    await click('[data-testid="ex-export-select-all"]');
    await click('[data-testid="ex-export-save"]');
    assert.equal(await exists('[data-testid="ex-export-confirm-dialog"]'), true);
    assert.match(await text('[data-testid="ex-export-confirm-message"]'), /^miga-user v2/m);
    assert.match(await text('[data-testid="ex-export-confirm-dialog"]'), /Продолжить выгрузку\?/);
    await shot('15-exchange-export-confirm-dark.png');
    await click('[data-testid="ex-export-confirm-cancel"]');
    assert.equal(await exists('[data-testid="ex-export-confirm-dialog"]'), false);
    assert.equal(await state('s.exchange.lastExport'), null);
    assert.deepEqual(await state('s.exchange.files'), initialFiles);
    await click('[data-testid="ex-export-save"]'); await click('[data-testid="ex-export-confirm"]');
    assert.equal(await exists('[data-testid="ex-export-save-dialog"]'), true);
    assert.equal(await page.eval(`document.querySelector('[data-testid="ex-export-filename"]').value`), 'miga-settings.miga');
    await shot('16-exchange-export-save-dialog-dark.png');
    await click('[data-testid="ex-export-save-file"]');
    assert.match(await text('[data-testid="ex-notice"]'), /Сохранён файл «miga-settings.miga»/);
    assert.equal(await state('s.exchange.lastExport'), 'miga-settings.miga');
    assert.equal(await state('s.exchange.files.includes("miga-settings.miga")'), true);
    const obj = await state(`JSON.parse(s.exchange.documents['miga-settings.miga'])`);
    assert.equal(obj.format, 'miga-user'); assert.equal(obj.version, 2); assert.equal(obj.servers.length, 2);
    assert.equal('invitation' in obj.servers[0], false);
    await shot('17-exchange-export-saved-dark.png');
    // Ошибка имени в локальном диалоге не создаёт файл.
    await click('[data-testid="ex-export-save"]'); await click('[data-testid="ex-export-confirm"]');
    await setInput('[data-testid="ex-export-filename"]', '../bad.miga');
    await click('[data-testid="ex-export-save-file"]');
    assert.match(await text('[data-testid="ex-export-filename-error"]'), /без пути/);
    await click('[data-testid="ex-export-save-cancel"]');
    assert.equal(await state('s.exchange.files.includes("../bad.miga")'), false);
  });

  await test('Точный состав экспорта: только один выбранный домен → одна строка routes_only без settings/routing', async () => {
    await load('exchange-export-dark');
    await click('[data-testid="ex-export-clear-all"]');
    await click('[data-testid="ex-export-rule-5"]');
    assert.equal(await state('Object.values(s.exchange.exported.rules).filter(Boolean).length'), 1);
    assert.match(await text('[data-testid="ex-export-summary"]'), /miga-user v2/);
    await shot('18-exchange-export-one-route-dark.png');
    await click('[data-testid="ex-export-save"]'); await click('[data-testid="ex-export-confirm"]'); await click('[data-testid="ex-export-save-file"]');
    const obj = await state(`JSON.parse(s.exchange.documents['miga-settings.miga'])`);
    assert.equal(obj.settings, undefined); assert.equal(obj.routing, undefined);
    assert.equal(obj.servers.length, 1); assert.equal(obj.servers[0].routes_only, true);
    assert.deepEqual(obj.servers[0].domains, ['openai.example']);
    assert.deepEqual(obj.servers[0].apps, []); assert.deepEqual(obj.servers[0].ipv4, []);
  });

  await test('Обратный импорт: виртуальный файл возвращает изменённые настройки, прежний черновик не потерян', async () => {
    await load('exchange-export-dark');
    const before = await draft();
    const effectiveBefore = await state('JSON.stringify(MigaDesign.win1412exchange.effectiveRoutes(MigaDesign.win1412exchange.draftOf(s)).map(r=>r.value).sort())');
    await click('[data-testid="ex-export-save"]'); await click('[data-testid="ex-export-confirm"]'); await click('[data-testid="ex-export-save-file"]');
    assert.equal(await draft(), before);
    await click('[data-testid="nav-preferences"]');
    await setInput('[data-testid="pref-mss"]', '1500'); await click('[data-testid="pref-dns"]');
    assert.equal(await state('s.preferences.mss'), '1500'); assert.equal(await state('s.preferences.dns'), false);
    await click('[data-testid="nav-exchange"]'); // export refresh happens on entering the page
    await click('[data-testid="ex-tab-import"]');
    await click('[data-testid="ex-file-choose"]'); await click('[data-testid="ex-file-option-miga-settings.miga"]');
    assert.match(await text('[data-testid="ex-preview-changes"]'), /TCP MSS: 1500 байт → 1400 байт/);
    assert.match(await text('[data-testid="ex-preview-changes"]'), /Встроенный DNS-резолвер: выключен → включён/);
    await shot('19-exchange-import-exported-file-dark.png');
    await click('[data-testid="ex-import-save"]');
    assert.equal(await state('s.preferences.mss'), '1400'); assert.equal(await state('s.preferences.dns'), true);
    const effectiveAfter = await state('JSON.stringify(MigaDesign.win1412exchange.effectiveRoutes(MigaDesign.win1412exchange.draftOf(s)).map(r=>r.value).sort())');
    assert.equal(effectiveAfter, effectiveBefore);
  });

  await test('Обе темы × обычное и минимальное окно: импорт и экспорт кликаются, футер не обрезан, горизонтальной прокрутки нет', async () => {
    const cases = [
      ['dark', 984, 562, 'dark-normal'], ['light', 984, 562, 'light-normal'],
      ['dark', 839, 522, 'dark-min'], ['light', 839, 522, 'light-min']
    ];
    for (const [theme, w, h, tag] of cases) {
      await load('exchange-import-loaded-dark'); await setView(theme, w, h);
      assert.equal(await page.eval(`document.querySelector('[data-testid="app-frame"]').dataset.theme`), theme);
      await geometryCheck(w, h, tag + ' import');
      assert.equal(await exists('[data-testid="ex-import-save"]'), true);
      await assertInsideFrame('[data-testid="ex-import-save"]');
      await shot('20-import-' + tag + '.png');
      await click('[data-testid="ex-tab-export"]');
      await geometryCheck(w, h, tag + ' export');
      assert.match(await text('[data-testid="ex-export-summary"]'), /miga-user v2/);
      await assertInsideFrame('[data-testid="ex-export-save"]');
      await shot('21-export-' + tag + '.png');
    }
    // Неразрешённые цели в минимальном светлом окне — оба селектора доступны и видны.
    await load('exchange-unresolved-dark'); await setView('light', 839, 522);
    await geometryCheck(839, 522, 'unresolved light min');
    assert.equal(await exists('[data-testid="ex-import-target-0"]'), true);
    assert.equal(await exists('[data-testid="ex-import-target-1"]'), true);
    await shot('22-unresolved-light-min.png');
  });

  await test('Сетевой контур и ошибки страницы: только локальные file://-ресурсы, без JS-исключений', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    const external = page.requestUrls.filter((u) => /^https?:/i.test(u));
    assert.deepEqual(external, []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер Импорта/Экспорта 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-exchange-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  await page.close(); browser.child.kill();
}

async function assertInsideFrame(selector) {
  const p = await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('click target missing'); e.scrollIntoView({block:'nearest'}); const r=e.getBoundingClientRect(); const f=document.querySelector('[data-testid="app-frame"]').getBoundingClientRect(); if(r.bottom>f.bottom+1||r.top<f.top-1) throw new Error('target outside app frame'); return true; })()`);
  assert.equal(p, true);
}
