// MIGA-37. Local, inert examples only. No networking, filesystem, clipboard or real credentials.
(() => {
  'use strict';
  const R=window.recovery39, D=window.removal45, T=window.transit42;
  let removal;
  const M = window.MigaDesign, app = M.win1412, S = M.win1412servers;
  const state = app.getState, esc = M.win1412view.esc;
  const protocols = ['MIGA', 'AmneziaWG 2.0', 'AmneziaWG 3.1'];
  const hosts = ['NewYork','Finland','Germany'], ips = ['203.0.113.10','192.0.2.12','198.51.100.7'];
  const model = () => state()?.access37;
  const server = () => S.selectedRecord(state())?.demo37;
  const target = () => server().name;
  const awg = r => r.protocol===1 || r.protocol===2;
  const route = r => r.via ? r.via + ' → ' + r.host : 'Напрямую';
  const term = r => r.expired ? 'Срок истёк' : r.days ? 'До ' + r.until : 'Бессрочно';
  const until = days => new Date(Date.now() + days*86400000).toLocaleDateString('ru-RU');
  const count = r => r.devices.filter(d => d.active).length;
  const limits = r => r.common41?'5 · общий':r.limit || 'общий';
  const problem = code => model().fault === code;
  const button = (id,label,kind='',disabled=false) =>
    `<button type="button" class="w1412-btn ${kind}" data-do37="${id}" ${disabled?'disabled':''}>${label}</button>`;
  const primary = (id,label,disabled) => button(id,label,'is-primary-quick',disabled);
  const link = (id,label) => button(id,label,'a37-link');
  const row = (...items) => `<div class="a37-row">${items.join('')}</div>`;
  const note = text => `<div class="a37-note">${text}</div>`;
  const warning = text => `<div class="a37-warning">${text}</div>`;
  const status = () => model().message ? `<div class="a37-status" role="${model().error?'alert':'status'}">${esc(model().message)}</div>` : '';
  const field = (key,label,value,type='text',opts='') => `<label class="a37-field">${label}<input type="${type}" data-field37="${key}" value="${esc(value)}" autocomplete="off" ${opts}></label>`;
  const check = (id,label,checked,disabled=false) => `<label class="a37-check"><input type="checkbox" data-field37="${id}" ${checked?'checked':''} ${disabled?'disabled':''}>${label}</label>`;
  const select = (key,label,options,value,disabled=false) => `<label class="a37-field">${label}<select data-field37="${key}" ${disabled?'disabled':''}>${options.map(([id,name])=>`<option value="${id}" ${id===value?'selected':''}>${esc(name)}</option>`).join('')}</select></label>`;
  const marked42 = (html,id) => html.replace('<button ', '<button data-testid="transit42-'+id+'" ');
  const heading = (label,back='list',caption='К приглашениям') => row(link(back,'‹ '+caption),`<h2>${label}</h2>`);
  const pager = (n,index) => n<=5 ? '' : row(button('prev','‹ Назад','',!index),`Страница ${index+1} из ${Math.ceil(n/5)}`,button('next','Далее ›','',index+1>=n/5));
  function device(id,name,active) {
    return {id,name,active,revoked:false,revision:1,activity:active?'только что':'12 мин назад',ip:'10.8.0.'+(10+id)};
  }
  function invite(host,name,id,via='',protocol=0,limit=1) {
    return {id,host,name,via,protocol,limit,enabled:true,days:0,devices:[]};
  }
  function seed(name) {
    const a = invite(name,'Дом',1,name==='NewYork'?'Finland':'',2,3);
    a.devices.push(device(1,'Ноутбук',true),device(2,'Keenetic Racer',false),device(3,'Телефон',false));
    const b = invite(name,'Работа',2,'',0,0);
    b.devices.push(device(4,'Планшет',true));
    const c = invite(name,'Администратор',3);
    c.role=true; c.claimed=true;
    const d = invite(name,'Гости',4,name==='NewYork'?'Germany':'',1,3);
    d.days=30; d.until=until(d.days);
    if(name==='Finland') for(let i=0;i<3;i++) b.devices.push(device(5+i,'Устройство '+(i+1),true));
    const rows=[a,b,c,d];
    if(name==='Finland') rows.unshift({...invite(name,'Алексей',5,'',2,3),targetIp:ips[0]});
    return {name,rows,limit:32,paused:false};
  }
  function ownerSession37(card,connected) {
    card.sshConnected=connected;
    const owner=card.sshOwners?.[0];
    if(owner) Object.assign(owner,{host:card.host,connected,confirmed:connected,bindingFingerprint:connected?card.fingerprint:''});
  }
  function start(screen='admin',fault='',theme='dark') {
    const st=app.loadScenario('servers-dark');
    Object.assign(st,{section:'invitations',serversTab:'admin',adminView:'section',adminSection:'clients'});
    const records=st.serversAdmin.records;
    records.forEach((r,i)=>{
      Object.assign(r,{displayName:hosts[i],host:ips[i],listLabelOverride:ips[i]+' · SSH владельца',demo37:seed(hosts[i])});
    });
    st.serversAdmin.selectedId=records[screen==='mirror'?1:0].id;
    S.syncServerContext(st);
    const a=st.access37={screen,fault,design45:screen==='deletion45',page:'list',index:0,serial:100};
    const r=a.current=server().rows[0];
    if (screen==='mirror') a.transit=/^transit39[013]$/.test(fault)?Number(fault.at(-1)):0;
    if (fault==='expired') {r.expired=true; r.devices.forEach(d=>d.active=false);}
    if (fault==='pause') server().paused=true;
    if (fault==='long') {
      for(let i=5;i<20;i++) {
        server().rows.push(i===19?{id:i,unknown:true}:invite(target(),'Офис '+i+' · '+'Длинное название '.repeat(9),i));
        r.devices.push(device(20+i,'Клиент '+i+' · '+'Длинное название '.repeat(9),false));
      }
    }
    if(st.tunnel.profiles.length===2) st.tunnel.profiles.push({...structuredClone(st.tunnel.profiles[1]),id:'profile-germany',profileId:'a'.repeat(32),manualRules:[],manualRuleCount:0});
    const profiles=M.win1412tunnel.routeClientProfiles(st.tunnel);
    for(const [i,p] of profiles.slice(0,3).entries()) {
      const grant=i===0 ? r : invite(hosts[i],hosts[i],i+10,'',i===1?0:1);
      if (i===0 && screen==='profile') Object.assign(grant,{via:'',protocol:0});
      Object.assign(p,{name:hosts[i],serverIp:ips[hosts.indexOf(grant.via||grant.host)],access37:grant});
      p.connectionStatus=protocols[p.access37.protocol];
    }
    M.win1412model.rememberNetwork(st,true);
    a.profile=profiles[0];
    a.incoming=r;
    if(['sshOnly','inviteOnly','fixedOnly','common','retry41'].includes(screen)) {
      Object.assign(st,{section:'servers',adminView:'card'});
      const ssh=screen==='sshOnly'||screen==='retry41', fixed=screen==='fixedOnly', owner=ssh||screen==='common';
      const card=records[0];
      profiles[2].access37.protocol=0;
      Object.assign(card,{profileInternalId:ssh?null:profiles[0].id,hasSsh:owner,sshConnected:owner,
        kind:ssh?'ssh':'invitation',localMirrorKey37:ssh?card.id:(fixed?'ssh-':'grant-')+card.id,fixedEntry37:fixed,invitationOnly37:!ssh,
        channelLabelOverride:ssh?'SSH · Ключ проверен':'По приглашению · Администратор'+(fixed?' · Через зеркало '+ips[1]:''),
        situationOverride:'VPN работает · версия 1.4.4 · сеансов 2',showDashboard:true});
      card.hasConfirmedVpn=!ssh;
      if(!ssh) Object.assign(card.access.capabilities,{removal_preview:true,removal_receipt:true});
      if(screen==='retry41') {
        card.retry41=true;
        card.channelLabelOverride='SSH подключён · через Finland';
        card.situationOverride='Проверка доступа к службе';
      }
      if(owner) ownerSession37(card,true);
      else {card.sshOwners=[];card.sshUser='';}
    } else if(screen==='backup'||screen==='backupOwner') {
      Object.assign(st,{section:'servers',adminView:'card'});
      profiles[2].access37.protocol=0;
      records[0].profileInternalId=profiles[0].id;
      records[0].hasConfirmedVpn=false;
      ownerSession37(records[0],false);
      a.backupId=records[0].id;
      a.entryLabel=screen==='backupOwner'?hosts[1]:ips[1];
    } else if(['profile','pinned','import','mixed'].includes(screen)) {
      Object.assign(st,{section:'servers',serversTab:'vpn',adminView:'list'});
      a.dialog=screen==='import'?'source':screen==='mixed'?'mixed':'profile';
    } else if(screen==='create') create();
    else if(screen==='router') router();
    else if(['devices','maintenance'].includes(screen)) a.page=screen;
    if(screen==='awgPorts') Object.assign(st,{section:'servers',adminView:'section',adminSection:'ports'});
    if(['admin','mirror','devices'].includes(screen)){
      if(fault==='twins39') r.devices=['Windows','Windows','Android','Android'].map((name,i)=>device(i+1,name,i<2));
      if(fault==='empty39' && screen!=='devices') server().rows=[];
      if(fault==='pending39') {r.pending39=true;r.devices=[];}
    }
    st.themePreference=theme;
    render();
    if(screen==='awgPorts') document.querySelector('[data-awg-ports]')?.scrollIntoView({block:'nearest'});
  }
  function start45(condition,theme) {
    removal?.dispose();
    removal=D.create(entry=>{
      const a=model();
      if (!a?.design45) return;
      const s=state().serversAdmin.records.map(record=>record.demo37).find(record=>record?.design45);
      if (!s) return;
      if (entry.closed) {
        s.rows=s.rows.filter(r=>r.id!==entry.id);
        if (a.current?.id===entry.id && a.page==='edit') move('list');
      }
      render(true);
    },condition);
    restart45(theme);
  }
  function start42(condition,theme='dark',view='list') {
    clearTimeout(model()?.transit42?.timer);
    start('admin','',theme);
    const a=model(), [main,direct,,legacy]=server().rows;
    a.transit42=T.create(condition);
    Object.assign(main,{name:'Рабочий ноутбук',transit42:{mode:'auto',revision:3}});
    Object.assign(direct,{name:'Планшет напрямую'});
    Object.assign(legacy,{name:'Домашний Keenetic · резервная точка для загородного дома'});
    if(view==='create') create();
    if(view==='details') move('details42');
    render();
  }
  function change42(value) {
    const a=model();
    a?.transit42?.set(value,()=>{if(model()===a) render(true);});
  }
  function details42() {
    const a=model(),r=a.current;
    return heading('Сведения о маршруте','edit','К приглашению')+
      `<b class="transit42-route-name">${esc(r.name)}</b>`+
      T.diagnostics(r,a.transit42,{mirror:r.via,server:r.host,
        protocol:protocols[r.protocol],address:ips[hosts.indexOf(r.via)],
        active:green(r),paused:server().paused});
  }
  function restart45(theme=state().themePreference) {
    start('deletion45','',theme);
    const s=server();
    s.limit=64;
    s.design45=true;
    s.rows=D.fixtures.filter(x=>!removal.closed(x.id)).map(x=>{
      const r=invite(target(),x.name,x.id,x.mirror?'Finland':'',x.protocol||0,x.limit);
      Object.assign(r,{expired:x.state==='expired',enabled:x.state!=='disabled',revoked:x.state==='revoked',
        pending39:x.state==='unfinished',stalled45:x.state==='stalled'});
      r.devices=Array.from({length:x.sessions||0},(_,i)=>device(120+i,'Устройство '+(i+1),true));
      return r;
    });
    model().current=s.rows[0];
    render();
  }
  function removalStatus(r) {
    const text=removal.status(r.id);
    return text ? `<p class="miga45-status" role="${removal.statusRole(r.id)}">${esc(text)}</p>` : '';
  }
  function render(keep=false) {
    const selector=model().dialog?'.a37-dialog':'.a37-panel';
    const y=keep?document.querySelector(selector)?.scrollTop:0;
    app.render();
    const pane=document.querySelector(selector);
    if(pane) pane.scrollTop=y||0;
    if(model().message) pane?.querySelector('.a37-status')?.scrollIntoView({block:'center'});
  }
  function say(message,error=false) {
    Object.assign(model(),{message,error});
  }
  function fail(message) { say(message,true); }
  function move(page) {
    Object.assign(model(),{page,index:0,dialog:null,confirm:null,media:null,format:null,search:'',pending:null});
    say('');
  }
  function create() {
    move('create');
    model().draft={...invite(target(),'',0),limit:'1',days:'7'};
  }
  function router() {
    const a=model();
    move('router');
    a.draft={deviceName:'Keenetic'};
    if(problem('key')) { a.page='devices'; fail('Закрытый ключ утерян. Выберите «Перевыпустить» у устройства.'); }
  }
  function stats() {
    const s=server(),a=model(), unknown=problem('stats');
    const own=s.paused?0:s.rows.reduce((n,r)=>n+(r.unknown||r.targetIp?0:count(r)),0);
    const transit=s.paused?0:s.name==='Finland'?a.transit??0:0;
    const metric=(title,n)=>`<span>${title} <strong>${unknown?'Нет данных':n}</strong></span>`;
    return `<div class="a37-stats"><div class="a39-metrics">${metric('Собственные',own)}${metric('Транзитные',transit)}${metric('Всего',own+transit)}
      </div></div>`;
  }
  function limitsFooter(s,a) {
    return '<div class="a39-footer"><span>Общий лимит · '+s.limit+'</span>'+button('limit',a.limitOpen?'Свернуть':'Настроить')+'</div>'+
      (a.limitOpen?row(field('max','Максимум подключений',a.draft.max,'number','min="1" max="512"'),button('saveLimit','Сохранить лимит сервера')):'');
  }
  function stateLabel(r) {
    return r.pending39?'Настройка не завершена':r.deleted?'Удалено':r.revoked?'Отозвано':r.expired?'Срок истёк':!r.enabled?'Отключено':r.role&&!r.claimed?'Ожидает активации':'Действует';
  }
  const green = r => !r.deleted && !r.revoked && !r.expired && r.enabled;
  function list() {
    const s=server(),a=model();
    if(a.design45&&s.design45) return list45(s);
    return '<div class="a39-summary"><div class="a39-actions">'+primary('create','Создать приглашение',a.transit42&&T.locked(a.transit42.condition))+button('refresh','Обновить приглашения')+'</div>'+stats()+'</div><div class="a39-list">'+status()+
      (a.stats41&&problem('stats')?warning('Нет данных · сервер не передал статистику по приглашениям.'):'')+
      (R.queue(s,a.fault)?warning(esc(R.queue(s,a.fault))):'')+
      (R.warnings[a.fault]?warning(R.warnings[a.fault]):'')+
      (!s.rows.length?note('Пока нет приглашений'):'')+(s.paused?warning('VPN и транзит приостановлены. Управление доступно.'):'')+
      s.rows.slice(a.index*5,a.index*5+5).map(r=>{
        if(r.targetIp) return `<button class="a37-entry" data-do37="open:${r.id}" data-transit-row>
          <span class="w1412-inv-icon">${esc(r.name[0])}</span>
          <span><b>${esc(r.name)} — Зеркало ${esc(r.targetIp)}</b>${note(stateLabel(r))}${note(protocols[r.protocol])}</span>
          <span class="a37-end">${problem('stats')?'Нет данных':`${a.stats41?'Транзитных':'Подключения'} ${s.paused?0:a.transit??0} / ${limits(r)}`}</span>
        </button>`;
        const title=r.unknown?'ID '+r.id:esc(r.name);
        const info=r.unknown?'Сведения недоступны':`${r.role?'Администратор · ':''}${route(r)} · ${term(r)} · ${stateLabel(r)}`;
        return `<button type="button" class="a37-entry" data-do37="open:${r.id}" ${a.transit42&&r.via?'data-testid="transit42-'+(r.transit42?'route':'legacy-route')+'"':''}>
          <span class="w1412-inv-icon">${esc((r.name||'?')[0].toUpperCase())}</span>
          <span><b>${title}</b>${note(info)}${r.unknown?'':note(protocols[r.protocol])}</span>
          <span class="a37-end">${r.unknown||problem('stats')?'Нет данных':`${a.stats41&&awg(r)?'Сеансов':'Подключения'} ${s.paused?0:count(r)} / ${limits(r)}${note('Устройств · '+r.devices.filter(d=>!d.revoked).length)}`}</span>
        </button>`;
      }).join('')+pager(s.rows.length,a.index)+'</div>'+limitsFooter(s,a);
  }
  function list45(s) {
    const entries=s.rows.map(r=>`<button type="button" class="a37-entry" data-do37="open:${r.id}">
      <span class="w1412-inv-icon">${esc(r.name[0])}</span>
      <span><b>${esc(r.name)}</b>${note(`${protocols[r.protocol]} · ${r.via?'Через зеркало · '+r.via:'Напрямую'} · VPN · ${r.stalled45?'Удаление не завершено':stateLabel(r)}`)}${removalStatus(r)}</span>
      <span class="a37-end">Сеансов ${count(r)} / ${limits(r)} ›</span>
    </button>`).join('');
    return '<div class="a39-summary">'+row(primary('create','Создать приглашение'),button('refresh','Обновить приглашения'))+stats()+'</div>'+
      '<div class="a39-list">'+status()+removal.notices().map(text=>`<p class="miga45-status" role="status">${esc(text)}</p>`).join('')+
      (entries||note('Пока нет приглашений'))+'</div>'+limitsFooter(s,model());
  }
  function editor45(r,d) {
    const busy=removal.busy(r.id);
    return row(link('list','‹ К приглашениям'))+'<h2>Изменить приглашение</h2>'+
      note('ID DEMO-'+r.id+' · ревизия 0')+removalStatus(r)+
      '<fieldset class="miga45-editor" '+(busy?'disabled':'')+'>'+
      row(field('name','Имя',d.name),field('limit','Количество',d.limit,'number','min="0" max="512"'))+
      '<details class="miga45-extra" open><summary>Дополнительно</summary><div>'+
      note('Количество — предел одновременных подключений по приглашению. При 0 действует общий лимит сервера.')+
      row(field('days','Срок в днях (0 — бессрочно, пусто — без изменения)',d.days,'number','min="0"'),
        check('role','Администратор',d.role))+note('Только подключение к VPN.')+'</div></details>'+
      row(primary('save','Сохранить изменения'),button('disconnect','Отключить текущие сеансы…'),
        button('delete45',D.label))+ '</fieldset>'+status();
  }
  const mirrorLabel = name => name ? name+' · '+ips[hosts.indexOf(name)] : '';
  function mirrorField(d) {
    return `<div class="a37-mirror">
      <label for="a37-toggle">Через зеркало</label>
      <div class="a37-mirror-row">
        <button id="a37-toggle" type="button" role="switch" aria-checked="${!!d.mirror}" data-do37="mirror"></button>
        ${d.mirror?`<label class="a37-field a37-search">
          <input type="text" id="a37-query" aria-label="Имя или IP зеркала" autocomplete="off" placeholder="Имя или IP сервера"
            value="${esc(mirrorLabel(d.via))}" aria-controls="a37-options" aria-expanded="false">
          </label><div id="a37-options" popover="manual"></div>`:''}
      </div></div>`;
  }
  function positionChoices() {
    const list=document.querySelector('#a37-options:popover-open');
    if(!list) return;
    const input=document.getElementById('a37-query');
    const box=input.getBoundingClientRect(), frame=input.closest('.w1412-app').getBoundingClientRect();
    const above=box.top-Math.max(frame.top,0)-6;
    const below=Math.min(innerHeight,frame.bottom)-box.bottom-6;
    const up=below<115 && above>below;
    Object.assign(list.style,{width:box.width+'px',maxHeight:Math.max(0,up?above:below)+'px',
      left:box.left+'px',top:up?'auto':box.bottom+4+'px',bottom:up?innerHeight-box.top+4+'px':'auto'});
  }
  function showChoices(input) {
    const list=document.getElementById('a37-options');
    const q=input.value===mirrorLabel(model().draft.via)?'':input.value.trim().toLowerCase();
    const items=state().serversAdmin.records.filter(r=>r.demo37&&r.displayName!==target() && !problem('none') && !problem('old'));
    list.innerHTML=items.filter(r=>(r.displayName+' '+r.host).toLowerCase().includes(q))
      .map(r=>button('via:'+hosts.indexOf(r.displayName),r.displayName+' · '+r.host,'a37-choice')).join('') ||
      note(!items.length?(problem('old')?'Обновите MIGA на зеркале. Выбранный протокол не поддерживается.':'Нет подходящих VPS. Добавьте совместимый сервер без цепочки зеркал.'):'Ничего не найдено');
    if(!list.matches(':popover-open')) list.showPopover();
    input.setAttribute('aria-expanded','true');
    positionChoices();
  }
  function hideChoices() {
    const list=document.querySelector('#a37-options:popover-open');
    if(!list) return;
    const input=document.getElementById('a37-query');
    input.value=mirrorLabel(model().draft.via);
    input.setAttribute('aria-expanded','false');
    list.hidePopover();
  }
  for(const type of ['resize','scroll']) window.addEventListener(type,positionChoices,true);
  for(const type of ['click','focusin']) document.addEventListener(type,e=>{
    if(e.target.id==='a37-query') showChoices(e.target);
    else if(!e.target.closest('#a37-options')) hideChoices();
  },true);
  document.addEventListener('input',e=>{
    if(e.target.id==='a37-query') showChoices(e.target);
  },true);
  document.addEventListener('keydown',e=>{
    const list=document.querySelector('#a37-options:popover-open');
    if(!list) return;
    if(e.key==='Enter'&&e.target.id==='a37-query') {
      e.preventDefault();
      list.querySelector('button')?.click();
    } else if(e.key==='Escape') { e.stopImmediatePropagation(); hideChoices(); }
  },true);
  function editor(editing) {
    const a=model(),d=a.draft;
    if(editing&&a.design45) return editor45(a.current,d);
    const transit=a.transit42, r=editing?a.current:null;
    const forRoute=transit&&d.via;
    const op=d.transit42Operation, busy=transit&&T.pending(op);
    const readOnly=transit&&T.locked(transit.condition);
    const settings=forRoute?T.setting(d.transit42Mode || (r?T.modeOf(r):'auto'),transit,editing,busy,d.via,target()):'';
    const extra = editing ? '' : '<div class="a37-connection">'+select('protocol','Протокол',protocols.map((label,index)=>[index,label]),d.protocol,d.role)+
      mirrorField(d)+'</div>'+settings+
      (d.role?note('Одноразовое приглашение на одно устройство. Управление и удаление MIGA доступны только через MIGA.'):
        problem('denied')?note('Нет прав на выдачу приглашения администратора.'):'');
    return (busy?'<h2>'+(editing?'Изменить приглашение':'Создать приглашение')+'</h2>':
      heading(editing?'Изменить приглашение':'Создать приглашение',editing&&!transit?'devices':'list',editing&&!transit?'К устройствам':'К приглашениям'))+
      (transit&&r?.via&&!busy?row(marked42(button('details42','Сведения о маршруте'), 'details'),button('devices','Устройства','',readOnly)):'')+
      `<fieldset ${a.pending||readOnly||busy?'disabled':''}>${row(field('name','Имя',d.name,'text',''),field('limit','Количество',d.limit,'number','min="0" max="512"'+(d.role?' disabled':'')),editing?'':transit?marked42(primary('issue','Создать'),'save'):primary('issue','Создать'))}
      ${editing?note(transit?'Для смены зеркала или протокола устройства создайте новое приглашение.':'Для смены маршрута или протокола создайте новое приглашение.'):`<button type="button" class="a37-disclosure" ${transit?'data-testid="transit42-advanced"':''} data-do37="expand" aria-expanded="${d.expanded===true}">Дополнительно</button>`}
      ${editing||d.expanded?`<div class="a37-extra">
       ${note('Количество — предел одновременных подключений по приглашению. При 0 действует общий лимит сервера.')}
       ${editing?'':row(check('role','Администратор',d.role,problem('denied')||awg(d)),awg(d)?note('AmneziaWG · только VPN-доступ.'):'')}
       <div class="a37-mirror-row">
        <button id="a37-term" type="button" role="switch" aria-checked="${!!d.timed}" data-do37="timed"></button>
        <label for="a37-term">Ограничить срок приглашения</label>
        ${d.timed?`<input type="number" min="1" aria-label="Срок в днях" data-field37="days" value="${esc(d.days)}" style="width:84px"> дней`:''}
       </div>
       ${editing?settings:extra}</div>`:''}
      ${editing?(transit?marked42(primary('save','Сохранить изменения'),'save'):primary('save','Сохранить изменения')):''}</fieldset>`+
      (transit?T.operationText(op,label=>marked42(button('retry42',label),'retry')):'')+status()+pending();
  }
  function pending() {
    const p=model().progress39;
    if(p) return p.waiting?button('stop39','Отмена'):p.renew?primary('renew39','Перевыпустить'):
      row(primary('reconcile','Проверить результат'),p.cancel?button('undo','Отменить настройку'):'');
    return model().pending?row(primary('reconcile','Проверить результат'),button('undo','Отменить настройку')):'';
  }
  function devices() {
    const a=model(),r=a.current;
    if(r.targetIp||r.pending39) return heading(esc(r.name))+
      note((r.targetIp?'Finland → NewYork · '+r.targetIp:route(r))+' · '+protocols[r.protocol])+
      warning(r.pending39?'Настройка не завершена. Доступ ещё не выдан.':'На зеркале можно отключить только этот маршрут.')+
      button('remove39',R.label(r),'a37-danger')+status();
    if(r.unknown) return heading('ID '+r.id)+note('Получен только идентификатор. Сведения недоступны.')+button('refresh','Обновить');
    const active=green(r),statsLost=problem('stats');
    const access=`<b>${stateLabel(r)}</b> · ${term(r)} · ${route(r)} · подключений ${statsLost?'нет данных':server().paused?0:count(r)} / ${limits(r)}`;
    return heading(esc(r.name))+access+note(protocols[r.protocol])+
      row(button('edit','Изменить'),button('toggle',r.enabled?'Отключить':'Включить','',r.expired||r.revoked),
        awg(r)?button('router','Роутер / AmneziaWG','',!active):'',
        active&&!r.role?button('share','Поделиться'):'',link('more','Действия ⋯'))+
      (a.more?row(button('disconnect','Отключить текущие сеансы…','',!count(r)),
        !r.role?button('promote','Пригласить администратора…'):'',
        r.via?'':button('revoke','Отозвать доступ…','',r.revoked)+button('delete','Удалить приглашение…','a37-danger')):'')+
      (r.via?row(button('remove39',R.label(r),'a37-danger')):'')+status()+
      (problem('missing39')?warning(R.warnings.missing39):deviceBody());
    function deviceBody(){return (r.cleanup?row(warning('Доступ на цели заблокирован. '+r.via+' ещё не подтвердил очистку транзита.'),button('finish','Продолжить очистку')):'')+
      (r.via?note('Зеркало закреплено. Для другого маршрута создайте и импортируйте новое приглашение, для Keenetic — новый .conf. '+link('create','Создать приглашение')):'')+
      (r.devices.length?r.devices.slice(a.index*5,a.index*5+5).map(d=>{
        const label=d.revoked?'Ключ отозван':!active?'Нет доступа':statsLost?'Нет данных':d.active&&!server().paused?protocols[r.protocol]+' · активно':'Нет подключения';
        const traffic=statsLost?'Нет данных':d.activity?`Активность · ${d.activity} · получено 28 МБ · отправлено 4 МБ`:'Активности ещё не было';
        return `<div class="a37-device"><div><b>${esc(d.name)}</b> · ${label}
          ${note(esc(r.name)+' · №'+d.id+' · '+d.ip+' · '+traffic)}</div>
          ${d.revoked?'':row(awg(r)?link('reissue:'+d.id,'Перевыпустить'):'',link('drop:'+d.id,'Отозвать'))}</div>`;
      }).join(''):note('Нет выданных устройств.'))+pager(r.devices.length,a.index);
  }
  }
  function routerForm() {
    const a=model(),d=a.draft,r=a.current;
    if(!green(r)) return heading('Роутер / AmneziaWG','devices','К устройствам')+warning(stateLabel(r)+'. Перед выдачей проверьте срок и включите доступ.');
    return heading('Роутер / AmneziaWG','devices','К устройствам')+note(esc(r.name)+' · '+route(r)+' · '+term(r))+
      `<fieldset ${a.pending?'disabled':''}>${row(field('deviceName','Имя устройства',d.deviceName,'text','maxlength="256"'),'<b>'+protocols[r.protocol]+'</b>')}
      ${note('Отдельные ключ и IP. Устройство займёт одно место из общего лимита при подключении.')}
      ${warning('Файл, текст и QR содержат один закрытый ключ. Передавайте его только владельцу устройства. Скопировать его можно только сейчас.')}
      ${primary('issueRouter','Выдать конфигурацию')}</fieldset>`+status()+pending();
  }
  function exportView() {
    const a=model(),r=a.shared||a.current,d=a.external;
    const summary=d?esc(d.name)+' · '+protocols[r.protocol]+' · '+d.ip+' · '+route(r):
      esc(r.name)+' · '+protocols[r.protocol]+' · '+term(r);
    const text=d?`Демонстрация · ${protocols[r.protocol]} · №${d.id}–${d.revision}\n[Interface]\nAddress = ${d.ip}/32\nPrivateKey = [скрыт]\n[Peer]\nEndpoint = ${ips[hosts.indexOf(r.via||r.host)]}:${r.protocol===1?51820:51831}`:'Демонстрация MIGA · №'+r.id;
    return (a.dialog?'':heading(d?'Конфигурация готова':'Приглашение готово','devices','К устройствам'))+
      (r.issued39&&!d&&!a.dialog?note(r.via?r.via+' и '+r.host+' подтвердили выдачу.':r.host+' · проверка пройдена.'):'')+
      (a.invalid?status():`<b>${summary}</b>`+
      (d?warning('Закрытый ключ присутствует в файле, тексте и QR. Все копии дают один доступ. После закрытия потребуется перевыпуск.'):
        note(r.role?'Одноразовое приглашение администратора. Используйте только на одном устройстве.':'Другое устройство получит свои ключи и IP. Лимит подключений общий. Персональные ключи не передаются.'))+
      row(primary('file',d?'Сохранить .conf…':'Сохранить .miga…'),button('text','Текст'),button('qr','QR-код'),!d&&!r.role?button('package','Пакет с доступом'):'')+
      status()+(a.media==='qr'?`<div class="a37-qr">${M.invitationQR.svg(text)}</div>`:
        a.media==='text'?`<pre>${esc(text)}</pre>${button('copy','Скопировать') }`:
        a.media==='file'||a.media==='package'?row(note('Загрузки / MIGA-'+(d?'device-'+d.id+'.conf':a.media==='package'?'user.miga':'invite.miga')),button('write','Сохранить'),link('cancelSave','Отмена')):'')+
      (d?`<details><summary>Как подключить Keenetic</summary>Сохраните .conf. В разделе других подключений Keenetic импортируйте файл без правок в совместимый клиент ${protocols[r.protocol]}. Включите подключение и назначьте его нужным устройствам в политике доступа. Правила MIGA не переносятся. При сбое выход в интернет зависит от политики роутера.</details>`:
        !a.dialog?row(button('import','Открыть в MIGA'),awg(r)?button('router','Роутер / AmneziaWG'):'',button('create','Создать ещё')):''));
  }
  function maintenance() {
    const a=model();
    return heading('Обслуживание')+note('Управление через MIGA сохраняется при паузе VPN.')+
      row(button('pause',server().paused?'Возобновить VPN':'Приостановить VPN'),button('ports','Сменить порты…'),button('rollback','Откат версии…'),button('remove','Удаление MIGA…'))+
      status()+[1,2].map(n=>`<div class="a37-device"><div><b>${protocols[n]}</b>${note(a.services?.[n]||'Работает')}</div>${row(...['Установить','Обновить','Проверить','Восстановить'].map((op,i)=>link('service:'+n+':'+i,op)))}</div>`).join('')+
      note('Сторонние интерфейсы, порты и маршруты AmneziaWG не изменяются.');
  }
  function clients() {
    const a=model(),s=server();
    if(a.host!==s.name) {
      if(a.host) move('list');
      a.host=s.name;
    }
    const views={list,create:()=>editor(false),edit:()=>editor(true),devices,details42,router:routerForm,export:exportView,maintenance};
    return `<div class="w1412-clients-root"><div class="a37 a37-panel" data-page37="${a.page}">${views[a.page]()}</div></div>`;
  }
  function picker(p) {
    return `<mirror-picker mode="${p?'edit':'add'}" target="${esc(p?.id||'import37')}"></mirror-picker>`;
  }
  function profileView() {
    const a=model(),p=a.profile,r=p.access37;
    return note(esc(p.name)+' · '+term(r))+
      note('Протокол · '+protocols[r.protocol])+
      (!r.via?picker(p):'')+status()+
      row(primary('connect',a.error?'Повторить':'Подключиться'),button('replace','Заменить приглашение'),button('shareProfile','Поделиться','',!!r.role))+
      note('Для смены протокола замените приглашение. Правила сохранятся.')+
      link('mixed','Посмотреть назначения');
  }
  function source() {
    const a=model(),p=a.replacing?a.profile:null;
    return row(button('read:file','Из файла'),button('read:text','Ввести текст'),button('read:camera','Камера'),button('read:qr','Изображение QR'),button('read:package','Пакет'))+
      (p?.access37.via?'':picker(p))+status();
  }
  function preview() {
    const a=model(),r=a.incoming;
    const conflict=problem('dependencies')&&(r.via||awg(r));
    return `<b>${r.host} · ${term(r)}</b>`+note(protocols[r.protocol])+
      (!r.via?picker(a.replacing?a.profile:null):'')+
      (conflict?warning('Этот профиль используют как зеркало для VPN «Работа», управления Germany и SSH. Замена прервёт их соединения.'):
        note(a.replacing?'Правила и имя сохранятся. Предыдущее приглашение останется действующим до отзыва.':
          r.role?'Приглашение администратора активируется на одном устройстве.':'Доступ к VPN. Ключи устройства не передаются.'))+
      status()+row(primary(conflict?'separate':'accept',conflict?'Создать отдельный профиль':a.error?'Повторить':a.replacing?'Заменить':'Добавить'),link('source','‹ Назад'));
  }
  function mixed() {
    return [['Telegram','Finland','MIGA'],['YouTube','Finland → NewYork','AmneziaWG 3.1'],['Браузер','Germany','AmneziaWG 2.0'],['Остальное','Напрямую','']]
      .map(([title,via,p],i)=>`<div class="a37-device"><b>${title}</b><div>${via}${note(p)}</div>${i===1&&model().stopped?warning('Трафик заблокирован'):''}</div>`).join('')+
      row(button('stopTarget',model().stopped?'Восстановить NewYork':'Остановить NewYork'),link('rules','Открыть правила'))+status();
  }
  function overlays() {
    const a=model(),c=a.confirm;
    if(!a.dialog&&!c) return '';
    const views={source:['Добавить сервер',source],profile:['Профиль VPN',profileView],preview:['Приглашение MIGA',preview],
      share:['Поделиться',exportView],mixed:['Выборочный режим',mixed]};
    const [title,body]=c?[c.title,()=>warning(c.text)+row(primary('yes',c.action),button('no','Отмена'))]:views[a.dialog];
    return `<div class="w1412-boundary-backdrop w1412-sv-dialog-backdrop"><div role="dialog" aria-modal="true" aria-label="${title}" class="w1412-boundary-dialog w1412-sv-dialog a37 a37-dialog">
      <div class="a37-caption"><h2>${title}</h2>${link(c?'no':'close','<span aria-label="Закрыть">×</span>')}</div>${body()}</div></div>`;
  }
  function ask(id,title,text,action) { model().confirm={id,title,text,action}; }
  function checkOperation(action,via) {
    const a=model();
    const reasons={
      denied:`У текущей учётной записи нет прав на ${via||target()}. Восстановите права и повторите.`,
      management:`Сначала восстановите управление ${target()}. Прямое подключение SSH не выполнено.`,
      conflict:'Параметры исходного запроса изменились. Начните новую выдачу. Доступ не изменён.',
      old:'Обновите MIGA на сервере для выбранного протокола и ограничений.',
      ports:'Порт и интерфейс заняты сторонней AmneziaWG. Свободный диапазон не найден. Изменений нет.',
      capacity:'На цели достигнут общий лимит подключений.',
      transit:'На зеркале исчерпан лимит транзита.'
    };
    if(reasons[a.fault]) { fail(reasons[a.fault]); return false; }
    if(problem('lost') || (via==='Finland' && problem('offline'))) {
      a.pending=action;
      if(a.draft) a.draft.expanded=false;
      fail(`${via||target()} не отвечает. Результат операции пока неизвестен. Проверьте его перед повтором.`);
      return false;
    }
    return true;
  }
  function save(editing,confirmed,retry42=false,transit42Result=null) {
    const a=model(),d=a.draft;
    if(!d.name.trim()) return fail('Введите имя.');
    if(!/^\d+$/.test(d.limit)||+d.limit>512) return fail('Количество — целое число от 0 до 512.');
    const keepExpiry=editing&&d.timed&&+d.days===a.current.days;
    if(d.timed&&!keepExpiry&&(!/^\d+$/.test(d.days)||+d.days<1||+d.days>365000)) return fail('Проверьте срок доступа в днях.');
    if(!protocols[d.protocol] || (d.role&&awg(d))) return fail('Выберите допустимый протокол. Для администратора требуется MIGA.');
    if(d.mirror&&!d.via) {d.expanded=true; return fail('Выберите подходящее зеркало.');}
    if(d.role&&+d.limit!==1) return fail('Для администратора укажите количество 1.');
    if(editing&&!confirmed&&+d.limit&&+d.limit<count(a.current))
      return ask('reduce','Снизить лимит?',`Завершатся подключения сверх нового лимита. Сейчас активно ${count(a.current)}, останется ${d.limit}.`,'Снизить лимит');
    const reason=R.check(d.name,target(),d.via,a.fault);
    if(reason) return fail(reason);
    if(a.transit42&&T.locked(a.transit42.condition)) return;
    if(a.transit42&&d.via&&!transit42Result) {
      return T.request(a.transit42,d,a.current,editing,
        ()=>model()===a&&a.draft===d&&a.page===(editing?'edit':'create'),
        ()=>{render(true); T.revealOperation();}, result=>save(editing,confirmed,false,result||{}), retry42);
    }
    if(!editing && (a.progress39=R.progress(a.fault,d.via,target()))) {
      a.pending='issue';
      say(a.progress39.message);
      if(a.progress39.waiting||problem('lost39')) setTimeout(()=>{
        if(model()===a&&a.pending==='issue'&&a.draft===d&&server()?.name===a.host){run('reconcile');render();}
      },2000);
      return;
    }
    if(!checkOperation(editing?'save':'issue',d.via)) return;
    const days=d.timed?+d.days:0;
    if(editing) {
      const r=a.current;
      const preserveExpiry=keepExpiry||(a.design45&&d.days==='');
      const updatedDays=a.design45?+d.days:days;
      Object.assign(r,{name:d.name.trim(),limit:+d.limit,...(a.design45?{role:d.role}:{}),...(preserveExpiry?{}:{days:updatedDays,until:until(updatedDays),expired:false})});
      if(r.limit) r.devices.filter(x=>x.active).slice(r.limit).forEach(x=>x.active=false);
      if(transit42Result?.mode) r.transit42=transit42Result;
      move(a.design45||a.transit42?'list':'devices');
      say('Изменения сохранены.');
    } else {
      const r=invite(target(),d.name.trim(),++a.serial,d.via,d.protocol,+d.limit);
      Object.assign(r,{role:d.role,days,until:until(days)});
      if(transit42Result?.mode) r.transit42=transit42Result;
      r.issued39=true;
      server().rows.unshift(r);
      a.current=r;
      showExport();
      if(!a.transit42&&!r.role&&awg(r)) queueMicrotask(()=>model()?.current===r&&model()?.page==="export"&&window.flow41?.start(false,"share41",document.getElementById("fault37").value,document.getElementById("theme37").value,{name:r.name,via:r.via,protocol:protocols[r.protocol],limit:r.limit,term:term(r)}));
    }
  }
  function showExport(device=null) {
    move('export');
    Object.assign(model(),{external:device,shared:null,invalid:false});
  }
  function consumeFault() { model().fault=''; }
  function readSource(method) {
    const a=model(),r=a.incoming;
    a.local=localSnapshot();
    if(problem('damaged')||problem('old')||problem('conflict')||problem('file')&&method==='file') {
      fail(problem('file')?'Нет доступа к файлу. Выберите другой способ.':'Не удалось подтвердить формат, протокол или маршрут. Доступ не активирован. Профиль не изменён.');
      consumeFault();
      return;
    }
    if(r.via) a.local=null;
    a.dialog='preview';
  }
  function connect(r) {
    const a=model();
    const errors={offline:'Сервер недоступен. Повторите попытку. Для другого маршрута получите и импортируйте новое приглашение.',
      denied:'Сервер запретил подключение.',expired:'Срок доступа истёк. Обратитесь к администратору.',
      capacity:'Достигнут общий лимит подключений.',transit:'Нет свободных подключений.',pause:'Доступ временно приостановлен.',lost:'Ответ потерян. Повторите проверку без новой активации.'};
    if(!green(r)||errors[a.fault]) {
      fail(errors[a.fault]||stateLabel(r));
      if(problem('offline')||problem('lost')) consumeFault();
      return false;
    }
    return true;
  }
  function accept(separate) {
    const a=model(),r=a.incoming,profiles=state().tunnel.profiles;
    const pick=document.querySelector('.a37 mirror-picker');
    if(pick&&!pick.check()) return fail('Проверьте выбранное зеркало.');
    if(!connect(r)) return;
    if(r.role&&r.claimed) return fail('Приглашение администратора уже активировано.');
    if(r.role) r.claimed=true;
    const id='demo-'+ ++a.serial;
    const p=!separate&&a.replacing?a.profile:{...structuredClone(a.profile),name:r.host+(separate?' · отдельный':''),id,manualRules:[],manualRuleCount:0};
    Object.assign(p,{access37:r,connectionStatus:protocols[r.protocol],serverIp:ips[hosts.indexOf(r.via||r.host)],profileId:id.padEnd(32,'0'),storedCredentialId:id});
    if(!profiles.includes(p)) profiles.push(p);
    for(const list of [state().tunnel.persistedProfiles,state().tunnel.appliedProfiles]) {
      const index=list.findIndex(x=>x.id===p.id);
      if(index<0) list.push(structuredClone(p));
      else list[index]=structuredClone(p);
    }
    a.profile=p;
    a.dialog='profile';
    a.rememberChoice=r.via?'':pick?.choice||'';
    a.replacing=false;
    say('Доступ сохранён. Правила других профилей не изменились.');
  }
  function run(id,confirmed=false) {
    const [action,param,option]=id.split(':'),a=model(),s=server(),r=a.current,d=a.draft;
    const dev=r.devices?.find(x=>x.id===+param);
    say('');
    switch(action) {
      case 'retryGrant': a.retried=true; break;
      case 'backupSsh': {
        const picker=document.querySelector('[data-ssh37] mirror-picker');
        if(a.sshRoute) a.sshRoute='';
        else a.sshRoute=picker.choice==='vps-de'?'Germany':picker.choice==='vps-fi'?'Finland':'напрямую';
        ownerSession37(S.selectedRecord(state()),!!a.sshRoute);
        break;
      }
      case 'yes': {const op=a.confirm.id; a.confirm=null; return run(op,true);}
      case 'no': a.confirm=null; break;
      case 'close': a.dialog=null; a.media=null; a.shared=null; a.replacing=false; break;
      case 'list': case 'devices': case 'maintenance': move(action); a.more=false; break;
      case 'open':
        a.current=s.rows.find(x=>x.id===+param);
        if(a.transit42&&!a.current.unknown&&!a.current.targetIp) return run('edit');
        move(a.design45?'edit':'devices');
        if (a.design45) a.draft={...a.current,days:''};
        a.more=false;
        break;
      case 'delete45':
        if (removal.busy(r.id)) break;
        if (!confirmed) return ask(id,D.label+'?',esc(D.confirm(r.name,r.via,r.pending39)),D.label);
        removal.remove(r.id,r.name,!!r.via,r.expired);
        break;
      case 'remove39':
        if(R.blocked[a.fault]) return fail(R.blocked[a.fault]);
        if(!confirmed) return ask(id,R.label(r)+'?',esc(r.name)+' · '+R.detail(r),R.label(r));
        if(r.targetIp) a.transit=0;
        move('list');
        say(R.remove(s,s.rows,r,target(),a.fault));
        return;
      case 'refresh': if(R.warnings[a.fault]) return fail(R.warnings[a.fault]); if(problem('stats')) consumeFault(); say('Обновлено только что.'); break;
      case 'limit': a.limitOpen=!a.limitOpen; a.draft={max:s.limit}; break;
      case 'saveLimit':
        if(!/^\d+$/.test(d.max)||d.max<1||d.max>512) return fail('Укажите общий лимит от 1 до 512.');
        if(!confirmed&&+d.max<s.limit) return ask(id,'Изменить общий лимит?','Лишние подключения будут завершены.','Изменить');
        s.limit=+d.max; a.limitOpen=false; break;
      case 'prev': a.index--; break;
      case 'next': a.index++; break;
      case 'create': return create();
      case 'edit': move('edit'); a.draft={...r,timed:!!r.days,days:String(r.days||7)}; break;
      case 'details42': move('details42'); break;
      case 'retry42': return save(a.page==='edit',false,true);
      case 'timed': d.timed=!d.timed; break;
      case 'expand': d.expanded=!d.expanded; break;
      case 'mirror': d.mirror=!d.mirror; d.via=''; break;
      case 'via': d.via=hosts[+param]; break;
      case 'issue': case 'save': return save(action==='save',confirmed);
      case 'reduce': return save(true,true);
      case 'stop39': a.pending=a.progress39=null; say('Проверка остановлена. Доступ не создан.'); return;
      case 'renew39':
        if(!confirmed) return ask(id,'Перевыпустить ключ?','Прежний ключ перестанет работать. Срок и количество останутся прежними.','Перевыпустить');
        return run('reconcile');
      case 'reconcile': {
        if(a.progress39){a.progress39=null;consumeFault();}
        const op=a.pending;
        a.pending=null;
        if(problem('lost')||problem('offline')) consumeFault();
        return run(op,true);
      }
      case 'undo':
        if(a.progress39&&!confirmed) return ask(id,'Отменить настройку?',R.detail({pending39:true}),'Отменить настройку');
        a.progress39=null; a.pending=null; say('Настройка отменена. После восстановления очистим только изменения этой операции.'); break;
      case 'router': if(awg(r)) return router(); break;
      case 'issueRouter': {
        if(!awg(r)) return fail('Для роутера требуется приглашение AmneziaWG.');
        if(!d.deviceName.trim()) return fail('Введите имя устройства.');
        if(!green(r)) return fail('Срок истёк или приглашение отключено. Проверьте доступ.');
        if(!checkOperation(id,r.via)) return;
        const x=device(++a.serial,d.deviceName.trim(),false);
        x.activity='';
        r.devices.unshift(x);
        return showExport(x);
      }
      case 'more': a.more=!a.more; break;
      case 'promote':
        if(!confirmed) return ask(id,'Выдать отдельное приглашение?','Администратор получит одноразовый доступ MIGA. Текущий VPN сохранится.','Продолжить');
        create(); Object.assign(a.draft,{role:true,name:r.name,expanded:true}); break;
      case 'disconnect': case 'toggle': case 'delete': case 'revoke': {
        const resume=action==='toggle'&&!r.enabled;
        const title=({disconnect:'Отключить текущие сеансы',toggle:resume?'Включить доступ':'Отключить доступ',delete:'Удалить приглашение',revoke:'Отозвать доступ'})[action];
        const text=resume?'Отозванные и заменённые ключи останутся недействительны.':action==='disconnect'?'Подключения завершатся. Повторный вход останется доступен.':'Все текущие подключения завершатся. Новые входы по этому приглашению будут заблокированы.';
        if(!confirmed) return ask(id,title+'?',text,title);
        if(problem('denied')||problem('conflict')) return fail('Права или сведения об устройстве изменились. Обновите список перед повтором.');
        if(action==='toggle') r.enabled=resume;
        if(action==='delete') r.deleted=true;
        if(action==='revoke') r.revoked=true;
        for(const x of r.devices) { x.active=false; if(r.revoked||r.deleted) x.revoked=true; }
        if((problem('partial')||problem('offline'))&&r.via&&!green(r)) {r.cleanup=true;break;}
        if(r.deleted) return run('finish');
        say('Изменения сохранены.'); break;
      }
      case 'finish': r.cleanup=false; consumeFault();
        if(r.deleted) {s.rows=s.rows.filter(x=>x!==r);move('list');}
        say('Изменения подтверждены. Очистка завершена.'); break;
      case 'reissue':
        if(!confirmed) return ask(id,'Перевыпустить ключ?',esc(r.name+' · '+dev.name+' · №'+dev.id+' · '+dev.ip)+'. Все прежние копии перестанут работать. Потребуется повторный импорт.','Перевыпустить');
        if(!green(r)) return fail('Сначала включите доступ и проверьте срок.');
        if(problem('denied')||problem('offline')) return fail('Не удалось подтвердить замену. Старый ключ сохранён.');
        dev.revision++; dev.active=false; dev.activity=''; return showExport(dev);
      case 'drop':
        if(problem('denied')) return fail('Нет прав на отзыв устройства.');
        if(!confirmed) return ask(id,'Отозвать устройство?',esc(r.name+' · '+dev.name+' · №'+dev.id+' · '+dev.ip)+'. Все копии его ключа перестанут работать. Другие устройства сохранят доступ. Действующее общее приглашение позволяет запросить новый ключ.','Отозвать');
        dev.revoked=true;dev.active=false; break;
      case 'share': case 'shareProfile':
        Object.assign(a,{dialog:'share',media:null,external:null,shared:action==='share'?r:a.profile.access37,invalid:false}); break;
      case 'file': case 'text': case 'qr': case 'copy': case 'package': case 'write':
        if(problem('stale')) {a.invalid=true;a.media=null;return fail('Доступ изменился. Закройте окно и заново выберите профиль.');}
        if(action==='qr'&&problem('qr')) {a.media=null;return fail('Данные не помещаются в QR-код. Сохраните файл или скопируйте полный текст.');}
        if(action==='write'&&problem('file')) return fail('Нет прав на запись. Выберите другую папку или скопируйте текст.');
        if(action==='copy') return say('Текст скопирован в буфер макета.');
        if(action==='write') {a.media=null;return say('Файл сохранён в макете.');}
        a.media=action;break;
      case 'cancelSave': a.media=null; say('Сохранение отменено. Доступ сохранён.'); break;
      case 'import': case 'replace': case 'source':
        if(action==='import') {a.incoming=r; Object.assign(state(),{section:'servers',serversTab:'vpn',adminView:'list'});}
        if(action==='replace') {a.replacing=true; a.incoming=a.profile.access37.via?invite(a.profile.access37.host,'Личный',++a.serial):invite(a.profile.access37.host,'Дом',++a.serial,'Finland',2);}
        a.dialog='source';break;
      case 'read': return readSource(param);
      case 'accept': case 'separate': return accept(action==='separate');
      case 'connect':
        if(connect(a.profile.access37)) say('Подключено · '+protocols[a.profile.access37.protocol]);
        break;
      case 'mixed': a.dialog='mixed'; break;
      case 'stopTarget': a.stopped=!a.stopped; say(a.stopped?'Остальные подключения работают. Прямой обход заблокирован.':'Назначения восстановлены.'); break;
      case 'rules': a.dialog=null; state().section='routes'; break;
      case 'service':
        if(problem('ports')) return fail('Порт UDP 51820 и интерфейс awg0 заняты. Нет свободного диапазона. Изменений нет.');
        a.services??={};
        a.services[param]=['Установлена','Обновлена','Проверена','Восстановлена'][+option];
        say('Выбран свободный интерфейс miga'+param+' и порт '+(+param===1?'51821':'51831')+'. Остальные подключения сохранены.');break;
      case 'pause':
        if(!confirmed&&!s.paused) return ask(id,'Приостановить VPN?','Собственные и транзитные подключения всех протоколов завершатся. Управление сохранится.','Приостановить');
        s.paused=!s.paused; if(!s.paused) consumeFault();
        say(s.paused?'VPN приостановлен.':'VPN возобновлён для действующих доступов.'); break;
      case 'ports':
        if(!confirmed) return ask(id,'Сменить порты?','При смене внешнего входа потребуется импорт обновления и нового .conf для роутера.','Сменить');
        if(problem('ports')||problem('offline')) return fail('Не удалось согласовать порты на обоих серверах. Старый маршрут сохранён.');
        say('Порты согласованы. Точка входа сохранена.');break;
      case 'rollback': return fail('Откат остановлен. Прежняя версия не поддерживает ограничения для «Дом» и «Гости». Сохраните резервную копию и восстановите совместимую версию.');
      case 'remove':
        if(!confirmed) return ask(id,'Полностью удалить MIGA?','Будут удалены службы MIGA, её доступы и правила транзита. Сторонняя AmneziaWG сохранится.','Удалить');
        if(problem('offline')) return fail('Не подтверждена очистка транзита на Finland. Повторите после восстановления связи.');
        s.rows=[];s.paused=true;s.removed=true; say('MIGA удалена. Сторонние подключения сохранены.');break;
    }
  }
  function localSnapshot() {
    const pick=document.querySelector('.a37 mirror-picker');
    return pick?{choice:pick.choice,enabled:pick.enabled}:null;
  }
  function restoreMirror(value) {
    const pick=document.querySelector('.a37 mirror-picker');
    if(!pick||!value) return;
    pick.choice=value.choice;
    pick.enabled=value.enabled;
    pick.update?.();
  }
  document.addEventListener('click',e=>{
    const a=model();
    if(!a||app.getPlatform()!=='windows') return;
    const node=e.target.closest('[data-do37],[data-action]');
    if(!node) return;
    let id=node.dataset.do37;
    const p=S.findProfile(state(),node.dataset.id);
    if(node.dataset.action==='1412-sv-open-add-server') id='source';
    if(p?.access37 && node.dataset.action==='1412-sv-vpn-action'&&['share','invitation'].includes(node.dataset.act)) {
      if(node.dataset.act==='share'&&p.access37.role) {
        e.stopImmediatePropagation();
        state().serversAdmin.rowMenu=null;
        a.profile=p;
        a.dialog='profile';
        fail('Доступ администратора привязан к устройству. Выдайте отдельное приглашение.');
        return render();
      }
      a.profile=p;
      id=node.dataset.act==='share'?'shareProfile':'profile';
    }
    if(!id) return;
    e.stopImmediatePropagation();
    if(id==='backupSsh'&&!a.sshRoute&&!document.querySelector('[data-ssh37] mirror-picker').check()) return;
    if(a.pending && !['stop39','renew39','reconcile','undo','yes','no'].includes(id)) {
      fail('Сначала проверьте результат или отмените настройку.');
      return render();
    }
    state().serversAdmin.rowMenu=null;
    const old=localSnapshot();
    if(id==='connect') {
      const pick=document.querySelector('.a37 mirror-picker');
      if(pick&&!pick.check()) return;
    }
    if(id.startsWith('profile:')) {a.profile=S.findProfile(state(),id.split(':')[1]);a.dialog='profile';say('');}
    else run(id);
    const transitSave=a.transit42&&['save','issue','retry42','yes'].includes(id);
    render(transitSave||['expand','mirror','via','more','toggle','text','file','qr','copy','write','limit'].includes(id.split(':')[0]));
    if(transitSave) T.revealOperation();
    if(id==='mirror'&&a.draft.mirror&&(problem('none')||problem('old'))) showChoices(document.getElementById('a37-query'));
    if(a.dialog==='preview'||id==='connect'||id.startsWith('read:')) restoreMirror(old);
    if(a.dialog==='profile' && a.rememberChoice!==undefined) {
      const pick=document.querySelector('.a37 mirror-picker');
      pick?.remember37(a.rememberChoice);
      delete a.rememberChoice;
    }
  },true);
  document.addEventListener('change',e=>{
    if(e.target.dataset.testid!=='transit42-mode' || !model()?.transit42) return;
    model().draft.transit42Mode=e.target.value;
    delete model().draft.transit42Operation;
    render(true);
    document.querySelector('[data-testid=transit42-mode]')?.focus({preventScroll:true});
  });
  document.addEventListener('input',e=>{
    const key=e.target.dataset.field37,a=model();
    if(!a||!key) return;
    const el=e.target,d=a.draft;
    if(key==='protocol') {
      d.protocol=+el.value;
      if(awg(d)) d.role=false;
    } else if(el.type==='checkbox') {
      d[key]=el.checked;
      if(key==='role'&&d.role) d.limit='1';
    } else if(el.tagName==='SELECT') d[key]=+el.value;
    else {
      d[key]=el.value;
      return;
    }
    const old=localSnapshot();
    render(true);
    restoreMirror(old);
  },true);
  document.addEventListener('keydown',e=>{
    const a=model();
    if(!a||app.getPlatform()!=='windows'||e.key!=='Escape'||(!a.dialog&&!a.confirm)) return;
    if(e.composedPath().some(x=>x.tagName==='MIRROR-PICKER')) return;
    e.stopImmediatePropagation();
    run(a.confirm?'no':'close');
    render();
  },true);
  document.addEventListener('mirror-applied',e=>{
    const a=model();
    if(a?.sshRoute && e.target.closest('[data-ssh37]')) {
      a.sshRoute='';
      ownerSession37(S.selectedRecord(state()),false);
      render();
    }
  },true);
  function stats41(fault) {
    const s=server(),a=model(),row=s.rows[0];
    const count=fault==='zero41'?0:fault==='two41'?2:1;
    a.stats41=true;
    a.fault=fault==='old'?'stats':fault;
    a.transit=row.targetIp?count:0;
    if(!row.targetIp) {
      row.protocol=fault==='direct20'?1:2;
      row.via=fault==='direct20'?'':'Finland';
    }
    row.limit=5;
    row.common41=fault==='common41';
    row.devices.forEach((d,i)=>d.active=i<count);
    if(!a.work41) a.work41=s.rows[1];
    s.rows=fault==='mixed41'?[row,a.work41]:[row];
    s.sessions41=Array.from({length:count},(_,i)=>row.name+' · '+(row.targetIp?'Транзит':'Собственный')+' · '+(i?'Телефон':'Keenetic'));
    if(fault==='mixed41') s.sessions41.push('Работа · MIGA · Собственный');
    render();
  }
  window.access37={
    stats41,
    close41(){move('list');render();},
    restore41(){
      const card=S.selectedRecord(state());
      card.retry41=false;
      card.situationOverride='Управление восстановлено · SSH через Finland';
      render();
    },
    start,clients,overlays,start45,restart45,start42,condition42:change42,
    condition45(value){if(model()?.design45) removal.condition(value);},
    localMirrorAllowed(id,element) {
      if(!model()) return true;
      const name=id==='vps-fi'?'Finland':'Germany';
      const current=element.getAttribute('target');
      const p=state().tunnel.profiles.find(p=>p.access37?.host===name);
      if(p?.id===current||p?.access37.via||p?.access37.protocol!==0) return false;
      return S.findRecord(state(),current)?.displayName!==name;
    },
    shortcut:p=>link('profile:'+esc(p.id),protocols[p.access37.protocol]),
    setFault(fault) {
      const a=model();
      if(!a) return;
      if(a.stats41) return stats41(fault);
      const old=localSnapshot();
      a.fault=fault;
      if(/^transit39[013]$/.test(fault)) a.transit=Number(fault.at(-1));
      if(!fault && a.progress39 && !a.progress39.renew) run('reconcile');
      else if(!fault && server()?.queue39?.length) say(R.sync(server()));
      if(problem('stale')&&a.dialog==='share') {
        a.invalid=true;
        a.media=null;
        fail('Доступ изменился. Закройте окно и заново выберите профиль.');
      }
      render(true);
      restoreMirror(old);
    },
    restart() {
      const a=model();
      if(!a) return;
      if(a.external&&a.page==='export') {move('devices'); fail('Закрытый ключ больше недоступен. Перевыпустите ключ устройства.');}
      else if(a.progress39) say(a.progress39.message);
      else say(a.pending?'Проверьте результат незавершённой операции.':'Профили и правила сохранены.');
      render();
    }
  };
})();
