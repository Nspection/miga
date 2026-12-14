<?php
declare(strict_types=1);

const BAD_LINK = 'Ссылка недействительна или истекла. Обратитесь к администратору за новой.';

function authorizeAccountChange(PDO $db, array $user): void {
    $id = (int)$user['id'];
    $row = checkPassword($db, $user['name'], param('password'), $id, 'Неверный текущий пароль.');
    ensure(hash_equals($user['epoch'], $row['epoch']), 'Войдите заново.');
    if ($row['otp']) factorAction($db, 'verify', $id, $row['epoch'], trim(param('code')));
}

function makeAccountLink(PDO $db, int $id, string $purpose = 'reset', ?int $admin = null, ?string $epoch = null): string {
    ensure($purpose === 'reset');
    $token = bin2hex(random_bytes(32));
    $digest = hash('sha256', $token, true);
    $until = time()+900;
    $db->beginTransaction();
    try {
        $user = sql($db, 'SELECT state,admin FROM miga_users WHERE id=? FOR UPDATE', [$id])->fetch();
        ensure($user && $user['state'] === 'active', BAD_LINK);
        if ($admin !== null) ensure(!$user['admin'], 'Для администратора используйте получение доступа из приложения MIGA.');
        if ($epoch !== null) {
            $current = sql($db,'SELECT epoch FROM miga_security WHERE user_id=? FOR UPDATE',[$id])->fetchColumn();
            ensure(hash_equals($epoch, (string)$current), 'Войдите заново.');
        }
        sql($db,'INSERT INTO miga_resets(user_id,digest,expires) VALUES(?,?,?)
            ON DUPLICATE KEY UPDATE digest=?,expires=?',[$id,$digest,$until,$digest,$until]);
        if ($admin !== null) recordEvent($db, 'reset.admin', $admin, $id);
        $db->commit();
        return $token;
    } catch (Throwable $e) {
        if ($db->inTransaction()) $db->rollBack();
        throw $e;
    }
}

function finishAccountChange(PDO $db, string $action, string $token, string $password = '', ?array $actor = null): string {
    $change = $action === 'change-password';
    ensure($change || $action === 'reset');
    if ($change) {
        ensure($actor !== null);
        $id = (int)$actor['id'];
    } else {
        ensure(preg_match('/^[0-9a-f]{64}$/D', $token) === 1, BAD_LINK);
        $digest = hash('sha256', $token, true);
        $id = (int)sql($db, 'SELECT user_id FROM miga_resets WHERE digest=?', [$digest])->fetchColumn();
        ensure($id > 0, BAD_LINK);
    }
    $db->beginTransaction();
    try {
        $user = sql($db,'SELECT name,state,password_hash FROM miga_users WHERE id=? FOR UPDATE',[$id])->fetch();
        ensure($user && $user['state'] === 'active', BAD_LINK);
        if ($change) {
            $current = sql($db,'SELECT epoch FROM miga_security WHERE user_id=? FOR UPDATE',[$id])->fetchColumn();
            ensure(hash_equals($actor['epoch'], (string)$current), 'Войдите заново.');
        } else {
            $row = sql($db,'SELECT digest,expires FROM miga_resets WHERE user_id=? FOR UPDATE',[$id])->fetch();
            ensure($row && (int)$row['expires'] > time() && hash_equals($row['digest'], $digest), BAD_LINK);
        }
        checkAccount($user['name'], $password);
        ensure(!str_contains($password, "\0"), 'Недопустимый символ в пароле.');
        ensure(!password_verify($password, $user['password_hash']), 'Новый пароль должен отличаться от текущего.');
        sql($db, 'UPDATE miga_users SET password_hash=? WHERE id=?',[password_hash($password,PASSWORD_DEFAULT),$id]);
        $epoch = bin2hex(random_bytes(16));
        sql($db,"INSERT INTO miga_security(user_id,epoch,recovery) VALUES(?,?,'[]')
            ON DUPLICATE KEY UPDATE epoch=?",[$id,$epoch,$epoch]);
        sql($db,'DELETE FROM miga_resets WHERE user_id=?',[$id]);
        resetAttempts($db,'password',$id);
        recordEvent($db, $change ? 'password.change' : 'password.reset', $id);
        $db->commit();
        return $epoch;
    } catch (Throwable $e) {
        if ($db->inTransaction()) $db->rollBack();
        throw $e;
    }
}

function handleRecovery(PDO $db, string $action, ?array $user): void {
    if ($action === 'change-password') {
        ensure($user !== null, 'Войдите заново.');
        authorizeAccountChange($db,$user);
        ensure(param('new_password') === param('repeat'), 'Пароли не совпадают.');
        $epoch = finishAccountChange($db,$action,'',param('new_password'),$user);
        renewSession(['user'=>(int)$user['id'],'epoch'=>$epoch,'started'=>time(),'seen'=>time()]);
        go('account', 'Пароль изменён. Остальные сеансы завершены.');
    }
    if ($action === 'reset') {
        throttle($db,'account-link',origin(),30,900);
        ensure(param('new_password') === param('repeat'), 'Пароли не совпадают.');
        finishAccountChange($db,$action,param('token'),param('new_password'));
        renewSession();
        go('login', 'Пароль изменён. Все сеансы завершены. Войдите с новым паролем.');
    }
    if ($action !== 'admin-reset') return;
    ensure($user !== null && !empty($user['admin']), 'Нет доступа.');
    $id = (int)$user['id'];
    authorizeAccountChange($db,$user);
    throttle($db,'admin-reset',(string)$id,10,900);
    $target = sql($db,"SELECT id,name FROM miga_users WHERE name=? AND state='active' AND admin=0",
        [trim(param('name'))])->fetch();
    ensure((bool)$target, 'Укажите имя активного пользователя без прав администратора.');
    $token = makeAccountLink($db,(int)$target['id'],'reset',$id);
    $_SESSION['new_reset'] = [$target['name'],$token,time()+900];
    go('admin');
}
