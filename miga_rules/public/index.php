<?php
declare(strict_types=1);
$source = is_file(__DIR__ . '/src/repository.php') ? __DIR__ . '/src' : __DIR__ . '/../src';
require $source . '/repository.php';

require $source . '/views.php';
require $source . '/account.php';
require $source . '/recovery.php';
require $source . '/recovery-views.php';
require $source . '/admin.php';
$nonce = base64_encode(random_bytes(18));
ini_set('display_errors', '0');
header("Content-Security-Policy: default-src 'self'; script-src 'nonce-$nonce'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'; object-src 'none'");
securityHeaders();
if (FTP_LAYOUT) session_name('MIGA' . substr(hash('sha256',__DIR__),0,20));
session_start(['gc_maxlifetime'=>IDLE_SECONDS,'use_only_cookies'=>true, 'cookie_httponly' => true, 'cookie_samesite' => 'Lax', 'use_strict_mode' => true,
    'cookie_secure' => !empty($_SERVER['HTTPS']) && $_SERVER['HTTPS'] !== 'off']);
if (sessionExpired($_SESSION, time())) renewSession(['message'=>'Сеанс завершён. Войдите заново.']);
$_SESSION['csrf'] ??= bin2hex(random_bytes(32));
if ($_SERVER['REQUEST_METHOD'] === 'GET' && isset($_GET['captcha'])) serveCaptcha($_GET['captcha']);

function h(string|int $s): string {
    return htmlspecialchars((string)$s, ENT_QUOTES | ENT_SUBSTITUTE, 'UTF-8');
}

function field(string $key, string $label, string $type = 'text', string $value = '', bool $required = true, string $autocomplete = ''): void {
    echo '<label>',h($label),'<input name="',h($key),'" type="',h($type),'" value="',h($value),'"',
        $autocomplete !== '' ? ' autocomplete="' . h($autocomplete) . '"' : '', $required ? ' required' : '', '></label>';
}

function form(string $action): void {
    echo '<form method="post"><input type="hidden" name="csrf" value="',h($_SESSION['csrf']),
        '"><input type="hidden" name="action" value="',h($action),'">';
}

function selectBox(string $key, string $label, array $options, string $selected): void {
    echo '<label><span>',h($label),'</span><select name="',h($key),'">';
    foreach ($options as $key => $title) echo '<option value="',h($key),'"', $selected === $key ? ' selected' : '', '>',h($title),'</option>';
    echo '</select></label>';
}

function submit(string $title): void {
    echo '<button>',h($title),'</button></form>';
}

function param(string $key): string {
    $value = $_POST[$key] ?? '';
    ensure(is_string($value));
    return $value;
}

function go(string $page, string $message = '', string $section = ''): never {
    $_SESSION['message'] = $message;
    header('Location: ?p=' . rawurlencode($page) . ($section === '' ? '' : '&section=' . rawurlencode($section)), true, 303);
    exit;
}

function credentials(bool $repeat, string $initialName = ''): void {
    $name = is_string($_POST['name'] ?? null) ? $_POST['name'] : $initialName;
    field('name', 'Имя пользователя', 'text', $name, autocomplete:'username');
    field('password', $repeat ? 'Пароль от 12 до 72 байт' : 'Пароль', 'password',
        autocomplete:$repeat ? 'new-password' : 'current-password');
    if ($repeat) field('repeat', 'Повторите пароль', 'password', autocomplete:'new-password');
}

function accountPassword(): string {
    ensure(param('password') === param('repeat'), 'Пароли не совпадают');
    return param('password');
}

function migrationFields(): void {
    echo '<details class="migration"><summary>Отдельный пользователь для установки и обновлений</summary>',
        '<p>Оставьте поля пустыми, если основной пользователь может создавать таблицы.</p>';
    field('migration_user', 'Пользователь MySQL', 'text', '', false, 'off');
    field('migration_password', 'Пароль MySQL', 'password', '', false, 'off');
    echo '</details>';
}

function migrationAccount(array $config): array {
    $user = trim(param('migration_user'));
    if ($user !== '') {
        $config['user'] = $user;
        $config['password'] = param('migration_password');
    } else ensure(param('migration_password') === '', 'Укажите имя пользователя для установки.');
    return $config;
}

