/* Windows 1.4.12 — Settings screen and dialogs (PreferencesPanel source layout). */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const esc = (s) => String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const LOGS = ['none', 'error', 'warning', 'info', 'debug'];
  const LOG_LABELS = { none: 'Выключено', error: 'Ошибки', warning: 'Предупреждения', info: 'Информация', debug: 'Отладка' };
  const PROTOCOL = { auto: 'Автоматически (рекомендуется)', '2.1': 'Только 2.x', '3.0': 'Только 3.0' };

  function updateNotice(state) {
    const u = state.preferences.updates;
    if (!u.noticeVisible) return '';
    return `<div class="w1412-pref-update-notice" data-testid="pref-update-notice" role="status" aria-label="Обновление MIGA">
      <span class="w1412-pref-update-icon" aria-hidden="true">↻</span>
      <span class="w1412-pref-update-text">${u.available ? `Доступна версия ${esc(u.version)} · проверка и установка` : 'Проверка обновлений MIGA'}</span>
      <button type="button" data-action="1412-pref-update-notice-install" data-testid="pref-notice-install">Установить</button>
      <button type="button" class="is-quiet" data-action="1412-pref-update-notice-later" data-testid="pref-notice-later">Позже</button>
      <button type="button" class="is-quiet w1412-pref-update-close" data-action="1412-pref-update-notice-close" data-testid="pref-notice-close" aria-label="Закрыть карточку обновления">✕</button>
    </div>`;
  }
  function settingsView(state) {
    const p = state.preferences; if (!p) return '<div data-testid="preferences-screen"></div>';
    const u = p.updates;
    const proto = Object.keys(PROTOCOL).map((k) => `<option value="${k}" ${p.protocol === k ? 'selected' : ''}>${PROTOCOL[k]}</option>`).join('');
    const logs = LOGS.map((k) => `<option value="${k}" ${p.logLevel === k ? 'selected' : ''}>${LOG_LABELS[k]}</option>`).join('');
    const help = p.help === 'mss' ? 'Максимальный объём данных в одном TCP-сегменте'
      : p.help === 'dns' ? 'В раздельном режиме выдаёт виртуальные IPv4 из 198.18.0.0/15 для выбора маршрута. Эти адреса могут не отвечать на ping. Проверьте открытие сайта отдельно. Выключите резолвер, если этот диапазон используется вашей сетью.' : '';
    const serviceDetails = p.serviceEnabled ? 'Служба MigaClient работает · Автозапуск включён' : 'Служба MigaClient остановлена · Автозапуск включён';
    return `<div class="w1412-pref-page" data-testid="preferences-screen">
      <h1 class="w1412-page-title w1412-pref-title" data-testid="pref-title">Настройки</h1>
      ${p.notice ? `<div class="w1412-pref-notice" data-testid="pref-notice"><span>${esc(p.notice.text)}</span><button type="button" data-action="1412-pref-notice-close" data-testid="pref-notice-close">×</button></div>` : ''}
      ${updateNotice(state)}
      <section class="w1412-pref-card w1412-pref-service" data-testid="pref-service-card">
        <button type="button" class="w1412-pref-switch ${p.serviceEnabled ? 'is-on' : ''}" role="switch" aria-checked="${p.serviceEnabled}" data-action="1412-pref-service" data-testid="pref-service-toggle"><span class="w1412-pref-switch-track"><span class="w1412-pref-switch-knob"></span></span><span>Служба MigaClient</span></button>
        <div class="w1412-pref-muted" data-testid="pref-service-details">${esc(serviceDetails)}</div>
        <div class="w1412-pref-muted">Для повторного включения службы понадобятся права администратора.</div>
        ${p.serviceNotice ? `<div class="w1412-pref-status" data-testid="pref-service-notice">${esc(p.serviceNotice)}</div>` : ''}
      </section>
      <section class="w1412-pref-card w1412-pref-updates" data-testid="pref-updates-card">
        <button type="button" class="w1412-pref-updates-entry" data-action="1412-pref-updates-open" data-testid="pref-updates-open">
          <span class="w1412-pref-updates-title">Версия и обновления${u.available ? '<span class="w1412-pref-updates-dot" data-testid="pref-updates-dot" aria-label="Доступно обновление"></span>' : ''}</span>
          <span class="w1412-pref-muted" data-testid="pref-updates-detail">${esc(u.detail)}</span>
        </button>
        <div class="w1412-pref-links">Автор · <a href="#" data-action="1412-pref-link" data-url="https://github.com/exzod-ik/miga">exzod-ik/miga</a>&nbsp;&nbsp; Дополнения · <a href="#" data-action="1412-pref-link" data-url="https://github.com/Nspection/miga">Nspection/miga</a>&nbsp;&nbsp; MIT</div>
      </section>
      <section class="w1412-pref-card w1412-pref-theme" data-testid="pref-theme-card">
        <label class="w1412-pref-theme-label"><span>Тема</span><select data-change="1412-theme-preference" data-testid="settings-theme" aria-label="Тема"><option value="system" ${state.themePreference === 'system' ? 'selected' : ''}>Как в системе</option><option value="light" ${state.themePreference === 'light' ? 'selected' : ''}>Светлая</option><option value="dark" ${state.themePreference === 'dark' ? 'selected' : ''}>Тёмная</option></select></label>
      </section>
      <section class="w1412-pref-card w1412-pref-rules" data-testid="pref-rules-card">
        <label class="w1412-pref-check"><input type="checkbox" data-change="1412-pref-library" data-testid="pref-library" ${state.tunnel.usingRoutingLibrary ? 'checked' : ''}><span>Маршруты по спискам</span></label>
        <label class="w1412-pref-source-label" for="w1412-pref-source">Источник правил</label>
        <div class="w1412-pref-source-row"><input id="w1412-pref-source" type="text" value="${esc(p.rulesDraft)}" data-change="1412-pref-source-input" data-testid="pref-rule-source-input" maxlength="1024" autocomplete="off" spellcheck="false"><button type="button" data-action="1412-pref-source-save" data-testid="pref-rule-source-save">Сохранить</button><button type="button" data-action="1412-pref-source-reset" data-testid="pref-rule-source-reset" aria-label="Вернуть источник правил по умолчанию">Вернуть источник по умолчанию</button></div>
        ${p.sourceStatus ? `<div class="w1412-pref-status" data-testid="pref-source-status">${esc(p.sourceStatus)}</div>` : ''}
        ${p.sourceError ? `<div class="w1412-pref-error" role="alert" data-testid="pref-source-error">${esc(p.sourceError)}</div>` : ''}
      </section>
      <section class="w1412-pref-card w1412-pref-connection" data-testid="pref-connection-card">
        <div class="w1412-pref-section-title">Подключение</div>
        <div class="w1412-pref-inline-row">
          <label for="w1412-pref-mss">TCP MSS, байт</label>
          <input id="w1412-pref-mss" class="w1412-pref-mss" type="text" inputmode="numeric" value="${esc(p.mss)}" data-change="1412-pref-mss" data-testid="pref-mss" autocomplete="off">
          <button type="button" class="w1412-pref-help" data-action="1412-pref-help" data-help="mss" data-testid="pref-mss-help" aria-label="Подсказка по TCP MSS">i</button>
        </div>
        ${p.mssError ? `<div class="w1412-pref-error" role="alert" data-testid="pref-mss-error">${esc(p.mssError)}</div>` : ''}
        <label class="w1412-pref-field" for="w1412-pref-protocol"><span>Протокол</span><select id="w1412-pref-protocol" data-change="1412-pref-protocol" data-testid="pref-protocol">${proto}</select></label>
        ${window.MigaDesign.capture51?.card() || ''}
        <div class="w1412-pref-section-title w1412-pref-dns-title">DNS</div>
        <div class="w1412-pref-check-row"><label class="w1412-pref-check"><input type="checkbox" data-change="1412-pref-dns" data-testid="pref-dns" ${p.dns ? 'checked' : ''}><span>Встроенный DNS-резолвер</span></label><button type="button" class="w1412-pref-help" data-action="1412-pref-help" data-help="dns" data-testid="pref-dns-help" aria-label="Подсказка по DNS">i</button></div>
        <div class="w1412-pref-section-title w1412-pref-diag-title">Диагностика</div>
        <div class="w1412-pref-diag-statusline"><span data-testid="pref-diag-status">${esc(p.diagText)}</span><button type="button" class="w1412-pref-refresh" data-action="1412-pref-status-refresh" data-testid="pref-status-refresh" aria-label="Обновить статус" title="Обновить статус">↻</button></div>
        <div class="w1412-pref-logline"><label for="w1412-pref-log">Уровень журнала</label><select id="w1412-pref-log" data-change="1412-pref-log-level" data-testid="pref-log-level">${logs}</select><button type="button" data-action="1412-pref-log-open" data-testid="pref-log-open">Открыть журнал</button></div>
        <button type="button" class="w1412-pref-diag-btn" data-action="1412-pref-diag-check" data-testid="pref-diag-check">Проверить туннель и трафик</button>
      </section>
      ${help ? `<div class="w1412-pref-help-bubble" data-testid="pref-help-bubble" role="tooltip">${esc(help)}<button type="button" data-action="1412-pref-help" data-help="${esc(p.help)}" aria-label="Закрыть подсказку">×</button></div>` : ''}
    </div>`;
  }

  function modalView(state) {
    const p = state.preferences; const m = p.modal;
    if (!m) return '';
    let title = 'Подтверждение', body = m.text || '', confirm = 'Продолжить', cancel = 'Отмена';
    if (m.type === 'library') title = 'Маршрутизация';
    if (m.type === 'service-enable') { title = 'Служба MigaClient'; confirm = 'Запустить'; }
    if (m.type === 'log') {
      title = 'Журнал MigaClient'; confirm = '';
      body = `<div class="w1412-pref-log-text" data-testid="pref-log-text">${['11:53:02 · Служба MigaClient запущена.', '11:53:03 · Конфигурация загружена.', '11:53:04 · Туннель: подключение установлено.', '11:53:05 · Маршрутизация: правила применены.'].map((x) => `<div>${x}</div>`).join('')}</div>`;
    }
    if (m.type === 'diag') {
      title = 'Проверка туннеля и трафика'; confirm = 'Проверить снова';
      body = `<div data-testid="pref-diag-text"><p>Туннель: ${esc(state.tunnel.localState === 'Running' ? 'подключён' : 'не подключён')}.</p><p>Маршруты: ${esc(state.tunnel.routingMode === 'full' ? 'полный' : 'раздельный')}.</p><p>Потоков в активных правилах: ${state.routes ? state.routes.lists.filter((l) => l.enabled).length : 0} списка.</p></div>`;
    }
    return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog" role="dialog" aria-modal="true" data-testid="pref-modal">
      <h2>${esc(title)}</h2><div class="w1412-pref-dialog-body">${body}</div>
      <div class="w1412-pref-dialog-actions">${confirm ? `<button type="button" class="is-primary" data-action="1412-pref-modal-confirm" data-testid="pref-modal-confirm">${esc(confirm)}</button>` : ''}<button type="button" data-action="1412-pref-modal-cancel" data-testid="pref-modal-cancel">${confirm ? 'Отмена' : 'Закрыть'}</button></div>
    </div></div>`;
  }
  function updateDialogView(state) {
    const u = state.preferences.updates; const d = u.dialog; if (!d) return '';
    if (u.confirmReset) return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog" role="dialog" aria-modal="true" data-testid="pref-update-dialog">
      <h2>Вернуть источник по умолчанию?</h2><div class="w1412-pref-dialog-body">Для проверки обновлений будет использоваться «Сайт обновлений». Сайт владельца будет забыт. Выбор сохранится после перезапуска.</div>
      <div class="w1412-pref-dialog-actions">
      <button type="button" class="is-primary" data-action="1412-pref-update-source-reset-confirm" data-testid="pref-update-source-reset-confirm">Вернуть</button>
      <button type="button" data-action="1412-pref-update-source-reset-cancel" data-testid="pref-update-source-reset-cancel">Отмена</button>
      </div></div></div>`;
    if (u.sourceEditing) {
      const job = u.check, running = job.status === 'checking';
      const parsed = M.win1412settings.sourceOrigin(u.sourceDraft);
      const steps = M.win1412settings.SOURCE_STEPS.map((name,i) => {
        const status = i < job.index ? '✓' : i === job.index && running ? '…' : i === job.index && job.status === 'failed' ? '×' : 'ожидание';
        return '<div class="w1412-origin-step"><span>'+name+'</span><span>'+status+'</span></div>';
      }).join('');
      return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog w1412-pref-updates-dialog" role="dialog" aria-modal="true" data-testid="pref-update-dialog">
        <h2>Источник обновлений</h2><div class="w1412-pref-dialog-body">
        <label>Адрес сайта<input class="w1412-origin" type="text" value="${esc(u.sourceDraft)}" data-change="1412-pref-update-source-input" data-testid="pref-update-source-input" ${running?'readonly':''}></label>
        <div>${esc(parsed.origin || 'Только адрес сайта: без пути, параметров и пароля. Если порт не указан, используется 443.')}</div>
        ${parsed.ip ? '<p>Для IP-адреса сертификат обычно действует недолго. Попросите владельца настроить домен.</p>' : ''}
        ${u.sourceError ? '<div class="w1412-pref-error" role="alert" data-testid="pref-update-source-error">'+esc(u.sourceError)+'</div>' : ''}
        <p><strong>Проверка источника</strong></p>${steps}
        <p role="status" data-testid="pref-source-result">${esc(job.result)}</p></div>
        <div class="w1412-pref-dialog-actions">
        <button type="button" data-action="1412-pref-update-source-check" data-testid="pref-update-source-check">${running?'Отменить проверку':'Проверить'}</button>
        <button type="button" class="is-primary" data-action="1412-pref-update-source-save" data-testid="pref-update-source-save" ${job.status === 'done' && job.origin===parsed.origin?'':'disabled'}>Сохранить</button>
        <button type="button" data-action="1412-pref-update-source-cancel" data-testid="pref-update-source-cancel">Закрыть</button>
        </div></div></div>`;
    }
    if (M.win1412settings && M.win1412settings.syncLiveBlock) M.win1412settings.syncLiveBlock(state);
    const info = `<div class="w1412-pref-update-version">
        <div class="w1412-pref-update-ver-main">Установлена версия ${esc(u.installed)}</div>
        <div class="w1412-pref-muted">Сборка приложения ${esc(u.buildVersion || '1.4.12.0')}</div>
      </div>
      <div class="w1412-pref-update-source" data-testid="pref-update-source">
        <strong>Источник обновлений</strong>
        <div>${esc(u.sourceName)}</div>
        <div class="w1412-pref-muted">${esc(u.sourceUrl)}</div>
        <div class="w1412-pref-muted">Канал ${esc(u.sourceChannel)} (из сборки приложения)</div>
        <div class="w1412-pref-muted">${esc(u.sourceOriginKind)}</div>
        <div class="w1412-pref-muted">Проверено сегодня в 11:53 · ${esc(u.detail)}</div>
        <div class="w1412-pref-muted">MIGA проверяет обновления при запуске и раз в сутки, пока открыта. Скачивание начинается только после вашего согласия.</div>
        <div class="w1412-pref-update-sourceactions">
          <div class="w1412-pref-update-sourceleft">
            <button type="button" data-action="1412-pref-update-source-change" data-testid="pref-update-source-change" ${d.mode === 'progress' ? 'disabled' : ''}>Изменить…</button>
            ${u.isOfficial ? '' : `<button type="button" data-action="1412-pref-update-source-reset" data-testid="pref-update-source-reset" ${d.mode === 'progress' ? 'disabled' : ''}>Вернуть по умолчанию</button>`}
          </div>
          ${['offer', 'uptodate'].includes(d.mode) ? `<button type="button" data-action="1412-pref-updates-check" data-testid="pref-update-check">Проверить сейчас</button>` : ''}
        </div>
      </div>`;
    let body = '', actions = '', showFooterClose = true;
    if (d.mode === 'progress') {
      const job = u.job || { phase: 'download', progress: 0, index: 0 };
      const labels = {
        download: 'Скачиваем обновление…',
        verify: job.usedCache ? 'Проверяем кэшированный пакет…' : 'Проверяем подпись…',
        backup: 'Создаём резервную копию…',
        install: 'Устанавливаем обновление…',
        restart: 'Перезапускаем MIGA…'
      };
      body = `<div class="w1412-pref-update-progressbox"><p data-testid="pref-update-progress" data-phase="${esc(job.phase)}">${esc(labels[job.phase] || 'Обновляем MIGA…')}</p><progress data-testid="pref-update-progressbar" max="100" value="${Number(job.progress) || 0}" style="width:100%;height:18px"></progress><p class="w1412-pref-muted">Не закрывайте MIGA до завершения. Настройки и профили сохранятся.</p>${job.phase === 'download' ? '<div class="w1412-pref-dialog-actions"><button type="button" data-action="1412-pref-update-cancel-progress" data-testid="pref-update-cancel-progress">Отменить загрузку</button></div>' : ''}</div>`;
      showFooterClose = false;
    } else if (d.mode === 'install-error') {
      body = `<div class="w1412-pref-update-errorcard" data-testid="pref-update-error-card"><p data-testid="pref-update-install-error">${esc(u.lastUpdateError || 'Не удалось установить обновление. Текущая версия сохранена.')}</p><p class="w1412-pref-muted">Версия ${esc(u.installed)} не изменена.</p><div class="w1412-pref-dialog-actions is-inline"><button type="button" class="is-primary" data-action="1412-pref-update-install-retry" data-testid="pref-update-install-retry">Повторить обновление</button></div></div>`;
    } else if (d.mode === 'error') {
      body = `<div class="w1412-pref-update-errorcard" data-testid="pref-update-error-card"><p>${esc(u.error || 'Не удалось проверить обновления. Проверьте соединение и повторите.')}</p><div class="w1412-pref-dialog-actions is-inline"><button type="button" class="is-primary" data-action="1412-pref-updates-check" data-testid="pref-update-retry">Повторить обновление</button><button type="button" data-action="1412-pref-log-open" data-testid="pref-update-log">Открыть журнал</button></div></div>`;
    } else if (d.mode === 'confirm') {
      const tunnelActive = state.tunnel && state.tunnel.localState === 'Running';
      body = `<div class="w1412-pref-available-card" data-testid="pref-update-confirm-card">
        <div class="w1412-pref-available-title">Обновить MIGA до ${esc(u.version)}?</div>
        <p>${u.cachedMsi ? 'Пакет уже скачан.' : `Скачается обновление ${esc(u.version)} (${esc(u.artifactSizeText || '42,0 МБ')}).`}</p>
        <p>MIGA закроется на 1–2 минуты.${tunnelActive ? ' Туннель прервётся.' : ''} Настройки, приглашения и маршруты сохранятся.</p>
        <div class="w1412-pref-dialog-actions is-inline">
          <button type="button" class="is-primary" data-action="1412-pref-update-confirm" data-testid="pref-update-confirm">${u.cachedMsi ? 'Установить' : 'Скачать и установить'}</button>
          <button type="button" data-action="1412-pref-updates-close" data-testid="pref-update-cancel">Отмена</button>
        </div>
      </div>`;
      showFooterClose = false;
    } else if (d.mode === 'done') {
      body = `<div class="w1412-pref-available-card" data-testid="pref-update-done-card"><p><strong>MIGA обновлена до ${esc(u.installed)}.</strong></p></div>`;
    } else if (d.mode === 'offer') {
      const blk = u.blockInfo;
      const blockHtml = blk ? `<div class="w1412-pref-update-block" role="alert" data-testid="pref-update-block" data-block-code="${esc(blk.code)}">
        <div class="w1412-pref-update-block-head"><span class="w1412-pref-update-block-icon" aria-hidden="true">⚠</span><strong>${esc(blk.title)}</strong></div>
        <div class="w1412-pref-update-block-reason" data-testid="pref-update-block-reason">${esc(blk.reason)}</div>
        <div class="w1412-pref-update-block-step" data-testid="pref-update-block-step">${esc(blk.step)}</div>
        ${u.cachedMsi ? `<div class="w1412-pref-update-block-cache" data-testid="pref-update-block-cache">Скачанный пакет ${esc(u.version)} сохранён в кэше — повторная загрузка не потребуется.</div>` : ''}
        ${blk.navLabel ? `<div class="w1412-pref-update-block-actions"><button type="button" data-action="1412-pref-update-block-nav" data-testid="pref-update-block-nav">${esc(blk.navLabel)}</button></div>` : ''}
      </div>` : '';
      body = `<section class="w1412-pref-available-card" data-testid="pref-update-available-card">
        <div class="w1412-pref-available-title">Доступна версия ${esc(u.version)}.</div>
        <div class="w1412-pref-muted">${esc(u.artifactSizeText || '42,0 МБ')} · ${esc(u.artifactDateText || '25 декабря 2026')}</div>
        ${u.cachedMsi ? `<div class="w1412-pref-cache-pill" data-testid="pref-update-cached-badge">Пакет ${esc(u.version)} уже скачан и проверен — установка из кэша</div>` : ''}
        ${u.cancelled ? '<p class="w1412-pref-update-cancelled" data-testid="pref-update-cancelled">Обновление отменено. Версия не изменилась.</p>' : ''}
        ${u.notes && u.detailsExpanded ? `<p class="w1412-pref-update-notes" data-testid="pref-update-notes">${esc(u.notes)}</p>` : ''}
        ${blockHtml}
        <div class="w1412-pref-available-actions">
          <button type="button" data-action="1412-pref-update-details" data-testid="pref-update-details">Подробнее</button>
          <button type="button" class="is-primary" data-action="1412-pref-update-install" data-testid="pref-update-install">Обновить до ${esc(u.version)}</button>
        </div>
      </section>`;
    } else {
      body = `<p class="w1412-pref-update-status" data-testid="pref-update-status">У вас последняя версия ${esc(u.installed)}.</p>`;
    }
    if (showFooterClose) {
      actions = '<button type="button" data-action="1412-pref-updates-close" data-testid="pref-update-close">Закрыть</button>';
    }
    return `<div class="w1412-pref-backdrop"><div class="w1412-pref-dialog w1412-pref-updates-dialog" role="dialog" aria-modal="true" data-testid="pref-update-dialog">
      <h2>Версия и обновления</h2>
      <div class="w1412-pref-dialog-body" data-testid="pref-update-scroll">${info}${body}</div>
      ${actions ? `<div class="w1412-pref-dialog-footer">${actions}</div>` : ''}
    </div></div>`;
  }
  function overlays(state) { const p = state.preferences; if (!p) return ''; return updateDialogView(state) + modalView(state); }

  M.win1412settingsview = { settingsView, overlays, updateNotice };
})(typeof globalThis !== 'undefined' ? globalThis : this);
