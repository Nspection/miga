"""Isolated release and job fixtures. No installer, network or systemd process is started."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import re
import sqlite3
from contextlib import closing
import tarfile
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
import zipfile

spec = importlib.util.spec_from_file_location("vpn_update", Path(__file__).resolve().parents[1] / "vpn-update.py")
update = importlib.util.module_from_spec(spec)
spec.loader.exec_module(update)


class UpdateTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.actor = "1" * 32
        self.job_id = "2" * 32
        self.sha = "3" * 64
        self.job = dict(actor=self.actor, channel="stable", sha256=self.sha, target="vpn")
        self.jobs = self.root / "jobs"
        self.jobs.mkdir(mode=0o700)
        with closing(sqlite3.connect(self.root / "clients.sqlite3")) as db, db:
            db.execute("CREATE TABLE clients(id BLOB, role TEXT, revoked INT, expires_at INT)")
            db.execute("INSERT INTO clients VALUES(?, 'admin', 0, 0)", (bytes.fromhex(self.actor),))
        patches = patch.multiple(update, JOBS=self.jobs, STATE=self.root, MIRROR=self.root / "installed.py",
                                 CONFIG=self.root / "config", BINARY=self.root / "installed", LOCK=str(self.root / "lock"))
        patches.start()
        self.addCleanup(patches.stop)
        update.MIRROR.write_text('MODULE_REVISION = "3.4.0"')
        self.staging = self.root / "staging"
        self.staging.mkdir()

    def test_jobs(self):
        with patch.object(update.subprocess, "run") as launch:
            args = ("update", self.actor, self.job_id, "stable", self.sha, "vpn")
            self.assertEqual(update.request(*args), {"state": "accepted"})
            self.assertEqual(update.request(*args), {"state": "accepted"})
            self.assertEqual(launch.call_count, 1)
            self.assertEqual(launch.call_args.args[0][-3:], ["worker", self.actor, self.job_id])
            self.assertEqual(update.request("update_status", self.actor, self.job_id), {"state": "accepted"})
            with self.assertRaisesRegex(ValueError, "request_conflict"):
                update.request(*args[:-1], "site")
            with self.assertRaisesRegex(ValueError, "invalid_request"):
                update.request(*args[:3], "untrusted", self.sha, "vpn")
            with self.assertRaisesRegex(ValueError, "invalid_request"):
                update.request(*args[:3], "stable", self.sha + "x", "vpn")
            with self.assertRaisesRegex(ValueError, "permission_denied"):
                update.request("update_status", "f" * 32, self.job_id)
            with patch.object(update, "execute") as execute:
                update.request("worker", self.actor, self.job_id)
                execute.assert_called_once()
            with closing(sqlite3.connect(self.root / "clients.sqlite3")) as db, db:
                db.execute("UPDATE clients SET expires_at=1")
            with self.assertRaisesRegex(ValueError, "permission_denied"):
                update.request("worker", self.actor, self.job_id)

    def fixture(self, name="miga_server"):
        blob = io.BytesIO()
        with tarfile.open(fileobj=blob, mode="w:gz") as archive:
            member = tarfile.TarInfo(name)
            member.size = 3
            archive.addfile(member, io.BytesIO(b"ELF"))
        self.job["sha256"] = hashlib.sha256(blob.getvalue()).hexdigest()
        apk = io.BytesIO()
        with zipfile.ZipFile(apk, "w") as package:
            package.writestr("assets/vpn-server/server-bundle.dat", blob.getvalue())
        data = apk.getvalue()
        manifest = dict(channel="stable", sequence=12, android_path="/release/MIGA.apk",
                        android_size=len(data), android_sha256=hashlib.sha256(data).hexdigest())
        def verify(path, size, digest):
            if size != path.stat().st_size or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
                raise ValueError("invalid_apk")
        mirror = SimpleNamespace(RELEASE_KEYS=object(), NAME=re.compile(r"MIGA\.apk"), MAX_ARTIFACT_BYTES=10000,
                                 github_release=Mock(return_value=(manifest, None, "https://example.invalid/", {"MIGA.apk"})),
                                 github_fetch=Mock(side_effect=lambda url, dest, limit: dest.write_bytes(data)),
                                 verify_artifact=Mock(side_effect=verify))
        return mirror, manifest

    def test_download(self):
        mirror, _ = self.fixture()
        package, key, seq = update.download(mirror, self.staging, self.job)
        self.assertEqual((key, seq), ("sequence-stable", 12))
        self.assertEqual((package / "miga_server").read_bytes(), b"ELF")
        mirror.github_release.assert_called_once_with("stable", None, mirror.RELEASE_KEYS, self.staging)
        mirror.verify_artifact.assert_called_once()

    def test_reject_untrusted(self):
        mirror, manifest = self.fixture()
        mirror.github_release.side_effect = ValueError("bad_signature")
        with self.assertRaisesRegex(ValueError, "bad_signature"):
            update.download(mirror, self.staging, self.job)
        mirror.github_fetch.assert_not_called()
        mirror.github_release.side_effect = None
        manifest["android_sha256"] = self.sha
        with self.assertRaisesRegex(ValueError, "invalid_apk"):
            update.download(mirror, self.staging, self.job)
        mirror, _ = self.fixture()
        self.job["sha256"] = self.sha
        with self.assertRaisesRegex(ValueError, "bundle_mismatch"):
            update.download(mirror, self.staging, self.job)
        (self.jobs / "sequence-stable").write_text("13")
        with self.assertRaisesRegex(ValueError, "rollback"):
            update.download(mirror, self.staging, self.job)

    def test_path(self):
        mirror, _ = self.fixture("../escape")
        with self.assertRaisesRegex(ValueError, "invalid_bundle"):
            update.download(mirror, self.staging, self.job)

    def test_vpn_reinstall_and_recheck(self):
        update.CONFIG.write_text(json.dumps({"host": "example.invalid", "max_sessions": 5}))
        (self.staging / "ServerVersion.inc").write_text('"1.4.2"')
        (self.staging / "miga-mirror.py").write_text('MODULE_REVISION = "3.4.0"')
        (self.staging / "miga_server").write_bytes(b"fixture")
        update.BINARY.write_bytes(b"fixture")
        with patch.object(update, "read_version", return_value="1.4.2"), patch.object(update.subprocess, "run") as run:
            self.assertEqual(update.install(self.staging, self.job, "sequence-stable", 1), "1.4.2")
            self.assertEqual(run.call_args.args[0], ["/bin/bash", "install.sh", "--update", "example.invalid"])
            self.assertEqual(json.loads(update.CONFIG.read_text())["max_sessions"], 5)
            with closing(sqlite3.connect(self.root / "clients.sqlite3")) as db, db:
                db.execute("UPDATE clients SET revoked=1")
            with self.assertRaisesRegex(ValueError, "permission_denied"):
                update.install(self.staging, self.job, "sequence-stable", 1)
            self.assertEqual(run.call_count, 1)

    def test_downgrade_and_site(self):
        (self.staging / "ServerVersion.inc").write_text('"1.4.2"')
        (self.staging / "miga-mirror.py").write_text('MODULE_REVISION = "3.5.0"')
        self.job["target"] = "site"
        with patch.object(update, "read_version", return_value="1.4.3") as binary, patch.object(update.subprocess, "run") as run:
            with self.assertRaisesRegex(ValueError, "rollback"):
                update.install(self.staging, self.job, "sequence-stable", 1)
            binary.assert_called_once_with(update.BINARY)
            run.assert_not_called()
            binary.return_value = "1.4.2"
            run.side_effect = lambda *a, **kw: update.MIRROR.write_text('MODULE_REVISION = "3.5.0"')
            self.assertEqual(update.install(self.staging, self.job, "sequence-stable", 1), "3.5.0")
            self.assertEqual(run.call_args.args[0], ["/bin/bash", "install-admin.sh", "--mirror-only", "3.4.0"])


if __name__ == "__main__":
    unittest.main()
