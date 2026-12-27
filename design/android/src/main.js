/* Entry point, rendering, events and the external QA harness. */
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, model = M.model, esc = model.esc;
  const ACT = M.actions = M.actions || {}, MR = M.modalRenderers = M.modalRenderers || {}, S = M.screens = M.screens || {};
  let rootEl = null;

  function iconForPage(p) { return p === 'tunnel' ? 'tunnel' : p === 'servers' ? 'servers' : p === 'transfer' ? 'transfer' : 'routes'; }
  function navSection(page) { return page === 'vps' || page === 'serverDetails' ? 'servers' : page === 'primaryServer' ? 'tunnel' : page; }
  function pageTitleFor(p) { return { tunnel: 'Туннель', servers: 'Серверы', routes: 'Маршруты', transfer: 'Импорт / Экспорт' }[p] || p; }
  S.applyControls = () => {
    const action = A.applyAction();
    if (!action) return '';
    const summary = 'Что ожидает применения · ' + (A.pendingSummary().length + Number(A.hasAppliedLag()));
    return '<div class="apply-strip"><div aria-live="polite">' + C.textbtn(summary, 'openPendingChanges') +
      '<div id="apply-status" class="sr-only">' + esc(action.status) + '</div></div>' +
      '<button type="button" class="btn filled full" data-act="applyChanges" aria-describedby="apply-status" ' +
      (action.enabled ? '' : 'disabled') + '>' + esc(action.label) + '</button></div>';
  };
  function bottomBar() {
    if (A.ui.editor !== 'NONE') return '';
    const page = A.ui.page, section = navSection(page), pages = ['tunnel', 'servers', 'routes', 'transfer'];
    let h = '<div class="bottombar"><div class="divider"></div>';
    if (page !== 'tunnel') h += S.applyControls();
    h += '<div class="navgrid"><div class="navrow">' + pages.map((p) => '<button type="button" role="tab" aria-selected="' + (section === p) + '" class="navitem ' + (section === p ? 'selected' : '') + '" data-act="navPage" data-page="' + p + '">' + C.icon(iconForPage(p), 18) + '<span class="nav-label">' + pageTitleFor(p) + '</span></button>').join('') + '</div></div></div>';
    return h;
  }
  function screenHtml() {
    if (A.ui.closed) return '<div class="closed-layer"><div class="server-avatar" style="width:54px;height:54px;font-size:24px;border-radius:17px">M</div><div class="fs18 bold">MIGA закрыта</div><div class="fs14 muted">Выход из приложения имитируется. Черновик не применён и не сохранён.</div><button type="button" class="btn filled" data-act="reopenApp">Открыть MIGA</button></div>';
    if (['ADD', 'ADD_ADMIN', 'SERVER'].includes(A.ui.editor)) return S.packageImportScreen();
    if (A.ui.editor === 'IP' || A.ui.editor === 'DOMAIN') return S.editIpDomain();
    switch (A.ui.page) {
      case 'tunnel': return S.tunnel();
      case 'primaryServer': return S.primary();
      case 'servers': return S.servers();
      case 'serverDetails': return S.serverDetails();
      case 'vps': return S.vpsPage();
      case 'transfer': return S.transfer();
      case 'routes': return S.routes();
      case 'settings': return S.settings();
      case 'diagnostics': return S.diagnostics();
      case 'about': return S.about();
      case 'updates': return S.updates();
      case 'updateSource': return S.updateSourceScreen();
      default: return S.tunnel();
    }
  }
  function pickerDialog() {
    const p = A.ui.picker; if (!p) return '';
    const query = String(p.query || '').toLowerCase();
    const options = p.options.filter((o) => !query || String(o.label).toLowerCase().includes(query));
    let b = C.tf('Поиск сервера', p.query || '', 'ui.picker.query', { live: true, id: 'picker-search' }) + '<div class="stack" style="max-height:260px;overflow:auto">' + (options.length === 0 ? '<div class="fs14 muted" style="padding:10px 0">Сервер не найден</div>' : options.map((o) => '<button type="button" class="option-row" data-act="pickOption" data-value="' + esc(o.id) + '" ' + (p.current === o.id ? 'style="font-weight:600"' : '') + '><span class="grow">' + esc(o.label) + '</span>' + (p.current === o.id ? '<span class="primary">✓</span>' : '') + '</button>').join('')) + '</div>' + (p.purpose === 'assignRouting' && !p.adding && p.canAddAnother ? '<button type="button" class="textbtn" data-act="routingAddAnother">＋ Ещё один сервер</button>' : '');
    return C.dialog(p.title || 'Выбор', b, C.textbtn('Отмена', 'closePicker'), { cls: 'wide' });
  }
  function overlaysHtml() {
    let h = '';
    if (A.ui.modal && MR[A.ui.modal.kind]) h += MR[A.ui.modal.kind]();
    else if (A.ui.modal && !MR[A.ui.modal.kind]) h += C.dialog('Диалог', '<div class="fs14">' + esc(A.ui.modal.kind) + '</div>', C.textbtn('Закрыть', 'closeModal'));
    if (A.ui.picker) h += pickerDialog();
    if (A.ui.listConfirm) { const c = A.ui.listConfirm; h += C.dialog('', '<div class="pre">' + esc(c.message) + '</div>', C.textbtn('Отмена', 'listConfirmCancel') + (c.label === 'Закрыть' ? C.textbtn('Закрыть', 'listConfirmCancel') : C.textbtn(c.label || 'Подтвердить', 'listConfirmRun')), { cls: 'wide' }); }
    if (A.ui.resolve) h += S.resolveDialog();
    if (A.ui.conflictPrompt) h += C.dialog('Конфликт маршрутов', '<div>Перед применением раздельного режима исправьте пересечения активных правил разных серверов.</div>', C.textbtn('Отмена', 'conflictClose') + C.textbtn('К спискам', 'conflictToList'));
    if (A.ui.exitPrompt) h += C.dialog('Применить изменения перед выходом?', '', '<div class="row wrap gap4"><button type="button" class="textbtn" data-act="exitStay">Отмена</button><button type="button" class="textbtn" data-act="exitDiscard">Выйти без сохранения</button></div>' + C.textbtn('Применить', 'requestApply', { exit: '1' }));
    if (A.ui.splitPrompt) h += C.dialog('Включить раздельное туннелирование?', '<div>Добавлено первое правило маршрутизации.</div>', C.textbtn('Отмена', 'splitCancel') + C.textbtn('Включить', 'splitEnable'));
    if (A.ui.catalog) h += S.catalogDialog();
    if (A.ui.ruleDraft) h += S.ruleEditorMarkup();
    if (A.ui.snackbar) h += '<div class="snackbar" role="status" data-testid="snackbar">' + esc(A.ui.snackbar.text) + '</div>';
    return h;
  }

  function harnessHtml() {
    const s = A.state, u = s.update;
    const val = (id, v) => 'id="' + id + '"';
    const opts = (arr, cur) => arr.map(([v, l]) => '<option value="' + esc(v) + '" ' + (String(cur) === String(v) ? 'selected' : '') + '>' + esc(l) + '</option>').join('');
    const pageOptions = [['tunnel', 'Туннель'], ['primaryServer', 'Основной сервер'], ['servers', 'Серверы'], ['serverDetails', 'Настройки сервера'], ['vps', 'Администрирование'], ['transfer', 'Импорт / Экспорт'], ['routes', 'Маршрутизация'], ['settings', 'Настройки'], ['diagnostics', 'Диагностика'], ['about', 'О приложении'], ['updates', 'Обновления'], ['updateSource', 'Источник обновлений']];
    const scenarios = [['work', 'Рабочий набор (3 сервера)'], ['clean', 'Чистая установка'], ['migration', 'Миграция 1.3 · требуется miga2'], ['full', 'Полный режим · строгий'], ['conflict', 'Конфликт маршрутов'], ['tunnel', 'Туннель подтверждён'], ['reboot-no-profile', 'MIGA-47 · Перезагрузка: NO_PROFILE'], ['reboot-invitation-required', 'MIGA-47 · Перезагрузка: INVITATION_REQUIRED'], ['reboot-invalid-routing', 'MIGA-47 · Перезагрузка: INVALID_ROUTING'], ['reboot-permission-revoked', 'MIGA-47 · Перезагрузка: PERMISSION_REVOKED'], ['reboot-other-vpn', 'MIGA-47 · Перезагрузка: OTHER_VPN_ACTIVE'], ['reboot-bg-restricted', 'MIGA-47 · Перезагрузка: BACKGROUND_START_RESTRICTED'], ['reboot-start-failed', 'MIGA-47 · Перезагрузка: START_FAILED'], ['reboot-waiting', 'MIGA-47 · После перезагрузки: WAITING'], ['reboot-running', 'MIGA-47 · После перезагрузки: RUNNING'], ['servers-errors', 'Серверы: лимиты и нет ответа'], ['admin', 'VPS · SSH владельца'], ['admin-miga', 'VPS · администрирование по MIGA'], ['admin-server', 'Управление сервером · приглашения'], ['site', 'Сайт загрузок'], ['site-first', 'Сайт с нуля · первый владелец'], ['site-sync', 'Сайт · неизвестный исход sync'], ['site-legacy-sync', 'Сайт · legacy-синхронизация'], ['vps-multi-ssh', 'VPS · несколько SSH-endpoint'], ['vps-unknown', 'VPS · неизвестный исход службы'], ['vps-legacy', 'VPS · legacy-служба 1.4.2'], ['updates', 'Обновление 1.4.13 доступно'], ['update-download', 'Обновление · загрузка'], ['update-permission', 'Обновление · нужно разрешение'], ['update-cached', 'Обновление · проверенный пакет уже скачан'], ['update-error', 'Обновление · ошибка проверки'], ['update-success', 'Обновление · успех'], ['routing-manual', 'Маршруты · ручные правила сервера'], ['routing-advanced', 'Маршруты · расширенный экран'], ['routing-lists-empty', 'Маршруты · библиотека списков пуста'], ['routing-lists-conflict', 'Маршруты · конфликт списков при LISTS'], ['routing-unavailable', 'Маршруты · повреждённая библиотека (unavailable)'], ['routing-unavailable-one', 'Маршруты · повреждённая библиотека · 1 профиль'], ['routing-unavailable-empty', 'Маршруты · повреждённая библиотека · 0 профилей'], ['routing-ip-domain-conflict', 'Маршруты · IP и доменные пересечения'], ['routing-legacy-flat', 'Маршруты · legacy без routing-документа'], ['rule-editor', 'Редактор списка правил'], ['catalog', 'Каталог списков'], ['transfer', 'Импорт / Экспорт'], ['updates-source', 'Источник обновлений'], ['diagnostics', 'Диагностика · нет ответа'], ['settings', 'Настройки · параметры соединения'], ['about', 'О приложении'], ['tools', 'Только приложения (DIRECT недоступен)']];
    const miga47Scenarios = [['reboot-no-profile', 'NO_PROFILE'], ['reboot-invitation-required', 'INVITATION_REQUIRED'], ['reboot-invalid-routing', 'INVALID_ROUTING'], ['reboot-permission-revoked', 'PERMISSION_REVOKED'], ['reboot-other-vpn', 'OTHER_VPN_ACTIVE'], ['reboot-bg-restricted', 'BG_RESTRICTED'], ['reboot-start-failed', 'START_FAILED'], ['reboot-waiting', 'WAITING (сеть)'], ['reboot-running', 'RUNNING (восст.)']];
    const checks = [['updateCheckFail', 'Обновление: ошибка проверки сети'], ['updateNeedPermission', 'Обновление: нужно разрешение'], ['updateVerifyFail', 'Обновление: подпись не подтверждена'], ['updateSignerFail', 'Обновление: другой ключ подписи'], ['updateInstallFail', 'Обновление: сбой установки'], ['allowLocalSource', 'Показывать локальные файлы стенда'], ['applyErrorSim', 'Применение: ошибка'], ['ruleSaveFail', 'Сохранение списка: ошибка записи'], ['externalOpenFail', 'Внешняя ссылка: ошибка'], ['cameraUnavailable', 'Камера недоступна'], ['administrationUnavailable', 'Хранилище администрирования: ошибка чтения'], ['administrationWriteFail', 'Хранилище администрирования: ошибка записи'], ['invitationUnknownOnce', 'Приглашение: неизвестный исход активации'], ['invitationProofConfirmed', 'Приглашение: подтверждён ранее выданный доступ'], ['invitationRecordUnavailable', 'Приглашение: запись журнала недоступна'], ['invitationSaveFail', 'Приглашение: ошибка сохранения'], ['metadataSaveFail', 'Имя сервера: ошибка записи'], ['siteOwnerFailOnce', 'Сайт: сбой создания владельца (один раз)'], ['siteOwnerTaken', 'Сайт: логин владельца занят'], ['siteSyncUnknownOnce', 'Сайт: sync → неизвестный исход (один раз)'], ['siteRecoverError', 'Сайт: recovery → ошибка по коду'], ['vpsOutcomeUnknownOnce', 'VPS: неизвестный исход действия (один раз)'], ['vpsRecoverError', 'VPS: recovery → ошибка по коду']];
    const serverErrors = [['', 'Нет'], ['revision_conflict', 'revision_conflict'], ['invalid_dns_server', 'invalid_dns_server'], ['dns_apply_failed', 'dns_apply_failed'], ['admin_timeout', 'admin_timeout'], ['control_ports_busy', 'control_ports_busy'], ['client_revoked', 'client_revoked'], ['probe_busy', 'probe_busy'], ['admin_retry_mismatch', 'admin_retry_mismatch'], ['permission_denied', 'permission_denied']];
    const updateErrors = [['', 'Нет'], ['UPD_TLS', 'UPD_TLS'], ['UPD_FETCH', 'UPD_FETCH'], ['UPD_NO_MANIFEST', 'UPD_NO_MANIFEST'], ['UPD_SOURCE_UNREACHABLE', 'UPD_SOURCE_UNREACHABLE'], ['UPD_STORAGE', 'UPD_STORAGE'], ['UPD_REVOKED', 'UPD_REVOKED'], ['UPD_KEY_REVOKED', 'UPD_KEY_REVOKED'], ['UPD_REVOKED_OFFERED', 'UPD_REVOKED_OFFERED'], ['UPD_VERIFICATION_STALE', 'UPD_VERIFICATION_STALE'], ['UPD_SEQUENCE_CONFLICT', 'UPD_SEQUENCE_CONFLICT'], ['UPD_SEQUENCE', 'UPD_SEQUENCE'], ['UPD_APPLICABILITY', 'UPD_APPLICABILITY'], ['UPD_DOWNGRADE', 'UPD_DOWNGRADE'], ['UPD_PLATFORM', 'UPD_PLATFORM'], ['UPD_APK_IDENTITY', 'UPD_APK_IDENTITY'], ['UPD_ENVELOPE', 'UPD_ENVELOPE'], ['UPD_SIG_INVALID', 'UPD_SIG_INVALID'], ['UPD_KEY_UNKNOWN', 'UPD_KEY_UNKNOWN'], ['UPD_MISSING_APK', 'UPD_MISSING_APK'], ['UPD_HASH', 'UPD_HASH'], ['UPD_SIZE', 'UPD_SIZE'], ['UPD_EXPIRED', 'UPD_EXPIRED'], ['UPD_NOT_YET', 'UPD_NOT_YET'], ['UPD_CHANNEL', 'UPD_CHANNEL'], ['UPD_STATE', 'UPD_STATE'], ['UPD_APK_SIGNER', 'UPD_APK_SIGNER'], ['UPD_INSTALL', 'UPD_INSTALL'], ['UPD_INSTALL_BUSY', 'UPD_INSTALL_BUSY']];
    const updateStageErrors = [['', 'Нет'], ['DOWNLOAD:UPD_FETCH', 'DOWNLOAD:UPD_FETCH'], ['DOWNLOAD:UPD_STORAGE', 'DOWNLOAD:UPD_STORAGE'], ['DOWNLOAD:UPD_TLS', 'DOWNLOAD:UPD_TLS'], ['VERIFY:UPD_SIG_INVALID', 'VERIFY:UPD_SIG_INVALID'], ['VERIFY:UPD_SEQUENCE_CONFLICT', 'VERIFY:UPD_SEQUENCE_CONFLICT'], ['VERIFY:UPD_HASH', 'VERIFY:UPD_HASH'], ['VERIFY:UPD_MISSING_APK', 'VERIFY:UPD_MISSING_APK'], ['VERIFY:UPD_EXPIRED', 'VERIFY:UPD_EXPIRED'], ['INSTALL:UPD_INSTALL_INVALID', 'INSTALL:UPD_INSTALL_INVALID'], ['INSTALL:UPD_INSTALL_INCOMPATIBLE', 'INSTALL:UPD_INSTALL_INCOMPATIBLE'], ['INSTALL:UPD_STORAGE', 'INSTALL:UPD_STORAGE'], ['INSTALL:UPD_INSTALL_BUSY', 'INSTALL:UPD_INSTALL_BUSY'], ['INSTALL:UPD_INSTALL_CONFLICT', 'INSTALL:UPD_INSTALL_CONFLICT'], ['INSTALL:UPD_INSTALL', 'INSTALL:UPD_INSTALL'], ['INSTALL:UPD_CANCELLED', 'INSTALL:UPD_CANCELLED']];
    return '<aside id="harness" class="' + (A.cfg.harnessOpen ? 'open' : '') + '" aria-label="Тестовая панель"><div class="h-kicker">Дизайн-срез · только design/android/</div><h1>MIGA Android 1.4.12 (43)</h1><div><span class="h-badge">a798eaf… SHA</span><span class="h-badge">12 Page</span><span class="h-badge">file:// · offline</span></div><p class="h-note"><strong>Внешняя тестовая панель.</strong> Всё внутри рамки — приложение MIGA. Данные вымышленные, системные операции, файлы, камера, буфер, SSH и обновления имитируются в памяти; сеть и устройства не используются.</p>' +
      '<div class="h-field"><span>Сценарий</span><select id="h-scenario" data-testid="harness-scenario">' + opts(scenarios, A.state.meta.scenario) + '</select></div>' +
      '<div class="h-grid"><div class="h-field"><span>Страница</span><select id="h-page">' + opts(pageOptions, A.ui.page) + '</select></div><div class="h-field"><span>Ширина окна</span><select id="h-width">' + opts([['320', '320 dp'], ['360', '360 dp'], ['375','375 dp'], ['412', '412 dp'], ['480', '480 dp']], A.cfg.width) + '</select></div></div>' +
      '<div class="h-grid"><div class="h-field"><span>fontScale</span><select id="h-scale">' + opts([['1', '1.0'], ['1.15', '1.15'], ['1.3', '1.30'], ['1.5', '1.50']], A.cfg.fontScale) + '</select></div><div class="h-field"><span>Тема приложения</span><select id="h-theme">' + opts([['SYSTEM', 'Системная'], ['LIGHT', 'Светлая'], ['DARK', 'Тёмная']], A.state.theme.choice) + '</select></div></div>' +
      '<div class="h-grid"><div class="h-field"><span>Системная тема</span><select id="h-system-dark">' + opts([['0', 'Светлая'], ['1', 'Тёмная']], A.state.theme.systemDark ? '1' : '0') + '</select></div><div class="h-field"><span>Палитра Android</span><select id="h-palette">' + opts([['brand', 'MIGA brand'], ['mint', 'Material You · mint'], ['lavender', 'Material You · lavender']], A.state.theme.palette) + '</select></div></div>' +
      '<div class="h-field" data-testid="harness-miga47"><span>MIGA-47 · Автовосстановление после перезагрузки</span><div class="h-actions">' + miga47Scenarios.map(([id, lbl]) => '<button type="button" class="h-btn' + (A.state.meta.scenario === id ? ' primary' : '') + '" data-harness="scenario" data-value="' + id + '" data-testid="miga47-' + id + '">' + esc(lbl) + '</button>').join('') + '</div></div>' +
      '<div class="h-field"><span>Быстрый вход во вложенный экран</span><div class="h-actions"><button class="h-btn" data-harness="nested" data-value="admin">Управление VPS</button><button class="h-btn" data-harness="nested" data-value="serverAdmin">Сервер: приглашения</button><button class="h-btn" data-harness="nested" data-value="site">Сайт загрузок</button><button class="h-btn" data-harness="nested" data-value="ruleEditor">Редактор списка</button><button class="h-btn" data-harness="nested" data-value="catalog">Каталог</button><button class="h-btn" data-harness="nested" data-value="importText">Ввод приглашения</button></div></div>' +
      '<div class="h-checks"><label><input type="checkbox" id="h-direct" ' + (A.state.flags.directAvailable ? 'checked' : '') + '> DIRECT доступен (IP и домены)</label>' + checks.map(([k, l]) => '<label><input type="checkbox" data-flag="' + k + '" ' + (A.state.flags[k] ? 'checked' : '') + '> ' + esc(l) + '</label>').join('') + '</div>' +
      '<div class="h-grid"><div class="h-field"><span>Сервер: следующая ошибка</span><select id="h-server-error" data-testid="harness-server-error">' + opts(serverErrors, A.state.flags.serverErrorNext) + '</select></div><div class="h-field"><span>Манифест: следующая ошибка (CHECK)</span><select id="h-update-error" data-testid="harness-update-error">' + opts(updateErrors, A.state.flags.updateErrorNext) + '</select></div></div>' +
      '<div class="h-field"><span>Обновление: следующая ошибка этапа</span><select id="h-update-stage-error" data-testid="harness-update-stage-error">' + opts(updateStageErrors, A.state.flags.updateStageErrorNext) + '</select></div>' +
      '<div class="h-actions"><button class="h-btn" data-harness="reset">Сбросить сценарий</button><button class="h-btn" data-harness="resetStorage">Удалить сохранение</button><button class="h-btn" data-harness="clipboard">Буфер: приглашение</button><button class="h-btn" data-harness="back">Назад (Escape)</button></div>' +
      '<div class="h-field"><span>Проверка / состояние</span><div class="h-stats" data-testid="harness-stats">' + esc('page=' + A.ui.page + ' editor=' + A.ui.editor + '\nphase=' + A.state.status.phase + ' dirty=' + A.dirty() + ' applying=' + A.ui.applying + '\nscenario=' + A.state.meta.scenario + ' width=' + A.cfg.width + ' scale=' + A.cfg.fontScale + '\nstorage=' + storageStatus()) + '</div></div>' +
      '<p class="h-note"><strong>Граница сверки.</strong> Копия построена по Compose-коду, ресурсам и векторным ресурсам SHA <code>a798eaf380bdcc0e55e0cd79db9e68289099a0fa</code>. Эталона на реальном телефоне нет; фактическая попиксельная сверка с устройством не выполнялась. Источник — тег <code>1.4.12-qa</code>; ветка не переключалась.</p>' +
      '<p class="h-note">Проверка: <code>node tests/browser-1412.mjs</code>. Снимки — в <code>screenshots/</code>, карта — в <code>docs/CODE_MAP.md</code>. Приложение работает и без панели: при ширине ≤ 820 px панель скрыта, кнопка «QA панель» слева сверху открывает её.</p></aside><button type="button" id="harnessToggle" aria-label="Открыть тестовую панель">QA панель</button>';
  }
  function storageStatus() { try { return localStorage.getItem(A.storeKey) ? 'localStorage: да' : 'localStorage: пусто'; } catch (_) { return 'localStorage: недоступен'; } }
  function systemBar() {
    const d = new Date(); const time = String(d.getHours()).padStart(2, '0') + ':' + String(d.getMinutes()).padStart(2, '0');
    return '<div class="system-bar"><span>' + time + '</span><span class="system-bars-right">' + C.icon('signal', 12) + C.icon('wifi', 13) + C.icon('battery', 15) + '</span></div>';
  }
  function renderHost() {
    const s = A.state, ui = A.ui, dark = A.isDark();
    const invitationEditor = ['ADD', 'ADD_ADMIN', 'SERVER'].includes(ui.editor);
    const admin = ui.page === 'vps' || ui.page === 'servers' || invitationEditor;
    const fontClass = A.cfg.fontScale >= 1.5 ? 'font-scale-150' : A.cfg.fontScale >= 1.3 ? 'font-scale-130' : A.cfg.fontScale >= 1.15 ? 'font-scale-115' : '';
    const content = screenHtml();
    const recovery = ui.editor === 'NONE' && s.invitationRecovery.length
      ? '<div class="px12">' + C.textbtn('Продолжить импорт (' + s.invitationRecovery.length + ')', 'showInvitationRecovery', {}, { disabled: ui.applying }) + '</div>' : '';
    let app = '<div class="phone-app">' + (ui.closed ? '' : '<div class="app-main">' + recovery + '<div class="app-body">' + content + '</div>' + bottomBar() + '</div>') + (ui.closed ? content : '') + overlaysHtml() + '</div>';
    return '<div id="host-root">' + harnessHtml() + '<main id="stage"><div id="phone-frame" data-width="' + A.cfg.width + '" data-dark="' + dark + '" data-admin="' + admin + '" data-palette="' + esc(s.theme.palette) + '" data-rule-theme="' + (dark ? 'dark' : 'light') + '" class="' + fontClass + '" style="--phone-w:' + A.cfg.width + 'px" data-testid="app-frame" aria-label="MIGA Android ' + model.VERSION + ' (' + model.VERSION_CODE + ')">' + systemBar() + app + '<div class="gesture"><i></i></div></div></main></div>';
  }
  M.render = function (opts) {
    if (!rootEl) rootEl = document.getElementById('root');
    if (!rootEl) return;
    const ae = document.activeElement; const focus = (opts && opts.focus) || (ae && ae.getAttribute && ae.getAttribute('data-focus')); let selStart = null, selEnd = null;
    if (ae && typeof ae.selectionStart === 'number' && ae.tagName !== 'BUTTON') { selStart = ae.selectionStart; selEnd = ae.selectionEnd; }
    const mirror = rootEl.querySelector('mirror-picker[defer-check]');
    if (mirror && A.ui.invite && mirror.draft === A.ui.invite) {
      A.ui.invite.local = { choice: mirror.choice, enabled: mirror.enabled, failed: mirror.failed };
    }
    const previous = rootEl.querySelector('[data-scroll37]');
    const scroll = previous?.scrollTop;
    rootEl.innerHTML = renderHost();
    const current = rootEl.querySelector('[data-scroll37]');
    if (current && previous && current.dataset.scroll37 === previous.dataset.scroll37) current.scrollTop = scroll;
    const issuePicker = rootEl.querySelector('mirror-picker[mode=issue]');
    if (issuePicker) global.miga37.bindIssuePicker(issuePicker);
    const next = rootEl.querySelector('mirror-picker[defer-check]');
    if (next) {
      next.draft = A.ui.invite;
      if (next.draft.local) { Object.assign(next, next.draft.local); next.update(); }
    }
    // Drafts (including not-yet-applied settings) live in one in-memory model. Persist the
    // same model after each render so reload keeps the draft; Apply is still an explicit step.
    A.persist();
    if (focus) { const el = rootEl.querySelector('[data-focus="' + (window.CSS && CSS.escape ? CSS.escape(focus) : focus) + '"]'); if (el) { try { el.focus({ preventScroll: true }); if (selStart != null && typeof el.setSelectionRange === 'function') el.setSelectionRange(selStart, selEnd); } catch (_) { /* ignore */ } } }
    if (!focus && opts && opts.focusSelector) { const el = rootEl.querySelector(opts.focusSelector); if (el) try { el.focus(); } catch (_) {} }
  };
  // ------------------------------ EVENTS ---------------------------------
  function normaliseData(el) {
    const ds = Object.assign({}, el ? el.dataset : {});
    const aliases = { cardid: 'cardId', fromcard: 'fromCard', listid: 'listId', beforeid: 'beforeId' };
    Object.keys(ds).forEach((k) => { if (aliases[k]) ds[aliases[k]] = ds[k]; });
    return ds;
  }
  function dispatchAction(act, ds, el, ev) {
    if (['navPage','openProfileRoutes','shareProfile','editInvitation','openAdminProfile','openDeleteProfileFromDetails'].includes(act)
        && A.confirmNameBeforeLeaving(act,ds)) return;
    const fn = ACT[act]; if (!fn) { if (global.console && console.warn) console.warn('MIGA: no action', act); return; }
    if (A.state.routingFault && M.routeMessages && /^(switchRoutingMode|switchRulesMode|switchMode|openCatalog$|updateListFromCatalog|deleteList|openRoutingPicker|routingAddAnother|toggleRoutingRow|listConfirmRun|advanced|openAdvancedProfilePicker|openEditRule|deleteAdvancedRule|editIpSave|editDomainSave|resolve|setAssignedOnly)/.test(act)) { A.toast(M.routeMessages.unavailable); M.render(); return; }
    if (A.state.routingFault && M.routeMessages && /^(setProtocol|toggleSplit|splitEnable|requestApply|applyChanges|toggleServerEnabled|toggleProfileEnabled|renameProfileSave|saveServerDetailsName|choosePrimary)$/.test(act)) { A.toast(M.routeMessages.unavailable); M.render(); return; }
    const routingAction = /^(choosePrimary|simple.*(?:Submit|Confirm|Save|Apply)|pickOption|advancedUnassign|edit(?:Ip|Domain)Save|deleteAdvancedRule|ruleTransferConfirm|listConfirmRun|toggleRoutingRow|resolveConfirm)/.test(act);
    const before = routingAction ? model.clone(A.state.settings) : null;
    let r; try { r = fn(ds || {}, el, ev); } catch (err) { if (global.console) console.error('MIGA action failed:', act, err); A.toast('Внутренняя ошибка имитации: ' + (err && err.message || err)); M.render(); return; }
    if (before && !model.same(before, A.state.settings)) {
      try { A.reconcileActivation(); }
      catch (err) { A.state.settings = before; A.toast(err.message); }
    }
    if (r !== false) M.render();
  }
  document.addEventListener('click', (e) => {
    const toggle = e.target.closest('#harnessToggle'); if (toggle) { A.cfg.harnessOpen = !A.cfg.harnessOpen; rootEl.querySelector('#harness').classList.toggle('open', A.cfg.harnessOpen); return; }
    const hbtn = e.target.closest('[data-harness]'); if (hbtn) { const kind = hbtn.dataset.harness; if (kind === 'reset') { api.setScenario(A.state.meta.scenario); return; } if (kind === 'resetStorage') { api.setScenario('work'); try { localStorage.removeItem(A.storeKey); } catch (_) {} A.persist(); return; } if (kind === 'clipboard') { A.clipboard = 'miga2:demo-sweden-2026'; A.toast('Буфер обмена: приглашение Miga-демо'); return; } if (kind === 'back') { doBack(); return; } if (kind === 'nested') { api.openNested(hbtn.dataset.value); return; } if (kind === 'scenario') { api.setScenario(hbtn.dataset.value); return; } }
    const target = e.target.closest('[data-act]'); if (!target || target.disabled) return;
    if (target.closest('.menu-layer') === null && target.closest('.menu-pop') === null && A.ui.menu) A.ui.menu = null;
    dispatchAction(target.dataset.act, normaliseData(target), target, e);
  });
  function handleBoundInput(el, e, isChange) {
    const path = el.dataset.bind; if (!path) return;
    let val;
    if (el.type === 'checkbox') val = el.checked; else val = el.value;
    A.setPath(path, val);
    if (!isChange && el.dataset.action && ACT[el.dataset.action]) { const r = ACT[el.dataset.action](el.dataset, el, e); if (r === false) return; }
    if (isChange && el.dataset.change && ACT[el.dataset.change]) ACT[el.dataset.change](el.dataset, el, e);
    if (el.dataset.live || (isChange && !el.closest('[data-scroll37]'))) M.render();
  }
  document.addEventListener('input', (e) => { const t = e.target.closest('[data-bind]'); if (t) handleBoundInput(t, e, false); });
  document.addEventListener('change', (e) => {
    const r = e.target.closest('#h-scenario, #h-page, #h-width, #h-scale, #h-theme, #h-system-dark, #h-palette, #h-direct, #h-server-error, #h-update-error, #h-update-stage-error'); if (r) { handleHarnessChange(r); return; }
    const cb = e.target.closest('[data-flag]'); if (cb) { api.setFlag(cb.dataset.flag, cb.checked); return; }
    const t = e.target.closest('[data-bind]');
    if (t) {
      // Text inputs already update the model on `input` (and live ones re-render there).
      // Handling a blur-triggered `change` by re-rendering the whole root would pull the
      // focused input out from under the browser. Only selects/checkboxes/explicit
      // change actions need the change path.
      if (t.tagName === 'SELECT' || t.type === 'checkbox' || t.dataset.change) handleBoundInput(t, e, true);
    }
  });
  function handleHarnessChange(el) {
    switch (el.id) {
      case 'h-scenario': api.setScenario(el.value); break;
      case 'h-page': api.goPage(el.value); break;
      case 'h-width': api.setWidth(Number(el.value)); break;
      case 'h-scale': api.setFontScale(Number(el.value)); break;
      case 'h-theme': api.setTheme(el.value); break;
      case 'h-system-dark': api.setSystemDark(el.value === '1'); break;
      case 'h-palette': api.setPalette(el.value); break;
      case 'h-direct': api.setDirect(el.checked); break;
      case 'h-server-error': A.state.flags.serverErrorNext = el.value; break;
      case 'h-update-error': A.state.flags.updateErrorNext = el.value; break;
      case 'h-update-stage-error': A.state.flags.updateStageErrorNext = el.value; break;
    }
  }
  document.addEventListener('keydown', (e) => { if (e.key === 'Escape') { e.preventDefault(); doBack(); } else if (e.key === 'Enter' && e.target.tagName === 'INPUT' && !e.target.closest('.rule-window')) { /* forms are explicit in Compose; do not auto-submit */ } });

  // ------------------------------- BACK ----------------------------------
  function doBack() {
    const ui = A.ui, s = A.state;
    if (ui.modal?.kind === 'personalInvitation' && ui.modal.working) return;
    if (ui.modal) { const k = ui.modal.kind; if (k === 'ownerFirst') { if (ui.modal.busy) ACT.ownerFirstStop(); else ACT.ownerFirstCancel(); M.render(); return; } if (k === 'siteOwnerSuccess') { ACT.siteOwnerWarnClose(); M.render(); return; } if (['vpnPermission', 'updateConfirm', 'updateInstallPerm', 'installPermissionAlert', 'systemInstallPermission', 'siteOwnerReset', 'siteLeaveConfirm', 'siteProgress'].includes(k)) { if (k === 'vpnPermission') ACT.vpnPermissionDeny(); else A.closeModal(); } else if (k === 'importOptions') A.closeModal(); else if (k === 'pick' || k === 'confirmAccess') A.closeModal(); else A.closeModal(); M.render(); return; }
    if (ui.picker) { ui.picker = null; M.render(); return; }
    if (ui.resolve) { ui.resolve = null; M.render(); return; }
    if (ui.listConfirm) { ui.listConfirm = null; M.render(); return; }
    if (ui.catalog) { ACT.catalogBack(); M.render(); return; }
    if (ui.ruleDraft) { const d = ui.ruleDraft; if (d.picking) { d.picking = false; M.render(); return; } if (d.raw != null) { d.raw = null; M.render(); return; } if (d.clear || d.discard || d.writeFailed) { ACT.rulePopupClose(); M.render(); return; } ACT.ruleCancel(); M.render(); return; }
    if (ui.closed) { ui.closed = false; M.render(); return; }
    if (['ADD', 'ADD_ADMIN', 'SERVER'].includes(ui.editor)) { ACT.leaveInvitationEditor(); M.render(); return; }
    if (ui.editor === 'IP' || ui.editor === 'DOMAIN') { ACT.editClose(); M.render(); return; }
    if (ui.conflictPrompt) { ui.conflictPrompt = false; M.render(); return; }
    if (ui.exitPrompt) { ui.exitPrompt = false; M.render(); return; }
    if (ui.splitPrompt) { ui.splitPrompt = false; M.render(); return; }
    if (ui.adminScreen && A.ui.admin[A.ui.sshVpsId]?.invitationEditor) { ACT.adminInviteBack(); M.render(); return; }
    if (ui.adminScreen) { ACT.closeServerAdmin(); M.render(); return; }
    if (ui.siteOpen) { ACT.siteBack(); M.render(); return; }
    if (ui.serviceDetails) { ui.serviceDetails = false; M.render(); return; }
    if (ui.manualOpen && ui.page === 'routes') { ui.manualOpen = false; ui.advanced = false; M.render(); return; }
    if (ui.serverMenu) { ui.serverMenu = null; M.render(); return; }
    if (ui.profileMore) { ui.profileMore = false; M.render(); return; }
    if (ui.page === 'serverDetails' && A.confirmNameBeforeLeaving('back')) return;
    if (ui.page === 'serverDetails') { ui.page = 'servers'; ui.serverDetailsId = null; M.render(); return; }
    if (ui.page === 'primaryServer') { ui.page = 'tunnel'; M.render(); return; }
    if (ui.page === 'vps') { if (ui.sshVpsId) { ui.sshVpsId = null; ui.adminScreen = false; ui.siteOpen = false; } else ui.page = 'servers'; M.render(); return; }
    if (['settings', 'diagnostics', 'about', 'updates'].includes(ui.page)) { ui.page = ui.page === 'settings' ? ui.settingsReturnPage || 'servers' : 'settings'; M.render(); return; }
    if (ui.page === 'updateSource') { ui.sourceDraft = null; ui.page = 'updates'; M.render(); return; }
    const rootPages = ['tunnel', 'servers', 'routes', 'transfer'];
    if (rootPages.includes(ui.page)) { if (A.dirty() && !ui.applying) { ui.exitPrompt = true; M.render(); return; } if (ui.page !== 'tunnel') { ui.page = 'tunnel'; M.render(); return; } }
    M.render();
  }

  // ----------------------------- NAVIGATION ------------------------------
  ACT.navPage = (d) => { A.ui.modal = null; A.ui.picker = null; A.ui.serverMenu = null; A.ui.vpsMenu = null; A.ui.profileMore = false; A.ui.manualOpen = false; A.ui.advanced = false; if (d.page === 'routes') { A.ui.routeProfileChosen = false; A.ui.routeProfile = null; A.ui.manualOpen = false; A.ui.advanced = false; A.enterRoutes(); } else { A.ui.page = d.page; if (d.page === 'transfer') A.ensureTransferSelection && A.ensureTransferSelection(); } };
  ACT.goPage = (d) => { api.goPage(d.page); };
  ACT.back = () => { doBack(); };
  ACT.closeModal = () => { A.ui.modal = null; };
  ACT.closePicker = () => { A.ui.picker = null; };
  ACT.noop = () => {};
  ACT.openUpdateSourceChange = ACT.openUpdateSourceChange || (() => { A.ui.page = 'updateSource'; A.ui.sourceDraft = null; });

  // --------------------------- API / QA HOOKS -----------------------------
  function applyScenarioUi(uiOverrides) {
    const keep = { adminScreen: !!(uiOverrides && uiOverrides.adminScreen), siteOpen: !!(uiOverrides && uiOverrides.siteOpen), serviceDetails: !!(uiOverrides && uiOverrides.serviceDetails) };
    A.ui = A.freshUi(uiOverrides || {});
    if (A.ui.page === 'routes') { A.startCatalogLoad(); }
    if (A.ui.page === 'vps') { if (typeof A.enterVpsList === 'function') A.enterVpsList(); A.ui.adminScreen = keep.adminScreen; A.ui.siteOpen = keep.siteOpen; A.ui.serviceDetails = keep.serviceDetails; }
    if (A.ui.page === 'transfer') { A.ui.transfer.selection = null; }
    if (uiOverrides && uiOverrides.openRuleEditor) { const id = uiOverrides.openRuleEditor; delete A.ui.openRuleEditor; if (A.openRuleEditor) A.openRuleEditor(id); }
    if (uiOverrides && uiOverrides.openCatalog) { delete A.ui.openCatalog; if (A.openCatalog) A.openCatalog(null); }
    if (A.ui.page === 'updateSource') A.ui.sourceDraft = null;
  }
  const api = {
    version: model.VERSION, versionCode: model.VERSION_CODE, sourceSha: model.SHA,
    getState: () => model.clone(A.state), getUi: () => model.clone(A.ui), getConfig: () => model.clone(A.cfg),
    snapshot() { return { state: model.clone(A.state), ui: model.clone(A.ui), cfg: model.clone(A.cfg) }; },
    setScenario(id) { const sc = (model.scenario(id) || model.scenario('work')); A.epoch++; A.timers.forEach((t) => clearTimeout(t)); A.timers.clear(); if (A.snackTimer) clearTimeout(A.snackTimer); A.state = sc.state; A.initAccessState(); A.ui = A.freshUi(sc.ui); A.ui.snackbar = null; A.ready = true; A.persist(); if (A.ui.page === 'routes') A.startCatalogLoad(); if (A.ui.page === 'vps' && A.enterVpsList) { const k = { adminScreen: !!A.ui.adminScreen, siteOpen: !!A.ui.siteOpen, serviceDetails: !!A.ui.serviceDetails }; A.enterVpsList(); A.ui.adminScreen = k.adminScreen; A.ui.siteOpen = k.siteOpen; A.ui.serviceDetails = k.serviceDetails; } if (A.ui.openRuleEditor) { const v = A.ui.openRuleEditor; delete A.ui.openRuleEditor; if (A.openRuleEditor) A.openRuleEditor(v); } if (A.ui.openCatalog) { delete A.ui.openCatalog; if (A.openCatalog) A.openCatalog(null); } A.cfg.harnessOpen = A.cfg.harnessOpen || false; M.render(); return true; },
    resetAll() { try { localStorage.removeItem(A.storeKey); } catch (_) {} return api.setScenario('work'); },
    goPage(page) { const map = { tunnel: 'tunnel', primaryServer: 'primaryServer', servers: 'servers', vps: 'vps', transfer: 'transfer', routes: 'routes', settings: 'settings', diagnostics: 'diagnostics', about: 'about', updates: 'updates', updateSource: 'updateSource' }; if (!map[page]) return false; A.ui.modal = null; A.ui.picker = null; A.ui.serverMenu = null; A.ui.manualOpen = false; A.ui.advanced = false; A.ui.adminScreen = false; A.ui.siteOpen = false; A.ui.serviceDetails = false; A.ui.sshVpsId = null; if (page === 'routes') { A.ui.routeProfileChosen = false; A.ui.routeProfile = null; A.enterRoutes(); } else if (page === 'vps') { A.ui.page = 'vps'; if (A.enterVpsList) A.enterVpsList(); } else { A.ui.page = page; if (page === 'settings') { A.ui.ruleSourceDraft = null; A.ui.ruleSourceMsg = ''; A.ui.dash.themeMenu = false; } if (page === 'updates') { /* no-op */ } if (page === 'transfer') { A.ui.transfer = { tab: 0, selection: null, busy: false, message: '' }; } } M.render(); return true; },
    openNested(which) {
      if (which === 'admin') { A.ui.page = 'vps'; if (A.enterVpsList) A.enterVpsList(); A.ui.sshVpsId = 'card-fin'; A.ui.adminScreen = false; A.ui.siteOpen = false; A.ui.serviceDetails = false; }
      else if (which === 'serverAdmin') { A.ui.page = 'vps'; A.ui.sshVpsId = 'card-fin'; A.ui.adminScreen = true; A.ui.siteOpen = false; A.ui.serviceDetails = false; A.ui.admin['card-fin'] = null; delete A.ui.admin['card-fin']; }
      else if (which === 'site') { A.ui.page = 'vps'; A.ui.sshVpsId = 'card-fin'; A.ui.adminScreen = false; A.ui.siteOpen = true; A.ui.serviceDetails = false; if (A.ensureSite) A.ensureSite('card-fin').page = 'summary'; A.ui.site['card-fin'] = null; delete A.ui.site['card-fin']; }
      else if (which === 'ruleEditor') { A.ui.page = 'routes'; A.ui.manualOpen = false; A.startCatalogLoad(); if (A.openRuleEditor) A.openRuleEditor(model.L.work); }
      else if (which === 'catalog') { A.ui.page = 'routes'; A.ui.manualOpen = false; A.startCatalogLoad(); if (A.openCatalog) A.openCatalog(null); }
      else if (which === 'importText') { A.ui.page = 'transfer'; A.ui.editor = 'NONE'; A.openModal({ kind: 'importText', text: A.clipboard || '', error: '' }); }
      else return false; M.render(); return true;
    },
    setWidth(width) { const n = Number(width); A.cfg.width = [320, 360, 375, 412, 480].includes(n) ? n : 412; M.render(); return A.cfg.width; },
    setFontScale(scale) { const n = Number(scale); A.cfg.fontScale = [1, 1.15, 1.3, 1.15, 1.5, 1.3].includes(n) ? n : (n === 1.5 ? 1.5 : 1); M.render(); return A.cfg.fontScale; },
    setTheme(choice) { A.state.theme.choice = ['SYSTEM', 'LIGHT', 'DARK'].includes(String(choice).toUpperCase()) ? String(choice).toUpperCase() : 'SYSTEM'; A.state.theme.committedChoice = A.state.theme.choice; A.persist(); M.render(); return A.state.theme.choice; },
    setSystemDark(v) { A.state.theme.systemDark = !!v; A.persist(); M.render(); return A.state.theme.systemDark; },
    setPalette(p) { A.state.theme.palette = ['brand', 'mint', 'lavender'].includes(p) ? p : 'brand'; A.persist(); M.render(); return A.state.theme.palette; },
    setDirect(v) { A.state.flags.directAvailable = !!v; if (!v) A.ui.routeTab = 'APPS'; A.persist(); M.render(); return A.state.flags.directAvailable; },
    setFlag(k, v) { if (!(k in A.state.flags)) return false; A.state.flags[k] = typeof v === 'string' ? v : !!v; M.render(); return true; },
    back: () => { doBack(); return true; },
    setClipboard(text) { A.clipboard = String(text == null ? '' : text); return true; },
    press(act, data) { dispatchAction(act, data || {}, null, null); return true; },
    exportText() { const s = A.state; return JSON.stringify({ sourceSha: model.SHA, version: model.VERSION, versionCode: model.VERSION_CODE, scenario: s.meta.scenario, page: A.ui.page }); }
  };
  M.api = api;
  global.MigaDesign = Object.assign(global.MigaDesign || {}, { api, version: model.VERSION, sourceSha: model.SHA, actions: ACT, screens: S, components: C, model });
  M.MigaDesign = global.MigaDesign;

  // ------------------------------ BOOT -----------------------------------
  function boot() {
    rootEl = document.getElementById('root');
    let booted = null;
    try {
      const q = new URLSearchParams(location.search); let scenarioParam = q.get('scenario') || q.get('screen');
      if (!scenarioParam && location.hash.includes('?')) scenarioParam = new URLSearchParams(location.hash.split('?')[1]).get('scenario');
      if (scenarioParam && model.scenario(scenarioParam)) booted = model.scenario(scenarioParam);
      if (!booted) { try { const raw = localStorage.getItem(A.storeKey); if (raw) { const saved = JSON.parse(raw); if (saved && saved.meta && [model.SHA, model.PREVIOUS_SHA].includes(saved.meta.sha) && saved.settings && saved.cards && saved.update) { saved.meta.sha = model.SHA; saved.lifecycle = saved.lifecycle || {}; saved.flags = Object.assign({}, model.makeBase().flags, saved.flags || {}); booted = { state: saved, ui: {} }; } } } catch (_) { /* ignore corrupt storage */ } }
    } catch (_) { /* ignore URL/storage */ }
    if (!booted) booted = model.scenario('work');
    A.state = booted.state; A.initAccessState(); A.ready = true;
    if (booted.ui && Object.keys(booted.ui).length) applyScenarioUi(booted.ui); else { A.ui = A.freshUi(); if (A.ui.page === 'routes') A.startCatalogLoad(); }
    if (A.state.meta.scenario === 'work' || !A.state.cards) { /* valid saved state */ }
    const q = new URLSearchParams(location.search), w = Number(q.get('width')); if ([320, 360, 375, 412, 480].includes(w)) A.cfg.width = w;
    const fs = Number(q.get('fontScale')); if ([1, 1.15, 1.3, 1.5].includes(fs)) A.cfg.fontScale = fs;
    if (q.get('scenario')) { A.cfg.width = A.cfg.width || 412; }
    M.render();
    window.addEventListener('beforeunload', () => { try { A.persist(); } catch (_) {} });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot); else boot();
})(window);
