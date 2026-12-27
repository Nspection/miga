"""MIGA access v1. Serialised local RPC, durable operation IDs and per-route TLS pins."""
import asyncio
import base64
import errno
import hashlib
import importlib
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import socket
import sqlite3
import ssl
import subprocess
import sys
import time

TRANSIT_SIDECAR = Path("/usr/local/libexec/miga-transit").resolve()
if sys.version_info[:2] == (3, 11) and TRANSIT_SIDECAR.is_dir():
    for directory in (TRANSIT_SIDECAR / "vendor", TRANSIT_SIDECAR):
        if str(directory) not in sys.path:
            sys.path.insert(1, str(directory))

from cryptography import x509
from cryptography.exceptions import InvalidSignature, InvalidTag
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

import miga_awg as awg
import miga_transit as transit
from miga_transport import MODES, RouteTransport
from miga_transport_state import TransportConflict, TransportState

VERSIONS = {"awg2": "2.0", "awg31": "3.1"}
PORTS = range(24000, 25000)
FAILURES = (OSError, sqlite3.Error, ValueError, RuntimeError, subprocess.SubprocessError)


class Error(Exception):
    pass


def require(condition, reason="invalid_request"):
    if not condition:
        raise Error(reason)


def encode(data):
    return base64.urlsafe_b64encode(data).decode("ascii").rstrip("=")


def dump(value):
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"))


def identifier(value):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{32}", value))
    return value


def address(value):
    ip = ipaddress.IPv4Address(value)
    require(value == str(ip) and not (ip.is_unspecified or ip.is_reserved or ip.is_multicast or ip.is_link_local))
    return ip


def expiry(value):
    require(type(value) is int and (value == 0 or time.time() < value <= 253402300799), "invalid_expiry")
    return value


def quantity(value):
    require(type(value) is int and 0 <= value <= 512, "invalid_limit")
    return value


def name(value):
    require(isinstance(value, str) and value.strip() and len(value.encode()) <= 256 and "\x00" not in value)
    return value


def valid(row):
    return not row["revoked"] and not row["disabled"] and (not row["expires_at"] or row["expires_at"] > time.time())


def pem(value):
    return ssl.DER_cert_to_PEM_cert(base64.b64decode(value, validate=True))


def certificate(route, root):
    der = ssl.PEM_cert_to_DER_cert(transit.generate(route, root))
    return base64.b64encode(der).decode("ascii")


def check_peer(rid, value):
    try:
        transit.verify_identity(rid, pem(value))
    except ValueError as exc:
        reason = str(exc)
        raise Error(reason if reason in {"clock_skew", "certificate_expired"} else "certificate_invalid") from exc


def request_for_device(message):
    # Authentication has already selected a single route and operation.
    if "recover_id" in message:
        require(re.fullmatch("[0-9a-f]{64}", message["recover_id"]))
    return dict(recover_id=message.get("recover_id"), actor="device:" + message["id"], operation="device", maximum=4096,
                request_id=identifier(message["request_id"]), params=dict(id=message["id"], name=message["name"]))


