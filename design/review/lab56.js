(() => {
  const lab = document.querySelector('#lab56');
  const official = 'https://45.90.16.221';
  const results = {
    github: 'Обновление на GitHub',
    site: 'Обновление на сайте',
    fallback: 'Файл GitHub недоступен · тот же файл на сайте',
    'fallback-mismatch': 'Файл GitHub недоступен · на сайте другой пакет',
    none: 'Обновлений нет',
    partial: 'GitHub недоступен · на сайте обновлений нет',
    unavailable: 'Источники недоступны',
    trust: 'Ошибка доверия к источнику'
  };
  const steps = ['Адрес сайта', 'Защищённое соединение HTTPS', 'Манифест обновления', 'Подпись манифеста', 'Версия и совместимость'];
  const hint = 'Только адрес сайта: без пути, параметров и пароля. Если порт не указан, используется 443.';
  const startState = () => ({site: official, choice: new Map(), state: 'idle', message: '', details: [], offer: '', loaded: '', timer: 0, checked: false, closed: false});
  let platforms, platform, config, editor, previousTitle;
  const android = () => platform === 'android';
  const current = () => platforms[platform];
  const enabled = () => current().choice.get(current().site) ?? current().site === official;
  const escape = value => String(value).replace(/[&<>"']/g, char => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;', "'":'&#39;'}[char]));
  const button = (action, label, extra = '') => '<button type="button" data-miga56-' + action + ' ' + extra + '>' + label + '</button>';
  const now = () => new Intl.DateTimeFormat('ru', {hour:'2-digit',minute:'2-digit'}).format(new Date());
  const select = (name, title, choices) => '<label>' + title + '<select data-miga56-' + name + '>' + Object.entries(choices).map(([value, label]) =>
    '<option value="' + value + '">' + label + '</option>').join('') + '</select></label>';
  function open() {
    const match = /^#miga56(?:-android)?$/.test(location.hash);
    if (!match) {
      if (platforms) {
        Object.values(platforms).forEach(model => clearTimeout(model.timer));
        platforms = null;
        editor = null;
        document.body.classList.remove('focus56');
        document.title = previousTitle;
        lab.innerHTML = '<a href="#miga56">MIGA-56 · Источники обновлений</a>';
      } else if (!location.hash && document.body.hasAttribute('data-demo56')) {
        location.replace('#miga56');
      }
      return;
    }
    if (!platforms) {
      previousTitle = document.title;
      document.title = 'MIGA-56 · Источники обновлений';
      platforms = {windows: startState(), android: startState()};
      config = {outcome: 'github', theme: 'light', width: '390'};
      document.body.classList.add('focus56');
      lab.innerHTML = '<div class="m56-controls"><header><strong>Источники обновлений</strong><small>MIGA-56 · Интерактивный макет</small><a href="#all">Все макеты</a></header>' +
        '<div class="m56-options"><div role="group" aria-label="Платформа">' +
        '<button type="button" data-miga56-platform="windows">Windows</button><button type="button" data-miga56-platform="android">Android</button></div>' +
        select('outcome', 'Сценарий', results) + select('theme', 'Тема', {light:'Светлая',dark:'Тёмная'}) +
        select('width', 'Ширина Android', {'390':'390 пкс','360':'360 пкс','320':'320 пкс'}) +
        button('restart', 'Перезапустить макет') + '</div></div><div class="m56-stage"></div>';
    }
    platform = location.hash.endsWith('-android') ? 'android' : 'windows';
    editor = null;
    render();
  }
  function render() {
    if (!platforms) return;
    const model = current();
    const phone = android();
    for (const tab of lab.querySelectorAll('[data-miga56-platform]')) tab.setAttribute('aria-pressed', tab.dataset.miga56Platform === platform);
    for (const name of ['outcome','theme','width']) lab.querySelector('[data-miga56-' + name + ']').value = config[name];
    lab.querySelector('[data-miga56-width]').parentElement.hidden = !phone;
    const stage = lab.querySelector('.m56-stage');
    const previousScroll = stage.querySelector('.m56-content')?.scrollTop;
    const previousFocus = document.activeElement;
    const identifier = previousFocus?.closest('.m56-stage') && [...previousFocus.attributes].find(attr => attr.name.startsWith('data-miga56-'))?.name;
    stage.innerHTML = '<div class="m56-shell ' + (phone ? 'm56-phone' : 'w1412-app m56-window') +
      '" data-theme="' + config.theme + '" data-miga56-screen="' + platform + '" style="--phone-width:' + config.width + 'px">' +
      (phone ? '<div class="m56-system"><span>9:41</span><span aria-hidden="true">▴ ▰</span></div>' : '') +
      (model.closed ? closedView() : phone && editor?.type === 'site' ? phoneEditor() : updateView(model, phone)) +
      (editor && !(phone && editor.type === 'site') ? dialogView() : '') +
      (phone ? '<div class="m56-gesture" aria-hidden="true"></div>' : '') + '</div>';
    const scroll = stage.querySelector('.m56-content');
    if (scroll && previousScroll) scroll.scrollTop = previousScroll;
    if (identifier) stage.querySelector('[' + identifier + ']')?.focus({preventScroll:true});
  }
  function title(text, back, close = 'close') {
    return '<div class="m56-title">' +
      (back ? button(close, '‹', 'aria-label="Назад"') : '') + '<span>' + text + '</span>' +
      (android() ? '' : button(close, '×', 'aria-label="Закрыть"')) + '</div>';
  }
  function closedView() {
    return title(android() ? 'Настройки' : 'MIGA Agent', false) +
      '<div class="m56-content">' + button('reopen', android() ? 'Обновления' : 'Версия и обновления', 'class="m56-row"') + '</div>';
  }
  function updateView(model, phone) {
    const busy = ['checking','downloading'].includes(model.state);
    const failed = ['partial','unavailable','trust','failed'].includes(model.state);
    const isOfficial = model.site === official;
    const version = phone ? '1.4.20-qa' : '1.4.20';
    const action = button('check', phone ? 'Проверить сейчас<small>Установлена версия ' + version + '</small>' : 'Проверить сейчас',
      (phone ? 'class="m56-row"' : 'class="m56-check"') + (busy ? ' disabled' : ''));
    const edit = button('edit', phone ? 'Изменить источник…<small>Проверить адрес и сохранить</small>' : 'Изменить…', phone ? 'class="m56-row"' : '');
    const reset = isOfficial ? '' : button('default-site', 'Вернуть по умолчанию' + (phone ? '<small>Сайт обновлений</small>' : ''), phone ? 'class="m56-row"' : '');
    const status = '<div data-miga56-status data-state="' + model.state + '" aria-live="polite" class="m56-status' + (failed ? ' m56-failed' : '') + '">' +
      (model.message ? '<p>' + escape(model.message) + '</p>' : '') +
      model.details.map(detail => '<small>' + escape(detail) + '</small>').join('') + '</div>';
    const sourceCard = '<section class="m56-card"><h2>Источник обновлений</h2><p class="m56-source-name">' +
      (isOfficial ? 'Сайт обновлений' : 'Сайт владельца: ' + escape(new URL(model.site).host)) + '</p>' +
      '<small>' + escape(model.site) + '/update/qa/v2/manifest.json</small><small>Канал QA (из сборки приложения)</small>' +
      '<small class="m56-kind">' + (isOfficial ? 'Источник по умолчанию.' : 'Источник выбран вручную.') + '</small>' +
      '<div class="m56-policy"><label><input type="checkbox" data-miga56-toggle aria-describedby="m56-policy-help m56-repository"' +
      (enabled() ? ' checked' : '') + '>Сначала проверять обновления на GitHub</label>' +
      '<small id="m56-policy-help">Снимите галочку, чтобы получать обновления только с выбранного сайта.</small><small id="m56-repository">Репозиторий: Nspection/miga</small></div>' +
      '<small class="m56-lastcheck">' + (model.checked ? 'Проверено сегодня в ' + model.checked : 'Проверка ещё не выполнялась') + '</small>' +
      status + '<small class="m56-daily">MIGA проверяет обновления при запуске и раз в сутки, пока ' +
      (phone ? 'приложение открыто. Скачивание — только' : 'открыта. Скачивание начинается только') + ' после вашего согласия.</small>' +
      '<div class="m56-source-actions"><div>' + edit + reset + '</div>' + (phone ? '' : action) + '</div></section>';
    const offer = model.offer ? '<div class="m56-offer"><h3>Доступна версия 1.4.21</h3><small>' +
      (phone ? 'APK · 28,4 МБ' : 'Полный установщик · 42,8 МБ') + '</small><p data-miga56-found>Найдено ' +
      (model.offer === 'github' ? 'на GitHub' : 'на выбранном сайте') + '</p>' +
      (model.loaded ? '<p data-miga56-loaded>Файл скачан ' + (model.loaded === 'github' ? 'с GitHub' : 'с выбранного сайта') + '.</p>' : '') +
      (model.state === 'available' ? '<div class="m56-actions">' + (!phone ? button('details','Подробнее') : '') +
       button('download', phone ? 'Обновить до 1.4.21' : 'Обновить', 'class="m56-primary"') + '</div>' : '') + '</div>' : '';
    const progress = busy ? '<div class="m56-progress"><progress aria-label="' + (model.state === 'checking' ? 'Проверка обновлений' : 'Загрузка обновления') + '"></progress>' +
      button('cancel-work', model.state === 'checking' ? 'Отменить проверку' : 'Отменить загрузку') + '</div>' : '';
    const retry = failed || model.state === 'cancelled' ? '<div class="m56-actions">' + button('retry', 'Проверить снова') + '</div>' : '';
    const content = phone ? sourceCard + '<section class="m56-card"><h2>Обновления</h2>' + action + offer + progress + retry + '</section>' :
      '<h1>Версия и обновления</h1><p class="m56-version">Установлена версия ' + version + '</p><small class="m56-build">Сборка приложения ' + version + '.0</small>' +
      sourceCard + (offer ? '<section class="m56-card">' + offer + '</section>' : '') + progress + retry;
    return '<div ' + (editor ? 'inert ' : '') + 'class="m56-page">' + title(phone ? 'Обновления' : 'Версия и обновления', phone) +
      '<div class="m56-content">' + content + '</div>' +
      (phone ? '' : '<footer>' + button('close-footer','Закрыть') + '</footer>') + '</div>';
  }
  function editorBody() {
    return '<p>Введите адрес сайта с обновлениями MIGA. MIGA проверит HTTPS, подпись и версию, прежде чем сохранить источник.</p>' +
      '<label class="m56-field">Адрес сайта<input type="text" inputmode="url" autocapitalize="off" autocomplete="off" spellcheck="false" maxlength="320" ' +
      'aria-describedby="m56-site-hint m56-site-result" data-miga56-site value="' + escape(editor.draft) + '"' + (editor.running ? ' disabled' : '') + '></label>' +
      '<small id="m56-site-hint">' + hint + '</small><h3>Проверка источника</h3>' +
      '<ul class="m56-steps">' + steps.map(step => '<li>' + (editor.valid ? '✓' : '○') + ' ' + step + '</li>').join('') + '</ul>' +
      '<p data-miga56-validation id="m56-site-result" aria-live="polite" class="' + (editor.error ? 'm56-failed' : '') + '">' +
      escape(editor.error || (editor.running ? 'Проверяем источник…' : editor.valid ? 'Источник проверен. Можно сохранить.' : 'Проверка ещё не выполнялась.')) + '</p>';
  }
  function editorFooter() {
    return button('validate','Проверить',editor.running ? 'disabled' : '') +
      button('save','Сохранить',editor.valid ? 'class="m56-primary"' : 'disabled class="m56-primary"') + button('cancel','Отмена');
  }
  function phoneEditor() {
    return '<div class="m56-page">' + title('Изменить источник обновлений', true, 'cancel') +
      '<div class="m56-content"><section class="m56-card m56-editor">' + editorBody() +
      '<div class="m56-actions">' + editorFooter() + '</div></section></div></div>';
  }
  function dialogView() {
    const isSite = editor.type === 'site';
    let heading, content, actions;
    if (isSite) {
      heading = 'Изменить источник обновлений'; content = editorBody(); actions = editorFooter();
    } else if (editor.type === 'reset') {
      heading = 'Вернуть источник по умолчанию?';
      content = '<p>Для проверки обновлений снова будет использоваться «Сайт обновлений». Выбор сохранится после перезапуска.</p>';
      actions = button('cancel','Отмена') + button('confirm-default','Вернуть','class="m56-primary"');
    } else if (editor.type === 'details') {
      heading = 'Сведения об обновлении';
      content = '<p>Версия 1.4.21. Канал QA.</p><p>Найдено ' + (current().offer === 'github' ? 'на GitHub' : 'на выбранном сайте') + '.</p>';
      actions = button('cancel','Закрыть');
    } else {
      heading = 'Обновить MIGA до 1.4.21?';
      content = '<p>Файл ' + (android() ? '28,4' : '42,8') + ' МБ. MIGA может закрыться на время установки.</p>' +
        '<p>Настройки, правила и списки сохранятся.</p>';
      actions = button('cancel','Отмена') + button('confirm-download','Скачать и установить','class="m56-primary"');
    }
    return '<div class="m56-overlay"><section role="dialog" aria-modal="true" aria-labelledby="m56-dialog-title" class="m56-dialog' +
      (isSite ? ' m56-editor' : '') + '"><h2 id="m56-dialog-title">' + heading + '</h2><div class="m56-dialog-body">' +
      content + '</div><footer>' + actions + '</footer></section></div>';
  }
  function showEditor(type) {
    editor = {type, draft: '', valid: '', error: '', running: false};
    render();
    lab.querySelector(type === 'site' ? '[data-miga56-site]' : '[data-miga56-cancel]')?.focus();
  }
  function dismiss() {
    const type = editor?.type;
    editor = null;
    render();
    const action = {site:'edit',reset:'default-site',details:'details',confirm:'download'}[type];
    if (action) lab.querySelector('[data-miga56-' + action + ']')?.focus();
  }
  function origin(value) {
    const draft = value.trim();
    if (!draft) throw new Error('Введите адрес сайта.');
    const address = /^[a-z][a-z0-9+.-]*:\/\//i.test(draft) ? draft : 'https://' + draft;
    const url = URL.parse(address);
    if (!url || url.protocol !== 'https:' || !/^https:\/\/[^/?#\\\s]+\/?$/i.test(address) || url.username || url.password) throw new Error('Введите адрес HTTPS без пути, параметров и пароля.');
    return url.origin;
  }
  function validate() {
    if (editor.running) return;
    const draft = editor;
    let address;
    try {
      address = origin(draft.draft);
      if (address === current().site) throw new Error('Этот сайт уже выбран.');
      if (address === official) throw new Error('Чтобы выбрать штатный сайт, нажмите «Вернуть по умолчанию».');
    } catch (error) {
      draft.error = error.message;
      render();
      lab.querySelector('[data-miga56-site]')?.focus();
      return;
    }
    draft.running = true;
    draft.error = '';
    render();
    setTimeout(() => {
      if (editor !== draft) return;
      draft.running = false;
      draft.valid = address;
      render();
      lab.querySelector('[data-miga56-save]')?.focus();
    }, 450);
  }
  function update(model, state, message, details = []) {
    Object.assign(model,{state,message,details});
    if (platforms && current() === model) render();
  }
  function stop(model) {
    clearTimeout(model.timer);
    model.offer = '';
    model.loaded = '';
  }
  function changeSite(site) {
    const model = current();
    stop(model);
    model.site = site;
    model.checked = false;
    editor = null;
    update(model, 'idle', '');
    lab.querySelector('[data-miga56-toggle]')?.focus();
  }
  function check() {
    const model = current();
    const useGitHub = enabled();
    const scenario = config.outcome;
    const offerThere = ['github','fallback','fallback-mismatch'].includes(scenario);
    stop(model);
    function finish(state, message, details) {
      model.checked = now();
      update(model, state, message, details);
    }
    function site() {
      const githubDetail = !useGitHub ? [] : [scenario === 'partial' || scenario === 'unavailable' ? 'GitHub: недоступен.' : 'GitHub: подходящих обновлений нет.'];
      update(model, 'checking','Проверяем выбранный сайт…',githubDetail);
      model.timer = setTimeout(() => {
        if (scenario === 'unavailable') return finish('unavailable','Не удалось проверить обновления.', [...githubDetail,'Выбранный сайт: недоступен.']);
        if (scenario === 'trust') return finish('trust','Не удалось подтвердить подпись обновления.', ['Выбранный сайт: проверка доверия не пройдена.']);
        if (useGitHub && scenario === 'partial') return finish('partial','Проверка завершена частично.', [...githubDetail,'Выбранный сайт: обновлений нет.']);
        if (scenario !== 'site') return finish('none','Обновлений нет.', [...githubDetail,'Выбранный сайт: обновлений нет.']);
        model.offer = 'site';
        finish('available','Доступна версия 1.4.21.',githubDetail);
      },450);
    }
    if (!useGitHub) return site();
    update(model,'checking','Проверяем GitHub…');
    model.timer = setTimeout(() => {
      if (scenario === 'trust') return finish('trust','Не удалось подтвердить подпись обновления.', ['GitHub: проверка доверия не пройдена.']);
      if (!offerThere) return site();
      model.offer = 'github';
      finish('available','Доступна версия 1.4.21.');
    },450);
  }
  function download() {
    const model = current();
    const from = model.offer;
    const scenario = config.outcome;
    if (!from) return;
    const done = key => {
      model.loaded = key;
      update(model,'downloaded','Файл обновления скачан и проверен.');
    };
    editor = null;
    update(model,'downloading','Скачиваем обновление ' + (from === 'github' ? 'с GitHub…' : 'с выбранного сайта…'));
    model.timer = setTimeout(() => {
      if (from !== 'github' || !scenario.startsWith('fallback')) return done(from);
      update(model,'downloading','Файл недоступен на GitHub. Проверяем тот же пакет на выбранном сайте…');
      model.timer = setTimeout(() => {
        if (scenario === 'fallback-mismatch') {
          model.offer = '';
          return update(model,'failed','На выбранном сайте другой пакет. Загрузка остановлена.');
        }
        update(model,'downloading','Скачиваем тот же пакет с выбранного сайта…');
        model.timer = setTimeout(() => done('site'),700);
      },700);
    },700);
  }
  lab.addEventListener('change', event => {
    if (!platforms) return;
    const input = event.target;
    for (const key of ['outcome','theme','width']) if (input.hasAttribute('data-miga56-' + key)) {
      config[key] = input.value;
      if (key === 'outcome') {
        stop(current());
        current().checked = false;
        update(current(),'idle','');
      }
      render();
      return;
    }
    if (input.hasAttribute('data-miga56-toggle')) {
      const model = current();
      const active = ['checking','downloading'].includes(model.state);
      model.choice.set(model.site,input.checked);
      stop(model);
      model.checked = false;
      update(model, active ? 'cancelled' : 'idle', active ? 'Проверка или загрузка отменена после смены источника.' : '');
    }
  });
  lab.addEventListener('input', event => {
    if (!event.target.hasAttribute('data-miga56-site')) return;
    editor.draft = event.target.value;
    editor.valid = '';
    editor.error = '';
    lab.querySelector('[data-miga56-save]').disabled = true;
    lab.querySelector('[data-miga56-validation]').textContent = 'Проверка ещё не выполнялась.';
    for (const [index, item] of lab.querySelectorAll('.m56-steps li').entries()) item.textContent = '○ ' + steps[index];
  });
  const actions = {
    edit: () => showEditor('site'),
    'default-site': () => showEditor('reset'),
    'confirm-default': () => changeSite(official),
    details: () => showEditor('details'),
    download: () => showEditor('confirm'),
    'confirm-download': download,
    validate,
    save: () => { if (editor?.valid) changeSite(editor.valid); },
    cancel: dismiss,
    check,
    retry: check,
    'cancel-work': () => {
      const model = current();
      const downloading = model.state === 'downloading';
      stop(model);
      update(model,'cancelled',downloading ? 'Загрузка отменена.' : 'Проверка отменена.');
    },
    restart: () => {
      const model = current();
      stop(model);
      model.closed = false;
      model.checked = false;
      editor = null;
      update(model,'idle','');
    },
    close: () => { current().closed = true; render(); },
    'close-footer': () => { current().closed = true; render(); },
    reopen: () => { current().closed = false; render(); }
  };
  lab.addEventListener('click', event => {
    const control = event.target.closest('button');
    if (!control || !platforms) return;
    if (control.dataset.miga56Platform) {
      location.hash = control.dataset.miga56Platform === 'android' ? 'miga56-android' : 'miga56';
      return;
    }
    const attribute = [...control.attributes].find(attr => attr.name.startsWith('data-miga56-'));
    if (attribute) actions[attribute.name.slice(12)]?.();
  });
  lab.addEventListener('keydown', event => {
    if (event.key === 'Escape' && editor) {
      event.preventDefault();
      dismiss();
    } else if (event.key === 'Enter' && event.target.hasAttribute('data-miga56-site')) {
      event.preventDefault();
      validate();
    }
  });
  addEventListener('hashchange', open);
  open();
})();
