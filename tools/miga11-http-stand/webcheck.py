#!/usr/bin/env python3
"""HTTP verification of the MIGA-11 portal changes on the isolated test stand.

Environment (set by run-stand.ps1):
  MIGA_HTTP_BASE          base URL of the PHP built-in server
  MIGA_HTTP_SITE_KEY      portal site key (64 hex characters)
  MIGA_HTTP_DB_CONTAINER  MariaDB docker container name
  MIGA_HTTP_DB_ROOT_PASSWORD  MariaDB root password inside the stand
  MIGA_HTTP_DB_NAME       database name
"""
import os
import hashlib
import hmac
import http.cookiejar
import re
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

BASE = os.environ.get("MIGA_HTTP_BASE", "http://127.0.0.1:18080").rstrip("/")
SITE_KEY = bytes.fromhex(os.environ.get("MIGA_HTTP_SITE_KEY", "1" * 64))
DB_CONTAINER = os.environ.get("MIGA_HTTP_DB_CONTAINER", "miga11-http-db")
DB_ROOT_PASSWORD = os.environ.get("MIGA_HTTP_DB_ROOT_PASSWORD", "testroot")
DB_NAME = os.environ.get("MIGA_HTTP_DB_NAME", "miga_web")
BOB_ID = int(sys.argv[1])
BOB_SEED = sys.argv[2]
passed = 0


def check(cond, message):
    global passed
    if not cond:
        raise AssertionError(message)
    passed += 1
    print("PASS", message)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class Client:
    def __init__(self):
        self.jar = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(
            urllib.request.HTTPCookieProcessor(self.jar), NoRedirect())

    def request(self, method, path, data=None):
        body = urllib.parse.urlencode(data).encode() if data is not None else None
        request = urllib.request.Request(BASE + path, data=body, method=method)
        try:
            with self.opener.open(request, timeout=20) as response:
                return response.status, response.headers, response.read().decode("utf-8", "replace")
        except urllib.error.HTTPError as error:
            return error.code, error.headers, error.read().decode("utf-8", "replace")

    def get(self, path):
        return self.request("GET", path)

    def post(self, path, data):
        return self.request("POST", path, data)


def csrf(body):
    match = re.search(r'name="csrf" value="([a-f0-9]{64})"', body)
    assert match, "csrf token not found"
    return match.group(1)


