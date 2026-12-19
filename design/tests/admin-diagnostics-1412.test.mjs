// Windows 1.4.12 modern diagnostics model checks (details, NTP, UDP progress/cancel/errors).
// Run: node design/tests/admin-diagnostics-1412.test.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
for (const m of ['tunnel', 'servers', 'admin-access', 'model', 'view', 'servers-view', 'admin-access-view', 'admin-diagnostics', 'routing', 'routing-view', 'settings', 'settings-view', 'exchange', 'exchange-view']) require('../src/win1412/' + m + '.js');
const M = globalThis.MigaDesign, N = M.win1412model, S = M.win1412servers, D = M.win1412admindiagnostics;
let pass = 0, fail = 0;
function test(name, fn) { try { fn(); pass++; console.log('PASS  ' + name); } catch (e) { fail++; console.log('FAIL  ' + name + '\n' + (e.stack || e)); } }
const st = () => N.createState('servers-admin-clients-dark');
const rec = (s) => s.serversAdmin.records[0];
const diag = (s) => rec(s).diag;
const act = (s, action, ds) => S.handleAction(s, action, { dataset: ds || {} });
const ch = (s, kind, value) => { const r = rec(s); return D.handleChange(s, { dataset: { change: kind }, value }); };
function open(s) { assert.equal(S.setAdminSection(s, 'diagnostics'), true); }
function step(s, n) { for (let i = 0; i < (n || 1); i++) D.advanceUdp(rec(s)); }

test('Современная диагностика открывается для сценария с access; статус и сеть читают поля сервера', () => {
  const s = st(), r = rec(s); open(s); assert.equal(D.isModern(s), true);
  const html = D.view(s, r); assert.match(html, /data-adm-modern="diagnostics"/); assert.equal(html.includes('adm-diag-udp-server'), true);
  assert.equal(diag(s).statusText, 'Служба запущена. Версия 1.4.4. Сеансов 3 из 64.');
  act(s, '1412-dg-network');
  assert.equal(diag(s).networkText, 'Интерфейс MIGA TUN\nОшибки UDP (приём / отправка): 0 / 2\nОшибки TUN (чтение / запись): 0 / 1\nОтправлено UDP · 1234   Записано TUN · 2048');
  diag(s).server.udp_sent = null; diag(s).server.tun_written = null; act(s, '1412-dg-network');
  assert.equal(diag(s).networkText.includes('Отправлено UDP'), false);
  // Счётчик сеансов следует за тем же источником, что и экран сеансов.
  S.setAdminSection(s, 'sessions'); act(s, '1412-adm-session-disconnect', { id: 'sess-alpha' }); act(s, '1412-adm-confirm-yes');
  assert.match(D.statusReport(r), /Сеансов 2 из 64\./);
});

test('Время: «состояние недоступно» → подтверждение NTP → запрос ≠ подтверждение → следующий опрос', () => {
  const s = st(); open(s); act(s, '1412-dg-time');
  assert.match(diag(s).timeText, /^Время сервера: 2026-12-18 12:00:00Z\nСинхронизация NTP: состояние недоступно\./);
  act(s, '1412-dg-sync'); assert.equal(diag(s).syncConfirm, true);
  const html = D.overlays(s); assert.match(html, /adm-diag-sync-dialog/); assert.match(html, /Запустить синхронизацию часов на сервере\?/);
  act(s, '1412-dg-sync-cancel'); assert.equal(diag(s).syncConfirm, false); assert.equal(diag(s).server.sync_request, '');
  act(s, '1412-dg-sync'); act(s, '1412-dg-sync-confirm');
  assert.equal(diag(s).syncConfirm, false); assert.equal(diag(s).timeText, 'Запрос принят. Нажмите «Проверить время», чтобы узнать результат.');
  act(s, '1412-dg-time'); assert.match(diag(s).timeText, /Синхронизация NTP: не подтверждена\. Команда синхронизации выполнена\./);
  diag(s).server.ntp_synchronized = true; diag(s).server.sync_request = ''; act(s, '1412-dg-time');
  assert.match(diag(s).timeText, /Синхронизация NTP: подтверждена\./);
  diag(s).server.sync_request = 'failed'; act(s, '1412-dg-time'); assert.match(diag(s).timeText, /завершилась с ошибкой/);
  act(s, '1412-dg-sync'); assert.equal(S.handleKey(s, 'Escape'), true); assert.equal(diag(s).syncConfirm, false);
});

