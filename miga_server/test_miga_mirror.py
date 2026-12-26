#!/usr/bin/env python3
"""Tests for the MIGA-1 VPS mirror module, page generator and static HTTPS server.

The tests use the developer stand only: a temporary directory tree, a self-signed
certificate generated with the local openssl binary, and in-test ECDSA P-256 keys. No
production key, no VPN service and no real VPS is involved.

Run: python miga_server/test_miga_mirror.py
"""

from __future__ import annotations

import base64
import contextlib
import io
import hashlib
import importlib.util
import json
import os
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import unittest
import urllib.error
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
TOOLS_PY = REPO / "tools" / "update-manifest" / "python"
sys.path.insert(0, str(TOOLS_PY))
sys.path.insert(0, str(HERE))

import miga_manifest_verify as mv  # noqa: E402
import miga_site_page as page  # noqa: E402


def load_module(name: str, filename: str):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)  # type: ignore[union-attr]
    sys.modules[name] = module
    return module


mirror = load_module("miga_mirror", "miga-mirror.py")
site = load_module("miga_site", "miga-site.py")


# ---------------------------------------------------------------------------------------
# Minimal P-256 signing helper for the test stand (test keys only, never a release key).
# ---------------------------------------------------------------------------------------
PUBLIC_PREFIX = bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d030107034200")


def generate_key() -> tuple[int, bytes]:
    private = int.from_bytes(os.urandom(32), "big") % (mv._N - 1) + 1  # noqa: SLF001 - test helper
    point = mv._point_mul(private, (mv._GX, mv._GY))  # noqa: SLF001
    assert point is not None
    spki = PUBLIC_PREFIX + b"\x04" + point[0].to_bytes(32, "big") + point[1].to_bytes(32, "big")
    return private, spki


