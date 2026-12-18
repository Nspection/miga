// Reproducible read-only snapshot of the relevant UI source files from Git commit a798eaf…
// Writes only inside design/reference/1.4.12. Does not change the checkout or branch.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const designRoot = path.resolve(here, '..');
const repoRoot = path.resolve(designRoot, '..');
const commit = 'a798eaf380bdcc0e55e0cd79db9e68289099a0fa';
const outRoot = path.join(designRoot, 'reference', '1.4.12');
const git = (args, encoding = 'utf8') => execFileSync('git', args, { cwd: repoRoot, encoding, maxBuffer: 128 * 1024 * 1024 });
const all = git(['ls-tree', '-r', '--name-only', commit]).split(/\r?\n/).filter(Boolean);
const wanted = all.filter((name) => {
  if (name === 'MIGA Agent/MainWindow.xaml' || name === 'MIGA Agent/MainWindow.xaml.cs' ||
      name === 'MIGA Agent/App.xaml' || name === 'MIGA Agent/App.xaml.cs' || name === 'MIGA Agent/MIGA Agent.csproj') return true;
  if (name.startsWith('MIGA Agent/Administration/') && /\.(xaml|cs)$/.test(name)) return true;
  if (name.startsWith('MIGA Agent/ViewModels/') && /\.cs$/.test(name)) return true;
  if (name.startsWith('MIGA Agent/Views/') && /\.(xaml|cs)$/.test(name) && !name.includes('/Dialogs/Diagnostics')) return true;
  if (name.startsWith('MIGA Agent/Services/') && /\.cs$/.test(name)) return true;
  if (name.startsWith('MIGA Agent/Models/') && /\.cs$/.test(name)) return true;
  if (name.startsWith('MIGA Agent/Helpers/') && /\.cs$/.test(name)) return true;
  if (name.startsWith('MIGA Agent/Updater/') && /\.cs$/.test(name)) return true;
  if (name.startsWith('miga_android/app/src/main/kotlin/') && /\.kt$/.test(name)) return true;
  if (name.startsWith('miga_android/app/src/main/res/') && /\.(xml)$/.test(name)) return true;
  if (name === 'miga_android/app/src/main/AndroidManifest.xml' || name === 'miga_android/app/build.gradle.kts') return true;
  if (name === 'miga_android/core/src/main/kotlin/org/miga/core/ConnectionController.kt') return true;
  if (name === 'MigaInstaller.Wix/Package.wxs' || name === 'MigaInstaller.Wix/MigaInstaller.Wix.wixproj') return true;
  if (name === 'RELEASE_COMPATIBILITY.md' || name === 'UI_ACCEPTANCE.md' || name === 'AGENTS.md') return true;
  return false;
});
const manifest = [];
for (const rel of wanted) {
  const bytes = git(['show', `${commit}:${rel}`], 'buffer');
  const dest = path.join(outRoot, rel);
  fs.mkdirSync(path.dirname(dest), { recursive: true });
  fs.writeFileSync(dest, bytes);
  manifest.push({ path: rel, bytes: bytes.length, sha256: crypto.createHash('sha256').update(bytes).digest('hex') });
}
const subject = git(['show', '-s', '--format=%ci%n%s', commit]).trim();
fs.writeFileSync(path.join(outRoot, 'COMMIT.txt'),
  `commit=${commit}\n${subject}\n\nThis is a read-only source snapshot extracted via git show for UI work in design/.\nIt is not a checkout and does not change the current branch.\n`);
fs.writeFileSync(path.join(outRoot, 'SHA256SUMS.txt'), manifest.map((m) => `${m.sha256}  ${m.path}`).join('\n') + '\n');
fs.writeFileSync(path.join(outRoot, 'source-manifest.json'), JSON.stringify({ commit, subject, extractedAt: new Date().toISOString(), files: manifest }, null, 2));
console.log(`Extracted ${manifest.length} files from ${commit} into design/reference/1.4.12`);
