/*
 * Windows «Серверы» model for MIGA 1.4.12-qa (commit a798eaf…).
 *
 * Source basis (kept under design/reference/1.4.12/):
 *   MIGA Agent/MainWindow.xaml(.cs)             — VpnRows, OpenVpnRowMenu_Click
 *   MIGA Agent/Administration/AdminPanel.xaml   — Vps list / card / row menu
 *   MIGA Agent/Administration/AdminPanel*.cs    — card actions, dialogs, confirmation
 *   MIGA Agent/Views/Dialogs/…                  — invitation source, server management, ports
 *   MIGA Agent/Views/PackageExchangeWindow.cs   — share-access dialog
 *
 * Everything is synthetic and local to the in-memory state. No SSH, files,
 * clipboard, network or service is touched: the dialogs and their results are
 * honest mock transitions, not real administrative operations.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const T = M.win1412tunnel;
  const clone = (value) => JSON.parse(JSON.stringify(value));
  const SECTIONS = ['clients', 'sessions', 'diagnostics', 'settings', 'ports'];
  const LOG_LEVELS = ['none', 'error', 'warning', 'info', 'debug'];
  const INVALID_INVITATION = 'Проверьте текст приглашения. Вставьте его целиком (до 1 МиБ).';
  const INVITATION_SIZE_ERROR = 'Размер данных должен быть от 1 байта до 1 МиБ.';
  const INVITATION_TEXT_ERROR = 'Текст содержит недопустимые символы.';
  const USER_PACKAGE_MAX_BYTES = 1048576;

  function makeHex(seed) {
    let a = 0x811c9dc5, b = 0x9e3779b9;
    const text = String(seed);
    for (let i = 0; i < text.length; i++) {
      a = Math.imul(a ^ text.charCodeAt(i), 0x01000193) >>> 0;
      b = Math.imul(b + text.charCodeAt(i), 0x85ebca6b) >>> 0;
    }
    return (a.toString(16).padStart(8, '0') + b.toString(16).padStart(8, '0')).repeat(2).slice(0, 32);
  }

  function sampleInvitation(kind, state, profile) {
    const counter = state.serversAdmin ? state.serversAdmin.nextImport++ : 1;
    const data = kind === 'admin'
      ? { name: 'Резервный узел', host: '203.0.113.70', firstPort: 10000, lastPort: 15000, profileId: makeHex('admin-new-' + counter), admin: true, deviceBound: true, claim: true }
      : kind === 'qr'
        ? { name: 'Сервер из QR', host: '203.0.113.61', firstPort: 10000, lastPort: 15000, profileId: makeHex('qr-' + counter), admin: false, deviceBound: false }
        : { name: profile ? profile.name : 'Сервер из файла', host: profile ? profile.serverIp : '203.0.113.52', firstPort: profile ? profile.controlPortsStart : 10000, lastPort: profile ? profile.controlPortsEnd : 15000, profileId: profile ? profile.profileId : makeHex('file-' + counter), admin: false, deviceBound: false };
    return 'MIGA-INVITE:' + JSON.stringify(data);
  }

  function hasLoneSurrogate(raw) {
    for (let i = 0; i < raw.length; i++) {
      const code = raw.charCodeAt(i);
      if (code >= 0xD800 && code <= 0xDBFF) {
        const next = i + 1 < raw.length ? raw.charCodeAt(i + 1) : 0;
        if (next < 0xDC00 || next > 0xDFFF) return true;
        i++;
      } else if (code >= 0xDC00 && code <= 0xDFFF) return true;
    }
    return false;
  }
  function parseInvitation(value) {
    const raw = String(value == null ? '' : value);
    const fail = (message, code) => { const e = new Error(message); if (code) e.code = code; return e; };
    // ClientFileActivation.ReadInvitationText checks UTF-16 Length before encoding,
    // then DecodePayload checks the UTF-8 byte count (UserPackageCodec.MaxBytes).
    if (raw.length > USER_PACKAGE_MAX_BYTES) throw fail(INVITATION_SIZE_ERROR, 'size');
    if (hasLoneSurrogate(raw)) throw fail(INVITATION_TEXT_ERROR, 'chars');
    const bytes = new TextEncoder().encode(raw);
    if (bytes.length <= 0 || bytes.length > USER_PACKAGE_MAX_BYTES) throw fail(INVITATION_SIZE_ERROR, 'size');
    let text = raw;
    while (text.startsWith('\uFEFF')) text = text.slice(1);
    text = text.trim();
    if (text.startsWith('MIGA-INVITE:')) {
      let data;
      try { data = JSON.parse(text.slice('MIGA-INVITE:'.length)); } catch (_) { throw new Error(INVALID_INVITATION); }
      if (!data || typeof data !== 'object' || typeof data.host !== 'string' || !data.host.trim() || typeof data.profileId !== 'string' || data.profileId.length < 16) {
        throw new Error(INVALID_INVITATION);
      }
      return {
        kind: 'invitation', legacy: true,
        name: typeof data.name === 'string' && data.name.trim() ? data.name.trim() : data.host,
        host: data.host.trim(),
        firstPort: Number.isInteger(data.firstPort) ? data.firstPort : 10000,
        lastPort: Number.isInteger(data.lastPort) ? data.lastPort : 15000,
        profileId: data.profileId,
        fingerprint: typeof data.fingerprint === 'string' && data.fingerprint.trim() ? data.fingerprint.trim() : makeHex('legacy-fp:' + data.profileId),
        clientId: typeof data.clientId === 'string' && data.clientId.trim() ? data.clientId.trim() : 'legacy-client-' + data.profileId.slice(0, 16),
        admin: !!data.admin,
        deviceBound: !!data.deviceBound,
        claim: !!data.claim,
        protocol: typeof data.protocol === 'string' ? data.protocol : 'auto',
        accessId: typeof data.accessId === 'string' ? data.accessId : ''
      };
    }
    if (text.startsWith('MIGA-PACKAGE:')) {
      let data;
      try { data = JSON.parse(text.slice('MIGA-PACKAGE:'.length)); } catch (_) { throw new Error(INVALID_INVITATION); }
      const row = data && data.servers && data.servers[0];
      if (!row || typeof row !== 'object' || typeof row.host !== 'string' || !row.host.trim() || typeof row.id !== 'string' || !row.id) throw new Error(INVALID_INVITATION);
      // A rules package has no invitation identity: credentials are never replaced by its rules.
      const rules = {
        apps: Array.isArray(row.apps) ? row.apps.filter((x) => typeof x === 'string') : [],
        domains: Array.isArray(row.domains) ? row.domains.filter((x) => typeof x === 'string') : [],
        ips: Array.isArray(row.ips) ? row.ips.filter((x) => typeof x === 'string') : []
      };
      return {
        kind: 'rules', legacy: false, platform: 'windows', packageId: data.packageId || row.id,
        name: typeof row.name === 'string' && row.name.trim() ? row.name.trim() : row.host.trim(), host: row.host.trim(),
        firstPort: Number.isInteger(row.firstPort) ? row.firstPort : 10000, lastPort: Number.isInteger(row.lastPort) ? row.lastPort : 15000,
        profileId: null, admin: false, deviceBound: false, claim: false, rules,
        routing: data.routing || null
      };
    }
    throw new Error(INVALID_INVITATION);
  }

  function session(id, client, protocol, active, self) {
    return { id, client, protocol, active: active !== false, self: !!self };
  }
  function defaultSessions() {
    return [
      session('sess-alpha', 'Тестовый ноутбук', 'v2', true, false),
      session('sess-beta', 'Планшет', 'v2', false, false),
      session('sess-self', 'Это устройство', 'v2', true, true)
    ];
  }
  function settingsFor() {
    return {
      dnsServer: '1.1.1.1', logLevel: 'info', maxSessions: 64, revision: 7,
      draft: { dnsServer: '1.1.1.1', logLevel: 'info', maxSessions: '64', revision: 7 }
    };
  }
  function diagnosticsFor() {
    return { statusText: '', networkText: '', timeText: '', udpText: '', udpLow: '0', udpHigh: '' };
  }
  function portsFor() {
    return { start: 10000, end: 15000, first: '10000', last: '15000', packageAvailable: false, notice: '' };
  }
  function adminRecord(id, displayName, host, options) {
    const o = options || {};
    return {
      id, displayName, host, sshUser: o.sshUser == null ? 'root' : o.sshUser,
      hasSsh: o.hasSsh !== false, sshConnected: !!o.sshConnected,
      kind: o.kind || 'ssh',
      profileInternalId: o.profileInternalId || null,
      vpnAtSameHostId: o.vpnAtSameHostId || null,
      siteAvailable: !!o.siteAvailable,
      showDashboard: o.showDashboard !== false,
      showInstallation: !!o.showInstallation,
      updateAvailable: !!o.updateAvailable,
      availableUpdate: o.availableUpdate || '1.4.4',
      canRemoveViaSsh: !!o.canRemoveViaSsh,
      canRemoveByInvitation: !!o.canRemoveByInvitation,
      showRemovalPlan: !!o.showRemovalPlan,
      ownerUsers: Array.isArray(o.ownerUsers) ? o.ownerUsers.slice() : null,
      channelLabelOverride: o.channelLabelOverride || '',
      site: o.site ? JSON.parse(JSON.stringify(o.site)) : { enabled: true, https: 'unknown', address: 'https://downloads.example.test', status: '', log: [], operation: '' },
      busy: false, isAvailable: true,
      service: { running: o.running !== false, version: '1.4.4', paused: !!o.paused },
      settings: settingsFor(),
      sessions: o.sessions || defaultSessions(),
      diagnostics: diagnosticsFor(),
      ports: portsFor(),
      situationOverride: o.situationOverride || '',
      sshPassword: '', saveSshPassword: false,
      draft: false
    };
  }
  function findProfile(state, id) { return state.tunnel.profiles.find((p) => p.id === id) || ((state.serversAdmin && state.serversAdmin.hiddenProfiles) || []).find((p) => p.id === id) || null; }
  function findRecord(state, id) { return state.serversAdmin.records.find((r) => r.id === id) || null; }
  function profileForRecord(state, record) { return record && record.profileInternalId ? findProfile(state, record.profileInternalId) : null; }
  function recordForProfile(state, profile) { return state.serversAdmin.records.find((r) => r.profileInternalId === profile.id) || null; }
  function selectedRecord(state) { return findRecord(state, state.serversAdmin.selectedId); }
  function currentCard(state) { return state.serversAdmin.draft || selectedRecord(state); }
  function serviceLine(record) {
    const svc = record.service || {};
    const sessions = (record.sessions || []).length;
    const max = (record.settings && record.settings.maxSessions) || 64;
    return `Служба ${svc.running ? 'запущена' : 'остановлена'}. Версия ${svc.version || '1.4.4'}. Сеансов ${sessions} из ${max}.`;
  }
  function channelLabel(record) {
    if (record.channelLabelOverride) return record.channelLabelOverride;
    if (record.showInstallation) return 'SSH подключён · MIGA не установлена · Есть права на установку';
    const confirmed = M.win1412adminowners ? M.win1412adminowners.hasConfirmedSsh(record) : record.sshConnected;
    if (confirmed) return 'SSH · Ключ проверен' + (record.service.version ? ' · ' + record.service.version : '');
    if (record.showDashboard) return 'По приглашению · Администратор';
    return record.sshConnected ? 'SSH подключён' : 'Управление не подключено';
  }
  function cardStatus(record) {
    if (!record.showDashboard || record.showInstallation) return '';
    const svc = record.service;
    if (record.statusUnavailable || !svc?.version) return 'Состояние VPN не подтверждено. Повторите проверку.';
    const status = svc.paused ? 'VPN остановлен' : svc.running ? 'VPN работает' : 'Служба остановлена';
    return `${status} · версия ${svc.version} · сеансов ${record.sessions.length}`;
  }
  function ensureProfileExtras(state) {
    for (const p of state.tunnel.profiles) {
      p.localAdminOnly = !!p.localAdminOnly;
      p.hasAdministrativeAccess = !!p.hasAdministrativeAccess;
      if (!Number.isFinite(p.controlPortsStart)) p.controlPortsStart = 10000;
      if (!Number.isFinite(p.controlPortsEnd)) p.controlPortsEnd = 15000;
      if (p.connectionStatus == null) p.connectionStatus = p.requiresInvitation || !p.profileId ? 'Не настроен: добавьте приглашение' : 'Подключение не проверено';
    }
  }
  function defaultAdminRecords(state) {
    const stockholm = findProfile(state, 'profile-stockholm');
    const north = adminRecord('vps-north', 'Север', '203.0.113.10', { sshUser: 'root', profileInternalId: stockholm ? stockholm.id : null, kind: 'ssh', sessions: defaultSessions() });
    north.listLabelOverride = '203.0.113.10 · SSH владельца';
    const south = adminRecord('vps-south', 'Юг', '198.51.100.77', { sshUser: 'operator', profileInternalId: null, kind: 'ssh', sessions: [session('sess-south', 'Резервный ноутбук', 'v2', false, false)] });
    south.directProfiles = [{ id: 'direct-south-1', clientId: 'client-admin', host: '198.51.100.77', selectionLabel: 'Юг · приглашение администратора', hiddenFromRoutes: true, enabled: true, storedCredentialId: 'direct-cred-south-1' }];
    south.listLabelOverride = '198.51.100.77 · Нет подключения';
    north.maintenanceOnVpnPage = true;
    north.canRemoveViaSsh = true;
    north.bundleAvailable = true;
    north.accessCapabilities = {server_restart:true};
    const west = adminRecord('vps-west', 'Запад', '203.0.113.11', { sshUser: 'operator', sshConnected: true, profileInternalId: null, kind: 'ssh', sessions: [], siteAvailable: true, updateAvailable: true });
    west.service.version = '1.4.2';
    west.listLabelOverride = '203.0.113.11 · SSH владельца';
    return [north, south, west];
  }
  function referenceAdminRecords(state) {
    const stockholm = findProfile(state, 'profile-stockholm');
    const a = adminRecord('ref-north', 'Север', '203.0.113.10', { sshUser: 'root', sshConnected: true, profileInternalId: stockholm ? stockholm.id : null, kind: 'ssh', sessions: defaultSessions() });
    a.channelLabelOverride = '203.0.113.10 · SSH владельца';
    const b = adminRecord('ref-south', 'Юг', '198.51.100.24', { sshUser: '', hasSsh: false, profileInternalId: null, kind: 'vpn', sessions: [] });
    b.channelLabelOverride = '198.51.100.24 · Нет подключения';
    const c = adminRecord('ref-west', 'Запад', '203.0.113.11', { sshUser: 'operator', sshConnected: true, profileInternalId: null, kind: 'ssh', sessions: [] });
    c.channelLabelOverride = '203.0.113.11 · SSH владельца';
    return [a, b, c];
  }
  function sameNameAdminRecords(state) {
    const first = findProfile(state, 'profile-same-1');
    const second = findProfile(state, 'profile-same-2');
    const records = [
      adminRecord('vps-same-ssh', 'Одинаковый узел', '203.0.113.10', { sshUser: 'root', profileInternalId: first ? first.id : null, kind: 'ssh', vpnAtSameHostId: 'vps-same-vpn', sessions: [session('sess-a', 'Ноутбук администратора', 'v2', true, false)] }),
      adminRecord('vps-same-vpn', 'Одинаковый узел', '203.0.113.10', { sshUser: '', hasSsh: false, profileInternalId: second ? second.id : null, kind: 'vpn', sessions: [session('sess-same-b', 'Резервный ноутбук', 'v2', true, false)] })
    ];
    records[1].accessCapabilities = { client_roles: true, admin_claim: true, client_expiry: true, vpn_update: true, removal_preview: true, removal_receipt: true, site_transfer: true };
    records[1].canRemoveByInvitation = true;
    records[1].service.version = '1.4.4';
    records[0].sshOwnerSeeds = [
      { id: 'same-ssh-root', host: '203.0.113.10', user: 'root', connected: true, confirmed: true, active: true },
      { id: 'same-ssh-operator', host: '203.0.113.19', user: 'operator', connected: false, confirmed: false }
    ];
    return records;
  }
  function fullAdminRecords(state) {
    const stockholm = findProfile(state, 'profile-stockholm');
    const main = adminRecord('vps-full', 'Север', '203.0.113.10', {
      sshUser: 'root', sshConnected: true, profileInternalId: stockholm ? stockholm.id : null, kind: 'ssh', sessions: defaultSessions(),
      siteAvailable: true, updateAvailable: true, canRemoveViaSsh: true, showRemovalPlan: true, ownerUsers: ['root', 'operator', 'admin'],
      site: { enabled: true, https: 'ok', address: 'https://downloads.example.test', status: '', mode: 'full', sequence: 116, release: '1.4.12', channel: 'qa', publishedChannel: 'qa', lastCheck: '18:14:08', log: ['Сайт включён.', 'HTTPS проверен: сертификат действителен.'], operation: '' }
    });
    main.site.checkedAt = '2026-12-18 12:00:00Z';
    main.service.version = '1.4.2'; main.availableUpdate = '1.4.4';
    const installer = adminRecord('vps-install', 'Новый узел', '198.51.100.77', {
      sshUser: 'root', sshConnected: true, profileInternalId: null, kind: 'ssh', sessions: [],
      showDashboard: false, showInstallation: true,
      channelLabelOverride: 'SSH подключён · MIGA не установлена · Есть права на установку',
      situationOverride: ''
    });
    installer.availableUpdate = '1.4.4';
    return [main, installer];
  }
  function miga26AdminRecords(state) {
    const stockholm = findProfile(state, 'profile-stockholm');
    const ny = adminRecord('vps-newyork', 'NewYork', '203.0.113.42', {
      sshUser: 'root', sshConnected: true, profileInternalId: stockholm ? stockholm.id : null, kind: 'ssh',
      sessions: defaultSessions(), updateAvailable: true, availableUpdate: '1.4.4'
    });
    ny.service.version = '1.4.2';
    ny.listLabelOverride = '203.0.113.42 · SSH владельца';
    ny.miga26Card = true;
    ny.savedName = 'NewYork'; ny.savedHost = '203.0.113.42'; ny.savedSshUser = 'root';
    ny.draftName = 'NewYork'; ny.draftHost = '203.0.113.42'; ny.draftSshUser = 'root';
    ny.cardDirty = false; ny.sshPasswordEditing = false; ny.sshPasswordDraft = ''; ny.sshPasswordError = '';
    ny.activeOperationLabel = '';
    const london = adminRecord('vps-london', 'London', '198.51.100.88', {
      sshUser: 'operator', sshConnected: false, profileInternalId: null, kind: 'ssh', sessions: []
    });
    london.listLabelOverride = '198.51.100.88 · Нет подключения';
    london.miga26Card = true;
    london.savedName = 'London'; london.savedHost = '198.51.100.88'; london.savedSshUser = 'operator';
    london.draftName = 'London'; london.draftHost = '198.51.100.88'; london.draftSshUser = 'operator';
    london.cardDirty = false; london.sshPasswordEditing = false; london.sshPasswordDraft = ''; london.sshPasswordError = '';
    london.activeOperationLabel = '';
    return [ny, london];
  }
  function create(state) {
    ensureProfileExtras(state);
    const id = state.scenarioId || '';
    let records;
    if (id === 'servers-empty-admin-dark') records = [];
    else if (id === 'servers-admin-ref-dark') records = referenceAdminRecords(state);
    else if (id === 'servers-admin-full-dark') records = fullAdminRecords(state);
    else if (id === 'miga26-update-block-dark') records = miga26AdminRecords(state);
    else if (id === 'servers-admin-clients-dark') records = [defaultAdminRecords(state)[0]];
    else if (id === 'servers-admin-same-name-dark') {
      const first = findProfile(state, 'profile-same-1');
      const second = findProfile(state, 'profile-same-2');
      if (first) first.localAdminOnly = true;
      if (second) second.localAdminOnly = false;
      records = sameNameAdminRecords(state);
    }
    else if (id === 'servers-same-name-dark') {
      const first = findProfile(state, 'profile-same-1');
      const second = findProfile(state, 'profile-same-2');
      if (first) first.localAdminOnly = true;
      if (second) second.localAdminOnly = false;
      records = [sameNameAdminRecords(state)[0], defaultAdminRecords(state)[1]];
    } else records = defaultAdminRecords(state);
    const admin = {
      records, selectedId: records.length ? records[0].id : null,
      rowMenu: null, modal: null, notice: null, draft: null, nextImport: 1,
      clipboard: '', files: [], shareSeq: 1
    };
    state.serversAdmin = admin;
    for (const rec of records) attachModernAccess(state, rec);
    if (M.win1412adminaccess && state.legacyInvitations) {
      admin.initialInvitationOwnerId = admin.selectedId;
      for (const rec of records) if (rec.access) M.win1412adminaccess.adoptLegacy(state, rec);
      const owner = findRecord(state, admin.initialInvitationOwnerId);
      if (owner && owner.access) {
        // Стартовый список эталона читает снимок того же record.access и те же счётчики.
        state.invitations.rows = owner.access.clients;
        state.invitations.maxSessions = String(owner.settings.maxSessions);
        state.invitations.maxSessionsDraft = state.invitations.maxSessions;
      }
    }
    if (id === 'servers-empty-vpn-dark') {
      state.tunnel.profiles = [];
      state.tunnel.splitPrimaryServerId = null;
      state.tunnel.fullRoutingServerId = null;
    }
    ensureProfileExtras(state);
    syncServerContext(state);
    return admin;
  }
  function attachModernAccess(state, record) {
    if (!record) return;
    if (M.win1412adminmaintenance) M.win1412adminmaintenance.attach(record);
    if (M.win1412adminowners) M.win1412adminowners.attach(record);
    if (M.win1412adminremoval) M.win1412adminremoval.attach(record);
    if (!M.win1412adminaccess || record.access) return;
    M.win1412adminaccess.attach(record);
  }
  function enableModernAccess(state) {
    if (state.serversAdmin.modernAccessEnabled) return;
    state.serversAdmin.modernAccessEnabled = true;
  }
  function syncServerContext(state) {
    const record = selectedRecord(state);
    if (!record) return;
    state.server = { id: record.id, name: record.displayName, host: record.host, channel: record.hasSsh ? 'SSH' : 'По приглашению' };
  }
  function currentSectionRecord(state) { return selectedRecord(state) || currentCard(state); }
  function profileRow(state, p) {
    const adminRecordFor = recordForProfile(state, p);
    const canShare = T.canUseForFullRouting(p);
    return {
      canShare,
      invitationTitle: p.requiresInvitation || !p.profileId ? 'Добавить приглашение' : 'Изменить приглашение',
      canManage: p.localAdminOnly || !!adminRecordFor,
      managementEnabled: !p.requiresInvitation && !!(p.profileId && String(p.profileId).length === 32),
      status: p.enabled ? (p.connectionStatus || (p.requiresInvitation || !p.profileId ? 'Не настроен: добавьте приглашение' : 'Подключение не проверено')) : 'Подключение отключено в настройках',
      initial: (String(p.name || p.serverIp || '?').trim()[0] || '?').toUpperCase()
    };
  }
  function recordRow(state, record) {
    const p = profileForRecord(state, record);
    const ao = M.win1412adminowners ? M.win1412adminowners.actionOwner(record) : null;
    const hasConfirmed = ao ? M.win1412adminowners.hasConfirmedSsh(record) : false;
    const view = {
      ...record, profile: p, hasProfile: !!p,
      channelLabel: channelLabel(record),
      listLabel: record.listLabelOverride || `${record.host} · ${record.hasSsh ? 'SSH владельца' : 'Нет подключения'}`,
      situation: record.situationOverride || cardStatus(record),
      ownerSummary: ao ? `${ao.user}@${ao.host}:22 · ${ao.connected ? 'подключён' : 'нет сеанса'}` : (record.hasSsh && record.sshUser ? `${record.sshUser}@${record.host}:22 · ${record.sshConnected ? 'подключён' : 'нет сеанса'}` : `${record.host}:22 · нет сеанса`),
      ownerAction: ao ? (ao.connected ? 'Отключить SSH' : 'Подключиться по SSH') : (record.hasSsh ? (record.sshConnected ? 'Отключить SSH' : 'Подключиться по SSH') : 'Подключиться по SSH'),
      canRemoveViaSsh: M.win1412adminremoval ? M.win1412adminremoval.canRemoveViaSsh(record) : (M.win1412adminowners ? !!(record.canRemoveViaSsh && hasConfirmed) : record.canRemoveViaSsh),
      canRemoveByInvitation: M.win1412adminremoval ? M.win1412adminremoval.canRemoveByInvitation(record) : (M.win1412adminowners ? !!(record.canRemoveByInvitation && !hasConfirmed) : record.canRemoveByInvitation),
      showRemovalPlan: M.win1412adminremoval ? M.win1412adminremoval.showRemovalPlan(record) : record.showRemovalPlan,
      canConnectDevice: !!(p && p.hiddenFromRoutes && !p.localAdminOnly),
      canShareHidden: !!(p && p.hiddenFromRoutes && !p.localAdminOnly),
      hasHiddenRoute: !!(p && p.hiddenFromRoutes),
      canRemove: record.isAvailable !== false && !record.busy,
      showDashboard: record.showDashboard !== false && !record.editingOwner,
      showInstallation: !!record.showInstallation && !record.editingOwner && !record.timedOut,
      ownerUsers: record.ownerUsers || null
    };
    return view;
  }
  function settingsSnapshot(record) {
    const {dnsServer,logLevel,maxSessions,revision} = record.settings;
    return {dnsServer,logLevel,maxSessions:String(maxSessions),revision};
  }
  function settingsDirty(record) {
    const s = record && record.settings;
    if (!s || !s.draft) return false;
    return s.draft.dnsServer !== s.dnsServer || s.draft.logLevel !== s.logLevel || String(s.draft.maxSessions) !== String(s.maxSessions);
  }
  // Keep IPv4 and IPv6 in separate number spaces. The exclusive upper
  // boundary can be 2^128, so never round an address through Number.
  function ruleRange(value) {
    const text = String(value).trim().replace(/\s*[-–—]\s*/g, '-');
    const bits = text.includes(':') ? 128 : 32;
    function read(s) {
      if (bits === 32) {
        const octets = s.split('.');
        if (octets.length !== 4 || octets.some(x => !/^(?:0|[1-9]\d{0,2})$/.test(x) || +x > 255)) return null;
        return octets.reduce((n, x) => (n << 8n) + BigInt(x), 0n);
      }
      if (!/^[\da-f:.]+$/i.test(s) || !s.includes(':')) return null;
      let address;
      try { address = new URL('http://[' + s + ']/').hostname.slice(1, -1); } catch { return null; }
      const [a,b] = address.split('::');
      const left = a ? a.split(':') : [], right = b ? b.split(':') : [];
      const words = left.concat(Array(8-left.length-right.length).fill('0'), right);
      const n = words.reduce((n, x) => (n << 16n) + BigInt('0x'+x), 0n);
      return (n >> 125n) === 1n ? n : null;
    }
    const parts = text.split(/[-/]/);
    if (parts.length > 2) return null;
    let first = read(parts[0]);
    if (first === null) return null;
    if (text.includes('/')) {
      if (!/^\d{1,3}$/.test(parts[1]) || +parts[1] > bits || (bits === 128 && +parts[1] < 3)) return null;
      const size = 1n << BigInt(bits - Number(parts[1]));
      first -= first % size;
      return { first, last: first + size - 1n, bits };
    }
    const last = parts.length === 2 ? read(parts[1]) : first;
    return last === null || last < first ? null : { first, last, bits };
  }
  function ruleAddress(n, bits = 32) {
    const width = bits === 32 ? 8 : 16;
    const mask = (1n << BigInt(width)) - 1n;
    const words = Array.from({ length: bits / width }, (_,i) =>
      ((n >> BigInt(bits - (i+1)*width)) & mask).toString(bits === 32 ? 10 : 16));
    return bits === 32 ? words.join('.') : new URL('http://[' + words.join(':') + ']/').hostname.slice(1,-1);
  }
  function wildcardSuffixes(domain) {
    const out = []; let suffix = String(domain).startsWith('*.') ? String(domain).slice(2) : String(domain);
    while (suffix.indexOf('.') > 0) { out.push('*.' + suffix); suffix = suffix.slice(suffix.indexOf('.') + 1); }
    return out;
  }
  function rulePlanForCandidate(state, enabledId) {
    const t = state.tunnel;
    const listIds = new Set((t.ruleLists || []).map((l) => l.id));
    const enabledLists = new Set();
    for (const p of t.profiles) {
      const enabled = p.id === enabledId ? true : !!p.enabled;
      for (const id of Object.keys(p.listBindings || {})) {
        if (!p.listBindings[id]) continue;
        if (!listIds.has(id) || (enabled && enabledLists.has(id))) {
          return { error: 'Проверьте назначения списков. Список может быть активен только на одном включённом сервере.', warnings: [] };
        }
        if (enabled) enabledLists.add(id);
      }
    }
    const routes = t.profiles.map(() => ({ apps: [], domains: [], ips: [] }));
    if (t.routingMode === 'full') return { error: '', warnings: [], routes };
    const apps = new Map(), domains = new Map(), bounds = new Map([[32,new Map()], [128,new Map()]]);
    const ownerLabel = (i) => t.profiles[i].name || `Сервер ${i + 1}`;
    const add = (i, arrs) => {
      for (const app of arrs.apps || []) {
        const key = String(app).toLowerCase();
        if (!apps.has(key)) apps.set(key, { value: app, owners: new Set() }); apps.get(key).owners.add(i);
      }
      for (const domain of arrs.domains || []) {
        const key = String(domain).toLowerCase();
        if (!domains.has(key)) domains.set(key, { value: domain, owners: new Set() }); domains.get(key).owners.add(i);
      }
      for (const ip of arrs.ips || []) {
        const range = ruleRange(ip); if (!range) continue;
        const points = bounds.get(range.bits);
        if (!points.has(range.first)) points.set(range.first, []);
        if (!points.has(range.last + 1n)) points.set(range.last + 1n, []);
        points.get(range.first).push([i, 1]); points.get(range.last + 1n).push([i, -1]);
      }
    };
    for (let i = 0; i < t.profiles.length; i++) {
      const p = t.profiles[i]; const enabled = p.id === enabledId ? true : !!p.enabled;
      if (!enabled || p.hiddenFromRoutes || p.requiresInvitation) continue;
      if (!t.usingRoutingLibrary || p.manualMode) add(i, p.manualRules || {});
      if (t.usingRoutingLibrary) {
        for (const id of Object.keys(p.listBindings || {})) {
          if (!p.listBindings[id]) continue;
          const list = (t.ruleLists || []).find((x) => x.id === id); if (list) add(i, list);
        }
      }
    }
    const warnings = [];
    function warn(value, owners) {
      if (warnings.length < 100) warnings.push(value + ' — ' + [...owners].map(ownerLabel).join(', '));
      else if (warnings.length === 100) warnings.push('Есть и другие пересечения.');
    }
    for (const entry of apps.values()) {
      if (entry.owners.size > 1) warn(entry.value, entry.owners);
      else routes[entry.owners.values().next().value].apps.push(entry.value);
    }
    for (const [key, entry] of domains.entries()) {
      const matches = new Set(entry.owners), covered = new Set();
      for (const suffix of wildcardSuffixes(key)) {
        const also = domains.get(suffix);
        if (also) for (const owner of also.owners) {
          matches.add(owner);
          if (suffix !== key) covered.add(owner);
        }
      }
      for (const i of entry.owners) if (!covered.has(i)) routes[i].domains.push(entry.value);
      if (matches.size > 1) warn(entry.value, matches);
    }
    for (const [bits, points] of bounds) {
      const current = new Map();
      const interval = (first,end) => ruleAddress(first,bits) +
        (first === end-1n ? '' : '-' + ruleAddress(end-1n,bits));
      let previous = 0n, runStart = 0n, lastOwner = -1;
      for (const point of [...points.keys()].sort((a,b) => a < b ? -1 : a > b ? 1 : 0)) {
        const owner = current.size === 1 ? current.keys().next().value : -1;
        if (lastOwner !== owner) {
          if (lastOwner >= 0) routes[lastOwner].ips.push(interval(runStart, previous));
          runStart = previous;
          lastOwner = owner;
        }
        if (current.size > 1) warn(interval(previous,point), current.keys());
        for (const [i, delta] of points.get(point)) {
          const count = (current.get(i) || 0) + delta;
          if (count === 0) current.delete(i); else current.set(i,count);
        }
        previous = point;
      }
      if (lastOwner >= 0) routes[lastOwner].ips.push(interval(runStart, previous));
    }
    const overflow = routes.some(r => Object.values(r).some(a => a.length > 10000));
    return { error: overflow ? 'Слишком много правил у сервера.' : '', warnings, routes };
  }
  function routesEnableConflict(state, p) {
    if (!state.tunnel.usingRoutingLibrary || p.hiddenFromRoutes) return '';
    const plan = rulePlanForCandidate(state, p.id);
    if (plan.error) return plan.error;
    if (plan.warnings.length) return 'Разрешите пересечения маршрутов перед применением. ' + plan.warnings.slice(0, 5).join('\n');
    return '';
  }
  function derived(state) {
    const a = state.serversAdmin;
    const record = selectedRecord(state);
    return {
      vpnRows: T.routeClientProfiles(state.tunnel),
      adminRows: a.records.map((r) => recordRow(state, r)),
      selected: record,
      card: currentCard(state) ? recordRow(state, currentCard(state)) : null,
      modal: a.modal, rowMenu: a.rowMenu, notice: a.notice
    };
  }
  function openModal(state, modal) {
    state.serversAdmin.modal = modal;
    state.serversAdmin.rowMenu = null;
    state.ui.profileMenu = null;
  }
  function closeModal(state) { state.serversAdmin.modal = null; }
  function closeMenu(state) { state.serversAdmin.rowMenu = null; }
  function markEdited(state) { state.tunnel.profileEdits = true; }
  function setNotice(state, title, text, kind) { state.serversAdmin.notice = { title, text, kind: kind || 'info' }; }
  function openInputModal(state, purpose, title, label, value, confirmLabel, id, extra) {
    openModal(state, Object.assign({ type: 'input', purpose, title, label, value: value || '', confirmLabel: confirmLabel || 'Сохранить', targetId: id || null, error: '', host: '' }, extra || {}));
  }
  function openRenameVpn(state, p) {
    if (!p || p.isBusy) return;
    openInputModal(state, 'rename-vpn', 'Переименовать VPN-профиль', 'Новое название', p.name, 'Переименовать', p.id);
  }
  function openRenameAdmin(state, record) {
    if (!record || record.busy) return;
    openInputModal(state, 'rename-admin', 'Переименовать', 'Название', record.displayName, 'Сохранить', record.id);
  }
  function openShare(state, p) {
    if (!p) return;
    const identity = vpnIdentity(p);
    const payload = 'MIGA-INVITE:' + JSON.stringify({
      name: p.name, host: p.serverIp, firstPort: p.controlPortsStart, lastPort: p.controlPortsEnd,
      profileId: p.profileId, fingerprint: identity?.fingerprint, clientId: identity?.clientId,
      protocol: p.invitationProtocol || 'auto', accessId: p.invitationAccessId || '',
      admin: false, deviceBound: false
    });
    openModal(state, { type: 'share', profileId: p.id, title: 'Поделиться текущим доступом', showQr: false, notice: null, error: '',
      payload, fileName: 'miga-invitation.miga' });
  }
  function invitationTitle(p) { return p.requiresInvitation || !p.profileId ? 'Добавить приглашение' : 'Изменить приглашение'; }
  function openInvitationSource(state, p) {
    openModal(state, { type: 'invitation-source', profileId: p.id, title: invitationTitle(p), notice: null });
  }
  function makeInvitationImport(state, opts) {
    const method = opts.method || 'text';
    let value = opts.value;
    let fileName = opts.fileName || '';
    if (value == null && method === 'file' && state.serversAdmin.files.length) {
      value = state.serversAdmin.files[0].content;
      fileName = state.serversAdmin.files[0].name;
    }
    if (value == null) value = method === 'text' ? '' : sampleInvitation(opts.administrative ? 'admin' : method === 'qr' ? 'qr' : 'file', state, findProfile(state, opts.profileId));
    return {
      type: 'invitation-import', source: method, targetProfileId: opts.profileId || null,
      newServer: !!opts.newServer, administrative: !!opts.administrative,
      replaceAdmin: !!opts.replaceAdmin, targetCardId: opts.cardId || null,
      title: opts.title || (method === 'text' ? 'Применить приглашение MIGA' : method === 'qr' ? 'QR приглашения' : (opts.newServer ? 'Открыть файл с данными MIGA или QR-кодом' : 'Открыть файл MIGA')),
      instructions: opts.instructions || (method === 'text' ? 'Вставьте приглашение для текущего подключения. Правила перенаправления сохранятся.' : ''),
      value, fileName,
      confirmLabel: opts.confirmLabel || (opts.newServer ? 'Добавить сервер' : 'Применить'),
      error: '', notice: null, done: false
    };
  }
  function importSourceLabel(parsed) {
    return `1. ${parsed.name} · ${parsed.host}:${parsed.firstPort}–${parsed.lastPort} · ${parsed.kind === 'rules' ? 'Настройки' : 'VPN-доступ'}`;
  }
  function importAutoTarget(state, parsed) {
    if (parsed.kind === 'rules' || !parsed.profileId) return -1;
    return state.tunnel.profiles.findIndex((p) => p.profileId === parsed.profileId);
  }
  function openImportPreview(state, parsed) {
    openModal(state, {
      type: 'import-preview', title: 'Импорт .miga', parsed, mode: 0, matchingMode: 0, target: null,
      preview: null, messages: [], warning: '', error: '', confirmLabel: 'Импортировать'
    });
  }
  function invalidateImportPreview(m) { m.preview = null; m.messages = []; m.warning = ''; m.error = ''; }
  function importTarget(m, state) {
    if (m.matchingMode === 0) {
      const auto = importAutoTarget(state, m.parsed);
      if (auto >= 0) return auto;
    }
    return m.target == null || m.target === '' ? null : Number(m.target);
  }
  function reviewImportPreview(state, m) {
    const target = importTarget(m, state);
    if (target == null || Number.isNaN(target)) {
      m.preview = null; m.warning = 'Выберите цели для оставшихся строк и снова откройте предпросмотр.';
      m.messages = [`${importSourceLabel(m.parsed)} · выберите цель: Нет подходящего сохранённого сервера`];
      return;
    }
    const p = target < 1000 ? state.tunnel.profiles[target] : null;
    if (target < 1000 && !p) {
      m.preview = null; m.warning = 'Выберите цели для оставшихся строк и снова откройте предпросмотр.';
      m.messages = [`${importSourceLabel(m.parsed)} · выберите цель: Нет подходящего сохранённого сервера`];
      return;
    }
    const parsed = m.parsed;
    const messages = [];
    const primary = T.homePrimary(state.tunnel);
    const modeText = state.tunnel.routingMode === 'full' ? 'полный' : 'раздельный';
    messages.push(`После применения: основной сервер «${primary ? primary.name : parsed.name}», режим ${modeText}.`);
    const plan = { target, kind: parsed.kind === 'rules' ? 'rules' : 'invitation', changes: [], unchanged: [], skipped: [], changed: false };
    if (parsed.kind === 'invitation') {
      // PlanAsync for a personal invitation never rewrites saved access of an existing target.
      if (!p) {
        plan.action = 'new-invitation';
        plan.changes.push(`Добавить сервер «${parsed.name}» (${parsed.host}:${parsed.firstPort}–${parsed.lastPort}).`);
        plan.changes.push(`Добавить VPN-доступ «${parsed.name}»`);
        plan.changed = true;
      } else {
        const sameAccess = p.profileId === parsed.profileId;
        const sameEndpoint = p.serverIp === parsed.host && p.controlPortsStart === parsed.firstPort && p.controlPortsEnd === parsed.lastPort;
        const placeholder = p.requiresInvitation && sameEndpoint;
        if (placeholder) {
          plan.action = 'add-access';
          plan.changes.push(`Добавить VPN-доступ «${p.name}»`);
          plan.changed = true;
        } else if (sameAccess) {
          plan.action = 'noop';
          plan.unchanged.push(`Доступ к серверу «${p.name}» уже добавлен.`);
        } else {
          plan.action = 'skip-access';
          plan.skipped.push(`Приглашение для «${p.name}»: сохраняется текущий доступ.`);
        }
        const targetName = p.name; const endpoint = `${p.serverIp}:${p.controlPortsStart}–${p.controlPortsEnd}`;
        plan.unchanged.push(parsed.name === targetName && sameEndpoint
          ? `Сервер «${targetName}» (${endpoint}) уже в списке.`
          : `Запись «${parsed.name}» сопоставлена с «${targetName}» (${endpoint}). Имя и адрес сохранённого сервера останутся прежними.`);
      }
    } else {
      // A rules package has no invitation: it only changes effective manual rules of its target.
      const desired = parsed.rules || { apps: [], domains: [], ips: [] };
      const norm = (kind, value) => kind === 'apps' ? String(value).trim().toLowerCase() : kind === 'domains' ? String(value).trim().toLowerCase() : String(value).trim();
      const overlap = (kind, a, b) => {
        if (norm(kind, a) === norm(kind, b)) return true;
        if (kind === 'domains') return wildcardSuffixes(norm(kind, a)).includes(norm(kind, b)) || wildcardSuffixes(norm(kind, b)).includes(norm(kind, a));
        if (kind === 'ips') { const x = ruleRange(a), y = ruleRange(b); return !!x && !!y && x.bits === y.bits && x.first <= y.last && y.first <= x.last; }
        return false;
      };
      const rules = p ? clone(p.manualRules || { apps: [], domains: [], ips: [] }) : { apps: [], domains: [], ips: [] };
      const otherRules = state.tunnel.profiles.filter((x) => x !== p).flatMap((x) => Object.entries(x.manualRules || {}).flatMap(([k, arr]) => (arr || []).map((v) => ({ kind: k, value: v, owner: x.name }))));
      let planError = '';
      for (const kind of ['apps', 'domains', 'ips']) {
        const incoming = [...new Set((desired[kind] || []).map((v) => norm(kind, v)))];
        if (m.mode === 1) {
          for (const old of [...(rules[kind] || [])]) {
            if (!incoming.includes(norm(kind, old))) { rules[kind] = rules[kind].filter((v) => v !== old); plan.changes.push(`Удалить ${old} → «${p ? p.name : parsed.name}»`); plan.changed = true; }
          }
        }
        for (const inc of (desired[kind] || [])) {
          if ((rules[kind] || []).some((x) => overlap(kind, x, inc))) { plan.unchanged.push(`Маршрут ${inc} через «${p ? p.name : parsed.name}» уже настроен.`); continue; }
          const conflict = otherRules.find((x) => x.kind === kind && overlap(kind, x.value, inc));
          if (conflict) {
            if (m.mode === 1) { planError = `Правило «${inc}» пересекается с сохранённым назначением другого сервера. Выберите дополнение или другую цель.`; break; }
            plan.skipped.push(`Маршрут ${inc} через «${p ? p.name : parsed.name}»: пересекается с маршрутом ${conflict.value} через «${conflict.owner}».`); continue;
          }
          rules[kind] = [...(rules[kind] || []), inc];
          plan.changes.push(`Добавить маршрут ${inc} через «${p ? p.name : parsed.name}».`);
          plan.changed = true;
        }
        if (planError) break;
      }
      if (planError) { m.preview = null; m.warning = planError; m.messages = [importSourceLabel(m.parsed)]; m.error = planError; return; }
      plan.action = p ? 'rules-existing' : 'rules-new';
      plan.rules = rules;
      if (!plan.changes.length && !plan.skipped.length) plan.unchanged.push('Настройки уже совпадают с пакетом.');
    }
    messages.push(...plan.changes, ...plan.unchanged, ...plan.skipped);
    m.messages = messages; m.warning = ''; m.error = '';
    m.preview = plan;
  }
  function applyImportPreview(state, m) {
    if (!m || !m.preview) return false;
    const plan = m.preview; const parsed = m.parsed;
    if (plan.kind === 'invitation') {
      if (plan.action === 'new-invitation') {
        importProfile(state, parsed); markEdited(state);
      } else if (plan.action === 'add-access') {
        const p = state.tunnel.profiles[plan.target]; if (!p) return false;
        applyInvitationToProfile(state, p, parsed);
      }
      // noop / skip-access: the saved access is deliberately left untouched.
    } else {
      if (plan.action === 'rules-existing') {
        const p = state.tunnel.profiles[plan.target]; if (!p) return false;
        p.manualRules = clone(plan.rules); p.manualMode = true;
        p.manualRuleCount = ['apps', 'domains', 'ips'].reduce((n, k) => n + (plan.rules[k] || []).length, 0);
        markEdited(state);
      } else if (plan.action === 'rules-new') {
        const id = 'profile-import-' + (state.serversAdmin.nextImport++);
        const p = {
          id, profileId: null, name: parsed.name, serverIp: parsed.host, enabled: false,
          hiddenFromRoutes: false, requiresInvitation: true, sharedId: null,
          manualRuleCount: ['apps', 'domains', 'ips'].reduce((n, k) => n + (plan.rules[k] || []).length, 0),
          manualRules: clone(plan.rules), manualMode: true, listBindings: {}, isBusy: false, isDirty: false,
          localAdminOnly: false, hasAdministrativeAccess: false, controlPortsStart: parsed.firstPort, controlPortsEnd: parsed.lastPort,
          connectionStatus: 'Для подключения потребуется приглашение.'
        };
        state.tunnel.profiles.push(p); markEdited(state);
      }
    }
    closeModal(state);
    setNotice(state, 'Импорт .miga', plan.changed ? 'Настройки импортированы. Чтобы записать их, нажмите «Применить изменения».' : 'Конфигурация уже совпадает с файлом.', 'success');
    return true;
  }
  function openAddServerDialog(state, administrative) {
    openModal(state, { type: 'add-server', title: administrative ? 'Импорт административного приглашения' : 'Добавить сервер', administrative: !!administrative, step: 'methods', value: '', error: '', notice: null, confirmLabel: 'Продолжить' });
  }
  function openPortsImport(state, recordId) {
    const saved = (state.serversAdmin.portFiles || []).find(f => !recordId || f.recordId === recordId);
    const record = recordId ? findRecord(state, recordId) : saved ? findRecord(state,saved.recordId) : currentCard(state);
    const data = record ? { firstPort: record.ports.start, lastPort: record.ports.end, host: record.host } : null;
    openModal(state, { type: 'ports-import', recordId: record?.id, title: 'Импорт обновления портов',
      value: saved?.content || (data ? 'MIGA-PORTS:' + JSON.stringify(data) : ''), fileName:saved?.name, error: '', notice: null });
  }
  function openRemoveAdminModal(state, record) {
    if (!record) return;
    const p = profileForRecord(state, record);
    const options = [];
    if (record.hasSsh) options.push({ id: 'ssh', label: `SSH · ${record.sshUser}@${record.host}:22`, checked: true });
    if (p) options.push({ id: 'profile', label: `Только запись администрирования · ${p.name} · ${record.host} · ${String(p.profileId || p.id).slice(-6)}`, checked: true });
    if (!options.length) options.push({ id: 'record', label: `${record.displayName} · ${record.host}`, checked: true });
    openModal(state, { type: 'confirm', purpose: 'remove-admin', title: 'Удалить из администрирования', cardId: record.id,
      message: `Удалить с этого устройства`, note: 'VPN-профили и маршруты сохранятся. Служба на VPS и доступ других устройств не изменятся.',
      options, confirmLabel: 'Удалить', cancelLabel: 'Отмена', error: '' });
  }
  function startAdminDraft(state) {
    state.serversAdmin.draft = adminRecord('draft-vps', '', '', { sshUser: 'root' });
    state.serversAdmin.draft.draft = true;
    state.serversAdmin.draft.sessions = [];
    state.serversAdmin.draft.service = { running: true, version: '1.4.4', paused: false };
    state.serversAdmin.selectedId = null;
    state.serversTab = 'admin';
    state.section = 'servers';
    state.adminView = 'card';
    closeMenu(state);
  }
  function openSection(state, record, section) {
    if (!record || !SECTIONS.includes(section)) return false;
    if (record.draft) return false;
    attachModernAccess(state, record);
    enableModernAccess(state);
    state.serversAdmin.selectedId = record.id;
    syncServerContext(state);
    state.section = 'invitations';
    state.serversTab = 'admin';
    state.adminView = 'section';
    state.adminSection = section;
    state.serversAdmin.rowMenu = null;
    if (section === 'diagnostics') {
      if (!record.diagnostics.statusText) record.diagnostics.statusText = serviceLine(record);
    }
    if (section === 'settings') {
      record.settings.draft = settingsSnapshot(record);
    }
    return true;
  }
  function setAdminSection(state, tab) {
    if (!SECTIONS.includes(tab)) return false;
    if (tab !== state.adminSection && M.win1412adminaccess && M.win1412adminaccess.blockLeave(state, { kind: 'tab', tab })) return false;
    if (state.adminView === 'section' && state.adminSection === 'settings') {
      const record = currentSectionRecord(state);
      if (record && settingsDirty(record)) {
        openModal(state, { type: 'confirm', purpose: 'leave-settings', title: `Настройки службы — ${record.displayName}`, message: 'Закрыть без сохранения настроек?', confirmLabel: 'Закрыть', cancelLabel: 'Отмена', nextTab: tab, options: [] });
        return false;
      }
    }
    if (state.adminView !== 'section') return false;
    if (tab !== state.adminSection) enableModernAccess(state);
    state.adminSection = tab;
    const record = currentSectionRecord(state);
    if (record && M.win1412adminaccess) M.win1412adminaccess.onSection(record, tab);
    if (record && M.win1412admindiagnostics) M.win1412admindiagnostics.onSection(record, tab);
    if (record && tab === 'settings') record.settings.draft = settingsSnapshot(record);
    if (record && tab === 'diagnostics' && !record.diagnostics.statusText) record.diagnostics.statusText = serviceLine(record);
    return true;
  }
  function adminBack(state) {
    if (state.serversAdmin.vpnPage) {
      state.serversAdmin.vpnPage = null;
      state.serversAdmin.notice = null;
      return true;
    }
    if (state.adminView === 'section') {
      if (M.win1412adminaccess && M.win1412adminaccess.blockLeave(state, { kind: 'back' })) return false;
      const record = currentSectionRecord(state);
      enableModernAccess(state);
      if (record && state.adminSection === 'diagnostics' && M.win1412admindiagnostics) M.win1412admindiagnostics.cancelUdp(record);
      if (state.adminSection === 'settings' && record && settingsDirty(record)) {
        openModal(state, { type: 'confirm', purpose: 'leave-settings', title: `Настройки службы — ${record.displayName}`, message: 'Закрыть без сохранения настроек?', confirmLabel: 'Закрыть', cancelLabel: 'Отмена', nextAction: 'back', options: [] });
        return false;
      }
      state.invitations.editor = null;
      state.section = 'servers';
      state.serversTab = 'admin';
      state.adminView = 'card';
      state.adminSection = 'clients';
      closeMenu(state);
      return true;
    }
    if (state.adminView === 'card') {
      if (M.win1412admindirect) M.win1412admindirect.releaseOnCardChange(state, null);
      state.serversAdmin.draft = null;
      state.adminView = 'list';
      state.adminSection = 'clients';
      closeMenu(state);
      return true;
    }
    return false;
  }
  function afterServersTab(state) {
    state.serversAdmin.draft = null;
    state.serversAdmin.rowMenu = null;
    if (state.serversTab === 'admin') {
      if (!selectedRecord(state)) state.adminView = 'list';
      if (state.adminView === 'card') syncServerContext(state);
    } else {
      state.adminSection = 'clients';
    }
  }
  function setProfileField(state, p, field, value) {
    if (p[field] === value) return false;
    p[field] = value;
    markEdited(state);
    return true;
  }
  function importProfile(state, parsed) {
    for (const p of state.tunnel.profiles) {
      if (p.profileId === parsed.profileId) return p;
    }
    const id = 'profile-import-' + (state.serversAdmin.nextImport++);
    const p = {
      id, profileId: parsed.profileId, name: parsed.name, serverIp: parsed.host, enabled: true,
      hiddenFromRoutes: false, requiresInvitation: false, sharedId: null, manualRuleCount: 0,
      manualMode: true, listBindings: {}, isBusy: false, isDirty: false,
      localAdminOnly: parsed.deviceBound, hasAdministrativeAccess: parsed.admin,
      controlPortsStart: parsed.firstPort, controlPortsEnd: parsed.lastPort,
      connectionStatus: 'Приглашение будет добавлено после применения изменений.'
    };
    state.tunnel.profiles.push(p);
    return p;
  }
  function applyInvitationToProfile(state, p, parsed) {
    p.profileId = parsed.profileId;
    p.serverIp = parsed.host;
    p.requiresInvitation = false;
    p.localAdminOnly = parsed.deviceBound;
    p.hasAdministrativeAccess = parsed.admin;
    p.controlPortsStart = parsed.firstPort;
    p.controlPortsEnd = parsed.lastPort;
    p.connectionStatus = 'Приглашение будет добавлено после применения изменений.';
    markEdited(state);
  }
  function addAdminRecordForParsed(state, parsed, existingProfile) {
    const p = existingProfile || importProfile(state, parsed);
    let record = recordForProfile(state, p);
    if (!record) {
      record = adminRecord('vps-import-' + (state.serversAdmin.nextImport++), parsed.name, parsed.host, {
        sshUser: '', hasSsh: false, profileInternalId: p.id, kind: 'vpn', sessions: []
      });
      record.hasSsh = false;
      state.serversAdmin.records.push(record);
    } else {
      record.displayName = parsed.name || record.displayName;
      record.host = parsed.host;
    }
    state.serversAdmin.selectedId = record.id;
    markEdited(state);
    return record;
  }
  function identityMatches(profile, parsed) {
    return !!(profile && profile.serverIp === parsed.host && profile.fingerprint && profile.clientId &&
      profile.fingerprint === parsed.fingerprint && profile.clientId === parsed.clientId);
  }
  function hasPendingSameIdentity(state, parsed) {
    const pending = state.tunnel.pendingInvitations || {};
    for (const p of state.tunnel.profiles || []) {
      const item = pending[p.profileId];
      if (item && item.fingerprint === parsed.fingerprint && item.clientId === parsed.clientId) return true;
    }
    return false;
  }
  function administrationOnly(state, p) {
    if (!p) return false;
    if (!(p.hiddenFromRoutes === true && p.enabled === false && p.requiresInvitation === false)) return false;
    if (p.id === state.tunnel.splitPrimaryServerId || p.id === state.tunnel.fullRoutingServerId) return false;
    if (p.sharedId || (state.tunnel.pendingPackageRouting && p.sharedId === state.tunnel.pendingPackageRouting.primary)) return false;
    if ((p.manualRuleCount || 0) > 0) return false;
    const rules = p.manualRules || {};
    if ((rules.apps || []).length || (rules.ips || []).length || (rules.domains || []).length) return false;
    if (p.pendingPortUpdate === true || (state.tunnel.pendingPortUpdates || []).includes(p.profileId)) return false;
    return true;
  }
  function obsoleteCandidates(state, parsed) {
    const out = [];
    for (const p of state.serversAdmin.hiddenProfiles || []) {
      if (!p || p.serverIp !== parsed.host) continue;
      if (!p.fingerprint || !p.clientId || p.fingerprint === parsed.fingerprint) continue;
      if (p.controlPortsStart !== parsed.firstPort || p.controlPortsEnd !== parsed.lastPort) continue;
      if (!p.profileId || String(p.profileId).length !== 32) continue;
      if ((state.tunnel.pendingInvitations || {})[p.profileId]) continue;
      if (p.pendingPortUpdate === true || (state.tunnel.pendingPortUpdates || []).includes(p.profileId)) continue;
      if (!p.storedCredentialId || p.serverIp !== parsed.host) continue;
      if (!administrationOnly(state, p)) continue;
      out.push(p);
    }
    return out;
  }
  function removeObsoleteProfiles(state, list) {
    if (!list || !list.length) return;
    const ids = new Set(list.map((p) => p.id)), pids = new Set(list.map((p) => p.profileId));
    const hidden = state.serversAdmin.hiddenProfiles || [];
    for (let i = hidden.length - 1; i >= 0; i--) if (pids.has(hidden[i].profileId)) hidden.splice(i, 1);
    state.serversAdmin.records = (state.serversAdmin.records || []).filter((r) => !ids.has(r.profileInternalId));
    state.tunnel.profiles = (state.tunnel.profiles || []).filter((p) => !ids.has(p.id));
  }
  function importAdministrativeInvitationProfile(state, parsed, options) {
    const opts = options || {}, replaceObsolete = opts.replaceObsolete === true;
    const hidden = state.serversAdmin.hiddenProfiles || (state.serversAdmin.hiddenProfiles = []);
    if (hasPendingSameIdentity(state, parsed)) return { ok: false, error: 'Это приглашение уже добавлено в несохранённые изменения.' };
    const existingHidden = hidden.find((p) => identityMatches(p, parsed));
    const existingVisible = (state.tunnel.profiles || []).find((p) => identityMatches(p, parsed));
    if (existingHidden) {
      const found = recordForProfile(state, existingHidden); if (found) state.serversAdmin.selectedId = found.id;
      if (found) { syncImportedHiddenCandidate(found, existingHidden, parsed); found.fingerprint = existingHidden.fingerprint; found.hasConfirmedVpn = false; }
      if (replaceObsolete) removeObsoleteProfiles(state, obsoleteCandidates(state, parsed));
      return { ok: true, existing: true, record: found, profile: existingHidden };
    }
    if (existingVisible) {
      let found = recordForProfile(state, existingVisible);
      if (!found) {
        found = adminRecord('vps-import-' + (state.serversAdmin.nextImport++), parsed.name, parsed.host, { sshUser: '', hasSsh: false, profileInternalId: existingVisible.id, kind: 'vpn', sessions: [] });
        found.hasSsh = false; state.serversAdmin.records.push(found);
      }
      found.fingerprint = existingVisible.fingerprint; found.hasConfirmedVpn = false; state.serversAdmin.selectedId = found.id;
      if (replaceObsolete) removeObsoleteProfiles(state, obsoleteCandidates(state, parsed));
      return { ok: true, existing: true, visible: true, record: found, profile: existingVisible };
    }
    if (!Number.isInteger(state.configRevision)) state.configRevision = 1;
    const expected = state.configRevision;
    if (state.configSaveConflict === true) { state.configSaveConflict = false; return { ok: false, error: 'Конфигурация изменилась во время сохранения.' }; }
    const obsolete = replaceObsolete ? obsoleteCandidates(state, parsed) : [];
    removeObsoleteProfiles(state, obsolete);
    state.configRevision = expected + 1;
    const all = [...(state.tunnel.profiles || []), ...(state.serversAdmin.hiddenProfiles || [])];
    let localProfileId = parsed.profileId;
    if (all.some((p) => p.profileId === localProfileId)) localProfileId = makeHex('admin-import/' + parsed.profileId + '/' + parsed.fingerprint + '/' + parsed.clientId);
    if (all.some((p) => p.profileId === localProfileId)) localProfileId = makeHex('admin-import/' + localProfileId + '/' + (state.serversAdmin.nextImport++));
    const p = { id: 'profile-admin-hidden-' + (state.serversAdmin.nextImport++), profileId: localProfileId, invitationProfileId: parsed.profileId, name: parsed.name, serverIp: parsed.host, enabled: false, hiddenFromRoutes: true, requiresInvitation: false, sharedId: null, manualRuleCount: 0, manualRules: { apps: [], domains: [], ips: [] }, manualMode: true, listBindings: {}, isBusy: false, isDirty: false, localAdminOnly: parsed.deviceBound, hasAdministrativeAccess: parsed.admin, controlPortsStart: parsed.firstPort, controlPortsEnd: parsed.lastPort, connectionStatus: 'Скрытый административный профиль.', fingerprint: parsed.fingerprint, clientId: parsed.clientId, storedCredentialId: 'cred-admin-' + localProfileId };
    hidden.push(p);
    const record = adminRecord('vps-import-' + (state.serversAdmin.nextImport++), parsed.name, parsed.host, { sshUser: '', hasSsh: false, profileInternalId: p.id, kind: 'vpn', sessions: [] });
    record.hasSsh = false; record.fingerprint = parsed.fingerprint; record.hasConfirmedVpn = false;
    syncImportedHiddenCandidate(record, p, parsed);
    state.serversAdmin.records.push(record); state.serversAdmin.selectedId = record.id;
    return { ok: true, existing: false, record, profile: p, obsolete: obsolete.map((x) => x.profileId) };
  }
  function syncImportedHiddenCandidate(record, profile, parsed) {
    const candidate = { id: profile.profileId, clientId: parsed.clientId, host: parsed.host, selectionLabel: profile.name + ' · администратор', hiddenFromRoutes: true, enabled: false, storedCredentialId: profile.storedCredentialId, fingerprint: parsed.fingerprint };
    const list = (record.directProfiles || []).filter((item) => item && item.id !== candidate.id);
    list.push(candidate); record.directProfiles = list;
  }
  function commitStagedProfiles(state) {
    const visible = new Set(state.tunnel.profiles.filter((profile) => !profile.hiddenFromRoutes).map((profile) => profile.id));
    const a = state.serversAdmin;
    if (a.hiddenProfiles) a.hiddenProfiles = a.hiddenProfiles.filter((profile) => !visible.has(profile.id));
  }
  function discardStagedProfiles(state) {
    const saved = savedInvitationRows(state);
    for (const record of state.serversAdmin.records) {
      const profile = saved.find((row) => row.id === record.profileInternalId);
      if (!profile) continue;
      for (const candidate of record.directProfiles || []) {
        if (candidate.id !== profile.profileId) continue;
        candidate.hiddenFromRoutes = profile.hiddenFromRoutes;
        candidate.enabled = profile.enabled;
      }
    }
  }
  function neutralVpnRemoval(state, p) {
    const t = state.tunnel, options = t.saved || {};
    if (!p.profileId || p.profileId.length !== 32 || t.pendingPackageRouting || Object.keys(t.pendingInvitations || {}).length ||
        t.pendingPortUpdates?.[p.id] || t.pendingPortUpdates?.[p.profileId]) return false;
    const saved = savedVpnRows(state), persisted = saved.find((row) => row.id === p.id);
    if (!persisted) return false;
    const projection = (row) => JSON.stringify([row.enabled, row.serverIp, row.controlPortsStart, row.controlPortsEnd,
      row.invitationProtocol, row.hiddenFromRoutes, row.requiresInvitation, row.storedCredentialId, row.manualRules]);
    if (projection(persisted) !== projection(p)) return false;
    const ids = [p.id, p.profileId];
    if ([t.splitPrimaryServerId, t.fullRoutingServerId, options.splitPrimaryServerId, options.fullRoutingServerId].some((id) => ids.includes(id))) return false;
    if (state.routes?.lists?.some((list) => ids.includes(list.targetProfileId))) return false;
    function referenced(row) {
      return row && (row.enabled || row.hiddenFromRoutes || row.requiresInvitation || row.manualRuleCount > 0 ||
        Object.values(row.manualRules || {}).some((list) => list?.length) || Object.keys(row.listBindings || {}).length > 0);
    }
    return ![p, persisted, t.appliedProfiles?.find((row) => row.id === p.id)].some(referenced) &&
      ![saved, t.profiles, t.appliedProfiles || []].some((rows) => rows.filter((row) => row.profileId === p.profileId).length > 1);
  }
  function doRemoveVpn(state, p, hasManagement, immediate) {
    if (!p) return;
    const t = state.tunnel;
    if (immediate) {
      if (hasManagement) {
        const hidden = Object.assign(structuredClone(p), { hiddenFromRoutes: true, enabled: false, localAdminOnly: true });
        (state.serversAdmin.hiddenProfiles || (state.serversAdmin.hiddenProfiles = [])).push(hidden);
        const record = recordForProfile(state, p);
        if (record && hidden.fingerprint && hidden.clientId)
          syncImportedHiddenCandidate(record, hidden, { host: hidden.serverIp, fingerprint: hidden.fingerprint, clientId: hidden.clientId });
      }
      t.profiles = t.profiles.filter((row) => row.id !== p.id);
      if (t.persistedProfiles) t.persistedProfiles = t.persistedProfiles.filter((row) => row.id !== p.id);
      if (t.appliedProfiles) t.appliedProfiles = t.appliedProfiles.filter((row) => row.id !== p.id);
      state.configRevision = (state.configRevision || 1) + 1;
      setNotice(state, 'Удалить подключение с этого устройства', 'VPN-профиль удалён. Применять изменения не требуется.', 'success');
      return;
    }
    if (hasManagement) {
      p.hiddenFromRoutes = true;
      p.enabled = false;
    } else {
      t.profiles = t.profiles.filter((x) => x.id !== p.id);
      if (t.pendingInvitations) delete t.pendingInvitations[p.id];
    }
    if (t.openedProfileKey === T.ruleKey(p)) T.setOpenedProfile(t, null);
    const first = T.homeProfiles(t)[0];
    if (t.splitPrimaryServerId === p.id) t.splitPrimaryServerId = first?.id || null;
    if (t.fullRoutingServerId === p.id) {
      t.fullRoutingServerId = first?.id || null;
      if (!first) t.routingMode = 'split';
    }
    markEdited(state);
    state.serversAdmin.rowMenu = null;
  }

  // Windows invitation import from 123449b. Access persistence and validation
  // use stand values only. The current network draft and its applied projection are separate.
  function savedVpnRows(state) {
    return state.tunnel.persistedProfiles || state.tunnel.profiles;
  }
  function savedInvitationRows(state) {
    const rows = [...savedVpnRows(state), ...(state.serversAdmin.hiddenProfiles || [])];
    return rows.filter((row, i) => rows.findIndex((item) => item.id === row.id) === i);
  }
  function vpnIdentity(row) {
    if (!row.profileId || row.requiresInvitation) return null;
    return {
      fingerprint: row.fingerprint || makeHex('legacy-fp:' + row.profileId),
      clientId: row.clientId || 'legacy-client-' + row.profileId.slice(0, 16)
    };
  }
  function sameGrant(row, parsed) {
    const identity = vpnIdentity(row);
    return !!identity && identity.fingerprint === parsed.fingerprint && identity.clientId === parsed.clientId;
  }
  function sameVpnGrant(row, parsed) {
    return sameGrant(row, parsed) && String(row.serverIp).toLowerCase() === parsed.host.toLowerCase() &&
      Number(row.controlPortsStart) === parsed.firstPort && Number(row.controlPortsEnd) === parsed.lastPort &&
      (row.invitationProtocol || 'auto') === parsed.protocol && (row.invitationAccessId || '') === parsed.accessId;
  }
  function unifiedInvitationPlan(state, parsed, source, replacementId, choice) {
    const admin = parsed.claim || parsed.deviceBound;
    const wantsVpn = !admin || source === 'MyServers';
    const rows = savedInvitationRows(state);
    const administrative = (row) => !!(row.localAdminOnly || row.hasAdministrativeAccess) &&
      !(state.serversAdmin.removedProfileIds || []).includes(row.profileId);
    const exact = rows.filter((row) => admin ? sameGrant(row, parsed) : sameVpnGrant(row, parsed));
    if (parsed.deviceBound && !parsed.claim && !exact.some((row) => row.deviceBound && (row.invitationAccessId || '') === parsed.accessId))
      throw new Error('Этот доступ не подтверждён на данном устройстве. Запросите новое одноразовое приглашение.');
    const vpn = exact.find((row) => !row.hiddenFromRoutes);
    const management = exact.find(administrative);
    const selected = replacementId == null ? null : rows.find((row) => [row.id, row.profileId, row.sharedId].includes(replacementId));
    const vacant = (row) => row.requiresInvitation || !vpnIdentity(row);
    const sameServer = (row) => vpnIdentity(row)?.fingerprint === parsed.fingerprint ||
      (!vpnIdentity(row) && String(row.serverIp).toLowerCase() === parsed.host.toLowerCase());
    const matchingReplacement = !replacementId || !!selected && sameServer(selected);
    const plan = {
      admin, addVpn: wantsVpn && !vpn, addAdministration: admin && !management, target: vpn || management || exact[0] || null,
      replace: false, replaceAdministrationId: null, choices: [], conflict: '',
      serverLabel: parsed.name + '\n' + parsed.host + ':' + parsed.firstPort + '–' + parsed.lastPort
    };
    const option = (key, caption) => ({ key, caption });
    if (!admin && selected && vacant(selected) && !plan.target) {
      if (matchingReplacement) plan.target = selected;
      else {
        plan.target = choice === 'update-profile' ? selected : null;
        plan.choices = [option('update-profile', 'Добавить доступ в «' + selected.name + '» и обновить адрес'), option('separate', 'Добавить приглашение отдельно')];
        plan.conflict = 'Адрес приглашения отличается от прежнего адреса выбранного профиля.';
      }
    } else if (admin && selected && sameServer(selected) && (vacant(selected) || administrative(selected)) &&
        (plan.target !== selected || plan.addAdministration)) {
      plan.addVpn = false;
      plan.addAdministration = plan.addAdministration || choice !== 'separate';
      plan.choices = [option('replace-admin', 'Заменить доступ администратора · ' + selected.name),
        option('separate', 'Сохранить текущий доступ и добавить приглашение отдельно')];
      plan.conflict = 'Выберите, что сделать с существующим административным доступом.';
      if (choice === 'replace-admin') {
        if (selected.hiddenFromRoutes && !plan.target) { plan.target = selected; plan.replace = true; }
        else plan.replaceAdministrationId = selected.profileId;
      }
    } else if (!matchingReplacement && (plan.addVpn || plan.addAdministration)) {
      plan.choices = [option('separate', 'Добавить приглашение отдельно')];
      plan.conflict = 'Это приглашение относится к другому VPS.';
    } else if (!plan.target && plan.addVpn) {
      const related = rows.filter((row) => !row.hiddenFromRoutes &&
        (sameServer(row) || String(row.serverIp).toLowerCase() === parsed.host.toLowerCase()));
      if (related.length === 1 && vacant(related[0]) && Number(related[0].controlPortsStart) === parsed.firstPort &&
          Number(related[0].controlPortsEnd) === parsed.lastPort) plan.target = related[0];
      else if (related.length) {
        plan.choices = [option('separate', 'Сохранить текущие данные и добавить отдельный профиль')];
        related.forEach((row, index) => {
          if ((admin || administrative(row)) && !vacant(row)) return;
          plan.choices.push(option(row.id, (vacant(row) ? 'Добавить доступ в' : 'Заменить доступ в') + ' «' + row.name + '» · ' + row.serverIp + ' · №' + (index + 1)));
        });
        plan.target = related.find((row) => row.id === choice && plan.choices.some((item) => item.key === choice)) || null;
        plan.replace = !!plan.target && !vacant(plan.target);
        plan.conflict = related.some((row) => sameGrant(row, parsed))
          ? 'Приглашение меняет адрес, порты или реквизиты сохранённого доступа. Выберите, куда его добавить.'
          : 'У этого VPS уже есть профили. Выберите, куда добавить доступ.';
      }
    }
    plan.deferred = plan.addVpn && plan.replace;
    plan.empty = !plan.addVpn && !plan.addAdministration;
    const consequence = [];
    if (plan.addVpn) consequence.push(plan.deferred
      ? 'Подготовить замену VPN-доступа. Новый доступ вступит в силу после команды «Применить изменения».'
      : 'Добавить VPN-доступ в «Мои серверы».');
    if (plan.addAdministration) consequence.push(plan.replaceAdministrationId || plan.replace
      ? 'Заменить выбранный доступ администратора. Действующий VPN сохранится.'
      : 'Добавить управление тем же VPS в «Администрирование».');
    if (parsed.claim) consequence.push('\nОдноразовый доступ привяжется к этому устройству.');
    plan.consequences = consequence.join('\n');
    plan.effects = JSON.stringify([plan.addVpn, plan.addAdministration, plan.replace, plan.replaceAdministrationId,
      plan.target?.id, plan.target?.storedCredentialId, plan.target?.name]);
    return plan;
  }
  function openUnifiedInvitation(state, options) {
    const a = state.serversAdmin;
    const outer = options.outer || null;
    let parsed;
    try { parsed = options.parsed ? { ...options.parsed } : parseInvitation(options.value); }
    catch (error) {
      if (a.modal) a.modal.error = error.message;
      else state.ui.alert = { kind: 'error', title: 'Импорт приглашения', message: error.message };
      return true;
    }
    if (parsed.kind !== 'invitation') return false;
    if (options.name) parsed.name = options.name;
    const source = options.source || 'External';
    const replacementId = options.replacementId || null;
    const choice = options.choice || '';
    let plan;
    try { plan = unifiedInvitationPlan(state, parsed, source, replacementId, choice); }
    catch (error) {
      if (a.modal) a.modal.error = error.message;
      else state.ui.alert = { kind: 'error', title: 'Импорт приглашения', message: error.message };
      return true;
    }
    if (plan.empty) {
      a.modal = outer;
      if (a.invitationRecovery?.id === options.id) a.invitationRecovery = null;
      setNotice(state, 'Импорт приглашения', 'Доступ уже добавлен.', 'info');
      return true;
    }
    openModal(state, { type: 'invitation-confirm', title: 'Импорт приглашения', parsed, source, replacementId, outer, plan,
      choice, options: [], confirmLabel: 'Импортировать', cancelLabel: 'Отмена', error: '' });
    return true;
  }
  function attachmentFields(parsed) {
    return { serverIp: parsed.host, controlPortsStart: parsed.firstPort, controlPortsEnd: parsed.lastPort,
      fingerprint: parsed.fingerprint, clientId: parsed.clientId, invitationProtocol: parsed.protocol,
      invitationAccessId: parsed.accessId, deviceBound: parsed.claim || parsed.deviceBound, requiresInvitation: false };
  }
  function saveAccessImmediately(state, modal, plan) {
    const t = state.tunnel, a = state.serversAdmin, parsed = modal.parsed;
    if (plan.deferred) {
      const tab = t.profiles.find((row) => row.id === plan.target.id);
      if (!tab) throw new Error('Профиль изменился. Откройте приглашение заново.');
      const pending = t.pendingInvitations || (t.pendingInvitations = {});
      const staged = pending[tab.id];
      if (staged && (staged.fingerprint !== parsed.fingerprint || staged.clientId !== parsed.clientId ||
          staged.serverIp !== parsed.host || staged.controlPortsStart !== parsed.firstPort || staged.controlPortsEnd !== parsed.lastPort ||
          staged.invitationAccessId !== parsed.accessId))
        throw new Error('Сначала примените или отмените подготовленную замену доступа.');
      const patch = attachmentFields(parsed);
      pending[tab.id] = { ...patch };
      if (t.pendingPortUpdates) {
        delete t.pendingPortUpdates[tab.id];
        delete t.pendingPortUpdates[tab.profileId];
      }
      Object.assign(tab, patch, { connectionStatus: 'Замена приглашения ожидает применения.' });
      markEdited(state);
      return;
    }
    const saved = savedVpnRows(state);
    const hidden = a.hiddenProfiles || (a.hiddenProfiles = []);
    const previous = plan.target;
    const id = previous?.id || 'profile-import-' + a.nextImport++;
    const usedIds = savedInvitationRows(state).map((row) => row.profileId);
    const profileId = previous?.profileId || (usedIds.includes(parsed.profileId) ? makeHex('unified-access/' + parsed.profileId + '/' + parsed.clientId + '/' + a.nextImport) : parsed.profileId);
    const retainedCredential = !!previous?.profileId && !previous.requiresInvitation && !plan.replace;
    const storedCredentialId = retainedCredential && previous.storedCredentialId || 'cred-local-' + profileId + (plan.replace ? '-' + a.nextImport++ : '');
    const fields = retainedCredential ? { requiresInvitation: false } : attachmentFields(parsed);
    const row = Object.assign(previous ? { ...previous } : { id, name: parsed.name, enabled: false, manualRuleCount: 0, manualMode: true,
      manualRules: { apps: [], domains: [], ips: [] }, listBindings: {}, isBusy: false, isDirty: false,
      hiddenFromRoutes: !plan.addVpn, connectionStatus: 'Подключение не проверено' }, fields, {
      profileId, storedCredentialId,
      localAdminOnly: !!previous?.localAdminOnly || plan.addAdministration,
      hasAdministrativeAccess: !!previous?.hasAdministrativeAccess || plan.addAdministration,
      hiddenFromRoutes: plan.addVpn ? false : previous ? previous.hiddenFromRoutes : true
    });
    function project(list, include) {
      const index = list.findIndex((item) => item.id === id);
      if (index < 0 && include) list.push(structuredClone(row));
      else if (index >= 0 && !include) list.splice(index, 1);
      else if (index >= 0) Object.assign(list[index], fields, { profileId, storedCredentialId,
        localAdminOnly: row.localAdminOnly, hasAdministrativeAccess: row.hasAdministrativeAccess, hiddenFromRoutes: row.hiddenFromRoutes });
    }
    project(saved, !row.hiddenFromRoutes);
    if (t.profiles !== saved) project(t.profiles, !row.hiddenFromRoutes);
    project(hidden, row.hiddenFromRoutes);
    if (plan.addAdministration) {
      let record = recordForProfile(state, row);
      if (!record) {
        record = adminRecord('vps-import-' + a.nextImport++, row.name, row.serverIp,
          { hasSsh: false, profileInternalId: id, kind: 'vpn', sessions: [] });
        a.records.push(record);
      }
      record.fingerprint = row.fingerprint || parsed.fingerprint;
      record.hasConfirmedVpn = false;
      if (row.hiddenFromRoutes) syncImportedHiddenCandidate(record, row, { ...parsed, fingerprint: record.fingerprint, clientId: row.clientId || parsed.clientId });
      if (plan.replaceAdministrationId) {
        const former = savedInvitationRows(state).find((item) => item.profileId === plan.replaceAdministrationId);
        if (former) {
          former.localAdminOnly = false; former.hasAdministrativeAccess = false;
          const draft = t.profiles.find((item) => item.id === former.id);
          if (draft) { draft.localAdminOnly = false; draft.hasAdministrativeAccess = false; }
          a.records = a.records.filter((item) => item === record || item.profileInternalId !== former.id);
        }
      }
      if (modal.source === 'Administration') a.selectedId = record.id;
    }
    state.configRevision = (state.configRevision || 1) + 1;
  }
  function updateUnifiedChoice(state, modal, choice) {
    modal.choice = choice;
    modal.error = '';
    try { modal.plan = unifiedInvitationPlan(state, modal.parsed, modal.source, modal.replacementId, choice); }
    catch (error) { modal.error = error.message; modal.plan = null; }
  }
  function confirmUnifiedInvitation(state, modal) {
    const a = state.serversAdmin, t = state.tunnel;
    let plan;
    try { plan = unifiedInvitationPlan(state, modal.parsed, modal.source, modal.replacementId, modal.choice); }
    catch (error) { modal.error = error.message; return; }
    if (plan.choices.length && !plan.choices.some((item) => item.key === modal.choice)) return;
    if (plan.empty) {
      a.modal = modal.outer;
      a.invitationRecovery = null;
      setNotice(state, 'Импорт приглашения', 'Доступ уже добавлен.', 'info');
      return;
    }
    if (plan.effects !== modal.plan?.effects) {
      modal.plan = plan;
      modal.error = 'Настройки изменились. Продолжите импорт, чтобы проверить действия.';
      return;
    }
    try {
      if (t.applyingConfiguration || t.serviceTransitionInProgress || t.exchangeBusy)
        throw new Error('Дождитесь завершения текущей операции.');
      const failure = a.nextUnifiedInvitationOutcome || (state.configSaveConflict ? 'conflict' : '');
      a.nextUnifiedInvitationOutcome = ''; state.configSaveConflict = false;
      a.invitationRecovery = { ...modal, plan };
      if (failure === 'unknown') {
        openModal(state, { type: 'invitation-recovery', title: 'Исход активации неизвестен',
          message: 'Исход активации приглашения неизвестен. Проверьте состояние перед повтором.',
          confirmLabel: 'Закрыть импорт', cancelLabel: 'Позже', unknown: true, outer: modal.outer });
        return;
      }
      if (failure === 'conflict') throw new Error('Настройки изменились. Продолжите импорт, чтобы проверить действия.');
      saveAccessImmediately(state, modal, plan);
      a.invitationRecovery = null; a.modal = modal.outer;
      setNotice(state, 'Импорт приглашения', plan.deferred ? 'Замена VPN ожидает применения.' : 'Доступ сохранён.', 'success');
    } catch (error) {
      if (!a.invitationRecovery) { modal.error = error.message; return; }
      openModal(state, { type: 'invitation-recovery', title: 'Незавершённый импорт',
        message: 'Импорт не завершён.\n\n' + error.message, confirmLabel: 'Повторить', cancelLabel: 'Позже', outer: modal.outer });
    }
  }
  function recoverUnifiedInvitation(state, immediate = false) {
    const recovery = state.serversAdmin.invitationRecovery;
    if (!recovery) return false;
    if (!immediate) {
      openModal(state, { type: 'invitation-recovery', title: 'Незавершённый импорт',
        message: 'Импорт «' + recovery.parsed.name + '» не завершён. Продолжить сохранение доступа?', confirmLabel: 'Продолжить',
        cancelLabel: 'Позже', outer: recovery.outer });
      return true;
    }
    const choice = recovery.choice;
    let next;
    try { next = unifiedInvitationPlan(state, recovery.parsed, recovery.source, recovery.replacementId, choice); }
    catch { return openUnifiedInvitation(state, recovery); }
    if (next.effects === recovery.plan.effects) {
      confirmUnifiedInvitation(state, recovery);
      return true;
    }
    return openUnifiedInvitation(state, recovery);
  }
  function currentAdminRecordId(state, el) { return el.dataset.cardId || state.serversAdmin.selectedId; }

  function validIpv4(text) {
    if (!/^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/.test(text)) return false;
    return text.split('.').every((part) => String(Number(part)) === part);
  }

  function handleChange(state, el) {
    if (M.win1412downloadsite?.handleChange(state, el)) return true;
    const kind = el.dataset.change;
    const a = state.serversAdmin;
    const m = a.modal;
    if (kind === '1412-sv-miga26-field') {
      const r = findRecord(state, el.dataset.id) || currentCard(state);
      if (!r || !r.miga26Card) return false;
      const field = el.dataset.field;
      const val = String(el.value == null ? '' : el.value);
      if (field === 'draftName') r.draftName = val;
      else if (field === 'draftHost') r.draftHost = val;
      else if (field === 'draftSshUser') r.draftSshUser = val;
      else if (field === 'sshPasswordDraft') { r.sshPasswordDraft = val; r.sshPasswordError = ''; }
      r.cardDirty = (r.draftName !== r.savedName) || (r.draftHost !== r.savedHost) || (r.draftSshUser !== r.savedSshUser);
      return true;
    }
    if (kind === '1412-sv-unified-choice' && m?.type === 'invitation-confirm') {
      updateUnifiedChoice(state, m, el.value);
      return true;
    }
    if (M.win1412adminaccess && kind && kind.startsWith('1412-adm-') && M.win1412adminaccess.handleChange(state, el)) return true;
    if (M.win1412admindiagnostics && kind && kind.startsWith('1412-dg-') && M.win1412admindiagnostics.handleChange(state, el)) return true;
    if (M.win1412adminowners && kind && (kind === '1412-sv-owner' || kind.startsWith('1412-sv-own-'))) return M.win1412adminowners.handleChange(state, el);
    if (kind === '1412-sv-vpn-enabled') {
      const p = findProfile(state, el.dataset.id);
      if (p) {
        const want = !!el.checked;
        if (!want && T.vpnActivationChange) {
          const warning = T.vpnActivationChange(state.tunnel, p, false);
          if (warning) state.ui.alert = { kind: 'warning', ...warning };
        } else if (!want) {
          if (p.enabled) { p.enabled = false; markEdited(state); }
        } else if (!p.enabled) {
          // CanEnableRoutes: RulePlan.Validate(candidate), then Create(candidate).EnsureUnambiguous().
          const conflict = routesEnableConflict(state, p);
          if (conflict) {
            state.ui.alert = {
              kind: 'warning', title: 'Конфликты маршрутов',
              message: `Сервер «${p.name}» остался выключенным. Откройте «Маршрутизация» и отключите конфликтующие списки.\n\n${conflict}`
            };
            return true;
          }
          if (T.vpnActivationChange) {
            const warning = T.vpnActivationChange(state.tunnel, p, true);
            if (warning) state.ui.alert = { kind: 'warning', ...warning };
          } else { p.enabled = true; markEdited(state); }
        }
      }
      return true;
    }
    if (kind === '1412-sv-input' && m) {
      const field = el.dataset.field || 'value';
      m[field] = el.value;
      if (m.error) m.error = '';
      return true;
    }
    if (kind === '1412-sv-admin-draft') {
      if (a.draft) a.draft[el.dataset.field] = el.type === 'checkbox' ? el.checked : el.value;
      return true;
    }
    if (kind === '1412-sv-confirm-option' && m && m.options) {
      const o = m.options.find((x) => x.id === el.dataset.option);
      if (o) o.checked = !!el.checked;
      return true;
    }
    if (kind === '1412-sv-removal-ack' && m) { m.removalAck = !!el.checked; return true; }
    if (kind === '1412-sv-removal-host' && m) { m.removalHost = String(el.value == null ? '' : el.value); m.error = ''; return true; }
    if (kind === '1412-sv-legacy-field') { const r = findRecord(state, state.serversAdmin && state.serversAdmin.selectedId); if (r && r.legacyDraft) r.legacyDraft[el.dataset.field] = String(el.value == null ? '' : el.value); return true; }
    if (kind === '1412-sv-setting') {
      const r = currentSectionRecord(state);
      if (r && r.settings.draft) r.settings.draft[el.dataset.field] = el.value;
      return true;
    }
    if (kind === '1412-sv-diag-input') {
      const r = currentSectionRecord(state);
      if (r) r.diagnostics[el.dataset.field] = el.value;
      return true;
    }
    if (kind === '1412-sv-port-input') {
      const r = currentSectionRecord(state);
      if (r) r.ports[el.dataset.field] = el.value;
      return true;
    }
    if (kind === '1412-sv-owner') {
      const r = currentSectionRecord(state);
      if (r && r.ownerUsers && r.ownerUsers.includes(el.value)) { r.sshUser = el.value; r.sshConnected = false; r.situationOverride = ''; }
      return true;
    }
    if (kind === '1412-sv-import-option' && m && m.type === 'import-preview') {
      m[el.dataset.field] = Number(el.value); invalidateImportPreview(m); return true;
    }
    if (kind === '1412-sv-import-target' && m && m.type === 'import-preview') {
      m.target = el.value === '' ? null : Number(el.value); invalidateImportPreview(m); return true;
    }
    return false;
  }

  function submitInput(state, m) {
    if (m.purpose === 'rename-vpn') {
      const p = findProfile(state, m.targetId);
      const v = String(m.value || '').trim();
      if (!v || v.length > 80) { m.error = 'Введите имя от 1 до 80 символов.'; return; }
      const saved = p && savedVpnRows(state).find((row) => row.id === p.id && (row.profileId || row.sharedId));
      if (!saved) { m.error = 'Сначала сохраните подключение. Имя ещё не записано на диск.'; return; }
      if (state.tunnel.applyingConfiguration || state.tunnel.serviceTransitionInProgress) { m.error = 'Дождитесь завершения текущей операции и повторите.'; return; }
      if (state.configSaveConflict || saved.name !== p.name && saved.name !== v) {
        state.configSaveConflict = false;
        m.error = 'Имя профиля изменили в другом окне. Введённый текст сохранён — нажмите «Повторить».';
        return;
      }
      if (v !== p.name) {
        saved.name = v; p.name = v;
        const applied = state.tunnel.appliedProfiles?.find((row) => row.id === p.id);
        if (applied) applied.name = v;
        state.configRevision = (state.configRevision || 1) + 1;
      }
      setNotice(state, 'Имя сохранено', 'Имя профиля сохранено. Применять изменения не требуется.', 'success');
      closeModal(state); return;
    }
    if (m.purpose === 'rename-admin') {
      const r = findRecord(state, m.targetId);
      if (!r) { closeModal(state); return; }
      const v = String(m.value || '').trim();
      if (!v || v === r.displayName) { closeModal(state); return; }
      if (v.length > 40) { m.error = 'Введите от 1 до 40 символов.'; return; }
      r.displayName = v;
      const p = profileForRecord(state, r);
      if (p) { p.name = v; markEdited(state); }
      closeModal(state); return;
    }
    if (m.purpose === 'ssh-credentials') {
      const r = findRecord(state, m.targetId);
      if (!r) { closeModal(state); return; }
      const user = String(m.value || '').trim();
      const host = String(m.host || '').trim();
      if (!host || !user) { m.error = 'Укажите адрес сервера и пользователя SSH.'; return; }
      const sameOwner = M.win1412adminowners ? M.win1412adminowners.actionOwner(r) : null;
      const duplicate = M.win1412adminowners ? M.win1412adminowners.duplicateOwner(state, r, { host, user }, sameOwner && sameOwner.id) : state.serversAdmin.records.some((x) => x.id !== r.id && x.host === host && x.hasSsh && x.sshUser === user);
      if (duplicate) {
        m.error = 'Сервер с таким адресом и пользователем SSH уже есть в списке.'; return;
      }
      if (M.win1412adminowners) {
        if (sameOwner) { sameOwner.host = host; sameOwner.user = user; sameOwner.connected = false; sameOwner.confirmed = false; sameOwner.bindingFingerprint = ''; }
        M.win1412adminowners.syncCard(r);
      } else { r.sshUser = user; r.host = host; }
      closeModal(state); return;
    }
    closeModal(state);
  }

  function submitInvitation(state, m) {
    let parsed;
    try { parsed = parseInvitation(m.value); }
    catch (e) {
      if (e.code === 'size' || e.code === 'chars') m.error = e.message;
      else m.error = m.newServer ? (m.source === 'qr' ? 'QR-код не содержит VPN-приглашение MIGA.' : 'Выберите файл с одним приглашением MIGA.') : e.message;
      return;
    }
    if (parsed.kind === 'invitation') {
      const record = m.replaceAdmin ? findRecord(state, m.targetCardId) : null;
      const replacement = record ? profileForRecord(state, record) : findProfile(state, m.targetProfileId);
      try {
        openUnifiedInvitation(state, { parsed, source: m.replaceAdmin || replacement ? 'Replacement' : m.administrative ? 'Administration' : 'MyServers',
          replacementId: replacement?.profileId || replacement?.sharedId || replacement?.id || null });
      } catch (error) { m.error = error.message; }
      return;
    }
    if (m.administrative) {
      if (!parsed.admin) { m.error = 'Сервер не подтвердил права администратора. Для обычного VPN используйте «Мои серверы».'; return; }
      openModal(state, {
        type: 'confirm', purpose: 'admin-import', title: 'Импорт приглашения',
        message: `Добавить «${parsed.name}» (${parsed.host}) в администрирование? VPN и маршруты не изменятся.` + (parsed.claim ? ' Одноразовый доступ администратора привяжется к этому устройству.' : ''),
        confirmLabel: 'Добавить', cancelLabel: 'Отмена', options: [], parsed, error: ''
      });
      return;
    }
    if (m.replaceAdmin) {
      if (!parsed.admin) { m.error = 'Сервер не подтвердил права администратора. Для обычного VPN используйте «Мои серверы».'; return; }
      const r = findRecord(state, m.targetCardId);
      const p = r ? profileForRecord(state, r) : null;
      if (!p) { m.error = 'Профиль для замены приглашения не найден.'; return; }
      applyInvitationToProfile(state, p, parsed);
      r.displayName = parsed.name;
      m.done = true; m.error = '';
      m.notice = { title: 'Приглашение', text: 'Приглашение администратора заменено. VPN и маршруты сохранятся.', kind: 'success' };
      return;
    }
    let p;
    if (m.newServer) {
      openImportPreview(state, parsed);
      return;
    }
    p = findProfile(state, m.targetProfileId);
    if (!p) { m.error = 'Профиль-получатель больше не существует.'; return; }
    applyInvitationToProfile(state, p, parsed);
    m.done = true; m.error = '';
    m.notice = { title: 'Приглашение', text: 'Приглашение сохранено, правила сохранены. Результат подключения показан в главном окне.', kind: 'success' };
  }

  function submitAddServer(state, m) {
    if (m.step !== 'text') return;
    let parsed;
    try { parsed = parseInvitation(m.value); }
    catch (e) {
      m.error = e.message || INVALID_INVITATION;
      m.notice = { title: 'Приглашение', text: m.error, kind: 'error' };
      return;
    }
    if (parsed.kind === 'invitation') {
      try { openUnifiedInvitation(state, { parsed, source: m.administrative ? 'Administration' : 'MyServers' }); }
      catch (error) { m.error = error.message; }
      return;
    }
    if (m.administrative) {
      if (!parsed.admin) {
        m.error = 'Сервер не подтвердил права администратора. Для обычного VPN используйте «Мои серверы».';
        m.notice = null;
        return;
      }
      openModal(state, {
        type: 'confirm', purpose: 'admin-import', title: 'Импорт приглашения',
        message: `Добавить «${parsed.name}» (${parsed.host}) в администрирование? VPN и маршруты не изменятся.` + (parsed.claim ? ' Одноразовый доступ администратора привяжется к этому устройству.' : ''),
        confirmLabel: 'Добавить', cancelLabel: 'Отмена', options: [], parsed, error: ''
      });
      return;
    }
    openImportPreview(state, parsed);
  }

  function submitConfirm(state, m) {
    const a = state.serversAdmin;
    if (m.purpose === 'vpn-operation') {
      const r = findRecord(state, m.cardId);
      closeModal(state);
      if (!r || a.vpnPage !== r.id || r.busy || r.maintenance?.pending) return;
      r.situationOverride = '';
      if (m.op === 'restart') {
        handleAction(state,'1412-sv-admin-action',{dataset:{id:r.id,act:'restart-server'}});
      } else if (m.op === 'service' && M.win1412adminmaintenance?.hasConfirmedSsh(r)) {
        r.service.running = m.next;
        r.service.paused = false;
        setNotice(state,'Управление VPN',m.next ? 'Служба запущена.' : 'Служба остановлена.','success');
      } else if (m.op === 'pause' && !r.statusUnavailable && r.service.running) {
        r.service.paused = m.next;
        setNotice(state,'Управление VPN',m.next ? 'VPN остановлен.' : 'VPN возобновлён.','success');
      }
      return;
    }
    if (m.purpose === 'remove-vpn' || m.purpose === 'remove-vpn-affected') {
      const p = findProfile(state, m.profileId);
      if (!p) { closeModal(state); return; }
      if (m.immediate && !neutralVpnRemoval(state, p)) {
        openModal(state, { ...m, purpose: 'remove-vpn-affected', immediate: false, title: 'Удаление влияет на VPN',
          message: 'Профиль теперь используется VPN или маршрутами. Добавить его удаление в отложенные изменения?' });
        return;
      }
      if (m.immediate && state.configSaveConflict) {
        state.configSaveConflict = false;
        m.error = 'Не удалось подтвердить удаление: настройки изменяются параллельно. Профиль не удалён — повторите действие.';
        return;
      }
      doRemoveVpn(state, p, m.hasManagement, m.immediate);
      closeModal(state); return;
    }
    if (m.purpose === 'remove-admin') {
      const r = findRecord(state, m.cardId);
      const chosen = (m.options || []).filter((o) => o.checked).map((o) => o.id);
      if (!r || !chosen.length) return;
      if ((state.access37?.backupId===r.id || r.invitationOnly37) && chosen.includes('ssh') && r.profileInternalId && !chosen.includes('profile')) {
        Object.assign(r,{hasSsh:false,sshConnected:false,sshOwners:[],sshUser:'',kind:'invitation',invitationOnly37:true});
        state.access37.sshRoute='';
      } else if (chosen.includes('ssh') || chosen.includes('record') || !r.hasSsh) {
        a.records = a.records.filter((x) => x.id !== r.id);
        if (a.selectedId === r.id) a.selectedId = a.records[0] ? a.records[0].id : null;
        if (state.adminView === 'card' && !selectedRecord(state)) state.adminView = 'list';
      } else {
        if(r.invitationOnly37) {
          r.invitationOnly37=false; r.fixedEntry37=false; r.hasConfirmedVpn=false; r.channelLabelOverride='SSH владельца';
        }
        r.profileInternalId = null;
        r.kind = 'ssh';
      }
      closeModal(state);
      syncServerContext(state);
      return;
    }
    if (m.purpose === 'refresh-settings') {
      const r = currentSectionRecord(state);
      if (r) r.settings.draft = settingsSnapshot(r);
      closeModal(state); return;
    }
    if (m.purpose === 'leave-settings') {
      closeModal(state);
      if (m.nextAction === 'back') {
        const r = currentSectionRecord(state);
        if (r) r.settings.draft = settingsSnapshot(r);
        adminBack(state);
      }
      else if (m.nextTab) {
        state.adminSection = m.nextTab;
        const r = currentSectionRecord(state);
        if (r && m.nextTab === 'settings') r.settings.draft = settingsSnapshot(r);
      }
      return;
    }
    if (m.purpose === 'ports-update') {
      const r = findRecord(state, m.cardId);
      if (r) {
        const first = Number(r.ports.first), last = Number(r.ports.last);
        r.ports.start = first; r.ports.end = last; r.ports.packageAvailable = true;
        r.ports.revision = (r.ports.revision || 0) + 1;
        const p = profileForRecord(state, r);
        if (p) { p.controlPortsStart = first; p.controlPortsEnd = last; markEdited(state); }
        setNotice(state, 'Управляющие порты', 'Новый диапазон подтверждён. Подписанный пакет готов.', 'success');
      }
      closeModal(state); return;
    }
    if (m.purpose === 'sync-time') {
      const r = currentSectionRecord(state);
      if (r) r.diagnostics.timeText = 'Запрос принят. Нажмите «Проверить время», чтобы узнать результат.';
      closeModal(state); return;
    }
    if (m.purpose === 'session-disconnect') {
      const r = currentSectionRecord(state);
      if (r) r.sessions = r.sessions.filter((x) => x.id !== m.sessionId);
      closeModal(state); return;
    }
    if (m.purpose === 'admin-import') {
      const parsed = m.parsed; closeModal(state);
      if (!parsed) return;
      const result = importAdministrativeInvitationProfile(state, parsed);
      if (!result.ok) { setNotice(state, 'Импорт приглашения', result.error || 'Не удалось сохранить приглашение на этом устройстве.', 'error'); return; }
      setNotice(state, 'Импорт приглашения', 'Приглашение сохранено в администрировании.', 'success');
      return;
    }
    if (m.purpose === 'admin-maintenance') {
      const r = findRecord(state, m.cardId);
      closeModal(state);
      if (r && M.win1412adminmaintenance) M.win1412adminmaintenance.begin(state, r, m.reinstall ? 'reinstall' : 'update');
      return;
    }
    if (m.purpose === 'admin-vpn-update') {
      const r = findRecord(state, m.cardId);
      closeModal(state);
      if (r && M.win1412adminmaintenance) M.win1412adminmaintenance.begin(state, r, m.reinstall ? 'reinstall' : 'update');
      return;
    }
    if (m.purpose === 'admin-remove-miga') {
      const r = findRecord(state, m.cardId);
      if (r && M.win1412adminremoval) {
        const flow = m.removalFlow, token = m.removalToken;
        closeModal(state);
        if (!M.win1412adminremoval.windowConfirmed(state, r, flow, token)) return;
        const yes = flow === 'invitation'
          ? { title: 'Подтверждение удаления', message: `Полностью удалить MIGA на ${r.host}? Для повторной установки понадобится SSH владельца.` }
          : { title: 'Удаление службы', message: `Полностью удалить MIGA на ${r.host}? Восстановление потребует SSH.` };
        openModal(state, { type: 'confirm', purpose: 'admin-remove-miga-yesno', title: yes.title, message: yes.message, confirmLabel: 'Удалить', cancelLabel: 'Отмена', cardId: r.id, options: [], error: '', removalFlow: flow, removalToken: token, removalStage: 'yesno' });
        return;
      }
      if (r) {
        r.removed = true; r.showDashboard = false; r.showInstallation = false; r.siteAvailable = false; r.updateAvailable = false;
        r.channelLabelOverride = 'MIGA удалена с VPS'; r.situationOverride = '';
        setNotice(state, 'Удаление MIGA', 'MIGA полностью удалена с VPS. Сохранённые доступы и правила не удалялись.', 'success');
      }
      closeModal(state); return;
    }
    if (m.purpose === 'admin-remove-miga-yesno') {
      const r = findRecord(state, m.cardId);
      const flow = m.removalFlow, token = m.removalToken;
      closeModal(state);
      if (r && M.win1412adminremoval) M.win1412adminremoval.confirmBegin(state, r, flow, token);
      return;
    }
    if (m.purpose === 'recover-confirm') {
      const r = findRecord(state, m.cardId); closeModal(state);
      if (r && M.win1412admindirect) { r.recoveryConfirmed = true; M.win1412admindirect.completeRecover(state, r); }
      return;
    }
    if (m.purpose === 'service-update') {
      const r = findRecord(state, m.cardId); closeModal(state);
      if (r && M.win1412admindirect) M.win1412admindirect.updateService(state, r);
      return;
    }
    if (m.purpose === 'pending-recover') {
      const r = findRecord(state, m.cardId); closeModal(state);
      if (r && M.win1412adminoperations) M.win1412adminoperations.checkOutcome(state, r, { recover: true, openInvitation: (issued, rec) => openIssuedInvitation(state, rec, issued) });
      return;
    }
    if (m.purpose === 'site-transfer') {
      const r = findRecord(state, m.cardId);
      if (r && M.win1412adminconditions && M.win1412adminconditions.canTransferSite(r)) {
        r.site.transferred = true; r.site.operation = 'Сайт передан по приглашению MIGA.';
        setNotice(state, 'Сайт загрузок', 'Передача сайта запущена по приглашению MIGA.', 'success');
      }
      closeModal(state); return;
    }
    if (m.purpose === 'legacy-ssh-settings') {
      const r = findRecord(state, m.cardId);
      if (r) {
        const d = r.legacyDraft || {}, dns = String(d.dnsServer || '').trim(), max = Number(d.maxSessions);
        if (!dns) { m.error = 'Укажите DNS-сервер.'; return; }
        if (!Number.isInteger(max) || max < 1 || max > 1024) { m.error = 'Введите число сеансов от 1 до 1024.'; return; }
        r.settings.logLevel = d.logLevel || r.settings.logLevel; r.settings.dnsServer = dns; r.settings.maxSessions = max; r.legacyDraft = null;
        setNotice(state, 'Настройки службы', 'Настройки службы применены.', 'success');
      }
      closeModal(state); return;
    }
    if (m.purpose === 'add-draft') { closeModal(state); return; }
    closeModal(state);
  }

  function openIssuedInvitation(state, record, issued) {
    if (!record || !issued || !issued.id || !issued.value) return false;
    openModal(state, { type: 'issued-invitation', title: 'Поделиться приглашением MIGA', cardId: record.id, issued, cancelLabel: 'Закрыть', error: '' });
    return !!(state.serversAdmin.modal && state.serversAdmin.modal.type === 'issued-invitation');
  }
  function handleIssuedInvitationOp(state, el) {
    const m = state.serversAdmin && state.serversAdmin.modal;
    if (!m || m.type !== 'issued-invitation' || !m.issued) return true;
    const value = String(m.issued.value || '').trim();
    if (!value) { setNotice(state, 'Приглашение', 'Не удалось выполнить действие. Проверьте значение приглашения.', 'warning'); return true; }
    const op = el && el.dataset ? el.dataset.op : '';
    if (op === 'copy') { state.serversAdmin.clipboard = value; state.serversAdmin.invitationCopy = { id: m.issued.id, value }; setNotice(state, 'Приглашение', 'Приглашение скопировано.', 'success'); }
    else if (op === 'save') {
      if (!Array.isArray(state.serversAdmin.virtualInvitationFiles)) state.serversAdmin.virtualInvitationFiles = [];
      state.serversAdmin.virtualInvitationFiles.push({ name: 'invitation.miga', value, id: m.issued.id });
      setNotice(state, 'Приглашение', 'Приглашение сохранено. Получатель может загрузить файл или отсканировать QR.', 'success');
    } else if (op === 'add') {
      try {
        if (openUnifiedInvitation(state, { value, source: 'Exchange', outer: m })) return true;
      } catch (error) {
        m.error = error.message;
        return true;
      }
      let preview;
      try { preview = buildIssuedPackagePreview(state, value); }
      catch (e) { m.error = e.message || 'Не удалось выполнить действие. Проверьте файл, локальную службу и права доступа.'; setNotice(state, 'Импорт .miga', m.error, 'error'); return true; }
      state.serversAdmin.issuedPackageImport = Object.assign({ outer: m, value, issuedId: m.issued.id }, preview);
      openModal(state, { type: 'package-import-preview', purpose: 'issued-package-import', title: 'Импорт .miga', sourceLabel: preview.pkg.servers[0] ? preview.pkg.servers[0].name + ' · ' + preview.pkg.servers[0].host : '', previewGroups: preview.groups, previewChanges: preview.previewChanges, confirmLabel: 'Импортировать', cancelLabel: 'Отмена', options: [], error: '' });
    }
    return true;
  }
  function buildIssuedPackagePreview(state, value) {
    const X = M.win1412exchange;
    if (!X) throw new Error('Импорт .miga недоступен.');
    const pkg = X.decodePackage(value);
    const draft = X.draftOf(state);
    const selected = X.selectionForPackage(pkg);
    const selectedPackage = X.selectImport(pkg, selected);
    const matching = X.matchPackage(draft, selectedPackage);
    const targets = (matching.rows || []).map((row) => row.target == null ? -1 : row.target);
    const applyPendingRouting = !!(selectedPackage.routing || (pkg.routing == null && selectedPackage.servers.some((row) => row.invitation != null)));
    const plan = X.planImport(draft, selectedPackage, targets, matching, { applyRouting: true, applyPendingRouting });
    const changes = plan.changes.slice(), unchanged = plan.unchanged.slice(), skipped = plan.skipped.slice();
    const groups = [
      { key: 'changes', title: 'Будет импортировано', entries: changes },
      { key: 'unchanged', title: 'Без изменений', entries: unchanged },
      { key: 'skipped', title: 'Будет пропущено', entries: skipped }
    ].filter((group) => group.entries.length > 0);
    return { pkg, draftFingerprint: X.fingerprintDraft(draft), plan, groups, previewChanges: changes.length, selected, selectedPackage, matching, targets };
  }
  function submitIssuedPackageImport(state, m) {
    const ctx = state.serversAdmin.issuedPackageImport, X = M.win1412exchange;
    if (!ctx || !X) { closeModal(state); return false; }
    const outer = ctx.outer;
    if (X.fingerprintDraft(X.draftOf(state)) !== ctx.draftFingerprint) {
      m.error = 'Настройки были изменены. Откройте приглашение снова и подтвердите новый предпросмотр.';
      return false;
    }
    if (!(ctx.previewChanges > 0)) return false;
    const changed = X.applyDraft(state, ctx.plan.afterDraft);
    state.tunnel.pendingInvitations = state.tunnel.pendingInvitations || {};
    for (const row of (ctx.selectedPackage && ctx.selectedPackage.servers) || []) {
      if (!row || !row.invitation) continue;
      let inv; try { inv = parseInvitation(row.invitation); } catch (e) { continue; }
      const p = (state.tunnel.profiles || []).find((x) => x.profileId === inv.profileId);
      if (p) { p.fingerprint = inv.fingerprint; p.clientId = inv.clientId; state.tunnel.pendingInvitations[p.profileId] = { fingerprint: inv.fingerprint, clientId: inv.clientId }; }
    }
    if (state.exchange) state.exchange.revision = (state.exchange.revision || 0) + 1;
    state.serversAdmin.issuedPackageImport = null;
    state.serversAdmin.modal = outer;
    setNotice(state, 'Импорт .miga', changed ? 'Настройки импортированы. Чтобы записать их, нажмите «Применить изменения».' : 'Конфигурация уже совпадает с файлом.', 'success');
    return changed;
  }
  function handleAction(state, action, el) {
    if (M.win1412downloadsite?.handleAction(state, action, el)) return true;
    const a = state.serversAdmin;
    const m = a.modal;
    const id = el.dataset.id;
    if (M.win1412adminaccess && action && action.startsWith('1412-adm-') && M.win1412adminaccess.handleAction(state, action, el)) return true;
    if (M.win1412admindiagnostics && action && action.startsWith('1412-dg-') && M.win1412admindiagnostics.handleAction(state, action, el)) return true;
    if (M.win1412adminmaintenance && action && action.startsWith('1412-sv-mnt-') && M.win1412adminmaintenance.handleAction(state, action, el)) return true;
    if (M.win1412adminowners && action && action.startsWith('1412-sv-own-') && M.win1412adminowners.handleAction(state, action, el)) return true;
    if (action === '1412-sv-issued-op') return handleIssuedInvitationOp(state, el);
    if (!action || !action.startsWith('1412-sv-')) return false;
    switch (action) {
      case '1412-sv-modal-cancel':
        if (m && (m.type === 'invitation-confirm' || m.type === 'invitation-recovery')) { a.modal = m.outer || null; return true; }
        if (m && m.purpose === 'issued-package-import' && a.issuedPackageImport && a.issuedPackageImport.outer) { a.modal = a.issuedPackageImport.outer; a.issuedPackageImport = null; return true; }
        if (m && (m.purpose === 'admin-remove-miga' || m.purpose === 'admin-remove-miga-yesno') && M.win1412adminremoval) { const r = findRecord(state, m.cardId); if (r) M.win1412adminremoval.cancelPreview(r); }
        closeModal(state); return true;
      case '1412-sv-modal-submit':
        if (!m) return true;
        if (m.type === 'invitation-confirm') { confirmUnifiedInvitation(state, m); return true; }
        if (m.type === 'invitation-recovery') {
          if (m.unknown) { a.invitationRecovery = null; a.modal = m.outer || null; }
          else {
            try { recoverUnifiedInvitation(state, true); }
            catch (error) { m.error = error.message; }
          }
          return true;
        }
        if (m.type === 'input') submitInput(state, m);
        else if (m.type === 'add-server') submitAddServer(state, m);
        else if (m.type === 'invitation-import') submitInvitation(state, m);
      else if (m.type === 'import-preview') applyImportPreview(state, m);
      else if (m.type === 'package-import-preview') submitIssuedPackageImport(state, m);
      else if (m.type === 'confirm') submitConfirm(state, m);
        else if (m.type === 'legacy-ssh-settings') submitConfirm(state, m);
        else if (m.type === 'ports-import') {
          try {
            const text = String(m.value || '').trim();
            if (!text.startsWith('MIGA-PORTS:')) throw new Error('Файл обновления портов повреждён. Выберите подписанный пакет .miga-ports.');
            const data = JSON.parse(text.slice('MIGA-PORTS:'.length));
            const r = findRecord(state, m.recordId);
            if (!r) throw new Error('Профиль-получатель больше не существует.');
            if (data.host !== r.host || data.fingerprint && data.fingerprint !== r.fingerprint)
              throw new Error('Пакет обновления портов относится к другому серверу.');
            if (data.revision != null && (!Number.isSafeInteger(data.revision) || data.revision < (r.ports.revision || 0)))
              throw new Error('Пакет обновления портов устарел.');
            if (!Number.isInteger(data.firstPort) || !Number.isInteger(data.lastPort) || data.firstPort < 1024 || data.lastPort > 65535 || data.firstPort > data.lastPort) throw new Error('Введите диапазон портов от 1024 до 65535.');
            if (data.revision != null) r.ports.revision = data.revision;
            r.ports.first = String(data.firstPort); r.ports.last = String(data.lastPort);
            r.ports.start = data.firstPort; r.ports.end = data.lastPort; r.ports.packageAvailable = true;
            const p = profileForRecord(state, r);
            if (p) { p.controlPortsStart = data.firstPort; p.controlPortsEnd = data.lastPort; markEdited(state); }
            closeModal(state);
            setNotice(state, 'Управляющие порты', 'Диапазон из подписанного пакета применён к профилю.', 'success');
          } catch (e) { m.error = e.message; }
        }
        return true;
      case '1412-sv-input': return true;
      case '1412-sv-share-copy': {
        if (!m || m.type !== 'share') return true;
        const p = findProfile(state, m.profileId);
        const ok = !!p && !p.localAdminOnly && p.enabled && !p.requiresInvitation;
        if (ok) {
          state.serversAdmin.clipboard = m.payload || '';
          m.notice = { title: 'Приглашение', text: 'VPN-приглашение скопировано.', kind: 'success' };
        }
        return true;
      }
      case '1412-sv-share-qr': {
        if (m && m.type === 'share') {
          const p = findProfile(state, m.profileId);
          if (p && !p.localAdminOnly && p.enabled && !p.requiresInvitation) m.showQr = true;
        }
        return true;
      }
      case '1412-sv-share-save': {
        if (m && m.type === 'share') {
          const p = findProfile(state, m.profileId);
          if (p && !p.localAdminOnly && p.enabled && !p.requiresInvitation) {
            const name = m.fileName || 'miga-invitation.miga';
            const list = state.serversAdmin.files;
            const old = list.findIndex((f) => f.name === name);
            if (old >= 0) list.splice(old, 1);
            list.unshift({ id: 'vfile-' + (state.serversAdmin.files.length + 1), name, content: m.payload || '', kind: 'invitation' });
            closeModal(state); setNotice(state, 'Экспорт .miga', 'Приглашение сохранено.', 'success');
          }
        }
        return true;
      }
      case '1412-sv-paste-buffer': {
        if (m && (m.type === 'invitation-import' || (m.type === 'add-server' && m.step === 'text')) && state.serversAdmin.clipboard) {
          m.value = state.serversAdmin.clipboard; m.error = ''; m.notice = null;
        }
        return true;
      }
      case '1412-sv-select-virtual-file': {
        if (m && m.type === 'invitation-import') {
          const f = state.serversAdmin.files.find((x) => x.id === el.dataset.fileId);
          if (f) { m.value = f.content; m.fileName = f.name; m.error = ''; m.notice = null; m.done = false; }
        }
        return true;
      }
      case '1412-sv-import-review': {
        if (m && m.type === 'import-preview') reviewImportPreview(state, m);
        return true;
      }
      case '1412-sv-invite-source': {
        if (!m || m.type !== 'invitation-source') return true;
        const p = findProfile(state, m.profileId);
        openModal(state, makeInvitationImport(state, { method: el.dataset.kind, profileId: m.profileId, title: el.dataset.kind === 'text' ? 'Применить приглашение MIGA' : undefined }));
        return true;
      }
      case '1412-sv-add-method': {
        if (!m || m.type !== 'add-server') return true;
        const method = el.dataset.method;
        if (method === 'new' && !m.administrative) { closeModal(state); startAdminDraft(state); return true; }
        if (method === 'text') {
          m.step = 'text'; m.value = ''; m.error = ''; m.notice = null; m.confirmLabel = 'Продолжить';
          return true;
        }
        if (method === 'virtual' || method === 'file') {
          openModal(state, makeInvitationImport(state, { method: 'file', newServer: !m.administrative, administrative: m.administrative,
            title: 'Открыть файл с данными MIGA или QR-кодом' }));
          return true;
        }
        if (method === 'qr') {
          openModal(state, { type: 'qr-scan', title: 'Считать QR-код', administrative: m.administrative, error: '', notice: null, cancelLabel: 'Закрыть' });
          return true;
        }
        return true;
      }
      case '1412-sv-add-back': {
        if (!m || m.type !== 'add-server') return true;
        m.step = 'methods'; m.value = ''; m.error = ''; m.notice = null; return true;
      }
      case '1412-sv-qr-camera': {
        if (m && m.type === 'qr-scan') m.notice = { title: 'Сканирование QR-кода', text: 'Камера недоступна. Откройте изображение QR-кода.', kind: 'error' };
        return true;
      }
      case '1412-sv-qr-open': {
        if (m && m.type === 'qr-scan') {
          const admin = m.administrative;
          openModal(state, makeInvitationImport(state, { method: 'qr', newServer: !admin, administrative: admin,
            title: 'Открыть изображение QR-кода' }));
        }
        return true;
      }
      case '1412-sv-open-add-server': openAddServerDialog(state, false); return true;
      case '1412-sv-import-admin': openAddServerDialog(state, true); return true;
      case '1412-sv-admin-add': startAdminDraft(state); return true;
      case '1412-sv-admin-port-import': openPortsImport(state, null); return true;
      case '1412-sv-notice-close': a.notice = null; return true;
      case '1412-sv-vpn-menu': {
        const p = findProfile(state, id); if (!p) return true;
        a.rowMenu = a.rowMenu && a.rowMenu.kind === 'vpn' && a.rowMenu.id === id ? null : { kind: 'vpn', id };
        return true;
      }
      case '1412-sv-admin-menu': {
        const r = findRecord(state, id); if (!r) return true;
        a.rowMenu = a.rowMenu && a.rowMenu.kind === 'admin' && a.rowMenu.id === id ? null : { kind: 'admin', id };
        return true;
      }
      case '1412-sv-menu-close': closeMenu(state); return true;
      case '1412-sv-vpn-rename': {
        const p = findProfile(state, id); if (p) openRenameVpn(state, p); return true;
      }
      case '1412-sv-vpn-action': {
        const p = findProfile(state, id); if (!p) return true;
        const act = el.dataset.act;
        closeMenu(state);
        if (act === 'rename') { openRenameVpn(state, p); return true; }
        if (act === 'share') { openShare(state, p); return true; }
        if (act === 'invitation') { openInvitationSource(state, p); return true; }
        if (act === 'routes') { state.routesFocusProfileId = p.id; state.section = 'routes'; state.serversAdmin.rowMenu = null; return true; }
        if (act === 'management') {
          const r = recordForProfile(state, p);
          if (r) {
            state.section = 'servers'; state.serversTab = 'admin'; state.adminView = 'card';
            state.adminSection = 'clients'; a.selectedId = r.id; syncServerContext(state);
          } else {
            state.ui.alert = { kind: 'warning', title: 'MIGA', message: 'Карточка сервера недоступна в «Администрировании».' };
          }
          return true;
        }
        if (act === 'remove') {
          const record = recordForProfile(state, p);
          const hasManagement = !!(p.localAdminOnly || p.hasAdministrativeAccess || (record && M.win1412adminconditions?.activeChannel(record)));
          const immediate = neutralVpnRemoval(state, p);
          const message = immediate ? `Удалить VPN-профиль «${p.name}» с этого устройства?\n\nПрофиль не используется VPN, приглашение на VPS и администрирование не изменятся. Удаление сохранится сразу.`
            : `Удалить подключение «${p.name}» с этого устройства?\n\nПрофиль используется VPN или маршрутами. Удаление будет отложенным: изменения вступят в силу после «Применить изменения». Приглашение, SSH и администрирование не изменятся.`;
          openModal(state, { type: 'confirm', purpose: 'remove-vpn', title: 'Удалить подключение с этого устройства', message, confirmLabel: 'Удалить', cancelLabel: 'Отмена', profileId: p.id, options: [], immediate, hasManagement });
          return true;
        }
        return true;
      }
      case '1412-sv-admin-open': {
        const r = findRecord(state, id); if (!r) return true;
        if (M.win1412admindirect) M.win1412admindirect.releaseOnCardChange(state, r.id);
        a.selectedId = r.id; state.adminView = 'card'; state.section = 'servers'; state.serversTab = 'admin'; state.adminSection = 'clients';
        closeMenu(state); syncServerContext(state); return true;
      }
      case '1412-sv-admin-action': {
        const act = el.dataset.act;
        let r = findRecord(state, id);
        if (act === 'open-miga' && r && r.vpnAtSameHostId) r = findRecord(state, r.vpnAtSameHostId);
        if (!r) return true;
        closeMenu(state);
        if (act === 'open' || act === 'open-ssh' || act === 'open-miga') { if (M.win1412admindirect) M.win1412admindirect.releaseOnCardChange(state, r.id); a.selectedId = r.id; state.section = 'servers'; state.serversTab = 'admin'; state.adminView = 'card'; state.adminSection = 'clients'; syncServerContext(state); return true; }
        if (act === 'direct-session') { if (M.win1412admindirect) M.win1412admindirect.toggle(state, r); return true; }
        if (act === 'next-action') {
          if (!M.win1412admindirect) return true;
          if (M.win1412adminoperations && M.win1412adminoperations.hasPending(r)) { M.win1412admindirect.continueAccess(state, r); return true; }
          const na = M.win1412admindirect.nextAction(r);
          if (na && na.kind === 'recover' && r.needsRecoveryConfirmation === true && r.recoveryConfirmed !== true) {
            openModal(state, { type: 'confirm', purpose: 'recover-confirm', title: 'Восстановить управление?', message: `Подтвердить привязку владельца через SSH на «${r.displayName}»? Переустановка не требуется.`, confirmLabel: 'Да', cancelLabel: 'Отмена', cardId: r.id, options: [], error: '' });
            return true;
          }
          if (na && na.kind === 'update') {
            openModal(state, { type: 'confirm', purpose: 'service-update', title: 'Обновить службу', message: `Обновить службу до ${r.availableUpdate || '1.4.4'} на «${r.displayName}»? Ключи, настройки, клиенты и приглашения сохранятся. Сеансы VPN прервутся.`, confirmLabel: 'Обновить', cancelLabel: 'Отмена', cardId: r.id, options: [], error: '' });
            return true;
          }
          M.win1412admindirect.continueAccess(state, r); return true;
        }
        if (act === 'pending-action') {
          if (!M.win1412adminoperations) return true;
          if (M.win1412adminoperations.canRecoverIssuance(r)) {
            openModal(state, { type: 'confirm', purpose: 'pending-recover', title: 'Проверить исход', message: 'Запросить результат выдачи в исходном канале с прежним идентификатором?', confirmLabel: 'Да', cancelLabel: 'Отмена', cardId: r.id, options: [], error: '' });
            return true;
          }
          M.win1412adminoperations.checkOutcome(state, r, { openInvitation: (issued, rec) => openIssuedInvitation(state, rec, issued) });
          return true;
        }
        if (act === 'pending-next') { if (M.win1412adminoperations) M.win1412adminoperations.next(state, r); return true; }
        if (act === 'legacy-settings') {
          if (M.win1412adminconditions && M.win1412adminconditions.showLegacySshSettings(r)) {
            r.legacyDraft = { logLevel: r.settings.logLevel, dnsServer: r.settings.dnsServer, maxSessions: String(r.settings.maxSessions) };
            openModal(state, { type: 'legacy-ssh-settings', purpose: 'legacy-ssh-settings', title: 'Настройки службы', cardId: r.id, error: '', cancelLabel: 'Отмена' });
          }
          return true;
        }
        if (act === 'rename') { openRenameAdmin(state, r); return true; }
        if (act === 'remove') { openRemoveAdminModal(state, r); return true; }
        if (act === 'check-status') {
          if (r.showDashboard && !r.showInstallation) {
            r.situationOverride = '';
            if (r.statusUnavailable === 'once') r.statusUnavailable = false;
          }
          return true;
        }
        if (act === 'open-vpn') { a.vpnPage = r.id; a.notice = null; return true; }
        if (act === 'open-site') {
          if (!r.siteAvailable) return true;
          a.modal = M.win1412downloadsite.open(state, r);
          return true;
        }
        if (act === 'install-miga') {
          if (!r.showInstallation) return true;
          if (M.win1412adminmaintenance) { M.win1412adminmaintenance.begin(state, r, 'install'); return true; }
          r.showInstallation = false; r.showDashboard = true; r.channelLabelOverride = '';
          r.situationOverride = ''; r.service.running = true; r.service.version = '1.4.4';
          setNotice(state, 'Установка службы', 'MIGA установлена. Служба запущена.', 'success');
          return true;
        }
        if (act === 'update-miga' || act === 'reinstall-miga') {
          const reinstall = act === 'reinstall-miga';
          if (M.win1412adminmaintenance) {
            const mnt = r.maintenance;
            if (mnt && (mnt.status === 'running' || mnt.pending)) return true;
            if (M.win1412adminmaintenance.isVpnUpdate(r)) {
              openModal(state, {
                type: 'confirm', purpose: 'admin-vpn-update', title: 'Обновление VPN',
                message: (reinstall ? 'Переустановить' : 'Обновить') + ` VPN на ${r.displayName} из официального выпуска MIGA? Сеансы прервутся.`,
                confirmLabel: 'Продолжить', cancelLabel: 'Отмена', cardId: r.id, reinstall, options: [], error: ''
              });
              return true;
            }
            if (!r.hasSsh) return true;
            if (!M.win1412adminmaintenance.available(r, reinstall ? 'reinstall' : 'update')) return true;
          }
          openModal(state, {
            type: 'confirm', purpose: 'admin-maintenance', title: reinstall ? 'Переустановить с сохранением данных' : 'Обновить MIGA',
            message: reinstall ? 'Переустановить MIGA из комплекта приложения?' : 'Установить обновление MIGA из комплекта приложения?',
            confirmLabel: 'Продолжить', cancelLabel: 'Отмена', cardId: r.id, reinstall, options: [], error: ''
          });
          return true;
        }
        if (act === 'remove-miga') {
          let flow = '', pv = null;
          if (M.win1412adminremoval) {
            flow = M.win1412adminremoval.canRemoveViaSsh(r) ? 'ssh' : (M.win1412adminremoval.canRemoveByInvitation(r) ? 'invitation' : '');
            if (!flow) return true;
            pv = M.win1412adminremoval.preview(state, r, flow);
            if (!pv) return true;
          } else flow = M.win1412adminmaintenance && M.win1412adminmaintenance.hasConfirmedSsh(r) ? 'ssh' : 'invitation';
          openModal(state, {
            type: 'confirm', purpose: 'admin-remove-miga', title: 'Полностью удалить MIGA с VPS',
            message: `${flow === 'ssh' ? 'SSH: ' + r.host + ' · VPN: ' + r.host : 'MIGA · ' + r.host}\nПодключения оборвутся. Приглашения, состояние клиентов и ключи сервера будут удалены.`,
            confirmLabel: 'Полностью удалить MIGA', cancelLabel: 'Отмена', cardId: r.id, options: [], error: '',
            removalFlow: flow, removalStage: 'window', removeHost: r.host, removalAck: false, removalHost: '', removalToken: pv ? pv.token : ''
          });
          return true;
        }
        if (act === 'transfer-site') {
          if (M.win1412adminconditions && M.win1412adminconditions.canTransferSite(r)) {
            openModal(state, { type: 'confirm', purpose: 'site-transfer', title: 'Передать сайт загрузок', message: `Передать сайт с ${r.host} через приглашение MIGA?`, confirmLabel: 'Передать', cancelLabel: 'Отмена', cardId: r.id, options: [], error: '' });
          }
          return true;
        }
        if (act === 'restart-server') {
          if (M.win1412adminconditions && M.win1412adminconditions.canRestart(r)) {
            if (M.win1412adminoperations && M.win1412adminoperations.hasPending(r)) { setNotice(state, 'Исход операции', 'Исход предыдущей операции не подтверждён. Сначала проверьте исход.', 'warning'); return true; }
            if (M.win1412adminoperations && r.nextRestartOutcome === 'unknown') {
              const prevInst = r.service.instanceId || 'instance-direct-1';
              r.service.instanceId = prevInst;
              M.win1412adminoperations.addPending(r, { scope: 'server', operation: 'restart', initialInstance: prevInst, initiator: M.win1412adminoperations.currentInitiator(r) });
              r.service.instanceId = 'instance-direct-' + ((r.service.restarts || 0) + 2); r.service.running = true; r.service.restarts = (r.service.restarts || 0) + 1; r.nextRestartOutcome = '';
              setNotice(state, 'Исход операции', 'Исход операции не подтверждён. Проверьте исход.', 'warning');
            } else { r.service.running = true; r.service.restarts = (r.service.restarts || 0) + 1; setNotice(state, 'Служба MIGA', 'Служба MIGA перезапущена.', 'success'); }
          }
          return true;
        }
        if (act === 'start-service') {
          if (M.win1412adminconditions && M.win1412adminconditions.canStart(r)) { r.service.running = true; setNotice(state, 'Служба MIGA', 'Служба MIGA запущена.', 'success'); }
          return true;
        }
        if (act === 'removal-plan') {
          if (M.win1412adminremoval && !M.win1412adminremoval.showRemovalPlan(r)) return true;
          openModal(state, { type: 'removal-plan', cardId: r.id, title: 'План полного удаления…', notice: null, cancelLabel: 'Закрыть' });
          return true;
        }
        if ((act === 'ssh-toggle'||act === 'ssh-credentials') && r.invitationOnly37 && !r.hasSsh) {
          M.win1412adminowners.beginAdd(r);
          r.ownerEditor.user='root';
          return true;
        }
        if (act === 'ssh-toggle') { if (M.win1412adminowners) { M.win1412adminowners.ownerSession(r); return true; } if (r.hasSsh) { r.sshConnected = !r.sshConnected; r.situationOverride = ''; } return true; }
        if (act === 'ssh-credentials') { const target = M.win1412adminowners ? M.win1412adminowners.actionOwner(r) : null; openInputModal(state, 'ssh-credentials', 'Реквизиты SSH', 'Логин SSH', target ? target.user : (r.sshUser || 'root'), 'Изменить', r.id, { host: target ? target.host : r.host }); return true; }
        if (act === 'import-ports') { openPortsImport(state, r.id); return true; }
        if (act === 'replace-invite') {
          const p = profileForRecord(state, r); if (!p) return true;
          openModal(state, makeInvitationImport(state, { method: 'text', title: 'Заменить приглашение администратора', profileId: p.id, cardId: r.id, replaceAdmin: true, confirmLabel: 'Заменить', instructions: 'Вставьте административное приглашение. VPN и маршруты сохранятся.' }));
          return true;
        }
        if (act === 'share-hidden') { const p = profileForRecord(state, r); if (p) openShare(state, p); return true; }
        if (act === 'connect-device') {
          const p = profileForRecord(state, r);
          if (p && p.hiddenFromRoutes) {
            const hpList = state.serversAdmin.hiddenProfiles || [];
            const hi = hpList.findIndex((x) => x.id === p.id);
            if (hi >= 0) {
              const draft = { ...structuredClone(p), hiddenFromRoutes: false, enabled: true };
              if (!(state.tunnel.profiles || []).some((x) => x.id === p.id)) state.tunnel.profiles.push(draft);
              if (Array.isArray(r.directProfiles)) r.directProfiles.forEach((c) => { if (c && c.id === p.profileId) { c.hiddenFromRoutes = false; c.enabled = true; } });
              markEdited(state);
              setNotice(state, 'VPN-профиль', 'Чтобы изменить маршрутизацию, нажмите «Применить изменения».', 'success');
            } else { p.hiddenFromRoutes = false; markEdited(state); setNotice(state, 'VPN-профиль', 'Устройство подключено к профилю.', 'success'); }
          }
          return true;
        }
        return true;
      }
      case '1412-sv-open-section': {
        const r = currentCard(state); if (!r) return true;
        openSection(state, r, el.dataset.section); return true;
      }
      case '1412-sv-admin-save': {
        const d = a.draft; if (!d) return true;
        const host = String(d.host || '').trim(), user = String(d.sshUser || '').trim();
        if (!host || !user) { state.ui.alert = { kind: 'warning', title: 'MIGA', message: 'Укажите адрес сервера и пользователя SSH.' }; return true; }
        if (a.records.some((x) => x.host === host && x.hasSsh && x.sshUser === user)) { state.ui.alert = { kind: 'warning', title: 'MIGA', message: 'Сервер с таким адресом и пользователем SSH уже есть в списке.' }; return true; }
        d.id = 'vps-new-' + (a.nextImport++); d.displayName = String(d.displayName || '').trim() || host; d.host = host; d.sshUser = user; d.draft = false;
        // Only model the choice. Never retain the entered password in a demo record.
        d.sshOwnerSeeds = [{ host, user, connected: d.sshConnected, confirmed: d.sshConnected,
          savedPassword: d.saveSshPassword && !!d.sshPassword }];
        d.sshPassword = '';
        a.records.push(d); a.selectedId = d.id; a.draft = null; a.adminView = 'card';
        syncServerContext(state); setNotice(state, 'Администрирование', 'Сервер сохранён.', 'success'); return true;
      }
      case '1412-sv-settings-save': {
        const r = currentSectionRecord(state); if (!r) return true;
        const d = r.settings.draft;
        const count = Number(String(d.maxSessions).trim());
        if (!LOG_LEVELS.includes(d.logLevel) || !Number.isInteger(count) || count < 1 || count > 512) {
          state.ui.alert = { kind: 'error', title: 'Управление сервером', message: 'Укажите лимит сеансов от 1 до 512 и уровень журналирования.' }; return true;
        }
        const address = String(d.dnsServer || '').trim();
        if (!validIpv4(address)) { state.ui.alert = { kind: 'error', title: 'Управление сервером', message: 'Укажите IPv4-адрес DNS-сервера.' }; return true; }
        if (d.revision != null && d.revision !== r.settings.revision) {
          state.ui.alert = { kind:'error', title:'Управление сервером', message:'Данные на сервере изменились. Обновите их перед повторным редактированием.' };
          return true;
        }
        const changed = d.dnsServer !== r.settings.dnsServer || d.logLevel !== r.settings.logLevel || Number(d.maxSessions) !== r.settings.maxSessions;
        r.settings.dnsServer = address; r.settings.logLevel = d.logLevel; r.settings.maxSessions = count;
        if (changed) r.settings.revision += 1;
        r.settings.draft = settingsSnapshot(r);
        setNotice(state, 'Управление сервером', 'Настройки сохранены и применены.', 'success'); return true;
      }
      case '1412-sv-settings-refresh': {
        const r = currentSectionRecord(state); if (!r) return true;
        if (settingsDirty(r)) {
          openModal(state, { type: 'confirm', purpose: 'refresh-settings', title: `Настройки службы — ${r.displayName}`, message: 'Заменить несохранённые настройки данными сервера?', confirmLabel: 'Заменить', cancelLabel: 'Отмена', options: [] });
        } else r.settings.draft = settingsSnapshot(r);
        return true;
      }
      case '1412-sv-sessions-refresh': {
        const r = currentSectionRecord(state); if (!r) return true;
        // The simulated server's current list is authoritative; it stays as is.
        if (!r.sessions.length) setNotice(state, 'Сеансы', 'Открытых сеансов нет.', 'info');
        return true;
      }
      case '1412-sv-session-disconnect': {
        const r = currentSectionRecord(state); if (!r) return true;
        const row = r.sessions.find((x) => x.id === id); if (!row || row.self) return true;
        openModal(state, { type: 'confirm', purpose: 'session-disconnect', title: `Сеансы — ${r.displayName}`, message: 'Отключить выбранный сеанс?', confirmLabel: 'Отключить', cancelLabel: 'Отмена', sessionId: id, options: [] });
        return true;
      }
      case '1412-sv-diag': {
        const r = currentSectionRecord(state); if (!r) return true;
        const op = el.dataset.op; const d = r.diagnostics;
        if (op === 'status') d.statusText = serviceLine(r);
        else if (op === 'network') d.networkText = `Интерфейс MIGA TUN\nОшибки UDP (приём / отправка): 0 / 0\nОшибки TUN (чтение / запись): 0 / 0`;
        else if (op === 'time') {
          const sync = r.timeSyncRequested ? (d.timeSyncState === 'failed' ? 'не подтверждена' : 'подтверждена') : 'не подтверждена';
          d.timeText = `Время сервера: 2026-12-18 12:00:00Z\nСинхронизация NTP: ${sync}. `;
        } else if (op === 'sync-time') {
          openModal(state, { type: 'confirm', purpose: 'sync-time', title: 'Проверка времени', message: 'Запустить синхронизацию часов на сервере?', confirmLabel: 'Запустить', cancelLabel: 'Отмена', options: [] });
        } else if (op === 'udp-quick' || op === 'udp-windows' || op === 'udp-server') {
          let first, last;
          try {
            const low = op === 'udp-quick' ? '0' : String(d.udpLow || '').trim();
            const high = op === 'udp-quick' ? '' : String(d.udpHigh || '').trim();
            first = Number(low); last = high === '' ? first : Number(high);
            if (!Number.isInteger(first) || !Number.isInteger(last) || !((first === 0 && high === '') || (first >= 1024 && first <= last && last <= 65535))) throw new Error('range');
          } catch (_) { d.udpText = 'Укажите порт или диапазон от 1024 до 65535. Для автоматического выбора введите 0 без конца диапазона.'; return true; }
          const label = op === 'udp-quick' ? 'Быстрая проверка' : op === 'udp-server' ? 'Порт сервера' : 'Порт Windows';
          d.udpText = `${label} · Windows 51000 ↔ ${r.host}:${first === 0 ? 10000 : first} · портов проверено 1 из 1\nКлиент → сервер · 1 из 1\nСервер → клиент · 1 из 1`;
        }
        return true;
      }
      case '1412-sv-ports': {
        const r = currentSectionRecord(state); if (!r) return true;
        const op = el.dataset.op;
        if (op === 'default') { r.ports.first = '10000'; r.ports.last = '15000'; r.ports.notice = ''; return true; }
        const first = Number(String(r.ports.first).trim()), last = Number(String(r.ports.last).trim());
        const valid = Number.isInteger(first) && Number.isInteger(last) && first >= 1024 && last >= first && last <= 65535;
        if (op === 'check') {
          if (!valid) { state.ui.alert = { kind: 'error', title: 'Управляющие порты', message: 'Введите диапазон портов от 1024 до 65535.' }; return true; }
          setNotice(state, 'Управляющие порты', `Диапазон доступен. Резерв портов для сеансов: ${Math.max(1, Math.min(500, last - first + 1))}.`, 'success'); return true;
        }
        if (op === 'update') {
          if (!valid) { state.ui.alert = { kind: 'error', title: 'Управляющие порты', message: 'Введите диапазон портов от 1024 до 65535.' }; return true; }
          openModal(state, { type: 'confirm', purpose: 'ports-update', title: `Управляющие порты MIGA — ${r.host}`, message: 'Сменить управляющие порты после проверки входа через новый диапазон?', confirmLabel: 'Сменить', cancelLabel: 'Отмена', cardId: r.id, options: [] });
          return true;
        }
        if (op === 'save') {
          if (!r.ports.packageAvailable) return true;
          const name = 'miga-control-ports.miga-ports';
          const content = 'MIGA-PORTS:' + JSON.stringify({host:r.host,firstPort:r.ports.start,lastPort:r.ports.end,
            fingerprint:r.fingerprint, revision:r.ports.revision || 0});
          a.portFiles = [{name,recordId:r.id,content}, ...(a.portFiles || []).filter(f=>f.recordId !== r.id)];
          setNotice(state,'Управляющие порты','Пакет '+name+' сохранён.','success');
          return true;
        }
        if (op === 'apply') {
          const p = profileForRecord(state, r);
          if (p && r.ports.packageAvailable) { p.controlPortsStart = r.ports.start; p.controlPortsEnd = r.ports.end; markEdited(state); setNotice(state, 'Управляющие порты', 'Новый диапазон сохранён в VPN-профиле.', 'success'); }
          return true;
        }
        if (op === 'import') { openPortsImport(state, r.id); return true; }
        return true;
      }
      case '1412-sv-vpn-restart':
      case '1412-sv-vpn-service':
      case '1412-sv-vpn-pause': {
        const r = findRecord(state,a.vpnPage);
        if (!r || r.busy || r.maintenance?.pending || r.maintenance?.status === 'running') return true;
        const op = action.slice('1412-sv-vpn-'.length);
        if (op === 'service' && !M.win1412adminmaintenance?.hasConfirmedSsh(r)) return true;
        if (op === 'restart' && !M.win1412adminconditions?.canRestart(r)) return true;
        const next = op === 'service' ? !r.service.running : !r.service.paused;
        const message = op === 'restart' ? `Перезапустить MIGA на ${r.displayName}? Сеансы прервутся.` :
          op === 'service' ? (next ? 'Запустить службу?' : 'Остановить службу? Сеансы прервутся.') :
          next ? 'Остановить VPN? Сеансы прервутся. Управление останется доступно.' : 'VPN остановлен. Возобновить VPN?';
        openModal(state,{type:'confirm',purpose:'vpn-operation',op,next,cardId:r.id,title:'Управление VPN',
          message,confirmLabel:'Да',cancelLabel:'Нет',options:[]});
        return true;
      }
      case '1412-sv-route-back':
        state.section = 'servers'; state.serversTab = 'vpn'; return true;
      case '1412-sv-back-to-my-servers':
        state.serversTab = 'vpn'; state.serversAdmin.rowMenu = null; return true;
      case '1412-sv-draft-cancel':
        a.draft = null; state.adminView = 'list'; return true;
      case '1412-sv-miga26-card-save': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        const nextName = String(r.draftName || '').trim() || r.savedName;
        const nextHost = String(r.draftHost || '').trim() || r.savedHost;
        const nextUser = String(r.draftSshUser || '').trim() || r.savedSshUser;
        r.savedName = r.draftName = r.displayName = nextName;
        r.savedHost = r.draftHost = r.host = nextHost;
        r.savedSshUser = r.draftSshUser = r.sshUser = nextUser;
        r.cardDirty = false;
        r.listLabelOverride = `${nextHost} · ${r.sshConnected ? 'SSH владельца' : 'Нет подключения'}`;
        if (Array.isArray(r.sshOwners) && r.sshOwners[0]) { r.sshOwners[0].host = nextHost; r.sshOwners[0].user = nextUser; }
        syncServerContext(state);
        setNotice(state, 'Управление VPS', `Изменения сервера «${nextName}» сохранены.`, 'success');
        return true;
      }
      case '1412-sv-miga26-card-cancel': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        r.draftName = r.savedName; r.draftHost = r.savedHost; r.draftSshUser = r.savedSshUser;
        r.cardDirty = false;
        r.sshPasswordEditing = false; r.sshPasswordDraft = ''; r.sshPasswordError = '';
        setNotice(state, 'Управление VPS', `Несохранённые правки «${r.displayName}» отменены.`, 'info');
        return true;
      }
      case '1412-sv-miga26-ssh-pw-edit': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        r.sshPasswordEditing = true; r.sshPasswordDraft = ''; r.sshPasswordError = '';
        return true;
      }
      case '1412-sv-miga26-ssh-pw-save': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        if (!String(r.sshPasswordDraft || '').trim()) {
          r.sshPasswordError = 'Введите новый пароль SSH или нажмите «Отменить замену».';
          return true;
        }
        r.sshPasswordEditing = false; r.sshPasswordDraft = ''; r.sshPasswordError = '';
        setNotice(state, 'SSH владельца', `Новый пароль SSH для «${r.displayName}» сохранён.`, 'success');
        return true;
      }
      case '1412-sv-miga26-ssh-pw-cancel': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        r.sshPasswordEditing = false; r.sshPasswordDraft = ''; r.sshPasswordError = '';
        return true;
      }
      case '1412-sv-miga26-op-start': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        r.busy = true; r.activeOperationLabel = 'обновление службы MIGA';
        setNotice(state, 'Управление VPS', `На сервере «${r.displayName}» выполняется операция: обновление службы MIGA.`, 'info');
        return true;
      }
      case '1412-sv-miga26-op-finish': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card) return true;
        r.busy = false; r.activeOperationLabel = '';
        setNotice(state, 'Управление VPS', `Операция на сервере «${r.displayName}» завершена.`, 'success');
        return true;
      }
      case '1412-sv-miga26-pending-add': {
        const r = findRecord(state, id) || currentCard(state);
        if (!r || !r.miga26Card || !M.win1412adminoperations) return true;
        if (!M.win1412adminoperations.hasPending(r)) {
          M.win1412adminoperations.addPending(r, { scope: 'server', operation: 'restart', checkResult: 'confirmed', initiator: 'ssh' });
        }
        setNotice(state, 'Управление VPS', `На сервере «${r.displayName}» добавлена операция с неподтверждённым исходом.`, 'warning');
        return true;
      }
      default:
        return false;
    }
  }

  function handleKey(state, key) {
    if (key !== 'Escape') return false;
    if (state.serversAdmin?.modal?.type === 'site-manager' && M.win1412downloadsite) return handleAction(state, '1412-sv-modal-cancel', {dataset:{}});
    if (M.win1412adminaccess && M.win1412adminaccess.handleKey(state, key)) return true;
    if (M.win1412admindiagnostics && M.win1412admindiagnostics.handleKey(state, key)) return true;
    const modal = state.serversAdmin?.modal;
    if (modal?.type === 'invitation-confirm' || modal?.type === 'invitation-recovery')
      return handleAction(state, '1412-sv-modal-cancel', { dataset: {} });
    if (modal) { closeModal(state); return true; }
    if (state.section === 'servers' && state.serversAdmin?.vpnPage) return adminBack(state);
    if (state.serversAdmin && state.serversAdmin.rowMenu) { closeMenu(state); return true; }
    return false;
  }
  function closeMenusOnOutsideClick(state, target) {
    if (state.serversAdmin && state.serversAdmin.rowMenu && !(target && target.closest && target.closest('.w1412-sv-rowmenu'))) {
      closeMenu(state);
      return true;
    }
    return false;
  }
  function rulesForProfile(profile) {
    if (!profile) return [];
    if (profile.manualMode !== false) {
      const out = [];
      for (let i = 1; i <= Math.min(profile.manualRuleCount || 0, 4); i++) {
        out.push(i === 1 ? 'example.org' : i === 2 ? '198.51.100.0/24' : i === 3 ? 'docs.example.net' : '10.20.0.0/16');
      }
      return out;
    }
    return Object.keys(profile.listBindings || {}).filter((k) => profile.listBindings[k]).map((k) => 'Список · ' + k);
  }

  M.win1412servers = {
    SECTIONS, LOG_LEVELS, INVALID_INVITATION, INVITATION_SIZE_ERROR, INVITATION_TEXT_ERROR, USER_PACKAGE_MAX_BYTES, create, derived, profileRow, recordRow,
    settingsDirty, serviceLine, findProfile, findRecord, selectedRecord, currentCard,
    handleAction, handleChange, handleKey, closeMenusOnOutsideClick, adminBack, setAdminSection,
    afterServersTab, openSection, syncServerContext, rulesForProfile, parseInvitation, makeHex, ruleRange, ruleAddress, rulePlanForCandidate, routesEnableConflict, importAdministrativeInvitationProfile,
    openUnifiedInvitation, unifiedInvitationPlan, recoverUnifiedInvitation, sampleInvitation, commitStagedProfiles, discardStagedProfiles
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
