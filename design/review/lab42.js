// Viewer only. Switching conditions keeps the current simulated operation alive.
(() => {
  const el = id => document.getElementById(id + '42');
  const phone = () => el('android').getAttribute('aria-pressed') === 'true';
  const api = () => phone() ? document.querySelector('[data-testid=android-frame]').contentWindow.miga37 : window.access37;
  const active = () => document.body.classList.contains('focus42');
  const select = android => {
    el('android').setAttribute('aria-pressed', String(android));
    el('windows').setAttribute('aria-pressed', String(!android));
  };
  function show() {
    document.getElementById(phone() ? 'platformAndroid' : 'platformWindows').click();
    if (!api()?.start42) {
      el('status').textContent = 'Идёт загрузка макета. Нажмите «Открыть» ещё раз.';
      return;
    }
    document.body.classList.add('focus42');
    el('open').textContent = 'Начать заново';
    el('status').textContent = '';
    api().start42(el('condition').value, el('theme').value, el('view').value);
    window.scrollTo(0, 0);
  }
  function open() {
    const hash = phone() ? '#miga42-android' : '#miga42';
    if (location.hash !== hash) location.hash = hash;
    else show();
  }
  for (const id of ['windows','android']) el(id).onclick = () => {
    if (active() && phone() === (id === 'android')) return;
    select(id === 'android');
    open();
  };
  el('open').onclick = open;
  el('view').onchange = el('theme').onchange = open;
  el('condition').onchange = () => {
    if (active()) api().condition42(el('condition').value);
    else open();
  };
  function route() {
    const hash = location.hash.toLowerCase();
    if (hash === '#miga42' || hash === '#miga42-android') {
      select(hash.endsWith('-android'));
      show();
    } else if (active()) location.reload();
    else if (!hash && /miga-42\.html$/i.test(location.pathname)) open();
  }
  window.addEventListener('load',route,{once:true});
  window.addEventListener('hashchange',route);
})();
