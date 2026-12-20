"""MIGA-10: exercise only disposable files and local sockets."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

import miga_nginx as nginx
import miga_portal as portal
from test_miga_mirror import mirror


class Replacement(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name).resolve()
        config = self.base / "default"
        self.web = self.base / "www"
        self.web.mkdir()
        self.index = self.web / "index.html"
        self.index.write_text("MIGA old.msi old.apk")
        p = patch.multiple(nginx, ROOT=self.web, CONFIG=config, VHOST=config)
        p.start()
        self.addCleanup(p.stop)
        self.original = """server {
    listen 80 default_server;
    server_name _;
    root /var/www/html;
    location ^~ /.well-known/acme-challenge/ { try_files $uri =404; }
    location / { return 308 https://8.8.8.8$request_uri; }
}
server {
    listen 443 ssl default_server;
    server_name 8.8.8.8;
    root /var/www/html;
    ssl_certificate /var/lib/miga-site-acme/certificates/8.8.8.8.crt;
    ssl_certificate_key /var/lib/miga-site-acme/certificates/8.8.8.8.key;
    location / { try_files $uri $uri/ =404; }
}
"""
        config.write_bytes(self.original.encode())
        self.changed = self.original.replace(nginx.STATIC, nginx.PROXY)

    def test_foreign_and_concurrent(self):
        if not getattr(os, "getuid", lambda: 1)():
            self.assertEqual(nginx.legacy("8.8.8.8"), self.original)
        self.assertIsNone(nginx.legacy("1.1.1.1"))
        self.index.write_text("another site")
        self.assertIsNone(nginx.legacy())
        nginx.CONFIG.write_text("changed")
        with self.assertRaisesRegex(portal.PortalError, "nginx_conflict"):
            nginx.switch(self.original, self.changed, None, mirror.write_atomic, portal.PortalError)
        self.assertEqual(nginx.CONFIG.read_text(), "changed")

    def test_reload_rollback(self):
        def fail(*cmd, **kw):
            if not kw and "reload" in cmd:
                raise portal.PortalError("reload")
        with self.assertRaisesRegex(portal.PortalError, "nginx_reload_failed"):
            nginx.switch(self.original, self.changed, fail, mirror.write_atomic, portal.PortalError)
        self.assertEqual(nginx.CONFIG.read_bytes(), self.original.encode())
        self.assertTrue(self.index.exists())

    def test_cleanup_scope(self):
        folder = self.web / "miga-1332"
        folder.mkdir()
        msi, apk = "MIGA-1.3.32-x64.msi", "MIGA-1.3.19-qa.apk"
        keep = {"MIGA-family-photos.tar.gz", "SHA256SUMS.txt", "MIGA-1.3.31-x64.msi",
                "other.txt", "MIGA-family.apk"}
        for name in keep | {msi, apk}:
            (folder / name).write_bytes(b"package")
        backups = self.web / "miga-backups"
        backups.mkdir()
        for name in keep | {msi}:
            (backups / name).touch()
        self.index.write_text(
            f'<a href="/miga-1332/{msi}">Windows</a><a href="miga-1332/{apk}">Android</a>'
            '<a href="/miga-1332/MIGA-family.apk">Other</a>'
            f'<a href="/miga-backups/{msi}">Backup</a>')
        import hashlib
        records = [dict(path="/miga-1332/" + name, size=7, sha256=hashlib.sha256(b"package").hexdigest())
                   for name in (msi, apk)]
        with patch.object(nginx, "legacy", return_value=nginx.PROXY):
            self.assertEqual([], nginx.retire_old_downloads("8.8.8.8", records,
                                                           mirror.remove_verified, mirror.MirrorError))
        self.assertTrue(self.index.exists())
        self.assertEqual(keep, {p.name for p in folder.iterdir()})
        self.assertEqual(keep | {msi}, {p.name for p in backups.iterdir()})

    def test_suggestion(self):
        with patch.object(mirror, "DEFAULT_STATE_DIR", self.base), patch.object(
                mirror, "github_release", side_effect=[mirror.MirrorError("github_release_missing"), True]):
            self.state_dir = self.base
            self.assertEqual("qa", mirror.suggested_channel(self))
        with patch.object(mirror, "DEFAULT_STATE_DIR", self.base), patch.object(
                mirror, "github_release", side_effect=mirror.MirrorError("signature")) as fetch:
            self.assertEqual("stable", mirror.suggested_channel(self))
            self.assertEqual(1, fetch.call_count)

    @unittest.skipUnless(shutil.which("nginx") and hasattr(os, "getuid") and os.getuid() == 0, "Linux nginx lab")
    def test_nginx_to_unix(self):
        import socket
        self.base.chmod(0o755)
        script = Path(__file__).with_name("miga-site.py")
        site = self.base / "site.py"
        sock = self.base / "http.sock"
        site.write_text(script.read_text().replace(nginx.SOCKET, str(sock)))
        (self.web / "miga").mkdir()
        (self.web / "miga/index.html").write_text("published")
        upstream = nginx.PROXY.replace(nginx.SOCKET, str(sock))
        front = self.base / "front.sock"
        cfg = self.base / "nginx.conf"
        cfg.write_text(f"user www-data;\npid {self.base}/pid;\nerror_log stderr;\nevents {{}}\n"
                       f"http {{access_log off; server {{listen unix:{front}; {upstream} }} }}")
        children = []
        try:
            for cmd in ([sys.executable, str(site), "--root", str(self.web), "--nginx"],
                        ["nginx", "-c", str(cfg), "-g", "daemon off;"]):
                children.append(subprocess.Popen(cmd))
            for _ in range(80):
                if sock.is_socket() and front.is_socket():
                    break
                time.sleep(.05)
            shutil.chown(sock, group="www-data")
            with socket.socket(socket.AF_UNIX) as stream:
                stream.settimeout(5)
                stream.connect(str(front))
                stream.sendall(b"GET /miga/ HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n")
                with stream.makefile("rb") as data:
                    self.assertIn(b"published", data.read())
        finally:
            for proc in reversed(children):
                proc.terminate()
                proc.wait(timeout=5)

    def test_existing_vhost_plan(self):
        import argparse
        args = argparse.Namespace(origin="https://8.8.8.8", service_dir=self.base,
                                  state_dir=self.base, unit_dir=self.base, tls_dir=self.base)
        def command(*args, **kwargs):
            if args[0] == "ss":
                return 'LISTEN users:(("nginx",pid=100,fd=3))'
            return {"ip": "inet 8.8.8.8/32", "systemctl": "active",
                    "nginx": "", "/usr/bin/docker": "linux"}.get(args[0])
        with patch.object(portal, "run", side_effect=command), patch.object(nginx, "legacy", return_value=self.original), \
                patch.object(nginx, "trusted"), patch.object(portal, "candidate", return_value=(7, 4)), \
                patch.object(portal, "free", return_value=False), patch.object(portal.shutil, "which", return_value="/usr/bin/docker"):
            plan = portal.preflight(args, mirror)
        self.assertEqual([e for e in plan["errors"] if e != "os"], [])
        self.assertTrue(plan["checks"]["legacy_site"])
        self.assertEqual(plan["checks"]["tls"], "nginx")
        self.assertEqual(plan["checks"]["runtime"], "docker")
        self.assertEqual(plan["checks"]["listeners"], {"80": "nginx", "443": "nginx"})
        self.assertEqual(plan["packages"], [])

    def test_interrupted_replacement_offers_retry(self):
        args = mirror.build_parser().parse_args([
            "--state-dir", str(self.base / "state"), "--service-dir", str(self.base / "service"),
            "--site-root", str(self.base / "new"), "status"])
        with patch.object(nginx, "legacy", return_value=self.original), patch.object(
                mirror, "_service_active", return_value=True), patch.object(
                mirror, "op_check_https", return_value={"https": {}}), patch.object(
                mirror, "load_state", return_value={"origin": "https://8.8.8.8", "enabled": True, "channel": "qa"}):
            status = mirror.op_status(args)
        self.assertFalse(status["configured"])
        self.assertFalse(status["enabled"])
        self.assertTrue(status["legacy_site"])
        self.assertEqual("qa", status["channel"])

    def test_rollback_after_healthy_page_but_bad_manifest(self):
        from unittest.mock import MagicMock
        args = mirror.build_parser().parse_args([
            "--state-dir", str(self.base / "state"), "--service-dir", str(self.base / "service"),
            "--unit-dir", str(self.base / "unit"), "--site-root", str(self.base / "new"),
            "site-mode", "--origin", "https://8.8.8.8", "--mode", "light", "--channel", "qa", "--replace-legacy"])
        plan = {"checks": {"domain": "8.8.8.8", "tls": "nginx"}, "mode": "light", "packages": []}
        sock = MagicMock()
        sock.return_value.wrap_socket.return_value.__enter__.return_value.recv.return_value = b" 200 "
        with patch.object(nginx, "legacy", return_value=self.original), patch.object(portal, "run"), \
                patch.object(Path, "is_socket", return_value=True), patch.object(portal.socket, "create_connection"), \
                patch.object(portal.ssl, "create_default_context", sock), patch.object(mirror, "_service_active", return_value=False), \
                patch.object(mirror, "prepare_site_runtime"), patch.object(mirror, "load_state", return_value={"origin": args.origin}), \
                patch.object(mirror, "sync_locked", return_value={"release": "1.4.2"}) as sync, \
                patch.object(mirror, "op_check_https", return_value={"https": {"state": "mismatch"}}):
            with self.assertRaisesRegex(portal.PortalError, "site_probe_failed"):
                portal.apply(args, mirror, plan, None)
            sync.assert_called_once()
            self.assertEqual(self.original, nginx.CONFIG.read_text())
            self.assertTrue(self.index.exists())
            self.assertFalse((args.service_dir / "nginx-managed").exists())