def _der_integer(value: int) -> bytes:
    raw = value.to_bytes((value.bit_length() + 7) // 8 or 1, "big")
    if raw[0] & 0x80:
        raw = b"\x00" + raw
    return b"\x02" + bytes([len(raw)]) + raw


def sign(private: int, message: bytes) -> bytes:
    digest = int.from_bytes(hashlib.sha256(message).digest(), "big")
    while True:
        k = int.from_bytes(os.urandom(32), "big") % (mv._N - 1) + 1  # noqa: SLF001
        point = mv._point_mul(k, (mv._GX, mv._GY))  # noqa: SLF001
        assert point is not None
        r = point[0] % mv._N  # noqa: SLF001
        if r == 0:
            continue
        s = pow(k, mv._N - 2, mv._N) * (digest + r * private) % mv._N  # noqa: SLF001
        if s == 0:
            continue
        body = _der_integer(r) + _der_integer(s)
        return b"\x30" + bytes([len(body)]) + body


def keyring_json(key_id: str, spki: bytes) -> dict:
    return {"schema": 1, "keys": [{
        "key_id": key_id,
        "alg": "ES256-DER",
        "public_key_spki": base64.b64encode(spki).decode("ascii"),
        "spki_sha256": hashlib.sha256(spki).hexdigest(),
        "valid_from": "2026-01-01T00:00:00Z",
        "valid_to": "2031-01-01T00:00:00Z",
    }]}


def envelope(payload: dict, key_id: str, private: int) -> bytes:
    canonical = mv.canonicalize(payload).encode("utf-8")
    signature = sign(private, canonical)
    document = {
        "schema": 1,
        "payload": base64.b64encode(canonical).decode("ascii"),
        "signatures": [{"key_id": key_id, "alg": "ES256-DER",
                        "sig": base64.b64encode(signature).decode("ascii")}],
    }
    return json.dumps(document, separators=(",", ":")).encode("utf-8")


ORIGIN = "https://vps.miga.test"
CHANNEL = "qa"
RELEASE = "1.3.40"
SEQUENCE = 101
KEY_ID = "mirror-fixture-2026a"


def build_release(now: datetime) -> dict:
    """Builds a signed v2 manifest + site-bundle + the staging folder layout."""
    private, spki = generate_key()
    windows_data = b"MIGA-WINDOWS-SHARED-MSIX" * 16
    android_data = b"MIGA-ANDROID-SHARED-APK" * 16
    site_msi = b"MIGA-SITE-WINDOWS-MSI" * 16
    site_apk = b"MIGA-SITE-ANDROID-APK" * 16
    paths = {
        "windows": "/update/releases/%s/MIGA-%s-x64.msi" % (RELEASE, RELEASE),
        "android": "/update/releases/%s/MIGA-%s.apk" % (RELEASE, RELEASE),
        "site_msi": "/update/releases/%s/site/MIGA-%s-site-x64.msi" % (RELEASE, RELEASE),
        "site_apk": "/update/releases/%s/site/MIGA-%s-site.apk" % (RELEASE, RELEASE),
    }
    payload = {
        "schema": 2,
        "purpose": "miga-update-manifest-v2",
        "product": "miga",
        "channel": CHANNEL,
        "key_id": KEY_ID,
        "sequence": SEQUENCE,
        "generated_at": mirror.iso(now),
        "not_before": mirror.iso(now - timedelta(days=1)),
        "not_after": mirror.iso(now + timedelta(days=30)),
        "revoked": False,
        "revoked_releases": [],
        "revoked_keys": [],
        "revocation_sequence": 0,
        "windows": {
            "product_version": RELEASE,
            "path": paths["windows"],
            "size": len(windows_data),
            "sha256": hashlib.sha256(windows_data).hexdigest(),
            "app_sha256": hashlib.sha256(b"app").hexdigest(),
            "service_sha256": hashlib.sha256(b"service").hexdigest(),
            "windivert_sha256": hashlib.sha256(b"windivert").hexdigest(),
            "min_os_build": 19041,
            "min_supported": "1.3.30",
            "notes_ru": "Тестовый выпуск стенда.\nВторой абзац примечаний.",
        },
        "android": {
            "version_code": 29,
            "version_name": "%s-qa" % RELEASE,
            "path": paths["android"],
            "size": len(android_data),
            "sha256": hashlib.sha256(android_data).hexdigest(),
            "min_sdk": 29,
            "min_supported_code": 23,
            "signer_sha256": hashlib.sha256(b"signer").hexdigest(),
            "notes_ru": "Тестовый выпуск стенда.",
        },
    }
    manifest = envelope(payload, KEY_ID, private)
    bundle_payload = {
        "schema": 1,
        "purpose": "miga-site-bundle-v1",
        "product": "miga",
        "channel": CHANNEL,
        "sequence": SEQUENCE,
        "release": RELEASE,
        "origin": ORIGIN,
        "update_manifest_sha256": hashlib.sha256(manifest).hexdigest(),
        "installers": [
            {"platform": "windows", "name": "MIGA-%s-site-x64.msi" % RELEASE, "size": len(site_msi),
             "sha256": hashlib.sha256(site_msi).hexdigest()},
            {"platform": "android", "name": "MIGA-%s-site.apk" % RELEASE, "size": len(site_apk),
             "sha256": hashlib.sha256(site_apk).hexdigest()},
        ],
        "generated_at": mirror.iso(now),
        "not_before": mirror.iso(now - timedelta(days=1)),
        "not_after": mirror.iso(now + timedelta(days=30)),
        "key_id": KEY_ID,
    }
    bundle = envelope(bundle_payload, KEY_ID, private)
    staging = {
        "site-bundle.json": bundle,
        "update/%s/v2/manifest.json" % CHANNEL: manifest,
        paths["windows"].lstrip("/"): windows_data,
        paths["android"].lstrip("/"): android_data,
        paths["site_msi"].lstrip("/"): site_msi,
        paths["site_apk"].lstrip("/"): site_apk,
    }
    return {"staging": staging, "keyring": keyring_json(KEY_ID, spki), "manifest": manifest,
            "bundle": bundle, "payload": payload, "private": private}


class MirrorTestCase(unittest.TestCase):
    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="miga-mirror-test-"))
        self.state_dir = self.root / "state"
        self.site_root = self.root / "www"
        self.tls_dir = self.root / "tls"
        self.keyring = self.root / "keyring.json"
        self.lock = self.root / "mirror.lock"
        self.state_dir.mkdir(parents=True)
        self.site_root.mkdir(parents=True)
        self.release = build_release(datetime.now(timezone.utc))
        self.keyring.write_text(json.dumps(self.release["keyring"]), encoding="utf-8")
        self.staging = self.root / "staging"
        for relative, data in self.release["staging"].items():
            target = self.staging / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)

    def tearDown(self) -> None:
        shutil.rmtree(self.root, ignore_errors=True)

    def arguments(self, function, **kwargs):
        handler, option_dict = function
        defaults = dict(state_dir=self.state_dir, site_root=self.site_root, tls_dir=self.tls_dir,
                        lock=self.lock, channel=CHANNEL, keyring=self.keyring, json=True)
        defaults.update(option_dict)
        defaults.update(kwargs)
        return type("Arguments", (), defaults)

    def deploy(self, **kwargs):
        handler, options = mirror.op_deploy, dict(origin=ORIGIN, staging=str(self.staging),
                                                  manage_service=False)
        options.update(kwargs)
        return handler(self.arguments((handler, options)))

    # ---- publication ---------------------------------------------------------------
    def test_deploy_publishes_artifacts_manifest_page(self):
        result = self.deploy()
        self.assertTrue(result["ok"])
        self.assertEqual(RELEASE, result["release"])
        self.assertEqual(SEQUENCE, result["sequence"])
        manifest = (self.site_root / "update" / CHANNEL / "v2" / "manifest.json").read_bytes()
        self.assertEqual(self.release["manifest"], manifest, "manifest bytes must stay identical")
        actual_sha = hashlib.sha256(manifest).hexdigest()
        state = json.loads((self.state_dir / "state.json").read_text(encoding="utf-8"))
        self.assertEqual(actual_sha, state["manifest_sha256"])
        self.assertTrue(state["enabled"])
        self.assertEqual("push", state["mode"])
        for installer in state["installers"]:
            target = self.site_root / installer["path"].lstrip("/")
            self.assertTrue(target.is_file(), installer["path"])
            self.assertEqual(installer["sha256"], hashlib.sha256(target.read_bytes()).hexdigest())
        page_html = (self.site_root / "miga" / "index.html").read_text(encoding="utf-8")
        self.assertIn("вводить адрес вручную не нужно", page_html)
        self.assertIn(state["installers"][0]["sha256"], page_html)
        self.assertEqual(1, page_html.lower().count("<script"))
        self.assertIn(page.COPY_SCRIPT, page_html)
        journal = (self.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("publish release=%s" % RELEASE, journal)

    def test_last_write_failure_preserves_page_manifest_and_state(self):
        self.deploy()
        manifest = self.site_root / "update" / CHANNEL / "v2" / "manifest.json"
        paths = (manifest, self.site_root / "miga/index.html", self.state_dir / "state.json")
        previous = [path.read_bytes() for path in paths]
        write = mirror.write_atomic

        def fail_manifest(path, *args):
            if path == manifest:
                raise OSError("disk full")
            write(path, *args)

        with mock.patch.object(mirror, "write_atomic", side_effect=fail_manifest):
            with self.assertRaises(mirror.MirrorError) as raised:
                self._publish_with_sequence(self.release, SEQUENCE + 1)
        self.assertEqual(raised.exception.code, "publish_failed")
        self.assertEqual(previous, [path.read_bytes() for path in paths])

    @unittest.skipUnless(os.name == "posix", "POSIX modes")
    def test_public_files_readable_under_admin_umask(self):
        previous = os.umask(0o077)
        try:
            self.deploy()
        finally:
            os.umask(previous)
        for path in self.site_root.rglob("*"):
            self.assertEqual(path.stat().st_mode & 0o777, 0o755 if path.is_dir() else 0o644)
        self.assertEqual((self.state_dir / "state.json").stat().st_mode & 0o777, 0o600)

    def test_stale_sequence_is_rejected_and_previous_release_survives(self):
        self.deploy()
        before = (self.site_root / "update" / CHANNEL / "v2" / "manifest.json").read_bytes()
        older = build_release(datetime.now(timezone.utc))
        older_payload = dict(older["payload"], sequence=SEQUENCE - 1)
        private = None
        # Rebuild a signed older manifest with the same key material is not possible here;
        # instead check the sequence guard by lowering the stored state sequence check path:
        # publish the SAME valid release again with a lower sequence is impossible by
        # construction, so lower the saved sequence first and republish a newer one.
        del older_payload, private, older
        with self.assertRaises(mirror.MirrorError) as raised:
            self._publish_with_sequence(self.release, SEQUENCE - 5)
        self.assertEqual(before, (self.site_root / "update" / CHANNEL / "v2" / "manifest.json").read_bytes())
        self.assertNotIn("publish_failed", raised.exception.code)

    def _publish_with_sequence(self, release: dict, sequence: int) -> dict:
        """Builds a second signed release with the requested sequence and publishes it."""
        private, spki = generate_key()
        payload = dict(release["payload"], sequence=sequence, key_id="mirror-fixture-2026b")
        payload["windows"] = dict(payload["windows"])
        payload["android"] = dict(payload["android"])
        manifest = envelope(payload, "mirror-fixture-2026b", private)
        bundle_payload = dict(release["payload"])
        del bundle_payload
        return self._deploy_second(release, manifest, sequence, private, spki)

    def _deploy_second(self, release, manifest, sequence, private, spki):
        bundle_payload = {
            "schema": 1, "purpose": "miga-site-bundle-v1", "product": "miga", "channel": CHANNEL,
            "sequence": sequence, "release": RELEASE, "origin": ORIGIN,
            "update_manifest_sha256": hashlib.sha256(manifest).hexdigest(),
            "installers": [
                {"platform": "windows", "name": "MIGA-site.msi", "size": 4,
                 "sha256": hashlib.sha256(b"msi!").hexdigest()},
                {"platform": "android", "name": "MIGA-site.apk", "size": 4,
                 "sha256": hashlib.sha256(b"apk!").hexdigest()},
            ],
            "generated_at": mirror.iso(datetime.now(timezone.utc)),
            "not_before": mirror.iso(datetime.now(timezone.utc) - timedelta(days=1)),
            "not_after": mirror.iso(datetime.now(timezone.utc) + timedelta(days=30)),
            "key_id": "mirror-fixture-2026b",
        }
        keyring = self.release["keyring"]
        keyring["keys"].append({"key_id": "mirror-fixture-2026b", "alg": "ES256-DER",
                                "public_key_spki": base64.b64encode(spki).decode("ascii"),
                                "spki_sha256": hashlib.sha256(spki).hexdigest(),
                                "valid_from": "2026-01-01T00:00:00Z", "valid_to": "2031-01-01T00:00:00Z"})
        self.keyring.write_text(json.dumps(keyring), encoding="utf-8")
        staging = self.root / ("staging-" + str(sequence))
        for relative, data in release["staging"].items():
            target = staging / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        (staging / "update" / CHANNEL / "v2" / "manifest.json").write_bytes(manifest)
        (staging / "site-bundle.json").write_bytes(envelope(bundle_payload, "mirror-fixture-2026b", private))
        (staging / "update/releases" / RELEASE / "site/MIGA-site.msi").write_bytes(b"msi!")
        (staging / "update/releases" / RELEASE / "site/MIGA-site.apk").write_bytes(b"apk!")
        return self.deploy(staging=str(staging))

    def test_new_site_uses_signed_issuer(self):
        self.test_site_installers_from_github(dynamic=True)

    def test_site_installers_from_github(self, dynamic=False):
        import zipfile
        from unittest.mock import patch
        args = self.arguments((None, dict(service_dir=self.root / "service", scheduled=True,
                                          folder=None, check_only=False)))
        args.service_dir.mkdir()
        marker = args.service_dir / "portal-host"
        marker.write_text("vps.miga.test")
        signed = self.release["manifest"]
        manifest = mirror.verify_signed_manifest(signed, self.release["keyring"], mirror.now_utc(), CHANNEL)
        asset = mirror.site_asset_name(ORIGIN, True)
        self.assertEqual(asset, mirror.site_asset_name(ORIGIN.upper().replace("HTTPS", "https") + "/", True))
        assets = {Path(manifest[p + "_path"]).name for p in ("windows", "android")}
        data = self.release["staging"]
        payload = json.loads(base64.b64decode(json.loads(data["site-bundle.json"])["payload"]))
        files = {}
        for item in payload["installers"]:
            raw = next(v for k, v in data.items() if k.endswith("/" + item["name"]))
            item["name"] = "MIGA-" + RELEASE + "-full." + ("msi" if item["platform"] == "windows" else "apk")
            files[item["name"]] = raw

        def fetch(url, target, limit):
            target.parent.mkdir(parents=True, exist_ok=True)
            if url.endswith(mirror.ISSUER_ASSET):
                target.write_bytes(envelope(dict(schema=1, purpose="miga-issuer-v1",
                    issuer="https://issuer.example.org", manifest=manifest["manifest_sha256"],
                    key_id=KEY_ID), KEY_ID, self.release["private"]))
            elif url.endswith(".zip") or url.startswith("https://issuer.example.org/v1/installers/"):
                if dynamic:
                    from urllib.parse import parse_qs, urlsplit
                    self.assertEqual(parse_qs(urlsplit(url).query), {"origin": [ORIGIN], "mode": ["full"]})
                else:
                    self.assertTrue(url.endswith(asset))
                with zipfile.ZipFile(target, "w") as z:
                    z.writestr("site-bundle.json", envelope(payload, KEY_ID, self.release["private"]))
                    for name, raw in files.items():
                        z.writestr(name, raw)
            else:
                target.write_bytes(next(v for k, v in data.items() if url.endswith("/" + Path(k).name)))

        def sync():
            return mirror.sync_locked(args, ORIGIN, mirror.GITHUB_ORIGIN, github=True)

        html = self.site_root / "miga/index.html"
        with patch.object(mirror, "github_release", return_value=(manifest, signed, "https://example.org/", assets)), \
                patch.object(mirror, "_download", side_effect=fetch) as direct, \
                patch.object(mirror, "github_fetch", side_effect=fetch) as download:
            assets.add(mirror.site_asset_name("https://another.example.org", True))
            sync()
            original = html.read_bytes()
            self.assertIn("не настраивают источник", original.decode())
            assets.add(mirror.ISSUER_ASSET if dynamic else asset)
            payload["origin"] = "https://another.example.org"
            with self.assertRaisesRegex(mirror.MirrorError, "site_bundle_origin_mismatch"):
                sync()
            self.assertEqual(original, html.read_bytes())
            payload["origin"] = ORIGIN
            files["unexpected"] = b"bad"
            with self.assertRaisesRegex(mirror.MirrorError, "site_bundle_installers_invalid"):
                sync()
            files.pop("unexpected")
            key = next(iter(files))
            files[key] = files[key][::-1]
            with self.assertRaises(mirror.MirrorError):
                sync()
            files[key] = files[key][::-1]
            sync()
            self.assertIn("Каталог правил также настроен", html.read_text(encoding="utf8"))
            for name, raw in files.items():
                path = "update/releases/" + RELEASE + "/site/" + name
                self.assertEqual(raw, (self.site_root / path).read_bytes())
                self.assertIn(path.encode(), html.read_bytes())
            download.reset_mock()
            direct.reset_mock()
            sync()
            download.assert_not_called()
            direct.assert_not_called()
            if dynamic:
                return
            marker.unlink()
            sync()
            self.assertNotIn("Каталог правил также настроен", html.read_text(encoding="utf8"))
            self.assertEqual(signed, mirror.published_manifest_path(self.site_root, CHANNEL).read_bytes())
            # A brand new full portal sees the personal pair on its first sync.
            args.state_dir = self.root / "fresh-state"
            args.site_root = self.root / "fresh-www"
            marker.touch()
            sync()
            live = mirror.load_state(args.state_dir)
            self.assertEqual(asset, live["site_asset"])
            self.assertEqual({"/" + RELEASE + "/site/" + n for n in files},
                             {entry["path"].removeprefix("/update/releases") for entry in live["installers"]})

    def test_site_bundle_origin_mismatch_is_rejected(self):
        script = (self.staging / "site-bundle.json").read_bytes()
        document = json.loads(script)
        payload = json.loads(base64.b64decode(document["payload"]))
        payload["origin"] = "https://evil.example"
        payload["key_id"] = "mirror-fixture-evil"
        private, spki = generate_key()
        # A different key is unknown to the trust store: either the signature or the origin
        # check must reject; both cases are tested with the matching key below.
        keyring = json.loads(self.keyring.read_text(encoding="utf-8"))
        keyring["keys"].append({"key_id": "mirror-fixture-evil", "alg": "ES256-DER",
                                "public_key_spki": base64.b64encode(spki).decode("ascii"),
                                "spki_sha256": hashlib.sha256(spki).hexdigest(),
                                "valid_from": "2026-01-01T00:00:00Z", "valid_to": "2031-01-01T00:00:00Z"})
        self.keyring.write_text(json.dumps(keyring), encoding="utf-8")
        (self.staging / "site-bundle.json").write_bytes(envelope(payload, "mirror-fixture-evil", private))
        with self.assertRaises(mirror.MirrorError) as raised:
            self.deploy()
        self.assertEqual("site_bundle_origin_mismatch", raised.exception.code)

    def test_tampered_installer_is_rejected(self):
        target = self.staging / ("update/releases/%s/site/MIGA-%s-site-x64.msi" % (RELEASE, RELEASE))
        target.write_bytes(target.read_bytes() + b"tampered")
        with self.assertRaises(mirror.MirrorError) as raised:
            self.deploy()
        self.assertEqual("artifact_size_mismatch", raised.exception.code)
        self.assertFalse((self.site_root / "update" / CHANNEL / "v2" / "manifest.json").exists())

    def test_disable_and_enable(self):
        self.deploy()
        manifest = self.site_root / "update" / CHANNEL / "v2" / "manifest.json"
        result = mirror.op_disable(self.arguments((mirror.op_disable, {})))
        self.assertTrue(result["ok"])
        self.assertFalse(manifest.exists())
        self.assertTrue(manifest.with_suffix(".json.disabled").exists())
        page_html = (self.site_root / "miga" / "index.html").read_text(encoding="utf-8")
        self.assertIn("Сайт отключён", page_html)
        result = mirror.op_enable(self.arguments((mirror.op_enable, {})))
        self.assertTrue(result["ok"])
        self.assertTrue(manifest.exists())

    def test_retention_retry_legacy_and_failure(self):
        self.deploy()
        releases = self.site_root / "update/releases"
        old = releases / "1.3.21/site/MIGA-1.3.21.apk"
        old.parent.mkdir(parents=True)
        old.write_bytes(b"retire")
        other = old.with_name("private.apk")
        other.write_bytes(b"untouched")
        record = dict(path="/" + old.relative_to(self.site_root).as_posix(), size=6,
                      sha256=mirror.sha256_file(old))
        (self.state_dir / "legacy-downloads.json").write_text(json.dumps(dict(origin=ORIGIN, files=[record])))
        with mirror.MirrorLock(self.lock):
            with self.assertRaises(mirror.MirrorError) as busy:
                self.deploy()
            self.assertEqual("mirror_busy", busy.exception.code)
        with mock.patch.object(mirror, "remove_verified", side_effect=PermissionError("busy")):
            self.deploy()
        self.assertTrue(old.exists())
        self.assertEqual("cleanup_incomplete", mirror.load_state(self.state_dir)["cleanup_error"])
        old.write_bytes(b"forged")
        self.deploy()
        self.assertTrue(old.exists())
        old.write_bytes(b"retire")
        self.deploy()
        self.assertFalse(old.exists())
        self.assertEqual(b"untouched", other.read_bytes())
        self.assertNotIn("cleanup_error", mirror.load_state(self.state_dir))
        live = mirror.load_state(self.state_dir)
        (self.staging / live["installers"][1]["path"][1:]).unlink()
        with self.assertRaises(mirror.MirrorError):
            self.deploy()
        self.assertEqual(live, mirror.load_state(self.state_dir))
        for item in live["installers"]:
            mirror.verify_artifact(self.site_root / item["path"][1:], item["size"], item["sha256"])

    @unittest.skipUnless(os.name == "posix", "Linux symlinks")
    def test_cleanup_rejects_linked_site(self):
        self.deploy()
        target = self.root / "foreign"
        target.mkdir()
        file = target / "MIGA.apk"
        file.write_bytes(b"outside")
        linked = self.site_root / "update/releases/1.2.3/site"
        linked.parent.mkdir(parents=True)
        linked.symlink_to(target)
        state = mirror.load_state(self.state_dir)
        state["managed_files"].append(dict(path="/update/releases/1.2.3/site/MIGA.apk", size=7,
                                           sha256=mirror.sha256_file(file)))
        mirror.save_state(self.state_dir, state)
        self.deploy()
        self.assertEqual(b"outside", file.read_bytes())
        self.assertTrue(linked.is_symlink())
        self.assertIn("cleanup_error", mirror.load_state(self.state_dir))

    def test_gc_keeps_current_and_previous(self):
        self.deploy()
        releases = self.site_root / "update" / "releases"
        for version in ("1.3.30", "1.3.31", "1.3.32"):
            directory = releases / version
            directory.mkdir(parents=True, exist_ok=True)
            (directory / "old.msi").write_bytes(b"old")
            old = time.time() - 90 * 24 * 3600
            os.utime(directory, (old, old))
        result = mirror.op_gc(self.arguments((mirror.op_gc, {"keep": 2, "min_age_days": 30})))
        self.assertTrue(result["ok"])
        self.assertEqual([], result["removed"])
        self.assertTrue((releases / "1.3.30/old.msi").exists())
        self.assertTrue((releases / RELEASE).is_dir())

    @unittest.skipUnless(hasattr(os, "fork"), "Linux process interruption")
    def test_gc_waits_for_portal_after_commit_interruption(self):
        import miga_portal as portal
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        config = service / "config.php"
        config.touch()
        current = self.root / "portal"
        current.symlink_to(service)
        args = self.arguments((mirror.op_gc, dict(keep=2, min_age_days=30, service_dir=service)))
        sql_rows = []

        def update(directory, script, data):
            self.assertEqual(portal.PORTAL_LINKS, script)
            sql_rows[:] = json.loads(data)["rows"]
            return "updated"

        with mock.patch.object(portal, "CURRENT", current), mock.patch.object(portal, "portal_php", update):
            self.deploy(service_dir=service)
            old = [self.site_root / row["url"].removeprefix(ORIGIN + "/") for row in sql_rows]
            self.assertEqual(2, len(old))
            with mock.patch.dict(globals(), RELEASE="1.3.41", SEQUENCE=SEQUENCE + 1):
                fixture = build_release(datetime.now(timezone.utc))
            self.keyring.write_text(json.dumps(fixture["keyring"]))
            for relative, raw in fixture["staging"].items():
                target = self.staging / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(raw)
            pid = os.fork()
            if pid == 0:
                try:
                    with mock.patch.object(mirror, "refresh_portal_links", side_effect=lambda *_: os._exit(77)):
                        self.deploy(service_dir=service)
                finally:
                    os._exit(1)
            self.assertEqual(77, os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1]))
            state = mirror.load_state(self.state_dir)
            self.assertEqual("1.3.41", state["release"])
            self.assertEqual("portal_links_pending", state["portal_links_error"])
            config.unlink()  # Missing configuration is not confirmation of a successful SQL commit.
            with self.assertRaises(mirror.MirrorError):
                mirror.op_gc(args)
            config.touch()
            with mock.patch.object(portal, "portal_php", return_value="portal_links_failed"):
                with self.assertRaises(mirror.MirrorError):
                    mirror.op_gc(args)
            self.assertTrue(all(path.is_file() for path in old))
            self.assertEqual({"1.3.40"}, {row["release"] for row in sql_rows})
            self.assertTrue(mirror.op_gc(args)["ok"])
            self.assertCountEqual([item["url"] for item in state["installers"]], [row["url"] for row in sql_rows])
            self.assertFalse(any(path.exists() for path in old))
            self.assertNotIn("portal_links_error", mirror.load_state(self.state_dir))
            self.assertNotIn("cleanup_error", mirror.load_state(self.state_dir))

    def test_registered_gc_keeps_aliases_and_retention(self):
        self.deploy()
        state = mirror.load_state(self.state_dir)
        base = self.site_root / "update/releases"
        for number in range(30, 37):
            directory = base / ("1.3.%s" % number)
            directory.mkdir()
            target = directory / "MIGA.msi"
            target.write_bytes(b"old")
            state["managed_files"].append(dict(path="/" + target.relative_to(self.site_root).as_posix(),
                                               size=3, sha256=mirror.sha256_file(target)))
            old = time.time() - (1 if number == 33 else 90) * 86400
            os.utime(directory, (old, old))
        state["publications"]["stable"] = dict(release="1.3.30", previous_release="1.3.31",
                                                shared=[state["managed_files"][-5]])
        mirror.save_state(self.state_dir, state)
        result = mirror.op_gc(self.arguments((mirror.op_gc, {"keep": 2, "min_age_days": 30})))
        self.assertEqual(["1.3.34"], result["removed"])
        self.assertEqual(6, len(list(base.glob("*/MIGA.msi"))))

    @unittest.skipUnless(hasattr(os, "fork"), "Linux process interruption")
    def test_sync_recovers_after_process_exit_before_manifest_commit(self):
        self.deploy()
        upstream = "https://upstream.example.org"
        args = self.arguments((mirror.op_sync, dict(origin=ORIGIN, upstream=upstream)))
        relative = "update/%s/v2/manifest.json" % CHANNEL
        published = self.site_root / relative
        files = dict(self.release["staging"])
        payload = dict(self.release["payload"], sequence=SEQUENCE + 1)
        intended = envelope(payload, KEY_ID, self.release["private"])
        files[relative] = intended

        def download(url, destination, limit):
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(files[url[len(upstream) + 1:]])

        original = mirror.write_atomic

        def interrupt(path, *params):
            if path == published:
                os._exit(77)  # No exception handling or finally blocks.
            original(path, *params)

        with mock.patch.object(mirror, "_download", download), mock.patch.object(tempfile, "tempdir", str(self.root)):
            pid = os.fork()
            if pid == 0:
                try:
                    with mock.patch.object(mirror, "write_atomic", interrupt):
                        mirror.op_sync(args)
                finally:
                    os._exit(1)
            self.assertEqual(77, os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1]))
            state = mirror.load_state(self.state_dir)
            self.assertEqual(SEQUENCE + 1, state["sequence"])
            self.assertEqual(self.release["manifest"], published.read_bytes())
            # New transactions roll back uncommitted metadata on the next lock.
            files[relative] = self.release["manifest"]
            self.assertTrue(mirror.op_sync(args)["up_to_date"])
            self.assertEqual(SEQUENCE, mirror.load_state(self.state_dir)["sequence"])
            self.assertFalse(list(self.state_dir.glob("sync-*")))
            self.assertFalse((self.state_dir / "publication.pending").exists())
            files[relative] = intended
            mirror.op_sync(args)
            state = mirror.load_state(self.state_dir)
            self.assertEqual(SEQUENCE + 1, state["sequence"])
            self.assertEqual(intended, published.read_bytes())
            self.assertEqual(state["manifest_sha256"], mirror.sha256_file(published))
            self.assertEqual(state, mirror.load_state(self.state_dir))
            self.assertEqual(page.render(state).encode("utf-8"), (self.site_root / "miga/index.html").read_bytes())
            mirror.save_state(self.state_dir, dict(state, runtime_error="restart_failed"))
            self.assertTrue(mirror.op_sync(args)["up_to_date"])
            self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))

    def test_sync_up_to_date_clears_runtime_error(self):
        self.deploy()
        state = mirror.load_state(self.state_dir)
        mirror.save_state(self.state_dir, dict(state, runtime_error="restart_failed"))
        args = self.arguments((mirror.op_sync, dict(
            origin=ORIGIN, upstream="https://upstream.example.org")))
        files = dict(self.release["staging"])

        def download(url, destination, limit):
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(files[url[len(args.upstream) + 1:]])

        with mock.patch.object(mirror, "_download", download), \
                mock.patch.object(mirror, "refresh_service_scripts", return_value="current"):
            self.assertTrue(mirror.op_sync(args)["up_to_date"])
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))

    def test_publish_manage_service_clears_runtime_error_after_install(self):
        def installed(arguments):
            state = mirror.load_state(self.state_dir)
            mirror.save_state(self.state_dir, dict(state, runtime_error="restart_failed"))
            return {"service_started": True, "service_error": None}

        with mock.patch.object(mirror, "_install_service", side_effect=installed) as install, \
                mock.patch.object(mirror, "refresh_service_scripts", return_value="current"):
            result = self.deploy(manage_service=True)
        install.assert_called_once()
        self.assertTrue(result["service_started"])
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))

    def test_sync_failures_are_visible_in_existing_journal(self):
        args = ["--state-dir", str(self.state_dir), "sync", "--origin", ORIGIN,
                "--upstream", ORIGIN, "--channel", CHANNEL]
        for error, expected in [(mirror.MirrorError("sync_fetch_failed", "hidden detail"), "sync_fetch_failed"),
                                (mv.VerifyError("UPD_SIG_INVALID", "hidden detail"), "signature_invalid")]:
            with mock.patch.object(mirror, "op_sync", side_effect=error):
                with contextlib.redirect_stdout(io.StringIO()) as output:
                    self.assertEqual(mirror.main(args), 1)
                    self.assertEqual(json.loads(output.getvalue())["error"], expected)
            journal = "\n".join(mirror.journal_tail(self.state_dir, 20))
            self.assertIn("sync_failed " + expected, journal)
            self.assertNotIn("hidden detail", journal)

    def test_sync_staging_errors_leave_the_published_release_and_report_once(self):
        import errno

        self.deploy()
        manifest = self.site_root / "update" / CHANNEL / "v2" / "manifest.json"
        published = (manifest.read_bytes(), mirror.load_state(self.state_dir))
        args = ["--state-dir", str(self.state_dir), "--site-root", str(self.site_root),
                "--lock", str(self.root / "sync.lock"), "sync", "--origin", ORIGIN,
                "--upstream", ORIGIN, "--channel", CHANNEL, "--keyring", str(self.keyring)]
        for code in (errno.ENOSPC, errno.EACCES):
            for journal_available in (True, False):
                with self.subTest(code=code, journal_available=journal_available):
                    before = mirror.journal_tail(self.state_dir, 20)
                    journal = contextlib.nullcontext() if journal_available else mock.patch.object(
                        mirror, "journal", side_effect=OSError(errno.EACCES, "journal denied"))
                    with mock.patch.object(mirror, "write_atomic", side_effect=OSError(code, "private path")), \
                            mock.patch.object(mirror, "_download") as download, journal, \
                            contextlib.redirect_stdout(io.StringIO()) as output:
                        self.assertEqual(mirror.main(args), 1)
                        self.assertEqual(json.loads(output.getvalue()), {
                            "ok": False, "error": "staging_unavailable",
                            "detail": "cannot create sync staging directory",
                        })
                        download.assert_not_called()
                    additions = mirror.journal_tail(self.state_dir, 20)[len(before):]
                    self.assertEqual(len(additions), int(journal_available))
                    if journal_available:
                        self.assertTrue(additions[0].endswith(" sync_failed staging_unavailable"))
                    self.assertEqual((manifest.read_bytes(), mirror.load_state(self.state_dir)), published)

    def test_status_reports_paths_and_journal(self):
        self.deploy()
        result = mirror.op_status(self.arguments((mirror.op_status, {})))
        self.assertTrue(result["configured"])
        self.assertEqual(ORIGIN, result["origin"])
        self.assertEqual(ORIGIN + "/miga/", result["site_url"])
        self.assertEqual(ORIGIN + "/update/%s/v2/manifest.json" % CHANNEL, result["update_url"])
        self.assertIn("publish", "\n".join(result["journal"]))

    def test_status_full_portal_urls_and_capabilities(self):
        self.deploy()
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        result = mirror.op_status(self.arguments((mirror.op_status, {}), service_dir=service))
        self.assertEqual("full", result["site_mode"])
        self.assertEqual(ORIGIN + "/", result["site_url"])
        self.assertEqual(ORIGIN + "/?p=login", result["login_url"])
        self.assertEqual(ORIGIN + "/?p=download", result["download_url"])
        self.assertTrue(result["site_update_supported"])
        self.assertEqual(mirror.PORTAL_SCHEMA_REQUIRED, 8)
        source = Path(mirror.__file__).with_name("miga_portal.py").read_text(encoding="utf-8")
        self.assertIn(f"PORTAL_SCHEMA = {mirror.PORTAL_SCHEMA_REQUIRED}\n", source)
        self.assertEqual(result["portal_schema_required"], 8)
        self.assertEqual(mirror.MODULE_REVISION, "3.5.2")

    def _latest(self, release="1.4.0", sequence=SEQUENCE + 1, manifest_sha="c" * 64):
        return {"channel": CHANNEL, "sequence": sequence, "manifest_sha256": manifest_sha,
                "windows_path": "/update/releases/%s/site/MIGA-%s-site-x64.msi" % (release, release),
                "android_path": "/update/releases/%s/site/MIGA-%s-site.apk" % (release, release)}

    def test_site_update_check_states(self):
        self.deploy()
        args = self.arguments((mirror.op_site_update_check, {"origin": ORIGIN}))
        newer = self._latest()
        with mock.patch.object(mirror, "github_release",
                               return_value=(newer, b"signed", "https://example.org/", set())):
            result = mirror.op_site_update_check(args)
        self.assertEqual("update_available", result["state"])
        self.assertEqual("1.3.40", result["published"]["release"])
        self.assertEqual("1.4.0", result["latest"]["release"])
        equal = self._latest(release="1.3.40", sequence=SEQUENCE)
        with mock.patch.object(mirror, "github_release",
                               return_value=(equal, b"signed", "https://example.org/", set())):
            result = mirror.op_site_update_check(args)
        self.assertEqual("up_to_date", result["state"])
        with mock.patch.object(mirror, "github_release",
                               side_effect=mirror.MirrorError("github_release_missing")):
            with self.assertRaises(mirror.MirrorError) as error:
                mirror.op_site_update_check(args)
        self.assertEqual("github_release_missing", error.exception.code)

    def test_site_update_check_unpublished_and_unconfigured(self):
        args = self.arguments((mirror.op_site_update_check, {"origin": ORIGIN}))
        with self.assertRaises(mirror.MirrorError) as error:
            mirror.op_site_update_check(args)
        self.assertEqual("not_configured", error.exception.code)
        mirror.save_state(self.state_dir, {"schema": 1, "origin": ORIGIN, "channel": CHANNEL,
                                            "enabled": True, "installers": []})
        with mock.patch.object(mirror, "github_release",
                               return_value=(self._latest(), b"signed", "https://example.org/", set())):
            result = mirror.op_site_update_check(args)
        self.assertEqual("not_published", result["state"])
        with mock.patch.object(mirror, "github_release",
                               side_effect=mirror.MirrorError("github_release_missing")):
            result = mirror.op_site_update_check(args)
        self.assertEqual("no_release", result["state"])
        self.assertIsNone(result["published"])

    def test_site_update_pins_confirmed_release(self):
        self.deploy()
        before = mirror.load_state(self.state_dir)
        args = self.arguments((mirror.op_site_update, {
            "origin": ORIGIN, "expected_release": before["release"], "target_manifest_sha256": "c" * 64}))
        original = (self._latest(), b"signed", "https://example.org/", set())
        changed = (self._latest(manifest_sha="d" * 64), b"other", "https://example.org/", set())
        for replies in ([changed], [original, changed]):
            with mock.patch.object(mirror, "github_release", side_effect=replies):
                with self.assertRaises(mirror.MirrorError) as error:
                    mirror.op_site_update(args)
            self.assertEqual("site_changed", error.exception.code)
            self.assertEqual(before, mirror.load_state(self.state_dir))

    def test_site_update_publishes_newer_and_preserves_settings(self):
        self.deploy()
        state = mirror.load_state(self.state_dir)
        state.update(source="folder", enabled=False, runtime_error="restart_failed")
        mirror.save_state(self.state_dir, state)
        msi = b"MSI-1.4.0" * 32
        apk = b"APK-1.4.0" * 32
        manifest = {
            "channel": CHANNEL, "sequence": SEQUENCE + 1, "manifest_sha256": "c" * 64,
            "windows_path": "/update/releases/1.4.0/MIGA-1.4.0-x64.msi",
            "windows_size": len(msi), "windows_sha256": hashlib.sha256(msi).hexdigest(),
            "android_path": "/update/releases/1.4.0/MIGA-1.4.0.apk",
            "android_size": len(apk), "android_sha256": hashlib.sha256(apk).hexdigest(),
            "msp_path": None, "msp_size": None, "msp_sha256": None, "window_notes": "new",
        }
        def fetch(url, destination, limit, timeout=60):
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(msi if url.endswith(".msi") else apk)
        args = self.arguments((mirror.op_site_update, {
            "origin": ORIGIN, "expected_release": "1.3.40",
            "expected_manifest_sha256": state["manifest_sha256"]}))
        with mock.patch.object(mirror, "github_release",
                               return_value=(manifest, b"signed-new", "https://example.org/",
                                             {"MIGA-1.4.0-x64.msi", "MIGA-1.4.0.apk"})), \
                mock.patch.object(mirror, "github_fetch", side_effect=fetch), \
                mock.patch.object(mirror, "ensure_timer"), \
                mock.patch.object(mirror, "refresh_service_scripts", return_value="restarted") as refresh:
            result = mirror.op_site_update(args)
        refresh.assert_called_once_with(args, retry_restart=True)
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))
        self.assertEqual("1.4.0", result["release"])
        self.assertEqual("1.3.40", result["previous_release"])
        self.assertFalse(result["up_to_date"])
        after = mirror.load_state(self.state_dir)
        self.assertEqual("folder", after["source"])
        self.assertFalse(after["enabled"])
        self.assertEqual(ORIGIN, after["origin"])
        self.assertEqual(CHANNEL, after["channel"])
        self.assertEqual("1.4.0", after["release"])

    def test_site_update_refuses_changed_or_current_site(self):
        self.deploy()
        before = mirror.load_state(self.state_dir)
        equal = self._latest(release="1.3.40", sequence=SEQUENCE)
        args = self.arguments((mirror.op_site_update, {
            "origin": ORIGIN, "expected_release": "1.3.40",
            "expected_manifest_sha256": before["manifest_sha256"]}))
        with mock.patch.object(mirror, "github_release",
                               return_value=(equal, b"signed", "https://example.org/", set())):
            result = mirror.op_site_update(args)
        self.assertTrue(result["up_to_date"])
        self.assertEqual(before, mirror.load_state(self.state_dir))
        wrong = self.arguments((mirror.op_site_update, {
            "origin": ORIGIN, "expected_release": "1.3.39",
            "expected_manifest_sha256": before["manifest_sha256"]}))
        with mock.patch.object(mirror, "github_release") as release:
            with self.assertRaises(mirror.MirrorError) as error:
                mirror.op_site_update(wrong)
            release.assert_not_called()
        self.assertEqual("site_changed", error.exception.code)
        self.assertEqual(before, mirror.load_state(self.state_dir))

    def test_site_update_up_to_date_clears_runtime_error(self):
        self.deploy()
        state = mirror.load_state(self.state_dir)
        mirror.save_state(self.state_dir, dict(state, runtime_error="restart_failed"))
        equal = self._latest(release="1.3.40", sequence=SEQUENCE)
        args = self.arguments((mirror.op_site_update, {
            "origin": ORIGIN, "expected_release": "1.3.40",
            "expected_manifest_sha256": state["manifest_sha256"]}))
        with mock.patch.object(mirror, "github_release",
                               return_value=(equal, b"signed", "https://example.org/", set())), \
                mock.patch.object(mirror, "refresh_service_scripts", return_value="current"):
            result = mirror.op_site_update(args)
        self.assertTrue(result["up_to_date"])
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))

    def test_publish_accepts_manage_service_and_prepares_runtime(self):
        """B3/B4: `publish --manage-service` must work and prepare a runnable runtime."""
        parser = mirror.build_parser()
        arguments = parser.parse_args([
            "--service-dir", str(self.root / "service"),
            "--unit-dir", str(self.root / "units"),
            "--run-user", "miga-site",
            "--site-port", "1443",
            "--site-root", str(self.site_root),
            "--tls-dir", str(self.root / "tls-runtime"),
            "publish", "--origin", ORIGIN, "--channel", CHANNEL,
            "--staging", str(self.staging), "--manage-service",
        ])
        # Regression: the publish namespace previously missed site_port -> AttributeError.
        self.assertEqual(1443, arguments.site_port)
        self.assertTrue(arguments.manage_service)
        self.assertEqual("publish", arguments.operation)

        # The static service runtime: readable script, group-only TLS key, unit with the copy.
        tls = self.root / "tls-runtime"
        tls.mkdir(parents=True, exist_ok=True)
        (tls / "cert.pem").write_bytes(b"test certificate")
        (tls / "key.pem").write_bytes(b"test private key")
        (self.site_root / "miga").mkdir(parents=True, exist_ok=True)
        (self.site_root / "miga" / "index.html").write_bytes(b"<html></html>")
        prepared = mirror.prepare_site_runtime(arguments)
        script = self.root / "service" / "miga-site.py"
        self.assertTrue(script.is_file())
        self.assertTrue(os.stat(script).st_mode & 0o004, "service script must be world-readable")
        self.assertTrue(os.stat(script.parent).st_mode & 0o001, "service dir must be traversable")
        self.assertTrue(os.stat(tls / "key.pem").st_mode & 0o040, "TLS key must be group-readable")
        unit = (self.root / "units" / "miga-site.service").read_text(encoding="utf-8")
        self.assertIn("ExecStart=/usr/bin/python3 %s" % script, unit)
        self.assertIn("User=miga-site", unit)
        self.assertIn("--port 1443", unit)
        self.assertNotIn("Conflicts=nothing", unit)
        self.assertIn("ReadOnlyPaths=%s" % script.parent, unit)
        self.assertEqual(str(script), prepared["service_script"])
        self.assertEqual("miga-site", prepared["run_user"])

        arguments.nginx = True
        public = self.site_root / "miga"
        public.chmod(0o700)
        mirror.prepare_site_runtime(arguments)
        self.assertEqual(0o755, public.stat().st_mode & 0o777)

    def test_run_user_access_is_fail_closed(self):
        """P2 §5.3: the service account must be able to traverse/read the script and TLS key."""
        key = self.root / "tls-access" / "key.pem"
        key.parent.mkdir(parents=True, exist_ok=True)
        key.write_bytes(b"key")
        mirror._verify_run_user_access([key], "miga-site", probe=lambda path: True)
        with self.assertRaises(mirror.MirrorError) as raised:
            mirror._verify_run_user_access([key], "miga-site", probe=lambda path: False)
        self.assertEqual("site_permissions_invalid", raised.exception.code)

    def test_prepare_runtime_checks_tls_paths_as_run_user(self):
        """The runtime preparation asks the run-user probe about the TLS dir/cert/key."""
        seen = []

        def probe(path):
            seen.append(str(path))
            return True

        parser = mirror.build_parser()
        arguments = parser.parse_args([
            "--service-dir", str(self.root / "service-probe"),
            "--unit-dir", str(self.root / "units-probe"),
            "--site-root", str(self.site_root),
            "--tls-dir", str(self.root / "tls-probe"),
            "--run-user", "miga-site",
            "publish", "--origin", ORIGIN, "--staging", str(self.staging),
        ])
        tls = self.root / "tls-probe"
        tls.mkdir(parents=True, exist_ok=True)
        (tls / "cert.pem").write_bytes(b"cert")
        (tls / "key.pem").write_bytes(b"key")
        (self.site_root / "miga").mkdir(parents=True, exist_ok=True)
        (self.site_root / "miga" / "index.html").write_bytes(b"<html></html>")
        setattr(arguments, "access_probe", probe)
        prepared = mirror.prepare_site_runtime(arguments)
        self.assertTrue(prepared["service_script"].endswith("miga-site.py"))
        joined = "\n".join(seen)
        self.assertIn(str(tls), joined, "TLS directory must be checked for traversal")
        self.assertIn(str(tls / "key.pem"), joined, "TLS private key must be checked for read")

    def test_install_service_reports_published_and_service_state_separately(self):
        """P2 §5.4: a missing systemd must not hide that the release was published."""
        parser = mirror.build_parser()
        arguments = parser.parse_args([
            "--service-dir", str(self.root / "service-install"),
            "--unit-dir", str(self.root / "units-install"),
            "--site-root", str(self.site_root),
            "--tls-dir", str(self.root / "tls-install"),
            "publish", "--origin", ORIGIN, "--staging", str(self.staging), "--manage-service",
        ])
        tls = self.root / "tls-install"
        tls.mkdir(parents=True, exist_ok=True)
        (tls / "cert.pem").write_bytes(b"cert")
        (tls / "key.pem").write_bytes(b"key")
        setattr(arguments, "access_probe", lambda path: True)
        # On this developer host systemd/root are unavailable: the runtime is prepared but the
        # service is reported as not started with an explicit reason (no exception).
        service = mirror._install_service(arguments)
        self.assertIn("service_started", service)
        self.assertFalse(service["service_started"])
        self.assertTrue(service["service_error"])
        result = mirror.op_deploy(self.arguments((mirror.op_deploy, dict(
            origin=ORIGIN, staging=str(self.staging), manage_service=True,
            service_dir=Path(self.root / "service-install"),
            unit_dir=Path(self.root / "units-install"),
            site_root=Path(self.site_root), tls_dir=Path(tls),
            run_user="miga-site", site_port=443,
            access_probe=lambda path: True,
        ))))
        self.assertTrue(result["ok"])
        self.assertTrue(result["published"])
        self.assertIn("service", result)
        self.assertFalse(result["service"]["service_started"])

    def test_site_server_has_single_post_handler(self):
        """P2 §5.3: no duplicate do_POST definitions (dead code)."""
        source = (HERE / "miga-site.py").read_text(encoding="utf-8")
        self.assertEqual(1, source.count("def do_POST"), "duplicate do_POST handler returned")

    def test_deploy_accepts_manage_service_and_site_port_after_subcommand(self):
        """B4: both syntaxes are accepted and reach the same namespace fields."""
        parser = mirror.build_parser()
        arguments = parser.parse_args([
            "deploy", "--origin", ORIGIN, "--channel", CHANNEL,
            "--staging", str(self.staging), "--manage-service", "--site-port", "18443",
        ])
        self.assertEqual(18443, arguments.site_port)
        self.assertTrue(arguments.manage_service)

    def test_site_bundle_sequence_must_equal_manifest_sequence(self):
        """B6: the publisher VPS contract is one release counter (bundle == manifest)."""
        private = self.release["private"]
        document = json.loads(self.release["bundle"])
        bundle_payload = json.loads(base64.b64decode(document["payload"]))
        bundle_payload["sequence"] = self.release["payload"]["sequence"] + 1
        stale = self.root / "staging-sequence-mismatch"
        for relative, data in self.release["staging"].items():
            target = stale / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        (stale / "site-bundle.json").write_bytes(
            envelope(bundle_payload, KEY_ID, private))
        with self.assertRaises(mirror.MirrorError) as raised:
            self.deploy(staging=str(stale))
        self.assertEqual("site_bundle_sequence_mismatch", raised.exception.code)

    def test_published_page_links_are_servable_paths(self):
        """B5: every download-page link is a path miga-site.py serves (incl. site/)."""
        self.deploy()
        state = json.loads((self.state_dir / "state.json").read_text(encoding="utf-8"))
        page_html = (self.site_root / "miga" / "index.html").read_text(encoding="utf-8")
        self.assertEqual(2, len(state["installers"]))
        for installer in state["installers"]:
            path = installer["path"]
            self.assertIsNotNone(site.RELEASE_PATH.match(path),
                                 "the static server must route %s" % path)
            self.assertIn(path, page_html)
            self.assertTrue((self.site_root / path.lstrip("/")).is_file())

    def test_signed_manifest_sequence_and_channel(self):
        now = datetime.now(timezone.utc)
        keyring = json.loads(self.keyring.read_text(encoding="utf-8"))
        manifest = mirror.verify_signed_manifest(self.release["manifest"], keyring, now, CHANNEL)
        self.assertEqual(SEQUENCE, manifest["sequence"])
        with self.assertRaises(mirror.MirrorError):
            mirror.verify_signed_manifest(self.release["manifest"], keyring, now, "stable")
        document = json.loads(self.release["manifest"])
        signature = document["signatures"][0]["sig"]
        document["signatures"][0]["sig"] = ("A" if signature[0] != "A" else "B") + signature[1:]
        tampered = json.dumps(document, separators=(",", ":")).encode("utf-8")
        with self.assertRaises((mirror.MirrorError, mv.VerifyError)):
            mirror.verify_signed_manifest(tampered, keyring, now, CHANNEL)

    def test_push_full_portal_saves_full_portal_and_refreshes_runtime(self):
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        for name in mirror.SERVICE_SCRIPT_FILES:
            (service / name).write_text("old runtime without script-src")
        self.deploy(service_dir=service)
        state = mirror.load_state(self.state_dir)
        self.assertTrue(state["full_portal"])
        page_html = (self.site_root / "miga" / "index.html").read_text(encoding="utf-8")
        self.assertIn('aria-label="Адрес каталога правил" value="https://vps.miga.test"', page_html)
        self.assertNotIn("Официальный каталог правил", page_html)
        for name in mirror.SERVICE_SCRIPT_FILES:
            self.assertEqual((HERE / name).read_bytes(), (service / name).read_bytes())
        runtime = (service / "miga-site.py").read_text(encoding="utf-8")
        self.assertIn("SCRIPT_SOURCE", runtime)
        self.assertIn("<script>" + page.COPY_SCRIPT + "</script>", page_html)
        spec = importlib.util.spec_from_file_location("refreshed_site", service / "miga-site.py")
        refreshed = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(refreshed)
        self.assertEqual(refreshed.SCRIPT_SOURCE, page.script_source())
        self.assertIn("script-src", (service / "miga-site.py").read_text(encoding="utf-8"))

    def test_pull_msp_manifest_does_not_duplicate_windows_rows(self):
        msi, apk, msp = b"MSI" * 64, b"APK" * 64, b"MSP" * 64
        manifest = {
            "channel": CHANNEL, "sequence": SEQUENCE + 1, "manifest_sha256": "e" * 64,
            "windows_path": "/update/releases/1.3.41/MIGA-1.3.41-x64.msi",
            "windows_size": len(msi), "windows_sha256": hashlib.sha256(msi).hexdigest(),
            "android_path": "/update/releases/1.3.41/MIGA-1.3.41.apk",
            "android_size": len(apk), "android_sha256": hashlib.sha256(apk).hexdigest(),
            "msp_path": "/update/releases/1.3.41/MIGA-1.3.41.msp",
            "msp_size": len(msp), "msp_sha256": hashlib.sha256(msp).hexdigest(),
            "window_notes": "msp release",
        }
        def fetch(url, destination, limit, timeout=60):
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(msi if url.endswith(".msi") else apk if url.endswith(".apk") else msp)
        args = self.arguments((mirror.op_sync, {
            "folder": None, "scheduled": False, "check_only": False}))
        with mock.patch.object(mirror, "github_release",
                               return_value=(manifest, b"signed-msp", "https://example.org/",
                                             {"MIGA-1.3.41-x64.msi", "MIGA-1.3.41.apk",
                                              "MIGA-1.3.41.msp"})), \
                mock.patch.object(mirror, "github_fetch", side_effect=fetch), \
                mock.patch.object(mirror, "ensure_timer"):
            result = mirror.sync_locked(args, ORIGIN, mirror.GITHUB_ORIGIN, github=True)
        self.assertEqual("1.3.41", result["release"])
        state = mirror.load_state(self.state_dir)
        self.assertEqual(["windows", "android"],
                         [item["platform"] for item in state["installers"]])
        import miga_portal as portal_module
        rows = portal_module.download_rows(state)
        self.assertEqual(["windows", "android"], [row["platform"] for row in rows])
        self.assertTrue(rows[0]["url"].endswith(".msi"))
        self.assertTrue(rows[1]["url"].endswith(".apk"))

    def test_failed_publication_keeps_old_runtime_scripts(self):
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        old = {}
        for name in mirror.SERVICE_SCRIPT_FILES:
            old[name] = ("old " + name).encode()
            (service / name).write_bytes(old[name])
        with mock.patch.object(mirror, "publish_release",
                               side_effect=mirror.MirrorError("publish_failed")):
            with self.assertRaises(mirror.MirrorError):
                self.deploy(service_dir=service)
        for name, data in old.items():
            self.assertEqual(data, (service / name).read_bytes())

    def test_runtime_refresh_error_is_visible_in_state_and_status(self):
        self.deploy()
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        args = self.arguments((mirror.op_status, {}), service_dir=service)
        with mock.patch.object(mirror, "refresh_service_scripts",
                               side_effect=mirror.MirrorError("site_permissions_invalid")):
            self.assertEqual("site_permissions_invalid", mirror.refresh_runtime_safe(args))
        self.assertEqual("site_permissions_invalid",
                         mirror.load_state(self.state_dir)["runtime_error"])
        status = mirror.op_status(args)
        self.assertEqual("site_permissions_invalid", status["runtime_error"])
        journal = (self.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("site_runtime site_permissions_invalid", journal)
        with mock.patch.object(mirror, "refresh_service_scripts", return_value="current"):
            self.assertEqual("current", mirror.refresh_runtime_safe(args))
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))

    def test_runtime_restart_failure_is_not_success(self):
        self.deploy()
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        for name in mirror.SERVICE_SCRIPT_FILES:
            (service / name).write_text("old runtime")
        args = self.arguments((mirror.op_status, {}), service_dir=service)
        run = mock.Mock(return_value=mock.Mock(returncode=1))
        with mock.patch.object(mirror, "_systemd_running", return_value=True), \
                mock.patch("subprocess.run", run):
            self.assertEqual("restart_failed", mirror.refresh_runtime_safe(args))
            for name in mirror.SERVICE_SCRIPT_FILES:
                self.assertEqual((mirror.HERE / name).read_bytes(), (service / name).read_bytes())
            # Files are now current, but the service was NOT restarted. A second check
            # must retry systemctl instead of treating "current" as recovery.
            self.assertEqual("restart_failed", mirror.refresh_runtime_safe(args))
            self.assertEqual(2, run.call_count)
            self.assertEqual("restart_failed", mirror.load_state(self.state_dir)["runtime_error"])
            self.assertEqual("restart_failed", mirror.op_status(args)["runtime_error"])
            run.return_value = mock.Mock(returncode=0)
            self.assertEqual("restarted", mirror.refresh_runtime_safe(args))
            self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))
        self.assertEqual(4, run.call_count)
        journal = (self.state_dir / "journal.log").read_text(encoding="utf-8")
        self.assertIn("site_runtime restart_failed", journal)

    def test_restart_requires_active_service(self):
        self.deploy()
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        for name in mirror.SERVICE_SCRIPT_FILES:
            (service / name).write_text("old runtime")
        args = self.arguments((mirror.op_status, {}), service_dir=service)
        # try-restart returns success, but is-active says the unit did not come up.
        inactive = [mock.Mock(returncode=0), mock.Mock(returncode=3)]
        with mock.patch.object(mirror, "_systemd_running", return_value=True), \
                mock.patch("subprocess.run", side_effect=inactive):
            self.assertEqual("restart_failed", mirror.refresh_runtime_safe(args))
        self.assertEqual("restart_failed", mirror.load_state(self.state_dir)["runtime_error"])
        # The retry path also must not accept try-restart without an active unit.
        with mock.patch.object(mirror, "_systemd_running", return_value=True), \
                mock.patch("subprocess.run", side_effect=inactive):
            self.assertEqual("restart_failed", mirror.refresh_runtime_safe(args))
        self.assertEqual("restart_failed", mirror.load_state(self.state_dir)["runtime_error"])
        # Only confirmed active after the restart clears the warning.
        with mock.patch.object(mirror, "_systemd_running", return_value=True), \
                mock.patch("subprocess.run", side_effect=[mock.Mock(returncode=0), mock.Mock(returncode=0)]):
            self.assertEqual("restarted", mirror.refresh_runtime_safe(args))
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))

    def test_restart_confirms_active_after_updated_scripts(self):
        self.deploy()
        service = self.root / "service"
        service.mkdir()
        (service / "portal-host").write_text("vps.miga.test")
        for name in mirror.SERVICE_SCRIPT_FILES:
            (service / name).write_text("old runtime")
        args = self.arguments((mirror.op_status, {}), service_dir=service)
        with mock.patch.object(mirror, "_systemd_running", return_value=True), \
                mock.patch("subprocess.run", side_effect=[mock.Mock(returncode=0), mock.Mock(returncode=0)]) as run:
            self.assertEqual("updated", mirror.refresh_runtime_safe(args))
            self.assertEqual(2, run.call_count)
        self.assertNotIn("runtime_error", mirror.load_state(self.state_dir))


