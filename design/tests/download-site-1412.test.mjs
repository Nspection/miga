import assert from 'node:assert/strict';
import test from 'node:test';
import '../src/win1412/download-site.js';

const D = globalThis.MigaDesign.win1412downloadsite;
function setup(config = {}) {
  const record = { id: 'west', displayName: 'Запад', site: { ...config }, hasSsh: true, owners: ['root'], settings: { maxSessions: 64 } };
  const state = { serversAdmin: { records: [record, { id: 'east', site: { address: 'https://other.example.test' } }] } };
  const m = state.serversAdmin.modal = D.open(state, record);
  const action = (op, data = {}) => D.handleAction(state, '1412-sv-site-view', { dataset: { op, ...data } });
  const field = (field, value) => D.handleChange(state, { dataset: { change: '1412-sv-site-field', field }, value });
  return { state, record, m, action, field, done: () => D.completeNow(state, m), view: () => D.render(state, m) };
}

test('Первое открытие, проверка, профиль «Полный» и данные владельца', () => {
  const t = setup({ enabled: false });
  assert.match(t.view(), /Проверка состояния сайта/);
  t.action('full'); t.done();
  t.action('full');
  assert.match(t.view(), /Полная настройка/);
  t.field('address', 'http://site.example.test'); t.action('save');
  assert.match(t.m.error, /https:\/\//);
  t.field('address', 'https://site.example.test');
  t.field('mode', 'full'); t.action('preview'); t.done();
  assert.equal(t.record.site.configured, false);
  assert.match(t.m.operation, /Изменений нет/);
  t.action('save'); t.action('dialog-submit');
  assert.equal(t.m.child.kind, 'owner-first');
  t.field('password', 'short'); t.action('dialog-submit');
  assert.match(t.m.child.error, /12 до 72 байт/);
  t.action('dialog-cancel');
  assert.equal(t.record.site.configured, false);
  t.action('save'); t.action('dialog-submit'); t.action('dialog-submit'); t.done();
  assert.equal(t.record.site.enabled, true);
  assert.equal(t.record.site.mode, 'full');
  assert.ok(t.m.owner.password);
  assert.ok(!JSON.stringify(t.record.site).includes(t.m.owner.password));
  t.action('copy', { value: 'password' });
  assert.equal(t.state.serversAdmin.clipboard, t.m.owner.password);
  t.action('owner-saved'); assert.equal(t.m.owner, null);
});

test('Источник сохраняется после подтверждения и публикация сохраняет предыдущий комплект при ошибке', () => {
  const t = setup({ address: 'https://site.example.test', https: 'ok', release: '1.4.11', sequence: 2 });
  t.action('full'); t.action('tab', { tab: 'updates' });
  t.field('source', 'folder'); t.field('channel', 'qa');
  t.action('summary'); assert.equal(t.m.child.kind, 'discard-summary');
  t.action('dialog-cancel'); assert.equal(t.m.page, 'full');
  t.action('save'); assert.equal(t.m.child.kind, 'source');
  t.action('dialog-submit'); t.done();
  assert.equal(t.record.site.source, 'folder'); assert.equal(t.record.site.channel, 'qa');
  t.action('probe-release'); t.field('folder', 'missing'); t.action('dialog-submit');
  assert.equal(t.m.error, 'Не найден APK для Android.');
  t.action('probe-release'); t.action('dialog-submit'); t.done();
  t.record.site.nextFailure = { operation: 'publish', message: 'Контрольная сумма не совпала.' };
  t.action('publish'); t.action('dialog-submit'); t.done();
  assert.equal(t.record.site.release, '1.4.11');
  assert.equal(t.record.site.sequence, 2);
  t.action('publish'); t.action('dialog-submit'); t.done();
  assert.equal(t.record.site.release, '1.4.12');
  assert.equal(t.record.site.publishedChannel, 'qa'); assert.equal(t.record.site.sequence, 3);
});

test('Включение, отключение и архив требуют своих подтверждений', () => {
  const t = setup({ address: 'https://site.example.test', https: 'ok', release: '1.4.12' });
  const peer = structuredClone(t.state.serversAdmin.records[1]);
  t.action('full'); t.action('tab', { tab: 'advanced' });
  t.action('disable'); t.action('dialog-cancel'); assert.equal(t.record.site.enabled, true);
  t.action('disable'); t.action('dialog-submit'); t.done(); assert.equal(t.record.site.enabled, false);
  t.record.site.https = 'expired'; t.action('enable'); assert.equal(t.m.child, null);
  t.record.site.https = 'ok'; t.action('enable'); t.action('dialog-submit'); t.done();
  t.action('remove'); t.field('answer', 'https://site.example.test'); t.action('dialog-submit');
  assert.equal(t.record.site.configured, true);
  t.field('answer', 'https://site.example.test/miga/'); t.action('dialog-submit'); t.done();
  assert.equal(t.record.site.configured, false);
  assert.match(t.m.operation, /Архив на VPS/);
  assert.equal(t.record.settings.maxSessions, 64);
  assert.deepEqual(t.state.serversAdmin.records[1], peer);
});

test('Остановка ожидания, повторная проверка и восстановление существующего владельца', () => {
  const t = setup({ address: 'https://site.example.test', https: 'ok', mode: 'full', ownerLogin: 'owner-existing' });
  t.action('full'); t.action('tab', { tab: 'owner' }); t.action('access');
  t.action('dialog-submit'); t.action('cancel-operation');
  assert.equal(t.done(), false);
  assert.equal(t.m.owner, null);
  assert.equal(t.record.site.verified, false);
  t.action('check'); t.done(); assert.equal(t.record.site.verified, true);
  t.action('access'); t.action('dialog-submit'); t.done();
  assert.equal(t.m.owner.login, 'owner-existing');
  t.action('close'); assert.equal(t.m.child.kind, 'close-secret');
  t.action('dialog-cancel'); assert.ok(t.m.owner);
  t.action('close'); t.action('dialog-submit'); assert.equal(t.state.serversAdmin.modal, null);
});

test('Адрес проверяется без запросов и нормализуется', () => {
  assert.equal(D.normalizeOrigin('https://Example.TEST/'), 'https://example.test');
  for (const address of ['http://site.example.test', 'https://user@site.example.test', 'https://site.example.test:8080', 'https://site.example.test/url', 'https://localhost', 'https://127.0.0.1']) {
    assert.throws(() => D.normalizeOrigin(address), Error, address);
  }
});

test('Смена прав в ходе операции и ошибка порта оставляют прежние параметры', () => {
  const caps = { site_transfer: true, site_status: true };
  globalThis.MigaDesign.win1412adminconditions = {
    activeChannel: () => ({ kind: 'direct' }),
    supports: (_record, feature) => !!caps[feature]
  };
  try {
    const t = setup({ address: 'https://site.example.test', https: 'ok', preflightError: 'port_443_busy' });
    t.action('full'); t.action('preview'); t.done();
    assert.match(t.m.error, /Порт 443 занят/);
    t.field('address', 'new.example.test'); t.action('save'); t.action('dialog-submit');
    assert.equal(t.record.site.address, 'https://site.example.test');
    delete t.record.site.preflightError;
    t.action('save'); t.action('dialog-submit');
    caps.site_transfer = false;
    t.done();
    assert.equal(t.record.site.address, 'https://site.example.test');
    assert.match(t.m.error, /Операция не подтверждена/);
    t.action('save'); assert.equal(t.m.child, null);
    caps.site_transfer = true;
    t.action('save'); t.action('dialog-submit'); t.done();
    assert.equal(t.record.site.address, 'https://new.example.test');
  } finally {
    delete globalThis.MigaDesign.win1412adminconditions;
  }
});
