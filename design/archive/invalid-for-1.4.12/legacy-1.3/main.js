(function () {
  'use strict';
  const M = window.MigaDesign;
  const E = M.engine, S = M.scenarios;
  const STORAGE_KEY = 'miga-design.control-point-1.v1';
  const elToolbar = document.getElementById('stage-toolbar');
  const elApp = document.getElementById('app-mount');
  const elPanel = document.getElementById('harness-panel');
  const epochs = { android: 0, windows: 0 };
  let timingScale = 1;
  let snackSeq = 0;
  let resetScrollPending = false;
  let outcomesOpen = false;
  let lastMenuOpen = { android: false, windows: false };
  let lastDialogOpen = false;
  let lastWinApplyError = '';

  function freshStore() {
    return {
      version: 1,
      activePlatform: 'android',
      scenarioByPlatform: { android: 'android-connected', windows: 'win-connected' },
      stateByPlatform: {
        android: S.create('android-connected'),
        windows: S.create('win-connected')
      },
      logs: []
    };
  }
  function normalizeStore(raw) {
    if (!raw || raw.version !== 1 || !raw.stateByPlatform) return null;
    try {
      return {
        version: 1,
        activePlatform: raw.activePlatform === 'windows' ? 'windows' : 'android',
        scenarioByPlatform: {
          android: S.byId[raw.scenarioByPlatform && raw.scenarioByPlatform.android] ? raw.scenarioByPlatform.android : 'android-connected',
          windows: S.byId[raw.scenarioByPlatform && raw.scenarioByPlatform.windows] ? raw.scenarioByPlatform.windows : 'win-connected'
        },
        stateByPlatform: {
          android: E.normalizeAndroidState(raw.stateByPlatform.android),
          windows: E.normalizeWindowsState(raw.stateByPlatform.windows)
        },
        logs: Array.isArray(raw.logs) ? raw.logs.slice(-40) : []
      };
    } catch (_) { return null; }
  }
  function loadStore() {
    try {
      const raw = window.localStorage.getItem(STORAGE_KEY);
      if (!raw) return null;
      return normalizeStore(JSON.parse(raw));
    } catch (_) { return null; }
  }
  let store = loadStore() || freshStore();

  function activeState() { return store.stateByPlatform[store.activePlatform]; }
  function derived(state) {
    return state.platform === 'android' ? E.android.derived(state) : E.windows.derived(state);
  }
  function bump(platform) { epochs[platform] = (epochs[platform] || 0) + 1; }
  function scheduleFor(platform, ms, fn) {
    const epoch = epochs[platform];
    window.setTimeout(function () {
      if (epochs[platform] !== epoch) return;
      fn();
    }, Math.max(4, Math.round(ms * timingScale)));
  }
  function log(text) {
    const time = new Date().toLocaleTimeString('ru-RU', { hour12: false });
    store.logs.push(`${time}  ${text}`);
    if (store.logs.length > 40) store.logs.splice(0, store.logs.length - 40);
  }
  function isStable(platform) {
    if (platform === 'android') {
      const s = store.stateByPlatform.android;
      return !s.applying && !s.operation && !['PREPARING', 'STARTING', 'STOPPING'].includes(s.phase);
    }
    const w = store.stateByPlatform.windows;
    return !w.busy && !['startPending', 'stopPending'].includes(w.serviceStatus);
  }
  function snapshotForStorage() {
    const copy = E.clone({
      version: store.version,
      activePlatform: store.activePlatform,
      scenarioByPlatform: store.scenarioByPlatform,
      stateByPlatform: store.stateByPlatform,
      logs: store.logs
    });
    copy.stateByPlatform.android = E.normalizeAndroidState(copy.stateByPlatform.android);
    copy.stateByPlatform.windows = E.normalizeWindowsState(copy.stateByPlatform.windows);
    return copy;
  }
  function persistIfStable() {
    if (!isStable('android') || !isStable('windows')) return;
    try { window.localStorage.setItem(STORAGE_KEY, JSON.stringify(snapshotForStorage())); } catch (_) { /* file:// storage can be unavailable */ }
  }

  function showSnackbarAndroid(state, message) {
    const id = ++snackSeq;
    state.ui.snackbar = { id, message };
    scheduleFor('android', 4200, function () {
      if (state.ui.snackbar && state.ui.snackbar.id === id) {
        state.ui.snackbar = null;
        render();
      }
    });
  }

  function fitAndroidTexts() {
    const app = elApp.querySelector('.android-app');
    if (!app) return;
    const scale = Number(app.style.getPropertyValue('--fs')) || 1;
    app.querySelectorAll('.android-autosize').forEach(function (node) {
      const min = Number(node.dataset.minSp) * scale;
      const max = Number(node.dataset.maxSp) * scale;
      let size = max;
      node.style.fontSize = size + 'px';
      let guard = 0;
      while (size > min + 0.01 && node.scrollWidth > node.clientWidth + 0.5 && guard < 120) {
        size = Math.max(min, size - 0.5);
        node.style.fontSize = size + 'px';
        guard += 1;
      }
    });
  }

  function focusBySelector(selector) {
    const node = document.querySelector(selector);
    if (node && typeof node.focus === 'function' && !node.disabled) node.focus({ preventScroll: true });
  }

  function render() {
    const platform = store.activePlatform;
    const state = activeState();
    const ds = derived(state);
    const resetRequested = resetScrollPending;
    const focusedKey = document.activeElement && document.activeElement.getAttribute
      ? document.activeElement.getAttribute('data-testid') : null;
    const scrolls = {};
    document.querySelectorAll('[data-scroll-key]').forEach(function (node) {
      scrolls[node.getAttribute('data-scroll-key')] = node.scrollTop;
    });
    const harnessScroll = elPanel.scrollTop;
    const menuOpenBefore = !!(state.ui && state.ui.profileMenuOpen);
    const dialogOpen = !!(state.ui && (state.ui.boundary || state.ui.profileDialog));

    elToolbar.innerHTML = M.harness.renderToolbar(store, state, ds);
    elApp.innerHTML = platform === 'android'
      ? M.androidView.render(state, ds)
      : M.windowsView.render(state, ds);
    elPanel.innerHTML = M.harness.renderPanel(store, state, ds);
    const details = elPanel.querySelector('details');
    if (details) details.open = outcomesOpen;

    if (!resetScrollPending) {
      elApp.querySelectorAll('[data-scroll-key]').forEach(function (node) {
        const key = node.getAttribute('data-scroll-key');
        if (Object.prototype.hasOwnProperty.call(scrolls, key)) node.scrollTop = scrolls[key];
      });
    } else {
      resetScrollPending = false;
      elApp.querySelectorAll('[data-scroll-key]').forEach(function (node) { node.scrollTop = 0; });
    }
    elPanel.scrollTop = harnessScroll;

    fitAndroidTexts();
    if (platform === 'windows') {
      const winScroll = elApp.querySelector('[data-testid="win-scroll"]');
      const winApplyError = elApp.querySelector('[data-testid="win-apply-error"]');
      if (state.applyError && winApplyError && winScroll && (state.applyError !== lastWinApplyError || resetRequested)) {
        // Mirrors MainWindow.xaml.cs: ApplyPreparedErrorText.BringIntoView().
        // Scroll only by the deficit, as WPF BringIntoView does; keep as much of the stack visible as possible.
        const viewport = winScroll.getBoundingClientRect();
        const errorRect = winApplyError.getBoundingClientRect();
        const deficit = errorRect.bottom - viewport.bottom;
        if (deficit > 0) winScroll.scrollTop += deficit + 1;
      }
      lastWinApplyError = state.applyError;
    }

    if (menuOpenBefore && !lastMenuOpen[platform]) {
      focusBySelector(platform === 'android' ? '[data-testid="android-profile-menu"] [role="option"]' : '[data-testid="win-profile-menu"] [role="option"]');
    } else if (dialogOpen && !lastDialogOpen) {
      focusBySelector(platform === 'android' && state.ui.profileDialog
        ? '[data-testid="android-dialog-confirm"]'
        : '[data-testid="boundary-close"]');
    } else if (focusedKey) {
      focusBySelector(`[data-testid="${window.CSS && CSS.escape ? CSS.escape(focusedKey) : focusedKey}"]`);
    }
    lastMenuOpen[platform] = menuOpenBefore;
    lastDialogOpen = dialogOpen;
    persistIfStable();
  }

  function loadScenario(id, announce) {
    const scenario = S.byId[id];
    if (!scenario) return;
    const platform = scenario.platform;
    bump(platform);
    store.stateByPlatform[platform] = S.create(id);
    store.scenarioByPlatform[platform] = id;
    store.activePlatform = platform;
    resetScrollPending = true;
    lastMenuOpen[platform] = false;
    lastDialogOpen = false;
    if (announce !== false) log(`${platform === 'android' ? 'Android' : 'Windows'}: сценарий «${scenario.label}»`);
    render();
  }

  function resetAll() {
    bump('android'); bump('windows');
    store = freshStore();
    lastMenuOpen = { android: false, windows: false };
    lastDialogOpen = false;
    resetScrollPending = true;
    log('Стенд сброшен: Android · «Работает · 2 профиля · без черновика»');
    render();
  }

  /* ───── Android asynchronous simulations ───── */
  function runAndroidConnect(state) {
    scheduleFor('android', 520, function () {
      if (state.phase !== 'PREPARING') return;
      E.android.advanceConnect(state, 'starting');
      log('Android: Подготовка → Запуск подключения (STARTING)');
      render();
      scheduleFor('android', 520, function () {
        if (state.phase !== 'STARTING') return;
        const out = E.android.advanceConnect(state, 'finish');
        if (out === 'UNAVAILABLE') {
          log('Android: запуск не удался → UNAVAILABLE');
          showSnackbarAndroid(state, 'Не удалось запустить туннель');
          render();
          return;
        }
        log('Android: локальный VPN запущен → RUNNING');
        render();
        scheduleFor('android', 600, function () {
          if (state.phase !== 'RUNNING') return;
          E.android.advanceConnect(state, 'replied');
          log('Android: получен подтверждённый ответ сервера → REPLIED');
          render();
        });
      });
    });
  }
  function runAndroidStop(state) {
    scheduleFor('android', 520, function () {
      if (state.phase !== 'STOPPING') return;
      E.android.completeStop(state);
      log('Android: остановка завершена → STOPPED');
      render();
    });
  }
  function runAndroidLegacy(state, profileId) {
    scheduleFor('android', 650, function () {
      if (!state.legacyPending.includes(profileId)) return;
      const out = E.android.completeLegacyRetry(state, profileId, true);
      const source = state.applied && Array.isArray(state.applied.profiles) ? state.applied.profiles : state.profiles;
      const profile = source.find((item) => item.id === profileId);
      log(out === 'LEGACY_REPLY'
        ? `Android: сервер «${profile ? profile.name : profileId}» подключён по legacy-пути → LEGACY_REPLY`
        : `Android: legacy-повтор для «${profile ? profile.name : profileId}» → ${out}`);
      render();
    });
  }
  function runAndroidMode(state) {
    scheduleFor('android', 620, function () {
      if (!state.applying || !state.operation || state.operation.kind !== 'mode') return;
      const fail = state.nextModeOutcome === 'error';
      E.android.completeOperation(state, { ok: !fail, error: fail ? E.MODE_ROLLED_BACK : undefined });
      log(fail ? 'Android: смена режима отклонена, прежний режим восстановлен' : 'Android: режим применён к действующей сессии');
      render();
    });
  }
  function runAndroidApply(state) {
    scheduleFor('android', 600, function () {
      if (!state.applying || !state.operation || state.operation.kind !== 'apply') return;
      const fail = state.nextApplyOutcome === 'error';
      E.android.completeOperation(state, { ok: !fail, error: fail ? E.APPLY_FAILED_ANDROID : undefined });
      log(fail ? 'Android: применение черновика не подтверждено, черновик сохранён' : 'Android: черновик применён, кнопка скрыта');
      render();
    });
  }
  function handleAndroidRequest(state, result) {
    if (!result || result.type === 'noop') return;
    if (result.type === 'navigate-add') {
      log('Android: переход «Добавить подключение» — вне среза КТ-1');
      state.ui.boundary = 'Добавить подключение';
      render();
    } else if (result.type === 'navigate-routes') {
      log('Android: переход «Маршруты» — вне среза КТ-1');
      showSnackbarAndroid(state, result.message);
      state.ui.boundary = 'Маршруты';
      render();
    } else if (result.type === 'navigate-servers') {
      log('Android: переход «Серверы» — вне среза КТ-1');
      showSnackbarAndroid(state, result.message);
      state.ui.boundary = 'Серверы';
      render();
    } else if (result.type === 'snackbar') {
      log('Android: запуск не начат — показано сообщение');
      showSnackbarAndroid(state, result.message);
      render();
    } else if (result.type === 'start') {
      log('Android: Подключить → PREPARING');
      render();
      runAndroidConnect(state);
    } else if (result.type === 'stopped') {
      log('Android: ожидание отменено → STOPPED');
      render();
    } else if (result.type === 'stopping') {
      log('Android: Выключить → STOPPING');
      render();
      runAndroidStop(state);
    }
  }
  function androidStartOrStop(state) {
    const ds = E.android.derived(state);
    const result = ds.on || ds.waiting ? E.android.requestStop(state) : E.android.requestStart(state);
    handleAndroidRequest(state, result);
  }

  /* ───── Windows asynchronous simulations ───── */
  function runWindowsStop(state) {
    scheduleFor('windows', 520, function () {
      if (state.busy !== 'stop') return;
      E.windows.completeStop(state);
      log('Windows: служба остановлена → stopped');
      render();
    });
  }
  function runWindowsConnect(state) {
    scheduleFor('windows', 520, function () {
      if (state.busy !== 'connect' || state.serviceStatus !== 'startPending') return;
      const ok = state.nextStartOutcome !== 'unavailable';
      E.windows.completeConnectStart(state, ok, 'Не удалось запустить службу MIGA.');
      if (ok) {
        log('Windows: служба запущена, проверяем сессию');
        render();
        scheduleFor('windows', 480, function () {
          if (state.busy !== 'connect' || state.serviceStatus !== 'running') return;
          E.windows.completeConnectPoll(state, 'ready');
          log('Windows: сессия подтверждена сервером');
          render();
        });
      } else {
        log('Windows: запуск службы не удался');
        render();
      }
    });
  }
  function runWindowsMode(state) {
    scheduleFor('windows', 620, function () {
      if (state.busy !== 'mode') return;
      const fail = state.nextModeOutcome === 'error';
      E.windows.completeMode(state, !fail, fail ? E.MODE_FAILED_WINDOWS : undefined);
      log(fail ? 'Windows: смена режима не подтверждена, действующий режим сохранён' : 'Windows: режим применён к действующей сессии');
      render();
    });
  }
  function runWindowsApply(state) {
    scheduleFor('windows', 620, function () {
      if (state.busy !== 'config') return;
      const fail = state.nextApplyOutcome === 'error';
      E.windows.completeApply(state, !fail, fail ? E.APPLY_FAILED_WINDOWS : undefined);
      log(fail ? 'Windows: применение не подтверждено, черновик сохранён' : 'Windows: изменения применены, кнопка скрыта');
      render();
    });
  }
  function winToggleOrCircle(state) {
    const usable = E.windows.usableProfiles(state);
    if (usable.length === 0) {
      log('Windows: переход «Добавить сервер» — вне среза КТ-1');
      state.ui.boundary = 'Добавить сервер';
      render();
      return;
    }
    const ok = E.windows.requestToggle(state);
    if (!ok) return;
    if (state.busy === 'stop') {
      log('Windows: Отключиться → Останавливается…');
      render();
      runWindowsStop(state);
    } else if (state.busy === 'connect') {
      log('Windows: Подключиться → Запускается…');
      render();
      runWindowsConnect(state);
    }
  }

  function closeMenusOutside(target) {
    let changed = false;
    const a = store.stateByPlatform.android;
    const w = store.stateByPlatform.windows;
    if (a.ui.profileMenuOpen && !target.closest('.android-panel-wrap')) { a.ui.profileMenuOpen = false; changed = true; }
    if (w.ui.profileMenuOpen && !target.closest('.win-profile-wrap')) { w.ui.profileMenuOpen = false; changed = true; }
    return changed;
  }

  function onClick(event) {
    const target = event.target;
    const actionEl = target.closest ? target.closest('[data-action]') : null;
    const closesMenus = closeMenusOutside(target);
    if (!actionEl) {
      if (closesMenus) render();
      return;
    }
    const action = actionEl.dataset.action;
    if (!action || action === 'none') {
      if (closesMenus) render();
      return;
    }
    const platform = store.activePlatform;
    const state = store.stateByPlatform[platform];
    if (platform === 'windows' && actionEl.dataset.leavesTunnel === '1' && state.openedProfileKey) {
      E.windows.setOpenedProfile(state, null);
      log('Windows: уход с вкладки «Туннель» → открытое подключение сброшено');
    }
    let needsRender = true;
    switch (action) {
      case 'platform': {
        const wanted = actionEl.dataset.platform;
        if (wanted === 'android' || wanted === 'windows') {
          if (store.activePlatform !== wanted) {
            store.activePlatform = wanted;
            resetScrollPending = true;
            log(`Стенд: активная платформа ${wanted === 'android' ? 'Android' : 'Windows'}`);
          }
        }
        break;
      }
      case 'reset': resetAll(); return;
      case 'android-size-preset':
      case 'windows-size-preset': {
        state.viewport.width = Number(actionEl.dataset.width);
        state.viewport.height = Number(actionEl.dataset.height);
        if (state.platform === 'android') state.viewport.fontScale = Number(actionEl.dataset.fs);
        log(state.platform === 'android'
          ? `Android: размер макета ${state.viewport.width}×${state.viewport.height}, fontScale ${state.viewport.fontScale}`
          : `Windows: размер окна ${state.viewport.width}×${state.viewport.height}`);
        E.clone(state.viewport);
        state.revision += 1;
        break;
      }
      case 'harness-add-rule': {
        const ok = state.platform === 'android' ? E.android.addDraftRule(state) : E.windows.addDraftRule(state);
        if (ok) log(`${state.platform === 'android' ? 'Android' : 'Windows'}: внешнее изменение черновика — добавлено тестовое правило`);
        break;
      }
      case 'harness-clear-rules': {
        if (state.platform === 'android') E.android.clearDraftRules(state); else E.windows.clearDraftRules(state);
        log(`${state.platform === 'android' ? 'Android' : 'Windows'}: внешнее изменение черновика — правила очищены`);
        break;
      }
      case 'harness-revert-rules': {
        if (state.platform === 'android') E.android.revertDraft(state); else E.windows.revertDraft(state);
        log(`${state.platform === 'android' ? 'Android' : 'Windows'}: черновик возвращён к действующим правилам`);
        break;
      }
      case 'android-boundary': {
        state.ui.boundary = actionEl.dataset.target || 'Экран';
        log(`Android: переход «${state.ui.boundary}» — вне среза КТ-1`);
        break;
      }
      case 'android-boundary-close': state.ui.boundary = null; break;
      case 'android-legacy-try': {
        const profileId = actionEl.dataset.profileId;
        const ok = E.android.tryLegacy(state, profileId);
        if (ok) {
          const source = state.applied && Array.isArray(state.applied.profiles) ? state.applied.profiles : state.profiles;
          const profile = source.find((item) => item.id === profileId);
          log(`Android: «Подключиться к серверу прежней версии» для «${profile ? profile.name : profileId}» → RETRYING`);
          render();
          runAndroidLegacy(state, profileId);
          return;
        }
        break;
      }
      case 'android-dialog-cancel':
        if (state.ui.profileDialog) { E.android.confirmProfileDialog(state, false); log('Android: смена профиля отменена'); }
        break;
      case 'android-dialog-confirm': {
        const wasOpen = !!state.ui.profileDialog;
        const ok = E.android.confirmProfileDialog(state, true);
        if (wasOpen) {
          log(ok ? 'Android: подтверждена смена профиля — применяем действующие правила' : 'Android: смена профиля недоступна');
          render();
          if (ok) runAndroidMode(state);
          return;
        }
        break;
      }
      case 'android-profile-row': {
        if (E.android.derived(state).editable && E.android.usableProfiles(state).length > 1) {
          state.ui.profileMenuOpen = !state.ui.profileMenuOpen;
        }
        break;
      }
      case 'android-profile-select': {
        const id = actionEl.dataset.profileId;
        state.ui.profileMenuOpen = false;
        const result = E.android.requestProfile(state, id);
        if (result === 'dialog') log('Android: выбран другой профиль — запрос подтверждения');
        if (result === 'changed') log('Android: основной профиль сохранён (VPN выключен)');
        break;
      }
      case 'android-toggle': {
        const wasOn = E.android.tunnelOn(state);
        const ok = E.android.requestToggle(state);
        if (!ok) break;
        if (wasOn) {
          log('Android: Раздельное туннелирование → применяем режим к действующей сессии');
          render();
          runAndroidMode(state);
          return;
        }
        log(state.saved.full.enabled
          ? 'Android: Раздельное туннелирование включено — правила сохранены'
          : 'Android: Раздельное туннелирование выключено — полный режим');
        break;
      }
      case 'android-apply': {
        const ok = E.android.beginApplyDraft(state);
        if (ok) {
          log('Android: «Применить изменения» → применяем черновик');
          render();
          runAndroidApply(state);
          return;
        }
        break;
      }
      case 'android-circle': androidStartOrStop(state); break;
      case 'android-nav': {
        const targetName = actionEl.dataset.target;
        if (targetName !== 'Туннель') {
          state.ui.boundary = targetName;
          log(`Android: переход «${targetName}» — вне среза КТ-1`);
        }
        break;
      }
      case 'win-boundary': {
        state.ui.boundary = actionEl.dataset.target || 'Экран';
        log(`Windows: переход «${state.ui.boundary}» — вне среза КТ-1`);
        break;
      }
      case 'win-boundary-close': state.ui.boundary = null; break;
      case 'win-nav': {
        const targetName = actionEl.dataset.target;
        if (targetName !== 'Туннель') {
          state.ui.boundary = targetName;
          log(`Windows: переход «${targetName}» — вне среза КТ-1`);
        }
        break;
      }
      case 'win-profile-toggle': {
        if (E.windows.derived(state).canInteract && E.windows.usableProfiles(state).length > 1) {
          state.ui.profileMenuOpen = !state.ui.profileMenuOpen;
        }
        break;
      }
      case 'win-profile-select': {
        const id = actionEl.dataset.profileId;
        state.ui.profileMenuOpen = false;
        const ok = E.windows.requestProfile(state, id);
        if (ok) {
          log(state.busy === 'mode'
            ? 'Windows: выбран профиль, меняющий трафик — применяем к сессии'
            : 'Windows: основной профиль изменён');
          if (state.busy === 'mode') { render(); runWindowsMode(state); return; }
        }
        break;
      }
      case 'win-toggle': {
        const nextMode = state.effective.mode === 'split' ? 'full' : 'split';
        const ok = E.windows.requestMode(state, nextMode);
        if (ok) {
          log(nextMode === 'full'
            ? 'Windows: Раздельное туннелирование выключено → полный режим'
            : 'Windows: Раздельное туннелирование включено → правила');
          if (state.busy === 'mode') { render(); runWindowsMode(state); return; }
        }
        break;
      }
      case 'win-circle':
      case 'win-add-server': winToggleOrCircle(state); break;
      case 'win-apply': {
        const ok = E.windows.requestApply(state);
        if (ok) {
          log('Windows: «Применить изменения» → применяем черновик');
          render();
          runWindowsApply(state);
          return;
        }
        break;
      }
      case 'win-compat': {
        const ok = E.windows.requestCompatibility(state);
        if (ok) {
          log('Windows: запрос совместимого входа');
          render();
          scheduleFor('windows', 520, function () {
            if (state.busy !== 'compat') return;
            const fine = state.nextCompatOutcome !== 'error';
            E.windows.completeCompatibility(state, fine);
            log(fine ? 'Windows: совместимый вход запущен, ожидаем ответ' : 'Windows: не удалось передать действие службе');
            render();
          });
          return;
        }
        break;
      }
      case 'win-dismiss-notification': {
        E.windows.dismissNotification(state, actionEl.dataset.id);
        break;
      }
      default: needsRender = false;
    }
    if (needsRender) render();
  }

  function onChange(event) {
    const el = event.target.closest ? event.target.closest('[data-change]') : null;
    if (!el) return;
    const kind = el.dataset.change;
    const platform = store.activePlatform;
    const state = store.stateByPlatform[platform];
    if (kind === 'scenario') { loadScenario(el.value); return; }
    if (platform === 'android') {
      if (kind === 'android-phase') {
        bump('android');
        state.ui.boundary = null; state.ui.profileDialog = null; state.ui.snackbar = null;
        E.android.setPhase(state, el.value);
        log(`Android: тестовое состояние Phase = ${el.value}`);
        render(); return;
      }
      if (kind === 'theme-preference') {
        E.android.setTheme(state, el.value, state.systemDark);
        log(`Android: настройка темы = ${el.value}`);
        render(); return;
      }
      if (kind === 'system-dark') {
        E.android.setTheme(state, state.themePreference, el.checked);
        log(`Android: системная тема тёмная = ${el.checked ? 'да' : 'нет'}`);
        render(); return;
      }
      if (kind === 'direct-available') {
        state.directAvailable = !!el.checked; E.android.touch(state);
        log(`Android: DIRECT доступен = ${el.checked ? 'да' : 'нет'}`);
        render(); return;
      }
      if (kind === 'android-opened-profile') {
        E.android.setOpenedProfile(state, el.value || null);
        log(`Android: тестовый OpenInTunnel → ${el.value || 'не открыто'}`);
        render(); return;
      }
      if (kind === 'android-legacy-choice') {
        const profileId = el.dataset.profileId;
        E.android.setLegacyChoice(state, profileId, el.checked);
        log(`Android: legacyChoices ${el.checked ? 'добавлен' : 'убран'} ${profileId}`);
        render(); return;
      }
      if (kind === 'viewport-width' || kind === 'viewport-height') {
        if (kind === 'viewport-width') state.viewport.width = Math.max(240, Math.min(800, Number(el.value) || state.viewport.width));
        else state.viewport.height = Math.max(480, Math.min(1200, Number(el.value) || state.viewport.height));
        E.android.touch(state); log(`Android: размер макета ${state.viewport.width}×${state.viewport.height}`); render(); return;
      }
      if (kind === 'font-scale') {
        state.viewport.fontScale = Number(el.value) || 1; E.android.touch(state);
        log(`Android: масштаб шрифта = ${state.viewport.fontScale}`); render(); return;
      }
    } else {
      if (kind === 'win-service') {
        bump('windows'); state.ui.profileMenuOpen = false;
        E.windows.setServiceScenario(state, el.value, state.sessionState, state.sessionBusy);
        log(`Windows: тестовое состояние службы = ${el.value}`); render(); return;
      }
      if (kind === 'win-session') {
        bump('windows');
        E.windows.setServiceScenario(state, state.serviceStatus, el.value || null, state.sessionBusy);
        log(`Windows: тестовое состояние сессии = ${el.value || 'null'}`); render(); return;
      }
      if (kind === 'win-busy') {
        bump('windows');
        const existingSeconds = state.sessionBusy ? state.sessionBusy.retryAfterSeconds : 30;
        const busy = el.value === 'none' ? null : { reason: el.value, retryAfterSeconds: existingSeconds };
        E.windows.setServiceScenario(state, state.serviceStatus, state.sessionState, busy);
        log(`Windows: тестовая занятость сервера = ${el.value}`); render(); return;
      }
      if (kind === 'win-retry') {
        const value = Math.max(0, Math.min(600, Number(el.value) || 0));
        if (state.sessionBusy) { state.sessionBusy.retryAfterSeconds = value; E.windows.touch ? E.windows.touch(state) : state.revision++; }
        render(); return;
      }
      if (kind === 'win-compat') {
        state.compatibilityAction = el.value === 'none' ? null : el.value; state.revision += 1;
        log(`Windows: тестовый вариант входа = ${el.value}`); render(); return;
      }
      if (kind === 'win-opened-profile') {
        E.windows.setOpenedProfile(state, el.value || null);
        log(`Windows: тестовый OpenInTunnel → ${el.value || 'не открыто'}`);
        render(); return;
      }
      if (kind === 'viewport-width' || kind === 'viewport-height') {
        if (kind === 'viewport-width') state.viewport.width = Math.max(855, Math.min(1600, Number(el.value) || state.viewport.width));
        else state.viewport.height = Math.max(530, Math.min(1000, Number(el.value) || state.viewport.height));
        state.revision += 1; log(`Windows: размер окна ${state.viewport.width}×${state.viewport.height}`); render(); return;
      }
    }
    if (kind === 'outcome-apply') { state.nextApplyOutcome = el.value; log(`Стенд: исход применения = ${el.value}`); render(); return; }
    if (kind === 'outcome-mode') { state.nextModeOutcome = el.value; log(`Стенд: исход смены режима = ${el.value}`); render(); return; }
    if (kind === 'outcome-start') { state.nextStartOutcome = el.value; log(`Стенд: исход подключения = ${el.value}`); render(); return; }
  }

  function onKeyDown(event) {
    if (event.key !== 'Escape') return;
    let changed = false;
    const a = store.stateByPlatform.android, w = store.stateByPlatform.windows;
    if (a.ui.profileDialog) { E.android.confirmProfileDialog(a, false); changed = true; }
    if (a.ui.boundary) { a.ui.boundary = null; changed = true; }
    if (a.ui.profileMenuOpen) { a.ui.profileMenuOpen = false; changed = true; }
    if (w.ui.boundary) { w.ui.boundary = null; changed = true; }
    if (w.ui.profileMenuOpen) { w.ui.profileMenuOpen = false; changed = true; }
    if (changed) render();
  }

  document.addEventListener('click', onClick);
  document.addEventListener('change', onChange);
  document.addEventListener('keydown', onKeyDown);
  document.addEventListener('toggle', function (event) {
    const details = event.target;
    if (details && details.closest && details.closest('#harness-panel') && details.tagName === 'DETAILS') {
      outcomesOpen = !!details.open;
    }
  }, true);

  const api = {
    getStore: function () { return store; },
    getState: function (platform) { return store.stateByPlatform[platform || store.activePlatform]; },
    derived: function (platform) { return derived(store.stateByPlatform[platform || store.activePlatform]); },
    loadScenario: function (id) { loadScenario(id); return store.activePlatform; },
    setPlatform: function (platform) {
      if (platform === 'android' || platform === 'windows') { store.activePlatform = platform; resetScrollPending = true; render(); }
    },
    reset: function () { resetAll(); },
    addRule: function () { const s = activeState(); (s.platform === 'android' ? E.android.addDraftRule(s) : E.windows.addDraftRule(s)); render(); },
    clearRules: function () { const s = activeState(); if (s.platform === 'android') E.android.clearDraftRules(s); else E.windows.clearDraftRules(s); render(); },
    revertRules: function () { const s = activeState(); if (s.platform === 'android') E.android.revertDraft(s); else E.windows.revertDraft(s); render(); },
    setAndroidPhase: function (phase) {
      const s = store.stateByPlatform.android; bump('android'); E.android.setPhase(s, phase);
      if (store.activePlatform === 'android') render(); else persistIfStable();
    },
    setTheme: function (preference, systemDark) {
      const s = store.stateByPlatform.android; E.android.setTheme(s, preference, systemDark);
      if (store.activePlatform === 'android') render(); else persistIfStable();
    },
    setOpenedProfile: function (platform, value) {
      const p = platform || store.activePlatform;
      const s = store.stateByPlatform[p];
      if (p === 'android') E.android.setOpenedProfile(s, value); else E.windows.setOpenedProfile(s, value);
      if (store.activePlatform === p) render(); else persistIfStable();
    },
    setLegacyChoices: function (ids) {
      const s = store.stateByPlatform.android;
      s.legacyChoices = E.uniqueClean(ids || []);
      s.legacyPending = [];
      s.legacyConfirmed = [];
      E.android.touch(s);
      if (store.activePlatform === 'android') render(); else persistIfStable();
    },
    setViewport: function (platform, patch) {
      const s = store.stateByPlatform[platform || store.activePlatform];
      Object.assign(s.viewport, patch || {});
      s.viewport.width = Math.max(platform === 'windows' || s.platform === 'windows' ? 855 : 240, Math.min(s.platform === 'windows' ? 1600 : 800, s.viewport.width));
      s.viewport.height = Math.max(s.platform === 'windows' ? 530 : 480, Math.min(s.platform === 'windows' ? 1000 : 1200, s.viewport.height));
      s.revision += 1;
      if (store.activePlatform === s.platform) render(); else persistIfStable();
    },
    setWindowsScenario: function (opts) {
      const s = store.stateByPlatform.windows; bump('windows');
      const keep = opts && Object.prototype.hasOwnProperty.call(opts, 'sessionState') ? opts.sessionState : s.sessionState;
      const busy = opts && Object.prototype.hasOwnProperty.call(opts, 'sessionBusy') ? opts.sessionBusy : s.sessionBusy;
      E.windows.setServiceScenario(s, opts.serviceStatus || s.serviceStatus, keep, busy);
      if (opts.compatibilityAction !== undefined) s.compatibilityAction = opts.compatibilityAction;
      if (store.activePlatform === 'windows') render(); else persistIfStable();
    },
    setOutcome: function (kind, value) {
      const s = activeState();
      if (kind === 'apply') s.nextApplyOutcome = value;
      else if (kind === 'mode') s.nextModeOutcome = value;
      else if (kind === 'start') s.nextStartOutcome = value;
      else if (kind === 'compat') s.nextCompatOutcome = value;
      render();
    },
    setTimingScale: function (value) { timingScale = Math.max(0.01, Number(value) || 1); },
    render: render
  };
  M.api = api;

  log('Открыт прототип КТ-1. Исходники: 7695780; данные синтетические.');
  render();
})();
