import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';

const {page,child,profile}=await launchBrowser();
const standalone=process.argv.includes('--android-only');
try {
  await page.navigate(new URL(standalone?'../android/index.html':'../MIGA-1.4.12.html',import.meta.url).href);
  const win=standalone?'window':'document.querySelector("[data-testid=android-frame]").contentWindow';
  if(!standalone) await page.eval('platformAndroid.click()');
  await page.waitFor('!!'+win+'.miga37');
  const run=code=>page.eval('((w,d)=>{const q=s=>d.querySelector(s),api=w.MigaDesign.api,A=w.Miga.app;'+code+'})('+win+','+win+'.document)');
  const open=(view,condition='')=>run('w.miga37.open('+JSON.stringify(view)+','+JSON.stringify(condition)+');');
  const click=(act,more='')=>run('const el=q('+JSON.stringify('[data-act="'+act+'"]'+more)+'); if(!el||el.disabled)throw Error('+JSON.stringify(act+more)+' + q("#phone-frame").innerText); el.click()');
  const text=()=>run('return q("#phone-frame").innerText');
  const fill=(name,value)=>run('const e=q("[data-focus=access37-'+name+']"); e.value='+JSON.stringify(value)+';e.dispatchEvent(new w.Event("input",{bubbles:true}));');
  const fits=async()=>assert(await run('const el=q(".app-body .scroll");return !el||el.scrollWidth<=el.clientWidth+1'),await text());
  for(const width of [320,412]) {
    await run('api.setWidth('+width+');api.setTheme("'+(width===320?'LIGHT':'DARK')+'")');
    for(const v of ['admin','devices','create','profile','pinned','import','router','mirror','mixed','maintenance']) {
      await open(v);
      await fits();
    }
    await open('create');
    assert.equal(await run('return q("[data-focus=access37-limit]").value'),'1');
    assert(!await run('return !!q("[data-act=via37]")'));
    await fill('name','Семья');
    await click('adminSaveInvite');
    assert.match(await text(),/Поделиться доступом/);
    assert(!await run('return !!q("[data-act=openRouter37]")'));
    await click('closeShareAccess');
    await click('adminNewInvite');
    await fill('name','Дом');
    await fill('limit','3');
    await click('toggle37');
    await click('via37');
    await fill('search','192.0.2.12');
    await click('selectMirror37');
    await click('protocol37','[data-value="AmneziaWG 3.1"]');
    await click('primary37','[data-value="AmneziaWG 3.1"]');
    await fits();
    await click('adminSaveInvite');
    assert.match(await text(),/Основной — AmneziaWG 3.1/);
    await click('openRouter37');
    assert.doesNotMatch(await text(),/AmneziaWG 2.0/);
    await click('issue37');
    await click('format37','[data-value=text]');
    const conf=await run('return q("pre.access37-code").textContent');
    assert.match(conf,/192\.0\.2\.12/);
    await click('format37','[data-value=qr]');
    assert(await run('return !!q(".access37-qr svg")'));
    await click('format37','[data-value=file]');
    await click('export37');
    assert(await run('return A.ui.file37===A.ui.admin["card-fin"].router.config && A.state.admins["card-fin"].clients[0].devices.length===1'));
    await fits();
    await open('mirror');
    for(const n of [0,1,3,0]) {
      await click('transit37','[data-n="'+n+'"]');
      assert.equal(await run('return q(".access37-metrics span:last-child strong").textContent'),String(n+5));
    }
    await open('pinned');
    await click('choose37','[data-value="AmneziaWG 2.0"]');
    await click('editInvitation');
    assert(!await run('return !!q("mirror-picker")'));
    await open('profile');
    await click('editInvitation');
    assert(await run('return !!q("mirror-picker")'));
  }
  for (const via of [false,true]) for(let mask=1;mask<=7;mask++) {
    const values=['MIGA 2.0','AmneziaWG 2.0','AmneziaWG 3.1'];
    const allowed=values.filter((_,i)=>mask&(1<<i));
    for(const primary of allowed) {
      await open('create');
      await fill('name','QA');
      await click('toggle37');
      if(via) {await click('via37'); await click('selectMirror37');}
      for(const value of values) if((value===values[0])!==allowed.includes(value)) await click('protocol37','[data-value="'+value+'"]');
      await click('primary37','[data-value="'+primary+'"]');
      await click('adminSaveInvite');
      const result=await run('return A.ui.modal?.row37');
      assert.deepEqual(result.allowed,allowed);
      assert.equal(result.primary,primary);
      assert.equal(!!result.entry,via);
    }
  }
  for (const source of ['invite','qrImage','camera','text']) {
    await open('import','offline');
    await run('q("mirror-picker").shadowRoot.querySelector("#toggle").click()');
    if (source==='text') {
      await click('openImportText'); await click('pasteFromBuffer'); await click('importTextContinue');
    } else if(source==='camera') {
      await click('scanQrStart'); await click('cameraAllow'); await click('qrScanNow'); await click('qrUseResult');
    } else {
      await click('openFilePicker','[data-purpose="'+source+'"]'); await click('fileSelected','[data-index="0"]');
    }
    assert(!await run('return !!q("mirror-picker")'));
    await click('confirmPersonalInvitation');
    assert.match(await text(),/Повторить/);
    assert(!await run('return !!q("mirror-picker")'));
    await click('confirmPersonalInvitation');
    await delay(360);
    assert(await run('return A.state.savedSettings.profiles.some(p=>p.access37?.pinned)'));
  }
  await open('create'); await fill('name','Сохранить имя'); await run('w.miga37.setFault("offline")');
  assert.equal(await run('return q("[data-focus=access37-name]").value'),'Сохранить имя');
  await open('create','lost'); await fill('name','Проверка'); await click('adminSaveInvite'); await click('resume37');
  assert.equal(await run('return A.state.admins["card-fin"].clients.filter(x=>x.name==="Проверка").length'),1);
  await open('mixed'); await click('target37'); assert.match(await text(),/Трафик заблокирован/);
  await open('maintenance'); await click('service37','[data-op="pause"]'); await click('applyMaintenance37');
  assert.match(await text(),/Возобновить VPN/);
  await open('devices','long'); await click('devicePage37','[data-page="1"]'); await fits();
  await open('router','qr'); assert.match(await text(),/не помещается/);
  await open('router','file'); await click('export37'); assert.match(await text(),/Не удалось сохранить/);
  await open('devices','stats'); assert.match(await text(),/Нет данных/);
  await open('admin','long'); await click('page37','[data-index="1"]'); await fits();
  assert.deepEqual(page.errors,[]);
  console.log('PASS Android MIGA-37: 320/412, 24 protocol and route combinations, QR/file/text, mirror, import and retry');
} finally {
  await page.close();
  for(let i=0;i<50 && child.exitCode===null;i++) await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
