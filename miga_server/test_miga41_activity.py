"""One Finland VPS serving two same-name invitations with independent activity."""
import asyncio
import base64
import unittest

import test_miga_access as lab


class MixedActivity(unittest.IsolatedAsyncioTestCase):
    asyncSetUp = lab.AccessTests.asyncSetUp
    asyncTearDown = lab.AccessTests.asyncTearDown
    route = lab.AccessTests.route

    async def open_device(self, node, rid):
        await node.execute(lab.request("router", dict(id=rid, name="router")))
        key = node.sql("SELECT public FROM access_devices WHERE route=?", (rid,)).fetchone()[0]
        path = str(node.directory / "mixed.sock")
        server = await asyncio.start_unix_server(node.admit, path=path)
        self.addAsyncCleanup(server.wait_closed)
        self.addCleanup(server.close)

        async def connect():
            reader, writer = await asyncio.open_unix_connection(path)
            self.addCleanup(writer.close)
            writer.write(b"awg " + base64.b64decode(key).hex().encode() + b"\n")
            self.assertEqual(b"1", await asyncio.wait_for(reader.read(1), 3))
            return writer
        return connect

    async def counts(self, node):
        info = await node.execute(lab.request("status", {}))
        params = {"snapshot": info["snapshot"]} if "snapshot" in info else {}
        counts = {}
        while True:
            page = await node.execute(lab.request("list", params.copy()))
            for row in page["rows"]:
                self.assertEqual("test", row["name"])
                self.assertNotIn(row["id"], counts)
                counts[row["id"]] = row.get("active")
            if not page.get("next"):
                break
            self.assertIn(page["next"], counts)
            self.assertNotEqual(params.get("after"), page["next"])
            params["after"] = page["next"]
        return counts, (info.get("own"), info.get("transit"), info.get("total"))

    async def check_mixed(self, version):
        local = lab.Engine()
        local.port += 1
        lab.api.awg.engine_for.side_effect = lambda version, route_id=None, **kw: self.engine if route_id else local
        remote = (await self.route(version))["id"]
        direct = (await self.mirror.execute(lab.request(
            "create", dict(name="test", protocol=version, limit=2))))["id"]
        self.assertNotEqual(remote, direct)
        await self.mirror.reconcile()
        transit_connect = await self.open_device(self.target, remote)
        direct_connect = await self.open_device(self.mirror, direct)

        async def expect(own, transit):
            expected = (({direct: own, remote: transit}, (own, transit, own + transit)),
                        ({remote: transit}, (transit, 0, transit)))
            for poll in range(60):
                if poll % 10 == 0:
                    await self.target.reconcile()
                    await self.mirror.reconcile()
                actual = await self.counts(self.mirror), await self.counts(self.target)
                if actual == expected:
                    return
                await asyncio.sleep(.1)
            self.assertEqual(expected, actual)

        await expect(0, 0)
        remote_peer = await transit_connect()
        await expect(0, 1)
        local_peer = await direct_connect()
        await expect(1, 1)
        # Losing the direct sample must not reset the mirror or invent a zero.
        self.mirror.sampled[direct] -= 10
        self.assertEqual(({direct: None, remote: 1}, (None, 1, None)),
                         await self.counts(self.mirror))
        await expect(1, 1)
        local_peer.close()
        await expect(0, 1)
        remote_peer.close()
        await expect(0, 0)

    async def test_direct_and_transit_20(self):
        await self.check_mixed("awg2")

    async def test_direct_and_transit_31(self):
        await self.check_mixed("awg31")
