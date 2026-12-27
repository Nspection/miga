/* MIGA Android 1.4.12 (43) — synthetic state, seeded only with documentation/example data.
   Source revision: Git SHA 123449bf484955bc2822dc11f1d0885632a1b7a5 (MIGA-31 and MIGA-32).
   No code here performs network, VPN, SSH, filesystem or Android operations. */
(function (global) {
  'use strict';
  const M = global.Miga = global.Miga || {};
  const SHA = '123449bf484955bc2822dc11f1d0885632a1b7a5';
  const PREVIOUS_SHA = 'a798eaf380bdcc0e55e0cd79db9e68289099a0fa';
  const VERSION = '1.4.12';
  const VERSION_CODE = 43;
  const clone = (value) => JSON.parse(JSON.stringify(value));
  const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
  const nowSec = () => Math.floor(Date.now() / 1000);
  const pad2 = (n) => String(n).padStart(2, '0');
  const uuid = (suffix) => '10000000-0000-4000-8000-' + String(suffix).padStart(12, '0');
  const rand = (prefix) => prefix + '-' + Math.random().toString(16).slice(2, 10);
  const esc = (value) => String(value == null ? '' : value).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const stripTrail = (v) => String(v || '').trim().replace(/\/+$/, '');

  const P = {
    fin: uuid(101), ger: uuid(102), nl: uuid(103), mig: uuid(104), hidden: uuid(105),
  };
  const L = { messenger: uuid(201), work: uuid(202), safety: uuid(203), social: uuid(204) };
  const DEFAULT_RULE_SOURCE = 'https://45.90.16.221';
  const OFFICIAL_UPDATE_ORIGIN = 'https://45.90.16.221';

  const APP_CATALOG = [
    ['com.example.messenger', 'Гонец'], ['com.example.mail', 'Полярная почта'], ['com.example.maps', 'Меридиан'],
    ['com.example.bank', 'Северный банк'], ['com.example.notes', 'Заметки'], ['com.example.browser', 'Вектор'],
    ['com.example.weather', 'Прогноз'], ['com.example.music', 'Волна'], ['com.example.video', 'Экран'],
    ['com.example.files', 'Проводник'], ['com.example.notes.pro', 'Заметки Про'], ['org.example.reader', 'Библиотека'],
    ['org.example.photo', 'Галерея'], ['org.example.calendar', 'Календарь'], ['org.example.shopping', 'Корзина'],
    ['org.example.travel', 'Маршрут'], ['org.example.chat', 'Диалог'], ['org.example.docs', 'Документы'],
    ['org.example.radio', 'Радио'], ['org.example.translate', 'Переводчик'], ['org.example.recipes', 'Рецепты'],
    ['org.example.sport', 'Спорт'], ['org.example.podcasts', 'Подкасты'], ['org.example.clock', 'Часы']
  ];

  const FILE_SAMPLES = {
    import: [
      { name: 'miga-user-friend.miga', subtitle: 'Пакет пользователя · 3 КБ', kind: 'package', valid: true },
      { name: 'miga-user-windows.miga', subtitle: 'Пакет Windows · тема и маршруты', kind: 'package-windows', valid: true },
      { name: 'damaged.miga', subtitle: 'Повреждённый файл · 1 КБ', kind: 'bad', valid: false },
      { name: 'miga-invite-new.miga', subtitle: 'Приглашение · Швеция', kind: 'invite-new', valid: true, value: 'miga2:demo-sweden-2026' }
    ],
    invite: [
      { name: 'miga-invite-finland.miga', subtitle: 'Приглашение VPN · Финляндия', kind: 'invite', valid: true, value: 'miga2:demo-finland-2026' },
      { name: 'miga-invite-new.miga', subtitle: 'Новое приглашение · Швеция', kind: 'invite-new', valid: true, value: 'miga2:demo-sweden-2026' },
      { name: 'miga-admin-onetime.miga', subtitle: 'Одноразовое приглашение администратора', kind: 'invite-admin', valid: true, value: 'miga3:claim-demo-admin-2026' },
      { name: 'miga-bad.miga', subtitle: 'Не является приглашением', kind: 'bad', valid: false }
    ],
    qrImage: [
      { name: 'miga-qr-finland.png', subtitle: 'Изображение QR · 600×600', kind: 'qr-invite', valid: true, value: 'miga2:demo-finland-2026' },
      { name: 'miga-qr-bad.png', subtitle: 'На изображении нет QR MIGA', kind: 'bad', valid: false }
    ],
    ports: [
      { name: 'miga-control-ports.miga-ports', subtitle: 'Подписанное обновление портов · пример', kind: 'ports', valid: true },
      { name: 'old-ports.txt', subtitle: 'Текст · не подходит', kind: 'bad', valid: false }
    ],
    manifest: [
      { name: 'manifest.json', subtitle: 'Подписанный манифест 1.4.13 · qa', kind: 'manifest', valid: true },
      { name: 'manifest-bad.json', subtitle: 'Подпись не подтверждена', kind: 'manifest-bad', valid: true }
    ],
    apk: [
      { name: 'miga-1.4.13-qa.apk', subtitle: 'APK · 25 МБ · тот же ключ', kind: 'apk', valid: true },
      { name: 'miga-other-signer.apk', subtitle: 'APK · другой ключ подписи', kind: 'apk-other', valid: true }
    ]
  };

  const catalogItems = [];
  const catalogNames = ['Мессенджеры и звонки', 'Рабочие сайты', 'Безопасность сети', 'Социальные сети', 'Видео и музыка', 'Банки и платежи', 'Карты и навигация', 'Почта и документы', 'Покупки', 'Путешествия', 'Новости', 'Облачные диски', 'Игры', 'Образование', 'Здоровье', 'Умный дом', 'Фото и видео', 'Разработка', 'Книги и аудио', 'Спорт', 'Погода', 'Рецепты', 'Подкасты', 'Родительский контроль', 'Торренты', 'VPN и прокси', 'Мессенджеры · тест', 'Новости · тест', 'Работа · резерв', 'Дети · белый список', 'Медиа · регион', 'Соцсети · резерв', 'Банки · резерв', 'Покупки · резерв', 'Игры · резерв', 'Учёба', 'Путешествия · карты', 'Дом', 'Кино', 'Музыка'];
  catalogNames.forEach((name, index) => {
    const id = 5001 + index;
    const apps = index % 3 === 0 ? ['com.example.messenger', 'org.example.chat', 'com.example.mail'] : index % 3 === 1 ? ['com.example.browser', 'com.example.notes'] : [];
    const domains = index % 2 === 0 ? ['example.org', '*.example.net'] : ['docs.example.test', '*.example.test'];
    const ips = index % 4 === 0 ? ['192.0.2.0/24'] : [];
    catalogItems.push({ id, name, author: index % 2 ? 'Nspection · сообщество' : 'MIGA · редакция', platformLabel: 'Android · Windows', version: 1 + (index % 5), apps, domains, ips, source: DEFAULT_RULE_SOURCE });
  });
  // The first two seeded lists mirror the built-in library so their catalog update is
  // a clean version bump; later entries remain varied for search, diff and pagination tests.
  Object.assign(catalogItems[1], { name: 'Рабочие сайты', version: 2, apps: ['com.example.browser', 'org.example.docs'], domains: ['example.org', '*.example.net'], ips: [] });

  const DEMO_PACKAGE = {
    schema: 'miga-user/1', legacy: false, platform: 'android',
    settings: { theme: 'dark' },
    servers: [
      { id: 's-im-1', name: 'Швеция · Стокгольм', host: '203.0.113.80', invitation: 'miga2:demo-sweden-2026', apps: ['com.example.messenger', 'org.example.chat'], domains: [], ips: [], routesOnly: false, first: 23000, last: 23020 },
      { id: 's-im-2', name: 'Чехия · Прага', host: '198.51.100.90', invitation: 'miga2:demo-prague-2026', apps: ['com.example.maps'], domains: ['travel.example.test'], ips: [], routesOnly: false, first: 24000, last: 24020 }
    ],
    routing: { full: false, primary: 's-im-1' },
    rules: [{ server: 's-im-1', type: 'app', value: 'com.example.messenger' }, { server: 's-im-1', type: 'domain', value: 'example.org' }, { server: 's-im-2', type: 'ip', value: '192.0.2.0/24' }]
  };

  function baseSettings() {
    const settings = {
      schemaVersion: 11,
      profiles: [
        { id: P.fin, name: 'Финляндия · Хельсинки', address: '198.51.100.10', firstPort: 20000, lastPort: 20020, secretRef: uuid(301), requiresInvitation: false, enabled: true, hiddenFromRoutes: false },
        { id: P.ger, name: 'Германия · Франкфурт', address: '203.0.113.24', firstPort: 21000, lastPort: 21020, secretRef: uuid(302), requiresInvitation: false, enabled: true, hiddenFromRoutes: false },
        { id: P.nl, name: 'Нидерланды · Амстердам', address: '192.0.2.44', firstPort: 22000, lastPort: 22020, secretRef: uuid(303), requiresInvitation: false, enabled: false, hiddenFromRoutes: false },
        { id: P.hidden, name: 'Финляндия · администрирование', address: '198.51.100.10', firstPort: 20000, lastPort: 20020, secretRef: uuid(304), requiresInvitation: false, enabled: false, hiddenFromRoutes: true }
      ],
      activeProfileId: P.fin,
      assignments: { 'com.example.mail': P.fin, 'com.example.maps': P.fin, 'com.example.notes': P.ger },
      dnsProfileId: P.fin,
      captureMode: 'ASSIGNED_APPS',
      ipv4Rules: [{ id: uuid(401), profileId: P.ger, expression: '203.0.113.128/25' }],
      domainRules: [{ id: uuid(402), profileId: P.fin, pattern: 'docs.example.test' }],
      full: { enabled: false, profileId: P.fin, strict: false },
      library: {
        lists: [
          { id: L.messenger, name: 'Мессенджеры', apps: ['com.example.messenger', 'org.example.chat'], domains: [], ips: [], source: '', remoteId: 0, version: 0 },
          { id: L.work, name: 'Рабочие сайты', apps: ['com.example.browser', 'org.example.docs'], domains: ['example.org', '*.example.net'], ips: [], source: DEFAULT_RULE_SOURCE, remoteId: 5002, version: 1 },
          { id: L.safety, name: 'Безопасность сети', apps: [], domains: [], ips: ['192.0.2.0/24'], source: '', remoteId: 0, version: 0 }
        ],
        assignments: { [P.fin]: { [L.messenger]: true }, [P.ger]: { [L.work]: true } },
        muted: [], mode: null, seeded: true, dormantIpv6: {}, unboundEnabled: [], ordinary: { assignments: {}, ipv4: [], domains: [] }
      },
      protocolLimit: 'Automatic'
    };
    return settings;
  }

  function emptySettings() {
    return { schemaVersion: 11, profiles: [], activeProfileId: null, assignments: {}, dnsProfileId: null, captureMode: 'ASSIGNED_APPS', ipv4Rules: [], domainRules: [], full: { enabled: false, profileId: null, strict: false }, library: { lists: [], assignments: {}, muted: [], mode: null, seeded: false, dormantIpv6: {}, unboundEnabled: [], ordinary: { assignments: {}, ipv4: [], domains: [] } }, protocolLimit: 'Automatic' };
  }

  function idleStatus() {
    return {
      phase: 'IDLE', message: 'VPN выключен', readyCount: 0, servers: {},
      stats: { sent: 0, received: 0, outboundDelay: { samples: 0, maxNanos: 0, over50Millis: 0 }, inboundDelay: { samples: 0, maxNanos: 0, over50Millis: 0 }, malformed: 0, fragments: 0, unknownEndpoint: 0, unknownFlow: 0, oversized: 0, encodeDrops: 0 },
      inputDrops: { malformed: 0, oversized: 0, queue: 0 }, unknownOwnerDrops: 0, direct: { sent: 0, received: 0, unavailable: 0, queueDrops: 0, rejectedReplies: 0, ambiguousOwner: 0, serverUnavailable: 0 }, directState: null,
      dns: { pending: 0, completed: 0, timeouts: 0, auxiliary: 0, malformed: 0, stale: 0, active: 0, expired: 0, ambiguous: 0, limits: 0 }
    };
  }

  function activeStatus(phase) {
    const s = idleStatus();
    s.phase = phase || 'REPLIED';
    s.message = phase === 'REPLIED' ? 'Ответ сервера подтверждён' : phase === 'RUNNING' ? 'Локальный VPN запущен' : phase === 'NO_RESPONSE' ? 'Нет ответа на отправленный трафик' : 'Локальный VPN запущен';
    s.readyCount = 2;
    s.stats = { sent: 18432, received: 17291, outboundDelay: { samples: 18432, maxNanos: 31400000, over50Millis: 0 }, inboundDelay: { samples: 17291, maxNanos: 46800000, over50Millis: 0 }, malformed: 2, fragments: 0, unknownEndpoint: 3, unknownFlow: 1, oversized: 0, encodeDrops: 0 };
    s.inputDrops = { malformed: 1, oversized: 0, queue: 0 }; s.unknownOwnerDrops = 1;
    s.direct = { sent: 2290, received: 2144, unavailable: 0, queueDrops: 0, rejectedReplies: 1, ambiguousOwner: 0, serverUnavailable: 0 }; s.directState = 'RUNNING';
    s.dns = { pending: 1, completed: 184, timeouts: 0, auxiliary: 4, malformed: 0, stale: 1, active: 2, expired: 7, ambiguous: 0, limits: 0 };
    s.servers = {
      [P.fin]: { state: 'RUNNING', revision: 30, stats: { sent: 10322, received: 9980, lastReplyMillis: Date.now() - 600 }, noResponse: false, refusalReason: 0, retryAfterMs: 0 },
      [P.ger]: { state: 'RUNNING', revision: 30, stats: { sent: 8110, received: 7311, lastReplyMillis: Date.now() - 700 }, noResponse: false, refusalReason: 0, retryAfterMs: 0 }
    };
    return s;
  }

  function releaseA() {
    return { versionName: '1.4.13', versionCode: 44, size: 26214400, date: nowSec() + 3 * 86400, notesRu: 'Исправлена прокрутка длинных списков, уточнён диалог конфликтов и обновлена проверка источника обновлений.', channel: 'qa', artifactReady: false };
  }

  function freshAdmins(cardId) {
    const now = nowSec();
    const isFin = cardId === 'card-fin';
    return {
      clients: [
        { id: 'cl-own-7f91a20c', name: isFin ? 'Владелец · это устройство' : 'Владелец · резервное устройство', role: 'admin', limit: 1, sessions: 1, expires_at: 0, one_time: false, revision: 3 },
        { id: 'cl-phone-2ad9c40e', name: 'Анна · телефон', role: 'user', limit: 3, sessions: 1, expires_at: now + 6 * 86400, one_time: false, revision: 2 },
        { id: 'cl-work-b81e33d1', name: 'Рабочий ноутбук', role: 'user', limit: 0, sessions: 1, expires_at: now + 20 * 86400, one_time: false, revision: 4 },
        { id: 'cl-claim-09bd4c11', name: 'Новый администратор · ожидает', role: 'admin', limit: 1, sessions: 0, expires_at: now + 86400, one_time: true, revision: 1 }
      ],
      sessions: [
        { id: 'ss-7bd1aae2', client_id: 'cl-own-7f91a20c', state: 'active', protocol: 'v3 · QUIC' },
        { id: 'ss-41cc12a0', client_id: 'cl-phone-2ad9c40e', state: 'active', protocol: 'v3 · QUIC' },
        { id: 'ss-98d2a72b', client_id: 'cl-work-b81e33d1', state: 'waiting', protocol: 'v2.2' }
      ],
      server: { version: '1.4.4', sessions: 2, maxSessions: 32, running: true, instance_id: 'inst-7d91a0c2' },
      settings: { dns_server: '1.1.1.1', log_level: 'info', max_sessions: 32, revision: 5 },
      control_ports: { control_ports: [41000, 41003], pending_id: null, package_id: null, revision: 2 },
      vpn: { paused: false, version: isFin ? '1.4.4' : '1.4.1', sessions: isFin ? 1 : 2 },
      last_vpn_update: null,
      clientsLoaded: true
    };
  }

  function freshSite() {
    return {
      configured: true, enabled: true, compatible: true, ready: true,
      origin: 'https://files.example.org', domain: 'https://files.example.org',
      lightSite: false, mode: 'full', channel: 'qa', chosenChannel: 'qa', publishedChannel: 'qa',
      revision: '2.4.0', siteRevision: '2.5.0', portalSchema: 3, existingLogin: 'owner',
      source: 'github', sourceFolder: false,
      published: { release: '1.4.12', sequence: 42, windows: '1.4.12.0', android: '1.4.12' },
      updateCheck: { state: 'UP_TO_DATE', available: false, latest: null, errorCode: null, busy: false },
      checked: 'сегодня, 12:20', lastError: '',
      links: { siteUrl: 'https://files.example.org', loginUrl: 'https://files.example.org/?p=login', updateUrl: 'https://files.example.org/update/qa/v2/manifest.json' },
      panel: { statusText: 'Сайт работает', https: { state: 'ready', text: 'HTTPS подтверждён · сертификат действителен', canEnable: true } },
      log: '[12:20] site: публикация 1.4.12 активна\n[12:20] sync: зеркало обновлено',
      report: null, checkedAt: nowSec() - 3600,
      pendingSync: null, ownerPassword: null, ownerWasReset: false
    };
  }

  function makeBase() {
    const settings = baseSettings();
    const now = nowSec();
    const cards = [
      { id: 'card-fin', name: 'Хельсинки · владелец', address: '198.51.100.10', identity: { host: '198.51.100.10', publicKey: 'demo-fin-public-key' }, profileIds: [P.fin, P.hidden], grantIds: [P.hidden], ssh: [{ id: 'ssh-fin-1', name: 'Хельсинки · SSH', user: 'root', host: '198.51.100.10', port: 22, pin: 'SHA256:4f8c2b7da9e1301b', verified: true, connected: true, passwordSaved: false }], route: 'ssh', connected: true, serviceActive: true, serviceVersion: '1.4.4', ready: true, supportsBundle: true, hasKit: true, removed: false, hostChanged: null, serviceStopped: false, legacy: false, capabilities: { ports: true, udpPort: true, udpReport: true, adminClaim: true, expiry: true, vpnControl: true, vpnUpdate: true, restart: true, siteStatus: true, siteTransfer: true, removalPreview: true, removalReceipt: true }, site: freshSite() },
      { id: 'card-ger', name: 'Франкфурт · VPN-доступ', address: '203.0.113.24', identity: { host: '203.0.113.24', publicKey: 'demo-ger-public-key' }, profileIds: [P.ger], grantIds: [P.ger], ssh: [], route: null, connected: false, serviceActive: true, serviceVersion: '1.4.4', ready: true, supportsBundle: true, hasKit: true, removed: false, hostChanged: null, serviceStopped: false, legacy: false, capabilities: { ports: false, udpPort: false, udpReport: false, adminClaim: false, expiry: true, vpnControl: false, vpnUpdate: false, restart: false, siteStatus: false, siteTransfer: false, removalPreview: false, removalReceipt: false }, site: { ...freshSite(), configured: false, enabled: false, compatible: false, origin: 'https://', domain: 'https://', links: {}, published: null, revision: '2.4.0', existingLogin: '', log: 'Сайт не настроен.' } },
      { id: 'card-sg', name: 'Сингапур · резерв', address: '203.0.113.55', identity: null, profileIds: [], grantIds: [], ssh: [{ id: 'ssh-sg-1', name: 'Сингапур · SSH', user: 'root', host: '203.0.113.55', port: 22, pin: '', verified: false, connected: false, passwordSaved: false }], route: null, connected: false, serviceActive: false, serviceVersion: '', ready: false, supportsBundle: true, hasKit: true, removed: false, hostChanged: null, serviceStopped: false, legacy: false, capabilities: {}, site: { ...freshSite(), configured: false, enabled: false, compatible: false, origin: 'https://', domain: 'https://', links: {}, published: null, existingLogin: '', log: 'Сайт не настроен.' } }
    ];
    const admins = { 'card-fin': freshAdmins('card-fin'), 'card-ger': freshAdmins('card-ger'), 'card-sg': freshAdmins('card-sg') };
    return {
      meta: { schema: 1, scenario: 'work', sha: SHA, version: VERSION, versionCode: VERSION_CODE },
      theme: { choice: 'system', systemDark: false, palette: 'brand' },
      settings, appliedSettings: clone(settings),
      catalog: { apps: APP_CATALOG.map(([name, label]) => [name, label]), sharedUid: { 'com.example.notes': 10117, 'com.example.notes.pro': 10117 }, loading: false, error: false, forceError: false },
      ruleSource: DEFAULT_RULE_SOURCE,
      cards,
      admins,
      update: { stage: 'NO_UPDATE', installedVersionName: VERSION, release: null, releaseDate: 0, downloaded: 0, total: 0, errorCode: null, failurePhase: null, busy: false, localSource: false, sourceBusy: false, artifactReady: false, successVersionName: null, tunnelWasActive: false, revokedWarning: null, pausedWarning: null, checkId: 1, checkOrigin: null, dismissed: false, offerShown: false, needsPermission: false, fallbackManifestAvailable: false, localManifestName: null, localApkName: null, installPermissionGranted: false },
      updateSource: { current: { origin: OFFICIAL_UPDATE_ORIGIN, isOfficial: true, host: new URL(OFFICIAL_UPDATE_ORIGIN).hostname, kindText: 'Источник по умолчанию.', manifestUrl: OFFICIAL_UPDATE_ORIGIN + '/update/qa/v2/manifest.json', channel: 'qa' }, last: { at: now - 7200, outcome: 'up_to_date', version: VERSION, origin: OFFICIAL_UPDATE_ORIGIN } },
      status: idleStatus(),
      journal: { level: 'ERRORS', warmup: { count: 1, size: 1000, fill: 0, pauseMs: 150, content: 0 }, lines: [] },
      prefs: { vpnPermission: null, hideDisabled: false },
      flags: {
        directAvailable: true, applyErrorSim: false, externalOpenFail: false, systemDark: false,
        administrationUnavailable: false, administrationWriteFail: false, invitationUnknownOnce: false,
        invitationProofConfirmed: false, invitationRecordUnavailable: false, invitationSaveFail: false, metadataSaveFail: false,
        updateCheckFail: false, updateNeedPermission: false, updateVerifyFail: false, updateSignerFail: false, updateInstallFail: false, allowLocalSource: false, ruleSaveFail: false, cameraUnavailable: false,
        siteOwnerFailOnce: false, siteOwnerTaken: false, siteOwnerDenyOnce: false,
        siteSyncUnknownOnce: false, siteSyncBusyOnce: false, siteSyncFailOnce: false, siteSyncNotStartedOnce: false,
        siteRecoverError: false, siteRecoverBusyOnce: false, siteRecoverUnknownOnce: false, siteRecoverFailOnce: false, siteRecoverNotStartedOnce: false,
        vpsOutcomeUnknownOnce: false, vpsOutcomeBusyOnce: false, vpsOutcomeFailedOnce: false, vpsOutcomeNotStartedOnce: false,
        vpsRecoverError: false, vpsRecoverBusyOnce: false, vpsRecoverUnknownOnce: false, vpsRecoverFailOnce: false, vpsRecoverNotStartedOnce: false,
        vpsOutcomeCandidateFailedOnce: false,
        serverErrorNext: '', updateErrorNext: '', updateStageErrorNext: ''
      },
      lifecycle: {},
      siteTmp: {},
      routingFault: null,
      routingPresent: true,
      autoRestoreFailure: null,
      otherVpnActive: false
    };
  }

  function scenario(id) {
    const base = makeBase();
    let ui = {};
    base.meta.scenario = id;
    const settings = base.settings;
    const pFin = settings.profiles.find((p) => p.id === P.fin);
    const pGer = settings.profiles.find((p) => p.id === P.ger);
    const pNl = settings.profiles.find((p) => p.id === P.nl);

    if (id === 'clean') {
      base.settings = emptySettings(); base.appliedSettings = clone(base.settings); base.cards = []; base.admins = {};
      base.updateSource.last = { ...base.updateSource.last, outcome: 'failed', code: 'SOURCE_UNREACHABLE' };
      base.update.stage = 'FAILED'; base.update.failurePhase = 'CHECK'; base.update.errorCode = 'SOURCE_UNREACHABLE';
    } else if (id === 'migration') {
      settings.profiles.push({ id: P.mig, name: 'Перенесённый сервер', address: '198.51.100.77', firstPort: 25000, lastPort: 25020, secretRef: uuid(305), requiresInvitation: true, enabled: true, hiddenFromRoutes: false });
      settings.assignments['org.example.chat'] = P.mig;
      settings.domainRules.push({ id: uuid(403), profileId: P.mig, pattern: 'old.example.test' });
      settings.activeProfileId = P.mig; settings.full.profileId = P.mig;
      base.appliedSettings = clone(settings);
    } else if (id === 'full') {
      settings.full.enabled = true; settings.full.strict = true; settings.full.profileId = P.fin;
      base.appliedSettings = clone(settings);
      base.status = activeStatus('REPLIED');
    } else if (id === 'conflict') {
      pNl.enabled = true;
      settings.library.lists.push({ id: L.social, name: 'Соцсети и почта', apps: ['com.example.mail', 'com.example.notes'], domains: [], ips: [], source: '', remoteId: 0, version: 0 });
      settings.library.assignments[P.nl] = { [L.social]: true };
      base.appliedSettings = clone(settings);
      ui = { page: 'routes', manualOpen: false };
    } else if (id === 'routing-lists-empty') {
      settings.library.lists = [];
      settings.library.assignments = {};
      settings.library.muted = [];
      settings.library.mode = null;
      base.appliedSettings = clone(settings);
      ui = { page: 'routes', manualOpen: false };
    } else if (id === 'routing-lists-conflict') {
      const overlapId = uuid(9917);
      settings.library.lists.push({ id: overlapId, name: 'Пересечение списков', apps: ['com.example.messenger'], domains: [], ips: [], source: '', remoteId: 0, version: 0 });
      settings.library.assignments[P.ger] = { ...(settings.library.assignments[P.ger] || {}), [overlapId]: true };
      base.appliedSettings = clone(settings);
      ui = { page: 'routes', manualOpen: false };
    } else if (id === 'routing-unavailable' || id === 'routing-unavailable-one' || id === 'routing-unavailable-empty') {
      const originalLibrary = clone(settings.library);
      base.routingFault = { raw: 'AAAAAg==', reason: 'corrupt', originalLibrary };
      settings.library = { lists: [], assignments: {}, muted: [], mode: null, seeded: false, dormantIpv6: {}, unboundEnabled: [], ordinary: { assignments: {}, ipv4: [], domains: [] } };
      if (id === 'routing-unavailable-one') {
        const keep = P.fin;
        settings.profiles = settings.profiles.filter((p) => p.id === keep);
        settings.assignments = Object.fromEntries(Object.entries(settings.assignments).filter(([, v]) => v === keep));
        settings.ipv4Rules = settings.ipv4Rules.filter((r) => r.profileId === keep);
        settings.domainRules = settings.domainRules.filter((r) => r.profileId === keep);
        settings.activeProfileId = keep; settings.full.profileId = keep; settings.dnsProfileId = null;
        base.cards = []; base.admins = {};
      } else if (id === 'routing-unavailable-empty') {
        settings.profiles = []; settings.assignments = {}; settings.ipv4Rules = []; settings.domainRules = [];
        settings.activeProfileId = null; settings.full.profileId = null; settings.dnsProfileId = null;
        base.cards = []; base.admins = {};
      }
      base.appliedSettings = clone(settings);
      ui = { page: 'routes', manualOpen: false };
    } else if (id === 'routing-ip-domain-conflict') {
      const add = (uuidValue, name, owner, fields) => {
        const list = { id: uuid(uuidValue), name, apps: [], domains: [], ips: [], source: '', remoteId: 0, version: 0, ...fields };
        settings.library.lists.push(list);
        settings.library.assignments[owner] = { ...(settings.library.assignments[owner] || {}), [list.id]: true };
      };
      add(9918, 'IP A', P.fin, { ips: ['198.18.0.0/24'] });
      add(9919, 'IP B', P.ger, { ips: ['198.18.0.128/25'] });
      add(9920, 'Domain A', P.fin, { domains: ['*.openai.com'] });
      add(9921, 'Domain B', P.ger, { domains: ['chat.openai.com'] });
      base.appliedSettings = clone(settings);
      ui = { page: 'routes', manualOpen: false };
    } else if (id === 'routing-legacy-flat') {
      settings.library = { lists: [], assignments: {}, muted: [], mode: null, seeded: false, dormantIpv6: {}, unboundEnabled: [], ordinary: { assignments: {}, ipv4: [], domains: [] } };
      base.routingPresent = false;
      base.appliedSettings = clone(settings);
      ui = { page: 'routes', manualOpen: false };
    } else if (id === 'tunnel') {
      base.status = activeStatus('REPLIED');
      base.journal.lines = ['2026-12-18T09:40:11Z  PREPARING', '2026-12-18T09:40:12Z  STARTING', '2026-12-18T09:40:13Z  RUNNING', '2026-12-18T09:40:14Z  REPLIED'];
    } else if (id === 'servers-errors') {
      base.status = idleStatus();
      base.status.phase = 'BUSY'; base.status.message = 'Сервер занят: достигнут лимит сеансов';
      base.status.servers = { [P.fin]: { state: 'RUNNING', revision: 30, stats: { sent: 210, received: 190, lastReplyMillis: Date.now() - 2000 }, noResponse: false, refusalReason: 0, retryAfterMs: 0 }, [P.ger]: { state: 'RETRYING', revision: 30, stats: { sent: 40, received: 0, lastReplyMillis: 0 }, noResponse: true, refusalReason: 1, retryAfterMs: 9000 }, [P.nl]: { state: 'CONNECTING', revision: 30, stats: { sent: 0, received: 0, lastReplyMillis: 0 }, noResponse: false, refusalReason: 2, retryAfterMs: 26000 } };
      ui = { page: 'servers' };
    } else if (id === 'admin' || id === 'admin-server' || id === 'site') {
      const c = base.cards[0];
      c.ssh[0].connected = true; c.connected = true; c.route = 'ssh';
      ui = { page: 'vps', sshVpsId: c.id };
      if (id === 'admin-server') ui.adminScreen = true;
      if (id === 'site') ui.siteOpen = true;
    } else if (id === 'admin-miga') {
      base.cards[1].route = 'miga'; base.cards[1].connected = true;
      ui = { page: 'vps', sshVpsId: 'card-ger' };
    } else if (id === 'updates') {
      const r = releaseA();
      base.update.stage = 'AVAILABLE'; base.update.release = r; base.update.releaseDate = r.date; base.update.total = r.size; base.update.checkId = 2; base.update.checkOrigin = base.updateSource.current.origin;
      base.updateSource.last = { at: nowSec() - 30, outcome: 'available', version: '1.4.13', origin: base.updateSource.current.origin };
      ui = { page: 'updates' };
    } else if (id === 'update-download') {
      const r = releaseA(); r.artifactReady = false;
      base.update.stage = 'DOWNLOADING'; base.update.release = r; base.update.releaseDate = r.date; base.update.downloaded = 9 * 1024 * 1024 + 320000; base.update.total = r.size;
      ui = { page: 'updates' };
    } else if (id === 'update-permission') {
      const r = releaseA(); r.artifactReady = true;
      base.update.stage = 'NEEDS_PERMISSION'; base.update.release = r; base.update.releaseDate = r.date; base.update.total = r.size; base.update.needsPermission = true;
      ui = { page: 'updates' };
    } else if (id === 'update-cached') {
      const r = releaseA();
      base.update.stage = 'AVAILABLE'; base.update.release = r; base.update.releaseDate = r.date; base.update.total = r.size; base.update.artifactReady = true;
      ui = { page: 'updates' };
    } else if (id === 'update-error') {
      base.update.stage = 'FAILED'; base.update.failurePhase = 'CHECK'; base.update.errorCode = 'TLS'; base.update.release = null;
      ui = { page: 'updates' };
    } else if (id === 'update-success') {
      base.update.stage = 'SUCCEEDED'; base.update.successVersionName = '1.4.13'; base.update.tunnelWasActive = true; base.update.installedVersionName = '1.4.13';
      ui = { page: 'updates' };
    } else if (id === 'routing-manual') {
      ui = { page: 'routes', manualOpen: true, routeProfile: P.fin, routeProfileChosen: true, advanced: false };
    } else if (id === 'routing-advanced') {
      ui = { page: 'routes', manualOpen: true, routeProfile: P.fin, routeProfileChosen: true, advanced: true };
    } else if (id === 'rule-editor') {
      ui = { page: 'routes', manualOpen: false, openRuleEditor: L.work };
    } else if (id === 'catalog') {
      ui = { page: 'routes', manualOpen: false, openCatalog: true };
    } else if (id === 'transfer') {
      ui = { page: 'transfer' };
    } else if (id === 'updates-source') {
      ui = { page: 'updateSource' };
    } else if (id === 'diagnostics') {
      base.status = activeStatus('REPLIED'); base.status.phase = 'NO_RESPONSE'; base.status.message = 'Нет ответа на отправленный трафик'; base.status.servers[P.ger].noResponse = true;
      ui = { page: 'diagnostics' };
    } else if (id === 'settings') {
      ui = { page: 'settings', connectionDetails: true };
    } else if (id === 'about') {
      ui = { page: 'about' };
    } else if (id === 'tools') {
      base.flags.directAvailable = false;
      ui = { page: 'routes', manualOpen: false };
    }
    else if (id === 'site-first') {
      const c = base.cards[0];
      c.site = { ...freshSite(), configured: false, enabled: false, compatible: true, origin: 'https://', domain: 'https://', links: {}, published: null, existingLogin: '', log: 'Сайт не настроен.', checked: '', updateCheck: { state: 'IDLE', available: false, latest: null, errorCode: null, busy: false }, panel: { statusText: 'Сайт не настроен', https: null } };
      ui = { page: 'vps', sshVpsId: c.id };
    } else if (id === 'site-sync') {
      const c = base.cards[0];
      c.site.pendingSync = { id: 'a91f7c20bd764012ae7714e45ec99901', operationId: 'a91f7c20-bd76-4012-ae77-14e45ec99901', unknown: true, busy: false, legacy: false, channel: 'qa' };
      c.site.log = '[sync] запрос a91f7c20… · результат не подтверждён\n' + c.site.log;
      ui = { page: 'vps', sshVpsId: c.id, siteOpen: true };
    } else if (id === 'site-legacy-sync') {
      const c = base.cards[0];
      c.site.pendingSync = { id: 'legacy1c20bd764012ae7714e45ec99901', operationId: '', unknown: false, busy: false, legacy: true, channel: 'qa' };
      c.site.log = '[sync] незавершённая синхронизация прежней версии\n' + c.site.log;
      ui = { page: 'vps', sshVpsId: c.id, siteOpen: true };
    } else if (id === 'vps-multi-ssh') {
      const c = base.cards[0];
      c.ssh.push({ id: 'ssh-fin-2', name: 'Хельсинки · резервный вход', user: 'ops', host: '198.51.100.10', port: 2222, pin: 'SHA256:demo-secondary-91ab', verified: true, connected: false, passwordSaved: false });
      ui = { page: 'vps', sshVpsId: c.id };
    } else if (id === 'vps-unknown') {
      const c = base.cards[0];
      base.lifecycle[c.id] = { id: 'lc-7d91a0c2', endpointId: 'ssh-fin-1', action: 'restart', state: 'UNKNOWN', code: 'ambiguous_after_restart', createdAt: nowSec() - 30 };
      ui = { page: 'vps', sshVpsId: c.id, serviceDetails: true };
    } else if (id === 'vps-legacy') {
      const c = base.cards[0];
      c.legacy = true; c.supportsBundle = true; c.serviceVersion = '1.4.2'; c.capabilities = {}; c.serviceActive = true; c.serviceStopped = false;
      if (base.admins[c.id] && base.admins[c.id].vpn) base.admins[c.id].vpn.version = '1.4.2';
      ui = { page: 'vps', sshVpsId: c.id };
    } else if (id === 'reboot-no-profile') {
      pFin.enabled = false; pGer.enabled = false; pNl.enabled = false;
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'NO_PROFILE';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-invitation-required') {
      pFin.requiresInvitation = true; pGer.enabled = false; pNl.enabled = false;
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'INVITATION_REQUIRED';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-invalid-routing') {
      settings.assignments = {}; settings.ipv4Rules = []; settings.domainRules = [];
      settings.library.assignments = {};
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'INVALID_ROUTING';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-permission-revoked') {
      base.prefs.vpnPermission = null;
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'PERMISSION_REVOKED';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-other-vpn') {
      base.prefs.vpnPermission = 'allowed';
      base.otherVpnActive = true;
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'OTHER_VPN_ACTIVE';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-bg-restricted') {
      base.prefs.vpnPermission = 'allowed';
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'BACKGROUND_START_RESTRICTED';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-start-failed') {
      base.prefs.vpnPermission = 'allowed';
      base.appliedSettings = clone(settings);
      base.status = idleStatus();
      base.autoRestoreFailure = 'START_FAILED';
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-waiting') {
      base.prefs.vpnPermission = 'allowed';
      base.appliedSettings = clone(settings);
      base.autoRestoreFailure = null;
      base.status = idleStatus();
      base.status.phase = 'WAITING';
      base.status.message = 'Нет сети · ожидание подключения';
      base.status.servers = {
        [P.fin]: { state: 'WAITING_NETWORK', revision: 30, stats: { sent: 0, received: 0, lastReplyMillis: 0 }, noResponse: false, refusalReason: 0, retryAfterMs: 0 },
        [P.ger]: { state: 'WAITING_NETWORK', revision: 30, stats: { sent: 0, received: 0, lastReplyMillis: 0 }, noResponse: false, refusalReason: 0, retryAfterMs: 0 }
      };
      base.journal.lines = ['2026-12-27T05:00:01Z  WAITING'];
      ui = { page: 'tunnel' };
    } else if (id === 'reboot-running') {
      base.prefs.vpnPermission = 'allowed';
      pFin.access37 = { protocol: 'MIGA 3.0', pinned: true };
      base.appliedSettings = clone(settings);
      base.autoRestoreFailure = null;
      base.status = activeStatus('RUNNING');
      base.journal.lines = ['2026-12-27T05:00:02Z  RUNNING'];
      ui = { page: 'tunnel' };
    }
    return { state: base, ui };
  }

  // ---------- domain helpers (source-faithful names and defaults) ----------
  const routeProfiles = (s) => s.profiles.filter((p) => !p.hiddenFromRoutes);
  const enabledVpnProfiles = (s) => routeProfiles(s).filter((p) => !p.requiresInvitation && p.enabled);
  function primaryProfile(s) {
    const a = enabledVpnProfiles(s);
    return a.find((p) => p.id === s.full.profileId) || a.find((p) => p.id === s.activeProfileId) || a[0] || null;
  }
  const allProfiles = (s) => s.profiles;
  const profileById = (s, id) => s.profiles.find((p) => p.id === id) || null;
  function manualList(s, profile) {
    return { id: profile.id, name: 'Ручной список · ' + profile.name, apps: Object.keys(s.assignments).filter((k) => s.assignments[k] === profile.id), domains: s.domainRules.filter((r) => r.profileId === profile.id).map((r) => r.pattern), ips: s.ipv4Rules.filter((r) => r.profileId === profile.id).map((r) => r.expression), source: '', remoteId: 0, version: 0 };
  }
  function activeLists(s, profile) {
    if (!profile.enabled || profile.hiddenFromRoutes) return [];
    const mode = s.library.mode;
    if (mode === 'ORDINARY') return [manualList(s, profile)];
    if (mode === 'LISTS') return s.library.lists.filter((l) => s.library.assignments[profile.id] && s.library.assignments[profile.id][l.id] === true);
    const links = s.library.assignments[profile.id] || {};
    const out = [];
    if (!s.library.muted.includes(profile.id)) out.push(manualList(s, profile));
    return out.concat(s.library.lists.filter((l) => links[l.id] === true));
  }
  const listCount = (l) => (l ? l.apps.length + l.domains.length + l.ips.length : 0);
  function routingCounter(s) {
    const assigned = (p) => manualList(s, p).apps.length + manualList(s, p).domains.length + manualList(s, p).ips.length > 0 || Object.keys(s.library.assignments[p.id] || {}).some((id) => { const l = s.library.lists.find((x) => x.id === id); return l && listCount(l) > 0; });
    const considered = s.profiles.filter((p) => !p.requiresInvitation).filter((p) => !p.hiddenFromRoutes || assigned(p));
    const withRules = considered.filter(assigned);
    return { servers: withRules.length, active: withRules.filter((p) => activeLists(s, p).some((l) => listCount(l) > 0)).length };
  }
  function routingLabel(s) {
    const p = enabledVpnProfiles(s), primary = primaryProfile(s), full = s.full.enabled, c = routingCounter(s), fraction = !full && c.servers > 1;
    let title, detail;
    if (full) { title = primary ? primary.name : 'Добавить сервер'; detail = 'Основной сервер'; }
    else if (!p.length) { title = 'Добавить сервер'; detail = 'Основной сервер'; }
    else if (c.servers === 0) { title = 'Нет серверов с правилами'; detail = 'Назначьте список правил серверу'; }
    else if (fraction) { title = c.active + ' из ' + c.servers + ' с правилами'; detail = 'Раздельное туннелирование'; }
    else { title = primary ? primary.name : 'Добавить сервер'; detail = 'Основной сервер'; }
    return { title, detail };
  }
  function hasRoutingRules(s, direct) {
    return routeProfiles(s).some((p) => activeLists(s, p).some((l) => l.apps.length > 0 || (direct && (l.ips.length > 0 || l.domains.length > 0))));
  }
  function parseIPv4(expr) {
    const raw = String(expr || '').trim();
    if (!raw || raw.includes(':')) return null;
    let start, end;
    if (raw.includes('/')) {
      const parts = raw.split('/'); if (parts.length !== 2) return null;
      const ip = ipnum(parts[0]); const bits = Number(parts[1]); if (ip == null || !Number.isInteger(bits) || bits < 0 || bits > 32) return null;
      const size = Math.pow(2, 32 - bits); const first = Math.floor(ip / size) * size; start = first; end = first + size - 1;
    } else if (raw.includes('-')) {
      const parts = raw.split('-'); if (parts.length !== 2) return null; start = ipnum(parts[0]); end = ipnum(parts[1]);
    } else { start = ipnum(raw); end = start; }
    if (start == null || end == null || start > end) return null;
    return { first: start, last: end, text: raw };
  }
  function ipnum(text) {
    const p = String(text || '').trim().split('.'); if (p.length !== 4) return null;
    let n = 0; for (const part of p) { if (!/^\d{1,3}$/.test(part)) return null; const x = Number(part); if (x > 255) return null; n = n * 256 + x; } return n;
  }
  function ipv4IntToText(n) { return [Math.floor(n / 16777216) % 256, Math.floor(n / 65536) % 256, Math.floor(n / 256) % 256, n % 256].join('.'); }
  function validIpRule(expr) {
    const text = String(expr || '').trim();
    if (!text) return false;
    if (text.includes(':')) return /^[0-9a-fA-F:]+(\/[0-9]{1,3})?$/.test(text) && text.split(':').length >= 3;
    return parseIPv4(text) !== null;
  }
  function canonicalIp(expr) {
    const p = parseIPv4(expr); if (!p) return String(expr || '').trim();
    if (p.first === p.last) return ipv4IntToText(p.first);
    // Render aligned prefix or range in a source-like canonical form.
    const size = p.last - p.first + 1; let bits = null;
    if ((size & (size - 1)) === 0 && p.first % size === 0) bits = 32 - Math.log2(size);
    return bits == null ? ipv4IntToText(p.first) + '-' + ipv4IntToText(p.last) : ipv4IntToText(p.first) + '/' + bits;
  }
  function validDomainPattern(v) {
    let s = String(v || '').trim().toLowerCase();
    if (s.startsWith('*.')) s = s.slice(2);
    if (!s || s.length > 253 || s.includes('/') || s.includes(' ') || s.includes('@')) return false;
    const parts = s.split('.'); return parts.length >= 2 && parts.every((p) => p.length > 0 && p.length <= 63 && /^[a-z0-9_-]+$/.test(p)) && !/^\d+$/.test(parts[parts.length - 1]);
  }
  function normDomain(v) { return String(v || '').trim().toLowerCase().replace(/\.$/, ''); }
  function domainOverlap(a, b) {
    a = normDomain(a); b = normDomain(b);
    const aw = a.startsWith('*.'), bw = b.startsWith('*.');
    const abase = aw ? a.slice(2) : a, bbase = bw ? b.slice(2) : b;
    const match = (host, base, wild) => host === base || host.endsWith('.' + base) || (wild && host.endsWith(base));
    if (a === b) return true;
    if (aw && bw) return abase === bbase || abase.endsWith('.' + bbase) || bbase.endsWith('.' + abase);
    if (aw) return match(bbase, abase, false) || b.endsWith('.' + abase);
    if (bw) return match(abase, bbase, false) || a.endsWith('.' + bbase);
    return false;
  }
  function serverLabels(profiles) {
    const names = {}, pairs = {};
    profiles.forEach((p) => { names[p.name] = (names[p.name] || 0) + 1; const k = p.name + '\u0000' + p.address; pairs[k] = (pairs[k] || 0) + 1; });
    return Object.fromEntries(profiles.map((p, i) => [p.id, names[p.name] === 1 ? p.name : pairs[p.name + '\u0000' + p.address] === 1 ? p.name + ' · ' + p.address : '№' + (i + 1) + ' · ' + p.name + ' · ' + p.address + ' · UDP ' + p.firstPort + '–' + p.lastPort]));
  }
  function routePlan(s) {
    const conflicts = []; const apps = {}, domains = {}, ipsList = [];
    const labels = serverLabels(s.profiles);
    const shown = new Set();
    const warn = (value, ids) => {
      const k = value + '|' + ids.join(','); if (shown.has(k)) return; shown.add(k);
      if (conflicts.length < 100) conflicts.push(value + ' · ' + ids.map((id) => labels[id] || id).join(', '));
      else if (conflicts.length === 100) conflicts.push('Есть и другие пересечения');
    };
    const pkg = {}, pat = {};
    routeProfiles(s).forEach((profile) => {
      activeLists(s, profile).forEach((list) => {
        list.apps.forEach((a) => { (pkg[a] = pkg[a] || new Set()).add(profile.id); });
        list.domains.forEach((d) => { (pat[d] = pat[d] || new Set()).add(profile.id); });
        list.ips.forEach((raw) => { const p = parseIPv4(raw); if (p) ipsList.push({ ...p, owner: profile.id, text: raw }); });
      });
    });
    Object.keys(pkg).forEach((a) => { if (pkg[a].size === 1) apps[a] = [...pkg[a]][0]; else warn(a, [...pkg[a]]); });
    Object.keys(pat).forEach((d) => {
      const owners = new Set(pat[d]);
      let suffix = d.startsWith('*.') ? d.slice(2) : d;
      while (suffix.includes('.')) { const w = '*.' + suffix; if (pat[w]) pat[w].forEach((id) => owners.add(id)); suffix = suffix.slice(suffix.indexOf('.') + 1); }
      if (owners.size === 1) domains[d] = [...owners][0]; else warn(d, [...owners]);
    });
    if (ipsList.length) {
      const events = new Map();
      const event = (point, owner, delta) => { if (!events.has(point)) events.set(point, []); events.get(point).push([owner, delta]); };
      ipsList.forEach((x) => { event(x.first, x.owner, 1); event(x.last + 1, x.owner, -1); });
      const points = [...events.keys()].sort((a, b) => a - b);
      const current = new Map(); let start = null;
      points.forEach((point) => {
        if (start != null && point > start && current.size > 1) {
          const expr = ipv4IntToText(start) + '-' + ipv4IntToText(point - 1);
          warn(canonicalIp(expr), [...current.keys()]);
        }
        events.get(point).forEach(([owner, delta]) => { const n = (current.get(owner) || 0) + delta; if (n === 0) current.delete(owner); else current.set(owner, n); });
        start = point;
      });
    }
    return { conflicts, apps, domains, ips: ipsList };
  }
  // RoutingLists.kt:108-123 ListConflict.describe()/conflictSummary(): exact
  // user-facing text used by ListConflictException from the LISTS compiler.
  function listConflictSummary(s, library) {
    const lib = library || s.library;
    const profiles = s.profiles;
    const ownerOf = (list) => {
      for (const p of profiles) if (lib.assignments[p.id] && lib.assignments[p.id][list.id] === true) return p;
      return null;
    };
    const active = lib.lists.map((list) => ({ list, owner: ownerOf(list) })).filter((x) => x.owner);
    const found = [];
    for (let i = 0; i < active.length; i++) for (let j = i + 1; j < active.length; j++) {
      const a = active[i], b = active[j]; if (a.owner.id === b.owner.id) continue;
      const apps = a.list.apps.filter((x) => b.list.apps.includes(x)).length;
      const ips = a.list.ips.filter((x) => { const p = parseIPv4(x); return p && b.list.ips.some((y) => { const q = parseIPv4(y); return q && p.first <= q.last && q.first <= p.last; }); }).length;
      const domains = a.list.domains.filter((x) => b.list.domains.some((y) => domainOverlap(x, y))).length;
      const count = apps + ips + domains; if (!count) continue;
      found.push({ listName: a.list.name, otherName: b.list.name, serverName: a.owner.name, otherServerName: b.owner.name, count });
    }
    if (!found.length) return '';
    const first = found[0];
    const head = 'На «' + first.serverName + '» список «' + first.listName + '» пересекается с «' + first.otherName + '» → ' + first.otherServerName + ': ' + first.count + ' общих элементов. Один элемент не может идти сразу на два сервера.';
    if (found.length === 1) return head;
    return head + '\nЕщё пересечения: ' + found.slice(1).map((c) => '«' + c.listName + '» → «' + c.otherName + '»').join(', ') + '.';
  }
  function usedProfileIds(s) {
    const ids = new Set();
    const lib = s.library || {};
    Object.keys(lib.assignments || {}).forEach((id) => { const links = lib.assignments[id]; if (links && Object.keys(links).length) ids.add(id); });
    (lib.lists || []).forEach((l) => { if (l.serverId) ids.add(l.serverId); });
    Object.values(s.assignments || {}).forEach((id) => ids.add(id));
    (s.ipv4Rules || []).forEach((r) => ids.add(r.profileId));
    (s.domainRules || []).forEach((r) => ids.add(r.profileId));
    const ordinary = lib.ordinary || {};
    Object.values(ordinary.assignments || {}).forEach((id) => ids.add(id));
    (ordinary.ipv4 || []).forEach((r) => ids.add(r.profileId));
    (ordinary.domains || []).forEach((r) => ids.add(r.profileId));
    return [...ids];
  }
  function routesSignature(s) {
    const assignments = Object.entries(s.assignments || {}).sort((a, b) => a[0].localeCompare(b[0]));
    const ipv4 = (s.ipv4Rules || []).map((r) => r.profileId + '|' + canonicalIp(r.expression)).sort();
    const domains = (s.domainRules || []).map((r) => r.profileId + '|' + normDomain(r.pattern)).sort();
    return JSON.stringify({ library: s.library || null, assignments, ipv4, domains });
  }
  function sameRoutes(a, b) { return !!a && !!b && routesSignature(a) === routesSignature(b); }
  // SettingsRepository.kt:131-148: a write with a routing document first rejects any
  // missing referenced profile, then guards the compiled LISTS document.  The simulator's
  // routingFault models the unresolved library (StoredSettings.unavailable).
  function checkWrite(current, next, routingFault, routingPresent = true, targetRouting = false) {
    // SettingsRepository.kt:132: routing == null && target == null -> return.
    if (!routingPresent && !targetRouting) return true;
    if (!routingPresent || routingFault) throw new Error('Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений.');
    if (!current || !current.library) throw new Error('Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений.');
    const remaining = new Set((next.profiles || []).map((p) => p.id));
    const refs = new Set(usedProfileIds(current));
    if ((current.profiles || []).some((p) => refs.has(p.id) && !remaining.has(p.id))) throw new Error('Сервер используется в сохранённых списках или правилах. Удаление отменено.');
    if (current.library.mode === 'LISTS' && !sameRoutes(current, next)) throw new Error('Включены списки. Для изменения маршрутов выберите обычные правила.');
    return true;
  }
  function ordinaryRoutes(s) {
    return { assignments: clone(s.assignments || {}), ipv4: clone(s.ipv4Rules || []), domains: clone(s.domainRules || []) };
  }
  function stableRuleId(seed) {
    let h1 = 0x811c9dc5, h2 = 0x9e3779b9;
    for (let i = 0; i < seed.length; i++) {
      const c = seed.charCodeAt(i);
      h1 = Math.imul(h1 ^ c, 16777619); h2 = Math.imul(h2 ^ c, 2246822519);
    }
    const hex = (h1 >>> 0).toString(16).padStart(8, '0') + (h2 >>> 0).toString(16).padStart(8, '0');
    return uuid(hex.slice(0, 12));
  }
  // RoutingLists.kt:349-396: enabled+bound lists, sorted by id, compile apps/ipv4/domains.
  function compileRoutes(s, lib) {
    const conflict = listConflictSummary(s, lib); if (conflict) throw new Error(conflict);
    const active = [];
    (lib.lists || []).forEach((list) => {
      const owner = s.profiles.find((p) => lib.assignments && lib.assignments[p.id] && lib.assignments[p.id][list.id] === true);
      if (owner) active.push({ list, ownerId: owner.id });
    });
    active.sort((a, b) => a.list.id.localeCompare(b.list.id));
    const assignments = {}, ipv4 = [], domains = [];
    const ipSeen = new Map(), domainSeen = new Map();
    active.forEach(({ list, ownerId }) => {
      [...new Set(list.apps || [])].sort().forEach((app) => { if (!Object.prototype.hasOwnProperty.call(assignments, app)) assignments[app] = ownerId; else if (assignments[app] !== ownerId) throw new Error('Дубли приложений между серверами'); });
      [...new Set((list.ips || []).map((x) => canonicalIp(x)))].sort((a, b) => (parseIPv4(a)?.first || 0) - (parseIPv4(b)?.first || 0) || a.localeCompare(b)).forEach((expr) => {
        if (!ipSeen.has(expr)) { ipSeen.set(expr, ownerId); ipv4.push({ id: stableRuleId('miga-list/' + list.id + '/ipv4/' + expr), profileId: ownerId, expression: expr }); }
      });
      [...new Set((list.domains || []).map((x) => normDomain(x)))].sort().forEach((pattern) => {
        if (!domainSeen.has(pattern)) { domainSeen.set(pattern, ownerId); domains.push({ id: stableRuleId('miga-list/' + list.id + '/domain/' + pattern), profileId: ownerId, pattern }); }
      });
    });
    return { assignments, ipv4, domains };
  }
  function withOrdinaryRoutes(s, ordinary) {
    const next = clone(s), ids = new Set(next.profiles.map((p) => p.id)), ord = ordinary || {};
    next.assignments = Object.fromEntries(Object.entries(ord.assignments || {}).filter(([, id]) => ids.has(id)));
    next.ipv4Rules = (ord.ipv4 || []).filter((r) => ids.has(r.profileId)).map((r) => clone(r));
    next.domainRules = (ord.domains || []).filter((r) => ids.has(r.profileId)).map((r) => clone(r));
    const used = new Set([...Object.values(next.assignments), ...next.ipv4Rules.map((r) => r.profileId), ...next.domainRules.map((r) => r.profileId)]);
    next.dnsProfileId = used.size ? [...used].sort()[0] : null;
    return next;
  }
  // SettingsEditor.switchRouting(): save the active ordinary document before compiling LISTS,
  // restore the separate ordinary snapshot when returning to ORDINARY.
  function switchRoutes(s, nextMode) {
    if (s.library.mode === nextMode) return clone(s);
    const next = clone(s), lib = next.library;
    if (!lib.ordinary) lib.ordinary = { assignments: {}, ipv4: [], domains: [] };
    if (nextMode === 'LISTS') {
      lib.ordinary = ordinaryRoutes(s);
      const compiled = compileRoutes(s, lib);
      next.assignments = compiled.assignments; next.ipv4Rules = compiled.ipv4; next.domainRules = compiled.domains;
    } else {
      const restored = withOrdinaryRoutes(next, lib.ordinary);
      next.assignments = restored.assignments; next.ipv4Rules = restored.ipv4Rules; next.domainRules = restored.domainRules; next.dnsProfileId = restored.dnsProfileId;
    }
    lib.mode = nextMode; next.library = lib;
    return next;
  }
  function ruleTransfers(s, tab, values, target) {
    const keys = new Set(Array.from(values).map((v) => tab === 'IP' ? canonicalIp(v) : tab === 'DOMAINS' ? normDomain(v) : String(v).trim()));
    const out = {};
    const owners = tab === 'APPS' ? s.assignments : Object.fromEntries((tab === 'IP' ? s.ipv4Rules.map((r) => [canonicalIp(r.expression), r.profileId]) : s.domainRules.map((r) => [normDomain(r.pattern), r.profileId])));
    Object.keys(owners).forEach((k) => { if (keys.has(k) && owners[k] !== target) out[k] = owners[k]; });
    return out;
  }
  function transferDescription(s, transfers, target) {
    const targetName = (profileById(s, target) || {}).name || '';
    const by = {};
    Object.keys(transfers).forEach((k) => { (by[transfers[k]] = by[transfers[k]] || []).push(k); });
    return Object.keys(by).map((owner) => by[owner].join(', ') + ' · «' + ((profileById(s, owner) || {}).name || '') + '» → «' + targetName + '»').join('\n');
  }
  function routingRows(s) {
    const byId = Object.fromEntries(s.library.lists.map((l) => [l.id, l])); const out = []; const assigned = new Set();
    for (const server of routeProfiles(s)) {
      const active = s.library.mode !== 'LISTS' && (s.library.mode != null || !s.library.muted.includes(server.id));
      const row = { list: manualList(s, server), server, active, manual: true };
      out.push(row);
    }
    for (const [sid, links] of Object.entries(s.library.assignments)) for (const [lid, active] of Object.entries(links)) {
      const server = profileById(s, sid), list = byId[lid]; if (!server || !list) continue;
      out.push({ list, server, active: !!active, manual: false }); assigned.add(lid);
    }
    s.library.lists.filter((l) => !assigned.has(l.id)).forEach((l) => out.push({ list: l, server: null, active: false, manual: false }));
    return out;
  }
  const statusPhaseLabel = (phase) => ({
    IDLE: 'VPN выключен', STOPPED: 'VPN выключен', PREPARING: 'Подготовка подключения', STARTING: 'Запуск подключения', RUNNING: 'Локальный VPN запущен', REPLIED: 'Ответ сервера подтверждён', LEGACY_REPLY: 'Есть ответ от старого сервера без подтверждения подлинности', PARTIAL: 'Частичный отказ', NO_RESPONSE: 'Нет ответа на отправленный трафик', BUSY: 'Сервер занят: достигнут лимит сеансов', NETWORK_LOST: 'Нет сети · ожидание подключения', WAITING: 'Нет сети · ожидание подключения', RETRYING: 'Восстановление подключения', STOPPING: 'Останавливаем', UNAVAILABLE: 'Не удалось запустить туннель', REVOKED: 'Разрешение VPN отозвано'
  }[phase] || phase);
  const connectionLabel = (state) => ({ WAITING_NETWORK: 'Нет сети · ожидание подключения', CONNECTING: 'Подключение…', RETRYING: 'Восстановление подключения', RUNNING: 'Локальный VPN запущен' }[state] || String(state || ''));
  const busyDescription = (reason, retryMs) => { const sec = Math.ceil((retryMs || 0) / 1000); return reason === 2 && sec > 0 ? 'Приглашение уже используется: достигнут лимит подключений. Повтор через ' + sec + ' с.' : reason === 1 && sec > 0 ? 'Сервер занят: достигнут лимит сеансов. Повтор через ' + sec + ' с.' : 'Сервер занят: достигнут лимит сеансов'; };
  const warmupLabel = (w) => !w || w.count === 0 ? 'выключена' : w.count + '×' + w.size + ' Б' + (w.count > 1 ? ', ' + w.pauseMs + ' мс' : '') + ', ' + (w.content === 1 ? 'handshake' : '0x' + Number(w.fill).toString(16).padStart(2, '0'));
  const themeLabel = (c) => ({ SYSTEM: 'Системная', LIGHT: 'Светлая', DARK: 'Тёмная' }[String(c).toUpperCase()] || String(c));
  const protocolLabel = (p) => p === 'Automatic' ? 'Автоматически (рекомендуется)' : p === 'V30' ? 'Только 3.0' : 'Только 2.x';
  const activePhase = (phase) => ['RUNNING', 'PARTIAL', 'NO_RESPONSE', 'REPLIED', 'LEGACY_REPLY', 'NETWORK_LOST', 'WAITING', 'RETRYING', 'BUSY'].includes(phase);
  const tunnelOn = (phase) => activePhase(phase);
  const editsLocked = (phase) => activePhase(phase) || ['PREPARING', 'STARTING', 'STOPPING'].includes(phase);

  // Source URL validation from UpdateOrigin.
  const MAX_UPDATE_ORIGIN = 512;
  function normalizeUpdateOrigin(input) {
    let text = String(input || '').trim(); if (!text) return null;
    try {
      const u = new URL(text);
      if (u.protocol !== 'https:' || u.username || u.password || (u.pathname !== '/' && u.pathname !== '') || u.search || u.hash) return null;
      if (u.port && u.port !== '443') return null;
      const host = u.hostname.toLowerCase();
      if (!host.includes('.') || host === 'localhost' || host.endsWith('.local') || host.endsWith('.localhost')) return null;
      if (host.split('.').some((p) => !p || p.length > 63 || !/^[a-z0-9-]+$/.test(p))) return null;
      if (/^\d+(\.\d+){3}$/.test(host)) {
        const o = host.split('.').map(Number); const first = o[0];
        if (o.some((x) => x > 255) || first === 10 || first === 127 || first === 0 || (first === 192 && o[1] === 168) || (first === 172 && o[1] >= 16 && o[1] <= 31) || (first === 169 && o[1] === 254) || first >= 224) return null;
      }
      return 'https://' + host + (u.port === '443' ? ':443' : '');
    } catch (_) { return null; }
  }
  function updateOriginError(input) {
    const text = String(input || '').trim();
    if (text === '') return null; // Android keeps an empty field without an error.
    if (text.length > MAX_UPDATE_ORIGIN) return 'Адрес слишком длинный.';
    if (text.toLowerCase().startsWith('http://')) return 'Обновления принимаются только по HTTPS. Замените http:// на https://.';
    if (!text.toLowerCase().startsWith('https://')) return 'Адрес должен начинаться с https://.';
    if (text.includes('@')) return 'В адресе не должно быть имени пользователя и пароля.';
    const without = text.slice(text.indexOf('://') + 3); const hostPart = without.split('/')[0]; const path = without.includes('/') ? without.slice(without.indexOf('/') + 1) : '';
    if (text.includes('?') || text.includes('#')) return 'Укажите только адрес сайта — без пути, параметров и #.';
    if (path && path !== '/') return 'Укажите только адрес сайта — без пути, параметров и #.';
    const colon = hostPart.lastIndexOf(':');
    if (colon > -1 && !hostPart.startsWith('[') && hostPart.slice(colon + 1) !== '443') return 'Укажите стандартный порт 443 или не указывайте порт.';
    if (!normalizeUpdateOrigin(text)) return 'Укажите адрес сайта в интернете, а не локальный или служебный адрес.';
    return null;
  }
  const validRuleSource = (text) => { try { const u = new URL(text); return text.length <= 1024 && u.protocol === 'https:' && !!u.host && !u.username && !u.password && !u.search && !u.hash && text.split('?')[0].split('#')[0].length === text.length; } catch (_) { return false; } };
  const AUTO_RESTORE_REASONS = {
    NO_PROFILE: {
      reason: 'NO_PROFILE',
      message: 'Нет активного сервера для подключения. Выберите или добавьте сервер и включите VPN.',
      actions: ['servers', 'dismiss']
    },
    INVITATION_REQUIRED: {
      reason: 'INVITATION_REQUIRED',
      message: 'Для выбранного сервера требуется обновить приглашение MIGA.',
      actions: ['servers', 'dismiss']
    },
    INVALID_ROUTING: {
      reason: 'INVALID_ROUTING',
      message: 'Проверьте правила маршрутизации: нет активных правил, есть конфликт или выбранные приложения не установлены.',
      actions: ['routes', 'dismiss']
    },
    PERMISSION_REVOKED: {
      reason: 'PERMISSION_REVOKED',
      message: 'Разрешение VPN было отозвано. Нажмите «Включить VPN», чтобы выдать разрешение системе.',
      actions: ['enable', 'dismiss']
    },
    OTHER_VPN_ACTIVE: {
      reason: 'OTHER_VPN_ACTIVE',
      message: 'Сейчас активен другой VPN. Отключите его в настройках системы или включите MIGA вручную.',
      actions: ['enable', 'vpnSettings', 'dismiss']
    },
    BACKGROUND_START_RESTRICTED: {
      reason: 'BACKGROUND_START_RESTRICTED',
      message: 'Система ограничила автозапуск MIGA в фоне. Включите VPN вручную или разрешите фоновую работу в настройках батареи.',
      actions: ['enable', 'dismiss']
    },
    START_FAILED: {
      reason: 'START_FAILED',
      message: 'Не удалось автоматически запустить VPN. Попробуйте включить его вручную.',
      actions: ['enable', 'dismiss']
    }
  };
  const autoRestoreReason = (s) => {
    const raw = s && s.autoRestoreFailure;
    if (!raw) return null;
    const code = typeof raw === 'string' ? raw : raw.reason;
    return AUTO_RESTORE_REASONS[code] ? code : null;
  };
  const formatters = {
    dateRu: (epoch) => { try { return new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', year: 'numeric' }).format(new Date(epoch * 1000)); } catch (_) { return ''; } },
    mb: (bytes) => Math.ceil((bytes || 0) / 1048576) + ' МБ',
    clock: (sec) => { const d = new Date(sec * 1000); return pad2(d.getHours()) + ':' + pad2(d.getMinutes()); },
    iso: (now) => new Date((now || Date.now()) * 1000).toISOString()
  };

  M.model = { SHA, PREVIOUS_SHA, VERSION, VERSION_CODE, P, L, APP_CATALOG, FILE_SAMPLES, DEFAULT_RULE_SOURCE, OFFICIAL_UPDATE_ORIGIN, DEMO_PACKAGE, AUTO_RESTORE_REASONS, autoRestoreReason, catalogItems, clone, same, esc, nowSec, uuid, rand, stripTrail, baseSettings, emptySettings, idleStatus, activeStatus, releaseA, freshAdmins, freshSite, makeBase, scenario, routeProfiles, enabledVpnProfiles, primaryProfile, profileById, manualList, activeLists, listCount, routingCounter, routingLabel, hasRoutingRules, parseIPv4, ipnum, ipv4IntToText, validIpRule, canonicalIp, validDomainPattern, normDomain, domainOverlap, serverLabels, routePlan, listConflictSummary, usedProfileIds, sameRoutes, checkWrite, ordinaryRoutes, compileRoutes, switchRoutes, ruleTransfers, transferDescription, routingRows, statusPhaseLabel, connectionLabel, busyDescription, warmupLabel, themeLabel, protocolLabel, activePhase, tunnelOn, editsLocked, normalizeUpdateOrigin, updateOriginError, validRuleSource, formatters };
})(window);
