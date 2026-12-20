"""Isolated AmneziaWG traffic test. Run after build-awg.py with the same --cache and --go.
Needs Linux Docker with a local Debian 12 image containing Python 3, cryptography,
iptables and iproute2. No published ports or external network. The image is never pulled.
"""
import argparse
import asyncio
import configparser
import hashlib
import os
from pathlib import Path
import runpy
import subprocess
import tempfile
import time
import unittest
from unittest.mock import patch
import zipfile


def run():
    server = Path(__file__).resolve().parents[1]
    build = server.parent / "Build"
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, default=build / "awg-sources")
    parser.add_argument("--go", default="go")
    parser.add_argument("--idle", action="store_true", help="Also wait for real 120-second slot expiry")
    parser.add_argument("--image", default="miga37-transit:local")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(dir=build) as tmp:
        for suffix, tag, commit, digest in runpy.run_path(str(server / "build-awg.py"))["SOURCES"]:
            archive = args.cache / (tag + ".zip")
            if hashlib.sha256(archive.read_bytes()).hexdigest() != digest:
                raise ValueError("Unexpected source archive")
            with zipfile.ZipFile(archive) as z:
                z.extractall(tmp)
            src = Path(tmp) / ("amneziawg-go-" + commit)
            module = (src / "go.mod").read_text().split()[1]
            client = (server / "tests/RouterProbe.go.in").read_text()
            (src / "device/router_test.go").write_text(client.replace("MOD/", module + "/"))
            subprocess.run([args.go, "test", "-c", "-mod=readonly", "-o",
                            str(Path(tmp) / ("router" + suffix)), "./device"],
                           cwd=src, check=True, env=dict(os.environ, GOOS="linux",
                           GOARCH="amd64", CGO_ENABLED="0", GOWORK="off"))

        command = r"""
            mkdir /bench
            cd /bench
            cp /sources/miga_awg.py /sources/test_miga_awg.py /sources/miga_transit.py \
               /sources/test_miga_transit.py /sources/miga-awg-net.sh /bin37/miga-awg20 \
               /bin37/miga-awg31 /test37/router20 /test37/router31 .
            chmod 700 ./miga-awg* ./router*
            sed -i 's/\r$//' miga-awg-net.sh
            ip link add stub37 type dummy
            ip link set stub37 up
            ip addr add 192.0.2.5/24 dev stub37
            ip route add default dev stub37
            python3 -B -m unittest -v test_miga_awg
            PYTHONPATH=. python3 -B /sources/tests/AwgEngineTests.py
        """
        subprocess.run(["docker", "run", "--rm", "--pull=never", "--network", "none",
                        "-e", "CHECK_IDLE=" + ("1" if args.idle else "0"),
                        "--cap-add", "NET_ADMIN", "--device", "/dev/net/tun",
                        "-v", f"{server}:/sources:ro", "-v", f"{build / 'awg-linux'}:/bin37:ro",
                        "-v", f"{tmp}:/test37:ro", args.image, "sh", "-ec", command], check=True)


