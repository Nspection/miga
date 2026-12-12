"""Isolated checks for the VPN CLI adapter. No daemon or grant database required."""
import json
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from admin_vpn_ops import RequestError, VpnOperations


class VpnAdapterTests(unittest.TestCase):
    def setUp(self):
        self.ops = VpnOperations(Path.cwd() / "server", Path.cwd() / "config")
        self.body = {"actor": "a" * 32, "name": "А" * 128, "limit": 1}

    def test_https_grant_cannot_issue_udp_admin(self):
        store = Mock()
        request = Mock(operation="client_add", body=json.dumps(dict(self.body, role="admin")).encode())
        with self.assertRaisesRegex(RequestError, "invalid_fields"):
            self.ops.execute(store, request)
        store.accept_operation.assert_not_called()
        self.assertNotIn("--role", self.ops._arguments("client_add", self.body, "b" * 32))

    def test_name_limit_in_bytes_before_acceptance(self):
        self.ops._arguments("client_add", self.body, "b" * 32)
        self.body["name"] += "a"
        store = Mock()
        with self.assertRaisesRegex(RequestError, "invalid_client_name"):
            self.ops.execute(store, Mock(operation="client_add", body=json.dumps(self.body).encode(), request_id="b" * 32))
        store.accept_operation.assert_not_called()

    @patch("admin_vpn_ops.subprocess.run")
    def test_lost_response_is_unknown_and_is_not_reexecuted(self, run):
        run.return_value = subprocess.CompletedProcess([], 1, b'{"error":"admin_response_unavailable"}')
        request = Mock(operation="client_add", device="test", request_id="b" * 32,
                       body=json.dumps(self.body).encode())
        store = Mock()
        store.accept_operation.side_effect = [(True, "accepted"), (False, "unknown")]
        store.operation_receipt.return_value = {"state": "unknown", "body": None}
        for _ in range(2):
            self.assertEqual(self.ops.execute(store, request)["state"], "unknown")
        run.assert_called_once()
        store.complete_operation.assert_called_once()
        self.assertEqual(store.complete_operation.call_args.args[2], "unknown")


if __name__ == "__main__":
    unittest.main()
