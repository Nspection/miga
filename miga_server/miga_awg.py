"""MIGA-managed AmneziaWG instances. No system awg tools or shared interfaces.

The access daemon is the sole policy/database owner. It starts the engines
without peers and reconciles authorized peers on startup and on policy changes.
"""
import base64
import contextlib
import errno
import ipaddress
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import threading
import time

from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey
from cryptography.hazmat.primitives.serialization import Encoding, PrivateFormat, PublicFormat, NoEncryption


STATE = Path("/var/lib/miga-awg")
RUN = Path("/run/miga-awg")
BIN = Path(__file__).resolve().parent
VERSIONS = {"2.0": "20", "3.1": "31"}
_lock = threading.RLock()
_engines = {}


def _encode(raw):
    return base64.b64encode(raw).decode("ascii")


def _decode(value):
    raw = base64.b64decode(value, validate=True)
    if len(raw) != 32 or raw == bytes(32) or _encode(raw) != value:
        raise ValueError("invalid_awg_key")
    return raw


def new_key():
    key = X25519PrivateKey.generate()
    return _encode(key.private_bytes(Encoding.Raw, PrivateFormat.Raw, NoEncryption()))


def _public(private):
    key = X25519PrivateKey.from_private_bytes(_decode(private))
    return _encode(key.public_key().public_bytes(Encoding.Raw, PublicFormat.Raw))


def new_peer(address):
    key = new_key()
    return dict(address=str(ipaddress.IPv4Address(address)), private_key=key, public_key=_public(key))


def _port(number):
    if type(number) is not int or not 1 <= number <= 65535:
        raise ValueError("invalid_awg_port")
    return number


def _settings(version, protection):
    result = dict(Jc=4, Jmin=40, Jmax=80, S1=32, S2=24, S3=16, S4=12)
    if version == "3.1":
        result.update(H1=1, H2=2, H3=3, H4=4, HeaderProtectionKey=protection)
    else:
        result.update(H1=101101, H2=202202, H3=303303, H4=404404)
    return result


def _private_dir(path):
    path.mkdir(mode=0o700, exist_ok=True)
    stat = path.lstat()
    if path.is_symlink() or not path.is_dir() or stat.st_uid != os.geteuid() or stat.st_mode & 0o077:
        raise RuntimeError("unsafe_awg_directory")


class PortConflict(RuntimeError):
    def __init__(self):
        super().__init__("port_in_use")


def port_free(port):
    """Probe both services and address families without sharing existing binds."""
    try:
        with contextlib.ExitStack() as held:
            for family, host in ((socket.AF_INET, "0.0.0.0"), (socket.AF_INET6, "::")):
                if family == socket.AF_INET6 and not socket.has_ipv6:
                    continue
                for kind in (socket.SOCK_STREAM, socket.SOCK_DGRAM):
                    try:
                        sock = held.enter_context(socket.socket(family, kind))
                    except OSError as exc:
                        if family == socket.AF_INET6 and exc.errno == errno.EAFNOSUPPORT:
                            break
                        raise
                    if family == socket.AF_INET6:
                        sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
                    sock.bind((host, port))
        return True
    except OSError:
        return False


def check_network(network):
    # Check all routing tables including Docker bridges, local addresses and
    # split VPN prefixes. A default route is not an occupied address range.
    routes = subprocess.run(["ip", "-j", "-4", "route", "show", "table", "all"],
                            capture_output=True, check=True, timeout=3)
    proposed = ipaddress.IPv4Network(network)
    for route in json.loads(routes.stdout):
        dest = route.get("dst", "default")
        if dest not in ("default", "0.0.0.0/0") and proposed.overlaps(ipaddress.IPv4Network(dest, strict=False)):
            raise RuntimeError("awg_network_conflict")


def preflight(version, pinned, excluded):
    """Read-only capacity check. Actual allocation repeats the checks under lock."""
    path = STATE / "engines.sqlite3"
    slots, ports, direct = set(), set(), None
    if path.is_file():
        with contextlib.closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
            columns = {col[1] for col in db.execute("PRAGMA table_info(engines)")}
            field = "port" if "port" in columns else "49200+slot"
            for ver, route, slot, port in db.execute("SELECT version,route,slot," + field + " FROM engines"):
                slots.add(slot)
                ports.add(port)
                if not route and ver == version:
                    direct = port
    slot = 0 if version == "2.0" else 1
    if pinned:
        slot = next((n for n in range(2, 256) if n not in slots), None)
        if slot is None:
            raise RuntimeError("awg_slot_limit")
    candidates = [direct] if not pinned and direct else [
        n for n in range(49200 + (2 if pinned else slot), 49456)
        if n not in ports and (n >= 49202 or n == 49200 + slot)]
    if not any(n not in excluded and port_free(n) for n in candidates):
        raise PortConflict()
    check_network("10.212.%d.0/24" % slot)


