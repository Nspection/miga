/*
 * MIGA UI prototype — state and behaviour model (checkpoint 1).
 *
 * The model mirrors the ordinary Tunnel-screen paths of the two reference
 * implementations at 76957807699ee8a92fab1b5c32180d6c07246bd1:
 *   Android: MigaApp.kt / HomeRouting.kt / RoutingLists.kt / MainActivity.kt
 *   Windows: MainWindow.xaml(.cs) / MainViewModel.Home.cs / MainViewModel.Drafts.cs
 *
 * It is deliberately a simulation. No VPN, service, socket, pipe, file-system
 * settings or production data are touched. All service replies are synthetic.
 */
(function (root, factory) {
  const api = factory();
  if (typeof module === 'object' && module.exports) module.exports = api;
  root.MigaDesign = root.MigaDesign || {};
  root.MigaDesign.engine = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const ANDROID_PHASES = [
    'IDLE', 'STOPPED', 'PREPARING', 'STARTING', 'RUNNING', 'PARTIAL',
    'NO_RESPONSE', 'REPLIED', 'LEGACY_REPLY', 'NETWORK_LOST', 'WAITING',
    'RETRYING', 'BUSY', 'STOPPING', 'UNAVAILABLE', 'REVOKED'
  ];
  const ANDROID_ACTIVE = new Set([
    'RUNNING', 'PARTIAL', 'NO_RESPONSE', 'REPLIED', 'LEGACY_REPLY',
    'NETWORK_LOST', 'WAITING', 'RETRYING', 'BUSY'
  ]);
  const ANDROID_LOCKED = new Set([
    ...ANDROID_ACTIVE, 'PREPARING', 'STARTING', 'STOPPING'
  ]);
  const ANDROID_PHASE_LABELS = {
    IDLE: 'VPN выключен',
    STOPPED: 'VPN выключен',
    PREPARING: 'Подготовка подключения',
    STARTING: 'Запуск подключения',
    RUNNING: 'Локальный VPN запущен',
    PARTIAL: 'Частичный отказ',
    NO_RESPONSE: 'Нет ответа на отправленный трафик',
    REPLIED: 'Ответ сервера подтверждён',
    LEGACY_REPLY: 'Есть ответ от старого сервера без подтверждения подлинности',
    NETWORK_LOST: 'Нет сети · ожидание подключения',
    WAITING: 'Нет сети · ожидание подключения',
    RETRYING: 'Восстановление подключения',
    BUSY: 'Сервер занят: достигнут лимит сеансов',
    STOPPING: 'Останавливаем',
    UNAVAILABLE: 'Не удалось запустить туннель',
    REVOKED: 'Разрешение VPN отозвано'
  };
  const EMPTY_SET_CANNOT_APPLY =
    'Изменения сохранены, но пустой набор применить нельзя. Добавьте правило или выключите режим списков';
  const APPLY_FAILED_ANDROID =
    'Не удалось применить настройки VPN: служба не подтвердила изменения';
  const APPLY_FAILED_WINDOWS = 'Служба не подтвердила применение. Черновик сохранён.';
  const MODE_ROLLED_BACK = 'Не удалось сохранить режим: ошибка записи. Прежний режим восстановлен.';
  const MODE_FAILED_WINDOWS = 'Смена режима не подтверждена. Сохранён прежний режим.';
  const MIGRATION_RULES_KEPT =
    'Правила приложений, IP и доменов сохранены. Для подключения к профилю без доступа добавьте действующее приглашение miga2.';
  const ANDROID_NO_USABLE_NOTE = 'Добавьте приглашение MIGA, чтобы подключиться к VPN.';
  const ANDROID_LEGACY_TRY_LABEL = 'Подключиться к серверу прежней версии';

  function clone(value) {
    return value === undefined ? undefined : JSON.parse(JSON.stringify(value));
  }
  function uniqueClean(values) {
    const seen = new Set();
    const out = [];
    for (const raw of values || []) {
      const value = String(raw == null ? '' : raw).trim();
      if (!value || seen.has(value)) continue;
      seen.add(value);
      out.push(value);
    }
    return out;
  }
  function sortedText(values) {
    return uniqueClean(values).sort((a, b) => a.localeCompare(b, 'en', { sensitivity: 'base' }));
  }
  function blankRules() {
    return { assignments: {}, ipv4Rules: [], domainRules: [] };
  }
  function blankLibrary() {
    return { mode: 'ordinary', enabled: false, lists: [] };
  }
  function normalizeLibrary(library) {
    const source = library || {};
    return {
      mode: source.mode === 'lists' ? 'lists' : 'ordinary',
      enabled: source.enabled === true,
      lists: (source.lists || []).map((list) => ({
        id: String(list.id),
        name: String(list.name || ''),
        serverId: list.serverId == null ? null : String(list.serverId),
        enabled: list.enabled !== false,
        entries: {
          apps: uniqueClean(list.entries && list.entries.apps),
          ipv4: uniqueClean(list.entries && list.entries.ipv4),
          ipv6: uniqueClean(list.entries && list.entries.ipv6),
          domains: uniqueClean(list.entries && list.entries.domains)
        }
      }))
    };
  }
  function normalizeAndroidState(spec) {
    const src = spec || {};
    const profiles = clone(src.profiles || []);
    return {
      platform: 'android',
      revision: 0,
      profiles,
      activeProfileId: src.activeProfileId == null ? null : src.activeProfileId,
      openedProfile: src.openedProfile == null ? null : String(src.openedProfile),
      legacyChoices: uniqueClean(src.legacyChoices || []),
      legacyPending: uniqueClean(src.legacyPending || []),
      legacyConfirmed: uniqueClean(src.legacyConfirmed || []),
      saved: {
        full: Object.assign({ enabled: false, profileId: null, strict: false }, clone(src.saved && src.saved.full)),
        rules: Object.assign(blankRules(), clone(src.saved && src.saved.rules)),
        library: normalizeLibrary(src.saved && src.saved.library)
      },
      applied: src.applied ? {
        full: Object.assign({ enabled: false, profileId: null, strict: false }, clone(src.applied.full)),
        rules: Object.assign(blankRules(), clone(src.applied.rules)),
        library: normalizeLibrary(src.applied.library),
        profiles: clone(src.applied.profiles || profiles)
      } : null,
      phase: ANDROID_PHASES.includes(src.phase) ? src.phase : 'IDLE',
      themePreference: ['system', 'light', 'dark'].includes(src.themePreference) ? src.themePreference : 'system',
      systemDark: !!src.systemDark,
      directAvailable: src.directAvailable !== false,
      applying: false,
      modeChangeInProgress: false,
      operation: null,
      applyError: '',
      nextApplyOutcome: src.nextApplyOutcome === 'error' ? 'error' : 'success',
      nextModeOutcome: src.nextModeOutcome === 'error' ? 'error' : 'success',
      nextStartOutcome: src.nextStartOutcome === 'unavailable' ? 'unavailable' : 'success',
      viewport: Object.assign({ width: 412, height: 915, fontScale: 1 }, clone(src.viewport)),
      ui: { profileDialog: null, boundary: null, snackbar: null }
    };
  }
  function normalizeWinRules(rulesByProfile) {
    const out = {};
    for (const [id, rules] of Object.entries(rulesByProfile || {})) {
      out[id] = {
        processes: uniqueClean(rules && rules.processes),
        domains: uniqueClean(rules && rules.domains),
        ips: uniqueClean(rules && rules.ips)
      };
    }
    return out;
  }
  function normalizeWinConfig(config) {
    const src = config || {};
    return {
      mode: src.mode === 'full' ? 'full' : 'split',
      fullProfileId: src.fullProfileId == null ? '' : String(src.fullProfileId),
      primaryProfileId: src.primaryProfileId == null ? '' : String(src.primaryProfileId),
      rulesByProfile: normalizeWinRules(src.rulesByProfile),
      library: normalizeLibrary(src.library)
    };
  }
  function normalizeWindowsState(spec) {
    const src = spec || {};
    const effective = normalizeWinConfig(src.effective);
    return {
      platform: 'windows',
      revision: 0,
      profiles: clone(src.profiles || []),
      effective,
      desired: normalizeWinConfig(src.desired || effective),
      applied: src.applied === null ? null : normalizeWinConfig(src.applied || effective),
      serviceStatus: src.serviceStatus || 'stopped',
      sessionState: src.sessionState === undefined ? null : src.sessionState,
      sessionBusy: src.sessionBusy || null,
      compatibilityAction: src.compatibilityAction || null,
      exchangeNeedsReload: !!src.exchangeNeedsReload,
      selectionPending: false,
      busy: null,
      modeApply: null,
      applyError: '',
      notifications: [],
      nextApplyOutcome: src.nextApplyOutcome === 'error' ? 'error' : 'success',
      nextModeOutcome: src.nextModeOutcome === 'error' ? 'error' : 'success',
      nextStartOutcome: src.nextStartOutcome === 'unavailable' ? 'unavailable' : 'success',
      nextCompatOutcome: src.nextCompatOutcome === 'error' ? 'error' : 'success',
      openedProfileKey: src.openedProfileKey == null ? null : String(src.openedProfileKey),
      viewport: Object.assign({ width: 1000, height: 570 }, clone(src.viewport)),
      ui: { profileMenuOpen: false, boundary: null }
    };
  }

  /* ───────────────────────── Android ───────────────────────── */

  function androidUsableProfiles(state) {
    return state.profiles.filter((profile) => !profile.requiresInvitation);
  }
  function androidPrimary(state, settings) {
    const usable = androidUsableProfiles(state);
    const source = settings || state.saved;
    return usable.find((profile) => profile.id === (source.full && source.full.profileId)) ||
      usable.find((profile) => profile.id === state.activeProfileId) ||
      usable[0] || null;
  }
  function androidTheme(state) {
    return state.themePreference === 'dark' ||
      (state.themePreference === 'system' && state.systemDark) ? 'dark' : 'light';
  }
  function androidTunnelOn(state) {
    return ANDROID_ACTIVE.has(state.phase);
  }
  function androidEditsLocked(state) {
    return ANDROID_LOCKED.has(state.phase);
  }
  function androidPhaseLabel(phase) {
    return ANDROID_PHASE_LABELS[phase] || phase;
  }
  function sameOrdinaryRules(a, b) {
    const left = a || blankRules();
    const right = b || blankRules();
    const assignments = (value) => Object.entries(value.assignments || {})
      .map(([pkg, profile]) => [pkg, profile])
      .sort((x, y) => x[0].localeCompare(y[0]));
    const domains = (value) => (value.domainRules || [])
      .map((rule) => [rule.pattern, rule.profileId]).sort((x, y) => (x[0] + '\u0000' + x[1]).localeCompare(y[0] + '\u0000' + y[1]));
    const ips = (value) => (value.ipv4Rules || [])
      .map((rule) => [String(rule.expression).trim(), rule.profileId]).sort((x, y) => (x[0] + '\u0000' + x[1]).localeCompare(y[0] + '\u0000' + y[1]));
    return JSON.stringify(assignments(left)) === JSON.stringify(assignments(right)) &&
      JSON.stringify(domains(left)) === JSON.stringify(domains(right)) &&
      JSON.stringify(ips(left)) === JSON.stringify(ips(right));
  }
  function androidContributions(library, profiles) {
    const usable = new Set((profiles || []).filter((p) => !p.requiresInvitation).map((p) => p.id));
    const out = {};
    for (const list of ((library && library.lists) || [])) {
      if (!list.enabled || !list.serverId || !usable.has(list.serverId)) continue;
      out[list.id] = {
        serverId: list.serverId,
        apps: sortedText(list.entries.apps),
        ipv4: sortedText(list.entries.ipv4),
        domains: sortedText(list.entries.domains)
      };
    }
    return out;
  }
  function sameLibraryRouting(left, right, profiles) {
    return JSON.stringify(androidContributions(left, profiles)) === JSON.stringify(androidContributions(right, profiles));
  }
  function androidRoutesPending(state) {
    const applied = state.applied;
    if (!applied) return false;
    const appliedMode = (applied.library && applied.library.mode) || 'ordinary';
    const currentMode = (state.saved.library && state.saved.library.mode) || 'ordinary';
    if (appliedMode !== currentMode) return true;
    if (currentMode === 'lists') return !sameLibraryRouting(state.saved.library, applied.library, state.profiles);
    return !sameOrdinaryRules(state.saved.rules, applied.rules);
  }
  function androidCanApplySet(state, fullOverride) {
    const full = fullOverride === undefined ? !!state.saved.full.enabled : !!fullOverride;
    if (full) return true;
    if ((state.saved.library && state.saved.library.mode) === 'lists') {
      const usable = new Set(androidUsableProfiles(state).map((p) => p.id));
      const active = (state.saved.library.lists || []).filter((list) =>
        list.enabled && list.serverId != null && usable.has(list.serverId));
      const apps = active.some((list) => (list.entries.apps || []).length > 0);
      const ips = active.some((list) => (list.entries.ipv4 || []).length > 0);
      const domains = active.some((list) => (list.entries.domains || []).length > 0);
      return state.directAvailable && (ips || domains) ? true : apps;
    }
    const rules = state.saved.rules;
    const apps = Object.keys(rules.assignments || {}).length > 0;
    const ips = (rules.ipv4Rules || []).length > 0;
    const domains = (rules.domainRules || []).length > 0;
    return state.directAvailable && (ips || domains) ? true : apps;
  }
  function androidSnapshotFromSaved(state) {
    return {
      full: clone(state.saved.full),
      rules: clone(state.saved.rules),
      library: clone(state.saved.library),
      profiles: clone(state.profiles)
    };
  }
  function androidLegacyProfiles(state) {
    const source = state.applied && Array.isArray(state.applied.profiles)
      ? state.applied.profiles
      : state.profiles;
    return source.filter((profile) => state.legacyChoices.includes(profile.id));
  }
  function androidOpenedProfileInfo(state) {
    if (!state.openedProfile) return null;
    const profile = state.profiles.find((item) => item.id === state.openedProfile);
    if (!profile) return null;
    const primary = androidPrimary(state, state.saved);
    if (primary && primary.id === profile.id) return null;
    return { profile, text: 'Открыто подключение: ' + profile.name };
  }
  function androidStatusText(state) {
    if (state.modeChangeInProgress) return 'Применяем режим VPN…';
    if (state.phase === 'REPLIED') {
      if (state.applied && state.applied.library && state.applied.library.mode === 'lists') {
        return 'Подключено · трафик по спискам';
      }
      if (state.applied && state.applied.full.enabled === false) return 'Подключено · Трафик по правилам';
      if (state.applied) {
        const primary = androidPrimary(state, state.applied);
        if (primary) return 'Подключено · ' + primary.name;
      }
    }
    if (state.phase === 'RUNNING') return 'Ожидаем ответа сервера';
    return androidPhaseLabel(state.phase);
  }
  function androidDerived(state) {
    const on = androidTunnelOn(state);
    const waiting = state.phase === 'PREPARING' || state.phase === 'STARTING';
    const stopping = state.phase === 'STOPPING';
    const locked = androidEditsLocked(state);
    const editable = !state.applying && (!locked || on);
    const usable = androidUsableProfiles(state);
    const primary = androidPrimary(state, state.applied || state.saved);
    const shown = state.applied || state.saved;
    const savedLibraryMode = (state.saved.library && state.saved.library.mode) || 'ordinary';
    const summaryLibrary = state.applied ? state.applied.library : state.saved.library;
    const activeLists = ((summaryLibrary && summaryLibrary.lists) || []).filter((list) =>
      list.enabled && list.serverId != null && usable.some((p) => p.id === list.serverId)).length;
    const totalLists = ((summaryLibrary && summaryLibrary.lists) || []).length;
    const listsMode = savedLibraryMode === 'lists';
    const listsSummary = listsMode && !shown.full.enabled ? `${activeLists} из ${totalLists} действует` : null;
    const pending = androidRoutesPending(state);
    const canApply = androidCanApplySet(state, state.applied ? state.applied.full.enabled : state.saved.full.enabled);
    const showAdd = !on && !waiting && !stopping && usable.length === 0;
    const circleLabel = stopping ? 'Останавливаем' : waiting ? 'Отменить' : on ? 'Выключить' : 'Подключить';
    const circleMode = showAdd ? 'add' : (on ? 'on' : waiting || stopping || state.phase === 'UNAVAILABLE' || state.phase === 'REVOKED' ? 'off' : 'off');
    const circleDisabled = stopping || state.applying;
    const full = shown.full;
    const opened = androidOpenedProfileInfo(state);
    const legacyProfiles = androidLegacyProfiles(state).map((profile) => ({
      id: profile.id,
      name: profile.name,
      message: 'Сервер «' + profile.name + '» пока не подтвердил подключение.',
      label: ANDROID_LEGACY_TRY_LABEL,
      disabled: state.applying
    }));
    const hasUnusableSaved = state.profiles.some((profile) => profile.requiresInvitation);
    return {
      on, waiting, stopping, locked, editable, usable, primary, shown, listsMode, listsSummary,
      showAdd, circleLabel, circleMode, circleDisabled,
      openedProfileInfo: opened,
      openedText: opened ? opened.text : '',
      legacyProfiles,
      migrationRulesKept: hasUnusableSaved ? MIGRATION_RULES_KEPT : '',
      noUsableNote: usable.length === 0 ? ANDROID_NO_USABLE_NOTE : '',
      pending, canApply, applyVisible: on && pending,
      applyDisabled: state.applying || !canApply,
      emptyApply: on && pending && !canApply,
      showLink: !full.enabled && !listsMode,
      statusText: androidStatusText(state),
      theme: androidTheme(state),
      fullScope: full.enabled && !state.modeChangeInProgress
        ? (full.strict
          ? 'Публичный IPv4 TCP/UDP и системный DNS идут через сервер. IPv6 и локальная сеть заблокированы. При обрыве туннельный трафик блокируется.'
          : 'Публичный IPv4 TCP/UDP и системный DNS идут через сервер. IPv6 и локальная сеть идут напрямую. Запрос приложения к локальному DNS также может идти напрямую. При обрыве туннельный трафик блокируется.')
        : ''
    };
  }
  function touch(state) {
    state.revision = (state.revision || 0) + 1;
    return state;
  }
  function androidSetTheme(state, preference, systemDark) {
    if (['system', 'light', 'dark'].includes(preference)) state.themePreference = preference;
    if (systemDark !== undefined) state.systemDark = !!systemDark;
    return touch(state);
  }
  function androidBeginModeChange(state, full, profileId) {
    if (state.applying) return false;
    state.applying = true;
    state.modeChangeInProgress = true;
    state.operation = { kind: 'mode', full: { enabled: !!full.enabled, profileId: profileId || null, strict: !!full.strict } };
    state.applyError = '';
    state.ui.profileDialog = null;
    touch(state);
    return true;
  }
  function androidRequestToggle(state) {
    if (state.applying || androidEditsLocked(state) && !androidTunnelOn(state)) return false;
    if (androidUsableProfiles(state).length === 0) return false;
    const primary = androidPrimary(state, state.applied || state.saved);
    const base = state.applied || state.saved;
    const next = { enabled: !base.full.enabled, profileId: primary ? primary.id : base.full.profileId, strict: base.full.strict };
    if (androidTunnelOn(state)) return androidBeginModeChange(state, next, next.profileId);
    state.saved.full = next;
    state.applyError = '';
    touch(state);
    return true;
  }
  function androidRequestProfile(state, profileId) {
    if (state.applying || (androidEditsLocked(state) && !androidTunnelOn(state))) return 'noop';
    const profile = state.profiles.find((item) => item.id === profileId && !item.requiresInvitation);
    if (!profile) return 'noop';
    const current = androidPrimary(state, state.applied || state.saved);
    if (current && current.id === profileId) return 'noop';
    if (androidTunnelOn(state)) {
      state.ui.profileDialog = profileId;
      return touch(state), 'dialog';
    }
    state.saved.full.profileId = profileId;
    state.applyError = '';
    return touch(state), 'changed';
  }
  function androidConfirmProfileDialog(state, confirm) {
    const profileId = state.ui.profileDialog;
    state.ui.profileDialog = null;
    if (!confirm || !profileId || state.applying) return touch(state), false;
    const base = state.applied || state.saved;
    return androidBeginModeChange(state, { enabled: base.full.enabled, profileId }, profileId);
  }
  function androidBeginApplyDraft(state) {
    if (state.applying || !androidTunnelOn(state) || !androidRoutesPending(state)) return false;
    if (!androidCanApplySet(state, state.applied ? state.applied.full.enabled : state.saved.full.enabled)) return false;
    state.applying = true;
    state.modeChangeInProgress = false;
    state.operation = { kind: 'apply' };
    state.applyError = '';
    touch(state);
    return true;
  }
  function androidCompleteOperation(state, result) {
    const op = state.operation;
    if (!op) return state;
    const ok = !!(result && result.ok);
    state.operation = null;
    state.applying = false;
    state.modeChangeInProgress = false;
    if (op.kind === 'mode') {
      if (ok) {
        state.applied.full = clone(op.full);
        state.saved.full = clone(op.full);
        state.applyError = '';
      } else {
        state.applyError = (result && result.error) || MODE_ROLLED_BACK;
      }
    } else if (op.kind === 'apply') {
      if (ok && state.applied) {
        state.applied.rules = clone(state.saved.rules);
        state.applied.library = clone(state.saved.library);
        state.applyError = '';
      } else {
        state.applyError = (result && result.error) || APPLY_FAILED_ANDROID;
      }
    }
    return touch(state);
  }
  function androidRequestStart(state) {
    if (state.applying) return { type: 'noop' };
    if (state.phase === 'PREPARING' || state.phase === 'STARTING') {
      state.phase = 'STOPPED';
      state.applied = null;
      touch(state);
      return { type: 'stopped' };
    }
    if (androidTunnelOn(state)) return androidRequestStop(state);
    if (state.phase === 'STOPPING') return { type: 'noop' };
    const usable = androidUsableProfiles(state);
    if (usable.length === 0) return { type: 'navigate-add' };
    if (state.saved.full.enabled) {
      const primary = androidPrimary(state, state.saved);
      if (!primary) return { type: 'snackbar', message: 'Выберите сервер для полного режима' };
      if (primary.requiresInvitation) return { type: 'navigate-servers', message: 'Требуется приглашение miga2' };
    } else if ((state.saved.library && state.saved.library.mode) === 'lists') {
      if (!androidCanApplySet(state, false)) {
        return { type: 'navigate-routes', message: state.directAvailable
          ? 'Назначьте приложение или добавьте правило IP или домена'
          : 'Назначьте хотя бы одно приложение' };
      }
    } else if (Object.keys(state.saved.rules.assignments).length === 0 &&
      (!state.directAvailable || state.saved.rules.ipv4Rules.length === 0 && state.saved.rules.domainRules.length === 0)) {
      return { type: 'navigate-routes', message: state.directAvailable
        ? 'Назначьте приложение или добавьте правило IP или домена'
        : 'Назначьте хотя бы одно приложение' };
    }
    const usedProfiles = androidUsableProfiles(state);
    const rules = state.saved.rules;
    const usesUnusable = state.profiles.some((profile) => profile.requiresInvitation &&
      (Object.values(rules.assignments || {}).includes(profile.id) ||
        rules.ipv4Rules.some((rule) => rule.profileId === profile.id) ||
        rules.domainRules.some((rule) => rule.profileId === profile.id)));
    if (usesUnusable || usedProfiles.length === 0) {
      return { type: 'navigate-servers', message: 'Требуется приглашение miga2' };
    }
    state.phase = 'PREPARING';
    state.applyError = '';
    state.applying = false;
    state.operation = null;
    state.legacyChoices = [];
    state.legacyPending = [];
    state.legacyConfirmed = [];
    return touch(state), { type: 'start' };
  }
  function androidRequestStop(state) {
    if (state.applying) return { type: 'noop' };
    if (state.phase === 'PREPARING' || state.phase === 'STARTING') {
      state.phase = 'STOPPED';
      state.applied = null;
      state.legacyChoices = [];
      state.legacyPending = [];
      state.legacyConfirmed = [];
      return touch(state), { type: 'stopped' };
    }
    if (androidTunnelOn(state)) {
      state.phase = 'STOPPING';
      return touch(state), { type: 'stopping' };
    }
    return { type: 'noop' };
  }
  function androidAdvanceConnect(state, stage) {
    if (stage === 'starting' && state.phase === 'PREPARING') {
      state.phase = 'STARTING';
      return touch(state), 'STARTING';
    }
    if (stage === 'finish') {
      if (state.phase !== 'STARTING' && state.phase !== 'PREPARING') return state.phase;
      if (state.nextStartOutcome === 'unavailable') {
        state.phase = 'UNAVAILABLE';
        state.applied = null;
        state.legacyChoices = [];
        state.legacyPending = [];
        state.legacyConfirmed = [];
        return touch(state), 'UNAVAILABLE';
      }
      state.phase = 'RUNNING';
      state.applied = androidSnapshotFromSaved(state);
      return touch(state), 'RUNNING';
    }
    if (stage === 'replied' && state.phase === 'RUNNING') {
      state.phase = 'REPLIED';
      return touch(state), 'REPLIED';
    }
    return state.phase;
  }
  function androidCompleteStop(state) {
    if (state.phase !== 'STOPPING') return state;
    state.phase = 'STOPPED';
    state.applied = null;
    state.legacyChoices = [];
    state.legacyPending = [];
    state.legacyConfirmed = [];
    return touch(state);
  }
  function androidSetPhase(state, phase) {
    if (!ANDROID_PHASES.includes(phase)) return state;
    state.phase = phase;
    state.applying = false;
    state.modeChangeInProgress = false;
    state.operation = null;
    state.ui.profileDialog = null;
    state.legacyChoices = [];
    state.legacyPending = [];
    state.legacyConfirmed = [];
    if (ANDROID_ACTIVE.has(phase)) {
      if (!state.applied) state.applied = androidSnapshotFromSaved(state);
    } else if (phase !== 'STOPPING') {
      state.applied = null;
    } else if (!state.applied) {
      state.applied = androidSnapshotFromSaved(state);
    }
    return touch(state);
  }
  function androidAddDraftRule(state) {
    const primary = androidPrimary(state, state.applied || state.saved) ||
      state.profiles.find((profile) => !profile.requiresInvitation);
    if (!primary) return false;
    let n = 1;
    const libraryMode = state.saved.library.mode === 'lists';
    if (libraryMode) {
      const all = state.saved.library.lists;
      while (all.some((list) => list.entries.domains.includes(`draft-${n}.example.test`))) n += 1;
      const pattern = `draft-${n}.example.test`;
      let list = all.find((item) => item.enabled && item.serverId === primary.id && !item.requiresInvitation) ||
        all.find((item) => item.enabled);
      if (!list) {
        list = { id: `draft-list-${n}`, name: `Черновик ${n}`, serverId: primary.id, enabled: true,
          entries: { apps: [], ipv4: [], ipv6: [], domains: [] } };
        all.push(list);
      }
      list.entries.domains.push(pattern);
    } else {
      const existing = state.saved.rules.domainRules;
      while (existing.some((rule) => rule.pattern === `draft-${n}.example.test`)) n += 1;
      existing.push({ id: `draft-domain-${n}`, profileId: primary.id, pattern: `draft-${n}.example.test` });
    }
    return touch(state), true;
  }
  function androidClearDraftRules(state) {
    if (state.saved.library.mode === 'lists') {
      state.saved.library.lists = [];
    } else {
      state.saved.rules = blankRules();
    }
    return touch(state);
  }
  function androidRevertDraft(state) {
    if (!state.applied) return state;
    state.saved.rules = clone(state.applied.rules);
    state.saved.library = clone(state.applied.library);
    return touch(state);
  }
  function androidSetOpenedProfile(state, profileId) {
    state.openedProfile = profileId == null || profileId === '' ? null : String(profileId);
    return touch(state), true;
  }
  function androidSetLegacyChoice(state, profileId, checked) {
    if (!profileId) return false;
    const id = String(profileId);
    if (checked) {
      if (!state.legacyChoices.includes(id)) state.legacyChoices.push(id);
      state.legacyPending = state.legacyPending.filter((item) => item !== id);
      state.legacyConfirmed = state.legacyConfirmed.filter((item) => item !== id);
    } else {
      state.legacyChoices = state.legacyChoices.filter((item) => item !== id);
      state.legacyPending = state.legacyPending.filter((item) => item !== id);
      state.legacyConfirmed = state.legacyConfirmed.filter((item) => item !== id);
    }
    touch(state);
    return true;
  }
  function androidTryLegacy(state, profileId) {
    if (state.applying || !androidTunnelOn(state)) return false;
    const id = String(profileId || '');
    if (!state.legacyChoices.includes(id) || state.legacyPending.includes(id)) return false;
    if (!androidLegacyProfiles(state).some((profile) => profile.id === id)) return false;
    state.legacyChoices = state.legacyChoices.filter((item) => item !== id);
    if (!state.legacyPending.includes(id)) state.legacyPending.push(id);
    // Controller.failed() schedules a retry; the offered choice disappears immediately.
    state.phase = 'RETRYING';
    state.applyError = '';
    touch(state);
    return true;
  }
  function androidCompleteLegacyRetry(state, profileId, ok) {
    const id = String(profileId || '');
    if (!state.legacyPending.includes(id)) return null;
    state.legacyPending = state.legacyPending.filter((item) => item !== id);
    if (ok !== false && !state.legacyConfirmed.includes(id)) state.legacyConfirmed.push(id);
    const source = state.applied && Array.isArray(state.applied.profiles) ? state.applied.profiles : state.profiles;
    const sessionIds = new Set(source.filter((profile) => !profile.requiresInvitation).map((profile) => profile.id));
    const total = sessionIds.size || 1;
    const confirmed = state.legacyConfirmed.filter((item) => sessionIds.has(item)).length;
    const pending = state.legacyPending.filter((item) => sessionIds.has(item)).length;
    const choices = state.legacyChoices.filter((item) => sessionIds.has(item)).length;
    const authenticated = Math.max(0, total - confirmed - pending - choices);
    let phase;
    if (authenticated + confirmed >= total && confirmed > 0) phase = 'LEGACY_REPLY';
    else if (authenticated + confirmed > 0) phase = 'PARTIAL';
    else if (pending > 0) phase = 'RETRYING';
    else if (choices > 0) phase = 'NO_RESPONSE';
    else if (confirmed > 0) phase = 'LEGACY_REPLY';
    else phase = state.phase;
    if (ok !== false) state.phase = phase;
    else if (state.phase === 'RETRYING' && pending === 0) state.phase = choices > 0 ? 'NO_RESPONSE' : 'UNAVAILABLE';
    touch(state);
    return state.phase;
  }
  function androidDraftSummary(state) {
    const rules = state.saved.rules;
    if (state.saved.library.mode === 'lists') {
      const active = state.saved.library.lists.filter((list) => list.enabled && list.serverId != null &&
        androidUsableProfiles(state).some((p) => p.id === list.serverId));
      return {
        mode: 'lists',
        apps: active.reduce((sum, list) => sum + list.entries.apps.length, 0),
        domains: active.reduce((sum, list) => sum + list.entries.domains.length, 0),
        ips: active.reduce((sum, list) => sum + list.entries.ipv4.length, 0),
        lists: active.length
      };
    }
    return {
      mode: 'ordinary',
      apps: Object.keys(rules.assignments || {}).length,
      domains: (rules.domainRules || []).length,
      ips: (rules.ipv4Rules || []).length,
      lists: 0
    };
  }

  /* ───────────────────────── Windows ───────────────────────── */

  const WIN_SERVICE_LABELS = {
    running: 'Работает',
    stopped: 'Остановлена',
    startPending: 'Запускается…',
    stopPending: 'Останавливается…',
    paused: 'Приостановлена',
    pausePending: 'Приостановка…',
    continuePending: 'Возобновляется…',
    notFound: 'Не найдена',
    error: 'Ошибка',
    unknown: 'Неизвестно'
  };
  const WIN_SESSION_LABELS = {
    ready: 'Сессия подтверждена сервером',
    connecting: 'Ожидаем ответа сервера',
    recovering: 'Восстанавливаем сессию',
    unavailable: 'Сервер не подтвердил сессию',
    partial: 'Часть маршрутов недоступна',
    error: 'Не удалось проверить сессию'
  };
  function winUsableProfiles(state) {
    return state.profiles.filter((profile) => profile.enabled !== false && !profile.requiresInvitation);
  }
  function winDisplayName(profile) {
    return profile ? profile.name : '';
  }
  function winPrimary(state, config) {
    const usable = winUsableProfiles(state);
    const source = config || state.effective;
    const wanted = source.mode === 'full' ? source.fullProfileId : source.primaryProfileId;
    return usable.find((profile) => profile.id === wanted) || usable[0] || null;
  }
  function winRuleProfileKey(profile) {
    if (!profile) return null;
    if (profile.sharedId) return 'shared:' + profile.sharedId;
    if (profile.id) return 'vpn:' + profile.id;
    return `placeholder:${profile.address || profile.serverIp || ''}:${profile.startPort || ''}:${profile.endPort || ''}:${profile.name || ''}`;
  }
  function winSavedClientProfiles(state) {
    return state.profiles.filter((profile) => profile.requiresInvitation || (profile.id && String(profile.id).trim() !== ''));
  }
  function winOpenedProfileInfo(state) {
    if (!state.openedProfileKey) return null;
    const profile = winSavedClientProfiles(state)
      .find((item) => winRuleProfileKey(item) === state.openedProfileKey);
    if (!profile) return null;
    const primary = winPrimary(state, state.effective);
    if (primary && profile === primary) return null;
    return { profile, text: 'Открыто подключение: ' + profile.name };
  }
  function winSetOpenedProfile(state, profileKey) {
    state.openedProfileKey = profileKey == null || profileKey === '' ? null : String(profileKey);
    return touch(state), true;
  }
  function winRulesEqual(left, right) {
    const canon = (rulesByProfile) => {
      const out = {};
      for (const id of Object.keys(rulesByProfile || {}).sort()) {
        const entry = rulesByProfile[id] || {};
        out[id] = {
          processes: uniqueClean(entry.processes).map((v) => v.toLowerCase()).sort(),
          domains: uniqueClean(entry.domains).map((v) => v.toLowerCase()).sort(),
          ips: uniqueClean(entry.ips).map((v) => v.toLowerCase()).sort()
        };
      }
      return JSON.stringify(out);
    };
    return canon(left) === canon(right);
  }
  function winLibraryEqual(left, right) {
    const canon = (library) => {
      const lib = normalizeLibrary(library);
      return JSON.stringify({
        mode: lib.mode,
        enabled: lib.enabled,
        lists: lib.lists.map((list) => ({
          id: list.id, name: list.name, serverId: list.serverId, enabled: list.enabled,
          entries: {
            apps: list.entries.apps.slice().sort(),
            ipv4: list.entries.ipv4.slice().sort(),
            domains: list.entries.domains.slice().sort(),
            ipv6: list.entries.ipv6.slice().sort()
          }
        })).sort((a, b) => a.id.localeCompare(b.id))
      });
    };
    return canon(left) === canon(right);
  }
  function winHasPreparedChanges(state) {
    return !winRulesEqual(state.desired.rulesByProfile, state.effective.rulesByProfile) ||
      !winLibraryEqual(state.desired.library, state.effective.library);
  }
  function winHasDraftLibrary(state) {
    return !winLibraryEqual(state.desired.library, state.effective.library);
  }
  function winBusyText(state) {
    if (!state.sessionBusy) return null;
    const reason = state.sessionBusy.reason || 'server_busy';
    const seconds = Math.max(0, Number(state.sessionBusy.retryAfterSeconds || 0));
    const suffix = seconds > 0 ? ` Повтор через ${seconds} с.` : ' Повторите подключение позже.';
    return reason === 'invitation_busy'
      ? 'Приглашение уже используется: достигнут лимит одновременных подключений.' + suffix
      : 'Сервер занят: достигнут общий лимит сеансов.' + suffix;
  }
  function winCanInteract(state) {
    return !state.busy;
  }
  function winHomeConfirmed(state) {
    return state.serviceStatus === 'running' && !state.busy && state.sessionState === 'ready' &&
      winUsableProfiles(state).length > 0 && !state.exchangeNeedsReload && !state.sessionBusy;
  }
  function winSessionText(state) {
    if (state.busy === 'mode' && state.serviceStatus === 'running') return 'Применяем режим туннелирования…';
    if (state.busy === 'config') return 'Применяем изменения…';
    if (winUsableProfiles(state).length === 0) return 'Добавьте приглашение для подключения';
    if (state.serviceStatus === 'startPending') return 'Запускается…';
    if (state.serviceStatus === 'stopPending') return 'Останавливается…';
    if (state.serviceStatus === 'stopped') return 'Не подключено';
    if (state.serviceStatus !== 'running') return 'Подключение недоступно';
    if (state.exchangeNeedsReload) return 'Настройки сохранены. Примените их к текущему подключению.';
    if (state.selectionPending) return 'Настройки туннелирования ожидают применения';
    if (!winPrimary(state, state.effective)) return 'Нет включённых профилей';
    const busyText = winBusyText(state);
    if (busyText) return busyText;
    if (state.busy === 'connect') return 'Проверяем состояние сессии…';
    if (state.sessionState && WIN_SESSION_LABELS[state.sessionState]) return WIN_SESSION_LABELS[state.sessionState];
    return 'Проверяем состояние сессии…';
  }
  function winDisplayStatus(state) {
    const primary = winPrimary(state, state.effective);
    if (winHomeConfirmed(state)) {
      return state.effective.mode === 'split'
        ? 'Подключено · Трафик по правилам'
        : 'Подключено · ' + (primary ? primary.name : '');
    }
    if (state.serviceStatus === 'stopped' && !state.busy) return 'Не подключено';
    const text = winSessionText(state);
    if (['Запускается…', 'Ожидаем ответа сервера', 'Проверяем состояние сессии…'].includes(text)) return 'Подключение…';
    return text;
  }
  function winActionText(state) {
    if (state.serviceStatus === 'startPending') return 'Запускается…';
    if (state.serviceStatus === 'stopPending') return 'Останавливается…';
    return state.serviceStatus === 'running' ? 'Отключиться' : 'Подключиться';
  }
  function winListSummary(state) {
    const library = state.effective.library || blankLibrary();
    const rows = library.lists || [];
    const valid = new Set(winUsableProfiles(state).map((profile) => profile.id));
    const active = rows.filter((list) => list.enabled && list.serverId && valid.has(list.serverId)).length;
    return { total: rows.length, active, text: `${rows.length} ${pluralRu(rows.length, 'список', 'списка', 'списков')} · ${active} действует` };
  }
  function pluralRu(n, one, few, many) {
    const mod100 = n % 100, mod10 = n % 10;
    if (mod100 >= 11 && mod100 <= 14) return many;
    if (mod10 === 1) return one;
    if (mod10 >= 2 && mod10 <= 4) return few;
    return many;
  }
  function winDerived(state) {
    const usable = winUsableProfiles(state);
    const primary = winPrimary(state, state.effective);
    const hasProfiles = usable.length > 0;
    const pending = winHasPreparedChanges(state);
    const showApply = state.serviceStatus === 'running' && pending;
    const confirmed = winHomeConfirmed(state);
    const split = state.effective.mode === 'split';
    const library = state.effective.library || blankLibrary();
    const showListsRow = !!library.enabled && split;
    const libraryDirty = winHasDraftLibrary(state);
    const compatibilityText = state.compatibilityAction === 'reset_challenge'
      ? 'Попробовать защищённый вход' : 'Попробовать совместимый вход';
    const opened = winOpenedProfileInfo(state);
    return {
      usable, primary, hasProfiles, hasMultiple: usable.length > 1, pending, showApply,
      confirmed, split, actionText: hasProfiles ? winActionText(state) : 'Добавить сервер',
      statusText: winDisplayStatus(state), canInteract: winCanInteract(state),
      circleDisabled: !winCanInteract(state) || state.serviceStatus === 'startPending' ||
        state.serviceStatus === 'stopPending' || state.busy === 'connect' || state.busy === 'stop',
      circleGreen: confirmed,
      toggleDisabled: !winCanInteract(state) || !hasProfiles,
      profileDisabled: !winCanInteract(state) || usable.length < 2,
      showCompatibility: !!state.compatibilityAction && state.serviceStatus === 'running' &&
        !state.exchangeNeedsReload,
      compatibilityText,
      compatibilityDisabled: !winCanInteract(state),
      showListsRow, listsMode: library.mode === 'lists', listSummary: winListSummary(state),
      libraryDirty, listsPending: showApply || libraryDirty,
      applyVisible: showApply, applyDisabled: !winCanInteract(state),
      applyError: state.applyError,
      profileLabel: primary ? primary.name : 'Нет включённых профилей',
      openedProfileInfo: opened, openedText: opened ? opened.text : ''
    };
  }
  function winNotify(state, kind, title, message) {
    const id = `n-${Date.now()}-${Math.random().toString(36).slice(2, 7)}`;
    state.notifications.push({ id, kind, title, message });
    if (state.notifications.length > 4) state.notifications.splice(0, state.notifications.length - 4);
  }
  function winDismissNotification(state, id) {
    state.notifications = state.notifications.filter((n) => n.id !== id);
    return touch(state);
  }
  function winRequestToggle(state) {
    if (!winCanInteract(state) || winUsableProfiles(state).length === 0) return false;
    if (state.serviceStatus === 'running') {
      state.busy = 'stop';
      state.serviceStatus = 'stopPending';
      touch(state);
      return true;
    }
    if (state.serviceStatus === 'stopped') {
      state.busy = 'connect';
      state.serviceStatus = 'startPending';
      touch(state);
      return true;
    }
    return false;
  }
  function winCompleteStop(state) {
    if (state.busy !== 'stop') return state;
    state.busy = null;
    state.serviceStatus = 'stopped';
    state.sessionState = null;
    state.applied = null;
    return touch(state);
  }
  function winCompleteConnectStart(state, ok, error) {
    if (state.busy !== 'connect' || state.serviceStatus !== 'startPending') return state;
    if (!ok) {
      state.serviceStatus = 'stopped';
      state.busy = null;
      state.sessionState = null;
      winNotify(state, 'error', 'Подключение', error || 'Не удалось запустить службу MIGA.');
      return touch(state);
    }
    state.serviceStatus = 'running';
    state.sessionState = null;
    state.effective = clone(state.desired);
    state.applied = clone(state.desired);
    state.applyError = '';
    return touch(state);
  }
  function winCompleteConnectPoll(state, sessionState) {
    if (state.busy !== 'connect' || state.serviceStatus !== 'running') return state;
    state.sessionState = sessionState || 'ready';
    state.busy = null;
    return touch(state);
  }
  function winRequestApply(state) {
    if (!winCanInteract(state) || state.serviceStatus !== 'running' || !winHasPreparedChanges(state)) return false;
    state.busy = 'config';
    state.applyError = '';
    touch(state);
    return true;
  }
  function winCompleteApply(state, ok, error) {
    if (state.busy !== 'config') return state;
    state.busy = null;
    if (ok) {
      state.effective = clone(state.desired);
      state.applied = clone(state.desired);
      state.applyError = '';
      state.sessionState = 'ready';
    } else {
      state.applyError = error || APPLY_FAILED_WINDOWS;
      winNotify(state, 'warning', 'Предупреждение', state.applyError);
    }
    touch(state);
    return true;
  }
  function winBeginMode(state, newMode, profileId) {
    const primary = state.profiles.find((profile) => profile.id === profileId && profile.enabled !== false && !profile.requiresInvitation) ||
      winPrimary(state, state.effective);
    if (!primary) return false;
    state.busy = 'mode';
    state.modeApply = {
      newMode,
      fullProfileId: newMode === 'full' ? primary.id : '',
      primaryProfileId: primary.id
    };
    touch(state);
    return true;
  }
  function winRequestMode(state, requestedMode) {
    if (!winCanInteract(state) || winUsableProfiles(state).length === 0) return false;
    const newMode = requestedMode || (state.effective.mode === 'split' ? 'full' : 'split');
    if (newMode === state.effective.mode) return false;
    const primary = winPrimary(state, state.effective);
    if (!primary) return false;
    if (state.serviceStatus === 'running') return winBeginMode(state, newMode, primary.id);
    if (state.serviceStatus === 'stopped') {
      state.effective.mode = newMode;
      state.effective.fullProfileId = newMode === 'full' ? primary.id : '';
      state.effective.primaryProfileId = primary.id;
      state.desired.mode = newMode;
      state.desired.fullProfileId = newMode === 'full' ? primary.id : '';
      state.desired.primaryProfileId = primary.id;
      touch(state);
      return true;
    }
    return false;
  }
  function winCompleteMode(state, ok, error) {
    if (state.busy !== 'mode' || !state.modeApply) return state;
    const op = state.modeApply;
    state.modeApply = null;
    state.busy = null;
    if (ok) {
      state.effective.mode = op.newMode;
      state.effective.fullProfileId = op.fullProfileId;
      state.effective.primaryProfileId = op.primaryProfileId;
      state.applied = clone(state.effective);
      state.desired.mode = op.newMode;
      state.desired.fullProfileId = op.fullProfileId;
      state.desired.primaryProfileId = op.primaryProfileId;
    } else {
      winNotify(state, 'warning', 'Настройки туннеля', error || MODE_FAILED_WINDOWS);
    }
    return touch(state);
  }
  function winRequestProfile(state, profileId) {
    if (!winCanInteract(state) || winUsableProfiles(state).length < 2) return false;
    const profile = state.profiles.find((item) => item.id === profileId && item.enabled !== false && !item.requiresInvitation);
    if (!profile) return false;
    const current = winPrimary(state, state.effective);
    if (current && current.id === profileId) return false;
    if (state.serviceStatus === 'running' && state.effective.mode === 'full') {
      return winBeginMode(state, 'full', profileId);
    }
    if (state.serviceStatus !== 'running' && state.serviceStatus !== 'stopped') return false;
    state.effective.primaryProfileId = profileId;
    state.effective.fullProfileId = state.effective.mode === 'full' ? profileId : '';
    state.desired.primaryProfileId = profileId;
    state.desired.fullProfileId = state.desired.mode === 'full' ? profileId : '';
    if (state.applied) {
      state.applied.primaryProfileId = profileId;
      state.applied.fullProfileId = state.applied.mode === 'full' ? profileId : '';
    }
    state.ui.profileMenuOpen = false;
    touch(state);
    return true;
  }
  function winRequestCompatibility(state) {
    if (!winCanInteract(state) || !state.compatibilityAction || state.serviceStatus !== 'running') return false;
    state.busy = 'compat';
    state.compatibilityAction = null;
    touch(state);
    return true;
  }
  function winCompleteCompatibility(state, ok) {
    if (state.busy !== 'compat') return state;
    state.busy = null;
    if (ok) state.sessionState = 'connecting';
    else winNotify(state, 'error', 'Подключение', 'Не удалось передать действие службе MIGA.');
    return touch(state);
  }
  function winCloseBoundary(state) {
    state.ui.boundary = null;
    return touch(state);
  }
  function winAddDraftRule(state) {
    const primary = winPrimary(state, state.effective) || winUsableProfiles(state)[0];
    if (!primary) return false;
    let n = 1;
    if (state.effective.library && state.effective.library.enabled) {
      const lists = state.desired.library.lists;
      while (lists.some((list) => list.entries.domains.includes(`draft-${n}.example.test`))) n += 1;
      let list = lists.find((item) => item.enabled && item.serverId === primary.id) || lists.find((item) => item.enabled);
      if (!list) {
        list = { id: `draft-list-${n}`, name: `Черновик ${n}`, serverId: primary.id, enabled: true,
          entries: { apps: [], ipv4: [], ipv6: [], domains: [] } };
        lists.push(list);
      }
      list.entries.domains.push(`draft-${n}.example.test`);
    } else {
      const rules = state.desired.rulesByProfile[primary.id] ||
        (state.desired.rulesByProfile[primary.id] = { processes: [], domains: [], ips: [] });
      while (rules.domains.includes(`draft-${n}.example.test`)) n += 1;
      rules.domains.push(`draft-${n}.example.test`);
    }
    return touch(state), true;
  }
  function winClearDraftRules(state) {
    if (state.effective.library && state.effective.library.enabled) {
      for (const list of state.desired.library.lists) {
        list.entries = { apps: [], ipv4: [], ipv6: [], domains: [] };
      }
    } else {
      for (const id of Object.keys(state.desired.rulesByProfile)) {
        state.desired.rulesByProfile[id] = { processes: [], domains: [], ips: [] };
      }
    }
    return touch(state);
  }
  function winRevertDraft(state) {
    state.desired.rulesByProfile = clone(state.effective.rulesByProfile);
    state.desired.library = clone(state.effective.library);
    return touch(state);
  }
  function winDraftSummary(state) {
    if (state.effective.library && state.effective.library.enabled) {
      const lists = state.desired.library.lists;
      return {
        mode: 'lists',
        apps: lists.reduce((sum, list) => sum + list.entries.apps.length, 0),
        domains: lists.reduce((sum, list) => sum + list.entries.domains.length, 0),
        ips: lists.reduce((sum, list) => sum + list.entries.ipv4.length, 0),
        lists: lists.length
      };
    }
    let apps = 0, domains = 0, ips = 0;
    for (const rules of Object.values(state.desired.rulesByProfile || {})) {
      apps += rules.processes.length;
      domains += rules.domains.length;
      ips += rules.ips.length;
    }
    return { mode: 'ordinary', apps, domains, ips, lists: 0 };
  }
  function winSetServiceScenario(state, serviceStatus, sessionState, busyInfo) {
    if (WIN_SERVICE_LABELS[serviceStatus]) state.serviceStatus = serviceStatus;
    state.sessionState = sessionState === undefined ? null : sessionState;
    state.sessionBusy = busyInfo || null;
    state.busy = null;
    state.modeApply = null;
    if (state.serviceStatus === 'running' && !state.applied) state.applied = clone(state.effective);
    if (state.serviceStatus !== 'running' && state.serviceStatus !== 'startPending') state.applied = null;
    return touch(state);
  }

  return {
    ANDROID_PHASES, ANDROID_ACTIVE, ANDROID_LOCKED, ANDROID_PHASE_LABELS,
    EMPTY_SET_CANNOT_APPLY, APPLY_FAILED_ANDROID, APPLY_FAILED_WINDOWS,
    MODE_ROLLED_BACK, MODE_FAILED_WINDOWS, WIN_SERVICE_LABELS, WIN_SESSION_LABELS,
    MIGRATION_RULES_KEPT, ANDROID_NO_USABLE_NOTE, ANDROID_LEGACY_TRY_LABEL,
    clone, uniqueClean, normalizeLibrary, normalizeAndroidState, normalizeWindowsState,
    android: {
      usableProfiles: androidUsableProfiles, primary: androidPrimary, theme: androidTheme,
      tunnelOn: androidTunnelOn, editsLocked: androidEditsLocked, phaseLabel: androidPhaseLabel,
      sameOrdinaryRules, routesPending: androidRoutesPending, canApplySet: androidCanApplySet,
      statusText: androidStatusText, derived: androidDerived, touch,
      setTheme: androidSetTheme, requestToggle: androidRequestToggle,
      requestProfile: androidRequestProfile, confirmProfileDialog: androidConfirmProfileDialog,
      beginApplyDraft: androidBeginApplyDraft, completeOperation: androidCompleteOperation,
      requestStart: androidRequestStart, requestStop: androidRequestStop,
      requestToggleOrStop: (state) => androidTunnelOn(state) || state.phase === 'PREPARING' || state.phase === 'STARTING'
        ? androidRequestStop(state) : androidRequestStart(state),
      advanceConnect: androidAdvanceConnect, completeStop: androidCompleteStop,
      setPhase: androidSetPhase, addDraftRule: androidAddDraftRule,
      clearDraftRules: androidClearDraftRules, revertDraft: androidRevertDraft,
      draftSummary: androidDraftSummary, snapshotFromSaved: androidSnapshotFromSaved,
      setOpenedProfile: androidSetOpenedProfile, setLegacyChoice: androidSetLegacyChoice,
      tryLegacy: androidTryLegacy, completeLegacyRetry: androidCompleteLegacyRetry,
      legacyProfiles: androidLegacyProfiles, openedProfileInfo: androidOpenedProfileInfo
    },
    windows: {
      usableProfiles: winUsableProfiles, primary: winPrimary, rulesEqual: winRulesEqual,
      libraryEqual: winLibraryEqual, hasPreparedChanges: winHasPreparedChanges,
      sessionText: winSessionText, displayStatus: winDisplayStatus, actionText: winActionText,
      derived: winDerived, notify: winNotify, dismissNotification: winDismissNotification,
      requestToggle: winRequestToggle, completeStop: winCompleteStop,
      completeConnectStart: winCompleteConnectStart, completeConnectPoll: winCompleteConnectPoll,
      requestApply: winRequestApply, completeApply: winCompleteApply,
      requestMode: winRequestMode, completeMode: winCompleteMode,
      requestProfile: winRequestProfile, requestCompatibility: winRequestCompatibility,
      completeCompatibility: winCompleteCompatibility, addDraftRule: winAddDraftRule,
      clearDraftRules: winClearDraftRules, revertDraft: winRevertDraft,
      draftSummary: winDraftSummary, setServiceScenario: winSetServiceScenario,
      closeBoundary: winCloseBoundary, ruleProfileKey: winRuleProfileKey,
      savedClientProfiles: winSavedClientProfiles, openedProfileInfo: winOpenedProfileInfo,
      setOpenedProfile: winSetOpenedProfile
    }
  };
});
