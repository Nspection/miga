(() => {
  const label = 'Удалить приглашение';
  const fixtures = [
    {id:101,name:'Планшет для чтения',state:'expired',limit:5},
    {id:102,name:'Рабочий ноутбук',state:'active',limit:5,sessions:2},
    {id:103,name:'Роутер в офисе',state:'active',limit:2,sessions:1,protocol:2,mirror:true},
    {id:104,name:'Гостевой доступ',state:'disabled',limit:2,protocol:1},
    {id:105,name:'Запасной телефон',state:'revoked',limit:1},
    {id:106,name:'Домашний компьютер',state:'unfinished',limit:2},
    {id:107,name:'Тестовое устройство',state:'stalled',limit:1}
  ];
  const messages = {
    working:'Удаляем приглашение…',
    verifying:'Сверяем результат удаления…',
    offline:'Ждём связи с основным сервером. Продолжим автоматически.',
    partial:'Доступ закрыт на основном сервере. Ждём подтверждения очистки на зеркале.',
    denied:'Недостаточно прав для удаления. Операция приостановлена.',
    conflict:'Приглашение изменилось. Обновите список и откройте его заново.',
    legacy:'Версия сервера не поддерживает удаление этого приглашения. Продолжим после обновления сервера.',
    done:'Приглашение удалено.'
  };
  const errors = new Set(['denied','conflict','legacy']);
  function create(onChange,condition) {
    const operations = new Map(), timers = new Map();
    let latest = null;
    function record(entry,phase) {
      entry.phase = phase;
      if (phase === 'partial' || phase === 'done') entry.closed = true;
      latest = entry;
      onChange(entry);
    }
    function queue(entry,delay,acknowledged=false) {
      timers.set(entry.id,setTimeout(() => {
        timers.delete(entry.id);
        if (condition === 'lost' && !acknowledged) {
          record(entry,'verifying');
          queue(entry,1300,true);
        } else if (condition === 'offline') {
          record(entry,entry.closed?'partial':'offline');
        } else if (condition === 'partial' && entry.mirror) {
          record(entry,'partial');
        } else {
          const blocked = condition === 'denied' || condition === 'conflict' || (condition === 'legacy' && entry.legacy);
          record(entry,blocked?condition:'done');
        }
      },delay));
    }
    return {
      remove(id,name,mirror,legacy) {
        const entry = operations.get(id) ?? {id,name,mirror,legacy};
        if (entry.closed || timers.has(id)) return;
        operations.set(id,entry);
        record(entry,'working');
        queue(entry,1000);
      },
      condition(value) {
        condition = value;
        for (const entry of operations.values()) {
          if (!['offline','partial','denied','legacy'].includes(entry.phase)) continue;
          if (timers.has(entry.id)) clearTimeout(timers.get(entry.id));
          queue(entry,1000);
        }
      },
      closed(id) {return operations.get(id)?.closed;},
      busy(id) {return ['working','verifying'].includes(operations.get(id)?.phase);},
      status(id) {return messages[operations.get(id)?.phase] ?? '';},
      statusRole(id) {return errors.has(operations.get(id)?.phase)?'alert':'status';},
      notices() {
        const pending = [...operations.values()].filter(entry=>entry.closed && entry.phase!=='done');
        return [...pending,...(latest?.phase==='done'?[latest]:[])].map(entry=>entry.name+' · '+messages[entry.phase]);
      },
      dispose() {timers.forEach(clearTimeout);}
    };
  }
  const confirm = (name,mirror,unfinished) => '«'+name+'». '+(unfinished
    ? 'Выдача прекратится, зарезервированное место освободится.'
    : 'Текущие сеансы завершатся. Повторный вход по приглашению станет невозможен.')+
    (mirror?' Удаление завершится после подтверждения обоих серверов.':'');
  window.removal45={create,fixtures,label,confirm};
})();
