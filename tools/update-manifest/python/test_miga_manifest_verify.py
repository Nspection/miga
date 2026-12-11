#!/usr/bin/env python3
"""Cross-language parity tests for the MIGA update manifest verifier.

The vectors in tools/update-manifest/testdata-v2 are frozen in git and are verified by
three independent implementations:
  * .NET  (Miga.UpdateManifest tests: "v2 ..." cases),
  * Kotlin (miga_android unit test UpdateManifestV2Test),
  * Python (this file).
The parity assertion is that all three agree on the canonical payload bytes and on the
manifest/payload SHA-256 values recorded in testdata-v2/vectors.json.

Run: python tools/update-manifest/python/test_miga_manifest_verify.py
"""

from __future__ import annotations

import hashlib
import json
import os
import sys
import unittest
from datetime import datetime, timezone

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import miga_manifest_verify as verifier  # noqa: E402

TESTDATA = os.path.normpath(os.path.join(HERE, "..", "testdata-v2"))
ORIGIN = "https://miga-updates.example"
NOW = datetime(2026, 12, 7, 12, 0, 0, tzinfo=timezone.utc)

WINDOWS_CONTEXT = {
    "platform": "windows",
    "channel": "qa",
    "installed_version": "1.3.38",
    "os_build": 19045,
}
ANDROID_CONTEXT = {
    "platform": "android",
    "channel": "qa",
    "installed_version": "1.3.39-qa",
    "installed_version_code": 28,
    "sdk": 34,
    "application_id": "org.miga.android",
}


def read(relative: str) -> bytes:
    with open(os.path.join(TESTDATA, relative), "rb") as stream:
        return stream.read()


def load_json(relative: str):
    with open(os.path.join(TESTDATA, relative), "r", encoding="utf-8") as stream:
        return json.load(stream)


class ManifestVerifierTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.keyring = load_json("keyring.json")
        cls.vectors = load_json("vectors.json")

    def verify(self, name: str, context: dict, origin: str | None = ORIGIN,
               saved_sequence: int | None = None):
        return verifier.verify_manifest(read("manifests/" + name), self.keyring, context, NOW,
                                       origin, saved_sequence)

    def assert_ok(self, result) -> None:
        self.assertEqual("ok", result.outcome, f"{result.code} {result.detail}")
        self.assertEqual("OK", result.code)

    def assert_failed(self, result, code: str) -> None:
        self.assertEqual("failed", result.outcome, f"expected {code}, got {result.outcome} {result.code}")
        self.assertEqual(code, result.code, result.detail)

    # ---- parity with .NET and Kotlin -------------------------------------------------
    def test_vectors_match_envelope(self):
        manifest = read("manifests/windows-v2-valid.json")
        self.assertEqual(self.vectors["manifest_sha256"], hashlib.sha256(manifest).hexdigest(),
                         "manifest sha256 must match vectors.json (.NET/Python parity)")
        envelope = verifier.parse_envelope(manifest)
        self.assertEqual(self.vectors["payload_sha256"], hashlib.sha256(envelope.payload).hexdigest(),
                         "payload sha256 must match vectors.json (.NET/Python parity)")
        self.assertEqual(verifier.canonicalize(json.loads(envelope.payload)).encode(), envelope.payload,
                         "payload must be canonical in all implementations")

    def test_vectors_resolve_to_expected_origin(self):
        result = self.verify("windows-v2-valid.json", WINDOWS_CONTEXT)
        self.assert_ok(result)
        self.assertEqual(self.vectors["windows_path"], "/update/releases/1.3.40/MIGA-1.3.40-x64.msi")
        self.assertEqual(ORIGIN + self.vectors["windows_path"], result.artifact["url"])
        self.assertEqual(self.vectors["sequence"], result.payload.sequence)
        self.assertEqual(self.vectors["key_id"], result.payload.key_id)

    # ---- positive paths --------------------------------------------------------------
    def test_windows_msi(self):
        result = self.verify("windows-v2-valid.json", WINDOWS_CONTEXT)
        self.assert_ok(result)
        self.assertEqual("msi", result.artifact["kind"])

    def test_windows_msp(self):
        context = dict(WINDOWS_CONTEXT, installed_version="1.3.39")
        result = self.verify("windows-v2-valid.json", context)
        self.assert_ok(result)
        self.assertEqual("msp", result.artifact["kind"])
        self.assertEqual("1.3.39", result.artifact["base_version"])

    def test_android(self):
        result = self.verify("windows-v2-valid.json", ANDROID_CONTEXT)
        self.assert_ok(result)
        self.assertEqual("apk", result.artifact["kind"])
        self.assertEqual(ORIGIN + "/update/releases/1.3.40/MIGA-1.3.40.apk", result.artifact["url"])

    def test_sequence_newer_passes(self):
        result = self.verify("windows-v2-sequence-101.json", WINDOWS_CONTEXT, saved_sequence=100)
        self.assert_ok(result)

    # ---- negative paths --------------------------------------------------------------
    def test_tampered_payload(self):
        self.assert_failed(self.verify("windows-v2-tampered.json", WINDOWS_CONTEXT), "UPD_SIG_INVALID")

    def test_bad_signature(self):
        self.assert_failed(self.verify("windows-v2-bad-signature.json", WINDOWS_CONTEXT), "UPD_SIG_INVALID")

    def test_unknown_key(self):
        self.assert_failed(self.verify("windows-v2-unknown-key.json", WINDOWS_CONTEXT), "UPD_KEY_UNKNOWN")

    def test_revoked_manifest(self):
        self.assert_failed(self.verify("windows-v2-revoked.json", WINDOWS_CONTEXT), "UPD_REVOKED")

    def test_revoked_key(self):
        self.assert_failed(self.verify("windows-v2-revoked-key.json", WINDOWS_CONTEXT), "UPD_KEY_REVOKED")

    def test_expired(self):
        self.assert_failed(self.verify("windows-v2-expired.json", WINDOWS_CONTEXT), "UPD_EXPIRED")

    def test_downgrade(self):
        context = dict(WINDOWS_CONTEXT, installed_version="1.3.39")
        self.assert_failed(self.verify("windows-v2-downgrade.json", context), "UPD_DOWNGRADE")

    def test_channel_mismatch(self):
        context = dict(WINDOWS_CONTEXT, channel="stable")
        self.assert_failed(self.verify("windows-v2-valid.json", context), "UPD_CHANNEL")

    def test_sequence_replay(self):
        self.assert_failed(self.verify("windows-v2-valid.json", WINDOWS_CONTEXT, saved_sequence=100),
                           "UPD_SEQUENCE")
        self.assert_failed(self.verify("windows-v2-sequence-99.json", WINDOWS_CONTEXT, saved_sequence=100),
                           "UPD_SEQUENCE")

    def test_android_only_is_no_update(self):
        result = self.verify("windows-v2-android-only.json", WINDOWS_CONTEXT)
        self.assertEqual("no_update", result.outcome)
        self.assertEqual("UPD_PLATFORM", result.code)

    def test_path_attacks(self):
        for name in ("windows-v2-path-traversal.json", "windows-v2-path-encoded.json",
                     "windows-v2-path-absolute-url.json", "windows-v2-path-backslash.json",
                     "windows-v2-path-query.json", "windows-v2-path-double-slash.json",
                     "windows-v2-path-wrong-extension.json", "windows-v2-path-outside-prefix.json"):
            with self.subTest(name=name):
                self.assert_failed(self.verify(name, WINDOWS_CONTEXT), "UPD_SCHEMA")

    def test_origin_validation(self):
        for origin in ("http://miga-updates.example", "https://miga-updates.example/update",
                       "https://user@miga-updates.example", "https://127.0.0.1",
                       "https://192.168.1.10", "https://miga-updates.example:8443"):
            with self.subTest(origin=origin):
                self.assert_failed(self.verify("windows-v2-valid.json", WINDOWS_CONTEXT, origin=origin),
                                   "UPD_URL")

    def test_schema1_payload_rejected_by_v2_only_client(self):
        # A MIGA-1 client reads schema 2 only; the frozen v1 vector is parsed by the same
        # module but must be rejected for the v2 code path because it carries a URL.
        legacy = os.path.join(TESTDATA, "..", "testdata", "manifests", "windows-valid.json")
        if not os.path.exists(legacy):
            self.skipTest("legacy v1 testdata is not present")
        with open(legacy, "rb") as stream:
            manifest = stream.read()
        result = verifier.verify_manifest(manifest, self.keyring, WINDOWS_CONTEXT, NOW, ORIGIN)
        self.assertEqual("failed", result.outcome)
        self.assertIn(result.code, ("UPD_KEY_UNKNOWN", "UPD_ENVELOPE", "UPD_SCHEMA"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
