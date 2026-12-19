/* Windows 1.4.12 — ConfigurationExchangePage.xaml, portable in-memory rendering. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const X = M.win1412exchange;
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  function stateTri(flags) {
    const all = flags.length > 0 && flags.every(Boolean), some = flags.some(Boolean);
    return { disabled: flags.length === 0, checked: all, indeterminate: some && !all };
  }
  function attrs(group, extra) {
    return `type="checkbox"${extra || ''}${group.checked ? ' checked' : ''}${group.indeterminate ? ' data-indeterminate="true"' : ''}${group.disabled ? ' disabled' : ''}`;
  }
  function rowCheck(kind, key, checked, testid, extra) {
    return `<input type="checkbox" data-change="${kind}"${key ? ` data-key="${esc(key)}"` : ''} data-testid="${esc(testid)}"${checked ? ' checked' : ''}${extra || ''}>`;
  }
  function noticeView(e) {
    if (!e.notice) return '';
    const kind = e.notice.kind || 'information';
    return `<div class="w1412-ex-notice is-${esc(kind)}" role="${kind === 'error' ? 'alert' : 'status'}" data-testid="ex-notice">
      <div><strong>${esc(e.notice.title || 'Импорт .miga')}</strong><span>${esc(e.notice.text)}</span></div>
      <button type="button" data-action="1412-ex-notice-close" aria-label="Закрыть сообщение" data-testid="ex-notice-close">×</button>
    </div>`;
  }
  function targetOption(value, label, current) {
    return `<option value="${esc(value)}"${current === value ? ' selected' : ''}>${esc(label)}</option>`;
  }
  function matchingView(state, e) {
    if (!e.targets || !e.targets.length) return '';
    const profiles = state.tunnel.profiles || [];
    return `<div class="w1412-ex-matching" data-testid="ex-import-matching">
      <div class="w1412-ex-h">Сопоставление серверов</div>
      ${e.targets.map((t) => {
        let current = '';
        if (t.choice === X.NEW_TARGET) current = 'new';
        else if (t.choice === X.SKIP_ROUTE_TARGET) current = 'skip';
        else if (t.choice !== null && t.choice !== '') current = String(t.choice);
        const extras = t.routesOnly
          ? targetOption('skip', 'Пропустить маршруты', current)
          : targetOption('new', 'Добавить как новый сервер', current);
        const existing = profiles.map((p, i) => targetOption(String(i), `${X.displayName(p)} · ${p.serverIp}:${p.controlPortsStart}–${p.controlPortsEnd}`, current)).join('');
        const select = `<select class="w1412-ex-select" data-change="1412-ex-import-target" data-server-id="${esc(t.serverId)}" data-testid="ex-import-target-${t.index}" aria-label="Цель для «${esc(t.name)}»">${targetOption('', 'Выберите цель…', current)}${existing}${extras}</select>`;
        return `<div class="w1412-ex-target" data-testid="ex-target-${t.index}">
          <label class="w1412-ex-target-label" for="ex-target-select-${t.index}">Цель для «${esc(t.name)}» (${esc(t.host)}:${t.first}–${t.last})</label>
          ${select.replace('<select ', `<select id="ex-target-select-${t.index}" `)}
          <div class="w1412-ex-hint" data-testid="ex-target-reason-${t.index}">Автоматически: ${esc(t.reason || 'цель не определена')}</div>
        </div>`;
      }).join('')}
    </div>`;
  }
  function groupView(kind, title, group, key, testid, children) {
    return `<label class="w1412-ex-row w1412-ex-group"><input ${attrs(group, ` data-change="${kind}" data-key="${esc(key)}" data-testid="${esc(testid)}"`)}><span>${esc(title)}</span></label>${children}`;
  }
  function importPanel(state, e) {
    const visible = !!(e.loaded && e.source);
    const save = `<button type="button" class="is-primary" data-action="1412-ex-import-save" data-testid="ex-import-save"${e.preview && e.previewChanges > 0 ? '' : ' disabled'}>Импортировать</button>`;
    const footer = `<div class="w1412-ex-footer">${save}</div>`;
    if (!visible) return `<div class="w1412-ex-empty" data-testid="ex-import-empty">Выберите файл .miga, чтобы увидеть данные для импорта.</div>${footer}`;
    const pkg = e.source, sel = e.selected;
    const rules = X.importRuleEntries(pkg);
    const serverOptions = pkg.servers.map((row, index) => ({ row, index })).filter((x) => !x.row.routes_only);
    const serverFlags = serverOptions.map((x) => !!sel.servers[x.row.id]);
    const serverGroup = stateTri(serverFlags);
    const routeFlags = rules.map((r) => !!sel.rules[r.key]);
    if (pkg.routing) routeFlags.push(!!sel.routingMode);
    const routeGroup = stateTri(routeFlags);
    const lock = !!e.importSelectionDisabled, dis = lock ? ' disabled' : '';
    const left = `<div class="w1412-ex-left w1412-ex-scroll">
      <div class="w1412-ex-h">Данные из файла</div>
      <div class="w1412-ex-actions">
        <button type="button" data-action="1412-ex-import-all-on" data-testid="ex-import-select-all"${dis}>Выбрать всё</button>
        <button type="button" data-action="1412-ex-import-all-off" data-testid="ex-import-clear-all"${dis}>Снять всё</button>
      </div>
      ${pkg.settings ? `<label class="w1412-ex-row"><input type="checkbox" data-change="1412-ex-import-settings" data-testid="ex-import-settings"${sel.settings ? ' checked' : ''}${dis}><span>Настройки программы</span></label>` : ''}
      ${serverOptions.length ? groupView('1412-ex-import-group', 'Серверы', Object.assign({}, serverGroup, { disabled: serverGroup.disabled || lock }), 'servers', 'ex-import-servers-group',
        `<div class="w1412-ex-children">${serverOptions.map(({ row, index }) => `<label class="w1412-ex-child"><input type="checkbox" data-change="1412-ex-import-server" data-key="${esc(row.id)}" data-testid="ex-import-server-${index}"${sel.servers[row.id] ? ' checked' : ''}${dis}><span>${esc(row.name)} · ${esc(row.host)}</span></label>`).join('')}</div>`) : ''}
      ${routeFlags.length ? groupView('1412-ex-import-group', 'Маршруты', Object.assign({}, routeGroup, { disabled: routeGroup.disabled || lock }), 'routes', 'ex-import-routes-group',
        `<div class="w1412-ex-children">${pkg.routing ? `<label class="w1412-ex-child"><input type="checkbox" data-change="1412-ex-import-routing" data-testid="ex-import-routing"${sel.routingMode ? ' checked' : ''}${dis}><span>Режим маршрутизации (полный/раздельный) и основной сервер</span></label>` : ''}${rules.map((r) => `<label class="w1412-ex-child"><input type="checkbox" data-change="1412-ex-import-rule" data-key="${esc(r.key)}" data-testid="ex-import-rule-${r.index}"${sel.rules[r.key] ? ' checked' : ''}${dis}><span>${esc(r.value)} → ${esc(r.serverName)}</span></label>`).join('')}</div>`) : ''}
    </div>`;
    let preview = '';
    if (e.groups && e.groups.length) {
      preview = `<div class="w1412-ex-preview" data-testid="ex-preview">${e.groups.map((group) => `<div class="w1412-ex-preview-group" data-testid="ex-preview-${esc(group.key)}"><div class="w1412-ex-preview-title">${esc(group.title)}</div><ul class="w1412-ex-preview-list">${group.entries.map((entry) => `<li>${esc(entry)}</li>`).join('')}</ul></div>`).join('')}</div>`;
    } else if (e.warning || e.error) {
      preview = `<div class="w1412-ex-preview-empty" data-testid="ex-preview-empty">${esc(e.warning || e.error)}</div>`;
    }
    const right = `<div class="w1412-ex-right w1412-ex-scroll">${matchingView(state, e)}${preview}</div>`;
    return `<div class="w1412-ex-content" data-testid="ex-import-content">${left}${right}</div>${footer}`;
  }

  function exportPanel(state, e) {
    const model = X.exportModel(state);
    if (!model.ok || e.exportError) {
      const text = e.exportError || model.error;
      return `<div class="w1412-ex-export-root" data-testid="ex-export-root">
        <div class="w1412-ex-export-error" role="alert" data-testid="ex-export-error">${esc(text)}</div>
        <div class="w1412-ex-footer"><button type="button" data-action="1412-ex-export-retry" data-testid="ex-export-retry">Повторить</button><button type="button" class="is-primary" data-testid="ex-export-save" disabled>Выгрузить</button></div>
      </div>`;
    }
    const sel = e.exported, profiles = model.draft.profiles, routes = model.routes;
    const serverGroup = stateTri(profiles.map((p) => !!sel.servers[p.id]));
    const routeFlags = routes.map((r) => !!sel.rules[X.ruleKey(r.serverId, r.kind, r.value)]);
    if (model.primary) routeFlags.push(!!sel.routingMode);
    const routeGroup = stateTri(routeFlags);
    let canSave = false;
    try { if (X.exportCounts && Object.values(sel.rules || {}).some(Boolean) || sel.settings || sel.routingMode || Object.values(sel.servers || {}).some(Boolean)) { X.buildExportSelection(model.draft, sel); canSave = true; } } catch (_) { canSave = false; }
    const summary = X.exportSummary(state);
    const settings = `<label class="w1412-ex-row"><input type="checkbox" data-change="1412-ex-export-settings" data-testid="ex-export-settings"${sel.settings ? ' checked' : ''}><span>Настройки программы</span></label>`;
    const servers = groupView('1412-ex-export-group', 'Серверы', serverGroup, 'servers', 'ex-export-servers-group',
      `<div class="w1412-ex-children">${profiles.map((p) => `<label class="w1412-ex-child"><input type="checkbox" data-change="1412-ex-export-server" data-key="${esc(p.id)}" data-testid="ex-export-server-${esc(p.id)}"${sel.servers[p.id] ? ' checked' : ''}><span>${esc(X.displayName(p))} · ${esc(p.serverIp)}</span></label>`).join('')}</div>`);
    const routing = model.primary ? `<label class="w1412-ex-child"><input type="checkbox" data-change="1412-ex-export-routing" data-testid="ex-export-routing"${sel.routingMode ? ' checked' : ''}><span>Режим маршрутизации (полный/раздельный) и основной сервер</span></label>` : '';
    const routeOptions = routes.map((r, index) => `<label class="w1412-ex-child"><input type="checkbox" data-change="1412-ex-export-rule" data-key="${esc(X.ruleKey(r.serverId, r.kind, r.value))}" data-testid="ex-export-rule-${index}"${sel.rules[X.ruleKey(r.serverId, r.kind, r.value)] ? ' checked' : ''}><span>${esc(r.value)} → ${esc(X.displayName(profiles.find((p) => p.id === r.serverId) || {}))}</span></label>`).join('');
    const routeBlock = routeFlags.length ? groupView('1412-ex-export-group', 'Маршруты', routeGroup, 'routes', 'ex-export-routes-group', `<div class="w1412-ex-children">${routing}${routeOptions}</div>`) : '';
    return `<div class="w1412-ex-export-root" data-testid="ex-export-root">
      <div class="w1412-ex-actions"><button type="button" data-action="1412-ex-export-all-on" data-testid="ex-export-select-all">Выбрать всё</button><button type="button" data-action="1412-ex-export-all-off" data-testid="ex-export-clear-all">Снять всё</button></div>
      <div class="w1412-ex-export-list w1412-ex-scroll">${settings}${servers}${routeBlock}</div>
      <div class="w1412-ex-footer"><div class="w1412-ex-preview" data-testid="ex-export-summary">${esc(summary)}</div><button type="button" class="is-primary" data-action="1412-ex-export-save" data-testid="ex-export-save"${canSave ? '' : ' disabled'}>Выгрузить</button></div>
    </div>`;
  }

  function exchangeView(state) {
    const e = state.exchange; if (!e) return '<div data-testid="exchange-screen"></div>';
    const isImport = e.tab === 'import';
    const updateNotice = M.win1412settingsview && M.win1412settingsview.updateNotice ? M.win1412settingsview.updateNotice(state) : '';
    const filebar = `<div class="w1412-ex-filebar"><button type="button" data-action="1412-ex-choose" data-testid="ex-file-choose">Выбрать файл…</button><span class="w1412-ex-filename" data-testid="ex-file-name">${esc(e.file || 'Файл не выбран')}</span></div>`;
    return `<div class="w1412-ex-page" data-testid="exchange-screen" data-tab="${esc(e.tab || 'import')}">
      <h1 class="w1412-page-title w1412-ex-title">Импорт / Экспорт</h1>
      ${updateNotice}
      ${noticeView(e)}
      <div class="w1412-ex-tabs" role="tablist" aria-label="Импорт и экспорт"><button type="button" role="tab" aria-selected="${isImport}" class="w1412-ex-tab ${isImport ? 'is-active' : ''}" data-action="1412-ex-tab" data-tab="import" data-testid="ex-tab-import">Импорт</button><button type="button" role="tab" aria-selected="${!isImport}" class="w1412-ex-tab ${!isImport ? 'is-active' : ''}" data-action="1412-ex-tab" data-tab="export" data-testid="ex-tab-export">Экспорт</button></div>
      <div class="w1412-ex-panel" role="tabpanel">
        ${isImport ? filebar : ''}
        ${isImport ? importPanel(state, e) : exportPanel(state, e)}
      </div>
    </div>`;
  }

  function overlays(state) {
    const e = state.exchange; if (!e || !e.dialog) return '';
    const d = e.dialog;
    if (d.type === 'file') {
      return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog w1412-ex-dialog" role="dialog" aria-modal="true" aria-labelledby="ex-file-dialog-title" data-testid="ex-file-dialog">
        <h2 id="ex-file-dialog-title">Выбрать файл для импорта</h2>
        <div class="w1412-pref-dialog-body"><p>Данные MIGA (*.miga).</p><div class="w1412-ex-file-list">${(e.files || []).map((f) => `<button type="button" class="w1412-ex-file-option" data-action="1412-ex-choose-file" data-file="${esc(f)}" data-testid="ex-file-option-${esc(f)}">${esc(f)}</button>`).join('')}</div></div>
        <div class="w1412-pref-dialog-actions"><button type="button" data-action="1412-ex-dialog-cancel" data-testid="ex-file-dialog-cancel">Отмена</button></div>
      </div></div>`;
    }
    if (d.type === 'confirm-export') {
      return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog w1412-ex-dialog" role="dialog" aria-modal="true" aria-labelledby="ex-confirm-title" data-testid="ex-export-confirm-dialog">
        <h2 id="ex-confirm-title">Экспорт .miga</h2>
        <div class="w1412-pref-dialog-body"><p class="w1412-ex-confirm-text" data-testid="ex-export-confirm-message">${esc(d.text || '')}</p><p>Продолжить выгрузку?</p></div>
        <div class="w1412-pref-dialog-actions"><button type="button" class="is-primary" data-action="1412-ex-export-confirm" data-testid="ex-export-confirm">Продолжить</button><button type="button" data-action="1412-ex-export-confirm-cancel" data-testid="ex-export-confirm-cancel">Отмена</button></div>
      </div></div>`;
    }
    if (d.type === 'save-export') {
      return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog w1412-ex-dialog" role="dialog" aria-modal="true" aria-labelledby="ex-save-title" data-testid="ex-export-save-dialog">
        <h2 id="ex-save-title">Выгрузить настройки</h2>
        <div class="w1412-pref-dialog-body"><p>Данные MIGA (*.miga).</p><label class="w1412-ex-field" for="ex-export-filename">Имя файла</label><input id="ex-export-filename" class="w1412-ex-filename-input" type="text" value="${esc(e.exportFilename || 'miga-settings.miga')}" data-change="1412-ex-export-filename" data-testid="ex-export-filename" autocomplete="off">${d.error ? `<div class="w1412-ex-export-error" role="alert" data-testid="ex-export-filename-error">${esc(d.error)}</div>` : ''}</div>
        <div class="w1412-pref-dialog-actions"><button type="button" class="is-primary" data-action="1412-ex-export-save-file" data-testid="ex-export-save-file">Сохранить</button><button type="button" data-action="1412-ex-export-save-cancel" data-testid="ex-export-save-cancel">Отмена</button></div>
      </div></div>`;
    }
    return '';
  }
  M.win1412exchangeview = { exchangeView, overlays };
})(typeof globalThis !== 'undefined' ? globalThis : this);
