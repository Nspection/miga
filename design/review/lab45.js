(() => {
  const byId = id => document.getElementById(id);
  const condition = byId('condition45'), theme = byId('theme37');
  const platform = () => byId('platformAndroid').getAttribute('aria-selected') === 'true' ? 'android' : 'windows';
  const api = () => platform()==='android' ? document.querySelector('[data-testid=android-frame]').contentWindow.miga37 : window.access37;
  const active = new Set();
  function refresh() {
    byId('restart45').disabled = !active.has(platform());
  }
  byId('open45').onclick = () => {
    const current = api();
    if (!current) return;
    current.start45(condition.value,theme.value);
    active.add(platform());
    refresh();
  };
  byId('restart45').onclick = () => api()?.restart45();
  condition.onchange = () => {
    if (active.has(platform())) api()?.condition45(condition.value);
  };
  document.querySelectorAll('.platform-switch button').forEach(button=>button.addEventListener('click',refresh));
  function openFromHash() {
    const hash=location.hash.toLowerCase();
    if (!['#miga45','#miga45-android'].includes(hash)) return;
    byId(hash==='#miga45-android'?'platformAndroid':'platformWindows').click();
    byId('open45').click();
  }
  window.addEventListener('load',openFromHash,{once:true});
  window.addEventListener('hashchange',openFromHash);
})();