def engine_for(version, route_id=None, excluded=(), inspect_only=False):
    """Slots survive restarts. Never silently fall back to the direct engine."""
    if version not in VERSIONS or (route_id is not None and
            (not isinstance(route_id, str) or not route_id.strip() or len(route_id) > 256)):
        raise ValueError("invalid_awg_route")
    key = (version, route_id or "")
    with _lock:
        if key in _engines:
            return _engines[key]
        _private_dir(STATE)
        with contextlib.closing(sqlite3.connect(str(STATE / "engines.sqlite3"))) as db, db:
            db.execute("BEGIN IMMEDIATE")
            db.execute("""CREATE TABLE IF NOT EXISTS engines (
                version TEXT NOT NULL, route TEXT NOT NULL, slot INTEGER UNIQUE NOT NULL,
                secret TEXT NOT NULL, protection TEXT NOT NULL, PRIMARY KEY(version,route))""")
            if not any(c[1] == "port" for c in db.execute("PRAGMA table_info(engines)")):
                db.execute("ALTER TABLE engines ADD COLUMN port INTEGER")
                db.execute("UPDATE engines SET port=49200+slot")
            db.execute("CREATE UNIQUE INDEX IF NOT EXISTS engine_ports ON engines(port)")
            row = db.execute("SELECT slot,secret,protection,port FROM engines WHERE version=? AND route=?", key).fetchone()
            if row is None:
                slot = 0 if version == "2.0" else 1
                if route_id:
                    occupied = {row[0] for row in db.execute("SELECT slot FROM engines")}
                    slot = next((i for i in range(2, 256) if i not in occupied), None)
                    if slot is None:
                        raise RuntimeError("awg_slot_limit")
                used = {row[0] for row in db.execute("SELECT port FROM engines")}
                candidates = [49200 + slot] if not route_id else []
                candidates.extend(range(49202, 49456))
                port = next((n for n in candidates if n not in used and n not in excluded and port_free(n)), None)
                if port is None:
                    raise PortConflict()
                row = (slot, new_key(), _encode(secrets.token_bytes(32)), port)
                db.execute("INSERT INTO engines(version,route,slot,secret,protection,port) VALUES(?,?,?,?,?,?)", key + row)
            elif (row[3] not in range(1024, 65536)
                  or not inspect_only and (row[3] in excluded or not port_free(row[3]))):
                raise PortConflict()
        slot, secret, protection, port = row
        if not 0 <= slot <= 255 or bool(route_id) != (slot >= 2):
            raise RuntimeError("invalid_awg_slot")
        name = "miga" + VERSIONS[version] + (str(slot) if route_id else "")
        engine = Engine(version, RUN / (name + ".sock"))
        engine.interface = name
        engine.port = port
        engine.network = "10.212.%d.0/24" % slot
        engine._secret = secret
        engine._protection = protection
        engine.pinned = bool(route_id)
        _engines[key] = engine
        return engine


def pinned_ports():
    with contextlib.closing(sqlite3.connect(str(STATE / "engines.sqlite3"))) as db:
        return {n for n, in db.execute("SELECT port FROM engines WHERE route<>''")}


def save_direct_ports(expected, selected):
    """Commit both settings after the replacement listeners have become ready."""
    with _lock, contextlib.closing(sqlite3.connect(str(STATE / "engines.sqlite3"))) as db, db:
        db.execute("BEGIN IMMEDIATE")
        if dict(db.execute("SELECT version,port FROM engines WHERE route=''")) != expected:
            raise RuntimeError("revision_conflict")
        db.execute("UPDATE engines SET port=NULL WHERE route=''")
        for version, port in selected.items():
            db.execute("UPDATE engines SET port=? WHERE route='' AND version=?", (port, version))


def pinned_network(version, route_id):
    """Read the existing slot without allocating or opening an engine."""
    path = STATE / "engines.sqlite3"
    with _lock:
        if not path.exists():
            return None
        with contextlib.closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
            row = db.execute("SELECT slot FROM engines WHERE version=? AND route=?", (version, route_id)).fetchone()
        if row is not None:
            if not 2 <= row[0] <= 255:
                raise RuntimeError("invalid_awg_slot")
            return "10.212.%d.0/24" % row[0]
    return None


