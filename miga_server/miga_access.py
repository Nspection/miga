"""MIGA access v1. Serialised local RPC, durable operation IDs and per-route TLS pins."""
import asyncio
import base64
import errno
import hashlib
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

import miga_awg as awg
import miga_transit as transit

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


def request_for_device(message):
    # Authentication has already selected a single route and operation.
    return dict(actor="device:" + message["id"], operation="device", maximum=4096,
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
        self.engines = {}
        self.counters = {}
        self.active = {}
        self.listeners = {}
        self.capacity = {}
        self.awg_leases = {}
        self.engine_errors = {}

    def status(self):
        doc = json.loads(self.runtime.read_bytes())
        require(-1 <= time.time() - doc["time"] < 5, "server_unavailable")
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

    def save(self, r):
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
        affected = 0
        for row in self.sql("SELECT id FROM access_routes WHERE mode='target' AND revoked=0"):
            r = self.route(row[0])
            if r["protocol"] in changed and not r.get("mirror_ip") and r["issued"]:
                routes.append(r)
                affected += self.sql("SELECT count(*) FROM access_devices WHERE route=? AND revoked=0",
                                     (r["id"],)).fetchone()[0]
        result = dict(new, affected=affected)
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
                        message = json.loads(await asyncio.wait_for(reader.readline(), 4))
                        require(set(message) == {"id", "activation", "request_id", "name"})
                        async with self.lock:
                            current = self.route(message["id"])
                            require(current["issued"] and valid(current) and current["protocol"] in VERSIONS)
                            require(secrets.compare_digest(current["activation"], message["activation"]))
                            require(self.engine(current) is engine)
                            result = await self.execute(request_for_device(message))
                    except (TypeError, ValueError, KeyError, Error, asyncio.TimeoutError, RuntimeError, OSError):
                        result = {"error": "activation_unavailable"}
                    writer.write(dump(result).encode() + b"\n")
                    await writer.drain()
                finally:
                    writer.close()

            listener = await asyncio.start_server(incoming, host, engine.port, ssl=tls, ssl_handshake_timeout=5,
                                                  limit=2048, backlog=16)
            self.listeners[key] = (listener, hashlib.sha256(der).hexdigest())
        return self.listeners[key][1]

    async def retire(self, r):
        if not r.get("mirror_ip") or r["protocol"] not in VERSIONS or r.get("retired"):
            return
        version, rid = VERSIONS[r["protocol"]], r["id"]
        engine = self.engines.pop((version, rid), None)
        if engine:
            key = hashlib.sha256(("activation:" + engine.network).encode()).hexdigest()[:32]
            if key in self.listeners:
                listener, _ = self.listeners.pop(key)
                listener.close()
                await listener.wait_closed()
            engine.stop()
            transit.remove(key, self.directory / "activation")
        awg.retire(version, rid)
        r["retired"] = True
        with self.db:
            self.save(r)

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
            if valid(r) and self.authorize(r["actor"]):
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
            writer.write(b"1")
            await writer.drain()
            await reader.read(1)
        except (Error, asyncio.TimeoutError) + FAILURES:
            pass
        finally:
            if link:
                link.release(token)
            if pub:
                self.awg_leases.pop(pub, None)
            if handle:
                handle.close()
            writer.close()

    def awg_count(self, rid):
        return sum(route == rid for route in self.awg_leases.values())

    def publish_policy(self, status):
        external = sum(self.active.values())
        routes = {}
        for link in self.links.values():
            state = link.stats()
            if not link.target:
                external += state["active"] or 0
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

    def sync_mirror(self, rid, limit, end, revoked):
        r = self.route(rid, "mirror")
        if r["revoked"]:
            return revoked
        if not revoked:
            self.authorize(r["actor"])
            require(1 <= limit <= self.status()["max_sessions"], "mirror_limit")
        r.update(limit=quantity(limit), expires_at=end, revoked=int(revoked), issued=True)
        with self.db:
            self.save(r)
        return True

    async def link(self, r):
        rid, mode = r["id"], r["mode"]
        if rid not in self.links:
            closing = bool(r["revoked"] or r.get("retired"))
            c = dict(route_id=rid, protocol=r["protocol"], target_ip=r["target_ip"],
                     target_port=r["target_port"], expires_at=r["expires_at"], control_only=closing,
                     limit=r["limit"] or self.status()["max_sessions"], runtime=str(self.runtime))
            if mode == "mirror":
                c.update(entry_ip=r["entry_ip"], entry_port=r["entry_port"])
            else:
                c["source_ip"] = r["source_ip"]
                if r["protocol"] in VERSIONS and not closing:
                    port = self.engine(r).port
                    c["ports"] = [[port, port]]
            c = transit.install(mode, c, pem(r["peer"]), self.root)
            c["authorize"] = lambda: not closing and self.authorize(r["actor"])
            c["active"] = lambda: self.active.get(rid)
            c["management"] = r.get("management", False) if mode == "mirror" else r["role"] == "admin"
            if mode == "mirror":
                c["capacity"] = lambda: len(self.links[rid].reserved) if rid in self.links else 0
                c["reserve"] = lambda: self.reserve_mirror(rid)
                c["rename"] = lambda value: self.mirror_name(rid, value)
            c["update"] = lambda n, end, revoked: self.sync_mirror(rid, n, end, revoked)
            self.links[rid] = await transit.serve(c, mode)
        if mode == "target":
            self.links[rid].config["name"] = r["name"]
        return self.links[rid]

    def prepare(self, rid, actor, p, status):
        require(set(p) <= {"name", "protocol", "limit", "expires_at", "role", "mirror_ip"})
        if self.sql("SELECT 1 FROM access_routes WHERE id=?", (rid,)).fetchone():
            r = self.route(rid)
            require(r["actor"] == actor and valid(r), "client_revoked")
            return r
        r = self.new(rid, "target", actor, p)
        r.update(name=name(p["name"]), role=p.get("role", "user"), target_ip=status["ip"])
        require(r["role"] == "user" or r["role"] == "admin" and r["protocol"] == "miga", "invalid_role")
        if "mirror_ip" in p:
            mirror = str(address(p["mirror_ip"]))
            require(mirror != status["ip"], "route_cycle")
            used = {json.loads(row[0]).get("source_ip") for row in self.sql("SELECT data FROM access_routes")}
            source = next((str(ip) for ip in ipaddress.IPv4Network("127.37.0.0/16").hosts()
                           if str(ip) not in used), None)
            require(source, "route_limit")
            port = self.port()
            r.update(mirror_ip=mirror, source_ip=source, local_port=port, target_port=port)
        if r["protocol"] in VERSIONS:
            self.engine(r)
        with self.db:
            self.save(r)
        return r

    async def reserve(self, actor, p, status):
        require(set(p) - {"management"} == {"route_id", "target_ip", "target_port", "protocol", "limit", "expires_at", "cert"})
        require(type(p.get("management", False)) is bool)
        rid = identifier(p["route_id"])
        require(str(address(p["target_ip"])) != status["ip"], "route_cycle")
        require(type(p["target_port"]) is int and p["target_port"] in PORTS)
        if self.sql("SELECT 1 FROM access_routes WHERE id=?", (rid,)).fetchone():
            r = self.route(rid, "mirror")
            require(r["actor"] == actor and r["offer"] == p and valid(r), "request_conflict")
        else:
            r = self.new(rid, "mirror", actor, p)
            require(1 <= r["limit"] <= status["max_sessions"], "mirror_limit")
            port = self.port()
            r.update(target_ip=p["target_ip"], target_port=p["target_port"], peer=p["cert"], offer=p, management=p.get("management", False),
                     entry_ip=status["ip"], entry_port=port, local_port=port, receipt=secrets.token_hex(32))
            with self.db:
                self.save(r)
        await self.link(r)
        result = dict(route_id=rid, entry_ip=r["entry_ip"], entry_port=r["entry_port"],
                      cert=certificate(rid, self.root))
        if r.get("receipt"):
            result["cleanup_hash"] = hashlib.sha256(bytes.fromhex(r["receipt"])).hexdigest()
        return result

    async def commit(self, actor, p):
        require(set(p) - {"cleanup_hash"} == {"route_id", "entry_ip", "entry_port", "cert"})
        if "cleanup_hash" in p:
            require(re.fullmatch("[0-9a-f]{64}", p["cleanup_hash"]))
        r = self.route(p["route_id"])
        require(r["actor"] == actor and valid(r), "permission_denied")
        require(p["entry_ip"] == r.get("mirror_ip") and type(p["entry_port"]) is int and p["entry_port"] in PORTS)
        require("peer" not in r or (r["peer"], r["entry_port"]) == (p["cert"], p["entry_port"]), "request_conflict")
        require("cleanup_hash" not in r or r["cleanup_hash"] == p.get("cleanup_hash"), "request_conflict")
        r.update(peer=p["cert"], entry_port=p["entry_port"], cleanup_hash=p.get("cleanup_hash"))
        link = await self.link(r)
        with self.db:
            self.save(r)
        require(await link.check(), "mirror_unavailable")
        return await self.issue(r)

    async def issue(self, r):
        self.authorize(r["actor"])
        status = self.status()
        rid = r["id"]
        require(valid(r) and not status["paused"], "access_unavailable")
        host = r.get("mirror_ip", status["ip"])
        if r["protocol"] in VERSIONS:
            pin = await self.bootstrap(r)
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
                body = dict(protocol=r["protocol"], id=rid, host=host, port=r.get("entry_port", engine.port),
                            pinned=bool(r.get("mirror_ip")), activation=r["activation"], certificate_sha256=pin)
            r["issued"] = True
            self.save(r)
        invitation = normal if r["protocol"] == "miga" and not r.get("mirror_ip") else "miga37:" + encode(dump(body).encode())
        return dict(id=rid, invitation=invitation, versioned_invitation=invitation)


    async def device(self, op, request, p, actor, maximum):
        require(set(p) == ({"id", "device_id"} if op == "reissue" else {"id", "name"}))
        r = self.route(p["id"])
        require(r["protocol"] in VERSIONS and r["issued"] and valid(r) and not r["pending"], "access_unavailable")
        status = self.status()
        require(not status["paused"], "vpn_paused")
        if r.get("mirror_ip"):
            require(await (await self.link(r)).check(), "mirror_unavailable")
        self.authorize(actor)
        require(valid(r), "client_revoked")
        self.retire_expired_devices()
        engine = self.engine(r)
        old = None
        if op == "reissue":
            old = self.sql("SELECT * FROM access_devices WHERE id=? AND route=? AND revoked=0",
                           (identifier(p["device_id"]), r["id"])).fetchone()
            require(old, "device_revoked")
        # Offline keys are bounded by the address pool, not the session quota.
        used = {row[0] for row in self.sql("SELECT address FROM access_devices WHERE revoked=0")}
        network = ipaddress.IPv4Network(engine.network)
        ip = next((str(ip) for ip in network.hosts() if ip != network[1] and str(ip) not in used), None)
        require(ip, "address_unavailable")
        peer = awg.new_peer(ip)
        config = engine.config(peer, r.get("mirror_ip", status["ip"]), r.get("entry_port", engine.port))
        did = secrets.token_hex(16)
        require(len(dump(dict(device_id=did, config=config)).encode()) <= maximum, "response_too_large")
        device_name = old["name"] if old else name(p["name"])
        kind = old["kind"] if old else op
        # Only public state survives a lost reply. A reissue is always explicit.
        with self.db:
            self.authorize(actor)
            if old:
                self.sql("UPDATE access_devices SET revoked=1 WHERE id=?", (old["id"],))
            self.sql("INSERT INTO access_devices(id,route,name,kind,public,address,issued_by) VALUES(?,?,?,?,?,?,?)",
                     (did, r["id"], device_name, kind, peer["public_key"], ip, request))
            try:
                if old:
                    engine.remove(old["public"])
                engine.add(peer)
                require(valid(r), "client_revoked")
                self.authorize(actor)
            except Exception:
                engine.remove(peer["public_key"])
                raise
        return dict(device_id=did, config=config)

    def sample(self, r, stats):
        now = int(time.time())
        for d in self.sql("SELECT * FROM access_devices WHERE route=? AND revoked=0", (r["id"],)).fetchall():
            pub = d["public"]
            if pub not in stats:
                continue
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
        self.active[r["id"]] = self.awg_count(r["id"])

    async def cleanup(self, rid):
        if rid in self.links:
            await self.links.pop(rid).close()
        transit.remove(rid, self.root)

    def retire_expired_devices(self):
        # Keep usage history but never re-admit keys after their route has expired.
        # A temporary pause or disable must preserve the device and its address.
        with self.db:
            self.sql("""UPDATE access_devices SET revoked=1
                        WHERE revoked=0 AND route IN
                        (SELECT id FROM access_routes WHERE revoked=1
                         OR (expires_at>0 AND expires_at<=?))""", (int(time.time()),))

    async def reconcile(self):
        self.retire_expired_devices()
        try:
            status = self.status()
        except (Error, OSError, ValueError):
            status = {"paused": True}
        expected, routes = {}, []
        for item in self.sql("SELECT id,mode FROM access_routes WHERE revoked=0 OR pending=1").fetchall():
            r = self.route(item["id"], item["mode"])
            rid = r["id"]
            if not r["issued"] and time.time() - r["created"] > 900:
                r["revoked"] = 1
                with self.db:
                    self.save(r)
                await self.cleanup(rid)
                await self.retire(r)
                continue
            if r["mode"] == "target" and r["protocol"] == "miga" and r["issued"]:
                row = self.client(r)
                if not row and not r["revoked"]:
                    r.update(revoked=1, pending=int(bool(r.get("peer"))))
                    with self.db:
                        self.save(r)
            expired = r["expires_at"] and r["expires_at"] <= time.time()
            if expired or r["revoked"]:
                await self.retire(r)
            if r["pending"] and r.get("peer"):
                await self.propagate(r)
            if r["revoked"]:
                if not r["pending"]:
                    await self.cleanup(rid)
                continue
            if r["disabled"] or (expired and r["mode"] == "target"):
                continue
            if r.get("peer"):
                try:
                    link = await self.link(r)
                    if r["mode"] == "mirror" and not r["issued"] and link.stats()["ready"]:
                        r["issued"] = True
                        with self.db:
                            self.save(r)
                except FAILURES:
                    continue
            if (r["mode"] == "target" and r["issued"] and r["protocol"] in VERSIONS
                    and not status["paused"] and not r["pending"]):
                try:
                    await self.bootstrap(r)
                    engine = self.engine(r)
                    self.engine_errors.pop(rid, None)
                except FAILURES as exc:
                    self.engine_errors[rid] = "port_in_use" if isinstance(exc, awg.PortConflict) else "awg_unavailable"
                    continue
                expected.setdefault(engine, {}).update(
                    (row["public"], row["address"]) for row in
                    self.sql("SELECT public,address FROM access_devices WHERE route=? AND revoked=0", (rid,)))
                routes.append((r, engine))
        for rid in list(self.links):
            state = self.sql("SELECT * FROM access_routes WHERE id=?", (rid,)).fetchone()
            if (not state["pending"] and not valid(state)
                    and (state["mode"] == "target" or state["revoked"] or state["disabled"])):
                await self.links.pop(rid).close()
                if state["revoked"]:
                    transit.remove(rid, self.root)
        snapshots = {}
        for engine in self.engines.values():
            if not engine.ready():
                continue
            peers = expected.get(engine, {})
            stats = engine.stats()
            for pub in stats.keys() - peers.keys():
                engine.remove(pub)
                self.counters.pop(pub, None)
            for pub in peers.keys() - stats.keys():
                engine.restore(dict(public_key=pub, address=peers[pub]))
            snapshots[engine] = stats
        self.active.clear()
        for r, engine in routes:
            if engine in snapshots:
                self.sample(r, snapshots[engine])
        self.publish_policy(status)

    async def propagate(self, r):
        try:
            link = await self.link(r)
            if not link.writer:
                if r["revoked"]:
                    link.config["authorize"] = lambda: False
                return False
            ok = await link.update(r["limit"] or self.status()["max_sessions"], r["expires_at"], bool(r["revoked"]))
            if not ok and r["revoked"]:
                await self.links.pop(r["id"]).close()
            if ok:
                r["pending"] = 0
                with self.db:
                    self.save(r)
                return True
        except FAILURES:
            pass
        return False

    def apply_change(self, op, p, actor, request):
        r = self.route(p["id"])
        require(set(p) <= {"id", "revision", "limit", "expires_at", "enabled", "name"})
        require(type(p["revision"]) is int)
        if r.get("last_request") != request:
            require(not r["revoked"] and p["revision"] == r["revision"], "revision_conflict")
            if op in ("revoke", "cancel"):
                require(set(p) == {"id", "revision"})
                require(op != "cancel" or not r["issued"])
                r.update(revoked=1)
            else:
                require(not r["expires_at"] or r["expires_at"] > time.time(), "access_expired")
                require(r["issued"] and not r["pending"], "access_update_pending")
                if "enabled" in p:
                    require(type(p["enabled"]) is bool)
                    r["disabled"] = int(not p["enabled"])
                if "expires_at" in p:
                    r["expires_at"] = expiry(p["expires_at"])
                if "limit" in p:
                    count = self.awg_count(r["id"])
                    r["limit"] = quantity(p["limit"])
                    if r["protocol"] == "miga":
                        current = self.client(r)
                        require(current, "client_revoked")
                        count = self.status()["devices"].get(current["id"].hex(), 0)
                    require(count <= (r["limit"] or self.status()["max_sessions"]), "active_limit_conflict")
                if "name" in p:
                    r["name"] = name(p["name"])
            r.update(revision=r["revision"] + 1, last_request=request,
                     pending=int(bool(r.get("peer") and (r["revoked"] or "limit" in p or "expires_at" in p))))
            if r["protocol"] == "miga" and r["issued"]:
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
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            self.authorize(actor)
            r = self.apply_change(op, p, actor, request)
        if r["revoked"] and not r["pending"]:
            await self.cleanup(r["id"])
            await self.retire(r)
        await self.reconcile()
        r = self.route(p["id"])
        require(not r["pending"], "mirror_cleanup_pending")
        return dict(ok=True, revision=r["revision"])

    def listing(self, op, p, maximum):
        if op == "status":
            doc = self.status()
            links = [link.stats()["active"] for link in self.links.values() if not link.target]
            own = doc["sessions"] + sum(self.active.values())
            relayed = sum(links) if None not in links else None
            return dict(own=own, transit=relayed, total=None if relayed is None else own + relayed,
                        max_sessions=doc["max_sessions"], paused=doc["paused"])
        after = identifier(p["after"]) if "after" in p else ""
        if op == "devices":
            self.route(p["id"])
            rows = self.sql("SELECT id,name,kind,address,revoked,rx,tx,last_seen FROM access_devices "
                            "WHERE route=? AND id>? ORDER BY id LIMIT 65", (p["id"], after))
        else:
            rows = self.sql("SELECT id,mode FROM access_routes WHERE id>? AND (revoked=0 OR pending=1) ORDER BY id LIMIT 65",
                            (after,))
        result = dict(rows=[], next=None)
        for row in rows:
            if op == "devices":
                entry = dict(row)
            else:
                r = self.route(row["id"], row["mode"])
                r.setdefault("name", "Приглашение")
                r.setdefault("role", "user")
                entry = {k: r[k] for k in ("id", "name", "role", "protocol", "limit", "disabled", "expires_at",
                                           "revision", "issued", "pending", "revoked")}
                if r["mode"] == "mirror":
                    entry["target_ip"] = r["target_ip"]
                    link = self.links.get(r["id"])
                    entry["active"] = link.stats()["active"] if link else None
                entry["mirror_ip"] = r.get("mirror_ip")
                if r["id"] in self.engine_errors:
                    entry["error"] = self.engine_errors[r["id"]]
                if r.get("client"):
                    current = self.client(r)
                    if current:
                        entry.update(client_id=encode(current["id"]), name=current["name"],
                                     limit=current["max_connections"], expires_at=current["expires_at"])
            candidate = dict(rows=result["rows"] + [entry], next=entry["id"])
            if len(dump(candidate).encode()) > maximum or len(result["rows"]) == 64:
                require(result["rows"], "response_too_large")
                result["next"] = result["rows"][-1]["id"]
                break
            result["rows"].append(entry)
        return result

    async def execute(self, req):
        actor, op, p = req["actor"], req["operation"], req["params"]
        request = identifier(req["request_id"])
        self.authorize(actor)
        if actor.startswith("device:"):
            require(op == "device" and actor[7:] == p["id"], "permission_denied")
        maximum = req["maximum"]
        require(isinstance(p, dict))
        if op in ("ports", "check_ports"):
            return await self.port_settings(op, p, actor)
        require(op in {"set_ports", "list", "devices", "status", "receipt", "confirm", "update", "revoke", "cancel", "revoke_device",
                       "router", "device", "reissue", "create", "reserve", "commit"}, "unknown_operation")
        if op == "receipt":
            r = self.route(p["id"], "mirror")
            require(r["revoked"] and r.get("receipt"), "mirror_cleanup_pending")
            await self.cleanup(r["id"])
            return dict(id=r["id"], receipt=r["receipt"])
        if op in ("list", "devices", "status"):
            return self.listing(op, p, maximum)
        fingerprint = hashlib.sha256(dump([op, p]).encode()).hexdigest()
        prev = self.sql("SELECT * FROM access_ops WHERE request=?", (request,)).fetchone()
        if prev:
            require(prev["actor"] == actor and prev["fingerprint"] == fingerprint, "request_conflict")
            if op in ("router", "device", "reissue") and self.sql(
                    "SELECT 1 FROM access_devices WHERE issued_by=?", (request,)).fetchone():
                raise Error("already_issued_reissue_required")
            if prev["result"]:
                return json.loads(prev["result"])
        else:
            with self.db:
                self.sql("INSERT INTO access_ops VALUES(?,?,?,NULL)", (request, actor, fingerprint))
        if op == "set_ports":
            result = await self.port_settings(op, p, actor)
        elif op == "confirm":
            r = self.route(p["id"])
            require(r["revoked"] and r.get("cleanup_hash") and re.fullmatch("[0-9a-f]{64}", p["receipt"]))
            digest = hashlib.sha256(bytes.fromhex(p["receipt"])).hexdigest()
            require(secrets.compare_digest(digest, r["cleanup_hash"]), "receipt_mismatch")
            await self.cleanup(r["id"])
            await self.retire(r)
            r["pending"] = 0
            with self.db:
                self.save(r)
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
            return await self.device(op, request, p, actor, maximum)
        elif op == "create":
            status = self.status()
            require(not status["paused"], "vpn_paused")
            r = self.prepare(request, actor, p, status)
            if "mirror_ip" in r:
                return dict(route_id=request, target_ip=r["target_ip"], target_port=r["target_port"],
                            protocol=r["protocol"], limit=r["limit"] or status["max_sessions"],
                            expires_at=r["expires_at"], cert=certificate(request, self.root), management=r["role"] == "admin")
            return await self.issue(r)
        elif op == "reserve":
            status = self.status()
            require(not status["paused"], "vpn_paused")
            return await self.reserve(actor, p, status)
        elif op == "commit":
            return await self.commit(actor, p)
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
            except (KeyError, TypeError, ValueError, asyncio.TimeoutError):
                result = dict(error="invalid_request")
            except awg.PortConflict:
                result = dict(error="port_in_use")
            except OSError as exc:
                result = dict(error="port_in_use" if exc.errno == errno.EADDRINUSE else "access_unavailable")
            except FAILURES:
                result = dict(error="access_unavailable")
            writer.write(dump(result).encode() + b"\n")
            await writer.drain()
        finally:
            writer.close()

    async def close(self):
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
                if initial_ports:
                    notify()
                await asyncio.sleep(.5)
    finally:
        path.unlink(missing_ok=True)
        slots.unlink(missing_ok=True)
        await service.close()


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1]))

