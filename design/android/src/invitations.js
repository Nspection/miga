/* Android personal invitations. All access data and failure modes belong to the local mockup. */
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, { clone, esc, same, profileById } = M.model;
  const ACT = M.actions = M.actions || {}, MR = M.modalRenderers = M.modalRenderers || {};
  const inaccessible = 'Не удалось прочитать исключения администрирования. Восстановите список и повторите импорт.';
  const uncertain = 'Исход активации неизвестен. Проверьте связь и продолжите проверку доступа. Если доступ не подтверждается, завершите этот импорт и попросите администратора отозвать прежнее приглашение и выдать новое.';

  function identity(profile) {
    const card = A.state.cards.find((c) => c.profileIds.includes(profile.id));
    return { key: profile.accessKey || card?.identity?.publicKey || profile.address,
      client: profile.accessClient || profile.id, invitation: profile.mockInvitation };
  }

  function plan(input, choice) {
    const base = A.state.savedSettings, administrative = input.claim || input.bound;
    if (administrative && A.state.flags.administrationUnavailable) throw Error(inaccessible);
    if (input.foreign) throw Error('Этот доступ не подтверждён на данном устройстве. Запросите новое одноразовое приглашение.');
    const grant = (p) => A.state.cards.some((c) => c.grantIds.includes(p.id));
    const exact = base.profiles.filter((p) => !p.requiresInvitation && (administrative
      ? identity(p).key === input.key && identity(p).client === input.client
      : identity(p).invitation === input.token || (p.id === input.seededId && !identity(p).invitation &&
        p.address === input.host && p.firstPort === input.first && p.lastPort === input.last)));
    const vpnProfile = exact.find((p) => !p.hiddenFromRoutes), adminProfile = exact.find(grant);
    const result = { vpn: (!administrative || input.origin === 'MY_SERVERS') && !vpnProfile,
      admin: administrative && !adminProfile, target: vpnProfile || adminProfile || exact[0], choices: [], replace: false };
    const prior = profileById(base, input.replacement);
    const setChoices = (choices, conflict) => Object.assign(result, { choices, conflict });
    const separate = { id: 'separate', label: 'Добавить приглашение отдельно' };
    if (input.disabled) throw Error('Доступ отключён или срок истёк. Обратитесь к администратору.');
    if (input.access37 && !administrative && !result.target) {
      if (prior) {
        if (identity(prior).key !== input.key) return setChoices([separate], 'Это приглашение относится к другому VPS.');
        if (global.miga37.fault() === 'dependencies' || grant(prior)) {
          return setChoices([separate], 'Профиль используется для VPN, управления VPS или SSH. Сохраните его и добавьте отдельный профиль.');
        }
        if (choice !== 'separate') { result.target = prior; result.replace = !prior.requiresInvitation; }
        return setChoices([{id:prior.id,label:'Заменить доступ и сохранить правила'},separate],
          'Новое приглашение не отменит прежнее. Правила сохранятся.');
      }
      return result;
    }
    if (prior && (result.vpn || result.admin || administrative && result.target?.id !== prior.id)) {
      if (!administrative && prior.requiresInvitation && !result.target) {
        if (prior.address === input.host) result.target = prior;
        else {
          result.target = choice === 'update-profile' ? prior : null;
          return setChoices([{ id: 'update-profile', label: 'Добавить доступ в «' + prior.name + '» и обновить адрес' }, separate],
            'Адрес приглашения отличается от прежнего адреса выбранного профиля.');
        }
      } else if (identity(prior).key !== input.key && prior.address !== input.host) {
        return setChoices([separate], 'Это приглашение относится к другому VPS.');
      } else if (administrative && (grant(prior) || prior.requiresInvitation)) {
        result.vpn = false;
        result.admin ||= choice !== 'separate';
        if (choice === 'replace-admin') {
          if (prior.hiddenFromRoutes && !result.target) { result.target = prior; result.replace = true; }
          else result.replaceAdmin = prior.id;
        }
        return setChoices([{ id: 'replace-admin', label: 'Заменить доступ администратора · ' + prior.name },
          { ...separate, label: 'Сохранить текущий доступ и добавить приглашение отдельно' }],
        'Выберите, что сделать с существующим административным доступом.');
      }
    }
    if (result.target || !result.vpn) return result;
    const related = base.profiles.filter((p) => (!p.hiddenFromRoutes || p.id === prior?.id) &&
      (p.address === input.host || identity(p).key === input.key));
    if (!related.length) return result;
    const free = related.length === 1 && related[0].requiresInvitation && related[0].firstPort === input.first && related[0].lastPort === input.last;
    if (free) { result.target = related[0]; return result; }
    const eligible = related.filter((p) => p.requiresInvitation || !administrative && !grant(p));
    result.target = eligible.find((p) => p.id === choice);
    result.replace = !!result.target && !result.target.requiresInvitation;
    const changed = !administrative && related.some((p) => identity(p).key === input.key && identity(p).client === input.client);
    return setChoices([{ ...separate, label: 'Сохранить текущие данные и добавить отдельный профиль' }, ...eligible.map((p) => ({
      id: p.id, label: (p.requiresInvitation ? 'Добавить доступ в «' : 'Заменить доступ в «') + p.name + '» · ' + p.address }))],
    changed ? 'Приглашение меняет адрес, порты или реквизиты сохранённого доступа. Выберите, куда его добавить.'
      : 'У этого VPS уже есть профили. Выберите, куда добавить доступ.');
  }

  const decision = (p) => JSON.stringify([p.vpn, p.admin, p.replace, p.replaceAdmin, p.target?.id, p.target?.secretRef, p.target?.name]);
  const hasChoice = (p, choice) => !p.choices.length || p.choices.some(({ id }) => id === choice);
  const empty = (p) => !p.vpn && !p.admin;
  const deferred = (p) => p.vpn && p.replace;
  function describe(input, p) {
    const lines = [input.name, input.host + ':' + input.first + '–' + input.last];
    if (input.access37) lines.push('Протокол — ' + input.access37.protocol);
    if (p.vpn) lines.push('', deferred(p) ? 'Подготовить замену VPN-доступа. Новый доступ вступит в силу после команды «Применить изменения».' : 'Добавить VPN-доступ в «Мои серверы».');
    if (p.admin) lines.push(p.replace || p.replaceAdmin ? 'Заменить выбранный доступ администратора. Действующий VPN сохранится.' : 'Добавить управление тем же VPS в «Администрирование».');
    if (input.claim) lines.push('', 'Одноразовый доступ привяжется к этому устройству.');
    return lines.join('\n');
  }

  function prepare(modal) {
    modal.error = '';
    try { modal.plan = plan(modal.input, modal.choice); }
    catch (error) { modal.plan = null; modal.error = error.message; }
  }

  function open(input, recovery) {
    const modal = { kind: 'personalInvitation', input, choice: recovery?.choice || null,
      recovery: !!recovery, agreed: recovery?.effects || null, working: false, uncertain: false };
    prepare(modal); A.openModal(modal);
  }

  function linkAdministration(input, profile, replaceAdmin) {
    const cards = A.state.cards;
    if (replaceAdmin) for (const old of cards) old.grantIds = old.grantIds.filter((id) => id !== replaceAdmin);
    let card = cards.find((c) => c.identity?.publicKey === input.key && c.address === input.host);
    if (!card) {
      const id = 'card-' + M.model.rand('imp');
      card = { id, name: input.name, address: input.host, identity: { host: input.host, publicKey: input.key },
        profileIds: [], grantIds: [], ssh: [], route: null, connected: false, serviceActive: true, serviceVersion: '1.4.4',
        ready: true, supportsBundle: true, hasKit: true, removed: false, capabilities: { expiry: true },
        site: { ...M.model.freshSite(), configured: false, enabled: false, compatible: false, links: {}, published: null } };
      cards.push(card); A.state.admins[id] = M.model.freshAdmins(id);
    }
    if (!card.profileIds.includes(profile.id)) card.profileIds.push(profile.id);
    if (!card.grantIds.includes(profile.id)) card.grantIds.push(profile.id);
  }

  function afterAccess(input, p) {
    const state = A.state, saved = clone(state.savedSettings), draft = clone(state.settings), t = p.target;
    const id = t?.id || M.model.rand('invite-profile'), ref = M.model.rand('invite-access');
    const fields = { address: input.host, firstPort: input.first, lastPort: input.last, secretRef: ref,
      access37: input.access37 ? clone(input.access37) : null,
      mockInvitation: input.token, accessKey: input.key, accessClient: input.client, requiresInvitation: false };
    const edited = profileById(draft, id);
    if (deferred(p)) {
      if (!edited || edited.hiddenFromRoutes) throw Error('Профиль изменился. Откройте приглашение заново.');
      if (edited.secretRef !== t.secretRef) {
        if (edited.mockInvitation === input.token) return;
        throw Error('Сначала примените или отмените подготовленную замену доступа.');
      }
      Object.assign(edited, fields);
      M.model.checkWrite(state.settings, draft, !!state.routingFault, state.routingPresent !== false);
      state.settings = draft;
      return;
    }
    let profile;
    if (!t) {
      profile = { id, name: input.name, ...fields, enabled: false, hiddenFromRoutes: !p.vpn };
      saved.profiles.push(profile);
    } else {
      profile = profileById(saved, id);
      if (p.replace || t.requiresInvitation) Object.assign(profile, fields);
      profile.hiddenFromRoutes = t.hiddenFromRoutes && !p.vpn;
      profile.enabled = t.enabled && !t.requiresInvitation && !t.hiddenFromRoutes;
    }
    if (!edited) draft.profiles.push(clone(profile));
    else {
      if (p.replace || edited.requiresInvitation) Object.assign(edited, fields, { enabled: !edited.requiresInvitation && edited.enabled });
      if (p.vpn) edited.hiddenFromRoutes = false;
    }
    if (state.routingFault) throw Error(M.routeMessages.unavailable);
    A.saveBaseline(saved); state.settings = draft;
    if (p.admin) linkAdministration(input, profile, p.replaceAdmin);
  }

  function finish(p, recovery) {
    const editor = A.ui.editor;
    const message = deferred(p) ? 'Замена VPN ожидает применения.' : 'Доступ сохранён.';
    A.closeModal();
    if (!recovery) {
      A.ui.editor = 'NONE'; A.ui.editingId = null;
      if (editor === 'ADD_ADMIN') { A.ui.page = 'vps'; A.ui.sshVpsId = null; A.enterVpsList(); }
      else if (editor === 'ADD' && A.ui.page === 'tunnel') A.ui.page = 'servers';
      if (editor === 'NONE' && A.ui.transfer) A.ui.transfer.message = message;
    }
    A.toast(message);
  }

  const journalId = (input) => input.key + ':' + input.client;
  function removeRecovery(input) {
    A.state.invitationRecovery = A.state.invitationRecovery.filter((entry) => entry.id !== journalId(input));
  }
  ACT.confirmPersonalInvitation = () => {
    const m = A.ui.modal, input = m.input;
    if (!m.plan || m.working || A.ui.applying || empty(m.plan) || !hasChoice(m.plan, m.choice)) return;
    if (input.access37 && global.miga37.clientError()) {
      m.error = global.miga37.clientError();
      if (global.miga37.fault() === 'offline') A.ui.fault37 = '';
      return;
    }
    const local = document.querySelector('mirror-picker[defer-check]');
    if (!input.access37?.pinned && local && !local.check()) {
      m.error = local.shadowRoot.getElementById('message').textContent;
      return;
    }
    const confirmed = decision(m.plan);
    prepare(m);
    if (!m.plan || decision(m.plan) !== confirmed) return;
    if (deferred(m.plan)) {
      try { afterAccess(input, m.plan); finish(m.plan, m.recovery); }
      catch (err) { m.error = err.message; }
      return;
    }
    m.agreed = confirmed;
    m.working = true;
    const id = journalId(input);
    if (!A.state.invitationRecovery.some((entry) => entry.id === id)) A.state.invitationRecovery.push({ id, input, choice: m.choice, effects: confirmed });
    A.persist();
    A.after(() => {
      if (A.ui.modal !== m) return;
      m.working = false;
      const entry = A.state.invitationRecovery.find((row) => row.id === id);
      if (entry?.claimUncertain && !A.state.flags.invitationProofConfirmed || input.claim && A.state.flags.invitationUnknownOnce) {
        A.state.flags.invitationUnknownOnce = false;
        if (entry?.claimUncertain) m.uncertain = true;
        else if (entry) entry.claimUncertain = true;
        m.error = uncertain;
      } else if (A.state.flags.invitationSaveFail) {
        A.state.flags.invitationSaveFail = false;
        m.error = 'Не удалось сохранить приглашение.';
      } else {
        try { const latest = plan(input, m.choice);
          if (decision(latest) !== confirmed) { m.plan = latest; m.agreed = null; }
          else { afterAccess(input, latest); removeRecovery(input); finish(latest, m.recovery); }
        } catch (err) { m.error = err.message; }
      }
      M.render();
    }, 280);
  };
  ACT.selectInvitationTarget = () => { prepare(A.ui.modal); };
  ACT.retryInvitationPreview = () => { prepare(A.ui.modal); };
  ACT.closeInvitationOperation = () => { removeRecovery(A.ui.modal.input); A.closeModal(); };
  ACT.showInvitationRecovery = () => { if (!A.ui.applying) A.openModal({ kind: 'invitationRecovery' }); };
  ACT.resumeInvitation = ({ id }) => {
    const entry = A.state.invitationRecovery.find((r) => r.id === id);
    if (!entry) return;
    if (!entry.input || A.state.flags.invitationRecordUnavailable) { A.openModal({ kind: 'invitationUnavailable', id }); return; }
    open(entry.input, entry);
  };
  ACT.removeUnavailableInvitation = () => {
    A.state.invitationRecovery = A.state.invitationRecovery.filter((entry) => entry.id !== A.ui.modal.id);
    A.closeModal();
  };
  ACT.closePersonalInvitation = () => {
    const m = A.ui.modal;
    if (m.working) return;
    if (m.recovery && m.plan && empty(m.plan)) removeRecovery(m.input);
    A.closeModal();
  };

  MR.personalInvitation = () => {
    const m = A.ui.modal, p = m.plan, input = m.input, selected = p && hasChoice(p, m.choice);
    const resuming = m.recovery && p && m.agreed === decision(p);
    const title = m.error && m.agreed ? 'Незавершённый импорт' : resuming ? 'Продолжить импорт' : p && empty(p) ? 'Доступ уже добавлен' : p && !selected ? 'Выберите профиль' : 'Импорт приглашения';
    let body = '<div class="pre">' + esc(!p ? m.error || 'Проверяем приглашение…' : empty(p) ? input.name + '\n' + input.host : describe(input, p)) + '</div>';
    if (p?.choices.length) {
      if (p.conflict) body += '<div>' + esc(p.conflict) + '</div>';
      body += '<select class="selectbox" aria-label="Выбрать профиль" data-bind="ui.modal.choice" data-change="selectInvitationTarget" ' + (m.working ? 'disabled' : '') + '><option value="">Выбрать профиль</option>' + p.choices.map((o) => '<option value="' + esc(o.id) + '" ' + (m.choice === o.id ? 'selected' : '') + '>' + esc(o.label) + '</option>').join('') + '</select>';
    }
    if (m.working) body += '<div role="status">Сохраняем доступ…</div>';
    if (p && m.error) body += '<div class="error-text" role="alert">' + esc(m.error) + '</div>';
    const dismiss = C.textbtn(m.error && m.agreed ? 'Позже' : 'Отмена', 'closePersonalInvitation', {}, { disabled: m.working });
    let actions;
    if (m.uncertain) actions = dismiss + C.textbtn('Закрыть импорт', 'closeInvitationOperation', {}, { disabled: m.working });
    else if (!p && m.error === inaccessible) actions = dismiss + C.textbtn('Повторить', 'retryInvitationPreview');
    else if (!p || empty(p)) actions = C.textbtn('Закрыть', 'closePersonalInvitation');
    else actions = dismiss + C.textbtn(m.error ? 'Повторить' : resuming ? 'Продолжить' : 'Импортировать', 'confirmPersonalInvitation', {}, { disabled: !selected || m.working || A.ui.applying });
    return C.dialog(title, body, actions, { cls: 'invitation-confirm', layer: 'invitation-layer' });
  };
  MR.invitationRecovery = () => C.dialog('Незавершённые импорты', A.state.invitationRecovery.map(({ id, input }) =>
    C.textbtn(input ? input.name + ' · ' + input.host + ':' + input.first + '–' + input.last : 'Недоступное приглашение', 'resumeInvitation', { id })).join(''), C.textbtn('Закрыть', 'closeModal'));
  MR.invitationUnavailable = () => C.dialog('Недоступное приглашение',
    'Защищённые данные этой операции не удалось прочитать. Можно закрыть запись и попросить выдать новое приглашение.',
    C.textbtn('Позже', 'closeModal') + C.textbtn('Закрыть запись', 'removeUnavailableInvitation'));
  M.invitations = { open };
})(window);

