#!/usr/bin/env python3
"""MIGA update manifest verifier (Python 3, standard library only).

Verifies the signed update envelope used by MIGA and parses payload schema 1 (legacy
official channel) and schema 2 (MIGA-1).  The verifier is shared by the VPS mirror module
and by the cross-language parity tests: the same frozen vectors are checked by the .NET
library, the Kotlin parser and this file.

Security properties implemented here (identical order to the .NET library):
  envelope -> base64 strict -> signatures -> canonical payload -> closed schema
  -> channel -> sequence (replay) -> time window -> revocation -> applicability
  -> artifact path (schema 2) / artifact URL (schema 1) -> artifact bytes.

No third-party dependency is used: SHA-256 comes from hashlib and ECDSA P-256 verification
is implemented on the NIST P-256 group.  Only public data is processed; no private key can
be stored or used by this module.
"""

from __future__ import annotations

import argparse
import base64
import binascii
import hashlib
import ipaddress
import json
import re
import sys
import unicodedata
from dataclasses import dataclass, field
from datetime import datetime, timedelta, timezone
from typing import Any

MAX_ENVELOPE_BYTES = 96 * 1024
MAX_PAYLOAD_BYTES = 64 * 1024
MAX_ARTIFACT_BYTES = 250 * 1024 * 1024
MAX_NOTES = 2000
MAX_SIGNATURES = 2
MAX_PATH = 512

PURPOSE_V1 = "miga-update-manifest-v1"
PURPOSE_V2 = "miga-update-manifest-v2"
PRODUCT = "miga"
REQUIRED_ALG = "ES256-DER"
PATH_PREFIX = "/update/releases/"
KEY_ID_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
HASH_PATTERN = re.compile(r"^[0-9a-f]{64}$")

WS = [
    "OK",
    "UPD_TLS",
    "UPD_FETCH",
    "UPD_ENVELOPE",
    "UPD_BASE64",
    "UPD_KEY_UNKNOWN",
    "UPD_KEY_INVALID",
    "UPD_SIG_INVALID",
    "UPD_CANONICAL",
    "UPD_SCHEMA",
    "UPD_CHANNEL",
    "UPD_SEQUENCE",
    "UPD_NOT_YET",
    "UPD_EXPIRED",
    "UPD_REVOKED",
    "UPD_KEY_REVOKED",
    "UPD_PLATFORM",
    "UPD_APPLICABILITY",
    "UPD_DOWNGRADE",
    "UPD_URL",
    "UPD_SIZE",
    "UPD_HASH",
    "UPD_INSTALL_BUSY",
    "UPD_STATE",
    "UPD_IO",
    "UPD_SOURCE_UNREACHABLE",
    "UPD_NO_MANIFEST",
]


class VerifyError(Exception):
    def __init__(self, code: str, detail: str) -> None:
        super().__init__(detail)
        self.code = code
        self.detail = detail


def _fail(code: str, detail: str) -> "None":
    raise VerifyError(code, detail)


# ---------------------------------------------------------------------------------------
# Canonical JSON (profile shared with the .NET CanonicalJson implementation).
# ---------------------------------------------------------------------------------------
def _escape_string(value: str) -> str:
    normalized = unicodedata.normalize("NFC", value)
    out = ['"']
    for character in normalized:
        if character == '"':
            out.append('\\"')
        elif character == "\\":
            out.append("\\\\")
        elif ord(character) < 0x20:
            out.append("\\u%04x" % ord(character))
        else:
            out.append(character)
    out.append('"')
    return "".join(out)


def canonicalize(value: Any) -> str:
    if isinstance(value, dict):
        items = sorted(value.items(), key=lambda item: item[0].encode("utf-8"))
        return "{" + ",".join(_escape_string(key) + ":" + canonicalize(item) for key, item in items) + "}"
    if isinstance(value, list):
        return "[" + ",".join(canonicalize(item) for item in value) + "]"
    if isinstance(value, str):
        return _escape_string(value)
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, int):
        return str(value)
    _fail("UPD_CANONICAL", "null, float and non-integer numbers are not canonical")


