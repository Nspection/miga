"""Offline checks for SSH site management, staging, CGI and rollback."""
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock

import miga_portal as portal
import miga_fastcgi as cgi
import test_miga_mirror as fixtures

builder = fixtures.load_module("bundle", "build-vpn-install-bundle.py")
mirror = fixtures.mirror


class PortalTests(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.root = Path(root.name)
        self.args = mirror.build_parser().parse_args([
            "--state-dir", str(self.root / "state"), "--service-dir", str(self.root / "service"),
            "--unit-dir", str(self.root / "unit"), "--site-root", str(self.root / "www"),
            "--tls-dir", str(self.root / "tls"), "--lock", str(self.root / "lock"),
            "site-mode", "--origin", fixtures.ORIGIN, "--mode", "full", "--json"])
        self.args.service_dir.mkdir()
        self.base = self.root / "rules"
        for name, value in (("BASE", self.base), ("CURRENT", self.base / "current"),
                            ("LE", self.root / "le"), ("BUNDLE", self.root / "rules.zip")):
            patcher = mock.patch.object(portal, name, value)
            patcher.start()
            self.addCleanup(patcher.stop)

    def test_package_private_files_and_no_public_setup(self):
        portal.BUNDLE.write_bytes(builder.portal_bundle())
        self.assertEqual(builder.portal_bundle(), portal.BUNDLE.read_bytes())
        portal.stage_files(self.base)
        self.assertIn("http_response_code(503); exit;", (self.base / "public/index.php").read_text("utf8"))
        self.assertTrue((self.base / "src/security.php").is_file())
        self.assertEqual({"api.php", "index.php", "style.css", "favicon.ico"},
                         {p.name for p in (self.base / "public").iterdir()})

    def test_owner_stdin(self):
        owner = {"login": "owner", "password": "0123456789ab"}
        self.assertEqual(owner, portal.credentials(io.StringIO(json.dumps(owner))))
        for invalid in ("", "{}", '{"password":"short","login":"abc"}', '{"password":1,"login":0}'):
            with self.assertRaises(portal.PortalError):
                portal.credentials(io.StringIO(invalid))

    def test_no_existing_database_replacement(self):
        with mock.patch.object(portal, "run", return_value="10.11.14-MariaDB"), \
                mock.patch.object(portal, "candidate", return_value=(8, 2)):
            checks, errors, packages = {}, [], []
            portal.dependencies(checks, errors, packages)
            self.assertIn("database", errors)
            self.assertFalse(any(pkg.endswith("-server") for pkg in packages))
        self.assertTrue(portal.database_supported("11.8.1-MariaDB"))
        self.assertTrue(portal.database_supported("8.0.26"))
        self.assertFalse(portal.database_supported("5.7.2"))

    def test_light_preflight_does_not_require_php_or_db(self):
        self.args.operation = "site-preflight"
        self.args.mode = "light"
        with mock.patch.object(portal.socket, "getaddrinfo", return_value=[]), \
                mock.patch.object(portal, "free", return_value=True), \
                mock.patch.object(portal, "run", return_value=""), \
                mock.patch.object(portal, "dependencies", side_effect=AssertionError()):
            result = portal.manage(self.args, mirror)
        self.assertFalse(result["ready"])
        self.assertIn("domain", result["errors"])

    def test_tls_retry(self):
        host = "test.example"
        directory = self.args.tls_dir
        hook = portal.LE / "renewal-hooks/deploy/miga-downloads"
        issued = []
        def command(*args, **kwargs):
            if args[0] == "certbot":
                source = portal.LE / "live" / args[args.index("--cert-name") + 1]
                source.mkdir(parents=True)
                issued.append(source)
                (source / "privkey.pem").write_bytes(b"key")
                (source / "fullchain.pem").write_bytes(b"cert")
                raise OSError("interrupted")
        result = {"checks": {"tls": "certbot", "domain": host}, "mode": "light", "packages": []}
        self.args.mode = "light"
        with mock.patch.object(portal, "run", side_effect=command), \
                mock.patch.object(mirror, "_service_active", return_value=False), \
                mock.patch.object(mirror, "prepare_site_runtime") as prepare, \
                mock.patch.object(portal.socket, "create_connection"), \
                mock.patch.object(portal.ssl, "create_default_context") as context, \
                mock.patch.object(portal.ssl, "SSLContext"):
            context.return_value.wrap_socket.return_value.__enter__.return_value.recv.return_value = b" 200 "
            with self.assertRaisesRegex(OSError, "interrupted"):
                portal.apply(self.args, mirror, result, None)
            result["checks"]["tls"] = portal.tls_plan(directory, host)[0]
            self.assertEqual("resume", result["checks"]["tls"])
            with self.assertRaises(portal.PortalError):
                portal.tls_plan(directory, "other.example")
            write = mirror.write_atomic
            def fail(path, *args):
                if path == directory / "cert.pem" or path == hook:
                    raise OSError("write failed")
                write(path, *args)
            with mock.patch.object(mirror, "write_atomic", side_effect=fail):
                with self.assertRaisesRegex(OSError, "write failed"):
                    portal.apply(self.args, mirror, result, None)
            key = directory / "key.pem"
            self.assertEqual(b"key", key.read_bytes())
            key.write_bytes(b"foreign")
            with self.assertRaises(portal.PortalError):
                portal.apply(self.args, mirror, result, None)
            self.assertEqual(b"foreign", key.read_bytes())
            key.write_bytes(b"key")
            prepare.side_effect = OSError("runtime")
            with self.assertRaisesRegex(OSError, "runtime"):
                portal.apply(self.args, mirror, result, None)
            self.assertFalse(hook.exists())
            prepare.side_effect = None
            with mock.patch.object(mirror, "write_atomic", side_effect=fail):
                with self.assertRaisesRegex(OSError, "write failed"):
                    portal.apply(self.args, mirror, result, None)
            self.assertEqual("resume", portal.tls_plan(directory, host)[0])
            portal.apply(self.args, mirror, result, None)
            self.assertEqual(1, len(issued))
            self.assertIn(issued[0].name, hook.read_text())
            self.assertEqual(("valid", None), portal.tls_plan(directory, host))

    def test_interrupted_lineage_waits_for_repair(self):
        host = "test.example"
        directory = self.args.tls_dir
        directory.mkdir()
        pending = directory / ".miga-certbot"
        name = "miga-downloads-" + "a" * 32
        reservation = host + "\n" + name
        pending.write_text(reservation)
        source = portal.LE / "live" / name
        source.mkdir(parents=True)
        key, cert = source / "privkey.pem", source / "fullchain.pem"
        with mock.patch.object(portal, "run") as command:
            for files in ({}, {key: b"key"}, {cert: b"cert"}, {key: b"key", cert: b""}):
                for path, data in files.items():
                    path.write_bytes(data)
                for _ in range(2):
                    with self.assertRaisesRegex(portal.PortalError, "certificate_incomplete"):
                        portal.setup_tls(self.args, mirror, host)
                self.assertEqual(reservation, pending.read_text())
                self.assertEqual([pending], list(directory.iterdir()))
                self.assertEqual(files, {p: p.read_bytes() for p in source.iterdir()})
                for path in files:
                    path.unlink()
            source.rmdir()
            for path in (portal.LE / "archive" / name, portal.LE / "renewal" / (name + ".conf")):
                path.parent.mkdir()
                path.write_bytes(b"existing")
                with self.assertRaisesRegex(portal.PortalError, "certificate_incomplete"):
                    portal.setup_tls(self.args, mirror, host)
                self.assertEqual(b"existing", path.read_bytes())
                path.unlink()
            source.mkdir()
            key.write_bytes(b"key")
            cert.write_bytes(b"cert")
            with mock.patch.object(portal, "tls_check", return_value="valid"):
                portal.setup_tls(self.args, mirror, host)
            command.assert_not_called()
            self.assertEqual(b"key", (directory / "key.pem").read_bytes())
            self.assertEqual(b"cert", (directory / "cert.pem").read_bytes())

    def test_foreign_lineage_or_hook_blocks_issuance(self):
        for path in (portal.LE / "live/miga-downloads", portal.LE / "renewal-hooks/deploy/miga-downloads"):
            path.parent.mkdir(parents=True)
            path.write_bytes(b"foreign")
            with self.assertRaisesRegex(portal.PortalError, "certificate_exists"):
                portal.setup_tls(self.args, mirror, "test.example")
            self.assertEqual(b"foreign", path.read_bytes())
            path.unlink()

    def test_failure_preserves_publication(self):
        page = self.args.site_root / "miga/index.html"
        marker = self.args.service_dir / "portal-host"
        page.parent.mkdir(parents=True)
        page.write_bytes(b"original")
        marker.write_bytes(b"test.example")
        with mock.patch.object(portal, "run"), mock.patch.object(mirror, "_service_active", return_value=True), \
                mock.patch.object(mirror, "prepare_site_runtime"), \
                mock.patch.object(portal, "start_portal", side_effect=portal.PortalError("probe")):
            with self.assertRaises(portal.PortalError):
                portal.apply(self.args, mirror, {"checks": {"tls": "valid", "domain": "test.example"},
                                                 "mode": "full", "packages": []}, None)
        self.assertEqual(b"original", page.read_bytes())
        self.assertEqual(b"test.example", marker.read_bytes())
        self.assertEqual([], list(self.base.iterdir()))

    def test_schema_privileges_expire_before_activation(self):
        portal.BUNDLE.write_bytes(builder.portal_bundle())
        self.base.mkdir()
        cleanup = []
        with mock.patch.object(portal, "run") as run, mock.patch.object(mirror, "_ensure_mode"):
            portal.provision(self.args, mirror, {"login": "owner", "password": "0123456789ab"}, self.base, cleanup)
        self.assertEqual(["DATABASE", "USER"], [item.split()[1] for item in cleanup])
        self.assertIn("REVOKE CREATE,REFERENCES", run.call_args.kwargs["data"])
        self.assertNotIn("0123456789ab", str([c.args for c in run.call_args_list]))

    def test_gateway(self):
        response = b"Status: 302 Found\r\nLocation: /\r\nSet-Cookie: a=b\r\nSet-Cookie: c=d\r\n\r\n"
        status, headers, body = cgi.parse_response(response)
        self.assertEqual(302, status)
        self.assertEqual(3, len(headers))
        self.assertFalse(body)
        for path in ("/config.php", "/security.key", "/src/repository.php", "/../config.php"):
            self.assertFalse(cgi.dispatch(mock.Mock(path=path), None, True))

    def test_signed_downgrade_rejected(self):
        case = fixtures.MirrorTestCase()
        case.setUp()
        self.addCleanup(case.tearDown)
        case.deploy()
        previous = mirror.load_state(case.state_dir)
        args = case.arguments((mirror.op_sync, dict(origin=fixtures.ORIGIN, upstream="https://other.example.org")))
        def download(url, destination, limit):
            payload = dict(case.release["payload"], sequence=fixtures.SEQUENCE - 1)
            destination.write_bytes(fixtures.envelope(payload, fixtures.KEY_ID, case.release["private"]))
        with mock.patch.object(mirror, "_download", download), self.assertRaises(mirror.MirrorError) as error:
            mirror.op_sync(args)
        self.assertEqual("published_manifest_mismatch", error.exception.code)
        self.assertEqual(previous, mirror.load_state(case.state_dir))


if __name__ == "__main__":
    unittest.main()
