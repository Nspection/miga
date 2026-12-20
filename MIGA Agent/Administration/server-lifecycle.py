from contextlib import closing
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import shlex
import sqlite3
import stat
import subprocess
import sys


BINARY = "/usr/local/miga_server"
CLI = "/usr/local/bin/miga-server"
CONFIG = "/etc/miga/config.json"
STATE = "/var/lib/miga"
LOCK = "/run/miga-update.lock"
UPDATE_LOCK = "/run/miga-vpn-update.lock"
UNIT = "miga_server.service"
RX = "miga-rx-ring.service"
RX_SHA256 = "a6cf90cbe7c8c4ef8beea87ebadb7a838845d521b3f7c8cb715f1ddf316a3f17"
LEGACY_RX_SHA256 = "7ccaee6a198960218153f325f906bd4b51b88a9892c26184ba65b6953dceda13"
RX_HELPER = "/usr/local/libexec/miga-rx-ring"
SYSCTL = "/etc/sysctl.d/90-miga-v2.conf"
JOURNAL = "/etc/miga/.miga-control-ports.journal"
RECEIPT = "/etc/miga/.miga-control-ports.last"
SYSTEMD = "/etc/systemd/system"
CORE_UNIT = """[Unit]
Description=MIGA protocol v2 server
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
ExecStart=/usr/local/miga_server --config /etc/miga/config.json
Restart=on-failure
RestartSec=10
User=root
Group=root
UMask=0077
LimitNOFILE=40960

[Install]
WantedBy=multi-user.target"""
CORE_UNIT_MIXED = CORE_UNIT.replace("\nRestart=on-failure", "\nKillMode=mixed\nRestart=on-failure", 1)
RX_UNIT = """[Unit]
Description=MIGA VMXNET3 receive ring configuration
Wants=network-online.target
After=network-online.target
Before=miga_server.service

[Service]
Type=oneshot
ExecStart=/usr/local/libexec/miga-rx-ring
RemainAfterExit=yes

[Install]
WantedBy=multi-user.target"""

class Rejected(Exception):
    pass


def path(name):
    return Path(name)


def present(name):
    return os.path.lexists(path(name))


def regular(name, private=False):
    info = path(name).lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & (0o077 if private else 0o022):
        raise Rejected("private_state" if private else "foreign_files")
    return path(name)


def safe_directory(name):
    info = path(name).lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022:
        raise Rejected("foreign_files")


def command(*argv, checked=True):
    result = subprocess.run(argv, capture_output=True, text=True, timeout=60)
    if checked and result.returncode:
        raise Rejected("command_failed")
    return result


def unit_details(name):
    result = command("systemctl", "show",
                     "--property=LoadState,ActiveState,MainPID,FragmentPath,DropInPaths,NeedDaemonReload,UnitFileState",
                     name, checked=False)
    fields = dict(line.split("=", 1) for line in result.stdout.splitlines() if "=" in line)
    if (result.returncode and fields.get("LoadState") != "not-found") or not fields.get("ActiveState"):
        raise Rejected("service_query")
    return fields


def require_unit(name, *expected):
    details = unit_details(name)
    if (details.get("LoadState") != "loaded" or details.get("FragmentPath") != f"{SYSTEMD}/{name}"
            or details.get("DropInPaths") or details.get("NeedDaemonReload") != "no"
            or regular(f"{SYSTEMD}/{name}").read_text().strip() not in expected):
        raise Rejected("foreign_unit")
    if details["ActiveState"] not in ("active", "inactive", "failed"):
        raise Rejected("service_transition")
    return details