class Access:
    def __init__(self, directory):
        self.directory = Path(directory)
        self.runtime = self.directory / "access-status.json"
        self.root = self.directory / "transit"
        self.lock = asyncio.Lock()
        self.db = sqlite3.connect("file:" + str(self.directory / "clients.sqlite3") + "?mode=rw",
                                  timeout=1, uri=True)
        self.db.row_factory = sqlite3.Row
        self.sql = self.db.execute
        self.sql("SELECT ingress,disabled,route_secret FROM clients LIMIT 0")
        self.db.executescript("""
            CREATE TABLE IF NOT EXISTS access_ops(
                request TEXT PRIMARY KEY, actor TEXT NOT NULL, fingerprint TEXT NOT NULL,
                result TEXT);
            CREATE TABLE IF NOT EXISTS access_routes(
                id TEXT PRIMARY KEY, mode TEXT NOT NULL, actor TEXT NOT NULL, data TEXT NOT NULL,
                created INTEGER NOT NULL, revoked INTEGER DEFAULT 0, disabled INTEGER DEFAULT 0,
                expires_at INTEGER NOT NULL, revision INTEGER DEFAULT 0, pending INTEGER DEFAULT 0);
            CREATE TABLE IF NOT EXISTS access_devices(
                id TEXT PRIMARY KEY, route TEXT NOT NULL, name TEXT NOT NULL, kind TEXT NOT NULL,
                public TEXT NOT NULL UNIQUE, address TEXT NOT NULL, revoked INTEGER DEFAULT 0,
                last_seen INTEGER DEFAULT 0, rx INTEGER DEFAULT 0, tx INTEGER DEFAULT 0,
                issued_by TEXT NOT NULL UNIQUE);
        """)
        # A pre-access server only knows "secret", not "disabled". Keep the
        # real credential out of its reach even when rolling back the binary.
        with self.db:
            self.sql("""UPDATE clients SET route_secret=secret,secret=randomblob(32)
                        WHERE ingress=0 AND disabled<>0 AND route_secret IS NULL""")
        self.links = {}
        self.transports = {}
        self.transport_state = TransportState(self.db)
        self.engines = {}
        self.counters = {}
        self.active = {}
        self.listeners = {}
        self.capacity = {}
        self.awg_leases = {}
        self.confirmed = set()
        self.sampled = {}
        self.snapshots = {}
        self.engine_errors = {}
        self.last_status = None
        self.deliveries = {}
        self.transport_changes = {}
        self.transport_errors = {}
        self.transport_retry = {}
        self.boot = secrets.token_hex(16)
        self.interrupted = self.sql(
            "SELECT id, mode FROM access_routes WHERE revoked=1 AND pending=0").fetchall()

    def status(self):
        try:
            doc = json.loads(self.runtime.read_bytes())
        except (OSError, ValueError):
            doc = self.last_status
        require(isinstance(doc, dict) and isinstance(doc.get("time"), (int, float))
                and -1 <= time.time() - doc["time"] < 5, "server_unavailable")
        self.last_status = doc
        return doc

    def authorize(self, actor):
        if actor.startswith("device:"):
            r = self.route(actor[7:])
            require(r["issued"] and valid(r) and r["protocol"] in VERSIONS, "permission_denied")
        elif actor != "owner":
            row = self.sql("SELECT * FROM clients WHERE id=? AND role='admin' AND pending_claim=0",
                           (bytes.fromhex(identifier(actor)),)).fetchone()
            require(row and valid(row), "permission_denied")
        return True

    def transport_allowed(self, route):
        # The issuer is audit information after issuance. The peer is bound to
        # this route by mutual TLS. Only execute() grants management rights.
        if route["issued"]:
            return True
        return self.authorize(route["actor"])

    def transport_policy(self, rid, mode):
        r = self.route(rid, mode)
        allowed = valid(r) and r["issued"] and not r["pending"] and self.transport_not_paused(r)
        if r.get("transport_managed") and mode == "target":
            allowed = allowed and self.transport_issued(r)
        return r["revision"], allowed, r["expires_at"]

    @staticmethod
    def transport_issued(r):
        return bool(r.get("transport_peer_issued") or r.get("transport_upgrade", {}).get("phase") == "applied")

    def transport_control(self, rid, mode):
        try:
            r = self.route(rid, mode)
            return bool(valid(r) and self.transport_not_paused(r) and not r["pending"] and self.transport_allowed(r))
        except (Error,) + FAILURES:
            return False

    def transport_not_paused(self, r):
        management = r.get("management", False) if r["mode"] == "mirror" else r["role"] == "admin"
        return not self.status()["paused"] or r["issued"] and r["protocol"] == "miga" and management

    def transport_local_state(self, rid, mode):
        r = self.route(rid, mode)
        flags, capacity = self.route_state(rid, mode)
        return dict(revision=r["revision"], flags=flags, limit=self.agreed_limit(r),
                    expiry=r["expires_at"], capacity=capacity)

    def transport_sync_state(self, rid, revision, flags, limit, end):
        if not (type(revision) is int and 0 <= revision <= 2**63 - 1 and type(flags) is int and 0 <= flags <= 7
                and type(limit) is int and 1 <= limit <= 512 and type(end) is int and 0 <= end <= 253402300799):
            return False
        r = self.route(rid, "mirror")
        if not r.get("transport_managed"):
            return False
        revoked = bool(flags & 2)
        if r["revoked"]:
            if revoked and r["pending"]:
                r["pending"] = 0
                with self.db:
                    self.save(r)
            return revoked
        if revoked:
            r.update(revoked=1, revision=max(revision, r["revision"]), pending=0)
        else:
            if revision < r["revision"] or limit > self.status()["max_sessions"]:
                return False
            issued, disabled = bool(flags & 1), int(bool(flags & 4))
            if revision == r["revision"] and (r["disabled"], r["expires_at"]) != (disabled, end):
                return False
            if r["issued"] and not issued:
                return False
            if (revision, limit, end, disabled, issued) == (r["revision"], r["limit"], r["expires_at"],
                                                            r["disabled"], r["issued"]):
                return True
            if not self.transport_allowed(r):
                return False
            r.update(revision=revision, limit=limit, expires_at=end, disabled=disabled, issued=issued)
        with self.db:
            self.save(r)
        return True

    def transport_runtime(self):
        if not (self.directory / "transport.json").is_file():
            return None
        try:
            return importlib.import_module("miga_transit_runtime")
        except ImportError as exc:
            raise Error("transport_runtime_unavailable") from exc

    def configured_transport(self, r, *, draft=False, config=None):
        runtime = self.transport_runtime()
        if runtime is None:
            return None, None
        values = {k: r[k] for k in ("target_ip", "target_port", "entry_ip", "entry_port", "mirror_ip") if k in r}
        values.update(route_id=r["id"], transport_draft=draft, transport_managed=bool(r.get("transport_managed")))
        if config is not None:
            values.update(config)
        return runtime, runtime.profile(self.directory, values, r["mode"])

    def upgrade_profile(self, r, mode=None):
        try:
            _, profile = self.configured_transport(r, draft=True)
        except (Error, KeyError, TypeError) + FAILURES:
            return None
        return profile if profile and "tls" in profile["modes"] and (mode is None or mode in profile["modes"]) else None

    def upgrade_snapshot(self, r, request):
        setting = self.transport_state.setting(r["id"])
        return dict(request=request, mode=setting["mode"], revision=setting["revision"],
                    policy=r["revision"], limit=self.agreed_limit(r), expiry=r["expires_at"])

    def receive_upgrade(self, rid, action, payload):
        try:
            return self.apply_upgrade_peer(rid, action, payload)
        except (Error, TransportConflict, KeyError, TypeError) + FAILURES:
            return False

    def apply_upgrade_peer(self, rid, action, payload):
        if set(payload) != {"request", "mode", "revision", "policy", "limit", "expiry"}:
            return False
        identifier(payload["request"])
        if payload["mode"] not in ("tls", "auto") or any(type(payload[name]) is not int or
                not 0 <= payload[name] <= 2**63 - 1 for name in ("revision", "policy", "limit", "expiry")):
            return False
        r = self.route(rid, "mirror")
        if (r.get("transport_managed") or not r["issued"] or not valid(r) or r["pending"]
                or self.status()["paused"] or not self.upgrade_profile(r, payload["mode"])
                or (payload["limit"], payload["expiry"]) != (r["limit"], r["expires_at"])):
            return False
        previous = r.get("transport_upgrade")
        if action == "prepare":
            if previous and (previous["snapshot"]["request"] == payload["request"] or previous["phase"] == "decided"):
                return previous["snapshot"] == payload
            r["transport_upgrade"] = dict(phase="prepared", snapshot=payload, updated=time.time())
        elif previous and previous["snapshot"] == payload and previous["phase"] in ("prepared", "decided"):
            if previous["phase"] == "decided":
                return True
            previous.update(phase="decided", updated=time.time())
        else:
            return False
        with self.db:
            self.save(r)
        return True

    def dependencies(self, params):
        require(set(params) == {"client_id"})
        value = params["client_id"]
        require(isinstance(value, str) and re.fullmatch("[a-zA-Z0-9_-]{22}", value))
        client = base64.urlsafe_b64decode(value + "==")
        require(encode(client) == value)
        row = self.sql("SELECT expires_at FROM clients WHERE id=? AND role='admin'", (client,)).fetchone()
        count = self.sql("SELECT count(*) FROM access_routes WHERE actor=? AND revoked=0 "
                         "AND (expires_at=0 OR expires_at>?)", (client.hex(), int(time.time()))).fetchone()[0]
        return dict(count=count, expires_at=row[0] if row else 0)

    def client(self, r):
        original = bytes.fromhex(r["client"])
        return self.sql("SELECT * FROM clients WHERE (id=? OR claimed_from=?) AND revoked=0",
                        (original, original)).fetchone()

    def route(self, rid, mode="target"):
        row = self.sql("SELECT * FROM access_routes WHERE id=?", (identifier(rid),)).fetchone()
        require(row and row["mode"] == mode, "access_not_found")
        r = dict(row, **json.loads(row["data"]))
        if r.get("client"):
            # Legacy client administration writes to clients directly.
            current = self.client(r)
            if current:
                r.update(name=current["name"], limit=current["max_connections"],
                         expires_at=current["expires_at"], disabled=current["disabled"])
        return r

    @staticmethod
    def removal_message(rid, mode):
        return ("miga/revoked/1/" + mode + "/" + rid).encode("ascii")

    def record_proof(self, r):
        # Persist only a signed tombstone, never the private key. A management
        # client can relay it even when the transit link cannot reconnect.
        if not r["revoked"] or r.get("proof") or not (r.get("peer") or r.get("mirror_ip")):
            return
        r["binding"] = self.binding(r)
        directory = self.root / r["id"]
        key = directory / "key.pem"
        if directory.is_symlink() or key.is_symlink():
            return
        try:
            private = serialization.load_pem_private_key(key.read_bytes(), password=None)
            message = self.removal_message(r["id"], r["mode"])
            r["proof"] = private.sign(message, ec.ECDSA(hashes.SHA256())).hex()
        except (OSError, ValueError, TypeError, AttributeError):
            pass  # A damaged identity must not prevent local revocation.

    def verify_proof(self, r, proof):
        require(r["revoked"] and r.get("peer") and isinstance(proof, str) and len(proof) <= 160,
                "receipt_mismatch")
        mode = "mirror" if r["mode"] == "target" else "target"
        try:
            peer = x509.load_der_x509_certificate(base64.b64decode(r["peer"], validate=True))
            message = self.removal_message(r["id"], mode)
            peer.public_key().verify(bytes.fromhex(proof), message, ec.ECDSA(hashes.SHA256()))
        except (InvalidSignature, ValueError, TypeError, AttributeError) as exc:
            raise Error("receipt_mismatch") from exc

    def save(self, r):
        controller = self.transports.get(r["id"])
        if controller and (r["revoked"] or r["disabled"]):
            controller.deny("revoked" if r["revoked"] else "route_disabled", revoked=bool(r["revoked"]))
        if r["revoked"] and "delete_revision" not in r:
            r.setdefault("cleanup_pending", True)
        self.record_proof(r)
        columns = ("id", "mode", "actor", "created", "revoked", "disabled", "expires_at", "revision", "pending")
        values = tuple(r[k] for k in columns)
        body = {k: v for k, v in r.items() if k not in columns and k != "data"}
        self.sql("""INSERT INTO access_routes(id,mode,actor,created,revoked,disabled,expires_at,revision,pending,data)
                  VALUES(?,?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET data=excluded.data,
                  revoked=excluded.revoked,disabled=excluded.disabled,expires_at=excluded.expires_at,
                  revision=excluded.revision,pending=excluded.pending""", values + (dump(body),))

    def new(self, rid, mode, actor, p):
        require(not self.sql("SELECT 1 FROM access_routes WHERE id=?", (rid,)).fetchone(), "request_conflict")
        require(p["protocol"] in ("miga", *VERSIONS), "unsupported_protocol")
        return dict(id=rid, mode=mode, actor=actor, protocol=p["protocol"], created=int(time.time()),
                    expires_at=expiry(p.get("expires_at", 0)), limit=quantity(p.get("limit", 1)),
                    revoked=0, disabled=0, revision=0, pending=0, issued=False)

    def reserved(self):
        state = self.status()
        first, last = state["control_ports"]
        return set(range(first, last + 1)).union(state["ports"])

    def port(self):
        used = {json.loads(row[0]).get("local_port") for row in
                self.sql("SELECT data FROM access_routes WHERE revoked=0")}
        used.update(self.reserved())
        used.update(e.port for e in self.engines.values())
        first = secrets.randbelow(len(PORTS))
        for offset in range(len(PORTS)):
            candidate = PORTS[(first + offset) % len(PORTS)]
            if candidate not in used and awg.port_free(candidate):
                return candidate
        raise Error("port_in_use")

    def direct(self):
        result = {}
        for protocol, version in VERSIONS.items():
            key = (version, None)
            if key not in self.engines:
                self.engines[key] = awg.engine_for(version, excluded=self.reserved(), inspect_only=True)
            result[protocol] = self.engines[key]
        return result

    def choose_ports(self, p, engines, automatic):
        old = {k: e.port for k, e in engines.items()}
        used = self.reserved() | awg.pinned_ports()
        used.update(json.loads(row[0]).get("local_port") for row in
                    self.sql("SELECT data FROM access_routes WHERE revoked=0 OR pending=1"))
        selected = {}
        for k in VERSIONS:
            value = p[k]
            require(type(value) is int and (automatic and value == 0 or 1024 <= value <= 65535), "invalid_port")
            if value:
                require(value not in selected.values(), "invalid_port")
                require(value not in used, "port_in_use")
                if value not in old.values() or not any(e.port == value and e.ready() for e in engines.values()):
                    require(awg.port_free(value), "port_in_use")
                selected[k] = value
        for k, default in (("awg2", 49200), ("awg31", 49201)):
            if k in selected:
                continue
            for value in (default, *range(49202, 49456)):
                if value in used or value in selected.values():
                    continue
                if (old[k] == value and engines[k].ready()) or awg.port_free(value):
                    selected[k] = value
                    break
            require(k in selected, "port_in_use")
        return selected

    async def port_settings(self, op, p, actor):
        fields = {"awg2", "awg31"}
        if op == "set_ports":
            fields.update(("expected_awg2", "expected_awg31"))
            if "expected_impact" in p:
                fields.add("expected_impact")
        require(set(p) == (set() if op == "ports" else fields))
        engines = self.direct()
        old = {k: e.port for k, e in engines.items()}
        if op == "ports":
            return dict(old, affected=0)
        if op == "set_ports":
            require(all(type(p["expected_" + k]) is int and p["expected_" + k] == v for k, v in old.items()),
                    "revision_conflict")
        new = self.choose_ports(p, engines, op == "check_ports")
        changed = {k for k in old if old[k] != new[k]}
        routes = []
        impact = []
        affected = 0
        for row in self.sql("SELECT id FROM access_routes WHERE mode='target' AND revoked=0"):
            r = self.route(row[0])
            if r["protocol"] in changed and not r.get("mirror_ip") and r["issued"]:
                routes.append(r)
                devices = [d[0] for d in self.sql(
                    "SELECT id FROM access_devices WHERE route=? AND revoked=0 ORDER BY id", (r["id"],))]
                impact.append((r["id"], r["revision"], devices))
                affected += len(devices)
        result = dict(new, affected=affected)
        token = hashlib.sha256(dump([old, new, sorted(impact)]).encode()).hexdigest()
        if op == "check_ports" and changed:
            result.update(invitations=len(routes), impact_token=token)
        if op == "set_ports" and "expected_impact" in p:
            require(p["expected_impact"] == token, "revision_conflict")
        if op != "set_ports" or not changed:
            return result
        self.authorize(actor)
        active = {k for k in changed if engines[k].ready()}

        async def apply(values):
            for k in changed:
                engine = engines[k]
                label = hashlib.sha256(("activation:" + engine.network).encode()).hexdigest()[:32]
                if label in self.listeners:
                    listener, _ = self.listeners.pop(label)
                    listener.close()
                    await listener.wait_closed()
                engine.stop()
            for k in changed:
                engines[k].port = values[k]
            for k in active:
                engines[k].start()
            for r in routes:
                if valid(r) and r["protocol"] in active:
                    await self.bootstrap(r)
                    if not self.status()["paused"]:
                        for device in self.sql("SELECT public,address FROM access_devices WHERE route=? AND revoked=0",
                                               (r["id"],)):
                            engines[r["protocol"]].restore(dict(public_key=device["public"], address=device["address"]))

        try:
            await apply(new)
            self.authorize(actor)
            awg.save_direct_ports({VERSIONS[k]: v for k, v in old.items()},
                                  {VERSIONS[k]: v for k, v in new.items()})
        except Exception as exc:
            try:
                await apply(old)
            except Exception as rollback:
                raise Error("port_rollback_failed") from rollback
            if isinstance(exc, Error):
                raise
            raise Error("port_change_failed") from exc
        return result

    def engine(self, r):
        key = (VERSIONS[r["protocol"]], r["id"] if r.get("mirror_ip") else None)
        if key not in self.engines:
            self.engines[key] = awg.engine_for(*key, excluded=self.reserved())
        engine = self.engines[key]
        if not engine.ready():
            if engine.port in self.reserved():
                raise awg.PortConflict()
            engine.start()
        require(engine.ready(), "awg_unavailable")
        return engine

    async def bootstrap(self, r):
        engine = self.engine(r)
        key = hashlib.sha256(("activation:" + engine.network).encode()).hexdigest()[:32]
        if key not in self.listeners:
            root = self.directory / "activation"
            der = ssl.PEM_cert_to_DER_cert(transit.generate(key, root))
            tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            tls.minimum_version = ssl.TLSVersion.TLSv1_3
            tls.load_cert_chain(str(root / key / "cert.pem"), str(root / key / "key.pem"))
            host = "127.0.0.1" if r.get("mirror_ip") else self.status()["ip"]
            async def incoming(reader, writer):
                try:
                    try:
                        message = {}
                        message = json.loads(await asyncio.wait_for(reader.readline(), 4))
                        require(set(message) - {"recover_id"} == {"id", "activation", "request_id", "name"})
                        async with self.lock:
                            current = self.route(message["id"])
                            require(current["issued"] and valid(current) and current["protocol"] in VERSIONS)
                            require(secrets.compare_digest(current["activation"], message["activation"]))
                            require(self.engine(current) is engine)
                            result = await self.execute(request_for_device(message))
                    except (TypeError, ValueError, InvalidTag, KeyError, Error, asyncio.TimeoutError, RuntimeError, OSError):
                        retry = isinstance(message, dict) and "recover_id" in message
                        result = {"error": "activation_retry" if retry else "activation_unavailable"}
                    writer.write(dump(result).encode() + b"\n")
                    await writer.drain()
                finally:
                    writer.close()

            listener = await asyncio.start_server(incoming, host, engine.port, ssl=tls, ssl_handshake_timeout=5,
                                                  limit=2048, backlog=16)
            self.listeners[key] = (listener, hashlib.sha256(der).hexdigest())
        return self.listeners[key][1]

    async def retire(self, r):
        if r["mode"] != "target" or not r.get("mirror_ip") or r["protocol"] not in VERSIONS or r.get("retired"):
            return True
        version, rid = VERSIONS[r["protocol"]], r["id"]
        engine = self.engines.get((version, rid))
        network = engine.network if engine else awg.pinned_network(version, rid)
        key = hashlib.sha256(("activation:" + network).encode()).hexdigest()[:32] if network else None
        if key in self.listeners:
            listener, _ = self.listeners.pop(key)
            listener.close()
            await listener.wait_closed()
        if engine:
            engine.stop()
        if key is not None:
            try:
                transit.remove(key, self.directory / "activation")
            except (OSError, ValueError):
                self.engine_errors[rid] = "identity_cleanup_failed"
                # Keep the slot assigned until its identity has been deleted.
                return False
        awg.retire(version, rid)
        self.engines.pop((version, rid), None)
        r["retired"] = True
        if self.engine_errors.get(rid) == "identity_cleanup_failed":
            self.engine_errors.pop(rid, None)
        with self.db:
            self.save(r)
        return True

    def take_slot(self, management=False):
        """Keep an exclusive lock for the whole lease, shared with native MIGA."""
        import fcntl
        folder = self.directory / "slots"
        folder.mkdir(mode=0o700, exist_ok=True)
        guard = os.open(folder, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            # The settings writer holds LOCK_EX through publication of the new limit.
            try:
                fcntl.flock(guard, fcntl.LOCK_SH | fcntl.LOCK_NB)
            except BlockingIOError:
                return None
            state = self.status()
            if state["paused"] and not management:
                return None
            for index in range(state["max_sessions"]):
                fd = os.open(str(index), os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600, dir_fd=guard)
                handle = os.fdopen(fd, "r+b")
                try:
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    return handle
                except BlockingIOError:
                    handle.close()
            return None
        finally:
            os.close(guard)

    def reserve_mirror(self, rid):
        try:
            r = self.route(rid, "mirror")
            if valid(r) and self.transport_allowed(r):
                return self.take_slot(r.get("management", False))
        except (Error,) + FAILURES:
            pass
        return None

    def mirror_name(self, rid, value):
        r = self.route(rid, "mirror")
        r["name"] = name(value)
        with self.db:
            self.save(r)

    async def admit(self, reader, writer):
        handle = link = pub = rid = None
        token = secrets.token_bytes(16)
        try:
            line = await asyncio.wait_for(reader.readline(), 2)
            proto, key = line.decode("ascii").strip().split()
            if proto == "awg" and re.fullmatch("[0-9a-f]{64}", key):
                public = base64.b64encode(bytes.fromhex(key)).decode()
                row = self.sql("SELECT route FROM access_devices WHERE public=? AND revoked=0", (public,)).fetchone()
                if not row or public in self.awg_leases:
                    return
                rid = row[0]
                r = self.route(rid)
                if not valid(r) or r["pending"] or not r["issued"] or r["protocol"] not in VERSIONS:
                    return
                if r["limit"] and self.awg_count(rid) >= r["limit"]:
                    return
                handle = self.take_slot()
                if handle is None:
                    return
                pub = public
                self.awg_leases[pub] = rid
                if r.get("mirror_ip"):
                    link = self.links.get(rid)
                    if not link:
                        return
            elif proto == "miga":
                # Native sessions already hold their local lock.
                link = next((x for x in self.links.values() if x.target and x.miga
                             and x.config.get("source_ip") == key), None)
                if not link:
                    return
            else:
                return
            if link and not await link.acquire(token, writer):
                return
            if pub:
                r = self.route(rid)
                if (not valid(r) or r["pending"] or self.status()["paused"] or reader.at_eof()
                        or not self.sql("SELECT 1 FROM access_devices WHERE public=? AND revoked=0",
                                        (pub,)).fetchone()):
                    return
            writer.write(b"1")
            await writer.drain()
            if pub and not reader.at_eof() and not writer.is_closing():
                self.confirmed.add(pub)
            await reader.read(1)
        except (Error, asyncio.TimeoutError) + FAILURES:
            pass
        finally:
            if link:
                link.release(token)
            if pub:
                self.confirmed.discard(pub)
                self.awg_leases.pop(pub, None)
                if rid in self.active and self.active[rid] is not None:
                    self.active[rid] = min(self.active[rid], self.confirmed_count(rid))
            if handle:
                handle.close()
            writer.close()

    def awg_count(self, rid):
        return sum(route == rid for route in self.awg_leases.values())

    def confirmed_count(self, rid):
        return sum(self.awg_leases.get(pub) == rid for pub in self.confirmed)

    def activity(self, rid):
        if time.monotonic() - self.sampled.get(rid, -float("inf")) >= 5:
            return None
        return self.active.get(rid)

    def publish_policy(self, status):
        external = len(self.awg_leases)
        routes = {}
        for link in self.links.values():
            state = link.stats()
            if not link.target:
                external += len(link.reserved)
            elif link.miga:
                routes[link.config["source_ip"]] = dict(paused=state["paused"] or not state["ready"],
                                                        capacity=state["capacity"])
        # Never promise the same free place to multiple links. Admission is on demand.
        self.capacity = {rid: len(link.reserved) for rid, link in self.links.items() if not link.target}
        state = dict(time=int(time.time()), routes=routes, external=external)
        path = self.directory / "access-policy.json"
        tmp = self.directory / "access-policy.json.new"
        tmp.write_text(dump(state))
        tmp.replace(path)

    def route_state(self, rid, mode):
        r = self.route(rid, mode)
        try:
            capacity = self.status()["max_sessions"]
        except (Error,) + FAILURES:
            capacity = 0
        return int(r["issued"]) | r["revoked"] << 1 | r["disabled"] << 2, capacity

    def contacted(self, rid):
        r = self.route(rid, "mirror")
        if not r.get("contacted"):
            r["contacted"] = True
            with self.db:
                self.save(r)

    def sync_state(self, rid, flags):
        r = self.route(rid, "mirror")
        if r["revoked"] or flags & 2:
            return
        issued, disabled = bool(flags & 1), int(bool(flags & 4))
        if (issued and not r["issued"]) or disabled != r["disabled"]:
            r.update(issued=issued or r["issued"], disabled=disabled)
            with self.db:
                self.save(r)

    def sync_mirror(self, rid, limit, end, revoked):
        r = self.route(rid, "mirror")
        if r["revoked"]:
            if revoked and r["pending"]:
                r["pending"] = 0
                with self.db:
                    self.save(r)
            return revoked
        if not revoked:
            self.transport_allowed(r)
            require(1 <= limit <= self.status()["max_sessions"], "mirror_limit")
        r.update(limit=quantity(limit), expires_at=end, revoked=int(revoked), issued=r['issued'] or not revoked)
        with self.db:
            self.save(r)
        return True

    def agreed_limit(self, r):
        # Zero follows the server default only after the mirror has accepted it.
        return r.get("effective_limit") or r["limit"] or self.status()["max_sessions"]

    async def link(self, r):
        rid, mode = r["id"], r["mode"]
        if rid not in self.links:
            setting = self.transport_state.setting(rid)
            managed = bool(r.get("transport_managed"))
            require(managed or setting["mode"] in ("tls", "auto"), "transport_unavailable")
            closing = bool(r["revoked"] or r.get("retired") or
                           (mode == "mirror" and r["expires_at"] and r["expires_at"] <= time.time()))
            c = dict(route_id=rid, protocol=r["protocol"], target_ip=r["target_ip"],
                     target_port=r["target_port"], expires_at=r["expires_at"], control_only=closing,
                     limit=self.agreed_limit(r), runtime=str(self.runtime))
            if mode == "mirror":
                c.update(entry_ip=r["entry_ip"], entry_port=r["entry_port"])
            else:
                c["source_ip"] = r["source_ip"]
                c["mirror_ip"] = r["mirror_ip"]
                if r["protocol"] in VERSIONS and not closing:
                    port = self.engine(r).port
                    c["ports"] = [[port, port]]
            c = transit.install(mode, c, pem(r["peer"]), self.root)
            controller = RouteTransport(rid, self.boot, setting["mode"], setting["revision"],
                                        generation=setting["generation"])
            previous = self.transports.get(rid)
            if previous:
                previous.fence("link_replaced")
            self.transports[rid] = controller
            c["transport"] = controller
            c["transport_state"] = self.transport_state
            c["transport_policy"] = lambda: self.transport_policy(rid, mode)
            c["transport_control"] = lambda: self.transport_control(rid, mode)
            c["transport_local_state"] = lambda: self.transport_local_state(rid, mode)
            c["transport_sync_state"] = lambda rev, flags, limit, end: self.transport_sync_state(
                    rid, rev, flags, limit, end)
            c["transport_managed"] = managed
            if not managed and self.upgrade_profile(r):
                c["transport_upgrade"] = lambda action, payload: self.receive_upgrade(rid, action, payload)
            c["authorize"] = lambda: not closing and self.transport_allowed(self.route(rid, mode))
            c["status"] = self.status
            c["state"] = lambda: self.route_state(rid, mode)
            c["sync_state"] = lambda flags: None if managed else self.sync_state(rid, flags)
            c["disabled"] = bool(r["disabled"]) if mode == "target" else False
            c["active"] = lambda: self.activity(rid)
            if mode == "target":
                c["shared"] = lambda: not self.route(rid)["limit"]
            c["management"] = r.get("management", False) if mode == "mirror" else r["role"] == "admin"
            if mode == "mirror":
                c["contacted"] = lambda: self.contacted(rid)
                c["capacity"] = lambda: len(self.links[rid].reserved) if rid in self.links else 0
                c["reserve"] = lambda: self.reserve_mirror(rid)
                c["rename"] = lambda value: self.mirror_name(rid, value)
            c["update"] = lambda n, end, revoked: self.sync_mirror(rid, n, end, revoked)
            if managed:
                runtime, profile = self.configured_transport(r, config=c)
                require(profile and setting["mode"] in profile["modes"], "transport_profile_unavailable")
                self.links[rid] = await runtime.start(c, mode, profile)
            else:
                self.links[rid] = await transit.serve(c, mode)
        if mode == "target":
            self.links[rid].config["name"] = r["name"]
        return self.links[rid]

    def preflight(self, p):
        require(set(p) <= {"protocol", "limit", "mirror_ip", "transit"})
        status = self.status()
        require(not status["paused"], "vpn_paused")
        protocol = p["protocol"]
        require(protocol in ("miga", *VERSIONS), "unsupported_protocol")
        relaying = p.get("transit", False)
        pinned = "mirror_ip" in p
        require(type(relaying) is bool and not (pinned and relaying))
        limit = quantity(p["limit"]) or status["max_sessions"]
        require(limit <= status["max_sessions"], "mirror_limit" if relaying else "invalid_limit")
        if pinned:
            require(str(address(p["mirror_ip"])) != status["ip"], "route_cycle")
        if relaying or pinned:
            self.port()
        if not relaying and protocol in VERSIONS:
            version = VERSIONS[protocol]
            engine = self.engines.get((version, None))
            if pinned or not engine or not engine.ready():
                awg.preflight(version, pinned, self.reserved())
        if pinned or relaying or protocol in VERSIONS:
            try:
                transit.self_test()
            except (OSError, ValueError, RuntimeError) as exc:
                raise Error("certificate_invalid") from exc
        return dict(ok=True, effective_limit=limit, server_time=int(time.time()),
                    max_sessions=status["max_sessions"])

    def prepare(self, rid, actor, p, status, *, transport_mode=None):
        require(set(p) <= {"name", "protocol", "limit", "expires_at", "role", "mirror_ip"})
        if self.sql("SELECT 1 FROM access_routes WHERE id=?", (rid,)).fetchone():
            r = self.route(rid)
            require(r["actor"] == actor and valid(r), "client_revoked")
            if transport_mode is not None:
                require(self.transport_state.setting(rid)["mode"] == transport_mode, "request_conflict")
            return r
        r = self.new(rid, "target", actor, p)
        r.update(name=name(p["name"]), role=p.get("role", "user"), target_ip=status["ip"])
        require(r["role"] == "user" or r["role"] == "admin" and r["protocol"] == "miga", "invalid_role")
        if "mirror_ip" in p:
            r["effective_limit"] = r["limit"] or status["max_sessions"]
            require(r["effective_limit"] <= status["max_sessions"], "invalid_limit")
            mirror = str(address(p["mirror_ip"]))
            require(mirror != status["ip"], "route_cycle")
            used = {json.loads(row[0]).get("source_ip") for row in self.sql(
                "SELECT data FROM access_routes WHERE revoked=0 OR pending=1")}
            used.update(link.config.get("source_ip") for link in self.links.values())
            source = next((str(ip) for ip in ipaddress.IPv4Network("127.37.0.0/16").hosts()
                           if str(ip) not in used), None)
            require(source, "route_limit")
            port = self.port()
            r.update(mirror_ip=mirror, source_ip=source, local_port=port, target_port=port)
        if transport_mode is not None:
            r["transport_draft"] = True
            _, profile = self.configured_transport(r, draft=True)
            require(transport_mode in ("auto", "tls") or profile and transport_mode in profile["modes"],
                    "transport_unavailable")
        with self.db:
            self.save(r)
            if transport_mode is not None:
                self.transport_state.set_initial(rid, transport_mode)
        return r

    def mirror_offer(self, r, status):
        rid = r["id"]
        cert = certificate(rid, self.root)
        check_peer(rid, cert)
        return dict(route_id=rid, target_ip=r["target_ip"], target_port=r["target_port"],
                    protocol=r["protocol"], limit=r.get("effective_limit") or r["limit"] or status["max_sessions"],
                    expires_at=r["expires_at"], cert=cert, management=r["role"] == "admin")

    async def reserve(self, actor, p, status, *, transport_mode=None, transport_managed=False):
        require(set(p) - {"management"} == {"route_id", "target_ip", "target_port", "protocol", "limit", "expires_at", "cert"})
        require(type(p.get("management", False)) is bool)
        rid = identifier(p["route_id"])
        check_peer(rid, p["cert"])
        require(str(address(p["target_ip"])) != status["ip"], "route_cycle")
        require(type(p["target_port"]) is int and p["target_port"] in PORTS)
        if self.sql("SELECT 1 FROM access_routes WHERE id=?", (rid,)).fetchone():
            r = self.route(rid, "mirror")
            require(r["actor"] == actor and r["offer"] == p and valid(r), "request_conflict")
            if transport_mode is not None:
                require(self.transport_state.setting(rid)["mode"] == transport_mode, "request_conflict")
                require(bool(r.get("transport_managed")) == transport_managed, "request_conflict")
            else:
                require(not r.get("transport_managed"), "transport_version_required")
        else:
            r = self.new(rid, "mirror", actor, p)
            require(1 <= r["limit"] <= status["max_sessions"], "mirror_limit")
            port = self.port()
            r.update(contacted=False, target_ip=p["target_ip"], target_port=p["target_port"], peer=p["cert"], offer=p, management=p.get("management", False),
                     entry_ip=status["ip"], entry_port=port, local_port=port, receipt=secrets.token_hex(32))
            if transport_managed:
                _, profile = self.configured_transport(r, draft=True)
                require(profile and transport_mode in profile["modes"], "transport_profile_unavailable")
                r["transport_managed"] = True
            with self.db:
                self.save(r)
                if transport_mode is not None:
                    self.transport_state.set_initial(rid, transport_mode)
        try:
            await self.link(r)
            result = dict(route_id=rid, entry_ip=r["entry_ip"], entry_port=r["entry_port"],
                          cert=certificate(rid, self.root))
        except (Error,) + FAILURES:
            if transport_mode is None and not r["issued"]:
                await self.abort_setup(r)
            raise
        if r.get("receipt"):
            result["cleanup_hash"] = hashlib.sha256(bytes.fromhex(r["receipt"])).hexdigest()
        return result

    def bind_mirror(self, actor, p):
        require(set(p) - {"cleanup_hash"} == {"route_id", "entry_ip", "entry_port", "cert"})
        if "cleanup_hash" in p:
            require(re.fullmatch("[0-9a-f]{64}", p["cleanup_hash"]))
        r = self.route(p["route_id"])
        require(r["actor"] == actor and valid(r), "permission_denied")
        require(p["entry_ip"] == r.get("mirror_ip") and type(p["entry_port"]) is int and p["entry_port"] in PORTS)
        require("peer" not in r or (r["peer"], r["entry_port"]) == (p["cert"], p["entry_port"]), "request_conflict")
        require("cleanup_hash" not in r or r["cleanup_hash"] == p.get("cleanup_hash"), "request_conflict")
        r.update(peer=p["cert"], entry_port=p["entry_port"], cleanup_hash=p.get("cleanup_hash"))
        return r

    async def commit(self, actor, p, request):
        r = self.bind_mirror(actor, p)
        require(not r.get("transport_draft") and not r.get("transport_issue"), "transport_version_required")
        with self.db:
            self.save(r)
        try:
            check_peer(r["id"], p["cert"])
            link = await self.link(r)
            require(await link.check() and not link.peer_revoked, "mirror_unavailable")
            if link.recovery and not r["issued"]:
                require(link.peer_limit and link.config["limit"] <= link.peer_limit, "mirror_limit")
            result = await self.issue(r, request)
        except (Error,) + FAILURES:
            if not self.route(r["id"])["issued"]:
                await self.abort_setup(r)
            raise
        if link.recovery:
            link.report_state()
            for _ in range(40):
                if link.peer_issued or not link.writer:
                    break
                await asyncio.sleep(.05)
            require(link.writer and link.peer_issued and not link.peer_revoked, "mirror_unavailable")
        return result

    async def abort_setup(self, r):
        r.update(revoked=1, pending=int(bool(r.get("peer") and r["mode"] == "target")))
        with self.db:
            self.save(r)
        if r["pending"]:
            await self.retire(r)
            await self.propagate(r)
        if not r["pending"]:
            await self.finish_legacy_cleanup(r)

    def result_cipher(self):
        identity = (self.directory / "identity").read_bytes()
        require(len(identity) == 96, "identity_unavailable")
        return AESGCM(hashlib.sha256(b"miga/issue-result/1" + identity).digest())

    async def issue(self, r, request):
        self.authorize(r["actor"])
        status = self.status()
        rid = r["id"]
        require(valid(r) and not status["paused"], "access_unavailable")
        host = r.get("mirror_ip", status["ip"])
        if r["protocol"] in VERSIONS:
            pin = await self.bootstrap(r)
        if r["issued"] and r.get("issued_result"):
            require(not r["pending"], "access_update_pending")
            if r["protocol"] == "miga":
                current = self.client(r)
                require(current and current["id"].hex() == r["client"] and valid(current), "client_revoked")
            else:
                require(pin == r["certificate_sha256"], "certificate_invalid")
            sealed = bytes.fromhex(r["issued_result"])
            invitation = self.result_cipher().decrypt(sealed[:12], sealed[12:], rid.encode()).decode()
            return dict(id=rid, invitation=invitation, versioned_invitation=invitation)
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            if r["protocol"] == "miga":
                first, last = status["control_ports"]
                admin = r["role"] == "admin"
                require(not admin or first + 2 <= last, "admin_claim_required")
                if not r["issued"]:
                    client = (b"MIGA16" + secrets.token_bytes(10)) if admin else secrets.token_bytes(16)
                    r["client"] = client.hex()
                    ingress = int(address(r["source_ip"])) if r.get("mirror_ip") else 0
                    self.sql("""INSERT INTO clients(id,name,max_connections,role,expires_at,pending_claim,secret,ingress,route_secret)
                                VALUES(?,?,?,'user',?,?,randomblob(32),?,?)""",
                             (client, r["name"], r["limit"], r["expires_at"], int(admin), ingress,
                              secrets.token_bytes(32) if ingress else None))
                row = self.sql("SELECT * FROM clients WHERE id=?", (bytes.fromhex(r["client"]),)).fetchone()
                require(row and valid(row), "client_revoked")
                with (self.directory / "identity").open("rb") as handle:
                    handle.seek(32)
                    keys = handle.read()
                require(len(keys) == 64, "identity_unavailable")
                payload = dict(v=2, host=host, ports=[first, last], server_key=encode(keys[:32]),
                               server_secret=encode(keys[32:]), client_id=encode(row["id"]),
                               client_secret=encode(row["route_secret"] or row["secret"]),
                               protocol="2.1" if first + 2 <= last else "2.0")
                normal = "miga2:" + encode(dump(payload).encode())
                body = dict(protocol="miga", invitation=normal, mirror_port=r.get("entry_port", 0))
            else:
                engine = self.engine(r)
                r.setdefault("activation", secrets.token_urlsafe(32))
                r["certificate_sha256"] = pin
                body = dict(protocol=r["protocol"], id=rid, host=host, port=r.get("entry_port", engine.port),
                            pinned=bool(r.get("mirror_ip")), activation=r["activation"], certificate_sha256=pin)
            invitation = (normal if r["protocol"] == "miga" and not r.get("mirror_ip")
                          else "miga37:" + encode(dump(body).encode()))
            nonce = secrets.token_bytes(12)
            r["issued_result"] = (nonce + self.result_cipher().encrypt(
                nonce, invitation.encode(), rid.encode())).hex()
            r.update(issued=True, issue_request=request)
            self.save(r)
        return dict(id=rid, invitation=invitation, versioned_invitation=invitation)


    async def device(self, op, request, p, actor, maximum, recovery=None):
        extended = "initiator" in p
        if extended:
            require(op in ("router", "reissue"))
            identifier(p["initiator"])
        require(set(p) - {"initiator"} == ({"id", "device_id"} if op == "reissue" else {"id", "name"}))
        r = self.route(p["id"])
        require(r["protocol"] in VERSIONS and r["issued"] and valid(r) and not r["pending"], "access_unavailable")
        status = self.status()
        require(not status["paused"], "vpn_paused")
        if r.get("mirror_ip"):
            link = await self.link(r)
            require(await link.check() and not link.stats()["paused"], "mirror_unavailable")
            status = self.status()
            require(not status["paused"], "vpn_paused")
        self.authorize(actor)
        require(valid(r), "client_revoked")
        self.retire_expired_devices()
        require(r.get("mirror_ip") or r["target_ip"] == status["ip"], "access_unavailable")
        engine = self.engine(r)
        old = None
        if op == "reissue":
            old = self.sql("SELECT * FROM access_devices WHERE id=? AND route=? AND revoked=0",
                           (identifier(p["device_id"]), r["id"])).fetchone()
            require(old, "device_revoked")
            require(old["kind"] == "router", "router_required")
        # Offline keys are bounded by the address pool, not the session quota.
        used = {row[0] for row in self.sql("SELECT address FROM access_devices WHERE revoked=0")}
        network = ipaddress.IPv4Network(engine.network)
        ip = next((str(ip) for ip in network.hosts() if ip != network[1] and str(ip) not in used), None)
        require(ip, "address_unavailable")
        peer = awg.new_peer(ip)
        config = engine.config(peer, r.get("mirror_ip", status["ip"]), r.get("entry_port", engine.port))
        did = secrets.token_hex(16)
        result = dict(device_id=did, config=config)
        if extended:
            result.update(id=r["id"], address=ip, **self.endpoint(r))
        require(len(dump(result).encode()) <= maximum, "response_too_large")
        device_name = old["name"] if old else name(p["name"])
        kind = old["kind"] if old else op
        # Only public state survives a lost reply. A reissue is always explicit.
        applying = False
        try:
            with self.db:
                self.authorize(actor)
                if old:
                    self.sql("UPDATE access_devices SET revoked=1 WHERE id=?", (old["id"],))
                self.sql("INSERT INTO access_devices(id,route,name,kind,public,address,issued_by) VALUES(?,?,?,?,?,?,?)",
                         (did, r["id"], device_name, kind, peer["public_key"], ip, request))
                if recovery:
                    # A repeated activation can recover only its own result. The
                    # client retains the random encryption key, never the server.
                    nonce = secrets.token_bytes(12)
                    body = dump(dict(device_id=did, config=config)).encode()
                    ciphertext = recovery.encrypt(nonce, body, request.encode())
                    self.sql("UPDATE access_ops SET result=? WHERE request=?",
                             (dump(dict(sealed=(nonce + ciphertext).hex())), request))
                applying = True
                engine.add(peer)
                require(valid(r), "client_revoked")
                self.authorize(actor)
                if old:
                    engine.remove(old["public"])
        except Exception:
            # An SQLite commit can fail after the engine accepted the change.
            # Restore only this peer; reconciliation can retry against the DB.
            if applying:
                try:
                    engine.remove(peer["public_key"])
                finally:
                    if old and old["public"] not in engine.stats():
                        engine.restore(dict(public_key=old["public"], address=old["address"]))
            raise
        return result

    def sample(self, r, stats):
        now = int(time.time())
        count = 0
        for d in self.sql("SELECT * FROM access_devices WHERE route=? AND revoked=0", (r["id"],)).fetchall():
            pub = d["public"]
            if pub not in stats:
                continue
            count += int(pub in self.confirmed and self.awg_leases.get(pub) == r["id"])
            s = stats[pub]
            current = (s["rx_bytes"], s["tx_bytes"])
            prev = self.counters.get(pub, (0, 0))
            delta = [n - p if n >= p else n for n, p in zip(current, prev)]
            self.counters[pub] = current
            seen = max(d["last_seen"], s["last_handshake"], now if delta[0] else 0)
            if seen != d["last_seen"] or sum(delta):
                with self.db:
                    self.sql("UPDATE access_devices SET rx=rx+?,tx=tx+?,last_seen=? WHERE id=?",
                             (*delta, seen, d["id"]))
        rid = r["id"]
        self.active[rid] = count
        self.sampled[rid] = time.monotonic()

    async def cleanup(self, rid):
        task = self.transport_changes.get(rid)
        if task:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
        self.transport_errors.pop(rid, None)
        self.transport_retry.pop(rid, None)
        controller = self.transports.pop(rid, None)
        if controller:
            controller.deny("route_removed", revoked=True)
        if rid in self.links:
            await self.links.pop(rid).close()
        try:
            transit.remove(rid, self.root)
        except (ValueError, OSError):
            self.engine_errors[rid] = "identity_cleanup_failed"
            return False
        return True

    async def finish_legacy_cleanup(self, r):
        if not await self.retire(r) or r["pending"]:
            return False
        if not await self.cleanup(r["id"]):
            return False
        r["cleanup_pending"] = False
        if self.engine_errors.get(r["id"]) == "identity_cleanup_failed":
            self.engine_errors.pop(r["id"], None)
        with self.db:
            self.save(r)
        return True

    def retire_expired_devices(self):
        # Keep usage history but never re-admit keys after their route has expired.
        # A temporary pause or disable must preserve the device and its address.
        with self.db:
            self.sql("""UPDATE access_devices SET revoked=1
                        WHERE revoked=0 AND route IN
                        (SELECT id FROM access_routes WHERE revoked=1
                         OR (expires_at>0 AND expires_at<=?))""", (int(time.time()),))

    async def sync_capacity(self, r, link, limit):
        # A change to the global default must not suspend a working route.
        rid = r["id"]
        try:
            ok = await link.update(limit, r["expires_at"], False)
            async with self.lock:
                current = self.route(rid)
                if (self.links.get(rid) is not link or current["revision"] != r["revision"]
                        or current["revoked"] or current["pending"]):
                    return
                if ok:
                    current["effective_limit"] = limit
                    with self.db:
                        self.save(current)
                    self.engine_errors.pop(rid, None)
                elif link.policy_denied:
                    self.engine_errors[rid] = "mirror_limit"
        except (Error,) + FAILURES:
            pass
        finally:
            self.deliveries.pop(rid, None)

    async def deliver(self, r, link):
        # Background retries wait for an ACK without holding the RPC lock.
        rid = r["id"]
        try:
            queued = r.get("queued_expiry") if not r["revoked"] else None
            end = queued["expiry"] if queued else r["expires_at"]
            ok = await link.update(self.agreed_limit(r), end, bool(r["revoked"]))
            async with self.lock:
                current = self.route(rid)
                if (self.links.get(rid) is not link or not current["pending"]
                        or current["revision"] != r["revision"] or current["revoked"] != r["revoked"]):
                    return
                if queued:
                    if ok or link.policy_denied:
                        current["pending"] = 0
                        current["proposal"] = current.pop("queued_expiry")
                        self.resolve_proposal(current, link, ok)
                        if not ok:
                            self.engine_errors[rid] = "mirror_limit"
                    return
                if ok:
                    current["pending"] = 0
                    with self.db:
                        self.save(current)
                if current["revoked"]:
                    await self.links.pop(rid).close()
        except (Error,) + FAILURES:
            pass
        finally:
            self.deliveries.pop(rid, None)

    @staticmethod
    def legacy_transport(link):
        return bool(link and link.legacy_authenticated() and not link.stats()["paused"])

    def issuance_transport(self, r, link):
        if not link or link.peer_revoked:
            return False
        return link.prepare_issue() if r.get("transport_managed") else self.legacy_transport(link)

    async def advance_transport_issue(self, r, link):
        if not valid(r) or not self.issuance_transport(r, link):
            return r
        if not r["issued"]:
            if link.recovery and (not link.peer_limit or link.config["limit"] > link.peer_limit):
                return r
            await self.issue(r, r["transport_issue"])
            r = self.route(r["id"])
            link.report_state()
        if not r.get("transport_peer_issued") and link.peer_issued:
            r["transport_peer_issued"] = True
            with self.db:
                self.save(r)
        return r

    def schedule_transport_change(self, r, link, receipt=None):
        rid = r["id"]
        receipt = receipt or self.transport_state.pending_mode(rid)
        if not link or not receipt or rid in self.transport_changes or not valid(r) or r["pending"]:
            return
        attempt = (receipt["request"], bool(receipt["cancel_requested"]))
        last_request, retry_at, delay = self.transport_retry.get(rid, (None, 0, 0))
        if last_request == attempt and time.monotonic() < retry_at:
            return
        delay = min(30, 2 * delay) if last_request == attempt and delay else 1
        self.transport_retry[rid] = attempt, time.monotonic() + delay, delay
        self.transport_changes[rid] = asyncio.create_task(self.drive_transport_change(link, receipt))

    async def drive_transport_change(self, link, receipt):
        rid, request = receipt["route"], receipt["request"]
        try:
            if receipt["cancel_requested"]:
                await link.cancel_transport(request)
            else:
                self.authorize(receipt["actor"])
                await link.change_transport(request, receipt["actor"], receipt["base_revision"], receipt["mode"])
            current = self.transport_state.mode_request(request)
            if current and current["phase"] == "cancelled" and not receipt["cancel_requested"]:
                await link.cancel_transport(request)
            if current and current["phase"] in ("peer_committed", "cancelled"):
                self.transport_errors.pop(rid, None)
                self.transport_retry.pop(rid, None)
        except (Error, TransportConflict, asyncio.TimeoutError) + FAILURES as exc:
            reason = str(exc)
            self.transport_errors[rid] = reason if reason in {
                "transport_revision_conflict", "transport_change_pending", "transport_profile_unavailable",
                "transport_compatibility_unknown", "transport_unavailable", "permission_denied",
            } else "transport_change_pending"
        finally:
            self.transport_changes.pop(rid, None)

    def schedule_legacy_upgrade(self, r, link):
        upgrade = r.get("transport_upgrade")
        if (not upgrade or r.get("transport_managed") or r["id"] in self.transport_changes
                or not valid(r) or r["pending"] or upgrade["phase"] not in ("prepared", "decided")
                or (r["mode"] == "mirror" and upgrade["phase"] != "decided")):
            return
        rid = r["id"]
        request = upgrade["snapshot"]["request"]
        previous, retry_at, delay = self.transport_retry.get(rid, (None, 0, 0))
        if previous == request and time.monotonic() < retry_at:
            return
        delay = min(5, delay * 2) if previous == request and delay else .25
        self.transport_retry[rid] = request, time.monotonic() + delay, delay
        self.transport_changes[rid] = asyncio.create_task(self.drive_legacy_upgrade(r, link))

    async def drive_legacy_upgrade(self, route, link):
        rid, role = route["id"], route["mode"]
        upgrade = route["transport_upgrade"]
        snapshot = upgrade["snapshot"]
        try:
            if role == "target":
                actor = upgrade["actor"]
                self.authorize(actor)
                if upgrade["phase"] == "prepared":
                    if not await link.ask_upgrade("prepare", snapshot):
                        self.transport_errors[rid] = "transport_peer_not_prepared"
                        return
                    async with self.lock:
                        self.authorize(actor)
                        current = self.route(rid, role)
                        if (not valid(current) or current["pending"] or current.get("transport_upgrade") != upgrade
                                or self.upgrade_snapshot(current, snapshot["request"]) != snapshot):
                            return
                        upgrade = dict(upgrade, phase="decided", updated=time.time())
                        current["transport_upgrade"] = upgrade
                        with self.db:
                            self.save(current)
                if not await link.ask_upgrade("commit", snapshot):
                    self.transport_errors[rid] = "transport_peer_ack_pending"
                    return
            elif not await link.probe_managed_peer():
                return
            async with self.lock:
                current = self.route(rid, role)
                if (self.links.get(rid) is not link or not valid(current) or current["pending"]
                        or current.get("transport_upgrade") != upgrade or not self.upgrade_profile(current, snapshot["mode"])
                        or self.status()["paused"]):
                    return
                if role == "target":
                    self.authorize(actor)
                    if self.upgrade_snapshot(current, snapshot["request"]) != snapshot:
                        return
                elif (current["limit"], current["expires_at"]) != (snapshot["limit"], snapshot["expiry"]):
                    return
                current.update(transport_managed=True, revision=snapshot["policy"],
                               transport_upgrade=dict(upgrade, phase="applied", updated=time.time()))
                with self.db:
                    self.transport_state.promote_legacy(rid, snapshot["mode"], snapshot["revision"])
                    self.save(current)
                await self.links.pop(rid).close()
                self.transport_errors.pop(rid, None)
                self.transport_retry.pop(rid, None)
        except (Error, TransportConflict, asyncio.TimeoutError) + FAILURES:
            self.transport_errors[rid] = "legacy_upgrade_pending"
        finally:
            self.transport_changes.pop(rid, None)

    async def reconcile(self, foreground=None):
        while self.interrupted:
            item = self.interrupted.pop()
            r = self.route(item["id"], item["mode"])
            # Migrate old rows and recover any proof before removing their files.
            save_recovery = "delete_revision" not in r and "cleanup_pending" not in r
            if not r.get("proof"):
                self.record_proof(r)
                if r.get("proof"):
                    save_recovery = True
            if save_recovery:
                with self.db:
                    self.save(r)
        self.retire_expired_devices()
        try:
            status = self.status()
        except (Error, OSError, ValueError):
            status = {"paused": True}
        expected, routes = {}, []
        retirement_failed = set()
        for item in self.sql("SELECT id,mode FROM access_routes WHERE revoked=0 OR pending=1").fetchall():
            r = self.route(item["id"], item["mode"])
            rid = r["id"]
            link = self.links.get(rid)
            if (r["mode"] == "mirror" and r.get("contacted") is False and not r["issued"]
                    and not r["pending"] and time.time() - r["created"] > 900):
                await self.abort_setup(r)
                continue
            if r["mode"] == "target" and not r["revoked"]:
                if link and link.peer_revoked:
                    with self.db:
                        r = self.apply_change("revoke", dict(id=rid, revision=r["revision"]),
                                              "owner", secrets.token_hex(16))
                elif not r["issued"] and time.time() - r["created"] > 900:
                    await self.abort_setup(r)
                    continue
                elif (link and link.writer and r["issued"] and not r["pending"]
                      and status.get("max_sessions") and rid not in self.deliveries):
                    if r.get("proposal"):
                        try:
                            self.resolve_proposal(r, link)
                        except (Error,) + FAILURES:
                            self.engine_errors[rid] = "access_update_pending"
                        r = self.route(rid)
                    if (not r["limit"] and not r.get("proposal") and link.remote_limit
                            and link.config["limit"] != status["max_sessions"]):
                        desired = status["max_sessions"]
                        if not link.recovery:
                            self.engine_errors[rid] = "mirror_update_required"
                        elif link.peer_limit and desired > link.peer_limit:
                            self.engine_errors[rid] = "mirror_limit"
                        elif link.peer_limit:
                            if r.get("transport_managed"):
                                r.update(effective_limit=desired, pending=1, revision=r["revision"] + 1)
                                with self.db:
                                    self.save(r)
                            else:
                                self.deliveries[rid] = asyncio.create_task(self.sync_capacity(r, link, desired))
            if r["mode"] == "target" and r["protocol"] == "miga" and r["issued"]:
                row = self.client(r)
                if not row and not r["revoked"]:
                    r.update(revoked=1, pending=int(bool(r.get("peer"))))
                    with self.db:
                        self.save(r)
            expired = r["expires_at"] and r["expires_at"] <= time.time()
            if expired or r["revoked"]:
                if "delete_revision" not in r:
                    try:
                        if not await self.retire(r):
                            retirement_failed.add(rid)
                    except (Error,) + FAILURES:
                        retirement_failed.add(rid)
                        self.engine_errors[rid] = "identity_cleanup_failed"
                if expired and not r["revoked"] and r["mode"] == "mirror" and link and link.entry:
                    # Keep the outgoing authenticated control channel for a delayed extension.
                    await self.links.pop(rid).close()
                    link = None
            if r["pending"] and r.get("peer"):
                if r["mode"] == "target":
                    foreground_ready = not r.get("transport_managed") or bool(link and link.writer)
                    if (rid == foreground and rid not in self.deliveries and not r.get("queued_expiry")
                            and foreground_ready):
                        await self.propagate(r)
                    elif rid not in self.deliveries:
                        try:
                            link = await self.link(r)
                            if r["revoked"]:
                                link.config["control_only"] = True
                                link._clear()
                            if link.writer:
                                self.deliveries[rid] = asyncio.create_task(self.deliver(r, link))
                        except (Error,) + FAILURES:
                            self.engine_errors[rid] = "access_unavailable"
                elif r["revoked"]:
                    try:
                        await self.link(r)
                    except (Error,) + FAILURES:
                        self.engine_errors[rid] = "certificate_invalid"
            if r["revoked"]:
                continue
            if expired and r["mode"] == "target":
                continue
            if r.get("peer"):
                try:
                    if (link and r["mode"] == "mirror" and link.config.get("control_only")
                            and not expired and not link.revoked):
                        await self.links.pop(rid).close()
                    link = await self.link(r)
                    if r["mode"] == "target":
                        link.config["disabled"] = bool(r["disabled"])
                        if r["disabled"]:
                            link._clear()
                            link._drop_slots()
                            link.report_state()
                            continue
                        if r.get("transport_issue") and not r.get("transport_peer_issued"):
                            try:
                                r = await self.advance_transport_issue(r, link)
                            except (Error,) + FAILURES:
                                self.engine_errors[rid] = "transport_issue_pending"
                        if r.get("transport_managed") and self.transport_issued(r):
                            upgrade = r.get("transport_upgrade")
                            if upgrade and not upgrade.get("confirmed") and link.stats()["ready"]:
                                upgrade.update(confirmed=True, updated=time.time())
                                with self.db:
                                    self.save(r)
                            self.schedule_transport_change(r, link)
                    if not r.get("transport_managed"):
                        self.schedule_legacy_upgrade(r, link)
                    if (r["mode"] == "mirror" and not r["issued"] and link.writer
                            and not link.recovery and link.stats()["ready"]):
                        r["issued"] = True
                        with self.db:
                            self.save(r)
                except (Error,) + FAILURES:
                    continue
            if (r["mode"] == "target" and not r["disabled"] and r["issued"] and r["protocol"] in VERSIONS
                    and not status["paused"] and (not r["pending"] or r.get("queued_expiry"))):
                try:
                    pin = await self.bootstrap(r)
                    if "certificate_sha256" not in r:
                        r["certificate_sha256"] = pin
                        with self.db:
                            self.save(r)
                    engine = self.engine(r)
                    self.engine_errors.pop(rid, None)
                except (Error,) + FAILURES as exc:
                    self.engine_errors[rid] = "port_in_use" if isinstance(exc, awg.PortConflict) else "awg_unavailable"
                    continue
                expected.setdefault(engine, {}).update(
                    (row["public"], row["address"]) for row in
                    self.sql("SELECT public,address FROM access_devices WHERE route=? AND revoked=0", (rid,)))
                routes.append((r, engine))
        for rid in list(self.links):
            state = self.sql("SELECT * FROM access_routes WHERE id=?", (rid,)).fetchone()
            if (not state["pending"] and not state["revoked"] and state["mode"] == "target" and
                    state["expires_at"] and state["expires_at"] <= time.time()):
                await self.links.pop(rid).close()
        snapshots = {}
        for engine in self.engines.values():
            if not engine.ready():
                continue
            peers = expected.get(engine, {})
            try:
                stats = engine.stats()
            except FAILURES:
                # Without a verified peer set we cannot enforce revocation.
                # Restart this engine on the next reconciliation only.
                engine.stop()
                continue
            for pub in stats.keys() - peers.keys():
                engine.remove(pub)
                self.counters.pop(pub, None)
            for pub in peers.keys() - stats.keys():
                engine.restore(dict(public_key=pub, address=peers[pub]))
            snapshots[engine] = stats
        self.active.clear()
        self.sampled.clear()
        for r, engine in routes:
            if engine in snapshots:
                self.sample(r, snapshots[engine])
        for row in self.sql("SELECT id,mode FROM access_routes WHERE revoked=1 AND pending=0 "
                            "AND json_extract(data,'$.delete_revision') IS NULL "
                            "AND json_extract(data,'$.cleanup_pending')=1").fetchall():
            if row["id"] not in retirement_failed:
                try:
                    await self.finish_legacy_cleanup(self.route(row["id"], row["mode"]))
                except (Error,) + FAILURES:
                    self.engine_errors[row["id"]] = "identity_cleanup_failed"
        for row in self.sql("SELECT id,mode FROM access_routes WHERE revoked=1 "
                            "AND json_extract(data,'$.delete_revision') IS NOT NULL "
                            "AND (json_extract(data,'$.delete_closed') IS NULL OR "
                            "(pending=0 AND json_extract(data,'$.delete_cleaned') IS NULL))").fetchall():
            try:
                await self.finish_delete(self.route(row["id"], row["mode"]))
            except (Error,) + FAILURES:
                self.engine_errors[row["id"]] = "identity_cleanup_failed"
        self.publish_policy(status)

    def delete_supported(self):
        return self.sql("SELECT 1 FROM sqlite_master WHERE name='deleted_clients' AND type='table'").fetchone() is not None

    async def finish_delete(self, r):
        rid = r["id"]
        if r.get("client"):
            original = bytes.fromhex(r["client"])
            if self.sql("""SELECT 1 FROM clients c JOIN deleted_clients d ON c.id=d.client
                            WHERE (c.id=? OR c.claimed_from=?) AND d.complete=0""",
                        (original, original)).fetchone():
                return
        engine_cleaned = True
        if r["protocol"] in VERSIONS and r["mode"] == "target":
            engine_cleaned = await self.retire(r)
            engine = self.engines.get((VERSIONS[r["protocol"]], None)) if not r.get("mirror_ip") else None
            if engine and engine.ready():
                peers = engine.stats()
                if any(row[0] in peers for row in self.sql("SELECT public FROM access_devices WHERE route=?", (rid,))):
                    return
        r["delete_closed"] = True
        if not r["pending"]:
            if await self.cleanup(rid) and engine_cleaned:
                r["delete_cleaned"] = True
                r.pop("cleanup_pending", None)
        with self.db:
            self.save(r)

    def delete_state(self, r):
        if not r["revoked"] or "delete_revision" not in r:
            state = "existing"
        elif not r.get("delete_closed"):
            state = "closing"
        elif r["pending"] or not r.get("delete_cleaned"):
            state = "blocked"
        else:
            state = "removed"
        return dict(state=state, revision=r.get("delete_revision", r["revision"]))

    async def delete_route(self, p, actor):
        require(set(p) == {"id", "revision"} and type(p["revision"]) is int)
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            self.authorize(actor)
            row = self.sql("SELECT mode FROM access_routes WHERE id=?", (identifier(p["id"]),)).fetchone()
            require(row, "access_not_found")
            r = self.route(p["id"], row["mode"])
            require(p["revision"] in (r["revision"], r.get("delete_revision")), "revision_conflict")
            if "delete_revision" not in r:
                if r.get("client"):
                    original = bytes.fromhex(r["client"])
                    ids = self.sql("SELECT id,revision FROM clients WHERE id=? OR claimed_from=?",
                                   (original, original)).fetchall()
                    require(all(c["id"].hex() != actor for c in ids), "permission_denied")
                    for c in ids:
                        self.sql("INSERT OR IGNORE INTO deleted_clients(client,revision) VALUES(?,?)", tuple(c))
                        self.sql("UPDATE clients SET revoked=1,revision=revision+1 WHERE id=? AND revoked=0", (c["id"],))
                self.sql("UPDATE access_devices SET revoked=1 WHERE route=? AND revoked=0", (r["id"],))
                r["delete_revision"] = r["revision"]
                r.pop("queued_expiry", None)
                r.pop("proposal", None)
                r["pending"] = r["pending"] if r["revoked"] else int(bool(r.get("peer")))
                r["revoked"] = 1
                r["revision"] += 1
                self.save(r)
        link = self.links.pop(r["id"], None)
        if link:
            await link.close()
        await self.reconcile(r["id"])
        return self.delete_state(self.route(p["id"], r["mode"]))

    async def propagate(self, r):
        try:
            link = await self.link(r)
            if not link.writer:
                if r["revoked"]:
                    link.config["authorize"] = lambda: False
                return False
            send = link.update(self.agreed_limit(r), r["expires_at"], bool(r["revoked"]))
            ok = await asyncio.wait_for(send, .8) if r.get("transport_managed") else await send
            if not ok and r["revoked"] and not r.get("transport_managed"):
                await self.links.pop(r["id"]).close()
            if ok:
                r["pending"] = 0
                with self.db:
                    self.save(r)
                return True
        except (Error, asyncio.TimeoutError) + FAILURES:
            pass
        return False

    def resolve_proposal(self, r, link, accepted=None):
        proposal = r["proposal"]
        desired = (proposal["effective"], proposal["expiry"])
        if accepted is None:
            if not link.writer or (link.beats <= proposal["after"] and proposal["boot"] == self.boot):
                return
            if link.remote_limit is None:
                return
            accepted = (link.remote_limit, link.remote_expiry) == desired
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            r.pop("proposal")
            self.save(r)
            if accepted:
                changed = self.apply_change("update", proposal["params"], proposal["actor"],
                                            proposal["request"], agreed=True)
                changed.update(effective_limit=desired[0], pending=0)
                self.save(changed)
                if link._policy() != desired:
                    link._apply(*desired, False)

    async def propose_policy(self, r, p, actor, request):
        rid = r["id"]
        link = self.links.get(rid)
        if "limit" in p:
            require(link and link.writer, "mirror_unavailable")
            require(link.recovery, "mirror_update_required")
        require(rid not in self.deliveries and not (link and link.pending), "access_update_pending")
        if r.get("proposal"):
            require(link and link.writer, "mirror_unavailable")
            self.resolve_proposal(r, link)
            r = self.route(rid)
            require(not r.get("proposal"), "access_update_pending")
            if r.get("last_request") == request:
                return
        # Validate every field, including the active count, without publishing
        # provisional values to native sessions or holding SQLite across I/O.
        self.sql("BEGIN IMMEDIATE")
        try:
            trial = self.apply_change("update", p, actor, request)
        finally:
            self.db.rollback()
        limit = (trial["limit"] or self.status()["max_sessions"]) if "limit" in p else self.agreed_limit(r)
        proposal = dict(params=p, actor=actor, request=request, effective=limit,
                        expiry=trial["expires_at"], boot=self.boot, after=link.beats if link else 0)
        if not link or not link.writer:
            r.update(queued_expiry=proposal, pending=1)
            with self.db:
                self.save(r)
            raise Error("mirror_cleanup_pending")
        r["proposal"] = proposal
        with self.db:
            self.save(r)
        ok = await link.update(limit, trial["expires_at"], False)
        if not ok and not link.policy_denied:
            # Only a heartbeat received after the ambiguous operation can
            # resolve it. Ignore any earlier reports buffered before the ACK.
            r["proposal"]["after"] = link.beats
            with self.db:
                self.save(r)
        if ok or link.policy_denied:
            self.resolve_proposal(r, link, ok)
            require(ok, "mirror_limit")
        else:
            raise Error("access_update_pending")

    def apply_change(self, op, p, actor, request, agreed=False):
        row = self.sql("SELECT mode FROM access_routes WHERE id=?", (identifier(p["id"]),)).fetchone()
        require(row, "access_not_found")
        r = self.route(p["id"], row["mode"])
        require(r["mode"] == "target" or op in ("revoke", "cancel"), "permission_denied")
        require(set(p) <= {"id", "revision", "limit", "expires_at", "enabled", "name"})
        require(type(p["revision"]) is int)
        if r.get("last_request") != request:
            require(not r["revoked"] and p["revision"] == r["revision"], "revision_conflict")
            if op in ("revoke", "cancel"):
                require(set(p) == {"id", "revision"})
                require(op != "cancel" or not r["issued"], "revision_conflict")
                r.pop("queued_expiry", None)
                r.update(revoked=1)
            else:
                require(not r["expires_at"] or r["expires_at"] > time.time(), "access_expired")
                require(r["issued"] and not r["pending"], "access_update_pending")
                require(r.get("transport_upgrade", {}).get("phase") not in ("prepared", "decided"),
                        "transport_change_pending")
                require(not r.get("proposal") and (agreed or r["id"] not in self.deliveries), "access_update_pending")
                if "enabled" in p:
                    require(type(p["enabled"]) is bool)
                    r["disabled"] = int(not p["enabled"])
                if "expires_at" in p:
                    r["expires_at"] = expiry(p["expires_at"])
                if "limit" in p:
                    link = self.links.get(r["id"])
                    if link and link.recovery and not agreed:
                        require(link.writer and link.peer_limit, "mirror_unavailable")
                        require((quantity(p["limit"]) or self.status()["max_sessions"]) <= link.peer_limit,
                                "mirror_limit")
                    count = self.awg_count(r["id"])
                    r["limit"] = quantity(p["limit"])
                    if r.get("transport_managed"):
                        r["effective_limit"] = r["limit"] or self.status()["max_sessions"]
                    if r["protocol"] == "miga":
                        current = self.client(r)
                        require(current, "client_revoked")
                        count = self.status()["devices"].get(current["id"].hex(), 0)
                    require(agreed or count <= (r["limit"] or self.status()["max_sessions"]), "active_limit_conflict")
                if "name" in p:
                    r["name"] = name(p["name"])
            peer_update = r["revoked"] or "limit" in p or "expires_at" in p
            if r.get("transport_managed") and "enabled" in p:
                peer_update = True
            r.update(revision=r["revision"] + 1, last_request=request,
                     pending=int(bool(r.get("peer") and peer_update)))
            if r["mode"] == "target" and r["protocol"] == "miga" and r["issued"]:
                current = self.client(r)
                require(current, "client_revoked")
                value = current["id"]
                require(value.hex() != actor, "permission_denied")
                secret, saved = current["secret"], current["route_secret"]
                if not current["ingress"] and current["disabled"] != r["disabled"]:
                    if r["disabled"]:
                        secret, saved = secrets.token_bytes(32), secret
                    else:
                        require(saved and len(saved) == 32, "identity_unavailable")
                        secret, saved = saved, None
                result = self.sql("""UPDATE clients SET disabled=?,revoked=?,max_connections=?,expires_at=?,
                                  name=?,revision=revision+1,secret=?,route_secret=?,
                                  name_revision=CASE WHEN ? THEN revision+1 ELSE name_revision END,
                                  limit_revision=CASE WHEN ? THEN revision+1 ELSE limit_revision END
                                  WHERE revoked=0 AND id=?""",
                                  (r["disabled"], r["revoked"], r["limit"], r["expires_at"], r["name"],
                                   secret, saved, "name" in p, "limit" in p, value))
                require(result.rowcount == 1, "client_revoked")
            self.save(r)
        return r

    async def change(self, op, p, actor, request):
        if op == "update" and ("limit" in p or "expires_at" in p):
            current = self.route(p["id"])
            if current.get("peer") and current.get("last_request") != request:
                # Full forms also submit unchanged values. They must not initiate
                # a new default-limit negotiation or require a newer mirror.
                p = dict(p)
                if "limit" in p and quantity(p["limit"]) == current["limit"]:
                    del p["limit"]
                if "expires_at" in p and expiry(p["expires_at"]) == current["expires_at"]:
                    del p["expires_at"]
                if ("limit" in p or "expires_at" in p) and not current.get("transport_managed"):
                    await self.propose_policy(current, p, actor, request)
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            self.authorize(actor)
            r = self.apply_change(op, p, actor, request)
        if r["mode"] == "mirror" and r["pending"]:
            link = self.links.pop(r["id"], None)
            if link:
                await link.close()
        await self.reconcile(r["id"])
        r = self.route(p["id"], r["mode"])
        require(not self.public_pending(r), "mirror_cleanup_pending")
        return dict(ok=True, revision=r["revision"])

    def binding(self, r):
        if r.get("binding"):
            return r["binding"]
        try:
            if r["mode"] == "mirror":
                der = base64.b64decode(r["peer"], validate=True)
            elif r.get("mirror_ip"):
                path = self.root / r["id"] / "cert.pem"
                if path.parent.is_symlink() or path.is_symlink():
                    return None
                der = ssl.PEM_cert_to_DER_cert(path.read_text("ascii"))
            else:
                return None
            return hashlib.sha256(der).hexdigest()
        except (ValueError, OSError, KeyError):
            return None

    def endpoint(self, r):
        port = r.get("entry_port")
        if port is None and r["protocol"] in VERSIONS and not r.get("mirror_ip"):
            engine = self.engines.get((VERSIONS[r["protocol"]], None))
            port = engine.port if engine else None
        return dict(protocol=r["protocol"], entry_ip=r.get("entry_ip") or r.get("mirror_ip") or r["target_ip"],
                    entry_port=port)

    @staticmethod
    def public_pending(r):
        return int(bool(r["pending"] or r.get("cleanup_pending") or
                        ("delete_revision" in r and not r.get("delete_cleaned"))))

    def router_status(self, p, actor):
        params = dict(p)
        original = identifier(params.pop("request"))
        op = params.pop("operation")
        require(op in ("router", "reissue"))
        rid = identifier(params["id"])
        identifier(params["initiator"])
        require(set(params) == {"id", "initiator", "name" if op == "router" else "device_id"})
        fingerprint = hashlib.sha256(dump([op, params]).encode()).hexdigest()
        result = dict(id=rid)
        with self.db:
            self.authorize(actor)
            r = self.route(rid)
            require(r["protocol"] in VERSIONS)
            prev = self.sql("SELECT * FROM access_ops WHERE request=?", (original,)).fetchone()
            require(not prev or (prev["actor"] == actor and prev["fingerprint"] == fingerprint),
                    "request_conflict")
            if op == "reissue":
                old = self.sql("SELECT * FROM access_devices WHERE id=? AND route=? AND kind='router'",
                               (identifier(params["device_id"]), rid)).fetchone()
                require(old, "device_not_found")
                result.update(old_device_id=old["id"], old_revoked=bool(old["revoked"]))
            else:
                name(params["name"])
            d = self.sql("SELECT * FROM access_devices WHERE issued_by=?", (original,)).fetchone()
            if not d:
                # RPCs run under self.lock. Fence a delayed original request,
                # including after restart, before reporting definite absence.
                self.sql("INSERT OR REPLACE INTO access_ops VALUES(?,?,?,?)",
                         (original, actor, fingerprint, dump(dict(error="operation_cancelled"))))
                return dict(result, state="absent")
            require(prev and d["route"] == rid and d["kind"] == "router", "request_conflict")
            return dict(result, device_id=d["id"], kind=d["kind"], address=d["address"],
                        state="revoked" if d["revoked"] or r["revoked"] else "issued", **self.endpoint(r))

    def transport_capabilities(self, p):
        require(not p or set(p) == {"id"})
        runtime = self.transport_runtime()
        configured = runtime.capabilities(self.directory) if runtime else []
        upgrade = False
        if "id" in p:
            r = self.transport_route(p["id"])
            _, profile = self.configured_transport(r, draft=True)
            configured = profile["modes"] if profile else []
            link = self.links.get(r["id"])
            upgrade = bool(not r.get("transport_managed") and link and link.upgrade_ready())
        available = [mode for mode in MODES if mode == "tls" or mode in configured]
        return dict(version=2, modes=list(MODES), available_modes=available, managed_modes=list(configured),
                    selection="auto" in configured and any(mode in configured for mode in ("miga", "https")),
                    legacy_compatible=True, legacy_upgrade=upgrade, automatic_intent=True, issue_status=True)

    def transport_route(self, rid):
        row = self.sql("SELECT mode FROM access_routes WHERE id=?", (identifier(rid),)).fetchone()
        require(row, "access_not_found")
        r = self.route(rid, row["mode"])
        require(r.get("mirror_ip") or r["mode"] == "mirror", "not_a_mirror_route")
        return r

    def transport_detail(self, rid):
        r = self.transport_route(rid)
        setting = self.transport_state.setting(rid)
        controller = self.transports.get(rid)
        result = controller.inspect() if controller else dict(path=None, state="no_data", reason="no_data",
                                                               measurements={})
        link = self.links.get(rid)
        if r.get("transport_managed") and link:
            result.update(link.transport_status())
        _, profile = self.configured_transport(r) if r.get("transport_managed") else (None, None)
        result.update(id=rid, version=2, mode=setting["mode"], revision=setting["revision"],
                      generation=setting["generation"] or None, policy_version=r["revision"],
                      managed=bool(r.get("transport_managed")),
                      pending=bool(self.transport_state.pending_mode(rid) or self.transport_state.pending(rid)))
        if r.get("transport_upgrade"):
            result["upgrade_phase"] = r["transport_upgrade"]["phase"]
        if not profile or "https" not in profile["modes"]:
            result["https_reason"] = "https_not_configured"
        if r.get("transport_managed") and not profile:
            result.update(path=None, state="blocked", reason="transport_profile_unavailable")
        if (not r.get("transport_managed") and valid(r) and self.legacy_transport(link)
                and result["path"] is None and setting["mode"] in ("auto", "tls")):
            stats = link.stats()
            result.update(path="tls", state="fallback" if setting["mode"] == "auto" else "ready",
                          reason="legacy_tls" if setting["mode"] == "auto" else None,
                          peer_contract="legacy_tls", data={k: stats[k] for k in ("tx_bytes", "rx_bytes", "drops")})
        elif not valid(r):
            result.update(path=None, state="blocked", reason="policy_denied")
        return result

    @staticmethod
    def transport_switch_status(operation):
        phase = operation["phase"]
        changed = operation["setting_change"] and phase in ("legacy_committed", "committed", "peer_committed")
        return dict(version=2, id=operation["route"], request_id=operation["request"],
                    phase=phase, mode=operation["mode"], revision=operation["base_revision"] + int(changed),
                    generation=operation["generation"] or None, updated=operation["updated"],
                    local_barrier=bool(operation["local_barrier"]), peer_barrier=bool(operation["peer_barrier"]),
                    peer_committed=phase == "peer_committed")

    def legacy_upgrade_status(self, r):
        operation = r["transport_upgrade"]
        snapshot = operation["snapshot"]
        phase = operation["phase"]
        if phase == "applied":
            phase = "managed" if operation.get("confirmed") else "starting_managed"
        return dict(version=2, id=r["id"], request_id=snapshot["request"], phase=phase,
                    mode=snapshot["mode"], revision=snapshot["revision"], updated=operation["updated"],
                    reason=self.transport_errors.get(r["id"]) if phase in ("prepared", "decided") else None)

    async def transport_issue_status(self, rid, actor, *, recover=False):
        r = self.transport_route(rid)
        require(r["actor"] == actor or (actor == "owner" and not recover), "permission_denied")
        phase = ("revoked" if r["revoked"] else
                 "peer_issued" if r.get("transport_peer_issued") else
                 "issued" if r["issued"] else
                 "commit_pending" if r.get("transport_issue") else
                 "reserved" if r["mode"] == "mirror" else "created")
        result = dict(version=2, id=rid, phase=phase, request_id=r.get("transport_issue"))
        if recover and phase == "peer_issued":
            require(r["mode"] == "target" and valid(r) and not r["pending"], "access_unavailable")
            link = self.links.get(rid)
            require(self.issuance_transport(r, link) and link.peer_issued, "mirror_unavailable")
            result.update(await self.issue(r, r["transport_issue"]))
        return result

    def transport_request(self, request, actor, params):
        fingerprint = hashlib.sha256(dump(["transport_v2", params]).encode()).hexdigest()
        with self.db:
            self.sql("INSERT INTO access_ops VALUES(?,?,?,NULL) ON CONFLICT(request) DO NOTHING",
                     (request, actor, fingerprint))
            prev = self.sql("SELECT * FROM access_ops WHERE request=?", (request,)).fetchone()
            require(prev["actor"] == actor and prev["fingerprint"] == fingerprint, "request_conflict")
        return prev

    async def transport_rpc(self, p, actor, request):
        require(type(p.get("version")) is int and p["version"] == 2, "transport_version_unsupported")
        action = p.get("action")
        fields = set(p) - {"version", "action"}
        if action == "inspect":
            require(fields == {"id"})
            return self.transport_detail(p["id"])
        if action == "status":
            require(fields in ({"id"}, {"id", "request"}, {"id", "recover"}))
            r = self.transport_route(p["id"])
            rid = r["id"]
            if "request" in p:
                change_id = identifier(p["request"])
                upgrade = r.get("transport_upgrade")
                if upgrade and upgrade["snapshot"]["request"] == change_id:
                    require(upgrade.get("actor") == actor, "access_not_found")
                    return self.legacy_upgrade_status(r)
                operation = self.transport_state.mode_request(change_id) or self.transport_state.get(change_id)
                if operation:
                    require(operation["route"] == rid and operation["actor"] == actor, "access_not_found")
                    result = self.transport_switch_status(operation)
                    if result["phase"] not in ("cancelled", "peer_committed", "legacy_committed"):
                        result["reason"] = self.transport_errors.get(rid)
                    return result
                result = await self.transport_issue_status(rid, actor)
                return result if result["request_id"] == p["request"] else dict(version=2, id=rid, phase="unknown")
            require(type(p.get("recover", False)) is bool)
            return await self.transport_issue_status(rid, actor, recover=p.get("recover", False))
        if action == "upgrade":
            require(fields == {"id", "revision"} and type(p["revision"]) is int and p["revision"] >= 0)
            r = self.transport_route(p["id"])
            require(r["mode"] == "target", "permission_denied")
            previous = r.get("transport_upgrade")
            if previous and previous["snapshot"]["request"] == request:
                self.transport_request(request, actor, p)
                return self.legacy_upgrade_status(r)
            require(not r.get("transport_managed") and (not previous or previous["phase"] == "cancelled"),
                    "transport_change_pending")
            require(r["issued"] and valid(r) and not r["pending"] and not r.get("proposal"), "access_unavailable")
            link = self.links.get(r["id"])
            require(link and link.upgrade_ready(), "transport_compatibility_unknown")
            snapshot = self.upgrade_snapshot(r, request)
            require(p["revision"] == snapshot["revision"], "transport_revision_conflict")
            require(self.upgrade_profile(r, snapshot["mode"]), "transport_profile_unavailable")
            self.transport_request(request, actor, p)
            r["transport_upgrade"] = dict(phase="prepared", snapshot=snapshot, actor=actor, updated=time.time())
            with self.db:
                self.save(r)
            return self.legacy_upgrade_status(r)
        if action == "set_mode":
            require(fields == {"id", "mode", "revision"} and type(p["revision"]) is int and p["revision"] >= 0)
            r = self.transport_route(p["id"])
            require(r["mode"] == "target", "permission_denied")
            require(isinstance(p["mode"], str) and p["mode"] in MODES, "transport_unavailable")
            if r.get("transport_managed"):
                previous = self.transport_state.mode_request(request)
                if not previous:
                    require(valid(r) and r["issued"] and self.transport_issued(r) and not r["pending"],
                            "access_unavailable")
                    require(not r.get("transport_upgrade") or r["transport_upgrade"].get("confirmed"),
                            "transport_change_pending")
                    _, profile = self.configured_transport(r)
                    require(profile and p["mode"] in profile["modes"], "transport_unavailable")
                self.transport_request(request, actor, p)
                receipt = self.transport_state.request_mode(r["id"], request, actor, p["revision"], p["mode"])
                return self.transport_switch_status(receipt)
            require(p["mode"] in ("auto", "tls"), "transport_unavailable")
            if self.transport_state.get(request) is None:
                require(valid(r) and r["issued"] and not r["pending"], "access_unavailable")
                require(r.get("transport_upgrade", {}).get("phase") not in ("prepared", "decided"),
                        "transport_change_pending")
                require(not r.get("transport_issue") or r.get("transport_peer_issued"), "access_unavailable")
                require(self.legacy_transport(self.links.get(r["id"])), "transport_compatibility_unknown")
            self.transport_request(request, actor, p)
            operation = self.transport_state.legacy_mode(r["id"], request, actor, p["revision"], p["mode"])
            controller = self.transports.get(r["id"])
            if controller:
                setting = self.transport_state.setting(r["id"])
                controller.setting(setting["mode"], setting["revision"])
            return self.transport_switch_status(operation)
        if action == "cancel":
            if fields == {"id", "request"}:
                r = self.transport_route(p["id"])
                change_id = identifier(p["request"])
                upgrade = r.get("transport_upgrade")
                if upgrade and upgrade["snapshot"]["request"] == change_id:
                    require(upgrade.get("actor") == actor, "access_not_found")
                    require(upgrade["phase"] in ("prepared", "cancelled"), "transport_already_committed")
                    self.transport_request(request, actor, p)
                    if upgrade["phase"] == "prepared":
                        upgrade.update(phase="cancelled", updated=time.time())
                        with self.db:
                            self.save(r)
                    return self.legacy_upgrade_status(r)
                receipt = self.transport_state.mode_request(change_id)
                require(receipt and receipt["route"] == r["id"] and receipt["actor"] == actor, "access_not_found")
                self.transport_request(request, actor, p)
                receipt = self.transport_state.request_cancel_mode(r["id"], change_id)
                self.schedule_transport_change(r, self.links.get(r["id"]), receipt)
                return self.transport_switch_status(receipt)
            require(fields == {"id", "phase"} and p["phase"] in ("created", "reserved", "commit_pending"))
            r = self.transport_route(p["id"])
            require(r["actor"] == actor, "permission_denied")
            previous = self.transport_request(request, actor, p)
            if previous["result"]:
                return json.loads(previous["result"])
            current = await self.transport_issue_status(r["id"], actor)
            require(current["phase"] == p["phase"], "revision_conflict")
            result = dict(version=2, id=r["id"], request_id=request, phase="cancelled")
            with self.db:
                r.update(revoked=1, pending=int(bool(r.get("peer") and r["mode"] == "target")))
                self.save(r)
                self.sql("UPDATE access_ops SET result=? WHERE request=?", (dump(result), request))
            return result
        require(action in ("create", "reserve", "commit"), "unknown_operation")
        require("params" in fields and fields <= {"params", "mode", "managed"} and isinstance(p["params"], dict))
        params = p["params"]
        managed = p.get("managed", False)
        require(type(managed) is bool)
        if action == "commit":
            require("mode" not in fields)
            self.transport_request(request, actor, p)
            r = self.bind_mirror(actor, params)
            require(r.get("transport_issue", request) == request and (not r["issued"] or r.get("transport_issue")),
                    "request_conflict")
            check_peer(r["id"], params["cert"])
            if not r.get("transport_issue"):
                mode = self.transport_state.setting(r["id"])["mode"]
                require(managed or mode in ("auto", "tls"), "transport_version_required")
                if managed:
                    r["transport_managed"] = True
                    _, profile = self.configured_transport(r)
                    require(profile and mode in profile["modes"], "transport_profile_unavailable")
                r["transport_issue"] = request
                with self.db:
                    self.save(r)
            return await self.transport_issue_status(r["id"], actor)
        mode = p.get("mode", "auto")
        require(isinstance(mode, str) and mode in MODES, "transport_unavailable")
        status = self.status()
        require(not status["paused"], "vpn_paused")
        self.transport_request(request, actor, p)
        if action == "reserve":
            require(managed or mode in ("auto", "tls"), "transport_version_required")
            result = await self.reserve(actor, params, status, transport_mode=mode, transport_managed=managed)
            return dict(version=2, phase="reserved", mode=mode, managed=managed, reservation=result)
        require("managed" not in fields)
        require("mirror_ip" in params)
        r = self.prepare(request, actor, params, status, transport_mode=mode)
        if r["protocol"] in VERSIONS:
            self.engine(r)
        _, profile = self.configured_transport(r, draft=True)
        return dict(version=2, phase="created", mode=mode, managed=bool(profile and mode in profile["modes"]),
                    offer=self.mirror_offer(r, status))

    def listing(self, op, p, maximum, actor="owner"):
        if op == "inspect":
            if set(p) == {"client_id"}:
                value = p["client_id"]
                require(isinstance(value, str) and re.fullmatch("[a-zA-Z0-9_-]{22}", value))
                client = base64.urlsafe_b64decode(value + "==")
                require(encode(client) == value)
                row = self.sql("SELECT claimed_from FROM clients WHERE id=?", (client,)).fetchone()
                original = (row[0] if row and row[0] else client).hex()
                matches = [r[0] for r in self.sql("SELECT id,data FROM access_routes WHERE mode='target'")
                           if json.loads(r[1]).get("client") == original]
                if len(matches) != 1:
                    return dict(found=False)
                rid = matches[0]
            else:
                require(set(p) == {"id"})
                rid = identifier(p["id"])
            row = self.sql("SELECT mode FROM access_routes WHERE id=?", (rid,)).fetchone()
            if not row:
                return dict(found=False)
            r = self.route(rid, row["mode"])
            client_id = None
            if r.get("client"):
                original = bytes.fromhex(r["client"])
                row = self.sql("SELECT id FROM clients WHERE id=? OR claimed_from=? "
                               "ORDER BY revoked, claimed_from IS NULL LIMIT 1", (original, original)).fetchone()
                client_id = encode(row[0] if row else original)
            return dict(found=True, **self.endpoint(r), proof=r.get("proof"), binding=self.binding(r),
                        client_id=client_id, certificate_sha256=r.get("certificate_sha256"), mirror_ip=r.get("mirror_ip", r.get("entry_ip")),
                        pending=self.public_pending(r),
                        **{key: r[key] for key in ("id", "revision", "issued", "revoked",
                                                    "mode", "target_ip")})
        after = identifier(p["after"]) if "after" in p else ""
        if op == "status":
            doc = self.status()
            now = time.monotonic()
            # Materialise public rows only, under the same read transaction as
            # the summary. No SQLite cursor or lock lives across RPCs.
            with self.db:
                self.sql("BEGIN")
                rows = tuple(self.route_rows("", doc))
            token = secrets.token_hex(16)
            self.snapshots = {k: v for k, v in self.snapshots.items() if v[0] > now}
            if len(self.snapshots) >= 16:
                self.snapshots.pop(next(iter(self.snapshots)))
            self.snapshots[token] = (now + 15, actor, rows)
            own = self.aggregate((x["active"] for x in rows if "target_ip" not in x and
                                  x["protocol"] in VERSIONS), doc["sessions"])
            relayed = self.aggregate(x["active"] for x in rows if "target_ip" in x)
            return dict(recovery_v1=True, dependencies_v1=True, preflight_v1=True,
                        route_delete_v1=self.delete_supported(),
                        export_v1=True, snapshot_v1=True, snapshot=token, ip=doc["ip"],
                        server_time=int(time.time()), own=own, transit=relayed,
                        total=self.aggregate((own, relayed)),
                        max_sessions=doc["max_sessions"], paused=doc["paused"])
        result = dict(rows=[], next=None)
        if op == "devices":
            self.route(p["id"])
            rows = self.sql("SELECT id,name,kind,address,revoked,rx,tx,last_seen FROM access_devices "
                            "WHERE route=? AND id>? ORDER BY id LIMIT 65", (p["id"], after))
        elif "snapshot" in p:
            token = identifier(p["snapshot"])
            cached = self.snapshots.get(token)
            require(cached and cached[0] > time.monotonic() and cached[1] == actor, "snapshot_expired")
            rows = (x for x in cached[2] if x["id"] > after)
            result["snapshot"] = token
        else:
            # Legacy list remains available from SQLite without a live
            # runtime. Only status may create a new statistics snapshot.
            try:
                doc = self.status()
            except Error as exc:
                if str(exc) != "server_unavailable":
                    raise
                doc = None
            rows = self.route_rows(after, doc)
        for row in rows:
            entry = dict(row)
            candidate = dict(result, rows=result["rows"] + [entry], next=entry["id"])
            if len(dump(candidate).encode()) > maximum or len(result["rows"]) == 64:
                require(result["rows"], "response_too_large")
                result["next"] = result["rows"][-1]["id"]
                break
            result["rows"].append(entry)
        return result

    @staticmethod
    def aggregate(counts, total=0):
        for count in counts:
            if count is None:
                return None
            total += count
        return total

    def route_rows(self, after, doc):
        rows = self.sql("SELECT id,mode FROM access_routes WHERE id>? AND "
                        "(revoked=0 OR pending=1 OR json_extract(data,'$.cleanup_pending')=1) ORDER BY id",
                        (after,))
        for row in rows:
            r = self.route(row["id"], row["mode"])
            r.setdefault("name", "Приглашение")
            r.setdefault("role", "user")
            entry = {k: r[k] for k in ("id", "name", "role", "protocol", "limit", "disabled", "expires_at",
                                       "revision", "issued", "pending", "revoked")}
            entry["pending"] = self.public_pending(r)
            if r["mode"] == "mirror":
                entry["target_ip"] = r["target_ip"]
                link = self.links.get(r["id"])
                entry["active"] = link.stats()["active"] if link else None
            entry.update(binding=self.binding(r), actor=r["actor"], created=r["created"])
            if r["actor"] != "owner":
                creator = self.sql("SELECT * FROM clients WHERE id=? AND role='admin' AND pending_claim=0",
                                   (bytes.fromhex(identifier(r["actor"])),)).fetchone()
                if not creator or not valid(creator):
                    entry["creator_inactive"] = True
                elif creator["expires_at"]:
                    entry["actor_expires_at"] = creator["expires_at"]
            entry["mirror_ip"] = r.get("mirror_ip")
            if r["id"] in self.engine_errors:
                entry["error"] = self.engine_errors[r["id"]]
            if r.get("client"):
                current = self.client(r)
                if current:
                    entry.update(client_id=encode(current["id"]), name=current["name"],
                                 limit=current["max_connections"], expires_at=current["expires_at"])
            entry.update(self.endpoint(r))
            entry["effective_limit"] = r.get("effective_limit") or r["limit"] or (doc and doc["max_sessions"])
            if r["mode"] == "mirror":
                # The older AWG peer reports pending grants as sessions.
                if doc is None or (link and not link.extended and r["protocol"] in VERSIONS):
                    entry["active"] = None
                entry["limit_mode"] = link.limit_mode if link and link.stats()["ready"] else None
            else:
                entry["limit_mode"] = "fixed" if r["limit"] else "shared"
                if doc is None:
                    entry["active"] = None
                elif r["protocol"] in VERSIONS:
                    entry["active"] = self.activity(r["id"])
                    if doc["paused"] or not valid(r) or not r["issued"]:
                        entry["active"] = 0
                elif r.get("client"):
                    entry["active"] = doc["devices"].get(current["id"].hex(), 0) if current else None
            yield entry

    async def execute(self, req):
        actor, op, p = req["actor"], req["operation"], req["params"]
        request = identifier(req["request_id"])
        self.authorize(actor)
        if actor.startswith("device:"):
            require(op == "device" and actor[7:] == p["id"], "permission_denied")
        maximum = req["maximum"]
        require(isinstance(p, dict))
        if op == "transport_capabilities":
            return self.transport_capabilities(p)
        if op == "transport_v2":
            try:
                return await self.transport_rpc(p, actor, request)
            except TransportConflict as exc:
                raise Error(str(exc)) from exc
        if op == "router_status":
            return self.router_status(p, actor)
        if op == "dependencies":
            return self.dependencies(p)
        if op == "preflight":
            return self.preflight(p)
        if op == "delete_status":
            require(self.delete_supported(), "unknown_operation")
            require(set(p) == {"id"})
            row = self.sql("SELECT mode FROM access_routes WHERE id=?", (identifier(p["id"]),)).fetchone()
            return self.delete_state(self.route(p["id"], row["mode"])) if row else dict(state="absent")
        if op in ("ports", "check_ports"):
            return await self.port_settings(op, p, actor)
        require(op in {"set_ports", "inspect", "list", "devices", "status", "receipt", "confirm", "update", "revoke", "cancel", "revoke_device", "delete",
                       "router", "device", "reissue", "create", "reserve", "commit"}, "unknown_operation")
        if op == "receipt":
            r = self.route(p["id"], "mirror")
            require(r["revoked"] and r.get("receipt"), "mirror_cleanup_pending")
            if not r["pending"]:
                await self.cleanup(r["id"])
            return dict(id=r["id"], receipt=r["receipt"])
        if op in ("list", "devices", "status", "inspect"):
            return self.listing(op, p, maximum, actor)
        fingerprint = hashlib.sha256(dump([op, p]).encode()).hexdigest()
        recovery = None
        if op == "device" and actor.startswith("device:") and req.get("recover_id"):
            key = bytes.fromhex(req["recover_id"])
            recovery = AESGCM(key)
            fingerprint = hashlib.sha256(fingerprint.encode() + key).hexdigest()
        prev = self.sql("SELECT * FROM access_ops WHERE request=?", (request,)).fetchone()
        if prev:
            require(prev["actor"] == actor and prev["fingerprint"] == fingerprint, "request_conflict")
            if op in ("router", "device", "reissue") and self.sql(
                    "SELECT 1 FROM access_devices WHERE issued_by=?", (request,)).fetchone():
                if recovery and prev["result"]:
                    current = self.route(p["id"])
                    require(not self.status()["paused"] and not current["pending"], "access_unavailable")
                    require(self.sql("SELECT 1 FROM access_devices WHERE issued_by=? AND route=? AND revoked=0",
                                     (request, p["id"])).fetchone(), "device_revoked")
                    data = bytes.fromhex(json.loads(prev["result"])["sealed"])
                    return json.loads(recovery.decrypt(data[:12], data[12:], request.encode()))
                raise Error("already_issued_reissue_required")
            if prev["result"]:
                return json.loads(prev["result"])
        else:
            with self.db:
                self.sql("INSERT INTO access_ops VALUES(?,?,?,NULL)", (request, actor, fingerprint))
        if op == "delete":
            require(self.delete_supported(), "unknown_operation")
            return await self.delete_route(p, actor)
        if op == "set_ports":
            result = await self.port_settings(op, p, actor)
        elif op == "confirm":
            if "proof" in p:
                row = self.sql("SELECT mode FROM access_routes WHERE id=?", (identifier(p["id"]),)).fetchone()
                require(row, "access_not_found")
                r = self.route(p["id"], row["mode"])
                self.verify_proof(r, p["proof"])
            else:
                r = self.route(p["id"])
                require(r["revoked"] and r.get("cleanup_hash") and re.fullmatch("[0-9a-f]{64}", p["receipt"]))
                digest = hashlib.sha256(bytes.fromhex(p["receipt"])).hexdigest()
                require(secrets.compare_digest(digest, r["cleanup_hash"]), "receipt_mismatch")
            # Save the verified peer's acknowledgement before touching local resources.
            r["pending"] = 0
            with self.db:
                self.save(r)
            if "delete_revision" in r:
                await self.finish_delete(r)
                complete = bool(r.get("delete_cleaned"))
            else:
                complete = await self.finish_legacy_cleanup(r)
            require(complete, "mirror_cleanup_pending")
            result = dict(ok=True, revision=r["revision"])
        elif op in ("update", "revoke", "cancel"):
            result = await self.change(op, p, actor, request)
        elif op == "revoke_device":
            did, rid = identifier(p["device_id"]), identifier(p["id"])
            self.route(rid)
            with self.db:
                require(self.sql("UPDATE access_devices SET revoked=1 WHERE id=? AND route=?",
                                 (did, rid)).rowcount == 1, "device_not_found")
            await self.reconcile()
            result = dict(ok=True)
        elif op in ("router", "device", "reissue"):
            return await self.device(op, request, p, actor, maximum, recovery)
        elif op == "create":
            status = self.status()
            require(not status["paused"], "vpn_paused")
            r = self.prepare(request, actor, p, status)
            try:
                if r["protocol"] in VERSIONS:
                    self.engine(r)
                if "mirror_ip" in r:
                    return self.mirror_offer(r, status)
                return await self.issue(r, request)
            except (Error,) + FAILURES:
                if not r["issued"]:
                    await self.abort_setup(r)
                raise
        elif op == "reserve":
            status = self.status()
            require(not status["paused"], "vpn_paused")
            return await self.reserve(actor, p, status)
        elif op == "commit":
            return await self.commit(actor, p, request)
        else:
            raise Error("unknown_operation")
        with self.db:
            self.sql("UPDATE access_ops SET result=? WHERE request=?", (dump(result), request))
        return result

    async def handle(self, reader, writer):
        try:
            try:
                request = json.loads(await asyncio.wait_for(reader.readline(), 2))
                async with self.lock:
                    require(not str(request["actor"]).startswith("device:"), "permission_denied")
                    result = await self.execute(request)
                    self.authorize(request["actor"])
                if request["maximum"] < 4096 and "versioned_invitation" in result:
                    result.pop("invitation", None)
                require(len(dump(result).encode()) <= request["maximum"], "response_too_large")
            except Error as exc:
                result = dict(error=str(exc))
            except (KeyError, TypeError, ValueError, InvalidTag, asyncio.TimeoutError):
                result = dict(error="invalid_request")
            except awg.PortConflict:
                result = dict(error="port_in_use")
            except RuntimeError as exc:
                code = str(exc)
                result = dict(error=code if code in {"awg_network_conflict", "awg_slot_limit"}
                              else "access_unavailable")
            except OSError as exc:
                result = dict(error="port_in_use" if exc.errno == errno.EADDRINUSE else "access_unavailable")
            except FAILURES:
                result = dict(error="access_unavailable")
            writer.write(dump(result).encode() + b"\n")
            await writer.drain()
        finally:
            writer.close()

    async def close(self):
        tasks = list(self.deliveries.values()) + list(self.transport_changes.values())
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        for listener, _ in self.listeners.values():
            listener.close()
            await listener.wait_closed()
        for link in self.links.values():
            await link.close()
        for engine in self.engines.values():
            engine.stop()
        self.db.close()


def notify():
    path = os.environ.get("NOTIFY_SOCKET")
    if path:
        with socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM) as channel:
            channel.sendto(b"READY=1\nWATCHDOG=1", ("\0" + path[1:]) if path.startswith("@") else path)


async def main(directory):
    os.umask(0o077)
    service = Access(directory)
    slots = service.directory / "slots.sock"
    os.environ["MIGA_SLOT_SOCKET"] = str(slots)
    if slots.is_socket():
        slots.unlink()
    broker = await asyncio.start_unix_server(service.admit, path=str(slots), limit=128)
    path = service.directory / "access.sock"
    if path.is_socket():
        path.unlink()
    server = await asyncio.start_unix_server(service.handle, path=str(path), limit=8192)
    try:
        async with server, broker:
            initial_ports = False
            while True:
                if not initial_ports:
                    try:
                        service.direct()
                        initial_ports = True
                    except (Error, OSError, ValueError, awg.PortConflict):
                        # An unavailable engine must not interrupt the other VPNs.
                        pass
                async with service.lock:
                    await service.reconcile()
                notify()
                await asyncio.sleep(.5)
    finally:
        path.unlink(missing_ok=True)
        slots.unlink(missing_ok=True)
        await service.close()


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1]))

