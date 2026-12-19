(() => {
  const byId = id => document.getElementById(id + '30');
  const current = () => MigaDesign.win1412.getPlatform() === 'android'
    ? document.querySelector('#androidRecheckPanel iframe').contentWindow.device30 : window.device30;
  function show() {
    const demo = current();
    byId('restart').disabled = byId('end').disabled = !demo?.active;
    byId('result').textContent = demo?.active ? demo.stats() :
      'Выберите условия и нажмите «Открыть заново». Данные каждой платформы независимы.';
  }
  byId('start').onclick = () => current()?.start(byId('access').value, byId('profiles').value, byId('failure').value, show);
  byId('restart').onclick = () => current().restart();
  byId('end').onclick = () => current().stop();
  document.querySelectorAll('.platform-switch button').forEach(b => b.addEventListener('click', show));
  document.getElementById('scenarioSelect').addEventListener('change', () => {
    if (window.device30.active) window.device30.stop();
  }, true);
})();
