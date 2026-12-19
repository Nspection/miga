import { launchBrowser } from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const {page, child, profile}=await launchBrowser();
try {
  const url=new URL('../MIGA-1.4.12.html',import.meta.url).href;
  await page.navigate(url);
  await page.send('Emulation.setFocusEmulationEnabled',{enabled:true});
  await page.send('Emulation.setDeviceMetricsOverride',{width:1700,height:1600,deviceScaleFactor:1,mobile:false});
  await page.waitFor('!!document.querySelector("iframe").contentWindow.device30');
  for(const mode of ['standard','miga30']){
    const phone=false;
    const reset = async () => {
      await page.eval(mode==='standard' ? "MigaDesign.win1412.loadScenario('admin-card-dark')" :
        "access30.value='ssh';profiles30.value='present';failure30.value='ok';start30.click()");
      await delay(100);
    };
    const doc = phone ? 'document.querySelector("iframe").contentDocument' : 'document';
    const q = sel => doc+'.querySelector('+JSON.stringify(sel)+')';
    const click = async sel => {if (!await page.eval('!!'+q(sel))) throw new Error(sel+' missing '+await page.eval(doc+'.body.innerText.slice(-650)'));await page.eval(q(sel)+'.click()')};
    async function shot(name) {
      await delay(150);
      const rect = await page.eval(`(()=>{let f=document.querySelector("iframe"),r=f.getBoundingClientRect(),p=${phone?'f.contentDocument.querySelector("#phone-frame")':'document.querySelector("[data-testid=app-frame]")'}.getBoundingClientRect(); return {x:p.x+(${phone}?r.x+f.clientLeft:0),y:p.y+(${phone}?r.y+f.clientTop:0),width:p.width,height:p.height,scale:1}})()`);
      const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false,clip:rect});
      const {writeFile}=await import('node:fs/promises');
      await writeFile('verification/miga30/'+name+'.png',Buffer.from(data,'base64'));
    }

    const test=id=>'[data-testid="'+id+'"]';
    const tap=id=>click(test(id));
    const get=(id,key='innerText')=>page.eval(q(test(id))+'.'+key);
    await reset();
    const y=await get('admin-check-status','getBoundingClientRect().top');
    for (let repeat=0;repeat<2;repeat++) {
      await tap('admin-check-status');
      assert.equal(await get('admin-check-status','getBoundingClientRect().top'),y);
      assert.ok(!await page.eval('!!'+q(test('sv-notice'))));
      assert.match(await get('admin-card-situation'),/VPN работает · версия 1.4.4 · сеансов/);
    }
    await shot(mode+'-status');
    await page.eval("MigaDesign.win1412.getState().serversAdmin.records[0].statusUnavailable=true");
    await tap('admin-check-status');
    assert.match(await get('admin-card-situation'),/не подтверждено/);
    assert.ok(!await page.eval('!!'+q(test('sv-notice'))));
    await page.eval("MigaDesign.win1412.getState().serversAdmin.records[0].statusUnavailable=false");
    await tap('admin-check-status');
    await tap('admin-open-vpn');
    await shot(mode+'-vpn');
    assert.ok(!await page.eval('!!'+q(test('sv-dialog'))));
    await tap('sv-vpn-pause');
    await tap('sv-modal-confirm');
    assert.match(await get('vpn-status'),/VPN остановлен/);
    await tap('vpn-back');
    await tap('open-server-management');
    await tap('adm-client-new');
    await shot(mode+'-invite');
    assert.equal(await get('adm-client-limit','value'),'1');
    assert.equal(await get('adm-client-days','value'),'7');
    await tap('adm-role');
    assert.ok(await get('adm-role','checked'));
    await tap('adm-client-back'); await tap('adm-confirm-submit');
    await tap('adm-client-new');
    await tap('adm-client-save');
    assert.match(await get('adm-editor-error'),/Укажите имя/);
    await page.eval('(()=>{const n='+q(test('adm-client-name'))+'; n.value="Гость"; n.dispatchEvent(new Event("change",{bubbles:true}))})()');
    await tap('adm-client-save');
    assert.ok(await page.eval('!!'+q(test('adm-client-new'))));
    await tap('admin-back');
    assert.ok(await page.eval('!!'+q(test('admin-open-vpn'))));
    console.log('PASS',mode,'status twice, no banner, fixed position, VPN page, pause, back, manual issue, role, validation, return');
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^(https?|file):/.test(u) && u!==url),[]);
} catch(error) {
  console.log(page.errors,await page.eval('result30.textContent'));
  throw error;
} finally {
  await page.close();
  for(let i=0;i<50 && child.exitCode===null;i++) await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}


