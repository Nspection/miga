/*
 * MIGA 1.4.12 Windows reference slice.
 * Source basis: Git commit 123449bf484955bc2822dc11f1d0885632a1b7a5.
 * The full files used for reading are kept in design/reference/1.4.12/.
 *
 * Tunnel state is the 1.4.12 model from win1412/tunnel.js. The 1.3 engine is
 * not loaded or used by this active Windows slice.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const T = M.win1412tunnel;
  const S = M.win1412servers;

  const VERSION = '1.4.12';
  const COMMIT = '123449bf484955bc2822dc11f1d0885632a1b7a5';
  const WINDOW = { width: 984, height: 562, titlebar: 30, sidebar: 170 };
  const MIN_VISIBLE = { width: 839, height: 522 }; // 855×530 WPF minimum minus measured 16/8 px non-client.
  const ADMIN_TABS = [
    ['clients', 'Приглашения'],
    ['sessions', 'Сеансы'],
    ['diagnostics', 'Проверка'],
    ['settings', 'Настройки'],
    ['ports', 'Порты']
  ];
  const NAV_ITEMS = [
    ['tunnel', 'Туннель'],
    ['servers', 'Серверы'],
    ['routes', 'Маршрутизация'],
    ['exchange', 'Импорт / Экспорт'],
    ['preferences', 'Настройки']
  ];

  const clone = (value) => value === undefined ? undefined : JSON.parse(JSON.stringify(value));
  // Синтетический срок: 15.01.2027 18:30 Europe/Moscow (15:30 UTC).
  // Source format: DateTimeOffset.FromUnixTimeSeconds(ExpiresAt).ToLocalTime():g.
  const DEMO_EXPIRES_AT = Math.floor(Date.UTC(2027, 0, 15, 15, 30, 0) / 1000);

  function invitationRows() {
    return [
      { id: 'synthetic-id-0001-7f3a9c2b', name: 'Тест', limit: 5, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: 0 },
      { id: 'synthetic-id-0002-91c4bd7e', name: 'Рабочий ноутбук для тестов', limit: 1, sessions: 1, role: 'user', hasDetails: true, pending: false, expiresAt: 0 },
      { id: 'synthetic-id-0003-ac52e18f', name: 'Планшет', limit: 5, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: DEMO_EXPIRES_AT },
      { id: 'synthetic-id-0004-5ed3a062', name: 'Ключ', limit: 10, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: 0 },
      { id: 'synthetic-id-0005-23bbf77a', name: 'Гостевой ключ', limit: 2, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: 0 },
      { id: 'synthetic-id-0006-90de6a11', name: 'Архив · тест', limit: 1, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: 0 },
      { id: 'synthetic-id-0007-58cfa3d2', name: 'Роутер · тест', limit: 4, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: 0 },
      { id: 'synthetic-id-0008-0b7de914', name: 'Гостевой ноутбук · тест', limit: 1, sessions: 0, role: 'user', hasDetails: true, pending: false, expiresAt: 0 }
    ];
  }

  function emptyInvitations() {
    return {
      maxSessions: '64',
      maxSessionsDraft: '64',
      settingsExpanded: false,
      rows: invitationRows(),
      nextId: 9,
      revision: 12,
      lastRefresh: '',
      editor: null
    };
  }

  function createState(scenarioId) {
    const id = scenarioId || 'ref-invitations';
    const spec = SCENARIO_SPECS.find((item) => item.id === id);
    if (!spec) throw new Error('Unknown 1.4.12 scenario: ' + id);
    const state = {
      version: VERSION,
      commit: COMMIT,
      platform: 'windows',
      scenarioId: id,
      themePreference: spec.theme || 'dark',
      systemDark: true,
      viewport: spec.viewport ? { ...spec.viewport } : { width: WINDOW.width, height: WINDOW.height },
      windowMaximized: !!spec.viewport && spec.viewport.width >= 1920,
      restoreViewport: !!spec.viewport && spec.viewport.width >= 1920 ? { width: WINDOW.width, height: WINDOW.height } : null,
      section: spec.section || 'tunnel',
      serversTab: spec.serversTab || 'vpn',
      adminView: spec.adminView || 'list',
      adminSection: spec.adminSection || 'clients',
      server: { id: 'server-north-demo', name: 'Север', host: '203.0.113.10', channel: 'SSH' },
      invitations: emptyInvitations(),
      tunnel: T.create(spec.fixture || 'tunnel-dark'),
      ui: { boundary: null, profileMenu: null, alert: null }
    };
    if (spec.legacyInvitations) state.legacyInvitations = true;
    if (S) S.create(state);
    if (M.win1412routing) state.routes = M.win1412routing.create(state);
    if (M.win1412settings) state.preferences = M.win1412settings.create(state);
    if (M.win1412exchange) state.exchange = M.win1412exchange.create(state);
    rememberNetwork(state,true);
    return state;
  }

  const SCENARIO_SPECS = [
    { id: 'ref-invitations', label: '1.4.12-эталон · Управление сервером → Приглашения · тёмная', section: 'invitations', serversTab: 'admin', adminView: 'section', legacyInvitations: true },
    { id: 'tunnel-dark', label: 'Туннель · split · работает · сессия подтверждена', fixture: 'tunnel-dark' },
    { id: 'tunnel-full-connected-dark', label: 'Туннель · full · работает · подтверждено', fixture: 'tunnel-full-connected-dark' },
    { id: 'tunnel-stopped-dark', label: 'Туннель · служба работает, туннель остановлен', fixture: 'tunnel-stopped-dark' },
    { id: 'tunnel-windows-disabled-dark', label: 'Туннель · служба MigaClient отключена', fixture: 'tunnel-windows-disabled-dark' },
    { id: 'tunnel-not-installed-dark', label: 'Туннель · служба MigaClient не установлена', fixture: 'tunnel-not-installed-dark' },
    { id: 'tunnel-draft-dark', label: 'Туннель · черновик: split → full, ожидает применения', fixture: 'tunnel-draft-dark' },
    { id: 'tunnel-apply-error-dark', label: 'Туннель · ошибка применения и откат, черновик сохранён', fixture: 'tunnel-apply-error-dark' },
    { id: 'tunnel-opened-dark', label: 'Туннель · открыт другой профиль (OpenInTunnel)', fixture: 'tunnel-opened-dark' },
    { id: 'tunnel-light', label: 'Туннель · light · split · подтверждено', fixture: 'tunnel-light', theme: 'light' },
    { id: 'tunnel-min-dark', label: 'Туннель · минимум 839×522 · тёмная', fixture: 'tunnel-min-dark', viewport: MIN_VISIBLE },
    { id: 'tunnel-min-light', label: 'Туннель · минимум 839×522 · светлая', fixture: 'tunnel-min-light', theme: 'light', viewport: MIN_VISIBLE },
    { id: 'tunnel-longnames-dark', label: 'Туннель · длинные имена профилей', fixture: 'tunnel-longnames-dark' },
    { id: 'tunnel-empty-dark', label: 'Туннель · пусто: нет пригодных профилей', fixture: 'tunnel-empty-dark' },
    { id: 'tunnel-same-name-dark', label: 'Туннель · два одноимённых профиля с одинаковым IP', fixture: 'tunnel-same-name-dark' },
    { id: 'tunnel-full-norules-dark', label: 'Туннель · full, правил нет — split недоступен', fixture: 'tunnel-full-norules-dark' },
    { id: 'tunnel-lists-split-dark', label: 'Туннель · режим списков, активные списки, split', fixture: 'tunnel-lists-split-dark' },
    { id: 'tunnel-lists-full-dark', label: 'Туннель · режим списков, активных списков нет, full', fixture: 'tunnel-lists-full-dark' },
    { id: 'tunnel-rules-process-dark', label: 'Туннель · RulePlan: одинаковые приложения', fixture: 'tunnel-rules-process-dark' },
    { id: 'tunnel-rules-domain-dark', label: 'Туннель · RulePlan: домен и поддомен', fixture: 'tunnel-rules-domain-dark' },
    { id: 'tunnel-rules-ip-dark', label: 'Туннель · RulePlan: пересечение IP-диапазонов', fixture: 'tunnel-rules-ip-dark' },
    { id: 'tunnel-rules-list-dark', label: 'Туннель · RulePlan: один список на двух серверах', fixture: 'tunnel-rules-list-dark' },
    { id: 'tunnel-rules-valid-dark', label: 'Туннель · RulePlan: непересекающиеся правила допустимы', fixture: 'tunnel-rules-valid-dark' },
    { id: 'tunnel-polling-dark', label: 'Туннель · идёт проверка сессии', fixture: 'tunnel-polling-dark' },
    { id: 'tunnel-connecting-dark', label: 'Туннель · ожидаем ответа сервера', fixture: 'tunnel-connecting-dark' },
    { id: 'tunnel-recovering-dark', label: 'Туннель · восстанавливаем сессию', fixture: 'tunnel-recovering-dark' },
    { id: 'tunnel-unavailable-dark', label: 'Туннель · сервер не подтвердил сессию', fixture: 'tunnel-unavailable-dark' },
    { id: 'tunnel-partial-dark', label: 'Туннель · часть маршрутов недоступна', fixture: 'tunnel-partial-dark' },
    { id: 'tunnel-error-dark', label: 'Туннель · не удалось проверить сессию', fixture: 'tunnel-error-dark' },
    { id: 'tunnel-unpublished-dark', label: 'Туннель · unpublished, третий опрос даст error', fixture: 'tunnel-unpublished-dark' },
    { id: 'tunnel-busy-server-dark', label: 'Туннель · сервер занят, повтор через 45 с', fixture: 'tunnel-busy-server-dark' },
    { id: 'tunnel-busy-invite-dark', label: 'Туннель · приглашение занято, повторите позже', fixture: 'tunnel-busy-invite-dark' },
    { id: 'tunnel-protocol-mismatch-dark', label: 'Туннель · протокол не поддерживается', fixture: 'tunnel-protocol-mismatch-dark' },
    { id: 'tunnel-compat-dark', label: 'Туннель · доступен совместимый вход', fixture: 'tunnel-compat-dark' },
    { id: 'servers-dark', label: 'Серверы · «Мои серверы» · тёмная', section: 'servers', serversTab: 'vpn' },
    { id: 'servers-admin-list-dark', label: 'Серверы · Администрирование · список VPS', section: 'servers', serversTab: 'admin', adminView: 'list' },
    { id: 'servers-admin-ref-dark', label: 'Серверы · Администрирование · эталонный список (3 строки)', section: 'servers', serversTab: 'admin', adminView: 'list' },
    { id: 'servers-admin-full-dark', label: 'Серверы · Администрирование · все условные команды', section: 'servers', serversTab: 'admin', adminView: 'list' },
    { id: 'servers-admin-clients-dark', label: 'Серверы · Администрирование · роли, приглашения и сеансы', section: 'invitations', serversTab: 'admin', adminView: 'section', adminSection: 'clients' },
    { id: 'servers-admin-same-name-dark', label: 'Серверы · Администрирование · два одноимённых VPS', section: 'servers', serversTab: 'admin', adminView: 'list', fixture: 'tunnel-same-name-dark' },
    { id: 'servers-same-name-dark', label: 'Серверы · Мои серверы · одноимённые профили, разные права', section: 'servers', serversTab: 'vpn', fixture: 'tunnel-same-name-dark' },
    { id: 'servers-empty-admin-dark', label: 'Серверы · Администрирование · пустой список', section: 'servers', serversTab: 'admin', adminView: 'list' },
    { id: 'servers-empty-vpn-dark', label: 'Серверы · Мои серверы · нет профилей', section: 'servers', serversTab: 'vpn', fixture: 'tunnel-dark' },
    { id: 'admin-card-dark', label: 'Серверы · карточка «Север» → Управление сервером', section: 'servers', serversTab: 'admin', adminView: 'card' },
    { id: 'routes-dark', label: 'Маршрутизация · 3 активных списка, 2 скрытых', section: 'routes' },
    { id: 'routes-light', label: 'Маршрутизация · светлая тема', section: 'routes', theme: 'light' },
    { id: 'routes-manual-dark', label: 'Маршрутизация · обычные правила сервера', section: 'routes' },
    { id: 'settings-max-dark', label: 'Настройки · развёрнуто 1920×1032 · тёмная', section: 'preferences', viewport: { width: 1920, height: 1032 } },
    { id: 'settings-small-dark', label: 'Настройки · малое окно 984×562 · прокрутка', section: 'preferences' },
    { id: 'settings-light-screen', label: 'Настройки · светлая тема', section: 'preferences', theme: 'light' },
    { id: 'settings-update-available-dark', label: 'Настройки · доступно обновление и UpdateNotice', section: 'preferences' },
    { id: 'miga26-update-block-dark', label: 'MIGA-26 · Обновление 1.4.15 → 1.4.16 и блокировка VPS · тёмная', section: 'preferences' },
    { id: 'settings-update-error-dark', label: 'Настройки · ошибка проверки обновлений', section: 'preferences' },
    { id: 'settings-service-disabled-dark', label: 'Настройки · служба MigaClient отключена', section: 'preferences' },
    { id: 'exchange-import-dark', label: 'Импорт / Экспорт · Импорт пустой', section: 'exchange' },
    { id: 'exchange-import-loaded-dark', label: 'Импорт / Экспорт · файл выбран, предпросмотр', section: 'exchange' },
    { id: 'exchange-export-dark', label: 'Импорт / Экспорт · Экспорт', section: 'exchange' },
    { id: 'exchange-unresolved-dark', label: 'Импорт / Экспорт · несколько серверов и неразрешённые цели', section: 'exchange' },
    { id: 'exchange-import-light', label: 'Импорт / Экспорт · предпросмотр · светлая', section: 'exchange', theme: 'light' },
    { id: 'invitations-light', label: 'Приглашения · светлая тема', section: 'invitations', serversTab: 'admin', adminView: 'section', theme: 'light', legacyInvitations: true }
  ];
  const SCENARIOS = SCENARIO_SPECS.map(({ id, label }) => ({ id, label }));

  function normalizeState(raw) {
    if (!raw || raw.version !== VERSION || typeof raw.tunnel !== 'object') return null;
    try {
      const state = clone(raw);
      state.invitations = Object.assign(emptyInvitations(), state.invitations || {});
      if (!Array.isArray(state.invitations.rows)) state.invitations.rows = invitationRows();
      state.invitations.editor = state.invitations.editor || null;
      state.invitations.settingsExpanded = !!state.invitations.settingsExpanded;
      state.ui = { boundary: null, profileMenu: null, alert: null };
      if (!state.viewport || !Number.isFinite(state.viewport.width) || !Number.isFinite(state.viewport.height)) {
        state.viewport = { width: WINDOW.width, height: WINDOW.height };
      }
      if (!['tunnel', 'servers', 'invitations', 'routes', 'exchange', 'preferences'].includes(state.section)) state.section = 'tunnel';
      if (!['dark', 'light', 'system'].includes(state.themePreference)) state.themePreference = 'dark';
      if (S && !state.serversAdmin) S.create(state);
      if (!state.tunnel.persistedProfiles) rememberNetwork(state,true);
      return state;
    } catch (_) { return null; }
  }

  function resolveTheme(state) {
    return state.themePreference === 'dark' || (state.themePreference === 'system' && state.systemDark) ? 'dark' : 'light';
  }
  function tunnelDerived(state) { return T.derived(state.tunnel); }
  // Three snapshots: the editor, the saved document and the network last applied.
  function rememberNetwork(state, initial = false) {
    const t = state.tunnel;
    if (!initial) S?.commitStagedProfiles?.(state);
    t.persistedManualMode = !!state.routes?.manual;
    t.persistedProfiles = clone(t.profiles);
    t.appliedProfiles = clone(t.profiles);
    t.persistedLibrary = { usingRoutingLibrary:t.usingRoutingLibrary, hasRoutingLibrary:t.hasRoutingLibrary, ruleLists:clone(t.ruleLists) };
    t.appliedSettings=clone(state.preferences?.saved);
    t.appliedSelection=clone(t.saved);
    t.appliedRoutingLibrary=t.usingRoutingLibrary;
    t.appliedLists=clone(state.routes?.applied);
    if (!initial) {
      t.manualOverrides = {};
      t.pendingPortUpdates = [];
    }
  }

  function pendingInfo(state) {
    const t = state.tunnel, before = t.saved || {}, prefs = state.preferences;
    const draft = [], saved = [];
    const on = v => v ? 'включён' : 'выключен';
    const mode = v => v === 'full' ? 'Полный' : 'Раздельный';
    const name = (profiles,id) => profiles?.find(p=>p.id===id)?.name || 'не выбран';
    const diff = (label,a,b,format=String) => {
      if (a !== b) draft.push(label + ': ' + format(a) + ' → ' + format(b));
    };
    diff('Режим туннеля',before.routingMode,t.routingMode,mode);
    if (before.splitPrimaryServerId !== t.splitPrimaryServerId)
      draft.push('Основной сервер: ' + name(t.persistedProfiles,before.splitPrimaryServerId) + ' → ' + name(t.profiles,t.splitPrimaryServerId));
    if (before.fullRoutingServerId !== t.fullRoutingServerId)
      draft.push('Сервер полного режима: ' + name(t.persistedProfiles,before.fullRoutingServerId) + ' → ' + name(t.profiles,t.fullRoutingServerId));
    if (prefs?.saved) {
      diff('Встроенный DNS',prefs.saved.dns,prefs.dns,on);
      diff('TCP MSS',String(prefs.saved.mss),String(prefs.mss));
      diff('Версия протокола',prefs.saved.protocol,prefs.protocol);
    }
    if (t.persistedLibrary && t.persistedLibrary.usingRoutingLibrary !== t.usingRoutingLibrary) draft.push('Режим правил маршрутизации ожидает применения');
    if (state.routes?.dirty) draft.push('Состав правил маршрутизации изменён');
    function compareProfiles(from,to,rows) {
      if (!from || !to) return;
      const old = new Map(from.map(p=>[p.id,p]));
      const label = p => p.name ? '«' + p.name + '»' : 'VPN-профиль';
      const active = p => p.enabled && !p.requiresInvitation && !p.hiddenFromRoutes;
      for (const p of to) {
        const prev = old.get(p.id);
        if (!prev) {
          if (active(p)) rows.push('Добавить VPN-профиль ' + label(p) + ' в следующее подключение');
          continue;
        }
        old.delete(p.id);
        if (prev.enabled !== p.enabled) rows.push('Профиль ' + label(p) + ': ' + on(prev.enabled) + ' → ' + on(p.enabled));
        if (!!prev.hiddenFromRoutes !== !!p.hiddenFromRoutes) rows.push('Профиль ' + label(p) + ': видимость в маршрутах изменена');
        if (prev.serverIp !== p.serverIp) rows.push('Адрес VPN-сервера: ' + prev.serverIp + ' → ' + p.serverIp);
        const ports = x => x.controlPortsStart + '–' + x.controlPortsEnd;
        if (ports(prev) !== ports(p)) rows.push('Порты VPN: ' + ports(prev) + ' → ' + ports(p));
        if (prev.invitationAccessId !== p.invitationAccessId || prev.profileId !== p.profileId || prev.requiresInvitation !== p.requiresInvitation || prev.fingerprint !== p.fingerprint || prev.clientId !== p.clientId)
          rows.push('Профиль ' + label(p) + ': доступ подключения ожидает применения');
        if (JSON.stringify(prev.manualRules) !== JSON.stringify(p.manualRules) || (!state.routes && JSON.stringify(prev.listBindings) !== JSON.stringify(p.listBindings)))
          rows.push('Правила маршрутизации профиля ' + label(p) + ' изменены');
      }
      for (const p of old.values()) rows.push('Удалить VPN-профиль ' + label(p) + (active(p) ? ' — он активен и влияет на следующее подключение' : ' с этого устройства'));
    }
    compareProfiles(t.persistedProfiles,t.profiles,draft);
    if (!draft.length && (Object.keys(t.pendingInvitations || {}).length || Object.keys(t.pendingPortUpdates || {}).length)) draft.push('Изменения доступа ожидают применения');
    if (!draft.length && t.profiles.some(p=>!p.profileId && !p.sharedId && !t.persistedProfiles?.some(x=>x.id===p.id) && (p.serverIp || p.manualRuleCount))) draft.push('Новое подключение ожидает сохранения');
    if (t.appliedSettings && prefs?.saved) {
      for (const [key,label] of [['dns','Встроенный DNS'],['mss','TCP MSS'],['protocol','Версия протокола']]) {
        const format = key==='dns' ? on : String;
        if (prefs.saved[key]!==t.appliedSettings[key]) saved.push(label+': '+format(t.appliedSettings[key])+' → '+format(prefs.saved[key]));
      }
    }
    if(t.appliedSelection) {
      const a=t.appliedSelection;
      if (a.routingMode!==before.routingMode) saved.push('Режим туннеля: '+mode(a.routingMode)+' → '+mode(before.routingMode));
      for(const [key,label] of [['splitPrimaryServerId','Основной сервер'],['fullRoutingServerId','Сервер полного режима']])
        if (a[key]!==before[key]) saved.push(label+': '+name(t.appliedProfiles,a[key])+' → '+name(t.persistedProfiles,before[key]));
    }
    if (typeof t.appliedRoutingLibrary === 'boolean' && t.persistedLibrary
      && t.appliedRoutingLibrary !== t.persistedLibrary.usingRoutingLibrary)
      saved.push('Режим правил маршрутизации ожидает применения');
    const networkLists = lists => (lists||[]).map(({name,...rest})=>rest);
    if(t.appliedLists && JSON.stringify(networkLists(t.appliedLists))!==JSON.stringify(networkLists(state.routes?.applied))) saved.push('Состав правил маршрутизации изменён');
    compareProfiles(t.appliedProfiles,t.persistedProfiles,saved);
    if (!saved.length && t.exchangeNeedsReload) saved.push('Сохранённые сетевые настройки ожидают применения к текущему подключению');
    const lines = [...draft,...saved];
    return {draft,saved,lines,
      summary:[...draft.map(x=>'Ожидает применения: '+x),...saved.map(x=>'Сохранено, ждёт применения: '+x)].join('\n'),
      hint:t.localState==='Running' ? 'Потребуется переподключение VPN' : 'VPN выключен — применится при следующем подключении',
      label:t.applyingConfiguration ? 'Применяем изменения…' : t.applyPreparedError ? 'Повторить применение' : (!draft.length && saved.length ? 'Применить сохранённое' : 'Применить изменения')};
  }
  function discardNetworkDraft(state) {
    const t=state.tunnel, p=state.preferences, r=state.routes;
    if (!pendingInfo(state).draft.length || t.applyingConfiguration || t.homeBusy || t.exchangeBusy || t.serviceTransitionInProgress) return false;
    S?.discardStagedProfiles?.(state);
    Object.assign(t,clone(t.saved),clone(t.persistedLibrary),{profiles:clone(t.persistedProfiles), manualOverrides:{}, pendingInvitations:{}, pendingPortUpdates:[], profileEdits:false,applyPreparedError:''});
    if (p) Object.assign(p,p.saved,{dirty:false,externalDirty:false,mssError:''});
    if (r) {
      Object.assign(r,{lists:clone(r.applied),dirty:false,externalDirty:false,conflictItemId:null,editor:null,conflictDialog:false});
      if (!t.persistedManualMode || !t.profiles.length) r.manual=null;
      else if (!r.manual || !t.profiles.some(x=>x.id===r.manual.profileId)) r.manual={
        profileId:(t.profiles.find(x=>x.id===t.splitPrimaryServerId)||t.profiles[0]).id,
        tab:'apps',search:'',selected:[],input:'',error:'',picker:null,fileDialog:null,menuOpen:false,confirmDeleteAll:false,transfer:null
      };
    }
    if (state.exchange) state.exchange.revision++;
    state.ui.profileMenu=false;
    return true;
  }
  function saveWithoutRestartBlock(state) {
    const replacements = Object.values(state.tunnel.pendingInvitations || {});
    // Issued-package entries contain only identity. A replacement prepared by the
    // invitation dialog also contains the endpoint and access to apply.
    return replacements.some((entry) => entry?.serverIp && Object.hasOwn(entry, 'invitationAccessId'))
      ? 'Для замены VPN-доступа нажмите «Применить изменения» или отмените замену.' : '';
  }
  function saveWithoutRestart(state) {
    if (saveWithoutRestartBlock(state) || !canSidebarApply(state) || !hasUnsavedChanges(state)) return false;
    const t=state.tunnel;
    const live={appliedSelection:t.appliedSelection,appliedSettings:t.appliedSettings,appliedProfiles:t.appliedProfiles,
      appliedLists:t.appliedLists,appliedRoutingLibrary:t.appliedRoutingLibrary};
    if (state.routes?.dirty) M.win1412routing.apply(state);
    if (state.preferences) M.win1412settings.apply(state);
    const {routingMode,splitPrimaryServerId,fullRoutingServerId,usingRoutingLibrary,ruleLists}=t;
    t.saved=clone({routingMode,splitPrimaryServerId,fullRoutingServerId,usingRoutingLibrary,ruleLists});
    t.profiles.forEach(p=>p.isDirty=false);
    Object.assign(t,{profileEdits:false,pendingInvitations:{},applyPreparedError:''});
    rememberNetwork(state);
    Object.assign(t,live,{exchangeNeedsReload:false});
    t.exchangeNeedsReload = pendingInfo(state).saved.length > 0;
    return true;
  }
  function windowTitle(state) {
    return hasUnsavedChanges(state) ? 'MIGA (изменено)' : 'MIGA';
  }
  function hasUnsavedChanges(state) { return pendingInfo(state).draft.length>0; }
  function canSidebarApply(state) {
    if (M.win1412routing && M.win1412routing.conflicts && M.win1412routing.conflicts(state).length) return false;
    return !state.preferences?.mssError && T.canApplyConfiguration(state.tunnel,pendingInfo(state).lines.length>0);
  }
  function serviceStatusText(state) { return state.tunnel.windowsServiceText; }
  function initialOf(name) {
    const text = String(name || '').trim();
    return text ? Array.from(text)[0] : '?';
  }
  function invitationAccess(row) {
    if (!row.hasDetails) return 'Сведения недоступны';
    const role = row.pending ? 'Администратор · ожидает активации' : row.role === 'admin' ? 'Администратор' : 'VPN';
    const expiry = row.expiresAt > 0 ? ` · до ${formatInvitationExpiry(row.expiresAt)}` : '';
    return `${role}${expiry} · ID ${row.id}`;
  }
  function formatInvitationExpiry(expiresAt) {
    const seconds = Number(expiresAt) || 0;
    if (seconds <= 0) return '';
    const parts = new Intl.DateTimeFormat('ru-RU', {
      timeZone: 'Europe/Moscow', year: 'numeric', month: '2-digit', day: '2-digit',
      hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
    }).formatToParts(new Date(seconds * 1000));
    const part = (type) => (parts.find((item) => item.type === type) || {}).value || '';
    return `${part('day')}.${part('month')}.${part('year')} ${part('hour')}:${part('minute')}`;
  }
  function invitationCount(row) {
    if (!row.hasDetails) return '›';
    return `Сеансов ${row.sessions} / ${row.limit === 0 ? 'общий' : row.limit}  ›`;
  }
  function invitationDisplay(row) {
    const expiry = row.expiresAt > 0 ? ` · до ${formatInvitationExpiry(row.expiresAt)}` : '';
    return row.hasDetails
      ? `${row.name} — подключений: ${row.sessions}, лимит: ${row.limit === 0 ? 'общий лимит сервера' : row.limit} · ${row.role === 'admin' ? 'Администратор сервера' : 'Пользователь'}${expiry}`
      : `ID ${row.id} — сведения недоступны`;
  }
  function makeInvitationId(sequence) {
    const seq = Number(sequence) || 0;
    return `synthetic-id-${String(seq).padStart(4, '0')}-${String(seq).padStart(8, '0')}`;
  }
  function routeProfiles(state) {
    return T.routeClientProfiles(state.tunnel);
  }
  function openedProfileInfo(state) {
    return T.openedProfileInfo(state.tunnel);
  }

  function navigate(state, section) {
    if (!NAV_ITEMS.some(([key]) => key === section)) return false;
    if (section !== 'tunnel' && state.tunnel.openedProfileKey) T.setOpenedProfile(state.tunnel, null);
    state.section = section;
    state.ui.boundary = null;
    return true;
  }
  function setServersTab(state, tab) {
    if (tab !== 'vpn' && tab !== 'admin') return false;
    state.section = 'servers';
    state.serversTab = tab;
    return true;
  }
  function openInvitations(state) {
    if (state.section !== 'invitations' && state.tunnel.openedProfileKey) T.setOpenedProfile(state.tunnel, null);
    state.section = 'invitations';
    state.serversTab = 'admin';
    state.adminView = 'section';
    state.adminSection = 'clients';
    state.ui.boundary = null;
    if (S) S.syncServerContext(state);
    return true;
  }
  function adminBack(state) {
    state.section = 'servers';
    state.serversTab = 'admin';
    state.adminView = 'card';
    state.adminSection = 'clients';
    state.invitations.editor = null;
    return true;
  }
  function setAdminSection(state, key) {
    if (!ADMIN_TABS.some(([id]) => id === key)) return false;
    state.adminSection = key;
    state.invitations.editor = null;
    return true;
  }
  function toggleSettings(state) {
    state.invitations.settingsExpanded = !state.invitations.settingsExpanded;
    return state.invitations.settingsExpanded;
  }
  function setMaxSessionsDraft(state, value) {
    state.invitations.maxSessionsDraft = String(value == null ? '' : value).replace(/[^\d]/g, '').slice(0, 3);
    return state.invitations.maxSessionsDraft;
  }
  function saveMaxSessions(state) {
    const n = Number(state.invitations.maxSessionsDraft);
    if (!Number.isInteger(n) || n < 1 || n > 512) return false;
    state.invitations.maxSessions = String(n);
    state.invitations.settingsExpanded = false;
    state.invitations.revision += 1;
    return true;
  }
  function refreshInvitations(state) {
    state.invitations.revision += 1;
    state.invitations.lastRefresh = new Date().toLocaleTimeString('ru-RU', { hour12: false });
    return true;
  }
  function openNewInvitation(state) {
    state.invitations.editor = { mode: 'new', id: null, name: '', limit: '1', days: '7', role: false, error: '' };
    return true;
  }
  function openEditInvitation(state, id) {
    const row = state.invitations.rows.find((item) => item.id === id);
    if (!row) return false;
    state.invitations.editor = {
      mode: 'edit', id, name: row.hasDetails ? row.name : '', limit: row.hasDetails ? String(row.limit) : '',
      days: '', role: row.role === 'admin', error: ''
    };
    return true;
  }
  function closeEditor(state) {
    state.invitations.editor = null;
    return true;
  }
  function updateEditorField(state, field, value) {
    if (!state.invitations.editor) return false;
    if (field === 'role') state.invitations.editor.role = !!value;
    else if (['name', 'limit', 'days'].includes(field)) state.invitations.editor[field] = String(value);
    return true;
  }
  function saveEditor(state) {
    const editor = state.invitations.editor;
    if (!editor) return false;
    const name = editor.name.trim();
    if (!name) { editor.error = 'Укажите имя устройства или получателя.'; return false; }
    if (editor.mode === 'new') {
      const limit = Number(editor.limit);
      if (!Number.isInteger(limit) || limit < 0 || limit > 512) { editor.error = 'Лимит подключений: целое число 0–512.'; return false; }
      const id = makeInvitationId(state.invitations.nextId++);
      state.invitations.rows.unshift({ id, name, limit, sessions: 0, role: editor.role ? 'admin' : 'user', hasDetails: true, pending: false });
      state.invitations.revision += 1;
    } else {
      const row = state.invitations.rows.find((item) => item.id === editor.id);
      if (!row) { editor.error = 'Приглашение больше не существует.'; return false; }
      const limit = Number(editor.limit);
      if (!Number.isInteger(limit) || limit < 0 || limit > 512) { editor.error = 'Лимит подключений: целое число 0–512.'; return false; }
      row.name = name; row.limit = limit; row.role = editor.role ? 'admin' : 'user';
      state.invitations.revision += 1;
    }
    state.invitations.editor = null;
    return true;
  }
  function setBoundary(state, text) { state.ui.boundary = text || null; return true; }

  M.win1412model = {
    VERSION, COMMIT, WINDOW, ADMIN_TABS, NAV_ITEMS, SCENARIOS, clone, DEMO_EXPIRES_AT,
    createState, normalizeState, pendingInfo, rememberNetwork, discardNetworkDraft, saveWithoutRestart, saveWithoutRestartBlock, resolveTheme, tunnelDerived, windowTitle, hasUnsavedChanges, canSidebarApply,
    serviceStatusText, initialOf, invitationAccess, invitationCount, invitationDisplay, formatInvitationExpiry,
    makeInvitationId, routeProfiles, openedProfileInfo,
    navigate, setServersTab, openInvitations, adminBack, setAdminSection, toggleSettings,
    setMaxSessionsDraft, saveMaxSessions, refreshInvitations, openNewInvitation, openEditInvitation,
    closeEditor, updateEditorField, saveEditor, setBoundary
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
