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
  await page.eval('platformAndroid.click()');
  const frame = 'document.querySelector("iframe").contentWindow';
  const run = code => page.eval(`((w)=>{const doc=w.document,api=w.MigaDesign.api,A=w.Miga.app;return ${code}})(${frame})`);
  const click = selector => run('doc.querySelector('+JSON.stringify(selector)+').click()');
  const act = a=>click('[data-act="'+a+'"]');
  const change = name => run(`(()=>{const el=doc.querySelector('#server-name');el.focus();el.value=${JSON.stringify(name)};el.dispatchEvent(new w.Event('input',{bubbles:true}));return doc.activeElement===el})()`);
  const snapshot = () => run(`({page:A.ui.page,modal:A.ui.modal?.kind,editor:A.ui.editor,error:A.ui.nameError,
    saved:A.state.savedSettings.profiles[0].name,dirty:A.dirty(),draft:A.ui.nameDraft,show:!!doc.querySelector('[data-act=saveServerDetailsName]')})`);
  const choose = choice => click('[data-act=finishServerName][data-choice="'+choice+'"]');
  const phone=true;
    async function shot(name) {
      await delay(150);
      const rect = await page.eval(`(()=>{let f=document.querySelector("iframe"),r=f.getBoundingClientRect(),p=${phone?'f.contentDocument.querySelector("#phone-frame")':'document.querySelector("[data-testid=app-frame]")'}.getBoundingClientRect(); return {x:p.x+(${phone}?r.x+f.clientLeft:0),y:p.y+(${phone}?r.y+f.clientTop:0),width:p.width,height:p.height,scale:1}})()`);
      const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false,clip:rect});
      const {writeFile}=await import('node:fs/promises');
      await writeFile('verification/miga30/'+name+'.png',Buffer.from(data,'base64'));
    }

  await run(`(()=>{api.setWidth(375);api.setTheme('DARK');api.goPage('servers')})()`);
  await act('openServerDetails');
  const original = (await snapshot()).saved;
  assert.equal((await snapshot()).show,false);
  await shot('android-name-clean');
  assert.ok(await change(original+' '));
  assert.equal((await snapshot()).show,false);
  assert.ok(await change('Новое имя'));
  assert.ok((await snapshot()).show);
  await shot('android-name-edit');
  assert.ok(await change(original));
  assert.equal((await snapshot()).show,false);
  await change('Север');
  await act('back');
  assert.equal((await snapshot()).modal,'leaveServerName');
  await shot('android-name-question');
  await act('closeModal');
  assert.equal((await snapshot()).draft,'Север');
  await run('api.back()');
  await choose('discard');
  assert.equal((await snapshot()).page,'servers');
  assert.equal((await snapshot()).saved,original);
  console.log('PASS name visibility, trim, input focus, revert, Back, stay, system back, discard');
  await act('openServerDetails');
  await change('Север');
  await run('api.setFlag("metadataSaveFail",true)');
  await click('[data-act=navPage][data-page=transfer]');
  await choose('save');
  assert.ok((await snapshot()).error);
  assert.equal((await snapshot()).page,'serverDetails');
  assert.equal((await snapshot()).saved,original);
  await shot('android-name-error');
  await click('[data-act=navPage][data-page=transfer]');
  await choose('save');
  assert.equal((await snapshot()).page,'transfer');
  assert.equal((await snapshot()).saved,'Север');
  console.log('PASS failed save stays, retry saves and continues bottom tab');
  await run('api.goPage("servers")');
  await act('openServerDetails');
  await run('A.state.settings.full.enabled=!A.state.savedSettings.full.enabled');
  assert.ok((await snapshot()).dirty);
  await change('Резерв');
  await act('saveServerDetailsName');
  assert.equal((await snapshot()).saved,'Резерв');
  assert.equal((await snapshot()).show,false);
  assert.ok((await snapshot()).dirty);
  await change('Резерв 2');
  await act('openProfileRoutes');
  await choose('save');
  assert.equal((await snapshot()).page,'routes');
  assert.equal((await snapshot()).saved,'Резерв 2');
  assert.ok((await snapshot()).dirty);
  console.log('PASS save name separately, preserve MIGA-32 draft, continue routes');
  await run('api.goPage("servers")');
  await act('openServerDetails');
  await change(' ');
  await act('editInvitation');
  await choose('save');
  assert.ok((await snapshot()).error);
  await act('editInvitation');
  await choose('discard');
  assert.equal((await snapshot()).editor,'SERVER');
  console.log('PASS blank, discard, continue invitation editor');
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
