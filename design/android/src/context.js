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
  A.dirty = () => !M.model.same(A.state.settings, A.state.appliedSettings) ||
    (A.state.theme.committedChoice != null && A.state.theme.committedChoice !== A.state.theme.choice);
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
  };
})(window);
