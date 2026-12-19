// Dependency-free Chrome DevTools Protocol client for local prototype checks.
// No packages are installed; uses Node >= 22 WebSocket and fetch.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const DEFAULT_CANDIDATES = [
  process.env.CHROME_PATH,
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
  'C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe'
].filter(Boolean);

function sleep(ms) { return new Promise((resolve) => setTimeout(resolve, ms)); }

export async function launchBrowser(options = {}) {
  const executable = options.executable || DEFAULT_CANDIDATES.find((candidate) => fs.existsSync(candidate));
  if (!executable) throw new Error('Chrome/Edge executable was not found');
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'miga-design-cdp-'));
  const args = [
    '--headless=new', '--disable-gpu', '--no-first-run',
    '--no-default-browser-check', '--disable-extensions', '--disable-background-networking',
    '--disable-component-update', '--disable-sync', '--metrics-recording-only',
    '--remote-debugging-port=0', `--user-data-dir=${profile}`,
    '--window-size=1700,1400', '--force-device-scale-factor=1', 'about:blank'
  ];
  const child = spawn(executable, args, { stdio: 'ignore', windowsHide: true });
  const portFile = path.join(profile, 'DevToolsActivePort');
  let port;
  for (let i = 0; i < 150; i += 1) {
    if (fs.existsSync(portFile)) {
      const lines = fs.readFileSync(portFile, 'utf8').trim().split(/\r?\n/);
      port = Number(lines[0]);
      if (Number.isFinite(port) && port > 0) break;
    }
    await sleep(80);
  }
  if (!port) { child.kill(); throw new Error('DevToolsActivePort was not created'); }
  let target = null;
  for (let i = 0; i < 80; i += 1) {
    try {
      const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
      target = list.find((entry) => entry.type === 'page');
      if (target) break;
    } catch (_) { /* browser still starting */ }
    await sleep(80);
  }
  if (!target) { child.kill(); throw new Error('No page target'); }
  const page = new CdpPage(target.webSocketDebuggerUrl);
  await page.connect();
  await page.send('Runtime.enable');
  await page.send('Page.enable');
  await page.send('Network.enable');
  await page.send('Log.enable');
  await page.send('Emulation.setDeviceMetricsOverride', { width: 1700, height: 1400, deviceScaleFactor: 1, mobile: false });
  return { child, page, port, profile, executable };
}