function setup(string $action): void {
    ensure(extension_loaded('pdo_mysql'), 'Включите расширение PHP PDO MySQL в панели хостинга.');
    ensure(is_writable(dirname(CONFIG)), 'Разрешите PHP запись в папку сайта на время установки.');
    if ($action === 'check') {
        $config = ['host'=>trim(param('host')), 'port'=>(int)param('port'), 'database'=>trim(param('database')),
            'user'=>trim(param('user')), 'password'=>param('dbpassword'), 'prefix'=>tablePrefix(param('prefix'))];
        try { checkFreeTables(connectDb($config)); }
        catch (PDOException) { throw new InvalidArgumentException('Не удалось подключиться к MySQL. Проверьте сервер, базу и данные пользователя.'); }
        renewSession(['setup'=>['config'=>$config, 'until'=>time()+900]]);
        go('admin-account');
    }
    if ($action === 'install') {
        ensure(($_SESSION['setup']['until'] ?? 0) > time(), 'Заново проверьте подключение');
        $config = $_SESSION['setup']['config'];
        $admin = trim(param('name'));
        try { install($config, migrationAccount($config), $admin, accountPassword(), param('mode')); }
        catch (PDOException) { throw new InvalidArgumentException('Проверьте права MySQL на создание таблиц и внешних ключей и доступ рабочего пользователя.'); }
        renewSession(['first_login'=>$admin]);
        go('login', 'Репозиторий установлен. Введите пароль администратора, заданный на втором шаге.');
    }
    echo '<h1>Установка M.I.G.A.</h1>';
    if (($_GET['p'] ?? '') === 'admin-account' && ($_SESSION['setup']['until'] ?? 0) > time()) {
        $config = $_SESSION['setup']['config'];
        echo '<p>Шаг 2 из 2 · Администратор</p><small>База ',h($config['database']),' · Префикс ',h($config['prefix']),'</small>';
        form('install');
        credentials(true);
        selectBox('mode', 'Регистрация', MODES, 'moderated');
        migrationFields();
        echo '<a href="?">Изменить подключение</a>';
        submit('Установить');
        return;
    }
    echo '<p>Шаг 1 из 2 · Подключение к MySQL</p>';
    form('check');
    field('host', 'Сервер', 'text', 'localhost');
    field('port', 'Порт', 'number', '3306');
    field('database', 'База данных');
    field('user', 'Пользователь MySQL', autocomplete:'off');
    field('dbpassword', 'Пароль MySQL', 'password', autocomplete:'off');
    field('prefix','Префикс таблиц','text','miga_');
    echo '<small>Для каждого сайта в одной базе выберите свой префикс. Например, miga_ и forum_.</small>';
    submit('Проверить подключение');
}

