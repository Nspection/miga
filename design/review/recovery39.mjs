import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm,mkdtemp,writeFile} from 'node:fs/promises';
import {basename,dirname,join} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const {page,child,profile}=await launchBrowser();
const dir=await mkdtemp(join(tmpdir(),'miga39-'));
console.log(dir);
try {
  await page.navigate(new URL('../MIGA-1.4.12.html',import.meta.url).href);
  await page.send('Emulation.setDeviceMetricsOverride',{width:1700,height:1900,deviceScaleFactor:1,mobile:false});
  await page.waitFor('!!window.access37 && !!document.querySelector("iframe").contentWindow.miga37',10000);
  for(const platform of ['Windows','Android']){
    const phone=platform==='Android';
    await page.eval('platform'+platform+'.click()');
    const run=code=>page.eval(`(()=>{const frame=${phone?'document.querySelector("iframe")':'null'},d=frame?.contentDocument||document,q=s=>d.querySelector(s),root=q(frame?'#phone-frame':'[data-testid=app-frame]');${code}})()`);
    const open=(view,fault='')=>run(`view37.value='${view}';fault37.value='${fault}';open37.click()`);
    const has=async re=>assert.match(await run('return root.innerText'),re);
    const click=(win,android=win)=>run(`const el=q('${phone?'[data-act="'+android+'"]':'[data-do37="'+win+'"]'}');if(!el||el.disabled)throw Error(root.innerText);el.click()`);
    const shot=async name=>{
      await delay(150);
      const clip=await run('const b=root.getBoundingClientRect(),f=frame?.getBoundingClientRect();return {x:b.x+(f?.x||0),y:b.y+(f?.y||0),width:b.width,height:b.height,scale:1}');
      const {data}=await page.send('Page.captureScreenshot',{format:'png',clip,captureBeyondViewport:true});
      await writeFile(join(dir,platform+'-'+name+'.png'),Buffer.from(data,'base64'));
    };
    for(const view of ['mirror','devices']){
      await open(view,'peer39');
      if(view==='mirror') await run('q("[data-transit-row]").click()');
      await click('remove39');
      await shot(view+'-confirm');
      await click('no','closeModal');
      await click('remove39');
      await click('yes','apply39');
      await has(/автоматически/);
      await shot(view+'-local');
      await run('fault37.value="";fault37.onchange()');
      await has(/Синхронизация завершена/);
      await shot(view+'-done');
    }
    await open('mirror','transit391');
    await shot('numbers');
    await open('mirror','stats');
    await has(/Нет данных/);
    assert.doesNotMatch(await run('return root.innerText'),/Обслуживание|Обновить активность|Транзит [013]/);
    await shot('stats');
    if(!phone){
      await click('limit');await has(/Свернуть/);await click('limit');
      await has(/Настроить/);
    }
    if(!phone) for (const width of [430,760]) for(const zoom of [1,1.25,1.5]){
      assert.ok(await run(`const box=q(".a39-summary");box.style.width="${width/zoom}px";box.style.zoom=${zoom};
        const a=box.querySelector('[data-do37=refresh]').getBoundingClientRect(),b=q(".a37-stats").getBoundingClientRect();
        const c=box.querySelector('[data-do37=create]').getBoundingClientRect();
        return Math.abs(c.top-a.top)<1 && c.right<a.left && box.scrollWidth<=box.clientWidth+1&&(b.left-a.right>=12||b.top-a.bottom>=6)`));
    }
    await open('devices','twins39');
    await has(/10.8.0.12/);
    await run(`q(frame?'[data-act=confirm37][data-op=revoke][data-i="1"]':'[data-do37="drop:2"]').click()`);
    await has(/Windows · №2 · 10.8.0.12/);
    await click('no','closeModal');
    await open('admin','empty39');
    await has(/Пока нет приглашений/);
    const create=async(name,fault='')=>{
      await open('create',fault);
      await run(`const e=q(frame?'[data-focus=access37-name]':'[data-field37=name]');e.value=${JSON.stringify(name)};e.dispatchEvent(new d.defaultView.Event("input",{bubbles:true}))`);
      await click('issue','adminSaveInvite');
    };
    for(const n of [255,256,257]){
      await create('Я'.repeat(127)+'A'.repeat(n-254));
      if(n===257)await has(/256 байт/);
      else assert.ok(await run('return !!q(frame?".modal-layer":"[data-page37=export]")'));
    }
    for(const [fault,re] of [['failed39',/резервирования/],['cert39',/сертификата/],['clock39',/время серверов/],['changed39',/ключ сервера/]]){
      await create('Тест',fault);
      await has(re);
      assert.equal(await run('return q(frame?"[data-focus=access37-name]":"[data-field37=name]").value'),'Тест');
    }
    await create('Мария','failed39');
    await shot('failed');
    await create('Лена','wait39');
    await shot('checking');
    await has(/Проверяем/);
    await click('stop39');
    await has(/остановлена/);
    await create('Денис','erased39');
    await click('renew39');await click('yes','apply39');
    assert.ok(await run('return !!q(frame?".modal-layer":"[data-page37=export]")'));
    await create('Мария','pending39');
    await has(/зарезервированы/);
    await shot('pending');
    await click('undo','undo39');await click('yes','apply39');
    await create('Работа','lost39');
    await has(/Сверяем/);
    await delay(2200);
    assert.ok(await run('return !!q(frame?".modal-layer":"[data-page37=export]")'));
    assert.deepEqual(page.errors,[]);
    console.log(platform,'PASS');
  }
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++)await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
