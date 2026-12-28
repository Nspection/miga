// Local fixtures only. The shared Windows settings view owns the connection card.
(() => {
  const M = window.MigaDesign, app = M.win1412;
  const W = 'WinDivert', F = 'WinpkFilter';
  const scenarios = {
    initial:['По умолчанию'], off:['VPN выключен'], draft:['Есть черновик DNS'],
    active:['Работает WinpkFilter'], measured:['Проверена доставка'], queued:['Выбор отложен'], pending:['Ждём подтверждения'],
    missing:['Нет драйвера','Драйвер WinpkFilter не установлен. Установите его вручную с официального сайта и повторите проверку.'],
    incompatible:['Несовместимая версия','Версия WinpkFilter несовместима с MIGA. Обновите драйвер вручную.'],
    busy:['Драйвер занят','WinpkFilter занят другой программой. Закройте её и повторите проверку.'],
    reboot:['Нужна перезагрузка','Чтобы завершить настройку WinpkFilter, перезагрузите компьютер.'],
    isolation:['Изоляция не подтверждена','Не удалось подтвердить изоляцию трафика. Оставьте WinDivert до устранения конфликта.'],
    mtu:['MTU выше 1500','WinpkFilter недоступен при MTU выше 1500. Проверьте параметры сетевого адаптера.'],
    network:['Нет сети','Нет сети. Проверьте подключение к интернету.'],
    lost:['Захват потерян','WinpkFilter перестал перехватывать пакеты. Проверьте состояние службы.'],
    cleanup:['Очистка не завершена','Служба ещё не освободила перехват. Подключение приостановлено до завершения очистки.'],
    unknown:['Нет ответа службы','Служба не подтвердила результат. Обновите статус перед повторной попыткой.'],
    fallback:['Автоматический возврат','WinpkFilter не смог начать перехват. MIGA вернулась на WinDivert. Для новой попытки проверьте WinpkFilter и подтвердите выбор.'],
    service:['Служба отключена','Служба MigaClient отключена. Настройка сохраняется на этом ПК без запуска службы. Для подключения включите службу в настройках.'],
    empty:['Нет профилей','Нет профилей. Для подключения добавьте сервер.'],
    fixed:['Причина устранена','Драйвер установлен вручную. Проверьте готовность WinpkFilter.']
  };
  const $ = s => document.querySelector(s);
  let demo, mode="initial", preference, actual, previous, feedback, connecting, held, unavailable;
  const button = (key,text,other='') => `<button type="button" data-c51="${key}" ${other}>${text}</button>`;
  const error = () => held && mode!=='pending' ? scenarios.fallback[1] : scenarios[mode][1] || scenarios[unavailable]?.[1];
  const next = () => held ? W : preference || W;
  const ready = () => !error() && mode!=='pending';
  const status = () => actual || ({
    network:'Ожидание сети', lost:'Захват потерян', cleanup:'Идёт очистка',
    pending:'Проверяем '+connecting, unknown:'Статус неизвестен', service:'Служба отключена'
  }[mode] || 'VPN выключен');
  function card() {
    const s=app.getState();
    if(s?.preferences && !s.preferences.serviceEnabled && mode!=='service') {
      mode='service';actual=null;held=false;feedback='';previous=undefined;
    } else if(s?.preferences?.serviceEnabled && mode==='service') {
      mode='off';actual=null;feedback='';
      s.preferences.diagText='Туннель · VPN выключен';
    }
    return `<section class="c51" aria-label="Перехват трафика">
      <header><strong>Перехват трафика</strong>${button('choose','Изменить')}${button('diag','Диагностика')}</header>
      <dl><dt>Сейчас</dt><dd>${status()}</dd>
      <dt>При следующем подключении</dt><dd>${next()}${!preference?' <small>· По умолчанию</small>':''}</dd>
      ${held?'<dt>Сохранённый выбор</dt><dd>WinpkFilter</dd>':''}</dl>
      ${error()?`<div class="c51-msg c51-warn">${error()}</div>`:''}
      <div class="c51-msg" role="status">${mode==='pending'?'Ждём подтверждения перехвата и применения правил. '+feedback:feedback || (ready()&&!M.choose34?'WinpkFilter готов к работе.':'')}</div>
      <footer>${previous!==undefined ? button('undo','Отменить выбор'):''}
      ${preference===F ? button('return','Вернуться на WinDivert'):''}
      ${mode==='missing'?button('site','Официальный сайт'):''}
      ${error() && !['service','empty','pending'].includes(mode)?button('check',held?'Проверить WinpkFilter':'Проверить снова'):''}
      </footer></section>`;
  }
  function redraw(focus) {
    const box = $('.c51');
    if (box) box.outerHTML = card();
    const target = $('[data-c51="'+focus+'"]') || $('[data-c51="choose"]');
    target?.focus({preventScroll:true});
    if (focus && target) target.scrollIntoView({block:'nearest'});
    $('#advance51').disabled = !!error() && !held && !(unavailable && next()===W);
    $('#advance51').textContent = mode==='pending'?'Подтвердить подключение':'Следующее подключение';
  }
  function save(value, undo=false) {
    const prior = {preference,held};
    preference = undo ? value.preference : value;
    held = undo ? value.held : false;
    previous = undo ? undefined : prior;
    if(mode==='fallback') mode='initial';
    feedback = (undo?'Выбор отменён.':'Сохранено на этом ПК.') + (actual?' Текущий сеанс продолжается.': ' VPN не запускается.');
    redraw('choose');
  }
  function modal(title, body, actions, origin) {
    const frame = $('.w1412-window');
    for(const el of frame.children) el.inert=true;
    $('#lab51').inert=true;
    frame.insertAdjacentHTML('beforeend',`<div class="c51-shade"><div role="dialog" aria-modal="true" aria-labelledby="heading51" class="c51-dialog">
      <article><h2 id="heading51">${title}</h2>${body}</article><footer>${actions}</footer></div></div>`);
    const shade = $('.c51-shade');
    const close = () => {
      shade.remove();
      for(const el of frame.children) el.inert=false;
      $('#lab51').inert=false;
      origin?.focus({preventScroll:true});
    };
    shade.onkeydown = e => {
      if(e.key==='Escape') {e.preventDefault();e.stopPropagation();close();}
      if(e.key==='Tab') {
        const controls = [...shade.querySelectorAll('input:checked, button:enabled')];
        const edge = e.shiftKey?controls[0]:controls.at(-1);
        if(document.activeElement===edge){e.preventDefault();(e.shiftKey?controls.at(-1):controls[0]).focus();}
      }
    };
    shade.onclick = e => {
      const key = e.target.dataset.c51;
      if(!key)return;
      const value = shade.querySelector('input:checked')?.value;
      close();
      if(key==='save') save(value);
      if(key==='retry') choose(origin,true);
    };
    (shade.querySelector('input:checked:enabled') || shade.querySelector('input:enabled,button:enabled')).focus();
  }
  function choose(origin, retry=false) {
    const available = ready() || retry;
    const option = (name,label) => `<label><input type="radio" name="capture51" value="${name}" ${name===(retry?F:next())?'checked':''} ${name===F&&!available?'disabled':''}>
      <span><b>${name}</b><br><small>${label}</small></span></label>`;
    modal('Перехват трафика',`
      Только на этом ПК, со следующего подключения. Другие настройки и текущий сеанс не изменятся.
      ${option(W,'Проверенный вариант · По умолчанию')}
      ${option(F,'Экспериментальный вариант')}
      <p>${available?'WinpkFilter готов. При подключении MIGA ещё раз проверит совместимость.':error()||'Идёт проверка подключения.'}</p>
      <p>Вернуться на WinDivert можно в любой момент. Драйвер WinpkFilter останется на компьютере.</p>`,
      button('save','Сохранить','class="primary51"')+button('cancel','Отмена'),origin);
    const update = () => {
      const selected = $('.c51-dialog input:checked');
      $('[data-c51=save]').disabled = selected.disabled || (!retry && selected.value===preference);
    };
    $('.c51-dialog').onchange = update;
    update();
  }
  function diagnostics(origin) {
    const measured = mode==='measured';
    const result = measured?'Подтверждён':'Нет данных';
    modal('Диагностика перехвата',`<dl>
      <dt>VPN</dt><dd>${actual?'Подключён':status()}</dd>
      <dt>Источник данных</dt><dd>${actual || 'Нет подтверждения'}</dd>
      <dt>Захват пакетов</dt><dd>${mode==='lost'?'Потерян':actual?'Подтверждён':'Нет данных'}</dd>
      <dt>Выход пакетов</dt><dd>${result}</dd>
      <dt>Пакет получен приложением</dt><dd>${measured?'Да':'Нет данных'}</dd>
      <dt>Правила маршрутизации</dt><dd>${actual?'Применены':'Нет данных'}</dd></dl>
      <p>${error() || (measured?'Доставку подтвердило тестовое приложение.':'Для подтверждения доставки нужен отдельный тест в приложении.')}</p>`,
      button('cancel','Закрыть'),origin);
  }
  function check(origin) {
    if(held && mode!=='pending') return choose(origin,true);
    if(mode==='fixed') {unavailable=null;mode='initial';feedback='Проверка завершена. WinpkFilter готов к работе.';}
    else feedback='Проверка завершена. Причина не устранена.';
    redraw('check');
  }
  function sync() {
    const s=app.getState(), t=s.tunnel;
    t.localState=actual?'Running':mode==='service'?null:'Stopped';
    t.serviceStatus=actual?'Работает':status();
    t.sessionState=actual?'ready':'';
    s.preferences.serviceEnabled=mode!=='service';
    s.preferences.diagText='Туннель · '+t.serviceStatus;
    s.viewport=innerWidth<984?{width:855,height:530}:{width:984,height:562};
    s.section='preferences';
    app.render();
    const list=$('.w1412-pref-page');
    list.scrollTop=$('.w1412-pref-connection').getBoundingClientRect().top-list.getBoundingClientRect().top-10;
    redraw();
  }
  function load(id) {
    const s=app.loadScenario(id==='service'?'settings-service-disabled-dark':'settings-small-dark');
    mode=id;
    unavailable=['missing','busy','incompatible','reboot','isolation','mtu','fixed'].includes(id)?id:null;
    previous=id==='queued'?{preference:null,held:false}:undefined;
    held=id==='fallback';
    connecting=id==='pending'?F:null;
    feedback='';
    actual=['off','network','pending','lost','cleanup','unknown','service','empty'].includes(id)?null:['active','measured'].includes(id)?F:W;
    preference=['active','measured','queued','network','pending','lost','cleanup','unknown','fallback','service','empty'].includes(id)?F:null;
    s.themePreference=$('#theme51').value;
    Object.assign(s.preferences.updates,{installed:'1.4.19',buildVersion:'1.4.19.0',version:'1.4.20'});
    if(id==='draft')s.preferences.dns=!s.preferences.saved.dns;
    if(id==='empty'){
      s.tunnel.profiles=s.tunnel.persistedProfiles=[];
      s.tunnel.splitPrimaryServerId=s.tunnel.fullRoutingServerId=null;
    }
    sync();
  }
  function init() {
    if(demo)return;
    if(location.hash!=='#miga34-driver' && location.hash!=='#miga51' && !document.body.hasAttribute('data-demo51'))return;
    demo=true;
    if(location.hash!=='#miga34-driver') document.body.classList.add('demo51');
    document.title='MIGA-51 · Перехват трафика';
    $('#lab51').innerHTML=`<strong>Перехват трафика<small>Макет MIGA-51 · Windows</small></strong>
      <select aria-label="Сценарий" id="scenario51">${Object.entries(scenarios).map(([key,[name]])=>`<option value="${key}">${name}</option>`).join('')}</select>
      <button id="advance51"></button>
      <select aria-label="Тема" id="theme51" style="width:108px"><option value="dark">Тёмная</option><option value="light" selected>Светлая</option></select>
      <button id="reset51">Сбросить</button>`;
    M.capture51={card,modal,button,save,load};
    $('#scenario51').onchange=$('#reset51').onclick=()=>load($('#scenario51').value);
    $('#theme51').onchange=()=>{app.setTheme($('#theme51').value);sync();};
    $('#advance51').onclick=()=>{
      if(mode==='pending') {
        actual=connecting;
        mode=actual===F?'active':unavailable || 'initial';
        feedback='Подключено. Перехват и применение правил подтверждены.';
      } else {
        connecting=next();
        mode='pending';actual=null;feedback='';previous=undefined;
      }
      sync();
    };
    $('#appMount').addEventListener('click',e=>{
      const el=e.target.closest('.c51 button');
      if(!el)return;
      e.stopImmediatePropagation();
      switch(el.dataset.c51) {
        case 'choose':if(M.choose34) M.choose34(el);else choose(el);break;
        case 'return':save(W);break;
        case 'undo':save(previous,true);break;
        case 'check':check(el);break;
        case 'site':modal('Официальный сайт WinpkFilter','В приложении откроется сайт разработчика Windows Packet Filter (ntkernel.com). В макете переход и установка не выполняются.',button('cancel','Закрыть'),el);break;
        default:diagnostics(el);
      }
    },true);
    load('initial');
  }
  addEventListener('DOMContentLoaded',init);
  addEventListener('hashchange',()=>{if(demo)location.reload();else if(location.hash!=='#miga34-driver') init();});
})();
