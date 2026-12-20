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
  assert.deepEqual(await run(`start('create');type('name','Тест');click('issue');const r=a().current;click('create');return [r.limit,r.via,r.protocol,a().draft.name,a().draft.limit]`),[1,'',0,'','1']);
  assert.equal(await run(`let count=0;
    const labels=['MIGA','AmneziaWG 2.0','AmneziaWG 3.1'];
    for(const via of [false,true])for(let protocol=0;protocol<3;protocol++){
      start('create');type('name','Проверка');type('limit','0');click('expand');
      const menu=q('[data-field37=protocol]');
      if(menu.value!=='0'||[...menu.options].map(o=>o.text).join()!==labels.join()||q('[data-field37=main],input[data-field37^=protocol]')) throw Error('Protocol picker');
      type('protocol',protocol);
      if(via){click('mirror');q('#a37-query').click();click('via:1');}
      click('issue');const r=a().current;
      if(a().page!=='export'||r.limit!==0||r.protocol!==protocol||r.via!==(via?'Finland':''))throw Error(protocol+' / '+via);
      if(!!q('[data-do37=router]')!==!!protocol)throw Error('Router visibility');
      if(protocol){
        click('router');
        if(q('.a37 select')||!q('.a37').innerText.includes(labels[protocol]))throw Error('Fixed version');
        click('issueRouter');click('text');
        if(!q('.a37 pre').innerText.includes(labels[protocol]))throw Error('Export version');
      }
      count++;
    }return count`),6);
  assert.deepEqual(await run(`start('create');click('expand');
    const size=()=>q('.a37-mirror').getBoundingClientRect().height;
    const typeServer=value=>{let i=q('#a37-query');i.value=value;i.dispatchEvent(new Event('input',{bubbles:true}))};
    const off=size(),hidden=!q('#a37-query');
    click('mirror');let blank=!q('#a37-query').value&&a().draft.via==='',on=size();
    typeServer('192.0');const open=q('#a37-options').matches(':popover-open')&&q('#a37-options').childElementCount===1;
    let listed=size();click('via:1');const first=q('#a37-query').value;
    typeServer('ger');click('via:2');const second=q('#a37-query').value;
    click('mirror'); const reset=!q('#a37-query')&&!a().draft.via;
    click('mirror');return [hidden,blank,open,off===on&&on===listed&&listed===size(),first,second,reset,q('#a37-query').value]`),
    [true,true,true,true,'Finland · 192.0.2.12','Germany · 198.51.100.7',true,'']);
  assert.deepEqual(await run(`start('router','qr');click('issueRouter');let id=a().external.id;click('qr');let error=a().message;click('file');click('cancelSave');click('text');click('copy');return [error.includes('не помещаются'),a().external.id===id,a().current.devices.length]`),[true,true,4]);
  assert.deepEqual(await run(`start('create','offline');type('name','Имя');click('expand');click('mirror');q('#a37-query').click();click('via:1');click('issue');let stopped=a().message.includes('Резервирование не начато');access37.setFault('');click('issue');return [stopped,a().current.name,a().current.via,a().page]`),[true,'Имя','Finland','export']);
  assert.deepEqual(await run(`start('import','offline');let p=q('.a37 mirror-picker');p.shadowRoot.querySelector('#toggle').click();click('read:camera');click('accept');let hidden=!q('.a37 mirror-picker');click('accept');access37.restart();return [hidden,!q('.a37 mirror-picker'),!q('.a37 select'),a().profile.access37.protocol]`),[true,true,true,2]);
  assert.deepEqual(await run(`start('devices','partial');click('remove39');click('yes');let partial=q('.a37-panel').innerText.includes('автоматически');access37.setFault('');return [partial,a().page,a().message.includes('подтвердили очистку')]`),[true,'list',true]);
  assert.deepEqual(await run(`start('mirror');let sums=[];for(const n of [0,1,3,0]){access37.setFault('transit39'+n);sums.push(q('.a37-stats span:nth-child(3) strong')?.innerText)}return sums`),['5','6','8','5']);
  assert.deepEqual(await run(`start("create","denied");type("name","Дом");click("issue");const old=a().draft.name;access37.setFault("");click("issue");return [old,a().current.name,a().page]`),['Дом','Дом','export']);
  assert.deepEqual(await run(`start("router");click("issueRouter");const v=a().current.protocol;access37.restart();click("reissue:"+a().external.id);click("yes");return [v,a().external.revision]`),[2,2]);
  assert.deepEqual(await run(`start("devices","expired");click("edit");if(!q("[data-field37=days]"))click("timed");type("days",20);click("save");return [a().current.days,a().current.expired]`),[20,false]);
  assert.deepEqual(await run(`start("admin","long");click("next");click("next");click("next");click("open:19");return [a().current.unknown,!!q("[data-do37=edit]")]`),[true,false]);
  assert.deepEqual(await run(`start("pinned");click("shareProfile");click("text");access37.setFault("stale");return [a().invalid,!!q(".a37 pre")]`),[true,false]);
  assert.deepEqual(await run(`start("import","dependencies");click("read:package");const before=MigaDesign.win1412.getState().tunnel.profiles.length;click("separate");return [MigaDesign.win1412.getState().tunnel.profiles.length-before,!!q(".a37 mirror-picker")]`),[1,false]);
  assert.deepEqual(await run(`start("profile");const rules=a().profile.manualRules;click("replace");click("read:file");click("accept");const hidden=!q(".a37 mirror-picker")&&a().profile.access37.protocol===2&&!q(".a37 select");click("replace");click("read:text");click("accept");return [hidden,!!q(".a37 mirror-picker"),a().profile.access37.protocol,a().profile.manualRules===rules]`),[true,true,0,true]);
  assert.deepEqual(await run(`start("devices");click("drop:2");click("yes");click("toggle");click("yes");click("toggle");click("yes");return [a().current.devices[1].revoked,a().current.enabled]`),[true,true]);
  assert.deepEqual(await run(`start("router","file");click("issueRouter");click("file");click("write");return [a().error,a().external.revision]`),[true,1]);
  assert.deepEqual(await run(`start("create");type("name","Алексей");click("expand");check("role");return [a().draft.role,a().draft.days,!!q("[data-field37=forever]"),!!q("[data-field37=activation]")]`),[true,"7",false,false]);
  await shot('create-admin');
  assert.equal(await run(`return !!q('[data-field37=days]')`),false);
  await run(`click("timed");type("days",14)`);
  await shot('create-timed');
  assert.equal(await run(`click("timed");click("issue");return a().current.days`),0);
  assert.equal(await run(`start("create");type("name","QA");click("expand");click("timed");click("issue");return a().current.days`),7);
  await run(`start("create");type("name","Семья");type("limit",3);click("expand");type("protocol",2)`);
  await shot('create-off');
  await run(`click("mirror");q("#a37-query").click();click("via:1")`);
  await shot('create-expanded');
  await run(`click("issue");click("router");click("issueRouter")`);
  await shot('router-issued');
  await run(`start("create","offline","light");type("name","Семья");click("expand");click("mirror");q("#a37-query").click();click("via:1");click("issue")`);
  await shot('create-offline');
  assert.equal(await run(`start('backupOwner');return q('.w1412-sv-channel').textContent.endsWith('Через зеркало Finland')`),true);
  await shot('ssh-owner');
  await run(`start('backup')`);
  assert.equal(await run(`return !!q('[data-testid=full-removal]')`),false);
  await shot('ssh-off');
  assert.equal(await run(`q('[data-testid=admin-remove]').click();return !!q('[data-option=ssh]')&&!!q('[data-option=profile]')`),true);
  await shot('ssh-remove');
  await run(`q('[data-testid=sv-modal-cancel]').click()`);
  assert.equal(await run(`const p=q('[data-ssh37] mirror-picker').shadowRoot;
    p.querySelector('#toggle').click();p.querySelector('input').click();
    [...p.querySelectorAll('#list button')].find(b=>b.textContent.includes('Germany')).click();
    return q('.w1412-sv-card-main mirror-picker')===null`),true);
  await shot('ssh-germany');
  assert.equal(await run(`click('backupSsh');return a().sshRoute`),'Germany');
  assert.equal(await run(`return !!q('[data-testid=admin-remove-miga]')`),true);
  await shot('ssh-connected');
  assert.deepEqual(await run(`q('[data-ssh37] mirror-picker').shadowRoot.querySelector('#toggle').click();
    return [a().sshRoute,q('.w1412-sv-channel').textContent.endsWith('Через зеркало 192.0.2.12')]`),['',true]);
  assert.equal(await run(`q('[data-testid=admin-remove]').click();q('[data-option=ssh]').click();
    q('[data-testid=sv-modal-confirm]').click();
    return !!q('.w1412-sv-card-main [data-ssh37]')&&!q('.w1412-sv-owner-card mirror-picker')`),true);
  assert.deepEqual(await run(`start('backup');q('[data-testid=admin-remove]').click();q('[data-option=profile]').click();
    q('[data-testid=sv-modal-confirm]').click();return [!!q('[data-ssh37]'),!!q('[data-do37=retryGrant]')]`),[false,true]);
  assert.equal(await run(`q('[data-testid=admin-ssh-toggle]').click();return !!q('[data-testid=owner-editor] [data-ssh37]')`),true);
  assert.deepEqual(await run(`start('common');return [q('.w1412-sv-card-main mirror-picker')!==null,q('.w1412-sv-owner-card mirror-picker')===null,!!q('[data-testid=admin-ssh-toggle]')]`),[true,true,true]);
  for(const screen of ['sshOnly','inviteOnly','fixedOnly']) {
    assert.deepEqual(await run(`start('${screen}');return [!!q('[data-testid=admin-remove]'),!!q('.w1412-sv-owner-card'),!!q('.w1412-sv-card-main mirror-picker')]`),[true,true,screen!=='fixedOnly']);
    if(screen==='sshOnly')await run(`const p=q('.w1412-sv-card-main mirror-picker').shadowRoot;
      p.querySelector('#toggle').click();p.querySelector('input').click();p.querySelector('#list button').click()`);
    await shot(screen);
    if(screen!=='sshOnly'){
      for(const button of ['admin-ssh-toggle','admin-ssh-credentials']){
        assert.deepEqual(await run(`q('[data-testid=${button}]').click();return [!!q('[data-testid=owner-editor]'),!!q('[data-testid=owner-editor] [data-ssh37]'),!!q('.w1412-sv-card-main mirror-picker')]`),[true,screen==='fixedOnly',screen==='inviteOnly']);
        if(button==='admin-ssh-toggle')await run(`q('[data-testid=owner-editor-cancel]').click()`);
      }
      if(screen==='fixedOnly')await run(`const p=q('[data-ssh37] mirror-picker').shadowRoot;
        p.querySelector('#toggle').click();p.querySelector('input').click();
        [...p.querySelectorAll('#list button')].find(b=>b.textContent.includes('Germany')).click()`);
      assert.deepEqual(await run(`q('[data-testid=owner-editor-save]').click();return [!!q('[data-ssh37]'),!!q('.w1412-sv-card-main mirror-picker'),q('.w1412-sv-channel').textContent.includes('По приглашению')]`),[screen==='fixedOnly',screen==='inviteOnly',true]);
      if(screen==='fixedOnly')assert.equal(await run(`return q('[data-ssh37] mirror-picker').choice`),'vps-de');
      if(screen==='inviteOnly')await run(`const p=q('.w1412-sv-card-main mirror-picker').shadowRoot;
        p.querySelector('#toggle').click();p.querySelector('input').click();p.querySelector('#list button').click()`);
      await run(`q('[data-testid=sv-notice-close]')?.click()`);
      await shot(screen+'-added');
      assert.deepEqual(await run(`q('[data-testid=admin-remove]').click();q('[data-option=ssh]').click();q('[data-testid=sv-modal-confirm]').click();
        return [q('.w1412-sv-card-main mirror-picker')?.choice,!!q('.w1412-sv-owner-card mirror-picker')]`),[screen==='fixedOnly'?'vps-de':'vps-fi',false]);
    }
  }
  for(const screen of ['sshOnly','common','fixedOnly','inviteOnly']){
    const control=screen==='sshOnly'||screen==='common'?'admin-remove-miga':'admin-remove-by-invitation';
    assert.equal(await run(`start('${screen}');q('[data-testid=admin-extras] summary').click();q('[data-testid=full-removal]')?.scrollIntoView({block:'end'});return !!q('[data-testid=${control}]')&&!!q('[data-testid=admin-remove]')`),true,screen);
    await delay(160);
    await shot('removal-'+screen);
  }
  assert.deepEqual(await run(`const st=MigaDesign.win1412.getState();st.serversAdmin.records[0].access.capabilities.removal_receipt=false;MigaDesign.win1412.render();return [!!q('[data-testid=admin-removal-plan]'),!!q('[data-testid=admin-remove-by-invitation]')]`),[true,false]);
  assert.deepEqual(page.errors,[]);
  console.log('PASS Windows MIGA-37, 20 screen/theme combinations, 6 issuance variants, recovery, export and revocation');
} finally {
  await page.close();
  for(let i=0;i<50&&child.exitCode===null;i++) await delay(100);
  if(child.exitCode!==null&&dirname(profile)===tmpdir()&&/^miga-design-cdp-[a-z0-9]+$/i.test(basename(profile)))
    await rm(profile,{recursive:true,force:true,maxRetries:3});
}
