// Real-browser checks for the standalone MIGA Android 1.4.12 (43) copy.
// Uses only the dependency-free CDP helper already present at design/tests/cdp.mjs and an
// isolated headless Chrome profile (no user profile, network, installs or system operations).
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from '../../tests/cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..');
const base = pathToFileUrl(path.join(root, 'index.html'));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const matchArgument = process.argv.find((arg) => arg.startsWith('--match='));
const only = matchArgument ? new RegExp(matchArgument.slice(8), 'i') : null;
const captureInvitations = process.argv.includes('--capture-invitations');
const results = [];
let failed = 0;
async function test(name, fn) {
  if (only && !only.test(name)) return;
  try { await fn(); results.push({ name, ok: true }); console.log('PASS', name); }
  catch (err) { failed++; results.push({ name, ok: false, error: String(err && err.message || err) }); console.log('FAIL', name, '-', String(err && err.message || err).split('\n')[0]); }
}
function assert(cond, message) { if (!cond) throw new Error(message || 'assertion failed'); }
function eq(a, b, message) { if (JSON.stringify(a) !== JSON.stringify(b)) throw new Error((message || 'not equal') + ': ' + JSON.stringify(a) + ' !== ' + JSON.stringify(b)); }

const browser = await launchBrowser({});
const page = browser.page;
const errorsFresh = () => { const e = page.errors.splice(0); if (e.length) throw new Error('browser errors: ' + e.join(' | ')); };

