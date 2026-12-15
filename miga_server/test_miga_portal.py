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
        for script in ("index.php", "api.php"):
            code = (self.base / "public" / script).read_text("utf8")
            self.assertIn(".miga-database-backup", code)
            self.assertIn("REQUEST_METHOD", code)
        self.assertTrue((self.base / "src/security.php").is_file())
        self.assertEqual({"api.php", "index.php", "style.css", "favicon.ico"},
                         {p.name for p in (self.base / "public").iterdir()})

    def test_owner_stdin(self):
        owner = {"login": "owner", "password": "0123456789ab"}
        self.assertEqual(owner, portal.credentials(io.StringIO(json.dumps(owner))))
        unicode_owner = {"login": "Владелец-1", "password": "0123456789ab"}
        self.assertEqual(unicode_owner, portal.credentials(io.StringIO(json.dumps(unicode_owner))))
        for invalid in ("", "{}", '{"password":"short","login":"abc"}', '{"password":1,"login":0}',
                        '{"password":"0123456789ab","login":"owner😀"}',
                        '{"password":"0123456789ab","login":"bad login"}',
                        '{"password":"0123456789ab","login":"ab"}'):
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

    def test_public_ip_preflight(self):
        for ip in ("127.0.0.1", "10.0.0.1", "100.64.0.1", "192.0.2.1", "224.0.0.1", "8.08.8.8", "256.0.0.1"):
            self.args.origin = "https://" + ip
            with self.assertRaisesRegex(portal.PortalError, "invalid_site_ipv4"):
                portal.preflight(self.args, mirror, False)
        self.args.origin = "https://8.8.8.8"
        def command(*args, **kwargs):
            return {"ss": "", "ip": "inet 8.8.8.8/32", "openssl": "-verify_ip", "certbot": "certbot 5.2.0"}[args[0]]
        with mock.patch.object(portal.socket, "getaddrinfo", side_effect=AssertionError()), \
                mock.patch.object(portal, "free", return_value=False), \
                mock.patch.object(portal.shutil, "which", return_value="/usr/bin/certbot"), \
                mock.patch.object(portal, "run", side_effect=command) as execute:
            result = portal.preflight(self.args, mirror, False)
            self.assertEqual("8.8.8.8", result["checks"]["domain"])
            self.assertTrue({"port_80_busy", "port_443_busy", "certbot_ip_unsupported"} <= set(result["errors"]))
            execute.side_effect = None
            execute.return_value = ""
            result = portal.preflight(self.args, mirror, False)
            self.assertIn("ipv4_not_local", result["errors"])
            self.assertIn("openssl_verify_ip_unsupported", result["errors"])

    def test_ip_renewal_requires_capabilities_and_active_timer(self):
        with mock.patch.object(portal.shutil, "which", return_value="/snap/bin/certbot"), \
                mock.patch.object(portal, "run") as execute:
            execute.side_effect = ["certbot 5.3.0", "--standalone --ip-address"]
            with self.assertRaisesRegex(portal.PortalError, "certbot_ip_unsupported"):
                portal.enable_ip_renewal()
            info = ["certbot 5.3.0", "--standalone --ip-address --preferred-profile", "loaded"]
            execute.side_effect = info + ["disabled", None, "enabled", "inactive"]
            with self.assertRaisesRegex(portal.PortalError, "certbot_renewal_unavailable"):
                portal.enable_ip_renewal()
            execute.side_effect = info + ["disabled", "", "enabled", "active"]
            portal.enable_ip_renewal()
            execute.assert_any_call("systemctl", "enable", "--now", "snap.certbot.renew.timer", optional=True)

    def test_ip_issuance_and_identity(self):
        host = "8.8.8.8"
        def command(*args, **kwargs):
            if args[0] == "certbot":
                self.assertIn("--standalone", args)
                self.assertNotIn("-d", args)
                self.assertEqual(host, args[args.index("--ip-address") + 1])
                self.assertEqual("shortlived", args[args.index("--preferred-profile") + 1])
                source = portal.LE / "live" / args[args.index("--cert-name") + 1]
                source.mkdir(parents=True)
                (source / "privkey.pem").write_bytes(b"key")
                (source / "fullchain.pem").write_bytes(b"cert")
            else:
                self.assertEqual(("openssl", "verify", "-verify_ip", host), args[:4])
        with mock.patch.object(portal.ssl, "SSLContext"), mock.patch.object(portal, "run") as execute:
            execute.side_effect = portal.PortalError("site_command_failed")
            with self.assertRaisesRegex(portal.PortalError, "certificate_issue_failed"):
                portal.setup_tls(self.args, mirror, host)
            execute.side_effect = command
            _, _, script = portal.setup_tls(self.args, mirror, host)
            self.assertIn(b"systemctl try-restart miga-site.service", script)
            self.assertEqual(3, execute.call_count)

    def test_owner_lookup_and_reset(self):
        marker = self.args.service_dir / "owner-request-id"
        self.args.reset = False
        owner = {"login": "owner", "password": "uniquePassword23", "owner_request_id": "a" * 32}
        with mock.patch.object(mirror, "_is_root", return_value=True), \
                mock.patch.object(mirror, "DEFAULT_SERVICE_DIR", self.args.service_dir), \
                mock.patch.object(portal, "run", return_value="owner") as command, \
                mock.patch.object(portal, "CURRENT") as current:
            with self.assertRaisesRegex(portal.PortalError, "site_not_configured"):
                portal.owner_access(self.args, mirror)
            command.assert_not_called()
            current.is_symlink.return_value = True
            (self.args.service_dir / "portal-host").write_text("test.example")
            self.assertEqual({"ok": True, "login": "owner", "owner_reset": False},
                             portal.owner_access(self.args, mirror))
            self.assertEqual("null", command.call_args.kwargs["data"])
            self.args.reset = True
            with mock.patch.object(portal.sys, "stdin", io.StringIO(json.dumps(
                    dict(owner, owner_request_id="bad")))), \
                    self.assertRaisesRegex(portal.PortalError, "owner_invalid"):
                portal.owner_access(self.args, mirror)
            for invalid in ({"login": "owner", "password": owner["password"]},):
                with mock.patch.object(portal.sys, "stdin", io.StringIO(json.dumps(invalid))), \
                        self.assertRaisesRegex(portal.PortalError, "invalid_owner"):
                    portal.owner_access(self.args, mirror)
            self.assertEqual(1, command.call_count)
            command.return_value = ""
            with mock.patch.object(portal.sys, "stdin", io.StringIO(json.dumps(owner))), \
                    self.assertRaisesRegex(portal.PortalError, "owner_mismatch"):
                portal.owner_access(self.args, mirror)
            self.assertFalse(marker.exists())
            command.return_value = "owner"
            with mock.patch.object(portal.sys, "stdin", io.StringIO(json.dumps(owner))):
                result = portal.owner_access(self.args, mirror)
            self.assertEqual({"ok": True, "login": "owner", "owner_reset": True}, result)
            self.assertEqual(owner["owner_request_id"], marker.read_text())
            self.assertNotIn(owner["password"], str(command.call_args.args))
            self.assertEqual(owner, json.loads(command.call_args.kwargs["data"]))

    def test_owner_creation_once(self):
        owner = {"login": "owner", "password": "uniquePassword23", "owner_request_id": "a" * 32}
        result = {"checks": {"tls": "valid", "domain": "test.example"}, "mode": "light", "packages": []}
        with mock.patch.object(portal, "run"), mock.patch.object(mirror, "_service_active", return_value=False), \
                mock.patch.object(mirror, "prepare_site_runtime"), mock.patch.object(portal, "start_portal", side_effect=[True, False]), \
                mock.patch.object(portal.socket, "create_connection"), mock.patch.object(portal, "CURRENT") as current, \
                mock.patch.object(portal.ssl, "create_default_context") as context:
            context.return_value.wrap_socket.return_value.__enter__.return_value.recv.return_value = b" 200 "
            current.is_symlink.side_effect = [False, True, True, True, True, True]
            self.assertTrue(portal.apply(self.args, mirror, result, owner)["owner_created"])
            self.assertFalse(portal.apply(self.args, mirror, result, None)["owner_created"])
            self.assertEqual(owner["owner_request_id"], (self.args.service_dir / "owner-request-id").read_text())

    def test_configure_without_publish(self):
        self.args.mode, self.args.channel = "light", "qa"
        self.args.no_publish = True
        result = {"checks": {"tls": "valid", "domain": "test.example"}, "mode": "light", "packages": []}
        with mock.patch.object(portal, "run"), mock.patch.object(mirror, "_service_active", return_value=False), \
                mock.patch.object(mirror, "prepare_site_runtime"), mock.patch.object(mirror, "ensure_timer") as timer, \
                mock.patch.object(mirror, "sync_locked") as sync, mock.patch.object(portal.socket, "create_connection"), \
                mock.patch.object(portal.ssl, "create_default_context") as context:
            context.return_value.wrap_socket.return_value.__enter__.return_value.recv.return_value = b" 200 "
            portal.apply(self.args, mirror, result, None)
            timer.assert_called_once()
            sync.assert_not_called()
        state = mirror.load_state(self.args.state_dir)
        self.assertEqual(("github", "qa", fixtures.ORIGIN), (state["source"], state["source_channel"], state["origin"]))
        self.assertNotIn("release", state)

    def test_activate_rollback_and_revision_guard(self):
        old, new, current = self.root / "old", self.root / "new", self.root / "current"
        old.mkdir()
        new.mkdir()
        try:
            current.symlink_to(old, target_is_directory=True)
        except OSError as exc:
            self.skipTest(str(exc))
        (old / "miga-mirror.py").write_text('MODULE_REVISION = "3.4.0"')
        (self.args.service_dir / "site-origin").write_text(fixtures.ORIGIN)
        state = {"schema": 1, "origin": fixtures.ORIGIN, "channel": "qa", "source": "folder",
                 "enabled": True, "release": fixtures.RELEASE}
        mirror.save_state(self.args.state_dir, state)
        self.args.expected_revision = "3.4.0"
        self.args.operation = "site-activate"
        self.args.channel = None
        with mock.patch.object(mirror, "MIRROR_CURRENT", current), mock.patch.object(mirror, "HERE", new), \
                mock.patch.object(portal, "manage", side_effect=portal.PortalError("portal_migration_failed")) as manage:
            with self.assertRaisesRegex(mirror.MirrorError, "portal_migration_failed"):
                mirror.op_site(self.args)
            self.assertEqual(old, current.resolve())
            self.assertEqual(state, mirror.load_state(self.args.state_dir))
            manage.side_effect = None
            for revision in ("3.3.0", "3.6.0"):
                self.args.expected_revision = revision
                if revision == "3.6.0":
                    (old / "miga-mirror.py").write_text('MODULE_REVISION = "3.6.0"')
                with self.assertRaisesRegex(mirror.MirrorError, "site_changed"):
                    mirror.op_site(self.args)
            manage.assert_called_once()
            (old / "miga-mirror.py").write_text('MODULE_REVISION = "3.4.0"')
            self.args.expected_revision = "3.4.0"
            mirror.op_site(self.args)
            self.assertEqual(new, current.resolve())
            self.assertEqual(state, mirror.load_state(self.args.state_dir))

    def test_portal_apply_clears_runtime_error_after_successful_restart(self):
        self.args.mode = "light"
        mirror.save_state(self.args.state_dir, {
            "schema": 1, "origin": fixtures.ORIGIN, "runtime_error": "restart_failed"})
        result = {"checks": {"tls": "valid", "domain": "test.example"}, "mode": "light", "packages": []}
        with mock.patch.object(portal, "run"), mock.patch.object(mirror, "_service_active", return_value=True), \
                mock.patch.object(mirror, "prepare_site_runtime"), \
                mock.patch.object(mirror, "refresh_service_scripts", return_value="current"), \
                mock.patch.object(portal.socket, "create_connection"), \
                mock.patch.object(portal, "CURRENT") as current, \
                mock.patch.object(portal.ssl, "create_default_context") as context:
            context.return_value.wrap_socket.return_value.__enter__.return_value.recv.return_value = b" 200 "
            current.is_symlink.return_value = True
            portal.apply(self.args, mirror, result, None)
        self.assertNotIn("runtime_error", mirror.load_state(self.args.state_dir))

    def prepare_removal(self):
        for key in ("service_dir", "unit_dir", "site_root", "state_dir", "tls_dir"):
            patcher = mock.patch.object(mirror, "DEFAULT_" + key.upper(), getattr(self.args, key))
            patcher.start()
            self.addCleanup(patcher.stop)
        patcher = mock.patch.object(mirror, "_is_root", return_value=True)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.args.unit_dir.mkdir()
        self.args.site_root.mkdir()
        (self.args.site_root / "page").write_text("published")
        (self.args.service_dir / "site-origin").write_text(self.args.origin)
        mirror.save_state(self.args.state_dir, {"schema": 1, "origin": self.args.origin})
        script = self.args.service_dir / "miga-site.py"
        script.write_text("site")
        (self.args.unit_dir / mirror.SERVICE_NAME).write_text(
            f"User=miga-site\nExecStart=/usr/bin/python3 {script} --root {self.args.site_root} "
            f"--certificate {self.args.tls_dir}/cert.pem --private-key {self.args.tls_dir}/key.pem --port 443\n")
        for suffix in ("timer", "service"):
            (self.args.unit_dir / ("miga-github." + suffix)).write_text("# Managed by MIGA GitHub mirror\n")
        def command(*args, **kwargs):
            if args[1] == "show":
                return str(self.args.unit_dir / args[2]) if args[4] == "FragmentPath" else ""
            return {"is-enabled": "enabled", "is-active": "active"}.get(args[1], "")
        return command

    def test_remove_owns_origin_and_units(self):
        with mock.patch.object(portal, "run", side_effect=self.prepare_removal()) as execute:
            origin = self.args.origin
            self.args.origin = "https://other.example"
            with self.assertRaisesRegex(portal.PortalError, "site_origin_mismatch"):
                portal.remove_site(self.args, mirror)
            execute.assert_not_called()
            self.args.origin = origin
            timer = self.args.unit_dir / "miga-github.timer"
            timer.write_text("foreign")
            with self.assertRaisesRegex(portal.PortalError, "foreign_service"):
                portal.remove_site(self.args, mirror)
            execute.assert_not_called()
            timer.write_text("# Managed by MIGA GitHub mirror\n")
            archive = Path(portal.remove_site(self.args, mirror)["archive"])
            self.assertEqual("published", (archive / "www/page").read_text())
            self.assertEqual(origin, json.loads((archive / "state.json").read_text())["origin"])
            self.assertFalse(self.args.site_root.exists())
            self.assertFalse((self.args.service_dir / "site-origin").exists())
            self.assertFalse(mirror.load_state(self.args.state_dir)["enabled"])
            execute.assert_any_call("systemctl", "disable", "--now", "miga-github.timer")
            self.assertNotIn("miga_server.service", str(execute.call_args_list))

    def test_remove_restores_on_interruption(self):
        move = portal.shutil.move
        def fail(source, target):
            if source == str(mirror.state_path(self.args.state_dir)):
                raise OSError("full")
            return move(source, target)
        with mock.patch.object(portal, "run", side_effect=self.prepare_removal()) as execute, \
                mock.patch.object(portal.shutil, "move", side_effect=fail):
            with self.assertRaisesRegex(portal.PortalError, "site_remove_failed"):
                portal.remove_site(self.args, mirror)
            self.assertEqual("published", (self.args.site_root / "page").read_text())
            execute.assert_any_call("systemctl", "start", mirror.SERVICE_NAME, optional=True)

    def test_remove_private_database_backup(self):
        command = self.prepare_removal()
        self.base.mkdir()
        (self.base / "config.php").write_text("private")
        database = "miga" + "a" * 16
        def dump(*args, **kwargs):
            if args[0] == "mysqldump":
                self.assertEqual(database, args[-1])
                kwargs["output"].write(b"database backup")
            else:
                return command(*args, **kwargs)
        def create_link(path, target, **kwargs):
            path.write_text(str(target))
        with mock.patch.object(portal, "removal_plan", return_value=([mirror.SERVICE_NAME], database)), \
                mock.patch.object(Path, "symlink_to", create_link), \
                mock.patch.object(portal, "run", side_effect=dump):
            archive = Path(portal.remove_site(self.args, mirror)["archive"])
            self.assertEqual("private", (archive / "rules/config.php").read_text())
            self.assertEqual(b"database backup", (archive / "database.sql").read_bytes())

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

    def test_old_workers_stopped_before_snapshot(self):
        self.base.mkdir()
        previous = self.base / "old"
        previous.mkdir()
        (previous / "db-name").write_text("miga" + "a" * 16)
        portal.CURRENT.symlink_to(previous, target_is_directory=True)
        (self.args.service_dir / "portal-host").write_text("test.example")
        events = []
        def snapshot(*args):
            events.append("snapshot")
            raise portal.PortalError("database_backup_failed")
        with mock.patch.object(portal, "run", side_effect=lambda *args: events.append(args)), \
                mock.patch.object(portal, "stage_files"), \
                mock.patch.object(portal, "backup_portal_database", side_effect=snapshot):
            with self.assertRaisesRegex(portal.PortalError, "database_backup_failed"):
                portal.provision(self.args, mirror, None, self.base, [])
        self.assertEqual([("systemctl", "stop", portal.UNIT), "snapshot"], events)

    def test_schema_privileges_expire_before_activation(self):
        portal.BUNDLE.write_bytes(builder.portal_bundle())
        self.base.mkdir()
        cleanup = []
        with mock.patch.object(portal, "run") as run, mock.patch.object(mirror, "_ensure_mode"):
            created = portal.provision(self.args, mirror, {"login": "owner", "password": "0123456789ab"}, self.base, cleanup)
            self.assertTrue(created)
        self.assertEqual(["DATABASE", "USER"], [item.split()[1] for item in cleanup])
        self.assertIn("REVOKE CREATE,REFERENCES", run.call_args.kwargs["data"])
        self.assertNotIn("0123456789ab", str([c.args for c in run.call_args_list]))

    def test_update_download_links_rows_only_from_installers(self):
        (self.args.service_dir / "portal-host").write_text("test.example")
        mirror.save_state(self.args.state_dir, {
            "schema": 1, "origin": fixtures.ORIGIN, "channel": "qa", "release": "1.4.4",
            "installers": [
                {"platform": "windows", "name": "MIGA.msi", "release": "1.4.4",
                 "url": fixtures.ORIGIN + "/update/releases/1.4.4/site/MIGA.msi"},
                {"platform": "android", "name": "MIGA.apk", "release": "1.4.4",
                 "path": "/update/releases/1.4.4/site/MIGA.apk"},
            ]})
        captured = {}
        def php(directory, code, data="null"):
            self.assertEqual(code, portal.PORTAL_LINKS)
            captured.update(json.loads(data))
            return "updated"
        with mock.patch.object(portal, "CURRENT") as current, \
                mock.patch.object(portal, "portal_php", side_effect=php):
            current.is_symlink.return_value = True
            self.assertEqual("ok", portal.update_download_links(self.args, mirror))
        self.assertEqual(2, len(captured["rows"]))
        self.assertEqual({"windows", "android"}, {row["platform"] for row in captured["rows"]})
        self.assertTrue(all(row["channel"] == "qa" and row["release"] == "1.4.4"
                            for row in captured["rows"]))
        self.assertTrue(captured["rows"][1]["url"].startswith(fixtures.ORIGIN))
        with mock.patch.object(portal, "CURRENT") as current, \
                mock.patch.object(portal, "portal_php", return_value="portal_schema_incomplete"):
            current.is_symlink.return_value = True
            self.assertEqual("portal_schema_incomplete", portal.update_download_links(self.args, mirror))

    def test_owner_check_read_only_states(self):
        self.assertEqual("invalid", portal.owner_check(
            type("A", (), {"service_dir": self.args.service_dir, "login": "x"})(), mirror)["state"])
        for login in ("owner😀", "bad login", "ab", "a" * 65):
            self.assertEqual("invalid", portal.owner_check(
                type("A", (), {"service_dir": self.args.service_dir, "login": login})(), mirror)["state"])
        self.assertEqual("available", portal.owner_check(
            type("A", (), {"service_dir": self.args.service_dir, "login": "Владелец-1"})(), mirror)["state"])
        result = portal.owner_check(
            type("A", (), {"service_dir": self.args.service_dir, "login": "owner_1"})(), mirror)
        self.assertEqual("available", result["state"])
        (self.args.service_dir / "portal-host").write_text("test.example")
        with mock.patch.object(portal, "CURRENT") as current, \
                mock.patch.object(portal, "portal_php", return_value="taken") as php:
            current.is_symlink.return_value = True
            result = portal.owner_check(
                type("A", (), {"service_dir": self.args.service_dir, "login": "owner_1"})(), mirror)
        self.assertEqual("taken", result["state"])
        self.assertNotIn("password", php.call_args.args[2])
        with mock.patch.object(portal, "CURRENT") as current, \
                mock.patch.object(portal, "portal_php", return_value="unavailable"):
            current.is_symlink.return_value = True
            with self.assertRaisesRegex(portal.PortalError, "owner_check_failed"):
                portal.owner_check(
                    type("A", (), {"service_dir": self.args.service_dir, "login": "owner_1"})(), mirror)

    def test_unwritable_rollback_marker_prevents_migration(self):
        self.base.mkdir()
        backup = self.root / "database.sql"
        backup.write_text("-- dump")
        info = json.dumps({"schema": 6, "target": 7, "database": "miga" + "a" * 16,
                           "user": "miga" + "a" * 16})
        with mock.patch.object(portal, "portal_php", return_value=info) as php, \
                mock.patch.object(portal, "sql") as database, \
                mock.patch.object(mirror, "write_atomic", side_effect=OSError("disk full")):
            with self.assertRaises(OSError):
                portal.migrate_existing_portal(self.args, mirror, self.base, backup)
        database.assert_not_called()
        php.assert_called_once_with(self.base, portal.PORTAL_INSPECT)

    def test_backup_uses_hex_for_binary_columns_and_restore_preserves_crlf(self):
        name = "miga" + "a" * 16
        path = self.root / "database.sql"
        dump = b"INSERT INTO t VALUES(0xff00, 'a\r\nb');\n"
        def run(*args, **kwargs):
            if "output" in kwargs:
                self.assertIn("--hex-blob", args)
                kwargs["output"].write(dump)
            else:
                self.assertEqual(dump, kwargs["data"].encode("utf8"))
        with mock.patch.object(portal, "run", side_effect=run):
            portal.backup_portal_database(self.args, mirror, name, path)
            portal.restore_database(name, path)
        rt = portal.runtime()
        with mock.patch.object(rt, "run", side_effect=run), mock.patch.object(rt, "start"), \
                mock.patch.object(rt, "_name", return_value="db"), \
                mock.patch.object(rt, "_state", return_value=("id", True)):
            rt.dump(name, io.BytesIO())

    def test_migrate_existing_portal_grants_then_revokes(self):
        self.base.mkdir()
        backup = self.root / "database.sql"
        backup.write_text("-- dump")
        inspect = [json.dumps({"schema": 6, "target": 7, "database": "miga" + "a" * 16,
                               "user": "miga" + "a" * 16}), json.dumps({
            "schema": 7, "target": 7, "database": "miga" + "a" * 16,
            "user": "miga" + "a" * 16})]
        codes = []
        def php(directory, code, data="null"):
            codes.append(code)
            if code is portal.PORTAL_INSPECT:
                return inspect.pop(0)
            if code is portal.PORTAL_MIGRATE:
                return "MIGA_MIGRATED"
            if code is portal.PORTAL_LEGACY_URLS:
                self.assertEqual(fixtures.ORIGIN + "/miga/", json.loads(data)["legacy"])
                return "MIGA_OK"
            self.fail("unexpected php")
        with mock.patch.object(portal, "portal_php", side_effect=php), \
                mock.patch.object(portal, "sql") as database:
            portal.migrate_existing_portal(self.args, mirror, self.base, backup)
        statements = [call.args[0] for call in database.call_args_list]
        self.assertTrue(statements[0].startswith("GRANT CREATE, ALTER, DROP, INDEX, REFERENCES ON miga"))
        self.assertTrue(statements[1].startswith("REVOKE CREATE, ALTER, DROP, INDEX, REFERENCES ON miga"))
        self.assertTrue((self.base / ".miga-database-backup").is_file())
        self.assertIn(portal.PORTAL_MIGRATE, codes)

    def test_migrate_existing_portal_failure_restores_dump(self):
        self.base.mkdir()
        backup = self.root / "database.sql"
        backup.write_text("-- dump")
        def php(directory, code, data="null"):
            if code is portal.PORTAL_INSPECT:
                return json.dumps({"schema": 6, "target": 7, "database": "miga" + "b" * 16,
                                   "user": "miga" + "b" * 16})
            if code is portal.PORTAL_MIGRATE:
                return "MIGA_MIGRATION_FAILED"
            self.fail("unexpected php")
        with mock.patch.object(portal, "portal_php", side_effect=php), \
                mock.patch.object(portal, "sql") as database, \
                mock.patch.object(portal, "restore_database") as restore:
            with self.assertRaisesRegex(portal.PortalError, "portal_migration_failed"):
                portal.migrate_existing_portal(self.args, mirror, self.base, backup)
        restore.assert_called_once_with("miga" + "b" * 16, backup)
        statements = [call.args[0] for call in database.call_args_list]
        self.assertTrue(statements[0].startswith("GRANT CREATE"))
        self.assertTrue(statements[1].startswith("REVOKE CREATE"))
        self.assertFalse((self.base / ".miga-database-backup").exists())

    def test_migration_failure_journals_restore_failure(self):
        self.base.mkdir()
        backup = self.root / "database.sql"
        backup.write_text("-- dump")
        def php(directory, code, data="null"):
            if code is portal.PORTAL_INSPECT:
                return json.dumps({"schema": 6, "target": 7, "database": "miga" + "c" * 16,
                                   "user": "miga" + "c" * 16})
            if code is portal.PORTAL_MIGRATE:
                return "MIGA_MIGRATION_FAILED"
            self.fail("unexpected php")
        with mock.patch.object(portal, "portal_php", side_effect=php), \
                mock.patch.object(portal, "sql"), \
                mock.patch.object(portal, "restore_database",
                                  side_effect=portal.PortalError("restore_failed")):
            with self.assertRaisesRegex(portal.PortalError, "portal_migration_failed"):
                portal.migrate_existing_portal(self.args, mirror, self.base, backup)
        journal = (self.args.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("portal_rollback database_restore_failed", journal)

    def test_revoke_failure_is_journaled_and_restored(self):
        self.base.mkdir()
        backup = self.root / "database.sql"
        backup.write_text("-- dump")
        inspect = [json.dumps({"schema": 6, "target": 7, "database": "miga" + "d" * 16,
                               "user": "miga" + "d" * 16}),
                   json.dumps({"schema": 7, "target": 7, "database": "miga" + "d" * 16,
                               "user": "miga" + "d" * 16})]
        def php(directory, code, data="null"):
            if code is portal.PORTAL_INSPECT:
                return inspect.pop(0)
            if code is portal.PORTAL_MIGRATE:
                return "MIGA_MIGRATED"
            self.fail("unexpected php")
        calls = []
        def sql(statement):
            calls.append(statement)
            if statement.startswith("REVOKE"):
                raise portal.PortalError("sql_failed")
        with mock.patch.object(portal, "portal_php", side_effect=php), \
                mock.patch.object(portal, "sql", side_effect=sql), \
                mock.patch.object(portal, "restore_database") as restore:
            with self.assertRaisesRegex(portal.PortalError, "portal_migration_failed"):
                portal.migrate_existing_portal(self.args, mirror, self.base, backup)
        restore.assert_called_once_with("miga" + "d" * 16, backup)
        journal = (self.args.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("portal_privileges revoke_failed", journal)
        self.assertTrue(any(item.startswith("GRANT CREATE") for item in calls))
        self.assertTrue(any(item.startswith("REVOKE CREATE") for item in calls))

    def test_download_rows_dedupes_platforms_preferring_msi(self):
        state = {
            "origin": fixtures.ORIGIN, "channel": "qa", "release": "1.4.4",
            "installers": [
                {"platform": "windows", "name": "MIGA-1.4.4.msp", "release": "1.4.4",
                 "url": fixtures.ORIGIN + "/update/releases/1.4.4/MIGA-1.4.4.msp"},
                {"platform": "windows", "name": "MIGA-1.4.4.msi", "release": "1.4.4",
                 "url": fixtures.ORIGIN + "/update/releases/1.4.4/MIGA-1.4.4.msi"},
                {"platform": "android", "name": "MIGA-1.4.4.apk", "release": "1.4.4",
                 "url": fixtures.ORIGIN + "/update/releases/1.4.4/MIGA-1.4.4.apk"},
            ]}
        rows = portal.download_rows(state)
        self.assertEqual(["windows", "android"], [row["platform"] for row in rows])
        self.assertTrue(rows[0]["url"].endswith(".msi"))
        only_msp = {"origin": fixtures.ORIGIN, "channel": "qa", "release": "1.4.4",
                    "installers": [state["installers"][0]]}
        self.assertEqual("windows", portal.download_rows(only_msp)[0]["platform"])
        self.assertTrue(portal.download_rows(only_msp)[0]["url"].endswith(".msp"))

    def test_backfill_portal_state_updates_old_push_state_and_page(self):
        mirror.save_state(self.args.state_dir, {
            "schema": 1, "origin": fixtures.ORIGIN, "channel": "qa", "release": "1.4.4",
            "enabled": True, "installers": [
                {"platform": "windows", "name": "MIGA-1.4.4.msi", "release": "1.4.4",
                 "size": 100, "sha256": "a" * 64,
                 "path": "/update/releases/1.4.4/MIGA-1.4.4.msi",
                 "url": fixtures.ORIGIN + "/update/releases/1.4.4/MIGA-1.4.4.msi"},
                {"platform": "android", "name": "MIGA-1.4.4.apk", "release": "1.4.4",
                 "size": 100, "sha256": "b" * 64,
                 "path": "/update/releases/1.4.4/MIGA-1.4.4.apk",
                 "url": fixtures.ORIGIN + "/update/releases/1.4.4/MIGA-1.4.4.apk"}]})
        page_path = self.args.site_root / "miga" / "index.html"
        page_path.parent.mkdir(parents=True)
        page_path.write_text("old page without cards", encoding="utf-8")
        self.assertEqual("updated", portal.backfill_portal_state(self.args, mirror, True))
        state = mirror.load_state(self.args.state_dir)
        self.assertTrue(state["full_portal"])
        html = page_path.read_text(encoding="utf-8")
        self.assertIn(f'aria-label="Адрес каталога правил" value="{fixtures.ORIGIN}"', html)
        self.assertNotIn("Официальный каталог правил", html)
        self.assertEqual("current", portal.backfill_portal_state(self.args, mirror, True))
        self.assertEqual("updated", portal.backfill_portal_state(self.args, mirror, False))
        html = page_path.read_text(encoding="utf-8")
        self.assertIn("Официальный каталог правил", html)
        self.assertFalse(mirror.load_state(self.args.state_dir)["full_portal"])

    def test_backup_portal_database_failure_is_journaled(self):
        with mock.patch.object(portal, "run", side_effect=portal.PortalError("site_command_failed")) as run:
            with self.assertRaisesRegex(portal.PortalError, "database_backup_failed"):
                portal.backup_portal_database(
                    self.args, mirror, "miga" + "e" * 16, self.root / "dump.sql")
        run.assert_called_once()
        journal = (self.args.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("portal_backup dump_failed", journal)

    def test_backfill_save_failure_is_journaled(self):
        mirror.save_state(self.args.state_dir, {
            "schema": 1, "origin": fixtures.ORIGIN, "channel": "qa", "release": "1.4.4",
            "enabled": True, "installers": []})
        page_path = self.args.site_root / "miga" / "index.html"
        page_path.parent.mkdir(parents=True)
        page_path.write_text("old page without cards", encoding="utf-8")
        before = mirror.load_state(self.args.state_dir)
        with mock.patch.object(mirror, "save_state", side_effect=OSError("disk full")):
            self.assertEqual("save_failed", portal.backfill_portal_state(self.args, mirror, True))
        self.assertEqual("old page without cards", page_path.read_text(encoding="utf-8"))
        self.assertEqual(before, mirror.load_state(self.args.state_dir))
        journal = (self.args.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("portal_state save_failed", journal)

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
