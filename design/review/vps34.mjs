import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {writeFile,mkdir,rm} from 'node:fs/promises';
import {dirname,basename} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const delivery=process.argv.includes('--delivery');
const file=new URL(delivery?'../../../MIGA-34.html':'../MIGA-1.4.12.html',import.meta.url);
const output=new URL('../../../previews/',import.meta.url);
const {page,child,profile}=await launchBrowser();
let phone=false;
const js=JSON.stringify;
const run=body=>page.eval(`(()=>{
const f=${phone?'document.querySelector("[data-testid=android-frame]")':'null'};
const doc=f?f.contentDocument:document,root=doc.querySelector(f?'#phone-frame':'.w1412-window');
const q=s=>[...doc.querySelectorAll(s)].find(e=>e.getClientRects().length);
${body}})()`);
const text=()=>run('return root?.innerText||""');
async function wait(s) {
  for(let n=0;n<55;n++){if(await run('return !!q('+js(s)+')'))return;await delay(90);}
  throw Error('Missing '+s);
}
async function open(hash) {
  phone=hash.endsWith('android');
  await page.send('Page.navigate',{url:'about:blank'});
  await delay(100);
  await page.navigate(file.href+hash);
  await page.waitFor('document.querySelector("#lab34")?.offsetWidth>0');
  await delay(400);
}
async function click(s) {
  await wait(s);
  const p=await run(`const e=q(${js(s)});if(e.matches(':disabled'))throw Error('disabled '+e.outerHTML.slice(0,100));
    e.scrollIntoView({block:'center',inline:'center',behavior:'instant'});
    const r=e.getBoundingClientRect(),b=f?.getBoundingClientRect(),x=r.left+r.width/2,y=r.top+r.height/2;
    const hit=doc.elementFromPoint(x,y);
    if(!e.contains(hit)&&!e.labels?.[0]?.contains(hit)) throw Error('covered '+e.outerHTML.slice(0,90)+' by '+hit?.outerHTML.slice(0,100));
    return {x:x+(b?.left||0),y:y+(b?.top||0)};`);
  for(const type of ['mousePressed','mouseReleased'])await page.send('Input.dispatchMouseEvent',{type,...p,button:'left',clickCount:1});
  await delay(170);
}
async function select(id,value) {
  await page.eval(`(()=>{const e=document.getElementById(${js(id)});e.value=${js(value)};if(!e.value)throw Error('option '+e.id);e.dispatchEvent(new Event('change',{bubbles:true}));})()`);
  await delay(180);
}
async function shot(name) {
  if(!process.argv.includes('--shots'))return;
  await delay(170);
  const clip=await run(`const b=f?.getBoundingClientRect(),r=root.getBoundingClientRect();
    return {x:r.left+(b?.left||0)+scrollX,y:r.top+(b?.top||0)+scrollY,width:r.width,height:r.height,scale:1}`);
  const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:true,clip});
  await writeFile(new URL((phone?'android-':'windows-')+name+'.png',output),Buffer.from(data,'base64'));
}
const a=id=>'[data-a34="'+id+'"]', c=id=>'[data-c51="'+id+'"]';
try {
  await mkdir(output,{recursive:true});
  console.log((await page.send('Browser.getVersion')).product);
  for(const hash of ['#miga34','#miga34-android']){
    await open(hash);
    await wait(a('admin'));
    await shot('card');
    await select('theme34','dark');
    await shot('dark');
    await select('theme34','light');
    for(const version of ['old','144','149']){
      await select('version34',version);
      await wait(a('admin'));
      for(const access of ['invite','both','ssh']){
        await select('access34',access);
        const body=(await text()).toLowerCase();
        const labels=['Приглашения и настройки','Служба MIGA','Сайт загрузок'].map(x=>body.indexOf(x.toLowerCase()));
        assert(labels[0]>=0&&labels[1]>labels[0]&&labels[2]>labels[1],hash+version+access+' order');
      }
    }
    await click(a('admin'));
    await click(a('tab3'));
    await shot('settings');
    await click(a('tab0'));
    await select('fault34','partial');
    await shot('partial');
    await select('fault34','ok');
    await click(a('back'));
    if(phone){
      await page.click('#large34');
      await delay(180);
      await shot('narrow');
      await page.click('#large34');
      await delay(180);
    }
    await page.click('#list34');
    await delay(250);
    await shot('list');
    console.log(hash,'OK');
  }
  await open('#miga34-driver');
  await wait(c('choose'));
  assert.doesNotMatch(await text(),/Установите его вручную/);
  await shot('default');
  await click(c('choose'));
  await click('input[value="WinpkFilter"]');
  await wait(c('install'));
  await shot('choice');
  await click(c('install'));
  await wait(c('download'));
  await shot('install');
  await click(c('download'));
  await wait(c('allow'));
  await click(c('allow'));
  await wait(c('select'));
  await shot('result');
  await click(c('select'));
  await click(c('save'));
  await shot('saved');
  const prefs=await run("return [...doc.querySelectorAll('.c51 dd')].map(el=>el.textContent)");
  assert.match(prefs[0],/WinDivert/);
  assert.match(prefs[1],/WinpkFilter/);
  for(const [state,re] of Object.entries({signature:/подпись издателя не подтверждена/i,network:/скачать пакет/i,package:/не совпадает/i,denied:/не предоставила права/i,reboot:/перезагруз/i,busy:/занят/i,wait:/отменена/i})){
    await select('driver34',state);
    await click(c('choose'));await click('input[value="WinpkFilter"]');await click(c('install'));await click(c('download'));
    if(state==='wait')await click(c('cancel'));
    if(['denied','reboot'].includes(state))await click(c('allow'));
    await wait(c('test'));
    assert.match(await text(),re);
    if(state==='signature')await shot('signature');
    assert(!(await run("return !!q('[data-c51=allow]')")));
    await click(c('close'));
    console.log(state,'OK');
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^https?:/.test(u)),[]);
  console.log('Driver and offline check OK');
} catch(error) {
  console.error(page.errors.slice(-2), (await text().catch(()=>'' )).slice(-480));
  throw error;
} finally {
  await page.close();
  for(let n=0;n<50&&child.exitCode===null;n++)await delay(100);
  if(child.exitCode!==null&&dirname(profile)===tmpdir()&&/^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))await rm(profile,{recursive:true,force:true,maxRetries:3});
}
