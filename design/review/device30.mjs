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
  for(const platform of ['Windows','Android']){
    const phone = platform==='Android';
    await page.eval('document.querySelector("#platform'+platform+'").click()');
    const doc = phone ? 'document.querySelector("iframe").contentDocument' : 'document';
    const q = sel => doc+'.querySelector('+JSON.stringify(sel)+')';
    const click = async sel => {if (!await page.eval('!!'+q(sel))) throw new Error(sel+' missing '+await page.eval(doc+'.body.innerText.slice(-650)'));await page.eval(q(sel)+'.click()')};
    const b = id => '[data-device="'+id+'"]';
    const act = id => click(b(id));
    const has = async (id,expected=true) => assert.equal(await page.eval('!!'+q(b(id))),expected,id);
    const stats = async re => assert.match(await page.eval('result30.textContent'),re);
    const begin = async (access='both',profiles='empty',fault='ok') => {
      await page.eval(`access30.value='${access}';profiles30.value='${profiles}';failure30.value='${fault}';start30.click()`);
      if (!await page.eval('!!'+q('details.d30'))) throw new Error(await page.eval(doc+'.body.innerText.slice(-700)'));
      await page.eval(q('details.d30 summary')+'.focus()');
      await click('details.d30 summary');
      await delay(40);
    };
    const add = async () => {
      await act('add');
      await page.eval('(()=>{const b='+q(b('save'))+';b.click();b.click()})()');
      await delay(1040);
    };
    const restart = () => page.eval('restart30.click()');
    async function shot(name) {
      await delay(150);
      const rect = await page.eval(`(()=>{let f=document.querySelector("iframe"),r=f.getBoundingClientRect(),p=${phone?'f.contentDocument.querySelector("#phone-frame")':'document.querySelector("[data-testid=app-frame]")'}.getBoundingClientRect(); return {x:p.x+(${phone}?r.x+f.clientLeft:0),y:p.y+(${phone}?r.y+f.clientTop:0),width:p.width,height:p.height,scale:1}})()`);
      const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false,clip:rect});
      const {writeFile}=await import('node:fs/promises');
      await writeFile('verification/miga30/'+name+'.png',Buffer.from(data,'base64'));
    }
    if(!phone) {
      await page.eval("access30.value='ssh';profiles30.value='present';start30.click()");
      await shot('windows-collapsed');
      await click('details.d30 summary');
      await page.eval(q('details.d30 summary')+'.focus()');
      await shot('windows-expanded');
      await page.eval("document.querySelector('.w1412-servers-page').scrollTop=5000");
      await shot('windows-removal');
      assert.equal(await page.eval("document.querySelector('.w1412-sv-card-top').getBoundingClientRect().top-document.querySelector('[data-testid=app-frame]').getBoundingClientRect().top"),54);
      assert.ok(await page.eval('!!'+q('[data-testid=full-removal]')));

    } else {
      await page.eval(`(()=>{const w=document.querySelector("iframe").contentWindow;w.MigaDesign.api.setWidth(375);w.MigaDesign.api.setSystemDark(true);w.MigaDesign.api.openNested("admin")})()`);
      await shot('android-base');
      assert.ok(!await page.eval(q('.vps-directory')+'.innerText.includes("Служба MIGA")'));
      await click('[data-act=openServiceDetails]');
      assert.ok(await page.eval(doc+'.body.innerText.includes("Обслуживание")'));
      assert.ok(!await page.eval('!!'+q('[data-act=vpsRefreshVpn]')));
      await shot('android-service');
      await click('[data-act=closeServiceDetails]');
      await page.eval(`(()=>{const a=document.querySelector('iframe').contentWindow.Miga.app.state.admins['card-fin'];
        const id='demo-client-0000000123';a.clients.find(c=>c.id===a.sessions[1].client_id).id=id;
        a.sessions=[{...a.sessions[1],client_id:id,id:'demo-session-0000000123',protocol:'3.0'}]})()`);
      await click('[data-act=openServerAdmin]');
      await click('[data-act=adminTabMenu]');
      await click('[data-act=adminTab][data-index="1"]');
      await click('[data-act=adminRefreshSessions]');
      await delay(500);
      await shot('android-sessions');
      await click('[data-act=closeServerAdmin]');
      await page.eval(q('.vps-directory')+'.parentNode.scrollTop=5000');
      await shot('android-base-bottom');
      await click('[data-act=vpsFullRemoveOpen]');
      await page.eval('document.querySelector("iframe").contentWindow.MigaDesign.api.goPage("servers")');
      console.log('Android PASS 375dp regular VPS, nested service, full removal preview');
    }
    await begin();
    await has('add'); await has('unlink');
    await page.eval(q('details.d30')+'.scrollIntoView({block:"nearest"})');
    if (!phone) await page.eval(q('.w1412-servers-page')+'.scrollTop=0');
    await shot(phone?'android':'windows');
    if(phone) {
      await page.eval(q('.vps-directory')+'.parentNode.scrollTop=5000');
      await shot('android-bottom');
    }
    const back = () => click(phone?'[data-act=vpsBack]':'[data-testid=admin-card-back]');
    const list = async () => {await back();await click(phone?'[data-act=vpsTab][data-admin="0"]':'[data-testid=servers-tab-vpn]')};
    const toggle = () => click(phone?'[data-act=vpsDisconnectSsh]':'[data-act=ssh-toggle]');
    const drop = async () => {
      await click(phone?'[data-act=toggleServerMenu]':'[data-action="1412-sv-vpn-menu"]');
      await click(phone?'[data-act=openDeleteProfile]':'[data-act=remove]');
      await click(phone?'[data-act=deleteProfileConfirm]':'[data-testid=sv-modal-confirm]');
    };
    await toggle(); await has('unlink'); await act('unlink'); await act('cancel'); await has('unlink');
    await act('unlink'); await act('detach'); await restart(); await has('unlink',false); await has('add',false);
    if(!phone) {await toggle(); await has('add');}
    console.log(platform,'PASS both, closed SSH, cancel, detach without VPN, restart');
    await begin('ssh'); await add(); await stats(/сценарий — 1.*VPN отключён/); await has('unlink',false);
    await begin('ssh','other'); await has('unlink',false); await act('add'); await act('cancel'); await stats(/сценарий — 0/);
    await add(); await has('unlink',false); await has('add',false); await stats(/сценарий — 1.*VPN отключён/);
    await list(); assert.match(await page.eval(doc+'.body.innerText'),/Запад/);
    console.log(platform,'PASS SSH, other VPS, cancel, double click, no auto-start');
    await begin('grant'); await has('unlink',false); await add(); await stats(/сценарий — 0.*прежнему/);
    await list(); await drop(); await restart(); await has('add'); await add(); await stats(/сценарий — 0.*прежнему/);
    console.log(platform,'PASS grant, delete VPN, restart, explicit reuse');
    await begin(); await add(); await stats(/сценарий — 0.*прежнему/); await has('unlink'); await has('add',false);
    await begin('both','active'); await act('unlink'); await act('detach'); await restart();
    await stats(/прежнему.*VPN работает/); await has('unlink',false); await has('add',false);
    await list(); assert.match(await page.eval(doc+'.body.innerText'),/Север/);
    console.log(platform,'PASS both, reuse, active VPN after detach, preserved profile');
    await begin('both','present'); await has('add',false); await toggle(); await has('unlink');
    await begin('both','missing'); await add(); await list(); assert.match(await page.eval(doc+'.body.innerText'),/Работа/s);
    await begin('ssh','multiple'); await act('add'); await act('pick2'); await act('save'); await delay(1040); await list();
    assert.match(await page.eval(doc+'.body.innerText'),/Работа.*Резерв/s);
    console.log(platform,'PASS existing, missing access, conflict');
    await begin('ssh','empty','key'); await has('add',false); await act('retry'); await has('add',false);
    await begin('both','empty','offline'); await has('add',false); await has('unlink'); await act('retry'); await has('add');
    await begin('both','active','write'); await act('unlink'); await act('detach'); await has('unlink'); await stats(/VPN работает/);
    await begin('both','empty','lost'); await add(); await has('unlink');
    assert.ok(await page.eval(q(b('unlink'))+'.disabled')); await act('resume'); await delay(1040);
    await stats(/сценарий — 0.*прежнему/);
    await begin('ssh','empty','lost'); await add(); await restart(); await act('resume'); await delay(1040); await stats(/сценарий — 1.*VPN-доступ сохранён/);
    console.log(platform,'PASS key, offline, write rollback, loss and recovery');
    await begin(); await back(); await click(phone?'[data-act=openVpsCard]':'[data-testid^=admin-row-] button'); await has('add');
    if(phone){
      await page.eval(`const sel=${q('#h-width')};sel.value="320";sel.dispatchEvent(new Event("change",{bubbles:true}))`);
      await page.eval(q('details.d30')+'.open=true');
      assert.ok(await page.eval(q('.d30')+'.scrollWidth<='+q('.d30')+'.clientWidth'));
      await act('add');
      assert.ok(await page.eval(q('dialog')+'.offsetWidth<=320'));
      await act('cancel');
    }
    console.log(platform,'PASS back, open, navigation');
    const options = phone ? ['openServerAdmin','openServiceDetails','openSite','vpsCredentialsOpen','vpsRenameOpen',
      'openFilePicker','replaceAdminInvite','vpsRemoveOpen'] :
      ['open-server-management','admin-open-vpn','admin-open-site','admin-ssh-credentials','admin-rename',
      'admin-import-ports','admin-replace-invite','admin-remove'];
    for (const id of options) {
      await begin();
      const selector = phone ? '[data-act="'+id+'"]' : '[data-testid="'+id+'"]';
      const before = await page.eval(doc+'.body.innerText');
      await click(selector);
      await delay(100);
      assert.notEqual(await page.eval(doc+'.body.innerText'),before,id);
      if (id==='admin-open-vpn') assert.ok(await page.eval('!!'+q('[data-testid=vpn-manager]')+' && !'+q('[data-testid=sv-dialog]')));
    }
    console.log(platform,'PASS adjacent commands',options.join(', '));
    await page.eval('end30.click()');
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
