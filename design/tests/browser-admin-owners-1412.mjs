// Windows 1.4.12 — G-08 review: Ssh (selected) vs SshActionServer (connected) vs live card fingerprint, EditingOwner path, G-07/диагностика/удаление.
// Run: node design/tests/browser-admin-owners-1412.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.join(here, '..');
const outDir = path.join(root, 'verification', '1.4.12', 'servers', 'admin-owners');
fs.mkdirSync(outDir, { recursive: true });
const browser = await launchBrowser();
const page = browser.page;
const checks = [];
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const js = (v) => JSON.stringify(v);
async function test(name, fn) { try { await fn(); checks.push({ name, status: 'PASS' }); console.log('PASS  ' + name); } catch (e) { checks.push({ name, status: 'FAIL', error: e.stack || String(e) }); console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const text = (selector) => page.eval(`((e)=>e ? e.textContent.trim() : null)(document.querySelector(${js(selector)}))`);
const exists = (selector) => page.eval(`!!document.querySelector(${js(selector)})`);
const count = (selector) => page.eval(`document.querySelectorAll(${js(selector)}).length`);
const shot = (name) => page.screenshot(path.join(outDir, name));
const click = async (selector, wait = 40) => { await page.click(selector); await sleep(wait); };
async function setInput(selector, value) {
  await page.eval(`(() => { const e=document.querySelector(${js(selector)}); if(!e) throw new Error('not found: ' + ${js(selector)}); e.focus(); e.value=${js(String(value))}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`);
  await sleep(30);
}
const load = async (id) => { await page.eval(`MigaDesign.win1412.loadScenario(${js(id)})`); await sleep(40); };
const rec = (id, expr) => page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id===${js(id)}); return ${expr}; })()`);
const o = (id, expr) => page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id===${js(id)}), O=MigaDesign.win1412adminowners; return ${expr}; })()`);
const explainHasPortSuffix = async () => (await text('[data-testid="adm-diag-udp-explanation"]')).includes('Сервер выберет один свободный порт из диапазона.');

