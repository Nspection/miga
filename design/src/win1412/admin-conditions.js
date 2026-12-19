/* Windows 1.4.12 — G-10: дополнительные условные команды карточки (site_transfer, server_restart/start).
   Локальная имитация: источник ServerAdministrationCard.CanTransferSite/ShowRestart/Action.NextAction. */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  function caps(record) { return (record && record.access && record.access.capabilities) || {}; }
  function hasSsh(record) { return !!(M.win1412adminmaintenance && M.win1412adminmaintenance.hasConfirmedSsh(record)); }
  function activeChannel(record) {
    if (!record) return null;
    // ActiveFeatures = HasConfirmedSsh ? confirmedSsh : IsDirectConnected ? directFeatures : HasConfirmedVpn ? vpnFeatures : null.
    // record.access.enabled / access.capabilities.management — снимок UI/поддержки, а не признак живого канала.
    if (hasSsh(record)) return { kind: 'ssh', caps: caps(record) };
    const directLive = M.win1412admindirect ? M.win1412admindirect.isDirectConnected(record) : !!(record.directSession && record.directSession.connected === true && record.directSession.alive !== false);
    if (directLive) {
      const f = record.directSession.capabilities || record.directSession.features;
      return { kind: 'direct', caps: f && typeof f === 'object' ? f : caps(record) };
    }
    if (record.hasConfirmedVpn === true) return { kind: 'vpn', caps: caps(record) };
    return null;
  }
  function activeFeatures(record) { return !!activeChannel(record); }
  function supports(record, feature) { const ch = activeChannel(record); return !!(ch && ch.caps && ch.caps[feature] === true); }
  function canTransferSite(record) { return !!record && !hasSsh(record) && supports(record, 'site_transfer'); }
  function canRestart(record) { return supports(record, 'server_restart'); }
  function canStart(record) { return canRestart(record) && record.service && record.service.running === false; }
  function showLegacySshSettings(record) {
    if (!record) return false;
    if (record.legacyActions === true) return true;
    if (!(hasSsh(record) && record.access && record.access.capabilities && record.access.capabilities.management === false)) return false;
    if (M.win1412adminowners) {
      const selected = M.win1412adminowners.activeOwner(record);
      return !!(selected && selected.connected === true && selected.confirmed === true && selected.bindingFingerprint === record.fingerprint);
    }
    return true;
  }
  function view(state, record) {
    let html = '';
    if (canTransferSite(record)) html += `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="transfer-site" data-id="${esc(record.id)}" data-testid="admin-transfer-site">Передать сайт загрузок…</button>`;
    if (!record.maintenanceOnVpnPage && canRestart(record)) html += `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="restart-server" data-id="${esc(record.id)}" data-testid="admin-restart-server">Перезапустить службу</button>`;
    if (!record.maintenanceOnVpnPage && canStart(record)) html += `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="start-service" data-id="${esc(record.id)}" data-testid="admin-start-service">Запустить службу</button>`;
    if (showLegacySshSettings(record)) html += `<button type="button" class="w1412-btn" data-action="1412-sv-admin-action" data-act="legacy-settings" data-id="${esc(record.id)}" data-testid="admin-legacy-settings">Настройки службы…</button>`;
    return html;
  }
  function esc(s) { return String(s == null ? '' : s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }
  M.win1412adminconditions = { activeFeatures, activeChannel, supports, canTransferSite, canRestart, canStart, showLegacySshSettings, view };
})(typeof globalThis !== 'undefined' ? globalThis : this);
