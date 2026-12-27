"""Run in a Linux test container. No system service or host paths are modified."""
import os
from pathlib import Path
import runpy
import sqlite3
import subprocess
import sys
import tempfile
import unittest

SOURCE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(SOURCE))
from miga_transport_state import TransportState

bundle = runpy.run_path(str(SOURCE / "build-vpn-install-bundle.py"))


@unittest.skipUnless(os.name == "posix" and os.geteuid() == 0, "Linux container root")
class AccessInstallTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.target = self.root / 'libexec/miga-access'
        self.unit = self.root / 'system/miga-access.service'
        self.unit.parent.mkdir()
        self.state = self.root / 'state'
        self.state.mkdir()
        self.script = self.root / 'install-access.sh'
        self.script.write_text((SOURCE / self.script.name).read_text().replace(
            '/usr/local/libexec', str(self.target.parent)).replace('/etc/systemd/system', str(self.unit.parent)).replace(
            '/sys/class/net', str(self.root / 'interfaces')).replace('/var/lib/miga', str(self.state)))
        self.source_access = self.root / 'miga_access.py'
        self.source_access.write_bytes(bundle['access_source']())
        for name in ('miga_awg.py', 'miga_transit.py', 'miga-awg-net.sh', self.unit.name):
            (self.root / name).write_text((SOURCE / name).read_text())
        for name in ('miga-awg20', 'miga-awg31'):
            (self.root / name).write_bytes(b'fixture')
        self.foreign = self.root / 'libexec/amneziawg'
        self.foreign.mkdir(parents=True)
        (self.foreign / 'keep').write_bytes(b'untouched')
        command = self.root / 'systemctl'
        command.write_text('#!/bin/bash\necho "$*" >> actions\n[[ $1 != "$FAIL" ]]\n')
        command.chmod(0o700)

    def tearDown(self):
        self.assertEqual((self.foreign / 'keep').read_bytes(), b'untouched')

    def action(self, op, fail='', success=True):
        run = subprocess.run(['bash', str(self.script), op], cwd=self.root, capture_output=True,
                             env=dict(os.environ, PATH=str(self.root) + ':/usr/bin:/bin', FAIL=fail))
        self.assertEqual(run.returncode == 0, success, run.stderr.decode())

    def test_install_and_revert(self):
        self.action('preflight')
        self.assertFalse(self.target.exists())
        self.action('install')
        self.assertEqual(self.target.stat().st_mode & 0o777, 0o700)
        self.assertEqual({file.name for file in self.target.iterdir()},
                         {'.miga-access-v1', 'miga_access.py', 'miga_transit.py', 'miga_awg.py',
                          'miga-awg-net.sh', 'miga-awg20', 'miga-awg31'})
        self.assertEqual(self.unit.read_bytes(), (self.root / self.unit.name).read_bytes())
        self.action('rollback')
        self.assertFalse(self.unit.exists())
        self.assertFalse(self.target.exists())

    def test_upgrade_revert_and_retry(self):
        self.action('install')
        self.action('commit')
        original = self.unit.read_bytes()
        (self.root / self.unit.name).write_bytes(original + b'# candidate\n')
        self.action('install')
        self.action('preflight', success=False)
        self.action('rollback')
        self.assertEqual(self.unit.read_bytes(), original)
        self.action('install')
        self.action('commit')
        self.assertNotEqual(self.unit.read_bytes(), original)
        self.assertFalse(self.target.with_suffix('.previous').exists())

    def legacy_installation(self):
        current = self.source_access.read_bytes()
        legacy = b'import miga_transit as transit\n'
        self.source_access.write_bytes(legacy)
        self.action('install')
        self.action('commit')
        self.source_access.write_bytes(current)
        self.action('install')
        db = sqlite3.connect(self.state / 'clients.sqlite3')
        self.addCleanup(db.close)
        db.row_factory = sqlite3.Row
        storage = TransportState(db)
        with db:
            db.execute('CREATE TABLE access_routes(id TEXT,revoked INTEGER,disabled INTEGER,pending INTEGER,expires_at INTEGER)')
            db.execute("INSERT INTO access_routes VALUES ('live',0,0,0,0),('revoked',1,0,0,0)")
            storage.set_initial('live', 'auto')
        return db, storage, legacy

    def test_legacy_rollback_preserves_database_and_preferences(self):
        db, storage, legacy = self.legacy_installation()
        self.action('rollback')
        self.assertEqual((self.target / 'miga_access.py').read_bytes(), legacy)
        self.assertEqual(storage.setting('live')['mode'], 'auto')
        self.assertEqual(db.execute("SELECT revoked FROM access_routes WHERE id='revoked'").fetchone()[0], 1)

    def test_legacy_rollback_stops_before_replacing_an_unreconciled_generation(self):
        _, storage, legacy = self.legacy_installation()
        storage.prepare('live', 'switch', 'owner', 0, 'auto', 'miga')
        storage.barrier('live', 'switch', local=True)
        self.action('rollback', success=False)
        self.assertEqual((self.target / 'miga_access.py').read_bytes(), self.source_access.read_bytes())
        self.assertEqual((self.target.with_suffix('.previous') / 'miga_access.py').read_bytes(), legacy)

    def test_enable_failure(self):
        self.action('install', 'enable', False)
        self.assertFalse(self.target.exists())
        self.assertFalse(self.unit.exists())
        self.assertFalse(list(self.target.parent.glob('miga-access*')))

    def test_unknown_content(self):
        self.action('install')
        self.action('commit')
        extra = self.target / 'other'
        extra.write_bytes(b'private')
        self.action('install', success=False)
        self.assertEqual(extra.read_bytes(), b'private')

    def test_foreign_interface(self):
        interfaces = self.root / 'interfaces'
        interfaces.mkdir()
        for iface in ('miga20', 'miga31'):
            link = interfaces / iface
            link.mkdir()
            self.action('preflight', success=False)
            self.action('install', success=False)
            self.assertFalse(self.unit.exists())
            self.assertFalse(self.target.exists())
            link.rmdir()

    def test_foreign_unit(self):
        self.unit.write_bytes(b'foreign')
        self.action('install', success=False)
        self.assertEqual(self.unit.read_bytes(), b'foreign')

    def test_link(self):
        self.target.symlink_to(self.foreign)
        self.action('install', success=False)
        self.assertTrue(self.target.is_symlink())

