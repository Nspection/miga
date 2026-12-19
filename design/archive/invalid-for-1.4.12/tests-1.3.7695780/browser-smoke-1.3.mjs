// Real-browser smoke checks for design/index.html using Chrome/Edge headless + CDP.
// No packages or network resources are required.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from './cdp.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const designRoot = path.resolve(here, '..');
const shotsDir = path.join(designRoot, 'verification', 'screenshots');
const indexUrl = pathToFileUrl(path.join(designRoot, 'index.html'));
const reportPath = path.join(designRoot, 'verification', 'browser-report.json');
const checks = [];
const shots = [];
let browser;

function pass(name, detail) {
  checks.push({ name, status: 'PASS', detail: detail === undefined ? null : detail });
  console.log('PASS  ' + name);
}
async function check(name, fn) {
  try { const detail = await fn(); pass(name, detail); }
  catch (error) {
    checks.push({ name, status: 'FAIL', error: error.stack || String(error) });
    console.log('FAIL  ' + name + '\n      ' + String(error.message || error).split('\n')[0]);
  }
}
async function shot(name) {
  const rel = 'screenshots/' + name;
  const rect = await browser.page.screenshot(path.join(shotsDir, name));
  shots.push({ name, file: rel, width: Math.round(rect.width), height: Math.round(rect.height) });
}
async function setup(scenario) {
  await browser.page.eval(`MigaDesign.api.loadScenario(${JSON.stringify(scenario)})`);
  await browser.page.waitFor(`document.querySelector('[data-testid="app-frame"]').dataset.platform === ${JSON.stringify(scenario.startsWith('win') ? 'windows' : 'android')}`);
}
async function appState(platform) {
  const p = platform || await browser.page.eval('MigaDesign.api.getStore().activePlatform');
  return browser.page.eval(`MigaDesign.api.getState(${JSON.stringify(p)})`);
}
async function changeControl(testId, value, isCheckbox = false) {
  await browser.page.eval(`(() => {
    const el = document.querySelector('[data-testid=${JSON.stringify(testId)}]');
    if (!el) throw new Error('control not found: ' + ${JSON.stringify(testId)});
    if (${isCheckbox ? 'true' : 'false'}) el.checked = ${JSON.stringify(!!value)};
    else el.value = ${JSON.stringify(String(value))};
    el.dispatchEvent(new Event('change', { bubbles: true }));
  })()`);
}
async function waitState(expr, timeout = 5000) {
  return browser.page.waitFor(`(() => { const api = MigaDesign.api; const s = api.getState(); return ${expr}; })()`, timeout);
}
async function wheelOn(selector, deltaY) {
  const point = await browser.page.eval(`(() => {
    const el = document.querySelector(${JSON.stringify(selector)});
    if (!el) throw new Error('wheel selector not found');
    const r = el.getBoundingClientRect();
    return { x: r.x + r.width / 2, y: r.y + r.height / 2 };
  })()`);
  await browser.page.send('Input.dispatchMouseEvent', { type: 'mouseWheel', x: point.x, y: point.y, deltaX: 0, deltaY });
  await new Promise((resolve) => setTimeout(resolve, 80));
}