try {
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.waitFor(`!!window.MigaDesign && !!MigaDesign.win1412.getState() && !!document.querySelector('[data-testid="adm-clients-list"]')`, 15000);
  await sleep(70);

  await test('Обычный запуск file:// без loadScenario: Запад → отключение/подключение SSH-владельца → G-07-кнопки и SSH-диагностика пересчитываются; штатный admin-owner-select/поля на месте', async () => {
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-card-back"]'); await click('[data-testid="admin-row-vps-west"] .w1412-sv-admin-open');
    assert.equal(await exists('[data-testid="owner-model"]'), true); assert.equal(await count('[data-testid^="owner-record-"]'), 1); assert.equal(await exists('[data-testid="admin-owner-select"]'), false);
    assert.equal(await rec('vps-west', 'r.sshConnected'), true); assert.equal(await o('vps-west', 'O.hasConfirmedSsh(r)'), true);
    assert.equal(await exists('[data-testid="admin-update-miga"]'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    assert.match(await text('[data-testid="admin-owner-summary"]'), /operator@203\.0\.113\.11:22 · подключён/);
    await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await rec('vps-west', 'r.sshConnected'), false); assert.equal(await o('vps-west', 'O.hasConfirmedSsh(r)'), false); assert.equal(await rec('vps-west', 'r.sshConfirmed'), false);
    assert.equal(await exists('[data-testid="admin-update-miga"]'), false); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), false); assert.equal(await text('[data-testid="admin-ssh-toggle"]'), 'Подключиться по SSH');
    await shot('01-fresh-west-disconnected-dark.png');
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]');
    assert.equal(await explainHasPortSuffix(), true); assert.equal(await rec('vps-west', 'r.access.capabilities.ssh_diagnostics'), false);
    await click('[data-testid="admin-back"]'); await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await rec('vps-west', 'r.sshConnected'), true); assert.equal(await rec('vps-west', 'r.sshConfirmed'), true); assert.equal(await o('vps-west', 'O.hasConfirmedSsh(r)'), true);
    assert.equal(await exists('[data-testid="admin-update-miga"]'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await explainHasPortSuffix(), false); assert.equal(await rec('vps-west', 'r.access.capabilities.ssh_diagnostics'), true);
    await click('[data-testid="admin-back"]'); await shot('02-fresh-west-connected-dark.png');
  });

  await test('Два одноимённых VPS: выбран отключённый operator, пока root подключён → SshActionServer=root/actions/подтверждение живы; отключаем root → оба отключены → G-07/диагностика выкл.; повторный OwnerSession → EditingOwner → пароль подключает operator; чужой fingerprint снимает привязку', async () => {
    await load('servers-admin-same-name-dark');
    const otherBefore = await rec('vps-same-vpn', 'JSON.stringify({host:r.host,user:r.sshUser,owners:r.sshOwners,access:r.access.source,settings:r.settings})');
    await click('[data-testid="admin-row-vps-same-ssh"] .w1412-sv-admin-open');
    assert.equal(await count('[data-testid^="owner-record-"]'), 2); assert.equal(await exists('[data-testid="admin-owner-select"]'), true); assert.equal(await rec('vps-same-ssh', 'r.activeOwnerId'), 'same-ssh-root');
    assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    await setInput('[data-testid="admin-owner-select"]', 'same-ssh-operator');
    assert.equal(await rec('vps-same-ssh', 'r.activeOwnerId'), 'same-ssh-operator'); assert.equal(await rec('vps-same-ssh', 'r.host'), '203.0.113.19'); assert.equal(await rec('vps-same-ssh', 'r.sshUser'), 'operator');
    assert.equal(await o('vps-same-ssh', 'O.actionOwner(r).id'), 'same-ssh-root', 'SshActionServer=root, т.к. выбранный operator отключён'); assert.equal(await o('vps-same-ssh', 'O.hasConfirmedSsh(r)'), true);
    assert.match(await text('[data-testid="admin-owner-summary"]'), /^root@203\.0\.113\.10:22 · подключён/);
    assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true, 'действия идут по подключённому SshActionServer=root, а не по выбранному operator');
    await shot('03-same-name-operator-selected-root-acts-dark.png');
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await explainHasPortSuffix(), false); assert.equal(await rec('vps-same-ssh', 'r.access.capabilities.ssh_diagnostics'), true);
    await click('[data-testid="admin-back"]');
    await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await rec('vps-same-ssh', 'r.sshConnected'), false); assert.equal(await o('vps-same-ssh', 'O.actionOwner(r).id'), 'same-ssh-operator'); assert.equal(await o('vps-same-ssh', 'O.hasConfirmedSsh(r)'), false);
    assert.match(await text('[data-testid="admin-owner-summary"]'), /^operator@203\.0\.113\.19:22 · нет сеанса/); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), false); assert.equal(await exists('[data-testid="admin-update-miga"]'), false);
    await shot('04-same-name-both-disconnected-dark.png');
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await explainHasPortSuffix(), true); assert.equal(await rec('vps-same-ssh', 'r.access.capabilities.ssh_diagnostics'), false);
    await click('[data-testid="admin-back"]');
    await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await exists('[data-testid="owner-editor"]'), true); assert.equal(await rec('vps-same-ssh', 'r.editingOwner'), true); assert.equal(await rec('vps-same-ssh', 'r.ownerEditor.mode'), 'edit'); assert.equal(await text('[data-testid="owner-editor"] h4'), 'Реквизиты SSH');
    await setInput('[data-testid="owner-editor-password"]', 'secret'); await click('[data-testid="owner-editor-save"]');
    assert.equal(await rec('vps-same-ssh', 'r.editingOwner'), false); assert.equal(await o('vps-same-ssh', 'O.actionOwner(r).id'), 'same-ssh-operator'); assert.equal(await o('vps-same-ssh', 'O.hasConfirmedSsh(r)'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await explainHasPortSuffix(), false); await click('[data-testid="admin-back"]');
    assert.equal(await rec('vps-same-ssh', 'r.sshConnected'), true); assert.equal(await rec('vps-same-ssh', 'r.sshConfirmed'), true);
    // Чужой fingerprint: подключённый confirmed-владелец больше не подтверждает карточку.
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(), r=s.serversAdmin.records.find(x=>x.id==='vps-same-ssh'); r.sshOwners.find(x=>x.id==='same-ssh-operator').bindingFingerprint='foreign-fp'; MigaDesign.win1412adminowners.syncCard(r); MigaDesign.win1412.setTheme('dark', true); return true; })()`); await sleep(40);
    assert.equal(await o('vps-same-ssh', 'O.hasConfirmedSsh(r)'), false); assert.equal(await rec('vps-same-ssh', 'r.sshConnected'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), false); assert.equal(await rec('vps-same-ssh', 'r.access.capabilities.ssh_diagnostics'), false);
    await page.eval(`(() => { const r=MigaDesign.win1412.getState().serversAdmin.records.find(x=>x.id==='vps-same-ssh'); r.sshOwners.find(x=>x.id==='same-ssh-operator').bindingFingerprint=r.fingerprint; MigaDesign.win1412adminowners.syncCard(r); MigaDesign.win1412.setTheme('dark', true); return true; })()`); await sleep(40);
    assert.equal(await o('vps-same-ssh', 'O.hasConfirmedSsh(r)'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true); assert.equal(await rec('vps-same-ssh', 'r.access.capabilities.ssh_diagnostics'), true);
    assert.equal(await rec('vps-same-vpn', 'JSON.stringify({host:r.host,user:r.sshUser,owners:r.sshOwners,access:r.access.source,settings:r.settings})'), otherBefore);
  });

  await test('VPN-only второй одноимённый VPS: OwnerAction → AddOwner/ошибка/дубликат/отмена → добавление; OwnerSession → EditingOwner-пароль; invitation→SSH-ветка G-07/диагностика; данные соседей целы', async () => {
    await load('servers-admin-same-name-dark');
    const firstBefore = await rec('vps-same-ssh', 'JSON.stringify(r)');
    await click('[data-testid="admin-row-vps-same-vpn"] .w1412-sv-admin-open');
    const before = JSON.parse(await rec('vps-same-vpn', 'JSON.stringify({settings:r.settings,access:r.access.source})'));
    assert.equal(await count('[data-testid^="owner-record-"]'), 0); assert.equal(await rec('vps-same-vpn', 'r.hasSsh'), false); assert.equal(await exists('[data-testid="owner-add-start"]'), false, 'вымышленной отдельной кнопки добавления нет — OwnerAction штатный');
    assert.equal(await exists('[data-testid="admin-update-miga"]'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    await click('[data-testid="admin-ssh-toggle"]'); assert.equal(await exists('[data-testid="owner-editor"]'), true); assert.equal(await rec('vps-same-vpn', 'r.ownerEditor.mode'), 'add'); assert.equal(await page.eval(`document.querySelector('[data-testid="owner-editor-host"]').value`), '203.0.113.10');
    await click('[data-testid="owner-editor-save"]'); assert.equal(await text('[data-testid="owner-editor-error"]'), 'Укажите адрес сервера и пользователя SSH.');
    await setInput('[data-testid="owner-editor-host"]', '203.0.113.10'); await setInput('[data-testid="owner-editor-user"]', 'root'); await click('[data-testid="owner-editor-save"]'); assert.equal(await text('[data-testid="owner-editor-error"]'), 'Сервер с таким адресом и пользователем SSH уже есть в списке.');
    await setInput('[data-testid="owner-editor-host"]', '203.0.113.61'); await setInput('[data-testid="owner-editor-user"]', 'ops'); await click('[data-testid="owner-editor-cancel"]');
    assert.equal(await exists('[data-testid="owner-editor"]'), false); assert.equal(await count('[data-testid^="owner-record-"]'), 0); assert.equal(await rec('vps-same-vpn', 'r.hasSsh'), false); assert.equal(await rec('vps-same-vpn', 'r.editingOwner'), false);
    assert.deepEqual(JSON.parse(await rec('vps-same-vpn', 'JSON.stringify({settings:r.settings,access:r.access.source})')), before);
    await click('[data-testid="admin-ssh-toggle"]'); await setInput('[data-testid="owner-editor-host"]', '203.0.113.61'); await setInput('[data-testid="owner-editor-user"]', 'ops'); await click('[data-testid="owner-editor-save"]');
    assert.equal(await count('[data-testid^="owner-record-"]'), 1); assert.equal(await rec('vps-same-vpn', 'r.hasSsh'), true); assert.equal(await rec('vps-same-vpn', 'r.host'), '203.0.113.61'); assert.equal(await rec('vps-same-vpn', 'r.sshUser'), 'ops'); assert.equal(await rec('vps-same-vpn', 'r.sshConfirmed'), false); assert.equal(await o('vps-same-vpn', 'O.hasConfirmedSsh(r)'), false);
    assert.equal(await exists('[data-testid="admin-update-miga"]'), true); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    await shot('05-vpn-only-owner-added-unconfirmed-dark.png');
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await explainHasPortSuffix(), true); await click('[data-testid="admin-back"]');
    await click('[data-testid="admin-ssh-toggle"]'); assert.equal(await exists('[data-testid="owner-editor"]'), true); assert.equal(await rec('vps-same-vpn', 'r.ownerEditor.mode'), 'edit'); await setInput('[data-testid="owner-editor-password"]', 'secret'); await click('[data-testid="owner-editor-save"]');
    assert.equal(await rec('vps-same-vpn', 'r.sshConfirmed'), true); assert.equal(await rec('vps-same-vpn', 'r.sshConnected'), true); assert.equal(await exists('[data-testid="admin-update-miga"]'), false); assert.equal(await exists('[data-testid="admin-reinstall-miga"]'), true);
    await click('[data-testid="open-server-management"]'); await click('[data-testid="admin-tab-diagnostics"]'); assert.equal(await explainHasPortSuffix(), false); assert.equal(await rec('vps-same-vpn', 'r.access.capabilities.ssh_diagnostics'), true);
    const after = JSON.parse(await rec('vps-same-vpn', 'JSON.stringify({settings:r.settings,access:r.access.source})')); assert.deepEqual(after, before); assert.equal(await rec('vps-same-ssh', 'JSON.stringify(r)'), firstBefore);
    await shot('06-vpn-only-owner-confirmed-dark.png');
  });

  await test('Светлая тема и минимальное окно 839×522: список владельцев и EditingOwner-форма читаемы, без горизонтального overflow', async () => {
    await load('servers-admin-same-name-dark');
    await page.eval(`(() => { const s=MigaDesign.win1412.getState(); s.viewport={width:839,height:522}; s.windowMaximized=false; MigaDesign.win1412.setTheme('light', true); return true; })()`);
    await sleep(60); await click('[data-testid="admin-row-vps-same-ssh"] .w1412-sv-admin-open');
    assert.equal(await rec('vps-same-ssh', 'r.sshOwners.length'), 2);
    await setInput('[data-testid="admin-owner-select"]', 'same-ssh-operator'); await click('[data-testid="admin-ssh-toggle"]'); await click('[data-testid="admin-ssh-toggle"]');
    assert.equal(await exists('[data-testid="owner-editor"]'), true);
    const fit = await page.eval(`(() => { const a=document.querySelector('[data-testid="app-frame"]'), e=document.querySelector('[data-testid="owner-model"]'), r=e.getBoundingClientRect(), ar=a.getBoundingClientRect(); return {inside:r.left>=ar.left-1 && r.right<=ar.right+1, scroll:a.scrollWidth<=a.clientWidth+1, theme:a.dataset.theme}; })()`);
    assert.deepEqual(fit, { inside: true, scroll: true, theme: 'light' });
    await shot('07-owners-light-min-editing-owner.png');
    await click('[data-testid="owner-editor-cancel"]');
  });

  await test('Только локальные file://-ресурсы и нет JS-исключений', async () => {
    assert.equal(page.errors.length, 0, page.errors.join(' | '));
    assert.deepEqual(page.requestUrls.filter((u) => /^https?:/i.test(u)), []);
  });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  console.log(`\nИтого браузер G-08 SSH-владельцы 1.4.12: ${checks.length - failed.length}/${checks.length} PASS`);
  fs.writeFileSync(path.join(outDir, 'browser-admin-owners-report.json'), JSON.stringify({ generatedAt: new Date().toISOString(), passed: checks.length - failed.length, total: checks.length, results: checks }, null, 2));
  if (failed.length) process.exitCode = 1;
  try { await Promise.race([page.close(), sleep(800)]); } catch (_) { /* ignore */ }
  try { browser.child.kill(); } catch (_) { /* ignore */ }
}
