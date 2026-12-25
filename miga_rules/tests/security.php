<?php
declare(strict_types=1);
require __DIR__ . '/../src/repository.php';

require_once __DIR__ . '/../src/captcha.php';
require_once __DIR__ . '/../src/recovery.php';

function check(bool $ok): void {
    if (!$ok) throw new RuntimeException('Security check failed at ' . debug_backtrace(DEBUG_BACKTRACE_IGNORE_ARGS, 1)[0]['line']);
}

function rejected(callable $test, string $type = InvalidArgumentException::class): void {
    try { $test(); }
    catch (Throwable $e) { if ($e instanceof $type) return; throw $e; }
    throw new RuntimeException('Expected rejection');
}

if (!function_exists('param')) {
    function param(string $key): string {
        $value = $_POST[$key] ?? '';
        return is_string($value) ? $value : '';
    }
}

function testCaptcha(PDO $db): void {
    $options = captchaOptions($db);
    check($options['registration'] && $options['login']);
    sql($db, 'UPDATE miga_captcha SET registration=0 WHERE id=1');
    migrate($db, 4);
    check(!captchaOptions($db)['registration'] && captchaOptions($db)['login']);
    sql($db, 'UPDATE miga_captcha SET registration=1 WHERE id=1');
    for ($i = 0; $i < 3; $i++) {
        check(!loginCaptchaRequired($db));
        loginFailed($db);
    }
    check(loginCaptchaRequired($db));
    sql($db,'UPDATE miga_limits SET expires=0 WHERE bucket=?',[bucketKey('captcha-login',origin())]);
    check(!loginCaptchaRequired($db));
    for ($i = 0; $i < 3; $i++) loginFailed($db);
    check(loginCaptchaRequired($db));
    clearLoginFailures($db);
    check(!loginCaptchaRequired($db));
    $id = newCaptcha('register');
    $code = issueCaptcha($id);
    $png = captchaPng($code);
    check(str_starts_with($png, "\x89PNG\r\n\x1a\n") && strlen($code) === 6);
    consumeCaptcha('register',$id,strtolower($code));
    rejected(fn()=>consumeCaptcha('register',$id,$code));
    $id = newCaptcha('login');
    $code = issueCaptcha($id);
    rejected(fn()=>consumeCaptcha('register',$id,$code));
    $id = newCaptcha('login');
    $code = issueCaptcha($id);
    $_SESSION['captchas'][$id]['until'] = time();
    rejected(fn()=>consumeCaptcha('login',$id,$code));
    $id = newCaptcha('verify');
    $code = issueCaptcha($id);
    do { $new = issueCaptcha($id); } while ($new === $code);
    rejected(fn()=>consumeCaptcha('verify',$id,$code));
    rejected(fn()=>consumeCaptcha('verify',$id,$new));
    rejected(fn()=>consumeCaptcha('login','',''));
}

function testRecovery(PDO $db): void {
    $name = 'RecoveryUser';
    $password = bin2hex(random_bytes(16));
    $next = bin2hex(random_bytes(16));
    rejected(fn()=>makeAccountLink($db,999999,'reset',1));
    sql($db,"INSERT INTO miga_users(name,password_hash,state) VALUES(?,?,'active')",[$name,password_hash($password,PASSWORD_DEFAULT)]);
    $id = (int)$db->lastInsertId();
    rejected(fn()=>makeAccountLink($db,$id,'confirm'));
    $first = makeAccountLink($db,$id,'reset',1);
    $link = makeAccountLink($db,$id,'reset',1);
    rejected(fn()=>finishAccountChange($db,'reset',$first,$next));
    rejected(fn()=>finishAccountChange($db,'reset',$link,$password));
    sql($db,'UPDATE miga_resets SET expires=0 WHERE user_id=?',[$id]);
    rejected(fn()=>finishAccountChange($db,'reset',$link,$next));
    $seed = bin2hex(random_bytes(16));
    [$epoch] = factorAction($db,'enable',$id,'',totp(totpSecret($id,$seed),intdiv(time(),30)),$seed);
    sql($db,'DELETE FROM miga_resets WHERE user_id=?',[$id]);
    $token = makeAccountLink($db,$id,'reset',1);
    rejected(fn()=>finishAccountChange($db,'reset','',$next));
    $newEpoch = finishAccountChange($db,'reset',$token,$next);
    check($newEpoch !== $epoch);
    rejected(fn()=>finishAccountChange($db,'reset',$token,$next));
    $user = ['name'=>$name] + checkPassword($db,$name,$next);
    check((bool)$user['otp']);
    $_POST = ['password'=>$next,'code'=>'','new_password'=>$password,'repeat'=>$password];
    rejected(fn()=>authorizeAccountChange($db,$user));
    $code = totp(totpSecret($id,$seed),intdiv(time(),30)+1);
    $_POST = ['password'=>$next,'code'=>$code,'new_password'=>$password,'repeat'=>$password];
    authorizeAccountChange($db,$user);
    rejected(fn()=>finishAccountChange($db,'change-password','',$next,$user));
    $changed = finishAccountChange($db,'change-password','',$password,$user);
    check($changed !== $user['epoch']);
    rejected(fn()=>checkPassword($db,$name,$next));
    check((bool)checkPassword($db,$name,$password)['otp']);
    rejected(fn()=>finishAccountChange($db,'change-password','',$password,$user));
    $_POST = [];
    $adminName = 'RecoveryAdmin';
    sql($db,"INSERT INTO miga_users(name,password_hash,state,admin) VALUES(?,?,'active',1)",
        [$adminName,password_hash($password,PASSWORD_DEFAULT)]);
    $adminId = (int)$db->lastInsertId();
    rejected(fn()=>makeAccountLink($db,$adminId,'reset',1));
}

