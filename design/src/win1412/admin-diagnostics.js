/*
 * Windows 1.4.12 — modern administration diagnostics (synthetic, in-memory).
 * Source: ServerManagementWindow.cs (ShowDetails, UDP probe loop, sync_time), ServerDiagnosticsWindow.cs.
 * No socket, SSH, network request, server or clock is touched by this model.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const BASE_EPOCH = Math.floor(Date.UTC(2026, 11, 18, 12, 0, 0) / 1000);
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  let notifyRender = null, stateGetter = null;
  function setNotifier(fn, getter) { notifyRender = fn; stateGetter = getter || null; }
  function isModernRecord(record) { return !!(record && record.diag && record.access && record.access.enabled); }
  function isModern(state) {
    if (M.win1412adminaccess && !M.win1412adminaccess.modernAllowed(state)) return false;
    const r = M.win1412servers.selectedRecord(state);
    return !!r && isModernRecord(r) && state.adminSection === 'diagnostics';
  }
  function cap(record) { return (record.access && record.access.capabilities) || {}; }
  function attach(record) {
    record.diag = {
      server: {
        running: record.service ? record.service.running : true, version: (record.service && record.service.version) || '1.4.4',
        interface: 'MIGA TUN', udp_receive_errors: 0, udp_send_errors: 2, tun_read_errors: 0, tun_write_errors: 1,
        udp_sent: 1234, tun_written: 2048, unix_time: BASE_EPOCH, ntp_synchronized: null, sync_request: '',
        udpReports: true, sshDiagnostics: false
      },
      udp: { low: '0', high: '', label: '', mode: '', endpoint: '', report: '', running: false, tested: 0, total: 0, known: 0, delivered: 0, returned: 0, sent: 0, jobId: 0, timerId: null, outcome: 'ok', batch: 1, first: 0, last: 0 },
      statusText: '', networkText: '', timeText: '', syncConfirm: false
    };
    if (record.access && record.access.capabilities) {
      const c = record.access.capabilities;
      const ssh = Array.isArray(record.sshOwners) && M.win1412adminowners ? M.win1412adminowners.hasConfirmedSsh(record) : (record.kind !== 'vpn' && record.hasSsh !== false);
      c.udp_probe_report = c.udp_probe_report !== false && c.management !== false;
      c.udp_probe_port = c.udp_probe_port !== false && c.management !== false;
      c.ssh_diagnostics = c.ssh_diagnostics !== false && ssh;
      c.session_self = c.session_self !== false;
    }
  }
  function liveSessions(record) {
    if (record.access && Array.isArray(record.access.sessions)) return record.access.sessions.length;
    return (record.sessions || []).length;
  }
  function statusReport(record) {
    const s = record.diag ? record.diag.server : { running: false, version: '1.4.4' };
    return 'Служба ' + (s.running ? 'запущена' : 'остановлена') + '. Версия ' + s.version + '. Сеансов ' + liveSessions(record) + ' из ' + ((record.settings && record.settings.maxSessions) || 64) + '.';
  }
  function networkReport(record) {
    const s = record.diag.server;
    const counters = s.udp_sent != null && s.tun_written != null ? '\nОтправлено UDP · ' + s.udp_sent + '   Записано TUN · ' + s.tun_written : '';
    return 'Интерфейс ' + s.interface + '\nОшибки UDP (приём / отправка): ' + s.udp_receive_errors + ' / ' + s.udp_send_errors +
      '\nОшибки TUN (чтение / запись): ' + s.tun_read_errors + ' / ' + s.tun_write_errors + counters;
  }
  function formatUtc(epoch) { return new Date((Number(epoch) || 0) * 1000).toISOString().replace(/\.\d{3}Z$/, 'Z').replace('T', ' '); }
  function timeReport(record) {
    const s = record.diag.server;
    const ntp = s.ntp_synchronized === true ? 'подтверждена' : s.ntp_synchronized === false ? 'не подтверждена' : 'состояние недоступно';
    const sync = s.sync_request === 'running' ? 'Запрос выполняется.' : s.sync_request === 'requested' ? 'Команда синхронизации выполнена.' : s.sync_request === 'failed' ? 'Команда синхронизации завершилась с ошибкой.' : '';
    return 'Время сервера: ' + formatUtc(s.unix_time) + '\nСинхронизация NTP: ' + ntp + '. ' + sync;
  }
  function ensure(record) {
    const d = record && record.diag; if (!d) return;
    if (!d.statusText) d.statusText = statusReport(record);
    if (!d.networkText) d.networkText = '';
    if (!d.timeText) d.timeText = '';
  }
  const UDP_RANGE_ERROR = 'Укажите порт или диапазон от 1024 до 65535. Для автоматического выбора введите 0 без конца диапазона.';
  function parseRange(start, end) {
    const a = String(start == null ? '' : start).trim(), b = String(end == null ? '' : end).trim();
    if (!/^\d+$/.test(a)) return null;
    const first = Number(a); let last;
    if (b === '') last = first;
    else if (/^\d+$/.test(b)) last = Number(b);
    else return null;
    if (first === 0 && b === '') return { first: 0, last: 0 };
    if (first >= 1024 && first <= last && last <= 65535) return { first, last };
    return null;
  }
  function clearTimer(ud) { if (ud.timerId != null) { clearTimeout(ud.timerId); ud.timerId = null; } }
  function finishUdp(record) {
    const ud = record.diag.udp; ud.running = false; clearTimer(ud);
  }
  function startUdp(state, record, mode) {
    const d = record.diag, ud = d.udp; if (ud.running) return true;
    const c = cap(record);
    const low = mode === 'quick' ? '0' : ud.low, high = mode === 'quick' ? '' : ud.high;
    const range = parseRange(low, high);
    if (!range) { ud.report = UDP_RANGE_ERROR; return true; }
    const ssh = !!c.ssh_diagnostics;
    const selectServerPort = mode === 'server' && !ssh;
    const first = mode === 'quick' ? 0 : range.first, last = mode === 'quick' ? 0 : range.last;
    const total = mode === 'quick' ? 1 : selectServerPort ? 1 : last - first + 1;
    const label = mode === 'quick' ? 'Быстрая проверка' : mode === 'server' ? 'Порт сервера' : 'Порт Windows';
    ud.mode = mode; ud.label = label; ud.first = first; ud.last = last; ud.total = total; ud.tested = 0; ud.known = 0; ud.delivered = 0; ud.returned = 0; ud.sent = 0;
    ud.running = true; ud.jobId = (ud.jobId || 0) + 1; ud.outcome = d.nextUdpOutcome || 'ok'; ud.batch = Math.max(1, Math.ceil(total / 8));
    ud.endpoint = mode === 'quick' ? 'Быстрая проверка · Windows 51000 ↔ ' + record.host + ':10000' : mode === 'server' ? 'Порт сервера · Windows 51000 ↔ ' + record.host + ':' + (selectServerPort ? 10000 : first) : 'Порт Windows · Windows ' + first + ' ↔ ' + record.host + ':' + (first + 1000);
    ud.report = 'Проверяем UDP · ' + label + ' · выполнено 0 из ' + total;
    scheduleTick(state, record, ud.jobId);
    return true;
  }
  function scheduleTick(state, record, jobId) {
    const ud = record.diag.udp;
    if (!notifyRender) return; // model tests advance explicitly
    ud.timerId = setTimeout(function () {
      if (ud.jobId !== jobId || !ud.running) return;
      if (stateGetter && stateGetter() !== state) return;
      advanceUdp(record);
      if (notifyRender) notifyRender();
      if (ud.running && ud.jobId === jobId) scheduleTick(state, record, jobId);
    }, 140);
    if (ud.timerId && typeof ud.timerId.unref === 'function') ud.timerId.unref();
  }
  function advanceUdp(record) {
    const d = record.diag, ud = d.udp; if (!ud.running) return false;
    const c = cap(record);
    if (ud.outcome === 'timeout') { ud.report = 'Истекло время ожидания. Нет подтверждённых данных о доставке.'; finishUdp(record); return true; }
    if (ud.outcome === 'probe_port_unavailable' || ud.outcome === 'probe_busy' || ud.outcome === 'probe_expired') {
      ud.report = ud.outcome === 'probe_port_unavailable' ? 'Нет свободного порта сервера в этом диапазоне. Выберите другой диапазон.' : ud.outcome === 'probe_busy' ? 'Сервер уже выполняет проверки UDP. Повторите через несколько секунд.' : 'Время проверки истекло. Нет подтверждённых данных о доставке.';
      finishUdp(record); return true;
    }
    if (ud.outcome === 'socket') { ud.report = 'Не удалось открыть UDP-порт. Проверьте, свободен ли он.'; finishUdp(record); return true; }
    const batch = Math.min(ud.batch || 1, ud.total - ud.tested);
    ud.tested += batch;
    const reports = c.udp_probe_report !== false && ud.outcome !== 'no_report';
    if (reports) { ud.known += batch; ud.delivered += batch; ud.sent += batch; ud.returned += batch; }
    else { ud.sent += batch; }
    let text;
    if (ud.known === 0) text = ud.endpoint + ' · портов проверено ' + ud.tested + ' из ' + ud.total + '\nДоставка на сервер не подтверждена. Проверенный ответ не получен.' + (ud.tested > 0 ? '\nБез отчёта сервера · ' + ud.tested : '');
    else {
      text = ud.endpoint + ' · портов проверено ' + ud.tested + ' из ' + ud.total + '\nКлиент → сервер · ' + ud.delivered + ' из ' + ud.known + '\nСервер → клиент · ' + ud.returned + ' из ' + ud.sent;
      if (ud.mode !== 'server' && ud.tested > ud.known) text += '\nБез отчёта сервера · ' + (ud.tested - ud.known);
    }
    ud.report = text;
    if (ud.tested >= ud.total) finishUdp(record);
    return true;
  }
  function cancelUdp(record) {
    const ud = record && record.diag && record.diag.udp; if (!ud || !ud.running) return false;
    finishUdp(record); ud.jobId = (ud.jobId || 0) + 1;
    ud.report = 'Проверка отменена. Проверено портов · ' + ud.tested + '.';
    return true;
  }
  function onSection(record, tab) {
    if (!record || !record.diag) return;
    if (tab === 'diagnostics') ensure(record);
    else if (record.diag.udp.running) cancelUdp(record);
  }
  function handleChange(state, el) {
    const kind = el && el.dataset && el.dataset.change; if (!kind || !kind.startsWith('1412-dg-')) return false;
    const record = M.win1412servers.selectedRecord(state), d = record && record.diag; if (!d) return false;
    if (d.udp.running) return true;
    if (kind === '1412-dg-udp-low') { d.udp.low = String(el.value == null ? '' : el.value); return true; }
    if (kind === '1412-dg-udp-high') { d.udp.high = String(el.value == null ? '' : el.value); return true; }
    return false;
  }
  function handleAction(state, action, el) {
    if (!action || !action.startsWith('1412-dg-')) return false;
    const record = M.win1412servers.selectedRecord(state), d = record && record.diag; if (!d) return false;
    if (action === '1412-dg-status') { d.statusText = statusReport(record); return true; }
    if (action === '1412-dg-network') { d.networkText = networkReport(record); return true; }
    if (action === '1412-dg-time') { d.timeText = timeReport(record); return true; }
    if (action === '1412-dg-sync') { d.syncConfirm = true; return true; }
    if (action === '1412-dg-sync-cancel') { d.syncConfirm = false; return true; }
    if (action === '1412-dg-sync-confirm') {
      d.syncConfirm = false; d.server.sync_request = 'requested'; d.server.ntp_synchronized = false;
      d.timeText = 'Запрос принят. Нажмите «Проверить время», чтобы узнать результат.'; return true;
    }
    if (action === '1412-dg-udp-quick') return startUdp(state, record, 'quick');
    if (action === '1412-dg-udp-windows') return startUdp(state, record, 'windows');
    if (action === '1412-dg-udp-server') return startUdp(state, record, 'server');
    if (action === '1412-dg-udp-cancel') return cancelUdp(record);
    if (action === '1412-dg-advance') { advanceUdp(record); return true; }
    return false;
  }
  function handleKey(state, key) {
    if (key !== 'Escape') return false;
    const record = M.win1412servers.selectedRecord(state), d = record && record.diag; if (!d) return false;
    if (d.syncConfirm) { d.syncConfirm = false; return true; }
    return false;
  }
  function view(state, record) {
    ensure(record);
    const d = record.diag, ud = d.udp, c = cap(record), running = !!ud.running;
    const dis = running ? ' disabled' : '';
    const serverAvailable = c.udp_probe_port === true || c.ssh_diagnostics === true;
    let explanation = 'Проверка в обоих направлениях не меняет порты службы.';
    if (serverAvailable) { if (!c.ssh_diagnostics) explanation += ' Сервер выберет один свободный порт из диапазона.'; }
    else explanation += ' Для выбора порта сервера обновите MIGA на VPS или подключитесь по SSH.';
    const button = (action, id, label, extraDisabled) => `<button type="button" class="w1412-btn" data-action="${action}" data-testid="${id}"${(extraDisabled || running) ? ' disabled' : ''}>${label}</button>`;
    return `<div class="w1412-clients-root w1412-sv-section w1412-adm-diag" data-testid="admin-section-diagnostics" data-adm-modern="diagnostics">
      <div class="w1412-sv-section-head"><h2>Проверка</h2></div>
      <div class="w1412-sv-diag-grid">
        <div class="w1412-vps-card"><h3>Состояние сервера</h3><p class="w1412-sv-hint">Состояние и версия</p>
          <div class="w1412-sv-actions-row">${button('1412-dg-status', 'adm-diag-status-btn', 'Состояние и версия')}${button('1412-dg-network', 'adm-diag-network-btn', 'Проверить сеть')}</div>
          <div class="w1412-sv-report" data-testid="adm-diag-status">${esc(d.statusText)}</div><div class="w1412-sv-report" data-testid="adm-diag-network">${esc(d.networkText)}</div>
        </div>
        <div class="w1412-vps-card"><h3>Время сервера</h3><div class="w1412-sv-actions-row">${button('1412-dg-time', 'adm-diag-time-btn', 'Проверить время')}${button('1412-dg-sync', 'adm-diag-sync-btn', 'Синхронизировать время…')}</div><div class="w1412-sv-report" data-testid="adm-diag-time">${esc(d.timeText)}</div></div>
      </div>
      <div class="w1412-vps-card w1412-sv-udp-card"><h3>Диагностика UDP</h3><div class="w1412-sv-hint" data-testid="adm-diag-udp-explanation">${esc(explanation)}</div>
        <div class="w1412-sv-form-grid"><label class="w1412-sv-field"><span>Порт или начало диапазона</span><input type="text" inputmode="numeric" data-change="1412-dg-udp-low" data-testid="adm-diag-udp-low" value="${esc(ud.low)}" autocomplete="off"${dis}><small>0 — автоматически · 1024–65535</small></label><label class="w1412-sv-field"><span>Конец диапазона</span><input type="text" inputmode="numeric" data-change="1412-dg-udp-high" data-testid="adm-diag-udp-high" value="${esc(ud.high)}" autocomplete="off"${dis}><small>Для одного порта оставьте пустым</small></label></div>
        <div class="w1412-sv-actions-row" data-testid="adm-diag-udp-actions">${button('1412-dg-udp-quick', 'adm-diag-udp-quick', 'Проверить UDP')}${button('1412-dg-udp-windows', 'adm-diag-udp-windows', 'Проверить из Windows')}${serverAvailable ? button('1412-dg-udp-server', 'adm-diag-udp-server', 'Проверить с сервера') : ''}${running ? '<button type="button" class="w1412-btn" data-action="1412-dg-udp-cancel" data-testid="adm-diag-udp-cancel">Отменить</button>' : ''}</div>
        <div class="w1412-sv-report" data-testid="adm-diag-udp">${esc(ud.report)}</div></div>
    </div>`;
  }
  function overlays(state) {
    const record = M.win1412servers.selectedRecord(state), d = record && record.diag;
    if (!d || !d.syncConfirm) return '';
    return `<div class="w1412-boundary-backdrop w1412-sv-dialog-backdrop"><div class="w1412-boundary-dialog w1412-sv-dialog" role="dialog" aria-modal="true" data-testid="adm-diag-sync-dialog">
      <h2>Проверка времени</h2><p class="w1412-sv-confirm-message" data-testid="adm-diag-sync-message">Запустить синхронизацию часов на сервере?</p>
      <div class="w1412-sv-dialog-actions"><button type="button" class="w1412-btn is-primary-quick" data-action="1412-dg-sync-confirm" data-testid="adm-diag-sync-confirm">Запустить</button><button type="button" class="w1412-btn" data-action="1412-dg-sync-cancel" data-testid="adm-diag-sync-cancel">Отмена</button></div>
    </div></div>`;
  }
  M.win1412admindiagnostics = { attach, isModern, isModernRecord, ensure, setNotifier, handleChange, handleAction, handleKey, onSection, advanceUdp, cancelUdp, view, overlays, statusReport, networkReport, timeReport };
})(typeof globalThis !== 'undefined' ? globalThis : this);