def installation(restore=False):
    details = unit_details(UNIT)
    artifacts = (BINARY, CLI, CONFIG, f"{SYSTEMD}/{UNIT}", f"{STATE}/identity", f"{STATE}/clients.sqlite3",
                 f"{SYSTEMD}/{RX}", RX_HELPER, SYSCTL, JOURNAL, RECEIPT)
    if details.get("LoadState") == "not-found" and details["ActiveState"] == "inactive":
        if any(map(present, artifacts)):
            raise Rejected("incomplete")
        # A failed first installation may leave only its private network
        # snapshot. The installer reuses it when the user retries.
        if forwarding_baseline() == "pending":
            raise Rejected("incomplete")
        return {"status": "clean"}, None
    if not all(map(present, (BINARY, CONFIG, f"{SYSTEMD}/{UNIT}", f"{STATE}/identity", f"{STATE}/clients.sqlite3"))):
        raise Rejected("incomplete")
    safe_directory("/etc/miga")
    safe_directory(STATE)
    config = json.loads(regular(CONFIG).read_text())
    if config.get("protocol") != 2 or config.get("state_directory", STATE) != STATE:
        raise Rejected("unsupported")
    host = config.get("host")
    ports = config.get("control_ports", [10000, 15000])
    maximum = config.get("max_sessions", 64)
    if (not isinstance(host, str) or not 1 <= len(host) <= 253 or any(c.isspace() or ord(c) < 32 for c in host)
            or not isinstance(ports, list) or len(ports) != 2 or any(type(p) is not int for p in ports)
            or not 1024 <= ports[0] <= ports[1] <= 65535 or type(maximum) is not int or not 1 <= maximum <= 512):
        raise Rejected("invalid_config")
    details = require_unit(UNIT, CORE_UNIT, CORE_UNIT_MIXED)
    regular(BINARY)
    if details["ActiveState"] == "active":
        pid = details.get("MainPID", "0")
        if not pid.isdecimal() or int(pid) <= 0 or os.readlink(path(f"/proc/{pid}/exe")) != BINARY:
            raise Rejected("foreign_process")
    identity = regular(f"{STATE}/identity", private=True)
    database = regular(f"{STATE}/clients.sqlite3", private=True)
    if identity.stat().st_size != 96:
        raise Rejected("private_state")
    with os.fdopen(os.open(identity, os.O_RDONLY | os.O_NOFOLLOW), "rb") as stream:
        info = os.fstat(stream.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o077 or info.st_size != 96:
            raise Rejected("private_state")
        stream.seek(32)
        public_key = stream.read(32)
    if len(public_key) != 32:
        raise Rejected("private_state")
    version = command(BINARY, "--version").stdout.strip()
    if not version or len(version) > 64 or any(c not in "0123456789." for c in version):
        raise Rejected("unsupported")
    reply = {"status": "installed", "host": host, "version": version, "active": details["ActiveState"] == "active",
             "outgoing": config.get("interface") if isinstance(config.get("interface"), str) else None,
             "server_fingerprint": hashlib.sha256(public_key).hexdigest(),
             "ports": ports, "max_sessions": maximum, "pending_ports": present(JOURNAL),
             "dns": config.get("dns_server", ""), "log": config.get("log_level", "none")}
    if restore:
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=3)) as db:
            reply["invitations"] = db.execute("SELECT count(*) FROM clients WHERE revoked=0").fetchone()[0]
    return reply, config


def normalized(rule):
    for protocol in ("udp", "tcp"):
        if "-p" in rule and rule[rule.index("-p") + 1] == protocol:
            for index in range(len(rule) - 1):
                if rule[index:index + 2] == ["-m", protocol]:
                    return rule[:index] + rule[index + 2:]
    return rule


def matches(rule, expected):
    if len(rule) != len(expected) or len(rule) % 2:
        return False

    def pairs(value):
        return sorted((key, ",".join(sorted(argument.split(","))) if key == "--ctstate" else argument)
                      for key, argument in zip(value[::2], value[1::2]))

    return pairs(rule) == pairs(expected)


