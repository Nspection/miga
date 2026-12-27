/* Runtime context shared by the independently delivered screen modules. */
(function (global) {
  'use strict';
  const M = global.Miga;
  const { clone } = M.model;
  const A = M.app = {
    state: null, ui: null, cfg: { width: 412, fontScale: 1, harnessOpen: false },
    epoch: 0, timers: new Set(), snackTimer: null, storeKey: 'miga.android.1.4.12.43.copy.v1',
    ready: false, lastFocus: null
  };
  A.freshUi = (overrides) => Object.assign({
    page: 'tunnel', settingsReturnPage: 'servers', editor: 'NONE', editingId: null,
    sshVpsId: null, newSshServer: false, serverDetailsId: null,
    routeTab: 'APPS', routeProfile: null, routeProfileChosen: false, manualOpen: false,
    listsFilter: 'all', search: '', assignedOnly: false, advanced: false, compiledView: false,
    routeQuery: '', routeFilterOpen: false, simple: {}, catalog: null, ruleDraft: null,
    resolve: null, listConfirm: null, modal: null, menu: null, dropdown: null,
    conflictPrompt: false, exitPrompt: false, splitPrompt: false, applying: false, applyError: '',
    connectionDetails: false, closed: false, snackbar: null, snackSeq: 0,
    transfer: { tab: 0, selection: null, confirmAccess: null, busy: false, text: '', textError: '', access: null },
    admin: {}, site: {}, dash: { themeMenu: false, limitMenu: false },
    edits: {},
    filePicker: null, camera: null, drafts: {}, editRulesDraft: null, routeMove: null, routeRemove: null, routeAdd: null, manualInput: null,
    picker: null
  }, overrides || {});
  const networkProfile = ({ name, ...profile }) => profile;
  const draftProjection = (settings) => ({ ...settings, profiles: settings.profiles.map(networkProfile),
    library: { ...settings.library, lists: settings.library.lists.map(({ name, ...list }) => list) } });
  A.initAccessState = () => {
    A.state.savedSettings ??= clone(A.state.appliedSettings);
    A.state.invitationRecovery ??= [];
    A.state.manualActivation ??= {};
    A.state.theme.committedChoice ??= A.state.theme.choice;
    A.state.journal.savedWarmup ??= clone(A.state.journal.warmup);
    if (!('autoRestoreFailure' in A.state)) A.state.autoRestoreFailure = null;
    if (!('otherVpnActive' in A.state)) A.state.otherVpnActive = false;
  };
  A.dirty = () => !M.model.same(draftProjection(A.state.settings), draftProjection(A.state.savedSettings)) ||
    !M.model.same(A.state.journal.warmup, A.state.journal.savedWarmup);
  A.vpnRunning = () => M.model.tunnelOn(A.state.status.phase);
  function ruleUsers(settings) {
    return new Set([...Object.values(settings.assignments), ...settings.ipv4Rules.map((r) => r.profileId),
      ...settings.domainRules.map((r) => r.profileId), ...Object.entries(settings.library.assignments)
        .filter(([, links]) => Object.values(links).some(Boolean)).map(([id]) => id)]);
  }
  function routeState(settings) {
    const { profiles, schemaVersion, ...fields } = draftProjection(settings);
    return fields;
  }
  function effectiveNetwork(settings) {
    const ids = new Set([...ruleUsers(settings), settings.full.profileId, settings.activeProfileId, settings.dnsProfileId,
      ...M.model.enabledVpnProfiles(settings).map((p) => p.id)]);
    return { ...routeState(settings), profiles: settings.profiles.filter((p) => ids.has(p.id))
      .map(networkProfile).sort((a, b) => a.id.localeCompare(b.id)) };
  }
  A.hasAppliedLag = () => A.vpnRunning() && !M.model.same(effectiveNetwork(A.state.savedSettings), effectiveNetwork(A.state.appliedSettings));
  A.saveBaseline = (settings) => {
    A.state.savedSettings = settings;
    if (!A.vpnRunning()) A.state.appliedSettings = clone(settings);
  };
  A.discardDraft = () => {
    A.state.settings = clone(A.state.savedSettings);
    A.state.manualActivation = {};
    A.state.journal.warmup = clone(A.state.journal.savedWarmup);
    A.ui.applyError = '';
  };
  A.reconcileActivation = () => {
    const next = A.state.settings, base = A.state.savedSettings, users = ruleUsers(next);
    for (const p of next.profiles) {
      if (p.hiddenFromRoutes || p.requiresInvitation) continue;
      const old = base.profiles.find(({ id }) => id === p.id);
      if (!old) continue;
      const required = next.full.profileId === p.id || next.activeProfileId === p.id || users.has(p.id);
      const manual = A.state.manualActivation[p.id];
      if (manual === false && required) throw Error('Сервер «' + p.name + '» отключён вручную. Включите его явно, чтобы использовать в правиле или выбрать основным.');
      p.enabled = manual ?? (old.enabled || required);
    }
  };
  A.pendingSummary = () => {
    const { savedSettings: before, settings: after, journal } = A.state, same = M.model.same, items = [];
    const protocol = { Automatic: 'auto', V30: '3.0', V21: '2.1', V20: '2.0' };
    if (before.protocolLimit !== after.protocolLimit) items.push('Протокол VPN: ' + protocol[before.protocolLimit] + ' → ' + protocol[after.protocolLimit]);
    if (!same(before.full, after.full)) items.push('Основной сервер или режим туннеля изменён');
    if (['assignments', 'ipv4Rules', 'domainRules', 'library'].some((key) => !same(before[key], after[key]))) items.push('Правила и списки маршрутизации изменены');
    if (before.activeProfileId !== after.activeProfileId) items.push('Активный профиль изменён');
    if (before.dnsProfileId !== after.dnsProfileId) items.push('DNS-профиль изменён');
    if (before.captureMode !== after.captureMode) items.push('Режим перехвата изменён');
    for (const p of after.profiles) {
      const old = before.profiles.find(({ id }) => id === p.id);
      if (!old && (p.requiresInvitation || p.enabled && !p.hiddenFromRoutes)) items.push((p.requiresInvitation ? 'Добавить VPN-профиль «' : 'Обработать новый профиль «') + p.name + '»');
      else if (old && !same(networkProfile(old), networkProfile(p))) items.push('Профиль «' + p.name + '» изменён');
    }
    for (const p of before.profiles) if (!after.profiles.some(({ id }) => id === p.id)) items.push('Удалить VPN-профиль «' + p.name + '» с этого устройства');
    if (!same(journal.warmup, journal.savedWarmup)) items.push('Подготовка UDP-пути (LTE): изменение вступит в силу при следующем подключении');
    return [...new Set(items)];
  };
  A.applyAction = () => {
    if (A.ui.applying) return { label: 'Применяем…', status: 'Идёт применение — настройки временно заблокированы.', enabled: false };
    if (A.dirty()) return A.ui.applyError
      ? { label: 'Повторить', status: 'Изменения не применены. Черновик сохранён. VPN продолжает работать с прежними параметрами.', enabled: true }
      : { label: 'Применить изменения', status: 'Есть изменения работы VPN, ожидающие применения.', enabled: true };
    if (A.hasAppliedLag()) return { label: 'Применить сохранённое', status: 'Сохранённые настройки ещё не применены к текущему подключению.', enabled: true };
    return null;
  };
  A.isDark = () => { const th = A.state.theme; return th.choice === 'DARK' ? true : th.choice === 'LIGHT' ? false : !!th.systemDark; };
  A.toast = (text) => {
    A.ui.snackbar = { text, seq: ++A.ui.snackSeq };
    if (A.snackTimer) clearTimeout(A.snackTimer);
    const seq = A.ui.snackSeq;
    A.snackTimer = setTimeout(() => { if (A.ui && A.ui.snackbar && A.ui.snackbar.seq === seq) { A.ui.snackbar = null; M.render(); } }, 3600);
  };
  A.after = (fn, ms) => {
    const epoch = A.epoch;
    const id = setTimeout(() => { A.timers.delete(id); if (epoch === A.epoch && A.ready) fn(); }, ms);
    A.timers.add(id); return id;
  };
  A.persist = () => { try { localStorage.setItem(A.storeKey, JSON.stringify(A.state)); } catch (_) { /* file:// or sandboxed iframe storage can be unavailable */ } };
  A.setPath = (path, value) => {
    let obj = A.state, key = path;
    if (path.startsWith('ui.')) { obj = A.ui; key = path.slice(3); }
    else if (path.startsWith('state.')) { key = path.slice(6); }
    const bits = key.split('.'); for (let i = 0; i < bits.length - 1; i++) { if (obj[bits[i]] == null) obj[bits[i]] = {}; obj = obj[bits[i]]; } obj[bits[bits.length - 1]] = value;
  };
  A.getPath = (path) => {
    let obj = A.state, key = path;
    if (path.startsWith('ui.')) { obj = A.ui; key = path.slice(3); }
    else if (path.startsWith('state.')) key = path.slice(6);
    for (const b of key.split('.')) { if (obj == null) return undefined; obj = obj[b]; } return obj;
  };
  A.card = (id) => A.state.cards.find((c) => c.id === id) || A.state.cards.find((c) => c.profileIds.includes(id) || c.ssh.some((e) => e.id === id)) || null;
  A.resolveCard = (id) => {
    if (!id) return null;
    if (A.state.cards.some((c) => c.id === id)) return A.card(id);
    if (id.startsWith('profile:')) { const p = id.slice(8); return A.state.cards.find((c) => c.profileIds.includes(p) || c.grantIds.includes(p)) || null; }
    return A.card(id);
  };
  A.cardProfiles = (card) => card ? A.state.settings.profiles.filter((p) => card.profileIds.includes(p.id)) : [];
  A.openModal = (m) => { A.ui.modal = m; A.ui.menu = null; };
  A.closeModal = () => { A.ui.modal = null; };
  A.ensureAdmin = (cardId) => {
    if (!A.ui.admin[cardId]) {
      const ad = A.state.admins[cardId] || M.model.freshAdmins(cardId);
      A.ui.admin[cardId] = { tab: 0, invitationEditor: false, selectedId: null, details: '', error: '', name: '', limit: '1', days: '7', admin: false, refresh: 0, resultPanel: 0, settingsDraft: null, portsDraft: null, checking: false, pending: null, issued: null, issuedForAdmin: false, discard: null, connection: null, initial: false, serviceDetails: false, installDialog: false, removalPlan: null, serviceAction: null, verifiedFingerprint: null, restartPending: ad.last_restart || null, busy: false };
    }
    return A.ui.admin[cardId];
  };
  A.ensureSite = (cardId) => {
    if (!A.ui.site[cardId]) {
      const s = A.state.cards.find((c) => c.id === cardId).site;
      A.ui.site[cardId] = { page: 'summary', tab: 0, domain: s.domain, lightSite: s.lightSite, sourceFolder: s.sourceFolder, chosenChannel: s.chosenChannel, settingsDirty: false, ownerDialog: null, ownerSuccess: null, ownerShowPassword: false, ownerCloseWarning: false, action: null, progress: null, notice: '', showDetails: false, updateUrlOpen: false, moreSource: false, preflight: null, pending: null, log: s.log, choicesOpen: null };
    }
    return A.ui.site[cardId];
  };
  A.startCatalogLoad = () => {
    if (A.state.catalog.forceError) { A.state.catalog.loading = false; A.state.catalog.error = true; return; }
    A.state.catalog.loading = true; A.state.catalog.error = false;
    A.after(() => { A.state.catalog.loading = false; A.state.catalog.error = false; M.render(); }, 180);
  };
  A.appendJournal = (phase) => {
    const j = A.state.journal;
    if (j.level === 'OFF') return;
    if (j.level === 'ERRORS' && !['UNAVAILABLE', 'REVOKED', 'NO_RESPONSE', 'NETWORK_LOST', 'PARTIAL'].includes(phase)) return;
    j.lines.unshift(new Date().toISOString() + '  ' + phase);
    if (j.lines.length > 300) j.lines.length = 300;
  };
  A.setPhase = (phase, message, opts = {}) => {
    const prev = A.state.status.phase;
    A.state.status.phase = phase;
    if (message != null) A.state.status.message = message;
    if (prev !== phase) A.appendJournal(phase);
    if (opts.servers) A.state.status.servers = opts.servers;
    if (opts.readyCount != null) A.state.status.readyCount = opts.readyCount;
    if (M.model.tunnelOn(phase) && phase !== 'WAITING' && phase !== 'NETWORK_LOST') {
      A.state.autoRestoreFailure = null;
      A.state.otherVpnActive = false;
    }
  };
})(window);