async function rect(selector, opts = {}) {
  return await page.eval(`(() => {
    const es=[...document.querySelectorAll(${JSON.stringify(selector)})].filter(e=>{const r=e.getBoundingClientRect();const s=getComputedStyle(e);return r.width>0&&r.height>0&&s.visibility!=='hidden'&&s.display!=='none'&&!e.disabled&&!e.closest('[hidden]');});
    const e=es[${Number(opts.index || 0)}]; if(!e) throw new Error('visible enabled selector not found: '+${JSON.stringify(selector)});
    e.scrollIntoView({block:'center',inline:'center'}); const r=e.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2,w:r.width,h:r.height};
  })()`);
}
async function rawClick(x, y) {
  await page.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
  await page.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 });
  await page.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 });
}
async function click(selector, opts = {}) { const r = await rect(selector, opts); await rawClick(r.x, r.y); await sleep(opts.wait == null ? 140 : opts.wait); }
async function clickText(text, opts = {}) {
  const r = await page.eval(`(() => {
    const norm=s=>String(s||'').replace(/\\s+/g,' ').trim(); const want=norm(${JSON.stringify(text)});
    const es=[...document.querySelectorAll('button,[role="button"],[role="tab"]')].filter(e=>{if(e.disabled)return false;const r=e.getBoundingClientRect(),s=getComputedStyle(e);if(r.width<=0||r.height<=0||s.visibility==='hidden'||s.display==='none')return false;const t=norm(e.innerText);return ${opts.exact ? 't===want' : 't===want||t.includes(want)'};});
    const e=es[${Number(opts.index || 0)}]; if(!e) throw new Error('button text not found: '+want); e.scrollIntoView({block:'center',inline:'center'}); const r=e.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2};
  })()`);
  await rawClick(r.x, r.y); await sleep(opts.wait == null ? 140 : opts.wait);
}
async function fill(selector, value, opts = {}) {
  const r = await rect(selector, opts); await rawClick(r.x, r.y); await sleep(50);
  await page.eval(`(() => { const e=document.querySelector(${JSON.stringify(selector)}); e.focus(); if(typeof e.select==='function') e.select(); return true; })()`);
  await page.send('Input.insertText', { text: String(value) }); await sleep(opts.wait == null ? 120 : opts.wait);
}
async function setSelect(id, value) {
  await page.eval(`(() => { const e=document.getElementById(${JSON.stringify(id)}); e.value=${JSON.stringify(value)}; e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(140);
}
async function scenario(id) { await page.eval(`MigaDesign.api.setScenario(${JSON.stringify(id)})`); await sleep(330); }
async function go(pageId) { await page.eval(`MigaDesign.api.goPage(${JSON.stringify(pageId)})`); await sleep(260); }
async function wait(expr, timeout = 5000) { await page.waitFor(expr, timeout, 50); }
const ui = () => page.eval('MigaDesign.api.getUi()');
const state = () => page.eval('MigaDesign.api.getState()');
const text = (sel = '#phone-frame') => page.eval(`document.querySelector(${JSON.stringify(sel)})?.innerText || ''`);
const isEmbeddedResource = (url) => url.startsWith('file:') || url.startsWith('data:font/ttf;base64,');

await page.navigate(base);
await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api');

await test('fresh file:// launch has no network requests and renders the tunnel', async () => {
  const t = await text(); assert(t.includes('MIGA') && t.includes('Подключиться')); eq((await ui()).page, 'tunnel'); eq((await state()).status.phase, 'IDLE');
  assert(page.requestUrls.every(isEmbeddedResource), 'unexpected network request: ' + page.requestUrls.filter((u) => !isEmbeddedResource(u)).join(', '));
  errorsFresh();
});

await test('every harness scenario renders without uncaught errors', async () => {
  const ids = await page.eval('Array.from(document.querySelector("#h-scenario").options).map(o=>o.value)');
  assert(ids.length >= 25, 'scenario list is unexpectedly short');
  for (const id of ids) { await scenario(id); assert((await text()).length > 30, 'blank phone for ' + id); errorsFresh(); }
  await scenario('work');
});

await test('real bottom-navigation clicks visit all four primary tabs', async () => {
  await click('[data-act="navPage"][data-page="servers"]'); eq((await ui()).page, 'servers'); assert((await text()).includes('Мои серверы'));
  await click('[data-act="navPage"][data-page="routes"]'); eq((await ui()).page, 'routes'); await sleep(260); assert((await text()).includes('Создать'));
  await click('[data-act="navPage"][data-page="transfer"]'); eq((await ui()).page, 'transfer'); assert((await text()).includes('Выбрать файл…'));
  await click('[data-act="navPage"][data-page="tunnel"]'); eq((await ui()).page, 'tunnel'); errorsFresh();
});

await test('tunnel: system VPN permission, confirmation, stop and back handling', async () => {
  await scenario('work'); await click('[data-act="tunnelButton"]'); await sleep(380);
  eq((await ui()).modal.kind, 'vpnPermission'); assert((await text()).includes('Запрос на подключение VPN'));
  await click('[data-act="vpnPermissionAllow"]'); await wait('MigaDesign.api.getState().status.phase === "REPLIED"', 5000);
  assert((await text()).includes('Подключено · Трафик по правилам') || (await text()).includes('Ответ сервера подтверждён'));
  await click('[data-act="tunnelButton"]'); await wait('MigaDesign.api.getState().status.phase === "IDLE"', 2500); errorsFresh();
});

await test('MIGA-31: add VPN via text with one confirmation, save neutral access and reload', async () => {
  await scenario('work'); await click('[data-act="navPage"][data-page="servers"]');
  const before = (await state()).settings.profiles.length;
  await click('[data-act="addConnection"]'); eq((await ui()).editor, 'ADD'); assert((await text()).includes('Импорт приглашения'));
  await click('[data-act="openImportText"]'); await fill('#paste-input', 'miga2:demo-sweden-2026'); await click('[data-act="importTextContinue"]');
  eq((await ui()).modal.kind, 'personalInvitation'); assert((await text()).includes('Добавить VPN-доступ в «Мои серверы»')); assert((await text()).includes('Швеция · Стокгольм'));
  await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal');
  let s = await state(); eq(s.settings.profiles.length, before + 1); eq((await ui()).editor, 'NONE'); eq((await ui()).page, 'servers'); assert(s.settings.profiles.some((p) => p.name === 'Швеция · Стокгольм'));
  await click('[data-act="navPage"][data-page="tunnel"]'); eq(await page.eval('!!document.querySelector("[data-act=applyChanges]")'), false);
  eq(s.savedSettings.profiles.length, before + 1); assert(!s.savedSettings.profiles.find((p) => p.address === '203.0.113.80').enabled);
  await page.navigate(base); await wait('!!window.MigaDesign && !!window.MigaDesign.api'); await sleep(250);
  s = await state(); assert(s.settings.profiles.some((p) => p.name === 'Швеция · Стокгольм'), 'added profile was not restored after reload'); errorsFresh();
});

await test('server row: rename, toggle and delete a connection', async () => {
  await scenario('work'); await click('[data-act="navPage"][data-page="servers"]');
  const finId = (await state()).settings.profiles.find((p) => p.name.startsWith('Финляндия · Хельсинки')).id;
  await click(`[data-act="toggleServerMenu"][data-id="${finId}"]`); await click('[data-act="openRenameProfile"]');
  await fill('#rename-profile-input', 'Финляндия · Север'); await click('[data-act="renameProfileSave"]');
  let s = await state(); assert(s.settings.profiles.some((p) => p.name === 'Финляндия · Север'));
  await click('[data-act="goTunnel"]'); await click('[data-act="navPage"][data-page="servers"]');
  const gerId = s.settings.profiles.find((p) => p.name.startsWith('Германия')).id;
  const nlId = s.settings.profiles.find((p) => p.name.startsWith('Нидерланды')).id;
  await click(`[data-act="toggleServerMenu"][data-id="${gerId}"]`); await click(`[data-act="openDeleteProfile"][data-id="${gerId}"]`);
  assert((await text()).includes('оно исчезнет из списка маршрутов') || (await text()).includes('Приглашение, SSH и правила сохранятся'));
  await click('[data-act="closeModal"]');
  await click(`[data-act="toggleServerMenu"][data-id="${nlId}"]`); await click(`[data-act="openDeleteProfile"][data-id="${nlId}"]`);
  assert((await text()).includes('Удалить подключение')); await click('[data-act="deleteProfileConfirm"]');
  s = await state(); assert(!s.settings.profiles.some((p) => p.id === nlId), 'profile still exists after delete'); assert(!Object.values(s.settings.assignments).includes(nlId), 'assignments were not cleaned'); errorsFresh();
});

await test('theme, IPv6 settings, width 360/480 and fontScale are live and persisted', async () => {
  await scenario('work'); await click('[data-act="openSettings"]'); eq((await ui()).page, 'settings');
  await click('[data-act="toggleThemeMenu"]'); await click('[data-act="setTheme"][data-choice="DARK"]'); assert(await page.eval('document.querySelector("#phone-frame").dataset.dark === "true"'));
  assert(!(await text()).includes("Блокировать IPv6 и локальные сети"));
  await click('[data-act="toggleThemeMenu"]'); await click('[data-act="setTheme"][data-choice="LIGHT"]'); assert(await page.eval('document.querySelector("#phone-frame").dataset.dark === "false"'));
  await setSelect('h-width', '360'); assert(await page.eval('document.querySelector("#phone-frame").getBoundingClientRect().width === 360'));
  await setSelect('h-width', '480'); assert(await page.eval('document.querySelector("#phone-frame").getBoundingClientRect().width === 480'));
  await setSelect('h-width', '412'); await setSelect('h-scale', '1.3'); assert(await page.eval('document.querySelector("#phone-frame").classList.contains("font-scale-130")'));
  await setSelect('h-scale', '1'); errorsFresh();
});

await test('routes: list view, manual rule add, list editor, catalog preview/save, conflicts', async () => {
  await scenario('routing-manual'); await sleep(220); assert((await text()).includes('Финляндия · Хельсинки'));
  await click('[data-act="simpleOpenAdd"]'); assert((await text()).includes('Добавить · Финляндия · Хельсинки'));
  await click('[data-act="simpleAddingToManual"]'); await fill('#simple-input-field', 'org.example.test'); await click('[data-act="simpleManualSubmit"]');
  await sleep(180); let s = await state(); assert(s.settings.assignments['org.example.test'] === s.settings.profiles[0].id, 'manual assignment was not added');
  await scenario('rule-editor'); await sleep(260); assert(await page.eval('!!document.querySelector(".rule-window")'));
  await click('[data-act="ruleTab"][data-index="1"]'); await click('[data-act="ruleOpenBulk"]'); await fill('[data-bind="ui.ruleDraft.raw"]', 'new.example.org\n*.new.example.net'); await click('[data-act="ruleRawApply"]'); await click('[data-act="ruleSave"]'); await sleep(450);
  s = await state();
  assert(!(await ui()).ruleDraft, 'rule editor stayed open after save'); assert(s.settings.library.lists.some((l) => l.domains.includes('new.example.org')), 'rule editor did not save domains');
  await scenario('catalog'); await sleep(320); assert((await ui()).catalog, 'catalog did not open'); await click('[data-act="catalogToggle"][data-id="5005"]'); await click('[data-act="catalogPreview"]'); await wait('MigaDesign.api.getUi().catalog && !MigaDesign.api.getUi().catalog.loading', 2500); assert((await text()).includes('Просмотр изменений')); await click('[data-act="catalogSave"]'); await sleep(200); s = await state(); assert(s.settings.library.lists.length === 4, 'catalog save did not add a list');
  await scenario('conflict'); await click('[data-act="showConflicts"]'); assert((await text()).includes('Конфликты маршрутов')); await click('[data-act="closeModal"]'); errorsFresh();
});

await test('server administration: invitation dialog, sessions, diagnostics, settings and ports', async () => {
  await scenario('admin-server'); await sleep(160); assert((await ui()).adminScreen === true); assert((await text()).includes('Управление сервером'));
  await click('[data-act="adminNewInvite"]'); await fill('[data-bind="ui.admin.card-fin.form.name"]', 'Тест · телефон'); await click('[data-act="adminSaveInvite"]'); await sleep(180);
  assert((await ui()).modal && (await ui()).modal.kind === 'shareAccess', 'invitation issued dialog did not open'); assert((await state()).admins['card-fin'].clients.some((c) => c.name === 'Тест · телефон'));
  await click('[data-act="shareCopy"]'); assert((await ui()).modal.message.includes('скопировано')); await click('[data-act="closeShareAccess"]'); await sleep(120);
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="1"]'); assert((await text()).includes('Сеансы ·'));
  const beforeSessions = (await state()).admins['card-fin'].sessions.length; await click('[data-act="adminAskDisconnectSession"]'); await click('[data-act="adminSessionDisconnectDo"]'); eq((await state()).admins['card-fin'].sessions.length, beforeSessions - 1);
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="2"]'); await click('[data-act="adminServerCheck"][data-check="status"]'); assert((await ui()).admin['card-fin'].details.includes('Версия 1.4.4'));
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="3"]'); await fill('[data-bind="ui.admin.card-fin.settingsDraft.dns_server"]', '9.9.9.9'); await click('[data-act="adminSaveSettings"]'); assert(!(await ui()).admin['card-fin'].error); eq((await state()).admins['card-fin'].settings.dns_server, '9.9.9.9');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="4"]'); await fill('[data-bind="ui.admin.card-fin.portsDraft.last"]', '41007'); await click('[data-act="adminCheckPorts"]'); assert((await ui()).admin['card-fin'].portsDraft.checked); assert((await ui()).admin['card-fin'].portsDraft.details.includes('Резерв')); errorsFresh();
});

await test('site: full settings tabs, preflight, publication and owner credential flow', async () => {
  await scenario('site'); await click('[data-act="siteOpenSettings"]'); assert((await ui()).site['card-fin'].page === 'settings'); assert((await text()).includes('Полная настройка'));
  await click('[data-act="sitePreflight"]'); await sleep(480); assert((await ui()).site['card-fin'].preflight && (await ui()).site['card-fin'].preflight.ready);
  await click('[data-act="siteTab"][data-index="1"]'); assert((await text()).includes('Обновления')); await click('[data-act="siteChannelToggle"]'); eq((await ui()).site['card-fin'].chosenChannel, 'stable');
  await click('[data-act="siteTab"][data-index="2"]'); await click('[data-act="siteOwnerResetOpen"]'); await click('[data-act="siteOwnerResetDo"]'); assert((await ui()).modal.kind === 'siteOwnerSuccess'); await click('[data-act="siteOwnerSaved"]');
  await click('[data-act="siteTab"][data-index="3"]'); await click('[data-act="siteDisableOpen"]'); await click('[data-act="siteDisableDo"]'); eq((await state()).cards[0].site.enabled, false); errorsFresh();
});

await test('updates: check, confirm, download, verification and install consent', async () => {
  await scenario('work'); await go('updates'); assert((await text()).includes('Проверить сейчас'));
  await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 3500); assert((await text()).includes('Доступна версия 1.4.13'));
  await click('#update-main-button'); await sleep(100); eq((await ui()).modal.kind, 'updateConfirm'); await click('[data-act="confirmUpdate"]');
  await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 5000); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "SUCCEEDED"', 3500);
  eq((await state()).update.installedVersionName, '1.4.13'); assert((await text()).includes('MIGA обновлена до 1.4.13')); errorsFresh();
});

await test('update source: inline validation, preflight steps and save', async () => {
  await scenario('work'); await go('updates'); await click('[data-act="openUpdateSourceChange"]'); eq((await ui()).page, 'updateSource');
  await fill('#update-origin-input', 'http://bad.example'); assert((await text()).includes('Только по HTTPS') || (await text()).includes('https://'));
  await fill('#update-origin-input', 'https://new.example.org'); await click('[data-act="sourceCheckStart"]'); await wait('MigaDesign.api.getUi().sourceDraft && MigaDesign.api.getUi().sourceDraft.phase === "CHECKED"', 5000); assert((await text()).includes('Источник проверен. Можно сохранить.'));
  await click('[data-act="sourceSave"]'); await wait('MigaDesign.api.getUi().page === "updates"', 2200); eq((await state()).updateSource.current.host, 'new.example.org'); assert((await text()).includes('Сайт владельца: new.example.org')); errorsFresh();
});

await test('transfer: export, import preview, port update signature dialog and simulated QR', async () => {
  await scenario('transfer'); await click('[data-act="transferTab"][data-index="1"]'); assert((await text()).includes('Выгрузить'));
  await click('[data-act="exportButton"]'); eq((await ui()).modal.kind, 'exportFile'); await click('[data-act="exportFileSave"]');
  await wait('MigaDesign.api.getUi().transfer.message === "Пакет сохранён"', 2500); assert((await text()).includes('Пакет сохранён'));
  await click('[data-act="transferTab"][data-index="0"]'); await click('[data-act="openFilePicker"][data-purpose="import"]'); await click('[data-act="fileSelected"][data-index="0"]'); await sleep(150);
  assert((await ui()).modal && (await ui()).modal.kind === 'importOptions'); assert((await text()).includes('Швеция · Стокгольм')); await click('[data-act="importSelectAll"][data-all="0"]'); assert((await text()).includes('Выберите, что импортировать.')); await click('[data-act="closeModal"]');
  await click('[data-act="openFilePicker"][data-purpose="ports"]'); await click('[data-act="fileSelected"][data-index="0"]'); assert((await ui()).modal.kind === 'portUpdate'); await click('[data-act="portUpdateApply"]'); assert((await state()).settings.profiles[0].firstPort === 20100);
  errorsFresh();
});

await test('clean install offers Add server, adding via QR requires permission, no fake success', async () => {
  await scenario('clean'); await click('[data-act="addConnection"]'); eq((await ui()).editor, 'ADD'); assert((await text()).includes('Импорт приглашения')); await click('[data-act="scanQrStart"]'); eq((await ui()).modal.kind, 'cameraPermission'); await click('[data-act="cameraAllow"]'); await click('[data-act="qrScanNow"]'); await click('[data-act="qrUseResult"]'); eq((await ui()).modal.kind, 'personalInvitation'); await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal'); eq((await state()).savedSettings.profiles.length, 1); errorsFresh();
});

await test('back with dirty draft opens exit prompt; refuse restores applied draft and closes the app', async () => {
  await scenario('work'); const idle = (await state()).settings.profiles.find((p) => p.name.startsWith('Нидерланды')); await click('[data-act="navPage"][data-page="servers"]'); await click(`[data-act="toggleServerEnabled"][data-id="${idle.id}"]`);
  await page.eval('MigaDesign.api.back()'); await sleep(150); assert((await ui()).exitPrompt === true, 'exit prompt did not open on dirty root tab'); await click('[data-act="exitDiscard"]'); assert((await ui()).closed === true); assert(JSON.stringify((await state()).settings) === JSON.stringify((await state()).appliedSettings)); await click('[data-act="reopenApp"]'); await scenario('work'); errorsFresh();
});

await test('localStorage persists committed settings; reset clears it', async () => {
  await scenario('work'); await click('[data-act="toggleSplit"]'); await click('[data-act="openSettings"]');
  await page.navigate(base); await wait('!!window.MigaDesign && !!window.MigaDesign.api'); await sleep(280);
  assert((await state()).settings.full.enabled === true, 'split setting did not survive reload');
  await page.eval('MigaDesign.api.resetAll()'); await sleep(200); eq((await state()).settings.full.enabled, false); errorsFresh();
});

await test('update failure, cancellation, permission and signer branches', async () => {
  await scenario('work'); await go('updates');
  await page.eval('MigaDesign.api.setFlag("updateCheckFail", true)'); await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 2500);
  assert((await text()).includes('Не удалось проверить обновления')); await page.eval('MigaDesign.api.setFlag("updateCheckFail", false)');
  await scenario('update-download'); await click('[data-act="updateCancelDownload"]'); let cancelled = (await state()).update; eq(cancelled.stage, 'AVAILABLE'); eq(cancelled.downloaded, 0); eq(cancelled.artifactReady, false); assert((await text()).includes('Доступна версия 1.4.13'));
  await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 2800);
  await scenario('updates'); await page.eval('MigaDesign.api.setFlag("updateNeedPermission", true)'); await click('#update-main-button'); await click('[data-act="confirmUpdate"]');
  await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 4000); assert((await text()).includes('Разрешите MIGA установку приложений'));
  await click('[data-act="updateContinueInstall"]'); eq((await ui()).modal.kind, 'installPermissionAlert'); await click('[data-act="openInstallPermissionAlert"]'); eq((await ui()).modal.kind, 'systemInstallPermission');
  await click('[data-act="updateInstallPermToggle"]'); assert((await ui()).modal.allowed === true); await click('[data-act="updateInstallPermDone"]'); assert((await ui()).modal == null);
  await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "SUCCEEDED"', 2500); await page.eval('MigaDesign.api.setFlag("updateNeedPermission", false)');
  await scenario('updates'); await page.eval('MigaDesign.api.setFlag("updateSignerFail", true)'); await click('#update-main-button'); await click('[data-act="confirmUpdate"]');
  await wait('MigaDesign.api.getUi().modal && MigaDesign.api.getUi().modal.kind === "signerMismatch"', 4000); assert((await text()).includes('Другой ключ подписи')); await click('[data-act="updateRetryAfterSigner"]'); eq((await state()).update.stage, 'IDLE'); await page.eval('MigaDesign.api.setFlag("updateSignerFail", false)');
  await scenario('updates'); await page.eval('MigaDesign.api.setFlag("updateVerifyFail", true)'); await click('#update-main-button'); await click('[data-act="confirmUpdate"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 4000);
  await page.eval('MigaDesign.api.setFlag("updateVerifyFail", false)'); errorsFresh();
});

await test('diagnostics journal/warmup dialogs, about link and settings source/protocol editors', async () => {
  await scenario('diagnostics'); await click('[data-act="openJournalLevel"]'); await click('[data-act="setJournalChoice"][data-level="EVENTS"]'); await click('[data-act="saveJournalLevel"]'); eq((await state()).journal.level, 'EVENTS');
  await click('[data-act="openWarmup"]'); await click('[data-act="setWarmupCount"][data-value="6"]'); await fill('[data-bind="ui.modal.size"]', '1200'); await click('[data-act="saveWarmup"]');
  let s = await state(); eq(s.journal.warmup.count, 6); eq(s.journal.warmup.size, 1200);
  await click('[data-act="openJournal"]'); assert((await text()).includes('Журнал VPN')); await click('[data-act="closeModal"]');
  await go('about'); await click('[data-act="openGithub"]'); eq((await ui()).modal.kind, 'externalGithub'); await click('[data-act="githubSimulatedOpen"]'); assert((await ui()).snackbar && (await ui()).snackbar.text.includes('браузер'));
  await page.eval('MigaDesign.api.setFlag("externalOpenFail", true)'); await click('[data-act="openGithub"]'); assert((await ui()).snackbar && (await ui()).snackbar.text.includes('Не удалось открыть GitHub')); await page.eval('MigaDesign.api.setFlag("externalOpenFail", false)');
  await scenario('work'); await click('[data-act="openSettings"]'); await fill('#rule-source', 'http://bad.example'); await click('[data-act="saveRuleSource"]'); assert((await text()).includes('Проверьте HTTPS-адрес'));
  await fill('#rule-source', 'https://rules.example.org/catalog'); await click('[data-act="saveRuleSource"]'); eq((await state()).ruleSource, 'https://rules.example.org/catalog'); assert((await text()).includes('Источник сохранён'));
  await click('[data-act="resetRuleSource"]'); eq((await state()).ruleSource, 'https://45.90.16.221');
  await click('[data-act="toggleConnectionDetails"]'); await click('[data-act="toggleLimitMenu"]'); await click('[data-act="setProtocol"][data-limit="V30"]'); eq((await state()).settings.protocolLimit, 'V30'); errorsFresh();
});

await test('VPS owner actions: restore, service/VPN controls, local remove, SSH onboarding', async () => {
  await scenario('admin'); await click('[data-act="vpsRestoreConnect"]'); let s = await state(); let hidden = s.settings.profiles.find((p) => p.name === 'Финляндия · администрирование'); assert(hidden && hidden.hiddenFromRoutes === false && hidden.enabled === true, 'hidden connection was not restored');
  await scenario('admin'); await click('[data-act="openServiceDetails"]'); assert((await ui()).serviceDetails === true); await click('[data-act="vpsRestartConfirm"]'); await click('[data-act="vpsRestartDo"]'); assert((await ui()).admin['card-fin'].restartPending === true); await click('[data-act="vpsCheckRestart"]'); assert((await ui()).admin['card-fin'].restartPending === false);
  await scenario('admin'); await click('[data-act="openServiceDetails"]'); await click('[data-act="vpsToggleVpnOpen"]'); await click('[data-act="vpsToggleVpnDo"]'); eq((await state()).admins['card-fin'].vpn.paused, true); assert(await page.eval(`!document.querySelector('[data-act="vpsRefreshVpn"]') && document.body.innerText.includes('Возобновить VPN')`));
  await scenario('admin'); await click('[data-act="vpsRemoveOpen"]'); eq((await ui()).modal.kind, 'vpsRemoveLocal'); await click('[data-act="vpsRemoveConfirm"]'); eq((await state()).cards.length, 2);
  await scenario('work'); await go('vps'); const before = (await state()).cards.length; await click('[data-act="vpsAddOwnerOpen"]'); await fill('[data-bind="ui.modal.name"]', 'Новый VPS'); await fill('[data-bind="ui.modal.host"]', '203.0.113.99'); await click('[data-act="ownerAddConfirm"]');
  eq((await state()).cards.length, before + 1); const card = (await state()).cards[(await state()).cards.length - 1]; assert(card.ssh[0] && !card.ssh[0].connected);
  await click('[data-act="vpsSshLoginOpen"]'); await fill('[data-bind="ui.modal.password"]', 'demo'); await click('[data-act="sshLoginSubmit"]'); assert((await ui()).modal.fingerprint, 'unknown host fingerprint prompt did not appear'); await click('[data-act="sshLoginSubmit"]'); assert((await ui()).modal == null); s = await state(); const last = s.cards[s.cards.length - 1]; assert(last.ssh[0].connected && last.route === 'ssh', 'SSH onboarding did not connect');
  await click('[data-act="vpsInstallOpen"]'); eq((await ui()).modal.kind, 'vpsInstall'); await click('[data-act="vpsInstallConfirm"]'); s = await state(); assert(s.cards[s.cards.length - 1].serviceVersion === '1.4.4', 'install did not set bundled service version');
  await scenario('admin'); await click('[data-act="vpsDisconnectSsh"]'); await click('[data-act="openServiceDetails"]'); await click('[data-act="vpsUpdateOpen"]'); eq((await ui()).modal.kind, 'vpsUpdateConfirm'); await click('[data-act="vpsUpdateConfirm"]'); await sleep(1500); assert((await ui()).admin['card-fin'].vpnUpdateNote.includes('подтверждена'));
  await scenario('admin'); await click('[data-act="vpsFullRemoveOpen"]'); eq((await ui()).modal.kind, 'vpsServiceAction'); await click('[data-act="vpsServiceConfirm"]'); await click('[data-act="vpsServiceConsent"]'); await click('[data-act="vpsServiceConfirm"]'); assert((await state()).cards.find((c) => c.id === 'card-fin').serviceVersion === ''); errorsFresh();
});

await test('VPS: admin invitation import, replace and direct MIGA administration', async () => {
  await scenario('clean'); await go('vps'); await click('[data-act="openAdminInvitation"]'); await click('[data-act="openFilePicker"][data-purpose="invite"]'); await click('[data-act="fileSelected"][data-index="2"]'); eq((await ui()).modal.kind, 'personalInvitation'); await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal');
  let s = await state(); eq(s.cards.length, 1); assert(s.cards[0].grantIds.length === 1); assert(s.settings.profiles.some((p) => p.hiddenFromRoutes === true)); eq((await ui()).page, 'vps');
  await scenario('admin-miga'); assert((await text()).includes('MIGA · администратор')); await click('[data-act="openServerAdmin"]'); assert((await ui()).adminScreen === true); assert((await text()).includes('Управление сервером'));
  await scenario('admin'); await click('[data-act="replaceAdminInvite"]'); eq((await ui()).editor, 'ADD_ADMIN'); await click('[data-act="openImportText"]'); await fill('#paste-input', 'miga3:claim-replacement'); await click('[data-act="importTextContinue"]'); eq((await ui()).modal.kind, 'personalInvitation'); await page.eval(`(() => { const el = document.querySelector('[data-change=selectInvitationTarget]'); el.value = 'replace-admin'; el.dispatchEvent(new Event('change', { bubbles: true })); })()`); await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal'); eq((await ui()).editor, 'NONE'); errorsFresh();
});

await test('site publication, upgrade, source toggle and typed confirmation removal', async () => {
  await scenario('updates'); await page.eval('MigaDesign.api.openNested("site")'); await sleep(200); assert((await ui()).siteOpen === true);
  await click('[data-act="siteProbe"]'); await sleep(520); assert((await state()).cards[0].site.updateCheck.available === true, 'site probe did not find the update'); await click('[data-act="sitePublishOpen"]'); await click('[data-act="sitePublishDo"]'); await sleep(150);
  let site = (await state()).cards[0].site; eq(site.published.sequence, 43); eq(site.published.android, '1.4.13');
  await wait('!MigaDesign.api.getUi().snackbar', 5000); await click('[data-act="siteUpgradeOpen"]'); await click('[data-act="siteUpgradeDo"]'); eq((await state()).cards[0].site.revision, '2.5.0'); await wait('!MigaDesign.api.getUi().snackbar', 5000);
  await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="1"]'); await click('[data-act="siteSourceToggle"]'); await click('[data-act="siteChannelToggle"]'); await click('[data-act="siteSaveSettings"]'); site = (await state()).cards[0].site; assert(site.sourceFolder === true && site.source === 'folder');
  await click('[data-act="siteTab"][data-index="3"]'); await click('[data-act="siteRemoveOpen"]'); await fill('#site-remove-confirm', 'https://files.example.org'); await click('[data-act="siteRemoveDo"]'); eq((await state()).cards[0].site.configured, false); errorsFresh();
});

await test('routing modes, advanced rule editor, reassignment and conflict trim resolution', async () => {
  await scenario('work'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(300); eq(await page.eval('document.querySelectorAll("[data-act=switchRulesMode]").length'), 0, 'combined mode must not show the list-page mode switch'); let modeState = await state(); let modeFin = modeState.settings.profiles[0].id; await click(`[data-act="editRoutingRow"][data-key="${modeFin}/${modeFin}"]`); await click('[data-act="switchRoutingMode"]'); eq((await state()).settings.library.mode, 'LISTS'); eq((await ui()).listConfirm, null);
  await scenario('routing-advanced'); await click('[data-act="advancedTab"][data-type="IP"]'); await click('[data-act="openEditRule"][data-type="IP"]'); await fill('#edit-rule-expression', '203.0.113.0/24'); await click('[data-act="editIpSave"]'); await sleep(120); let s = await state(); assert(s.settings.ipv4Rules.some((r) => r.expression === '203.0.113.0/24')); eq((await ui()).editor, 'NONE');
  await scenario('routing-advanced'); await click('[data-act="openAdvancedProfilePicker"][data-name="com.example.mail"]'); await click('[data-act="pickOption"][data-value=""]'); s = await state(); assert(!('com.example.mail' in s.settings.assignments), 'advanced unassign failed');
  await scenario('conflict'); await sleep(240); s = await state(); const soc = s.settings.library.lists.find((l) => l.name.includes('Соцсети')); const fin = s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id; const nl = s.settings.profiles.find((p) => p.name.startsWith('Нидерланды')).id;
  await click(`[data-act="openRoutingPicker"][data-key="${soc.id}/${nl}"]`); await click(`[data-act="pickOption"][data-value="${fin}"]`); await sleep(160); assert((await ui()).resolve, 'conflict resolver did not open'); await click('[data-act="resolveTrimPreview"]'); assert((await ui()).resolve.step === 'trim'); await click('[data-act="resolveConfirmTrim"]'); await sleep(140);
  s = await state(); const moved = s.settings.library.lists.find((l) => l.id === soc.id); assert(!moved.apps.includes('com.example.notes'), 'conflict trim did not remove the overlapping app'); eq(s.settings.library.assignments[fin][soc.id], true); errorsFresh();
});

await test('rule editor picker/add and conflict-free discard; catalog search and pagination', async () => {
  await scenario('rule-editor'); await sleep(260); await click('[data-act="ruleOpenPicker"]'); await click('[data-act="rulePickToggle"]'); await click('[data-act="rulePickerApply"]'); let d = (await ui()).ruleDraft; eq(d.apps.length, 3);
  await click('[data-act="ruleCancel"]'); assert((await ui()).ruleDraft.discard === true); await click('[data-act="ruleConfirmDiscard"]'); assert((await ui()).ruleDraft == null); errorsFresh();
  await scenario('catalog'); await sleep(320); await fill('#catalog-search', 'Безопасность'); await click('[data-act="catalogFind"]'); await sleep(280); assert((await text()).includes('Безопасность сети')); await fill('#catalog-search', ''); await click('[data-act="catalogFind"]'); await sleep(280); await click('[data-act="catalogPage"][data-delta="1"]'); await sleep(240); assert((await ui()).catalog.page === 2); assert((await text()).includes('Страница 2')); await click('[data-act="catalogBack"]'); assert((await ui()).catalog == null); errorsFresh();
});

await test('package import applies settings, servers, routing and rules from a local file', async () => {
  await scenario('work'); await go('transfer'); const before = await state(); await click('[data-act="openFilePicker"][data-purpose="import"]'); await click('[data-act="fileSelected"][data-index="0"]'); await sleep(150);
  eq((await ui()).modal.kind, 'importOptions'); assert((await text()).includes('Швеция · Стокгольм')); assert((await text()).includes('Чехия · Прага')); await click('[data-act="importSave"]'); await sleep(180);
  const after = await state(); eq(after.settings.profiles.length, before.settings.profiles.length + 2); assert(after.settings.profiles.some((p) => p.name === 'Швеция · Стокгольм')); assert(after.settings.profiles.some((p) => p.name === 'Чехия · Прага')); assert(after.settings.profiles.some((p) => p.name === 'Швеция · Стокгольм' && after.settings.assignments['com.example.messenger'] === p.id)); assert(after.settings.domainRules.some((r) => r.pattern === 'example.org')); assert(after.settings.ipv4Rules.some((r) => r.expression === '192.0.2.0/24')); errorsFresh();
});

await test('export with one access copy requires confirmation and saves the package', async () => {
  await scenario('work'); await go('transfer'); await click('[data-act="transferTab"][data-index="1"]');
  const original = await state(), profile = original.settings.profiles.find((entry) => entry.name.startsWith('Финляндия') && !entry.hiddenFromRoutes);
  await click(`[data-act="exportSelectAccess"][data-id="${profile.id}"]`);
  eq((await ui()).transfer.selection.access, profile.id);
  await click('[data-act="exportButton"]'); eq((await ui()).modal.kind, 'confirmAccess');
  await click('[data-act="confirmAccessSave"]'); eq((await ui()).modal.kind, 'exportFile');
  await click('[data-act="closeModal"]'); eq((await state()).virtualExchangeFiles, undefined);
  await click('[data-act="exportButton"]'); await click('[data-act="confirmAccessSave"]');
  await fill('#export-file-name', 'копия'); await click('[data-act="exportFileSave"]');
  await wait('MigaDesign.api.getUi().transfer.message === "Пакет сохранён"', 2200);
  const file = (await state()).virtualExchangeFiles[0], pack = JSON.parse(file.value);
  eq(file.name, 'копия.miga'); eq(pack.format, 'miga-user');
  eq(pack.servers.filter((row) => row.invitation).map((row) => row.id), [profile.id]);
  eq((await state()).settings, original.settings);
  await click('[data-act="transferTab"][data-index="0"]'); await click('[data-act="openFilePicker"][data-purpose="import"]');
  const savedRow = await page.eval(`[...document.querySelectorAll('[data-act=fileSelected]')].find(row=>row.textContent.includes('копия.miga')).dataset.index`);
  await click(`[data-act="fileSelected"][data-index="${savedRow}"]`); eq((await ui()).modal.kind, 'importOptions');
  assert((await text()).includes(profile.name)); errorsFresh();
});

await test('MIGA-32: theme-only package saves immediately and survives reloading', async () => {
  const themeFile = JSON.stringify({ format: 'miga-user', version: 2, platform: 'android', servers: [],
    settings: { theme: 'light', strict_full_mode: false } });
  await scenario('clean');
  await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")');
  const importTheme = async () => {
    await click('[data-act="navPage"][data-page="transfer"]'); await click('[data-act="openImportText"]');
    await fill('#paste-input', themeFile); await click('[data-act="importTextContinue"]');
    eq((await ui()).modal.kind, 'importOptions'); await click('[data-act="importSave"]');
  };
  const initial = (await state()).settings;
  await importTheme();
  eq((await state()).settings, initial);
  eq((await state()).theme.choice, 'LIGHT'); eq((await state()).theme.committedChoice, 'LIGHT');
  eq(await page.eval('!!document.querySelector("[data-act=applyChanges]")'), false);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign?.api');
  eq((await state()).theme.choice, 'LIGHT'); eq((await state()).theme.committedChoice, 'LIGHT');
  eq((await state()).settings, initial); errorsFresh();
});

await test('server details explicit rename save, sharing QR actions and more-actions deletion dialog', async () => {
  await scenario('work'); await go('servers'); const fin = (await state()).settings.profiles.find((p) => p.name.startsWith('Финляндия · Хельсинки')); await click(`[data-act="openServerDetails"][data-id="${fin.id}"]`); eq((await ui()).page, 'serverDetails');
  await fill('#server-name', 'Финляндия · Север'); eq((await state()).settings.profiles.find((p) => p.id === fin.id).name, fin.name);
  await click('[data-act="saveServerDetailsName"]'); let s = await state(); assert(s.savedSettings.profiles.find((p) => p.id === fin.id).name === 'Финляндия · Север');
  await click(`[data-act="shareProfile"][data-id="${fin.id}"]`); eq((await ui()).modal.kind, 'shareAccess'); assert(await page.eval('!!document.querySelector(".qr-box svg")'));
  await click('[data-act="shareSaveFile"]'); assert((await ui()).modal.message === 'Пакет сохранён'); await click('[data-act="closeShareAccess"]'); eq((await ui()).page, 'serverDetails'); await wait('!MigaDesign.api.getUi().snackbar', 5000);
  await click('[data-act="openMoreProfileActions"]'); await click('[data-act="openDeleteProfileFromDetails"]'); eq((await ui()).modal.kind, 'deleteProfile'); await click('[data-act="closeModal"]'); errorsFresh();
});

await test('simple routes: app picker, domain and IP manual rules, server switch and all-servers view', async () => {
  await scenario('work'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(300); let s = await state(); const fin = s.settings.profiles.find((p) => p.name.startsWith('Финляндия · Хельсинки')).id;
  await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); assert((await ui()).manualOpen === true); await click('[data-act="simpleOpenAdd"]'); await click('[data-act="simpleAddToggle"]'); await click('[data-act="simpleAppsSubmit"]'); await sleep(120); s = await state(); assert(Object.values(s.settings.assignments).includes(fin));
  await click('[data-act="simpleType"][data-type="DOMAINS"]'); await click('[data-act="simpleOpenAdd"]'); await fill('#simple-input-field', 'new.example.org'); await click('[data-act="simpleManualSubmit"]'); await sleep(120); s = await state(); assert(s.settings.domainRules.some((r) => r.profileId === fin && r.pattern === 'new.example.org'));
  await click('[data-act="simpleType"][data-type="IP"]'); await click('[data-act="simpleOpenAdd"]'); await fill('#simple-input-field', '192.0.2.55/32'); await click('[data-act="simpleManualSubmit"]'); await sleep(120); s = await state(); assert(s.settings.ipv4Rules.some((r) => r.profileId === fin && r.expression === '192.0.2.55'));
  await click('[data-act="openSimpleProfilePicker"]'); await click('[data-act="pickOption"][data-value=""]'); await sleep(120); assert((await text()).includes('Все серверы') && (await text()).includes('Добавить правило')); await click('[data-act="simpleType"][data-type="APPS"]'); await sleep(100); assert((await text()).includes('Добавить приложения'));
  await click('[data-act="simpleAddFromAll"]'); await click(`[data-act="pickOption"][data-value="${fin}"]`); await sleep(120); assert((await ui()).simple.adding === true); await click('[data-act="simpleCloseAdd"]'); errorsFresh();
});

await test('list update from catalog keeps assignments and bumps version; advanced conflict reset is consistent', async () => {
  await scenario('work'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(300); let s = await state(); const work = s.settings.library.lists.find((l) => l.name === 'Рабочие сайты');
  await click(`[data-act="updateListFromCatalog"][data-id="${work.id}"]`); await sleep(360); assert((await ui()).catalog.beforeId === work.id); assert((await ui()).catalog.batch); assert((await text()).includes('Обновление списка')); await click('[data-act="catalogSave"]'); await sleep(180);
  s = await state(); const updated = s.settings.library.lists.find((l) => l.id === work.id); eq(updated.version, 2); assert(updated.name === 'Рабочие сайты');
  await scenario('work'); await go('updates'); await click('[data-act="openUpdateSourceChange"]'); await fill('#update-origin-input', 'https://down.invalid'); await click('[data-act="sourceCheckStart"]'); await wait('String(MigaDesign.api.getUi().sourceDraft.result).includes("недоступен")', 3000); eq((await ui()).sourceDraft.phase, 'IDLE'); assert((await text()).includes('Сайт источника недоступен')); errorsFresh();
});

await test('administration: edit/disconnect/revoke invitation, log level, UDP/time and control-port change', async () => {
  await scenario('admin-server');
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await fill('[data-bind="ui.admin.card-fin.form.name"]', 'Анна · новый телефон'); await click('[data-act="adminSaveInvite"]'); let s = await state(); assert(s.admins['card-fin'].clients.find((c) => c.id === 'cl-phone-2ad9c40e').name === 'Анна · новый телефон'); await wait('!MigaDesign.api.getUi().snackbar', 5000);
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await click('[data-act="adminInviteDisconnect"]'); await click('[data-act="adminInviteDisconnectDo"]'); s = await state(); assert(!s.admins['card-fin'].sessions.some((x) => x.client_id === 'cl-phone-2ad9c40e'));
  await click('[data-act="adminInviteRevoke"]'); await click('[data-act="adminInviteRevokeDo"]'); s = await state(); assert(!s.admins['card-fin'].clients.some((x) => x.id === 'cl-phone-2ad9c40e'));
  await click('[data-act="adminNewInvite"]'); await fill('[data-bind="ui.admin.card-fin.form.name"]', 'Администратор · тест'); await click('[data-act="adminToggleInviteAdmin"]'); await click('[data-act="adminSaveInvite"]'); assert((await ui()).modal.kind === 'shareAccess'); assert((await ui()).modal.issuedForAdmin === true); await click('[data-act="closeShareAccess"]');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="2"]'); await click('[data-act="adminServerCheck"][data-check="time"]'); assert((await ui()).admin['card-fin'].details.includes('NTP')); await click('[data-act="adminSyncTime"]'); await click('[data-act="adminSyncTimeDo"]'); assert((await ui()).admin['card-fin'].details.includes('Запрос принят'));
  await click('[data-act="adminUdpCheck"][data-custom="0"]'); await sleep(720); assert((await ui()).admin['card-fin'].details.includes('UDP-проверка пройдена'));
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="4"]'); await fill('[data-bind="ui.admin.card-fin.portsDraft.first"]', '41005'); await fill('[data-bind="ui.admin.card-fin.portsDraft.last"]', '41009'); await click('[data-act="adminCheckPorts"]'); await click('[data-act="adminChangePorts"]'); await click('[data-act="adminChangePortsDo"]'); await sleep(1150);
  s = await state(); eq(s.admins['card-fin'].control_ports.control_ports, [41005, 41009]); assert(s.admins['card-fin'].control_ports.package_id, 'signed port package missing'); await click('[data-act="adminSavePortPackage"]'); errorsFresh();
});

await test('settings updates row and local manifest path (stand flag visible only in QA panel)', async () => {
  await scenario('work'); await go('updates'); await page.eval('MigaDesign.api.setFlag("allowLocalSource", true)'); await sleep(100); assert((await text()).includes('Выбрать манифест из файла'));
  await click('[data-act="openUpdateLocalManifest"]'); await click('[data-act="fileSelected"][data-index="0"]'); await sleep(140); assert((await state()).update.localManifestName === 'manifest.json'); eq((await state()).update.stage, 'AVAILABLE'); assert((await state()).update.localSource === true);
  await page.eval('MigaDesign.api.setFlag("allowLocalSource", false)'); await page.eval('MigaDesign.api.resetAll()'); errorsFresh();
});

await test('OwnerFirstDialog from zero at 360 px / fontScale 1.3: cancel, validation, failure, retry, save, reload', async () => {
  await scenario('site-first'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(120);
  await click('[data-act="openSite"]'); assert((await text()).includes('Сайт ещё не настроен')); await click('[data-act="siteOpenSettings"]');
  await fill('[data-bind="ui.site.card-fin.domainInput"]', 'first.example.org'); await click('[data-act="sitePreflight"]'); await sleep(520);
  await click('[data-act="siteApplyConfig"]'); eq((await ui()).modal.kind, 'ownerFirst'); assert((await text()).includes('Первый владелец сайта')); assert((await text()).includes('Создаём полный портал на https://first.example.org/.'));
  await click('[data-act="ownerFirstCancel"]'); eq((await ui()).modal, null); eq((await state()).cards[0].site.configured, false); assert((await ui()).site['card-fin'].notice.includes('Создание сайта отменено'));
  await click('[data-act="siteApplyConfig"]'); await fill('#owner-first-login', 'a'); await fill('#owner-first-password', 'short'); await click('[data-act="ownerFirstSubmit"]');
  assert((await ui()).modal.loginError.includes('от 3 до 64') && (await ui()).modal.passwordError.includes('не короче 12'));
  await fill('#owner-first-login', 'owner'); await fill('#owner-first-password', 'Miga-Strong-Pass-2026'); await click('[data-act="ownerFirstToggleShow"]'); await click('[data-act="ownerFirstCopy"]');
  eq(await page.eval('MigaDesign.api.getUi().modal.copyStatus'), 'Скопировано'); eq(await page.eval('MigaDesign.api.getUi().modal.password'), 'Miga-Strong-Pass-2026');
  await page.eval('MigaDesign.api.setFlag("siteOwnerFailOnce", true)'); await click('[data-act="ownerFirstSubmit"]'); eq((await ui()).modal.busy, true); await sleep(760);
  let m = (await ui()).modal; assert(m && m.kind === 'ownerFirst' && !m.busy && m.availabilityError.includes('Результат неизвестен')); eq((await state()).cards[0].site.configured, false);
  await click('[data-act="ownerFirstSubmit"]'); await sleep(760); eq((await ui()).modal.kind, 'siteOwnerSuccess'); assert((await text()).includes('Владелец сайта создан'), 'success dialog was not rendered after the async owner creation'); let s = await state(); eq(s.cards[0].site.configured, true); eq(s.cards[0].site.existingLogin, 'owner'); assert(s.cards[0].site.links.siteUrl === 'https://first.example.org');
  await page.eval('MigaDesign.api.back()'); await sleep(100); eq((await ui()).modal.closeWarning, true); await click('[data-act="siteOwnerStay"]'); eq((await ui()).modal.closeWarning, false); await click('[data-act="siteOwnerShow2"]'); await click('[data-act="siteOwnerCopyPass"]'); await click('[data-act="siteOwnerSaved"]'); eq((await ui()).modal, null);
  await page.navigate(base); await wait('!!window.MigaDesign && !!window.MigaDesign.api'); await sleep(250); s = await state(); eq(s.cards[0].site.configured, true); eq(s.cards[0].site.existingLogin, 'owner');
  await page.eval('MigaDesign.api.goPage("vps")'); await sleep(220); await click('[data-act="openVpsCard"][data-id="card-fin"]'); await click('[data-act="openSite"]'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]');
  await click('[data-act="siteSyncOpen"]'); eq((await ui()).modal.kind, 'siteSync'); await click('[data-act="siteSyncDo"]'); await sleep(700); assert((await ui()).site['card-fin'].notice.includes('Синхронизация подтверждена')); eq((await state()).cards[0].site.pendingSync, null);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1)'); errorsFresh();
});

await test('mirror sync: unknown result, recover error, busy retry, acknowledge and legacy pending', async () => {
  await scenario('site-sync'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]');
  assert((await state()).cards[0].site.pendingSync.unknown === true); assert(await page.eval('!!document.querySelector("[data-act=siteRecover]") && !!document.querySelector("[data-act=siteAckOpen]")'));
  await page.eval('MigaDesign.api.setFlag("siteRecoverError", true)'); await click('[data-act="siteRecover"]'); await sleep(700); eq((await state()).cards[0].site.pendingSync, null); assert((await ui()).site['card-fin'].notice.includes('изменения штатной установки')); assert((await state()).cards[0].site.log.includes('[recover]'));
  await scenario('site-sync'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]'); await click('[data-act="siteAckOpen"]'); eq((await ui()).modal.kind, 'siteAck'); await click('[data-act="siteAckDo"]'); eq((await state()).cards[0].site.pendingSync, null); assert((await ui()).site['card-fin'].notice.includes('не запускалась'));
  await scenario('site'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]'); await page.eval('MigaDesign.api.setFlag("siteSyncUnknownOnce", true)'); await click('[data-act="siteSyncOpen"]'); await click('[data-act="siteSyncDo"]'); await sleep(700);
  assert((await state()).cards[0].site.pendingSync && (await state()).cards[0].site.pendingSync.unknown === true); await click('[data-act="siteTab"][data-index="0"]'); await click('[data-act="siteTab"][data-index="3"]'); assert((await state()).cards[0].site.pendingSync.unknown === true, 'pending sync was lost after tab switch');
  await page.eval('MigaDesign.api.setFlag("siteRecoverBusyOnce", true)'); await click('[data-act="siteRecover"]'); await sleep(700); assert((await state()).cards[0].site.pendingSync && (await state()).cards[0].site.pendingSync.busy === true); assert((await ui()).site['card-fin'].notice.includes('Сервер занят'));
  await click('[data-act="siteRecover"]'); await sleep(700); eq((await state()).cards[0].site.pendingSync, null); assert((await ui()).site['card-fin'].notice.includes('Синхронизация подтверждена'));
  await scenario('site-legacy-sync'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]'); assert((await text()).includes('прежней версии')); eq(await page.eval('!!document.querySelector("[data-act=siteRecover]")'), false); assert(await page.eval('!!document.querySelector("[data-act=siteAckOpen]")'));
  errorsFresh();
});

await test('multiple SSH endpoints: switch active endpoint, add a third one and persist it', async () => {
  await scenario('vps-multi-ssh'); eq(await page.eval('MigaDesign.api.getState().cards[0].ssh.length'), 2); eq(await page.eval('MigaDesign.api.getState().cards[0].ssh.filter(e=>e.connected).length'), 1);
  await click('[data-act="vpsPickEndpoint"][data-id="ssh-fin-2"]'); let s = await state(); eq(s.cards[0].ssh.find((e) => e.id === 'ssh-fin-2').connected, true); eq(s.cards[0].ssh.find((e) => e.id === 'ssh-fin-1').connected, false); eq(s.cards[0].activeEndpointId, 'ssh-fin-2'); assert((await text()).includes('ops@198.51.100.10:2222'));
  await click('[data-act="vpsAddSshEndpointOpen"]'); eq((await ui()).modal.kind, 'sshLogin'); assert((await ui()).modal.endpointNew === true); await fill('[data-bind="ui.modal.login"]', 'backup'); await fill('[data-bind="ui.modal.port"]', '2223'); await fill('[data-bind="ui.modal.password"]', 'demo'); await click('[data-act="sshLoginSubmit"]'); assert((await ui()).modal.fingerprint); await click('[data-act="sshLoginSubmit"]'); eq((await ui()).modal, null);
  s = await state(); eq(s.cards[0].ssh.length, 3); const added = s.cards[0].ssh[2]; assert(added.user === 'backup' && added.port === 2223 && added.connected === true); eq(s.cards[0].activeEndpointId, added.id); eq(s.cards[0].ssh.filter((e) => e.connected).length, 1);
  await page.navigate(base); await wait('!!window.MigaDesign && !!window.MigaDesign.api'); await sleep(220); s = await state(); eq(s.cards[0].ssh.length, 3, 'SSH endpoint was not persisted');
  errorsFresh();
});

await test('lifecycle unknown/busy outcomes: retry is blocked until result recovery; recovery error keeps service intact', async () => {
  await scenario('vps-unknown'); assert(await page.eval('!!document.querySelector("[data-act=vpsRecoverLifecycle]")')); await click('[data-act="vpsRecoverLifecycle"]'); let s = await state(); eq(s.lifecycle['card-fin'], undefined); eq(s.cards[0].serviceActive, true); assert((await ui()).admin['card-fin'].details.includes('Перезапуск службы подтверждён'));
  await scenario('admin'); await click('[data-act="openServiceDetails"]'); await page.eval('MigaDesign.api.setFlag("vpsOutcomeUnknownOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="stop"]'); await click('[data-act="vpsServiceConfirm"]');
  s = await state(); eq(s.lifecycle['card-fin'].state, 'UNKNOWN'); eq(s.cards[0].serviceActive, true); assert((await text()).includes('Действие ещё не подтверждено'));
  await page.eval('MigaDesign.api.setFlag("vpsRecoverError", true)'); await click('[data-act="vpsRecoverLifecycle"]'); s = await state(); eq(s.lifecycle['card-fin'], undefined); eq(s.cards[0].serviceActive, true); assert((await ui()).admin['card-fin'].details.includes('изменения штатной установки'));
  await scenario('admin'); await click('[data-act="openServiceDetails"]'); await page.eval('MigaDesign.api.setFlag("vpsOutcomeBusyOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="update"]'); await click('[data-act="vpsServiceConfirm"]'); s = await state(); eq(s.lifecycle['card-fin'].state, 'BUSY');
  await click('[data-act="vpsRecoverLifecycle"]'); s = await state(); eq(s.lifecycle['card-fin'], undefined); assert((await ui()).admin['card-fin'].details.includes('Служба обновлена'));
  await scenario('admin'); await click('[data-act="openServiceDetails"]'); await page.eval('MigaDesign.api.setFlag("vpsOutcomeNotStartedOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="stop"]'); await click('[data-act="vpsServiceConfirm"]'); s = await state(); eq(s.lifecycle['card-fin'], undefined); eq(s.cards[0].serviceActive, true); assert((await ui()).admin['card-fin'].details.includes('не запускалось'));
  errorsFresh();
});

await test('legacy service 1.4.2 at 360 px dark: availability, cancel, candidate failure, unknown recover and modern upgrade', async () => {
  await scenario('vps-legacy'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setTheme("DARK")'); await sleep(150);
  let s = await state(); const capsBefore = JSON.parse(JSON.stringify(s.cards[0].capabilities));
  assert((await text()).includes('Установленная служба не поддерживает управление сервером. Доступно обновление до 1.4.4.')); eq(await page.eval('!!document.querySelector("[data-act=openServerAdmin]")'), false);
  assert(await page.eval('!!document.querySelector("[data-act=vpsServiceOpen][data-action=update]")')); await click('[data-act="vpsServiceOpen"][data-action="update"]'); eq((await ui()).modal.kind, 'vpsServiceAction');
  let t = await text(); assert(t.includes('Обновить службу · Хельсинки · владелец')); assert(t.includes('Подключения временно прервутся. Настройки, ключи, клиенты и приглашения сохранятся.'));
  await click('[data-act="closeModal"]'); s = await state(); eq(s.cards[0].legacy, true); eq(s.cards[0].serviceVersion, '1.4.2'); eq(s.cards[0].capabilities, capsBefore); eq(s.lifecycle['card-fin'], undefined);
  await page.eval('MigaDesign.api.setFlag("vpsOutcomeCandidateFailedOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="update"]'); await click('[data-act="vpsServiceConfirm"]');
  s = await state(); eq(s.cards[0].legacy, true); eq(s.cards[0].serviceVersion, '1.4.2'); eq(s.lifecycle['card-fin'], undefined); assert((await ui()).admin['card-fin'].details === 'Комплект MIGA не прошёл проверку на VPS. Проверьте целостность пакета и совместимость с Linux x86-64. Службу не останавливали.'); assert((await text()).includes('Комплект MIGA не прошёл проверку на VPS'), 'candidate failure outcome is not visible on the VPS card');
  assert(await page.eval('!!document.querySelector("[data-act=vpsServiceOpen][data-action=update]")'), 'retry action disappeared after candidate failure');
  await page.eval('MigaDesign.api.setFlag("vpsOutcomeUnknownOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="update"]'); await click('[data-act="vpsServiceConfirm"]');
  s = await state(); eq(s.cards[0].legacy, true); eq(s.lifecycle['card-fin'].action, 'update'); eq(s.lifecycle['card-fin'].state, 'UNKNOWN'); eq(s.cards[0].serviceVersion, '1.4.2');
  eq(await page.eval('!!document.querySelector("[data-act=vpsServiceOpen][data-action=update]")'), false); await click('[data-act="openServiceDetails"]'); assert((await text()).includes('Получить результат'));
  assert(await page.eval('Array.from(document.querySelectorAll("[data-act=vpsServiceOpen][data-action=update]")).every(e=>e.disabled)'), 'maintenance actions must be disabled while lifecycle is pending');
  await click('[data-act="vpsRecoverLifecycle"]'); s = await state(); eq(s.lifecycle['card-fin'], undefined); eq(s.cards[0].legacy, false); eq(s.cards[0].serviceVersion, '1.4.4'); eq(s.cards[0].capabilities.ports, true); assert((await ui()).admin['card-fin'].details.includes('Служба обновлена')); assert((await text()).includes('Встроенное управление доступно')); assert((await text()).includes('MIGA 1.4.4'));
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('server errors at 360 px dark: exact adminMessage, no config mutation, cancel and retry', async () => {
  await scenario('admin-server'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setTheme("DARK")'); await sleep(120);
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await fill('[data-bind="ui.admin.card-fin.form.name"]', 'Анна · сбой');
  let s = await state(); const clientsBefore = JSON.stringify(s.admins['card-fin'].clients);
  await setSelect('h-server-error', 'revision_conflict'); await click('[data-act="adminSaveInvite"]'); let a = (await ui()).admin['card-fin'];
  eq(a.error, 'Данные на сервере изменились. Обновите их перед повторным редактированием.'); eq(a.invitationEditor, true); eq(JSON.stringify((await state()).admins['card-fin'].clients), clientsBefore); assert((await text()).includes(a.error)); eq((await state()).flags.serverErrorNext, '');
  await click('[data-act="adminInviteBack"]'); eq((await ui()).admin['card-fin'].invitationEditor, false); eq((await ui()).admin['card-fin'].error, ''); eq(JSON.stringify((await state()).admins['card-fin'].clients), clientsBefore);
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await fill('[data-bind="ui.admin.card-fin.form.name"]', 'Анна · сбой'); await click('[data-act="adminSaveInvite"]');
  s = await state(); eq(s.admins['card-fin'].clients.find((c) => c.id === 'cl-phone-2ad9c40e').name, 'Анна · сбой'); await wait('!MigaDesign.api.getUi().snackbar', 5000);
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await click('[data-act="adminInviteRevoke"]'); await setSelect('h-server-error', 'client_revoked'); await click('[data-act="adminInviteRevokeDo"]');
  s = await state(); assert(s.admins['card-fin'].clients.some((c) => c.id === 'cl-phone-2ad9c40e'), 'client was revoked after a failed server reply'); eq((await ui()).admin['card-fin'].error, 'Приглашение больше недоступно. Обновите список приглашений.'); assert((await text()).includes('Приглашение больше недоступно. Обновите список приглашений.'));
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await click('[data-act="adminInviteRevoke"]'); await click('[data-act="adminInviteRevokeDo"]'); s = await state(); assert(!s.admins['card-fin'].clients.some((c) => c.id === 'cl-phone-2ad9c40e'), 'invitation revoke retry did not apply');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="3"]');
  const original = JSON.parse(JSON.stringify((await state()).admins['card-fin'].settings)); const targetDns = original.dns_server === '9.9.9.9' ? '8.8.8.8' : '9.9.9.9'; await fill('[data-bind="ui.admin.card-fin.settingsDraft.dns_server"]', targetDns);
  await setSelect('h-server-error', 'dns_apply_failed'); await click('[data-act="adminSaveSettings"]'); a = (await ui()).admin['card-fin']; eq(a.error, 'Сервер не подтвердил применение DNS. Обновите состояние службы.'); eq(JSON.stringify((await state()).admins['card-fin'].settings), JSON.stringify(original)); eq(a.settingsDraft.dns_server, targetDns); assert((await text()).includes('Сервер не подтвердил применение DNS'));
  await click('[data-act="adminSaveSettings"]'); s = await state(); eq(s.admins['card-fin'].settings.dns_server, targetDns); eq((await ui()).admin['card-fin'].error, '');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="2"]'); await setSelect('h-server-error', 'probe_busy'); await click('[data-act="adminUdpCheck"][data-custom="0"]'); a = (await ui()).admin['card-fin']; eq(a.details, 'Сервер выполняет другие проверки. Повторите позже.'); eq(a.busy, false);
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="4"]'); const rangeBefore = JSON.stringify((await state()).admins['card-fin'].control_ports.control_ports);
  await fill('[data-bind="ui.admin.card-fin.portsDraft.first"]', '41005'); await fill('[data-bind="ui.admin.card-fin.portsDraft.last"]', '41009'); await click('[data-act="adminCheckPorts"]'); await click('[data-act="adminChangePorts"]'); eq((await ui()).modal.kind, 'adminChangePorts');
  await setSelect('h-server-error', 'control_ports_busy'); await click('[data-act="adminChangePortsDo"]'); s = await state(); eq(s.admins['card-fin'].control_ports.control_ports, JSON.parse(rangeBefore)); eq(s.admins['card-fin'].control_ports.pending_id || null, null); assert((await ui()).admin['card-fin'].error.includes('На сервере уже выполняется изменение конфигурации.')); eq((await ui()).modal, null);
  await click('[data-act="adminChangePorts"]'); await click('[data-act="adminChangePortsDo"]'); await sleep(1100); s = await state(); eq(s.admins['card-fin'].control_ports.control_ports, [41005, 41009]);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('manifest/update errors at 360 px dark: exact UpdateTexts.error, cancel, retry and preserved configuration', async () => {
  const cases = [['UPD_SEQUENCE_CONFLICT', 'Манифест изменён без увеличения версии. Обновление отменено по требованию безопасности.'], ['UPD_NO_MANIFEST', 'На сайте нет данных об обновлениях MIGA. Повторите проверку позже.'], ['UPD_SOURCE_UNREACHABLE', 'Сайт источника недоступен. Проверьте подключение к интернету и повторите попытку позже.'], ['UPD_STORAGE', 'Недостаточно места. Нужно 0 МБ на диске.'], ['UPD_SIG_INVALID', 'Подпись данных об обновлении не подтверждена. Установка не началась.'], ['UPD_KEY_UNKNOWN', 'Подпись данных об обновлении не подтверждена. Установка не началась.'], ['UPD_REVOKED_OFFERED', 'Предлагаемая версия отозвана. Если отозвана и установленная версия, обновление недоступно — обратитесь в поддержку.'], ['UPD_EXPIRED', 'Файл обновления повреждён или данные об обновлении устарели. Установка не начата.'], ['UPD_CHANNEL', 'Файл обновления повреждён или данные об обновлении устарели. Установка не начата.'], ['UPD_PLATFORM', 'Обновлений нет. Установлена последняя версия 1.4.12.'], ['UPD_VERIFICATION_STALE', 'Данные об обновлении устарели. Проверьте обновления ещё раз.']];
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setTheme("DARK")'); await sleep(150);
  const installed = (await state()).update.installedVersionName, baselineSettings = JSON.stringify((await state()).settings);
  for (let i = 0; i < cases.length; i++) {
    if (i) { await scenario('work'); await page.eval('MigaDesign.api.setTheme("DARK")'); }
    await go('updates'); await setSelect('h-update-error', cases[i][0]); await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 3500);
    const s = await state(); eq(s.update.errorCode, cases[i][0]); eq(s.update.release, null); assert((await text()).includes(cases[i][1]), 'missing exact text for ' + cases[i][0]); assert((await text()).includes('Не удалось проверить обновления'));
    eq(s.update.installedVersionName, installed); eq(JSON.stringify(s.settings), baselineSettings, 'configuration changed after update error'); eq((await ui()).page, 'updates');
    if (i === 0) { await click('[data-act="updateRetryCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 3500); eq((await state()).update.release.versionName, '1.4.13'); eq((await state()).update.installedVersionName, installed); }
    else { await click('[data-act="updateDismiss"]'); eq((await state()).update.stage, 'IDLE'); eq(JSON.stringify((await state()).settings), baselineSettings); }
  }
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('VpsHeader back and transparent controls: computed admin tokens, contrast and real back click at 360 px in both themes', async () => {
  const auditScript = `(() => {
    const rgb = (s) => s.slice(s.indexOf('(') + 1, s.indexOf(')')).split(',').slice(0, 3).map(Number);
    const lum = (c) => { const a = c.map((v) => { v /= 255; return v <= 0.04045 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }); return 0.2126 * a[0] + 0.7152 * a[1] + 0.0722 * a[2]; };
    const contrast = (a, b) => { const x = lum(rgb(a)), y = lum(rgb(b)); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); };
    const bg = (el) => { let n = el; while (n) { const c = getComputedStyle(n).backgroundColor; if (c && c !== 'rgba(0, 0, 0, 0)' && c !== 'transparent') return c; n = n.parentElement; } return 'rgb(255, 255, 255)'; };
    const b = document.querySelector('.vps-back'); const cs = getComputedStyle(b); const background = bg(b);
    const buttons = [...document.querySelectorAll('#phone-frame button')].filter((e) => { const s = getComputedStyle(e), r = e.getBoundingClientRect(); return !e.disabled && r.width > 0 && r.height > 0 && s.backgroundColor === 'rgba(0, 0, 0, 0)' && (e.innerText || '').trim(); });
    return { color: cs.color, background, contrast: contrast(cs.color, background), transparentCount: buttons.length, transparent: buttons.map((e) => ({ text: e.innerText.trim().slice(0, 36), contrast: contrast(getComputedStyle(e).color, bg(e)) })) };
  })()`;
  for (const theme of ['LIGHT', 'DARK']) {
    await scenario('admin-server'); await page.eval(`MigaDesign.api.setWidth(360); MigaDesign.api.setTheme(${JSON.stringify(theme)})`); await sleep(180);
    await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="3"]'); await fill('[data-bind="ui.admin.card-fin.settingsDraft.dns_server"]', '9.9.9.9');
    await setSelect('h-server-error', 'dns_apply_failed'); await click('[data-act="adminSaveSettings"]');
    const audit = await page.eval(auditScript);
    if (theme === 'DARK') { eq(audit.color, 'rgb(131, 202, 255)'); eq(audit.background, 'rgb(25, 34, 48)'); }
    else { eq(audit.color, 'rgb(17, 103, 175)'); eq(audit.background, 'rgb(255, 255, 255)'); }
    assert(audit.contrast >= 4.5, 'VpsHeader back contrast too low in ' + theme + ': ' + audit.contrast); assert(audit.transparentCount > 0); for (const x of audit.transparent) assert(x.contrast >= 4.5, 'transparent control contrast too low in ' + theme + ': ' + x.text + ' ' + x.contrast);
    await click('.vps-back'); eq((await ui()).modal.kind, 'adminDiscard'); await click('[data-act="adminDiscardConfirm"]'); eq((await ui()).adminScreen, false); assert((await text()).includes('Управление VPS'));
  }
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('update errors on download, verification and installation at 360 px dark: exact text, cancel, retry and preserved settings', async () => {
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setTheme("DARK")'); await sleep(150);
  const baselineSettings = JSON.stringify((await state()).settings), installed = (await state()).update.installedVersionName;
  const darkScenario = async (id) => { await scenario(id); await page.eval('MigaDesign.api.setTheme("DARK")'); await sleep(100); };
  const start = async () => { await click('#update-main-button'); await click('[data-act="confirmUpdate"]'); };
  await darkScenario('updates'); await setSelect('h-update-stage-error', 'DOWNLOAD:UPD_FETCH'); await start(); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 2500);
  let s = await state(); eq(s.update.failurePhase, 'BEFORE_INSTALL'); eq(s.update.errorCode, 'UPD_FETCH'); eq(s.update.release.versionName, '1.4.13'); assert((await text()).includes('Нет подключения к интернету. Проверьте сеть и повторите.')); assert((await text()).includes('Повторить') && (await text()).includes('Позже')); eq(s.update.installedVersionName, installed); eq(JSON.stringify(s.settings), baselineSettings);
  await click('[data-act="updateRetryCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 3500); eq((await state()).update.release.versionName, '1.4.13');
  await darkScenario('updates'); await start(); await wait('MigaDesign.api.getState().update.stage === "DOWNLOADING"', 1000); await sleep(120); await click('[data-act="updateCancelDownload"]'); s = await state(); eq(s.update.stage, 'AVAILABLE'); eq(s.update.busy, false); eq(s.update.downloaded, 0); eq(s.update.release.versionName, '1.4.13'); assert((await text()).includes('Доступна версия 1.4.13')); eq(JSON.stringify(s.settings), baselineSettings);
  await start(); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 6500); await click('[data-act="updateDiscardPending"]'); s = await state(); eq(s.update.stage, 'IDLE'); eq(s.update.release, null); eq(s.update.artifactReady, false); eq(s.update.busy, false); eq(s.update.installedVersionName, installed); eq(JSON.stringify(s.settings), baselineSettings);
  await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 3500);
  await darkScenario('update-cached'); await setSelect('h-update-stage-error', 'VERIFY:UPD_SIG_INVALID'); await start(); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 2500);
  s = await state(); eq(s.update.failurePhase, 'BEFORE_INSTALL'); eq(s.update.errorCode, 'UPD_SIG_INVALID'); eq(s.update.release, null); assert((await text()).includes('Подготовка обновления остановлена')); assert((await text()).includes('Подпись данных об обновлении не подтверждена. Установка не началась.')); assert((await text()).includes('Проверить снова')); eq(s.update.installedVersionName, installed); eq(JSON.stringify(s.settings), baselineSettings);
  await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 3500);
  await darkScenario('update-cached'); await setSelect('h-update-stage-error', 'VERIFY:UPD_SEQUENCE_CONFLICT'); await start(); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 2500);
  s = await state(); eq(s.update.failurePhase, 'BEFORE_INSTALL'); eq(s.update.errorCode, 'UPD_SEQUENCE_CONFLICT'); eq(s.update.release, null); assert((await text()).includes('Манифест изменён без увеличения версии. Обновление отменено по требованию безопасности.')); assert((await text()).includes('Повторить') && (await text()).includes('Позже')); eq(JSON.stringify(s.settings), baselineSettings);
  await click('[data-act="updateRetryCheck"]'); await wait('MigaDesign.api.getState().update.stage === "AVAILABLE"', 3500);
  const installs = [['INSTALL:UPD_INSTALL_INVALID', 'Система отклонила файл обновления как недействительный.'], ['INSTALL:UPD_INSTALL_INCOMPATIBLE', 'Обновление несовместимо с устройством или установленной MIGA.'], ['INSTALL:UPD_STORAGE', 'Системному установщику не хватило места. Освободите место на диске.'], ['INSTALL:UPD_INSTALL_BUSY', 'Система заблокировала установку. Проверьте Play Protect и повторите.'], ['INSTALL:UPD_INSTALL_CONFLICT', 'Система обнаружила конфликт с установленным приложением.'], ['INSTALL:UPD_INSTALL', 'Системный установщик сообщил об ошибке.']];
  for (const [selection, reason] of installs) {
    await darkScenario('update-cached'); await setSelect('h-update-stage-error', selection); await start(); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 2500); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"', 2500);
    s = await state(); eq(s.update.failurePhase, 'INSTALL'); eq(s.update.errorCode, selection.split(':')[1]); assert((await text()).includes('Установка не завершилась')); assert((await text()).includes('MIGA осталась прежней версии 1.4.12.')); assert((await text()).includes(reason)); assert((await text()).includes('Повторить обновление')); eq(s.update.installedVersionName, installed); eq(JSON.stringify(s.settings), baselineSettings); eq(s.update.release.versionName, '1.4.13');
  }
  await click('[data-act="updateRetryInstall"]'); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 2500); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "SUCCEEDED"', 2500); eq((await state()).update.installedVersionName, '1.4.13');
  await darkScenario('update-cached'); await setSelect('h-update-stage-error', 'INSTALL:UPD_CANCELLED'); await start(); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 2500); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"', 2500); s = await state(); eq(s.update.errorCode, null); assert((await text()).includes('Продолжить установку')); eq(JSON.stringify(s.settings), baselineSettings); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "SUCCEEDED"', 2500); eq((await state()).update.installedVersionName, '1.4.13');
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing modes from seeded combined work state at 360 px light/dark + fontScale 1.3: create/assign list, direct switch, apply, reload, cancel and ORDINARY', async () => {
  for (const theme of ['LIGHT', 'DARK']) {
    await scenario('work'); await page.eval(`MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme(${JSON.stringify(theme)})`); await go('routes'); await sleep(240);
    let s = await state(); const fin = s.settings.profiles[0].id; eq(s.settings.library.mode, null); eq(await page.eval('document.querySelectorAll("[data-act=switchRulesMode]").length'), 0, 'combined mode must hide the page-level switch');
    const messenger = s.settings.library.lists.find((l) => l.name === 'Мессенджеры'); const mOwner = Object.keys(s.settings.library.assignments).find((pid) => s.settings.library.assignments[pid][messenger.id] === true); await click(`[data-act="openRoutingPicker"][data-key="${messenger.id}/${mOwner}"]`); let pick = (await ui()).picker; eq(pick.canAddAnother, true); assert(pick.options.some((o) => o.id === 'free')); assert(pick.options.some((o) => o.id === mOwner)); assert(await page.eval('!!document.querySelector("[data-act=routingAddAnother]")')); await click('[data-act="routingAddAnother"]'); pick = (await ui()).picker; eq(pick.adding, true); assert(!pick.options.some((o) => o.id === mOwner || o.id === 'free')); eq(await page.eval('!!document.querySelector("[data-act=routingAddAnother]")'), false, 'add-another must disappear while choosing the extra server'); await click('[data-act="closePicker"]');
    await click('[data-act="openNewList"]'); await sleep(120); await fill('[data-bind="ui.ruleDraft.name"]', 'Режимная проверка'); await click('[data-act="ruleTab"][data-index="1"]'); await click('[data-act="ruleOpenBulk"]'); await fill('[data-bind="ui.ruleDraft.raw"]', 'mode-check.example'); await click('[data-act="ruleRawApply"]'); await click('[data-act="ruleSave"]'); await sleep(500);
    s = await state(); const made = s.settings.library.lists.find((l) => l.name === 'Режимная проверка'); assert(made, 'list was not created'); eq(s.settings.library.mode, null); eq(await page.eval('document.querySelectorAll("[data-act=switchRulesMode]").length'), 0);
    await click(`[data-act="openRoutingPicker"][data-key="${made.id}/"]`); pick = (await ui()).picker; eq(pick.options[0].id, 'free'); eq(pick.canAddAnother, false); eq(await page.eval('!!document.querySelector("[data-act=routingAddAnother]")'), false, 'unassigned list must not show add-another'); await click(`[data-act="pickOption"][data-value="${fin}"]`); s = await state(); eq(s.settings.library.assignments[fin][made.id], true);
    await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); eq((await ui()).manualOpen, true); eq((await ui()).listConfirm, null); let t = await text(); assert(t.includes('Обычные правила') && t.includes('Вернуться к спискам'));
    await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); eq(s.appliedSettings.library.mode, null); eq((await ui()).listConfirm, null); t = await text(); assert(t.includes('Черновик — Правила из списков')); assert(t.includes('Перейти к обычным правилам')); assert(t.includes('Режимная проверка'));
    await click('[data-act="applyChanges"]'); await wait('MigaDesign.api.getState().appliedSettings.library.mode === "LISTS"', 3500); s = await state(); eq(s.appliedSettings.library.mode, 'LISTS');
    let row = await page.eval('document.querySelector("[data-act=switchRoutingMode]")?.innerText || ""'); assert(row.includes('Правила из списков') && !row.includes('Сейчас —'), 'applied mode label was not reset: ' + row);
    await click('[data-act="simpleBackToLists"]'); await sleep(120); t = await text(); assert(t.includes('Правила из списков. Ручные правила сохранены.')); assert(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'));
    await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await page.eval('MigaDesign.api.goPage("routes")'); await sleep(280);
    s = await state(); eq(s.settings.library.mode, 'LISTS'); eq(s.appliedSettings.library.mode, 'LISTS'); assert((await text()).includes('Правила из списков. Ручные правила сохранены.')); assert(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'));
    await click('[data-act="switchRulesMode"]'); eq((await ui()).listConfirm.kind, 'mode'); await click('[data-act="listConfirmCancel"]'); eq((await state()).settings.library.mode, 'LISTS'); eq((await state()).settings.library.mode, (await state()).appliedSettings.library.mode); eq((await ui()).listConfirm, null);
    await click('[data-act="switchRulesMode"]'); await click('[data-act="listConfirmRun"]'); s = await state(); eq(s.settings.library.mode, 'ORDINARY'); eq(s.appliedSettings.library.mode, 'LISTS'); assert(!(await ui()).listConfirm);
    await click('[data-act="applyChanges"]'); await wait('MigaDesign.api.getState().appliedSettings.library.mode === "ORDINARY"', 3500); eq((await state()).appliedSettings.library.mode, 'ORDINARY');
    await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await page.eval('MigaDesign.api.goPage("routes")'); await sleep(280);
    s = await state(); eq(s.settings.library.mode, 'ORDINARY'); eq(s.appliedSettings.library.mode, 'ORDINARY'); assert((await text()).includes('Обычные правила. Привязки списков сохранены и приостановлены.')); assert(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'));
    await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); t = await text(); assert(t.includes('Обычные правила') && t.includes('Вернуться к спискам')); assert(!t.includes('Библиотека списков пуста'));
  }
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing from scenario clean with 0 profiles: add server via invitation UI, create/assign list, both modes, apply and reload', async () => {
  await scenario('clean'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); eq(s.settings.profiles.length, 0); eq(s.settings.library.lists.length, 0); eq(s.settings.library.mode, null);
  await click('[data-act="navPage"][data-page="routes"]'); await sleep(250); assert((await text()).includes('Добавьте сервер, чтобы назначить списки.')); eq(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'), false);
  await click('[data-act="addConnection"]'); eq((await ui()).editor, 'ADD'); await click('[data-act="openImportText"]'); await fill('#paste-input', 'miga2:demo-sweden-2026'); await click('[data-act="importTextContinue"]'); eq((await ui()).modal.kind, 'personalInvitation'); await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal');
  s = await state(); eq(s.settings.profiles.length, 1); const pid = s.settings.profiles[0].id; assert(s.settings.profiles[0].name.includes('Швеция')); eq((await ui()).editor, 'NONE');
  eq(s.settings.full.enabled, false); eq(s.savedSettings.profiles[0].enabled, false);
  await click('[data-act="navPage"][data-page="routes"]'); await sleep(250); assert((await text()).includes('Швеция · Стокгольм')); eq(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'), false);
  await click('[data-act="openNewList"]'); await sleep(120); await fill('[data-bind="ui.ruleDraft.name"]', 'Чистый старт'); await click('[data-act="ruleTab"][data-index="1"]'); await click('[data-act="ruleOpenBulk"]'); await fill('[data-bind="ui.ruleDraft.raw"]', 'clean-start.example'); await click('[data-act="ruleRawApply"]'); await click('[data-act="ruleSave"]'); await sleep(500);
  s = await state(); const made = s.settings.library.lists.find((l) => l.name === 'Чистый старт'); assert(made, 'list was not created from clean start'); eq(s.settings.library.mode, null);
  await click(`[data-act="openRoutingPicker"][data-key="${made.id}/"]`); await click(`[data-act="pickOption"][data-value="${pid}"]`); await sleep(200); s = await state(); eq(s.settings.library.assignments[pid][made.id], true);
  eq((await ui()).splitPrompt, false); eq((await state()).settings.profiles[0].enabled, true);
  await click(`[data-act="editRoutingRow"][data-key="${pid}/${pid}"]`); eq((await ui()).manualOpen, true); let t = await text(); assert(t.includes('Обычные правила') && t.includes('Вернуться к спискам'));
  await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); eq(s.appliedSettings.library.mode, null); t = await text(); assert(t.includes('Черновик — Правила из списков')); assert(t.includes('Чистый старт'));
  for (let attempt = 0; attempt < 2 && (await state()).appliedSettings.library.mode !== 'LISTS'; attempt++) { await click('[data-act="applyChanges"]'); await sleep(850); }
  await wait('MigaDesign.api.getState().appliedSettings.library.mode === "LISTS" && MigaDesign.api.getState().appliedSettings.profiles.length === 1', 3500); s = await state(); eq(s.appliedSettings.profiles.length, 1); eq(s.appliedSettings.library.mode, 'LISTS');
  await click('[data-act="simpleBackToLists"]'); await sleep(120); assert((await text()).includes('Правила из списков. Ручные правила сохранены.')); assert(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'));
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(280);
  s = await state(); eq(s.settings.profiles.length, 1); eq(s.settings.library.mode, 'LISTS'); eq(s.appliedSettings.library.mode, 'LISTS'); assert((await text()).includes('Правила из списков. Ручные правила сохранены.')); assert(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'));
  await click('[data-act="switchRulesMode"]'); await click('[data-act="listConfirmRun"]'); s = await state(); eq(s.settings.library.mode, 'ORDINARY'); eq(s.appliedSettings.library.mode, 'LISTS'); await click('[data-act="applyChanges"]'); await wait('MigaDesign.api.getState().appliedSettings.library.mode === "ORDINARY"', 3500);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(280); s = await state(); eq(s.settings.profiles.length, 1); eq(s.settings.library.mode, 'ORDINARY'); eq(s.appliedSettings.library.mode, 'ORDINARY'); assert((await text()).includes('Обычные правила. Привязки списков сохранены и приостановлены.'));
  await click(`[data-act="editRoutingRow"][data-key="${pid}/${pid}"]`); t = await text(); assert(t.includes('Обычные правила') && t.includes('Вернуться к спискам')); eq((await ui()).manualOpen, true);
  await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); assert((await text()).includes('Чистый старт'));
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing list-mode edges at 360 px dark + fontScale 1.3: empty library message, conflict summary blocks switch, cancel and discard draft', async () => {
  await scenario('routing-lists-empty'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); let fin = s.settings.profiles[0].id; eq(s.settings.library.lists.length, 0); eq(await page.eval('document.querySelectorAll("[data-act=switchRulesMode]").length'), 0);
  await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); let t = await text(); assert(t.includes('Библиотека списков пуста. Чтобы вернуть обычные правила, нажмите «Перейти к обычным правилам», затем «Применить изменения».'));
  await click('[data-act="simpleBackToLists"]'); await sleep(100); assert((await text()).includes('Правила из списков. Ручные правила сохранены.')); await click('[data-act="switchRulesMode"]'); eq((await ui()).listConfirm.kind, 'mode'); await click('[data-act="listConfirmCancel"]'); eq((await state()).settings.library.mode, 'LISTS'); eq((await state()).appliedSettings.library.mode, null);
  await page.eval('MigaDesign.api.back()'); await sleep(100); eq((await ui()).exitPrompt, true); await click('[data-act="exitStay"]'); eq((await ui()).exitPrompt, false); eq((await state()).settings.library.mode, 'LISTS');
  await page.eval('MigaDesign.api.back()'); await sleep(100); eq((await ui()).exitPrompt, true); await click('[data-act="exitDiscard"]'); s = await state(); eq(s.settings.library.mode, null); eq(s.appliedSettings.library.mode, null); eq((await ui()).closed, true);
  await scenario('routing-lists-conflict'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  s = await state(); fin = s.settings.profiles[0].id; const finName = s.settings.profiles[0].name; const gerName = s.settings.profiles.find((p) => p.name.includes('Германия')).name; const before = JSON.stringify(s.settings.library);
  const expected = 'На «' + finName + '» список «Мессенджеры» пересекается с «Пересечение списков» → ' + gerName + ': 1 общих элементов. Один элемент не может идти сразу на два сервера.';
  await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, null); eq(JSON.stringify(s.settings.library), before); eq((await ui()).snackbar.text, expected);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing.unavailable both themes and several profiles: RuleListsScreen first, manualOpen warning/rules, header back and Escape', async () => {
  const notice = 'Не удалось прочитать или применить списки. VPN использует сохранённые правила. Изменение маршрутов заблокировано, исходные списки сохранены.';
  for (const theme of ['LIGHT', 'DARK']) {
    await scenario('routing-unavailable'); await page.eval(`MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("${theme}")`); await sleep(180);
    let s = await state(); eq(s.routingFault.raw, 'AAAAAg=='); eq(s.settings.library.lists.length, 0); eq(s.settings.library.mode, null); eq(s.settings.profiles.filter((p) => !p.hiddenFromRoutes).length, 3); eq((await ui()).manualOpen, false);
    let t = await text(); assert(t.includes('Название или правило')); assert(t.includes('Скрыть отключённые')); assert(t.includes('＋ Создать')); assert(t.includes('Из каталога…')); assert(t.includes('Ручной список · Финляндия · Хельсинки')); assert(t.includes('Ручной список · Германия · Франкфурт')); assert(!t.includes(notice), 'warning must not replace RuleListsScreen at the root'); for (const a of ['openNewList', 'openCatalogBrowse', 'editRoutingRow']) assert(await page.eval(`!!document.querySelector('[data-act="${a}"]')`), 'RuleListsScreen control missing: ' + a); eq(await page.eval('!!document.querySelector("[data-act=simpleBackToLists]")'), false);
    const finId = s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id;
    await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await sleep(120); eq((await ui()).manualOpen, true); t = await text(); assert(t.includes(notice)); for (const x of ['com.example.mail', 'com.example.maps', 'com.example.notes', 'docs.example.test', '203.0.113.128/25']) assert(t.includes(x), 'saved rule missing: ' + x); assert(t.includes('← Назад к маршрутам')); assert(!t.includes('Название или правило')); eq(await page.eval('!!document.querySelector("[data-act=simpleBackToLists]")'), true); eq(await page.eval('!!document.querySelector("[data-act=switchRoutingMode]")'), false); eq(await page.eval('!!document.querySelector("[data-act=switchRulesMode]")'), false);
    await click('[data-act="simpleBackToLists"]'); await sleep(120); eq((await ui()).manualOpen, false); t = await text(); assert(t.includes('Название или правило')); assert(!t.includes(notice));
    await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); eq((await ui()).manualOpen, true); await page.key('Escape', 'Escape'); await sleep(160); eq((await ui()).manualOpen, false); assert((await text()).includes('Название или правило'));
  }
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing.unavailable with 0 and 1 route profile in both themes: RuleListsScreen, saved-rules-only for one profile, back', async () => {
  const notice = 'Не удалось прочитать или применить списки. VPN использует сохранённые правила. Изменение маршрутов заблокировано, исходные списки сохранены.';
  for (const theme of ['LIGHT', 'DARK']) {
    await scenario('routing-unavailable-empty'); await page.eval(`MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("${theme}")`); await sleep(180);
    let s = await state(); eq(s.settings.profiles.length, 0); let t = await text(); assert(t.includes('Добавьте сервер, чтобы назначить списки.')); assert(t.includes('＋ Создать') && t.includes('Из каталога…')); eq(await page.eval('!!document.querySelector("[data-act=addConnection]")'), true); eq(await page.eval('!!document.querySelector("[data-act=openNewList]")'), true); eq(await page.eval('!!document.querySelector("[data-act=editRoutingRow]")'), false); assert(!t.includes(notice));
    await scenario('routing-unavailable-one'); await page.eval(`MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("${theme}")`); await sleep(180);
    s = await state(); eq(s.settings.profiles.length, 1); eq(s.settings.profiles[0].name, 'Финляндия · Хельсинки'); t = await text(); assert(t.includes('Ручной список · Финляндия · Хельсинки')); assert(!t.includes('Ручной список · Германия')); assert(!t.includes(notice)); const pid = s.settings.profiles[0].id;
    await click(`[data-act="editRoutingRow"][data-key="${pid}/${pid}"]`); await sleep(120); eq((await ui()).manualOpen, true); t = await text(); assert(t.includes(notice)); assert(t.includes('com.example.mail') && t.includes('com.example.maps') && t.includes('docs.example.test')); assert(!t.includes('203.0.113.128/25')); eq(await page.eval('!!document.querySelector("[data-act=simpleBackToLists]")'), true);
    await click('[data-act="simpleBackToLists"]'); await sleep(120); eq((await ui()).manualOpen, false); assert((await text()).includes('Ручной список · Финляндия · Хельсинки'));
  }
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing.unavailable blocked writes: delete, replacement and import refuse, document/draft/data intact after reload', async () => {
  const unavailable = 'Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений.';
  await scenario('routing-unavailable'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  const fingerprint = async () => { const s = await state(); return JSON.stringify({ settings: s.settings, appliedSettings: s.appliedSettings, theme: s.theme, routingFault: s.routingFault }); };
  const before = await fingerprint(); let s = await state(); const finId = s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id; const address = s.settings.profiles.find((p) => p.id === finId).address;
  await click('[data-act="navPage"][data-page="servers"]'); await sleep(180); await click(`[data-act="toggleServerMenu"][data-id="${finId}"]`); await click(`[data-act="openDeleteProfile"][data-id="${finId}"]`); eq((await ui()).modal.kind, 'deleteProfile'); await click('[data-act="deleteProfileConfirm"]'); await sleep(160); assert((await ui()).snackbar.text === unavailable); eq((await ui()).modal, null); eq(await fingerprint(), before);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(160); eq(await fingerprint(), before);
  await click('[data-act="navPage"][data-page="transfer"]'); await sleep(160); await click('[data-act="openFilePicker"][data-purpose="import"]'); await click('[data-act="fileSelected"][data-index="0"]'); await sleep(160); eq((await ui()).modal.kind, 'importOptions'); await click('[data-act="importSave"]'); await sleep(180); eq((await ui()).modal.kind, 'importOptions'); assert((await ui()).modal.error === unavailable); assert((await ui()).snackbar.text === unavailable); eq(await fingerprint(), before);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(160); eq(await fingerprint(), before);
  await click('[data-act="navPage"][data-page="servers"]'); await sleep(180); await click(`[data-act="toggleServerMenu"][data-id="${finId}"]`); await click(`[data-act="editInvitation"][data-id="${finId}"]`); eq((await ui()).editor, 'SERVER'); await click('[data-act="openImportText"]'); await fill('#paste-input', 'miga2:demo-sweden-2026'); await click('[data-act="importTextContinue"]'); await page.eval(`(() => { const el = document.querySelector('[data-change=selectInvitationTarget]'); el.value = 'separate'; el.dispatchEvent(new Event('change',{bubbles:true})); })()`); await click('[data-act="confirmPersonalInvitation"]'); await wait('MigaDesign.api.getUi().modal.error'); eq((await ui()).modal.error, unavailable); eq((await ui()).editor, 'SERVER'); eq((await state()).settings.profiles.find((p) => p.id === finId).address, address); eq(await fingerprint(), before);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(160); eq(await fingerprint(), before); await click('[data-act="navPage"][data-page="routes"]'); await sleep(200); const t = await text(); assert(t.includes('Название или правило')); assert(!t.includes('Не удалось прочитать или применить списки.'));
  await page.eval('MigaDesign.api.press("setProtocol", { limit: "V30" })'); assert((await ui()).snackbar.text === unavailable); eq(await fingerprint(), before);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing.unavailable RuleListsScreen create opens editor but save fails with LISTS_UNAVAILABLE and reloads intact', async () => {
  const unavailable = 'Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений.'; await scenario('routing-unavailable'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  const fp = async () => { const s = await state(); return JSON.stringify({ settings: s.settings, appliedSettings: s.appliedSettings, routingFault: s.routingFault, theme: s.theme }); }; const before = await fp();
  await click('[data-act="openNewList"]'); await sleep(140); assert((await ui()).ruleDraft, 'RuleListsScreen create must open the normal editor'); await fill('[data-bind="ui.ruleDraft.name"]', 'Новый список при повреждении'); await click('[data-act="ruleSave"]'); await sleep(160); const u = await ui(); assert(u.snackbar.text === unavailable); eq(u.ruleDraft.error, unavailable); eq(u.ruleDraft.saving, false); eq((await state()).settings.library.lists.length, 0); eq(await fp(), before);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(160); eq(await fp(), before); await click('[data-act="navPage"][data-page="routes"]'); await sleep(200); assert((await text()).includes('Название или правило')); eq((await state()).settings.library.lists.length, 0);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('MIGA-32: dependent deletion stages a draft, undo restores it and neutral deletion is immediate', async () => {
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); const fin = s.settings.profiles.find((p) => p.name === 'Финляндия · Хельсинки'); const nl = s.settings.profiles.find((p) => p.name === 'Нидерланды · Амстердам'); const original = JSON.stringify(s.settings);
  await click('[data-act="navPage"][data-page="servers"]'); await sleep(160); await click(`[data-act="toggleServerMenu"][data-id="${fin.id}"]`); await click(`[data-act="openDeleteProfile"][data-id="${fin.id}"]`); assert((await text()).includes('Зависимости:')); await click('[data-act="deleteProfileConfirm"]');
  s = await state(); assert(!s.settings.profiles.some((p) => p.id === fin.id)); eq(JSON.stringify(s.savedSettings), original);
  await click('[data-act="openPendingChanges"]'); assert((await text()).includes('Удалить VPN-профиль «Финляндия · Хельсинки» с этого устройства')); await click('[data-act="discardPendingChanges"]'); eq(JSON.stringify((await state()).settings), original);
  await wait('!MigaDesign.api.getUi().snackbar', 5000); await click(`[data-act="toggleServerMenu"][data-id="${nl.id}"]`); await click(`[data-act="openDeleteProfile"][data-id="${nl.id}"]`); assert((await text()).includes('Применять изменения не требуется')); await click('[data-act="deleteProfileConfirm"]'); s = await state(); assert(!s.savedSettings.profiles.some((p) => p.id === nl.id)); eq(s.settings.assignments, JSON.parse(original).assignments); eq(s.settings.library, JSON.parse(original).library);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('ordinary routes save separately: ORDINARY -> LISTS compiles and persists; LISTS -> ORDINARY restores and persists', async () => {
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  await click('[data-act="navPage"][data-page="routes"]'); await sleep(220); let s = await state();
  const fin = s.settings.profiles.find((p) => p.name === 'Финляндия · Хельсинки').id, ger = s.settings.profiles.find((p) => p.name === 'Германия · Франкфурт').id;
  const original = { assignments: JSON.parse(JSON.stringify(s.settings.assignments)), ipv4Rules: JSON.parse(JSON.stringify(s.settings.ipv4Rules)), domains: JSON.parse(JSON.stringify(s.settings.domainRules)) };
  const compiledApps = ['com.example.browser', 'com.example.messenger', 'org.example.chat', 'org.example.docs'];
  await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); eq((await ui()).manualOpen, true); await click('[data-act="switchRoutingMode"]'); s = await state();
  eq(s.settings.library.mode, 'LISTS'); eq(s.appliedSettings.library.mode, null); eq(s.settings.library.ordinary.assignments, original.assignments); eq(s.settings.library.ordinary.ipv4, original.ipv4Rules); eq(s.settings.library.ordinary.domains, original.domains);
  eq(Object.keys(s.settings.assignments).sort(), compiledApps); eq(s.settings.assignments['com.example.messenger'], fin); eq(s.settings.assignments['org.example.docs'], ger); eq(s.settings.domainRules.map((r) => r.pattern).sort(), ['*.example.net', 'example.org']); assert(s.settings.domainRules.every((r) => r.profileId === ger)); eq(s.settings.ipv4Rules, []); assert(!('com.example.mail' in s.settings.assignments));
  for (let attempt = 0; attempt < 2 && (await state()).appliedSettings.library.mode !== 'LISTS'; attempt++) { await click('[data-act="applyChanges"]'); await sleep(800); }
  await wait('MigaDesign.api.getState().appliedSettings.library.mode === "LISTS"', 3500); s = await state(); eq(s.appliedSettings.assignments, s.settings.assignments); eq(s.appliedSettings.domainRules, s.settings.domainRules);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(260); s = await state();
  eq(s.settings.library.mode, 'LISTS'); eq(s.appliedSettings.library.mode, 'LISTS'); eq(s.settings.library.ordinary.assignments, original.assignments); eq(s.settings.library.ordinary.ipv4, original.ipv4Rules); eq(s.settings.library.ordinary.domains, original.domains); eq(Object.keys(s.settings.assignments).sort(), compiledApps); eq(s.settings.domainRules.map((r) => r.pattern).sort(), ['*.example.net', 'example.org']); eq(s.settings.ipv4Rules, []);
  await click('[data-act="switchRulesMode"]'); await click('[data-act="listConfirmRun"]'); s = await state(); eq(s.settings.library.mode, 'ORDINARY'); eq(s.appliedSettings.library.mode, 'LISTS'); eq(s.settings.assignments, original.assignments); eq(s.settings.ipv4Rules, original.ipv4Rules); eq(s.settings.domainRules, original.domains); eq(s.settings.library.ordinary.assignments, original.assignments);
  for (let attempt = 0; attempt < 2 && (await state()).appliedSettings.library.mode !== 'ORDINARY'; attempt++) { await click('[data-act="applyChanges"]'); await sleep(800); }
  await wait('MigaDesign.api.getState().appliedSettings.library.mode === "ORDINARY"', 3500);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await click('[data-act="navPage"][data-page="routes"]'); await sleep(260); s = await state();
  eq(s.settings.library.mode, 'ORDINARY'); eq(s.appliedSettings.library.mode, 'ORDINARY'); eq(s.settings.assignments, original.assignments); eq(s.settings.ipv4Rules, original.ipv4Rules); eq(s.settings.domainRules, original.domains); eq(s.settings.library.ordinary.assignments, original.assignments); eq(s.settings.library.ordinary.ipv4, original.ipv4Rules); eq(s.settings.library.ordinary.domains, original.domains);
  await click('[data-act="switchRulesMode"]'); await click('[data-act="listConfirmRun"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); eq(Object.keys(s.settings.assignments).sort(), compiledApps); eq(s.settings.ipv4Rules, []); eq(s.settings.library.ordinary.assignments, original.assignments);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('MIGA-32: LISTS draft with inactive rules can undo dependent deletion and keep neutral deletion', async () => {
  await scenario('routing-lists-empty'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); const fin = s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id, ger = s.settings.profiles.find((p) => p.name.startsWith('Германия')).id, nl = s.settings.profiles.find((p) => p.name.startsWith('Нидерланды')).id;
  await click(`[data-act="editRoutingRow"][data-key="${fin}/${fin}"]`); await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); eq(s.settings.assignments, {}); eq(s.settings.ipv4Rules, []); eq(s.settings.domainRules, []);
  const ordinary = JSON.parse(JSON.stringify(s.settings.library.ordinary)); eq(Object.keys(ordinary.assignments).sort(), ['com.example.mail', 'com.example.maps', 'com.example.notes']); eq(ordinary.ipv4.map((r) => r.expression), ['203.0.113.128/25']); eq(ordinary.domains.map((r) => r.pattern), ['docs.example.test']);
  await click('[data-act="navPage"][data-page="servers"]'); await sleep(160);
  await click(`[data-act="toggleServerMenu"][data-id="${fin}"]`); await click(`[data-act="openDeleteProfile"][data-id="${fin}"]`); assert((await text()).includes('Сохранено:')); await click('[data-act="deleteProfileConfirm"]'); s = await state(); assert(!s.settings.profiles.some((p) => p.id === fin)); assert(s.savedSettings.profiles.some((p) => p.id === fin));
  await click(`[data-act="toggleServerMenu"][data-id="${nl}"]`); await click(`[data-act="openDeleteProfile"][data-id="${nl}"]`); await click('[data-act="deleteProfileConfirm"]'); await click('[data-act="openPendingChanges"]'); await click('[data-act="discardPendingChanges"]'); s = await state(); assert(!s.settings.profiles.some((p) => p.id === nl)); assert(s.settings.profiles.some((p) => p.id === fin) && s.settings.profiles.some((p) => p.id === ger)); eq(s.settings.assignments, ordinary.assignments);
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); s = await state(); assert(!s.settings.profiles.some((p) => p.id === nl)); eq(s.settings.library.mode, null); eq(s.settings.assignments, ordinary.assignments);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('MIGA-32: an IP rule added through SimpleRoutes survives as ordinary and drives activation', async () => {
  await scenario('routing-lists-empty'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); const nl = s.settings.profiles.find((p) => p.name.startsWith('Нидерланды')).id;
  await click(`[data-act="editRoutingRow"][data-key="${nl}/${nl}"]`); await sleep(120); await click('[data-act="simpleType"][data-type="IP"]'); await click('[data-act="simpleOpenAdd"]'); await fill('#simple-input-field', '198.51.100.77'); await click('[data-act="simpleManualSubmit"]'); await sleep(160);
  s = await state(); assert(s.settings.ipv4Rules.some((r) => r.profileId === nl && r.expression === '198.51.100.77'), 'IP rule was not added through SimpleRoutes'); assert(s.settings.profiles.find((p) => p.id === nl).enabled);
  await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, 'LISTS'); eq(s.settings.ipv4Rules, []); eq(s.settings.assignments, {}); eq(s.settings.domainRules, []); assert(s.settings.library.ordinary.ipv4.some((r) => r.profileId === nl && r.expression === '198.51.100.77'), 'IP rule was not saved into ordinary'); eq(s.settings.library.ordinary.assignments, { 'com.example.mail': s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id, 'com.example.maps': s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id, 'com.example.notes': s.settings.profiles.find((p) => p.name.startsWith('Германия')).id });
  await click('[data-act="switchRoutingMode"]'); s = await state(); assert(s.settings.profiles.find((p) => p.id === nl).enabled); assert(s.settings.ipv4Rules.some((r) => r.profileId === nl));
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('routing == null legacy flat state: deleting a server referenced by active rules is allowed, no false checkWrite ban', async () => {
  const usedMessage = 'Сервер используется в сохранённых списках или правилах. Удаление отменено.'; await scenario('routing-legacy-flat'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); eq(s.routingPresent, false); const fin = s.settings.profiles.find((p) => p.name.startsWith('Финляндия · Хельсинки')).id; assert(Object.values(s.settings.assignments).includes(fin)); assert(s.settings.domainRules.some((r) => r.profileId === fin));
  await click('[data-act="navPage"][data-page="servers"]'); await sleep(160); await click(`[data-act="toggleServerMenu"][data-id="${fin}"]`); await click(`[data-act="openDeleteProfile"][data-id="${fin}"]`); await click('[data-act="deleteProfileConfirm"]'); await sleep(180); s = await state(); assert(!s.settings.profiles.some((p) => p.id === fin), 'flat legacy delete must not be blocked'); assert(!((await ui()).snackbar && (await ui()).snackbar.text === usedMessage)); eq((await ui()).modal, null); eq(Object.keys(s.settings.assignments), ['com.example.notes']); eq(s.settings.ipv4Rules.map((r) => r.expression), ['203.0.113.128/25']); eq(s.settings.domainRules, []); eq(s.settings.library.ordinary.assignments, {});
  await page.navigate(base); await wait('document.readyState === "complete" && !!window.MigaDesign && !!window.MigaDesign.api'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(180); s = await state(); eq(s.routingPresent, false); assert(!s.settings.profiles.some((p) => p.id === fin)); eq(Object.keys(s.settings.assignments), ['com.example.notes']);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

await test('IP/domain conflicts: Kotlin RoutePlan messages, conflict dialog, LISTS summary and conflict-resolution cancel', async () => {
  await scenario('routing-ip-domain-conflict'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180);
  let s = await state(); const finName = s.settings.profiles[0].name; const gerName = s.settings.profiles.find((p) => p.name.includes('Германия')).name; const finId = s.settings.profiles[0].id;
  const domainLine = 'chat.openai.com · ' + gerName + ', ' + finName; const ipLine = '198.18.0.128/25 · ' + finName + ', ' + gerName; let t = await text(); assert(t.includes('Конфликты маршрутов · 2')); assert(t.includes(domainLine), 'domain conflict missing: ' + domainLine);
  await click('[data-act="showConflicts"]'); t = await text(); assert(t.includes(domainLine) && t.includes(ipLine)); eq((await ui()).modal.kind, 'message'); await click('[data-act="closeModal"]');
  await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await click('[data-act="switchRoutingMode"]'); s = await state(); eq(s.settings.library.mode, null); eq((await ui()).snackbar.text, 'На «' + finName + '» список «IP A» пересекается с «IP B» → ' + gerName + ': 1 общих элементов. Один элемент не может идти сразу на два сервера.\nЕщё пересечения: «Domain A» → «Domain B».');
  await scenario('conflict'); await page.eval('MigaDesign.api.setTheme("DARK")'); await sleep(180); s = await state(); const soc = s.settings.library.lists.find((l) => l.name.includes('Соцсети')); const fin = s.settings.profiles.find((p) => p.name.startsWith('Финляндия')).id; const nl = s.settings.profiles.find((p) => p.name.startsWith('Нидерланды')).id; const beforeCancel = JSON.stringify((await state()).settings.library);
  await click(`[data-act="openRoutingPicker"][data-key="${soc.id}/${nl}"]`); await click(`[data-act="pickOption"][data-value="${fin}"]`); await sleep(160); assert((await ui()).resolve, 'conflict resolver did not open'); await click('[data-act="resolveCancel"]'); eq((await ui()).resolve, null); eq(JSON.stringify((await state()).settings.library), beforeCancel);
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")'); errorsFresh();
});

// Iframe check is done with an auxiliary in-workspace host page and a new isolated profile window.
await test('MIGA-31: 320 dp refuses administrative storage error, saves ordinary VPN and reports duplicate', async () => {
  const capture = async (file) => {
    if (!captureInvitations) return;
    const output = path.join(root, 'verification', 'miga31');
    fs.mkdirSync(output, { recursive: true });
    await page.eval(`(() => { const style = document.createElement('style'); style.textContent = '#phone-frame{width:320px;height:700px;border:0;border-radius:0}.system-bar{height:24px;min-height:24px}'; document.head.append(style); })()`);
    await page.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 10, y: 10 });
    await page.screenshot(path.join(output, file));
  };
  if (captureInvitations) await page.send('Emulation.setDeviceMetricsOverride', { width: 1100, height: 760, deviceScaleFactor: 2, mobile: false });
  await scenario('clean'); await page.eval('MigaDesign.api.setWidth(320); MigaDesign.api.setFontScale(1.15); MigaDesign.api.setTheme("DARK"); MigaDesign.api.setFlag("administrationUnavailable", true)');
  await click('[data-act="addConnection"]');
  const enter = async (value) => { await click('[data-act="openImportText"]'); await fill('#paste-input', value); await click('[data-act="importTextContinue"]'); };
  await enter('miga3:claim-local-error');
  assert((await text()).includes('Не удалось прочитать исключения администрирования. Восстановите список и повторите импорт.'));
  await capture('admin-block-dark-320.png');
  eq((await state()).invitationRecovery, []); eq((await state()).savedSettings.profiles, []);
  await click('[data-act="closePersonalInvitation"]'); await enter('miga2:demo-sweden-2026');
  assert(await page.eval(`(() => { const d = document.querySelector('.invitation-confirm'), f = document.querySelector('#phone-frame'); return d.clientWidth <= f.clientWidth && d.scrollWidth <= d.clientWidth && d.querySelector('[data-act=confirmPersonalInvitation]').getBoundingClientRect().height >= 48; })()`));
  await capture('vpn-confirm-dark-320.png');
  await click('[data-act="closePersonalInvitation"]'); eq((await state()).savedSettings.profiles, []);
  await enter('miga2:demo-sweden-2026'); await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal');
  let s = await state(); eq(s.savedSettings.profiles.length, 1); eq(s.savedSettings.profiles[0].enabled, false); eq(s.cards, []);
  await click('[data-act="navPage"][data-page="transfer"]'); await click('[data-act="openFilePicker"][data-purpose="import"]');
  await click('[data-act="fileSelected"][data-index="3"]'); assert((await text()).includes('Доступ уже добавлен'));
  eq(await page.eval('!!document.querySelector("[data-act=confirmPersonalInvitation]")'), false);
  await click('[data-act="closePersonalInvitation"]');
  await page.navigate(base); await wait('!!window.MigaDesign?.api'); s = await state(); eq(s.savedSettings.profiles.length, 1); eq(s.cards, []); errorsFresh();
});

await test('MIGA-31: recover an interrupted one-time import without issuing it again', async () => {
  await scenario('clean'); await go('vps'); await page.eval('MigaDesign.api.setFlag("invitationUnknownOnce", true)');
  await click('[data-act="openAdminInvitation"]'); await click('[data-act="openImportText"]'); await fill('#paste-input', 'miga3:claim-recover-2026'); await click('[data-act="importTextContinue"]'); await click('[data-act="confirmPersonalInvitation"]');
  await wait('MigaDesign.api.getUi().modal?.error?.includes("Исход активации неизвестен")'); eq((await state()).invitationRecovery.length, 1); eq((await state()).savedSettings.profiles, []);
  await page.navigate(base); await wait('!!window.MigaDesign?.api'); await click('[data-act="showInvitationRecovery"]'); await click('[data-act="resumeInvitation"]');
  assert((await text()).includes('Продолжить импорт')); await click('[data-act="confirmPersonalInvitation"]');
  await wait('MigaDesign.api.getUi().modal?.uncertain'); assert((await text()).includes('Закрыть импорт'));
  await click('[data-act="closeInvitationOperation"]'); eq((await state()).invitationRecovery, []); eq((await state()).cards, []); errorsFresh();
});

await test('MIGA-31: confirmed VPN replacement is staged, undo retains old access and apply commits the new access', async () => {
  await scenario('clean'); await click('[data-act="addConnection"]');
  const enter = async (value) => { await click('[data-act="openImportText"]'); await fill('#paste-input', value); await click('[data-act="importTextContinue"]'); };
  const original = 'miga2:demo-sweden-2026', replacement = 'miga2:demo-sweden-new';
  await enter(original); await click('[data-act="confirmPersonalInvitation"]'); await wait('!MigaDesign.api.getUi().modal');
  const { id } = (await state()).settings.profiles[0];
  const replace = async () => {
    await click(`[data-act="toggleServerMenu"][data-id="${id}"]`); await click(`[data-act="editInvitation"][data-id="${id}"]`); await enter(replacement);
    eq(await page.eval('document.querySelector("[data-act=confirmPersonalInvitation]").disabled'), true);
    await page.eval(`(() => { const el = document.querySelector('[data-change=selectInvitationTarget]'); el.value = ${JSON.stringify(id)}; el.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    assert((await text()).includes('Подготовить замену VPN-доступа')); await click('[data-act="confirmPersonalInvitation"]');
  };
  await replace(); let s = await state(); eq(s.savedSettings.profiles[0].mockInvitation, original); eq(s.settings.profiles[0].mockInvitation, replacement);
  await click('[data-act="openPendingChanges"]'); await click('[data-act="discardPendingChanges"]'); eq((await state()).settings.profiles[0].mockInvitation, original);
  await wait('!MigaDesign.api.getUi().snackbar', 5000); await replace(); await click('[data-act="applyChanges"]');
  await wait(`MigaDesign.api.getState().savedSettings.profiles[0].mockInvitation === ${JSON.stringify(replacement)}`);
  eq((await state()).settings.profiles.length, 1); errorsFresh();
});

