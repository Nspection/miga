<?php
declare(strict_types=1);

function adminPage(PDO $db, array $user, array $options): void {
    if (empty($user['admin'])) throw new ForbiddenException('Доступ запрещён');
    $sections = [
        'users'=>['users','Пользователи'],
        'lists'=>['list','Публикации'],
        'settings'=>['settings','Настройки'],
    ];
    $section = $_GET['section'] ?? 'users';
    if (!is_string($section) || !isset($sections[$section])) $section = 'users';
    $count = (int)sql($db,"SELECT COUNT(*) FROM miga_users WHERE state='pending' AND admin=0")->fetchColumn();
    echo '<h1>Управление репозиторием</h1><div class="admin">',
        '<aside class="panel admin-menu" aria-label="Разделы управления">';
    foreach ($sections as $key=>[$glyph,$title]) {
        echo '<a href="?p=admin&amp;section=',$key,'"', $key === $section ? ' aria-current="page"' : '',
            '>',icon($glyph),$title;
        if ($key === 'users' && $count) echo '<span class="pending-count">',$count,'</span>';
        echo '</a>';
    }
    echo '<hr><a href="?p=audit">',icon('shield'),'Журнал безопасности</a>',
        '<a href="?p=upgrade">',icon('update'),'Мастер обновления</a></aside><div class="admin-content">';
    match ($section) {
        'lists'=>listManagement($db,$user),
        'settings'=>portalSettings($db,$options),
        default=>userManagement($db,$user,$options['registration'])
    };
    echo '</div></div>';
}

