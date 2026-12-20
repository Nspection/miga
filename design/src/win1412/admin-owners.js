/* Windows 1.4.12 — G-08: несколько SSH-владельцев/адресов карточки VPS.
   Источник: ServerAdministrationCard.Ssh/SshRecords/SshActionServer/OrderedSshRecords/HasConfirmedSsh,
   AdminPanel.xaml.cs AddOwner_Click/ValidateServer/ToggleCardSshAsync, AdminPanel.LocalActions EditOwner_Click.
   Локальная имитация: fingerprint — строка, без реального SSH/ключей/credential store. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  let seq = 0;
  let notify = null;
  let stateGetter = null;

  function setNotifier(fn, getter) { notify = fn; stateGetter = getter || null; }
  function stamp() { return ++seq; }
  function normHost(v) { return String(v || '').trim().toLowerCase().replace(/\.$/, ''); }
  function sameEndpoint(a, b) { return normHost(a.host) === normHost(b.host) && String(a.user || '').trim().toLowerCase() === String(b.user || '').trim().toLowerCase(); }
  function fingerprint(record) {
    if (!record.fingerprint) record.fingerprint = 'local-fp-' + record.id;
    return record.fingerprint;
  }
  function liveConfirmed(record) {
    const fp = fingerprint(record);
    return !!(record.sshOwners || []).some((o) => !!o.connected && !!o.confirmed && o.bindingFingerprint === fp);
  }
  function syncDiagnostics(record) {
    const c = record && record.access && record.access.capabilities; if (!c) return;
    c.ssh_diagnostics = liveConfirmed(record);
  }
  function attach(record) {
    if (!record) return null;
    if (Array.isArray(record.sshOwners)) return record;
    const fp = fingerprint(record);
    const seeds = Array.isArray(record.sshOwnerSeeds) && record.sshOwnerSeeds.length ? record.sshOwnerSeeds : null;
    if (seeds) {
      record.sshOwners = seeds.map((s) => ({
        id: s.id || ('owner-' + record.id + '-' + stamp()), host: s.host || record.host, user: s.user || record.sshUser,
        connected: !!s.connected, confirmed: !!s.confirmed, savedPassword: !!s.savedPassword,
        bindingFingerprint: s.bindingFingerprint !== undefined ? s.bindingFingerprint : (s.confirmed ? fp : '')
      }));
      record.activeOwnerId = (record.sshOwners.find((o) => o.id === (seeds.find((s) => s.active) || seeds[0]).id) || record.sshOwners[0]).id;
    } else if (Array.isArray(record.ownerUsers) && record.ownerUsers.length) {
      record.sshOwners = record.ownerUsers.map((u, i) => ({
        id: 'owner-' + record.id + '-' + i, host: record.host, user: u,
        connected: !!record.sshConnected, confirmed: !!record.sshConnected, savedPassword: true,
        bindingFingerprint: record.sshConnected ? fp : ''
      }));
      record.activeOwnerId = (record.sshOwners.find((o) => o.user === record.sshUser) || record.sshOwners[0]).id;
    } else if (record.hasSsh && record.sshUser) {
      record.sshOwners = [{ id: 'owner-' + record.id + '-0', host: record.host, user: record.sshUser, connected: !!record.sshConnected, confirmed: !!record.sshConnected, savedPassword: true, bindingFingerprint: record.sshConnected ? fp : '' }];
      record.activeOwnerId = record.sshOwners[0].id;
    } else {
      record.sshOwners = []; record.activeOwnerId = null;
    }
    syncCard(record);
    return record;
  }
  function owners(record) { attach(record); return (record && record.sshOwners) || []; }
  function activeOwner(record) { const oo = owners(record); return oo.find((o) => o.id === record.activeOwnerId) || oo[0] || null; }
  function orderedOwners(record) {
    const oo = owners(record); const s = activeOwner(record); if (!s) return [];
    return [s, ...oo.filter((o) => o.id !== s.id)];
  }
  function actionOwner(record) { const oo = orderedOwners(record); return oo.find((o) => o.connected) || oo[0] || null; }
  function hasConfirmedSsh(record) { attach(record); return liveConfirmed(record); }
  function syncCard(record) {
    attach(record);
    const s = activeOwner(record), a = actionOwner(record);
    if (s) { record.hasSsh = true; record.activeOwnerId = s.id; record.host = s.host; record.sshUser = s.user; }
    else { record.hasSsh = false; record.host = record.host || ''; record.sshUser = ''; }
    record.sshConnected = !!(a && a.connected);
    const confirmed = liveConfirmed(record);
    record.sshConfirmed = confirmed;
    syncDiagnostics(record);
    if (record.removed && confirmed && M.win1412adminremoval) {
      record.removed = false;
      record.showInstallation = true; record.showDashboard = false;
      record.siteAvailable = false; record.updateAvailable = false;
      record.channelLabelOverride = ''; record.situationOverride = '';
      if (record.removal) { record.removal.status = 'idle'; record.removal.message = ''; record.removal.error = false; }
      if (record.service) { record.service.running = false; record.service.version = ''; }
    }
  }
  function selectOwner(record, value) {
    const oo = owners(record);
    const o = oo.find((x) => x.id === value) || oo.find((x) => x.user === value);
    if (!o) return false;
    record.activeOwnerId = o.id; syncCard(record); record.situationOverride = '';
    return true;
  }
  function toggleTarget(record) { return actionOwner(record); }
  function toggle(record) {
    const target = toggleTarget(record); if (!target) return false;
    if (target.connected) { target.connected = false; target.confirmed = false; }
    else { target.connected = true; target.confirmed = true; target.bindingFingerprint = fingerprint(record); target.savedPassword = true; }
    record.situationOverride = ''; syncCard(record);
    return true;
  }
  function ownerSession(record) {
    attach(record);
    const target = actionOwner(record);
    if (!target) { beginAdd(record); return true; }
    if (target.connected) { toggle(record); return true; }
    if (target.savedPassword) { toggle(record); return true; }
    beginEdit(record, target.id); return true;
  }
  function afterCredentials(record) { syncCard(record); }
  function duplicateOwner(state, record, draft, except) {
    if (!state || !state.serversAdmin) return false;
    for (const r of state.serversAdmin.records || []) {
      owners(r);
      for (const o of r.sshOwners) {
        if (except && r.id === record.id && o.id === except) continue;
        if (sameEndpoint(o, draft)) return true;
      }
    }
    return false;
  }
  function validate(state, record, draft, except) {
    const host = String(draft.host || '').trim(), user = String(draft.user || '').trim();
    if (!host || !user) return 'Укажите адрес сервера и пользователя SSH.';
    if (duplicateOwner(state, record, { host, user }, except)) return 'Сервер с таким адресом и пользователем SSH уже есть в списке.';
    return '';
  }
  function beginAdd(record) {
    attach(record);
    record.editingOwner = true;
    record.ownerEditor = { mode: 'add', host: record.host || '', user: '', password: '', error: '' };
    return true;
  }
  function beginEdit(record, ownerId) {
    attach(record);
    const o = record.sshOwners.find((x) => x.id === (ownerId || (activeOwner(record) || {}).id)); if (!o) return beginAdd(record);
    record.editingOwner = true;
    record.ownerEditor = { mode: 'edit', id: o.id, host: o.host, user: o.user, password: '', error: '' };
    return true;
  }
  function cancelEditor(record) { attach(record); record.ownerEditor = null; record.editingOwner = false; return true; }
  function saveEditor(state, record) {
    attach(record); const d = record.ownerEditor; if (!d) return false;
    const error = validate(state, record, d, d.id);
    if (error) { d.error = error; return false; }
    const host = String(d.host).trim(), user = String(d.user).trim();
    let target = null;
    if (d.mode === 'edit' && d.id) {
      target = record.sshOwners.find((x) => x.id === d.id); if (!target) { d.error = 'Запись SSH больше не существует.'; return false; }
      target.host = host; target.user = user; target.connected = false; target.confirmed = false; target.bindingFingerprint = '';
    } else {
      target = { id: 'owner-' + record.id + '-' + stamp(), host, user, connected: false, confirmed: false, savedPassword: false, bindingFingerprint: '' };
      record.sshOwners.push(target); record.activeOwnerId = target.id;
    }
    target.savedPassword = !!String(d.password || '').trim();
    if (target.savedPassword) { target.connected = true; target.confirmed = true; target.bindingFingerprint = fingerprint(record); }
    record.ownerEditor = null; record.editingOwner = false; record.hasSsh = true; syncCard(record); record.situationOverride = '';
    if (M.win1412admindirect) M.win1412admindirect.afterOwnerSaved(record);
    if (state && state.serversAdmin) state.serversAdmin.notice = { title: 'SSH владельца', text: d.mode === 'edit' ? 'Владелец SSH сохранён.' : 'Владелец SSH добавлен.', kind: 'success' };
    return true;
  }
  function handleChange(state, el) {
    const kind = el && el.dataset && el.dataset.change;
    const r = M.win1412servers && (M.win1412servers.currentCard(state) || M.win1412servers.selectedRecord(state));
    if (!r) return false;
    if (kind === '1412-sv-owner') return selectOwner(r, el.value);
    if (kind === '1412-sv-own-host' || kind === '1412-sv-own-user' || kind === '1412-sv-own-password') {
      attach(r); if (!r.ownerEditor) return false;
      const field = kind.slice('1412-sv-own-'.length); r.ownerEditor[field] = String(el.value == null ? '' : el.value); r.ownerEditor.error = '';
      return true;
    }
    return false;
  }
  function handleAction(state, action, el) {
    if (!action || !action.startsWith('1412-sv-own-')) return false;
    const id = el && el.dataset ? el.dataset.id : '';
    const r = (M.win1412servers && M.win1412servers.findRecord(state, id)) || (M.win1412servers && M.win1412servers.currentCard(state));
    if (!r) return true;
    if (action === '1412-sv-own-cancel') cancelEditor(r);
    else if (action === '1412-sv-own-save') saveEditor(state, r);
    return true;
  }
  function statusOf(o, fp) {
    if (!o.connected) return 'не подключён';
    if (o.confirmed && o.bindingFingerprint && o.bindingFingerprint === fp) return 'подключён · привязка к карточке';
    return 'подключён · привязка не подтверждена';
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
  function view(state, record, sshPicker='') {
    attach(record);
    const oo = orderedOwners(record), active = activeOwner(record), act = actionOwner(record);
    const legacy = !!(record.ownerUsers && !record.sshOwnerSeeds);
    let html = '';
    if (record.sshOwners.length > 1) html += `<label class="w1412-sv-field"><span>Запись SSH</span><select data-change="1412-sv-owner" data-testid="admin-owner-select">${oo.map((o) => `<option value="${esc(legacy ? o.user : o.id)}" ${active && o.id === active.id ? 'selected' : ''}>${esc(o.user)}@${esc(o.host)}:22</option>`).join('')}</select></label>`;
    if (record.sshOwners.length) html += `<div class="w1412-sv-owner-list" data-testid="owner-list">${oo.map((o) => `<div class="w1412-sv-owner-line" data-testid="owner-record-${esc(o.id)}" data-active="${active && o.id === active.id}" data-connected="${!!o.connected}" data-confirmed="${!!(o.connected && o.confirmed && o.bindingFingerprint === record.fingerprint)}" data-action-owner="${act && o.id === act.id}"><strong>${esc(o.user)}@${esc(o.host)}:22</strong><span>${esc(statusOf(o, record.fingerprint))}</span></div>`).join('')}</div>`;
    if (record.ownerEditor) {
      const d = record.ownerEditor;
      html += `<div class="w1412-sv-owner-editor" data-testid="owner-editor"><h4>Реквизиты SSH</h4>
        <label class="w1412-sv-field"><span>Адрес сервера</span><input type="text" data-change="1412-sv-own-host" data-testid="owner-editor-host" value="${esc(d.host)}" autocomplete="off"></label>
        <label class="w1412-sv-field"><span>Логин SSH</span><input type="text" data-change="1412-sv-own-user" data-testid="owner-editor-user" value="${esc(d.user)}" autocomplete="off"></label>
        <label class="w1412-sv-field"><span>Пароль SSH</span><input type="password" data-change="1412-sv-own-password" data-testid="owner-editor-password" value="${esc(d.password || '')}" autocomplete="off"></label>
        ${sshPicker}
        <div class="w1412-sv-hint">Меняются данные на устройстве, пароль на сервере останется прежним.</div>
        <div class="w1412-sv-error" role="alert" data-testid="owner-editor-error">${esc(d.error || '')}</div>
        <div class="w1412-sv-actions-row"><button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-own-save" data-id="${esc(record.id)}" data-testid="owner-editor-save">Сохранить сервер</button><button type="button" class="w1412-btn" data-action="1412-sv-own-cancel" data-id="${esc(record.id)}" data-testid="owner-editor-cancel">Отмена</button></div>
      </div>`;
    }
    return `<div class="w1412-sv-owners" data-testid="owner-model">${html}</div>`;
  }

  M.win1412adminowners = { attach, owners, activeOwner, orderedOwners, actionOwner, hasConfirmedSsh, syncCard, selectOwner, toggle, ownerSession, afterCredentials, beginAdd, beginEdit, cancelEditor, saveEditor, handleChange, handleAction, view, validate, duplicateOwner, normHost, statusOf, setNotifier };
})(typeof globalThis !== 'undefined' ? globalThis : this);
