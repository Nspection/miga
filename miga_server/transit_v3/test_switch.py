"""Disposable QEMU guest only. Exercise the real mirror UDP entry with a fixed echo target."""
from miga_paths import Paths, tls_data_context
import asyncio, os, sys, time, statistics, ssl, socket, sqlite3, secrets
from pathlib import Path
from miga_masque import Tickets, listen
import miga_relay as relay
import miga_transit as tr
from miga_transport import RouteTransport
from miga_transport_state import TransportState
RID = '42' * 16
IP = '192.0.2.10'

async def main():
    target = sys.argv[1] == '10'
    loop = asyncio.get_running_loop()
    mode = 'target' if target else 'mirror'
    db = sqlite3.connect('/tmp/db')
    db.row_factory = sqlite3.Row
    db.execute('CREATE TABLE access_routes(id TEXT,revoked INT,disabled INT,expires_at INT)')
    db.execute('INSERT INTO access_routes VALUES(?,0,0,0)', (RID,))
    state = TransportState(db)
    state.set_initial(RID, 'auto')
    db.commit()
    controller = RouteTransport(RID, secrets.token_hex(16), 'auto')
    plane = relay.RelayPlane(controller)
    policy = [1, True, 0]
    switch = relay.Switch(plane, state, lambda: policy)
    cfg = dict(target_ip=IP, target_port=43210, protocol='miga', route_id=RID, limit=1, expires_at=0, runtime='/tmp/status', status=lambda: dict(time=int(time.time()), paused=False, ports=[41000], active={}))
    if target:
        cfg.update(source_ip='127.37.0.42')

        def reply(d, a):
            if a[0] == '127.37.0.42':
                echo.sendto(d, a)
        echo, _ = await loop.create_datagram_endpoint(lambda: tr._UDP(reply), local_addr=(IP, 41000))
    else:
        cfg.update(entry_ip='127.0.0.1', entry_port=42000)
    c = tr.install(mode, cfg, Path('/other.pem').read_text(), '/identity')
    service = await tr.serve(dict(c, transport_plane=plane, state=lambda: (1, 1), sync_state=lambda flags: None), mode)
    ctx = relay.control_context(c, target)
    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp.bind(('192.0.2.' + sys.argv[1], 44225))
    udp.connect(('192.0.2.11' if target else IP, 44225))
    v3 = ('/miga-transit-v3', udp)
    tasks = []
    if target:
        tickets = Tickets()
        active = []

        async def data(r, w):
            if active:
                await active[0].accept_tls(r, w)
            else:
                w.close()
        dserver = await asyncio.start_server(data, IP, 43211, ssl=tls_data_context(c, True))

        def handle(r, w):

            def revoke(_):
                policy[1] = False
                switch.refresh()
                return True
            paths = Paths(switch, r, w, c, v3=v3, tickets=tickets, handlers={'ready': lambda _: service._ready(), 'revoke': revoke})
            active.append(paths)
            tasks.append(asyncio.create_task(paths.run()))
            ctrl = paths.link
            print('PASS pinned control', ctrl.route[:2])
        async with listen(IP, 443, 'relay.test', '/web.pem', '/web.key', tickets):
            async with await asyncio.start_server(handle, IP, 44221, ssl=ctx) as server:
                await server.serve_forever()
    else:
        for i in range(50):
            try:
                r, w = await asyncio.open_connection(IP, 44221, ssl=ctx)
                break
            except ConnectionRefusedError:
                await asyncio.sleep(0.5)
        paths = Paths(switch, r, w, c, v3=v3)
        ctrl = paths.link
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.setblocking(False)

        async def exchange(size):
            data = 41000 .to_bytes(2, 'big') + os.urandom(size)
            start = time.monotonic()
            s.sendto(data, ('127.0.0.1', 42000))
            assert await asyncio.wait_for(loop.sock_recv(s, 65535), 3) == data
            return (time.monotonic() - start) * 1000
        await paths.miga()
        for _ in range(100):
            if plane.ready() and plane.current.path == 'miga':
                break
            await asyncio.sleep(0.1)
        else:
            raise RuntimeError(controller.inspect())
        print('PASS v3 selected')
        for path in ('https_h3', 'https_h2'):
            session = await paths.https(path, IP, 443, 'relay.test', '/web.pem')
            for _ in range(60):
                if controller.usable(path, session) and await ctrl.request('usable', session):
                    break
                await asyncio.sleep(0.1)
            else:
                raise RuntimeError(controller.inspect())
        tls_session = await paths.tls(IP, 43211)
        for _ in range(60):
            if switch.usable(tls_session) and await ctrl.request('usable', tls_session):
                break
            await asyncio.sleep(0.1)
        else:
            raise RuntimeError(controller.inspect())
        for path in ('miga', 'https_h3', 'https_h2', 'tls'):
            if path != 'miga':
                start = time.monotonic()
                if plane.current.v3:
                    udp.connect((IP, 44226))
                else:
                    plane.current.pipe.send_one = lambda packet: False
            for _ in range(80):
                if plane.ready() and plane.current.path == path:
                    break
                await asyncio.sleep(0.1)
            else:
                raise RuntimeError(controller.inspect())
            for _ in range(60):
                if service._ready() and await ctrl.request('ready', 0):
                    break
                await asyncio.sleep(0.1)
            else:
                raise RuntimeError(controller.inspect(), service.stats())
            print('PASS bilateral', state.setting(RID))
            if path == 'miga':
                # Lose only one measurement. The helper must still forward data
                # after its 500 ms lease, while the 800 ms probe is outstanding.
                candidate = plane.current
                original = candidate.v3.send
                dropped = asyncio.Event()

                def skip_probe(packet):
                    if not dropped.is_set() and packet.startswith(b'\0\0\0\0?'):
                        dropped.set()
                        return True
                    return original(packet)

                candidate.v3.send = skip_probe
                try:
                    await asyncio.wait_for(dropped.wait(), 3)
                    await asyncio.sleep(.61)
                    assert candidate.probe and not candidate.probe[1].done()
                    await exchange(1200)
                    await asyncio.sleep(.45)
                    await exchange(1500)
                    assert plane.current is candidate and plane.ready()
                    print('PASS V3 payload during lost probe beyond 500 ms, same session')
                finally:
                    candidate.v3.send = original
                slots = relay._probe_slots[loop]
                for _ in range(32):
                    await asyncio.wait_for(slots.acquire(), 2)
                try:
                    await asyncio.sleep(.85)
                    await exchange(1400)
                    assert plane.current is candidate and plane.ready()
                    print('PASS V3 payload while all 32 measurement slots busy')
                finally:
                    for _ in range(32):
                        slots.release()
            else:
                await exchange(1500)
                print('PASS automatic recovery ms', round((time.monotonic() - start) * 1000))
            for size in [64, 1200, 1400, 1500]:
                samples = [await exchange(size) for _ in range(20)]
                print('PASS', path, size, 'n=20 median_ms', statistics.median(samples), 'max_ms', max(samples))
            if path == 'tls':
                assert await ctrl.request('revoke', 0)
                await asyncio.sleep(0.6)
                assert not service._ready()
                try:
                    await exchange(100)
                except asyncio.TimeoutError:
                    print('PASS denied', service.stats())
                else:
                    raise AssertionError('revoked path forwarded')
        await paths.close()
        ctrl.close()
        print('PAIR PASS TRANSIT')
        await asyncio.sleep(2)
if __name__ == '__main__':
    asyncio.run(main())
