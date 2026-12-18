import {launchBrowser} from '../tests/cdp.mjs';
import {strict as assert} from 'node:assert';
const {page,child}=await launchBrowser({});
try {
  await page.send('Page.navigate',{url:new URL('../ANDROID_COMPARISON.html',import.meta.url).href});
  await page.waitFor("document.readyState==='complete' && !!document.getElementById('mock')");
  const count=await page.eval(`(async()=>{
    let n=0;
    for(const t of q('theme').options) for(const s of q('screen').options){
      q('screen').value=s.value;
      q('theme').value=t.value;
      q('screen').dispatchEvent(new Event('change'));
      for(const img of document.images){
        await img.decode();
        if(img.naturalWidth!==1080||img.naturalHeight!==2220||!img.src.endsWith('/'+t.value+'/'+s.value+'.png')) throw Error(img.src);
      }
      n++;
    }
    return n;
  })()`);
  assert.equal(count,24);
  for(const n of [100,0,50]){
    await page.click('[data-x="'+n+'"]');
    assert.equal(await page.eval("q('split').value"),String(n));
  }
  assert.deepEqual(page.errors,[]);
  assert.equal(page.requestUrls.filter(u=>/^https?:/.test(u)).length,0);
  console.log('PASS 24 pairs, 48 images, 3 views, offline');
} finally { page.ws.close();child.kill(); }

