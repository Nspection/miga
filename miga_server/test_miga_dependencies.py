"""Creator credentials must never double as a live transport lease."""
import asyncio
import secrets
import time
import unittest

import miga_access as api
import test_miga_access as support


class CreatorTests(unittest.IsolatedAsyncioTestCase):
    asyncSetUp = support.AccessTests.asyncSetUp
    asyncTearDown = support.AccessTests.asyncTearDown

    async def exercise(self, change, protocol):
        now = int(time.time())
        identities = {}
        for server in (self.target, self.mirror):
            client = secrets.token_bytes(16)
            identities[server] = client
            with server.db:
                server.sql("INSERT INTO clients(id,role,disabled,revoked,pending_claim,expires_at) "
                           "VALUES(?,'admin',0,0,0,?)", (client, now + 600))
        target = identities[self.target].hex()
        mirror = identities[self.mirror].hex()
        offer = await self.target.execute(support.request("create", dict(
            protocol=protocol, name="delegated", mirror_ip="127.0.0.3"), actor=target))
        response = await self.mirror.execute(support.request("reserve", offer, actor=mirror))
        issued = await self.target.execute(support.request("commit", response, actor=target))
        rid = issued["id"]
        for _ in range(60):
            if self.mirror.route(rid, "mirror")["issued"]:
                break
            await asyncio.sleep(.05)
        for server, client in identities.items():
            params = dict(client_id=api.encode(client))
            self.assertTrue((await server.execute(support.request("status", {})))["dependencies_v1"])
            self.assertEqual(await server.execute(support.request("dependencies", params)),
                             dict(count=1, expires_at=now + 600))
            self.assertEqual((await server.execute(support.request("list", {})))["rows"][0]["actor_expires_at"],
                             now + 600)
            self.assertEqual((await server.execute(support.request(
                "dependencies", dict(client_id=api.encode(secrets.token_bytes(16))))))["count"], 0)
            with server.db:
                server.sql("UPDATE clients SET " + change + " WHERE id=?", (client,))
            for op, data in (("list", {}), ("dependencies", params), ("revoke", dict(id=rid, revision=0))):
                with self.assertRaisesRegex(api.Error, "permission_denied"):
                    await server.execute(support.request(op, data, actor=client.hex()))
            row = (await server.execute(support.request("list", {})))["rows"][0]
            self.assertTrue(row["creator_inactive"])
            self.assertEqual(row["actor"], client.hex())
            self.assertTrue(server.links[rid].config["authorize"]())
            with self.assertRaisesRegex(api.Error, "permission_denied"):
                server.transport_allowed(dict(issued=False, actor=client.hex()))
        with self.mirror.reserve_mirror(rid) as lease:
            self.assertIsNotNone(lease)
        self.assertTrue(await self.target.links[rid].check())
        await self.target.execute(support.request("revoke", dict(id=rid, revision=0)))
        self.assertIsNone(self.mirror.reserve_mirror(rid))
        for server, client in identities.items():
            count = await server.execute(support.request("dependencies", dict(client_id=api.encode(client))))
            self.assertEqual(count["count"], 0)

    async def test_revoked_creator(self):
        await self.exercise("revoked=1", "miga")

    async def test_expired_creator(self):
        await self.exercise("expires_at=1", "awg31")

    async def test_disabled_creator(self):
        await self.exercise("disabled=1", "awg2")

    async def test_invalid_identity(self):
        for value in ("owner", "A" * 21 + "B", 12, None):
            with self.assertRaisesRegex(api.Error, "invalid_request"):
                await self.target.execute(support.request("dependencies", dict(client_id=value)))