def firewall_plan(config):
    diagnostic = str(config.get("diagnostics", {}).get("port", 47900))
    external = config["interface"]
    subnet = str(ipaddress.IPv4Network(config["virtual_subnet"]))
    hooks = {
        "filter": {"MIGA_V2_UDP": [["INPUT", "-p", "udp"], ["INPUT", "-p", "tcp", "--dport", diagnostic]],
                   "MIGA_V2_FORWARD": [["FORWARD"]]},
        "nat": {"MIGA_V2_NAT": [["POSTROUTING"]], "MIGA_V2_DNS": [["PREROUTING"]]},
    }
    tcp = ["-p", "tcp", "--dport", diagnostic, "-j", "ACCEPT"]
    forward = [["-i", "tun_miga", "-s", subnet, "-o", external, "-j", "ACCEPT"],
               ["-i", external, "-d", subnet, "-o", "tun_miga", "-m", "conntrack", "--ctstate",
                "RELATED,ESTABLISHED", "-j", "ACCEPT"]]
    dns = ["-i", "tun_miga", "-s", subnet]
    dns_port = ["-p", "udp", "--dport", "53", "-j", "DNAT", "--to-destination"]
    dns_default = [dns + ["-d", network] + dns_port + ["8.8.8.8"]
                   for network in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")]
    content = {"MIGA_V2_NAT": [["-s", subnet, "-o", external, "-j", "MASQUERADE"]],
               "MIGA_V2_FORWARD": forward,
               "MIGA_V2_DNS": dns_default + [dns + dns_port + [config.get("dns_server", "")]]}
    port_start, port_end = config.get("control_ports", [10000, 15000])
    planned = []
    for table, targets in hooks.items():
        before, rules, chains = [], [], []
        for line in command("iptables", "-w", "5", "-t", table, "-S").stdout.splitlines():
            rule = shlex.split(line)
            if len(rule) == 2 and rule[0] == "-N" and rule[1] in targets:
                chains.append(rule[1])
            if len(rule) < 2 or rule[0] != "-A":
                continue
            canonical = normalized(rule[1:])
            target = canonical[-1]
            if target in targets or any(word in targets for word in canonical[2:]):
                if target not in targets or canonical[-2] != "-j" or canonical[:-2] not in targets[target]:
                    raise Rejected("foreign_firewall")
                if rule[1] not in targets:
                    before.append(rule[1:])
                    continue
            if rule[1] not in targets:
                continue
            entry = canonical[1:]
            if rule[1] == "MIGA_V2_UDP":
                udp = (len(entry) == 6 and entry[:3] == ["-p", "udp", "--dport"] and entry[4] == "-j"
                       and entry[5] in ("ACCEPT", "DROP") and entry[3].isascii() and entry[3].isdecimal()
                       and 1024 <= int(entry[3]) <= 65535)
                control = entry == ["-p", "udp", "--dport", f"{port_start}:{port_end}", "-j", "DROP"]
                if entry != tcp and not udp and not control:
                    raise Rejected("foreign_firewall")
            elif not any(matches(entry, expected) for expected in content[rule[1]]):
                raise Rejected("foreign_firewall")
            rules.append(rule[1:])
        if any(rule[0] not in chains for rule in rules):
            raise Rejected("foreign_firewall")
        planned.append((table, before, rules, chains))
    return planned


ACCESS = "miga-access.service"
ACCESS_ROOT = "/usr/local/libexec/miga-access"
ACCESS_MARKER = ".miga-access-v1"
ACCESS_FILES = {ACCESS_MARKER, "miga_access.py", "miga_transit.py", "miga_awg.py",
                "miga-awg-net.sh", "miga-awg20", "miga-awg31"}
ACCESS_SHA256 = "7f28badcd9ad3766edd4a1854c6d1177ce4a1ca52f744ae70f9c9aed3c7a4f00"
AWG_STATE = "/var/lib/miga-awg"
ACCESS_RUNTIME = {"access.sock", "access-status.json", "access-status.json.new"}


def private_entries(directory, allowed):
    safe_directory(str(directory))
    if directory.lstat().st_mode & 0o077:
        raise Rejected("foreign_files")
    entries = checked_entries(directory, allowed)
    if any(path(name).lstat().st_nlink != 1 for name in entries):
        raise Rejected("foreign_files")
    return entries


def transit_entries(directory, nested):
    safe_directory(str(directory))
    entries = []
    for route in sorted(directory.iterdir()):
        if not re.fullmatch("[a-f0-9]{32}", route.name):
            raise Rejected("foreign_files")
        entries.extend(private_entries(route, {"cert.pem", "key.pem", "peer.pem"}))
        nested.append(str(route))
    nested.append(str(directory))
    return entries


def awg_entries(directory):
    allowed = {"engines.sqlite3" + suffix for suffix in ("", "-journal", "-wal", "-shm")}
    entries = private_entries(directory, allowed)
    db = regular(str(directory / "engines.sqlite3"), private=True)
    try:
        with closing(sqlite3.connect(db.as_uri() + "?mode=ro&immutable=1", uri=True)) as conn:
            objects = set(conn.execute("SELECT type,name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'"))
            columns = [row[1] for row in conn.execute("PRAGMA table_info(engines)")]
            expected = ["version", "route", "slot", "secret", "protection"]
            allowed = {("table", "engines")}
            if columns == expected + ["port"]:
                expected.append("port")
                allowed.add(("index", "engine_ports"))
            if objects != allowed or columns != expected:
                raise Rejected("foreign_files")
    except sqlite3.Error:
        raise Rejected("foreign_files") from None
    return entries


def access_unit(full):
    location = f"{SYSTEMD}/{ACCESS}"
    if not any(present(name) for name in (ACCESS_ROOT, location, AWG_STATE, f"{STATE}/transit",
                                          f"{STATE}/activation", f"{STATE}/access.sock")):
        return None
    if not full:
        raise Rejected("full_removal_required")
    if any(present(ACCESS_ROOT + suffix) for suffix in (".previous", ".fresh")):
        raise Rejected("service_transition")
    safe_directory(ACCESS_ROOT)
    marker = regular(f"{ACCESS_ROOT}/{ACCESS_MARKER}", private=True)
    if (hashlib.sha256(marker.read_text().strip().encode()).hexdigest() != ACCESS_SHA256
            or marker.read_bytes() != regular(location).read_bytes() or marker.stat().st_nlink != 1
            or path(location).lstat().st_nlink != 1):
        raise Rejected("foreign_unit")
    require_unit(ACCESS, marker.read_text().strip())
    return location


def full_removal_directories():
    names = ["/etc/miga", STATE, ACCESS_ROOT, AWG_STATE, *TOOL_ROOTS]
    if present("/var/backups"):
        safe_directory("/var/backups")
        names.extend(str(item) for item in path("/var/backups").iterdir()
                     if re.fullmatch(r"miga-update-[a-z0-9_]{8}", item.name))
    return sorted(name for name in names if present(name))


# Only entries produced by Backup.save in update-v2.py belong to a snapshot.
BACKUP_LAYOUT = (BINARY, CONFIG, f"{SYSTEMD}/{UNIT}", SYSCTL, CLI, RX_HELPER,
                 f"{SYSTEMD}/{RX}", "/etc/iptables/rules.v4", "/etc/sysconfig/iptables", STATE)
STATE_NAMES = {"rx-before.json", "ipv4-before", "identity", "clients.sqlite3", "clients.sqlite3-journal", "clients.sqlite3-wal",
               "clients.sqlite3-shm", "control-ports-online.json", "vpn-paused.json", "admin.sock"}


def checked_entries(directory, allowed, nested=None):
    safe_directory(str(directory))
    entries = []
    for entry in sorted(directory.iterdir()):
        if nested is not None and re.fullmatch(r"install-rollback[.][a-zA-Z0-9]{6}", entry.name):
            safe_directory(str(entry))
            # A fresh install leaves an empty rollback directory. Never guess at
            # ownership of files from an interrupted install.
            if any(entry.iterdir()):
                raise Rejected("foreign_files")
            nested.append(str(entry))
            continue
        if nested is not None and entry.name == "vpn-updates":
            safe_directory(str(entry))
            for record in entry.iterdir():
                if not re.fullmatch(r"(?:[0-9a-f]{32}[.]json|sequence-(?:stable|qa))", record.name):
                    raise Rejected("foreign_files")
                regular(str(record))
                entries.append(str(record))
            nested.append(str(entry))
            continue
        if nested is not None and entry.name in ("transit", "activation"):
            entries.extend(transit_entries(entry, nested))
            continue
        if entry.name not in allowed and not (nested is not None and entry.name in ACCESS_RUNTIME):
            raise Rejected("foreign_files")
        info = entry.lstat()
        if entry.name in ("admin.sock", "access.sock"):
            if not stat.S_ISSOCK(info.st_mode) or info.st_uid != 0:
                raise Rejected("foreign_files")
        else:
            regular(str(entry))
        entries.append(str(entry))
    return sorted(entries)


def backup_entries(directory):
    safe_directory(str(directory))
    manifest = regular(str(directory / "manifest.json"))
    rows = json.loads(manifest.read_text())
    if not isinstance(rows, list) or len(rows) != len(BACKUP_LAYOUT):
        raise Rejected("foreign_files")
    names = {"manifest.json", "network.json", "service.json"}
    for i, (row, original) in enumerate(zip(rows, BACKUP_LAYOUT)):
        if (not isinstance(row, list) or len(row) != 3 or type(row[2]) is not bool
                or row[:2] != [original, str(directory / str(i))]):
            raise Rejected("foreign_files")
        if row[2]:
            names.add(str(i))
    if {entry.name for entry in directory.iterdir()} != names:
        raise Rejected("foreign_files")
    state = directory / str(len(BACKUP_LAYOUT) - 1)
    nested = []
    entries = checked_entries(state, STATE_NAMES, nested)
    if regular(str(state / "identity")).read_bytes() != regular(f"{STATE}/identity").read_bytes():
        raise Rejected("foreign_files")
    for name in sorted(names - {state.name}):
        entry = directory / name
        if name == str(BACKUP_LAYOUT.index("/usr/local/bin/miga-server")) and entry.is_symlink():
            if os.readlink(entry) != BINARY:
                raise Rejected("foreign_files")
        else:
            regular(str(entry))
        entries.append(str(entry))
    return entries, nested + [str(state)]


TOOL_ROOTS = ("/usr/local/lib/miga-mirror", "/usr/local/lib/miga-admin")
MIRROR_FILES = set(("miga-mirror.py miga-site.py miga_site_page.py miga-site.service miga_manifest_verify.py "
                    "miga_portal.py miga_runtime.py miga_acme.py miga_nginx.py miga_fastcgi.py miga_rules.zip").split())


def tool_entries(root):
    versions = root / "versions"
    safe_directory(str(versions))
    current = root / "current"
    if (not current.is_symlink() or current.lstat().st_uid != 0 or
            {p.name for p in root.iterdir()} != {"current", "versions"} or
            current.resolve(strict=True).parent != versions):
        raise Rejected("foreign_files")
    files = [str(current)]
    directories = []
    for version in sorted(versions.iterdir()):
        safe_directory(str(version))
        if not re.fullmatch("[a-f0-9]{64}", version.name):
            raise Rejected("foreign_files")
        allowed = MIRROR_FILES.copy()
        if root.name == "miga-admin":
            manifest = regular(str(version / "SHA256SUMS")).read_bytes()
            if hashlib.sha256(manifest).hexdigest() != version.name:
                raise Rejected("foreign_files")
            allowed = {"SHA256SUMS"}
            for line in manifest.decode("utf8").splitlines():
                match = re.fullmatch(r"([a-f0-9]{64})  ([A-Za-z0-9_][A-Za-z0-9_.-]*)", line)
                if not match:
                    raise Rejected("foreign_files")
                name = match.group(2)
                if hashlib.sha256(regular(str(version / name)).read_bytes()).hexdigest() != match.group(1):
                    raise Rejected("foreign_files")
                allowed.add(name)
        if "miga-mirror.py" not in allowed or not (version / "miga-mirror.py").is_file():
            raise Rejected("foreign_files")
        cache = version / "__pycache__"
        if present(str(cache)):
            safe_directory(str(cache))
            for item in cache.iterdir():
                match = re.fullmatch(r"([A-Za-z0-9_-]+)[.]cpython-[0-9]+[.]pyc", item.name)
                if not match or match.group(1) + ".py" not in allowed:
                    raise Rejected("foreign_files")
                regular(str(item))
                files.append(str(item))
            directories.append(str(cache))
        for entry in sorted(version.iterdir()):
            if entry == cache:
                continue
            if entry.name not in allowed:
                raise Rejected("foreign_files")
            regular(str(entry))
            files.append(str(entry))
        directories.append(str(version))
    directories.append(str(versions))
    return files, directories


def checked_directories(directories):
    mounts = [line.split()[4] for line in path("/proc/self/mountinfo").read_text().splitlines()]
    entries, nested = [], []
    for name in directories:
        safe_directory(name)
        if (str(path(name).resolve(strict=True)) != name
                or any(mount == name or mount.startswith(name + "/") for mount in mounts)):
            raise Rejected("foreign_files")
        if name in TOOL_ROOTS:
            files, children = tool_entries(path(name))
            entries.extend(files)
            nested.extend(children)
        elif name == ACCESS_ROOT:
            entries.extend(private_entries(path(name), ACCESS_FILES))
        elif name == AWG_STATE:
            entries.extend(awg_entries(path(name)))
        elif name == STATE:
            entries.extend(checked_entries(path(name), STATE_NAMES, nested))
        elif name == str(path(CONFIG).parent):
            entries.extend(checked_entries(path(name), {path(CONFIG).name, path(RECEIPT).name}))
        else:
            files, child = backup_entries(path(name))
            entries.extend(files)
            nested.extend(child)
    return entries, nested + directories


SITE_MODULE = "/usr/local/lib/miga-mirror/current/miga-mirror.py"


def site_summary():
    state = {}
    location = "/var/lib/miga-mirror/state.json"
    if present(location):
        safe_directory("/var/lib/miga-mirror")
        state = json.loads(regular(location).read_text(encoding="utf8"))
        if not isinstance(state, dict) or state.get("schema") != 1:
            raise Rejected("invalid_site_state")
    revision = ""
    module = SITE_MODULE
    if present(module):
        match = re.search(r'^MODULE_REVISION = "([0-9.]+)"', regular(module).read_text(encoding="utf8"), re.M)
        if match:
            revision = match.group(1)
    origin = state.get("origin") or ""
    configured = "/usr/local/lib/miga-site/site-origin"
    if not origin and present(configured):
        origin = regular(configured).read_text("ascii").strip()
    if not isinstance(origin, str) or len(origin) > 260 or (origin and not re.fullmatch(r"https://[A-Za-z0-9.:\[\]-]+/?", origin)):
        raise Rejected("invalid_site_state")
    return dict(enabled=state.get("enabled") is True and not present("/var/lib/miga-site/www/.manifests-disabled"),
                origin=origin, revision=revision, mode=state.get("mode") or "",
                channel=state.get("source_channel") or state.get("channel") or "")


def archive_site(origin):
    if not origin:
        return
    # Use the site's own ownership checks and rollback, including shared nginx and TLS.
    try:
        safe_directory("/usr/local/lib/miga-mirror")
        module = regular(SITE_MODULE)
        checked = module.resolve(strict=True)
        if checked.parent.parent != Path("/usr/local/lib/miga-mirror/versions"):
            raise Rejected("foreign_files")
        safe_directory(str(checked.parent.parent))
        safe_directory(str(checked.parent))
        result = command("/usr/bin/python3", "-B", str(checked), "site-remove", "--origin", origin, "--json")
        receipt = json.loads(result.stdout)
        if not isinstance(receipt, dict) or not receipt.get("ok") or not receipt.get("archive"):
            raise Rejected("invalid_receipt")
    except (OSError, ValueError, Rejected, subprocess.SubprocessError) as error:
        raise Rejected("site_archive_failed") from error


def forwarding_baseline():
    name = f"{STATE}/ipv4-before"
    if not present(name):
        return None
    safe_directory(STATE)
    record = regular(name, private=True)
    data = record.read_bytes() if record.stat().st_size == 4 else None
    if data == b"R 0\n":
        return "pending"
    if data not in (b"0 0\n", b"0 1\n"):
        raise Rejected("foreign_files")
    return data.decode("ascii").split()[1]


def other_forwarding_config():
    # Do not switch off routing explicitly requested outside MIGA.
    # Higher-priority directories mask files with the same basename,
    # including symlinks to /dev/null. Apply surviving settings in name order.
    configs = {}
    for directory in ("/etc", "/run", "/usr/local/lib", "/usr/lib", "/lib"):
        for config in path(directory + "/sysctl.d").glob("*.conf"):
            configs.setdefault(config.name, config)
    enabled = False
    for config in [configs[key] for key in sorted(configs)] + [path("/etc/sysctl.conf")]:
        if config == path(SYSCTL) or not config.is_file():
            continue
        with config.open(errors="replace") as source:
            for line in source:
                match = re.match(r"^\s*-?net\.ipv4\.(?:ip_forward|conf\.all\.forwarding)\s*=\s*([01])\b",
                                 line.replace("/", "."))
                if match:
                    enabled = match[1] == "1"
    return enabled


def restore_forwarding(redirects):
    if redirects is None:
        return
    if not present(SYSCTL):
        raise Rejected("forwarding")
    # Switching Linux from router to host resets accept_redirects to 1.
    # Keep a later administrator change and never disable pre-existing forwarding.
    def read(key):
        value = command("sysctl", "-n", key).stdout.strip()
        if value not in ("0", "1"):
            raise Rejected("forwarding")
        return value

    forward = "net.ipv4.ip_forward"
    accept = "net.ipv4.conf.all.accept_redirects"
    enabled = read(forward) == "1"
    if enabled and other_forwarding_config():
        return
    if redirects == "pending":
        desired = "0"
    elif not enabled:
        return
    else:
        desired = "1" if read(accept) == "1" else redirects
    if enabled:
        if desired == "0" and redirects != "pending":
            # Persist a single byte before switching modes. A failed second
            # write must be resumed even if forwarding is already off.
            name = f"{STATE}/ipv4-before"
            with regular(name, private=True).open("r+b") as marker:
                marker.write(b"R")
                marker.flush()
                os.fsync(marker.fileno())
        command("sysctl", "-w", forward + "=0")
    if read(accept) != desired:
        command("sysctl", "-w", accept + "=" + desired)
    if read(forward) != "0" or read(accept) != desired:
        raise Rejected("forwarding")


def removal_plan(reply, config, full=False, site=None):
    if reply["status"] != "installed":
        raise Rejected("incomplete")
    if present(JOURNAL):
        raise Rejected("pending_ports")
    hashed_files = [BINARY, CONFIG, f"{SYSTEMD}/{UNIT}", f"{STATE}/identity"]
    files = [*hashed_files, f"{STATE}/clients.sqlite3"]
    if full:
        for module in ("lifecycle", "site-transfer", "vpn-update"):
            helper = f"/usr/local/libexec/miga-{module}.py"
            if present(helper):
                regular(helper)
                hashed_files.append(helper)
                files.append(helper)
    if present(CLI):
        if not path(CLI).is_symlink() or os.readlink(path(CLI)) != BINARY:
            raise Rejected("foreign_files")
        files.append(CLI)
    if present(SYSCTL):
        if regular(SYSCTL).read_text().strip() != "net.ipv4.ip_forward=1":
            raise Rejected("foreign_files")
        files.append(SYSCTL)
    if forwarding_baseline() is not None:
        if not present(SYSCTL):
            raise Rejected("foreign_files")
        hashed_files.append(f"{STATE}/ipv4-before")
        files.append(f"{STATE}/ipv4-before")
    units = [UNIT]
    access = access_unit(full)
    if access:
        units.insert(0, ACCESS)
        files.append(access)
        hashed_files.extend([access, *private_entries(path(ACCESS_ROOT), ACCESS_FILES)])
    if present(RX_HELPER) or present(f"{SYSTEMD}/{RX}"):
        require_unit(RX, RX_UNIT)
        helper = regular(RX_HELPER)
        digest = hashlib.sha256(helper.read_bytes()).hexdigest()
        if helper.stat().st_nlink != 1 or digest not in (RX_SHA256, LEGACY_RX_SHA256):
            raise Rejected("foreign_files")
        hashed_files.append(RX_HELPER)
        units.append(RX)
        files.extend([f"{SYSTEMD}/{RX}", RX_HELPER])
    snapshot = f"{STATE}/rx-before.json"
    if present(snapshot):
        if RX not in units or digest != RX_SHA256:
            raise Rejected("foreign_files")
        regular(snapshot, private=True)
        command("bash", RX_HELPER, "--check")
        hashed_files.append(snapshot)
        files.append(snapshot)
    for name in (RECEIPT, f"{STATE}/clients.sqlite3-journal", f"{STATE}/clients.sqlite3-wal", f"{STATE}/clients.sqlite3-shm"):
        if present(name):
            regular(name)
            files.append(name)
    socket = f"{STATE}/admin.sock"
    if present(socket):
        info = path(socket).lstat()
        if not stat.S_ISSOCK(info.st_mode) or info.st_uid != 0:
            raise Rejected("foreign_files")
        files.append(socket)
    for name in ("/etc/iptables/rules.v4", "/etc/sysconfig/iptables"):
        if present(name) and "MIGA_V2_" in path(name).read_text():
            raise Rejected("persistent_firewall")
    plan = firewall_plan(config)
    directories = []
    if full:
        entries, directories = checked_directories(full_removal_directories())
        files.extend(name for name in entries if name not in files)
    digest = hashlib.sha256()
    if full:
        digest.update(json.dumps(site if site is not None else site_summary(), sort_keys=True).encode())
    for name in hashed_files:
        with path(name).open("rb") as file:
            for chunk in iter(lambda: file.read(65536), b""):
                digest.update(chunk)
        digest.update(b"\0")
    stable_files = [name for name in files if not name.startswith(f"{STATE}/clients.sqlite3-") and name != socket
                    and name not in {f"{STATE}/{leaf}" for leaf in ACCESS_RUNTIME}
                    and not name.startswith(f"{AWG_STATE}/engines.sqlite3-")]
    chains = [f"{table}: {chain}" for table, _, _, names in plan for chain in names]
    hooks = sorted({f"{table}: {' '.join(normalized(rule))}" for table, before, _, _ in plan for rule in before})
    digest.update(json.dumps([stable_files, units, sorted(chains), hooks]).encode())
    digest.update(json.dumps([full, [(name, path(name).lstat().st_dev, path(name).lstat().st_ino)
                                                 for name in directories]]).encode())
    return files, units, chains, hooks, directories, digest.hexdigest()


def remove(reply, config, expected, full=False):
    # The update worker outlives the VPN service. Never remove its files during a job.
    if full:
        import fcntl
        with os.fdopen(os.open(UPDATE_LOCK, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600), "rb") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                raise Rejected("busy")
            return remove_locked(reply, config, expected, True)
    return remove_locked(reply, config, expected, False)


def remove_locked(reply, config, expected, full):
    site = site_summary() if full else None
    files, units, _, _, directories, token = removal_plan(reply, config, full, site)
    if token != expected:
        raise Rejected("changed")
    if site:
        archive_site(site["origin"])
    stage = "stop"
    try:
        for unit in units:
            command("systemctl", "stop", unit)
        for unit in units:
            if unit_details(unit)["ActiveState"] not in ("inactive", "failed"):
                raise Rejected("service_transition")
        if ACCESS in units and present("/run/miga-awg"):
            raise Rejected("service_transition")
        if f"{STATE}/rx-before.json" in files:
            stage = "rx_ring"
            command("bash", RX_HELPER, "--restore")
        stage = "firewall"
        for table, before, rules, chains in firewall_plan(config):
            for rule in before + rules:
                command("iptables", "-w", "5", "-t", table, "-D", *rule)
            for chain in chains:
                command("iptables", "-w", "5", "-t", table, "-X", chain)
        stage = "forwarding"
        restore_forwarding(forwarding_baseline())
        stage = "disable"
        for unit in units:
            command("systemctl", "disable", unit)
        stage = "files"
        if full:
            entries, current = checked_directories(full_removal_directories())
            if current != directories or not set(entries).issubset(files):
                raise Rejected("changed")
        for name in files:
            path(name).unlink(missing_ok=True)
        for name in directories:
            path(name).rmdir()
        stage = "verify"
        command("systemctl", "daemon-reload")
        if (any(map(present, files + directories)) or any(unit_details(unit).get("LoadState") != "not-found" for unit in units)
                or (full and full_removal_directories())
                or any(before or rules or chains for _, before, rules, chains in firewall_plan(config))):
            raise Rejected("verification")
        return {"status": "removed"}
    except (OSError, Rejected, ValueError, IndexError, subprocess.SubprocessError):
        return {"status": "partial", "reason": stage}


def run(operation, expected=None):
    if os.geteuid() != 0:
        raise Rejected("root_required")
    if operation == "site-status":
        return site_summary()
    reply, config = installation(operation in ("recover", "summary-full"))
    if operation == "summary-full":
        site = site_summary()
        *_, directories, token = removal_plan(reply, config, True, site)
        return dict(status="preview", host=reply["host"], token=token, site=site["origin"],
                    backups=sum(path(name).parent == Path("/var/backups") for name in directories),
                    invitations=reply["invitations"])
    if operation in ("inspect", "recover"):
        return reply
    if operation in ("preview", "preview-full"):
        site = site_summary() if operation == "preview-full" else None
        files, units, chains, hooks, directories, token = removal_plan(reply, config, operation == "preview-full", site)
        return dict(reply, status="preview", files=files, units=units, chains=chains, hooks=hooks,
                    directories=directories, token=token, site=site["origin"] if site else "")
    if operation in ("remove", "remove-full"):
        return remove(reply, config, expected, operation == "remove-full")
    raise Rejected("invalid_request")


# A transient systemd job outlives the VPN process only long enough to report
# this removal. UDP can read one authenticated outcome, never invoke an action.
RECEIPT_SOCKET = "/run/miga-removal.sock"
RECEIPT_HELPER = "/usr/local/libexec/miga-lifecycle.py"


def receipt_fields(token, actor, ticket):
    if not (re.fullmatch("[0-9a-f]{64}", token) and re.fullmatch("[0-9a-f]{32}", actor)
            and re.fullmatch("[0-9a-f]{32}", ticket)):
        raise Rejected("invalid_request")


def receipt_request(mode, token, actor, ticket=None):
    import secrets
    import socket
    import time
    prepare = mode == "prepare-receipt"
    if prepare:
        ticket = secrets.token_hex(16)
    receipt_fields(token, actor, ticket)
    if prepare:
        # The fixed unit name prevents concurrent preparations and unbounded jobs.
        regular(RECEIPT_HELPER, private=True)
        command("systemd-run", "--quiet", "--collect", "--unit=miga-removal",
                "--property=RuntimeMaxSec=420", "--property=UMask=0077",
                "/usr/bin/python3", "-I", "-B", RECEIPT_HELPER, "receipt-worker", token, actor, ticket)
    end = time.monotonic() + (2 if prepare else 0)
    with socket.socket(socket.AF_UNIX, socket.SOCK_SEQPACKET) as control:
        control.settimeout(1)
        while True:
            try:
                control.connect(RECEIPT_SOCKET)
                break
            except (FileNotFoundError, ConnectionRefusedError):
                if time.monotonic() >= end:
                    raise Rejected("receipt_unavailable")
                time.sleep(.025)
        if peer_uid(control) != 0:
            raise Rejected("invalid_peer")
        control.sendall(f"{mode}:{token}:{actor}:{ticket}".encode("ascii"))
        return json.loads(control.recv(512))


def peer_uid(connection):
    import socket
    import struct
    return struct.unpack("3i", connection.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))[1]


