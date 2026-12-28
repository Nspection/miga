// MIGA-34. Local fixtures in the existing app shells. No host or installer access.
(() => {
  const $ = id => document.getElementById(id+'34');
  const M = window.MigaDesign, app = M.win1412;
  const phone = () => document.querySelector('[data-testid=android-frame]').contentWindow;
  const options = (id,title,items) => '<label>'+title+'<select id="'+id+'34">'+
    Object.entries(items).map(([v,t])=>'<option value="'+v+'">'+t+'</option>').join('')+'</select></label>';
  const steps=['Приглашения и настройки','Служба MIGA','Сайт загрузок'];
  const tabs=['Приглашения','Сеансы','Проверка','Настройки','Порты'];
  let android, driver, page, row, menu, flash, modal, pool, C, doc;
  const val = id => $(id).value;
  const esc = M.win1412view.esc;
  const current = () => pool[row];
  function reset() {
    pool=['NewYork','Finland','Germany','London','Tokyo','Paris','Madrid','Stockholm','Oslo','Lisbon','Vienna','Warsaw'].map((name,i)=>({
      name,ip:'192.0.2.'+(10+i),limit:'32',draft:'32',active:true,invites:['Дом','Офис'],version:'149'
    }));
    row=0;page='card';menu=-1;flash='';modal=null;
  }
  function start() {
    if(!/^#miga34(-android|-driver)?$/.test(location.hash)) {
      if(document.body.classList.contains('focus34')) location.reload();
      else if(!location.hash && (/miga-34\.html$/i.test(location.pathname)||document.body.hasAttribute('data-demo34'))) location.replace('#miga34');
      return;
    }
    if(document.body.classList.contains('focus34')) return location.reload();
    android=location.hash.endsWith('android');driver=location.hash.endsWith('driver');
    document.body.classList.add('focus34');
    document.title='MIGA-34 · '+(driver?'Перехват трафика':'Управление VPS');
    document.getElementById(android?'platformAndroid':'platformWindows').click();
    $('lab').innerHTML='<div class="title34"><strong>'+(driver?'Перехват трафика':'Управление VPS')+'</strong><span>MIGA-34 · Макет на базе 1.4.20 · Все операции имитируются</span><a href="#all">Все макеты</a></div>'+
      '<div class="controls34"><div role="group">'+['Windows','Android','WinpkFilter'].map((name,i)=>'<button aria-pressed="'+(i===(driver?2:android?1:0))+'" data-route="'+['','-android','-driver'][i]+'">'+name+'</button>').join('')+'</div>'+
      (driver?options('driver','Установка',{ok:'Успешно',network:'Нет сети',signature:'Ошибка подписи',package:'Другой пакет',denied:'Отказ в правах',reboot:'Нужна перезагрузка',busy:'Установщик занят',incompatible:'Несовместимый драйвер',installed:'Уже установлен',wait:'Ожидание'}):
      options('version','Сервер',{'149':'1.4.9','144':'1.4.4',old:'Прежняя версия'})+
      options('access','Доступ',{ssh:'SSH владельца',invite:'Приглашение',both:'Оба способа',fixed:'Закреплённый вход',none:'Без доступа'})+
      options('fault','Состояние',{ok:'Без ошибок',wait:'Ожидание',offline:'Нет связи',denied:'Нет прав',unsupported:'Нет поддержки',partial:'Часть приглашений',ports:'Часть портов',empty:'Пустой список',lost:'Потеря ответа',stopped:'Служба остановлена'})+
      '<button id="list34">Список</button><label><input type="checkbox" id="short34">Короткий</label>'+
      (android?'<label><input type="checkbox" id="large34">320 · Крупный шрифт</label>':''))+
      options('theme','Тема',{light:'Светлая',dark:'Тёмная'})+'<button id="open34">Сначала</button></div>';
    $('lab').querySelectorAll('[data-route]').forEach(b=>b.onclick=()=>location.hash='miga34'+b.dataset.route);
    $('open').onclick=()=>location.reload();
    if(driver) return M.capture51?installDemo():location.reload();
    reset();$('version').value='149';
    doc=android?phone().document:document;
    if(android) {
      const a=phone().Miga;
      C=a.components;
      a.screens.vpsPage=render;
      const style=doc.createElement('style');
      style.textContent=Array.from(document.styleSheets).flatMap(s=>{try{return Array.from(s.cssRules)}catch{return []}}).filter(r=>r.selectorText?.startsWith('.m34')).map(r=>r.cssText).join('\n')+
        '.m34{font-size:14px;overflow-wrap:anywhere;--w-bg:#fff;--w-outline:#8886;--w-input-bg:#8881} #phone-frame[data-dark=true] .m34{--w-bg:#25262c}.m34 .vps-item{width:100%;text-align:left}.m34 .vps-btn{min-height:40px;white-space:normal;height:auto}.m34 .vps-btn[aria-pressed=true]{box-shadow:inset 0 -3px #5887dd}.m34 .server-row{margin-right:8px}.m34 .server-row{border-radius:10px;overflow:hidden}.m34 .server-row:active,.m34 .server-row:focus-within{background:#629edf38;box-shadow:inset 0 0 0 1px #6193cf}.m34 .server-row.is-selected{background:#629edf1f}.m34 .danger34{color:#ac2926}#phone-frame[data-dark=true] .m34 .danger34{color:#ff9e9a}.m34 .vps-panel{min-width:0}.m34 .vps-item .grow{min-width:0}.m34 .flow34{gap:6px}.m34 .shade34{position:fixed}.m34 .server-name{font-weight:600}.m34 .vps-panel+.vps-panel{margin-top:12px}.m34 [role=dialog]{font-size:15px}';
      doc.head.append(style);
      $('large').onchange=()=>{a.app.cfg.width=$('large').checked?320:390;a.app.cfg.fontScale=$('large').checked?1.3:1;draw()};
    } else M.win1412serversview.adminTab=render;
    const launch=()=>{
      if(android){phone().MigaDesign.api.setTheme(val('theme').toUpperCase());phone().miga37.open('retry41','')}
      else window.access37.start('sshOnly','',val('theme'));
      draw();
    };
    $('theme').onchange=launch;
    $('list').onclick=$('short').onchange=()=>go('list');
    for(const id of ['version','access','fault']) $(id).onchange=()=>{
      if(id==='version'&&current()) current().version=val(id);
      if(current()&&id==='fault'&&val(id)==='stopped')current().active=false;
      if(current()&&id==='fault'&&val(id)==='ok')current().active=true;
      flash=modal?'Условия изменились. Проверьте доступ и подтвердите действие заново.':'';
      modal=null;draw();
    };
    doc.addEventListener('click',e=>{
      const b=e.target.closest('[data-a34]');
      if(e.target.closest('[data-testid=servers-tab-admin],[data-act=vpsTab][data-admin="1"]')){page='list';modal=null;menu=-1;flash=''}
      if(!b||b.disabled)return;
      e.preventDefault();e.stopImmediatePropagation();
      act(b.dataset.a34);
    },true);
    doc.addEventListener('keydown',e=>{
      if(e.key==='Tab'&&modal){const nodes=doc.querySelectorAll('.m34 [role=dialog] :is(input,button)');const edge=e.shiftKey?nodes[0]:nodes[nodes.length-1];if(doc.activeElement===edge){e.preventDefault();nodes[e.shiftKey?nodes.length-1:0].focus()}}
      if(e.key==='Escape'&&modal){e.preventDefault();e.stopImmediatePropagation();act('cancel')}
    },true);
    launch();
  }
  function draw(){
    if(android){const a=phone().Miga;a.app.ui.page='vps';a.render()}
    else {const s=app.getState();Object.assign(s,{section:'servers',serversTab:'admin',adminView:page==='list'?'list':'card'});app.render()}
    const focus=doc.querySelector('.m34 [role=dialog] input,.m34 [role=dialog] button');
    focus?.focus();
    if(page==='list'&&!modal)doc.querySelector('[data-a34="row'+row+'"]')?.scrollIntoView({block:'nearest'});
  }
  function go(p,msg=''){page=p;flash=msg;modal=null;menu=-1;draw()}
  const button=(a,t,off=false,attr='')=>'<button class="'+(android?'vps-btn':'w1412-btn')+'" data-a34="'+a+'" '+(off?'disabled':'')+' '+attr+'>'+t+'</button>';
  const flow=h=>'<div class="flow34">'+h+'</div>';
  const panel=h=>android?C.vpsPanel(h):'<div class="w1412-vps-card">'+h+'</div>';
  const title=t=>android?C.vpsTitle(t):'<h3>'+t+'</h3>';
  const hint=t=>android?C.vpsHint(t):'<div class="w1412-sv-hint">'+t+'</div>';
  const warn=t=>t?'<div role="alert">'+t+'</div>':'';
  const ssh=()=>['ssh','both'].includes(val('access'));
  const channel=()=>({ssh:'SSH · Ключ проверен',both:'SSH · Ключ проверен · Есть приглашение',invite:'MIGA · Администратор',fixed:'MIGA · Вход через Finland закреплён',none:'Управление не подключено'})[val('access')];
  const reason=()=>val('access')==='none'?'Войдите по SSH или импортируйте приглашение администратора.':({
    wait:'Получаем состояние службы. Дождитесь ответа.',offline:'Нет связи с VPS. Проверьте сеть и повторите проверку.',denied:'Недостаточно прав. Обратитесь к владельцу VPS.',unsupported:'Сервер не поддерживает эту команду. Проверьте доступность обновления.'
  })[val('fault')]||'';
  function list(){
    const rows=pool.slice(0,$('short').checked?2:pool.length).map((r,i)=>{
      const cls=android?['server-row','server-main','server-avatar','grow','server-name','server-sub','server-menu-btn']:['w1412-sv-admin-row','w1412-sv-admin-open','w1412-vpn-avatar','w1412-sv-admin-row-text','w1412-sv-admin-row-name','w1412-sv-admin-row-note','w1412-icon-btn w1412-sv-ellipsis'];
      return '<div class="'+cls[0]+(row===i?' is-selected':'')+'"><button class="'+cls[1]+'" data-a34="row'+i+'"><span class="'+cls[2]+'">'+esc(r.name[0])+'</span><span class="'+cls[3]+'"><span style="display:block" class="'+cls[4]+'">'+esc(r.name)+'</span><span class="'+cls[5]+'">'+r.ip+' · '+(ssh()?'SSH владельца':val('access')==='none'?'Нет подключения':'Администратор')+'</span></span></button>'+(android?'':'<span class="w1412-sv-admin-chevron">›</span>')+'<button class="'+cls[6]+'" data-a34="menu'+i+'" aria-label="Действия · '+esc(r.name)+'">⋯</button></div>'+
      (menu===i?flow(button('row'+i,'Открыть управление')+button('rename','Переименовать')+button('cancel','Отмена')):'');
    }).join('');
    const bar=flow(button('add','Добавить сервер')+button('import','Импорт приглашения'));
    return android?'<div class="list-panel">'+bar+rows+'</div>':'<div class="w1412-sv-page"><div class="w1412-vps-card w1412-sv-admin-list">'+bar+'<div class="w1412-sv-admin-rows">'+rows+'</div></div></div>';
  }
  function card(){
    const r=current(),none=val('access')==='none',disabled=none||!!reason()||!r.active;
    const detail=reason()||(!r.active?'Служба MIGA остановлена.':((r.paused?'VPN приостановлен':'VPN работает')+' · '+$('version').selectedOptions[0].text+' · сеансов 2'));
    const info=panel('<div class="'+(android?'row gap8':'w1412-sv-card-line')+'">'+title(esc(r.name))+' '+hint(val('access')==='fixed'?'Через Finland':r.ip)+'</div>'+hint(channel())+detail+
      flow(button('check','Проверить состояние',none)+(none?button('import','Импорт приглашения'):'')+button('remove','<span class="danger34">Удалить из администрирования</span>',!!r.pending||['ports','partial'].includes(val('fault'))))+
      (['ports','partial'].includes(val('fault'))?warn('Ответ неполный. Удаление и импорт временно недоступны. Проверьте состояние повторно.'):'')+
      (r.pending?warn('Ответ не получен. Откройте «Служба MIGA» → «Получить результат».'):''));
    const links=steps.map((name,i)=>{
      const act=['admin','service','site'][i],icon=['☷','↻','↗'][i];
      const off=none||(i===2&&disabled);
      return android?C.vpsItem(name,[tabs.join(', '),'Состояние, запуск и обслуживание','HTTPS и публикации'][i],icon,{act,green:i===1,disabled:off}).replace('data-act=', 'data-a34='):
      '<button class="w1412-btn w1412-sv-quick" data-a34="'+act+'" '+(off?'disabled':'')+'><span aria-hidden="true">'+icon+'</span>'+name+'</button>';
    }).join('');
    const owner=panel(title('SSH владельца')+hint(ssh()?esc(r.user||'root')+'@'+r.ip+':22 · ключ проверен':'Для управления по приглашению вводить пароль SSH не нужно.')+flow(button('ssh',ssh()?'Отключить SSH':'Подключиться по SSH')+button('credentials','Реквизиты SSH')));
    return info+'<div class="'+(android?'stack':'w1412-sv-card-grid')+'">'+panel('<div class="w1412-sv-quick-list">'+links+'</div>')+owner+'</div>'+
      '<details class="w1412-sv-extras"><summary>'+(android?'На этом устройстве':'Дополнительные действия')+'</summary>'+flow(button('rename','Переименовать')+button('importPorts','Импорт обновления портов',!!r.pending||['ports','partial'].includes(val('fault'))))+'</details>';
  }
  function section(){
    const r=current(),f=val('fault'),legacy=r.version==='old',blocked=reason(),noSSH=!ssh();
    const pending=r.pending;
    const lock=blocked||(!r.active?'Запустите службу в разделе «Служба MIGA».':pending?'Сначала получите результат в разделе «Служба MIGA».':'');
    const controls=flow(button('check','Проверить снова'));
    if(page==='service'){
      const owner=blocked||pending||noSSH;
      return panel(title('Состояние службы')+hint(channel())+warn(blocked)+
        (!blocked?(r.active?'Служба MIGA работает':'Служба MIGA остановлена'):'')+
        flow(button('check','Проверить состояние')+button('pause',r.paused?'Возобновить VPN':'Остановить VPN',!!lock))+
        (pending?warn('Ответ потерян. Команда могла выполниться. Повторная отправка заблокирована.')+flow(button('result','Получить результат',!!blocked||pending.access!==val('access')||pending.user!==r.user))+(pending.access!==val('access')||pending.user!==r.user?hint('Вернитесь к исходному способу управления.'):''):'')+
        flow(button('start','Запустить',!!owner||r.active)+button('stop','Остановить',!!owner||!r.active)+button('restart','Перезапустить',!!owner||!r.active))+
        (noSSH?hint('Для обслуживания войдите по SSH владельца. Установленный вход сохранится.'):''))
        +panel(title('Обслуживание')+flow(button('update','Обновить',!!owner||r.version==='149')+button('reinstall','Переустановить',!!owner)+button('uninstall','Удалить MIGA',!!owner))+(r.version==='149'?hint('Установлена актуальная версия 1.4.9.'):''));
    }
    if(page==='site') return panel(title('HTTPS и публикации')+warn(lock)+(!lock?hint(r.site?'Сайт включён · HTTPS работает':'Сайт выключен'):'')+
      flow(button('check','Проверить состояние')+button('siteToggle',r.site?'Отключить сайт':'Включить сайт',!!lock||noSSH))+(noSSH?hint('Для изменения сайта войдите по SSH владельца.'):''));
    const idx=+page.slice(-1),partial=f==='partial'&&idx===0||f==='ports'&&idx===4;
    const bar=flow(tabs.map((t,i)=>button('tab'+i,t,false,'aria-pressed="'+(idx===i)+'"')).join(''));
    if(lock){
      const disabled=[
        button('new','Создать приглашение',true),button('refresh','Обновить',true),
        button('check','Проверить состояние',true),
        '<label>Лимит сеансов <input type="number" disabled></label>'+button('save','Применить',true)+button('revert','Сбросить',true),
        button('port','Изменить',true)+button('probe','Проверить порты',true)
      ];
      return bar+panel(title(idx===3?'Настройки службы':tabs[idx])+warn(lock)+flow(disabled[idx])+controls);
    }
    const notice=partial?warn((idx?'Получена только часть портов.':'Не все приглашения получены.')+' Показаны подтверждённые данные. Изменения временно недоступны. Закреплённый вход сохранён.')+controls:'';
    if(!idx)return bar+panel(title('Приглашения')+notice+flow(button('new','Создать приглашение',partial))+
      (f==='empty'||!r.invites.length?hint('Приглашений пока нет.'):r.invites.slice(0,partial?1:99).map((t,i)=>flow('<strong>'+esc(t)+'</strong> · MIGA '+button('delete'+i,'Удалить',partial))).join('')));
    if(idx===1)return bar+panel(title('Сеансы')+hint(f==='empty'?'Нет активных сеансов.':'Дом · Windows · 18 мин<br>Офис · Android · 4 мин')+flow(button('check','Обновить')));
    if(idx===2)return bar+panel(title('Проверка')+hint(channel())+flow(button('check','Проверить состояние')));
    if(idx===3)return bar+panel(title('Настройки службы')+hint(legacy&&ssh()?'Параметры доступны по SSH.':channel())+
      flow('<label>Лимит сеансов <input id="limit34" type="number" min="1" max="512" value="'+esc(r.draft)+'"></label>')+
      flow(button('save','Применить',legacy&&noSSH)+button('revert','Сбросить'))+(legacy&&noSSH?warn('Для изменения на этой версии войдите по SSH владельца.'):''));
    return bar+panel(title('Порты')+notice+hint('MIGA · UDP '+(r.port||443)+(partial?'':'<br>Восстановление · TCP 8443'))+flow(button('port','Изменить',partial)+button('probe','Проверить порты',partial||val('access')==='fixed'))+(val('access')==='fixed'?hint('Проверка через зеркало недоступна. Используйте прямой доступ владельца.'):''));
  }
  function render(){
    const listMode=page==='list',name=page==='card'?'Управление VPS':steps[page==='service'?1:page==='site'?2:0];
    const content=(flash?'<div role="status">'+esc(flash)+'</div>':'')+(listMode?list():page==='card'?card():section());
    const dialog=modal?'<div class="shade34"><div role="dialog" aria-modal="true">'+title(modal.title)+modal.body+flow(button('cancel','Отмена')+button('confirm','Подтвердить'))+'</div></div>':'';
    if(android)return (listMode?C.serverHeader({backAct:'goServersFromVps'})+C.vpsTabs(true):C.vpsHeader(name,{detail:page==='card'?'':current().name+' · '+channel()}).replace('data-act=', 'data-a34='))+
      '<div class="scroll"><div class="admin-page vps-directory m34">'+content+dialog+'</div></div>';
    return '<div class="m34 '+(listMode?'':'w1412-admin-card-page w1412-sv-admin-card')+'">'+(listMode?'':'<div class="w1412-sv-card-top"><button class="w1412-back-btn" data-a34="back">‹ Назад</button><h2>'+name+'</h2></div>')+content+dialog+'</div>';
  }
  function act(a){
    const r=current(),f=val('fault');
    const input=doc.querySelector('#limit34');if(input)r.draft=input.value;
    if(modal&&a!=='cancel'&&a!=='confirm')return;
    if(a==='cancel')return go(page);
    if(a==='confirm'){
      const v=doc.querySelector('#value34');
      if(v&&(!v.reportValidity()||!v.value.trim()))return;
      const run=modal.run;modal=null;return run(v?.value.trim());
    }
    const ask=(title,body,run)=>{modal={title,body,run};draw()};
    const field=(name,v='')=>'<label>'+name+' <input id="value34" required maxlength="45" value="'+esc(v)+'"></label>';
    if(a==='back')return go(page==='card'?'list':'card');
    if(/^row|^menu/.test(a)){
      row=Number(a.match(/\d+/)[0]);$('version').value=current().version;
      if(a.startsWith('row'))return go('card');
      menu=menu===row?-1:row;return draw();
    }
    if(a==='admin')return go('tab0');
    if(/^tab|^service$|^site$/.test(a))return go(a);
    if(a==='check'||a==='probe'){
      if(['partial','ports','offline','wait'].includes(f))$('fault').value='ok';
      return go(page,reason()||'Проверка завершена. Данные обновлены.');
    }
    if(a==='result'){
      const action=r.pending.run;r.pending=null;fault.value='ok';return action();
    }
    if(a==='revert'){r.draft=r.limit;return go(page)}
    if(a==='save'&&(!input.reportValidity()||!r.draft))return go(page,'Укажите лимит от 1 до 512.');
    if(['new','add','rename','port','credentials'].includes(a)){
      const label={new:'Создать приглашение',add:'Добавить сервер',rename:'Переименовать',port:'Изменить порт',credentials:'Реквизиты SSH'}[a];
      return ask(label,a==='port'?'<label>Порт UDP <input id="value34" type="number" min="1" max="65535" required value="'+(r.port||443)+'"></label>':field(a==='credentials'?'Пользователь':'Название',a==='rename'?r.name:a==='credentials'?'root':''),v=>{
        if(a==='new'){r.invites.push(v);$('fault').value='ok'}
        if(a==='add')pool.push({name:v,ip:'192.0.2.'+(10+pool.length),limit:'32',draft:'32',active:true,invites:[],version:val('version')});
        if(a==='rename')r.name=v;
        if(a==='credentials')r.user=v;
        if(a==='port')r.port=v;
        go(page,'Изменения сохранены.');
      });
    }
    const label={pause:r.paused?'Возобновить VPN':'Остановить VPN',save:'Применить настройки службы',start:'Запустить службу',stop:'Остановить службу',restart:'Перезапустить службу',update:'Обновить службу',reinstall:'Переустановить службу',uninstall:'Удалить MIGA',remove:'Удалить из администрирования',siteToggle:r.site?'Отключить сайт':'Включить сайт',ssh:ssh()?'Отключить SSH':'Подключиться по SSH',import:'Импорт приглашения',importPorts:'Импорт обновления портов'}[a]||'Удалить приглашение';
    const run=()=>{
      if(a==='pause')r.paused=!r.paused;
      if(a==='save')r.limit=r.draft;
      if(a==='start'||a==='reinstall'){r.active=true;$('fault').value='ok'}
      if(a==='stop'||a==='uninstall')r.active=false;
      if(a==='update')$('version').value=r.version='149';
      if(a==='siteToggle')r.site=!r.site;
      if(a.startsWith('delete'))r.invites.splice(+a.slice(6),1);
      if(a==='ssh')$('access').value=ssh()?(val('access')==='both'?'invite':'none'):val('access')==='none'?'ssh':'both';
      if(a==='import')$('access').value=ssh()?'both':'invite';
      if(a==='remove'){pool.splice(row,1);row=0;return go('list','Сервер удалён с этого устройства.')}
      go(page,label+' · Выполнено.');
    };
    return ask(label+'?',esc(r?.name||'Локальное устройство')+' · '+channel()+(['pause','stop','restart','update','reinstall','uninstall'].includes(a)?'<p>Связь с сервером может прерваться.</p>':'')+(a==='uninstall'?warn('Приглашения и ключи будут удалены.'):'')+(a==='ssh'&&!ssh()?hint('Сверьте отпечаток ключа · DEMO 20 34 12 26') :''),()=>{
      if(f==='lost'&&['pause','start','stop','restart','update','reinstall','uninstall','save'].includes(a)){
        r.pending={access:val('access'),user:r.user,run};return go('service');
      }
      run();
    });
  }
  addEventListener('input',e=>{if(e.target.id==='limit34')current().draft=e.target.value});
  addEventListener('load',start,{once:true});
  addEventListener('hashchange',start);

  function installDemo(){
    const api=M.capture51, b=api.button, select=s=>document.querySelector(s);
    let ready=false, reboot=false;
    const errors={
      network:'Не удалось скачать пакет. Проверьте соединение и повторите попытку.',
      signature:'Подпись издателя не подтверждена. Запуск заблокирован. Проверьте дату и время Windows и повторите проверку.',
      package:'Пакет не совпадает с проверенной версией. Установка заблокирована. Проверьте обновления MIGA.',
      denied:'Windows не предоставила права. Повторите установку с разрешения администратора.',
      reboot:'Для завершения установки перезагрузите компьютер, затем проверьте драйвер снова.',
      busy:'Windows Installer занят. Дождитесь завершения другой установки и повторите попытку.',
      incompatible:'Обнаружена несовместимая версия. MIGA не заменяет общий драйвер. Обратитесь к администратору.'
    };
    const dialog=(title,body,actions,fn)=>{
      api.modal(title,body,actions,select('[data-c51=choose]'));
      const shade=select('.c51-shade');
      const close=shade.onclick;
      shade.onclick=e=>{
        const key=e.target.dataset.c51;
        if(!key)return;
        close(e);
        if(key!=='save')fn?.(key);
      };
      return shade;
    };
    const primary=(id,text)=>b(id,text,'class="primary51"');
    const cancel=b('cancel','Отмена');
    const outcome=code=>{
      const ok=code==='ok'||code==='installed';
      ready=ok;reboot=code==='reboot';
      dialog(ok?'WinpkFilter готов к работе':code==='reboot'?'Нужна перезагрузка':code==='cancel'?'Установка отменена':'WinpkFilter пока недоступен',
        (ok?'Проверка завершена. Драйвер доступен.':errors[code]||'Установщик не запущен.')+
        '<p>Текущий сеанс продолжает работать через WinDivert.</p>',
        (ok?primary('select','К выбору драйвера'):primary('test','Проверить снова'))+b('close','Закрыть'),key=>{
          if(key==='select')choose(true);
          if(key==='test')choose(true);
        });
    };
    function loading(){
      const code=val('driver');
      const box=dialog('Установка WinpkFilter','<p role="status">Загрузка с сайта NT KERNEL…</p><progress></progress>',cancel,()=>outcome('cancel'));
      if(code==='wait')return;
      setTimeout(()=>{
        if(!box.isConnected)return;
        if(code==='network')return finish('network');
        box.querySelector('p').textContent='Проверяем пакет и цифровую подпись издателя…';
        setTimeout(()=>{
          if(!box.isConnected)return;
          if(['signature','package','busy'].includes(code))return finish(code);
          finish('uac');
        },650);
      },650);
      function finish(status){
        box.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}));
        if(status!=='uac')return outcome(status);
        dialog('Запрос прав Windows','Пакет и подпись проверены. Разрешите установку в системном окне Windows.<p>В макете запрос прав и работа установщика имитируются.</p>',
          primary('allow','Разрешить')+b('deny','Отказать'),key=>{
            if(key==='deny'||code==='denied')return outcome('denied');
            const pending=dialog('Проверка WinpkFilter','Установка завершена. Проверяем доступность драйвера…<progress></progress>',b('close','Закрыть'));
            setTimeout(()=>{
              ready=code==='ok';reboot=code==='reboot';
              if(!pending.isConnected)return;
              pending.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}));outcome(code);
            },650);
          });
      }
    }
    function confirmInstall(){
      dialog('Установить драйвер WinpkFilter?',
        'MIGA скачает Windows Packet Filter для Windows x64 с <a href="https://www.ntkernel.com/windows-packet-filter/download/" target="_blank" rel="noopener noreferrer">сайта NT KERNEL</a> по HTTPS и проверит пакет и подпись издателя.'+
        '<p>Ознакомьтесь с <a href="https://www.ntkernel.com/windows-packet-filter/licensing/" target="_blank" rel="noopener noreferrer">условиями использования NT KERNEL</a>. Для установки потребуются права администратора.</p>'+
        '<p>Возможен краткий перерыв связи. MIGA не переключит текущий туннель и не заменит общий драйвер.</p>',
        primary('download','Скачать и установить')+cancel,key=>key==='download'?loading():outcome('cancel'));
    }
    function choose(preselect=false){
      const picked=preselect?'WinpkFilter':(select('.c51 dd:nth-of-type(2)').textContent.includes('WinpkFilter')?'WinpkFilter':'WinDivert');
      const radio=(id,info)=>'<label><input type="radio" name="capture51" value="'+id+'" '+(id===picked?'checked':'')+'><span><b>'+id+'</b><br><small>'+info+'</small></span></label>';
      const shade=dialog('Перехват трафика','Выбор действует на этом ПК со следующего подключения.'+
        radio('WinDivert','По умолчанию')+radio('WinpkFilter','Резервный вариант')+'<p id="driverInfo34" role="status"></p>',
        primary('install','Установить драйвер')+primary('save','Сохранить')+cancel,key=>{if(key==='install')confirmInstall()});
      const update=()=>{
        const f=shade.querySelector('input:checked').value==='WinpkFilter';
        const blocked=val('driver')==='incompatible'||reboot;
        $('driverInfo').textContent=!f?'Текущий сеанс не изменится.':ready?'WinpkFilter готов к работе.':blocked?errors[reboot?'reboot':'incompatible']:'Драйвер WinpkFilter не установлен.';
        shade.querySelector('[data-c51=install]').hidden=!f||ready||blocked;
        shade.querySelector('[data-c51=save]').hidden=f&&!ready&&!blocked;
        shade.querySelector('[data-c51=save]').disabled=f&&!ready;
      };
      shade.onchange=update;update();
    }
    M.choose34=()=>choose();
    $('driver').onchange=$('theme').onchange=()=>{
      ready=val('driver')==='installed';reboot=false;
      document.getElementById('theme51').value=val('theme');
      api.load('initial');
      const center=()=>{const list=select('.w1412-pref-page'),card=select('.c51');if(list&&card)list.scrollTop+=card.getBoundingClientRect().top-list.getBoundingClientRect().top-(list.clientHeight-card.offsetHeight)/2;};
      center();requestAnimationFrame(()=>requestAnimationFrame(center));
    };
    $('driver').onchange();
  }
})();
