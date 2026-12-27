"""Transport-independent framing and route-pinned transit control, version 1."""
import asyncio
import collections
import json
import secrets
import ssl
import struct
import time
import weakref
from pathlib import Path

CONTROL = "miga-transit/1"
CHUNK = 1024
MAX_PACKET = 65513
HEADER = struct.Struct("!QHH")
MAX_PENDING = 16
BUFFER = 256 * 1024


class DatagramPipe:
    """One authenticated session, one direction for each sequence space.

    Segment transit records before CONNECT-UDP. Never fragment a QUIC DATAGRAM.
    Reassembly is per session, gated again on completion, and bounded even
    when an entire train of last fragments is lost.
    """
    def __init__(self, send, receive, allowed, *, clock=time.monotonic):
        self.send_one = send
        self.deliver = receive
        self.allowed = allowed
        self.clock = clock
        self.seq = self.high = self.seen = self.total = 0
        self.pending = collections.OrderedDict()
        self.closed = False

    def close(self):
        self.closed = True
        self.pending.clear()
        self.total = 0

    def send(self, data):
        if self.closed or not self.allowed() or not 0 < len(data) <= MAX_PACKET:
            return False
        self.seq += 1
        for start in range(0, len(data), CHUNK):
            if not self.send_one(HEADER.pack(self.seq, start, len(data)) + data[start:start+CHUNK]):
                return False
        return True

    def _drop(self, seq):
        _, n, _ = self.pending.pop(seq)
        self.total -= n

    def receive(self, frame):
        if self.closed or not self.allowed() or len(frame) <= HEADER.size:
            return
        seq, start, size = HEADER.unpack_from(frame)
        if (not seq or size > MAX_PACKET or start >= size or start % CHUNK or
                len(frame) != HEADER.size + min(CHUNK, size-start)):
            return
        if seq <= self.high and (self.high - seq >= 128 or self.seen & (1 << (self.high-seq))):
            return
        now = self.clock()
        while self.pending and next(iter(self.pending.values()))[0] <= now:
            self._drop(next(iter(self.pending)))
        if seq not in self.pending:
            while self.total + size > BUFFER or len(self.pending) >= MAX_PENDING:
                self._drop(next(iter(self.pending)))
            self.pending[seq] = (now + 1, size, {})
            self.total += size
        _, expected, fragments = self.pending[seq]
        if size != expected or start in fragments:
            return
        fragments[start] = frame[HEADER.size:]
        if len(fragments) != (size + CHUNK - 1)//CHUNK:
            return
        self._drop(seq)
        if seq > self.high:
            self.seen = (self.seen << min(128, seq-self.high)) & ((1 << 128)-1)
            self.high = seq
        self.seen |= 1 << (self.high-seq)
        if self.allowed():
            self.deliver(b"".join(fragments[i] for i in range(0, size, CHUNK)))


def control_context(config, target):
    from miga_transit import _tls
    ctx = _tls(config, target)
    ctx.set_alpn_protocols([CONTROL, "miga-service/1"] if target else [CONTROL])
    return ctx


class ControlLink:
    """One pinned bidirectional service link with independent bounded requests.

    Commands belong to this connection. Delayed answers from a prior connection
    cannot satisfy a new request. Only named operations are dispatched.
    """
    def __init__(self, reader, writer, config, handlers):
        tls = writer.get_extra_info("ssl_object")
        pin = ssl.PEM_cert_to_DER_cert(Path(config["peer_cert"]).read_text("ascii"))
        if not tls or tls.selected_alpn_protocol() != CONTROL or tls.getpeercert(True) != pin:
            writer.close()
            raise PermissionError("transit_identity_mismatch")
        self.route = config["route_id"]
        self.reader, self.writer, self.handlers = reader, writer, handlers
        self.pending = {}
        self.serial = self.last = 0
        self.closed = False
        self.task = asyncio.create_task(self._loop())

    def close(self):
        if not self.closed:
            self.closed = True
            self.writer.close()
            for future in self.pending.values():
                if not future.done():
                    future.set_exception(ConnectionError("control_closed"))

    def _send(self, number, operation, payload):
        if self.closed or self.writer.transport.get_write_buffer_size() >= 65536:
            raise ConnectionError("control_backpressure")
        wire = json.dumps([self.route, number, operation, payload],
                          separators=(",", ":"), allow_nan=False).encode("ascii")
        if len(wire) > 8192:
            raise ValueError("oversize_control")
        self.writer.write(struct.pack("!H",len(wire))+wire)

    async def request(self, operation, payload, timeout=5):
        if len(self.pending) >= 16 or not operation:
            raise ConnectionError("control_busy")
        self.serial += 1
        number = self.serial
        future = asyncio.get_running_loop().create_future()
        self.pending[number] = future
        try:
            self._send(number, operation, payload)
            return await asyncio.wait_for(future, timeout)
        finally:
            self.pending.pop(number, None)

    async def _loop(self):
        try:
            while not self.closed:
                size, = struct.unpack("!H",await self.reader.readexactly(2))
                if not 0 < size <= 8192:
                    break
                document = json.loads(await asyncio.wait_for(self.reader.readexactly(size), 5))
                if type(document) is not list or len(document) != 4:
                    break
                rid, number, op, payload = document
                if rid != self.route or type(number) is not int or number < 1 or type(op) is not str:
                    break
                if not op:
                    pending = self.pending.get(number)
                    if pending and not pending.done():
                        pending.set_result(payload)
                    continue
                if number <= self.last or op not in self.handlers:
                    break
                self.last = number
                # Handlers must not block the event loop or perform nested RPC.
                reply = self.handlers[op](payload)
                self._send(number, "", reply)
        except (asyncio.IncompleteReadError, OSError, ValueError, KeyError, TypeError,
                RecursionError, asyncio.TimeoutError):
            pass
        finally:
            self.close()


