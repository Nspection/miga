(() => {
  const byId = (id) => document.getElementById(id);
  const cond = byId('condition26');
  const cached = byId('cached26');
  const status = byId('status26');
  if (!cond || !cached) return;

  function ensureMiga26() {
    const api = window.MigaDesign && window.MigaDesign.win1412;
    if (!api) return null;
    if (api.getPlatform() !== 'windows') api.setPlatform('windows');
    if (!api.getState() || api.getState().scenarioId !== 'miga26-update-block-dark') {
      api.loadScenario('miga26-update-block-dark');
    }
    return api;
  }

  function applyCondition(api) {
    const s = api.getState();
    const P = window.MigaDesign.win1412settings;
    const S = window.MigaDesign.win1412servers;
    const O = window.MigaDesign.win1412adminoperations;
    const R = window.MigaDesign.win1412routing;
    const u = s.preferences.updates;
    const prevCache = !!cached.checked;
    P.resolveAllBlockers(s);
    u.cachedMsi = prevCache;
    const ny = (s.serversAdmin && s.serversAdmin.records || []).find((r) => r.id === 'vps-newyork') || (s.serversAdmin && s.serversAdmin.records && s.serversAdmin.records[0]);
    const val = cond.value;
    if (val === 'vps-busy' && ny) {
      ny.busy = true;
      ny.activeOperationLabel = 'обновление службы MIGA';
      status.textContent = 'Активна блокировка: операция на NewYork.';
    } else if (val === 'vps-dirty' && ny) {
      ny.draftName = 'NewYork-eu';
      ny.cardDirty = true;
      status.textContent = 'Активна блокировка: несохранённые правки в карточке NewYork.';
    } else if (val === 'vps-ssh-password' && ny) {
      ny.sshPasswordEditing = true;
      status.textContent = 'Активна блокировка: незавершённая замена пароля SSH на NewYork.';
    } else if (val === 'vps-pending' && ny && O) {
      O.addPending(ny, { scope: 'server', operation: 'restart', checkResult: 'confirmed', initiator: 'ssh' });
      status.textContent = 'Активна блокировка: неподтверждённый исход операции на NewYork.';
    } else if (val === 'vpn-dirty' && s.routes && s.routes.lists && s.routes.lists[0]) {
      R.handleChange(s, { dataset: { change: '1412-rt-enabled', id: s.routes.lists[0].id }, checked: !s.routes.lists[0].enabled });
      status.textContent = 'Активна блокировка: несохранённые изменения конфигурации VPN.';
    } else if (val === 'second-session') {
      u.standBlock = 'second-session';
      status.textContent = 'Активна блокировка: MIGA открыта в другом сеансе Windows.';
    } else if (val === 'low-space') {
      u.standBlock = 'low-space';
      status.textContent = 'Активна блокировка: нехватка места на диске.';
    } else if (val === 'uac-cancel') {
      u.standUacCancel = true;
      status.textContent = 'Смоделирована отмена UAC при следующем запуске установки.';
    } else if (val === 'after-download') {
      u.standBlockAfterDownload = true;
      status.textContent = 'Смоделирована блокировка перед msiexec сразу после скачивания/проверки.';
    } else {
      status.textContent = u.cachedMsi ? 'Блокировок нет · MSI 1.4.16 уже в кэше.' : 'Блокировок нет · можно обновлять до 1.4.16.';
    }
    if (S && S.syncServerContext) S.syncServerContext(s);
    P.syncLiveBlock(s);
    api.render();
  }

  byId('open26').onclick = () => {
    const api = window.MigaDesign && window.MigaDesign.win1412;
    if (!api) return;
    api.setPlatform('windows');
    api.loadScenario('miga26-update-block-dark');
    applyCondition(api);
  };

  byId('openUpdate26').onclick = () => {
    const api = ensureMiga26();
    if (!api) return;
    const s = api.getState();
    window.MigaDesign.win1412settings.handleAction(s, '1412-pref-updates-open');
    api.render();
  };

  byId('openVps26').onclick = () => {
    const api = ensureMiga26();
    if (!api) return;
    const s = api.getState();
    s.preferences.updates.dialog = null;
    s.section = 'servers';
    s.serversTab = 'admin';
    s.adminView = 'card';
    s.serversAdmin.draft = null;
    s.serversAdmin.selectedId = 'vps-newyork';
    window.MigaDesign.win1412servers.syncServerContext(s);
    api.render();
  };

  byId('resolve26').onclick = () => {
    const api = ensureMiga26();
    if (!api) return;
    const s = api.getState();
    const prevCache = s.preferences.updates.cachedMsi;
    window.MigaDesign.win1412settings.resolveAllBlockers(s);
    s.preferences.updates.cachedMsi = prevCache;
    cond.value = '';
    status.textContent = prevCache
      ? 'Причина устранена без перезапуска · кэш MSI 1.4.16 сохранён.'
      : 'Причина устранена без перезапуска · можно нажать «Обновить до 1.4.16».';
    api.render();
  };

  cond.onchange = () => {
    const api = ensureMiga26();
    if (api) applyCondition(api);
  };

  cached.onchange = () => {
    const api = ensureMiga26();
    if (!api) return;
    const s = api.getState();
    s.preferences.updates.cachedMsi = !!cached.checked;
    status.textContent = cached.checked ? 'MSI 1.4.16 отмечен как уже скачанный в кэше.' : 'MSI 1.4.16 не в кэше (потребуется загрузка).';
    api.render();
  };
})();