function testMigrationFromSix(PDO $db): void {
    $users = (int)$db->query('SELECT COUNT(*) FROM miga_users')->fetchColumn();
    $lists = (int)$db->query('SELECT COUNT(*) FROM miga_lists')->fetchColumn();
    $security = (int)$db->query('SELECT COUNT(*) FROM miga_security')->fetchColumn();
    $imports = (int)$db->query('SELECT COUNT(*) FROM miga_imports')->fetchColumn();
    $importKeys = (int)$db->query('SELECT COUNT(*) FROM miga_import_key')->fetchColumn();
    $password = bin2hex(random_bytes(16));
    sql($db,"INSERT INTO miga_users(name,password_hash,state) VALUES(?,?,'active')",
        ['MigrationUser',password_hash($password,PASSWORD_DEFAULT)]);
    $id = (int)$db->lastInsertId();
    $token = bin2hex(random_bytes(32));
    $digest = hash('sha256',$token,true);
    $until = time()+900;
    sql($db,'DROP TABLE miga_resets');
    sql($db,'DROP TABLE miga_downloads');
    sql($db, "CREATE TABLE miga_contacts (
        user_id BIGINT UNSIGNED PRIMARY KEY, email VARCHAR(254) UNIQUE, pending VARCHAR(254),
        confirm_hash BINARY(32) UNIQUE, confirm_until BIGINT, reset_hash BINARY(32) UNIQUE, reset_until BIGINT,
        FOREIGN KEY (user_id) REFERENCES miga_users(id) ON DELETE CASCADE
    ) ENGINE=InnoDB DEFAULT CHARSET=ascii COLLATE=ascii_general_ci");
    sql($db, "CREATE TABLE miga_smtp (id TINYINT PRIMARY KEY, settings TEXT NOT NULL)
        ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
    sql($db, "INSERT INTO miga_smtp (id,settings) VALUES(1,'{\"secret\":\"smtp-secret\"}')");
    sql($db,'INSERT INTO miga_contacts(user_id,email,reset_hash,reset_until) VALUES(?,?,?,?)',
        [$id,'migration@example.org',$digest,$until]);
    recordEvent($db,'smtp.save',1);
    recordEvent($db,'smtp.test',1);
    recordEvent($db,'mail.failed',1);
    recordEvent($db,'email.confirm',1);
    recordEvent($db,'reset.request',1);
    recordEvent($db,'login.success',$id);
    recordEvent($db,'password.change',$id);
    $legacyAudit = (int)$db->query("SELECT COUNT(*) FROM miga_audit WHERE event IN
        ('smtp.save','smtp.test','mail.failed','email.confirm','reset.request')")->fetchColumn();
    check($legacyAudit === 5);
    sql($db,'UPDATE miga_settings SET version=6 WHERE id=1');
    migrate($db,6);
    check(schema($db) === 8);
    check(!tableExists($db,'contacts') && !tableExists($db,'smtp'));
    check(tableExists($db,'resets') && tableExists($db,'downloads'));
    check((bool)sql($db,"SHOW COLUMNS FROM miga_lists LIKE 'published'")->fetch());
    $row = sql($db,'SELECT digest,expires FROM miga_resets WHERE user_id=?',[$id])->fetch();
    check($row && hash_equals($row['digest'],$digest) && (int)$row['expires'] === $until);
    check((int)$db->query("SELECT COUNT(*) FROM miga_audit WHERE event IN
        ('smtp.save','smtp.test','mail.failed','email.confirm','reset.request')")->fetchColumn() === 0);
    check((int)$db->query("SELECT COUNT(*) FROM miga_audit WHERE event='login.success'")->fetchColumn() >= 1);
    check((int)$db->query("SELECT COUNT(*) FROM miga_audit WHERE event='password.change'")->fetchColumn() >= 1);
    check((int)$db->query('SELECT COUNT(*) FROM miga_users')->fetchColumn() === $users + 1);
    check((int)$db->query('SELECT COUNT(*) FROM miga_lists')->fetchColumn() === $lists);
    check((int)$db->query('SELECT COUNT(*) FROM miga_security')->fetchColumn() === $security);
    check((int)$db->query('SELECT COUNT(*) FROM miga_imports')->fetchColumn() === $imports);
    check((int)$db->query('SELECT COUNT(*) FROM miga_import_key')->fetchColumn() === $importKeys);
    migrate($db,6);
    check(schema($db) === 8);
    $next = bin2hex(random_bytes(16));
    finishAccountChange($db,'reset',$token,$next);
    check((bool)checkPassword($db,'MigrationUser',$next));
}

function testMigrationFromSeven(PDO $db): void {
    $lists = (int)$db->query('SELECT COUNT(*) FROM miga_lists')->fetchColumn();
    $imports = (int)$db->query('SELECT COUNT(*) FROM miga_imports')->fetchColumn();
    $importKeys = (int)$db->query('SELECT COUNT(*) FROM miga_import_key')->fetchColumn();
    $downloads = (int)$db->query('SELECT COUNT(*) FROM miga_downloads')->fetchColumn();
    $audit = (int)$db->query('SELECT COUNT(*) FROM miga_audit')->fetchColumn();
    $settings = sql($db, 'SELECT registration,windows_url,android_url FROM miga_settings WHERE id=1')->fetch();
    check($lists >= 1 && $imports >= 1 && $importKeys === 1);

    sql($db, 'ALTER TABLE miga_lists DROP COLUMN published');
    sql($db, 'UPDATE miga_settings SET version=7 WHERE id=1');
    check(schema($db) === 7);

    migrate($db, 7);
    check(schema($db) === 8);
    check((bool)sql($db, "SHOW COLUMNS FROM miga_lists LIKE 'published'")->fetch());
    check((int)$db->query('SELECT COUNT(*) FROM miga_lists WHERE published=1')->fetchColumn() === $lists);
    check((int)$db->query('SELECT COUNT(*) FROM miga_imports')->fetchColumn() === $imports);
    check((int)$db->query('SELECT COUNT(*) FROM miga_import_key')->fetchColumn() === $importKeys);
    check((int)$db->query('SELECT COUNT(*) FROM miga_downloads')->fetchColumn() === $downloads);
    check((int)$db->query('SELECT COUNT(*) FROM miga_audit')->fetchColumn() === $audit);
    $afterSettings = sql($db, 'SELECT registration,windows_url,android_url FROM miga_settings WHERE id=1')->fetch();
    check($afterSettings === $settings);

    // Idempotent re-run when column already exists.
    migrate($db, 7);
    check(schema($db) === 8);
}

function testListLifecycle(PDO $db): void {
    $pass = bin2hex(random_bytes(16));
    sql($db, "INSERT INTO miga_users(name,password_hash,state,admin) VALUES(?,?,'active',0)",
        ['AuthorOne', password_hash($pass, PASSWORD_DEFAULT)]);
    $authorId = (int)$db->lastInsertId();
    sql($db, "INSERT INTO miga_users(name,password_hash,state,admin) VALUES(?,?,'active',0)",
        ['OtherUser', password_hash($pass, PASSWORD_DEFAULT)]);
    $otherId = (int)$db->lastInsertId();
    sql($db, "INSERT INTO miga_users(name,password_hash,state,admin) VALUES(?,?,'active',1)",
        ['AdminOne', password_hash($pass, PASSWORD_DEFAULT)]);
    $adminId = (int)$db->lastInsertId();

    publish($db, $authorId, 'Author Win List', 'windows', ['apps' => 'app.exe', 'domains' => 'example.com', 'ips' => ''], 0, 0);
    $winId = (int)$db->lastInsertId();
    publish($db, $otherId, 'Other Android List', 'android', ['apps' => 'com.example.app', 'domains' => '', 'ips' => ''], 0, 0);
    $otherListId = (int)$db->lastInsertId();

    $origKey = importKey($db, $winId);
    $importReq = ['id' => $winId, 'key' => $origKey, 'device' => hash('sha256', 'device-win-1')];
    $otherImportReq = ['id' => $otherListId, 'key' => importKey($db, $otherListId), 'device' => hash('sha256', 'device-and-1')];
    confirmImport($db, $importReq);
    confirmImport($db, $otherImportReq);
    check((int)sql($db, 'SELECT COUNT(*) FROM miga_imports WHERE list_id=?', [$winId])->fetchColumn() === 1);

    // Visible in catalog before unpublish.
    check(count(catalog($db, '', 'Author Win', 0, 1, true, true)) === 1);
    check(count(catalog($db, '', '', $winId, 1)) === 1);

    // Guest (0) and foreign user get ForbiddenException; non-existent ID gets NotFoundException.
    rejected(fn() => manageableList($db, $winId, 0, false), ForbiddenException::class);
    rejected(fn() => setListPublished($db, $winId, 0, false, false), ForbiddenException::class);
    rejected(fn() => deleteList($db, $winId, 0, false), ForbiddenException::class);
    rejected(fn() => adminLists($db, false), ForbiddenException::class);

    rejected(fn() => manageableList($db, $winId, $otherId, false), ForbiddenException::class);
    rejected(fn() => setListPublished($db, $winId, $otherId, false, false), ForbiddenException::class);
    rejected(fn() => deleteList($db, $winId, $otherId, false), ForbiddenException::class);
    rejected(fn() => manageableList($db, $otherListId, $adminId, true, true), ForbiddenException::class);

    rejected(fn() => manageableList($db, 999999, $authorId, false), NotFoundException::class);
    rejected(fn() => setListPublished($db, 999999, $authorId, false, false), NotFoundException::class);
    rejected(fn() => deleteList($db, 999999, $adminId, true), NotFoundException::class);

    // Author unpublishes their list.
    $totalBefore = (int)$db->query('SELECT COUNT(*) FROM miga_lists')->fetchColumn();
    $unpub = setListPublished($db, $winId, $authorId, false, false);
    check($unpub['changed'] === true && $unpub['published'] === 0);
    check((int)$db->query('SELECT COUNT(*) FROM miga_lists')->fetchColumn() === $totalBefore);
    check(importKey($db, $winId) === $origKey);
    check((int)sql($db, 'SELECT COUNT(*) FROM miga_imports WHERE list_id=?', [$winId])->fetchColumn() === 1);

    // Hidden from catalog, search, direct lookup, and confirmImport.
    check(catalog($db, '', 'Author Win', 0, 1, true, true) === []);
    check(catalog($db, '', '', $winId, 1) === []);
    rejected(fn() => confirmImport($db, ['id' => $winId, 'key' => $origKey, 'device' => hash('sha256', 'device-win-2')]));

    // Author sees it in authorLists() with published=0.
    $mine = authorLists($db, $authorId);
    check(count($mine) === 1 && $mine[0]['id'] === $winId && $mine[0]['published'] === 0 && $mine[0]['downloads'] === 1);

    // Admin filter queries (search by name, author, ID, status, platform).
    $admAll = adminLists($db, true, '', 'all', '', 1, 20);
    $admUnpub = adminLists($db, true, (string)$winId, 'unpublished', 'windows', 1, 20);
    $admPub = adminLists($db, true, 'AuthorOne', 'published', '', 1, 20);
    check($admAll['total'] >= 2 && count($admUnpub['items']) === 1 && $admUnpub['items'][0]['id'] === $winId);
    check($admPub['total'] === 0);

    // Editing an unpublished list increments version and keeps published=0.
    publish($db, $authorId, 'Author Win List v2', 'windows', ['apps' => "app.exe\napp2.exe", 'domains' => 'example.org', 'ips' => ''], $winId, 1);
    $edited = manageableList($db, $winId, $authorId, false);
    check($edited['version'] === 2 && $edited['published'] === 0 && $edited['name'] === 'Author Win List v2');
    check(catalog($db, '', '', $winId, 1) === []);
    rejected(fn() => confirmImport($db, ['id' => $winId, 'key' => $origKey, 'device' => hash('sha256', 'device-win-3')]));

    // Admin republishes the list -> same ID, v2, same importKey & preserved imports.
    $repub = setListPublished($db, $winId, $adminId, true, true);
    check($repub['changed'] === true && $repub['published'] === 1);
    $found = catalog($db, '', '', $winId, 1);
    check(count($found) === 1 && $found[0]['version'] === 2 && $found[0]['name'] === 'Author Win List v2');
    check(importKey($db, $winId) === $origKey);
    confirmImport($db, ['id' => $winId, 'key' => $origKey, 'device' => hash('sha256', 'device-win-4')]);
    check((int)sql($db, 'SELECT COUNT(*) FROM miga_imports WHERE list_id=?', [$winId])->fetchColumn() === 2);

    // Permanent delete removes list & cascades miga_imports, preserving other lists.
    $deleted = deleteList($db, $winId, $authorId, false);
    check($deleted['id'] === $winId);
    check(catalog($db, '', '', $winId, 1) === []);
    rejected(fn() => confirmImport($db, ['id' => $winId, 'key' => $origKey, 'device' => hash('sha256', 'device-win-5')]));
    rejected(fn() => manageableList($db, $winId, $authorId, false), NotFoundException::class);
    check((int)sql($db, 'SELECT COUNT(*) FROM miga_imports WHERE list_id=?', [$winId])->fetchColumn() === 0);
    check((int)sql($db, 'SELECT COUNT(*) FROM miga_imports WHERE list_id=?', [$otherListId])->fetchColumn() === 1);
}

function testSecurity(PDO $db): void {
    check($db->query('SHOW TABLES')->fetchAll() === []);
    check(tablePrefix('miga_') === 'miga_');
    check(tablePrefix('Test42_') === 'Test42_');
    foreach (['', '123', 'bad-name', 'bad prefix', 'a;', str_repeat('a',33)] as $invalid)
        rejected(fn()=>tablePrefix($invalid));
    checkAccount('Владелец-1', str_repeat('a',12));
    checkAccount('owner.name_1', str_repeat('a',12));
    foreach (['owner😀', 'bad login', 'ab', str_repeat('я',65)] as $invalidLogin)
        rejected(fn()=>checkAccount($invalidLogin, str_repeat('a',12)));
    migrate($db, 0);
    check(schema($db) === SCHEMA);
    check(SCHEMA === 8 && tableExists($db,'resets') && tableExists($db,'downloads'));
    check((bool)sql($db,"SHOW COLUMNS FROM miga_lists LIKE 'published'")->fetch());
    check(!tableExists($db,'contacts') && !tableExists($db,'smtp'));
    foreach (['smtp','mail','confirm'] as $removed) check(!is_file(__DIR__ . '/../src/' . $removed . '.php'));
    testCaptcha($db);
    $test = '12345678901234567890';
    check(base32Secret($test) === 'GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ');
    foreach ([59=>'287082',1111111109=>'081804',1234567890=>'005924',20000000000=>'353130'] as $time=>$expected)
        check(totp($test,intdiv($time,30)) === $expected);
    $session = ['user'=>1,'started'=>0,'seen'=>100,'epoch'=>''];
    check(!sessionExpired($session, 101));
    check(sessionExpired($session, 100 + IDLE_SECONDS));
    check(sessionExpired(['seen'=>SESSION_SECONDS] + $session, SESSION_SECONDS));
    check(sessionExpired(['user'=>1], 15));

    $password = bin2hex(random_bytes(16));
    sql($db, "INSERT INTO miga_users(name,password_hash,state) VALUES(?,?,'active')",
        ['TestUser',password_hash($password,PASSWORD_DEFAULT)]);
    $id = (int)$db->lastInsertId();
    check(!checkPassword($db,'TestUser',$password)['otp']);
    $seed = bin2hex(random_bytes(16));
    $secret = totpSecret($id, $seed);
    $code = totp($secret, intdiv(time(),30));
    rejected(fn()=>factorAction($db,'enable',$id,'','',$seed));
    [$epoch,$codes] = factorAction($db,'enable',$id,'',$code,$seed);
    check(count(array_unique($codes)) === 8);
    check((bool)checkPassword($db,'TestUser',$password)['otp']);
    rejected(fn()=>factorAction($db,'verify',$id,$epoch,$code));
    $future = totp($secret,intdiv(time(),30)+1);
    check(factorAction($db,'verify',$id,$epoch,$future)[0] === $epoch);
    rejected(fn()=>factorAction($db,'verify',$id,$epoch,$future));
    factorAction($db,'verify',$id,$epoch,$codes[0]);
    rejected(fn()=>factorAction($db,'verify',$id,$epoch,$codes[0]));
    [$next,$new] = factorAction($db,'replace',$id,$epoch,$codes[1]);
    check($epoch !== $next);
    rejected(fn()=>factorAction($db,'verify',$id,$epoch,$new[0]));
    rejected(fn()=>factorAction($db,'verify',$id,$next,$codes[2]));
    factorAction($db,'disable',$id,$next,$new[0]);
    check(!checkPassword($db,'TestUser',$password)['otp']);

    throttle($db,'test','account',1,60);
    rejected(fn()=>throttle($db,'test','account',1,60),Throttled::class);
    sql($db,'UPDATE miga_limits SET expires=0 WHERE bucket=?',[bucketKey('test','account')]);
    throttle($db,'test','account',1,60);
    publish($db,$id,'Demo','universal',['apps'=>'','domains'=>'example.org','ips'=>''],0,0);
    $list = (int)$db->lastInsertId();
    $request = ['id'=>$list,'key'=>importKey($db,$list),'device'=>hash('sha256','example')];
    confirmImport($db,$request);
    confirmImport($db,$request);
    check((int)$db->query('SELECT COUNT(*) FROM miga_imports')->fetchColumn() === 1);
    check((int)$db->query("SELECT COUNT(*) FROM miga_audit WHERE event='factor.enable'")->fetchColumn() === 1);
    testRecovery($db);
    testMigrationFromSix($db);
    $saved = ['windows_url'=>'https://mirror.example/win.msi','android_url'=>'https://mirror.example/app.apk'];
    sql($db,'UPDATE miga_settings SET windows_url=?,android_url=? WHERE id=1',[$saved['windows_url'],$saved['android_url']]);
    sql($db,'INSERT INTO miga_downloads(platform,`release`,channel,url,updated) VALUES(?,?,?,?,UTC_TIMESTAMP())
        ON DUPLICATE KEY UPDATE url=VALUES(url)',['windows','1.4.4','qa','https://mirror.example/win.msi']);
    check((int)$db->query("SELECT COUNT(*) FROM miga_downloads WHERE platform='windows'")->fetchColumn() === 1);
    $options = sql($db,'SELECT windows_url,android_url FROM miga_settings WHERE id=1')->fetch();
    check($options['windows_url'] === $saved['windows_url'] && $options['android_url'] === $saved['android_url']);
    testMigrationFromSeven($db);
    testListLifecycle($db);
    echo "Security checks passed\n";
}

if (PHP_SAPI === 'cli' && realpath($_SERVER['SCRIPT_FILENAME'] ?? '') === __FILE__) {
    $host = getenv('MIGA_TEST_MYSQL_HOST') ?: '127.0.0.1';
    $port = (int)(getenv('MIGA_TEST_MYSQL_PORT') ?: 3306);
    $dbname = getenv('MIGA_TEST_MYSQL_DATABASE') ?: 'miga_test';
    $user = getenv('MIGA_TEST_MYSQL_USER') ?: 'root';
    $pass = getenv('MIGA_TEST_MYSQL_PASSWORD') ?: '';
    if (!preg_match('/^[a-zA-Z0-9_]+$/D', $dbname)) throw new RuntimeException('Bad test database name');
    $server = new PDO("mysql:host=$host;port=$port;charset=utf8mb4", $user, $pass,
        [PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION]);
    $server->exec("DROP DATABASE IF EXISTS `$dbname`");
    $server->exec("CREATE DATABASE `$dbname` CHARACTER SET utf8mb4");
    $db = new RulesDatabase('miga_', "mysql:host=$host;port=$port;dbname=$dbname;charset=utf8mb4", $user, $pass);
    testSecurity($db);
}