def rights_handler(controller, policy, authorize):
    def check(probe):
        if not isinstance(probe, dict):
            raise ValueError("bad_probe")
        if not authorize():
            return None
        if not controller.active or probe.get("generation") != controller.generation:
            return False
        if (probe.get("route") != controller.route or
                probe.get("policy") != policy() or probe.get("generation") != controller.generation or
                controller.active != (probe.get("path"), probe.get("session"))):
            return None
        return probe
    return check


async def confirm_rights(link, controller, policy, path, session, *, current):
    challenge = controller.challenge(path, session, policy)
    if not challenge:
        return False
    try:
        reply = await link.request("rights", challenge)
        pending = controller.pending
        if not current() or not pending or pending[0] != challenge or controller.clock() >= pending[1] + 5:
            return False
        if reply is False:
            controller.peer = None
            return False
        if reply is None:
            controller.deny()
            return False
        return controller.confirm_peer(reply)
    finally:
        if controller.pending and controller.pending[0] == challenge:
            controller.pending = None



class RelayPlane:
    """Attach only to explicitly negotiated routes. No legacy data fallback."""
    def __init__(self, controller):
        self.controller = controller
        self.current = self.service = None

    def attach(self, service):
        if self.service is not None or service.config["route_id"] != self.controller.route:
            raise ValueError("unrelated_route")
        self.service = service

    def ready(self):
        return self.current is not None and self.current.ready()

    def send(self, frame):
        return self.ready() and self.current.pipe.send(frame)

    def close(self):
        if self.current:
            self.current.close()
        self.controller.fence("closed")


class PathProof:
    """Both ends prove their pinned identity inside a one-use CONNECT session."""
    def __init__(self, service, path, session):
        from cryptography import x509
        from cryptography.hazmat.primitives import hashes, serialization
        from cryptography.hazmat.primitives.asymmetric import ec
        self.algorithm = ec.ECDSA(hashes.SHA256())
        self.private = serialization.load_pem_private_key(Path(service.config["key"]).read_bytes(), None)
        self.peer = x509.load_der_x509_certificate(service.pin).public_key()
        self.prefix = json.dumps([CONTROL, service.config["route_id"], service.config["protocol"],
                                  path, session], separators=(",", ":")).encode("ascii")
        self.role = b"T" if service.target else b"M"
        self.other = b"M" if service.target else b"T"

    def reply(self, data):
        signature = self.private.sign(self.prefix + self.role + data[:40], self.algorithm)
        return data[:40] + bytes([len(signature)]) + signature + data[41 + len(signature):]

    def verify(self, challenge, data):
        from cryptography.exceptions import InvalidSignature
        if data[:40] != challenge[:40] or data[41 + data[40]:] != challenge[41 + data[40]:]:
            return False
        try:
            self.peer.verify(data[41:41 + data[40]], self.prefix + self.other + data[:40], self.algorithm)
            return True
        except InvalidSignature:
            return False


