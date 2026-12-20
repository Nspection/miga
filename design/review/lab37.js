// The controls belong to the design viewer, outside both applications.
(() => {
  const get = name => document.getElementById(name + '37');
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
    if (android) {
      phone.MigaDesign.api.setTheme(theme.toUpperCase());
      phone.miga37.open(view, fault);
    } else {
      window.access37.start(view, fault, theme);
    }
    started.add(platform());
    refresh();
  };
  get('exit').onclick = () => location.reload();
})();
