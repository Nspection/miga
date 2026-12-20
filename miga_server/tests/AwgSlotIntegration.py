"""AWG broker quota integration. Run from the workspace root after building the
Linux engines and Linux packet clients. Requires local miga37-transit:local.
    python -B miga_server/tests/AwgSlotIntegration.py
Only the disposable container changes its interfaces and firewall.
"""

import asyncio
import json
import os
from pathlib import Path
import subprocess
import sys
import time


def container():
    root = Path(__file__).resolve().parents[2]
    commands = r"""
        cp /sources/miga_awg.py /sources/miga-awg-net.sh /bin37/miga-awg20 /bin37/miga-awg31 \
           /adapters/migaawg20 /adapters/migaawg31 .
        chmod 700 miga-awg* migaawg*
        sed -i 's/\r$//' miga-awg-net.sh
        ip link add stub37 type dummy
        ip link set stub37 up
        ip addr add 192.0.2.5/24 dev stub37
        ip route add default dev stub37
        PYTHONPATH=.:/sources python3 -u -B /sources/tests/AwgSlotIntegration.py --inside
    """
    subprocess.run(["docker", "run", "--rm", "--pull=never", "--network", "none",
                    "--cap-add", "NET_ADMIN", "--device", "/dev/net/tun",
                    "-v", f"{root / 'miga_server'}:/sources:ro",
                    "-v", f"{root / 'Build/awg-linux'}:/bin37:ro",
                    "-v", f"{root / 'Build/awg-client/linux'}:/adapters:ro",
                    "-w", "/bench", "miga37-transit:local", "sh", "-ec", commands], check=True)


async def inside():
    assert Path("/.dockerenv").exists() and Path("/sys/class/net/stub37").exists()
    assert Path.cwd() == Path("/bench")
    from test_miga_access import node, request
    from AccessIntegration import ping

    service = node(Path("/bench/vps"), "192.0.2.5")
    status = dict(service.status(), max_sessions=1)
    path = str(service.directory / "slots.sock")
    os.environ["MIGA_SLOT_SOCKET"] = path

    def tick():
        service.runtime.write_text(json.dumps(dict(status, time=time.time())))

    async def heartbeat():
        while True:
            tick()
            await asyncio.sleep(.3)

    async def execute(operation, **params):
        return await service.execute(request(operation, params))

    async def profiles(protocol):
        route = await execute("create", protocol=protocol, name="test", limit=1)
        first = await execute("router", id=route["id"], name="first")
        second = await execute("router", id=route["id"], name="second")
        return route["id"], first, second

    tick()
    listener = await asyncio.start_unix_server(service.admit, path=path, limit=128)
    async with listener:
        task = asyncio.create_task(heartbeat())
        try:
            route2, first2, second2 = await profiles("awg2")
            route31, first31, second31 = await profiles("awg31")
            print("PASS 4 issued router profiles, 1 VPS slot, 1 per invitation")

            # Native MIGA shares this same flock. Represent its reservation by a separate open file.
            with service.take_slot():
                await ping("awg2", first2["config"], True)
                assert not service.awg_leases
            await ping("awg2", first2["config"])
            assert service.take_slot() is None and service.awg_count(route2) == 1
            await ping("awg31", first31["config"], True)
            assert service.awg_count(route31) == 0
            print("PASS flock blocks 2.0, then 2.0 blocks 3.1 with a single global slot")

            await execute("revoke_device", id=route2, device_id=first2["device_id"])
            for _ in range(50):
                if not service.awg_count(route2):
                    break
                await asyncio.sleep(.05)
            await ping("awg31", first31["config"])
            assert service.awg_count(route31) == 1 and service.awg_count(route2) == 0
            print("PASS remove 2.0, admit 3.1")

            status["max_sessions"] = 2
            tick()
            await ping("awg31", second31["config"], True)
            assert service.awg_count(route31) == 1
            await ping("awg2", second2["config"])
            assert len(service.awg_leases) == 2 and service.take_slot() is None
            print("PASS 2 global slots, 1 local slot, second 3.1 blocked, different 2.0 admitted")
        finally:
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
            await service.close()


if __name__ == "__main__":
    if sys.argv[1:] == ["--inside"]:
        asyncio.run(inside())
    else:
        container()