def db(statement):
    if not re.fullmatch(r"[A-Za-z0-9_]+", DB_NAME):
        raise RuntimeError("invalid stand database name")
    result = subprocess.run(
        ["docker", "exec", "-e", "MYSQL_PWD=" + DB_ROOT_PASSWORD, DB_CONTAINER,
         "mariadb", "--protocol=socket", "-uroot", "-N", "-B",
         "-e", "USE " + DB_NAME + "; " + statement],
        capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(result.stderr)
    return result.stdout.strip()


def login(client, name, password):
    status, _, body = client.get("/?p=login")
    assert status == 200
    return client.post("/?p=login", {"csrf": csrf(body), "action": "login",
                                     "name": name, "password": password})


def totp(secret, step):
    digest = hmac.new(secret, struct.pack(">Q", step), hashlib.sha1).digest()
    offset = digest[19] & 15
    number = int.from_bytes(digest[offset:offset + 4], "big") & 0x7fffffff
    return f"{number % 1000000:06d}"


def main():
    # Public pages, no login, share cards and hints.
    guest = Client()
    status, headers, body = guest.get("/")
    check(status == 200, "catalog returns 200")
    check("Списки правил" in body and "Обновление приложения" in body, "catalog shows both cards")
    check(f'value="{BASE}"' in body, "card address equals current request origin")
    check("Личный кабинет" not in body, "guest header has no account link")
    check("Почта SMTP" not in body and "SMTP" not in body, "no SMTP in public page")
    status, _, body = guest.get("/?p=login")
    check(status == 200 and "Забыли пароль?" in body, "login page")
    check("nonce-" in headers.get("Content-Security-Policy", ""), "CSP nonce kept")
    status, _, body = guest.get("/?p=forgot")
    check(status == 200 and "Обратитесь к администратору" in body, "forgot page hints admin")
    check('name="email"' not in body and 'type="email"' not in body and "SMTP" not in body,
          "forgot page has no email/SMTP form")
    status, _, body = guest.get("/?p=register")
    check(status == 200 and 'name="email"' not in body, "registration has no email field")

    # Guest direct download before publication.
    status, _, body = guest.get("/?p=download")
    check(status == 200 and "Выпуск ещё не опубликован" in body, "download empty state")
    check("Списки правил" in body and "Обновление приложения" in body, "download page shows cards")
    check("Ссылка пока не задана" not in body, "old empty text removed")

    # Alice: login, account page, password change, second session invalidation.
    alice = Client()
    status, headers, _ = login(alice, "alice", "Alice-Test-Pass-12345")
    check(status == 303 and headers.get("Location") == "?p=catalog", "alice login redirect")
    status, _, body = alice.get("/?p=account")
    check(status == 200 and "Личный кабинет" in body and "Смена пароля" in body, "account page")
    check("change-password" in body and 'name="new_password"' in body and 'name="repeat"' in body,
          "password change form always visible")
    check("Личный кабинет" in body and "alice" in body, "header has named account link")
    status, headers, _ = alice.get("/?p=security")
    check(status == 303 and headers.get("Location") == "?p=account", "security alias redirect")
    second = Client()
    status, _, _ = login(second, "alice", "Alice-Test-Pass-12345")
    check(status == 303, "second alice session")
    token = csrf(body)
    status, _, error = alice.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Wrong-Test-Pass-12345",
        "new_password": "Alice-New-Pass-999", "repeat": "Alice-New-Pass-999"})
    check(status == 400 and "Неверный текущий пароль" in error, "wrong current password message")
    token = csrf(error) if 'name="csrf"' in error else csrf(alice.get("/?p=account")[2])
    status, _, error = alice.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Alice-Test-Pass-12345",
        "new_password": "Alice-New-Pass-999", "repeat": "Alice-New-Pass-000"})
    check(status == 400 and "Пароли не совпадают" in error, "repeat mismatch message")
    token = csrf(error) if 'name="csrf"' in error else csrf(alice.get("/?p=account")[2])
    status, _, error = alice.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Alice-Test-Pass-12345",
        "new_password": "Alice-Test-Pass-12345", "repeat": "Alice-Test-Pass-12345"})
    check(status == 400 and "отличаться" in error, "same password rejected")
    token = csrf(error) if 'name="csrf"' in error else csrf(alice.get("/?p=account")[2])
    status, _, error = alice.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Alice-Test-Pass-12345",
        "new_password": "short", "repeat": "short"})
    check(status == 400 and "от 12 до 72" in error, "short password rejected")
    token = csrf(error) if 'name="csrf"' in error else csrf(alice.get("/?p=account")[2])
    status, headers, _ = alice.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Alice-Test-Pass-12345",
        "new_password": "Alice-New-Pass-999", "repeat": "Alice-New-Pass-999"})
    check(status == 303 and headers.get("Location") == "?p=account", "password changed redirect")
    status, _, body = alice.get("/?p=account")
    check(status == 200 and "Пароль изменён. Остальные сеансы завершены." in body,
          "success message and current session kept")
    status, headers, _ = second.get("/?p=account")
    check(status == 303 and headers.get("Location") == "?p=login", "other session invalidated")
    old = Client()
    status, _, error = login(old, "alice", "Alice-Test-Pass-12345")
    check(status == 400 and "Неверные данные" in error, "old password no longer works")
    new = Client()
    status, _, _ = login(new, "alice", "Alice-New-Pass-999")
    check(status == 303, "new password works")
    check(db("SELECT COUNT(*) FROM miga_audit WHERE event='password.change' AND actor="
             "(SELECT id FROM miga_users WHERE name='alice')") == "1", "password.change audited")

    # Admin: all users, search, roles/states, no hashes, reset one-time link, review, invite.
    admin = Client()
    status, headers, _ = login(admin, "owner", "Owner-Test-Pass-12345")
    check(status == 303 and headers.get("Location") == "?p=catalog", "admin login")
    status, _, body = admin.get("/?p=admin&section=users")
    check(status == 200 and "Все пользователи" in body, "all users section")
    for name in ("owner", "alice", "pendinguser", "pending2", "rejecteduser"):
        check(name in body, "user listed: " + name)
    check("Администратор" in body and "Пользователь" in body, "roles shown")
    check("Активен" in body and "Ожидает" in body and "Отклонён" in body, "states shown")
    check("password_hash" not in body and "$2y$" not in body, "no password hash in HTML")
    check("Почта SMTP" not in body and "smtp" not in body.lower(), "no SMTP section")
    status, _, search = admin.get("/?p=admin&section=users&q=alice")
    check("alice" in search and "всего 1" in search, "search filters users")
    status, _, empty = admin.get("/?p=admin&section=users&q=nobody-here")
    check("Пользователи не найдены" in empty, "empty search state")
    check("reset=alice" in body, "reset link offered for active user")
    check("reset=owner" not in body and "reset=pendinguser" not in body,
          "no reset link for admin/pending")
    check("Выдать ссылку" in body and "Сбросить пароль" in body, "reset panel present")
    page_token = csrf(body)
    status, _, error = admin.post("/?p=admin", {
        "csrf": page_token, "action": "admin-reset", "name": "owner",
        "password": "Owner-Test-Pass-12345"})
    check(status == 400 and "активного пользователя без прав администратора" in error,
          "admin reset of admin rejected")
    status, headers, _ = admin.post("/?p=admin", {
        "csrf": page_token, "action": "admin-reset", "name": "alice",
        "password": "Owner-Test-Pass-12345"})
    check(status == 303 and headers.get("Location") == "?p=admin", "admin reset issued")
    status, _, issued = admin.get("/?p=admin")
    match = re.search(r"\?p=reset#([a-f0-9]{64})", issued)
    check(match is not None, "reset link shown once")
    reset_token = match.group(1)
    status, _, _ = admin.get("/?p=admin")
    status, _, again = admin.get("/?p=admin")
    check(reset_token not in again, "reset link not shown again")
    resetter = Client()
    status, _, page = resetter.get("/?p=reset")
    check(status == 200 and "Новый пароль" in page, "reset page")
    check('name="token"' in page and 'value=""">' not in page, "reset token input markup")
    status, headers, _ = resetter.post("/?p=reset", {
        "csrf": csrf(page), "action": "reset", "token": reset_token,
        "new_password": "Alice-Reset-Pass-777", "repeat": "Alice-Reset-Pass-777"})
    check(status == 303 and headers.get("Location") == "?p=login", "reset link works")
    status, _, error = login(Client(), "alice", "Alice-Reset-Pass-777")
    check(status == 303, "reset password works")
    reuse = Client()
    status, _, page = reuse.get("/?p=reset")
    status, _, error = reuse.post("/?p=reset", {
        "csrf": csrf(page), "action": "reset", "token": reset_token,
        "new_password": "Alice-Reset-Pass-888", "repeat": "Alice-Reset-Pass-888"})
    check(status == 400 and "недействительна" in error, "reset link is one-time")

    pending_id = db("SELECT id FROM miga_users WHERE name='pendinguser'")
    pending2_id = db("SELECT id FROM miga_users WHERE name='pending2'")
    token = csrf(body)
    status, headers, _ = admin.post("/?p=admin", {
        "csrf": token, "action": "review", "id": pending_id, "decision": "active"})
    check(status == 303 and db("SELECT state FROM miga_users WHERE id=" + pending_id) == "active",
          "pending approved")
    status, headers, _ = admin.post("/?p=admin", {
        "csrf": token, "action": "review", "id": pending2_id, "decision": "rejected"})
    check(status == 303 and db("SELECT state FROM miga_users WHERE id=" + pending2_id) == "rejected",
          "pending rejected")
    status, headers, _ = admin.post("/?p=admin", {"csrf": token, "action": "invite"})
    check(status == 303, "invite created")
    status, _, issued = admin.get("/?p=admin")
    check(re.search(r"\?invite=[a-f0-9]{64}", issued) is not None, "invite link shown once")

    # Settings page, registration without email, login header.
    status, _, settings = admin.get("/?p=admin&section=settings")
    check(status == 200 and "автоматические" in settings and "ручная" in settings,
          "settings explain auto/manual links")
    check("Почта SMTP" not in settings and 'name="smtp' not in settings, "no SMTP settings")
    reg = Client()
    status, _, page = reg.get("/?p=register")
    status, headers, _ = reg.post("/?p=register", {
        "csrf": csrf(page), "action": "register", "name": "newreg",
        "password": "NewReg-Pass-12345", "repeat": "NewReg-Pass-12345"})
    check(status == 303 and headers.get("Location") == "?p=login", "registration without email")
    status, _, _ = login(Client(), "newreg", "NewReg-Pass-12345")
    check(status == 303, "registered user can login")

    # Download links: automatic rows, manual overrides, no intermediate /miga/.
    db("DELETE FROM miga_downloads; UPDATE miga_settings SET windows_url='', android_url='' WHERE id=1")
    db("INSERT INTO miga_downloads(platform,`release`,channel,url,updated) VALUES"
       "('windows','1.4.4','qa','https://mirror.example/MIGA-1.4.4.msi',UTC_TIMESTAMP())")
    status, _, body = guest.get("/?p=download")
    check(status == 200 and 'href="https://mirror.example/MIGA-1.4.4.msi"' in body,
          "automatic windows link is direct MSI")
    check("Версия 1.4.4" in body and "канал QA" in body, "release and channel label")
    check("Подписанный выпуск" in body and "Описание выпуска 1.4.4" in body,
          "download subtitle and release notes block")
    check("MIGA для Windows" in body and "MIGA для Android" in body, "platform cards")
    check("Скачать MSI" in body, "explicit MSI button label")
    check("Подключить MIGA к этому сайту" in body and "Настройки → Источник правил" in body and
          "Настройки → Обновления → Изменить источник…" in body, "shared connect section")
    check("Один клик — загрузка начинается сразу" in body, "download one-click note")
    check("/miga/" not in body, "full portal download page has no /miga/ link")
    check("Выпуск для этой платформы ещё не опубликован" in body, "android still shows empty state")
    db("UPDATE miga_settings SET windows_url='https://manual.example/win.msi',"
       "android_url='https://manual.example/app.apk' WHERE id=1")
    status, _, body = guest.get("/?p=download")
    check('href="https://manual.example/win.msi"' in body and
          'href="https://manual.example/app.apk"' in body, "manual links take priority")
    check("mirror.example" not in body, "automatic row not used when manual override present")
    db("DELETE FROM miga_downloads; UPDATE miga_settings SET windows_url='', android_url='' WHERE id=1")
    db("INSERT INTO miga_downloads(platform,`release`,channel,url,updated) VALUES"
       "('android','1.4.4','qa','https://mirror.example/MIGA-1.4.4.apk',UTC_TIMESTAMP())")
    status, _, body = guest.get("/?p=download")
    check('href="https://mirror.example/MIGA-1.4.4.apk"' in body, "automatic android link")
    check("Скачать APK" in body and "Скачать MSI" not in body, "explicit APK button label")

    # API compatibility and list pages.
    status, _, body = guest.get("/api.php?platform=windows")
    import json as _json
    data = _json.loads(body)
    check(status == 200 and "lists" in data and isinstance(data["lists"], list), "API catalog")
    check(any(item.get("name") == "DemoList" for item in data["lists"]), "API list visible")
    status, _, body = guest.get("/?p=catalog&id=1")
    check(status == 200 and "DemoList" in body, "catalog list detail")

    # 2FA user: password change requires code and preserves 2FA.
    secret = hmac.new(SITE_KEY, f"totp/{BOB_ID}/{BOB_SEED}".encode(), hashlib.sha256).digest()[:20]
    bob = Client()
    status, headers, _ = login(bob, "bob", "Bob-Test-Pass-12345")
    check(status == 303 and headers.get("Location") == "?p=verify", "2FA login asks code")
    status, _, page = bob.get("/?p=verify")
    step = int(time.time()) // 30
    status, headers, _ = bob.post("/?p=verify", {
        "csrf": csrf(page), "action": "verify", "code": totp(secret, step)})
    check(status == 303, "2FA login verified")
    status, _, page = bob.get("/?p=account")
    check(status == 200 and "Включена" in page, "2FA enabled shown")
    token = csrf(page)
    status, _, error = bob.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Bob-Test-Pass-12345",
        "new_password": "Bob-New-Pass-999", "repeat": "Bob-New-Pass-999", "code": "000000"})
    check(status == 400 and "Код неверен" in error, "2FA code required for password change")
    token = csrf(error) if 'name="csrf"' in error else csrf(bob.get("/?p=account")[2])
    status, headers, body = bob.post("/?p=account", {
        "csrf": token, "action": "change-password", "password": "Bob-Test-Pass-12345",
        "new_password": "Bob-New-Pass-999", "repeat": "Bob-New-Pass-999",
        "code": totp(secret, step + 1)})
    check(status == 303 and headers.get("Location") == "?p=account", "2FA password change")
    check(db(f"SELECT seed FROM miga_security WHERE user_id={BOB_ID}") == BOB_SEED,
          "2FA seed preserved")
    status, headers, _ = login(Client(), "bob", "Bob-New-Pass-999")
    check(status == 303 and headers.get("Location") == "?p=verify", "new password still needs 2FA")

    print(f"WEB CHECKS PASSED: {passed}")


if __name__ == "__main__":
    main()
