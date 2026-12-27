"""QEMU fixture. Run only on the isolated two-guest network created by test_guests.sh."""
import asyncio
import json
import os
import socket
import sys
import time
from pathlib import Path

from test_miga_access import node, request
from miga_access import Access
from miga_transit import _UDP

TARGET = "192.0.2.10"
MIRROR = "192.0.2.11"


async def send(writer, data):
    writer.write(json.dumps(data).encode() + b"\n")
    await writer.drain()


async def read(reader):
    wire = await asyncio.wait_for(reader.readline(), 60)
    if not wire:
        raise ConnectionError("guest_stopped")
    return json.loads(wire)


async def main():
    target = sys.argv[1] == "10"
    ip = TARGET if target else MIRROR
    root = Path("/tmp/node")
    service = node(root, ip)
    status = json.loads(service.runtime.read_text())
    web = dict(domain="relay.test", ca="/web.pem")
    if target:
        web.update(cert="/web.pem", key="/web.key")
    config = dict(modes=["auto", "miga", "https", "tls"], https=web,
                  helper="/miga-transit-v3")
    (root / "transport.json").write_text(json.dumps(dict(defaults=config)))
    loop = asyncio.get_running_loop()

    async def refresh():
        while True:
            status["time"] = time.time()
            service.runtime.write_text(json.dumps(status))
            await service.reconcile()
            await asyncio.sleep(.2)

    async def rpc(action, **params):
        return await service.execute(request("transport_v2", dict(version=2, action=action, **params)))

    async def wait_path(rid, path, revision=None):
        for _ in range(300):
            result = await rpc("inspect", id=rid)
            if result["path"] == path and (revision is None or result["revision"] == revision):
                print("PASS selected", result["mode"], path, result["generation"], result["revision"])
                return
            await asyncio.sleep(.1)
        print("FAIL", result)
        raise TimeoutError(path)

    bg = asyncio.create_task(refresh())
    if target:
        connected = loop.create_future()

        def handle(r, w):
            if connected.done() or w.get_extra_info("peername")[0] != MIRROR:
                w.close()
            else:
                connected.set_result((r, w))

        echo, _ = await loop.create_datagram_endpoint(
            lambda: _UDP(lambda d, a: echo.sendto(d, a)), local_addr=(ip, 16000))
        async with await asyncio.start_server(handle, ip, 43021):
            r, w = await asyncio.wait_for(connected, 50)
        offer = await rpc("create", mode="auto", params=dict(name="fixture", protocol="miga", mirror_ip=MIRROR))
        rid = offer["offer"]["route_id"]
        # Occupy the old TCP port throughout issue, transfer and target restart.
        guard = socket.socket()
        guard.bind((ip, offer["offer"]["target_port"]))
        print("PASS legacy TCP port occupied", guard.getsockname())
        await send(w, offer["offer"])
        reservation = await read(r)
        receipt = await rpc("commit", params=reservation, managed=True)
        assert "invitation" not in receipt
        for _ in range(200):
            current = await rpc("status", id=rid, recover=True)
            if "invitation" in current:
                assert current["phase"] == "peer_issued"
                print("PASS durable issued")
                break
            await asyncio.sleep(.1)
        else:
            print("ISSUE", current["phase"], await rpc("inspect", id=rid))
            raise TimeoutError("issue")
        for revision, (mode, path) in enumerate([("auto", "miga"), ("https", "https_h3"),
                                                  ("tls", "tls"), ("miga", "miga")]):
            if revision:
                await rpc("set_mode", id=rid, revision=revision-1, mode=mode)
            await wait_path(rid, path, revision)
            await send(w, [path, revision])
            assert await read(r) == "ok"
        bg.cancel()
        await asyncio.gather(bg, return_exceptions=True)
        await service.close()
        service = Access(root)
        bg = asyncio.create_task(refresh())
        await wait_path(rid, "miga", 3)
        print("PASS restarted target")
        await send(w, ["miga", 3])
        assert await read(r) == "ok"
        revision = service.route(rid)["revision"]
        await service.execute(request("update", dict(id=rid, revision=revision, limit=2)))
        await asyncio.sleep(2)
        await wait_path(rid, "miga", 3)
        await send(w, ["miga", 3])
        assert await read(r) == "ok"
        revision = service.route(rid)["revision"]
        await service.execute(request("revoke", dict(id=rid, revision=revision)))
        await send(w, "revoked")
        assert await read(r) == "blocked"
        await send(w, "done")
        await read(r)
    else:
        for _ in range(100):
            try:
                r, w = await asyncio.open_connection(TARGET, 43021)
                break
            except ConnectionRefusedError:
                await asyncio.sleep(.2)
        offer = await read(r)
        rid = offer["route_id"]
        reserve = await rpc("reserve", mode="auto", managed=True, params=offer)
        await send(w, reserve["reservation"])
        entry = (ip, reserve["reservation"]["entry_port"])
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.setblocking(False)
        while True:
            command = await read(r)
            if command == "done":
                await send(w, "ok")
                break
            if command == "revoked":
                await asyncio.sleep(.5)
                s.sendto((16000).to_bytes(2, "big") + b"revoked", entry)
                try:
                    await asyncio.wait_for(loop.sock_recv(s, 4096), 1)
                except asyncio.TimeoutError:
                    print("PASS no traffic after revoke")
                    await send(w, "blocked")
                    continue
                raise AssertionError("revoked path delivered data")
            path, revision = command
            await wait_path(rid, path, revision)
            await asyncio.sleep(.4)
            for size in (64, 1200, 1400, 1500):
                for _ in range(5):
                    payload = (16000).to_bytes(2, "big") + os.urandom(size)
                    s.sendto(payload, entry)
                    assert await asyncio.wait_for(loop.sock_recv(s, 4096), 3) == payload
            print("PASS", path, "20 UDP")
            await send(w, "ok")
        s.close()
    bg.cancel()
    await asyncio.gather(bg, return_exceptions=True)
    await service.close()
    if target:
        guard.close()
    else:
        print("PAIR PASS ACCESS")


if __name__ == "__main__":
    asyncio.run(main())
