/* Shared, dependency-free render helpers. */
(function (global) {
  'use strict';
  const M = global.Miga = global.Miga || {};
  const { esc, clone } = M.model;
  const C = M.components = {};

  const stroke = (d, width = 1.8) => '<path d="' + d + '" fill="none" stroke="currentColor" stroke-width="' + width + '" stroke-linecap="round" stroke-linejoin="round"/>';
  const I = {
    back: stroke('M20 12H4M11 5 4 12l7 7', 2),
    tunnel: '<g fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M17.3 5.8A8 8 0 1 1 6.7 5.8"/><path d="M12 2v9"/></g>',
    servers: '<g fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M4 3.5h16q1 0 1 1V9q0 1-1 1H4q-1 0-1-1V4.5q0-1 1-1ZM4 14h16q1 0 1 1v4.5q0 1-1 1H4q-1 0-1-1V15q0-1 1-1Z"/><path d="M6 6.75h2M6 17.25h2"/></g>',
    transfer: '<g fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M4 7h16l-4-4M20 17H4l4 4"/></g>',
    routes: '<g fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22v-7L4 7V3m0 0h5m11 0v4l-8 8m8-12h-5"/></g>',
    settings: '<path fill="currentColor" fill-rule="evenodd" d="M19.4 13a7.1 7.1 0 0 0 0-2l2-1.6-2-3.5-2.4 1a7.6 7.6 0 0 0-1.8-1L15 3h-5l-.4 2.9a7.6 7.6 0 0 0-1.8 1l-2.4-1-2 3.5 2 1.6a7.1 7.1 0 0 0 0 2l-2 1.6 2 3.5 2.4-1a7.6 7.6 0 0 0 1.8 1L10 21h5l.3-2.9a7.6 7.6 0 0 0 1.8-1l2.4 1 2-3.5zM12.5 15.5a3.5 3.5 0 1 1 0-7 3.5 3.5 0 0 1 0 7z"/>',
    share: '<path fill="currentColor" fill-rule="evenodd" d="M18 16a3 3 0 0 0-2.5 1.3L8.9 13.5a3 3 0 0 0 0-3l6.6-3.8a3 3 0 1 0-1-1.7L8 8.8a3.5 3.5 0 1 0 0 6.4l6.6 3.8a3.4 3.4 0 1 0 3.4-3z"/>',
    edit: stroke('M4 16 16 4q2-2 4 0t0 4L8 20l-5 1zM14 6l4 4'),
    trash: stroke('M4 6h16M9 6V3h6v3M6 6l1 14q0 1 1 1h8q1 0 1-1l1-14M10 10v7M14 10v7'),
    refresh: stroke('M20 10A8 8 0 0 0 6 6L3 9M3 3v6h6M4 14a8 8 0 0 0 14 4l3-3M21 21v-6h-6'),
    filter: stroke('M3 5h18l-7 8v6l-4 2v-8z'),
    more: '<g fill="currentColor"><circle cx="12" cy="5" r="2"/><circle cx="12" cy="12" r="2"/><circle cx="12" cy="19" r="2"/></g>',
    chevron: stroke('M6 9l6 6 6-6', 1.8),
    search: stroke('M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0M15 15l6 6'),
    close: stroke('M5 5l14 14M5 19 19 5', 2),
    plus: stroke('M5 12h14M12 5v14', 2),
    check: stroke('M5 12l5 5L19 6', 2),
    minus: stroke('M5 12h14', 2),
    warn: stroke('M12 3 2.8 20h18.4zM12 9v5M12 17.2v.2', 1.8),
    info: '<g fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="12" cy="12" r="9"/><path d="M12 11v6M12 7.5v.2" stroke-linecap="round"/></g>',
    wifi: '<path fill="currentColor" d="M2 8.5a16 16 0 0 1 20 0l-2 2.2a12.7 12.7 0 0 0-16 0zM5.7 12.5a10 10 0 0 1 12.6 0l-2 2.2a6.9 6.9 0 0 0-8.6 0zM9.3 16.5a4 4 0 0 1 5.4 0L12 20z"/>',
    battery: '<rect x="2.5" y="6.5" width="17" height="11" rx="2" fill="none" stroke="currentColor" stroke-width="1.6"/><rect x="4.3" y="8.3" width="12" height="7.4" rx="1" fill="currentColor"/><path d="M21 10v4" stroke="currentColor" stroke-width="2" stroke-linecap="round"/>',
    signal: '<path fill="currentColor" d="M2 18h3v3H2zM7 14h3v7H7zM12 10h3v11h-3zM17 5h3v16h-3z"/>',
    clock: '<g fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></g>',
    home: stroke('M3 11 12 3l9 8v9a1 1 0 0 1-1 1h-5v-7H9v7H4a1 1 0 0 1-1-1z'),
    down: stroke('M12 3v18M6 15l6 6 6-6'),
    up: stroke('M12 21V3M6 9l6-6 6 6'),
    play: '<path fill="currentColor" d="M7 4.5v15l12-7.5z"/>',
    doc: stroke('M6 2.5h8l4 4V21H6zM14 2.5V7h4')
  };
  C.icon = (name, size = 24, cls = '') => '<svg class="icon ' + esc(cls) + '" width="' + size + '" height="' + size + '" viewBox="0 0 24 24" aria-hidden="true">' + (I[name] || I.info) + '</svg>';

  C.appIcon = (packageName, size = 40) => {
    let h = 0; for (let i = 0; i < packageName.length; i++) h = (h * 31 + packageName.charCodeAt(i)) >>> 0;
    const hue = h % 360; const label = (M.model.APP_CATALOG.find(([n]) => n === packageName) || [packageName, packageName])[1] || packageName;
    const letter = (label.trim()[0] || packageName.split('.').pop()[0] || '?').toUpperCase();
    const style = 'width:' + size + 'px;height:' + size + 'px;min-width:' + size + 'px;border-radius:' + Math.round(size * 0.28) + 'px;background:hsl(' + hue + ' 65% 91%);color:hsl(' + hue + ' 65% 31%);display:inline-flex;align-items:center;justify-content:center;font-weight:700;font-size:' + Math.round(size * 0.43) + 'px;flex:none';
    return '<span class="app-icon" style="' + style + '" aria-hidden="true">' + esc(letter) + '</span>';
  };

  C.qrSvg = text => globalThis.MigaDesign.invitationQR.svg(String(text || '')) ||
    '<span role="status" style="color:#242424">Приглашение слишком длинное для QR-кода. Скопируйте текст или сохраните файл.</span>';

  C.switchHtml = (on, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('');
    return '<button type="button" class="switch ' + (on ? 'on' : '') + '" role="switch" aria-checked="' + (on ? 'true' : 'false') + '" data-act="' + esc(act) + '"' + ds + (opts.disabled ? ' disabled' : '') + (opts.aria ? ' aria-label="' + esc(opts.aria) + '"' : '') + '><span class="thumb"></span></button>';
  };
  C.checkboxHtml = (checked, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('');
    const cls = 'checkbox ' + (checked ? 'checked' : '');
    const inner = checked ? C.icon('check', 14) : '';
    // An indicator passed with the no-op action sits inside a full-width option button.
    // A nested <button> is invalid HTML and gets split by the parser, so use a span there.
    if (act === 'noop') return '<span class="' + cls + '" role="checkbox" aria-checked="' + (checked ? 'true' : 'false') + '"' + (opts.disabled || opts.enabled === false ? ' style="opacity:.38"' : '') + '>' + inner + '</span>';
    return '<button type="button" class="' + cls + '" role="checkbox" aria-checked="' + (checked ? 'true' : 'false') + '" data-act="' + esc(act) + '"' + ds + (opts.disabled || opts.enabled === false ? ' disabled' : '') + '>' + inner + '</button>';
  };
  C.radioHtml = (checked, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('');
    const cls = 'radio ' + (checked ? 'checked' : '');
    if (act === 'noop') return '<span class="' + cls + '" role="radio" aria-checked="' + (checked ? 'true' : 'false') + '"' + (opts.disabled || opts.enabled === false ? ' style="opacity:.38"' : '') + '></span>';
    return '<button type="button" class="' + cls + '" role="radio" aria-checked="' + (checked ? 'true' : 'false') + '" data-act="' + esc(act) + '"' + ds + (opts.disabled || opts.enabled === false ? ' disabled' : '') + '></button>';
  };
  C.btn = (label, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => data[k] == null ? '' : ' data-' + k + '="' + esc(data[k]) + '"').join('');
    const cls = 'btn ' + (opts.cls || '');
    return '<button type="button" class="' + cls + '" data-act="' + esc(act) + '"' + ds + ' ' + (opts.disabled ? 'disabled' : '') + (opts.id ? ' id="' + esc(opts.id) + '"' : '') + (opts.focus ? ' data-focus="' + esc(opts.focus) + '"' : '') + '>' + (opts.afterLabel ? label + opts.afterLabel : label) + '</button>';
  };
  C.textbtn = (label, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('');
    return '<button type="button" class="textbtn ' + (opts.cls || '') + '" data-act="' + esc(act) + '"' + ds + (opts.disabled ? ' disabled' : '') + (opts.focus ? ' data-focus="' + esc(opts.focus) + '"' : '') + '>' + label + '</button>';
  };
  C.iconbtn = (iconName, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('');
    return '<button type="button" class="iconbtn ' + (opts.cls || '') + '" aria-label="' + esc(opts.aria || iconName) + '" data-act="' + esc(act) + '"' + ds + (opts.disabled ? ' disabled' : '') + '>' + C.icon(iconName, opts.size || 24) + '</button>';
  };
  C.tf = (label, value, bind, opts = {}) => {
    const id = opts.id || ('tf-' + Math.random().toString(36).slice(2, 8));
    const focus = opts.focus || id;
    const attrs = ['data-bind="' + esc(bind) + '"', 'id="' + esc(id) + '"', 'data-focus="' + esc(focus) + '"'];
    if (opts.live) attrs.push('data-live="1"');
    if (opts.disabled) attrs.push('disabled');
    if (opts.placeholder != null) attrs.push('placeholder="' + esc(opts.placeholder) + '"');
    if (opts.inputmode) attrs.push('inputmode="' + esc(opts.inputmode) + '"');
    if (opts.maxlength) attrs.push('maxlength="' + opts.maxlength + '"');
    if (opts.autocomplete) attrs.push('autocomplete="' + esc(opts.autocomplete) + '"');
    if (opts.change) attrs.push('data-change="' + esc(opts.change) + '"');
    if (opts.action) attrs.push('data-action="' + esc(opts.action) + '"');
    let control;
    if (opts.multiline) control = '<textarea ' + attrs.join(' ') + ' rows="' + (opts.rows || 3) + '">' + esc(value == null ? '' : value) + '</textarea>';
    else control = '<input type="' + (opts.password ? 'password' : 'text') + '" value="' + esc(value == null ? '' : value) + '" ' + attrs.join(' ') + '>';
    return '<label class="field"><span class="field-label">' + esc(label) + '</span><span class="tf-wrap ' + (opts.error ? 'error' : '') + ' ' + (opts.disabled ? 'disabled' : '') + '">' + control + '</span>' + (opts.support ? '<span class="support ' + (opts.error ? 'error' : '') + '">' + esc(opts.support) + '</span>' : '') + '</label>';
  };
  C.vpsInput = (label, value, bind, opts = {}) => {
    const attrs = ['data-bind="' + esc(bind) + '"', 'data-focus="' + esc(opts.focus || ('vps-' + Math.random().toString(36).slice(2, 8))) + '"', 'value="' + esc(value == null ? '' : value) + '"'];
    if (opts.disabled) attrs.push('disabled');
    if (opts.placeholder) attrs.push('placeholder="' + esc(opts.placeholder) + '"');
    if (opts.password) attrs.push('type="password"');
    if (opts.maxlength) attrs.push('maxlength="' + opts.maxlength + '"');
    return '<label class="vps-input"><span>' + esc(label) + '</span><input type="' + (opts.password ? 'password' : 'text') + '" ' + attrs.join(' ') + '></label>';
  };
  C.variantPanel = (content, cls = '') => '<div class="variant-panel ' + cls + '">' + content + '</div>';
  C.variantRow = (o) => {
    const ds = Object.keys(o.data || {}).map((k) => ' data-' + k + '="' + esc(o.data[k]) + '"').join('');
    const inner = (o.symbol != null && !o.leadingIcon ? '<span class="variant-symbol ' + (o.avatar ? 'avatar' : '') + '">' + esc(o.symbol) + '</span>' : '') +
      (o.leadingIcon ? C.icon(o.leadingIcon, 20, 'variant-leading') : '') +
      '<span class="grow stack gap4"><span class="vr-label">' + o.label + '</span>' + (o.detail != null ? '<span class="vr-detail">' + o.detail + '</span>' : '') + '</span>' +
      (o.act || o.onclick ? '<span class="vr-chev">›</span>' : '');
    if (o.act) return '<button type="button" class="variant-row ' + (o.avatar ? 'avatar ' : '') + (o.destructive ? 'destructive ' : '') + (o.cls || '') + '" data-act="' + esc(o.act) + '"' + ds + (o.disabled ? ' disabled' : '') + (o.id ? ' id="' + esc(o.id) + '"' : '') + '>' + inner + '</button>';
    return '<div class="variant-row ' + (o.avatar ? 'avatar ' : '') + (o.destructive ? 'destructive ' : '') + (o.cls || '') + '">' + inner + '</div>';
  };
  C.header = (title, opts = {}) => '<div class="header"><div class="header-row">' + (opts.back ? C.iconbtn('back', 'back', {}, { aria: 'Назад' }) : '') + '<div class="header-title ' + (opts.smallTitle ? 'small-autosize' : '') + '">' + esc(title) + '</div>' + (opts.settings ? C.iconbtn('settings', 'openSettings', {}, { aria: 'Настройки' }) : '') + '</div><div class="divider"></div></div>';
  C.vpsHeader = (title, opts = {}) => '<div class="vps-header"><button type="button" class="vps-back" data-act="' + esc(opts.backAct || 'back') + '">‹ Назад</button><div class="vps-header-title">' + esc(title) + (opts.detail ? '<div class="vps-header-sub">' + esc(opts.detail) + '</div>' : '') + '</div>' + (opts.settings ? '<button type="button" class="iconbtn vps-settings" aria-label="Настройки" data-act="openSettings">' + C.icon('settings', 20) + '</button>' : '') + '</div>';
  C.serverHeader = (opts = {}) => '<div class="server-header"><div class="server-header-title">Серверы</div><button type="button" class="server-header-link" data-act="' + esc(opts.backAct || 'back') + '">‹ Назад</button><button type="button" class="server-header-icon" aria-label="Настройки" data-act="openSettings">⚙</button></div>';
  C.vpsTabs = (admin) => '<div class="vps-tabs" role="tablist"><button type="button" role="tab" aria-selected="' + (!admin) + '" class="vps-tab ' + (!admin ? 'selected' : '') + '" data-act="vpsTab" data-admin="0">Мои серверы</button><button type="button" role="tab" aria-selected="' + (!!admin) + '" class="vps-tab ' + (admin ? 'selected' : '') + '" data-act="vpsTab" data-admin="1">Администрирование</button></div>';
  C.vpsTitle = (text, extra = '') => '<div class="vps-title ' + extra + '">' + text + '</div>';
  C.vpsHint = (text) => '<div class="vps-hint">' + text + '</div>';
  C.vpsWarning = (text) => '<div class="vps-warning">' + text + '</div>';
  C.vpsButton = (label, act, data = {}, opts = {}) => {
    const ds = Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('');
    return '<button type="button" class="vps-btn ' + (opts.primary ? 'primary ' : '') + (opts.compact ? 'small ' : '') + (opts.full ? 'full ' : '') + (opts.cls || '') + '" data-act="' + esc(act) + '"' + ds + (opts.disabled ? ' disabled' : '') + '>' + label + '</button>';
  };
  C.vpsPanel = (content) => '<div class="vps-panel">' + content + '</div>';
  C.vpsItem = (name, info, symbol, opts = {}) => '<button type="button" class="vps-item" data-act="' + esc(opts.act || 'noop') + '"' + (opts.data ? Object.keys(opts.data).map((k) => ' data-' + k + '="' + esc(opts.data[k]) + '"').join('') : '') + (opts.disabled ? ' disabled' : '') + '><span class="vps-item-icon ' + (opts.green ? 'green' : '') + '">' + esc(symbol) + '</span><span class="grow"><span class="fs14 medium" style="display:block">' + esc(name) + '</span><span class="vps-hint">' + esc(info) + '</span></span><span class="muted fs20">›</span></button>';
  C.tabs = (items, selected, act, opts = {}) => '<div class="tabrow" role="tablist">' + items.map((it, i) => '<button type="button" role="tab" aria-selected="' + (i === selected) + '" class="tab ' + (i === selected ? 'selected' : '') + '" data-act="' + esc(act) + '" data-index="' + i + '"' + ((opts.disabled && opts.disabled(i)) ? ' disabled' : '') + '>' + esc(it) + '</button>').join('') + '</div>';
  C.divider = '<div class="divider"></div>';

  C.dialog = (title, body, actions, opts = {}) => '<div class="modal-layer ' + (opts.layer || '') + '" data-modal-backdrop="1"><div class="dialog ' + (opts.cls || '') + '" role="dialog" aria-modal="true" aria-label="' + esc(title || '') + '">' + (title ? '<h2 class="dialog-title">' + esc(title) + '</h2>' : '') + '<div class="dialog-body">' + body + '</div>' + (actions ? '<div class="dialog-actions ' + (opts.actionsCls || '') + '">' + actions + '</div>' : '') + '</div></div>';
  C.quickDialog = (title, subtitle, body, opts = {}) => '<div class="modal-layer" data-modal-backdrop="1"><div class="dialog wide" role="dialog" aria-modal="true" aria-label="' + esc(title) + '"><div class="row"><h2 class="dialog-title grow">' + esc(title) + '</h2>' + C.iconbtn('close', opts.closeAct || 'closeModal', {}, { aria: 'Закрыть', size: 20 }) + '</div>' + (subtitle ? '<div class="vps-hint">' + esc(subtitle) + '</div>' : '') + '<div class="dialog-body">' + body + '</div></div></div>';
  C.banner = (tone, title, text, last = '', actions = '') => '<div class="info-banner ' + tone + '"><div class="bold fs17">' + esc(tone === 'ok' ? '✓' : tone === 'warn' ? '↑' : tone === 'error' ? '!' : 'ⓘ') + '</div><div class="grow stack gap4"><div class="fs14 bold">' + esc(title) + '</div><div class="fs13">' + esc(text) + '</div>' + (last ? '<div class="fs12 muted">' + esc(last) + '</div>' : '') + actions + '</div></div>';
  C.empty = (text) => '<div class="muted fs14 center" style="padding:18px 8px">' + esc(text) + '</div>';
  C.fieldGroup = (label, html) => '<div class="field"><span class="field-label">' + esc(label) + '</span>' + html + '</div>';
  C.selectRow = (label, value, act, data = {}, opts = {}) => '<div class="field"><span class="field-label">' + esc(label) + '</span><button type="button" class="selectbox" data-act="' + esc(act) + '"' + Object.keys(data).map((k) => ' data-' + k + '="' + esc(data[k]) + '"').join('') + (opts.disabled ? ' disabled' : '') + '><span class="grow">' + esc(value) + '</span><span class="chev"></span></button></div>';
})(window);