def receipt_remove(token, actor):
    import fcntl
    with os.fdopen(os.open(LOCK, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600), "rb") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        db_path = regular(f"{STATE}/clients.sqlite3", private=True)
        with closing(sqlite3.connect(db_path.as_uri() + "?mode=ro", uri=True, timeout=3)) as db:
            if not db.execute("SELECT 1 FROM clients WHERE id=? AND role='admin' AND revoked=0 "
                              "AND (expires_at=0 OR expires_at>CAST(strftime('%s','now') AS INTEGER))",
                              (bytes.fromhex(actor),)).fetchone():
                raise Rejected("permission_denied")
        return run("remove-full", token)["status"]


def receipt_worker(token, actor, ticket, bind_address="0.0.0.0", lifetime=90):
    import hmac
    import secrets
    import select
    import socket
    import time
    import threading

    receipt_fields(token, actor, ticket)
    key = secrets.token_bytes(32)
    suffix = f":{token}:{actor}:{ticket}".encode("ascii")
    outcome = []
    probed = False
    committed = False
    # Only the singleton unit may own this path. Fail closed on unrelated files.
    if present(RECEIPT_SOCKET):
        info = path(RECEIPT_SOCKET).lstat()
        if info.st_uid != 0 or not stat.S_ISSOCK(info.st_mode):
            raise Rejected("invalid_receipt_socket")
        path(RECEIPT_SOCKET).unlink()

    def finish():
        try:
            result = receipt_remove(token, actor)
        except Rejected as error:
            result = "changed" if str(error) == "changed" else "failed"
        except Exception:
            result = "failed"
        outcome.append((result, time.monotonic()))

    with socket.socket(socket.AF_UNIX, socket.SOCK_SEQPACKET) as control, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        control.bind(RECEIPT_SOCKET)
        try:
            os.chmod(RECEIPT_SOCKET, 0o600)
            control.listen(2)
            udp.bind((bind_address, 0))
            udp.setblocking(False)
            deadline = time.monotonic() + 30
            last_reply = 0.0
            while time.monotonic() < deadline:
                if outcome:
                    deadline = min(deadline, outcome[0][1] + lifetime)
                readable, _, _ = select.select([udp] if committed else [control, udp], [], [], .2)
                if control in readable:
                    conn, _ = control.accept()
                    with conn:
                        conn.settimeout(.5)
                        if peer_uid(conn) != 0:
                            continue
                        try:
                            request = conn.recv(512)
                            if request == b"prepare-receipt" + suffix:
                                response = dict(id=ticket, key=key.hex(), port=udp.getsockname()[1])
                            elif request == b"commit-receipt" + suffix and probed:
                                committed = True
                                deadline = time.monotonic() + 380
                                threading.Thread(target=finish).start()
                                response = dict(accepted=True)
                            else:
                                response = dict(error="invalid_receipt")
                            conn.sendall(json.dumps(response).encode("ascii"))
                        except OSError:
                            continue
                if udp in readable:
                    try:
                        query, address = udp.recvfrom(33)
                        now = time.monotonic()
                        if not hmac.compare_digest(query, ticket.encode("ascii")) or now - last_reply < .1:
                            continue
                        state = outcome[0][0] if outcome else "running" if committed else "ready"
                        mac = hmac.new(key, f"{ticket}:{state}".encode("ascii"), hashlib.sha256).hexdigest()
                        udp.sendto(f"{state}:{mac}".encode("ascii"), address)
                        last_reply = now
                        probed = True
                    except OSError:
                        continue
        finally:
            path(RECEIPT_SOCKET).unlink(missing_ok=True)