def retire(version, route_id):
    """Called by the policy owner only after permanently revoking a pinned route."""
    if version not in VERSIONS or not isinstance(route_id, str) or not route_id.strip():
        raise ValueError("invalid_awg_route")
    key = (version, route_id)
    with _lock:
        engine = _engines.get(key)
        if engine is not None:
            engine.stop()
            # Invalidate lingering references before reusing a slot.
            engine._secret = None
            engine._protection = None
            engine.network = None
            del _engines[key]
        _private_dir(STATE)
        path = STATE / "engines.sqlite3"
        if path.exists():
            with contextlib.closing(sqlite3.connect(str(path))) as db, db:
                db.execute("DELETE FROM engines WHERE version=? AND route=? AND slot>=2", key)


class Engine:
    def __init__(self, version, socket_path=None):
        if version not in VERSIONS:
            raise ValueError("unsupported_awg_version")
        self.version = version
        self.interface = "miga" + VERSIONS[version]
        self.socket_path = Path(socket_path or RUN / (self.interface + ".sock"))
        self.network = None
        self.pinned = False
        self.port = None
        self._secret = None
        self._protection = _encode(secrets.token_bytes(32))
        self._process = None
        self._net_started = False

    def _request(self, lines=None):
        payload = "get=1\n\n" if lines is None else "set=1\n" + "\n".join(lines) + "\n\n"
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
            conn.settimeout(3)
            conn.connect(str(self.socket_path))
            conn.sendall(payload.encode("ascii"))
            response = bytearray()
            while not response.endswith(b"\n\n"):
                part = conn.recv(65536)
                if not part or len(response) + len(part) > 1024 * 1024:
                    raise RuntimeError("invalid_awg_response")
                response.extend(part)
        rows = response.decode("ascii").splitlines()
        if rows[-2:] != ["errno=0", ""]:
            raise RuntimeError("awg_operation_failed")
        return rows[:-2]

    def configure(self, private_key, port):
        self.port = _port(port)
        self._secret = private_key
        lines = ["private_key=" + _decode(private_key).hex(), "listen_port=" + str(port)]
        for name, value in _settings(self.version, self._protection).items():
            if name == "HeaderProtectionKey":
                lines.append("header_protection_key=" + _decode(value).hex())
            else:
                lines.append("%s=%s" % (name.lower(), value))
        self._request(lines)

    def _state(self):
        device, peers = {}, {}
        current = device
        for line in self._request():
            name, value = line.split("=", 1)
            if name == "public_key":
                current = {"addresses": []}
                peers[_encode(bytes.fromhex(value))] = current
            elif name == "allowed_ip":
                current["addresses"].append(value)
            elif current is device:
                device[name] = value
            elif name in ("rx_bytes", "tx_bytes", "last_handshake_time_sec"):
                current[name] = int(value)
        return device, peers

    def stats(self):
        return {pub: dict(rx_bytes=p.get("rx_bytes", 0), tx_bytes=p.get("tx_bytes", 0),
                          last_handshake=p.get("last_handshake_time_sec", 0))
                for pub, p in self._state()[1].items()}

    def _validate(self, peer, require_private=True):
        ip = ipaddress.IPv4Address(peer["address"])
        if self.network:
            net = ipaddress.IPv4Network(self.network)
            if ip not in net or ip in (net[0], net[1], net[-1]):
                raise ValueError("invalid_awg_address")
        _decode(peer["public_key"])
        if require_private and peer["public_key"] != _public(peer["private_key"]):
            raise ValueError("invalid_awg_peer")
        return str(ip) + "/32"

    def add(self, peer):
        self._validate(peer)
        self.restore(peer)

    def restore(self, peer):
        """Reinstall a previously authenticated binding without the client private key."""
        allowed = self._validate(peer, require_private=False)
        pub = peer["public_key"]
        with _lock:
            peers = self._state()[1]
            if pub in peers and peers[pub]["addresses"] == [allowed]:
                return
            if pub in peers or any(allowed in p["addresses"] for p in peers.values()):
                raise RuntimeError("awg_address_conflict")
            try:
                self._request(["public_key=" + _decode(pub).hex(), "replace_allowed_ips=true",
                               "allowed_ip=" + allowed])
                if self._state()[1][pub]["addresses"] != [allowed]:
                    raise RuntimeError("awg_peer_not_installed")
            except Exception:
                self.remove(pub)
                raise

    def remove(self, public_key):
        with _lock:
            self._request(["public_key=" + _decode(public_key).hex(), "remove=true"])
            if public_key in self._state()[1]:
                raise RuntimeError("awg_peer_not_removed")

    def config(self, peer, host, port):
        address = self._validate(peer)
        endpoint = str(ipaddress.IPv4Address(host))
        if not self._secret:
            raise RuntimeError("awg_not_configured")
        lines = ["[Interface]", "PrivateKey = " + peer["private_key"], "Address = " + address,
                 "DNS = 1.1.1.1", "MTU = 1280"]
        lines.extend("%s = %s" % item for item in _settings(self.version, self._protection).items())
        lines.extend(["", "[Peer]", "PublicKey = " + _public(self._secret),
                      "AllowedIPs = 0.0.0.0/0", "Endpoint = %s:%d" % (endpoint, _port(port)),
                      "PersistentKeepalive = 25", ""])
        return "\n".join(lines)

    def _check_bind(self):
        """Check sockets of our own child before admitting any peers."""
        descriptors = Path("/proc") / str(self._process.pid) / "fd"
        sockets = set()
        for fd in descriptors.iterdir():
            # The engine may close short-lived UAPI connections during enumeration.
            with contextlib.suppress(FileNotFoundError):
                sockets.add(os.readlink(str(fd)))
        listeners = []
        for table in ("/proc/net/udp", "/proc/net/udp6"):
            if not Path(table).exists():
                continue
            for line in Path(table).read_text().splitlines()[1:]:
                fields = line.split()
                host, port = fields[1].split(":")
                if int(port, 16) == self.port and "socket:[%s]" % fields[9] in sockets:
                    listeners.append(host)
        if not listeners or self.pinned and any(addr not in (
                "0100007F", "00000000000000000000000001000000") for addr in listeners):
            raise RuntimeError("awg_invalid_bind")

    def ready(self):
        if self.network and (not self._process or self._process.poll() is not None):
            return False
        try:
            device = self._state()[0]
            return (self._secret is not None and device.get("listen_port") == str(self.port)
                    and _public(_encode(bytes.fromhex(device.get("private_key","")))) == _public(self._secret)
                    and (self.version == "2.0" or
                         device.get("header_protection_key") == _decode(self._protection).hex()))
        except (OSError, RuntimeError, ValueError):
            return False

    def _net(self, operation):
        subprocess.run([str(BIN / "miga-awg-net.sh"), operation, self.interface, self.network],
                       check=True, timeout=15, stdin=subprocess.DEVNULL)

    def _check_socket(self):
        # The upstream launcher reclaims a stale socket after a crash. Let it
        # proceed only for our own dead socket in the private runtime directory.
        if not os.path.lexists(self.socket_path):
            return
        path = self.socket_path
        if path.is_socket() and not path.is_symlink() and path.lstat().st_uid == os.geteuid():
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as probe:
                probe.settimeout(1)
                try:
                    probe.connect(str(path))
                except ConnectionRefusedError:
                    return
        raise RuntimeError("awg_socket_conflict")

    def start(self):
        with _lock:
            if not self.network:
                raise RuntimeError("awg_unmanaged_instance")
            if self._process:
                if self.ready():
                    return
                self.stop()
            if not port_free(self.port):
                raise PortConflict()
            _private_dir(RUN)
            if (Path("/sys/class/net") / self.interface).exists():
                raise RuntimeError("awg_interface_conflict")
            check_network(self.network)
            self._check_socket()
            env = {"PATH": "/usr/sbin:/usr/bin:/sbin:/bin",
                   "MIGA_AWG_LOOPBACK": "1" if self.pinned else "0"}
            if "MIGA_SLOT_SOCKET" in os.environ:
                env["MIGA_SLOT_SOCKET"] = os.environ["MIGA_SLOT_SOCKET"]
            binary = BIN / ("miga-awg" + VERSIONS[self.version])
            self._process = subprocess.Popen([str(binary), "-f", self.interface], env=env,
                                             stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                             stderr=subprocess.DEVNULL)
            try:
                for _ in range(100):
                    if self._process.poll() is not None:
                        raise RuntimeError("awg_engine_exited")
                    try:
                        self._state()
                        break
                    except (FileNotFoundError, ConnectionRefusedError):
                        time.sleep(0.025)
                else:
                    raise RuntimeError("awg_start_timeout")
                self.configure(self._secret, self.port)
                self._net_started = True
                self._net("up")
                self._check_bind()
                if not self.ready():
                    raise RuntimeError("awg_not_ready")
            except Exception:
                self.stop()
                raise

    def stop(self):
        with _lock:
            if self._process is not None:
                if self._process.poll() is None:
                    self._process.terminate()
                    try:
                        self._process.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        self._process.kill()
                        self._process.wait(timeout=3)
                self._process = None
            if self._net_started:
                self._net("down")
                self._net_started = False
