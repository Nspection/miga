// Portable link check for design/ docs. Run: node design/tests/check-doc-links.mjs
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const design = path.resolve(here, '..');
const docs = ['README.md', 'COVERAGE.md', 'CHECK_REPORT.md', 'TUNNEL_SCENARIOS.md', 'SERVERS_SCENARIOS.md', 'SERVERS_GAPS.md', 'ROUTING_SCENARIOS.md', 'SETTINGS_SCENARIOS.md', 'EXCHANGE_SCENARIOS.md'];
const errors = [];
const checked = [];
const absPattern = /(?:[A-Za-z]:[\\/]|\/D:\/|\/mnt\/[a-z]\/)/i;

function checkTarget(source, raw, fromFile) {
  if (/^(https?:|mailto:|data:|javascript:)/i.test(raw)) return;
  let target = raw.trim();
  if (target.startsWith('<') && target.endsWith('>')) target = target.slice(1, -1);
  if (target.startsWith('#')) return; // Same-document anchor is checked by its own consumer.
  if (absPattern.test(target)) { errors.push(`${source}: абсолютная ссылка запрещена: ${raw}`); return; }
  const [beforeHash, hash = ''] = target.split('#', 2);
  let decoded;
  try { decoded = decodeURIComponent(beforeHash); }
  catch (_) { errors.push(`${source}: некорректный URL: ${raw}`); return; }
  const absolute = path.resolve(path.dirname(path.join(design, fromFile)), decoded);
  const rel = path.relative(design, absolute);
  if (rel.startsWith('..') || path.isAbsolute(rel)) { errors.push(`${source}: ссылка ведёт за пределы design/: ${raw}`); return; }
  checked.push({ source, target: raw, resolved: rel.replace(/\\/g, '/') });
  if (!fs.existsSync(absolute)) { errors.push(`${source}: файл не найден: ${raw}`); return; }
  if (!hash || !fs.statSync(absolute).isFile()) {
    if (hash && hash.startsWith('L')) errors.push(`${source}: диапазон строк указан не для текстового файла: ${raw}`);
    return;
  }
  const line = hash.match(/^L(\d+)(?:-L?(\d+))?$/);
  if (!line) { errors.push(`${source}: неизвестный вид фрагмента #${hash} в ${raw}`); return; }
  const lines = fs.readFileSync(absolute, 'utf8').split(/\r?\n/).length;
  const start = Number(line[1]);
  const end = line[2] ? Number(line[2]) : start;
  if (start < 1 || end < start || end > lines) errors.push(`${source}: диапазон #${hash} вне файла (${lines} строк): ${raw}`);
}

for (const file of docs) {
  const source = fs.readFileSync(path.join(design, file), 'utf8');
  if (/codex-clipboard/i.test(source)) errors.push(`${file}: путь временного пользовательского снимка не должен попадать в документацию`);
  // Markdown links, including destinations with spaces written as <…>.
  for (const m of source.matchAll(/\]\((?:<([^>]+)>|([^\s)]+))(?:\s+"[^"]*")?\)/g)) checkTarget(file, m[1] || m[2], file);
  // Inline HTML href in Markdown.
  for (const m of source.matchAll(/href="([^"]+)"/g)) checkTarget(file, m[1], file);
}
for (const m of fs.readFileSync(path.join(design, 'index.html'), 'utf8').matchAll(/(?:href|src)="([^"]+)"/g)) {
  const raw = m[1];
  if (raw.startsWith('assets/') || raw.startsWith('styles/') || raw.startsWith('reference/') || raw.startsWith('src/') || raw.endsWith('.md')) checkTarget('index.html', raw, 'index.html');
}

const report = { generatedAt: new Date().toISOString(), scope: 'design/README.md, COVERAGE.md, CHECK_REPORT.md, TUNNEL_SCENARIOS.md, SERVERS_SCENARIOS.md, SERVERS_GAPS.md, index.html relative links; docs only; no network', checked: checked.length, errors, links: checked };
fs.mkdirSync(path.join(design, 'verification', '1.4.12'), { recursive: true });
fs.writeFileSync(path.join(design, 'verification', '1.4.12', 'link-report.json'), JSON.stringify(report, null, 2));
console.log(`Проверено относительных ссылок: ${checked.length}; ошибок: ${errors.length}`);
for (const error of errors) console.log('ERROR ' + error);
if (errors.length) process.exitCode = 1;
