/*
 * Windows 1.4.12 — Import/Export model.
 * Source basis (checked through git show a798eaf380bdcc0e55e0cd79db9e68289099a0fa):
 *   Views/ConfigurationExchangePage.xaml(.cs)
 *   Services/UserPackageCodec.cs
 *   Services/UserPackageExchange.cs
 *   ViewModels/MainViewModel.Exchange.cs, MainWindow.xaml.cs (StagePackageAsync)
 *
 * This is an in-memory imitation on synthetic data. "Files" are entries in this
 * page's virtual file list; no filesystem, network, credentials or service is used.
 */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const clone = (value) => value === undefined ? undefined : JSON.parse(JSON.stringify(value));
  const MAX_BYTES = 1048576;
  const INVALID_PACKAGE = 'Некорректный или неподдерживаемый пользовательский пакет MIGA.';
  const NEW_TARGET = -1;                    // editable target option in ShowUnresolvedTargets
  const SKIP_ROUTE_TARGET = -2147483648;    // UserPackageExchange.SkipRouteTarget
  const KINDS = ['apps', 'ipv4', 'domains'];
  const FIELD = { apps: 'apps', ipv4: 'ipv4', domains: 'domains' };
  const PROFILE_FIELD = { apps: 'apps', ipv4: 'ips', domains: 'domains' };
  const LEVELS = ['none', 'error', 'warning', 'info', 'debug'];
  const THEMES = ['System', 'Light', 'Dark'];
  const encoder = new TextEncoder();
  const decoder = new TextDecoder('utf-8', { fatal: true });

  function fail(message) { throw new Error(message || INVALID_PACKAGE); }
  function has(value, key) { return Object.prototype.hasOwnProperty.call(value, key); }
  function plain(value) { return value !== null && typeof value === 'object' && !Array.isArray(value); }
  function stableGuid(seed) {
    const maker = M.win1412servers && M.win1412servers.makeHex;
    let h = maker ? maker('MIGA-WIN-EXCHANGE/' + seed) : '';
    if (!/^[0-9a-f]{32}$/.test(h)) {
      let a = 0x811c9dc5, b = 0x9e3779b9;
      const text = 'MIGA-WIN-EXCHANGE/' + seed;
      for (let i = 0; i < text.length; i++) {
        a = Math.imul(a ^ text.charCodeAt(i), 0x01000193) >>> 0;
        b = Math.imul(b + text.charCodeAt(i), 0x85ebca6b) >>> 0;
      }
      h = (a.toString(16).padStart(8, '0') + b.toString(16).padStart(8, '0')).repeat(2).slice(0, 32);
    }
    return h.slice(0, 8) + '-' + h.slice(8, 12) + '-' + h.slice(12, 16) + '-' + h.slice(16, 20) + '-' + h.slice(20, 32);
  }
  function stableHex(seed) { return stableGuid(seed).replace(/-/g, ''); }
  function canonicalGuid(value) { return typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(value); }
  function hasLoneSurrogate(raw) {
    for (let i = 0; i < raw.length; i++) {
      const code = raw.charCodeAt(i);
      if (code >= 0xD800 && code <= 0xDBFF) {
        const next = i + 1 < raw.length ? raw.charCodeAt(i + 1) : 0;
        if (next < 0xDC00 || next > 0xDFFF) return true;
        i++;
      } else if (code >= 0xDC00 && code <= 0xDFFF) return true;
    }
    return false;
  }
  function themeLabel(pref) { return pref === 'light' ? 'Light' : pref === 'dark' ? 'Dark' : 'System'; }
  function themePreference(label) { return label === 'Light' ? 'light' : label === 'Dark' ? 'dark' : 'system'; }
  function themeDisplay(label) { return label === 'Light' ? 'Светлая' : label === 'Dark' ? 'Тёмная' : 'Как в системе'; }

  function ipv4ToNumber(value) {
    if (typeof value !== 'string') return null;
    const parts = value.trim().split('.');
    if (parts.length !== 4) return null;
    let n = 0;
    for (const part of parts) {
      if (!/^\d{1,3}$/.test(part)) return null;
      const octet = Number(part);
      if (octet < 0 || octet > 255) return null;
      n = n * 256 + octet;
    }
    return n;
  }
  function ipv4FromNumber(n) {
    n = Math.floor(n);
    return [Math.floor(n / 16777216) % 256, Math.floor(n / 65536) % 256, Math.floor(n / 256) % 256, n % 256].join('.');
  }
  function parseIpv4Range(value) {
    if (typeof value !== 'string') return null;
    const raw = value.trim();
    if (!raw || raw.includes(':')) return null;
    if (raw.includes('/')) {
      const parts = raw.split('/');
      if (parts.length !== 2 || !/^\d{1,2}$/.test(parts[1])) return null;
      const firstAddress = ipv4ToNumber(parts[0]);
      const prefix = Number(parts[1]);
      if (firstAddress == null || prefix < 0 || prefix > 32) return null;
      const mask = prefix === 0 ? 0 : (0xFFFFFFFF << (32 - prefix)) >>> 0;
      const first = (firstAddress & mask) >>> 0;
      const last = (first | ((~mask) >>> 0)) >>> 0;
      return { first, last, text: first === last ? ipv4FromNumber(first) : ipv4FromNumber(first) + '-' + ipv4FromNumber(last) };
    }
    const dashes = raw.split('-');
    if (dashes.length > 2) return null;
    const first = ipv4ToNumber(dashes[0]);
    const last = dashes.length === 2 ? ipv4ToNumber(dashes[1]) : first;
    if (first == null || last == null || first > last) return null;
    return { first, last, text: first === last ? ipv4FromNumber(first) : ipv4FromNumber(first) + '-' + ipv4FromNumber(last) };
  }
  function ipv4RangeOverlaps(a, b) { return a.first <= b.last && b.first <= a.last; }
  const EXCLUDED = [
    ['0.0.0.0', 8], ['10.0.0.0', 8], ['100.64.0.0', 10], ['127.0.0.0', 8], ['169.254.0.0', 16],
    ['172.16.0.0', 12], ['192.0.0.0', 24], ['192.0.2.0', 24], ['192.168.0.0', 16], ['198.18.0.0', 15],
    ['198.51.100.0', 24], ['203.0.113.0', 24], ['224.0.0.0', 3]
  ];
  function isPublicRange(range) {
    return !EXCLUDED.some(([base, bits]) => {
      const mask = bits === 0 ? 0 : (0xFFFFFFFF << (32 - bits)) >>> 0;
      const first = (ipv4ToNumber(base) & mask) >>> 0;
      const last = (first | ((~mask) >>> 0)) >>> 0;
      return range.first <= last && first <= range.last;
    });
  }
  function isPublicHost(host) {
    const n = ipv4ToNumber(host);
    return n != null && isPublicRange({ first: n, last: n });
  }
  function isIpv4Literal(host) { return ipv4ToNumber(host) != null; }
  function isHostname(host) {
    if (typeof host !== 'string' || !host || host.length > 253 || /\s|[\x00-\x1f]/.test(host)) return false;
    const h = host.endsWith('.') ? host.slice(0, -1) : host;
    const labels = h.split('.');
    return labels.length > 0 && labels.every((label) => /^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$/.test(label));
  }
  function normalizeApp(value) {
    const v = String(value == null ? '' : value).trim();
    return v.length > 4 && v.length <= 255 && /\.exe$/i.test(v) && !/[<>:"/\\|?*\x00-\x1f]/.test(v) ? v.toLowerCase() : null;
  }
  function normalizeAndroidApp(value) {
    const v = String(value == null ? '' : value);
    if (v.length > 255) return null;
    const parts = v.split('.');
    return parts.length >= 2 && parts.every((p) => /^[A-Za-z0-9_]+$/.test(p)) ? v : null;
  }
  function normalizeDomain(value) {
    let v = String(value == null ? '' : value).trim();
    const wildcard = v.startsWith('*.');
    if (wildcard) v = v.slice(2);
    if (v.endsWith('.')) v = v.slice(0, -1);
    if (!v || v.length > 253 || v.endsWith('.') || /[\s\x00-\x1f]/.test(v)) return null;
    if (!/^[\x21-\x7e]+$/.test(v)) return null; // IDN mapping is outside this synthetic stand.
    v = v.toLowerCase();
    const labels = v.split('.');
    if (labels.length < 2 || labels.some((label) => !label || label.length > 63 || !/^[a-z0-9-]+$/.test(label))) return null;
    return wildcard ? '*.' + v : v;
  }
  function domainCovers(pattern, domain) {
    let p = pattern.startsWith('*.') ? pattern.slice(2) : pattern;
    let d = domain.startsWith('*.') ? domain.slice(2) : domain;
    return p === d || (pattern.startsWith('*.') && d.endsWith('.' + p));
  }
  function domainsOverlap(a, b) { return domainCovers(a, b) || domainCovers(b, a); }
  function normalizeRule(kind, value) {
    if (kind === 'apps') return normalizeApp(value);
    if (kind === 'ipv4') { const r = parseIpv4Range(value); return r ? r.text : null; }
    return normalizeDomain(value);
  }
  function ruleKey(serverId, kind, value) { return String(serverId) + '|' + kind + '|' + String(value); }
  function ruleOverlaps(kind, a, b) {
    if (kind === 'apps') return a.toLowerCase() === b.toLowerCase();
    if (kind === 'domains') return domainsOverlap(a, b);
    const x = parseIpv4Range(a), y = parseIpv4Range(b);
    return !!x && !!y && ipv4RangeOverlaps(x, y);
  }

  // ── UserPackageCodec: strict wire format ─────────────────────────────────
  function requireKeys(obj, required, optional) {
    if (!plain(obj)) fail();
    const allowed = new Set([...required, ...(optional || [])]);
    for (const key of Object.keys(obj)) if (!allowed.has(key)) fail();
    for (const key of required) if (!has(obj, key)) fail();
  }
  function textOf(obj, key) { if (typeof obj[key] !== 'string') fail(); return obj[key]; }
  function intOf(v) { if (!Number.isInteger(v) || v < -2147483648 || v > 2147483647) fail(); return v; }
  function boolOf(v) { if (typeof v !== 'boolean') fail(); return v; }
  function stringArray(v) { if (!Array.isArray(v) || v.length > 1000 || v.some((x) => typeof x !== 'string')) fail(); return v.slice(); }
  function depthOf(value, depth) {
    if (depth > 6) fail();
    if (Array.isArray(value)) { for (const item of value) depthOf(item, depth + 1); }
    else if (plain(value)) { for (const key of Object.keys(value)) depthOf(value[key], depth + 1); }
  }
  function normalizeSettingsRaw(raw, platform) {
    if (!plain(raw)) fail();
    let settings;
    if (platform === 'windows') {
      requireKeys(raw, ['mss', 'log', 'dns', 'theme']);
      const mss = intOf(raw.mss), log = textOf(raw, 'log'), dns = boolOf(raw.dns), theme = textOf(raw, 'theme');
      if (mss < 1 || mss > 65535 || !LEVELS.includes(log) || !THEMES.includes(theme)) fail();
      settings = { mss, log, dns, theme };
    } else {
      requireKeys(raw, ['theme', 'strict_full_mode']);
      const theme = textOf(raw, 'theme'), strict = boolOf(raw.strict_full_mode);
      if (!THEMES.includes(theme)) fail();
      settings = { theme, strict_full_mode: strict };
    }
    return settings;
  }
  function normalizeServerRaw(raw, platform, version) {
    requireKeys(raw, ['id', 'name', 'host', 'ports', 'apps', 'ipv4', 'domains'], version === 2 ? ['invitation', 'routes_only'] : ['invitation']);
    const id = textOf(raw, 'id'), name = textOf(raw, 'name'), host = textOf(raw, 'host');
    if (!canonicalGuid(id) || !name.trim() || name.length > 80 || /[\x00-\x1f]/.test(name)) fail();
    if (!Array.isArray(raw.ports) || raw.ports.length !== 2) fail();
    const first = intOf(raw.ports[0]), last = intOf(raw.ports[1]);
    const minPort = version === 1 ? 1024 : 1;
    if (first < minPort || last < first || last > 65535) fail();
    if (version === 1 ? !isPublicHost(host) : (host.length > 253 || /\s|[\x00-\x1f]/.test(host) || !(isIpv4Literal(host) || isHostname(host)))) fail();
    const invitation = has(raw, 'invitation') ? textOf(raw, 'invitation') : null;
    const routesOnly = version === 2 && has(raw, 'routes_only') ? boolOf(raw.routes_only) : false;
    if (version === 1 && has(raw, 'routes_only')) fail();
    if (routesOnly && invitation != null) fail();
    if (invitation != null) {
      let inv;
      try { inv = parseInvitationIdentity(invitation); } catch (_) { fail(); }
      if (inv.host !== host || inv.firstPort !== first || inv.lastPort !== last) fail();
    }
    const appsRaw = stringArray(raw.apps), ipsRaw = stringArray(raw.ipv4), domainsRaw = stringArray(raw.domains);
    const apps = appsRaw.map((v) => platform === 'windows' ? normalizeApp(v) : normalizeAndroidApp(v));
    if (apps.some((v) => !v)) fail();
    const ipv4 = ipsRaw.map((v) => { const r = parseIpv4Range(v); if (!r || (version === 1 && !isPublicRange(r))) return null; return r.text; });
    if (ipv4.some((v) => !v)) fail();
    const domains = domainsRaw.map((v) => normalizeDomain(v));
    if (domains.some((v) => !v)) fail();
    const appSet = new Set(platform === 'windows' ? apps.map((v) => v.toLowerCase()) : apps);
    if (appSet.size !== apps.length || new Set(ipv4).size !== ipv4.length || new Set(domains).size !== domains.length) fail();
    return { id, name, host, ports: [first, last], apps, ipv4, domains, invitation, routes_only: routesOnly };
  }
  function validateRuleCollection(servers, platform, exporting) {
    const apps = servers.flatMap((s) => s.apps), ips = servers.flatMap((s) => s.ipv4), domains = servers.flatMap((s) => s.domains);
    if (apps.length > 1000 || ips.length > 1000 || domains.length > 1000) fail();
    if (!exporting) return;
    const appKey = (v) => platform === 'windows' ? v.toLowerCase() : v;
    if (new Set(apps.map(appKey)).size !== apps.length || new Set(ips).size !== ips.length || new Set(domains).size !== domains.length) fail();
    for (let i = 0; i < servers.length; i++) {
      for (let j = i + 1; j < servers.length; j++) {
        const a = servers[i], b = servers[j];
        if (a.ipv4.some((x) => b.ipv4.some((y) => { const rx = parseIpv4Range(x), ry = parseIpv4Range(y); return rx && ry && ipv4RangeOverlaps(rx, ry); }))) fail();
        if (a.domains.some((x) => b.domains.some((y) => domainsOverlap(x, y)))) fail();
      }
    }
  }
  function parseDecoded(raw) {
    if (!plain(raw)) fail();
    const version = intOf(raw.version);
    if (version !== 1 && version !== 2) fail();
    requireKeys(raw, ['format', 'version', 'platform', 'servers'], version === 2 ? ['routing', 'settings'] : ['routing']);
    if (raw.format !== 'miga-user') fail();
    const platform = textOf(raw, 'platform');
    if (platform !== 'windows' && platform !== 'android') fail();
    let settings = null;
    if (has(raw, 'settings')) settings = normalizeSettingsRaw(raw.settings, platform);
    if (!Array.isArray(raw.servers) || raw.servers.length > 100 || raw.servers.length === 0 && settings == null) fail();
    const servers = raw.servers.map((row) => normalizeServerRaw(row, platform, version));
    if (new Set(servers.map((s) => s.id)).size !== servers.length) fail();
    validateRuleCollection(servers, platform, false);
    let routing = null;
    if (has(raw, 'routing')) {
      if (!plain(raw.routing)) fail();
      requireKeys(raw.routing, ['primary', 'split']);
      const primary = textOf(raw.routing, 'primary'), split = boolOf(raw.routing.split);
      if (!servers.some((s) => s.id === primary)) fail();
      routing = { primary, split };
    }
    return { platform, servers, routing, settings, legacy: false, version };
  }
  function wire(pkg, version) {
    const out = { format: 'miga-user', version, platform: pkg.platform };
    if (pkg.settings != null) {
      out.settings = pkg.platform === 'android'
        ? { theme: pkg.settings.theme, strict_full_mode: !!pkg.settings.strict_full_mode }
        : { mss: pkg.settings.mss, log: pkg.settings.log, dns: !!pkg.settings.dns, theme: pkg.settings.theme };
    }
    out.servers = pkg.servers.map((s) => {
      const row = { id: s.id, name: s.name, host: s.host, ports: [s.ports[0], s.ports[1]], apps: s.apps.slice(), ipv4: s.ipv4.slice(), domains: s.domains.slice() };
      if (s.invitation != null) row.invitation = s.invitation;
      if (version === 2 && s.routes_only) row.routes_only = true;
      return row;
    });
    if (pkg.routing != null) out.routing = { primary: pkg.routing.primary, split: !!pkg.routing.split };
    return out;
  }
  function needsV2(pkg) {
    return pkg.settings != null || pkg.servers.some((s) => s.routes_only || s.ports[0] < 1024 ||
      (pkg.platform === 'windows' && (!isPublicHost(s.host) || s.ipv4.some((v) => { const r = parseIpv4Range(v); return !r || !isPublicRange(r); }))));
  }
  function encodePackage(pkg) {
    const probe = wire(pkg, 2);
    let normalized = parseDecoded(probe);
    const version = needsV2(normalized) ? 2 : 1;
    normalized.version = version;
    if (version === 1) normalized = parseDecoded(wire(normalized, 1));
    validateRuleCollection(normalized.servers, normalized.platform, true);
    const json = wire(normalized, version);
    const text = JSON.stringify(json, null, 2);
    return { text, package: normalized, version, json };
  }
  function decodePackage(input) {
    let text;
    if (input instanceof Uint8Array) {
      if (!input.length || input.length > MAX_BYTES) fail(INVALID_PACKAGE);
      try { text = decoder.decode(input); } catch (_) { fail(INVALID_PACKAGE); }
    } else if (typeof input === 'string') {
      if (hasLoneSurrogate(input)) fail(INVALID_PACKAGE);
      const bytes = encoder.encode(input);
      if (!bytes.length || bytes.length > MAX_BYTES) fail(INVALID_PACKAGE);
      text = input;
    } else fail(INVALID_PACKAGE);
    if (text.charCodeAt(0) === 0xFEFF) text = text.slice(1);
    text = text.trim();
    if (text.startsWith('MIGA-INVITE:')) {
      let inv;
      try {
        const S = M.win1412servers;
        inv = S && S.parseInvitation(text);
        if (!inv || inv.kind !== 'invitation') fail(INVALID_PACKAGE);
      } catch (_) { fail(INVALID_PACKAGE); }
      const id = stableGuid('legacy/' + inv.host.toLowerCase() + '/' + inv.firstPort + '/' + inv.lastPort);
      return { platform: 'windows', servers: [{ id, name: inv.host, host: inv.host, ports: [inv.firstPort, inv.lastPort], apps: [], ipv4: [], domains: [], invitation: text, routes_only: false }], routing: null, settings: null, legacy: true, version: 1 };
    }
    let raw;
    try { raw = JSON.parse(text); } catch (_) { fail(INVALID_PACKAGE); }
    try { depthOf(raw, 0); } catch (_) { fail(INVALID_PACKAGE); }
    return parseDecoded(raw);
  }

  // ── Exchange snapshot of the shared editable draft ────────────────────────
  function draftOf(state) {
    const t = state.tunnel || {}, p = state.preferences || {};
    return {
      profiles: clone(t.profiles || []),
      routingMode: t.routingMode === 'full' ? 'full' : 'split',
      splitPrimaryServerId: t.splitPrimaryServerId == null ? null : t.splitPrimaryServerId,
      fullRoutingServerId: t.fullRoutingServerId == null ? null : t.fullRoutingServerId,
      usingRoutingLibrary: !!t.usingRoutingLibrary,
      hasRoutingLibrary: !!t.hasRoutingLibrary,
      lists: clone(state.routes && state.routes.lists || []),
      pendingPackageRouting: clone(t.pendingPackageRouting || null),
      prefs: { mss: String(p && p.mss != null ? p.mss : '1400'), logLevel: p && p.logLevel ? p.logLevel : 'none', dns: !!(p && p.dns) },
      theme: themeLabel(state.themePreference)
    };
  }
  function fingerprintDraft(draft) { return JSON.stringify(draft); }
  function applyDraft(state, draft) {
    const before = draftOf(state), t = state.tunnel, p = state.preferences;
    const changedConfig = JSON.stringify({ ...before, theme: null }) !== JSON.stringify({ ...draft, theme: null });
    const changedTheme = before.theme !== draft.theme;
    if (!changedConfig && !changedTheme) return false;
    t.profiles = clone(draft.profiles);
    t.routingMode = draft.routingMode;
    t.splitPrimaryServerId = draft.splitPrimaryServerId;
    t.fullRoutingServerId = draft.fullRoutingServerId;
    t.usingRoutingLibrary = draft.usingRoutingLibrary;
    t.hasRoutingLibrary = draft.hasRoutingLibrary;
    if (draft.pendingPackageRouting) t.pendingPackageRouting = clone(draft.pendingPackageRouting);
    else delete t.pendingPackageRouting;
    if (state.routes) state.routes.lists = clone(draft.lists);
    if (p) {
      p.mss = String(draft.prefs.mss);
      p.logLevel = draft.prefs.logLevel;
      p.dns = !!draft.prefs.dns;
      p.mssError = '';
    }
    state.themePreference = themePreference(draft.theme);
    t.profileEdits = true;
    if (state.routes && M.win1412routing) {
      M.win1412routing.syncToTunnel(state);
      M.win1412routing.recomputeDirty(state);
    }
    M.win1412tunnel?.reconcileActivation(t);
    if (p && M.win1412settings) M.win1412settings.recomputeDirty(state);
    return true;
  }

  // ── Exchange IDs and effective routes ────────────────────────────────────
  function displayName(server) { return String(server.name == null ? '' : server.name).trim() || String(server.serverIp || ''); }
  function exchangeId(profile) {
    if (profile.sharedId) return profile.sharedId;
    if (profile.profileId) return stableGuid('profile/' + profile.profileId);
    return stableGuid('endpoint/' + String(profile.serverIp || '').toLowerCase() + '/' + profile.controlPortsStart + '/' + profile.controlPortsEnd);
  }
  function invocationProfileAccess(profile) {
    if (!profile.profileId) return null;
    return { profileId: profile.profileId, host: profile.serverIp, firstPort: profile.controlPortsStart, lastPort: profile.controlPortsEnd, admin: !!profile.hasAdministrativeAccess, deviceBound: !!profile.localAdminOnly };
  }
  function parseInvitationIdentity(value) {
    const S = M.win1412servers;
    if (!S || typeof S.parseInvitation !== 'function') throw new Error(INVALID_PACKAGE);
    const inv = S.parseInvitation(value);
    if (!inv || inv.kind !== 'invitation' || !inv.profileId) throw new Error(INVALID_PACKAGE);
    return inv;
  }
  function makeInvitation(profile) {
    return 'MIGA-INVITE:' + JSON.stringify({
      name: displayName(profile), host: profile.serverIp, firstPort: profile.controlPortsStart,
      lastPort: profile.controlPortsEnd, profileId: profile.profileId,
      admin: !!profile.hasAdministrativeAccess, deviceBound: !!profile.localAdminOnly
    });
  }
  function sameAccess(a, b) { return !!a && !!b && a.profileId === b.profileId; }
  function importedId(source, access) {
    return stableGuid('import/' + source.id + '/' + source.host.toLowerCase() + '/' + source.ports[0] + '/' + source.ports[1] + '/' + (access ? access.profileId : 'null') + '/null');
  }
  function sameEndpoint(profile, source) {
    return String(profile.serverIp).toLowerCase() === String(source.host).toLowerCase() && profile.controlPortsStart === source.ports[0] && profile.controlPortsEnd === source.ports[1];
  }
  function sameHost(profile, source) { return String(profile.serverIp).toLowerCase() === String(source.host).toLowerCase(); }

  function effectiveRoutes(draft) {
    const out = [];
    if (draft.routingMode === 'full') return out; // split rules are paused in full mode.
    for (const p of draft.profiles) {
      if (!p.enabled || p.hiddenFromRoutes || p.requiresInvitation) continue;
      const seen = { apps: new Set(), ipv4: new Set(), domains: new Set() };
      const add = (kind, value) => {
        const normalized = normalizeRule(kind, value) || String(value == null ? '' : value).trim();
        if (!normalized) return;
        const key = kind === 'apps' ? normalized.toLowerCase() : normalized;
        if (seen[kind].has(key)) return;
        seen[kind].add(key);
        out.push({ serverId: p.id, kind, value: normalized });
      };
      if (!draft.usingRoutingLibrary || p.manualMode !== false) {
        const r = p.manualRules || {};
        (r.apps || []).forEach((v) => add('apps', v));
        (r.ips || []).forEach((v) => add('ipv4', v));
        (r.domains || []).forEach((v) => add('domains', v));
      }
      if (draft.usingRoutingLibrary) {
        for (const list of draft.lists || []) {
          if (!list) continue;
          const assigned = M.win1412routing?.listAssignments
            ? M.win1412routing.listAssignments(list).get(p.id)
            : (list.enabled && list.targetProfileId === p.id) || list.additionalActiveProfileIds?.includes(p.id);
          if (!assigned) continue;
          (list.apps || []).forEach((v) => add('apps', v));
          (list.ips || []).forEach((v) => add('ipv4', v));
          (list.domains || []).forEach((v) => add('domains', v));
        }
      }
    }
    // RulePlan.EnsureUnambiguous: an exporter cannot silently pick an owner.
    for (let i = 0; i < out.length; i++) {
      for (let j = i + 1; j < out.length; j++) {
        if (out[i].serverId === out[j].serverId || out[i].kind !== out[j].kind) continue;
        if (ruleOverlaps(out[i].kind, out[i].value, out[j].value)) {
          const owners = out.filter((r) => r.kind === out[i].kind && ruleOverlaps(out[i].kind, r.value, out[i].value)).map((r) => displayName(draft.profiles.find((p) => p.id === r.serverId) || {})).filter(Boolean);
          throw new Error('Разрешите пересечения маршрутов перед применением. ' + out[i].value + ' — ' + Array.from(new Set(owners)).join(', '));
        }
      }
    }
    return out;
  }
  function hasIpv6(draft) {
    return draft.profiles.some((p) => ((p.manualRules && p.manualRules.ips) || []).some((v) => String(v).includes(':'))) ||
      (draft.lists || []).some((l) => (l.ips || []).some((v) => String(v).includes(':')));
  }
  function exportPrimary(draft) {
    if (draft.pendingPackageRouting) {
      const pending = draft.profiles.find((p) => p.id === draft.pendingPackageRouting.serverId);
      if (pending) return pending;
    }
    const mainId = draft.routingMode === 'full' ? draft.fullRoutingServerId : draft.splitPrimaryServerId;
    return draft.profiles.find((p) => p.id === mainId) ||
      draft.profiles.find((p) => p.enabled && !p.requiresInvitation && p.profileId) || null;
  }
  function emptySelection() { return { settings: false, routingMode: false, servers: {}, rules: {} }; }
  function hasAnySelection(sel) { return !!(sel && (sel.settings || sel.routingMode || Object.values(sel.servers || {}).some(Boolean) || Object.values(sel.rules || {}).some(Boolean))); }

  function buildExportSelection(draft, selection) {
    const routes = effectiveRoutes(draft).filter((r) => !(r.kind === 'ipv4' && r.value.includes(':')));
    const chosen = routes.filter((r) => selection.rules && selection.rules[ruleKey(r.serverId, r.kind, r.value)]);
    const primary = selection.routingMode ? exportPrimary(draft) : null;
    const rows = [];
    for (const p of draft.profiles) {
      const picked = chosen.filter((r) => r.serverId === p.id);
      if (!(selection.servers && selection.servers[p.id]) && picked.length === 0 && !(primary && primary.id === p.id)) continue;
      rows.push({
        id: exchangeId(p), name: displayName(p), host: p.serverIp, ports: [p.controlPortsStart, p.controlPortsEnd],
        apps: picked.filter((r) => r.kind === 'apps').map((r) => r.value),
        ipv4: picked.filter((r) => r.kind === 'ipv4').map((r) => r.value),
        domains: picked.filter((r) => r.kind === 'domains').map((r) => r.value),
        invitation: null, routes_only: !(selection.servers && selection.servers[p.id])
      });
    }
    let settings = null;
    if (selection.settings) {
      const mss = Number(draft.prefs.mss);
      settings = { mss, log: draft.prefs.logLevel, dns: !!draft.prefs.dns, theme: draft.theme };
    }
    const routing = primary ? { primary: exchangeId(primary), split: draft.pendingPackageRouting ? !!draft.pendingPackageRouting.split : draft.routingMode === 'split' } : null;
    const pkg = { format: 'miga-user', platform: 'windows', servers: rows, routing, settings };
    return encodePackage(pkg);
  }
  function exportModel(state) {
    try {
      const draft = draftOf(state);
      const routes = effectiveRoutes(draft).filter((r) => !(r.kind === 'ipv4' && r.value.includes(':')));
      return { ok: true, draft, routes, primary: exportPrimary(draft) };
    } catch (error) { return { ok: false, error: error.message || INVALID_PACKAGE }; }
  }
  function exportSummary(state) {
    const model = exportModel(state), e = state.exchange;
    if (!e) return 'Выберите данные для экспорта.';
    if (!model.ok) return model.error;
    if (!hasAnySelection(e.exported)) return 'Выберите данные для экспорта.';
    let built;
    try { built = buildExportSelection(model.draft, e.exported); }
    catch (error) { return error.message || INVALID_PACKAGE; }
    let text = built.version === 1
      ? 'miga-user v1 · Совместимо со старыми клиентами.'
      : 'miga-user v2 · Для v1 снимите «Настройки программы». Выберите серверы для всех маршрутов и режима. Оставьте только публичные IPv4 и порты от 1024.';
    text += model.draft.usingRoutingLibrary
      ? '\nИз списков передаются только выбранные правила. Библиотека списков и обычные правила останутся только на этом устройстве.'
      : '\nПередаются только выбранные обычные правила. Библиотека списков и правила из неё останутся только на этом устройстве.';
    if (hasIpv6(model.draft)) text += '\nФормат miga-user не передаёт правила IPv6.';
    if (model.draft.routingMode === 'full') text += '\nПриостановленные правила раздельного режима не передаются.';
    return text;
  }
  function exportCounts(state) {
    const e = state.exchange, sel = e && e.exported; if (!sel) return { settings: 0, routingMode: 0, servers: 0, routes: 0 };
    return { settings: sel.settings ? 1 : 0, routingMode: sel.routingMode ? 1 : 0, servers: Object.values(sel.servers || {}).filter(Boolean).length, routes: Object.values(sel.rules || {}).filter(Boolean).length };
  }
  function anyExport(counts) { return counts.settings + counts.routingMode + counts.servers + counts.routes > 0; }
  function allExportSelection(state) {
    const model = exportModel(state); if (!model.ok) return emptySelection();
    const sel = { settings: true, routingMode: !!model.primary, servers: {}, rules: {} };
    model.draft.profiles.forEach((p) => { sel.servers[p.id] = true; });
    model.routes.forEach((r) => { sel.rules[ruleKey(r.serverId, r.kind, r.value)] = true; });
    return sel;
  }
  function refreshExportSelection(state) {
    const e = state.exchange; if (!e) return false;
    e.exported = emptySelection(); e.exportError = '';
    const model = exportModel(state);
    if (!model.ok) {
      e.exportError = model.error;
      e.notice = { title: 'Экспорт .miga', text: model.error, kind: 'error' };
      return false;
    }
    e.exported = allExportSelection(state);
    return true;
  }

  // ── UserPackageExchange.MatchAsync / SelectImport / PlanAsync ─────────────
  function matchPackage(draft, pkg) {
    const locals = draft.profiles.map((p) => invocationProfileAccess(p));
    const sources = pkg.servers.map((row) => row.invitation == null ? null : parseInvitationIdentity(row.invitation));
    const rows = [];
    for (let index = 0; index < pkg.servers.length; index++) {
      const row = pkg.servers[index], incoming = sources[index];
      const indices = draft.profiles.map((_, i) => i);
      const identical = indices.filter((i) => sameAccess(incoming, locals[i]));
      const derived = importedId(row, incoming);
      const byId = indices.filter((i) => exchangeId(draft.profiles[i]) === derived || (!pkg.legacy && exchangeId(draft.profiles[i]) === row.id));
      const exact = indices.filter((i) => sameEndpoint(draft.profiles[i], row));
      const sameIp = isIpv4Literal(row.host) ? indices.filter((i) => sameHost(draft.profiles[i], row)) : [];
      const compatible = (i) => incoming == null || !draft.profiles[i].profileId || sameAccess(locals[i], incoming);
      const remembered = indices.filter((i) => (draft.profiles[i].packageImportSources || []).includes(derived));
      const prior = remembered.length === 1 ? remembered[0] : null;
      if (remembered.length > 1) { rows.push({ target: null, reason: 'ранее выбранная цель неоднозначна' }); continue; }
      if (prior != null) {
        rows.push(compatible(prior) && (identical.length === 0 || identical.length === 1 && identical[0] === prior)
          ? { target: prior, reason: 'ранее выбранная цель' }
          : { target: null, reason: 'ранее выбранная цель и ключ доступа расходятся' });
      } else if (identical.length === 1 && (byId.length === 0 || byId.includes(identical[0]))) {
        rows.push({ target: identical[0], reason: 'идентичность VPN-доступа' });
      } else if (identical.length > 0) {
        rows.push({ target: null, reason: 'идентичность доступа и ID неоднозначны' });
      } else if (byId.length === 1 && sameHost(draft.profiles[byId[0]], row) && compatible(byId[0])) {
        rows.push({ target: byId[0], reason: 'ID записи сервера' });
      } else if (byId.length > 0) {
        rows.push({ target: null, reason: 'ID, адрес или ключ сервера расходятся' });
      } else if (exact.length === 1 && compatible(exact[0]) && pkg.servers.filter((s) => sameEndpoint(draft.profiles[exact[0]], s)).length === 1) {
        rows.push({ target: exact[0], reason: 'адрес и UDP-порты' });
      } else if (exact.length > 0) {
        rows.push({ target: null, reason: 'адрес и порты неоднозначны или ключ сервера не подтверждён' });
      } else if (sameIp.length === 1 && compatible(sameIp[0]) && pkg.servers.filter((s) => sameHost(draft.profiles[sameIp[0]], s)).length === 1) {
        rows.push({ target: sameIp[0], reason: 'единственный сервер с этим IP' });
      } else if (sameIp.length > 0) {
        rows.push({ target: null, reason: 'IP неоднозначен или ключ сервера не подтверждён' });
      } else {
        rows.push(row.routes_only ? { target: SKIP_ROUTE_TARGET, reason: 'сервер отсутствует' } : { target: NEW_TARGET - index, reason: 'новый сервер' });
      }
    }
    return { rows, localAccess: locals };
  }
  function newTarget(index) { return -1 - index; }
  function importRuleEntries(pkg) {
    const out = [];
    for (const server of pkg.servers) {
      for (const kind of KINDS) {
        if (kind === 'apps' && pkg.platform !== 'windows') continue;
        for (const value of server[kind] || []) out.push({ index: out.length, serverId: server.id, kind, value, key: ruleKey(server.id, kind, value), serverName: server.name });
      }
    }
    return out;
  }
  function selectionForPackage(pkg) {
    const sel = { settings: !!pkg.settings, routingMode: !!pkg.routing, servers: {}, rules: {} };
    pkg.servers.forEach((s) => { if (!s.routes_only) sel.servers[s.id] = true; });
    importRuleEntries(pkg).forEach((r) => { sel.rules[r.key] = true; });
    return sel;
  }
  function selectImport(pkg, selection) {
    const rows = [];
    for (const row of pkg.servers) {
      const includeServer = !row.routes_only && !!(selection.servers && selection.servers[row.id]);
      const entries = importRuleEntries(pkg).filter((r) => r.serverId === row.id);
      const picked = entries.filter((r) => selection.rules && selection.rules[r.key]);
      const primary = selection.routingMode && pkg.routing && pkg.routing.primary === row.id;
      if (!includeServer && picked.length === 0 && !primary) continue;
      rows.push({
        ...clone(row), apps: picked.filter((r) => r.kind === 'apps').map((r) => r.value),
        ipv4: picked.filter((r) => r.kind === 'ipv4').map((r) => r.value),
        domains: picked.filter((r) => r.kind === 'domains').map((r) => r.value),
        invitation: includeServer ? row.invitation : null, routes_only: !includeServer
      });
    }
    return {
      platform: pkg.platform, legacy: pkg.legacy, version: pkg.version, servers: rows,
      routing: selection.routingMode ? clone(pkg.routing) : null,
      settings: selection.settings ? clone(pkg.settings) : null
    };
  }
  function importCounts(state) {
    const e = state.exchange, sel = e && e.selected;
    if (!sel) return { settings: 0, routingMode: 0, servers: 0, routes: 0 };
    return { settings: sel.settings ? 1 : 0, routingMode: sel.routingMode ? 1 : 0, servers: Object.values(sel.servers || {}).filter(Boolean).length, routes: Object.values(sel.rules || {}).filter(Boolean).length };
  }
  function anyImport(counts) { return counts.settings + counts.routingMode + counts.servers + counts.routes > 0; }

  function applyRules(after, pkg, destination, kind, replace, changes, unchanged, skipped) {
    const profileField = PROFILE_FIELD[kind];
    const key = (value) => normalizeRule(kind, value) || String(value == null ? '' : value).trim().toLowerCase();
    const overlaps = (a, b) => ruleOverlaps(kind, a, b);
    const desiredMap = new Map();
    for (const row of pkg.servers) {
      const owner = destination.get(row.id);
      if (!owner) continue;
      if (!desiredMap.has(owner.id)) desiredMap.set(owner.id, new Map());
      const values = desiredMap.get(owner.id);
      for (const incoming of row[kind] || []) values.set(key(incoming), incoming);
    }
    const desiredRules = [];
    for (const [ownerId, values] of desiredMap) for (const [k, incoming] of values) desiredRules.push({ ownerId, key: k, rule: incoming });
    for (let i = 0; i < desiredRules.length; i++) {
      for (let j = i + 1; j < desiredRules.length; j++) {
        if (desiredRules[i].ownerId !== desiredRules[j].ownerId && overlaps(desiredRules[i].key, desiredRules[j].key)) {
          throw new Error('Правило «' + desiredRules[j].rule + '» назначено разным целям. Выберите одну цель для пересекающихся правил.');
        }
      }
    }
    for (const [ownerId] of desiredMap) {
      const owner = after.profiles.find((p) => p.id === ownerId); if (!owner) continue;
      owner.manualRules = owner.manualRules || { apps: [], ips: [], domains: [] };
      const list = owner.manualRules[profileField] || (owner.manualRules[profileField] = []);
      const desiredSet = new Set(desiredMap.get(ownerId).keys());
      const retained = new Set();
      for (const old of list.slice()) {
        const normalized = key(old);
        if ((!replace || desiredSet.has(normalized)) && !retained.has(normalized)) { retained.add(normalized); continue; }
        list.splice(list.indexOf(old), 1);
        changes.push('Удалить ' + old + ' → ' + displayName(owner));
      }
    }
    const localRules = [];
    for (const owner of after.profiles) {
      const list = (owner.manualRules && owner.manualRules[profileField]) || [];
      for (const old of list) localRules.push({ owner, key: key(old), value: old });
    }
    for (const [ownerId, desired] of desiredMap) {
      const owner = after.profiles.find((p) => p.id === ownerId); if (!owner) continue;
      const ownerName = displayName(owner);
      owner.manualRules = owner.manualRules || { apps: [], ips: [], domains: [] };
      const list = owner.manualRules[profileField] || (owner.manualRules[profileField] = []);
      for (const [incomingKey, incoming] of desired) {
        if (localRules.some((rule) => rule.owner === owner && rule.key === incomingKey)) {
          unchanged.push('Маршрут ' + incoming + ' через «' + ownerName + '» уже настроен.'); continue;
        }
        const conflict = localRules.find((rule) => rule.owner !== owner && (rule.key === incomingKey || overlaps(rule.key, incomingKey)));
        if (conflict) {
          if (replace) throw new Error('Правило «' + incoming + '» пересекается с сохранённым назначением другого сервера. Выберите дополнение или другую цель.');
          skipped.push('Маршрут ' + incoming + ' через «' + ownerName + '»: пересекается с маршрутом ' + conflict.value + ' через «' + displayName(conflict.owner) + '».'); continue;
        }
        list.push(incoming); localRules.push({ owner, key: incomingKey, value: incoming });
        changes.push('Добавить маршрут ' + incoming + ' через «' + ownerName + '».');
      }
      owner.manualRuleCount = KINDS.reduce((n, k) => n + ((owner.manualRules[PROFILE_FIELD[k]] || []).length), 0);
    }
  }
  function pendingApplicable(draft, pending) {
    const server = draft.profiles.find((p) => p.id === pending.serverId);
    if (!server || !server.profileId || !server.enabled || server.requiresInvitation) return false;
    if (!pending.split) {
      if (draft.profiles.some((p) => p.enabled && p.requiresInvitation)) return false;
      if (draft.profiles.filter((p) => p.enabled && p.profileId === server.profileId).length !== 1) return false;
    }
    return true;
  }
  function applyPending(draft, pending) {
    const server = draft.profiles.find((p) => p.id === pending.serverId);
    if (!server || !pendingApplicable(draft, pending)) return false;
    draft.routingMode = pending.split ? 'split' : 'full';
    draft.splitPrimaryServerId = server.id;
    draft.fullRoutingServerId = pending.split ? null : server.id;
    draft.pendingPackageRouting = null;
    return true;
  }
  function withNewProfileId(draft) {
    let n = 1, id;
    do { id = 'profile-exchange-' + n++; } while (draft.profiles.some((p) => p.id === id));
    return id;
  }
  function planImport(before, pkg, targets, matching, options) {
    options = options || {};
    if (matching == null) matching = matchPackage(before, pkg);
    if (!Array.isArray(targets) || targets.length !== pkg.servers.length || targets.some((target, index) => {
      const row = pkg.servers[index];
      if (row.routes_only) return target == null || target !== SKIP_ROUTE_TARGET && (target < 0 || target >= before.profiles.length);
      if (target == null || target >= before.profiles.length || target < -pkg.servers.length || target < 0 && pkg.servers[-target - 1].routes_only) return true;
      return false;
    })) throw new Error('Укажите целевой сервер для каждой строки файла.');
    const after = clone(before);
    const destination = new Map();
    const changes = [], unchanged = [], skipped = [], access = [];
    const settingsOf = pkg.settings;
    if (settingsOf != null) {
      after.theme = settingsOf.theme;
      if (pkg.platform === 'windows') {
        const labels = { none: 'Выключено', error: 'Ошибки', warning: 'Предупреждения', info: 'Информация', debug: 'Отладка' };
        const describe = (label, beforeValue, imported, display) => {
          if (beforeValue === imported) unchanged.push(label + ': ' + display(imported));
          else changes.push(label + ': ' + display(beforeValue) + ' → ' + display(imported));
        };
        describe('TCP MSS', Number(after.prefs.mss), settingsOf.mss, (value) => value + ' байт');
        describe('Уровень журнала', after.prefs.logLevel, settingsOf.log, (value) => labels[value] || 'Выключено');
        describe('Встроенный DNS-резолвер', !!after.prefs.dns, !!settingsOf.dns, (value) => value ? 'включён' : 'выключен');
        after.prefs.mss = String(settingsOf.mss); after.prefs.logLevel = settingsOf.log; after.prefs.dns = !!settingsOf.dns;
      } else if (settingsOf.strict_full_mode != null) skipped.push('Строгий режим применяется в Android.');
    }
    const groups = new Map();
    targets.forEach((target, index) => { if (target === SKIP_ROUTE_TARGET) return; if (!groups.has(target)) groups.set(target, []); groups.get(target).push(index); });
    const usedIds = new Set(after.profiles.map(exchangeId));
    const stagedAccess = new Set();
    const addAccess = (server, value) => {
      const identity = parseInvitationIdentity(value);
      if (stagedAccess.has(identity.profileId)) throw new Error('Один VPN-доступ назначен нескольким новым серверам. Выберите одну цель для этих строк.');
      stagedAccess.add(identity.profileId);
      server.profileId = identity.profileId;
      server.enabled = true; server.requiresInvitation = false;
      server.hasAdministrativeAccess = !!identity.admin; server.localAdminOnly = !!identity.deviceBound;
      server.connectionStatus = 'Приглашение будет добавлено после применения изменений.';
      access.push({ server, invitation: value });
      changes.push('Добавить VPN-доступ «' + displayName(server) + '»');
    };
    for (const [target, groupIndexes] of groups) {
      const rows = groupIndexes.map((index) => pkg.servers[index]);
      let server;
      if (target >= 0) {
        server = after.profiles[target];
        const invitations = rows.filter((row) => row.invitation != null);
        if (invitations.length > 0) {
          const firstIdentity = parseInvitationIdentity(invitations[0].invitation);
          const sameAll = invitations.every((row) => sameAccess(parseInvitationIdentity(row.invitation), firstIdentity));
          if (server.requiresInvitation && invitations.every((row) => sameEndpoint(server, row)) && sameAll) {
            if (matching.localAccess.some((local) => sameAccess(firstIdentity, local))) skipped.push('Приглашение для «' + displayName(server) + '»: этот доступ уже используется другим сервером.');
            else addAccess(server, invitations[0].invitation);
          } else {
            const local = matching.localAccess[target] || null;
            if (!invitations.every((row) => sameAccess(parseInvitationIdentity(row.invitation), local))) skipped.push('Приглашение для «' + displayName(server) + '»: сохраняется текущий доступ.');
            else unchanged.push('Доступ к серверу «' + displayName(server) + '» уже добавлен.');
          }
        }
        const targetName = displayName(server), endpoint = server.serverIp + ':' + server.controlPortsStart + '–' + server.controlPortsEnd;
        for (const row of rows.filter((r) => !r.routes_only)) {
          unchanged.push(row.name === targetName && sameEndpoint(server, row)
            ? 'Сервер «' + targetName + '» (' + endpoint + ') уже в списке.'
            : 'Запись «' + row.name + '» сопоставлена с «' + targetName + '» (' + endpoint + '). Имя и адрес сохранённого сервера останутся прежними.');
        }
      } else {
        const source = pkg.servers[-target - 1];
        const identity = source.invitation == null ? null : parseInvitationIdentity(source.invitation);
        if (matching.localAccess.some((local) => sameAccess(identity, local))) throw new Error('VPN-доступ «' + source.name + '» уже есть. Выберите сервер из списка.');
        let id = source.id;
        if (usedIds.has(id)) { id = importedId(source, identity); if (usedIds.has(id)) throw new Error('Сервер «' + source.name + '» уже добавлен. Выберите его из списка.'); }
        usedIds.add(id);
        server = {
          id: withNewProfileId(after), profileId: null, name: source.name, serverIp: source.host, enabled: false,
          hiddenFromRoutes: false, requiresInvitation: true, sharedId: id, manualRuleCount: 0,
          manualRules: { apps: [], ips: [], domains: [] }, manualMode: true, listBindings: {}, isBusy: false, isDirty: false,
          localAdminOnly: false, hasAdministrativeAccess: false, controlPortsStart: source.ports[0], controlPortsEnd: source.ports[1],
          connectionStatus: 'Для подключения потребуется приглашение.', packageImportSources: []
        };
        after.profiles.push(server);
        const endpoint = source.host + ':' + source.ports[0] + '–' + source.ports[1];
        changes.push(source.invitation == null
          ? 'Добавить сервер «' + source.name + '» (' + endpoint + '). Для подключения потребуется приглашение.'
          : 'Добавить сервер «' + source.name + '» (' + endpoint + ').');
        if (source.invitation != null) addAccess(server, source.invitation);
        if (rows.some((row) => row.invitation != null && !sameAccess(parseInvitationIdentity(row.invitation), identity))) skipped.push('Другие приглашения для «' + source.name + '»: используется приглашение выбранной записи.');
      }
      for (const index of groupIndexes) {
        const row = pkg.servers[index];
        if (!pkg.legacy && !row.routes_only && matching.rows[index].target !== target) {
          const sourceId = importedId(row, row.invitation == null ? null : parseInvitationIdentity(row.invitation));
          for (const previous of after.profiles.filter((p) => p !== server)) {
            if ((previous.packageImportSources || []).includes(sourceId)) {
              previous.packageImportSources = previous.packageImportSources.filter((v) => v !== sourceId);
              if (!previous.packageImportSources.length) delete previous.packageImportSources;
            }
          }
          server.packageImportSources = server.packageImportSources || [];
          if (!server.packageImportSources.includes(sourceId)) {
            server.packageImportSources.push(sourceId);
            changes.push('Запомнить сопоставление «' + row.name + '» с сервером «' + displayName(server) + '».');
          }
        }
        destination.set(row.id, server);
      }
    }
    for (const row of pkg.servers) {
      const index = pkg.servers.indexOf(row);
      if (targets[index] === SKIP_ROUTE_TARGET) skipped.push('Маршруты для «' + row.name + '»: сервер отсутствует или пропущен.');
    }
    if (before.usingRoutingLibrary && pkg.servers.some((row) => row.apps.length || row.ipv4.length || row.domains.length)) {
      changes.push('Импорт изменит ручные правила. Списки и их назначения сохранятся. Выключенные ручные правила останутся выключенными.');
    }
    const foreignApps = pkg.platform === 'windows' ? 0 : pkg.servers.reduce((n, s) => n + s.apps.length, 0);
    if (!pkg.legacy) {
      if (pkg.platform === 'windows') applyRules(after, pkg, destination, 'apps', false, changes, unchanged, skipped);
      applyRules(after, pkg, destination, 'ipv4', false, changes, unchanged, skipped);
      applyRules(after, pkg, destination, 'domains', false, changes, unchanged, skipped);
    }
    const applyRouting = options.applyRouting !== false;
    const applyPendingRouting = options.applyPendingRouting !== false;
    if (applyRouting && pkg.routing && destination.has(pkg.routing.primary)) {
      const server = destination.get(pkg.routing.primary);
      const mode = pkg.routing.split ? 'split' : 'full';
      const description = 'Основной сервер «' + displayName(server) + '», режим ' + (pkg.routing.split ? 'раздельный' : 'полный');
      const already = !after.pendingPackageRouting && after.routingMode === mode && server.profileId && server.enabled && !server.requiresInvitation &&
        (mode === 'split' ? after.splitPrimaryServerId === server.id : after.fullRoutingServerId === server.id);
      if (already) unchanged.push(description);
      else {
        if (!server.sharedId) server.sharedId = exchangeId(server);
        const pending = { serverId: server.id, split: !!pkg.routing.split };
        after.pendingPackageRouting = clone(pending);
        if (pendingApplicable(after, pending)) {
          applyPending(after, pending);
          changes.push('Установить: ' + description + '.');
        } else if (before.pendingPackageRouting && before.pendingPackageRouting.serverId === server.id && before.pendingPackageRouting.split === pending.split) {
          unchanged.push('Выбор уже сохранён до подключения сервера: ' + description + '.');
        } else {
          changes.push('Сохранить выбор: ' + description + '. Он вступит в силу, когда сервер будет включён и получит приглашение.');
        }
      }
    } else if (applyRouting && pkg.routing) {
      skipped.push('Основной сервер и режим маршрутизации: сервер из файла не выбран.');
    } else if (applyPendingRouting && after.pendingPackageRouting && applyPending(after, after.pendingPackageRouting)) {
      changes.push('Применить ранее подтверждённый выбор основного сервера');
    } else if (applyPendingRouting && access.length > 0) {
      const first = access[0].server;
      const beforeHadProfiles = before.profiles.length > 0;
      if (!beforeHadProfiles && first.enabled && !first.requiresInvitation && first.profileId && !after.profiles.some((p) => p.enabled && p.requiresInvitation)) {
        after.routingMode = 'full'; after.splitPrimaryServerId = first.id; after.fullRoutingServerId = first.id;
        changes.push('Основной сервер «' + displayName(first) + '», режим полный');
      }
    }
    return {
      afterDraft: after, changes, unchanged, skipped, theme: pkg.settings ? pkg.settings.theme : null,
      foreignApps, includesRoutingMode: applyRouting && !!pkg.routing && destination.has(pkg.routing.primary)
    };
  }

  // ── Import page state and actions ─────────────────────────────────────────
  function flash(e, text, kind, title) { e.notice = { title: title || 'Импорт .miga', text, kind: kind || 'information' }; }
  function invalidateImport(e) { e.revision = (e.revision || 0) + 1; e.preview = null; e.groups = []; e.previewChanges = 0; e.warning = ''; e.error = ''; e.notice = null; }

  function refreshImportPreview(state) {
    const e = state.exchange; if (!e || !e.loaded || !e.source) return false;
    invalidateImport(e);
    const draft = draftOf(state);
    const selectedPackage = selectImport(e.source, e.selected);
    if (selectedPackage.servers.length === 0 && selectedPackage.settings == null) {
      e.selectedPackage = null; e.matching = null; e.targets = []; e.warning = 'Выберите данные для импорта.';
      flash(e, e.warning, 'information'); return false;
    }
    e.selectedPackage = selectedPackage;
    const matching = matchPackage(draft, selectedPackage);
    e.matching = matching;
    const targets = [];
    e.targets = [];
    for (let index = 0; index < selectedPackage.servers.length; index++) {
      const row = selectedPackage.servers[index], match = matching.rows[index];
      let target = match.target;
      const hasChoice = has(e.targetChoices, row.id);
      const choice = hasChoice ? e.targetChoices[row.id] : null;
      if (target == null && hasChoice) {
        if (choice === NEW_TARGET) target = row.routes_only ? null : newTarget(index);
        else if (choice !== '') target = choice;
      }
      if (match.target == null) e.targets.push({ index, serverId: row.id, name: row.name, host: row.host, first: row.ports[0], last: row.ports[1], routesOnly: row.routes_only, reason: match.reason, choice: hasChoice ? choice : null });
      targets.push(target);
    }
    if (targets.some((target) => target == null)) {
      e.warning = 'Выберите цели для неоднозначных записей, чтобы увидеть все изменения.';
      flash(e, e.warning, 'warning'); return false;
    }
    try {
      const applyPendingRouting = !!(selectedPackage.routing || (e.source.routing == null && selectedPackage.servers.some((row) => row.invitation != null)));
      const plan = planImport(draft, selectedPackage, targets, matching, { applyRouting: true, applyPendingRouting });
      const changes = plan.changes.slice(), unchanged = plan.unchanged.slice(), skipped = plan.skipped.slice();
      if (plan.theme) {
        if (plan.theme === draft.theme) unchanged.push('Тема: ' + themeDisplay(plan.theme));
        else changes.push('Тема: ' + themeDisplay(draft.theme) + ' → ' + themeDisplay(plan.theme));
      }
      const foreignApps = e.source.platform === 'android' ? e.source.servers.reduce((n, s) => n + s.apps.length, 0) : 0;
      if (foreignApps > 0) skipped.push('Назначения приложений Android (' + foreignApps + ')');
      e.preview = plan; e.previewFingerprint = fingerprintDraft(draft); e.previewRevision = e.revision;
      e.groups = [
        { key: 'changes', title: 'Будет импортировано', entries: changes },
        { key: 'unchanged', title: 'Без изменений', entries: unchanged },
        { key: 'skipped', title: 'Будет пропущено', entries: skipped }
      ].filter((group) => group.entries.length > 0);
      e.previewChanges = changes.length;
      if (!changes.length) flash(e, 'Изменений для импорта нет.', 'information');
      return true;
    } catch (error) {
      e.preview = null; e.groups = []; e.warning = ''; e.error = error.message || INVALID_PACKAGE;
      flash(e, e.error, 'error'); return false;
    }
  }

  function loadDocument(state, name) {
    const e = state.exchange;
    e.file = name || e.file; e.preview = null; e.groups = []; e.previewChanges = 0; e.matching = null; e.targets = []; e.selectedPackage = null;
    e.importSelectionDisabled = false; e.targetChoices = {}; e.notice = null; e.warning = ''; e.error = ''; e.revision = (e.revision || 0) + 1;
    try {
      if (!name || !has(e.documents, name)) throw new Error('Файл недоступен.');
      const pkg = decodePackage(e.documents[name]);
      const person = pkg.servers.length === 1 && !pkg.settings && !pkg.routing ? pkg.servers[0] : null;
      if (person && person.invitation && !person.routes_only && !person.apps.length && !person.ipv4.length &&
          !person.domains.length && M.win1412servers?.openUnifiedInvitation) {
        e.source = null; e.loaded = false; e.selected = emptySelection();
        return M.win1412servers.openUnifiedInvitation(state, {
          value: person.invitation, source: 'Exchange', name: pkg.legacy ? undefined : person.name
        });
      }
      e.source = pkg; e.loaded = true; e.selected = selectionForPackage(pkg);
      refreshImportPreview(state);
      return true;
    } catch (error) {
      e.source = null; e.loaded = false; e.selected = emptySelection(); e.file = name || e.file;
      flash(e, error.message || INVALID_PACKAGE, 'error'); return false;
    }
  }
  function resetImport(state) {
    const e = state.exchange;
    e.loaded = false; e.file = null; e.source = null; e.selectedPkg = null; e.selectedPackage = null; e.matching = null; e.targets = []; e.targetChoices = {};
    invalidateImport(e); e.importSelectionDisabled = false; e.previewChanges = 0; e.revision = (e.revision || 0) + 1;
  }

  function seedExchangeDraft(state) {
    if (!state || !state.scenarioId || !state.scenarioId.startsWith('exchange-')) return;
    if (!state.tunnel || !Array.isArray(state.tunnel.profiles) || state.tunnel.profiles.length < 2) return;
    const t = state.tunnel, p0 = t.profiles[0], p1 = t.profiles[1];
    t.routingMode = 'split'; t.splitPrimaryServerId = p0.id; t.fullRoutingServerId = null;
    t.usingRoutingLibrary = true; t.hasRoutingLibrary = true;
    for (const p of t.profiles) {
      p.enabled = true; p.requiresInvitation = false; p.profileId = p.profileId || stableHex('fixture-access/' + p.id);
      p.hiddenFromRoutes = false; p.manualRules = { apps: [], ips: [], domains: [] }; p.manualRuleCount = 0; p.manualMode = true;
      p.localAdminOnly = false; p.hasAdministrativeAccess = false; p.isDirty = false; delete p.packageImportSources;
    }
    state.routes.lists = [
      { id: 'route-telegram', name: 'Telegram', enabled: true, targetProfileId: p0.id, apps: ['telegram.exe'], domains: ['t.me'], ips: ['203.0.113.10'] },
      { id: 'route-openai', name: 'OpenAI', enabled: true, targetProfileId: p1.id, apps: ['chatgpt.exe'], domains: ['openai.example'], ips: ['198.51.100.20'] }
    ];
    state.routes.applied = clone(state.routes.lists);
    state.routes.dirty = false; state.routes.externalDirty = false; state.routes.manual = null; state.routes.search = ''; state.routes.filter = 'all';
    if (M.win1412routing) M.win1412routing.syncToTunnel(state);
    t.saved = clone({ routingMode: t.routingMode, splitPrimaryServerId: t.splitPrimaryServerId, fullRoutingServerId: t.fullRoutingServerId, usingRoutingLibrary: t.usingRoutingLibrary, ruleLists: t.ruleLists });
    t.runningRoutingMode = t.routingMode; t.profileEdits = false; t.exchangeNeedsReload = false; t.applyingConfiguration = false;
    if (state.preferences) {
      state.preferences.mss = '1400'; state.preferences.logLevel = 'none'; state.preferences.dns = true;
      state.preferences.saved = { mss: '1400', protocol: state.preferences.protocol || 'auto', dns: true, logLevel: 'none' };
      state.preferences.dirty = false; state.preferences.externalDirty = false; state.preferences.mssError = '';
    }
  }

  function buildSyntheticDocuments(state) {
    const documents = Object.create(null), files = [];
    const add = (name, text) => { files.push(name); documents[name] = text; };
    const draft = draftOf(state);
    const all = { settings: true, routingMode: !!exportPrimary(draft), servers: {}, rules: {} };
    draft.profiles.forEach((p) => { all.servers[p.id] = true; });
    effectiveRoutes(draft).filter((r) => !(r.kind === 'ipv4' && r.value.includes(':'))).forEach((r) => { all.rules[ruleKey(r.serverId, r.kind, r.value)] = true; });
    const whole = buildExportSelection(draft, all);

    const profileDoc = decodePackage(whole.text);
    if (profileDoc.settings) { profileDoc.settings.mss = 1380; profileDoc.settings.dns = false; }
    if (profileDoc.servers[0]) profileDoc.servers[0].domains.push('new.example');
    const profileText = encodePackage(profileDoc).text;
    add('miga-profile-пример.miga', profileText);

    const routesOnly = { settings: false, routingMode: false, servers: {}, rules: clone(all.rules) };
    const routesDoc = decodePackage(buildExportSelection(draft, routesOnly).text);
    if (routesDoc.servers[0]) routesDoc.servers[0].domains.push('imported.example');
    add('miga-routes-пример.miga', encodePackage(routesDoc).text);

    const idA = stableGuid('fixture/unresolved-a'), idB = stableGuid('fixture/unresolved-b'), idC = stableGuid('fixture/oslo-new');
    const unresolved = {
      format: 'miga-user', version: 2, platform: 'windows',
      servers: [
        { id: idA, name: 'Спорный узел A', host: '203.0.113.10', ports: [10000, 15000], apps: ['shared-a.exe'], ipv4: [], domains: [] },
        { id: idB, name: 'Спорный узел B', host: '203.0.113.10', ports: [10000, 15000], apps: ['shared-b.exe'], ipv4: [], domains: [] },
        { id: idC, name: 'Осло · тест', host: '203.0.113.50', ports: [10000, 15000], apps: ['new-app.exe'], ipv4: [], domains: ['oslo.example'] }
      ]
    };
    add('miga-unresolved-пример.miga', encodePackage(unresolved).text);

    const android = {
      format: 'miga-user', version: 2, platform: 'android',
      settings: { theme: 'Dark', strict_full_mode: true },
      servers: [{ id: stableGuid('fixture/android-server'), name: 'Android-узел', host: '198.51.100.24', ports: [10000, 15000], apps: ['org.example.android', 'org.example.extra'], ipv4: ['198.51.100.23'], domains: ['android.example'] }]
    };
    add('miga-android-пример.miga', encodePackage(android).text);

    const inviteProfile = {
      name: 'Осло · приглашение', serverIp: '203.0.113.60', controlPortsStart: 11000, controlPortsEnd: 12000,
      profileId: stableHex('fixture/invite-access'), hasAdministrativeAccess: false, localAdminOnly: false
    };
    const invited = {
      format: 'miga-user', version: 2, platform: 'windows',
      servers: [{ id: stableGuid('fixture/invited-server'), name: inviteProfile.name, host: inviteProfile.serverIp, ports: [11000, 12000], apps: ['oslo.exe'], ipv4: ['203.0.113.60'], domains: ['oslo.example'], invitation: makeInvitation(inviteProfile) }]
    };
    add('miga-invite-пример.miga', encodePackage(invited).text);
    const personal = { ...invited, servers: [{ ...invited.servers[0], name: 'Осло · личное приглашение', apps: [], ipv4: [], domains: [] }] };
    add('miga-personal-invite-пример.miga', encodePackage(personal).text);
    add('miga-damaged.miga', '{ "format": "miga-user", "version": 2, ');
    return { documents, files };
  }

  function create(state) {
    const id = state.scenarioId || '';
    let docs;
    if (id.startsWith('exchange-')) {
      seedExchangeDraft(state);
      docs = buildSyntheticDocuments(state);
    } else {
      // Other screens also own an Import/Export entry. Keep their shared draft intact;
      // the sample files for that entry are built against isolated synthetic profiles.
      const makeProfile = (profileId, name, host) => ({
        id: profileId, profileId: stableHex('sample-access/' + profileId), name, serverIp: host, enabled: true,
        requiresInvitation: false, hiddenFromRoutes: false, controlPortsStart: 10000, controlPortsEnd: 15000,
        manualRules: { apps: [], ips: [], domains: [] }, manualRuleCount: 0, manualMode: true,
        localAdminOnly: false, hasAdministrativeAccess: false, isDirty: false, listBindings: {}
      });
      const shadow = {
        scenarioId: 'exchange-import-dark', themePreference: 'dark',
        tunnel: {
          profiles: [makeProfile('profile-exchange-sample-1', 'Стокгольм · тест', '203.0.113.10'), makeProfile('profile-exchange-sample-2', 'Хельсинки · тест', '198.51.100.24')],
          routingMode: 'split', splitPrimaryServerId: 'profile-exchange-sample-1', fullRoutingServerId: null,
          usingRoutingLibrary: false, hasRoutingLibrary: true, ruleLists: []
        },
        routes: { lists: [] }, preferences: { mss: '1400', logLevel: 'none', dns: true }
      };
      seedExchangeDraft(shadow);
      docs = buildSyntheticDocuments(shadow);
    }
    const e = {
      tab: id === 'exchange-export-dark' || id === 'exchange-export-light' ? 'export' : 'import',
      file: null, loaded: false, source: null, selected: emptySelection(), exported: emptySelection(),
      dialog: null, notice: null, preview: null, groups: [], previewChanges: 0, lastExport: null,
      files: docs.files.slice(), documents: docs.documents,
      matching: null, selectedPackage: null, targets: [], targetChoices: {}, revision: 0, warning: '', error: '', exportError: '',
      exportFilename: 'miga-settings.miga'
    };
    state.exchange = e;
    if (e.tab === 'export') refreshExportSelection(state);
    if (id === 'exchange-import-loaded-dark' || id === 'exchange-import-light') loadDocument(state, 'miga-profile-пример.miga');
    if (id === 'exchange-unresolved-dark') loadDocument(state, 'miga-unresolved-пример.miga');
    return e;
  }

  function invalidateExportError(state) { const e = state.exchange; e.exportError = ''; e.notice = null; }

  function handleChange(state, el) {
    const e = state.exchange, kind = el && el.dataset && el.dataset.change;
    if (!e || !kind || !kind.startsWith('1412-ex-')) return false;
    if (kind.startsWith('1412-ex-import-') && e.importSelectionDisabled) return true;
    const key = el.dataset.key || '', checked = !!el.checked;
    if (kind === '1412-ex-import-settings') { e.selected.settings = checked; refreshImportPreview(state); return true; }
    if (kind === '1412-ex-import-routing') { e.selected.routingMode = checked; refreshImportPreview(state); return true; }
    if (kind === '1412-ex-import-server') { e.selected.servers[key] = checked; refreshImportPreview(state); return true; }
    if (kind === '1412-ex-import-rule') { e.selected.rules[key] = checked; refreshImportPreview(state); return true; }
    if (kind === '1412-ex-import-group') {
      if (key === 'servers') for (const id of Object.keys(e.selected.servers)) e.selected.servers[id] = checked;
      else {
        for (const id of Object.keys(e.selected.rules)) e.selected.rules[id] = checked;
        if (e.source && e.source.routing) e.selected.routingMode = checked;
      }
      refreshImportPreview(state); return true;
    }
    if (kind === '1412-ex-import-target') {
      const id = el.dataset.serverId;
      e.targetChoices[id] = el.value === '' ? '' : (el.value === 'new' ? NEW_TARGET : (el.value === 'skip' ? SKIP_ROUTE_TARGET : Number(el.value)));
      refreshImportPreview(state); return true;
    }
    if (kind === '1412-ex-export-settings') { e.exported.settings = checked; invalidateExportError(state); return true; }
    if (kind === '1412-ex-export-routing') { e.exported.routingMode = checked; invalidateExportError(state); return true; }
    if (kind === '1412-ex-export-server') { e.exported.servers[key] = checked; invalidateExportError(state); return true; }
    if (kind === '1412-ex-export-rule') { e.exported.rules[key] = checked; invalidateExportError(state); return true; }
    if (kind === '1412-ex-export-group') {
      if (key === 'servers') for (const id of Object.keys(e.exported.servers)) e.exported.servers[id] = checked;
      else {
        for (const id of Object.keys(e.exported.rules)) e.exported.rules[id] = checked;
        if (exportPrimary(draftOf(state))) e.exported.routingMode = checked;
      }
      invalidateExportError(state); return true;
    }
    if (kind === '1412-ex-export-filename') { e.exportFilename = String(el.value || ''); return true; }
    return false;
  }

  function currentExportPackage(state) {
    const e = state.exchange, model = exportModel(state);
    if (!model.ok) throw new Error(model.error);
    if (!hasAnySelection(e.exported)) throw new Error('Выберите данные для экспорта.');
    return buildExportSelection(model.draft, e.exported);
  }
  function needsExportConfirm(state) {
    const draft = draftOf(state);
    return !!state.routes || hasIpv6(draft) || draft.routingMode === 'full';
  }
  function normalizeExportFilename(name) {
    let v = String(name == null ? '' : name).trim();
    if (!v) return { error: 'Укажите имя файла .miga.' };
    if (/[\\/:*?"<>|]/.test(v) || v === '.' || v === '..') return { error: 'Укажите имя файла .miga без пути.' };
    if (!/\.miga$/i.test(v)) v += '.miga';
    if (v.length > 120) return { error: 'Имя файла слишком длинное.' };
    return { name: v };
  }

  function handleAction(state, action, el) {
    const e = state.exchange; if (!e || !action || !action.startsWith('1412-ex-')) return false;
    const ds = el && el.dataset ? el.dataset : {};
    if (action === '1412-ex-tab') {
      e.tab = ds.tab === 'export' ? 'export' : 'import'; e.notice = null;
      if (e.tab === 'export') refreshExportSelection(state);
      return true;
    }
    if (action === '1412-ex-choose') { e.dialog = { type: 'file' }; return true; }
    if (action === '1412-ex-dialog-cancel' || action === '1412-ex-export-confirm-cancel' || action === '1412-ex-export-save-cancel') { e.dialog = null; return true; }
    if (action === '1412-ex-export-confirm') { if (e.dialog && e.dialog.type === 'confirm-export') e.dialog = { type: 'save-export', text: e.dialog.pkgText, version: e.dialog.version }; return true; }
    if (action === '1412-ex-choose-file') {
      const file = ds.file || e.files[0]; e.dialog = null;
      if (!has(e.documents, file)) { flash(e, 'Файл недоступен.', 'error'); return true; }
      loadDocument(state, file); return true;
    }
    if (action === '1412-ex-import-all-on' || action === '1412-ex-import-all-off') {
      const checked = action.endsWith('-on'); e.selected.settings = checked && !!e.source.settings; e.selected.routingMode = checked && !!e.source.routing;
      for (const id of Object.keys(e.selected.servers)) e.selected.servers[id] = checked;
      for (const id of Object.keys(e.selected.rules)) e.selected.rules[id] = checked;
      refreshImportPreview(state); return true;
    }
    if (action === '1412-ex-export-all-on' || action === '1412-ex-export-all-off') {
      const checked = action.endsWith('-on'); e.exported = allexport(state, checked); invalidateExportError(state); return true;
    }
    if (action === '1412-ex-import-save') {
      if (!e.preview) return true;
      if (fingerprintDraft(draftOf(state)) !== e.previewFingerprint) {
        e.preview = null; e.groups = []; e.previewChanges = 0; e.matching = null; e.targets = []; e.warning = '';
        e.error = 'Настройки были изменены. Откройте файл и подтвердите новый предпросмотр.'; e.importSelectionDisabled = true; flash(e, e.error, 'error');
        return true;
      }
      if (!e.previewChanges) { flash(e, 'Изменений для импорта нет.', 'information'); return true; }
      const changed = applyDraft(state, e.preview.afterDraft);
      e.preview = null; e.groups = []; e.previewChanges = 0; e.matching = null; e.selectedPackage = null; e.targets = []; e.warning = ''; e.error = '';
      e.importSelectionDisabled = true;
      flash(e, changed ? 'Настройки импортированы. Чтобы записать их, нажмите «Применить изменения».' : 'Конфигурация уже совпадает с файлом.', 'success');
      e.revision = (e.revision || 0) + 1; return true;
    }
    if (action === '1412-ex-import-cancel') { resetImport(state); e.notice = null; return true; }
    if (action === '1412-ex-import-retry') { e.targetChoices = e.targetChoices || {}; refreshImportPreview(state); return true; }
    if (action === '1412-ex-export-save') {
      let built;
      try { built = currentExportPackage(state); } catch (error) { e.exportError = error.message || INVALID_PACKAGE; flash(e, e.exportError, 'error', 'Экспорт .miga'); return true; }
      if (needsExportConfirm(state)) e.dialog = { type: 'confirm-export', text: exportSummary(state), pkgText: built.text, version: built.version };
      else e.dialog = { type: 'save-export', text: built.text, version: built.version };
      return true;
    }
    if (action === '1412-ex-export-save-file') {
      if (!e.dialog || e.dialog.type !== 'save-export') return true;
      const filename = normalizeExportFilename(e.exportFilename);
      if (filename.error) { e.dialog.error = filename.error; return true; }
      e.documents[filename.name] = e.dialog.text;
      if (!e.files.includes(filename.name)) e.files.push(filename.name);
      e.lastExport = filename.name; e.exportFilename = filename.name; e.dialog = null;
      e.notice = { title: 'Экспорт .miga', text: 'Сохранён файл «' + filename.name + '».', kind: 'success' };
      return true;
    }
    if (action === '1412-ex-notice-close') { e.notice = null; return true; }
    if (action === '1412-ex-export-retry') { invalidateExportError(state); refreshExportSelection(state); return true; }
    return false;
  }
  function allexport(state, checked) {
    if (!checked) return emptySelection();
    return allExportSelection(state);
  }
  function handleKey(state, key) {
    const e = state.exchange;
    if (e && key === 'Escape' && e.dialog) { e.dialog = null; return true; }
    return false;
  }
  function onShown(state) {
    if (!state.exchange) return;
    if (state.exchange.tab === 'export') refreshExportSelection(state);
  }
  function preview(state) {
    const e = state.exchange;
    if (!e || !e.loaded) return 'Выберите данные для импорта.';
    if (e.groups && e.groups.length) return e.groups.map((g) => g.title + ': ' + g.entries.join(' ')).join(' ');
    if (e.warning) return e.warning;
    return 'Выберите данные для импорта.';
  }

  M.win1412exchange = {
    create, clone, draftOf, fingerprintDraft, applyDraft, effectiveRoutes, exchangeId, stableGuid, stableHex,
    encodePackage, decodePackage, needsV2, matchPackage, selectImport, planImport, importRuleEntries, ruleKey,
    selectionForPackage, refreshExportSelection, exportModel, exportSummary, exportCounts, anyExport,
    allExportSelection, buildExportSelection, exportPrimary, hasIpv6, preview, importCounts, anyImport,
    refreshImportPreview, seedExchangeDraft, onShown, handleChange, handleAction, handleKey,
    displayName, themeDisplay, NEW_TARGET, SKIP_ROUTE_TARGET, MAX_BYTES, INVALID_PACKAGE,
    serverRows: (state, source) => (source ? source.servers : state.tunnel.profiles).map((p) => ({ id: p.id, label: (p.name || p.serverIp) })),
    routeRows: (state, source) => source ? importRuleEntries(source).map((r) => ({ id: r.key, label: r.value + ' → ' + r.serverName })) : []
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
