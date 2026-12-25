(function (root) {
  'use strict';
  const M = root.MigaDesign;
  const N = M.win1412model;
  const V = M.win1412view;
  const H = M.win1412harness;
  const T = M.win1412tunnel;
  const S = M.win1412servers;
  const R = M.win1412routing;
  const P = M.win1412settings;
  const X = M.win1412exchange;
  const LOG_DEFAULT = 'Эталон 1.4.12: откройте «Туннель» или пройдите «Серверы → Администрирование → Управление сервером».';
  const stateHolder = { state: null, scenarioId: 'ref-invitations', platform: 'windows' };
  const timers = {};
  const scrollPos = { list: 0, tunnel: 0 };
  let logLines = [];
  let els = {};
  let stageReference = false;
  let scrollDrag = null;

  function state() { return stateHolder.state; }
  function log(text) { logLines.unshift(text); if (logLines.length > 24) logLines.length = 24; }
  function clearTimers() { Object.keys(timers).forEach((key) => { clearTimeout(timers[key]); delete timers[key]; }); }
  function schedule(key, ms, fn) {
    if (timers[key]) clearTimeout(timers[key]);
    timers[key] = setTimeout(function () { delete timers[key]; fn(); }, ms);
  }
  function focusInfo() {
    const active = document.activeElement;
    return active && active.getAttribute ? active.getAttribute('data-testid') : null;
  }
  function restoreFocus(testId) {
    if (!testId) return;
    const target = els.appMount.querySelector(`[data-testid="${testId.replace(/"/g, '\\"')}"]`);
    if (target && typeof target.focus === 'function' && !target.disabled) target.focus({ preventScroll: true });
  }
  function esc(value) {
    return String(value == null ? '' : value).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function syncInvitationScrollThumb() {
    if (stateHolder.platform !== 'windows') return;
    const list = els.appMount.querySelector('.w1412-inv-list');
    const thumb = els.appMount.querySelector('.w1412-inv-scroll-thumb');
    if (!list || !thumb) return;
    const viewport = list.clientHeight;
    const content = list.scrollHeight;
    if (viewport <= 0 || content <= 0) return;
    const track = Math.max(0, viewport - 32); // WPF-подобные поля 16 px сверху и снизу.
    const height = Math.max(24, Math.min(track, Math.round(viewport * viewport / content) - 2));
    const maxScroll = Math.max(0, content - viewport);
    const travel = Math.max(0, track - height);
    const top = 16 + (maxScroll > 0 ? (list.scrollTop / maxScroll) * travel : 0);
    thumb.style.height = `${height}px`;
    thumb.style.top = `${top.toFixed(2)}px`;
  }

  function startInvitationScrollDrag(event) {
    const thumb = event.target && event.target.closest ? event.target.closest('.w1412-inv-scroll-thumb') : null;
    if (!thumb || event.button !== 0 || scrollDrag) return;
    const list = els.appMount.querySelector('.w1412-inv-list');
    if (!list) return;
    const viewport = list.clientHeight;
    const maxScroll = Math.max(0, list.scrollHeight - viewport);
    const travel = Math.max(0, viewport - 32 - (parseFloat(thumb.style.height) || thumb.getBoundingClientRect().height));
    if (maxScroll <= 0 || travel <= 0) return;
    event.preventDefault();
    event.stopPropagation();
    scrollDrag = { list, thumb, startY: event.clientY, startScroll: list.scrollTop, travel, maxScroll };
    thumb.classList.add('is-dragging');
    const app = els.appMount.querySelector('.w1412-app');
    if (app) app.classList.add('is-dragging-scroll');
    window.addEventListener('mousemove', onInvitationScrollDrag);
    window.addEventListener('mouseup', endInvitationScrollDrag);
  }
  function onInvitationScrollDrag(event) {
    if (!scrollDrag) return;
    const dy = event.clientY - scrollDrag.startY;
    const next = Math.max(0, Math.min(scrollDrag.maxScroll, scrollDrag.startScroll + dy * scrollDrag.maxScroll / scrollDrag.travel));
    scrollDrag.list.scrollTop = next;
    scrollPos.list = scrollDrag.list.scrollTop;
    syncInvitationScrollThumb();
    event.preventDefault();
  }
  function endInvitationScrollDrag() {
    if (!scrollDrag) return;
    scrollDrag.thumb.classList.remove('is-dragging');
    const app = els.appMount.querySelector('.w1412-app');
    if (app) app.classList.remove('is-dragging-scroll');
    scrollDrag = null;
    window.removeEventListener('mousemove', onInvitationScrollDrag);
    window.removeEventListener('mouseup', endInvitationScrollDrag);
  }

  function positionServerMenu() {
    const app = els.appMount.querySelector('[data-testid="app-frame"]');
    const layer = app && app.querySelector('.w1412-sv-menu-layer');
    const menu = layer && layer.querySelector('.w1412-sv-rowmenu');
    if (!app || !menu) return;
    const s = state(); const rm = s.serversAdmin && s.serversAdmin.rowMenu;
    if (!rm) return;
    const trigger = app.querySelector(rm.kind === 'admin'
      ? '[data-testid="admin-row-menu-' + rm.id + '"]'
      : '[data-testid="vpn-row-menu-' + rm.id + '"]');
    if (!trigger) return;
    const ar = app.getBoundingClientRect(); const tr = trigger.getBoundingClientRect();
    // Align the popup border with the left edge of the trigger, below the whole button.
    let left = tr.left - ar.left - 1;
    let top = tr.bottom - ar.top;
    const mw = menu.offsetWidth || 325; const mh = menu.offsetHeight || 180;
    // The popup is a separate layer of the app, not clipped by the window. Only clamp against the browser viewport.
    if (ar.left + left + mw > window.innerWidth - 8) left = Math.max(4, window.innerWidth - mw - ar.left - 8);
    if (ar.top + top + mh > window.innerHeight - 8) top = Math.max(4, tr.top - ar.top - mh - 4);
    menu.style.left = Math.round(left) + 'px'; menu.style.top = Math.round(top) + 'px';
  }

  function render() {
    const s = state();
    const focus = focusInfo();
    if (stateHolder.platform === 'windows') {
      const oldAdminTab = els.appMount.querySelector('.w1412-admin-tab.is-active');
      const oldAdminSection = oldAdminTab ? oldAdminTab.dataset.tab : null;
      const oldSectionScroll = Array.from(els.appMount.querySelectorAll('.w1412-sv-section')).map(function (el) { return el.scrollTop; });
      els.appMount.innerHTML = V.render(s);
      if (M.win1412adminoperations && M.win1412adminoperations.afterRender) M.win1412adminoperations.afterRender(s, els.appMount);
      const newAdminTab = els.appMount.querySelector('.w1412-admin-tab.is-active');
      if (oldAdminSection && newAdminTab && newAdminTab.dataset.tab === oldAdminSection) {
        Array.from(els.appMount.querySelectorAll('.w1412-sv-section')).forEach(function (el, index) { el.scrollTop = oldSectionScroll[index] || 0; });
      }
      els.appMount.querySelectorAll('[data-indeterminate="true"]').forEach(function (el) { el.indeterminate = true; });
      positionServerMenu();
      const rtEditor = els.appMount.querySelector('.w1412-rt-editor-window');
      const rtApp = els.appMount.querySelector('[data-testid="app-frame"]');
      if (rtEditor && rtApp) {
        const width = Math.round(rtApp.getBoundingClientRect().width);
        if (width < 940) {
          rtEditor.style.left = '8px';
          rtEditor.style.width = Math.max(300, width - 16) + 'px';
          rtEditor.style.height = Math.max(430, Math.min(772, window.innerHeight - 50)) + 'px';
        }
      }
      els.appMount.hidden = false;
      els.android.hidden = true;
      els.harness.innerHTML = H.renderControls(s, logLines);
      els.harness.hidden = false;
    } else {
      els.appMount.innerHTML = '';
      els.appMount.hidden = true;
      els.android.hidden = false;
      els.harness.hidden = true;
    }
    els.stage.dataset.platform = stateHolder.platform;
    els.stage.dataset.theme = N.resolveTheme(s);
    els.stage.dataset.section = stateHolder.platform === 'windows' ? s.section : 'android-embedded';
    if (els.scenarioSelect) els.scenarioSelect.value = stateHolder.scenarioId;
    if (els.platformWindows) {
      els.platformWindows.classList.toggle('is-active', stateHolder.platform === 'windows');
      els.platformWindows.setAttribute('aria-selected', String(stateHolder.platform === 'windows'));
      els.platformAndroid.classList.toggle('is-active', stateHolder.platform === 'android');
      els.platformAndroid.setAttribute('aria-selected', String(stateHolder.platform === 'android'));
    }
    if (stateHolder.platform === 'windows') {
      const list = els.appMount.querySelector('.w1412-inv-list');
      if (list) list.scrollTop = scrollPos.list;
      const tunnelScroll = els.appMount.querySelector('[data-scroll-key="tunnel"]');
      if (tunnelScroll) tunnelScroll.scrollTop = scrollPos.tunnel;
      syncInvitationScrollThumb();
      restoreFocus(focus);
      if (s.section === 'preferences' && s.preferences && s.preferences.focusField) {
        const page = els.appMount.querySelector('[data-testid="preferences-screen"]');
        const target = s.preferences.focusField === 'service'
          ? els.appMount.querySelector('[data-testid="pref-service-toggle"]')
          : els.appMount.querySelector('[data-testid="pref-protocol"]');
        if (target) {
          if (s.preferences.focusField === 'service') { if (page) page.scrollTop = 0; target.focus(); }
          else { target.focus({ preventScroll: true }); target.scrollIntoView({ block: 'center' }); }
        }
        s.preferences.focusField = null;
      }
      const u = s.preferences && s.preferences.updates;
      const updateScroll = els.appMount.querySelector('[data-testid="pref-update-scroll"]');
      if (updateScroll && u && u.dialog && u.dialog.mode === 'offer' && (u.scrollOfferIntoView || u.blockInfo)) {
        const card = updateScroll.querySelector('[data-testid="pref-update-available-card"]');
        const target = updateScroll.querySelector('[data-testid="pref-update-install"]') || card;
        if (card) {
          const wanted = card.offsetTop - 8;
          updateScroll.scrollTop = Math.max(0, Math.min(updateScroll.scrollHeight - updateScroll.clientHeight, wanted));
          if (target && target.getBoundingClientRect().bottom > updateScroll.getBoundingClientRect().bottom) {
            updateScroll.scrollTop = Math.max(0, updateScroll.scrollHeight - updateScroll.clientHeight);
          }
        }
        u.scrollOfferIntoView = false;
      }
    }
    const live = document.getElementById('eventLog'); // reference only; harness log is inside the replaced block.
    if (live && stateHolder.platform !== 'windows') live.textContent = logLines[0] || LOG_DEFAULT;
  }

  function loadScenario(id, quiet) {
    const scenario = N.SCENARIOS.find((s) => s.id === id) || N.SCENARIOS[0];
    if (scrollDrag) endInvitationScrollDrag();
    clearTimers();
    stateHolder.scenarioId = scenario.id;
    stateHolder.state = N.createState(scenario.id);
    stateHolder.platform = 'windows';
    scrollPos.list = 0; scrollPos.tunnel = 0;
    if (!quiet) logLines = [];
    log(`Сценарий: ${scenario.label}`);
    render();
  }
  function setPlatform(platform) {
    if (platform !== 'windows' && platform !== 'android') return false;
    stateHolder.platform = platform;
    log(platform === 'windows' ? 'Стенд: Windows 1.4.12.' : 'Стенд: Android 1.4.12 (43) — локальный iframe android/index.html.');
    render();
    return true;
  }
  function setReferenceStage(enabled) {
    stageReference = !!enabled;
    document.body.classList.toggle('is-reference-stage', stageReference);
    document.getElementById('referenceStageButton').setAttribute('aria-pressed', String(stageReference));
    document.getElementById('referenceStageButton').textContent = stageReference ? 'Выйти из кадра 1920×1080 (Esc)' : 'Кадр 1920×1080 для сравнения';
    if (stageReference) window.scrollTo(0, 0);
    return stageReference;
  }

  /* ── Windows Tunnel 1.4.12: асинхронные переходы симулятора ── */
  function queueAlert(alerts) {
    if (!alerts || !alerts.length) return;
    const a = alerts[0];
    state().ui.alert = { kind: a.kind, title: a.title || 'MIGA', message: a.message };
  }
  function finishSessionPoll() {
    const t = state().tunnel;
    const c = t.stand || {};
    const result = T.applySessionOutcome(t, c.pollResult || 'ready', {
      reason: c.busyReason, retry: c.retryAfterSeconds, compatibilityAction: c.compatibilityAction
    });
    log(`Туннель: опрос сессии → ${result}`);
    render();
  }
  function performToggle() {
    const s = state();
    const t = s.tunnel;
    const event = T.beginToggle(t);
    if (!event) { log('Туннель: команда подключения/отключения недоступна'); return; }
    if (event.kind === 'warning') {
      s.ui.alert = { kind: 'warning', title: event.title, message: event.message };
      log('Туннель: ' + event.message); render(); return;
    }
    log(event.kind === 'stop' ? 'Туннель: Отключиться → Останавливается…' : 'Туннель: Подключиться → Запускается…');
    render();
    schedule('toggle', 480, function () {
      const current = state().tunnel;
      const result = T.finishToggle(current);
      if (!result) return;
      queueAlert(result.alerts);
      log(result.kind === 'stop'
        ? (result.ok ? 'Туннель: остановлен' : 'Туннель: ошибка остановки')
        : (result.ok ? 'Туннель: служба запущена; проверяем сессию' : 'Туннель: ошибка запуска'));
      render();
      if (result.needPoll) schedule('poll', 420, finishSessionPoll);
    });
  }
  function performApply() {
    const t = state().tunnel;
    if (state().routes && R.conflicts(state()).length) { log('Туннель: применение заблокировано — есть конфликты маршрутов'); return; }
    if (!N.canSidebarApply(state()) || !T.beginApply(t,true)) { log('Туннель: «Применить изменения» сейчас недоступно'); return; }
    log('Туннель: применяем изменения…'); render();
    schedule('apply', 620, function () {
      const current = state().tunnel;
      const result = T.finishApply(current);
      if (!result) return;
      if (result.ok && state().routes?.dirty) R.apply(state());
      if (result.ok && state().preferences) P.apply(state());
      if (result.ok) N.rememberNetwork(state());
      queueAlert(result.alerts);
      log(result.ok ? 'Туннель: изменения применены' : 'Туннель: применение не подтверждено, откат, черновик сохранён');
      render();
      if (result.needPoll) schedule('poll', 420, finishSessionPoll);
    });
  }
  function performCompatibility() {
    const t = state().tunnel;
    if (!T.beginCompatibility(t)) { log('Туннель: совместимый вход недоступен'); return; }
    log('Туннель: запрос совместимого входа'); render();
    schedule('compat', 500, function () {
      const current = state().tunnel;
      const result = T.finishCompatibility(current);
      if (!result) return;
      queueAlert(result.alerts);
      log(result.ok ? 'Туннель: совместимый вход передан; ожидаем ответа' : 'Туннель: совместимый вход не передан');
      render();
      if (result.needPoll) schedule('poll', 700, finishSessionPoll);
    });
  }

  function onClick(event) {
    const el = event.target.closest ? event.target.closest('[data-action]') : null;
    let dirty = false;
    if (stateHolder.platform === 'windows' && state().ui.profileMenu && !event.target.closest('.w1412-profile-wrap')) {
      state().ui.profileMenu = false; dirty = true;
    }
    if (!el) {
      if (S && stateHolder.platform === 'windows' && S.closeMenusOnOutsideClick(state(), event.target)) dirty = true;
      if (dirty) render();
      return;
    }
    const s = state();
    const action = el.dataset.action;
    let renderNeeded = true;
    if (S && stateHolder.platform === 'windows') {
      const inSvMenu = event.target.closest && event.target.closest('.w1412-sv-rowmenu');
      if (!inSvMenu && action !== '1412-sv-vpn-menu' && action !== '1412-sv-admin-menu') S.closeMenusOnOutsideClick(s, event.target);
    }
    if (S && action && (action.startsWith('1412-sv-') || action.startsWith('1412-adm-') || action.startsWith('1412-dg-'))) {
      if (action === '1412-sv-add-method' && el.dataset.method === 'file') {
        const source = s.serversAdmin.modal;
        const picker = document.createElement('input');
        picker.type = 'file';
        picker.accept = '.miga,.txt';
        picker.hidden = true;
        document.body.append(picker);
        picker.oncancel = () => picker.remove();
        picker.onchange = async () => {
          const file = picker.files[0];
          picker.remove();
          if (!file) return;
          try {
            if (file.size > S.USER_PACKAGE_MAX_BYTES) throw new Error(S.INVITATION_SIZE_ERROR);
            const value = await file.text();
            if (s !== state() || source !== s.serversAdmin.modal) return;
            S.openUnifiedInvitation(s, { value, source: source.administrative ? 'Administration' : 'MyServers' })
              || (source.error = 'Выберите файл с одним приглашением MIGA.');
          } catch (error) {
            if (s !== state() || source !== s.serversAdmin.modal) return;
            source.error = file.size > S.USER_PACKAGE_MAX_BYTES ? S.INVITATION_SIZE_ERROR : 'Не удалось прочитать файл.';
          }
          render();
        };
        picker.click();
        return;
      }
      S.handleAction(s, action, el);
      log(action.startsWith('1412-adm-') ? 'Администрирование: ' + action.replace('1412-adm-', '') : 'Серверы: ' + action.replace('1412-sv-', ''));
      if (renderNeeded) render();
      return;
    }
    if (R && action && action.startsWith('1412-rt-')) {
      R.handleAction(s, action, el);
      log('Маршрутизация: ' + action.replace('1412-rt-', ''));
      if (renderNeeded) render();
      return;
    }
    if (P && action && action.startsWith('1412-pref-')) {
      P.handleAction(s, action, el);
      log('Настройки: ' + action.replace('1412-pref-', ''));
      render();
      return;
    }
    if (X && action && action.startsWith('1412-ex-')) {
      X.handleAction(s, action, el); log('Импорт/Экспорт: ' + action.replace('1412-ex-', '')); render(); return;
    }
    switch (action) {
      case '1412-nav': {
        const target = el.dataset.nav;
        if (s.serversAdmin?.modal?.type === 'site-manager' && M.win1412downloadsite?.requestLeave) {
          M.win1412downloadsite.requestLeave(s, () => {
            if (N.navigate(s,target) && target === 'exchange' && X?.onShown) X.onShown(s);
          });
          break;
        }
        if (M.win1412adminaccess && M.win1412adminaccess.blockLeave(s, { kind: 'nav', section: target })) break;
        if (N.navigate(s, target)) {
          if (target === 'exchange' && X && X.onShown) X.onShown(s);
          log(`Переход: ${({ tunnel: 'Туннель', servers: s.serversTab === 'admin' ? 'Серверы → Администрирование' : 'Серверы → Мои серверы', routes: 'Маршрутизация', exchange: 'Импорт / Экспорт', preferences: 'Настройки' })[target] || target}`);
        }
        break;
      }
      case '1412-open-invitations':
        N.openInvitations(s); log('Переход: Серверы → Управление сервером → Приглашения'); break;
      case '1412-admin-back':
        if (S) { if (S.adminBack(s)) log('«Назад» → карточка/список администрирования'); }
        else { N.adminBack(s); log('«Назад» на экране приглашений → карточка сервера «Север»'); }
        break;
      case '1412-admin-tab':
        if (S) { if (!S.setAdminSection(s, el.dataset.tab)) log('Вкладка управления сервером: нужно подтвердить закрытие настроек'); else log(`Вкладка управления сервером: ${el.textContent.trim()}`); }
        else { N.setAdminSection(s, el.dataset.tab); log(`Вкладка управления сервером: ${el.textContent.trim()}`); }
        break;
      case '1412-servers-tab':
        N.setServersTab(s, el.dataset.tab);
        if (S) S.afterServersTab(s);
        log(`Вкладка «Серверы»: ${el.textContent.trim()}`); break;
      case '1412-config-toggle':
        log('Настроить лимит сервера: ' + (N.toggleSettings(s) ? 'раскрыто' : 'свёрнуто')); break;
      case '1412-save-limit':
        if (N.saveMaxSessions(s)) log(`Общий лимит синтетически сохранён · ${s.invitations.maxSessions}`);
        else log('Лимит сервера: нужно целое число 1–512 (значение не сохранено)');
        break;
      case '1412-refresh-invites':
        N.refreshInvitations(s); log(`Приглашения: синтетическое обновление, ревизия ${s.invitations.revision}`); break;
      case '1412-new-invite':
        N.openNewInvitation(s); log('Новое приглашение: открыт редактор'); break;
      case '1412-invite-edit':
        if (N.openEditInvitation(s, el.dataset.inviteId)) log(`Редактор приглашения ${el.dataset.inviteId}`); break;
      case '1412-editor-cancel':
        N.closeEditor(s); log('Редактор приглашения закрыт без выдачи'); break;
      case '1412-editor-save':
        if (N.saveEditor(s)) log('Приглашение сохранено локально (синтетически)');
        else log('Редактор приглашения: проверьте сообщение под полями'); break;
      case '1412-boundary':
        N.setBoundary(s, el.dataset.target || 'Экран'); log(`Граница среза: ${el.dataset.target || 'экран'}`); break;
      case '1412-boundary-close':
        s.ui.boundary = null; break;
      case '1412-alert-close':
        s.ui.alert = null; break;
      case '1412-open-service-settings':
        N.navigate(s, 'preferences'); s.preferences.focusField = 'service'; log('Туннель → «Настройки»: Служба MigaClient'); break;
      case '1412-open-protocol-settings':
        N.navigate(s, 'preferences'); s.preferences.focusField = 'protocol'; log('Туннель → «Настройки»: протокол'); break;
      case '1412-github':
        log('GitHub: внешняя ссылка не открывается в офлайн-прототипе'); N.setBoundary(s, 'GitHub · внешняя ссылка'); break;
      case '1412-caption':
        if (el.dataset.caption === 'max') {
          if (s.windowMaximized) {
            s.viewport = s.restoreViewport || s.viewport; s.restoreViewport = null; s.windowMaximized = false;
            log('Окно: восстановлено');
          } else {
            s.restoreViewport = { ...s.viewport }; s.viewport = { width: 1920, height: 1032 }; s.windowMaximized = true;
            log('Окно: развёрнуто 1920×1032');
          }
        } else if(el.dataset.caption==='close' && N.hasUnsavedChanges(s) && T.derived(s.tunnel).canInteract) {
          s.ui.alert={kind:'closing',title:'Закрыть MIGA?',message:'Есть неприменённые изменения работы VPN.\nСохранить их без перезапуска VPN перед закрытием?'};
        } else log('Системная кнопка окна в прототипе декоративная'); break;
      case '1412-close-save': {
        const replacement = N.saveWithoutRestartBlock(s);
        if (replacement) s.ui.alert={kind:'warning',title:'MIGA',message:replacement};
        else if (N.saveWithoutRestart(s)) s.ui.alert=null;
        else s.ui.alert={kind:'error',title:'Ошибка сохранения',message:s.preferences?.mssError || 'Сначала разрешите конфликты маршрутов.'};
        break;
      }
      case '1412-close-discard':
        N.discardNetworkDraft(s); s.ui.alert=null; break;
      case '1412-tunnel-toggle':
        performToggle(); renderNeeded = false; break;
      case '1412-tunnel-add':
        if (S) S.handleAction(s, '1412-sv-open-add-server', { dataset: {} });
        log('Туннель: «Добавить сервер» → общий сценарий добавления сервера'); break;
      case '1412-tunnel-split': {
        const wantSplit = !T.homeSplitEnabled(s.tunnel);
        if (T.setHomeSplit(s.tunnel, wantSplit)) log(wantSplit ? 'Туннель: выбран раздельный режим (черновик)' : 'Туннель: выбран полный режим (черновик)');
        else log('Туннель: переключение режима сейчас недоступно');
        break;
      }
      case '1412-profile-toggle':
        if (T.derived(s.tunnel).canInteract && T.homeProfiles(s.tunnel).length > 1) s.ui.profileMenu = !s.ui.profileMenu;
        break;
      case '1412-profile-select': {
        s.ui.profileMenu = false;
        if (T.selectProfile(s.tunnel, el.dataset.profileId)) log('Туннель: выбран основной профиль (черновик)');
        else log('Туннель: выбор профиля отклонён');
        if (s.tunnel.activationAlert) { s.ui.alert=s.tunnel.activationAlert; s.tunnel.activationAlert=null; }
        break;
      }
      case '1412-pending-details': {
        const info=N.pendingInfo(s);
        s.ui.alert={kind:'info',title:'Что ожидает применения',message:info.summary+'\n\n'+info.hint};
        break;
      }
      case '1412-discard':
        if (N.discardNetworkDraft(s)) log('Черновик сетевых изменений отменён');
        break;
      case '1412-recover-invitation':
        S.recoverUnifiedInvitation(s); break;
      case '1412-external-invitation':
        if (!s.serversAdmin.modal) S.openUnifiedInvitation(s,{source:'External',value:S.sampleInvitation(el.dataset.kind,s)});
        break;
      case '1412-apply':
        performApply(); renderNeeded = false; break;
      case '1412-compat':
        performCompatibility(); renderNeeded = false; break;
      case '1412-poll-session': {
        const current = state().tunnel;
        if (T.pollSession(current)) log('Стенд: ручной опрос сессии применён');
        else log('Стенд: опрос сейчас недоступен (нужен Running-сессия без перехода)');
        break;
      }
      case '1412-reset':
        loadScenario(stateHolder.scenarioId, true); log('Сценарий сброшен к исходному состоянию'); render(); renderNeeded = false; break;
      default: renderNeeded = false;
    }
    if (renderNeeded) render();
  }

  function onChange(event) {
    const el = event.target.closest ? event.target.closest('[data-change]') : null;
    if (!el) return;
    const s = state();
    const kind = el.dataset.change;
    if (kind === '1412-pref-update-source-input' && s.preferences.updates.sourceDraft === el.value) return;
    if (kind==='1412-import-outcome') {s.serversAdmin.nextUnifiedInvitationOutcome=el.value;return;}
    if (kind === '1412-sv-site-field') { M.win1412downloadsite.handleChange(s, el); if (el.tagName === 'SELECT') render(); return; }
    if (R && kind && kind.startsWith('1412-rt-')) { R.handleChange(s, el); render(); return; }
    if (P && kind && kind.startsWith('1412-pref-')) { P.handleChange(s, el); render(); return; }
    if (X && kind && kind.startsWith('1412-ex-')) { X.handleChange(s, el); render(); return; }
    if (S && kind && (kind.startsWith('1412-sv-') || kind.startsWith('1412-adm-') || kind.startsWith('1412-dg-'))) { S.handleChange(s, el); render(); return; }
    switch (kind) {
      case '1412-theme-preference':
        s.themePreference = el.value; log(`Тема: ${el.options[el.selectedIndex].textContent}`);
        break;
      case '1412-system-dark':
        s.systemDark = !!el.checked; log(`Системная тема тёмная: ${s.systemDark ? 'да' : 'нет'}`); break;
      case '1412-opened-profile':
        T.setOpenedProfile(s.tunnel, el.value || null);
        log(`OpenInTunnel: ${el.value || 'не открыто'}`); break;
      case '1412-service-preset':
        if (T.setServicePreset(s.tunnel, el.value)) log(`Стенд: служба/туннель → ${el.value}`);
        break;
      case '1412-poll-result':
        s.tunnel.stand.pollResult = el.value; log(`Стенд: следующий ответ опроса → ${el.value}`); break;
      case '1412-busy-reason':
        s.tunnel.stand.busyReason = el.value || null; log(`Стенд: причина занятости → ${el.value || 'нет'}`); break;
      case '1412-retry-seconds':
        s.tunnel.stand.retryAfterSeconds = Math.max(0, Math.min(3600, Number(el.value) || 0)); break;
      case '1412-compat-action':
        s.tunnel.stand.compatibilityAction = el.value || null; log(`Стенд: совместимый вход → ${el.value || 'нет'}`); break;
      case '1412-toggle-outcome':
        s.tunnel.stand.toggleOutcome = el.value; log(`Стенд: исход запуска/остановки → ${el.value}`); break;
      case '1412-apply-outcome':
        s.tunnel.stand.applyOutcome = el.value; log(`Стенд: исход применения → ${el.value}`); break;
      case '1412-compat-outcome':
        s.tunnel.stand.compatibilityOutcome = el.value; log(`Стенд: исход совместимого входа → ${el.value}`); break;
      case '1412-admin-outcome': {
        const sr = s.serversAdmin && (s.serversAdmin.records || []).find((r) => r.id === s.serversAdmin.selectedId);
        const ap = M.win1412adminoperations;
        if (sr && ap) {
          if (el.value === 'none') sr.nextRestartOutcome = '';
          if (el.value === 'restart-unknown') sr.nextRestartOutcome = 'unknown';
          if (el.value === 'invitation-unknown' || el.value === 'invitation-issued') {
            let item = ap.ops(sr).find((x) => x.scope === 'client' && x.operation === 'add');
            if (!item) item = ap.addPending(sr, { scope: 'client', operation: 'add', idempotentIssuance: true, initiator: ap.currentInitiator(sr) || 'unknown', recoverOutcome: el.value === 'invitation-unknown' ? 'unknown' : 'issued' })[ap.ops(sr).length - 1];
            else item.recoverOutcome = el.value === 'invitation-unknown' ? 'unknown' : 'issued';
          }
          log(`Стенд: admin-операция → ${el.value}`);
        }
        break;
      }
      case '1412-library-mode': {
        const ok = T.switchRoutingLibrary(s.tunnel, el.checked);
        if (!ok) el.checked = !!s.tunnel.usingRoutingLibrary;
        log(`Стенд: режим списков → ${el.checked ? 'вкл' : 'выкл'}`);
        break;
      }
      case '1412-max-sessions':
        N.setMaxSessionsDraft(s, el.value); break;
      case '1412-editor-name': N.updateEditorField(s, 'name', el.value); break;
      case '1412-editor-limit': N.updateEditorField(s, 'limit', el.value); break;
      case '1412-editor-days': N.updateEditorField(s, 'days', el.value); break;
      case '1412-editor-role': N.updateEditorField(s, 'role', el.checked); break;
      default: return;
    }
    render();
  }

  function onKeyDown(event) {
    if (event.key === 'Enter' && event.target.dataset?.change === '1412-pref-update-source-input') {
      event.preventDefault();
      if (!event.target.readOnly) { P.handleAction(state(),'1412-pref-update-source-check'); render(); }
      return;
    }
    if (event.key !== 'Escape') return;
    if (stageReference) { setReferenceStage(false); return; }
    if (stateHolder.platform !== 'windows') return;
    const s = state();
    if (S && S.handleKey(s, event.key)) { render(); return; }
    if (R && R.handleKey(s, event.key)) { render(); return; }
    if (P && P.handleKey(s, event.key)) { render(); return; }
    if (X && X.handleKey(s, event.key)) { render(); return; }
    if (s.ui.alert) { s.ui.alert = null; render(); return; }
    if (s.ui.boundary) { s.ui.boundary = null; render(); return; }
    if (s.ui.profileMenu) { s.ui.profileMenu = false; render(); return; }
    if (s.section === 'invitations' && s.invitations.editor) { N.closeEditor(s); render(); return; }
    if (s.section === 'invitations') { N.adminBack(s); log('Escape: «Назад» с экрана приглашений'); render(); }
  }

  function init() {
    els = {
      appMount: document.getElementById('appMount'),
      android: document.getElementById('androidRecheckPanel'),
      harness: document.getElementById('harnessControls'),
      stage: document.getElementById('stagePaper'),
      scenarioSelect: document.getElementById('scenarioSelect'),
      platformWindows: document.getElementById('platformWindows'),
      platformAndroid: document.getElementById('platformAndroid')
    };
    els.scenarioSelect.innerHTML = N.SCENARIOS.map((s) => `<option value="${esc(s.id)}">${esc(s.label)}</option>`).join('');
    els.scenarioSelect.addEventListener('change', function () { loadScenario(els.scenarioSelect.value); });
    els.platformWindows.addEventListener('click', function () { setPlatform('windows'); });
    els.platformAndroid.addEventListener('click', function () { setPlatform('android'); });
    document.getElementById('referenceStageButton').addEventListener('click', function () { setReferenceStage(!stageReference); });
    document.addEventListener('click', onClick);
    document.addEventListener('input', function (event) {
      const el = event.target;
      if (el.dataset.change === '1412-sv-site-field' && el.tagName === 'INPUT' && !event.isComposing) { M.win1412downloadsite.handleChange(state(), el); return; }
      if (el.dataset.change === '1412-sv-miga26-field' && !event.isComposing) {
        const pos = el.selectionStart;
        const fieldName = el.dataset.field;
        const hadDirty = !!(S.currentCard(state()) && S.currentCard(state()).cardDirty);
        S.handleChange(state(), el);
        const nowDirty = !!(S.currentCard(state()) && S.currentCard(state()).cardDirty);
        if (hadDirty !== nowDirty) {
          render();
          const field = els.appMount.querySelector(`[data-change="1412-sv-miga26-field"][data-field="${fieldName}"]`);
          if (field) { field.focus(); try { field.setSelectionRange(pos, pos); } catch (_) {} }
        }
        return;
      }
      if (el.dataset.change !== '1412-pref-update-source-input' || event.isComposing) return;
      const pos = el.selectionStart;
      P.handleChange(state(), el);
      render();
      const field = els.appMount.querySelector('[data-testid="pref-update-source-input"]');
      if (field) { field.focus(); field.setSelectionRange(pos,pos); }
    });
    document.addEventListener('change', onChange);
    document.addEventListener('keydown', onKeyDown);
    els.appMount.addEventListener('scroll', function (event) {
      const target = event.target;
      if (target && target.matches && target.matches('.w1412-inv-list')) scrollPos.list = target.scrollTop;
      if (target && target.matches && target.matches('[data-scroll-key="tunnel"]')) scrollPos.tunnel = target.scrollTop;
      if (target && target.matches && target.matches('.w1412-inv-list')) syncInvitationScrollThumb();
    }, true);
    els.appMount.addEventListener('mousedown', startInvitationScrollDrag);
    els.appMount.addEventListener('wheel', function (event) {
      const thumb = event.target && event.target.closest ? event.target.closest('.w1412-inv-scroll-thumb') : null;
      if (!thumb) return;
      const list = els.appMount.querySelector('.w1412-inv-list');
      if (!list) return;
      list.scrollTop = Math.max(0, Math.min(list.scrollHeight - list.clientHeight, list.scrollTop + event.deltaY));
      scrollPos.list = list.scrollTop;
      syncInvitationScrollThumb();
      event.preventDefault();
    }, { passive: false });
    if (M.win1412admindiagnostics) M.win1412admindiagnostics.setNotifier(render, state);
    if (M.win1412adminmaintenance) M.win1412adminmaintenance.setNotifier(render, state);
    if (M.win1412adminowners) M.win1412adminowners.setNotifier(render, state);
    if (M.win1412downloadsite) M.win1412downloadsite.setNotifier(render, state);
    if (M.win1412adminremoval) M.win1412adminremoval.setNotifier(render, state);
    if (P && P.setNotifier) P.setNotifier(render, state);
    loadScenario('ref-invitations');
  }

  M.win1412 = {
    render,
    init,
    getState: state,
    getPlatform: function () { return stateHolder.platform; },
    getLog: function () { return logLines.slice(); },
    getScenarios: function () { return N.SCENARIOS.map((s) => Object.assign({}, s)); },
    loadScenario: function (id) { loadScenario(id); return stateHolder.state; },
    setTheme: function (preference, systemDark) {
      if (['dark', 'light', 'system'].includes(preference)) state().themePreference = preference;
      if (typeof systemDark === 'boolean') state().systemDark = systemDark;
      log('API: тема изменена'); render(); return true;
    },
    setOpenedProfile: function (id) { T.setOpenedProfile(state().tunnel, id || null); log('API: OpenInTunnel'); render(); return true; },
    dismissAlert: function () { if (state().ui.alert) { state().ui.alert = null; render(); } return true; },
    navigate: function (section) { N.navigate(state(), section); render(); return state().section; },
    setPlatform: setPlatform,
    setReferenceStage: setReferenceStage,
    reset: function () { loadScenario(stateHolder.scenarioId); },
    getTimersPending: function () { return Object.keys(timers).length; }
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
  else init();
})(typeof globalThis !== 'undefined' ? globalThis : this);
