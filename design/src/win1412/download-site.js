(function (root) {
  'use strict';
  const M = root.MigaDesign = root.MigaDesign || {};
  const tabs = { site: 'Сайт', updates: 'Обновления', owner: 'Доступ владельца', advanced: 'Дополнительно' };
  const bundles = {
    signed: { release: '1.4.12', msi: 'MIGA-1.4.12.msi', apk: 'MIGA-1.4.12.apk' },
    missing: { error: 'Не найден APK для Android.' },
    invalid: { error: 'Подпись манифеста не прошла проверку.' }
  };
  const httpsStates = {
    ok: 'HTTPS работает. Сертификат действителен.',
    expiring: 'Сертификат истекает в ближайшие дни. Обновите его, иначе сайт перестанет работать.',
    missing: 'HTTPS не настроен. Без действующего сертификата сайт нельзя включить.',
    untrusted: 'Сертификат не является доверенным. Клиенты не примут этот сайт.',
    expired: 'Срок действия сертификата истёк. Сайт недоступен клиентам до обновления сертификата.',
    unknown: 'HTTPS не проверен.'
  };
  const readinessErrors = {
    domain: 'Убедитесь, что домен указывает на этот VPS и совпадает с адресом сайта.',
    port_80_busy: 'Порт 80 занят другой службой. Проверьте настройки веб-сервера.',
    port_443_busy: 'Порт 443 занят другой службой. Проверьте настройки веб-сервера.',
    nginx_tls_invalid: 'Сертификат nginx не подходит для сайта. Проверьте адрес и срок действия сертификата.',
    certificate_exists: 'Сертификат с таким именем уже существует. Проверьте его настройки перед повтором.',
    site_root_required: 'Для настройки сайта требуется подключение к серверу с правами root.'
  };
  let notify = null;
  const esc = (v) => String(v == null ? '' : v).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const find = (state, modal) => state.serversAdmin.records.find((record) => record.id === modal.cardId);
  const draftOf = (site) => ({ address: site.address, mode: site.mode, source: site.source, channel: site.channel });
  const dirty = (modal) => JSON.stringify(modal.draft) !== JSON.stringify(modal.baseline);
  const current = (state, modal) => state.serversAdmin.modal === modal && !!find(state, modal);
  const live = (site) => site.configured && !site.legacy;
  const compatible = (site) => site.moduleVersion === '3.5.0';

  function role(record) {
    const inApp = M.win1412adminconditions;
    if (!inApp) return record.hasSsh && record.sshConnected !== false ? 'owner' : 'none';
    if (inApp.activeChannel(record)?.kind === 'ssh') return 'owner';
    if (inApp.supports(record, 'site_transfer')) return 'administrator';
    return inApp.supports(record, 'site_status') ? 'status' : 'none';
  }
  function canManage(record) { return ['owner', 'administrator'].includes(role(record)); }

  function open(state, record) {
    const site = record.site || (record.site = {});
    const exists = site.https === 'ok' || !!site.release;
    const defaults = { address: '', enabled: exists, configured: exists, verified: exists, legacy: false, https: 'unknown', moduleVersion: '3.5.0', mode: 'light', source: 'github', channel: 'stable', release: null, sequence: 0, ownerLogin: '', log: [], operation: '' };
    for (const [key, value] of Object.entries(defaults)) if (site[key] === undefined) site[key] = value;
    const baseline = draftOf(site);
    return { type: 'site-manager', cardId: record.id, page: 'summary', tab: 'site', draft: { ...baseline }, baseline, child: null, job: null, error: '', operation: '', releaseOffer: null, folder: null, owner: null, revealed: false };
  }

  function normalizeOrigin(text) {
    const value = String(text || '').trim();
    if (!value) throw new Error('Введите адрес сайта.');
    if (value.length > 320) throw new Error('Адрес слишком длинный.');
    if (/^http:\/\//i.test(value)) throw new Error('Обновления принимаются только по HTTPS. Замените http:// на https://.');
    if (!/^https:\/\//i.test(value)) throw new Error('Адрес должен начинаться с https://.');
    let parsed;
    try { parsed = new URL(value); } catch { throw new Error('Проверьте адрес HTTPS.'); }
    if (parsed.username || parsed.password) throw new Error('В адресе не должно быть имени пользователя и пароля.');
    if (parsed.pathname !== '/' || parsed.search || parsed.hash) throw new Error('Укажите только адрес сайта — без пути, параметров и #.');
    if (parsed.port) throw new Error('Укажите стандартный порт 443 или не указывайте порт.');
    const host = parsed.hostname.toLowerCase().replace(/\.$/, '');
    if (!host || host.length > 253 || !/^[a-z0-9.-]+$/.test(host) || /^(localhost|127\.|192\.168\.|10\.|169\.254\.|172\.(1[6-9]|2\d|3[01])\.|0\.)/.test(host) || !host.includes('.'))
      throw new Error('Укажите адрес сайта в интернете, а не локальный или служебный адрес.');
    return 'https://' + host;
  }
  function enteredOrigin(value) {
    const address = String(value || '').trim();
    return normalizeOrigin(address && !address.includes('://') ? 'https://' + address : address);
  }
  function preflight(site) {
    if (!compatible(site)) throw new Error('Сначала обновите модуль сайта.');
    if (site.preflightError) throw new Error(readinessErrors[site.preflightError] ||
      'Сервер не готов к настройке. Проверьте адрес, порты, сертификат и журнал сайта.');
  }

  const siteUrl = (site) => site.address ? site.address + (site.mode === 'full' ? '/' : '/miga/') : '';
  const loginUrl = (site) => site.address ? site.address + '/?p=login' : '';
  function writeLog(site, modal, message) {
    site.operation = modal.operation = message;
    site.log.push(message);
    if (site.log.length > 40) site.log.shift();
  }
  function ask(modal, kind, title, message, accept) {
    modal.child = { kind, title, message, accept };
  }
  function afterOperation(state, modal, job) {
    if (!current(state, modal) || modal.job !== job) return false;
    const site = find(state, modal).site;
    modal.job = null;
    if (job.failure || (job.manage && !canManage(find(state, modal)))) {
      modal.error = job.failure || 'Операция не подтверждена. Проверьте подключение и состояние сайта.';
      site.log.push(modal.error);
    } else job.complete(site);
    return true;
  }
  function run(state, modal, name, caption, complete) {
    if (modal.job) return;
    const site = find(state, modal).site;
    const failure = site.nextFailure && (site.nextFailure.operation === name || site.nextFailure.operation === '*') ? site.nextFailure.message : null;
    if (failure) delete site.nextFailure;
    modal.error = '';
    modal.operation = caption;
    const job = { name, complete, failure, timer: null, manage: !['refresh', 'https'].includes(name) };
    modal.job = job;
    job.timer = setTimeout(() => {
      if (afterOperation(state, modal, job) && notify) notify();
    }, 180);
    if (job.timer && typeof job.timer.unref === 'function') job.timer.unref();
  }
  function completeNow(state, modal) {
    if (!modal.job) return false;
    clearTimeout(modal.job.timer);
    return afterOperation(state, modal, modal.job);
  }
  function forgetOwner(modal) {
    modal.owner = null;
    modal.revealed = false;
  }
  function closeWindow(state, modal) {
    state.serversAdmin.modal = null;
    if (modal.leave) modal.leave();
  }
  function close(state, modal) {
    if (modal.job) {
      modal.error = 'Дождитесь завершения операции или отмените ожидание.';
      return;
    }
    if (dirty(modal)) ask(modal, 'discard-close', 'Выйти без сохранения?', 'Изменения адреса, канала или источника будут потеряны.', 'Отказаться от изменений');
    else if (modal.owner) ask(modal, 'close-secret', 'Закрыть сайт загрузок?', 'После закрытия пароль больше не покажем. Данные владельца сохранены?', 'Закрыть');
    else closeWindow(state, modal);
  }
  function requestLeave(state, leave) {
    const modal = state.serversAdmin?.modal;
    if (modal?.type !== 'site-manager') return false;
    if (!modal.job && !modal.child) modal.leave = leave;
    if (!modal.child) close(state, modal);
    return true;
  }
  function makeOwner(site) {
    const serial = (site.ownerGeneration || 0) + 1;
    return { login: site.ownerLogin || 'owner-' + String(serial).padStart(10, '0'), password: 'Local-demo-owner-' + String(serial).padStart(10, '0'), show: false };
  }
  function ownerError(site, form) {
    if ([...form.login].length < 3 || [...form.login].length > 64) return 'Логин: от 3 до 64 символов.';
    if (!/^[\p{L}\p{N}_.-]+$/u.test(form.login)) return 'Логин может содержать только буквы, цифры, точку, дефис и подчёркивание.';
    const bytes = new TextEncoder().encode(form.password).length;
    if (bytes < 12 || bytes > 72) return 'Пароль: от 12 до 72 байт.';
    return site.takenLogins?.includes(form.login) ? 'Этот логин уже занят. Выберите другой.' : '';
  }
  function saveSettings(state, modal, owner) {
    const draft = { ...modal.draft, address: enteredOrigin(modal.draft.address) };
    run(state, modal, 'configure', 'Настраиваем HTTPS и сайт…', (site) => {
      const wasLive = live(site);
      Object.assign(site, draft, { configured: true, verified: true, legacy: false, enabled: wasLive ? site.enabled : true, https: 'ok' });
      modal.baseline = draftOf(site);
      modal.draft = { ...modal.baseline };
      if (owner) {
        site.ownerLogin = owner.login;
        site.ownerGeneration = (site.ownerGeneration || 0) + 1;
        modal.owner = { ...owner };
      }
      modal.releaseOffer = null;
      writeLog(site, modal, 'Настройки применены.');
    });
  }
  function refresh(state, modal) {
    run(state, modal, 'refresh', 'Проверяем состояние сайта…', (site) => {
      site.verified = true;
      writeLog(site, modal, !live(site) ? 'Сайт ещё не настроен.' : site.enabled ? 'Сайт включён. ' + httpsStates[site.https] : 'Сайт отключён. Загрузки временно недоступны.');
    });
  }
  function offerRelease(state, modal, site) {
    if (!live(site) || !compatible(site) || !site.enabled || dirty(modal)) return;
    if (site.source === 'folder' && !modal.folder) {
      ask(modal, 'folder', 'Папка с MSI, APK и подписанным манифестом', '', 'Выбрать папку');
      modal.child.folder = 'signed';
      return;
    }
    run(state, modal, 'release-check', 'Проверяем подписи и целостность комплекта…', () => {
      if (site.source === 'github' && site.release === bundles.signed.release && site.channel === site.publishedChannel) {
        site.lastCheck = new Date().toLocaleTimeString('ru-RU');
        modal.releaseOffer = null;
        modal.operation = 'Обновлений нет';
        return;
      }
      modal.releaseOffer = { ...(modal.folder || bundles.signed), source: site.source, channel: site.channel };
      modal.operation = 'Готово.';
    });
  }

  function applyDialog(state, modal, site, record) {
    const child = modal.child;
    if (!child) return;
    modal.child = null;
    switch (child.kind) {
      case 'discard-close': modal.draft = { ...modal.baseline }; close(state, modal); break;
      case 'discard-summary': modal.draft = { ...modal.baseline }; modal.page = 'summary'; break;
      case 'close-secret': forgetOwner(modal); closeWindow(state, modal); break;
      case 'enable':
      case 'disable':
        run(state, modal, child.kind, child.kind === 'enable' ? 'Включаем сайт…' : 'Отключаем сайт…', (currentSite) => {
          currentSite.enabled = child.kind === 'enable';
          writeLog(currentSite, modal, currentSite.enabled ? 'Сайт включён.' : 'Сайт отключён. Клиенты не получают обновления с этого адреса.');
        });
        break;
      case 'apply':
        preflight(site);
        if (modal.draft.mode === 'full' && !site.ownerLogin) {
          ask(modal, 'owner-first', 'Первый владелец сайта', '', 'Создать сайт');
          Object.assign(modal.child, makeOwner(site));
        } else saveSettings(state, modal);
        break;
      case 'owner-first': {
        const error = ownerError(site, child);
        if (error) { modal.child = child; child.error = error; return; }
        saveSettings(state, modal, { login: child.login, password: child.password });
        break;
      }
      case 'access':
        run(state, modal, 'owner-reset', 'Меняем пароль владельца…', (currentSite) => {
          modal.owner = makeOwner(currentSite);
          currentSite.ownerGeneration = (currentSite.ownerGeneration || 0) + 1;
          writeLog(currentSite, modal, 'Пароль владельца изменён.');
        });
        break;
      case 'source':
        run(state, modal, 'source', 'Сохраняем настройки релизов…', (currentSite) => {
          Object.assign(currentSite, { source: modal.draft.source, channel: modal.draft.channel });
          modal.baseline = draftOf(currentSite); modal.draft = { ...modal.baseline }; modal.releaseOffer = null; modal.folder = null;
          writeLog(currentSite, modal, 'Источник и канал сохранены.');
        });
        break;
      case 'folder':
        modal.folder = null; modal.releaseOffer = null;
        if (!bundles[child.folder] || bundles[child.folder].error) { modal.error = bundles[child.folder]?.error || 'Не удалось прочитать папку. Проверьте доступ.'; return; }
        modal.folder = { ...bundles[child.folder] }; offerRelease(state, modal, site); break;
      case 'publish':
        if (!modal.releaseOffer || !live(site) || !site.enabled || dirty(modal) || !compatible(site)) return;
        run(state, modal, 'publish', 'Загружаем MSI и APK, проверяем подпись и публикуем релиз…', (currentSite) => {
          currentSite.release = modal.releaseOffer.release;
          currentSite.publishedChannel = modal.releaseOffer.channel;
          currentSite.sequence++;
          modal.releaseOffer = null;
          writeLog(currentSite, modal, 'Релиз опубликован.');
        });
        break;
      case 'module':
        run(state, modal, 'module', 'Обновляем модуль сайта без перезапуска VPN…', (currentSite) => {
          currentSite.moduleVersion = '3.5.0';
          writeLog(currentSite, modal, 'Модуль сайта обновлён.');
        });
        break;
      case 'remove':
        if (child.answer !== siteUrl(site)) { modal.child = child; return; }
        run(state, modal, 'remove', 'Снимаем сайт с публикации…', (currentSite) => {
          Object.assign(currentSite, { enabled: false, configured: false, release: null, sequence: 0, ownerLogin: '', legacy: false, address: '' });
          modal.baseline = draftOf(currentSite); modal.draft = { ...modal.baseline };
          modal.page = 'summary'; modal.releaseOffer = null; modal.folder = null; forgetOwner(modal);
          writeLog(currentSite, modal, 'Сайт снят с публикации. Архив на VPS — miga-site-archive-' + record.id);
        });
        break;
    }
  }

  function handleAction(state, action, el) {
    const modal = state.serversAdmin?.modal;
    if (modal?.type !== 'site-manager') return false;
    if (!['1412-sv-site-view', '1412-sv-modal-cancel', '1412-sv-modal-submit'].includes(action)) return false;
    const record = find(state, modal);
    if (!record) return false;
    const { site } = record;
    let op = el?.dataset?.op;
    if (action === '1412-sv-modal-cancel') op = modal.child ? 'dialog-cancel' : 'close';
    if (action === '1412-sv-modal-submit') op = 'dialog-submit';
    if (modal.job && !['cancel-operation', 'close'].includes(op)) return true;
    if (modal.child && !['dialog-cancel', 'dialog-submit', 'toggle-owner-password'].includes(op)) return true;
    const safe = ['close', 'summary', 'dialog-cancel', 'cancel-operation', 'journal', 'visit', 'copy', 'owner-saved', 'toggle-owner-password'];
    if (!canManage(record) && !safe.includes(op) && !(op === 'check' && role(record) === 'status') &&
        !(op === 'dialog-submit' && ['close-secret', 'journal', 'link', 'discard-close', 'discard-summary'].includes(modal.child?.kind))) {
      modal.error = 'Проверьте подключение и права доступа к сайту.';
      return true;
    }
    try {
      switch (op) {
        case 'tab': if (el.dataset.tab in tabs) modal.tab = el.dataset.tab; break;
        case 'full':
          if (!site.verified && !site.configured) { refresh(state, modal); break; }
          modal.page = 'full'; modal.tab = live(site) && !compatible(site) ? 'advanced' : 'site'; break;
        case 'summary':
          if (dirty(modal)) ask(modal, 'discard-summary', 'Выйти без сохранения?', 'Изменения адреса, канала или источника будут потеряны.', 'Отказаться от изменений');
          else modal.page = 'summary';
          break;
        case 'close': close(state, modal); break;
        case 'check': refresh(state, modal); break;
        case 'https':
          enteredOrigin(modal.draft.address);
          run(state, modal, 'https', 'Проверяем HTTPS…', (latest) => writeLog(latest, modal, httpsStates[latest.https] || httpsStates.unknown)); break;
        case 'preview': {
          const address = enteredOrigin(modal.draft.address);
          run(state, modal, 'preview', 'Проверяем адрес, порты и сертификат…', (latest) => {
            try {
              preflight(latest);
              modal.operation = address + ' · Сервер готов. Изменений нет.' + (modal.draft.mode === 'full' && !latest.ownerLogin ? ' Потребуется первый владелец.' : '');
            } catch (error) { modal.error = error.message; latest.log.push(error.message); }
          });
          break;
        }
        case 'save':
          if (!site.verified) { refresh(state, modal); break; }
          if (live(site) && !compatible(site)) throw new Error('Сначала проверьте состояние и обновите модуль сайта.');
          enteredOrigin(modal.draft.address);
          if (live(site) && dirty(modal) && modal.draft.address === modal.baseline.address && modal.draft.mode === modal.baseline.mode)
            ask(modal, 'source', 'Сохранить настройки релизов?', modal.draft.channel + ' · ' + (modal.draft.source === 'folder' ? 'Из папки, без автопубликации' : 'GitHub, автопубликация раз в час'), 'Сохранить');
          else ask(modal, 'apply', 'Применить настройки сайта?', modal.draft.address + ' · ' + modal.draft.channel.toUpperCase() + ' · ' + (modal.draft.source === 'folder' ? 'Папка' : 'GitHub') + '\n' + (site.legacy ? 'Прежний сайт будет заменён. ' : '') + 'Выпуски сейчас не публикуются. VPN не перезапускается.', 'Применить');
          break;
        case 'enable':
          if (live(site) && !site.enabled && ['ok', 'expiring'].includes(site.https)) ask(modal, op, 'Включить сайт загрузок?', 'Сайт опубликует текущий выпуск и станет доступен по HTTPS. Понадобится root-доступ по SSH.', 'Включить');
          break;
        case 'disable':
          if (live(site) && site.enabled) ask(modal, op, 'Отключить сайт загрузок?', 'Загрузки временно станут недоступны. Сайт, публикации, настройки и VPN останутся без изменений. Включить сайт можно здесь же.', 'Отключить');
          break;
        case 'access':
          if (!dirty(modal) && live(site) && compatible(site) && site.mode === 'full')
            ask(modal, op, 'Получить доступ к сайту?', 'MIGA задаст новый пароль владельцу ' + site.ownerLogin + '. Старый пароль перестанет работать, двухфакторная проверка сохранится, остальные сеансы завершатся.\nАдрес входа: ' + loginUrl(site) + '\nПосле подтверждения MIGA покажет новый пароль один раз.', 'Получить доступ');
          break;
        case 'toggle-owner-password':
          if (modal.child?.kind === 'owner-first') modal.child.show = !modal.child.show;
          else if (modal.owner) modal.revealed = !modal.revealed;
          break;
        case 'owner-saved': forgetOwner(modal); break;
        case 'copy': {
          const values = { site: siteUrl(site), login: loginUrl(site), download: site.address + '/miga/', manifest: site.address + '/miga/manifest.json', ownerLogin: modal.owner?.login, password: modal.owner?.password };
          if (values[el.dataset.value]) {
            state.serversAdmin.clipboard = values[el.dataset.value];
            modal.operation = 'Скопировано.';
          }
          break;
        }
        case 'visit':
          if ((el.dataset.value === 'login' && site.mode === 'full') || (el.dataset.value !== 'login' && site.enabled)) {
            ask(modal, 'link', el.dataset.value === 'login' ? 'Адрес входа' : 'Сайт загрузок', el.dataset.value === 'login' ? loginUrl(site) : siteUrl(site), 'Закрыть');
          }
          break;
        case 'probe-release': offerRelease(state, modal, site); break;
        case 'publish':
          if (modal.releaseOffer)
            ask(modal, op, 'Опубликовать релиз ' + modal.releaseOffer.release + (site.source === 'folder' ? ' из папки?' : ' из GitHub?'), siteUrl(site) + ' · ' + site.channel.toUpperCase() + '\nMIGA проверит подпись и целостность файлов. При ошибке текущая публикация сохранится.', 'Опубликовать');
          break;
        case 'module':
          if (live(site) && !compatible(site) && !dirty(modal)) ask(modal, op, 'Обновить сайт до версии 3.5.0?', 'Настройки, опубликованные MSI и APK останутся без изменений. Служба VPN не перезапускается.', 'Обновить');
          break;
        case 'clear-cache':
          if (!dirty(modal) && live(site) && compatible(site)) run(state, modal, op, 'Очищаем кэш…', (latest) => writeLog(latest, modal, 'Кэш очищен.'));
          break;
        case 'journal': ask(modal, op, 'Журнал сайта загрузок', site.log.join('\n') || 'Журнал пуст.', 'Закрыть'); break;
        case 'remove':
          if (!dirty(modal) && live(site) && compatible(site)) {
            ask(modal, op, 'Удалить сайт?', 'Сайт, службы публикации и каталог будут сняты с публикации. Данные перенесутся в закрытый архив на VPS. VPN продолжит работать.', 'Удалить сайт');
            modal.child.answer = '';
          }
          break;
        case 'dialog-cancel':
          if (modal.child?.kind === 'owner-first') modal.operation = 'Создание сайта отменено. Сервер не изменён.';
          modal.child = null; modal.leave = null; break;
        case 'dialog-submit': applyDialog(state, modal, site, record); break;
        case 'cancel-operation':
          if (modal.job) {
            clearTimeout(modal.job.timer);
            modal.job = null;
            modal.operation = 'Ожидание отменено. Сервер может продолжить работу. Проверьте состояние перед повтором.';
            site.verified = false;
          }
          break;
      }
    } catch (error) { modal.error = error.message; }
    return true;
  }
  function handleChange(state, el) {
    const modal = state.serversAdmin?.modal;
    if (modal?.type !== 'site-manager' || el.dataset.change !== '1412-sv-site-field') return false;
    if (modal.job) return true;
    const field = el.dataset.field;
    if (modal.child && ['login', 'password', 'folder', 'answer'].includes(field)) modal.child[field] = el.value;
    else if (!modal.child && Object.hasOwn(modal.draft, field)) modal.draft[field] = el.value;
    modal.error = '';
    const windowElement = el.closest?.('.ds-window');
    if (windowElement) {
      const marker = windowElement.querySelector('.ds-dirty');
      if (marker) marker.hidden = !dirty(modal);
      const removeButton = modal.child?.kind === 'remove' && windowElement.querySelector('[data-testid="sv-site-dialog-submit"]');
      if (removeButton) removeButton.disabled = modal.child.answer !== siteUrl(find(state, modal).site);
      const error = windowElement.querySelector(':scope > .ds-error');
      if (error) error.hidden = true;
    }
    return true;
  }

  const button = (label, op, opts = {}) => `<button type="button" class="w1412-btn ${opts.primary ? 'is-primary' : ''}" data-action="1412-sv-site-view" data-op="${op}" data-testid="${opts.test || 'sv-site-' + op}"${opts.tab ? ' data-tab="' + opts.tab + '"' : ''}${opts.value ? ' data-value="' + opts.value + '"' : ''}${opts.disabled ? ' disabled' : ''}>${esc(label)}</button>`;
  const card = (content, extra = '') => `<section class="ds-card ${extra}">${content}</section>`;
  const hint = (content) => `<p class="ds-hint">${esc(content)}</p>`;
  const row = (...parts) => '<div class="ds-row">' + parts.join('') + '</div>';
  const heading = (content) => '<h3>' + esc(content) + '</h3>';
  const field = (label, name, content, type = 'text') => `<label class="ds-field"><span>${esc(label)}</span><input type="${type}" data-change="1412-sv-site-field" data-field="${name}" data-testid="sv-site-field-${name}" value="${esc(content)}" autocomplete="off"></label>`;
  const select = (label, name, value, choices) => `<label class="ds-field"><span>${esc(label)}</span><select data-change="1412-sv-site-field" data-field="${name}" data-testid="sv-site-field-${name}">${Object.entries(choices).map(([k, v]) => '<option value="' + esc(k) + '"' + (k === value ? ' selected' : '') + '>' + esc(v) + '</option>').join('')}</select></label>`;
  const copy = (label, value) => button(label, 'copy', { test: 'sv-site-copy-' + value, value });
  const visit = (label, value, disabled) => button(label, 'visit', { test: 'sv-site-open-' + value, value, disabled });
  const readonly = (value, label) => `<input readonly value="${esc(value)}" aria-label="${esc(label)}">`;
  function releasePanel(site, m) {
    if (!live(site) || !site.enabled) return card(heading(site.enabled ? 'Публикация недоступна' : 'Сайт отключён') + hint('Скачивание и автоматические проверки приостановлены.') + (!site.enabled && live(site) ? button('Включить сайт', 'enable', { disabled: !['ok', 'expiring'].includes(site.https), primary: true }) : ''));
    if (!compatible(site) || dirty(m)) return card(hint('Для публикации нужен настроенный сайт с актуальным модулем и сохранёнными параметрами.'));
    if (!m.releaseOffer && site.source === 'github' && site.release === bundles.signed.release && site.channel === site.publishedChannel) {
      return card(heading('Обновлений нет') + hint('Опубликован последний релиз ' + site.release + ' · ' + (site.channel === 'qa' ? 'QA' : 'Стабильный')) +
        (site.lastCheck ? hint('Последняя проверка · ' + site.lastCheck + ' · Обновлений нет') : '') +
        hint('Сервер проверяет GitHub и публикует новые релизы раз в час. Ручная проверка и публикация не меняют расписание.') +
        button('Проверить обновления', 'probe-release', { primary: true }));
    }
    return card(heading(m.releaseOffer ? 'Доступен релиз ' + m.releaseOffer.release : 'Проверка обновлений') +
      hint(site.source === 'folder' ? 'Ручная публикация из папки. Автопубликация отключена.' : 'Сервер публикует новые релизы каждый час.') +
      row(button(site.source === 'folder' ? 'Загрузить MSI и APK' : 'Проверить обновления', 'probe-release'), m.releaseOffer ? button('Опубликовать релиз', 'publish', { primary: true }) : ''));
  }
  function summary(m, site, record, embedded) {
    const details = live(site)
      ? card(row(`<strong class="${site.enabled ? 'ds-ok' : ''}">● ${site.enabled ? 'Сайт включён' : 'Сайт отключён'}</strong>`, hint(site.mode === 'full' ? 'Полный' : 'Лёгкий')) +
          row(`<strong class="ds-address">${esc(siteUrl(site))}</strong>`, visit('Открыть сайт', 'site', !site.enabled), copy('Копировать ссылку', 'site'))) +
        `<div class="ds-packages">${card(heading(site.release ? 'Публикация №' + site.sequence : 'Файлы ещё не опубликованы') + row('Windows · MSI', '<strong>' + esc(site.release || '—') + '</strong>') + row('Android · APK', '<strong>' + esc(site.release || '—') + '</strong>') + hint(site.release ? 'Канал · ' + (site.publishedChannel === 'qa' ? 'QA' : 'Стабильный') : 'Добавьте первый комплект.'))}${canManage(record) ? releasePanel(site, m) : ''}</div>`
      : card(heading(site.legacy ? 'Обнаружен прежний сайт MIGA' : site.verified ? 'Сайт ещё не настроен' : 'Проверка состояния сайта') + hint(site.legacy ? 'Откройте полную настройку для замены сайта.' : site.verified ? 'Укажите адрес, чтобы настроить публикацию релизов.' : ''));
    return `<div class="ds-heading">${button('‹ Назад', 'close', embedded ? { test: 'sv-modal-cancel' } : {})}<div><h2 data-testid="sv-dialog-title">Сайт загрузок</h2>${hint('MIGA · ' + record.displayName + (record.hasSsh ? ' · SSH · владелец' : ' · Администратор'))}</div></div>${details}` +
      (canManage(record) ? card(row(!compatible(site) && live(site) ? button('Обновить сайт', 'module') : live(site) ? '<div class="ds-module"><strong>Модуль сайта · ' + esc(site.moduleVersion) + '</strong>' + hint('Установлена актуальная версия') + '</div>' : '', button(live(site) ? 'Полная настройка…' : site.verified ? 'Настроить сайт' : 'Проверить снова', 'full', { primary: !live(site) }))) : card(hint('Для изменения настроек подключитесь к серверу с правами владельца.'))) +
      (live(site) ? '<details><summary>Подробнее</summary>' + hint(httpsStates[site.https] || httpsStates.unknown) + button('Проверить состояние', 'check') + '</details>' : '');
  }
  function advanced(m, site) {
    let content = '';
    switch (m.tab) {
      case 'site': content = card(heading('Сайт') + field('Адрес HTTPS', 'address', m.draft.address) + hint('Укажите домен. Проверим сертификат перед включением.') + select('Режим', 'mode', m.draft.mode, { light: 'Лёгкий', full: 'Полный' }) + hint('Лёгкий — скачивание файлов. Полный — с кабинетом владельца.')) +
        card(row(button('Проверить HTTPS', 'https'), button('Проверить состояние', 'check'), button('Проверка без изменений', 'preview', { disabled: !compatible(site) }))); break;
      case 'updates': content = card(heading('Обновления') + select('Источник', 'source', m.draft.source, { github: 'Официальный', folder: 'С устройства' }) +
        hint(m.draft.source === 'folder' ? (m.folder ? 'Windows · ' + m.folder.msi + ' · Android · ' + m.folder.apk : 'Подписанный набор MSI и APK · папка не выбрана') : 'GitHub Releases · Nspection/miga. Сервер публикует новые релизы каждый час.') +
        select('Канал', 'channel', m.draft.channel, { qa: 'qa', stable: 'stable' }) + hint('Опубликованные файлы сохранятся до следующей публикации.')) + releasePanel(site, m) +
        (live(site) ? '<details><summary>Адрес обновлений</summary>' + card(row(readonly(site.address + '/miga/manifest.json', 'Адрес обновлений'), copy('Копировать адрес', 'manifest'))) + '</details>' : ''); break;
      case 'owner': content = card(heading('Доступ владельца') + (live(site) && site.mode === 'full' ?
        '<label class="ds-field"><span>Логин владельца</span>' + readonly(site.ownerLogin, 'Логин владельца') + '</label>' + hint(loginUrl(site)) + hint('При смене пароля двухфакторная проверка сохранится, остальные сеансы завершатся.') +
        row(copy('Копировать адрес входа', 'login'), button('Получить доступ', 'access', { disabled: !compatible(site) || dirty(m) }), visit('Войти на сайт', 'login', false)) : hint(live(site) ? 'Для кабинета владельца сохраните полный режим сайта.' : 'Сначала настройте сайт.'))); break;
      case 'advanced': content = '<fieldset ' + (dirty(m) ? 'disabled' : '') + '>' +
        card(heading('Дополнительно') + row(site.enabled ? button('Отключить сайт…', 'disable', { disabled: !live(site) }) : button('Включить сайт', 'enable', { disabled: !live(site) || !['ok','expiring'].includes(site.https) }), button('Очистить кэш', 'clear-cache', { disabled: !live(site) || !compatible(site) }), site.source === 'folder' ? button('Загрузить MSI и APK', 'probe-release') : '') +
        hint('Для ручной публикации выберите «С устройства» на вкладке «Обновления» и сохраните настройки.')) + card(heading('Журнал') + button('Журнал', 'journal')) +
        '<details><summary>Управление сайтом и службой</summary>' + card(hint(!live(site) ? 'Сайт ещё не настроен.' : site.enabled ? 'Сайт включён. Загрузки доступны.' : 'Сайт отключён. Загрузки временно недоступны. Сайт, публикации и настройки сохранены.') +
        row(readonly(siteUrl(site), 'Ссылка для скачивания'), copy('Копировать ссылку на скачивание', 'download')) + (!compatible(site) ? button('Обновить сайт', 'module') : '')) + '</details>' +
        card(heading('Удаление сайта') + hint('Данные и публикации перенесутся в закрытый архив на VPS. VPN и другие сайты сохранятся.') + button('Удалить сайт…', 'remove', { disabled: !live(site) || !compatible(site) }), 'ds-danger') + '</fieldset>'; break;
    }
    return `<div class="ds-heading">${button('‹ Назад', 'summary')}<h2>Полная настройка</h2></div><p class="ds-dirty" ${dirty(m) ? '' : 'hidden'}>Есть несохранённые изменения</p><div class="ds-tabs" role="tablist" aria-label="Настройки сайта">${Object.entries(tabs).map(([key, label]) => `<button type="button" role="tab" aria-selected="${m.tab === key}" data-action="1412-sv-site-view" data-op="tab" data-tab="${key}" data-testid="sv-site-tab-${key}">${esc(label)}</button>`).join('')}</div>${content}`;
  }
  function ownerResult(m, site) {
    if (!m.owner) return '';
    return card(heading('Владелец сайта') + hint('Сохраните данные сейчас. После закрытия пароль больше не покажем.') +
      row(readonly(loginUrl(site), 'Адрес входа'), copy('Копировать адрес входа', 'login')) +
      row(readonly(m.owner.login, 'Логин владельца'), copy('Копировать логин', 'ownerLogin')) +
      row(readonly(m.revealed ? m.owner.password : '••••••••••••••••', 'Пароль владельца'), button(m.revealed ? 'Скрыть' : 'Показать', 'toggle-owner-password'), copy('Копировать пароль', 'password')) +
      row(button('Данные сохранены', 'owner-saved'), visit('Войти на сайт', 'login', false)));
  }
  function childView(m, site) {
    const c = m.child;
    if (!c) return '';
    let extra = '';
    if (c.kind === 'owner-first') extra = field('Логин', 'login', c.login) + hint('От 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание.') +
      field('Пароль', 'password', c.password, c.show ? 'text' : 'password') + hint('От 12 до 72 байт. Пароль не попадёт в журнал, трекер и команды и не сохраняется в приложении.') + button(c.show ? 'Скрыть' : 'Показать', 'toggle-owner-password');
    if (c.kind === 'remove') extra = field('Для подтверждения введите адрес сайта: ' + siteUrl(site), 'answer', c.answer);
    if (c.kind === 'folder') extra = select('Папка', 'folder', c.folder, { signed: 'MSI, APK и подписанный манифест', missing: 'Только MSI', invalid: 'MSI и APK с повреждённым манифестом' });
    const cancel = ['journal', 'link'].includes(c.kind) ? '' : button('Отмена', 'dialog-cancel');
    return `<div class="ds-child-overlay"><section class="ds-child" role="dialog" aria-modal="true" aria-label="${esc(c.title)}" data-testid="sv-site-dialog"><h3>${esc(c.title)}</h3>${c.message ? '<p class="ds-dialog-copy">' + esc(c.message) + '</p>' : ''}${extra}${c.error ? '<p class="ds-error" role="alert">' + esc(c.error) + '</p>' : ''}<div class="ds-footer">${cancel}${button(c.accept, 'dialog-submit', { primary: true, disabled: c.kind === 'remove' && c.answer !== siteUrl(site) })}</div></section></div>`;
  }
  function render(state, m, embedded = false) {
    const record = find(state, m);
    if (!record) return '';
    const { site } = record;
    const footer = m.job ? button('Прекратить ожидание', 'cancel-operation') :
      m.page === 'full' ? row(button(!site.verified ? 'Проверить снова' : live(site) ? 'Сохранить настройки' : 'Установить сайт', 'save', { primary: true }),
        button('Закрыть', 'summary', { test: 'sv-modal-cancel' })) : embedded ? '' : button('Закрыть', 'close', { test: 'sv-modal-cancel' });
    const header = embedded ? '' : `<header class="ds-title"><b aria-hidden="true">M</b><span>MIGA · ${esc(record.displayName)}</span>${button('×', 'close', { test: 'sv-site-title-close' })}</header>`;
    const view = m.page === 'summary' ? summary(m, site, record, embedded) : advanced(m, site);
    return `<div class="${embedded ? 'ds-embedded' : 'ds-overlay'}" data-testid="sv-site-window"><section class="ds-window" ${embedded ? '' : 'role="dialog" aria-modal="true"'} aria-label="Сайт загрузок" data-testid="sv-dialog" data-dialog-type="site-manager">${header}<div class="ds-body" data-testid="sv-site-body"><fieldset ${m.job || m.child ? 'disabled' : ''}>${view}${ownerResult(m, site)}</fieldset></div><div class="ds-status" data-testid="sv-site-status" role="status">${esc(m.operation || site.status || '')}</div>${m.error ? '<div class="ds-error" role="alert">' + esc(m.error) + '</div>' : ''}${m.job ? '<progress aria-label="Выполнение операции"></progress>' : ''}${footer ? '<footer class="ds-footer">' + footer + '</footer>' : ''}${childView(m, site)}</section></div>`;
  }
  M.win1412downloadsite = { open, render, handleAction, handleChange, requestLeave, completeNow, normalizeOrigin, setNotifier(fn) { notify = fn; } };
})(globalThis);