await test('MIGA-32: pending protocol and UDP summary, retry state and undo are accessible', async () => {
  await scenario('work'); await go('settings'); await click('[data-act="toggleConnectionDetails"]'); await click('[data-act="toggleLimitMenu"]'); await click('[data-act="setProtocol"][data-limit="V30"]');
  await go('diagnostics'); await click('[data-act="openWarmup"]'); await click('[data-act="setWarmupCount"][data-value="6"]'); await click('[data-act="saveWarmup"]');
  eq((await state()).journal.savedWarmup.count, 1); eq((await state()).journal.warmup.count, 6);
  await click('[data-act="openPendingChanges"]'); assert((await text()).includes('Протокол VPN: auto → 3.0')); assert((await text()).includes('Подготовка UDP-пути (LTE): изменение вступит в силу при следующем подключении'));
  await click('[data-act="closeModal"]'); await page.eval('MigaDesign.api.setFlag("applyErrorSim", true)'); await click('[data-act="applyChanges"]');
  await wait('MigaDesign.api.getUi().applyError'); assert(await page.eval('document.querySelector("[data-act=applyChanges]").innerText === "Повторить"'));
  await click('[data-act="openPendingChanges"]'); await click('[data-act="discardPendingChanges"]'); eq((await ui()).applyError, ''); eq((await state()).settings.protocolLimit, 'Automatic'); eq((await state()).journal.warmup.count, 1); errorsFresh();
});

