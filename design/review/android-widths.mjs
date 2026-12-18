import {launchBrowser} from '../tests/cdp.mjs';
import assert from 'node:assert/strict';
import {writeFileSync} from 'node:fs';
const {page,child}=await launchBrowser({});
try{
  await page.navigate(new URL('../android/index.html',import.meta.url).href);
  await page.eval('document.fonts.ready.then(()=>true)');
  const results=await page.eval(`(async()=>{
    const api=MigaDesign.api, widths=[360,412,480], scales=[1,1.3,1.5];
    const paths={tunnel:[],servers:['navPage:servers'],routes:['navPage:routes'],transfer:['navPage:transfer'],settings:['openSettings'],invite:['addConnection'],admin:['navPage:servers','vpsTab'],diagnostics:['openSettings','openDiagnostics'],update:['openSettings','goUpdates'],connection:['openSettings','toggleConnectionDetails'],export:['navPage:transfer','transferTab'],text:['addConnection','openImportText']};
    let checks=0;const problems=[];
    for(const w of widths)for(const scale of scales)for(const [name,steps] of Object.entries(paths)){
      api.setScenario('clean');api.setWidth(w);api.setFontScale(scale);
      for(const step of steps){
        const [act,tab]=step.split(':');
        const sel='[data-act="'+act+'"]'+(tab?'[data-page="'+tab+'"]':act==='vpsTab'?'[data-admin="1"]':act==='transferTab'?'[data-index="1"]':'');
        document.querySelector(sel).click();
      }
      await document.fonts.ready;
      const frame=document.getElementById('phone-frame'),r=frame.getBoundingClientRect();
      if(Math.abs(r.width-w)>1 || Number(getComputedStyle(frame).getPropertyValue('--font-scale'))!==scale) throw Error('Mismatch '+w+' '+scale+' width '+r.width+' scale '+getComputedStyle(frame).getPropertyValue('--font-scale'));
      const bad=[...frame.querySelectorAll('button,.scroll,.dialog,.dialog-body,.navgrid')].filter(e=>{
        const b=e.getBoundingClientRect();
        return b.width>0&&(b.left<r.left-1||b.right>r.right+1||e.scrollWidth>e.clientWidth+2);
      }).map(e=>[e.dataset.act||e.className,e.scrollWidth-e.clientWidth]);
      if(bad.length)problems.push({w,scale,name,bad});
      checks++;
    }
    return {checks,problems};
  })()`);
  console.log(results.checks,'layouts,',results.problems.length,'with overflow',JSON.stringify(results.problems.slice(0,6)));
  writeFileSync(new URL('../verification/1.4.12/android-widths.json',import.meta.url),JSON.stringify(results,null,2)+'\n');
  assert.equal(results.problems.length,0);
  assert.deepEqual(page.errors,[]);
}finally{page.ws.close();child.kill()}

