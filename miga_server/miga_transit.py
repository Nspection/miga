"""MIGA-37: one authenticated inter-server link per pinned route.

The provisioning daemon owns authorization, admission and persistence. UDP input
never specifies an address. See TRANSIT.md for the two wire formats.
"""
import asyncio
import ipaddress
import os
import re
import socket
import ssl
import struct
from datetime import datetime, timedelta, timezone
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID
import tempfile
import time
import json
from pathlib import Path

ROOT = "/var/lib/miga/transit"
FRAME = struct.Struct("!IHH")  # flow, port, payload length
CHANGE = struct.Struct("!I?HQ")
RECEIPT = struct.Struct("!I?")
HEALTH = struct.Struct("!BiHQ?H")  # ready, accepted sessions (-1 if unknown)
UPGRADE = "miga-access/3"
UPGRADE_REQUEST, UPGRADE_ACK = 8, 9
MAX_PACKET = 65505
TIMEOUT = 5
IDLE = 180


def _directory(route_id, root):
    if not isinstance(route_id, str) or not re.fullmatch("[0-9a-f]{32}", route_id):
        raise ValueError("invalid_route_id")
    return Path(root) / route_id


def generate(route_id, root=ROOT):
    """Prepare a route identity once, without sending the private key."""
    path = _directory(route_id, root)
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    if path.is_symlink():
        raise ValueError("invalid_identity_directory")
    cert, key = path / "cert.pem", path / "key.pem"
    if not path.exists():
        private = ec.generate_private_key(ec.SECP256R1())
        subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, route_id)])
        now = datetime.now(timezone.utc)
        public = (x509.CertificateBuilder().subject_name(subject).issuer_name(subject)
                  .public_key(private.public_key()).serial_number(x509.random_serial_number())
                  .not_valid_before(now - timedelta(minutes=5))
                  .not_valid_after(now + timedelta(days=3650))
                  .add_extension(x509.BasicConstraints(False, None), critical=True)
                  .add_extension(x509.KeyUsage(True, False, False, False, False, False, False,
                                               None, None), critical=True)
                  .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.CLIENT_AUTH,
                                                       ExtendedKeyUsageOID.SERVER_AUTH]), critical=False)
                  .sign(private, hashes.SHA256()))
        with tempfile.TemporaryDirectory(dir=path.parent) as tmp:
            stage = Path(tmp) / "identity"
            stage.mkdir(mode=0o700)
            pem = serialization.Encoding.PEM
            (stage / "cert.pem").write_bytes(public.public_bytes(pem))
            with (stage / "key.pem").open("xb") as out:
                os.chmod(out.name, 0o600)
                out.write(private.private_bytes(pem, serialization.PrivateFormat.PKCS8,
                                                serialization.NoEncryption()))
            ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain(
                str(stage / "cert.pem"), str(stage / "key.pem"))
            try:
                stage.rename(path)
            except OSError:
                if not path.is_dir() or path.is_symlink():
                    raise
    if cert.is_symlink() or key.is_symlink():
        raise ValueError("invalid_identity")
    ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain(str(cert), str(key))
    return cert.read_text("ascii")


def verify_identity(route_id, pem):
    cert = x509.load_pem_x509_certificate(pem.encode("ascii"))
    if cert.subject != x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, route_id)]):
        raise ValueError("certificate_invalid")
    now = datetime.now(timezone.utc)
    if hasattr(cert, "not_valid_before_utc"):
        first, last = cert.not_valid_before_utc, cert.not_valid_after_utc
    else:
        first = cert.not_valid_before.replace(tzinfo=timezone.utc)
        last = cert.not_valid_after.replace(tzinfo=timezone.utc)
    if now < first:
        raise ValueError("clock_skew")
    if now >= last:
        raise ValueError("certificate_expired")


