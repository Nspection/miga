// Capture source-based screenshots of the standalone Android copy in an isolated headless Chrome.
// Usage (from design/android): node tests/capture-1412.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from '../../tests/cdp.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const out = path.join(root, 'screenshots');
fs.mkdirSync(out, { recursive: true });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const browser = await launchBrowser({});
const page = browser.page;
const base = pathToFileUrl(path.join(root, 'index.html'));
async function shot(name) {
  await sleep(120);
  await page.screenshot(path.join(out, name + '.png'), '[data-testid="app-frame"]');
  console.log('shot', name);
}
async function scenario(id) { await page.eval(`MigaDesign.api.setScenario(${JSON.stringify(id)})`); await sleep(330); }
async function go(id) { await page.eval(`MigaDesign.api.goPage(${JSON.stringify(id)})`); await sleep(300); }
async function wait(expr, timeout = 4000) { await page.waitFor(expr, timeout, 50); }
async function scrollPhoneBottom() { await page.eval('(() => { const es=[...document.querySelectorAll("#phone-frame .app-body .scroll")]; es.forEach((e) => { e.scrollTop = e.scrollHeight; }); return true; })()'); await sleep(80); }
async function setHarnessSelect(id, value) { await page.eval(`(() => { const e=document.getElementById(${JSON.stringify(id)}); e.value=${JSON.stringify(value)}; e.dispatchEvent(new Event('change',{bubbles:true})); return true; })()`); await sleep(120); }
async function click(selector) {
  const r = await page.eval(`(() => { const es=[...document.querySelectorAll(${JSON.stringify(selector)})].filter(e=>!e.disabled&&e.getBoundingClientRect().width>0); const e=es[0]; if(!e) throw new Error('no '+${JSON.stringify(selector)}); e.scrollIntoView({block:'center'}); const r=e.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2}; })()`);
  for (const type of ['mouseMoved', 'mousePressed', 'mouseReleased']) await page.send('Input.dispatchMouseEvent', { type, x: r.x, y: r.y, button: 'left', clickCount: 1 });
  await sleep(180);
}
async function fill(selector, value) {
  const r = await page.eval(`(() => { const e=document.querySelector(${JSON.stringify(selector)}); e.scrollIntoView({block:'center'}); const r=e.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2}; })()`);
  for (const type of ['mouseMoved', 'mousePressed', 'mouseReleased']) await page.send('Input.dispatchMouseEvent', { type, x: r.x, y: r.y, button: 'left', clickCount: 1 });
  await sleep(60);
  await page.eval(`(() => { const e=document.querySelector(${JSON.stringify(selector)}); e.focus(); e.select(); })()`);
  await page.send('Input.insertText', { text: String(value) }); await sleep(160);
}
try {
  await page.navigate(base);
  await scenario('work'); await shot('01-tunnel-light-412');
  await page.eval('MigaDesign.api.setTheme("DARK")'); await shot('02-tunnel-dark-412');
  await page.eval('MigaDesign.api.setTheme("SYSTEM"); MigaDesign.api.setWidth(360)'); await shot('03-tunnel-360');
  await page.eval('MigaDesign.api.setWidth(480); MigaDesign.api.setFontScale(1.5)'); await shot('04-tunnel-480-font150');
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1)');
  await scenario('full'); await shot('05-tunnel-full-strict');
  await scenario('migration'); await shot('06-tunnel-migration');
  await scenario('work'); await click('[data-act="openPrimary"]'); await shot('07-primary-server');
  await scenario('servers-errors'); await shot('08-servers-errors');
  await scenario('work'); await go('servers'); let s = await page.eval('MigaDesign.api.getState()'); const fin = s.settings.profiles.find((p) => p.name.startsWith('Финляндия · Хельсинки')).id; await click('[data-act="openServerDetails"][data-id="' + fin + '"]'); await shot('09-server-details'); await click('[data-act="shareProfile"][data-id="' + fin + '"]'); await shot('10-share-qr');
  await scenario('conflict'); await shot('11-routes-conflict');
  await scenario('work'); await go('routes'); await shot('12-routes-lists');
  await scenario('routing-manual'); await shot('13-routes-simple');
  await scenario('routing-advanced'); await shot('14-routes-advanced');
  await scenario('rule-editor'); await sleep(240); await shot('15-rule-editor');
  await scenario('catalog'); await sleep(330); await shot('16-catalog');
  await scenario('transfer'); await go('transfer'); await click('[data-act="transferTab"][data-index="1"]'); await shot('17-transfer-export');
  await click('[data-act="transferTab"][data-index="0"]'); await click('[data-act="openFilePicker"][data-purpose="import"]'); await click('[data-act="fileSelected"][data-index="0"]'); await shot('18-transfer-import-preview'); await click('[data-act="closeModal"]');
  await scenario('settings'); await shot('19-settings');
  await scenario('diagnostics'); await shot('20-diagnostics');
  await scenario('about'); await shot('21-about');
  await scenario('updates'); await shot('22-updates-available');
  await click('#update-main-button'); await shot('23-update-confirm'); await click('[data-act="closeModal"]');
  await scenario('updates-source'); await shot('24-update-source');
  await scenario('update-permission'); await shot('25-update-permission');
  await scenario('work'); await go('vps'); await shot('26-vps-directory');
  await scenario('admin'); await shot('27-vps-detail-ssh');
  await click('[data-act="openServiceDetails"]'); await shot('28-service-vpn');
  await scenario('admin-server'); await shot('29-server-admin-invitations');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="1"]'); await shot('30-server-admin-sessions');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="2"]'); await shot('31-server-admin-check');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="3"]'); await shot('32-server-admin-settings');
  await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="4"]'); await shot('33-server-admin-ports');
  await scenario('site'); await shot('34-site-summary');
  await click('[data-act="siteOpenSettings"]'); await shot('35-site-settings-site');
  await click('[data-act="siteTab"][data-index="1"]'); await shot('36-site-settings-updates');
  await click('[data-act="siteTab"][data-index="2"]'); await shot('37-site-settings-owner');
  await click('[data-act="siteTab"][data-index="3"]'); await shot('38-site-settings-advanced');
  await scenario('clean'); await shot('39-clean-install');
  await scenario('work'); await page.eval('MigaDesign.api.setTheme("DARK")'); await go('servers'); await shot('40-servers-dark');
  await go('settings'); await shot('41-settings-dark');
  await go('routes'); await sleep(280); await shot('42-routes-dark');
  await scenario('site-first'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3)'); await sleep(150);
  await click('[data-act="openSite"]'); await click('[data-act="siteOpenSettings"]'); await fill('[data-bind="ui.site.card-fin.domainInput"]', 'first.example.org');
  await click('[data-act="sitePreflight"]'); await sleep(540); await click('[data-act="siteApplyConfig"]');
  await shot('43-owner-first-360-font130');
  await page.eval('MigaDesign.api.setFlag("siteOwnerFailOnce", true)'); await click('[data-act="ownerFirstSubmit"]'); await wait('MigaDesign.api.getUi().modal && !MigaDesign.api.getUi().modal.busy && MigaDesign.api.getUi().modal.availabilityError');
  await shot('44-owner-first-retry-after-unknown');
  await click('[data-act="ownerFirstSubmit"]'); await wait('MigaDesign.api.getUi().modal && MigaDesign.api.getUi().modal.kind === "siteOwnerSuccess"'); await shot('45-owner-first-success-360-font130');
  await click('[data-act="siteOwnerSaved"]'); await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1)');
  await scenario('site-sync'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]'); await scrollPhoneBottom(); await shot('46-site-sync-unknown');
  await page.eval('MigaDesign.api.setFlag("siteRecoverError", true)'); await click('[data-act="siteRecover"]'); await sleep(720); await scrollPhoneBottom(); await shot('47-site-sync-recover-error');
  await scenario('site-legacy-sync'); await click('[data-act="siteOpenSettings"]'); await click('[data-act="siteTab"][data-index="3"]'); await scrollPhoneBottom(); await shot('48-site-legacy-sync');
  await scenario('vps-multi-ssh'); await shot('49-vps-multi-ssh');
  await scenario('vps-unknown'); await shot('50-vps-unknown-lifecycle');
  await click('[data-act="vpsRecoverLifecycle"]'); await shot('51-vps-lifecycle-recovered');
  await scenario('vps-legacy'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setTheme("DARK")'); await sleep(150); await shot('52-vps-legacy-dark-360');
  await click('[data-act="vpsServiceOpen"][data-action="update"]'); await shot('53-vps-legacy-update-confirm-dark-360'); await click('[data-act="closeModal"]');
  await page.eval('MigaDesign.api.setFlag("vpsOutcomeCandidateFailedOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="update"]'); await click('[data-act="vpsServiceConfirm"]'); await shot('54-vps-legacy-candidate-failed-dark-360');
  await page.eval('MigaDesign.api.setFlag("vpsOutcomeUnknownOnce", true)'); await click('[data-act="vpsServiceOpen"][data-action="update"]'); await click('[data-act="vpsServiceConfirm"]'); await shot('55-vps-legacy-unknown-dark-360');
  await click('[data-act="openServiceDetails"]'); await shot('56-vps-legacy-recovery-dark-360'); await click('[data-act="vpsRecoverLifecycle"]'); await shot('57-vps-legacy-recovered-dark-360');
  await scenario('admin-server'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setTheme("DARK")'); await sleep(150);
  await click('[data-act="adminEditInvite"][data-id="cl-phone-2ad9c40e"]'); await fill('[data-bind="ui.admin.card-fin.form.name"]', 'Анна · сбой'); await setHarnessSelect('h-server-error', 'revision_conflict'); await click('[data-act="adminSaveInvite"]'); await shot('58-server-error-invite-dark-360');
  await scenario('admin-server'); await page.eval('MigaDesign.api.setTheme("DARK")'); await click('[data-act="adminTabMenu"][data-id="card-fin"]'); await click('[data-act="adminTab"][data-index="3"]'); await fill('[data-bind="ui.admin.card-fin.settingsDraft.dns_server"]', '9.9.9.9'); await setHarnessSelect('h-server-error', 'dns_apply_failed'); await click('[data-act="adminSaveSettings"]'); await shot('59-server-error-settings-dark-360');
  await scenario('work'); await page.eval('MigaDesign.api.setTheme("DARK")'); await go('updates'); await setHarnessSelect('h-update-error', 'UPD_SEQUENCE_CONFLICT'); await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"'); await shot('60-manifest-sequence-conflict-dark-360');
  await scenario('work'); await page.eval('MigaDesign.api.setTheme("DARK")'); await go('updates'); await setHarnessSelect('h-update-error', 'UPD_STORAGE'); await click('[data-act="updateCheck"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"'); await shot('61-manifest-storage-error-dark-360');
  await scenario('updates'); await page.eval('MigaDesign.api.setTheme("DARK")'); await setHarnessSelect('h-update-stage-error', 'DOWNLOAD:UPD_FETCH'); await click('#update-main-button'); await click('[data-act="confirmUpdate"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"'); await shot('62-update-download-error-dark-360');
  await scenario('update-cached'); await page.eval('MigaDesign.api.setTheme("DARK")'); await setHarnessSelect('h-update-stage-error', 'VERIFY:UPD_SIG_INVALID'); await click('#update-main-button'); await click('[data-act="confirmUpdate"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"'); await shot('63-update-verify-signature-dark-360');
  await scenario('update-cached'); await page.eval('MigaDesign.api.setTheme("DARK")'); await setHarnessSelect('h-update-stage-error', 'INSTALL:UPD_INSTALL_INVALID'); await click('#update-main-button'); await click('[data-act="confirmUpdate"]'); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"'); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "FAILED"'); await shot('64-update-install-error-dark-360');
  await click('[data-act="updateRetryInstall"]'); await wait('MigaDesign.api.getState().update.stage === "NEEDS_PERMISSION"'); await click('[data-act="updateContinueInstall"]'); await wait('MigaDesign.api.getState().update.stage === "SUCCEEDED"'); await shot('65-update-install-retried-success-dark-360');
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await go('routes'); await sleep(200);
  let finId = await page.eval('MigaDesign.api.getState().settings.profiles[0].id'); await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await click('[data-act="switchRoutingMode"]'); await shot('66-routing-mode-switch-lists-dark-360-font130');
  await click('[data-act="applyChanges"]'); await wait('MigaDesign.api.getState().appliedSettings.library.mode === "LISTS"', 4000); await shot('67-routing-mode-lists-dark-360-font130');
  await click('[data-act="simpleBackToLists"]'); await shot('68-routing-mode-banner-dark-360-font130');
  await scenario('routing-lists-empty'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await go('routes'); await sleep(200);
  finId = await page.eval('MigaDesign.api.getState().settings.profiles[0].id'); await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await click('[data-act="switchRoutingMode"]'); await shot('69-routing-lists-empty-dark-360-font130');
  await scenario('routing-lists-conflict'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await go('routes'); await sleep(200);
  finId = await page.eval('MigaDesign.api.getState().settings.profiles[0].id'); await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await click('[data-act="switchRoutingMode"]'); await shot('70-routing-mode-conflict-dark-360-font130');
  await scenario('routing-unavailable'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180); await shot('74-routing-unavailable-list-dark-360-font130');
  finId = await page.eval('MigaDesign.api.getState().settings.profiles.find((p) => !p.hiddenFromRoutes).id'); await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await sleep(100); await shot('71-routing-unavailable-dark-360-font130');
  await click('[data-act="simpleBackToLists"]'); await sleep(100); await page.eval('MigaDesign.api.setTheme("LIGHT")'); await sleep(140); await shot('75-routing-unavailable-list-light-360-font130');
  await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await sleep(100); await shot('76-routing-unavailable-manual-light-360-font130');
  await scenario('routing-unavailable-one'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180); await shot('77-routing-unavailable-one-dark-360-font130');
  await scenario('routing-unavailable-empty'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180); await shot('78-routing-unavailable-empty-dark-360-font130');
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await go('servers'); await sleep(160); finId = await page.eval('MigaDesign.api.getState().settings.profiles.find((p) => p.name.startsWith("Финляндия") && !p.hiddenFromRoutes).id'); await click(`[data-act="toggleServerMenu"][data-id="${finId}"]`); await click(`[data-act="openDeleteProfile"][data-id="${finId}"]`); await click('[data-act="deleteProfileConfirm"]'); await sleep(160); await shot('79-routing-used-server-delete-blocked-dark-360-font130');
  await scenario('work'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await go('routes'); await sleep(160); finId = await page.eval('MigaDesign.api.getState().settings.profiles.find((p) => p.name.startsWith("Финляндия") && !p.hiddenFromRoutes).id'); await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await click('[data-act="switchRoutingMode"]'); await shot('80-ordinary-compiled-lists-dark-360-font130'); await click('[data-act="simpleBackToLists"]'); await click('[data-act="switchRulesMode"]'); await click('[data-act="listConfirmRun"]'); await shot('81-ordinary-restored-after-lists-dark-360-font130');
  await scenario('routing-lists-empty'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await go('routes'); await sleep(160); finId = await page.eval('MigaDesign.api.getState().settings.profiles.find((p) => p.name.startsWith("Финляндия") && !p.hiddenFromRoutes).id'); await click(`[data-act="editRoutingRow"][data-key="${finId}/${finId}"]`); await click('[data-act="switchRoutingMode"]'); await go('servers'); await sleep(160); await click(`[data-act="toggleServerMenu"][data-id="${finId}"]`); await click(`[data-act="openDeleteProfile"][data-id="${finId}"]`); await click('[data-act="deleteProfileConfirm"]'); await sleep(160); await shot('82-ordinary-inactive-server-delete-blocked-dark-360-font130');
  await scenario('routing-ip-domain-conflict'); await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")'); await sleep(180); await shot('72-routing-ip-domain-conflicts-dark-360-font130');
  await click('[data-act="showConflicts"]'); await shot('73-routing-conflict-dialog-dark-360-font130');
  // Transfer, saved file and generated invitation at the narrow phone width.
  await scenario('work');
  await page.eval('MigaDesign.api.setWidth(360); MigaDesign.api.setFontScale(1.3); MigaDesign.api.setTheme("DARK")');
  await go('transfer'); await click('[data-act="transferTab"][data-index="1"]');
  await click('[data-act="exportButton"]'); await shot('83-exchange-save-file-dark-360-font130');
  await click('[data-act="exportFileSave"]');
  await click('[data-act="transferTab"][data-index="0"]'); await click('[data-act="openFilePicker"][data-purpose="import"]');
  await shot('84-exchange-saved-file-dark-360-font130');
  await click('[data-act="closeModal"]');
  await go('servers');
  const shareId = await page.eval('MigaDesign.api.getState().settings.profiles.find(p => !p.hiddenFromRoutes && !p.requiresInvitation).id');
  await click(`[data-act="openServerDetails"][data-id="${shareId}"]`);
  await click(`[data-act="shareProfile"][data-id="${shareId}"]`);
  await shot('85-share-invitation-qr-dark-360-font130');
  await page.eval('MigaDesign.api.setWidth(412); MigaDesign.api.setFontScale(1); MigaDesign.api.setTheme("SYSTEM")');
  const errors = page.errors.splice(0); if (errors.length) { console.error('BROWSER ERRORS', errors); process.exitCode = 1; }
  console.log('Captured', fs.readdirSync(out).filter((f) => /^\d\d-.*\.png$/.test(f)).length, 'screens');
} finally { try { browser.page.ws.close(); } catch (_) {} try { browser.child.kill(); } catch (_) {} }
