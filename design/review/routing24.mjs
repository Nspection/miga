// MIGA-24. Test the bundled offline prototype by clicking the actual controls.
import assert from 'node:assert/strict';
import { mkdir, writeFile, rm } from 'node:fs/promises';
import { basename, dirname } from 'node:path';
import { tmpdir } from 'node:os';
import { setTimeout as delay } from 'node:timers/promises';
import { launchBrowser } from '../tests/cdp.mjs';

const delivery = process.argv.includes('--delivery');
const shots = process.argv.includes('--shots');
const pageUrl = new URL(delivery ? '../../../MIGA-24.html' : '../MIGA-1.4.12.html#miga24', import.meta.url);
const output = new URL('../../../previews24/', import.meta.url);
const {page, child, profile} = await launchBrowser();
const selector = key => '[data-r24="' + key + '"]';
const js = JSON.stringify;
let touch = false;
const read = expr => page.eval('(()=>{const r=document.querySelector("#r24"),f=document.querySelector("[data-r24-frame]");return ('+expr+');})()');
const state = async (screen, left) => {
  await page.waitFor('document.querySelector("#r24")?.dataset.screen===' + js(screen), 4000);
  if (left !== undefined) assert.equal(await read('Number(r.dataset.left)'), left, screen + ' unresolved');
  assert.equal(await read('f.scrollWidth<=f.clientWidth+1'),true,screen+' horizontal overflow');
  assert.deepEqual(await read('Array.from(f.querySelectorAll(".rscroll,.rhead,.rfoot,.rpanel,button")).filter(e=>e.scrollWidth>e.clientWidth+2).map(e=>e.className)'),[],screen+' clipped content');
};
async function pending(n){
  assert.equal(await read('Number(r.dataset.pending)'),n);
  assert.equal(await read('f.querySelector("[data-r24=apply]")?.textContent || ""'),n?'Применить ('+n+')':'');
}
async function checkEntries(total,remaining){
  assert.equal(await read('f.querySelector("[data-r24=open]")?.textContent || ""'),total?'Открыть все ('+total+')':'');
  assert.equal(await read('f.querySelector("[data-r24=new]")?.textContent || ""'),remaining?'Открыть новые ('+remaining+')':'');
  assert.ok(await read('!f.querySelector("[data-r24=saved],[data-r24=apply],[data-r24=to-apply],[data-r24=summary]")'));
  assert.doesNotMatch(await read('f.innerText'),/Проверить выбор|Все пересечения решены/);
}
const click = async key => {
  const sel = selector(key);
  const hit = await page.eval('(()=>{const e=document.querySelector('+js(sel)+');if(!e||e.disabled)return false;'+
    'e.scrollIntoView({block:"center",inline:"nearest",behavior:"instant"});const b=e.getBoundingClientRect();'+
    'return b.width>0&&b.height>0&&e.contains(document.elementFromPoint(b.x+b.width/2,b.y+b.height/2));})()');
  assert.ok(hit,'missing, disabled or covered '+key);
  if (!touch) return page.click(sel,{wait:60});
  const box=await read('(()=>{const el=document.querySelector('+js(sel)+');return (el.closest("label")||el).getBoundingClientRect().toJSON()})()');
  if(await read('f.contains(document.querySelector('+js(sel)+'))')) {
    assert.ok(box.height>=47 && box.width>=47,'touch target '+key+': '+box.width+'x'+box.height);
  }
  await page.send('Input.dispatchTouchEvent',{type:'touchStart',touchPoints:[{x:box.x+box.width/2,y:box.y+box.height/2}]});
  await page.send('Input.dispatchTouchEvent',{type:'touchEnd',touchPoints:[]});
  await delay(90);
};
async function setCase(value) {
  await page.eval('(()=>{const s=document.querySelector("#r24-case");s.value='+js(value)+';if(!s.value)throw Error("case");s.dispatchEvent(new Event("change",{bubbles:true}));})()');
  await delay(80);
}
const value = key => read('r.querySelector('+js(selector(key))+').value');
async function choose(key, option){
  const ok=await read('(()=>{const e=r.querySelector('+js(selector(key))+');if(!e||e.disabled||!e.offsetWidth)return false;'+
    'e.value='+js(option)+';if(e.selectedIndex<0)return false;e.dispatchEvent(new Event("change",{bubbles:true}));return true})()');
  assert.ok(ok,'select '+key+' '+option);
  await delay(60);
}
async function selected(count){
  assert.equal(await read('Number(r.dataset.selected)'),count,'marked rows');
}
async function fill(option){
  await choose('bulk-server',option);
  await click('fill');
}
async function capture(name) {
  if (!shots) return;
  await delay(180);
  const clip = await read('(()=>{const b=f.getBoundingClientRect();return {x:b.x+scrollX,y:b.y+scrollY,width:b.width,height:b.height,scale:1};})()');
  assert.ok(clip.width>250 && clip.height>350);
  const shot=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:true,clip});
  await writeFile(new URL(name+'.png',output),Buffer.from(shot.data,'base64'));
}
try {
  if (shots) await mkdir(output,{recursive:true});
  await page.navigate(pageUrl.href);
  await page.waitFor('document.querySelector("[data-r24-frame]")',10000);
  console.log((await page.send('Browser.getVersion')).product);
  for (const platform of ['windows','android']) {
    if (platform==='android') {
      await click('android');
      await page.waitFor('document.querySelector("#r24 .rphone")');
      await page.send('Emulation.setTouchEmulationEnabled',{enabled:true});
      touch=true;
    }
    await click('restart');
    await setCase('base');
    await state('home',3);
    await capture(platform+'-home');
    await click('open');
    await state('list',3);
    assert.equal(await read('Number(r.dataset.rules)'),7);
    assert.ok(await read('!f.querySelector("[data-r24=apply]") && !f.querySelector("[data-r24=to-apply]")'));
    await capture(platform+'-list');
    await selected(0);
    await click('check-0');
    await selected(1);
    await click('check-2');
    await selected(2);
    await choose('server-1','b');
    await state('list',2);
    assert.equal(await value('server-0'),'');
    assert.equal(await value('server-1'),'b');
    await click('all');
    await selected(3);
    await click('none');
    await selected(0);
    assert.equal(await value('server-1'),'b');
    await click('unassigned');
    await selected(2);
    assert.deepEqual(await read('Array.from(r.querySelectorAll("input[type=checkbox]"),e=>e.checked).slice(-3)'),[true,false,true]);
    await choose('bulk-server','a');
    await capture(platform+'-marked');
    await click('fill');
    await state('list',0);
    await click('undo');
    await state('list',2);
    await click('unassigned');
    await fill('a');
    await state('list',0);
    await selected(0);
    assert.deepEqual(await Promise.all([0,1,2].map(i=>value('server-'+i))),['a','b','a']);
    await capture(platform+'-assigned');
    await choose('server-1','');
    await state('list',1);
    await click('restart');
    await click('open');
    await click('all');
    await page.click('#r24-search');
    await page.send('Input.insertText',{text:'google.com'});
    assert.equal(await read('f.querySelectorAll("[data-r24^=row-]").length'),1);
    await selected(0);
    await click('row-0');
    await state('choice',3);
    assert.match(await read('f.innerText'),/accounts\.google\.com/);
    assert.match(await read('f.innerText'),/\*\.google\.com/);
    await capture(platform+'-choice');
    assert.match(await read('f.innerText'),/mail\.google\.com/);
    await click('b');
    await state('list',2);
    assert.equal(await value('server-0'),'b');
    assert.equal(await read('f.querySelector("#r24-search").value'),'google.com');
    assert.doesNotMatch(await read('f.innerText'),/undefined|null/);
    assert.ok(await read('r.querySelector("[data-r24=apply]:enabled")'));
    await click('back');
    await state('home',2);
    await click('plain');
    await state('home',3);
    await click('lists');
    await state('home',2);
    await click('open');
    await click('row-0');
    await click('reset');
    await state('list',3);
    await click('row-1');
    await state('choice',3);
    assert.match(await read('f.innerText'),/11\.0\.0\.96/);
    await capture(platform+'-subnet');
    await click('back');
    await click('all');
    await fill('a');
    await state('list',0);
    assert.equal(await read('f.querySelectorAll("[data-r24=apply]:enabled").length'),1);
    await capture(platform+'-ready');
    await page.click('#r24 .rdraft summary');
    assert.equal(await read('f.querySelectorAll(".rdraft[open] .ritem").length'),3);
    await capture(platform+'-summary');
    await page.click('#r24 .rdraft summary');
    await click('back');
    await state('home',0);
    assert.ok(await read('!f.querySelector("[data-r24=apply]")'));
    await click('open');
    await state('list',0);
    await click('fail');
    await click('apply');
    await state('waiting');
    await state('error');
    await capture(platform+'-error');
    await click('retry');
    await state('success');
    await click('done');
    await state('home',0);
    await checkEntries(3,0);
    assert.match(await read('f.innerText'),/Правил 4/);
    assert.match(await read('f.innerText'),/Правил 3/);
    await capture(platform+'-applied');
    await click('open');
    await state('list',0);
    await pending(0);
    assert.equal(await read('f.querySelector("#r24-filter").value'),'any');
    await capture(platform+'-saved');
    await choose('server-0','b');
    await pending(1);
    await click('apply');
    await state('success');
    await click('done');
    await click('open');
    assert.equal(await value('server-0'),'b');
    await click('row-0');
    await click('reset');
    await pending(1);
    assert.match(await read('f.innerText'), /Будет заблокирован/);
    await click('apply');
    await state('list',1);
    await click('back');
    await state('home',1);
    await checkEntries(3,1);
    await click('restart');
    await click('open');
    await pending(0);
    await choose('server-1','b');
    await pending(1);
    await capture(platform+'-partial');
    await click('all');
    await pending(1);
    await click('fail');
    await click('apply');
    await state('error');
    assert.equal(await read('Number(r.dataset.applied)'),0);
    await click('retry');
    await state('list',2);
    await pending(0);
    assert.equal(await read('Number(r.dataset.applied)'),1);
    await capture(platform+'-partial-applied');
    await click('back');
    await state('home',2);
    await checkEntries(3,2);
    assert.match(await read('f.innerText'), /Заблокирован до назначения сервера · 1/);
    assert.match(await read('f.innerText'), /Сохранится прежний маршрут · 1/);
    await capture(platform+'-mixed');
    await click('new');
    await state('list',2);
    assert.equal(await read('f.querySelector("#r24-filter").value'),'left');
    assert.equal(await read('f.querySelectorAll("[data-r24^=row-]").length'),2);
    assert.ok(await read('!f.querySelector("[data-r24=row-1]")'));
    await capture(platform+'-new');
    await page.click('#r24-search');
    await page.send('Input.insertText',{text:'google.com'});
    await click('back');
    await click('open');
    assert.equal(await read('f.querySelector("#r24-filter").value'),'any');
    assert.equal(await read('f.querySelector("#r24-search").value'),'');
    await capture(platform+'-all');
    assert.deepEqual(await Promise.all([0,1,2].map(i=>value('server-'+i))),['','b','']);
    await choose('server-1','a');
    await pending(1);
    await choose('server-1','b');
    await pending(0);
    await click('unassigned');
    await selected(2);
    await fill('a');
    await pending(2);
    await click('apply');
    await state('success');
    assert.match(await read('f.innerText'),/отдельно/);
    await capture(platform+'-success');
    await click('done');
    await checkEntries(3,0);
    for (const count of [99,100,101,150]) {
      await setCase(String(count));
      await click('open');
      await state('list',count);
      await click(count>100?'visible':'all');
      await selected(Math.min(count,100));
      if(count===101) await capture(platform+'-bulk');
      await fill('a');
      await state('list',Math.max(0,count-100));
      await pending(Math.min(100,count));
      if(count===101){
        await click('apply');
        await state('list',1);
        await pending(0);
        assert.equal(await read('Number(r.dataset.applied)'),100);
      }
    }
    await setCase('101');
    await click('open');
    await click('all');
    await selected(101);
    await click('next');
    await selected(101);
    await click('check-100');
    await selected(100);
    await click('prev');
    await selected(100);
    await click('all');
    await fill('b');
    await state('list',0);
    await click('change');
    await state('list',1);
    await click('row-0');
    await click('b');
    await state('list',0);
    await click('republish');
    await state('list',1);
    assert.match(await read('f.innerText'), /публикаци/);
    await setCase('base');
    await setCase('101');
    await click('open');
    await click('all');
    await choose('bulk-server','b');
    await click('change');
    await state('list',102);
    await selected(0);
    await capture(platform+'-updated');
    await click('all');
    await fill('b');
    await state('list',0);
    await setCase('empty');
    await state('home',0);
    await checkEntries(0,0);
    await setCase('stale');
    await state('home',1);
    await click('open');
    await click('row-0');
    await state('choice',1);
    assert.match(await read('f.innerText'),/устарел|изменилась/);
    await capture(platform+'-stale');
    await setCase('format');
    await state('home',0);
    assert.match(await read('f.innerText'),/Оригинал сохранён/);
    assert.ok(await read('!f.querySelector("[data-r24=apply]:enabled")'));
    await setCase('base');
    await click('theme');
    await click('open');
    await click('row-2');
    await state('choice',3);
    assert.match(await read('f.innerText'),/authentication-service/);
    await capture(platform+'-long');
    await click('theme');
    if(touch){
      await page.eval('document.head.appendChild(document.createElement("style")).textContent="#r24 .rphone{width:320px;height:640px}"');
      await state('choice',3);
      await capture('android-narrow');
      await click('back');
      await state('list',3);
      await capture('android-narrow-list');
      await click('row-0');
      await click('a');
      await state('list',2);
      await click('back');
      await state('home',2);
      await capture('android-narrow-home');
    }
    console.log(platform+' PASS');
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(url=>/^https?:/.test(url)),[]);
} catch(error) {
  console.error(await read('r&&[r.dataset,f?.innerText.slice(0,750),Array.from(r.querySelectorAll("[data-r24]"),e=>e.dataset.r24).slice(0,18)]').catch(()=>null));
  throw error;
} finally {
  await page.close();
  for(let n=0;n<50 && child.exitCode===null;n++) await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
