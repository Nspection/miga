/*
 * Windows «Маршрутизация» 1.4.12 — synthetic model for the reference-driven list screen.
 * Source basis: Views/RoutingEditor.xaml(.cs), RuleCompositionWindow.xaml(.cs),
 * Views/RoutingAssignmentsWindow.xaml and ViewModels/Routing*.cs of a798eaf.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const T = M.win1412tunnel;
  const clone = (value) => JSON.parse(JSON.stringify(value));
  const tabs = ['apps', 'domains', 'ips'];
  const labels = { apps: 'Приложения', domains: 'Домены', ips: 'IP' };

  function seq(prefix, count, start) {
    return Array.from({ length: count }, (_, i) => `${prefix}${String((start || 0) + i + 1).padStart(2, '0')}`);
  }
  function defaultLists(state) {
    const profiles = state.tunnel.profiles || [];
    const target = (i) => profiles.length ? profiles[i % profiles.length].id : null;
    return [
      { id: 'route-telegram', name: 'Telegram', enabled: true, targetProfileId: target(0), apps: [], domains: ['telegram.org', 't.me', ...seq('telegram-', 22).map((x) => x + '.example')], ips: seq('203.0.113.', 0).concat(Array.from({ length: 12 }, (_, i) => `203.0.113.${10 + i}`)) },
      { id: 'route-openai', name: 'OpenAI', enabled: true, targetProfileId: target(1), apps: ['ChatGPT.exe', ...seq('openai-', 7)].map((x) => x.endsWith('.exe') ? x : x + '.exe'), domains: seq('openai-', 8).map((x) => x + '.example'), ips: Array.from({ length: 4 }, (_, i) => `198.51.100.${20 + i}`) },
      { id: 'route-googleai', name: 'GoogleAI', enabled: true, targetProfileId: target(1), apps: seq('gemini-', 5).map((x) => x + '.exe'), domains: seq('googleai-', 5).map((x) => x + '.example'), ips: Array.from({ length: 5 }, (_, i) => `198.51.100.${40 + i}`) },
      { id: 'route-games', name: 'Игровые сервисы', enabled: false, targetProfileId: target(0), apps: seq('game-', 6).map((x) => x + '.exe'), domains: seq('games-', 2).map((x) => x + '.example'), ips: [] },
      { id: 'route-winupdate', name: 'Обновления Windows', enabled: false, targetProfileId: null, apps: seq('update-', 5).map((x) => x + '.exe'), domains: [], ips: [] }
    ];
  }
  function create(state) {
    const lists = defaultLists(state);
    const r = {
      lists, applied: clone(lists), search: '', filter: 'all', hideDisabled: true,
      editor: null, picker: null, catalog: null, confirmDelete: null, notice: null, nextList: 1,
      dirty: false, externalDirty: false, conflictDialog: false, manual: null
    };
    state.routes = r;
    if (state.scenarioId === 'routes-dark' || state.scenarioId === 'routes-light') {
      state.tunnel.usingRoutingLibrary = true; state.tunnel.hasRoutingLibrary = true;
      syncToTunnel(state);
    }
    if (state.scenarioId === 'routes-manual-dark') {
      state.tunnel.usingRoutingLibrary = false;
      const p = state.tunnel.profiles[0];
      p.manualRules = { apps: ['telegram.exe', 'browser.exe'], domains: ['example.org'], ips: ['203.0.113.10-203.0.113.20'] };
      p.manualRuleCount = 4;
      const other = state.tunnel.profiles[1];
      if (other) { other.manualRules = { apps: ['discord.exe'], domains: ['other.example'], ips: ['198.51.100.50'] }; other.manualRuleCount = 3; }
      r.manual = { profileId: p.id, tab: 'apps', search: '', selected: [], input: '', error: '', picker: null, fileDialog: null, menuOpen: false, confirmDeleteAll: false, transfer: null };
    }
    return r;
  }
  function manualProfile(state) {
    const m = state.routes && state.routes.manual; if (!m) return null;
    const eligible = M.win1412tunnel.routeClientProfiles(state.tunnel).filter((p) => !p.requiresInvitation);
    return eligible.find((p) => p.id === m.profileId) || eligible[0] || null;
  }
  function manualVisible(state) {
    const m = state.routes.manual; const p = manualProfile(state); if (!m || !p) return [];
    const list = (p.manualRules && p.manualRules[m.tab]) || []; const q = m.search.trim().toLowerCase();
    return q ? list.filter((v) => v.toLowerCase().includes(q)) : list.slice();
  }
  function manualChanged(state, profile) {
    const t = state.tunnel;
    if (profile) state.routes.conflictItemId = profile.id;
    T.reconcileActivation(t);
    if (!Array.isArray(t.persistedProfiles)) { t.profileEdits = true; return; }
    const fields = ['id', 'profileId', 'serverIp', 'enabled', 'requiresInvitation', 'hiddenFromRoutes', 'controlPortsStart',
      'controlPortsEnd', 'manualMode', 'manualRules', 'listBindings', 'fingerprint', 'clientId'];
    const snapshot = (profiles) => JSON.stringify(profiles.map((p) => fields.map((field) => p[field])));
    t.profileEdits = !!(state.routes?.dirty || state.preferences?.dirty || T.homeSelectionPending(t)
      || t.usingRoutingLibrary !== t.persistedLibrary?.usingRoutingLibrary || Object.keys(t.pendingInvitations || {}).length
      || Object.keys(t.pendingPortUpdates || {}).length || snapshot(t.persistedProfiles) !== snapshot(t.profiles));
  }
  function count(list) { return tabs.reduce((n, k) => n + (list[k] || []).length, 0); }
  function listAssignments(list) {
    const entries = new Map();
    if (list.targetProfileId) entries.set(list.targetProfileId, !!list.enabled);
    for (const id of list.additionalActiveProfileIds || []) entries.set(id, true);
    for (const id of list.inactiveProfileIds || []) if (!entries.has(id)) entries.set(id, false);
    return entries;
  }
  function syncToTunnel(state) {
    const t = state.tunnel; const r = state.routes; if (!r) return;
    const previous = new Set((t.ruleLists || []).map((list) => list.id));
    const current = new Set(r.lists.map((list) => list.id));
    t.ruleLists = r.lists.map((l) => ({ id: l.id, name: l.name, count: count(l), apps: [...l.apps], domains: [...l.domains], ips: [...l.ips] }));
    t.hasRoutingLibrary = true;
    const assignments = r.lists.map((list) => [list.id, listAssignments(list)]);
    for (const p of t.profiles) {
      if (!p.listBindings || typeof p.listBindings !== 'object') p.listBindings = {};
      for (const id of previous) if (!current.has(id)) delete p.listBindings[id];
      for (const [id, entries] of assignments) {
        if (entries.has(p.id)) p.listBindings[id] = entries.get(p.id);
        else delete p.listBindings[id];
      }
    }
  }
  function recomputeDirty(state) {
    const r = state.routes; if (!r) return;
    const otherDirty = !!state.tunnel.profileEdits && !r.dirty && !(state.preferences && state.preferences.dirty);
    if (otherDirty) r.externalDirty = true;
    else if (!state.tunnel.profileEdits) r.externalDirty = false;
    r.dirty = JSON.stringify(r.lists) !== JSON.stringify(r.applied);
    state.tunnel.profileEdits = r.dirty || !!(state.preferences && state.preferences.dirty) || !!r.externalDirty;
  }
  function markDirty(state) { state.routes.conflictItemId = null; syncToTunnel(state); recomputeDirty(state); }
  function flash(state, text, kind) { state.routes.notice = { text, kind: kind || 'info' }; }
  function assignmentIntent(state, list, from, to, enabled) {
    const previous = listAssignments(list);
    const server = state.tunnel.profiles.find((p) => p.id === to);
    const active = !!to && (enabled || (from !== to && previous.get(to) === true));
    const transfers = !active ? [] : state.tunnel.profiles.filter((p) => p.id !== to && previous.get(p.id) === true &&
      (p.id === from || (p.enabled && server?.enabled))).map((p) => p.id);
    return { id: list.id, listName: list.name, from, to, enabled: active, transfers, serverDisabled: server?.enabled === false };
  }
  function writeListAssignments(list, entries, preferred) {
    const active = [...entries.keys()].filter((id) => entries.get(id));
    const first = active.includes(preferred) ? preferred : active[0] || (entries.has(preferred) ? preferred : entries.keys().next().value);
    list.targetProfileId = first || null;
    list.enabled = first ? entries.get(first) : false;
    const additional = active.filter((id) => id !== first);
    const inactive = [...entries.keys()].filter((id) => id !== first && !entries.get(id));
    if (additional.length) list.additionalActiveProfileIds = additional;
    else delete list.additionalActiveProfileIds;
    if (inactive.length) list.inactiveProfileIds = inactive;
    else delete list.inactiveProfileIds;
  }
  function changeListAssignment(list, assignment) {
    const entries = listAssignments(list);
    if (!assignment.to) entries.delete(assignment.from);
    else {
      for (const id of assignment.transfers) entries.set(id, false);
      entries.set(assignment.to, assignment.enabled);
    }
    const preferred = assignment.enabled ? assignment.to : list.targetProfileId;
    writeListAssignments(list, entries, preferred);
  }
  function routingSnapshot(state) {
    const t = state.tunnel;
    return JSON.stringify([t.usingRoutingLibrary, t.routingMode, t.manualOverrides, state.routes.lists, t.profiles.map((p) => [
      p.id, p.enabled, p.hiddenFromRoutes, p.requiresInvitation, p.manualMode, p.manualRules, p.listBindings
    ])]);
  }
  function createRoutingCandidate(state, id, ownerId) {
    return {
      tunnel: { ...state.tunnel, profiles: clone(state.tunnel.profiles), ruleLists: clone(state.tunnel.ruleLists || []) },
      routes: { lists: clone(state.routes.lists), applied: state.routes.applied, dirty: state.routes.dirty, conflictItemId: id,
        conflictOwnerId: ownerId || null, editedRouteSources: [id] },
      preferences: state.preferences
    };
  }
  function clearConflictDialog(r) {
    r.pendingRoutingEdit = null; r.conflictDialog = false; r.conflictConfirm = null; r.conflictDestination = null;
  }
  function acceptRoutingEdit(state, edit) {
    const r = state.routes;
    if (routingSnapshot(state) !== edit.before) {
      clearConflictDialog(r);
      flash(state, 'Правила изменились. Повторите действие.', 'error');
      return false;
    }
    if (edit.metadata && !persistRuleListName(state, ...edit.metadata)) {
      clearConflictDialog(r);
      return false;
    }
    const known = new Map(r.lists.map((list) => [list.id, list]));
    r.lists = edit.work.routes.lists.map((list) => {
      const original = known.get(list.id);
      if (!original) return list;
      if (!list.inactiveProfileIds) delete original.inactiveProfileIds;
      if (!list.additionalActiveProfileIds) delete original.additionalActiveProfileIds;
      return Object.assign(original, list);
    });
    let manual = false;
    for (const p of state.tunnel.profiles) {
      const changed = edit.work.tunnel.profiles.find((x) => x.id === p.id);
      if (!changed) continue;
      if (p.enabled !== changed.enabled) p.enabled = changed.enabled;
      if (JSON.stringify(p.manualRules) === JSON.stringify(changed.manualRules)) continue;
      p.manualRules = changed.manualRules;
      p.manualRuleCount = count(p.manualRules);
      manual = true;
    }
    if (manual) manualChanged(state);
    markDirty(state);
    T.reconcileActivation(state.tunnel);
    clearConflictDialog(r);
    edit.done?.();
    return true;
  }
  function stageRoutingEdit(state, id, mutate, done, ownerId = null, metadata = null) {
    const r = state.routes;
    if (r.pendingRoutingEdit || !T.canInteractWithConfiguration(state.tunnel)) return false;
    const edit = { work: createRoutingCandidate(state, id, ownerId), before: routingSnapshot(state), done, metadata };
    mutate(edit.work);
    syncToTunnel(edit.work);
    T.reconcileActivation(edit.work.tunnel);
    const plan = M.win1412servers.rulePlanForCandidate(edit.work);
    if (plan.error) { flash(state, plan.error, 'error'); return false; }
    if (plan.warnings.length) {
      if (!conflictResolution(edit.work)) {
        flash(state, plan.warnings[0], 'error');
        return false;
      }
      r.pendingRoutingEdit = edit; r.conflictDialog = true; r.conflictConfirm = null; r.conflictDestination = null;
      return false;
    }
    return acceptRoutingEdit(state, edit);
  }
  function assignList(state, assignment) {
    const target = state.tunnel.profiles.find((p) => p.id === assignment.to);
    const veto = assignment.enabled && T.disabledByUser(state.tunnel, target, 'rule');
    if (veto) { flash(state, veto.message, 'error'); return false; }
    return stageRoutingEdit(state, assignment.id, (work) => {
      const list = work.routes.lists.find((item) => item.id === assignment.id);
      changeListAssignment(list, assignment);
    }, undefined, assignment.to);
  }
  function conflictState(state) { return state.routes.pendingRoutingEdit?.work || state; }
  function conflicts(state) {
    const S = M.win1412servers;
    if (!state.routes || !S || !S.rulePlanForCandidate) return [];
    const plan = S.rulePlanForCandidate(state);
    return plan.error ? [plan.error] : plan.warnings;
  }
  function formatRange({ first, last, bits }) {
    const address = M.win1412servers.ruleAddress;
    return address(first, bits) + (first === last ? '' : '-' + address(last, bits));
  }
  function domainsOverlap(left, right) {
    const a = left.toLowerCase(), b = right.toLowerCase();
    const bare = (v) => v.startsWith('*.') ? v.slice(2) : v;
    return a === b || (a.startsWith('*.') && (bare(b) === bare(a) || bare(b).endsWith('.' + bare(a))))
      || (b.startsWith('*.') && (bare(a) === bare(b) || bare(a).endsWith('.' + bare(b))));
  }
  function trimRanges(values, peerValues) {
    const parse = M.win1412servers.ruleRange;
    const occupied = peerValues.map(parse).filter(Boolean).sort((a, b) => a.first < b.first ? -1 : a.first > b.first ? 1 : 0);
    return values.flatMap((value) => {
      const range = parse(value);
      if (!range) return [value];
      let { first, last, bits } = range;
      const pieces = [];
      let overlapped = false;
      for (const peer of occupied) {
        if (peer.first > last) break;
        if (peer.bits !== bits || peer.last < first) continue;
        overlapped = true;
        if (first < peer.first) pieces.push(formatRange({ first, last: peer.first - 1n, bits }));
        first = peer.last + 1n;
        if (first > last) break;
      }
      if (!overlapped) return [value];
      if (first <= last) pieces.push(formatRange({ first, last, bits }));
      return pieces;
    });
  }
  function withoutOverlaps(current, peers) {
    const peerApps = new Set(peers.flatMap((p) => p.apps).map((app) => app.toLowerCase()));
    const peerDomains = peers.flatMap((p) => p.domains);
    return {
      apps: current.apps.filter((app) => !peerApps.has(app.toLowerCase())),
      domains: current.domains.filter((domain) => !peerDomains.some((peer) => domainsOverlap(domain, peer))),
      ips: trimRanges(current.ips, peers.flatMap((p) => p.ips))
    };
  }
  function conflictResolution(state) {
    const { routes: r, tunnel: t } = state;
    const enabled = t.profiles.filter((p) => p.enabled && !p.hiddenFromRoutes && !p.requiresInvitation);
    const eligibleOwners = new Set(enabled.map((profile) => profile.id));
    const sources = t.usingRoutingLibrary ? r.lists.flatMap((list) => [...listAssignments(list)].filter(([owner, active]) =>
      active && eligibleOwners.has(owner)).map(([owner]) => ({ id: list.id, name: list.name, owner, rules: list }))) : [];
    for (const p of enabled) {
      if (!t.usingRoutingLibrary || p.manualMode) sources.push({ id: p.id, name: p.name, owner: p.id, rules: p.manualRules, manual: true });
    }
    const touched = r.editedRouteSources || [r.conflictItemId];
    const preferred = sources.find((source) => source.id === r.conflictItemId && (!r.conflictOwnerId || source.owner === r.conflictOwnerId));
    const possible = [...new Set([preferred, ...sources.filter((source) => touched.includes(source.id))])].filter(Boolean);
    let current, peers;
    for (const source of possible) {
      const original = JSON.stringify(Object.fromEntries(tabs.map((key) => [key, source.rules[key]])));
      const overlaps = sources.filter((peer) => peer.owner !== source.owner && JSON.stringify(withoutOverlaps(source.rules, [peer.rules])) !== original);
      if (overlaps.length) { current = source; peers = overlaps; break; }
    }
    if (!current) return null;
    const trimmed = withoutOverlaps(current.rules, peers.map((source) => source.rules));
    const affected = [current, ...peers];
    const pins = new Set(affected.filter((source) => source.manual).map((source) => source.owner));
    const targets = enabled.filter((p) => !pins.size || (pins.size === 1 && pins.has(p.id)));
    const removed = tabs.flatMap((key) => current.rules[key].filter((v) => !trimmed[key].includes(v)));
    const added = tabs.flatMap((key) => trimmed[key].filter((v) => !current.rules[key].includes(v)));
    return { current, affected, targets, trimmed, removed, added, maskWarning: removed.some((value) => value.startsWith('*.')) };
  }
  function resolveConflicts(state, destination) {
    const plan = conflictResolution(state);
    if (!plan || !conflicts(state).length) return 0;
    if (destination) {
      if (!plan.targets.some((p) => p.id === destination)) return 0;
      for (const source of plan.affected) if (!source.manual) {
        changeListAssignment(source.rules, assignmentIntent(state, source.rules, source.owner, destination, true));
      }
      if (state.routes.editedRouteSources) {
        state.routes.editedRouteSources = [...new Set([...state.routes.editedRouteSources, ...plan.affected.map((source) => source.id)])];
      }
    } else {
      if (plan.trimmed.ips.length > 10000) return 0;
      Object.assign(plan.current.rules, plan.trimmed);
    }
    if (plan.current.manual) {
      const profile = state.tunnel.profiles.find((p) => p.id === plan.current.owner);
      profile.manualRuleCount = count(profile.manualRules);
      manualChanged(state);
    }
    syncToTunnel(state);
    T.reconcileActivation(state.tunnel);
    recomputeDirty(state);
    return destination ? plan.affected.length : plan.removed.length;
  }
  function visibleLists(state) {
    const r = state.routes; const q = r.search.trim().toLowerCase(); const focus = state.routesFocusProfileId || null;
    return r.lists.flatMap((list) => [list, ...[...listAssignments(list)].filter(([owner]) => owner !== list.targetProfileId).map(([owner, active]) => ({
      ...list, targetProfileId: owner, enabled: active, historical: true
    }))]).filter((list) => {
      if (focus && list.targetProfileId !== focus) return false;
      if (r.filter === 'enabled' && !list.enabled) return false;
      if (r.filter === 'disabled' && list.enabled) return false;
      if (r.hideDisabled && !list.enabled) return false;
      if (!q) return true;
      const p = state.tunnel.profiles.find((x) => x.id === list.targetProfileId);
      return [list.name, p ? p.name : '', p ? p.serverIp : '', ...tabs.flatMap((k) => list[k] || [])].join(' ').toLowerCase().includes(q);
    });
  }
  function openEditor(state, id) {
    const r = state.routes;
    let list = id ? r.lists.find((x) => x.id === id) : null;
    if (!list) {
      list = { id: 'route-new-' + r.nextList++, name: 'Новый список', enabled: false, targetProfileId: null, apps: [], domains: [], ips: [] };
    }
    r.editor = {
      id: id || null, isNew: !id, name: list.name, originalName: list.name, enabled: list.enabled, targetProfileId: list.targetProfileId,
      apps: [...(list.apps || [])], domains: [...(list.domains || [])], ips: [...(list.ips || [])],
      tab: 'apps', search: '', inputMode: false, bulkMode: 'append', bulkText: '', error: '', selected: [], confirm: null
    };
    r.editor.original = editorContent(r.editor);
    r.notice = null;
  }
  function editorContent(e) {
    return JSON.stringify([e.name, ...tabs.map((tab) => e[tab])]);
  }
  function editorItems(e) {
    const query = e.search.trim().toLowerCase();
    return e[e.tab].map((value, index) => ({ value, index })).filter(({ value }) => value.toLowerCase().includes(query));
  }
  function requestEditorClose(state, windowClose = false) {
    const e = state.routes.editor;
    if (e.inputMode && !windowClose) { e.inputMode = false; e.error = ''; return; }
    if (editorContent(e) !== e.original || (e.inputMode && e.bulkText)) e.confirm = 'discard';
    else closeEditor(state);
  }
  function closeEditor(state) { if (state.routes) { state.routes.editor = null; state.routes.picker = null; } }
  function appCatalog() { return ['Telegram.exe', 'Chrome.exe', 'Firefox.exe', 'Discord.exe', 'Zoom.exe', 'Steam.exe', 'WinSCP.exe', 'Code.exe']; }
  function pickerItems(state) {
    const picker = state.routes.picker;
    const list = picker.tab === 'files' ? picker.files : picker.tab === 'running' ? appCatalog().slice(0, 4) : appCatalog();
    const query = picker.search.trim().toLowerCase();
    const existing = new Set(state.routes.editor.apps.map((app) => app.toLowerCase()));
    return list.filter((app) => app.toLowerCase().includes(query)).map((app) => ({ app, existing: existing.has(app.toLowerCase()) }));
  }
  function normalizeRule(tab, raw) {
    const value = String(raw == null ? '' : raw).trim();
    if (tab === 'apps') {
      if (value.length <= 4 || value.length > 255 || !/\.exe$/i.test(value) || /[\x00-\x1f\x7f-\x9f<>:"/\\|?*]/.test(value)) return null;
      return value.toLowerCase();
    }
    if (tab === 'domains') {
      let v = value; const wildcard = v.startsWith('*.');
      if (wildcard) v = v.slice(2);
      if (v.endsWith('.')) v = v.slice(0, -1);
      if (!v || /[\s\x00-\x1f\x7f-\x9f\/\\:@?#%\[\]]/.test(v)) return null;
      try { v = new URL('http://' + v).hostname.toLowerCase(); } catch (_) { return null; }
      if (!v || v.length > 253) return null;
      const labels = v.split('.');
      if (labels.length < 2 || /^\d+$/.test(labels[labels.length - 1])) return null;
      if (labels.some((l) => l.length < 1 || l.length > 63 || l[0] === '-' || l[l.length - 1] === '-' || !/^[a-z0-9-]+$/.test(l))) return null;
      return (wildcard ? '*.' : '') + v;
    }
    const v = value.replace(/[–—]/g, '-');
    if (v.includes(':')) {
      const S = M.win1412servers;
      const range = S && S.ruleRange(v);
      if (!range || range.bits !== 128 || (range.first >> 125n) !== 1n || (range.last >> 125n) !== 1n) return null;
      return formatRange(range);
    }
    const octets = (s) => {
      const parts = s.split('.');
      if (parts.length !== 4) return null;
      let n = 0;
      for (const part of parts) {
        if (!/^\d{1,3}$/.test(part)) return null;
        const x = Number(part); if (x > 255) return null;
        n = n * 256 + x;
      }
      return n;
    };
    const fmt = (n) => [n >>> 24, (n >>> 16) & 255, (n >>> 8) & 255, n & 255].join('.');
    const cidr = v.split('/');
    if (cidr.length === 1) {
      const ends = v.split('-').map((x) => x.trim());
      if (ends.length > 2) return null;
      const a = octets(ends[0]); const b = ends.length === 2 ? octets(ends[1]) : a;
      if (a == null || b == null || a > b) return null;
      return a === b ? fmt(a) : fmt(a) + '-' + fmt(b);
    }
    if (cidr.length !== 2) return null;
    const address = octets(cidr[0]); if (address == null) return null;
    if (!/^\d{1,2}$/.test(cidr[1])) return null;
    const prefix = Number(cidr[1]); if (prefix > 32) return null;
    const mask = prefix === 0 ? 0 : ((0xFFFFFFFF << (32 - prefix)) >>> 0);
    const first = (address & mask) >>> 0; const last = (address | ((~mask) >>> 0)) >>> 0;
    return prefix === 32 ? fmt(first) : fmt(first) + '-' + fmt(last);
  }
  function previewRules(current, tab, raw, replace = false) {
    const key = (value) => value.toLowerCase();
    const next = new Map(replace ? [] : current.map((value) => [key(value), value]));
    const invalidLines = new Set();
    let inputs = 0, invalid = 0;
    const lines = String(raw || '').split(/\r\n|[\r\n\v\f\x85\u2028\u2029]/);
    lines.forEach((line, index) => {
      for (const value of line.split(',').map((part) => part.trim()).filter(Boolean)) {
        inputs++;
        const normalized = normalizeRule(tab, value);
        if (!normalized) {
          invalid++;
          invalidLines.add(index + 1);
        } else if (!next.has(key(normalized))) next.set(key(normalized), normalized);
      }
    });
    const removed = current.filter((value) => !next.has(key(value))).length;
    const added = next.size - current.length + removed;
    const issue = invalidLines.size ? 'Проверьте строки ' + [...invalidLines].join(', ')
      : next.size > 10000 ? 'Превышен лимит на ' + (next.size - 10000) : '';
    return { next: [...next.values()], added, removed, invalid, duplicates: inputs - invalid - added, total: next.size, issue, canApply: inputs > 0 && !issue };
  }
  function bulkPreview(state) {
    const e = state.routes && state.routes.editor;
    return e ? previewRules(e[e.tab], e.tab, e.bulkText, e.bulkMode === 'replace') : previewRules([], 'apps', '');
  }
  function catalogEntries() {
    return [
      { name: 'Telegram', apps: [], domains: ['telegram.org', 't.me'], ips: [] },
      { name: 'Облачные диски', apps: [], domains: ['drive.google.com', 'dropbox.com'], ips: [] },
      { name: 'Игровые сервисы', apps: ['Steam.exe', 'EpicGamesLauncher.exe'], domains: [], ips: [] }
    ];
  }
  function setEditorValues(state, values, kind) {
    const e = state.routes.editor; if (!e) return 0;
    const seen = new Set(e[kind].map((x) => x.toLowerCase()));
    let added = 0;
    for (const v of values) {
      const t = normalizeRule(kind, v); if (!t || seen.has(t.toLowerCase())) continue;
      seen.add(t.toLowerCase()); e[kind].push(t); added++;
    }
    if (added) e.dirty = true;
    return added;
  }
  function validateEditor(state) {
    const e = state.routes.editor; if (!e) return false;
    const name = String(e.name || '').trim();
    if (name.length < 1 || name.length > 100) { e.error = 'Введите название списка от 1 до 100 символов.'; return false; }
    if (state.routes.lists.some((x) => x.id !== e.id && x.name.trim().toLowerCase() === name.toLowerCase())) {
      e.error = 'Список с таким названием уже существует.'; return false;
    }
    e.error = ''; return true;
  }
  function persistRuleListName(state, id, expected, name) {
    const r = state.routes;
    const baseline = r.applied.find((list) => list.id === id);
    if (!baseline) return true;
    if (baseline.name !== expected) {
      const error = 'Название списка изменили в другом окне. Введённый текст сохранён — повторите.';
      if (r.editor) r.editor.error = error;
      flash(state, error, 'error');
      return false;
    }
    baseline.name = name;
    const savedList = state.tunnel.saved?.ruleLists?.find((list) => list.id === id);
    if (savedList) savedList.name = name;
    const persistedList = state.tunnel.persistedLibrary?.ruleLists?.find((list) => list.id === id);
    if (persistedList) persistedList.name = name;
    return true;
  }
  function handleChange(state, el) {
    const r = state.routes; const kind = el.dataset.change; if (!r || !kind) return false;
    const id = el.dataset.id;
    if (kind === '1412-rt-conflict-destination') { r.conflictDestination = el.value || null; return true; }
    if (kind === '1412-rt-search') { r.search = el.value; return true; }
    if (kind === '1412-rt-filter') { r.filter = el.value; return true; }
    if (kind === '1412-rt-hide-disabled') { r.hideDisabled = !!el.checked; return true; }
    if (kind === '1412-rt-enabled') {
      const list = r.lists.find((x) => x.id === id);
      if (list) {
        const owner = el.dataset.owner || list.targetProfileId;
        const assignment = assignmentIntent(state, list, owner, owner, !!el.checked);
        if (assignment.transfers.length) r.assignmentConfirm = assignment;
        else assignList(state, assignment);
      }
      return true;
    }
    if (kind === '1412-rt-target') {
      const list = r.lists.find((x) => x.id === id);
      if (list) {
        const from = el.dataset.owner || list.targetProfileId;
        const to = el.value || null;
        if (from !== to) r.assignmentConfirm = assignmentIntent(state, list, from, to, from == null || listAssignments(list).get(from) === true);
      }
      return true;
    }
    const m = r.manual;
    if (m && kind === '1412-rt-m-search') { m.search = el.value; return true; }
    if (m && kind === '1412-rt-m-profile') { m.profileId = el.value; m.tab = m.tab || 'apps'; m.selected = []; m.error = ''; m.editList = false; m.input = ''; return true; }
    if (m && kind === '1412-rt-m-select') { const v = el.dataset.value || ''; const i = m.selected.indexOf(v); if (el.checked && i < 0) m.selected.push(v); if (!el.checked && i >= 0) m.selected.splice(i, 1); return true; }
    if (m && kind === '1412-rt-m-input') { m.input = el.value; m.error = ''; return true; }
    if (m && kind === '1412-rt-m-pick-toggle') { const a = m.picker; if (!a) return true; const v = el.dataset.value || ''; const i = a.selected.indexOf(v); if (el.checked && i < 0) a.selected.push(v); if (!el.checked && i >= 0) a.selected.splice(i, 1); return true; }
    if (m && kind === '1412-rt-m-transfer-search') { if (m.transfer) m.transfer.search = el.value; return true; }
    if (m && kind === '1412-rt-m-transfer-toggle') { const a = m.transfer; if (!a) return true; const v = el.dataset.value || ''; const i = a.selected.indexOf(v); if (el.checked && i < 0) a.selected.push(v); if (!el.checked && i >= 0) a.selected.splice(i, 1); return true; }
    const e = r.editor;
    if (e && kind === '1412-rt-editor-name') { e.name = el.value; e.dirty = true; e.error = ''; return true; }
    if (e && kind === '1412-rt-editor-search') { e.search = el.value; return true; }
    if (e && kind === '1412-rt-editor-bulk') { e.bulkText = el.value; return true; }
    if (e && kind === '1412-rt-editor-bulk-mode' && e.inputMode) { e.bulkMode = el.value === 'replace' ? 'replace' : 'append'; return true; }
    if (e && kind === '1412-rt-editor-select') {
      const key = String(el.value); const at = e.selected.indexOf(key);
      if (el.checked && at < 0) e.selected.push(key); else if (!el.checked && at >= 0) e.selected.splice(at, 1);
      return true;
    }
    if (e && kind === '1412-rt-editor-all') {
      const visible = editorItems(e).map((item) => String(item.index));
      const select = visible.some((i) => !e.selected.includes(i));
      e.selected = select ? [...new Set([...e.selected, ...visible])] : e.selected.filter((i) => !visible.includes(i));
      return true;
    }
    if (r.picker && kind === '1412-rt-pick-toggle') {
      const value = el.value;
      if (!pickerItems(state).some((row) => row.app === value && !row.existing)) return true;
      const at = r.picker.selected.indexOf(value);
      if (el.checked && at < 0) r.picker.selected.push(value); else if (!el.checked && at >= 0) r.picker.selected.splice(at, 1);
      return true;
    }
    if (r.picker && kind === '1412-rt-picker-search') { r.picker.search = el.value; return true; }
    return false;
  }
  function handleAction(state, action, el) {
    const r = state && state.routes; if (!r || !action || !action.startsWith('1412-rt-')) return false;
    const id = el && el.dataset ? el.dataset.id : '';
    const e = r.editor;
    if (action === '1412-rt-create') { openEditor(state, null); return true; }
    if (action === '1412-rt-catalog') { r.catalog = { entries: catalogEntries() }; return true; }
    if (action === '1412-rt-catalog-add') {
      const c = r.catalog && r.catalog.entries[Number(el.dataset.index)]; if (!c) return false;
      const n = r.lists.find((x) => x.name.toLowerCase() === c.name.toLowerCase());
      if (n) { flash(state, 'Список «' + c.name + '» уже есть.'); r.catalog = null; return true; }
      r.lists.push({ id: 'route-cat-' + r.nextList++, name: c.name, enabled: false, targetProfileId: null, apps: [...c.apps], domains: [...c.domains], ips: [...c.ips] });
      markDirty(state); flash(state, 'Список «' + c.name + '» добавлен из каталога.'); r.catalog = null; return true;
    }
    if (action === '1412-rt-catalog-close') { r.catalog = null; return true; }
    if (action === '1412-rt-edit') { openEditor(state, id); return true; }
    if (action === '1412-rt-delete') { r.confirmDelete = { id }; return true; }
    if (action === '1412-rt-confirm-delete') {
      if (r.confirmDelete) { r.lists = r.lists.filter((x) => x.id !== r.confirmDelete.id); markDirty(state); flash(state, 'Список удалён.'); }
      r.confirmDelete = null; return true;
    }
    if (action === '1412-rt-cancel-delete') { r.confirmDelete = null; return true; }
    if (action === '1412-rt-clear-focus') { state.routesFocusProfileId = null; r.focusProfile = null; r.showListsFromProfile = true; return true; }
    if (action === '1412-rt-notice-close') { r.notice = null; return true; }
    if (action === '1412-rt-conflicts-open') { r.conflictDialog = true; return true; }
    if (action === '1412-rt-assignment-cancel') { r.assignmentConfirm = null; return true; }
    if (action === '1412-rt-assignment-confirm') {
      const draft = r.assignmentConfirm;
      r.assignmentConfirm = null;
      if (draft && r.lists.some((list) => list.id === draft.id)) assignList(state, draft);
      return true;
    }
    if (action === '1412-rt-conflicts-close') { clearConflictDialog(r); return true; }
    if (action === '1412-rt-conflicts-resolve') {
      if (conflictResolution(conflictState(state))) r.conflictConfirm = 'trim';
      return true;
    }
    if (action === '1412-rt-conflicts-move') {
      if (r.conflictDestination && conflictResolution(conflictState(state))?.targets.some((p) => p.id === r.conflictDestination)) r.conflictConfirm = 'move';
      return true;
    }
    if (action === '1412-rt-conflicts-decline') { r.conflictConfirm = null; return true; }
    if (action === '1412-rt-conflicts-confirm') {
      if (!r.conflictConfirm) return true;
      const moving = r.conflictConfirm === 'move';
      const candidate = conflictState(state);
      const n = resolveConflicts(candidate, moving ? r.conflictDestination : null);
      r.conflictConfirm = null;
      const remaining = conflicts(candidate).length;
      if (!remaining && r.pendingRoutingEdit) {
        if (!acceptRoutingEdit(state, r.pendingRoutingEdit)) return true;
      } else if (!remaining) r.conflictDialog = false;
      const message = remaining ? 'Остались пересечения. Проверьте правила в редакторе списка.'
        : !n ? 'Пересечений нет.'
        : moving ? 'Активные списки направлены на общий сервер.' : 'Удалено пересечений: ' + n + '.';
      flash(state, message);
      return true;
    }
    if (r.manual && !state.tunnel.usingRoutingLibrary && !state.routesFocusProfileId && !r.showListsFromProfile) {
      const m = r.manual; const p = manualProfile(state);
      if (!p) return false;
      if (action === '1412-rt-m-tab') { m.tab = tabs.includes(el.dataset.tab) ? el.dataset.tab : 'apps'; m.selected = []; m.error = ''; m.editList = false; m.input = ''; return true; }
      if (action === '1412-rt-m-select-visible') {
        const vis = manualVisible(state); const all = vis.length > 0 && vis.every((v) => m.selected.includes(v));
        m.selected = all ? m.selected.filter((v) => !vis.includes(v)) : [...new Set([...m.selected, ...vis])]; return true;
      }
      if (action === '1412-rt-m-clear-selection') { m.selected = []; return true; }
      if (action === '1412-rt-m-delete-selected') {
        const values = manualVisible(state).filter((v) => m.selected.includes(v));
        if (values.length) m.confirmDeleteAll = { values };
        return true;
      }
      if (action === '1412-rt-m-add') {
        const veto = T.disabledByUser(state.tunnel, p, 'rule');
        if (veto && !m.editList) { m.error = veto.message; return true; }
        if (m.editList) {
          const plan = previewRules(p.manualRules[m.tab], m.tab, m.input, true);
          if (plan.issue) { m.error = plan.issue; return true; }
          const previous = p.manualRules[m.tab];
          const added = plan.next.filter((v) => !previous.includes(v));
          const removed = previous.filter((v) => !plan.next.includes(v));
          if (veto && added.length) { m.error = veto.message; return true; }
          if (!added.length && !removed.length) { m.editList = false; m.input = ''; return true; }
          m.replacement = { next: plan.next, added, removed };
          return true;
        }
        const typed = String(m.input || '').split(/[\r\n,;]+/).map((x) => x.trim()).filter(Boolean);
        if (!typed.length) { m.error = 'Введите правила в поле «Новые правила».'; return true; }
        const bad = typed.filter((v) => !normalizeRule(m.tab, v));
        if (bad.length) { m.error = 'Неверный ввод: ' + bad.slice(0, 3).join(', ') + '.'; return true; }
        const arr = p.manualRules[m.tab];
        const next = [...new Set([...arr, ...typed.map((v) => normalizeRule(m.tab, v))])];
        if (next.length === arr.length) { m.input = ''; m.error = 'Такие правила уже есть.'; return true; }
        stageRoutingEdit(state, p.id, (work) => {
          work.tunnel.profiles.find((x) => x.id === p.id).manualRules[m.tab] = next;
        }, () => { m.input = ''; m.error = ''; });
        return true;
      }
      if (action === '1412-rt-m-processes') { if (m.tab !== 'apps') return true; m.picker = { selected: [] }; return true; }
      if (action === '1412-rt-m-pick-cancel') { m.picker = null; return true; }
      if (action === '1412-rt-m-file-open') { m.fileDialog = { files: ['game-client.exe', 'custom-tool.exe'] }; return true; }
      if (action === '1412-rt-m-file-cancel') { m.fileDialog = null; return true; }
      if (action === '1412-rt-m-pick-add' || action === '1412-rt-m-file-add') {
        const selected = action === '1412-rt-m-pick-add' ? m.picker?.selected || [] : [el.dataset.file];
        m.picker = null;
        m.fileDialog = null;
        const veto = T.disabledByUser(state.tunnel, p, 'rule');
        if (veto) { m.error = veto.message; return true; }
        const current = p.manualRules.apps;
        const next = [...new Set([...current, ...selected.map((value) => normalizeRule('apps', value)).filter(Boolean)])];
        if (next.length !== current.length) {
          stageRoutingEdit(state, p.id, (work) => {
            work.tunnel.profiles.find((profile) => profile.id === p.id).manualRules.apps = next;
          }, () => { m.error = ''; });
        }
        return true;
      }
      if (action === '1412-rt-m-menu') { m.menuOpen = !m.menuOpen; return true; }
      if (action === '1412-rt-m-edit-list') { m.editList = true; m.menuOpen = false; m.input = p.manualRules[m.tab].join('\n'); m.error = ''; return true; }
      if (action === '1412-rt-m-edit-cancel') { m.editList = false; m.input = ''; m.error = ''; m.replacement = null; return true; }
      if (action === '1412-rt-m-replace-cancel') { m.replacement = null; return true; }
      if (action === '1412-rt-m-replace-confirm') {
        if (!m.replacement || !m.editList) return true;
        const value = m.replacement.next;
        m.replacement = null;
        stageRoutingEdit(state, p.id, (work) => {
          work.tunnel.profiles.find((x) => x.id === p.id).manualRules[m.tab] = value;
        }, () => { m.editList = false; m.input = ''; m.error = ''; m.selected = []; });
        return true;
      }
      if (action === '1412-rt-m-delete-all') { if (p.manualRules[m.tab].length) m.confirmDeleteAll = { values: [...p.manualRules[m.tab]] }; m.menuOpen = false; return true; }
      if (action === '1412-rt-m-cancel-delete-all') { m.confirmDeleteAll = false; return true; }
      if (action === '1412-rt-m-confirm-delete-all') {
        if (!m.confirmDeleteAll) return true;
        p.manualRules[m.tab] = p.manualRules[m.tab].filter((v) => !m.confirmDeleteAll.values.includes(v));
        p.manualRuleCount = count(p.manualRules);
        m.selected = []; m.confirmDeleteAll = false; manualChanged(state, p); return true;
      }
      if (action === '1412-rt-m-transfer-open') {
        const seen = new Map();
        for (const otherProfile of state.tunnel.profiles) { if (otherProfile.id === p.id) continue; for (const v of (otherProfile.manualRules[m.tab] || [])) if (!seen.has(v.toLowerCase())) seen.set(v.toLowerCase(), v); }
        m.transfer = { values: [...seen.values()].sort(), selected: [], search: '', confirm: false }; return true;
      }
      if (action === '1412-rt-m-transfer-close') { m.transfer = null; return true; }
      if (action === '1412-rt-m-transfer-found') {
        const a = m.transfer; if (!a) return true; const q = a.search.trim().toLowerCase(); const vis = a.values.filter((v) => v.toLowerCase().includes(q));
        const all = vis.length > 0 && vis.every((v) => a.selected.includes(v));
        a.selected = all ? a.selected.filter((v) => !vis.includes(v)) : [...new Set([...a.selected, ...vis])]; return true;
      }
      if (action === '1412-rt-m-transfer-add') {
        if (m.transfer && m.transfer.selected.length) m.transfer.confirm = true;
        return true;
      }
      if (action === '1412-rt-m-transfer-confirm') {
        const veto = T.disabledByUser(state.tunnel, p, 'rule');
        if (veto) { m.transfer = null; m.error = veto.message; return true; }
        const a = m.transfer;
        if (!a || !a.confirm || !a.selected.length) return true;
        const moved = new Set(a.selected.map((v) => normalizeRule(m.tab, v)).filter(Boolean));
        const target = new Set(p.manualRules[m.tab].map((v) => normalizeRule(m.tab, v) || v));
        let changed = false;
        for (const other of state.tunnel.profiles) {
          if (other.id === p.id || !other.manualRules) continue;
          const previous = other.manualRules[m.tab] || [];
          const remaining = previous.filter((v) => !moved.has(normalizeRule(m.tab, v)));
          if (previous.length === remaining.length) continue;
          other.manualRules[m.tab] = remaining;
          other.manualRuleCount = count(other.manualRules);
          changed = true;
        }
        for (const value of moved) {
          if (target.has(value)) continue;
          p.manualRules[m.tab].push(value);
          changed = true;
        }
        p.manualRuleCount = count(p.manualRules);
        m.transfer = null; if (changed) { manualChanged(state, p); m.error = ''; } return true;
      }
      return false;
    }
    if (!e) return false;
    if (action === '1412-rt-tab') { if (!e.inputMode && tabs.includes(el.dataset.tab)) { e.tab = el.dataset.tab; e.selected = []; e.search = ''; } return true; }
    if (action === '1412-rt-choose-apps') {
      if (e.tab !== 'apps') return true;
      r.picker = { selected: [], search: '', tab: 'running', files: [], browsing: false }; return true;
    }
    if (action === '1412-rt-picker-add') {
      if (!r.picker || !r.picker.selected.length || e.apps.length + r.picker.selected.length > 10000) return true;
      const added = setEditorValues(state, r.picker.selected, 'apps');
      r.picker = null; e.error = added ? '' : 'Выберите приложения из списка.'; return true;
    }
    if (r.picker && action === '1412-rt-picker-tab') { r.picker.tab = el.dataset.tab; return true; }
    if (r.picker && action === '1412-rt-picker-select-visible') {
      const values = pickerItems(state).filter((row) => !row.existing).map((row) => row.app);
      const all = values.every((app) => r.picker.selected.includes(app));
      r.picker.selected = all ? r.picker.selected.filter((app) => !values.includes(app)) : [...new Set([...r.picker.selected, ...values])];
      return true;
    }
    if (r.picker && action === '1412-rt-picker-reset') { r.picker.selected = []; return true; }
    if (r.picker && action === '1412-rt-picker-browse') { r.picker.browsing = true; return true; }
    if (r.picker && action === '1412-rt-picker-cancel-browse') { r.picker.browsing = false; return true; }
    if (r.picker && action === '1412-rt-picker-file' && r.picker.browsing) {
      const value = el.dataset.file;
      if (!['game-client.exe', 'custom-tool.exe'].includes(value)) return true;
      r.picker.files = [...new Set([...r.picker.files, value])];
      r.picker.tab = 'files'; r.picker.search = ''; r.picker.browsing = false;
      if (!e.apps.some((app) => app.toLowerCase() === value)) r.picker.selected = [...new Set([...r.picker.selected, value])];
      return true;
    }
    if (action === '1412-rt-picker-close') { r.picker = null; return true; }
    if (action === '1412-rt-input') { e.inputMode = true; e.bulkMode = 'append'; e.bulkText = ''; e.error = ''; return true; }
    if (action === '1412-rt-bulk-apply') {
      const preview = bulkPreview(state);
      if (!e.inputMode || !preview.canApply) return true;
      e[e.tab] = preview.next;
      e.inputMode = false; e.selected = []; e.search = ''; e.error = ''; return true;
    }
    if (action === '1412-rt-bulk-cancel') { e.inputMode = false; e.error = ''; return true; }
    if (action === '1412-rt-clear') { if (e[e.tab].length) e.confirm = 'clear'; return true; }
    if (action === '1412-rt-confirm-cancel') { e.confirm = null; return true; }
    if (action === '1412-rt-confirm-apply') {
      if (e.confirm === 'discard') closeEditor(state);
      else if (e.confirm === 'clear') { e[e.tab] = []; e.selected = []; e.search = ''; e.error = ''; e.confirm = null; }
      return true;
    }
    if (action === '1412-rt-remove-selected') {
      const set = new Set(e.selected.map(Number));
      e[e.tab] = e[e.tab].filter((_, i) => !set.has(i)); e.selected = []; e.dirty = true; return true;
    }
    if (action === '1412-rt-editor-reset-selection') { e.selected = []; return true; }
    if (action === '1412-rt-editor-delete-one') {
      const i = Number(el.dataset.index);
      if (!Number.isInteger(i) || i < 0 || i >= e[e.tab].length) return true;
      e[e.tab].splice(i, 1);
      e.selected = e.selected.map(Number).filter((index) => index !== i).map((index) => String(index > i ? index - 1 : index));
      return true;
    }
    if (action === '1412-rt-editor-save') {
      if (e.inputMode || e.confirm || !T.canInteractWithConfiguration(state.tunnel)) return true;
      if (!validateEditor(state)) return true;
      const id = e.isNew ? 'route-new-' + r.nextList : e.id;
      const name = e.name.trim();
      const previous = r.lists.find((list) => list.id === id);
      const metadata = previous && previous.name !== name ? [id, e.originalName, name] : null;
      if (previous && tabs.every((key) => JSON.stringify(previous[key]) === JSON.stringify(e[key]))) {
        if (metadata && !persistRuleListName(state, ...metadata)) return true;
        previous.name = name;
        markDirty(state);
        closeEditor(state);
        return true;
      }
      stageRoutingEdit(state, id, (work) => {
        let list = work.routes.lists.find((item) => item.id === id);
        if (!list) { list = { id, enabled: !!e.enabled, targetProfileId: e.targetProfileId || null }; work.routes.lists.push(list); }
        Object.assign(list, { name, apps: [...e.apps], domains: [...e.domains], ips: [...e.ips] });
      }, () => {
        if (e.isNew) r.nextList++;
        closeEditor(state);
        flash(state, 'Список сохранён в черновике.');
      }, null, metadata);
      return true;
    }
    if (action === '1412-rt-editor-cancel' || action === '1412-rt-editor-close') { requestEditorClose(state, action === '1412-rt-editor-close'); return true; }
    return false;
  }
  function handleKey(state, key) {
    const r = state && state.routes; if (!r || key !== 'Escape') return false;
    if (r.picker) { if (r.picker.browsing) r.picker.browsing = false; else r.picker = null; return true; }
    if (r.catalog) { r.catalog = null; return true; }
    if (r.conflictConfirm) { r.conflictConfirm = null; return true; }
    if (r.conflictDialog) { clearConflictDialog(r); return true; }
    if (r.assignmentConfirm) { r.assignmentConfirm = null; return true; }
    if (r.confirmDelete) { r.confirmDelete = null; return true; }
    if (r.manual && r.manual.picker) { r.manual.picker = null; return true; }
    if (r.manual && r.manual.fileDialog) { r.manual.fileDialog = null; return true; }
    if (r.manual && r.manual.confirmDeleteAll) { r.manual.confirmDeleteAll = false; return true; }
    if (r.manual && r.manual.replacement) { r.manual.replacement = null; return true; }
    if (r.manual && r.manual.transfer) { r.manual.transfer = null; return true; }
    if (r.editor) { if (r.editor.confirm) r.editor.confirm = null; else requestEditorClose(state); return true; }
    return false;
  }
  function apply(state) {
    const r = state.routes; if (!r) return;
    r.applied = clone(r.lists);
    r.dirty = false; r.externalDirty = false;
    syncToTunnel(state);
  }

  M.win1412routing = { create, count, labels, tabs, listAssignments, visibleLists, handleChange, handleAction, handleKey, apply, appCatalog, pickerItems, normalizeRule, syncToTunnel, recomputeDirty, conflicts, conflictState, conflictResolution, resolveConflicts, manualProfile, manualVisible, bulkPreview, editorItems };
})(typeof globalThis !== 'undefined' ? globalThis : this);