test('UDP: диапазон 0/1024–65535, ошибки ввода и старт быстрой/Windows/серверной проверки', () => {
  const s = st(), r = rec(s); open(s);
  ch(s, '1412-dg-udp-low', '5'); act(s, '1412-dg-udp-windows');
  assert.equal(diag(s).udp.report, 'Укажите порт или диапазон от 1024 до 65535. Для автоматического выбора введите 0 без конца диапазона.');
  ch(s, '1412-dg-udp-low', '2000'); ch(s, '1412-dg-udp-high', '1999'); act(s, '1412-dg-udp-windows');
  assert.match(diag(s).udp.report, /Укажите порт или диапазон/); assert.equal(diag(s).udp.running, false);
  act(s, '1412-dg-udp-quick'); let ud = diag(s).udp;
  assert.equal(ud.running, true); assert.equal(ud.mode, 'quick'); assert.equal(ud.total, 1); assert.equal(ud.report, 'Проверяем UDP · Быстрая проверка · выполнено 0 из 1');
  D.cancelUdp(r); assert.equal(ud.report, 'Проверка отменена. Проверено портов · 0.');
  ch(s, '1412-dg-udp-low', '1024'); ch(s, '1412-dg-udp-high', '1024'); act(s, '1412-dg-udp-windows'); ud = diag(s).udp;
  assert.equal(ud.mode, 'windows'); assert.equal(ud.total, 1); assert.match(ud.endpoint, /Порт Windows · Windows 1024 ↔ 203\.0\.113\.10:2024/); D.cancelUdp(r);
  act(s, '1412-dg-udp-server'); ud = diag(s).udp; assert.equal(ud.mode, 'server'); assert.match(ud.endpoint, /Порт сервера · Windows 51000 ↔ 203\.0\.113\.10:1024/); D.cancelUdp(r);
});

test('UDP-прогресс: 0→total, счётчики доставки/ответа, итог и защита от повторного шага', () => {
  const s = st(), r = rec(s); open(s); ch(s, '1412-dg-udp-low', '1024'); ch(s, '1412-dg-udp-high', '1027'); act(s, '1412-dg-udp-windows');
  const ud = diag(s).udp; assert.equal(ud.total, 4); assert.equal(ud.batch, 1);
  step(s, 1); assert.equal(ud.tested, 1); assert.equal(ud.running, true);
  assert.match(ud.report, /Порт Windows · Windows 1024 ↔ .*:2024 · портов проверено 1 из 4/);
  assert.match(ud.report, /Клиент → сервер · 1 из 1/); assert.match(ud.report, /Сервер → клиент · 1 из 1/);
  step(s, 3); assert.equal(ud.tested, 4); assert.equal(ud.known, 4); assert.equal(ud.delivered, 4); assert.equal(ud.returned, 4); assert.equal(ud.sent, 4); assert.equal(ud.running, false);
  assert.match(ud.report, /портов проверено 4 из 4/);
  assert.equal(D.advanceUdp(r), false, 'после финиша шаги не меняют счётчики');
  // Крупный диапазон: виртуальные пачки, не 64512 таймеров; progress всё равно доходит до total.
  ch(s, '1412-dg-udp-low', '1024'); ch(s, '1412-dg-udp-high', '65535'); act(s, '1412-dg-udp-windows'); const big = diag(s).udp;
  assert.equal(big.total, 64512); assert.equal(big.batch, 8064); for (let i = 0; i < 8; i++) D.advanceUdp(r);
  assert.equal(big.tested, 64512); assert.equal(big.running, false);
});

test('UDP: отмена останавливает прогресс и сохраняет число уже проверенных портов', () => {
  const s = st(), r = rec(s); open(s); ch(s, '1412-dg-udp-low', '1200'); ch(s, '1412-dg-udp-high', '1203'); act(s, '1412-dg-udp-windows');
  step(s, 2); assert.equal(diag(s).udp.tested, 2); const id = diag(s).udp.jobId; assert.equal(D.cancelUdp(r), true);
  assert.equal(diag(s).udp.running, false); assert.equal(diag(s).udp.report, 'Проверка отменена. Проверено портов · 2.'); assert.notEqual(diag(s).udp.jobId, id);
  assert.equal(D.advanceUdp(r), false); assert.equal(diag(s).udp.tested, 2);
  assert.equal(act(s, '1412-dg-udp-cancel'), false); assert.equal(diag(s).udp.report, 'Проверка отменена. Проверено портов · 2.');
});

