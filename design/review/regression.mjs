// Run from the workspace with Node 22. Each browser suite launches its own temporary profile.
import {readdirSync,writeFileSync,mkdirSync} from 'node:fs';
import {fileURLToPath} from 'node:url';
import {execFile} from 'node:child_process';
import {promisify} from 'node:util';
const run=promisify(execFile);
const root = new URL('../',import.meta.url);
const tests = readdirSync(new URL('tests/',root)).filter(x => /\.test\.mjs$|^browser-.*\.mjs$/.test(x));
const paths = [...tests.map(x=>'tests/'+x),'review/draft.mjs','review/acceptance.mjs','tests/check-doc-links.mjs'];
const dir = new URL('verification/1.4.12/',root);
mkdirSync(dir,{recursive:true});
const results = [];
async function suite(path) {
  const start = Date.now();
  const p = await run(process.execPath,[fileURLToPath(new URL(path,root))],{encoding:'utf8',timeout:180000}).then(out=>({...out,status:0}),error=>({error,status:error.code||1,stdout:error.stdout||'',stderr:error.stderr||''}));
  const line = p.stdout.trim().split(/\r?\n/).findLast(x=>/Итого|\d+\/\d+ PASS|^# pass |сценарии.*\d+\/\d+/.test(x));
  const entry = {path,exit:p.status,pass:p.status===0,ms:Date.now()-start,summary:line||''};
  results.push(entry);
  console.log(entry.pass?'PASS':'FAIL',path,entry.summary);
  if (!entry.pass) console.error(p.error?.message || '',p.stderr,p.stdout.split(/\r?\n/).filter(x=>/^FAIL|Error/.test(x)).join('\n'));
}
// Keep reviews and link checks after suites that produce screenshots and reports.
const queue = paths.filter(x=>x.startsWith('tests/') && !x.endsWith('check-doc-links.mjs'));
async function worker(){ while (queue.length) await suite(queue.shift()); }
await Promise.all(Array.from({length:process.argv.includes('--parallel') ? 3 : 1},worker));
for(const path of paths.slice(-3)) await suite(path);
results.sort((a,b)=>paths.indexOf(a.path)-paths.indexOf(b.path));
writeFileSync(new URL('windows-regression.json',dir),JSON.stringify({testedAt:new Date().toISOString(),results},null,2)+'\n');
console.log('Windows suites',results.filter(r=>r.pass).length+'/'+results.length);
if(results.some(r=>!r.pass))process.exitCode=1;
