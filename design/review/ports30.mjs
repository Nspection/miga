import {launchBrowser} from '../tests/cdp.mjs';
import {writeFile} from 'node:fs/promises';
import assert from 'node:assert/strict';
const {page,child}=await launchBrowser();
try {
 await page.navigate(new URL(process.argv[2]||'../MIGA-1.4.12.html',import.meta.url).href);
 await page.send('Emulation.setDeviceMetricsOverride',{width:1700,height:1600,deviceScaleFactor:1,mobile:false});
 for(const theme of ['dark','light']){
  await page.eval('MigaDesign.win1412.loadScenario("admin-card-dark");MigaDesign.win1412.setTheme("'+theme+'")');
  for(const id of ['open-server-management','admin-tab-ports'])await page.click('[data-testid="'+id+'"]',{wait:90});
  const box=await page.eval(`(()=>{const root=document.querySelector('.w1412-ports'),[a,b]=Array.from(root.children,c=>c.getBoundingClientRect()),f=document.querySelector('[data-testid=app-frame]').getBoundingClientRect();return {clip:{x:f.x,y:f.y,width:f.width,height:f.height,scale:1},top:a.top-f.top,width:a.width,gap:b.top-a.bottom,bottom:b.bottom-f.top,overflow:root.scrollWidth-root.clientWidth}})()`);
  console.log(theme,box);
  assert.equal(box.gap,12);assert.equal(box.overflow,0);
  const {data}=await page.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false,clip:box.clip});
  await writeFile('verification/miga30/ports-'+theme+'.png',Buffer.from(data,'base64'));
 }
 assert.deepEqual(page.errors,[]);
}finally{page.ws.close();child.kill()}
