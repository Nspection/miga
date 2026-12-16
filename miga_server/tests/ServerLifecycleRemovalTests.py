from contextlib import ExitStack
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


spec = spec_from_file_location("server_lifecycle", Path(__file__).resolve().parents[2] / "MIGA Agent" / "Administration" / "server-lifecycle.py")
lifecycle = module_from_spec(spec)
spec.loader.exec_module(lifecycle)


class ServerLifecycleRemovalTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.base = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.state = self.base / "state"
        self.systemd = self.base / "systemd"
        self.config = self.base / "config"
        self.backup = self.base / "backup"
        self.sentinel = self.base / "unrelated"
        self.sentinel.write_text("keep")
        for directory in (self.state, self.systemd, self.config, self.backup):
            directory.mkdir()
        for name in (self.config / "config.json", self.state / "identity", self.state / "clients.sqlite3",
                     self.base / "miga_server", self.systemd / lifecycle.UNIT,
                     self.backup / "server"):
            name.write_text("fixture")
        stack.enter_context(patch.multiple(lifecycle,
            UPDATE_LOCK=str(self.base / "update.lock"), BINARY=str(self.base / "miga_server"), CLI=str(self.base / "cli"),
            CONFIG=str(self.config / "config.json"), STATE=str(self.state), SYSTEMD=str(self.systemd),
            SYSCTL=str(self.base / "sysctl"), JOURNAL=str(self.config / "journal"), RECEIPT=str(self.config / "receipt"),
            RX_HELPER=str(self.base / "rx"), present=lambda name: Path(name).is_relative_to(self.base) and Path(name).exists(),
            regular=lambda name, **_: Path(name), firewall_plan=lambda _: [], checked_directories=lambda names: ([str(self.backup / "server")], names),
            full_removal_directories=lambda: [str(name) for name in
                (self.config, self.state, self.backup) if name.exists()],
            unit_details=lambda unit: {"ActiveState": "inactive",
                "LoadState": "loaded" if (self.systemd / unit).exists() else "not-found"},
            command=lambda *args: self.commands.append(args)))
        self.commands = []
        self.reply = {"status": "installed"}

    def test_foreign_entries_block_removal(self):
        for name in ("notes", "unrelated.key"):
            (self.state / name).write_text("preserve")
            with self.assertRaisesRegex(lifecycle.Rejected, "foreign_files"):
                lifecycle.checked_entries(self.state, lifecycle.STATE_NAMES)
            self.assertEqual((self.state / name).read_text(), "preserve")
            (self.state / name).unlink()

    def test_empty_install_rollback_is_safe_but_foreign_data_is_not(self):
        folder = self.state / "install-rollback.Aa13fD"
        folder.mkdir()
        children = []
        lifecycle.checked_entries(self.state, lifecycle.STATE_NAMES, children)
        self.assertEqual(children, [str(folder)])
        (folder / "keep").touch()
        with self.assertRaisesRegex(lifecycle.Rejected, "foreign_files"):
            lifecycle.checked_entries(self.state, lifecycle.STATE_NAMES, [])

    def test_only_update_receipts_are_allowed(self):
        folder = self.state / "vpn-updates"
        folder.mkdir()
        receipt = folder / ("a" * 32 + ".json")
        receipt.touch()
        nested = []
        self.assertIn(str(receipt), lifecycle.checked_entries(self.state, lifecycle.STATE_NAMES, nested))
        self.assertEqual(nested, [str(folder)])
        (folder / "private").touch()
        with self.assertRaisesRegex(lifecycle.Rejected, "foreign_files"):
            lifecycle.checked_entries(self.state, lifecycle.STATE_NAMES, [])

    def test_snapshot_needs_exact_manifest_and_matching_identity(self):
        import json
        (self.backup / "server").unlink()
        for name in ("network.json", "service.json"):
            (self.backup / name).write_text("{}")
        rows = [[src, str(self.backup / str(i)), i == len(lifecycle.BACKUP_LAYOUT) - 1]
                for i, src in enumerate(lifecycle.BACKUP_LAYOUT)]
        (self.backup / "manifest.json").write_text(json.dumps(rows))
        state = Path(rows[-1][1])
        state.mkdir()
        (state / "identity").write_text("another installation")
        with self.assertRaisesRegex(lifecycle.Rejected, "foreign_files"):
            lifecycle.backup_entries(self.backup)
        (state / "identity").write_text("fixture")
        self.assertEqual(lifecycle.backup_entries(self.backup)[1], [str(state)])
        (self.backup / "personal").touch()
        with self.assertRaisesRegex(lifecycle.Rejected, "foreign_files"):
            lifecycle.backup_entries(self.backup)

    def test_site_changes_invalidate_confirmation_before_stopping_vpn(self):
        with patch.object(lifecycle, "site_summary", return_value={"origin": "https://first.example"}):
            token = lifecycle.removal_plan(self.reply, {}, True)[-1]
        with patch.object(lifecycle, "site_summary", return_value={"origin": "https://second.example"}):
            with self.assertRaisesRegex(lifecycle.Rejected, "changed"):
                lifecycle.remove(self.reply, {}, token, True)
        self.assertEqual(self.commands, [])

    def test_failed_archive_does_not_start_vpn_removal(self):
        with patch.object(lifecycle, "site_summary", return_value={"origin": "https://site.example"}), \
                patch.object(lifecycle, "archive_site", side_effect=lifecycle.Rejected("site_archive_failed")):
            token = lifecycle.removal_plan(self.reply, {}, True)[-1]
            with self.assertRaisesRegex(lifecycle.Rejected, "site_archive_failed"):
                lifecycle.remove(self.reply, {}, token, True)
        self.assertEqual(self.commands, [])
        self.assertTrue(Path(lifecycle.BINARY).is_file())

    def test_standard_removal_keeps_backup(self):
        *_, directories, token = lifecycle.removal_plan(self.reply, {})
        self.assertEqual(directories, [])
        self.assertEqual(lifecycle.remove(self.reply, {}, token), {"status": "removed"})
        self.assertTrue((self.backup / "server").is_file())
        self.assertTrue(self.sentinel.is_file())

    def test_full_removal_restores_forwarding_before_deleting_files(self):
        from types import SimpleNamespace
        marker = self.state / "ipv4-before"
        marker.write_bytes(b"0 0\n")
        Path(lifecycle.SYSCTL).write_text("net.ipv4.ip_forward=1")
        values = {"net.ipv4.ip_forward": "1", "net.ipv4.conf.all.accept_redirects": "0"}

        def command(*args):
            self.commands.append(args)
            if args[:2] == ("sysctl", "-n"):
                return SimpleNamespace(stdout=values[args[2]])
            if args[:2] == ("sysctl", "-w"):
                self.assertIn(("systemctl", "stop", lifecycle.UNIT), self.commands)
                self.assertTrue(marker.exists())
                self.assertTrue(Path(lifecycle.BINARY).exists())
                values.update(pair.split("=") for pair in args[2:])

        with patch.multiple(lifecycle, command=command, safe_directory=lambda _: None,
                            other_forwarding_config=lambda: False):
            token = lifecycle.removal_plan(self.reply, {}, full=True)[-1]
            self.assertEqual(lifecycle.remove(self.reply, {}, token, full=True), {"status": "removed"})
        self.assertEqual(set(values.values()), {"0"})
        self.assertFalse(marker.exists())
        self.assertEqual(self.sentinel.read_text(), "keep")

    def test_full_removal_requires_its_plan_and_removes_only_miga_files(self):
        standard_token = lifecycle.removal_plan(self.reply, {})[-1]
        files, units, _, _, directories, full_token = lifecycle.removal_plan(self.reply, {}, full=True)
        self.assertIn(Path(lifecycle.CONFIG), [Path(name) for name in files])
        self.assertIn(lifecycle.UNIT, units)
        self.assertIn(str(self.backup), directories)
        with self.assertRaisesRegex(lifecycle.Rejected, "changed"):
            lifecycle.remove(self.reply, {}, standard_token, full=True)
        self.assertEqual(self.commands, [])
        self.assertEqual(lifecycle.remove(self.reply, {}, full_token, full=True), {"status": "removed"})
        self.assertFalse(any(Path(name).exists() for name in directories))
        self.assertIn(("systemctl", "stop", lifecycle.UNIT), self.commands)
        self.assertEqual(self.sentinel.read_text(), "keep")


if __name__ == "__main__":
    unittest.main()
