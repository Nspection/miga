(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const icons = M.icons;

  function esc(value) {
    return String(value == null ? '' : value)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }
  function notificationIcon(kind) {
    if (kind === 'warning') return '!';
    if (kind === 'error') return '×';
    if (kind === 'success') return '✓';
    if (kind === 'progress') return '…';
    return 'i';
  }

  function render(state, derived) {
    const vp = state.viewport;
    const usable = derived.usable;
    const primary = derived.primary;
    const menuOpen = !!state.ui.profileMenuOpen && usable.length > 1 && derived.canInteract;
    const circleKind = derived.hasProfiles ? 'power' : 'add';
    const circleLabel = derived.actionText;
    const circleClass = `win-circle ${derived.circleGreen ? 'is-green' : ''}`;
    let circle = '';
    if (derived.hasProfiles) {
      circle = `<button class="${circleClass}" data-action="win-circle" data-testid="win-circle" aria-label="${esc(circleLabel)}"
        ${derived.circleDisabled ? 'disabled' : ''}>
        <span class="win-circle-content">
          <span class="win-circle-icon">${icons.windowsAction(circleKind)}</span>
          <span class="win-circle-text">${esc(circleLabel)}</span>
        </span>
      </button>`;
    } else {
      circle = `<button class="${circleClass}" data-action="win-add-server" data-testid="win-add-server" aria-label="Добавить сервер"
        ${!derived.canInteract ? 'disabled' : ''}>
        <span class="win-circle-content">
          <span class="win-circle-icon">${icons.windowsAction('add')}</span>
          <span class="win-circle-text">Добавить сервер</span>
        </span>
      </button>`;
    }

    let statusBlock = `<div class="win-status-row" role="status" aria-live="polite">
      <span class="win-status-dot" aria-hidden="true"></span>
      <span class="win-status-text" data-testid="win-status">${esc(derived.statusText)}</span>
    </div>`;

    let compat = '';
    if (derived.showCompatibility) {
      compat = `<button class="win-action-btn win-compat-btn" data-action="win-compat" data-testid="win-compatibility"
        ${derived.compatibilityDisabled ? 'disabled' : ''}>${esc(derived.compatibilityText)}</button>`;
    }
    const openedBlock = derived.openedProfileInfo
      ? `<div class="win-opened-profile" data-testid="win-opened-profile">${esc(derived.openedText)}</div>`
      : '';

    let profileBlock = '';
    let listsBlock = '';
    let pendingMarker = '';
    if (derived.hasProfiles) {
      if (derived.showListsRow) {
        listsBlock = `<button class="win-lists-row" data-action="win-boundary" data-target="Маршруты по спискам"
          data-leaves-tunnel="1" data-testid="win-lists-row">
          <span class="win-lists-row-text">
            <span class="win-lists-status ${derived.confirmed ? 'is-visible' : ''}">Подключено · трафик по спискам</span>
            <span class="win-lists-title">Маршруты по спискам</span>
            <span class="win-lists-summary">${esc(derived.listSummary.text)}</span>
            <span class="win-lists-full">Полный режим отправит весь трафик через один сервер, списки сохранятся и приостановятся.</span>
          </span>
          <span class="win-lists-chevron" aria-hidden="true">›</span>
        </button>`;
      } else {
        const cardInner = `<span class="win-profile-icon" aria-hidden="true">▤</span>
          <span class="win-profile-text">
            <span class="win-profile-caption">Основной сервер</span>
            <span class="win-profile-value" data-testid="win-profile-name">${esc(derived.profileLabel)}</span>
          </span>
          <span class="win-profile-arrow" aria-hidden="true">${icons.windowsChevron()}</span>`;
        const card = derived.hasMultiple
          ? `<button class="win-profile-card" data-action="win-profile-toggle" data-testid="win-profile-card"
              aria-haspopup="listbox" aria-expanded="${menuOpen}" ${derived.profileDisabled ? 'disabled' : ''}>${cardInner}</button>`
          : `<div class="win-profile-card is-static" data-testid="win-profile-card">${cardInner}</div>`;
        const menu = menuOpen ? `<div class="win-profile-popup" role="listbox" aria-label="Основной сервер" data-testid="win-profile-menu">
            ${usable.map((profile, index) => `<button class="win-profile-option ${profile.id === primary.id ? 'is-selected' : ''}"
              role="option" aria-selected="${profile.id === primary.id}" data-action="win-profile-select" data-profile-id="${esc(profile.id)}"
              data-testid="win-profile-option-${esc(profile.id)}" data-first-menu-item="${index === 0 ? '1' : '0'}">${esc(profile.name)} · ${esc(profile.address)}</button>`).join('')}
          </div>` : '';
        profileBlock = `<div class="win-profile-wrap">${card}${menu}</div>`;
      }
    }
    if (derived.hasProfiles && derived.listsPending) {
      pendingMarker = '<div class="win-lists-pending" data-testid="win-lists-pending">Есть изменения</div>';
    }

    let toggle = '';
    if (derived.hasProfiles) {
      toggle = `<button class="win-split-toggle ${derived.split ? 'is-checked' : ''}" role="switch" aria-checked="${derived.split}"
        aria-label="Раздельное туннелирование" data-action="win-toggle" data-testid="win-split-switch"
        ${derived.toggleDisabled ? 'disabled' : ''}>
        <span class="win-split-track" aria-hidden="true"><span class="win-split-thumb"></span></span>
        <span class="win-split-label">Раздельное туннелирование</span>
      </button>`;
    }

    let apply = '';
    if (derived.applyVisible) {
      apply = `<div class="win-apply-wrap" data-testid="win-apply-wrap">
        <div class="win-apply-divider"></div>
        <button class="win-action-btn win-apply-btn" data-action="win-apply" data-testid="win-apply-button"
          ${derived.applyDisabled ? 'disabled' : ''}>Применить изменения</button>
        ${derived.applyError ? `<div class="win-apply-error" role="alert" data-testid="win-apply-error">${esc(derived.applyError)}</div>` : ''}
      </div>`;
    }

    const notifications = state.notifications.length ? `<div class="win-notification-list" data-testid="win-notification-list">
      ${state.notifications.map((n) => `<div class="win-notification kind-${esc(n.kind)}" data-testid="win-notification" data-notification-id="${esc(n.id)}">
        <span class="win-notification-accent" aria-hidden="true"></span>
        <span class="win-notification-icon" aria-hidden="true">${notificationIcon(n.kind)}</span>
        <span class="win-notification-text">
          <span class="win-notification-title">${esc(n.title)}</span>
          <span class="win-notification-message">${esc(n.message)}</span>
        </span>
        <button class="win-notification-dismiss" data-action="win-dismiss-notification" data-id="${esc(n.id)}"
          aria-label="Закрыть уведомление" data-testid="win-notification-dismiss">×</button>
      </div>`).join('')}
    </div>` : '';

    let boundary = '';
    if (state.ui.boundary) {
      boundary = `<div class="win-boundary-backdrop">
        <div class="win-boundary-dialog" role="dialog" aria-modal="true" aria-labelledby="win-boundary-title" data-testid="boundary-dialog">
          <div class="boundary-kicker">Граница контрольной точки 1</div>
          <h2 id="win-boundary-title">${esc(state.ui.boundary)}</h2>
          <p>Этот экран не входит в интерактивный срез «Туннель». Его реализация — следующий этап; здесь показан только честный переход-заглушка.</p>
          <button class="win-action-btn" data-action="win-boundary-close" data-testid="boundary-close">Понятно</button>
        </div>
      </div>`;
    }

    const nav = [
      ['Туннель', '⏻', 'Tunnel'],
      ['Серверы', '▤', 'Servers'],
      ['Обмен', '↗', 'Share'],
      ['Маршрутизация', '⑂', 'Routes']
    ];
    return `<div class="windows-app" data-testid="app-frame" data-platform="windows" data-service="${esc(state.serviceStatus)}"
      style="width:${vp.width}px;height:${vp.height}px">
      <div class="win-shell">
        <div class="win-titlebar">
          <div class="win-brand">
            <span class="win-logo" aria-hidden="true">M</span>
            <span class="win-brand-name">M I G A</span>
          </div>
          <div class="win-title-actions">
            <button class="win-gear-button" data-action="win-boundary" data-target="Настройки" data-leaves-tunnel="1" data-testid="win-settings">
              <span class="win-gear-glyph" aria-hidden="true">&#xE713;</span><span>Настройки</span>
            </button>
            <button class="win-caption-button" data-action="win-boundary" data-target="Свернуть окно" aria-label="Свернуть">─</button>
            <button class="win-caption-button" data-action="win-boundary" data-target="Развернуть окно" aria-label="Развернуть">□</button>
            <button class="win-caption-button" data-action="win-boundary" data-target="Закрыть окно" aria-label="Закрыть">×</button>
          </div>
        </div>
        <div class="win-body">
          <nav class="win-nav" aria-label="Разделы MIGA">
            ${nav.map(([label, glyph, key]) => `<button class="win-nav-item ${key === 'Tunnel' ? 'is-selected' : ''}"
              data-action="win-nav" data-target="${label}" ${key !== 'Tunnel' ? 'data-leaves-tunnel="1"' : ''} ${key === 'Tunnel' ? 'aria-current="page"' : ''}
              data-testid="win-nav-${key}"><span class="win-nav-glyph" aria-hidden="true">${glyph}</span><span>${label}</span></button>`).join('')}
          </nav>
          <main class="win-content">
            <div class="win-home">
              <h1 class="win-heading">Туннель</h1>
              <div class="win-scroll" data-scroll-key="windows" data-testid="win-scroll">
                <div class="win-stack ${derived.canInteract ? '' : 'is-locked'}">
                  <div class="win-circle-row">${circle}</div>
                  ${statusBlock}
                  ${compat}
                  ${openedBlock}
                  ${profileBlock}
                  ${listsBlock}
                  ${pendingMarker}
                  ${toggle}
                  ${apply}
                </div>
              </div>
            </div>
          </main>
        </div>
      </div>
      ${notifications}
      ${boundary}
    </div>`;
  }
  M.windowsView = { render, esc };
})(typeof globalThis !== 'undefined' ? globalThis : this);
