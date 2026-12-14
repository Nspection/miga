<?php
declare(strict_types=1);

function reauthenticationFields(array $user): void {
    passwordField();
    if ($user['otp']) codeField(true);
}

function newPasswordFields(): void {
    echo '<label>Новый пароль<input type="password" name="new_password" autocomplete="new-password" required></label>',
        '<small>От 12 до 72 байт. Кириллические буквы занимают по два байта.</small>',
        '<label>Повторите новый пароль<input type="password" name="repeat" autocomplete="new-password" required></label>';
}

function recoveryPage(PDO $db, string $page): void {
    echo '<a class="back" href="?p=login">',icon('back'),'Ко входу</a>';
    if ($page === 'forgot') {
        echo '<h1>Забыли пароль?</h1>',
            '<p>Восстановление пароля по электронной почте не используется. ',
            'Обратитесь к администратору сайта: он проверит личность и выдаст одноразовую ссылку для смены пароля.</p>',
            '<p>Владелец сайта может восстановить доступ из приложения MIGA: «Сайт загрузок» → «Получить доступ».</p>';
        return;
    }
    echo '<h1>Новый пароль</h1><noscript>Для открытия ссылки включите JavaScript.</noscript>',
        '<p>После смены пароля все сеансы завершатся. Настройки второго фактора сохранятся.</p>';
    form('reset');
    $token = $_POST['token'] ?? '';
    echo '<input type="hidden" name="token" value="',
        is_string($token) && preg_match('/^[a-f0-9]{64}$/D',$token) ? $token : '','"">';
    newPasswordFields();
    submit('Сохранить новый пароль');
}
