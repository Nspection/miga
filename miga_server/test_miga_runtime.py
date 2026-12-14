"""Offline runtime tests and opt-in Docker integration with disposable volumes."""
import base64
import io
import json
import os
from pathlib import Path
import secrets
import subprocess
import tarfile
import tempfile
import time
import unittest
from unittest import mock

import miga_acme as acme
import miga_fastcgi as cgi
import miga_portal as portal
import miga_runtime as runtime


class RuntimeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.run = mock.Mock(return_value=None)
        self.rt = runtime.Runtime(Path(tmp.name), self.run, portal.PortalError)

    def test_preflight_does_not_install_or_pull(self):
        checks, errors, packages = {}, [], []
        with mock.patch.object(runtime.shutil, "which", return_value=None):
            self.rt.preflight(checks, errors, packages, lambda _: (20, 10))
            self.assertEqual(packages, ["docker.io"])
            self.rt.preflight(checks, errors, packages, lambda _: (20, 10))
            self.assertEqual(packages, ["docker.io"])
            self.rt.preflight(checks, errors, [], lambda _: ())
        self.assertEqual(errors, ["docker_unavailable"])
        self.assertEqual(checks["runtime"], "docker")
        self.run.assert_not_called()
        self.assertFalse(self.rt.selected())

    def test_refuse_foreign_container(self):
        self.rt.root.mkdir()
        self.rt.password.write_bytes(b"1"*64)
        self.run.return_value = "foreign true " + "3"*64
        with self.assertRaisesRegex(portal.PortalError, "docker_runtime_invalid"):
            self.rt.stop()
        self.run.assert_called_once()

    def test_owner_secrets_and_unit(self):
        with mock.patch.object(runtime, "account", return_value=("991", "992")):
            self.rt.php("owner", "private")
            self.assertIn("991:992", self.run.call_args.args)
            self.assertNotIn("private", self.run.call_args.args)
            self.assertEqual(self.run.call_args.kwargs["data"], "private")
            self.assertIn("listen.owner = 991", self.rt.fpm_conf(portal.FPM))
        unit = self.rt.unit()
        self.assertIn("After=docker.service", unit)
        self.assertIn("--read-only", unit)
        self.assertNotIn("password", unit)
        self.assertNotIn("--publish", unit)
        for image in (runtime.DB, runtime.PHP):
            self.assertRegex(image, "@sha256:[a-f0-9]{64}$")

    def test_missing_password_keeps_existing_data(self):
        data = self.rt.root / "data"
        data.mkdir(parents=True)
        (data / "mysql").mkdir()
        with self.assertRaisesRegex(portal.PortalError, "docker_runtime_invalid"):
            self.rt.prepare()
        self.assertFalse(self.rt.password.exists())

    def test_failed_archive_stops_temporary_database(self):
        with mock.patch.object(self.rt, "_state", return_value=(None, False)), \
                mock.patch.object(self.rt, "start", side_effect=portal.PortalError("failure")), \
                mock.patch.object(self.rt, "stop") as stop:
            with self.assertRaisesRegex(portal.PortalError, "failure"):
                self.rt.dump("miga", io.BytesIO())
            stop.assert_called_once()


