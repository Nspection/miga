import hashlib
import importlib.util
import io
import json
from pathlib import Path
import socket
import ssl
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("transfer", Path(__file__).resolve().parents[1] / "site-transfer.py")
transfer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(transfer)


class SiteTransferTests(unittest.TestCase):
    def test_no_commands_or_control_over_paths(self):
        for args in (["deploy"], ["site-update", "--keyring", "/tmp/file"],
                     ["site-mode", "--origin", "--unit-dir"], ["github", "--folder", "/etc"],
                     ["journal", "--lines", "5", "--lines", "6"], ["sync", "--manage-service"]):
            with self.subTest(args=args), self.assertRaises((ValueError, KeyError)):
                transfer.validate({"args": args})
        with self.assertRaises(ValueError):
            transfer.validate({"args": ["site-mode"], "files": [
                {"name": "../foreign.apk", "size": 1}, {"name": "a.msi", "size": 2}]})

    def test_revocation_during_transfer(self):
        req = dict(args=["site-update", "--release-only"],
                   files=[dict(name="a.apk", size=1), dict(name="a.msi", size=1)])
        with patch.object(transfer, "allowed", side_effect=[True, False]), patch.object(transfer.subprocess, "run") as run:
            self.assertEqual(transfer.invoke("admin", req, io.BytesIO(b"12")), {"error": "permission_denied"})
            run.assert_not_called()

    def test_tls_pinning_authentication_and_one_shot_upload(self):
        with tempfile.TemporaryDirectory() as root, patch.object(transfer, "allowed", return_value=True):
            folder = Path(root)
            tool = folder / "mirror.py"
            tool.write_text("""import json,sys
from pathlib import Path
path = Path(sys.argv[sys.argv.index('--folder')+1])
print(json.dumps(dict(ok=True, files={p.name:p.read_text() for p in path.iterdir()})))
""")
            with patch.object(transfer, "TOOL", str(tool)):
                thread = threading.Thread(target=transfer.serve, args=("actor", folder, "127.0.0.1"), daemon=True)
                thread.start()
                for _ in range(200):
                    if (folder / "ready").exists():
                        break
                    time.sleep(.025)
                ready = json.loads((folder / "ready").read_text())
                context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
                context.check_hostname = False
                context.verify_mode = ssl.CERT_NONE  # The authenticated control channel pins the exact DER below.
                address = ("127.0.0.1", ready["port"])
                for key in ("wrong", ready["key"]):
                    with socket.create_connection(address, timeout=5) as raw, context.wrap_socket(raw) as tls:
                        self.assertEqual(hashlib.sha256(tls.getpeercert(True)).hexdigest(), ready["pin"])
                        req = dict(key=key, args=["site-update", "--release-only", "--json"],
                                   files=[dict(name="MIGA.apk", size=3), dict(name="MIGA.msi", size=3),
                                          dict(name="manifest.json", size=2)])
                        tls.sendall(json.dumps(req).encode() + b"\napkmsi{}")
                        with tls.makefile("rb") as reader:
                            data = reader.readline()
                        if key == "wrong":
                            self.assertFalse(data)
                        else:
                            self.assertEqual(json.loads(data)["files"],
                                             {"MIGA.apk": "apk", "MIGA.msi": "msi", "manifest.json": "{}"})
                thread.join(5)
                self.assertFalse(thread.is_alive())
                with self.assertRaises(OSError):
                    socket.create_connection(address, timeout=1)