function listManagement(PDO $db, array $user): void {
    $q = is_string($_GET['q'] ?? null) ? trim($_GET['q']) : '';
    if (preg_match('/^.{0,100}/us', $q, $match)) $q = $match[0];
    $status = is_string($_GET['status'] ?? null) ? $_GET['status'] : '';
    if (!in_array($status, ['published', 'unpublished'], true)) $status = '';
    $platform = is_string($_GET['platform'] ?? null) ? $_GET['platform'] : '';
    if (!isset(PLATFORMS[$platform])) $platform = '';
    $page = (int)($_GET['page'] ?? 1);
    if ($page < 1 || $page > 100000) $page = 1;

    $baseQuery = ['p' => 'admin', 'section' => 'lists'];
    $filterParams = [];
    if ($q !== '') $filterParams['q'] = $q;
    if ($status !== '') $filterParams['status'] = $status;
    if ($platform !== '') $filterParams['platform'] = $platform;
    if ($page > 1) $filterParams['page'] = (string)$page;

    $deleteId = (int)($_GET['delete'] ?? 0);
    if ($deleteId > 0) {
        $deleteItem = manageableList($db, $deleteId, (int)$user['id'], true);
        deleteConfirmCard($deleteItem, '?' . http_build_query($baseQuery + $filterParams), 'admin', $filterParams);
    }

    $data = adminLists($db, !empty($user['admin']), $q, $status === '' ? 'all' : $status, $platform, $page, 20);
    echo '<section class="panel admin-lists-panel"><div class="admin-lists-head">',
        '<h2>', icon('book'), 'Публикации всех авторов <small>', $data['total'], ' из ', $data['all_count'], '</small></h2></div>',
        '<div class="admin-lists-note">';
    preserveNote('Администратор может снять с публикации, повторно опубликовать или навсегда удалить любой список. Правила, уже импортированные в MIGA на Windows и Android, остаются на устройствах пользователей.');
    echo '</div><form class="admin-lists-filters" method="get">',
        '<input type="hidden" name="p" value="admin"><input type="hidden" name="section" value="lists">',
        '<label>', icon('search'), '<input name="q" type="search" maxlength="100" placeholder="Поиск по названию, автору или ID" aria-label="Поиск публикаций" value="', h($q), '"></label>',
        '<select name="status" aria-label="Фильтр по статусу">',
        '<option value=""', $status === '' ? ' selected' : '', '>Все статусы</option>',
        '<option value="published"', $status === 'published' ? ' selected' : '', '>Опубликован</option>',
        '<option value="unpublished"', $status === 'unpublished' ? ' selected' : '', '>Снят с публикации</option></select>',
        '<select name="platform" aria-label="Фильтр по платформе">',
        '<option value=""', $platform === '' ? ' selected' : '', '>Все платформы</option>';
    foreach (PLATFORMS as $key => $label) {
        echo '<option value="', h($key), '"', $platform === $key ? ' selected' : '', '>', h($label), '</option>';
    }
    echo '</select><button type="submit" class="secondary">Применить</button></form>';
    if ($q !== '' || $status !== '' || $platform !== '') {
        echo '<a class="reset" href="?p=admin&amp;section=lists">Сбросить фильтры</a>';
    }
    if (!$data['items']) {
        echo '<div class="empty">', icon('book'), '<h2>Публикации не найдены</h2>',
            '<p>', $data['all_count'] ? 'Попробуйте изменить поисковый запрос или сбросить фильтры.' : 'В репозитории пока нет списков правил.', '</p>';
        if ($q !== '' || $status !== '' || $platform !== '') {
            echo '<a href="?p=admin&amp;section=lists">Сбросить фильтры</a>';
        }
        echo '</div>';
    } else {
        echo '<table class="admin-lists-table"><thead><tr>',
            '<th>Список</th><th>Автор</th><th>Платформа</th><th>Версия</th><th>Скач.</th><th>Статус</th><th>Действия</th>',
            '</tr></thead><tbody>';
        foreach ($data['items'] as $item) {
            $isUnpub = $item['published'] === 0;
            echo '<tr><td><div class="admin-list-title">', h($item['name']), '</div>',
                '<div class="admin-list-sub"><span>ID #', h($item['id']), '</span>',
                '<span>Правил · ', h($item['rule_count']), '</span>';
            if (!$isUnpub) {
                echo '<a href="?id=', h($item['id']), '">Открыть ссылку</a>';
            } else {
                echo '<a href="?id=', h($item['id']), '">Проверить ссылку</a>';
            }
            echo '</div></td>',
                '<td><span class="mobile">Автор · </span><b>', h($item['author']), '</b></td>',
                '<td>', badge($item['platform']), '</td>',
                '<td><span class="mobile">Версия · </span>v', h($item['version']), '</td>',
                '<td><span class="mobile">Скачиваний · </span>', h($item['downloads']), '</td>',
                '<td>', statusBadge($item['published']), '</td>',
                '<td><div class="admin-row-actions">';
            echo '<form method="post" class="inline-form"><input type="hidden" name="csrf" value="', h($_SESSION['csrf']), '">',
                '<input type="hidden" name="action" value="', $isUnpub ? 'list-republish' : 'list-unpublish', '">',
                '<input type="hidden" name="id" value="', h($item['id']), '">',
                '<input type="hidden" name="return_to" value="admin">';
            foreach ($filterParams as $k => $v) {
                echo '<input type="hidden" name="', h($k), '" value="', h($v), '">';
            }
            if ($isUnpub) {
                echo '<button type="submit" class="btn-sm">', icon('tick'), 'Опубликовать снова</button>';
            } else {
                echo '<button type="submit" class="secondary btn-sm">', icon('eyeOff'), 'Снять с публикации</button>';
            }
            echo '</form>',
                '<a class="button danger-outline btn-sm" href="?', h(http_build_query($baseQuery + $filterParams + ['delete' => $item['id']])), '">',
                icon('trash'), 'Удалить</a></div></td></tr>';
        }
        echo '</tbody></table>';
        echo '<div class="pager"><span>Всего списков · ', $data['total'], ' (страница ', $data['page'], ' из ', $data['pages'], ')</span>';
        $pageBase = $baseQuery;
        if ($q !== '') $pageBase['q'] = $q;
        if ($status !== '') $pageBase['status'] = $status;
        if ($platform !== '') $pageBase['platform'] = $platform;
        if ($data['page'] > 1) echo '<a href="?', h(http_build_query($pageBase + ['page' => $data['page'] - 1])), '">← Назад</a>';
        if ($data['page'] < $data['pages']) echo '<a href="?', h(http_build_query($pageBase + ['page' => $data['page'] + 1])), '">Дальше →</a>';
        echo '</div>';
    }
    echo '</section>';
}

