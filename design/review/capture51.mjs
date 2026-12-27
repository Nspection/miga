import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
import { launchBrowser } from '../tests/cdp.mjs';
import { setTimeout as wait } from 'node:timers/promises';
import { basename, dirname } from 'node:path';
import { tmpdir } from 'node:os';
import { rm } from 'node:fs/promises';
const {page,child,profile}=await launchBrowser();
const read=expr=>page.eval(expr);
async function click(key) {
  const point=await read(`(()=>{
    const el=document.querySelector('[data-c51="${key}"]');
    if(!el || el.disabled)throw Error('Unavailable control ${key}');
    el.scrollIntoView({block:'nearest'});
    const rect=el.getBoundingClientRect();
    return {x:rect.left+rect.width/2,y:rect.top+rect.height/2};
  })()`);
  for(const type of ['mousePressed','mouseReleased'])
    await page.send('Input.dispatchMouseEvent',{type,...point,button:'left',clickCount:1});
}
const change=(id,value)=>read(`(()=>{let s=document.querySelector('#${id}51');s.value='${value}';s.dispatchEvent(new Event('change'));return s.value})()`);
const state=()=>read('document.querySelector(".c51").innerText');
const shot=async name=>{
  if(process.argv.includes('--shots'))await page.screenshot(fileURLToPath(new URL('../../../preview51/'+name+'.png',import.meta.url)),'.host-main');
};
try {
  await page.navigate(new URL(process.argv.includes('--delivery')?'../../../MIGA-51.html':'../MIGA-1.4.12.html#miga51',import.meta.url).href);
  await page.waitFor('!!document.querySelector(".c51")',3000);
  console.log(await state());
  await shot('settings');
  await click('choose');
  await page.click('input[value=WinpkFilter]');
  await shot('choose');
  await click('save');
  await shot('queued');
  assert.match(await state(),/WinpkFilter/);
  await click('undo');
  assert.match(await state(),/По умолчанию/);
  await change('theme','dark');
  await change('scenario','missing');
  await shot('missing');
  await click('choose');
  assert.ok(await read('document.querySelector("input[value=WinpkFilter]").disabled'));
  await click('cancel');
  await change('scenario','fallback');
  await shot('fallback');
  await click('diag');
  await shot('diagnostics');
  await click('cancel');
  const modes=()=>read('[...document.querySelectorAll(".c51 dd")].map(d=>d.innerText)');
  const advance=()=>page.click('#advance51');
  await advance();await advance();
  assert.deepEqual(await modes(),['WinDivert','WinDivert','WinpkFilter']);
  await click('check');await click('save');
  assert.deepEqual(await modes(),['WinDivert','WinpkFilter']);
  await click('undo');
  assert.deepEqual(await modes(),['WinDivert','WinDivert','WinpkFilter']);
  await click('return');
  assert.deepEqual(await modes(),['WinDivert','WinDivert']);
  for(const fixture of ['missing','busy','mtu','incompatible','isolation','reboot']) {
    await change('scenario',fixture);
    const reason=await read('document.querySelector(".c51-warn").innerText');
    await advance();await advance();
    assert.equal((await modes())[0],'WinDivert');
    assert.equal(await read('document.querySelector(".c51-warn").innerText'),reason);
    assert.doesNotMatch(await state(),/WinpkFilter готов/);
    await click('choose');
    assert.ok(await read('document.querySelector("input[value=WinpkFilter]").disabled'));
    await click('cancel');
  }
  await change('scenario','pending');
  await click('return');
  await advance();
  assert.deepEqual(await modes(),['WinpkFilter','WinDivert']);
  await click('diag');
  assert.match(await read('document.querySelector(".c51-dialog dd:nth-of-type(5)").innerText'),/Нет данных/);
  await click('cancel');
  await change('scenario','measured');
  await click('diag');
  assert.equal(await read('document.querySelector(".c51-dialog dd:nth-of-type(5)").innerText'),'Да');
  await click('cancel');
  for(const fixture of ['network','lost','cleanup','unknown','service','empty']) {
    await change('scenario',fixture);
    const before=(await modes())[0];
    await click('return');
    assert.deepEqual(await modes(),[before,'WinDivert']);
  }
  for(const fixture of ['off','draft']) {
    await change('scenario',fixture);
    const prefs=()=>read('JSON.stringify(MigaDesign.win1412.getState().preferences)');
    const before=await prefs();
    await click('choose');await page.click('input[value=WinpkFilter]');await click('save');
    assert.equal(await prefs(),before);
    assert.deepEqual(await modes(),[fixture==='off'?'VPN выключен':'WinDivert','WinpkFilter']);
    await shot(fixture);
  }
  await change('scenario','fixed');await click('check');
  await click('choose');await page.key('Escape','Escape');
  assert.equal(await read('!!document.querySelector(".c51-dialog")'),false);
  await page.send('Emulation.setDeviceMetricsOverride',{width:855,height:640,deviceScaleFactor:1,mobile:false});
  for (const theme of ['dark','light']) {
    await change('theme',theme);
    for(const id of await read('[...document.querySelector("#scenario51").options].map(o=>o.value)')) {
      await change('scenario',id);
      assert.equal(await read('document.querySelector(".w1412-app").offsetWidth'),855);
      assert.equal(await read('document.documentElement.scrollWidth'),855,id);
      assert.deepEqual(await read('[...document.querySelectorAll(".c51,.c51 dd,.c51 button,#lab51 button")].filter(x=>x.clientWidth<x.scrollWidth-1).map(x=>x.innerText)'),[],id);
      const scroll=()=>read('document.querySelector(".w1412-pref-page").scrollTop');
      const position=await scroll();
      await click('choose');
      assert.equal(await scroll(),position);
      await click('cancel');
      assert.equal(await scroll(),position);
      if(id==='missing')await shot('small-'+theme);
    }
  }
  console.log('PASS',await read('navigator.userAgent'));
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(url=>/^https?:/.test(url)),[]);
} catch(e) {
  console.error(page.errors,await read('document.body.innerText.slice(0,500)'));
  throw e;
} finally {
  await page.close();
  for(let n=0;n<50 && child.exitCode===null;n++) await wait(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
