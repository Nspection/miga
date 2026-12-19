import {launchBrowser} from './cdp.mjs';
import assert from 'node:assert/strict';
import {fileURLToPath} from 'node:url';
import {writeFile} from 'node:fs/promises';
import {setTimeout as delay} from 'node:timers/promises';
const {page,child}=await launchBrowser();
const click=id=>page.click('[data-testid="'+id+'"]',{wait:80});
const out=fileURLToPath(new URL('../verification/miga30/',import.meta.url));
try {
 await page.navigate(new URL(process.argv[2]||'../index.html',import.meta.url).href);
 await page.send('Emulation.setDeviceMetricsOverride',{width:1700,height:1600,deviceScaleFactor:1,mobile:false});
 await page.eval('MigaDesign.win1412.loadScenario("servers-dark")');
 await click('sv-add-server-button');
 await page.send('Page.setInterceptFileChooserDialog',{enabled:true});
 for (const data of ['cancel','invalid','valid']){
   page.events.length=0;
   await click('sv-add-file');
   assert(page.events.some(e=>e.method==='Page.fileChooserOpened'));
   assert(!await page.eval('!!document.querySelector("[data-testid=sv-invite-text]")'));
   await page.eval(`(()=>{const input=document.querySelector('body > input[type=file]');
    if ('${data}'==='cancel') return input.dispatchEvent(new Event('cancel'));
    const dt=new DataTransfer();
    const data='${data}'==='valid'?MigaDesign.win1412servers.sampleInvitation('file',MigaDesign.win1412.getState()):'invalid';
    dt.items.add(new File([data],'demo.miga'));input.files=dt.files;input.dispatchEvent(new Event('change'));})()`);
   await delay(120);
   if(data==='invalid')assert(await page.eval('!!document.querySelector("[data-testid=sv-dialog-error]")'));
 }
 assert(await page.eval('!!document.querySelector("[data-dialog-type=invitation-confirm]")'));
 await click('sv-modal-cancel');
 await click('sv-add-server-button');await click('sv-add-text');
 assert(await page.eval('!!document.querySelector("[data-testid=sv-invite-text]")'));
 await click('sv-add-back');await click('sv-add-new');
 const clip=await page.eval(`(()=>{const e=document.querySelector('[data-testid=app-frame]');e.scrollIntoView({block:'center',inline:'center'});const r=e.getBoundingClientRect();return {x:r.x+scrollX,y:r.y+scrollY,width:r.width,height:r.height,scale:1}})()`);
 const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false,clip});
 await writeFile(out+'ssh-add.png',Buffer.from(data,'base64'));
 const positions=await page.eval('Array.from(document.querySelectorAll(".w1412-ssh-add .w1412-sv-form-grid input"),x=>x.getBoundingClientRect().top)');
 assert.equal(positions.length,4);assert.equal(new Set(positions).size,1);
 await click('sv-draft-remember');
 assert.equal(await page.eval('MigaDesign.win1412.getState().serversAdmin.draft.saveSshPassword'),true);
 await click('sv-draft-remember');
 assert.equal(await page.eval('MigaDesign.win1412.getState().serversAdmin.draft.saveSshPassword'),false);
 await click('sv-admin-save');
 assert(await page.eval('!!document.querySelector("[data-testid=tunnel-alert-message]")'));
 assert.deepEqual(page.errors,[]);
 console.log('PASS native chooser event, cancel, invalid, valid invitation confirmation, text, SSH layout, remember toggle, validation');
}finally{page.ws.close();child.kill()}
