(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const N = M.win1412model;
  const T = M.win1412tunnel;

  function esc(value) {
    return String(value == null ? '' : value)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }
  function svgPower(size) {
    return `<svg viewBox="0 0 24 24" width="${size}" height="${size}" aria-hidden="true" focusable="false"><path d="M 12,0 V 12 M 5,4 A 10,10 0 1 0 19,4" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>`;
  }
  function svgShare(size) {
    return `<svg viewBox="0 0 16 16" width="${size}" height="${size}" aria-hidden="true" focusable="false"><path d="M 2,5 L 14,5 M 11,2 L 14,5 L 11,8 M 14,11 L 2,11 M 5,8 L 2,11 L 5,14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg>`;
  }
  function svgChevron() {
    return '<svg viewBox="0 0 9 6" width="9" height="6" aria-hidden="true" focusable="false"><path d="M 1,1 L 4,4 L 7,1" fill="none" stroke="currentColor" stroke-width="1.8"/></svg>';
  }
  function captionSvg(kind) {
    if (kind === 'min') return '<svg viewBox="0 0 12 12" width="11" height="11" aria-hidden="true"><path d="M 1.5,6 H 10.5" stroke="currentColor" stroke-width="1" fill="none"/></svg>';
    if (kind === 'max') return '<svg viewBox="0 0 12 12" width="11" height="11" aria-hidden="true"><rect x="1.5" y="1.5" width="9" height="9" stroke="currentColor" stroke-width="1" fill="none"/></svg>';
    return '<svg viewBox="0 0 12 12" width="11" height="11" aria-hidden="true"><path d="M 1.5,1.5 L 10.5,10.5 M 10.5,1.5 L 1.5,10.5" stroke="currentColor" stroke-width="1" fill="none"/></svg>';
  }
  function navGlyph(key) {
    if (key === 'tunnel') return svgPower(16);
    if (key === 'servers') return '<span class="w1412-glyph" aria-hidden="true">▤</span>';
    if (key === 'routes') return '<span class="w1412-glyph" aria-hidden="true">⑂</span>';
    if (key === 'exchange') return svgShare(16);
    return '<span class="w1412-glyph w1412-settings-glyph" aria-hidden="true">&#xE713;</span>';
  }
  const NAV_KEYS = new Set(['tunnel', 'servers', 'routes', 'exchange', 'preferences']);
  function activeNav(state) { return state.section === 'invitations' ? 'servers' : state.section; }

  function titlebar(state) {
    const title = N.windowTitle(state);
    return `<div class="w1412-titlebar" data-testid="win1412-titlebar">
      <img class="w1412-appicon" src="assets/windows/miga.ico" width="16" height="16" alt="">
      <span class="w1412-window-title" data-testid="win1412-window-title">${esc(title)}</span>
      <div class="w1412-caption-buttons" aria-label="Кнопки окна">
        <button class="w1412-caption" type="button" data-action="1412-caption" data-caption="min" aria-label="Свернуть" data-testid="caption-min">${captionSvg('min')}</button>
        <button class="w1412-caption" type="button" data-action="1412-caption" data-caption="max" aria-label="${state.windowMaximized ? 'Восстановить' : 'Развернуть'}" data-testid="caption-max">${captionSvg('max')}</button>
        <button class="w1412-caption w1412-caption-close" type="button" data-action="1412-caption" data-caption="close" aria-label="Закрыть" data-testid="caption-close">${captionSvg('close')}</button>
      </div>
    </div>`;
  }

  function sidebar(state, td) {
    const active = activeNav(state);
    const nav = N.NAV_ITEMS.map(([key, label]) => {
      const selected = key === active;
      const cls = `w1412-nav-item ${selected ? 'is-active' : ''} ${key === 'servers' ? 'is-servers' : ''}`;
      return `<button type="button" class="${cls}" data-action="1412-nav" data-nav="${key}" data-testid="nav-${key}"
        ${selected ? 'aria-current="page"' : ''}>${navGlyph(key)}<span class="w1412-nav-label">${esc(label)}</span></button>`;
    }).join('');
    const info = N.pendingInfo(state);
    const canApply = N.canSidebarApply(state);
    const error = td.applyError
      ? `<div class="w1412-side-error" role="alert" data-testid="side-apply-error">${esc(td.applyError)}</div>` : '';
    return `<aside class="w1412-sidebar" data-testid="shell-sidebar">
      <nav class="w1412-nav" aria-label="Разделы MIGA">${nav}</nav>
      <div class="w1412-side-footer">
        <div class="w1412-version" data-testid="shell-version">Версия ${M.capture51 ? "1.4.19" : "1.4.12"}</div>
        <button type="button" class="w1412-github-link" data-action="1412-github" data-testid="shell-github">GitHub</button>
        ${state.serversAdmin?.invitationRecovery ? '<button type="button" class="w1412-btn" data-action="1412-recover-invitation" data-testid="sidebar-recover">Продолжить импорт</button>' : ''}
        <div class="w1412-side-pending" ${info.lines.length || td.applyingConfiguration ? 'data-testid="sidebar-pending"' : 'hidden'}>
          <button type="button" class="w1412-side-apply" data-action="1412-apply" data-testid="sidebar-apply"
            title="${esc(info.hint)}" aria-description="${esc(info.hint)}" ${canApply ? '' : 'disabled'}>${esc(info.label)}</button>
          <div class="w1412-pending-preview">
            <div title="${esc(info.summary)}">${info.lines.slice(0,2).map((line,i)=>'<div>'+esc(line)+(i===1 && info.lines.length>2?'…':'')+'</div>').join('')}</div>
            <button type="button" class="w1412-btn" data-action="1412-pending-details" data-testid="sidebar-details" aria-label="Что ожидает применения" aria-description="${esc(info.summary)}" title="${esc(info.summary)}"><svg aria-hidden="true" width="15" height="15" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5"><circle cx="6.2" cy="6.2" r="5"/><path d="M10 10L15 15"/></svg></button>
          </div>
          ${info.draft.length ? '<button class="w1412-btn w1412-discard" data-action="1412-discard" data-testid="sidebar-discard" '+(!td.canInteract || state.tunnel.serviceTransitionInProgress?'disabled':'')+'>Отменить изменения</button>' : ''}
          ${error}
        </div>
      </div>
    </aside>`;
  }

  function tunnelView(state, td) {
    const menuOpen = !!state.ui.profileMenu && td.hasMultiple && td.canInteract;
    const hasProfiles = td.hasProfiles;
    const opened = td.openedProfileInfo;
    let circle;
    if (hasProfiles) {
      circle = `<button type="button" class="w1412-home-circle ${td.confirmed ? 'is-confirmed' : ''}" data-action="1412-tunnel-toggle"
        data-testid="tunnel-circle" ${td.circleDisabled ? 'disabled' : ''}>
        <span class="w1412-home-circle-icon">${svgPower(30)}</span><span class="w1412-home-circle-text">${esc(td.actionText)}</span>
      </button>`;
    } else {
      circle = `<button type="button" class="w1412-home-circle is-add" data-action="1412-tunnel-add" data-testid="tunnel-add"
        ${td.canInteract ? '' : 'disabled'}>
        <span class="w1412-home-circle-icon"><svg viewBox="0 0 24 24" width="30" height="30" aria-hidden="true"><path d="M 12,2 V 22 M 2,12 H 22" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"/></svg></span>
        <span class="w1412-home-circle-text">Добавить сервер</span>
      </button>`;
    }

    let profileBlock = '';
    if (hasProfiles) {
      const inner = `<span class="w1412-profile-icon" aria-hidden="true">▤</span>
        <span class="w1412-profile-text"><span class="w1412-profile-caption">Основной сервер</span>
          <span class="w1412-profile-value" data-testid="tunnel-profile-name">${esc(td.profileLabel)}</span></span>
        ${td.hasMultiple ? `<span class="w1412-profile-chevron" aria-hidden="true">${svgChevron()}</span>` : ''}`;
      const card = td.hasMultiple
        ? `<button type="button" class="w1412-profile-card" data-action="1412-profile-toggle" data-testid="tunnel-profile-card"
            aria-haspopup="listbox" aria-expanded="${menuOpen}" ${td.profileDisabled ? 'disabled' : ''}>${inner}</button>`
        : `<div class="w1412-profile-card is-static" data-testid="tunnel-profile-card">${inner}</div>`;
      const menu = menuOpen ? `<div class="w1412-profile-menu" role="listbox" aria-label="Основной сервер" data-testid="tunnel-profile-menu">
        ${td.usable.map((profile) => `<button type="button" role="option" class="w1412-profile-option" aria-selected="${profile.id === td.primary.id}"
          data-action="1412-profile-select" data-profile-id="${esc(profile.id)}" data-testid="tunnel-profile-option-${esc(profile.id)}">${esc(T.selectionLabel(profile))}</button>`).join('')}
      </div>` : '';
      profileBlock = `<div class="w1412-profile-wrap">${card}${menu}</div>`;
    }

    const toggle = hasProfiles ? `<button type="button" class="w1412-split-toggle ${td.split ? 'is-checked' : ''}" role="switch"
      aria-checked="${td.split}" aria-label="Раздельное туннелирование" data-action="1412-tunnel-split" data-testid="tunnel-split"
      ${td.toggleDisabled ? 'disabled' : ''}><span class="w1412-split-track" aria-hidden="true"><span class="w1412-split-thumb"></span></span>
      <span class="w1412-split-label">Раздельное туннелирование</span></button>` : '';

    return `<div class="w1412-home-page" data-testid="tunnel-screen">
      <div class="w1412-page-header">
        <h1 class="w1412-page-title">Туннель</h1>
        <button type="button" class="w1412-service-button" data-action="1412-open-service-settings"
          data-testid="service-status">${esc(td.windowsServiceText)}</button>
      </div>
      <div class="w1412-home-scroll" data-scroll-key="tunnel" data-testid="tunnel-scroll">
        <div class="w1412-home-stack">
          ${M.win1412settingsview ? M.win1412settingsview.updateNotice(state) : ''}
          <div class="w1412-home-circle-row">${circle}</div>
          <div class="w1412-home-status" role="status" aria-live="polite">
            <span class="w1412-home-dot" aria-hidden="true"></span><span data-testid="tunnel-status">${esc(td.statusText)}</span>
          </div>
          ${td.showCompatibility ? `<button type="button" class="w1412-btn w1412-compat" data-action="1412-compat" data-testid="tunnel-compatibility" ${td.canRequestCompatibility ? '' : 'disabled'}>${esc(td.compatibilityText)}</button>` : ''}
          ${td.protocolMismatch ? `<button type="button" class="w1412-btn w1412-protocol-link" data-action="1412-open-protocol-settings" data-testid="tunnel-open-settings" ${td.canInteract ? '' : 'disabled'}>Открыть настройки</button>` : ''}
          ${opened ? `<div class="w1412-opened" data-testid="tunnel-opened">${esc(opened.text)}</div>` : ''}
          ${profileBlock}
          ${toggle}

        </div>
      </div>
    </div>`;
  }

  function serversView(state, td) {
    const tabs = [['vpn', 'Мои серверы'], ['admin', 'Администрирование']].map(([key, label]) =>
      `<button type="button" role="tab" aria-selected="${state.serversTab === key}" class="w1412-page-tab ${state.serversTab === key ? 'is-active' : ''}"
        data-action="1412-servers-tab" data-tab="${key}" data-testid="servers-tab-${key}">${label}</button>`).join('');
    const sv = M.win1412serversview;
    const body = sv ? (state.serversTab === 'vpn' ? sv.vpnTab(state) : sv.adminTab(state)) : '';
    const isAdmin = state.serversTab === 'admin';
    if (isAdmin && state.adminView === 'card') {
      return `<div class="w1412-servers-page" data-testid="servers-screen">
        <div class="w1412-servers-body is-admin is-details">${sv ? sv.notice(state) : ''}${body}</div>
      </div>`;
    }
    const heading = `<div class="w1412-servers-heading ${isAdmin ? 'is-admin' : 'is-vpn'}">
      ${isAdmin ? '<button type="button" class="w1412-sv-back-my" data-action="1412-sv-back-to-my-servers" data-testid="servers-back-to-my-servers">‹ Назад</button>' : ''}
      <h1 class="w1412-page-title w1412-servers-title">Серверы</h1>
    </div>`;
    return `<div class="w1412-servers-page${isAdmin ? ' is-admin-list' : ''}" data-testid="servers-screen">
      ${heading}
      <div class="w1412-page-tabs" role="tablist" aria-label="Серверы">${tabs}</div>
      <div class="w1412-servers-body ${state.serversTab === 'admin' ? 'is-admin' : 'is-vpn'}">${sv ? sv.notice(state) : ''}${body}</div>
    </div>`;
  }

  function invitationsHeader(state) {
    const tabs = N.ADMIN_TABS.map(([key, label]) => `<button type="button" role="tab" aria-selected="${state.adminSection === key}"
      class="w1412-admin-tab ${state.adminSection === key ? 'is-active' : ''}" data-action="1412-admin-tab" data-tab="${key}"
      data-testid="admin-tab-${key}">${esc(label)}</button>`).join('');
    return `<div class="w1412-admin-header">
      <div class="w1412-admin-title-row">
        <button type="button" class="w1412-back-btn" data-action="1412-admin-back" data-testid="admin-back">‹ Назад</button>
        <h1 class="w1412-admin-heading">Управление сервером</h1>
      </div>
      <div class="w1412-admin-context" data-testid="admin-context">${esc(state.server.name)} · ${esc(state.server.channel)}</div>
      <div class="w1412-admin-tabs" role="tablist" aria-label="Разделы управления сервером">${tabs}</div>
    </div>`;
  }

  function invitationEditor(state) {
    const ed = state.invitations.editor;
    const edit = ed.mode === 'edit';
    return `<div class="w1412-clients-root">
      <div class="w1412-editor ${edit ? "" : "w1412-issue"}" data-testid="invitation-editor">
        <button type="button" class="w1412-btn w1412-editor-back" data-action="1412-editor-cancel" data-testid="editor-back">‹ К приглашениям</button>
        <h2 class="w1412-editor-title">${edit ? 'Изменить приглашение' : 'Новое приглашение'}</h2>
        <div class="w1412-editor-identity">ID ${esc(edit ? ed.id : 'будет создан после выдачи')}</div>
        <div class="w1412-editor-grid">
          <label class="w1412-field"><span>Имя устройства или получателя</span>
            <input type="text" data-change="1412-editor-name" data-testid="editor-name" value="${esc(ed.name)}" autocomplete="off"></label>
          <label class="w1412-field w1412-field-limit"><span>Лимит подключений (0 — общий)</span>
            <input type="text" inputmode="numeric" data-change="1412-editor-limit" data-testid="editor-limit" value="${esc(ed.limit)}" autocomplete="off"></label>
          <label class="w1412-field w1412-field-days"><span>${edit ? 'Срок в днях (0 — бессрочно, пусто — без изменения)' : 'Срок в днях (от 1)'}</span>
            <input type="text" inputmode="numeric" data-change="1412-editor-days" data-testid="editor-days" value="${esc(ed.days)}" autocomplete="off"></label>
        <div class="w1412-issue-role"><label class="w1412-check w1412-editor-check"><input type="checkbox" data-change="1412-editor-role" data-testid="editor-role" ${ed.role ? 'checked' : ''}> Администратор</label>
        ${edit ? '' : '<div class="w1412-sv-hint">' + (ed.role ? 'Один администратор на одном устройстве. Может управлять и удалять MIGA с подтверждением.' : 'Только подключение к VPN.') + '</div>'}
        </div></div>
        <div class="w1412-editor-error" role="alert" data-testid="editor-error">${esc(ed.error || '')}</div>
        <div class="w1412-editor-actions">
          ${edit ? `<button type="button" class="w1412-btn is-primary-quick" data-action="1412-editor-save" data-testid="editor-save">Сохранить изменения</button>`
            : `<button type="button" class="w1412-btn is-primary-quick" data-action="1412-editor-save" data-testid="editor-save">Выдать доступ</button>`}
          ${edit ? '<button type="button" class="w1412-btn" data-action="1412-boundary" data-target="Отключение сеансов">Отключить текущие сеансы…</button>' : ''}
          ${edit ? '<button type="button" class="w1412-btn" data-action="1412-boundary" data-target="Отзыв доступа">Отозвать доступ…</button>' : ''}
        </div>
      </div>
    </div>`;
  }

  function invitationList(state) {
    const inv = state.invitations;
    const rows = inv.rows.map((row) => `<button type="button" class="w1412-inv-row" role="option" aria-label="${esc(N.invitationDisplay(row))}"
      data-action="1412-invite-edit" data-invite-id="${esc(row.id)}" data-testid="inv-row-${esc(row.id)}">
      <span class="w1412-inv-icon" aria-hidden="true">${esc(N.initialOf(row.name))}</span>
      <span class="w1412-inv-info"><span class="w1412-inv-name">${esc(row.name)}</span><span class="w1412-inv-access">${esc(N.invitationAccess(row))}</span></span>
      <span class="w1412-inv-count">${esc(N.invitationCount(row))}</span>
    </button>`).join('');
    const settings = inv.settingsExpanded ? `<div class="w1412-settings-controls" data-testid="inv-settings-controls">
        <label class="w1412-settings-field" for="inv-max-sessions">Максимум подключений сервера (1–512)
          <input id="inv-max-sessions" type="text" inputmode="numeric" data-change="1412-max-sessions" data-testid="inv-max-sessions" value="${esc(inv.maxSessionsDraft)}" autocomplete="off">
        </label>
        <button type="button" class="w1412-btn" data-action="1412-save-limit" data-testid="inv-save-limit">Сохранить лимит сервера</button>
      </div>` : '';
    const error = inv.lastRefresh ? `<span class="w1412-refresh-note" data-testid="inv-refresh-note">Обновлено ${esc(inv.lastRefresh)}</span>` : '';
    return `<div class="w1412-clients-root" data-testid="invitations-root">
      <div class="w1412-clients-list-pane">
        <div class="w1412-clients-toolbar">
          <button type="button" class="w1412-btn is-primary-quick is-new-invite" data-action="1412-new-invite" data-testid="invitations-new">Новое приглашение</button>
          <button type="button" class="w1412-btn is-refresh-invites" data-action="1412-refresh-invites" data-testid="invitations-refresh">Обновить приглашения</button>
          ${error}
        </div>
        <div class="w1412-inv-list-wrap">
          <div class="w1412-inv-list" role="listbox" aria-label="Приглашения" aria-orientation="vertical" tabindex="0" data-testid="invitations-list">${rows}</div>
          <div class="w1412-inv-scroll-thumb" aria-hidden="true" data-testid="invitations-scroll-thumb"></div>
        </div>
      </div>
      <div class="w1412-settings-group">
        <div class="w1412-inv-summary">
          <div class="w1412-limit-title" data-testid="invitations-general-limit">Общий лимит · ${esc(inv.maxSessions)}</div>
          <button type="button" class="w1412-btn w1412-config-btn" data-action="1412-config-toggle" data-testid="invitations-configure"
            aria-expanded="${inv.settingsExpanded}">${inv.settingsExpanded ? 'Свернуть' : 'Настроить'}</button>
        </div>
        ${settings}
      </div>
    </div>`;
  }

  function invitationsView(state) {
    let body;
    if (state.access37 && state.adminSection === 'clients' && M.win1412servers.selectedRecord(state)?.demo37) {
      body = root.access37.clients();
    } else if(state.access37?.stats41 && state.adminSection==='sessions') {
      const sessions=M.win1412servers.selectedRecord(state).demo37.sessions41;
      body='<div class="a37 a37-panel">'+(state.access37.fault==='stats'?'Нет данных · сервер не ответил':sessions.map(x=>'<p>'+x+'</p>').join('')||'Нет активных подключений')+'</div>';
    } else if (state.adminSection !== 'clients') {
      body = M.win1412serversview ? M.win1412serversview.adminSectionView(state) : '';
    } else if (M.win1412adminaccessview && M.win1412adminaccess && M.win1412adminaccess.hasModern(state)) {
      body = M.win1412adminaccessview.clientsView(state);
    } else if (state.invitations.editor) {
      body = invitationEditor(state);
    } else {
      body = invitationList(state);
    }
    return `<div class="w1412-inv-frame" data-testid="invitations-screen">
      ${invitationsHeader(state)}
      ${M.win1412serversview ? M.win1412serversview.notice(state) : ''}${body}
    </div>`;
  }

  function preferencesView(state) {
    const pref = state.themePreference;
    return `<div class="w1412-stub-page" data-testid="preferences-screen">
      <h1 class="w1412-page-title">Настройки</h1>
      <div class="w1412-settings-card">
        <label class="w1412-theme-row" for="w1412-theme-select"><span>Тема</span>
          <select id="w1412-theme-select" data-change="1412-theme-preference" data-testid="settings-theme">
            <option value="system" ${pref === 'system' ? 'selected' : ''}>Как в системе</option>
            <option value="light" ${pref === 'light' ? 'selected' : ''}>Светлая</option>
            <option value="dark" ${pref === 'dark' ? 'selected' : ''}>Тёмная</option>
          </select>
        </label>
        <p class="w1412-stub-copy">В этом срезе доступен только переключатель темы из раздела «Настройки»; остальные настройки не входят в контрольную точку 1.4.12.</p>
      </div>
    </div>`;
  }
  function stubView(state, title) {
    return `<div class="w1412-stub-page" data-testid="${state.section}-screen">
      <h1 class="w1412-page-title">${esc(title)}</h1>
      <div class="w1412-settings-card"><p class="w1412-stub-copy">Раздел «${esc(title)}» не входит в контрольный срез 1.4.12. Оболочка, тема, переходы «Туннель» ↔ «Серверы» и экран приглашений доступны.</p></div>
    </div>`;
  }

  function boundaryOverlay(state, theme) {
    if (!state.ui.boundary) return '';
    return `<div class="w1412-boundary-backdrop">
      <div class="w1412-boundary-dialog" role="dialog" aria-modal="true" aria-labelledby="w1412-boundary-title" data-testid="boundary-dialog">
        <div class="w1412-boundary-kicker">Граница контрольного среза 1.4.12</div>
        <h2 id="w1412-boundary-title">${esc(state.ui.boundary)}</h2>
        <p>Это действие относится к экрану вне текущего среза. Показана только оболочка MIGA 1.4.12; данные и поведение синтетические.</p>
        <button type="button" class="w1412-btn" data-action="1412-boundary-close" data-testid="boundary-close">Понятно</button>
      </div>
    </div>`;
  }
  function alertOverlay(state) {
    const alert = state.ui.alert;
    if (!alert) return '';
    const isError = alert.kind === 'error';
    return `<div class="w1412-boundary-backdrop w1412-alert-backdrop">
      <div class="w1412-boundary-dialog w1412-alert-dialog ${isError ? 'is-error' : ''}" role="alertdialog" aria-modal="true"
        aria-labelledby="w1412-alert-title" data-testid="tunnel-alert" data-kind="${esc(alert.kind)}">
        <div class="w1412-boundary-kicker">${isError ? 'Ошибка' : alert.kind === 'warning' ? 'Предупреждение' : 'Сообщение'} MIGA</div>
        <h2 id="w1412-alert-title" data-testid="tunnel-alert-title">${esc(alert.title || 'MIGA')}</h2>
        <p data-testid="tunnel-alert-message">${esc(alert.message)}</p>
        ${alert.kind==='closing' ? '<button class="w1412-btn" data-action="1412-close-save" data-testid="close-save">Сохранить</button> <button class="w1412-btn" data-action="1412-close-discard" data-testid="close-discard">Не сохранять</button>' : ''}
        <button type="button" class="w1412-btn" data-action="1412-alert-close" data-testid="tunnel-alert-close">${alert.kind==='closing'?'Отмена':'ОК'}</button>
      </div>
    </div>`;
  }

  function render(state) {
    const theme = N.resolveTheme(state);
    const td = N.tunnelDerived(state);
    let main;
    if (state.section === 'tunnel') main = tunnelView(state, td);
    else if (state.section === 'servers') main = (state.serversTab === 'admin' && state.adminView === 'section') ? invitationsView(state) : serversView(state, td);
    else if (state.section === 'invitations') main = invitationsView(state);
    else if (state.section === 'preferences') main = M.win1412settingsview ? M.win1412settingsview.settingsView(state) : preferencesView(state);
    else if (state.section === 'routes' && M.win1412routingview) main = M.win1412routingview.routesView(state);
    else if (state.section === 'exchange' && M.win1412exchangeview) main = M.win1412exchangeview.exchangeView(state);
    else main = stubView(state, state.section === 'routes' ? 'Маршрутизация' : 'Импорт / Экспорт');
    return `<div class="w1412-app" data-testid="app-frame" data-platform="windows" data-version="1.4.12" data-theme="${theme}"
      data-section="${esc(state.section)}" data-admin-section="${esc(state.adminSection)}"
      style="width:${state.viewport.width}px;height:${state.viewport.height}px">
      <div class="w1412-window${state.windowMaximized ? ' is-maximized' : ''}">
        ${titlebar(state)}
        <div class="w1412-body">
          ${sidebar(state, td)}
          <main class="w1412-main" data-testid="win1412-main">${main}</main>
        </div>
      </div>
      ${boundaryOverlay(state, theme)}
      ${alertOverlay(state)}
      ${state.access37 ? root.access37.overlays() : ''}
      ${M.win1412serversview ? M.win1412serversview.overlays(state) : ''}
      ${M.win1412adminaccessview ? M.win1412adminaccessview.overlays(state) : ''}
      ${M.win1412admindiagnostics ? M.win1412admindiagnostics.overlays(state) : ''}
      ${M.win1412routingview ? M.win1412routingview.overlays(state) : ''}
      ${M.win1412settingsview ? M.win1412settingsview.overlays(state) : ''}
      ${M.win1412exchangeview ? M.win1412exchangeview.overlays(state) : ''}
    </div>`;
  }

  M.win1412view = { render, esc };
})(typeof globalThis !== 'undefined' ? globalThis : this);
