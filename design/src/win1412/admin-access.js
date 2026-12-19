/*
 * Windows 1.4.12 — modern administration access slice (roles / invitations / sessions).
 * Source basis: ServerClientsWindow.cs and ServerManagementWindow.cs from commit a798eaf.
 * Local in-memory stand only: no SSH, network, real clients, claims or server mutations.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const clone = (v) => v === undefined ? undefined : JSON.parse(JSON.stringify(v));
  const PAGE_SIZE = 2;
  const BASE_EPOCH = Math.floor(Date.UTC(2026, 11, 18, 12, 0, 0) / 1000);

  function caps(record) { return (record && record.access && record.access.capabilities) || {}; }
  function selected(state) { return M.win1412servers.selectedRecord(state); }
  function isModernRecord(record) { return !!(record && record.access && record.access.enabled); }
  function capabilitiesFor(record) {
    const ssh = record && record.kind !== 'vpn' && record.hasSsh !== false;
    const explicit = record && record.accessCapabilities || {};
    return {
      management: explicit.management !== false,
      client_roles: explicit.client_roles !== undefined ? !!explicit.client_roles : ssh,
      admin_claim: explicit.admin_claim !== undefined ? !!explicit.admin_claim : ssh,
      client_expiry: explicit.client_expiry !== undefined ? !!explicit.client_expiry : ssh,
      sessions_paged: explicit.sessions_paged !== undefined ? !!explicit.sessions_paged : true,
      vpn_update: explicit.vpn_update === true,
      removal_preview: explicit.removal_preview === true,
      removal_receipt: explicit.removal_receipt === true,
      site_transfer: explicit.site_transfer === true,
      server_restart: explicit.server_restart === true
    };
  }
  // Возможности определяются данными записи, а не именем сценария.
  function modernAllowed(state) { return !!(state && state.serversAdmin); }
  function hasModern(state) {
    const r = selected(state);
    return modernAllowed(state) && !!r && isModernRecord(r) && state.adminSection === 'clients';
  }
  function hasModernSessions(state) {
    const r = selected(state);
    return modernAllowed(state) && !!r && isModernRecord(r) && state.adminSection === 'sessions';
  }
  function setNotice(state, text, kind, title) {
    state.serversAdmin.notice = { title: title || 'Приглашения', text, kind: kind || 'info' };
  }
  function formatExpiry(expiresAt) {
    const n = Number(expiresAt) || 0;
    if (n <= 0) return '';
    const model = M.win1412model;
    if (model && typeof model.formatInvitationExpiry === 'function') return model.formatInvitationExpiry(n);
    return new Date(n * 1000).toISOString().slice(0, 16).replace('T', ' ');
  }
  function accessLabel(row) {
    if (!row.hasDetails) return 'Сведения недоступны';
    const role = row.pending ? 'Администратор · ожидает активации' : row.role === 'admin' ? 'Администратор' : 'VPN';
    const expiry = row.expiryAt > 0 ? ' · до ' + formatExpiry(row.expiryAt) : '';
    return role + expiry + ' · ID ' + row.id;
  }
  function countLabel(row) {
    if (!row.hasDetails) return '›';
    return 'Сеансов ' + row.sessions + ' / ' + (row.limit === 0 ? 'общий' : row.limit) + '  ›';
  }
  function displayLabel(row) {
    if (!row.hasDetails) return 'ID ' + row.id + ' — сведения недоступны';
    const limit = row.limit === 0 ? 'общий лимит сервера' : String(row.limit);
    const expiry = row.expiryAt > 0 ? ' · до ' + formatExpiry(row.expiryAt) : '';
    return row.name + ' — подключений: ' + row.sessions + ', лимит: ' + limit +
      (row.role === 'admin' ? ' · Администратор сервера' : ' · Пользователь') + expiry;
  }
  function initialOf(row) {
    const text = String(row.name || '').trim();
    if (!text) return '?';
    return Array.from(text)[0].toUpperCase();
  }
  function recount(record) {
    const a = record.access;
    if (!a) return;
    const byId = {};
    for (const s of a.sessions) if (s.clientId) byId[s.clientId] = (byId[s.clientId] || 0) + 1;
    for (const c of a.clients) c.sessions = c.hasDetails ? (byId[c.id] || 0) : 0;
    record.sessions = clone(a.sessions);
  }
  function refreshAccess(record) {
    const a = record.access;
    a.clients = clone(a.source.clients);
    a.sessions = clone(a.source.sessions);
    recount(record);
    for (const c of a.clients) c.expiresAt = Number(c.expiryAt) || 0;
    if (a.ui.selectedId && !a.clients.some((c) => c.id === a.ui.selectedId)) a.ui.selectedId = null;
    a.ui.sessionPage = Math.max(0, Math.min(a.ui.sessionPage || 0, Math.max(0, Math.ceil(a.sessions.length / PAGE_SIZE) - 1)));
  }
  function attach(record) {
    const clients = [
      { id: 'client-alpha', name: 'Тестовый ноутбук', limit: 1, role: 'user', revision: 4, expiryAt: 0, pending: false, hasDetails: true },
      { id: 'client-beta', name: 'Планшет', limit: 0, role: 'user', revision: 2, expiryAt: 1800027000, pending: false, hasDetails: true },
      { id: 'client-admin', name: 'Администратор · штат', limit: 1, role: 'admin', revision: 3, expiryAt: 0, pending: false, hasDetails: true },
      { id: 'client-pending', name: 'Новый администратор', limit: 1, role: 'admin', revision: 1, expiryAt: 0, pending: true, hasDetails: true },
      { id: 'client-hidden', name: '', limit: 0, role: 'user', revision: 0, expiryAt: 0, pending: false, hasDetails: false }
    ];
    const sessions = (record.sessions || []).map((src) => {
      const session = clone(src);
      if (Object.prototype.hasOwnProperty.call(session, 'clientId')) return session;
      if (session.self) return { ...session, clientId: '' };
      const byName = clients.find((c) => c.hasDetails && c.name === src.client);
      const clientId = byName ? byName.id : src.id === 'sess-beta' ? 'client-beta' : 'client-alpha';
      return { ...session, clientId };
    });
    record.access = {
      enabled: true,
      capabilities: capabilitiesFor(record),
      source: { clients: clone(clients), sessions: clone(sessions) },
      clients: [], sessions: [],
      ui: { mode: 'list', selectedId: null, draft: null, baseline: null, nextId: 1, settingsOpen: false, maxSessionsDraft: String(record.settings.maxSessions), confirm: null, error: '', refreshError: '', sessionPage: 0, lastRefresh: '' }
    };
    if (record.hasConfirmedVpn === undefined) record.hasConfirmedVpn = record.kind === 'vpn' && record.access.enabled === true;
    refreshAccess(record);
    if (M.win1412admindiagnostics) M.win1412admindiagnostics.attach(record);
  }
  function adoptLegacy(state, record) {
    if (!state || !state.invitations || !record || !record.access) return false;
    const a = record.access, legacy = state.invitations;
    const clients = (legacy.rows || []).map((row) => ({
      id: row.id, name: row.name || '', limit: Number(row.limit) || 0, role: row.role === 'admin' ? 'admin' : 'user',
      revision: Number(legacy.revision) || 1, expiryAt: Number(row.expiresAt) || 0, pending: !!row.pending,
      hasDetails: row.hasDetails !== false, sessions: Number(row.sessions) || 0
    }));
    const sessions = [];
    for (const row of legacy.rows || []) {
      for (let i = 0; i < Math.max(0, Number(row.sessions) || 0); i++) sessions.push({
        id: 'sess-' + row.id + '-' + (i + 1), clientId: row.id, client: row.name || '', protocol: 'v2', active: true, self: false
      });
    }
    a.source.clients = clone(clients); a.source.sessions = clone(sessions);
    a.ui.mode = 'list'; a.ui.selectedId = null; a.ui.draft = null; a.ui.baseline = null; a.ui.confirm = null; a.ui.error = ''; a.ui.refreshError = '';
    a.ui.sessionPage = 0; a.ui.maxSessionsDraft = String(legacy.maxSessions == null ? 64 : legacy.maxSessions);
    record.settings.maxSessions = Number(legacy.maxSessions) || 64;
    refreshAccess(record);
    return true;
  }
  function currentClient(record) {
    const a = record && record.access;
    return a && a.ui.selectedId ? a.clients.find((c) => c.id === a.ui.selectedId) || null : null;
  }
  function isNewDraft(record) { return !!(record && record.access && record.access.ui.mode === 'edit' && !record.access.ui.selectedId); }
  function baselineFor(row, cap) {
    if (!row) return { name: '', limit: '1', days: cap.client_expiry ? '7' : '', role: false };
    return { name: row.hasDetails ? row.name : '', limit: row.hasDetails ? String(row.limit) : '', days: '', role: !!(row.hasDetails && row.role === 'admin') };
  }
  function hasDraft(record) {
    const a = record && record.access;
    if (!a || a.ui.mode !== 'edit' || !a.ui.draft || !a.ui.baseline) return false;
    const row = currentClient(record);
    if (row && !row.hasDetails) return false;
    return JSON.stringify(a.ui.draft) !== JSON.stringify(a.ui.baseline);
  }
  function roleRestriction(record) {
    if (!record || !record.access) return null;
    if (record.roleRestrictionText) return record.roleRestrictionText;
    if (caps(record).client_roles && record.hasSsh && record.service && !record.service.running)
      return 'Изменение роли по SSH доступно при запущенной службе MIGA.';
    return null;
  }
  function roleVisible(record) {
    const a = record.access, row = currentClient(record), d = a.ui.draft;
    if (!d) return false;
    const baselineAdmin = !!(row && row.hasDetails && row.role === 'admin');
    const canClear = !!d.role !== baselineAdmin;
    return !!caps(record).client_roles || canClear;
  }
  function roleDisabled(record) {
    const a = record.access, row = currentClient(record);
    if (row && !row.hasDetails) return true;
    const restriction = roleRestriction(record);
    const baselineAdmin = !!(row && row.hasDetails && row.role === 'admin');
    const canClear = !!a.ui.draft.role !== baselineAdmin;
    return !!(restriction && !canClear);
  }
  function promote(record) {
    const row = currentClient(record), d = record.access.ui.draft;
    return !!(row && row.hasDetails && row.role !== 'admin' && d && d.role);
  }
  function cancelClaim(record) {
    const row = currentClient(record), d = record.access.ui.draft;
    return !!(row && row.pending && d && !d.role);
  }
  function saveLabel(record) {
    const row = currentClient(record);
    if (!row) return 'Выдать доступ';
    if (!row.hasDetails) return '';
    if (promote(record)) return 'Новое приглашение администратора…';
    if (cancelClaim(record)) return 'Отозвать приглашение…';
    return 'Сохранить изменения';
  }
  function roleHint(record) {
    const a = record.access, d = a.ui.draft, row = currentClient(record);
    const restriction = roleRestriction(record);
    if (restriction) return restriction;
    if (promote(record)) return 'Администратор получит отдельное одноразовое приглашение. У остальных сохранится обычный VPN.';
    if (cancelClaim(record)) return 'Отзовите это приглашение до активации. Для обычного VPN выдайте новое.';
    if (d.role) return 'Один администратор на одном устройстве. Может управлять и удалять MIGA с подтверждением.';
    if (!row || row.role !== 'admin') {
      if (caps(record).admin_claim === false) return 'Для одноразовых приглашений администратора обновите MIGA на сервере.';
    }
    return 'Только подключение к VPN.';
  }
  function openNew(state, preset) {
    const record = selected(state), a = record && record.access; if (!a) return false;
    a.ui.mode = 'edit'; a.ui.selectedId = null; a.ui.error = '';
    a.ui.draft = baselineFor(null, caps(record));
    if (preset) {
      if (preset.name !== undefined) a.ui.draft.name = preset.name;
      if (preset.role !== undefined) a.ui.draft.role = !!preset.role;
    }
    a.ui.baseline = clone(a.ui.draft);
    return true;
  }
  function openEditor(state, id) {
    const record = selected(state), a = record && record.access; if (!a) return false;
    const row = a.clients.find((c) => c.id === id); if (!row) return false;
    a.ui.mode = 'edit'; a.ui.selectedId = id; a.ui.error = '';
    a.ui.draft = baselineFor(row, caps(record));
    a.ui.baseline = clone(a.ui.draft);
    return true;
  }
  function closeEditor(record) {
    const a = record && record.access; if (!a) return;
    a.ui.mode = 'list'; a.ui.selectedId = null; a.ui.draft = null; a.ui.baseline = null; a.ui.error = '';
  }
  function validateDraft(record) {
    const a = record.access, ui = a.ui, row = currentClient(record), d = ui.draft || {};
    if (row && !row.hasDetails) return 'Сведения недоступны.';
    const name = String(d.name == null ? '' : d.name);
    if (!name.trim() || name.length > 256 || name.includes('\0')) return 'Укажите имя устройства или получателя.';
    const limitText = String(d.limit == null ? '' : d.limit);
    if (!/^\d+$/.test(limitText) || Number(limitText) > 512) return 'Лимит подключений: целое число 0–512.';
    const c = caps(record);
    if (c.client_expiry) {
      const daysText = String(d.days == null ? '' : d.days);
      const isNew = !row;
      if (isNew) {
        if (!/^\d+$/.test(daysText) || Number(daysText) < 1) return 'Укажите срок действия приглашения в днях. Для нового доступа нужен минимум один день.';
      } else if (daysText !== '' && !/^\d+$/.test(daysText)) return 'Укажите срок действия приглашения в днях. Для нового доступа нужен минимум один день.';
    }
    const roleChanged = !row ? !!d.role : !!d.role !== (row.role === 'admin');
    if (roleChanged) {
      const restriction = roleRestriction(record);
      if (restriction) return restriction;
      if (d.role && !c.admin_claim) return 'Для одноразовых приглашений администратора обновите MIGA на сервере.';
    }
    return '';
  }
  function addClient(state, record) {
    const a = record.access, ui = a.ui, d = ui.draft, c = caps(record);
    const error = validateDraft(record); if (error) { ui.error = error; return true; }
    let id;
    do { id = 'client-new-' + (a.ui.nextId++); } while (a.source.clients.some((x) => x.id === id));
    const expiresAt = c.client_expiry && Number(d.days) > 0 ? BASE_EPOCH + Number(d.days) * 86400 : 0;
    const row = { id, name: String(d.name), limit: Number(d.limit), role: d.role ? 'admin' : 'user', revision: 1, expiryAt: expiresAt, pending: !!d.role, hasDetails: true, sessions: 0 };
    a.source.clients.push(row);
    refreshAccess(record); closeEditor(record);
    setNotice(state, 'Приглашение создано. Передайте его получателю.', 'success');
    return true;
  }
  function updateClient(state, record) {
    const a = record.access, ui = a.ui, d = ui.draft, row = currentClient(record), c = caps(record);
    const source = a.source.clients.find((x) => x.id === row.id);
    if (!source || !source.hasDetails) {
      refreshAccess(record); closeEditor(record);
      setNotice(state, 'Приглашение больше недоступно. Проверьте обновлённый список.', 'warning');
      return true;
    }
    if ((source.revision || 0) !== (row.revision || 0)) {
      refreshAccess(record);
      const latest = currentClient(record);
      ui.baseline = latest ? baselineFor(latest, c) : baselineFor(null, c);
      setNotice(state, 'На сервере изменилось приглашение. Актуальная ревизия ' + latest.revision + '. ' + displayLabel(latest) +
        '. Ваши правки сохранены в полях. Проверьте их перед повторным сохранением.', 'warning');
      return true;
    }
    const error = validateDraft(record); if (error) { ui.error = error; return true; }
    const next = { name: String(d.name), limit: Number(d.limit), role: d.role ? 'admin' : 'user' };
    next.expiryAt = source.expiryAt;
    if (c.client_expiry && String(d.days) !== '') next.expiryAt = Number(d.days) === 0 ? 0 : BASE_EPOCH + Number(d.days) * 86400;
    next.pending = next.role === 'admin' ? !!source.pending : false;
    const changed = next.name !== source.name || next.limit !== source.limit || next.role !== source.role || next.expiryAt !== source.expiryAt || next.pending !== source.pending;
    if (!changed) return true;
    source.name = next.name; source.limit = next.limit; source.role = next.role; source.expiryAt = next.expiryAt; source.pending = next.pending;
    source.revision = (source.revision || 0) + 1;
    refreshAccess(record); closeEditor(record);
    setNotice(state, 'Изменения сохранены.', 'success');
    return true;
  }
  function saveDraft(state) {
    const record = selected(state), a = record && record.access; if (!a || a.ui.mode !== 'edit') return true;
    const row = currentClient(record);
    if (row && !row.hasDetails) return true;
    if (row && row.role === 'user' && a.ui.draft.role) { a.ui.confirm = { kind: 'promote', clientId: row.id }; return true; }
    if (row && row.pending && !a.ui.draft.role) { requestRevoke(state); return true; }
    return row ? updateClient(state, record) : addClient(state, record);
  }
  function requestDisconnect(state) {
    const record = selected(state), a = record && record.access, row = currentClient(record); if (!a || !row || !row.hasDetails || row.pending || row.sessions <= 0) return true;
    a.ui.confirm = { kind: 'disconnect', clientId: row.id }; return true;
  }
  function requestRevoke(state) {
    const record = selected(state), a = record && record.access, row = currentClient(record); if (!a || !row || !row.hasDetails) return true;
    a.ui.confirm = { kind: row.pending ? 'revoke-pending' : 'revoke', clientId: row.id }; return true;
  }
  function requestBack(state, target = 'back') {
    const record = selected(state), a = record && record.access; if (!a) return false;
    if (hasDraft(record)) { a.ui.confirm = { kind: 'discard', next: { kind: target } }; return true; }
    closeEditor(record); return true;
  }
  function requestSessionDisconnect(state, sessionId) {
    const record = selected(state), a = record && record.access; if (!a) return true;
    const row = a.sessions.find((s) => s.id === sessionId); if (!row || row.self || row.canDisconnect === false) return true;
    a.ui.confirm = { kind: 'session-disconnect', sessionId }; return true;
  }
  function performConfirm(state) {
    const record = selected(state), a = record && record.access; if (!a || !a.ui.confirm) return true;
    const c = a.ui.confirm, ui = a.ui;
    if (c.kind === 'promote') {
      const name = ui.draft ? ui.draft.name : '';
      ui.confirm = null; openNew(state, { name, role: true }); return true;
    }
    if (c.kind === 'discard') {
      const next = c.next || {}; ui.confirm = null; closeEditor(record);
      if (next.kind === 'tab') M.win1412servers.setAdminSection(state, next.tab);
      else if (next.kind === 'back') M.win1412servers.adminBack(state);
      else if (next.kind === 'nav' && M.win1412model) M.win1412model.navigate(state, next.section);
      return true;
    }
    if (c.kind === 'disconnect' || c.kind === 'revoke' || c.kind === 'revoke-pending') {
      const clientId = c.clientId;
      if (c.kind === 'disconnect') {
        a.source.sessions = a.source.sessions.filter((s) => s.clientId !== clientId);
        ui.confirm = null; refreshAccess(record);
        setNotice(state, 'Текущие сеансы отключены. Устройство сможет подключиться снова.', 'success');
      } else {
        a.source.clients = a.source.clients.filter((x) => x.id !== clientId);
        a.source.sessions = a.source.sessions.filter((s) => s.clientId !== clientId);
        ui.confirm = null; refreshAccess(record); closeEditor(record);
        setNotice(state, c.kind === 'revoke-pending' ? 'Одноразовое приглашение отозвано.' : 'Доступ отозван. Повторный вход по этому приглашению невозможен.', 'success');
      }
      return true;
    }
    if (c.kind === 'session-disconnect') {
      const sessionId = c.sessionId;
      a.source.sessions = a.source.sessions.filter((s) => s.id !== sessionId || s.self);
      ui.confirm = null; refreshAccess(record);
      setNotice(state, 'Сеанс отключён.', 'success');
      return true;
    }
    return true;
  }
  function refreshClients(state) {
    const record = selected(state), a = record && record.access; if (!a) return true;
    if (a.failNextRefresh) { a.failNextRefresh = false; a.ui.refreshError = 'Не удалось обновить список приглашений. Проверьте соединение и повторите.'; return true; }
    refreshAccess(record); a.ui.refreshError = ''; a.ui.lastRefresh = 'только что';
    setNotice(state, 'Список приглашений обновлён.', 'info'); return true;
  }
  function refreshSessions(state) {
    const record = selected(state), a = record && record.access; if (!a) return true;
    if (a.failNextRefresh) { a.failNextRefresh = false; a.ui.refreshError = 'Не удалось обновить список сеансов. Проверьте соединение и повторите.'; return true; }
    refreshAccess(record); a.ui.refreshError = '';
    setNotice(state, 'Список сеансов обновлён.', 'info'); return true;
  }
  function toggleSettings(state) {
    const record = selected(state), a = record && record.access; if (!a) return true;
    a.ui.settingsOpen = !a.ui.settingsOpen;
    if (a.ui.settingsOpen) a.ui.maxSessionsDraft = String(record.settings.maxSessions);
    return true;
  }
  function saveMaxSessions(state) {
    const record = selected(state), a = record && record.access; if (!a) return true;
    const n = Number(a.ui.maxSessionsDraft);
    if (!Number.isInteger(n) || n < 1 || n > 512) { state.ui.alert = { kind: 'error', title: 'Приглашения', message: 'Максимум подключений сервера: целое число 1–512.' }; return true; }
    record.settings.maxSessions = n; record.settings.revision = (record.settings.revision || 0) + 1;
    a.ui.maxSessionsDraft = String(n);
    a.ui.settingsOpen = false;
    setNotice(state, 'Общий лимит сервера сохранён: ' + n + '.', 'success'); return true;
  }
  function blockLeave(state, next) {
    const record = selected(state);
    if (!record || !record.access || state.adminSection !== 'clients' || record.access.ui.mode !== 'edit') return false;
    if (!hasDraft(record)) return false;
    record.access.ui.confirm = { kind: 'discard', next }; return true;
  }
  function handleChange(state, el) {
    const kind = el && el.dataset && el.dataset.change; if (!kind || !kind.startsWith('1412-adm-')) return false;
    const record = selected(state), a = record && record.access; if (!a) return false;
    if (kind === '1412-adm-max-sessions') { a.ui.maxSessionsDraft = String(el.value == null ? '' : el.value); return true; }
    if (a.ui.mode !== 'edit') return false;
    if (kind === '1412-adm-client-name') { a.ui.draft.name = String(el.value == null ? '' : el.value); a.ui.error = ''; return true; }
    if (kind === '1412-adm-client-limit') { a.ui.draft.limit = String(el.value == null ? '' : el.value); a.ui.error = ''; return true; }
    if (kind === '1412-adm-client-days') { a.ui.draft.days = String(el.value == null ? '' : el.value); a.ui.error = ''; return true; }
    if (kind === '1412-adm-client-role') { a.ui.draft.role = !!el.checked; a.ui.error = ''; return true; }
    return false;
  }
  function handleAction(state, action, el) {
    if (!action || !action.startsWith('1412-adm-')) return false;
    const record = selected(state), a = record && record.access; if (!a) return false;
    const ds = el && el.dataset ? el.dataset : {};
    if (action === '1412-adm-client-new') return openNew(state);
    if (action === '1412-adm-client-edit') return openEditor(state, ds.id);
    if (action === '1412-adm-client-back') return requestBack(state,'list');
    if (action === '1412-adm-client-save') return saveDraft(state);
    if (action === '1412-adm-client-disconnect') return requestDisconnect(state);
    if (action === '1412-adm-client-revoke') return requestRevoke(state);
    if (action === '1412-adm-client-refresh') return refreshClients(state);
    if (action === '1412-adm-clients-settings-toggle') return toggleSettings(state);
    if (action === '1412-adm-clients-settings-save') return saveMaxSessions(state);
    if (action === '1412-adm-session-refresh') return refreshSessions(state);
    if (action === '1412-adm-session-disconnect') return requestSessionDisconnect(state, ds.id);
    if (action === '1412-adm-sessions-prev') { a.ui.sessionPage = Math.max(0, (a.ui.sessionPage || 0) - 1); return true; }
    if (action === '1412-adm-sessions-next') { a.ui.sessionPage = Math.min(Math.max(0, Math.ceil(a.sessions.length / PAGE_SIZE) - 1), (a.ui.sessionPage || 0) + 1); return true; }
    if (action === '1412-adm-confirm-yes') return performConfirm(state);
    if (action === '1412-adm-confirm-no') { a.ui.confirm = null; return true; }
    return false;
  }
  function handleKey(state, key) {
    if (key !== 'Escape') return false;
    const record = selected(state);
    if (!record || !record.access || state.adminSection !== 'clients') return false;
    const a = record.access;
    if (a.ui.confirm) { a.ui.confirm = null; return true; }
    if (a.ui.mode === 'edit') return requestBack(state);
    return false;
  }
  function onSection(record, tab) {
    if (!record || !record.access) return;
    if (tab === 'sessions') record.access.ui.refreshError = '';
    if (tab === 'clients') record.access.ui.error = '';
  }
  function confirmMessage(confirm, record) {
    if (!confirm) return '';
    switch (confirm.kind) {
      case 'promote': return 'Создать отдельное приглашение администратора для одного устройства? Исходный VPN и его параметры останутся без изменений.';
      case 'disconnect': return 'Отключить текущие сеансы? Устройство сможет подключиться снова.';
      case 'revoke': return 'Отозвать доступ и закрыть все его подключения? Повторный вход по этому приглашению станет невозможен.';
      case 'revoke-pending': return 'Отозвать одноразовое приглашение? Активировать его больше не получится. При необходимости выдайте новое приглашение VPN.';
      case 'session-disconnect': return 'Отключить выбранный сеанс?';
      case 'discard': return 'Отказаться от несохранённых изменений приглашения?';
      default: return '';
    }
  }
  function confirmLabel(confirm) {
    if (!confirm) return 'Продолжить';
    return { promote: 'Создать приглашение', disconnect: 'Отключить', revoke: 'Отозвать', 'revoke-pending': 'Отозвать', 'session-disconnect': 'Отключить', discard: 'Отказаться' }[confirm.kind] || 'Продолжить';
  }

  M.win1412adminaccess = {
    attach, adoptLegacy, capabilitiesFor, hasModern, hasModernSessions, modernAllowed, caps, selected, currentClient, isNewDraft, hasDraft, accessLabel, countLabel, displayLabel, initialOf,
    roleRestriction, roleVisible, roleDisabled, roleHint, promote, cancelClaim, saveLabel, validateDraft,
    openNew, openEditor, closeEditor, saveDraft, requestBack, requestDisconnect, requestRevoke, requestSessionDisconnect,
    confirmMessage, confirmLabel, refreshClients, refreshSessions, blockLeave, handleChange, handleAction, handleKey, onSection,
    refreshAccess, PAGE_SIZE
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
