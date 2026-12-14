"""Offline GitHub mirror checks using a real signed v2 manifest and disposable site."""
import json
from pathlib import Path
import unittest
from unittest import mock

import test_miga_mirror as fixtures

mirror = fixtures.mirror
API = "https://api.github.com/repos/Nspection/miga/releases?per_page=50"


class GitHubMirrorTests(unittest.TestCase):
    def setUp(self):
        fixtures.MirrorTestCase.setUp(self)
        self.addCleanup(fixtures.MirrorTestCase.tearDown, self)
        self.args = fixtures.MirrorTestCase.arguments(self, (mirror.op_github, {
            "service_dir": self.root / "service", "unit_dir": self.root / "units",
            "origin": fixtures.ORIGIN, "scheduled": False, "check_only": False, "folder": None}))
        self.args.service_dir.mkdir()
        self.args.unit_dir.mkdir()
        (self.args.service_dir / "site-origin").write_text(fixtures.ORIGIN)
        self.manifest = mirror.published_manifest_path(self.site_root, fixtures.CHANNEL)
        self.page = self.site_root / "miga/index.html"
        self.assets = {"manifest.json": self.release["manifest"]}
        self.folder = self.root / "manual"
        self.folder.mkdir()
        for platform, filename in (("windows", "MIGA.msi"), ("android", "MIGA.apk")):
            relative = self.release["payload"][platform]["path"].lstrip("/")
            data = self.release["staging"][relative]
            self.assets[Path(relative).name] = data
            (self.folder / filename).write_bytes(data)
        self.qa = {"tag_name": "v1.3.40-qa", "draft": False, "prerelease": True,
                   "assets": [{"name": name} for name in self.assets]}
        self.releases = [dict(self.qa, draft=True, tag_name="draft"),
                         dict(self.qa, prerelease=False, tag_name="v1.3.40"), self.qa]
        for name, effect in (("github_fetch", self.fetch), ("ensure_timer", None)):
            patch = mock.patch.object(mirror, name, side_effect=effect)
            setattr(self, name, patch.start())
            self.addCleanup(patch.stop)

    def fetch(self, url, dest, limit):
        if url == API:
            data = json.dumps(self.releases).encode()
        else:
            self.assertTrue(url.startswith("https://github.com/Nspection/miga/releases/download/"), url)
            name = url.rsplit("/", 1)[1]
            data = self.assets[name]
        self.assertLessEqual(len(data), limit)
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(data)

    def publish(self):
        result = mirror.op_github(self.args)
        self.assertTrue(result["ok"])
        self.assertEqual(self.release["manifest"], self.manifest.read_bytes())
        for platform in ("windows", "android"):
            relative = self.release["payload"][platform]["path"].lstrip("/")
            self.assertEqual(self.release["staging"][relative], (self.site_root / relative).read_bytes())
        return mirror.load_state(self.state_dir)

    def test_recovery_switches_to_manual_before_reporting_success(self):
        self.publish()
        self.manifest.unlink()
        self.args.folder = self.folder
        self.assertEqual("folder", self.publish()["source"])
        self.args.folder = None
        self.args.scheduled = True
        self.assertTrue(mirror.op_github(self.args)["skipped"])

    def test_bad_asset_lists_fail_closed(self):
        for assets in (None, [{"name": []}]):
            self.qa["assets"] = assets
            with self.assertRaises(mirror.MirrorError):
                mirror.op_github(self.args)
            self.assertFalse(self.manifest.exists())

    def test_signed_pair_and_release_filter(self):
        state = self.publish()
        self.assertEqual(fixtures.SEQUENCE, state["sequence"])
        self.assertEqual(fixtures.ORIGIN, state["origin"])
        self.assertEqual(fixtures.CHANNEL, state["channel"])
        self.ensure_timer.assert_called_once()
        urls = [call.args[0] for call in self.github_fetch.call_args_list]
        self.assertEqual(API, urls[0])
        self.assertCountEqual([url.split("/")[-1] for url in urls[1:]], self.assets.keys())
        self.assertTrue(all("/v1.3.40-qa/" in url for url in urls[1:]))

    def test_check_only_does_not_publish(self):
        self.args.check_only = True
        result = mirror.op_github(self.args)
        self.assertTrue(result["ok"])
        self.assertFalse(self.page.exists())
        self.assertFalse(self.manifest.exists())
        self.ensure_timer.assert_not_called()

    def test_bad_signature(self):
        document = json.loads(self.release["manifest"])
        document["signatures"][0]["sig"] = "AAAA"
        self.assets["manifest.json"] = json.dumps(document).encode()
        with self.assertRaises(mirror.mv.VerifyError):
            mirror.op_github(self.args)
        self.assertFalse(self.manifest.exists())
        self.assertFalse(self.page.exists())

    def test_tampered_remote_installer(self):
        name = next(name for name in self.assets if name.endswith(".apk"))
        self.assets[name] = b"!" + self.assets[name][1:]
        with self.assertRaises(mirror.MirrorError):
            mirror.op_github(self.args)
        self.assertFalse(self.manifest.exists())

    def test_incomplete_manual_pair(self):
        self.args.folder = self.folder
        (self.folder / "MIGA.apk").unlink()
        with self.assertRaises(mirror.MirrorError):
            mirror.op_github(self.args)
        self.assertFalse(self.manifest.exists())

    def test_failed_refresh_preserves_current_publication(self):
        self.publish()
        before = (self.page.read_bytes(), self.manifest.read_bytes())
        self.github_fetch.side_effect = OSError("offline")
        with self.assertRaises(mirror.MirrorError):
            mirror.op_github(self.args)
        self.assertEqual(before, (self.page.read_bytes(), self.manifest.read_bytes()))

        self.assertEqual("github_unavailable", mirror.load_state(self.state_dir)["last_error"])

    def test_folder_then_github_and_back(self):
        self.args.folder = self.folder
        self.assertEqual("folder", self.publish()["source"])
        self.assertEqual(2, self.github_fetch.call_count)
        self.ensure_timer.assert_not_called()
        self.args.folder = None
        self.assertEqual("github", self.publish()["source"])
        self.ensure_timer.assert_called_once()
        self.args.folder = self.folder
        self.assertEqual("folder", self.publish()["source"])
        self.args.folder = None
        self.args.scheduled = True
        self.github_fetch.reset_mock()
        self.assertTrue(mirror.op_github(self.args)["skipped"])
        self.github_fetch.assert_not_called()

    def test_folder_wrong_apk_preserves_github_source(self):
        self.publish()
        self.args.folder = self.folder
        (self.folder / "MIGA.apk").write_bytes(b"different")
        with self.assertRaises(mirror.MirrorError) as failure:
            mirror.op_github(self.args)
        self.assertEqual("folder_signature_mismatch", failure.exception.code)
        self.assertEqual("github", mirror.load_state(self.state_dir)["source"])
        self.assertEqual(self.release["manifest"], self.manifest.read_bytes())

    def test_scheduled_uses_configured_channel_and_skips_disabled_site(self):
        self.publish()
        self.args.scheduled = True
        self.args.channel, self.args.origin = "stable", None
        self.github_fetch.reset_mock()
        self.assertTrue(mirror.op_github(self.args)["up_to_date"])
        self.assertEqual(2, self.github_fetch.call_count)
        self.assertEqual(fixtures.CHANNEL, self.args.channel)
        self.ensure_timer.assert_called_once()
        mirror.op_disable(self.args)
        self.github_fetch.reset_mock()
        self.assertTrue(mirror.op_github(self.args)["skipped"])
        self.github_fetch.assert_not_called()

    def test_stable_release(self):
        self.args.channel = "stable"
        self.manifest = mirror.published_manifest_path(self.site_root, "stable")
        payload = dict(self.release["payload"], channel="stable")
        payload["android"] = dict(payload["android"], version_name=fixtures.RELEASE)
        self.release["manifest"] = fixtures.envelope(payload, fixtures.KEY_ID, self.release["private"])
        self.assets["manifest.json"] = self.release["manifest"]
        self.releases.reverse()
        self.assertEqual("stable", self.publish()["channel"])
        self.assertIn("/v1.3.40/manifest.json", self.github_fetch.call_args_list[1].args[0])

    def test_missing_remote_asset(self):
        self.qa["assets"].pop()
        with self.assertRaises(mirror.MirrorError) as failed:
            mirror.op_github(self.args)
        self.assertEqual("github_release_missing", failed.exception.code)
        self.assertFalse(self.manifest.exists())

    def test_wrong_origin_blocks_download(self):
        self.args.origin = "https://other.example"
        with self.assertRaises(mirror.MirrorError) as failed:
            mirror.op_github(self.args)
        self.assertEqual("site_origin_mismatch", failed.exception.code)
        self.github_fetch.assert_not_called()

    def test_timer_failure_keeps_manual_publication(self):
        self.args.folder = self.folder
        self.publish()
        self.args.folder = None
        self.ensure_timer.side_effect = mirror.MirrorError("github_timer_failed")
        with self.assertRaises(mirror.MirrorError):
            mirror.op_github(self.args)
        self.assertEqual("folder", mirror.load_state(self.state_dir)["source"])
        self.assertEqual(self.release["manifest"], self.manifest.read_bytes())

    def test_rollback_when_final_write_fails(self):
        old = self.publish()
        html = self.page.read_bytes()
        payload = dict(self.release["payload"], sequence=fixtures.SEQUENCE + 1)
        self.assets["manifest.json"] = fixtures.envelope(payload, fixtures.KEY_ID, self.release["private"])
        write = mirror.write_atomic

        def interrupt(path, *args, **kwargs):
            if path == self.manifest:
                raise OSError("interrupted")
            write(path, *args, **kwargs)

        with mock.patch.object(mirror, "write_atomic", side_effect=interrupt):
            with self.assertRaises(mirror.MirrorError) as failure:
                mirror.op_github(self.args)
        self.assertEqual("publish_failed", failure.exception.code)
        state = mirror.load_state(self.state_dir)
        for key in ("sequence", "manifest_sha256", "source", "shared"):
            self.assertEqual(old[key], state[key])
        self.assertEqual(html, self.page.read_bytes())
        self.assertEqual(self.release["manifest"], self.manifest.read_bytes())

    def test_recovery_after_manifest_interruption(self):
        self.publish()
        self.manifest.unlink()
        self.args.scheduled = True
        self.args.origin = None
        self.github_fetch.reset_mock()
        self.publish()
        self.assertEqual(2, self.github_fetch.call_count)
        self.ensure_timer.assert_called_once()

    def test_only_absent_default_keyring_uses_bundled_keys(self):
        self.keyring.unlink()
        self.args.check_only = True
        with mock.patch.object(mirror, "DEFAULT_KEYRING", self.keyring), \
                mock.patch.object(mirror, "RELEASE_KEYS", self.release["keyring"]):
            self.assertTrue(mirror.op_github(self.args)["ok"])
            self.keyring.write_bytes(b"invalid")
            with self.assertRaises(mirror.MirrorError):
                mirror.op_github(self.args)
            self.args.keyring = self.root / "missing-custom.json"
            with self.assertRaises(mirror.MirrorError):
                mirror.op_github(self.args)

    def test_reject_older_signed_manifest(self):
        self.publish()
        payload = dict(self.release["payload"], sequence=fixtures.SEQUENCE - 1)
        self.assets["manifest.json"] = fixtures.envelope(payload, fixtures.KEY_ID, self.release["private"])
        with self.assertRaises(mirror.MirrorError):
            mirror.op_github(self.args)
        self.assertEqual(self.release["manifest"], self.manifest.read_bytes())
        self.assertEqual(fixtures.SEQUENCE, mirror.load_state(self.state_dir)["sequence"])

    def test_cli(self):
        parse = mirror.build_parser().parse_args
        scheduled = parse(["github", "--scheduled", "--json"])
        self.assertIs(mirror.op_github, scheduled.handler)
        self.assertTrue(scheduled.scheduled)
        self.assertEqual("stable", scheduled.channel)
        manual = parse(["github", "--folder", str(self.folder), "--origin", fixtures.ORIGIN, "--channel", "qa"])
        self.assertEqual(self.folder, manual.folder)
        self.assertEqual("qa", manual.channel)
        self.assertTrue(parse(["github", "--check-only", "--origin", fixtures.ORIGIN]).check_only)
        for command in ("site-owner", "site-remove"):
            args = parse([command] + (["--reset"] if command == "site-owner" else ["--origin", fixtures.ORIGIN]))
            self.assertIs(mirror.op_owner_or_remove, args.handler)
        with mock.patch("sys.stderr"), self.assertRaises(SystemExit):
            parse(["github", "--scheduled", "--folder", str(self.folder)])


if __name__ == "__main__":
    unittest.main()
