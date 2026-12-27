"""Restricted CONNECT-UDP for transit. Loaded only when the HTTPS profile is enabled.

A caller provisions one ingress per route via the authenticated control channel.
No address is resolved from a request. A ticket is consumed before any payload
is delivered. The endpoint is never a general-purpose UDP proxy.
"""
import asyncio
import secrets
import ssl
import time
from contextlib import asynccontextmanager

from h2.config import H2Configuration
from h2.connection import H2Connection
from h2.events import (ConnectionTerminated, DataReceived, RemoteSettingsChanged,
                       RequestReceived, ResponseReceived, StreamEnded, StreamReset)
from h2.exceptions import H2Error
from h2.settings import SettingCodes

MAX_DATAGRAM = 1100
MAX_CAPSULE = 8192
QUEUE = 64
TIMEOUT = 5
PATH = b"/.well-known/masque/udp/127.0.0.1/4242/"
CAPSULE = (b"capsule-protocol", b"?1")


class Refused(PermissionError):
    """Authenticated denial. Never treat this as network loss."""


def capsule(data):
    """RFC 9297 type 0, RFC 9298 context ID 0."""
    length = len(data) + 1
    if not 1 <= length <= MAX_DATAGRAM + 1:
        raise ValueError("datagram_size")
    size = bytes([length]) if length < 64 else (length | 0x4000).to_bytes(2, "big")
    return b"\0" + size + b"\0" + data


def _number(data, pos):
    if pos >= len(data):
        return None
    end = pos + (1 << (data[pos] >> 6))
    if end > len(data):
        return None
    return int.from_bytes(data[pos:end], "big") & ((1 << (8 * (end-pos) - 2)) - 1), end


class Capsules:
    def __init__(self):
        self.buffer = bytearray()

    def feed(self, data):
        self.buffer.extend(data)
        while self.buffer:
            kind = _number(self.buffer, 0)
            length = kind and _number(self.buffer, kind[1])
            if not length:
                return
            size, pos = length
            if size > MAX_CAPSULE:
                raise ValueError("oversize_capsule")
            if len(self.buffer) < pos + size:
                return
            body = bytes(self.buffer[pos:pos + size])
            del self.buffer[:pos + size]
            if not kind[0]:
                packet = decode(body)
                if packet is not None:
                    yield packet


def decode(body):
    context = _number(body, 0)
    if not context or len(body) - context[1] > MAX_DATAGRAM:
        raise ValueError("invalid_http_datagram")
    if context[0] == 0:
        return body[context[1]:]


def request(authority, ticket):
    return [(b":method", b"CONNECT"), (b":protocol", b"connect-udp"),
            (b":scheme", b"https"), (b":authority", authority.encode("ascii")),
            (b":path", PATH), CAPSULE, (b"authorization", b"Bearer " + ticket)]


def parse(headers, authority):
    values = dict(headers)
    auth = values.get(b"authorization", b"")
    if len(values) != len(headers) or not auth.startswith(b"Bearer "):
        raise Refused()
    token = auth[7:]
    if len(token) != 43 or any(values.get(k) != v for k, v in request(authority, token)):
        raise Refused()
    return token


def accepted(headers):
    fields = dict(headers)
    if (len(fields) != len(headers) or fields.get(b":status") != b"200"
            or fields.get(CAPSULE[0]) != CAPSULE[1]):
        raise Refused()


class Tickets:
    """One-use admission; the supplied factory captures only its authorized route."""
    def __init__(self):
        self.pending = {}

    def issue(self, protocol, factory):
        now = time.monotonic()
        self.pending = {k: v for k, v in self.pending.items() if v[0] > now}
        if len(self.pending) >= 128:
            raise Refused()
        token = secrets.token_urlsafe(32).encode("ascii")
        self.pending[token] = (now + TIMEOUT, protocol, factory)
        return token

    def claim(self, protocol, token, endpoint):
        row = self.pending.pop(token, None)
        if not row or row[0] <= time.monotonic() or protocol != row[1]:
            raise Refused()
        return row[2](endpoint)


class Endpoint:
    """Receive callbacks must be synchronous, bounded and check route authorization."""
    def __init__(self, authority, tickets=None):
        self.authority = authority
        self.tickets = tickets
        self.on_data = None
        self.ready = asyncio.Event()
        self.settings = asyncio.Event()
        self.closed = False
        self.drops = 0
        self.timer = asyncio.get_running_loop().call_later(TIMEOUT, self.close)

    def admit(self, headers):
        if self.ready.is_set() or self.closed:
            raise Refused()
        if self.tickets is None:
            accepted(headers)
        else:
            token = parse(headers, self.authority)
            self.on_data = self.tickets.claim(self.path, token, self)
            if not callable(self.on_data):
                raise Refused()
        self.timer.cancel()
        self.ready.set()

    def receive(self, data):
        if not self.closed and self.ready.is_set() and data is not None:
            self.on_data(data)

    def close(self):
        self.closed = True
        self.timer.cancel()
        self.settings.set()
        self.ready.set()

    async def opened(self):
        await asyncio.wait_for(self.ready.wait(), TIMEOUT)
        if self.closed:
            raise Refused()


