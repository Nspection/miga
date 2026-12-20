// Shared simulation for the two offline invitation editors. No real secrets or requests.
window.recovery39 = (() => {
  const warnings = {
    page39:'Загружена только первая страница. Обновите список после восстановления связи.',
    settings39:'Настройки недоступны. Список приглашений доступен.',
    refresh39:'Список не обновлён. Показаны последние полученные данные.',
    missing39:'Не удалось получить устройства. Отзыв доступа по-прежнему доступен.'
  };
  const blocked = {
    denied:'Недостаточно прав. Войдите с правами управления приглашениями.',
    self39:'Это текущее подключение администратора. Сначала войдите другим способом, например по SSH.'
  };
  function check(name,host,via,fault) {
    if (new TextEncoder().encode(name.trim()).length>256) return 'Сократите имя до 256 байт в UTF-8.';
    const peer=via||host;
    return ({
      cert39:peer+' · проверка сертификата не пройдена. Проверьте службу MIGA.',
      clock39:peer+' · время серверов расходится. Проверьте синхронизацию времени.',
      changed39:peer+' · изменился ключ сервера. Сверьте его с владельцем и восстановите управление в разделе «Серверы».',
      settings39:host+' · не удалось проверить настройки. Восстановите связь.',
      failed39:peer+' · служба не запустилась после резервирования. Настройка отменена, места освобождены на '+(via?'обоих серверах.':'сервере.'),
      peer39:via?peer+' · нет связи. Резервирование не начато. Проверьте подключение.':'',
      offline:via==='Finland'?'Finland · нет связи. Резервирование не начато. Проверьте подключение.':''
    })[fault];
  }
  function progress(fault,via,host) {
    const servers=via?via+' и '+host:host;
    if (fault==='wait39') return {message:checking(via,host),waiting:true};
    if (fault==='pending39') return {message:servers+' · места зарезервированы. Доступ ещё не выдан. После восстановления связи продолжим автоматически.',cancel:true};
    if (fault==='erased39') return {message:servers+' · выдача подтверждена. Одноразовый ключ недоступен. Для передачи потребуется перевыпуск.',renew:true};
    if (['lost39','lost'].includes(fault)) return {message:servers+' · ответ потерян. Сверяем результат автоматически. Второй доступ не создаётся.'};
  }
  const checking = (via,host) => 'Проверяем '+(via?via+' и '+host:host)+'… Права, версии, службы, свободные места'+(via?', связь, сертификаты и время':'')+'.';
  const label = r => r.pending39?'Отменить настройку':r.targetIp?'Удалить с зеркала':'Отозвать доступ';
  function detail(r) {
    return (r.pending39?'Доступ ещё не выдан. Освободим зарезервированные места.':
      r.targetIp?'На Finland прекратятся подключения по этому маршруту. Другие доступы на NewYork сохранятся.':
      'Все устройства по этому приглашению будут отключены. Приглашение перестанет работать.')+
      ' Если второй сервер недоступен, завершим синхронизацию автоматически после восстановления связи.';
  }
  function remove(state,rows,r,host,fault) {
    const peer=r.targetIp?'NewYork':r.via||r.entry?.name;
    const index=rows.indexOf(r);
    if(index<0) return 'Список обновлён. Доступ уже удалён.';
    rows.splice(index,1);
    if(fault==='stale') return 'Доступ уже удалён с другого устройства. Список обновлён.';
    const done=r.pending39?'Настройка отменена':r.targetIp?'Транзит закрыт':'Доступ отозван';
    if(peer && ['peer39','partial','offline','management','changed39','lost39','lost'].includes(fault)) {
      (state.queue39??=[]).push({host,peer,done,name:r.name});
      return '';
    }
    return done+'. '+(peer?'Оба сервера подтвердили очистку.':'');
  }
  function queue(state,fault) {
    return (state.queue39||[]).map(q=>q.name+' · '+q.host+'. '+q.done+' на этом сервере. '+
      (['lost','lost39'].includes(fault)?'Ответ от '+q.peer+' потерян. Сверяем результат автоматически.':
      q.peer+' не подтвердил очистку. '+(['changed39','management'].includes(fault)?'Восстановите проверенный доступ в разделе «Серверы». ':'')+
      'Синхронизация продолжится автоматически после восстановления связи.')).join(' ');
  }
  function sync(state) {
    if (!state.queue39?.length) return '';
    state.queue39=[];
    return 'Синхронизация завершена. Оба сервера подтвердили очистку.';
  }
  return {warnings,blocked,check,progress,checking,label,detail,remove,queue,sync};
})();
