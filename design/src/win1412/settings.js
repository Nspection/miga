/* Windows 1.4.12 — Settings model (synthetic local imitation port of PreferencesPanel). */
(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const T = M.win1412tunnel;
  const clone = (v) => JSON.parse(JSON.stringify(v));
  const DEFAULT_RULES = 'https://rules.example.test/miga';
  const DEFAULT_RULES_SOURCE = 'https://rules.example.test/default';
  const UPDATE_STEPS = [
    { key: 'download', label: 'Скачиваем обновление…', progress: 30 },
    { key: 'verify', label: 'Проверяем подпись…', progress: 52 },
    { key: 'backup', label: 'Создаём резервную копию…', progress: 68 },
    { key: 'install', label: 'Устанавливаем обновление…', progress: 88 },
    { key: 'restart', label: 'Перезапускаем MIGA…', progress: 98 }
  ];
  let notifySettings = null, stateGetter = null, updateJobSeq = 0;
  function setNotifier(fn, getter) { notifySettings = fn; stateGetter = getter || null; }

  function create(state) {
    const id = state.scenarioId || '';
    const p = {
      serviceEnabled: true,
      serviceNotice: null,
      updates: { available: false, installed: '1.4.12', buildVersion: '1.4.12.0', version: '1.4.13', detail: 'Обновлений нет · проверено сегодня в 11:53', dialog: null, noticeVisible: false, error: '',
        cachedMsi: false, artifactSizeText: '42,0 МБ', artifactDateText: '25 декабря 2026', notes: '', detailsExpanded: false,
        blockInfo: null, scrollOfferIntoView: false, standBlock: '', standUacCancel: false, standBlockAfterDownload: false,
        sourceUrl: 'https://updates.example.test/miga', sourceDraft: 'https://updates.example.test/miga', sourceName: 'Сайт обновлений', isOfficial: true, sourceChannel: 'stable', sourceOriginKind: 'Источник по умолчанию.', sourceEditing: false, sourceError: '' },
      rulesUrl: DEFAULT_RULES, rulesDraft: DEFAULT_RULES, defaultRulesUrl: DEFAULT_RULES_SOURCE, sourceStatus: '', sourceError: '',
      mss: '1400', protocol: 'auto', dns: true, logLevel: 'none',
      saved: { mss: '1400', protocol: 'auto', dns: true, logLevel: 'none' },
      mssError: '', dirty: false, externalDirty: false, help: null, modal: null,
      diagText: 'Туннель · Работает', notice: null, focusField: null
    };
    if (id === 'settings-update-available-dark' || id === 'settings-update-notice-dark') {
      p.updates.available = true; p.updates.detail = 'Доступно обновление 1.4.13'; p.updates.noticeVisible = true;
    }
    if (id === 'miga26-update-block-dark') {
      p.updates.installed = '1.4.15';
      p.updates.buildVersion = '1.4.15.0';
      p.updates.version = '1.4.16';
      p.updates.available = true;
      p.updates.detail = 'Доступно обновление 1.4.16';
      p.updates.noticeVisible = true;
      p.updates.notes = 'Исправлена проверка готовности перед установкой и отображение причины блокировки рядом с кнопкой обновления.';
      state.tunnel.usingRoutingLibrary = true;
      state.tunnel.hasRoutingLibrary = true;
    }
    if (id === 'settings-service-disabled-dark') p.serviceEnabled = false;
    if (id === 'settings-update-error-dark') { p.updates.error = 'Не удалось проверить обновления. Проверьте соединение и повторите.'; p.updates.detail = 'Не удалось проверить обновления'; }
    if (id === 'settings-library-dark') state.tunnel.usingRoutingLibrary = true;
    if (id === 'settings-library-dark' || id === 'settings-max-dark' || id === 'settings-small-dark' || id === 'settings-light-screen' || id === 'settings-update-available-dark') {
      state.tunnel.usingRoutingLibrary = true; state.tunnel.hasRoutingLibrary = true;
    }
    if (state.tunnel.localState === null) p.serviceEnabled = false;
    return p;
  }
  function current(state) { return state.preferences; }
  function validSource(value) {
    if (typeof value !== 'string' || value.length > 1024) return false;
    try { const u = new URL(value); return u.protocol === 'https:' && !u.username && !u.password && !u.search && !u.hash; }
    catch (_) { return false; }
  }
  function validateMss(value) {
    const s = String(value == null ? '' : value);
    if (!/^\d+$/.test(s) || s.length === 0) return 'MSS должен быть целым числом от 1 до 65535.';
    const n = Number(s); return n < 1 || n > 65535 ? 'MSS должен быть целым числом от 1 до 65535.' : '';
  }
  function recomputeDirty(state) {
    const p = current(state); if (!p) return;
    const otherDirty = !!state.tunnel.profileEdits && !p.dirty && !(state.routes && state.routes.dirty);
    if (otherDirty) p.externalDirty = true;
    else if (!state.tunnel.profileEdits) p.externalDirty = false;
    p.dirty = p.mss !== p.saved.mss || p.protocol !== p.saved.protocol || !!p.dns !== !!p.saved.dns;
    state.tunnel.profileEdits = p.dirty || !!(state.routes && state.routes.dirty) || !!p.externalDirty;
  }
  function apply(state) {
    const p = current(state); if (!p) return;
    p.saved = { mss: p.mss, protocol: p.protocol, dns: !!p.dns, logLevel: p.logLevel };
    p.dirty = false; p.externalDirty = false;
  }
  function flash(state, text, kind) { state.preferences.notice = { text, kind: kind || 'info' }; }
  function vpsServerLabel(record) {
    if (!record) return '«NewYork» (203.0.113.42)';
    const name = record.displayName || 'VPS';
    return record.host ? `«${name}» (${record.host})` : `«${name}»`;
  }
  function detectUpdateBlocker(state) {
    const p = state && state.preferences;
    const u = p && p.updates;
    const ver = (u && u.version) || '1.4.16';
    const admin = state && state.serversAdmin;
    const records = (admin && Array.isArray(admin.records)) ? admin.records : [];
    const S = M.win1412servers;
    const N = M.win1412model;
    const defaultTarget = records.find((r) => r.id === 'vps-newyork') || records[0] || null;

    const busyRecord = records.find((r) => r.busy || (r.maintenance && r.maintenance.status === 'running'));
    if (busyRecord || (u && u.standBlock === 'vps-busy')) {
      const rec = busyRecord || defaultTarget;
      const op = (rec && rec.activeOperationLabel) || (rec && rec.maintenance && rec.maintenance.kind === 'install' ? 'установка службы MIGA' : 'обновление службы MIGA');
      return {
        code: 'vps-busy',
        title: 'Обновление временно заблокировано',
        reason: `На сервере ${vpsServerLabel(rec)} сейчас выполняется операция: ${op}.`,
        step: `Дождитесь завершения операции в разделе «Серверы → Администрирование» и нажмите «Обновить до ${ver}» снова.`,
        cardId: rec ? rec.id : null,
        navLabel: rec ? `Открыть сервер ${rec.displayName}` : 'Открыть Серверы → Администрирование'
      };
    }

    const sshPwRecord = records.find((r) => r.sshPasswordEditing || r.pendingSshPassword || (r.ownerEditor && r.ownerEditor.purpose === 'ssh-password'));
    if (sshPwRecord || (u && u.standBlock === 'vps-ssh-password')) {
      const rec = sshPwRecord || defaultTarget;
      return {
        code: 'vps-ssh-password',
        title: 'Обновление временно заблокировано',
        reason: `Для сервера ${vpsServerLabel(rec)} не завершена замена пароля SSH.`,
        step: `Сохраните или отмените замену пароля SSH в карточке сервера, затем нажмите «Обновить до ${ver}» снова. Правки не потеряются.`,
        cardId: rec ? rec.id : null,
        navLabel: rec ? `Открыть сервер ${rec.displayName}` : 'Открыть Серверы → Администрирование'
      };
    }

    const dirtyRecord = records.find((r) => r.cardDirty || r.ownerEditor || (S && typeof S.settingsDirty === 'function' && S.settingsDirty(r)));
    if ((admin && admin.draft) || dirtyRecord || (u && u.standBlock === 'vps-dirty')) {
      if (admin && admin.draft) {
        const name = admin.draft.displayName || admin.draft.host || 'Новый сервер';
        return {
          code: 'vps-dirty',
          title: 'Обновление временно заблокировано',
          reason: `В разделе «Серверы → Администрирование» открыт несохранённый черновик сервера «${name}».`,
          step: `Сохраните сервер или нажмите «‹ Назад», чтобы отменить черновик, затем нажмите «Обновить до ${ver}» снова.`,
          cardId: 'draft',
          navLabel: 'Перейти к черновику сервера'
        };
      }
      const rec = dirtyRecord || defaultTarget;
      return {
        code: 'vps-dirty',
        title: 'Обновление временно заблокировано',
        reason: `В карточке сервера ${vpsServerLabel(rec)} есть несохранённые изменения.`,
        step: `Сохраните или отмените изменения в карточке сервера, затем нажмите «Обновить до ${ver}» снова. Правки сохранятся.`,
        cardId: rec ? rec.id : null,
        navLabel: rec ? `Открыть сервер ${rec.displayName}` : 'Открыть Серверы → Администрирование'
      };
    }

    const pendingRecord = records.find((r) => (Array.isArray(r.pendingOps) && r.pendingOps.length > 0) || (r.maintenance && r.maintenance.pending));
    if (pendingRecord || (u && u.standBlock === 'vps-pending')) {
      const rec = pendingRecord || defaultTarget;
      return {
        code: 'vps-pending',
        title: 'Обновление временно заблокировано',
        reason: `На сервере ${vpsServerLabel(rec)} есть операция с неподтверждённым исходом.`,
        step: `Откройте карточку сервера в разделе «Серверы → Администрирование» и проверьте исход операции, затем повторите обновление.`,
        cardId: rec ? rec.id : null,
        navLabel: rec ? `Открыть сервер ${rec.displayName}` : 'Открыть Серверы → Администрирование'
      };
    }

    if (state && state.tunnel && (state.tunnel.applyingConfiguration || state.tunnel.serviceTransitionInProgress)) {
      return {
        code: 'vpn-busy',
        title: 'Обновление временно заблокировано',
        reason: 'Сейчас выполняется изменение конфигурации VPN.',
        step: `Дождитесь завершения применения конфигурации и нажмите «Обновить до ${ver}» снова.`,
        cardId: null,
        navLabel: ''
      };
    }

    const hasVpnEdits = !!(N && typeof N.hasUnsavedChanges === 'function' && N.hasUnsavedChanges(state));
    if (hasVpnEdits || (u && u.standBlock === 'vpn-dirty')) {
      return {
        code: 'vpn-dirty',
        title: 'Обновление временно заблокировано',
        reason: 'Есть несохранённые изменения конфигурации VPN (туннель, маршруты или параметры подключения).',
        step: `Нажмите «Применить изменения» или «Отменить изменения» в левой панели, затем нажмите «Обновить до ${ver}» снова.`,
        cardId: null,
        navLabel: 'Закрыть окно и перейти к панели'
      };
    }

    if (u && u.standBlock === 'second-session') {
      return {
        code: 'second-session',
        title: 'Обновление временно заблокировано',
        reason: 'MIGA уже открыта в другом сеансе Windows (WORKSTATION\\Admin).',
        step: `Закройте MIGA в другом сеансе Windows и нажмите «Обновить до ${ver}» снова.`,
        cardId: null,
        navLabel: ''
      };
    }

    if (u && u.standBlock === 'low-space') {
      return {
        code: 'low-space',
        title: 'Недостаточно места на диске',
        reason: 'Для установки обновления недостаточно свободного места на системном диске: нужно 180 МБ, свободно 95 МБ.',
        step: `Освободите место на системном диске и нажмите «Обновить до ${ver}» снова.`,
        cardId: null,
        navLabel: ''
      };
    }

    return null;
  }

  function syncLiveBlock(state) {
    const u = state && state.preferences && state.preferences.updates;
    if (!u || !u.blockInfo) return;
    if (u.blockInfo.code === 'uac-cancel') return;
    u.blockInfo = detectUpdateBlocker(state);
  }

  function resolveAllBlockers(state) {
    const u = state && state.preferences && state.preferences.updates;
    const admin = state && state.serversAdmin;
    if (admin) {
      admin.draft = null;
      if (state.adminView === 'card' && !admin.selectedId && admin.records && admin.records[0]) admin.selectedId = admin.records[0].id;
      for (const r of admin.records || []) {
        r.busy = false;
        r.activeOperationLabel = '';
        r.sshPasswordEditing = false;
        r.sshPasswordDraft = '';
        r.sshPasswordError = '';
        r.cardDirty = false;
        if (r.savedName !== undefined) r.draftName = r.savedName;
        if (r.savedHost !== undefined) r.draftHost = r.savedHost;
        if (r.savedSshUser !== undefined) r.draftSshUser = r.savedSshUser;
        r.ownerEditor = null;
        r.editingOwner = false;
        if (Array.isArray(r.pendingOps)) r.pendingOps = [];
        if (r.maintenance) {
          if (r.maintenance.timerId != null) { clearTimeout(r.maintenance.timerId); r.maintenance.timerId = null; }
          r.maintenance.status = 'idle';
          r.maintenance.pending = null;
        }
        if (r.settings && r.settings.draft) {
          r.settings.draft = { dnsServer: r.settings.dnsServer, logLevel: r.settings.logLevel, maxSessions: String(r.settings.maxSessions), revision: r.settings.revision };
        }
      }
    }
    if (M.win1412model && typeof M.win1412model.hasUnsavedChanges === 'function' && M.win1412model.hasUnsavedChanges(state)) {
      M.win1412model.discardNetworkDraft(state);
    }
    if (u) {
      u.standBlock = '';
      u.standUacCancel = false;
      u.standBlockAfterDownload = false;
      u.blockInfo = null;
    }
    return true;
  }

  function openUpdateDialog(state) {
    const u = state.preferences.updates;
    if (u.job) { u.dialog = { mode: 'progress' }; return; }
    u.sourceEditing = false; u.sourceError = ''; u.sourceDraft = u.sourceUrl;
    syncLiveBlock(state);
    u.scrollOfferIntoView = !!(u.available && (u.blockInfo || u.noticeVisible));
    u.dialog = { mode: u.error ? 'error' : u.available ? 'offer' : 'uptodate', checking: false };
  }
  function checkUpdates(state) {
    const p = state.preferences; const u = p.updates;
    if (u.job) return;
    if (u.error) { u.error = ''; u.detail = 'Обновлений нет · проверено сегодня в 12:00'; }
    syncLiveBlock(state);
    u.scrollOfferIntoView = !!u.available;
    u.dialog = { mode: u.available ? 'offer' : 'uptodate', checking: false };
    if (!u.available) { u.detail = 'Обновлений нет · проверено сегодня в 12:00'; }
  }
  function installUpdate(state) {
    const u = state.preferences.updates;
    const blocker = detectUpdateBlocker(state);
    if (blocker) {
      u.blockInfo = blocker;
      u.scrollOfferIntoView = true;
      u.dialog = { mode: 'offer' };
      return false;
    }
    u.blockInfo = null;
    u.dialog = { mode: 'confirm', confirming: true };
    return true;
  }
  function confirmUpdate(state) {
    const u = state.preferences.updates;
    if (u.job || !u.available) return;
    const blocker = detectUpdateBlocker(state);
    if (blocker) {
      u.blockInfo = blocker;
      u.scrollOfferIntoView = true;
      u.dialog = { mode: 'offer' };
      return;
    }
    u.blockInfo = null;
    const startIndex = u.cachedMsi ? 1 : 0;
    u.job = { id: ++updateJobSeq, index: startIndex, phase: UPDATE_STEPS[startIndex].key, progress: u.cachedMsi ? 52 : 5, attempt: (u.attempt || 0) + 1, failAt: u.nextUpdateFailure || '', usedCache: !!u.cachedMsi };
    u.attempt = u.job.attempt; u.nextUpdateFailure = ''; u.dialog = { mode: 'progress' }; u.cancelled = false; u.lastUpdateError = '';
    scheduleUpdateTick(state, u.job.id);
  }
  function clearUpdateTimer(job) { if (job && job.timerId != null) { clearTimeout(job.timerId); job.timerId = null; } }
  function scheduleUpdateTick(state, jobId) {
    const u = state.preferences && state.preferences.updates; if (!u || !u.job || u.job.id !== jobId) return;
    if (!notifySettings) return; // model tests drive advanceUpdate(state) explicitly
    u.job.timerId = setTimeout(function () {
      const now = state.preferences && state.preferences.updates;
      if (!now || !now.job || now.job.id !== jobId) return;
      if (stateGetter && stateGetter() !== state) return;
      advanceUpdate(state);
      if (notifySettings) notifySettings();
      if (now.job && now.job.id === jobId) scheduleUpdateTick(state, jobId);
    }, 220);
    if (u.job.timerId && typeof u.job.timerId.unref === 'function') u.job.timerId.unref();
  }
  function advanceUpdate(state) {
    const u = state.preferences && state.preferences.updates, job = u && u.job; if (!job) return false;
    if (job.timerId != null) job.timerId = null;
    const step = UPDATE_STEPS[job.index];
    if (job.failAt && job.failAt === job.phase) {
      clearUpdateTimer(job);
      u.lastUpdateError = 'Не удалось выполнить этап «' + step.label.replace(/…$/, '') + '». Установка отменена, версия ' + u.installed + ' сохранена.';
      u.job = null; u.dialog = { mode: 'install-error', phase: step.key, attempt: job.attempt };
      return true;
    }
    if (job.phase === 'verify') {
      u.cachedMsi = true;
      if (u.standBlockAfterDownload) {
        u.standBlockAfterDownload = false;
        if (!u.standBlock) u.standBlock = 'vps-dirty';
      }
      const lateBlocker = detectUpdateBlocker(state);
      if (lateBlocker) {
        clearUpdateTimer(job);
        u.job = null;
        u.blockInfo = lateBlocker;
        u.scrollOfferIntoView = true;
        u.dialog = { mode: 'offer' };
        return true;
      }
    }
    if (job.phase === 'install' && u.standUacCancel) {
      clearUpdateTimer(job);
      u.cachedMsi = true;
      u.job = null;
      u.blockInfo = {
        code: 'uac-cancel',
        title: 'Установка отменена',
        reason: `Запрос прав администратора (UAC) отменён. Установка не начата, текущая версия ${u.installed} и подключение сохранены.`,
        step: `Нажмите «Обновить до ${u.version}» снова и подтвердите запрос прав администратора.`,
        cardId: null,
        navLabel: ''
      };
      u.scrollOfferIntoView = true;
      u.dialog = { mode: 'offer' };
      return true;
    }
    if (job.index + 1 >= UPDATE_STEPS.length) {
      u.installed = u.version; u.buildVersion = u.version + '.0'; u.available = false; u.cachedMsi = false; u.blockInfo = null;
      u.detail = 'Обновлений нет · проверено сегодня в 12:00'; u.noticeVisible = false;
      u.job = null; u.dialog = { mode: 'done' }; u.lastUpdateError = '';
      flash(state, 'MIGA обновлена до ' + u.installed + '.', 'success');
      return true;
    }
    job.index += 1; job.phase = UPDATE_STEPS[job.index].key; job.progress = UPDATE_STEPS[job.index].progress;
    u.dialog = { mode: 'progress' };
    return true;
  }
  function cancelUpdate(state) {
    const u = state.preferences && state.preferences.updates, job = u && u.job; if (!job || job.phase !== 'download') return false;
    clearUpdateTimer(job); u.job = null; u.dialog = { mode: 'offer' }; u.cancelled = true; u.lastUpdateError = '';
    return true;
  }
  function retryUpdateInstall(state) {
    const u = state.preferences && state.preferences.updates; if (!u || u.dialog == null || u.dialog.mode !== 'install-error') return false;
    u.dialog = { mode: 'confirm' }; return true;
  }
  const SOURCE_STEPS = ['Защищённое соединение (HTTPS)', 'Манифест обновлений', 'Подпись обновления', 'Канал и время публикации', 'Файл обновления'];
  function sourceOrigin(input) {
    const text = String(input || '').trim();
    const local = 'Укажите адрес сайта в интернете, а не локальный или служебный адрес.';
    if (!text) return {error:'Введите адрес сайта.'};
    if (text.length > 320) return {error:'Адрес слишком длинный.'};
    if (/^http:\/\//i.test(text)) return {error:'Обновления принимаются только по HTTPS. Замените http:// на https://.'};
    if (!/^https:\/\//i.test(text)) return {error:'Адрес должен начинаться с https://.'};
    let url;
    try { url = new URL(text); } catch { return {error:'Адрес сайта указан неверно.'}; }
    if (url.username || url.password) return {error:'В адресе не должно быть имени пользователя и пароля.'};
    if (/[?#]/.test(text) || url.pathname !== '/') return {error:'Укажите только адрес сайта — без пути, параметров и #.'};
    if (url.port) return {error:'Укажите стандартный порт 443 или не указывайте порт.'};
    const host = url.hostname.replace(/\.+$/, '');
    if (!host || host.length > 253) return {error:'Адрес слишком длинный.'};
    const ip = /^\d+\.\d+\.\d+\.\d+$/.test(host) || host.startsWith('[');
    if (ip) {
      const [a,b] = host.split('.').map(Number);
      if (a===0 || a===10 || a===127 || a>=224 || a===172 && b>=16 && b<=31 ||
          a===192 && b===168 || a===169 && b===254 || /^\[(::1\]|fe[89a-f]|ff)/i.test(host)) return {error:local};
    } else if (/(^|\.)localhost$|\.local$/.test(host) ||
        host.split('.').some(x => !/^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$/.test(x))) return {error:local};
    return {origin:'https://'+host, host, ip};
  }
  function editSource(u, text) {
    u.sourceDraft = text;
    u.sourceError = sourceOrigin(text).error || '';
    u.check = { index:0, status:'idle', origin:'', result:'' };
  }
  function advanceSource(u, job = u.check) {
    if (!u.sourceEditing || !job || u.check !== job || job.status !== 'checking') return;
    if (u.sourceFailureStep === job.index) {
      u.sourceFailureStep = null;
      job.status = 'failed';
      job.result = 'Не удалось проверить обновления. Повторите попытку.';
    } else if (++job.index === SOURCE_STEPS.length) {
      job.status = 'done';
      job.result = 'Источник проверен. Можно сохранить.';
    }
  }
  function checkSource(state) {
    const u = state.preferences.updates;
    if (u.check?.status === 'checking') {
      u.check.status = 'cancelled';
      u.check.result = 'Проверка отменена.';
      return;
    }
    editSource(u, u.sourceDraft);
    if (u.sourceError) return;
    const job = u.check;
    job.origin = sourceOrigin(u.sourceDraft).origin;
    job.status = 'checking';
    job.result = 'Проверяем источник…';
    // No request leaves the stand. A stale timer cannot validate another draft.
    if (notifySettings) setTimeout(function tick() {
      if ((stateGetter && stateGetter() !== state) || !u.sourceEditing || u.check !== job || job.status !== 'checking') return;
      advanceSource(u,job);
      notifySettings();
      if (job.status === 'checking') setTimeout(tick,180);
    },180);
  }
  function handleChange(state, el) {
    const p = state.preferences; const kind = el.dataset.change; if (!p || !kind) return false;
    if (kind === '1412-pref-source-input') { p.rulesDraft = el.value; p.sourceError = ''; return true; }
    if (kind === '1412-pref-mss') { p.mss = el.value; p.mssError = validateMss(el.value); recomputeDirty(state); return true; }
    if (kind === '1412-pref-protocol') { p.protocol = el.value; recomputeDirty(state); return true; }
    if (kind === '1412-pref-dns') { p.dns = !!el.checked; recomputeDirty(state); return true; }
    if (kind === '1412-pref-log-level') {
      if (!T.canInteractWithConfiguration(state.tunnel)) return true;
      p.logLevel = el.value;
      p.saved.logLevel = el.value;
      return true;
    }
    if (kind === '1412-pref-update-source-input') { if (p.updates.sourceEditing && p.updates.check?.status !== 'checking' && p.updates.sourceDraft !== el.value) editSource(p.updates,el.value); return true; }
    if (kind === '1412-pref-library') {
      const next = !!el.checked;
      if (next !== !!state.tunnel.usingRoutingLibrary) {
        p.modal = { type: 'library', next,
          text: (next ? 'Включить маршруты по спискам? При первом включении правила будут скопированы в списки. К обычным правилам можно вернуться здесь.' : 'Вернуться к обычным правилам? Списки и их назначения сохранятся.') + ' Правки останутся в черновике до применения.' };
      }
      return true;
    }
    return false;
  }
  function handleAction(state, action, el) {
    const p = state.preferences; if (!p || !action || !action.startsWith('1412-pref-')) return false;
    if (action === '1412-pref-service') {
      if (p.serviceEnabled) {
        p.serviceEnabled = false; p.diagText = 'Туннель · Остановлена';
        p.serviceNotice = 'Служба MigaClient остановлена.';
      } else p.modal = { type: 'service-enable', text: 'Запустить службу MigaClient? Для этого понадобятся права администратора.' };
      return true;
    }
    if (action === '1412-pref-updates-open') { openUpdateDialog(state); return true; }
    if (action === '1412-pref-updates-check') { checkUpdates(state); return true; }
    if (action === '1412-pref-updates-close') { p.updates.dialog = null; return true; }
    if (action === '1412-pref-update-source-change') {
      const u = p.updates;
      u.sourceEditing = true;
      editSource(u, u.sourceOriginKind === 'Источник по умолчанию.' ? '' : u.sourceUrl);
      u.sourceError = '';
      u.check.result = 'Проверка ещё не выполнялась.';
      return true;
    }
    if (action === '1412-pref-update-source-cancel') {
      p.updates.sourceEditing = false;
      editSource(p.updates,p.updates.sourceUrl);
      return true;
    }
    if (action === '1412-pref-update-source-check') {
      if (p.updates.sourceEditing) checkSource(state);
      return true;
    }
    if (action === '1412-pref-update-source-save') {
      const u = p.updates, parsed = sourceOrigin(u.sourceDraft);
      if (!u.sourceEditing || u.check?.status !== 'done' || !parsed.origin || u.check.origin !== parsed.origin) return true;
      u.sourceUrl = parsed.origin;
      u.sourceName = 'Сайт владельца: ' + parsed.host;
      u.isOfficial = false;
      u.sourceOriginKind = 'Источник выбран вручную.';
      u.sourceEditing = false;
      u.sourceError = '';
      return true;
    }
    if (action === '1412-pref-update-source-reset') {
      if (!p.updates.isOfficial) p.updates.confirmReset = true;
      return true;
    }
    if (action === '1412-pref-update-source-reset-cancel') { p.updates.confirmReset = false; return true; }
    if (action === '1412-pref-update-source-reset-confirm' && p.updates.confirmReset) {
      const u = p.updates;
      u.confirmReset = false;
      u.isOfficial = true;
      u.sourceUrl = 'https://updates.example.test/miga';
      u.sourceName = 'Сайт обновлений';
      u.sourceOriginKind = 'Источник по умолчанию.';
      u.sourceDraft = u.sourceUrl;
      u.sourceError = '';
      return true;
    }
    if (action === '1412-pref-update-install') { installUpdate(state); return true; }
    if (action === '1412-pref-update-details') { p.updates.detailsExpanded = !p.updates.detailsExpanded; return true; }
    if (action === '1412-pref-update-block-nav') {
      const blk = p.updates.blockInfo;
      p.updates.dialog = null;
      if (blk && blk.cardId && state.serversAdmin) {
        state.section = 'servers';
        state.serversTab = 'admin';
        state.adminView = 'card';
        if (blk.cardId !== 'draft') {
          state.serversAdmin.draft = null;
          state.serversAdmin.selectedId = blk.cardId;
          if (M.win1412servers && M.win1412servers.syncServerContext) M.win1412servers.syncServerContext(state);
        }
      }
      return true;
    }
    if (action === '1412-pref-update-confirm') { confirmUpdate(state); return true; }
    if (action === '1412-pref-update-cancel-progress') { cancelUpdate(state); return true; }
    if (action === '1412-pref-update-install-retry') { retryUpdateInstall(state); return true; }
    if (action === '1412-pref-update-notice-install') { openUpdateDialog(state); p.updates.dialog = { mode: 'confirm', confirming: true }; return true; }
    if (action === '1412-pref-update-notice-later' || action === '1412-pref-update-notice-close') { p.updates.noticeVisible = false; p.updates.dialog = null; return true; }
    if (action === '1412-pref-help') { p.help = p.help === el.dataset.help ? null : (el.dataset.help || null); return true; }
    if (action === '1412-pref-source-save') {
      const v = String(p.rulesDraft || '').trim();
      if (v && !validSource(v)) { p.sourceError = 'Введите HTTPS-адрес репозитория без параметров.'; return true; }
      p.sourceError = ''; p.rulesUrl = v ? v.replace(/\/+$/, '') : p.defaultRulesUrl; p.rulesDraft = p.rulesUrl;
      p.sourceStatus = v ? 'Источник сохранён.' : 'Выбран источник по умолчанию.'; return true;
    }
    if (action === '1412-pref-source-reset') {
      p.sourceError = ''; p.rulesUrl = p.defaultRulesUrl; p.rulesDraft = p.defaultRulesUrl; p.sourceStatus = 'Выбран источник по умолчанию: ' + p.defaultRulesUrl; return true;
    }
    if (action === '1412-pref-status-refresh') { p.diagText = 'Туннель · ' + (state.tunnel.localState === 'Running' ? 'Работает' : 'Остановлена'); flash(state, 'Статус обновлён.'); return true; }
    if (action === '1412-pref-log-open') { p.modal = { type: 'log' }; return true; }
    if (action === '1412-pref-diag-check') { p.modal = { type: 'diag' }; return true; }
    if (action === '1412-pref-modal-cancel') { p.modal = null; return true; }
    if (action === '1412-pref-modal-confirm') {
      if (!p.modal) return true; const m = p.modal;
      if (m.type === 'library') {
        const ok = T.switchRoutingLibrary(state.tunnel, m.next);
        if (ok && state.routes) {
          state.routes.showListsFromProfile = false;
          if (m.next) state.routes.manual = null;
          else {
            const prof = state.tunnel.profiles.find((x) => x.id === state.tunnel.splitPrimaryServerId) || state.tunnel.profiles[0];
            if (prof) state.routes.manual = { profileId: prof.id, tab: 'apps', search: '', selected: [], input: '', error: '', picker: null, fileDialog: null, menuOpen: false, confirmDeleteAll: false, transfer: null };
          }
        }
        p.modal = null; return true;
      }
      if (m.type === 'service-enable') { p.serviceEnabled = true; p.diagText = 'Туннель · Работает'; p.serviceNotice = 'Служба MigaClient работает · Автозапуск включён'; p.modal = null; return true; }
      if (m.type === 'update-install') { confirmUpdate(state); return true; }
      if (m.type === 'diag') { p.modal = { type: 'diag' }; return true; }
      p.modal = null; return true;
    }
    if (action === '1412-pref-notice-close') { p.notice = null; return true; }
    return false;
  }
  function handleKey(state, key) {
    const p = state.preferences; if (!p || key !== 'Escape') return false;
    if (p.modal) { p.modal = null; return true; }
    if (p.updates.confirmReset) return handleAction(state, '1412-pref-update-source-reset-cancel');
    if (p.updates.sourceEditing) return handleAction(state, '1412-pref-update-source-cancel');
    if (p.updates.dialog) { if (p.updates.dialog.mode === 'progress' && p.updates.job) return true; p.updates.dialog = null; return true; }
    if (p.help) { p.help = null; return true; }
    return false;
  }
  M.win1412settings = { create, current, validSource, validateMss, recomputeDirty, apply, handleChange, handleAction, handleKey, clone, setNotifier, advanceUpdate, cancelUpdate, sourceOrigin, advanceSource, detectUpdateBlocker, syncLiveBlock, resolveAllBlockers, SOURCE_STEPS, UPDATE_STEPS };
})(typeof globalThis !== 'undefined' ? globalThis : this);
