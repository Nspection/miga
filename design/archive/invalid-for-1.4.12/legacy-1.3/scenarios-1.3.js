/*
 * Synthetic fixtures only. Names, addresses and rule values are test data from
 * reserved documentation ranges (.test / RFC 5737); they are not real servers.
 */
(function (root, factory) {
  const api = factory(root.MigaDesign && root.MigaDesign.engine);
  if (typeof module === 'object' && module.exports) module.exports = api;
  root.MigaDesign = root.MigaDesign || {};
  root.MigaDesign.scenarios = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function (E) {
  'use strict';
  const clone = (value) => JSON.parse(JSON.stringify(value));

  const androidProfiles = () => ([
    { id: 'p-north', name: 'Север · тест', address: '203.0.113.10', firstPort: 443, lastPort: 443, requiresInvitation: false },
    { id: 'p-south', name: 'Юг · тест', address: '198.51.100.20', firstPort: 8443, lastPort: 8443, requiresInvitation: false }
  ]);
  const androidProfilesOne = () => androidProfiles().slice(0, 1);
  const androidSameNameProfiles = () => ([
    { id: 'p-same-a', name: 'Одинаковый · тест', address: '203.0.113.71', firstPort: 443, lastPort: 443, requiresInvitation: false },
    { id: 'p-same-b', name: 'Одинаковый · тест', address: '198.51.100.72', firstPort: 443, lastPort: 443, requiresInvitation: false }
  ]);
  const androidSameNameRules = () => ({
    assignments: { 'org.miga.demo.browser': 'p-same-a' },
    ipv4Rules: [{ id: 'ip-1', profileId: 'p-same-a', expression: '203.0.113.0/24' }],
    domainRules: [{ id: 'domain-1', profileId: 'p-same-b', pattern: '*.example.test' }]
  });
  const androidMixedProfiles = () => androidProfiles().concat([
    { id: 'p-archive', name: 'Архив · без приглашения', address: '192.0.2.33', firstPort: 443, lastPort: 443, requiresInvitation: true }
  ]);
  const androidUnusableProfiles = () => ([
    { id: 'p-old', name: 'Старый сервер · без приглашения', address: '192.0.2.80', firstPort: 443, lastPort: 443, requiresInvitation: true },
    { id: 'p-archive', name: 'Архив · без приглашения', address: '192.0.2.81', firstPort: 443, lastPort: 443, requiresInvitation: true }
  ]);
  const androidOrdinaryRules = () => ({
    assignments: { 'org.miga.demo.browser': 'p-north', 'org.miga.demo.chat': 'p-south' },
    ipv4Rules: [{ id: 'ip-1', profileId: 'p-north', expression: '203.0.113.0/24' }],
    domainRules: [{ id: 'domain-1', profileId: 'p-south', pattern: '*.example.test' }]
  });
  const androidEmptyRules = () => ({ assignments: {}, ipv4Rules: [], domainRules: [] });
  const androidOrdinaryLibrary = () => ({ mode: 'ordinary', enabled: false, lists: [] });
  const androidListsLibrary = () => ({
    mode: 'lists', enabled: true,
    lists: [
      { id: 'list-browser', name: 'Браузер', serverId: 'p-north', enabled: true,
        entries: { apps: ['org.miga.demo.browser'], ipv4: ['203.0.113.0/24'], ipv6: [], domains: ['example.test'] } },
      { id: 'list-chat', name: 'Мессенджер', serverId: 'p-south', enabled: true,
        entries: { apps: ['org.miga.demo.chat'], ipv4: [], ipv6: [], domains: ['*.example.test'] } },
      { id: 'list-draft', name: 'Заготовка', serverId: null, enabled: false,
        entries: { apps: [], ipv4: [], ipv6: [], domains: [] } }
    ]
  });
  const androidFull = (enabled, extra) => Object.assign({ enabled, profileId: 'p-north', strict: false }, extra || {});

  function makeAndroid(spec) {
    const src = Object.assign({}, spec);
    const phase = src.phase || 'IDLE';
    const saved = src.saved ? clone(src.saved) : {
      full: clone(src.full || androidFull(false)),
      rules: clone(src.rules || androidOrdinaryRules()),
      library: clone(src.library || androidOrdinaryLibrary())
    };
    let applied;
    if (src.applied === null) applied = null;
    else if (src.applied !== undefined) applied = clone(src.applied);
    else if (E.ANDROID_ACTIVE.has(phase) || phase === 'STOPPING') {
      applied = { full: clone(saved.full), rules: clone(saved.rules), library: clone(saved.library) };
    } else applied = null;
    const state = E.normalizeAndroidState({
      profiles: src.profiles !== undefined ? src.profiles : androidProfiles(),
      activeProfileId: src.activeProfileId !== undefined ? src.activeProfileId : 'p-north',
      saved, applied, phase,
      themePreference: src.themePreference || 'system',
      systemDark: !!src.systemDark,
      directAvailable: src.directAvailable !== false,
      nextStartOutcome: src.nextStartOutcome || 'success',
      nextModeOutcome: src.nextModeOutcome || 'success',
      nextApplyOutcome: src.nextApplyOutcome || 'success',
      openedProfile: src.openedProfile !== undefined ? src.openedProfile : null,
      legacyChoices: src.legacyChoices || [],
      legacyPending: src.legacyPending || [],
      legacyConfirmed: src.legacyConfirmed || [],
      viewport: src.viewport
    });
    if (phase === 'STOPPING' && !state.applied) {
      state.applied = { full: clone(saved.full), rules: clone(saved.rules), library: clone(saved.library), profiles: clone(state.profiles) };
    }
    return state;
  }

  function androidDraftSpec(extra) {
    const saved = {
      full: androidFull(false),
      rules: androidOrdinaryRules(),
      library: androidOrdinaryLibrary()
    };
    const applied = clone(saved);
    saved.rules.domainRules.push({ id: 'draft-domain-1', profileId: 'p-north', pattern: 'draft-1.example.test' });
    return Object.assign({ phase: 'REPLIED', saved, applied }, extra || {});
  }

  const androidScenarios = [
    {
      id: 'android-connected', platform: 'android', label: 'Работает · 2 профиля · без черновика',
      create: () => makeAndroid({ phase: 'REPLIED' })
    },
    {
      id: 'android-draft', platform: 'android', label: 'Работает · есть черновик правил',
      create: () => makeAndroid(androidDraftSpec())
    },
    {
      id: 'android-opened', platform: 'android', label: 'Открыто другое подключение · основной «Север»',
      create: () => makeAndroid({ phase: 'REPLIED', openedProfile: 'p-south' })
    },
    {
      id: 'android-opened-same-name', platform: 'android', label: 'Одноимённые профили · открыт второй по ID',
      create: () => makeAndroid({
        phase: 'REPLIED', profiles: androidSameNameProfiles(), activeProfileId: 'p-same-a',
        full: { enabled: false, profileId: 'p-same-a', strict: false },
        rules: androidSameNameRules(), openedProfile: 'p-same-b'
      })
    },
    {
      id: 'android-opened-main', platform: 'android', label: 'Открыт основной профиль · надпись скрыта',
      create: () => makeAndroid({ phase: 'REPLIED', openedProfile: 'p-north' })
    },
    {
      id: 'android-opened-missing', platform: 'android', label: 'Открытый ID отсутствует в сохранённых · надпись скрыта',
      create: () => makeAndroid({ phase: 'REPLIED', openedProfile: 'p-removed' })
    },
    {
      id: 'android-opened-draft', platform: 'android', label: 'Открыто другое подключение · черновик сохранён',
      create: () => makeAndroid(androidDraftSpec({ openedProfile: 'p-south' }))
    },
    {
      id: 'android-legacy-choices', platform: 'android', label: 'legacyChoices по двум профилям · подключение прежней версии',
      create: () => makeAndroid({ phase: 'RUNNING', legacyChoices: ['p-north', 'p-south'] })
    },
    {
      id: 'android-mixed-invites', platform: 'android', label: 'Смешанный набор · есть профиль без приглашения miga2',
      create: () => makeAndroid({ phase: 'REPLIED', profiles: androidMixedProfiles() })
    },
    {
      id: 'android-all-invites', platform: 'android', label: 'Все профили без приглашения miga2 · только «Добавить сервер»',
      create: () => makeAndroid({
        phase: 'STOPPED', profiles: androidUnusableProfiles(), activeProfileId: null,
        full: { enabled: false, profileId: null, strict: false }, rules: androidEmptyRules()
      })
    },
    {
      id: 'android-full', platform: 'android', label: 'Полный режим · работает',
      create: () => makeAndroid({ phase: 'REPLIED', full: androidFull(true) })
    },
    {
      id: 'android-empty-draft', platform: 'android', label: 'Работает · пустой черновик · применение запрещено',
      create: () => makeAndroid({
        phase: 'REPLIED',
        rules: androidEmptyRules(),
        applied: { full: androidFull(false), rules: androidOrdinaryRules(), library: androidOrdinaryLibrary() }
      })
    },
    {
      id: 'android-off-draft', platform: 'android', label: 'VPN выключен · черновик применится при запуске',
      create: () => makeAndroid({
        phase: 'STOPPED',
        rules: {
          assignments: { 'org.miga.demo.browser': 'p-north' },
          ipv4Rules: [],
          domainRules: [{ id: 'draft-domain-1', profileId: 'p-north', pattern: 'draft-offline.example.test' }]
        }
      })
    },
    {
      id: 'android-noprofiles', platform: 'android', label: 'Нет профилей · кнопка «Добавить сервер»',
      create: () => makeAndroid({ phase: 'IDLE', profiles: [], rules: androidEmptyRules(), full: { enabled: false, profileId: null, strict: false } })
    },
    {
      id: 'android-single', platform: 'android', label: 'Один профиль · без выбора',
      create: () => makeAndroid({ phase: 'REPLIED', profiles: androidProfilesOne() })
    },
    {
      id: 'android-lists', platform: 'android', label: 'Раздельный режим · маршруты по спискам',
      create: () => makeAndroid({ phase: 'REPLIED', library: androidListsLibrary() })
    },
    {
      id: 'android-connecting', platform: 'android', label: 'Запуск · ожидание (STARTING)',
      create: () => makeAndroid({ phase: 'STARTING', applied: null })
    },
    {
      id: 'android-noresponse', platform: 'android', label: 'VPN запущен · сервер не ответил (NO_RESPONSE)',
      create: () => makeAndroid({ phase: 'NO_RESPONSE' })
    },
    {
      id: 'android-partial', platform: 'android', label: 'Частичный отказ (PARTIAL)',
      create: () => makeAndroid({ phase: 'PARTIAL' })
    },
    {
      id: 'android-busy', platform: 'android', label: 'Сервер занят (BUSY)',
      create: () => makeAndroid({ phase: 'BUSY' })
    },
    {
      id: 'android-retrying', platform: 'android', label: 'Восстановление подключения (RETRYING)',
      create: () => makeAndroid({ phase: 'RETRYING' })
    },
    {
      id: 'android-networklost', platform: 'android', label: 'Нет сети · ожидание (WAITING)',
      create: () => makeAndroid({ phase: 'WAITING' })
    },
    {
      id: 'android-stopping', platform: 'android', label: 'Остановка (STOPPING)',
      create: () => makeAndroid({ phase: 'STOPPING' })
    },
    {
      id: 'android-unavailable', platform: 'android', label: 'Не удалось запустить туннель (UNAVAILABLE)',
      create: () => makeAndroid({ phase: 'UNAVAILABLE', applied: null })
    },
    {
      id: 'android-revoked', platform: 'android', label: 'Разрешение VPN отозвано (REVOKED)',
      create: () => makeAndroid({ phase: 'REVOKED', applied: null })
    },
    {
      id: 'android-apply-error', platform: 'android', label: 'Ошибка применения · черновик сохранён',
      create: () => {
        const state = makeAndroid(androidDraftSpec());
        state.applyError = E.APPLY_FAILED_ANDROID;
        return state;
      }
    },
    {
      id: 'android-legacy', platform: 'android', label: 'LEGACY_REPLY · ответ старого сервера · отдельное состояние',
      create: () => makeAndroid({ phase: 'LEGACY_REPLY' })
    }
  ];

  /* ───────────────────────── Windows fixtures ───────────────────────── */

  const winProfiles = () => ([
    { id: 'w-stockholm', name: 'Стокгольм · тест', address: '203.0.113.41', enabled: true, requiresInvitation: false },
    { id: 'w-helsinki', name: 'Хельсинки · тест', address: '198.51.100.42', enabled: true, requiresInvitation: false }
  ]);
  const winProfilesOne = () => winProfiles().slice(0, 1);
  const winSameNameProfiles = () => ([
    { id: 'w-same-a', name: 'Одинаковый · тест', address: '203.0.113.61', enabled: true, requiresInvitation: false },
    { id: 'w-same-b', name: 'Одинаковый · тест', address: '198.51.100.62', enabled: true, requiresInvitation: false }
  ]);
  const winSameNameRules = () => ({
    'w-same-a': { processes: ['browser.exe'], domains: ['example.test'], ips: ['203.0.113.0/24'] },
    'w-same-b': { processes: ['chat.exe'], domains: ['*.example.test'], ips: ['198.51.100.0/24'] }
  });
  const winRules = () => ({
    'w-stockholm': { processes: ['browser.exe'], domains: ['example.test'], ips: ['203.0.113.0/24'] },
    'w-helsinki': { processes: ['chat.exe'], domains: ['*.example.test'], ips: ['198.51.100.0/24'] }
  });
  const winLibrary = (enabled) => ({ mode: enabled ? 'lists' : 'ordinary', enabled: !!enabled, lists: [] });
  const winLists = () => ({
    mode: 'lists', enabled: true,
    lists: [
      { id: 'wl-browser', name: 'Браузер', serverId: 'w-stockholm', enabled: true,
        entries: { apps: ['browser.exe'], ipv4: ['203.0.113.0/24'], ipv6: [], domains: ['example.test'] } },
      { id: 'wl-chat', name: 'Мессенджер', serverId: 'w-helsinki', enabled: true,
        entries: { apps: ['chat.exe'], ipv4: [], ipv6: [], domains: ['*.example.test'] } }
    ]
  });
  const winConfig = (extra) => Object.assign({
    mode: 'split', fullProfileId: '', primaryProfileId: 'w-stockholm',
    rulesByProfile: winRules(), library: winLibrary(false)
  }, clone(extra || {}));

  function makeWindows(spec) {
    const src = Object.assign({}, spec);
    const effective = src.effective !== undefined ? clone(src.effective) : winConfig();
    const state = E.normalizeWindowsState({
      profiles: src.profiles !== undefined ? src.profiles : winProfiles(),
      effective,
      desired: src.desired !== undefined ? src.desired : clone(effective),
      applied: src.applied === undefined ? (src.serviceStatus === 'stopped' ? null : clone(src.desired || effective)) : src.applied,
      serviceStatus: src.serviceStatus || 'stopped',
      sessionState: src.sessionState !== undefined ? src.sessionState : (src.serviceStatus === 'running' ? 'ready' : null),
      sessionBusy: src.sessionBusy || null,
      compatibilityAction: src.compatibilityAction || null,
      exchangeNeedsReload: !!src.exchangeNeedsReload,
      openedProfileKey: src.openedProfileKey !== undefined ? src.openedProfileKey : null,
      viewport: src.viewport
    });
    if (src.applyError) state.applyError = src.applyError;
    return state;
  }
  function winDraftSpec(extra) {
    const effective = winConfig();
    const desired = clone(effective);
    desired.rulesByProfile['w-stockholm'].domains.push('draft-1.example.test');
    return Object.assign({ serviceStatus: 'running', sessionState: 'ready', effective, desired, applied: clone(effective) }, extra || {});
  }

  const windowsScenarios = [
    {
      id: 'win-connected', platform: 'windows', label: 'Работает · 2 профиля · без черновика',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready' })
    },
    {
      id: 'win-draft', platform: 'windows', label: 'Работает · есть черновик правил',
      create: () => makeWindows(winDraftSpec())
    },
    {
      id: 'win-opened', platform: 'windows', label: 'Открыто другое подключение · основной «Стокгольм»',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready', openedProfileKey: 'vpn:w-helsinki' })
    },
    {
      id: 'win-opened-same-name', platform: 'windows', label: 'Одноимённые профили · открыт второй по ID',
      create: () => makeWindows({
        serviceStatus: 'running', sessionState: 'ready', profiles: winSameNameProfiles(),
        effective: winConfig({ primaryProfileId: 'w-same-a', rulesByProfile: winSameNameRules() }),
        openedProfileKey: 'vpn:w-same-b'
      })
    },
    {
      id: 'win-opened-main', platform: 'windows', label: 'Открыт основной профиль · надпись скрыта',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready', openedProfileKey: 'vpn:w-stockholm' })
    },
    {
      id: 'win-opened-missing', platform: 'windows', label: 'Открытый ID отсутствует в сохранённых · надпись скрыта',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready', openedProfileKey: 'vpn:removed' })
    },
    {
      id: 'win-opened-draft', platform: 'windows', label: 'Открыто другое подключение · черновик сохранён',
      create: () => makeWindows(winDraftSpec({ openedProfileKey: 'vpn:w-helsinki' }))
    },
    {
      id: 'win-full', platform: 'windows', label: 'Полный режим · работает',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready', effective: winConfig({ mode: 'full', fullProfileId: 'w-stockholm' }) })
    },
    {
      id: 'win-apply-error', platform: 'windows', label: 'Ошибка применения · черновик сохранён',
      create: () => makeWindows(winDraftSpec({ applyError: E.APPLY_FAILED_WINDOWS }))
    },
    {
      id: 'win-off', platform: 'windows', label: 'Служба остановлена · 2 профиля',
      create: () => makeWindows({ serviceStatus: 'stopped' })
    },
    {
      id: 'win-off-draft', platform: 'windows', label: 'Остановлена · черновик применится при запуске',
      create: () => {
        const src = winDraftSpec({ serviceStatus: 'stopped', sessionState: null, applied: null });
        return makeWindows(src);
      }
    },
    {
      id: 'win-single', platform: 'windows', label: 'Один профиль · без раскрытия списка',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready', profiles: winProfilesOne(), effective: winConfig({ primaryProfileId: 'w-stockholm' }) })
    },
    {
      id: 'win-noprofiles', platform: 'windows', label: 'Нет профилей · кнопка «Добавить сервер»',
      create: () => makeWindows({ serviceStatus: 'stopped', profiles: [], effective: winConfig({ rulesByProfile: {}, library: winLibrary(false) }) })
    },
    {
      id: 'win-connecting', platform: 'windows', label: 'Служба работает · ожидаем ответ сервера',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'connecting' })
    },
    {
      id: 'win-recovering', platform: 'windows', label: 'Служба работает · восстановление сессии',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'recovering' })
    },
    {
      id: 'win-unavailable', platform: 'windows', label: 'Служба работает · сервер не подтвердил сессию',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'unavailable' })
    },
    {
      id: 'win-partial', platform: 'windows', label: 'Служба работает · часть маршрутов недоступна',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'partial' })
    },
    {
      id: 'win-session-error', platform: 'windows', label: 'Служба работает · не удалось проверить сессию',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'error' })
    },
    {
      id: 'win-busy', platform: 'windows', label: 'Служба работает · сервер занят · повтор через 30 с',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'unavailable', sessionBusy: { reason: 'server_busy', retryAfterSeconds: 30 } })
    },
    {
      id: 'win-start-pending', platform: 'windows', label: 'Служба запускается…',
      create: () => makeWindows({ serviceStatus: 'startPending', sessionState: null, applied: null })
    },
    {
      id: 'win-stop-pending', platform: 'windows', label: 'Служба останавливается…',
      create: () => makeWindows({ serviceStatus: 'stopPending', sessionState: 'ready' })
    },
    {
      id: 'win-lists', platform: 'windows', label: 'Раздельный режим · маршруты по спискам',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'ready', effective: winConfig({ library: winLists() }) })
    },
    {
      id: 'win-compat', platform: 'windows', label: 'Нужен совместимый вход',
      create: () => makeWindows({ serviceStatus: 'running', sessionState: 'unavailable', compatibilityAction: 'reset_challenge' })
    }
  ];

  const all = [...androidScenarios, ...windowsScenarios];
  const byId = Object.fromEntries(all.map((scenario) => [scenario.id, scenario]));
  return {
    all, android: androidScenarios, windows: windowsScenarios, byId,
    forPlatform: (platform) => platform === 'android' ? androidScenarios : windowsScenarios,
    create: (id) => {
      const scenario = byId[id];
      if (!scenario) throw new Error(`Unknown scenario: ${id}`);
      return scenario.create();
    }
  };
});
