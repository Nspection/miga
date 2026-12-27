"""Loopback-only tests of the MIGA-37 transit module. No root or tun needed."""
import asyncio
import json
import socket
import tempfile
import time
import unittest
from pathlib import Path

import miga_transit as tr


def free(kind):
    with socket.socket(socket.AF_INET, kind) as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class Certificates(unittest.TestCase):
    def test_private_profile_and_route(self):
        import os
        from unittest.mock import patch
        from datetime import datetime, timezone, timedelta
        with tempfile.TemporaryDirectory() as tmp:
            conf = Path(tmp) / "openssl.cnf"
            conf.write_text("[req]\nx509_extensions=extra\n[extra]\nbasicConstraints=critical,CA:TRUE\n")
            with patch.dict(os.environ, OPENSSL_CONF=str(conf)):
                tr.self_test()
                rid = "a"*32
                pem = tr.generate(rid, tmp)
                tr.verify_identity(rid, pem)
                cert = tr.x509.load_pem_x509_certificate(pem.encode())
                self.assertEqual(len(cert.extensions), 3)
                self.assertFalse(cert.extensions.get_extension_for_class(tr.x509.BasicConstraints).value.ca)
                with self.assertRaisesRegex(ValueError, "certificate_invalid"):
                    tr.verify_identity("b"*32, pem)
                for offset, reason in [(-5, None), (5, None), (-310, "clock_skew"),
                                       (3651*86400, "certificate_expired")]:
                    with patch.object(tr, "datetime") as clock:
                        clock.now.return_value = datetime.now(timezone.utc) + timedelta(seconds=offset)
                        if reason:
                            with self.assertRaisesRegex(ValueError, reason):
                                tr.verify_identity(rid, pem)
                        else:
                            tr.verify_identity(rid, pem)


