// Temporary fixtures are scoped to the Servers screens of each platform.
(() => {
  const phone = !document.getElementById('appMount');
  let s, notify, timer;
  const button = (id, text, kind = '') =>
    `<button type="button" data-device="${id}" class="${phone ? 'vps-btn' : 'w1412-btn'} ${kind}" ${s.busy || (s.pending && ['unlink','remove','delete1','delete2'].includes(id)) ? 'disabled' : ''}>${text}</button>`;
  const line = text => `<div class="d30-line">${text}</div>`;
  const actions = body => body ? `<div class="d30-actions">${body}</div>` : '';
  const hasVPN = () => s.rows.some(r => r.access);
  const ready = () => s.bound && (s.online || s.grant) && !s.error;
  const name = () => s.rows.find(r => r.id === s.target)?.name || 'Север';
  const state = () => phone ? Miga.app.state : MigaDesign.win1412.getState();
  const cards = () => phone ? state().cards : state().serversAdmin.records;
  const visible = () => (phone ? state().settings.profiles : state().tunnel.profiles).filter(p => !p.hiddenFromRoutes);
  const esc = value => String(value).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;');
  let previous;
  function draw(admin = true) {
    if (phone) {
      Object.assign(Miga.app.ui,{page:admin ? 'vps' : 'servers',sshVpsId:admin && s.bound ? s.record.id : null,
        adminScreen:false,siteOpen:false,serviceDetails:false,modal:null});
      Miga.render();
    } else {
      const app = MigaDesign.win1412;
      state().serversTab = admin ? 'admin' : 'vpn';
      state().adminView = admin && s.bound ? 'card' : 'list';
      state().serversAdmin.selectedId = s.bound ? s.record.id : null;
      state().serversAdmin.modal = null;
      app.navigate('servers');
    }
    if (s.extras) document.querySelector('details.d30')?.scrollIntoView({block:'nearest'});
    notify();
  }
  function fixture() {
    if (phone) {
      const A = Miga.app;
      previous ??= {state:A.state,ui:A.ui,persist:A.persist};
      A.persist = () => {};
      A.state = Miga.model.makeBase();
      A.state.theme = {...previous.state.theme};
      A.initAccessState();
      A.ui = A.freshUi({});
    } else MigaDesign.win1412.loadScenario('admin-card-dark');
    const model = state(), record = cards()[0];
    s.record = record;
    const rows = visible();
    s.template = structuredClone(rows[0]);
    const other = structuredClone(rows[1]);
    other.name = 'Запад';
    if (phone) {
      const grant = model.settings.profiles.find(p => record.grantIds.includes(p.id));
      model.cards = [record];
      record.name = 'Север';
      record.profileIds = record.grantIds = s.grant ? [grant.id] : [];
      if (!s.ssh) record.ssh = [];
      record.route = s.ssh ? 'ssh' : 'miga';
      model.settings.profiles = s.grant ? [grant] : [];
      model.status = s.running ? Miga.model.activeStatus('REPLIED') : Miga.model.idleStatus();
    } else {
      model.serversAdmin.records = [record];
      record.service.version = '1.4.4';
      record.statusUnavailable = s.fault === 'key' || (s.fault === 'offline' && 'once');
      record.sessions = record.sessions.slice(0,2);
      Object.assign(record,{hasSsh:s.ssh,sshConnected:s.ssh,siteAvailable:true,kind:s.ssh?'ssh':'vpn',
        profileInternalId:null,displayName:'Север',sshOwners:undefined,sshUser:s.ssh?'root':''});
      MigaDesign.win1412adminowners.attach(record);
      model.tunnel.profiles = [];
      Object.assign(model.tunnel,{localState:'Stopped',sessionState:null,runningRoutingMode:null});
      if (s.running) Object.assign(model.tunnel,{localState:'Running',serviceStatus:'Работает',
        windowsServiceText:'Служба MigaClient работает',runningRoutingMode:model.tunnel.routingMode,sessionState:'ready'});
      if (s.grant) {
        const hidden = {...s.template,hiddenFromRoutes:true,localAdminOnly:true,hasAdministrativeAccess:true,enabled:false};
        model.serversAdmin.hiddenProfiles = [hidden];
        record.profileInternalId = hidden.id;
      }
    }
    if (s.fault === 'offline') {
      if (phone) {
        record.ssh.forEach(e=>e.connected=false);
        record.route = null;
      } else {
        record.sshOwners.forEach(e=>e.connected=false);
        record.sshConnected = false;
      }
    }
    if (s.other) (phone ? model.settings : model.tunnel).profiles.push(other);
    for (const row of s.rows) write(row);
    if (phone) model.savedSettings = structuredClone(model.settings), model.appliedSettings = structuredClone(model.settings);
    else model.tunnel.persistedProfiles = structuredClone(model.tunnel.profiles), model.tunnel.appliedProfiles = structuredClone(model.tunnel.profiles);
  }
  function write(row) {
    const model = state(), record = s.record;
    const current = phone ? model.settings : model.tunnel;
    const id = row.key || (phone ? Miga.model.P.fin : 'device-north') + (row.id===2 ? '-reserve' : '');
    const source = phone && s.grant ? current.profiles.find(p=>record.grantIds.includes(p.id)) : s.template;
    const data = {...structuredClone(s.template),id,name:row.name,requiresInvitation:!row.access,enabled:s.running,hiddenFromRoutes:false,
      deviceSlot:row.id,shared:row.shared,manualRuleCount:0,manualRules:[],connectionStatus:row.access?'Подключение не проверено':'Нет доступа'};
    if (phone) {
      data.secretRef = row.access ? source?.secretRef : null;
      if (!record.profileIds.includes(id)) record.profileIds = [...record.profileIds,id];
    } else {
      data.serverIp = record.host;
      data.profileId = row.access ? s.template.profileId : '';
      data.storedCredentialId = row.shared ? s.template.storedCredentialId : 'demo-device-' + s.issued;
    }
    for (const profiles of [current.profiles,phone ? model.savedSettings.profiles : current.persistedProfiles]) {
      if (!profiles) continue;
      const index = profiles.findIndex(p=>p.id===id);
      if (index>=0) profiles[index] = {...data,name:profiles[index].name,manualRules:profiles[index].manualRules};
      else profiles.push(structuredClone(data));
    }
  }
  function sync() {
    const r = s.record;
    s.bound = cards().includes(r);
    s.running = phone ? Miga.app.vpnRunning() : state().tunnel.localState === 'Running';
    s.online = phone ? r.ssh.some(e=>e.connected) : r.sshConnected;
    s.ssh = phone ? !!r.ssh.length : !!r.hasSsh;
    s.grant = phone ? !!r.grantIds.length : !!r.profileInternalId;
    s.rows = visible().filter(p=>p.deviceSlot).map(p=>({id:p.deviceSlot,key:p.id,name:p.name,access:!p.requiresInvitation,shared:p.shared}));
  }
  function start(access, profiles, fault, update) {
    clearTimeout(timer);
    notify = update;
    const ssh = access !== 'grant', grant = access !== 'ssh';
    const rows = [];
    if (['present','active'].includes(profiles)) rows.push({ id: 1, name: 'Север', access: true, shared: grant });
    if (['multiple','missing'].includes(profiles)) rows.push({ id: 1, name: 'Работа', access: false });
    if (profiles === 'multiple') rows.push({ id: 2, name: 'Резерв', access: false });
    s = { admin: true, ssh, grant, online: ssh, bound: true, rows, other: profiles === 'other', fault, issued: 0,
      running: profiles === 'active', card: true, extras: false, message: '', error: '', busy: false };
    if (fault === 'offline') s.error = 'Сервер не отвечает. Проверьте соединение.';
    if (fault === 'key') s.error = 'Изменился ключ сервера. Сверьте его с владельцем до подключения.';
    fixture();
    draw(true);
  }
  function forCard(record) {
    if (!phone && s && record === s.record && s.fault === 'offline' && !record.statusUnavailable) s.error = '';
    if (!s || record !== s.record) return;
    sync();
    const message = s.busy ? 'Сохраняем доступ…' : s.error || s.message;
    let commands = '';
    if (s.pending && ready()) commands += button('resume','Продолжить добавление');
    else if (ready() && !hasVPN()) commands += button('add','Подключить это устройство');
    if (s.ssh && s.grant) commands += button('unlink','Удалить приглашение','d30-danger');
    if (s.error) commands += button('retry','Повторить проверку');
    const feedback = (message ? '<div role="status">' + line(esc(message)) + '</div>' : '') +
      (s.pending ? line('Чтобы удалить приглашение, сначала завершите добавление доступа.') : '');
    return {commands,feedback,open:s.extras?'open':''};
  }
  document.addEventListener('toggle',e=>{
    if (s && e.target.matches('details.d30') && e.target.isConnected) s.extras=e.target.open;
  },true);
  function ask(title, body, buttons) {
    const dialog = document.createElement('dialog');
    dialog.className = 'd30 d30-dialog';
    dialog.setAttribute('aria-label', title);
    dialog.innerHTML = '<strong>' + title + '</strong>' + line(body) + actions(button('cancel','Отмена') + buttons);
    document.querySelector('details.d30').append(dialog);
    dialog.addEventListener('close', () => dialog.remove());
    dialog.showModal();
    if (dialog.querySelector('mirror-picker')) {
      const frame = document.querySelector(phone ? '#phone-frame' : '[data-testid=app-frame]');
      const position = () => {
        const rect = frame.getBoundingClientRect();
        Object.assign(dialog.style,{margin:'0',inset:'auto',maxWidth:(rect.width-32)+'px',
          left:rect.left+rect.width/2+'px',top:rect.top+rect.height/2+'px',transform:'translate(-50%,-50%)'});
      };
      position();
      window.addEventListener('resize',position);
      window.addEventListener('scroll',position,true);
      dialog.addEventListener('close',()=>{
        window.removeEventListener('resize',position);
        window.removeEventListener('scroll',position,true);
      });
    }
  }
  function confirm(id) {
    s.target = id;
    ask('Добавить «Север» в «Мои серверы»?',
      (id ? 'Сохраним имя «' + esc(name()) + '» и правила. ' : '') +
      (s.grant ? 'Используем сохранённое приглашение. Права, срок и лимит останутся прежними.' :
        'Создадим обычное приглашение на 5 одновременных подключений без прав администратора.') +
      ' VPN не запустится автоматически.<mirror-picker mode="device" target="' + esc(s.record.id) + '"></mirror-picker>',button('save','Добавить','d30-primary'));
  }
  function save() {
    if (!ready() || hasVPN() || s.busy) return;
    s.busy = true;
    if (!s.pending && !s.grant) s.issued++;
    s.pending = true;
    draw();
    timer = setTimeout(() => {
      s.busy = false;
      if (['lost','write'].includes(s.fault)) {
        s.message = (s.fault === 'lost' ? 'Связь прервалась.' : 'Не удалось сохранить доступ.') +
          ' Продолжите добавление без повторной выдачи приглашения.';
        s.fault = 'ok';
      } else {
        let row = s.rows.find(r => r.id === s.target);
        if (!row) s.rows.push(row = {id:1, name:'Север'});
        Object.assign(row,{access:true,shared:s.grant});
        write(row);
        s.pending = false;
        s.message = 'Доступ к «' + row.name + '» сохранён. VPN отключён.';
      }
      notify();
      if (document.querySelector('.d30')) draw();
    },900);
  }
  document.addEventListener('click', e => {
    const b = e.target.closest('[data-device]');
    if (!s || !b || s.busy) return;
    e.stopImmediatePropagation();
    const action = b.dataset.device;
    s.extras = document.querySelector('details.d30')?.open ?? s.extras;
    b.closest('dialog')?.close();
    switch (action) {
      case 'cancel': return;
      case 'retry':
        if (s.fault === 'key') { s.message = 'Ключ не подтверждён. Доступ не добавлен.'; return draw(); }
        if (s.fault === 'offline' && s.ssh) {
          if (phone) {
            s.record.ssh[0].connected=true;
            s.record.route='ssh';
          } else {
            s.record.sshOwners[0].connected=true;
            s.record.sshConnected=true;
          }
        }
        s.error = ''; s.record.statusUnavailable = false; break;
      case 'add':
        if (s.rows.length > 1) return ask('Куда добавить доступ?', 'У «Севера» несколько записей. Сохраним имя и правила выбранной записи.',
          s.rows.map(r => button('pick'+r.id,esc(r.name))).join(''));
        return confirm(s.rows[0]?.id);
      case 'pick1': case 'pick2': return confirm(+action.at(-1));
      case 'resume': case 'save': return save();
      case 'unlink': return ask('Удалить приглашение из администрирования?',
        'Для «Севера» останется SSH. Приглашение на сервере, «Мои серверы» и работающий VPN не изменятся.',
        button('detach','Удалить приглашение','d30-danger'));
      case 'detach':
        if (s.fault === 'write') {
          s.fault = 'ok'; s.message = 'Не удалось сохранить изменения. Приглашение осталось в администрировании.'; return draw();
        }
        if (phone) {
          s.record.grantIds = [];
          if (!s.online) {s.record.connected=false;s.record.route=null;}
        } else {
          s.record.profileInternalId = null;
          s.record.directProfiles = [];
          s.record.kind = 'ssh';
        }
        s.grant = false; s.message = 'Приглашение удалено только из администрирования.'; return draw();
    }
    s.message = '';
    draw();
  },true);
  window.device30 = {
    start, forCard,
    offline(record) { return s?.record === record && s.fault === 'offline' && !!s.error; },
    get active() { return !!s; },
    stats: () => [s.ssh ? 'SSH сохранён' : 'Без SSH', s.grant ? 'Есть приглашение администратора' : 'Без приглашения администратора',
      'Выдано обычных приглашений за сценарий — ' + s.issued, hasVPN() ? (s.rows.some(r=>r.shared) ? 'VPN по прежнему приглашению' : 'VPN-доступ сохранён') : 'Нет VPN-доступа к Северу',
      s.running ? 'VPN работает' : 'VPN отключён'].join(' · '),
    restart() {
      clearTimeout(timer);
      s.busy = false;
      sync();
      s.message = s.pending ? 'Добавление прервано. Продолжите в дополнительных действиях.' : '';
      draw(true);
    },
    stop() {
      clearTimeout(timer);
      s = null;
      if (phone) {Object.assign(Miga.app,previous); previous=null; Miga.render();}
      else MigaDesign.win1412.reset();
      notify();
    }
  };
})();

