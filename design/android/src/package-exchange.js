/* Local model of Android package selection, destination matching and preview. */
(function (global) {
  'use strict';
  const M = global.Miga;
  const model = M.model;
  const uuidPattern = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;
  const packageNamePattern = /^[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+$/;
  const badPackage = 'Некорректный или неподдерживаемый пользовательский пакет MIGA';
  const ruleKey = (rule) => JSON.stringify([rule.server, rule.type, rule.value]);
  const host = (value) => typeof value === 'string' && model.ipnum(value) !== null &&
    model.ipv4IntToText(model.ipnum(value)) === value;
  const endpoint = (profile, row) => profile.address === row.host &&
    profile.firstPort === row.first && profile.lastPort === row.last;
  const invitationFor = (profile) => profile.mockInvitation ||
    ['miga2:design', profile.id, profile.address, profile.firstPort, profile.lastPort].join('/');
  const requireThat = (condition) => { if (!condition) throw new Error(badPackage); };

  function fields(value, required, optional = []) {
    requireThat(value && typeof value === 'object' && !Array.isArray(value));
    requireThat(required.every((key) => Object.hasOwn(value, key)));
    requireThat(Object.keys(value).every((key) => required.includes(key) || optional.includes(key)));
  }

  function items(value, valid, canonical = (item) => item) {
    requireThat(Array.isArray(value) && value.every(valid));
    const result = value.map(canonical);
    requireThat(new Set(result).size === result.length);
    return result;
  }

  function decode(text, parseInvitation) {
    const raw = String(text || '');
    if (raw.length > 1048576 || new TextEncoder().encode(raw).length > 1048576) return { tooLong: true };
    const root = JSON.parse(raw.trim());
    requireThat(root && (root.version === 1 || root.version === 2));
    fields(root, ['format', 'version', 'platform', 'servers'], root.version === 2 ? ['routing', 'settings'] : ['routing']);
    requireThat(root.format === 'miga-user' && ['android', 'windows'].includes(root.platform));
    const isAndroid = root.platform === 'android';
    let settings = null;
    if (Object.hasOwn(root, 'settings')) {
      const value = root.settings;
      fields(value, isAndroid ? ['theme', 'strict_full_mode'] : ['theme', 'mss', 'log', 'dns']);
      requireThat(typeof value.theme === 'string' && ['LIGHT', 'DARK', 'SYSTEM'].includes(value.theme.toUpperCase()));
      if (isAndroid) requireThat(typeof value.strict_full_mode === 'boolean');
      else requireThat(Number.isInteger(value.mss) && value.mss >= 1 && value.mss <= 65535 &&
        typeof value.dns === 'boolean' && ['none', 'error', 'warning', 'info', 'debug'].includes(value.log));
      settings = { theme: value.theme.toUpperCase(), strictFullMode: isAndroid ? value.strict_full_mode : undefined };
    }
    requireThat(Array.isArray(root.servers) && root.servers.length <= 100 && (root.servers.length > 0 || settings));
    const rules = [];
    const servers = root.servers.map((row) => {
      fields(row, ['id', 'name', 'host', 'ports', 'apps', 'ipv4', 'domains'], root.version === 2 ? ['invitation', 'routes_only'] : ['invitation']);
      requireThat(typeof row.id === 'string' && uuidPattern.test(row.id) && typeof row.name === 'string' &&
        row.name.trim() && row.name.length <= 80 && !/[\x00-\x1f\x7f-\x9f]/.test(row.name));
      const ports = row.ports;
      requireThat(host(row.host) && Array.isArray(ports) && ports.length === 2 && ports.every(Number.isInteger) &&
        ports[0] >= (root.version === 1 ? 1024 : 1) && ports[1] >= ports[0] && ports[1] <= 65535);
      const routesOnly = row.routes_only === true;
      requireThat(!Object.hasOwn(row, 'routes_only') || typeof row.routes_only === 'boolean');
      if (Object.hasOwn(row, 'invitation')) {
        const invitation = typeof row.invitation === 'string' && parseInvitation(row.invitation);
        requireThat(!routesOnly && invitation && invitation.host === row.host &&
          invitation.first === ports[0] && invitation.last === ports[1]);
      }
      const apps = items(row.apps, (value) => typeof value === 'string' && value.trim() &&
        value.length <= 255 && !/[\x00-\x1f\x7f-\x9f]/.test(value) && (!isAndroid || packageNamePattern.test(value)));
      const ips = items(row.ipv4, (value) => typeof value === 'string' && model.parseIPv4(value), model.canonicalIp);
      const domains = items(row.domains, (value) => typeof value === 'string' && model.validDomainPattern(value), model.normDomain);
      for (const [type, values] of [['app', isAndroid ? apps : []], ['ip', ips], ['domain', domains]]) {
        for (const value of values) rules.push({ server: row.id, type, value });
      }
      return { id: row.id, name: row.name, host: row.host, first: ports[0], last: ports[1],
        invitation: row.invitation || null, routesOnly, apps, ips, domains };
    });
    requireThat(new Set(servers.map((row) => row.id)).size === servers.length);
    for (const group of ['apps', 'domains', 'ips']) requireThat(servers.reduce((count, row) => count + row[group].length, 0) <= 1000);
    let routing = null;
    if (Object.hasOwn(root, 'routing')) {
      fields(root.routing, ['primary', 'split']);
      requireThat(typeof root.routing.split === 'boolean' && servers.some((row) => row.id === root.routing.primary));
      routing = { primary: root.routing.primary, full: !root.routing.split };
    }
    return { schema: 'miga-user/' + root.version, legacy: false, platform: root.platform, servers, rules, settings, routing };
  }

  function selectedRows(pack, selection) {
    const rules = new Set(selection.rules);
    const selectedRules = pack.rules.filter((rule) => rules.has(ruleKey(rule)) && !(pack.platform === 'windows' && rule.type === 'app'));
    const routing = selection.routing ? pack.routing : null;
    return pack.servers.flatMap((row) => {
      const server = !row.routesOnly && selection.servers.includes(row.id);
      const localRules = selectedRules.filter((rule) => rule.server === row.id);
      if (!server && !localRules.length && routing?.primary !== row.id) return [];
      return [{ ...row, rules: localRules, routesOnly: !server, invitation: server ? row.invitation : null }];
    });
  }

  function suggest(profiles, row, legacy) {
    const byId = profiles.filter((profile) => profile.id === row.id);
    const byAccess = profiles.filter((profile) => row.invitation && !profile.requiresInvitation && invitationFor(profile) === row.invitation);
    const byEndpoint = profiles.filter((profile) => endpoint(profile, row));
    const byIp = profiles.filter((profile) => profile.address === row.host);
    const unique = (rows) => [...new Set(rows)];
    const buckets = legacy
      ? [byAccess.filter((profile) => endpoint(profile, row)), byId.filter((profile) => !profile.hiddenFromRoutes && endpoint(profile, row)), byEndpoint.filter((profile) => !profile.hiddenFromRoutes)]
      : [unique([...byId, ...byAccess]), byEndpoint, byIp];
    const candidates = buckets.find((rows) => rows.length) || [];
    if (!candidates.length) return (row.routesOnly ? 'skip:' : 'new:') + row.id;
    const profile = candidates[0];
    if (candidates.length !== 1 || (!legacy && row.invitation && !profile.requiresInvitation &&
        invitationFor(profile) !== row.invitation)) return '';
    return 'local:' + profile.id;
  }

  function freshId(key, occupied) {
    let number = 0;
    for (const char of key) number = (Math.imul(31, number) + char.charCodeAt(0)) >>> 0;
    let id;
    do { id = 'babe0000-0000-4000-8000-' + (++number).toString(16).padStart(12, '0'); }
    while (occupied.has(id));
    occupied.add(id);
    return id;
  }

  function planImport(current, theme, pack, selection, targets) {
    const rows = selectedRows(pack, selection), profiles = current.profiles;
    const dest = Object.fromEntries(rows.map((row) => [row.id, targets[row.id] || suggest(profiles, row, pack.legacy)]));
    const unresolved = rows.filter((row) => !dest[row.id] || (dest[row.id].startsWith('local:') &&
      !profiles.some((profile) => profile.id === dest[row.id].slice(6))));
    const next = model.clone(current);
    if (unresolved.length) return { rows, dest, unresolved, changes: [], next, theme, changed: false };
    const changes = [], mapping = new Map(), incoming = new Map();
    const ids = new Set(next.profiles.map((profile) => profile.id));
    for (const row of rows) {
      const target = dest[row.id];
      if (target === 'skip:' + row.id) { changes.push('Пропустить маршруты для «' + row.name + '»: сервер не найден'); continue; }
      if (target.startsWith('local:')) {
        const profile = next.profiles.find((item) => item.id === target.slice(6));
        mapping.set(row.id, profile);
        changes.push('«' + row.name + '» → «' + profile.name + '»');
        if (row.invitation && profile.requiresInvitation && endpoint(profile, row) && !targets[row.id]) {
          profile.mockInvitation = row.invitation;
          profile.requiresInvitation = false;
          changes.push('Записать клиентское приглашение для «' + profile.name + '»');
        } else if (row.invitation && row.invitation !== invitationFor(profile)) {
          changes.push(profile.requiresInvitation ? 'Приглашение не назначено для «' + profile.name + '»' :
            'Для «' + profile.name + '» сохраняется локальное приглашение');
        }
        continue;
      }
      if (target !== 'new:' + row.id || row.routesOnly) throw new Error('Для маршрутов нужен существующий сервер');
      const id = uuidPattern.test(row.id) && !ids.has(row.id) ? row.id : freshId(row.id, ids);
      ids.add(id);
      const profile = { id, name: row.name, address: row.host, firstPort: row.first, lastPort: row.last,
        secretRef: freshId('access/' + id, ids), mockInvitation: row.invitation, requiresInvitation: !row.invitation,
        enabled: true, hiddenFromRoutes: false };
      next.profiles.push(profile);
      mapping.set(row.id, profile);
      changes.push('«' + row.name + '» → новый «' + row.name + '»');
      if (row.invitation) changes.push('Записать клиентское приглашение для «' + row.name + '»');
    }
    for (const row of rows) {
      const target = mapping.get(row.id);
      if (!target) continue;
      for (const { type, value } of row.rules) {
        const key = type + ':' + value;
        if (incoming.has(key) && incoming.get(key) !== target.id) throw new Error('Правило ' + value + ' назначено разным целям. Укажите одну целевую запись.');
        incoming.set(key, target.id);
        let exists, conflict;
        if (type === 'app') {
          if (!packageNamePattern.test(value)) continue;
          exists = next.assignments[value] === target.id;
          conflict = next.assignments[value] && !exists;
          if (!exists && !conflict) next.assignments[value] = target.id;
        } else if (type === 'domain') {
          const pattern = model.normDomain(value);
          if (!model.validDomainPattern(pattern)) continue;
          exists = next.domainRules.some((rule) => rule.profileId === target.id && model.normDomain(rule.pattern) === pattern);
          conflict = next.domainRules.some((rule) => rule.profileId !== target.id && model.domainOverlap(rule.pattern, pattern));
          if (!exists && !conflict) next.domainRules.push({ id: freshId(key, ids), profileId: target.id, pattern });
        } else {
          const span = model.parseIPv4(value);
          if (!span) continue;
          const expression = model.canonicalIp(value);
          exists = next.ipv4Rules.some((rule) => rule.profileId === target.id && model.canonicalIp(rule.expression) === expression);
          conflict = next.ipv4Rules.some((rule) => {
            const other = model.parseIPv4(rule.expression);
            return rule.profileId !== target.id && other && other.first <= span.last && span.first <= other.last;
          });
          if (!exists && !conflict) next.ipv4Rules.push({ id: freshId(key, ids), profileId: target.id, expression });
        }
        if (conflict) changes.push('Конфликт ' + value + ' — оставить локальный маршрут');
        else if (!exists) changes.push('Добавить ' + value + ' → ' + target.name);
      }
    }
    if (selection.settings && pack.settings) {
      const choice = String(pack.settings.theme || theme).toUpperCase();
      if (choice !== theme) changes.push('Тема: ' + model.themeLabel(theme) + ' → ' + model.themeLabel(choice));
      theme = choice;
      if (typeof pack.settings.strictFullMode === 'boolean') next.full.strict = pack.settings.strictFullMode;
    }
    const primary = selection.routing && pack.routing ? mapping.get(pack.routing.primary) : null;
    if (primary) {
      next.activeProfileId = primary.id;
      next.full.profileId = primary.id;
      next.full.enabled = pack.routing.full;
    } else if (!model.routeProfiles(current).length && rows.length === 1 && rows[0].invitation && !rows[0].rules.length && !pack.routing) {
      const first = mapping.get(rows[0].id);
      if (first) {
        next.activeProfileId = first.id;
        next.full.profileId = first.id;
        next.full.enabled = true;
        changes.push('Основной сервер «' + first.name + '», полный режим для публичного IPv4 TCP/UDP');
      }
    }
    return { rows, dest, unresolved, changes, next, theme, configurationChanged: !model.same(current, next) };
  }

  function encode(settings, theme, selection) {
    const profiles = settings.profiles;
    const primary = selection.routing && model.primaryProfile(settings);
    const plan = model.routePlan(settings);
    if (plan.conflicts.length) throw new Error('Перед экспортом устраните конфликты маршрутов.');
    const rules = new Map();
    const addRule = (server, type, value) => {
      const rule = { server, type, value };
      rules.set(ruleKey(rule), rule);
    };
    for (const [value, server] of Object.entries(plan.apps)) addRule(server, 'app', value);
    for (const [value, server] of Object.entries(plan.domains)) addRule(server, 'domain', value);
    for (const ip of plan.ips) if (model.parseIPv4(ip.text)) addRule(ip.owner, 'ip', model.canonicalIp(ip.text));
    const rows = profiles.flatMap((profile) => {
      const selected = selection.servers.includes(profile.id);
      const chosen = [...rules].filter(([key, rule]) => rule.server === profile.id && selection.rules.includes(key)).map(([, rule]) => rule);
      if (!selected && !chosen.length && primary?.id !== profile.id) return [];
      const row = { id: profile.id, name: profile.name, host: profile.address, ports: [profile.firstPort, profile.lastPort],
        apps: chosen.filter((rule) => rule.type === 'app').map((rule) => rule.value),
        ipv4: chosen.filter((rule) => rule.type === 'ip').map((rule) => rule.value),
        domains: chosen.filter((rule) => rule.type === 'domain').map((rule) => rule.value) };
      if (!selected) row.routes_only = true;
      if (selected && selection.access === profile.id && !profile.requiresInvitation && !profile.hiddenFromRoutes) {
        row.invitation = invitationFor(profile);
      }
      return [row];
    });
    const pack = { format: 'miga-user', version: selection.settings || rows.some((row) => row.routes_only || row.ports[0] < 1024) ? 2 : 1,
      platform: 'android', servers: rows };
    if (selection.settings) {
      const name = theme.toLowerCase();
      pack.settings = { theme: name.charAt(0).toUpperCase() + name.slice(1), strict_full_mode: !!settings.full.strict };
    }
    if (primary && rows.some((row) => row.id === primary.id)) pack.routing = { primary: primary.id, split: !settings.full.enabled };
    requireThat(rows.length || pack.settings);
    return JSON.stringify(pack, null, 2);
  }

  M.packageExchange = { decode, encode, ruleKey, planImport, suggest };
})(window);
