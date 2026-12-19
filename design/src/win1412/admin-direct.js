/* Windows 1.4.12 — G-10: прямой сеанс MIGA, NextAction, восстановление управления и повтор.
   Источник: ServerAdministrationCard (CanStartDirectSession/ShowDirectSession/DirectSessionAction/Action/NextAction/OfferNextAction),
   AdminPanel.Cards.ToggleDirectAdmin_Click/ConnectInvitationAsync/ContinueAccess_Click, RefreshCards/BlockedByKeyChange cleanup. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  function dom(id) { return 'direct-' + id; }
  // Источник: candidates = card.Profiles.Where(profile => profile.Profile.HiddenFromRoutes); Enabled не проверяется
  // (скрытые административные профили в ServerTabViewModel имеют Enabled=false по построению, но остаются кандидатами).
  function candidates(record) { return ((record && Array.isArray(record.directProfiles) ? record.directProfiles : [])).filter((p) => p && p.hiddenFromRoutes); }
  function profileFor(record) {
    const d = record && record.directSession; if (!d || !d.profileId) return null;
    return candidates(record).find((p) => p.id === d.profileId) || null;
  }
  function keyBlocked(record) { return !!(record && (record.blockedByKeyChange === true || record.keyChanged === true)); }
  function isDirectConnected(record) {
    const d = record && record.directSession; if (!record || !d || !record.fingerprint) return false;
    // Единая проверка IsDirectConnected как в ServerAdministrationCard:
    // DirectSession.IsAlive && DirectProfile из card.Profiles && HiddenFromRoutes && ProfileId==Id && StoredCredentialId.
    if (!Array.isArray(record.directProfiles)) return false;
    const p = profileFor(record);
    return !!(p && d.connected === true && d.alive === true && d.profileId === p.id && d.storedCredentialId === p.storedCredentialId);
  }
  function sshConnected(record) { const o = M.win1412adminowners && M.win1412adminowners.actionOwner(record); return !!(o && o.connected); }
  function canStartDirectSession(record) {
    if (!record || keyBlocked(record) || !record.fingerprint) return false;
    if (!candidates(record).length) return false;
    if (sshConnected(record)) return false;
    if (record.hasConfirmedVpn === true) return false;
    return !isDirectConnected(record);
  }
  function showDirectSession(record) { return !!(isDirectConnected(record) || canStartDirectSession(record)); }
  function directSessionAction(record) { return isDirectConnected(record) ? 'Отключить MIGA' : 'Подключиться по MIGA'; }
  function defaultCaps(p) { return Object.assign({ management: true, vpn_update: true, removal_preview: true, removal_receipt: true, server_restart: true, site_transfer: true, client_roles: true, admin_claim: true, client_expiry: true }, (p && p.capabilities) || {}); }
  function connect(state, record, via) {
    const p = candidates(record)[0]; if (!p) return false;
    const clients = (record.access && record.access.source && record.access.source.clients) || [];
    const clientId = p.fingerprint ? p.clientId : (clients.some((c) => c.id === p.clientId) ? p.clientId : ((clients.find((c) => c.role === 'admin') || clients[0] || {}).id || p.clientId));
    record.directSession = { connected: true, alive: true, profileId: p.id, clientId, initiator: 'vpn:' + clientId, storedCredentialId: p.storedCredentialId, capabilities: defaultCaps(p) };
    record.showDashboard = true; record.showInstallation = false; record.channelLost = false; record.recoveryRequired = false; record.directUi = { attempts: ((record.directUi && record.directUi.attempts) || 0) + 1, last: via || 'connect' };
    record.situationOverride = ''; record.channelLabelOverride = 'MIGA · Администратор сервера';
    if (state && state.serversAdmin) state.serversAdmin.notice = { title: via === 'retry' ? 'Прямой сеанс MIGA' : via === 'recover' ? 'Восстановление управления' : 'Прямой сеанс MIGA', text: via === 'retry' ? 'Повтор выполнен. Сеанс MIGA открыт.' : via === 'recover' ? 'Управление восстановлено. Сеанс MIGA открыт.' : 'Сеанс MIGA открыт. Управление доступно по приглашению.', kind: 'success' };
    return true;
  }
  function toggle(state, record) {
    if (!record || keyBlocked(record)) return false;
    if (isDirectConnected(record)) {
      record.directSession.connected = false; record.directSession.alive = false; record.showDashboard = false; record.showInstallation = false;
      record.channelLost = false; record.recoveryRequired = false; record.directUi = { attempts: (record.directUi && record.directUi.attempts) || 0, last: 'disconnected' };
      record.channelLabelOverride = '';
      if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Прямой сеанс MIGA', text: 'Прямой сеанс MIGA завершён.', kind: 'info' };
      return true;
    }
    if (!canStartDirectSession(record)) return false;
    return connect(state, record, 'connect');
  }
  function lose(record, mode) {
    if (!record || !record.directSession) return false;
    record.directSession.connected = false; record.directSession.alive = false; record.showDashboard = false; record.channelLabelOverride = '';
    if (mode === 'recover') { record.recoveryRequired = true; record.channelLost = false; }
    else { record.channelLost = true; record.recoveryRequired = false; }
    return true;
  }
  function pendingOps(record) { return !!(M.win1412adminoperations && M.win1412adminoperations.hasPending(record)); }
  function confirmedOwner(record) { return M.win1412adminowners ? (M.win1412adminowners.owners(record).find((o) => o.connected && o.confirmed && o.bindingFingerprint === record.fingerprint) || null) : null; }
  function canUpdateAction(record) {
    if (!(record.hasUpdate === true || record.requiresUpdate === true)) return false;
    if (!(M.win1412adminmaintenance && M.win1412adminmaintenance.hasConfirmedSsh(record))) return false;
    const a = M.win1412adminowners && M.win1412adminowners.actionOwner(record), c = confirmedOwner(record);
    if (!a || !c || a.id !== c.id) return false;
    if (!record.service || record.service.running !== true) return false;
    return record.access && record.access.capabilities && record.access.capabilities.management === false;
  }
  function nextAction(record) {
    if (!record) return null;
    // Priority по ServerAdministrationCard.Action: TimedOut → BlockedByKeyChange/RightsDenied/Credentials → Recover → Start → Update → Retry.
    if (record.timedOut === true) return { kind: 'retry', label: 'Повторить' };
    if (keyBlocked(record) || record.rightsDenied === true) return { kind: 'credentials', label: 'Изменить реквизиты SSH' };
    if (record.recoveryRequired || record.requiresRecovery === true) return { kind: 'recover', label: 'Восстановить управление' };
    if (record.requiresStart === true || (record.service && record.service.running === false)) return { kind: 'start', label: 'Запустить службу' };
    if (canUpdateAction(record)) return { kind: 'update', label: 'Обновить службу' };
    if (record.channelLost) return { kind: 'retry', label: 'Повторить' };
    return { kind: 'retry', label: 'Повторить' };
  }
  function offerNextAction(record) { return !!(record && record.showDashboard === false && record.showInstallation !== true); }
  function completeRecover(state, record) {
    if (record.needsRecoveryConfirmation === true && record.recoveryConfirmed !== true) return false;
    record.recoveryConfirmed = false; record.recoveryRequired = false; record.requiresRecovery = false; record.needsRecoveryConfirmation = false; record.rightsDenied = false; record.channelLost = false;
    if (candidates(record).length && !sshConnected(record) && record.hasConfirmedVpn !== true) return connect(state, record, 'recover');
    record.showDashboard = true; record.showInstallation = false;
    if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Восстановление управления', text: 'Управление восстановлено.', kind: 'success' };
    return true;
  }
  function updateService(state, record) {
    if (pendingOps(record) || !canUpdateAction(record)) return false;
    const target = record.availableUpdate || record.managementUpdateTarget || '1.4.4';
    record.hasUpdate = false; record.requiresUpdate = false; record.service.version = target; record.service.running = true;
    record.access.capabilities.management = true; record.showDashboard = true; record.showInstallation = false; record.channelLabelOverride = '';
    record.actionUpdate = { target, status: 'done' };
    if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Обновить службу', text: 'Служба обновлена до ' + target + '. Ключи, настройки, клиенты и приглашения сохранены.', kind: 'success' };
    return true;
  }
  function afterOwnerSaved(record) {
    if (record && record.rightsDenied === true) { record.rightsDenied = false; record.showDashboard = true; record.channelLabelOverride = ''; record.actionRightsRestored = true; }
  }
  function continueAccess(state, record) {
    if (pendingOps(record)) { if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Исход операции', text: 'Исход предыдущей операции не подтверждён. Сначала проверьте исход.', kind: 'warning' }; return false; }
    const a = nextAction(record); if (!a) return false;
    if (a.kind === 'recover') {
      if (record.needsRecoveryConfirmation === true && record.recoveryConfirmed !== true) { if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Восстановить управление?', text: 'Требуется подтверждение привязки владельца.', kind: 'info' }; return false; }
      return completeRecover(state, record);
    }
    if (a.kind === 'retry') {
      if (canStartDirectSession(record)) return connect(state, record, 'retry');
      if (record.service && record.service.running === false) { record.service.running = true; if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Повтор', text: 'Служба MIGA запущена.', kind: 'success' }; return true; }
      if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Повтор', text: 'Не удалось повторить: нет доступного приглашения MIGA.', kind: 'warning' };
      return false;
    }
    if (a.kind === 'start') { record.service.running = true; record.requiresStart = false; if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Служба MIGA', text: 'Служба MIGA запущена.', kind: 'success' }; return true; }
    if (a.kind === 'credentials') {
      if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Реквизиты SSH', text: 'Проверьте права владельца и обновите реквизиты SSH.', kind: 'warning' };
      const owner = M.win1412adminowners && (M.win1412adminowners.actionOwner(record) || M.win1412adminowners.activeOwner(record));
      if (owner && M.win1412adminowners.beginEdit) { M.win1412adminowners.beginEdit(record, owner.id); record.editingOwner = true; }
      return true;
    }
    if (a.kind === 'update') return updateService(state, record);
    return false;
  }
  function releaseOnCardChange(state, nextId) {
    if (!state || !state.serversAdmin) return false;
    let changed = false;
    for (const r of state.serversAdmin.records || []) {
      if (r.id !== nextId && r.directSession) { r.directSession = null; r.showDashboard = false; r.channelLost = false; r.recoveryRequired = false; r.channelLabelOverride = ''; changed = true; }
    }
    return changed;
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
  function view(state, record) {
    let html = '';
    if (showDirectSession(record)) html += `<div class="w1412-sv-actions-row" data-testid="admin-direct-row"><button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="direct-session" data-id="${esc(record.id)}" data-testid="admin-direct-session">${esc(directSessionAction(record))}</button></div>`;
    if (offerNextAction(record)) { const a = nextAction(record); if (a) html += `<div class="w1412-sv-actions-row" data-testid="admin-next-row"><button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="next-action" data-id="${esc(record.id)}" data-testid="admin-next-action">${esc(a.label)}</button></div>`; }
    return html;
  }
  M.win1412admindirect = { candidates, profileFor, isDirectConnected, canStartDirectSession, showDirectSession, directSessionAction, toggle, lose, nextAction, offerNextAction, continueAccess, releaseOnCardChange, view, completeRecover, updateService, afterOwnerSaved, canUpdateAction, pendingOps, confirmedOwner };
})(typeof globalThis !== 'undefined' ? globalThis : this);
