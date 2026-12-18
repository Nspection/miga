/* Import/Export, invitations, package preview, port updates; update source/screen. */
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, model = M.model, X = M.packageExchange, esc = model.esc, fmt = model.formatters;
  const S = M.screens = M.screens || {}, ACT = M.actions = M.actions || {}, MR = M.modalRenderers = M.modalRenderers || {};

  function ensureTransfer() {
    const t = A.ui.transfer;
    if (t.selection == null) t.selection = allExportSelection();
    return t;
  }
  A.ensureTransferSelection = ensureTransfer;
  function transferContext() {
    const inv = !!A.ui.editor && ['ADD', 'ADD_ADMIN', 'SERVER'].includes(A.ui.editor);
    return inv ? (A.ui.invite || (A.ui.invite = { message: '', busy: false })) : (A.ui.transfer || (A.ui.transfer = { tab: 0, selection: null, busy: false, message: '' }));
  }
  function inviteContextMessage(text) {
    if (A.ui.editor !== 'NONE') A.ui.invite.message = text;
    else A.ui.transfer.message = text;
  }
  function profilesForExport() { return A.state.settings.profiles; }
  function exportRulesByProfile() {
    const plan = model.routePlan(A.state.settings), out = {};
    const put = (pid, value, type) => {
      const key = X.ruleKey({ server: pid, type, value });
      const list = out[pid] || (out[pid] = []);
      if (!list.some((item) => item.key === key)) list.push({ key, value, type });
    };
    Object.entries(plan.apps).forEach(([value, pid]) => put(pid, value, 'app'));
    Object.entries(plan.domains).forEach(([value, pid]) => put(pid, value, 'domain'));
    plan.ips.forEach((rule) => put(rule.owner, model.canonicalIp(rule.text), 'ip'));
    return out;
  }
  function allExportSelection() {
    const s = A.state.settings;
    const profiles = profilesForExport().map((p) => p.id);
    const rules = Object.values(exportRulesByProfile()).flat().map((r) => r.key);
    return { settings: true, servers: profiles, routing: !!model.primaryProfile(s), rules, access: null };
  }
  function allExportSelected(sel) { return sel && model.same(allExportSelection(), sel); }

  function packageAllSelection(pack) {
    return { settings: !!pack.settings, servers: pack.servers.filter((s) => !s.routesOnly).map((s) => s.id), routing: !!pack.routing,
      rules: pack.rules.filter((rule) => pack.platform !== 'windows' || rule.type !== 'app').map(X.ruleKey) };
  }
  function parsedInvitation(text) {
    const t = String(text || '').trim();
    const local = /^miga2:design\/([0-9a-f-]+)\/([0-9.]+)\/(\d+)\/(\d+)$/.exec(t);
    if (local) {
      const [, id, address, first, last] = local;
      if (model.ipnum(address) === null || +first < 1 || +last > 65535 || +last < +first) return null;
      return { token: t, id, name: address, host: address, first: +first, last: +last };
    }
    if (t.startsWith('miga3:') || /claim/i.test(t) && t.startsWith('miga3')) return { token: t, name: 'Новый администратор', host: '203.0.113.99', first: 23500, last: 23520, adminOneTime: true };
    if (t === 'miga2:demo-finland-2026') return { token: t, name: 'Финляндия · Хельсинки', host: '198.51.100.10', first: 20000, last: 20020 };
    if (t === 'miga2:demo-prague-2026') return { token: t, name: 'Чехия · Прага', host: '198.51.100.90', first: 24000, last: 24020 };
    if (t === 'miga2:demo-sweden-2026' || t === 'miga2:demo-sweden-new') return { token: t, name: 'Швеция · Стокгольм', host: '203.0.113.80', first: 23000, last: 23020 };
    if (t.startsWith('miga2:')) return { token: t, name: 'Новый сервер', host: '203.0.113.77', first: 23600, last: 23620 };
    return null;
  }
  function singleInvitePack(text, qr) {
    const inv = parsedInvitation(text); if (!inv) return null;
    return { schema: 'miga-user/1', legacy: true, platform: 'android', settings: null, routing: null, rules: [], servers: [{ id: inv.id || ('s-' + inv.host + '-' + inv.first + '-' + inv.last), name: inv.name, host: inv.host, invitation: inv.token, apps: [], domains: [], ips: [], routesOnly: false, first: inv.first, last: inv.last }], adminOneTime: !!inv.adminOneTime, qr: !!qr };
  }
  function parsePackageText(text) {
    const value = String(text || '').trim();
    if (!value) return null;
    if (String(text).length > 1048576 || new TextEncoder().encode(String(text)).length > 1048576) return { tooLong: true };
    if (value.startsWith('miga2:') || value.startsWith('miga3:')) return singleInvitePack(value);
    try {
      return X.decode(value, parsedInvitation);
    } catch (_) { /* not JSON */ }
    return null;
  }
  function packageByName(kind) {
    if (kind === 'package-windows') return { ...model.clone(model.DEMO_PACKAGE), platform: 'windows', settings: { theme: 'light' } };
    return model.clone(model.DEMO_PACKAGE);
  }
  function successFinish(targetNullAdmin) {
    const adding = ['ADD', 'ADD_ADMIN', 'SERVER'].includes(A.ui.editor);
    A.ui.editor = 'NONE'; A.ui.editingId = null; A.closeModal();
    if (!adding) return;
    if (A.ui.editor === 'ADD') A.ui.page = 'servers';
    if (targetNullAdmin) A.ui.page = 'vps';
  }

  // ------------------------------ TRANSFER --------------------------------
  S.transfer = function () {
    const s = A.state.settings, t = ensureTransfer(), locked = A.ui.applying;
    let html = C.header('Импорт / Экспорт', { settings: true }) + S.updateNotice();
    html += '<div class="transfer-tabs">' + C.tabs(['Импорт', 'Экспорт'], t.tab, 'transferTab') + '</div>';
    if (t.tab === 0) {
      html += '<div class="transfer-import-buttons">' + C.btn('Выбрать файл…', 'openFilePicker', { purpose: 'import' }, { cls: 'filled', disabled: t.busy || locked }) +
        C.btn('Ввести текст', 'openImportText', {}, { cls: 'outlined', disabled: t.busy || locked }) +
        C.vpsButton('Импорт обновления портов', 'openFilePicker', { purpose: 'ports' }, { disabled: t.busy || locked }) + '</div>';
      if (t.message) html += '<div class="fs14">' + esc(t.message) + '</div>';
    } else {
      const plan = model.routePlan(s), rules = exportRulesByProfile(), profiles = profilesForExport(), sel = t.selection;
      if (plan.conflicts.length) html += '<div class="error-text fs14">Перед экспортом устраните конфликты маршрутов.</div>';
      if (plan.ips.some((x) => x.text.includes(':')) || Object.keys(s.library.dormantIpv6 || {}).length) html += '<div class="fs14">IPv6 не войдут в совместимый файл miga-user. Исходные правила останутся на устройстве.</div>';
      if (s.library.lists.length || s.library.mode != null) html += '<div class="fs14">В файл попадут только выбранные правила текущего режима. Сами списки и второй набор правил останутся на устройстве.</div>';
      html += '<div class="row wrap gap4">' + C.textbtn('Выбрать всё', 'exportSelectAll', { all: '1' }, { disabled: locked || allExportSelected(sel) }) + C.textbtn('Снять всё', 'exportSelectAll', { all: '0' }, { disabled: locked || (!sel.settings && !sel.servers.length && !sel.rules.length && !sel.routing) }) + '</div>';
      let opts = '';
      opts += '<button type="button" class="option-row" data-act="exportToggleSettings" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml(sel.settings, 'noop') + '<span>Настройки программы</span></button>';
      if (profiles.length) {
        const allS = sel.servers.length === profiles.length;
        opts += '<button type="button" class="option-row" data-act="exportToggleServersAll" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml(allS, 'noop') + '<span>Серверы</span></button><div style="padding-left:16px">';
        profiles.forEach((p) => { opts += '<button type="button" class="option-row" data-act="exportToggleServer" data-id="' + esc(p.id) + '" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml(sel.servers.includes(p.id), 'noop') + '<span>' + esc(p.name + ' · ' + p.address) + '</span></button>'; });
        opts += '</div>';
      }
      const allRules = Object.values(rules).flat().map((r) => r.key);
      const canExportMode = !!model.primaryProfile(s);
      if (canExportMode || allRules.length) {
        opts += '<button type="button" class="option-row" data-act="exportToggleRoutingAll" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml((!canExportMode || sel.routing) && allRules.every((k) => sel.rules.includes(k)), 'noop') + '<span>Маршруты</span></button><div style="padding-left:16px">';
        if (canExportMode) opts += '<button type="button" class="option-row" data-act="exportToggleRouting" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml(!!sel.routing, 'noop') + '<span>Режим маршрутизации (полный/раздельный) и основной сервер</span></button>';
        profiles.forEach((p) => (rules[p.id] || []).forEach((r) => { opts += '<button type="button" class="option-row" data-act="exportToggleRule" data-key="' + esc(r.key) + '" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml(sel.rules.includes(r.key), 'noop') + '<span>' + esc(r.value + ' → ' + p.name) + '</span></button>'; }));
        opts += '</div>';
      }
      html += '<div class="variant-panel"><div class="pad10 stack">' + opts + '</div></div>';
      const eligible = profiles.filter((p) => sel.servers.includes(p.id) && !p.requiresInvitation && !p.hiddenFromRoutes);
      if (eligible.length) {
        html += '<div class="fs14">Копия доступа · по умолчанию ключи не передаются</div>';
        html += '<div class="variant-panel"><div class="pad10 stack">' + eligible.map((p) => '<button type="button" class="option-row" data-act="exportSelectAccess" data-id="' + esc(p.id) + '" ' + (locked ? 'disabled' : '') + '>' + C.checkboxHtml(sel.access === p.id, 'noop') + '<span>' + esc(p.name) + '</span></button>').join('') + '</div></div>';
        if (sel.access) html += '<div class="fs14">В файл попадёт одно действующее приглашение. Получатель сможет использовать этот доступ.</div>';
      }
      let v1 = false;
      if (!plan.conflicts.length) {
        try { v1 = JSON.parse(X.encode(s, A.state.theme.choice, sel)).version === 1; } catch (_) { /* no exportable selection */ }
      }
      html += '<div class="fs14">' + (v1 ? 'Формат miga-user 1 · Совместим с прежними версиями' : 'Формат miga-user 2 · Для старых версий выберите серверы с портами от 1024 вместе с их правилами и снимите настройки.') + '</div>';
      const emptySel = !sel.settings && !sel.servers.length && !sel.rules.length && !sel.routing;
      html += C.btn('Выгрузить', 'exportButton', {}, { cls: 'filled', disabled: plan.conflicts.length > 0 || emptySel || t.busy || locked });
      if (t.message) html += '<div class="fs14">' + esc(t.message) + '</div>';
    }
    return '<div class="scroll"><div class="page-pad">' + html + '</div></div>';
  };

  S.packageImportScreen = function () {
    const s = A.state.settings, editing = A.ui.editingId ? s.profiles.find((p) => p.id === A.ui.editingId) : null;
    const importingAdmin = A.ui.editor === 'ADD_ADMIN', administration = importingAdmin;
    const target = editing && (A.ui.editor === 'SERVER' || importingAdmin) ? editing : null;
    const ui = A.ui.invite || (A.ui.invite = { message: '', busy: false });
    const kind = administration ? 'Администратор' : 'VPN';
    let html = C.vpsHeader('Импорт приглашения', { backAct: 'leaveInvitationEditor' });
    html += '<div class="scroll"><div class="page-pad tight package-import-page" style="padding:12px;gap:12px"><div class="vps-panel"><div class="vps-title">' + (target ? 'Замена · ' + kind : kind) + '</div>' +
      C.vpsButton('Открыть файл', 'openFilePicker', { purpose: 'invite' }, { full: true, disabled: ui.busy || A.ui.applying || !s }) +
      C.vpsButton('Ввести текст', 'openImportText', {}, { full: true, disabled: ui.busy || A.ui.applying || !s }) +
      C.vpsButton('Сканировать QR', 'scanQrStart', {}, { full: true, disabled: ui.busy || A.ui.applying || !s }) +
      C.vpsButton('Выбрать изображение QR', 'openFilePicker', { purpose: 'qrImage' }, { full: true, disabled: ui.busy || A.ui.applying || !s }) + '</div>';
    if (!administration && !target) html += C.vpsButton('Новый сервер', 'newOwnerServerFromInvite', {}, { full: true, disabled: ui.busy || A.ui.applying });
    if (ui.message) html += '<div class="fs14">' + esc(ui.message) + '</div>';
    html += '</div></div>';
    return html;
  };

  // ------------------------ UPDATE SOURCE / UPDATES ------------------------
  function sourceResultText(last) {
    if (!last) return 'Проверка ещё не выполнялась';
    const map = { up_to_date: 'У вас последняя версия ' + (last.version || 'MIGA') + '.', available: 'Доступна версия ' + (last.version || '') + '.', cancelled: 'Проверка отменена.', failed: 'Не удалось проверить обновления. Повторите попытку.' };
    if (last.outcome === 'failed') {
      if (last.code === 'TLS') return 'Не удалось установить защищённое соединение с сайтом источника. Повторите позже.';
      if (last.code === 'SOURCE_UNREACHABLE') return 'Сайт источника недоступен. Проверьте подключение к интернету и повторите попытку позже.';
      if (last.code === 'NO_MANIFEST') return 'На сайте нет данных об обновлениях MIGA. Повторите проверку позже.';
    }
    return map[last.outcome] || 'Не удалось проверить обновления. Повторите попытку.';
  }
  function lastCheckText(last) {
    if (!last) return 'Проверка ещё не выполнялась';
    const d = new Date((last.at || model.nowSec()) * 1000), today = new Date();
    const sameDay = d.getFullYear() === today.getFullYear() && d.getMonth() === today.getMonth() && d.getDate() === today.getDate();
    return sameDay ? 'Проверено сегодня в ' + fmt.clock(last.at) : 'Проверено ' + fmt.dateRu(last.at) + ' в ' + fmt.clock(last.at);
  }
  S.updateSourcePanel = function () {
    const src = A.state.updateSource.current;
    let h = '<div class="pad12 stack gap4"><div class="fs16 medium">Источник обновлений</div>';
    if (!src) h += '<div class="fs12 muted">Проверка ещё не выполнялась.</div>';
    else {
      h += '<div class="fs16">' + (src.isOfficial ? 'Официальный сайт MIGA' : 'Сайт владельца: ' + esc(src.host)) + '</div>';
      h += '<div class="fs12 muted break">' + esc(src.manifestUrl) + '</div>';
      h += '<div class="fs12 muted">Канал ' + esc((src.channel || 'qa').toUpperCase()) + ' (из сборки приложения)</div><div class="fs12 muted">' + esc(src.kindText) + '</div>';
    }
    const last = src && A.state.updateSource.last && src.origin === A.state.updateSource.last.origin ? A.state.updateSource.last : null;
    h += '<div class="fs12 muted">' + esc(lastCheckText(last)) + '</div>';
    const checkFail = A.state.update.stage === 'FAILED' && A.state.update.failurePhase === 'CHECK';
    const rt = checkFail ? updateErrorText(A.state.update.errorCode, A.state.update.release) : sourceResultText(last);
    const failed = checkFail || (last && last.outcome === 'failed');
    h += '<div class="fs14 ' + (failed ? 'error-text' : '') + '">' + esc(rt) + '</div>' + (failed ? '<div class="fs12 muted">Источник не изменён.</div>' : '');
    h += '<div class="fs12 muted" style="margin-top:4px">MIGA проверяет обновления при запуске и раз в сутки, пока приложение открыто. Скачивание — только после вашего согласия.</div></div>';
    h += C.variantRow({ label: 'Изменить источник…', detail: 'Проверить адрес и сохранить', act: 'openUpdateSourceChange' });
    if (src && !src.isOfficial) h += C.variantRow({ label: 'Вернуть официальный', detail: 'Обновления с официального сайта MIGA', act: 'openResetOfficialSource' });
    return C.variantPanel(h);
  };
  S.updateSection = function () {
    const u = A.state.update, rel = u.release, tunnelActive = model.tunnelOn(A.state.status.phase);
    let h = '<div class="pad12 stack gap10"><div class="fs16 medium">Обновления</div>';
    if (u.revokedWarning) h += '<div class="fs14 error-text">' + esc(u.revokedWarning) + '</div>';
    if (u.pausedWarning) h += '<div class="fs14 muted">' + esc(u.pausedWarning) + '</div>';
    if (u.stage === 'NEEDS_PERMISSION') h += '<div class="fs14">Установлена версия ' + esc(u.installedVersionName) + '</div>';
    else {
      h += C.variantRow({ label: u.sourceBusy ? 'Повторить' : 'Проверить сейчас', detail: u.stage === 'CHECKING' ? null : (u.installedVersionName ? 'Установлена версия ' + esc(u.installedVersionName) + (u.installedVersionName === '1.4.12' && A.state.updateSource.current?.channel === 'qa' ? '-qa' : '') : null), disabled: u.stage === 'CHECKING' || u.busy, act: u.sourceBusy ? 'updateRetryCheck' : 'updateCheck' });
    }
    if (u.stage === 'CHECKING') h += '<div class="row gap10 px12"><span class="spinner"></span><span class="fs14">Проверяем обновления…</span></div>';
    if (A.state.flags.allowLocalSource) {
      h += C.divider + '<div class="fs12 medium">Стенд: локальные файлы</div>' + C.variantRow({ label: 'Выбрать манифест из файла', detail: esc(u.localManifestName || 'подписанный manifest.json'), act: 'openUpdateLocalManifest' }) + C.variantRow({ label: 'Выбрать APK из файла', detail: esc(u.localApkName || 'проверяется SHA-256, версия и подпись'), act: 'openUpdateLocalApk' });
    }
    h += C.divider;
    if (u.stage === 'AVAILABLE' && rel) {
      h += '<div class="fs16">Доступна версия ' + esc(rel.versionName) + '</div><div class="fs14">' + esc(fmt.mb(rel.size) + ' · ' + fmt.dateRu(u.releaseDate || rel.date)) + '</div>';
      if (u.errorCode === 'MISSING_APK') h += '<div class="fs14">Файл обновления отсутствует или повреждён. Чтобы скачать его снова, нажмите «Обновить до ' + esc(rel.versionName) + '».</div>';
      if (rel.notesRu) h += '<div class="fs12">' + esc(rel.notesRu) + '</div>';
      if (tunnelActive) h += '<div class="fs12">Туннель работает — он отключится во время установки.</div>';
      h += C.btn(u.artifactReady ? 'Продолжить установку' : 'Обновить до ' + esc(rel.versionName), 'openUpdateConfirm', {}, { cls: 'variant-btn', disabled: u.busy, id: 'update-main-button' });
    } else if (u.stage === 'DOWNLOADING') {
      const pct = u.total > 0 ? Math.min(100, Math.round(u.downloaded / u.total * 100)) : 0;
      h += '<div class="fs14">Скачиваем ' + Math.floor(u.downloaded / 1048576) + ' из ' + Math.ceil(u.total / 1048576) + ' МБ…</div><div class="progress"><i style="width:' + pct + '%"></i></div>' + C.textbtn('Отменить загрузку', 'updateCancelDownload');
    } else if (u.stage === 'VERIFYING') {
      h += '<div class="row gap10"><span class="spinner"></span><span class="fs14">Проверяем файл…</span></div>';
    } else if (u.stage === 'INSTALLING') h += '<div class="fs14">Установка обновления…</div>';
    else if (u.stage === 'WAITING_USER') h += '<div class="fs14">' + (u.errorCode === 'INSTALL_BUSY' ? 'Не удалось проверить установку. Откройте системный установщик Android.' : 'Установка передана Android. Проверьте системное окно.') + '</div>';
    else if (u.stage === 'NEEDS_PERMISSION') {
      const need = !!u.needsPermission;
      h += '<div class="fs15 medium">Обновление скачано</div><div class="fs14">' + (need ? 'Разрешите MIGA установку приложений в настройках Android.' : ((rel ? 'MIGA ' + esc(rel.versionName) + ' · ' : '') + 'Подпись и файл проверены.')) + '</div>' + C.btn(need ? 'Открыть настройки' : 'Продолжить установку', 'updateContinueInstall', {}, { cls: 'variant-btn' }) + C.textbtn('Отказаться от обновления', 'updateDiscardPending');
    } else if (u.stage === 'SUCCEEDED') {
      h += '<div class="fs16">MIGA обновлена до ' + esc(u.successVersionName || '') + '</div>';
      if (u.tunnelWasActive) h += '<div class="fs12">Туннель был отключён во время обновления.</div>' + C.btn('Подключить', 'updateConnectAfter', {}, { cls: 'variant-btn' });
      h += C.textbtn('Закрыть', 'updateConsumeSuccess');
    } else if (u.stage === 'NO_UPDATE') h += '<div class="fs14">Обновлений нет. Установлена последняя версия ' + esc(u.installedVersionName) + '.</div>';
    else if (u.stage === 'PAUSED') h += '<div class="fs14">Обновления приостановлены подписанным манифестом. Установка возобновится после нового доверенного манифеста.</div>' + C.textbtn('Проверить снова', 'updateCheck');
    else if (u.stage === 'FAILED') {
      const code = u.errorCode || '';
      const normCode = String(code).toUpperCase().replace(/^UPD_/, '');
      const sigCodes = ['ENVELOPE', 'BASE64', 'CANONICAL', 'SIG_INVALID', 'KEY_UNKNOWN', 'SCHEMA'];
      if (u.failurePhase === 'BEFORE_INSTALL' && sigCodes.includes(normCode)) h += '<div class="fs16">Подготовка обновления остановлена</div><div class="fs14">' + esc(updateErrorText(code, u.release)) + '</div>' + C.btn('Проверить снова', 'updateCheck', {}, { cls: 'variant-btn' });
      else if (u.failurePhase === 'INSTALL') h += '<div class="fs16">Установка не завершилась</div><div class="fs14">MIGA осталась прежней версии ' + esc(u.installedVersionName) + '.</div><div class="fs14">' + esc(installFailureReason(code)) + '</div>' + C.btn('Повторить обновление', 'updateRetryInstall', {}, { cls: 'variant-btn' });
      else {
        const errorLine = normCode === 'PLATFORM' ? 'Обновлений нет. Установлена последняя версия ' + u.installedVersionName + '.' : normCode === 'CANCELLED' ? 'Установка отменена. MIGA работает в прежней версии ' + u.installedVersionName + '.' : updateErrorText(code, u.release || { size: u.total || 0 });
        h += '<div class="fs14">' + esc(errorLine) + '</div>' + (u.failurePhase === 'CHECK' ? '<div class="fs16 medium">Не удалось проверить обновления</div>' : '') + '<div class="row gap8">' + C.textbtn('Повторить', 'updateRetryCheck') + C.textbtn('Позже', 'updateDismiss') + '</div>';
      }
    }
    if (u.stage !== 'AVAILABLE' && (u.stage === 'FAILED' || u.stage === 'NO_UPDATE' || u.stage === 'IDLE' || u.stage === 'CHECKING')) {
      if (u.stage === 'FAILED' && (u.failurePhase === 'CHECK' || !u.failurePhase)) {
        if (!(h.includes('Повторить обновление'))) { /* already rendered above for check failures */ }
      }
    }
    h += '</div>';
    // Fallback row is relevant after a download failure.
    if (u.stage === 'FAILED' && u.localSource) h += C.divider + C.variantRow({ label: 'Установить из файла', detail: u.fallbackManifestAvailable ? 'APK будет проверен по подписанному манифесту' : 'Проверенный подписанный манифест недоступен — проверьте обновления ещё раз', disabled: !u.fallbackManifestAvailable, act: 'openUpdateLocalApk' });
    return C.variantPanel(h);
  };
  S.updates = function () {
    let html = C.header('Обновления', { back: true });
    html += S.updateSourcePanel();
    if (A.dirty() || A.ui.applying) html += '<div class="fs14">Перед установкой примените или отмените изменения.</div>';
    else html += S.updateSection();
    return '<div class="scroll"><div class="page-pad update-details">' + html + '</div></div>';
  };

  S.updateSourceScreen = function () {
    const u = A.state.updateSource.current;
    let d = A.ui.sourceDraft;
    if (!d) d = A.ui.sourceDraft = { address: '', phase: 'IDLE', steps: initialSteps(), result: 'Проверка ещё не выполнялась.', inputError: null, ipWarning: false, token: 0 };
    const running = d.phase === 'CHECKING', saving = d.phase === 'SAVING';
    let html = C.header('Источник обновлений', { back: true });
    html += C.variantPanel('<div class="pad12 stack gap8"><div class="fs14">Введите адрес сайта с обновлениями MIGA. MIGA проверит HTTPS, подпись и версию, прежде чем сохранить источник.</div>' +
      C.tf('Адрес сайта', d.address, 'ui.sourceDraft.address', { live: true, action: 'sourceAddressInput', disabled: running || saving, error: !!d.inputError, support: d.inputError || 'Только адрес сайта: без пути, параметров и пароля. Если порт не указан, используется 443.', id: 'update-origin-input' }) +
      (d.ipWarning ? '<div class="fs12 muted">Для IP-адреса сертификат обычно действует недолго. Попросите владельца настроить домен.</div>' : '') +
      (running ? '<div class="row gap8"><span class="spinner" style="width:20px;height:20px"></span><span class="fs12">Проверяем источник…</span>' + C.textbtn('Отменить проверку', 'sourceCheckCancel') + '</div>' : C.btn('Проверить', 'sourceCheckStart', {}, { cls: 'filled', disabled: saving })) +
      '<div class="fs14 medium">Проверка источника</div>' + d.steps.map((st) => '<div class="fs12 ' + (st.status === 'FAILED' ? 'error-text' : 'muted') + '">' + ({ DONE: '✓', RUNNING: '⟳', FAILED: '!', WAITING: '·' }[st.status]) + ' ' + esc(st.title) + ': ' + ({ RUNNING: 'проверяем…', DONE: 'готово', FAILED: 'ошибка', WAITING: 'ожидание' }[st.status]) + '</div>').join('') +
      '<div class="fs14 ' + (d.result && d.result !== 'Проверка ещё не выполнялась.' && d.result !== 'Источник проверен. Можно сохранить.' && d.result !== 'Проверка отменена.' ? 'error-text' : d.phase === 'CHECKED' ? 'primary' : 'muted') + '">' + esc(d.result) + '</div>' +
      '<div class="row gap8">' + C.btn(saving ? 'Сохранение…' : 'Сохранить', 'sourceSave', {}, { cls: 'filled', disabled: d.phase !== 'CHECKED' || saving }) + C.textbtn('Отмена', 'sourceBack', {}, { disabled: saving }) + '</div></div>');
    return '<div class="scroll"><div class="page-pad">' + html + '</div></div>';
  };
  function initialSteps() { return ['Защищённое соединение (HTTPS)', 'Манифест обновлений', 'Подпись обновления', 'Канал и время публикации', 'Файл обновления'].map((title) => ({ title, status: 'WAITING' })); }
  function validateSource(m) {
    const text = String(m.address || '').trim(); const err = model.updateOriginError(text);
    let inputError = err || null;
    if (!inputError) { const norm = model.normalizeUpdateOrigin(text); if (norm && norm === A.state.updateSource.current.origin) inputError = 'Этот источник уже выбран.'; else if (norm === model.OFFICIAL_UPDATE_ORIGIN) inputError = 'Официальный источник выбирается кнопкой «Вернуть официальный».'; }
    m.inputError = inputError; m.steps = initialSteps(); m.result = 'Проверка ещё не выполнялась.'; m.ipWarning = false; m.phase = 'IDLE';
    const norm = model.normalizeUpdateOrigin(text); if (norm) { const host = new URL(norm).hostname; m.ipWarning = /^\d+(\.\d+){3}$/.test(host); }
    return inputError;
  }

  // ---------------------------- ACTIONS: TRANSFER --------------------------
  ACT.transferTab = (d) => { const t = ensureTransfer(); t.tab = Number(d.index); t.message = ''; t.selection = allExportSelection(); t.confirmAccess = null; };
  ACT.goTransfer = () => { A.ui.page = 'transfer'; ensureTransfer(); };
  ACT.openFilePicker = (d) => { A.openModal({ kind: 'filePicker', purpose: d.purpose }); };
  ACT.filePickerClose = () => { A.closeModal(); };
  function selectableFiles(purpose) {
    const samples = model.FILE_SAMPLES[purpose] || [];
    return purpose === 'import' || purpose === 'invite'
      ? samples.concat(A.state.virtualExchangeFiles || []) : samples;
  }
  ACT.fileSelected = (d) => {
    const m = A.ui.modal, pick = selectableFiles(m.purpose)[Number(d.index)]; if (!pick) return;
    if (pick.savedExchangeFile) {
      const pack = parsePackageText(pick.value);
      if (pack && !pack.tooLong) recognizePack(pack);
      else { A.closeModal(); inviteContextMessage('Не удалось распознать данные MIGA. Проверьте содержимое файла.'); }
      return;
    }
    if (m.purpose === 'ports') {
      if (!pick.valid) { inviteContextMessage('Файл портов не подходит ни одному VPN-профилю'); A.closeModal(); return; }
      const updateInfo = { host: '198.51.100.10', oldFirst: 20000, oldLast: 20020, first: 20100, last: 20120, packageId: 'pkg-70726f746f-2026' };
      let targets = A.state.settings.profiles.filter((p) => p.address === updateInfo.host && p.firstPort === updateInfo.oldFirst && p.lastPort === updateInfo.oldLast && !p.requiresInvitation);
      if (m.fromCard) { const card = A.card(m.fromCard); targets = targets.filter((p) => card && card.profileIds.includes(p.id)); }
      if (!targets.length) { inviteContextMessage(m.fromCard ? 'Файл портов не подходит профилям этого VPS' : 'Файл портов не подходит ни одному VPN-профилю'); A.closeModal(); return; }
      A.openModal({ kind: 'portUpdate', update: updateInfo, targets: targets.map((p) => p.id), fromCard: m.fromCard || null });
      return;
    }
    if (m.purpose === 'invite') { if (!pick.valid) { inviteContextMessage('Не удалось распознать данные MIGA. Проверьте содержимое файла.'); A.closeModal(); return; } recognizeInvitation(pick.value, false); return; }
    if (m.purpose === 'qrImage') { if (!pick.valid) { inviteContextMessage('На изображении не найден QR-код MIGA.'); A.closeModal(); return; } recognizeInvitation(pick.value, true); return; }
    if (m.purpose === 'import') {
      A.closeModal();
      const t = A.ui.transfer;
      if (!pick.valid) { if (A.ui.editor === 'NONE') t.message = 'Не удалось распознать данные MIGA. Проверьте содержимое файла.'; else inviteContextMessage('Не удалось распознать данные MIGA. Проверьте содержимое файла.'); return; }
      openImportPreview(packageByName(pick.kind)); return;
    }
    if (m.purpose === 'manifest') {
      A.state.update.localManifestName = pick.name;
      if (pick.kind === 'manifest-bad') { A.state.update.stage = 'FAILED'; A.state.update.failurePhase = 'CHECK'; A.state.update.errorCode = 'SIG_INVALID'; A.state.update.release = null; }
      else { const rel = model.releaseA(); A.state.update.release = rel; A.state.update.releaseDate = rel.date; A.state.update.total = rel.size; A.state.update.stage = 'AVAILABLE'; A.state.update.errorCode = null; A.state.update.failurePhase = null; A.state.update.localSource = true; A.state.update.artifactReady = false; A.state.update.checkId++; }
      A.closeModal(); return;
    }
    if (m.purpose === 'apk' || m.purpose === 'fallbackApk') {
      A.state.update.localApkName = pick.name; const rel = A.state.update.release || model.releaseA(); A.state.update.release = rel; A.state.update.releaseDate = rel.date; A.state.update.total = rel.size;
      if (pick.kind === 'apk-other') { A.state.update.stage = 'FAILED'; A.state.update.failurePhase = 'CHECK'; A.state.update.errorCode = 'APK_SIGNER'; A.openModal({ kind: 'signerMismatch' }); }
      else if (m.purpose === 'fallbackApk') { A.state.update.stage = 'FAILED'; A.state.update.failurePhase = 'CHECK'; A.state.update.errorCode = 'HASH'; }
      else { A.state.update.stage = 'AVAILABLE'; A.state.update.localSource = true; A.state.update.artifactReady = true; A.state.update.errorCode = null; A.state.update.failurePhase = null; }
      A.closeModal(); return;
    }
    A.closeModal();
  };
  ACT.portUpdateApply = (d) => {
    const m = A.ui.modal, p = A.state.settings.profiles.find((x) => x.id === d.id), u = m.update; if (!p || !u) return;
    p.firstPort = u.first; p.lastPort = u.last;
    if (A.state.cards) A.state.cards.forEach((c) => {}); // directory rows do not cache ports in this copy
    A.closeModal(); inviteContextMessage('Порты VPN-профиля обновлены');
  };
  ACT.openImportText = () => { A.openModal({ kind: 'importText', text: '', error: '' }); };
  ACT.pasteFromBuffer = () => { const m = A.ui.modal; if (!A.clipboard) { m.error = 'В буфере обмена нет текста'; return; } if (A.clipboard.length > 1048576) { m.text = ''; m.error = 'Текст больше 1 МиБ. Вставьте одно приглашение целиком.'; return; } m.text = A.clipboard; m.error = ''; };
  ACT.importTextInput = () => { const m = A.ui.modal; if (!m) return; if (m.text.length > 1048576) { m.text = ''; m.error = 'Текст больше 1 МиБ. Вставьте одно приглашение целиком.'; } else m.error = ''; };
  ACT.importTextContinue = () => {
    const m = A.ui.modal, pack = parsePackageText(m.text);
    if (!pack) { m.error = 'Не удалось распознать данные MIGA. Проверьте текст приглашения.'; return; }
    if (pack.tooLong) { m.error = 'Текст больше 1 МиБ. Вставьте одно приглашение целиком.'; return; }
    recognizePack(pack);
  };
  function recognizeInvitation(value) { const p = singleInvitePack(value, false); if (p) recognizePack(p); }
  function recognizePack(pack) {
    const importingAdmin = A.ui.editor === 'ADD_ADMIN', replacing = A.ui.editor === 'SERVER' ? A.state.settings.profiles.find((p) => p.id === A.ui.editingId) : null;
    if (importingAdmin && (pack.servers.length !== 1 || !pack.servers[0].invitation)) {
      inviteContextMessage('Для импорта нужно одно приглашение MIGA.'); A.closeModal(); return;
    }
    const oneTime = pack.adminOneTime || (pack.servers.length === 1 && pack.servers[0].invitation && /^miga3:/.test(pack.servers[0].invitation));
    if (importingAdmin || oneTime) { A.openModal({ kind: 'adminImportNotice', pack: pack }); return; }
    if (replacing && !importingAdmin) {
      const source = pack.servers[0]; if (pack.servers.length !== 1 || !source.invitation) { inviteContextMessage('Не удалось распознать данные MIGA. Проверьте содержимое файла.'); A.closeModal(); return; }
      const next = model.clone(A.state.settings), np = next.profiles.find((p) => p.id === replacing.id);
      np.address = source.host;
      np.firstPort = source.first;
      np.lastPort = source.last;
      np.mockInvitation = source.invitation;
      np.requiresInvitation = false;
      try { model.checkWrite(A.state.settings, next, !!A.state.routingFault, A.state.routingPresent !== false); }
      catch (err) { A.closeModal(); A.toast(String(err && err.message || err)); return; }
      A.state.settings = next; A.ui.editor = 'NONE'; A.ui.editingId = null; A.closeModal(); A.ui.page = A.ui.page === 'serverDetails' ? 'serverDetails' : 'servers'; return;
    }
    openImportPreview(pack);
  }
  function openImportPreview(pack) {
    A.openModal({ kind: 'importOptions', pack, selection: packageAllSelection(pack), targets: {}, error: '', working: false });
  }
  ACT.importOptionToggle = (d) => {
    const m = A.ui.modal, pack = m.pack, sel = m.selection, all = packageAllSelection(pack), g = d.group;
    if (g === 'settings') sel.settings = !sel.settings;
    else if (g === 'routing') sel.routing = !sel.routing;
    else if (g === 'servers') sel.servers = sel.servers.length === all.servers.length ? [] : all.servers.slice();
    else if (g === 'rules') {
      const selected = sel.rules.length === all.rules.length && (!all.routing || sel.routing);
      sel.rules = selected ? [] : all.rules.slice();
      sel.routing = !selected && all.routing;
    }
    else if (g === 'server') { const i = sel.servers.indexOf(d.id); if (i > -1) sel.servers.splice(i, 1); else sel.servers.push(d.id); }
    else if (g === 'rule') { const i = sel.rules.indexOf(d.id); if (i > -1) sel.rules.splice(i, 1); else sel.rules.push(d.id); }
  };
  function importPreviewState(m) {
    try {
      const plan = X.planImport(A.state.settings, A.state.theme.choice, m.pack, m.selection, m.targets);
      plan.changed = plan.configurationChanged || plan.theme !== A.state.theme.choice;
      return plan;
    } catch (error) {
      return { rows: [], dest: {}, changes: [], unresolved: [], changed: false, error: error.message };
    }
  }
  MR.importOptions = () => {
    const m = A.ui.modal, pack = m.pack, sel = m.selection, all = packageAllSelection(pack), rulesByServer = {}; pack.rules.forEach((r) => { (rulesByServer[r.server] = rulesByServer[r.server] || []).push(r); });
    const preview = importPreviewState(m); const previewWorking = m.working;
    let b = '';
    if (!pack.legacy) {
      b += '<div class="row wrap gap4">' + C.textbtn('Выбрать всё', 'importSelectAll', { all: '1' }) + C.textbtn('Снять всё', 'importSelectAll', { all: '0' }) + '</div>';
      if (pack.settings) b += '<button type="button" class="option-row" data-act="importOptionToggle" data-group="settings">' + C.checkboxHtml(sel.settings, 'noop') + '<span>Настройки программы</span></button>';
      if (pack.servers.length) {
        b += '<button type="button" class="option-row" data-act="importOptionToggle" data-group="servers">' + C.checkboxHtml(sel.servers.length === all.servers.length, 'noop') + '<span>Серверы</span></button><div style="padding-left:16px">';
        pack.servers.filter((x) => !x.routesOnly).forEach((sv) => { b += '<button type="button" class="option-row" data-act="importOptionToggle" data-group="server" data-id="' + esc(sv.id) + '">' + C.checkboxHtml(sel.servers.includes(sv.id), 'noop') + '<span>' + esc(sv.name + ' · ' + sv.host) + '</span></button>'; });
        b += '</div>';
      }
      if (pack.routing || all.rules.length) {
        b += '<button type="button" class="option-row" data-act="importOptionToggle" data-group="rules">' + C.checkboxHtml(sel.rules.length === all.rules.length && (!pack.routing || sel.routing), 'noop') + '<span>Маршруты</span></button><div style="padding-left:16px">';
        if (pack.routing) b += '<button type="button" class="option-row" data-act="importOptionToggle" data-group="routing">' + C.checkboxHtml(sel.routing, 'noop') + '<span>Режим маршрутизации и основной сервер</span></button>';
        pack.servers.forEach((sv) => (rulesByServer[sv.id] || []).forEach((r) => {
          if (r.type === 'app' && pack.platform === 'windows') return;
          const key = X.ruleKey(r);
          b += '<button type="button" class="option-row" data-act="importOptionToggle" data-group="rule" data-id="' + esc(key) + '">' + C.checkboxHtml(sel.rules.includes(key), 'noop') + '<span>' + esc(r.value + ' → ' + sv.name) + '</span></button>';
        }));
        b += '</div>';
      }
    } else b += '<div class="fs14">Упрощённый пакет: настройки и серверы будут добавлены.</div>';
    if (pack.platform === 'windows' && pack.servers.some((x) => x.apps.length)) b += '<div class="fs14">Правила для EXE применяются в Windows.</div>';
    if (sel.settings && pack.platform === 'windows') b += '<div class="fs14">Из настроек программы Windows переносится тема.</div>';
    const s = A.state.settings;
    preview.rows.filter((sv) => !preview.dest[sv.id] || m.targets[sv.id] || preview.unresolved.some((row) => row.id === sv.id)).forEach((sv) => {
      const cur = preview.dest[sv.id] || '';
      b += '<div class="stack gap4"><div class="fs14">' + esc(sv.name + ' · ' + sv.host) + '</div><select class="selectbox" data-bind="ui.modal.targets.' + esc(sv.id) + '" data-change="importTargetChanged" aria-label="Назначение для ' + esc(sv.name) + '"><option value="">Выбрать сервер</option>' + s.profiles.map((p) => '<option value="local:' + esc(p.id) + '" ' + (cur === 'local:' + p.id ? 'selected' : '') + '>' + esc(p.name + ' · ' + p.address) + '</option>').join('') + '<option value="' + (sv.routesOnly ? 'skip:' : 'new:') + esc(sv.id) + '" ' + ((cur === 'new:' + sv.id || cur === 'skip:' + sv.id) ? 'selected' : '') + '>' + (sv.routesOnly ? 'Пропустить' : 'Добавить сервер') + '</option></select></div>';
    });
    b += '<div class="fs16 medium">Предпросмотр изменений</div>';
    if (m.error || preview.error) b += '<div class="error-text fs14">' + esc(m.error || preview.error) + '</div>';
    else if (sel.settings === false && !sel.servers.length && !sel.rules.length && !sel.routing) b += '<div class="fs14">Выберите, что импортировать.</div>';
    else if (preview.unresolved.length) b += '<div class="fs14">Укажите, к каким серверам применить данные.</div>';
    else if (!preview.changed && preview.changes.length === 0) b += '<div class="fs14">Конфигурация не изменится.</div>';
    else preview.changes.forEach((ch) => { b += '<div class="fs14">' + esc(ch) + '</div>'; });
    return C.dialog('Предпросмотр импорта', b, C.textbtn('Отмена', 'closeModal', {}, { disabled: previewWorking }) + C.btn('Сохранить', 'importSave', {}, { cls: 'filled', disabled: previewWorking || !preview.changed }), { cls: 'wide' });
  };
  ACT.importSelectAll = (d) => { const m = A.ui.modal; if (!m) return; const all = packageAllSelection(m.pack); if (d.all === '1') m.selection = all; else m.selection = { settings: false, servers: [], routing: false, rules: [] }; m.error = ''; };
  ACT.importTargetChanged = () => { if (A.ui.modal) A.ui.modal.error = ''; };
  ACT.importSave = () => {
    const m = A.ui.modal, before = A.state.settings, plan = importPreviewState(m);
    if (!plan.changed || plan.unresolved.length || plan.error) return;
    const s = plan.next, beforeHas = model.hasRoutingRules(before, A.state.flags.directAvailable);
    try { model.checkWrite(before, s, !!A.state.routingFault, A.state.routingPresent !== false); }
    catch (err) { const reason = String(err && err.message || err); m.error = reason; A.toast(reason); return; }
    A.state.settings = s;
    if (plan.theme !== A.state.theme.choice) {
      A.state.theme.committedChoice ??= A.state.theme.choice;
      A.state.theme.choice = plan.theme;
    }
    A.closeModal();
    if (A.ui.editor !== 'NONE') { const adminTarget = A.ui.editor === 'ADD_ADMIN'; A.ui.editor = 'NONE'; A.ui.editingId = null; A.ui.page = adminTarget ? 'vps' : 'servers'; }
    if (A.ui.transfer) A.ui.transfer.message = 'Данные добавлены к изменениям';
    if (!beforeHas && model.hasRoutingRules(s, A.state.flags.directAvailable) && s.full.enabled) A.ui.splitPrompt = true;
    A.toast('Данные добавлены к изменениям');
  };
  MR.adminImportNotice = () => {
    const m = A.ui.modal, pack = m.pack, sv = pack.servers[0], inv = String(sv.invitation || ''), one = /^miga3:/.test(inv) || pack.adminOneTime;
    const text = 'Сервер ' + sv.host + '\n' + (one ? 'Одноразовое приглашение администратора' : 'Приглашение администратора') + '\n\nСервер добавится в администрирование. VPN не включится. Маршруты и текущие подключения не изменятся.' + (one ? '\n\nУправление будет доступно сразу после успешного импорта и только на этом устройстве. Для другого понадобится новое приглашение.' : '');
    return C.dialog('Импорт приглашения', '<div class="pre">' + esc(text) + '</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Импортировать', 'adminImportGo'));
  };
  ACT.adminImportGo = () => {
    if (A.state.routingFault) { A.toast(M.routeMessages ? M.routeMessages.unavailable : 'Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений.'); A.closeModal(); return; }
    const m = A.ui.modal, pack = m.pack, sv = pack.servers[0], name = sv.name || 'Новый VPS', host = sv.host || '203.0.113.99', s = A.state.settings;
    const replacing = A.ui.editor === 'ADD_ADMIN' ? s.profiles.find((p) => p.id === A.ui.editingId) : null;
    if (replacing) { replacing.hiddenFromRoutes = true; replacing.enabled = false; replacing.requiresInvitation = false; replacing.address = host; }
    else {
      const pid = model.uuid(Math.floor(Math.random() * 900) + 8100), secret = model.uuid(Math.floor(Math.random() * 900) + 8200);
      s.profiles.push({ id: pid, name: 'Администрирование · ' + name, address: host, firstPort: Number(sv.first) || 23500, lastPort: Number(sv.last) || 23520, secretRef: secret, requiresInvitation: false, enabled: false, hiddenFromRoutes: true });
      const cid = 'card-' + model.rand('imp'); const fresh = model.freshAdmins(cid);
      A.state.cards.push({ id: cid, name, address: host, identity: { host, publicKey: 'demo-import-key' }, profileIds: [pid], grantIds: [pid], ssh: [], route: 'miga', connected: true, serviceActive: true, serviceVersion: '1.4.4', ready: true, supportsBundle: true, hasKit: true, removed: false, hostChanged: null, serviceStopped: false, legacy: false, capabilities: { ports: false, udpPort: false, udpReport: false, adminClaim: false, expiry: true, vpnControl: false, vpnUpdate: false, restart: false, siteStatus: false, siteTransfer: false, removalPreview: false, removalReceipt: false }, site: { ...model.freshSite(), configured: false, enabled: false, compatible: false, origin: 'https://', domain: 'https://', links: {}, published: null, existingLogin: '', log: 'Сайт не настроен.' } });
      A.state.admins[cid] = fresh;
    }
    A.ui.editor = 'NONE'; A.ui.editingId = null; A.closeModal(); A.ui.page = 'vps'; A.ui.sshVpsId = null; A.enterVpsList();
  };

  MR.importText = () => { const m = A.ui.modal; return C.dialog('Ввести текст', C.tf('Текст приглашения', m.text, 'ui.modal.text', { live: true, action: 'importTextInput', multiline: true, rows: 4, placeholder: 'Текст приглашения', id: 'paste-input' }) + C.textbtn('Вставить из буфера', 'pasteFromBuffer') + (m.error ? '<div class="error-text fs14">' + esc(m.error) + '</div>' : ''), C.textbtn('Отмена', 'closeModal') + C.textbtn('Продолжить', 'importTextContinue', {}, { disabled: !(m.text || '').trim() })); };
  MR.filePicker = () => {
    const rows = selectableFiles(A.ui.modal.purpose).map((file, index) => {
      const icon = file.name.endsWith('.png') ? '▧' : file.name.endsWith('.apk') ? 'APK' : file.name.endsWith('.json') ? '{}' : 'M';
      return '<button type="button" class="file-row" data-act="fileSelected" data-index="' + index + '"><span class="file-icon">' + icon + '</span><span class="grow"><span class="fs14 semibold" style="display:block">' + esc(file.name) + '</span><span class="fs12 muted">' + esc(file.subtitle || '') + '</span></span></button>';
    }).join('');
    return '<div class="modal-layer sheet" data-modal-backdrop="1"><div class="sheet-panel"><div class="sheet-handle"></div><div class="sheet-title">Выберите файл</div><div class="scroll" style="max-height:420px">' + rows + '</div><div class="actions-end">' + C.textbtn('Отмена', 'closeModal') + '</div></div></div>';
  };
  MR.portUpdate = () => { const m = A.ui.modal, u = m.update; return C.dialog('Подписанное обновление портов', '<div>' + esc(u.host + ' · UDP ' + u.oldFirst + '–' + u.oldLast + ' → ' + u.first + '–' + u.last) + '</div>', '<div class="stack gap4" style="align-items:stretch">' + m.targets.map((id) => { const p = A.state.settings.profiles.find((x) => x.id === id); return p ? C.textbtn('Применить к «' + esc(p.name) + '»', 'portUpdateApply', { id }) : ''; }).join('') + C.textbtn('Отмена', 'closeModal') + '</div>', { cls: 'wide' }); };

  // -------------------------- SHARE / QR / CAMERA --------------------------
  MR.shareAccess = () => { const m = A.ui.modal; return C.dialog('Поделиться доступом', '<div class="qr-box">' + C.qrSvg(m.invitation) + '</div><div class="fs14">' + (m.issued ? (m.issuedForAdmin ? 'Одноразовое приглашение администратора. Доступ получит первое устройство, которое его активирует.' : 'Выдано приглашение для VPN.') : 'Копия использует тот же лимит подключений и действует до отзыва общего доступа.') + '</div>' + (m.message ? '<div class="fs14">' + esc(m.message) + '</div>' : '') + C.textbtn('Копировать текст', 'shareCopy') + C.textbtn('Сохранить файл .miga', 'shareSaveFile') + C.textbtn('Сохранить изображение', 'shareSaveImage') + C.textbtn('Отправить', 'shareSend'), C.textbtn('Закрыть', 'closeShareAccess'), { cls: 'wide' }); };
  ACT.shareCopy = () => { const m = A.ui.modal; A.clipboard = m.invitation; m.message = 'Приглашение скопировано'; };
  ACT.shareSaveFile = () => { const m = A.ui.modal; m.message = 'Пакет сохранён'; A.toast('Пакет сохранён'); };
  ACT.shareSaveImage = () => { const m = A.ui.modal; m.message = 'Изображение QR сохранено'; A.toast('Изображение QR сохранено'); };
  ACT.shareSend = () => { A.toast('Открыто системное меню «Отправить приглашение»'); };
  ACT.closeShareAccess = () => { A.closeModal(); if (A.ui.invite) A.ui.invite.message = ''; };
  ACT.openShareInvitation = (invitation, admin) => { A.openModal({ kind: 'shareAccess', invitation, issued: true, issuedForAdmin: !!admin, message: '' }); };
  ACT.openShareIssued = (d) => { const m = A.ui.modal; if (m) ACT.openShareInvitation(m.invitation, m.issuedForAdmin); };

  ACT.scanQrStart = () => { inviteContextMessage(''); if (A.state.flags.cameraUnavailable) { inviteContextMessage('Камера недоступна. Используйте файл, текст или изображение QR.'); return; } A.openModal({ kind: 'cameraPermission' }); };
  ACT.cameraDeny = () => { A.closeModal(); inviteContextMessage('Камера недоступна. Используйте файл, текст или изображение QR.'); };
  ACT.cameraAllow = () => { A.openModal({ kind: 'qrScanner', scanned: false, value: 'miga2:demo-sweden-2026' }); };
  ACT.qrScanNow = () => { if (A.ui.modal) { A.ui.modal.scanned = true; A.ui.modal.value = 'miga2:demo-sweden-2026'; } };
  ACT.qrUseResult = () => { const m = A.ui.modal; if (m && m.scanned) recognizeInvitation(m.value); };
  MR.cameraPermission = () => C.dialog('Разрешить доступ к камере?', '<div>MIGA использует камеру только для сканирования QR-кода приглашения. Системный запрос Android · имитация.</div>', C.textbtn('Запретить', 'cameraDeny') + C.textbtn('Разрешить', 'cameraAllow'));
  MR.qrScanner = () => { const m = A.ui.modal; return '<div class="modal-layer" data-modal-backdrop="1"><div class="dialog wide" role="dialog" aria-modal="true"><h2 class="dialog-title">Сканировать QR</h2><div class="dialog-body"><div style="height:170px;border-radius:12px;background:linear-gradient(135deg,#152b42,#254e6d);display:flex;align-items:center;justify-content:center;position:relative;overflow:hidden">' + (m.scanned ? '<div class="qr-box" style="width:112px;height:112px;padding:4px">' + C.qrSvg(m.value) + '</div>' : '<div style="color:#d9f1ff;text-align:center;padding:20px"><div style="width:150px;height:90px;border:2px solid #8de1ff;border-radius:12px;margin:0 auto 8px"></div>Наведите камеру на QR-код сервера</div>') + '</div>' + (m.scanned ? '<div class="fs14">Распознано приглашение MIGA · имитация камеры</div>' : '<div class="fs14">Наведите камеру на QR-код сервера</div>') + '</div><div class="dialog-actions">' + C.textbtn('Отмена', 'closeModal') + (m.scanned ? C.textbtn('Использовать', 'qrUseResult') : C.btn('Считать QR', 'qrScanNow', {}, { cls: 'filled' })) + '</div></div></div>'; };

  // --------------------------- EXPORT ACTION FLOW -------------------------
  ACT.exportSelectAll = (d) => { const t = ensureTransfer(); if (d.all === '1') { const all = allExportSelection(); t.selection = all; } else t.selection = { settings: false, servers: [], routing: false, rules: [], access: null }; };
  ACT.exportToggleSettings = () => { const t = ensureTransfer(); t.selection.settings = !t.selection.settings; };
  ACT.exportToggleServersAll = () => {
    const t = ensureTransfer(), all = profilesForExport().map((p) => p.id);
    t.selection.servers = t.selection.servers.length === all.length ? [] : all;
    if (!t.selection.servers.includes(t.selection.access)) t.selection.access = null;
  };
  ACT.exportToggleServer = (d) => { const t = ensureTransfer(); const i = t.selection.servers.indexOf(d.id); if (i > -1) t.selection.servers.splice(i, 1); else t.selection.servers.push(d.id); if (t.selection.access && !t.selection.servers.includes(t.selection.access)) t.selection.access = null; };
  ACT.exportToggleRouting = () => { const t = ensureTransfer(); t.selection.routing = !t.selection.routing; };
  ACT.exportToggleRoutingAll = () => {
    const t = ensureTransfer(), all = Object.values(exportRulesByProfile()).flat().map((r) => r.key);
    const canExportMode = !!model.primaryProfile(A.state.settings);
    const selected = (!canExportMode || t.selection.routing) && all.every((key) => t.selection.rules.includes(key));
    t.selection.routing = !selected && canExportMode;
    t.selection.rules = selected ? [] : all;
  };
  ACT.exportToggleRule = (d) => { const t = ensureTransfer(); const i = t.selection.rules.indexOf(d.key); if (i > -1) t.selection.rules.splice(i, 1); else t.selection.rules.push(d.key); };
  ACT.exportSelectAccess = (d) => { const t = ensureTransfer(); t.selection.access = t.selection.access === d.id ? null : d.id; };
  ACT.exportButton = () => { const t = ensureTransfer(), sel = t.selection; const eligible = profilesForExport().filter((p) => sel.servers.includes(p.id) && !p.requiresInvitation && !p.hiddenFromRoutes); if (sel.access && eligible.some((p) => p.id === sel.access)) { A.openModal({ kind: 'confirmAccess', id: sel.access }); return; } performExport(); };
  function performExport() {
    try {
      const value = X.encode(A.state.settings, A.state.theme.choice, ensureTransfer().selection);
      X.decode(value, parsedInvitation);
      A.openModal({ kind: 'exportFile', name: 'miga-user.miga', value, error: '' });
    } catch (error) {
      A.toast(error.message);
    }
  }
  MR.exportFile = () => {
    const dialog = A.ui.modal;
    return C.dialog('Сохранить файл', C.tf('Имя файла', dialog.name, 'ui.modal.name', { id: 'export-file-name' }) +
      (dialog.error ? '<div class="error-text">' + esc(dialog.error) + '</div>' : ''),
    C.textbtn('Отмена', 'closeModal') + C.btn('Сохранить', 'exportFileSave', {}, { cls: 'filled' }));
  };
  ACT.exportFileSave = () => {
    const dialog = A.ui.modal;
    const name = String(dialog.name || '').trim();
    if (!name || /[\\/:*?"<>|\x00-\x1f]/.test(name)) {
      dialog.error = 'Укажите имя файла.';
      return;
    }
    const filename = /\.miga$/i.test(name) ? name : name + '.miga';
    const files = A.state.virtualExchangeFiles || (A.state.virtualExchangeFiles = []);
    const entry = { name: filename, value: dialog.value, savedExchangeFile: true };
    const index = files.findIndex((file) => file.name === filename);
    if (index < 0) files.push(entry);
    else files[index] = entry;
    A.closeModal();
    ensureTransfer().message = 'Пакет сохранён';
    A.toast('Пакет сохранён');
  };
  MR.confirmAccess = () => { const m = A.ui.modal, p = A.state.settings.profiles.find((x) => x.id === m.id); return C.dialog('Передать доступ «' + esc(p ? p.name : '') + '»?', '<div>Сохраните файл в защищённом месте. Это копия существующего доступа с теми же правами.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Сохранить с доступом', 'confirmAccessSave')); };
  ACT.confirmAccessSave = () => { A.closeModal(); performExport(); };

  // ------------------------------ INVITE LEAVE ----------------------------
  ACT.leaveInvitationEditor = () => {
    const editingAdmin = A.ui.editor === 'ADD_ADMIN', editingId = A.ui.editingId, currentPage = A.ui.page;
    A.ui.editingId = null; A.ui.editor = 'NONE'; A.ui.invite.message = ''; A.closeModal();
    if (currentPage === 'transfer') { A.ui.transfer.message = ''; return; }
    if (editingAdmin) A.ui.page = 'vps';
    else if (editingId) A.ui.page = currentPage === 'serverDetails' ? 'serverDetails' : 'servers';
    else A.ui.page = currentPage === 'vps' ? 'vps' : 'servers';
  };
  ACT.newOwnerServerFromInvite = () => { A.ui.editor = 'NONE'; A.ui.editingId = null; A.ui.sshVpsId = null; A.ui.newSshServer = true; A.ui.page = 'vps'; A.enterVpsList(); };

  // --------------------------- ACTIONS: UPDATES ---------------------------
  ACT.updateCheck = () => { if (A.state.update.busy || A.state.update.stage === 'CHECKING') return; startUpdateCheck(); };
  ACT.updateRetryCheck = () => { startUpdateCheck(); };
  function startUpdateCheck() {
    const u = A.state.update; u.stage = 'CHECKING'; u.busy = true; u.errorCode = null; u.failurePhase = null; u.checkId = (u.checkId || 1) + 1; u.checkOrigin = A.state.updateSource.current.origin;
    M.render();
    A.after(() => {
      u.busy = false;
      if (A.state.flags.updateErrorNext) { const code = A.state.flags.updateErrorNext; A.state.flags.updateErrorNext = ''; u.stage = 'FAILED'; u.failurePhase = 'CHECK'; u.errorCode = code; u.release = null; u.artifactReady = false; A.state.updateSource.last = { at: model.nowSec(), outcome: 'failed', code, origin: u.checkOrigin }; M.render(); return; }
      if (A.state.flags.updateCheckFail) { u.stage = 'FAILED'; u.failurePhase = 'CHECK'; u.errorCode = 'TLS'; A.state.updateSource.last = { at: model.nowSec(), outcome: 'failed', code: 'TLS', origin: u.checkOrigin }; A.toast('Нет подключения к интернету. Проверьте сеть и повторите.'); M.render(); return; }
      const installed = String(u.installedVersionName || '0'); const next = '1.4.13';
      if (installed !== next && installed < next) { const rel = model.releaseA(); u.stage = 'AVAILABLE'; u.release = rel; u.releaseDate = rel.date; u.total = rel.size; u.release.versionName = next; u.artifactReady = false; u.dismissed = false; A.state.updateSource.last = { at: model.nowSec(), outcome: 'available', version: rel.versionName, origin: u.checkOrigin || A.state.updateSource.current.origin }; }
      else { u.stage = 'NO_UPDATE'; u.release = null; A.state.updateSource.last = { at: model.nowSec(), outcome: 'up_to_date', version: u.installedVersionName, origin: u.checkOrigin || A.state.updateSource.current.origin }; A.toast('Нет доступных обновлений'); }
      M.render();
    }, 680);
  }
  ACT.bannerLater = () => { A.state.update.dismissed = true; };
  ACT.bannerInstall = () => { ACT.openUpdateConfirm(); };
  ACT.updateDismiss = () => { const u = A.state.update; const keepOffer = !!u.release; u.stage = keepOffer ? 'AVAILABLE' : 'IDLE'; u.busy = false; u.errorCode = null; u.failurePhase = null; u.downloaded = 0; if (!keepOffer) u.release = null; };
  ACT.openUpdateConfirm = () => {
    const u = A.state.update, rel = u.release; if (!rel) return;
    A.openModal({ kind: 'updateConfirm', versionName: rel.versionName, size: rel.size, cached: !!u.artifactReady, tunnelActive: model.tunnelOn(A.state.status.phase) });
  };
  ACT.confirmUpdate = () => {
    const m = A.ui.modal, u = A.state.update, rel = u.release; if (!rel) return; A.closeModal();
    u.tunnelWasActive = model.tunnelOn(A.state.status.phase);
    if (u.tunnelWasActive) { A.setPhase('STOPPED', 'Stopped for update', { servers: {}, readyCount: 0 }); }
    if (m.cached || u.artifactReady) { beginVerify(); return; }
    const downloadErr = takeStageError('DOWNLOAD');
    u.stage = 'DOWNLOADING'; u.busy = true; u.downloaded = 0; u.total = rel.size;
    if (downloadErr) {
      A.after(() => { if (u.stage !== 'DOWNLOADING') return; u.stage = 'FAILED'; u.failurePhase = 'BEFORE_INSTALL'; u.errorCode = downloadErr; u.busy = false; u.artifactReady = false; u.downloaded = downloadErr === 'UPD_STORAGE' ? 0 : Math.floor(rel.size * 0.37); M.render(); }, 420);
      return;
    }
    const steps = [0.12, 0.41, 0.73, 1];
    steps.forEach((f, i) => A.after(() => { if (A.state.update.stage !== 'DOWNLOADING') return; A.state.update.downloaded = Math.floor(rel.size * f); M.render(); if (i === steps.length - 1) A.after(() => beginVerify(), 280); }, 360 * (i + 1)));
  };
  function beginVerify() {
    const u = A.state.update; const verifyErr = takeStageError('VERIFY'); u.stage = 'VERIFYING'; u.busy = true; M.render();
    A.after(() => {
      if (u.stage !== 'VERIFYING') return;
      if (verifyErr) { u.stage = 'FAILED'; u.failurePhase = 'BEFORE_INSTALL'; u.errorCode = verifyErr; u.busy = false; u.artifactReady = false; u.downloaded = 0; u.total = 0; u.release = null; u.localSource = false; M.render(); return; }
      if (A.state.flags.updateVerifyFail) { u.stage = 'FAILED'; u.failurePhase = 'BEFORE_INSTALL'; u.errorCode = 'SIG_INVALID'; u.busy = false; u.artifactReady = false; u.downloaded = 0; u.total = 0; u.release = null; M.render(); return; }
      if (A.state.flags.updateSignerFail) { u.stage = 'FAILED'; u.failurePhase = 'BEFORE_INSTALL'; u.errorCode = 'APK_SIGNER'; u.busy = false; u.artifactReady = false; u.downloaded = 0; u.total = 0; u.release = null; A.openModal({ kind: 'signerMismatch' }); M.render(); return; }
      u.stage = 'NEEDS_PERMISSION'; u.busy = false; u.artifactReady = true; u.needsPermission = !!A.state.flags.updateNeedPermission && !u.installPermissionGranted; M.render();
    }, 560);
  }
  ACT.updateCancelDownload = () => { const u = A.state.update; if (u.stage !== 'DOWNLOADING') return; u.stage = 'AVAILABLE'; u.busy = false; u.downloaded = 0; u.artifactReady = false; u.errorCode = null; u.failurePhase = null; };
  ACT.updateDiscardPending = () => { const u = A.state.update; if (u.stage !== 'NEEDS_PERMISSION') return; u.stage = 'IDLE'; u.busy = false; u.needsPermission = false; u.release = null; u.releaseDate = 0; u.total = 0; u.downloaded = 0; u.artifactReady = false; u.errorCode = null; u.failurePhase = null; u.successVersionName = null; };
  ACT.updateContinueInstall = () => { const u = A.state.update; if (u.needsPermission) { A.openModal({ kind: 'installPermissionAlert' }); return; } startInstalling(); };
  ACT.openInstallPermissionAlert = () => { const u = A.state.update; u.stage = 'NEEDS_PERMISSION'; u.needsPermission = false; if (!u.installPermissionGranted) { A.openModal({ kind: 'systemInstallPermission', allowed: false }); return; } A.closeModal(); startInstalling(); };
  ACT.updateInstallPermToggle = () => { const m = A.ui.modal; m.allowed = !m.allowed; if (m.allowed) A.state.update.installPermissionGranted = true; };
  ACT.updateInstallPermDone = () => { if (A.ui.modal && A.ui.modal.allowed) { A.state.update.needsPermission = false; A.state.update.installPermissionGranted = true; } A.closeModal(); };
  ACT.updateInstallPermBack = () => { A.closeModal(); };
  function startInstalling() {
    const u = A.state.update; const installErr = takeStageError('INSTALL'); u.stage = 'INSTALLING'; u.busy = true; M.render();
    A.after(() => {
      if (u.stage !== 'INSTALLING') return;
      if (installErr === 'UPD_CANCELLED') { u.stage = 'NEEDS_PERMISSION'; u.busy = false; u.errorCode = null; u.failurePhase = null; u.artifactReady = true; u.needsPermission = false; M.render(); return; }
      if (installErr) { u.stage = 'FAILED'; u.failurePhase = 'INSTALL'; u.errorCode = installErr; u.busy = false; u.artifactReady = true; M.render(); return; }
      if (A.state.flags.updateInstallFail) { u.stage = 'FAILED'; u.failurePhase = 'INSTALL'; u.errorCode = 'INSTALL_BUSY'; u.busy = false; u.artifactReady = true; M.render(); return; }
      u.stage = 'SUCCEEDED'; u.successVersionName = (u.release || {}).versionName || '1.4.13'; u.installedVersionName = u.successVersionName; u.busy = false; A.state.meta.version = u.successVersionName; M.render();
    }, 760);
  }
  ACT.updateConnectAfter = () => { ACT.updateConsumeSuccess(); ACT.requestStart(); };
  ACT.updateConsumeSuccess = () => { const u = A.state.update; u.stage = 'IDLE'; u.successVersionName = null; u.tunnelWasActive = false; };
  ACT.updateRetryInstall = () => { const u = A.state.update; if (!u.release && !u.artifactReady) return; u.errorCode = null; u.failurePhase = null; u.artifactReady = true; u.needsPermission = false; beginVerify(); };
  ACT.updateRetryAfterSigner = () => { A.closeModal(); A.state.update.stage = 'IDLE'; A.state.update.errorCode = null; A.state.update.failurePhase = null; };
  ACT.openUpdateLocalManifest = () => { A.openModal({ kind: 'filePicker', purpose: 'manifest' }); };
  ACT.openUpdateLocalApk = () => { A.openModal({ kind: 'filePicker', purpose: 'apk' }); };
  MR.updateConfirm = () => { const m = A.ui.modal, tunnelActive = model.tunnelOn(A.state.status.phase); const lines = m.cached ? ['Пакет уже скачан.', 'MIGA закроется на время установки.'] : ['Файл ' + fmt.mb(m.size) + '. MIGA закроется на время установки.']; if (tunnelActive) lines.push('Туннель отключится.'); lines.push('Настройки, правила и списки сохранятся.'); return C.dialog('Обновить MIGA до ' + esc(m.versionName) + '?', lines.map((l) => '<div>' + esc(l) + '</div>').join(''), C.textbtn('Отмена', 'closeModal') + C.textbtn(m.cached ? 'Установить' : 'Скачать и установить', 'confirmUpdate')); };
  MR.signerMismatch = () => C.dialog('Другой ключ подписи', '<div>Этот файл подписан другим ключом, поэтому Android не заменит приложение. Чтобы перейти на новую версию, удалите MIGA и установите её заново — настройки, правила и списки будут потеряны. Профили можно сохранить в «Обмене», если включён обычный режим; списки не экспортируются.</div>', C.textbtn('Закрыть', 'updateRetryAfterSigner'));
  MR.installPermissionAlert = () => C.dialog('Нужно разрешение', '<div>Откроется системный экран. Включите «Разрешить установку из этого источника» и вернитесь в MIGA.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Открыть настройки', 'openInstallPermissionAlert'));
  MR.systemInstallPermission = () => { const m = A.ui.modal; return '<div class="modal-layer" data-modal-backdrop="1"><div class="dialog wide" role="dialog" aria-modal="true"><h2 class="dialog-title">Установка неизвестных приложений</h2><div class="dialog-body"><div class="row gap8"><span class="server-avatar">M</span><div><div class="fs14 semibold" style="color:var(--on-surface)">MIGA</div><div class="fs12 muted">Разрешить установку из этого источника</div></div>' + C.switchHtml(m.allowed, 'updateInstallPermToggle', {}, { aria: 'Разрешить установку из этого источника' }) + '</div><div class="fs12 muted">Системные настройки Android · имитация. Приложение не открывает реальный экран настроек.</div></div><div class="dialog-actions">' + C.textbtn('Назад', 'updateInstallPermDone') + '</div></div></div>'; };
  ACT.openUpdateSourceChange = () => { A.ui.page = 'updateSource'; A.ui.sourceDraft = null; };
  ACT.openResetOfficialSource = () => { A.openModal({ kind: 'resetOfficialSource' }); };
  ACT.resetOfficialConfirm = () => { A.state.updateSource.current = model.makeBase().updateSource.current; A.state.updateSource.last = null; A.closeModal(); A.toast('Официальный источник обновлений восстановлен.'); };
  MR.resetOfficialSource = () => C.dialog('Вернуть официальный источник?', '<div>Обновления снова будут проверяться на официальном сайте MIGA. Сайт владельца будет забыт. Выбор сохранится после перезапуска.</div>', C.textbtn('Отмена', 'closeModal') + C.textbtn('Вернуть', 'resetOfficialConfirm'));
  ACT.sourceAddressInput = () => { if (!A.ui.sourceDraft || A.ui.sourceDraft.phase === 'CHECKING' || A.ui.sourceDraft.phase === 'SAVING') return; validateSource(A.ui.sourceDraft); };
  ACT.sourceCheckStart = () => {
    const d = A.ui.sourceDraft; if (!d || d.phase === 'CHECKING' || d.phase === 'SAVING') return;
    if (validateSource(d)) return;
    d.phase = 'CHECKING'; const token = ++d.token;
    const addr = d.address.trim(), norm = model.normalizeUpdateOrigin(addr), host = new URL(norm).hostname;
    const failAt = /unreachable/i.test(host) || host.endsWith('.invalid') ? 0 : /no-manifest/i.test(host) ? 1 : /signature/i.test(host) ? 2 : -1;
    for (let i = 0; i < 5; i++) {
      A.after(() => { if (A.ui.sourceDraft !== d || d.token !== token || d.phase !== 'CHECKING') return; d.steps[i].status = 'RUNNING'; M.render();
        A.after(() => { if (A.ui.sourceDraft !== d || d.token !== token || d.phase !== 'CHECKING') return;
          if (failAt === i) { d.steps[i].status = 'FAILED'; d.result = i === 0 ? 'Сайт источника недоступен. Проверьте подключение к интернету и повторите попытку позже.' : i === 1 ? 'По этому адресу нет данных об обновлениях MIGA.' : 'Подпись данных об обновлении не подтверждена. Источник не сохранён.'; d.phase = 'IDLE'; M.render(); }
          else { d.steps[i].status = 'DONE'; if (i === 4) { d.phase = 'CHECKED'; d.result = 'Источник проверен. Можно сохранить.'; } M.render(); }
        }, 280);
      }, 250 + i * 560);
    }
  };
  ACT.sourceCheckCancel = () => { const d = A.ui.sourceDraft; if (!d || d.phase !== 'CHECKING') return; d.token++; d.phase = 'IDLE'; d.steps = initialSteps(); d.result = 'Проверка отменена.'; };
  ACT.sourceSave = () => { const d = A.ui.sourceDraft; if (!d || d.phase !== 'CHECKED') return; d.phase = 'SAVING'; M.render(); const addr = d.address.trim(), norm = model.normalizeUpdateOrigin(addr); A.after(() => { if (!A.ui.sourceDraft) return; const host = new URL(norm).hostname; A.state.updateSource.current = { origin: norm, isOfficial: false, host, kindText: 'Источник выбран вручную.', manifestUrl: norm + '/update/android/' + (A.state.update.channel || 'qa') + '/v2/manifest.json', channel: A.state.update.channel || 'qa' }; A.state.updateSource.last = null; A.ui.sourceDraft = null; A.ui.page = 'updates'; A.toast('Источник обновлений сохранён.'); M.render(); }, 360); };
  ACT.sourceBack = () => { if (A.ui.sourceDraft && A.ui.sourceDraft.phase === 'SAVING') return; A.ui.sourceDraft = null; A.ui.page = 'updates'; };
  function takeStageError(prefix) {
    const value = String(A.state.flags.updateStageErrorNext || '');
    if (value.startsWith(prefix + ':')) { A.state.flags.updateStageErrorNext = ''; return value.slice(prefix.length + 1); }
    return '';
  }
  function installFailureReason(code) {
    const c = String(code || '').toUpperCase().replace(/^UPD_/, '');
    if (c === 'CANCELLED') return null;
    if (c === 'INSTALL_INVALID') return 'Система отклонила файл обновления как недействительный.';
    if (c === 'INSTALL_INCOMPATIBLE') return 'Обновление несовместимо с устройством или установленной MIGA.';
    if (c === 'STORAGE') return 'Системному установщику не хватило места. Освободите место на диске.';
    if (c === 'INSTALL_BUSY') return 'Система заблокировала установку. Проверьте Play Protect и повторите.';
    if (c === 'INSTALL_CONFLICT') return 'Система обнаружила конфликт с установленным приложением.';
    return 'Системный установщик сообщил об ошибке.';
  }
  // Texts copied from update/UpdateSection.kt UpdateTexts.error(). Both the
  // canonical UPD_* code and the short seeded code are accepted.
  function updateErrorText(code, release) {
    const c = String(code || '').toUpperCase().replace(/^UPD_/, '');
    const mb = Math.max(0, Math.ceil(Number(release && release.size || 0) / 1048576));
    switch (c) {
      case 'SOURCE_UNREACHABLE': return 'Сайт источника недоступен. Проверьте подключение к интернету и повторите попытку позже.';
      case 'NO_MANIFEST': return 'На сайте нет данных об обновлениях MIGA. Повторите проверку позже.';
      case 'TLS': case 'FETCH': return 'Нет подключения к интернету. Проверьте сеть и повторите.';
      case 'STORAGE': return 'Недостаточно места. Нужно ' + mb + ' МБ на диске.';
      case 'CANCELLED': return 'Установка отменена. MIGA работает в прежней версии.';
      case 'INSTALL_BUSY': return 'Система заблокировала установку. Проверьте Play Protect и повторите.';
      case 'NOT_ALLOWED': return 'Установка не началась: MIGA не разрешено устанавливать приложения.';
      case 'INSTALL': return 'Установка не началась. Системный установщик не принял файл обновления.';
      case 'LOCAL_SOURCE': return 'Не удалось прочитать выбранный файл. Повторите выбор.';
      case 'REVOKED': return 'Обновления отозваны. Установка не начата.';
      case 'KEY_REVOKED': return 'Ключ подписи отозван. Установка не начата.';
      case 'REVOKED_OFFERED': return 'Предлагаемая версия отозвана. Если отозвана и установленная версия, обновление недоступно — обратитесь в поддержку.';
      case 'VERIFICATION_STALE': return 'Данные об обновлении устарели. Проверьте обновления ещё раз.';
      case 'SEQUENCE_CONFLICT': return 'Манифест изменён без увеличения версии. Обновление отменено по требованию безопасности.';
      case 'SEQUENCE': return 'Данные об обновлении устарели. Установка не начата.';
      case 'APPLICABILITY': case 'DOWNGRADE': case 'PLATFORM': case 'APK_IDENTITY': return 'Файл обновления не подходит для этого приложения. Установка не начата.';
      case 'ENVELOPE': case 'BASE64': case 'CANONICAL': case 'SIG_INVALID': case 'KEY_UNKNOWN': case 'SCHEMA': return 'Подпись данных об обновлении не подтверждена. Установка не началась.';
      case 'MISSING_APK': return 'Скачанный файл обновления отсутствует. Проверьте обновления и скачайте его снова.';
      case 'HASH': case 'SIZE': return 'Файл обновления повреждён. Установка не начата.';
      case 'EXPIRED': case 'NOT_YET': case 'CHANNEL': case 'STATE': return 'Файл обновления повреждён или данные об обновлении устарели. Установка не начата.';
      default: return 'Установка не завершилась. MIGA осталась прежней версии. Повторите обновление.';
    }
  }
})(window);