class Relay(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.rid = "ab"*16
        self.address = "127.37.1.1"
        self.loop = asyncio.get_running_loop()
        self.packets = asyncio.Queue()
        self.mirror_dir = self.root / "mirror"
        self.target_dir = self.root / "target"
        self.allowed = True
        self.services = []
        self.addAsyncCleanup(self.stop)
        self.sockets = []
        for _ in range(2):
            server, _ = await self.loop.create_datagram_endpoint(
                lambda: tr._UDP(lambda data, addr: self.packets.put_nowait((data, addr))),
                local_addr=("127.0.0.1", 0))
            self.sockets.append(server)
        self.ports = [s.get_extra_info("sockname")[1] for s in self.sockets]
        self.client = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.client.setblocking(False)
        self.client.bind(("127.0.0.1", 0))
        self.addCleanup(self.client.close)
        self.runtime = self.root / "status.json"
        self.state()
        self.master = dict(target_ip="127.0.0.1", target_port=free(socket.SOCK_STREAM),
                           route_id=self.rid, protocol="miga", expires_at=0, limit=1,
                           runtime=str(self.runtime))
        self.entry = ("127.0.0.1", free(socket.SOCK_DGRAM))

    def state(self, **extra):
        doc = dict(paused=False, time=int(time.time()), ports=self.ports, active={self.address: 1})
        doc.update(extra)
        self.runtime.write_text(json.dumps(doc))

    async def stop(self):
        for s in self.services:
            await s.close()
        for sock in self.sockets:
            sock.close()
        await asyncio.sleep(0)

    async def start(self, protocol="miga", wrong=False):
        self.master["protocol"] = protocol
        target = dict(self.master, source_ip=self.address, ports=[[self.ports[0]]*2])
        mirror = dict(self.master, entry_ip=self.entry[0], entry_port=self.entry[1])
        tc = tr.generate(self.rid, self.target_dir)
        mc = tr.generate(self.rid, self.mirror_dir)
        if wrong:
            tc = tr.generate(self.rid, self.root / "other")
        self.target_cfg = tr.install("target", target, mc, self.target_dir)
        self.mirror_cfg = tr.install("mirror", mirror, tc, self.mirror_dir)
        self.mirror_cfg["authorize"] = lambda: self.allowed
        self.target = await tr.serve(self.target_cfg, "target")
        self.services.append(self.target)
        self.mirror = await tr.serve(self.mirror_cfg, "mirror")
        self.services.append(self.mirror)
        self.state()
        if not wrong:
            self.assertTrue(await self.target.check())
            self.assertTrue(self.mirror.stats()["ready"])

    def send(self, index=0):
        prefix = self.ports[index].to_bytes(2, "big") if self.master["protocol"] == "miga" else b""
        self.client.sendto(prefix+b"test", self.entry)
        return prefix

    async def exchange(self, index=0):
        prefix = self.send(index)
        data, addr = await asyncio.wait_for(self.packets.get(), 1)
        self.assertEqual(data, b"test")
        self.assertEqual(addr[0], self.address)
        self.sockets[index].sendto(b"reply", addr)
        for _ in range(100):
            await asyncio.sleep(.01)
            try:
                data, sender = self.client.recvfrom(8192)
                break
            except BlockingIOError:
                pass
        self.assertEqual(data, prefix+b"reply")
        self.assertEqual(sender, self.entry)
        return addr

    async def blocked(self, index=0):
        self.send(index)
        with self.assertRaises(asyncio.TimeoutError):
            await asyncio.wait_for(self.packets.get(), .15)

    async def test_queued_health_cannot_reopen_expired_link(self):
        await self.start()
        writer = self.target.writer
        self.target.timer.cancel()
        self.target.last = time.monotonic() - tr.TIMEOUT - .1
        self.mirror._report()
        self.mirror._send(1, self.ports[0], b"stale")
        with self.assertRaises(asyncio.TimeoutError):
            await asyncio.wait_for(self.packets.get(), .25)
        self.assertIsNot(writer, self.target.writer)
        self.assertFalse(self.target.stats()["ready"])

    async def test_miga(self):
        await self.start()
        self.assertEqual(await self.exchange(), await self.exchange(1))
        self.assertEqual(self.mirror.stats()["active"], 1)
        self.assertEqual(self.mirror.stats()["rx_bytes"], 10)
        self.state(ports=self.ports[:1])
        await asyncio.sleep(.65)
        await self.blocked(1)
        await self.exchange()
        self.state(paused=True)
        await asyncio.sleep(.65)
        await self.blocked()
        self.assertIsNone(self.mirror.stats()["active"])
        self.state()
        self.assertTrue(await self.target.check())
        await self.exchange()
        await self.target.close()
        await self.blocked()
        self.assertFalse(self.mirror.stats()["ready"])

    async def test_awg_activation(self):
        async def echo(reader, writer):
            try:
                writer.write(await reader.readline())
                await writer.drain()
                await reader.read()
            finally:
                writer.close()

        async with await asyncio.start_server(echo, "127.0.0.1", self.ports[0]):
            await self.start("awg2")
            reader, writer = await asyncio.open_connection(*self.entry)
            try:
                writer.write(b"opaque activation request\n")
                self.assertEqual(await asyncio.wait_for(reader.readline(), 3), b"opaque activation request\n")
                await self.exchange()
                self.allowed = False
                self.assertEqual(await asyncio.wait_for(reader.read(), 3), b"")
            finally:
                writer.close()

    async def test_awg2(self):
        await self.start("awg2")
        await self.exchange()
        self.state(time=0)
        await asyncio.sleep(.65)
        await self.blocked()
        self.assertFalse(self.target.stats()["ready"])

    async def test_awg31(self):
        await self.start("awg31")
        await self.exchange()
        self.allowed = False
        await asyncio.sleep(.65)
        await self.blocked()
        self.assertFalse(self.target.stats()["ready"])
        self.allowed = True
        self.state()
        self.assertTrue(await self.target.check())
        await self.exchange()
        self.target.config["expires_at"] = int(time.time())
        await self.blocked()

    async def test_mismatch(self):
        old = self.loop.get_exception_handler()
        errors = []
        self.loop.set_exception_handler(lambda _, ctx: errors.append(ctx))
        try:
            await self.start(wrong=True)
            await self.blocked()
            self.assertFalse(self.mirror.stats()["ready"])
        finally:
            self.loop.set_exception_handler(old)
        self.assertTrue(all(isinstance(e.get("exception"), (ConnectionError, tr.ssl.SSLError)) for e in errors))

    async def test_bounded(self):
        await self.start()
        self.mirror.capacity = 1
        await self.exchange()
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as other:
            other.sendto(self.ports[0].to_bytes(2, "big")+b"new", self.entry)
        with self.assertRaises(asyncio.TimeoutError):
            await asyncio.wait_for(self.packets.get(), .15)
        self.assertEqual(self.mirror.stats()["drops"], 1)
        await self.exchange()

    async def test_expiry_keeps_awg_flow_and_lease(self):
        from unittest.mock import Mock
        await self.start("awg31")
        self.mirror.config["update"] = lambda *args: True
        reservation, client = Mock(), Mock()
        self.mirror.config["reserve"] = lambda: reservation
        token = bytes(range(16))
        self.assertTrue(await self.target.acquire(token, client))
        addr = await self.exchange()
        self.assertTrue(await self.target.update(1, int(time.time()) + 600, False))
        self.assertEqual(addr, await self.exchange())
        await asyncio.sleep(.65)
        self.assertEqual(addr, await self.exchange())
        self.assertIs(self.mirror.reserved[token], reservation)
        self.assertIs(self.target.granted[token], client)
        client.close.assert_not_called()
        reservation.close.assert_not_called()

    async def test_policy(self):
        await self.start("awg2")
        self.target.config["active"] = lambda: 1
        changed = []
        self.mirror.config["update"] = lambda *args: not changed.append(args)
        self.assertTrue(await self.target.update(3, 0, False))
        self.assertTrue(await self.target.check())
        self.assertEqual(self.mirror.stats()["active"], 1)
        await self.exchange()
        self.assertTrue(await self.target.update(3, 0, True))
        self.assertEqual(changed, [(3, 0, False), (3, 0, True)])
        await self.blocked()
        self.assertFalse(await self.target.update(3, 0, False))

    async def test_policy_denied(self):
        await self.start()
        self.assertFalse(await self.target.update(2, 0, False))
        await asyncio.sleep(.65)
        self.assertTrue(self.target.policy_denied)
        self.assertEqual(self.target.config["limit"], 1)
        await self.exchange()

    async def test_identity(self):
        with self.assertRaises(ValueError):
            tr.generate("../", self.root)
        cert = tr.generate(self.rid, self.mirror_dir)
        self.assertEqual(cert, tr.generate(self.rid, self.mirror_dir))
        cfg = dict(self.master, source_ip=self.address)
        tr.install("target", cfg, cert, self.target_dir)
        with self.assertRaises(ValueError):
            tr.install("target", cfg, tr.generate(self.rid, self.root / "new"), self.target_dir)
        tr.remove(self.rid, self.target_dir)
        self.assertFalse((self.target_dir / self.rid).exists())


if __name__ == "__main__":
    unittest.main()

