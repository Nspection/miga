import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm,mkdir,writeFile} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';
const {page,child,profile}=await launchBrowser();
const out=new URL('../verification/miga37/',import.meta.url);
try {
  const url=new URL('../MIGA-1.4.12.html',import.meta.url).href;
  await page.navigate(url);
  await page.send('Emulation.setDeviceMetricsOverride',{width:1700,height:1900,deviceScaleFactor:1,mobile:false});
  await page.waitFor('!!window.access37 && !!document.querySelector("iframe").contentWindow.miga37',10000);
  await mkdir(out,{recursive:true});
  for (const platform of ['Windows','Android']) {
    await page.eval('platform'+platform+'.click()');
    for (const theme of ['dark','light']) for (const view of ['awgPorts']) {
      await page.eval(`view37.value='${view}'; theme37.value='${theme}'; open37.click()`);
      await delay(100);
      const info=await page.eval(`(()=>{const d='${platform}'==='Android'?document.querySelector('iframe').contentDocument:document;const c=d.querySelector('[data-awg-ports]');if(!c)return d.body.innerText.slice(-220);c.scrollIntoView({block:'nearest'});return 'ok'})()`);
      console.log(platform,info);
      await delay(200);
      const clip=await page.eval(`(()=>{
        const frame='${platform}'==='Android'?document.querySelector('iframe'):null;
        const root=frame?frame.contentDocument:document;
        const e=root.querySelector(frame?'#phone-frame':'[data-testid=app-frame]');
        const b=e.getBoundingClientRect(), f=frame?.getBoundingClientRect();
        return {x:b.x+(f?.x||0),y:b.y+(f?.y||0),width:b.width,height:b.height,scale:1};
      })()`);
      assert.ok(clip.width>200&&clip.height>300,platform+' '+view);
      if(process.argv.includes('--shots')){
        const {data}=await page.send('Page.captureScreenshot',{format:'png',clip,captureBeyondViewport:true});
        await writeFile(new URL(platform+'-'+view+'-'+theme+'.png',out),Buffer.from(data,'base64'));
      }
      const results=await page.eval(`(()=>{
        const d='${platform}'==='Android'?document.querySelector('iframe').contentDocument:document;
        const card=d.querySelector('[data-awg-ports]');
        const get=x=>card.querySelector(x), field=get('input'), apply=get('[data-apply]');
        const edit=v=>{field.value=v;field.dispatchEvent(new Event('input',{bubbles:true}));};
        const before=get('[data-current]').textContent;
        if(!apply.disabled)return false;
        edit('49201');apply.click();
        if(!get('[data-feedback]').textContent)return false;
        edit('49461');apply.click();
        if(get('[data-confirm]').hidden||!get('[data-changes]').textContent.includes('49200 → 49461'))return false;
        get('[data-no]').click();
        if(get('[data-current]').textContent!==before)return false;
        apply.click();get('[data-yes]').click();
        return get('[data-current]').textContent.includes('49461') && apply.disabled;
      })()`);
      assert.equal(results,true,platform+' '+theme);
    }
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^(https?|file):/.test(u)&&u!==url),[]);
  console.log('PASS MIGA-37 · 2 platforms × 2 themes × 1 view through toolbar, offline');
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++)await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