test('UDP: timeout, busy, port_unavailable, expired, socket и no_report дают точные тексты и завершают прогон', () => {
  const s = st(), r = rec(s); open(s); ch(s, '1412-dg-udp-low', '1500'); ch(s, '1412-dg-udp-high', '1501');
  const cases = { timeout: 'Истекло время ожидания. Нет подтверждённых данных о доставке.', probe_busy: 'Сервер уже выполняет проверки UDP. Повторите через несколько секунд.', probe_port_unavailable: 'Нет свободного порта сервера в этом диапазоне. Выберите другой диапазон.', probe_expired: 'Время проверки истекло. Нет подтверждённых данных о доставке.', socket: 'Не удалось открыть UDP-порт. Проверьте, свободен ли он.' };
  for (const [outcome, message] of Object.entries(cases)) {
    diag(s).nextUdpOutcome = outcome; act(s, '1412-dg-udp-windows'); assert.equal(diag(s).udp.running, true); D.advanceUdp(r);
    assert.equal(diag(s).udp.report, message, outcome); assert.equal(diag(s).udp.running, false, outcome);
  }
  diag(s).nextUdpOutcome = 'no_report'; act(s, '1412-dg-udp-windows');
  D.advanceUdp(r);
  assert.match(diag(s).udp.report, /Доставка на сервер не подтверждена\. Проверенный ответ не получен\./);
  assert.match(diag(s).udp.report, /Без отчёта сервера · 1/); assert.equal(diag(s).udp.known, 0); assert.equal(diag(s).udp.sent, 1);
  diag(s).nextUdpOutcome = '';
});

test('UDP: capability-гейты меняют кнопку/пояснение и источник отчёта', () => {
  const s = st(), r = rec(s); open(s); r.access.capabilities.udp_probe_port = false; r.access.capabilities.ssh_diagnostics = false;
  let html = D.view(s, r);
  assert.equal(html.includes('adm-diag-udp-server'), false); assert.match(html, /Для выбора порта сервера обновите MIGA на VPS или подключитесь по SSH\./);
  r.access.capabilities.udp_probe_port = true; r.access.capabilities.ssh_diagnostics = false; html = D.view(s, r);
  assert.equal(html.includes('adm-diag-udp-server'), true); assert.match(html, /Сервер выберет один свободный порт из диапазона\./);
  r.access.capabilities.ssh_diagnostics = true; html = D.view(s, r);
  assert.equal(html.includes('adm-diag-udp-server'), true); assert.equal(html.includes('Сервер выберет один свободный порт из диапазона.'), false);
  r.access.capabilities.udp_probe_report = false; ch(s, '1412-dg-udp-low', '1024'); ch(s, '1412-dg-udp-high', '1024'); act(s, '1412-dg-udp-quick');
  // quick ignores range; still no report capability must produce «Без отчёта сервера».
  assert.equal(diag(s).udp.mode, 'quick'); D.cancelUdp(r);
  ch(s, '1412-dg-udp-low', '1024'); ch(s, '1412-dg-udp-high', '1024'); act(s, '1412-dg-udp-windows'); D.advanceUdp(r);
  assert.match(diag(s).udp.report, /Без отчёта сервера · 1/); assert.equal(diag(s).udp.known, 0);
});

test('Уход с экрана отменяет активную проверку; после возврата доступны снова все кнопки', () => {
  const s = st(), r = rec(s); open(s); act(s, '1412-dg-udp-quick'); assert.equal(diag(s).udp.running, true);
  assert.equal(S.setAdminSection(s, 'sessions'), true); assert.equal(diag(s).udp.running, false); assert.match(diag(s).udp.report, /Проверка отменена/);
  S.setAdminSection(s, 'diagnostics'); const html = D.view(s, r); assert.equal(html.includes('adm-diag-udp-cancel'), false); assert.match(html, /Проверка отменена/);
});

test('Эталонный ref-invitations: первый экран прежний, но после обычного перехода modern-диагностика доступна', () => {
  const s = N.createState('ref-invitations'); const r = s.serversAdmin.records[0];
  assert.equal(!!r.diag, true); assert.equal(!!r.access, true);
  assert.equal(D.isModern(s), false); // adminSection ещё clients и экран не покидали
  S.adminBack(s); assert.equal(M.win1412adminaccess.hasModern(s), true);
  assert.equal(S.openSection(s, r, 'diagnostics'), true); assert.equal(D.isModern(s), true);
  assert.match(D.view(s, r), /Служба запущена\. Версия 1\.4\.4\./);
});

console.log(`\nИтого современная диагностика 1.4.12: ${pass}/${pass + fail} PASS`);
if (fail) process.exitCode = 1;
