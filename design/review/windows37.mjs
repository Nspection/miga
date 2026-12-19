import {launchBrowser} from '../tests/cdp.mjs';
import {setTimeout as delay} from 'node:timers/promises';
import {rm,mkdir,writeFile} from 'node:fs/promises';
import {basename,dirname} from 'node:path';
import {tmpdir} from 'node:os';
import assert from 'node:assert/strict';
const {page,child,profile}=await launchBrowser();
const out=new URL('../verification/miga37/',import.meta.url);
try {
  await page.navigate(new URL(process.argv.includes('--source')?'../index.html':'../MIGA-1.4.12.html',import.meta.url).href);
  const run=code=>page.eval(`(()=>{const q=s=>document.querySelector(s), a=()=>MigaDesign.win1412.getState().access37,
   click=id=>{let e=q('[data-do37="'+id+'"]');if(!e||e.disabled)throw Error(id+' '+q('[data-testid=app-frame]').innerText.slice(-500));e.click()},
   type=(id,value)=>{let e=q('[data-field37="'+id+'"]');if(!e)throw Error(id);e.value=value;e.dispatchEvent(new Event('input',{bubbles:true}))},
   check=id=>q('[data-field37="'+id+'"]').click(), start=(...args)=>access37.start(...args);
   ${code}})()`);
  const shot=async name=>{
    if(!process.argv.includes('--shots'))return;
    await mkdir(out,{recursive:true});
    const clip=await run('let b=q("[data-testid=app-frame]").getBoundingClientRect();return {x:b.x+window.scrollX,y:b.y+window.scrollY,width:b.width,height:b.height,scale:1}');
    const {data}=await page.send('Page.captureScreenshot',{format:'png',clip,captureBeyondViewport:true});
    await writeFile(new URL('Windows-'+name+'.png',out),Buffer.from(data,'base64'));
  };
  for (const theme of ['dark','light']) {
    assert.deepEqual(await run(`start('create','','${theme}');type('name','Дом');
      const state=()=>{const b=q('[data-do37=expand]');return [b.textContent,b.getAttribute('aria-expanded'),!!q('.a37-extra')]};
      const first=state();click('expand');const second=state();click('expand');return [first,second,state(),a().draft.name]`),
      [['Дополнительно','false',false],['Дополнительно','true',true],['Дополнительно','false',false],'Дом']);
  }
  for(const theme of ['dark','light']) for(const screen of ['create','admin','mirror','devices','profile','pinned','router','import','mixed','maintenance']) {
    const result=await run(`start('${screen}','','${theme}');const e=q('.a37-dialog')||q('.a37-panel');return [!!e,e?.scrollWidth-e?.clientWidth,!!q('.a37 mirror-picker')]`);
    assert.deepEqual(result,[true,0,['profile','import'].includes(screen)],screen+' '+theme);
    await shot(screen+'-'+theme);
  }
  assert.deepEqual(await run(`start('create');type('name','Тест');click('issue');const r=a().current;click('create');return [r.limit,r.via,r.allow,a().draft.name,a().draft.limit]`),[1,'',[0],'','1']);
  assert.equal(await run(`let count=0;
    for(const via of [false,true])for(let mask=1;mask<=7;mask++)for(let main=0;main<3;main++){
      if(!(mask & (1<<main))) continue;
      start('create');type('name','Проверка');type('limit','0');click('expand');
      for(let n=0;n<3;n++) if(!!(mask&(1<<n))!==(n===0)) check('protocol'+n);
      if(q('[data-field37=main]')) type('main',main);
      if(via){check('mirror');type('query','192.0');click('via:1');}
      click('issue');const r=a().current;
      if(a().page!=='export'||r.limit!==0||r.main!==main||r.allow.reduce((v,n)=>v+(1<<n),0)!==mask||r.via!==(via?'Finland':''))throw Error(mask+' / '+main);
      count++;
    }return count`),24);
  assert.deepEqual(await run(`start('router','qr');click('issueRouter');let id=a().external.id;click('qr');let error=a().message;click('file');click('cancelSave');click('text');click('copy');return [error.includes('не помещаются'),a().external.id===id,a().current.devices.length]`),[true,true,4]);
  assert.deepEqual(await run(`start('create','offline');type('name','Имя');click('expand');check('mirror');click('via:1');click('issue');let pending=a().pending;click('reconcile');return [pending,a().current.name,a().current.via,a().page]`),['issue','Имя','Finland','export']);
  assert.deepEqual(await run(`start('import','offline');let p=q('.a37 mirror-picker');p.shadowRoot.querySelector('#toggle').click();click('read:camera');click('accept');let hidden=!q('.a37 mirror-picker');click('accept');type('protocol',2);access37.restart();return [hidden,!q('.a37 mirror-picker'),a().profile.protocol37]`),[true,true,2]);
  assert.deepEqual(await run(`start('devices','partial');click('more');click('revoke');click('yes');let partial=a().current.cleanup;click('finish');return [partial,a().current.cleanup,a().current.revoked]`),[true,false,true]);
  assert.deepEqual(await run(`start('mirror');let sums=[];for(let i=0;i<4;i++){sums.push(q('.a37-stats span:nth-child(3) strong')?.innerText);click('activity')}return sums`),['5','6','8','5']);
  assert.deepEqual(await run(`start("create","denied");type("name","Дом");click("issue");const old=a().draft.name;access37.setFault("");click("issue");return [old,a().current.name,a().page]`),['Дом','Дом','export']);
  assert.deepEqual(await run(`start("router");type("version",2);click("issueRouter");const v=a().external.n;access37.restart();click("reissue:"+a().external.id);click("yes");return [v,a().external.revision]`),[2,2]);
  assert.deepEqual(await run(`start("devices","expired");click("edit");check("forever");type("days",20);click("save");return [a().current.days,a().current.expired]`),[20,false]);
  assert.deepEqual(await run(`start("admin","long");click("next");click("next");click("next");click("open:19");return [a().current.unknown,!!q("[data-do37=edit]")]`),[true,false]);
  assert.deepEqual(await run(`start("pinned");click("shareProfile");click("text");access37.setFault("stale");return [a().invalid,!!q(".a37 pre")]`),[true,false]);
  assert.deepEqual(await run(`start("import","dependencies");click("read:package");const before=MigaDesign.win1412.getState().tunnel.profiles.length;click("separate");return [MigaDesign.win1412.getState().tunnel.profiles.length-before,!!q(".a37 mirror-picker")]`),[1,false]);
  assert.deepEqual(await run(`start("profile");click("replace");click("read:file");click("accept");const hidden=!q(".a37 mirror-picker");click("replace");click("read:text");click("accept");return [hidden,!!q(".a37 mirror-picker")]`),[true,true]);
  assert.deepEqual(await run(`start("devices");click("drop:2");click("yes");click("toggle");click("yes");click("toggle");click("yes");return [a().current.devices[1].revoked,a().current.enabled]`),[true,true]);
  assert.deepEqual(await run(`start("router","file");click("issueRouter");click("file");click("write");return [a().error,a().external.revision]`),[true,1]);
  await run(`start("create");type("name","Семья");type("limit",3);click("expand");check("protocol1");check("protocol2");check("mirror");click("via:1")`);
  await shot('create-expanded');
  await run(`click("issue");click("router");type("version",2);click("issueRouter")`);
  await shot('router-issued');
  await run(`start("create","offline","light");type("name","Семья");click("expand");check("mirror");click("via:1");click("issue")`);
  await shot('create-offline');
  assert.deepEqual(page.errors,[]);
  console.log('PASS Windows MIGA-37, 20 screen/theme combinations, 24 issuance variants, recovery, export and revocation');
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++) await delay(100);
  if(child.exitCode!==null&&dirname(profile)===tmpdir()&&/^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
