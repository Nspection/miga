// Run with Node 22+. Checks the public UI via clicks, without injecting model state.
import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm} from 'node:fs/promises';
import {basename, dirname} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const {page, child, profile} = await launchBrowser();
const sel = id => '[data-testid="'+id+'"]';
const click = id => page.click(sel(id),{wait:90});
const probe = (selector) => page.eval(`(() => {
  const e=document.querySelector(${JSON.stringify(selector)});
  if (!e) return null;
  const f=(document.querySelector('[data-testid="app-frame"]')||document.body).getBoundingClientRect();
  const b=e.getBoundingClientRect();
  const r=[b.x-f.x,b.y-f.y,b.width,b.height].map(Math.round);
  const hits=[.05,.5,.95].every(i=>e.contains(document.elementFromPoint(b.x+b.width*i,b.y+b.height/2)));
  return {r,hits,text:e.innerText?.trim().slice(0,80)};
})()`);
async function check(label,fn){
  try {await fn(); console.log('PASS',label)}
  catch(e){process.exitCode=1; console.log('OPEN',label,e.message)}
}
async function screen(id){
  await page.navigate(new URL('../index.html',import.meta.url).href);
  await delay(200);
  await click('nav-tunnel');
  await click('nav-'+id);
  if(id==='servers'){
    for (const back of ['admin-back','admin-card-back'])
      if (await probe(sel(back))) await click(back);
  }
}
async function menu(kind){
  await screen('servers');
  await click('servers-tab-'+kind);
  await page.click('[data-testid^="'+kind+'-row-menu-"]',{wait:90});
  const box=await probe('[role=menu]');
  assert.ok(box?.hits, 'Меню перекрыто или обрезано '+JSON.stringify(box));
  console.log(kind,box.r);
  const anchor=await probe('[data-testid^="'+kind+'-row-menu-"]');
  const [x,y,w,h]=box.r;
  assert.ok(Math.abs(x-anchor.r[0])<=3 && Math.abs(y-anchor.r[1]-anchor.r[3])<=3,'Меню смещено относительно кнопки');
  assert.ok(w>300 && h>=130,'Размеры меню меньше образца');
  await page.key('Escape','Escape');
  assert.ok(!(await probe('[role=menu]'))?.hits);
}
try {
  await page.send('Emulation.setDeviceMetricsOverride',{width:2000,height:1250,deviceScaleFactor:1,mobile:false});
  await check('Администрирование',async()=>{
    await screen('servers');
    await click('servers-tab-admin');
    assert.ok((await probe(sel('servers-back-to-my-servers')))?.hits,'Кнопка Назад');
    const row=await probe('[data-testid^="admin-row-menu-"]');
    assert.ok(row?.hits,'Строка сервера');
    console.log('admin-row-menu',row.r);
    assert.ok(row.r.every((v,i)=>Math.abs(v-[879,246,48,36][i])<=3),'Геометрия первой кнопки');
  });
  for (const kind of ['admin','vpn']) await check('Меню '+kind,()=>menu(kind));
  await check('Поделиться',async()=>{
    await screen('servers'); await click('servers-tab-vpn');
    await page.click('[data-testid^="vpn-row-share-"]',{wait:100});
    const modal=await probe(sel('sv-dialog'));
    assert.ok(modal,'Окно доступа');
    console.log('share',modal.r);
    assert.ok(Math.abs(modal.r[2]-726)<30 && Math.abs(modal.r[3]-160)<12,'Размеры окна');
    for (const id of ['sv-share-qr-button','sv-share-copy','sv-share-save','sv-modal-cancel'])
      assert.ok((await probe(sel(id)))?.hits,id);
  });
  for (const [id,labels] of Object.entries({
    routes:['Поиск','Из каталога','Создать','Скрыть отключённые'],
    preferences:['Служба MigaClient','Версия и обновления','Протокол','Диагностика'],
    exchange:['Импорт','Экспорт']
  })) await check(id,async()=>{
    await screen(id);
    const text=await page.eval('document.querySelector(\'[data-testid="app-frame"]\').innerText');
    assert.ok(!/вне среза|не входит в контрольный|заглушк/i.test(text),'Показана заглушка');
    for(const label of labels)assert.ok(text.includes(label),label);
  });
  await check('Android',async()=>{
    await click('platform-android');
    const frame=await probe(sel('android-frame'));
    assert.ok(frame && frame.r[2]>=360 && frame.r[3]>=500,'Android отсутствует или обрезан');
    const tree=await page.send('Page.getFrameTree');
    assert.ok(tree.frameTree.childFrames?.some(f=>f.frame.url.endsWith('/android/index.html')),'Android не загружен');
  });
  await check('Нет ошибок и внешних запросов',async()=>{
    assert.equal(page.errors.length,0);
    assert.equal(page.requestUrls.filter(url=>/^https?:/.test(url)).length,0);
  });
} finally {
  await page.close();
  for(let i=0; i<50 && child.exitCode===null;i++)await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
