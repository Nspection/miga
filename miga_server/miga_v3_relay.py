"""One Linux MIGA 3.0 candidate connected to its route controller over private IPC."""

import asyncio
import re
import socket
import struct
import time
from dataclasses import dataclass, field


MAX_FRAME = 65507 - 24 - 28 - 1
PROBE_REQUEST = b"\0\0\0\0?"
PROBE_REPLY = b"\0\0\0\0!"


@dataclass(frozen=True, repr=False)
class V3Credentials:
    """Fresh credentials scoped to one authenticated route, generation and candidate."""

    candidate: bytes
    server_key: bytes
    secret: bytes = field(repr=False)
    private_key: bytes = field(default=b"", repr=False)

    def config(self, role):
        required = ((self.candidate, 16), (self.server_key, 32), (self.secret, 32))
        if role == "responder":
            required += ((self.private_key, 32),)
        elif role != "initiator" or self.private_key:
            raise ValueError("invalid_v3_role")
        if any(len(value) != length or not any(value) for value, length in required):
            raise ValueError("invalid_v3_credentials")
        return b"\x01" + self.server_key + self.secret + self.candidate + self.private_key


class V3Offer:
    """Exchange public offers on the already authenticated route control link."""

    def __init__(self, role, route, generation, candidate):
        from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey

        if (role not in ("initiator", "responder") or not re.fullmatch(r"[0-9a-f]{32}", route)
                or not re.fullmatch(r"[0-9a-f]{32}", candidate) or not int(candidate, 16)
                or type(generation) is not int or not 0 < generation < 2**64):
            raise ValueError("invalid_v3_offer_scope")
        self.role = role
        self.candidate = bytes.fromhex(candidate)
        self._scope = bytes.fromhex(route) + struct.pack("!Q", generation) + self.candidate
        self._exchange = X25519PrivateKey.generate()
        self._noise = X25519PrivateKey.generate() if role == "responder" else None

    @staticmethod
    def _public(private):
        from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

        return private.public_key().public_bytes(Encoding.Raw, PublicFormat.Raw)

    def public(self):
        if self._exchange is None:
            raise ValueError("v3_offer_consumed")
        offer = {"exchange": self._public(self._exchange).hex()}
        if self._noise is not None:
            offer["noise"] = self._public(self._noise).hex()
        return offer

    def finish(self, peer):
        from cryptography.hazmat.primitives import hashes, serialization
        from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PublicKey
        from cryptography.hazmat.primitives.kdf.hkdf import HKDF

        if self._exchange is None:
            raise ValueError("v3_offer_consumed")
        exchange, noise = self._exchange, self._noise
        self._exchange = self._noise = None
        keys = {"exchange", "noise"} if self.role == "initiator" else {"exchange"}
        if (type(peer) is not dict or peer.keys() != keys or
                any(type(key) is not str or not re.fullmatch(r"[0-9a-f]{64}", key) for key in peer.values())):
            raise ValueError("invalid_v3_peer_offer")
        own_exchange, peer_exchange = self._public(exchange), bytes.fromhex(peer["exchange"])
        if self.role == "initiator":
            server_key = bytes.fromhex(peer["noise"])
            transcript = own_exchange + peer_exchange + server_key
            private_key = b""
        else:
            server_key = self._public(noise)
            transcript = peer_exchange + own_exchange + server_key
            private_key = noise.private_bytes(serialization.Encoding.Raw, serialization.PrivateFormat.Raw,
                                              serialization.NoEncryption())
        if not any(server_key) or own_exchange == peer_exchange:
            raise ValueError("invalid_v3_peer_key")
        shared = exchange.exchange(X25519PublicKey.from_public_bytes(peer_exchange))
        secret = HKDF(algorithm=hashes.SHA256(), length=32, salt=None,
                      info=b"miga-access/transit-v3/1\0" + self._scope + transcript).derive(shared)
        return V3Credentials(self.candidate, server_key, secret, private_key)