# ---------------------------------------------------------------------------------------
# ECDSA P-256 verification (DER encoded signatures only).
# ---------------------------------------------------------------------------------------
_P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
_A = _P - 3
_B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
_GX = 0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296
_GY = 0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5
_N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551


def _point_add(p: tuple[int, int] | None, q: tuple[int, int] | None) -> tuple[int, int] | None:
    if p is None:
        return q
    if q is None:
        return p
    if p[0] == q[0] and (p[1] + q[1]) % _P == 0:
        return None
    if p == q:
        lam = (3 * p[0] * p[0] + _A) * pow(2 * p[1], _P - 2, _P) % _P
    else:
        lam = (q[1] - p[1]) * pow(q[0] - p[0], _P - 2, _P) % _P
    x = (lam * lam - p[0] - q[0]) % _P
    return x, (lam * (p[0] - x) - p[1]) % _P


def _point_mul(k: int, point: tuple[int, int]) -> tuple[int, int] | None:
    result: tuple[int, int] | None = None
    addend: tuple[int, int] | None = point
    while k:
        if k & 1:
            result = _point_add(result, addend)
        addend = _point_add(addend, addend)
        k >>= 1
    return result


def _der_integer(data: bytes, offset: int) -> tuple[int, int]:
    if offset + 2 > len(data) or data[offset] != 0x02:
        _fail("UPD_SIG_INVALID", "signature is not DER")
    length = data[offset + 1]
    start = offset + 2
    if length & 0x80:
        _fail("UPD_SIG_INVALID", "DER long-form lengths are not accepted for ECDSA P-256")
    if start + length > len(data):
        _fail("UPD_SIG_INVALID", "signature DER is truncated")
    return int.from_bytes(data[start:start + length], "big"), start + length


def ecdsa_p256_verify(public_key_spki: bytes, message: bytes, signature: bytes) -> bool:
    if len(signature) < 8 or len(signature) > 80 or signature[0] != 0x30:
        return False
    length = signature[1]
    if length & 0x80:
        return False
    if 2 + length != len(signature):
        return False
    r, offset = _der_integer(signature, 2)
    s, offset = _der_integer(signature, offset)
    if offset != len(signature):
        return False
    if not (0 < r < _N and 0 < s < _N):
        return False
    digest = hashlib.sha256(message).digest()
    e = int.from_bytes(digest, "big")
    w = pow(s, _N - 2, _N)
    u1 = e * w % _N
    u2 = r * w % _N
    point = _point_add(_point_mul(u1, (_GX, _GY)), _point_mul(u2, _spki_point(public_key_spki)))
    if point is None:
        return False
    return point[0] % _N == r