def self_test():
    """Exercise the installed TLS provider and both pins before replacing a service."""
    with tempfile.TemporaryDirectory() as tmp:
        rid = os.urandom(16).hex()
        paths = [Path(tmp) / side / rid for side in ("mirror", "target")]
        pins = [ssl.PEM_cert_to_DER_cert(generate(rid, path.parent)) for path in paths]
        pipes = [(ssl.MemoryBIO(), ssl.MemoryBIO()) for _ in paths]
        peers = []
        for i, path in enumerate(paths):
            ctx = _tls(dict(cert=str(path / "cert.pem"), key=str(path / "key.pem"),
                            peer_cert=str(paths[1-i] / "cert.pem")), bool(i))
            peers.append(ctx.wrap_bio(*pipes[i], server_side=bool(i)))
        for _ in range(10):
            ready = True
            for i, peer in enumerate(peers):
                try:
                    peer.do_handshake()
                except ssl.SSLWantReadError:
                    ready = False
                pipes[1-i][0].write(pipes[i][1].read())
            if ready and all(peer.getpeercert(True) == pins[1-i] for i, peer in enumerate(peers)):
                return
        raise RuntimeError("certificate_self_test_failed")


def remove(route_id, root=ROOT):
    """Call only after stopping the route. Never recursively remove paths."""
    path = _directory(route_id, root)
    if path.is_symlink():
        raise ValueError("invalid_identity_directory")
    for name in ("key.pem", "cert.pem", "peer.pem"):
        (path / name).unlink(missing_ok=True)
    if path.exists():
        path.rmdir()


def _int(n, low, high):
    if type(n) is not int or not low <= n <= high:
        raise ValueError("invalid_transit_number")
    return n


def _address(value):
    ip = ipaddress.IPv4Address(value)
    if str(ip) != value or ip.is_multicast or ip.is_unspecified or ip.is_reserved:
        raise ValueError("invalid_transit_address")
    return ip


def _validate(c, mode):
    if mode not in ("mirror", "target") or c["protocol"] not in ("miga", "awg2", "awg31"):
        raise ValueError("invalid_route")
    _directory(c["route_id"], ROOT)
    _int(c["target_port"], 1024, 65535)
    _int(c["limit"], 1, 512)
    _int(c["expires_at"], 0, 2**63-1)
    _address(c["target_ip"])
    if not Path(c["runtime"]).is_absolute():
        raise ValueError("invalid_runtime")
    if mode == "target":
        if _address(c["source_ip"]) not in ipaddress.ip_network("127.37.0.0/16"):
            raise ValueError("invalid_source")
        if c["protocol"] != "miga" and not c.get("control_only"):
            (lo, hi), = c["ports"]
            if _int(lo, 1024, 65535) != _int(hi, 1024, 65535):
                raise ValueError("invalid_awg_port")
    else:
        _address(c["entry_ip"])
        _int(c["entry_port"], 1024, 65535)


def install(mode, config, peer_pem, root=ROOT):
    """Bind the authenticated remote identity; a changed pin needs a new route."""
    c = dict(config)
    _validate(c, mode)
    path = _directory(c["route_id"], root)
    if not isinstance(peer_pem, str) or len(peer_pem) > 8192 or peer_pem.count("BEGIN CERTIFICATE") != 1:
        raise ValueError("invalid_peer")
    pin = ssl.PEM_cert_to_DER_cert(peer_pem)
    if pin == ssl.PEM_cert_to_DER_cert(generate(c["route_id"], root)):
        raise ValueError("self_route")
    ssl.create_default_context(cadata=peer_pem)
    peer = path / "peer.pem"
    if not peer.exists():
        with peer.open("x", encoding="ascii") as out:
            out.write(peer_pem)
    if pin != ssl.PEM_cert_to_DER_cert(peer.read_text("ascii")):
        raise ValueError("changed_peer")
    return dict(c, cert=str(path / "cert.pem"), key=str(path / "key.pem"), peer_cert=str(peer))


