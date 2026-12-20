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
    for (const theme of ['dark','light']) for (const view of ['mirror']) {
      await page.eval(`view37.value='${view}'; theme37.value='${theme}'; open37.click()`);
      await delay(100);
      if(platform==='Windows')await page.eval(`document.querySelector('[data-do37="activity"]').click()`);
      const info=await page.eval(`(()=>{const d='${platform}'==='Android'?document.querySelector('iframe').contentDocument:document;const c=d.querySelector('[data-transit-row]');if(!c)return d.body.innerText.slice(-220);c.scrollIntoView({block:'nearest'});return 'ok'})()`);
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
      assert.equal(info,'ok');
      const name=await page.eval(`('${platform}'==='Android'?document.querySelector('iframe').contentDocument:document).querySelector('[data-transit-row]').innerText`);
      assert.ok(name.includes('Алексей — Зеркало 203.0.113.10'),name);
    }
  }
  console.log('PASS mirror invitations, both platforms and themes');
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++)await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