function handle(PDO $db, string $action, ?array $user, int $version): void {
    if ($action === '') return;
    if ($version === SCHEMA || ($version >= 4 && $version < SCHEMA && in_array($action, ['login','verify'], true)))
        handleAccount($db, $action, $user, $version);
    if ($action === 'login' && $version < 4) {
        $row = sql($db, "SELECT id,password_hash FROM miga_users WHERE name=? AND admin=1 AND state='active'", [trim(param('name'))])->fetch();
        ensure($row && password_verify(param('password'), $row['password_hash']), 'Требуется вход администратора');
        renewSession(['upgrade_user'=>$row['id'],'upgrade_until'=>time()+300]);
        go('upgrade');
    }
    if ($action === 'logout') {
        if ($version === SCHEMA && $user) recordEvent($db, 'logout', (int)$user['id']);
        renewSession();
        go('catalog');
    }
    if ($action === 'upgrade') {
        ensure(!empty($user['admin']) && param('backup') === 'yes' && $version < SCHEMA);
        $migrator = connectDb(migrationAccount(require CONFIG));
        migrate($migrator, schema($migrator));
        recordEvent($migrator, 'upgrade', (int)$user['id']);
        renewSession();
        go('login', 'База обновлена до версии ' . SCHEMA . '. Войдите заново.');
    }
    ensure($version === SCHEMA);
    handleRecovery($db, $action, $user);
    if ($action === 'register') {
        if (captchaOptions($db)['registration']) checkCaptcha('register');
        throttle($db, 'register', origin(), 5, 3600);
        $name = trim(param('name'));
        $state = registerUser($db, $name, accountPassword(), $_SESSION['invite'] ?? '');
        unset($_SESSION['invite']);
        $message = $state === 'active' ? 'Теперь можно войти.' : 'Заявка отправлена администратору.';
        go('login', $message);
    }
    ensure($user !== null, 'Войдите в учётную запись');
    if ($action === 'publish') {
        throttle($db, 'publish', (string)$user['id'], 30, 3600);
        publish($db, (int)$user['id'], trim(param('name')), param('platform'), $_POST, (int)param('id'), (int)param('version'));
        recordEvent($db, 'publish', (int)$user['id'], (int)param('id') ?: (int)$db->lastInsertId());
        go('catalog', 'Список опубликован');
    }
    ensure(!empty($user['admin']), 'Нет прав администратора');
    if ($action === 'settings') {
        ensure(isset(MODES[param('mode')]));
        foreach (array_keys(CLIENTS) as $platform) {
            $url = param($platform);
            ensure($url === '' || (strlen($url) <= 1024 && filter_var($url, FILTER_VALIDATE_URL) &&
                parse_url($url, PHP_URL_SCHEME) === 'https' && parse_url($url, PHP_URL_USER) === null), 'Нужна HTTPS-ссылка');
        }
        ensure(param('captcha_settings') === '1', 'Обновите страницу настроек.');
        $db->beginTransaction();
        try {
            sql($db, 'UPDATE miga_settings SET registration=?,windows_url=?,android_url=? WHERE id=1',
                [param('mode'),param('windows'),param('android')]);
            sql($db, 'UPDATE miga_captcha SET registration=?,login=? WHERE id=1',
                [(int)(param('captcha_registration') === '1'),(int)(param('captcha_login') === '1')]);
            recordEvent($db, 'settings', (int)$user['id']);
            $db->commit();
        } catch (Throwable $e) {
            if ($db->inTransaction()) $db->rollBack();
            throw $e;
        }
        go('admin', 'Настройки сохранены', 'settings');
    }
    if ($action === 'invite') {
        throttle($db, 'invite', (string)$user['id'], 30, 3600);
        $token = bin2hex(random_bytes(32));
        sql($db, 'INSERT INTO miga_invites(digest,expires) VALUES(?,DATE_ADD(UTC_TIMESTAMP(), INTERVAL 7 DAY))', [hash('sha256', $token)]);
        recordEvent($db, 'invite', (int)$user['id']);
        $_SESSION['new_invite'] = $token;
        go('admin');
    }
    if ($action === 'review') {
        ensure(in_array(param('decision'), ['active','rejected'], true));
        $review = sql($db, "UPDATE miga_users SET state=? WHERE id=? AND state='pending' AND admin=0", [param('decision'),(int)param('id')]);
        ensure($review->rowCount() === 1, 'Заявка уже обработана или не найдена');
        recordEvent($db, 'review.' . param('decision'), (int)$user['id'], (int)param('id'));
        go('admin', 'Решение сохранено');
    }
    throw new InvalidArgumentException('Неизвестное действие');
}