def main():
    try:
        import fcntl
        mode = sys.argv[1]
        if mode in ("prepare-receipt", "commit-receipt", "receipt-worker"):
            try:
                if os.geteuid() != 0:
                    raise Rejected("permission_denied")
                if mode == "receipt-worker":
                    receipt_worker(*sys.argv[2:5])
                    return
                result = receipt_request(mode, *sys.argv[2:])
            except Rejected as error:
                result = {"error": str(error)}
            except (OSError, subprocess.SubprocessError, ValueError, TypeError):
                result = {"error": "receipt_unavailable"}
            print(json.dumps(result), flush=True)
            return
        if mode in ("summary-full", "preview", "remove", "recover", "preview-full", "remove-full"):
            if os.geteuid() != 0:
                raise Rejected("root_required")
            with os.fdopen(os.open(LOCK, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600), "rb") as lock:
                try:
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                except BlockingIOError:
                    raise Rejected("busy")
                result = run(mode, sys.argv[2] if mode in ("remove", "remove-full") else None)
        else:
            result = run(mode)
    except Rejected as error:
        result = {"status": "error", "reason": str(error)}
    except (OSError, sqlite3.Error, ValueError, TypeError, IndexError, KeyError, subprocess.SubprocessError):
        result = {"status": "error", "reason": "read_failed"}
    print(json.dumps(result), flush=True)


if __name__ == "__main__":
    main()
