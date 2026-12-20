"""Run only in a disposable Linux network namespace with dummy stub37, NET_ADMIN and TUN.
A real MIGA target and access service, a second access daemon with a synthetic
mirror status file, real AmneziaWG engines and packet clients. No outside network.
"""
import asyncio
import configparser
import json
import os
from pathlib import Path
import secrets
import signal
import socket
import sqlite3
import struct
import subprocess
import time


def checksum(data):
    total = sum(struct.unpack("!%dH" % (len(data) // 2), data))
    while total > 65535:
        total = (total >> 16) + (total & 65535)
    return struct.pack("!H", total ^ 65535)


async def ping(protocol, config, blocked=False):
    parsed = configparser.ConfigParser()
    parsed.read_string(config)
    source = parsed["Interface"]["Address"].split("/")[0]
    gateway = source.rsplit(".", 1)[0] + ".1"
    host, port = parsed["Peer"]["Endpoint"].split(":")
    if not blocked:
        subprocess.run(["iptables", "-I", "INPUT", "-i", "miga+", "-s", source, "-d", gateway,
                        "-p", "icmp", "--icmp-type", "echo-request", "-j", "ACCEPT"], check=True)
    body = bytes.fromhex("0800000000370001") + secrets.token_bytes(24)
    body = body[:2] + checksum(body) + body[4:]
    ip = bytes.fromhex("450000340037000040010000") + socket.inet_aton(source) + socket.inet_aton(gateway)
    packet = ip[:10] + checksum(ip) + ip[12:] + body
    adapter = await asyncio.create_subprocess_exec("./migaawg" + ("20" if protocol == "awg2" else "31"),
        stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp.setblocking(False)
    udp.connect((host, int(port)))

    async def send(kind, value):
        adapter.stdin.write(struct.pack("!BH", kind, len(value)) + value)
        await adapter.stdin.drain()

    async def read():
        kind, size = struct.unpack("!BH", await adapter.stdout.readexactly(3))
        return kind, await adapter.stdout.readexactly(size)

    async def incoming():
        while True:
            data = await asyncio.get_running_loop().sock_recv(udp, 4096)
            await send(2, data)

    async def outgoing():
        while True:
            kind, data = await read()
            if kind == 0:
                assert not data
                await send(1, packet)
                continue
            if kind == 1:
                assert data[20] == 0 and data[28:] == packet[28:]
                return True
            assert kind == 2
            udp.send(data)

    task = asyncio.create_task(incoming())
    try:
        await send(0, config.encode())
        # The engine can emit a keepalive datagram before its ready frame.
        try:
            result = await asyncio.wait_for(outgoing(), 2.5)
        except (asyncio.TimeoutError, ConnectionRefusedError):
            result = False
        assert result != blocked, ("unexpected traffic" if blocked else "no ping reply")
    finally:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
        udp.close()
        if adapter.returncode is None:
            adapter.terminate()
        await adapter.wait()


async def execute(op, params, request=None, expected_error=None):
    proc = await asyncio.create_subprocess_exec("./miga_server-linux", "access", op, "--request-id",
                  request or secrets.token_hex(16), "--json", "--config", "config.json",
                  stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
    raw, _ = await asyncio.wait_for(proc.communicate(json.dumps(params).encode()), 12)
    answer = json.loads(raw)
    if expected_error:
        assert proc.returncode and answer.get("error") == expected_error, (op, answer.get("error"))
        return
    assert not proc.returncode and "error" not in answer, (op, answer.get("error"))
    return answer


async def mirror_command(mirror, op, params, actor="owner", expected=None):
    reader, writer = await asyncio.open_unix_connection(str(mirror / "access.sock"))
    try:
        cmd = dict(actor=actor, operation=op, params=params, request_id=secrets.token_hex(16), maximum=1133)
        writer.write(json.dumps(cmd).encode() + b"\n")
        await writer.drain()
        result = json.loads(await asyncio.wait_for(reader.readline(), 12))
        assert result.get("error") == expected, (op, result.get("error"))
        return result
    finally:
        writer.close()
        await writer.wait_closed()


async def lost_reservation(mirror):
    # The reserve response never reaches the target. No target peer or
    # transport exists, so only the management path can finish the cleanup.
    rid = secrets.token_hex(16)
    key = dict(id=rid)
    creator = secrets.token_bytes(16)
    with sqlite3.connect(mirror / "clients.sqlite3") as db:
        db.execute("INSERT INTO clients(id,secret,name,max_connections,role,expires_at,pending_claim) "
                   "VALUES(?,?,'temporary admin',1,'admin',0,0)", (creator, secrets.token_bytes(32)))
    offer = await execute("create", dict(protocol="awg31", name="lost", mirror_ip="127.0.0.3"), rid)
    await mirror_command(mirror, "reserve", offer, creator.hex())
    with sqlite3.connect(mirror / "clients.sqlite3") as db:
        assert db.execute("UPDATE clients SET revoked=1 WHERE id=?", (creator,)).rowcount == 1
    await mirror_command(mirror, "inspect", key, creator.hex(), "permission_denied")
    initial = await execute("inspect", key)
    assert not initial["issued"]
    await execute("cancel", dict(key, revision=initial["revision"]))
    local = await execute("inspect", key)
    assert local["revoked"] and not local["pending"] and local["proof"]
    remote = await mirror_command(mirror, "inspect", key)
    assert not remote["issued"] and not remote["revoked"]
    assert local["mode"] == "target" and remote["mode"] == "mirror"
    assert local["binding"] and all(local[k] == remote[k] for k in ("id", "binding", "target_ip", "mirror_ip"))
    await mirror_command(mirror, "cancel", dict(key, revision=remote["revision"]), expected="mirror_cleanup_pending")
    pending = await mirror_command(mirror, "inspect", key)
    assert pending["revoked"] and pending["pending"]
    await mirror_command(mirror, "confirm", dict(key, proof=local["proof"]))
    for final in (await execute("inspect", key), await mirror_command(mirror, "inspect", key)):
        assert final["binding"] == local["binding"] and final["revoked"] and not final["pending"]
    print("PASS lost reserve reply and revoked mirror admin, confirmed cleanup without transit", flush=True)


async def test():
    if not Path("/.dockerenv").exists() or not Path("/sys/class/net/stub37").exists():
        raise RuntimeError("requires a disposable test container with stub37")
    os.umask(0o077)
    target, mirror = Path.cwd() / "target", Path.cwd() / "mirror"
    target.mkdir()
    mirror.mkdir()
    config = dict(protocol=2, interface="stub37", host="192.0.2.5", virtual_subnet="10.64.0.0/16",
                  max_sessions=5, state_directory=str(target), control_ports=[16600, 16631])
    Path("config.json").write_text(json.dumps(config))
    procs = [subprocess.Popen(["./miga_server-linux", "--config", "config.json"], start_new_session=True)]

    async def wait(path):
        for _ in range(100):
            if path.exists():
                return
            assert all(p.poll() is None for p in procs), "service stopped"
            await asyncio.sleep(.1)
        raise TimeoutError(path.name)

    def stop_services(keep):
        while len(procs) > keep:
            proc = procs.pop()
            # Match miga-access.service KillMode=control-group for the test daemons
            # and their AWG children. Each daemon owns a private process group.
            try:
                os.killpg(proc.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
            proc.wait(timeout=8)
        # Also run the ExecStopPost hook that systemd invokes on a service restart.
        subprocess.run(["./miga-awg-net.sh", "cleanup"], check=True, timeout=30)

    async def start_access():
        for path in (target, mirror):
            # Only a socket left by the previous test daemon can be stale here.
            stale = path / "access.sock"
            if stale.is_socket():
                stale.unlink()
            procs.append(subprocess.Popen(["python3", "-B", "miga_access.py", str(path)], start_new_session=True))
            await wait(path / "access.sock")

    async def tick():
        while True:
            state = dict(ip="127.0.0.3", max_sessions=5, sessions=0, devices={}, time=time.time(),
                         active={}, paused=False, ports=[18000], control_ports=[18000,18031])
            (mirror / "tmp").write_text(json.dumps(state))
            (mirror / "tmp").replace(mirror / "access-status.json")
            await asyncio.sleep(.5)

    ticker = asyncio.create_task(tick())
    try:
        subprocess.run(["./miga-awg-net.sh", "guard"], check=True, timeout=15)
        await wait(target / "admin.sock")
        with sqlite3.connect(target / "clients.sqlite3") as db, sqlite3.connect(mirror / "clients.sqlite3") as other:
            db.backup(other)
        await start_access()
        await wait(target / "access-status.json")
        assert (await execute("status", {}))["max_sessions"] == 5
        for _ in range(40):
            if Path("/var/lib/miga-awg/engines.sqlite3").exists():
                with sqlite3.connect("/var/lib/miga-awg/engines.sqlite3") as db:
                    if db.execute("SELECT count(DISTINCT port) FROM engines WHERE route=''").fetchone()[0] == 2:
                        break
            await asyncio.sleep(.1)
        else:
            raise AssertionError("direct ports not initialized before first invitation")
        await lost_reservation(mirror)
        initial = await execute("ports", {})
        assert initial["awg2"] != initial["awg31"]
        for protocol in ("miga", "awg2", "awg31"):
            for pinned in (False, True):
                print("checking", protocol, "pinned" if pinned else "direct", flush=True)
                p = dict(protocol=protocol, name="fixture")
                if pinned:
                    p["mirror_ip"] = "127.0.0.3"
                    if protocol == "awg31":
                        p["limit"] = 0
                diagnostic = dict(protocol=protocol, limit=0)
                if pinned:
                    diagnostic["mirror_ip"] = p["mirror_ip"]
                before = await execute("list", {})
                report = await execute("preflight", diagnostic)
                assert report["ok"] and report["effective_limit"] == 5
                assert before == await execute("list", {})
                key = secrets.token_hex(16)
                result = await execute("create", p, key)
                assert result == await execute("create", p, key)
                if pinned:
                    # A delegated administrator on the mirror provisions the transit.
                    creator = secrets.token_bytes(16)
                    with sqlite3.connect(mirror / "clients.sqlite3") as db:
                        db.execute("INSERT INTO clients(id,secret,name,max_connections,role,expires_at,pending_claim) "
                                   "VALUES(?,?,'test admin',1,'admin',0,0)", (creator, secrets.token_bytes(32)))
                    resp = await mirror_command(mirror, "reserve", result, creator.hex())
                    commit_id = secrets.token_hex(16)
                    result = await execute("commit", resp, commit_id)
                    assert result == await execute("commit", resp, commit_id)
                assert result["invitation"] == result["versioned_invitation"]
                assert result["id"] == key
                revision = 0
                if protocol == "miga" and not pinned:
                    row = next(row for row in (await execute("list", {}))["rows"] if row["id"] == key)
                    until = int(time.time()) + 600
                    subprocess.run(["./miga_server-linux", "client", "update", "--id", row["client_id"],
                                    "--name", "legacy", "--limit", "3", "--expires-at", str(until),
                                    "--request-id", secrets.token_hex(16), "--json", "--config", "config.json"],
                                   capture_output=True, check=True, timeout=10)
                    with sqlite3.connect(target / "clients.sqlite3") as db:
                        def read():
                            return db.execute("SELECT secret,name,max_connections,expires_at,disabled "
                                              "FROM clients WHERE revoked=0 AND ingress=0").fetchone()
                        original = read()[0]
                        for enabled in (False, True):
                            ans = await execute("update", dict(id=key, revision=revision, enabled=enabled))
                            revision = ans["revision"]
                            saved = read()
                            assert (saved[0] == original) == enabled
                            assert saved[1:] == ("legacy", 3, until, int(not enabled))
                    print("PASS legacy client update and disabled credential isolation", flush=True)
                if protocol != "miga":
                    reply = await execute("router", dict(id=key, name="fixture"))
                    await ping(protocol, reply["config"])
                    if pinned:
                        with sqlite3.connect(mirror / "clients.sqlite3") as db:
                            assert db.execute("UPDATE clients SET revoked=1 WHERE id=?", (creator,)).rowcount == 1
                        # Give the link time to refresh authorization, then connect again.
                        await asyncio.sleep(2)
                        await ping(protocol, reply["config"])
                        print("PASS new traffic after revoking mirror administrator", protocol, flush=True)
                    if pinned and protocol == "awg31":
                        # A zero quota follows the target only up to the capacity
                        # accepted by both nodes. Extending expiry must preserve it.
                        subprocess.run(["./miga_server-linux", "settings", "set", "--revision", "0",
                                        "--max-sessions", "8", "--request-id", secrets.token_hex(16),
                                        "--json", "--config", "config.json"], capture_output=True, check=True, timeout=10)
                        for _ in range(40):
                            if (await execute("status", {}))["max_sessions"] == 8:
                                break
                            await asyncio.sleep(.25)
                        else:
                            raise AssertionError("target capacity did not increase")
                        until = int(time.time()) + 1200
                        updated = await execute("update", dict(id=key, revision=revision, expires_at=until))
                        revision = updated["revision"]
                        for directory in (target, mirror):
                            with sqlite3.connect(directory / "clients.sqlite3") as db:
                                pending, expires, raw = db.execute(
                                    "SELECT pending,expires_at,data FROM access_routes WHERE id=?", (key,)).fetchone()
                                assert (pending, expires) == (0, until)
                                fields = json.loads(raw)
                                assert fields["effective_limit" if directory == target else "limit"] == 5
                        await ping(protocol, reply["config"])
                        print("PASS expiry-only after target capacity grows from 5 to 8", flush=True)
                        stop_services(1)
                        subprocess.run(["./miga-awg-net.sh", "guard"], check=True, timeout=15)
                        await start_access()
                        # A fresh pair needs to reestablish its authenticated link.
                        for attempt in range(6):
                            try:
                                await ping(protocol, reply["config"])
                                break
                            except AssertionError as error:
                                if str(error) != "no ping reply" or attempt == 5:
                                    raise
                                await asyncio.sleep(.5)
                        print("PASS same profile after restarting both access services", flush=True)
                    if not pinned:
                        old = await execute("ports", {})
                        selected = dict(awg2=old["awg2"], awg31=old["awg31"])
                        selected[protocol] = 49461 if protocol == "awg2" else 49462
                        checked = await execute("check_ports", selected)
                        assert checked["affected"] == checked["invitations"] == 1
                        assert len(checked["impact_token"]) == 64
                        change = dict(selected, expected_awg2=old["awg2"], expected_awg31=old["awg31"])
                        if protocol == "awg2":
                            change["expected_impact"] = checked["impact_token"]
                            other = await execute("router", dict(id=key, name="other"))
                            await execute("set_ports", change, expected_error="revision_conflict")
                            assert await execute("ports", {}) == old
                            await execute("revoke_device", dict(id=key, device_id=other["device_id"]))
                            checked = await execute("check_ports", selected)
                            assert checked["affected"] == checked["invitations"] == 1
                            change["expected_impact"] = checked["impact_token"]
                        # Exercise the legacy request without a preview token on awg31.
                        changed = await execute("set_ports", change)
                        assert changed == dict(selected, affected=1)
                        await ping(protocol, reply["config"], True)
                        reply["config"] = reply["config"].replace(":" + str(old[protocol]) + "\n",
                                                                  ":" + str(selected[protocol]) + "\n")
                        await ping(protocol, reply["config"])
                        print("PASS port change with same keys", protocol, flush=True)
                    await execute("revoke_device", dict(id=key, device_id=reply["device_id"]))
                    await ping(protocol, reply["config"], True)
                revoke_id = secrets.token_hex(16)
                for _ in range(2):
                    await execute("revoke", dict(id=key, revision=revision), revoke_id)
                assert all(row["id"] != key for row in (await execute("list", {}))["rows"])
                for directory in ([target, mirror] if pinned else [target]):
                    with sqlite3.connect(directory / "clients.sqlite3") as db:
                        state = db.execute("SELECT revoked,pending FROM access_routes WHERE id=?", (key,)).fetchone()
                        assert state == (1, 0), (protocol, directory.name, state)
                print("PASS", protocol, "pinned" if pinned else "direct", flush=True)
    finally:
        ticker.cancel()
        stop_services(0)


if __name__ == "__main__":
    asyncio.run(test())

