"""Per-route endpoints for an explicitly provisioned pair of current servers."""
import asyncio
import secrets
from contextlib import AsyncExitStack

from miga_relay import Candidate, ControlLink
from miga_transport import MODES


class Paths:
    """Single authenticated peer. Never share candidate or pending state across routes."""
    def __init__(self, switch, reader, writer, config, *, tickets=None, handlers=None, v3=None):
        self.switch = switch
        self.tasks = set()
        self.sessions = {}
        self.stack = AsyncExitStack()
        self.resources = {}
        self.tickets = tickets
        self.v3 = v3
        self.closed = False
        self.failed = asyncio.Event()
        operations = switch.handlers()
        if switch.plane.service.target and tickets is not None:
            operations["https_offer"] = self._offer
        if switch.plane.service.target:
            operations["tls_offer"] = self._tls_offer
        if switch.plane.service.target and v3:
            operations["v3_offer"] = self._v3_offer
        if handlers:
            if operations.keys() & handlers.keys():
                raise ValueError("reserved_operation")
            operations.update(handlers)
        self.link = ControlLink(reader, writer, config, operations)

    def spawn(self, job):
        task = asyncio.create_task(job)
        self.tasks.add(task)
        task.add_done_callback(self._done)
        return task

    def _done(self, task):
        self.tasks.discard(task)
        if not task.cancelled() and task.exception() is not None and not self.closed:
            self.failed.set()
            self.link.close()

    def _permitted(self, path):
        return (not self.closed and not self.link.closed and self.switch.preflight()
                and path in self.switch.controller.probe_paths()
                and path in self.switch.available)

    def _attach(self, path, session, ep):
        if not self._permitted(path) or self.sessions.get(path) != session:
            raise PermissionError("expired_offer")
        previous = self.switch.candidates.get(session)
        if previous:
            raise PermissionError("duplicate_session")
        candidate = Candidate(self.switch.plane, self.link, path, session, ep.send)
        self.switch.candidates[session] = candidate
        self.spawn(self.switch.monitor(candidate))
        return candidate.pipe.receive

    def _reserve(self, path, session):
        previous = self.switch.candidates.get(self.sessions.get(path))
        if previous:
            if self.switch.plane.current is previous and previous.ready():
                raise PermissionError("current_path")
            previous.close()
            del self.switch.candidates[previous.session]
        self.sessions[path] = session

    def _offer(self, path):
        if path not in ("https_h3", "https_h2") or not self._permitted(path):
            return None
        session = secrets.token_hex(16)
        self._reserve(path, session)
        ticket = self.tickets.issue(path, lambda ep: self._attach(path, session, ep))
        return [session, ticket.decode("ascii")]

    async def https(self, path, ip, port, domain, ca=None):
        from miga_masque import connect_h2, connect_h3
        if path not in ("https_h3", "https_h2") or not self._permitted(path):
            raise PermissionError("path_unavailable")
        offer = await self.link.request("https_offer", path)
        if not offer:
            self.switch.controller.deny()
            raise PermissionError("path_denied")
        session, ticket = offer
        self._reserve(path, session)
        connect = connect_h3 if path == "https_h3" else connect_h2

        def deliver(packet):
            candidate = self.switch.candidates.get(session)
            if candidate and candidate.link is self.link:
                candidate.pipe.receive(packet)

        ep = await self.resource(session).enter_async_context(connect(ip, port, domain, ticket.encode("ascii"), deliver, ca))
        self._attach(path, session, ep)
        return session

    def _tls_offer(self, _):
        if not self._permitted("tls"):
            return None
        session = secrets.token_hex(16)
        self._reserve("tls", session)
        return session

    async def accept_tls(self, reader, writer):
        session = self.sessions.get("tls")
        try:
            if not session or not self._permitted("tls") or session in self.switch.candidates:
                raise PermissionError("unsolicited_data")
            await TLSData(self, reader, writer).start(session)
        except (asyncio.IncompleteReadError, asyncio.TimeoutError, OSError, ValueError):
            writer.close()

    async def tls(self, ip, port):
        if not self._permitted("tls"):
            raise PermissionError("path_unavailable")
        session = await self.link.request("tls_offer", None)
        if not session:
            raise PermissionError("path_denied")
        self._reserve("tls", session)
        ctx = tls_data_context(self.switch.plane.service.config, False)
        reader, writer = await asyncio.wait_for(asyncio.open_connection(ip, port, ssl=ctx), 5)
        try:
            await TLSData(self, reader, writer).start(session)
        except BaseException:
            writer.close()
            raise
        return session

    def _v3_offer(self, offer):
        from miga_v3_relay import V3Offer
        session, generation, public = offer
        if (not self._permitted("miga") or self.sessions.get("miga") or
                generation != self.switch.controller.generation + 1):
            return None
        server = V3Offer("responder", self.link.route, generation, session)
        result = server.public()
        credentials = server.finish(public)
        self._reserve("miga", session)
        self.spawn(self._respond(session, credentials))
        return result

    async def _respond(self, session, credentials):
        try:
            await self._open_v3("responder", session, credentials)
        except (OSError, asyncio.TimeoutError):
            if self.sessions.get("miga") == session:
                self.sessions.pop("miga", None)

    async def release(self, path, session):
        if self.sessions.get(path) != session:
            return
        candidate = self.switch.candidates.pop(session, None)
        if candidate:
            candidate.close()
        self.sessions.pop(path, None)
        resource = self.resources.pop(session, None)
        if resource:
            await resource.aclose()

    def resource(self, session):
        self.resources[session] = stack = AsyncExitStack()
        return stack

    async def _open_v3(self, role, session, credentials):
        from miga_v3_relay import V3Relay
        helper, udp = self.v3
        ep = await self.resource(session).enter_async_context(
            V3Relay(helper, role, udp, credentials, lambda _: None))
        if not self._permitted("miga") or self.sessions.get("miga") != session:
            raise PermissionError("expired_offer")
        candidate = Candidate.from_v3(self.switch.plane, self.link, session, ep)
        self.switch.candidates[session] = candidate
        self.spawn(self.switch.monitor(candidate))

    async def miga(self):
        from miga_v3_relay import V3Offer
        if not self.v3 or not self._permitted("miga") or self.sessions.get("miga"):
            raise PermissionError("path_unavailable")
        session = secrets.token_hex(16)
        generation = self.switch.controller.generation + 1
        client = V3Offer("initiator", self.link.route, generation, session)
        peer = await self.link.request("v3_offer", [session, generation, client.public()])
        if not peer:
            raise PermissionError("refused_offer")
        self._reserve("miga", session)
        await self._open_v3("initiator", session, client.finish(peer))
        return session

    async def run(self):
        try:
            if self.switch.plane.service.target:
                self.spawn(self.switch.supervise(self.link))
            await self.link.task
        finally:
            await self.close()

    async def close(self):
        if self.closed:
            return
        self.closed = True
        self.link.close()
        for session in self.sessions.values():
            candidate = self.switch.candidates.get(session)
            if candidate and candidate.link is self.link:
                candidate.close()
                del self.switch.candidates[session]
        tasks = list(self.tasks)
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        for resource in self.resources.values():
            await resource.aclose()
        await self.stack.aclose()