class V3Relay:
    def __init__(self, helper, role, udp, credentials, receive, timeout=6):
        self.helper = str(helper)
        self.role = role
        self.udp = udp
        self.credentials = credentials
        self.receive = receive
        self.timeout = timeout
        self.closed = False
        self.drops = 0
        self.session = None
        self._sock = self._proc = self._loop = self._ready = None
        self._enabled_until = 0

    async def __aenter__(self):
        if self._loop is not None or self.closed:
            raise RuntimeError("v3_relay_already_opened")
        config = self.credentials.config(self.role)
        self._loop = asyncio.get_running_loop()
        self._ready = self._loop.create_future()
        self._sock, child = socket.socketpair(socket.AF_UNIX, socket.SOCK_SEQPACKET)
        self._sock.setblocking(False)
        try:
            try:
                self._proc = await asyncio.create_subprocess_exec(
                    self.helper, self.role, str(child.fileno()), str(self.udp.fileno()),
                    stdin=asyncio.subprocess.DEVNULL, stdout=asyncio.subprocess.DEVNULL,
                    pass_fds=(child.fileno(), self.udp.fileno()),
                )
            finally:
                child.close()
            if not self._write(config):
                raise ConnectionError("v3_config_failed")
            self._loop.add_reader(self._sock, self._read)
            self.session = await asyncio.wait_for(self._ready, self.timeout)
            if self.closed:
                raise ConnectionError("v3_candidate_closed")
            return self
        except BaseException:
            await self.aclose()
            raise

    async def __aexit__(self, *_):
        await self.aclose()

    def _write(self, frame):
        if self.closed or self._sock is None:
            return False
        try:
            return self._sock.send(frame) == len(frame)
        except BlockingIOError:
            self.drops += 1
            return False
        except OSError:
            self.close()
            return False

    def _read(self):
        if self.closed:
            return
        for _ in range(32):
            try:
                frame = self._sock.recv(MAX_FRAME + 1)
            except BlockingIOError:
                return
            except OSError:
                frame = b""
            if not frame:
                if not self._ready.done():
                    self._ready.set_exception(ConnectionError("v3_candidate_closed"))
                self.close()
                return
            if frame[0:1] == b"R" and len(frame) == 17 and not self._ready.done():
                self._ready.set_result(frame[1:].hex())
            elif frame[0:1] == b"P" and len(frame) == 1501 and frame[1:6] == PROBE_REQUEST:
                self.receive(PROBE_REPLY + frame[6:])
            elif frame[0:1] == b"D" and len(frame) > 1 and time.monotonic_ns() < self._enabled_until:
                self.receive(frame[1:])
            if self.closed:
                return

    def authorize_until(self, deadline_ns):
        """Refresh after checking both route leases and the active generation/session."""
        if self.session is None or self.closed:
            return False
        now = time.monotonic_ns()
        deadline_ns = min(deadline_ns, now + 500_000_000)
        if deadline_ns <= now:
            self.fence()
            return False
        if not self._write(b"E" + struct.pack("!Q", deadline_ns)):
            self._enabled_until = 0
            return False
        self._enabled_until = deadline_ns
        return True

    def fence(self):
        self._enabled_until = 0
        if self.session is not None and not self._write(b"X"):
            self.close()

    def send(self, data):
        if self.session is None or self.closed or not 0 < len(data) <= MAX_FRAME:
            return False
        if len(data) == 1500 and data.startswith(PROBE_REQUEST):
            return self._write(b"P" + data)
        return time.monotonic_ns() < self._enabled_until and self._write(b"D" + data)

    def close(self):
        if self.closed:
            return
        self.closed = True
        self._enabled_until = 0
        if self._sock is not None:
            self._loop.remove_reader(self._sock)
            self._sock.close()
        if self._ready is not None and not self._ready.done():
            self._ready.cancel()

    async def aclose(self):
        self.close()
        if self._proc is None:
            return
        try:
            await asyncio.wait_for(self._proc.wait(), 1)
        except asyncio.TimeoutError:
            try:
                self._proc.kill()
            except ProcessLookupError:
                pass
            await self._proc.wait()
