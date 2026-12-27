// MIGA-24. Local examples only. No requests or writes to the application model.
(() => {
  const root = document.querySelector('#r24');
  const q = selector => root.querySelector(selector);
  const cases = {base:'Домен и подсеть', empty:'Без пересечений', stale:'Выбор устарел', format:'Другой формат', ...Object.fromEntries([99,100,101,150].map(n => [n,n+' участков']))};
  const servers = {a:'Nord · Хельсинки', b:'Nord · Берлин'};
  const modes = {lists:'Правила из списков',plain:'Обычные правила'};
  const address = {a:'fi-01.example',b:'de-02.example'};
  const titles = {home:'Маршрутизация',list:'Пересечения',choice:'Выбор сервера',preview:'Просмотр',summary:'Что ожидает применения',waiting:'Применение…',error:'Не удалось применить',success:'Изменения применены'};
  let screen, mode, datasets, fixture, timer, scope, target, notice, search, filter, page, fail, phone, navWin, navPhone, titleWin;
  let theme = 'dark';
  const data = () => datasets[mode];
  const left = () => data().rows.filter(r => !r.to).length;
  const rules = rows => rows.reduce((sum,r) => sum+r.a.length+r.b.length,0);
  const build = (id,name,a=[name],b=[name]) => ({id,name,a,b});
  const generated = id => build(id,`service-${String(id+1).padStart(3,'0')}.example.org`);
  function make() {
    let rows = fixture==='empty' || fixture==='format' ? [] : Number(fixture) ?
      Array.from({length:Number(fixture)},(_,id)=>generated(id)) : [
        build(0,'accounts.google.com',undefined,['*.google.com']),
        build(1,'11.0.0.96–11.0.0.99',['11.0.0.0/24','11.0.0.64/26'],['11.0.0.96/30']),
        build(2,'authentication-service-europe-west-004.production.accounts.example.org',undefined,['*.accounts.example.org'])
      ];
    if(fixture==='stale') {
      rows[0].stale='Цель профиля изменилась. Прежний выбор «Nord · Берлин» снят.';
      rows[1].to='a'; rows[2].to='b';
    }
    return {rows,version:1,applied:false};
  }
  function restart(value='base'){
    clearTimeout(timer);
    fixture=value; mode='lists'; datasets={lists:make(),plain:make()};
    screen='home'; notice=''; fail=false; clearSearch(); render();
  }
  function clearSearch(){clearSelection();listScroll=0;search=''; filter='any'; page=0}
  function source(r,k){
    if(mode==='plain') return modes.plain;
    return k==='a'?'Работа · На устройстве':'Сервисы · Каталог · v'+data().version;
  }
  function matches(){
    const term = search.trim().toLowerCase();
    return data().rows.filter(r => (filter==='any'||(filter==='done'?r.to:!r.to)) &&
      [r.name,...r.a,...r.b,source(r,'a'),source(r,'b'),...Object.values(servers),...Object.values(address)].join(' ').toLowerCase().includes(term));
  }
  function btn(action,text,style='',disabled=false){
    return `<button type="button" class="rbtn ${style}" data-r24="${action}" ${disabled?'disabled':''}>${text}</button>`;
  }
  const group = (...parts)=>`<div class="rline">${parts.join('')}</div>`;
  const hint = text=>`<div class="rsub">${text}</div>`;
  const warning = text=>`<div class="rwarn" role="status">${text}</div>`;
  const panel = text=>`<div class="rpanel">${text}</div>`;
  const total = () => data().rows.length;
  const counts = ()=>`<b>${left()?'Не решено '+left():'Решено '+total()} из ${total()}</b> · Исходных правил ${rules(data().rows)}`;
  function controls(){
    const canRefresh=mode==='lists' && total() && ['list','home','preview'].includes(screen);
    return `<div class="rlab">
      ${group('<strong>Пересечения маршрутов</strong>',hint('Макет MIGA-24 · тестовые данные и имитация сети'),'<a href="#all">Все макеты</a>')}
      ${group(btn('windows','Windows',phone?'':'primary'),btn('android','Android',phone?'primary':''),
        `<select aria-label="Пример" id="r24-case">${['base','99','100','101','150','empty','stale','format'].map(c=>`<option value="${c}" ${fixture===c?'selected':''}>${cases[c]}</option>`).join('')}</select>`,
        btn('theme',theme==='light'?'Тёмная тема':'Светлая тема'),btn('restart','Начать заново'),
        canRefresh?btn('change',screen==='preview'?'Изменить состав':'Обновить список')+btn('republish','Переиздать список'):'',
        screen==='summary'?btn('fail',fail?'✓ Сбой включён':'Сбой применения',fail?'primary':''):'')}
    </div>`;
  }
  const message = ()=> notice?warning(notice):'';
  function home(){
    const incompatible=fixture==='format';
    const intro=incompatible?warning('Формат правил не поддерживается. Оригинал сохранён. Откройте его в совместимой версии MIGA. Рабочие маршруты не изменены.'):
      total()?`<div class="rnotice ${left()?'':'resolved'}">${group(`<div class="rgrow"><b>${left()?'Пересечения маршрутов':'Все пересечения решены'}</b>${hint(counts())}</div>`,btn('open',left()?'Выбрать серверы':'Проверить выбор','primary'))}
      ${left()?hint('До применения выберите сервер для каждого участка. Действуют прежние маршруты.'):''}</div>`:panel('Пересечений нет. Для каждого участка задан один сервер.');
    return message()+group(`<b class="rgrow">${modes[mode]}</b>`,mode==='lists'?btn('plain','Перейти к обычным правилам','secondary'):btn('lists','Вернуться к спискам','secondary'))+
      intro+(incompatible?'':panel(`<div class="rline"><input id="r24-home-search" type="search" placeholder="Название или правило" aria-label="Поиск" class="rgrow"><select id="r24-server" aria-label="Показать"><option value="">Все серверы</option><option value="a">Хельсинки</option><option value="b">Берлин</option></select></div>
      <div id="r24-sources">${homeRows()}</div>`));
  }
  function homeRows(term='',key=''){
    return ['a','b'].filter(k=>(!key||key===k)&&[source({id:0},k),servers[k],...data().rows.flatMap(r=>r[k])].join(' ').toLowerCase().includes(term.trim().toLowerCase())).map(k=>{
      const n=total()?data().rows.reduce((sum,r)=>sum+r[k].length,0):1;
      return `<details class="ritem"><summary><b>${mode==='lists'?source({id:0},k).split(' · ')[0]:servers[k]}</b>${hint((mode==='lists'?source({id:0},k).split(' · ').slice(1).join(' · ')+' · '+servers[k]+' · ':'')+'Правил '+n+' · Включено')}</summary>
        ${(total()?data().rows.flatMap(r=>r[k]):[k==='a'?'example.org':'example.net']).map(rule=>hint(rule)).join('')}
        ${hint('Для редактирования правил'+(mode==='lists'?', переноса и удаления списков':'')+' откройте редактор в общем макете.')}${btn('editor','Открыть общий макет','secondary')}</details>`;
    }).join('')||hint('Ничего не найдено');
  }
  // Selection is a set of rows, independent of each row's draft destination.
  const selected = new Set();
  let bulkServer='', bulkPreview=false;
  function clearSelection(){
    selected.clear();
    bulkServer='';
    bulkPreview=false;
  }
  function serverPicker(row){
    const key=row?'server-'+row.id:'bulk-server';
    const value=row?row.to:bulkServer;
    return `<select data-r24="${key}" aria-label="${row?'Сервер для '+row.name:'Сервер для отмеченных'}">
      <option value="">${row?'Не назначен':'Выберите сервер'}</option>
      ${Object.keys(servers).map(k=>`<option value="${k}" ${value===k?'selected':''}>${servers[k]} · ${address[k]}</option>`).join('')}
    </select>`;
  }
  function assignmentRow(r){
    return `<div class="rassign">
      <label><input type="checkbox" data-r24="check-${r.id}" aria-label="Отметить ${r.name}" ${selected.has(r)?'checked':''}></label>
      <button type="button" data-r24="row-${r.id}" class="rdetail" title="Посмотреть исходные правила">
        <span><b>${r.name}</b>${hint((r.stale?'Выбор устарел · ':'')+'Исходных правил '+rules([r]))}</span><span aria-hidden="true">›</span>
      </button>
      ${serverPicker(r)}
    </div>`;
  }
  function outsidePage(){
    const current=matches().slice(page,page+100);
    return selected.size-current.filter(r=>selected.has(r)).length;
  }
  function selectionText(){
    const outside=outsidePage();
    return 'Выбрано '+selected.size+' из '+matches().length+(outside?' · На других страницах '+outside:'');
  }
  function results(){
    const found=matches(), rows=found.slice(page,page+100);
    const unassigned=found.filter(r=>!r.to).length;
    const limited=found.length!==total();
    return `<div class="rselect">
      ${btn('all','Выбрать все ('+found.length+')','',!found.length)}
      ${btn('none','Снять все','',!selected.size)}
      ${btn('unassigned','Выбрать неназначенные ('+unassigned+')','',!unassigned)}
      ${found.length>100?btn('visible','Видимые '+rows.length):''}
      ${limited?hint('Найдено '+found.length+' из '+total()):''}
    </div>
    <div class="rbulk">
      <span aria-live="polite" id="r24-marked">${selectionText()}</span>
      ${serverPicker()}${btn('fill','Заполнить','primary',!bulkServer||!selected.size)}
    </div>
    <div class="rcolumns"><span>Правило</span><span>Сервер</span></div>
    ${rows.map(assignmentRow).join('')||hint('Нет совпадений. Измените поиск или фильтр.')}
    ${found.length>100?group(btn('prev','Назад', '',!page),hint((page+1)+'–'+(page+rows.length)+' из '+found.length),btn('next','Далее','',page+100>=found.length)):''}`;
  }
  function list(){
    return message()+`<div class="rcounts">${counts()}</div>`+panel(`<div class="rline rsearch">
      <label for="r24-search">Поиск</label>
      <input id="r24-search" class="rgrow" type="search" placeholder="Правило или источник" aria-label="Правило или источник">
      <label for="r24-filter">Показать</label>
      <select aria-label="Статус" id="r24-filter"><option value="any">Все</option><option value="left">Не назначен</option><option value="done">Назначен</option></select>
      </div><div id="r24-results">${results()}</div>`);
  }
  function updateSelection(){
    root.dataset.selected=selected.size;
    q('#r24-marked').textContent=selectionText();
    q('[data-r24=none]').disabled=!selected.size;
    q('[data-r24=fill]').disabled=!selected.size||!bulkServer;
    root.querySelectorAll('.rassign input').forEach(box=>{
      box.checked=selected.has(data().rows[Number(box.dataset.r24.slice(6))]);
    });
  }
  function reconcileSelection(){
    const found=matches();
    for(const row of selected)if(!found.includes(row))selected.delete(row);
    if(page>=found.length)page=0;
  }
  function neighbor(r){
    if(r.name==='accounts.google.com')return 'Для mail.google.com сохранится маршрут через Берлин по маске *.google.com.';
    if(r.name.startsWith('11.'))return 'Соседние адреса 11.0.0.95 и 11.0.0.100 по-прежнему идут через Хельсинки.';
    return 'Остальные назначения сохранятся.';
  }
  function coverage(rows,changes=false){
    const destination=row=>servers[row.to]||'Сервер не выбран';
    if(changes&&rows.length<=5)return rows.map(r=>`<div class="ritem"><b>${r.name}</b> → ${destination(r)}</div>`).join('');
    return `<details class="ritem"><summary>Участков ${rows.length} из ${total()} · Исходных правил ${rules(rows)}</summary>${rows.map(r=>`<div class="ritem"><b>${r.name}</b>${changes?hint(destination(r)):''}${['a','b'].map(k=>hint(r[k].join(', ')+' · '+source(r,k)+' · '+servers[k])).join('')}</div>`).join('')}</details>`;
  }
  function choose(){
    const single=scope.length===1, r=scope[0], preview=screen==='preview';
    const item=single?`<div><b class="rname">${r.name}</b>${hint('Исходных правил '+rules(scope)+(r.to?' · Сейчас '+servers[r.to]:''))}</div>`:coverage(scope);
    const old=scope.filter(r=>r.to && r.to!==target).length;
    const options=['a','b'].map(k=>btn(k,`<span class="rgrow"><b>${servers[k]}</b>${hint(address[k])}${single?r[k].map(rule=>`<div class="rrule">${rule}</div>`).join(''):''}${hint(source(r,k))}</span><span class="rpick">${single&&r.to===k?'✓ Выбрано':'Выбрать'}</span>`,'rrow')).join('');
    const remaining=left()-scope.filter(row=>!row.to).length;
    return (bulkPreview&&outsidePage()?warning('Включены строки с других страниц · '+outsidePage()):'')+item+(single&&r.stale?warning(r.stale):'')+
      (preview&&!single?hint(remaining?'Останется без решения '+remaining+' из '+total()+'.':'После подтверждения можно применить все решения.'):'')+
      (preview?panel(`<b>${single?r.name:'Все выбранные участки'} → ${servers[target]}</b>${hint(address[target]+' · Ваш выбор для '+(single?'этого участка':'этих участков')+' имеет приоритет.')}${single?hint('Совпадение · '+r[target].join(', ')+' · '+source(r,target)):''}`)+(old?warning('Будут заменены прежние решения · '+old):''):
        `<div>${single?'Через какой сервер направить трафик?':'Выберите сервер для всех выбранных участков'}</div>`+`<div class="roptions">${options}</div>`)+
      hint((single?neighbor(r)+' ':'')+(mode==='lists'?'Списки не перемещаются. ':'')+'Исходные правила сохраняются.');
  }
  function content(){
    switch(screen){
      case 'home':return home();
      case 'list':return list();
      case 'choice':case 'preview':return choose();
      case 'summary':return panel(`<b>Маршрутизация · ${modes[mode]}</b>${hint(counts())}${coverage(data().rows,true)}`)+
        (left()?warning('Сначала решите все пересечения.'):'Черновик заменит рабочие маршруты после успешного применения. VPN останется выключенным.')+
        (fail?warning('Макет · при следующей попытке произойдёт сбой.'):'' );
      case 'waiting':return '<progress aria-label="Применение"></progress>Проверяем маршруты. VPN выключен.';
      case 'error':return warning('Не удалось сохранить маршруты. Рабочая конфигурация сохранена, VPN выключен. Повторите попытку или вернитесь к черновику.');
      case 'success':return panel(`<b>Маршруты сохранены</b>${hint(modes[mode]+' · Решено '+total()+' из '+total())}${hint('VPN выключен. Новые маршруты вступят в силу при подключении.')}`);
    }
  }
  function actions(){
    const cancel=btn('cancel','Отмена','secondary');
    switch(screen){
      case 'choice':return (scope.some(r=>r.to)?btn('reset','Сбросить выбор'):'')+cancel;
      case 'preview':return cancel+btn('confirm','Подтвердить','primary');
      case 'summary':return cancel+btn('apply','Применить','primary',!!left());
      case 'error':return btn('retry','Повторить','primary');
      case 'success':return btn('done','Готово','primary');
      default:return '';
    }
  }
  function body(){
    const back=['list','choice','preview','summary','error'].includes(screen);
    const footer=actions();
    return `<div class="rcontent"><div class="rhead">${back?btn('back',phone?'‹ Назад':'← Назад','secondary'):''}<h2 tabindex="-1">${titles[screen]}</h2></div>
      <div class="rscroll">${content()}</div>${footer?`<div class="rfoot">${footer}</div>`:''}</div>`;
  }
  function pending(){
    if(!['home','list'].includes(screen)||!total()||data().applied) return '';
    return `<div class="rpending">${btn('summary','Что ожидает применения','secondary')+btn('to-apply','Применить','primary',!!left())}</div>`;
  }
  // Use the common viewer's navigation and icons. Keep its event handlers on the original nodes.
  function navCopy(node,attr){
    if(!node)return '';
    const nav=node.cloneNode(true);
    nav.querySelectorAll('button').forEach(b=>{
      const id=b.getAttribute(attr), selected=id==='routes';
      b.setAttribute('data-r24','nav-'+id);
      b.classList.toggle(phone?'selected':'is-active',selected);
      b.removeAttribute('aria-current');
      if(selected)b.setAttribute('aria-current','page');
      if(phone)b.setAttribute('aria-selected',selected);
    });
    return nav.outerHTML;
  }
  function shell(){
    const app=body();
    if(phone)return `<div data-r24-frame class="rphone" data-theme="${theme}">${app}${pending()}${navPhone}</div>`;
    return `<div data-r24-frame class="w1412-app" data-theme="${theme}"><div class="w1412-window">${titleWin}
      <div class="w1412-body"><aside class="w1412-sidebar">${navWin}<div class="w1412-side-footer"><div class="w1412-version">Версия 1.4.19</div>${pending()}</div></aside>${app}</div></div></div>`;
  }
  let listScroll=0;
  function render(focus=''){
    if(root.dataset.screen==='list'&&['choice','preview','summary'].includes(screen))listScroll=q('.rscroll').scrollTop;
    if(phone&&screen!=='home'&&!history.state?.nested24)history.pushState({nested24:true},'',location.href);
    const scroll=q('.rscroll')?.scrollTop||0;
    Object.assign(root.dataset,{screen,mode,selected:selected.size,left:left(),total:total(),rules:rules(data().rows)});
    root.innerHTML=controls()+shell();
    root.querySelectorAll('[data-testid],[data-action],[data-act]').forEach(el=>['data-testid','data-action','data-act'].forEach(attr=>el.removeAttribute(attr)));
    if(screen==='list'){
      q('#r24-search').value=search;
      q('#r24-filter').value=filter;
      q('.rscroll').scrollTop=listScroll;
    }
    if(!phone){
      const title=q('.w1412-window-title');
      if(title) title.textContent=total()&&!data().applied?'MIGA (изменено)':'MIGA';
      root.querySelectorAll('.w1412-caption').forEach(b=>b.tabIndex=-1);
    }
    const el=focus&&q(`[data-r24="${focus}"]`);
    (el||q('h2')).focus({preventScroll:true});
    if(el){if(screen!=='list')q('.rscroll').scrollTop=scroll; el.scrollIntoView({block:'nearest'})}
  }
  function back(){
    if(screen==='waiting'||screen==='home')return;
    const previous=screen;
    screen=({list:'home',choice:'list',preview:bulkPreview?'list':'choice',summary:total()?'list':'home',error:'list',success:'home'})[screen];
    render(previous==='choice'?'row-'+scope[0].id:previous==='preview'?(bulkPreview?'fill':target):previous==='list'?'open':'');
  }
  function apply(){
    if(left()||!total())return;
    screen='waiting'; render();
    timer=setTimeout(()=>{
      screen=fail?'error':'success'; data().applied=!fail; fail=false; render();
    },900);
  }
  function change(action){
    const d=data(), first=d.rows[0];
    d.applied=false;
    if(action==='change'&&screen==='preview'){
      d.rows.push(generated(total())); clearSearch();
      notice='Состав изменился. Участков теперь '+total()+'. Выберите охват и сервер заново.';
    }else{
      d.version++; first.to=null;
      first.stale=action==='republish'?'Это новая публикация с прежним названием. Выберите сервер заново.':'Список «Сервисы» обновлён. Подтвердите сервер для изменённого правила.';
      notice=first.stale+' Остальные решения сохранены.';
      clearSearch();
    }
    screen='list';
  }
  function act(action){
    if(action==='windows'||action==='android'){
      location.hash=action==='windows'?'miga24':'miga24-android';return;
    }
    if(action==='restart')return restart(fixture);
    if(action==='theme'){theme=theme==='light'?'dark':'light';return render('theme')}
    if(screen==='waiting')return;
    if(action==='back')return back();
    if(action==='apply'||action==='retry')return apply();
    if(action==='fail'){fail=!fail;return render('fail')}
    if(action==='change'||action==='republish')change(action);
    else if(action==='lists'||action==='plain'){mode=action;clearSearch();notice=''}
    else if(action==='open'){screen='list';clearSearch()}
    else if(action==='next'||action==='prev'){listScroll=0;page+=action==='next'?100:-100}
    else if(['all','none','visible','unassigned'].includes(action)){
      const found=matches();
      selected.clear();
      const marked=action==='all'?found:action==='visible'?found.slice(page,page+100):
        action==='unassigned'?found.filter(r=>!r.to):[];
      marked.forEach(row=>selected.add(row));
      updateSelection();return;
    }else if(action==='fill'){
      scope=matches().filter(row=>selected.has(row));
      if(!scope.length||!bulkServer)return;
      bulkPreview=true;target=bulkServer;screen='preview';notice='';
    }else if(action.startsWith('row-')){
      scope=[data().rows[Number(action.slice(4))]];
      bulkPreview=false;screen='choice';notice='';
    }else if(action==='a'||action==='b'){target=action;screen='preview'}
    else if(action==='cancel'||action==='confirm'||action==='reset'){
      if(action!=='cancel'){
        for(const r of scope){
          r.to=action==='reset'?null:target; r.stale='';
        }
        data().applied=false;
        if(bulkPreview){clearSelection();listScroll=0}else reconcileSelection();
      }
      screen='list';
    }else if(action==='summary'||action==='to-apply'){bulkPreview=false;screen='summary';notice=''}
    else if(action==='done'||action==='nav-routes'){screen='home';notice=''}
    else if(action.startsWith('nav-')||action==='editor'){
      const key=action==='editor'?'routes':action.slice(4);
      document.getElementById(phone?'platformAndroid':'platformWindows').click();
      const pageRoot=phone?frame():document.querySelector('#appMount');
      pageRoot.querySelector(phone?`.navitem[data-page="${key}"]`:`[data-nav="${key}"]`)?.click();
      location.hash='all';document.querySelector('#stagePaper').scrollIntoView();return;
    }
    render();
  }
  root.addEventListener('click',event=>{
    const b=event.target.closest('[data-r24]');
    if(b?.matches('button'))act(b.dataset.r24);
  });
  root.addEventListener('input',({target:el})=>{
    if(el.id==='r24-search'||el.id==='r24-filter'){
      search=q('#r24-search').value;filter=q('#r24-filter').value;page=0;
      clearSelection();root.dataset.selected=0;listScroll=0;
      q('#r24-results').innerHTML=results();
    }else if(el.id==='r24-home-search'||el.id==='r24-server'){
      q('#r24-sources').innerHTML=homeRows(q('#r24-home-search').value,q('#r24-server').value);
    }
  });
  root.addEventListener('change',({target:el})=>{
    if(el.id==='r24-case')return restart(el.value);
    if(el.id==='r24-filter'&&el.value!==filter){el.dispatchEvent(new Event('input',{bubbles:true}));return}
    const key=el.dataset.r24||'';
    if(key==='bulk-server'){bulkServer=el.value;updateSelection()}
    else if(key.startsWith('check-')){
      const row=data().rows[Number(key.slice(6))];
      if(el.checked)selected.add(row);else selected.delete(row);
      updateSelection();
    }else if(key.startsWith('server-')){
      const row=data().rows[Number(key.slice(7))];
      row.to=el.value||null;
      row.stale='';notice='';data().applied=false;
      reconcileSelection();
      listScroll=q('.rscroll').scrollTop;
      render(key);
    }
  });
  const frame=()=>document.querySelector('[data-testid=android-frame]').contentDocument;
  const active=()=>document.body.classList.contains('focus24');
  function route(){
    const hash=location.hash.toLowerCase();
    if(!hash&&/miga-24\.html$/i.test(location.pathname)){location.replace('#miga24');return}
    const on=['#miga24','#miga24-android'].includes(hash);
    if(!on){
      if(active()){document.body.classList.remove('focus24');root.innerHTML='<a href="#miga24">MIGA-24 · Пересечения маршрутов</a>';clearTimeout(timer);screen=null}
      return;
    }
    document.body.classList.add('focus24');
    phone=hash.endsWith('-android');
    if(phone){
      document.getElementById('platformAndroid').click();
      navPhone=navCopy(frame()?.querySelector('.navrow'),'data-page');
    }else{
      document.getElementById('platformWindows').click();
      navWin=navCopy(document.querySelector('#appMount .w1412-nav'),'data-nav');
      titleWin=document.querySelector('#appMount .w1412-titlebar')?.outerHTML||'';
    }
    if(screen)render();else restart();
    window.scrollTo(0,0);
  }
  window.addEventListener('popstate',()=>{
    if(active()&&phone&&location.hash==='#miga24-android'&&!history.state?.nested24)back();
  });
  window.addEventListener('keydown',e=>{
    if(active()&&e.key==='Escape'){e.preventDefault();e.stopImmediatePropagation();back()}
  },true);
  window.addEventListener('load',route,{once:true});
  window.addEventListener('hashchange',route);
})();