TLS_DATA = "miga-transit-data/1"


def tls_data_context(config, target):
    from miga_transit import _tls
    ctx = _tls(config, target)
    ctx.set_alpn_protocols([TLS_DATA])
    return ctx


class TLSData:
    """Extended D socket. One connection per session with an independent control link."""
    def __init__(self, paths, reader, writer):
        self.reader, self.writer = reader, writer
        self.service = paths.switch.plane.service
        self.paths = paths
        self.closed = False
        tls = writer.get_extra_info("ssl_object")
        if (not tls or tls.selected_alpn_protocol() != TLS_DATA
                or tls.getpeercert(True) != self.service.pin):
            self.close()
            raise PermissionError("wrong_data_peer")

    async def start(self, session):
        header = b"D" + self.service.ident + bytes.fromhex(session)
        if self.service.target:
            hello = await asyncio.wait_for(self.reader.readexactly(len(header)), 5)
            if not secrets.compare_digest(header, hello):
                raise PermissionError("wrong_data_session")
            self.writer.write(header)
        else:
            self.writer.write(header)
            if not secrets.compare_digest(header, await asyncio.wait_for(self.reader.readexactly(len(header)), 5)):
                raise PermissionError("wrong_data_session")
        self.paths._attach("tls", session, self)
        self.candidate = self.paths.switch.candidates[session]
        self.candidate.pipe = self
        self.paths.spawn(self.read())

    def close(self):
        self.closed = True
        self.writer.close()

    def send(self, frame):
        from miga_transit import FRAME
        if self.closed or self.writer.is_closing() or self.writer.transport.get_write_buffer_size() > 262144:
            return False
        if frame[:4] == bytes(4):
            self.writer.write(FRAME.pack(0, 8, len(frame)) + frame)
        elif self.candidate.ready():
            self.writer.write(frame)
        else:
            return False
        return True

    async def read(self):
        from miga_transit import FRAME, MAX_PACKET
        try:
            while not self.closed:
                header = await self.reader.readexactly(FRAME.size)
                flow, port, size = FRAME.unpack(header)
                if not 0 < size <= MAX_PACKET or (not flow and (port != 8 or size != 1500)):
                    break
                payload = await asyncio.wait_for(self.reader.readexactly(size), 5)
                if not flow and payload[:4] != bytes(4):
                    break
                self.candidate._packet(header + payload if flow else payload)
        except (OSError, asyncio.TimeoutError, asyncio.IncompleteReadError):
            pass
        finally:
            self.close()
            if self.paths.switch.candidates.get(self.candidate.session) is self.candidate:
                self.candidate.controller.report("tls", "network", session=self.candidate.session)
