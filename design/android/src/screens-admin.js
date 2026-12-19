/* VPS directory, administration by SSH/MIGA, VPN service controls, site mirror. */
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, model = M.model, esc = model.esc;
  const S = M.screens = M.screens || {}, ACT = M.actions = M.actions || {}, MR = M.modalRenderers = M.modalRenderers || {};

  function accessFor(card) {
    if (card.hostChanged) return { route: null, description: 'Ключ SSH изменился. Автоматический вход заблокирован до сверки отпечатка.', reason: 'Ключ SSH изменился. Автоматический вход заблокирован до сверки отпечатка.', caps: {} };
    if (card.legacy && card.route === 'ssh' && card.ssh.some((e) => e.connected && e.verified)) return { route: null, legacy: true, channel: 'SSH', role: 'Не подтверждена', description: 'SSH · Установленная служба не поддерживает управление сервером.', reason: 'Установленная служба не поддерживает управление сервером.', caps: {} };
    if (card.route === 'ssh' && card.ssh.some((e) => e.connected && e.verified)) return { route: 'ssh', description: 'SSH · Администратор по SSH', channel: 'SSH', role: 'Администратор по SSH', reason: '', caps: card.capabilities || {} };
    if (card.route === 'miga' && card.connected) return { route: 'miga', description: 'MIGA · Администратор', channel: 'MIGA', role: 'Администратор', reason: '', caps: card.capabilities || {} };
    return { route: null, description: 'Управление не подключено', reason: card.serviceStopped ? 'Служба MIGA остановлена' : card.grantIds.length ? 'VPN-сеанс этого сервера ещё не готов' : 'Для управления войдите по SSH или импортируйте приглашение администратора.', caps: {} };
  }
  const KIT_VERSION = '1.4.4';
  function serviceParts(v) { const m = String(v || '').match(/(\d+)\.(\d+)\.(\d+)/); return m ? [Number(m[1]), Number(m[2]), Number(m[3])] : null; }
  function newerService(from, to) { const a = serviceParts(from), b = serviceParts(to); if (!a || !b) return false; for (let i = 0; i < 3; i++) { if (a[i] !== b[i]) return b[i] > a[i]; } return false; }
  function legacyUpdateAvailable(card, access) { const a = access || accessFor(card); return !!(a.legacy && card.serviceActive === true && card.supportsBundle !== false && card.ssh.some((e) => e.connected) && newerService(card.serviceVersion, KIT_VERSION)); }
  function cardStatusDesc(card) {
    const ssh = card.ssh.find((e) => e.connected);
    if (ssh && card.serviceActive === false) return 'Служба остановлена';
    if (ssh) return 'SSH владельца';
    if (card.route === 'miga') return 'Администратор';
    if (card.ssh.length && card.ssh[0].verified) return 'SSH владельца';
    if (card.grantIds.length) return 'Администратор';
    return 'Нет подключения';
  }
  function adminState(cardId) { return A.ensureAdmin(cardId); }
  function cardProfiles(card) { return A.state.settings.profiles.filter((p) => card.profileIds.includes(p.id)); }
  function selectedCard() { return A.resolveCard(A.ui.sshVpsId); }

  // --------------------------- VPS DIRECTORY UI ---------------------------
  S.vpsPage = function () {
    const card = selectedCard();
    if (!A.ui.sshVpsId) return renderVpsList();
    if (!card) return renderVpsList();
    if (A.ui.adminScreen) return renderServerAdmin(card);
    if (A.ui.siteOpen) return renderSite(card);
    if (A.ui.serviceDetails) return renderServiceDetails(card);
    return renderVpsDetail(card);
  };
  function renderVpsList() {
    let cards = A.state.cards.filter((c) => !c.removed);
    const rows = cards.map((card, i) => { const desc = cardStatusDesc(card); const expanded = A.ui.vpsMenu === card.id; let h = '<div class="stack">' + (i ? C.divider : '') + '<div class="server-row"><button type="button" class="server-main" data-act="openVpsCard" data-id="' + esc(card.id) + '"><span class="server-avatar">' + esc((card.name[0] || '?').toUpperCase()) + '</span><span class="grow"><span class="server-name" style="display:block">' + esc(card.name) + '</span><span class="server-sub" style="display:block">' + esc(card.address + ' · ' + desc) + '</span></span></button><button type="button" class="server-menu-btn" data-act="vpsMenu" data-id="' + esc(card.id) + '" aria-label="Действия · ' + esc(card.name) + '">…</button></div>'; if (expanded) h += '<div class="vps-menu"><button type="button" class="vps-menu-action" data-act="openVpsCard" data-id="' + esc(card.id) + '">Открыть управление</button><button type="button" class="vps-menu-action" data-act="vpsRenameOpen" data-id="' + esc(card.id) + '">Переименовать</button><button type="button" class="vps-menu-action destructive" data-act="vpsRemoveOpen" data-id="' + esc(card.id) + '">Удалить из администрирования</button><button type="button" class="vps-menu-action" data-act="vpsMenu" data-id="' + esc(card.id) + '">Отмена</button></div>'; h += '</div>'; return h; }).join('');
    let h = C.serverHeader({ backAct: 'goServersFromVps' }) + S.updateNotice() + C.vpsTabs(true);
    h += '<div class="scroll"><div class="admin-page" style="padding-top:12px;padding-bottom:14px;gap:12px"><div class="list-panel"><div class="row wrap gap6"><button type="button" class="list-btn" data-act="vpsAddOwnerOpen">Добавить сервер</button><button type="button" class="list-btn primary" data-act="openAdminInvitation" ' + (A.ui.applying ? 'disabled' : '') + '>Импорт приглашения</button></div>' + (cards.length ? rows : '<div class="vps-hint" style="padding-top:4px">Нет сохранённых серверов</div>') + '</div></div></div>';
    return h;
  }
  function renderVpsDetail(card) {
    const device = global.device30?.forCard(card);
    const access = accessFor(card), profiles = cardProfiles(card), shown = profiles.filter((p) => !p.hiddenFromRoutes), hidden = profiles.filter((p) => p.hiddenFromRoutes), canRestore = !!card.identity && hidden.length > 0;
    const canManage = access.route != null, sshConnected = card.ssh.some((e) => e.connected);
    const vpn = adminState(card.id).vpn || A.state.admins[card.id]?.vpn;
    const pending = A.state.lifecycle[card.id];
    const stopped = !canManage && (card.serviceStopped || (sshConnected && !card.serviceActive));
    const status = window.device30?.offline(card) ? C.vpsHint('Сервер не отвечает. Проверьте соединение.') : canManage && vpn ? C.vpsHint('VPN ' + (vpn.paused ? 'приостановлен' : 'работает') +
      ' · MIGA ' + esc(card.serviceVersion || vpn.version) + ' · сеансов ' + vpn.sessions) : '';
    let h = C.vpsHeader('Управление VPS', { backAct: 'vpsBack' });
    if (A.ui.vpsConnecting) h += '<div class="loading-block"><span class="spinner lg"></span><div class="fs14">Подключение…</div></div>';
    else {
      h += '<div class="scroll"><div class="admin-page vps-directory">';
      h += C.vpsPanel('<div class="row gap8"><div class="vps-title grow">' + esc(card.name) + '</div><div class="vps-hint">' + esc(card.address) + '</div></div><div class="vps-hint">' + (sshConnected ? 'SSH · Ключ проверен' + (card.serviceVersion ? ' · ' + esc(card.serviceVersion) : '') : access.route === 'miga' ? 'MIGA · администратор' : 'Управление не подключено') + '</div>' + (access.route ? status : access.legacy && sshConnected ? '<div class="vps-hint">' + esc(legacyUpdateAvailable(card, access) ? access.reason + ' Доступно обновление до ' + KIT_VERSION + '.' : access.reason) + '</div>' : '<div class="vps-hint">' + esc(access.reason) + '</div>') + '<div class="flow">' +
        (!card.hostChanged && !sshConnected && card.grantIds.length ? (card.route === 'miga' ? C.vpsButton('Отключить MIGA', 'vpsDisconnectMiga', {}, { disabled: A.ui.vpsConnecting }) : C.vpsButton('Подключиться по MIGA', 'vpsConnectMiga', {}, { disabled: A.ui.vpsConnecting })) : '') +
        (access.route ? C.vpsButton('Проверить состояние', 'vpsCheckState', {}, { disabled: A.ui.vpsConnecting }) : '') +
        C.vpsButton('<span class="danger">Удалить из администрирования</span>', 'vpsRemoveOpen', { id: card.id }, { disabled: A.ui.vpsConnecting || A.ui.applying }) + '</div><mirror-picker mode="admin" target="' + esc(card.id) + '"></mirror-picker>');
      let links = '';
      if (canManage) links += C.vpsItem('Управление сервером', 'Приглашения, Сеансы, Проверка, Настройки' +
        (access.caps.ports ? ', Порты' : ''), '☷', { act:'openServerAdmin', data:{id:card.id} });
      if (!canManage && card.ssh.length && !pending) {
        if (card.hostChanged) links += C.vpsButton('Изменить реквизиты SSH','vpsCredentialsOpen',{id:card.id});
        else if (stopped && card.identity) links += C.vpsButton('Запустить службу','vpsServiceOpen',{action:'start'},{primary:true});
        else if (legacyUpdateAvailable(card,access)) links += C.vpsButton('Обновить службу','vpsServiceOpen',{action:'update'},{primary:true});
        else links += C.vpsButton('Повторить','vpsCheckState',{},{primary:true});
      }
      if (pending) links += C.vpsHint('Действие ещё не подтверждено. Откройте «Управление VPN» → «Получить результат».');
      if (canManage || sshConnected || pending)
        links += C.vpsItem('Управление VPN','Состояние, запуск и обслуживание','↻',{act:'openServiceDetails',green:true});
      if (card.identity && !stopped && ((sshConnected && !pending && !card.hostChanged) || (canManage && access.caps.siteTransfer)))
        links += C.vpsItem('Сайт загрузок','HTTPS и публикации','↗',{act:'openSite'});
      else if (canManage)
        links += C.vpsItem('Сайт загрузок',access.caps.siteStatus ? 'Состояние сайта' : 'Для управления сайтом подключитесь по SSH',
          '↗',{act:'inspectSite',disabled:!access.caps.siteStatus});
      if (!canManage && !sshConnected) links += '<div class="vps-title">Доступ к управлению</div>' +
        (card.grantIds.length ? C.vpsHint('Подключитесь по MIGA выше.') : C.vpsButton('Импорт приглашения','openAdminInvitation',{},{primary:true,full:true,disabled:A.ui.applying}));
      h += C.vpsPanel(links);
      const legacyAd = access.legacy && A.ui.admin ? A.ui.admin[card.id] : null;
      if (legacyAd && legacyAd.details) h += '<div class="vps-hint">' + esc(legacyAd.details) + '</div>';
      // SSH owner card
      const endpoint = card.ssh.find((e) => e.connected) || card.ssh[0];
      if (endpoint) {
        let sshPanel = '<div class="vps-title">SSH владельца</div><div class="vps-hint">' + esc(endpoint.user + '@' + endpoint.host + ':' + endpoint.port + ' · ' + (endpoint.connected ? 'ключ проверен' : 'нет сеанса')) + '</div>';
        if (card.ssh.length > 1) card.ssh.forEach((ep) => { sshPanel += C.variantRow({ label: ep.name, detail: ep.user + '@' + ep.host + ':' + ep.port, disabled: ep === endpoint || A.ui.vpsConnecting, act: 'vpsPickEndpoint', data: { id: ep.id } }); });
        sshPanel += '<div class="flow">' + (endpoint.connected ? C.vpsButton('Отключить SSH', 'vpsDisconnectSsh') : C.vpsButton(endpoint.verified ? 'Подключиться по SSH' : 'Сверить отпечаток', 'vpsSshLoginOpen', { id: card.id })) + C.vpsButton('Реквизиты SSH', 'vpsCredentialsOpen', { id: card.id }, { disabled: A.ui.vpsConnecting }) + (card.ssh.length > 1 ? C.vpsButton('Добавить SSH-адрес','vpsAddSshEndpointOpen',{}, {disabled: A.ui.vpsConnecting}) : '') + '</div><div class="vps-hint">' + (endpoint.connected ? 'Доступны установка и аварийное восстановление.' : 'Для управления по приглашению вводить пароль SSH не нужно.') + '</div>';
        h += C.vpsPanel(sshPanel);
      } else {
        h += C.vpsPanel('<div class="vps-title">SSH владельца</div><div class="vps-hint">' + esc(card.address) + '</div><div class="flow">' + C.vpsButton('Подключиться по SSH', 'vpsSshLoginOpen', { id: card.id }) + C.vpsButton('Реквизиты SSH', 'vpsCredentialsOpen', { id: card.id }) + '</div><div class="vps-hint">Для управления по приглашению вводить пароль SSH не нужно.</div>');
      }
      // local actions
      let local = '<div class="vps-title">На этом устройстве</div><div class="flow">';
      if (!device && canRestore) local += C.vpsButton('Подключить это устройство', 'vpsRestoreConnect', {}, { disabled: A.ui.vpsConnecting });
      local += C.vpsButton('Импорт обновления портов', 'openFilePicker', { purpose: 'ports', fromCard: card.id });
      local += C.vpsButton('Переименовать', 'vpsRenameOpen', { id: card.id });
      card.grantIds.forEach((pid) => { const p = A.state.settings.profiles.find((x) => x.id === pid); if (p) local += C.vpsButton('Заменить приглашение администратора' + (card.grantIds.length === 1 ? '' : ' · ' + esc(p.name) + ' · ' + pid.slice(0, 8)), 'replaceAdminInvite', { id: pid }, { disabled: A.ui.applying }); });
      local += '</div>' + (card.grantIds.length ? '<div class="vps-hint">При замене приглашения администратора VPN и маршруты сохранятся.</div>' : '');
      if (device) {
        local = local.replace('<div class="vps-title">На этом устройстве</div><div class="flow">', '<div class="flow">' + device.commands);
        h += C.vpsPanel('<details class="d30" ' + device.open + '><summary class="vps-title">Дополнительные действия</summary>' + local + device.feedback + '</details>');
      } else h += C.vpsPanel(local);
      if ((sshConnected || (access.route === 'miga' && access.caps.removalPreview)) && card.identity && !pending && !card.hostChanged) {
        h += C.variantPanel(
          C.variantRow({label:'Удаление с VPS',detail:'Требуется подтверждение плана удаления'}) +
          C.variantRow({label:'Полностью удалить MIGA с VPS',destructive:true,act:'vpsFullRemoveOpen'}),'vps-removal');
      } else if (access.route === 'ssh' && !card.serviceVersion) {
        h += C.variantPanel(C.variantRow({ label: 'Установить MIGA', act: 'vpsInstallOpen', disabled: A.ui.vpsConnecting }));
      }
      h += '</div></div>';
    }
    return h;
  }

  // -------------------------- SERVICE DETAILS UI --------------------------
  function renderServiceDetails(card) {
    const ad = adminState(card.id), vpn = ad.vpn || (A.state.admins[card.id] && A.state.admins[card.id].vpn) || { paused: false, version: '1.4.1', sessions: 2 };
    const access = accessFor(card);
    let h = C.vpsHeader('Управление VPN', { backAct: 'closeServiceDetails', detail: card.name + ' · ' + (access.route === 'ssh' ? 'SSH · владелец' : access.description) });
    if (!access.route) return access.legacy && card.ssh.some((e) => e.connected) ? renderLegacyServiceDetails(card, access, ad) : h + '<div class="admin-page"><div class="vps-warning">' + esc(access.reason) + '</div></div>';
    h += '<div class="scroll"><div class="admin-page vpn-details"><div class="vps-panel"><div class="vps-title">' + esc('VPN ' + (vpn.paused ? 'приостановлен' : 'работает') + ' · MIGA ' + (card.serviceVersion || vpn.version || '1.4.1') + ' · сеансов ' + vpn.sessions) + '</div><div class="vps-hint">Встроенное управление доступно</div><div class="flow">' + (access.route === 'ssh' ? C.vpsButton(ad.restartPending ? 'Проверить результат перезапуска' : 'Перезапустить MIGA', ad.restartPending ? 'vpsCheckRestart' : 'vpsRestartConfirm') : '') + C.vpsButton(vpn.paused ? 'Возобновить VPN' : '<span class="danger">Остановить VPN</span>', 'vpsToggleVpnOpen', {}, { primary: !!vpn.paused }) + '</div>' + (ad.details ? '<div class="vps-hint pre">' + esc(ad.details) + '</div>' : '') + '</div>';
    const pend = A.state.lifecycle[card.id];
    if (pend) h += C.vpsPanel(C.variantRow({ label: 'Получить результат', detail: '№ ' + pend.id + ' · повтор заблокирован до подтверждения', act: 'vpsRecoverLifecycle' }) + '<div class="vps-hint">Исход не подтверждён. Проверьте журнал VPS и получите результат — повтор действия пока заблокирован.</div>');
    if (pend) h += '<div class="vps-warning">Действие ещё не подтверждено: ' + esc(lifecycleStateLabel(pend.state)) + '</div>';
    if (access.route === 'ssh') {
      const lock = !!pend || !card.identity || !!card.hostChanged;
      const service = !card.serviceActive ? C.vpsButton('Запустить службу','vpsServiceOpen',{action:'start'},{primary:true,disabled:lock}) :
        '<div class="flow">' + C.vpsButton('Обновить MIGA','vpsServiceOpen',{action:'update'},{disabled:lock || !card.hasKit}) +
        C.vpsButton('Переустановить с сохранением данных','vpsServiceOpen',{action:'reinstall'},{disabled:lock || !card.hasKit}) +
        '</div>' + C.vpsHint('Выходной интерфейс · ' + esc(card.outgoing || 'eth0')) +
        C.vpsButton('<span class="danger">Остановить службу</span>','vpsServiceOpen',{action:'stop'},{full:true,disabled:lock});
      h += C.vpsPanel(C.vpsTitle('Обслуживание') + C.vpsHint('Ключи, настройки и доступы сохранятся. При аварии или после полного удаления нужен SSH владельца.') + service) + '</div></div>';
    } else h += '<div class="vps-panel"><div class="vps-title">Обслуживание</div><div class="vps-hint">Ключи, настройки и доступы сохранятся. При аварии или после полного удаления нужен SSH владельца.</div>' + C.vpsButton('Обновить MIGA', 'vpsUpdateOpen', { label: 'Обновить MIGA' }, { disabled: !access.caps.vpnUpdate || !!pend }) + C.vpsButton('Переустановить с сохранением данных', 'vpsUpdateOpen', { label: 'Переустановить с сохранением данных' }, { disabled: !access.caps.vpnUpdate || !!pend }) + (ad.vpnUpdateNote ? '<div class="vps-hint">' + esc(ad.vpnUpdateNote) + '</div>' : '') + '</div></div></div>';
    return h;
  }

  function renderLegacyServiceDetails(card, access, ad) {
    const pending = A.state.lifecycle[card.id];
    const status = legacyUpdateAvailable(card, access) ? access.reason + ' Доступно обновление до ' + KIT_VERSION + '.' : (card.serviceActive === false ? 'Служба остановлена' : access.reason);
    let h = C.vpsHeader('Управление VPN', { backAct: 'closeServiceDetails', detail: card.name + ' · SSH · владелец' });
    h += '<div class="scroll"><div class="admin-page" style="padding:0 12px 14px;gap:12px">';
    h += C.vpsPanel('<div class="vps-title">' + esc(status) + '</div>' + (card.serviceActive && !pending ? '<div class="flow">' + C.vpsButton('Перезапустить MIGA', 'vpsServiceOpen', { action: 'restart' }) + '</div>' : '') + '<div class="vps-hint">SSH владельца · версия ' + esc(card.serviceVersion || '—') + '</div>' + (ad.details ? '<div class="vps-hint pre">' + esc(ad.details) + '</div>' : ''));
    if (pending) h += C.vpsPanel(C.variantRow({ label: 'Получить результат', detail: '№ ' + pending.id + ' · повтор заблокирован до подтверждения', act: 'vpsRecoverLifecycle' }) + '<div class="vps-hint">Исход не подтверждён. Проверьте журнал VPS и получите результат — повтор действия пока заблокирован.</div>');
    if (pending) h += '<div class="vps-warning">Действие ещё не подтверждено: ' + esc(lifecycleStateLabel(pending.state)) + '</div>';
    h += '<div class="vps-panel"><div class="vps-title">Обслуживание</div><div class="vps-hint">Ключи, настройки и доступы сохранятся. При аварии или после полного удаления нужен SSH владельца.</div>';
    if (card.serviceActive) h += '<div class="flow">' + C.vpsButton('Обновить MIGA', 'vpsServiceOpen', { action: 'update' }, { disabled: !!pending }) + C.vpsButton('Переустановить с сохранением данных', 'vpsServiceOpen', { action: 'reinstall' }, { disabled: !!pending }) + C.vpsButton('<span class="danger">Остановить службу</span>', 'vpsServiceOpen', { action: 'stop' }, { disabled: !!pending }) + '</div>';
    else h += '<div class="flow">' + C.vpsButton('Запустить службу', 'vpsServiceOpen', { action: 'start' }, { primary: true, disabled: !!pending }) + '</div>';
    h += '<div class="vps-hint">Выходной интерфейс · Автоматически</div></div>';
    if (!pending) h += C.vpsPanel(C.variantRow({ label: 'Полностью удалить MIGA с VPS', detail: 'Требуется подтверждение плана удаления', destructive: true, act: 'vpsFullRemoveOpen' }));
    h += '</div></div>';
    return h;
  }

  // ----------------------- SERVER ADMINISTRATION UI -----------------------
  function adminAccessText(card) { const a = accessFor(card); return a.route === 'ssh' ? 'SSH · владелец' : a.route === 'miga' ? 'MIGA · Администратор' : 'Управление не подключено'; }
  function renderServerAdmin(card) {
    const ad = adminState(card.id), access = accessFor(card), data = A.state.admins[card.id] || model.freshAdmins(card.id);
    ad.busy = !!ad.busy; const busy = ad.busy;
    if (!ad.initialized) { ad.initialized = true; if (ad.settingsDraft == null) ad.settingsDraft = model.clone(data.settings); if (ad.portsDraft == null) ad.portsDraft = { first: String(data.control_ports.control_ports[0]), last: String(data.control_ports.control_ports[1]), checked: false, details: '' }; }
    if (ad.settingsDraft == null) ad.settingsDraft = model.clone(data.settings);
    const tabs = ['Приглашения', 'Сеансы', 'Проверка', 'Настройки', ...(access.caps.ports ? ['Порты'] : [])];
    const tab = Math.min(ad.tab || 0, tabs.length - 1);
    if (ad.invitationEditor) return renderAdminInvitationEditor(card, ad, data, access, busy);
    let h = C.vpsHeader('Управление сервером', { backAct: 'closeServerAdmin', detail: card.name + ' · ' + adminAccessText(card) });
    h += '<div class="scroll"><div class="admin-page' + (tab === 1 ? ' session-details' : '') + '" style="padding:10px 12px 16px;gap:10px">';
    // dropdown tab switcher
    h += '<div class="relative"><button type="button" class="selectbox" data-act="adminTabMenu" data-id="' + esc(card.id) + '" ' + (busy ? 'disabled' : '') + '><span class="grow fs15 medium">' + tabs[tab] + '</span><span class="chev"></span></button>' + (ad.tabMenu ? '<div class="menu-pop" style="left:0;right:0;top:52px;min-width:0">' + tabs.map((t, i) => '<button type="button" class="menu-item ' + (i === tab ? 'selected' : '') + '" data-act="adminTab" data-card="' + esc(card.id) + '" data-index="' + i + '">' + (i === tab ? '✓ ' : '') + esc(t) + '</button>').join('') + '</div>' : '') + '</div>';
    if (busy) h += '<div class="progress indeterminate"><i></i></div>';
    if (ad.error) h += '<div class="error-text fs14">' + esc(ad.error) + '</div>';
    if (!access.route) { h += C.vpsWarning('Нет подключения к серверу'); h += C.vpsButton('Назад', 'closeServerAdmin'); return h + '</div></div>'; }
    if (tab === 0) {
      h += '<div class="row wrap gap8"><button type="button" class="vps-btn primary grow" data-act="adminNewInvite" ' + (busy ? 'disabled' : '') + '>Новое приглашение</button><button type="button" class="vps-btn grow" data-act="adminRefreshClients" ' + (busy ? 'disabled' : '') + '>Обновить приглашения</button></div>';
      if (!data.clients.length) h += '<div class="vps-hint">Пока нет приглашений</div>';
      data.clients.forEach((row, i) => { const role = row.role === 'admin' ? 'Администратор' : 'VPN', limit = String(row.limit) === '0' ? 'общий' : String(row.limit); const enabled = !busy && row.id !== accessClientId(card); let rowHtml = '<button type="button" class="row gap8" style="width:100%;min-height:74px;border:0;background:transparent;text-align:left;padding:10px 2px;color:inherit" data-act="adminEditInvite" data-card="' + esc(card.id) + '" data-id="' + esc(row.id) + '" ' + (!enabled ? 'disabled' : '') + '><span class="vps-item-icon ' + (i % 2 === 0 ? 'green' : '') + '" style="border-radius:12px;width:38px;height:38px">' + esc((row.name || '?')[0].toUpperCase()) + '</span><span class="grow stack gap4"><span class="fs15 medium" style="display:block">' + esc(row.name) + '</span><span class="row gap4"><span class="fs12 muted" style="background:var(--surface-container);border-radius:6px;padding:2px 6px">' + role + '</span><span class="fs13 muted" style="overflow-wrap:anywhere"> · ' + esc(row.id) + '</span></span>' + (row.one_time ? '<span class="fs13 muted">Ожидает активации</span>' : '') + (row.expires_at ? '<span class="fs13 muted">До ' + esc(new Date(row.expires_at * 1000).toISOString().slice(0, 16).replace('T', ' ')) + '</span>' : '') + '</span><span class="fs13 muted" style="max-width:104px;text-align:right">Сеансов ' + (row.sessions || 0) + ' / ' + limit + '</span>' + (enabled ? '<span class="muted fs20">›</span>' : '') + '</button>'; h += rowHtml + C.divider; });
    } else if (tab === 1) {
      h += C.vpsTitle('Сеансы · ' + data.sessions.length) + (access.sessionId ? '<div class="vps-hint">Ваш сеанс · ' + esc(access.sessionId) + '</div>' : '') + C.vpsButton('Обновить сеансы', 'adminRefreshSessions', { cardId: card.id }, { disabled: busy });
      if (!data.sessions.length) h += '<div class="fs14">Открытых сеансов нет.</div>';
      if (!data.sessions.length && !busy) h += '<div>Открытых сеансов нет.</div>';
      data.sessions.forEach((row) => { const client = data.clients.find((x) => x.id === row.client_id); const own = row.client_id === accessClientId(card); h += C.vpsPanel('<div class="bold fs14">' + esc(client ? client.name : row.client_id) + '</div>' + (own ? '<div class="vps-hint">Ваш сеанс</div>' : '') + '<div class="vps-hint">' + (row.state === 'active' ? 'Активен' : 'Ожидает подключения') + ' · client_id ' + esc(row.client_id) + ' · ' + esc(row.protocol) + '</div><div class="vps-hint">ID ' + esc(row.id) + '</div>' + (!own ? C.vpsButton('<span class="danger">Отключить</span>', 'adminAskDisconnectSession', { cardId: card.id, id: row.id }, { disabled: busy }) : '')); });
    } else if (tab === 2) {
      h += '<div class="vps-panel"><div class="vps-title">Состояние сервера</div>' + C.vpsButton('Состояние и версия', 'adminServerCheck', { cardId: card.id, check: 'status' }, { disabled: busy }) + C.vpsButton('Проверить сеть', 'adminServerCheck', { cardId: card.id, check: 'network' }, { disabled: busy }) + (ad.resultPanel === 0 && ad.details ? '<div class="vps-hint pre">' + esc(ad.details) + '</div>' : '') + '</div>';
      h += '<div class="vps-panel"><div class="vps-title">Время сервера</div>' + C.vpsButton('Проверить время', 'adminServerCheck', { cardId: card.id, check: 'time' }, { disabled: busy }) + C.vpsButton('Синхронизировать время', 'adminSyncTime', { cardId: card.id }, { disabled: busy }) + (ad.resultPanel === 1 && ad.details ? '<div class="vps-hint pre">' + esc(ad.details) + '</div>' : '') + '</div>';
      h += '<div class="vps-panel"><div class="vps-title">Диагностика UDP</div><div class="fs14">Проверка связи в обоих направлениях не меняет порты службы.</div>' + C.vpsButton('Проверить UDP', 'adminUdpCheck', { cardId: card.id, custom: '0' }, { disabled: busy }) + C.vpsInput('Порт или начало диапазона', ad.udpLow == null ? String((cardProfiles(card)[0] || {}).firstPort || '') : ad.udpLow, 'ui.admin.' + card.id + '.udpLow', { disabled: busy }) + '<div class="vps-hint">UDP · от 1024 до 65535</div>' + C.vpsInput('Конец диапазона', ad.udpHigh || '', 'ui.admin.' + card.id + '.udpHigh', { disabled: busy }) + '<div class="vps-hint">Для одного порта оставьте пустым</div><div class="fs14">' + (access.route === 'ssh' || access.caps.udpPort ? 'Проверка использует свободный порт на выбранной стороне.' : 'Диапазон задаёт порт телефона. Порт сервера выбирает MIGA.') + '</div>' + C.vpsButton('Проверить с телефона', 'adminUdpCheck', { cardId: card.id, custom: '1' }, { disabled: busy }) + C.vpsButton('Проверить с сервера', 'adminUdpCheck', { cardId: card.id, custom: '1', server: '1' }, { disabled: busy || !(access.route === 'ssh' || access.caps.udpPort) }) + (ad.resultPanel === 2 && ad.details ? '<div class="vps-hint pre">' + esc(ad.details) + '</div>' : '') + '</div>';
    } else if (tab === 3) {
      const orig = data.settings, sd = ad.settingsDraft || orig, dirty = sd.dns_server !== orig.dns_server || sd.log_level !== orig.log_level || String(sd.max_sessions) !== String(orig.max_sessions);
      h += '<div class="vps-panel"><div class="vps-title">Настройки службы</div>' + (dirty ? '<div class="fs14">Есть несохранённые изменения</div>' : '') + C.vpsInput('Сервер DNS (IPv4)', sd.dns_server, 'ui.admin.' + card.id + '.settingsDraft.dns_server', { disabled: busy }) + '<div class="vps-hint">Например, 1.1.1.1</div><button type="button" class="vps-btn" data-act="adminLogMenu" data-card="' + esc(card.id) + '" ' + (busy ? 'disabled' : '') + '>Журналирование: ' + esc(sd.log_level) + '</button>' + (ad.logMenu ? '<div class="vps-menu">' + ['none', 'error', 'warning', 'info', 'debug'].map((x) => '<button type="button" class="vps-menu-action" data-act="adminSetLog" data-card="' + esc(card.id) + '" data-level="' + x + '">' + x + '</button>').join('') + '</div>' : '') + C.vpsInput('Максимум сеансов', String(sd.max_sessions), 'ui.admin.' + card.id + '.settingsDraft.max_sessions', { disabled: busy }) + '<div class="vps-hint">От 1 до 512 · общий лимит сервера</div>' + C.vpsButton('Сохранить', 'adminSaveSettings', { cardId: card.id }, { primary: true, disabled: busy }) + C.vpsButton('Обновить настройки', 'adminReloadSettings', { cardId: card.id }, { disabled: busy }) + (ad.details ? '<div class="fs14">' + esc(ad.details) + '</div>' : '') + '</div><div class="vps-hint">Лимит отдельного приглашения задаётся в разделе «Приглашения».</div>';
    } else if (tab === 4) {
      const original = data.control_ports, pd = ad.portsDraft, rng = original.control_ports;
      h += '<div class="vps-panel"><div class="vps-title">Управляющие порты UDP</div><div class="vps-hint">Сейчас ' + rng[0] + '–' + rng[1] + ' · для сеансов используются свободные порты вне этого диапазона.</div>' + C.vpsInput('Первый порт', pd.first, 'ui.admin.' + card.id + '.portsDraft.first', { disabled: busy }) + '<div class="vps-hint">От 1024</div>' + C.vpsInput('Последний порт', pd.last, 'ui.admin.' + card.id + '.portsDraft.last', { disabled: busy }) + '<div class="vps-hint">До 65535 · минимум три порта</div>' + C.vpsButton('Проверить диапазон', 'adminCheckPorts', { cardId: card.id }, { primary: true, disabled: busy }) + C.vpsButton('Сменить диапазон', 'adminChangePorts', { cardId: card.id }, { disabled: busy || !pd.checked || !!original.pending_id }) + (original.pending_id ? C.vpsButton('Проверить исход', 'adminPortsOutcome', { cardId: card.id }, { disabled: busy }) : '') + (original.package_id ? C.vpsButton('Обновить профили', 'adminApplyPortPackage', { cardId: card.id }, { disabled: busy || !cardProfiles(card).length }) + C.vpsButton('Сохранить пакет', 'adminSavePortPackage', { cardId: card.id }, { disabled: busy }) : '') + (pd.details ? '<div class="fs14">' + esc(pd.details) + '</div>' : '') + C.vpsButton('Обновить диапазон', 'adminReloadPorts', { cardId: card.id }, { disabled: busy }) + '</div>' + C.vpsButton('Импорт обновления портов', 'openFilePicker', { purpose: 'ports', fromCard: card.id }, { disabled: busy });
    }
    h += '</div></div>';
    return h;
  }
  function accessClientId(card) { return card.id === 'card-fin' ? 'cl-own-7f91a20c' : 'cl-own-reserve'; }
  function renderAdminInvitationEditor(card, ad, data, access, busy) {
    const selected = data.clients.find((r) => r.id === ad.selectedId) || null, form = ad.form || (ad.form = { name: '', limit: '1', days: '7', admin: false });
    let h = C.vpsHeader(selected ? 'Параметры доступа' : 'Приглашение', { backAct: 'adminInviteBack' });
    h += '<div class="scroll"><div class="admin-page" style="padding:12px;gap:10px"><div class="vps-panel"><div class="vps-title">' + (selected ? 'Изменить приглашение' : 'Новое приглашение') + '</div>' + (selected ? '<div class="vps-hint">ID ' + esc(selected.id) + '</div>' : '') + C.vpsInput('Имя', form.name || '', 'ui.admin.' + card.id + '.form.name', { disabled: busy }) + '<div class="vps-hint">Устройство или получатель</div>' + C.vpsInput('Лимит сеансов', form.limit || '', 'ui.admin.' + card.id + '.form.limit', { disabled: busy }) + '<div class="vps-hint">0 — общий лимит сервера</div>' + (access.caps.expiry ? C.vpsInput(selected ? 'Новый срок в днях (пусто — без изменений)' : 'Срок в днях', form.days || '', 'ui.admin.' + card.id + '.form.days', { disabled: busy }) : '');
    if (ad.error) h += '<div class="error-text fs14">' + esc(ad.error) + '</div>';
    const pendingClaim = selected && selected.one_time, ordinary = selected && selected.role === 'user';
    if (ordinary) h += '<div class="fs14">Права этого VPN-приглашения не изменятся. Для управления выдайте отдельное приглашение на одно устройство.</div>' + C.vpsButton('Новое приглашение администратора', 'adminStartAdminInvite', { cardId: card.id }, { disabled: busy || !access.caps.adminClaim }) + (!access.caps.adminClaim ? '<div class="fs14">Обновите сервер MIGA для выдачи одноразовых приглашений.</div>' : '');
    else if (pendingClaim) h += '<div class="fs14">Приглашение ещё не активировано. Чтобы отменить выдачу, отзовите его. Для VPN выдайте новое.</div>';
    else h += '<button type="button" class="option-row" data-act="adminToggleInviteAdmin" data-card="' + esc(card.id) + '" ' + (busy ? 'disabled' : '') + '>' + C.checkboxHtml(!!form.admin, 'noop') + '<span>Администратор</span></button>';
    h += '<div class="fs12">' + (form.admin && !selected && access.caps.adminClaim ? 'Доступ к VPN и управлению MIGA для одного устройства.' : form.admin && !selected ? 'Сервер не поддерживает привязку к устройству. Обновите MIGA перед передачей доступа.' : form.admin ? 'Доступ к VPN и управлению установленной MIGA.' : 'Доступ только к VPN.') + '</div>' + C.vpsButton(selected ? 'Сохранить' : 'Выдать приглашение', 'adminSaveInvite', { cardId: card.id }, { primary: true, full: true, disabled: busy || (form.admin && !selected && !access.caps.adminClaim) }) + (selected && selected.id !== accessClientId(card) ? C.vpsButton('Новое приглашение', 'adminNewInvite', { cardId: card.id }, { disabled: busy }) + C.vpsButton('Отключить сеансы', 'adminInviteDisconnect', { cardId: card.id, id: selected.id }, { disabled: busy }) + C.vpsButton(pendingClaim ? 'Отозвать до активации' : 'Отозвать', 'adminInviteRevoke', { cardId: card.id, id: selected.id }, { disabled: busy }) : '') + '</div></div></div>';
    return h;
  }

  // ------------------------------ SITE UI --------------------------------
  function renderSite(card) {
    const site = card.site, st = A.ensureSite(card.id);
    if (st.page === 'settings') return renderSiteSettings(card, site, st);
    let h = C.vpsHeader('Сайт загрузок', { backAct: 'siteBack', detail: card.name + ' · ' + (card.route === 'ssh' ? 'SSH · владелец' : 'MIGA') });
    h += '<div class="scroll"><div class="admin-page" style="padding:12px;gap:12px">';
    if (!site.configured) {
      h += C.vpsPanel(C.vpsTitle('Сайт ещё не настроен') + C.vpsHint('Укажите адрес, чтобы настроить публикацию релизов.') + C.vpsButton('Настроить сайт', 'siteOpenSettings', {}, { primary: true, full: true }));
      return h + '</div></div>';
    }
    h += C.vpsPanel('<div class="row wrap gap8"><div class="row gap6"><span class="bold fs14" style="color:' + (site.enabled ? (A.isDark() ? '#70dfba' : '#007959') : 'var(--on-surface-variant)') + '">● Сайт ' + (site.enabled ? 'включён' : 'отключён') + '</span></div><span class="fs12" style="background:var(--surface-container);border-radius:6px;padding:5px">' + (site.lightSite ? 'Лёгкий' : 'Полный') + '</span></div><div class="vps-title">' + esc(site.links.siteUrl || site.origin) + '</div>' + (site.panel.https ? C.vpsHint(esc(site.panel.https.text)) : '') + '<div class="row gap8">' + C.vpsButton('Открыть сайт', 'siteOpenLink', {}, {}) + C.vpsButton('Копировать ссылку', 'siteCopyLink', {}, {}) + '</div>');
    const rel = site.published;
    h += C.vpsPanel('<div class="vps-title">Публикация' + (rel && rel.sequence > 0 ? ' №' + rel.sequence : '') + '</div>' + (!rel ? C.vpsHint('Релизы ещё не опубликованы.') : '<div class="stack gap4"><div class="row"><span class="grow">Windows · MSI</span><span class="bold">' + esc(rel.windows) + '</span></div><div class="divider"></div><div class="row"><span class="grow">Android · APK</span><span class="bold">' + esc(rel.android) + '</span></div></div>') + '<div class="vps-hint">' + (site.channel === site.publishedChannel || !rel ? 'Канал · ' + (site.channel === 'stable' ? 'Стабильный' : 'Тестовый (qa)') : 'Канал · ' + (site.channel === 'stable' ? 'Стабильный' : 'Тестовый (qa)')) + '</div>');
    // releases block
    let title = site.updateCheck.available ? 'Комплект ' + (rel ? rel.android : '') + ' проверен' : site.updateCheck.errorCode === 'github_unavailable' ? 'GitHub недоступен' : site.updateCheck.busy ? 'Проверка обновлений' : 'Проверьте обновления';
    let desc = site.updateCheck.available ? 'Доступен релиз ' + site.updateCheck.latest : site.updateCheck.errorCode === 'github_unavailable' ? 'Проверьте соединение и повторите проверку.' : 'Источник · GitHub, канал ' + (site.channel || 'qa').toUpperCase();
    h += C.vpsPanel(C.vpsTitle(title) + C.vpsHint(esc(desc)) + C.vpsHint(esc(site.checked + ' · GitHub Releases · ' + (site.channel === 'stable' ? 'Стабильный' : 'Тестовый (qa)')).replace('GitHub Releases', site.sourceFolder ? 'С устройства' : 'GitHub Releases')) + C.vpsHint(site.sourceFolder ? 'Ручная публикация из папки. Автопубликация отключена.' : !site.enabled ? 'Ежечасные проверки приостановлены до включения сайта.' : 'Сервер проверяет GitHub и публикует новые релизы раз в час. Ручная проверка не меняет расписание.') + C.vpsButton(site.sourceFolder ? 'Выбрать папку' : 'Проверить обновления', site.sourceFolder ? 'sitePickFolder' : 'siteProbe', {}, { full: true }) + (site.updateCheck.available ? C.vpsButton('Опубликовать ' + esc(site.updateCheck.latest), 'sitePublishOpen', {}, { full: true }) : ''));
    if (site.lastError) h += '<div class="fs12 muted">' + esc(site.lastError) + '</div>';
    // portal
    let portal = C.vpsTitle('Модуль сайта · ' + site.revision) + C.vpsHint(site.compatible ? 'Установлена актуальная версия' : 'Совместимость не подтверждена. Публикация заблокирована. Нажмите «Проверить состояние».');
    if (site.compatible && site.revision !== site.siteRevision) portal += C.banner('info', 'Доступно обновление сайта', 'Версия ' + site.revision + ' → ' + site.siteRevision + '. Релизы не изменятся.', '', C.vpsButton('Обновить сайт', 'siteUpgradeOpen', {}, { full: true }));
    portal += C.vpsButton('Полная настройка…', 'siteOpenSettings', {}, { full: true });
    h += C.vpsPanel(portal);
    if (st.notice) h += '<div class="fs14">' + esc(st.notice) + '</div>';
    if (st.task) h += '<div class="fs12">Если прекратить ожидание, сервер может продолжить работу.</div><div class="progress indeterminate"><i></i></div>' + C.textbtn('Прекратить ожидание', 'siteTaskCancel');
    h += '</div></div>';
    return h;
  }
  function renderSiteSettings(card, site, st) {
    const names = ['Сайт', 'Обновления', 'Доступ владельца', 'Дополнительно']; let h = C.vpsHeader('Полная настройка', { backAct: 'siteBack' }) + C.divider;
    h += '<div class="site-tab-grid">' + names.map((n, i) => '<button type="button" class="site-tab-btn ' + (st.tab === i ? 'selected' : '') + '" data-act="siteTab" data-index="' + i + '">' + n + '</button>').join('') + '</div>' + C.divider;
    h += '<div class="scroll"><div class="admin-page" style="padding:12px;gap:12px">';
    if (st.settingsDirty) h += '<div class="fs14 bold" style="color:' + (A.isDark() ? '#ffce70' : '#844900') + '">Есть несохранённые изменения</div>';
    if (st.notice) h += '<div class="fs14">' + esc(st.notice) + '</div>';
    if (st.task) h += '<div class="progress indeterminate"><i></i></div><div class="fs12">Если прекратить ожидание, сервер может продолжить работу.</div>' + C.textbtn('Прекратить ожидание', 'siteTaskCancel');
    if (st.tab === 0) {
      h += C.vpsPanel(C.vpsTitle('Сайт') + C.vpsInput('Адрес HTTPS', (st.domain || '').replace(/^https:\/\//, ''), 'ui.site.' + card.id + '.domainInput', { disabled: !!st.task }) + C.vpsHint('Домен без https://. Проверим сертификат перед включением.') + C.selectRow('Режим', st.lightSite ? 'Лёгкий' : 'Полный', 'siteModeToggle', { card: card.id }, { disabled: !!st.task }) + C.vpsHint('Лёгкий — скачивание файлов. Полный — с кабинетом владельца.')) + C.vpsPanel(C.vpsButton('Проверить HTTPS', 'siteCheckHttps', {}, { disabled: !!st.task || !st.domain }) + C.vpsButton('Проверить состояние', 'siteCheckStatus', {}, { disabled: !!st.task }) + C.vpsButton('Проверка без изменений', 'sitePreflight', {}, { disabled: !!st.task, primary: false }) + (st.panelHttps ? C.vpsHint(esc(st.panelHttps)) : ''));
      if (st.preflight) { const r = st.preflight; h += '<div class="site-tile"><div class="fs14">' + (r.mode === 'light' ? 'Сейчас выбран лёгкий сайт' : 'Сейчас выбран полный сайт') + '</div>' + Object.entries(r.checks).filter(([k]) => r.mode !== 'light' || !['php', 'database'].includes(k)).map(([k, v]) => '<div class="fs12 muted">' + ({ os: 'ОС', ports: 'Порты', domain: 'Домен', tls: 'HTTPS', php: 'PHP ≥ 8.2, PDO MySQL, сеансы', database: 'MySQL 8 или MariaDB 11' }[k] || k) + ' · ' + esc(v) + '</div>').join('') + '<div class="fs12 muted">Для нового полного портала потребуется владелец: логин и пароль будут запрошены при применении.</div><div class="row wrap gap8">' + C.vpsButton(r.mode === 'light' ? 'Настроить лёгкий сайт' : 'Настроить полный сайт', 'siteApplyConfig', {}, { primary: true }) + '</div></div>'; }
      h += C.vpsHint('Сохранение параметров выполняется отдельно от публикации.');
    } else if (st.tab === 1) {
      h += C.vpsPanel(C.vpsTitle('Обновления') + C.selectRow('Источник', site.sourceFolder ? 'С устройства' : 'Официальный', 'siteSourceToggle', { card: card.id }, { disabled: !!st.task }) + C.vpsHint('Официальный — GitHub Releases раз в час. С устройства — вручную.') + C.selectRow('Канал', site.chosenChannel === 'qa' ? 'Тестовый (qa)' : 'Стабильный', 'siteChannelToggle', { card: card.id }, { disabled: !!st.task }) + C.vpsHint('Опубликованные файлы сохранятся до следующей публикации.'));
      if (site.sourceFolder) h += C.vpsHint(site.folderName || 'Папка с подписанным комплектом не выбрана.');
      h += C.vpsPanel(C.vpsTitle(st.updated && !site.updateCheck.available ? 'Комплект проверен' : 'Публикация') + C.vpsHint('Источник · ' + (site.sourceFolder ? 'папка' : 'GitHub') + ', канал ' + (site.chosenChannel || 'qa').toUpperCase()) + C.vpsButton('Проверить обновления', 'siteProbe', {}, { full: true, disabled: !!st.task }) + (site.updateCheck.available ? C.vpsButton('Опубликовать ' + esc(site.updateCheck.latest), 'sitePublishOpen', {}, { full: true, primary: true }) : '') + '<button type="button" class="textbtn" data-act="siteUpdateUrlToggle">Адрес обновлений ⌄</button>' + (st.updateUrlOpen ? C.vpsPanel('<div class="fs13 break">' + esc(site.links.updateUrl) + '</div>' + C.vpsButton('Копировать адрес', 'siteCopyUpdateUrl')) : ''));
    } else if (st.tab === 2) {
      if (!site.configured) h += C.vpsPanel('<div class="fs14">Сначала настройте сайт.</div>');
      else h += C.vpsPanel(C.vpsTitle('Доступ владельца') + (site.lightSite ? C.vpsHint('Для кабинета владельца сохраните полный режим сайта.') : '<div class="fs12 muted">Логин владельца</div><div class="fs16 semibold">' + esc(site.existingLogin || '—') + '</div>' + (site.links.loginUrl ? '<div class="fs14 break">' + esc(site.links.loginUrl) + '</div><div class="flow gap6"><button type="button" class="vps-btn" data-act="siteOwnerOpen">Войти на сайт</button>' + C.vpsButton('Копировать адрес входа', 'siteCopyLoginUrl') + '</div>' : '') + '<div class="fs12">«Получить доступ» задаёт новый пароль владельцу. Старый пароль перестанет работать. Двухфакторная проверка сохранится, остальные сеансы завершатся.</div><div class="fs12 muted">Пароль не хранится в приложении, не пишется в журнал, трекер и команды. После смены MIGA покажет новый пароль один раз.</div>' + C.vpsButton('Получить доступ', 'siteOwnerResetOpen', {}, { primary: true })));
    } else {
      h += C.vpsPanel(C.vpsTitle('Дополнительно') + '<div class="flow">' + (site.enabled ? C.vpsButton('Отключить', 'siteDisableOpen') : C.vpsButton('Включить', 'siteEnableOpen')) + (site.configured ? C.vpsButton('Очистить кэш', 'siteGcOpen', {}, { disabled: st.settingsDirty }) : '') + '</div>' + C.vpsButton('Загрузить MSI и APK', 'sitePickFolder', {}, { full: true, disabled: st.settingsDirty }) + C.vpsHint('Для публикации с устройства сохраните ручной источник на вкладке «Обновления».') + '</div>');
      h += C.vpsPanel('<div class="row"><div class="vps-title grow">Журнал</div>' + C.textbtn('Обновить журнал', 'siteLogRefresh') + '</div><div class="vps-hint pre">' + esc(st.log || site.log || site.panel.statusText) + '</div>');
      const pend = site.pendingSync;
      if (pend) {
        let sync = C.vpsTitle('Синхронизация зеркала');
        if (pend.legacy) sync += C.vpsHint('Осталась незавершённая синхронизация прежней версии. Её результат недоступен. Проверьте журнал сайта.');
        else sync += C.vpsHint('Есть незавершённая синхронизация. Проверьте результат, прежде чем запускать новую.');
        if (!pend.legacy) sync += C.vpsButton('Проверить результат синхронизации', 'siteRecover', { cardId: card.id }, { full: true, disabled: !!st.task || !site.compatible });
        if (pend.legacy || pend.unknown) sync += C.vpsButton('Завершить проверку после просмотра журнала', 'siteAckOpen', { cardId: card.id }, { full: true, disabled: !!st.task || !site.compatible || !String(st.log || site.log || '').trim() });
        h += C.vpsPanel(sync);
      } else if (site.configured && site.compatible && !site.sourceFolder) {
        h += C.vpsPanel(C.vpsTitle('Синхронизация зеркала') + C.vpsHint('Обновить зеркало ' + esc(site.origin) + ' с официального источника? Канал ' + (site.channel || 'qa').toUpperCase() + '.') + C.vpsButton('Синхронизировать', 'siteSyncOpen', { cardId: card.id }, { full: true, disabled: !!st.task || !site.enabled }));
      }
      if (site.configured) h += C.vpsPanel(C.vpsTitle('Удаление сайта') + C.vpsHint('Данные и публикации перенесутся в закрытый архив на VPS. VPN и другие сайты сохранятся.') + C.vpsButton('<span class="danger">Удалить сайт</span>', 'siteRemoveOpen', {}, { full: true }));
    }
    h += '</div></div>';
    h += C.divider + '<div class="row wrap gap4" style="padding:6px 12px;justify-content:flex-end"><button type="button" class="vps-btn primary" data-act="siteSaveSettings" ' + (st.task ? 'disabled' : '') + '>Сохранить настройки</button><button type="button" class="vps-btn" data-act="siteBack">Закрыть</button></div>';
    return h;
  }

  // ---------------------------- ADMIN ACTIONS -----------------------------
  ACT.goServersFromVps = () => { A.ui.page = 'servers'; A.ui.sshVpsId = null; A.ui.adminScreen = false; A.ui.siteOpen = false; A.ui.serviceDetails = false; };
  A.enterVpsList = () => { A.ui.adminScreen = false; A.ui.siteOpen = false; A.ui.serviceDetails = false; A.ui.vpsMenu = null; if (A.ui.newSshServer) { A.ui.newSshServer = false; A.openModal({ kind: 'ownerAdd', name: '', host: '', port: '22', user: 'root', error: '' }); } };
  ACT.openVpsCard = (d) => { A.ui.vpsMenu = null; const card = A.state.cards.find((c) => c.id === d.id); if (!card) return; A.ui.sshVpsId = card.id; A.ui.adminScreen = false; A.ui.siteOpen = false; A.ui.serviceDetails = false; if (card.ssh.length && !card.ssh.some((e) => e.connected) && card.ssh[0].verified) { A.ui.vpsConnecting = true; A.after(() => { A.ui.vpsConnecting = false; if (A.ui.sshVpsId === card.id) { card.ssh[0].connected = true; card.route = 'ssh'; card.connected = true; A.persist(); M.render(); } }, 430); } };
  ACT.openAdminInvitation = () => { A.ui.page = 'vps'; A.ui.editor = 'ADD_ADMIN'; A.ui.editingId = null; A.ui.invite = { message: '', busy: false }; };
  ACT.vpsMenu = (d) => { A.ui.vpsMenu = A.ui.vpsMenu === d.id ? null : d.id; };
  ACT.vpsBack = () => { if (A.ui.adminScreen) { A.ui.adminScreen = false; return; } if (A.ui.siteOpen) { A.ui.siteOpen = false; return; } if (A.ui.serviceDetails) { A.ui.serviceDetails = false; return; } A.ui.sshVpsId = null; A.ui.adminScreen = false; A.ui.siteOpen = false; };
  ACT.vpsRenameOpen = (d) => { A.ui.vpsMenu = null; const card = A.card(d.id); A.openModal({ kind: 'vpsRename', id: d.id, name: card ? card.name : '' }); };
  ACT.vpsRenameSave = () => { const m = A.ui.modal, c = A.card(m.id); const name = String(m.name || '').trim(); if (!name || name.length > 80) { m.error = 'Проверьте название'; return; } c.name = name; A.closeModal(); };
  ACT.vpsRemoveOpen = (d) => { A.ui.vpsMenu = null; const card = A.card(d.id); if (!card) return; A.openModal({ kind: 'vpsRemoveLocal', id: card.id, ssh: card.ssh.map((e) => e.id), grants: card.grantIds.slice() }); };
  ACT.vpsRemoveToggle = (d) => { const m = A.ui.modal, arr = d.kind === 'ssh' ? m.ssh : m.grants; const i = arr.indexOf(d.id); if (i > -1) arr.splice(i, 1); else arr.push(d.id); };
  ACT.vpsRemoveConfirm = () => {
    const m = A.ui.modal, c = A.card(m.id), state = A.state;
    if (!c || (!m.ssh.length && !m.grants.length)) return;
    if (state.flags.administrationWriteFail || m.grants.length && state.flags.administrationUnavailable) {
      A.toast('Не удалось сохранить исключения администрирования. Проверьте список и повторите действие.'); return;
    }
    const saved = model.clone(state.savedSettings), draft = state.settings;
    const removable = m.grants.filter((id) => {
      const row = model.profileById(draft, id), base = model.profileById(saved, id);
      const unused = (s) => ![s.activeProfileId, s.full.profileId, s.dnsProfileId, ...model.usedProfileIds(s)].includes(id);
      return row?.hiddenFromRoutes && base?.hiddenFromRoutes && !row.enabled && !base.enabled &&
        !row.requiresInvitation && row.secretRef === base.secretRef && unused(draft) && unused(saved) &&
        (!A.vpnRunning() || unused(state.appliedSettings) && !state.status.servers[id]);
    });
    c.ssh = c.ssh.filter((e) => !m.ssh.includes(e.id));
    c.grantIds = c.grantIds.filter((g) => !m.grants.includes(g));
    c.profileIds = c.profileIds.filter((p) => !m.grants.includes(p));
    if (removable.length) {
      saved.profiles = saved.profiles.filter((p) => !removable.includes(p.id));
      draft.profiles = draft.profiles.filter((p) => !removable.includes(p.id));
      A.saveBaseline(saved);
    }
    if (!c.grantIds.length && !c.ssh.length) state.cards = state.cards.filter((x) => x.id !== c.id);
    A.closeModal(); A.ui.sshVpsId = null; A.ui.adminScreen = false;
  };
  ACT.vpsConnectMiga = () => { const c = selectedCard(); if (!c) return; c.route = 'miga'; c.connected = true; c.serviceStopped = false; A.ui.vpsConnecting = false; A.persist(); A.toast('MIGA · администратор'); };
  ACT.vpsDisconnectMiga = () => { const c = selectedCard(); if (!c) return; c.route = null; c.connected = false; c.serviceStopped = true; A.persist(); };
  ACT.vpsCheckState = () => { const c = selectedCard(); if (!c) return; A.ui.vpsConnecting = true; M.render(); A.after(() => { A.ui.vpsConnecting = false; if (A.ui.sshVpsId === c.id) { if (c.route === 'miga') c.connected = true; A.toast(c.route === 'ssh' ? 'SSH · ключ проверен' : 'MIGA · администратор'); M.render(); } }, 420); };
  ACT.vpsPickEndpoint = (d) => { const c = selectedCard(); if (!c) return; const ep = c.ssh.find((x) => x.id === d.id); if (ep) { c.ssh.forEach((x) => { x.connected = x === ep && x.verified; }); if (ep.connected) { c.route = 'ssh'; c.connected = true; } } };
  ACT.vpsDisconnectSsh = () => { const c = selectedCard(); if (!c) return; c.ssh.forEach((e) => { e.connected = false; }); if (c.route === 'ssh') c.route = c.grantIds.length ? 'miga' : null; c.connected = c.route === 'miga'; };
  ACT.vpsSshLoginOpen = (d) => { const c = A.card(d.id); if (!c) return; A.openModal({ kind: 'sshLogin', cardId: c.id, login: (c.ssh[0] || {}).user || 'root', port: String((c.ssh[0] || {}).port || 22), password: '', error: '', fingerprint: null, remember: false }); };
  ACT.sshLoginSubmit = () => { const m = A.ui.modal, c = A.card(m.cardId); if (!c) return; const login = String(m.login || '').trim(), port =Number(m.port); if (!/^[a-zA-Z0-9._-]{1,64}$/.test(login) || !Number.isInteger(port) || port < 1 || port > 65535 || !String(m.password || '').trim()) { m.error = 'Проверьте логин, порт и пароль SSH'; return; } if (!m.fingerprint) { m.fingerprint = 'SHA256:demo-' + Math.abs((login + m.port).split('').reduce((a, ch) => a * 31 + ch.charCodeAt(0) | 0, 7)).toString(16) + 'a9e1'; return; } let ep = c.ssh[0]; if (!ep) { ep = { id: 'ssh-' + model.rand('new'), name: c.name + ' · SSH', user: login, host: c.address, port, pin: m.fingerprint, verified: true, connected: true, passwordSaved: !!m.remember }; c.ssh.push(ep); } else { ep.user = login; ep.port = port; ep.pin = ep.pin || m.fingerprint; ep.verified = true; ep.connected = true; ep.passwordSaved = !!m.remember; } c.route = 'ssh'; c.connected = true; if (!c.serviceVersion) c.serviceActive = false; A.closeModal(); A.persist(); };
  ACT.vpsCredentialsOpen = (d) => { const c = A.card(d.id); if (!c) return; const ep = c.ssh[0] || { user: 'root', port: 22 }; A.openModal({ kind: 'vpsCredentials', cardId: c.id, login: ep.user, port: String(ep.port), password: '', keep: !!ep.passwordSaved, error: '' }); };
  ACT.vpsCredentialsSave = () => { const m = A.ui.modal, c = A.card(m.cardId); if (!c) return; const login = String(m.login || '').trim(); if (!/^[a-zA-Z0-9._-]{1,64}$/.test(login) || (login === (c.ssh[0] || {}).user && !m.password && m.keep === !!(c.ssh[0] || {}).passwordSaved)) { m.error = 'Проверьте логин и доступ к защищённому хранилищу устройства.'; return; } const ep = c.ssh[0] || { id: 'ssh-' + model.rand('new'), name: c.name + ' · SSH', host: c.address, port: 22, pin: '', verified: false, connected: false }; ep.user = login; if (m.port) ep.port = Number(m.port) || ep.port; ep.passwordSaved = !!m.keep && !!m.password; if (!c.ssh[0]) c.ssh.push(ep); if (login !== (c.ssh[0] || {}).user) ep.connected = false; A.closeModal(); };
  ACT.vpsRestoreConnect = () => { const c = selectedCard(); if (!c) return; const hidden = cardProfiles(c).filter((p) => p.hiddenFromRoutes); if (!hidden.length) return; if (hidden.length === 1) restoreProfile(c, hidden[0].id); else A.openModal({ kind: 'restoreProfile', cardId: c.id }); };
  function restoreProfile(c, pid) { const p = A.state.settings.profiles.find((x) => x.id === pid); if (!p) return; p.hiddenFromRoutes = false; p.enabled = true; p.requiresInvitation = false; A.closeModal(); A.toast('Подключение возвращено в «Мои серверы»'); }
  ACT.restoreProfilePick = (d) => { const c = selectedCard(); if (c) restoreProfile(c, d.id); };
  ACT.vpsInstallOpen = () => { const c = selectedCard(); if (!c) return; A.openModal({ kind: 'vpsInstall', cardId: c.id, host: c.address, outgoing: '' }); };
  ACT.vpsInstallConfirm = () => { const m = A.ui.modal, c = A.card(m.cardId); if (!c || !String(m.host || '').trim()) { if (m) m.error = 'Укажите публичный IPv4 VPS'; return; } c.serviceVersion = '1.4.4'; c.serviceActive = true; c.route = 'ssh'; c.connected = true; A.closeModal(); A.toast('MIGA установлена. Профиль администратора сохранён'); };
  ACT.vpsServiceOpen = (d) => { const c = selectedCard(); if (!c) return; A.openModal({ kind: 'vpsServiceAction', action: d.action, cardId: c.id, reviewed: false, consent: false }); };
  ACT.vpsServiceConsent = () => { if (A.ui.modal) A.ui.modal.consent = !A.ui.modal.consent; };
  ACT.vpsServiceConfirm = () => { const m = A.ui.modal, c = A.card(m.cardId); if (!c) return; if (m.action === 'remove-full' && !m.reviewed) { m.reviewed = true; return; } if (m.action === 'remove-full' && !m.consent) return; if (m.action === 'stop') { c.serviceActive = false; if (c.route === 'miga') { c.route = null; c.connected = false; } c.serviceStopped = true; A.closeModal(); A.toast('Служба остановлена'); return; } if (m.action === 'start' || m.action === 'restart' || m.action === 'update' || m.action === 'reinstall') { c.serviceActive = true; c.serviceStopped = false; c.serviceVersion = '1.4.4'; if (m.action === 'restart' || m.action === 'update' || m.action === 'reinstall') { /* keep session */ } A.closeModal(); A.toast(m.action === 'start' ? 'Служба запущена' : m.action === 'restart' ? 'Перезапуск службы подтверждён' : 'Служба обновлена'); return; } if (m.action === 'remove-full') { c.serviceVersion = ''; c.serviceActive = false; c.serviceStopped = true; c.route = null; c.connected = false; c.grantIds = []; A.state.settings.profiles = A.state.settings.profiles.filter((p) => !cardProfiles(c).some((x) => x.hiddenFromRoutes && x.id === p.id)); A.closeModal(); A.ui.sshVpsId = null; A.toast('MIGA полностью удалена с VPS'); } };
  ACT.vpsFullRemoveOpen = () => { const c = selectedCard(); if (!c) return; A.openModal({ kind: 'vpsServiceAction', action: 'remove-full', cardId: c.id, reviewed: false, consent: false }); };
  ACT.vpsCheckRestart = () => { const c = selectedCard(); if (!c) return; const ad = adminState(c.id); ad.restartPending = false; ad.details = 'MIGA запущена с новым идентификатором процесса.'; A.toast(ad.details); };
  ACT.vpsRestartConfirm = () => { const c = selectedCard(); if (!c) return; A.openModal({ kind: 'vpsRestart' }); };
  ACT.vpsRestartDo = () => { const c = selectedCard(); if (!c) return; adminState(c.id).restartPending = true; A.closeModal(); A.toast('Запрос принят. Подключитесь повторно и проверьте результат.'); };
  ACT.vpsToggleVpnOpen = () => { const c = selectedCard(); if (!c) return; const v = (A.state.admins[c.id] && A.state.admins[c.id].vpn) || { paused: false }; A.openModal({ kind: 'vpsVpnToggle', paused: !!v.paused }); };
  ACT.vpsToggleVpnDo = () => { const c = selectedCard(); if (!c) return; const ad = adminState(c.id); const v = A.state.admins[c.id].vpn; v.paused = !v.paused; ad.details = (v.paused ? 'VPN приостановлен' : 'VPN работает') + ' · MIGA 1.4.1 · сеансов ' + v.sessions; A.closeModal(); };
  ACT.vpsRefreshVpn = () => { const c = selectedCard(); if (!c) return; const ad = adminState(c.id), v = A.state.admins[c.id].vpn || { paused: false, version: '1.4.1', sessions: 2 }; ad.details = (v.paused ? 'VPN приостановлен' : 'VPN работает') + ' · MIGA ' + v.version + ' · сеансов ' + v.sessions; };
  ACT.replaceAdminInvite = (d) => { A.ui.serverMenu = null; A.ui.profileMore = false; A.ui.editor = 'ADD_ADMIN'; A.ui.editingId = d.id; A.ui.invite = { message: '', busy: false }; };
  ACT.vpsUpdateOpen = (d) => { if (A.ui.modal) return; const ad = adminState(selectedCard().id); A.openModal({ kind: 'vpsUpdateConfirm', label: d.label }); };
  ACT.vpsUpdateConfirm = () => { const c = selectedCard(); if (!c) return; const ad = adminState(c.id); const id = model.rand('upd'); ad.vpnUpdatePending = id; ad.vpnUpdateNote = 'Сервер устанавливает MIGA. После перезапуска проверьте результат.'; A.closeModal(); A.after(() => { if (ad.vpnUpdatePending) { ad.vpnUpdateNote = 'Установка подтверждена. MIGA 1.4.4'; ad.vpnUpdatePending = null; if (A.ui.sshVpsId === c.id) M.render(); } }, 1300); };
  ACT.closeServiceDetails = () => { A.ui.serviceDetails = false; };
  ACT.openServiceDetails = () => { A.ui.serviceDetails = true; A.ui.adminScreen = false; const c = selectedCard(); if (c) { const ad = adminState(c.id); ad.details = ''; } };
  ACT.openServerAdmin = (d) => { const c = selectedCard() || A.card(d.id); if (!c) return; A.ui.sshVpsId = c.id; A.ui.adminScreen = true; A.ui.serviceDetails = false; A.ui.siteOpen = false; const ad = adminState(c.id); ad.tab = 0; ad.invitationEditor = false; ad.tabMenu = false; ad.error = ''; A.ensureAdmin(c.id); };
  ACT.closeServerAdmin = () => { const c = selectedCard(); if (c) { const ad = adminState(c.id); const s = A.state.admins[c.id].settings; if (ad.settingsDraft && (ad.settingsDraft.dns_server !== s.dns_server || ad.settingsDraft.log_level !== s.log_level || String(ad.settingsDraft.max_sessions) !== String(s.max_sessions))) { A.openModal({ kind: 'adminDiscard', cardId: c.id }); return; } } A.ui.adminScreen = false; A.ui.adminScreen = false; };
  ACT.adminDiscardStay = () => A.closeModal();
  ACT.adminDiscardConfirm = () => { const m = A.ui.modal; if (m) { const ad = adminState(m.cardId); ad.settingsDraft = model.clone(A.state.admins[m.cardId].settings); } A.closeModal(); A.ui.adminScreen = false; };
  ACT.inspectSite = () => {
    const site = selectedCard()?.site;
    A.toast((site?.enabled ? 'Включён' : 'Отключён') + ' · ' + (site?.origin || '') + ' · Для настройки и публикации подключитесь по SSH.');
  };
  ACT.openSite = () => { const c = selectedCard(); if (!c) return; A.ui.siteOpen = true; const st = A.ensureSite(c.id); st.page = 'summary'; st.task = null; st.notice = ''; };

  // server administration actions
  ACT.adminTabMenu = (d) => { const ad = adminState(d.id); ad.tabMenu = !ad.tabMenu; ad.logMenu = false; };
  ACT.adminTab = (d) => { const ad = adminState(d.card); ad.tab = Number(d.index); ad.tabMenu = false; ad.error = ''; ad.details = ''; ad.resultPanel = 0; const data = A.state.admins[d.card]; if (ad.tab === 1) { /* sessions already local */ } if (ad.tab === 3) ad.settingsDraft = model.clone(data.settings); if (ad.tab === 4) ad.portsDraft = { first: String(data.control_ports.control_ports[0]), last: String(data.control_ports.control_ports[1]), checked: false, details: '' }; };
  ACT.adminRefreshClients = () => { const ad = adminState(selectedCard().id); ad.busy = true; A.after(() => { ad.busy = false; ad.error = ''; M.render(); }, 280); };
  ACT.adminNewInvite = (d) => { const id = d.cardId || selectedCard().id, ad = adminState(id); ad.invitationEditor = true; ad.selectedId = null; ad.form = { name: '', limit: '1', days: '7', admin: false }; ad.error = ''; };
  ACT.adminEditInvite = (d) => { const ad = adminState(d.card); const row = A.state.admins[d.card].clients.find((x) => x.id === d.id); if (!row) return; ad.selectedId = row.id; ad.form = { name: row.name, limit: String(row.limit), days: '', admin: row.role === 'admin' }; ad.invitationEditor = true; ad.error = ''; };
  ACT.adminInviteBack = () => { const c = selectedCard(); if (!c) return; const ad = adminState(c.id); ad.invitationEditor = false; ad.selectedId = null; ad.error = ''; };
  ACT.adminToggleInviteAdmin = (d) => { const ad = adminState(d.card); ad.form.admin = !ad.form.admin; };
  ACT.adminStartAdminInvite = (d) => { const ad = adminState(d.card); const oldName = ad.form.name || ''; ad.selectedId = null; ad.form = { name: oldName, limit: '1', days: '7', admin: true }; ad.error = ''; };
  ACT.adminSaveInvite = (d) => {
    const c = A.card(d.cardId); if (!c) return; const ad = adminState(c.id), data = A.state.admins[c.id], access = accessFor(c), f = ad.form || {}; const selected = data.clients.find((r) => r.id === ad.selectedId) || null;
    const name = String(f.name || '').trim(), limit = Number(f.limit); if (!name || name.length > 256) { ad.error = 'Проверьте имя приглашения'; return; } if (!Number.isInteger(limit) || limit < 0) { ad.error = 'Проверьте лимит сеансов'; return; }
    if (f.admin && !selected && !access.caps.adminClaim) { ad.error = 'Сервер не поддерживает привязку к устройству. Обновите MIGA перед передачей доступа.'; return; }
    const serverCode = takeServerError(); if (serverCode) { ad.error = adminErrorText(serverCode); return; }
    if (selected) { selected.name = name; selected.limit = limit; selected.role = f.admin ? 'admin' : 'user'; const days = parseInt(f.days, 10); if (f.days && Number.isFinite(days) && days > 0) selected.expires_at = model.nowSec() + days * 86400; ad.invitationEditor = false; ad.selectedId = null; ad.error = ''; A.toast('Приглашение сохранено'); return; }
    const isAdmin = !!f.admin; const token = isAdmin ? 'miga3:claim-' + model.rand('adm') : 'miga2:new-' + model.rand('inv');
    const row = { id: 'cl-' + model.rand('new'), name, role: isAdmin ? 'admin' : 'user', limit, sessions: 0, expires_at: f.days ? model.nowSec() + Math.max(1, parseInt(f.days, 10) || 7) * 86400 : 0, one_time: isAdmin && !!access.caps.adminClaim, revision: 1 };
    data.clients.unshift(row); ad.error = ''; ad.invitationEditor = false; ad.selectedId = null; ad.form = { name: '', limit: '1', days: '7', admin: false }; A.openModal({ kind: 'shareAccess', invitation: token, issued: true, issuedForAdmin: isAdmin, message: '' });
  };
  ACT.adminInviteDisconnect = (d) => { A.openModal({ kind: 'adminInviteDisconnect', cardId: d.cardId, id: d.id }); };
  ACT.adminInviteDisconnectDo = () => { const m = A.ui.modal, data = A.state.admins[m.cardId], ad = adminState(m.cardId); const code = takeServerError(); if (code) { A.closeModal(); ad.error = adminErrorText(code); return; } ad.error = ''; data.sessions = data.sessions.filter((x) => x.client_id !== m.id); const cl = data.clients.find((x) => x.id === m.id); if (cl) cl.sessions = 0; A.closeModal(); };
  ACT.adminInviteRevoke = (d) => { A.openModal({ kind: 'adminInviteRevoke', cardId: d.cardId, id: d.id }); };
  ACT.adminInviteRevokeDo = () => { const m = A.ui.modal, data = A.state.admins[m.cardId], ad = adminState(m.cardId); const code = takeServerError(); if (code) { ad.error = adminErrorText(code); ad.selectedId = null; ad.invitationEditor = false; A.closeModal(); return; } ad.error = ''; data.clients = data.clients.filter((x) => x.id !== m.id); data.sessions = data.sessions.filter((x) => x.client_id !== m.id); ad.selectedId = null; ad.invitationEditor = false; A.closeModal(); };
  ACT.adminRefreshSessions = (d) => { const ad = adminState(d.cardId); ad.busy = true; A.after(() => { ad.busy = false; M.render(); }, 260); };
  ACT.adminAskDisconnectSession = (d) => { A.openModal({ kind: 'adminSessionDisconnect', cardId: d.cardId, id: d.id }); };
  ACT.adminSessionDisconnectDo = () => { const m = A.ui.modal, data = A.state.admins[m.cardId], ad = adminState(m.cardId); const code = takeServerError(); if (code) { ad.error = adminErrorText(code); A.closeModal(); return; } ad.error = ''; data.sessions = data.sessions.filter((x) => x.id !== m.id); A.closeModal(); };
  ACT.adminServerCheck = (d) => { const ad = adminState(d.cardId), data = A.state.admins[d.cardId]; ad.resultPanel = d.check === 'network' ? 0 : d.check === 'status' ? 0 : 1; const code = takeServerError(); if (code) { ad.details = adminErrorText(code); return; } if (d.check === 'status') ad.details = 'Версия ' + data.server.version + '. Сеансов ' + data.server.sessions + ' из ' + data.server.maxSessions + '.'; else if (d.check === 'network') ad.details = 'Интерфейс eth0 · tun0\nОтправлено UDP · 12400 · записано TUN · 12300\nОшибки UDP (приём / отправка) · 0 / 0\nОшибки TUN (чтение / запись) · 0 / 0'; else { const now = Math.floor(Date.now() / 1000); ad.details = new Date(now * 1000).toISOString().replace('T', ' ') + '\nРасхождение 0 с. Синхронизация NTP подтверждена.'; } };
  ACT.adminSyncTime = (d) => { A.openModal({ kind: 'adminSyncTime', cardId: d.cardId }); };
  ACT.adminSyncTimeDo = () => { const m = A.ui.modal, ad = adminState(m.cardId); ad.resultPanel = 1; const code = takeServerError(); if (code) { ad.details = adminErrorText(code); A.closeModal(); return; } ad.details = 'Запрос принят. Для проверки обновите состояние часов.'; A.closeModal(); };
  ACT.adminUdpCheck = (d) => { const ad = adminState(d.cardId); ad.resultPanel = 2; const code = takeServerError(); if (code) { ad.busy = false; ad.details = adminErrorText(code); return; } ad.busy = true; ad.details = ''; M.render(); A.after(() => { ad.busy = false; ad.resultPanel = 2; ad.details = 'UDP-проверка пройдена в обоих направлениях. Потери 0%.'; M.render(); }, 620); };
  ACT.adminLogMenu = (d) => { const ad = adminState(d.card); ad.logMenu = !ad.logMenu; };
  ACT.adminSetLog = (d) => { const ad = adminState(d.card); ad.settingsDraft.log_level = d.level; ad.logMenu = false; };
  ACT.adminSaveSettings = (d) => { const c = A.card(d.cardId), data = A.state.admins[d.cardId], ad = adminState(d.cardId), sd = ad.settingsDraft, orig = data.settings; const dns = String(sd.dns_server || '').trim(); const parts = dns.split('.'); if (parts.length !== 4 || parts.some((p) => !/^\d{1,3}$/.test(p) || Number(p) > 255 || String(Number(p)) !== p)) { ad.error = 'Проверьте IPv4-адрес DNS-сервера.'; return; } const ms = Number(sd.max_sessions); if (!Number.isInteger(ms) || ms < 1 || ms > 512) { ad.error = 'Проверьте максимум сеансов: от 1 до 512.'; return; } const code = takeServerError(); if (code) { ad.error = adminErrorText(code); return; } const n = model.clone(orig); n.dns_server = dns; n.log_level = sd.log_level; n.max_sessions = ms; n.revision = orig.revision + 1; A.state.admins[d.cardId].settings = n; ad.settingsDraft = model.clone(n); ad.details = 'Настройки применены и сохранены.'; ad.error = ''; };
  ACT.adminReloadSettings = (d) => { const ad = adminState(d.cardId); ad.settingsDraft = model.clone(A.state.admins[d.cardId].settings); ad.details = 'Настройки загружены.'; ad.error = ''; };
  ACT.adminCheckPorts = (d) => { const ad = adminState(d.cardId), pd = ad.portsDraft, first = parseInt(pd.first, 10), last = parseInt(pd.last, 10); if (!Number.isInteger(first) || !Number.isInteger(last) || first < 1024 || last < first + 2 || last > 65535) { pd.details = 'Проверьте диапазон: от 1024, минимум три порта, до 65535.'; pd.checked = false; return; } pd.checked = true; pd.details = 'Диапазон доступен. Резерв для сеансов ' + (last - first + 1) + '.'; ad.error = ''; };
  ACT.adminChangePorts = (d) => { A.openModal({ kind: 'adminChangePorts', cardId: d.cardId }); };
  ACT.adminChangePortsDo = () => { const m = A.ui.modal, c = A.card(m.cardId), data = A.state.admins[m.cardId], ad = adminState(m.cardId), pd = ad.portsDraft; A.closeModal(); const code = takeServerError(); if (code) { ad.error = adminErrorText(code); pd.details = ''; return; } ad.error = ''; const first = parseInt(pd.first, 10), last = parseInt(pd.last, 10); data.control_ports.pending_id = 'pending-' + model.rand('ports'); ad.portsDraft.details = 'Смена запущена. Проверьте исход операции.'; M.render(); A.after(() => { const cp = A.state.admins[m.cardId].control_ports; if (!cp.pending_id) return; cp.control_ports = [first, last]; cp.pending_id = null; cp.package_id = 'pkg-' + model.rand('ports'); cp.revision++; ad.portsDraft.details = 'Новый диапазон подтверждён. Подписанный пакет готов.'; if (A.ui.adminScreen && selectedCard() && selectedCard().id === m.cardId) M.render(); }, 950); };
  ACT.adminPortsOutcome = (d) => { const data = A.state.admins[d.cardId], ad = adminState(d.cardId); data.control_ports.pending_id = null; data.control_ports.package_id = 'pkg-' + model.rand('ports'); ad.portsDraft.details = 'Новый диапазон подтверждён. Подписанный пакет готов.'; };
  ACT.adminApplyPortPackage = (d) => { const data = A.state.admins[d.cardId], c = A.card(d.cardId); const range = data.control_ports.control_ports; let changed = false; cardProfiles(c).forEach((p) => { if (p.firstPort < range[0] || p.lastPort > range[1]) { p.firstPort = range[0] + 2000; p.lastPort = range[1] + 2000; changed = true; } }); adminState(d.cardId).portsDraft.details = 'Порты профилей обновлены.'; A.toast('Порты профилей обновлены'); };
  ACT.adminSavePortPackage = () => { const ad = adminState(selectedCard().id); ad.portsDraft.details = 'Пакет сохранён: miga-control-ports.miga-ports'; A.toast('Пакет сохранён'); };
  ACT.adminReloadPorts = (d) => { const data = A.state.admins[d.cardId], ad = adminState(d.cardId); ad.portsDraft = { first: String(data.control_ports.control_ports[0]), last: String(data.control_ports.control_ports[1]), checked: false, details: '' }; };

  // site/settings actions
  ACT.siteOpenSettings = () => { const st = A.ensureSite(selectedCard().id), site = selectedCard().site; st.page = 'settings'; st.tab = 0; st.domainInput = site.domain; st.lightSite = site.lightSite; st.chosenChannel = site.chosenChannel; st.sourceFolder = site.sourceFolder; st.panelHttps = site.panel.https ? site.panel.https.text : ''; st.preflight = null; st.settingsDirty = false; st.notice = ''; };
  ACT.siteBack = () => { const c = selectedCard(); if (!c) return; const st = A.ensureSite(c.id); if (st.task) { A.toast('Дождитесь завершения операции или прекратите ожидание.'); return; } if (st.page === 'settings') { if (st.settingsDirty) { A.openModal({ kind: 'siteLeaveConfirm', cardId: c.id }); return; } st.page = 'summary'; } else A.ui.siteOpen = false; };
  ACT.siteLeaveStay = () => A.closeModal();
  ACT.siteLeaveConfirm = () => { const m = A.ui.modal, st = A.ensureSite(m.cardId); st.page='summary'; A.closeModal(); };
  ACT.siteTab = (d) => { const st = A.ensureSite(selectedCard().id); st.tab = Number(d.index); st.notice = ''; };
  ACT.siteModeToggle = () => { const st = A.ensureSite(selectedCard().id); st.lightSite = !st.lightSite; st.settingsDirty = true; st.preflight = null; };
  ACT.siteSourceToggle = () => { const st = A.ensureSite(selectedCard().id); st.sourceFolder = !st.sourceFolder; st.settingsDirty = true; };
  ACT.siteChannelToggle = () => { const st = A.ensureSite(selectedCard().id); st.chosenChannel = st.chosenChannel === 'qa' ? 'stable' : 'qa'; st.settingsDirty = true; };
  ACT.siteUpdateUrlToggle = () => { const st = A.ensureSite(selectedCard().id); st.updateUrlOpen = !st.updateUrlOpen; };
  ACT.siteCopyUpdateUrl = () => { A.clipboard = selectedCard().site.links.updateUrl; A.toast('Адрес обновлений скопирован'); };
  ACT.siteCheckHttps = () => { const c = selectedCard(), st = A.ensureSite(c.id); st.panelHttps = 'Проверяем HTTPS…'; M.render(); A.after(() => { st.panelHttps = /bad|localhost/.test(st.domainInput || '') ? 'Ошибка HTTPS: сертификат не подтверждён' : 'HTTPS подтверждён · сертификат действителен'; if (A.ui.siteOpen) M.render(); }, 380); };
  ACT.siteCheckStatus = () => { const c = selectedCard(), st = A.ensureSite(c.id); st.notice = 'Состояние проверено: ' + c.site.panel.statusText; };
  ACT.sitePreflight = () => { const c = selectedCard(), st = A.ensureSite(c.id); st.busy = true; st.notice = ''; M.render(); A.after(() => { st.busy = false; st.preflight = { mode: st.lightSite ? 'light' : 'full', checks: { os: 'Linux x86-64', ports: '80 и 443 свободны', domain: 'DNS указывает на VPS', tls: 'действителен', php: '8.2, PDO MySQL, сеансы', database: 'MariaDB 11' }, packages: [], ready: true, owner_required: !c.site.configured }; if (A.ui.siteOpen) M.render(); }, 420); };
  ACT.siteApplyConfig = () => { const c = selectedCard(), st = A.ensureSite(c.id), site = c.site; const host = (st.domainInput || '').replace(/^https?:\/\//, '').replace(/\/+$/, ''); site.domain = 'https://' + host; site.origin = site.domain; site.lightSite = !!st.lightSite; site.mode = st.lightSite ? 'light' : 'full'; site.enabled = true; site.configured = true; site.links = { siteUrl: site.domain, loginUrl: site.domain + '/?p=login', updateUrl: site.domain + '/update/' + (site.channel || 'qa') + '/v2/manifest.json' }; site.panel.https = { state: 'ready', text: st.panelHttps || 'HTTPS подтверждён · сертификат действителен', canEnable: true }; st.settingsDirty = false; st.notice = 'Настройки сайта сохранены.'; st.page = 'summary'; A.toast('Настройки сайта сохранены'); };
  ACT.siteSaveSettings = () => { const c = selectedCard(), st = A.ensureSite(c.id), site = c.site; const host = (st.domainInput || '').replace(/^https?:\/\//, '').replace(/\/+$/, ''); if (!host) { st.notice = 'Укажите адрес HTTPS.'; return; } site.domain = 'https://' + host; site.origin = site.domain; site.lightSite = !!st.lightSite; site.mode = st.lightSite ? 'light' : 'full'; site.chosenChannel = st.chosenChannel || 'qa'; site.channel = site.chosenChannel || site.channel; site.sourceFolder = !!st.sourceFolder; site.source = site.sourceFolder ? 'folder' : 'github'; site.links.siteUrl = site.domain; site.links.loginUrl = site.domain + '/?p=login'; site.links.updateUrl = site.domain + '/update/' + (site.channel || 'qa') + '/v2/manifest.json'; st.settingsDirty = false; st.notice = 'Настройки сайта сохранены.'; A.toast('Настройки сайта сохранены'); };
  ACT.siteProbe = () => { const c = selectedCard(), st = A.ensureSite(c.id), site = c.site; st.task = 'probe'; st.notice = ''; M.render(); A.after(() => { st.task = null; site.checked = 'сегодня, ' + model.formatters.clock(model.nowSec()); site.checkedAt = model.nowSec(); const u = A.state.update; if (u.release && u.stage === 'AVAILABLE') { site.updateCheck = { state: 'AVAILABLE', available: true, latest: u.release.versionName, errorCode: null, busy: false }; } else { site.updateCheck = { state: 'UP_TO_DATE', available: false, latest: null, errorCode: null, busy: false }; } if (A.ui.siteOpen) M.render(); }, 450); };
  ACT.siteTaskCancel = () => { const c = selectedCard(), st = A.ensureSite(c.id); st.task = null; st.notice = 'Ожидание прекращено. Сервер может продолжить работу.'; };
  ACT.sitePublishOpen = () => { A.openModal({ kind: 'sitePublish', cardId: selectedCard().id }); };
  ACT.sitePublishDo = () => { const m = A.ui.modal, c = A.card(m.cardId), site = c.site; A.closeModal(); const version = site.updateCheck.latest || '1.4.13'; site.published = { release: version, sequence: (site.published ? site.published.sequence : 0) + 1, windows: version + '.0', android: version }; site.publishedChannel = site.channel; site.publishedNow = 'сегодня'; site.updateCheck.available = false; site.updateCheck.state = 'UP_TO_DATE'; site.lastError = ''; A.toast('Релиз ' + version + ' опубликован'); };
  ACT.siteUpgradeOpen = () => A.openModal({ kind: 'siteUpgrade', cardId: selectedCard().id });
  ACT.siteUpgradeDo = () => { const m = A.ui.modal, c = A.card(m.cardId); c.site.revision = c.site.siteRevision || '2.5.0'; c.site.compatible = true; A.closeModal(); A.toast('Сайт обновлён до версии ' + c.site.revision); };
  ACT.siteDisableOpen = () => A.openModal({ kind: 'siteDisable', cardId: selectedCard().id });
  ACT.siteDisableDo = () => { const m = A.ui.modal, c = A.card(m.cardId); c.site.enabled = false; A.closeModal(); };
  ACT.siteEnableOpen = () => { const c = selectedCard(); c.site.enabled = true; A.toast('Сайт включён'); };
  ACT.siteGcOpen = () => A.openModal({ kind: 'siteGc', cardId: selectedCard().id });
  ACT.siteGcDo = () => { A.closeModal(); const st = A.ensureSite(selectedCard().id); st.notice = 'Старые выпуски удалены из кэша. Действующая публикация сохранена.'; };
  ACT.siteOwnerOpen = () => { const site = selectedCard().site; A.toast('Открытие сайта в браузере: ' + site.links.loginUrl + ' (имитация)'); };
  ACT.siteCopyLoginUrl = () => { A.clipboard = selectedCard().site.links.loginUrl; A.toast('Адрес входа скопирован'); };
  ACT.siteOpenLink = () => { A.toast('Открытие сайта в браузере: ' + selectedCard().site.links.siteUrl + ' (имитация)'); };
  ACT.siteCopyLink = () => { A.clipboard = selectedCard().site.links.siteUrl; A.toast('Ссылка скопирована'); };
  ACT.sitePickFolder = () => { const c = selectedCard(), st = A.ensureSite(c.id); c.site.folderName = 'miga-release-1.4.13'; st.sourceFolder = true; st.settingsDirty = true; st.notice = 'Папка miga-release-1.4.13 выбрана (имитация).'; };
  ACT.siteLogRefresh = () => { const c = selectedCard(), st = A.ensureSite(c.id); c.site.log = '[сейчас] journal: чтение завершено\n' + (c.site.log || ''); st.log = c.site.log; };
  ACT.siteOwnerResetOpen = () => { A.openModal({ kind: 'siteOwnerReset', cardId: selectedCard().id, login: selectedCard().site.existingLogin || 'owner', password: 'Miga-' + model.rand('Strong') + '-2026', show: false, error: '' }); };
  ACT.siteOwnerShow = () => { if (A.ui.modal) A.ui.modal.show = !A.ui.modal.show; };
  ACT.siteOwnerCopyPass = () => { if (A.ui.modal) { A.clipboard = A.ui.modal.password; A.toast('Пароль скопирован'); } };
  ACT.siteOwnerResetDo = () => { const m = A.ui.modal; if (!m) return; const login = String(m.login || '').trim(), pass = String(m.password || ''); if (!/^[A-Za-z0-9._-]{3,64}$/.test(login)) { m.error = 'Логин: от 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание.'; return; } if (new TextEncoder().encode(pass).length < 12 || new TextEncoder().encode(pass).length > 72) { m.error = 'Пароль: от 12 до 72 байт.'; return; } const c = selectedCard(); c.site.existingLogin = login; c.site.ownerPassword = pass; c.site.ownerWasReset = true; A.closeModal(); A.openModal({ kind: 'siteOwnerSuccess', login, password: pass, show: false, reset: true, cardId: c.id }); };
  ACT.siteOwnerShow2 = () => { if (A.ui.modal) A.ui.modal.show = !A.ui.modal.show; };
  ACT.siteOwnerSaved = () => { const m = A.ui.modal; if (m) m.saved = true; A.closeModal(); };
  ACT.siteOwnerOpenLogin = () => { const m = A.ui.modal; A.closeModal(); A.toast('Открытие страницы входа (имитация)'); };
  ACT.siteRemoveOpen = () => A.openModal({ kind: 'siteRemove', cardId: selectedCard().id, text: '' });
  ACT.siteRemoveDo = () => { const m = A.ui.modal, c = A.card(m.cardId); if (!c || String(m.text || '').trim() !== c.site.origin) return; c.site.configured = false; c.site.enabled = false; c.site.published = null; c.site.updateUrlOpen = false; A.closeModal(); const st = A.ensureSite(c.id); st.page = 'summary'; A.ui.siteOpen = false; A.toast('Сайт снят с публикации и архивирован на VPS'); };

  // ------------------------------ MODALS ---------------------------------
  MR.ownerAdd = () => { const m = A.ui.modal; return C.dialog('Сервер владельца', C.vpsInput('Название', m.name, 'ui.modal.name') + C.vpsInput('Имя хоста или IP', m.host, 'ui.modal.host') + C.vpsInput('Порт SSH', m.port, 'ui.modal.port') + C.vpsInput('Пользователь SSH', m.user, 'ui.modal.user') + '<mirror-picker mode="owner"></mirror-picker>' + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : ''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Добавить', 'ownerAddConfirm')); };
  ACT.vpsAddOwnerOpen = () => { A.openModal({ kind: 'ownerAdd', name: '', host: '', port: '22', user: 'root', error: '' }); };
  ACT.ownerAddConfirm = () => { const m = A.ui.modal; const port = Number(m.port); if (!String(m.name || '').trim() || String(m.name).length > 80 || !String(m.host || '').trim() || !Number.isInteger(port) || port < 1 || port > 65535 || !/^[a-zA-Z0-9._-]{1,64}$/.test(String(m.user || ''))) { m.error = 'Проверьте название, адрес, порт и имя пользователя'; return; } if (A.state.cards.some((c) => c.address === String(m.host).trim() && c.ssh.some((e) => e.port === port && e.user === m.user))) { m.error = 'Такое подключение уже есть'; return; } const id = 'card-' + model.rand('ssh'); const card = { id, name: String(m.name).trim(), address: String(m.host).trim(), identity: null, profileIds: [], grantIds: [], ssh: [{ id: 'ssh-' + model.rand('new'), name: String(m.name).trim() + ' · SSH', user: m.user, host: String(m.host).trim(), port, pin: '', verified: false, connected: false, passwordSaved: false }], route: null, connected: false, serviceActive: false, serviceVersion: '', ready: false, supportsBundle: true, hasKit: true, removed: false, hostChanged: null, serviceStopped: false, legacy: false, capabilities: {}, site: { ...model.freshSite(), configured: false, enabled: false, compatible: false, origin: 'https://', domain: 'https://', links: {}, published: null, existingLogin: '', log: 'Сайт не настроен.' } }; A.state.cards.push(card); A.state.admins[id] = model.freshAdmins(id); A.closeModal(); A.ui.sshVpsId = id; A.ui.adminScreen = false; };
  MR.vpsRename = () => { const m = A.ui.modal; return C.dialog('Переименовать', C.vpsInput('Название', m.name, 'ui.modal.name') + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : ''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Сохранить', 'vpsRenameSave')); };
  MR.vpsRemoveLocal = () => { const m = A.ui.modal, c = A.card(m.id); if (!c) return ''; return C.dialog('Удалить из администрирования', '<div>' + esc(c.name + ' · ' + c.address) + '</div><div class="fs14">Удалить с этого устройства</div>' + c.ssh.map((e) => '<button type="button" class="option-row" data-act="vpsRemoveToggle" data-kind="ssh" data-id="' + esc(e.id) + '">' + C.checkboxHtml(m.ssh.includes(e.id), 'noop') + '<span>SSH · ' + esc(e.user + '@' + e.host + ':' + e.port + (e.passwordSaved ? ' и сохранённый пароль' : '')) + '</span></button>').join('') + c.grantIds.map((gid) => { const p = A.state.settings.profiles.find((x) => x.id === gid); return p ? '<button type="button" class="option-row" data-act="vpsRemoveToggle" data-kind="grant" data-id="' + esc(gid) + '">' + C.checkboxHtml(m.grants.includes(gid), 'noop') + '<span>Приглашение администратора · ' + esc(p.name) + ' · ' + esc(gid.slice(0, 8)) + '</span></button>' : ''; }).join('') + '<div class="fs12 muted">VPN-профили и маршруты сохранятся. Служба на VPS и доступ других устройств не изменятся.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Удалить', 'vpsRemoveConfirm', {}, { disabled: !m.ssh.length && !m.grants.length }), { cls: 'wide' }); };
  MR.sshLogin = () => { const m = A.ui.modal; let b = ''; if (m.fingerprint) { b += '<div class="fs14">' + (m.first ? 'Первое подключение к ' + esc(m.login + '@' + (A.card(m.cardId) || {}).address + ':' + m.port) + '. Доверяете этому SSH-хосту?' : 'Сверьте отпечаток SSH для ' + esc(m.login + '@' + (A.card(m.cardId) || {}).address + ':' + m.port) + ' с владельцем.') + '</div><div class="mono fs13 break">' + esc(m.fingerprint) + '</div>'; if (m.first) { b += C.vpsInput('Пароль SSH', m.password, 'ui.modal.password', { password: true }); } } else { b += '<div class="fs14">Вход по SSH для ' + esc(m.login + '@' + (A.card(m.cardId) || {}).address + ':' + m.port) + '</div>' + C.vpsInput('Логин SSH', m.login, 'ui.modal.login') + C.vpsInput('Порт SSH', m.port, 'ui.modal.port') + C.vpsInput('Пароль SSH', m.password, 'ui.modal.password', { password: true }) + '<button type="button" class="option-row" data-act="sshRememberToggle">' + C.checkboxHtml(!!m.remember, 'noop') + '<span>Сохранить пароль на этом устройстве</span></button>'; } if (m.error) b += '<div class="error-text fs14">' + esc(m.error) + '</div>'; return C.dialog('Подключиться по SSH · ' + esc((A.card(m.cardId) || {}).name || ''), b, C.textbtn('Отмена', 'closeModal') + C.textbtn(m.fingerprint ? 'Доверять и подключиться' : 'Подключиться', 'sshLoginSubmit'), { cls: 'wide' }); };
  ACT.sshRememberToggle = () => { if (A.ui.modal) A.ui.modal.remember = !A.ui.modal.remember; };
  MR.vpsCredentials = () => { const m = A.ui.modal; return C.dialog('Реквизиты SSH', C.vpsInput('Логин SSH', m.login, 'ui.modal.login') + C.vpsInput('Пароль SSH', m.password, 'ui.modal.password', { password: true, placeholder: m.keep ? '••••••••' : '' }) + '<div class="fs12 muted">Меняются данные на устройстве, пароль на сервере останется прежним.</div><button type="button" class="option-row" data-act="vpsCredKeepToggle">' + C.checkboxHtml(!!m.keep, 'noop') + '<span>Сохранять пароль</span></button>' + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : ''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Изменить', 'vpsCredentialsSave')); };
  ACT.vpsCredKeepToggle = () => { if (A.ui.modal) A.ui.modal.keep = !A.ui.modal.keep; };
  MR.restoreProfile = () => { const c = selectedCard(); if (!c) return ''; const hidden = cardProfiles(c).filter((p) => p.hiddenFromRoutes); return C.dialog('Какое подключение восстановить?', '<div class="vps-hint">' + esc(c.name) + '</div>' + hidden.map((p) => '<button type="button" class="option-row" data-act="restoreProfilePick" data-id="' + esc(p.id) + '">' + C.icon('servers', 20) + '<span>' + esc(p.name + ' · ' + p.address + ' · ' + p.id.slice(0, 8)) + '</span></button>').join(''), C.textbtn('Отмена', 'closeModal'), { cls: 'wide' }); };
  MR.vpsInstall = () => { const m = A.ui.modal, c = A.card(m.cardId) || {}; return C.dialog('Установить MIGA · ' + esc(c.name || ''), C.vpsInput('Публичный IPv4 VPS', m.host, 'ui.modal.host') + '<div class="fs14">Выходной сетевой интерфейс сервера</div>' + C.selectRow('Выходной интерфейс', m.outgoing || 'Автоматически · по маршруту IPv4', 'vpsInstallOutgoingToggle') + (m.outgoingMenu ? '<div class="menu-pop" style="position:relative;top:0;left:0;min-width:0;max-width:none"><button type="button" class="menu-item" data-act="vpsInstallSetOutgoing" data-value="">Автоматически</button><button type="button" class="menu-item" data-act="vpsInstallSetOutgoing" data-value="eth0">eth0</button><button type="button" class="menu-item" data-act="vpsInstallSetOutgoing" data-value="ens3">ens3</button></div>' : '') + '<div class="fs14">Новая установка создаёт новые ключи. Прежние приглашения недействительны. Сайт устанавливается отдельно.</div>' + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : ''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Установить', 'vpsInstallConfirm', {}, { disabled: !String(m.host || '').trim() }), { cls: 'wide' }); };
  ACT.vpsInstallOutgoingToggle = () => { if (A.ui.modal) A.ui.modal.outgoingMenu = !A.ui.modal.outgoingMenu; };
  ACT.vpsInstallSetOutgoing = (d) => { if (A.ui.modal) { A.ui.modal.outgoing = d.value; A.ui.modal.outgoingMenu = false; } };
  MR.vpsServiceAction = () => { const m = A.ui.modal, c = A.card(m.cardId); const title = ({ start: 'Запустить службу', stop: 'Остановить службу', restart: 'Перезапустить службу', update: 'Обновить службу', reinstall: 'Переустановить службу', 'remove-full': 'Полностью удалить MIGA с VPS' }[m.action] || 'Служба'); let text = m.action === 'stop' ? 'Все VPN-сеансы прервутся. Управление по приглашению станет недоступно. Чтобы снова запустить службу, потребуется вход по SSH.' : m.action === 'remove-full' ? 'Удалятся служба, ключи, приглашения и настройки MIGA. VPN-сеансы завершатся. Для новой установки потребуется SSH.' : m.action === 'update' || m.action === 'reinstall' ? 'Подключения временно прервутся. Настройки, ключи, клиенты и приглашения сохранятся.' : m.action === 'start' ? 'VPN снова начнёт принимать подключения.' : 'Действующие VPN-сеансы будут прерваны.'; let b = '<div>' + esc(text) + '</div>'; if (m.action === 'remove-full') { b += '<button type="button" class="option-row" data-act="vpsServiceConsent">' + C.checkboxHtml(!!m.consent, 'noop') + '<span>Я понимаю, что удаление необратимо</span></button>' + ['files', 'directories', 'units', 'chains', 'hooks'].map((k) => '<div class="fs12 muted">' + k + ': демонстрационный план</div>').join(''); } return C.dialog(m.action === 'stop' ? 'Остановить службу MIGA на сервере „' + esc(c ? c.name : '') + '“?' : m.action === 'remove-full' && m.reviewed ? 'Окончательно удалить MIGA с ' + esc(c ? c.name : '') + '?' : esc(title) + ' · ' + esc(c ? c.name : ''), b, C.textbtn('Отмена', 'closeModal') + C.textbtn(m.action === 'stop' ? 'Остановить службу' : m.action === 'remove-full' && !m.reviewed ? 'Продолжить' : 'Подтвердить', 'vpsServiceConfirm', {}, { disabled: m.action === 'remove-full' && m.reviewed && !m.consent }), { cls: 'wide' }); };
  MR.vpsRestart = () => C.dialog('Перезапустить MIGA?', '<div>Сеансы прервутся. После подключения проверьте результат.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'vpsRestartDo'));
  MR.vpsVpnToggle = () => { const m = A.ui.modal; return C.dialog((m.paused ? 'Возобновить VPN' : 'Остановить VPN') + '?', '<div>' + (m.paused ? 'VPN снова начнёт принимать подключения.' : 'Трафик VPN приостановится, сеансы прервутся. Управление останется доступно.') + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'vpsToggleVpnDo')); };
  MR.vpsUpdateConfirm = () => { const m = A.ui.modal; return C.dialog(m.label + '?', '<div>Сервер проверит официальный комплект. Ключи, настройки и приглашения сохранятся. Сеансы прервутся.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'vpsUpdateConfirm')); };
  MR.adminDiscard = () => C.dialog('Отменить изменения настроек?', '', C.textbtn('Продолжить редактирование', 'adminDiscardStay') + C.textbtn('Отменить изменения', 'adminDiscardConfirm'));
  MR.adminInviteDisconnect = () => C.dialog('Отключить сеансы для выбранного приглашения?', '', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'adminInviteDisconnectDo'));
  MR.adminInviteRevoke = () => { const m = A.ui.modal, row = A.state.admins[m.cardId].clients.find((x) => x.id === m.id); return C.dialog(row && row.one_time ? 'Отменить выдачу администратора? Это приглашение больше нельзя будет активировать.' : 'Отозвать выбранное приглашение?', '', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'adminInviteRevokeDo')); };
  MR.adminSessionDisconnect = () => C.dialog('Отключить выбранный сеанс?', '', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'adminSessionDisconnectDo'));
  MR.adminSyncTime = () => C.dialog('Запустить синхронизацию часов на сервере?', '', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'adminSyncTimeDo'));
  MR.adminChangePorts = () => C.dialog('Сменить управляющие порты после проверки нового входа?', '', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'adminChangePortsDo'));

  // ----------------------------- SITE MODALS -----------------------------
  MR.siteLeaveConfirm = () => C.dialog('Выйти без сохранения?', '<div>Изменения адреса, режима, канала или источника будут потеряны.</div>', C.textbtn('Продолжить редактирование', 'siteLeaveStay') + C.textbtn('Отказаться от изменений', 'siteLeaveConfirm'));
  MR.sitePublish = () => { const m = A.ui.modal, c = A.card(m.cardId), s = c.site; const v = s.updateCheck.latest || '1.4.13'; return C.dialog('Опубликовать релиз ' + esc(v) + ' ' + (s.sourceFolder ? 'из папки' : 'с GitHub') + '?', '<div class="pre">' + esc(s.links.siteUrl + ' · ' + (s.channel || 'qa').toUpperCase() + '\n\nWindows MSI и Android APK · ' + (s.published ? s.published.android + ' → ' : '') + v + '\n\nMIGA проверит подпись и целостность файлов. При ошибке текущая публикация сохранится.\n\nСайт, локальный клиент и VPN не изменятся.') + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Опубликовать ' + v, 'sitePublishDo'), { cls: 'wide' }); };
  MR.siteUpgrade = () => { const m = A.ui.modal, c = A.card(m.cardId), s = c.site; return C.dialog('Обновить сайт до версии ' + esc(s.siteRevision) + '?', '<div class="pre">' + esc(s.links.siteUrl + '\n\nМодуль и портал · ' + s.revision + ' → ' + s.siteRevision + ' из установленного APK.\n\nНастройки, опубликованные MSI и APK останутся без изменений. Служба VPN не перезапускается.') + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Обновить', 'siteUpgradeDo'), { cls: 'wide' }); };
  MR.siteDisable = () => { const m = A.ui.modal, c = A.card(m.cardId); return C.dialog('Отключить сайт ' + esc(c.site.origin) + '?', '<div>VPN продолжит работать.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Отключить сайт', 'siteDisableDo')); };
  MR.siteGc = () => C.dialog('Очистить старые выпуски из кэша?', '<div>Действующая публикация сохранится.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Подтвердить', 'siteGcDo'));
  MR.siteOwnerReset = () => { const m = A.ui.modal; return C.dialog('Получить доступ', '<div class="fs14">Будет задан новый пароль владельцу текущего сайта. Старый пароль перестанет работать. Двухфакторная проверка сохранится, остальные сеансы завершатся.</div>' + C.tf('Логин', m.login, 'ui.modal.login') + C.tf('Пароль', m.password, 'ui.modal.password', { password: !m.show, id: 'site-owner-password' }) + '<div class="row wrap gap4"><button type="button" class="textbtn" data-act="siteOwnerShow">' + (m.show ? 'Скрыть' : 'Показать') + '</button><button type="button" class="textbtn" data-act="siteOwnerCopyPass">Копировать пароль</button></div>' + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : '') + '<div class="fs12 muted">Пароль не хранится в приложении. После смены MIGA покажет новый пароль один раз.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Получить доступ', 'siteOwnerResetDo'), { cls: 'wide' }); };
  MR.siteOwnerSuccess = () => { const m = A.ui.modal, c = A.card(m.cardId), site = c ? c.site : null; return C.dialog(m.reset ? 'Новый пароль владельца' : 'Владелец сайта создан', '<div class="fs14 semibold">' + (m.reset ? 'Пароль владельца изменён. Старый пароль больше не действует.' : 'Сайт создан. Войдите в личный кабинет владельца.') + '</div><div class="fs12">Сохраните данные сейчас. После закрытия пароль больше не покажем.</div><div class="fs12 muted">Адрес входа</div><div class="fs14 break">' + esc(site && site.links.loginUrl || '—') + '</div><div class="fs12 muted">Логин</div><div class="fs14 semibold">' + esc(m.login) + '</div><div class="fs12 muted">Пароль</div><div class="fs14 mono">' + esc(m.show ? m.password : '••••••••••••') + '</div><div class="row wrap gap4"><button type="button" class="textbtn" data-act="siteOwnerShow2">' + (m.show ? 'Скрыть пароль' : 'Показать пароль') + '</button><button type="button" class="textbtn" data-act="siteOwnerCopyPass">Копировать пароль</button></div>' + (m.reset ? '<div class="fs12">Двухфакторная проверка (2FA) сохраняется.</div>' : '') + '<div class="fs12 muted">Для повторного применения этого сайта пароль не запрашивается.</div>', C.textbtn('Войти на сайт', 'siteOwnerOpenLogin') + C.btn('Данные сохранены', 'siteOwnerSaved', {}, { cls: 'filled' }), { cls: 'wide' }); };
  MR.siteRemove = () => { const m = A.ui.modal, c = A.card(m.cardId); return C.dialog('Удалить сайт ' + esc(c.site.origin) + '?', '<div>Сайт будет снят с публикации, данные архивированы на VPS. VPN не изменится.</div>' + C.tf('Для подтверждения введите адрес сайта', m.text, 'ui.modal.text', { live: true, id: 'site-remove-confirm' }), C.textbtn('Отмена', 'closeModal') + C.textbtn('Удалить сайт', 'siteRemoveDo', {}, { disabled: String(m.text || '').trim() !== c.site.origin }), { cls: 'wide' }); };
  // =====================================================================
  // Extended priority flows from the second review:
  // OwnerFirstDialog, mirror sync/recover, several SSH endpoints and
  // lifecycle outcomes that can be checked/recovered before a retry.
  // =====================================================================
  function randomHex32() {
    let out = '';
    for (let i = 0; i < 4; i++) out += Math.floor(Math.random() * 0x100000000).toString(16).padStart(8, '0');
    return out;
  }
  function generateOwnerPassword() { return 'Miga-' + Math.random().toString(36).slice(2, 10) + '-2026'; }
  function ownerLoginError(value) {
    const v = String(value || '');
    if (v === '') return 'Введите логин.';
    if (!/^[\p{L}\p{N}_.-]{3,64}$/u.test(v)) return 'Логин: от 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание.';
    return null;
  }
  function ownerPasswordError(value) {
    const v = String(value || '');
    if (v.includes('\u0000')) return 'Пароль содержит недопустимый символ.';
    const bytes = new TextEncoder().encode(v).length;
    if (bytes < 12) return 'Пароль: не короче 12 байт.';
    if (bytes > 72) return 'Пароль: не длиннее 72 байт.';
    return null;
  }
  function activeEndpoint(card) {
    return card.ssh.find((e) => e.connected) || card.ssh.find((e) => e.id === card.activeEndpointId) || card.ssh[0] || null;
  }
  function openOwnerFirst(card, purpose, fromReplace) {
    const st = A.ensureSite(card.id);
    const host = String(st.domainInput || card.site.domain || '').replace(/^https?:\/\//, '').replace(/\/+$/, '');
    const origin = 'https://' + host;
    A.openModal({ kind: 'ownerFirst', cardId: card.id, purpose: purpose || 'FIRST_SETUP', origin, login: 'owner', password: generateOwnerPassword(), show: false, busy: false, loginError: null, passwordError: null, availabilityError: null, request: 'req-' + randomHex32().slice(0, 16), copyStatus: '', fromReplace: !!fromReplace, token: 0 });
  }
  function applySiteConfigDirect(card, st, host, owner) {
    const site = card.site;
    site.domain = 'https://' + host; site.origin = site.domain; site.lightSite = !!st.lightSite; site.mode = st.lightSite ? 'light' : 'full'; site.enabled = true; site.configured = true;
    site.links = { siteUrl: site.domain, loginUrl: site.domain + '/?p=login', updateUrl: site.domain + '/update/' + (site.channel || 'qa') + '/v2/manifest.json' };
    site.panel.https = { state: 'ready', text: st.panelHttps || 'HTTPS подтверждён · сертификат действителен', canEnable: true };
    if (owner) site.existingLogin = owner.login;
    st.settingsDirty = false; st.notice = owner ? 'Сайт настроен. Проверьте обновления.' : 'Настройки сайта сохранены.'; st.page = 'summary'; st.preflight = null;
  }
  ACT.siteApplyConfig = () => {
    const c = selectedCard(); if (!c) return; const st = A.ensureSite(c.id), site = c.site;
    const host = String(st.domainInput || '').replace(/^https?:\/\//, '').replace(/\/+$/, '');
    if (!host) { st.notice = 'Укажите адрес HTTPS.'; return; }
    if (st.lightSite || (site.configured && site.existingLogin)) { applySiteConfigDirect(c, st, host, null); A.toast('Настройки сайта сохранены'); return; }
    openOwnerFirst(c, site.configured ? 'FIRST_APPLY' : 'FIRST_SETUP', false);
  };
  ACT.ownerFirstEdit = () => {
    const m = A.ui.modal; if (!m || m.kind !== 'ownerFirst') return;
    m.loginError = null; m.passwordError = null; m.availabilityError = null; m.copyStatus = '';
  };
  ACT.ownerFirstToggleShow = () => { if (A.ui.modal && A.ui.modal.kind === 'ownerFirst') A.ui.modal.show = !A.ui.modal.show; };
  ACT.ownerFirstCopy = () => { const m = A.ui.modal; if (!m || m.kind !== 'ownerFirst') return; A.clipboard = m.password; m.copyStatus = 'Скопировано'; A.toast('Пароль скопирован'); };
  ACT.ownerFirstCancel = () => {
    const m = A.ui.modal; if (!m || m.kind !== 'ownerFirst') return; if (m.busy) return;
    const c = A.card(m.cardId), st = c ? A.ensureSite(c.id) : null;
    if (st) st.notice = m.purpose === 'FIRST_SETUP' ? 'Создание сайта отменено.' : 'Изменение отменено.';
    A.closeModal();
  };
  ACT.ownerFirstStop = () => {
    const m = A.ui.modal; if (!m || m.kind !== 'ownerFirst' || !m.busy) return;
    m.token = (m.token || 0) + 1; m.busy = false; m.password = generateOwnerPassword(); m.request = 'req-' + randomHex32().slice(0, 16);
    m.availabilityError = 'Ожидание прекращено. Проверьте состояние сайта на сервере.';
    const c = A.card(m.cardId); if (c) A.ensureSite(c.id).notice = 'Ожидание прекращено. Проверьте состояние сайта и журнал.';
  };
  function finishFirstOwner(card, m) {
    const site = card.site, st = A.ensureSite(card.id);
    const origin = m.origin;
    site.configured = true; site.enabled = true; site.compatible = true; site.ready = true; site.origin = origin; site.domain = origin;
    site.lightSite = false; site.mode = 'full'; site.channel = st.chosenChannel || site.chosenChannel || site.channel || 'qa'; site.chosenChannel = site.channel;
    site.sourceFolder = !!st.sourceFolder; site.source = site.sourceFolder ? 'folder' : 'github';
    site.revision = site.revision || '2.4.0'; site.siteRevision = site.siteRevision || '2.5.0';
    site.existingLogin = m.login; site.ownerWasReset = false; site.ownerPassword = null;
    site.links = { siteUrl: origin, loginUrl: origin + '/?p=login', updateUrl: origin + '/update/' + site.channel + '/v2/manifest.json' };
    site.panel = { statusText: 'Сайт работает', https: { state: 'ready', text: st.panelHttps || 'HTTPS подтверждён · сертификат действителен', canEnable: true } };
    site.published = null; site.publishedChannel = null; site.publishedNow = null;
    site.updateCheck = { state: 'UP_TO_DATE', available: false, latest: null, errorCode: null, busy: false };
    site.pendingSync = null; site.checked = 'ещё не проверялось'; site.log = '[owner] сайт настроен, владелец создан\n';
    st.log = site.log; st.settingsDirty = false; st.page = 'summary'; st.preflight = null; st.task = null; st.notice = 'Сайт настроен. Проверьте обновления.';
    st.tab = 0; st.domainInput = origin; st.lightSite = false;
  }
  ACT.ownerFirstSubmit = () => {
    const m = A.ui.modal; if (!m || m.kind !== 'ownerFirst' || m.busy) return;
    const c = A.card(m.cardId); if (!c) return;
    m.login = String(m.login || '').trim();
    m.loginError = ownerLoginError(m.login); m.passwordError = ownerPasswordError(m.password); m.availabilityError = null; m.copyStatus = '';
    if (m.loginError || m.passwordError) return;
    if (m.login.toLowerCase() === 'admin' || A.state.flags.siteOwnerTaken) { m.availabilityError = 'Этот логин уже занят. Выберите другой.'; return; }
    const token = (m.token = (m.token || 0) + 1); const purpose = m.purpose;
    m.busy = true; M.render();
    A.after(() => {
      if (A.ui.modal !== m || m.kind !== 'ownerFirst' || m.token !== token) return;
      if (A.state.flags.siteOwnerFailOnce) {
        A.state.flags.siteOwnerFailOnce = false; m.busy = false; m.password = generateOwnerPassword(); m.request = 'req-' + randomHex32().slice(0, 16);
        m.availabilityError = 'Результат неизвестен. Проверьте состояние сайта и повторите.';
        A.ensureSite(c.id).notice = 'Результат неизвестен. Проверьте состояние сайта и журнал перед повтором.'; M.render(); return;
      }
      if (A.state.flags.siteOwnerDenyOnce) {
        A.state.flags.siteOwnerDenyOnce = false; m.busy = false; m.password = generateOwnerPassword(); m.request = 'req-' + randomHex32().slice(0, 16);
        m.availabilityError = 'Сайт не изменён: сервер отклонил создание владельца.'; M.render(); return;
      }
      finishFirstOwner(c, m); A.state.updateSource = A.state.updateSource || {};
      A.openModal({ kind: 'siteOwnerSuccess', cardId: c.id, login: m.login, password: m.password, show: false, reset: false, first: purpose === 'FIRST_SETUP', saved: false, closeWarning: false });
      A.persist(); M.render();
    }, 620);
  };
  MR.ownerFirst = () => {
    const m = A.ui.modal, origin = m.origin || 'https://'; const replacing = String(origin).replace(/^https:\/\//, '');
    let b = '<div class="fs14">' + (m.purpose === 'FIRST_SETUP' ? 'Создаём полный портал на ' + esc(origin + '/') + '. ' : 'Применяем полный режим сайта на ' + esc(origin + '/') + '. ') + 'Логин и пароль сгенерированы — их можно изменить до создания сайта.</div>';
    if (m.busy) b += '<div class="row gap8"><span class="spinner"></span><span class="fs14">' + (m.purpose === 'FIRST_SETUP' ? 'Создаём сайт и проверяем подписанный выпуск…' : 'Применяем настройки сайта…') + '</span></div>';
    b += C.tf('Логин', m.login, 'ui.modal.login', { live: true, action: 'ownerFirstEdit', disabled: m.busy, error: !!m.loginError, support: m.loginError || 'От 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание.', id: 'owner-first-login' });
    b += C.tf('Пароль', m.password, 'ui.modal.password', { live: true, action: 'ownerFirstEdit', disabled: m.busy, password: !m.show, error: !!m.passwordError, support: m.passwordError || 'От 12 до 72 байт. Пароль не попадёт в журнал, трекер и команды и не сохраняется в приложении.', id: 'owner-first-password' });
    b += '<div class="row wrap gap4"><button type="button" class="textbtn" data-act="ownerFirstToggleShow">' + (m.show ? 'Скрыть пароль' : 'Показать пароль') + '</button><button type="button" class="textbtn" data-act="ownerFirstCopy">Копировать пароль</button></div>';
    if (m.copyStatus) b += '<div class="fs12 muted">' + esc(m.copyStatus) + '</div>';
    if (m.availabilityError) b += '<div class="error-text fs14">' + esc(m.availabilityError) + '</div>';
    b += '<div class="fs12 muted">Нажмите «Назад» или «Отмена», чтобы отменить: сервер не изменится.</div>';
    const label = m.purpose === 'FIRST_SETUP' ? (m.fromReplace ? 'Заменить сайт MIGA' : 'Создать сайт') : 'Применить';
    return C.dialog('Первый владелец сайта', b, C.textbtn(m.busy ? 'Прекратить ожидание' : 'Отмена', m.busy ? 'ownerFirstStop' : 'ownerFirstCancel') + (m.busy ? '' : C.btn(label, 'ownerFirstSubmit', {}, { cls: 'filled' })), { cls: 'wide' });
  };
  ACT.siteOwnerWarnClose = () => { const m = A.ui.modal; if (m && m.kind === 'siteOwnerSuccess') { m.closeWarning = true; return; } A.closeModal(); };
  ACT.siteOwnerStay = () => { if (A.ui.modal) A.ui.modal.closeWarning = false; };
  ACT.siteOwnerForceClose = () => {
    const m = A.ui.modal; if (m && m.cardId) { const c = A.card(m.cardId), st = c ? A.ensureSite(c.id) : null; if (st) { st.notice = 'Пароль больше не показывается. Получите доступ заново.'; st.tab = 2; } }
    A.closeModal();
  };
  MR.siteOwnerSuccess = () => {
    const m = A.ui.modal, c = A.card(m.cardId), site = c ? c.site : null;
    if (m.closeWarning) return C.dialog('Пароль не сохранён', '<div>Пароль ещё не сохранён. Закрыть без сохранения? После закрытия пароль больше не покажем.</div>', C.btn('Остаться', 'siteOwnerStay', {}, { cls: 'filled' }) + C.textbtn('Закрыть без сохранения', 'siteOwnerForceClose'), { cls: 'wide' });
    return C.dialog(m.reset ? 'Новый пароль владельца' : 'Владелец сайта создан', '<div class="fs14 semibold">' + (m.reset ? 'Пароль владельца изменён. Старый пароль больше не действует.' : 'Сайт создан. Войдите в личный кабинет владельца.') + '</div><div class="fs12">Сохраните данные сейчас. После закрытия пароль больше не покажем.</div><div class="fs12 muted">Адрес входа</div><div class="fs14 break">' + esc(site && site.links.loginUrl || '—') + '</div><div class="fs12 muted">Логин</div><div class="fs14 semibold">' + esc(m.login) + '</div><div class="fs12 muted">Пароль</div><div class="fs14 mono">' + esc(m.show ? m.password : '••••••••••••') + '</div><div class="row wrap gap4"><button type="button" class="textbtn" data-act="siteOwnerShow2">' + (m.show ? 'Скрыть пароль' : 'Показать пароль') + '</button><button type="button" class="textbtn" data-act="siteOwnerCopyPass">Копировать пароль</button></div>' + (m.reset ? '<div class="fs12">Двухфакторная проверка (2FA) сохраняется.</div>' : '') + '<div class="fs12 muted">Для повторного применения этого сайта пароль не запрашивается.</div>', C.textbtn('Войти на сайт', 'siteOwnerOpenLogin') + C.btn('Данные сохранены', 'siteOwnerSaved', {}, { cls: 'filled' }), { cls: 'wide' });
  };
  ACT.siteOwnerResetDo = () => {
    const m = A.ui.modal; if (!m) return; const login = String(m.login || '').trim(), pass = String(m.password || '');
    if (ownerLoginError(login)) { m.error = ownerLoginError(login); return; } if (ownerPasswordError(pass)) { m.error = ownerPasswordError(pass); return; }
    const c = selectedCard(); if (!c) return; c.site.existingLogin = login; c.site.ownerPassword = pass; c.site.ownerWasReset = true;
    A.closeModal(); A.openModal({ kind: 'siteOwnerSuccess', login, password: pass, show: false, reset: true, first: false, cardId: c.id, saved: false, closeWarning: false });
  };

  function addSiteLog(site, st, line) { site.log = line + '\n' + String(site.log || ''); if (st) st.log = site.log; }
  ACT.siteSyncOpen = (d) => { const c = A.card(d.cardId) || selectedCard(); if (!c) return; A.openModal({ kind: 'siteSync', cardId: c.id }); };
  MR.siteSync = () => { const m = A.ui.modal, c = A.card(m.cardId), s = c.site; return C.dialog('Синхронизировать зеркало?', '<div class="pre">' + esc('Обновить зеркало ' + s.origin + ' с официального источника? Канал ' + (s.channel || 'qa').toUpperCase() + '.\n\nСайт, локальный клиент и VPN не изменятся.') + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Синхронизировать', 'siteSyncDo'), { cls: 'wide' }); };
  ACT.siteSyncDo = () => {
    const m = A.ui.modal, c = A.card(m.cardId); if (!c) return; A.closeModal(); const st = A.ensureSite(c.id), site = c.site; if (st.task) return;
    st.task = 'sync'; st.notice = ''; M.render();
    A.after(() => {
      if (!A.ui.siteOpen || A.ui.sshVpsId !== c.id && A.ui.sshVpsId !== 'profile:' + (cardProfiles(c)[0] || {}).id) { /* tab may be closed; keep server-side outcome */ }
      if (st.task !== 'sync') return; st.task = null;
      const id = randomHex32(), op = id.slice(0, 8) + '-' + id.slice(8, 12) + '-' + id.slice(12, 16) + '-' + id.slice(16, 20) + '-' + id.slice(20);
      if (A.state.flags.siteSyncUnknownOnce || A.state.flags.siteSyncBusyOnce) {
        const unknown = !!A.state.flags.siteSyncUnknownOnce; A.state.flags.siteSyncUnknownOnce = false; A.state.flags.siteSyncBusyOnce = false;
        site.pendingSync = { id, operationId: op, unknown, busy: !unknown, legacy: false, channel: site.channel || 'qa' };
        st.notice = unknown ? 'Результат неизвестен. Проверьте журнал сайта.' : 'Сервер занят: синхронизация ещё выполняется. Проверьте результат позже.';
        addSiteLog(site, st, '[sync] запрос ' + id.slice(0, 12) + '… · ' + (unknown ? 'результат не подтверждён' : 'сервер занят'));
      } else if (A.state.flags.siteSyncFailOnce) {
        A.state.flags.siteSyncFailOnce = false; site.pendingSync = null; st.notice = 'Синхронизация не удалась. Проверьте журнал сайта.'; addSiteLog(site, st, '[sync] ошибка: сервер подтвердил отказ');
      } else if (A.state.flags.siteSyncNotStartedOnce) {
        A.state.flags.siteSyncNotStartedOnce = false; site.pendingSync = null; st.notice = 'Синхронизация не запускалась. Новый запуск требует подтверждения.'; addSiteLog(site, st, '[sync] действие не запускалось');
      } else {
        site.pendingSync = null; st.notice = 'Синхронизация подтверждена.'; site.checked = 'сегодня, ' + model.formatters.clock(model.nowSec()); addSiteLog(site, st, '[sync] зеркало обновлено и подтверждено');
      }
      A.persist(); M.render();
    }, 520);
  };
  function siteRecoverErrorText(code) { return lifecycleMessage(code); }
  ACT.siteRecover = (d) => {
    const c = A.card(d.cardId) || selectedCard(); if (!c) return; const st = A.ensureSite(c.id), site = c.site; if (st.task || !site.pendingSync || site.pendingSync.legacy) return;
    st.task = 'recover'; st.notice = ''; M.render();
    A.after(() => {
      if (st.task !== 'recover') return; st.task = null; const pend = site.pendingSync; if (!pend) { M.render(); return; }
      if (A.state.flags.siteRecoverError) {
        A.state.flags.siteRecoverError = false; site.pendingSync = null; const msg = siteRecoverErrorText('foreign_files'); st.notice = msg; site.lastError = msg; addSiteLog(site, st, '[recover] ' + msg);
      } else if (A.state.flags.siteRecoverBusyOnce) {
        A.state.flags.siteRecoverBusyOnce = false; pend.unknown = false; pend.busy = true; st.notice = 'Сервер занят: действие ещё выполняется. Проверьте результат позже.'; addSiteLog(site, st, '[recover] сервер занят');
      } else if (A.state.flags.siteRecoverUnknownOnce) {
        A.state.flags.siteRecoverUnknownOnce = false; pend.unknown = true; pend.busy = false; st.notice = 'Результат неизвестен. Проверьте журнал сайта.'; addSiteLog(site, st, '[recover] результат снова не подтверждён');
      } else if (A.state.flags.siteRecoverFailOnce) {
        A.state.flags.siteRecoverFailOnce = false; site.pendingSync = null; st.notice = 'Синхронизация не удалась. Проверьте журнал сайта.'; addSiteLog(site, st, '[recover] сервер подтвердил ошибку');
      } else if (A.state.flags.siteRecoverNotStartedOnce) {
        A.state.flags.siteRecoverNotStartedOnce = false; site.pendingSync = null; st.notice = 'Синхронизация не запускалась. Новый запуск требует подтверждения.'; addSiteLog(site, st, '[recover] действие не запускалось');
      } else {
        site.pendingSync = null; st.notice = 'Синхронизация подтверждена.'; site.checked = 'сегодня, ' + model.formatters.clock(model.nowSec()); addSiteLog(site, st, '[recover] результат подтверждён');
      }
      A.persist(); M.render();
    }, 520);
  };
  ACT.siteAckOpen = (d) => { const c = A.card(d.cardId) || selectedCard(); if (!c) return; const site = c.site, st = A.ensureSite(c.id); if (!site.pendingSync || !(site.pendingSync.legacy || site.pendingSync.unknown) || !String(st.log || site.log || '').trim()) return; A.openModal({ kind: 'siteAck', cardId: c.id }); };
  MR.siteAck = () => C.dialog('Завершить проверку синхронизации?', '<div>Результат остался неизвестным. Снять блокировку повтора после проверки журнала? MIGA не будет запускать синхронизацию повторно.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Завершить проверку', 'siteAckDo'), { cls: 'wide' });
  ACT.siteAckDo = () => {
    const m = A.ui.modal, c = A.card(m.cardId); if (!c) return; A.closeModal(); const site = c.site, st = A.ensureSite(c.id), pend = site.pendingSync; if (!pend || !(pend.legacy || pend.unknown)) return;
    site.pendingSync = null; st.notice = 'Проверка завершена. Новая синхронизация не запускалась.'; addSiteLog(site, st, '[recover] проверка завершена без повтора'); A.persist();
  };

  // Multi-endpoint SSH and per-endpoint credentials.
  ACT.vpsPickEndpoint = (d) => {
    const c = selectedCard(); if (!c) return; const ep = c.ssh.find((x) => x.id === d.id); if (!ep) return;
    c.activeEndpointId = ep.id; c.ssh.forEach((x) => { x.connected = x === ep && !!x.verified; });
    if (ep.connected) { c.route = 'ssh'; c.connected = true; } else if (c.route === 'ssh') { c.route = null; c.connected = c.route === 'miga'; }
    A.persist();
  };
  ACT.vpsSshLoginOpen = (d) => {
    const c = A.card(d.id); if (!c) return; const ep = activeEndpoint(c), adding = !!d.adding;
    A.openModal({ kind: 'sshLogin', cardId: c.id, login: adding ? 'ops' : (ep && ep.user) || 'root', port: adding ? '2222' : String((ep && ep.port) || 22), password: '', error: '', fingerprint: null, remember: !adding && !!ep?.passwordSaved, endpointNew: adding, endpointId: adding ? null : (ep && ep.id) || null });
  };
  ACT.vpsAddSshEndpointOpen = () => { const c = selectedCard(); if (!c) return; ACT.vpsSshLoginOpen({ id: c.id, adding: 1 }); };
  ACT.sshLoginSubmit = () => {
    const m = A.ui.modal, c = A.card(m.cardId); if (!c) return;
    const login = String(m.login || '').trim(), port = Number(m.port);
    const saved = c.ssh.find((e) => e.id === m.endpointId && e.user === login && e.port === port && e.passwordSaved);
    if (!/^[a-zA-Z0-9._-]{1,64}$/.test(login) || !Number.isInteger(port) || port < 1 || port > 65535 || !m.password && !saved) { m.error = 'Проверьте логин, порт и пароль SSH'; return; }
    if (!m.fingerprint) { m.fingerprint = 'SHA256:demo-' + Math.abs((login + m.port + c.id).split('').reduce((a, ch) => a * 31 + ch.charCodeAt(0) | 0, 7)).toString(16) + 'a9e1'; return; }
    if (c.ssh.some((e) => e.id !== m.endpointId && e.user === login && e.port === port)) { m.error = 'Такое подключение уже есть'; return; }
    if (A.state.flags.administrationWriteFail) { m.error = 'Не удалось сохранить данные SSH. Проверьте хранилище администрирования.'; return; }
    let ep = m.endpointId ? c.ssh.find((e) => e.id === m.endpointId) : null;
    if (!ep) { ep = { id: 'ssh-' + model.rand('new'), name: c.name + ' · ' + (m.endpointNew ? 'SSH ' + (c.ssh.length + 1) : 'SSH'), user: login, host: c.address, port, pin: m.fingerprint, verified: true, connected: true, passwordSaved: !!m.remember }; c.ssh.push(ep); }
    else { ep.user = login; ep.port = port; ep.pin = ep.pin || m.fingerprint; ep.verified = true; ep.passwordSaved = !!m.remember; }
    c.ssh.forEach((x) => { x.connected = x === ep; }); c.activeEndpointId = ep.id; c.route = 'ssh'; c.connected = true; if (!c.serviceVersion) c.serviceActive = false; A.closeModal(); A.persist();
  };
  ACT.vpsCredentialsOpen = (d) => {
    const c = A.card(d.id); if (!c) return;
    const ep = activeEndpoint(c);
    A.openModal({ kind: 'vpsCredentials', cardId: c.id, endpointId: ep?.id || null, before: ep ? model.clone(ep) : null,
      login: ep?.user || 'root', port: String(ep?.port || 22), password: '', keep: !!ep?.passwordSaved, error: '' });
  };
  ACT.vpsCredentialsSave = () => {
    const m = A.ui.modal, c = A.card(m.cardId); if (!c) return; const login = String(m.login || '').trim(); const ep = m.endpointId ? c.ssh.find((e) => e.id === m.endpointId) : null;
    if (!/^[a-zA-Z0-9._-]{1,64}$/.test(login) || !Number.isInteger(Number(m.port)) || Number(m.port) < 1 || Number(m.port) > 65535) { m.error = 'Проверьте логин, порт и доступ к защищённому хранилищу устройства.'; return; }
    if (A.state.flags.administrationWriteFail || !model.same(m.before, ep)) {
      m.error = 'Не удалось сохранить данные SSH. Проверьте хранилище администрирования.'; return;
    }
    const changed = !!ep && ep.user !== login;
    const keepPassword = !!m.keep && (!!m.password || !!ep?.passwordSaved && !changed);
    const updated = { ...(ep || { id: 'ssh-' + model.rand('new'), name: c.name + ' · SSH', host: c.address, pin: '', verified: false, connected: false }),
      user: login, port: Number(m.port), passwordSaved: keepPassword };
    if (changed) updated.connected = false;
    c.ssh = ep ? c.ssh.map((row) => row.id === ep.id ? updated : row) : [...c.ssh, updated];
    if (changed && c.route === 'ssh' && !c.ssh.some((row) => row.connected)) { c.route = null; c.connected = false; }
    A.closeModal(); A.toast(changed ? 'Логин изменён. Подключитесь по SSH заново.' : 'Реквизиты SSH сохранены');
  };

  function lifecycleStateLabel(state) { return ({ UNKNOWN: 'результат неизвестен', BUSY: 'сервер занят', FAILED: 'сервер подтвердил ошибку', NOT_STARTED: 'действие не запускалось' }[state] || 'ожидает подтверждения'); }
  function lifecycleMessage(code) {
    const map = {
      identity_changed: 'Ключ VPS изменился. Проверьте сервер.', root_required: 'Для действия со службой нужны права root через SSH.',
      forwarding: 'Удаление выполнено частично. Не удалось восстановить сетевые настройки VPS.', pending_ports: 'Дождитесь завершения смены управляющих портов.',
      changed: 'Состав установки изменился. Откройте новый план удаления.', busy: 'На сервере уже выполняется действие со службой.', service_transition: 'На сервере уже выполняется действие со службой.',
      foreign_files: 'На VPS обнаружены изменения штатной установки. Проверьте состав службы.', foreign_unit: 'На VPS обнаружены изменения штатной установки. Проверьте состав службы.',
      foreign_process: 'На VPS обнаружены изменения штатной установки. Проверьте состав службы.', foreign_firewall: 'На VPS обнаружены изменения штатной установки. Проверьте состав службы.', persistent_firewall: 'На VPS обнаружены изменения штатной установки. Проверьте состав службы.'
    };
    return map[code] || 'Не удалось подтвердить штатную установку MIGA.';
  }
  function applyLifecycleOutcome(card, action) {
    const ad = adminState(card.id);
    if (action === 'stop') { card.serviceActive = false; if (card.route === 'miga') { card.route = null; card.connected = false; } card.serviceStopped = true; ad.details = 'Служба остановлена'; return; }
    if (action === 'start' || action === 'restart') {
      card.serviceActive = true; card.serviceStopped = false;
      ad.details = action === 'start' ? 'Служба запущена' : 'Перезапуск службы подтверждён';
      if (action === 'restart') ad.restartPending = false;
      return;
    }
    if (action === 'update' || action === 'reinstall') {
      const wasLegacy = !!card.legacy;
      card.serviceActive = true; card.serviceStopped = false; card.serviceVersion = KIT_VERSION;
      card.legacy = false; card.supportsBundle = true;
      if (A.state.admins[card.id] && A.state.admins[card.id].vpn) A.state.admins[card.id].vpn.version = KIT_VERSION;
      if (wasLegacy) card.capabilities = { ports: true, udpPort: true, udpReport: true, adminClaim: true, expiry: true, vpnControl: true, vpnUpdate: true, restart: true, siteStatus: true, siteTransfer: true, removalPreview: true, removalReceipt: true };
      ad.details = action === 'update' ? 'Служба обновлена' : 'Служба переустановлена с сохранением данных';
      return;
    }
    if (action === 'remove-full') {
      const hiddenIds = cardProfiles(card).filter((p) => p.hiddenFromRoutes).map((p) => p.id);
      card.serviceVersion = ''; card.serviceActive = false; card.serviceStopped = true; card.route = null; card.connected = false; card.grantIds = [];
      A.state.settings.profiles = A.state.settings.profiles.filter((p) => !hiddenIds.includes(p.id));
      ad.details = 'MIGA полностью удалена с VPS';
    }
  }
  function beginLifecycle(card, action) {
    const ad = adminState(card.id), ep = activeEndpoint(card);
    if (A.state.flags.vpsOutcomeUnknownOnce || A.state.flags.vpsOutcomeBusyOnce) {
      const unknown = !!A.state.flags.vpsOutcomeUnknownOnce; A.state.flags.vpsOutcomeUnknownOnce = false; A.state.flags.vpsOutcomeBusyOnce = false;
      A.state.lifecycle[card.id] = { id: 'lc-' + randomHex32().slice(0, 8), endpointId: ep ? ep.id : 'ssh', action, state: unknown ? 'UNKNOWN' : 'BUSY', code: '', createdAt: model.nowSec() };
      ad.details = unknown ? 'Действие не подтверждено. Проверьте исход перед повтором.' : 'Сервер занят: действие ещё выполняется. Проверьте исход позднее.';
      A.persist(); return;
    }
    if (A.state.flags.vpsOutcomeFailedOnce) { A.state.flags.vpsOutcomeFailedOnce = false; ad.details = 'Сервер подтвердил ошибку действия. Состояние службы проверено.'; return; }
    if (A.state.flags.vpsOutcomeNotStartedOnce) { A.state.flags.vpsOutcomeNotStartedOnce = false; ad.details = 'Сервер подтвердил, что действие не запускалось.'; return; }
    if (A.state.flags.vpsOutcomeCandidateFailedOnce) { A.state.flags.vpsOutcomeCandidateFailedOnce = false; ad.details = 'Комплект MIGA не прошёл проверку на VPS. Проверьте целостность пакета и совместимость с Linux x86-64. Службу не останавливали.'; return; }
    applyLifecycleOutcome(card, action); A.persist();
  }
  ACT.vpsServiceOpen = (d) => {
    const c = selectedCard(); if (!c) return; const ad = adminState(c.id), a = accessFor(c);
    if (A.state.lifecycle[c.id]) { A.toast('Сначала получите результат предыдущего действия со службой.'); return; }
    if (d.action === 'update' && a.legacy && !legacyUpdateAvailable(c, a)) { ad.details = c.serviceActive === false ? 'Состояние службы изменилось. Повторите проверку.' : 'Более новая версия службы недоступна. Повторите проверку.'; M.render(); return; }
    A.openModal({ kind: 'vpsServiceAction', action: d.action, cardId: c.id, reviewed: false, consent: false });
  };
  ACT.vpsFullRemoveOpen = () => { const c = selectedCard(); if (!c) return; if (A.state.lifecycle[c.id]) { A.toast('Сначала получите результат предыдущего действия со службой.'); return; } A.openModal({ kind: 'vpsServiceAction', action: 'remove-full', cardId: c.id, reviewed: false, consent: false }); };
  ACT.vpsRestartConfirm = () => { const c = selectedCard(); if (!c) return; if (A.state.lifecycle[c.id]) { A.toast('Сначала получите результат предыдущего действия со службой.'); return; } A.openModal({ kind: 'vpsRestart' }); };
  ACT.vpsServiceConfirm = () => {
    const m = A.ui.modal, c = A.card(m.cardId); if (!c) return;
    if (m.action === 'remove-full' && !m.reviewed) { m.reviewed = true; return; }
    if (m.action === 'remove-full' && !m.consent) return;
    const action = m.action; A.closeModal(); beginLifecycle(c, action);
  };
  ACT.vpsRecoverLifecycle = () => {
    const c = selectedCard(); if (!c) return; const att = A.state.lifecycle[c.id]; if (!att) return; const ad = adminState(c.id);
    if (A.state.flags.vpsRecoverError) { A.state.flags.vpsRecoverError = false; delete A.state.lifecycle[c.id]; ad.details = lifecycleMessage('foreign_files'); A.toast(ad.details); return; }
    if (A.state.flags.vpsRecoverBusyOnce) { A.state.flags.vpsRecoverBusyOnce = false; att.state = 'BUSY'; ad.details = 'Действие ещё выполняется. Проверьте исход позднее.'; return; }
    if (A.state.flags.vpsRecoverUnknownOnce) { A.state.flags.vpsRecoverUnknownOnce = false; att.state = 'UNKNOWN'; ad.details = 'Результат неизвестен. Проверьте журнал VPS перед повтором.'; return; }
    if (A.state.flags.vpsRecoverFailOnce) { A.state.flags.vpsRecoverFailOnce = false; delete A.state.lifecycle[c.id]; ad.details = 'Сервер подтвердил ошибку действия. Состояние службы проверено.'; return; }
    if (A.state.flags.vpsRecoverNotStartedOnce) { A.state.flags.vpsRecoverNotStartedOnce = false; delete A.state.lifecycle[c.id]; ad.details = 'Сервер подтвердил, что действие не запускалось.'; return; }
    delete A.state.lifecycle[c.id]; applyLifecycleOutcome(c, att.action); A.persist();
  };

  // Server-side failure branches. A QA-selected code is consumed once; the
  // command must then leave the visible configuration untouched and be
  // repeatable. Texts are copied from ServerAdministration.kt adminMessage().
  function adminErrorText(code) {
    const map = {
      permission_denied: 'Для управления нужна действующая роль администратора сервера.',
      client_not_found: 'Приглашение больше недоступно. Обновите список приглашений.', client_revoked: 'Приглашение больше недоступно. Обновите список приглашений.',
      revision_conflict: 'Данные на сервере изменились. Обновите их перед повторным редактированием.',
      session_not_ready: 'Дождитесь активного VPN-сеанса для выбранного сервера.', session_changed: 'Дождитесь активного VPN-сеанса для выбранного сервера.', profile_not_configured: 'Дождитесь активного VPN-сеанса для выбранного сервера.',
      session_admin_unsupported: 'Для этой команды нужна поддержка администрирования в текущем сеансе.', invalid_request: 'Для этой команды нужна поддержка администрирования в текущем сеансе.',
      admin_retry_mismatch: 'Исход предыдущей команды неизвестен. Для повтора восстановите её исходный канал, учётную запись и параметры.',
      admin_route_unavailable: 'Дождитесь подтверждения доступа через текущий канал.', admin_route_changed: 'Дождитесь подтверждения доступа через текущий канал.',
      identity_changed: 'Ключ сервера изменился. Проверьте VPS.', server_not_running: 'Служба MIGA остановлена.',
      admin_response_unavailable: 'Служба недоступна по текущему каналу.', admin_connection_unavailable: 'Служба недоступна по текущему каналу.', admin_send_failed: 'Служба недоступна по текущему каналу.',
      admin_path_mtu_too_small: 'Текущий MTU слишком мал для запроса управления.', admin_payload_too_large: 'Текущий MTU слишком мал для запроса управления.',
      physical_network_unavailable: 'Нет доступной физической сети для проверки UDP.', admin_timeout: 'Сервер не подтвердил результат команды.', operation_outcome_unknown: 'Сервер не подтвердил результат команды.',
      invalid_dns_server: 'Введите IPv4-адрес сервера DNS.', pending_claim_revoke_required: 'Отзовите приглашение до активации и выдайте новое для VPN.',
      admin_requires_new_invitation: 'Выдайте отдельное одноразовое приглашение администратора.', admin_claim_required: 'Для одноразового приглашения администратора обновите сервер MIGA.',
      invalid_invitation_name: 'Введите имя приглашения длиной до 256 байт.', invalid_expiry: 'Проверьте срок приглашения. Укажите целое положительное число дней.', invalid_limit: 'Проверьте лимит подключений.',
      probe_busy: 'Сервер выполняет другие проверки. Повторите позже.', probe_port_unavailable: 'Нет доступного порта. Выберите другой порт или диапазон.', probe_no_port: 'Нет доступного порта. Выберите другой порт или диапазон.',
      invalid_probe_range: 'Укажите один порт или диапазон от 1024 до 65535.', probe_expired: 'Время проверки UDP истекло. Запустите её снова.',
      dns_apply_failed: 'Сервер не подтвердил применение DNS. Обновите состояние службы.', dns_reconcile_pending: 'Сервер не подтвердил применение DNS. Обновите состояние службы.',
      invalid_control_range: 'Введите диапазон портов от 1024 до 65535.', control_ports_too_narrow: 'Новый диапазон должен содержать минимум три порта UDP.', control_ports_unchanged: 'Этот диапазон уже действует.',
      control_ports_busy: 'На сервере уже выполняется изменение конфигурации.', settings_update_busy: 'На сервере уже выполняется изменение конфигурации.',
      control_port_occupied: 'Один из портов занят или недоступен.', control_port_unavailable: 'Один из портов занят или недоступен.', control_ports_session_reserve: 'Недостаточно свободных портов для рабочих сеансов.',
      control_ports_entry_unavailable: 'Сервер не смог подготовить проверку нового входа.', control_ports_check_failed: 'Сервер не смог подготовить проверку нового входа.',
      control_ports_operation_not_found: 'Обновите состояние. Пакет операции пока недоступен.', control_ports_update_unavailable: 'Обновите состояние. Пакет операции пока недоступен.',
      response_too_large: 'Текущий маршрут не позволяет получить ответ управления. Выберите сеть с большим MTU.'
    };
    return map[code] || 'Команда управления не выполнена.';
  }
  function takeServerError() { const code = String(A.state.flags.serverErrorNext || ''); if (code) { A.state.flags.serverErrorNext = ''; return code; } return ''; }
})(window);
