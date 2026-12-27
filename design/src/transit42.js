// Local fixtures for reviewing the invitation screens on both platforms.
(() => {
  'use strict';

  const modes = {auto:'Автоматически', miga:'MIGA 3.0', https:'HTTPS (MASQUE)', tls:'TLS 1.3'};
  const paths = {miga:modes.miga, h3:modes.https+' · H3', h2:modes.https+' · H2', tls:modes.tls};
  const keep = 'Адрес входа, протокол устройства, QR-код и профиль Keenetic сохранятся.';
  const esc = value => String(value ?? '').replace(/[&<>"']/g, char => ({
    '&':'&amp;', '<':'&lt;', '>':'&gt;', '"':'&quot;', "'":'&#39;'
  })[char]);
  const locked = condition => ['read-only','denied'].includes(condition);
  const pending = operation => ['working','lost','partial','conflict'].includes(operation?.phase);
  const old = condition => ['legacy','legacy-only'].includes(condition);
  const modeOf = route => route.transit42?.mode || 'tls';
  const fmt = time => new Date(time).toLocaleTimeString('ru-RU');

  function pathFor(mode, condition) {
    if (['offline','denied','paused','no-data','stale'].includes(condition)) return '';
    const miga = !['no-miga','h2','tls','legacy','legacy-only'].includes(condition);
    const https = !['tls','legacy','legacy-only','https-unconfigured'].includes(condition);
    if ((mode === 'auto' || mode === 'miga') && miga) return 'miga';
    if ((mode === 'auto' || mode === 'https') && https) return condition === 'h2' ? 'h2' : 'h3';
    return mode === 'auto' || mode === 'tls' ? 'tls' : '';
  }

  function unavailable(mode, condition) {
    if (condition === 'legacy-only' && mode !== 'tls') return 'На этих версиях серверов доступен только TLS 1.3. Для продолжения выберите его.';
    if (old(condition) && ['miga','https'].includes(mode)) return 'Один из серверов поддерживает только TLS 1.3. Обновите его или выберите другой режим.';
    if (condition === 'https-unconfigured' && mode === 'https') return 'На сервере не настроен HTTPS для этого маршрута.';
    return '';
  }

  function create(initial) {
    return {
      condition: initial || '',
      prior: '',
      changed: Date.now(),
      connected: false,
      timer: null,
      set(value, render) {
        const condition = value || '';
        if (this.condition === condition && condition !== 'recovering') return;
        clearTimeout(this.timer);
        const previous = this.condition;
        const shouldRecover = condition === 'recovering' ||
          (!condition && ['offline','no-miga','h2','tls','device-offline'].includes(previous));
        this.prior = previous;
        this.condition = shouldRecover ? 'recovering' : condition;
        this.changed = Date.now();
        this.connected = false;
        if (shouldRecover && condition !== 'recovering') {
          this.timer = setTimeout(() => {
            this.condition = '';
            this.changed = Date.now();
            this.connected = true;
            render();
          }, 1400);
        }
        render();
      }
    };
  }

  function setting(mode, demo, editing, pending, mirror, server) {
    const condition = demo.condition;
    const hint = unavailable(mode,condition) || (condition === 'legacy' && mode === 'auto' ?
      'На этой паре сейчас работает TLS 1.3. Выбор «Автоматически» сохранится после обновления.' :
      condition === 'https-unconfigured' ? 'HTTPS на сервере пока не настроен.' : '');
    const explanation = mode === 'auto' ? 'Сначала MIGA 3.0, затем HTTPS (MASQUE), затем TLS 1.3.' :
      mode === 'https' ? 'Сначала H3. Если он недоступен, используется H2.' : 'При обрыве повторяем подключение в выбранном режиме.';
    return `<section class="transit42-settings" data-testid="transit42-settings">
      <label><strong>Протокол между серверами</strong>
        <span class="transit42-path" data-testid="transit42-path">Зеркало <bdi>${esc(mirror)}</bdi> → Сервер <bdi>${esc(server)}</bdi></span>
        <select data-testid="transit42-mode" data-focus="transit42-mode" ${locked(condition)||pending?'disabled':''}>
          ${Object.entries(modes).map(([id,label])=>`<option value="${id}" ${id===mode?'selected':''} ${id!==mode && unavailable(id,condition)?'disabled':''}>${label}</option>`).join('')}
        </select>
      </label>
      <p>${locked(condition)?'Изменение доступно администратору.':explanation}</p>
      ${hint?`<p class="transit42-hint">${hint}</p>`:''}
      ${editing && !locked(condition)?`<p>${keep}</p>`:''}
    </section>`;
  }

  function pairList(rows) {
    return `<dl>${rows.map(([key,value])=>`<div><dt>${key}</dt><dd>${esc(value)}</dd></div>`).join('')}</dl>`;
  }

  function hop(id, title, nodes, heading, tone, entries, note='') {
    return `<section class="transit42-hop" data-testid="transit42-${id}-hop">
      <header><h3>${title}</h3><span class="transit42-tag" data-tone="${tone}">${heading}</span></header>
      <p class="transit42-nodes">${esc(nodes)}</p>
      ${pairList(entries)}
      ${note?`<p class="transit42-hint">${esc(note)}</p>`:''}
    </section>`;
  }

  function diagnostics(route, demo, {mirror,server,protocol,address,active=true,paused=false}) {
    const mode = modeOf(route), condition = demo.condition;
    const blocked = condition === 'denied' || !active, isPaused = condition === 'paused' || paused;
    const recovering = condition === 'recovering';
    const firstMissing = ['no-data','stale','device-offline'].includes(condition) || blocked || isPaused;
    const firstName = blocked ? 'Доступ закрыт' : isPaused ? 'VPN на паузе' : ({
      'no-data':'Нет данных', stale:'Нет данных', 'device-offline':'Нет связи'
    })[condition] || 'Подключено';
    const device = hop('device','Устройство → Зеркало',mirror,firstName,firstMissing?'quiet':'ok',[
      ['Протокол устройства',protocol], ['Адрес входа',address || mirror],
      ['Задержка',firstMissing?'—':'18 мс'], ['Пробы без ответа в срок',firstMissing?'—':'0 %'],
      ['Измерения',condition==='stale'?'Устарели · 2 мин назад':firstMissing?'Нет свежих данных':'Только что · 20 проб за 1 мин']
    ], condition === 'device-offline' ? 'Устройство не получает ответы от зеркала.' : '');

    const noTelemetry = ['no-data','stale','legacy-only'].includes(condition);
    let path = pathFor(mode, condition);
    if (recovering) path = pathFor(mode, demo.prior);
    if (blocked || isPaused) path = '';
    const reserve = path && (mode === 'auto' && path !== 'miga' || mode === 'https' && path === 'h2');
    const status = blocked ? 'Доступ закрыт' : isPaused ? 'VPN на паузе' : recovering ? 'Восстановление' :
      condition === 'connecting' ? 'Подключение' : noTelemetry ? 'Нет данных' :
      !path ? 'Нет связи' : reserve ? 'Работа на резерве' : 'Подключено';
    const reason = blocked ? 'Доступ к маршруту не подтверждён. Передача остановлена.' :
      isPaused ? 'Передача VPN приостановлена. Разрешённые команды управления доступны.' :
      recovering ? 'Серверы проверяют восстановившуюся связь.' :
      condition === 'connecting' ? 'Серверы проверяют доступность маршрута.' :
      condition === 'no-data' ? 'Сервер ещё не передал измерения.' :
      condition === 'legacy-only' ? 'Эти версии серверов поддерживают только TLS 1.3 и не передают сведения о связи.' :
      condition === 'stale' ? 'Сервер давно не присылал измерения.' :
      unavailable(mode,condition) || (path === 'tls' && old(condition) ? 'Один или оба сервера пока поддерживают только TLS 1.3.' :
      path === 'h2' ? 'H3 недоступен. HTTPS работает через H2.' :
      path === 'h3' && reserve ? 'Не удалось связаться по MIGA 3.0.' :
      path === 'tls' && reserve ? 'MIGA 3.0 и HTTPS недоступны.' :
      !path ? (mode==='auto'?'Все доступные пути не отвечают. Серверы продолжают проверку.':'Выбранный протокол не отвечает. Серверы повторяют подключение в том же режиме.') :
      demo.connected ? 'Серверы подтвердили восстановление связи.' : 'Серверы подтвердили связь.');
    const fresh = path && !recovering && condition !== 'connecting' && !noTelemetry && !old(condition);
    const serverHop = hop('server','Зеркало → Сервер',mirror+' → '+server,status,
      reserve||recovering?'warn':path?'ok':'quiet',[
        ['Выбранный режим',modes[mode]], ['Фактический протокол',condition==='connecting'||noTelemetry?'—':paths[path] || '—'],
        ['Задержка (медиана)',fresh?(path==='miga'?'42':'57')+' мс':'—'],
        ['Пробы без ответа в срок',fresh?(reserve?'5 %':'0 %'):'—'],
        ['Измерения',condition==='stale'?'Устарели · 2 мин назад':fresh?'Только что · 20 проб за 25 с':
          old(condition)?'Сервер не передаёт подтверждённые измерения':'Нет свежих данных'],
        ['Последний переход',noTelemetry||old(condition)?'—':fmt(demo.changed)],
        ['Причина',reason]
      ], condition === 'https-unconfigured' && mode !== 'https' ? 'HTTPS для этого маршрута пока не настроен.' : '');
    return `<div class="transit42-hops">${device}${serverHop}</div>`;
  }

  const notices = {
    working:'Проверяем связь и настройки обоих серверов…',
    lost:'Ответ сервера потерян. Проверьте результат этого изменения перед повтором.',
    partial:'Пока подтвердил только один сервер. Проверьте результат, когда оба будут доступны.',
    conflict:'Настройка изменилась на другом устройстве. Сверьте данные серверов перед повтором.'
  };

  function operationText(operation, retry) {
    if (!operation) return '';
    const active = operation.phase === 'working';
    return `<div class="transit42-operation"><p data-testid="transit42-status" role="${active?'status':'alert'}">${esc(operation.message || notices[operation.phase])}</p>${
      active ? '' : retry(operation.phase === 'conflict' ? 'Обновить данные' : ['lost','partial'].includes(operation.phase) ?
        'Проверить результат' : 'Повторить проверку')
    }</div>`;
  }

  function revealOperation() {
    const notice = document.querySelector('.transit42-operation');
    const pane = notice?.closest('.a37-panel, .scroll');
    if (!pane) return;
    const item = notice.getBoundingClientRect(), visible = pane.getBoundingClientRect();
    if (item.bottom + 8 > visible.bottom) pane.scrollTop += item.bottom + 8 - visible.bottom;
    else if (item.top - 8 < visible.top) pane.scrollTop += item.top - 8 - visible.top;
  }

  function request(demo, draft, route, editing, isCurrent, render, commit, retry=false) {
    const previous = draft.transit42Operation;
    if (previous?.phase==='working' || locked(demo.condition)) return;
    if (!retry && ['lost','partial','conflict'].includes(previous?.phase)) return;
    const requested = draft.transit42Mode || (editing ? modeOf(route) : 'auto');
    if (editing && requested === modeOf(route) && !retry) {
      commit();
      return;
    }
    const mode = retry && ['lost','partial'].includes(previous?.phase) ? previous.mode : requested;
    const operation = {phase:'working',mode};
    draft.transit42Operation = operation;
    setTimeout(() => {
      if (!isCurrent()) return;
      const condition = demo.condition, reason = unavailable(mode,condition);
      if (reason) Object.assign(operation,{phase:'failure',message:reason});
      else if ((condition==='management' || !pathFor(mode,condition==='paused'?'':condition)) &&
          (condition!=='recovering' || !pathFor(mode,''))) {
        operation.phase = 'failure';
        operation.message = condition === 'management' && editing ?
          'Управление через новый протокол недоступно. Прежняя настройка сохранена.' :
          editing ? 'Не удалось подтвердить новый путь. Прежняя настройка сохранена.' :
            'Серверы не подтвердили связь. Приглашение пока не выдано.';
      } else if (condition==='conflict' && previous?.phase!=='conflict' && !draft.transit42ConflictSeen) {
        operation.phase='conflict';
      } else if (previous?.phase==='conflict') {
        draft.transit42ConflictSeen = true;
        Object.assign(operation,{phase:'failure',message:editing?
          'Настройка сверена. На обоих серверах — '+modes[modeOf(route)]+'. Проверьте выбранный режим и сохраните ещё раз.':
          'Выдача не подтверждена. Проверьте параметры и повторите создание.'});
      } else if (condition==='partial') operation.phase='partial';
      else if (condition==='lost' && previous?.phase!=='lost') operation.phase='lost';
      else if (locked(condition)) Object.assign(operation,{phase:'failure',message:'Права на изменение не подтверждены.'});
      else {
        delete draft.transit42Operation;
        demo.changed=Date.now();
        commit({mode, revision:(route?.transit42?.revision || 0)+1});
      }
      render();
    },450);
  }

  window.transit42 = {create,modes,modeOf,locked,pending,setting,diagnostics,operationText,revealOperation,request};
})();
