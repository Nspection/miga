// The controls belong to the design viewer, outside both applications.
(() => {
  const get = name => document.getElementById(name + '37');
  for (const [key,label] of Object.entries({
    transit390:'Транзит · 0', transit391:'Транзит · 1', transit393:'Транзит · 3',
    twins39:'Одноимённые устройства', wait39:'Долгая автопроверка', peer39:'Второй сервер недоступен', pending39:'Незавершённая выдача', lost39:'Нет ответа после выдачи',
    failed39:'Сбой после резерва', erased39:'Одноразовый ключ утерян', cert39:'Ошибка сертификата', clock39:'Расходятся часы',
    changed39:'Сменился ключ сервера', missing39:'Нет списка устройств', page39:'Список неполный',
    settings39:'Нет настроек', empty39:'Пустой список', self39:'Текущий канал управления', refresh39:'Сбой обновления списка'
  })) get('fault').add(new Option(label,key));
  const started = new Set();
  const platform = () => document.getElementById('platformAndroid').getAttribute('aria-selected') === 'true' ? 'android' : 'windows';
  const desktopViews = [
    ['Общее зеркало · приглашение и SSH','common'],['Закреплённое зеркало и SSH','backup'],['Зеркало владельца','backupOwner'],
    ['Только SSH','sshOnly'],['Только приглашение','inviteOnly'],['Закреплённое зеркало · админ','fixedOnly']
  ].map(([title,id])=>new Option(title+' · Windows',id));
  desktopViews.forEach(option=>get('view').add(option));
  function refresh() {
    for (const option of desktopViews) {
      option.hidden=platform()!=='windows';
      if(option.hidden&&option.selected) get('view').value='admin';
    }
    get('restart').hidden = platform() !== 'windows' || !started.has('windows');
    get('exit').hidden = !started.size;
    get('status').textContent = started.has(platform()) ? 'Тестовые данные · без подключения к VPS' : '';
  }
  document.querySelectorAll('.platform-switch button').forEach(b => b.addEventListener('click',refresh));
  get('restart').onclick = () => window.access37.restart();
  get('fault').onchange = () => {
    if (!started.has(platform())) return;
    if (flow41.change(platform()==="android",get("fault").value)) return;
    const api = platform() === 'android' ? document.querySelector('[data-testid=android-frame]').contentWindow.miga37 : window.access37;
    api.setFault(get('fault').value);
  };
  get('open').onclick = () => {
    const android = document.getElementById('platformAndroid').getAttribute('aria-selected') === 'true';
    const view = get('view').value, fault = get('fault').value, theme = get('theme').value;
    const phone = document.querySelector('[data-testid=android-frame]').contentWindow;
    if (android ? !phone.miga37 : !window.access37) {
      get('status').textContent = 'Дождитесь загрузки макета и повторите.';
      return;
    }
    const preview = view in flow41.views;
    const base = view==="retry41" ? view : preview ? (view==="mirror41"?"mirror":"admin") : view;
    if (android) {
      phone.MigaDesign.api.setTheme(theme.toUpperCase());
      phone.miga37.open(base, preview?"":fault);
    } else {
      window.access37.start(base, preview?"":fault, theme);
    }
    if(preview) flow41.start(android,view,fault,theme);
    started.add(platform());
    refresh();
  };
  get('exit').onclick = () => location.reload();
})();
