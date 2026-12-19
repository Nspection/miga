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
