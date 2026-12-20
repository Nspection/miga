import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm,mkdtemp,writeFile} from 'node:fs/promises';
import {basename,dirname,join} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const {page,child,profile}=await launchBrowser();
const dir=await mkdtemp(join(tmpdir(),'miga41-'));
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
    const choose=(view,fault='',theme='light')=>run(`theme37.value='${theme}';view37.value='${view}';fault37.value='${fault}';open37.click()`);
    const fault=value=>run(`fault37.value='${value}';fault37.onchange()`);
    const hit=key=>run(`const b=q('[data-flow="${key}"]');if(!b||b.disabled)throw Error('${key} '+q('#flow41')?.innerText);b.click()`);
    const see=async re=>assert.match(await run('return q("#flow41")?.innerText||"absent"'),re);
    await open('create');
    const fill=(name,value)=>run(`const e=q(frame?'[data-focus=access37-${name}]':'[data-field37=${name}]');e.value='${value}';e.dispatchEvent(new d.defaultView.Event('input',{bubbles:true}));e.dispatchEvent(new d.defaultView.Event('change',{bubbles:true}))`);
    await fill('name','Личный');
    await click('expand','toggle37');
    await fill('protocol',phone?'AmneziaWG 3.1':'2');
    await click('issue','adminSaveInvite');
    await delay(180);
    await see(/Личный/);
    await hit('awg');await see(/AmneziaWG 3.1/);
    await hit('close');
    for(const view of ['plain41','share41']){
      await choose(view,view==='share41'?'deny41':'');
      assert.equal(await run('return !!q("[data-flow=awg]")'),false);
    }
    await choose('share41');
    await see(/MIGA/);await shot('invite');
    await hit('awg');await shot('menu');
    await hit('file');await see(/Проверяем/);await delay(700);
    await shot('save');await hit('cancel');await hit('text');await see(/ID 104/);await shot('text');
    await fault('clip41');await hit('copy');await see(/Буфер/);
    await hit('cancel');await fault('qr');await hit('qr');await see(/не помещается/);
    await fault('offline41');await hit('qr');await see(/Актуальность/);await shot('offline');
    await hit('miga');await hit('awg');await hit('close');await shot('exit');await hit('cancel');
    await fault('file');await hit('file');await hit('save');await see(/неполным/);
    await fault('');await hit('save');await see(/Сохранено/);await hit('close');await see(/ID 104/);
    await hit('replace');await hit('yes');await see(/ключ 2/);await fault('revoke41');await see(/отозвано/);
    await choose('direct41','','dark');await hit('awg');await shot('dark');await choose('direct41','large41','dark');await hit('awg');await shot('large');
    await hit('text');await delay(700);await see(/DEMO/);await hit('cancel');await hit('card');await hit('revoke');await hit('yes');await see(/Нет устройств/);
    await choose('share41','lost41');await hit('awg');await hit('qr');await delay(700);await see(/неизвестен/);await shot('unknown');
    await fault('');await hit('check');await delay(700);await see(/утеряна/);
    for(const view of ['stats41','mirror41']){
      await choose(view,'stats','dark');await has(/Нет данных/);await shot(view+'-empty');
      await fault('zero41');await has(/0 \/ 5/);await fault('two41');await has(/2 \/ 5/);
      await fault('common41');await has(/1 \/ 5 · общий/);await shot(view);
      await run("if(frame){q('[data-act=adminTabMenu]').click();q('[data-act=adminTab][data-index=\"1\"]').click()}else q('[data-testid=admin-tab-sessions]').click()");
      await has(/Дом|Алексей/);
      await shot(view+'-sessions');

    }
    await choose('stats41','direct20');await has(/2.0/);
    await choose('stats41','mixed41');await has(/Работа/);
    await choose('card41');await shot('device');
    for(const f of ['pause','ip41','expired','capacity','transit','port41']) {
      await fault(f);await see(/приостановлено|IP-адресов|истёк|Лимит VPS|Лимит зеркала|Порт изменился/);
    }
    await choose('share41');await hit('awg');await hit('qr');await delay(700);await see(/ID 104/);await shot('qr');
    await hit('cancel');await hit('close');await hit('received');await see(/Устройства/);
    await choose('retry41');await shot('retry');await fault('timeout41');await hit('retry');await delay(700);await see(/вовремя/);await fault('ssh41');await hit('retry');await delay(700);await see(/отпечаток/);
    await fault('');await hit('retry');await see(/Проверяем/);await shot('waiting');await delay(700);await has(/Управление сервером/);
    await shot('restored');

    assert.deepEqual(page.errors,[]);
    console.log(platform,'PASS');
  }
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++)await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