class H2(Endpoint):
    path = "https_h2"

    def __init__(self, authority, reader, writer, tickets=None):
        super().__init__(authority, tickets)
        self.reader, self.writer = reader, writer
        self.h2 = H2Connection(H2Configuration(client_side=tickets is None))
        self.capsules = Capsules()
        self.stream = 1
        self.task = asyncio.create_task(self.run())

    def flush(self):
        data = self.h2.data_to_send()
        if data:
            self.writer.write(data)

    def send(self, data):
        if self.closed or not self.ready.is_set():
            return False
        frame = capsule(data)
        if (self.writer.transport.get_write_buffer_size() >= 65536 or
                self.h2.local_flow_control_window(self.stream) < len(frame)):
            self.drops += 1
            return False
        self.h2.send_data(self.stream, frame)
        self.flush()
        return True

    async def connect(self, ticket, callback):
        self.on_data = callback
        await asyncio.wait_for(self.settings.wait(), TIMEOUT)
        if self.closed:
            raise ConnectionError("no_h2_settings")
        self.h2.send_headers(self.stream, request(self.authority, ticket))
        self.flush()
        await self.opened()

    def close(self):
        super().close()
        self.writer.close()

    async def run(self):
        try:
            if self.writer.get_extra_info("ssl_object").selected_alpn_protocol() != "h2":
                return
            self.h2.initiate_connection()
            if self.tickets is not None:
                self.h2.update_settings({SettingCodes.ENABLE_CONNECT_PROTOCOL: 1,
                                         SettingCodes.MAX_CONCURRENT_STREAMS: 1})
            self.flush()
            while not self.closed:
                raw = await self.reader.read(16384)
                if not raw:
                    break
                for event in self.h2.receive_data(raw):
                    if isinstance(event, RemoteSettingsChanged):
                        if self.h2.remote_settings.enable_connect_protocol:
                            self.settings.set()
                    elif isinstance(event, (RequestReceived, ResponseReceived)):
                        if event.stream_id != self.stream or event.stream_ended:
                            raise Refused()
                        self.admit(event.headers)
                        if self.tickets is not None:
                            self.h2.send_headers(self.stream, [(b":status", b"200"), CAPSULE])
                    elif isinstance(event, DataReceived):
                        if event.stream_id != self.stream or not self.ready.is_set():
                            raise Refused()
                        for packet in self.capsules.feed(event.data):
                            self.receive(packet)
                        self.h2.acknowledge_received_data(event.flow_controlled_length, self.stream)
                    elif isinstance(event, (StreamEnded, StreamReset, ConnectionTerminated)):
                        return
                self.flush()
                await asyncio.wait_for(self.writer.drain(), TIMEOUT)
        except (Refused, H2Error, OSError, ValueError, asyncio.TimeoutError):
            pass
        finally:
            self.close()


def tls_context(cert=None, key=None, ca=None):
    if cert:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain(cert, key)
    else:
        ctx = ssl.create_default_context(cafile=ca)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_3
    ctx.set_alpn_protocols(["h2"])
    return ctx


@asynccontextmanager
async def connect_h2(address, port, domain, ticket, receive, ca=None):
    reader, writer = await asyncio.wait_for(asyncio.open_connection(
        address, port, ssl=tls_context(ca=ca), server_hostname=domain), TIMEOUT)
    channel = H2(domain, reader, writer)
    try:
        await channel.connect(ticket, receive)
        yield channel
    finally:
        channel.close()
        await channel.task

from aioquic.asyncio import QuicConnectionProtocol, connect, serve
from aioquic.h3.connection import H3Connection, Setting
from aioquic.h3.events import (DatagramReceived, HeadersReceived,
                                DataReceived as H3Data)
from aioquic.quic.configuration import QuicConfiguration
from aioquic.quic.events import (HandshakeCompleted, ProtocolNegotiated,
                                  ConnectionTerminated as QuicEnd, StreamReset as Reset)


class _Datagrams(H3Connection):
    # aioquic 1.3 exposes datagrams and WebTransport as one toggle. Only
    # negotiate HTTP Datagrams here. This is not a WebTransport server.
    def _get_local_settings(self):
        settings = super()._get_local_settings()
        settings[Setting.H3_DATAGRAM] = 1
        return settings


