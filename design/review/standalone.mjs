import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const {page, child, profile}=await launchBrowser();
try {
  const url=new URL('../MIGA-1.4.12.html',import.meta.url).href;
  await page.navigate(url);
  const frame='document.querySelector("[data-testid=android-frame]")';
  const android=frame+'.contentDocument';
  const click=id=>page.click('[data-testid="'+id+'"]',{wait:120});
  await page.waitFor('!!window.MigaDesign?.win1412',10000);
  await click('nav-routes');
  await click('rt-edit-route-telegram');
  assert.ok(await page.eval('!!document.querySelector("[data-testid=routes-editor]")'));
  await page.key('Escape','Escape');
  await click('platform-android');
  await page.waitFor(android+'?.querySelectorAll(".navitem").length===4',10000);
  assert.ok(await page.eval(frame+'.contentWindow.MigaDesign.invitationQR.svg("MIGA").includes("<path")'));
  for (const tab of ['servers','routes','transfer','tunnel']) {
    const selector=JSON.stringify('.navitem[data-page="'+tab+'"]');
    const pt=await page.eval('(()=>{const f='+frame+';const b=f.contentDocument.querySelector('+selector+');f.scrollIntoView({block:"center"});const r=f.getBoundingClientRect(),q=b.getBoundingClientRect();return {x:r.left+f.clientLeft+q.x+q.width/2,y:r.top+f.clientTop+q.y+q.height/2}})()');
    for(const type of ['mousePressed','mouseReleased'])await page.send('Input.dispatchMouseEvent',{...pt,type,button:'left',clickCount:1});
    await delay(120);
    assert.equal(await page.eval(android+'.querySelector('+selector+').classList.contains("selected")'),true,tab);
  }
  await click('platform-windows');
  await click('nav-preferences');
  assert.ok(await page.eval('!!document.querySelector("[data-testid=preferences-screen]")'));
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^(https?|file):/.test(u) && u!==url),[]);
  console.log('PASS standalone Windows and Android, both switches, 4 phone tabs, no external files or network');
} finally {
  await page.close();
  for(let i=0;i<50 && child.exitCode===null;i++) await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
