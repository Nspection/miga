// Run from the workspace with Node 22. Each browser suite launches its own temporary profile.
import {readdirSync,writeFileSync,mkdirSync} from 'node:fs';
import {fileURLToPath} from 'node:url';
import {spawnSync} from 'node:child_process';
const root = new URL('../',import.meta.url);
const tests = readdirSync(new URL('tests/',root)).filter(x => /\.test\.mjs$|^browser-.*\.mjs$/.test(x));
const paths = [...tests.map(x=>'tests/'+x),'review/draft.mjs','review/acceptance.mjs','tests/check-doc-links.mjs'];
const dir = new URL('verification/1.4.12/',root);
mkdirSync(dir,{recursive:true});
const results = [];
for (const path of paths) {
  const start = Date.now();
  const p = spawnSync(process.execPath,[fileURLToPath(new URL(path,root))],{encoding:'utf8',timeout:180000});
  const line = p.stdout.trim().split(/\r?\n/).findLast(x=>/Итого|\d+\/\d+ PASS|^# pass |сценарии.*\d+\/\d+/.test(x));
  const entry = {path,exit:p.status,pass:p.status===0,ms:Date.now()-start,summary:line||''};
  results.push(entry);
  console.log(entry.pass?'PASS':'FAIL',path,entry.summary);
  if (!entry.pass) console.error(p.error?.message || '',p.stderr,p.stdout.split(/\r?\n/).filter(x=>/^FAIL|Error/.test(x)).join('\n'));
}
writeFileSync(new URL('windows-regression.json',dir),JSON.stringify({testedAt:new Date().toISOString(),results},null,2)+'\n');
console.log('Windows suites',results.filter(r=>r.pass).length+'/'+results.length);
if(results.some(r=>!r.pass))process.exitCode=1;