class H3(Endpoint):
    path = "https_h3"

    def __init__(self, authority, protocol, tickets):
        super().__init__(authority, tickets)
        self.protocol = protocol
        self.stream = 0

    def close(self):
        if not self.closed:
            super().close()
            self.protocol.close()

    def send(self, data):
        if self.closed or not self.ready.is_set():
            return False
        if len(data) > MAX_DATAGRAM:
            raise ValueError("datagram_size")
        if len(self.protocol._quic._datagrams_pending) >= QUEUE:
            self.drops += 1
            return False
        self.protocol.http.send_datagram(self.stream, b"\0" + data)
        self.protocol.transmit()
        return True

    async def connect(self, ticket, callback):
        self.on_data = callback
        await asyncio.wait_for(self.settings.wait(), TIMEOUT)
        if self.closed:
            raise ConnectionError("no_h3_settings")
        self.protocol.http.send_headers(self.stream, request(self.authority, ticket))
        self.protocol.transmit()
        await self.opened()


class Protocol(QuicConnectionProtocol):
    def __init__(self, *args, domain, tickets=None, **kwargs):
        super().__init__(*args, **kwargs)
        self.http = None
        self.connected = False
        self.endpoint = H3(domain, self, tickets)

    def quic_event_received(self, event):
        endpoint = self.endpoint
        if isinstance(event, QuicEnd):
            Endpoint.close(endpoint)
            return
        if isinstance(event, ProtocolNegotiated):
            if event.alpn_protocol != "h3":
                endpoint.close()
                return
            self.http = _Datagrams(self._quic)
        if isinstance(event, HandshakeCompleted):
            self.connected = True
        if isinstance(event, Reset) and event.stream_id == endpoint.stream:
            endpoint.close()
        if self.http is None or endpoint.closed:
            return
        try:
            events = self.http.handle_event(event)
            if self.connected and self.http.received_settings is not None:
                settings = self.http.received_settings
                if (settings.get(Setting.H3_DATAGRAM) != 1 or
                        (endpoint.tickets is None and settings.get(Setting.ENABLE_CONNECT_PROTOCOL) != 1)):
                    raise Refused()
                endpoint.settings.set()
            for item in events:
                if isinstance(item, HeadersReceived):
                    if (not self.connected or item.stream_id != endpoint.stream
                            or item.stream_ended):
                        raise Refused()
                    endpoint.admit(item.headers)
                    if endpoint.tickets is not None:
                        self.http.send_headers(item.stream_id, [(b":status", b"200"), CAPSULE])
                elif isinstance(item, DatagramReceived):
                    if item.stream_id == endpoint.stream and endpoint.settings.is_set():
                        endpoint.receive(decode(item.data))
                elif isinstance(item, H3Data) and (item.data or item.stream_ended):
                    raise Refused()
        except (ValueError, Refused):
            endpoint.close()


def quic_config(domain, cert=None, key=None, ca=None):
    cfg = QuicConfiguration(is_client=not cert, alpn_protocols=["h3"],
                            server_name=domain, max_datagram_frame_size=1200,
                            max_data=131072, max_stream_data=32768, idle_timeout=15)
    if cert:
        cfg.load_cert_chain(cert, key)
    else:
        cfg.verify_mode = ssl.CERT_REQUIRED
        if ca:
            cfg.load_verify_locations(cafile=ca)
    return cfg


@asynccontextmanager
async def connect_h3(address, port, domain, ticket, receive, ca=None):
    async with connect(address, port, configuration=quic_config(domain, ca=ca),
                       create_protocol=lambda *a, **k: Protocol(*a, domain=domain, **k),
                       wait_connected=False) as protocol:
        try:
            protocol.transmit()
            await asyncio.wait_for(protocol.wait_connected(), TIMEOUT)
            await protocol.endpoint.connect(ticket, receive)
            yield protocol.endpoint
        finally:
            protocol.endpoint.close()


@asynccontextmanager
async def listen(address, port, domain, cert, key, tickets):
    """Dedicated IP only. Fail the entire bind if either port is occupied."""
    tcp = await asyncio.start_server(
        lambda r, w: H2(domain, r, w, tickets), address, port,
        ssl=tls_context(cert, key), ssl_handshake_timeout=TIMEOUT,
        start_serving=False)
    try:
        udp = await serve(address, port, configuration=quic_config(domain, cert, key),
                          create_protocol=lambda *a, **k: Protocol(*a, domain=domain,
                                                                  tickets=tickets, **k),
                          retry=True)
        try:
            await tcp.start_serving()
            yield
        finally:
            udp.close()
    finally:
        tcp.close()
        await tcp.wait_closed()
