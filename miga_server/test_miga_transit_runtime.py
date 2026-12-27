"""Managed runtime over pinned Linux loopback sockets and separate databases."""
import asyncio
import json
import os
import secrets
import socket
import sqlite3
import tempfile
import time
import unittest
from pathlib import Path

import miga_transit as tr
import miga_transit_runtime as runtime
from miga_transport import RouteTransport
from miga_transport_state import TransportState


class Managed(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.rid = secrets.token_hex(16)
        self.policy = dict(revision=1, flags=0, limit=1, expiry=0, capacity=1)
        self.target = self.mirror = None
        self.peer = dict(self.policy)
        self.nodes = []
        self.loop = asyncio.get_running_loop()
        self.echo, _ = await self.loop.create_datagram_endpoint(
            lambda: tr._UDP(lambda d, a: self.echo.sendto(d, a)), local_addr=("127.0.0.2", 0))
        self.addCleanup(self.echo.close)
        self.port = self.echo.get_extra_info("sockname")[1]
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.setblocking(False)
        self.addCleanup(self.s.close)
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            sock.bind(("127.0.0.3", 0))
            self.entry = sock.getsockname()

    async def node(self, target, modes, protocol="miga", index=0):
        role, other = ("target", "mirror") if target else ("mirror", "target")
        db = sqlite3.connect(self.root / (role + ".db"))
        self.addCleanup(db.close)
        db.row_factory = sqlite3.Row
        db.execute("CREATE TABLE IF NOT EXISTS access_routes(id TEXT PRIMARY KEY,revoked INT,disabled INT,expires_at INT)")
        db.execute("INSERT OR IGNORE INTO access_routes VALUES(?,0,0,0)", (self.rid,))
        state = TransportState(db)
        state.set_initial(self.rid, "auto")
        db.commit()
        setting = state.setting(self.rid)
        ctl = RouteTransport(self.rid, secrets.token_hex(16), setting["mode"], setting["revision"],
                             generation=setting["generation"])
        policy = self.policy if target else self.peer

        def sync(revision, flags, limit, expiry):
            self.peer.update(revision=revision, flags=flags, limit=limit, expiry=expiry)
            return True

        config = dict(route_id=self.rid, target_ip="127.0.0.2", target_port=24432 + index,
                      protocol=protocol, limit=1, expires_at=0, runtime="/unused",
                      transport=ctl, transport_state=state, transport_control=lambda: not policy["flags"] & 6,
                      transport_policy=lambda: (policy["revision"], policy["flags"] == 1, policy["expiry"]),
                      transport_local_state=lambda: dict(policy), transport_sync_state=sync,
                      state=lambda: (policy["flags"], 1), sync_state=lambda flags: None,
                      status=lambda: dict(time=time.time(), paused=False, active={}, ports=[self.port]))
        if target:
            config.update(source_ip="127.37.0.2", mirror_ip=self.entry[0], ports=[[self.port, self.port]])
        else:
            config.update(entry_ip=self.entry[0], entry_port=self.entry[1] + index)
        c = tr.install(role, config, tr.generate(self.rid, self.root / other), self.root / role)
        link = await runtime.start(c, role, dict(modes=modes))
        self.addAsyncCleanup(link.close)
        return link

    async def wait(self, condition):
        for _ in range(160):
            if condition():
                return
            await asyncio.sleep(.05)
        self.fail(str([n.transport_status() for n in (self.target, self.mirror)]))

    async def exchange(self):
        packet = self.port.to_bytes(2, "big") + secrets.token_bytes(1500)
        self.s.sendto(packet, self.entry)
        self.assertEqual(await asyncio.wait_for(self.loop.sock_recv(self.s, 4096), 2), packet)

    async def test_activation_reconnect_and_revoke(self):
        self.target = await self.node(True, ["tls", "auto"])
        self.mirror = await self.node(False, ["tls", "auto"])
        await self.wait(self.target.prepare_issue)
        self.assertFalse(self.target._ready())
        self.policy.update(flags=1)
        await self.wait(lambda: self.target._ready() and self.mirror._ready())
        await self.exchange()
        previous = self.target.plane.current
        previous.link.close()
        self.assertFalse(self.target._ready())
        await self.wait(lambda: self.target._ready() and self.mirror._ready())
        self.assertIsNot(self.target.plane.current, previous)
        await self.exchange()
        self.target.plane.controller.deny("policy_pending")
        self.assertFalse(self.target._ready())
        await self.wait(lambda: self.target._ready() and self.mirror._ready())
        await self.exchange()
        self.policy.update(flags=3, revision=2)
        self.assertTrue(await self.target.update(1, 0, True))
        self.assertFalse(self.mirror._ready())
        self.assertFalse(self.target._ready())

    async def awg(self, protocol):
        async def activation(reader, writer):
            try:
                writer.write(await reader.readline())
                await writer.drain()
                await reader.read()
            finally:
                writer.close()

        sock, _ = await self.loop.create_datagram_endpoint(
            lambda: tr._UDP(lambda d, a: sock.sendto(d, a)), local_addr=("127.0.0.1", self.port))
        self.addCleanup(sock.close)
        self.policy.update(flags=1)
        self.peer.update(flags=1)
        async with await asyncio.start_server(activation, "127.0.0.1", self.port):
            self.target = await self.node(True, ["tls", "auto"], protocol)
            self.mirror = await self.node(False, ["tls", "auto"], protocol)
            await self.wait(lambda: self.target._ready() and self.mirror._ready())
            reader, writer = await asyncio.open_connection(*self.entry)
            try:
                writer.write(b"activate\n")
                self.assertEqual(await asyncio.wait_for(reader.readline(), 3), b"activate\n")
                data = secrets.token_bytes(1500)
                self.s.sendto(data, self.entry)
                self.assertEqual(await asyncio.wait_for(self.loop.sock_recv(self.s, 4096), 3), data)
                self.policy.update(revision=2, flags=3)
                self.assertTrue(await self.target.update(1, 0, True))
                self.assertEqual(await asyncio.wait_for(reader.read(), 3), b"")
            finally:
                writer.close()

    async def test_awg2_fixed_target(self):
        await self.awg("awg2")

    async def test_awg31_fixed_target(self):
        await self.awg("awg31")

    async def test_independent_recovery(self):
        self.policy.update(flags=1)
        self.peer.update(flags=1)
        routes = []
        count = int(os.environ.get("MIGA_LAB_ROUTES", "4"))
        if os.environ.get("MIGA_LAB_PERF") == "1":
            # Use the daemon's normal loop without per-task traceback capture.
            self.loop.set_debug(False)
        print("lab routes", count, "asyncio debug", self.loop.get_debug(), flush=True)
        for index in range(count):
            self.rid = secrets.token_hex(16)
            self.target = await self.node(True, ["tls", "auto"], index=index)
            self.mirror = await self.node(False, ["tls", "auto"], index=index)
            routes.append((self.target, self.mirror))
        await self.wait(lambda: all(node._ready() for pair in routes for node in pair))
        healthy = routes[0][0].plane.current
        fds = len(os.listdir("/proc/self/fd"))
        started = time.monotonic()
        for target, _ in routes[1:]:
            target.plane.current.link.close()
        for _ in range(5):
            await self.exchange()
            await asyncio.sleep(.05)
        await self.wait(lambda: all(node._ready() for pair in routes for node in pair))
        self.assertIs(healthy, routes[0][0].plane.current)
        await asyncio.sleep(.4)
        after = len(os.listdir("/proc/self/fd"))
        self.assertLessEqual(after, fds + 3)
        print(count, "routes,", count-1, "control resets, fd before/after", fds, after,
              "elapsed including settle", round(time.monotonic()-started, 3))

    async def test_bad_profile_never_silently_enables_paths(self):
        path = self.root / "transport.json"
        path.write_text(json.dumps({"defaults": {"modes": ["unknown"]}}))
        self.assertIsNone(runtime.profile(self.root, {"route_id": self.rid}, "mirror"))
        self.assertEqual(runtime.capabilities(self.root), [])
        with self.assertRaises(ValueError):
            runtime.profile(self.root, {"transport_draft": True}, "target")