class Candidate:
    """Authenticated candidate. Only probes are allowed before bilateral commit."""
    def __init__(self, plane, link, path, session, send):
        if link.route != plane.controller.route or not session:
            raise ValueError("unrelated_candidate")
        self.plane, self.link = plane, link
        self.controller = plane.controller
        self.path, self.session = path, session
        self.pipe = DatagramPipe(send, self._packet, self.live)
        self.v3 = None
        self.proof = PathProof(plane.service, path, session) if path.startswith("https_") else None
        self.queue = asyncio.Queue(64)
        self.worker = self.probe = None
        self.generation = None

    @classmethod
    def from_v3(cls, plane, link, session, endpoint):
        if endpoint.closed or not endpoint.session:
            raise ValueError("closed_v3")
        candidate = cls(plane, link, "miga", session, endpoint.send)
        candidate.v3 = endpoint

        def receive(data):
            if data.startswith(b"\0\0\0\0!") and len(data) == 1500:
                candidate._packet(data)
            else:
                candidate.pipe.receive(data)

        endpoint.receive = receive
        return candidate

    def refresh_v3(self):
        if self.v3:
            if self.ready():
                _, local_deadline, expires = self.controller.local
                deadline = min(local_deadline, self.controller.peer[1])
                if expires:
                    deadline = min(deadline, self.controller.clock() + (expires - self.controller.wall()))
                self.v3.authorize_until(int(deadline * 1_000_000_000))
            else:
                self.v3.fence()

    def live(self):
        return (not self.link.closed and not self.controller.revoked and not self.controller.trust_failed
                and (not self.v3 or not self.v3.closed))

    def ready(self):
        return (self.live() and self.plane.current is self and self.generation == self.controller.generation
                and self.controller.can_forward(self.path, self.session))

    def activate(self, generation):
        if (self.pipe.closed or not self.live() or self.generation not in (None, generation) or
                not self.controller.allow_committed(self.path, self.session, generation)):
            return False
        if self.plane.current is not self:
            if self.plane.current:
                self.plane.current.close()
            self.plane.current = self
            self.worker = asyncio.create_task(self._deliver())
        self.generation = generation
        return True

    def close(self):
        self.pipe.close()
        if self.v3:
            self.v3.fence()
        if self.probe:
            self.probe[1].cancel()
        if self.worker:
            self.worker.cancel()
        if self.plane.current is self:
            self.plane.current = None

    async def measure(self):
        if self.probe or not self.live():
            return False
        token = self.controller.start_probe(self.path, self.session, full_size=True)
        if not token:
            return False
        data = token.encode("ascii") + struct.pack("!Q", self.generation or 0) + secrets.token_bytes(1455)
        future = asyncio.get_running_loop().create_future()
        self.probe = data, future
        reply = False
        try:
            sender = self.v3 or self.pipe
            if sender.send(b"\0\0\0\0?" + data):
                await asyncio.wait_for(future, .8)
                reply = self.live()
        except asyncio.TimeoutError:
            pass
        finally:
            self.probe = None
            timely = self.controller.finish_probe(self.path, token, reply=reply, control=self.live())
        return timely

    def _packet(self, frame):
        from miga_transit import FRAME, MAX_PACKET
        if len(frame) < FRAME.size:
            return
        flow, port, size = FRAME.unpack_from(frame)
        if not flow:
            if len(frame) == 1500:
                if frame[4] == 63:
                    data = frame[5:]
                    if self.proof:
                        data = self.proof.reply(data)
                    self.pipe.send(b"\0\0\0\0!" + data)
                elif frame[4] == 33 and self.probe and not self.probe[1].done():
                    challenge, future = self.probe
                    if frame[5:45] != challenge[:40]:
                        return
                    if self.proof and not self.proof.verify(challenge, frame[5:]):
                        self.controller.report(self.path, "trust", session=self.session)
                        self.close()
                    elif self.proof or frame[5:] == challenge:
                        future.set_result(True)
            return
        if self.ready() and 0 < size <= MAX_PACKET and len(frame) == FRAME.size + size:
            if self.queue.full():
                self.plane.service.drops += 1
            else:
                self.queue.put_nowait((flow, port, frame[FRAME.size:]))

    async def _deliver(self):
        while True:
            args = await self.queue.get()
            if self.ready():
                try:
                    await self.plane.service._route(*args, origin=self)
                except OSError:
                    self.plane.service.drops += 1



# Each Access daemon runs a single event loop. Never queue rights or revocation
# behind a measurement. Idle test loops must not retain other loops' semaphores.
_probe_slots = weakref.WeakValueDictionary()


