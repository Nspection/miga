import asyncio
import unittest
from types import SimpleNamespace

from miga_relay import BUFFER, Candidate, DatagramPipe, RelayPlane
from miga_transit import FRAME
from miga_transport import RouteTransport


class Framing(unittest.TestCase):
    def test_reorder_replay_and_bounds(self):
        frames, received = [], []
        pipe = DatagramPipe(lambda f: frames.append(f) or True, received.append, lambda: True)
        packet = bytes(range(255))*256
        self.assertTrue(pipe.send(packet))
        for f in reversed(frames):
            pipe.receive(f)
            pipe.receive(f)
        self.assertEqual(received, [packet])
        self.assertFalse(pipe.send(bytes(65514)))
        for _ in range(20):
            pipe.send(packet)
            pipe.receive(frames[-1])
        self.assertLessEqual(pipe.total, BUFFER)
        pipe.close()
        self.assertEqual(pipe.total, 0)

    def test_late_fragment_and_denial(self):
        frames, received = [], []
        now, allowed = 0, True
        pipe = DatagramPipe(lambda f: frames.append(f) or True, received.append,
                            lambda: allowed, clock=lambda: now)
        pipe.send(bytes(1400))
        pipe.receive(frames[0])
        now = 2
        pipe.receive(frames[1])
        allowed = False
        pipe.receive(frames[0])
        self.assertFalse(pipe.send(b"x"))
        self.assertEqual(received, [])


class Gate(unittest.IsolatedAsyncioTestCase):
    async def test_probe_switch_and_revoke(self):
        path, session = "tls", "s"
        link = SimpleNamespace(route="r", closed=False)
        a, b = [RelayPlane(RouteTransport("r", boot, "tls")) for boot in ("a", "b")]
        received = []

        async def route(flow, port, data, origin):
            received.append(data)

        b.attach(SimpleNamespace(config={"route_id": "r"}, _route=route))
        src = Candidate(a, link, path, session, lambda f: dst.pipe.receive(f) or True)
        dst = Candidate(b, link, path, session, lambda f: src.pipe.receive(f) or True)
        self.addCleanup(src.close)
        self.addCleanup(dst.close)
        frame = FRAME.pack(1, 41000, 1) + b"x"
        self.assertFalse(a.send(frame))
        for candidate in (src, dst):
            self.assertTrue(await candidate.measure())
            self.assertTrue(candidate.activate(1))
            c = candidate.controller
            self.assertFalse(candidate.ready())
            c.refresh_local(1, allowed=True)
            self.assertTrue(c.confirm_peer(c.challenge(path, session, 1)))
        self.assertTrue(a.send(frame))
        await asyncio.sleep(0)
        self.assertEqual(received, [b"x"])
        self.assertTrue(a.send(frame))
        b.controller.deny(revoked=True)
        await asyncio.sleep(0)
        self.assertEqual(received, [b"x"])
        link.closed = True
        self.assertFalse(a.send(frame))


class Recovery(unittest.IsolatedAsyncioTestCase):
    def site(self, target, mode="tls"):
        import sqlite3
        from miga_relay import Switch
        from miga_transport_state import TransportState
        db = sqlite3.connect(":memory:")
        self.addCleanup(db.close)
        db.row_factory = sqlite3.Row
        db.executescript("""CREATE TABLE access_routes(id TEXT,revoked INT,disabled INT,expires_at INT);
                          INSERT INTO access_routes VALUES('r',0,0,0);""")
        state = TransportState(db)
        with db:
            state.set_initial("r", mode)
        plane = RelayPlane(RouteTransport("r", str(target), mode))
        plane.attach(SimpleNamespace(config={"route_id": "r"}, target=target, closed=False))
        return Switch(plane, state, lambda: (1, True, 0))

    async def test_lost_ack_and_restart(self):
        for phase in ("prepare", "barrier", "commit", "finish"):
            target, mirror = self.site(True), self.site(False)

            async def request(op, decision):
                self.assertEqual(op, "reconcile")
                return mirror.reconcile_mirror(decision)

            for site in (target, mirror):
                site.state.prepare("r", "s", "target", 0, "tls", "tls")
                site.controller.trial = "https"
                if phase != "prepare":
                    site.state.barrier("r", "s", local=True, peer=True)
            if phase in ("commit", "finish"):
                target.state.commit("r", "s")
            if phase == "finish":
                mirror.state.commit("r", "s")
                mirror.state.peer_commit("r", "s")
            link = SimpleNamespace(route="r", request=request)
            await target.recover(link)
            await target.recover(link)
            for site in (target, mirror):
                self.assertIsNone(site.state.pending("r"))
                self.assertFalse(site.plane.ready())
                self.assertEqual(site.controller.trial, "https")
                self.assertEqual(site.state.setting("r")["generation"],
                                 int(phase in ("commit", "finish")))

    async def test_auto_failover_preserves_unavailable_manual_trial(self):
        target, mirror = self.site(True, "auto"), self.site(False, "auto")
        finished = asyncio.Event()

        async def request(operation, payload):
            result = mirror.handlers()[operation](payload)
            if operation == "finish":
                finished.set()
            return result

        link = SimpleNamespace(route="r", closed=False, request=request)
        for site in (target, mirror):
            for path in ("miga", "tls"):
                candidate = Candidate(site.plane, link, path, path, lambda _: True)
                self.addCleanup(candidate.close)
                site.candidates[path] = candidate
                site.controller.report(path, "ready", rtt=10, full_size=True, control=True, session=path)

        self.assertTrue(await target.select())
        self.assertEqual(target.controller.active, ("miga", "miga"))
        finished.clear()
        receipt = target.state.request_mode("r", "manual-request", "owner", 0, "https")
        for site in (target, mirror):
            site.controller.trial = "https"
            for _ in range(3):
                site.controller.report("miga", "miss", full_size=True, session="miga")
        task = asyncio.create_task(target.supervise(link))
        try:
            await asyncio.wait_for(finished.wait(), 1)
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)

        self.assertEqual(target.state.mode_request("manual-request"), receipt)
        for site in (target, mirror):
            self.assertEqual(site.controller.trial, "https")
            self.assertEqual(site.controller.active, ("tls", "tls"))
            setting = site.state.setting("r")
            self.assertEqual((setting["mode"], setting["revision"], setting["generation"]), ("auto", 0, 2))
            site.refresh()
            self.assertTrue(site.controller.confirm_peer(site.controller.challenge("tls", "tls", 1)))
            self.assertTrue(site.plane.ready())
