// Capture the offline preview at the physical size and density of an Android reference.
// Run from design/android with node tests/capture-emulator.mjs --width=1080 --height=2400 --density=2.75.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { launchBrowser, pathToFileUrl } from '../../tests/cdp.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const values = Object.fromEntries(process.argv.slice(2).map((arg) => arg.replace(/^--/, '').split('=')));
const width = Number(values.width || 1080);
const height = Number(values.height || 2400);
const density = Number(values.density || 2.75);
const status = Number(values.status || 45.333);
const navigation = Number(values.navigation || 27);
const theme = values.theme || 'LIGHT';
const scenario = values.scenario || 'clean';
const pages = (values.pages || 'tunnel,servers,routes,transfer,settings,invite').split(',');
const fontCss = values['font-dir'] ? [['Regular', 400], ['Medium', 500], ['Bold', 700]].map(([name, weight]) => {
  const ttf = fs.readFileSync(path.join(values['font-dir'], `Roboto-${name}.ttf`));
  return `@font-face{font-family:Roboto;src:url(data:font/ttf;base64,${ttf.toString('base64')}) format('truetype');font-weight:${weight}}`;
}).join('') : '';
if (!Number.isInteger(width) || !Number.isInteger(height) || !Number.isFinite(density) ||
    width < 320 || width > 4096 || height < 460 || height > 8192 || density < 1 || density > 5 ||
    !Number.isFinite(status) || !Number.isFinite(navigation) || status < 0 || navigation < 0 ||
    !['LIGHT', 'DARK', 'SYSTEM'].includes(theme) || !/^[a-z0-9-]+$/.test(scenario) ||
    pages.some((page) => !['tunnel', 'servers', 'routes', 'transfer', 'settings', 'invite', 'connection', 'diagnostics', 'update', 'admin', 'export', 'invite-text'].includes(page))) {
  throw new Error('Invalid capture dimensions, density, insets, theme, preset or screen.');
}
const logicalWidth = width / density;
const logicalHeight = height / density;
const output = path.join(root, 'verification', 'emulator', theme.toLowerCase());
const browser = await launchBrowser({});
const page = browser.page;

async function click(selector) {
  const target = await page.eval(`(() => {
    const el = document.querySelector(${JSON.stringify(selector)});
    if (!el || el.disabled) throw new Error('Missing action ' + ${JSON.stringify(selector)});
    const r = el.getBoundingClientRect();
    return { x: r.x + r.width / 2, y: r.y + r.height / 2 };
  })()`);
  await page.send('Input.dispatchMouseEvent', { type: 'mousePressed', button: 'left', clickCount: 1, ...target });
  await page.send('Input.dispatchMouseEvent', { type: 'mouseReleased', button: 'left', clickCount: 1, ...target });
}

try {
  await page.send('Emulation.setDeviceMetricsOverride', {
    width: Math.ceil(logicalWidth), height: Math.ceil(logicalHeight), deviceScaleFactor: density, mobile: true
  });
  await page.navigate(pathToFileUrl(path.join(root, 'index.html')));
  await page.eval(`(() => {
    const style = document.createElement('style');
    style.textContent = ${JSON.stringify(fontCss +
      '#harness,#harnessToggle{display:none!important}' +
      '#host-root,#stage{padding:0!important;margin:0!important;display:block!important;background:none!important}' +
      '#phone-frame{width:' + logicalWidth + 'px!important;height:' + logicalHeight + 'px!important;' +
      'max-width:none!important;max-height:none!important;min-height:0!important;border:0!important;' +
      'border-radius:0!important;box-shadow:none!important}' +
      '.system-bar{height:' + status + 'px!important;min-height:' + status + 'px!important}' +
      '.gesture{height:' + navigation + 'px!important;min-height:' + navigation + 'px!important}'
    )};
    document.head.appendChild(style);
    MigaDesign.api.setScenario(${JSON.stringify(scenario)});
    MigaDesign.api.setSystemDark(${theme === "DARK"}); MigaDesign.api.setTheme(${JSON.stringify(values.system ? "SYSTEM" : theme)});
  })()`);
  await page.eval('document.fonts.ready.then(() => true)');
  fs.mkdirSync(output, { recursive: true });
  const records = {};
  for (const screen of pages) {
    await page.eval(`MigaDesign.api.setScenario(${JSON.stringify(scenario)}); MigaDesign.api.setSystemDark(${theme === "DARK"}); MigaDesign.api.setTheme(${JSON.stringify(values.system ? "SYSTEM" : theme)})`);
    const subpage = {connection:'toggleConnectionDetails',diagnostics:'openDiagnostics',update:'goUpdates'}[screen];
    if (subpage) {
      await click('[data-act="openSettings"]');
      await click('[data-act="' + subpage + '"]');
    } else if (screen === 'admin') {
      await click('[data-act="navPage"][data-page="servers"]');
      await click('[data-act="vpsTab"][data-admin="1"]');
    } else if (screen === 'export') {
      await click('[data-act="navPage"][data-page="transfer"]');
      await click('[data-act="transferTab"][data-index="1"]');
    } else if (screen === 'invite-text') {
      await click('[data-act="addConnection"]');
      await click('[data-act="openImportText"]');
    } else if (screen === 'settings') await click('[data-act="openSettings"]');
    else if (screen === 'invite') await click('[data-act="addConnection"]');
    else if (screen !== 'tunnel') await click(`[data-act="navPage"][data-page="${screen}"]`);
    await page.send('Input.dispatchMouseEvent', {type:'mouseMoved', x:1, y:1});
    await new Promise((resolve) => setTimeout(resolve, 170));
    const file = path.join(output, screen + '.png');
    await page.screenshot(file);
    const data = fs.readFileSync(file);
    const captureWidth = data.readUInt32BE(16), captureHeight = data.readUInt32BE(20);
    if (Math.abs(captureWidth - width) > 1 || Math.abs(captureHeight - height) > 1) {
      throw new Error(`Expected ${width}×${height}, captured ${captureWidth}×${captureHeight}`);
    }
    records[screen] = await page.eval(`Object.fromEntries(
      ['#phone-frame','.system-bar','.header-row','.tunnel-center','.variant-btn','.navrow','.gesture']
        .flatMap(selector => {
          const el = document.querySelector(selector);
          if (!el) return [];
          const {x, y, width, height} = el.getBoundingClientRect();
          const computed = getComputedStyle(el);
          return [[selector, {x, y, width, height, color: computed.color, background: computed.backgroundColor}]];
        })
    )`);
    console.log(screen, captureWidth + '×' + captureHeight);
  }
  if (page.errors.length || page.requestUrls.some((url) => !url.startsWith('file:') && !url.startsWith('data:font/ttf;'))) {
    throw new Error('Browser errors or external request during the capture.');
  }
  const report = JSON.stringify({ width, height, density, logicalWidth, logicalHeight, status, navigation, theme, scenario, system: !!values.system, sdkRoboto: !!fontCss, records }, null, 2);
  fs.writeFileSync(path.join(output, 'geometry.json'), report + '\n');
} finally {
  try { page.ws.close(); } catch (_) { /* process is closed below */ }
  browser.child.kill();
}
