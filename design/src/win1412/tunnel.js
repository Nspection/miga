/*
 * Windows Tunnel model for MIGA 1.4.12-qa (commit a798eaf…).
 *
 * Source basis (kept under design/reference/1.4.12/):
 *   MIGA Agent/ViewModels/MainViewModel.Home.cs
 *   MIGA Agent/ViewModels/MainViewModel.cs
 *   MIGA Agent/ViewModels/MainViewModel.PendingChanges.cs
 *   MIGA Agent/ViewModels/MainViewModel.RoutingAssignments.cs
 *   MIGA Agent/ViewModels/MainViewModel.RoutingLibrary.cs
 *   MIGA Agent/MainWindow.xaml(.cs)
 *   MIGA Agent/ViewModels/ServerTabViewModel.cs
 *
 * This is a synthetic executable model. It never starts a service, connects
 * anywhere, or reads production configuration. Async transitions are driven by
 * the harness timer; outcomes are explicit synthetic test inputs.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const clone = (value) => JSON.parse(JSON.stringify(value));
  const PROTOCOL_MISMATCH = 'Сервер не поддерживает 3.0. В настройках выберите «Автоматически» и подключитесь снова.';
  const APPLY_FAILED = 'Локальная служба не подтвердила применение. Правки остались в открытом окне.';

  function profileIdFor(id) {
    const fixed = {
      'profile-stockholm': 'a1b2c3d4e5f60718293a4b5c6d7e8f90',
      'profile-helsinki': 'b2c3d4e5f60718293a4b5c6d7e8f90a1',
      'profile-long-1': 'c3d4e5f60718293a4b5c6d7e8f90a1b2',
      'profile-long-2': 'd4e5f60718293a4b5c6d7e8f90a1b2c3',
      'profile-same-1': 'e5f60718293a4b5c6d7e8f90a1b2c3d4',
      'profile-same-2': 'f60718293a4b5c6d7e8f90a1b2c3d4e5',
      'profile-list-1': '0718293a4b5c6d7e8f90a1b2c3d4e5f6',
      'profile-list-2': '18293a4b5c6d7e8f90a1b2c3d4e5f607',
      'tab-disabled': '293a4b5c6d7e8f90a1b2c3d4e5f60718'
    };
    if (fixed[id]) return fixed[id];
    let a = 0x811c9dc5, b = 0x9e3779b9;
    for (let i = 0; i < String(id).length; i++) {
      a = Math.imul(a ^ String(id).charCodeAt(i), 0x01000193) >>> 0;
      b = Math.imul(b + String(id).charCodeAt(i), 0x85ebca6b) >>> 0;
    }
    return (a.toString(16).padStart(8, '0') + b.toString(16).padStart(8, '0')).repeat(2).slice(0, 32);
  }
  function profile(id, name, ip, options) {
    const o = options || {};
    return {
      id,
      profileId: Object.prototype.hasOwnProperty.call(o, 'profileId') ? o.profileId : profileIdFor(id),
      name: name || '',
      serverIp: ip || '',
      enabled: o.enabled !== false,
      hiddenFromRoutes: !!o.hiddenFromRoutes,
      requiresInvitation: !!o.requiresInvitation,
      sharedId: o.sharedId || null,
      manualRuleCount: o.manualRuleCount || 0,
      manualRules: clone(o.manualRules || { apps: [], domains: [], ips: [] }),
      manualMode: o.manualMode !== false,
      listBindings: clone(o.listBindings || {}),
      isBusy: !!o.isBusy,
      isDirty: !!o.isDirty,
      localAdminOnly: !!o.localAdminOnly,
      hasAdministrativeAccess: !!o.hasAdministrativeAccess,
      controlPortsStart: o.controlPortsStart || 10000,
      controlPortsEnd: o.controlPortsEnd || 15000,
      connectionStatus: o.connectionStatus || (o.requiresInvitation || !Object.prototype.hasOwnProperty.call(o, 'profileId') ? '' : 'Подключение не проверено')
    };
  }
  function defaultProfiles() {
    return [
      profile('profile-stockholm', 'Стокгольм · тест', '203.0.113.10', { manualRuleCount: 2 }),
      profile('profile-helsinki', 'Хельсинки · тест', '198.51.100.24', { manualRuleCount: 1 })
    ];
  }
  function longProfiles() {
    return [
      profile('profile-long-1', 'Очень длинное имя рабочего ноутбука для проверки переноса и многоточия', '203.0.113.10', { manualRuleCount: 2 }),
      profile('profile-long-2', 'Ещё один длинный профиль резервного подключения — синтетический тест', '198.51.100.24', { manualRuleCount: 1 })
    ];
  }
  function sameNameProfiles() {
    return [
      profile('profile-same-1', 'Одинаковый узел', '203.0.113.10', { manualRuleCount: 1 }),
      profile('profile-same-2', 'Одинаковый узел', '203.0.113.10', { manualRuleCount: 1 })
    ];
  }
  function emptyProfiles() {
    return [
      profile('tab-unconfigured', 'Новый сервер', '', { profileId: null, requiresInvitation: true }),
      profile('tab-disabled', 'Отключённый тестовый узел', '203.0.113.5', { enabled: false })
    ];
  }
  function listProfiles() {
    return [
      profile('profile-list-1', 'Список · основной', '203.0.113.10', { manualMode: false, manualRuleCount: 2, listBindings: { 'list-main': true } }),
      profile('profile-list-2', 'Список · резерв', '198.51.100.24', { manualMode: false, manualRuleCount: 1 })
    ];
  }

  function baseTunnel() {
    return {
      profiles: defaultProfiles(),
      ruleLists: [],
      hasRoutingLibrary: false,
      usingRoutingLibrary: false,
      routingMode: 'split',
      splitPrimaryServerId: 'profile-stockholm',
      fullRoutingServerId: null,
      saved: null,
      runningRoutingMode: null,
      serviceStatus: 'Остановлена',
      localState: 'Stopped',
      windowsServiceText: 'Служба MigaClient работает',
      windowsServiceMatchesFalse: false,
      sessionState: null,
      homeBusyText: null,
      homeCanTryLegacy: false,
      homeBusy: false,
      exchangeBusy: false,
      applyingConfiguration: false,
      exchangeNeedsReload: false,
      serviceTransitionInProgress: false,
      profileEdits: false,
      applyPreparedError: '',
      openedProfileKey: null,
      unpublishedPolls: 0,
      transition: null,
      applyAttempt: null,
      stand: {
        pollResult: 'ready', busyReason: null, retryAfterSeconds: 0, compatibilityAction: null,
        toggleOutcome: 'success', applyOutcome: 'success', compatibilityOutcome: 'success'
      }
    };
  }
  function snapshotBaseline(t) {
    return {
      routingMode: t.routingMode,
      splitPrimaryServerId: t.splitPrimaryServerId,
      fullRoutingServerId: t.fullRoutingServerId,
      usingRoutingLibrary: t.usingRoutingLibrary,
      ruleLists: clone(t.ruleLists)
    };
  }
  function saveBaseline(t) { t.saved = snapshotBaseline(t); return t; }
  function setRunningReady(t) {
    t.localState = 'Running'; t.serviceStatus = 'Работает';
    t.windowsServiceText = 'Служба MigaClient работает'; t.windowsServiceMatchesFalse = false;
    t.runningRoutingMode = t.routingMode; t.sessionState = 'ready';
    return t;
  }
  function setRunningSession(t, sessionState) {
    t.localState = 'Running'; t.serviceStatus = 'Работает';
    t.windowsServiceText = 'Служба MigaClient работает'; t.windowsServiceMatchesFalse = false;
    t.runningRoutingMode = t.saved ? t.saved.routingMode : t.routingMode;
    t.sessionState = sessionState;
    return t;
  }
  function busyStatusText(reason, retryAfterSeconds) {
    if (reason === 'protocol_mismatch') return PROTOCOL_MISMATCH;
    const cause = reason === 'invitation_busy'
      ? 'Приглашение уже используется: достигнут лимит одновременных подключений.'
      : 'Сервер занят: достигнут общий лимит сеансов.';
    const seconds = Number(retryAfterSeconds) > 0 ? Math.max(1, Math.ceil(Number(retryAfterSeconds))) : 0;
    return seconds > 0 ? `${cause} Повтор через ${seconds} с.` : `${cause} Повторите подключение позже.`;
  }

  function create(id) {
    const t = baseTunnel();
    switch (id) {
      case 'tunnel-dark':
        return saveBaseline(setRunningReady(t));
      case 'tunnel-full-connected-dark':
        t.routingMode = 'full'; t.fullRoutingServerId = t.splitPrimaryServerId;
        return saveBaseline(setRunningReady(t));
      case 'tunnel-stopped-dark':
        return saveBaseline(t);
      case 'tunnel-windows-disabled-dark':
        t.localState = null; t.serviceStatus = 'Служба отключена';
        t.windowsServiceText = 'Служба MigaClient остановлена'; t.windowsServiceMatchesFalse = true;
        return saveBaseline(t);
      case 'tunnel-not-installed-dark':
        t.localState = null; t.serviceStatus = 'Не найдена';
        t.windowsServiceText = 'Служба MigaClient не установлена'; t.windowsServiceMatchesFalse = false;
        return saveBaseline(t);
      case 'tunnel-draft-dark':
        setRunningReady(t); saveBaseline(t);
        t.routingMode = 'full'; t.fullRoutingServerId = t.splitPrimaryServerId;
        return t;
      case 'tunnel-apply-error-dark':
        setRunningReady(t); saveBaseline(t);
        t.routingMode = 'full'; t.fullRoutingServerId = t.splitPrimaryServerId;
        t.runningRoutingMode = 'split'; t.sessionState = null; t.applyPreparedError = APPLY_FAILED;
        return t;
      case 'tunnel-opened-dark':
        setRunningReady(t); saveBaseline(t); t.openedProfileKey = ruleKey(t.profiles[1]);
        return t;
      case 'tunnel-light':
        return saveBaseline(setRunningReady(t));
      case 'tunnel-min-dark':
      case 'tunnel-min-light':
        return saveBaseline(setRunningReady(t));
      case 'tunnel-longnames-dark':
        t.profiles = longProfiles(); t.splitPrimaryServerId = t.profiles[0].id;
        return saveBaseline(setRunningReady(t));
      case 'tunnel-empty-dark':
        t.profiles = emptyProfiles(); t.splitPrimaryServerId = null; t.fullRoutingServerId = null;
        t.routingMode = 'split';
        return saveBaseline(t);
      case 'tunnel-same-name-dark':
        t.profiles = sameNameProfiles(); t.splitPrimaryServerId = t.profiles[0].id;
        return saveBaseline(setRunningReady(t));
      case 'tunnel-full-norules-dark':
        t.profiles.forEach((p) => { p.manualRuleCount = 0; p.listBindings = {}; });
        t.routingMode = 'full'; t.fullRoutingServerId = t.splitPrimaryServerId;
        return saveBaseline(t);
      case 'tunnel-lists-split-dark':
        t.profiles = listProfiles(); t.ruleLists = [{ id: 'list-main', count: 2 }];
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true; t.splitPrimaryServerId = t.profiles[0].id;
        return saveBaseline(setRunningReady(t));
      case 'tunnel-lists-full-dark':
        t.profiles = listProfiles(); t.profiles[0].listBindings = {}; t.ruleLists = [{ id: 'list-main', count: 2 }];
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true;
        t.routingMode = 'full'; t.fullRoutingServerId = t.splitPrimaryServerId;
        return saveBaseline(t);
      case 'tunnel-rules-process-dark': {
        t.profiles = defaultProfiles();
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true;
        t.profiles[0].manualRules = { apps: ['Telegram.exe'], domains: [], ips: [] };
        t.profiles[1].manualRules = { apps: ['telegram.exe'], domains: [], ips: [] };
        t.profiles[1].enabled = false;
        return saveBaseline(setRunningReady(t));
      }
      case 'tunnel-rules-domain-dark': {
        t.profiles = defaultProfiles();
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true;
        t.profiles[0].manualRules = { apps: [], domains: ['example.org'], ips: [] };
        t.profiles[1].manualRules = { apps: [], domains: ['*.example.org'], ips: [] };
        t.profiles[1].enabled = false;
        return saveBaseline(setRunningReady(t));
      }
      case 'tunnel-rules-ip-dark': {
        t.profiles = defaultProfiles();
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true;
        t.profiles[0].manualRules = { apps: [], domains: [], ips: ['203.0.113.10-203.0.113.20'] };
        t.profiles[1].manualRules = { apps: [], domains: [], ips: ['203.0.113.5-203.0.113.15'] };
        t.profiles[1].enabled = false;
        return saveBaseline(setRunningReady(t));
      }
      case 'tunnel-rules-list-dark': {
        t.profiles = listProfiles();
        t.profiles[0].listBindings = { 'list-shared': true };
        t.profiles[1].listBindings = { 'list-shared': true };
        t.profiles[1].enabled = false;
        t.ruleLists = [{ id: 'list-shared', name: 'Общие сайты', count: 2, apps: ['Telegram.exe'], domains: [], ips: [] }];
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true; t.splitPrimaryServerId = t.profiles[0].id;
        return saveBaseline(setRunningReady(t));
      }
      case 'tunnel-rules-valid-dark': {
        t.profiles = defaultProfiles();
        t.usingRoutingLibrary = true; t.hasRoutingLibrary = true;
        t.profiles[0].manualRules = { apps: ['Telegram.exe'], domains: ['example.org'], ips: ['203.0.113.1-203.0.113.10'] };
        t.profiles[1].manualRules = { apps: ['Discord.exe'], domains: ['example.net'], ips: ['198.51.100.20-198.51.100.30'] };
        t.profiles[1].enabled = false;
        return saveBaseline(setRunningReady(t));
      }
      case 'tunnel-polling-dark':
        return saveBaseline(setRunningSession(t, null));
      case 'tunnel-connecting-dark':
        t.stand.pollResult = 'connecting'; return saveBaseline(setRunningSession(t, 'connecting'));
      case 'tunnel-recovering-dark':
        t.stand.pollResult = 'recovering'; return saveBaseline(setRunningSession(t, 'recovering'));
      case 'tunnel-unavailable-dark':
        t.stand.pollResult = 'unavailable'; return saveBaseline(setRunningSession(t, 'unavailable'));
      case 'tunnel-partial-dark':
        t.stand.pollResult = 'partial'; return saveBaseline(setRunningSession(t, 'partial'));
      case 'tunnel-error-dark':
        t.stand.pollResult = 'error'; return saveBaseline(setRunningSession(t, 'error'));
      case 'tunnel-unpublished-dark':
        t.stand.pollResult = 'unpublished'; setRunningSession(t, 'unpublished'); saveBaseline(t); t.unpublishedPolls = 2;
        return t;
      case 'tunnel-busy-server-dark':
        t.stand.pollResult = 'unavailable'; setRunningSession(t, 'unavailable'); saveBaseline(t);
        t.stand.busyReason = 'server_busy'; t.stand.retryAfterSeconds = 45;
        t.homeBusyText = busyStatusText('server_busy', 45);
        return t;
      case 'tunnel-busy-invite-dark':
        t.stand.pollResult = 'unavailable'; setRunningSession(t, 'unavailable'); saveBaseline(t);
        t.stand.busyReason = 'invitation_busy'; t.stand.retryAfterSeconds = 0;
        t.homeBusyText = busyStatusText('invitation_busy', 0);
        return t;
      case 'tunnel-protocol-mismatch-dark':
        t.stand.pollResult = 'unavailable'; setRunningSession(t, 'unavailable'); saveBaseline(t);
        t.stand.busyReason = 'protocol_mismatch';
        t.homeBusyText = PROTOCOL_MISMATCH;
        return t;
      case 'tunnel-compat-dark':
        t.stand.pollResult = 'ready'; setRunningSession(t, 'unavailable'); saveBaseline(t);
        t.stand.compatibilityAction = 'try_legacy'; t.homeCanTryLegacy = true;
        return t;
      default:
        throw new Error('Unknown Tunnel fixture: ' + id);
    }
  }
  function resetSession(t) {
    t.sessionState = null; t.homeBusyText = null; t.homeCanTryLegacy = false; t.unpublishedPolls = 0;
  }

  function displayName(p) {
    if (!p) return '';
    const name = String(p.name || '').trim();
    if (name) return name;
    return String(p.serverIp || '').trim() || 'Новый сервер';
  }
  function selectionLabel(p) {
    const shown = displayName(p);
    return shown === p.serverIp ? shown : `${shown} · ${p.serverIp}`;
  }
  function ruleKey(p) {
    if (!p) return null;
    if (p.sharedId) return 'shared:' + p.sharedId;
    if (p.profileId) return 'vpn:' + p.profileId;
    return `placeholder:${p.serverIp}:10000:15000:${displayName(p)}`;
  }
  function canUseForFullRouting(p) {
    return !!p.enabled && !p.hiddenFromRoutes && !p.requiresInvitation && !!p.profileId;
  }
  function activationKey(p) { return p.profileId || p.id; }
  function isSelectedPrimary(t, p) {
    return !!p.profileId && p.id === (t.routingMode === 'full' ? t.fullRoutingServerId : t.splitPrimaryServerId);
  }
  function hasRuleReasons(p) {
    return (p.manualRules ? ['apps', 'domains', 'ips'].some((key) => (p.manualRules[key] || []).length > 0) : (p.manualRuleCount || 0) > 0)
      || Object.values(p.listBindings || {}).some(Boolean);
  }
  function manualActivation(t, p) {
    return t.manualOverrides?.[activationKey(p)];
  }
  function disabledByUser(t, p, purpose) {
    if (!p || manualActivation(t, p) !== false) return null;
    const action = purpose === 'primary' ? 'выбрать его основным' : 'использовать в правиле';
    return { kind: 'warning', title: 'Сервер отключён вручную',
      message: `Сервер «${displayName(p)}» отключён вручную. Включите его явно, чтобы ${action}.` };
  }
  function reconcileActivation(t) {
    if (!Array.isArray(t.persistedProfiles)) return false;
    const baseline = new Map(t.persistedProfiles.map((p) => [activationKey(p), !!p.enabled && !p.hiddenFromRoutes]));
    let changed = false;
    for (const p of t.profiles) {
      const key = activationKey(p);
      if (!p.profileId || p.hiddenFromRoutes || p.requiresInvitation || !baseline.has(key)) continue;
      const needed = isSelectedPrimary(t, p) || hasRuleReasons(p);
      const desired = manualActivation(t, p) ?? (needed || baseline.get(key));
      if (desired === p.enabled || (!desired && needed)) continue;
      p.enabled = desired;
      changed = true;
    }
    return changed;
  }
  function vpnActivationChange(t, p, enabled) {
    if (p.enabled && !enabled && !p.hiddenFromRoutes && (isSelectedPrimary(t, p) || hasRuleReasons(p))) {
      const rules = ['apps', 'domains', 'ips'].flatMap((key) => p.manualRules?.[key] || []);
      const message = isSelectedPrimary(t, p)
        ? 'Нельзя отключить основной сервер. Сначала выберите другой основной сервер.'
        : `Сервер «${displayName(p)}» используется правилами: ${rules.join(', ')}. Сначала переназначьте или удалите эти правила.`;
      return { kind: 'warning', title: 'Сервер используется VPN', message };
    }
    if (p.enabled !== enabled) {
      if (p.profileId && !p.hiddenFromRoutes) (t.manualOverrides ||= {})[activationKey(p)] = enabled;
      p.enabled = enabled;
      t.profileEdits = true;
    }
    return null;
  }
  function homeProfiles(t) { return t.profiles.filter(canUseForFullRouting); }
  function savedClientProfiles(t) {
    return t.profiles.filter((p) => p.requiresInvitation || !!(p.profileId && String(p.profileId).trim() !== ''));
  }
  function routeClientProfiles(t) { return savedClientProfiles(t).filter((p) => !p.hiddenFromRoutes); }
  function homePrimary(t) {
    const selectedId = t.routingMode === 'full' ? t.fullRoutingServerId : t.splitPrimaryServerId;
    const selected = t.profiles.find((p) => p.id === selectedId && canUseForFullRouting(p));
    return selected || homeProfiles(t)[0] || null;
  }
  function primaryProfileId(t) {
    const p = t.profiles.find((x) => x.id === t.splitPrimaryServerId && canUseForFullRouting(x));
    return p ? p.profileId : '';
  }
  function fullRoutingProfileId(t) {
    if (t.routingMode !== 'full') return '';
    const p = t.profiles.find((x) => x.id === t.fullRoutingServerId);
    return p ? (p.profileId || '') : '';
  }
  function homeSelectionPending(t) {
    if (!t.saved) return false;
    if (t.routingMode !== t.saved.routingMode) return true;
    if (t.routingMode === 'full') return (t.fullRoutingServerId || '') !== (t.saved.fullRoutingServerId || '');
    return primaryProfileId(t) !== (t.saved.splitPrimaryServerId ? ((t.profiles.find((p) => p.id === t.saved.splitPrimaryServerId) || {}).profileId || '') : '');
  }
  function reconnectRequired(t) {
    const active = t.localState === 'Running'
      ? (t.runningRoutingMode != null ? t.runningRoutingMode : t.saved.routingMode)
      : t.saved.routingMode;
    return t.routingMode !== active;
  }
  function hasRoutingRules(t) {
    return routeClientProfiles(t).some((p) => p.enabled && (
      ((!t.usingRoutingLibrary || p.manualMode) && p.manualRuleCount > 0) ||
      (t.usingRoutingLibrary && t.ruleLists.some((list) => list.count > 0 && !!p.listBindings[list.id]))
    ));
  }
  function homeHasMultipleProfiles(t) { return homeProfiles(t).length > 1; }
  function homeNeedsProfile(t) { return !homeProfiles(t).length; }
  function homeSplitEnabled(t) { return t.routingMode === 'split' && homeProfiles(t).length > 0; }
  function homeRoutingLabel(t) { return homeSplitEnabled(t) ? 'Раздельное перенаправление' : 'Полный режим'; }
  function hasClientEdits(t) { return !!t.profileEdits || homeSelectionPending(t); }
  function hasUnsavedChanges(t) { return hasClientEdits(t); }
  function canInteractWithConfiguration(t) { return !t.homeBusy && !t.exchangeBusy && !t.applyingConfiguration; }
  function anyProfileBusy(t) { return t.profiles.some((p) => p.isBusy); }
  function hasPreparedChanges(t) { return hasUnsavedChanges(t) || t.exchangeNeedsReload || reconnectRequired(t); }
  function canApplyConfiguration(t, hasPending = hasPreparedChanges(t)) {
    const stateAllows = !(hasClientEdits(t) || t.exchangeNeedsReload || reconnectRequired(t)) ||
      t.windowsServiceMatchesFalse || t.localState === 'Running' || t.localState === 'Stopped';
    return canInteractWithConfiguration(t) && !t.serviceTransitionInProgress && stateAllows && !anyProfileBusy(t) && hasPending;
  }
  function canToggleHome(t) {
    return canInteractWithConfiguration(t) && !t.serviceTransitionInProgress && !t.applyingConfiguration && !anyProfileBusy(t) &&
      (t.localState === 'Running' || (t.localState === 'Stopped' && homeProfiles(t).length > 0));
  }
  function canToggleHomeSplit(t) {
    return canInteractWithConfiguration(t) && !t.serviceTransitionInProgress && !anyProfileBusy(t) &&
      (hasRoutingRules(t) || homeSplitEnabled(t)) && homeProfiles(t).length > 0;
  }
  function homeSessionConfirmed(t) {
    return t.localState === 'Running' && !t.exchangeNeedsReload && !t.applyingConfiguration &&
      !homeSelectionPending(t) && !reconnectRequired(t) && t.sessionState === 'ready';
  }
  function homeShowCompatibility(t) {
    return t.homeCanTryLegacy && t.localState === 'Running' && !t.exchangeNeedsReload &&
      !homeSelectionPending(t) && !reconnectRequired(t);
  }
  function canRequestCompatibility(t) {
    return homeShowCompatibility(t) && canInteractWithConfiguration(t) && !t.serviceTransitionInProgress && !!homePrimary(t);
  }
  function homeActionText(t) {
    if (t.serviceStatus === 'Запускается…' || t.serviceStatus === 'Останавливается…') return t.serviceStatus;
    return t.localState === 'Running' ? 'Отключиться' : 'Подключиться';
  }
  function homeSessionText(t) {
    if (t.applyingConfiguration) return 'Применяем изменения…';
    if (homeNeedsProfile(t)) return 'Добавьте сервер для подключения';
    if (t.serviceStatus === 'Запускается…' || t.serviceStatus === 'Останавливается…') return t.serviceStatus;
    if (t.localState === 'Stopped') return 'Не подключено';
    if (t.windowsServiceMatchesFalse) return 'Включите службу MigaClient в настройках';
    if (t.localState !== 'Running') return 'Подключение недоступно';
    if (t.exchangeNeedsReload) return 'Настройки сохранены. Примените их к текущему подключению.';
    if (reconnectRequired(t)) return 'Переподключение после применения изменений';
    if (homeSelectionPending(t)) return 'Настройки туннелирования ожидают применения';
    if (!homePrimary(t)) return 'Нет включённых серверов';
    if (t.homeBusyText != null) return t.homeBusyText;
    switch (t.sessionState) {
      case 'ready': return 'Сессия подтверждена сервером';
      case 'connecting': return 'Ожидаем ответа сервера';
      case 'recovering': return 'Восстанавливаем сессию';
      case 'unavailable': return 'Сервер не подтвердил сессию';
      case 'partial': return 'Часть маршрутов недоступна';
      case 'error': return 'Не удалось проверить сессию';
      default: return 'Проверка состояния…';
    }
  }
  function homeDisplaySessionText(t) {
    if (homeSessionConfirmed(t)) {
      return t.saved.routingMode === 'split' ? 'Подключено · Трафик по правилам' : 'Подключено · ' + displayName(homePrimary(t));
    }
    if (t.localState === 'Stopped' && !t.serviceTransitionInProgress) return 'Не подключено';
    const text = homeSessionText(t);
    return text === 'Запускается…' || text === 'Ожидаем ответа сервера' ? 'Подключение…' : text;
  }
  function openedProfileInfo(t) {
    const key = t.openedProfileKey;
    if (!key) return null;
    const p = routeClientProfiles(t).find((item) => ruleKey(item) === key);
    if (!p) return null;
    const primary = homePrimary(t);
    if (primary && primary.id === p.id) return null;
    return { profile: p, text: 'Открыто подключение: ' + displayName(p) };
  }
  function derived(t) {
    const usable = homeProfiles(t);
    const primary = homePrimary(t);
    const opened = openedProfileInfo(t);
    const unsaved = hasUnsavedChanges(t);
    const confirmed = homeSessionConfirmed(t);
    const mismatch = t.homeBusyText === PROTOCOL_MISMATCH;
    return {
      profiles: usable, usable,
      primary, primaryDisplayName: displayName(primary), primaryProfileId: primary ? primary.id : '',
      profileLabel: displayName(primary),
      primarySelectionLabel: primary ? selectionLabel(primary) : '',
      hasProfiles: usable.length > 0, hasMultiple: usable.length > 1,
      profileDisabled: !canInteractWithConfiguration(t) || usable.length <= 1,
      actionText: homeActionText(t), statusText: homeDisplaySessionText(t), sessionText: homeSessionText(t),
      routingLabel: homeRoutingLabel(t), confirmed, split: homeSplitEnabled(t),
      toggleDisabled: !canToggleHomeSplit(t), circleDisabled: !canToggleHome(t),
      pending: unsaved, hasUnsavedChanges: unsaved, applyError: t.applyPreparedError,
      canApply: canApplyConfiguration(t), canInteract: canInteractWithConfiguration(t),
      canToggleHome: canToggleHome(t), canToggleSplit: canToggleHomeSplit(t),
      selectionPending: homeSelectionPending(t), reconnectRequired: reconnectRequired(t),
      exchangeNeedsReload: t.exchangeNeedsReload, applyingConfiguration: t.applyingConfiguration,
      serviceTransitionInProgress: t.serviceTransitionInProgress, serviceStatus: t.serviceStatus,
      windowsServiceText: t.windowsServiceText, localState: t.localState, sessionState: t.sessionState,
      homeBusy: t.homeBusy,
      showCompatibility: homeShowCompatibility(t), canRequestCompatibility: canRequestCompatibility(t),
      compatibilityText: 'Попробовать совместимый вход',
      protocolMismatch: mismatch, protocolMismatchText: mismatch ? PROTOCOL_MISMATCH : '',
      openedProfileInfo: opened, openedText: opened ? opened.text : ''
    };
  }

  function editHomeRouting(t, profileOrNull, full) {
    t.activationAlert = null;
    if (!canInteractWithConfiguration(t) || t.serviceTransitionInProgress || t.applyingConfiguration ||
        anyProfileBusy(t) || !profileOrNull || profileOrNull.hiddenFromRoutes || profileOrNull.requiresInvitation ||
        !profileOrNull.profileId || !t.profiles.includes(profileOrNull)) return false;
    t.activationAlert = disabledByUser(t, profileOrNull, 'primary');
    if (t.activationAlert) return false;
    t.fullRoutingServerId = full ? profileOrNull.id : null;
    t.splitPrimaryServerId = profileOrNull.id;
    t.routingMode = full ? 'full' : 'split';
    reconcileActivation(t);
    return true;
  }
  function selectProfile(t, id) {
    t.activationAlert = null;
    const p = t.profiles.find((x) => x.id === id);
    const primary = homePrimary(t);
    if (!p || (primary && primary.id === p.id)) return false;
    return editHomeRouting(t, p, t.routingMode === 'full');
  }
  function setHomeSplit(t, split) {
    if (split && !canToggleHomeSplit(t)) return false;
    return editHomeRouting(t, homePrimary(t), !split);
  }
  function setOpenedProfile(t, key) { t.openedProfileKey = key ? String(key) : null; return true; }

  function switchRoutingLibrary(t, enabled) {
    if (!canInteractWithConfiguration(t) || enabled === t.usingRoutingLibrary) return false;
    if (enabled && !t.hasRoutingLibrary) {
      for (const p of t.profiles) {
        if (!p.profileId || p.requiresInvitation) continue;
        const count = p.manualRuleCount || 0;
        const id = 'list-' + p.id;
        t.ruleLists.push({ id, count });
        p.listBindings[id] = count > 0;
        p.manualMode = false;
      }
      t.hasRoutingLibrary = true;
    }
    t.usingRoutingLibrary = enabled;
    t.profileEdits = true;
    reconcileActivation(t);
    return true;
  }

  function beginToggle(t) {
    const d = derived(t);
    if (!d.canToggleHome) return null;
    if (t.localState === 'Running') {
      t.homeBusy = true; t.serviceTransitionInProgress = true; resetSession(t);
      t.serviceStatus = 'Останавливается…'; t.transition = { kind: 'stop' };
      return { kind: 'stop' };
    }
    if (t.stand.toggleOutcome === 'configChanged') {
      return { kind: 'warning', title: 'Подключение', message: 'Конфигурация изменилась. Откройте MIGA заново перед подключением.' };
    }
    if (hasClientEdits(t) || t.exchangeNeedsReload) {
      return { kind: 'warning', title: 'MIGA', message: 'Перед подключением нажмите «Применить изменения».' };
    }
    if (t.localState === 'Stopped') {
      t.homeBusy = true; t.serviceTransitionInProgress = true; resetSession(t);
      t.serviceStatus = 'Запускается…'; t.transition = { kind: 'start' };
      return { kind: 'start' };
    }
    return null;
  }
  function finishToggle(t) {
    if (!t.transition) return null;
    const kind = t.transition.kind; t.transition = null;
    const outcome = t.stand.toggleOutcome || 'success';
    t.serviceTransitionInProgress = false;
    if (kind === 'stop') {
      t.homeBusy = false;
      if (outcome !== 'error') {
        t.localState = 'Stopped'; t.serviceStatus = 'Остановлена';
        t.runningRoutingMode = null; resetSession(t);
        return { kind, ok: true, alerts: [{ kind: 'info', title: 'Туннель', message: 'Туннель остановлен' }] };
      }
      t.localState = 'Running'; t.serviceStatus = 'Работает'; resetSession(t);
      return { kind, ok: false, alerts: [{ kind: 'error', title: 'Ошибка остановки туннеля', message: 'Синтетическая ошибка остановки локальной службы.' }] };
    }
    if (outcome === 'error' || outcome === 'configChanged') {
      t.homeBusy = false; t.localState = 'Stopped'; t.serviceStatus = 'Остановлена'; resetSession(t);
      return { kind, ok: false, alerts: [{ kind: 'error', title: 'Ошибка запуска туннеля', message: 'Синтетическая ошибка запуска локальной службы.' }], needPoll: false };
    }
    if (outcome === 'unconfirmedConfig') {
      t.homeBusy = false; t.localState = 'Running'; t.serviceStatus = 'Работает'; t.exchangeNeedsReload = true; resetSession(t);
      return { kind, ok: false, alerts: [{ kind: 'error', title: 'Ошибка запуска туннеля', message: 'Локальная служба не подтвердила загруженную конфигурацию.' }], needPoll: false };
    }
    t.localState = 'Running'; t.serviceStatus = 'Работает';
    t.runningRoutingMode = t.saved.routingMode; // snapshot.Config.RoutingMode after a successful start
    return { kind, ok: true, alerts: [{ kind: 'info', title: 'Туннель', message: 'Туннель запущен' }], needPoll: true };
  }
  function beginApply(t, hasPending) {
    if (!canApplyConfiguration(t, hasPending)) return false;
    t.applyingConfiguration = true; t.applyPreparedError = '';
    t.applyAttempt = {
      previousSaved: clone(t.saved), previousRunningRoutingMode: t.runningRoutingMode,
      previousExchangeNeedsReload: t.exchangeNeedsReload
    };
    return true;
  }
  function finishApply(t) {
    if (!t.applyAttempt) return null;
    const attempt = t.applyAttempt; t.applyAttempt = null;
    const outcome = t.stand.applyOutcome || 'success';
    if (outcome === 'success') {
      t.saved = snapshotBaseline(t);
      t.profileEdits = false; t.profiles.forEach((p) => { p.isDirty = false; });
      t.pendingInvitations = {};
      t.manualOverrides = {};
      t.exchangeNeedsReload = false; t.applyPreparedError = '';
      t.applyingConfiguration = false;
      t.runningRoutingMode = t.localState === 'Running' ? t.routingMode : null;
      resetSession(t);
      return { ok: true, needPoll: t.localState === 'Running', alerts: [] };
    }
    t.saved = attempt.previousSaved;
    t.runningRoutingMode = attempt.previousRunningRoutingMode;
    t.exchangeNeedsReload = attempt.previousExchangeNeedsReload;
    t.applyingConfiguration = false; resetSession(t);
    t.applyPreparedError = APPLY_FAILED;
    return { ok: false, needPoll: false, alerts: [{ kind: 'warning', title: 'MIGA', message: APPLY_FAILED }] };
  }
  function applySessionOutcome(t, result, choice) {
    const c = choice || {};
    if (result === 'unpublished') {
      t.unpublishedPolls = (t.unpublishedPolls || 0) + 1;
      if (t.unpublishedPolls >= 3) result = 'error';
    } else {
      t.unpublishedPolls = 0;
    }
    t.sessionState = result;
    t.homeBusyText = result === 'unavailable' && c.reason ? busyStatusText(c.reason, c.retry) : null;
    t.homeCanTryLegacy = result === 'unavailable' && c.compatibilityAction === 'try_legacy';
    t.homeBusy = false;
    return result;
  }
  function pollSession(t) {
    if (t.localState !== 'Running' || t.applyingConfiguration || t.homeBusy || t.serviceTransitionInProgress) return false;
    const c = t.stand || {};
    applySessionOutcome(t, c.pollResult || 'ready', {
      reason: c.busyReason, retry: c.retryAfterSeconds, compatibilityAction: c.compatibilityAction
    });
    return true;
  }
  function beginCompatibility(t) {
    if (!canRequestCompatibility(t)) return false;
    t.homeBusy = true; t.homeCanTryLegacy = false;
    return true;
  }
  function finishCompatibility(t) {
    if (!t.homeBusy) return null;
    const outcome = t.stand.compatibilityOutcome || 'success';
    t.homeBusy = false;
    if (outcome === 'success') {
      t.sessionState = 'connecting'; t.homeBusyText = null;
      return { ok: true, alerts: [], needPoll: true };
    }
    if (outcome === 'warning') {
      return { ok: false, alerts: [{ kind: 'warning', title: 'MIGA', message: 'Состояние входа изменилось. Проверьте подключение и повторите действие.' }], needPoll: false };
    }
    return { ok: false, alerts: [{ kind: 'error', title: 'MIGA', message: 'Не удалось передать действие локальной службе.' }], needPoll: false };
  }
  function setServicePreset(t, preset) {
    if (t.applyingConfiguration || t.homeBusy || t.serviceTransitionInProgress) return false;
    resetSession(t);
    if (preset === 'running') {
      t.localState = 'Running'; t.serviceStatus = 'Работает'; t.windowsServiceText = 'Служба MigaClient работает';
      t.windowsServiceMatchesFalse = false; t.runningRoutingMode = t.saved.routingMode;
    } else if (preset === 'stopped') {
      t.localState = 'Stopped'; t.serviceStatus = 'Остановлена'; t.windowsServiceText = 'Служба MigaClient работает';
      t.windowsServiceMatchesFalse = false; t.runningRoutingMode = null;
    } else if (preset === 'disabled') {
      t.localState = null; t.serviceStatus = 'Служба отключена'; t.windowsServiceText = 'Служба MigaClient остановлена';
      t.windowsServiceMatchesFalse = true; t.runningRoutingMode = null;
    } else if (preset === 'notInstalled') {
      t.localState = null; t.serviceStatus = 'Не найдена'; t.windowsServiceText = 'Служба MigaClient не установлена';
      t.windowsServiceMatchesFalse = false; t.runningRoutingMode = null;
    } else return false;
    return true;
  }
  function aggregateSessionStates(states) {
    if (states.every((s) => s === 'ready')) return 'ready';
    if (states.includes('ready') && states.some((s) => s === 'unavailable' || s === 'error')) return 'partial';
    if (states.includes('connecting')) return 'connecting';
    if (states.includes('recovering')) return 'recovering';
    if (states.includes('unpublished')) return 'unpublished';
    if (states.includes('unavailable')) return 'unavailable';
    return 'error';
  }

  M.win1412tunnel = {
    PROTOCOL_MISMATCH, APPLY_FAILED,
    create, derived, displayName, selectionLabel, ruleKey, canUseForFullRouting,
    isSelectedPrimary, hasRuleReasons, manualActivation, disabledByUser, reconcileActivation, vpnActivationChange,
    homeProfiles, savedClientProfiles, routeClientProfiles, homePrimary,
    primaryProfileId, fullRoutingProfileId, hasRoutingRules, homeHasMultipleProfiles, homeNeedsProfile,
    homeSplitEnabled, homeRoutingLabel, homeSelectionPending, reconnectRequired,
    hasClientEdits, hasUnsavedChanges, canInteractWithConfiguration, canApplyConfiguration, canToggleHome, canToggleHomeSplit,
    homeSessionConfirmed, homeShowCompatibility, canRequestCompatibility,
    homeActionText, homeSessionText, homeDisplaySessionText, openedProfileInfo, busyStatusText,
    selectProfile, setHomeSplit, setOpenedProfile, switchRoutingLibrary,
    beginToggle, finishToggle, beginApply, finishApply, beginCompatibility, finishCompatibility,
    pollSession, applySessionOutcome, setServicePreset, aggregateSessionStates, resetSession, clone
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
