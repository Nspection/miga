import assert from 'node:assert/strict';
import { mkdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { basename, dirname } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { launchBrowser } from '../tests/cdp.mjs';

const output = new URL('../../../previews42/', import.meta.url);
const shots = process.argv.includes('--shots');
const file = process.argv.includes('--delivery') ? '../../..' + '/MIGA-42.html' : '../MIGA-1.4.12.html';
const {page,child,profile} = await launchBrowser();
const str = JSON.stringify;
const select = (id,value) => page.eval(`(() => {
  const el=document.getElementById(${str(id)});
  el.value=${str(value)};
  if(el.value!==${str(value)}) throw Error('Unknown choice');
  el.dispatchEvent(new Event('change',{bubbles:true}));
})()`);
const condition = value => select('condition42', value);
const view = value => select('view42', value);
try {
  if (shots) await mkdir(output,{recursive:true});
  const address = new URL(file,import.meta.url).href;
  await page.navigate(address + (file.startsWith('../../../')?'':'#miga42'));
  await page.waitFor('document.body.classList.contains("focus42")',10000);
  console.log((await page.send('Browser.getVersion')).product);
  for (const phone of [false,true]) {
    if (phone && process.argv.includes('--windows')) break;
    const name=phone?'android':'windows';
    const context=`const f=${phone?'document.querySelector("[data-testid=android-frame]")':'null'};
      const doc=f?f.contentDocument:document, q=s=>doc.querySelector(s),
      root=q(f?'#phone-frame':'[data-testid=app-frame]'),
      item=n=>q('[data-testid="transit42-'+n+'"]');`;
    const run=body=>page.eval(`(()=>{${context}${body}})()`);
    const read=key=>run(`return (${key?'item('+str(key)+')':'root'})?.innerText||""`);
    const wait=async (key,re=/./) => {
      for(let i=0;i<45;i++) {
        if(await run(`return !!item(${str(key)})`) && re.test(await read(key))) return;
        await delay(80);
      }
      throw Error(name+' missing '+key+' '+re+' '+(await read()).slice(0,650));
    };
    const click=async key=>{
      const point=await run(`const e=item(${str(key)});
        if(!e || e.matches(':disabled')) throw Error('not actionable '+${str(key)});
        e.scrollIntoView({block:'center',inline:'center',behavior:'instant'});
        const r=e.getBoundingClientRect(), x=r.x+r.width/2,y=r.y+r.height/2;
        if(!e.contains(doc.elementFromPoint(x,y))) throw Error('covered '+${str(key)});
        const b=f?.getBoundingClientRect();
        return {x:x+(b?.left||0),y:y+(b?.top||0)};`);
      for (const type of ['mousePressed','mouseReleased'])
        await page.send('Input.dispatchMouseEvent',{type,...point,button:'left',clickCount:1});
      await delay(110);
    };
    const choose=mode=>run(`const el=item('mode');
      if(!el || el.matches(':disabled') || !el.querySelector('option[value="${mode}"]:enabled')) throw Error('mode unavailable');
      el.value='${mode}'; el.dispatchEvent(new doc.defaultView.Event('change',{bubbles:true}));`);
    const capture=async suffix=>{
      if(!shots) return;
      await delay(150);
      const clip=await run(`const b=f?.getBoundingClientRect(),r=root.getBoundingClientRect();
        return {x:r.left+(b?.left||0)+scrollX,y:r.top+(b?.top||0)+scrollY,width:r.width,height:r.height,scale:1}`);
      const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:true,clip});
      await writeFile(new URL(name+'-'+suffix+'.png',output),Buffer.from(data,'base64'));
    };
    if (phone) await page.click('#android42',{wait:250});
    await wait('server-hop',/MIGA 3\.0/);
    assert.match(await read('device-hop'),/Устройство → Зеркало/);
    assert.match(await read('server-hop'),/Зеркало → Сервер/);
    await capture('details');
    for (const [value,re] of Object.entries({
      'no-miga':/H3/,h2:/H2/,tls:/TLS 1\.3/,offline:/Нет связи/,recovering:/Восстановление/,
      connecting:/Подключение/,'no-data':/Нет данных/,stale:/Устарели/,paused:/паузе/,
      denied:/Доступ закрыт/,legacy:/TLS 1\.3/,'https-unconfigured':/не настроен/
    })) {
      await condition(value);
      await wait('server-hop',re);
      if(value==='h2') await capture('reserve');
      if(['stale','no-data','offline'].includes(value)) assert.doesNotMatch(await read('server-hop'),/\d+ мс|\d+ %/);
    }
    await condition('device-offline');
    await wait('device-hop',/Нет связи/);
    await condition('');
    await wait('server-hop',/восстановление связи/i);
    await view('list');
    await wait('route');
    await capture('list');
    await click('route');
    await wait('mode',/Автоматически/);
    assert.deepEqual(await run('return Array.from(item("mode").options,o=>o.value)'),['auto','miga','https','tls']);
    assert.equal(await read('path'),'Зеркало Finland → Сервер NewYork');
    await run('item("mode").scrollIntoView({block:"center"})');
    await capture('edit');
    await click('details');
    await wait('server-hop');
    await view('create');
    await wait('advanced');
    assert.equal(await run('return !!item("mode")'),false);
    await click('advanced');
    assert.equal(await run('return !!item("path")'),false);
    await run(`const input=q(f?'[data-focus=access37-name]':'[data-field37=name]');
      input.value='Стенд 42';
      input.dispatchEvent(new doc.defaultView.Event('input',{bubbles:true}));
      if(f) q('mirror-picker[mode=issue]').shadowRoot.querySelector('#toggle').click();
      else q('[data-do37=mirror]').click();`);
    await delay(150);
    await run(`if(f) {
      const menu=q('mirror-picker[mode=issue]').shadowRoot;
      menu.querySelector('input').click();
      menu.querySelector('#list button').click();
    } else {
      q('#a37-query').click();
      q('[data-do37="via:1"]').click();
    }`);
    await wait('mode',/Автоматически/);
    assert.equal(await run('return item("mode").value'),'auto');
    assert.equal(await read('path'),'Зеркало Finland → Сервер NewYork');
    await run('item("mode").scrollIntoView({block:"center"})');
    await capture('create');
    await click('save');
    await delay(850);
    assert.match(await read(),/Стенд 42/);
    assert.equal(await run('return !!item("mode")'),false);
    await view('list');
    await click('legacy-route');
    assert.equal(await run('return item("mode").value'),'tls');
    await page.click('#open42',{wait:150});
    await click('route');
    await choose('miga');
    await click('save');
    await delay(800);
    await click('route');
    assert.equal(await run('return item("mode").value'),'miga');
    await condition('no-miga');
    await click('details');
    await wait('server-hop',/Нет связи/);
    assert.doesNotMatch(await read('server-hop'),/Работа на резерве/);
    for(const error of ['management','lost','partial','conflict']) {
      await condition(error);
      await view('list');
      await wait('route');
      await click('route');
      await choose('https');
      await click('save');
      await wait('status',/Проверяем/);
      await wait('retry');
      await capture(error);
      await condition('');
      await click('retry');
      await delay(750);
      assert.doesNotMatch(await read('status'),/Пока подтвердил|Ответ сервера потерян|Управление через новый протокол недоступно/);
    }
    await condition('read-only');
    await view('list');
    await click('route');
    assert.equal(await run('return !item("mode") || item("mode").matches(":disabled")'),true);
    await condition('');
    await view('details');
    await select('theme42','light');
    await wait('server-hop');
    await capture('light');
    await select('theme42','dark');
    console.log(name,'PASS');
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^https?:/.test(u)),[]);
} catch(error) {
  console.error(page.errors.slice(-3));
  throw error;
} finally {
  await page.close();
  for(let n=0;n<50 && child.exitCode===null;n++) await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
