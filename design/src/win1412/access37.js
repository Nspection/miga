// MIGA-37. Local, inert examples only. No networking, filesystem, clipboard or real credentials.
(() => {
  'use strict';
  const M = window.MigaDesign, app = M.win1412, S = M.win1412servers;
  const state = app.getState, esc = M.win1412view.esc;
  const protocols = ['MIGA 2.0', 'AmneziaWG 2.0', 'AmneziaWG 3.1'];
  const hosts = ['NewYork','Finland','Germany'], ips = ['203.0.113.10','192.0.2.12','198.51.100.7'];
  const model = () => state()?.access37;
  const server = () => S.selectedRecord(state())?.demo37;
  const target = () => server().name;
  const awg = r => r.allow.filter(n => n !== 0);
  const allowed = r => r.allow.map(n => protocols[n]).join(' · ');
  const route = r => r.via ? r.via + ' → ' + r.host : 'Напрямую';
  const term = r => r.expired ? 'Срок истёк' : r.days ? 'До ' + r.until : 'Бессрочно';
  const until = days => new Date(Date.now() + days*86400000).toLocaleDateString('ru-RU');
  const count = r => r.devices.filter(d => d.active).length;
  const limits = r => r.limit || 'общий';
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
  const select = (key,label,options,value) => `<label class="a37-field">${label}<select data-field37="${key}">${options.map(([id,name])=>`<option value="${id}" ${id===value?'selected':''}>${esc(name)}</option>`).join('')}</select></label>`;
  const protocolSelect = (key,label,list,value) => select(key,label,list.map(n=>[n,protocols[n]]),value);
  const heading = (label,back='list',caption='К приглашениям') => row(link(back,'‹ '+caption),`<h2>${label}</h2>`);
  const pager = (n,index) => n<=5 ? '' : row(button('prev','‹ Назад','',!index),`Страница ${index+1} из ${Math.ceil(n/5)}`,button('next','Далее ›','',index+1>=n/5));
  function device(id,name,n,active) {
    return {id,name,n,active,revoked:false,revision:1,activity:active?'только что':'12 мин назад',ip:'10.8.0.'+(10+id)};
  }
  function invite(host,name,id,via='',allow=[0],limit=1) {
    return {id,host,name,via,allow,limit,main:allow[0],enabled:true,days:0,activation:7,devices:[]};
  }
  function seed(name) {
    const a = invite(name,'Дом',1,name==='NewYork'?'Finland':'',[0,1,2],3);
    a.devices.push(device(1,'Ноутбук',0,true),device(2,'Keenetic Racer',2,false),device(3,'Телефон',1,false));
    const b = invite(name,'Работа',2,'',[0],0);
    b.devices.push(device(4,'Планшет',0,true));
    const c = invite(name,'Администратор',3);
    c.role=true; c.claimed=true;
    const d = invite(name,'Гости',4,name==='NewYork'?'Germany':'',[1,2],3);
    d.days=30; d.until=until(d.days);
    if(name==='Finland') for(let i=0;i<3;i++) b.devices.push(device(5+i,'Устройство '+(i+1),0,true));
    return {name,rows:[a,b,c,d],limit:32,paused:false};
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
    const a=st.access37={screen,fault,page:'list',index:0,serial:100};
    const r=a.current=server().rows[0];
    if (screen==='mirror') a.transit=0;
    if (fault==='expired') {r.expired=true; r.devices.forEach(d=>d.active=false);}
    if (fault==='pause') server().paused=true;
    if (fault==='long') {
      for(let i=5;i<20;i++) {
        server().rows.push(i===19?{id:i,unknown:true}:invite(target(),'Офис '+i+' · '+'Длинное название '.repeat(9),i));
        r.devices.push(device(20+i,'Клиент '+i+' · '+'Длинное название '.repeat(9),i%3,false));
      }
    }
    if(st.tunnel.profiles.length===2) st.tunnel.profiles.push({...structuredClone(st.tunnel.profiles[1]),id:'profile-germany',profileId:'a'.repeat(32),manualRules:[],manualRuleCount:0});
    const profiles=M.win1412tunnel.routeClientProfiles(st.tunnel);
    for(const [i,p] of profiles.slice(0,3).entries()) {
      const grant=i===0 ? r : invite(hosts[i],hosts[i],i+10,'',i===1?[0]:[1]);
      if (i===0 && screen==='profile') grant.via='';
      Object.assign(p,{name:hosts[i],serverIp:ips[hosts.indexOf(grant.via||grant.host)],access37:grant,protocol37:i===0&&screen==='mixed'?2:grant.main});
      p.connectionStatus=protocols[p.protocol37];
    }
    M.win1412model.rememberNetwork(st,true);
    a.profile=profiles[0];
    a.incoming=r;
    if(['profile','pinned','import','mixed'].includes(screen)) {
      Object.assign(st,{section:'servers',serversTab:'vpn',adminView:'list'});
      a.dialog=screen==='import'?'source':screen==='mixed'?'mixed':'profile';
    } else if(screen==='create') create();
    else if(screen==='router') router();
    else if(['devices','maintenance'].includes(screen)) a.page=screen;
    st.themePreference=theme;
    render();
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
    model().draft={...invite(target(),'',0),limit:'1',days:'7',forever:true};
  }
  function router() {
    const a=model();
    move('router');
    a.draft={deviceName:'Keenetic',version:awg(a.current)[0]};
    if(problem('key')) { a.page='devices'; fail('Закрытый ключ утерян. Выберите «Перевыпустить» у устройства.'); }
  }
  function stats() {
    const s=server(),a=model(), unknown=problem('stats');
    const own=s.paused?0:s.rows.reduce((n,r)=>n+(r.unknown?0:count(r)),0);
    const transit=s.paused?0:s.name==='Finland'?a.transit??0:0;
    const metric=(title,n)=>`<span>${title} <strong>${unknown?'Нет данных':n}</strong></span>`;
    return `<div class="a37-stats">${metric('Собственные',own)}${metric('Транзитные',transit)}${metric('Всего',own+transit)}
      ${link('limit','Общий лимит · '+s.limit)}</div>`+
      (s.name==='Finland'?row(note('Транзитных мест · 3'),link('activity','Обновить активность')):'')+
      (a.limitOpen?row(field('max','Максимум подключений',a.draft.max,'number','min="1" max="512"'),button('saveLimit','Сохранить лимит сервера')):'');
  }
  function stateLabel(r) {
    return r.deleted?'Удалено':r.revoked?'Отозвано':r.expired?'Срок истёк':!r.enabled?'Отключено':r.role&&!r.claimed?'Ожидает активации':'Действует';
  }
  const green = r => !r.deleted && !r.revoked && !r.expired && r.enabled;
  function list() {
    const s=server(),a=model();
    return row(primary('create','Создать приглашение'),button('refresh','Обновить приглашения'),link('maintenance','Обслуживание'))+
      stats()+status()+(s.paused?warning('VPN и транзит приостановлены. Управление доступно. ' + link('pause','Возобновить')):'')+
      s.rows.slice(a.index*5,a.index*5+5).map(r=>{
        const title=r.unknown?'ID '+r.id:esc(r.name);
        const info=r.unknown?'Сведения недоступны':`${r.role?'Администратор · ':''}${route(r)} · ${term(r)} · ${stateLabel(r)}`;
        return `<button type="button" class="a37-entry" data-do37="open:${r.id}">
          <span class="w1412-inv-icon">${esc((r.name||'?')[0].toUpperCase())}</span>
          <span><b>${title}</b>${note(info)}${r.unknown?'':note(allowed(r))}</span>
          <span class="a37-end">${r.unknown||problem('stats')?'Нет данных':`Подключения ${s.paused?0:count(r)} / ${limits(r)}${note('Устройств · '+r.devices.filter(d=>!d.revoked).length)}`}</span>
        </button>`;
      }).join('')+pager(s.rows.length,a.index);
  }
  function candidates() {
    const d=model().draft;
    const q=d.query.toLowerCase();
    const items=state().serversAdmin.records.filter(r=>r.demo37&&r.displayName!==target() && !problem('none') && !problem('old'));
    return items.filter(r=>(r.displayName+' '+r.host).toLowerCase().includes(q))
      .map(r=>button('via:'+hosts.indexOf(r.displayName),r.displayName+' · '+r.host,'a37-choice')).join('') ||
      note(!items.length?(problem('old')?'Обновите MIGA на зеркале. Выбранные версии не поддерживаются.':'Нет подходящих VPS. Добавьте совместимый сервер без цепочки зеркал.'):'Ничего не найдено');
  }
  function editor(editing) {
    const a=model(),d=a.draft;
    const extra = editing ? '' : row(...protocols.map((p,n)=>check('protocol'+n,p,d.allow.includes(n),d.role&&n===0)))+
      (d.allow.length>1?protocolSelect('main','Основной протокол',d.allow,d.main):'')+
      row(check('mirror','Через зеркало',!!d.mirror),d.via?link('chooseAgain',d.via+' · Сменить'):'')+
      (d.mirror&&!d.via?field('query','Имя или IP зеркала',d.query,'search')+'<div class="a37-choices">'+candidates()+'</div>':'')+
      row(check('role','Администратор',d.role,problem('denied')||!d.allow.includes(0)))+
      (d.role?note('Одноразовое приглашение на одно устройство. Управление и удаление MIGA доступны только через MIGA.'):
        !d.allow.includes(0)?note('AmneziaWG даёт только VPN-доступ.'):problem('denied')?note('Нет прав на выдачу приглашения администратора.'):'')+
      field('activation','Срок активации, дней',d.activation,'number','min="1"');
    return heading(editing?'Изменить приглашение':'Создать приглашение',editing?'devices':'list',editing?'К устройствам':'К приглашениям')+
      `<fieldset ${a.pending?'disabled':''}>${row(field('name','Имя',d.name,'text','maxlength="256"'),field('limit','Количество',d.limit,'number','min="0" max="512"'),editing?'':primary('issue','Создать'))}
      ${editing?note('Маршрут закреплён. Для смены создайте новое приглашение.'):`<button type="button" class="a37-disclosure" data-do37="expand" aria-expanded="${d.expanded===true}">Дополнительно</button>`}
      ${editing||d.expanded?`<div class="a37-extra">
       ${note('Количество — общий предел одновременных подключений по всем протоколам. При 0 действует общий лимит сервера.')}
       ${row(check('forever','Бессрочно',d.forever),d.forever?'':field('days','Срок доступа, дней',d.days,'number','min="1"'))}
       ${extra}</div>`:''}
      ${editing?primary('save','Сохранить изменения'):''}</fieldset>`+status()+pending();
  }
  function pending() {
    return model().pending?row(primary('reconcile','Проверить результат'),button('undo','Отменить настройку')):'';
  }
  function devices() {
    const a=model(),r=a.current;
    if(r.unknown) return heading('ID '+r.id)+note('Получен только идентификатор. Сведения недоступны.')+button('refresh','Обновить');
    const active=green(r),statsLost=problem('stats');
    const access=`<b>${stateLabel(r)}</b> · ${term(r)} · ${route(r)} · подключений ${statsLost?'нет данных':server().paused?0:count(r)} / ${limits(r)}`;
    return heading(esc(r.name))+access+note(allowed(r)+' · основной '+protocols[r.main])+
      row(button('edit','Изменить'),button('toggle',r.enabled?'Отключить':'Включить','',r.expired||r.revoked),
        awg(r).length?button('router','Роутер / AmneziaWG','',!active):'',
        active&&!r.role?button('share','Поделиться'):'',link('more','Действия ⋯'))+
      (a.more?row(button('disconnect','Отключить текущие сеансы…','',!count(r)),
        !r.role?button('promote','Пригласить администратора…'):'',
        button('revoke','Отозвать доступ…','',r.revoked),button('delete','Удалить приглашение…','a37-danger')):'')+
      status()+(r.cleanup?row(warning('Доступ на цели заблокирован. '+r.via+' ещё не подтвердил очистку транзита.'),button('finish','Продолжить очистку')):'')+
      (r.via?note('Зеркало закреплено. Для другого маршрута создайте и импортируйте новое приглашение, для Keenetic — новый .conf. '+link('create','Создать приглашение')):'')+
      (r.devices.length?r.devices.slice(a.index*5,a.index*5+5).map(d=>{
        const label=d.revoked?'Ключ отозван':!active?'Нет доступа':statsLost?'Нет данных':d.active&&!server().paused?protocols[d.n]+' · активно':'Нет подключения';
        const traffic=statsLost?'Нет данных':d.activity?`Активность · ${d.activity} · получено 28 МБ · отправлено 4 МБ`:'Активности ещё не было';
        return `<div class="a37-device"><div><b>${esc(d.name)}</b> · ${label}
          ${note(d.ip+' · '+(d.n?protocols[d.n]+' · ':'')+traffic)}</div>
          ${d.revoked?'':row(d.n?link('reissue:'+d.id,'Перевыпустить'):'',link('drop:'+d.id,'Отозвать'))}</div>`;
      }).join(''):note('Нет выданных устройств.'))+pager(r.devices.length,a.index);
  }
  function routerForm() {
    const a=model(),d=a.draft,r=a.current;
    if(!green(r)) return heading('Роутер / AmneziaWG','devices','К устройствам')+warning(stateLabel(r)+'. Перед выдачей проверьте срок и включите доступ.');
    return heading('Роутер / AmneziaWG','devices','К устройствам')+note(esc(r.name)+' · '+route(r)+' · '+term(r))+
      `<fieldset ${a.pending?'disabled':''}>${row(field('deviceName','Имя устройства',d.deviceName,'text','maxlength="256"'),protocolSelect('version','Версия',awg(r),d.version))}
      ${note('Отдельные ключ и IP. Устройство займёт одно место из общего лимита при подключении.')}
      ${warning('Файл, текст и QR содержат один закрытый ключ. Передавайте его только владельцу устройства. Скопировать его можно только сейчас.')}
      ${primary('issueRouter','Выдать конфигурацию')}</fieldset>`+status()+pending();
  }
  function exportView() {
    const a=model(),r=a.shared||a.current,d=a.external;
    const summary=d?esc(d.name)+' · '+protocols[d.n]+' · '+d.ip+' · '+route(r):
      esc(r.name)+' · '+allowed(r)+' · '+term(r);
    const text=d?`Демонстрация · ${protocols[d.n]} · №${d.id}–${d.revision}\n[Interface]\nAddress = ${d.ip}/32\nPrivateKey = [скрыт]\n[Peer]\nEndpoint = ${ips[hosts.indexOf(r.via||r.host)]}:${d.n===1?51820:51831}`:'Демонстрация MIGA · №'+r.id;
    return (a.dialog?'':heading(d?'Конфигурация готова':'Приглашение готово','devices','К устройствам'))+
      (a.invalid?status():`<b>${summary}</b>`+
      (d?warning('Закрытый ключ присутствует в файле, тексте и QR. Все копии дают один доступ. После закрытия потребуется перевыпуск.'):
        note(r.role?'Одноразовое приглашение администратора. Используйте только на одном устройстве.':'Другое устройство получит свои ключи и IP. Лимит подключений общий. Персональные ключи не передаются.'))+
      row(primary('file',d?'Сохранить .conf…':'Сохранить .miga…'),button('text','Текст'),button('qr','QR-код'),!d&&!r.role?button('package','Пакет с доступом'):'')+
      status()+(a.media==='qr'?`<div class="a37-qr">${M.invitationQR.svg(text)}</div>`:
        a.media==='text'?`<pre>${esc(text)}</pre>${button('copy','Скопировать') }`:
        a.media==='file'||a.media==='package'?row(note('Загрузки / MIGA-'+(d?'device-'+d.id+'.conf':a.media==='package'?'user.miga':'invite.miga')),button('write','Сохранить'),link('cancelSave','Отмена')):'')+
      (d?`<details><summary>Как подключить Keenetic</summary>Сохраните .conf. В разделе других подключений Keenetic импортируйте файл без правок в совместимый клиент ${protocols[d.n]}. Включите подключение и назначьте его нужным устройствам в политике доступа. Правила MIGA не переносятся. При сбое выход в интернет зависит от политики роутера.</details>`:
        !a.dialog?row(button('import','Открыть в MIGA'),awg(r).length?button('router','Роутер / AmneziaWG'):'',button('create','Создать ещё')):''));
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
    const views={list,create:()=>editor(false),edit:()=>editor(true),devices,router:routerForm,export:exportView,maintenance};
    return `<div class="w1412-clients-root"><div class="a37 a37-panel" data-page37="${a.page}">${views[a.page]()}</div></div>`;
  }
  function picker(p) {
    return `<mirror-picker mode="${p?'edit':'add'}" target="${esc(p?.id||'import37')}"></mirror-picker>`;
  }
  function profileView() {
    const a=model(),p=a.profile,r=p.access37;
    return note(esc(p.name)+' · '+term(r))+
      (r.allow.length>1?protocolSelect('protocol','Протокол',r.allow,p.protocol37):note(protocols[p.protocol37]))+
      (!r.via?picker(p):'')+status()+
      row(primary('connect',a.error?'Повторить':'Подключиться'),button('replace','Заменить приглашение'),button('shareProfile','Поделиться','',!!r.role))+
      note('При переключении сохранятся правила, DNS и защита от прямого выхода.')+
      link('mixed','Посмотреть назначения');
  }
  function source() {
    const a=model(),p=a.replacing?a.profile:null;
    return row(button('read:file','Из файла'),button('read:text','Ввести текст'),button('read:camera','Камера'),button('read:qr','Изображение QR'),button('read:package','Пакет'))+
      (p?.access37.via?'':picker(p))+status();
  }
  function preview() {
    const a=model(),r=a.incoming;
    const conflict=problem('dependencies')&&(r.via||!r.allow.includes(0));
    return `<b>${r.host} · ${term(r)}</b>`+note(allowed(r)+' · основной '+protocols[r.main])+
      (!r.via?picker(a.replacing?a.profile:null):'')+
      (conflict?warning('Этот профиль используют как зеркало для VPN «Работа», управления Germany и SSH. Замена прервёт их соединения.'):
        note(a.replacing?'Правила и имя сохранятся. Предыдущее приглашение останется действующим до отзыва.':
          r.role?'Приглашение администратора активируется на одном устройстве.':'Доступ к VPN. Ключи устройства не передаются.'))+
      status()+row(primary(conflict?'separate':'accept',conflict?'Создать отдельный профиль':a.error?'Повторить':a.replacing?'Заменить':'Добавить'),link('source','‹ Назад'));
  }
  function mixed() {
    return [['Telegram','Finland','MIGA 2.0'],['YouTube','Finland → NewYork','AmneziaWG 3.1'],['Браузер','Germany','AmneziaWG 2.0'],['Остальное','Напрямую','']]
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
      old:'Обновите MIGA на сервере для выбранных протоколов и ограничений.',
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
  function save(editing,confirmed) {
    const a=model(),d=a.draft;
    if(!d.name.trim()) return fail('Введите имя.');
    if(!/^\d+$/.test(d.limit)||+d.limit>512) return fail('Количество — целое число от 0 до 512.');
    if((!d.forever&&(!/^\d+$/.test(d.days)||+d.days<1||+d.days>365000))||!/^\d+$/.test(d.activation)||+d.activation<1) return fail('Укажите срок в целых днях от 1.');
    if(!d.allow.length) {d.expanded=true; return fail('Выберите хотя бы один протокол.');}
    if(d.mirror&&!d.via) {d.expanded=true; return fail('Выберите подходящее зеркало.');}
    if(d.role&&+d.limit!==1) return fail('Для администратора укажите количество 1.');
    if(editing&&!confirmed&&+d.limit&&+d.limit<count(a.current))
      return ask('reduce','Снизить лимит?',`Завершатся подключения сверх нового лимита. Сейчас активно ${count(a.current)}, останется ${d.limit}.`,'Снизить лимит');
    if(!checkOperation(editing?'save':'issue',d.via)) return;
    const days=d.forever?0:+d.days;
    if(editing) {
      const r=a.current;
      Object.assign(r,{name:d.name.trim(),limit:+d.limit,days,until:until(days),expired:false});
      if(r.limit) r.devices.filter(x=>x.active).slice(r.limit).forEach(x=>x.active=false);
      move('devices');
      say('Изменения сохранены.');
    } else {
      const r=invite(target(),d.name.trim(),++a.serial,d.via,d.allow,+d.limit);
      Object.assign(r,{main:d.main,role:d.role,days,until:until(days),activation:d.activation});
      server().rows.unshift(r);
      a.current=r;
      showExport();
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
      fail(problem('file')?'Нет доступа к файлу. Выберите другой способ.':'Не удалось подтвердить формат, протоколы или маршрут. Доступ не активирован. Профиль не изменён.');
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
    Object.assign(p,{access37:r,protocol37:r.main,connectionStatus:protocols[r.main],serverIp:ips[hosts.indexOf(r.via||r.host)],profileId:id.padEnd(32,'0'),storedCredentialId:id});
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
      case 'yes': {const op=a.confirm.id; a.confirm=null; return run(op,true);}
      case 'no': a.confirm=null; break;
      case 'close': a.dialog=null; a.media=null; a.shared=null; a.replacing=false; break;
      case 'list': case 'devices': case 'maintenance': move(action); a.more=false; break;
      case 'open': a.current=s.rows.find(x=>x.id===+param); move('devices'); a.more=false; break;
      case 'refresh': if(problem('stats')) consumeFault(); say('Обновлено только что.'); break;
      case 'activity': a.transit=({0:1,1:3,3:0})[a.transit??0]; break;
      case 'limit': a.limitOpen=!a.limitOpen; a.draft={max:s.limit}; break;
      case 'saveLimit':
        if(!/^\d+$/.test(d.max)||d.max<1||d.max>512) return fail('Укажите общий лимит от 1 до 512.');
        if(!confirmed&&+d.max<s.limit) return ask(id,'Изменить общий лимит?','Лишние подключения будут завершены.','Изменить');
        s.limit=+d.max; a.limitOpen=false; break;
      case 'prev': a.index--; break;
      case 'next': a.index++; break;
      case 'create': return create();
      case 'edit': move('edit'); a.draft={...r,forever:!r.days,days:r.days||'7'}; break;
      case 'expand': d.expanded=!d.expanded; break;
      case 'via': d.via=hosts[+param]; break;
      case 'chooseAgain': d.via=''; d.query=''; break;
      case 'issue': case 'save': return save(action==='save',confirmed);
      case 'reduce': return save(true,true);
      case 'reconcile': {
        const op=a.pending;
        a.pending=null;
        if(problem('lost')||problem('offline')) consumeFault();
        return run(op,true);
      }
      case 'undo': a.pending=null; say('Настройка отменена. После восстановления очистим только изменения этой операции.'); break;
      case 'router': return router();
      case 'issueRouter': {
        if(!d.deviceName.trim()) return fail('Введите имя устройства.');
        if(!green(r)) return fail('Срок истёк или приглашение отключено. Проверьте доступ.');
        if(!checkOperation(id,r.via)) return;
        const x=device(++a.serial,d.deviceName.trim(),d.version,false);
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
        if(!confirmed) return ask(id,'Перевыпустить ключ?','Все прежние копии перестанут работать. Импортируйте новый .conf на Keenetic.','Перевыпустить');
        if(!green(r)) return fail('Сначала включите доступ и проверьте срок.');
        if(problem('denied')||problem('offline')) return fail('Не удалось подтвердить замену. Старый ключ сохранён.');
        dev.revision++; dev.active=false; dev.activity=''; return showExport(dev);
      case 'drop':
        if(problem('denied')) return fail('Нет прав на отзыв устройства.');
        if(!confirmed) return ask(id,'Отозвать устройство?','Все копии его ключа перестанут работать. Другие устройства сохранят доступ. Действующее общее приглашение позволяет запросить новый ключ.','Отозвать');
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
        if(action==='replace') {a.replacing=true; a.incoming=a.profile.access37.via?invite(a.profile.access37.host,'Личный',++a.serial):invite(a.profile.access37.host,'Дом',++a.serial,'Finland',[0,1,2]);}
        a.dialog='source';break;
      case 'read': return readSource(param);
      case 'accept': case 'separate': return accept(action==='separate');
      case 'connect':
        if(connect(a.profile.access37)) say('Подключено · '+protocols[a.profile.protocol37]);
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
    if(a.pending && !['reconcile','undo','yes','no'].includes(id)) {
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
    render(['expand','via','more','toggle','text','file','qr','copy','write','limit','activity'].includes(id.split(':')[0]));
    if(a.dialog==='preview'||id==='connect'||id.startsWith('read:')) restoreMirror(old);
    if(a.dialog==='profile' && a.rememberChoice!==undefined) {
      const pick=document.querySelector('.a37 mirror-picker');
      pick?.remember37(a.rememberChoice);
      delete a.rememberChoice;
    }
  },true);
  document.addEventListener('input',e=>{
    const key=e.target.dataset.field37,a=model();
    if(!a||!key) return;
    const el=e.target,d=a.draft;
    if(key==='protocol') {
      a.profile.protocol37=+el.value;
      a.profile.connectionStatus=protocols[+el.value];
      say('Выбран '+protocols[+el.value]+'. Правила сохранены.');
    } else if(key.startsWith('protocol')) {
      const n=+key.at(-1);
      d.allow=el.checked?[...d.allow,n].sort():d.allow.filter(x=>x!==n);
      if(!d.allow.includes(d.main)) d.main=d.allow[0];
    } else if(el.type==='checkbox') {
      d[key]=el.checked;
      if(key==='mirror') {d.via='';d.query='';}
    } else if(el.tagName==='SELECT') d[key]=+el.value;
    else {
      d[key]=el.value;
      if(key==='query') document.querySelector('.a37-choices').innerHTML=candidates();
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
  window.access37={
    start,clients,overlays,
    localMirrorAllowed(id,element) {
      if(!model()) return true;
      const name=id==='vps-fi'?'Finland':'Germany';
      const current=element.getAttribute('target');
      const p=state().tunnel.profiles.find(p=>p.access37?.host===name);
      if(p?.id===current||p?.access37.via||!p?.access37.allow.includes(0)) return false;
      return S.findRecord(state(),current)?.displayName!==name;
    },
    shortcut:p=>link('profile:'+esc(p.id),protocols[p.protocol37]),
    setFault(fault) {
      const a=model();
      if(!a) return;
      const old=localSnapshot();
      a.fault=fault;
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
      else say(a.pending?'Проверьте результат незавершённой операции.':'Профили и выбранные протоколы сохранены.');
      render();
    }
  };
})();
