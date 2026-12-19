(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const E = M.engine, S = M.scenarios;

  function esc(value) {
    return String(value == null ? '' : value)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }
  function options(items, selected) {
    return items.map(([value, label]) => `<option value="${esc(value)}" ${String(value) === String(selected) ? 'selected' : ''}>${esc(label)}</option>`).join('');
  }
  function ruleSummary(state) {
    return state.platform === 'android' ? E.android.draftSummary(state) : E.windows.draftSummary(state);
  }
  function diffPatterns(state) {
    if (state.platform === 'android') {
      const base = state.applied ? state.applied : state.saved;
      const mode = state.saved.library.mode;
      if (mode === 'lists') {
        const get = (lib) => new Set(((lib && lib.lists) || []).flatMap((list) => list.entries.domains));
        const a = get(base.library), b = get(state.saved.library);
        return [...[...b].filter((x) => !a.has(x)).map((x) => ['+', x]), ...[...a].filter((x) => !b.has(x)).map((x) => ['−', x])];
      }
      const get = (rules) => new Set(((rules && rules.domainRules) || []).map((r) => r.pattern));
      const a = get(base.rules), b = get(state.saved.rules);
      return [...[...b].filter((x) => !a.has(x)).map((x) => ['+', x]), ...[...a].filter((x) => !b.has(x)).map((x) => ['−', x])];
    }
    const base = state.effective, work = state.desired;
    const gather = (config) => new Set(
      config.library && config.library.enabled
        ? (config.library.lists || []).flatMap((list) => list.entries.domains)
        : Object.values(config.rulesByProfile || {}).flatMap((r) => r.domains)
    );
    const a = gather(base), b = gather(work);
    return [...[...b].filter((x) => !a.has(x)).map((x) => ['+', x]), ...[...a].filter((x) => !b.has(x)).map((x) => ['−', x])];
  }

  function renderToolbar(store, state, ds) {
    const p = store.activePlatform;
    const themeText = p === 'android'
      ? `Тема: ${state.themePreference === 'system' ? (state.systemDark ? 'системная → тёмная' : 'системная → светлая') : state.themePreference === 'dark' ? 'тёмная' : 'светлая'}`
      : 'Тема: светлая (зашита в shell)';
    const scenario = S.byId[store.scenarioByPlatform[p]];
    const viewportText = p === 'android'
      ? `${state.viewport.width} × ${state.viewport.height} px · fontScale ${state.viewport.fontScale.toFixed(2)}`
      : `${state.viewport.width} × ${state.viewport.height} px · окно WPF`;
    return `<div class="platform-switch" role="tablist" aria-label="Платформа">
        <button role="tab" aria-selected="${p === 'android'}" class="${p === 'android' ? 'is-active' : ''}" data-action="platform" data-platform="android" data-testid="platform-android">Android</button>
        <button role="tab" aria-selected="${p === 'windows'}" class="${p === 'windows' ? 'is-active' : ''}" data-action="platform" data-platform="windows" data-testid="platform-windows">Windows</button>
      </div>
      <div class="stage-meta">
        <span class="meta-chip"><strong>${viewportText}</strong></span>
        <span class="meta-chip">${esc(themeText)}</span>
        <span class="meta-chip" title="${esc(scenario ? scenario.label : '')}">Сценарий: ${esc(scenario ? scenario.label : '')}</span>
      </div>
      <span class="stage-toolbar-spacer"></span>
      <span class="meta-chip" title="Состояния задаются только этим стендом и не добавлены в интерфейс приложения">Тестовые состояния — снаружи приложения</span>`;
  }

  function renderPanel(store, state, ds) {
    const p = store.activePlatform;
    const scenarioItems = S.forPlatform(p).map((item) => [item.id, item.label]);
    const stats = ruleSummary(state);
    const diffs = diffPatterns(state);
    const logs = (store.logs || []).slice(-7).reverse();
    const profileCount = state.profiles.length;
    const noProfiles = profileCount === 0;
    let platformControls = '';
    if (p === 'android') {
      const phaseItems = E.ANDROID_PHASES.map((phase) => [phase, `${phase} — ${E.android.phaseLabel(phase)}`]);
      const openedItems = [['', '— не открыто —']].concat(state.profiles.map((profile) =>
        [profile.id, `${profile.name} · ${profile.id}${profile.requiresInvitation ? ' · нет приглашения' : ''}`]));
      if (state.openedProfile && !state.profiles.some((profile) => profile.id === state.openedProfile)) {
        openedItems.push([state.openedProfile, `${state.openedProfile} · профиль отсутствует`]);
      }
      const legacyChecks = state.profiles.length
        ? state.profiles.map((profile) => `<label class="radio-line"><input type="checkbox" data-change="android-legacy-choice"
            data-profile-id="${esc(profile.id)}" data-testid="harness-legacy-${esc(profile.id)}"
            ${state.legacyChoices.includes(profile.id) ? 'checked' : ''}> ${esc(profile.name)} · ${esc(profile.id)}</label>`).join('')
        : '<p class="hint">В сценарии нет профилей для legacyChoices.</p>';
      platformControls = `<div class="field">
          <label for="h-android-phase">Состояние VPN (Phase)</label>
          <select id="h-android-phase" data-change="android-phase" data-testid="harness-phase">${options(phaseItems, state.phase)}</select>
        </div>
        <div class="field">
          <label for="h-theme">Настройка темы</label>
          <select id="h-theme" data-change="theme-preference" data-testid="harness-theme">${options([['system', 'Системная'], ['light', 'Светлая'], ['dark', 'Тёмная']], state.themePreference)}</select>
        </div>
        <label class="radio-line"><input type="checkbox" data-change="system-dark" data-testid="harness-system-dark" ${state.systemDark ? 'checked' : ''} ${state.themePreference === 'system' ? '' : 'disabled'}> Системная тема тёмная</label>
        <label class="radio-line"><input type="checkbox" data-change="direct-available" data-testid="harness-direct" ${state.directAvailable ? 'checked' : ''}> DIRECT доступен (синтетический флаг)</label>
        <div class="field" style="margin-top:9px">
          <label for="h-opened-profile">Открытое подключение (OpenInTunnel из VPS)</label>
          <select id="h-opened-profile" data-change="android-opened-profile" data-testid="harness-opened-profile">${options(openedItems, state.openedProfile || '')}</select>
        </div>
        <div class="field">
          <span class="field-label">legacyChoices — синтетическое состояние службы</span>
          ${legacyChecks}
        </div>
        <div class="field-row" style="margin-top:9px">
          <div class="field"><label for="h-width">Ширина, dp</label><input id="h-width" data-change="viewport-width" data-testid="harness-width" type="number" min="240" max="800" value="${state.viewport.width}"></div>
          <div class="field"><label for="h-height">Высота, dp</label><input id="h-height" data-change="viewport-height" data-testid="harness-height" type="number" min="480" max="1200" value="${state.viewport.height}"></div>
        </div>
        <div class="field">
          <label for="h-fontscale">Масштаб шрифта Android</label>
          <select id="h-fontscale" data-change="font-scale" data-testid="harness-font-scale">${options([['1', '1.00 — обычный'], ['1.3', '1.30 — крупный'], ['1.75', '1.75 — порог подписи'], ['2', '2.00 — максимальный']], state.viewport.fontScale)}</select>
        </div>
        <div class="preset-row">
          <button class="preset-chip" data-action="android-size-preset" data-width="412" data-height="915" data-fs="1" data-testid="preset-a-default">412×915</button>
          <button class="preset-chip" data-action="android-size-preset" data-width="360" data-height="740" data-fs="1" data-testid="preset-a-compact">360×740</button>
          <button class="preset-chip" data-action="android-size-preset" data-width="360" data-height="740" data-fs="2" data-testid="preset-a-access">360×740 · 200%</button>
          <button class="preset-chip" data-action="android-size-preset" data-width="480" data-height="960" data-fs="1.3" data-testid="preset-a-wide">480×960 · 130%</button>
        </div>`;
    } else {
      const serviceItems = [['stopped', 'stopped — Остановлена'], ['startPending', 'startPending — Запускается…'], ['running', 'running — Работает'], ['stopPending', 'stopPending — Останавливается…'], ['paused', 'paused — Приостановлена']];
      const sessionItems = [['', '— (null / ещё не проверено)'], ['ready', 'ready — сессия подтверждена'], ['connecting', 'connecting — ожидаем ответ'], ['recovering', 'recovering — восстановление'], ['unavailable', 'unavailable — не подтверждена'], ['partial', 'partial — часть маршрутов'], ['error', 'error — ошибка проверки']];
      const busyReason = state.sessionBusy ? state.sessionBusy.reason : 'none';
      const compat = state.compatibilityAction || 'none';
      const openedItems = [['', '— не открыто —']].concat(state.profiles.map((profile) => {
        const key = E.windows.ruleProfileKey(profile);
        return [key, `${profile.name} · ${key}`];
      }));
      if (state.openedProfileKey && !state.profiles.some((profile) => E.windows.ruleProfileKey(profile) === state.openedProfileKey)) {
        openedItems.push([state.openedProfileKey, `${state.openedProfileKey} · профиль отсутствует`]);
      }
      platformControls = `<div class="field-row">
          <div class="field"><label for="h-win-service">Служба (ServiceStatus)</label><select id="h-win-service" data-change="win-service" data-testid="harness-win-service">${options(serviceItems, state.serviceStatus)}</select></div>
          <div class="field"><label for="h-win-session">Сессия</label><select id="h-win-session" data-change="win-session" data-testid="harness-win-session">${options(sessionItems, state.sessionState || '')}</select></div>
        </div>
        <div class="field-row three">
          <div class="field"><label for="h-win-busy">Занятость</label><select id="h-win-busy" data-change="win-busy" data-testid="harness-win-busy">${options([['none', 'нет'], ['server_busy', 'server_busy'], ['invitation_busy', 'invitation_busy']], busyReason)}</select></div>
          <div class="field"><label for="h-win-retry">Повтор, с</label><input id="h-win-retry" data-change="win-retry" data-testid="harness-win-retry" type="number" min="0" max="600" value="${state.sessionBusy ? state.sessionBusy.retryAfterSeconds : 0}"></div>
          <div class="field"><label for="h-win-compat">Вход</label><select id="h-win-compat" data-change="win-compat" data-testid="harness-win-compat">${options([['none', 'обычный'], ['reset_challenge', 'reset_challenge'], ['compat', 'совместимый']], compat)}</select></div>
        </div>
        <div class="field">
          <label for="h-win-opened-profile">Открытое подключение (OpenInTunnel из VPS)</label>
          <select id="h-win-opened-profile" data-change="win-opened-profile" data-testid="harness-win-opened-profile">${options(openedItems, state.openedProfileKey || '')}</select>
        </div>
        <p class="hint">Уход с вкладки «Туннель» (навигация, настройки, строка списков) сбрасывает открытое подключение; в Android openedProfile сохраняется при переходах.</p>
        <div class="field-row" style="margin-top:9px">
          <div class="field"><label for="h-width">Ширина окна, px</label><input id="h-width" data-change="viewport-width" data-testid="harness-width" type="number" min="855" max="1600" value="${state.viewport.width}"></div>
          <div class="field"><label for="h-height">Высота окна, px</label><input id="h-height" data-change="viewport-height" data-testid="harness-height" type="number" min="530" max="1000" value="${state.viewport.height}"></div>
        </div>
        <div class="preset-row">
          <button class="preset-chip" data-action="windows-size-preset" data-width="1000" data-height="570" data-testid="preset-w-default">1000×570</button>
          <button class="preset-chip" data-action="windows-size-preset" data-width="855" data-height="530" data-testid="preset-w-min">855×530 минимум</button>
          <button class="preset-chip" data-action="windows-size-preset" data-width="1200" data-height="720" data-testid="preset-w-large">1200×720</button>
        </div>
        <p class="hint">Палитра оболочки Windows зашита в XAML. Переключателя темы в исходнике нет; dark-режим для Windows не выдумывается.</p>`;
    }
    const applyOutcome = state.nextApplyOutcome || 'success';
    const modeOutcome = state.nextModeOutcome || 'success';
    const startOutcome = state.nextStartOutcome || 'success';
    const revertDisabled = p === 'android' ? !state.applied : false;
    const addedText = diffs.map(([sign, text]) => `<span class="${sign === '+' ? 'plus' : 'minus'}">${sign} ${esc(text)}</span>`).join(' · ');
    return `<div class="harness-head">
        <div class="harness-kicker">Испытательный стенд</div>
        <h2>Тестовые состояния</h2>
        <p>Всё в этой панели находится <b>вне</b> интерфейса MIGA. Данные и ответы службы синтетические.</p>
      </div>
      <div class="harness-body">
        <section class="harness-section">
          <h3>Сценарий <span class="mini">${p === 'android' ? 'Android' : 'Windows'}</span></h3>
          <div class="field">
            <label for="h-scenario">Набор исходных данных</label>
            <select id="h-scenario" data-change="scenario" data-testid="harness-scenario">${options(scenarioItems, store.scenarioByPlatform[p])}</select>
          </div>
          <p class="hint">Сценарий заменяет сохранённые настройки, применённый снимок и состояние. Правки через элементы приложения сохраняются в этой вкладке до сброса или перезагрузки.</p>
        </section>
        <section class="harness-section">
          <h3>Платформа и состояния <span class="mini">${p === 'android' ? 'Compose' : 'WPF'}</span></h3>
          ${platformControls}
        </section>
        <section class="harness-section">
          <h3>Черновик правил <span class="mini">вне приложения</span></h3>
          <div class="rule-stats" data-testid="harness-rule-stats">
            <div class="rule-stat"><b>${stats.apps}</b><span>прил.</span></div>
            <div class="rule-stat"><b>${stats.domains}</b><span>домен.</span></div>
            <div class="rule-stat"><b>${stats.ips}</b><span>IP</span></div>
            <div class="rule-stat"><b>${stats.lists}</b><span>${stats.mode === 'lists' ? 'списки' : 'режим'}</span></div>
          </div>
          <div class="diff-line" data-testid="harness-diff">${diffs.length ? addedText : '<span style="color:#76859d">Отличий от действующего снимка нет</span>'}</div>
          <div class="button-row" style="margin-top:8px">
            <button class="harness-btn" data-action="harness-add-rule" data-testid="harness-add-rule" ${noProfiles ? 'disabled' : ''}>+ тестовое правило</button>
            <button class="harness-btn" data-action="harness-clear-rules" data-testid="harness-clear-rules" ${noProfiles ? 'disabled' : ''}>Очистить правила</button>
          </div>
          <div class="button-row" style="margin-top:5px">
            <button class="harness-btn" data-action="harness-revert-rules" data-testid="harness-revert-rules" ${revertDisabled || noProfiles ? 'disabled' : ''}>Вернуть к действующим</button>
          </div>
          <p class="hint">Это внешнее воздействие на сохранённый черновик, не редактор экрана «Маршрутизация». Кнопка применения и её состояния остаются настоящими элементами макета приложения.</p>
        </section>
        <section class="harness-section">
          <details>
            <summary style="cursor:pointer;font-size:11px;font-weight:700;color:#596a85;text-transform:uppercase;letter-spacing:.09em">Исход следующей операции</summary>
            <div class="field-row" style="margin-top:9px">
              <div class="field"><label for="h-apply-outcome">Применить</label><select id="h-apply-outcome" data-change="outcome-apply" data-testid="harness-outcome-apply">${options([['success', 'успех'], ['error', 'ошибка']], applyOutcome)}</select></div>
              <div class="field"><label for="h-mode-outcome">Сменить режим</label><select id="h-mode-outcome" data-change="outcome-mode" data-testid="harness-outcome-mode">${options([['success', 'успех'], ['error', 'ошибка']], modeOutcome)}</select></div>
            </div>
            <div class="field"><label for="h-start-outcome">Подключение</label><select id="h-start-outcome" data-change="outcome-start" data-testid="harness-outcome-start">${options([['success', 'успех'], ['unavailable', 'ошибка запуска']], startOutcome)}</select></div>
            <p class="hint">Сбои задаются только здесь: нажатия в приложении вызовут синтетический отказ службы по выбранному исходу.</p>
          </details>
        </section>
        <section class="harness-section">
          <h3>Журнал действий <span class="mini">последние ${Math.min(7, (store.logs || []).length)}</span></h3>
          <ul class="harness-log" data-testid="harness-log">${logs.length ? logs.map((line) => `<li>${esc(line)}</li>`).join('') : '<li>Пока пусто. Нажмите элемент в макете или сценарий.</li>'}</ul>
        </section>
        <div class="harness-foot">
          <button class="harness-btn danger" data-action="reset" data-testid="harness-reset">Сбросить стенд</button>
          <small>КТ-1 · commit 7695780</small>
        </div>
      </div>`;
  }
  M.harness = { renderToolbar, renderPanel };
})(typeof globalThis !== 'undefined' ? globalThis : this);