function page(PDO $db, string $page, ?array $user, int $version): void {
    if ($page === 'verify' && $version >= 4 && $version <= SCHEMA) { verificationPage($db, $version); return; }
    if ($version !== SCHEMA) $page = !empty($user['admin']) ? 'upgrade' : 'login';
    if (in_array($page,['forgot','reset'],true)) { recoveryPage($db,$page); return; }
    if ($page === 'security') { header('Location: ?p=account', true, 303); exit; }
    if ($page === 'account') {
        if (!$user) { header('Location: ?p=login', true, 303); exit; }
        accountPage($db, $user); return;
    }
    if ($page === 'audit') { auditPage($db, $user); return; }
    $publishAfterLogin = $page === 'publish' && !$user;
    if ($publishAfterLogin) $page = 'login';
    if ($page === 'login') {
        echo '<h1>Войти</h1>';
        if ($version !== SCHEMA) echo '<p>Для обновления базы войдите как администратор.</p>';
        if ($publishAfterLogin) echo '<p>Войдите, чтобы опубликовать список правил.</p>';
        form('login');
        if ($publishAfterLogin) echo '<input type="hidden" name="next" value="publish">';
        credentials(false, $_SESSION['first_login'] ?? '');
        unset($_SESSION['first_login']);
        if ($version >= 5 && $version <= SCHEMA && captchaOptions($db)['login'] && loginCaptchaRequired($db)) captchaField('login');
        submit('Войти');
        if ($version === SCHEMA) echo '<div class="auth-links"><a href="?p=forgot">Забыли пароль?</a><a href="?p=register">Зарегистрироваться</a></div>';
        return;
    }
    if ($page === 'upgrade') {
        ensure(!empty($user['admin']));
        echo '<h1>Обновление репозитория</h1>';
        if ($version === SCHEMA) { echo 'Установлена актуальная версия базы данных.'; return; }
        ensure($version < SCHEMA, 'Загрузите новую версию приложения');
        echo '<p>Шаг 1 из 2 · Версия базы ', $version, ' → ', SCHEMA, '</p>';
        form('upgrade');
        migrationFields();
        echo '<label><input type="checkbox" name="backup" value="yes" required> Резервная копия базы создана</label>';
        submit('Обновить');
        return;
    }
    $options = sql($db, 'SELECT * FROM miga_settings WHERE id=1')->fetch();
    if ($page === 'register') {
        echo '<h1>Регистрация</h1><p>',h(MODES[$options['registration']]),'</p>';
        ensure($options['registration'] !== 'invite' || isset($_SESSION['invite']), 'Откройте ссылку-приглашение');
        form('register');
        credentials(true);
        if (captchaOptions($db)['registration']) captchaField('register');
        submit('Зарегистрироваться');
    } elseif ($page === 'download') {
        echo '<h1>Скачать MIGA</h1>';
        $automatic = [];
        foreach (sql($db,'SELECT * FROM miga_downloads')->fetchAll() as $row)
            $automatic[(string)$row['platform']] = $row;
        $offers = [];
        foreach (CLIENTS as $key => $label) {
            $manual = trim((string)($options[$key.'_url'] ?? ''));
            $kind = $key === 'windows' ? 'MSI' : 'APK';
            if ($manual !== '') {
                $url = $manual;
                if (preg_match('~^https://localhost(?::[0-9]+)?(/downloads/[a-z0-9_.-]+\.(?:msi|apk))$~iD', $url, $match))
                    $url = $match[1];
                $offers[$key] = ['label'=>$label, 'kind'=>$kind, 'url'=>$url, 'release'=>null, 'channel'=>null];
                continue;
            }
            $row = $automatic[$key] ?? null;
            $autoUrl = is_array($row) ? (string)$row['url'] : '';
            if ($autoUrl !== '' && filter_var($autoUrl, FILTER_VALIDATE_URL) &&
                parse_url($autoUrl, PHP_URL_SCHEME) === 'https') {
                $offers[$key] = ['label'=>$label, 'kind'=>$kind, 'url'=>$autoUrl,
                    'release'=>(string)$row['release'], 'channel'=>(string)$row['channel']];
            }
        }
        $releases = array_values(array_unique(array_filter(array_column($offers, 'release'),
            fn($value) => is_string($value) && $value !== '')));
        $channels = array_values(array_unique(array_filter(array_column($offers, 'channel'),
            fn($value) => is_string($value) && $value !== '')));
        if ($offers) {
            $line = 'Прямые ссылки на MSI и APK из опубликованного подписанного выпуска. Кнопки скачивания ведут сразу на файл.';
            if ($releases) {
                $line = 'Подписанный выпуск <b>' . h(implode(', ', $releases)) . '</b>' .
                    ($channels ? ' · канал ' . h(implode(', ', array_map('strtoupper', $channels))) : '') .
                    '. Кнопки скачивания ведут сразу на файл.';
            }
            echo '<p class="share-line">', $line, '</p>';
        } else {
            echo '<p class="share-line">Прямые ссылки на MSI и APK из опубликованного подписанного выпуска.</p>';
        }
        if (!$offers) {
            echo '<section class="panel dl-empty"><span class="file">',icon('download'),'</span>',
                '<h2>Выпуск ещё не опубликован</h2>',
                '<p>Сайт работает, но подписанный выпуск ещё не опубликован. Кнопки MSI и APK появятся здесь автоматически после публикации — обновлять страницу вручную не нужно.</p>',
                '<a class="button secondary" href="?p=download">Обновить состояние</a></section>';
        } else {
            echo '<div class="downloads">';
            foreach (CLIENTS as $key => $label) {
                $kind = $key === 'windows' ? 'MSI' : 'APK';
                echo '<article class="panel"><span class="file ',$key,'">',icon($key),'</span><div><h2>MIGA для ',h($label),'</h2>';
                if (isset($offers[$key])) {
                    $offer = $offers[$key];
                    $meta = $offer['kind'];
                    if ($offer['release'] !== null && $offer['release'] !== '')
                        $meta .= ' · Версия ' . $offer['release'];
                    if ($offer['channel'] !== null && $offer['channel'] !== '')
                        $meta .= ' · канал ' . strtoupper($offer['channel']);
                    echo '<div class="dl-meta">',h($meta),'</div></div>',
                        '<a class="button" href="',h($offer['url']),'" download>',icon('download'),'Скачать ',h($kind),'</a>';
                    $name = '';
                    $path = parse_url($offer['url'], PHP_URL_PATH);
                    if (is_string($path)) {
                        $candidate = basename($path);
                        if (preg_match('/^[A-Za-z0-9][A-Za-z0-9._-]{0,120}$/D', $candidate)) $name = $candidate;
                    }
                    echo '<div class="dl-note">Один клик — загрузка начинается сразу.',
                        ($name !== '' ? ' Файл: ' . h($name) : ''), '</div>';
                } else {
                    echo '<div class="dl-meta">',h($kind),'</div></div>',
                        '<div class="dl-note">Выпуск для этой платформы ещё не опубликован.</div>';
                }
                echo '</article>';
            }
            echo '</div>';
            if ($releases) {
                echo '<details class="panel release-notes" open><summary>',
                    h('Описание выпуска ' . implode(', ', $releases)), '</summary><div class="rn-body"><ul>',
                    '<li>Подписанный выпуск ',h(implode(', ', $releases)),
                    ($channels ? ' · канал ' . h(implode(', ', array_map('strtoupper', $channels))) : ''),
                    '.</li>';
                foreach ($offers as $offer) {
                    if ($offer['release'] !== null && $offer['release'] !== '')
                        echo '<li>',h($offer['kind']),' для ',h($offer['label']),' — версия ',h($offer['release']),'.</li>';
                }
                echo '</ul><p class="dl-meta">Файлы доступны по прямым ссылкам выше.</p></div></details>';
            }
            echo '<p class="dl-meta" style="margin:14px 0 18px">Установщики на этой странице не настраивают источник обновлений автоматически: адрес источника можно скопировать из карточек ниже.</p>';
        }
        publicShareCards();
    } elseif ($page === 'admin') {
        ensure(!empty($user['admin']), 'Нет доступа');
        adminPage($db,$user,$options);
    } elseif ($page === 'publish') {
        $id = (int)($_GET['id'] ?? 0);
        $row = $id ? sql($db, 'SELECT * FROM miga_lists WHERE id=? AND author_id=?',[$id,$user['id']])->fetch() : [];
        ensure($row !== false, 'Нет доступа к публикации');
        $values = $id ? json_decode($row['rules'], true, 8, JSON_THROW_ON_ERROR) : [];
        echo '<h1>', $id ? 'Новая версия списка' : 'Опубликовать список', '</h1>';
        echo '<div class="layout editor"><section class="panel">';
        form('publish');
        echo '<input type="hidden" name="id" value="',$id,'"><input type="hidden" name="version" value="',(int)($row['version'] ?? 0),'">';
        field('name','Название','text',$row['name'] ?? '');
        selectBox('platform','Платформа', $id ? [$row['platform'] => PLATFORMS[$row['platform']]] : PLATFORMS, $row['platform'] ?? 'windows');
        echo '<small>Универсальный список подходит для Windows и Android. В него можно добавить домены и публичные IPv4. Укажите по одному правилу в строке.</small>';
        echo '<label class="apps">Процессы Windows (.exe) или пакеты Android<textarea rows="4" name="apps" placeholder=" ">',h(implode("\n",$values['apps'] ?? [])),'</textarea></label>';
        foreach (['domains'=>'Доменные маски','ips'=>'IPv4, CIDR или диапазоны'] as $key=>$label)
            echo '<label>',h($label),'<textarea rows="4" name="',$key,'">',h(implode("\n",$values[$key] ?? [])),'</textarea></label>';
        submit('Опубликовать');
        echo '</section><aside class="panel"><h2>Мои публикации</h2>';
        if ($id) echo '<a class="more" href="?p=publish">',icon('plus'),'Новый список</a>';
        $mine = sql($db,'SELECT l.id,l.name,l.version,l.platform,
            (SELECT COUNT(*) FROM miga_imports i WHERE i.list_id=l.id) AS downloads
            FROM miga_lists l WHERE l.author_id=? ORDER BY l.id DESC',[$user['id']])->fetchAll();
        if (!$mine) echo '<p>Здесь появятся ваши списки. Выберите список, чтобы опубликовать новую версию.</p>';
        foreach ($mine as $item) {
            echo '<a class="mine" href="?p=publish&amp;id=',h($item['id']),'"><b>',h($item['name']),'</b>',
                '<small>',h(PLATFORMS[$item['platform']]),' · v',h($item['version']),' · Скачиваний ',h($item['downloads']),'</small>',icon('arrow'),'</a>';
        }
        echo '</aside></div>';
    } else showCatalog($db, $user);
}

$user = null;
$current = 'setup';
ob_start();
try {
    $action = '';
    if ($_SERVER['REQUEST_METHOD'] === 'POST') {
        ensure(hash_equals($_SESSION['csrf'], param('csrf')), 'Обновите страницу');
        $action = param('action');
    }
    if (!is_file(CONFIG)) setup($action);
    else {
        if (isset($_GET['invite']) && preg_match('/^[a-f0-9]{64}$/D', $_GET['invite'])) {
            $_SESSION['invite'] = $_GET['invite'];
            go('register');
        }
        $db = connectDb(require CONFIG);
        $version = schema($db);
        if ($version >= 4 && $version <= SCHEMA) $user = signedInUser($db);
        elseif (($_SESSION['upgrade_until'] ?? 0) > time())
            $user = sql($db, "SELECT id,name,admin FROM miga_users WHERE id=? AND admin=1 AND state='active'",
                [$_SESSION['upgrade_user']])->fetch() ?: null;
        $current = $_GET['p'] ?? 'catalog';
        try {
            handle($db, $action, $user, $version);
        } catch (InvalidArgumentException $e) {
            if ($version !== SCHEMA || !in_array($action, ['login','verify','register','reset'], true)) throw $e;
            http_response_code(400);
            $current = $action === 'login' && ($_POST['next'] ?? '') === 'publish' && !$user ? 'publish' : $action;
            echo '<p role="alert" class="form-error">',h($e->getMessage()),'</p>';
        }
        page($db, $current, $user, $version);
    }
} catch (Throwable $e) {
    $current = 'error';
    ob_clean();
    if ($e instanceof Throttled) header('Retry-After: ' . $e->retry);
    http_response_code($e instanceof Throttled ? 429 : ($e instanceof InvalidArgumentException ? 400 : 500));
    $back = match ($action) {
        'login','register','verify'=>'?p=' . $action,
        'install'=>'?p=admin-account',
        'begin','enable','disable','replace','change-password'=>'?p=account',
        'settings'=>'?p=admin&section=settings',
        'admin-reset','invite','review'=>'?p=admin',
        'reset'=>'?p=login',
        'publish'=>'?p=publish',
        'upgrade'=>'?p=upgrade',
        default=>'?'
    };
    echo '<h1>Действие не выполнено</h1><p>',h($e instanceof InvalidArgumentException || $e instanceof Throttled ? $e->getMessage() :
        ($e->getCode() === '23000' ? 'Такое имя уже занято' : 'Проверьте подключение к базе данных и параметры запроса')),
        '</p><a href="',h($back),'">Вернуться</a>';
}
$content = ob_get_clean();
?>
<!doctype html>
<html lang="ru">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title><?=h(match ($current) {
    'publish'=>'Публикации', 'admin'=>'Управление', 'download'=>'Скачать MIGA', 'login'=>'Вход',
    'account'=>'Личный кабинет', 'verify'=>'Подтверждение входа', 'audit'=>'Журнал безопасности',
    'forgot'=>'Восстановление пароля', 'reset'=>'Новый пароль',
    'register'=>'Регистрация', 'upgrade'=>'Обновление', 'setup'=>'Установка', default=>'Каталог правил'
})?> · M.I.G.A.</title>
<link rel="icon" type="image/x-icon" href="favicon.ico?v=2">
<link rel="stylesheet" href="style.css?v=10">
</head>
<body>
<?php navigation($current, $user); ?>
<main class="wrap<?=in_array($current, ['login','register','setup','upgrade','error','verify','account','forgot','reset'],true) || ($current === 'publish' && !$user) ? ' compact' : ''?>">
<?php if (!empty($_SESSION['message'])): ?>
    <div class="notice" role="status"><?=icon('tick')?><?=h($_SESSION['message'])?><button class="plain" type="button" aria-label="Закрыть"><?=icon('close')?></button></div>
<?php endif;
unset($_SESSION['message']);
echo $content; ?>
</main>
<script nonce="<?=h($nonce)?>">
document.querySelector('.notice button')?.addEventListener('click', event => event.currentTarget.closest('.notice').remove())
const linkToken = document.querySelector('input[name=token]')
if (linkToken && /^#[a-f0-9]{64}$/.test(location.hash)) {
    linkToken.value = location.hash.slice(1)
    history.replaceState(null, '', location.pathname + location.search)
}
for (const box of document.querySelectorAll('.issued-link')) {
    const input = box.querySelector('input')
    const button = box.querySelector('button')
    const label = button.querySelector('span')
    input.value = new URL(input.value, location.href).href
    input.addEventListener('click', () => input.select())
    button.hidden = false
    button.addEventListener('click', async () => {
        input.select()
        try {
            await navigator.clipboard.writeText(input.value)
            label.textContent = 'Скопировано'
        } catch {
            label.textContent = 'Скопируйте выделенную ссылку'
        }
    })
}
for (const box of document.querySelectorAll('.captcha')) {
    const button = box.querySelector('button')
    const image = box.querySelector('img')
    const field = box.querySelector('[name=captcha]')
    button.hidden = false
    image.onload = image.onerror = () => { button.disabled = false }
    button.addEventListener('click', () => {
        button.disabled = true
        const url = new URL(image.src)
        url.searchParams.set('v', Date.now())
        image.src = url
        field.value = ''
        field.focus()
    })
}
const source = document.querySelector('.source')
if (source) {
    const address = source.querySelector('input')
    const status = source.nextElementSibling
    address.value = new URL('.', location.href).href.replace(/\/$/, '')
    source.hidden = false
    address.addEventListener('click', () => address.select())
    source.querySelector('button').addEventListener('click', async () => {
        try {
            await navigator.clipboard.writeText(address.value)
            status.textContent = 'Адрес скопирован'
        } catch {
            address.select()
            status.textContent = 'Скопируйте выделенный адрес'
        }
    })
}
for (const box of document.querySelectorAll('.share-copy')) {
    const input = box.querySelector('input')
    const button = box.querySelector('button')
    const status = box.querySelector('[role=status]')
    if (!input || !button) continue
    if (location.protocol === 'https:') input.value = location.origin
    input.addEventListener('click', () => input.select())
    button.addEventListener('click', async () => {
        input.select()
        try {
            await navigator.clipboard.writeText(input.value)
            if (status) status.textContent = 'Скопировано'
        } catch {
            if (status) status.textContent = 'Не удалось скопировать. Адрес выделен — нажмите Ctrl+C.'
        }
    })
}
</script>
</body>
</html>
