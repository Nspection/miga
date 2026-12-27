/* Tunnel, primary server, server list/details, settings, diagnostics, about. */
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, { esc, formatters: fmt } = M.model;
  const S = M.screens = M.screens || {}, ACT = M.actions = M.actions || {}, MR = M.modalRenderers = M.modalRenderers || {};
  const model = M.model;

  S.updateNotice = function () {
    const u = A.state.update;
    if (u.stage === 'AVAILABLE' && u.release && !u.dismissed && !A.ui.exitPrompt && !A.ui.splitPrompt && !A.ui.conflictPrompt) {
      return '<div class="notice-card"><div class="row gap8"><div class="grow"><div class="notice-title">Доступна MIGA ' + esc(u.release.versionName) + '</div><div class="fs12 muted">' + esc(fmt.mb(u.release.size)) + ' · ' + esc(fmt.dateRu(u.release.date)) + '</div></div>' + C.iconbtn('close', 'bannerLater', {}, { aria: 'Закрыть предложение обновления', size: 18 }) + '</div><div class="row gap4" style="padding-left:36px"><button type="button" class="btn filled small" data-act="bannerInstall">Установить</button><button type="button" class="textbtn small" data-act="bannerLater">Позже</button></div></div>';
    }
    return '';
  };

  S.autoRestoreNotice = function () {
    const s = A.state, phase = s.status.phase;
    const reason = model.autoRestoreReason(s);
    if (!reason || model.tunnelOn(phase) || A.ui.exitPrompt || A.ui.splitPrompt || A.ui.conflictPrompt) return '';
    const spec = model.AUTO_RESTORE_REASONS[reason];
    if (!spec) return '';
    const busy = A.ui.applying || ['PREPARING', 'STARTING', 'STOPPING'].includes(phase);
    const buttons = spec.actions.map((kind) => {
      if (kind === 'servers') return '<button type="button" class="btn filled small" data-act="autoRestoreGoServers"' + (A.ui.applying ? ' disabled' : '') + '>К серверам</button>';
      if (kind === 'routes') return '<button type="button" class="btn filled small" data-act="autoRestoreGoRoutes"' + (A.ui.applying ? ' disabled' : '') + '>К маршрутам</button>';
      if (kind === 'enable') return '<button type="button" class="btn filled small" data-act="autoRestoreEnableVpn"' + (busy ? ' disabled' : '') + '>Включить VPN</button>';
      if (kind === 'vpnSettings') return '<button type="button" class="btn outlined small" data-act="openSystemVpnSettings"' + (A.ui.applying ? ' disabled' : '') + '>Настройки VPN</button>';
      return '<button type="button" class="textbtn small" data-act="dismissAutoRestoreFailure">Скрыть</button>';
    }).join('');
    return '<div class="notice-card restore-failure-card" role="region" aria-label="VPN не восстановился после перезагрузки" data-testid="auto-restore-failure-card" data-reason="' + esc(reason) + '">' +
      '<div class="row gap8" style="align-items:flex-start"><span class="restore-failure-icon" aria-hidden="true">' + C.icon('warn', 20) + '</span>' +
      '<div class="grow stack gap4"><div class="notice-title">VPN не восстановился после перезагрузки</div><div class="fs13 restore-failure-body">' + esc(spec.message) + '</div></div></div>' +
      '<div class="row wrap restore-failure-actions">' + buttons + '</div></div>';
  };

  function serverStateText(profile) {
    if (!profile.enabled) return 'Отключён';
    if (profile.requiresInvitation) return 'Требуется приглашение miga2';
    const srv = A.state.status.servers[profile.id];
    if (srv && srv.refusalReason) return model.busyDescription(srv.refusalReason, srv.retryAfterMs);
    if (srv && srv.noResponse) return 'Нет ответа на отправленный трафик';
    if (srv && srv.state === 'CONNECTING') return 'Подключение…';
    if (srv && srv.state === 'RUNNING' && srv.stats.lastReplyMillis > 0) return 'Подключён';
    if (srv) return model.connectionLabel(srv.state);
    return 'Активный';
  }
  function canManageProfile(profile) {
    return !profile.requiresInvitation && !!A.state.cards.find((c) => c.grantIds.includes(profile.id));
  }

  // ------------------------------- TUNNEL ---------------------------------
  S.tunnel = function () {
    const s = A.state, st = s.status, phase = st.phase;
    const on = model.tunnelOn(phase), off = phase === 'IDLE' || phase === 'STOPPED';
    const confirmed = phase === 'REPLIED' || phase === 'PARTIAL' || phase === 'LEGACY_REPLY';
    const waiting = phase === 'PREPARING' || phase === 'STARTING', stopping = phase === 'STOPPING';
    const label = stopping ? 'Останавливаем' : waiting ? 'Отменить' : on ? 'Отключиться' : 'Подключиться';
    const saved = s.settings, routeProfiles = model.routeProfiles(saved);
    const applied = s.appliedSettings;
    const shown = applied || saved;
    const incompatible = model.activePhase(phase) && Object.values(st.servers).some((x) => x.revision === -1);
    const changedProtocol = incompatible && saved.protocolLimit !== 'V30';
    let inner = '';
    inner += C.header('MIGA', { settings: true });
    inner += S.updateNotice();
    inner += S.autoRestoreNotice();
    if (incompatible && !changedProtocol) {
      inner += '<div class="fs14">Сервер не поддерживает 3.0. В настройках выберите «Автоматически» и подключитесь снова.</div>' + C.textbtn('Открыть настройки', 'openSettingsForProtocol');
    }
    let center = '';
    if (!on && !waiting && !stopping && routeProfiles.length === 0) {
      center += C.btn('Добавить сервер', 'addConnection', {}, { cls: 'variant-btn', disabled: A.ui.applying });
    } else {
      center += '<button type="button" class="tunnel-circle ' + (confirmed ? 'confirmed ' : '') + (off ? 'off' : '') + '" data-act="tunnelButton" aria-label="' + esc(label) + '"' + ((stopping || A.ui.applying) ? ' disabled' : '') + '>' + C.icon('tunnel', 30) + '<span class="tunnel-label">' + esc(label) + '</span></button>';
    }
    let statusText;
    if (A.ui.applying) statusText = 'Применяем изменения…';
    else if (phase === 'REPLIED') statusText = applied.full.enabled === false ? 'Подключено · Трафик по правилам' : (applied ? (model.primaryProfile(applied) ? 'Подключено · ' + model.primaryProfile(applied).name : 'Ответ сервера подтверждён') : 'Ответ сервера подтверждён');
    else if (phase === 'RUNNING') {
      if (changedProtocol) statusText = 'Настройка сохранена. Отключитесь и подключитесь снова.';
      else if (incompatible) statusText = 'Версия протокола не поддерживается';
      else if (Object.keys(st.servers).length > 1) statusText = 'Подключение · ' + st.readyCount + ' из ' + Object.keys(st.servers).length;
      else statusText = 'Ожидаем ответа сервера';
    } else statusText = model.statusPhaseLabel(phase);
    center += '<div class="tunnel-status fs14 muted">' + esc(statusText) + '</div>';
    if (saved.profiles.some((p) => p.requiresInvitation)) center += '<div class="fs14 center">Правила приложений, IP и доменов сохранены. Для подключения к профилю без доступа добавьте действующее приглашение miga2.</div>';
    if (routeProfiles.length === 0) {
      center += '<div class="compose-body">Добавьте приглашение MIGA, чтобы подключиться к VPN.</div>';
    } else {
      const rl = model.routingLabel(saved), primary = model.primaryProfile(saved);
      const editable = !A.ui.applying && (!model.editsLocked(phase) || model.tunnelOn(phase));
      const canPick = routeProfiles.length > 0 && model.enabledVpnProfiles(saved).length > 1;
      const payload = 'Маршрутизация: ' + rl.title + ' · ' + rl.detail;
      center += '<div class="home-routing stack gap4">' + C.variantPanel(C.variantRow({ label: esc(rl.title), detail: esc(rl.detail), leadingIcon: 'servers', act: canPick ? 'openPrimary' : null, disabled: !editable, data: {} })) +
        '<div class="split-row"><span class="split-label">Раздельное туннелирование</span>' + C.switchHtml(!saved.full.enabled, 'toggleSplit', {}, { disabled: !(editable && primary), aria: 'Раздельное туннелирование' }) + '</div></div>';
    }
    if (A.applyAction()) center += '<div class="divider"></div>' + S.applyControls();
    if (A.ui.applyError) center += '<div class="error-text fs14">' + esc(A.ui.applyError) + '</div>';
    if (A.ui.applying) center += '<div class="progress indeterminate"><i></i></div>';
    if (shown && model.enabledVpnProfiles(shown).length > 0 && !shown.full.enabled) center += C.textbtn('Выбрать, что направить через VPN', 'goRoutes');
    if (shown.full.enabled) center += '<div class="full-scope fs14">Публичный IPv4 TCP/UDP и системный DNS идут через сервер. Публичный IPv6 идёт через сервер при его поддержке. Иначе IPv6 для трафика через VPN блокируется. Локальная сеть и локальный DNS доступны напрямую. При обрыве туннельный трафик блокируется.</div>';
    return '<div class="tunnel-page">' + inner + '<div class="scroll tunnel-center">' + center + '</div></div>';
  };

  S.primary = function () {
    const s = A.state.settings, editable = !A.ui.applying && (!model.editsLocked(A.state.status.phase) || model.tunnelOn(A.state.status.phase)), active = model.enabledVpnProfiles(s), primary = model.primaryProfile(s);
    let list;
    if (!active.length) list = '<div class="fs14">Нет активных серверов с приглашением</div>';
    else list = C.variantPanel(active.map((p, i) => (i ? C.divider : '') + '<button type="button" class="variant-row" data-act="choosePrimary" data-id="' + esc(p.id) + '" ' + (!editable ? 'disabled' : '') + ' style="min-height:54px;padding:8px 12px">' + C.icon('servers', 24) + '<span class="grow stack"><span class="fs14 semibold">' + esc(p.name) + '</span><span class="fs12 muted">' + esc(p.address) + '</span></span>' + C.radioHtml(primary && primary.id === p.id, 'noop', {}, { disabled: !editable }) + '</button>').join(''));
    return '<div class="scroll"><div class="page-pad">' + C.header('Основной сервер', { back: true }) + S.updateNotice() + '<div class="stack gap10">' + list + '</div></div></div>';
  };

  // ------------------------------- SERVERS --------------------------------
  S.servers = function () {
    const s = A.state, saved = s.settings, profiles = model.routeProfiles(saved);
    let rows = '';
    if (!profiles.length) rows += '<div class="vps-hint" style="padding-top:4px">Нет VPN-профилей. Добавьте сервер по приглашению.</div>';
    profiles.forEach((p, i) => {
      const expanded = A.ui.serverMenu === p.id;
      const canManage = canManageProfile(p);
      rows += '<div class="stack">' + (i > 0 ? C.divider : '') + C_vpsRow(p, i) + (expanded ? '<div class="vps-menu">' +
        '<button type="button" class="vps-menu-action" data-act="openRenameProfile" data-id="' + esc(p.id) + '" ' + (A.ui.applying ? 'disabled' : '') + '>Переименовать</button>' +
        '<button type="button" class="vps-menu-action" data-act="shareProfile" data-id="' + esc(p.id) + '" ' + (A.ui.applying || p.requiresInvitation ? 'disabled' : '') + '>Поделиться</button>' +
        '<button type="button" class="vps-menu-action" data-act="editInvitation" data-id="' + esc(p.id) + '" ' + (A.ui.applying ? 'disabled' : '') + '>' + (p.requiresInvitation ? 'Добавить приглашение' : 'Изменить приглашение') + '</button>' +
        '<button type="button" class="vps-menu-action" data-act="openProfileRoutes" data-id="' + esc(p.id) + '">Правила маршрутизации</button>' +
        (canManage ? '<button type="button" class="vps-menu-action" data-act="openAdminProfile" data-id="' + esc(p.id) + '" ' + (A.ui.applying ? 'disabled' : '') + '>Администрирование</button>' : '') +
        '<button type="button" class="vps-menu-action destructive" data-act="openDeleteProfile" data-id="' + esc(p.id) + '" ' + (A.ui.applying ? 'disabled' : '') + '>Удалить подключение с этого устройства</button></div>' : '') + '</div>';
    });
    const panel = '<div class="list-panel"><div><button type="button" class="list-btn" data-act="addConnection" ' + (A.ui.applying ? 'disabled' : '') + '>Добавить сервер</button></div>' + rows + '</div>';
    return '<div class="stack" style="height:100%;min-height:0">' + C.serverHeader({ backAct: 'goTunnel' }) + S.updateNotice() + C.vpsTabs(false) + '<div class="scroll"><div class="admin-page" style="padding-top:12px;padding-bottom:14px">' + panel + '</div></div></div>';
  };
  function C_vpsRow(p) {
    const st = serverStateText(p);
    const sub = p.name === p.address ? st : p.address + ' · ' + st;
    return '<div class="server-row"><button type="button" class="server-main" data-act="openServerDetails" data-id="' + esc(p.id) + '"><span class="server-avatar">' + esc((p.name[0] || '?').toUpperCase()) + '</span><span class="grow"><span class="server-name" style="display:block">' + esc(p.name) + '</span><span class="server-sub" style="display:block">' + esc(sub) + '</span></span></button>' + C.checkboxHtml(p.enabled, 'toggleServerEnabled', { id: p.id }, { disabled: A.ui.applying }) + '<button type="button" class="server-menu-btn" data-act="toggleServerMenu" data-id="' + esc(p.id) + '" aria-label="Действия · ' + esc(p.name) + '">…</button></div>';
  }

  const currentProfile = () => model.profileById(A.state.settings, A.ui.serverDetailsId);
  function nameChanged() {
    const profile = currentProfile();
    return !!profile && A.ui.nameDraft != null && A.ui.nameDraft.trim() !== profile.name.trim();
  }
  function nameControl() {
    if (!nameChanged()) return '';
    return C.textbtn('Сохранить имя','saveServerDetailsName',{}, {disabled:A.ui.applying || !A.ui.nameDraft.trim()});
  }
  A.confirmNameBeforeLeaving = (act, data = {}) => {
    if (A.ui.page !== 'serverDetails' || A.ui.editor !== 'NONE' || A.ui.modal || !nameChanged()) return false;
    A.openModal({kind:'leaveServerName',act,data});
    M.render();
    return true;
  };
  MR.leaveServerName = () => C.dialog('Сохранить изменения имени?',
    '<div class="fs14 break">' + esc(currentProfile().name) + ' → ' + esc(A.ui.nameDraft.trim() || 'Пустое имя') + '</div>',
    C.textbtn('Сохранить','finishServerName',{choice:'save'}) +
    C.textbtn('Не сохранять','finishServerName',{choice:'discard'}) +
    C.textbtn('Остаться','closeModal'),{actionsCls:'name-decisions'});
  ACT.finishServerName = ({choice}) => {
    const {act,data} = A.ui.modal;
    A.closeModal();
    if (choice === 'save' && !ACT.saveServerDetailsName()) return;
    A.ui.nameDraft = currentProfile().name;
    A.ui.nameError = '';
    return ACT[act](data);
  };
  S.serverDetails = function () {
    const s = A.state.settings, profile = s.profiles.find((p) => p.id === A.ui.serverDetailsId);
    if (!profile) return '<div class="scroll"><div class="page-pad">' + C.header('Настройки сервера', { back: true }) + '<div class="fs14">Настройки недоступны. Сохранённые данные не изменены.</div></div></div>';
    if (A.ui.nameDraft == null) A.ui.nameDraft = profile.name;
    const name = A.ui.nameDraft, blank = name.trim() === '';
    const locked = A.ui.applying, count = model.routeProfiles(s).filter((p) => p.id === profile.id).reduce((n, p) => n + model.activeLists(s, p).reduce((m, l) => m + model.listCount(l), 0), 0);
    const card = A.state.cards.find((c) => c.grantIds.includes(profile.id));
    let body = C.variantPanel('<div class="pad12 stack gap8">' + C.tf('Название сервера', name, 'ui.nameDraft', { maxlength: 80, action: 'serverNameInput', id: 'server-name', error: blank || !!A.ui.nameError, disabled: locked }) +
      '<div id="name-actions" style="display:contents">' + (A.ui.nameError ? '<div class="error-text" role="alert">' + esc(A.ui.nameError) + '</div>' : '') + nameControl() + '</div>' +
      '<div class="fs12 muted">' + esc(profile.address) + '</div><div class="split-row" style="padding:0"><span class="split-label">Активный</span>' + C.switchHtml(profile.enabled, 'toggleProfileEnabled', { id: profile.id }, { disabled: locked, aria: 'Активный сервер' }) + '</div></div>');
    body += global.miga37.profile(profile);
    body += '<div class="variant-panel">' + C.variantRow({ label: 'Правила маршрутизации', detail: 'Правил: ' + count, leadingIcon: 'routes', act: 'openProfileRoutes', data: { id: profile.id } }) + C.divider + C.variantRow({ label: 'Поделиться приглашением', disabled: locked || profile.requiresInvitation, leadingIcon: 'share', act: 'shareProfile', data: { id: profile.id } }) + C.divider + C.variantRow({ label: profile.requiresInvitation ? 'Добавить приглашение' : 'Изменить приглашение', disabled: locked, act: 'editInvitation', data: { id: profile.id } }) + (card ? C.divider + C.variantRow({ label: 'Управление VPS', disabled: locked, act: 'openAdminProfile', data: { id: profile.id } }) : '') + '</div>';
    body += '<div><button type="button" class="textbtn" data-act="openMoreProfileActions" ' + (locked ? 'disabled' : '') + '>Дополнительные действия</button></div>';
    if (A.ui.profileMore) body += '<div class="menu-pop" style="position:relative;left:0;top:0;width:100%"><button type="button" class="menu-item" data-act="openDeleteProfileFromDetails">Удалить подключение с этого устройства</button></div>';
    return '<div class="scroll"><div class="page-pad">' + C.header(profile.name || 'Настройки сервера', { back: true }) + S.updateNotice() + body + '</div></div>';
  };

  // ------------------------------- SETTINGS --------------------------------
  S.settings = function () {
    const s = A.state, saved = s.settings, locked = A.ui.applying;
    let html = C.header('Настройки', { back: true }) + S.updateNotice();
    if (A.ui.ruleSourceDraft == null) { A.ui.ruleSourceDraft = s.ruleSource; A.ui.ruleSourceMsg = ''; }
    html += C.variantPanel('<div class="route-source-field">' + C.tf('Источник правил', A.ui.ruleSourceDraft, 'ui.ruleSourceDraft', { placeholder: 'https://', disabled: locked, live: false, id: 'rule-source' }) + '</div><div class="settings-source-actions">' + C.textbtn('Сохранить', 'saveRuleSource', {}, { disabled: locked }) + C.textbtn('Вернуть источник по умолчанию', 'resetRuleSource', {}, { disabled: locked }) + '</div>' + (A.ui.ruleSourceMsg ? '<div class="px12 fs14" style="padding-bottom:10px">' + esc(A.ui.ruleSourceMsg) + '</div>' : ''), 'settings-source-panel');
    html += '<div class="variant-panel settings-theme-panel" style="overflow:visible;position:relative">' + C.variantRow({ label: 'Тема', detail: model.themeLabel(s.theme.choice), act: 'toggleThemeMenu', disabled: locked }) + (A.ui.dash.themeMenu ? '<div class="menu-pop" style="right:8px;left:8px;top:48px;min-width:0">' + ['SYSTEM', 'LIGHT', 'DARK'].map((ch) => '<button type="button" class="menu-item ' + (String(s.theme.choice).toUpperCase() === ch ? 'selected' : '') + '" data-act="setTheme" data-choice="' + ch + '"><span class="grow">' + model.themeLabel(ch) + '</span>' + (String(s.theme.choice).toUpperCase() === ch ? C.icon('check', 18) : '') + '</button>').join('') + '</div>' : '') + '</div>';
    let diag = C.variantRow({ label: 'Диагностика', detail: 'Проверка выбранного подключения', act: 'openDiagnostics' }) + C.divider + C.variantRow({ label: 'Параметры соединения', act: 'toggleConnectionDetails' });
    if (A.ui.connectionDetails) {
      diag += '<div class="stack gap8 pad12">';
      if (saved) diag += '<div class="relative">' + C.variantRow({label:'Протокол', detail:model.protocolLabel(saved.protocolLimit).replace('Автоматически','Авто'), act:'toggleLimitMenu', disabled:locked}) + (A.ui.dash.limitMenu ? '<div class="menu-pop" style="right:0;left:0;top:44px;min-width:0">' + ['Automatic', 'V21', 'V30'].map((x) => '<button type="button" class="menu-item ' + (saved.protocolLimit === x ? 'selected' : '') + '" data-act="setProtocol" data-limit="' + x + '"><span class="grow">' + model.protocolLabel(x) + '</span>' + (saved.protocolLimit === x ? C.icon('check', 18) : '') + '</button>').join('') + '</div>' : '') + '</div>';
      diag += '<div class="fs14">Системный DNS VPN · 1.1.1.1</div><div class="fs14">MSS · до 1280 байт. Максимальный объём данных в одном TCP-сегменте.</div></div>';
    }
    diag += C.divider;
    const last = s.updateSource.last, upd = s.update;
    const available = last && last.outcome === 'available';
    let detail = 'Проверить обновления';
    if (upd.stage === 'CHECKING') detail = 'Проверяем обновления…';
    else if (available) detail = 'Доступна версия ' + last.version;
    else if (last && last.outcome === 'failed') detail = 'Проверка не удалась · источник не изменён';
    else if (last && last.outcome === 'up_to_date') detail = 'Обновлений нет · проверено ' + fmt.clock(last.at);
    diag += C.variantRow({ label: 'Обновления', detail, symbol: available ? '●' : null, act: 'goUpdates' }) + C.divider + C.variantRow({ label: 'О приложении', act: 'goAbout' });
    html += C.variantPanel(diag);
    return '<div class="scroll"><div class="page-pad">' + html + '</div></div>';
  };

  // ----------------------------- DIAGNOSTICS -------------------------------
  S.diagnostics = function () {
    const st = A.state.status, saved = A.state.appliedSettings, j = A.state.journal;
    const phase = model.statusPhaseLabel(st.phase);
    let body = '<div class="fs16 medium">Локальный VPN: ' + esc(phase) + '</div><div class="fs14">' + esc(st.phase === 'IDLE' && st.message === 'VPN выключен' ? 'VPN is off' : st.message || '') + '</div><div class="fs14">Пакеты: отправлено ' + st.stats.sent + ', получено ' + st.stats.received + '</div>';
    if (st.stats.outboundDelay.samples + st.stats.inboundDelay.samples > 0) {
      body += '<div class="fs14">Задержка туннеля. На отправке максимум ' + (st.stats.outboundDelay.maxNanos / 1000000).toFixed(2) + ' мс, свыше 50 мс — ' + st.stats.outboundDelay.over50Millis + '. На приёме максимум ' + (st.stats.inboundDelay.maxNanos / 1000000).toFixed(2) + ' мс, свыше 50 мс — ' + st.stats.inboundDelay.over50Millis + '.</div>';
    }
    Object.keys(st.servers).forEach((id) => {
      const srv = st.servers[id], name = (saved.profiles.find((p) => p.id === id) || {}).name || id;
      body += '<div class="stack gap4" style="margin-top:6px"><div class="fs16 medium">' + esc(name) + ' · ' + esc(model.connectionLabel(srv.state)) + '</div>';
      if (srv.revision === 22) body += '<div class="fs14">Протокол 2.2 · согласована передача публичного IPv6</div>';
      else if (srv.revision === 20 || srv.revision === 21) body += '<div class="fs14">Протокол 2.' + (srv.revision - 20) + ' · выбранный IPv6 заблокирован, IPv4 доступен по правилам</div>';
      if (srv.refusalReason) body += '<div class="fs14">' + esc(model.busyDescription(srv.refusalReason, srv.retryAfterMs)) + '</div>';
      body += '<div class="fs14">Пакеты: отправлено ' + srv.stats.sent + ', получено ' + srv.stats.received + '</div>';
      if (srv.noResponse) body += '<div class="fs14">Нет ответа на отправленный трафик</div>';
      body += '</div>';
    });
    body += '<div class="fs14">DIRECT: ' + esc(st.directState ? model.connectionLabel(st.directState) : '—') + ' · отправлено ' + st.direct.sent + ' · получено ' + st.direct.received + '</div>';
    body += '<div class="fs14">DIRECT: недоступно ' + st.direct.unavailable + ' · очередь ' + st.direct.queueDrops + ' · отклонено ответов ' + st.direct.rejectedReplies + ' · неоднозначный владелец ' + st.direct.ambiguousOwner + ' · сервер недоступен ' + st.direct.serverUnavailable + '</div>';
    body += '<div class="fs14">DNS: ожидание ' + st.dns.pending + ' · завершено ' + st.dns.completed + ' · таймауты ' + st.dns.timeouts + '</div>';
    body += '<div class="fs14">DNS: вспомогательные ' + st.dns.auxiliary + ' · повреждено ' + st.dns.malformed + ' · устарело ' + st.dns.stale + ' · активные ' + st.dns.active + ' · истекло ' + st.dns.expired + ' · неоднозначно ' + st.dns.ambiguous + ' · лимиты ' + st.dns.limits + '</div>';
    body += '<div class="fs14">Отклонено: повреждённые ' + (st.stats.malformed + st.inputDrops.malformed) + ', фрагменты ' + st.stats.fragments + ', endpoint ' + st.stats.unknownEndpoint + ', flow ' + st.stats.unknownFlow + ', размер ' + (st.stats.oversized + st.inputDrops.oversized) + ', очередь ' + st.inputDrops.queue + ', владелец ' + st.unknownOwnerDrops + ', кодирование ' + st.stats.encodeDrops + '</div>';
    body += '<div class="fs14">В раздельном режиме адреса 198.18.0.0/15 могут быть виртуальными. Отсутствие ответа на ping не означает сбой DNS. Проверьте разрешение имени и доступ к сайту по HTTPS отдельно.</div>';
    let html = C.header('Диагностика', { back: true }) + S.updateNotice() + C.variantPanel('<div class="pad12 stack gap8 vpn-diagnostics"><div class="fs16 medium">Состояние</div>' + body + '</div>');
    html += '<div class="fs16 medium">Журнал и логирование</div>' + C.variantPanel(C.variantRow({ label: 'Уровень логирования', detail: ({ OFF: 'Выключено', ERRORS: 'Ошибки', EVENTS: 'События' }[j.level]), act: 'openJournalLevel' }) + C.divider + C.variantRow({ label: 'Подготовка UDP-пути (LTE): ' + model.warmupLabel(j.warmup), detail: 'Эксперимент; настраивается без пересборки, применится при следующем подключении или смене сети', act: 'openWarmup' }) + C.divider + C.variantRow({ label: 'Открыть журнал', act: 'openJournal' }));
    return '<div class="scroll"><div class="page-pad">' + html + '</div></div>';
  };

  // -------------------------------- ABOUT ----------------------------------
  S.about = function () {
    const body = '<div class="stack gap12 pad12"><div class="fs14">Версия ' + esc(A.state.meta.version) + '</div><div class="fs14">Автор: exzod-ik</div><div class="fs14">Дополнения Nspection · Обновления, сайт и совместимость списков</div><div class="fs14">Лицензия: MIT</div></div>' + C.divider + C.variantRow({ label: 'Github:', detail: '', act: 'openGithub' });
    return '<div class="scroll"><div class="page-pad">' + C.header('О приложении', { back: true }) + S.updateNotice() + C.variantPanel(body) + '</div></div>';
  };

  // ------------------------------- ACTIONS --------------------------------
  ACT.openSettings = () => { A.ui.settingsReturnPage = A.ui.page; A.ui.page = 'settings'; A.ui.ruleSourceDraft = A.state.ruleSource; A.ui.ruleSourceMsg = ''; A.ui.dash.themeMenu = false; A.ui.dash.limitMenu = false; };
  ACT.openSettingsForProtocol = () => { A.ui.settingsReturnPage = 'tunnel'; A.ui.page = 'settings'; A.ui.connectionDetails = true; };
  ACT.goTunnel = () => { A.ui.page = 'tunnel'; };
  ACT.goRoutes = () => { A.enterRoutes(); };
  ACT.goUpdates = () => { A.ui.page = 'updates'; };
  ACT.goAbout = () => { A.ui.page = 'about'; };
  ACT.openDiagnostics = () => { A.ui.page = 'diagnostics'; };
  ACT.vpsTab = (d) => { if (d.admin === '1') { A.ui.page = 'vps'; A.ui.sshVpsId = null; A.enterVpsList(); } else A.ui.page = 'servers'; };
  ACT.addConnection = () => { A.ui.editor = 'ADD'; A.ui.editingId = null; A.ui.invite = { message: '', busy: false }; };
  ACT.toggleThemeMenu = () => { A.ui.dash.themeMenu = !A.ui.dash.themeMenu; A.ui.dash.limitMenu = false; };
  ACT.setTheme = (d) => { A.state.theme.choice = d.choice; A.state.theme.committedChoice = d.choice; A.ui.dash.themeMenu = false; A.persist(); };
  ACT.toggleConnectionDetails = () => { A.ui.connectionDetails = !A.ui.connectionDetails; };
  ACT.toggleLimitMenu = () => { A.ui.dash.limitMenu = !A.ui.dash.limitMenu; A.ui.dash.themeMenu = false; };
  ACT.setProtocol = (d) => { A.state.settings.protocolLimit = d.limit; A.ui.dash.limitMenu = false; };
  ACT.saveRuleSource = () => {
    const value = (A.ui.ruleSourceDraft || '').trim();
    if (value && !model.validRuleSource(value)) { A.ui.ruleSourceMsg = 'Проверьте HTTPS-адрес'; return; }
    A.state.ruleSource = value ? value.replace(/\/+$/, '') : model.DEFAULT_RULE_SOURCE;
    A.ui.ruleSourceDraft = A.state.ruleSource; A.ui.ruleSourceMsg = value ? 'Источник сохранён' : 'Выбран источник по умолчанию';
  };
  ACT.resetRuleSource = () => { A.state.ruleSource = model.DEFAULT_RULE_SOURCE; A.ui.ruleSourceDraft = model.DEFAULT_RULE_SOURCE; A.ui.ruleSourceMsg = 'Выбран источник по умолчанию'; };

  ACT.tunnelButton = () => {
    const st = A.state.status, phase = st.phase;
    if (['STOPPING'].includes(phase)) return;
    if (phase === 'PREPARING' || phase === 'STARTING' || model.tunnelOn(phase)) { ACT.stopTunnel(); return; }
    ACT.requestStart();
  };
  function validateStart() {
    const s = A.state.settings, direct = A.state.flags.directAvailable, rp = model.routeProfiles(s);
    if (!rp.length) { ACT.addConnection(); return false; }
    if (s.full.enabled) {
      const selected = model.primaryProfile(s);
      if (!selected) { A.toast('Выберите сервер для полного режима'); return false; }
      if (selected.requiresInvitation) { A.ui.page = 'servers'; A.toast('Требуется приглашение miga2'); return false; }
    } else {
      if (model.routePlan(s).conflicts.length) { A.ui.page = 'routes'; A.ui.manualOpen = false; A.ui.listsFilter = 'all'; A.toast('Устраните конфликты перед запуском VPN.'); return false; }
      if (!model.hasRoutingRules(s, direct)) { A.ui.page = 'routes'; A.toast(direct ? 'Назначьте приложение или добавьте правило IP или домена' : 'Назначьте хотя бы одно приложение'); return false; }
      const blocked = s.profiles.some((p) => p.requiresInvitation && model.activeLists(s, p).some((l) => l.apps.length > 0 || (direct && (l.ips.length > 0 || l.domains.length > 0))));
      if (blocked) { A.ui.page = 'servers'; A.toast('Требуется приглашение miga2'); return false; }
    }
    if (A.dirty()) { A.toast('Сначала примените изменения.'); return false; }
    return true;
  }
  ACT.requestStart = () => {
    if (A.ui.applying || ['PREPARING', 'STARTING', 'STOPPING'].includes(A.state.status.phase) || model.tunnelOn(A.state.status.phase)) return;
    if (!validateStart()) return;
    A.setPhase('PREPARING', 'Подготовка подключения');
    M.render();
    A.after(() => {
      if (A.state.status.phase !== 'PREPARING') return;
      if (A.state.prefs.vpnPermission === 'denied') { A.setPhase('IDLE', 'VPN permission was declined'); M.render(); return; }
      if (A.state.prefs.vpnPermission === 'allowed') { proceedStart(); return; }
      A.openModal({ kind: 'vpnPermission' }); M.render();
    }, 260);
  };
  function proceedStart() {
    if (A.state.status.phase !== 'PREPARING') return;
    A.setPhase('STARTING', 'Запуск подключения');
    M.render();
    A.after(() => {
      if (A.state.status.phase !== 'STARTING') return;
      const enabled = model.enabledVpnProfiles(A.state.settings);
      const servers = {};
      enabled.forEach((p) => { servers[p.id] = { state: 'CONNECTING', revision: 30, stats: { sent: 0, received: 0, lastReplyMillis: 0 }, noResponse: false, refusalReason: 0, retryAfterMs: 0 }; });
      A.setPhase('RUNNING', 'Локальный VPN запущен', { servers, readyCount: 0 });
      M.render();
      A.after(() => {
        if (A.state.status.phase !== 'RUNNING') return;
        Object.keys(servers).forEach((id) => { servers[id] = { ...servers[id], state: 'RUNNING', stats: { sent: 1240, received: 1180, lastReplyMillis: Date.now() } }; });
        A.setPhase('REPLIED', 'Ответ сервера подтверждён', { servers, readyCount: Object.keys(servers).length });
        M.render();
      }, 900);
    }, 750);
  }
  ACT.stopTunnel = () => {
    const phase = A.state.status.phase;
    if (phase === 'PREPARING' || phase === 'STARTING') { A.setPhase('STOPPED', 'Stopped by user', { servers: {}, readyCount: 0 }); M.render(); return; }
    if (!model.tunnelOn(phase) || phase === 'STOPPING') return;
    A.setPhase('STOPPING', 'Останавливаем');
    M.render();
    A.after(() => { if (A.state.status.phase === 'STOPPING') { A.setPhase('IDLE', 'Stopped by user', { servers: {}, readyCount: 0 }); M.render(); } }, 650);
  };
  ACT.toggleSplit = () => {
    const s = A.state.settings, primary = model.primaryProfile(s);
    if (!primary) return;
    s.full.enabled = !s.full.enabled;
    if (s.full.enabled) s.full.profileId = primary.id;
    A.ui.dash.limitMenu = false;
  };
  ACT.openPrimary = () => { A.ui.page = 'primaryServer'; };
  ACT.choosePrimary = (d) => { const s = A.state.settings; if (model.primaryProfile(s)?.id !== d.id) s.full.profileId = d.id; A.ui.page = 'tunnel'; };
  ACT.applyChanges = () => { ACT.requestApply(false); };
  ACT.requestApply = (exit) => {
    if (A.ui.applying) return;
    const s = A.state.settings;
    if (!s.full.enabled && model.routePlan(s).conflicts.length) { A.ui.conflictPrompt = true; M.render(); return; }
    if (exit) A.ui.exitPrompt = false;
    A.ui.applying = true; A.ui.applyError = '';
    M.render();
    A.after(() => {
      if (!A.ui.applying) return;
      if (A.state.flags.applyErrorSim) { A.ui.applying = false; A.ui.applyError = 'Не удалось применить настройки VPN'; A.toast('Не удалось применить настройки VPN'); M.render(); return; }
      A.saveBaseline(model.clone(A.state.settings));
      A.state.appliedSettings = model.clone(A.state.savedSettings);
      A.state.journal.savedWarmup = model.clone(A.state.journal.warmup);
      A.state.manualActivation = {};
      A.ui.applying = false; A.ui.applyError = '';
      if (A.ui.page === 'tunnel' && A.state.status.phase !== 'IDLE' && A.state.status.phase !== 'STOPPED' && !A.state.appliedSettings.full.enabled && !model.hasRoutingRules(A.state.appliedSettings, A.state.flags.directAvailable)) { A.setPhase('IDLE', 'Stopped by user', { servers: {}, readyCount: 0 }); }
      if (exit) { A.ui.closed = true; A.ui.exitPrompt = false; }
      A.persist(); M.render();
    }, 520);
  };
  ACT.exitStay = () => { A.ui.exitPrompt = false; };
  ACT.exitDiscard = () => {
    A.discardDraft();
    A.ui.exitPrompt = false; A.ui.closed = true; A.ui.advanced = false; A.ui.manualOpen = false;
  };
  ACT.openPendingChanges = () => A.openModal({ kind: 'pendingChanges' });
  ACT.discardPendingChanges = () => {
    const lag = A.hasAppliedLag();
    A.discardDraft(); A.closeModal();
    A.toast(lag ? 'Несохранённые изменения отменены' : 'Изменения отменены');
  };
  MR.pendingChanges = () => {
    const items = A.pendingSummary();
    return C.dialog('Что ожидает применения', items.map((item) => '<div>• ' + esc(item) + '</div>').join('') +
      (A.hasAppliedLag() ? '<div>Сохранённые настройки ещё не применены к текущему подключению.</div>' : '') +
      (items.length ? C.textbtn('Отменить изменения', 'discardPendingChanges', {}, { disabled: A.ui.applying }) : ''),
      C.textbtn('Закрыть', 'closeModal'));
  };
  ACT.reopenApp = () => { A.ui.closed = false; A.ui.page = 'tunnel'; };
  ACT.conflictToList = () => { A.ui.conflictPrompt = false; A.ui.manualOpen = false; A.ui.listsFilter = 'all'; A.enterRoutes(); };
  ACT.conflictClose = () => { A.ui.conflictPrompt = false; };
  ACT.splitEnable = () => { A.ui.splitPrompt = false; A.state.settings.full.enabled = false; };
  ACT.splitCancel = () => { A.ui.splitPrompt = false; };

  ACT.openServerDetails = (d) => { A.ui.page = 'serverDetails'; A.ui.serverDetailsId = d.id; A.ui.nameDraft = null; A.ui.nameError = ''; A.ui.profileMore = false; A.ui.serverMenu = null; };
  ACT.toggleServerMenu = (d) => { A.ui.serverMenu = A.ui.serverMenu === d.id ? null : d.id; };
  function setServerActivity({ id }) {
    const state = A.state, s = state.settings, p = model.profileById(s, id);
    if (!p) return;
    if (p.enabled) {
      if (s.full.enabled && s.full.profileId === id) { A.toast('Нельзя отключить основной сервер. Сначала выберите другой основной сервер.'); return; }
      const rules = [ ...Object.keys(s.assignments).filter((name) => s.assignments[name] === id).map((name) => 'Приложения: ' + name),
        ...s.ipv4Rules.filter((r) => r.profileId === id).map((r) => 'IP: ' + r.expression),
        ...s.domainRules.filter((r) => r.profileId === id).map((r) => 'Домен: ' + r.pattern),
        ...s.library.lists.filter((l) => s.library.assignments[id]?.[l.id]).map((l) => 'Список: ' + l.name) ];
      if (rules.length) { A.toast('Сервер «' + p.name + '» используется правилами: ' + rules.join('; ') + '. Сначала переназначьте или удалите эти правила.'); return; }
    }
    p.enabled = !p.enabled;
    state.manualActivation[id] = p.enabled;
  }
  ACT.toggleServerEnabled = setServerActivity;
  ACT.toggleProfileEnabled = setServerActivity;
  ACT.serverNameInput = (_, input) => {
    A.ui.nameError = '';
    input.closest('.tf-wrap').classList.toggle('error', !input.value.trim());
    document.getElementById('name-actions').innerHTML = nameControl();
    return false;
  };
  function renameSavedProfile(id, name) {
    if (A.state.flags.metadataSaveFail) { A.state.flags.metadataSaveFail = false; return 'Не удалось сохранить имя сервера.'; }
    const base = model.clone(A.state.savedSettings), saved = model.profileById(base, id), draft = model.profileById(A.state.settings, id);
    if (!saved || !draft) return 'Профиль изменился. Откройте его заново.';
    saved.name = name; draft.name = name; A.saveBaseline(base);
    return '';
  }
  ACT.saveServerDetailsName = () => {
    const name = (A.ui.nameDraft || '').trim();
    A.ui.nameError = !name || name.length > 80 ? 'Проверьте название сервера.' :
      A.state.routingFault ? M.routeMessages.unavailable : renameSavedProfile(A.ui.serverDetailsId, name);
    if (!A.ui.nameError) A.ui.nameDraft = name;
    return !A.ui.nameError || undefined;
  };
  ACT.openRenameProfile = (d) => { A.ui.serverMenu = null; const p = A.state.settings.profiles.find((x) => x.id === d.id); A.openModal({ kind: 'renameProfile', id: d.id, name: p ? p.name : '', error: '' }); };
  ACT.renameProfileSave = () => {
    const m = A.ui.modal; const p = A.state.settings.profiles.find((x) => x.id === m.id); if (!p) return;
    const name = m.name.trim(); if (-1 >= name.length || name.length < 1 || name.length > 80) { m.error = 'Проверьте название'; return; }
    m.error = renameSavedProfile(p.id, name); if (!m.error) A.closeModal();
  };
  function removalDependencies(s, id) {
    const p = model.profileById(s, id);
    return [p?.enabled && 'Профиль отмечен активным и участвует в следующем подключении.',
      s.full.profileId === id && 'выбран основным для полного режима.',
      s.activeProfileId === id && 'выбран активным профилем.',
      model.primaryProfile(s)?.id === id && 'используется как основной сервер.',
      s.dnsProfileId === id && 'используется как DNS-профиль.',
      ...Object.keys(s.assignments).filter((a) => s.assignments[a] === id).map((a) => 'правило приложения «' + a + '».'),
      ...s.ipv4Rules.filter((r) => r.profileId === id).map((r) => 'IP-правило ' + r.expression + '.'),
      ...s.domainRules.filter((r) => r.profileId === id).map((r) => 'правило домена ' + r.pattern + '.'),
      ...s.library.lists.filter((l) => s.library.assignments[id]?.[l.id]).map((l) => 'назначенный список «' + l.name + '».')].filter(Boolean);
  }
  function removalPlan(id) {
    const { settings: draft, savedSettings: saved, appliedSettings: live, status } = A.state;
    const dependencies = [...removalDependencies(draft, id)];
    if (!model.same(draft, saved)) dependencies.push(...removalDependencies(saved, id).map((r) => 'Сохранено: ' + r));
    if (!model.profileById(saved, id)) dependencies.push('Профиль ещё не сохранён.');
    if (A.vpnRunning()) dependencies.push(...removalDependencies(live, id).map((r) => 'Сейчас: ' + r));
    if (['PREPARING', 'STARTING'].includes(status.phase) || status.servers[id]?.state === 'RUNNING')
      dependencies.unshift('Профиль используется действующим VPN-подключением.');
    return { id, hide: A.state.cards.some((c) => c.grantIds.includes(id)), disconnect: !!dependencies.length,
      dependencies: [...new Set(dependencies)] };
  }
  ACT.openDeleteProfile = ({ id }) => {
    A.ui.serverMenu = null; A.ui.profileMore = false;
    A.openModal({ kind: 'deleteProfile', ...removalPlan(id) });
  };
  ACT.openDeleteProfileFromDetails = () => { A.ui.profileMore = false; ACT.openDeleteProfile({ id: A.ui.serverDetailsId }); };
  ACT.deleteProfileConfirm = () => {
    const id = A.ui.modal.id, plan = removalPlan(id), state = A.state, s = state.settings;
    if (!model.profileById(s, id)) { A.closeModal(); return; }
    const remove = (settings) => {
      const next = model.clone(settings);
      if (plan.hide) {
        const p = model.profileById(next, id); p.hiddenFromRoutes = true; p.enabled = false;
        return next;
      }
      const strip = (assignments, ipv4, domains) => ({
        assignments: Object.fromEntries(Object.entries(assignments).filter(([, v]) => v !== id)),
        ipv4: ipv4.filter((r) => r.profileId !== id), domains: domains.filter((r) => r.profileId !== id) });
      next.profiles = next.profiles.filter((x) => x.id !== id);
      const active = strip(next.assignments, next.ipv4Rules, next.domainRules);
      next.assignments = active.assignments; next.ipv4Rules = active.ipv4; next.domainRules = active.domains;
      const ordinary = next.library.ordinary;
      if (ordinary) next.library.ordinary = strip(ordinary.assignments, ordinary.ipv4, ordinary.domains);
      delete next.library.assignments[id];
      next.library.muted = next.library.muted.filter((x) => x !== id);
      if (next.full.profileId === id) next.full.profileId = null;
      if (next.activeProfileId === id) next.activeProfileId = null;
      if (next.dnsProfileId === id) next.dnsProfileId = null;
      return next;
    };
    if (state.routingFault) { A.closeModal(); A.toast(M.routeMessages.unavailable); return; }
    const next = remove(s);
    if (!plan.disconnect) {
      const storedReferences = model.usedProfileIds(state.savedSettings).includes(id);
      if (storedReferences && !plan.hide) { A.closeModal(); A.toast('Сервер используется в сохранённых списках или правилах. Удаление отменено.'); return; }
      A.saveBaseline(remove(state.savedSettings));
    }
    state.settings = next;
    if (A.ui.serverDetailsId === id) { A.ui.page = 'servers'; A.ui.serverDetailsId = null; }
    A.closeModal();
  };
  ACT.editInvitation = (d) => { A.ui.serverMenu = null; A.ui.profileMore = false; A.ui.editingId = d.id; A.ui.editor = 'SERVER'; A.ui.invite = { message: '', busy: false }; if (A.ui.page === 'serverDetails') { /* stays, editor overlays */ } };
  ACT.openProfileRoutes = (d) => { A.ui.serverMenu = null; A.ui.profileMore = false; A.ui.routeProfile = d.id; A.ui.routeProfileChosen = true; A.ui.manualOpen = false; A.ui.advanced = false; A.ui.listsFilter = d.id; A.enterRoutes(); };
  ACT.openAdminProfile = (d) => { A.ui.serverMenu = null; A.ui.profileMore = false; A.ui.sshVpsId = 'profile:' + d.id; A.ui.page = 'vps'; A.enterVpsList(); A.ui.adminScreen = false; };
  ACT.openMoreProfileActions = () => { A.ui.profileMore = !A.ui.profileMore; };
  ACT.shareProfile = (d) => { A.ui.serverMenu = null; A.ui.profileMore = false; ACT.openShareAccess(d.id); };
  ACT.openShareAccess = (id) => {
    const p = model.profileById(A.state.settings, id); if (!p) return;
    const invitation = p.mockInvitation || ['miga2:design', p.id, p.address, p.firstPort, p.lastPort].join('/');
    A.openModal({ kind: 'shareAccess', id, invitation, message: '', issued: false });
  };

  // journal actions
  ACT.openJournalLevel = () => { A.openModal({ kind: 'journalLevel', chosen: A.state.journal.level }); };
  ACT.setJournalChoice = (d) => { if (A.ui.modal) A.ui.modal.chosen = d.level; };
  ACT.saveJournalLevel = () => { if (A.ui.modal) A.state.journal.level = A.ui.modal.chosen; A.closeModal(); };
  ACT.openWarmup = () => { const w = A.state.journal.warmup; A.openModal({ kind: 'warmup', count: w.count, size: String(w.size), fill: Number(w.fill).toString(16).padStart(2, '0'), pause: String(w.pauseMs), handshake: w.content === 1 }); };
  ACT.setWarmupCount = (d) => { if (A.ui.modal) A.ui.modal.count = Number(d.value); };
  ACT.setWarmupContent = (d) => { if (A.ui.modal) A.ui.modal.handshake = d.value === '1'; };
  ACT.saveWarmup = () => {
    const m = A.ui.modal; const clamp = (v, lo, hi, fb) => { const n = parseInt(v, 10); return Number.isFinite(n) ? Math.min(hi, Math.max(lo, n)) : fb; };
    A.state.journal.warmup = { count: [0, 1, 6].includes(Number(m.count)) ? Number(m.count) : 6, size: clamp(m.size, 1, 1400, 1000), fill: clamp(parseInt(m.fill, 16), 0, 255, 0), pauseMs: clamp(m.pause, 0, 1000, 150), content: m.handshake ? 1 : 0 };
    A.closeModal();
  };
  ACT.openJournal = () => { const content = A.state.journal.lines.length ? A.state.journal.lines.join('\n') : 'Записей пока нет'; A.openModal({ kind: 'journal', content }); };
  ACT.openGithub = () => { if (A.state.flags.externalOpenFail) { A.toast('Не удалось открыть GitHub'); return; } A.openModal({ kind: 'externalGithub', url: 'https://github.com/exzod-ik/miga' }); };

  // modal renderers
  MR.vpnPermission = () => C.dialog('Запрос на подключение VPN', '<div class="row gap10"><span class="server-avatar">M</span><div><div class="fs14" style="color:var(--on-surface)">MIGA хочет настроить VPN-подключение</div><div class="fs12 muted">Системное окно Android · имитация. Подключение будет обрабатывать весь трафик по выбранным правилам.</div></div></div>', C.textbtn('Отмена', 'vpnPermissionDeny') + C.btn('Разрешить', 'vpnPermissionAllow', {}, { cls: 'filled' }));
  ACT.vpnPermissionAllow = () => { A.state.prefs.vpnPermission = 'allowed'; A.closeModal(); proceedStart(); };
  ACT.vpnPermissionDeny = () => { A.state.prefs.vpnPermission = 'denied'; A.closeModal(); A.setPhase('IDLE', 'VPN permission was declined'); M.render(); };
  MR.deleteProfile = () => {
    const m = A.ui.modal, p = model.profileById(A.state.settings, m.id);
    const description = m.disconnect
      ? (m.hide ? 'Подключение используется VPN или правилами. Удаление станет отложенным: при применении оно исчезнет из списка маршрутов. Приглашение, SSH и правила сохранятся. Потребуется переподключение VPN.' : 'Подключение используется VPN или правилами. Удаление и его зависимости станут отложенными и вступят в силу после «Применить изменения». Потребуется переподключение VPN.')
      : (m.hide ? 'Профиль не используется VPN и маршрутами. Он сразу исчезнет из списка VPN, но административная привязка и SSH сохранятся. Применять изменения не требуется.' : 'Профиль не используется VPN и маршрутами. Он удалится с устройства сразу; данные администрирования и приглашение на VPS не изменятся. Применять изменения не требуется.');
    const text = (m.dependencies.length ? 'Зависимости: ' + m.dependencies.join(' ') + ' ' : '') + description;
    return C.dialog('Удалить подключение «' + (p?.name || '') + '»?', '<div>' + esc(text) + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Удалить', 'deleteProfileConfirm'));
  };
  MR.renameProfile = () => { const m = A.ui.modal; return C.dialog('Переименовать', C.tf('Название сервера', m.name, 'ui.modal.name', { live: true, id: 'rename-profile-input' }) + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : ''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Сохранить', 'renameProfileSave', {}, { disabled: !(m.name || '').trim() || (m.name || '').trim().length > 80 })); };
  MR.journalLevel = () => { const m = A.ui.modal; const labels = { OFF: 'Выключено', ERRORS: 'Ошибки', EVENTS: 'События' }; return C.dialog('Уровень логирования', ['OFF', 'ERRORS', 'EVENTS'].map((x) => '<button type="button" class="option-row" data-act="setJournalChoice" data-level="' + x + '">' + C.radioHtml(m.chosen === x, 'noop') + '<span>' + labels[x] + '</span></button>').join(''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Сохранить', 'saveJournalLevel')); };
  MR.warmup = () => { const m = A.ui.modal; const body = '<div class="fs14">Пакетов перед BIND</div><div class="row">' + [0, 1, 6].map((v) => '<button type="button" class="option-row" style="flex:1" data-act="setWarmupCount" data-value="' + v + '">' + C.radioHtml(Number(m.count) === v, 'noop') + '<span>' + v + '</span></button>').join('') + '</div>' + C.vpsInput('Размер, байт (1–1400)', m.size, 'ui.modal.size') + C.vpsInput('Заполнение, hex 00–FF', m.fill, 'ui.modal.fill') + '<div class="fs12 ' + (String(m.fill).toLowerCase() === '00' ? 'muted' : 'error-text') + '">Подтверждены только нули 0x00; другое содержимое ломает эффект (6/120).</div>' + (Number(m.count) > 1 ? C.vpsInput('Пауза между пакетами, мс', m.pause, 'ui.modal.pause') : '') + '<div class="fs14">Содержимое</div><div class="row"><button type="button" class="option-row" style="flex:1" data-act="setWarmupContent" data-value="0">' + C.radioHtml(!m.handshake, 'noop') + '<span>Нули 0x00</span></button><button type="button" class="option-row" style="flex:1" data-act="setWarmupContent" data-value="1">' + C.radioHtml(m.handshake, 'noop') + '<span>Handshake</span></button></div>'; return C.dialog('Подготовка UDP-пути (LTE)', '<div class="stack gap8">' + body + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Сохранить', 'saveWarmup'), { cls: 'wide' }); };
  MR.journal = () => C.dialog('Журнал VPN', '<div class="pre fs13 mono">' + esc(A.ui.modal.content) + '</div>', C.textbtn('Закрыть', 'closeModal'));
  MR.externalGithub = () => C.dialog('Открыть GitHub?', '<div>Внешний браузер: <span class="mono break">' + esc(A.ui.modal.url) + '</span>. Переход имитируется; сетевой запрос не выполняется.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Открыть', 'githubSimulatedOpen'));
  ACT.dismissAutoRestoreFailure = () => { A.state.autoRestoreFailure = null; };
  ACT.autoRestoreGoServers = () => { ACT.navPage({ page: 'servers' }); };
  ACT.autoRestoreGoRoutes = () => { ACT.navPage({ page: 'routes' }); };
  ACT.autoRestoreEnableVpn = () => { ACT.requestStart(); };
  ACT.openSystemVpnSettings = () => { A.openModal({ kind: 'systemVpnSettings' }); };
  ACT.disableOtherVpnSim = () => { A.state.otherVpnActive = false; A.toast('Сторонний VPN отключён (имитация)'); };
  ACT.systemVpnConnectMiga = () => { A.state.otherVpnActive = false; A.closeModal(); ACT.requestStart(); };
  MR.systemVpnSettings = () => {
    const otherOn = !!A.state.otherVpnActive;
    const body = '<div class="stack gap8">' +
      '<div class="fs13 muted">Системный экран Android (Настройки → Сеть и интернет → VPN) · имитация.</div>' +
      '<div class="variant-panel">' +
      '<div class="variant-row"><div class="grow stack gap4"><div class="vr-label">Сторонний VPN</div><div class="vr-detail">' + (otherOn ? 'Активен · блокирует автозапуск MIGA' : 'Отключён') + '</div></div>' +
      (otherOn ? '<button type="button" class="btn outlined small" data-act="disableOtherVpnSim">Отключить</button>' : '<span class="fs12 muted">Выкл</span>') + '</div>' +
      C.divider +
      '<div class="variant-row"><div class="grow stack gap4"><div class="vr-label">MIGA</div><div class="vr-detail">Готов к подключению вручную</div></div></div>' +
      '</div></div>';
    return C.dialog('Настройки VPN системы', body,
      C.textbtn('Закрыть', 'closeModal') + C.btn('Включить MIGA', 'systemVpnConnectMiga', {}, { cls: 'filled small' }),
      { cls: 'wide' });
  };

  ACT.githubSimulatedOpen = () => { A.closeModal(); A.toast('Внешний браузер: github.com/exzod-ik/miga'); };
})(window);
