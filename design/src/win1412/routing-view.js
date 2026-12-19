/* Windows «Маршрутизация» 1.4.12 — reference-driven list screen and list editor. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const R = M.win1412routing;
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  function profileOptions(state, selected) {
    const placeholder = selected ? '<option value="">Убрать назначение</option>' : '<option value="">— не назначен —</option>';
    return placeholder + M.win1412tunnel.routeClientProfiles(state.tunnel).map((p) => `<option value="${esc(p.id)}" ${p.id === selected ? 'selected' : ''}>${esc(String(p.name).split(' · ')[0])} · ${esc(p.serverIp)}</option>`).join('');
  }
  function manualRoutesView(state) {
    const r = state.routes, m = r.manual, p = R.manualProfile(state), vis = R.manualVisible(state);
    if (!p) return '<div class="w1412-rt-page" data-testid="routes-manual-screen"><h1 class="w1412-rt-title">Маршрутизация</h1><p>Добавьте сервер на вкладке «Мои серверы».</p></div>';
    const all = vis.length > 0 && vis.every((v) => m.selected.includes(v));
    const tabs = R.tabs.map((k) => `<button type="button" role="tab" aria-selected="${m.tab === k}" class="w1412-rt-etab ${m.tab === k ? 'is-active' : ''}" data-action="1412-rt-m-tab" data-tab="${k}" data-testid="rt-m-tab-${k}">${R.labels[k]} <span class="w1412-rt-countbadge">${(p.manualRules[k] || []).length}</span></button>`).join('');
    const opts = M.win1412tunnel.routeClientProfiles(state.tunnel).filter((x) => !x.requiresInvitation).map((x) => `<option value="${esc(x.id)}" ${x.id === p.id ? 'selected' : ''}>${esc(x.name)}</option>`).join('');
    const hint = m.tab === 'apps' ? 'Одно имя EXE на строку, например browser.exe.' : m.tab === 'domains' ? 'Домен или маска поддоменов, например *.example.org.' : 'IPv4/IPv6, CIDR или диапазон, по одному на строку.';
    return `<div class="w1412-rt-page w1412-rt-manual-page" data-testid="routes-manual-screen">
      <div class="w1412-rt-manual-head"><h1 class="w1412-rt-title">Маршрутизация</h1>${R.conflicts(state).length ? '<button type="button" class="w1412-rt-btn" data-action="1412-rt-conflicts-open" data-testid="rt-conflicts">Конфликты</button>' : ''}<label>Сервер <select data-change="1412-rt-m-profile" data-testid="rt-m-profile">${opts}</select></label></div>
      ${M.win1412settingsview ? M.win1412settingsview.updateNotice(state) : ''}
      <div class="w1412-rt-card w1412-rt-manual-card">
        <div class="w1412-rt-etabs" role="tablist">${tabs}</div>
        <div class="w1412-rt-manual-layout"><div class="w1412-rt-manual-list">
        <div class="w1412-rt-manual-toolbar"><input type="text" value="${esc(m.search)}" data-change="1412-rt-m-search" data-testid="rt-m-search" placeholder="Поиск по правилам" autocomplete="off"><span class="w1412-rt-m-menuwrap"><button type="button" data-action="1412-rt-m-menu" data-testid="rt-m-menu" aria-label="Действия со списком">⋯</button>${m.menuOpen ? '<span class="w1412-rt-m-menu" role="menu"><button type="button" role="menuitem" data-action="1412-rt-m-edit-list" data-testid="rt-m-edit-list">Редактировать список…</button><button type="button" role="menuitem" data-action="1412-rt-m-delete-all" data-testid="rt-m-delete-all">Удалить все…</button></span>' : ''}</span></div>
        ${m.selected.length ? `<div class="w1412-rt-manual-toolbar">Выбрано ${m.selected.length}<button type="button" data-action="1412-rt-m-clear-selection">Снять выделение</button><button type="button" data-action="1412-rt-m-delete-selected" data-testid="rt-m-delete-selected">Удалить выбранные</button></div>` : ''}
        <div class="w1412-rt-manual-toolbar"><button type="button" role="checkbox" aria-checked="${all}" aria-label="Выбрать все видимые правила" data-action="1412-rt-m-select-visible" data-testid="rt-m-select-visible"${vis.length ? '' : ' disabled'}>${all ? '☑' : '☐'} ${m.tab === 'apps' ? 'Приложение' : m.tab === 'domains' ? 'Домен' : 'IP-адрес или диапазон'}</button></div>
        <div class="w1412-rt-manual-rules" data-testid="rt-m-rules">${vis.length ? vis.map((v, i) => `<label><input type="checkbox" data-change="1412-rt-m-select" data-value="${esc(v)}" data-testid="rt-m-value-${i}"${m.selected.includes(v) ? ' checked' : ''}><span>${esc(v)}</span></label>`).join('') : '<div class="w1412-rt-empty">Правил нет.</div>'}</div>
        <div class="w1412-rt-muted">Правил: ${p.manualRules[m.tab].length}</div></div>
        <div class="w1412-rt-manual-compose"><strong>${m.editList ? 'Редактировать список' : 'Новые правила'}</strong><div class="w1412-rt-muted">${esc(hint)}</div><textarea data-change="1412-rt-m-input" data-testid="rt-m-input" rows="3">${esc(m.input || '')}</textarea><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-m-add" data-testid="rt-m-add">${m.editList ? 'Готово' : 'Добавить правила'}</button>
        ${m.editList ? '<button type="button" data-action="1412-rt-m-edit-cancel" data-testid="rt-m-edit-cancel">Отмена</button>' : `<div class="w1412-rt-manual-browse">${m.tab === 'apps' ? '<button type="button" data-action="1412-rt-m-processes" data-testid="rt-m-processes">Процессы…</button><button type="button" data-action="1412-rt-m-file-open" data-testid="rt-m-file-open">Из файла…</button>' : ''}<button type="button" data-action="1412-rt-m-transfer-open" data-testid="rt-m-transfer-open">Перенести с другого сервера…</button></div>`}
        ${m.error ? `<span class="w1412-rt-editor-error" role="alert" data-testid="rt-m-error">${esc(m.error)}</span>` : ''}</div></div>
      </div>
    </div>`;
  }
  function routesView(state) {
    const r = state.routes; if (!r) return '<div data-testid="routes-screen"></div>';
    if (r.manual && !state.tunnel.usingRoutingLibrary && !state.routesFocusProfileId && !r.showListsFromProfile) return manualRoutesView(state);
    const visible = R.visibleLists(state);
    const focus = state.routesFocusProfileId ? state.tunnel.profiles.find((p) => p.id === state.routesFocusProfileId) : null;
    const hidden = r.lists.reduce((total, list) => total + (list.enabled ? 0 : 1) + (list.inactiveProfileIds || []).length, 0);
    const rows = visible.map((list) => {
      const total = R.count(list); const initial = (String(list.name).trim()[0] || '•').toUpperCase();
      const rowId = list.historical ? list.id + '-on-' + list.targetProfileId : list.id;
      const owner = list.targetProfileId || '';
      const server = state.tunnel.profiles.find((p) => p.id === owner);
      return `<div class="w1412-rt-row" data-testid="rt-row-${esc(rowId)}">
        <span class="w1412-rt-avatar" aria-hidden="true">${esc(initial)}</span>
        <span class="w1412-rt-row-main"><span class="w1412-rt-row-name">${esc(list.name)}</span><span class="w1412-rt-row-count">Правил · ${total}${server?.enabled === false ? ' · Сервер выключен' : ''}</span></span>
        <select class="w1412-rt-target" data-change="1412-rt-target" data-id="${esc(list.id)}" data-owner="${esc(owner)}" data-testid="rt-target-${esc(rowId)}" aria-label="Сервер для списка «${esc(list.name)}»">${profileOptions(state, list.targetProfileId)}</select>
        <label class="w1412-rt-active"><input type="checkbox" data-change="1412-rt-enabled" data-id="${esc(list.id)}" data-owner="${esc(owner)}" data-testid="rt-enabled-${esc(rowId)}" ${list.enabled ? 'checked' : ''}><span>Активен</span></label>
        <button type="button" class="w1412-rt-btn-edit" data-action="1412-rt-edit" data-id="${esc(list.id)}" data-testid="rt-edit-${esc(list.id)}">Изменить</button>
        <button type="button" class="w1412-rt-btn-delete" data-action="1412-rt-delete" data-id="${esc(list.id)}" data-testid="rt-delete-${esc(list.id)}" title="Удалить список" aria-label="Удалить список «${esc(list.name)}»"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M3 6h18M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7"/></svg></button>
      </div>`;
    }).join('');
    const empty = !visible.length ? `<div class="w1412-rt-empty" data-testid="rt-empty">${r.search.trim() || r.filter !== 'all' || r.hideDisabled ? 'Нет списков по текущему фильтру.' : 'Списков пока нет.'}</div>` : '';
    const conflicts = R.conflicts ? R.conflicts(state) : [];
    return `<div class="w1412-rt-page" data-testid="routes-screen" data-route-focus="${esc(state.routesFocusProfileId || '')}">
      <h1 class="w1412-rt-title">Маршрутизация</h1>
      ${M.win1412settingsview ? M.win1412settingsview.updateNotice(state) : ''}
      ${focus ? `<div class="w1412-rt-focus" data-testid="rt-profile-scope"><span>Профиль: <strong>${esc(focus.name)}</strong> · ${esc(focus.serverIp)}</span><button type="button" data-action="1412-rt-clear-focus" data-testid="rt-clear-focus">Показать все</button></div>` : ''}
      ${r.notice ? `<div class="w1412-rt-notice ${r.notice.kind === 'error' ? 'is-error' : ''}" data-testid="rt-notice"><span>${esc(r.notice.text)}</span><button type="button" data-action="1412-rt-notice-close" data-testid="rt-notice-close" aria-label="Закрыть уведомление">×</button></div>` : ''}
      <div class="w1412-rt-card">
        <div class="w1412-rt-searchline">
          <label class="w1412-rt-search"><span>Поиск</span><input type="text" value="${esc(r.search)}" data-change="1412-rt-search" data-testid="rt-search" placeholder="Название, правило или сервер" autocomplete="off"></label>
          <label class="w1412-rt-filter"><span>Показать</span><select data-change="1412-rt-filter" data-testid="rt-filter"><option value="all" ${r.filter === 'all' ? 'selected' : ''}>Все списки</option><option value="enabled" ${r.filter === 'enabled' ? 'selected' : ''}>Активные</option><option value="disabled" ${r.filter === 'disabled' ? 'selected' : ''}>Отключённые</option></select></label>
        </div>
        <div class="w1412-rt-actionsline">
          <label class="w1412-rt-hide"><input type="checkbox" data-change="1412-rt-hide-disabled" data-testid="rt-hide-disabled" ${r.hideDisabled ? 'checked' : ''}><span>Скрыть отключённые</span></label>
          <span class="w1412-rt-hidden-count" data-testid="rt-hidden-count">Скрыто: ${hidden}</span>
          <span class="w1412-rt-grow"></span>
          ${conflicts.length ? `<button type="button" class="w1412-rt-btn-catalog w1412-rt-conflictbtn" data-action="1412-rt-conflicts-open" data-testid="rt-conflicts">Конфликты (${conflicts.length})</button>` : ''}
          <button type="button" class="w1412-rt-btn-create" data-action="1412-rt-create" data-testid="rt-create">＋ Создать</button>
          <button type="button" class="w1412-rt-btn-catalog" data-action="1412-rt-catalog" data-testid="rt-catalog">Из каталога…</button>
        </div>
        <div class="w1412-rt-rows" data-testid="rt-rows">${rows || empty}</div>
      </div>
    </div>`;
  }

  function editorWindow(state) {
    const e = state.routes && state.routes.editor; if (!e) return '';
    const p = state.tunnel.profiles.find((x) => x.id === e.targetProfileId);
    const tabs = R.tabs.map((k) => `<button type="button" role="tab" aria-selected="${e.tab === k}" class="w1412-rt-etab ${e.tab === k ? 'is-active' : ''}" data-action="1412-rt-tab" data-tab="${k}" data-testid="rt-etab-${k}"${e.inputMode ? ' disabled' : ''}>${R.labels[k]} <span class="w1412-rt-countbadge">${e[k].length}</span></button>`).join('');
    const items = R.editorItems(e);
    const selected = new Set(e.selected);
    const allSelected = items.length > 0 && items.every(({ index }) => selected.has(String(index)));
    const hiddenSelected = e.selected.length - items.filter(({ index }) => selected.has(String(index))).length;
    const hint = e.tab === 'apps' ? 'Выберите приложения или введите имена EXE' : 'Введите правила вручную или вставьте список';
    const pick = e.tab === 'apps' ? '<button type="button" class="w1412-rt-btn-choose" data-action="1412-rt-choose-apps" data-testid="rt-choose-apps">＋ Выбрать приложения…</button>' : '';
    const bp = e.inputMode ? R.bulkPreview(state) : null;
    const examples = { apps: 'firefox.exe, portable.exe', domains: 'example.org, *.example.org', ips: '192.0.2.1, 198.51.100.0/24, 203.0.113.1-203.0.113.9' };
    const bulk = !bp ? '' : `<div class="w1412-rt-bulk w1412-rt-composition-input" data-testid="rt-bulk">
      <div class="w1412-rt-compose-mode"><select aria-label="Способ ввода" data-change="1412-rt-editor-bulk-mode" data-testid="rt-bulk-mode"><option value="append">Добавить к существующим</option><option value="replace"${e.bulkMode === 'replace' ? ' selected' : ''}>Заменить существующие</option></select><span>По одному правилу в строке</span></div>
      <div>Например, ${examples[e.tab]}</div>
      <textarea aria-label="Правила" data-change="1412-rt-editor-bulk" data-testid="rt-bulk-text">${esc(e.bulkText || '')}</textarea>
      <div class="w1412-rt-bulk-preview" data-testid="rt-bulk-preview" aria-live="polite"><strong>Добавится ${bp.added} · удалится ${bp.removed}</strong><div>Итого ${bp.total} из 10000 · Повторов ${bp.duplicates}</div></div>
      <div class="w1412-rt-editor-error" data-testid="rt-bulk-issues">${esc(bp.issue)}</div>
    </div>`;
    const rows = items.map(({ value, index }) => `<div class="w1412-rt-composition-row"><label class="w1412-rt-rule" data-testid="rt-rule-${index}"><input type="checkbox" data-change="1412-rt-editor-select" value="${index}" ${selected.has(String(index)) ? 'checked' : ''}>${e.tab === 'apps' ? `<span class="w1412-rt-rule-avatar" aria-hidden="true">${esc(value[0].toUpperCase())}</span>` : ''}<span class="w1412-rt-rule-name">${esc(value)}</span></label><button type="button" class="w1412-rt-btn" aria-label="Удалить ${esc(value)}" title="Удалить" data-action="1412-rt-editor-delete-one" data-index="${index}" data-testid="rt-editor-delete-${index}">×</button></div>`).join('');
    const empty = !items.length
      ? `<div class="w1412-rt-empty"><strong data-testid="rt-editor-empty-title">${e.search.trim() ? 'Ничего не найдено' : 'Пока нет правил'}</strong>${e.search.trim() ? '' : `<span>${hint}</span>`}</div>`
      : '';
    return `<div class="w1412-rt-editor-window" data-testid="routes-editor" data-editor-tab="${esc(e.tab)}" role="dialog" aria-modal="true" aria-label="Изменить список">
      <div class="w1412-rt-editor-titlebar"><span class="w1412-rt-editor-appicon" aria-hidden="true">M</span><span class="w1412-rt-editor-wintitle">${e.isNew ? 'Новый список' : 'Изменить список'}</span><span class="w1412-rt-editor-caption" aria-hidden="true"><span>—</span><span>□</span></span><button type="button" data-action="1412-rt-editor-close" data-testid="rt-editor-close" aria-label="Закрыть окно">×</button></div>
      <div class="w1412-rt-editor-inner">
        <div class="w1412-rt-editor-head"><div class="w1412-rt-editor-namewrap"><input data-change="1412-rt-editor-name" data-testid="rt-editor-name" value="${esc(e.name)}" aria-label="Название списка" autocomplete="off"><div class="w1412-rt-editor-sub">Локальный · ${esc(p ? String(p.name).split(' · ')[0] : 'сервер не назначен')} · ${e.enabled ? 'активен' : 'отключён'}</div></div><span class="w1412-rt-editor-editglyph" aria-hidden="true">✎</span></div>
        <div class="w1412-rt-etabs" role="tablist" aria-label="Категории правил">${tabs}</div>
        ${bp ? bulk : `<div class="w1412-rt-editor-searchline">
          <input type="text" value="${esc(e.search)}" data-change="1412-rt-editor-search" data-testid="rt-editor-search" placeholder="Поиск в списке" aria-label="Поиск в списке" autocomplete="off">
          ${pick}
          <button type="button" class="w1412-rt-btn-input" data-action="1412-rt-input" data-testid="rt-input">☰ ${e.tab === 'apps' ? 'Ввести' : 'Ввести правила'}</button>
          <button type="button" class="w1412-rt-btn-clear" data-action="1412-rt-clear" data-testid="rt-clear" ${e[e.tab].length ? '' : 'disabled'}>Очистить</button>
        </div>
        <div class="w1412-rt-editor-toolbar"><label><input type="checkbox" data-change="1412-rt-editor-all" data-testid="rt-editor-all" ${allSelected ? 'checked' : ''} ${items.length ? '' : 'disabled'}><span>Все (${items.length})</span></label>${selected.size ? `<span>Выбрано ${selected.size}${hiddenSelected > 0 ? ` · скрыто ${hiddenSelected}` : ''}</span><button type="button" class="w1412-rt-btn" data-action="1412-rt-editor-reset-selection">Снять выделение</button><button type="button" class="w1412-rt-btn" data-action="1412-rt-remove-selected">Удалить выбранные</button>` : ''}</div>
        <div class="w1412-rt-editor-body">${empty}${rows ? `<div class="w1412-rt-rules">${rows}</div>` : ''}</div>`}
        <div class="w1412-rt-editor-footer"><span class="w1412-rt-editor-error" role="alert" data-testid="rt-editor-error">${esc(e.error || '')}</span>${bp ? `<button type="button" class="w1412-rt-btn" data-action="1412-rt-bulk-cancel" data-testid="rt-bulk-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-bulk-apply" data-testid="rt-bulk-apply"${bp.canApply ? '' : ' disabled'}>Применить</button>` : '<button type="button" class="w1412-rt-btn" data-action="1412-rt-editor-cancel" data-testid="rt-editor-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-editor-save" data-testid="rt-editor-save">Сохранить</button>'}</div>
      </div>
    </div>`;
  }

  function overlays(state) {
    const r = state.routes; if (!r) return '';
    let html = editorWindow(state);
    const editor = r.editor;
    if (editor && editor.confirm) {
      const clearing = editor.confirm === 'clear';
      const count = editor[editor.tab].length;
      const title = clearing ? `Очистить «${R.labels[editor.tab]}»?` : 'Отменить изменения?';
      const message = clearing ? `Будут удалены все правила категории (${count}), включая скрытые поиском. Остальные вкладки и назначение сохранятся.` : 'Черновик будет удалён. Сохранённые списки останутся без изменений.';
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" role="alertdialog" aria-modal="true" data-testid="rt-editor-confirm"><h2>${esc(title)}</h2><p>${esc(message)}</p><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-confirm-cancel" data-testid="rt-editor-confirm-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-confirm-apply" data-testid="rt-editor-confirm-apply">${clearing ? 'Удалить все ' + count : 'Отбросить'}</button></div></div></div>`;
    }
    if (r.picker) {
      const picker = r.picker, selected = new Set(picker.selected), items = R.pickerItems(state);
      const sources = [['running', 'Запущенные'], ['installed', 'Установленные']];
      if (picker.files.length) sources.push(['files', 'Проводник']);
      const available = items.filter((row) => !row.existing);
      const hidden = selected.size - available.filter((row) => selected.has(row.app)).length;
      const limit = r.editor.apps.length + selected.size > 10000;
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" data-testid="rt-picker" role="dialog" aria-modal="true"><h2>Выбор приложений</h2>
        <div class="w1412-rt-etabs" role="tablist" aria-label="Источники приложений">${sources.map(([key, title]) => `<button type="button" role="tab" aria-selected="${picker.tab === key}" class="w1412-rt-etab${picker.tab === key ? ' is-active' : ''}" data-action="1412-rt-picker-tab" data-tab="${key}" data-testid="rt-picker-${key}">${title}</button>`).join('')}</div>
        <div class="w1412-rt-compose-mode"><input type="text" value="${esc(picker.search)}" placeholder="Название или EXE" aria-label="Название или EXE" data-change="1412-rt-picker-search" data-testid="rt-picker-search"><button type="button" class="w1412-rt-btn" data-action="1412-rt-picker-browse" data-testid="rt-picker-browse">Выбрать файлы…</button></div>
        <div class="w1412-rt-compose-mode"><button type="button" class="w1412-rt-btn" role="checkbox" aria-checked="${available.length > 0 && available.every((row) => selected.has(row.app))}" data-action="1412-rt-picker-select-visible"${available.length ? '' : ' disabled'}>${available.length === items.length ? 'Все' : 'Доступно'} (${available.length})</button>${selected.size ? `Выбрано ${selected.size}${hidden > 0 ? ` · скрыто ${hidden}` : ''}<button type="button" class="w1412-rt-btn" data-action="1412-rt-picker-reset">Снять выделение</button>` : ''}</div>
        <div class="w1412-rt-pick-list">${items.length ? items.map(({ app, existing }) => `<label><input type="checkbox" data-change="1412-rt-pick-toggle" value="${esc(app)}"${existing || selected.has(app) ? ' checked' : ''}${existing ? ' disabled' : ''}><span>${esc(app)}</span></label>`).join('') : 'Ничего не найдено'}</div><div class="w1412-rt-editor-footer">${limit ? '<span class="w1412-rt-editor-error">Допустимо до 10 000 приложений</span>' : ''}<button type="button" class="w1412-rt-btn" data-action="1412-rt-picker-close" data-testid="rt-picker-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-picker-add" data-testid="rt-picker-add"${selected.size && !limit ? '' : ' disabled'}>Добавить ${selected.size}</button></div></div></div>`;
      if (picker.browsing) html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" role="dialog" aria-modal="true" data-testid="rt-picker-files-dialog"><h2>Выбрать приложения Windows</h2><p>Приложения Windows (*.exe)</p>${['game-client.exe', 'custom-tool.exe'].map((file) => `<button type="button" class="w1412-ex-file-option" data-action="1412-rt-picker-file" data-file="${file}" data-testid="rt-picker-file-${file}">${file}</button>`).join('')}<div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-picker-cancel-browse">Отмена</button></div></div></div>`;
    }
    if (r.catalog) {
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" data-testid="rt-catalog-dialog" role="dialog" aria-modal="true"><h2>Каталог списков</h2><p>Выберите готовый список правил.</p><div class="w1412-rt-catalog-list">${r.catalog.entries.map((c, i) => `<div><span><strong>${esc(c.name)}</strong><small>${esc([...c.domains, ...c.apps, ...c.ips].join(' · '))}</small></span><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-catalog-add" data-index="${i}" data-testid="rt-catalog-add-${i}">Добавить</button></div>`).join('')}</div><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-catalog-close" data-testid="rt-catalog-cancel">Отмена</button></div></div></div>`;
    }
    if (r.confirmDelete) {
      const list = r.lists.find((x) => x.id === r.confirmDelete.id); if (list) html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" data-testid="rt-delete-dialog" role="alertdialog" aria-modal="true"><h2>Удалить список?</h2><p>Удалить список «${esc(list.name)}»? Его правила будут удалены из черновика.</p><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-cancel-delete" data-testid="rt-delete-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-confirm-delete" data-testid="rt-delete-confirm">Удалить</button></div></div></div>`;
    }
    if (r.conflictDialog) {
      const candidate = R.conflictState(state);
      const cs = R.conflicts(candidate);
      const plan = R.conflictResolution(candidate);
      const options = plan?.targets.map((p) => `<option value="${esc(p.id)}"${r.conflictDestination === p.id ? ' selected' : ''}>${esc(p.name)}</option>`).join('');
      const details = !plan ? '' : '<strong>Затронутые списки</strong>' + plan.affected.map((source) => `<div>«${esc(source.name)}» · ${esc(state.tunnel.profiles.find((p) => p.id === source.owner)?.name)}${source.manual ? ' (закреплён)' : ''}</div>`).join('') + '<strong>Пересечения</strong>';
      const warning = plan?.maskWarning ? ' Маски удаляются целиком, включая поддомены без пересечений.' : '';
      const changes = !plan ? '' : `<p>При удалении пересечений изменится только «${esc(plan.current.name)}».${warning}</p>${plan.removed.map((v) => `<div>− ${esc(v)}</div>`).join('')}${plan.added.map((v) => `<div>+ ${esc(v)}</div>`).join('')}`;
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker w1412-rt-conflict-dialog" data-testid="rt-conflict-dialog" role="dialog" aria-modal="true"><h2>${r.pendingRoutingEdit ? 'Конфликт маршрутов' : 'Конфликты маршрутов'}</h2>
        ${options ? `<label>Общий сервер <select data-change="1412-rt-conflict-destination" data-testid="rt-conflict-destination"><option value="">Выберите общий сервер</option>${options}</select></label>` : plan ? '<p>Ручные списки закреплены за разными серверами. Перенос на общий сервер невозможен.</p>' : ''}
        <div class="w1412-rt-conflict-list">${details}${cs.length ? cs.map((x) => `<div>${esc(x)}</div>`).join('') : 'Пересечений нет.'}${changes}</div><div class="w1412-rt-editor-footer">${plan ? `<button type="button" class="w1412-rt-btn" data-action="1412-rt-conflicts-move" data-testid="rt-conflicts-move"${r.conflictDestination ? '' : ' disabled'}>На один сервер…</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-conflicts-resolve" data-testid="rt-conflicts-resolve">Удалить пересечения…</button>` : ''}<button type="button" class="w1412-rt-btn" data-action="1412-rt-conflicts-close" data-testid="rt-conflicts-close">Закрыть</button></div></div></div>`;
      if (plan && r.conflictConfirm) {
        const moving = r.conflictConfirm === 'move';
        const target = plan.targets.find((p) => p.id === r.conflictDestination);
        const message = moving ? `Направить все показанные списки (${plan.affected.length}) на «${target?.name || ''}»? Состав правил сохранится.` : `Удалить из «${plan.current.name}» показанные пересечения? Свободные части диапазонов сохранятся.${warning}`;
        html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" role="alertdialog" aria-modal="true" data-testid="rt-conflicts-confirm-dialog"><h2>${moving ? 'Перенос активности' : 'Удаление правил'}</h2><p>${esc(message)}</p><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-conflicts-decline" data-testid="rt-conflicts-decline">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-conflicts-confirm" data-testid="rt-conflicts-confirm">${moving ? 'Перенести' : 'Удалить'}</button></div></div></div>`;
      }
    }
    if (r.assignmentConfirm) {
      const a = r.assignmentConfirm;
      const name = (id) => state.tunnel.profiles.find((p) => p.id === id)?.name || '';
      const transfer = a.transfers.length > 0;
      const message = !a.to ? `Убрать список «${a.listName}» с сервера «${name(a.from)}»? Список останется на устройстве.`
        : transfer ? `Перенести активность «${a.listName}» с ${a.transfers.map((id) => `«${name(id)}»`).join(', ')} на «${name(a.to)}»? Прежние назначения сохранятся выключенными.`
        : `Назначить список «${a.listName}» серверу «${name(a.to)}»? ${a.enabled ? 'Список будет активен.' : 'Список останется выключенным.'}`;
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" role="alertdialog" aria-modal="true" data-testid="rt-assignment-confirm-dialog"><h2>Списки правил</h2><p>${esc(message)}${a.to && a.serverDisabled ? ' Сервер выключен и не будет запущен.' : ''}</p><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-assignment-cancel" data-testid="rt-assignment-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-assignment-confirm" data-testid="rt-assignment-confirm">Подтвердить</button></div></div></div>`;
    }
    if (r.manual && r.manual.transfer) {
      const a = r.manual.transfer; const q = a.search.trim().toLowerCase(); const vis = a.values.filter((v) => v.toLowerCase().includes(q)); const all = vis.length > 0 && vis.every((v) => a.selected.includes(v));
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker w1412-rt-assignments-dialog" data-testid="rt-m-transfer-dialog" role="dialog" aria-modal="true"><h2>Перенос правил с другого сервера</h2><div>Правила других серверов · найдено ${vis.length}, выбрано ${a.selected.length}</div><input type="text" value="${esc(a.search)}" data-change="1412-rt-m-transfer-search" data-testid="rt-m-transfer-search" placeholder="Поиск по списку" autocomplete="off"><div class="w1412-rt-as-actions"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-transfer-found" data-testid="rt-m-transfer-found"${vis.length ? '' : ' disabled'}>${all ? 'Снять выделение найденных' : 'Выбрать найденные'}</button></div><div class="w1412-rt-as-list">${vis.length ? vis.map((v) => `<label><input type="checkbox" data-change="1412-rt-m-transfer-toggle" data-value="${esc(v)}" data-testid="rt-m-transfer-value-${esc(v)}"${a.selected.includes(v) ? ' checked' : ''}><span>${esc(v)}</span></label>`).join('') : 'На других серверах нет правил этой категории.'}</div><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-transfer-close" data-testid="rt-m-transfer-close">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-m-transfer-add" data-testid="rt-m-transfer-add"${a.selected.length ? '' : ' disabled'}>Перенести</button></div></div></div>`;
    }
    if (r.manual && r.manual.transfer && r.manual.transfer.confirm) {
      const a = r.manual.transfer; const mp = R.manualProfile(state);
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker w1412-rt-assignments-dialog" data-testid="rt-m-transfer-confirm-dialog" role="alertdialog" aria-modal="true"><h2>Подтвердите перенос назначений</h2><p>Перенести указанные правила на «${esc(mp ? mp.name : '')}»?</p><div class="w1412-rt-as-list">${a.selected.map((v) => `<div>${esc(v)}</div>`).join('')}</div><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-transfer-close" data-testid="rt-m-transfer-confirm-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-m-transfer-confirm" data-testid="rt-m-transfer-confirm">Подтвердить перенос</button></div></div></div>`;
    }
    if (r.manual && r.manual.confirmDeleteAll) {
      const mp = R.manualProfile(state);
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" data-testid="rt-m-delete-all-dialog" role="alertdialog" aria-modal="true"><h2>Удалить правила</h2><p>Удалить правил: ${r.manual.confirmDeleteAll.values.length}. Сервер «${esc(mp ? mp.name : '')}», категория «${R.labels[r.manual.tab]}».</p><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-cancel-delete-all" data-testid="rt-m-delete-all-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-m-confirm-delete-all" data-testid="rt-m-delete-all-confirm">Удалить</button></div></div></div>`;
    }
    if (r.manual && r.manual.replacement) {
      const p = R.manualProfile(state), changes = r.manual.replacement;
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" role="alertdialog" aria-modal="true" data-testid="rt-m-replace-dialog"><h2>Подтвердите изменение списка</h2><p>Правки для «${esc(p?.name)}» будут сохранены при применении изменений.</p><div class="w1412-rt-as-list">${changes.added.map((v) => `<div>+ ${esc(v)}</div>`).join('')}${changes.removed.map((v) => `<div>− ${esc(v)}</div>`).join('')}</div><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-replace-cancel" data-testid="rt-m-replace-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-m-replace-confirm" data-testid="rt-m-replace-confirm">Подтвердить</button></div></div></div>`;
    }
    if (r.manual && r.manual.picker) {
      const a = r.manual.picker;
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" data-testid="rt-m-processes-dialog" role="dialog" aria-modal="true"><h2>Процессы и приложения</h2><p>Отметьте приложения, которые нужно добавить в ручные правила.</p><div class="w1412-rt-pick-list">${R.appCatalog().map((v) => `<label><input type="checkbox" data-change="1412-rt-m-pick-toggle" data-value="${esc(v)}" data-testid="rt-m-pick-${esc(v)}"${a.selected.includes(v) ? ' checked' : ''}><span>${esc(v)}</span></label>`).join('')}</div><div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-pick-cancel" data-testid="rt-m-processes-cancel">Отмена</button><button type="button" class="w1412-rt-btn-save" data-action="1412-rt-m-pick-add" data-testid="rt-m-processes-add"${a.selected.length ? '' : ' disabled'}>Добавить</button></div></div></div>`;
    }
    if (r.manual && r.manual.fileDialog) {
      html += `<div class="w1412-rt-picker-backdrop"><div class="w1412-rt-picker" data-testid="rt-m-file-dialog" role="dialog" aria-modal="true"><h2>Выбрать приложения Windows</h2><p>Программы Windows (*.exe)</p>${r.manual.fileDialog.files.map((f) => `<button type="button" class="w1412-ex-file-option" data-action="1412-rt-m-file-add" data-file="${esc(f)}" data-testid="rt-m-file-${esc(f)}">${esc(f)}</button>`).join('')}<div class="w1412-rt-editor-footer"><button type="button" class="w1412-rt-btn" data-action="1412-rt-m-file-cancel" data-testid="rt-m-file-cancel">Отмена</button></div></div></div>`;
    }
    return html;
  }

  M.win1412routingview = { routesView, overlays };
})(typeof globalThis !== 'undefined' ? globalThis : this);
