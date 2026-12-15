"""One-shot receipt integration on loopback. No VPN service or real removal is used."""
import hashlib
import hmac
import json
import os
import socket
import tempfile
import threading
import time
import unittest
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
from unittest.mock import patch

spec = spec_from_file_location("lifecycle", Path(__file__).resolve().parents[2] /
                              "MIGA Agent/Administration/server-lifecycle.py")
lifecycle = module_from_spec(spec)
spec.loader.exec_module(lifecycle)


@unittest.skipUnless(hasattr(socket, "SO_PEERCRED"), "Linux only")
class ReceiptTests(unittest.TestCase):
    def test_untrusted_fields(self):
        with self.assertRaises(lifecycle.Rejected):
            lifecycle.receipt_fields("0" * 64, "a" * 32, "unexpected")

    def test_only_bound_local_commit_can_execute_after_udp_probe(self):
        token, actor = "a" * 64, "b" * 32
        for result, expected in [("removed", "removed"), ("partial", "partial"),
                                 (lifecycle.Rejected("changed"), "changed")]:
            with self.subTest(expected=expected), tempfile.TemporaryDirectory() as work:
                local = Path(work) / "outcome.sock"
                def launch(*args):
                    self.assertEqual(args[0], "systemd-run")
                    thread = threading.Thread(target=lifecycle.receipt_worker,
                                              args=(*args[-3:], "127.0.0.1", .4), daemon=True)
                    thread.start()
                    workers.append(thread)
                workers = []
                with patch.object(lifecycle, "RECEIPT_SOCKET", str(local)), \
                     patch.object(lifecycle, "regular"), patch.object(lifecycle, "peer_uid", return_value=0), \
                     patch.object(lifecycle, "command", side_effect=launch), \
                     patch.object(lifecycle, "receipt_remove", side_effect=[result]) as remove, \
                     socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as client:
                    prepared = lifecycle.receipt_request("prepare-receipt", token, actor)
                    ticket = prepared["id"]
                    key = bytes.fromhex(prepared["key"])
                    def commit(client_id):
                        return lifecycle.receipt_request("commit-receipt", token, client_id, ticket)
                    def query():
                        client.send(ticket.encode())
                        state, mac = client.recv(256).decode().split(":")
                        trusted = hmac.new(key, f"{ticket}:{state}".encode(), hashlib.sha256).hexdigest()
                        self.assertTrue(hmac.compare_digest(mac, trusted))
                        return state
                    self.assertEqual(commit(actor), {"error": "invalid_receipt"})
                    client.connect(("127.0.0.1", prepared["port"]))
                    client.settimeout(.15)
                    client.send(b"commit-receipt")
                    with self.assertRaises(socket.timeout):
                        client.recv(256)
                    client.settimeout(2)
                    self.assertEqual(query(), "ready")
                    self.assertEqual(commit("c" * 32), {"error": "invalid_receipt"})
                    remove.assert_not_called()
                    self.assertEqual(commit(actor), {"accepted": True})
                    time.sleep(.16)
                    self.assertEqual(query(), expected)
                    workers[0].join(3)
                    self.assertFalse(workers[0].is_alive())
                    remove.assert_called_once_with(token, actor)
                    self.assertFalse(local.exists())

    def test_invalid_registration_does_not_launch_worker(self):
        with patch.object(lifecycle, "command") as launch, self.assertRaises(lifecycle.Rejected):
            lifecycle.receipt_request("prepare-receipt", "!", "b" * 32)
        launch.assert_not_called()
