<?php
declare(strict_types=1);
chdir(__DIR__);
require __DIR__ . '/src/repository.php';
$cfg = require __DIR__ . '/config.php';
$db = connectDb($cfg);
migrate($db, 0);
sql($db, "UPDATE miga_settings SET registration='open' WHERE id=1");
sql($db, "UPDATE miga_captcha SET registration=0, login=0 WHERE id=1");
function addUser(PDO $db, string $name, string $pass, string $state = 'active', int $admin = 0): int {
    sql($db, "INSERT INTO miga_users(name,password_hash,state,admin) VALUES(?,?,?,?)",
        [$name, password_hash($pass, PASSWORD_DEFAULT), $state, $admin]);
    return (int)$db->lastInsertId();
}
addUser($db, 'owner', 'Owner-Test-Pass-12345', 'active', 1);
addUser($db, 'alice', 'Alice-Test-Pass-12345');
addUser($db, 'pendinguser', 'Pending-Test-Pass-12345', 'pending');
addUser($db, 'pending2', 'Pending2-Test-Pass-12345', 'pending');
addUser($db, 'rejecteduser', 'Rejected-Test-Pass-12345', 'rejected');
$listId = addUser($db, 'author1', 'Author-Test-Pass-12345');
sql($db, "INSERT INTO miga_lists(author_id,name,platform,version,rules) VALUES(?,?,?,?,?)",
    [$listId, 'DemoList', 'windows', 1,
     json_encode(['apps' => ['demo.exe'], 'domains' => ['example.org'], 'ips' => []])]);
sql($db, "INSERT INTO miga_lists(author_id,name,platform,version,rules) VALUES(?,?,?,?,?)",
    [$listId, 'PhoneList', 'android', 1,
     json_encode(['apps' => ['org.example.app'], 'domains' => ['phone.example'], 'ips' => []])]);
$bobId = addUser($db, 'bob', 'Bob-Test-Pass-12345');
$seed = bin2hex(random_bytes(16));
sql($db, "INSERT INTO miga_security(user_id,epoch,seed,last_step,recovery) VALUES(?,?,?,-1,'[]')",
    [$bobId, bin2hex(random_bytes(16)), $seed]);
// Audit legacy rows to show they are not exposed anywhere; schema is fresh 7.
echo "INIT bob_id=$bobId seed=$seed sites=\"ok\"\n";