def inside():
    import miga_awg as awg
    from test_miga_transit import Relay

    class Suite(Relay):
        async def exchange(self, version, pinned, slots=False):
            e = awg.engine_for(version, self.rid if pinned else None)
            path = str(self.root / "slots.sock")
            with patch.dict(os.environ, {"MIGA_SLOT_SOCKET": path} if slots else {}):
                e.start()
            self.addCleanup(e.stop)
            self.ports = [e.port]
            if pinned:
                await self.start("awg2" if version == "2.0" else "awg31")

                async def tick():
                    while True:
                        self.state()
                        await asyncio.sleep(.5)

                task = asyncio.create_task(tick())
                self.addCleanup(task.cancel)
            gateway = e.network[:-4] + "1"
            p = awg.new_peer(e.network[:-4] + "2")
            e.add(p)
            def allow_ping():
                # Allow only the test peer to ping this TUN gateway in the isolated namespace.
                subprocess.run(["iptables", "-I", "INPUT", "-i", e.interface, "-s", p["address"],
                            "-d", gateway, "-p", "icmp", "--icmp-type", "echo-request",
                            "-j", "ACCEPT"], check=True)
            allow_ping()
            cfg = configparser.ConfigParser()
            cfg.read_string(e.config(p, "127.0.0.1", self.entry[1] if pinned else e.port))
            client = []
            for key, value in cfg["Interface"].items():
                if key in ("address", "dns", "mtu"):
                    continue
                if key in ("privatekey", "headerprotectionkey"):
                    key = {"privatekey": "private_key", "headerprotectionkey": "header_protection_key"}[key]
                    value = awg._decode(value).hex()
                client.append(key + "=" + value)
            peer = cfg["Peer"]
            client.extend(["public_key=" + awg._decode(peer["PublicKey"]).hex(),
                           "allowed_ip=" + peer["AllowedIPs"], "endpoint=" + peer["Endpoint"],
                           "persistent_keepalive_interval=" + peer["PersistentKeepalive"]])

            async def probe(blocked, keepalive=False):
                exe = "./router" + version.replace(".", "")
                env = dict(os.environ, ROUTER=cfg["Interface"]["Address"].split("/")[0],
                           SERVER=gateway, KEEPALIVE="yes" if keepalive else "no", BLOCKED="yes" if blocked else "no")
                proc = await asyncio.create_subprocess_exec(
                    exe, "-test.run", "^TestRouter37$", "-test.timeout", "8s",
                    stdin=asyncio.subprocess.PIPE, env=env)
                await proc.communicate(("\n".join(client) + "\n").encode())
                self.assertEqual(proc.returncode, 0)

            if slots:
                await probe(True)  # Broker unavailable
                accepted = asyncio.Queue()
                requests = []
                grant = False

                async def broker(reader, writer):
                    request = await reader.readline()
                    requests.append(request)
                    writer.write(b"1" if grant else b"0")
                    await writer.drain()
                    if grant:
                        accepted.put_nowait((reader, writer))
                    else:
                        writer.close()

                listener = await asyncio.start_unix_server(broker, path)
                self.addCleanup(listener.close)
                expected = b"awg " + awg._decode(p["public_key"]).hex().encode() + b"\n"
                await probe(True)
                self.assertEqual(requests, [expected])
                grant = True
                await probe(False, keepalive=True)
                reader, writer = await asyncio.wait_for(accepted.get(), 2)
                self.assertEqual(requests, [expected] * 2)
                self.assertFalse(reader.at_eof())
                await probe(False)
                self.assertTrue(accepted.empty(), "active lease must be reused")
                grant = False
                writer.close()
                await writer.wait_closed()
                await asyncio.sleep(.6)
                await probe(True)
                self.assertEqual(requests, [expected] * 3)
                grant = True
                await probe(False)
                reader, writer = await asyncio.wait_for(accepted.get(), 2)
                self.assertEqual(requests, [expected] * 4)
                if os.environ.get("CHECK_IDLE") == "1":
                    started = time.monotonic()
                    self.assertEqual(await asyncio.wait_for(reader.read(1), 130), b"")
                    elapsed = time.monotonic() - started
                    self.assertTrue(117 < elapsed < 130, elapsed)
                    print("PASS idle release", version, round(elapsed, 2), flush=True)
                    writer.close()
                    await probe(False)
                    reader, writer = await asyncio.wait_for(accepted.get(), 2)
                e.remove(p["public_key"])
                self.assertEqual(await asyncio.wait_for(reader.read(1), 2), b"")
                writer.close()
                self.assertTrue(accepted.empty())
                print("PASS broker unavailable, denial, keepalive, reuse, EOF, retry and removal", version, flush=True)
                return

            await probe(False)
            stats = e.stats()[p["public_key"]]
            self.assertTrue(stats["rx_bytes"] and stats["tx_bytes"] and stats["last_handshake"])
            if pinned:
                self.assertTrue(self.mirror.stats()["tx_bytes"])
            e.remove(p["public_key"])
            await probe(True)
            self.assertEqual(e.stats(), {})
            e._process.kill()
            e._process.wait(timeout=3)
            self.assertFalse(e.ready())
            e.start()
            self.assertEqual(e.stats(), {})
            allow_ping()
            e.restore(dict(address=p["address"], public_key=p["public_key"]))
            await probe(False)

        async def test20slot(self):
            await self.exchange("2.0", False, True)

        async def test31slot(self):
            await self.exchange("3.1", True, True)

        async def test20(self):
            await self.exchange("2.0", False)

        async def test31(self):
            await self.exchange("3.1", False)

        async def test20mirror(self):
            await self.exchange("2.0", True)

        async def test31mirror(self):
            await self.exchange("3.1", True)

    suite = unittest.TestSuite(Suite("test" + name) for name in ["20slot", "31slot", "20", "31", "20mirror", "31mirror"])
    raise SystemExit(not unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful())


if __name__ == "__main__":
    if Path("/.dockerenv").exists() and Path.cwd() == Path("/bench") and Path("/sys/class/net/stub37").exists():
        inside()
    else:
        run()
