import {launchBrowser} from '../tests/cdp.mjs';
import assert from 'node:assert/strict';
import {setTimeout as delay} from 'node:timers/promises';
const {page,child}=await launchBrowser();
try {
 await page.navigate(new URL('../MIGA-1.4.12.html',import.meta.url).href);
 await page.send('Emulation.setFocusEmulationEnabled',{enabled:true});
 await page.waitFor('!!document.querySelector("iframe").contentWindow.MigaDesign?.api');
 await page.eval('platformAndroid.click()');
 const run=code=>page.eval(`((w)=>{const doc=w.document,get=()=>doc.querySelector('[data-act=toggleRoutingRow]');return ${code}})(document.querySelector('iframe').contentWindow)`);
 await run('w.MigaDesign.api.goPage("routes")');
 await delay(450);
 const state=()=>run('JSON.stringify(w.Miga.app.state.settings.library)');
 const before=await state();
 for (const selector of ['.fs16','.fs12','.grow',null]){
   await run('(()=>{const row=get().closest(".row");const el='+ (selector?'row.querySelector("'+selector+'")':'row')+';el.click()})()');
   assert.equal(await state(),before);
 }
 await run('get().click()');await delay(160);
 assert.notEqual(await state(),before);
 console.log('PASS routing: label, rule count and empty space unchanged; switch changes list');

 await run('Array.from(doc.querySelectorAll("[data-act=editRoutingRow]")).find(b=>b.getAttribute("aria-label")?.startsWith("Изменить список")).click()');
 await delay(200);
 await run('doc.querySelector(".rule-name-input").focus()');
 await page.send('Input.insertText',{text:'X'});
 await delay(300);
 assert(await run('doc.activeElement.matches(".rule-name-input")&&doc.activeElement.value.includes("X")'));
 assert.deepEqual(page.errors,[]);
 console.log('PASS pencil opens list editor; browser focus retained after test input. Native IME requires Android verification.');
}finally{page.ws.close();child.kill()}