await test('MIGA-32: saved port changes lag a running VPN and cannot be undone as a draft', async () => {
  await scenario('tunnel'); await click('[data-act="navPage"][data-page="transfer"]');
  const before = (await state()).appliedSettings.profiles.find((p) => p.address === '198.51.100.10' && !p.hiddenFromRoutes);
  await click('[data-act="openFilePicker"][data-purpose="ports"]'); await click('[data-act="fileSelected"][data-index="0"]');
  await click(`[data-act="portUpdateApply"][data-id="${before.id}"]`);
  let s = await state(); eq(s.savedSettings.profiles.find((p) => p.id === before.id).firstPort, 20100); eq(s.appliedSettings.profiles.find((p) => p.id === before.id).firstPort, before.firstPort);
  assert(await page.eval('document.querySelector("[data-act=applyChanges]").innerText === "Применить сохранённое"'));
  await click('[data-act="openPendingChanges"]'); assert((await text()).includes('Сохранённые настройки ещё не применены к текущему подключению.'));
  eq(await page.eval('!!document.querySelector("[data-act=discardPendingChanges]")'), false);
  await click('[data-act="closeModal"]'); await click('[data-act="applyChanges"]');
  await wait(`MigaDesign.api.getState().appliedSettings.profiles.find(p => p.id === ${JSON.stringify(before.id)}).firstPort === 20100`);
  s = await state(); eq(s.settings.profiles, s.appliedSettings.profiles); errorsFresh();
});

