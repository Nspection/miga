/* Windows 1.4.12 — G-10: HasPending/CheckAdminOutcome/InvitationWindow/ServerAdminOperations (локальная имитация). */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  function ops(record) { if (!record) return []; if (!Array.isArray(record.pendingOps)) record.pendingOps = []; return record.pendingOps; }
  function hasPending(record) { return ops(record).length > 0; }
  function hasSeveral(record) { return ops(record).length > 1; }
  function pendingStatus(record) {
    const list = ops(record); if (!list.length) return '';
    const it = list[0];
    return (it.issuedInvitation ? 'Приглашение выдано.' : 'Исход операции не подтверждён.') + ' Идентификатор ' + it.id + '.' + (list.length > 1 ? ' Всего операций для проверки: ' + list.length + '.' : '');
  }
  function pendingAction(record) { const it = ops(record)[0]; return it && it.issuedInvitation ? 'Открыть приглашение' : 'Проверить исход'; }
  function canRecoverIssuance(record) {
    const it = ops(record)[0];
    return !!(it && it.scope === 'client' && it.operation === 'add' && it.idempotentIssuance === true && !it.issuedInvitation);
  }
  function requiredCheckInitiator(record) {
    const it = ops(record)[0];
    return it && (canRecoverIssuance(record) || it.scope === 'control_ports') ? it.initiator || null : null;
  }
  function currentInitiator(record) {
    const ci = M.win1412adminremoval && M.win1412adminremoval.channelIdentity(record);
    if (!ci) return null;
    return ci.kind === 'ssh' ? 'ssh' : (ci.initiator || null);
  }
  function nextId(record) { const n = ((record && record.pendingSeq) || 0) + 1; if (record) record.pendingSeq = n; return n.toString(16).padStart(32, '0'); }
  function addPending(record, item) {
    const payload = Object.assign({ id: nextId(record), scope: 'server', operation: 'restart', issuedInvitation: false }, item || {});
    if (!payload.initiator) payload.initiator = currentInitiator(record) || 'unknown';
    if (payload.scope === 'server' && payload.operation === 'restart' && !payload.initialInstance && record.service) payload.initialInstance = record.service.instanceId || null;
    ops(record).push(payload); return record.pendingOps;
  }
  function notice(state, text, kind, title) { if (state && state.serversAdmin) state.serversAdmin.notice = { title: title || 'Исход операции', text, kind: kind || 'warning' }; }
  function acknowledgeInvitation(record, issuedId) {
    const list = ops(record); const idx = list.findIndex((x) => x.id === issuedId && x.issuedInvitation);
    if (idx < 0) return false; list.splice(idx, 1); return true;
  }
  function checkOutcome(state, record, options) {
    const opts = options || {}, list = ops(record); if (!list.length) return false;
    const item = list[0];
    if (item.issuedInvitation) {
      const issued = item.issuedInvitation;
      try {
        if (!issued || !issued.id || !String(issued.value || '').trim()) throw new Error('Некорректные данные приглашения.');
        if (M.win1412servers && typeof M.win1412servers.parseInvitation === 'function') M.win1412servers.parseInvitation(String(issued.value).trim());
        const shown = opts.openInvitation ? opts.openInvitation(issued, record) : false;
        if (!shown) throw new Error('Окно приглашения не показано.');
        const modal = state && state.serversAdmin && state.serversAdmin.modal;
        if (!modal || modal.type !== 'issued-invitation' || modal.cardId !== record.id || !modal.issued || modal.issued.id !== issued.id || !String(modal.issued.value || '').trim()) throw new Error('Окно приглашения не подготовлено.');
        // ContentRendered-аналог: элемент остаётся до фактической отрисовки (afterRender проверит DOM/cardId/issued.Id/value).
        record.pendingInvitationAck = { cardId: record.id, issuedId: issued.id, value: String(issued.value).trim() };
        return true;
      } catch (e) {
        notice(state, 'Не удалось показать приглашение. Операция сохранена в очереди.', 'warning', 'Приглашение');
        return false;
      }
    }
    if (canRecoverIssuance(record)) {
      if (opts.recover !== true) { notice(state, 'Требуется подтверждение запроса результата выдачи.', 'info'); return false; }
      const live = currentInitiator(record); const it = list[0];
      if (!live || item.initiator !== live) { notice(state, 'Не удалось проверить исход в исходном канале. Проверьте соединение и повторите.', 'warning'); return false; }
      record.lastAdminOperationRequest = { id: item.id, scope: item.scope, operation: item.operation };
      if (item.recoverOutcome === 'unknown') { notice(state, 'Исход операции не подтверждён. Повторите проверку.', 'warning'); return false; }
      const issuedData = { name: (record.displayName || 'Сервер MIGA') + ' · приглашение', host: record.host || '203.0.113.1', firstPort: 10000, lastPort: 15000, profileId: M.win1412servers.makeHex('issued-admin-' + item.id), fingerprint: M.win1412servers.makeHex('issued-fp-' + item.id), clientId: 'client-' + M.win1412servers.makeHex('issued-client-' + item.id).slice(0, 16), admin: true, deviceBound: true, claim: true };
      item.issuedInvitation = { id: item.id, value: 'MIGA-INVITE:' + JSON.stringify(issuedData), adminRole: true, label: 'Одноразовое приглашение администратора' };
      return checkOutcome(state, record, opts);
    }
    const live = currentInitiator(record);
    if (!live) { notice(state, 'Не удалось проверить исход: канал недоступен. Повторите после восстановления связи.', 'warning'); return false; }
    if (item.scope === 'control_ports' && item.initiator && item.initiator !== live) { notice(state, 'Исход операции не подтверждён: исходный канал недоступен.', 'warning'); return false; }
    if (item.scope === 'server' && item.operation === 'restart') {
      const inst = record.service && record.service.instanceId;
      if (!(record.service && record.service.running === true && item.initialInstance && inst && inst !== item.initialInstance)) { notice(state, 'Исход операции не подтверждён. Повторите проверку.', 'warning'); return false; }
      list.shift(); notice(state, 'Перезапуск подтверждён. Служба работает.', 'success'); return true;
    }
    if (item.scope === 'server' && (item.operation === 'pause' || item.operation === 'start')) {
      if (!record.service) { notice(state, 'Исход операции не подтверждён. Повторите проверку.', 'warning'); return false; }
      list.shift(); notice(state, record.service.paused ? 'VPN остановлен.' : 'VPN работает.', 'success'); return true;
    }
    if (item.checkResult === 'confirmed') { list.shift(); notice(state, 'Состояние сервера соответствует запросу.', 'success'); return true; }
    notice(state, 'Исход операции не подтверждён. Повторите проверку.', 'warning'); return false;
  }
  function next(state, record) { const list = ops(record); if (list.length < 2) return false; list.push(list.shift()); notice(state, 'Выбрана следующая операция для проверки.', 'info'); return true; }
  function afterRender(state, root) {
    if (!state || !state.serversAdmin || !Array.isArray(state.serversAdmin.records)) return false;
    let acked = false;
    for (const record of state.serversAdmin.records) {
      const ack = record.pendingInvitationAck; if (!ack) continue;
      record.pendingInvitationAck = null;
      const modal = state.serversAdmin.modal;
      if (!modal || modal.type !== 'issued-invitation' || modal.cardId !== ack.cardId || !modal.issued || modal.issued.id !== ack.issuedId || String(modal.issued.value || '').trim() !== ack.value || !ack.value) continue;
      try {
        const dialog = root && root.querySelector && root.querySelector('[data-testid="sv-dialog"][data-dialog-type="issued-invitation"]');
        const valueEl = dialog && dialog.querySelector && dialog.querySelector('[data-testid="issued-invitation-value"]');
        if (!dialog || !valueEl || !valueEl.dataset || valueEl.dataset.cardId !== ack.cardId || valueEl.dataset.issuedId !== ack.issuedId || String(valueEl.textContent == null ? valueEl.value : valueEl.textContent).trim() !== ack.value) continue;
        if (typeof dialog.getBoundingClientRect === 'function') { const rect = dialog.getBoundingClientRect(); if (!(rect.width > 0 && rect.height > 0)) continue; }
        if (acknowledgeInvitation(record, ack.issuedId)) acked = true;
      } catch (e) { /* сорванная отрисовка: элемент остаётся в очереди */ }
    }
    return acked;
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
  function view(state, record) {
    const list = ops(record); if (!list.length) return '';
    return `<div class="w1412-sv-pending" data-testid="admin-pending-block"><div class="w1412-sv-hint" data-testid="admin-pending-status">${esc(pendingStatus(record))}</div><div class="w1412-sv-actions-row"><button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="pending-action" data-id="${esc(record.id)}" data-testid="admin-pending-action">${esc(pendingAction(record))}</button>${hasSeveral(record) ? `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="pending-next" data-id="${esc(record.id)}" data-testid="admin-pending-next">Следующая операция</button>` : ''}</div></div>`;
  }
  M.win1412adminoperations = { ops, hasPending, hasSeveral, pendingStatus, pendingAction, canRecoverIssuance, requiredCheckInitiator, currentInitiator, nextId, addPending, acknowledgeInvitation, checkOutcome, next, view, afterRender };
})(typeof globalThis !== 'undefined' ? globalThis : this);