def _spki_point(spki: bytes) -> tuple[int, int]:
    # SubjectPublicKeyInfo for id-ecPublicKey / prime256v1: fixed 91-byte DER prefix, then
    # the uncompressed point 0x04 || X(32) || Y(32).
    if len(spki) != 91 or not spki.startswith(bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d030107034200")):
        _fail("UPD_KEY_INVALID", "public key is not a P-256 SubjectPublicKeyInfo")
    point = spki[-65:]
    if point[0] != 0x04:
        _fail("UPD_KEY_INVALID", "public key point is not uncompressed")
    return int.from_bytes(point[1:33], "big"), int.from_bytes(point[33:65], "big")


# ---------------------------------------------------------------------------------------
# Envelope and trust store.
# ---------------------------------------------------------------------------------------
@dataclass
class Key:
    key_id: str
    spki: bytes
    valid_from: datetime
    valid_to: datetime


@dataclass
class TrustStore:
    keys: dict[str, Key] = field(default_factory=dict)

    @staticmethod
    def load(keyring: dict[str, Any]) -> "TrustStore":
        if keyring.get("schema") != 1:
            _fail("UPD_SCHEMA", "keyring schema must be 1")
        store = TrustStore()
        for entry in keyring.get("keys", []):
            spki = base64.b64decode(entry["public_key_spki"], validate=True)
            digest = hashlib.sha256(spki).hexdigest()
            if digest != entry.get("spki_sha256"):
                _fail("UPD_KEY_INVALID", "keyring pin does not match the public key")
            if entry.get("alg") != REQUIRED_ALG:
                _fail("UPD_KEY_INVALID", "keyring algorithm is not ES256-DER")
            store.keys[entry["key_id"]] = Key(
                entry["key_id"], spki, parse_timestamp(entry["valid_from"]), parse_timestamp(entry["valid_to"]))
        return store


@dataclass
class Envelope:
    payload: bytes
    signatures: list[tuple[str, str, bytes]]
    schema: int


def decode_base64_strict(value: str, max_bytes: int) -> bytes:
    if not value or len(value) % 4 != 0:
        _fail("UPD_BASE64", "base64 length is invalid")
    try:
        data = base64.b64decode(value, validate=True)
    except (binascii.Error, ValueError) as error:
        _fail("UPD_BASE64", "base64 is invalid: %s" % error)
    if len(data) > max_bytes:
        _fail("UPD_BASE64", "base64 payload exceeds the limit")
    if base64.b64encode(data).decode("ascii") != value:
        _fail("UPD_BASE64", "base64 is not canonical")
    return data


def parse_envelope(raw: bytes) -> Envelope:
    if not raw:
        _fail("UPD_ENVELOPE", "manifest is empty")
    if len(raw) > MAX_ENVELOPE_BYTES:
        _fail("UPD_ENVELOPE", "manifest exceeds %d bytes" % MAX_ENVELOPE_BYTES)
    try:
        document = json.loads(raw)
    except ValueError as error:
        _fail("UPD_ENVELOPE", "manifest is not valid JSON: %s" % error)
    if not isinstance(document, dict):
        _fail("UPD_ENVELOPE", "manifest root must be an object")
    if set(document) != {"schema", "payload", "signatures"}:
        _fail("UPD_ENVELOPE", "manifest has unknown or missing envelope fields")
    if document["schema"] != 1:
        _fail("UPD_ENVELOPE", "envelope.schema must be 1")
    payload = decode_base64_strict(document["payload"], MAX_PAYLOAD_BYTES)
    if not payload:
        _fail("UPD_ENVELOPE", "envelope.payload is empty")
    signatures: list[tuple[str, str, bytes]] = []
    seen: set[str] = set()
    for item in document["signatures"]:
        if len(signatures) >= MAX_SIGNATURES:
            _fail("UPD_ENVELOPE", "too many signatures")
        if set(item) != {"key_id", "alg", "sig"}:
            _fail("UPD_ENVELOPE", "signature has unknown fields")
        key_id = item["key_id"]
        if not isinstance(key_id, str) or key_id in seen:
            _fail("UPD_ENVELOPE", "duplicate or malformed signature key_id")
        if item["alg"] != REQUIRED_ALG:
            _fail("UPD_ENVELOPE", "signature.alg must be %s" % REQUIRED_ALG)
        signature = decode_base64_strict(item["sig"], 128)
        seen.add(key_id)
        signatures.append((key_id, item["alg"], signature))
    if not signatures:
        _fail("UPD_ENVELOPE", "envelope.signatures must not be empty")
    return Envelope(payload, signatures, 1)


def verify_signatures(envelope: Envelope, trust: TrustStore, now: datetime) -> None:
    for key_id, _alg, signature in envelope.signatures:
        key = trust.keys.get(key_id)
        if key is None:
            _fail("UPD_KEY_UNKNOWN", "signing key '%s' is not in the trust store" % key_id)
        if now < key.valid_from - timedelta(minutes=10) or now > key.valid_to + timedelta(minutes=10):
            _fail("UPD_KEY_INVALID", "signing key '%s' is outside its validity window" % key_id)
        if not ecdsa_p256_verify(key.spki, envelope.payload, signature):
            _fail("UPD_SIG_INVALID", "signature by '%s' is not valid" % key_id)


# ---------------------------------------------------------------------------------------
# Payload parsing.
# ---------------------------------------------------------------------------------------
def parse_timestamp(value: str) -> datetime:
    try:
        parsed = datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
    except (TypeError, ValueError):
        _fail("UPD_SCHEMA", "timestamp '%s' must use yyyy-MM-ddTHH:mm:ssZ" % value)
    return parsed


def _require_int(element: dict[str, Any], name: str) -> int:
    value = element.get(name)
    if isinstance(value, bool) or not isinstance(value, int):
        _fail("UPD_SCHEMA", "field '%s' must be an integer" % name)
    return value


def _require_str(element: dict[str, Any], name: str, limit: int) -> str:
    value = element.get(name)
    if not isinstance(value, str) or not value or len(value) > limit:
        _fail("UPD_SCHEMA", "field '%s' has an invalid length" % name)
    return value


def _check_keys(element: dict[str, Any], allowed: set[str]) -> None:
    unknown = set(element) - allowed
    if unknown:
        _fail("UPD_SCHEMA", "unknown field '%s'" % sorted(unknown)[0])


def validate_path(path: str, extension: str) -> None:
    if not path or len(path) > MAX_PATH:
        _fail("UPD_SCHEMA", "artifact path is empty or too long")
    for character in path:
        if ord(character) < 0x20 or ord(character) > 0x7E:
            _fail("UPD_SCHEMA", "artifact path contains a non-ASCII or control character")
        if character in "%\\?#":
            _fail("UPD_SCHEMA", "artifact path contains '%s'" % character)
    if not path.startswith(PATH_PREFIX):
        _fail("UPD_SCHEMA", "artifact path must start with %s" % PATH_PREFIX)
    if "//" in path or "://" in path:
        _fail("UPD_SCHEMA", "artifact path contains an empty segment or scheme")
    for segment in path[1:].split("/"):
        if not segment or segment in (".", "..") or len(segment) > 128:
            _fail("UPD_SCHEMA", "artifact path has an invalid segment")
        allowed = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-"
        if not segment[0].isalnum() or any(character not in allowed for character in segment):
            _fail("UPD_SCHEMA", "artifact path has an invalid segment")
    if not path.endswith(extension):
        _fail("UPD_SCHEMA", "artifact path must end with %s" % extension)


@dataclass
class Payload:
    schema: int
    purpose: str
    channel: str
    key_id: str
    sequence: int
    generated_at: datetime
    not_before: datetime
    not_after: datetime
    revoked: bool
    revoked_releases: list[str]
    revoked_keys: list[str]
    revocation_sequence: int
    windows: dict[str, Any] | None
    android: dict[str, Any] | None


def parse_payload(canonical: bytes) -> Payload:
    try:
        document = json.loads(canonical)
    except ValueError as error:
        _fail("UPD_ENVELOPE", "payload is not valid JSON: %s" % error)
    if not isinstance(document, dict):
        _fail("UPD_SCHEMA", "payload root must be an object")
    _check_keys(document, {"schema", "purpose", "product", "channel", "key_id", "sequence", "generated_at",
                           "not_before", "not_after", "revoked", "revoked_releases", "revoked_keys",
                           "revocation_sequence", "windows", "android"})
    schema = _require_int(document, "schema")
    if schema not in (1, 2):
        _fail("UPD_SCHEMA", "payload schema is not supported")
    purpose = _require_str(document, "purpose", 64)
    expected_purpose = PURPOSE_V2 if schema == 2 else PURPOSE_V1
    if purpose != expected_purpose:
        _fail("UPD_SCHEMA", "payload purpose is not supported")
    if _require_str(document, "product", 32) != PRODUCT:
        _fail("UPD_SCHEMA", "product must be 'miga'")
    channel = _require_str(document, "channel", 16)
    if channel not in ("qa", "stable"):
        _fail("UPD_SCHEMA", "channel must be qa or stable")
    key_id = _require_str(document, "key_id", 64)
    if not KEY_ID_PATTERN.fullmatch(key_id):
        _fail("UPD_SCHEMA", "key_id is malformed")
    revoked_value = document.get("revoked")
    if not isinstance(revoked_value, bool):
        _fail("UPD_SCHEMA", "revoked must be a boolean")
    payload = Payload(
        schema=schema,
        purpose=purpose,
        channel=channel,
        key_id=key_id,
        sequence=_require_int(document, "sequence"),
        generated_at=parse_timestamp(_require_str(document, "generated_at", 40)),
        not_before=parse_timestamp(_require_str(document, "not_before", 40)),
        not_after=parse_timestamp(_require_str(document, "not_after", 40)),
        revoked=revoked_value,
        revoked_releases=document.get("revoked_releases", []),
        revoked_keys=document.get("revoked_keys", []),
        revocation_sequence=_require_int(document, "revocation_sequence"),
        windows=document.get("windows"),
        android=document.get("android"))
    if payload.sequence < 1:
        _fail("UPD_SCHEMA", "sequence must be positive")
    if payload.not_before >= payload.not_after:
        _fail("UPD_SCHEMA", "not_before must be earlier than not_after")
    if payload.generated_at > payload.not_after:
        _fail("UPD_SCHEMA", "generated_at is later than not_after")
    if not isinstance(payload.revoked_releases, list) or not isinstance(payload.revoked_keys, list):
        _fail("UPD_SCHEMA", "revocation lists must be arrays")

    if payload.windows is not None:
        _check_keys(payload.windows, {"product_version", "path", "url", "size", "sha256", "app_sha256",
                                      "service_sha256", "windivert_sha256", "min_os_build", "min_supported",
                                      "notes_ru", "msp"})
        address_field = "path" if schema == 2 else "url"
        address = _require_str(payload.windows, address_field, MAX_PATH if schema == 2 else 2048)
        if schema == 2:
            validate_path(address, ".msi")
        windows_size = _require_int(payload.windows, "size")
        if not 1 <= windows_size <= MAX_ARTIFACT_BYTES:
            _fail("UPD_SCHEMA", "windows.size is out of range")
        for field in ("sha256", "app_sha256", "service_sha256", "windivert_sha256"):
            if not HASH_PATTERN.fullmatch(_require_str(payload.windows, field, 64)):
                _fail("UPD_SCHEMA", "windows.%s must be 64 lowercase hex characters" % field)
        if _require_int(payload.windows, "min_os_build") < 1:
            _fail("UPD_SCHEMA", "windows.min_os_build must be positive")
        _require_str(payload.windows, "min_supported", 32)
        _require_str(payload.windows, "product_version", 32)
        msp = payload.windows.get("msp")
        if msp is not None:
            _check_keys(msp, {"path", "url", "size", "sha256", "base_product_version"})
            msp_address = _require_str(msp, address_field, MAX_PATH if schema == 2 else 2048)
            if schema == 2:
                validate_path(msp_address, ".msp")
            if not HASH_PATTERN.fullmatch(_require_str(msp, "sha256", 64)):
                _fail("UPD_SCHEMA", "windows.msp.sha256 must be 64 lowercase hex characters")
            if not 1 <= _require_int(msp, "size") <= MAX_ARTIFACT_BYTES:
                _fail("UPD_SCHEMA", "windows.msp.size is out of range")
            _require_str(msp, "base_product_version", 32)
    if payload.android is not None:
        _check_keys(payload.android, {"version_code", "version_name", "path", "url", "size", "sha256", "min_sdk",
                                      "min_supported_code", "signer_sha256", "notes_ru"})
        address_field = "path" if schema == 2 else "url"
        address = _require_str(payload.android, address_field, MAX_PATH if schema == 2 else 2048)
        if schema == 2:
            validate_path(address, ".apk")
        if _require_int(payload.android, "version_code") < 1:
            _fail("UPD_SCHEMA", "android.version_code must be positive")
        if not HASH_PATTERN.fullmatch(_require_str(payload.android, "sha256", 64)):
            _fail("UPD_SCHEMA", "android.sha256 must be 64 lowercase hex characters")
        if not HASH_PATTERN.fullmatch(_require_str(payload.android, "signer_sha256", 64)):
            _fail("UPD_SCHEMA", "android.signer_sha256 must be 64 lowercase hex characters")
        if not 1 <= _require_int(payload.android, "size") <= MAX_ARTIFACT_BYTES:
            _fail("UPD_SCHEMA", "android.size is out of range")
        _require_str(payload.android, "version_name", 64)
    return payload


# ---------------------------------------------------------------------------------------
# Verification pipeline.
# ---------------------------------------------------------------------------------------
@dataclass
class Result:
    outcome: str            # ok | no_update | failed
    code: str
    detail: str
    payload: Payload | None = None
    artifact: dict[str, Any] | None = None
    manifest_sha256: str = ""

    def as_dict(self) -> dict[str, Any]:
        return {
            "status": self.outcome,
            "code": self.code,
            "detail": self.detail,
            "payload_schema": self.payload.schema if self.payload else None,
            "channel": self.payload.channel if self.payload else None,
            "sequence": self.payload.sequence if self.payload else None,
            "key_id": self.payload.key_id if self.payload else None,
            "manifest_sha256": self.manifest_sha256 or None,
            "artifact": self.artifact,
        }


def verify_manifest(raw: bytes, keyring: dict[str, Any], context: dict[str, Any], now: datetime,
                    origin: str | None = None, saved_sequence: int | None = None,
                    saved_manifest_sha256: str | None = None,
                    saved_revocation_sequence: int | None = None) -> Result:
    try:
        envelope = parse_envelope(raw)
        # Same order as the .NET pipeline: bounded preview of the signed bytes first, then the
        # signatures, then the canonical check, and only then the full closed-schema parse.
        try:
            preview = json.loads(envelope.payload)
        except ValueError as error:
            _fail("UPD_ENVELOPE", "payload is not valid JSON: %s" % error)
        if not isinstance(preview, dict):
            _fail("UPD_SCHEMA", "payload root must be an object")
        preview_schema = preview.get("schema")
        if preview_schema not in (1, 2):
            _fail("UPD_SCHEMA", "payload schema is not supported")
        preview_key_id = preview.get("key_id")
        if not isinstance(preview_key_id, str):
            _fail("UPD_SCHEMA", "payload key_id is missing")
        if not any(signature[0] == preview_key_id for signature in envelope.signatures):
            _fail("UPD_ENVELOPE", "no envelope signature matches payload.key_id")
        trust = TrustStore.load(keyring)
        verify_signatures(envelope, trust, now)
        canonical = canonicalize(preview).encode("utf-8")
        if canonical != envelope.payload:
            _fail("UPD_CANONICAL", "payload is not canonical; re-canonicalization differs")
        payload = parse_payload(envelope.payload)
        if payload.channel != context["channel"]:
            _fail("UPD_CHANNEL", "manifest channel differs from the build channel")
        if saved_sequence is not None and payload.sequence < saved_sequence:
            _fail("UPD_SEQUENCE", "sequence is lower than the saved sequence")
        manifest_sha256_preview = hashlib.sha256(raw).hexdigest()
        if saved_sequence is not None and payload.sequence == saved_sequence and                 saved_manifest_sha256 is not None and saved_manifest_sha256 != manifest_sha256_preview:
            _fail("UPD_SEQUENCE_CONFLICT", "the same sequence carries a different manifest")
        if saved_revocation_sequence is not None and payload.revocation_sequence > 0 and                 payload.revocation_sequence < saved_revocation_sequence:
            _fail("UPD_REVOKED", "revocation_sequence is lower than the saved one")
        skew = timedelta(minutes=10)
        if now < payload.not_before - skew:
            _fail("UPD_NOT_YET", "manifest is not valid yet")
        if now > payload.not_after + skew:
            _fail("UPD_EXPIRED", "manifest has expired")
        if payload.generated_at > now + timedelta(hours=1):
            _fail("UPD_NOT_YET", "generated_at is in the future")
        if payload.revoked:
            _fail("UPD_REVOKED", "manifest is revoked")
        installed_identity = context.get("installed_version")
        if installed_identity and installed_identity in payload.revoked_releases:
            _fail("UPD_REVOKED", "installed release is revoked")
        if any(signature[0] in payload.revoked_keys for signature in envelope.signatures):
            _fail("UPD_KEY_REVOKED", "a signing key is revoked")

        platform = context["platform"]
        manifest_sha256 = hashlib.sha256(raw).hexdigest()
        if platform == "windows":
            windows = payload.windows
            if windows is None:
                return Result("no_update", "UPD_PLATFORM", "manifest has no windows block", payload)
            os_build = context.get("os_build") or 0
            if os_build < windows["min_os_build"]:
                _fail("UPD_APPLICABILITY", "windows build is below min_os_build")
            installed = context.get("installed_version") or ""
            if version_tuple(installed) < version_tuple(windows["min_supported"]):
                _fail("UPD_APPLICABILITY", "installed version is below min_supported")
            if version_tuple(installed) >= version_tuple(windows["product_version"]):
                _fail("UPD_DOWNGRADE", "manifest version is not newer than installed")
            msp = windows.get("msp")
            if msp is not None and installed == msp["base_product_version"]:
                artifact = {"platform": "windows", "kind": "msp", "size": msp["size"], "sha256": msp["sha256"],
                            "base_version": msp["base_product_version"]}
                address = msp.get("path") if payload.schema == 2 else msp.get("url")
            else:
                artifact = {"platform": "windows", "kind": "msi", "size": windows["size"],
                            "sha256": windows["sha256"], "base_version": None}
                address = windows.get("path") if payload.schema == 2 else windows.get("url")
        elif platform == "android":
            android = payload.android
            if android is None:
                return Result("no_update", "UPD_PLATFORM", "manifest has no android block", payload)
            if (context.get("sdk") or 0) < android["min_sdk"]:
                _fail("UPD_APPLICABILITY", "sdk is below min_sdk")
            installed_code = context.get("installed_version_code") or 0
            if installed_code < android["min_supported_code"]:
                _fail("UPD_APPLICABILITY", "installed versionCode is below min_supported_code")
            if installed_code >= android["version_code"]:
                _fail("UPD_DOWNGRADE", "manifest versionCode is not newer than installed")
            if context.get("application_id") not in (None, "org.miga.android"):
                _fail("UPD_APPLICABILITY", "installed applicationId is not org.miga.android")
            artifact = {"platform": "android", "kind": "apk", "size": android["size"],
                        "sha256": android["sha256"], "base_version": None}
            address = android.get("path") if payload.schema == 2 else android.get("url")
        else:
            _fail("UPD_APPLICABILITY", "unknown platform in context")

        if payload.schema == 2:
            resolved = resolve_origin(origin, address)
            artifact["url"] = resolved
        else:
            artifact["url"] = address
        return Result("ok", "OK", "", payload, artifact, manifest_sha256)
    except VerifyError as error:
        return Result("failed", error.code, error.detail)


def version_tuple(value: str) -> tuple[int, ...]:
    try:
        return tuple(int(part) for part in value.split("."))
    except (AttributeError, ValueError):
        _fail("UPD_APPLICABILITY", "version '%s' is not parseable" % value)


def normalize_origin(origin: str) -> str:
    """Canonical https origin, same rules as the .NET and Kotlin clients.

    Case and one trailing dot are normalized (accepted); the host must be a public DNS name
    or a public IP address (IPv4/IPv6), not loopback/link-local/site-local/private.
    """
    if not isinstance(origin, str) or not origin.startswith("https://"):
        _fail("UPD_URL", "origin must use https")
    host = origin[len("https://"):]
    if host.endswith("/"):
        host = host[:-1]
    if "/" in host or "?" in host or "#" in host or "@" in host:
        _fail("UPD_URL", "origin must not contain a path, userinfo or query")
    if host.startswith("["):
        closing = host.find("]")
        if closing < 0:
            _fail("UPD_URL", "origin IPv6 literal is malformed")
        inner = host[1:closing]
        rest = host[closing + 1:]
        if rest not in ("", ":443"):
            _fail("UPD_URL", "origin port must be 443")
        try:
            address = ipaddress.IPv6Address(inner)
        except ValueError as error:
            _fail("UPD_URL", "origin IPv6 literal is malformed: %s" % error)
        if (address.is_loopback or address.is_link_local or address.is_site_local
                or address.is_multicast or address.is_unspecified):
            _fail("UPD_URL", "origin address is local or non-public")
        return "https://[%s]" % str(address)
    if host.endswith(":443"):
        host = host[:-4]
    if ":" in host:
        _fail("UPD_URL", "origin port must be 443")
    host = host.lower()
    while host.endswith("."):
        host = host[:-1]
    if not host or len(host) > 253:
        _fail("UPD_URL", "origin host length is out of range")
    if host == "localhost" or host.endswith(".local") or host.endswith(".localhost"):
        _fail("UPD_URL", "origin host is local or non-public")
    labels = host.split(".")
    if len(labels) < 2:
        _fail("UPD_URL", "origin host must be fully qualified")
    for label in labels:
        if not 1 <= len(label) <= 63 or not re.fullmatch(r"[a-z0-9](?:[a-z0-9-]*[a-z0-9])?", label):
            _fail("UPD_URL", "origin host contains an invalid label")
    numeric = all(part.isdigit() for part in labels)
    if numeric:
        try:
            address = ipaddress.IPv4Address(host)
        except ValueError:
            _fail("UPD_URL", "origin address is malformed")
        # Exactly the client's IsPublicAddress rules (not ipaddress.is_private, which also
        # rejects TEST-NET ranges that the .NET client accepts).
        octets = [int(part) for part in host.split(".")]
        first, second = octets[0], octets[1]
        private = (first == 0 or first == 10 or first == 127 or first >= 224
                   or (first == 172 and 16 <= second <= 31)
                   or (first == 192 and second == 168)
                   or (first == 169 and second == 254))
        if private:
            _fail("UPD_URL", "origin address is local or non-public")
    return "https://" + host


def resolve_origin(origin: str | None, path: str) -> str:
    if origin is None:
        _fail("UPD_URL", "schema 2 requires an origin to resolve the artifact path")
    return normalize_origin(origin) + path


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Verify a MIGA update manifest (offline, no network).")
    parser.add_argument("--manifest", required=True)
    parser.add_argument("--keyring", required=True)
    parser.add_argument("--context", required=True, help="JSON with platform/channel/installed_* fields")
    parser.add_argument("--origin")
    parser.add_argument("--now")
    parser.add_argument("--saved-sequence", type=int)
    parser.add_argument("--saved-manifest-sha256")
    parser.add_argument("--saved-revocation-sequence", type=int)
    parser.add_argument("--json", action="store_true")
    arguments = parser.parse_args(argv)
    now = parse_timestamp(arguments.now) if arguments.now else datetime.now(timezone.utc)
    with open(arguments.manifest, "rb") as stream:
        manifest = stream.read()
    with open(arguments.keyring, "r", encoding="utf-8") as stream:
        keyring = json.load(stream)
    with open(arguments.context, "r", encoding="utf-8") as stream:
        context = json.load(stream)
    result = verify_manifest(manifest, keyring, context, now, arguments.origin, arguments.saved_sequence,
                             arguments.saved_manifest_sha256, arguments.saved_revocation_sequence)
    if arguments.json:
        print(json.dumps(result.as_dict(), indent=2))
    else:
        print("%s %s %s" % (result.outcome.upper(), result.code, result.detail))
        if result.artifact:
            print("artifact %s/%s %s" % (result.artifact["platform"], result.artifact["kind"], result.artifact["url"]))
    return 0 if result.outcome != "failed" else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