await test('MIGA-31: failed SSH credential edit or removal leaves stored login and remembered password intact', async () => {
  await scenario('admin'); const endpoint = () => state().then((s) => s.cards.find((c) => c.id === 'card-fin').ssh[0]);
  await click('[data-act="vpsCredentialsOpen"]'); await fill('[data-bind="ui.modal.password"]', 'demo-only'); await click('[data-act="vpsCredKeepToggle"]'); await click('[data-act="vpsCredentialsSave"]');
  const before = await endpoint(); assert(before.passwordSaved); eq((await ui()).modal, null);
  await click('[data-act="vpsCredentialsOpen"]'); await fill('[data-bind="ui.modal.login"]', 'another-user'); await click('[data-act="vpsCredKeepToggle"]');
  await page.eval('MigaDesign.api.setFlag("administrationWriteFail", true)'); await click('[data-act="vpsCredentialsSave"]'); assert((await text()).includes('Не удалось сохранить данные SSH.')); eq(await endpoint(), before); await click('[data-act="closeModal"]');
  await click('[data-act="vpsCredentialsOpen"]'); eq((await ui()).modal.login, before.user); eq((await ui()).modal.keep, true); assert(await page.eval('document.querySelector("[data-bind=\\"ui.modal.password\\"]").placeholder === "••••••••"')); errorsFresh();
});

