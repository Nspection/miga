import asyncio
import base64
import hashlib
import json
import ssl
from pathlib import Path
import secrets
import socket
import sqlite3
import tempfile
import time
import unittest
from unittest.mock import patch

import miga_access as api


def request(op, params, actor="owner", key=None):
    return dict(operation=op, request_id=key or secrets.token_hex(16), params=params,
                actor=actor, maximum=1133)


def node(root, ip):
    root.mkdir()
    (root / "identity").write_bytes(secrets.token_bytes(96))
    db = sqlite3.connect(str(root / "clients.sqlite3"))
    with db:
        db.execute("""CREATE TABLE clients(id BLOB PRIMARY KEY, secret BLOB, name TEXT, max_connections INTEGER,
            role TEXT, expires_at INTEGER, pending_claim INTEGER, revoked INTEGER DEFAULT 0,
            revision INTEGER DEFAULT 0, name_revision INTEGER DEFAULT 0, limit_revision INTEGER DEFAULT 0,
            claimed_from BLOB, ingress INTEGER, route_secret BLOB, disabled INTEGER DEFAULT 0)""")
    db.close()
    service = api.Access(root)
    service.runtime.write_text(json.dumps(dict(paused=False, active={}, devices={}, sessions=0, max_sessions=5,
                                              time=time.time(), ip=ip, ports=[16000], control_ports=[16000, 16100])))
    return service


class Engine:
    network = "10.212.3.0/24"
    port = 49203

    def __init__(self):
        self.peers = set()

    def ready(self):
        return True

    def add(self, peer):
        self.peers.add(peer["public_key"])

    restore = add

    def remove(self, public):
        self.peers.discard(public)

    def stop(self):
        self.peers.clear()

    def config(self, peer, host, port):
        return "PrivateKey = " + peer["private_key"] + "\nEndpoint = %s:%s" % (host, port)

    def stats(self):
        return {key: dict(last_handshake=0, rx_bytes=0, tx_bytes=0) for key in self.peers}


class AccessTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.target = node(Path(self.tmp.name) / "target", "127.0.0.2")
        self.mirror = node(Path(self.tmp.name) / "mirror", "127.0.0.3")
        self.engine = Engine()
        self.fake = patch.object(api.awg, "engine_for", return_value=self.engine)
        self.fake.start()
        async def heartbeat():
            while True:
                await asyncio.sleep(.5)
                for service in (self.target, self.mirror):
                    doc = json.loads(service.runtime.read_bytes())
                    service.runtime.write_text(json.dumps(dict(doc, time=time.time())))
        self.heartbeat = asyncio.create_task(heartbeat())

    async def asyncTearDown(self):
        self.heartbeat.cancel()
        await asyncio.gather(self.heartbeat, return_exceptions=True)
        await self.target.close()
        await self.mirror.close()
        self.fake.stop()
        self.tmp.cleanup()

    async def route(self, protocol, role="user"):
        add = request("create", dict(name="test", protocol=protocol, role=role, mirror_ip="127.0.0.3"))
        offer = await self.target.execute(add)
        self.assertNotIn("name", offer)
        self.assertEqual(offer, await self.target.execute(add))
        self.assertLess(len(api.dump(offer)), 1000)
        response = await self.mirror.execute(request("reserve", offer))
        self.assertLess(len(api.dump(response)), 1000)
        commit = request("commit", response)
        result = await self.target.execute(commit)
        self.assertEqual(result, await self.target.execute(commit))
        self.assertEqual(result["invitation"], result["versioned_invitation"])
        self.assertLess(len(result["invitation"]), 1000)
        self.assertEqual(0, self.mirror.sql("SELECT count(*) FROM clients").fetchone()[0])
        return result

    def enable_route_removal(self, service):
        with service.db:
            service.sql("CREATE TABLE deleted_clients(client BLOB PRIMARY KEY,revision INTEGER NOT NULL,"
                        "complete INTEGER NOT NULL DEFAULT 0)")

    async def test_delete_miga_waits_for_native_session_cleanup(self):
        self.enable_route_removal(self.target)
        rid = (await self.target.execute(request("create", dict(name="Tablet", protocol="miga"))))["id"]
        row = self.target.route(rid)
        client = bytes.fromhex(row["client"])
        revision = row["revision"]
        delete = request("delete", dict(id=rid, revision=revision))
        state = await self.target.execute(delete)
        self.assertEqual(state, dict(state="closing", revision=revision))
        self.assertEqual((1,), tuple(self.target.sql("SELECT revoked FROM clients WHERE id=?", (client,)).fetchone()))
        self.assertEqual(await self.target.execute(delete), state)
        changed = dict(delete, params=dict(id=rid, revision=revision + 1))
        with self.assertRaisesRegex(api.Error, "request_conflict"):
            await self.target.execute(changed)
        with self.target.db:
            self.target.sql("UPDATE deleted_clients SET complete=1 WHERE client=?", (client,))
        await self.target.reconcile()
        self.assertEqual(await self.target.execute(request("delete_status", dict(id=rid))),
                         dict(state="removed", revision=revision))

    async def test_delete_direct_awg_preserves_other_peers(self):
        self.enable_route_removal(self.target)
        create = dict(name="Router", protocol="awg2")
        first = (await self.target.execute(request("create", create)))["id"]
        other = (await self.target.execute(request("create", create)))["id"]
        for rid in (first, other):
            await self.target.execute(request("router", dict(id=rid, name="router")))
        self.assertEqual(len(self.engine.peers), 2)
        revision = self.target.route(first)["revision"]
        deleted = await self.target.execute(request("delete", dict(id=first, revision=revision)))
        self.assertEqual(deleted, dict(state="removed", revision=revision))
        self.assertEqual(len(self.engine.peers), 1)
        self.assertEqual(self.target.sql("SELECT revoked FROM access_devices WHERE route=?", (other,)).fetchone()[0], 0)
        self.assertFalse(self.target.route(other)["revoked"])

    async def test_delete_pinned_awg_retries_activation_cleanup(self):
        self.enable_route_removal(self.target)
        state = Path(self.tmp.name) / "awg"
        state.mkdir(mode=0o700)
        db_path = state / "engines.sqlite3"
        with sqlite3.connect(db_path) as slots:
            slots.execute("CREATE TABLE engines(version TEXT, route TEXT, slot INTEGER)")
            slots.execute("INSERT INTO engines VALUES('2.0','',0)")
        remove = api.transit.remove
        for protocol in ("awg2", "awg31"):
            for restart in (False, True):
                version = api.VERSIONS[protocol]
                rid, neighbour = secrets.token_hex(16), secrets.token_hex(16)
                row = self.target.new(rid, "target", "owner", dict(protocol=protocol))
                row.update(mirror_ip="192.0.2.9", issued=True, revoked=1, delete_revision=0, revision=1)
                with self.target.db:
                    self.target.save(row)
                with sqlite3.connect(db_path) as slots:
                    slots.execute("INSERT INTO engines VALUES(?,?,3)", (version, rid))
                    slots.execute("INSERT INTO engines VALUES(?,?,4)", (version, neighbour))
                activation = self.target.directory / "activation"
                root = self.target.root
                label = lambda network: hashlib.sha256(("activation:" + network).encode()).hexdigest()[:32]
                identity = activation / label("10.212.3.0/24")
                adjacent = activation / label("10.212.4.0/24")
                common = activation / label("10.212.0.0/24")
                for folder in (identity, adjacent, common, root / rid):
                    folder.mkdir(parents=True, exist_ok=True)
                    (folder / "key.pem").write_text("synthetic")
                pinned = Engine()
                pinned.peers.add("route-peer")
                if restart:
                    directory = self.target.directory
                    await self.target.close()
                    self.target = api.Access(directory)
                else:
                    self.target.engines[(version, rid)] = pinned
                attempts = 0
                def remove_once(key, directory):
                    nonlocal attempts
                    if directory == activation and key == identity.name:
                        attempts += 1
                        if attempts == 1:
                            raise OSError("synthetic activation cleanup failure")
                    return remove(key, directory)
                with (patch.object(api.awg, "STATE", state), patch.object(api.awg, "_engines", {}),
                      patch.object(api.transit, "remove", side_effect=remove_once)):
                    await self.target.reconcile()
                    status = request("delete_status", dict(id=rid))
                    self.assertEqual((await self.target.execute(status))["state"], "blocked")
                    self.assertTrue(identity.exists())
                    self.assertFalse((root / rid).exists())
                    self.assertEqual(api.awg.pinned_network(version, rid), "10.212.3.0/24")
                    if not restart:
                        self.assertFalse(pinned.peers)
                    await self.target.reconcile()
                    self.assertEqual((await self.target.execute(status))["state"], "removed")
                    self.assertFalse(identity.exists())
                    self.assertTrue(adjacent.exists() and common.exists())
                    with sqlite3.connect(db_path) as slots:
                        self.assertEqual(slots.execute("SELECT route FROM engines WHERE slot IN (0,4) ORDER BY slot")
                                         .fetchall(), [("",), (neighbour,)])
                        self.assertIsNone(slots.execute("SELECT slot FROM engines WHERE route=?", (rid,)).fetchone())
                        slots.execute("DELETE FROM engines WHERE route=?", (neighbour,))

    async def test_legacy_pinned_awg_cleanup_retries_for_all_removal_commands(self):
        state = Path(self.tmp.name) / "legacy-awg"
        state.mkdir(mode=0o700)
        db_path = state / "engines.sqlite3"
        with sqlite3.connect(db_path) as slots:
            slots.execute("CREATE TABLE engines(version TEXT, route TEXT, slot INTEGER UNIQUE)")
            slots.execute("INSERT INTO engines VALUES('2.0','',0),('3.1','neighbour',4)")
        activation = self.target.directory / "activation"
        remove = api.transit.remove

        def identity(slot):
            key = hashlib.sha256(f"activation:10.212.{slot}.0/24".encode()).hexdigest()[:32]
            return activation / key

        for folder in (identity(0), identity(4)):
            folder.mkdir(parents=True)
            (folder / "key.pem").write_text("synthetic neighbour")
        for protocol in ("awg2", "awg31"):
            for op in ("confirm", "revoke", "cancel"):
                for restart in (False, True):
                    with self.subTest(protocol=protocol, operation=op, restart=restart):
                        version, rid = api.VERSIONS[protocol], secrets.token_hex(16)
                        receipt = secrets.token_hex(32)
                        row = self.target.new(rid, "target", "owner", dict(protocol=protocol))
                        row.update(mirror_ip="192.0.2.9", target_ip="127.0.0.2", issued=op != "cancel",
                                   revoked=int(op == "confirm"), pending=int(op == "confirm"),
                                   cleanup_hash=hashlib.sha256(bytes.fromhex(receipt)).hexdigest())
                        with self.target.db:
                            self.target.save(row)
                        with sqlite3.connect(db_path) as slots:
                            slots.execute("INSERT INTO engines VALUES(?,?,3)", (version, rid))
                        identity(3).mkdir()
                        (identity(3) / "key.pem").write_text("synthetic")
                        route_dir = self.target.root / rid
                        route_dir.mkdir(parents=True)
                        (route_dir / "key.pem").write_text("synthetic")
                        command = request(op, dict(id=rid, receipt=receipt) if op == "confirm" else dict(id=rid, revision=0))
                        inspect = request("inspect", dict(id=rid))
                        broken = True
                        attempts = 0

                        def remove_identity(key, directory):
                            nonlocal attempts
                            if directory == activation and key == identity(3).name:
                                attempts += 1
                                if broken:
                                    raise OSError("synthetic activation removal failure")
                            return remove(key, directory)

                        with (patch.object(api.awg, "STATE", state), patch.object(api.awg, "_engines", {}),
                              patch.object(api.transit, "remove", side_effect=remove_identity)):
                            if op == "confirm":
                                with self.assertRaisesRegex(api.Error, "receipt_mismatch"):
                                    await self.target.execute(request("confirm", dict(id=rid, receipt="f" * 64)))
                                self.assertEqual(attempts, 0)
                            with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
                                await self.target.execute(command)
                            self.assertEqual(attempts, 1)
                            self.assertTrue((await self.target.execute(inspect))["pending"])
                            self.assertEqual(self.target.route(rid)["pending"], 0)
                            self.assertTrue(identity(3).exists())
                            if restart:
                                directory = self.target.directory
                                await self.target.close()
                                self.target = api.Access(directory)
                            if restart:
                                await self.target.reconcile()
                                self.assertEqual(attempts, 2)
                                self.assertTrue((await self.target.execute(inspect))["pending"])
                            broken = False
                            await self.target.reconcile()
                            self.assertEqual(attempts, 3 if restart else 2)
                            self.assertFalse((await self.target.execute(inspect))["pending"])
                            self.assertFalse(identity(3).exists() or route_dir.exists())
                            self.assertIsNone(api.awg.pinned_network(version, rid))
                            self.assertEqual(api.awg.pinned_network("3.1", "neighbour"), "10.212.4.0/24")
                            self.assertTrue(identity(0).exists() and identity(4).exists())
                            self.assertTrue((await self.target.execute(command))["ok"])

    async def test_delete_reserved_mirror_with_proof_after_target_cleanup(self):
        self.enable_route_removal(self.target)
        self.enable_route_removal(self.mirror)
        offer = await self.target.execute(request("create", dict(name="Tablet", protocol="miga",
                                                                  mirror_ip="127.0.0.3")))
        rid = offer["route_id"]
        reservation = await self.mirror.execute(request("reserve", offer))
        local = await self.target.execute(request("inspect", dict(id=rid)))
        deleted = await self.target.execute(request("delete", dict(id=rid, revision=local["revision"])))
        self.assertEqual(deleted["state"], "removed")
        with self.assertRaisesRegex(api.Error, "permission_denied"):
            await self.target.execute(request("commit", reservation))
        local = await self.target.execute(request("inspect", dict(id=rid)))
        peer = await self.mirror.execute(request("inspect", dict(id=rid)))
        self.assertEqual(local["binding"], peer["binding"])
        self.assertIsNotNone(local["proof"])
        peer_delete = request("delete", dict(id=rid, revision=peer["revision"]))
        self.assertIn((await self.mirror.execute(peer_delete))["state"], {"blocked", "removed"})
        await self.mirror.execute(request("confirm", dict(id=rid, proof=local["proof"])))
        await self.mirror.reconcile()
        self.assertEqual((await self.mirror.execute(peer_delete))["state"], "removed")

    async def test_preflight_reserves_nothing(self):
        p = dict(protocol="miga", limit=0, mirror_ip="127.0.0.3")
        self.target.runtime.write_text(json.dumps(dict(self.target.status(), max_sessions=10)))
        result = await self.target.execute(request("preflight", p))
        self.assertEqual(result["effective_limit"], 10)
        transit = dict(protocol="miga", limit=result["effective_limit"], transit=True)
        with self.assertRaisesRegex(api.Error, "mirror_limit"):
            await self.mirror.execute(request("preflight", transit))
        with patch.object(api.awg, "port_free", return_value=False):
            with self.assertRaisesRegex(api.Error, "port_in_use"):
                await self.mirror.execute(request("preflight", dict(transit, limit=1)))
        for service in (self.target, self.mirror):
            self.assertFalse(service.links)
            self.assertFalse(service.sql("SELECT 1 FROM access_routes").fetchone())
            self.assertFalse(service.sql("SELECT 1 FROM access_ops").fetchone())

    async def test_commit_response_recovery(self):
        create = request("create", dict(name="recover", protocol="miga", limit=0, mirror_ip="127.0.0.3"))
        offer = await self.target.execute(create)
        reserve = request("reserve", offer)
        reply = await self.mirror.execute(reserve)
        commit = request("commit", reply)
        rid = offer["route_id"]
        original = self.target.issue
        captured = []
        async def interrupted(r, key):
            captured.append(await original(r, key))
            raise OSError("lost after commit")
        with patch.object(self.target, "issue", interrupted):
            with self.assertRaises(OSError):
                await self.target.execute(commit)
        self.assertTrue(self.target.route(rid)["issued"])
        self.assertNotIn("miga37:", self.target.sql("SELECT data FROM access_routes").fetchone()[0])
        await self.target.close()
        self.target = api.Access(self.target.directory)
        self.target.runtime.write_text(json.dumps(dict(self.target.status(), max_sessions=8)))
        self.assertEqual(await self.target.execute(create), offer)
        self.assertEqual(await self.mirror.execute(reserve), reply)
        self.assertEqual(await self.target.execute(commit), captured[0])
        self.assertTrue(self.mirror.route(rid, "mirror")["issued"])
        self.assertEqual(self.target.sql("SELECT COUNT(*) FROM clients").fetchone()[0], 1)

    async def test_rejected_limit_preserves_policy(self):
        rid = (await self.route("miga"))["id"]
        link = self.target.links[rid]
        params = dict(id=rid, limit=4, revision=0)
        self.mirror.runtime.write_text(json.dumps(dict(self.mirror.status(), max_sessions=2)))
        with patch.object(link, "_clear", wraps=link._clear) as clear:
            with self.assertRaisesRegex(api.Error, "mirror_limit"):
                await self.target.execute(request("update", params))
            clear.assert_not_called()
        self.assertTrue(await link.check())
        self.assertEqual(self.target.route(rid)["revision"], 0)
        self.assertEqual(self.target.route(rid)["limit"], 1)
        self.assertEqual(self.target.route(rid)["pending"], 0)
        self.assertEqual(self.mirror.route(rid, "mirror")["limit"], 1)
        with patch.object(link, "recovery", False):
            with self.assertRaisesRegex(api.Error, "mirror_update_required"):
                await self.target.execute(request("update", dict(params, limit=2)))
        self.assertTrue((await self.target.execute(request("update", dict(params, limit=2))))["ok"])
        self.assertEqual(self.target.route(rid)["limit"], 2)

    async def test_lost_limit_ack(self):
        rid = (await self.route("miga"))["id"]
        link = self.target.links[rid]
        req = request("update", dict(id=rid, limit=3, revision=0))
        original = link.update
        async def lost(*args):
            self.assertTrue(await original(*args))
            return False
        with patch.object(link, "update", lost):
            with self.assertRaisesRegex(api.Error, "access_update_pending"):
                await self.target.execute(req)
        self.assertEqual(self.target.route(rid)["limit"], 1)
        self.assertTrue(await link.check())
        await self.target.reconcile()
        self.assertEqual(self.target.route(rid)["limit"], 3)
        self.assertEqual(self.mirror.route(rid, "mirror")["limit"], 3)
        self.assertEqual((await self.target.execute(req))["revision"], 1)

    async def test_zero_limit_keeps_last_agreement(self):
        create = request("create", dict(name="shared", protocol="miga", limit=0, mirror_ip="127.0.0.3"))
        offer = await self.target.execute(create)
        reply = await self.mirror.execute(request("reserve", offer))
        rid = (await self.target.execute(request("commit", reply)))["id"]
        self.target.runtime.write_text(json.dumps(dict(self.target.status(), max_sessions=8)))
        await self.target.reconcile()
        self.assertFalse(self.target.route(rid)["pending"])
        self.assertTrue(await self.target.links[rid].check())
        self.assertEqual(self.target.links[rid].config["limit"], 5)
        self.mirror.runtime.write_text(json.dumps(dict(self.mirror.status(), max_sessions=8)))
        for _ in range(30):
            await asyncio.sleep(.1)
            await self.target.reconcile()
            if self.target.route(rid)["effective_limit"] == 8:
                break
        self.assertEqual(self.target.route(rid)["limit"], 0)
        self.assertEqual(self.target.route(rid)["effective_limit"], 8)
        self.assertEqual(self.mirror.route(rid, "mirror")["limit"], 8)
        self.assertTrue(await self.target.links[rid].check())
        row = (await self.mirror.execute(request("list", {})))["rows"][0]
        self.assertEqual(("shared", 8), (row["limit_mode"], row["effective_limit"]))

    async def test_short_status_read_failure_and_expiry(self):
        status = self.target.status()
        with patch.object(Path, "read_bytes", side_effect=OSError()):
            self.assertEqual(status, self.target.status())
            with patch.object(api.time, "time", return_value=status["time"] + 5):
                with self.assertRaisesRegex(api.Error, "server_unavailable"):
                    self.target.status()

    async def test_activation_recovery_and_router_only(self):
        rid = (await self.target.execute(request("create", dict(name="\u044f"*128, protocol="awg2"))))["id"]
        msg = dict(id=rid, name="phone", request_id=secrets.token_hex(16), recover_id=secrets.token_hex(32))
        req = api.request_for_device(msg)
        result = await self.target.execute(req)
        self.assertEqual(result, await self.target.execute(req))
        self.assertEqual(len(self.engine.peers), 1)
        stored = self.target.sql("SELECT result FROM access_ops WHERE request=?", (msg["request_id"],)).fetchone()[0]
        self.assertNotIn("PrivateKey", stored)
        self.assertNotIn(msg["recover_id"], stored)
        with self.assertRaisesRegex(api.Error, "request_conflict"):
            await self.target.execute(dict(req, recover_id=secrets.token_hex(32)))
        device = dict(id=rid, device_id=result["device_id"])
        with self.assertRaisesRegex(api.Error, "router_required"):
            await self.target.execute(request("reissue", device))
        await self.target.execute(request("revoke_device", device))
        with self.assertRaisesRegex(api.Error, "device_revoked"):
            await self.target.execute(req)
        for size in (257, 258):
            with self.assertRaises(api.Error):
                await self.target.execute(request("create", dict(name="x"*size, protocol="miga")))

    async def test_mirror_revoke_after_restart(self):
        rid = (await self.route("miga"))["id"]
        await self.target.close()
        with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
            await self.mirror.execute(request("revoke", dict(id=rid, revision=0)))
        self.assertIsNone(self.mirror.links[rid].entry)
        await self.mirror.close()
        self.target = api.Access(self.target.directory)
        self.mirror = api.Access(self.mirror.directory)
        for _ in range(50):
            await self.target.reconcile()
            await self.mirror.reconcile()
            if self.target.route(rid)["revoked"] and not self.target.route(rid)["pending"]:
                break
            await asyncio.sleep(.1)
        for service in (self.target, self.mirror):
            state = await service.execute(request("inspect", dict(id=rid)))
            self.assertTrue(state["revoked"])
            self.assertFalse(state["pending"])
            self.assertTrue(state["proof"])
            self.assertEqual((await service.execute(request("list", {})))["rows"], [])
        self.assertFalse(self.target.client(self.target.route(rid)))
        by_client = await self.target.execute(request("inspect", dict(client_id=api.encode(
            bytes.fromhex(self.target.route(rid)["client"])))))
        self.assertEqual(by_client["id"], rid)
        self.assertTrue(by_client["revoked"])

    async def test_lost_reserve_then_mirror_admin_revoked(self):
        actor = secrets.token_bytes(16)
        with self.mirror.db:
            self.mirror.sql("INSERT INTO clients(id,role,pending_claim,expires_at) VALUES(?,'admin',0,0)",
                            (actor,))
        offer = await self.target.execute(request("create", dict(name="lost", protocol="awg31",
                                                                mirror_ip="127.0.0.3")))
        rid = offer["route_id"]
        binding = hashlib.sha256(base64.b64decode(offer["cert"])).hexdigest()
        reserve = request("reserve", offer, actor.hex())
        await self.mirror.execute(reserve)  # response never reaches the caller
        self.assertNotIn("peer", self.target.route(rid))
        self.assertFalse(self.mirror.links[rid].writer)
        with self.mirror.db:
            self.mirror.sql("UPDATE clients SET revoked=1 WHERE id=?", (actor,))
        with self.assertRaisesRegex(api.Error, "permission_denied"):
            await self.mirror.execute(request("inspect", dict(id=rid), actor.hex()))
        with patch.object(api.awg, "retire"):
            await self.target.execute(request("cancel", dict(id=rid, revision=0)))
        await self.target.close()
        self.target = api.Access(self.target.directory)
        await self.target.reconcile()
        target = await self.target.execute(request("inspect", dict(id=rid)))
        self.assertTrue(target["revoked"] and not target["pending"] and target["proof"])
        self.assertFalse((self.target.root / rid).exists())
        # The owner can still see the live reservation. Local success on
        # the target alone is insufficient to discard the client journal.
        mirror = await self.mirror.execute(request("inspect", dict(id=rid)))
        self.assertFalse(mirror["revoked"] or mirror["issued"])
        for state, mode in ((target, "target"), (mirror, "mirror")):
            self.assertEqual((state["id"], state["mode"], state["target_ip"], state["mirror_ip"],
                              state["binding"]), (rid, mode, "127.0.0.2", "127.0.0.3", binding))
        with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
            await self.mirror.execute(request("cancel", dict(id=rid, revision=mirror["revision"])))
        await self.mirror.close()
        self.mirror = api.Access(self.mirror.directory)
        await self.mirror.reconcile()
        pending = await self.mirror.execute(request("inspect", dict(id=rid)))
        self.assertTrue(pending["revoked"] and pending["pending"])
        self.assertEqual(pending["binding"], binding)
        self.assertIsNone(self.mirror.links[rid].entry)
        params = dict(id=rid, proof=target["proof"])
        with self.assertRaisesRegex(api.Error, "permission_denied"):
            await self.mirror.execute(request("confirm", params, actor.hex()))
        await self.mirror.execute(request("confirm", params))
        for service in (self.target, self.mirror):
            final = await service.execute(request("inspect", dict(id=rid)))
            self.assertTrue(final["found"] and final["revoked"] and not final["pending"])
            self.assertEqual(final["binding"], binding)
            self.assertNotIn(rid, service.links)
            self.assertEqual((await service.execute(request("list", {})))["rows"], [])
        with self.assertRaisesRegex(api.Error, "permission_denied"):
            await self.mirror.execute(reserve)

    async def test_precommit_cancel_proof(self):
        offer = await self.target.execute(request("create", dict(name="test", protocol="miga",
                                                                mirror_ip="127.0.0.3")))
        rid = offer["route_id"]
        reply = await self.mirror.execute(request("reserve", offer))
        for service in (self.target, self.mirror):
            self.assertFalse((await service.execute(request("inspect", dict(id=rid))))["issued"])
        await self.target.execute(request("cancel", dict(id=rid, revision=0)))
        with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
            await self.mirror.execute(request("cancel", dict(id=rid, revision=0)))
        proof = (await self.target.execute(request("inspect", dict(id=rid))))["proof"]
        with self.assertRaisesRegex(api.Error, "receipt_mismatch"):
            await self.mirror.execute(request("confirm", dict(id=rid, proof="00")))
        final = request("confirm", dict(id=rid, proof=proof))
        self.assertEqual(await self.mirror.execute(final), await self.mirror.execute(final))
        self.assertFalse(self.mirror.route(rid, "mirror")["pending"])
        with self.assertRaises(api.Error):
            await self.mirror.execute(request("reserve", offer))
        with self.assertRaises(api.Error):
            await self.target.execute(request("commit", reply))

    async def test_activation_failure_after_handshake(self):
        offer = await self.target.execute(request("create", dict(name="bad", protocol="awg31",
                                                                mirror_ip="127.0.0.3")))
        rid = offer["route_id"]
        reply = await self.mirror.execute(request("reserve", offer))
        with patch.object(api.awg, "retire"), patch.object(self.target, "bootstrap", side_effect=OSError()):
            with self.assertRaises(OSError):
                await self.target.execute(request("commit", reply))
        for service in (self.target, self.mirror):
            state = await service.execute(request("inspect", dict(id=rid)))
            self.assertFalse(state["issued"])
            self.assertTrue(state["revoked"])

    async def test_pending_older_than_reservation(self):
        rid = (await self.route("miga"))["id"]
        with self.target.db:
            self.target.sql("UPDATE access_routes SET created=1, pending=1, revoked=1")
            self.target.sql("UPDATE clients SET revoked=1")
            r = self.target.route(rid)
            r["issued"] = False
            self.target.save(r)
        await self.target.close()
        self.target = api.Access(self.target.directory)
        for _ in range(50):
            await self.target.reconcile()
            if not self.target.route(rid)["pending"]:
                break
            await asyncio.sleep(.1)
        self.assertFalse(self.target.route(rid)["pending"])
        self.assertTrue(self.mirror.route(rid, "mirror")["revoked"])

    async def test_release_addresses_after_route_revoke_and_expiry(self):
        status = self.target.status()
        status["max_sessions"] = 1
        self.target.runtime.write_text(json.dumps(status))
        for action in ("revoke", "expire", "revoke"):
            result = await self.target.execute(request("create", dict(name="fixture", protocol="awg2")))
            rid = result["id"]
            await self.target.execute(request("router", dict(id=rid, name="router")))
            if action == "revoke":
                await self.target.execute(request("revoke", dict(id=rid, revision=0)))
            else:
                route = self.target.route(rid)
                route["expires_at"] = int(time.time()) - 1
                with self.target.db:
                    self.target.save(route)
                await self.target.reconcile()
            self.assertFalse(self.engine.peers)
            self.assertEqual(self.target.sql("SELECT count(*) FROM access_devices WHERE revoked=0").fetchone()[0], 0)
        self.assertEqual(self.target.sql("SELECT count(DISTINCT address) FROM access_devices").fetchone()[0], 1)

    async def test_legacy_update_and_disabled_rollback(self):
        rid = (await self.target.execute(request("create", dict(name="before", protocol="miga"))))["id"]
        def client():
            return self.target.client(self.target.route(rid))
        original = client()["secret"]
        until = int(time.time()) + 600
        with self.target.db:
            self.target.sql("UPDATE clients SET name='legacy', max_connections=3,expires_at=?,revision=1", (until,))
        await self.target.execute(request("update", dict(id=rid, enabled=False, revision=0)))
        disabled = client()
        self.assertEqual((disabled["name"], disabled["max_connections"], disabled["expires_at"]),
                         ("legacy", 3, until))
        self.assertNotEqual(disabled["secret"], original)
        self.assertEqual(disabled["route_secret"], original)
        await self.target.execute(request("update", dict(id=rid, name="after", revision=1)))
        self.assertEqual(client()["name_revision"], 3)
        self.assertEqual(client()["limit_revision"], 0)
        self.assertNotEqual(client()["secret"], original)
        await self.target.execute(request("update", dict(id=rid, enabled=True, revision=2)))
        self.assertEqual(client()["secret"], original)
        self.assertIsNone(client()["route_secret"])
        self.assertEqual(client()["expires_at"], until)
        self.assertEqual(client()["max_connections"], 3)
        with self.target.db:
            self.target.sql("UPDATE clients SET expires_at=1")
        with self.assertRaisesRegex(api.Error, "access_expired"):
            await self.target.execute(request("update", dict(id=rid, name="stale", revision=3)))
        self.assertEqual(client()["expires_at"], 1)

    async def test_disabled_migration(self):
        rid = (await self.target.execute(request("create", dict(name="before", protocol="miga"))))["id"]
        with self.target.db:
            self.target.sql("UPDATE clients SET disabled=1")
        original = self.target.client(self.target.route(rid))["secret"]
        for _ in range(2):
            await self.target.close()
            self.target = api.Access(self.target.directory)
            row = self.target.client(self.target.route(rid))
            self.assertNotEqual(row["secret"], original)
            self.assertEqual(row["route_secret"], original)
        await self.target.execute(request("update", dict(id=rid, enabled=True, revision=0)))
        self.assertEqual(self.target.client(self.target.route(rid))["secret"], original)

    async def test_expired_pinned_engine_and_late_revoke(self):
        rid = (await self.route("awg31"))["id"]
        await self.target.execute(request("router", dict(id=rid, name="router")))
        await self.mirror.reconcile()
        for node in (self.target, self.mirror):
            with node.db:
                node.sql("UPDATE access_routes SET expires_at=1")
            node.links[rid].config["expires_at"] = 1
        with patch.object(api.awg, "retire") as retire:
            await self.target.reconcile()
            await self.target.reconcile()
            self.assertFalse(self.target.engines)
            self.assertFalse(self.engine.peers)
            self.assertFalse(self.target.listeners)
            self.assertFalse(self.mirror.links[rid].stats()["ready"])
            await self.mirror.close()
            self.mirror = api.Access(self.mirror.directory)
            await self.mirror.reconcile()
            self.assertFalse(self.mirror.links[rid].stats()["ready"])
            with patch.object(api.awg, "engine_for", side_effect=AssertionError("recreated expired engine")):
                req = request("revoke", dict(id=rid, revision=0))
                with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
                    await self.target.execute(req)
                for _ in range(50):
                    await asyncio.sleep(.1)
                    await self.target.reconcile()
                    if not self.target.route(rid)["pending"]:
                        break
                self.assertTrue((await self.target.execute(req))["ok"])
                self.assertTrue(self.mirror.route(rid, "mirror")["revoked"])
            retire.assert_called_once_with("3.1", rid)

    async def test_zero_limit_expiry_uses_agreed_capacity(self):
        add = request("create", dict(name="shared", protocol="awg31", limit=0, mirror_ip="127.0.0.3"))
        offer = await self.target.execute(add)
        reply = await self.mirror.execute(request("reserve", offer))
        rid = (await self.target.execute(request("commit", reply)))["id"]
        await self.target.execute(request("router", dict(id=rid, name="router")))
        keys = self.engine.peers.copy()
        self.assertTrue(keys)
        self.target.runtime.write_text(json.dumps(dict(self.target.status(), max_sessions=8)))
        until = int(time.time()) + 600
        await self.target.execute(request("update", dict(id=rid, revision=0, expires_at=until)))
        self.assertEqual(self.mirror.route(rid, "mirror")["expires_at"], until)
        await self.target.close()
        self.target = api.Access(self.target.directory)
        await self.target.reconcile()
        link = self.target.links[rid]
        self.assertTrue(await link.check())
        self.assertEqual(self.engine.peers, keys)
        full = dict(id=rid, name="shared", revision=1, enabled=True, expires_at=until + 60, limit=0)
        with patch.object(self.mirror.links[rid], "_change", wraps=self.mirror.links[rid]._change) as change:
            with patch.dict(self.mirror.links[rid].config, update=lambda *args: False):
                with self.assertRaisesRegex(api.Error, "mirror_limit"):
                    await self.target.execute(request("update", full))
            self.assertTrue(change.called)
        await self.target.reconcile()
        self.assertEqual(self.engine.peers, keys)
        self.assertEqual(self.target.route(rid)["expires_at"], until)
        self.assertFalse(self.target.route(rid)["pending"])
        # A legacy peer has the normal CHANGE frame but no recovery ALPN.
        with patch.object(link, "recovery", False), patch.object(self.mirror.links[rid], "recovery", False):
            result = await self.target.execute(request("update", full))
        self.assertEqual(result["revision"], 2)
        self.assertEqual(self.engine.peers, keys)
        self.assertEqual(self.mirror.route(rid, "mirror")["expires_at"], until + 60)
        self.assertEqual(self.mirror.route(rid, "mirror")["limit"], 5)
        self.assertEqual(self.target.route(rid)["effective_limit"], 5)
        self.assertEqual(self.target.route(rid)["limit"], 0)

    async def test_late_delivery_of_extension(self):
        rid = (await self.route("miga"))["id"]
        await self.mirror.reconcile()
        old = self.mirror.links.pop(rid)
        await old.close()
        await asyncio.sleep(.1)
        until = int(time.time()) + 600
        req = request("update", dict(id=rid, revision=0, expires_at=until))
        with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
            await self.target.execute(req)
        with self.mirror.db:
            self.mirror.sql("UPDATE access_routes SET expires_at=1")
        await self.mirror.reconcile()
        self.assertFalse(self.mirror.links[rid].stats()["ready"])
        for _ in range(50):
            await asyncio.sleep(.1)
            await self.target.reconcile()
            if not self.target.route(rid)["pending"]:
                break
        self.assertTrue((await self.target.execute(req))["ok"])
        self.assertEqual(self.mirror.route(rid, "mirror")["expires_at"], until)
        await self.mirror.reconcile()
        self.assertIsNotNone(self.mirror.links[rid].entry)
        self.assertTrue(await self.target.links[rid].check())

    async def test_miga_mirror(self):
        result = await self.route("miga", "admin")
        outer = json.loads(base64.urlsafe_b64decode(result["invitation"].split(":")[1] + "==="))
        inner = json.loads(base64.urlsafe_b64decode(outer["invitation"].split(":")[1] + "==="))
        self.assertEqual(inner["host"], "127.0.0.3")
        row = self.target.sql("SELECT * FROM clients").fetchone()
        self.assertNotEqual(row["secret"], row["route_secret"])
        self.assertEqual(api.encode(row["route_secret"]), inner["client_secret"])
        self.assertEqual(row["pending_claim"], 1)
        self.assertEqual(row["ingress"] >> 16, 0x7f25)
        rid = result["id"]
        await self.target.execute(request("update", dict(id=rid, limit=2, revision=0)))
        self.assertEqual(self.mirror.route(rid, "mirror")["limit"], 2)
        await self.target.execute(request("revoke", dict(id=rid, revision=1)))
        self.assertTrue(self.mirror.route(rid, "mirror")["revoked"])
        self.assertTrue(self.target.sql("SELECT revoked FROM clients").fetchone()[0])

    async def test_mirror_avoids_both_transports_and_control_ports(self):
        doc = self.mirror.status()
        doc["control_ports"] = [24002, 24004]
        self.mirror.runtime.write_text(json.dumps(doc))
        with socket.socket() as tcp, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            tcp.bind(("127.0.0.1", 24000))
            udp.bind(("127.0.0.1", 24001))
            with patch.object(api.secrets, "randbelow", return_value=0):
                self.assertGreaterEqual(self.mirror.port(), 24005)
                with patch.object(api, "PORTS", range(24000, 24005)):
                    with self.assertRaisesRegex(api.Error, "port_in_use"):
                        self.mirror.port()

    async def test_management_pause_and_lost_receipt(self):
        rid = (await self.route("miga", "admin"))["id"]
        self.mirror.runtime.write_text(json.dumps(dict(self.mirror.status(), paused=True)))
        link = self.target.links[rid]
        self.assertTrue(await link.check())
        self.assertTrue(link.stats()["paused"])
        await self.target.reconcile()
        policy = json.loads((self.target.directory / "access-policy.json").read_bytes())
        self.assertTrue(policy["routes"][link.config["source_ip"]]["paused"])
        original = link.update
        async def lost(*args):
            self.assertTrue(await original(*args))
            return False
        with patch.object(link, "update", lost):
            with self.assertRaisesRegex(api.Error, "mirror_cleanup_pending"):
                await self.target.execute(request("revoke", dict(id=rid, revision=0)))
        proof = await self.mirror.execute(request("receipt", dict(id=rid)))
        with self.assertRaisesRegex(api.Error, "receipt_mismatch"):
            await self.target.execute(request("confirm", dict(id=rid, receipt="a" * 64)))
        self.assertTrue((await self.target.execute(request("confirm", proof)))["ok"])
        self.assertEqual(self.target.route(rid)["pending"], 0)

    async def test_conflict_and_authorization(self):
        req = request("create", dict(name="fixture", protocol="awg2"))
        await self.target.execute(req)
        req["params"]["protocol"] = "awg31"
        with self.assertRaisesRegex(api.Error, "request_conflict"):
            await self.target.execute(req)
        with self.assertRaisesRegex(api.Error, "permission_denied"):
            await self.target.execute(request("list", {}, "f"*32))
        with self.assertRaisesRegex(api.Error, "invalid_role"):
            await self.target.execute(request("create", dict(req["params"], role="admin")))

    async def test_slot_settings_lock(self):
        import fcntl
        import os
        service = self.target
        with service.take_slot():
            fd = os.open(service.directory / "slots", os.O_RDONLY | os.O_DIRECTORY)
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                self.assertIsNone(service.take_slot())
                service.runtime.write_text(json.dumps(dict(service.status(), max_sessions=1)))
            finally:
                os.close(fd)
            self.assertIsNone(service.take_slot())
        with service.take_slot() as only:
            self.assertIsNotNone(only)

    async def test_shared_slots(self):
        import base64
        for server in (self.target, self.mirror):
            server.runtime.write_text(json.dumps(dict(server.status(), max_sessions=1)))
        first = (await self.route("awg2"))["id"]
        second = (await self.route("awg31"))["id"]
        await self.mirror.reconcile()
        listing = await self.mirror.execute(request("list", {}))
        self.assertEqual(2, len(listing["rows"]))
        for row in listing["rows"]:
            self.assertEqual("test", row["name"])
            self.assertEqual("127.0.0.2", row["target_ip"])
            self.assertNotIn("client_id", row)
        keys = []
        for rid in (first, second):
            await self.target.execute(request("router", dict(id=rid, name="offline")))
            pub = self.target.sql("SELECT public FROM access_devices WHERE route=?", (rid,)).fetchone()[0]
            keys.append(base64.b64decode(pub).hex())
        sock = str(self.target.directory / "test.sock")
        server = await asyncio.start_unix_server(self.target.admit, path=sock)

        async def attempt(key):
            reader, writer = await asyncio.open_unix_connection(sock)
            writer.write(("awg " + key + "\n").encode())
            if await asyncio.wait_for(reader.read(1), 2) == b"1":
                return writer
            writer.close()
            return None

        async with server:
            for owner in (self.target, self.mirror):
                with owner.take_slot():
                    self.assertIsNone(await attempt(keys[0]))
            winners = await asyncio.gather(*(attempt(key) for key in keys))
            self.assertEqual(1, sum(bool(w) for w in winners))
            self.assertIsNone(self.target.take_slot())
            self.assertIsNone(self.mirror.take_slot())
            next(w for w in winners if w).close()
            for _ in range(50):
                if not any(x.reserved for x in self.mirror.links.values()):
                    break
                await asyncio.sleep(.02)
            new = await attempt(keys[winners.index(None)])
            self.assertIsNotNone(new)
            new.close()
            await asyncio.sleep(.1)

    async def test_legacy_awg_heartbeat(self):
        set_protocols = ssl.SSLContext.set_alpn_protocols
        def legacy(ctx, protocols):
            return set_protocols(ctx, ["miga-access/1"])

        with patch.object(ssl.SSLContext, "set_alpn_protocols", legacy):
            rid = (await self.route("awg2"))["id"]
            await self.target.reconcile()
            self.assertTrue(await self.target.links[rid].check())
            self.assertFalse(self.mirror.links[rid].extended)
            row = (await self.mirror.execute(request("list", {})))["rows"][0]
            self.assertIsNone(row["limit_mode"])
            self.assertIsNone(row["active"])
            self.assertEqual(1, row["effective_limit"])

    async def test_export_status(self):
        t = self.target
        rid = (await t.execute(request("create", dict(protocol="awg31", name="direct"))))["id"]
        self.assertEqual(self.engine.port, (await t.execute(request("inspect", dict(id=rid))))["entry_port"])
        args = dict(id=rid, initiator=secrets.token_hex(16), name="same")
        req = request("router", args)
        reply = await t.execute(req)
        self.assertEqual("127.0.0.2", reply["entry_ip"])
        await t.execute(request("router", args))

        def lookup(req):
            return request("router_status", dict(req["params"], operation=req["operation"], request=req["request_id"]))

        status = await t.execute(lookup(req))
        self.assertEqual("issued", status["state"])
        self.assertEqual(reply["device_id"], status["device_id"])
        self.assertNotIn("config", status)
        wrong = lookup(req)
        wrong["params"]["initiator"] = secrets.token_hex(16)
        with self.assertRaisesRegex(api.Error, "request_conflict"):
            await t.execute(wrong)
        other = lookup(req)
        other["actor"] = "device:" + rid
        with self.assertRaisesRegex(api.Error, "permission_denied"):
            await t.execute(other)
        change = dict(id=rid, initiator=args["initiator"], device_id=reply["device_id"])
        short = request("reissue", change)
        with self.assertRaisesRegex(api.Error, "response_too_large"):
            await t.execute(dict(short, maximum=100))
        self.assertFalse((await t.execute(lookup(short)))["old_revoked"])
        self.assertEqual("operation_cancelled", (await t.execute(short))["error"])
        before = set(self.engine.peers)
        remove = self.engine.remove
        def broken_remove(public):
            remove(public)
            if public in before:
                raise RuntimeError("lost_ack")

        with patch.object(self.engine, "remove", broken_remove):
            with self.assertRaisesRegex(RuntimeError, "lost_ack"):
                await t.execute(request("reissue", change))
        self.assertEqual(before, self.engine.peers)
        self.assertEqual("issued", (await t.execute(lookup(req)))["state"])
        replace = request("reissue", change)
        new = await t.execute(replace)
        self.assertNotEqual(new["address"], reply["address"])
        status = await t.execute(lookup(replace))
        self.assertTrue(status["old_revoked"])
        self.assertEqual(reply["device_id"], status["old_device_id"])
        self.assertEqual("revoked", (await t.execute(lookup(req)))["state"])
        late = request("router", args)
        self.assertEqual("absent", (await t.execute(lookup(late)))["state"])
        await t.close()
        self.target = api.Access(t.directory)
        self.assertEqual("operation_cancelled", (await self.target.execute(late))["error"])
        self.assertEqual(status["device_id"], (await self.target.execute(lookup(replace)))["device_id"])

    async def test_legacy_list_without_runtime(self):
        t = self.target
        awg = (await t.execute(request("create", dict(protocol="awg2", name="direct", limit=0))))["id"]
        native = (await t.execute(request("create", dict(protocol="miga", name="native", limit=3))))["id"]
        await t.reconcile()
        token = (await t.execute(request("status", {})))["snapshot"]
        with patch.object(t, "status", side_effect=api.Error("server_unavailable")):
            entries = {}
            args = {}
            while True:
                page = await t.execute(dict(request("list", args), maximum=640))
                for row in page["rows"]:
                    self.assertNotIn(row["id"], entries)
                    self.assertIsNone(row["active"])
                    entries[row["id"]] = row
                if not page["next"]:
                    break
                args = dict(after=page["next"])
            self.assertEqual({awg, native}, set(entries))
            self.assertIsNone(entries[awg]["effective_limit"])
            self.assertEqual("shared", entries[awg]["limit_mode"])
            self.assertEqual(3, entries[native]["effective_limit"])
            with self.assertRaisesRegex(api.Error, "permission_denied"):
                await t.execute(request("list", {}, "f"*32))
            with self.assertRaisesRegex(api.Error, "server_unavailable"):
                await t.execute(request("status", {}))
            with self.assertRaisesRegex(api.Error, "server_unavailable"):
                await t.execute(request("router", dict(id=awg, name="offline")))
            with self.assertRaisesRegex(api.Error, "snapshot_expired"):
                await t.execute(request("list", dict(snapshot="0"*32)))
            cached = await t.execute(request("list", dict(snapshot=token)))
            self.assertEqual(token, cached["snapshot"])
            self.assertEqual(0, cached["rows"][0]["active"])
        self.assertEqual(0, (await t.execute(request("status", {})))["own"])

    async def test_snapshot_pages(self):
        t = self.target
        with t.db:
            for i in range(71):
                r = t.new("%032x" % i, "target", "owner", dict(protocol="awg2", limit=0 if i else 5))
                r.update(name="я"*128, target_ip="127.0.0.2", issued=True)
                t.save(r)
                t.sample(r, {})
        status = await t.execute(request("status", {}))
        self.assertEqual(0, status["own"])
        with t.db:
            t.sql("UPDATE access_routes SET revoked=1 WHERE id=?", (r["id"],))
        seen = set()
        args = dict(snapshot=status["snapshot"])
        while True:
            page = await t.execute(request("list", args))
            self.assertEqual(status["snapshot"], page["snapshot"])
            for row in page["rows"]:
                self.assertNotIn(row["id"], seen)
                self.assertEqual("shared" if seen else "fixed", row["limit_mode"])
                self.assertEqual(5, row["effective_limit"])
                self.assertEqual(0, row["active"])
                seen.add(row["id"])
            if not page["next"]:
                break
            args["after"] = page["next"]
        self.assertEqual(71, len(seen))
        t.sampled["0"*32] -= 6
        status = await t.execute(request("status", {}))
        self.assertIsNone(status["own"])
        self.assertIsNone(status["total"])
        self.assertEqual(0, status["transit"])
        token = args["snapshot"]
        t.snapshots[token] = (0, "owner", ())
        with self.assertRaisesRegex(api.Error, "snapshot_expired"):
            await t.execute(request("list", args))

    async def test_pending_grant(self):
        t = self.target
        rid = (await self.route("awg2"))["id"]
        await t.execute(request("router", dict(id=rid, name="test")))
        pub = t.sql("SELECT public FROM access_devices WHERE route=?", (rid,)).fetchone()[0]
        await t.reconcile()
        target = t.links[rid]
        mirror = self.mirror.links[rid]
        self.assertEqual("fixed", mirror.limit_mode)
        sock = str(t.directory / "test.sock")
        server = await asyncio.start_unix_server(t.admit, path=sock)
        async with server:
            held = asyncio.Event()
            replies = []
            control = mirror._control

            def hold(port, data):
                if port == 4:
                    replies.append(data)
                    held.set()
                    return True
                return control(port, data)

            with patch.object(mirror, "_control", hold):
                reader, writer = await asyncio.open_unix_connection(sock)
                writer.write(("awg " + base64.b64decode(pub).hex() + "\n").encode())
                await asyncio.wait_for(held.wait(), 2)
                self.assertEqual(1, len(mirror.reserved))
                self.assertEqual(1, t.awg_count(rid))
                t.sample(t.route(rid), self.engine.stats())
                self.assertEqual(0, (await t.execute(request("status", {})))["own"])
                self.assertEqual(0, (await t.execute(request("list", {})))["rows"][0]["active"])
                self.assertEqual(b"", await asyncio.wait_for(reader.read(1), 2))
                writer.close()
                control(4, replies.pop())
                self.assertTrue(await target.check())
                self.assertFalse(mirror.reserved)
                self.assertFalse(target.granted)
                self.assertFalse(t.awg_leases)
                self.assertEqual(0, (await self.mirror.execute(request("status", {})))["transit"])

    async def test_router(self):
        result = await self.route("awg31")
        rid = result["id"]
        req = request("router", dict(id=rid, name="test"))
        peer = await self.target.execute(req)
        self.assertIn("Endpoint = 127.0.0.3:", peer["config"])
        self.assertNotIn("127.0.0.2", peer["config"])
        self.assertNotIn(peer["config"].splitlines()[0].split()[-1], "".join(self.target.db.iterdump()))
        with self.assertRaisesRegex(api.Error, "already_issued"):
            await self.target.execute(req)
        extra = await self.target.execute(request("router", req["params"]))
        await self.target.execute(request("revoke_device", dict(id=rid, device_id=extra["device_id"])))
        await self.target.execute(request("revoke_device", dict(id=rid, device_id=peer["device_id"])))
        self.assertEqual(len(self.engine.peers), 0)

    async def test_port_api(self):
        self.fake.stop()
        with patch.object(api.awg, "STATE", Path(self.tmp.name) / "engines"), patch.object(api.awg, "_engines", {}), \
                patch.object(api.awg, "_private_dir", lambda path: path.mkdir(exist_ok=True)):
            ports = await self.target.execute(request("ports", {}))
            self.assertEqual(ports, dict(awg2=49200, awg31=49201, affected=0))
            with self.assertRaisesRegex(api.Error, "permission_denied"):
                await self.target.execute(request("ports", {}, actor="1"*32))
            with self.assertRaisesRegex(api.Error, "invalid_port"):
                await self.target.execute(request("check_ports", dict(awg2=49200, awg31=49200)))
            with self.assertRaisesRegex(api.Error, "port_in_use"):
                await self.target.execute(request("check_ports", dict(awg2=16003, awg31=0)))
            reset = await self.target.execute(request("check_ports", dict(awg2=0, awg31=0)))
            self.assertEqual(reset, ports)
            args = dict(awg2=49461, awg31=49462, expected_awg2=49200, expected_awg31=49201)
            req = request("set_ports", args)
            old = {k: e._secret for k, e in self.target.direct().items()}
            with patch.object(api.awg, "save_direct_ports", side_effect=RuntimeError("failure")):
                with self.assertRaisesRegex(api.Error, "port_change_failed"):
                    await self.target.execute(req)
            self.assertEqual(await self.target.execute(request("ports", {})), ports)
            result = await self.target.execute(req)
            self.assertEqual(result, dict(awg2=49461, awg31=49462, affected=0))
            self.assertEqual(result, await self.target.execute(req))
            with self.assertRaisesRegex(api.Error, "revision_conflict"):
                await self.target.execute(request("set_ports", args))
            self.target.engines.clear()
            api.awg._engines.clear()
            self.assertEqual(result, await self.target.execute(request("ports", {})))
            self.assertEqual(old, {k: e._secret for k, e in self.target.direct().items()})

    async def test_pinned_activation(self):
        result = await self.route("awg2")
        inv = json.loads(base64.urlsafe_b64decode(result["invitation"].split(":")[1] + "==="))
        self.assertTrue(inv["pinned"])
        self.assertEqual(inv["host"], "127.0.0.3")
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        ctx.check_hostname = False
        ctx.verify_mode = ssl.CERT_NONE
        ctx.minimum_version = ssl.TLSVersion.TLSv1_3
        for correct in (False, True):
            for service in (self.mirror, self.target):
                doc = json.loads(service.runtime.read_bytes())
                service.runtime.write_text(json.dumps(dict(doc, time=time.time())))
            reader, writer = await asyncio.open_connection(inv["host"], inv["port"], ssl=ctx)
            try:
                cert = writer.get_extra_info("ssl_object").getpeercert(True)
                self.assertEqual(inv["certificate_sha256"], hashlib.sha256(cert).hexdigest())
                message = dict(id=inv["id"], activation=inv["activation"] if correct else "wrong",
                               request_id=secrets.token_hex(16), name="app")
                writer.write(json.dumps(message).encode() + b"\n")
                reply = json.loads(await asyncio.wait_for(reader.readline(), 5))
                if correct:
                    self.assertEqual(set(reply), {"device_id", "config"})
                    self.assertIn("127.0.0.3:", reply["config"])
                else:
                    self.assertEqual(reply, {"error": "activation_unavailable"})
            finally:
                writer.close()

    async def test_pause_expiry_and_reissue(self):
        rid = (await self.target.execute(request("create", dict(name="test", protocol="awg2"))))["id"]
        old = await self.target.execute(request("router", dict(id=rid, name="first")))
        before = self.engine.peers.copy()
        await self.target.execute(request("reissue", dict(id=rid, device_id=old["device_id"])))
        self.assertFalse(before & self.engine.peers)
        for paused in (True, False):
            doc = self.target.status()
            self.target.runtime.write_text(json.dumps(dict(doc, paused=paused)))
            await self.target.reconcile()
            self.assertEqual(len(self.engine.peers), int(not paused))
            self.assertFalse(before & self.engine.peers)
        with self.target.db:
            self.target.sql("UPDATE access_routes SET expires_at=1")
        await self.target.reconcile()
        self.assertFalse(self.engine.peers)


if __name__ == "__main__":
    unittest.main()

