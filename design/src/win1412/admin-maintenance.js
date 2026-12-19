/* Windows 1.4.12 — G-07: локальная имитация обновления/установки службы MIGA на VPS.
   Источник: ManagedServerViewModel.UpdateServerInternalAsync/InstallServerAsync,
   ServerUpdateJob.RunAsync, ServerBundle.UploadPackageAsync, ServerAdministrationCard.ShowInstallation/CanUpdateViaInvitation.
   Реальной сети, SSH, файлов и установки нет. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  let notify = null;
  let stateGetter = null;
  let jobSeq = 0;

  const SSH_UPDATE_STEPS = [
    { key: 'bundle', label: 'Проверка комплекта и доступности обновления…', progress: 8, cancelable: true },
    { key: 'staging', label: 'Подготовка временной папки на VPS…', progress: 18, cancelable: true },
    { key: 'upload', label: 'Передача и проверка комплекта Linux…', progress: 42, cancelable: true },
    { key: 'backup', label: 'Резервное копирование и обновление службы на VPS…', progress: 70, cancelable: false },
    { key: 'verify', label: 'Проверка состояния службы…', progress: 92, cancelable: false }
  ];
  const SSH_INSTALL_STEPS = [
    { key: 'bundle', label: 'Проверка комплекта и прав на установку…', progress: 8, cancelable: true },
    { key: 'staging', label: 'Подготовка временной папки на VPS…', progress: 18, cancelable: true },
    { key: 'upload', label: 'Передача и проверка комплекта Linux…', progress: 42, cancelable: true },
    { key: 'install', label: 'Установка и запуск службы на VPS…', progress: 70, cancelable: false },
    { key: 'verify', label: 'Проверка службы и приглашения администратора…', progress: 92, cancelable: false }
  ];
  const VPN_STEPS = [
    { key: 'bundle', label: 'Проверка комплекта и доступности обновления…', progress: 10, cancelable: true },
    { key: 'request', label: 'Ожидаем подтверждения сервера…', progress: 36, cancelable: false },
    { key: 'poll', label: 'Ожидаем завершения обновления на сервере…', progress: 72, cancelable: false },
    { key: 'verify', label: 'Проверка результата обновления…', progress: 94, cancelable: false }
  ];

  function fresh() {
    return {
      status: 'idle', kind: '', flow: '', step: 0, progress: 0, steps: [], jobId: 0, attempts: 0,
      error: '', resultText: '', pending: null, timerId: null, cancelled: false,
      failAt: '', nextOutcome: '', bundleAvailable: true
    };
  }
  function ensure(record) { if (record && !record.maintenance) record.maintenance = fresh(); return record && record.maintenance; }
  function attach(record) { ensure(record); }
  function setNotifier(fn, getter) { notify = fn; stateGetter = getter || null; }
  function notice(state, title, text, kind) {
    if (state && state.serversAdmin) state.serversAdmin.notice = { title, text, kind: kind || 'success' };
  }
  function hasConfirmedSsh(record) {
    if (!record) return false;
    if (Array.isArray(record.sshOwners) && M.win1412adminowners) return M.win1412adminowners.hasConfirmedSsh(record);
    if (record.sshConfirmed !== undefined) return !!record.sshConfirmed;
    return !!record.hasSsh;
  }
  function isVpnUpdate(record) {
    if (record && M.win1412adminconditions) return !!( !hasConfirmedSsh(record) && M.win1412adminconditions.supports(record, 'vpn_update'));
    const c = record && record.access && record.access.capabilities;
    return !!(record && !hasConfirmedSsh(record) && c && c.vpn_update === true);
  }
  function canInstall(record) {
    return !!(record && record.showInstallation && !record.timedOut && record.savedCard !== false && !record.editingOwner &&
      !record.draft && record.isAvailable !== false && hasConfirmedSsh(record) && !record.showDashboard);
  }
  function available(record, kind) {
    if (!record) return false;
    const m = ensure(record);
    if (m.status === 'running' || m.pending) return false;
    if (Array.isArray(record.pendingOps) && record.pendingOps.length > 0) return false;
    if (kind === 'install') return canInstall(record) && !!record.service;
    if (isVpnUpdate(record)) return kind === 'update' || kind === 'reinstall';
    if (kind === 'update') return !!(hasConfirmedSsh(record) && (record.updateAvailable || record.bundleAvailable));
    if (kind === 'reinstall') return !!(hasConfirmedSsh(record) && record.showDashboard !== false && !record.showInstallation && record.service && record.service.version);
    return false;
  }
  function clearTimer(m) { if (m && m.timerId != null) { clearTimeout(m.timerId); m.timerId = null; } }
  function stepOf(record) { const m = ensure(record); return m.steps[m.step] || null; }
  function schedule(record, jobId) {
    const m = ensure(record);
    if (!notify || !m || m.status !== 'running' || m.jobId !== jobId) return;
    m.timerId = setTimeout(function () {
      if (stateGetter && stateGetter() && record.maintenance !== m) return;
      advance(record, stateGetter ? stateGetter() : null);
      if (notify) notify();
      if (m.status === 'running' && m.jobId === jobId) schedule(record, jobId);
    }, 190);
    if (m.timerId && typeof m.timerId.unref === 'function') m.timerId.unref();
  }
  function failMessage(record, kind, step) {
    if (step === 'bundle') {
      if (ensure(record).bundleAvailable === false) return 'В установке MIGA нет комплекта Linux. Установите полный MSI.';
      return 'Проверка комплекта не пройдена. Обновление отменено; служба не изменена.';
    }
    if (step === 'staging') return 'Не удалось подготовить временную папку на VPS. Проверьте SSH и повторите.';
    if (step === 'upload') return 'Не удалось передать или проверить комплект Linux. Проверьте SSH и повторите.';
    if (step === 'backup' || step === 'install') return 'Не удалось обновить службу. Состояние службы не подтверждено; проверьте доступ и повторите.';
    if (step === 'verify') return 'Состояние службы изменилось или не подтверждено. Проверка отменена. Проверьте доступ ещё раз.';
    return 'Не удалось выполнить операцию обслуживания. Повторите попытку.';
  }
  function begin(state, record, kind) {
    if (!record) return false;
    const m = ensure(record); if (!m) return false;
    if (m.status === 'running' || m.pending) return false;
    if (!available(record, kind)) return false;
    m.flow = isVpnUpdate(record) ? 'invitation' : 'ssh';
    m.kind = kind; m.status = 'running'; m.step = 0; m.progress = m.flow === 'invitation' ? VPN_STEPS[0].progress : 0;
    m.steps = m.flow === 'invitation' ? VPN_STEPS : kind === 'install' ? SSH_INSTALL_STEPS : SSH_UPDATE_STEPS;
    m.jobId = ++jobSeq; m.attempts = (m.attempts || 0) + 1; m.error = ''; m.resultText = ''; m.cancelled = false;
    m.progress = m.steps[0].progress;
    if (notify) schedule(record, m.jobId);
    return true;
  }
  function finishSuccess(record, state) {
    const m = ensure(record); clearTimer(m); m.timerId = null; m.status = 'done'; m.progress = 100; m.error = '';
    m.steps = []; m.step = 0; m.pending = null;
    if (m.kind === 'install') {
      record.showInstallation = false; record.showDashboard = true; record.channelLabelOverride = '';
      record.situationOverride = ''; record.service.running = true;
      record.service.version = record.availableUpdate || '1.4.4';
      m.resultText = 'Служба установлена. Проверьте выдачу приглашения для этого устройства.';
      notice(state, 'Установка службы', m.resultText, 'success');
    } else {
      const wasReinstall = m.kind === 'reinstall';
      record.service.version = record.availableUpdate || '1.4.4'; record.service.running = true;
      record.updateAvailable = false; record.situationOverride = '';
      if (M.win1412servers && M.win1412servers.serviceLine) record.diagnostics.statusText = M.win1412servers.serviceLine(record);
      m.resultText = wasReinstall ? 'Служба переустановлена с сохранением данных.' : 'Служба успешно обновлена.';
      notice(state, wasReinstall ? 'Переустановка службы' : 'Обновление службы', m.resultText, 'success');
    }
    // state.version/приложение не меняются: это обновление только службы VPS.
  }
  function finishError(record, state, text) {
    const m = ensure(record); clearTimer(m); m.timerId = null; m.status = 'error'; m.error = text; m.resultText = '';
    notice(state, m.kind === 'install' ? 'Ошибка установки' : 'Ошибка обновления', text, 'error');
  }
  function advance(record, state) {
    const m = ensure(record); if (!m || m.status !== 'running') return false;
    const step = m.steps[m.step]; if (!step) return false;
    if (step.key === 'bundle' && m.bundleAvailable === false) { finishError(record, state, 'В установке MIGA нет комплекта Linux. Установите полный MSI.'); return true; }
    if (m.failAt && m.failAt === step.key) { m.failAt = ''; finishError(record, state, failMessage(record, m.kind, step.key)); return true; }
    if (m.flow === 'invitation') {
      if (step.key === 'request') {
        if (!m.pending) m.pending = { id: 'mnt-' + String(m.jobId).padStart(4, '0'), initiator: 'invitation-admin', kind: m.kind };
        if (m.nextOutcome === 'unknown') { m.nextOutcome = ''; clearTimer(m); m.status = 'unknown'; m.error = 'Исход обновления неизвестен. Подключитесь по тому же приглашению и проверьте результат.'; return true; }
        if (m.nextOutcome === 'lost-reply') m.nextOutcome = '';
      }
      if (step.key === 'poll' && m.nextOutcome) {
        const outcome = m.nextOutcome; m.nextOutcome = '';
        if (outcome === 'failed') {
          m.pending = null; finishError(record, state, 'Сервер сообщил об ошибке обновления. Проверьте журнал MIGA.'); return true;
        }
        if (outcome === 'unknown' || outcome === 'timeout') {
          clearTimer(m); m.status = 'unknown'; m.error = 'Исход обновления неизвестен. Подключитесь по тому же приглашению и проверьте результат.'; return true;
        }
      }
    }
    if (m.step + 1 >= m.steps.length) { finishSuccess(record, state); return true; }
    m.step += 1; m.progress = m.steps[m.step].progress; return true;
  }
  function cancel(state, record) {
    const m = ensure(record); if (!m || m.status !== 'running') return false;
    const step = m.steps[m.step]; if (!step || !step.cancelable) return false;
    clearTimer(m); m.timerId = null; m.status = 'cancelled'; m.progress = 0; m.error = ''; m.cancelled = true;
    m.resultText = 'Подготовка отменена. Изменения не применены.';
    notice(state, 'Обслуживание отменено', m.resultText, 'info');
    return true;
  }
  function retry(state, record) {
    const m = ensure(record); if (!m || !(m.status === 'error' || m.status === 'cancelled')) return false;
    const kind = m.kind; m.status = 'idle'; m.error = ''; m.resultText = ''; m.pending = null; clearTimer(m);
    return begin(state, record, kind);
  }
  function checkOutcome(state, record) {
    const m = ensure(record); if (!m || m.status !== 'unknown' || !m.pending) return false;
    m.status = 'running'; m.error = ''; m.flow = 'invitation'; m.steps = VPN_STEPS; m.step = 2; m.progress = VPN_STEPS[2].progress; m.jobId = ++jobSeq;
    if (notify) schedule(record, m.jobId);
    return true;
  }
  function handleAction(state, action, el) {
    if (!action || !action.startsWith('1412-sv-mnt-')) return false;
    const id = el && el.dataset ? el.dataset.id : '';
    const record = (M.win1412servers && M.win1412servers.findRecord(state, id)) || (M.win1412servers && M.win1412servers.currentCard(state));
    if (!record) return true;
    if (action === '1412-sv-mnt-retry') retry(state, record);
    else if (action === '1412-sv-mnt-check-outcome') checkOutcome(state, record);
    return true;
  }
  function view(state, record) {
    const m = ensure(record); if (!m || (m.status === 'idle' && !m.resultText && !m.error)) return '';
    const step = m.steps[m.step] || null;
    const title = m.kind === 'install' ? 'Установка службы' : m.flow === 'invitation' ? 'Обновление VPN' : 'Обновление службы';
    const active = m.status === 'running';
    let body = '';
    if (active && step) body = `<div class="w1412-sv-maint-stage" data-testid="admin-maintenance-stage">${esc(step.label)}</div><progress class="w1412-sv-maint-progress" data-testid="admin-maintenance-progress" max="100" value="${Number(m.progress) || 0}"></progress>`;
    else if (m.status === 'error') body = `<div class="w1412-sv-error" role="alert" data-testid="admin-maintenance-error">${esc(m.error)}</div>`;
    else if (m.status === 'unknown') body = `<div class="w1412-sv-error" role="alert" data-testid="admin-maintenance-error">${esc(m.error)}</div>`;
    else if (m.status === 'cancelled') body = `<div class="w1412-sv-hint" data-testid="admin-maintenance-result">${esc(m.resultText)}</div>`;
    else if (m.status === 'done') body = `<div class="w1412-sv-hint" data-testid="admin-maintenance-result">${esc(m.resultText)}</div>`;
    let actions = '';
    if (m.status === 'error' || m.status === 'cancelled') actions = `<button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-mnt-retry" data-id="${esc(record.id)}" data-testid="admin-maintenance-retry">${m.kind === 'install' ? 'Повторить установку' : 'Повторить обновление'}</button>`;
    else if (m.status === 'unknown') actions = `<button type="button" class="w1412-btn is-primary-quick" data-action="1412-sv-mnt-check-outcome" data-id="${esc(record.id)}" data-testid="admin-maintenance-check-outcome">Проверить исход обновления</button>`;
    return `<div class="w1412-sv-maint" data-testid="admin-maintenance" data-status="${esc(m.status)}" data-kind="${esc(m.kind)}">
      <div class="w1412-sv-maint-head"><strong data-testid="admin-maintenance-title">${esc(title)}</strong><span data-testid="admin-maintenance-state">${esc(statusLabel(m.status))}</span></div>
      ${body}${actions ? `<div class="w1412-sv-actions-row">${actions}</div>` : ''}
    </div>`;
  }
  function statusLabel(status) {
    return ({ running: 'выполняется', error: 'ошибка', unknown: 'исход неизвестен', cancelled: 'отменено', done: 'готово' })[status] || '';
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }

  M.win1412adminmaintenance = {
    attach, ensure, setNotifier, available, hasConfirmedSsh, isVpnUpdate, canInstall, begin, advance, cancel, retry, checkOutcome, handleAction, view,
    stepOf, statusLabel, fresh: () => fresh()
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
