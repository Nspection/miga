"""Test two Linux guests linked over virtual Ethernet, with real route-pinned mTLS control."""

import asyncio
from pathlib import Path
import secrets
import socket
import ssl
import statistics
import sys
import time

import miga_relay as relay
import miga_transit as transit
from miga_v3_relay import PROBE_REPLY, PROBE_REQUEST, V3Offer, V3Relay


ROUTE = "42" * 16
TARGET = ("192.0.2.10", 45310)
MIRROR = ("192.0.2.11", 45311)
CONTROL = (TARGET[0], 44221)
HELPER = "/miga-transit-v3"


async def target(cfg, udp):
    ready = asyncio.get_running_loop().create_future()
    active = None

    def handle(reader, writer):
        def negotiate(values):
            candidate, remote = values
            local = V3Offer("responder", ROUTE, 1, candidate)
            public = local.public()
            ready.set_result((link, local.finish(remote)))
            return public

        def grant(session):
            return bool(active and active.session == session and
                        active.authorize_until(time.monotonic_ns() + 490_000_000))

        def revoke(session):
            if not active or session != active.session:
                return False
            active.fence()
            return True

        link = relay.ControlLink(reader, writer, cfg, {"offer": negotiate, "grant": grant, "revoke": revoke})
        print("PASS route-pinned TLS control", writer.get_extra_info("ssl_object").version())

    async with await asyncio.start_server(handle, *CONTROL, ssl=relay.control_context(cfg, True)):
        link, credentials = await asyncio.wait_for(ready, 40)

        def echo(data):
            assert active.send(data)

        async with V3Relay(HELPER, "responder", udp, credentials, echo) as active:
            print("PASS V3 Noise/Commit on target guest")
            await link.task


async def mirror(cfg, udp):
    context = relay.control_context(cfg, False)
    for _ in range(75):
        try:
            reader, writer = await asyncio.open_connection(*CONTROL, ssl=context)
            break
        except ConnectionRefusedError:
            await asyncio.sleep(.5)
    else:
        raise TimeoutError("route control unavailable")
    link = relay.ControlLink(reader, writer, cfg, {})
    queue = asyncio.Queue()
    candidate = secrets.token_hex(16)
    local = V3Offer("initiator", ROUTE, 1, candidate)
    peer = await link.request("offer", [candidate, local.public()])
    credentials = local.finish(peer)
    try:
        async with V3Relay(HELPER, "initiator", udp, credentials, queue.put_nowait) as endpoint:
            print("PASS public offers over route-pinned", writer.get_extra_info("ssl_object").version())
            assert not endpoint.send(b"not committed")
            probe = PROBE_REQUEST + secrets.token_bytes(1495)
            assert endpoint.send(probe)
            assert await asyncio.wait_for(queue.get(), 1) == PROBE_REPLY + probe[5:]
            print("PASS protected 1500-byte probe on 1500 MTU")
            for length in (64, 1200, 1400, 1500, 1508):
                samples = []
                for _ in range(20):
                    assert await link.request("grant", endpoint.session)
                    assert endpoint.authorize_until(time.monotonic_ns() + 490_000_000)
                    data = secrets.token_bytes(length)
                    before = time.monotonic_ns()
                    assert endpoint.send(data)
                    actual = await asyncio.wait_for(queue.get(), 2)
                    assert actual == data
                    samples.append((time.monotonic_ns() - before) / 1_000_000)
                print("PASS UDP roundtrip", length, "n=20 median_ms", round(statistics.median(samples), 3),
                      "max_ms", round(max(samples), 3))
            assert await link.request("revoke", endpoint.session)
            assert endpoint.send(b"target gate closed")
            try:
                await asyncio.wait_for(queue.get(), .25)
            except asyncio.TimeoutError:
                print("PASS target fence dropped mirror data with local lease still valid")
            else:
                raise AssertionError("Target accepted revoked data")
    finally:
        link.close()
        await link.task
    print("PAIR PASS MIGA 3.0 UDP")


async def main(is_target):
    role = "target" if is_target else "mirror"
    peer_pem = Path("/other.pem").read_text()
    config = dict(route_id=ROUTE, protocol="miga", target_ip=TARGET[0], target_port=TARGET[1],
                  runtime="/tmp/status", limit=1, expires_at=0)
    config.update(source_ip="127.37.0.42" if is_target else None, entry_ip=MIRROR[0], entry_port=MIRROR[1])
    cfg = transit.install(role, config, peer_pem, "/identity")
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        udp.bind(TARGET if is_target else MIRROR)
        udp.connect(MIRROR if is_target else TARGET)
        print(sys.version.split()[0], ssl.OPENSSL_VERSION, "role", role,
              "MTU", Path("/sys/class/net/eth0/mtu").read_text().strip())
        await (target(cfg, udp) if is_target else mirror(cfg, udp))


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1] == "10"))
