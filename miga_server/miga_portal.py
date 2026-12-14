"""Full MIGA site provisioning, restricted to the owner's SSH session."""
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit
import zipfile

LE = Path("/etc/letsencrypt")
BASE = Path("/var/lib/miga-rules")
CURRENT = BASE / "current"
BUNDLE = Path(__file__).with_name("miga_rules.zip")
RULES = "miga-rules"
UNIT = RULES + ".service"
PHP_CHECK = 'exit(PHP_VERSION_ID>=80200 && extension_loaded("pdo_mysql") && extension_loaded("session") ? 0 : 1);'


class PortalError(Exception):
    def __init__(self, code, detail=""):
        self.code, self.detail = code, detail
        super().__init__(code)


def run(*argv, data="", optional=False, output=subprocess.PIPE, timeout=45):
    # Never echo arguments, stderr or SQL to the administrator or journal.
    try:
        result = subprocess.run(argv, input=data.encode(), stdout=output, stderr=subprocess.DEVNULL,
                                env=dict(os.environ, LC_ALL="C", DEBIAN_FRONTEND="noninteractive"),
                                timeout=timeout, check=True)
        return (result.stdout or b"").decode("utf8", "replace").strip()
    except (OSError, subprocess.SubprocessError) as exc:
        if optional:
            return None
        raise PortalError("site_command_failed", Path(argv[0]).name) from exc


def candidate(package):
    info = run("apt-cache", "policy", package, optional=True) or ""
    match = re.search(r"Candidate:\s+(?:\d+:)?(\d+)\.(\d+)", info)
    return tuple(map(int, match.groups())) if match else ()


def database_supported(version):
    return bool(re.match(r"^11\.\d+.*MariaDB", version, re.I)
                or (version.startswith("8.") and "mariadb" not in version.lower()))


def free(port):
    try:
        with socket.socket() as probe:
            probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            probe.bind(("0.0.0.0", port))
            return True
    except OSError:
        return False


def tls_check(directory, host):
    cert, key = directory / "cert.pem", directory / "key.pem"
    if not any(p.exists() or p.is_symlink() for p in (cert, key)):
        return "certbot"
    try:
        ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain(str(cert), str(key), password="")
        run("openssl", "verify", "-verify_hostname", host, "-purpose", "sslserver",
            "-untrusted", str(cert), str(cert))
        return "valid"
    except (PortalError, OSError):
        return "invalid"


def dependencies(checks, errors, packages):
    if not BUNDLE.is_file():
        errors.append("portal_bundle")
    php = candidate("php-cli")
    version = run("php", "-r", 'echo PHP_MAJOR_VERSION.".".PHP_MINOR_VERSION;', optional=True)
    if version and re.fullmatch(r"\d+\.\d+", version):
        php = tuple(map(int, version.split(".")))
    checks["php"] = "unavailable"
    if php < (8, 2):
        errors.append("php")
    else:
        prefix = "php%d.%d" % php
        checks["php"] = prefix + " FPM PDO MySQL session"
        for suffix in ("cli", "fpm", "mysql"):
            pkg = prefix + "-" + suffix
            if run("dpkg-query", "-W", "-f=$" + "{Status}", pkg, optional=True) != "install ok installed":
                if not candidate(pkg):
                    errors.append(pkg)
                packages.append(pkg)
        if not packages and run("php", "-r", PHP_CHECK, optional=True) is None:
            errors.append("php_extensions")
    db = run("mysql", "--protocol=socket", "-NBe", "SELECT VERSION()", optional=True)
    checks["database"] = db or "unavailable"
    if db:
        if not database_supported(db):
            errors.append("database")
    elif Path("/var/lib/mysql").exists() or not free(3306) or shutil.which("mysqld") or shutil.which("mariadbd"):
        errors.append("existing_database")
    else:
        for pkg, major in (("mysql-server", 8), ("mariadb-server", 11)):
            version = candidate(pkg)
            if version and version[0] == major:
                checks["database"] = "%s %d.%d" % (pkg, *version)
                packages.append(pkg)
                break
        else:
            errors.append("database")