class PageTests(unittest.TestCase):
    def state(self, **overrides) -> dict:
        state = {
            "schema": 1, "enabled": True, "origin": ORIGIN, "host": "vps.miga.test",
            "channel": CHANNEL, "release": RELEASE, "previous_release": "1.3.39",
            "mode": "push", "generated_at": "2026-12-07T10:00:00Z",
            "notes_ru": "Заметки\nВторой абзац",
            "installers": [
                {"platform": "windows", "name": "MIGA-1.3.40-site-x64.msi", "release": RELEASE,
                 "size": 85_000_000, "sha256": "a" * 64,
                 "path": "/update/releases/1.3.40/site/MIGA-1.3.40-site-x64.msi"},
                {"platform": "android", "name": "MIGA-1.3.40-site.apk", "release": RELEASE,
                 "size": 23_000_000, "sha256": "b" * 64,
                 "path": "/update/releases/1.3.40/site/MIGA-1.3.40-site.apk"},
            ],
        }
        state.update(overrides)
        return state

    def test_push_page(self):
        html = page.render(self.state())
        self.assertIn("MIGA — скачать", html)
        self.assertIn("Версия 1.3.40", html)
        self.assertIn("вводить адрес вручную не нужно", html)
        self.assertIn("81 МБ", html)
        self.assertIn("22 МБ", html)
        self.assertIn("a" * 64, html)
        self.assertIn("Официальный сайт MIGA", html)
        self.assertIn("не запрашивает пароли", html)
        # D19: the disclosure title says that it expands.
        self.assertIn("<summary>SHA-256 файлов (раскрывается)</summary>", html)
        self.assertIn("Предыдущая версия 1.3.39 сохранена только для ручной установки", html)
        self.assertEqual(1, html.lower().count("<script"))
        self.assertIn(page.COPY_SCRIPT, html)
        self.assertIn("Списки правил", html)
        self.assertIn("Обновление приложения", html)
        self.assertNotIn("http://", html.replace("https://", ""))
        self.assertNotIn("<form", html.lower())

    def test_share_cards_and_copy_script(self):
        full = page.render(self.state(origin=ORIGIN, full_portal=True, enabled=True))
        self.assertIn('aria-label="Адрес каталога правил" value="https://vps.miga.test"', full)
        self.assertIn('href="https://vps.miga.test/"', full)
        self.assertIn('aria-label="Адрес обновлений MIGA" value="https://vps.miga.test"', full)
        self.assertIn('href="https://vps.miga.test/miga/"', full)
        self.assertIn("Списки правил", full)
        self.assertIn("Настройки → Источник правил", full)
        self.assertIn("Настройки → Обновления → Изменить источник…", full)
        self.assertIn("<script>" + page.COPY_SCRIPT + "</script>", full)
        self.assertNotIn("Официальный каталог правил", full)
        light = page.render(self.state(origin=ORIGIN, full_portal=False, enabled=True))
        self.assertIn('aria-label="Адрес каталога правил" value="https://45.90.16.221"', light)
        self.assertIn("Официальный каталог правил; для каталога на своём домене", light)
        self.assertIn('aria-label="Адрес обновлений MIGA" value="https://vps.miga.test"', light)
        self.assertTrue(site.SCRIPT_SOURCE.startswith("'sha256-"))
        self.assertEqual(site.SCRIPT_SOURCE, page.script_source())
        empty = page.render(self.state(enabled=False, release=None, full_portal=False))
        self.assertIn("Сайт отключён", empty)
        self.assertIn("share-cards", empty)
        self.assertIn("<script>" + page.COPY_SCRIPT + "</script>", empty)

    def test_pull_page_is_honest(self):
        state = self.state(mode="pull", installers=[])
        html = page.render(state)
        self.assertIn("укажите", html)
        self.assertIn("Изменить источник", html)
        self.assertIn("не настраивают источник обновлений автоматически", html)
        self.assertNotIn("вводить адрес вручную не нужно", html)

    def test_disabled_and_empty_pages(self):
        disabled = page.render(self.state(enabled=False))
        self.assertIn("Сайт отключён", disabled)
        self.assertIn("VPN продолжает работать", disabled)
        # D19: no stale previous-release block without a published release.
        self.assertNotIn("Предыдущая версия", disabled)
        self.assertNotIn("SHA-256 файлов", disabled)
        empty = page.render(self.state(enabled=True, release=None))
        self.assertIn("выпуск ещё не опубликован", empty)
        self.assertNotIn("Скачать для Windows", empty)
        self.assertNotIn("Предыдущая версия", empty)


class StaticSiteTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.openssl = shutil.which("openssl")
        if not cls.openssl:
            for candidate in (r"C:\Program Files\Git\usr\bin\openssl.exe",
                              "/usr/bin/openssl", "/usr/local/bin/openssl"):
                if Path(candidate).exists():
                    cls.openssl = candidate
                    break
        cls.root = Path(tempfile.mkdtemp(prefix="miga-site-test-"))
        cls.tls = cls.root / "tls"
        cls.tls.mkdir(parents=True)
        cls.cert = cls.tls / "cert.pem"
        cls.key = cls.tls / "key.pem"
        if cls.openssl:
            subprocess.run([cls.openssl, "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2",
                            "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost,IP:127.0.0.1",
                            "-keyout", str(cls.key), "-out", str(cls.cert)],
                           check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        cls.www = cls.root / "www"
        (cls.www / "miga").mkdir(parents=True)
        (cls.www / "update" / "qa" / "v2").mkdir(parents=True)
        (cls.www / "update" / "releases" / "1.3.40").mkdir(parents=True)
        (cls.www / "miga" / "index.html").write_bytes(b"<html><body>page</body></html>")
        (cls.www / "update" / "qa" / "v2" / "manifest.json").write_bytes(b'{"schema":1}')
        (cls.www / "update" / "releases" / "1.3.40" / "MIGA-1.3.40-x64.msi").write_bytes(b"msi-bytes")
        (cls.www / "update" / "releases" / "1.3.40" / "MIGA-1.3.40.apk").write_bytes(b"apk-bytes")
        (cls.www / "update" / "releases" / "1.3.40" / "site").mkdir(parents=True, exist_ok=True)
        (cls.www / "update" / "releases" / "1.3.40" / "site" / "MIGA-1.3.40-site-x64.msi").write_bytes(b"site-msi")
        (cls.www / "update" / "releases" / "1.3.40" / "site" / "MIGA-1.3.40-site.apk").write_bytes(b"site-apk")
        (cls.www / "update" / "releases" / "1.3.40" / "secret.txt").write_bytes(b"not served")
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            cls.port = probe.getsockname()[1]
        cls.process = subprocess.Popen(
            [sys.executable, str(HERE / "miga-site.py"), "--root", str(cls.www),
             "--certificate", str(cls.cert), "--private-key", str(cls.key),
             "--listen", "127.0.0.1", "--port", str(cls.port)],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        cls.context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        cls.context.check_hostname = False
        cls.context.verify_mode = ssl.CERT_NONE
        for _ in range(50):
            try:
                with socket.create_connection(("127.0.0.1", cls.port), timeout=0.5):
                    break
            except OSError:
                time.sleep(0.1)

    @classmethod
    def tearDownClass(cls) -> None:
        cls.process.terminate()
        try:
            cls.process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            cls.process.kill()
        shutil.rmtree(cls.root, ignore_errors=True)

    def fetch(self, path: str, method: str = "GET"):
        request = urllib.request.Request("https://127.0.0.1:%d%s" % (self.port, path), method=method)
        return urllib.request.urlopen(request, context=self.context, timeout=5)

    @unittest.skipUnless(os.name == "posix", "site activation requires Linux symlinks")
    def test_site_upgrade_preserves_published_pair(self):
        """Both clients use site-activate. Keep real publication, rollback and HTTPS reads."""
        import miga_portal as portal

        backup = self.root / "before-activation"
        self.www.rename(backup)
        self.addCleanup(backup.rename, self.www)
        self.www.mkdir()
        self.addCleanup(shutil.rmtree, self.www)
        stand = MirrorTestCase()
        stand.setUp()
        self.addCleanup(stand.tearDown)
        stand.site_root = self.www
        stand.deploy()
        published = mirror.load_state(stand.state_dir)
        args = mirror.build_parser().parse_args([
            "--state-dir", str(stand.state_dir), "--site-root", str(self.www),
            "--service-dir", str(stand.root / "service"), "--unit-dir", str(stand.root / "units"),
            "--tls-dir", str(stand.tls_dir), "--lock", str(stand.lock),
            "site-activate", "--expected-revision", "3.5.0"])
        args.service_dir.mkdir()
        (args.service_dir / "site-origin").write_text(ORIGIN)
        previous = stand.root / "previous"
        previous.mkdir()
        (previous / "miga-mirror.py").write_text('MODULE_REVISION = "3.5.0"')
        current = stand.root / "current"
        current.symlink_to(previous)

        def files():
            return {p.relative_to(self.www): p.read_bytes() for p in self.www.rglob("*")
                    if p.is_file() and p.suffix in (".apk", ".msi", ".msp", ".json")}

        before = files()
        def verify():
            self.assertEqual(before, files())
            self.assertEqual(published["installers"], mirror.load_state(stand.state_dir)["installers"])
            with self.fetch("/miga/") as response:
                html = response.read().decode()
            self.assertCountEqual([".msi", ".apk"], [Path(i["path"]).suffix for i in published["installers"]])
            for item in published["installers"]:
                self.assertIn(item["path"], html)
                with self.fetch(item["path"]) as response:
                    data = response.read()
                self.assertEqual(len(before[Path(item["path"].lstrip("/"))]), len(data))
                self.assertEqual(item["sha256"], hashlib.sha256(data).hexdigest())
            with self.fetch("/update/qa/v2/manifest.json") as response:
                self.assertEqual(stand.release["manifest"], response.read())

        verify()
        # Substitute host configuration and systemd only on this temporary stand.
        ready = dict(ready=True, mode="light", packages=[], checks=dict(domain="localhost", tls="valid"))
        connect = socket.create_connection
        context = ssl.create_default_context(cafile=str(self.cert))
        with mock.patch.multiple(mirror, MIRROR_CURRENT=current, DEFAULT_SERVICE_DIR=args.service_dir,
                                 DEFAULT_UNIT_DIR=args.unit_dir, DEFAULT_TLS_DIR=args.tls_dir,
                                 _is_root=lambda: True, _service_active=lambda: True), \
                mock.patch.object(portal, "CURRENT", stand.root / "rules"), \
                mock.patch.object(portal, "preflight", return_value=ready), \
                mock.patch.object(portal, "run"), mock.patch.object(mirror, "prepare_site_runtime"), \
                mock.patch.object(mirror, "refresh_service_scripts", return_value="current"), \
                mock.patch.object(ssl, "create_default_context", return_value=context), \
                mock.patch.object(socket, "create_connection",
                                  side_effect=lambda addr, timeout: connect((addr[0], self.port), timeout)):
            with mock.patch.object(portal, "backfill_portal_state", return_value="page_failed"):
                with self.assertRaisesRegex(mirror.MirrorError, "portal_state_failed"):
                    mirror.op_site(args)
            self.assertEqual(previous, current.resolve())
            self.assertEqual(before, files())
            mirror.op_site(args)
            self.assertEqual(mirror.HERE, current.resolve())
            with self.assertRaisesRegex(mirror.MirrorError, "site_changed"):
                mirror.op_site(args)
        verify()

    def test_qa_then_stable_legacy_disable(self):
        self.check_channels("qa", "stable", legacy=True)

    def test_stable_then_qa_disable(self):
        self.check_channels("stable", "qa", legacy=False)

    def check_channels(self, first, second, legacy):
        # Keep the same running HTTPS process and restore the static fixture.
        backup = self.root / "static-fixture"
        self.www.rename(backup)
        self.addCleanup(backup.rename, self.www)
        self.www.mkdir()
        self.addCleanup(shutil.rmtree, self.www)
        with tempfile.TemporaryDirectory(dir=self.root) as directory:
            root = Path(directory)
            upstream = "https://upstream.example.org"
            args = type("Arguments", (), dict(state_dir=root / "state", site_root=self.www,
                                             lock=root / "lock", keyring=root / "keyring.json",
                                             origin=ORIGIN, upstream=upstream))
            fixture = build_release(datetime.now(timezone.utc))
            args.keyring.write_text(json.dumps(fixture["keyring"]), encoding="utf-8")
            files = fixture["staging"]
            paths = {channel: "/update/%s/v2/manifest.json" % channel for channel in (first, second)}

            def download(url, destination, limit):
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_bytes(files[url[len(upstream) + 1:]])

            signed = {}

            def sync(channel, sequence):
                args.channel = channel
                payload = dict(fixture["payload"], channel=channel, sequence=sequence)
                if (channel, sequence) not in signed:
                    signed[channel, sequence] = envelope(payload, KEY_ID, fixture["private"])
                files[paths[channel][1:]] = signed[channel, sequence]
                return mirror.op_sync(args)

            def check(enabled):
                for path in paths.values():
                    if enabled:
                        with self.fetch(path) as response:
                            self.assertEqual(files[path[1:]], response.read())
                    else:
                        for method in ("GET", "HEAD"):
                            with self.assertRaises(urllib.error.HTTPError) as error:
                                self.fetch(path, method)
                            self.assertEqual(404, error.exception.code)

            # No service commands or signals to the VPN daemon are allowed.
            with mock.patch.object(mirror, "_download", download), \
                    mock.patch.object(subprocess, "Popen", side_effect=AssertionError("service command")), \
                    mock.patch.object(os, "kill", side_effect=AssertionError("process signal")):
                sync(first, SEQUENCE)
                sync(second, SEQUENCE + 1)
                check(True)
                if legacy:
                    state = mirror.load_state(args.state_dir)
                    state.pop("publications")
                    mirror.save_state(args.state_dir, state)
                    replace = os.replace

                    def interrupt(source, target):
                        if source == self.www / paths[second][1:]:
                            raise OSError("interrupted after the first rename")
                        replace(source, target)

                    with mock.patch.object(os, "replace", interrupt):
                        with self.assertRaises(mirror.MirrorError):
                            mirror.op_disable(args)
                    check(False)
                for _ in range(2):
                    mirror.op_disable(args)
                    check(False)
                self.assertTrue(sync(first, SEQUENCE)["up_to_date"])
                public = self.www / paths[first][1:]
                hidden = public.with_suffix(".json.disabled")
                public.write_bytes(b"stale")
                check(False)
                mirror.op_disable(args)
                hidden.write_bytes(b"damaged")
                with self.assertRaises(mirror.MirrorError):
                    mirror.op_enable(args)
                check(False)
                signed[first, SEQUENCE] = envelope(dict(fixture["payload"], channel=first),
                                                   KEY_ID, fixture["private"])
                original = files[paths[first][1:]]
                with self.assertRaises(mirror.MirrorError):
                    sync(first, SEQUENCE)
                signed[first, SEQUENCE] = original
                self.assertTrue(sync(first, SEQUENCE)["recovered"])
                check(False)
                for _ in range(2):
                    mirror.op_enable(args)
                    check(True)
                mirror.op_disable(args)
                sync(first, SEQUENCE + 2)
                check(False)
                mirror.op_enable(args)
                check(True)
                self.assertEqual(0o600, mirror.state_path(args.state_dir).stat().st_mode & 0o777)
                self.assertEqual(0o644, public.stat().st_mode & 0o777)

    def test_page_and_manifest(self):
        with self.fetch("/miga/") as response:
            self.assertEqual(200, response.status)
            self.assertEqual("no-store", response.headers["Cache-Control"])
            self.assertEqual("text/html; charset=utf-8", response.headers["Content-Type"])
            self.assertEqual("nosniff", response.headers["X-Content-Type-Options"])
        with self.fetch("/update/qa/v2/manifest.json") as response:
            self.assertEqual(200, response.status)
            self.assertEqual("no-store", response.headers["Cache-Control"])
            self.assertEqual('{"schema":1}', response.read().decode())

    def test_release_cache_and_mime(self):
        with self.fetch("/update/releases/1.3.40/MIGA-1.3.40-x64.msi") as response:
            self.assertEqual(200, response.status)
            self.assertEqual("public, max-age=31536000, immutable", response.headers["Cache-Control"])
            self.assertEqual("application/x-msi", response.headers["Content-Type"])
        with self.fetch("/update/releases/1.3.40/MIGA-1.3.40.apk") as response:
            self.assertEqual("application/vnd.android.package-archive", response.headers["Content-Type"])

    def test_push_page_installer_links_are_served(self):
        """B5: both personalized installer buttons of the push page answer 200."""
        for name in ("MIGA-1.3.40-site-x64.msi", "MIGA-1.3.40-site.apk"):
            with self.subTest(name=name):
                with self.fetch("/update/releases/1.3.40/site/" + name) as response:
                    self.assertEqual(200, response.status)
                    self.assertEqual("public, max-age=31536000, immutable",
                                     response.headers["Cache-Control"])
        with self.fetch("/update/releases/1.3.40/site/MIGA-1.3.40-site-x64.msi") as response:
            self.assertEqual("application/x-msi", response.headers["Content-Type"])
        with self.assertRaises(urllib.error.HTTPError) as raised:
            self.fetch("/update/releases/1.3.40/site/../MIGA-1.3.40-x64.msi")
        self.assertEqual(404, raised.exception.code)

    def test_head_and_methods(self):
        with self.fetch("/update/qa/v2/manifest.json", method="HEAD") as response:
            self.assertEqual(200, response.status)
            self.assertEqual("", response.read().decode())
        with self.assertRaises(urllib.error.HTTPError) as raised:
            self.fetch("/update/qa/v2/manifest.json", method="POST")
        self.assertEqual(405, raised.exception.code)
        with self.assertRaises(urllib.error.HTTPError) as raised_trace:
            self.fetch("/miga/", method="TRACE")
        self.assertEqual(405, raised_trace.exception.code)

    def test_not_found_and_no_listing(self):
        for path in ("/", "/update/releases/1.3.40/", "/update/releases/1.3.40/secret.txt",
                     "/miga/index.html/../..", "/update/qa/manifest.json"):
            with self.subTest(path=path):
                with self.assertRaises(urllib.error.HTTPError) as raised:
                    self.fetch(path)
                self.assertEqual(404, raised.exception.code)

    def test_three_publications_https_inventory(self):
        # Use a separate web subtree snapshot so the other live HTTPS cases keep their fixtures.
        backup = self.root / "before-series"
        self.www.rename(backup)
        self.addCleanup(backup.rename, self.www)
        self.addCleanup(shutil.rmtree, self.www, True)
        stand = MirrorTestCase()
        stand.setUp()
        self.addCleanup(stand.tearDown)
        stand.site_root = self.www
        for index in (0, 1, 2):
            version = "1.3.%d" % (40 + index)
            with mock.patch.dict(globals(), RELEASE=version, SEQUENCE=SEQUENCE + index):
                fixture = build_release(datetime.now(timezone.utc))
            stand.keyring.write_text(json.dumps(fixture["keyring"]))
            for relative, data in fixture["staging"].items():
                target = stand.staging / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(data)
            for attempt in range(2):
                stand.deploy()
                state = mirror.load_state(stand.state_dir)
                files = [p for p in self.www.glob("update/releases/*/site/*") if p.is_file()]
                self.assertCountEqual([".apk", ".msi"], [p.suffix for p in files])
                self.assertEqual({version}, {p.parent.parent.name for p in files})
                self.assertEqual(sum(p.stat().st_size for p in files), sum(i["size"] for i in state["installers"]))
                self.assertFalse(list(self.www.rglob(".*")))
                with self.fetch("/miga/") as response:
                    html = response.read().decode()
                for item in state["installers"] + state["shared"]:
                    if "/site/" in item["path"]:
                        self.assertIn(item["path"], html)
                    with self.fetch(item["path"]) as response:
                        raw = response.read()
                    self.assertEqual(item["size"], len(raw))
                    self.assertEqual(item["sha256"], hashlib.sha256(raw).hexdigest())
                print("MIGA-23", version, attempt, [(p.name, p.stat().st_size, mirror.sha256_file(p)) for p in files])

    def test_tls_minimum_version(self):
        strict = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        strict.check_hostname = False
        strict.verify_mode = ssl.CERT_NONE
        strict.minimum_version = ssl.TLSVersion.TLSv1_2
        with socket.create_connection(("127.0.0.1", self.port), timeout=5) as connection:
            with strict.wrap_socket(connection) as tls:
                self.assertIn(tls.version(), ("TLSv1.2", "TLSv1.3"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
