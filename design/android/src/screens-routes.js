/* Routing: named lists, rule editors, catalog, simple/advanced routes, conflicts. */
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, model = M.model, esc = model.esc;
  const S = M.screens = M.screens || {}, ACT = M.actions = M.actions || {}, MR = M.modalRenderers = M.modalRenderers || {};
  const TYPES = { APPS: 'Приложения', IP: 'IP', DOMAINS: 'Домены' };
  const TAB_ORDER = ['APPS', 'DOMAINS', 'IP'];
  const tabKey = (t) => t === 'DOMAINS' ? 'domain' : t === 'IP' ? 'ip' : 'app';
  const labelOfType = (t) => TYPES[t] || t;
  const LISTS_UNAVAILABLE_NOTICE = 'Не удалось прочитать или применить списки. VPN использует сохранённые правила. Изменение маршрутов заблокировано, исходные списки сохранены.';
  const LISTS_UNAVAILABLE = 'Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений.';
  M.routeMessages = { unavailable: LISTS_UNAVAILABLE, unavailableNotice: LISTS_UNAVAILABLE_NOTICE };
  function routingBlocked() { if (!A.state.routingFault) return false; A.toast(LISTS_UNAVAILABLE); return true; }

  function routesKey(s) { return JSON.stringify({ a: Object.entries(s.assignments).sort(), i: s.ipv4Rules.map((r) => [r.profileId, r.expression]).sort(), d: s.domainRules.map((r) => [r.profileId, r.pattern]).sort() }); }
  function routingDraftDirty() {
    const s = A.state.settings, a = A.state.appliedSettings;
    const pick = (x) => JSON.stringify({ l: x.library, a: x.assignments, i: x.ipv4Rules, d: x.domainRules });
    return pick(s) !== pick(a);
  }
  function routingModePanel() {
    const s = A.state.settings, a = A.state.appliedSettings; if (!s.library) return '';
    const current = a.library && a.library.mode === 'LISTS' ? 'Правила из списков' : 'Обычные правила';
    const compiled = s.library.mode === 'LISTS';
    let label = current;
    if (routingDraftDirty()) {
      const next = compiled ? 'Правила из списков' : 'Обычные правила';
      label = 'Сейчас — ' + current + '\nЧерновик — ' + next + '\nНажмите «Применить изменения», чтобы сохранить черновик.';
    }
    return C.variantPanel(C.variantRow({ label: esc(label).replace(/\n/g, '<br>'), detail: esc(compiled ? 'Перейти к обычным правилам' : 'Вернуться к спискам'), act: 'switchRoutingMode', disabled: A.ui.applying }));
  }
  function renderCompiledRoutes() {
    const s = A.state.settings, lib = s.library, profiles = model.routeProfiles(s);
    const visible = lib.lists.map((list) => ({ list, profile: profiles.find((p) => lib.assignments[p.id] && lib.assignments[p.id][list.id] === true) })).filter((x) => x.profile);
    if (!visible.length) {
      const reason = !lib.lists.length ? 'Библиотека списков пуста.' : 'Нет включённых списков для доступных серверов.';
      return '<div class="fs14">' + esc(reason + ' Чтобы вернуть обычные правила, нажмите «Перейти к обычным правилам», затем «Применить изменения».') + '</div>';
    }
    return visible.map(({ list, profile }) => '<div class="variant-panel"><div class="pad12 stack gap4"><div class="fs16 medium">' + esc(list.name + ' · ' + profile.name + (!profile.enabled || profile.requiresInvitation ? ' · неактивен' : '')) + '</div>' + [...list.apps, ...list.domains, ...list.ips].map((v) => '<div class="fs14">' + esc(v) + '</div>').join('') + '</div></div>').join('');
  }
  function renderUnavailableRoutes() {
    const s = A.state.settings;
    let h = C.header('Маршрутизация', { settings: true }) + S.updateNotice();
    h += '<button type="button" class="textbtn" style="align-self:flex-start" data-act="simpleBackToLists">← Назад к маршрутам</button>';
    h += '<div class="error-text fs14">' + esc(LISTS_UNAVAILABLE_NOTICE) + '</div>';
    h += routeStatusRow();
    const savedRules = [...Object.keys(s.assignments || {}), ...(s.domainRules || []).map((r) => r.pattern), ...(s.ipv4Rules || []).map((r) => r.expression)];
    if (savedRules.length) h += '<div class="stack gap4">' + savedRules.map((v) => '<div class="fs14 break">' + esc(v) + '</div>').join('') + '</div>';
    return '<div class="stack" style="height:100%;min-height:0;padding:12px 15px;gap:10px">' + h + '</div>';
  }
  function profileName(id) { const p = A.state.settings.profiles.find((x) => x.id === id); return p ? p.name : ''; }
  function ownersState(s, list) {
    const out = [];
    s.library.lists.forEach(() => {});
    const linked = Object.entries(s.library.assignments).filter(([, links]) => links[list.id] === true);
    linked.forEach(([sid]) => { const p = s.profiles.find((x) => x.id === sid); if (p) out.push((p.enabled ? 'активно' : 'отключено')); });
    if (!out.length) return 'Без назначения';
    return linked.map(([sid]) => { const p = s.profiles.find((x) => x.id === sid); return (p ? p.name + ' · ' : '') + (p && p.enabled ? 'активно' : 'отключено'); }).join('\n');
  }
  function switchMode(mode) {
    const s = A.state.settings, old = s.library.mode, next = old === 'LISTS' ? 'ORDINARY' : 'LISTS';
    A.ui.listConfirm = { message: 'Сменить набор правил в черновике? Для сохранения нажмите «Применить изменения».', label: 'Сменить', kind: 'mode', mode: next };
  }
  function proposedConflicts(library) { return model.routePlan({ ...A.state.settings, library }).conflicts; }
  function openResolve(listId, target, proposedLibrary) {
    const s = A.state.settings, list = s.library.lists.find((l) => l.id === listId), labels = model.serverLabels(s.profiles);
    const conflicts = proposedConflicts(proposedLibrary);
    const targetP = s.profiles.find((p) => p.id === target);
    const others = [...new Set(conflicts.flatMap((line) => s.profiles.filter((p) => line.includes(labels[p.id]) && p.id !== target).map((p) => p.id)))];
    const alternatives = s.profiles.filter((p) => !p.hiddenFromRoutes && !p.requiresInvitation && p.id !== target).map((p) => ({ id: p.id, label: labels[p.id] }));
    const trimmed = trimConflicts(proposedLibrary, listId, target);
    A.ui.resolve = { step: 'main', listId, target, conflicts, targetName: labels[target] || '', listName: list ? list.name : '', library: proposedLibrary, alternatives, otherIds: others, trimmed, previewLines: [], destination: '', error: '' };
  }
  function trimConflicts(library, listId, target) {
    const s = A.state.settings, lib = model.clone(library), list = lib.lists.find((l) => l.id === listId); if (!list) return null;
    const owners = model.routePlan({ ...s, library: lib });
    // Remove packages owned by another active profile.
    list.apps = list.apps.filter((a) => { const ownersIds = new Set(); s.profiles.forEach((p) => { if (p.id !== target && model.activeLists({ ...s, library: lib }, p).some((l) => l.apps.includes(a))) ownersIds.add(p.id); }); return ownersIds.size === 0; });
    list.domains = list.domains.filter((d) => { let clash = false; s.profiles.forEach((p) => { if (p.id !== target && model.activeLists({ ...s, library: lib }, p).some((l) => l.domains.some((x) => model.domainOverlap(x, d)))) clash = true; }); return !clash; });
    list.ips = list.ips.filter((ip) => { const a = model.parseIPv4(ip); if (!a) return false; let clash = false; s.profiles.forEach((p) => { if (p.id !== target) model.activeLists({ ...s, library: lib }, p).forEach((l) => l.ips.forEach((x) => { const b = model.parseIPv4(x); if (b && a.first <= b.last && b.first <= a.last) clash = true; })); }); return !clash; });
    const remaining = proposedConflicts(lib);
    if (remaining.length || list.apps.length > 1000 || list.domains.length > 1000 || list.ips.length > 1000) return null;
    return lib;
  }
  function activateNamed(listId, targetId, forceTrue = true) {
    const s = A.state.settings, lib = model.clone(s.library), list = lib.lists.find((l) => l.id === listId); if (!list) return false;
    const previous = [];
    Object.entries(lib.assignments).forEach(([sid, links]) => { if (sid !== targetId && links[listId] === true) { links[listId] = false; const p = s.profiles.find((x) => x.id === sid); if (p) previous.push(p); } });
    lib.assignments[targetId] = lib.assignments[targetId] || {}; lib.assignments[targetId][listId] = true;
    const proposed = { ...s, library: lib };
    if (model.routePlan(proposed).conflicts.length) { openResolve(listId, targetId, lib); return true; }
    if (previous.length) {
      const labels = model.serverLabels(s.profiles), target = s.profiles.find((p) => p.id === targetId);
      let msg = '«' + list.name + '»\n';
      if (previous.length === 1) msg += labels[previous[0].id] + ' → ' + labels[targetId] + '\n';
      else msg += labels[previous[0].id] + ' → ' + labels[targetId] + '\n' + previous.slice(1).map((p) => 'На сервере «' + labels[p.id] + '» список останется выключенным.').join('\n') + '\n';
      msg += target && !target.enabled ? 'Сервер останется выключенным.' : 'Список будет активен.';
      A.ui.listConfirm = { message: msg, label: 'Перенести', kind: 'library', library: lib };
    } else commitLibrary(lib);
    return true;
  }
  function commitLibrary(lib, after) {
    if (routingBlocked()) return;
    const s = A.state.settings; const beforeHas = model.hasRoutingRules(s, A.state.flags.directAvailable);
    const previous = model.clone(s);
    s.library = lib;
    try { A.reconcileActivation(); }
    catch (err) { A.state.settings = previous; A.toast(err.message); return; }
    A.persist();
    if (!beforeHas && model.hasRoutingRules(s, A.state.flags.directAvailable) && s.full.enabled) A.ui.splitPrompt = true;
    if (after) after();
  }
  function commitRoutesMode(mode) {
    if (routingBlocked()) return false;
    const s = A.state.settings, beforeHas = model.hasRoutingRules(s, A.state.flags.directAvailable);
    const candidate = model.clone(s.library); candidate.mode = mode;
    if (mode === 'LISTS') { const summary = model.listConflictSummary(s, candidate); if (summary) { A.toast(summary); return false; } }
    let next;
    try { next = model.switchRoutes(s, mode); } catch (err) { A.toast(String(err && err.message || err)); return false; }
    A.state.settings = next;
    try { A.reconcileActivation(); }
    catch (err) { A.state.settings = s; A.toast(err.message); return false; }
    A.persist();
    if (!beforeHas && model.hasRoutingRules(next, A.state.flags.directAvailable) && next.full.enabled) A.ui.splitPrompt = true;
    return true;
  }
  function openCatalog(beforeId) {
    const before = beforeId ? A.state.settings.library.lists.find((l) => l.id === beforeId) : null;
    const source = before ? before.source : A.state.ruleSource;
    const cat = { beforeId: beforeId || null, before: before ? model.clone(before) : null, source, search: '', query: '', page: 1, selected: before ? [before.remoteId] : [], loading: true, error: null, preview: !!before, batch: null, progress: 0 };
    A.ui.catalog = cat;
    if (before) {
      A.after(() => { if (A.ui.catalog !== cat) return; const item = catalogItemFor(before, source); if (!item) { cat.error = 'Список недоступен'; cat.loading = false; } else { cat.batch = makeCatalogBatch([item], true); cat.loading = false; } M.render(); }, 220);
    } else {
      A.after(() => { if (A.ui.catalog === cat) { cat.loading = false; M.render(); } }, 220);
    }
  }
  function catalogItemFor(before, source) {
    const byId = model.catalogItems.find((x) => x.id === before.remoteId);
    if (byId) return { ...byId, source };
    return model.catalogItems.find((x) => x.name === before.name) || { id: before.remoteId || 5002, name: before.name, author: 'MIGA · редакция', platformLabel: 'Android · Windows', version: before.version + 1, apps: before.apps, domains: before.domains, ips: before.ips, source };
  }
  function catalogRows() {
    const c = A.ui.catalog; if (!c) return [];
    const q = (c.query || '').toLowerCase();
    return model.catalogItems.filter((it) => !q || it.name.toLowerCase().includes(q) || it.apps.some((a) => a.toLowerCase().includes(q)) || it.domains.some((a) => a.toLowerCase().includes(q)));
  }
  function toRuleList(item, source, existing) {
    return { id: existing ? existing.id : model.uuid(900 + item.id), name: existing ? existing.name : item.name, apps: item.apps.slice(), domains: item.domains.slice(), ips: item.ips.slice(), source, remoteId: item.id, version: item.version };
  }
  function localCatalogCopy(item) { const s = A.state.settings; return s.library.lists.find((l) => l.source === A.ui.catalog.source && l.remoteId === item.id) || null; }
  function makeCatalogBatch(items, single) {
    const s = A.state.settings, src = A.ui.catalog.source, changes = [], updated = model.clone(s.library);
    items.forEach((item) => { const before = updated.lists.find((l) => l.source === src && l.remoteId === item.id) || null; const after = toRuleList(item, src, before || (single ? A.ui.catalog.before : null)); changes.push({ item, before, after, diff: catalogDiff(before, after) }); if (before) updated.lists = updated.lists.map((l) => l.id === before.id ? after : l); else updated.lists.push(after); });
    return { original: model.clone(s.library), updated, changes };
  }
  function catalogDiff(before, after) {
    const vals = (l) => [...l.apps.map((x) => 'Приложение · ' + x), ...l.domains.map((x) => 'Домен · ' + x), ...l.ips.map((x) => 'IP · ' + x)];
    const old = before ? new Set(vals(before)) : new Set(), nw = new Set(vals(after));
    return [...nw].filter((x) => !old.has(x)).map((x) => '+ ' + x).concat([...old].filter((x) => !nw.has(x)).map((x) => '− ' + x));
  }
  function catalogActionLabel(batch) { const a = batch.changes.filter((c) => !c.before).length, u = batch.changes.filter((c) => c.before && JSON.stringify(c.before) !== JSON.stringify(c.after)).length; return a === 0 ? 'Обновить (' + u + ')' : u === 0 ? 'Добавить (' + a + ')' : 'Добавить (' + a + ') и обновить (' + u + ')'; }
  function commitCatalog() {
    const c = A.ui.catalog, batch = c.batch; if (!batch) return false;
    const s = A.state.settings, beforeHas = model.hasRoutingRules(s, A.state.flags.directAvailable), proposedLib = batch.updated;
    const conflictsBefore = model.routePlan(s).conflicts.length, conflictsAfter = proposedConflicts(proposedLib).length;
    if (conflictsAfter > conflictsBefore) { c.error = 'Списки изменились. Повторите просмотр.'; return false; }
    c.batch=null; // avoid double click
    s.library = proposedLib; A.ui.catalog = null;
    if (!beforeHas && model.hasRoutingRules(s, A.state.flags.directAvailable) && s.full.enabled) A.ui.splitPrompt = true;
    return true;
  }

  // ----------------------------- RULE EDITOR ------------------------------
  function openRuleEditor(listId) {
    const s = A.state.settings, orig = listId ? s.library.lists.find((l) => l.id === listId) : null;
    const list = orig ? model.clone(orig) : { id: model.uuid(7000 + Math.floor(Math.random() * 900)), name: '', apps: [], domains: [], ips: [], source: '', remoteId: 0, version: 0 };
    A.ui.ruleDraft = { id: list.id, originalId: listId || null, name: list.name, apps: list.apps.slice(), domains: list.domains.slice(), ips: list.ips.slice(), source: list.source, remoteId: list.remoteId, version: list.version, tab: 0, query: '', selected: [], picking: false, pickQuery: '', picked: [], raw: null, replace: false, clear: false, discard: false, error: '', saving: false, writeFailed: false };
  }
  function draftValues(d, tab) { return tab === 0 ? d.apps : tab === 1 ? d.domains : d.ips; }
  function draftFound(d, catalog, tab, picker) {
    const q = (picker ? d.pickQuery : d.query || '').trim().toLowerCase();
    const apps = Object.fromEntries(catalog.apps.map(([n, l]) => [n, l]));
    const base = picker ? catalog.apps.map(([n]) => n) : draftValues(d, tab);
    return base.filter((v) => !q || v.toLowerCase().includes(q) || tab === 0 && (apps[v] || '').toLowerCase().includes(q));
  }
  function rawPreview(d, tab) {
    const current = draftValues(d, tab), rawLines = String(d.raw || '').split(/\r?\n/), lines = rawLines.map((x) => x.trim()).filter(Boolean), invalid = [], parsed = [];
    lines.forEach((x, i) => { let vals = tab === 0 ? x.split(',').map((a) => a.trim()).filter(Boolean) : [x]; if (tab === 0) vals.forEach((v) => { if (!/^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)+$/.test(v)) invalid.push(i + 1); else parsed.push(v); }); else if (tab === 1) { const parts = x.split(/[,;]/).map((a) => a.trim()).filter(Boolean); parts.forEach((v) => { if (!model.validDomainPattern(v)) invalid.push(i + 1); else parsed.push(model.normDomain(v)); }); } else { const parts = x.split(/[,;]/).map((a) => a.trim()).filter(Boolean); parts.forEach((v) => { if (!model.validIpRule(v)) invalid.push(i + 1); else parsed.push(model.canonicalIp(v)); }); } });
    const uniq = [...new Set(parsed)]; const next = d.replace ? uniq : [...new Set(current.concat(uniq))]; const removed = d.replace ? current.filter((v) => !uniq.includes(v)).length : 0; const added = next.length - current.length;
    const repeats = lines.length - invalid.length - (d.replace ? uniq.filter((v) => !current.includes(v)).length : added) ;
    return { errors: invalid.length > 0 || next.length > 1000, invalid: [...new Set(invalid)], added, removed, next, repeats };
  }
  function ruleEditorStatus() { const s = A.state.settings, d = A.ui.ruleDraft, orig = d.originalId ? s.library.lists.find((l) => l.id === d.originalId) : null; const owners = orig ? ownersState(s, orig).replace(/ · активно/g, ' · активен').replace(/ · отключено/g, ' · отключён') : 'Без назначения'; return (d.source ? 'Каталог · v' + d.version : 'Локальный') + ' · ' + owners; }
  function usageByApp() { const s = A.state.settings, owners = {}, d = A.ui.ruleDraft; s.library.lists.forEach((l) => { if (d && l.id === d.originalId) return; l.apps.forEach((a) => { (owners[a] = owners[a] || []).push(l.name + ' · ' + (l.id in (s.library.assignments || {}) ? 'активен' : 'без назначения')); }); }); return owners; }
  function renderRuleEditor() {
    const d = A.ui.ruleDraft, s = A.state.settings, catalog = A.state.catalog; if (!d) return '';
    const lists = A.state.settings.library.mode === 'LISTS' ? 'Ручные правила приостановлены' : A.state.settings.library.mode === 'ORDINARY' ? 'Списки выключены · назначения сохранены' : 'Ручные правила и списки';
    let h = '<div class="rule-window"><div class="rule-stack"><div class="rule-header"><div class="rule-mode-row"><button type="button" class="rule-mode-btn selected">Списки</button><button type="button" class="rule-mode-btn" data-act="ruleEditorManual" ' + (s.routeProfiles && s.profiles.some((p) => !p.hiddenFromRoutes) ? '' : 'disabled') + '>Вручную</button></div><div class="rule-mode-note">' + lists + '</div></div>' + C.divider;
    h += '<div class="rule-name-row"><div class="grow"><input class="rule-name-input" aria-label="Название списка" value="' + esc(d.name) + '" data-bind="ui.ruleDraft.name" data-live="1" data-action="ruleNameInput" data-focus="rule-name" placeholder="Название списка"><div class="rule-muted">' + esc(ruleEditorStatus()) + '</div></div><button type="button" class="rule-iconbtn" aria-label="Изменить название" data-act="ruleFocusName">' + C.icon('edit', 19) + '</button></div>' + C.divider;
    const counts = [d.apps.length, d.domains.length, d.ips.length];
    h += '<div class="rule-tabs">' + ['Приложения', 'Домены', 'IP'].map((t, i) => '<button type="button" class="rule-tab ' + (d.tab === i ? 'selected' : '') + '" data-act="ruleTab" data-index="' + i + '" ' + (d.raw != null ? 'disabled' : '') + '>' + t + ' <span class="rule-count">' + counts[i] + '</span></button>').join('') + '</div>' + C.divider;
    if (d.raw != null) {
      const pv = rawPreview(d, d.tab), examples = ['com.example.messenger\norg.example.chat', 'example.org\n*.example.org', '192.0.2.1\n192.0.2.0/24'][d.tab];
      h += '<div class="scroll"><div class="stack" style="min-height:100%"><div class="rule-header"><div class="rule-name-row"><div class="grow"><div class="rule-bigtitle" style="text-align:left">' + esc(d.name || 'Новый список') + '</div><div class="rule-muted">' + esc(ruleEditorStatus()) + '</div></div></div><div class="rule-muted" style="padding:0 10px 6px">' + esc(lists) + '</div></div>' +
        '<div class="rule-method" style="padding:6px 10px"><button type="button" class="rule-action" style="width:100%;justify-content:space-between" data-act="ruleRawToggleMethods">' + (d.replace ? 'Заменить существующие' : 'Добавить к существующим') + ' <span class="chev"></span></button>' + (d.rawMethods ? '<div class="rule-pop-body" style="padding:4px 0"><button type="button" class="rule-action flat" data-act="ruleRawMethod" data-replace="0">Добавить к существующим</button><button type="button" class="rule-action flat" data-act="ruleRawMethod" data-replace="1">Заменить существующие</button></div>' : '') + '<div class="rule-muted" style="padding:8px 4px">Например, ' + esc(examples.replace(/\n/g, ', ')) + '</div><div class="rule-bulk-box"><textarea aria-label="Правила" data-bind="ui.ruleDraft.raw" data-live="1" data-action="ruleRawInput" data-focus="rule-raw" placeholder="' + esc(examples) + '">' + esc(d.raw) + '</textarea></div><div class="stack gap4" style="padding:8px 4px"><div class="bold">Добавится ' + pv.added + ' · удалится ' + pv.removed + '</div><div class="rule-muted">Итого ' + pv.next.length + ' из 1000 · Повторов ' + Math.max(0, pv.repeats) + '</div>' + (pv.invalid.length ? '<div class="rule-error">Проверьте строки ' + pv.invalid.join(', ') + '</div>' : pv.next.length > 1000 ? '<div class="rule-error">Превышен лимит на ' + (pv.next.length - 1000) + '</div>' : '') + '</div></div></div>' + C.divider + '<div class="rule-footer"><button type="button" class="rule-action flat" data-act="ruleCancel">Отмена</button><button type="button" class="rule-action tint" data-act="ruleRawApply" ' + (pv.errors || !String(d.raw || '').trim() ? 'disabled' : '') + '>Применить</button></div>';
      return h + '</div></div>';
    }
    const found = draftFound(d, catalog, d.tab, false), existing = new Set(draftValues(d, d.tab)), avail = found, usage = usageByApp(), apps = Object.fromEntries(catalog.apps.map(([n, l]) => [n, l]));
    h += '<div class="rule-tools"><div class="rule-search">' + C.icon('search', 19) + '<input aria-label="Поиск в списке" placeholder="Поиск в списке" value="' + esc(d.query || '') + '" data-bind="ui.ruleDraft.query" data-live="1" data-action="ruleQuery" data-focus="rule-query"></div><div class="rule-action-row">' + (d.tab === 0 ? '<button type="button" class="rule-action tint" data-act="ruleOpenPicker">' + C.icon('plus', 19) + 'Выбрать…</button>' : '') + '<button type="button" class="rule-action" data-act="ruleOpenBulk">' + C.icon('edit', 18) + (d.tab === 0 ? 'Ввести' : 'Ввести правила') + '</button><button type="button" class="rule-action flat" data-act="ruleAskClear" ' + (found.length ? '' : 'disabled') + '>Очистить</button></div></div>';
    const checked = d.selected.filter((x) => avail.includes(x)); const allOn = avail.length > 0 && avail.every((x) => checked.includes(x)), some = checked.length > 0 && !allOn;
    h += '<div class="rule-selection"><button type="button" class="rule-action flat" data-act="ruleSelectAll" ' + (!avail.length ? 'disabled' : '') + '><span class="rule-checkbox ' + (allOn ? 'on' : some ? 'some' : '') + '">' + (allOn ? '✓' : some ? '–' : '') + '</span>Все (' + avail.length + ')</button>' + (checked.length ? '<span class="rule-selection-text grow">Выбрано ' + checked.length + '</span><button type="button" class="rule-iconbtn danger" aria-label="Удалить выбранные (' + checked.length + ')" data-act="ruleRemoveSelected">' + C.icon('trash', 19) + '</button>' : '') + '</div>' + C.divider;
    h += '<div class="scroll" style="flex:1">';
    if (!found.length) h += '<div class="rule-bigtitle" style="padding:36px 12px 6px">' + (d.query ? 'Ничего не найдено' : 'Пока нет правил') + '</div>' + (d.query ? '<div class="center"><button type="button" class="rule-action flat" data-act="ruleClearQuery">Сбросить поиск</button></div>' : '<div class="rule-muted center" style="padding:0 24px">' + (d.tab === 0 ? 'Выберите приложения или введите пакеты' : 'Введите правила вручную или вставьте список') + '</div>');
    found.forEach((value) => { const selected = checked.includes(value), isApp = d.tab === 0; h += '<div class="rule-row ' + (selected ? 'selected' : '') + '"><button type="button" class="rule-row-main" data-act="ruleToggleRow" data-value="' + esc(value) + '"><span class="rule-checkbox ' + (selected ? 'on' : '') + '">' + (selected ? '✓' : '') + '</span>' + (isApp ? C.appIcon(value, 30) : '') + '<span class="rule-row-text"><span class="name">' + esc(isApp ? (apps[value] || value) : value) + '</span>' + (isApp ? '<span class="sub">' + esc(value) + '</span>' : '') + '</span></button><button type="button" class="rule-iconbtn" aria-label="Удалить ' + esc(value) + '" data-act="ruleRemoveValue" data-value="' + esc(value) + '">' + C.icon('trash', 18) + '</button></div>'; });
    h += '</div>' + C.divider + '<div class="rule-footer"><button type="button" class="rule-action flat" data-act="ruleCancel">Отмена</button><button type="button" class="rule-action tint" data-act="ruleSave">Сохранить</button></div>';
    if (d.error) h += '<div class="rule-error" style="padding:4px 10px">' + esc(d.error) + '</div>';
    // overlay picker
    if (d.picking) {
      const pickFound = draftFound(d, catalog, 0, true), picks = d.picked.filter((x) => pickFound.includes(x)), allp = pickFound.length > 0 && pickFound.every((x) => picks.includes(x)), somep = picks.length > 0 && !allp;
      let p = '<div class="rule-window dim"><div class="rule-pop"><div class="rule-pop-header"><span class="grow">Выбор приложений</span>' + C.iconbtn('close', 'rulePickerClose', {}, { aria: 'Закрыть' }) + '</div><div class="rule-tools"><div class="rule-search">' + C.icon('search', 19) + '<input aria-label="Название или пакет" placeholder="Название или пакет" value="' + esc(d.pickQuery || '') + '" data-bind="ui.ruleDraft.pickQuery" data-live="1" data-action="rulePickQuery" data-focus="rule-pick-query"></div></div><div class="rule-selection"><button type="button" class="rule-action flat" data-act="rulePickSelectAll"><span class="rule-checkbox ' + (allp ? 'on' : somep ? 'some' : '') + '">' + (allp ? '✓' : somep ? '–' : '') + '</span>Все (' + pickFound.length + ')</button>' + (picks.length ? '<span class="rule-selection-text grow">Выбрано ' + picks.length + '</span><button type="button" class="rule-iconbtn danger" aria-label="Снять выделение" data-act="rulePickClear">' + C.icon('close', 19) + '</button>' : '') + '</div>';
      if (catalog.loading) p += '<div class="rule-muted pad10">Загрузка приложений…</div>'; if (catalog.error) p += '<div class="rule-error pad10">Не удалось получить приложения. Введите пакеты вручную.</div>';
      p += '<div class="rule-pop-body" style="padding:0">';
      pickFound.forEach((value) => { const selected = picks.includes(value), exists = existing.has(value), own = usage[value] || []; p += '<div class="rule-row ' + (selected ? 'selected' : '') + '"><button type="button" class="rule-row-main" data-act="rulePickToggle" data-value="' + esc(value) + '"><span class="rule-checkbox ' + (selected || exists ? 'on' : '') + '">' + (selected || exists ? '✓' : '') + '</span>' + C.appIcon(value, 30) + '<span class="rule-row-text"><span class="name">' + esc(apps[value] || value) + '</span>' + (apps[value] ? '<span class="sub">' + esc(value) + '</span>' : '') + (exists ? '<span class="good">Уже в списке</span>' : '') + own.map((o) => '<span class="rule-muted">' + esc(o) + '</span>').join('') + '</span></button></div>'; });
      p += '</div>' + C.divider + '<div class="rule-footer"><button type="button" class="rule-action flat" data-act="rulePickerClose">Отмена</button><button type="button" class="rule-action tint" data-act="rulePickerApply" ' + (!picks.length || d.apps.length + picks.length > 1000 ? 'disabled' : '') + '>Добавить ' + picks.length + '</button></div></div></div>';
      h += p;
    }
    if (d.clear || d.discard || d.writeFailed) {
      const caption = d.clear ? 'Очистить «' + labelOfType(d.tab === 0 ? 'APPS' : d.tab === 1 ? 'DOMAINS' : 'IP') + '»?' : d.discard ? 'Отменить изменения?' : 'Сбой записи';
      const text = d.clear ? 'Будут удалены все правила категории (' + draftValues(d, d.tab).length + '), включая скрытые поиском. Остальные вкладки и назначение сохранятся.' : d.discard ? 'Черновик будет удалён. Сохранённые списки останутся без изменений.' : esc(d.error || 'Не удалось сохранить список.') + '<br>Повторите попытку или вернитесь к редактированию.';
      h += '<div class="rule-window dim"><div class="rule-pop"><div class="rule-pop-header">' + esc(caption) + '</div><div class="rule-pop-body"><div>' + text + '</div></div>' + C.divider + '<div class="rule-footer"><button type="button" class="rule-action flat" data-act="rulePopupClose">Отмена</button><button type="button" class="rule-action ' + (d.writeFailed ? 'tint' : 'flat') + '" data-act="' + (d.clear ? 'ruleConfirmClear' : d.discard ? 'ruleConfirmDiscard' : 'ruleSave') + '">' + (d.clear ? 'Удалить все ' + draftValues(d, d.tab).length : d.discard ? 'Отбросить' : 'Повторить') + '</button></div></div></div>';
    }
    if (d.saving) h += '<div class="rule-window dim"><div class="rule-pop"><div class="rule-pop-body"><div class="rule-bigtitle">Сохранение…</div><div class="progress indeterminate"><i></i></div></div></div></div>';
    h += '</div></div>';
    return h;
  }
  function saveRuleEditor() {
    const d = A.ui.ruleDraft, s = A.state.settings; if (!d || d.saving) return;
    d.error = ''; const name = String(d.name || '').trim();
    if (!name || name.length > 100) { d.error = 'Укажите название списка'; return; }
    if (s.library.lists.some((l) => l.id !== d.originalId && l.name.toLowerCase() === name.toLowerCase())) { d.error = 'Такое название уже занято'; return; }
    let apps = [], domains = [], ips = [];
    for (const v of d.apps) { if (!/^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)+$/.test(v) || v.length > 255) { d.error = 'Проверьте имена пакетов Android'; return; } if (!apps.includes(v)) apps.push(v); }
    for (const v of d.domains) { if (!String(v).trim()) { d.error = 'Укажите домен'; return; } if (model.validDomainPattern(v)) { const n = model.normDomain(v); if (!domains.includes(n)) domains.push(n); } else { d.error = 'Укажите домен'; return; } }
    for (const v of d.ips) { if (!model.validIpRule(v)) { d.error = 'Проверьте IPv4/IPv6, CIDR или диапазон'; return; } const n = model.canonicalIp(v); if (!ips.includes(n)) ips.push(n); }
    const list = { id: d.id, name, apps, domains, ips, source: d.source, remoteId: d.remoteId, version: d.version };
    if (A.state.flags.ruleSaveFail) { A.state.flags.ruleSaveFail = false; d.saving = false; d.writeFailed = true; d.error = 'Не удалось сохранить список. Проверьте свободное место на устройстве.'; M.render(); return; }
    d.saving = true; M.render();
    const draftRef = d;
    A.after(() => {
      if (A.ui.ruleDraft !== draftRef) return;
      const st = A.state.settings; const beforeHas = model.hasRoutingRules(st, A.state.flags.directAvailable); const lib = model.clone(st.library);
      const saved = model.clone(A.state.savedSettings), savedList = saved.library.lists.find((l) => l.id === list.id);
      if (savedList && savedList.name !== name) { savedList.name = name; A.saveBaseline(saved); }
      if (lib.lists.some((l) => l.id === list.id)) lib.lists = lib.lists.map((l) => l.id === list.id ? list : l); else lib.lists.push(list);
      const previous = model.clone(st); st.library = lib;
      try { A.reconcileActivation(); }
      catch (err) { A.state.settings = previous; d.saving = false; d.error = err.message; M.render(); return; }
      A.ui.ruleDraft = null; A.ui.catalog = null; if (!d.originalId) { A.ui.routeQuery = ''; A.ui.listsFilter = 'all'; }
      if (!beforeHas && model.hasRoutingRules(st, A.state.flags.directAvailable) && st.full.enabled) A.ui.splitPrompt = true;
      A.persist(); M.render();
    }, 260);
  }

  // ---------------------------- RULE LISTS PAGE ---------------------------
  function filtersMap() { const s = A.state.settings, labels = model.serverLabels(s.profiles); return [{ id: 'all', label: 'Все списки' }, { id: 'assigned', label: 'С назначением' }, { id: 'free', label: 'Без назначения' }, ...model.routeProfiles(s).map((p) => ({ id: p.id, label: labels[p.id] }))]; }
  function renderListsScreen() {
    const s = A.state.settings, lib = s.library, profiles = model.routeProfiles(s), labels = model.serverLabels(s.profiles), filters = filtersMap();
    const selected = filters.some((f) => f.id === A.ui.listsFilter) ? A.ui.listsFilter : 'all';
    const plan = model.routePlan(s), rows = model.routingRows(s);
    const q = String(A.ui.routeQuery || '').toLowerCase();
    const matched = rows.filter((row) => { const f = selected; const included = f === 'all' ? true : f === 'assigned' ? !!row.server : f === 'free' ? !row.server : !!row.server && row.server.id === f; const text = [row.list.name, ...row.list.apps, ...row.list.domains, ...row.list.ips].map((x) => x.toLowerCase()); return included && (!q || text.some((x) => x.includes(q))); });
    const visible = A.state.prefs.hideDisabled ? matched.filter((row) => !(row.server && !row.active)) : matched;
    const hiddenCount = matched.length - visible.length;
    let h = C.header('Маршрутизация', { settings: true }) + S.updateNotice();
    if (s.full.enabled) h += '<div class="fs14">Полный режим приостанавливает правила до возврата в раздельный режим.</div>';
    if (lib.mode) {
      h += '<div class="fs14">' + (lib.mode === 'LISTS' ? 'Правила из списков. Ручные правила сохранены.' : 'Обычные правила. Привязки списков сохранены и приостановлены.') + '</div>';
      h += C.textbtn(lib.mode === 'LISTS' ? 'Перейти к обычным правилам' : 'Вернуться к спискам', 'switchRulesMode', {}, { disabled: A.ui.applying });
    }
    if (!profiles.length) h += '<div class="routes-empty-intro"><div class="compose-body">Добавьте сервер, чтобы назначить списки.</div><div class="intrinsic-button">' + C.btn('Добавить подключение', 'addConnection', {}, { cls: 'filled', disabled: A.ui.applying }) + '</div></div>';
    if (!A.state.flags.directAvailable) h += '<div class="fs14">В этой сборке доступны только правила приложений</div>';
    const activeFilter = filters.find((f) => f.id === selected);
    h += '<div class="routes-list-controls"><div class="row route-search-row"><div class="grow ' + (A.ui.routeQuery ? 'has-value' : '') + '">' + C.tf('Название или правило', A.ui.routeQuery || '', 'ui.routeQuery', { live: true, id: 'route-search', focus: 'route-search' }) + '</div>' + C.iconbtn('filter', 'openRouteFilter', {}, { aria: 'Фильтр списков' }) + '</div>';
    if (selected !== 'all') h += '<button type="button" class="chip selected" data-act="clearRouteFilter">' + esc(activeFilter.label) + ' ×</button>';
    h += '<div class="split-row route-hide-disabled"><span class="split-label compose-body">' + (hiddenCount > 0 ? 'Скрыть отключённые · ' + hiddenCount : 'Скрыть отключённые') + '</span>' + C.switchHtml(!!A.state.prefs.hideDisabled, 'toggleHideDisabled', {}, { aria: 'Скрыть отключённые' }) + '</div>';
    h += '<div class="row wrap gap8">' + C.btn('＋ Создать', 'openNewList', {}, { cls: 'outlined', disabled: A.ui.applying }) + C.btn('Из каталога…', 'openCatalogBrowse', {}, { cls: 'filled', disabled: A.ui.applying }) + '</div>';
    if (plan.conflicts.length) h += '<div class="error-text fs14">Конфликты маршрутов · ' + plan.conflicts.length + '</div><div class="fs14">' + esc(plan.conflicts[0]) + '</div>' + C.textbtn('Показать конфликты', 'showConflicts');
    if (!visible.length) h += '<div class="compose-body">Ничего не найдено</div><div class="intrinsic-button">' + C.textbtn('Сбросить фильтры', 'resetRouteFilters') + '</div>';
    h += '</div>';
    rows.length; // keep parity with the source's matched/visible filter model
    if (visible.length) {
      visible.forEach((row) => {
        const server = row.server, list = row.list;
        const title = server ? (row.manual ? list.name : list.name + ' · ' + (labels[server.id] || server.name)) : list.name;
        const canToggle = !A.ui.applying && (!row.manual || lib.mode == null);
        let card = '<div class="row" style="min-height:48px;padding:0 12px"><div class="grow stack"><div class="fs16 medium">' + esc(row.manual ? 'Ручной список' : list.name) + (server ? ' · ' + esc(labels[server.id] || server.name) : '') + '</div><div class="fs12 muted">' + (row.manual ? 'Ручной' : list.source ? 'Каталог · v' + list.version : 'На устройстве') + ' · Правил ' + model.listCount(list) + '</div>' + (server && !server.enabled ? '<div class="fs12 muted">Сервер выключен</div>' : '') + '</div>' + (server ? C.switchHtml(row.active, 'toggleRoutingRow', { key: row.list.id + '/' + server.id + '/' + (row.manual ? 'm' : 'n') }, { disabled: !canToggle, aria: 'Активность · ' + title }) : '') + '</div>';
        card += '<div class="row" style="padding-left:12px;padding-right:4px">';
        if (row.manual) card += '<div class="grow fs14">' + esc(labels[server.id] || server.name) + '</div>';
        else {
          const availableServers = profiles.filter((p) => p.id === (server ? server.id : '') || !(lib.assignments[p.id] && Object.prototype.hasOwnProperty.call(lib.assignments[p.id], list.id)));
          const canAssign = !A.ui.applying && (!!server || availableServers.length > 0);
          card += '<button type="button" class="grow row gap4" style="border:0;background:transparent;min-height:44px;padding:0;color:var(--primary);text-align:left" data-act="openRoutingPicker" data-key="' + esc(row.list.id + '/' + (server ? server.id : '')) + '" ' + (!canAssign ? 'disabled' : '') + '><span class="fs14" style="color:var(--primary);font-weight:500">' + esc(server ? labels[server.id] : 'Назначить сервер') + '</span>' + C.icon('chevron', 18) + '</button>';
        }
        if (list.source) card += C.iconbtn('refresh', 'updateListFromCatalog', { id: list.id }, { disabled: A.ui.applying, aria: 'Обновить список · ' + title, size: 21 });
        card += C.iconbtn('edit', 'editRoutingRow', { key: row.list.id + '/' + (server ? server.id : '') }, { disabled: A.ui.applying, aria: (row.manual ? 'Открыть · ' : 'Изменить список · ') + title, size: 21 });
        if (!row.manual) card += C.iconbtn('trash', 'deleteList', { id: list.id }, { disabled: A.ui.applying, aria: 'Удалить список «' + title + '» с устройства', size: 21, cls: 'danger' });
        card += '</div>';
        h += C.variantPanel(card);
        if (lib.dormantIpv6 && lib.dormantIpv6[list.id]) h += '<div class="fs12 muted pad12">IPv6 из прежней версии сохранены без активации · ' + esc(lib.dormantIpv6[list.id].join(', ')) + '</div>';
      });
    }
    return '<div class="scroll"><div class="page-pad" style="gap:8px">' + h + '</div></div>';
  }

  function routeStatusRow() {
    const s = A.state.settings, applied = A.state.appliedSettings, fullMode = applied.full.enabled;
    let h = '';
    if (fullMode) h += '<div class="fs14">Правила действуют в раздельном режиме.</div>';
    if (model.tunnelOn(A.state.status.phase) && applied && routesKey(s) !== routesKey(applied)) h += '<div class="fs14 primary">Есть неприменённые маршруты.</div>';
    return h;
  }
  function simpleState() {
    const key = (A.ui.routeProfile || 'all') + ':' + (A.ui.simple.type || 'APPS');
    if (!A.ui.simple.key || A.ui.simple.key !== key) A.ui.simple = { key, type: A.ui.simple.type || 'APPS', query: '', selected: [], managing: false, adding: false, addQuery: '', picks: [], manualInput: false, input: '', moving: false, moveQuery: '', movePicks: [], remove: null, error: '', menuOpen: false, transfer: null, pickerOpen: false, busy: false };
    return A.ui.simple;
  }
  function renderSimpleRoutes(prefix) {
    const s = A.state.settings, ss = simpleState(), type = ss.type || 'APPS', chosen = A.ui.routeProfileChosen ? A.ui.routeProfile : (model.primaryProfile(s)?.id || model.routeProfiles(s)[0]?.id || null), profile = chosen ? s.profiles.find((p) => p.id === chosen) : null, locked = A.ui.applying;
    if (!s.profiles.length) return '<div class="scroll"><div class="page-pad">' + C.header('Маршрутизация', { settings: true }) + '<div class="fs14">Сначала добавьте сервер</div></div></div>';
    const names = model.serverLabels(s.profiles), appsMap = Object.fromEntries(A.state.catalog.apps.map(([n, l]) => [n, l]));
    let h = prefix != null ? prefix + routeStatusRow() : C.header('Маршрутизация', { settings: true }) + S.updateNotice() + '<button type="button" class="textbtn" style="align-self:flex-start" data-act="simpleBackToLists">← Назад к маршрутам</button>' + routeStatusRow() + routingModePanel();
    const filters = '<div class="stack gap4">' + routeStatusRow() + '<div class="fs14 medium">Сервер</div><button type="button" class="variant-panel" style="border:1px solid var(--outline-variant);background:var(--surface-variant);display:block;text-align:left;padding:0;width:100%" data-act="openSimpleProfilePicker"><span class="variant-row"><span class="grow fs16">' + esc(profile ? profile.name : 'Все серверы') + '</span></span></button>' + '<div class="tabrow" style="margin:2px 0">' + (A.state.flags.directAvailable ? TAB_ORDER : ['APPS']).map((t) => '<button type="button" class="tab ' + (type === t ? 'selected' : '') + '" data-act="simpleType" data-type="' + t + '">' + (t === 'APPS' ? 'Приложения' : t === 'IP' ? 'IP' : 'Домены') + '</button>').join('') + '</div></div>';
    const profileTab = type;
    const own = !profile ? [] : profileTab === 'APPS' ? Object.keys(s.assignments).filter((a) => s.assignments[a] === profile.id) : profileTab === 'IP' ? s.ipv4Rules.filter((r) => r.profileId === profile.id).map((r) => r.expression) : s.domainRules.filter((r) => r.profileId === profile.id).map((r) => r.pattern);
    const label = (value) => profileTab === 'APPS' && appsMap[value] ? appsMap[value] + ' · ' + value : value;
    const fromOther = !profile ? {} : profileTab === 'APPS' ? Object.fromEntries(Object.entries(s.assignments).filter(([, owner]) => owner !== profile.id)) : profileTab === 'IP' ? Object.fromEntries(s.ipv4Rules.filter((r) => r.profileId !== profile.id).map((r) => [r.expression, r.profileId])) : Object.fromEntries(s.domainRules.filter((r) => r.profileId !== profile.id).map((r) => [r.pattern, r.profileId]));
    if (!profile) {
      const rules = profileTab === 'APPS' ? Object.entries(s.assignments).map(([name, id]) => ({ id, value: name })) : profileTab === 'IP' ? s.ipv4Rules.map((r) => ({ id: r.profileId, value: r.expression })) : s.domainRules.map((r) => ({ id: r.profileId, value: r.pattern }));
      const q = (ss.query || '').toLowerCase(); const vis = rules.filter((x) => !q || x.value.toLowerCase().includes(q) || profileTab === 'APPS' && (appsMap[x.value] || '').toLowerCase().includes(q) || (names[x.id] || '').toLowerCase().includes(q));
      h += '<div class="stack gap8">' + filters + C.btn(profileTab === 'APPS' ? 'Добавить приложения' : 'Добавить правило', 'simpleAddFromAll', {}, { cls: 'variant-btn', disabled: locked });
      if (rules.length) h += C.tf('Поиск по списку', ss.query || '', 'ui.simple.query', { live: true, id: 'simple-all-query' });
      if (!vis.length) h += '<div class="fs14">' + (q ? 'Совпадений нет.' : 'Правил пока нет.') + '</div>';
      vis.forEach((it) => { if (!names[it.id]) return; h += C.variantPanel('<button type="button" class="variant-row" data-act="simpleOpenProfile" data-id="' + esc(it.id) + '" style="min-height:48px;padding:8px 12px">' + (profileTab === 'APPS' ? C.appIcon(it.value, 32) : '') + '<span class="grow stack"><span class="fs14">' + esc(profileTab === 'APPS' ? (appsMap[it.value] || it.value) : it.value) + '</span><span class="fs12 muted">' + esc(names[it.id]) + '</span></span><span class="vr-chev">›</span></button>'); });
      if (rules.length) h += '<div class="fs14 muted">Чтобы выбрать и удалить правила, откройте сервер.</div>';
      h += '<div class="stack" style="align-items:flex-start"><button type="button" class="textbtn" data-act="simpleAdvanced">Расширенные настройки</button>' + (A.state.appliedSettings.full.enabled ? '<button type="button" class="textbtn" data-act="simpleToTunnel">К настройке режима в Туннеле</button>' : '') + '</div></div>';
      return '<div class="scroll"><div class="page-pad" style="gap:6px">' + h + '</div></div>';
    }
    ss.busy = ss.busy || false;
    const q = (ss.query || '').trim().toLowerCase(); const visible = [...new Set(own)].filter((v) => label(v).toLowerCase().includes(q)); const checked = (ss.selected || []).filter((v) => visible.includes(v));
    h += '<div class="scroll"><div class="stack gap6" style="padding-bottom:2px">';
    h += filters;
    if (own.length && ss.managing) h += '<div class="stack gap4">' + C.tf('Поиск по списку', ss.query || '', 'ui.simple.query', { live: true, id: 'simple-query' }) + '<div class="row wrap gap4">' + C.textbtn(q ? 'Выбрать найденные (' + visible.length + ')' : 'Выбрать все', 'simpleSelectAll', {}, { disabled: visible.length <= checked.length }) + C.textbtn('Снять выделение', 'simpleSelectNone', {}, { disabled: !checked.length }) + '</div>' + C.textbtn('Удалить выбранные (' + checked.length + ')', 'simpleAskRemove', { mode: 'checked' }, { disabled: !checked.length || locked || ss.busy }) + C.textbtn('Удалить все правила этого типа (' + own.length + ')', 'simpleAskRemove', { mode: 'all' }, { disabled: !own.length || locked || ss.busy }) + '</div>';
    if (visible.length === 0) h += '<div class="fs14 muted">' + (q ? 'Правила не найдены' : 'Правил пока нет') + '</div>';
    visible.forEach((value) => { const che = checked.includes(value); h += '<div class="stack"><button type="button" class="option-row" style="min-height:48px" data-act="simpleToggleSelect" data-value="' + esc(value) + '">' + (ss.managing ? C.checkboxHtml(che, 'noop') : '') + (profileTab === 'APPS' ? C.appIcon(value, 32) : '') + '<span class="grow fs14">' + esc(label(value)) + '</span></button>' + C.divider + '</div>'; });
    if (ss.error && !ss.adding && !ss.manualInput && !ss.remove) h += '<div class="error-text fs14">' + esc(ss.error) + '</div>';
    h += '</div></div>';
    h += '<div class="row gap6" style="padding-bottom:2px;position:relative"><button type="button" class="btn outlined grow" data-act="simpleOpenAdd" ' + (locked || ss.busy ? 'disabled' : '') + '>Добавить правило</button><button type="button" class="iconbtn" aria-label="Действия с правилами" data-act="simpleMoreMenu">' + C.icon('more', 24) + '</button>';
    if (ss.menuOpen) h += '<div class="menu-pop" style="right:0;bottom:46px;top:auto;min-width:230px;z-index:70"><button type="button" class="menu-item" data-act="simpleToggleManaging" ' + (!own.length ? 'disabled' : '') + '>' + (ss.managing ? 'Скрыть управление списком' : 'Управление списком') + '</button><button type="button" class="menu-item" data-act="simpleOpenMoving" ' + (!Object.keys(fromOther).length || locked || ss.busy ? 'disabled' : '') + '>Перенести с другого сервера…</button><button type="button" class="menu-item" data-act="simpleAdvanced">Расширенные настройки</button>' + (A.state.appliedSettings.full.enabled ? '<button type="button" class="menu-item" data-act="simpleToTunnel">К настройке режима в Туннеле</button>' : '') + '</div>';
    h += '</div>';
    // manual input modal
    if (ss.manualInput) {
      const hint = profileTab === 'APPS' ? 'Имена пакетов Android' : profileTab === 'DOMAINS' ? 'Домены или *.example.org' : 'IPv4/IPv6, CIDR или диапазоны';
      h += C.dialog('Добавить правило', C.tf(hint, ss.input || '', 'ui.simple.input', { live: true, action: 'simpleInputChanged', multiline: true, rows: 3, support: 'По одному в строке или через запятую', id: 'simple-input-field' }) + (ss.error ? '<div class="error-text fs14">' + esc(ss.error) + '</div>' : ''), C.textbtn('Отмена', 'simpleCloseAdd', {}, { disabled: ss.busy }) + C.textbtn('Добавить', 'simpleManualSubmit', {}, { disabled: locked || ss.busy || !(ss.input || '').trim() }), { cls: 'wide' });
    }
    if (ss.adding) {
      const filt = ss.addQuery || '', available = A.state.catalog.apps.map(([n]) => n).filter((n) => !own.includes(n) && label(n).toLowerCase().includes(filt.trim().toLowerCase())), picks = (ss.picks || []).filter((x) => available.includes(x));
      let b = C.tf('Поиск приложений', filt, 'ui.simple.addQuery', { live: true, action: 'simpleAddQueryChanged', id: 'simple-add-query' }) + '<div class="row wrap gap4">' + C.textbtn(filt.trim() ? 'Выбрать найденные (' + available.length + ')' : 'Выбрать все', 'simpleAddSelectAll', {}, { disabled: available.length <= picks.length }) + C.textbtn('Снять выделение', 'simpleAddSelectNone', {}, { disabled: !picks.length }) + '</div>';
      if (A.state.catalog.loading) b += '<div class="fs14">Загрузка приложений…</div>'; if (A.state.catalog.error) b += '<div class="fs14">Не удалось загрузить приложения</div>';
      b += C.textbtn('Ввести имя пакета вручную', 'simpleAddingToManual');
      b += '<div class="scroll" style="max-height:250px">' + available.map((v) => { const owner = s.profiles.find((p) => p.id === s.assignments[v]); const desc = label(v) + (owner ? ' · ' + owner.name : ''); return '<button type="button" class="option-row" data-act="simpleAddToggle" data-value="' + esc(v) + '">' + C.checkboxHtml(picks.includes(v), 'noop') + C.appIcon(v, 30) + '<span class="grow fs14" style="overflow-wrap:anywhere">' + esc(desc) + '</span></button>'; }).join('') + '</div>';
      if (ss.error) b += '<div class="error-text fs14">' + esc(ss.error) + '</div>';
      h += C.dialog('Добавить · ' + esc(profile.name), b, C.textbtn('Отмена', 'simpleCloseAdd', {}, { disabled: ss.busy }) + C.textbtn('Добавить (' + picks.length + ')', 'simpleAppsSubmit', {}, { disabled: !picks.length || locked || ss.busy }), { cls: 'wide' });
    }
    if (ss.moving) {
      const filt = (ss.moveQuery || '').trim().toLowerCase(); const avail = Object.keys(fromOther).filter((v) => (label(v) + ' · ' + (names[fromOther[v]] || '')).toLowerCase().includes(filt)); const picks = (ss.movePicks || []).filter((x) => avail.includes(x));
      let b = C.tf('Поиск правил', ss.moveQuery || '', 'ui.simple.moveQuery', { live: true, action: 'simpleMoveQueryChanged', id: 'simple-move-query' }) + '<div class="row wrap gap4">' + C.textbtn('Выбрать найденные (' + avail.length + ')', 'simpleMoveSelectAll', {}, { disabled: avail.length <= picks.length }) + C.textbtn('Снять выделение', 'simpleMoveSelectNone', {}, { disabled: !picks.length }) + '</div><div class="scroll" style="max-height:260px">';
      avail.forEach((v) => { b += '<button type="button" class="option-row" data-act="simpleMoveToggle" data-value="' + esc(v) + '">' + C.checkboxHtml(picks.includes(v), 'noop') + (type === 'APPS' ? C.appIcon(v, 30) : '') + '<span class="grow fs14">' + esc(label(v) + ' · ' + (names[fromOther[v]] || '')) + '</span></button>'; });
      b += '</div>';
      h += C.dialog('Перенести в «' + esc(profile.name) + '»', b, C.textbtn('Отмена', 'simpleCloseMove') + C.textbtn('Перенести (' + picks.length + ')', 'simpleMoveSubmit', {}, { disabled: !picks.length || locked || ss.busy }), { cls: 'wide' });
    }
    if (ss.remove) { const vals = ss.remove.values || []; h += C.dialog('Удалить правила (' + vals.length + ')?', '<div>' + esc(profile.name + ' · ' + labelOfType(type) + (ss.error ? '\n' + ss.error : '')) + '</div>', C.textbtn('Отмена', 'simpleCloseRemove', {}, { disabled: ss.busy }) + C.textbtn('Удалить', 'simpleRemoveConfirm', {}, { disabled: locked || ss.busy })); }
    if (ss.transfer) { const tr = ss.transfer; h += C.dialog('Перенести назначения?', '<div class="pre">' + esc(model.transferDescription(s, tr.transfers, profile.id)) + '</div>', C.textbtn('Отмена', 'simpleTransferCancel') + C.textbtn('Перенести', 'simpleTransferConfirm')); }
    return '<div class="page-pad" style="gap:6px;min-height:100%;height:100%;overflow:hidden">' + h.replace('<div class="scroll"><div class="stack gap6" style="padding-bottom:2px">', '<div class="scroll"><div class="stack gap6" style="padding-bottom:2px">') + '</div>';
  }

  // -------------------------- ADVANCED ROUTES -----------------------------
  function renderAdvancedRoutes(skipStatus) {
    const s = A.state.settings, locked = A.ui.applying, tab = A.state.flags.directAvailable ? (A.ui.routeTab || 'APPS') : 'APPS';
    let h = skipStatus ? '' : routeStatusRow();
    if (locked) h += '<div class="fs14 muted">Чтобы изменить настройки, остановите туннель.</div>';
    if (!A.state.flags.directAvailable) h += '<div class="fs14 muted">Правила IP и доменов недоступны: отсутствует нативная библиотека DIRECT</div>'; else h += '<div class="fs14 muted">Приоритет: приложение → IP → домен</div>';
    h += '<div class="tabrow">' + ['APPS', 'IP', 'DOMAINS'].map((t) => '<button type="button" class="tab ' + (tab === t ? 'selected' : '') + '" data-act="advancedTab" data-type="' + t + '" ' + (!A.state.flags.directAvailable && t !== 'APPS' ? 'disabled' : '') + '>' + (t === 'APPS' ? 'Приложения' : t === 'IP' ? 'IP' : 'Домены') + '</button>').join('') + '</div>';
    h += '<div class="variant-panel" style="flex:1;min-height:0;overflow:hidden;display:flex;flex-direction:column"><div class="scroll" style="padding:12px"><div class="stack gap12">';
    if (tab === 'APPS') {
      h += C.tf('Поиск по названию или package name', A.ui.routeSearch || '', 'ui.routeSearch', { live: true, id: 'advanced-search' });
      h += '<div class="row gap8"><button type="button" class="chip ' + (!A.ui.assignedOnly ? 'selected' : '') + '" data-act="setAssignedOnly" data-value="0">Все доступные</button><button type="button" class="chip ' + (A.ui.assignedOnly ? 'selected' : '') + '" data-act="setAssignedOnly" data-value="1">Назначенные</button></div>';
      if (A.state.catalog.loading) h += '<span class="spinner"></span><div class="fs14">Загрузка приложений…</div>';
      else if (A.state.catalog.error) h += '<div class="error-text fs14">Не удалось загрузить список приложений</div>' + C.textbtn('Повторить', 'retryAppsLoad');
      else {
        const apps = A.state.catalog.apps, visibleSet = new Set(apps.map(([n]) => n)); const routeIds = new Set(model.routeProfiles(s).map((p) => p.id)); const shownAssignments = Object.fromEntries(Object.entries(s.assignments).filter(([, v]) => routeIds.has(v)));
        const unavailable = Object.keys(shownAssignments).filter((k) => !visibleSet.has(k));
        const qq = (A.ui.routeSearch || '').toLowerCase(); const filtered = apps.filter(([name, label]) => (!A.ui.assignedOnly || name in shownAssignments) && (!qq || name.toLowerCase().includes(qq) || label.toLowerCase().includes(qq)));
        unavailable.forEach((name) => { h += '<div class="stack gap4"><div class="row gap12">' + C.appIcon(name, 40) + '<div class="fs14">Недоступно: ' + esc(name) + '</div></div>' + C.textbtn('Удалить назначение', 'advancedUnassign', { name }, { disabled: locked }) + '</div>'; });
        const sharedConf = sharedUidConflicts(s);
        filtered.forEach(([name, label]) => {
          const selectedId = shownAssignments[name] || null, selectedProfile = s.profiles.find((p) => p.id === selectedId);
          h += '<div class="stack gap8"><div class="row gap12">' + C.appIcon(name, 40) + '<div class="stack"><div class="fs16 medium">' + esc(label) + '</div><div class="fs14 muted">' + esc(name) + '</div></div></div>';
          if (sharedConf.has(name)) h += '<div class="error-text fs14">Эти приложения используют общий сетевой идентификатор. Назначьте один сервер.</div>';
          h += C.btn(selectedProfile ? selectedProfile.name : 'Не назначено', 'openAdvancedProfilePicker', { name }, { cls: 'outlined min-w0', disabled: locked }) + '</div>';
        });
      }
    } else if (tab === 'IP' || tab === 'DOMAINS') {
      if (tab === 'DOMAINS') h += '<div class="fs14 muted">Маска *.example.com включает example.com и поддомены. Для доменных маршрутов нужен наблюдаемый DNS.</div>';
      const list = tab === 'IP' ? s.ipv4Rules : s.domainRules, routeIds = new Set(model.routeProfiles(s).map((p) => p.id));
      list.filter((r) => routeIds.has(r.profileId)).forEach((rule) => { const exp = tab === 'IP' ? rule.expression : rule.pattern; h += '<div class="variant-panel"><div class="pad12"><div class="fs14">' + esc(exp + ' → ' + (profileName(rule.profileId) || '')) + '</div><div class="row">' + C.textbtn('Изменить', 'openEditRule', { type: tab, id: rule.id }, { disabled: locked }) + C.textbtn('Удалить', 'deleteAdvancedRule', { type: tab, id: rule.id }, { disabled: locked }) + '</div></div></div>'; });
      h += C.btn('Добавить правило', 'openEditRule', { type: tab, id: '' }, { cls: 'filled', disabled: locked });
    }
    h += '</div></div></div>';
    return h;
  }
  function sharedUidConflicts(s) {
    const uid = A.state.catalog.sharedUid || {}, byUid = {}; Object.keys(uid).forEach((p) => { (byUid[uid[p]] = byUid[uid[p]] || []).push(p); }); const out = new Set();
    Object.keys(s.assignments).forEach((name) => { const id = uid[name]; if (id == null) return; const same = byUid[id] || []; const owners = same.filter((p) => p in s.assignments && s.assignments[p] !== s.assignments[name]); if (owners.length) out.add(name); }); return out;
  }

  // ------------------------------- PAGE ------------------------------------
  S.routes = function () {
    const s = A.state.settings;
    if (!A.ui.manualOpen || model.routeProfiles(s).length === 0) return renderListsScreen();
    if (A.state.routingFault) return renderUnavailableRoutes();
    // Page-level layout has a fixed 15px horizontal / 12px vertical padding and a column of flex children.
    let h = C.header('Маршрутизация', { settings: true }) + S.updateNotice();
    h += '<button type="button" class="textbtn" style="align-self:flex-start" data-act="simpleBackToLists">← Назад к маршрутам</button>';
    if (s.library.mode === 'LISTS') {
      h += routeStatusRow() + routingModePanel() + renderCompiledRoutes();
      return '<div class="stack" style="height:100%;min-height:0;padding:12px 15px;gap:10px">' + h + '</div>';
    }
    if (A.ui.advanced) {
      h += routeStatusRow() + routingModePanel();
      h += '<div class="row"><button type="button" class="textbtn" data-act="simpleBackAdvanced">Вернуться к простому списку</button></div>';
      h += renderAdvancedRoutes(true);
      return '<div class="stack" style="height:100%;min-height:0;padding:12px 15px;gap:10px">' + h + '</div>';
    }
    return renderSimpleRoutes(h + routingModePanel());
  };
  S.ruleEditorMarkup = renderRuleEditor;
  A.openRuleEditor = openRuleEditor;
  A.openCatalog = openCatalog;

  // ------------------------------ ACTIONS ---------------------------------
  function enterRoutesImpl() { A.ui.page = 'routes'; if (!A.state.flags.directAvailable) A.ui.routeTab = 'APPS'; A.startCatalogLoad(); A.ui.manualOpen = !!A.ui.manualOpen; A.ui.serverMenu = null; A.ui.catalog = null; }
  ACT.goRoutes = enterRoutesImpl;
  A.enterRoutes = enterRoutesImpl;
  ACT.openRouteFilter = () => { A.ui.picker = { purpose: 'routeFilter', title: 'Показать списки', options: filtersMap(), current: A.ui.listsFilter, query: '' }; };
  ACT.clearRouteFilter = () => { A.ui.listsFilter = 'all'; };
  ACT.resetRouteFilters = () => { A.ui.routeQuery = ''; A.ui.listsFilter = 'all'; A.state.prefs.hideDisabled = false; };
  ACT.toggleHideDisabled = () => { A.state.prefs.hideDisabled = !A.state.prefs.hideDisabled; };
  ACT.showConflicts = () => { const c = model.routePlan(A.state.settings).conflicts; A.openModal({ kind: 'message', title: 'Конфликты маршрутов', text: c.join('\n') + '\n\nИзмените правила или отключите лишние назначения перед запуском раздельного режима.', confirmLabel: 'Закрыть' }); };
  ACT.switchRulesMode = () => { if (routingBlocked()) return; const lib = A.state.settings.library; if (!lib.mode) return; switchMode(lib.mode); };
  ACT.switchRoutingMode = () => {
    if (routingBlocked()) return;
    if (A.ui.applying) return;
    const lib = A.state.settings.library; if (!lib) return;
    commitRoutesMode(lib.mode === 'LISTS' ? 'ORDINARY' : 'LISTS');
  };
  ACT.openNewList = () => openRuleEditor(null);
  ACT.openCatalogBrowse = () => openCatalog(null);
  ACT.editRoutingRow = (d) => { const [listId, serverId] = String(d.key || '').split('/'); const row = model.routingRows(A.state.settings).find((r) => r.list.id === listId && (r.server ? r.server.id : '') === (serverId || '') && r.manual === (listId === serverId)); if (!row) return; if (row.manual) { A.ui.routeProfile = row.server.id; A.ui.routeProfileChosen = true; A.ui.manualOpen = true; A.ui.advanced = false; } else openRuleEditor(listId); };
  ACT.updateListFromCatalog = (d) => { if (routingBlocked()) return; openCatalog(d.id); };
  ACT.deleteList = (d) => { const l = A.state.settings.library.lists.find((x) => x.id === d.id); if (!l) return; const note = l.source ? ' Публикация в каталоге сохранится.' : ''; A.ui.listConfirm = { message: 'Удалить список «' + l.name + '» с устройства и снять его со всех серверов?' + note, label: 'Удалить', kind: 'delete', listId: l.id }; };
  ACT.openRoutingPicker = (d) => { if (routingBlocked()) return; const [listId, serverId] = String(d.key || '').split('/'); const s = A.state.settings, list = s.library.lists.find((l) => l.id === listId); if (!list) return; const labels = model.serverLabels(s.profiles), lib = s.library; const available = model.routeProfiles(s).filter((p) => p.id === serverId || !(lib.assignments[p.id] && Object.prototype.hasOwnProperty.call(lib.assignments[p.id], listId))); const options = [{ id: 'free', label: 'Без назначения' }, ...available.map((p) => ({ id: p.id, label: labels[p.id] || p.name }))]; A.ui.picker = { purpose: 'assignRouting', title: (list.name || '') + ' · Сервер', options, current: serverId || 'free', query: '', key: d.key, listId, canAddAnother: !!serverId && available.length > 1 }; };
  ACT.routingAddAnother = () => { const p = A.ui.picker; if (!p || p.purpose !== 'assignRouting' || p.adding || !p.canAddAnother) return; const s = A.state.settings; p.options = p.options.filter((x) => x.id !== 'free' && x.id !== p.current); p.adding = true; p.title = 'Ещё один сервер'; p.current = null; p.query = ''; };
  ACT.toggleRoutingRow = (d) => {
    if (routingBlocked()) return;
    const [listId, serverId, kind] = String(d.key).split('/'); const s = A.state.settings, lib = s.library, server = s.profiles.find((p) => p.id === serverId); if (!server) return;
    const row = model.routingRows(s).find((r) => r.list.id === listId && r.server && r.server.id === serverId && r.manual === (kind === 'm')); if (!row) return;
    if (row.active) { const next = model.clone(lib); if (row.manual) next.muted = next.muted.includes(serverId) ? next.muted : next.muted.concat(serverId); else { next.assignments[serverId] = next.assignments[serverId] || {}; next.assignments[serverId][listId] = false; } commitLibrary(next); }
    else { if (row.manual) { if (lib.mode === 'LISTS') return; const next = model.clone(lib); next.muted = next.muted.filter((x) => x !== serverId); commitLibrary(next); } else activateNamed(listId, serverId, true); }
  };
  ACT.openListConfirm = () => {};
  ACT.listConfirmRun = () => { const c = A.ui.listConfirm; if (!c) return; A.ui.listConfirm = null; if (c.kind === 'mode') commitRoutesMode(c.mode); else if (c.kind === 'library') commitLibrary(model.clone(c.library)); else if (c.kind === 'delete') { const next = model.clone(A.state.settings.library); next.lists = next.lists.filter((l) => l.id !== c.listId); Object.keys(next.assignments).forEach((sid) => { delete next.assignments[sid][c.listId]; if (!Object.keys(next.assignments[sid]).length) delete next.assignments[sid]; }); next.muted = next.muted.filter((x) => x !== c.listId); commitLibrary(next); } };
  ACT.listConfirmCancel = () => { A.ui.listConfirm = null; };

  // generic picker (also used by simple routes and advanced)
  ACT.pickOption = (d) => {
    const p = A.ui.picker; if (!p) return; const value = d.value == null ? '' : d.value; A.ui.picker = null;
    if (p.purpose === 'routeFilter') { A.ui.listsFilter = value; return; }
    if (p.purpose === 'assignRouting') {
      if (routingBlocked()) return;
      const s = A.state.settings, lib = model.clone(s.library), listId = p.listId;
      if (!p.adding) Object.keys(lib.assignments).forEach((sid) => { if (lib.assignments[sid] && listId in lib.assignments[sid]) { if (sid === value) return; delete lib.assignments[sid][listId]; if (!Object.keys(lib.assignments[sid]).length) delete lib.assignments[sid]; } });
      if (p.adding && value === 'free') return;
      if (value !== 'free') { if (!s.profiles.some((x) => x.id === value)) return; lib.assignments[value] = lib.assignments[value] || {}; const oldLink = lib.assignments[value][listId]; lib.assignments[value][listId] = true; }
      if (!s.full.enabled && proposedConflicts(lib).length && value !== 'free') { openResolve(listId, value, lib); return; }
      if (value !== 'free' && Object.entries(s.library.assignments).some(([sid, links]) => sid !== value && links[listId] === true)) showTransferConfirm(listId, value, lib); else commitLibrary(lib);
      return;
    }
    if (p.purpose === 'simpleProfile') { A.ui.routeProfile = value || null; A.ui.routeProfileChosen = true; A.ui.simple = { type: A.ui.simple.type || 'APPS' }; return; }
    if (p.purpose === 'advancedProfile') {
      const name = p.appName, target = value || null, s = A.state.settings;
      if (!target) { delete s.assignments[name]; return; }
      const transfers = model.ruleTransfers(s, 'APPS', new Set([name]), target); if (Object.keys(transfers).length) { A.openModal({ kind: 'ruleTransfer', transfers, target, type: 'APPS', values: [name], clearInput: false, source: 'advanced' }); return; }
      applyAssignment(name, target);
      return;
    }
    if (p.purpose === 'resolveCommon') { A.ui.resolve.destination = value; A.ui.resolve.step = 'select'; A.ui.resolve.selected = destinationPlan(value); return; }
    if (p.purpose === 'simpleAddTarget') { A.ui.routeProfileChosen = true; A.ui.routeProfile = value; A.ui.simple.type = A.ui.simple.type || 'APPS'; const st = simpleState(); st.adding = (st.type === 'APPS'); st.manualInput = (st.type !== 'APPS'); st.error = ''; return; }
  };
  function showTransferConfirm(listId, target, lib) {
    const s = A.state.settings, labels = model.serverLabels(s.profiles), list = s.library.lists.find((l) => l.id === listId); const previous = Object.entries(s.library.assignments).filter(([sid, links]) => sid !== target && links[listId] === true).map(([sid]) => s.profiles.find((p) => p.id === sid)).filter(Boolean);
    let msg = '«' + (list ? list.name : '') + '»\n' + (previous[0] ? labels[previous[0].id] : 'Без назначения') + ' → ' + (labels[target] || target) + '\n' + (list ? 'Список будет активен.' : '') + (previous.slice(1).map((p) => '\nНа сервере «' + labels[p.id] + '» список останется выключенным.').join(''));
    A.ui.listConfirm = { message: msg, label: 'Перенести', kind: 'library', library: lib };
  }

  // rule editor actions
  ACT.ruleEditorManual = () => { const p = model.routeProfiles(A.state.settings)[0]; if (!p) return; A.ui.ruleDraft = null; A.ui.routeProfile = p.id; A.ui.routeProfileChosen = true; A.ui.manualOpen = true; A.ui.advanced = false; A.ui.simple = { type: 'APPS' }; };
  ACT.ruleFocusName = () => { const el = document.querySelector('[data-focus="rule-name"]'); if (el) { el.focus(); el.select(); } };
  ACT.ruleTab = (d) => { const rd = A.ui.ruleDraft; if (!rd || rd.raw != null) return; rd.tab = Number(d.index); rd.query = ''; rd.selected = []; rd.error = ''; };
  ACT.ruleNameInput = () => { if (A.ui.ruleDraft) A.ui.ruleDraft.error = ''; };
  ACT.ruleQuery = () => { if (A.ui.ruleDraft) A.ui.ruleDraft.selected = []; };
  ACT.rulePickQuery = () => { if (A.ui.ruleDraft) A.ui.ruleDraft.picked = []; };
  ACT.ruleOpenPicker = () => { const d = A.ui.ruleDraft; if (!d || d.tab !== 0) return; d.picking = true; d.pickQuery = ''; d.picked = []; };
  ACT.rulePickerClose = () => { const d = A.ui.ruleDraft; if (d) { d.picking = false; d.picked = []; d.pickQuery = ''; } };
  ACT.rulePickSelectAll = () => { const d = A.ui.ruleDraft, found = draftFound(d, A.state.catalog, 0, true), picks = d.picked.filter((x) => found.includes(x)); d.picked = picks.length === found.length ? [] : found.slice(); };
  ACT.rulePickClear = () => { if (A.ui.ruleDraft) A.ui.ruleDraft.picked = []; };
  ACT.rulePickToggle = (d) => { const rd = A.ui.ruleDraft, v = d.value; if (!rd) return; if (rd.apps.includes(v)) return; const i = rd.picked.indexOf(v); if (i > -1) rd.picked.splice(i, 1); else rd.picked.push(v); };
  ACT.rulePickerApply = () => { const d = A.ui.ruleDraft; if (!d || !d.picked.length) return; d.apps = [...new Set(d.apps.concat(d.picked.filter((x) => !d.apps.includes(x))))]; d.picking = false; d.picked = []; d.pickQuery = ''; d.selected = []; d.error = ''; if (d.apps.length > 1000) d.error = 'Допустимо до 1000 приложений'; };
  ACT.ruleOpenBulk = () => { const d = A.ui.ruleDraft; if (!d) return; d.raw = ''; d.replace = false; d.rawMethods = false; d.selected = []; d.query = ''; };
  ACT.ruleRawInput = () => {};
  ACT.ruleRawToggleMethods = () => { if (A.ui.ruleDraft) A.ui.ruleDraft.rawMethods = !A.ui.ruleDraft.rawMethods; };
  ACT.ruleRawMethod = (d) => { if (A.ui.ruleDraft) { A.ui.ruleDraft.replace = d.replace === '1'; A.ui.ruleDraft.rawMethods = false; } };
  ACT.ruleRawApply = () => { const d = A.ui.ruleDraft; if (!d) return; const pv = rawPreview(d, d.tab); if (pv.errors || !String(d.raw || '').trim()) return; if (d.tab === 0) d.apps = pv.next; else if (d.tab === 1) d.domains = pv.next; else d.ips = pv.next; d.raw = null; d.replace = false; d.rawMethods = false; d.query = ''; d.selected = []; d.error = ''; };
  ACT.ruleSelectAll = () => { const d = A.ui.ruleDraft; if (!d) return; const found = draftFound(d, A.state.catalog, d.tab, false); d.selected = found.every((x) => d.selected.includes(x)) ? [] : found.slice(); };
  ACT.ruleToggleRow = (d) => { const rd = A.ui.ruleDraft, v = d.value; if (!rd) return; const i = rd.selected.indexOf(v); if (i > -1) rd.selected.splice(i, 1); else rd.selected.push(v); };
  ACT.ruleRemoveValue = (d) => { const rd = A.ui.ruleDraft, v = d.value; if (!rd) return; const key = rd.tab === 0 ? 'apps' : rd.tab === 1 ? 'domains' : 'ips'; rd[key] = rd[key].filter((x) => x !== v); rd.selected = rd.selected.filter((x) => x !== v); };
  ACT.ruleRemoveSelected = () => { const rd = A.ui.ruleDraft; if (!rd) return; const key = rd.tab === 0 ? 'apps' : rd.tab === 1 ? 'domains' : 'ips'; rd[key] = rd[key].filter((x) => !rd.selected.includes(x)); rd.selected = []; };
  ACT.ruleClearQuery = () => { if (A.ui.ruleDraft) { A.ui.ruleDraft.query = ''; A.ui.ruleDraft.selected = []; } };
  ACT.ruleAskClear = () => { if (A.ui.ruleDraft) A.ui.ruleDraft.clear = true; };
  ACT.ruleConfirmClear = () => { const rd = A.ui.ruleDraft; if (!rd) return; const key = rd.tab === 0 ? 'apps' : rd.tab === 1 ? 'domains' : 'ips'; rd[key] = []; rd.clear = false; rd.selected = []; };
  ACT.rulePopupClose = () => { if (A.ui.ruleDraft) { A.ui.ruleDraft.clear = false; A.ui.ruleDraft.discard = false; A.ui.ruleDraft.writeFailed = false; A.ui.ruleDraft.error = ''; } };
  ACT.ruleCancel = () => { const rd = A.ui.ruleDraft; if (!rd || rd.saving) return; if (rd.picking) { rd.picking = false; return; } if (rd.raw != null) { rd.raw = null; return; } const orig = A.state.settings.library.lists.find((l) => l.id === rd.originalId); const base = orig || { name: '', apps: [], domains: [], ips: [] }; if (rd.name !== base.name || JSON.stringify(rd.apps) !== JSON.stringify(base.apps) || JSON.stringify(rd.domains) !== JSON.stringify(base.domains) || JSON.stringify(rd.ips) !== JSON.stringify(base.ips)) rd.discard = true; else A.ui.ruleDraft = null; };
  ACT.ruleConfirmDiscard = () => { A.ui.ruleDraft = null; };
  ACT.ruleSave = () => { if (routingBlocked()) { const d = A.ui.ruleDraft; if (d) { d.error = LISTS_UNAVAILABLE; d.saving = false; } return; } saveRuleEditor(); };

  // simple routes actions
  ACT.simpleBackToLists = () => { A.ui.manualOpen = false; A.ui.advanced = false; };
  ACT.simpleBackAdvanced = () => { A.ui.advanced = false; };
  ACT.openSimpleProfilePicker = () => { const s = A.state.settings; A.ui.picker = { purpose: 'simpleProfile', title: 'Сервер', options: [{ id: '', label: 'Все серверы' }, ...s.profiles.map((p) => ({ id: p.id, label: p.name }))], current: A.ui.routeProfileChosen ? (A.ui.routeProfile || '') : '', query: '' }; };
  ACT.simpleType = (d) => { const ss = simpleState(); ss.type = d.type; A.ui.simple = { type: d.type }; };
  ACT.simpleAddFromAll = () => { const s = A.state.settings, ss = simpleState(); if (!s.profiles.length) return; const type = A.state.flags.directAvailable ? ss.type : 'APPS'; if (!s.profiles.length) return; A.ui.picker = { purpose: 'simpleAddTarget', title: 'Направить через', options: s.profiles.map((p) => ({ id: p.id, label: p.name })), current: '', query: '' }; };
  ACT.simpleOpenProfile = (d) => { A.ui.routeProfile = d.id; A.ui.routeProfileChosen = true; A.ui.simple = { type: A.ui.simple.type || 'APPS' }; };
  ACT.simpleAdvanced = () => { A.ui.advanced = true; };
  ACT.simpleToTunnel = () => { A.ui.page = 'tunnel'; };
  ACT.simpleToggleManaging = () => { const ss = simpleState(); ss.managing = !ss.managing; ss.menuOpen = false; if (!ss.managing) { ss.query = ''; ss.selected = []; } };
  ACT.simpleMoreMenu = () => { const ss = simpleState(); ss.menuOpen = !ss.menuOpen; };
  ACT.simpleToggleSelect = (d) => { const ss = simpleState(); if (!ss.managing) ss.managing = true; const i = ss.selected.indexOf(d.value); if (i > -1) ss.selected.splice(i, 1); else ss.selected.push(d.value); };
  ACT.simpleSelectAll = () => { const ss = simpleState(), s = A.state.settings, p = s.profiles.find((x) => x.id === A.ui.routeProfile); if (!p) return; const own = ss.type === 'APPS' ? Object.keys(s.assignments).filter((a) => s.assignments[a] === p.id) : ss.type === 'IP' ? s.ipv4Rules.filter((r) => r.profileId === p.id).map((r) => r.expression) : s.domainRules.filter((r) => r.profileId === p.id).map((r) => r.pattern); const finder = draftFinderSimple(own, ss.type, ss.query); ss.selected = finder; };
  function simpleFinderValues(ss) { const s = A.state.settings, p = s.profiles.find((x) => x.id === A.ui.routeProfile); if (!p) return []; const own = ss.type === 'APPS' ? Object.keys(s.assignments).filter((a) => s.assignments[a] === p.id) : ss.type === 'IP' ? s.ipv4Rules.filter((r) => r.profileId === p.id).map((r) => r.expression) : s.domainRules.filter((r) => r.profileId === p.id).map((r) => r.pattern); const q = (ss.query || '').toLowerCase(); const appsMap = Object.fromEntries(A.state.catalog.apps.map(([n, l]) => [n, l])); return [...new Set(own)].filter((v) => (ss.type === 'APPS' && appsMap[v] ? appsMap[v] + ' · ' + v : v).toLowerCase().includes(q)); }
  function draftFinderSimple(own, type, query) { const q = (query || '').toLowerCase(); const appsMap = Object.fromEntries(A.state.catalog.apps.map(([n, l]) => [n, l])); return [...new Set(own)].filter((v) => (type === 'APPS' && appsMap[v] ? appsMap[v] + ' · ' + v : v).toLowerCase().includes(q)); }
  ACT.simpleSelectNone = () => { simpleState().selected = []; };
  ACT.simpleAskRemove = (d) => { const ss = simpleState(); const own = simpleFinderValues({ ...ss, query: '' }); ss.remove = { values: d.mode === 'all' ? own : ss.selected.slice() }; ss.error = ''; };
  ACT.simpleCloseRemove = () => { simpleState().remove = null; };
  ACT.simpleRemoveConfirm = () => { const ss = simpleState(); if (!ss.remove) return; simpleWrite(ss.remove.values, false, false); };
  ACT.simpleOpenAdd = () => { const ss = simpleState(); ss.error = ''; if (ss.type === 'APPS') { ss.adding = true; ss.addQuery = ''; ss.picks = []; } else { ss.manualInput = true; ss.input = ''; } };
  ACT.simpleCloseAdd = () => { const ss = simpleState(); ss.adding = false; ss.manualInput = false; ss.error = ''; };
  ACT.simpleInputChanged = () => { const ss = simpleState(); ss.error = ''; };
  ACT.simpleManualSubmit = () => { const ss = simpleState(); const rows = [...new Set(String(ss.input || '').split(/[\n,;]/).map((x) => x.trim()).filter(Boolean))]; ss.error = ''; if (!rows.length) return; simpleSubmit(rows, true, true); };
  ACT.simpleAddQueryChanged = () => { simpleState().picks = []; };
  ACT.simpleAddSelectAll = () => { const ss = simpleState(), p = A.state.settings.profiles.find((x) => x.id === A.ui.routeProfile); if (!p) return; const own = Object.keys(A.state.settings.assignments).filter((a) => A.state.settings.assignments[a] === p.id); const filt = (ss.addQuery || '').toLowerCase(); const available = A.state.catalog.apps.map(([n]) => n).filter((n) => !own.includes(n) && ((A.state.catalog.apps.find(([x]) => x === n) || [])[1] || n).toLowerCase().includes(filt) || n.toLowerCase().includes(filt)); const picks = ss.picks.filter((x) => available.includes(x)); ss.picks = picks.length === available.length ? [] : available.slice(); };
  ACT.simpleAddSelectNone = () => { simpleState().picks = []; };
  ACT.simpleAddToggle = (d) => { const ss = simpleState(); const i = ss.picks.indexOf(d.value); if (i > -1) ss.picks.splice(i, 1); else ss.picks.push(d.value); };
  ACT.simpleAddingToManual = () => { const ss = simpleState(); ss.adding = false; ss.manualInput = true; ss.input = ''; ss.error = ''; };
  ACT.simpleAppsSubmit = () => { const ss = simpleState(); if (!ss.picks.length) return; simpleSubmit(ss.picks.slice(), true, false); };
  ACT.simpleOpenMoving = () => { const ss = simpleState(); ss.moving = true; ss.moveQuery = ''; ss.movePicks = []; ss.menuOpen = false; };
  ACT.simpleCloseMove = () => { simpleState().moving = false; };
  ACT.simpleMoveQueryChanged = () => {};
  ACT.simpleMoveSelectAll = () => { const s = A.state.settings, ss = simpleState(), p = s.profiles.find((x) => x.id === A.ui.routeProfile), type = ss.type; const fromOther = type === 'APPS' ? Object.fromEntries(Object.entries(s.assignments).filter(([, owner]) => owner !== (p ? p.id : ''))) : type === 'IP' ? Object.fromEntries(s.ipv4Rules.filter((r) => r.profileId !== (p ? p.id : '')).map((r) => [r.expression, r.profileId])) : Object.fromEntries(s.domainRules.filter((r) => r.profileId !== (p ? p.id : '')).map((r) => [r.pattern, r.profileId])); const q = (ss.moveQuery || '').toLowerCase(); const names = model.serverLabels(s.profiles); const appsMap = Object.fromEntries(A.state.catalog.apps.map(([n, l]) => [n, l])); const avail = Object.keys(fromOther).filter((v) => ((type === 'APPS' && appsMap[v] ? appsMap[v] + ' · ' + v : v) + ' · ' + (names[fromOther[v]] || '')).toLowerCase().includes(q)); const picks = ss.movePicks.filter((x) => avail.includes(x)); ss.movePicks = picks.length === avail.length ? [] : avail.slice(); };
  ACT.simpleMoveSelectNone = () => { simpleState().movePicks = []; };
  ACT.simpleMoveToggle = (d) => { const ss = simpleState(); const i = ss.movePicks.indexOf(d.value); if (i > -1) ss.movePicks.splice(i, 1); else ss.movePicks.push(d.value); };
  ACT.simpleMoveSubmit = () => { const ss = simpleState(); if (!ss.movePicks.length) return; ss.moving = false; simpleSubmit(ss.movePicks.slice(), true, false); };
  ACT.simpleTransferCancel = () => { simpleState().transfer = null; };
  ACT.simpleTransferConfirm = () => { const ss = simpleState(), tr = ss.transfer; if (!tr) return; ss.transfer = null; simpleWrite(tr.values, true, tr.clearInput, tr.transfers); };
  function simpleSubmit(values, add, clearInput) {
    const s = A.state.settings, ss = simpleState(), p = s.profiles.find((x) => x.id === A.ui.routeProfile); if (!p || !values.length) return;
    const type = A.state.flags.directAvailable ? ss.type : 'APPS'; ss.error = '';
    // Validate before transfer calculation.
    for (const v of values) { if (type === 'APPS' && !/^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)+$/.test(v)) { ss.error = 'Проверьте имена пакетов Android'; return; } if (type === 'IP' && !model.validIpRule(v)) { ss.error = 'Проверьте IPv4/IPv6, CIDR или диапазон'; return; } if (type === 'DOMAINS' && !model.validDomainPattern(v)) { ss.error = 'Укажите домен'; return; } }
    const transfers = add ? model.ruleTransfers(s, type, new Set(values), p.id) : {};
    if (Object.keys(transfers).length) { ss.transfer = { values: values.slice(), clearInput: !!clearInput, transfers }; return; }
    simpleWrite(values, add, clearInput, {});
  }
  function simpleWrite(values, add, clearInput, approved) {
    const s = A.state.settings, ss = simpleState(), p = s.profiles.find((x) => x.id === A.ui.routeProfile); if (!p) return; const type = A.state.flags.directAvailable ? ss.type : 'APPS'; const beforeHas = model.hasRoutingRules(s, A.state.flags.directAvailable);
    ss.busy = true;
    if (type === 'APPS') { values.forEach((v) => { const key = String(v).trim(); if (add) { Object.keys(approved).forEach((k) => { if (k === key && s.assignments[k] === approved[k]) delete s.assignments[k]; }); s.assignments[key] = p.id; } else delete s.assignments[key]; }); }
    else if (type === 'IP') { values.forEach((v) => { const can = model.canonicalIp(v); if (add) { const old = s.ipv4Rules.find((r) => r.expression === can); if (old) { if (old.profileId === p.id) return; s.ipv4Rules = s.ipv4Rules.filter((r) => r !== old); } s.ipv4Rules.push({ id: model.uuid(450 + Math.floor(Math.random() * 800)), profileId: p.id, expression: can }); } else s.ipv4Rules = s.ipv4Rules.filter((r) => r.expression !== can); }); }
    else values.forEach((v) => { const pat = model.normDomain(v); if (add) { const old = s.domainRules.find((r) => r.pattern === pat); if (old) { if (old.profileId === p.id) return; s.domainRules = s.domainRules.filter((r) => r !== old); } s.domainRules.push({ id: model.uuid(470 + Math.floor(Math.random() * 800)), profileId: p.id, pattern: pat }); } else s.domainRules = s.domainRules.filter((r) => r.pattern !== pat); });
    ss.busy = false; ss.adding = false; ss.manualInput = false; ss.remove = null; ss.selected = []; if (clearInput) { ss.input = ''; } ss.error = '';
    if (!beforeHas && model.hasRoutingRules(s, A.state.flags.directAvailable) && s.full.enabled) A.ui.splitPrompt = true;
    A.persist();
  }
  ACT.advancedTab = (d) => { A.ui.routeTab = d.type; };
  ACT.setAssignedOnly = (d) => { A.ui.assignedOnly = d.value === '1'; };
  ACT.retryAppsLoad = () => A.startCatalogLoad();
  function applyAssignment(name, target) { const s = A.state.settings, beforeHas = model.hasRoutingRules(s, A.state.flags.directAvailable); if (target) { Object.keys(s.assignments).forEach((k) => { if (k === name) delete s.assignments[k]; }); s.assignments[name] = target; } else delete s.assignments[name]; if (!beforeHas && model.hasRoutingRules(s, A.state.flags.directAvailable) && s.full.enabled) A.ui.splitPrompt = true; A.persist(); }
  ACT.advancedUnassign = (d) => { delete A.state.settings.assignments[d.name]; };
  ACT.openAdvancedProfilePicker = (d) => { const s = A.state.settings; A.ui.picker = { purpose: 'advancedProfile', appName: d.name, title: 'Сервер для ' + d.name, options: [{ id: '', label: 'Не назначено' }, ...s.profiles.map((p) => ({ id: p.id, label: p.name }))], current: s.assignments[d.name] || '', query: '' }; };
  ACT.openEditRule = (d) => { const type = d.type === 'DOMAINS' ? 'DOMAINS' : 'IP'; A.ui.editor = type === 'IP' ? 'IP' : 'DOMAIN'; A.ui.editingId = d.id || null; A.ui.editDraft = { expression: d.id ? (type === 'IP' ? (A.state.settings.ipv4Rules.find((r) => r.id === d.id)?.expression || '') : (A.state.settings.domainRules.find((r) => r.id === d.id)?.pattern || '')) : '', profileId: d.id ? (type === 'IP' ? A.state.settings.ipv4Rules.find((r) => r.id === d.id)?.profileId : A.state.settings.domainRules.find((r) => r.id === d.id)?.profileId) || A.state.settings.profiles[0]?.id : A.state.settings.profiles[0]?.id || null, error: '', attempted: false }; };
  ACT.deleteAdvancedRule = (d) => { const s = A.state.settings; if (d.type === 'IP') s.ipv4Rules = s.ipv4Rules.filter((r) => r.id !== d.id); else s.domainRules = s.domainRules.filter((r) => r.id !== d.id); };
  ACT.editIpSave = () => {
    const s = A.state.settings, d = A.ui.editDraft, kind = A.ui.editor; if (!d) return; d.attempted = true;
    if (kind === 'IP' && !model.validIpRule(d.expression)) { d.error = 'Проверьте IPv4/IPv6, CIDR или диапазон'; return; }
    if (kind === 'DOMAIN' && !String(d.expression || '').trim()) { d.error = 'Укажите домен'; return; }
    if (!d.profileId) { d.error = 'Выберите сервер'; return; }
    const type = kind === 'IP' ? 'IP' : 'DOMAINS', val = kind === 'IP' ? model.canonicalIp(d.expression) : model.normDomain(d.expression);
    const transfers = model.ruleTransfers(s, type, new Set([val]), d.profileId); if (Object.keys(transfers).length) { A.openModal({ kind: 'ruleTransfer', transfers, target: d.profileId, type, values: [val], clearInput: false, source: 'editIp' }); return; }
    saveIpDraft(val, d.profileId);
  };
  function saveIpDraft(val, profileId) { const s = A.state.settings, kind = A.ui.editor, id = A.ui.editingId; if (kind === 'IP') { if (id) { const r = s.ipv4Rules.find((x) => x.id === id); if (r) { r.expression = val; r.profileId = profileId; } } else { s.ipv4Rules.push({ id: model.uuid(450 + Math.floor(Math.random() * 800)), profileId, expression: val }); } } else { if (id) { const r = s.domainRules.find((x) => x.id === id); if (r) { r.pattern = val; r.profileId = profileId; } } else { s.domainRules.push({ id: model.uuid(470 + Math.floor(Math.random() * 800)), profileId, pattern: val }); } } A.ui.editor = 'NONE'; A.ui.editingId = null; A.ui.editDraft = null; A.closeModal(); }
  ACT.editDiscardStay = () => { A.closeModal(); };
  function editDirty() { const s = A.state.settings, d = A.ui.editDraft; if (!d) return false; const kind = A.ui.editor; const orig = A.ui.editingId ? (kind === 'IP' ? s.ipv4Rules.find((x) => x.id === A.ui.editingId) : s.domainRules.find((x) => x.id === A.ui.editingId)) : null; return d.expression !== (orig ? (kind === 'IP' ? orig.expression : orig.pattern) : '') || d.profileId !== (orig ? orig.profileId : s.profiles[0]?.id); }
  ACT.editClose = () => { if (editDirty()) A.openModal({ kind: 'editDiscard' }); else { A.ui.editor = 'NONE'; A.ui.editingId = null; A.ui.editDraft = null; } };
  ACT.editDiscardConfirm = () => { A.ui.editor = 'NONE'; A.ui.editingId = null; A.ui.editDraft = null; A.closeModal(); };

  S.editIpDomain = function () {
    const s = A.state.settings, d = A.ui.editDraft, kind = A.ui.editor, ip = kind === 'IP', title = ip ? 'IP-правило' : 'Доменное правило';
    if (!d) return '';
    let h = '<div class="scroll"><div class="page-pad" style="padding:20px;gap:16px"><div class="row gap4">' + C.iconbtn('back', 'editClose', {}, { aria: 'Назад' }) + '<div class="fs24">' + title + '</div></div>';
    if (A.ui.applying || model.editsLocked(A.state.status.phase)) h += '<div class="fs14">Чтобы изменить настройки, остановите туннель.</div>';
    h += C.tf(ip ? 'IPv4/IPv6, CIDR или диапазон' : 'Домен или *.example.com', d.expression, 'ui.editDraft.expression', { live: true, action: 'editIpInput', error: d.attempted && (ip ? !model.validIpRule(d.expression) : !String(d.expression || '').trim()), support: d.attempted && (ip ? !model.validIpRule(d.expression) : !String(d.expression || '').trim()) ? (ip ? 'Проверьте IPv4/IPv6, CIDR или диапазон' : 'Укажите домен') : null, id: 'edit-rule-expression' });
    if (!ip) h += '<div class="fs14">Маска *.example.com включает example.com и поддомены. Для доменных маршрутов нужен наблюдаемый DNS.</div>';
    h += '<div class="fs14">Сервер</div><div class="stack">' + s.profiles.map((p) => '<button type="button" class="option-row" data-act="editChooseProfile" data-id="' + esc(p.id) + '">' + C.radioHtml(d.profileId === p.id, 'noop') + '<span class="fs16">' + esc(p.name) + '</span></button>').join('') + '</div>';
    if (d.error) h += '<div class="error-text fs14">' + esc(d.error) + '</div>';
    h += C.btn('Сохранить', 'editIpSave', {}, { cls: 'filled lg', disabled: A.ui.applying || model.editsLocked(A.state.status.phase) }) + C.textbtn('Отмена', 'editClose');
    h += '</div></div>';
    return h;
  };
  ACT.editIpInput = () => { if (A.ui.editDraft) A.ui.editDraft.error = ''; };
  ACT.editChooseProfile = (d) => { if (A.ui.editDraft) A.ui.editDraft.profileId = d.id; };
  ACT.editDiscardConfirm = () => { A.ui.editor = 'NONE'; A.ui.editingId = null; A.ui.editDraft = null; A.closeModal(); };
  MR.editDiscard = () => C.dialog('Несохранённые изменения', '<div>Отменить правки?</div>', C.textbtn('Продолжить', 'editDiscardStay') + C.textbtn('Отменить правки', 'editDiscardConfirm'));

  // ------------------------- RULE TRANSFER MODAL --------------------------
  MR.ruleTransfer = () => { const m = A.ui.modal; if (!m) return ''; return C.dialog('Перенести назначения?', '<div class="pre">' + esc(model.transferDescription(A.state.settings, m.transfers, m.target)) + '</div>', C.textbtn('Отмена', 'ruleTransferCancel') + C.textbtn('Перенести', 'ruleTransferConfirm')); };
  MR.message = () => { const m = A.ui.modal || {}; return C.dialog(m.title || 'Сообщение', '<div class="pre">' + esc(m.text || '') + '</div>', C.textbtn(m.confirmLabel || 'Закрыть', 'closeModal'), { cls: 'wide' }); };
  ACT.ruleTransferCancel = () => { A.closeModal(); };
  ACT.ruleTransferConfirm = () => {
    const m = A.ui.modal, s = A.state.settings; A.closeModal(); if (!m) return;
    if (m.source === 'advanced') { Object.keys(m.transfers).forEach((k) => { if (s.assignments[k] === m.transfers[k]) delete s.assignments[k]; }); s.assignments[m.values[0]] = m.target; return; }
    if (m.source === 'editIp') { const val = m.values[0]; Object.keys(m.transfers).forEach((k) => { if (m.type === 'IP') s.ipv4Rules = s.ipv4Rules.filter((r) => !(r.expression === k && r.profileId === m.transfers[k])); else s.domainRules = s.domainRules.filter((r) => !(r.pattern === k && r.profileId === m.transfers[k])); }); saveIpDraft(val, m.target); return; }
    if (m.source === 'basic') { A.ui.modal = null; }
  };

  // --------------------------- CONFLICT RESOLUTION ------------------------
  function destinationPlan(value) {
    const r = A.ui.resolve, s = A.state.settings, lib = model.clone(r.library); const involved = new Set([r.listId]);
    r.otherIds.forEach((pid) => { Object.entries(lib.assignments[pid] || {}).forEach(([lid, on]) => { if (on) involved.add(lid); }); });
    const prevOwners = [];
    involved.forEach((lid) => { Object.entries(lib.assignments).forEach(([sid, links]) => { if (sid !== value && links[lid] === true) { links[lid] = false; prevOwners.push(sid); } }); });
    involved.forEach((lid) => { lib.assignments[value] = lib.assignments[value] || {}; lib.assignments[value][lid] = true; });
    return { library: lib, involved: [...involved], prevOwners: [...new Set(prevOwners)] };
  }
  S.resolveDialog = function () {
    const r = A.ui.resolve; if (!r) return '';
    if (r.step === 'main') {
      let b = '<div class="fs14">«' + esc(r.listName) + '» · ' + esc(r.targetName) + '</div>';
      r.conflicts.forEach((c) => { b += '<div class="fs14 bold" style="margin-top:4px">' + esc(c) + '</div>'; });
      b += '<div class="row wrap gap4"><button type="button" class="textbtn" data-act="resolveChooseDestination" ' + (!r.alternatives.length ? 'disabled' : '') + '>Выбрать общий сервер…</button><button type="button" class="textbtn" data-act="resolveTrimPreview" ' + (!r.trimmed ? 'disabled' : '') + '>Удалить пересечения из «' + esc(r.listName) + '»…</button></div>';
      if (!r.trimmed) b += '<div class="fs14">Автоматическое удаление не устраняет конфликт или превышает лимит правил.</div>';
      return C.dialog('Конфликт маршрутов', b, '<div class="row"><button type="button" class="textbtn" data-act="resolveCancel">Отмена</button></div>', { cls: 'wide' });
    }
    if (r.step === 'select') {
      let b = '<div class="fs14">Общий сервер · ' + esc((r.alternatives.find((a) => a.id === r.destination) || {}).label || '') + '</div><div class="fs14">Будут перенесены списки: ' + esc(r.selected.involved.length) + '.</div>' + r.selected.involved.map((lid) => '<div class="fs14">«' + esc((A.state.settings.library.lists.find((l) => l.id === lid) || {}).name || '') + '»</div>').join('') + '<div class="fs14">Прежние назначения на других серверах сохранятся выключенными.</div>';
      return C.dialog('Конфликт маршрутов', b, '<div class="row gap4"><button type="button" class="textbtn" data-act="resolveSelectBack">Назад</button><button type="button" class="textbtn" data-act="resolveCancel">Отмена</button></div>' + C.btn('Подтвердить перенос', 'resolveConfirmCommon', {}, { cls: 'filled' }), { cls: 'wide' });
    }
    if (r.step === 'trim') {
      let b = '<div class="fs14">Удалить правила только из «' + esc(r.listName) + '» и включить на «' + esc(r.targetName) + '»? Свободные части диапазонов сохранятся.</div>';
      (r.trimLines || []).forEach((x) => { b += '<div class="fs14">' + esc(x) + '</div>'; });
      return C.dialog('Конфликт маршрутов', b, '<div class="row gap4"><button type="button" class="textbtn" data-act="resolveTrimBack">Назад</button><button type="button" class="textbtn" data-act="resolveCancel">Отмена</button></div>' + C.btn('Удалить и включить', 'resolveConfirmTrim', {}, { cls: 'filled' }), { cls: 'wide' });
    }
    return '';
  };
  MR.resolveConflict = () => S.resolveDialog();
  ACT.resolveCancel = () => { A.ui.resolve = null; };
  ACT.resolveChooseDestination = () => { const r = A.ui.resolve; A.ui.picker = { purpose: 'resolveCommon', title: 'Выбор сервера', options: r.alternatives, current: '', query: '' }; };
  ACT.resolveSelectBack = () => { if (A.ui.resolve) A.ui.resolve.step = 'main'; };
  ACT.resolvePreview = () => {};
  ACT.resolveTrimBack = () => { if (A.ui.resolve) A.ui.resolve.step = 'main'; };
  ACT.resolveTrimPreview = () => {
    const r = A.ui.resolve; if (!r || !r.trimmed) return; const before = (A.state.settings.library.lists.find((l) => l.id === r.listId) || {}), after = r.trimmed.lists.find((l) => l.id === r.listId) || {};
    r.trimLines = []; ['apps', 'domains', 'ips'].forEach((k) => { (before[k] || []).forEach((v) => { if (!(after[k] || []).includes(v)) r.trimLines.push('Удалить из «' + r.listName + '»: ' + v); }); }); if (!r.trimLines.length) r.trimLines.push('Правила списка будут уточнены.'); r.step = 'trim';
  };
  ACT.resolveConfirmTrim = () => { const r = A.ui.resolve; if (!r || !r.trimmed) return; A.ui.resolve = null; commitLibrary(model.clone(r.trimmed)); };
  ACT.resolveConfirmCommon = () => { const r = A.ui.resolve; if (!r || !r.selected) return; A.ui.resolve = null; commitLibrary(model.clone(r.selected.library)); };

  // -------------------------- CATALOG DIALOG ------------------------------
  S.catalogDialog = function () {
    const c = A.ui.catalog; if (!c) return '';
    const rows = catalogRows(), pageRows = rows.slice((c.page - 1) * 20, c.page * 20), selection = c.selected || [];
    if (c.preview || c.beforeId) {
      const batch = c.batch;
      let b = '<div class="fs12 muted break">' + esc(c.source) + '</div>';
      if (c.loading) b += '<div class="fs14">Загрузка · ' + c.progress + ' из ' + selection.length + '</div>';
      if (c.error) b += '<div class="error-text fs14">' + esc(c.error) + '</div>' + C.textbtn('Повторить', 'catalogReload');
      if (batch) {
        if (batch.changes.some((ch) => ch.before && JSON.stringify(ch.before) !== JSON.stringify(ch.after))) b += '<div class="error-text fs14">Местные правки в обновляемых списках будут заменены. Названия, назначения и активность сохранятся.</div>';
        batch.changes.forEach((ch) => {
          const old = ch.before, list = ch.after; b += '<div class="divider" style="margin:5px 0"></div><div class="stack gap4"><div class="fs16 medium">' + esc(list.name) + '</div><div class="fs12 muted">' + esc(ch.item.author + ' · ' + ch.item.platformLabel) + '</div><div class="fs14">' + (old == null ? 'Добавить · v' + list.version : JSON.stringify(old) === JSON.stringify(list) ? 'Установлена последняя версия v' + list.version : 'Обновить · v' + old.version + ' → v' + list.version) + '</div>';
          if (ch.diff.length === 0) b += '<div class="fs14">' + (old == null ? 'Правил нет' : 'Состав правил не изменился') + '</div>'; else ch.diff.forEach((x) => { b += '<div class="fs14">' + esc(x) + '</div>'; }); b += '</div>';
        });
      }
      let actions = '<div class="row gap4"><button type="button" class="textbtn" data-act="catalogBack" ' + (c.loading ? 'disabled' : '') + '>' + (c.beforeId ? 'Отмена' : 'Назад') + '</button>';
      if (batch && JSON.stringify(batch.updated) !== JSON.stringify(batch.original)) actions += C.btn((() => { const adds = batch.changes.filter((ch) => !ch.before).length, upd = batch.changes.filter((ch) => ch.before && JSON.stringify(ch.before) !== JSON.stringify(ch.after)).length; return adds === 0 ? 'Обновить (' + upd + ')' : upd === 0 ? 'Добавить (' + adds + ')' : 'Добавить (' + adds + ') и обновить (' + upd + ')'; })(), 'catalogSave', {}, { cls: 'filled', disabled: c.loading } );
      actions += '</div>';
      return '<div class="modal-layer" data-modal-backdrop="1"><div class="dialog xwide" role="dialog" aria-modal="true" aria-label="' + esc(c.beforeId ? 'Обновление списка' : 'Просмотр изменений') + '"><h2 class="dialog-title" style="font-size:calc(22px * var(--font-scale))">' + (c.beforeId ? 'Обновление списка' : 'Просмотр изменений') + '</h2><div class="dialog-body" style="color:var(--on-surface)">' + b + '</div><div class="dialog-actions">' + actions + '</div></div></div>';
    }
    const selectable = pageRows.filter((it) => { const local = localCatalogCopy(it); return !local || it.version > local.version; });
    const allSelected = selectable.length > 0 && selectable.every((it) => selection.includes(it.id));
    let b = '<div class="fs12 muted break">' + esc(c.source) + '</div><div class="row gap8"><div class="grow">' + C.tf('Поиск', c.search || '', 'ui.catalog.search', { live: true, id: 'catalog-search' }) + '</div>' + C.btn('Найти', 'catalogFind', {}, { cls: 'tonal', disabled: c.loading }) + '</div><div class="row"><div class="fs14 grow">Страница ' + c.page + '</div>' + C.textbtn('Назад', 'catalogPage', { delta: '-1' }, { disabled: c.page <= 1 || c.loading }) + C.textbtn('Далее', 'catalogPage', { delta: '1' }, { disabled: c.loading || rows.length <= c.page * 20 }) + '</div>';
    if (c.loading) b += '<div class="fs14">Загрузка…</div>';
    if (c.error) b += '<div class="error-text fs14">' + esc(c.error) + '</div>' + C.textbtn('Повторить', 'catalogReload');
    if (!c.loading && !c.error && !pageRows.length) b += '<div class="fs14">Ничего не найдено</div>';
    if (!c.loading && pageRows.length) b += '<button type="button" class="option-row" data-act="catalogSelectPage" ' + (!selectable.length ? 'disabled' : '') + '>' + C.checkboxHtml(allSelected, 'noop') + '<span>Вся страница · ' + selection.filter((id) => selectable.some((it) => it.id === id)).length + ' из ' + selectable.length + '</span></button>';
    if (!c.loading) pageRows.forEach((it) => { const local = localCatalogCopy(it), can = !local || it.version > local.version, checked = selection.includes(it.id); b += '<div class="divider"></div><button type="button" class="option-row" style="align-items:flex-start" data-act="catalogToggle" data-id="' + it.id + '" ' + (!checked && !can ? 'disabled' : '') + '>' + C.checkboxHtml(checked, 'noop') + '<span class="stack gap4"><span class="fs16 medium">' + esc(it.name) + '</span><span class="fs12 muted">' + esc(it.author + ' · ' + it.platformLabel) + '</span><span class="fs14">' + (local == null ? 'Добавить · v' + it.version : can ? 'Обновить · v' + local.version + ' → v' + it.version : 'Уже добавлен · v' + local.version) + '</span></span></button>'; });
    b += '<div class="fs12 muted">Выбрано · ' + selection.length + '. Новые списки появятся без назначения на сервер.</div>';
    return '<div class="modal-layer" data-modal-backdrop="1"><div class="dialog xwide" role="dialog" aria-modal="true" aria-label="Списки из каталога"><h2 class="dialog-title" style="font-size:calc(22px * var(--font-scale))">Списки из каталога</h2><div class="dialog-body" style="color:var(--on-surface)">' + b + '</div><div class="dialog-actions"><button type="button" class="textbtn" data-act="catalogBack" ' + (c.loading ? 'disabled' : '') + '>Отмена</button>' + C.btn('Просмотр (' + selection.length + ')', 'catalogPreview', {}, { cls: 'filled', disabled: c.loading || !selection.length }) + '</div></div></div>';
  };
  ACT.catalogFind = () => { const c = A.ui.catalog; if (!c || c.loading) return; c.query = String(c.search || '').trim(); c.page = 1; A.ui.catalog.search = c.query; c.selected = []; c.loading = true; A.after(() => { if (A.ui.catalog === c) { c.loading = false; M.render(); } }, 180); };
  ACT.catalogPage = (d) => { const c = A.ui.catalog; if (!c || c.loading) return; const next = c.page + Number(d.delta); if (next < 1) return; c.page = next; c.loading = true; A.after(() => { if (A.ui.catalog === c) { c.loading = false; M.render(); } }, 160); };
  ACT.catalogReload = () => { const c = A.ui.catalog; if (!c) return; c.loading = true; c.error = null; A.after(() => { if (A.ui.catalog !== c) return; if (c.preview || c.beforeId) { c.batch = makeCatalogBatch((c.beforeId ? [catalogItemFor(c.before, c.source)] : model.catalogItems.filter((i) => c.selected.includes(i.id))), !!c.beforeId); } c.loading = false; M.render(); }, 200); };
  ACT.catalogToggle = (d) => { const c = A.ui.catalog, id = Number(d.id), it = model.catalogItems.find((x) => x.id === id); if (!c || !it) return; const local = localCatalogCopy(it); if (c.selected.includes(id)) c.selected = c.selected.filter((x) => x !== id); else { if (local && it.version <= local.version) return; c.selected = c.selected.concat(id); } };
  ACT.catalogSelectPage = () => { const c = A.ui.catalog; if (!c) return; const rows = catalogRows().slice((c.page - 1) * 20, c.page * 20), selectable = rows.filter((it) => { const l = localCatalogCopy(it); return !l || it.version > l.version; }).map((it) => it.id); const all = selectable.length > 0 && selectable.every((id) => c.selected.includes(id)); c.selected = all ? c.selected.filter((id) => !selectable.includes(id)) : [...new Set(c.selected.concat(selectable))]; };
  ACT.catalogPreview = () => { const c = A.ui.catalog; if (!c || c.loading || !c.selected.length) return; c.preview = true; c.loading = true; c.batch = null; A.after(() => { if (A.ui.catalog !== c) return; const items = model.catalogItems.filter((it) => c.selected.includes(it.id)); c.batch = makeCatalogBatch(items, false); c.loading = false; M.render(); }, 240); };
  ACT.catalogBack = () => { const c = A.ui.catalog; if (!c) return; if (c.loading && !c.preview) return; if (c.beforeId) { A.ui.catalog = null; return; } if (c.preview) { c.preview = false; c.batch = null; c.error = null; return; } A.ui.catalog = null; };
  ACT.catalogSave = () => { if (!commitCatalog()) return; };
})(window);