def preflight(args, mirror, full=True):
    host = urlsplit(args.origin).hostname
    if not host or not re.fullmatch(r"(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}", host) \
            or urlsplit(args.origin).port not in (None, 443):
        raise PortalError("invalid_site_domain")
    release = Path("/etc/os-release")
    system = dict(line.split("=", 1) for line in release.read_text().splitlines()
                  if "=" in line) if release.is_file() else {}
    distro = system.get("ID", "").strip('"')
    checks = {"os": distro + " " + system.get("VERSION_ID", "").strip('"')}
    errors, packages = [], []
    if distro not in ("debian", "ubuntu") or not Path("/run/systemd/system").is_dir():
        errors.append("os")
    marker = args.service_dir / "portal-host"
    current = mirror.load_state(args.state_dir)
    try:
        addresses = {item[4][0] for item in socket.getaddrinfo(host, 443, socket.AF_INET)}
    except OSError:
        addresses = set()
    local = run("ip", "-o", "-4", "addr", "show", optional=True) or ""
    ips = set(re.findall(r"\binet ([0-9.]+)/", local))
    checks["domain"] = host if addresses and addresses <= ips else "dns_mismatch"
    if checks["domain"] != host or current.get("origin") not in (None, args.origin) or (
            marker.exists() and marker.read_text().strip() != host):
        errors.append("domain")
    try:
        tls = tls_plan(args.tls_dir, host)[0]
    except PortalError as exc:
        errors.append(exc.code)
        tls = "blocked"
    checks["tls"] = tls
    if tls == "invalid":
        errors.append("tls")
    if tls == "certbot":
        if not shutil.which("certbot"):
            if not candidate("certbot"):
                errors.append("certbot")
            packages.append("certbot")
    site_unit = args.unit_dir / mirror.SERVICE_NAME
    managed = site_unit.is_file() and str(args.service_dir / "miga-site.py") in site_unit.read_text()
    if site_unit.exists() and not managed:
        errors.append("foreign_site")
    if (tls == "certbot" and not free(80)) or not (free(443) or (managed and mirror._service_active())):
        errors.append("ports")
    checks["ports"] = "busy" if "ports" in errors else "443 ready" + (", 80 ready" if tls == "certbot" else "")
    if full:
        dependencies(checks, errors, packages)
        if CURRENT.is_symlink() and not all((CURRENT / n).is_file() for n in ("config.php", "security.key", "db-name")):
            errors.append("incomplete_install")
        unit = args.unit_dir / UNIT
        if unit.exists() and (not CURRENT.is_symlink() or "/var/lib/miga-rules/current/php-fpm.conf" not in unit.read_text()):
            errors.append("foreign_service")
    return {"ok": True, "ready": not errors, "checks": checks, "errors": errors, "packages": packages,
            "mode": "full" if marker.is_file() else "light", "owner_required": not CURRENT.is_symlink()}


def credentials(stream):
    try:
        owner = json.loads(stream.readline(4097))
        login, password = owner["login"], owner["password"]
        if not re.fullmatch(r"[\w.-]{3,64}", login) or "\0" in password or not 12 <= len(password.encode()) <= 72:
            raise ValueError()
        return {"login": login, "password": password}
    except (KeyError, ValueError, TypeError, AttributeError) as exc:
        raise PortalError("invalid_owner") from exc


INSTALL = r"""
require 'src/repository.php';
$data = json_decode(stream_get_contents(STDIN), true, 8, JSON_THROW_ON_ERROR);
if (isset($data['config'])) {
    $cfg = $data['config'];
    install($cfg, $cfg, $data['login'], $data['password'], 'invite');
    $db = connectDb($cfg);
    sql($db, 'UPDATE miga_settings SET windows_url=?, android_url=? WHERE id=1', [$data['url'], $data['url']]);
}
$db = connectDb(require CONFIG);
ensure(schema($db) === SCHEMA && strlen(siteKey()) === 32);
ensure((bool)sql($db, "SELECT 1 FROM miga_users WHERE admin=1 AND state='active' LIMIT 1")->fetchColumn());
"""


def sql(statement):
    run("mysql", "--protocol=socket", data=statement + ";\n")


def stage_files(directory):
    with zipfile.ZipFile(BUNDLE) as files:
        for item in files.namelist():
            if not re.fullmatch(r"public/(?:index\.php|api\.php|style\.css|favicon\.ico)|src/[\w-]+\.php", item):
                raise PortalError("invalid_portal_bundle")
            files.extract(item, directory)
    # The public wizard remains available in the standalone FTP distribution only.
    index = directory / "public/index.php"
    code = index.read_text("utf8")
    guard = "if (!is_file(__DIR__.'/../config.php')) { http_response_code(503); exit; }"
    index.write_text(code.replace("declare(strict_types=1);", "declare(strict_types=1);\n" + guard, 1), "utf8")
    if guard not in index.read_text("utf8"):
        raise PortalError("invalid_portal_bundle")