function portalSettings(PDO $db, array $options): void {
    $captcha = captchaOptions($db);
    form('settings');
    echo '<section class="panel"><h2>',icon('shield'),'Регистрация и вход</h2><div class="admin-fields">';
    selectBox('mode','Регистрация',MODES,$options['registration']);
    echo '<fieldset class="captcha-settings"><legend>Проверка по картинке (CAPTCHA)</legend>',
        '<input type="hidden" name="captcha_settings" value="1">';
    foreach (['registration'=>'При регистрации','login'=>'При входе после трёх ошибок за 15 минут'] as $key=>$label)
        echo '<label><input type="checkbox" name="captcha_',$key,'" value="1"', $captcha[$key] ? ' checked' : '', '> ',$label,'</label>';
    echo '</fieldset></div></section><section class="panel"><h2>',icon('download'),'Ссылки на дистрибутивы</h2>',
        '<p>Пустое поле — автоматические прямые ссылки на MSI/APK из опубликованного подписанного выпуска. ',
        'Заполненное поле — ручная HTTPS-ссылка: автоматика её не изменяет и не перезаписывает.</p>',
        '<div class="admin-fields">';
    foreach (CLIENTS as $key=>$label) field($key,$label,'url',$options[$key.'_url'],false);
    echo '</div></section>';
    submit('Сохранить настройки');
}

function issuedLink(string $title, string $url, string $note): void {
    echo '<section class="panel issued-link"><h2>',icon('link'),h($title),'</h2><p>',h($note),'</p>',
        '<div><input aria-label="Одноразовая ссылка" readonly value="',h($url),'">',
        '<button type="button" class="secondary" hidden>',icon('copy'),'<span>Копировать</span></button></div></section>';
}

