import {launchBrowser} from '../tests/cdp.mjs';
import {writeFile} from 'node:fs/promises';
import assert from 'node:assert/strict';
const {page,child}=await launchBrowser();
try{
 await page.navigate(new URL(process.argv[2]||'../MIGA-1.4.12.html',import.meta.url).href);
 await page.send('Emulation.setDeviceMetricsOverride',{width:2600,height:3200,deviceScaleFactor:1,mobile:false});
 await page.eval('MigaDesign.win1412.loadScenario("servers-admin-full-dark")');
 await page.click('[data-testid="admin-row-vps-full"] .w1412-sv-admin-open',{wait:60});
 const click=id=>page.click('[data-testid="'+id+'"]',{wait:100});
 await click('admin-open-site');
 for(const name of ['normal','wide']){
  if(name==='wide')await click('caption-max');
  await page.eval('document.querySelector("[data-testid=app-frame]").scrollIntoView({block:"center",inline:"center",behavior:"instant"})');
  await new Promise(resolve=>setTimeout(resolve,350));
  const clip=await page.eval(`(()=>{let e=document.querySelector('[data-testid=app-frame]');e.scrollIntoView({block:'center',inline:'center'});const r=e.getBoundingClientRect();return {x:r.x+scrollX,y:r.y+scrollY,width:r.width,height:r.height,scale:1}})()`);
  const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false,clip});
  await writeFile('verification/miga30/site-'+name+'.png',Buffer.from(data,'base64'));
  const text=await page.eval('document.querySelector(".ds-body").innerText');
  for(const label of ['Модуль сайта · 3.5.0','Обновлений нет','Публикация №116'])assert(text.includes(label),label);
  assert(await page.eval('document.querySelector(".ds-body").scrollWidth<=document.querySelector(".ds-body").clientWidth'));
  console.log(name,clip);
 }
 await click('sv-site-probe-release');
 await page.waitFor('!MigaDesign.win1412.getState().serversAdmin.modal.job');
 assert(await page.eval('!document.querySelector("[data-testid=sv-site-publish]")'));
 await click('sv-site-full');await page.waitFor('!!document.querySelector("[data-testid=sv-site-tab-site]")');
 assert.deepEqual(page.errors,[]);
 console.log('PASS configured QA site, no updates, full settings');
}finally{page.ws.close();child.kill()}
