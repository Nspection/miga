(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const N = M.win1412model;
  const T = M.win1412tunnel;
  const esc = (value) => String(value == null ? '' : value)
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  const option = (value, label, current) => `<option value="${esc(value)}" ${value === current ? 'selected' : ''}>${esc(label)}</option>`;

  function tunnelStand(state, td) {
    const t = state.tunnel;
    const st = t.stand || {};
    const servicePreset = t.localState === 'Running' ? 'running'
      : t.localState === 'Stopped' ? 'stopped'
      : t.serviceStatus === 'Служба отключена' ? 'disabled'
      : t.serviceStatus === 'Не найдена' ? 'notInstalled' : 'stopped';
    const pollDisabled = !(t.localState === 'Running' && !t.homeBusy && !t.applyingConfiguration && !t.serviceTransitionInProgress);
    const serviceOptions = [
      ['running', 'Работает · локальный Running'], ['stopped', 'Остановлена · локальный Stopped'],
      ['disabled', 'Служба отключена (stopped + disabled)'], ['notInstalled', 'Служба не установлена']
    ].map(([v, l]) => option(v, l, servicePreset)).join('');
    const pollOptions = [
      ['ready', 'ready'], ['connecting', 'connecting'], ['recovering', 'recovering'],
      ['unavailable', 'unavailable'], ['partial', 'partial'], ['error', 'error'], ['unpublished', 'unpublished']
    ].map(([v]) => option(v, v, st.pollResult || 'ready')).join('');
    const busyOptions = [option('', 'нет', st.busyReason || ''), option('server_busy', 'server_busy', st.busyReason),
      option('invitation_busy', 'invitation_busy', st.busyReason), option('protocol_mismatch', 'protocol_mismatch', st.busyReason)].join('');
    const compatOptions = [option('', 'нет', st.compatibilityAction || ''), option('try_legacy', 'try_legacy', st.compatibilityAction)].join('');
    const toggleOutcome = [['success', 'успех'], ['error', 'ошибка службы'], ['configChanged', 'конфигурация изменилась (старт)'], ['unconfirmedConfig', 'конфигурация не подтверждена (старт)']]
      .map(([v, l]) => option(v, l, st.toggleOutcome)).join('');
    const applyOutcome = [['success', 'успех'], ['error', 'ошибка → откат, черновик сохранён']].map(([v, l]) => option(v, l, st.applyOutcome)).join('');
    const compatibilityOutcome = [['success', 'успех'], ['warning', 'предупреждение'], ['error', 'ошибка']].map(([v, l]) => option(v, l, st.compatibilityOutcome)).join('');
    return `<details class="harness-tunnel" open data-testid="harness-tunnel">
      <summary>Туннель 1.4.12 · состояния стенда</summary>
      <div class="harness-stand-grid">
        <label>Служба / локальный агент
          <select data-change="1412-service-preset" data-testid="harness-service-preset">${serviceOptions}</select>
        </label>
        <label>Следующий опрос сессии
          <select data-change="1412-poll-result" data-testid="harness-poll-result">${pollOptions}</select>
        </label>
        <label>Причина занятости следующего опроса
          <select data-change="1412-busy-reason" data-testid="harness-busy-reason">${busyOptions}</select>
        </label>
        <label>Повтор через, с
          <input type="number" min="0" max="3600" step="1" value="${Number(st.retryAfterSeconds) || 0}" data-change="1412-retry-seconds" data-testid="harness-retry-seconds">
        </label>
        <label>CompatibilityAction следующего опроса
          <select data-change="1412-compat-action" data-testid="harness-compat-action">${compatOptions}</select>
        </label>
        <button type="button" class="harness-poll" data-action="1412-poll-session" data-testid="harness-poll-session" ${pollDisabled ? 'disabled' : ''}>Опросить сессию</button>
      </div>
      <div class="harness-stand-grid harness-outcomes">
        <label>Исход запуска/остановки
          <select data-change="1412-toggle-outcome" data-testid="harness-toggle-outcome">${toggleOutcome}</select>
        </label>
        <label>Исход применения
          <select data-change="1412-apply-outcome" data-testid="harness-apply-outcome">${applyOutcome}</select>
        </label>
        <label>Исход совместимого входа
          <select data-change="1412-compat-outcome" data-testid="harness-compat-outcome">${compatibilityOutcome}</select>
        </label>
        <label class="harness-check"><input type="checkbox" data-change="1412-library-mode" data-testid="harness-library-mode" ${t.usingRoutingLibrary ? 'checked' : ''} ${td.canInteract ? '' : 'disabled'}> режим списков (UsingRoutingLibrary)</label>
      </div>
      <div class="harness-hint" data-testid="harness-tunnel-summary">sessionState=${esc(t.sessionState == null ? 'null' : t.sessionState)} · localState=${esc(t.localState == null ? 'null' : t.localState)} · homeBusy=${t.homeBusy ? 'да' : 'нет'} · applying=${t.applyingConfiguration ? 'да' : 'нет'} · selectionPending=${td.selectionPending ? 'да' : 'нет'} · reconnectRequired=${td.reconnectRequired ? 'да' : 'нет'} · hasRules=${T.hasRoutingRules(t) ? 'да' : 'нет'}</div>
    </details>`;
  }

  function renderControls(state, logLines) {
    const td = N.tunnelDerived(state);
    const t = state.tunnel;
    const themeOptions = [['system', 'Как в системе'], ['light', 'Светлая'], ['dark', 'Тёмная']]
      .map(([value, label]) => option(value, label, state.themePreference)).join('');
    const openedOptions = ['<option value="">не открыто</option>']
      .concat((T.homeProfiles(t) || []).map((p) => `<option value="${esc(T.ruleKey(p))}" ${t.openedProfileKey === T.ruleKey(p) ? 'selected' : ''}>${esc(T.displayName(p))}${td.primary && T.ruleKey(p) === T.ruleKey(td.primary) ? ' · основной' : ''}</option>`)).join('');
    const sectionLabel = state.section === 'invitations' && state.adminSection !== 'clients'
      ? `Приглашения → вкладка «${(N.ADMIN_TABS.find(([id]) => id === state.adminSection) || ['', ''])[1]}»`
      : ({ tunnel: 'Туннель', servers: state.serversTab === 'admin' ? 'Серверы → Администрирование' : 'Серверы → Мои серверы',
        invitations: 'Управление сервером → Приглашения', routes: 'Маршрутизация', exchange: 'Импорт / Экспорт', preferences: 'Настройки' })[state.section];
    const route = state.section === 'invitations' ? 'servers' : state.section;
    const logs = (logLines || []).slice(0, 5).map((line) => `<li>${esc(line)}</li>`).join('');
    const adminRec = state.serversAdmin && (state.serversAdmin.records || []).find((r) => r.id === state.serversAdmin.selectedId);
    const adminOutcome = adminRec && adminRec.nextRestartOutcome === 'unknown' ? 'restart-unknown' : 'none';
    return `<div class="harness-box" id="harness-panel" data-testid="harness-panel">
      <div class="harness-heading"><span class="harness-kicker">Стенд · 1.4.12</span><strong id="harness-section" data-testid="harness-section">${esc(sectionLabel)}</strong></div>
      <div class="harness-controls">
        <label>Тема
          <select data-change="1412-theme-preference" data-testid="harness-theme">${themeOptions}</select>
        </label>
        <label class="harness-check"><input type="checkbox" data-change="1412-system-dark" data-testid="harness-system-dark" ${state.systemDark ? 'checked' : ''}> система тёмная</label>
        <label>OpenInTunnel → открытое подключение
          <select data-change="1412-opened-profile" data-testid="harness-opened-profile">${openedOptions}</select>
        </label>
        ${adminRec ? `<label>Сбой admin-операции (внешняя панель)
          <select data-change="1412-admin-outcome" data-testid="harness-admin-outcome"><option value="none" ${adminOutcome === 'none' ? 'selected' : ''}>обычный исход</option><option value="restart-unknown" ${adminOutcome === 'restart-unknown' ? 'selected' : ''}>перезапуск: исход неизвестен</option><option value="invitation-unknown">выдача приглашения: исход неизвестен</option><option value="invitation-issued">выдача приглашения: повтор успешен</option></select>
        </label>` : ''}
        <label>Следующий импорт приглашения
          <select data-change="1412-import-outcome" data-testid="harness-import-outcome">
            <option value="">Обычный исход</option>
            <option value="conflict" ${state.serversAdmin?.nextUnifiedInvitationOutcome==='conflict'?'selected':''}>Конфликт при сохранении</option>
            <option value="unknown" ${state.serversAdmin?.nextUnifiedInvitationOutcome==='unknown'?'selected':''}>Неизвестный исход активации</option>
          </select>
        </label>
        <button type="button" class="harness-reset" data-action="1412-external-invitation" data-kind="vpn" data-testid="external-vpn">Открыть VPN.miga</button>
        <button type="button" class="harness-reset" data-action="1412-external-invitation" data-kind="admin" data-testid="external-admin">Открыть Admin.miga</button>
        <button type="button" class="harness-reset" data-action="1412-reset" data-testid="harness-reset">Сбросить сценарий</button>
      </div>
      ${state.section === 'tunnel' ? tunnelStand(state, td) : ''}
      <div class="harness-route" aria-label="Маршрут перехода">
        <button type="button" class="harness-link ${route === 'tunnel' ? 'is-here' : ''}" data-action="1412-nav" data-nav="tunnel" data-testid="route-tunnel">Туннель</button>
        <span aria-hidden="true">→</span>
        <button type="button" class="harness-link ${route === 'servers' ? 'is-here' : ''}" data-action="1412-nav" data-nav="servers" data-testid="route-servers">Серверы</button>
        <span aria-hidden="true">→</span>
        <button type="button" class="harness-link ${state.section === 'invitations' ? 'is-here' : ''}" data-action="1412-open-invitations" data-testid="route-invitations">экран приглашений</button>
        <span class="harness-hint">Проверка вручную: «Туннель» → «Серверы» → вкладка «Администрирование» → «Управление сервером» → «Назад» → «Туннель». Кнопка выше — быстрый переход к эталонному экрану.</span>
      </div>
      <div class="harness-extra">
        <span class="harness-meta">${esc(state.server.name)} · ${esc(state.server.channel)} · синтетический сервер</span>
        <ol class="harness-log" id="eventLog" aria-live="polite">${logs}</ol>
      </div>
    </div>`;
  }

  M.win1412harness = { renderControls };
})(typeof globalThis !== 'undefined' ? globalThis : this);
