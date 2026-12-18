// Verifies absolute source links in the checkpoint documents: file exists and #Lx-Ly is in range.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const designRoot = path.resolve(here, '..');
const docs = ['COVERAGE.md', 'CHECK_REPORT.md', 'README.md'].filter((name) => fs.existsSync(path.join(designRoot, name)));
const linkRe = /\[([^\]]+)\]\(<(\/D:\/[^>]+)>\)|\[([^\]]+)\]\((\/D:\/[^)\s]+)\)/g;
const report = { generatedAt: new Date().toISOString(), docs, links: 0, files: 0, errors: [] };
const lineCounts = new Map();
for (const doc of docs) {
  const text = fs.readFileSync(path.join(designRoot, doc), 'utf8');
  let match;
  while ((match = linkRe.exec(text)) !== null) {
    const target = match[2] || match[4];
    report.links += 1;
    const [rawPath, anchor] = target.split('#');
    const file = rawPath.replace(/^\/D:/, 'D:').replace(/\//g, '\\');
    const allowedDirectory = rawPath.endsWith('/') && !anchor && fs.existsSync(file) && fs.statSync(file).isDirectory();
    if ((!fs.existsSync(file) || !fs.statSync(file).isFile()) && !allowedDirectory) {
      report.errors.push({ doc, target, error: 'file not found', at: text.slice(0, match.index).split('\n').length });
      continue;
    }
    if (allowedDirectory) continue;
    if (!lineCounts.has(file)) lineCounts.set(file, fs.readFileSync(file, 'utf8').split(/\r?\n/).length - 1);
    const count = lineCounts.get(file);
    if (anchor) {
      const m = /^L(\d+)(?:-L(\d+))?$/.exec(anchor);
      if (!m) {
        report.errors.push({ doc, target, error: 'unsupported anchor format', at: text.slice(0, match.index).split('\n').length });
        continue;
      }
      const start = Number(m[1]);
      const end = Number(m[2] || m[1]);
      if (start < 1 || end < start || end > count) {
        report.errors.push({ doc, target, error: `line range ${start}-${end} outside 1..${count}`, at: text.slice(0, match.index).split('\n').length });
      }
    }
  }
}
report.files = lineCounts.size;
fs.writeFileSync(path.join(designRoot, 'verification', 'doc-links-report.json'), JSON.stringify(report, null, 2));
console.log(`${report.links} source links across ${docs.length} docs; ${report.errors.length} errors`);
for (const e of report.errors.slice(0, 30)) console.log(`  ${e.doc}:${e.at}  ${e.target} — ${e.error}`);
if (report.errors.length) process.exitCode = 1;