await test('MIGA-47: reboot auto-restore failure cards, transitions, dismiss, WAITING and RUNNING', async () => {
  await scenario('work');
  const checkCard = async (btnId, reason, textFragment, expectedButtons) => {
    await click(`[data-testid="${btnId}"]`);
    await sleep(160);
    const card = await page.eval(`(() => {
      const el = document.querySelector('[data-testid="auto-restore-failure-card"]');
      if (!el) return null;
      return {
        reason: el.getAttribute('data-reason'),
        text: el.innerText,
        buttons: [...el.querySelectorAll('button')].map(b => b.innerText.trim())
      };
    })()`);
    assert(card, 'failure card missing for ' + reason);
    eq(card.reason, reason);
    assert(card.text.includes('VPN не восстановился после перезагрузки'), 'missing card title for ' + reason);
    assert(card.text.includes(textFragment), 'missing text fragment for ' + reason);
    eq(card.buttons, expectedButtons, 'buttons mismatch for ' + reason);
  };

  await checkCard('miga47-reboot-no-profile', 'NO_PROFILE', 'Нет активного сервера для подключения. Выберите или добавьте сервер и включите VPN.', ['К серверам', 'Скрыть']);
  await click('[data-act="autoRestoreGoServers"]'); eq((await ui()).page, 'servers');

  await checkCard('miga47-reboot-invitation-required', 'INVITATION_REQUIRED', 'Для выбранного сервера требуется обновить приглашение MIGA.', ['К серверам', 'Скрыть']);
  await click('[data-act="autoRestoreGoServers"]'); eq((await ui()).page, 'servers');

  await checkCard('miga47-reboot-invalid-routing', 'INVALID_ROUTING', 'Проверьте правила маршрутизации: нет активных правил, есть конфликт или выбранные приложения не установлены.', ['К маршрутам', 'Скрыть']);
  await click('[data-act="autoRestoreGoRoutes"]'); eq((await ui()).page, 'routes');

  await checkCard('miga47-reboot-permission-revoked', 'PERMISSION_REVOKED', 'Разрешение VPN было отозвано. Нажмите «Включить VPN», чтобы выдать разрешение системе.', ['Включить VPN', 'Скрыть']);
  await click('[data-act="autoRestoreEnableVpn"]'); await sleep(380);
  eq((await ui()).modal.kind, 'vpnPermission');
  await click('[data-act="vpnPermissionAllow"]');
  await wait('MigaDesign.api.getState().status.phase === "REPLIED"', 5000);
  eq(await page.eval('!!document.querySelector("[data-testid=auto-restore-failure-card]")'), false);
  eq((await state()).autoRestoreFailure, null);

  await checkCard('miga47-reboot-other-vpn', 'OTHER_VPN_ACTIVE', 'Сейчас активен другой VPN. Отключите его в настройках системы или включите MIGA вручную.', ['Включить VPN', 'Настройки VPN', 'Скрыть']);
  await click('[data-act="openSystemVpnSettings"]');
  eq((await ui()).modal.kind, 'systemVpnSettings');
  await click('[data-act="disableOtherVpnSim"]');
  assert(!(await state()).otherVpnActive);
  await click('[data-act="closeModal"]');
  await click('[data-act="dismissAutoRestoreFailure"]');
  eq(await page.eval('!!document.querySelector("[data-testid=auto-restore-failure-card]")'), false);

  await checkCard('miga47-reboot-bg-restricted', 'BACKGROUND_START_RESTRICTED', 'Система ограничила автозапуск MIGA в фоне. Включите VPN вручную или разрешите фоновую работу в настройках батареи.', ['Включить VPN', 'Скрыть']);
  await click('[data-act="autoRestoreEnableVpn"]');
  await wait('MigaDesign.api.getState().status.phase === "REPLIED"', 5000);
  eq(await page.eval('!!document.querySelector("[data-testid=auto-restore-failure-card]")'), false);

  await checkCard('miga47-reboot-start-failed', 'START_FAILED', 'Не удалось автоматически запустить VPN. Попробуйте включить его вручную.', ['Включить VPN', 'Скрыть']);
  await click('[data-act="dismissAutoRestoreFailure"]');
  eq(await page.eval('!!document.querySelector("[data-testid=auto-restore-failure-card]")'), false);

  // WAITING after reboot: no failure card, stop goes to IDLE
  await click('[data-testid="miga47-reboot-waiting"]'); await sleep(160);
  eq((await state()).status.phase, 'WAITING');
  eq(await page.eval('!!document.querySelector("[data-testid=auto-restore-failure-card]")'), false);
  assert((await text()).includes('Нет сети · ожидание подключения'));
  await click('[data-act="tunnelButton"]');
  await wait('MigaDesign.api.getState().status.phase === "IDLE"', 2500);

  // RUNNING after reboot: no failure card, settings preserved
  await click('[data-testid="miga47-reboot-running"]'); await sleep(160);
  eq((await state()).status.phase, 'RUNNING');
  eq(await page.eval('!!document.querySelector("[data-testid=auto-restore-failure-card]")'), false);
  assert((await state()).settings.profiles.some((p) => p.enabled && p.access37 && p.access37.pinned));
  errorsFresh();
});

