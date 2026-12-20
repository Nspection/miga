// MIGA-41. Demonstration only. No system clipboard, files, network or credentials.
(() => {
  const views = {
    share41:'Приглашение · 3.1 через Finland', direct41:'Приглашение · 2.0 напрямую',
    plain41:'Обычная MIGA', card41:'Карточка устройства', stats41:'Сеансы NewYork',
    mirror41:'Транзит Finland', retry41:'Проверка службы'
  };
  const faults = {
    deny41:'Только пересылка', two41:'Два подключения', zero41:'Нет подключений', common41:'Общий лимит',
    direct20:'2.0 напрямую', mixed41:'Смешанная нагрузка', offline41:'Нет связи с сервером', lost41:'Неизвестный исход',
    revoke41:'Устройство отозвано', replace41:'Ключ заменён', clip41:'Буфер недоступен',
    history41:'Нет защиты буфера', unsafe41:'Небезопасная замена файла', port41:'Другой порт',
    ip41:'Нет адресов', ssh41:'Ключ SSH изменился', timeout41:'Таймаут службы',
    slow41:'Долгое ожидание', large41:'Крупный шрифт · узкое окно'
  };
  for(const [id,items] of [['view37',views],['fault37',faults]]) {
    const select=document.getElementById(id);
    select.prepend(...Object.entries(items).map(([key,title])=>new Option(title,key)));
    select.value=id==='view37'?'share41':'';
  }
  const esc=window.MigaDesign.win1412view.esc;
  const sessions=new Map();
  const reasons={
    expired:'Срок приглашения истёк.', pause:'Приглашение приостановлено.',
    capacity:'Лимит VPS NewYork исчерпан. Освободите место на основном сервере.',
    transit:'Лимит зеркала Finland исчерпан. Освободите место на зеркале.',
    ip41:'Свободных IP-адресов нет. Отзовите ненужное устройство.',
    denied:'Недостаточно прав для выдачи.', deny41:'Только пересылка приглашения.',
    offline:'Finland недоступен. Маршрут сохранён.', old:'Обновите сервер для выдачи профиля.',
    offline41:'Нет связи с сервером.', management:'Служба не отвечает.',
    ssh41:'Изменился ключ SSH. Сверьте отпечаток с владельцем.',
    timeout41:'Служба не ответила вовремя. Повторите проверку.',
    conflict:'Лимит AmneziaWG исчерпан. Освободите место в приглашении.'
  };
  function start(phone,view,fault,theme,created) {
    const doc=phone?document.querySelector('[data-testid=android-frame]').contentDocument:document;
    const root=doc.querySelector(phone?'#phone-frame':'[data-testid=app-frame]');
    doc.getElementById('flow41')?.remove();
    const api=phone?doc.defaultView.miga37:window.access37;
    if(['stats41','mirror41'].includes(view)) {
      api.stats41(fault);
      return;
    }
    const el=doc.createElement('section');
    el.id='flow41';
    el.className=(phone?'phone ':'')+(theme==='dark'?'dark':'');
    el.setAttribute('role','dialog');
    el.setAttribute('aria-modal','true');
    el.setAttribute('aria-label','Приглашение NewYork');
    if(doc.defaultView.getComputedStyle(root).position==='static') root.style.position='relative';
    if(view==='retry41'){
      const slot=doc.querySelector('[data-retry41]');
      doc.querySelector('mirror-picker[mode=admin]')?.remember37('vps-fi');
      slot.appendChild(el);
      el.classList.add('inline');
    } else root.appendChild(el);
    let page=({card41:'card',retry41:'retry'})[view]||'miga';
    const direct=created?!created.via:view==='direct41';
    const protocol=created?.protocol||(view==='plain41'?'MIGA':direct?'AmneziaWG 2.0':'AmneziaWG 3.1');
    const name=esc(created?.name||'Дом'), limit=created?.limit??5;
    const invite='DEMO-MIGA-41 · '+name;
    const route=direct?'Напрямую':'Finland → NewYork';
    const summary=name+' · '+protocol+' · '+route;
    let common=!limit||fault==='common41';
    let busy=false,msg='',mode='',device=view==='card41'||fault==='key', revision=1;
    let profile='',saved=false,unknown='',invalid='',back='',filename='',pending='',deviceName='Keenetic';
    const id=()=> 'ID 104'+(revision>1?' · ключ '+revision:'')+' · 10.8.0.14';
    const button=(key,label,primary=false,disabled=false)=>`<button data-flow="${key}" ${busy||disabled?'disabled':''} class="${primary?'hot':''}">${label}</button>`;
    const note=t=>'<div class="note">'+t+'</div>';
    const qr=value=>window.MigaDesign.invitationQR.svg(value).replace('QR приглашения','QR · демоданные');
    const head=title=>'<header><strong>'+title+'</strong>'+button('close','×')+'</header>';
    const actions=(...items)=>'<div class="actions">'+items.join('')+'</div>';
    const canIssue=()=>protocol!=='MIGA'&&!['deny41','denied','old'].includes(fault);
    const block=()=>invalid||(fault==='offline41'&&profile?'':reasons[fault]);
    const details=()=>esc(deviceName)+' · '+id();
    const formats=()=>'<div class="formats">'+button('file','Сохранить .conf',true)+button('text','Показать и скопировать текст')+button('qr','Показать QR-код')+'</div>';
    function share() {
      let html=head(phone?'Приглашение':'Поделиться приглашением MIGA');
      if(canIssue()) html+='<nav>'+button('miga','MIGA',page==='miga')+button('awg','AmneziaWG',page==='awg')+'</nav>';
      html+='<small>'+summary+'</small>';
      if(page==='miga') return html+'<p>Для приложения MIGA. Передавайте приглашение только получателю.</p><pre>'+invite+'</pre>'+
        actions(phone?'':button('add','Добавить сервер'),button('copyInvite',phone?'Копировать текст':'Копировать'),button('inviteFile',phone?'Сохранить файл .miga':'Сохранить файл…'))+
        qr(invite)+(phone?actions(button('send','Отправить'),button('png','Сохранить изображение')):'');
      html+='<strong>'+esc(deviceName)+' · для роутера или клиента AmneziaWG</strong>'+
        note('Профиль содержит закрытый ключ. Все форматы дают один доступ. Подключив MIGA и роутер одновременно, вы займёте два места.');
      if(device) html+='<small>'+id()+'</small>';
      if(fault==='offline41'&&profile) html+=note('Нет связи с сервером. Актуальность конфигурации не проверена');
      if(unknown) return html+note('Результат неизвестен. Проверьте операцию № 41 перед повтором.')+button('check','Проверить результат',true);
      if(block()) return html+note(block())+button('card','Устройства');
      if(device&&!profile) return html+note('Ключ недоступен. Для новой копии перевыпустите ключ устройства.')+button('card','Устройства');
      if(mode==='save') return html+'<label>Сохранить как<input maxlength="70" value="'+esc(filename)+'"></label>'+actions(button('save','Сохранить',true),button('cancel','Отмена'));
      if(mode==='text') return html+'<pre>'+esc(profile)+'</pre>'+(fault==='history41'?note('Буфер может сохранить копию в истории или облаке.'):'')+actions(button('copy','Копировать',true),button('cancel','К форматам'));
      if(mode==='qr') return html+qr(profile)+button('cancel','К форматам');
      return html+formats()+(device?button('card','Управление устройством'):'');
    }
    function card() {
      return head('Устройства')+'<strong>'+summary+'</strong><small>'+(created?.term||'Бессрочно')+' · Лимит '+(common?'общий':limit)+'</small>'+
        (block()?note(block()):'')+(device?note('AmneziaWG · '+details()):'Нет устройств')+
        (unknown?button('check','Проверить результат'):device?actions(button('replace','Перевыпустить ключ',false,!!block()),button('revoke','Отозвать',false,!!invalid)):canIssue()?'<label>Устройство<input maxlength="32" value="'+esc(deviceName)+'"></label>'+button('openRouter','Роутер / AmneziaWG',true,!!block()):'')+
        actions(button('share','Приглашение'),profile||created?'':button('stats','Сеансы VPS'));
    }
    function content() {
      if(page==='card') return card();
      if(page==='retry') return ''+'<small>Через Finland · '+'SSH подключён'+'</small>'+
        (!msg?note('Не удалось подтвердить доступ к службе. Повторите проверку.'):'')+button('retry','Повторить',true);
      if(page==='confirm') return head(pending==='replace'?'Перевыпустить ключ?':'Отозвать устройство?')+details()+note('Прежняя конфигурация перестанет работать. Другие устройства сохранят доступ.')+actions(button('yes','Подтвердить',true),button('cancel','Отмена'));
      if(page==='exit') return head('Сохранить профиль?')+details()+note('После закрытия копия ключа будет недоступна. Устройство останется активным. Показ QR и копирование не подтверждают импорт.')+
        button('file','Сохранить .conf',true)+button('cancel','Вернуться')+button('received','Копия уже получена')+button('discard','Закрыть без сохранения')+button('revoke','Отозвать устройство');
      return share();
    }
    function render() {
      if(!el.isConnected) return;
      el.classList.toggle('large',fault==='large41');
      el.innerHTML='<style>'+style+'</style><article tabindex="-1">'+content()+'<div role="status">'+msg+'</div></article>';
      el.querySelector('article').focus({preventScroll:true});
      if(msg) el.querySelector('article').scrollTop=el.querySelector('article').scrollHeight;
    }
    function issue() {
      device=true;
      saved=false;
      profile='[Interface]\n# DEMO '+id()+'\nAddress = 10.8.0.14/32\nPrivateKey = DEMO\n[Peer]\nEndpoint = '+(direct?'203.0.113.10':'192.0.2.12')+':'+(protocol.endsWith('3.1')?51831:51820);
    }
    function format(key) {
      page='awg';
      if(block()||!profile) return;
      if(key==='qr'&&fault==='qr') { msg='Конфигурация не помещается в QR. Сохраните файл или откройте текст.'; return; }
      mode=key==='file'?'save':key;
      filename=deviceName+'.conf';
    }
    function wait(label,done) {
      busy=true;
      msg=label;
      setTimeout(()=>{
        if(!el.isConnected) return;
        busy=false;
        msg='';
        done();
        render();
      },fault==='slow41'?3500:550);
    }
    function close() {
      if(page==='exit'||page==='confirm') {page=back;return;}
      if(profile&&!saved) {back=page;page='exit';mode='';return;}
      if(page==='card'||page==='retry'||created) {
        if(created&&!phone) api.close41();
        el.remove();sessions.delete(phone);
      } else { page='card'; profile='';mode=''; }
    }
    function act(key) {
      if(busy) return;
      msg='';
      switch(key) {
        case 'stats': el.remove();api.stats41(fault);return;
        case 'miga': case 'awg': case 'card': page=key;mode='';break;
        case 'share': page='miga';mode='';break;
        case 'openRouter': deviceName=el.querySelector('input').value.trim()||'Keenetic';page='awg';mode='';break;
        case 'copyInvite':msg='Приглашение скопировано.';break;
        case 'add':msg='NewYork добавлен в «Мои серверы».';break;
        case 'send':msg='Приглашение отправлено тестовому получателю.';break;
        case 'png':msg='Сохранено изображение miga-vpn-qr.png.';break;
        case 'inviteFile':msg=fault==='file'?'Файл недоступен.':'Сохранён файл miga-vpn.miga.';break;
        case 'file':case 'qr':case 'text':
          if(profile) format(key);
          else if(!device&&!unknown) wait('Проверяем доступ и выдаём профиль…',()=>{
            if(block()) return;
            if(fault==='lost41'||fault==='lost') unknown='issue';
            else {issue();format(key);}
          });
          break;
        case 'save':
          if(block()) break;
          filename=el.querySelector('input').value.trim();
          if(!filename||!filename.endsWith('.conf')) msg='Укажите имя файла с расширением .conf.';
          else if(fault==='file') msg='Не удалось завершить запись. Новый файл может быть неполным. Выберите другое место.';
          else if(fault==='unsafe41') msg='Безопасная замена невозможна. Выберите новое имя.';
          else {saved=true;mode='';msg='Сохранено · '+esc(filename);}
          break;
        case 'copy':msg=fault==='clip41'?'Буфер недоступен. Вернитесь к форматам для выбора файла или QR.':'Текст скопирован.';break;
        case 'replace':case 'revoke':back=page==='exit'?back:page;page='confirm';pending=key;break;
        case 'yes':
          page='card';mode='';
          if(fault==='lost41'){unknown=pending;profile='';break;}
          if(pending==='replace'){revision++;issue();page='awg';msg='Ключ заменён.';}
          else {device=false;profile='';msg='Устройство ID 104 отозвано.';}
          break;
        case 'check':wait('Проверяем операцию № 41…',()=>{
          if(['offline41','lost41','lost'].includes(fault)){msg='Нет подтверждения. Повторите проверку.';return;}
          device=unknown!=='revoke';
          if(unknown==='replace') revision++;
          unknown='';page='card';msg=device?'Выдача подтверждена. Копия ключа утеряна. Перевыпустите ключ.':'Отзыв подтверждён.';
        });break;
        case 'cancel':if(['confirm','exit'].includes(page)) page=back;mode='';break;
        case 'discard':case 'received':saved=true;page='awg';close();break;
        case 'close':close();break;
        case 'retry':wait('Проверяем доступ к службе…',()=>{
          if(reasons[fault]) msg=reasons[fault];
          else {api.restore41();return;}
        });break;
      }
      render();
    }
    el.onclick=e=>{e.stopPropagation();const b=e.target.closest('[data-flow]');if(b) act(b.dataset.flow);};
    el.onkeydown=e=>{
      e.stopPropagation();
      if(e.key==='Escape'){e.preventDefault();act(mode&&page==='awg'?'cancel':'close');}
      if(e.key==='Tab'){
        const controls=[...el.querySelectorAll('input,button:enabled')];
        if(!controls.length) return e.preventDefault();
        if(e.shiftKey&&e.target===controls[0]||!e.shiftKey&&e.target===controls.at(-1)){
          e.preventDefault();controls[e.shiftKey?controls.length-1:0].focus();
        }
      }
    };
    function change(value) {
      fault=value;
      msg='';
      if(['revoke41','replace41'].includes(value)&&device){
        invalid=value==='revoke41'?'Устройство ID 104 отозвано.':'Ключ ID 104 заменён другим администратором.';
        profile='';mode='';page='card';
      }
      if(!canIssue()&&page==='awg'){page='miga';mode='';}
      if(value==='key'){profile='';mode='';saved=false;}
      if(value==='port41') msg='Порт изменился. Обновите адрес подключения на роутере.';
      common=!limit||value==='common41';
      render();
    }
    sessions.set(phone,{el,change});
    change(fault);
  }
  window.flow41={views,start,change(phone,value){
    const session=sessions.get(phone);
    if(!session?.el.isConnected) return false;
    session.change(value);
    return true;
  }};
  const style=`
#flow41 {position:absolute;inset:0;z-index:9999;background:#12142375;display:grid;place-items:center;overflow:hidden;--paper:#fff;--ink:#112943;--accent:#075ea8;--soft:#ebf3fc;--line:#c6d4e4;color:var(--ink);font:14px/1.4 "Segoe UI",sans-serif;text-align:left}
#flow41.dark {--paper:#202933;--ink:#f5f8ff;--accent:#87c5ff;--soft:#2c3c4c;--line:#47596a;color-scheme:dark}
#flow41.phone {font:15px/1.42 Roboto,Arial,sans-serif;--paper:#f8faff;--accent:#1265ac}
#flow41.phone.dark {--paper:#202933;--accent:#87c5ff}
#flow41.large {font-size:19px}
#flow41 * {box-sizing:border-box}
#flow41 article {width:min(560px,95%);max-height:94%;overflow:auto;background:var(--paper);color:var(--ink);padding:20px;border-radius:10px;box-shadow:0 14px 42px #0003;display:flex;flex-direction:column;gap:13px;overflow-wrap:anywhere;outline:none}
#flow41 article>* {flex-shrink:0;margin:0}
#flow41.phone article {width:92%;border-radius:18px;padding:20px;max-height:88%;gap:12px}
#flow41.large article {max-width:345px}
#flow41 header,#flow41 nav,#flow41 .actions {display:flex;align-items:center;gap:6px;justify-content:space-between}
#flow41 header {font-size:1.18em}
#flow41 header button {border:0;background:transparent;font-size:1.25em;padding:0;width:40px}
#flow41 .actions {flex-wrap:wrap;justify-content:flex-start}
#flow41 nav {padding:4px;background:var(--soft);border-radius:10px}
#flow41 nav button {flex:1;min-width:0;padding-inline:3px;background:transparent;border:none;white-space:normal;font-size:clamp(12px,.95em,16px)}
#flow41 .formats {display:grid;gap:8px}
#flow41 button,#flow41 input {font:inherit;cursor:pointer;color:inherit;background:var(--paper);border:1px solid var(--line);padding:7px 12px;border-radius:6px;min-height:35px;max-width:100%;white-space:normal}
#flow41 input {display:block;width:100%;cursor:text}
#flow41.phone button {min-height:48px;border-radius:10px;color:var(--accent);font-weight:500}
#flow41 button.hot {background:var(--accent);color:var(--paper);border-color:var(--accent)}
#flow41 button:hover {box-shadow:inset 0 0 0 2px var(--line)}
#flow41 button:disabled {opacity:.62;cursor:wait}
#flow41 small {font-size:.93em;opacity:.85}
#flow41 pre,#flow41 .note {padding:12px;border-radius:8px;background:var(--soft);white-space:pre-wrap;user-select:none;font-size:.95em}
#flow41 svg {align-self:center;width:min(205px,100%);height:auto}
#flow41 [role=status] {color:var(--accent);font-weight:600}
#flow41.inline {position:static;display:block;background:transparent}
#flow41.inline article {width:100%;max-height:none;padding:4px;box-shadow:none;background:transparent;gap:8px}
#flow41.inline button {align-self:flex-start}
#flow41 [role=status]:empty {display:none}
`;
})();

