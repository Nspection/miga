import assert from 'node:assert/strict';
import {mkdir,mkdtemp,rm,writeFile} from 'node:fs/promises';
import {fileURLToPath} from 'node:url';
import {setTimeout as delay} from 'node:timers/promises';
import {CdpPage,launchBrowser} from '../tests/cdp.mjs';
import {spawn} from 'node:child_process';
import {join} from 'node:path';

const output=new URL('../../../previews/',import.meta.url);
await mkdir(output,{recursive:true});
async function launchPipe() {
  const profile=await mkdtemp(join(fileURLToPath(new URL('../',output)),'miga45-cdp-'));
  const executable=process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe';
  const child=spawn(executable,['--headless=new','--disable-gpu','--no-first-run',
    '--disable-background-networking','--remote-debugging-pipe','--window-size=1700,1400',
    '--user-data-dir='+profile,'about:blank'],{windowsHide:true,stdio:['ignore','ignore','ignore','pipe','pipe']});
  const page=new CdpPage();
  let buffer='', sessionId;
  child.stdio[4].setEncoding('utf8');
  child.stdio[4].on('data',data=>{
    const chunks=(buffer+data).split('\0');
    buffer=chunks.pop();
    for(const raw of chunks){
      const message=JSON.parse(raw);
      if(message.id){
        const request=page.pending.get(message.id);
        page.pending.delete(message.id);
        if(message.error) request?.reject(new Error(message.error.message));
        else request?.resolve(message.result);
      } else if(message.method==='Runtime.exceptionThrown'){
        page.errors.push(message.params.exceptionDetails.exception?.description);
      } else if(message.method==='Network.requestWillBeSent'){
        page.requestUrls.push(message.params.request.url);
      }
    }
  });
  page.send=(method,params={})=>new Promise((resolve,reject)=>{
    const id=++page.id;
    page.pending.set(id,{resolve,reject});
    child.stdio[3].write(JSON.stringify({id,method,params,
      ...(/^(Target|Browser)\./.test(method)?{}:{sessionId})})+'\0');
  });
  const {targetInfos}=await page.send('Target.getTargets');
  const targetId=targetInfos.find(info=>info.type==='page').targetId;
  ({sessionId}=await page.send('Target.attachToTarget',{targetId,flatten:true}));
  for(const domain of ['Runtime','Page','Network']) await page.send(domain+'.enable');
  await page.send('Emulation.setDeviceMetricsOverride',{width:1700,height:1400,deviceScaleFactor:1,mobile:false});
  return {page,child,profile};
}
const {page,child,profile}=await (process.argv.includes('--local-pipe')?launchPipe():launchBrowser());
try {
  for(const platform of ['windows','android']){
    const phone=platform==='android';
    const frame='document.querySelector("[data-testid=android-frame]")';
    const context=`const f=${phone?frame:'null'},d=f?.contentDocument||document,q=s=>d.querySelector(s);
      const root=q(f?'#phone-frame':'[data-testid=app-frame]');`;
    const run=code=>page.eval(`(()=>{${context}${code}})()`);
    const text=()=>run('return root?.innerText||""');
    const see=async re=>assert.match(await text(),re);
    const host=code=>page.eval(code);
    const condition=async value=>host(`condition45.value=${JSON.stringify(value)};condition45.dispatchEvent(new Event("change"))`);
    const reset=async value=>{await condition(value);await host('open45.click()');await see(/Управление сервером/);};
    const controls=phone?{
      remove:'[data-act=remove45]',yes:'[data-act=applyRemove45]',cancel:'[data-act=closeModal]',
      back:'[data-act=adminInviteBack]',refresh:'[data-act=adminRefreshClients]'
    }:{
      remove:'[data-do37=delete45]',yes:'[data-do37=yes]',cancel:'[data-do37=no]',
      back:'[data-do37=list]',refresh:'[data-do37=refresh]'
    };
    const row=id=>phone?`[data-act=adminEditInvite][data-id="${id}"]`:`[data-do37="open:${id}"]`;
    const click=async selector=>{
      for(let trial=0;trial<20;trial++) {
        if (await run(`const target=q(${JSON.stringify(selector)});return Boolean(target&&!target.disabled)`)) break;
        await delay(100);
      }
      const point=await run(`const e=q(${JSON.stringify(selector)});if(!e||e.disabled)throw Error(${JSON.stringify(selector)}+' '+root.innerText);
        e.scrollIntoView({block:'center'}); const r=e.getBoundingClientRect(), b=f?.getBoundingClientRect();
        return {x:r.x+r.width/2+(b?.x||0),y:r.y+r.height/2+(b?.y||0)};`);
      for(const type of ['mousePressed','mouseReleased']) await page.send('Input.dispatchMouseEvent',{type,...point,button:'left',clickCount:1});
    };
    const hit=name=>click(controls[name]);
    const remove=async id=>{await click(row(id));await hit('remove');await hit('yes');};
    const wait=async re=>{
      for(let trial=0;trial<35;trial++) {
        if(re.test(await text())) return;
        await delay(100);
      }
      assert.deepEqual(page.errors,[]);
      await see(re);
    };
    const exists=selector=>run(`return Boolean(q(${JSON.stringify(selector)}));`);
    const shot=async name=>{
      await delay(120);
      if (['03-success','04-offline','05-mirror-wait','06-legacy'].includes(name)) {
        const expected={
          '03-success':'Приглашение удалено','04-offline':'Ждём связи',
          '05-mirror-wait':'Доступ закрыт','06-legacy':'Версия сервера'
        }[name];
        const visible=await run(`const item=[...root.querySelectorAll('p')].find(p=>p.innerText.includes(${JSON.stringify(expected)}));
          if(!item) return false; const b=item.getBoundingClientRect();
          const view=item.closest('.scroll,.a39-list,.a37-panel')?.getBoundingClientRect()??root.getBoundingClientRect();
          return b.height>0&&b.top>=view.top&&b.bottom<=view.bottom;`);
        assert.equal(visible,true,name+' — статус виден без прокрутки');
      }
      const clip=await run('const r=root.getBoundingClientRect(),b=f?.getBoundingClientRect();return {x:r.x+(b?.x||0)+scrollX,y:r.y+(b?.y||0)+scrollY,width:r.width,height:r.height,scale:1}');
      const {data}=await page.send('Page.captureScreenshot',{format:'png',clip,captureBeyondViewport:true});
      await writeFile(new URL(platform+'-'+name+'.png',output),Buffer.from(data,'base64'));
    };
    await page.navigate(new URL('../MIGA-1.4.12.html#miga45'+(phone?'-android':''),import.meta.url).href);
    await page.waitFor('!!window.access37 && !!document.querySelector("iframe").contentWindow.miga37');
    await wait(/Планшет для чтения/);
    const browser=await page.send('Browser.getVersion');
    await shot('01-list');
    await click(row(101));
    await hit('remove');
    await see(/Удалить приглашение\?|Повторный вход/);
    await shot('02-confirm');
    await hit('cancel');
    assert.equal(await exists(controls.yes),false);
    await hit('back');
    assert.equal(await exists(row(101)),true);
    await click(row(101));
    await hit('remove');
    await hit('yes');
    await see(/Удаляем приглашение/);
    await wait(/Приглашение удалено/);
    assert.equal(await exists(row(101)),false);
    await shot('03-success');
    console.log(platform,'PASS: отмена, ожидание, подтверждённое удаление');

    await reset('offline');
    await remove(102);
    await wait(/Ждём связи/);
    await hit('back');
    assert.equal(await exists(row(102)),true);
    await hit('refresh');
    await see(/Ждём связи/);
    await host('restart45.click()');
    await see(/Ждём связи/);
    await shot('04-offline');
    await condition('');
    await wait(/Приглашение удалено/);
    assert.equal(await exists(row(102)),false);
    assert.equal(await exists(row(104)),true);
    console.log(platform,'PASS: нет связи, обновление, перезапуск и автоматическое восстановление');

    await reset('partial');
    await remove(103);
    await wait(/Доступ закрыт на основном сервере/);
    assert.equal(await exists(row(103)),false);
    await click(row(104));
    await hit('back');
    await host('restart45.click()');
    await see(/Доступ закрыт на основном сервере/);
    await shot('05-mirror-wait');
    await condition('');
    await wait(/Приглашение удалено/);
    assert.doesNotMatch(await text(),/Ждём подтверждения очистки/);
    console.log(platform,'PASS: частичный результат зеркала, смена карточки и автоматическая очистка');

    for(const [fault,message,auto] of [
      ['denied',/Недостаточно прав/,true],['conflict',/Приглашение изменилось/,false],
      ['legacy',/Версия сервера не поддерживает/,true],['lost',/Сверяем результат/,true]
    ]){
      await reset(fault);
      await remove(101);
      await wait(message);
      if(fault==='legacy') await shot('06-legacy');
      assert.equal(await exists(controls.remove),true);
      if(fault!=='lost') await condition('');
      if (!auto) {
        await hit('back');
        await hit('refresh');
        await remove(101);
      }
      await wait(/Приглашение удалено/);
      assert.equal(await exists(row(101)),false);
    }
    console.log(platform,'PASS: права, конфликт, сервер 1.4.7, потеря ответа');

    await reset('');
    for(const id of [101,102,103,104,105,106,107]){
      await remove(id);
      await wait(/Приглашение удалено/);
      assert.equal(await exists(row(id)),false);
    }
    await see(/Пока нет приглашений/);
    assert.doesNotMatch(await text(),/Проверить исход/);
    await shot('07-empty');
    assert.deepEqual(page.errors,[]);
    assert.deepEqual(page.requestUrls.filter(url=>/^https?:/.test(url)),[]);
    console.log(platform,'PASS: семь типов записей, пустой список, автономный HTML',browser.product);
  }
} finally {
  await page.close();
  if(child.exitCode===null) child.kill();
  await delay(300);
  await rm(profile,{recursive:true,force:true,maxRetries:3,retryDelay:250});
}
