import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as wait} from 'node:timers/promises';
import {rm} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import {fileURLToPath} from 'node:url';
const {page,profile,child}=await launchBrowser();
try{
  await page.send('Page.navigate',{url:new URL('../android/index.html',import.meta.url).href});
  await page.waitFor('!!document.querySelector("#phone-frame .navitem")').catch(async err=>{
    console.log(await page.eval('document.body.innerText.slice(0,200)'),JSON.stringify(page.errors).slice(0,600));throw err;
  });
  const tabs=await page.eval('[...document.querySelectorAll("#phone-frame .navitem")].map(e=>e.dataset.page)');
  if(tabs.length!==4)throw Error('Unexpected tabs: '+tabs);
  for(const tab of [...tabs,tabs[0]]){
    await page.click('.navitem[data-page="'+tab+'"]',{wait:120});
    const info=await page.eval(`(()=>{
      const frame=document.querySelector('#phone-frame'), area=frame.getBoundingClientRect();
      const bad=[...frame.querySelectorAll('button,input,select')].filter(e=>{
        const b=e.getBoundingClientRect();return b.width && (b.left<area.left-1 || b.right>area.right+1);
      }).map(e=>e.dataset.act||e.innerText);
      return {tab:frame.querySelector('.navitem.selected')?.dataset.page,bad,heading:frame.innerText.slice(0,65)};
    })()`);
    console.log(info);
    if(info.tab!==tab || info.bad.length)process.exitCode=1;
    await page.screenshot(fileURLToPath(new URL('./android-'+tab+'.png',import.meta.url)),'#phone-frame');
  }
  if(page.errors.length||page.requestUrls.some(u=>/^https?:/.test(u)))throw Error(JSON.stringify(page.errors).slice(0,500));
}finally{
  await page.close();
  for(let n=0;n<50&&child.exitCode===null;n++)await wait(100);
  if(child.exitCode!==null&&dirname(profile)===tmpdir()&&/^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
