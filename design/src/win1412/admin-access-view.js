/* Windows 1.4.12 — modern admin roles / invitations / sessions view. Local synthetic model. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const A = M.win1412adminaccess;
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  function listView(state, record) {
    const a = record.access, ui = a.ui;
    const rows = a.clients.map((row) => `<button type="button" class="w1412-inv-row" role="option" aria-label="${esc(A.displayLabel(row))}" data-action="1412-adm-client-edit" data-id="${esc(row.id)}" data-testid="adm-client-${esc(row.id)}">
      <span class="w1412-inv-icon" aria-hidden="true">${esc(A.initialOf(row))}</span>
      <span class="w1412-inv-info"><span class="w1412-inv-name">${esc(row.hasDetails ? row.name : 'ID ' + row.id)}</span><span class="w1412-inv-access">${esc(A.accessLabel(row))}</span></span>
      <span class="w1412-inv-count">${esc(A.countLabel(row))}</span>
    </button>`).join('');
    const empty = a.clients.length ? '' : '<div class="w1412-sv-empty" data-testid="adm-clients-empty">Приглашений пока нет</div>';
    const error = ui.refreshError ? `<div class="w1412-sv-error" role="alert" data-testid="adm-clients-error">${esc(ui.refreshError)}</div>` : '';
    const settings = ui.settingsOpen ? `<div class="w1412-settings-controls" data-testid="adm-clients-settings-controls">
      <label class="w1412-settings-field" for="adm-max-sessions">Максимум подключений сервера (1–512)
        <input id="adm-max-sessions" type="text" inputmode="numeric" data-change="1412-adm-max-sessions" data-testid="adm-max-sessions" value="${esc(ui.maxSessionsDraft)}" autocomplete="off">
      </label>
      <button type="button" class="w1412-btn" data-action="1412-adm-clients-settings-save" data-testid="adm-clients-save-limit">Сохранить лимит сервера</button>
    </div>` : '';
    return `<div class="w1412-clients-root w1412-adm-clients" data-testid="invitations-root" data-adm-view="clients">
      <div class="w1412-clients-list-pane">
        <div class="w1412-clients-toolbar">
          <button type="button" class="w1412-btn is-primary-quick is-new-invite" data-action="1412-adm-client-new" data-testid="adm-client-new">Новое приглашение</button>
          <button type="button" class="w1412-btn is-refresh-invites" data-action="1412-adm-client-refresh" data-testid="adm-client-refresh">Обновить приглашения</button>
          ${ui.lastRefresh ? `<span class="w1412-refresh-note" data-testid="adm-clients-refresh-note">Обновлено ${esc(ui.lastRefresh)}</span>` : ''}
        </div>
        ${error}
        <div class="w1412-inv-list-wrap">
          <div class="w1412-inv-list" role="listbox" aria-label="Приглашения" aria-orientation="vertical" tabindex="0" data-testid="adm-clients-list">${rows}${empty}</div>
          <div class="w1412-inv-scroll-thumb" aria-hidden="true" data-testid="adm-clients-scroll-thumb"></div>
        </div>
      </div>
      <div class="w1412-settings-group">
        <div class="w1412-inv-summary">
          <div class="w1412-limit-title" data-testid="adm-clients-general-limit">Общий лимит · ${esc(record.settings.maxSessions)}</div>
          <button type="button" class="w1412-btn w1412-config-btn" data-action="1412-adm-clients-settings-toggle" data-testid="adm-clients-configure" aria-expanded="${!!ui.settingsOpen}">${ui.settingsOpen ? 'Свернуть' : 'Настроить'}</button>
        </div>
        ${settings}
      </div>
    </div>`;
  }

  function editorView(state, record) {
    const a = record.access, ui = a.ui, row = A.currentClient(record), d = ui.draft;
    const cap = A.caps(record), isNew = !row, editable = !(row && !row.hasDetails);
    const title = isNew ? 'Новое приглашение' : !editable ? 'Сведения недоступны' : 'Изменить приглашение';
    const identity = isNew ? 'ID будет создан после выдачи' : 'ID ' + esc(row.id) + (row.hasDetails ? ' · ревизия ' + esc(row.revision) : '');
    const daysLabel = isNew ? 'Срок в днях (от 1)' : 'Срок в днях (0 — бессрочно, пусто — без изменения)';
    const days = cap.client_expiry ? `<label class="w1412-field w1412-field-days"><span>${esc(daysLabel)}</span><input type="text" inputmode="numeric" data-change="1412-adm-client-days" data-testid="adm-client-days" value="${esc(d.days)}" autocomplete="off"${editable ? '' : ' disabled'}></label>` : '';
    const role = A.roleVisible(record) ? `<label class="w1412-check w1412-editor-check"><input type="checkbox" data-change="1412-adm-client-role" data-testid="adm-role"${d.role ? ' checked' : ''}${A.roleDisabled(record) ? ' disabled' : ''}> Администратор</label>
      <div class="w1412-sv-hint" data-testid="adm-role-hint">${esc(A.roleHint(record))}</div>` : '';
    let actions = '';
    if (editable) {
      actions += `<button type="button" class="w1412-btn is-primary-quick" data-action="1412-adm-client-save" data-testid="adm-client-save">${esc(A.saveLabel(record))}</button>`;
      if (!isNew) {
        const cancelClaim = A.cancelClaim(record);
        if (!cancelClaim) {
          const noSessions = !row.pending && row.sessions <= 0;
          if (!row.pending) actions += `<button type="button" class="w1412-btn" data-action="1412-adm-client-disconnect" data-testid="adm-client-disconnect"${noSessions ? ' disabled' : ''}>Отключить текущие сеансы…</button>`;
          actions += `<button type="button" class="w1412-btn" data-action="1412-adm-client-revoke" data-testid="adm-client-revoke">Отозвать доступ…</button>`;
        }
      }
    }
    return `<div class="w1412-clients-root w1412-adm-clients" data-testid="adm-client-editor" data-adm-client="${esc(isNew ? 'new' : row.id)}">
      <div class="w1412-editor ${isNew ? "w1412-issue" : ""}">
        <button type="button" class="w1412-btn w1412-editor-back" data-action="1412-adm-client-back" data-testid="adm-client-back">‹ К приглашениям</button>
        <h2 class="w1412-editor-title" data-testid="adm-editor-title">${esc(title)}</h2>
        <div class="w1412-editor-identity" data-testid="adm-editor-identity">${identity}</div>
        <div class="w1412-editor-grid">
          <label class="w1412-field"><span>Имя устройства или получателя</span><input type="text" data-change="1412-adm-client-name" data-testid="adm-client-name" value="${esc(d.name)}" autocomplete="off"${editable ? '' : ' disabled'}></label>
          <label class="w1412-field w1412-field-limit"><span>Лимит подключений (0 — общий)</span><input type="text" inputmode="numeric" data-change="1412-adm-client-limit" data-testid="adm-client-limit" value="${esc(d.limit)}" autocomplete="off"${editable ? '' : ' disabled'}></label>
          ${days}
          ${isNew && role ? '<div class="w1412-issue-role">' + role + '</div>' : ''}
        </div>
        ${isNew ? '' : role}
        <div class="w1412-editor-error" role="alert" data-testid="adm-editor-error">${esc(ui.error || '')}</div>
        <div class="w1412-editor-actions">${actions}</div>
      </div>
    </div>`;
  }

  function clientsView(state) {
    const record = A.selected(state);
    if (!record || !record.access) return '<div class="w1412-clients-root" data-testid="invitations-root"></div>';
    return record.access.ui.mode === 'edit' ? editorView(state, record) : listView(state, record);
  }

  function sessionsView(state, record) {
    const a = record.access, ui = a.ui, total = a.sessions.length;
    const pages = Math.max(1, Math.ceil(total / A.PAGE_SIZE));
    const page = Math.max(0, Math.min(pages - 1, ui.sessionPage || 0));
    const rows = a.sessions.slice(page * A.PAGE_SIZE, page * A.PAGE_SIZE + A.PAGE_SIZE);
    const error = ui.refreshError ? `<div class="w1412-sv-error" role="alert" data-testid="adm-sessions-error">${esc(ui.refreshError)}</div>` : '';
    const cards = rows.map((row) => `<div class="w1412-vps-card w1412-sv-session-card" data-testid="adm-session-${esc(row.id)}">
      <div class="w1412-sv-session-title">${esc(row.client)}</div>
      <div class="w1412-sv-session-status">${esc(row.active ? 'Активен' : 'Ожидает подключения')} · UDP ${esc(row.protocol)}</div>
      ${row.self ? '<div class="w1412-sv-session-self">Ваш сеанс</div>' : row.canDisconnect === false ? '<div class="w1412-sv-session-self">Собственный VPN-клиент сервера — отключение недоступно</div>' : `<button type="button" class="w1412-btn w1412-sv-danger" data-action="1412-adm-session-disconnect" data-id="${esc(row.id)}" data-testid="adm-session-disconnect-${esc(row.id)}">Отключить</button>`}
    </div>`).join('');
    const pager = total ? `<div class="w1412-adm-pager" data-testid="adm-sessions-pager">
      <button type="button" class="w1412-btn" data-action="1412-adm-sessions-prev" data-testid="adm-sessions-prev"${page <= 0 ? ' disabled' : ''}>‹ Назад</button>
      <span data-testid="adm-sessions-page">Страница ${page + 1} из ${pages}</span>
      <button type="button" class="w1412-btn" data-action="1412-adm-sessions-next" data-testid="adm-sessions-next"${page >= pages - 1 ? ' disabled' : ''}>Далее ›</button>
    </div>` : '';
    return `<div class="w1412-clients-root w1412-sv-section w1412-adm-sessions" data-testid="admin-section-sessions" data-adm-modern="sessions">
      <div class="w1412-sv-section-head"><h2 data-testid="sv-sessions-heading">Сеансы · ${total}</h2><button type="button" class="w1412-btn" data-action="1412-adm-session-refresh" data-testid="adm-sessions-refresh">Обновить сеансы</button></div>
      ${error}
      ${total ? `<div class="w1412-sv-session-list">${cards}</div>${pager}` : '<div class="w1412-sv-detail" data-testid="adm-sessions-empty">Открытых сеансов нет.</div>'}
    </div>`;
  }

  function overlays(state) {
    const record = A.selected(state), a = record && record.access;
    if (!a || !a.ui.confirm) return '';
    const c = a.ui.confirm;
    return `<div class="w1412-boundary-backdrop w1412-sv-dialog-backdrop"><div class="w1412-boundary-dialog w1412-sv-dialog" role="dialog" aria-modal="true" data-testid="adm-confirm-dialog" data-kind="${esc(c.kind)}">
      <h2 data-testid="adm-confirm-title">Приглашения</h2>
      <p class="w1412-sv-confirm-message" data-testid="adm-confirm-message">${esc(A.confirmMessage(c, record))}</p>
      <div class="w1412-sv-dialog-actions"><button type="button" class="w1412-btn is-primary-quick" data-action="1412-adm-confirm-yes" data-testid="adm-confirm-submit">${esc(A.confirmLabel(c))}</button><button type="button" class="w1412-btn" data-action="1412-adm-confirm-no" data-testid="adm-confirm-cancel">Отмена</button></div>
    </div></div>`;
  }

  M.win1412adminaccessview = { clientsView, sessionsView, overlays };
})(typeof globalThis !== 'undefined' ? globalThis : this);
