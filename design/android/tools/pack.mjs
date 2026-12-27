// Offline, dependency-free packer. The delivered index.html is standalone; this helper is only
// for maintenance. Run with Node >= 22 from design/android: node tools/pack.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const src = path.join(root, 'src');
const fonts = path.join(root, 'assets', 'roboto');
const template = fs.readFileSync(path.join(src, 'index.template.html'), 'utf8');
const fontCss = [['Regular', 400], ['Medium', 500], ['Bold', 700]].map(([name, weight]) => {
  const source = fs.readFileSync(path.join(fonts, `Roboto-${name}.ttf`)).toString('base64');
  return `@font-face{font-family:Roboto;src:url(data:font/ttf;base64,${source}) format('truetype');font-weight:${weight};font-display:swap}`;
}).join('\n');
const nested = path.join(src, 'nested-emulator.css');
const css = fs.readFileSync(path.join(root, '../styles/device30.css'),'utf8') + fontCss + '\n' + fs.readFileSync(path.join(src, 'app.css'), 'utf8') +
  '\n' + fs.readFileSync(path.join(root, '../styles/transit42.css'), 'utf8') +
  (fs.existsSync(nested) ? '\n' + fs.readFileSync(nested, 'utf8') : '');
const notice = fs.readFileSync(path.join(fonts, 'NOTICE.txt'), 'utf8');
const files = [
  '../../src/win1412/invitation-qr.js', '../../src/mirror33.js', '../../src/device30.js', '../../src/recovery39.js', '../../src/removal45.js', '../../src/transit42.js', 'model.js', 'package-exchange.js', 'components.js', 'context.js', 'invitations.js', 'screens-core.js',
  'screens-transfer-updates.js', 'screens-routes.js', 'screens-admin.js', 'main.js'
];
const js = files.map((name) => '\n/* ===== ' + name + ' ===== */\n' + fs.readFileSync(path.join(src, name), 'utf8')).join('\n');
const html = template.replace('/*__CSS__*/', () => css)
  .replace('/*__JS__*/', () => js.replace(/<\/script/gi, '<\\/script'))
  .replace('</head>', () => '<!-- Roboto license notice\n' + notice + '\n-->\n</head>');
fs.writeFileSync(path.join(root, 'index.html'), html, 'utf8');
console.log(`index.html: ${Buffer.byteLength(html)} bytes, ${files.length} source modules, fully inline`);
