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
    for (const theme of ['dark','light']) for (const view of ['create','admin','router','devices','mirror','profile','pinned','import','mixed','maintenance']) {
      await page.eval(`view37.value='${view}'; theme37.value='${theme}'; open37.click()`);
      await delay(100);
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
      if (view==='create') {
        const states=await page.eval(`(()=>{
          const phone='${platform}'==='Android';
          const doc=phone?document.querySelector('iframe').contentDocument:document;
          doc.querySelector(phone?'[data-act=toggle37]':'[data-do37=expand]').click();
          const read=()=>{
            const panel=doc.querySelector(phone?'mirror-picker[mode=issue]':'.a37-mirror');
            const root=panel.shadowRoot||panel;
            const toggle=root.querySelector('[role=switch]');
            const input=root.querySelector('input');
            const field=doc.querySelector(phone?'[data-focus=access37-protocol]':'[data-field37=protocol]');
            const t=toggle.getBoundingClientRect(), i=input?.getBoundingClientRect();
            return {
              options:Array.from(field.options,o=>o.textContent), selected:field.selectedOptions[0].textContent,
              checked:toggle.getAttribute('aria-checked'), height:panel.offsetHeight,
              fieldVisible:!!i?.width, inline:!!i?.width && i.left>=t.right && i.top<t.bottom && t.top<i.bottom
            };
          };
          const toggle=()=>{const panel=doc.querySelector(phone?'mirror-picker[mode=issue]':'.a37-mirror');(panel.shadowRoot||panel).querySelector('[role=switch]').click()};
          const off=read();toggle();const on=read();
          if(!phone) {
            const row=doc.querySelector('.a37-connection');
            const bounds=selector=>row.querySelector(selector).getBoundingClientRect();
            const protocol=bounds('select'), mirror=bounds('#a37-toggle');
            if(protocol.right>mirror.left || Math.abs(protocol.top+protocol.height/2-mirror.top-mirror.height/2)>4) throw Error('Protocol alignment');
            row.style.width='360px';
            if(bounds('#a37-toggle').top<bounds('select').bottom || row.scrollWidth>row.clientWidth) throw Error('Narrow row overflow');
            row.style.width='';
          }
          toggle();return [off,on,read()];
        })()`);
        const [off,on,reset]=states;
        assert.deepEqual(off.options,['MIGA','AmneziaWG 2.0','AmneziaWG 3.1']);
        assert.equal(off.selected,'MIGA');
        assert.equal(off.checked,'false');
        assert.equal(off.fieldVisible,false);
        assert.equal(on.checked,'true');
        assert.equal(on.inline,true);
        assert.equal(off.height,on.height);
        assert.deepEqual(off,reset);
        console.log(platform,theme,'mirror selector height',off.height,on.height);
      }
    }
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(u=>/^(https?|file):/.test(u)&&u!==url),[]);
  console.log('PASS MIGA-37 · 2 platforms × 2 themes × 10 views through toolbar, offline');
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++)await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
