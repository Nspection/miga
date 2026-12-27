import asyncio
import itertools
import sqlite3
from pathlib import Path
import tempfile
import unittest

import miga_access as access
from miga_transport import RouteTransport
from miga_transport_state import TransportConflict, TransportState
from test_miga_access import node, request


class Clock:
    def __init__(self):
        self.now = 0
        self.utc = 1_800_000_000

    def tick(self, seconds):
        self.now += seconds
        self.utc += seconds


class RouteTransportTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.route = self.controller("auto")

    def controller(self, mode):
        return RouteTransport("test-route", "test-boot", mode,
                              clock=lambda: self.clock.now, wall=lambda: self.clock.utc)

    @staticmethod
    def ready(route, path, session=None):
        route.report(path, "ready", rtt=10, full_size=True, control=True, session=session or path)

    def test_initial_priority_with_every_availability_combination(self):
        paths = ("miga", "https_h3", "tls")
        for availability in itertools.product((False, True), repeat=len(paths)):
            with self.subTest(availability=availability):
                route = self.controller("auto")
                available = [path for path, works in zip(paths, availability) if works]
                for path in available:
                    self.ready(route, path)
                self.assertEqual(route.choose(), next(iter(available), None))

    def test_manual_is_restricted_and_https_can_use_h2(self):
        self.route = self.controller("https")
        for path in ("miga", "tls"):
            self.ready(self.route, path)
        self.assertIsNone(self.route.choose())
        self.ready(self.route, "https_h2")
        self.assertEqual(self.route.choose(), "https_h2")
        self.ready(self.route, "https_h3")
        self.assertEqual(self.route.choose(), "https_h3")

    def test_physical_path_needs_full_size_and_control(self):
        for full_size, control in ((False, False), (False, True), (True, False)):
            self.route.report("miga", "ready", rtt=10, full_size=full_size, control=control, session="session")
            self.assertIsNone(self.route.choose())
        self.ready(self.route, "miga", "session")
        self.assertTrue(self.route.allow_committed("miga", "session", 1))
        self.route.report("miga", "miss", full_size=True, session="session")
        self.assertIsNone(self.route.active)

    def test_late_duplicate_and_loss_metrics(self):
        for index in range(20):
            probe = self.route.start_probe("tls", "session")
            self.clock.tick(.9 if index < 3 else .03)
            self.assertEqual(self.route.finish_probe("tls", probe, reply=True), index >= 3)
            self.assertFalse(self.route.finish_probe("tls", probe, reply=True))
            self.clock.tick(.1)
        stats = self.route.inspect()["measurements"]["tls"]
        self.assertEqual(stats["samples"], 20)
        self.assertEqual(stats["loss"], .15)
        self.assertAlmostEqual(stats["p95_ms"], 30)
        self.clock.tick(4)
        self.assertIsNone(self.route.inspect()["measurements"]["tls"])

    def test_recovery_requires_five_full_successes_after_hold_down(self):
        self.ready(self.route, "tls")
        self.assertTrue(self.route.allow_committed("tls", "tls", 1))
        for index in range(20):
            self.clock.tick(1)
            self.ready(self.route, "tls")
            self.route.report("miga", "ready", rtt=10, full_size=index >= 16, control=True, session="miga")
        self.assertEqual(self.route.choose(), "tls")
        self.clock.tick(1)
        self.ready(self.route, "miga")
        self.assertEqual(self.route.choose(), "miga")

    def test_candidate_trust_failure_does_not_become_global_fallback(self):
        self.route.report("miga", "trust", session="bad-cert")
        self.ready(self.route, "tls")
        self.assertIsNone(self.route.choose())
        self.route = self.controller("auto")
        self.ready(self.route, "tls")
        self.assertTrue(self.route.allow_committed("tls", "tls", 1))
        self.route.report("miga", "trust", session="bad-cert")
        self.assertEqual(self.route.choose(), "tls")
        self.route.report("tls", "trust", session="tls")
        self.assertIsNone(self.route.choose())

    def test_data_gate_fences_replays_and_expired_rights(self):
        self.ready(self.route, "tls")
        self.assertTrue(self.route.allow_committed("tls", "tls", 1))
        self.assertTrue(self.route.refresh_local(7, allowed=True))
        self.assertFalse(self.route.can_forward("tls", "tls"))
        challenge = self.route.challenge("tls", "tls", 7)
        self.assertFalse(self.route.confirm_peer(dict(challenge, route="other")))
        self.assertTrue(self.route.confirm_peer(challenge))
        self.assertFalse(self.route.confirm_peer(challenge))
        self.assertTrue(self.route.can_forward("tls", "tls"))
        self.assertFalse(self.route.can_forward("tls", "old-session"))
        self.clock.tick(.5)
        self.assertFalse(self.route.can_forward("tls", "tls"))
        self.clock.tick(4)
        delayed = self.route.challenge("tls", "tls", 7)
        self.clock.tick(.6)
        self.ready(self.route, "tls")
        self.assertTrue(self.route.refresh_local(7, allowed=True))
        self.assertFalse(self.route.confirm_peer(delayed))
        self.assertFalse(self.route.can_forward("tls", "tls"))
        self.assertTrue(self.route.confirm_peer(self.route.challenge("tls", "tls", 7)))
        self.assertTrue(self.route.can_forward("tls", "tls"))
        self.route.deny("revoked", revoked=True)
        self.assertFalse(self.route.refresh_local(8, allowed=True))
        self.assertFalse(self.route.allow_committed("tls", "tls", 2))

    def test_clock_rewind_cannot_revive_observed_expiry(self):
        expires = self.clock.utc + 1
        self.ready(self.route, "tls")
        self.assertTrue(self.route.allow_committed("tls", "tls", 1))
        self.assertTrue(self.route.refresh_local(1, allowed=True, expires_at=expires))
        self.assertTrue(self.route.confirm_peer(self.route.challenge("tls", "tls", 1)))
        self.clock.utc += 5
        self.assertFalse(self.route.can_forward("tls", "tls"))
        self.clock.utc -= 10
        self.assertFalse(self.route.refresh_local(1, allowed=True, expires_at=expires))


class TransportJournalTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.path = Path(self.tmp.name) / "test.sqlite3"
        self.open()
        with self.db:
            self.db.execute("CREATE TABLE access_routes(id TEXT, revoked INTEGER, disabled INTEGER, expires_at INTEGER)")
            self.db.execute("INSERT INTO access_routes VALUES ('route', 0, 0, 0)")

    def open(self):
        self.db = sqlite3.connect(self.path)
        self.db.row_factory = sqlite3.Row
        self.store = TransportState(self.db)

    def tearDown(self):
        self.db.close()
        self.tmp.cleanup()

    def test_barrier_durable_and_retries_cannot_consume_another_generation(self):
        args = ("route", "request", "owner", 0, "auto", "miga")
        first = self.store.prepare(*args, setting_change=True)
        self.assertEqual(first["generation"], 1)
        self.assertEqual(self.store.prepare(*args, setting_change=True), first)
        with self.assertRaisesRegex(TransportConflict, "transport_change_pending"):
            self.store.prepare("route", "other", "owner", 0, "tls", "tls")
        self.store.barrier("route", "request", local=True)
        with self.assertRaisesRegex(TransportConflict, "transport_barrier_pending"):
            self.store.commit("route", "request")
        self.db.close()
        self.open()
        self.assertEqual(self.store.pending("route")["local_barrier"], 1)
        self.store.barrier("route", "request", peer=True)
        committed = self.store.commit("route", "request")
        self.assertEqual(self.store.commit("route", "request"), committed)
        self.assertEqual(self.store.peer_commit("route", "request")["phase"], "peer_committed")
        self.assertEqual(self.store.setting("route")["revision"], 1)
        self.assertEqual(self.store.setting("route")["mode"], "auto")
        self.assertIsNone(self.store.pending("route"))
        phases = [row[0] for row in self.db.execute("SELECT phase FROM access_transport_events ORDER BY sequence")]
        self.assertEqual(phases, ["prepared", "barrier", "barrier", "committed", "peer_committed"])

    def test_cancel_never_reuses_reserved_generation_and_revocation_wins(self):
        self.store.prepare("route", "first", "owner", 0, "tls", "tls")
        self.store.barrier("route", "first", local=True)
        self.store.cancel("route", "first")
        second = self.store.prepare("route", "second", "owner", 0, "tls", "tls")
        self.assertEqual(second["generation"], 2)
        self.store.barrier("route", "second", local=True, peer=True)
        with self.db:
            self.db.execute("UPDATE access_routes SET revoked=1 WHERE id='route'")
        with self.assertRaisesRegex(TransportConflict, "access_unavailable"):
            self.store.commit("route", "second")
        self.assertEqual(self.store.setting("route")["generation"], 0)


class TransportRpcTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.target = node(Path(self.tmp.name) / "target", "127.0.0.2")
        self.mirror = node(Path(self.tmp.name) / "mirror", "127.0.0.3")

    async def asyncTearDown(self):
        await self.target.close()
        await self.mirror.close()
        self.tmp.cleanup()

    @staticmethod
    def rpc(action, **params):
        return request("transport_v2", dict(version=2, action=action, **params))

    async def test_unavailable_manual_is_rejected_without_creating_and_legacy_defaults_to_tls(self):
        params = dict(name="test", protocol="miga", mirror_ip="127.0.0.3")
        with self.assertRaisesRegex(access.Error, "transport_unavailable"):
            await self.target.execute(self.rpc("create", params=params, mode="https"))
        self.assertEqual(self.target.sql("SELECT count(*) FROM access_routes").fetchone()[0], 0)
        legacy = await self.target.execute(request("create", params))
        detail = await self.target.execute(self.rpc("inspect", id=legacy["route_id"]))
        self.assertEqual(detail["mode"], "tls")
        self.assertIsNone(detail["path"])

    async def test_durable_issue_and_mode_rev_on_legacy_tls(self):
        create = self.rpc("create", params=dict(name="test", protocol="miga", mirror_ip="127.0.0.3"))
        offer = await self.target.execute(create)
        self.assertEqual(offer, await self.target.execute(create))
        rid = offer["offer"]["route_id"]
        reservation = await self.mirror.execute(request("reserve", offer["offer"]))
        commit = self.rpc("commit", params=reservation)
        pending = await self.target.execute(commit)
        self.assertEqual(pending["phase"], "commit_pending")
        self.assertEqual(pending, await self.target.execute(commit))
        early = await self.target.execute(self.rpc("status", id=rid, recover=True))
        self.assertNotIn("invitation", early)
        await self.target.close()
        self.target = access.Access(self.target.directory)
        for _ in range(40):
            await self.target.reconcile()
            await self.mirror.reconcile()
            if self.target.route(rid).get("transport_peer_issued"):
                break
            await asyncio.sleep(.08)
        result = await self.target.execute(self.rpc("status", id=rid, recover=True))
        self.assertEqual(result["phase"], "peer_issued")
        self.assertIn("invitation", result)
        self.assertEqual(self.target.sql("SELECT count(*) FROM clients").fetchone()[0], 1)
        detail = await self.target.execute(self.rpc("inspect", id=rid))
        self.assertEqual((detail["mode"], detail["path"]), ("auto", "tls"))
        change = self.rpc("set_mode", id=rid, mode="tls", revision=0)
        saved = await self.target.execute(change)
        self.assertEqual((saved["phase"], saved["revision"]), ("legacy_committed", 1))
        self.assertEqual(saved, await self.target.execute(change))
        with self.assertRaisesRegex(access.Error, "transport_revision_conflict"):
            await self.target.execute(self.rpc("set_mode", id=rid, mode="auto", revision=0))


if __name__ == "__main__":
    unittest.main()
