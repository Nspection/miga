/* Windows 1.4.12 — G-09: локальная модель полного удаления MIGA с VPS.
   Источник: RemovalReceipt.cs (invitation preview/receipt/outcomes), AdminPanel.Cards.cs RemoveByInvitation_Click,
   ManagedServerViewModel.Lifecycle.cs RemoveFromVpsCoreAsync, RemoveMigaWindow.cs (подтверждение host + чекбокс),
   ServerAdministrationCard ClearRemovedInstallationAsync. Только локальная имитация, без SSH/сети. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  let notify = null, stateGetter = null;
  function setNotifier(fn, getter) { notify = fn; stateGetter = getter || null; }
  function attach(record) {
    if (!record) return null;
    if (record.removed === undefined) record.removed = false;
    if (!record.removal) record.removal = { status: 'idle', flow: '', stage: '', message: '', attempts: 0, timerId: null, nextOutcome: 'removed', error: false, preview: null };
    return record.removal;
  }
  function hash64(text) {
    let h = 2166136261;
    for (let i = 0; i < String(text).length; i++) { h ^= String(text).charCodeAt(i); h = Math.imul(h, 16777619); }
    const part = (h >>> 0).toString(16).padStart(8, '0');
    return part.repeat(8).slice(0, 64);
  }
  function planFor(record) {
    attach(record);
    const src = (record.access && record.access.source) || {};
    const site = (record.site && (record.site.address || record.site.origin)) || '';
    const invitations = (src.clients || []).length;
    const core = { id: record.id, fingerprint: record.fingerprint || '', host: record.host, site, backups: 3, invitations };
    return { token: hash64('removal:' + JSON.stringify(core)), host: record.host, site, backups: 3, invitations };
  }
  function confirmedOwnerId(record) {
    if (!M.win1412adminowners || !Array.isArray(record.sshOwners)) return null;
    const o = record.sshOwners.find((x) => x.connected && x.confirmed && x.bindingFingerprint === record.fingerprint);
    return o ? o.id : null;
  }
  function hasConfirmed(record) { return !!(M.win1412adminmaintenance && M.win1412adminmaintenance.hasConfirmedSsh(record)); }
  function supports(record, feature) { return !!(M.win1412adminconditions && M.win1412adminconditions.supports(record, feature)); }
  function hasPending(record) { return !!(record && (record.hasPending === true || (record.maintenance && record.maintenance.pending) || (Array.isArray(record.pendingOps) && record.pendingOps.length > 0))); }
  function keyBlocked(record) { return !!(record && (record.blockedByKeyChange === true || record.keyChanged === true)); }
  function defaultProfileId(record) {
    const clients = (record && record.access && record.access.source && record.access.source.clients) || [];
    const admin = clients.find((c) => c.role === 'admin') || clients[0];
    return admin ? admin.id : (record && (record.profileInternalId || 'profile-1'));
  }
  function channelIdentity(record) {
    const ch = M.win1412adminconditions && M.win1412adminconditions.activeChannel(record);
    if (!ch) return null;
    const clients = (record.access && record.access.source && record.access.source.clients) || [];
    if (ch.kind === 'ssh') return { kind: 'ssh', ownerId: confirmedOwnerId(record), provider: 'ssh' };
    if (ch.kind === 'direct') {
      const ds = record.directSession || {};
      const candidate = (record.directProfiles || []).find((p) => p.id === ds.profileId);
      const profileId = candidate ? candidate.id : (ds.profileId || ds.profile || defaultProfileId(record));
      const profile = clients.find((c) => c.id === (ds.clientId || (candidate ? candidate.clientId : profileId)));
      if (!profile) return null;
      return { kind: 'direct', profileId, clientId: profile.id, initiator: ds.initiator || ('vpn:' + profile.id), provider: 'direct' };
    }
    const profileId = record.confirmedVpnProfileId || record.vpnProfileId || defaultProfileId(record);
    const profile = clients.find((c) => c.id === profileId);
    if (!profile) return null;
    return { kind: 'vpn', profileId, clientId: profile.id, initiator: record.vpnInitiator || ('vpn:' + profile.id), provider: 'vpn' };
  }
  function sameChannel(a, b) {
    if (!a || !b || a.kind !== b.kind) return false;
    if (a.kind === 'ssh') return a.ownerId === b.ownerId;
    return a.profileId === b.profileId && a.initiator === b.initiator && a.clientId === b.clientId;
  }
  function canRemoveByInvitation(record) {
    return !hasPending(record) && !keyBlocked(record) && !hasConfirmed(record) && supports(record, 'removal_preview') && supports(record, 'removal_receipt') && !!channelIdentity(record);
  }
  function showRemovalPlan(record) {
    return !hasPending(record) && !keyBlocked(record) && !hasConfirmed(record) && !canRemoveByInvitation(record) && supports(record, 'removal_preview') && !!channelIdentity(record);
  }
  function canRemoveViaSsh(record) { return !hasPending(record) && !keyBlocked(record) && !!(hasConfirmed(record) && record.canRemoveViaSsh === true); }
  function preview(state, record, flow) {
    attach(record);
    const ssh = canRemoveViaSsh(record), invitation = canRemoveByInvitation(record);
    flow = flow || (ssh ? 'ssh' : invitation ? 'invitation' : '');
    if (flow === 'ssh' && !ssh) return null;
    if (flow !== 'ssh' && flow !== 'invitation') return null;
    if (flow === 'invitation' && !invitation) return null;
    if (record.removal.status === 'running') return null;
    if (hasPending(record) || keyBlocked(record)) return null;
    const channel = channelIdentity(record);
    if (!channel) return null;
    const p = planFor(record);
    record.removal.preview = { token: p.token, flow, fingerprint: record.fingerprint, ownerId: flow === 'ssh' ? confirmedOwnerId(record) : null, host: p.host, plan: p, channel, cardId: record.id, selectionId: state && state.serversAdmin && state.serversAdmin.selectedId != null ? state.serversAdmin.selectedId : null };
    return record.removal.preview;
  }
  function cancelPreview(record) { attach(record); record.removal.preview = null; return true; }
  function validatePreview(state, record, flow, token) {
    attach(record); const r = record.removal, p = r.preview;
    const ssh = canRemoveViaSsh(record), invitation = canRemoveByInvitation(record);
    const validFlow = flow === 'ssh' ? ssh : flow === 'invitation' ? invitation : false;
    const currentToken = planFor(record).token;
    const selectionId = state && state.serversAdmin && state.serversAdmin.selectedId != null ? state.serversAdmin.selectedId : null;
    const cardOk = !!p && p.cardId === record.id && p.selectionId === selectionId;
    const samePreview = !!p && p.flow === flow && p.token === token && p.token === currentToken && p.fingerprint === record.fingerprint && validFlow;
    const channelSame = !!p && sameChannel(p.channel, channelIdentity(record));
    const sameBinding = flow !== 'ssh' || (p && p.ownerId && p.ownerId === confirmedOwnerId(record));
    const pendingOk = !hasPending(record), keyOk = !keyBlocked(record);
    let reason = '';
    if (!pendingOk) reason = 'pending';
    else if (!keyOk) reason = 'key';
    else if (!samePreview) reason = 'plan';
    else if (!channelSame || !sameBinding) reason = 'channel';
    else if (!cardOk) reason = 'card';
    return { ok: !reason, reason, p, validFlow, currentToken, samePreview, channelSame, sameBinding, cardOk };
  }
  function rejectPreview(state, record, flow, reason) {
    const r = record.removal;
    r.preview = null; r.flow = flow || ''; r.timerId = null; r.status = 'changed'; r.error = true;
    if (reason === 'pending') r.message = 'Другая операция ещё выполняется. Дождитесь её завершения.';
    else if (flow === 'ssh') r.message = 'План изменился. Откройте удаление снова и проверьте состав.';
    else r.message = 'План изменился. Заново откройте удаление и проверьте состав.';
    setNotice(state, r.message, 'warning');
    return false;
  }
  function windowConfirmed(state, record, flow, token) {
    const v = validatePreview(state, record, flow, token);
    if (!v.ok) return rejectPreview(state, record, flow, v.reason);
    return true;
  }
  function confirmBegin(state, record, flow, token) {
    const v = validatePreview(state, record, flow, token);
    if (!v.ok) return rejectPreview(state, record, flow, v.reason);
    const r = record.removal;
    r.preview = null;
    return begin(state, record, flow, true);
  }
  function planView(state, record) {
    const p = planFor(record);
    const summary = p.site ? `Сайт ${p.site} будет отключён. Данные сохранятся в архиве на VPS.` : 'Сайт не настроен.';
    return `<div class="w1412-sv-dialog-subline">${esc(record ? record.displayName + ' · ' + p.host : '')}</div>
      <p class="w1412-sv-dialog-copy">План полного удаления MIGA с VPS:</p>
      <ol class="w1412-sv-rules"><li>Проверить доступ владельца по SSH.</li><li>Остановить службу MIGA и удалить установленные файлы.</li><li>Сохранить журнал операции; VPN-профиль и правила на этом устройстве не удаляются.</li></ol>
      <div class="w1412-sv-hint" data-testid="sv-removal-plan-summary">Сервер · ${esc(p.host)}<br>Приглашения · ${p.invitations}<br>Резервные копии · ${p.backups}<br>${esc(summary)}</div>
      <div class="w1412-sv-hint">Только просмотр. Для полного удаления подключитесь по SSH.</div>`;
  }
  function schedule(record) {
    if (!notify) return;
    if (record.removal.timerId && typeof clearTimeout === 'function') clearTimeout(record.removal.timerId);
    record.removal.timerId = setTimeout(function () {
      if (record.removal.status !== 'running') return;
      advance(record);
      if (notify) notify();
      if (record.removal.status === 'running') schedule(record);
    }, 190);
    if (record.removal.timerId && typeof record.removal.timerId.unref === 'function') record.removal.timerId.unref();
  }
  function begin(state, record, flow, fromPreview) {
    attach(record);
    const ssh = hasConfirmed(record);
    const invitation = canRemoveByInvitation(record);
    record.removal.flow = flow || (ssh ? 'ssh' : 'invitation');
    if (record.removal.flow === 'ssh' && !canRemoveViaSsh(record)) { record.removal.status = 'not_started'; record.removal.error = true; record.removal.message = 'Не удалось получить состав установки. Проверьте SSH и повторите проверку.'; return false; }
    if (record.removal.flow === 'invitation' && !invitation) { record.removal.status = 'not_started'; record.removal.error = true; record.removal.message = 'Не удалось подтвердить план и доступность квитанций. Команда удаления не отправлена.'; return false; }
    record.removal.status = 'running'; record.removal.error = false; record.removal.message = '';
    record.removal.attempts = (record.removal.attempts || 0) + 1;
    record.removal.stage = record.removal.flow === 'ssh' ? 'preview' : 'recheck';
    record.removal.message = record.removal.stage === 'preview' ? 'Проверка состава установки…' : 'Повторно проверяем план и связь с сервером…';
    schedule(record);
    return true;
  }
  function setNotice(state, text, kind) { if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'Полное удаление MIGA', text, kind: kind || 'warning' }; }
  function cleanup(state, record) {
    record.removed = true; record.showDashboard = false; record.showInstallation = false; record.siteAvailable = false; record.updateAvailable = false;
    record.showRemovalPlan = false; record.canRemoveByInvitation = false;
    record.channelLabelOverride = 'MIGA удалена с VPS'; record.situationOverride = 'MIGA удалена с VPS.';
    if (record.service) { record.service.running = false; record.service.version = ''; }
    if (Array.isArray(record.sshOwners)) {
      for (const o of record.sshOwners) { o.connected = false; o.confirmed = false; o.bindingFingerprint = ''; o.savedPassword = false; }
      if (M.win1412adminowners) M.win1412adminowners.syncCard(record);
    }
    record.hasConfirmedVpn = false;
    if (record.access) {
      record.access.enabled = false;
      if (record.access.source) { record.access.source.clients = []; record.access.source.sessions = []; }
      record.access.clients = []; record.access.sessions = [];
      if (record.access.capabilities) { record.access.capabilities.management = false; record.access.capabilities.ssh_diagnostics = false; record.access.capabilities.vpn_update = false; record.access.capabilities.removal_preview = false; record.access.capabilities.removal_receipt = false; }
    }
    if (record.maintenance) record.maintenance.pending = null;
  }
  function finish(state, record, outcome) {
    const r = record.removal;
    r.timerId = null;
    const msg = {
      removed: r.flow === 'ssh' ? 'MIGA полностью удалена с VPS. Компоненты и резервные копии MIGA удалены с сервера.' : 'Сервер подтвердил полное удаление MIGA.',
      partial: r.flow === 'ssh' ? 'Удаление не завершено. Этап — удаление компонентов. Проверьте состояние сервера через диагностику перед дальнейшими действиями.' : 'Удаление выполнено частично. Проверьте состояние VPS по SSH.',
      changed: r.flow === 'ssh' ? 'План изменился. Откройте удаление снова и проверьте состав.' : 'План изменился. Заново откройте удаление и проверьте состав.',
      failed: r.flow === 'ssh' ? 'Сервер сообщил об ошибке удаления. Проверьте состояние VPS по SSH.' : 'Сервер сообщил об ошибке удаления. Проверьте состояние VPS по SSH.',
      unknown: r.flow === 'ssh' ? 'Результат удаления не получен. Проверьте состояние сервера перед повтором.' : 'Исход неизвестен. Проверьте состояние VPS по SSH перед повтором.',
      not_started: r.flow === 'ssh' ? 'Не удалось получить состав установки. Проверьте SSH и повторите проверку.' : 'Не удалось подтвердить план и доступность квитанций. Команда удаления не отправлена.'
    }[outcome] || 'Не удалось выполнить удаление.';
    r.status = outcome || 'failed'; r.stage = ''; r.message = msg; r.error = outcome !== 'removed';
    if (outcome === 'removed') { cleanup(state, record); r.status = 'removed'; r.error = false; setNotice(state, msg, 'success'); }
    else if (outcome === 'partial') { record.showDashboard = false; record.showInstallation = false; record.siteAvailable = false; record.updateAvailable = false; record.channelLabelOverride = 'Удаление MIGA не завершено'; setNotice(state, msg, 'warning'); }
    else if (outcome === 'unknown') { record.showDashboard = false; record.siteAvailable = false; record.channelLabelOverride = 'Исход удаления неизвестен'; setNotice(state, msg, 'warning'); }
    else setNotice(state, msg, 'warning');
    r.message = msg;
  }
  function advance(record, state) {
    attach(record); const r = record.removal; if (r.status !== 'running') return false;
    const st = state || (typeof stateGetter === 'function' ? stateGetter() : stateGetter);
    if (r.flow === 'ssh') {
      if (r.stage === 'preview' && !canRemoveViaSsh(record)) { finish(st, record, 'not_started'); return true; }
      if (r.stage === 'preview') { r.stage = 'remove'; r.message = 'Удаление компонентов на VPS…'; return true; }
      if (r.stage === 'remove') { finish(st, record, r.nextOutcome || 'removed'); return true; }
    } else {
      if (r.stage === 'recheck' && !canRemoveByInvitation(record)) { finish(st, record, 'not_started'); return true; }
      if (r.stage === 'recheck') { r.stage = 'wait'; r.message = 'Ожидаем подтверждения удаления. Не закрывайте MIGA.'; return true; }
      if (r.stage === 'wait') { finish(st, record, r.nextOutcome || 'removed'); return true; }
    }
    return false;
  }
  function view(state, record) {
    attach(record); const r = record.removal; if (!r || r.status === 'idle') return '';
    return `<div class="w1412-sv-removal" data-testid="admin-removal-state" data-status="${esc(r.status)}"><div class="w1412-sv-hint">${esc(r.message || '')}</div>${r.status !== 'running' && r.status !== 'removed' ? '<div class="w1412-sv-hint" data-testid="admin-removal-reopen-hint">Чтобы повторить, заново откройте удаление: проверьте план и подтвердите его.</div>' : ''}</div>`;
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
  M.win1412adminremoval = { attach, setNotifier, begin, advance, planFor, planView, view, finish, preview, windowConfirmed, confirmBegin, cancelPreview, canRemoveByInvitation, showRemovalPlan, canRemoveViaSsh, hasConfirmed, hasPending, keyBlocked, channelIdentity, validatePreview };
})(typeof globalThis !== 'undefined' ? globalThis : this);
