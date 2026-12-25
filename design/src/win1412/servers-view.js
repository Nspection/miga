(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const T = M.win1412tunnel;
  const S = M.win1412servers;
  const esc = (value) => String(value == null ? '' : value)
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;').replace(/'/g, '&#39;');

  function button(label, action, attrs) {
    return `<button type="button" class="w1412-btn w1412-sv-button" data-action="${action}" ${attrs || ''}>${esc(label)}</button>`;
  }
  function notice(state) {
    const n = state.serversAdmin && state.serversAdmin.notice;
    if (!n) return '';
    return `<div class="w1412-sv-notice is-${esc(n.kind || 'info')}" role="status" data-testid="sv-notice">
      <span><strong>${esc(n.title || 'MIGA')}</strong> ${esc(n.text || '')}</span>
      <button type="button" data-action="1412-sv-notice-close" data-testid="sv-notice-close" aria-label="Закрыть сообщение">×</button>
    </div>`;
  }

  function vpnMenu(state, p, row) {
    const id = esc(p.id);
    return `<div class="w1412-sv-rowmenu" role="menu" data-testid="vpn-menu-${id}" aria-label="Действия сервера">
      <button type="button" role="menuitem" data-action="1412-sv-vpn-action" data-act="rename" data-id="${id}" ${p.isBusy ? 'disabled' : ''}>Переименовать…</button>
      <button type="button" role="menuitem" data-action="1412-sv-vpn-action" data-act="share" data-id="${id}" ${row.canShare ? '' : 'disabled'}>Поделиться</button>
      <button type="button" role="menuitem" data-action="1412-sv-vpn-action" data-act="invitation" data-id="${id}" ${p.isBusy ? 'disabled' : ''}>${esc(row.invitationTitle)}…</button>
      <div class="w1412-sv-rowmenu-sep" role="separator"></div>
      <button type="button" role="menuitem" data-action="1412-sv-vpn-action" data-act="routes" data-id="${id}">Посмотреть правила маршрутизации</button>
      ${row.canManage ? `<button type="button" role="menuitem" data-action="1412-sv-vpn-action" data-act="management" data-id="${id}" ${row.managementEnabled ? '' : 'disabled'}>Открыть управление сервером</button>` : ''}
      <button type="button" role="menuitem" data-action="1412-sv-vpn-action" data-act="remove" data-id="${id}">Удалить подключение с этого устройства</button>
    </div>`;
  }

  function vpnRow(state, p) {
    const row = S.profileRow(state, p);
    const id = esc(p.id);
    const menuOpen = state.serversAdmin.rowMenu && state.serversAdmin.rowMenu.kind === 'vpn' && state.serversAdmin.rowMenu.id === p.id;
    return `<div class="w1412-vpn-row" data-testid="vpn-row-${id}">
      <button type="button" class="w1412-sv-vpn-main" data-action="1412-sv-vpn-rename" data-id="${id}" ${p.isBusy ? 'disabled' : ''}
        aria-label="Переименовать сервер ${esc(p.name)}">
        <span class="w1412-vpn-avatar" aria-hidden="true">${esc(row.initial)}</span>
        <span class="w1412-vpn-info"><span class="w1412-vpn-name" data-testid="vpn-row-name-${id}">${esc(p.name)}</span>
          <span class="w1412-vpn-address" data-testid="vpn-row-address-${id}">${esc(p.serverIp)} · ${esc(row.status)}</span></span>
      </button>
      ${state.access37 && p.access37 ? root.access37.shortcut(p) : ''}
      <label class="w1412-check w1412-sv-vpn-check"><input type="checkbox" data-change="1412-sv-vpn-enabled" data-id="${id}" data-testid="vpn-row-enabled-${id}" ${p.enabled ? 'checked' : ''} ${p.isBusy ? 'disabled' : ''}> Активен</label>
      <button type="button" class="w1412-btn w1412-sv-row-share" data-action="1412-sv-vpn-action" data-act="share" data-id="${id}"
        data-testid="vpn-row-share-${id}" title="Поделиться доступом" ${row.canShare ? '' : 'disabled'}>Поделиться</button>
      <button type="button" class="w1412-icon-btn w1412-sv-ellipsis" data-action="1412-sv-vpn-menu" data-id="${id}"
        data-testid="vpn-row-menu-${id}" aria-label="Действия сервера" title="Действия сервера" aria-haspopup="menu" aria-expanded="${menuOpen}">⋯</button>
    </div>`;
  }

  function vpnTab(state) {
    const rows = T.routeClientProfiles(state.tunnel);
    return `<div class="w1412-sv-page" data-testid="vpn-servers">
      <div class="w1412-sv-toolbar"><button type="button" class="w1412-btn" data-action="1412-sv-open-add-server" data-testid="sv-add-server-button">Добавить сервер</button></div>
      ${rows.length
        ? `<div class="w1412-sv-vpn-list" data-testid="sv-vpn-list">${rows.map((p) => vpnRow(state, p)).join('')}</div>`
        : `<div class="w1412-sv-empty" data-testid="sv-vpn-empty">Нет VPN-профилей. Добавьте сервер по приглашению.</div>`}
    </div>`;
  }

  function adminMenu(state, r) {
    const id = esc(r.id);
    return `<div class="w1412-sv-rowmenu" role="menu" data-testid="admin-menu-${id}" aria-label="Действия сервера">
      <button type="button" role="menuitem" data-action="1412-sv-admin-action" data-act="open" data-id="${id}">${r.vpnAtSameHostId ? 'Открыть управление по SSH' : 'Открыть управление'}</button>
      ${r.vpnAtSameHostId ? `<button type="button" role="menuitem" data-action="1412-sv-admin-action" data-act="open-miga" data-id="${id}">Открыть управление по MIGA</button>` : ''}
      <button type="button" role="menuitem" data-action="1412-sv-admin-action" data-act="rename" data-id="${id}" ${r.isAvailable !== false ? '' : 'disabled'}>Переименовать</button>
      <button type="button" role="menuitem" data-action="1412-sv-admin-action" data-act="remove" data-id="${id}" ${r.canRemove ? '' : 'disabled'}>Удалить из администрирования</button>
    </div>`;
  }

  function adminRow(state, r) {
    const id = esc(r.id);
    const menuOpen = state.serversAdmin.rowMenu && state.serversAdmin.rowMenu.kind === 'admin' && state.serversAdmin.rowMenu.id === r.id;
    const selected = state.adminView === 'list' && state.serversAdmin.selectedId === r.id;
    return `<div class="w1412-sv-admin-row${selected ? ' is-selected' : ''}" data-testid="admin-row-${id}">
      <button type="button" class="w1412-sv-admin-open" data-action="1412-sv-admin-open" data-id="${id}" title="${esc(r.situation)}" ${r.isAvailable === false ? 'disabled' : ''}>
        <span class="w1412-vpn-avatar" aria-hidden="true">${esc((String(r.displayName).trim()[0] || '·').toUpperCase())}</span>
        <span class="w1412-sv-admin-row-text"><span class="w1412-sv-admin-row-name">${esc(r.displayName)}</span>
          <span class="w1412-sv-admin-row-note">${esc(r.listLabel)}</span></span>
      </button>
      <span class="w1412-sv-admin-chevron" aria-hidden="true">›</span>
      <button type="button" class="w1412-icon-btn w1412-sv-ellipsis" data-action="1412-sv-admin-menu" data-id="${id}"
        data-testid="admin-row-menu-${id}" aria-label="Действия сервера" title="Действия сервера" aria-haspopup="menu" aria-expanded="${menuOpen}">⋯</button>
    </div>`;
  }

  function adminList(state) {
    const rows = state.serversAdmin.records.map((r) => S.recordRow(state, r));
    return `<div class="w1412-sv-page" data-testid="admin-tab">
      <div class="w1412-vps-card w1412-sv-admin-list" data-testid="sv-admin-list-card">
        <div class="w1412-sv-toolbar">
          <button type="button" class="w1412-btn" data-action="1412-sv-admin-add" data-testid="sv-admin-add">Добавить сервер</button>
          <button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-import-admin" data-testid="sv-admin-import">Импорт приглашения</button>
        </div>
        ${rows.length ? `<div class="w1412-sv-admin-rows" data-testid="sv-admin-rows">${rows.map((r) => adminRow(state, r)).join('')}</div>`
          : `<div class="w1412-sv-empty" data-testid="sv-admin-empty">Нет сохранённых серверов</div>`}
        <div class="w1412-sv-admin-footer">
          <button type="button" class="w1412-sv-admin-importrow" data-action="1412-sv-admin-port-import" data-testid="sv-admin-port-import">
            <span class="w1412-sv-admin-importarrow" aria-hidden="true">↓</span>
            <span class="w1412-sv-admin-importtext"><span class="w1412-sv-admin-importtitle">Импорт обновления портов</span><span class="w1412-sv-admin-importsub">Подписанный пакет .miga-ports</span></span>
            <span class="w1412-sv-admin-importchevron" aria-hidden="true">›</span>
          </button>
        </div>
      </div>
    </div>`;
  }

  function adminEditor(state, d) {
    return `<div class="w1412-admin-card-page" data-testid="admin-card" data-draft="true">
      <div class="w1412-sv-card-top"><button type="button" class="w1412-back-btn" data-action="1412-admin-back" data-testid="admin-card-back">‹ Назад</button><h2>Управление VPS</h2></div>
      <div class="w1412-vps-card w1412-ssh-add">
        <h3>SSH владельца</h3>
        <div class="w1412-sv-form-grid">
          <label>Название сервера<input type="text" data-change="1412-sv-admin-draft" data-field="displayName" data-testid="sv-draft-name" value="${esc(d.displayName)}" autocomplete="off"></label>
          <label>Адрес сервера<input type="text" data-change="1412-sv-admin-draft" data-field="host" data-testid="sv-draft-host" value="${esc(d.host)}" autocomplete="off"></label>
          <label>Пользователь SSH<input type="text" data-change="1412-sv-admin-draft" data-field="sshUser" data-testid="sv-draft-user" value="${esc(d.sshUser)}" autocomplete="off"></label>
          <label>Пароль SSH<input type="password" data-change="1412-sv-admin-draft" data-field="sshPassword" data-testid="sv-draft-password" value="${esc(d.sshPassword)}" autocomplete="off"></label>
        </div>
        <label class="ssh-remember"><input type="checkbox" data-change="1412-sv-admin-draft" data-field="saveSshPassword" data-testid="sv-draft-remember"${d.saveSshPassword ? ' checked' : ''}>Сохранить пароль SSH на этом устройстве</label>
        <mirror-picker mode="owner"></mirror-picker>
        <button type="button" data-action="1412-sv-admin-save" data-testid="sv-admin-save">Добавить</button>
      </div>
    </div>`;
  }

  function maintenanceActions(record, page = false) {
    const r = record;
    const mnt = record.maintenance || {};
    const mntBusy = mnt.status === 'running';
    const mntPending = !!mnt.pending;
    const MA = M.win1412adminmaintenance;
    const inviteMaintenance = !!(MA && MA.isVpnUpdate(record));
    const sshInstalled = !!(MA && MA.hasConfirmedSsh(record) && record.showDashboard !== false && !record.showInstallation && record.service && record.service.version);
    let maintenanceButtons = '';
    if (mntPending) maintenanceButtons = `<button type="button" class="w1412-btn" data-action="1412-sv-mnt-check-outcome" data-id="${esc(r.id)}" data-testid="admin-maintenance-check-outcome">Проверить исход обновления</button>`;
    else if (inviteMaintenance || sshInstalled) {
      if (inviteMaintenance || r.updateAvailable || page) maintenanceButtons += `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="update-miga" data-id="${esc(r.id)}" data-testid="admin-update-miga"${mntBusy || (!inviteMaintenance && !r.updateAvailable && !r.bundleAvailable) ? ' disabled' : ''}>Обновить MIGA</button>`;
      maintenanceButtons += `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="reinstall-miga" data-id="${esc(r.id)}" data-testid="admin-reinstall-miga"${mntBusy ? ' disabled' : ''}>Переустановить с сохранением данных</button>`;
    }
    return maintenanceButtons;
  }
  function adminCard(state, record) {
    if (record.draft) return adminEditor(state, record);
    const r = S.recordRow(state, record);
    const p = S.findProfile(state, record.profileInternalId);
    const mntBusy = record.maintenance?.status === 'running';
    const device = root.device30?.forCard(record);
    const extraButtons = [
      device?.commands || '',
      !device && (r.canConnectDevice || (r.showDashboard && M.win1412admindirect && M.win1412admindirect.candidates(r).length > 0)) ? button('Подключить это устройство', '1412-sv-admin-action', `data-act="connect-device" data-id="${esc(r.id)}" data-testid="admin-connect-device"`) : '',
      !device && r.canShareHidden ? button('Поделиться', '1412-sv-admin-action', `data-act="share-hidden" data-id="${esc(r.id)}"`) : '',
      button('Импорт обновления портов', '1412-sv-admin-action', `data-act="import-ports" data-id="${esc(r.id)}" data-testid="admin-import-ports"`),
      `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="rename" data-id="${esc(r.id)}" data-testid="admin-rename">Переименовать</button>`,
      p ? `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="replace-invite" data-id="${esc(r.id)}" data-testid="admin-replace-invite">Заменить приглашение администратора</button>` : '',
      device || record.maintenanceOnVpnPage ? '' : maintenanceActions(record),
      M.win1412adminconditions ? M.win1412adminconditions.view(state, record) : '',
    ].join('');
    const removal = [
      r.canRemoveViaSsh ? `<button type="button" class="w1412-btn w1412-sv-danger" data-action="1412-sv-admin-action" data-act="remove-miga" data-id="${esc(r.id)}" data-testid="admin-remove-miga">Полностью удалить MIGA с VPS</button>` : '',
      r.canRemoveByInvitation ? `<button type="button" class="w1412-btn w1412-sv-danger" data-action="1412-sv-admin-action" data-act="remove-miga" data-id="${esc(r.id)}" data-testid="admin-remove-by-invitation">Полностью удалить MIGA с VPS</button>` : '',
      r.showRemovalPlan ? `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="removal-plan" data-id="${esc(r.id)}" data-testid="admin-removal-plan">План полного удаления…</button>` : ''
    ].join('');
    const removeButton = `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="remove" data-id="${esc(r.id)}" data-testid="admin-remove">Удалить из администрирования</button>`;
    const stateButtons = r.showDashboard
      ? `<div class="w1412-sv-actions-row">
          <button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="check-status" data-id="${esc(r.id)}" data-testid="admin-check-status">Проверить состояние</button>
          ${removeButton}
        </div>`
      : r.showInstallation
        ? `<div class="w1412-sv-actions-row">
            <button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-admin-action" data-act="install-miga" data-id="${esc(r.id)}" data-testid="admin-install-miga"${mntBusy ? ' disabled' : ''}>Установить MIGA</button>
            <button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="check-status" data-id="${esc(r.id)}" data-testid="admin-check-status">Проверить состояние</button>
            ${removeButton}
          </div>`
        : `<div class="w1412-sv-actions-row">${removeButton}</div>`;
    const quickList = record.retry41 ? '<div data-retry41></div>' : r.showDashboard
      ? `<div class="w1412-sv-quick-list">
            <button type="button" class="w1412-btn w1412-sv-quick" data-action="1412-sv-open-section" data-section="clients" data-testid="open-server-management"><span aria-hidden="true">☷</span> Управление сервером</button>
            <button type="button" class="w1412-btn w1412-sv-quick" data-action="1412-sv-admin-action" data-act="open-vpn" data-id="${esc(r.id)}" data-testid="admin-open-vpn"><span aria-hidden="true">↻</span> Управление VPN</button>
            <button type="button" class="w1412-btn w1412-sv-quick" data-action="1412-sv-admin-action" data-act="open-site" data-id="${esc(r.id)}" data-testid="admin-open-site" ${r.siteAvailable ? '' : 'disabled'}><span aria-hidden="true">↗</span> Сайт загрузок</button>
          </div>`
      : '';
    const ownerSelect = r.ownerUsers && r.ownerUsers.length > 1
      ? `<label class="w1412-sv-field"><span>Запись SSH</span><select data-change="1412-sv-owner" data-testid="admin-owner-select">${r.ownerUsers.map((u) => `<option value="${esc(u)}" ${u === r.sshUser ? 'selected' : ''}>${esc(u)}@${esc(r.host)}:22</option>`).join('')}</select></label>`
      : '';
    const backup=state.access37?.backupId===record.id ? state.access37 : null;
    const sshReady=backup?.sshRoute;
    const combined=!!(record.profileInternalId && (record.invitationOnly37||backup));
    const sshPicker=combined && (record.fixedEntry37||backup) && (record.hasSsh||record.ownerEditor)
      ? `<div data-ssh37><mirror-picker mode="admin" target="${backup?'backup-ssh37':'ssh-'+esc(record.id)}"></mirror-picker></div>` : '';
    return `<div class="w1412-admin-card-page w1412-sv-admin-card" data-testid="admin-card" data-card-id="${esc(r.id)}">
      <div class="w1412-sv-card-top"><button type="button" class="w1412-back-btn" data-action="1412-admin-back" data-testid="admin-card-back">‹ Назад</button><h2>Управление VPS</h2></div>
      <div class="w1412-vps-card w1412-sv-card-main">
          <div class="w1412-sv-card-line"><h3 data-testid="admin-card-title">${esc(r.displayName)}</h3><span class="w1412-sv-ip">${esc(r.host)}</span></div>
          ${backup&&record.profileInternalId?`<div class="w1412-sv-channel">По приглашению · Администратор · Через зеркало ${esc(backup.entryLabel)}</div>
          <div class="w1412-sv-actions-row">
            <span role="status" class="w1412-sv-danger">${backup.retried?'Зеркало по-прежнему недоступно':'Зеркало недоступно'}</span>
            <button type="button" class="w1412-btn" data-do37="retryGrant">Повторить</button>
            ${removeButton}
          </div>`:`          <div class="w1412-sv-channel" data-testid="admin-card-channel">${esc(r.channelLabel)}</div>
          <div class="w1412-sv-situation" data-testid="admin-card-situation">${esc(r.situation)}</div>
          ${stateButtons}
          ${record.fixedEntry37?'':backup?'<div data-ssh37><mirror-picker mode="admin" target="backup-ssh37"></mirror-picker></div>':`<mirror-picker mode="admin" target="${esc(record.localMirrorKey37||record.id)}"></mirror-picker>`}
`}
          ${M.win1412admindirect ? M.win1412admindirect.view(state, record) : ''}
          ${M.win1412adminoperations ? M.win1412adminoperations.view(state, record) : ''}
          ${M.win1412adminmaintenance ? M.win1412adminmaintenance.view(state, record) : ''}
          ${M.win1412adminremoval ? M.win1412adminremoval.view(state, record) : ''}
          ${record.miga26Card ? `<div class="w1412-sv-miga26-ops" data-testid="vps-miga26-ops">
            ${record.busy ? `<div class="w1412-sv-miga26-busy" role="status" data-testid="vps-busy-banner">
              <span>Выполняется операция: ${esc(record.activeOperationLabel || 'обновление службы MIGA')}…</span>
              <button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-miga26-op-finish" data-id="${esc(r.id)}" data-testid="vps-finish-operation">Завершить операцию</button>
            </div>` : `<div class="w1412-sv-actions-row">
              <button type="button" class="w1412-btn" data-action="1412-sv-miga26-op-start" data-id="${esc(r.id)}" data-testid="vps-start-operation">Запустить операцию на VPS</button>
              <button type="button" class="w1412-btn" data-action="1412-sv-miga26-pending-add" data-id="${esc(r.id)}" data-testid="vps-add-pending">Смоделировать неподтверждённый исход</button>
            </div>`}
          </div>` : ''}
        </div>
      <div class="w1412-sv-card-grid">
        ${backup&&record.hasSsh&&!sshReady?`<div class="w1412-vps-card w1412-sv-owner-card">
          <h3>Управление не подключено</h3>
          <div class="w1412-sv-owner-summary">Подключитесь по SSH напрямую или через другое зеркало.${record.profileInternalId?' Приглашение сохранится.':''}</div>
        </div>`:backup&&!record.hasSsh?`<div class="w1412-vps-card">Управление по приглашению недоступно.</div>`:backup?`<div class="w1412-vps-card">${quickList||'<button class="w1412-btn" data-action="1412-sv-open-section" data-section="clients">Управление сервером</button>'}</div>`:''}
        ${!backup&&quickList ? '<div class="w1412-vps-card">' + quickList + '</div>' : ''}
        <div class="w1412-vps-card w1412-sv-owner-card">
          <h3>SSH владельца</h3>
          ${record.miga26Card ? `<div class="w1412-sv-miga26-edit" data-testid="vps-miga26-edit">
            <div class="w1412-sv-form-grid">
              <label class="w1412-sv-field"><span>Название сервера</span><input type="text" data-change="1412-sv-miga26-field" data-field="draftName" data-id="${esc(r.id)}" data-testid="vps-edit-name" value="${esc(record.draftName ?? r.displayName)}" autocomplete="off"></label>
              <label class="w1412-sv-field"><span>Адрес сервера</span><input type="text" data-change="1412-sv-miga26-field" data-field="draftHost" data-id="${esc(r.id)}" data-testid="vps-edit-host" value="${esc(record.draftHost ?? r.host)}" autocomplete="off"></label>
              <label class="w1412-sv-field"><span>Пользователь SSH</span><input type="text" data-change="1412-sv-miga26-field" data-field="draftSshUser" data-id="${esc(r.id)}" data-testid="vps-edit-user" value="${esc(record.draftSshUser ?? r.sshUser)}" autocomplete="off"></label>
            </div>
            ${record.cardDirty ? `<div class="w1412-sv-actions-row">
              <button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-miga26-card-save" data-id="${esc(r.id)}" data-testid="vps-card-save">Сохранить сервер</button>
              <button type="button" class="w1412-btn" data-action="1412-sv-miga26-card-cancel" data-id="${esc(r.id)}" data-testid="vps-card-cancel">Отменить изменения</button>
            </div>` : ''}
            <div class="w1412-sv-miga26-pw" data-testid="vps-ssh-password-box">
              ${record.sshPasswordEditing ? `<label class="w1412-sv-field"><span>Новый пароль SSH</span><input type="password" data-change="1412-sv-miga26-field" data-field="sshPasswordDraft" data-id="${esc(r.id)}" data-testid="vps-ssh-password-input" value="${esc(record.sshPasswordDraft || '')}" autocomplete="off"></label>
                ${record.sshPasswordError ? `<div class="w1412-sv-error" role="alert" data-testid="vps-ssh-password-error">${esc(record.sshPasswordError)}</div>` : ''}
                <div class="w1412-sv-actions-row">
                  <button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-miga26-ssh-pw-save" data-id="${esc(r.id)}" data-testid="vps-ssh-password-save">Сохранить пароль</button>
                  <button type="button" class="w1412-btn" data-action="1412-sv-miga26-ssh-pw-cancel" data-id="${esc(r.id)}" data-testid="vps-ssh-password-cancel">Отменить замену</button>
                </div>` : `<div class="w1412-sv-miga26-pwrow">
                <span class="w1412-sv-hint">Пароль SSH: ••••••••</span>
                <button type="button" class="w1412-btn" data-action="1412-sv-miga26-ssh-pw-edit" data-id="${esc(r.id)}" data-testid="vps-ssh-password-edit">Изменить пароль</button>
              </div>`}
            </div>
          </div>` : ''}
          ${M.win1412adminowners ? (record.sshOwners?.length > 1 || record.ownerEditor ? M.win1412adminowners.view(state, record, sshPicker) : "") : ownerSelect}
          ${record.ownerEditor&&combined?'':`
          <div class="w1412-sv-owner-summary" data-testid="admin-owner-summary">${backup&&record.hasSsh&&!record.invitationOnly37?`root@${esc(r.host)}:22 · ${sshReady?'подключён '+(sshReady==='напрямую'?'напрямую':'через '+esc(sshReady)):'нет сеанса'}`:esc(r.ownerSummary)}</div>
          ${sshPicker}
          <div class="w1412-sv-actions-row">
            ${backup&&record.hasSsh&&!record.invitationOnly37?`<button type="button" class="w1412-btn" data-do37="backupSsh">${sshReady?'Отключить SSH':'Подключиться по SSH'}</button>`:`            <button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="ssh-toggle" data-id="${esc(r.id)}" data-testid="admin-ssh-toggle" ${(M.win1412adminowners || r.hasSsh) ? '' : 'disabled'}>${esc(r.ownerAction)}</button>`}
            <button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="ssh-credentials" data-id="${esc(r.id)}" data-testid="admin-ssh-credentials" ${r.hasSsh||combined ? '' : 'disabled'}>Реквизиты SSH</button>
          </div>`}
        </div>
      </div>
      <details class="w1412-sv-extras ${device ? "d30" : ""}" data-testid="admin-extras" ${device?.open || ""}>
        <summary>Дополнительные действия</summary>
        <div class="w1412-sv-actions-row">${extraButtons}</div>
        ${device?.feedback || ""}
        ${p ? '<div class="w1412-sv-hint">При замене приглашения администратора VPN и маршруты сохранятся.</div>' : ''}
        ${removal ? `<section class="w1412-full-removal" data-testid="full-removal"><h3>Полное удаление MIGA</h3>
          <div>${r.showRemovalPlan ? 'Можно проверить план. Для удаления нужен SSH владельца.' : 'Требуется подтверждение плана удаления'}</div>${removal}</section>` : ''}
      </details>
    </div>`;
  }

  function vpnManager(state, record) {
    const r = S.recordRow(state, record), ssh = M.win1412adminmaintenance?.hasConfirmedSsh(record);
    const restart = M.win1412adminconditions?.canRestart(record);
    const busy = record.busy || record.maintenance?.status === 'running' || record.maintenance?.pending;
    const action = (key, title, danger = false) =>
      button(title, '1412-sv-vpn-'+key, `data-testid="sv-vpn-${key}" ${busy ? 'disabled' : ''} ${danger ? 'data-danger' : ''}`);
    return `<section class="w1412-vpn-page" data-testid="vpn-manager">
      <div class="w1412-admin-title-row"><button class="w1412-back-btn" data-action="1412-admin-back" data-testid="vpn-back">‹ Назад</button>
        <h1 class="w1412-admin-heading">Управление VPN</h1></div>
      <div class="w1412-admin-context">${esc(r.displayName)} · ${esc(r.channelLabel)}</div>
      <div class="w1412-vpn-panels">
        <section class="w1412-vps-card"><h3 data-testid="vpn-status">${esc(r.situation)}</h3>
          <div>Встроенное управление доступно</div>
          <div class="w1412-sv-actions-row">${restart ? action('restart','Перезапустить MIGA') : ''}
            ${!r.statusUnavailable && r.service.running && r.access?.capabilities?.vpn_control !== false ? action('pause',r.service.paused ? 'Возобновить VPN' : 'Остановить VPN',!r.service.paused) : ''}</div>
        </section>
        <section class="w1412-vps-card"><h3>Обслуживание</h3>
          <div>Ключи, настройки и доступы сохранятся. При аварии или после полного удаления нужен SSH владельца.</div>
          ${maintenanceActions(record,true)}
          ${ssh ? `<div>Выходной интерфейс · ${esc(r.service.outgoing || 'ens192')}</div>${action('service',r.service.running ? 'Остановить службу' : 'Запустить службу',r.service.running)}` : ''}
        </section>
      </div>${M.win1412adminmaintenance?.view(state, record) || ''}</section>`;
  }
  function adminTab(state) {
    if (state.serversAdmin?.modal?.type === 'site-manager' && M.win1412downloadsite) return M.win1412downloadsite.render(state,state.serversAdmin.modal,true);
    if (state.adminView === 'card') {
      const rec = S.currentCard(state);
      if (rec && state.serversAdmin.vpnPage === rec.id) return vpnManager(state, rec);
      if (rec) return adminCard(state, rec);
    }
    return adminList(state);
  }

  function sectionSessions(state, r) {
    const rows = r.sessions || [];
    return `<div class="w1412-clients-root w1412-sv-section" data-testid="admin-section-sessions">
      <div class="w1412-sv-section-head"><h2 data-testid="sv-sessions-heading">Сеансы · ${rows.length}</h2><button type="button" class="w1412-btn" data-action="1412-sv-sessions-refresh" data-testid="sv-sessions-refresh">Обновить сеансы</button></div>
      <div class="w1412-sv-session-list">${rows.map((row) => `<div class="w1412-vps-card w1412-sv-session-card" data-testid="sv-session-${esc(row.id)}">
        <div class="w1412-sv-session-title">${esc(row.client)}</div>
        <div class="w1412-sv-session-status">${esc(row.active ? 'Активен' : 'Ожидает подключения')} · UDP ${esc(row.protocol)}</div>
        ${row.self ? '<div class="w1412-sv-session-self">Ваш сеанс</div>' : `<button type="button" class="w1412-btn w1412-sv-danger" data-action="1412-sv-session-disconnect" data-id="${esc(row.id)}" data-testid="sv-disconnect-${esc(row.id)}">Отключить</button>`}
      </div>`).join('')}</div>
      ${rows.length ? '' : '<div class="w1412-sv-detail" data-testid="sv-sessions-empty">Открытых сеансов нет.</div>'}
    </div>`;
  }

  function sectionSettings(state, r) {
    const s = r.settings, d = s.draft || { dnsServer: s.dnsServer, logLevel: s.logLevel, maxSessions: String(s.maxSessions) };
    const levels = S.LOG_LEVELS.map((lv) => `<option value="${lv}" ${lv === d.logLevel ? 'selected' : ''}>${lv}</option>`).join('');
    return `<div class="w1412-clients-root w1412-sv-section" data-testid="admin-section-settings">
      <div class="w1412-sv-section-head"><h2>Настройки службы</h2></div>
      <div class="w1412-vps-card w1412-sv-settings-card">
        <label class="w1412-sv-field"><span>Сервер DNS (IPv4)</span><input type="text" data-change="1412-sv-setting" data-field="dnsServer" data-testid="sv-setting-dns" value="${esc(d.dnsServer)}" autocomplete="off"><small>Например, 1.1.1.1</small></label>
        <div class="w1412-sv-form-grid">
          <label class="w1412-sv-field"><span>Журналирование</span><select data-change="1412-sv-setting" data-field="logLevel" data-testid="sv-setting-log">${levels}</select><small>Подробность записей на сервере</small></label>
          <label class="w1412-sv-field"><span>Максимум сеансов</span><input type="text" inputmode="numeric" data-change="1412-sv-setting" data-field="maxSessions" data-testid="sv-setting-limit" value="${esc(d.maxSessions)}" autocomplete="off"><small>От 1 до 512 · общий лимит сервера</small></label>
        </div>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-settings-save" data-testid="sv-settings-save">Сохранить</button><button type="button" class="w1412-btn" data-action="1412-sv-settings-refresh" data-testid="sv-settings-refresh">Обновить настройки</button></div>
      </div>
      <div class="w1412-sv-callout">Лимит отдельного приглашения задаётся в разделе «Приглашения».</div>
    </div>`;
  }

  function sectionDiagnostics(state, r) {
    const d = r.diagnostics;
    return `<div class="w1412-clients-root w1412-sv-section" data-testid="admin-section-diagnostics">
      <div class="w1412-sv-section-head"><h2>Проверка</h2></div>
      <div class="w1412-sv-diag-grid">
        <div class="w1412-vps-card"><h3>Состояние сервера</h3><p class="w1412-sv-hint">Состояние и версия</p>
          <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="status" data-testid="sv-diag-status-btn">Состояние и версия</button><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="network" data-testid="sv-diag-network-btn">Проверить сеть</button></div>
          <div class="w1412-sv-report" data-testid="sv-diag-status">${esc(d.statusText)}</div><div class="w1412-sv-report" data-testid="sv-diag-network">${esc(d.networkText)}</div>
        </div>
        <div class="w1412-vps-card"><h3>Время сервера</h3><div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="time" data-testid="sv-diag-time-btn">Проверить время</button><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="sync-time" data-testid="sv-diag-sync-btn">Синхронизировать время…</button></div><div class="w1412-sv-report" data-testid="sv-diag-time">${esc(d.timeText)}</div></div>
      </div>
      <div class="w1412-vps-card w1412-sv-udp-card"><h3>Диагностика UDP</h3><div class="w1412-sv-hint">Проверка в обоих направлениях не меняет порты службы.</div>
        <div class="w1412-sv-form-grid"><label class="w1412-sv-field"><span>Порт или начало диапазона</span><input type="text" data-change="1412-sv-diag-input" data-field="udpLow" data-testid="sv-diag-udp-low" value="${esc(d.udpLow)}"><small>0 — автоматически · 1024–65535</small></label><label class="w1412-sv-field"><span>Конец диапазона</span><input type="text" data-change="1412-sv-diag-input" data-field="udpHigh" data-testid="sv-diag-udp-high" value="${esc(d.udpHigh)}"><small>Для одного порта оставьте пустым</small></label></div>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="udp-quick" data-testid="sv-diag-udp-quick">Проверить UDP</button><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="udp-windows" data-testid="sv-diag-udp-windows">Проверить из Windows</button><button type="button" class="w1412-btn" data-action="1412-sv-diag" data-op="udp-server" data-testid="sv-diag-udp-server">Проверить с сервера</button></div>
        <div class="w1412-sv-report" data-testid="sv-diag-udp">${esc(d.udpText)}</div></div>
    </div>`;
  }

  function sectionPorts(state, r) {
    const p = r.ports;
    return `<div class="w1412-clients-root w1412-sv-section w1412-ports" data-testid="admin-section-ports">
      <div class="w1412-vps-card">
        <h3>Управляющие порты UDP</h3><div class="w1412-sv-hint" data-testid="sv-ports-current">Действующий диапазон: ${p.start}–${p.end}</div>
        <div class="w1412-sv-form-grid"><label class="w1412-sv-field"><span>Первый порт</span><input type="text" inputmode="numeric" data-change="1412-sv-port-input" data-field="first" data-testid="sv-ports-first" value="${esc(p.first)}"><small>От 1024</small></label><label class="w1412-sv-field"><span>Последний порт</span><input type="text" inputmode="numeric" data-change="1412-sv-port-input" data-field="last" data-testid="sv-ports-last" value="${esc(p.last)}"><small>До 65535</small></label></div>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-ports" data-op="check" data-testid="sv-ports-check">Проверить диапазон</button><button type="button" class="w1412-btn" data-action="1412-sv-ports" data-op="default" data-testid="sv-ports-default">По умолчанию</button><button type="button" class="w1412-btn" data-action="1412-sv-ports" data-op="update" data-testid="sv-ports-update">Обновить диапазон</button></div>
      </div>
      <div class="w1412-vps-card" data-awg-ports>
        <h3>Порты AmneziaWG</h3>
        <div class="w1412-sv-hint" data-current>Сейчас 2.0 — 49200, 3.1 — 49201</div>
        <div class="w1412-sv-form-grid">
          <label class="w1412-sv-field"><span>AmneziaWG 2.0</span><input inputmode="numeric" maxlength="5" value="49200"></label>
          <label class="w1412-sv-field"><span>AmneziaWG 3.1</span><input inputmode="numeric" maxlength="5" value="49201"></label>
        </div>
        <div class="w1412-sv-hint" role="status" data-feedback></div>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-apply disabled>Применить</button></div>
        <div data-confirm hidden>
          <strong>Изменить порты AmneziaWG?</strong>
          <p data-changes></p>
          <p>Прямые приглашения и файлы .conf со старым портом могут перестать работать. Обновите настройки на этих устройствах. Подключения через зеркало сохранятся.</p>
          <button type="button" class="w1412-btn" data-yes>Изменить</button>
          <button type="button" class="w1412-btn" data-no>Отмена</button>
        </div>
      </div>
      <div class="w1412-vps-card">
        <h3>Обновление для других устройств</h3><div class="w1412-sv-hint">Передайте подписанный файл .miga-ports на устройства, где сохранён этот сервер.</div>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-ports" data-op="import" data-testid="sv-ports-import">Импорт обновления портов</button>${p.packageAvailable ? '<button type="button" class="w1412-btn" data-action="1412-sv-ports" data-op="save" data-testid="sv-ports-save">Сохранить пакет…</button><button type="button" class="w1412-btn" data-action="1412-sv-ports" data-op="apply" data-testid="sv-ports-apply">Обновить профиль</button>' : ''}</div>
      </div>
    </div>`;
  }

  function adminSectionView(state) {
    const record = S.selectedRecord(state) || S.currentCard(state);
    const section = state.adminSection;
    if (!record) return `<div class="w1412-clients-root w1412-sv-section"><div class="w1412-sv-empty">Нет выбранного сервера.</div></div>`;
    if (section === 'sessions' && M.win1412adminaccessview && M.win1412adminaccess && M.win1412adminaccess.hasModernSessions(state))
      return M.win1412adminaccessview.sessionsView(state, record);
    if (section === 'diagnostics' && M.win1412admindiagnostics && M.win1412admindiagnostics.isModern(state))
      return M.win1412admindiagnostics.view(state, record);
    if (section === 'sessions') return sectionSessions(state, record);
    if (section === 'settings') return sectionSettings(state, record);
    if (section === 'diagnostics') return sectionDiagnostics(state, record);
    if (section === 'ports') return sectionPorts(state, record);
    return `<div class="w1412-clients-root w1412-sv-section" data-testid="admin-section-${esc(section)}"></div>`;
  }

  function invitationImage(value) {
    return M.invitationQR?.svg(value) || '<span role="status">Приглашение слишком длинное для QR-кода. Скопируйте текст или сохраните файл.</span>';
  }

  function qrPattern(value) {
    return '<div class="w1412-sv-qr" data-testid="sv-share-qr" aria-label="QR-код приглашения">' + invitationImage(value) + '</div>';
  }

  function dialogNotice(m) {
    if (!m || !m.notice) return '';
    const n = m.notice;
    return `<div class="w1412-sv-dialog-notice is-${esc(n.kind || 'info')}" data-testid="sv-dialog-notice"><strong>${esc(n.title || 'MIGA')}</strong> ${esc(n.text || '')}</div>`;
  }

  function modalButtons(m, confirmLabel, extra) {
    const done = m.done;
    const noSubmit = ['share', 'invitation-source', 'qr-scan', 'site-manager', 'removal-plan', 'issued-invitation'].includes(m.type) || (m.type === 'add-server' && m.step !== 'text');
    const isConfirm = m.type === 'confirm' && m.options && m.options.length;
    const removalIncomplete = !!(m.removalFlow && m.removalStage !== 'yesno' && (!m.removalAck || String(m.removalHost || '').trim() !== String(m.removeHost || '')));
    const cannotConfirm = (isConfirm && !m.options.some((o) => o.checked)) || removalIncomplete || ((m.type === 'invitation-import' || (m.type === 'add-server' && m.step === 'text')) && !done && !String(m.value || '').trim()) || (m.type === 'import-preview' && !m.preview) || (m.type === 'package-import-preview' && !(m.previewChanges > 0)) ||
      (m.type === 'invitation-confirm' && (!m.plan || m.plan.choices.length > 0 && !m.choice));
    const confirm = (done || noSubmit) ? '' : `<button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-modal-submit" data-testid="sv-modal-confirm" ${cannotConfirm ? 'disabled' : ''}>${esc(confirmLabel || m.confirmLabel || 'Продолжить')}</button>`;
    const cancelLabel = done ? 'Закрыть' : (m.cancelLabel || 'Отмена');
    return `<div class="w1412-sv-dialog-actions">${extra || ''}${confirm}<button type="button" class="w1412-btn" data-action="1412-sv-modal-cancel" data-testid="sv-modal-cancel">${esc(cancelLabel)}</button></div>`;
  }

  function dialog(state, m) {
    if (m.type === 'site-manager' && M.win1412downloadsite) return '';
    const title = esc(m.title || 'MIGA');
    const share = m.type === 'share';
    const head = share
      ? `<div class="w1412-sv-share-titlebar">
          <img class="w1412-appicon" src="assets/windows/miga.ico" width="16" height="16" alt="">
          <h2 data-testid="sv-dialog-title">${title}</h2>
          <div class="w1412-sv-share-caption">
            <span aria-hidden="true"><svg viewBox="0 0 16 16"><path d="M3 8h10"/></svg></span>
            <span aria-hidden="true"><svg viewBox="0 0 16 16"><path d="M3 3h10v10H3z"/></svg></span>
            <button type="button" data-action="1412-sv-modal-cancel" aria-label="Закрыть" title="Закрыть"><svg aria-hidden="true" viewBox="0 0 16 16"><path d="m3 3 10 10M13 3 3 13"/></svg></button>
          </div>
        </div>`
      : `<h2 data-testid="sv-dialog-title">${title}</h2>`;
    let body = '', footer = '';
    if (m.type === 'input') {
      body = `<label class="w1412-sv-field"><span>${esc(m.label || 'Название')}</span><input type="text" data-change="1412-sv-input" data-field="value" data-testid="sv-dialog-input" value="${esc(m.value)}" autocomplete="off"></label>`;
      if (m.purpose === 'ssh-credentials') body += `<label class="w1412-sv-field"><span>Адрес сервера</span><input type="text" data-change="1412-sv-input" data-field="host" data-testid="sv-dialog-host" value="${esc(m.host)}" autocomplete="off"></label><div class="w1412-sv-hint">Меняются данные на устройстве, пароль на сервере останется прежним.</div>`;
      if (m.error) body += `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>`;
      footer = modalButtons(m, m.confirmLabel);
    } else if (m.type === 'share') {
      const p = S.findProfile(state, m.profileId);
      const canShare = !!p && !p.localAdminOnly && p.enabled && !p.requiresInvitation && !!(p.profileId && String(p.profileId).trim());
      const line = p ? `${p.name} · ${p.serverIp}:${p.controlPortsStart}–${p.controlPortsEnd}` : '';
      body = `<div class="w1412-sv-dialog-subline" data-testid="sv-share-line">${esc(line)}</div>
        <p class="w1412-sv-dialog-copy">${esc(p && p.localAdminOnly ? 'Доступ привязан к устройству. Для другого устройства создайте новое приглашение.' : 'QR, текст и файл .miga передают доступ к этому серверу. Лимит подключений и отзыв общие с исходным приглашением.')}</p>
        ${m.showQr ? qrPattern(m.payload) : ''}${dialogNotice(m)}
        ${m.error ? `<div class="w1412-sv-error" role="alert">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, '', `<button type="button" class="w1412-btn" data-action="1412-sv-share-qr" data-testid="sv-share-qr-button" ${canShare ? '' : 'disabled'}>Показать QR-код</button><button type="button" class="w1412-btn" data-action="1412-sv-share-copy" data-testid="sv-share-copy" ${canShare ? '' : 'disabled'}>Скопировать приглашение</button><button type="button" class="w1412-btn" data-action="1412-sv-share-save" data-testid="sv-share-save" ${canShare ? '' : 'disabled'}>Сохранить файл…</button>`);
    } else if (m.type === 'invitation-source') {
      body = `<div class="w1412-sv-source-list">
        <button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-invite-source" data-kind="file" data-testid="sv-invite-source-file">Открыть файл…</button>
        <button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-invite-source" data-kind="text" data-testid="sv-invite-source-text">Вставить текст…</button>
        <button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-invite-source" data-kind="qr" data-testid="sv-invite-source-qr">Изображение QR…</button>
      </div><mirror-picker mode="edit" target="${esc(m.profileId || '')}"></mirror-picker>`;
      footer = modalButtons(m, '', '');
    } else if (m.type === 'invitation-import') {
      body = `${m.instructions ? `<p class="w1412-sv-dialog-copy">${esc(m.instructions)}</p>` : ''}
        ${m.source !== 'text' ? `<div class="w1412-sv-dialog-subline">${m.source === 'file' ? `Файл ${esc(m.fileName || 'invitation.miga')}` : 'QR приглашения'}</div>` : ''}
        ${m.source === 'file' && state.serversAdmin.files.length ? `<div class="w1412-sv-virtual-files" data-testid="sv-virtual-files"><span>Файлы:</span>${state.serversAdmin.files.map((f) => `<button type="button" class="w1412-sv-link" data-action="1412-sv-select-virtual-file" data-file-id="${esc(f.id)}" data-testid="sv-file-${esc(f.id)}">${esc(f.name)}</button>`).join('')}</div>` : ''}
        <label class="w1412-sv-field"><span>Вставьте текст приглашения</span><textarea data-change="1412-sv-input" data-field="value" data-testid="sv-invite-text" rows="4">${esc(m.value)}</textarea></label>
        ${dialogNotice(m)}${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, m.confirmLabel || 'Применить', state.serversAdmin.clipboard ? '<button type="button" class="w1412-btn" data-action="1412-sv-paste-buffer" data-testid="sv-paste-buffer">Вставить из буфера</button>' : '');
    } else if (m.type === 'add-server') {
      body = m.step === 'text'
        ? `<label class="w1412-sv-field"><span>Вставьте текст приглашения</span><textarea data-change="1412-sv-input" data-field="value" data-testid="sv-invite-text" rows="5">${esc(m.value)}</textarea></label>
          ${dialogNotice(m)}${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}`
        : `<div class="w1412-sv-source-list">
        ${m.administrative ? '' : '<button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-add-method" data-method="new" data-testid="sv-add-new">Новый сервер</button>'}
        <button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-add-method" data-method="file" data-testid="sv-add-file">Из файла</button>
        <button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-add-method" data-method="text" data-testid="sv-add-text">Ввести текст</button>
        <button type="button" class="w1412-btn w1412-sv-source" data-action="1412-sv-add-method" data-method="qr" data-testid="sv-add-qr">Добавить по QR</button>
        ${state.serversAdmin.files.length ? '<button type="button" class="w1412-sv-link" data-action="1412-sv-add-method" data-method="virtual" data-testid="sv-add-virtual">Из файлов стенда</button>' : ''}
        ${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}
      </div><mirror-picker mode="add" target="${esc(m.profileId || '')}"></mirror-picker>`;
      footer = m.step === 'text'
        ? modalButtons(m, 'Продолжить', '<button type="button" class="w1412-btn" data-action="1412-sv-add-back" data-testid="sv-add-back">‹ Назад</button>' + (state.serversAdmin.clipboard ? '<button type="button" class="w1412-btn" data-action="1412-sv-paste-buffer" data-testid="sv-paste-buffer">Вставить из буфера</button>' : ''))
        : modalButtons(m, '', '');
    } else if (m.type === 'qr-scan') {
      body = `<p class="w1412-sv-dialog-copy">Наведите камеру на QR-код VPN-приглашения MIGA либо откройте изображение QR-кода.</p>${dialogNotice(m)}`;
      footer = modalButtons(m, '', '<button type="button" class="w1412-btn" data-action="1412-sv-qr-camera" data-testid="sv-qr-camera">Считать с камеры</button><button type="button" class="w1412-btn" data-action="1412-sv-qr-open" data-testid="sv-qr-open">Открыть изображение…</button>');
    } else if (m.type === 'import-preview') {
      const parsed = m.parsed;
      const localChoices = state.tunnel.profiles.map((p, i) => `<option value="${i}" ${m.target === i ? 'selected' : ''}>Местный · ${esc(p.name)} · ${esc(p.serverIp)}:${esc(p.controlPortsStart)}–${esc(p.controlPortsEnd)} · №${i + 1}</option>`).join('');
      const newChoice = `<option value="1000" ${m.target === 1000 ? 'selected' : ''}>Новый · ${esc(parsed.name)} · ${esc(parsed.host)}:${esc(parsed.firstPort)}–${esc(parsed.lastPort)} · строка 1</option>`;
      const autoTarget = state.tunnel.profiles.findIndex((p) => p.profileId === parsed.profileId);
      const showMapping = m.matchingMode === 1 || autoTarget < 0;
      const sourceLabel = `1. ${parsed.name} · ${parsed.host}:${parsed.firstPort}–${parsed.lastPort} · VPN-доступ`;
      const scope = parsed.kind === 'invitation'
        ? 'Приглашение добавит VPN-доступ новому или подходящему сохранённому серверу без доступа. Сохранённые реквизиты и правила останутся.'
        : m.mode === 1
          ? 'Правила выбранных серверов заменятся правилами из файла. Реквизиты и остальные серверы сохранятся.'
          : 'К выбранным серверам добавятся недостающие правила. Сохранённые правила, реквизиты и серверы останутся.';
      const details = m.messages && m.messages.length ? m.messages : [sourceLabel];
      body = `<div class="w1412-sv-import" data-testid="sv-import-preview">
          <div class="w1412-sv-import-summary" data-testid="sv-import-summary">Серверов: 1 · пакет windows</div>
          <div class="w1412-sv-import-controls">
            <label>Сопоставление серверов<select data-change="1412-sv-import-option" data-field="matchingMode" data-testid="sv-import-matching"><option value="0" ${m.matchingMode === 0 ? 'selected' : ''}>Автоматически</option><option value="1" ${m.matchingMode === 1 ? 'selected' : ''}>Вручную</option></select></label>
            <label>Что сделать с настройками<select data-change="1412-sv-import-option" data-field="mode" data-testid="sv-import-mode"><option value="0" ${m.mode === 0 ? 'selected' : ''}>Дополнить мои настройки</option><option value="1" ${m.mode === 1 ? 'selected' : ''}>Заменить настройки серверов из файла</option></select></label>
          </div>
          <p class="w1412-sv-dialog-copy" data-testid="sv-import-scope">${esc(scope)}</p>
          ${showMapping ? `<label class="w1412-sv-field w1412-sv-import-target"><span>${esc(sourceLabel)}</span><select data-change="1412-sv-import-target" data-testid="sv-import-target"><option value="">— выберите цель —</option>${localChoices}${newChoice}</select></label>` : ''}
          ${m.warning ? `<div class="w1412-sv-dialog-notice is-warning" data-testid="sv-import-warning">${esc(m.warning)}</div>` : ''}
          <ol class="w1412-sv-import-details" data-testid="sv-import-details">${details.map((x) => `<li>${esc(x)}</li>`).join('')}</ol>
        </div>`;
      footer = modalButtons(m, 'Импортировать', '<button type="button" class="w1412-btn" data-action="1412-sv-import-review" data-testid="sv-import-review">Предпросмотр</button>');
    } else if (m.type === 'invitation-confirm') {
      const plan = m.plan;
      body = `<div class="w1412-sv-dialog-subline" data-testid="sv-unified-server" style="white-space:pre-line">${esc(plan?.serverLabel || '')}</div>
        ${plan?.conflict ? `<p class="w1412-sv-confirm-message" data-testid="sv-unified-conflict">${esc(plan.conflict)}</p>` : ''}
        ${plan?.choices?.length ? `<label class="w1412-sv-field"><select aria-label="Куда добавить доступ" data-change="1412-sv-unified-choice" data-testid="sv-unified-choice">
          <option value="">Выберите профиль</option>${plan.choices.map((choice) => `<option value="${esc(choice.key)}"${m.choice === choice.key ? ' selected' : ''}>${esc(choice.caption)}</option>`).join('')}</select></label>` : ''}
        ${plan && (!plan.choices.length || m.choice) ? `<p class="w1412-sv-confirm-message" style="white-space:pre-line" data-testid="sv-unified-consequences">${esc(plan.empty ? 'Доступ уже добавлен.' : plan.consequences)}</p>` : ''}
        ${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, 'Импортировать');
    } else if (m.type === 'invitation-recovery') {
      body = `<p class="w1412-sv-confirm-message" style="white-space:pre-line" data-testid="sv-invitation-recovery">${esc(m.message)}</p>
        ${m.error ? `<div class="w1412-sv-error" role="alert">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, m.confirmLabel);
    } else if (m.type === 'confirm') {
      const record = m.cardId ? S.findRecord(state, m.cardId) : null;
      body = `${record ? `<div class="w1412-sv-confirm-card"><strong>${esc(record.displayName)}</strong><span>${esc(record.host)}</span></div>` : ''}
<p class="w1412-sv-confirm-message" data-testid="sv-confirm-message">${esc(m.message)}</p>
${m.removalFlow && m.removalStage !== 'yesno' ? `<div class="w1412-sv-removal-confirm" data-testid="sv-removal-confirm"><label><input type="checkbox" data-change="1412-sv-removal-ack" data-testid="sv-removal-ack" ${m.removalAck ? 'checked' : ''}> <span>Я понимаю, что данные и резервные копии MIGA будут удалены</span></label><div class="w1412-sv-hint">Также удаляются данные и резервные копии MIGA на сервере.</div><label class="w1412-sv-field"><span>Для подтверждения введите адрес сервера «${esc(m.removeHost || '')}»</span><input type="text" data-change="1412-sv-removal-host" data-testid="sv-removal-host" value="${esc(m.removalHost || '')}" autocomplete="off"></label></div>` : ''}
${m.options && m.options.length ? `<div class="w1412-sv-confirm-options">${m.options.map((o) => `<label><input type="checkbox" data-change="1412-sv-confirm-option" data-option="${esc(o.id)}" ${o.checked ? 'checked' : ''}> <span>${esc(o.label)}</span></label>`).join('')}</div>` : ''}
        ${m.note ? `<div class="w1412-sv-hint">${esc(m.note)}</div>` : ''}
        ${dialogNotice(m)}${m.error ? `<div class="w1412-sv-error">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, m.confirmLabel || 'Продолжить');
    } else if (m.type === 'ports-import') {
      body = `<label class="w1412-sv-field"><span>${esc(m.fileName || "Содержимое пакета .miga-ports")}</span><textarea data-change="1412-sv-input" data-field="value" data-testid="sv-ports-import-text" rows="4">${esc(m.value)}</textarea></label>${dialogNotice(m)}${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, 'Импортировать');
    } else if (m.type === 'package-import-preview') {
      const groups = m.previewGroups || [];
      const preview = groups.length ? `<div class="w1412-ex-preview" data-testid="ex-preview">${groups.map((group) => `<div class="w1412-ex-preview-group" data-testid="ex-preview-${esc(group.key)}"><div class="w1412-ex-preview-title">${esc(group.title)}</div><ul class="w1412-ex-preview-list">${group.entries.map((entry) => `<li>${esc(entry)}</li>`).join('')}</ul></div>`).join('')}</div>` : `<div class="w1412-ex-preview-empty" data-testid="ex-preview-empty">Изменений для импорта нет.</div>`;
      body = `<div data-testid="package-import-preview"><div class="w1412-sv-dialog-subline" data-testid="package-import-source">${esc(m.sourceLabel || 'Файл MIGA')}</div>
        <p class="w1412-sv-dialog-copy">Предпросмотр общего импорта MIGA: изменения будут добавлены в открытый черновик и потребуют «Применить изменения».</p>
        ${preview}${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}</div>`;
      footer = modalButtons(m, m.confirmLabel || 'Импортировать');
    } else if (m.type === 'issued-invitation') {
      const r = S.findRecord(state, m.cardId), inv = m.issued || {};
      const instructions = inv.adminRole
        ? 'Одноразовое приглашение даёт VPN и право администрировать сервер. Оно привяжется к первому устройству, на котором его откроют.'
        : 'Это приглашение даёт сетевой доступ своему владельцу, без административных прав. Для другого устройства создайте отдельное приглашение в разделе «Серверы» при наличии доступа к серверу. Правила перенаправления в приглашение не входят. Передавайте его только получателю.';
      body = `<div class="w1412-sv-dialog-subline">${esc(r ? r.displayName + ' · ' + r.host : '')}</div>
        <p class="w1412-sv-dialog-copy" data-testid="issued-invitation-instructions">${esc(instructions)}</p>
        <textarea readonly data-testid="issued-invitation-value" data-card-id="${esc(r ? r.id : '')}" data-issued-id="${esc(inv.id || '')}" rows="4" style="width:100%;box-sizing:border-box">${esc(inv.value || '')}</textarea>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-issued-op" data-op="add" data-testid="issued-invitation-add-server">Добавить сервер</button><button type="button" class="w1412-btn" data-action="1412-sv-issued-op" data-op="copy" data-testid="issued-invitation-copy">Копировать</button><button type="button" class="w1412-btn" data-action="1412-sv-issued-op" data-op="save" data-testid="issued-invitation-save">Сохранить файл…</button></div>
        <div class="w1412-sv-qr" data-testid="issued-invitation-qr" data-qr-value="${esc(String(inv.value || '').trim())}" aria-label="QR приглашения">${invitationImage(String(inv.value || '').trim())}</div>
        ${m.error ? `<div class="w1412-sv-error">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, '', '');
    } else if (m.type === 'legacy-ssh-settings') {
      const r = S.findRecord(state, m.cardId), d = (r && r.legacyDraft) || {};
      const levels = Array.from(new Set([d.logLevel || 'info', 'debug', 'info', 'warning', 'error']));
      body = `<div class="w1412-sv-dialog-subline">${esc(r ? r.displayName + ' · ' + r.host : '')}</div>
        <label class="w1412-sv-field"><span>Уровень журналирования</span><select data-change="1412-sv-legacy-field" data-field="logLevel" data-testid="legacy-log-level">${levels.map((v) => `<option value="${esc(v)}" ${v === (d.logLevel || 'info') ? 'selected' : ''}>${esc(v)}</option>`).join('')}</select></label>
        <label class="w1412-sv-field"><span>DNS-сервер</span><input type="text" data-change="1412-sv-legacy-field" data-field="dnsServer" data-testid="legacy-dns" value="${esc(d.dnsServer || '')}" autocomplete="off"></label>
        <label class="w1412-sv-field"><span>Максимум сеансов</span><input type="text" inputmode="numeric" data-change="1412-sv-legacy-field" data-field="maxSessions" data-testid="legacy-max-sessions" value="${esc(d.maxSessions || '')}" autocomplete="off"></label>
        ${m.error ? `<div class="w1412-sv-error" role="alert" data-testid="sv-dialog-error">${esc(m.error)}</div>` : ''}`;
      footer = modalButtons(m, 'Применить настройки');
    } else if (m.type === 'removal-plan') {
      const r = S.findRecord(state, m.cardId);
      body = M.win1412adminremoval ? M.win1412adminremoval.planView(state, r) : `<div class="w1412-sv-dialog-subline">${esc(r ? r.displayName + ' · ' + r.host : '')}</div>
        <p class="w1412-sv-dialog-copy">План полного удаления MIGA с VPS:</p>
        <ol class="w1412-sv-rules"><li>Проверить доступ владельца по SSH.</li><li>Остановить службу MIGA и удалить установленные файлы.</li><li>Сохранить журнал операции; VPN-профиль и правила на этом устройстве не удаляются.</li></ol>
        ${dialogNotice(m)}`;
      footer = modalButtons(m, '', '');
    }
    return `<div class="w1412-boundary-backdrop w1412-sv-dialog-backdrop${share ? ' w1412-sv-dialog-backdrop-share' : ''}">
      <div class="w1412-boundary-dialog w1412-sv-dialog${share ? ' w1412-sv-dialog-share' + (m.showQr ? ' is-qr' : ' is-compact-share') : ''}" role="dialog" aria-modal="true" data-testid="sv-dialog" data-dialog-type="${esc(m.type)}">
        ${body.includes('<mirror-picker') ? `<div class="mirror-caption">${head}<button type="button" aria-label="Закрыть" data-action="1412-sv-modal-cancel" data-testid="sv-modal-cancel">×</button></div>${body}` : head + body + footer}
      </div>
    </div>`;
  }

  function overlays(state) {
    const a = state.serversAdmin;
    let html = a && a.modal ? dialog(state, a.modal) : '';
    if (a && a.rowMenu) {
      if (a.rowMenu.kind === 'vpn') {
        const p = S.findProfile(state, a.rowMenu.id);
        if (p) html = `<div class="w1412-sv-menu-layer w1412-sv-menu-layer-vpn">${vpnMenu(state, p, S.profileRow(state, p))}</div>` + html;
      } else if (a.rowMenu.kind === 'admin') {
        const r = S.findRecord(state, a.rowMenu.id);
        if (r) html = `<div class="w1412-sv-menu-layer">${adminMenu(state, S.recordRow(state, r))}</div>` + html;
      }
    }
    return html;
  }

  function routesView(state) {
    const p = state.routesFocusProfileId ? S.findProfile(state, state.routesFocusProfileId) : null;
    if (!p) {
      return `<div class="w1412-stub-page" data-testid="routes-screen"><h1 class="w1412-page-title">Маршрутизация</h1>
        <div class="w1412-settings-card"><p class="w1412-stub-copy">Правила открываются из меню сервера. Выберите «Посмотреть правила маршрутизации» у нужного профиля.</p></div></div>`;
    }
    const rules = S.rulesForProfile(p);
    return `<div class="w1412-stub-page w1412-sv-routes-page" data-testid="routes-screen">
      <div class="w1412-sv-routes-head"><button type="button" class="w1412-back-btn" data-action="1412-sv-route-back" data-testid="sv-route-back">‹ К серверам</button><h1 class="w1412-page-title">Маршрутизация</h1></div>
      <div class="w1412-settings-card" data-testid="sv-route-profile"><div class="w1412-sv-routes-kicker">Профиль из списка маршрутов</div>
        <h2 data-testid="sv-route-name">${esc(p.name)}</h2><div class="w1412-sv-hint">${esc(p.serverIp)} · ${p.manualMode === false ? 'режим списков' : 'ручные правила'}</div>
        ${rules.length ? `<ul class="w1412-sv-rules" data-testid="sv-route-rules">${rules.map((r) => `<li>${esc(r)}</li>`).join('')}</ul>` : '<div class="w1412-sv-empty" data-testid="sv-route-empty">У профиля нет активных правил.</div>'}
        <p class="w1412-sv-hint">Это точечный просмотр выбранного профиля из меню «Серверы». Полный редактор раздела «Маршрутизация» в этот проход не входит.</p>
      </div>
    </div>`;
  }

  M.win1412serversview = { vpnTab, adminTab, adminSectionView, notice, overlays, routesView };
})(typeof globalThis !== 'undefined' ? globalThis : this);

// Local interaction only. The mock never connects to a VPS.
(() => {
  function handle(event) {
    const card=event.target.closest?.('[data-awg-ports]');
    if(!card) return;
    const get=s=>card.querySelector(s), fields=[...card.querySelectorAll('input')];
    const values=fields.map(x=>x.value.trim()), changed=fields.map((x,i)=>values[i]!==x.defaultValue);
    const apply=get('[data-apply]'), confirm=get('[data-confirm]'), feedback=get('[data-feedback]');
    const action=event.target.dataset;
    if(event.type==='click' && event.target.tagName!=='BUTTON') return;
    feedback.textContent='';
    if('apply' in action) {
      if(values.some(v=>!/^\d{4,5}$/.test(v)||+v<1024||+v>65535)||+values[0]===+values[1])
        feedback.textContent='Укажите два разных порта от 1024 до 65535.';
      else if(values.some(v=>+v>=10000&&+v<=15000))
        feedback.textContent='Порт занят MIGA. Укажите другой порт.';
      else {
        get('[data-changes]').textContent=fields.map((x,i)=>changed[i]?(i?'3.1':'2.0')+' · '+x.defaultValue+' → '+values[i]:'').filter(Boolean).join(', ');
        confirm.hidden=false;
        fields.forEach(x=>x.disabled=true);
        apply.hidden=true;
        confirm.scrollIntoView({block:'nearest'});
        return;
      }
    }
    if('yes' in action) {
      fields.forEach((x,i)=>x.defaultValue=values[i]);
      get('[data-current]').textContent='Сейчас 2.0 — '+values[0]+', 3.1 — '+values[1];
      feedback.textContent='Порты изменены.';
    }
    fields.forEach(x=>x.disabled=false);
    apply.hidden=false;
    confirm.hidden=true;
    apply.disabled=!fields.some(x=>x.value.trim()!==x.defaultValue);
  }
  document.addEventListener('input',handle);
  document.addEventListener('click',handle);
})();
