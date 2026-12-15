"""Full MIGA site provisioning, restricted to the owner's SSH session."""
import ipaddress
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
PORTAL_SCHEMA = 7


class PortalError(Exception):
    def __init__(self, code, detail=""):
        self.code, self.detail = code, detail
        super().__init__(code)


def run(*argv, data="", optional=False, output=subprocess.PIPE, timeout=45, help_text=False):
    # Never echo arguments, stderr or SQL to the administrator or journal.
    try:
        result = subprocess.run(argv, input=data.encode(), stdout=output,
                                stderr=subprocess.STDOUT if help_text else subprocess.DEVNULL,
                                env=dict(os.environ, LC_ALL="C", DEBIAN_FRONTEND="noninteractive"),
                                timeout=timeout, check=True)
        return (result.stdout or b"").decode("utf8", "replace").strip()
    except (OSError, subprocess.SubprocessError) as exc:
        if optional:
            return None
        raise PortalError("site_command_failed", Path(argv[0]).name) from exc


import miga_nginx as nginx
import miga_runtime
import miga_acme


def runtime():
    return miga_runtime.Runtime(BASE, run, PortalError)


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
        run("openssl", "verify", "-verify_ip" if is_ipv4(host) else "-verify_hostname", host, "-purpose", "sslserver",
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


def is_ipv4(host):
    return bool(host and re.fullmatch(r"[0-9.]+", host))


def ip_certbot_timer():
    binary = shutil.which("certbot")
    version = run("certbot", "--version", optional=True) or ""
    match = re.search(r"\bcertbot (\d+)\.(\d+)", version)
    if not binary or not match or tuple(map(int, match.groups())) < (5, 3):
        raise PortalError("certbot_ip_unsupported")
    help_text = run("certbot", "--help", "all", optional=True) or ""
    if not all(flag in help_text for flag in ("--ip-address", "--preferred-profile", "--standalone")):
        raise PortalError("certbot_ip_unsupported")
    # A snap executable can be linked as /usr/bin/certbot.
    timer = ("snap.certbot.renew.timer" if binary.startswith("/snap/") or
             Path(binary).resolve().name == "snap" else "certbot.timer")
    if run("systemctl", "show", timer, "-p", "LoadState", "--value", optional=True) != "loaded":
        raise PortalError("certbot_renewal_unavailable")
    return timer


def enable_ip_renewal():
    timer = ip_certbot_timer()
    if run("systemctl", "is-enabled", timer, optional=True) != "enabled" or \
            run("systemctl", "is-active", timer, optional=True) != "active":
        run("systemctl", "enable", "--now", timer, optional=True)
        if run("systemctl", "is-enabled", timer, optional=True) != "enabled" or \
                run("systemctl", "is-active", timer, optional=True) != "active":
            raise PortalError("certbot_renewal_unavailable")


def preflight(args, mirror, full=True):
    host = urlsplit(args.origin).hostname
    ipv4 = is_ipv4(host)
    if ipv4:
        try:
            address = ipaddress.IPv4Address(host)
        except ValueError as exc:
            raise PortalError("invalid_site_ipv4") from exc
        if str(address) != host or not address.is_global or address.is_multicast or address.is_reserved \
                or host.startswith("192.88.99.") or (host.startswith("192.0.0.") and host not in ("192.0.0.9", "192.0.0.10")):
            raise PortalError("invalid_site_ipv4")
    elif not host or not re.fullmatch(r"(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}", host):
        raise PortalError("invalid_site_domain")
    if urlsplit(args.origin).port not in (None, 443):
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
        addresses = {host} if ipv4 else {item[4][0] for item in socket.getaddrinfo(host, 443, socket.AF_INET)}
    except OSError:
        addresses = set()
    local = run("ip", "-o", "-4", "addr", "show", optional=True) or ""
    ips = set(re.findall(r"\binet ([0-9.]+)/", local))
    checks["domain"] = host if addresses and addresses <= ips else ("ipv4_not_local" if ipv4 else "dns_mismatch")
    if checks["domain"] != host:
        errors.append("ipv4_not_local" if ipv4 else "domain")
    elif current.get("origin") not in (None, args.origin) or (
            marker.exists() and marker.read_text().strip() != host):
        errors.append("domain")
    listeners = nginx.listeners(run)
    checks["listeners"] = listeners
    config = nginx.legacy(host) if ipv4 and listeners.get("443") == "nginx" else None
    if config:
        checks["legacy_site"] = nginx.STATIC in config
        if (nginx.PROXY in config and not (args.service_dir / "nginx-managed").is_file()
                or listeners.get("80") != "nginx" or run("nginx", "-t", optional=True) is None):
            errors.append("nginx_conflict")
        if run("systemctl", "is-active", "miga-site-cert.timer", optional=True) != "active":
            errors.append("certbot_renewal_unavailable")
        try:
            nginx.trusted(host)
        except (OSError, ValueError):
            errors.append("nginx_tls_invalid")
    try:
        tls = "nginx" if config else tls_plan(args.tls_dir, host)[0]
    except PortalError as exc:
        errors.append(exc.code)
        tls = "blocked"
    checks["tls"] = tls
    if tls == "invalid":
        errors.append("tls")
    if ipv4 and not config:
        if "-verify_ip" not in (run("openssl", "verify", "-help", optional=True, help_text=True) or ""):
            errors.append("openssl_verify_ip_unsupported")
        if tls in ("certbot", "resume"):
            if miga_acme.root(args.tls_dir, LE) != LE:
                miga_acme.Acme(args, run, PortalError).preflight(checks, errors, packages, candidate)
            elif not shutil.which("certbot") and candidate("certbot") >= (5, 3):
                packages.append("certbot")
            else:
                try:
                    checks["renewal"] = ip_certbot_timer()
                except PortalError as exc:
                    if (tls == "certbot" and not (args.tls_dir / ".miga-certbot").exists()
                            and not listeners and free(80) and free(443)):
                        miga_acme.Acme(args, run, PortalError).preflight(checks, errors, packages, candidate)
                    else:
                        errors.append(exc.code)
    elif tls == "certbot":
        if not shutil.which("certbot"):
            if not candidate("certbot"):
                errors.append("certbot")
            packages.append("certbot")
    site_unit = args.unit_dir / mirror.SERVICE_NAME
    managed = site_unit.is_file() and str(args.service_dir / "miga-site.py") in site_unit.read_text()
    if site_unit.exists() and not managed:
        errors.append("foreign_site")
    busy80 = tls == "certbot" and not free(80)
    busy443 = not config and not (free(443) or (managed and mirror._service_active()))
    if ipv4:
        if busy80:
            errors.append("port_80_busy")
        if busy443:
            errors.append("port_443_busy")
    elif busy80 or busy443:
        errors.append("ports")
    checks["ports"] = "busy" if busy80 or busy443 else "443 ready" + (", 80 ready" if tls == "certbot" else "")
    if config:
        checks["ports"] = "nginx"
    if full:
        native_errors, native_packages = [], []
        if not runtime().selected():
            dependencies(checks, native_errors, native_packages)
        if runtime().selected() or (native_errors and not CURRENT.is_symlink()):
            runtime().preflight(checks, errors, packages, candidate)
        else:
            errors.extend(native_errors)
            packages.extend(native_packages)
        packages = list(dict.fromkeys(packages))
        if CURRENT.is_symlink() and not all((CURRENT / n).is_file() for n in ("config.php", "security.key", "db-name")):
            errors.append("incomplete_install")
        unit = args.unit_dir / UNIT
        if unit.exists() and (not CURRENT.is_symlink() or "/var/lib/miga-rules/current/php-fpm.conf" not in unit.read_text()):
            errors.append("foreign_service")
    return {"ok": True, "ready": not errors, "checks": checks, "errors": errors, "packages": packages,
            "mode": "full" if marker.is_file() else "light", "owner_required": not CURRENT.is_symlink()}


def valid_owner_login(login):
    """Owner login contract shared with PHP checkAccount (\\pL\\pN_.-), 3..64 characters."""
    return (isinstance(login, str) and 3 <= len(login) <= 64
            and all(ch.isalnum() or ch in "_.-" for ch in login))


def credentials(stream):
    try:
        owner = json.loads(stream.readline(4097))
        login, password = owner["login"], owner["password"]
        if not valid_owner_login(login) or not isinstance(password, str) or \
                "\0" in password or not 12 <= len(password.encode()) <= 72:
            raise ValueError()
        result = {"login": login, "password": password}
        if "owner_request_id" in owner:
            if not re.fullmatch("[0-9a-fA-F]{32}", owner["owner_request_id"]):
                raise ValueError()
            result["owner_request_id"] = owner["owner_request_id"]
        return result
    except (KeyError, ValueError, TypeError, AttributeError) as exc:
        raise PortalError("owner_invalid") from exc


OWNER_ACCESS = r"""
chdir('/var/lib/miga-rules/current');
require 'src/repository.php';
$db = connectDb(require CONFIG);
ensure(schema($db) === SCHEMA);
$admins = sql($db, "SELECT u.id,u.name,IFNULL(s.epoch,'') epoch FROM miga_users u
    LEFT JOIN miga_security s ON s.user_id=u.id WHERE u.admin=1 AND u.state='active' LIMIT 2")->fetchAll();
ensure(count($admins) === 1);
$admin = $admins[0];
$data = json_decode(stream_get_contents(STDIN), true, 8, JSON_THROW_ON_ERROR);
if ($data !== null) {
    if (!hash_equals($admin['name'], $data['login'])) exit(0);
    require 'src/recovery.php';
    finishAccountChange($db, 'change-password', '', $data['password'], $admin);
}
echo $admin['name'];
"""


def owner_access(arguments, mirror):
    if not mirror._is_root() or arguments.service_dir != mirror.DEFAULT_SERVICE_DIR:
        raise PortalError("site_root_required")
    if not (arguments.service_dir / "portal-host").is_file() or not CURRENT.is_symlink() or \
            not (CURRENT / "config.php").is_file():
        raise PortalError("site_not_configured")
    owner = credentials(sys.stdin) if arguments.reset else None
    if owner and "owner_request_id" not in owner:
        raise PortalError("invalid_owner")
    try:
        login = runtime().php(OWNER_ACCESS, json.dumps(owner)) if runtime().selected() else run("runuser", "-u", RULES, "--", "php", "-r", OWNER_ACCESS, data=json.dumps(owner))
    except PortalError as exc:
        raise PortalError("owner_access_failed") from exc
    if owner and login != owner["login"]:
        raise PortalError("owner_mismatch")
    if not valid_owner_login(login):
        raise PortalError("owner_access_failed")
    if owner:
        mirror.write_atomic(arguments.service_dir / "owner-request-id", owner["owner_request_id"].encode(), 0o600)
    return {"ok": True, "login": login, "owner_reset": bool(owner)}


INSTALL = r"""
require 'src/repository.php';
$data = json_decode(stream_get_contents(STDIN), true, 8, JSON_THROW_ON_ERROR);
if (isset($data['config'])) {
    $cfg = $data['config'];
    try {
        install($cfg, $cfg, $data['login'], $data['password'], 'invite');
    } catch (Throwable $e) {
        echo ($e instanceof PDOException && $e->getCode() === '23000')
            ? 'MIGA_OWNER_TAKEN' : 'MIGA_INSTALL_FAILED';
        exit(0);
    }
}
$db = connectDb(require CONFIG);
ensure(schema($db) === SCHEMA && strlen(siteKey()) === 32);
ensure((bool)sql($db, "SELECT 1 FROM miga_users WHERE admin=1 AND state='active' LIMIT 1")->fetchColumn());
echo 'MIGA_OK';
"""

PORTAL_INSPECT = r"""
require 'src/repository.php';
$cfg = require CONFIG;
$db = connectDb($cfg);
echo json_encode(['schema'=>schema($db), 'target'=>SCHEMA, 'database'=>(string)$cfg['database'],
    'user'=>(string)$cfg['user']], JSON_UNESCAPED_SLASHES);
"""

PORTAL_MIGRATE = r"""
require 'src/repository.php';
$db = connectDb(require CONFIG);
try {
    migrate($db, schema($db));
} catch (Throwable $e) {
    echo 'MIGA_MIGRATION_FAILED';
    exit(0);
}
echo schema($db) === SCHEMA ? 'MIGA_MIGRATED' : 'MIGA_MIGRATION_FAILED';
"""

PORTAL_LEGACY_URLS = r"""
require 'src/repository.php';
$data = json_decode(stream_get_contents(STDIN), true, 8, JSON_THROW_ON_ERROR);
$db = connectDb(require CONFIG);
if (schema($db) !== SCHEMA) { echo 'MIGA_SCHEMA'; exit(0); }
sql($db, 'UPDATE miga_settings SET windows_url=\'\' WHERE id=1 AND windows_url=?', [$data['legacy']]);
sql($db, 'UPDATE miga_settings SET android_url=\'\' WHERE id=1 AND android_url=?', [$data['legacy']]);
echo 'MIGA_OK';
"""

PORTAL_LINKS = r"""
require 'src/repository.php';
$data = json_decode(stream_get_contents(STDIN), true, 8, JSON_THROW_ON_ERROR);
if (SCHEMA < 7) { echo 'portal_schema_incomplete'; exit(0); }
$db = connectDb(require CONFIG);
if (schema($db) !== SCHEMA) { echo 'portal_schema_incomplete'; exit(0); }
$db->beginTransaction();
try {
    sql($db, 'DELETE FROM miga_downloads');
    $seen = [];
    foreach ($data['rows'] as $row) {
        if (!in_array($row['platform'], ['windows','android'], true)) continue;
        if (isset($seen[$row['platform']])) continue;
        if (!is_string($row['url']) || strlen($row['url']) > 1024 || !str_starts_with($row['url'], 'https://')) continue;
        if (!preg_match('/^[0-9]{1,5}(\.[0-9]{1,5}){1,3}$/D', $row['release'])) continue;
        if (!in_array($row['channel'], ['qa','stable'], true)) continue;
        sql($db, 'INSERT INTO miga_downloads(platform,`release`,channel,url,updated)
            VALUES(?,?,?,?,UTC_TIMESTAMP())',
            [$row['platform'], $row['release'], $row['channel'], $row['url']]);
        $seen[$row['platform']] = true;
    }
    $db->commit();
} catch (Throwable $e) {
    if ($db->inTransaction()) $db->rollBack();
    echo 'portal_links_failed';
    exit(0);
}
echo 'updated';
"""

OWNER_CHECK = r"""
require 'src/repository.php';
$data = json_decode(stream_get_contents(STDIN), true, 8, JSON_THROW_ON_ERROR);
try {
    $db = connectDb(require CONFIG);
    echo sql($db, 'SELECT 1 FROM miga_users WHERE name=?', [$data['login']])->fetchColumn()
        ? 'taken' : 'available';
} catch (Throwable $e) {
    echo 'unavailable';
}
"""


def sql(statement):
    if runtime().selected():
        return runtime().sql(statement)
    run("mysql", "--protocol=socket", data=statement + ";\n")


def portal_php(directory, code, data="null"):
    if runtime().selected():
        return runtime().php(code, data, directory)
    return run("php", "-r", "chdir('" + str(directory) + "');" + code, data=data)


def restore_database(name, dump_path):
    # Keep CRLF inside SQL literals intact. Binary columns are dumped as hex.
    text = Path(dump_path).read_bytes().decode("utf8")
    if runtime().selected():
        runtime().restore(name, text)
    else:
        run("mysql", "--protocol=socket", name, data=text, timeout=300)


def backup_portal_database(arguments, mirror, name, target):
    try:
        with Path(target).open("xb") as dump:
            if runtime().selected():
                runtime().dump(name, dump)
            else:
                run("mysqldump", "--protocol=socket", "--single-transaction", "--no-tablespaces", "--hex-blob", name,
                    output=dump, timeout=300)
            if dump.tell() == 0:
                raise OSError("empty database dump")
    except (PortalError, OSError, subprocess.SubprocessError) as exc:
        mirror.journal(arguments.state_dir, "portal_backup", "dump_failed")
        raise PortalError("database_backup_failed") from exc


def download_rows(state):
    """Automatic portal rows, one per platform with MSI/APK preferred over MSP."""
    origin = (state.get("origin") or "").rstrip("/")
    selected = {}
    for installer in state.get("installers", []):
        platform = installer.get("platform")
        if platform not in ("windows", "android"):
            continue
        url = installer.get("url") or (origin + str(installer.get("path", "")))
        release = str(installer.get("release") or state.get("release") or "")
        channel = str(state.get("channel") or "")
        if not re.fullmatch(r"[0-9]{1,5}(\.[0-9]{1,5}){1,3}", release) or channel not in ("qa", "stable"):
            continue
        if not isinstance(url, str) or not url.startswith("https://") or len(url) > 1024:
            continue
        name = str(installer.get("name") or installer.get("path") or url).lower()
        rank = 1 if name.endswith(".msp") else 0
        row = {"platform": platform, "release": release, "channel": channel, "url": url}
        current = selected.get(platform)
        if current is None or rank < current[0]:
            selected[platform] = (rank, row)
    return [selected[platform][1] for platform in ("windows", "android") if platform in selected]


def backfill_portal_state(arguments, mirror, full):
    """Records the real site type in old state files and refreshes the static page.

    Older push publications did not store `full_portal`, so `/miga/` kept the official
    catalog card instead of the site's own catalog. A later site-mode/components update
    fills the field and re-renders the page.
    """
    try:
        state = mirror.load_state(arguments.state_dir)
    except Exception:
        return "state_missing"
    if not state.get("origin"):
        return "state_missing"
    old_state = dict(state)
    changed = state.get("full_portal") is not full
    page_path = Path(arguments.site_root) / "miga" / "index.html"
    rendered = None
    old_page = None
    if changed:
        state["full_portal"] = full
    if page_path.is_file():
        try:
            rendered = mirror.page.render(state).encode("utf-8")
            old_page = page_path.read_bytes()
        except (OSError, ValueError, KeyError, TypeError):
            try:
                mirror.journal(arguments.state_dir, "portal_page", "render_failed")
            except Exception:
                pass
            return "page_failed"
    if changed:
        try:
            mirror.save_state(arguments.state_dir, state)
        except Exception:
            try:
                mirror.journal(arguments.state_dir, "portal_state", "save_failed")
            except Exception:
                pass
            return "save_failed"
    if rendered is not None and rendered != old_page:
        try:
            mirror.write_atomic(page_path, rendered)
        except (OSError, ValueError, KeyError, TypeError):
            if changed:
                try:
                    mirror.save_state(arguments.state_dir, old_state)
                except Exception:
                    try:
                        mirror.journal(arguments.state_dir, "portal_state", "rollback_failed")
                    except Exception:
                        pass
            try:
                mirror.journal(arguments.state_dir, "portal_page", "write_failed")
            except Exception:
                pass
            return "page_failed"
    return "updated" if changed else "current"


def update_download_links(arguments, mirror):
    service_dir = Path(getattr(arguments, "service_dir", mirror.DEFAULT_SERVICE_DIR))
    if not (service_dir / "portal-host").is_file() or not CURRENT.is_symlink() or \
            not (CURRENT / "config.php").is_file():
        return "light"
    try:
        state = mirror.load_state(arguments.state_dir)
    except Exception:
        return "portal_links_failed"
    rows = download_rows(state)
    try:
        output = portal_php(CURRENT, PORTAL_LINKS, json.dumps({"rows": rows}))
    except PortalError:
        return "portal_links_failed"
    output = output.strip() if isinstance(output, str) else ""
    if output == "updated":
        return "ok"
    if output == "portal_schema_incomplete":
        return "portal_schema_incomplete"
    return "portal_links_failed"


def owner_check(arguments, mirror):
    login = getattr(arguments, "login", "")
    if not valid_owner_login(login):
        return {"ok": True, "state": "invalid", "available": False}
    if not (arguments.service_dir / "portal-host").is_file() or not CURRENT.is_symlink() or \
            not (CURRENT / "config.php").is_file():
        return {"ok": True, "state": "available", "available": True}
    try:
        output = portal_php(CURRENT, OWNER_CHECK, json.dumps({"login": login}))
    except PortalError as exc:
        raise PortalError("owner_check_failed") from exc
    output = output.strip() if isinstance(output, str) else ""
    if output not in ("taken", "available"):
        raise PortalError("owner_check_failed")
    return {"ok": True, "state": output, "available": output == "available"}


def migrate_existing_portal(arguments, mirror, directory, backup=None):
    """Migrates a deployed portal to the schema shipped in the staged release.

    The database dump in the caller's backup directory is the rollback point. The worker
    receives DDL rights only for the migration and gets the previous DML-only set back.
    """
    try:
        info = json.loads(portal_php(directory, PORTAL_INSPECT))
    except (PortalError, ValueError, TypeError) as exc:
        raise PortalError("portal_probe_failed") from exc
    if not isinstance(info, dict) or not isinstance(info.get("schema"), int) or \
            not isinstance(info.get("target"), int):
        raise PortalError("portal_probe_failed")
    schema, target = info["schema"], info["target"]
    database, user = info.get("database"), info.get("user")
    if not isinstance(database, str) or not re.fullmatch(r"miga[a-f0-9]{16}", database) or \
            not isinstance(user, str) or not re.fullmatch(r"[A-Za-z0-9_]{1,64}", user):
        raise PortalError("invalid_portal_database")
    if schema > target:
        raise PortalError("portal_schema_unsupported")
    if schema < target:
        grant = ("GRANT CREATE, ALTER, DROP, INDEX, REFERENCES ON " + database +
                 ".* TO '" + user + "'@'localhost'")
        revoke = ("REVOKE CREATE, ALTER, DROP, INDEX, REFERENCES ON " + database +
                  ".* FROM '" + user + "'@'localhost'")
        if not backup or not Path(backup).is_file():
            raise PortalError("database_backup_failed")
        # Persist the rollback location before the first DDL statement can commit.
        marker = directory / ".miga-database-backup"
        mirror.write_atomic(marker, json.dumps({"database": database, "dump": str(backup)}).encode(), 0o600)
        try:
            sql(grant)
        except PortalError:
            marker.unlink(missing_ok=True)
            raise
        migrated = False
        try:
            output = portal_php(directory, PORTAL_MIGRATE)
            if not isinstance(output, str) or output.strip() != "MIGA_MIGRATED":
                raise PortalError("portal_migration_failed")
            check = json.loads(portal_php(directory, PORTAL_INSPECT))
            migrated = isinstance(check, dict) and check.get("schema") == target
        except (PortalError, ValueError, TypeError):
            migrated = False
        finally:
            try:
                sql(revoke)
            except PortalError:
                migrated = False
                mirror.journal(arguments.state_dir, "portal_privileges", "revoke_failed")
        if not migrated:
            try:
                restore_database(database, backup)
                marker.unlink(missing_ok=True)
            except (PortalError, OSError, ValueError):
                mirror.journal(arguments.state_dir, "portal_rollback", "database_restore_failed")
            raise PortalError("portal_migration_failed")
    legacy = (getattr(arguments, "origin", "") or "").rstrip("/") + "/miga/"
    try:
        output = portal_php(directory, PORTAL_LEGACY_URLS, json.dumps({"legacy": legacy}))
    except PortalError as exc:
        raise PortalError("portal_settings_failed") from exc
    if not isinstance(output, str) or output.strip() != "MIGA_OK":
        raise PortalError("portal_settings_failed")


def stage_files(directory):
    with zipfile.ZipFile(BUNDLE) as files:
        for item in files.namelist():
            if not re.fullmatch(r"public/(?:index\.php|api\.php|style\.css|favicon\.ico)|src/[\w-]+\.php", item):
                raise PortalError("invalid_portal_bundle")
            files.extract(item, directory)
    # The public wizard remains available in the standalone FTP distribution only.
    # Allow read-only health probes while a failed migration can still roll back.
    guard = """if (!is_file(__DIR__.'/../config.php')) { http_response_code(503); exit; }
if (is_file(__DIR__.'/../.miga-database-backup') && $_SERVER['REQUEST_METHOD'] !== 'GET') {
    header('Retry-After: 30');
    http_response_code(503);
    exit('Обновление сайта. Повторите запрос позже.');
}"""
    for name in ("index.php", "api.php"):
        script = directory / "public" / name
        code = script.read_text("utf8")
        if "declare(strict_types=1);" not in code:
            raise PortalError("invalid_portal_bundle")
        script.write_text(code.replace("declare(strict_types=1);", "declare(strict_types=1);\n" + guard, 1), "utf8")


def provision(args, mirror, owner, directory, cleanup):
    stage_files(directory)
    if CURRENT.is_symlink():
        name = (CURRENT / "db-name").read_text().strip()
        if not re.fullmatch("miga[a-f0-9]{16}", name):
            raise PortalError("invalid_portal_database")
        backup = Path(tempfile.mkdtemp(dir=BASE, prefix="backup-"))
        # Drain the previous PHP workers before the rollback snapshot. apply() starts
        # the previous unit again on failure, including failures before point().
        if (args.service_dir / "portal-host").is_file():
            run("systemctl", "stop", UNIT)
        backup_portal_database(args, mirror, name, backup / "database.sql")
        for file in ("config.php", "security.key", "db-name"):
            shutil.copyfile(CURRENT / file, backup / file)
            shutil.copyfile(backup / file, directory / file)
        migrate_existing_portal(args, mirror, directory, backup / "database.sql")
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
        payload = dict(login=owner["login"], password=owner["password"], config={
            "host": "localhost", "port": 3306, "database": name, "user": name, "password": password})
    # Refuse unrecognised live schemas instead of migrating them in place.
    if runtime().selected():
        output = runtime().php(INSTALL, json.dumps(payload), directory)
    else:
        output = run("php", "-r", "chdir('" + str(directory) + "');" + INSTALL, data=json.dumps(payload))
    text = output.strip() if isinstance(output, str) else ""
    if text == "MIGA_OWNER_TAKEN":
        raise PortalError("owner_taken")
    if text == "MIGA_INSTALL_FAILED":
        raise PortalError("install_failed")
    if payload:
        sql("REVOKE CREATE,REFERENCES ON " + name + ".* FROM " + user)
    for path in [directory, *directory.rglob("*")]:
        mirror._ensure_mode(path, 0o750 if path.is_dir() else 0o640, RULES, strict=True)
    return bool(payload)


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
    le = miga_acme.root(directory, LE)
    hook = le / "renewal-hooks/deploy/miga-downloads"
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
        if os.path.lexists(le / "live/miga-downloads") or os.path.lexists(hook):
            raise PortalError("certificate_exists")
        return state, None

    source = le / "live" / name
    script = RENEW.replace("/etc/letsencrypt", str(le) if le != LE else "/etc/letsencrypt").replace("/live/miga-downloads", "/live/" + name).encode()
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
    elif any(os.path.lexists(path) for path in (le / "archive" / name, le / "renewal" / (name + ".conf"), hook)):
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
    le = miga_acme.root(directory, LE)
    pending = directory / ".miga-certbot"
    state, plan = tls_plan(directory, host)
    if state == "certbot":
        if not plan:
            name = "miga-downloads-" + secrets.token_hex(16)
            if any(os.path.lexists(path) for path in (le / "live" / name, le / "archive" / name,
                                                       le / "renewal" / (name + ".conf"))):
                raise PortalError("certificate_exists")
            mirror.write_atomic(pending, (host + "\n" + name).encode(), 0o600)
            _, plan = tls_plan(directory, host)
        identity = ("--ip-address", host, "--preferred-profile", "shortlived") if is_ipv4(host) else ("-d", host)
        try:
            if le != LE:
                miga_acme.Acme(args, run, PortalError).issue(host, plan[0].name)
            else:
                run("certbot", "certonly", "--standalone", "--non-interactive", "--agree-tos",
                "--register-unsafely-without-email", "--cert-name", plan[0].name, *identity, timeout=180)
        except PortalError as exc:
            if is_ipv4(host):
                raise PortalError("certificate_issue_failed") from exc
            raise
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
    rt = runtime()
    mirror._ensure_run_user(RULES)
    if getattr(args, "docker_runtime", False):
        rt.prepare()
        version, conf, service = None, rt.fpm_conf(FPM), rt.unit()
    else:
        run("php", "-r", PHP_CHECK)
        version = run("php", "-r", 'echo PHP_MAJOR_VERSION.".".PHP_MINOR_VERSION;')
        if not re.fullmatch(r"\d+\.\d+", version):
            raise PortalError("php_version")
        if not database_supported(run("mysql", "--protocol=socket", "-NBe", "SELECT VERSION()")):
            raise PortalError("database_version")
        conf, service = FPM, FPM_UNIT % version
    owner_created = provision(args, mirror, owner, directory, cleanup)
    mirror.write_atomic(directory / "php-fpm.conf", conf.encode())
    mirror.write_atomic(args.unit_dir / UNIT, service.encode())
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
    return owner_created


def apply(args, mirror, result, owner):
    full = args.mode == "full"
    host = result["checks"]["domain"]
    marker = args.service_dir / "portal-host"
    page = args.site_root / "miga/index.html"
    previous = CURRENT.resolve(strict=True) if CURRENT.is_symlink() else None
    owner_created = False
    request_path = args.service_dir / "owner-request-id"
    args.nginx = result["checks"]["tls"] == "nginx"
    args.docker_runtime = result["checks"].get("runtime") == "docker"
    before = nginx.legacy(host) if args.nginx else None
    if before and nginx.STATIC in before and (not getattr(args, "replace_legacy", False)
                                             or not getattr(args, "channel", None)):
        raise PortalError("legacy_confirmation_required")
    if args.nginx and not before:
        raise PortalError("nginx_conflict")
    after = before.replace(nginx.STATIC, nginx.PROXY).replace(nginx.EMPTY, nginx.PROXY) if before else None
    switched = False
    running = mirror._service_active()
    changed = [args.service_dir / n for n in ("miga-site.py", "miga_fastcgi.py", "miga_site_page.py",
                                              "style.css", "favicon.ico", "portal-host", "site-origin", "owner-request-id", "nginx-managed")]
    changed.append(args.unit_dir / mirror.SERVICE_NAME)
    channel = getattr(args, "channel", None)
    if channel and ((before and nginx.STATIC in before) or not mirror.load_state(args.state_dir).get("origin")):
        changed.extend([mirror.state_path(args.state_dir), mirror.published_manifest_path(args.site_root, channel),
                        args.unit_dir / "miga-github.timer", args.unit_dir / "miga-github.service"])
    else:
        channel = None
    configure = getattr(args, "no_publish", False)
    if configure:
        channel = None
        changed.extend([mirror.state_path(args.state_dir), args.unit_dir / "miga-github.timer",
                        args.unit_dir / "miga-github.service"])
    if full:
        changed.append(args.unit_dir / UNIT)
    changed.extend([page, mirror.state_path(args.state_dir)])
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
        if result["checks"].get("renewal") == miga_acme.TIMER:
            miga_acme.Acme(args, run, PortalError).reserve(mirror)
        elif is_ipv4(host):
            enable_ip_renewal()
        renewal = setup_tls(args, mirror, host)
    try:
        if not page.exists():
            mirror.write_atomic(page, mirror.page.render({"enabled": True}).encode())
        mirror.prepare_site_runtime(args)
        if full:
            BASE.mkdir(mode=0o755, exist_ok=True)
            BASE.chmod(0o755)
            directory = Path(tempfile.mkdtemp(dir=BASE, prefix="release-"))
            owner_created = start_portal(args, mirror, owner, directory, cleanup)
        run("systemctl", "daemon-reload")
        run("systemctl", "enable", mirror.SERVICE_NAME)
        run("systemctl", "restart", mirror.SERVICE_NAME)
        if full:
            mirror.write_atomic(marker, host.encode())
        if channel:
            publication = mirror.sync_locked(args, args.origin, mirror.GITHUB_ORIGIN, github=True)
            result["release"] = publication["release"]
        if args.nginx:
            for _ in range(50):
                if Path(nginx.SOCKET).is_socket():
                    break
                time.sleep(.1)
            else:
                raise PortalError("site_probe_failed")
            mirror.write_atomic(args.service_dir / "nginx-managed", host.encode())
            nginx.switch(before, after, run, mirror.write_atomic, PortalError)
            switched = before != after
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
        if args.nginx and full:
            # A static page alone does not prove that the login route reached PHP.
            import http.client
            conn = http.client.HTTPSConnection(host, timeout=10)
            try:
                conn.request("GET", "/?p=login")
                response = conn.getresponse()
                if response.status != 200 or b"password" not in response.read(1024 * 1024).lower():
                    raise PortalError("portal_probe_failed")
            finally:
                conn.close()
        if channel:
            check = mirror.op_check_https(args)["https"]
            if not check.get("manifest_ok"):
                raise PortalError("site_probe_failed")
        if not full and marker.exists():
            marker.unlink()
            run("systemctl", "disable", "--now", UNIT)
            if runtime().selected():
                runtime().stop()
        mirror.write_atomic(args.service_dir / "site-origin", args.origin.encode())
        mirror.journal(args.state_dir, "site_mode", args.mode)
        if renewal:
            pending, hook, script = renewal
            tls_plan(args.tls_dir, host)
            mirror.write_atomic(hook, script, 0o700)
            if result["checks"].get("renewal") == miga_acme.TIMER:
                miga_acme.Acme(args, run, PortalError).enable(mirror, host, pending.read_text().splitlines()[1])
            pending.unlink()
        if owner_created:
            if "owner_request_id" in owner:
                mirror.write_atomic(request_path, owner["owner_request_id"].encode(), 0o600)
            else:
                request_path.unlink(missing_ok=True)
        if configure:
            state = mirror.load_state(args.state_dir)
            if not state.get("origin"):
                state.update(origin=args.origin, enabled=True, channel=args.channel)
                mirror.save_state(args.state_dir, state)
            mirror.save_source_locked(args)
        state_result = backfill_portal_state(args, mirror, full)
        if state_result not in ("updated", "current", "state_missing"):
            raise PortalError("portal_state_failed")
        if full:
            mirror.refresh_portal_links(args, mirror)
        if directory:
            (directory / ".miga-database-backup").unlink(missing_ok=True)
    except BaseException:
        if full and directory:
            marker = directory / ".miga-database-backup"
            if marker.is_file():
                try:
                    info = json.loads(marker.read_text("utf8"))
                    restore_database(info["database"], info["dump"])
                except (OSError, ValueError, TypeError, KeyError, PortalError):
                    mirror.journal(args.state_dir, "portal_rollback", "database_restore_failed")
        if switched:
            nginx.switch(after, before, run, mirror.write_atomic, PortalError)
        if (configure or channel) and snapshots.get(args.unit_dir / "miga-github.timer") is None and (args.unit_dir / "miga-github.timer").exists():
            run("systemctl", "disable", "--now", "miga-github.timer", optional=True)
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
                private = path in (request_path, mirror.state_path(args.state_dir))
                mirror.write_atomic(path, data, 0o600 if private else 0o644)
        run("systemctl", "daemon-reload", optional=True)
        if result["mode"] == "full":
            if runtime().selected():
                runtime().start()
            run("systemctl", "enable", "--now", UNIT)
        if running:
            run("systemctl", "restart", mirror.SERVICE_NAME)
        else:
            run("systemctl", "disable", "--now", mirror.SERVICE_NAME, optional=True)
        for statement in reversed(cleanup):
            sql(statement)
        if directory:
            shutil.rmtree(directory)
        if args.docker_runtime and result["mode"] == "light" and runtime().selected():
            runtime().stop()
        raise
    if switched and nginx.STATIC in before:
        try:
            nginx.retire_old_downloads()
        except (OSError, ValueError):
            mirror.journal(args.state_dir, "cleanup", "legacy_cleanup_incomplete")
    # A completed site-mode apply (after the service restart and all checks) is a successful
    # recovery point: recheck runtime scripts and clear a stale runtime_error warning.
    mirror.refresh_runtime_safe(args)
    return dict(result, mode=args.mode, owner_required=not CURRENT.is_symlink(),
                owner_created=owner_created, packages=[])


def removal_plan(args, mirror):
    if not mirror._is_root() or (args.service_dir, args.site_root, args.unit_dir, args.state_dir, args.tls_dir) != (
            mirror.DEFAULT_SERVICE_DIR, mirror.DEFAULT_SITE_ROOT, mirror.DEFAULT_UNIT_DIR,
            mirror.DEFAULT_STATE_DIR, mirror.DEFAULT_TLS_DIR):
        raise PortalError("site_root_required")
    configured = args.service_dir / "site-origin"
    marker = args.service_dir / "portal-host"
    script = args.service_dir / "miga-site.py"
    for path in (args.site_root, args.service_dir, args.unit_dir, args.state_dir, BASE, configured,
                 marker, script, mirror.state_path(args.state_dir)):
        if path.resolve() != path.absolute():
            raise PortalError("foreign_site")
    origins = [mirror.load_state(args.state_dir).get("origin")]
    if configured.is_file():
        origins.append(configured.read_text().strip())
    if args.origin not in origins or any(origin not in (None, args.origin) for origin in origins) or \
            (marker.exists() and marker.read_text().strip() != urlsplit(args.origin).hostname):
        raise PortalError("site_origin_mismatch")
    if not script.is_file():
        raise PortalError("foreign_site")
    units = []

    def check_unit(name, matches):
        path = args.unit_dir / name
        if path.is_symlink() or not path.is_file() or not matches(path.read_text()):
            raise PortalError("foreign_service", name)
        for field, expected in (("FragmentPath", str(path)), ("DropInPaths", "")):
            if run("systemctl", "show", name, "-p", field, "--value") != expected:
                raise PortalError("foreign_service", name)
        units.append(name)

    timer = "miga-github.timer"
    if any(os.path.lexists(args.unit_dir / ("miga-github." + suffix)) for suffix in ("timer", "service")):
        for name in (timer, "miga-github.service"):
            check_unit(name, lambda text: text.startswith("# Managed by MIGA GitHub mirror\n"))
    expected = (f"ExecStart=/usr/bin/python3 {script} --root {args.site_root} "
                f"--certificate {args.tls_dir}/cert.pem --private-key {args.tls_dir}/key.pem --port 443")
    if (args.service_dir / "nginx-managed").is_file():
        expected = f"ExecStart=/usr/bin/python3 {script} --root {args.site_root} --nginx"
    check_unit(mirror.SERVICE_NAME, lambda text: expected in text.splitlines() and "User=miga-site" in text.splitlines())
    database = None
    if marker.exists() or os.path.lexists(CURRENT) or os.path.lexists(args.unit_dir / UNIT):
        if not CURRENT.is_symlink() or CURRENT.resolve().parent != BASE or not CURRENT.resolve().name.startswith("release-"):
            raise PortalError("foreign_service", UNIT)
        check_unit(UNIT, lambda text: text == runtime().unit() if runtime().selected() else re.sub(r"php-fpm\d+\.\d+ ", "php-fpmVERSION ", text) == FPM_UNIT % "VERSION")
        database = (CURRENT / "db-name").read_text().strip()
        if not re.fullmatch("miga[a-f0-9]{16}", database):
            raise PortalError("invalid_portal_database")
    return units, database


def remove_site(args, mirror):
    units, database = removal_plan(args, mirror)
    archive = Path(tempfile.mkdtemp(prefix="miga-site-removed-", dir=BASE.parent))
    # Keep the database and TLS lineage intact. Only detach the managed publication.
    paths = [(args.site_root, "www"), (mirror.state_path(args.state_dir), "state.json"),
             (args.state_dir / "journal.log", "journal.log")]
    if database:
        release_name = CURRENT.resolve().name
        paths.append((BASE, "rules"))
    paths.extend((args.service_dir / name, "runtime/" + name) for name in (
        "miga-site.py", "miga_fastcgi.py", "miga_site_page.py", "style.css", "favicon.ico",
        "portal-host", "site-origin", "owner-request-id", "nginx-managed"))
    paths.extend((args.unit_dir / name, "units/" + name) for name in units)
    mirror.write_atomic(archive / "origin", args.origin.encode(), 0o600)
    old_nginx = None
    if (args.service_dir / "nginx-managed").is_file():
        old_nginx = nginx.legacy(urlsplit(args.origin).hostname)
        if not old_nginx or nginx.PROXY not in old_nginx:
            raise PortalError("nginx_conflict")
        detached = old_nginx.replace(nginx.PROXY, nginx.EMPTY)
        nginx.switch(old_nginx, detached, run, mirror.write_atomic, PortalError)
    stopped, moved = [], []
    try:
        for name in units:
            enabled = run("systemctl", "is-enabled", name, optional=True) == "enabled"
            active = run("systemctl", "is-active", name, optional=True) == "active"
            stopped.append((name, enabled, active))
            if enabled:
                run("systemctl", "disable", "--now", name)
            else:
                run("systemctl", "stop", name)
        if database:
            with (archive / "database.sql").open("xb") as dump:
                if runtime().selected():
                    runtime().dump(database, dump)
                    runtime().stop()
                else:
                    run("mysqldump", "--protocol=socket", "--single-transaction", "--no-tablespaces", database,
                        output=dump, timeout=300)
                if not dump.tell():
                    raise PortalError("database_backup_failed")
        for path, relative in paths:
            if os.path.lexists(path):
                target = archive / relative
                target.parent.mkdir(exist_ok=True)
                shutil.move(str(path), str(target))
                moved.append((path, target))
        if database:
            # The live current link was absolute. Keep the archived copy self-contained.
            next_link = archive / "rules/.archived-current"
            next_link.symlink_to(release_name, target_is_directory=True)
            next_link.replace(archive / "rules/current")
        run("systemctl", "daemon-reload")
    except BaseException as exc:
        for path, target in reversed(moved):
            try:
                if not os.path.lexists(path):
                    shutil.move(str(target), str(path))
            except OSError:
                # Leave this item recoverable in the archive and restore the others.
                continue
        run("systemctl", "daemon-reload", optional=True)
        if database and (args.service_dir / "portal-host").exists() and runtime().selected():
            runtime().start()
        for name, enabled, active in reversed(stopped):
            if enabled:
                run("systemctl", "enable", name, optional=True)
            if active and name != "miga-github.service":
                run("systemctl", "start", name, optional=True)
        if old_nginx:
            nginx.switch(detached, old_nginx, run, mirror.write_atomic, PortalError)
        raise PortalError("site_remove_failed", str(archive)) from exc
    return {"ok": True, "archive": str(archive)}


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
    if result["checks"].get("legacy_site") and not getattr(args, "replace_legacy", False):
        raise PortalError("legacy_confirmation_required")
    if result["checks"].get("legacy_site") and not args.channel:
        raise PortalError("github_release_missing")
    if getattr(args, "no_publish", False) and args.channel not in mirror.CHANNELS:
        raise PortalError("invalid_channel")
    if getattr(args, "expected_revision", None) and (result["mode"] != args.mode or
            (args.mode == "full" and result["owner_required"])):
        raise PortalError("site_changed")
    owner = credentials(sys.stdin) if args.mode == "full" and result["owner_required"] else None
    return apply(args, mirror, result, owner)