// MIGA-37. Standalone design fixtures. No network, system clipboard or real keys.
(function (global) {
  'use strict';
  const M = global.Miga, A = M.app, C = M.components, ACT = M.actions, MR = M.modalRenderers;
  const { esc, clone, nowSec, rand, profileById } = M.model;
  const protocols = ['MIGA', 'AmneziaWG 2.0', 'AmneziaWG 3.1'];
  const R=global.recovery39;
  const mirrors = [{ id:'vps-fi', name: 'Finland', address: '192.0.2.12' }, { id:'vps-de', name: 'Germany', address: '198.51.100.7' }];
  const { vpsPanel: panel, vpsHint: hint, vpsTitle: title, vpsButton: button, vpsWarning: warning } = C;
  const D=global.removal45, T=global.transit42;
  let removal;
  const fault = () => A.ui.fault37 || '';
  const card = () => A.resolveCard(A.ui.sshVpsId);
  const admin = () => A.ensureAdmin(card().id);
  const data = () => A.state.admins[card().id];
  const selected = () => data().clients.find(r => r.id === admin().selectedId);
  const awg = row => row?.protocol === protocols[1] || row?.protocol === protocols[2];
  const live = row => !row.disabled && (!row.expires_at || row.expires_at > nowSec());
  const status = row => row.stalled45?'Удаление не завершено':row.revoked45?'Отозвано':row.pending39?'Настройка не завершена':row.disabled ? 'Отключено' : !live(row) ? 'Срок истёк' : row.one_time ? 'Ожидает активации' : 'Действует';
  const expiry = row => row.expires_at ? 'До ' + new Date(row.expires_at * 1000).toLocaleDateString('ru') : 'Бессрочно';
  const route = row => row.entry ? 'Через ' + row.entry.name : 'Напрямую';
  const grouped = html => '<div class="row wrap gap8">' + html + '</div>';
  const marked42 = (html,id) => html.replace('<button ', '<button data-testid="transit42-'+id+'" ');
  const error = text => text ? '<div role="alert" class="error-text fs14">' + esc(text) + '</div>' : '';
  const screen = (heading, detail, key, body, notice='') => C.vpsHeader(heading, { detail, backAct:'adminInviteBack' }) +
    (notice?'<div class="removal45-editor-note">'+notice+'</div>':'') + '<div class="scroll" data-scroll37="' + esc(key) + '"><div class="admin-page access37">' + body + '</div></div>';
  const option = (label, checked, act, value = '', disabled = false) =>
    '<button type="button" class="option-row" data-act="' + act + '" data-value="' + esc(value) + '"' +
    (disabled ? ' disabled' : '') + '>' + C.checkboxHtml(checked, 'noop', {}, {disabled}) + '<span>' + esc(label) + '</span></button>';
  const field = (label, value, name, numeric = false, disabled = false) => C.vpsInput(label, value,
    'ui.admin.' + card().id + '.form.' + name, { focus: 'access37-' + name, disabled })
    .replace('<input ', numeric ? '<input inputmode="numeric" ' : '<input ');
  const issues = {
    none:'Нет подходящих VPS. Добавьте совместимый сервер без встречного маршрута.',
    old:'Версия сервера не поддерживает выбранный протокол. Обновите MIGA и повторите проверку.',
    denied:'Недостаточно прав на выбранном VPS. Проверьте учётную запись и повторите проверку.',
    management:'Управление NewYork недоступно через Finland. Сначала восстановите управление. Автоматического перехода на SSH нет.',
    offline:'Сервер не отвечает. Проверьте связь и повторите через тот же маршрут.',
    conflict:'Параметры повторной операции изменились. Создайте приглашение отдельно.',
    capacity:'На целевом VPS достигнут общий лимит подключений. Дождитесь свободного места.',
    transit:'На Finland достигнут лимит транзитных подключений. Место на целевом VPS не занято.',
    ports:'Порт уже занят сторонней службой. Выберите свободный порт. Настройки не изменены.',
    pause:'VPN и транзит приостановлены. Управление доступно. Возобновите работу в разделе «Управление VPN».',
    stale:'Доступ изменён с другого устройства. Обновите данные перед повтором.',
    lost:'Ответ потерян. Проверьте результат прежнего запроса, чтобы не создать второй доступ.',
    partial:'NewYork подтвердил операцию. Подтверждения Finland пока нет. Доступ не выдан.',
    expired:'Срок доступа истёк. Продлите доступ или создайте новое приглашение.'
  };
  function summary(ad, d, owner) {
    const paused = d.vpn?.paused || fault() === 'pause', unknown = fault() === 'stats';
    const own = paused ? 0 : d.clients.reduce((n, r) => n + (!r.targetIp && live(r) && r.id !== owner ? r.sessions : 0), 0);
    const transit = paused ? 0 : d.transit || 0;
    const stats = [['Собственные', own], ['Транзитные',transit], ['Всего',own+transit]];
    let html = button('Новое приглашение','adminNewInvite',{}, {primary:true,disabled:ad.busy||Boolean(A.ui.transit42&&T.locked(A.ui.transit42.condition)),full:true}) +
      button('Обновить приглашения','adminRefreshClients',{}, {disabled:ad.busy,full:true});
    if(d.stats41) html='<div style="display:grid;grid-template-columns:1fr 1fr;gap:8px">'+html+'</div>';
    html += A.ui.design45 ? removal.notices().map(text=>removalNote(text)).join('') : '';
    html += panel('<div class="access37-metrics">' + stats.map(([label,v]) =>
      '<span><strong>' + (unknown ? '—' : v) + '</strong>' + label + '</span>').join('') + '</div>' +
      hint(unknown ? 'Нет данных · сервер не передал статистику' : 'Активные подключения · лимит сервера ' + d.settings.max_sessions +
        (d.transit != null ? ' · лимит транзита 3' : '') + ' · управление отдельно'));
    if (issues[fault()] && fault()!=='pause') html += warning(issues[fault()]) + button('Повторить проверку', 'retry37');
    if (d.vpn?.paused) html += warning(issues.pause);
    const page = ad.page37 || 0, size = 8;
    if(ad.notice39) html+=panel(hint(esc(ad.notice39)));
    if(R.queue(d,fault())) html+=warning(esc(R.queue(d,fault())));
    if(R.warnings[fault()]) html+=warning(R.warnings[fault()]);
    if (!d.clients.length) return html + hint('Пока нет приглашений');
    html += '<div class="access37" style="padding:0">' + d.clients.slice(page*size,page*size+size).map((r,i) => {
      if(r.targetIp) return C.vpsItem(r.name+' — Зеркало '+r.targetIp,
        status(r)+' · '+r.protocol+'\n'+(unknown?'Нет данных':(d.stats41?'Транзитных ':'Подключено ')+transit+' / '+r.limit+(r.common41?' · общий':'')),
        r.name[0],{green:!r.pending39,act:'adminEditInvite',data:{card:card().id,id:r.id}}).replace('<button ','<button data-transit-row ');
      const locked = r.id === owner || !r.name || ad.busy;
      const operation = A.ui.design45 ? removal.status(r.id) : '';
      const line = r.name ? [r.role === 'admin' ? 'Администратор' : 'VPN', status(r), expiry(r)].join(' · ') + '\n' +
        (r.protocol || protocols[0]) + ' · ' + route(r) + '\n' +
        (r.id === owner ? 'Ваш сеанс управления' : (d.stats41&&awg(r)?'Сеансов ':'Подключено ') + (unknown ? 'Нет данных' : paused || !live(r) ? 0 : r.sessions) +
        (unknown?'':' / ' + (r.limit || 'общий лимит')+(r.common41?' · общий':'')) + (r.devices ? ' · Выдано ' + r.devices.filter(x=>!x.revoked).length : '')) : 'Нет данных';
      const item = C.vpsItem(r.name || r.id, line, (r.name || '?')[0].toUpperCase(), {green:i%2===0,act:'adminEditInvite',data:{card:card().id,id:r.id}})
        .replace('<button ', locked ? '<button disabled ' : '<button ');
      return (A.ui.transit42&&r.entry?marked42(item,r.transit42?'route':'legacy-route'):item) +
        (operation ? removalNote(operation,removal.statusRole(r.id)) : '');
    }).join('') + '</div>';
    if (d.clients.length>size) html += grouped(button('Назад','page37',{index:page-1},{disabled:!page}) +
      hint((page+1)+' / '+Math.ceil(d.clients.length/size)) + button('Далее','page37',{index:page+1},{disabled:(page+1)*size>=d.clients.length}));
    return html;
  }
  ACT.page37 = ({index}) => { admin().page37 = Number(index); };
  ACT.retry37 = () => { A.ui.fault37 = ''; admin().error = ''; };
  function protocolField(f) {
    const available = !card().legacy && card().capabilities.adminClaim && fault() !== 'old';
    const items = protocols.map(p => '<option' + (p===f.protocol ? ' selected' : '') +
      (p!==protocols[0] && !available ? ' disabled' : '') + '>' + p + '</option>').join('');
    return '<label class="vps-input"><span>Протокол</span>' +
      '<select class="selectbox" aria-label="Протокол" data-live="1" data-focus="access37-protocol" data-bind="ui.admin.' +
      esc(card().id) + '.form.protocol"' + (f.admin ? ' disabled' : '') + '>' + items + '</select></label>' +
      (!available ? hint('Для AmneziaWG проверьте версию сервера и права на выдачу.') : '');
  }
  const form = () => admin().form;
  // Use the same picker as MIGA-33, but keep this selection in the new invitation only.
  global.access37 = {
    localMirrorAllowed(id,picker) {
      if (picker.mode !== 'issue') return true;
      const target = card(), mirror = mirrors.find(m => m.id === id);
      return mirror && mirror.name !== target.name && mirror.address !== target.address &&
        !['none','old','denied'].includes(fault());
    }
  };
  function bindIssuePicker(picker) {
    const f = form(), root = picker.shadowRoot, input = root.querySelector('input');
    root.getElementById('caption').textContent = 'Через зеркало';
    picker.choice = f.entry?.id || '';
    picker.enabled = !!f.via;
    picker.update();
    if (picker.enabled && !picker.choice) input.value = f.search || '';
    const saveChoice = () => {
      const before = f.entry;
      f.via = picker.enabled;
      f.entry = mirrors.find(m => m.id === picker.choice) || null;
      f.search = picker.enabled && !picker.choice ? input.value : '';
      if(A.ui.transit42&&before!==f.entry) M.render();
    };
    root.addEventListener('click',saveChoice);
    root.addEventListener('input',saveChoice);
    root.addEventListener('keydown',saveChoice);
  }
  ACT.timeLimit37 = () => { form().timed = !form().timed; };
  ACT.toggle37 = ({value}) => { form()[value] = !form()[value]; };
  ACT.adminToggleInviteAdmin = () => {
    const f = form(); f.admin = !f.admin;
    if (f.admin) Object.assign(f,{limit:'1',protocol:protocols[0]});
  };
  const removalNote = (text,role='status') => text ?
    '<p class="vps-hint removal45-note" role="'+role+'">'+esc(text)+'</p>' : '';
  const removalButton = row => button('<span class="danger">'+D.label+'</span>','remove45',{}, {disabled:removal.busy(row.id)});
  const removalStatus = row => removalNote(removal.status(row.id),removal.statusRole(row.id));
  ACT.remove45 = () => {
    const row=selected();
    if (!A.ui.design45 || !row || removal.busy(row.id)) return;
    A.openModal({kind:'remove45',id:row.id,
      detail:esc(D.confirm(row.name,!!row.entry,row.pending39))});
  };
  MR.remove45 = () => C.dialog(D.label+'?',A.ui.modal.detail,
    C.textbtn('Отмена','closeModal')+C.textbtn(D.label,'applyRemove45'));
  ACT.applyRemove45 = () => {
    const id=A.ui.modal.id, row=selected();
    A.closeModal();
    if (id!==row?.id || !A.ui.design45) return;
    removal.remove(id,row.name,!!row.entry,Boolean(row.expires_at && row.expires_at<=nowSec()));
  };
  function editor(c,ad,d,access,busy) {
    if (ad.maintenance) return maintenance(ad,d);
    const f = ad.form, row = selected();
    const transit = A.ui.transit42;
    if (ad.router) return renderRouter(ad,row);
    if(row?.targetIp||row?.pending39) return screen(row.name,c.name,'transit39',panel(
      title(row.targetIp?'Finland → NewYork':route(row))+hint(row.protocol)+
      warning(row.pending39?'Настройка не завершена. Доступ ещё не выдан.':'На зеркале можно отключить только этот маршрут.')+
      error(ad.error)+(A.ui.design45?removalButton(row):
        button('<span class="danger">'+R.label(row)+'</span>','remove39'))),A.ui.design45?removalStatus(row):'');
    if(ad.progress39){
      const p=ad.progress39;
      return screen('Проверка выдачи',c.name,'check39',panel(title(esc(f.name))+warning(esc(p.message))+
        (p.waiting?button('Отмена','stop39'):p.renew?button('Перевыпустить','renew39'):
          button('Проверить результат','resume37',{}, {primary:true})+(p.cancel?button('Отменить настройку','undo39'):''))));
    }
    if (!f.protocol) Object.assign(f,{protocol:row?.protocol || protocols[0],
      expanded:!!row || f.admin, search:'', timed:!!row?.expires_at, days:row?.expires_at ? String(Math.max(1,Math.ceil((row.expires_at-nowSec())/86400))) : '7', via:false});
    const pending = ad.pending37;
    if (pending) return screen('Проверка выдачи',c.name,'pending',panel(title(esc(f.name)) + warning(issues[pending]) +
      button('Проверить результат','resume37',{}, {primary:true}) + button('Отменить настройку','cancel37')));
    if(transit&&row?.entry&&ad.details42) {
      return screen('Сведения о маршруте',row.name,'details42',T.diagnostics(row,transit,{
        mirror:row.entry.name,server:c.name,protocol:row.protocol,address:row.entry.address,
        active:live(row),paused:d.vpn?.paused
      }));
    }
    const op=f.transit42Operation, working=transit&&T.pending(op);
    const readOnly=transit&&T.locked(transit.condition);
    const entry=row?.entry||f.entry;
    const details=transit&&row?.entry?marked42(button('Сведения о маршруте','details42'),'details'):'';
    const settings=transit&&entry?T.setting(f.transit42Mode||(row?T.modeOf(row):'auto'),transit,!!row,working,entry.name,c.name):'';
    const operation=transit?T.operationText(op,label=>marked42(button(label,'retry42'),'retry')):'';
    const detail = row ? row.name+' · '+status(row) + ' · ' + expiry(row) : c.name;
    if(readOnly&&row) return screen('Параметры доступа',detail,row.id,panel(
      hint(row.protocol+' · '+route(row))+details+settings+
      (settings?'':hint('Доступен только просмотр приглашения.'))));
    let inner = field('Имя', f.name,'name') + field('Количество', f.limit,'limit',true,f.admin) +
      hint('Одновременные подключения по приглашению. 0 — общий лимит сервера.');
    if (!row) {
      const advanced=button('Дополнительные настройки ' + (f.expanded ? '⌃' : '⌄'),'toggle37',{value:'expanded'})
        .replace('<button ', '<button aria-expanded="'+Boolean(f.expanded)+'" ');
      inner += transit?marked42(advanced,'advanced'):advanced;
    }
    if (f.expanded) {
      if (row) inner += hint(f.protocol + ' · ' + route(row)) +
        hint('Для смены '+(transit?'протокола устройства':'протокола')+' выдайте другое приглашение. При замене в профиле правила сохранятся.') +
        (row.entry ? hint('Чтобы сменить зеркало, выдайте новое приглашение и импортируйте его. Старое продолжит действовать до отзыва или истечения срока.') : '');
      if (access.caps.expiry) inner += C.divider +
        '<div class="option-row">'+C.switchHtml(f.timed,'timeLimit37',{}, {aria:'Ограничить срок приглашения'})+
        '<span>Ограничить срок приглашения</span></div>' +
        (f.timed ? field('Срок в днях',f.days,'days',true) : '');
      if (!row) inner += option('Администратор',f.admin,'adminToggleInviteAdmin','',!access.caps.adminClaim||awg(f)) +
        (awg(f) ? hint('AmneziaWG · только VPN-доступ.') : f.admin ? hint('Одноразовый доступ для одного устройства. Управление только через MIGA.') :
          access.caps.adminClaim ? '' : hint('Обновите MIGA для одноразовых приглашений администратора.')) +
        C.divider + protocolField(f) + '<mirror-picker mode="issue"></mirror-picker>';
      inner += details+settings;
    }
    if (issues[fault()] && !['lost'].includes(fault())) inner += warning(fault()==='partial' && row ? 'Отзыв ещё не подтверждён на Finland.' : issues[fault()]) + button('Повторить проверку','retry37');
    const saveButton=button(row ? 'Сохранить' : 'Создать','adminSaveInvite',{cardId:c.id},
      {primary:true,disabled:busy || working || readOnly || !protocols.includes(f.protocol)});
    inner += error(ad.error) + (transit?marked42(saveButton,'save'):saveButton);
    if (row) {
      if(A.ui.design45) inner += button('Отключить сеансы','adminInviteDisconnect',{cardId:c.id,id:row.id})+
        removalButton(row);
      inner += button(row.disabled ? 'Включить доступ' : 'Отключить доступ','confirm37',{op:'toggle'}, {disabled:!row.disabled && !live(row)});
      if (awg(row)) inner += button('Роутер / AmneziaWG','router37',{}, {disabled:!live(row)});
    }
    let body = panel((working?'<fieldset class="transit42-pending" disabled>'+inner+'</fieldset>':inner)+operation);
    if(row?.entry && !A.ui.design45) body+=panel(button('<span class="danger">Отозвать доступ</span>','remove39')+error(ad.error));
    if (row) body += (fault()==='missing39'?warning(R.warnings.missing39):devices(row)) + panel(button('Новое приглашение','adminNewInvite',{cardId:c.id}) +
      (row.role === 'user' ? button('Новое приглашение администратора','adminStartAdminInvite',{cardId:c.id},{disabled:!access.caps.adminClaim}) : '') +
      (A.ui.design45?'':button('Отключить сеансы','adminInviteDisconnect',{cardId:c.id,id:row.id})) +
      (row.entry||A.ui.design45?'':button('<span class="danger">' + (row.one_time ? 'Отозвать до активации' : 'Удалить приглашение') + '</span>','adminInviteRevoke',{cardId:c.id,id:row.id})));
    return screen(row ? 'Параметры доступа' : 'Создать приглашение',detail,row?.id || 'create',body,
      row&&A.ui.design45?removalStatus(row):'');
  }

  function stop(row) {
    row.sessions = 0;
    data().sessions = data().sessions.filter(s => s.client_id !== row.id);
    row.devices?.forEach(x => x.active = false);
  }
  function devices(row) {
    if (!row.devices) return '';
    const page=admin().devicePage || 0, size=5;
    return panel('<div data-devices37>'+title('Устройства')+'</div>' + hint('Выдано ' + row.devices.filter(x => !x.revoked).length + ' · Подключено ' +
      (fault()==='stats' ? 'Нет данных' : row.sessions)) + row.devices.slice(page*size,page*size+size).map((x,index) => {
      const i=page*size+index;
      const active = live(row) && x.active && !x.revoked;
      return C.divider + title(esc(x.name)) + (x.device39?hint(esc(row.name+' · №'+x.device39+' · '+x.ip39)):'')+hint(esc(row.protocol + ' · ' + route(row) + ' · ' + expiry(row))) +
        hint(x.revoked ? 'Отозвано' : fault()==='stats' ? 'Нет данных' :
          (active ? 'Подключено · ' + row.protocol : 'Нет подключения') + '\nПоследняя активность · ' + (x.last || 'Нет данных') +
          '\nПолучено ' + (x.down || '—') + ' · Отправлено ' + (x.up || '—')) +
        (!x.revoked ? grouped(button('Перевыпустить','confirm37',{op:'renew',i},{disabled:!live(row)}) +
          button('Отозвать','confirm37',{op:'revoke',i})) : '');
    }).join('') + (row.devices.length>size ? grouped(
      button('Назад','devicePage37',{page:page-1},{disabled:!page}) +
      hint((page+1)+' / '+Math.ceil(row.devices.length/size)) +
      button('Далее','devicePage37',{page:page+1},{disabled:(page+1)*size>=row.devices.length})) : ''));
  }
  ACT.devicePage37 = ({page}) => { admin().devicePage=Number(page); };
  ACT.confirm37 = ({op,i}) => {
    const row = selected();
    const details = {
      toggle:row.disabled ? ['Включить доступ?', 'Отозванные ключи останутся недействительными.'] :
        ['Отключить доступ?', 'Все подключения по приглашению будут прерваны.'],
      renew:['Перевыпустить доступ?', 'Прежний ключ и все его копии перестанут работать. Потребуется повторный импорт.'],
      revoke:['Отозвать устройство?', 'Все копии ключа станут недействительными. Остальные устройства продолжат работу. Общее приглашение позволит добавить устройство снова.'],
      lower:['Уменьшить количество?', 'Сейчас подключено ' + row.sessions + '. Все сеансы этого приглашения будут завершены. Повторно смогут подключиться до ' + form().limit + ' устройств.']
    };
    const x=row.devices?.[i];
    if(x?.device39) details[op][1]=esc(row.name+' · '+x.name+' · №'+x.device39+' · '+x.ip39)+'. '+details[op][1];
    A.openModal({kind:'action37',op,i,details:details[op],device39:x?.device39,row39:row.id});
  };
  MR.action37 = () => C.dialog(...A.ui.modal.details,C.textbtn('Отмена','closeModal') + C.textbtn('Подтвердить','apply37'));
  ACT.apply37 = () => {
    const {op,i,device39,row39} = A.ui.modal, row=selected();
    if(row?.id!==row39){A.closeModal();return;}
    const x=device39?row.devices.find(v=>v.device39===device39):row.devices?.[i];
    A.closeModal();
    if (issues[fault()] && fault() !== 'expired') { admin().error = issues[fault()]; return; }
    if (op==='toggle') {
      if (!row.disabled) stop(row);
      else if (row.expires_at && row.expires_at<=nowSec()) { admin().error = 'Сначала продлите доступ.'; return; }
      row.disabled = !row.disabled;
    } else if (op==='lower') ACT.adminSaveInvite({cardId:card().id,confirmed:true});
    else if (x && !x.revoked) {
      if (x.active) row.sessions = Math.max(0,row.sessions-1);
      x.active = false;
      if (op==='revoke') x.revoked = true;
      else if (x.external) issueRouter(row,x);
      else { x.last = ''; x.down = ''; x.up = ''; A.toast('Ключ заменён. Импортируйте приглашение заново.'); }
    }
  };
  ACT.remove39 = () => {
    if(R.blocked[fault()]) {admin().error=R.blocked[fault()];return;}
    const r=selected();
    A.openModal({kind:'confirm39',id:r.id,caption:R.label(r),detail:esc(r.name)+' · '+R.detail(r)});
  };
  ACT.stop39 = () => {admin().progress39=null;admin().pending37=null;admin().error='Проверка остановлена. Доступ не создан.';};
  ACT.undo39 = () => A.openModal({kind:'confirm39',op:'undo',caption:'Отменить настройку',detail:R.detail({pending39:true})});
  ACT.renew39 = () => A.openModal({kind:'confirm39',op:'renew',caption:'Перевыпустить',detail:'Прежний ключ перестанет работать. Срок и количество останутся прежними.'});
  MR.confirm39 = () => {
    const m=A.ui.modal;
    return C.dialog(m.caption+'?',m.detail,C.textbtn('Отмена','closeModal')+C.textbtn(m.caption,'apply39'));
  };
  ACT.apply39 = () => {
    const {op,id}=A.ui.modal;
    A.closeModal();
    if(op==='renew') return ACT.resume37();
    if(op==='undo'){admin().progress39=null;return ACT.cancel37();}
    if(R.blocked[fault()]) {admin().error=R.blocked[fault()];return;}
    const r=selected(), d=data();
    if(r?.id===id){
      if(r.targetIp) d.transit=0;
      admin().notice39=R.remove(d,d.clients,r,card().name,fault());
    }
    admin().page37=0;
    ACT.adminInviteBack();
  };
  ACT.resume37 = () => { admin().progress39=null; admin().pending37 = null; ACT.retry37(); ACT.adminSaveInvite({cardId:card().id}); };
  ACT.cancel37 = () => { admin().pending37 = null; ACT.retry37(); A.toast('Настройка отменена. Введённые данные сохранены.'); };
  function save(c,ad,d,access,confirmed,serverError,transit42Result=null) {
    const f = ad.form, row = selected(), name = f.name.trim(), limit = Number(f.limit);
    ad.error = '';
    if(!name) ad.error='Введите имя.';
    else if(R.check(name,c.name,f.entry?.name,fault())) ad.error=R.check(name,c.name,f.entry?.name,fault());
    else if (!/^\d+$/.test(f.limit) || !Number.isSafeInteger(limit) || limit>d.settings.max_sessions) ad.error = 'Укажите количество от 0 до ' + d.settings.max_sessions + '.';
    else if (f.via && !f.entry) ad.error = 'Выберите зеркало по имени или IP.';
    else if (!protocols.includes(f.protocol) || f.admin && awg(f)) ad.error = 'Проверьте протокол приглашения.';
    else if (access.caps.expiry && f.timed && (!/^\d+$/.test(f.days) || +f.days<1 || +f.days>36500)) ad.error = 'Проверьте срок доступа в днях.';
    else if (f.admin && !row && (!access.caps.adminClaim || awg(f))) ad.error = 'Проверьте права администратора.';
    else if(!row && (ad.progress39=R.progress(fault(),f.entry?.name,c.name))){
      ad.pending37=fault();
      if(ad.progress39.waiting||fault()==='lost39') A.after(()=>{
        if(A.ui.sshVpsId===c.id&&admin()===ad&&ad.form===f&&ad.progress39&&!A.ui.modal){ACT.resume37();M.render();}
      },2000);
      return;
    }
    else if (!row && ['partial'].includes(fault())) { ad.pending37 = fault(); return; }
    else if (issues[fault()] && fault()!=='expired') ad.error = issues[fault()];
    else if (row && limit && limit < row.sessions && !confirmed) { ACT.confirm37({op:'lower'}); return; }
    else ad.error = serverError();
    if (ad.error) return;
    const transit=A.ui.transit42;
    if(transit&&T.locked(transit.condition)) return;
    if(transit&&(row?.entry||f.entry)&&!transit42Result) {
      const retry=Boolean(f.transit42Retry);
      delete f.transit42Retry;
      const renderOperation=()=>{M.render(); T.revealOperation();};
      T.request(transit,f,row,Boolean(row),
        ()=>A.ui.transit42===transit&&A.ui.adminScreen&&card()?.id===c.id&&ad.form===f&&ad.invitationEditor,
        renderOperation, result=>save(c,ad,d,access,confirmed,()=>'',result||{}),retry);
      renderOperation();
      return;
    }
    const expires_at = !access.caps.expiry ? (row?.expires_at || 0) : !f.timed ? 0 :
      row?.expires_at && Math.ceil((row.expires_at-nowSec())/86400)===Number(f.days) ? row.expires_at : nowSec()+Number(f.days)*86400;
    if (row) {
      if (confirmed) stop(row);
      Object.assign(row,{name,limit,expires_at});
      if (transit42Result?.mode) row.transit42=transit42Result;
      ACT.adminInviteBack(); A.toast('Приглашение сохранено'); return;
    }
    const id = rand('inv');
    const token = (f.admin ? 'miga3:claim-' : f.entry || awg(f) ? 'miga3:access-' : 'miga2:new-') + id;
    const created = { id,name,limit,expires_at,role:f.admin?'admin':'user',one_time:f.admin,
      protocol:f.protocol,entry:f.entry,token,sessions:0,devices:[],revision:1 };
    if (transit42Result?.mode) created.transit42=transit42Result;
    d.clients.unshift(created); ad.page37 = 0;
    ACT.adminInviteBack();
    if(!transit && !f.admin && awg(f) && parent.flow41) {
      setTimeout(()=>parent.flow41.start(true,'share41',parent.document.getElementById('fault37').value,parent.document.getElementById('theme37').value,{name,via:f.entry,protocol:f.protocol,limit}),0);
      return;
    }
    A.openModal({kind:'shareAccess',issued:true,issuedForAdmin:f.admin,invitation:token,message:'',row37:created});
  }
  function issued(row) {
    return hint(esc(row.entry?row.entry.name+' и '+card().name+' подтвердили выдачу.':card().name+' · проверка пройдена.'))+hint(esc(row.name + ' · ' + route(row) + ' · ' + expiry(row))) + hint(esc('Протокол — ' + row.protocol)) +
      (awg(row) ? button('Роутер / AmneziaWG','openRouter37',{id:row.id}) : '');
  }
  ACT.openRouter37 = ({id}) => { A.closeModal(); ACT.adminEditInvite({card:card().id,id}); ACT.router37(); };
  ACT.router37 = () => {
    const row = selected();
    if (awg(row) && live(row)) admin().router = { name:'Keenetic' };
  };
  function issueRouter(row, x) {
    if (!awg(row) || !live(row)) return;
    const tag = rand('device');
    const address = row.entry?.address || card().address;
    data().ip37 ??= 10;
    x.ip ??= '10.24.0.' + data().ip37++;
    const config = ['# MIGA DEMO · '+row.protocol,'[Interface]','PrivateKey = DEMO-'+tag,'Address = '+x.ip+'/32',
      '[Peer]','PublicKey = DEMO','AllowedIPs = 0.0.0.0/0','Endpoint = '+address+':41000'].join('\n');
    admin().router = { name:x.name,config,mode:'file' };
  }
  ACT.issue37 = () => {
    const row = selected(), r = admin().router;
    if (!r || r.config || !live(row) || !awg(row)) return;
    if (!r.name.trim()) { r.error='Введите название устройства.'; return; }
    if (issues[fault()]) { r.error=issues[fault()]; return; }
    const x = {name:r.name.trim(),external:true,active:false};
    row.devices.push(x); issueRouter(row,x);
  };
  ACT.format37 = ({value}) => { Object.assign(admin().router,{mode:value,message:''}); };
  ACT.export37 = () => {
    const r = admin().router;
    if (r.mode==='text') { A.clipboard = r.config; r.message='Текст скопирован'; }
    else if (fault()==='file') { r.message='Не удалось сохранить файл. Выберите другую папку или скопируйте текст.'; A.ui.fault37=''; }
    else { A.ui.file37 = r.config; r.message='Файл .conf сохранён'; }
  };
  function renderRouter(ad,row) {
    const r = ad.router;
    let body = warning('В файле, тексте и QR есть закрытый ключ. Передавайте его только владельцу устройства. Все копии дают один доступ.');
    if (issues[fault()]) body += warning(issues[fault()]) + button('Повторить проверку','retry37');
    if (!r.config) {
      body += panel(C.vpsInput('Устройство',r.name,'ui.admin.'+card().id+'.router.name') +
        title(row.protocol) +
        hint('Отдельный ключ и IP. Общий лимит подключений сохраняется.') + error(r.error) +
        button('Выдать доступ','issue37',{}, {primary:true}));
    } else {
      const mode = r.mode;
      const svg = fault()==='qr' ? null : global.MigaDesign.invitationQR.svg(r.config);
      body += panel(title(esc(r.name)) + hint(esc(row.protocol+' · '+route(row))) +
        grouped([['file','Файл'],['text','Текст'],['qr','QR']].map(([id,label])=>button(label,'format37',{value:id},{primary:id===mode,cls:'grow'})).join('')) +
        (mode==='qr' ? svg ? '<div class="access37-qr">'+svg+'</div>' : warning('Конфигурация не помещается в QR. Сохраните файл или скопируйте полный текст.') :
          (mode==='text' ? '<pre class="access37-code">'+esc(r.config)+'</pre>' : '') + button(mode==='file'?'Сохранить .conf':'Копировать текст','export37')) +
        (r.message ? hint(r.message) : '') + hint('Выдача однократная. После закрытия для восстановления понадобится перевыпуск.')) +
        panel(title('Keenetic') + hint('Импортируйте .conf в подключениях VPN совместимой версии KeeneticOS. В политике доступа выберите подключение и назначьте устройства. Правила MIGA не переносятся. Прямой выход при сбое зависит от политики роутера. При смене маршрута импортируйте новый .conf.'));
    }
    return screen('Роутер / AmneziaWG',row.name,r.config?'export':'router',body);
  }

  function read(token) {
    for (const c of A.state.cards) {
      const row = A.state.admins[c.id]?.clients.find(r=>r.token===token);
      if (row) return {token,name:c.name,host:row.entry?.address || c.address,key:c.identity?.publicKey || c.id,client:row.id,
        first:41000,last:41003,adminOneTime:row.one_time,disabled:!live(row),
        access37:{protocol:row.protocol,pinned:!!row.entry}};
    }
    return null;
  }
  function profile(p) {
    const access = p.access37;
    if (!access) return '';
    const message = clientError();
    return C.variantPanel('<div class="stack gap4 pad12">' + title('Протокол · ' + esc(access.protocol)) +
      hint('Для смены протокола импортируйте другое приглашение в этот профиль. Правила сохранятся.') +
      (A.ui.demo37 ? C.textbtn('Посмотреть назначения','mixed37') : '') +
      (message ? error(message) + button('Повторить','retryClient37') : '') + '</div>');
  }
  function clientError() {
    return ({
      offline:'Нет соединения. Повторите позже. Для другого маршрута получите и импортируйте новое приглашение.',
      expired:'Срок истёк. Обратитесь к администратору.',
      stale:'Доступ изменён. Заново выберите профиль.',
      damaged:'Данные приглашения повреждены. Доступ не изменён.',
      old:'Обновите MIGA. Эта версия не поддерживает приглашение.',
      denied:'Доступ запрещён. Обратитесь к администратору.',
      pause:'VPN временно приостановлен.',
      capacity:'Достигнут лимит подключений.',
      transit:'Нет свободных подключений. Повторите позже.'
    })[fault()];
  }
  ACT.retryClient37 = () => { A.ui.fault37=''; A.toast('Проверка завершена. Маршрут сохранён.'); };
  // Test controls simulate an outage on the target while other routes remain active.
  ACT.mixed37 = () => A.openModal({kind:'mixed37',stopped:fault()==='offline'});
  ACT.target37 = () => { A.ui.modal.stopped=!A.ui.modal.stopped; };
  ACT.rules37 = () => { A.closeModal(); ACT.openProfileRoutes({id:A.ui.serverDetailsId}); };
  MR.mixed37 = () => {
    const off = A.ui.modal.stopped;
    return C.dialog('Выборочный режим', [
      ['Telegram','Finland · MIGA'],['YouTube','Finland → NewYork · AmneziaWG 3.1'],
      ['Браузер','Germany · AmneziaWG 2.0'],['Остальное','Напрямую']
    ].map(([app,via],i)=>panel(title(app)+hint(via)+(i===1 && off ? error('Трафик заблокирован') : ''))).join('') +
      button(off ? 'Восстановить NewYork' : 'Остановить NewYork','target37') + button('Открыть правила','rules37'),
      C.textbtn('Закрыть','closeModal'));
  };
  ACT.maintenance37 = () => { admin().maintenance=true; admin().invitationEditor=true; };
  function maintenance(ad,d) {
    const paused = d.vpn.paused;
    return screen('Обслуживание',card().name,'services',
      panel(hint('Управление доступно даже при паузе VPN. Сторонние службы и настройки AmneziaWG сохранятся.') +
        button(paused?'Возобновить VPN':'Приостановить VPN','service37',{op:'pause'},{primary:true}) +
        button('Сменить порты','service37',{op:'ports'}) + button('Откат версии','service37',{op:'rollback'}) +
        button('Удаление MIGA','service37',{op:'remove'}) +
        (ad.serviceMessage ? hint(ad.serviceMessage) : '') + error(ad.error) +
        (issues[fault()] && fault()!=='pause' ? warning(issues[fault()])+button('Повторить проверку','retry37') : '')) +
      [1,2].map(n=>panel(title(protocols[n])+hint(ad.services?.[n] || (paused?'Пауза':'Работает')) +
        grouped(['Установить','Обновить','Проверить','Восстановить'].map((label,i)=>button(label,'service37',{op:'module',n,i})).join('')))).join(''));
  }
  ACT.service37 = ({op,n,i,confirmed}) => {
    const ad=admin(), d=data();
    ad.error=''; ad.serviceMessage='';
    if (op==='rollback') { ad.error='Откат остановлен. Прежняя версия не поддерживает выданные ограничения. Сохраните резервную копию и восстановите совместимую версию.'; return; }
    if (op==='module') {
      if (issues[fault()]) return;
      ad.services ??= {};
      ad.services[n] = ['Установлена','Обновлена','Проверена','Восстановлена'][i] + ' · miga'+n+' · UDP '+(n==='1'?51821:51831);
      return;
    }
    if (op==='pause' && d.vpn.paused) { d.vpn.paused=false; ACT.retry37(); ad.serviceMessage='VPN возобновлён для действующих доступов.'; return; }
    if (!confirmed) {
      const detail = {
        pause:['Приостановить VPN?', 'Собственные и транзитные сеансы завершатся. Управление сохранится.'],
        ports:['Сменить порты?', 'Если изменится внешний вход, импортируйте обновление и новый .conf на роутере.'],
        remove:['Удалить MIGA?', 'Будут удалены службы MIGA, выданные доступы и правила транзита. Сторонние подключения сохранятся.']
      };
      A.openModal({kind:'maintenance37',op,detail:detail[op]}); return;
    }
    if (fault()==='offline' && op==='remove') { ad.error='Очистка на Finland не подтверждена. Восстановите связь и повторите.'; return; }
    if (issues[fault()]) return;
    if (op==='ports') { ad.serviceMessage='Порты согласованы. Внешний вход сохранён.'; return; }
    d.vpn.paused=true;
    d.clients.forEach(stop);
    if (d.transit!=null) d.transit=0;
    if (op==='remove') {
      d.clients=[]; card().serviceActive=false; card().ready=false;
      ACT.adminInviteBack(); ACT.closeServerAdmin(); A.toast('MIGA удалена. Сторонние службы сохранены.');
    }
  };
  ACT.applyMaintenance37 = () => { const op=A.ui.modal.op; A.closeModal(); ACT.service37({op,confirmed:true}); };
  MR.maintenance37 = () => C.dialog(...A.ui.modal.detail,C.textbtn('Отмена','closeModal')+C.textbtn('Подтвердить','applyMaintenance37'));
  function open(view,condition='') {
    const api = global.MigaDesign.api, theme = clone(A.state.theme);
    api.setScenario('admin-server');
    A.state.theme = theme; A.ui.fault37 = condition; A.ui.design45=false;
    const c = card(), d = data(), mirror = view==='mirror';
    c.name = mirror ? 'Finland' : 'NewYork';
    c.address = mirror ? mirrors[0].address : '192.0.2.40';
    c.identity = {host:c.address,publicKey:'demo-'+c.name};
    const row = {id:'demo37',name:'Дом',role:'user',limit:3,sessions:2,one_time:false,token:'miga3:access-demo37',
      expires_at:condition==='expired'?nowSec()-86400:0,protocol:protocols[2],entry:mirrors[0],
      devices:[
        {name:'Телефон',active:true,down:'82 МБ',up:'14 МБ',last:'сейчас'},
        {name:'Ноутбук',active:true,down:'210 МБ',up:'32 МБ',last:'минуту назад'},
        {name:'Keenetic',external:true,active:false,down:'1,4 ГБ',up:'71 МБ',last:'вчера в 21:10'}
      ]};
    if(condition==='twins39') row.devices=['Windows','Windows','Android','Android'].map((name,i)=>({name,active:i<2}));
    row.devices.forEach((x,i)=>{x.device39=i+1; x.ip39='10.8.0.'+(11+i);});
    if (condition==='expired') { row.sessions=0; row.devices.forEach(x=>x.active=false); }
    if (mirror) {
      d.transit=/^transit39[013]$/.test(condition)?Number(condition.at(-1)):1;
      d.clients.push({...d.clients[1],name:'Семья',sessions:3,id:'family'});
      d.clients.unshift({id:'relay37',name:'Алексей',role:'user',limit:3,sessions:0,targetIp:'203.0.113.10',protocol:protocols[2]});
    } else d.clients.unshift(row);
    if(['admin','mirror','devices'].includes(view)){
      if(condition==='empty39' && view!=='devices') d.clients=[];
      if(condition==='pending39') Object.assign(d.clients[0],{pending39:true,sessions:0,devices:[]});
    }
    if (condition==='long') {
      for(let i=0;i<24;i++) d.clients.push({id:'long-'+i,name:'Семейное подключение №'+i+' · '+ 'Рабочее устройство '.repeat(4),role:'user',sessions:0,limit:1});
      d.clients.push({id:'client-5d8'});
      for(let i=1;i<=15;i++) row.devices.push({name:'Клиент №'+i+' · '+'Длинное имя '.repeat(5),external:true,active:false});
    }
    if (condition==='pause') d.vpn.paused=true;
    if(view==='retry41') {A.ui.adminScreen=false;c.retry41=true;}
    if(view==='awgPorts') admin().tab=4;
    else if (view==='maintenance') ACT.maintenance37();
    else if (view==='create') {
      ACT.adminNewInvite({});
      if (['none','old','offline','denied','lost','partial','management'].includes(condition))
        Object.assign(form(),{expanded:true,protocol:protocols[0],via:true,search:'',entry:null,days:'7'});
    } else if (view==='devices' || view==='router') {
      ACT.adminEditInvite({card:c.id,id:row.id});
      if (view==='router' && condition!=='key' && live(row)) {
        ACT.router37();
        if (['qr','file'].includes(condition)) { ACT.issue37(); if (condition==='qr') ACT.format37({value:'qr'}); }
      }
      if (condition==='key') admin().error='Закрытый ключ Keenetic больше недоступен. Выберите «Перевыпустить» у устройства.';
      if (condition==='partial') { row.disabled=true; stop(row); admin().error='NewYork заблокировал доступ. Отзыв на Finland не подтверждён. Повторите проверку.'; }
    } else if (['profile','pinned','import','mixed'].includes(view)) {
      api.goPage('servers');
      A.ui.demo37 = row.token; A.clipboard=row.token;
      if (view==='import' && condition!=='dependencies') ACT.addConnection();
      else {
        const pinned = view==='pinned' || view==='mixed';
        const direct = {...row,id:'direct37',entry:null,protocol:protocols[0],devices:[],sessions:0,token:'miga3:access-direct37'};
        d.clients.push(direct);
        for (const s of [A.state.savedSettings,A.state.settings]) {
          const p=s.profiles.find(x=>x.id===M.model.P.nl);
          const inv = read(pinned ? row.token : direct.token);
          Object.assign(p,{name:inv.name,address:inv.host,firstPort:inv.first,lastPort:inv.last,access37:inv.access37,
            accessKey:inv.key,accessClient:inv.client,mockInvitation:inv.token});
        }
        ACT.openServerDetails({id:M.model.P.nl});
        if (view==='mixed') ACT.mixed37();
        if (condition==='dependencies') ACT.editInvitation({id:M.model.P.nl});
      }
    }
    M.render();
    if(view==='awgPorts') document.querySelector('[data-awg-ports]')?.scrollIntoView({block:'nearest'});
    if (view==='devices' && (!condition || ['stats','long'].includes(condition))) {
      const target=document.querySelector('[data-devices37]'), scroll=target?.closest('.scroll');
      if (scroll) scroll.scrollTop=target.getBoundingClientRect().top-scroll.getBoundingClientRect().top-16;
    }
  }
  function start45(condition,theme) {
    removal?.dispose();
    global.MigaDesign.api.setTheme(theme.toUpperCase());
    removal=D.create(entry=>{
      if (!A.ui.design45) return;
      const origin=A.state.cards.find(c=>A.state.admins[c.id]?.design45);
      if (!origin) return;
      const d=A.state.admins[origin.id], ad=A.ensureAdmin(origin.id);
      if (entry.closed) {
        const row=d.clients.find(x=>x.id===entry.id);
        if (row) d.sessions=d.sessions.filter(s=>s.client_id!==row.id);
        d.clients=d.clients.filter(x=>x.id!==entry.id);
        if (ad.selectedId===entry.id) { ad.invitationEditor=false; ad.selectedId=null; ad.error=''; }
      }
      M.render();
    },condition);
    restart45();
  }
  function start42(condition,theme='dark',view='list') {
    clearTimeout(A.ui.transit42?.timer);
    global.MigaDesign.api.setTheme(theme.toUpperCase());
    open('admin');
    A.ui.transit42=T.create(condition);
    const d=data(), row=d.clients[0];
    Object.assign(row,{name:'Рабочий ноутбук',transit42:{mode:'auto',revision:3}});
    d.clients.splice(1,0,{...row,id:'legacy42',token:'miga3:access-legacy42',transit42:undefined,
      name:'Домашний Keenetic · резервная точка для загородного дома',sessions:0,devices:[]});
    if(view==='create') ACT.adminNewInvite({cardId:card().id});
    if(view==='details') {
      ACT.adminEditInvite({card:card().id,id:row.id});
      ACT.details42();
    }
    M.render();
  }
  function change42(value) {
    const transit=A.ui.transit42;
    transit?.set(value,()=>{if(A.ui.transit42===transit) M.render();});
  }
  ACT.details42 = () => { admin().details42=true; };
  ACT.retry42 = () => {
    form().transit42Retry=true;
    ACT.adminSaveInvite({cardId:card().id});
  };
  document.addEventListener('change',e=>{
    if(e.target.dataset.testid!=='transit42-mode'||!A.ui.transit42) return;
    form().transit42Mode=e.target.value;
    delete form().transit42Operation;
    M.render();
  });
  function restart45() {
    open('admin');
    A.ui.design45=true;
    const d=data();
    d.settings.max_sessions=64;
    d.design45=true;
    d.clients=D.fixtures.filter(x=>!removal.closed(String(x.id))).map(x=>{
      const id=String(x.id);
      return {id,name:x.name,role:'user',limit:x.limit,sessions:x.sessions||0,protocol:protocols[x.protocol||0],
        entry:x.mirror?mirrors[0]:null,expires_at:x.state==='expired'?nowSec()-86400:0,
        disabled:['disabled','revoked'].includes(x.state),revoked45:x.state==='revoked',
        pending39:x.state==='unfinished',stalled45:x.state==='stalled'};
    });
    d.sessions=d.clients.flatMap(r=>Array.from({length:r.sessions},(_,index)=>({
      client_id:r.id,id:r.id+'-'+index,protocol:r.protocol,state:'active'
    })));
    M.render();
  }
  function setFault(value) {
    if(A.ui.adminScreen&&data()?.stats41) return stats41(value);
    A.ui.fault37 = value;
    if(A.ui.adminScreen&&data()?.transit!=null&&/^transit39[013]$/.test(value)) data().transit=Number(value.at(-1));
    if(!value&&A.ui.adminScreen&&data()?.queue39?.length) admin().notice39=R.sync(data());
    if(!value&&A.ui.adminScreen&&admin().progress39&&!admin().progress39.renew&&!A.ui.modal) ACT.resume37();
    if (A.ui.adminScreen) {
      const ad = admin();
      ad.error = '';
      if (ad.router) { ad.router.error=''; ad.router.message=''; }
      if (ad.form?.via && ['none','old','denied'].includes(value)) ad.form.entry=null;
    }
    if (A.ui.modal?.kind==='mixed37') A.ui.modal.stopped=value==='offline';
    M.render();
  }
  function stats41(value) {
    const d=data(), row=d.clients[0], count=value==='zero41'?0:value==='two41'?2:1;
    A.ui.fault37=value==='old'?'stats':value;
    d.stats41=true;
    if(!row.targetIp) {
      row.protocol=value==='direct20'?protocols[1]:protocols[2];
      row.entry=value==='direct20'?null:mirrors[0];
    }
    row.limit=5;
    row.common41=value==='common41';
    row.sessions=row.targetIp?0:count;
    row.devices?.forEach((x,i)=>x.active=i<count);
    d.transit=row.targetIp?count:0;
    d.clients=[row];
    if(value==='mixed41') d.clients.push({id:'work41',name:'Работа',sessions:1,limit:3,protocol:'MIGA'});
    d.sessions=Array.from({length:count},(_,i)=>({client_id:row.id,id:104+i,protocol:row.protocol+(row.targetIp?' · Транзит':' · Собственный'),state:'active'}));
    if(value==='mixed41') d.sessions.push({client_id:'work41',id:106,protocol:'MIGA',state:'active'});
    M.render();
  }
  function restore41(){card().retry41=false;M.render();A.toast('Управление восстановлено');}
  global.miga37 = {start42,condition42:change42,start45,restart45,condition45(value){if(A.ui.design45) removal.condition(value);},stats41,restore41,open,setFault,bindIssuePicker,read,summary,editor,save,profile,issued,clientError,fault,stop};
})(window);
