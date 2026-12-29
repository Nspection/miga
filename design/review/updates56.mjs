import {launchBrowser} from '../tests/cdp.mjs';
import assert from 'node:assert/strict';
import {rm} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import {fileURLToPath} from 'node:url';
import {setTimeout as wait} from 'node:timers/promises';

const delivery=process.argv.includes('--delivery');
const url=new URL(delivery?'../../../MIGA-56.html':'../MIGA-1.4.12.html#miga56',import.meta.url);
const {page,child,profile}=await launchBrowser();
const sel=k=>'[data-miga56-'+k+']';
const get=k=>'document.querySelector('+JSON.stringify(sel(k))+')';
const click=k=>page.click(sel(k));
const state=k=>page.waitFor(get('status')+'?.dataset.state==='+JSON.stringify(k),5300);
const check=async expected=>assert.equal(await page.eval(get('toggle')+'.checked'),expected);
const count=k=>page.eval('document.querySelectorAll('+JSON.stringify(sel(k))+').length');
const screen=()=>page.eval(get('screen')+'.innerText');
const shot=async name=>{
  if(process.argv.includes('--shots'))await page.screenshot(fileURLToPath(new URL('../../../'+name+'.png',import.meta.url)),sel('screen'));
};
async function scenario(value,expected){
  await page.eval('(()=>{const e='+get('outcome')+';e.value='+JSON.stringify(value)+';e.dispatchEvent(new Event("change",{bubbles:true}));})()');
  await click('check');
  await state(expected);
  if(expected==='available')assert.equal(await count('download'),1);
  console.log(value,expected);
}
try{
  await page.send('Page.navigate',{url:url.href});
  await page.waitFor('document.readyState==="complete" && !!'+get('toggle'),15000);
  for(const platform of ['windows','android']){
    console.log(platform);
    await page.click('[data-miga56-platform="'+platform+'"]');
    await page.waitFor(get('screen')+'.dataset.miga56Screen==='+JSON.stringify(platform));
    await check(true);
    assert.match(await screen(),/Nspection\/miga/i);
    await scenario('github','available');
    await shot(platform);
    await click('download');
    await click('confirm-download');
    await state('downloaded');
    assert.equal(await count('loaded'),1);
    assert.match(await screen(),/скачан с GitHub/i);
    await click('toggle');
    await check(false);
    assert.equal(await count('download'),0);
    await scenario('site','available');
    assert.match(await screen(),/Найдено на выбранном сайте/);
    await click('toggle');
    await check(true);
    await click('check');
    await state('checking');
    await click('toggle');
    await wait(1050);
    assert.equal(await count('found'),0);
    await click('toggle');
    for(const result of ['none','partial','unavailable','trust'])await scenario(result,result);
    await scenario('site','available');
    for(const value of ['fallback-mismatch','fallback']){
      await scenario(value,'available');
      await click('download');
      await click('confirm-download');
      await state(value==='fallback'?'downloaded':'failed');
      if(value==='fallback'){
        assert.match(await screen(),/с сайта|с выбранного сайта/i);
        assert.equal(await count('loaded'),1);
        assert.equal(await count('found'),1);
        await shot(platform+'-fallback');
      }
    }
    await click('edit');
    await click('cancel');
    await check(true);
    await click('edit');
    await page.eval('(()=>{const e='+get('site')+';e.value="https://updates.example.org";e.dispatchEvent(new Event("input",{bubbles:true}));})()');
    await click('validate');
    await page.waitFor(get('save')+'?.disabled===false');
    await click('save');
    await page.waitFor('!'+get('site'));
    await check(false);
    await shot(platform+'-custom');
    await scenario('unavailable','unavailable');
    assert.doesNotMatch(await page.eval(get('status')+'.innerText'),/GitHub/i);
    await click('restart');
    await check(false);
    await click('default-site');
    await click('confirm-default');
    await check(true);
  }
  for(const [key,value] of [['theme','dark'],['width','360'],['width','320']]){
    await page.eval('(()=>{const e='+get(key)+';e.value='+JSON.stringify(value)+';e.dispatchEvent(new Event("change",{bubbles:true}));})()');
    assert.ok(await page.eval('Array.from('+get('screen')+'.querySelectorAll(".m56-card,.m56-content")).every(e=>e.scrollWidth<=e.clientWidth+1)'),'overflow '+value);
    if(value==='360')await shot('android-dark');
  }
  await page.eval(get('toggle')+'.focus()');
  await page.key(' ','Space');
  await check(false);
  await click('restart');
  await check(false);
  await click('toggle');
  await check(true);
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^https?:/.test(u)),[]);
  console.log('PASS offline',url.href);
} catch(error){
  console.error((await screen().catch(()=>''))?.slice(-600),page.errors.slice(-2));
  throw error;
} finally {
  await page.close();
  for(let n=0;n<50&&child.exitCode===null;n++)await wait(100);
  if(child.exitCode!==null&&dirname(profile)===tmpdir()&&/^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
