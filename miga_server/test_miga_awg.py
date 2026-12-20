"""AmneziaWG profile and lifecycle checks. No actual devices or network."""
import configparser
import os
from pathlib import Path
import tempfile
import socket
import sqlite3
import unittest
from unittest.mock import patch

import miga_awg as awg


class Profiles(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        for mocked in (patch.object(awg, 'STATE', Path(tmp.name) / 'state'),
                       patch.object(awg, '_engines', {})):
            mocked.start()
            self.addCleanup(mocked.stop)
        if os.name != 'posix':
            mocked = patch.object(awg, '_private_dir', lambda path: path.mkdir(exist_ok=True))
            mocked.start()
            self.addCleanup(mocked.stop)

    def test_overlap(self):
        with patch.object(awg.subprocess, "run") as run:
            for dest in ("10.0.0.0/8", "10.212.2.0/24", "10.212.2.128/25", "10.212.2.3"):
                run.return_value.stdout = awg.json.dumps([dict(dst=dest)])
                with self.assertRaisesRegex(RuntimeError, "awg_network_conflict"):
                    awg.check_network("10.212.2.0/24")
            run.return_value.stdout = b'[{"dst":"default"},{"dst":"10.212.3.0/24"}]'
            awg.check_network("10.212.2.0/24")

    def test_identity_separation_and_restart(self):
        instances = [awg.engine_for(v, route) for v in ('2.0', '3.1') for route in (None, 'a', 'b')]
        for attr in ('port', 'interface', 'network', '_secret', '_protection'):
            self.assertEqual(len(set(getattr(e, attr) for e in instances)), len(instances))
        awg._engines.clear()
        for i, engine in enumerate(instances):
            route = (None, 'a', 'b')[i % 3]
            restarted = awg.engine_for(engine.version, route)
            self.assertEqual(engine.pinned, bool(route))
            self.assertEqual(vars(engine), vars(restarted))
        for version, route in [('3.0', None), ('2.0', ''), ('3.1', ' ')]:
            with self.assertRaises(ValueError):
                awg.engine_for(version, route)

    def test_busy_tcp_udp_and_control_range(self):
        with socket.socket() as tcp, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            tcp.bind(("127.0.0.1", 49200))
            udp.bind(("127.0.0.1", 49201))
            engines = [awg.engine_for(version, excluded=range(49202, 49210)) for version in ("2.0", "3.1")]
            pinned = awg.engine_for("2.0", "pinned", excluded=range(49202, 49210))
            ports = [e.port for e in engines] + [pinned.port]
            self.assertEqual(len(set(ports)), 3)
            self.assertGreaterEqual(min(ports), 49210)
            self.assertEqual(tcp.getsockname()[1], 49200)
            self.assertEqual(udp.getsockname()[1], 49201)
        awg._engines.clear()
        self.assertEqual(awg.engine_for("2.0").port, ports[0])
        awg._engines.clear()
        with socket.socket() as busy:
            busy.bind(("127.0.0.1", ports[0]))
            with self.assertRaisesRegex(awg.PortConflict, "port_in_use"):
                awg.engine_for("2.0")
        self.assertEqual(awg.engine_for("2.0").port, ports[0])

    def test_port_migration_preserves_issued_profiles(self):
        awg._private_dir(awg.STATE)
        db = sqlite3.connect(str(awg.STATE / "engines.sqlite3"))
        key = awg.new_key()
        with db:
            db.execute("CREATE TABLE engines(version TEXT,route TEXT,slot INTEGER UNIQUE,secret TEXT,"
                       "protection TEXT,PRIMARY KEY(version,route))")
            db.execute("INSERT INTO engines VALUES('2.0','old',21,?,?)", (key, awg.new_key()))
        db.close()
        with self.assertRaisesRegex(awg.PortConflict, "port_in_use"):
            awg.engine_for("2.0", "old", excluded={49221})
        engine = awg.engine_for("2.0", "old")
        self.assertEqual((engine.port, engine._secret), (49221, key))
        with self.assertRaisesRegex(awg.PortConflict, "port_in_use"):
            awg.engine_for("3.1", "another", excluded=range(49200, 49456))

    def test_retire_pinned_and_reuse_slot(self):
        first = awg.engine_for("3.1", "first")
        second = awg.engine_for("2.0", "second")
        slot, key = first.network, first._secret
        for route in (None, "", " "):
            with self.assertRaises(ValueError):
                awg.retire("3.1", route)
        awg.retire("3.1", "first")
        awg.retire("3.1", "first")
        with self.assertRaisesRegex(RuntimeError, "unmanaged"):
            first.start()
        third = awg.engine_for("3.1", "third")
        self.assertEqual(slot, third.network)
        self.assertNotEqual(key, third._secret)
        self.assertIs(second, awg.engine_for("2.0", "second"))

    def test_profile(self):
        for v in ('2.0', '3.1'):
            e = awg.engine_for(v, 'pinned')
            p = awg.new_peer(e.network[:-4] + '2')
            text = e.config(p, '192.0.2.33', 43123)
            cfg = configparser.ConfigParser()
            cfg.read_string(text)
            iface, remote = cfg['Interface'], cfg['Peer']
            self.assertEqual(iface['PrivateKey'], p['private_key'])
            self.assertEqual(iface['Address'], p['address'] + '/32')
            self.assertNotIn(e._secret, text)
            self.assertEqual(remote['PublicKey'], awg._public(e._secret))
            self.assertEqual(remote['Endpoint'], '192.0.2.33:43123')
            self.assertEqual('HeaderProtectionKey' in iface, v == '3.1')
            self.assertNotEqual(p['private_key'], awg.new_peer(p['address'])['private_key'])

    def test_reject_invalid_export(self):
        e = awg.engine_for('2.0')
        p = awg.new_peer('10.212.0.2')
        for host, port in [('localhost', 80), ('::1', 80), ('192.0.2.1\n[Peer]', 80),
                           ('192.0.2.1', True), ('192.0.2.1', 0), ('192.0.2.1', 65536)]:
            with self.assertRaises(ValueError):
                e.config(p, host, port)
        for change in [dict(address='10.212.0.1'), dict(address='10.212.0.255'),
                       dict(address='10.212.1.2'), dict(private_key=awg.new_key()),
                       dict(public_key=p['public_key'] + '\nremove=true')]:
            with self.assertRaises(ValueError):
                e.config(dict(p, **change), '192.0.2.1', 80)

    def test_restore_no_address_takeover(self):
        e = awg.engine_for('2.0')
        p = awg.new_peer('10.212.0.2')
        state = ['public_key=' + awg._decode(p['public_key']).hex(), 'allowed_ip=10.212.0.2/32']
        with patch.object(e, '_request', return_value=state) as request:
            e.restore(dict(address=p['address'], public_key=p['public_key']))
            with self.assertRaisesRegex(RuntimeError, 'conflict'):
                e.add(awg.new_peer(p['address']))
            with self.assertRaisesRegex(RuntimeError, 'conflict'):
                e.restore(dict(address='10.212.0.3', public_key=p['public_key']))
            self.assertTrue(all(not call.args for call in request.call_args_list))


if __name__ == '__main__':
    unittest.main()