def _tls(c, target):
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER if target else ssl.PROTOCOL_TLS_CLIENT)
    if c.get("transport_plane") is not None:
        ctx.set_alpn_protocols(["miga-service/1"])
    elif "state" in c:
        compatible = ["miga-access/2", "miga-access/1"]
        ctx.set_alpn_protocols([UPGRADE, *compatible] if c.get("transport_upgrade") else compatible)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_3
    ctx.check_hostname = False  # exact, individually provisioned DER pin checked as well
    ctx.verify_mode = ssl.CERT_REQUIRED
    ctx.load_cert_chain(c["cert"], c["key"])
    ctx.load_verify_locations(cafile=c["peer_cert"])
    return ctx


class _UDP(asyncio.DatagramProtocol):
    def __init__(self, receive):
        self.datagram_received = receive


class Transit:
    def __init__(self, config, mode):
        _validate(config, mode)
        self.config = dict(config)
        self.plane = config.get("transport_plane")
        if self.plane is not None:
            self.plane.attach(self)
        self.target = mode == "target"
        self.miga = config["protocol"] == "miga"
        self.context = _tls(config, self.target)
        self.pin = ssl.PEM_cert_to_DER_cert(Path(config["peer_cert"]).read_text("ascii"))
        self.ident = bytes.fromhex(config["route_id"]) + config["protocol"].encode("ascii").ljust(8)
        self.host = config["target_ip"] if self.miga else "127.0.0.1"
        self.ports = set()
        self.closed = False
        self.writer = self.listener = self.entry = self.worker = self.timer = None
        self.flows, self.clients = {}, {}
        self.sequence = 0
        # A single authenticated MIGA session may use many data sockets.
        # This is an independent resource bound, not the server admission limit.
        self.capacity = min(4096, max(32, config["limit"] * (24 if self.miga else 4)))
        self.remote_ready = self.local_ready = False
        self.local_paused = self.remote_paused = False
        self.local_capacity = self.remote_capacity = 512
        self.recovery = self.extended = False
        self.limit_mode = None
        self.peer_revoked = False
        self.peer_limit = None
        self.remote_limit = self.remote_expiry = None
        self.policy_denied = False
        self.peer_issued = False
        self.revoked = False
        self.pending = None
        self.pending_policy = self.previous_policy = None
        self.serial = 0
        self.beats = 0
        self.last = 0
        self.active = None
        self.tx = self.rx = self.drops = 0
        self.tasks = set()
        self.activations = set()
        self.requests, self.granted, self.reserved = {}, {}, {}
        self.sent_name = None
        self.upgrade_supported = False
        self.upgrade_waiter = None

    def _allowed(self):
        end = self.config["expires_at"]
        if self.previous_policy:
            previous_end, deadline = self.previous_policy
            if time.monotonic() >= deadline or (previous_end and previous_end <= time.time()):
                return False
        return (not self.closed and not self.revoked and not self.peer_revoked and not self.config.get("control_only")
                and not self.config.get("disabled")
                and (not end or end > time.time()))

    def _ready(self):
        return bool((self.plane is None or self.plane.ready())
                    and self._allowed() and self.writer and self.local_ready and self.remote_ready
                    and time.monotonic() - self.last < TIMEOUT)

    def legacy_authenticated(self):
        # A timeout or an unknown ALPN is not evidence of a legacy peer.
        if not self._ready() or self.writer.is_closing():
            return False
        channel = self.writer.get_extra_info("ssl_object")
        return bool(channel and channel.selected_alpn_protocol() in ("miga-access/1", "miga-access/2", UPGRADE)
                    and channel.getpeercert(True) == self.pin)

    def upgrade_ready(self):
        return self.upgrade_supported and self.legacy_authenticated() and not self.stats()["paused"]

    async def ask_upgrade(self, action, payload):
        if not self.target or not self.upgrade_ready() or self.upgrade_waiter:
            return False
        request = payload["request"]
        future = asyncio.get_running_loop().create_future()
        self.upgrade_waiter = (action, request, future)
        try:
            message = json.dumps([action, payload], separators=(",", ":"), allow_nan=False).encode("ascii")
            if len(message) > 512 or not self._control(UPGRADE_REQUEST, message):
                return False
            return await asyncio.wait_for(future, 2)
        except asyncio.TimeoutError:
            return False
        finally:
            self.upgrade_waiter = None

    async def probe_managed_peer(self):
        """A mirror switches only after the committed peer exposes the managed listeners."""
        if self.target or self.plane is not None:
            return False
        # The runtime binds the control listener before opening its TLS data listener.
        listeners = ((1000, "miga-service/1"), (2000, "miga-transit-data/1"))
        for offset, alpn in listeners:
            context = _tls(self.config, False)
            context.set_alpn_protocols([alpn])
            writer = None
            try:
                _, writer = await asyncio.wait_for(asyncio.open_connection(
                    self.config["target_ip"], self.config["target_port"] + offset, ssl=context), 1)
                tls = writer.get_extra_info("ssl_object")
                if not tls or tls.selected_alpn_protocol() != alpn or tls.getpeercert(True) != self.pin:
                    return False
            except (OSError, asyncio.TimeoutError):
                return False
            finally:
                if writer:
                    writer.close()
        return True

    def stats(self):
        ready = self._ready()
        return dict(ready=ready, active=self.active if ready else None,
                    paused=self.local_paused or self.remote_paused, capacity=self.remote_capacity if ready else 0,
                    tx_bytes=self.tx, rx_bytes=self.rx, drops=self.drops, flows=len(self.flows))

    async def check(self):
        goal = self.beats + 2
        for _ in range(100):
            if (self._ready() and self.beats >= goal) or not self._allowed():
                break
            await asyncio.sleep(.05)
        return self._ready() and self.beats >= goal

    def _refresh(self):
        c = self.config
        self.local_ready = False
        try:
            if 'authorize' in c and c['authorize']() is not True:
                return
        except Exception:
            return
        try:
            if "status" in c:
                try:
                    doc = c["status"]()
                except Exception:
                    return
            else:
                with open(c["runtime"], "rb") as source:
                    doc = json.loads(source.read(1048576))
            self.local_paused = doc["paused"] is not False
            if self.local_paused and not (self.miga and c.get("management")):
                return
            if "capacity" in c:
                self.local_capacity = _int(c["capacity"](), 0, 512)
            if not -1 <= time.time()-doc["time"] < TIMEOUT:
                return
            if self.target:
                if self.miga:
                    self.ports = {_int(p, 1024, 65535) for p in doc["ports"]}
                    if not self.ports:
                        return
                else:
                    self.ports = {c["ports"][0][0]}
                count = doc["active"].get(c["source_ip"], 0)
                self.active = None
                if not self.miga and "active" in c:
                    try:
                        count = c["active"]()
                    except Exception:
                        count = None
                elif not self.miga:
                    count = None
                if count is not None:
                    self.active = _int(count, 0, 2**31-1)
            self.local_ready = self._allowed()
        except (OSError, KeyError, ValueError, TypeError, AttributeError, OverflowError):
            return

    def writable(self):
        if not self.writer or self.writer.is_closing():
            return False
        try:
            return self.writer.transport.get_write_buffer_size() <= 262144
        except AttributeError:
            # Python 3.9/3.10 TLS can release its protocol before is_closing flips.
            return False

    def _control(self, port, data):
        # At most one release per live reservation. Queue it even when
        # payload writes are throttled, or the mirror can leak a slot.
        if port == 5:
            if not self.writer or self.writer.is_closing():
                return False
        elif not self.writable():
            return False
        self.writer.write(FRAME.pack(0, port, len(data)) + data)
        return True

    async def acquire(self, token, writer):
        """A grant is valid only for this authenticated stream and this local session."""
        if not self.target or not self._ready():
            return False
        future = asyncio.get_running_loop().create_future()
        self.requests[token] = future
        sent = False
        try:
            sent = self._control(3, token)
            if not sent:
                return False
            if not await asyncio.wait_for(future, 1.0) or not self._ready():
                return False
            self.granted[token] = writer
            return True
        finally:
            if self.requests.pop(token, None) and sent and token not in self.granted:
                self._control(5, token)

    def release(self, token):
        if self.granted.pop(token, None) is not None:
            self._control(5, token)

    def _drop_slots(self):
        for future in self.requests.values():
            if not future.done():
                future.set_result(False)
        for client in self.granted.values():
            client.close()
        for handle in self.reserved.values():
            handle.close()
        self.granted.clear()
        self.reserved.clear()

    def _reserve(self, token):
        ok = token in self.reserved
        if not ok and self._ready() and len(self.reserved) < self.config["limit"]:
            handle = self.config["reserve"]()
            if handle is not None:
                self.reserved[token] = handle
                ok = True
        self._control(4, token + bytes([ok]))

    def _send(self, flow, port, data):
        if not self.writable():
            self.drops += 1
            return
        frame = FRAME.pack(flow, port, len(data)) + data
        if flow and self.plane is not None:
            if not self._ready() or not self.plane.send(frame):
                self.drops += 1
                return
        else:
            self.writer.write(frame)
        if flow:
            self.tx += len(data)

    def _forget(self, flow):
        endpoint, _ = self.flows.pop(flow)
        if self.target:
            endpoint.close()
        else:
            del self.clients[endpoint]

    def _clear(self):
        for task in self.activations:
            task.cancel()
        for flow in list(self.flows):
            self._forget(flow)

    def _policy(self):
        return self.config["limit"], self.config["expires_at"]

    def report_state(self):
        if self.writer and self.recovery:
            flags, limit = self.config["state"]()
            if self.target and self.extended and "shared" in self.config:
                flags |= 8 if self.config["shared"]() else 16
            self._control(7, struct.pack("!BH", flags, limit))

    def _report(self):
        self.report_state()
        count = self.active if self.target and self.active is not None else -1
        if self.target and self.config.get("name") and self.sent_name != self.config["name"]:
            if self._control(6, self.config["name"].encode()):
                self.sent_name = self.config["name"]
        self._send(0, 0, HEALTH.pack(self.local_ready and not self.revoked, count, *self._policy(),
                                     self.local_paused, self.local_capacity))

    def _apply(self, limit, expires, revoked):
        # Changing only the deadline does not change the data path or leases.
        # In-flight heartbeats from the target may still carry its prior deadline.
        old_limit, old_end = self._policy()
        keep = not revoked and limit == old_limit and self._ready()
        self.revoked = revoked
        self.config.update(limit=limit, expires_at=expires)
        if keep:
            if not self.target and old_end != expires:
                self.previous_policy = (old_end, time.monotonic() + TIMEOUT)
            if self._allowed():
                return
        self.previous_policy = None
        self.capacity = min(4096, max(32, limit * (24 if self.miga else 4)))
        self.remote_ready = False
        self._clear()

    async def update(self, limit, expires_at, revoked):
        """Target initiates policy changes. No traffic until matching heartbeats."""
        _int(limit, 1, 512)
        _int(expires_at, 0, 2**63-1)
        if not self.target or type(revoked) is not bool or self.pending or self.revoked:
            return False
        self.policy_denied = False
        if revoked:
            self._apply(limit, expires_at, True)
        if not self.writer:
            return False
        self.serial += 1
        self.pending = asyncio.get_running_loop().create_future()
        self.pending_policy = None if revoked else (limit, expires_at)
        try:
            self._send(0, 1, CHANGE.pack(self.serial, revoked, limit, expires_at))
            return await asyncio.wait_for(self.pending, TIMEOUT)
        except asyncio.TimeoutError:
            return False
        finally:
            self.pending = self.pending_policy = None

    def _change(self, data):
        serial, revoked, limit, expires = CHANGE.unpack(data)
        accepted = False
        try:
            _int(limit, 1, 512)
            _int(expires, 0, 2**63-1)
            if not self.revoked and self.config["update"](limit, expires, revoked) is True:
                self._apply(limit, expires, revoked)
                accepted = True
        except Exception:
            pass
        self._send(0, 2, RECEIPT.pack(serial, accepted))

    async def _tick(self):
        while not self.closed:
            self._refresh()
            now = time.monotonic()
            if self.writer:
                # Expiry blocks forwarding, not authenticated policy delivery.
                if now-self.last >= TIMEOUT or (self.revoked and not self.pending):
                    self.writer.transport.abort()
                else:
                    self._report()
            if not self._ready():
                if self.writer and (self.granted or self.reserved) and (not self._allowed() or not self.local_ready or not self.remote_ready):
                    self.writer.transport.abort()
                self._clear()
            for flow, (_, seen) in list(self.flows.items()):
                if now - seen >= IDLE:
                    self._forget(flow)
            await asyncio.sleep(.5)

    def _receive(self, data, addr):
        if not self._ready() or not data:
            return
        port = 0
        if self.miga:
            port, data = int.from_bytes(data[:2], "big"), data[2:]
            if port < 1024 or not data:
                return
        if len(data) > MAX_PACKET:
            return
        flow = self.clients.get(addr)
        if flow is None:
            if len(self.flows) >= self.capacity:
                self.drops += 1
                return
            self.sequence = self.sequence % 0xffffffff + 1
            flow = self.clients[addr] = self.sequence
        self.flows[flow] = (addr, time.monotonic())
        self._send(flow, port, data)

    async def _route(self, flow, port, data, origin=None):
        if not self._ready():
            return
        if not self.target:
            if flow in self.flows and (port >= 1024 if self.miga else port == 0):
                prefix = port.to_bytes(2, "big") if self.miga else b""
                self.entry.sendto(prefix + data, self.flows[flow][0])
                self.rx += len(data)
            return
        if not self.miga:
            if port:
                return
            port = self.config["ports"][0][0]
        if port not in self.ports:
            self.drops += 1
            return
        if flow not in self.flows:
            if len(self.flows) >= self.capacity:
                self.drops += 1
                return

            def reply(packet, addr):
                if (self._ready() and self.flows.get(flow, (None,))[0] is sock
                        and addr[0] == self.host and addr[1] in self.ports
                        and 0 < len(packet) <= MAX_PACKET):
                    self._send(flow, addr[1] if self.miga else 0, packet)

            sock, _ = await asyncio.get_running_loop().create_datagram_endpoint(
                    lambda: _UDP(reply), local_addr=(self.config["source_ip"], 0), family=socket.AF_INET)
            if (not self._ready() or port not in self.ports or
                    (origin is not None and self.plane.current is not origin)):
                sock.close()
                return
        else:
            sock = self.flows[flow][0]
        self.flows[flow] = (sock, time.monotonic())
        sock.sendto(data, (self.host, port))
        self.rx += len(data)

    async def _activation(self, reader, writer):
        """Bounded, opaque AWG activation stream, separate from UDP traffic."""
        task = asyncio.current_task()
        self.tasks.add(task)
        try:
            if self.miga or not self._ready() or len(self.activations) >= 8:
                return
            self.activations.add(task)
            timer = asyncio.get_running_loop().call_later(30, task.cancel)
            try:
                c = self.config
                if self.target:
                    pair = asyncio.open_connection("127.0.0.1", c["ports"][0][0])
                else:
                    pair = asyncio.open_connection(c["target_ip"], c["target_port"], ssl=self.context)
                remote, out = await asyncio.wait_for(pair, TIMEOUT)
                try:
                    if not self.target:
                        if out.get_extra_info("ssl_object").getpeercert(True) != self.pin:
                            return
                        if self.plane is not None and out.get_extra_info("ssl_object").selected_alpn_protocol() != "miga-service/1":
                            return
                        out.write(b"A" + self.ident)
                        if await asyncio.wait_for(remote.readexactly(len(self.ident)), TIMEOUT) != self.ident:
                            return

                    async def pump(src, dst):
                        total = 0
                        while self._ready():
                            data = await src.read(16384)
                            total += len(data)
                            if not data or total > 65536 or not self._ready():
                                return
                            dst.write(data)
                            await dst.drain()

                    streams = [asyncio.create_task(pump(reader, out)), asyncio.create_task(pump(remote, writer))]
                    try:
                        await asyncio.wait(streams, return_when=asyncio.FIRST_COMPLETED)
                    finally:
                        for stream in streams:
                            stream.cancel()
                        await asyncio.gather(*streams, return_exceptions=True)
                finally:
                    out.close()
            finally:
                timer.cancel()
        except (asyncio.TimeoutError, OSError, asyncio.IncompleteReadError):
            pass
        finally:
            writer.close()
            self.activations.discard(task)
            self.tasks.discard(task)

    async def _link(self, reader, writer):
        task = asyncio.current_task()
        self.tasks.add(task)
        try:
            if self.closed or writer.get_extra_info("ssl_object").getpeercert(True) != self.pin:
                return
            protocol = writer.get_extra_info("ssl_object").selected_alpn_protocol()
            if self.plane is not None and protocol != "miga-service/1":
                return
            if self.target:
                hello = await asyncio.wait_for(reader.readexactly(len(self.ident)+1), TIMEOUT)
                if hello[1:] != self.ident or hello[:1] not in (b"A", b"D"):
                    return
                writer.write(self.ident)
                if hello[:1] == b"A":
                    await self._activation(reader, writer)
                    return
            else:
                writer.write(b"D" + self.ident)
                if await asyncio.wait_for(reader.readexactly(len(self.ident)), TIMEOUT) != self.ident:
                    return
            if self.closed or self.writer:
                return
            if not self.target and "contacted" in self.config:
                self.config["contacted"]()
            self.upgrade_supported = protocol == UPGRADE and self.plane is None
            self.extended = protocol in ("miga-access/2", "miga-service/1", UPGRADE)
            self.recovery = self.extended or protocol == "miga-access/1"
            self.limit_mode = None
            self.peer_issued = False
            self.peer_limit = None
            self.remote_limit = self.remote_expiry = None
            self.writer = writer
            self.last = time.monotonic()
            self._report()
            while not self.closed:
                flow, port, size = FRAME.unpack(await reader.readexactly(FRAME.size))
                if not 0 < size <= MAX_PACKET:
                    break
                data = await reader.readexactly(size)
                # The event loop may resume with old HEALTH and D frames already
                # queued, before the periodic timeout task gets a turn.
                if time.monotonic() - self.last >= TIMEOUT:
                    break
                if flow:
                    if self.plane is not None:
                        break  # No implicit TLS fallback on a control socket.
                    await self._route(flow, port, data)
                elif port == 7 and size == 3 and self.recovery:
                    flags, self.peer_limit = struct.unpack("!BH", data)
                    self.peer_issued = bool(flags & 1)
                    if self.target and flags & 2:
                        self.peer_revoked = True
                        self._clear()
                    elif not self.target:
                        if self.extended:
                            self.limit_mode = {8: "shared", 16: "fixed"}.get(flags & 24)
                        self.config["sync_state"](flags & 7)
                elif port == 3 and size == 16 and not self.target and "reserve" in self.config:
                    self._reserve(data)
                elif port == 4 and size == 17 and self.target:
                    pending = self.requests.get(data[:16])
                    if pending and not pending.done():
                        pending.set_result(data[16] == 1)
                elif port == 5 and size == 16 and not self.target:
                    handle = self.reserved.pop(data, None)
                    if handle is not None:
                        handle.close()
                elif port == 6 and size <= 256 and not self.target and "rename" in self.config:
                    self.config["rename"](data.decode())
                elif port == UPGRADE_REQUEST and size <= 512 and self.upgrade_supported and not self.target:
                    action, payload = json.loads(data)
                    if action not in ("prepare", "commit") or not isinstance(payload, dict):
                        break
                    accepted = self.config["transport_upgrade"](action, payload)
                    response = json.dumps([action, payload.get("request"), bool(accepted)],
                                          separators=(",", ":")).encode("ascii")
                    if len(response) <= 96:
                        self._control(UPGRADE_ACK, response)
                elif port == UPGRADE_ACK and size <= 96 and self.upgrade_supported and self.target:
                    action, request, accepted = json.loads(data)
                    wait = self.upgrade_waiter
                    if wait and wait[:2] == (action, request) and type(accepted) is bool and not wait[2].done():
                        wait[2].set_result(accepted)
                elif port == 1 and size == CHANGE.size and not self.target:
                    self._change(data)
                elif port == 2 and size == RECEIPT.size and self.target:
                    serial, accepted = RECEIPT.unpack(data)
                    if serial == self.serial and self.pending and not self.pending.done():
                        # Commit before reading a new-policy heartbeat from the same TLS buffer.
                        if accepted and self.pending_policy:
                            self._apply(*self.pending_policy, False)
                            self._report()
                        self.policy_denied = not accepted
                        self.pending.set_result(accepted)
                elif port == 0 and size == HEALTH.size:
                    ready, count, limit, expires, self.remote_paused, self.remote_capacity = HEALTH.unpack(data)
                    self.remote_limit, self.remote_expiry = limit, expires
                    matches = (limit, expires) == self._policy()
                    if matches:
                        self.previous_policy = None
                    elif self.previous_policy and self._allowed():
                        matches = (limit, expires) == (self.config["limit"], self.previous_policy[0])
                    self.remote_ready = ready == 1 and matches
                    if not self.target:
                        self.active = count if count >= 0 else None
                    self.beats += 1
                    self.last = time.monotonic()
                    if not self.remote_ready:
                        self._clear()
                else:
                    break
        except (OSError, asyncio.IncompleteReadError, asyncio.TimeoutError, ValueError, TypeError):
            pass
        finally:
            if self.writer is writer:
                if self.pending and not self.pending.done():
                    self.pending.set_result(False)
                self.upgrade_supported = False
                if self.upgrade_waiter and not self.upgrade_waiter[2].done():
                    self.upgrade_waiter[2].set_result(False)
                self._drop_slots()
                self.sent_name = None
                self.writer = None
                self.previous_policy = None
                self.remote_ready = False
                self._clear()
            writer.close()
            self.tasks.discard(task)

    async def _connect(self):
        while not self.closed and not self.revoked:
            try:
                pair = await asyncio.wait_for(asyncio.open_connection(
                    self.config["target_ip"], self.config["target_port"], ssl=self.context), TIMEOUT)
                await self._link(*pair)
            except (OSError, asyncio.TimeoutError):
                pass
            await asyncio.sleep(1)

    async def close(self):
        self.closed = True
        if hasattr(self, "shutdown_runtime"):
            await self.shutdown_runtime()
        if self.plane is not None:
            self.plane.close()
        if self.listener:
            self.listener.close()
            await self.listener.wait_closed()
        if self.entry:
            self.entry.close()
        tasks = self.tasks.union(x for x in (self.worker, self.timer) if x)
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        self._clear()


async def serve(config, mode, *, shared_listener=False):
    service = Transit(config, mode)
    try:
        service._refresh()
        if service.target:
            if not shared_listener:
                service.listener = await asyncio.start_server(
                    service._link, config["target_ip"], config["target_port"],
                    ssl=service.context, ssl_handshake_timeout=TIMEOUT, backlog=16)
        else:
            if not config.get('control_only'):
                service.entry, _ = await asyncio.get_running_loop().create_datagram_endpoint(
                    lambda: _UDP(service._receive), local_addr=(config["entry_ip"], config["entry_port"]),
                    family=socket.AF_INET)
            if not service.miga and not config.get('control_only'):
                service.listener = await asyncio.start_server(
                    service._activation, config["entry_ip"], config["entry_port"], backlog=8)
            service.worker = asyncio.create_task(service._connect())
        service.timer = asyncio.create_task(service._tick())
        return service
    except BaseException:
        await service.close()
        raise