export class CdpPage {
  constructor(wsUrl) {
    this.wsUrl = wsUrl;
    this.id = 0;
    this.pending = new Map();
    this.events = [];
    this.errors = [];
    this.requestUrls = [];
    this.ws = null;
  }
  async connect() {
    this.ws = new WebSocket(this.wsUrl);
    await new Promise((resolve, reject) => {
      this.ws.addEventListener('open', resolve, { once: true });
      this.ws.addEventListener('error', reject, { once: true });
    });
    // Chromium can exit before replying to Browser.close. Settle in-flight calls on disconnect.
    this.ws.addEventListener('close', () => {
      for (const { method, reject } of this.pending.values()) reject(new Error('CDP disconnected during ' + method));
      this.pending.clear();
    }, { once: true });
    this.ws.addEventListener('message', (event) => {
      const message = JSON.parse(typeof event.data === 'string' ? event.data : Buffer.from(event.data).toString('utf8'));
      if (message.id) {
        const deferred = this.pending.get(message.id);
        if (!deferred) return;
        this.pending.delete(message.id);
        if (message.error) deferred.reject(new Error(`${deferred.method}: ${message.error.message}`));
        else deferred.resolve(message.result);
        return;
      }
      this.events.push(message);
      if (message.method === 'Runtime.exceptionThrown') {
        this.errors.push('exception: ' + (message.params.exceptionDetails.text || '') + ' ' + (message.params.exceptionDetails.exception?.description || ''));
      }
      if (message.method === 'Runtime.consoleAPICalled' && message.params.type === 'error') {
        this.errors.push('console.error: ' + message.params.args.map((a) => a.value || a.description || '').join(' '));
      }
      if (message.method === 'Log.entryAdded' && message.params.entry.level === 'error') {
        this.errors.push('log: ' + message.params.entry.text);
      }
      if (message.method === 'Network.requestWillBeSent') this.requestUrls.push(message.params.request.url);
    });
  }
  send(method, params = {}) {
    if (this.ws?.readyState !== WebSocket.OPEN) return Promise.reject(new Error('CDP disconnected before ' + method));
    const id = ++this.id;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject, method });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }
  async eval(expression, awaitPromise = true) {
    const result = await this.send('Runtime.evaluate', { expression, awaitPromise, returnByValue: true, userGesture: true });
    if (result.exceptionDetails) {
      throw new Error('Runtime.evaluate: ' + (result.exceptionDetails.exception?.description || result.exceptionDetails.text));
    }
    return result.result.value;
  }
  async navigate(url) {
    await this.send('Page.navigate', { url });
    await this.waitFor(`document.readyState === 'complete' && !!window.MigaDesign && (!!window.MigaDesign.api || !!window.MigaDesign.win1412)`, 15000);
  }
  async waitFor(expression, timeout = 8000, interval = 45) {
    const started = Date.now();
    let last;
    while (Date.now() - started < timeout) {
      last = await this.eval(expression);
      if (last) return last;
      await sleep(interval);
    }
    throw new Error(`waitFor timeout: ${expression}; last=${JSON.stringify(last)}`);
  }
  async screenshot(file, selector = '[data-testid="app-frame"]') {
    const rect = await this.eval(`(() => {
      const el = document.querySelector(${JSON.stringify(selector)});
      if (!el) throw new Error('screenshot selector not found');
      el.scrollIntoView({ block: 'center', inline: 'center' });
      const r = el.getBoundingClientRect();
      return { x: r.x + window.scrollX, y: r.y + window.scrollY, width: r.width, height: r.height };
    })()`);
    const shot = await this.send('Page.captureScreenshot', {
      format: 'png', fromSurface: true, captureBeyondViewport: true,
      clip: { x: rect.x, y: rect.y, width: rect.width, height: rect.height, scale: 1 }
    });
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, Buffer.from(shot.data, 'base64'));
    return rect;
  }
  async screenshotFull(file) {
    const metrics = await this.send('Page.getLayoutMetrics');
    const size = metrics.cssContentSize;
    const shot = await this.send('Page.captureScreenshot', {
      format: 'png', fromSurface: true, captureBeyondViewport: true,
      clip: { x: 0, y: 0, width: size.width, height: size.height, scale: 1 }
    });
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, Buffer.from(shot.data, 'base64'));
  }
  async click(selector, options = {}) {
    const rect = await this.eval(`(() => {
      const el = document.querySelector(${JSON.stringify(selector)});
      if (!el) throw new Error('click selector not found: ' + ${JSON.stringify(selector)});
      el.scrollIntoView({ block: 'center', inline: 'center' });
      const r = el.getBoundingClientRect();
      return { x: r.x + r.width / 2, y: r.y + r.height / 2, w: r.width, h: r.height, disabled: !!el.disabled };
    })()`);
    if (rect.disabled) throw new Error(`click target is disabled: ${selector}`);
    const base = { x: rect.x, y: rect.y, button: 'left', clickCount: 1 };
    await this.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: rect.x, y: rect.y });
    await this.send('Input.dispatchMouseEvent', { ...base, type: 'mousePressed' });
    await this.send('Input.dispatchMouseEvent', { ...base, type: 'mouseReleased' });
    if (options.wait) await sleep(options.wait);
    return rect;
  }
  async key(key, code, modifiers = 0) {
    await this.send('Input.dispatchKeyEvent', { type: 'keyDown', key, code, modifiers });
    await this.send('Input.dispatchKeyEvent', { type: 'keyUp', key, code, modifiers });
  }
  async close() {
    try { await this.send('Browser.close'); } catch (_) { /* ignore */ }
    try { this.ws && this.ws.close(); } catch (_) { /* ignore */ }
  }
}

export function pathToFileUrl(file) {
  return 'file:///' + path.resolve(file).replace(/\\/g, '/').replace(/#/g, '%23');
}