def provision(args, mirror, owner, directory, cleanup):
    stage_files(directory)
    if CURRENT.is_symlink():
        name = (CURRENT / "db-name").read_text().strip()
        if not re.fullmatch("miga[a-f0-9]{16}", name):
            raise PortalError("invalid_portal_database")
        backup = Path(tempfile.mkdtemp(dir=BASE, prefix="backup-"))
        with (backup / "database.sql").open("xb") as dump:
            run("mysqldump", "--protocol=socket", "--single-transaction", "--no-tablespaces", name,
                output=dump, timeout=300)
        for file in ("config.php", "security.key", "db-name"):
            shutil.copyfile(CURRENT / file, backup / file)
            shutil.copyfile(backup / file, directory / file)
        payload = {}
    else:
        name = "miga" + secrets.token_hex(8)
        password = secrets.token_hex(24)
        sql("CREATE DATABASE " + name + " CHARACTER SET utf8mb4")
        cleanup.append("DROP DATABASE " + name)
        user = "'" + name + "'@'localhost'"
        sql("CREATE USER " + user + " IDENTIFIED BY '" + password + "'")
        cleanup.append("DROP USER " + user)
        sql("GRANT SELECT,INSERT,UPDATE,DELETE,CREATE,REFERENCES ON " + name + ".* TO " + user)
        (directory / "db-name").write_text(name)
        payload = dict(owner, url=args.origin + "/miga/", config={
            "host": "localhost", "port": 3306, "database": name, "user": name, "password": password})
    # Refuse unrecognised live schemas instead of migrating them in place.
    run("php", "-r", "chdir('" + str(directory) + "');" + INSTALL, data=json.dumps(payload))
    if payload:
        sql("REVOKE CREATE,REFERENCES ON " + name + ".* FROM " + user)
    for path in [directory, *directory.rglob("*")]:
        mirror._ensure_mode(path, 0o750 if path.is_dir() else 0o640, RULES, strict=True)

FPM = """[global]
error_log = /proc/self/fd/2
daemonize = no
[miga]
user = miga-rules
group = miga-rules
listen = /run/miga-rules/php.sock
listen.owner = miga-site
listen.mode = 0600
pm = ondemand
pm.max_children = 6
request_terminate_timeout = 25s
security.limit_extensions = .php
php_admin_flag[display_errors] = off
php_admin_value[session.save_path] = /tmp
php_admin_flag[session.cookie_secure] = on
"""
FPM_UNIT = """[Unit]
Description=MIGA Rules PHP
After=network.target mysql.service mariadb.service
[Service]
RuntimeDirectory=miga-rules
ExecStart=/usr/sbin/php-fpm%s -F -y /var/lib/miga-rules/current/php-fpm.conf
Restart=on-failure
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
NoNewPrivileges=yes
PrivateDevices=yes
[Install]
WantedBy=multi-user.target
"""
RENEW = """#!/bin/sh
set -eu
[ "$RENEWED_LINEAGE" = /etc/letsencrypt/live/miga-downloads ] || exit 0
cd /etc/miga-site/tls
install -m 0640 -g miga-site "$RENEWED_LINEAGE/privkey.pem" key.pem.new
install -m 0644 "$RENEWED_LINEAGE/fullchain.pem" cert.pem.new
mv key.pem.new key.pem
mv cert.pem.new cert.pem
systemctl try-restart miga-site.service
"""


def tls_plan(directory, host):
    # Reserve an unpredictable lineage before certbot so even a killed process
    # can resume without claiming an administrator's existing certificate.
    pending = directory / ".miga-certbot"
    hook = LE / "renewal-hooks/deploy/miga-downloads"
    if os.path.lexists(pending):
        if pending.is_symlink() or not pending.is_file():
            raise PortalError("tls")
        domain, _, name = pending.read_text().partition("\n")
        if domain != host or not re.fullmatch("miga-downloads-[a-f0-9]{32}", name):
            raise PortalError("tls")
    else:
        state = tls_check(directory, host)
        if state != "certbot":
            return state, None
        if os.path.lexists(LE / "live/miga-downloads") or os.path.lexists(hook):
            raise PortalError("certificate_exists")
        return state, None

    source = LE / "live" / name
    script = RENEW.replace("/live/miga-downloads", "/live/" + name).encode()
    if os.path.lexists(hook) and (hook.is_symlink() or not hook.is_file() or hook.read_bytes() != script):
        raise PortalError("certificate_exists")
    issued = os.path.lexists(source)
    # A partial lineage may still have renewal metadata or archived keys.
    # Keep the reservation until the same lineage has been restored.
    if source.is_symlink() or (issued and not source.is_dir()):
        raise PortalError("certificate_exists")
    if issued:
        for original in ("privkey.pem", "fullchain.pem"):
            path = source / original
            if not path.is_file() or not path.stat().st_size:
                raise PortalError("certificate_incomplete", name)
    elif any(os.path.lexists(path) for path in (LE / "archive" / name, LE / "renewal" / (name + ".conf"), hook)):
        raise PortalError("certificate_incomplete", name)
    for target, original in (("key.pem", "privkey.pem"), ("cert.pem", "fullchain.pem")):
        path = directory / target
        if os.path.lexists(path) and (path.is_symlink() or not path.is_file() or
                                    not (source / original).is_file() or
                                    path.read_bytes() != (source / original).read_bytes()):
            raise PortalError("tls")
    return ("resume" if issued else "certbot"), (source, hook, script)


