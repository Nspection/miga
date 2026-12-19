import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import {fileURLToPath} from 'node:url';
import assert from 'node:assert/strict';

const {page, child, profile} = await launchBrowser();
try {
  await page.send('Emulation.setDeviceMetricsOverride',{width:2300,height:1400,deviceScaleFactor:1,mobile:false});
  await page.navigate(new URL('../index.html',import.meta.url).href);
  await page.waitFor('!!window.MigaDesign?.win1412',15000);
  const scenes = [
    ['servers-admin-ref-dark'],
    ['servers-admin-ref-dark','admin-row-menu-ref-north'],
    ['servers-dark'],
    ['servers-dark','vpn-row-menu-profile-stockholm'],
    ['servers-dark','vpn-row-share-profile-stockholm'],
    ['routes-dark'],
    ['routes-dark','rt-edit-route-telegram','routes-editor'],
    ['settings-max-dark'],
    ['ref-invitations']
  ];
  for (const [i,[scene,click,target='app-frame']] of scenes.entries()) {
    await page.eval('MigaDesign.win1412.loadScenario('+JSON.stringify(scene)+')');
    await delay(90);
    if (click) await page.click('[data-testid="'+click+'"]',{wait:120});
    await page.send('Input.dispatchMouseEvent',{type:'mouseMoved',x:1,y:1});
    await delay(60);
    const name='../verification/1.4.12/visual/'+(i+1)+'.png';
    await page.screenshot(fileURLToPath(new URL(name,import.meta.url)), '[data-testid="'+target+'"]');
  }
  assert.deepEqual(page.errors,[]);
  assert.deepEqual(page.requestUrls.filter(url=>/^https?:/.test(url)),[]);
  console.log('PASS 9 Windows captures');
} finally {
  await page.close();
  for(let i=0;i<50 && child.exitCode===null;i++) await delay(100);
  if(child.exitCode!==null && dirname(profile)===tmpdir() && /^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