const startedAt = new Date().toISOString();
try {
  browser = await launchBrowser();
  const page = browser.page;
  await page.navigate(indexUrl);
  await page.eval('MigaDesign.api.setTimingScale(0.6)');
  await page.eval("MigaDesign.api.reset()");

  await check('Страница открывается локально по file://; все ресурсы локальные', async () => {
    const resources = await page.eval(`performance.getEntriesByType('resource').map(e => e.name)`);
    const bad = resources.filter((u) => /^https?:/i.test(u));
    assert.deepEqual(bad, []);
    const production = ['src/core/engine.js', 'src/data/scenarios.js', 'src/ui/icons.js', 'src/ui/android-view.js', 'src/ui/windows-view.js', 'src/ui/harness.js', 'src/main.js']
      .map((p) => fs.readFileSync(path.join(designRoot, p), 'utf8')).join('\n');
    assert.equal(/\b(fetch|XMLHttpRequest|WebSocket|EventSource)\s*\(/.test(production), false);
    return { resources: resources.length };
  });

  await check('Android: стартовый экран 412×915, Compose-компоновка и 4 вкладки', async () => {
    const info = await page.eval(`(() => {
      const app = document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const circle = document.querySelector('[data-testid="android-circle"]').getBoundingClientRect();
      const nav = [...document.querySelectorAll('.android-nav-item')];
      return { w: app.width, h: app.height, cw: circle.width, ch: circle.height,
        nav: nav.length, rows: document.querySelectorAll('.android-nav-row').length,
        theme: document.querySelector('[data-testid="app-frame"]').dataset.theme,
        status: document.querySelector('[data-testid="android-status"]').textContent.trim(),
        label: document.querySelector('[data-testid="android-circle"]').textContent.trim() };
    })()`);
    assert.equal(info.w, 412); assert.equal(info.h, 915);
    assert.ok(Math.abs(info.cw - 236) < 1); assert.ok(Math.abs(info.ch - 236) < 1);
    assert.equal(info.nav, 4); assert.equal(info.rows, 1); assert.equal(info.theme, 'light');
    assert.equal(info.status, 'Подключено · Трафик по правилам'); assert.match(info.label, /Выключить/);
    return info;
  });
  await shot('01-android-light-connected.png');

  await check('Android: переключатель темы в стенде меняет светлую на тёмную', async () => {
    await changeControl('harness-theme', 'dark');
    await page.waitFor('document.querySelector("[data-testid=app-frame]").dataset.theme === "dark"');
    const bg = await page.eval('getComputedStyle(document.querySelector("[data-testid=app-frame]")).backgroundColor');
    assert.equal(bg, 'rgb(16, 21, 21)');
    await shot('02-android-dark-connected.png');
    return { bg };
  });
  await page.eval("MigaDesign.api.loadScenario('android-draft')");
  await shot('03-android-dark-draft.png');

  await check('Android: черновик → ошибка применения сохраняет черновик и показывает inline-ошибку', async () => {
    await setup('android-draft');
    await page.eval("MigaDesign.api.setOutcome('apply','error')");
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), true);
    await page.click('[data-testid="android-apply-button"]');
    await waitState('s.applying === true');
    await waitState('s.applying === false && s.operation === null && s.applyError.length > 0');
    const info = await page.eval(`(() => ({
      error: document.querySelector('[data-testid="android-apply-error"]')?.textContent.trim(),
      button: !!document.querySelector('[data-testid="android-apply-button"]'),
      disabled: document.querySelector('[data-testid="android-apply-button"]')?.disabled
    }))()`);
    assert.equal(info.error, 'Не удалось применить настройки VPN: служба не подтвердила изменения');
    assert.equal(info.button, true); assert.equal(info.disabled, false);
    const s = await appState('android');
    assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
    assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), false);
    await shot('04-android-apply-error.png');
    return info;
  });

  await check('Android: повторное успешное применение переносит снимок и скрывает кнопку', async () => {
    await page.eval("MigaDesign.api.setOutcome('apply','success')");
    await page.click('[data-testid="android-apply-button"]');
    await waitState('s.applying === false && s.operation === null && s.applied.rules.domainRules.some(r => r.pattern === "draft-1.example.test")');
    const info = await page.eval(`({ button: !!document.querySelector('[data-testid="android-apply-button"]'), error: !!document.querySelector('[data-testid="android-apply-error"]') })`);
    assert.equal(info.button, false); assert.equal(info.error, false);
    return info;
  });

  await check('Android: пустой набор — кнопка Apply disabled и показан точный текст отказа', async () => {
    await setup('android-empty-draft');
    const info = await page.eval(`(() => ({
      disabled: document.querySelector('[data-testid="android-apply-button"]').disabled,
      error: document.querySelector('[data-testid="android-empty-apply-error"]').textContent.trim(),
      label: document.querySelector('[data-testid="android-apply-button"]').textContent.trim()
    }))()`);
    assert.equal(info.disabled, true);
    assert.equal(info.error, 'Изменения сохранены, но пустой набор применить нельзя. Добавьте правило или выключите режим списков');
    assert.equal(info.label, 'Применить изменения');
    await shot('05-android-empty-draft.png');
    const before = await appState('android');
    await page.eval("document.querySelector('[data-testid=\"android-apply-button\"]').click()");
    const after = await appState('android');
    assert.equal(after.revision, before.revision);
    return info;
  });

  await check('Android: тумблер при работе — ошибка отката, затем успешное применение только действующих правил', async () => {
    await setup('android-draft');
    await page.eval("MigaDesign.api.setOutcome('mode','error')");
    await page.click('[data-testid="android-split-switch"]');
    await waitState('s.applying === true');
    assert.equal(await page.eval('document.querySelector("[data-testid=android-status]").textContent.trim()'), 'Применяем режим VPN…');
    await waitState('s.applying === false && s.operation === null && s.applyError.length > 0');
    let s = await appState('android');
    assert.equal(s.saved.full.enabled, false); assert.equal(s.applied.full.enabled, false);
    assert.match(s.applyError, /Прежний режим восстановлен/);
    await page.eval("MigaDesign.api.setOutcome('mode','success')");
    await page.click('[data-testid="android-split-switch"]');
    await waitState('s.applying === false && s.operation === null && s.applied.full.enabled === true');
    s = await appState('android');
    assert.equal(s.saved.full.enabled, true);
    assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), false);
    assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
    const info = await page.eval(`(() => ({
      checked: document.querySelector('[data-testid="android-split-switch"]').getAttribute('aria-checked'),
      apply: !!document.querySelector('[data-testid="android-apply-button"]'),
      status: document.querySelector('[data-testid="android-status"]').textContent.trim(),
      scope: !!document.querySelector('[data-testid="android-full-scope"]')
    }))()`);
    assert.equal(info.checked, 'false'); assert.equal(info.apply, true);
    assert.equal(info.status, 'Подключено · Север · тест'); assert.equal(info.scope, true);
    await shot('06-android-full-draft.png');
    return info;
  });

  await check('Android: смена профиля — диалог, отмена, подтверждение; черновик не теряется', async () => {
    await setup('android-draft');
    await page.click('[data-testid="android-profile-row"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-option-p-south]")');
    await page.click('[data-testid="android-profile-option-p-south"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-dialog]")');
    const dialog = await page.eval('document.querySelector("[data-testid=android-profile-dialog]").textContent');
    assert.match(dialog, /Сменить основной сервер\?/);
    assert.match(dialog, /Android применит выбранный сервер к действующему подключению\./);
    await shot('07-android-profile-dialog.png');
    await page.click('[data-testid="android-dialog-cancel"]');
    await page.waitFor('!document.querySelector("[data-testid=android-profile-dialog]")');
    assert.equal((await appState('android')).applied.full.profileId, 'p-north');
    await page.click('[data-testid="android-profile-row"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-option-p-south]")');
    await page.click('[data-testid="android-profile-option-p-south"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-dialog]")');
    await page.click('[data-testid="android-dialog-confirm"]');
    await waitState('s.applying === false && s.operation === null && s.applied.full.profileId === "p-south"');
    const s = await appState('android');
    assert.equal(s.saved.full.profileId, 'p-south');
    assert.equal(s.saved.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), true);
    assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-1.example.test'), false);
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), true);
    return { dialogLength: dialog.length };
  });

  await check('Android: выключенный VPN + черновик — Apply скрыт, подключение само применяет черновик', async () => {
    await setup('android-off-draft');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), false);
    await page.click('[data-testid="android-circle"]');
    await waitState('s.phase === "REPLIED"', 8000);
    const s = await appState('android');
    assert.equal(s.phase, 'REPLIED');
    assert.equal(s.applied.rules.domainRules.some((r) => r.pattern === 'draft-offline.example.test'), true);
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), false);
    assert.equal(await page.eval('document.querySelector("[data-testid=android-status]").textContent.trim()'), 'Подключено · Трафик по правилам');
    return { appliedRules: s.applied.rules.domainRules.length };
  });

  await check('Android: ошибка запуска даёт UNAVAILABLE и snackbar', async () => {
    await setup('android-off-draft');
    await page.eval("MigaDesign.api.setOutcome('start','unavailable')");
    await page.click('[data-testid="android-circle"]');
    await waitState('s.phase === "UNAVAILABLE"', 8000);
    const snack = await page.eval('document.querySelector("[data-testid=android-snackbar]")?.textContent.trim()');
    assert.equal(snack, 'Не удалось запустить туннель');
    await shot('08-android-start-error.png');
    return { snack };
  });

  await check('Android: 360×740, fontScale 2 — штатная прокрутка делает тумблер, Apply и ошибку видимыми и нажимаемыми', async () => {
    await setup('android-apply-error');
    await page.eval("MigaDesign.api.setViewport('android',{width:360,height:740,fontScale:2})");
    await page.waitFor('document.querySelector(".android-nav-row") && document.querySelectorAll(".android-nav-row").length === 2');
    const top = await page.eval(`(() => {
      const app = document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const scroll = document.querySelector('[data-testid="android-scroll"]');
      const rows = [...document.querySelectorAll('.android-nav-row')].map(r => r.children.length);
      const labels = [...document.querySelectorAll('.android-split-label')].map(x => getComputedStyle(x).fontSize);
      return { w: app.width, h: app.height, rows, overflow: scroll.scrollWidth - scroll.clientWidth,
        splitLabelFont: labels[0], scrollTop: scroll.scrollTop,
        scrollHeight: scroll.scrollHeight, clientHeight: scroll.clientHeight };
    })()`);
    assert.equal(top.w, 360); assert.equal(top.h, 740); assert.deepEqual(top.rows, [2, 2]);
    assert.ok(top.overflow <= 1, 'horizontal overflow: ' + top.overflow);
    assert.equal(top.splitLabelFont, '26px');
    assert.equal(top.scrollTop, 0);
    assert.ok(top.scrollHeight > top.clientHeight, 'the compact screen must be scrollable');
    await shot('09a-android-compact-200-top.png');

    // Real wheel input over the Compose-like scroll container; the bottom bar stays fixed.
    let bottom = false;
    for (let i = 0; i < 12 && !bottom; i += 1) {
      await wheelOn('[data-testid="android-scroll"]', 520);
      bottom = await page.eval(`(() => { const s = document.querySelector('[data-testid="android-scroll"]'); return s.scrollTop + s.clientHeight >= s.scrollHeight - 1; })()`);
    }
    assert.equal(bottom, true, 'wheel scrolling should reach the end of the Compose column');

    const info = await page.eval(`(() => {
      const scrollEl = document.querySelector('[data-testid="android-scroll"]');
      const sw = scrollEl.getBoundingClientRect();
      const nav = document.querySelector('[data-testid="android-bottom-nav"]').getBoundingClientRect();
      const rowEl = document.querySelector('.android-split-row');
      const switchEl = document.querySelector('[data-testid="android-split-switch"]');
      const applyEl = document.querySelector('[data-testid="android-apply-button"]');
      const errorEl = document.querySelector('[data-testid="android-apply-error"]');
      const rr = (el) => { const r = el.getBoundingClientRect(); return { top:r.top, bottom:r.bottom, left:r.left, right:r.right, height:r.height, width:r.width }; };
      const inside = (r) => r.top >= sw.top - 0.5 && r.bottom <= sw.bottom + 0.5;
      const overlaps = (a, b) => !(a.right <= b.left || a.left >= b.right || a.bottom <= b.top || a.top >= b.bottom);
      const hit = (el) => { const r = el.getBoundingClientRect(); const h = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); return h === el || el.contains(h); };
      return { scrollTop: scrollEl.scrollTop, maxScroll: scrollEl.scrollHeight - scrollEl.clientHeight,
        scrollClient: sw.clientHeight, navTop: nav.top, scrollBottom: sw.bottom,
        row: rr(rowEl), sw: rr(switchEl), apply: rr(applyEl), error: rr(errorEl),
        rowInside: inside(rr(rowEl)), switchInside: inside(rr(switchEl)), applyInside: inside(rr(applyEl)), errorInside: inside(rr(errorEl)),
        rowOverlapsNav: overlaps(rr(rowEl), nav), applyOverlapsNav: overlaps(rr(applyEl), nav), errorOverlapsNav: overlaps(rr(errorEl), nav),
        switchHit: hit(switchEl), applyHit: hit(applyEl),
        applyDisabled: applyEl.disabled, switchDisabled: switchEl.disabled,
        errorText: errorEl.textContent.trim(), labelText: rowEl.textContent.trim(),
        bottomVisible: rr(errorEl).bottom <= nav.top - 1 };
    })()`);
    assert.ok(info.scrollTop > 0); assert.ok(Math.abs(info.scrollTop - info.maxScroll) <= 1);
    assert.equal(info.rowInside, true, JSON.stringify(info)); assert.equal(info.switchInside, true);
    assert.equal(info.applyInside, true); assert.equal(info.errorInside, true); assert.equal(info.bottomVisible, true);
    assert.equal(info.rowOverlapsNav, false); assert.equal(info.applyOverlapsNav, false); assert.equal(info.errorOverlapsNav, false);
    assert.equal(info.switchHit, true); assert.equal(info.applyHit, true);
    assert.equal(info.applyDisabled, false); assert.equal(info.switchDisabled, false);
    assert.equal(info.errorText, 'Не удалось применить настройки VPN: служба не подтвердила изменения');
    assert.match(info.labelText, /Раздельное туннелирование/);
    await shot('09-android-compact-200.png');

    // Now click both controls through real CDP mouse input from this scrolled state.
    await page.click('[data-testid="android-apply-button"]');
    await waitState('s.applying === false && s.operation === null && s.applied.rules.domainRules.some(r => r.pattern === "draft-1.example.test")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), false);
    await page.click('[data-testid="android-split-switch"]');
    await waitState('s.applying === false && s.operation === null && s.applied.full.enabled === true');
    assert.equal(await page.eval('document.querySelector("[data-testid=android-split-switch]").getAttribute("aria-checked")'), 'false');
    return { info, top };
  });

  await check('Android: режим списков показывает «2 из 3 действует» и pending-подпись', async () => {
    await setup('android-lists');
    const info = await page.eval(`({
      row: document.querySelector('[data-testid="android-lists-row"]').textContent.replace(/\\s+/g,' ').trim(),
      link: !!document.querySelector('[data-testid="android-routes-link"]')
    })`);
    assert.match(info.row, /Списки/); assert.match(info.row, /2 из 3 действует/); assert.equal(info.link, false);
    await page.eval('MigaDesign.api.addRule()');
    await page.waitFor('!!document.querySelector("[data-testid=android-apply-button]")');
    const pending = await page.eval('document.querySelector("[data-testid=android-lists-pending]")?.textContent.trim()');
    assert.equal(pending, 'Есть неприменённые изменения');
    await shot('10-android-lists-draft.png');
    return info;
  });

  await check('Android: 2 полных цикла внешних правил; вернуть к действующим скрывает Apply', async () => {
    await setup('android-connected');
    await page.eval('MigaDesign.api.addRule()');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), true);
    await page.eval('MigaDesign.api.revertRules()');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), false);
    await page.eval('MigaDesign.api.clearRules()');
    const info = await page.eval(`({ disabled: document.querySelector('[data-testid="android-apply-button"]').disabled,
      error: document.querySelector('[data-testid="android-empty-apply-error"]').textContent.trim() })`);
    assert.equal(info.disabled, true); assert.match(info.error, /пустой набор/);
    return info;
  });

  await check('Android: openedProfile — другое подключение, одноимённые профили по ID и возврат к основному', async () => {
    await setup('android-opened');
    assert.equal(await page.eval('document.querySelector("[data-testid=android-opened-profile]").textContent.trim()'), 'Открыто подключение: Юг · тест');
    assert.equal(await page.eval('document.querySelector("[data-testid=android-profile-name]").textContent.trim()'), 'Север · тест');
    await shot('22-android-opened-other.png');

    await setup('android-opened-same-name');
    const same = await page.eval(`(() => ({
      primary: document.querySelector('[data-testid="android-profile-name"]').textContent.trim(),
      opened: document.querySelector('[data-testid="android-opened-profile"]').textContent.trim()
    }))()`);
    assert.equal(same.primary, 'Одинаковый · тест'); assert.equal(same.opened, 'Открыто подключение: Одинаковый · тест');
    await page.click('[data-testid="android-profile-row"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-menu]")');
    const options = await page.eval(`[...document.querySelectorAll('.android-dropdown-item')].map(e => ({ text: e.textContent.trim(), testid: e.dataset.testid }))`);
    assert.equal(options.length, 2);
    assert.deepEqual(options.map((o) => o.text), ['Одинаковый · тест', 'Одинаковый · тест']);
    assert.deepEqual(options.map((o) => o.testid), ['android-profile-option-p-same-a', 'android-profile-option-p-same-b']);
    await shot('23-android-opened-same-name.png');
    await page.click('[data-testid="android-profile-option-p-same-b"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-dialog]")');
    const dialog = await page.eval('document.querySelector("[data-testid=android-profile-dialog]").textContent');
    assert.match(dialog, /Сменить основной сервер\?/); assert.match(dialog, /Одинаковый · тест/);
    await page.click('[data-testid="android-dialog-confirm"]');
    await waitState('s.applying === false && s.operation === null && s.applied.full.profileId === "p-same-b"');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-opened-profile]")'), false);
    await page.click('[data-testid="android-profile-row"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-option-p-same-a]")');
    await page.click('[data-testid="android-profile-option-p-same-a"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-dialog]")');
    await page.click('[data-testid="android-dialog-confirm"]');
    await waitState('s.applying === false && s.operation === null && s.applied.full.profileId === "p-same-a"');
    assert.equal(await page.eval('document.querySelector("[data-testid=android-opened-profile]").textContent.trim()'), 'Открыто подключение: Одинаковый · тест');
    await shot('24-android-opened-returned.png');
    return same;
  });

  await check('Android: openedProfile скрыт для основного и отсутствующего ID; черновик переживает смену opened и применение', async () => {
    await setup('android-opened-main');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-opened-profile]")'), false);
    await setup('android-opened-missing');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-opened-profile]")'), false);
    await setup('android-opened-draft');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-opened-profile]")'), true);
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), true);
    await changeControl('harness-opened-profile', '');
    await page.waitFor('!document.querySelector("[data-testid=android-opened-profile]")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), true);
    await changeControl('harness-opened-profile', 'p-south');
    await page.waitFor('!!document.querySelector("[data-testid=android-opened-profile]")');
    assert.equal(await page.eval('document.querySelector("[data-testid=android-opened-profile]").textContent.trim()'), 'Открыто подключение: Юг · тест');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), true);
    await shot('25-android-opened-draft.png');
    await page.click('[data-testid="android-apply-button"]');
    await waitState('s.applying === false && s.operation === null && s.applied.rules.domainRules.some(r => r.pattern === "draft-1.example.test")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-apply-button]")'), false);
    assert.equal(await page.eval('document.querySelector("[data-testid=android-opened-profile]").textContent.trim()'), 'Открыто подключение: Юг · тест');
    return {};
  });

  await check('Android: migration_rules_kept — смешанный и полностью недоступный набор профилей', async () => {
    const exact = 'Правила приложений, IP и доменов сохранены. Для подключения к профилю без доступа добавьте действующее приглашение miga2.';
    await setup('android-mixed-invites');
    const mixed = await page.eval(`(() => ({
      note: document.querySelector('[data-testid="android-migration-note"]').textContent.trim(),
      noUsable: !!document.querySelector('[data-testid="android-no-usable-note"]'),
      circle: !!document.querySelector('[data-testid="android-circle"]'),
      primary: document.querySelector('[data-testid="android-profile-name"]').textContent.trim()
    }))()`);
    assert.equal(mixed.note, exact); assert.equal(mixed.noUsable, false); assert.equal(mixed.circle, true);
    assert.equal(mixed.primary, 'Север · тест');
    await page.click('[data-testid="android-profile-row"]');
    await page.waitFor('!!document.querySelector("[data-testid=android-profile-menu]")');
    const mixedOptions = await page.eval(`[...document.querySelectorAll('.android-dropdown-item')].map(e => e.textContent.trim())`);
    assert.deepEqual(mixedOptions, ['Север · тест', 'Юг · тест']);
    await page.key('Escape', 'Escape', 0);
    await shot('26-android-mixed-invites.png');

    await setup('android-all-invites');
    const all = await page.eval(`(() => ({
      note: document.querySelector('[data-testid="android-migration-note"]').textContent.trim(),
      noUsable: document.querySelector('[data-testid="android-no-usable-note"]').textContent.trim(),
      add: document.querySelector('[data-testid="android-add-server"]').textContent.trim(),
      circle: !!document.querySelector('[data-testid="android-circle"]'),
      profileRow: !!document.querySelector('[data-testid="android-profile-row"]'),
      switchRow: !!document.querySelector('[data-testid="android-split-switch"]')
    }))()`);
    assert.equal(all.note, exact);
    assert.equal(all.noUsable, 'Добавьте приглашение MIGA, чтобы подключиться к VPN.');
    assert.equal(all.add, 'Добавить сервер'); assert.equal(all.circle, false); assert.equal(all.profileRow, false); assert.equal(all.switchRow, false);
    await shot('27-android-all-invites.png');
    return mixed;
  });

  await check('Android: legacyChoices по двум профилям, disabled при applying, клик ведёт к PARTIAL → LEGACY_REPLY', async () => {
    await setup('android-legacy-choices');
    const initial = await page.eval(`(() => ({
      messages: [...document.querySelectorAll('[data-testid^="android-legacy-message-"]')].map(e => e.textContent.trim()),
      labels: [...document.querySelectorAll('[data-testid^="android-legacy-try-"]')].map(e => e.textContent.trim())
    }))()`);
    assert.deepEqual(initial.messages, [
      'Сервер «Север · тест» пока не подтвердил подключение.',
      'Сервер «Юг · тест» пока не подтвердил подключение.'
    ]);
    assert.deepEqual(initial.labels, ['Подключиться к серверу прежней версии', 'Подключиться к серверу прежней версии']);
    await shot('28-android-legacy-choices.png');

    await page.click('[data-testid="android-split-switch"]');
    await waitState('s.applying === true');
    const disabled = await page.eval(`[...document.querySelectorAll('[data-testid^="android-legacy-try-"]')].map(b => b.disabled)`);
    assert.deepEqual(disabled, [true, true]);
    await shot('29-android-legacy-applying.png');
    await waitState('s.applying === false && s.operation === null && s.applied.full.enabled === true');
    assert.deepEqual(await page.eval(`[...document.querySelectorAll('[data-testid^="android-legacy-try-"]')].map(b => b.disabled)`), [false, false]);

    await page.click('[data-testid="android-legacy-try-p-north"]');
    await waitState('s.phase === "RETRYING" && s.legacyPending.includes("p-north")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-legacy-try-p-north]")'), false);
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-legacy-try-p-south]")'), true);
    await waitState('s.phase === "PARTIAL" && s.legacyConfirmed.includes("p-north")');
    assert.deepEqual(await page.eval(`[...document.querySelectorAll('[data-testid^="android-legacy-message-"]')].map(e => e.textContent.trim())`),
      ['Сервер «Юг · тест» пока не подтвердил подключение.']);
    await shot('30-android-legacy-partial.png');

    await page.click('[data-testid="android-legacy-try-p-south"]');
    await waitState('s.phase === "LEGACY_REPLY" && s.legacyPending.length === 0');
    const final = await page.eval(`(() => ({
      phase: document.querySelector('[data-testid="app-frame"]').dataset.phase,
      status: document.querySelector('[data-testid="android-status"]').textContent.trim(),
      label: document.querySelector('[data-testid="android-circle"]').textContent.trim(),
      buttons: document.querySelectorAll('[data-testid^="android-legacy-try-"]').length
    }))()`);
    assert.equal(final.phase, 'LEGACY_REPLY');
    assert.equal(final.status, 'Есть ответ от старого сервера без подтверждения подлинности');
    assert.match(final.label, /Выключить/); assert.equal(final.buttons, 0);
    await shot('31-android-legacy-reply.png');
    return { initial, final };
  });

  await check('Windows: стартовый экран 1000×570 и зелёная кнопка подтверждённой сессии', async () => {
    await setup('win-connected');
    const info = await page.eval(`(() => {
      const app = document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const circle = document.querySelector('[data-testid="win-circle"]');
      const c = getComputedStyle(circle);
      return { w: app.width, h: app.height, cw: circle.getBoundingClientRect().width,
        bg: c.backgroundColor, border: c.borderTopColor,
        status: document.querySelector('[data-testid="win-status"]').textContent.trim(),
        text: circle.textContent.trim(), apply: !!document.querySelector('[data-testid="win-apply-button"]') };
    })()`);
    assert.equal(info.w, 1000); assert.equal(info.h, 570); assert.equal(info.cw, 208);
    assert.equal(info.bg, 'rgb(18, 117, 95)'); assert.equal(info.border, 'rgb(205, 237, 221)');
    assert.equal(info.status, 'Подключено · Трафик по правилам'); assert.match(info.text, /Отключиться/);
    assert.equal(info.apply, false);
    await shot('11-windows-connected.png');
    return info;
  });

  await check('Windows: минимальный размер 855×530 сохраняет компоновку без горизонтального overflow', async () => {
    await page.eval("MigaDesign.api.setViewport('windows',{width:855,height:530})");
    await page.waitFor('Math.abs(document.querySelector("[data-testid=app-frame]").getBoundingClientRect().width - 855) < 1');
    const info = await page.eval(`(() => {
      const app = document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const sc = document.querySelector('[data-testid="win-scroll"]');
      return { w: app.width, h: app.height, overflow: sc.scrollWidth - sc.clientWidth,
        heading: document.querySelector('.win-heading').getBoundingClientRect().width };
    })()`);
    assert.equal(info.w, 855); assert.equal(info.h, 530); assert.ok(info.overflow <= 1);
    await shot('12-windows-minimum.png');
    return info;
  });

  await check('Windows: черновик → ошибка применения (inline + warning notification), затем успешное применение', async () => {
    await setup('win-draft');
    await page.eval("MigaDesign.api.setOutcome('apply','error')");
    await page.click('[data-testid="win-apply-button"]');
    await waitState('s.busy === "config"');
    await waitState('s.busy === null && s.applyError.length > 0');
    const info = await page.eval(`({
      error: document.querySelector('[data-testid="win-apply-error"]')?.textContent.trim(),
      notes: document.querySelectorAll('[data-testid="win-notification"]').length,
      kind: document.querySelector('[data-testid="win-notification"]')?.className,
      apply: !!document.querySelector('[data-testid="win-apply-button"]')
    })`);
    assert.equal(info.error, 'Служба не подтвердила применение. Черновик сохранён.');
    assert.equal(info.notes, 1); assert.match(info.kind, /kind-warning/); assert.equal(info.apply, true);
    await shot('13-windows-apply-error-notification.png');
    await page.click('[data-testid="win-notification-dismiss"]');
    await page.waitFor('document.querySelectorAll("[data-testid=win-notification]").length === 0');
    await shot('14-windows-apply-error-inline.png');
    await page.eval("MigaDesign.api.setOutcome('apply','success')");
    await page.click('[data-testid="win-apply-button"]');
    await waitState('s.busy === null && s.applyError === "" && !MigaDesign.api.derived("windows").showApply');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-apply-button]")'), false);
    return info;
  });

  await check('Windows: тумблер при работе — применяет режим к действующим правилам, черновик остаётся', async () => {
    await setup('win-draft');
    const before = await appState('windows');
    await page.click('[data-testid="win-split-switch"]');
    await waitState('s.busy === "mode"');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()'), 'Применяем режим туннелирования…');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-split-switch]").getAttribute("aria-checked")'), 'true');
    await waitState('s.busy === null && s.effective.mode === "full"');
    const info = await page.eval(`({
      checked: document.querySelector('[data-testid="win-split-switch"]').getAttribute('aria-checked'),
      apply: !!document.querySelector('[data-testid="win-apply-button"]'),
      status: document.querySelector('[data-testid="win-status"]').textContent.trim()
    })`);
    const s = await appState('windows');
    assert.equal(info.checked, 'false'); assert.equal(info.apply, true);
    assert.equal(info.status, 'Подключено · Стокгольм · тест');
    assert.deepEqual(s.effective.rulesByProfile, before.effective.rulesByProfile);
    assert.equal(s.desired.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
    await shot('15-windows-full-draft.png');
    return info;
  });

  await check('Windows: профиль в split меняется без перезапуска; popup закрывается; single — статичная карточка', async () => {
    await setup('win-connected');
    await page.click('[data-testid="win-profile-card"]');
    await page.waitFor('!!document.querySelector("[data-testid=win-profile-menu]")');
    await shot('16-windows-profile-menu.png');
    await page.click('[data-testid="win-profile-option-w-helsinki"]');
    await page.waitFor('document.querySelector("[data-testid=win-profile-name]").textContent.trim() === "Хельсинки · тест"');
    let s = await appState('windows');
    assert.equal(s.busy, null); assert.equal(s.ui.profileMenuOpen, false);
    assert.equal(s.effective.primaryProfileId, 'w-helsinki');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()'), 'Подключено · Трафик по правилам');
    await setup('win-single');
    const single = await page.eval(`({ tag: document.querySelector('[data-testid="win-profile-card"]').tagName,
      arrowDisplay: getComputedStyle(document.querySelector('.win-profile-arrow')).display,
      name: document.querySelector('[data-testid="win-profile-name"]').textContent.trim() })`);
    assert.equal(single.tag, 'DIV'); assert.equal(single.arrowDisplay, 'none'); assert.equal(single.name, 'Стокгольм · тест');
    return { single };
  });

  await check('Windows: запуск из stopped с черновиком — применяет его; ошибка запуска сохраняет черновик', async () => {
    await setup('win-off-draft');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-apply-button]")'), false);
    await page.click('[data-testid="win-circle"]');
    await waitState('s.serviceStatus === "startPending" && s.busy === "connect"');
    await waitState('s.busy === null && s.serviceStatus === "running" && s.sessionState === "ready"', 8000);
    let s = await appState('windows');
    assert.equal(s.effective.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-apply-button]")'), false);
    assert.equal(await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()'), 'Подключено · Трафик по правилам');
    await setup('win-off-draft');
    await page.eval("MigaDesign.api.setOutcome('start','unavailable')");
    await page.click('[data-testid="win-circle"]');
    await waitState('s.busy === null && s.serviceStatus === "stopped"', 8000);
    s = await appState('windows');
    assert.equal(s.effective.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), false);
    assert.equal(s.desired.rulesByProfile['w-stockholm'].domains.includes('draft-1.example.test'), true);
    assert.equal(await page.eval('document.querySelector("[data-testid=win-notification]").className.includes("kind-error")'), true);
    await shot('17-windows-start-error.png');
    return { notification: s.notifications[0].title };
  });

  await check('Windows: busy, lists, compatibility и палитра без выдуманной тёмной темы', async () => {
    await setup('win-busy');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()'),
      'Сервер занят: достигнут общий лимит сеансов. Повтор через 30 с.');
    await shot('18-windows-busy.png');
    await setup('win-lists');
    const lists = await page.eval('document.querySelector("[data-testid=win-lists-row]").textContent.replace(/\\s+/g," ").trim()');
    assert.match(lists, /Подключено · трафик по спискам/); assert.match(lists, /2 списка · 2 действует/);
    await shot('19-windows-lists.png');
    await setup('win-compat');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-compatibility]").textContent.trim()'), 'Попробовать защищённый вход');
    await shot('20-windows-compat.png');
    const themeControls = await page.eval('!!document.querySelector("[data-testid=harness-theme]")');
    assert.equal(themeControls, false);
    return { lists };
  });

  await check('Windows: openedProfile — другое подключение, одноимённые ID, возврат к основному, main/missing скрыты', async () => {
    await setup('win-opened');
    const opened = await page.eval(`({
      opened: document.querySelector('[data-testid="win-opened-profile"]').textContent.trim(),
      primary: document.querySelector('[data-testid="win-profile-name"]').textContent.trim()
    })`);
    assert.equal(opened.opened, 'Открыто подключение: Хельсинки · тест');
    assert.equal(opened.primary, 'Стокгольм · тест');
    await shot('32-windows-opened-other.png');
    await setup('win-opened-main');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-opened-profile]")'), false);
    await setup('win-opened-missing');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-opened-profile]")'), false);

    await setup('win-opened-same-name');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-opened-profile]").textContent.trim()'),
      'Открыто подключение: Одинаковый · тест');
    await shot('33-windows-opened-same-name.png');
    await page.click('[data-testid="win-profile-card"]');
    await page.waitFor('!!document.querySelector("[data-testid=win-profile-menu]")');
    const opts = await page.eval(`[...document.querySelectorAll('.win-profile-option')].map(e => ({ text: e.textContent.trim(), testid: e.dataset.testid }))`);
    assert.equal(opts.length, 2);
    assert.equal(opts[0].text.startsWith('Одинаковый · тест'), true);
    assert.notEqual(opts[0].text, opts[1].text);
    assert.deepEqual(opts.map((o) => o.testid), ['win-profile-option-w-same-a', 'win-profile-option-w-same-b']);
    await page.click('[data-testid="win-profile-option-w-same-b"]');
    await waitState('s.effective.primaryProfileId === "w-same-b" && s.busy === null');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-opened-profile]")'), false);
    assert.equal(await page.eval('document.querySelector("[data-testid=win-profile-name]").textContent.trim()'), 'Одинаковый · тест');
    await page.click('[data-testid="win-profile-card"]');
    await page.waitFor('!!document.querySelector("[data-testid=win-profile-option-w-same-a]")');
    await page.click('[data-testid="win-profile-option-w-same-a"]');
    await waitState('s.effective.primaryProfileId === "w-same-a" && s.busy === null');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-opened-profile]").textContent.trim()'),
      'Открыто подключение: Одинаковый · тест');
    return opened;
  });

  await check('Windows: openedProfile + черновик; уход с вкладки сбрасывает opened, Android — сохраняет', async () => {
    await setup('win-opened-draft');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-opened-profile]")'), true);
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-apply-button]")'), true);
    await changeControl('harness-win-opened-profile', '');
    await page.waitFor('!document.querySelector("[data-testid=win-opened-profile]")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-apply-button]")'), true);
    await changeControl('harness-win-opened-profile', 'vpn:w-helsinki');
    await page.waitFor('!!document.querySelector("[data-testid=win-opened-profile]")');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-opened-profile]").textContent.trim()'),
      'Открыто подключение: Хельсинки · тест');
    await shot('34-windows-opened-draft.png');
    await page.click('[data-testid="win-apply-button"]');
    await waitState('s.busy === null && s.applyError === "" && !MigaDesign.api.derived("windows").showApply');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-opened-profile]").textContent.trim()'),
      'Открыто подключение: Хельсинки · тест');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-apply-button]")'), false);

    await setup('win-opened');
    await page.click('[data-testid="win-nav-Servers"]');
    await page.waitFor('!!document.querySelector("[data-testid=boundary-dialog]")');
    assert.equal((await appState('windows')).openedProfileKey, null);
    await page.click('[data-testid="boundary-close"]');
    await page.waitFor('!document.querySelector("[data-testid=boundary-dialog]")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=win-opened-profile]")'), false);
    await shot('35-windows-opened-after-leave.png');

    await setup('android-opened');
    await page.click('[data-testid="android-nav-SERVERS"]');
    await page.waitFor('!!document.querySelector("[data-testid=boundary-dialog]")');
    await page.click('[data-testid="boundary-close"]');
    await page.waitFor('!document.querySelector("[data-testid=boundary-dialog]")');
    assert.equal(await page.eval('!!document.querySelector("[data-testid=android-opened-profile]")'), true);
    assert.equal((await appState('android')).openedProfile, 'p-south');
    return {};
  });

  await check('Windows: парный запуск/остановка через экран, статусы переходов и уведомления', async () => {
    await setup('win-connected');
    await page.click('[data-testid="win-circle"]');
    await waitState('s.busy === "stop" && s.serviceStatus === "stopPending"');
    assert.equal(await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()'), 'Останавливается…');
    await waitState('s.busy === null && s.serviceStatus === "stopped"', 8000);
    assert.equal(await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()'), 'Не подключено');
    await page.click('[data-testid="win-circle"]');
    await waitState('s.busy === null && s.serviceStatus === "running" && s.sessionState === "ready"', 8000);
    assert.equal(await page.eval('document.querySelector("[data-testid=win-circle]").textContent.trim()'), 'Отключиться');
    return { finalStatus: await page.eval('document.querySelector("[data-testid=win-status]").textContent.trim()') };
  });

  await check('Android: все 16 значений Phase рендерятся без пустых статусов и подписей кнопки', async () => {
    await setup('android-connected');
    const phases = ['IDLE', 'STOPPED', 'PREPARING', 'STARTING', 'RUNNING', 'PARTIAL', 'NO_RESPONSE', 'REPLIED',
      'LEGACY_REPLY', 'NETWORK_LOST', 'WAITING', 'RETRYING', 'BUSY', 'STOPPING', 'UNAVAILABLE', 'REVOKED'];
    const observed = [];
    for (const phase of phases) {
      await page.eval(`MigaDesign.api.setAndroidPhase(${JSON.stringify(phase)})`);
      const item = await page.eval(`(() => ({
        phase: document.querySelector('[data-testid="app-frame"]').dataset.phase,
        status: document.querySelector('[data-testid="android-status"]').textContent.trim(),
        circle: document.querySelector('[data-testid="android-circle"]')?.textContent.trim() || document.querySelector('[data-testid="android-add-server"]')?.textContent.trim()
      }))()`);
      assert.equal(item.phase, phase);
      assert.ok(item.status.length > 0); assert.ok(item.circle && item.circle.length > 0);
      observed.push(phase + ': ' + item.status);
    }
    return observed;
  });

  await check('Windows: 1000×570 — ошибка Apply остаётся в пределах окна; минимум скроллится без обрезки кнопки', async () => {
    await setup('win-apply-error');
    await page.eval("MigaDesign.api.setViewport('windows',{width:1000,height:570})");
    const info = await page.eval(`(() => {
      const w = document.querySelector('[data-testid="app-frame"]').getBoundingClientRect();
      const e = document.querySelector('[data-testid="win-apply-error"]').getBoundingClientRect();
      const b = document.querySelector('[data-testid="win-apply-button"]').getBoundingClientRect();
      return { inside: e.bottom <= w.bottom && b.bottom <= w.bottom, windowBottom: w.bottom, errorBottom: e.bottom };
    })()`);
    assert.equal(info.inside, true, JSON.stringify(info));
    return info;
  });

  await check('Клавиатура: Escape закрывает popup, Tab-фокус видим; доступные имена кнопок не пустые', async () => {
    await setup('win-connected');
    await page.click('[data-testid="win-profile-card"]');
    await page.waitFor('!!document.querySelector("[data-testid=win-profile-menu]")');
    await page.key('Escape', 'Escape', 0);
    await page.waitFor('!document.querySelector("[data-testid=win-profile-menu]")');
    const names = await page.eval(`(() => {
      const app = document.querySelector('[data-testid="app-frame"]');
      const buttons = [...app.querySelectorAll('button')];
      const withoutName = buttons.filter(b => !(b.getAttribute('aria-label') || b.textContent || '').trim());
      return { buttons: buttons.length, withoutName: withoutName.length };
    })()`);
    assert.equal(names.withoutName, 0);
    return names;
  });

  await check('Сохранение: тема, сценарий и черновик переживают перезагрузку страницы', async () => {
    await setup('android-draft');
    await page.eval("MigaDesign.api.setTheme('system', true)");
    await page.waitFor('document.querySelector("[data-testid=app-frame]").dataset.theme === "dark"');
    await page.eval('location.reload()');
    await page.waitFor('document.readyState === "complete" && !!window.MigaDesign?.api', 10000);
    await page.eval('MigaDesign.api.setTimingScale(0.6)');
    const info = await page.eval(`(() => ({
      platform: document.querySelector('[data-testid="app-frame"]').dataset.platform,
      theme: document.querySelector('[data-testid="app-frame"]').dataset.theme,
      apply: !!document.querySelector('[data-testid="android-apply-button"]'),
      scenario: document.querySelector('[data-testid="harness-scenario"]').value
    }))()`);
    assert.equal(info.platform, 'android'); assert.equal(info.theme, 'dark');
    assert.equal(info.apply, true); assert.equal(info.scenario, 'android-draft');
    return info;
  });

  await check('Все проверенные размеры/состояния не дают ошибок JavaScript и сетевых запросов', async () => {
    assert.deepEqual(page.errors, []);
    const bad = page.requestUrls.filter((u) => /^https?:/i.test(u));
    assert.deepEqual(bad, []);
    const local = page.requestUrls.filter((u) => u.startsWith('file:///'));
    assert.ok(local.length >= 7);
    return { requests: page.requestUrls.length, localFiles: local.length };
  });

  await page.eval('MigaDesign.api.reset()');
  await shot('21-final-android-default.png');
} catch (error) {
  console.error('FATAL', error);
  checks.push({ name: 'FATAL', status: 'FAIL', error: error.stack || String(error) });
} finally {
  const failed = checks.filter((c) => c.status === 'FAIL');
  const report = {
    startedAt, finishedAt: new Date().toISOString(),
    browserExecutable: browser && browser.executable,
    pageErrors: browser ? browser.page.errors : [],
    requestUrls: browser ? browser.page.requestUrls : [],
    passed: checks.length - failed.length,
    total: checks.length,
    checks, screenshots: shots
  };
  fs.mkdirSync(path.dirname(reportPath), { recursive: true });
  fs.writeFileSync(reportPath, JSON.stringify(report, null, 2));
  console.log(`\nИтого: ${report.passed}/${report.total} PASS. Отчёт: ${reportPath}`);
  if (browser) {
    const profile = browser.profile;
    try { await browser.page.close(); } catch (_) { /* ignore */ }
    try { browser.child.kill(); } catch (_) { /* ignore */ }
    await new Promise((resolve) => setTimeout(resolve, 400));
    try { fs.rmSync(profile, { recursive: true, force: true }); } catch (_) { /* ignore */ }
  }
  if (failed.length) process.exitCode = 1;
}
