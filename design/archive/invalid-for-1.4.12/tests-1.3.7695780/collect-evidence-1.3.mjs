// Collects reproducible static evidence (hashes, syntax checks, local-resource checks). Read-only on the repo.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const designRoot = path.resolve(here, '..');
const repoRoot = path.resolve(designRoot, '..');
const verification = path.join(designRoot, 'verification');
fs.mkdirSync(verification, { recursive: true });
const sha = (file) => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex');

const uiPaths = [
  'miga_android/app/build.gradle.kts',
  'miga_android/app/src/main/AndroidManifest.xml',
  'miga_android/app/src/main/kotlin/org/miga/android/MigaApp.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/HomeRouting.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/VariantB.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/AndroidStores.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/VpnState.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/MainActivity.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/MigaViewModel.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/MigaVpnService.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/ModeSwitch.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/RoutingLists.kt',
  'miga_android/app/src/main/kotlin/org/miga/android/SettingsRepository.kt',
  'MIGA Agent/MainWindow.xaml',
  'MIGA Agent/MainWindow.xaml.cs',
  'MIGA Agent/ViewModels/MainViewModel.Home.cs',
  'MIGA Agent/ViewModels/MainViewModel.Drafts.cs',
  'MIGA Agent/ViewModels/MainViewModel.Exchange.cs',
  'MIGA Agent/ViewModels/MainViewModel.cs',
  'MIGA Agent/Models/ClientConfig.cs',
  'MIGA Agent/App.xaml',
  'MIGA Agent/MIGA Agent.csproj',
  'MigaInstaller.Wix/Package.wxs',
  'MigaInstaller.Wix/build.ps1',
  'MigaInstaller.Wix/MigaInstaller.Wix.wixproj',
  'miga_client/miga_client.rc',
  'miga_server/ServerVersion.inc',
  'RELEASE_COMPATIBILITY.md',
  'UI_ACCEPTANCE.md'
];
const git = (args) => spawnSync('git', ['--no-pager', ...args], { cwd: repoRoot, encoding: 'utf8' });
const head = (git(['rev-parse', 'HEAD']).stdout || '').trim();
const sourceRows = [];
for (const rel of uiPaths) {
  const file = path.join(repoRoot, rel);
  sourceRows.push(`${sha(file)}  ${rel}`);
}
fs.writeFileSync(path.join(verification, 'source-sha256.txt'),
  `# Reference commit: ${head}\n# Hashes of source files at the time of the checkpoint evidence run.\n` + sourceRows.join('\n') + '\n');

const assetPairs = [
  ['assets/android/ic_launcher_foreground.png', 'miga_android/app/src/main/res/drawable-nodpi/ic_launcher_foreground.png'],
  ['assets/windows/miga.ico', 'MIGA Agent/Icon.ico']
];
const assetRows = assetPairs.map(([copy, original]) => {
  const copyPath = path.join(designRoot, copy), originalPath = path.join(repoRoot, original);
  const a = sha(copyPath), b = sha(originalPath);
  return { copy, original, sha256: a, originalSha256: b, identical: a === b, bytes: fs.statSync(copyPath).size };
});
fs.writeFileSync(path.join(verification, 'asset-hashes.json'), JSON.stringify(assetRows, null, 2));

const walk = (dir) => fs.readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
  const full = path.join(dir, entry.name);
  return entry.isDirectory() ? walk(full) : [full];
});
const productionJs = walk(path.join(designRoot, 'src')).filter((file) => file.endsWith('.js'));
const syntax = productionJs.map((file) => {
  const result = spawnSync(process.execPath, ['--check', file], { encoding: 'utf8' });
  return { file: path.relative(designRoot, file).replace(/\\/g, '/'), exitCode: result.status, stderr: (result.stderr || '').trim() };
});
const remoteApiRe = /\b(fetch|XMLHttpRequest|WebSocket|EventSource)\s*\(/;
const urlsRe = /https?:\/\//i;
const productionText = productionJs.map((file) => fs.readFileSync(file, 'utf8')).join('\n');
const html = fs.readFileSync(path.join(designRoot, 'index.html'), 'utf8');
const cssText = walk(path.join(designRoot, 'styles')).filter((file) => file.endsWith('.css')).map((file) => fs.readFileSync(file, 'utf8')).join('\n');
const localLinks = [...html.matchAll(/(?:src|href)="([^"]+)"/g)].map((m) => m[1]);
const missingLinks = localLinks.filter((link) => !/^[a-z]+:/i.test(link) && !fs.existsSync(path.join(designRoot, link)));
const remoteDocLinks = [...html.matchAll(/(?:src|href)="(https?:\/\/[^"]+)"/g)].map((m) => m[1]);
const cssRemote = [...cssText.matchAll(/url\(\s*["']?(https?:\/\/[^)"']+)/g)].map((m) => m[1]);

const gitUiStatus = (git(['status', '--short', '--', 'miga_android/app', 'miga_android/core', 'MIGA Agent', 'MIGA Admin', 'Shared']).stdout || '').trim();
const gitUiDiff = (git(['diff', '--name-only', '76957807699ee8a92fab1b5c32180d6c07246bd1', '--', 'miga_android/app', 'miga_android/core', 'MIGA Agent', 'MIGA Admin', 'Shared']).stdout || '').trim();
const gitRefDiff = (git(['diff', '--name-only', '76957807699ee8a92fab1b5c32180d6c07246bd1..HEAD', '--', 'miga_android/app', 'miga_android/core', 'MIGA Agent', 'MIGA Admin', 'Shared']).stdout || '').trim();

const staticReport = {
  generatedAt: new Date().toISOString(),
  head,
  sourceCount: uiPaths.length,
  syntaxPassed: syntax.filter((item) => item.exitCode === 0).length,
  syntaxTotal: syntax.length,
  syntax,
  productionJsFiles: productionJs.length,
  productionTextHasNetworkApiCall: remoteApiRe.test(productionText),
  productionTextHasHttpUrl: urlsRe.test(productionText),
  htmlReferencesRemoteHttp: remoteDocLinks.length > 0,
  cssReferencesRemoteHttp: cssRemote.length > 0,
  localLinks,
  missingLocalLinks: missingLinks,
  assetPairsIdentical: assetRows.every((row) => row.identical),
  assets: assetRows,
  git: { uiStatus: gitUiStatus, uiWorkingDiff: gitUiDiff, uiRefToHeadDiff: gitRefDiff }
};
fs.writeFileSync(path.join(verification, 'static-checks.json'), JSON.stringify(staticReport, null, 2));
console.log(`head=${head}`);
console.log(`source manifest=${uiPaths.length}; syntax=${staticReport.syntaxPassed}/${staticReport.syntaxTotal}; assets identical=${staticReport.assetPairsIdentical}`);
console.log(`network API in production JS=${staticReport.productionTextHasNetworkApiCall}; remote HTML/CSS=${staticReport.htmlReferencesRemoteHttp}/${staticReport.cssReferencesRemoteHttp}; missing local links=${missingLinks.length}`);
console.log(`git UI clean: status=${!gitUiStatus}, workingDiff=${!gitUiDiff}, refToHeadDiff=${!gitRefDiff}`);
if (!staticReport.syntaxTotal || staticReport.syntaxPassed !== staticReport.syntaxTotal || staticReport.productionTextHasNetworkApiCall ||
  staticReport.htmlReferencesRemoteHttp || staticReport.cssReferencesRemoteHttp || missingLinks.length || !staticReport.assetPairsIdentical || gitUiStatus || gitUiDiff || gitRefDiff) {
  process.exitCode = 1;
}