class Switch:
    """Route-local half of a switch. Exchange barriers only on pinned control."""
    def __init__(self, plane, state, policy):
        self.plane, self.state, self.policy = plane, state, policy
        self.controller = plane.controller
        self.route = self.controller.route
        self.candidates = {}
        self.preflight = self.refresh
        self.available = set(self.controller.windows)
        self.lock = asyncio.Lock()
        self.manual = None
        self.first_until = 0
        self.first_paths = set()

    def refresh(self):
        revision, allowed, expires = self.policy()
        return self.controller.refresh_local(revision, allowed=allowed, expires_at=expires)

    def _candidate(self, request):
        candidate = self.candidates.get(request)
        if not candidate or not candidate.live() or candidate.pipe.closed or not self.refresh():
            raise PermissionError("unavailable_candidate")
        if not self.controller.usable(candidate.path, request):
            raise PermissionError("unverified_candidate")
        return candidate

    def prepare(self, session, generation=None, *, manual=None, transaction=None):
        candidate = self._candidate(session)
        mode = manual["mode"] if manual else self.controller.mode
        actor = manual["actor"] if manual else "target"
        revision = self.controller.revision
        if manual and (mode != getattr(self.controller, "trial", None) or
                       manual["base_revision"] != revision):
            raise ValueError("unapproved_mode")
        transaction = transaction or (secrets.token_hex(16) if manual else session)
        # A preference change may keep the one currently authorized session.
        # No old session is ever activated under a new generation.
        retain = candidate.generation is not None
        if retain:
            if (not manual or not candidate.ready()
                    or generation not in (None, candidate.generation)):
                raise PermissionError("spent_session")
            generation = candidate.generation
        op = self.state.prepare(self.route, transaction, actor, revision, mode, candidate.path,
                                retain=retain,
                                generation=generation, setting_change=bool(manual),
                                mode_request=manual["request"] if manual and self.plane.service.target else None)
        if op["phase"] not in ("prepared", "barrier"):
            raise ValueError("stale_switch")
        if not retain:
            self.controller.fence()
            if self.plane.current:
                self.plane.current.refresh_v3()
        self.state.barrier(self.route, transaction, local=True)
        return [transaction, candidate.path, op["generation"], revision, session, manual]

    def accept(self, proof):
        transaction, path, generation, revision, session, manual = proof
        if self._candidate(session).path != path or revision != self.controller.revision:
            raise ValueError("wrong_switch")
        if self.prepare(session, generation, manual=manual, transaction=transaction) != proof:
            raise ValueError("wrong_generation")
        self.state.barrier(self.route, transaction, peer=True)
        return proof

    def validate(self, proof):
        request, path, generation, revision, session, manual = proof
        candidate = self._candidate(session)
        op = self.state.get(request)
        if (not op or op["route"] != self.route or op["generation"] != generation
                or op["path"] != path or candidate.path != path or revision != self.controller.revision
                or op["base_revision"] != revision or bool(op["setting_change"]) != bool(manual)
                or (not manual and session != request)):
            raise ValueError("wrong_switch")
        return candidate

    def commit(self, proof):
        self.validate(proof)
        self.state.barrier(self.route, proof[0], peer=True)
        self.state.commit(self.route, proof[0])
        return proof

    def finish(self, proof):
        candidate = self.validate(proof)
        saved = self.state.setting(self.route)
        if saved["generation"] != proof[2]:
            raise ValueError("stale_commit")
        self.state.peer_commit(self.route, proof[0])
        self.controller.setting(saved["mode"], saved["revision"])
        if proof[5]:
            self.controller.trial = None
        if not candidate.activate(proof[2]):
            raise PermissionError("activation_refused")
        return proof

    async def change(self, request, manual=None):
        link = self._candidate(request).link
        proof = self.prepare(request, manual=manual)
        if await link.request("barrier", proof) != proof:
            raise PermissionError("barrier_refused")
        self.commit(proof)
        if await link.request("commit", proof) != proof:
            raise PermissionError("commit_refused")
        if await link.request("finish", proof) != proof:
            raise PermissionError("finish_refused")
        self.finish(proof)

    def probed(self, session):
        candidate = self.candidates.get(session)
        return bool(candidate and candidate.live() and not candidate.pipe.closed and self.preflight()
                    and self.controller.usable(candidate.path, session))

    def usable(self, session):
        candidate = self.candidates.get(session)
        return bool(candidate and candidate.live() and not candidate.pipe.closed and self.refresh()
                    and self.controller.usable(candidate.path, session))

    @staticmethod
    def _decision(row):
        return [row["request"], row["path"], row["generation"], row["base_revision"],
                row["mode"], row["phase"]]

    def reconcile_mirror(self, decision):
        """Reconcile durable state only. A dead data session stays dead."""
        request, path, generation, revision, mode, phase = decision
        if phase not in ("prepared", "barrier", "committed") or not self.refresh():
            raise PermissionError("recovery_refused")
        op = self.state.get(request)
        if not op:
            if phase == "committed" or self.state.pending(self.route):
                raise ValueError("missing_peer_barrier")
            return "cancelled"
        if (op["route"] != self.route or self._decision(op)[:-1] != decision[:-1]
                or (not op["setting_change"] and op["actor"] != "target")):
            raise ValueError("recovery_conflict")
        self.controller.fence("reconciling")
        if phase != "committed":
            return self.state.cancel(self.route, request)["phase"]
        self.state.commit(self.route, request)
        result = self.state.peer_commit(self.route, request)["phase"]
        self.restore_setting(reset_trial=op["setting_change"])
        return result

    async def recover(self, link):
        op = self.state.pending(self.route)
        if not op:
            return
        if ((op["actor"] != "target" and not op["setting_change"]) or not self.refresh()
                or link.route != self.route or not self.plane.service.target):
            raise PermissionError("recovery_refused")
        self.controller.fence("reconciling")
        outcome = await link.request("reconcile", self._decision(op))
        if outcome == "cancelled" and op["phase"] in ("prepared", "barrier"):
            self.state.cancel(self.route, op["request"])
        elif outcome == "peer_committed" and op["phase"] == "committed":
            self.state.peer_commit(self.route, op["request"])
            self.restore_setting(reset_trial=op["setting_change"])
        else:
            raise ValueError("recovery_conflict")

    def restore_setting(self, *, reset_trial):
        saved = self.state.setting(self.route)
        self.controller.setting(saved["mode"], saved["revision"])
        self.controller.generation = saved["generation"]
        if reset_trial:
            self.controller.trial = None

    def handlers(self):
        operations = {"usable": self.usable,
                      "rights": rights_handler(self.controller, lambda: self.controller.local[0], self.refresh)}
        if not self.plane.service.target:
            operations.update(reconcile=self.reconcile_mirror, barrier=self.accept, commit=self.commit, finish=self.finish)
        return operations

    async def select(self):
        """Coordinator only. A blind retry of an interrupted commit is unsafe."""
        if not self.plane.service.target or not self.refresh() or self.state.pending(self.route):
            return False
        path = self.controller.choose()
        if not path:
            return False
        if time.monotonic() < self.first_until:
            from miga_transport import MODES
            order = MODES[self.controller.mode]
            if any(p in self.first_paths for p in order[:order.index(path)]):
                return False
        self.first_until = 0
        session = self.controller.windows[path].session
        candidate = self.candidates.get(session)
        if not candidate or not candidate.live() or candidate.pipe.closed:
            return False
        if self.controller.active == (path, session):
            return self.plane.ready()
        if candidate.generation is not None:
            return False  # A spent session cannot re-open under another generation.
        if await candidate.link.request("usable", session) is not True:
            return False
        if self.controller.choose() != path or self.controller.windows[path].session != session:
            return False
        await self.change(session)
        return True

    async def supervise(self, link):
        while not link.closed and not self.plane.service.closed:
            async with self.lock:
                if self.refresh():
                    if self.state.pending(self.route):
                        await self.recover(link)
                    receipt = self.state.pending_mode(self.route)
                    if receipt is None or receipt["phase"] == "selecting":
                        await self.select()
            await asyncio.sleep(.1)

    async def monitor(self, candidate):
        loop = asyncio.get_running_loop()
        slots = _probe_slots.setdefault(loop, asyncio.Semaphore(32))

        def live():
            return candidate.live() and not candidate.pipe.closed

        def current():
            return (live() and self.plane.current is candidate
                    and self.controller.active == (candidate.path, candidate.session)
                    and candidate.generation == self.controller.generation)

        async def probes():
            while live():
                if self.preflight():
                    async with slots:
                        if live() and self.preflight():
                            await candidate.measure()
                await asyncio.sleep(.2)

        async def peer_rights():
            while live():
                local = self.controller.local
                if current() and local and self.controller.clock() < local[1]:
                    await confirm_rights(candidate.link, self.controller, local[0],
                                         candidate.path, candidate.session, current=current)
                await asyncio.sleep(.15)

        async def local_rights():
            while live():
                if current():
                    self.refresh()
                candidate.refresh_v3()
                await asyncio.sleep(.15)

        tasks = [asyncio.create_task(job()) for job in (local_rights, peer_rights, probes)]
        try:
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        finally:
            for task in tasks:
                task.cancel()
            if candidate.v3:
                candidate.v3.fence()
            await asyncio.gather(*tasks, return_exceptions=True)