def setup_tls(args, mirror, host):
    directory = args.tls_dir
    pending = directory / ".miga-certbot"
    state, plan = tls_plan(directory, host)
    if state == "certbot":
        if not plan:
            name = "miga-downloads-" + secrets.token_hex(16)
            if any(os.path.lexists(path) for path in (LE / "live" / name, LE / "archive" / name,
                                                       LE / "renewal" / (name + ".conf"))):
                raise PortalError("certificate_exists")
            mirror.write_atomic(pending, (host + "\n" + name).encode(), 0o600)
            _, plan = tls_plan(directory, host)
        run("certbot", "certonly", "--standalone", "--non-interactive", "--agree-tos",
            "--register-unsafely-without-email", "--cert-name", plan[0].name, "-d", host, timeout=180)
        state, plan = tls_plan(directory, host)
    if state != "resume":
        raise PortalError("tls_identity_invalid")
    source, hook, script = plan
    for target, original, mode in (("key.pem", "privkey.pem", 0o600), ("cert.pem", "fullchain.pem", 0o644)):
        if not os.path.lexists(directory / target):
            mirror.write_atomic(directory / target, (source / original).read_bytes(), mode)
    if tls_check(directory, host) != "valid":
        raise PortalError("tls_identity_invalid")
    return pending, hook, script


def point(directory):
    link = BASE / ("next-" + secrets.token_hex(6))
    link.symlink_to(directory)
    link.replace(CURRENT)


def start_portal(args, mirror, owner, directory, cleanup):
    run("php", "-r", PHP_CHECK)
    version = run("php", "-r", 'echo PHP_MAJOR_VERSION.".".PHP_MINOR_VERSION;')
    if not re.fullmatch(r"\d+\.\d+", version):
        raise PortalError("php_version")
    if not database_supported(run("mysql", "--protocol=socket", "-NBe", "SELECT VERSION()")):
        raise PortalError("database_version")
    mirror._ensure_run_user(RULES)
    provision(args, mirror, owner, directory, cleanup)
    mirror.write_atomic(directory / "php-fpm.conf", FPM.encode())
    mirror.write_atomic(args.unit_dir / UNIT, (FPM_UNIT % version).encode())
    point(directory)
    run("systemctl", "daemon-reload")
    run("systemctl", "enable", UNIT)
    run("systemctl", "restart", UNIT)
    import miga_fastcgi
    for _ in range(50):
        if Path(miga_fastcgi.SOCKET).is_socket():
            break
        time.sleep(.1)
    raw = miga_fastcgi.request({
        "SCRIPT_FILENAME": miga_fastcgi.ROOT + "/api.php", "SCRIPT_NAME": "/api.php",
        "REQUEST_METHOD": "GET", "QUERY_STRING": "platform=windows", "HTTPS": "on",
        "SERVER_PROTOCOL": "HTTP/1.1", "REMOTE_ADDR": "127.0.0.1"}, b"")
    status, _, response = miga_fastcgi.parse_response(raw)
    if status != 200 or not isinstance(json.loads(response).get("lists"), list):
        raise PortalError("portal_probe_failed")
    for name in ("style.css", "favicon.ico"):
        mirror.write_atomic(args.service_dir / name, (directory / "public" / name).read_bytes())


