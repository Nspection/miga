import asyncio
from contextlib import ExitStack
from dataclasses import replace
import secrets
import socket
import sys
import time

from miga_v3_relay import MAX_FRAME, PROBE_REPLY, PROBE_REQUEST, V3Credentials, V3Offer, V3Relay


# RFC 7748 test key. Never used by the adapter itself.
KEY = bytes.fromhex("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")
PUBLIC = bytes.fromhex("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")


class Wire:
    def __enter__(self):
        self.stack = ExitStack()
        self.loop = asyncio.get_running_loop()
        self.nodes = tuple(self._socket() for _ in range(2))
        self.proxies = tuple(self._socket() for _ in range(2))
        for node, proxy in zip(self.nodes, self.proxies):
            node.connect(proxy.getsockname())
            proxy.connect(node.getsockname())
        self.tx = [0, 0]
        self.drop_commit = True
        self.dropped = 0
        self.capture = None
        self.duplicate = False
        self.mutate = False
        for side, proxy in enumerate(self.proxies):
            self.loop.add_reader(proxy, self._transfer, side)
            self.stack.callback(self.loop.remove_reader, proxy)
        return self

    def __exit__(self, *_):
        self.stack.close()

    def _socket(self):
        fd = self.stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
        fd.bind(("127.0.0.1", 0))
        fd.setblocking(False)
        return fd

    def _transfer(self, side):
        try:
            data = self.proxies[side].recv(65507)
        except BlockingIOError:
            return
        self.tx[side] += 1
        if self.drop_commit and side == 0 and self.tx[side] == 7:
            self.dropped += 1
            return
        if len(data) > 1200:
            self.capture = data
            if self.mutate:
                data = data[:-1] + bytes([data[-1] ^ 1])
                self.mutate = False
            if self.duplicate:
                self.proxies[1 - side].send(data)
                self.duplicate = False
        self.proxies[1 - side].send(data)


def refresh(*ends):
    deadline = time.monotonic_ns() + 490_000_000
    assert all(end.authorize_until(deadline) for end in ends)


async def receive(queue, expected):
    actual = await asyncio.wait_for(queue.get(), 1)
    assert actual == expected, (len(actual), len(expected))


async def quiet(*queues):
    await asyncio.sleep(.09)
    assert all(queue.empty() for queue in queues)


async def exchange(helper, creds):
    target_creds = replace(creds, private_key=KEY)
    inbox = [asyncio.Queue(), asyncio.Queue()]
    with Wire() as wire:
        a = V3Relay(helper, "initiator", wire.nodes[0], creds, inbox[0].put_nowait)
        b = V3Relay(helper, "responder", wire.nodes[1], target_creds, inbox[1].put_nowait)
        started = time.monotonic()
        try:
            await asyncio.gather(a.__aenter__(), b.__aenter__())
            assert a.session and a.session == b.session and wire.dropped == 1
            print("PASS V3 TURN/Noise/Commit over real UDP, one dropped Commit, recovered in %.0f ms"
                  % ((time.monotonic() - started) * 1000))

            assert not a.send(b"precommit") and not b.send(b"precommit")
            probe = PROBE_REQUEST + secrets.token_bytes(1495)
            for index, sender in enumerate((a, b)):
                assert sender.send(probe)
                await receive(inbox[index], PROBE_REPLY + probe[5:])
            assert inbox[0].empty() and inbox[1].empty()
            print("PASS bidirectional 1500-byte protected candidate probes while data gate is closed")

            refresh(a, b)
            for length in (64, 1200, 1400, 1500, 1508, MAX_FRAME):
                for index, sender in enumerate((a, b)):
                    packet = secrets.token_bytes(length)
                    assert sender.send(packet)
                    await receive(inbox[1 - index], packet)
            print(f"PASS bidirectional data 64/1200/1400/1500/1508/{MAX_FRAME} bytes over local IPC and UDP")

            payload = b"private route data" * 100
            wire.mutate = True
            assert a.send(payload)
            await quiet(*inbox)
            wire.duplicate = True
            assert a.send(payload)
            await receive(inbox[1], payload)
            assert payload not in wire.capture
            await quiet(*inbox)
            print("PASS ciphertext tampering rejected and duplicate delivered once")

            b.fence()
            assert not b.send(b"fenced")
            assert a.send(b"fenced peer")
            await quiet(*inbox)
            refresh(a, b)
            assert a.send(b"renewed")
            await receive(inbox[1], b"renewed")
            await asyncio.sleep(.53)
            assert not a.send(b"stale local lease")
            refresh(a)
            assert a.send(b"stale peer lease")
            await quiet(*inbox)
            await a.aclose()
            await asyncio.wait_for(a._proc.wait(), .5)
            print("PASS closed local IPC reaps helper, lease expiry and explicit fence block forwarding")
        finally:
            await asyncio.gather(a.aclose(), b.aclose())


async def reject_mismatched_credentials(helper, creds, changed):
    with Wire() as wire:
        wire.drop_commit = False

        async def open_side(role, udp, keys):
            async with V3Relay(helper, role, udp, keys, lambda _: None, timeout=.8):
                return False

        result = await asyncio.gather(
            open_side("initiator", wire.nodes[0], changed),
            open_side("responder", wire.nodes[1], replace(creds, private_key=KEY)),
            return_exceptions=True,
        )
        assert all(isinstance(error, asyncio.TimeoutError) for error in result), result


async def main(helper):
    creds = V3Credentials(secrets.token_bytes(16), PUBLIC, secrets.token_bytes(32))
    await exchange(helper, creds)
    await reject_mismatched_credentials(helper, creds, replace(creds, candidate=secrets.token_bytes(16)))
    await reject_mismatched_credentials(helper, creds, replace(creds, secret=secrets.token_bytes(32)))
    print("PASS mismatched candidate and secret rejected before V3 session readiness")


def test_public_offers():
    route, candidate = secrets.token_hex(16), secrets.token_hex(16)
    for generations in ((1, 1), (1, 2)):
        a = V3Offer("initiator", route, generations[0], candidate)
        b = V3Offer("responder", route, generations[1], candidate)
        a_public, b_public = a.public(), b.public()
        c, d = a.finish(b_public), b.finish(a_public)
        assert c.server_key == d.server_key and c.candidate == d.candidate == bytes.fromhex(candidate)
        assert (c.secret == d.secret) == (generations[0] == generations[1])
        assert not c.private_key and len(d.private_key) == 32
        try:
            a.finish(b_public)
        except ValueError as error:
            assert str(error) == "v3_offer_consumed"
        else:
            raise AssertionError("Public offer reused")
    print("PASS public-only offer produces role-bound credentials, generation mismatch and reuse rejected")


if __name__ == "__main__":
    if sys.argv[1] == "--offer":
        test_public_offers()
    else:
        asyncio.run(main(sys.argv[1]))
