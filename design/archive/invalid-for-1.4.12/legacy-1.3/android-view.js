(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const icons = M.icons;

  function esc(value) {
    return String(value == null ? '' : value)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }
  function render(state, derived) {
    const vp = state.viewport;
    const theme = derived.theme;
    const perRow = vp.width / vp.fontScale < 200 ? 2 : 4;
    const usable = derived.usable;
    const hasProfiles = state.profiles.length > 0;
    const primary = derived.primary;
    const shown = derived.shown;
    const splitChecked = !shown.full.enabled;
    const offPhase = state.phase === 'IDLE' || state.phase === 'STOPPED';
    const dashed = offPhase && theme === 'light';
    const softDarkOutline = theme === 'dark' && !derived.on;
    const profileClickable = usable.length > 1 && derived.editable;
    const menuOpen = !!state.ui.profileMenuOpen && profileClickable;
    const bodyClass = `android-app ${derived.on ? 'is-on' : 'is-off'}`;
    const navItems = [
      ['TUNNEL', 'Туннель', 'tunnel'],
      ['SERVERS', 'Серверы', 'servers'],
      ['SHARE', 'Обмен', 'share'],
      ['ROUTES', 'Маршруты', 'routes']
    ];
    const chunks = [];
    for (let i = 0; i < navItems.length; i += perRow) chunks.push(navItems.slice(i, i + perRow));

    let home = '';
    if (derived.showAdd) {
      home += `<button class="android-primary-button" data-action="android-circle" data-testid="android-add-server"
        ${state.applying ? 'disabled' : ''}>Добавить сервер</button>`;
    } else {
      const showHalo = derived.on;
      const circleClass = `android-circle ${derived.on ? 'is-on' : 'is-off'} ${derived.on ? 'has-halo' : ''} ${dashed ? 'is-dashed' : ''} ${softDarkOutline ? 'is-soft-outline' : ''}`;
      home += `<div class="android-circle-slot ${showHalo ? 'has-halo' : ''}">
        ${showHalo ? '<span class="android-circle-halo" aria-hidden="true"></span>' : ''}
        <button class="${circleClass}" data-action="android-circle" data-testid="android-circle"
          aria-label="${esc(derived.circleLabel)}" ${derived.circleDisabled ? 'disabled' : ''}>
          ${dashed ? '<svg class="android-circle-ring" viewBox="0 0 236 236" aria-hidden="true" focusable="false"><circle cx="118" cy="118" r="117" fill="none" stroke="currentColor" stroke-width="2" stroke-dasharray="5 4" vector-effect="non-scaling-stroke"/></svg>' : ''}
          <span class="android-circle-icon">${icons.android('tunnel')}</span>
          <span class="android-circle-label android-autosize ${offPhase ? 'is-bold' : ''}" data-min-sp="${derived.waiting ? 12 : 12}"
            data-max-sp="${derived.on ? 22 : derived.waiting || derived.stopping ? 22 : 18}"
            data-max-lines="${derived.waiting ? 2 : 1}">${esc(derived.circleLabel)}</span>
        </button>
      </div>`;
    }
    home += `<div class="android-status ${state.phase === 'REPLIED' && !state.modeChangeInProgress ? 'is-confirmed' : ''}"
      data-testid="android-status" role="status" aria-live="polite">${esc(derived.statusText)}</div>`;

    for (const legacy of derived.legacyProfiles) {
      home += `<div class="android-legacy-message android-body-large" data-testid="android-legacy-message-${esc(legacy.id)}">${esc(legacy.message)}</div>
      <div class="android-legacy-action"><button class="android-outlined-button" data-action="android-legacy-try"
        data-profile-id="${esc(legacy.id)}" data-testid="android-legacy-try-${esc(legacy.id)}"
        ${legacy.disabled ? 'disabled' : ''}>${esc(legacy.label)}</button></div>`;
    }
    if (derived.openedProfileInfo) {
      home += `<div class="android-opened-note android-body-large" data-testid="android-opened-profile">${esc(derived.openedText)}</div>`;
    }
    if (derived.migrationRulesKept) {
      home += `<div class="android-migration-note android-body-large" data-testid="android-migration-note">${esc(derived.migrationRulesKept)}</div>`;
    }
    if (usable.length === 0) {
      home += `<div class="android-no-usable-note android-body-large" data-testid="android-no-usable-note">${esc(derived.noUsableNote)}</div>`;
    } else {
      if (derived.listsSummary != null) {
        home += `<div class="android-panel">
          <button class="android-row android-row-button" data-action="android-boundary" data-target="Маршруты по спискам"
            data-testid="android-lists-row">
            <span class="android-row-text"><span class="android-body-medium">Списки</span>
              <span class="android-body-medium android-muted">${esc(derived.listsSummary)}</span></span>
            <span class="android-chevron" aria-hidden="true">›</span>
          </button>
        </div>`;
      } else {
        const detail = primary ? primary.name : 'Добавить сервер';
        home += `<div class="android-panel-wrap">
          <div class="android-panel">
            <button class="android-row ${profileClickable ? 'android-row-button' : ''}" data-action="${profileClickable ? 'android-profile-row' : 'none'}"
              data-testid="android-profile-row" ${profileClickable ? 'aria-haspopup="listbox" aria-expanded="' + menuOpen + '"' : 'tabindex="-1"'}
              ${!derived.editable ? 'disabled' : ''}>
              <span class="android-row-text"><span class="android-body-medium">Основной профиль</span>
                <span class="android-body-medium android-muted" data-testid="android-profile-name">${esc(detail)}</span></span>
              ${profileClickable ? '<span class="android-chevron" aria-hidden="true">›</span>' : ''}
            </button>
          </div>
          ${menuOpen ? `<div class="android-dropdown" role="listbox" aria-label="Основной профиль" data-testid="android-profile-menu">
            ${usable.map((profile, index) => `<button class="android-dropdown-item android-body-large ${profile.id === primary.id ? 'is-selected' : ''}"
              role="option" aria-selected="${profile.id === primary.id}" data-action="android-profile-select" data-profile-id="${esc(profile.id)}"
              data-testid="android-profile-option-${esc(profile.id)}" data-first-menu-item="${index === 0 ? '1' : '0'}">${esc(profile.name)}</button>`).join('')}
          </div>` : ''}
        </div>`;
      }
      const switchDisabled = !derived.editable || !(shown.full.enabled || primary != null);
      const labelClass = vp.fontScale >= 1.75 ? 'android-split-label android-split-label-large' : 'android-split-label';
      home += `<div class="android-panel android-split-panel">
        <div class="android-split-row">
          <span class="${labelClass} android-body-medium">Раздельное туннелирование</span>
          <button class="android-switch ${splitChecked ? 'is-checked' : ''}" role="switch" aria-checked="${splitChecked}"
            aria-label="Раздельное туннелирование" data-action="android-toggle" data-testid="android-split-switch"
            ${switchDisabled ? 'disabled' : ''}><span class="android-switch-track"><span class="android-switch-thumb"></span></span></button>
        </div>
      </div>`;
      if (state.applying) {
        home += '<div class="android-linear-progress" role="progressbar" aria-label="Применение настроек" data-testid="android-progress"><span></span></div>';
      }
      if (derived.showLink) {
        home += `<div class="android-link-wrap"><button class="android-text-button android-label-large" data-action="android-boundary"
          data-target="Маршруты" data-testid="android-routes-link">Выбрать, что направить через VPN</button></div>`;
      }
    }
    if (state.applyError) {
      home += `<div class="android-apply-error android-body-medium" role="alert" data-testid="android-apply-error">${esc(state.applyError)}</div>`;
    }
    if (derived.applyVisible) {
      home += '<div class="android-hdivider android-apply-divider"></div>';
      if (derived.listsMode) {
        home += '<div class="android-pending-caption android-body-medium" data-testid="android-lists-pending">Есть неприменённые изменения</div>';
      }
      home += `<div class="android-apply-wrap"><button class="android-outlined-button" data-action="android-apply"
        data-testid="android-apply-button" ${derived.applyDisabled ? 'disabled' : ''}>${state.applying ? 'Применяем…' : 'Применить изменения'}</button></div>`;
      if (derived.emptyApply) {
        home += `<div class="android-empty-error android-body-medium" role="alert" data-testid="android-empty-apply-error">${esc(M.engine.EMPTY_SET_CANNOT_APPLY)}</div>`;
      }
    }
    if (derived.fullScope) {
      home += `<div class="android-scope android-body-large" data-testid="android-full-scope">${esc(derived.fullScope)}</div>`;
    }
    const navRows = chunks.map((row) => `<div class="android-nav-row" style="grid-template-columns:repeat(${row.length === chunks[0].length ? row.length : perRow}, minmax(0,1fr))">` +
      row.map(([key, label, icon], index) => `<button class="android-nav-item ${key === 'TUNNEL' ? 'is-selected' : ''}" data-action="android-nav"
        data-target="${label}" ${key === 'TUNNEL' ? 'aria-current="page"' : ''} data-testid="android-nav-${key}">
        <span class="android-nav-icon">${icons.android(icon)}</span>
        <span class="android-nav-label android-autosize" data-min-sp="8" data-max-sp="12" data-max-lines="1">${esc(label)}</span>
      </button>`).join('') + '</div>').join('');

    let overlays = '';
    if (state.ui.profileDialog) {
      const target = state.profiles.find((p) => p.id === state.ui.profileDialog);
      overlays += `<div class="android-dialog-backdrop" data-action="android-dialog-cancel" data-testid="android-profile-dialog-backdrop">
        <div class="android-dialog" role="dialog" aria-modal="true" aria-labelledby="android-dialog-title" data-testid="android-profile-dialog">
          <h2 id="android-dialog-title" class="android-headline-small">Сменить основной сервер?</h2>
          <p class="android-body-medium">Android применит выбранный сервер к действующему подключению.</p>
          <p class="android-body-small android-dialog-target">${esc(target ? target.name : '')}</p>
          <div class="android-dialog-actions">
            <button class="android-text-button android-label-large" data-action="android-dialog-cancel" data-testid="android-dialog-cancel">Отмена</button>
            <button class="android-text-button android-label-large" data-action="android-dialog-confirm" data-testid="android-dialog-confirm">Применить</button>
          </div>
        </div>
      </div>`;
    }
    if (state.ui.boundary) {
      overlays += `<div class="android-dialog-backdrop boundary-backdrop">
        <div class="boundary-dialog" role="dialog" aria-modal="true" aria-labelledby="android-boundary-title" data-testid="boundary-dialog">
          <div class="boundary-kicker">Граница контрольной точки 1</div>
          <h2 id="android-boundary-title" class="android-title-medium">${esc(state.ui.boundary)}</h2>
          <p class="android-body-medium">Этот экран не входит в интерактивный срез «Туннель». Его реализация — следующий этап; здесь показан только честный переход-заглушка.</p>
          <button class="android-outlined-button" data-action="android-boundary-close" data-testid="boundary-close">Понятно</button>
        </div>
      </div>`;
    }
    const snackbar = state.ui.snackbar ? `<div class="android-snackbar android-body-medium" role="status" data-testid="android-snackbar">${esc(state.ui.snackbar.message)}</div>` : '';

    return `<div class="${bodyClass}" data-testid="app-frame" data-platform="android" data-theme="${theme}"
      data-phase="${esc(state.phase)}" style="width:${vp.width}px;height:${vp.height}px;--fs:${vp.fontScale};--circle-d:${Math.max(72, Math.min(236, vp.width - 46))}px">
      <div class="android-scaffold">
        <main class="android-scroll" data-scroll-key="android" data-testid="android-scroll">
          <div class="android-column">
            <header class="android-header">
              <div class="android-header-row">
                <h1 class="android-title android-title-large">Туннель</h1>
                <button class="android-icon-button" data-action="android-boundary" data-target="Настройки"
                  aria-label="Настройки" data-testid="android-settings">${icons.android('settings')}</button>
              </div>
              <div class="android-hdivider"></div>
            </header>
            ${home}
          </div>
        </main>
        <nav class="android-nav" aria-label="Основная навигация" data-testid="android-bottom-nav">
          ${navRows}
        </nav>
      </div>
      ${overlays}
      ${snackbar}
    </div>`;
  }
  M.androidView = { render, esc };
})(typeof globalThis !== 'undefined' ? globalThis : this);