function userManagement(PDO $db, array $user, string $mode): void {
    if (isset($_SESSION['new_reset'])) {
        [$name,$token,$until] = $_SESSION['new_reset'];
        unset($_SESSION['new_reset']);
        if ($until > time()) {
            issuedLink('Сброс пароля для ' . $name, '?p=reset#' . $token,
                'Проверьте личность пользователя и передайте ссылку лично. Она действует 15 минут с момента выдачи и показывается один раз.');
        }
    }
    if (isset($_SESSION['new_invite'])) {
        issuedLink('Приглашение создано','?invite=' . $_SESSION['new_invite'],
            'Скопируйте ссылку сейчас. Она действует 7 дней и подходит для одной регистрации.');
        unset($_SESSION['new_invite']);
    }
    $pending = sql($db,"SELECT id,name FROM miga_users WHERE state='pending' AND admin=0 ORDER BY id")->fetchAll();
    $modeLabel = ['open'=>'Открытая регистрация', 'moderated'=>'С одобрением администратора', 'invite'=>'По приглашению'];
    echo '<section class="panel requests"><div class="requests-title"><h2>Заявки на регистрацию</h2>',
        '<a href="?p=admin&amp;section=settings">',icon('settings'),h($modeLabel[$mode]),'</a></div>';
    if (!$pending) {
        echo '<div class="requests-empty"><span>',icon('inbox'),'</span><h3>Новых заявок нет</h3>',
            '<small>', $mode === 'moderated' ? 'Здесь появятся заявки, которые нужно одобрить.' : 'Текущий режим регистрации не требует одобрения.', '</small></div>';
    }
    foreach ($pending as $row) {
        echo '<article><strong>',icon('user'),h($row['name']),'</strong>';
        form('review');
        echo '<input type="hidden" name="id" value="',h($row['id']),'"><button name="decision" value="active">',icon('tick'),'Одобрить</button>',
            '<button class="secondary" name="decision" value="rejected">Отклонить</button></form></article>';
    }
    echo '</section>';
    $q = is_string($_GET['q'] ?? null) ? trim($_GET['q']) : '';
    if (preg_match('/^.{0,64}/us', $q, $match)) $q = $match[0];
    $page = (int)($_GET['page'] ?? 1);
    if ($page < 1 || $page > 100000) $page = 1;
    $resetName = is_string($_GET['reset'] ?? null) ? trim($_GET['reset']) : '';
    if (strlen($resetName) > 64) $resetName = '';
    $where = '';
    $args = [];
    if ($q !== '') {
        $where = ' WHERE LOCATE(?,name)>0';
        $args[] = $q;
    }
    $total = (int)sql($db, 'SELECT COUNT(*) FROM miga_users' . $where, $args)->fetchColumn();
    $perPage = 50;
    $pages = max(1, (int)ceil($total / $perPage));
    if ($page > $pages) $page = $pages;
    $offset = ($page - 1) * $perPage;
    $rows = sql($db, 'SELECT id,name,state,admin FROM miga_users' . $where .
        " ORDER BY id LIMIT $perPage OFFSET $offset", $args)->fetchAll();
    $stateLabel = ['active'=>'Активен','pending'=>'Ожидает','rejected'=>'Отклонён'];
    $resetQuery = ['p'=>'admin','section'=>'users'];
    if ($q !== '') $resetQuery['q'] = $q;
    echo '<section class="panel users-list" id="all-users"><h2>',icon('users'),'Все пользователи <small>', $total, '</small></h2>',
        '<form class="search" method="get"><input type="hidden" name="p" value="admin"><input type="hidden" name="section" value="users">',
        '<label>',icon('search'),'<input name="q" type="search" maxlength="64" placeholder="Поиск по имени" aria-label="Поиск по имени" value="',h($q),'"></label>',
        '<button>Найти</button></form>';
    if ($q !== '') echo '<a class="reset" href="?p=admin&amp;section=users">Сбросить поиск</a>';
    if (!$rows) {
        echo '<div class="empty">',icon('user'),'<h2>Пользователи не найдены</h2><a href="?p=admin&amp;section=users">Показать всех</a></div>';
    } else {
        echo '<table class="users"><thead><tr><th>Имя</th><th>Роль</th><th>Состояние</th><th aria-label="Действия"></th></tr></thead><tbody>';
        foreach ($rows as $row) {
            $role = !empty($row['admin']) ? 'Администратор' : 'Пользователь';
            $state = $stateLabel[$row['state']] ?? (string)$row['state'];
            echo '<tr><td>',h($row['name']),'</td><td>',h($role),'</td><td>',h($state),'</td><td>';
            if ($row['state'] === 'active' && empty($row['admin'])) {
                echo '<a class="more" href="?',h(http_build_query($resetQuery + ['reset'=>$row['name']])),'#reset-password">Сбросить пароль</a>';
            }
            echo '</td></tr>';
        }
        echo '</tbody></table>';
        echo '<div class="pager"><span>Страница ',$page,' из ',$pages,' · всего ',$total,'</span>';
        $pageQuery = ['p'=>'admin','section'=>'users'];
        if ($q !== '') $pageQuery['q'] = $q;
        if ($page > 1) echo '<a href="?',h(http_build_query($pageQuery + ['page'=>$page-1])),'">← Назад</a>';
        if ($page < $pages) echo '<a href="?',h(http_build_query($pageQuery + ['page'=>$page+1])),'">Дальше →</a>';
        echo '</div>';
    }
    echo '</section><div class="admin-actions"><section class="panel"><h2>',icon('link'),'Приглашение</h2>',
        '<p>Приглашение действует 7 дней. По ссылке можно зарегистрироваться один раз.</p>';
    form('invite');
    echo '<button>',icon('plus'),'Создать приглашение</button></form></section>',
        '<section class="panel" id="reset-password"><h2>',icon('key'),'Сброс пароля</h2>',
        '<p>Одноразовая ссылка действует 15 минут и выдаётся только активному обычному пользователю. ',
        'Администратору сброс недоступен: доступ владельца восстанавливается из приложения MIGA.</p>',
        '<details', $resetName !== '' ? ' open' : '', '><summary class="button secondary">',icon('key'),'Выдать ссылку</summary>';
    form('admin-reset');
    field('name','Имя пользователя','text',$resetName);
    echo '<small>Новая ссылка заменит предыдущую. Подтвердите действие данными администратора.</small>';
    reauthenticationFields($user);
    submit('Создать ссылку');
    echo '</details></section></div>';
}
