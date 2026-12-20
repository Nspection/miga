"""Linux root fixture. Isolate service controls and all installed paths under a tempdir."""
import importlib.util
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import tempfile
import unittest
from unittest.mock import patch

SCRIPT = Path(__file__).parents[1] / "server-lifecycle.py"
SERVER = SCRIPT.parents[2] / "miga_server"


@unittest.skipUnless(hasattr(os, "geteuid") and os.geteuid() == 0, "requires isolated Linux root fixture")
class AccessLifecycle(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location("lifecycle", SCRIPT)
        m = self.m = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(m)
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = self.root = Path(temp.name)
        self.reply = {"status": "installed"}
        self.calls = []
        for key in ("ACCESS_ROOT", "AWG_STATE", "SYSTEMD", "STATE", "BINARY", "CONFIG"):
            setattr(m, key, str(root / getattr(m, key).lstrip("/")))
        self.access = Path(m.ACCESS_ROOT)
        self.third_party = root / "etc/amnezia/awg0.conf"
        for file in (self.third_party, Path(m.BINARY), Path(m.CONFIG), Path(m.SYSTEMD, m.UNIT),
                     Path(m.STATE, "identity"), Path(m.STATE, "clients.sqlite3")):
            file.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
            file.write_bytes(b"untouched")
        m.present = lambda name: root in Path(name).parents and os.path.lexists(name)
        m.firewall_plan = lambda config: []
        m.forwarding_baseline = lambda: None
        m.restore_forwarding = lambda value: None
        m.site_summary = lambda: None
        m.command = lambda *args: self.calls.append(args)
        m.unit_details = lambda name: dict(ActiveState="inactive", NeedDaemonReload="no",
                                          FragmentPath=f"{m.SYSTEMD}/{name}",
                                          LoadState="loaded" if Path(m.SYSTEMD, name).exists() else "not-found")
        script = (SERVER / "install-access.sh").read_text()
        for prefix in ("/usr/local/libexec", "/etc/systemd/system"):
            script = script.replace(prefix, str(root) + prefix)
        (root / "install-access.sh").write_text(script)
        (root / "systemctl").write_text("#!/bin/sh\nexit 0\n")
        (root / "systemctl").chmod(0o700)
        (root / m.ACCESS).write_text((SERVER / m.ACCESS).read_text())
        for name in m.ACCESS_FILES - {m.ACCESS_MARKER}:
            (root / name).write_text((SERVER / name).read_text() if name.endswith(".py") else "v1")
        self.install("install")
        self.install("commit")
        awg = Path(m.AWG_STATE)
        awg.mkdir(mode=0o700)
        self.db = awg / "engines.sqlite3"
        db = sqlite3.connect(self.db)
        db.execute("CREATE TABLE engines(version,route,slot,secret,protection)")
        db.close()
        self.db.chmod(0o600)
        keys = Path(m.STATE, "transit", "ab"*16)
        keys.mkdir(mode=0o700, parents=True)
        for name in ("cert.pem", "key.pem", "peer.pem"):
            (keys / name).write_text("fixture")
        activation = Path(m.STATE, "activation", "cd"*16)
        activation.mkdir(mode=0o700, parents=True)
        for name in ("cert.pem", "key.pem"):
            (activation / name).write_text("fixture")
        with socket.socket(socket.AF_UNIX) as sock:
            sock.bind(m.STATE + "/access.sock")
        Path(m.STATE, "access-status.json").write_text("{}")

    def install(self, action, expect=True):
        result = subprocess.run(["bash", str(self.root / "install-access.sh"), action],
                                env=dict(os.environ, PATH=str(self.root)+":"+os.environ["PATH"]))
        self.assertEqual(result.returncode == 0, expect)
        self.assertEqual(self.third_party.read_bytes(), b"untouched")

    def preview(self):
        return self.m.removal_plan(self.reply, {}, True)[-1]

    def test_upgrade_rollback_and_full_removal(self):
        m = self.m
        with sqlite3.connect(self.db) as db:
            db.execute("ALTER TABLE engines ADD COLUMN port INTEGER")
            db.execute("CREATE UNIQUE INDEX engine_ports ON engines(port)")
        db.close()
        binary = self.access / "miga-awg20"
        (self.root / binary.name).write_text("v2")
        self.install("install")
        self.assertEqual(binary.read_text(), "v2")
        with self.assertRaises(m.Rejected):
            self.preview()
        self.install("rollback")
        self.assertEqual(binary.read_text(), "v1")
        self.install("install")
        self.install("commit")
        self.assertEqual(binary.read_text(), "v2")
        token = self.preview()
        binary.write_text("changed")
        with self.assertRaisesRegex(m.Rejected, "changed"):
            m.remove_locked(self.reply, {}, token, True)
        self.assertFalse(self.calls)
        binary.write_text("v2")
        self.assertEqual(m.remove_locked(self.reply, {}, token, True), {"status": "removed"})
        self.assertEqual(self.calls[:2], [("systemctl", "stop", u) for u in (m.ACCESS, m.UNIT)])
        self.assertFalse(any("amnezia" in str(call) for call in self.calls))
        self.assertEqual(self.third_party.read_bytes(), b"untouched")

    def test_foreign_state_and_unit(self):
        m = self.m
        self.preview()
        extra = self.access / "other.conf"
        extra.symlink_to(self.third_party)
        self.install("install", False)
        with self.assertRaises(m.Rejected):
            self.preview()
        extra.unlink()
        with patch.object(m, "ACCESS_SHA256", "unknown"), self.assertRaises(m.Rejected):
            self.preview()
        db = sqlite3.connect(self.db)
        db.execute("CREATE TABLE unrelated(id)")
        db.close()
        with self.assertRaises(m.Rejected):
            self.preview()
        self.assertFalse(self.calls)
        self.assertTrue(self.third_party.exists())


if __name__ == "__main__":
    unittest.main()