def apply(args, mirror, result, owner):
    full = args.mode == "full"
    host = result["checks"]["domain"]
    marker = args.service_dir / "portal-host"
    page = args.site_root / "miga/index.html"
    previous = CURRENT.resolve(strict=True) if CURRENT.is_symlink() else None
    running = mirror._service_active()
    changed = [args.service_dir / n for n in ("miga-site.py", "miga_fastcgi.py", "miga_site_page.py",
                                              "style.css", "favicon.ico", "portal-host", "site-origin")]
    changed.append(args.unit_dir / mirror.SERVICE_NAME)
    if full:
        changed.append(args.unit_dir / UNIT)
    if not page.exists():
        changed.append(page)
    snapshots = {p: p.read_bytes() if p.is_file() else None for p in changed}
    directory, cleanup = None, []
    packages = result["packages"]
    if packages:
        cmd = ["apt-get", "--no-remove", "--no-upgrade", "--no-install-recommends", "install", *packages]
        plan = run(*cmd, "-s")
        if re.search(r"^(Remv |Inst \S+ \[)", plan, re.M):
            raise PortalError("package_changes_existing")
        run(*cmd, "-y", timeout=600)
    renewal = None
    if result["checks"]["tls"] in ("certbot", "resume"):
        renewal = setup_tls(args, mirror, host)
    try:
        if not page.exists():
            mirror.write_atomic(page, mirror.page.render({"enabled": True}).encode())
        mirror.prepare_site_runtime(args)
        if full:
            BASE.mkdir(mode=0o755, exist_ok=True)
            BASE.chmod(0o755)
            directory = Path(tempfile.mkdtemp(dir=BASE, prefix="release-"))
            start_portal(args, mirror, owner, directory, cleanup)
        run("systemctl", "daemon-reload")
        run("systemctl", "enable", mirror.SERVICE_NAME)
        run("systemctl", "restart", mirror.SERVICE_NAME)
        # Verify the actual local TLS listener with SNI before opening the portal.
        for _ in range(50):
            try:
                with socket.create_connection(("127.0.0.1", 443), timeout=3) as conn:
                    with ssl.create_default_context().wrap_socket(conn, server_hostname=host) as tls:
                        tls.sendall(b"HEAD /miga/ HTTP/1.1\r\nHost: " + host.encode() + b"\r\nConnection: close\r\n\r\n")
                        if b" 200 " in tls.recv(100):
                            break
            except OSError:
                pass
            time.sleep(.1)
        else:
            raise PortalError("site_probe_failed")
        if full:
            mirror.write_atomic(marker, host.encode())
        elif marker.exists():
            marker.unlink()
            run("systemctl", "disable", "--now", UNIT)
        mirror.write_atomic(args.service_dir / "site-origin", args.origin.encode())
        mirror.journal(args.state_dir, "site_mode", args.mode)
        if renewal:
            pending, hook, script = renewal
            tls_plan(args.tls_dir, host)
            mirror.write_atomic(hook, script, 0o700)
            pending.unlink()
    except BaseException:
        if directory and CURRENT.is_symlink() and CURRENT.resolve() == directory:
            run("systemctl", "disable", "--now", UNIT, optional=True)
            if previous:
                point(previous)
            else:
                CURRENT.unlink()
        for path, data in snapshots.items():
            if data is None:
                path.unlink(missing_ok=True)
            else:
                mirror.write_atomic(path, data)
        run("systemctl", "daemon-reload", optional=True)
        if result["mode"] == "full":
            run("systemctl", "enable", "--now", UNIT)
        if running:
            run("systemctl", "restart", mirror.SERVICE_NAME)
        else:
            run("systemctl", "disable", "--now", mirror.SERVICE_NAME, optional=True)
        for statement in reversed(cleanup):
            sql(statement)
        if directory:
            shutil.rmtree(directory)
        raise
    return dict(result, mode=args.mode, owner_required=not CURRENT.is_symlink(), packages=[])


def manage(args, mirror):
    if args.operation == "site-preflight":
        return preflight(args, mirror, args.mode == "full")
    if args.mode == "light" and (args.service_dir / "portal-host").exists():
        unit = args.unit_dir / UNIT
        if not unit.is_file() or "/var/lib/miga-rules/current/php-fpm.conf" not in unit.read_text():
            raise PortalError("foreign_service")
    if not mirror._is_root() or args.service_dir != mirror.DEFAULT_SERVICE_DIR or args.run_user != "miga-site" \
            or args.site_port != 443 or args.tls_dir != mirror.DEFAULT_TLS_DIR or args.unit_dir != mirror.DEFAULT_UNIT_DIR:
        raise PortalError("site_root_required")
    result = preflight(args, mirror, args.mode == "full")
    if not result["ready"]:
        raise PortalError("site_preflight_failed", ", ".join(result["errors"]))
    owner = credentials(sys.stdin) if args.mode == "full" and result["owner_required"] else None
    return apply(args, mirror, result, owner)