@unittest.skipUnless(os.getenv("MIGA_TEST_DOCKER") == "1", "requires local Linux Docker engine")
class DockerIntegration(unittest.TestCase):
    def test_install_fpm_owner_restart_archive(self):
        # Desktop bind mounts cannot carry Linux sockets. Substitute unique Linux
        # volumes for paths, keeping production OCI commands and PHP entrypoints.
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        base = Path(tmp.name)
        rt = runtime.Runtime(base, portal.run, portal.PortalError)
        prefix = "miga-test-" + secrets.token_hex(8)
        volumes = {}
        build = None

        def mount(source, target, writable=False):
            nonlocal build
            if target == "/output" and source:
                build = Path(source)
            key = "site" if target == runtime.CURRENT else target
            if key not in volumes:
                volume = prefix + "-" + str(len(volumes))
                subprocess.run(["docker", "volume", "create", volume], check=True, stdout=subprocess.DEVNULL)
                self.addCleanup(subprocess.run, ["docker", "volume", "rm", volume], check=True, stdout=subprocess.DEVNULL)
                volumes[key] = volume
            if target in ("/run/miga-password", "/opt/pdo_mysql.so"):
                if target == "/run/miga-password":
                    subprocess.run(["docker", "run", "--rm", "-i", "--network=none", "-v", volumes[key]+":/output",
                                    runtime.PHP, "sh", "-c", "cat >/output/password"], input=rt.password.read_bytes(), check=True)
                return "-v", volumes[key] + ":/secret:ro" if target == "/run/miga-password" else volumes["/output"] + ":/modules:ro"
            return "-v", volumes[key] + ":" + target + ("" if writable else ":ro")

        def run(*args, **kwargs):
            argv = [arg.replace("/run/miga-password", "/secret/password").replace("/opt/pdo_mysql.so", "/modules/module.so") for arg in args]
            result = portal.run(*argv, **kwargs)
            if "docker-php-ext-install" in argv[-1]:
                # Simulate the host-visible copy while the real module stays in the volume.
                (build / "module.so").touch()
            return result

        rt.run = run
        with mock.patch.object(runtime, "DOCKER", ("docker",)), mock.patch.object(runtime, "mount", mount), \
                mock.patch.object(runtime, "account", return_value=("991", "992")):
            mount(None, runtime.CURRENT)
            mount(None, runtime.FPM)
            mount(None, "/output")
            mount(None, runtime.SOCKET)
            mount(None, "/var/lib/mysql")
            mount(None, "/opt/pdo_mysql.so")
            try:
                rt.prepare()
                archive = io.BytesIO()
                source = Path(__file__).resolve().parents[1] / "miga_rules"
                with tarfile.open(fileobj=archive, mode="w") as bundle:
                    for folder in ("src", "public"):
                        bundle.add(source / folder, arcname=folder)
                    conf = rt.fpm_conf(portal.FPM).encode()
                    entry = tarfile.TarInfo("php-fpm.conf")
                    entry.size = len(conf)
                    bundle.addfile(entry, io.BytesIO(conf))
                subprocess.run(["docker", "run", "--rm", "-i", "--network=none", *mount(None, runtime.CURRENT, True),
                                runtime.PHP, "tar", "-xf", "-", "-C", runtime.CURRENT], input=archive.getvalue(), check=True)
                db = "miga" + secrets.token_hex(8)
                password = secrets.token_hex(24)
                rt.sql("CREATE DATABASE " + db + " CHARACTER SET utf8mb4")
                rt.sql("CREATE USER '" + db + "'@'localhost' IDENTIFIED BY '" + password + "'")
                rt.sql("GRANT SELECT,INSERT,UPDATE,DELETE,CREATE,REFERENCES ON " + db + ".* TO '" + db + "'@'localhost'")
                payload = dict(login="alice", password=secrets.token_hex(16), url="https://example.org/miga/",
                               config=dict(database=db, user=db, password=password, host="localhost", port=3306))
                rt.php(portal.INSTALL, json.dumps(payload), base)
                rt.sql("REVOKE CREATE,REFERENCES ON " + db + ".* FROM '" + db + "'@'localhost'")
                run("docker", "run", "--rm", "--network=none", *mount(None, runtime.CURRENT, True),
                    runtime.PHP, "sh", "-ec", "cd " + runtime.CURRENT + "; chgrp -R 992 .; chmod -R g+rX .")
                self.assertEqual(rt.php(portal.OWNER_ACCESS, "null"), "alice")
                self.assertEqual(rt.php(portal.OWNER_ACCESS, json.dumps(dict(login="alice", password=secrets.token_hex(16)))), "alice")
                rt.stop()
                with tempfile.TemporaryFile() as dump:
                    rt.dump(db, dump)
                    dump.seek(0)
                    self.assertIn(b"miga_users", dump.read())
                self.assertEqual(rt._state(), (None, False))
                rt.start()
                self.assertEqual(rt.php(portal.OWNER_ACCESS, "null"), "alice")
                command = rt.unit().split("ExecStart=")[1].splitlines()[0].split()
                cid = run("docker", "run", "-d", "--network=none", *command[2:])
                try:
                    for _ in range(10):
                        status = run("docker", "exec", "--user", "991:992", cid, "php", "-r",
                                     'echo (int)(bool)@stream_socket_client("unix:///run/miga-rules/php.sock");', optional=True)
                        if status == "1":
                            break
                        time.sleep(1)
                    self.assertEqual(status, "1")
                    params = {"SCRIPT_FILENAME": cgi.ROOT + "/api.php", "SCRIPT_NAME": "/api.php",
                              "REQUEST_METHOD": "GET", "QUERY_STRING": "platform=windows",
                              "HTTPS": "on", "SERVER_PROTOCOL": "HTTP/1.1", "REMOTE_ADDR": "127.0.0.1"}
                    fields = b"".join(cgi.length(len(k)) + cgi.length(len(v)) + k.encode() + v.encode()
                                      for k, v in params.items())
                    request = cgi.record(1, b"\0\1" + bytes(6)) + cgi.record(4, fields) + cgi.record(4) + cgi.record(5)
                    response = run("docker", "exec", "-i", "--user", "991:992", cid, "php", "-r",
                                   '$s=stream_socket_client("unix:///run/miga-rules/php.sock");'
                                   'fwrite($s,base64_decode(stream_get_contents(STDIN)));'
                                   'echo base64_encode(stream_get_contents($s));',
                                   data=base64.b64encode(request).decode())
                    self.assertIn(b'"lists":', base64.b64decode(response))
                finally:
                    run("docker", "stop", cid, optional=True)
            finally:
                rt.stop()



class AcmeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name)
        patch = mock.patch.object(acme, "LE", self.base / "acme")
        patch.start()
        self.addCleanup(patch.stop)
        self.args = mock.Mock(tls_dir=self.base / "tls", unit_dir=self.base / "units")
        self.name = "miga-downloads-" + "1"*32
        self.ip = "192.0.2.1"
        self.run = mock.Mock()
        self.client = acme.Acme(self.args, self.run, portal.PortalError)

        def write(path, data, mode=0o600):
            path.parent.mkdir(exist_ok=True, parents=True)
            path.write_bytes(data)

        self.mirror = mock.Mock()
        self.mirror.write_atomic.side_effect = write

    def setup_renewal(self):
        self.client.reserve(self.mirror)
        self.hook = acme.LE / "renewal-hooks/deploy/miga-downloads"
        self.source = acme.LE / "live" / self.name
        self.mirror.write_atomic(self.args.tls_dir / ".miga-certbot", (self.ip + "\n" + self.name).encode())
        state, (source, hook, script) = portal.tls_plan(self.args.tls_dir, self.ip)
        self.assertEqual((state, source, hook), ("certbot", self.source, self.hook))
        self.mirror.write_atomic(hook, script)
        self.run.side_effect = ["", "", "enabled", "active"]
        self.client.enable(self.mirror, self.ip, self.name)

    def test_private_lineage(self):
        self.assertEqual(acme.root(self.args.tls_dir, portal.LE), portal.LE)
        self.client.reserve(self.mirror)
        self.assertEqual(acme.root(self.args.tls_dir, portal.LE), acme.LE)
        self.client.issue(self.ip, self.name)
        command = self.run.call_args.args
        self.assertIn("--no-directory-hooks", command)
        self.assertIn("--network=host", command)
        self.assertIn(acme.IMAGE, command)
        self.assertEqual(command[-4:], ("--ip-address", self.ip, "--preferred-profile", "shortlived"))

    def test_foreign_timer(self):
        self.mirror.write_atomic(self.args.unit_dir / acme.TIMER, b"foreign")
        with self.assertRaisesRegex(portal.PortalError, "foreign_service"):
            self.client.reserve(self.mirror)
        self.assertFalse(acme.LE.exists())

    def test_scoped_renewal(self):
        self.setup_renewal()
        unit = (self.args.unit_dir / acme.SERVICE).read_text()
        self.assertIn("renew --cert-name " + self.name, unit)
        self.assertIn("ExecStartPost=" + str(acme.LE / "deploy"), unit)
        self.assertIn("OnUnitActiveSec=6h", (self.args.unit_dir / acme.TIMER).read_text())
        self.run.assert_any_call("systemctl", "enable", "--now", acme.TIMER)

    @unittest.skipUnless(os.getenv("MIGA_TEST_DOCKER") == "1", "requires local Linux Docker engine")
    def test_isolated_deploy(self):
        self.setup_renewal()
        def linux(path):
            return (path.read_text().replace(str(acme.LE), "/var/lib/miga-acme")
                    .replace(str(self.args.tls_dir), "/etc/miga-site/tls").replace("\\", "/"))

        body = r"""set -eu
groupadd miga-site
mkdir -p /etc/miga-site/tls /var/lib/miga-acme/renewal-hooks/deploy
cd /etc/miga-site/tls
echo old >key.pem
echo old >cert.pem
cat >/usr/local/bin/systemctl <<'EOF'
#!/bin/sh
echo "$@" >>/tmp/restarts
[ "$1" != try-restart ] || [ ! -e /tmp/fail ]
EOF
chmod +x /usr/local/bin/systemctl
cat >/var/lib/miga-acme/renewal-hooks/deploy/miga-downloads <<'EOF'
""" + linux(self.hook) + """EOF
chmod +x /var/lib/miga-acme/renewal-hooks/deploy/miga-downloads
cat >/tmp/deploy <<'EOF'
""" + linux(acme.LE / "deploy") + """EOF
src=/var/lib/miga-acme/live/""" + self.name + r"""
mkdir -p "$src"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=test -addext subjectAltName=IP:192.0.2.1 \
    -keyout "$src/privkey.pem" -out "$src/fullchain.pem" 2>/dev/null
export SSL_CERT_FILE="$src/fullchain.pem"
touch /tmp/fail
if sh /tmp/deploy; then exit 1; fi
grep -qx old key.pem
grep -qx old cert.pem
rm /tmp/fail
sh /tmp/deploy
cmp cert.pem "$src/fullchain.pem"
cmp key.pem "$src/privkey.pem"
sh /tmp/deploy
test "$(wc -l </tmp/restarts)" -eq 3
"""
        subprocess.run(["docker", "run", "--rm", "-i", "--network=none", runtime.PHP, "sh"],
                       input=body.encode(), check=True, timeout=60)