await test('standalone copy works inside an iframe at 480x800 without network', async () => {
  const host = path.join(here, 'iframe-host.html');
  const html = [
    '<!doctype html><html lang="ru"><meta charset="utf-8"><title>iframe host</title>',
    '<body style="margin:0;background:#223"><iframe id="miga-iframe" src="../index.html" style="width:480px;height:800px;border:0" title="MIGA Android"></iframe>',
    '<script>window.addEventListener("load",()=>{const f=document.getElementById("miga-iframe");f.addEventListener("load",()=>{document.title="iframe-ready:"+(f.contentDocument?document.title:"no-dom")})});</script>',
    '</body></html>'
  ].join('\n');
  fs.writeFileSync(host, html, 'utf8');
  await page.send('Page.navigate', { url: pathToFileUrl(host) }); await sleep(900);
  const tree = await page.send('Page.getFrameTree');
  const child = tree.frameTree.childFrames && tree.frameTree.childFrames[0];
  assert(child, 'iframe frame was not attached');
  const ctx = page.events.filter((e) => e.method === 'Runtime.executionContextCreated' && e.params.context.auxData && e.params.context.auxData.frameId === child.frame.id && e.params.context.auxData.isDefault).pop();
  assert(ctx, 'iframe default execution context was not created');
  const info = await page.send('Runtime.evaluate', { contextId: ctx.params.context.id, returnByValue: true, expression: 'JSON.stringify({title:document.title,hasApi:!!(window.MigaDesign&&window.MigaDesign.api),text:document.querySelector("#phone-frame")?.innerText.slice(0,80)})' });
  const o = JSON.parse(info.result.value); assert(o.hasApi, 'iframe did not boot the standalone app: ' + JSON.stringify(o)); assert((o.text || '').includes('MIGA'), 'iframe content is blank: ' + JSON.stringify(o)); assert(page.requestUrls.every(isEmbeddedResource), 'iframe made network requests'); errorsFresh();
});

console.log('\nSUMMARY', JSON.stringify({ total: results.length, passed: results.filter((r) => r.ok).length, failed }, null, 2));
if (!only) {
  fs.writeFileSync(path.join(root, 'tests', 'browser-results.json'), JSON.stringify({ when: new Date().toISOString(), browser: 'Chrome headless, isolated profile', results }, null, 2));
}
try { browser.page.ws.close(); } catch (_) { /* browser is closed by process exit */ }
browser.child.kill();
process.exit(failed || !results.length ? 1 : 0);
