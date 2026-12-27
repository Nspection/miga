import asyncio
import os
import socket
import ssl
from datetime import datetime, timedelta, timezone
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import miga_masque as m


class Frames(unittest.TestCase):
    def test_capsules(self):
        frames = [b"", b"data", b"a"*63, os.urandom(1100)]
        wire = b"\x03\x02xx" + b"".join(map(m.capsule, frames))
        for n in (1, 2, 19, 4096):
            parser = m.Capsules()
            self.assertEqual([p for i in range(0, len(wire), n)
                              for p in parser.feed(wire[i:i+n])], frames)
        self.assertEqual(m.decode(b"\x40\x00example"), b"example")
        self.assertIsNone(m.decode(b"\x04unknown"))
        for invalid in (b"\x00\x00", b"\x00\x01\xff", b"\x00\x7f\xff"):
            with self.assertRaises(ValueError):
                list(m.Capsules().feed(invalid))

    def test_binding(self):
        tickets = m.Tickets()
        token = tickets.issue("https_h2", lambda x: x)
        h = m.request("relay.test", token)
        for bad in [h+h, h[:-1], h[:4]+[(b":path", b"/other")]+h[5:]]:
            with self.assertRaises(m.Refused):
                m.parse(bad, "relay.test")
        with self.assertRaises(m.Refused):
            tickets.claim("https_h3", token, None)
        with self.assertRaises(m.Refused):
            tickets.claim("https_h2", token, None)
        other = tickets.issue("https_h3", lambda x: x)
        with patch.object(m.time, "monotonic", return_value=1e14):
            with self.assertRaises(m.Refused):
                tickets.claim("https_h3", other, None)


class Wire(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.cert = str(Path(tmp.name)/"cert.pem")
        self.key = str(Path(tmp.name)/"key.pem")
        certificate(self.cert, self.key)
        with socket.socket() as s:
            s.bind(("127.0.0.1",0))
            self.port = s.getsockname()[1]
        self.tickets = m.Tickets()

    async def exchange(self, connect, path):
        received = asyncio.Queue()
        token = self.tickets.issue(path, lambda endpoint: endpoint.send)
        async with m.listen("127.0.0.1", self.port, "relay.test", self.cert, self.key, self.tickets):
            async with connect("127.0.0.1", self.port, "relay.test", token,
                               received.put_nowait, self.cert) as channel:
                for n in (1, 500, 1100):
                    data = os.urandom(n)
                    self.assertTrue(channel.send(data))
                    self.assertEqual(await asyncio.wait_for(received.get(), 2), data)
            self.assertNotIn(token, self.tickets.pending)
            with self.assertRaises(m.Refused):
                async with connect("127.0.0.1", self.port, "relay.test", token,
                                   received.put_nowait, self.cert):
                    self.fail("replay")

    async def test_h2(self):
        await self.exchange(m.connect_h2, "https_h2")

    async def test_h3(self):
        await self.exchange(m.connect_h3, "https_h3")

    async def test_occupied_udp(self):
        with socket.socket(type=socket.SOCK_DGRAM) as s:
            s.bind(("127.0.0.1", self.port))
            with self.assertRaises(OSError):
                async with m.listen("127.0.0.1", self.port, "relay.test",
                                    self.cert, self.key, self.tickets):
                    self.fail("occupied")
            with socket.socket() as tcp:
                tcp.bind(("127.0.0.1", self.port))


def certificate(cert, key):
    private = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME, "relay.test")])
    now = datetime.now(timezone.utc)
    value = (x509.CertificateBuilder().subject_name(name).issuer_name(name)
             .public_key(private.public_key()).serial_number(x509.random_serial_number())
             .not_valid_before(now-timedelta(hours=1)).not_valid_after(now+timedelta(hours=1))
             .add_extension(x509.SubjectAlternativeName([x509.DNSName("relay.test")]), critical=False)
             .sign(private, hashes.SHA256()))
    Path(cert).write_bytes(value.public_bytes(serialization.Encoding.PEM))
    Path(key).write_bytes(private.private_bytes(serialization.Encoding.PEM,
                          serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
