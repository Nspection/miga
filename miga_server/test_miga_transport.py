import asyncio
import itertools
import json
import socket
import sqlite3
from pathlib import Path
import tempfile
import time
import unittest

import miga_access as access
import miga_transit as transit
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

    def test_full_size_loss_requires_three_consecutive_misses(self):
        self.ready(self.route, "miga")
        self.ready(self.route, "tls")
        self.assertTrue(self.route.allow_committed("miga", "miga", 1))

        def miss():
            probe = self.route.start_probe("miga", "miga", full_size=True)
            self.clock.tick(.81)
            self.assertFalse(self.route.finish_probe("miga", probe, reply=True))
            self.ready(self.route, "tls")

        miss()
        self.assertEqual(self.route.active, ("miga", "miga"))
        self.assertEqual(self.route.choose(), "miga")
        self.ready(self.route, "miga")
        for _ in range(2):
            miss()
            self.assertEqual(self.route.active, ("miga", "miga"))
        miss()
        self.assertIsNone(self.route.active)
        self.assertEqual(self.route.reason, "working_size_failed")
        self.assertEqual(self.route.choose(), "tls")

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

    def test_selecting_receipt_allows_automatic_until_manual_barrier_and_fences_late_commit(self):
        receipt = self.store.request_mode("route", "user-request", "owner", 0, "https")
        self.assertEqual(receipt["phase"], "selecting")
        self.store.prepare("route", "auto-transaction", "target", 0, "tls", "tls")
        self.store.barrier("route", "auto-transaction", local=True, peer=True)
        self.store.commit("route", "auto-transaction")
        self.store.peer_commit("route", "auto-transaction")
        self.assertEqual(self.store.mode_request("user-request"), receipt)
        self.assertEqual(self.store.setting("route")["revision"], 0)
        self.store.prepare("route", "internal", "owner", 0, "https", "https_h3",
                           setting_change=True, mode_request="user-request")
        self.store.barrier("route", "internal", local=True, peer=True)
        with self.assertRaisesRegex(TransportConflict, "transport_change_pending"):
            self.store.prepare("route", "later-auto", "target", 0, "tls", "tls")
        self.db.close()
        self.open()
        self.assertEqual(self.store.pending_mode("route")["phase"], "barrier")
        cancel = self.store.request_cancel_mode("route", "user-request")
        self.assertEqual(cancel["phase"], "cancel_pending")
        with self.assertRaisesRegex(TransportConflict, "transport_cancel_pending"):
            self.store.commit("route", "internal")
        self.store.cancel("route", "internal")
        self.assertEqual(self.store.mode_request("user-request")["phase"], "cancelled")
        self.assertEqual(self.store.setting("route")["mode"], "tls")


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

    async def reconcile_until(self, predicate, message):
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            for service in (self.target, self.mirror):
                status = json.loads(service.runtime.read_text())
                service.runtime.write_text(json.dumps(dict(status, time=time.time())))
                await service.reconcile()
            if predicate():
                return
            await asyncio.sleep(.08)
        self.fail(message)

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
        (self.target.directory / "transport.json").write_text(json.dumps({"defaults": {"modes": ["auto", "tls"]}}))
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
        with self.assertRaisesRegex(access.Error, "transport_compatibility_unknown"):
            await self.target.execute(self.rpc("upgrade", id=rid, revision=0))
        self.assertNotIn("transport_upgrade", self.target.route(rid))
        change = self.rpc("set_mode", id=rid, mode="tls", revision=0)
        saved = await self.target.execute(change)
        self.assertEqual((saved["phase"], saved["revision"]), ("legacy_committed", 1))
        self.assertEqual(saved, await self.target.execute(change))
        with self.assertRaisesRegex(access.Error, "transport_revision_conflict"):
            await self.target.execute(self.rpc("set_mode", id=rid, mode="auto", revision=0))

    async def test_managed_tls_issue_policy_and_revocation_without_legacy(self):
        for service in (self.target, self.mirror):
            profile = service.directory / "transport.json"
            profile.write_text(json.dumps({"defaults": {"modes": ["auto", "tls"]}}))
        create = self.rpc("create", params=dict(name="test", protocol="miga", mirror_ip="127.0.0.3"), mode="tls")
        offer = await self.target.execute(create)
        self.assertTrue(offer["managed"])
        rid = offer["offer"]["route_id"]
        reserve = await self.mirror.execute(self.rpc("reserve", params=offer["offer"], mode="tls", managed=True))
        self.assertTrue(reserve["managed"])
        commit = self.rpc("commit", params=reserve["reservation"], managed=True)
        receipt = await self.target.execute(commit)
        self.assertEqual(receipt["phase"], "commit_pending")
        early = await self.target.execute(self.rpc("status", id=rid, recover=True))
        self.assertNotIn("invitation", early)
        self.assertFalse(self.target.transport_policy(rid, "target")[1])
        await self.reconcile_until(lambda: self.target.transport_detail(rid)["path"] == "tls", "managed TLS not ready")
        self.assertFalse(self.target.links[rid].legacy_authenticated())
        self.assertEqual(self.target.route(rid)["transport_issue"], commit["request_id"])
        issued = await self.target.execute(self.rpc("status", id=rid, recover=True))
        self.assertEqual(issued["phase"], "peer_issued")
        self.assertIn("invitation", issued)
        original_generation = self.target.transport_state.setting(rid)["generation"]
        change = self.rpc("set_mode", id=rid, mode="auto", revision=0)
        selecting = await self.target.execute(change)
        self.assertEqual(selecting["phase"], "selecting")
        await self.reconcile_until(lambda: self.target.transport_state.setting(rid)["revision"] == 1 and
                                   self.target.transport_state.mode_request(change["request_id"])["phase"] == "peer_committed",
                                   "new setting not committed by both nodes")
        self.assertEqual(self.mirror.transport_state.setting(rid)["mode"], "auto")
        self.assertEqual(self.mirror.transport_state.setting(rid)["generation"], original_generation)
        update = request("update", dict(id=rid, limit=2, revision=0))
        self.assertTrue((await self.target.execute(update))["ok"])
        self.assertEqual(self.mirror.route(rid, "mirror")["limit"], 2)
        self.assertEqual(self.mirror.route(rid, "mirror")["revision"], 1)
        await self.target.execute(request("revoke", dict(id=rid, revision=1)))
        self.assertFalse(self.target.transport_policy(rid, "target")[1])
        self.assertTrue(self.mirror.route(rid, "mirror")["revoked"])

    async def test_legacy_upgrade_waits_for_peer_ack_and_preserves_existing_invitation(self):
        for service in (self.target, self.mirror):
            (service.directory / "transport.json").write_text(json.dumps({"defaults": {"modes": ["auto", "tls"]}}))
        create = request("create", dict(name="prior access", protocol="miga", mirror_ip="127.0.0.3"))
        offer = await self.target.execute(create)
        rid = offer["route_id"]
        reserve = await self.mirror.execute(request("reserve", offer))
        issued = await self.target.execute(request("commit", reserve))
        original = self.target.route(rid)
        self.assertTrue(self.target.links[rid].upgrade_ready())
        self.assertTrue(self.target.links[rid].legacy_authenticated())
        mirror_link = self.mirror.links[rid]
        loop = asyncio.get_running_loop()
        target_udp, _ = await loop.create_datagram_endpoint(
            lambda: transit._UDP(lambda data, address: target_udp.sendto(data, address)),
            local_addr=("127.0.0.2", 16000))
        self.addCleanup(target_udp.close)
        client = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        client.setblocking(False)
        client.connect((reserve["entry_ip"], reserve["entry_port"]))
        self.addCleanup(client.close)

        async def roundtrip(payload):
            packet = (16000).to_bytes(2, "big") + payload
            await loop.sock_sendall(client, packet)
            self.assertEqual(await asyncio.wait_for(loop.sock_recv(client, 2048), 2), packet)

        send = mirror_link._control
        drop_commit_ack = True

        def control(port, data):
            if drop_commit_ack and port == transit.UPGRADE_ACK and json.loads(data)[0] == "commit":
                return True
            return send(port, data)

        mirror_link._control = control
        upgrade = self.rpc("upgrade", id=rid, revision=0)
        receipt = await self.target.execute(upgrade)
        self.assertEqual(receipt["phase"], "prepared")
        await self.reconcile_until(lambda: self.mirror.route(rid, "mirror").get("transport_upgrade", {}).get("phase")
                                   == "decided", "mirror did not durably accept upgrade")
        self.assertFalse(self.target.route(rid).get("transport_managed", False))
        self.assertFalse(self.mirror.route(rid, "mirror").get("transport_managed", False))
        self.assertTrue(self.target.links[rid].legacy_authenticated())
        await roundtrip(b"legacy active after losing the peer acknowledgement")
        await self.target.close()
        self.target = access.Access(self.target.directory)
        drop_commit_ack = False
        await self.reconcile_until(lambda: self.target.route(rid)["transport_upgrade"].get("confirmed", False),
                                   "managed connection never confirmed after retrying ACK")
        self.assertTrue(self.mirror.route(rid, "mirror")["transport_managed"])
        self.assertFalse(self.target.links[rid].legacy_authenticated())
        await roundtrip(b"managed TLS on the same mirror endpoint")
        current = self.target.route(rid)
        self.assertEqual((current["client"], current["issued_result"], current["entry_port"]),
                         (original["client"], original["issued_result"], original["entry_port"]))
        self.assertEqual((await self.target.issue(current, current["issue_request"]))["invitation"], issued["invitation"])
        status = await self.target.execute(self.rpc("status", id=rid, request=upgrade["request_id"]))
        self.assertEqual(status["phase"], "managed")


if __name__ == "__main__":
    unittest.main()
