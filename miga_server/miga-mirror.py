#!/usr/bin/env python3
"""miga-mirror — publish and maintain the MIGA download site on an owner VPS (MIGA-1, D6/D7).

The module is part of the verified admin bundle (SHA256SUMS) and runs as root from the
host-operations whitelist. It never touches the VPN server, its configuration, firewall,
routes or the `miga_server` unit: it only manages a static site tree and the separate
`miga-site.service`.

Operations (all output JSON on stdout, exit code 0/1):
  status        published state, HTTPS state, release/sequence, paths
  check-https   validate the TLS identity and probe the published manifest
  deploy        verify a signed site-bundle + manifest from a staging folder and publish
  publish       alias of deploy (push mode: the folder prepared by the MIGA signing system)
  sync          pull the signed manifest and artifacts from the official channel and publish
  disable       stop serving the manifest (HTTP 404/410 for clients); VPN keeps working
  enable        serve the last published manifest again
  gc            delete obsolete releases (current + previous + retention window are kept)
  journal       last journal lines

Publication is atomic and ordered: artifacts -> page and state -> manifest. An interrupted or failed
publication leaves the previous release untouched. The VPS holds public keys only; it can
verify signatures but can never create or alter a signed release.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import ssl
import sys
import tempfile
from contextlib import contextmanager
from contextvars import ContextVar
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path

try:
    import fcntl  # POSIX file locking on the VPS
except ImportError:  # pragma: no cover - Windows developer stand only
    fcntl = None
    import msvcrt


HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

try:
    import miga_manifest_verify as mv  # noqa: E402
except ImportError:  # developer checkout: the shared verifier lives in tools/
    sys.path.insert(0, str(HERE.parent / "tools" / "update-manifest" / "python"))
    import miga_manifest_verify as mv  # noqa: E402
import miga_nginx as nginx
import miga_site_page as page  # noqa: E402

DEFAULT_STATE_DIR = Path("/var/lib/miga-mirror")
DEFAULT_SITE_ROOT = Path("/var/lib/miga-site/www")
DEFAULT_TLS_DIR = Path("/etc/miga-site/tls")
DEFAULT_LOCK = Path("/run/miga-mirror.lock")
DEFAULT_KEYRING = Path("/etc/miga-mirror/keyring.json")
# B3: the static service runs as an unprivileged user, so its script lives in a dedicated
# world-readable directory instead of the root-only admin bundle (0700/0600).
DEFAULT_SERVICE_DIR = Path("/usr/local/lib/miga-site")
DEFAULT_UNIT_DIR = Path("/etc/systemd/system")
DEFAULT_RUN_USER = "miga-site"
DEFAULT_SITE_PORT = 443
SITE_UNIT_TEMPLATE = HERE / "miga-site.service"
SERVICE_NAME = "miga-site.service"

SITE_BUNDLE_SCHEMA = 1
SITE_BUNDLE_PURPOSE = "miga-site-bundle-v1"
PRODUCT = "miga"
MAX_ARTIFACT_BYTES = 250 * 1024 * 1024
MAX_MANIFEST_BYTES = 96 * 1024
MAX_BUNDLE_BYTES = 64 * 1024
VERSION = re.compile(r"^[0-9]{1,5}(\.[0-9]{1,5}){2,3}$")
HEX64 = re.compile(r"^[0-9a-f]{64}$")
NAME = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")
RELEASE_DIR = re.compile(r"^[0-9]{1,5}(\.[0-9]{1,5}){2,3}$")
RETENTION_DAYS = 30
DEFAULT_KEEP = 2
CHANNELS = ("qa", "stable")
MODULE_REVISION = "3.5.1"
PORTAL_SCHEMA_REQUIRED = 7


class MirrorError(Exception):
    def __init__(self, code: str, detail: str = "") -> None:
        super().__init__(detail or code)
        self.code = code
        self.detail = detail


def now_utc() -> datetime:
    return datetime.now(timezone.utc)


def iso(value: datetime) -> str:
    return value.strftime("%Y-%m-%dT%H:%M:%SZ")


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def read_bounded(path: Path, limit: int) -> bytes:
    try:
        size = path.stat().st_size
    except OSError as error:
        raise MirrorError("file_missing", str(path)) from error
    if size > limit:
        raise MirrorError("file_too_large", str(path))
    return path.read_bytes()


_publication_token = ContextVar("publication_token", default=None)


def write_atomic(path: Path, data: bytes, mode: int = 0o644) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name("." + path.name + ".tmp." + (_publication_token.get() or os.urandom(6).hex()))
    descriptor = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, mode)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(data)
            if hasattr(os, "fchmod"):
                os.fchmod(stream.fileno(), mode)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    except BaseException:
        try:
            temporary.unlink()
        except OSError:
            pass
        raise


# ---------------------------------------------------------------------------------------
# Lock, state, journal
# ---------------------------------------------------------------------------------------
class MirrorLock:
    def __init__(self, path: Path) -> None:
        self.path = path
        self.handle = None

    def __enter__(self):
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            self.handle = open(self.path, "a+")
            if fcntl is not None:
                fcntl.flock(self.handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            else:
                self.handle.seek(0)
                msvcrt.locking(self.handle.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError as error:
            if self.handle is not None:
                self.handle.close()
            raise MirrorError("mirror_busy", str(error)) from error
        return self

    def __exit__(self, *_):
        if self.handle is not None:
            try:
                if fcntl is not None:
                    fcntl.flock(self.handle.fileno(), fcntl.LOCK_UN)
                else:
                    self.handle.seek(0)
                    msvcrt.locking(self.handle.fileno(), msvcrt.LK_UNLCK, 1)
            finally:
                self.handle.close()
                self.handle = None


def state_path(state_dir: Path) -> Path:
    return state_dir / "state.json"


def load_state(state_dir: Path) -> dict:
    path = state_path(state_dir)
    if not path.exists():
        return {"schema": 1, "enabled": False, "installers": [], "shared": []}
    try:
        state = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise MirrorError("state_invalid", str(error)) from error
    if not isinstance(state, dict) or state.get("schema") != 1:
        raise MirrorError("state_invalid", "unsupported state schema")
    return state


def save_state(state_dir: Path, state: dict) -> None:
    write_atomic(state_path(state_dir), json.dumps(state, ensure_ascii=False, indent=2).encode("utf-8"), 0o600)


def journal(state_dir: Path, action: str, detail: str) -> None:
    state_dir.mkdir(parents=True, exist_ok=True)
    line = "%s %s %s\n" % (iso(now_utc()), action, detail.replace("\n", " "))
    with open(state_dir / "journal.log", "a", encoding="utf-8") as stream:
        stream.write(line)
        stream.flush()
        os.fsync(stream.fileno())


def journal_tail(state_dir: Path, lines: int) -> list[str]:
    path = state_dir / "journal.log"
    if not path.exists():
        return []
    content = path.read_text(encoding="utf-8", errors="replace").splitlines()
    return content[-lines:]


# ---------------------------------------------------------------------------------------
# Manifest / site-bundle verification (public keys only)
# ---------------------------------------------------------------------------------------
def load_keyring(path: Path) -> dict:
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise MirrorError("keyring_unavailable", str(error)) from error
    return data


def verify_signed_manifest(manifest_bytes: bytes, keyring: dict, now: datetime, expected_channel: str) -> dict:
    envelope = mv.parse_envelope(manifest_bytes)
    payload = mv.parse_payload(envelope.payload)
    canonical = mv.canonicalize(json.loads(envelope.payload)).encode("utf-8")
    if canonical != envelope.payload:
        raise MirrorError("manifest_not_canonical")
    if not any(signature[0] == payload.key_id for signature in envelope.signatures):
        raise MirrorError("manifest_signature_mismatch")
    mv.verify_signatures(envelope, mv.TrustStore.load(keyring), now)
    if payload.channel != expected_channel:
        raise MirrorError("manifest_channel_mismatch")
    if payload.schema != 2:
        raise MirrorError("manifest_schema_not_supported", "the mirror publishes schema-2 manifests only")
    if payload.revoked:
        raise MirrorError("manifest_revoked")
    skew = timedelta(minutes=10)
    if now < payload.not_before - skew:
        raise MirrorError("manifest_not_yet")
    if now > payload.not_after + skew:
        raise MirrorError("manifest_expired")
    return {
        "channel": payload.channel,
        "sequence": payload.sequence,
        "key_id": payload.key_id,
        "not_after": iso(payload.not_after),
        "windows_path": payload.windows["path"] if payload.windows else None,
        "windows_size": payload.windows["size"] if payload.windows else None,
        "windows_sha256": payload.windows["sha256"] if payload.windows else None,
        "window_notes": payload.windows.get("notes_ru") if payload.windows else None,
        "android_path": payload.android["path"] if payload.android else None,
        "android_size": payload.android["size"] if payload.android else None,
        "android_sha256": payload.android["sha256"] if payload.android else None,
        "msp_path": (payload.windows or {}).get("msp", {}).get("path")
        if payload.windows and payload.windows.get("msp") else None,
        "msp_size": (payload.windows or {}).get("msp", {}).get("size")
        if payload.windows and payload.windows.get("msp") else None,
        "msp_sha256": (payload.windows or {}).get("msp", {}).get("sha256")
        if payload.windows and payload.windows.get("msp") else None,
        "manifest_sha256": hashlib.sha256(manifest_bytes).hexdigest(),
    }


def verify_site_bundle(bundle_bytes: bytes, keyring: dict, now: datetime, expected_origin: str,
                       expected_channel: str) -> dict:
    if len(bundle_bytes) > MAX_BUNDLE_BYTES:
        raise MirrorError("site_bundle_too_large")
    envelope = mv.parse_envelope(bundle_bytes)
    try:
        document = json.loads(envelope.payload)
    except ValueError as error:
        raise MirrorError("site_bundle_invalid_json", str(error)) from error
    if not isinstance(document, dict):
        raise MirrorError("site_bundle_invalid_json", "payload is not an object")
    canonical = mv.canonicalize(document).encode("utf-8")
    if canonical != envelope.payload:
        raise MirrorError("site_bundle_not_canonical")
    key_id = document.get("key_id")
    if not isinstance(key_id, str) or not any(signature[0] == key_id for signature in envelope.signatures):
        raise MirrorError("site_bundle_signature_mismatch")
    mv.verify_signatures(envelope, mv.TrustStore.load(keyring), now)
    allowed = {"schema", "purpose", "product", "channel", "sequence", "release", "origin",
               "update_manifest_sha256", "installers", "generated_at", "not_before", "not_after", "key_id"}
    unknown = set(document) - allowed
    if unknown:
        raise MirrorError("site_bundle_unknown_field", sorted(unknown)[0])
    if document.get("schema") != SITE_BUNDLE_SCHEMA or document.get("purpose") != SITE_BUNDLE_PURPOSE:
        raise MirrorError("site_bundle_schema_not_supported")
    if document.get("product") != PRODUCT:
        raise MirrorError("site_bundle_product_mismatch")
    if document.get("channel") != expected_channel:
        raise MirrorError("site_bundle_channel_mismatch")
    if mv.normalize_origin(document.get("origin", "")) != mv.normalize_origin(expected_origin):
        raise MirrorError("site_bundle_origin_mismatch")
    release = document.get("release")
    if not isinstance(release, str) or not VERSION.fullmatch(release):
        raise MirrorError("site_bundle_release_invalid")
    sequence = document.get("sequence")
    if type(sequence) is not int or sequence < 1:
        raise MirrorError("site_bundle_sequence_invalid")
    if not isinstance(document.get("update_manifest_sha256"), str) or not HEX64.fullmatch(
            document["update_manifest_sha256"]):
        raise MirrorError("site_bundle_manifest_hash_invalid")
    installers = document.get("installers")
    if not isinstance(installers, list) or len(installers) != 2:
        raise MirrorError("site_bundle_installers_invalid")
    seen_platforms = set()
    for installer in installers:
        if not isinstance(installer, dict) or set(installer) - {"platform", "name", "size", "sha256"} or \
                not {"platform", "name", "size", "sha256"} <= set(installer):
            raise MirrorError("site_bundle_installer_invalid")
        if installer["platform"] not in ("windows", "android") or installer["platform"] in seen_platforms:
            raise MirrorError("site_bundle_installer_platform_invalid")
        seen_platforms.add(installer["platform"])
        if not isinstance(installer["name"], str) or not NAME.fullmatch(installer["name"]):
            raise MirrorError("site_bundle_installer_name_invalid")
        if type(installer["size"]) is not int or not 1 <= installer["size"] <= MAX_ARTIFACT_BYTES:
            raise MirrorError("site_bundle_installer_size_invalid")
        if not isinstance(installer["sha256"], str) or not HEX64.fullmatch(installer["sha256"]):
            raise MirrorError("site_bundle_installer_hash_invalid")
    document["manifest_sha256"] = hashlib.sha256(bundle_bytes).hexdigest()
    return document


def release_directory(version: str) -> str:
    return "/update/releases/%s" % version


def verify_artifact(path: Path, size: int, sha256: str) -> None:
    try:
        actual_size = path.stat().st_size
    except OSError as error:
        raise MirrorError("artifact_missing", str(path)) from error
    if path.is_symlink() or not path.is_file():
        raise MirrorError("unsafe_publish_path", path.name)
    if actual_size != size:
        raise MirrorError("artifact_size_mismatch", "%s: %d != %d" % (path.name, actual_size, size))
    if sha256_file(path) != sha256:
        raise MirrorError("artifact_hash_mismatch", path.name)


# ---------------------------------------------------------------------------------------
# Atomic publication
# ---------------------------------------------------------------------------------------
def published_manifest_path(root: Path, channel: str) -> Path:
    if channel not in CHANNELS:
        raise MirrorError("state_invalid", "unknown channel")
    return root / "update" / channel / "v2" / "manifest.json"


def publications(state: dict) -> dict:
    # Keep the schema-1 top level for status, the page and older admin bundles.
    records = dict(state.get("publications", {}))
    if state.get("release") and state.get("channel") in CHANNELS:
        records[state["channel"]] = {key: state.get(key) for key in
                                     ("release", "previous_release", "sequence", "manifest_sha256", "shared")}
    return records


def verify_published_artifacts(root: Path, manifest: dict) -> list:
    shared = []
    for platform in ("windows", "android", "msp"):
        path = manifest[platform + "_path"]
        if path:
            size, digest = manifest[platform + "_size"], manifest[platform + "_sha256"]
            verify_artifact(root / path.lstrip("/"), size, digest)
            shared.append({"path": path, "size": size, "sha256": digest})
    return shared


def publication_history(arguments, state: dict) -> dict:
    records = publications(state)
    # Old mirrors retained the other public URL without recording its hash.
    # Only adopt it after full verification. Never trust an orphan .disabled file.
    if "publications" not in state and state.get("origin"):
        for channel in CHANNELS:
            path = published_manifest_path(arguments.site_root, channel)
            if channel in records or not path.is_file() or path.is_symlink():
                continue
            try:
                manifest = verify_signed_manifest(read_bounded(path, MAX_MANIFEST_BYTES),
                                                  load_keyring(arguments.keyring), now_utc(), channel)
                shared = verify_published_artifacts(arguments.site_root, manifest)
                if not shared:
                    continue
                records[channel] = {"sequence": manifest["sequence"], "shared": shared,
                                    "release": _release_from_path(shared[0]["path"]),
                                    "manifest_sha256": manifest["manifest_sha256"]}
            except (OSError, MirrorError, mv.VerifyError):
                # Disabling must also work without keys or with damaged legacy files.
                continue
    return records


ARTIFACT = re.compile(r"/update/releases/([0-9]{1,5}(?:\.[0-9]{1,5}){2,3})/(site/)?[A-Za-z0-9][A-Za-z0-9._-]{0,120}\.(?:msi|msp|apk)")


def checked_path(root, relative):
    path = root / relative
    if path.resolve() != path.absolute() or path.is_symlink():
        raise MirrorError("unsafe_publish_path", relative)
    return path


def file_record(item):
    return {k: item[k] for k in ("path", "size", "sha256")}


def full_pair(items):
    pair = [item for item in items if not item["path"].endswith(".msp")]
    if (len(pair) != 2 or {item["platform"] for item in pair} != {"windows", "android"}
            or any(not ARTIFACT.fullmatch(item["path"]) or
                   not item["path"].endswith(".msi" if item["platform"] == "windows" else ".apk")
                   for item in pair)):
        raise MirrorError("site_bundle_installers_invalid")
    return pair


def remember_files(state, previous):
    # Only signed files previously published by us may become deletion candidates.
    known = {item["path"]: item for item in previous.get("managed_files", [])}
    for snapshot in (previous, state):
        for item in snapshot.get("installers", []) + snapshot.get("shared", []):
            known[item["path"]] = file_record(item)
    state["managed_files"] = list(known.values())


def transaction_paths(root, private, plan):
    return [checked_path(root, "miga/index.html"), state_path(private),
            checked_path(root, str(published_manifest_path(root, plan["channel"]).relative_to(root))
                         + ("" if plan["enabled"] else ".disabled"))]


def recover_publication(private, root):
    for committed in (False, True):
        marker = private / ("publication.done" if committed else "publication.pending")
        if not marker.exists():
            continue
        plan = json.loads(marker.read_text("utf8"))
        token = plan["token"]
        if not re.fullmatch("[0-9a-f]{32}", token) or plan["root"] != str(root.absolute()):
            raise MirrorError("state_invalid", "publication transaction")
        for path, existed in zip(transaction_paths(root, private, plan), plan["existed"]):
            backup = path.with_name("." + path.name + "." + token)
            path.with_name("." + path.name + ".tmp." + token).unlink(missing_ok=True)
            if not committed:
                if not existed:
                    path.unlink(missing_ok=True)
                elif backup.exists() and (not path.exists() or not backup.samefile(path)):
                    os.replace(backup, path)
            backup.unlink(missing_ok=True)
        for item in plan["created"]:
            if not ARTIFACT.fullmatch(item["path"]):
                raise MirrorError("state_invalid")
            target = checked_path(root, item["path"][1:])
            target.with_name("." + target.name + "." + token).unlink(missing_ok=True)
            if not committed:
                if target.exists():
                    verify_artifact(target, item["size"], item["sha256"])
                    target.unlink()
                prune_empty(target.parent, root / "update/releases")
        marker.unlink()


def prune_empty(directory, stop):
    while directory != stop and directory.is_dir() and not any(directory.iterdir()):
        directory.rmdir()
        directory = directory.parent


def publish_release(state_dir: Path, site_root: Path, state: dict, manifest_bytes: bytes,
                    artifacts: dict[str, tuple[Path, int, str]], page_installers: list[dict],
                    mode: str) -> dict:
    """Prepare immutable objects before switching links. A private intent survives SIGKILL."""
    previous = load_state(state_dir)
    state.update(mode=mode, updated_at=iso(now_utc()), installers=full_pair(page_installers),
                 manifest_sha256=hashlib.sha256(manifest_bytes).hexdigest())
    state["publications"] = publications(state)
    # Commit the cleanup barrier WITH the new links. The portal database is
    # separate and may still point to the old pair after a crash or failed save.
    if state.get("full_portal") or previous.get("portal_links_error"):
        state["portal_links_error"] = "portal_links_pending"
    remember_files(state, previous)
    token = os.urandom(16).hex()
    plan = dict(token=token, root=str(site_root.absolute()), channel=state["channel"],
                enabled=state["enabled"], created=[])
    paths = transaction_paths(site_root, state_dir, plan)
    plan["existed"] = [path.exists() for path in paths]
    pending = state_dir / "publication.pending"

    def public_directory(directory):
        if directory != site_root:
            public_directory(directory.parent)
        if not directory.exists():
            directory.mkdir(parents=True)
            directory.chmod(0o755)

    context = _publication_token.set(token)
    try:
        for url, (source, size, digest) in artifacts.items():
            if not ARTIFACT.fullmatch(url):
                raise MirrorError("manifest_path_invalid", url)
            target = checked_path(site_root, url[1:])
            if target.exists():
                verify_artifact(target, size, digest)
            else:
                verify_artifact(source, size, digest)
                plan["created"].append(dict(path=url, size=size, sha256=digest))
        write_atomic(pending, json.dumps(plan).encode(), 0o600)
        for path in paths:
            if path.exists():
                backup = path.with_name("." + path.name + "." + token)
                if os.name == "nt":
                    write_atomic(backup, path.read_bytes(), 0o600)
                else:
                    os.link(path, backup)
        for item in plan["created"]:
            source, size, digest = artifacts[item["path"]]
            target = checked_path(site_root, item["path"][1:])
            public_directory(target.parent)
            temp = target.with_name("." + target.name + "." + token)
            with source.open("rb") as src, temp.open("xb") as dst:
                shutil.copyfileobj(src, dst)
                dst.flush()
                os.fsync(dst.fileno())
            verify_artifact(temp, size, digest)
            temp.chmod(0o644)
            if os.name == "nt":
                temp.rename(target)  # Windows rename refuses to overwrite an existing file.
            else:
                os.link(temp, target)
                temp.unlink()
        for item in state["installers"]:
            verify_artifact(checked_path(site_root, item["path"][1:]), item["size"], item["sha256"])
        page_path, _, manifest_path = paths
        public_directory(page_path.parent)
        public_directory(manifest_path.parent)
        if not state["enabled"] and not (site_root / ".manifests-disabled").exists():
            write_atomic(site_root / ".manifests-disabled", b"")
        write_atomic(page_path, page.render(state).encode("utf-8"))
        save_state(state_dir, state)
        write_atomic(manifest_path, manifest_bytes)
        pending.replace(state_dir / "publication.done")
        return state
    except OSError as error:
        raise MirrorError("publish_failed", str(error)) from error
    finally:
        _publication_token.reset(context)
        recover_publication(state_dir, site_root)


def page_entries(origin: str, release: str, mode: str, installers: list[dict],
                 shared: list[dict]) -> list[dict]:
    source = installers if mode == "push" else shared
    entries = []
    for item in source:
        kind = item.get("platform") or item.get("kind")
        platform = "windows" if kind in ("windows", "msi", "msp") else "android"
        entries.append({
            "platform": platform,
            "name": item["name"],
            "release": release,
            "size": item["size"],
            "sha256": item["sha256"],
            "path": item["path"],
            "url": origin.rstrip("/") + item["path"],
        })
    return full_pair(entries)


# ---------------------------------------------------------------------------------------
# Operations
# ---------------------------------------------------------------------------------------
def _service_active():
    """True/False when systemd can answer, None on a host without systemd (P2 §5.4 UI)."""
    import subprocess

    if not Path("/run/systemd/system").is_dir():
        return None
    result = subprocess.run(["systemctl", "is-active", "--quiet", SERVICE_NAME], check=False,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return result.returncode == 0


def suggested_channel(arguments):
    # Only an absent stable release can lead to a QA suggestion. Never accept
    # a bad signature or silently switch an already published channel.
    if getattr(arguments, "state_dir", None) == DEFAULT_STATE_DIR:
        try:
            keys = load_keyring(DEFAULT_KEYRING) if DEFAULT_KEYRING.exists() else RELEASE_KEYS
            with tempfile.TemporaryDirectory() as tmp:
                try:
                    github_release("stable", None, keys, Path(tmp), preview=True)
                except MirrorError as exc:
                    if exc.code == "github_release_missing":
                        github_release("qa", None, keys, Path(tmp), preview=True)
                        return "qa"
        except (MirrorError, mv.VerifyError, OSError):
            pass
    return "stable"


def portal_schema(service_dir, site_mode):
    if site_mode != "full":
        return None
    repository = Path("/var/lib/miga-rules/current/src/repository.php")
    try:
        text = repository.read_text("utf-8", errors="replace")
    except OSError:
        return None
    match = re.search(r"\bconst\s+SCHEMA\s*=\s*([0-9]+)\s*;", text)
    return int(match.group(1)) if match else None


def op_status(arguments) -> dict:
    state = load_state(arguments.state_dir)
    service_dir = Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR))
    configured = service_dir / "site-origin"
    origin = state.get("origin") or (configured.read_text("ascii").strip() if configured.is_file() else None)
    # A crash after staging the release can leave nginx serving the old page.
    legacy_site = nginx.STATIC in (nginx.legacy() or "")
    site_mode = "full" if (service_dir / "portal-host").is_file() else "light"
    base = origin.rstrip("/") if origin else None
    site_url = (base + "/" if site_mode == "full" else base + "/miga/") if base else None
    login_url = (base + "/?p=login") if base and site_mode == "full" else None
    download_url = (base + ("/?p=download" if site_mode == "full" else "/miga/")) if base else None
    result = {
        "configured": bool(state.get("origin")) and not legacy_site,
        "enabled": not legacy_site and bool(state.get("enabled")) and not (arguments.site_root / ".manifests-disabled").exists(),
        "origin": origin,
        "host": urllib.parse.urlsplit(origin).hostname if origin else None,
        "channel": state.get("channel"),
        "source_channel": state.get("source_channel") or state.get("channel"),
        "release_only_supported": True,
        "cleanup_error": state.get("cleanup_error"),
        "release": state.get("release"),
        "previous_release": state.get("previous_release"),
        "sequence": state.get("sequence"),
        "manifest_sha256": state.get("manifest_sha256"),
        "mode": state.get("mode"),
        "site_mode": site_mode,
        "github_supported": True,
        "site_setup_v2": True,
        "legacy_site": legacy_site,
        "suggested_channel": state.get("source_channel") or state.get("channel") or "stable",
        "source": state.get("source"),
        "checked_at": state.get("checked_at"),
        "last_error": state.get("last_error"),
        "owner_request_id": ((service_dir / "owner-request-id").read_text().strip()
                             if (service_dir / "owner-request-id").is_file() else None),
        "upstream": state.get("upstream"),
        "site_url": site_url,
        "login_url": login_url,
        "download_url": download_url,
        "update_url": (state["origin"].rstrip("/") + "/update/%s/v2/manifest.json" % state["channel"])
        if state.get("origin") and state.get("channel") else None,
        "site_update_supported": True,
        "module_revision": MODULE_REVISION,
        "portal_schema": portal_schema(service_dir, site_mode),
        "portal_schema_required": PORTAL_SCHEMA_REQUIRED,
        "portal_links_error": state.get("portal_links_error"),
        "runtime_error": state.get("runtime_error"),
        "installers": state.get("installers", []),
        "updated_at": state.get("updated_at"),
        "journal": journal_tail(arguments.state_dir, 20),
        "https": op_check_https(arguments)["https"],
        "service_script": str(Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR)) / "miga-site.py"),
        "run_user": getattr(arguments, "run_user", DEFAULT_RUN_USER),
        # P2 §5.4: publishing and service state are separate facts for the admin UI.
        "service_active": _service_active(),
    }
    return result


def _certificate_info(certificate: Path) -> dict:
    try:
        decoded = ssl._ssl._test_decode_cert(str(certificate))  # noqa: SLF001 - stdlib has no public API
    except (ValueError, OSError):
        decoded = None
    if not decoded:
        return {"state": "untrusted", "not_after": None, "subject": None}
    not_after = decoded.get("notAfter")
    try:
        expiry = datetime.fromtimestamp(ssl.cert_time_to_seconds(not_after), timezone.utc)
    except (TypeError, ValueError):
        return {"state": "untrusted", "not_after": None, "subject": decoded.get("subject")}
    days = (expiry - now_utc()).days
    if days < 0:
        return {"state": "expired", "not_after": iso(expiry), "subject": decoded.get("subject")}
    if days <= 14:
        return {"state": "expiring", "not_after": iso(expiry), "subject": decoded.get("subject"),
                "days_left": days}
    return {"state": "working", "not_after": iso(expiry), "subject": decoded.get("subject"),
            "days_left": days}


def op_check_https(arguments) -> dict:
    certificate = arguments.tls_dir / "cert.pem"
    private_key = arguments.tls_dir / "key.pem"
    state = load_state(arguments.state_dir)
    info = {"state": "missing", "not_after": None}
    if (Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR)) / "nginx-managed").exists():
        try:
            host = urllib.parse.urlsplit(state.get("origin") or "").hostname
            peer = nginx.trusted(host)
            info = {"state": "working", "not_after": iso(datetime.fromtimestamp(
                ssl.cert_time_to_seconds(peer["notAfter"]), timezone.utc))}
        except (OSError, ValueError, KeyError):
            info = {"state": "untrusted", "not_after": None}
    elif certificate.is_file() and private_key.is_file():
        try:
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.load_cert_chain(str(certificate), str(private_key))
        except (ssl.SSLError, OSError) as error:
            info = {"state": "untrusted", "detail": str(error), "not_after": None}
        else:
            info = _certificate_info(certificate)
    else:
        info["detail"] = "certificate or private key is missing"
    if info["state"] in ("working", "expiring") and state.get("origin") and state.get("enabled"):
        url = state["origin"].rstrip("/") + "/update/%s/v2/manifest.json" % state["channel"]
        try:
            with urllib.request.urlopen(urllib.request.Request(url, method="GET"), timeout=15) as response:
                body = response.read(MAX_MANIFEST_BYTES + 1)
            if hashlib.sha256(body).hexdigest() != state.get("manifest_sha256"):
                info = dict(info, state="mismatch", detail="the site serves a different manifest")
            else:
                info["manifest_ok"] = True
                info["url"] = url
        except urllib.error.HTTPError as error:
            info = dict(info, state="unreachable" if error.code >= 500 else "no_manifest",
                        detail="HTTP %d" % error.code)
        except (urllib.error.URLError, ssl.SSLError, OSError) as error:
            reason = getattr(error, "reason", error)
            state_name = "untrusted" if isinstance(error, ssl.SSLError) or isinstance(
                reason, ssl.SSLCertVerificationError) else "error"
            info = dict(info, state=state_name, detail=str(reason)[:200])
    return {"https": info}


def _require_origin(value: str) -> str:
    try:
        return mv.normalize_origin(value)
    except mv.VerifyError as error:
        raise MirrorError("invalid_origin", error.detail) from error


def _publish_from_staging(arguments, staging: Path, origin: str, mode: str) -> dict:
    channel = arguments.channel
    keyring = load_keyring(arguments.keyring)
    now = now_utc()
    bundle_path = staging / "site-bundle.json"
    manifest_path = staging / "update" / channel / "v2" / "manifest.json"
    if not bundle_path.is_file():
        raise MirrorError("site_bundle_missing")
    if not manifest_path.is_file():
        raise MirrorError("manifest_missing")
    bundle = verify_site_bundle(read_bounded(bundle_path, MAX_BUNDLE_BYTES), keyring, now, origin, channel)
    manifest_bytes = read_bounded(manifest_path, MAX_MANIFEST_BYTES)
    if hashlib.sha256(manifest_bytes).hexdigest() != bundle["update_manifest_sha256"]:
        raise MirrorError("site_bundle_manifest_hash_mismatch")
    manifest = verify_signed_manifest(manifest_bytes, keyring, now, channel)
    if manifest["sequence"] != bundle["sequence"]:
        # B6: the reference publisher and this verifier share one contract — the
        # site-bundle sequence is the signed manifest sequence, not a second counter.
        raise MirrorError("site_bundle_sequence_mismatch",
                          "bundle=%s manifest=%s" % (bundle["sequence"], manifest["sequence"]))
    current = load_state(arguments.state_dir)
    records = publication_history(arguments, current)
    previous = records.get(channel, {})
    if manifest["sequence"] == previous.get("sequence") and previous.get("manifest_sha256") != manifest["manifest_sha256"]:
        raise MirrorError("published_manifest_mismatch")
    if isinstance(previous.get("sequence"), int) and manifest["sequence"] < previous["sequence"]:
        raise MirrorError("sequence_rolled_back",
                          "%s < %s" % (manifest["sequence"], previous["sequence"]))
    release = bundle["release"]
    directory = release_directory(release)
    artifacts: dict[str, tuple[Path, int, str]] = {}
    shared = []
    for platform, path_key, size_key, sha_key, extension in (
            ("windows", "windows_path", "windows_size", "windows_sha256", ".msi"),
            ("android", "android_path", "android_size", "android_sha256", ".apk"),
            ("windows", "msp_path", "msp_size", "msp_sha256", ".msp")):
        path = manifest.get(path_key)
        if not path:
            continue
        kind = "msp" if extension == ".msp" else extension.lstrip(".")
        source = staging / path.lstrip("/")
        verify_artifact(source, manifest[size_key], manifest[sha_key])
        artifacts[path] = (source, manifest[size_key], manifest[sha_key])
        shared.append({"kind": kind, "platform": platform, "name": Path(path).name,
                       "path": path, "size": manifest[size_key], "sha256": manifest[sha_key]})
    installers = []
    for installer in bundle["installers"]:
        common = next((item for item in shared if item["kind"] != "msp" and
                       all(item[key] == installer[key] for key in ("platform", "name", "size", "sha256"))), None)
        if common:
            installers.append(common)
            continue
        path = "%s/site/%s" % (directory, installer["name"])
        source = staging / path.lstrip("/")
        verify_artifact(source, installer["size"], installer["sha256"])
        artifacts[path] = (source, installer["size"], installer["sha256"])
        installers.append({"platform": installer["platform"], "name": installer["name"],
                           "path": path, "size": installer["size"], "sha256": installer["sha256"]})
    if all(item in shared for item in installers):
        mode = "pull"
    portal = (Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR)) / "portal-host").is_file()
    state = {
        "schema": 1,
        "origin": origin,
        "host": urllib.parse.urlsplit(origin).hostname,
        "channel": channel,
        "release": release,
        "previous_release": (previous.get("previous_release") if previous.get("release") == release
                             else previous.get("release")),
        "publications": records,
        "enabled": not current.get("origin") or bool(current.get("enabled")),
        "sequence": manifest["sequence"],
        "mode": mode,
        "upstream": current.get("upstream"),
        "generated_at": iso(now),
        "notes_ru": manifest.get("window_notes") or bundle.get("notes_ru"),
        "shared": shared,
        "installers": installers,
        "full_portal": portal,
        "site_asset": current.get("site_asset"),
    }
    if current.get("runtime_error"):
        state["runtime_error"] = current["runtime_error"]
    try:
        state = publish_release(arguments.state_dir, arguments.site_root, state, manifest_bytes, artifacts,
                                page_entries(origin, release, mode, installers, shared), mode)
    except MirrorError as error:
        raise MirrorError(error.code, error.detail + " (the previous release stayed on the site)")
    refresh_runtime_safe(arguments)
    journal(arguments.state_dir, "publish", "release=%s sequence=%s mode=%s origin=%s"
            % (release, manifest["sequence"], mode, origin))
    refresh_portal_links(arguments, sys.modules[__name__])
    return {"ok": True, "release": release, "sequence": manifest["sequence"], "mode": mode,
            "origin": origin, "manifest_sha256": state["manifest_sha256"],
            "url": origin.rstrip("/") + "/miga/"}


def _is_root() -> bool:
    return hasattr(os, "geteuid") and os.geteuid() == 0


def _systemd_running() -> bool:
    return _is_root() and Path("/run/systemd/system").is_dir()


SERVICE_SCRIPT_FILES = ("miga-site.py", "miga_site_page.py", "miga_fastcgi.py")


def refresh_service_scripts(arguments, retry_restart=False):
    """Makes the static HTTPS service use the scripts shipped in this module.

    A module-only update (install-admin.sh --mirror-only) replaces the mirror code first.
    Without this step the running service would keep the previous CSP (without the copy
    script hash) and block the new page script until the next site-mode apply.
    """
    service_dir = Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR))
    if not (service_dir / "miga-site.py").is_file():
        return "absent"
    changed = False
    for name in SERVICE_SCRIPT_FILES:
        source = HERE / name
        if not source.is_file():
            continue
        target = service_dir / name
        data = source.read_bytes()
        try:
            if target.is_file() and not target.is_symlink() and target.read_bytes() == data:
                continue
        except OSError:
            pass
        if target.is_symlink():
            raise MirrorError("site_permissions_invalid", target.name)
        write_atomic(target, data, 0o644)
        try:
            os.chmod(target, 0o644)
        except OSError:
            pass
        changed = True
    if (changed or retry_restart) and _systemd_running():
        import subprocess

        try:
            result = subprocess.run(["systemctl", "try-restart", SERVICE_NAME], check=False,
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
            if result.returncode != 0:
                raise MirrorError("restart_failed")
            active = subprocess.run(["systemctl", "is-active", "--quiet", SERVICE_NAME], check=False,
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
        except (OSError, subprocess.SubprocessError) as error:
            raise MirrorError("restart_failed") from error
        if active.returncode != 0:
            raise MirrorError("restart_failed")
    if retry_restart and not _systemd_running():
        # A previous restart failure can only be cleared by a confirmed restart.
        # An unchanged script copy is not confirmation that the service reloaded.
        raise MirrorError("restart_failed")
    if changed:
        return "updated"
    return "restarted" if retry_restart else "current"


def refresh_runtime_safe(arguments):
    try:
        previous = load_state(arguments.state_dir).get("runtime_error")
    except (MirrorError, OSError):
        previous = None
    try:
        # A stored runtime error may describe a service that stayed on old scripts/CSP.
        # Rechecking identical files is not recovery: force a real try-restart and clear
        # only after systemctl confirms it.
        code = refresh_service_scripts(arguments, retry_restart=bool(previous))
    except (MirrorError, OSError) as error:
        code = getattr(error, "code", "refresh_failed")
        journal(arguments.state_dir, "site_runtime", code)
    try:
        state = load_state(arguments.state_dir)
        if code in ("updated", "current", "restarted", "absent"):
            if state.pop("runtime_error", None) is not None:
                save_state(arguments.state_dir, state)
        elif state.get("runtime_error") != code:
            state["runtime_error"] = code
            save_state(arguments.state_dir, state)
    except (MirrorError, OSError):
        pass
    return code


def op_deploy(arguments) -> dict:
    origin = _require_origin(arguments.origin)
    staging = Path(arguments.staging)
    if not staging.is_dir():
        raise MirrorError("staging_missing", str(staging))
    with publication_lock(arguments):
        result = _publish_from_staging(arguments, staging, origin, "push")
        result["published"] = True
        if getattr(arguments, "manage_service", False):
            # B4: both `deploy` and `publish` support --manage-service and --site-port.
            # The release is already published at this point; a service failure must be
            # reported separately (P2 §5.4), never as "nothing happened".
            service = _install_service(arguments)
            result["service"] = service
            result["service_started"] = service.get("service_started", False)
            if service.get("service_error"):
                journal(arguments.state_dir, "service_failed", str(service["service_error"]))
            elif service.get("service_started"):
                # A successful service install/start is also a recovery point for a stale
                # runtime warning left by an earlier failed script refresh/restart.
                refresh_runtime_safe(arguments)
        return result


def _ensure_mode(path: Path, mode: int, owner_group: str | None = None, strict: bool = False) -> None:
    """Applies a mode and (when running as root) a root:group ownership to a path.

    `strict` is used for the paths the static service must read: a failed chown is then a
    deployment error instead of a silently ignored one (review P2 §5.3).
    """
    os.chmod(path, mode)
    if not owner_group or os.name != "posix" or not _is_root():
        return
    try:
        import grp

        os.chown(path, 0, grp.getgrnam(owner_group).gr_gid)
    except (ImportError, KeyError) as error:
        if strict:
            raise MirrorError("site_user_missing", "group %s is unavailable: %s" % (owner_group, error)) from error
    except (PermissionError, OSError) as error:
        if strict:
            raise MirrorError("site_permissions_invalid",
                              "cannot change the owner of %s: %s" % (path, error)) from error


def _ensure_run_user(run_user: str) -> None:
    """Creates the service account and fails closed if it is still missing (POSIX root only)."""
    if os.name != "posix" or not _is_root():
        return
    import subprocess

    result = subprocess.run(["/usr/sbin/useradd", "--system", "--no-create-home", "--shell", "/usr/sbin/nologin",
                             run_user], check=False, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    try:
        import pwd

        pwd.getpwnam(run_user)
    except (ImportError, KeyError) as error:
        raise MirrorError("site_user_missing",
                          "service user %s could not be created (useradd exit %d): %s"
                          % (run_user, result.returncode, (result.stderr or b"").decode("utf-8", "replace")[:200])) from error


def _mode_access_probe(path: Path) -> bool:
    """Mode-bit fallback: readable by someone and traversable through every parent."""
    try:
        for parent in [path, *path.parents]:
            mode = os.stat(parent).st_mode
            if parent == path:
                if not (mode & 0o044):
                    return False
            elif not (mode & 0o011):
                return False
        return True
    except OSError:
        return False


def _default_access_probe(run_user: str):
    """Returns probe(path) -> bool for "the run user can read this path and traverse parents".

    On a POSIX host running as root the real service account is asked (`sudo -n -u ... test -r`),
    which also covers parent-directory traversal; elsewhere (developer Windows stand, tests) the
    available mode bits are checked, with an injectable probe for negative tests. Review P3: a
    host without `sudo` must still answer with a structured `site_permissions_invalid`, so a
    missing binary (or any OSError) falls back to the mode-bit probe instead of raising
    FileNotFoundError through the JSON CLI boundary.
    """
    if os.name == "posix" and _is_root() and shutil.which("sudo"):
        def probe(path: Path) -> bool:
            import subprocess

            try:
                result = subprocess.run(["sudo", "-n", "-u", run_user, "test", "-r", str(path)],
                                        check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            except OSError:
                return _mode_access_probe(path)
            return result.returncode == 0
        return probe

    return _mode_access_probe


def _verify_run_user_access(paths, run_user: str, probe=None) -> None:
    check = probe or _default_access_probe(run_user)
    for path in paths:
        if not check(path):
            raise MirrorError("site_permissions_invalid",
                              "%s is not readable/traversable by the service user %s" % (path, run_user))


def prepare_site_runtime(arguments) -> dict:
    """Prepares a runnable static site service (B3).

    The admin bundle is root-only (umask 077, files 0600), so the service script is copied
    into a dedicated world-readable directory; the TLS private key is made group-readable
    by the service user only; the published tree is readable by everyone (content is public).
    Every permission required by the unit is verified and a precise error is raised.
    """
    import subprocess

    run_user = getattr(arguments, "run_user", DEFAULT_RUN_USER)
    service_dir = Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR))
    unit_dir = Path(getattr(arguments, "unit_dir", DEFAULT_UNIT_DIR))
    site_root = Path(arguments.site_root)
    tls_dir = Path(arguments.tls_dir)
    port = int(getattr(arguments, "site_port", DEFAULT_SITE_PORT) or DEFAULT_SITE_PORT)

    # Dedicated unprivileged account (fail-closed on POSIX root; the Windows developer stand
    # only exercises the file layout/permissions below).
    _ensure_run_user(run_user)

    # 1. Service script in a readable directory: root:root 0755 dir, 0644 file.
    service_dir.mkdir(parents=True, exist_ok=True)
    for parent in (service_dir.parent, service_dir):
        _ensure_mode(parent, 0o755)
    source = HERE / "miga-site.py"
    if not source.is_file():
        raise MirrorError("site_runtime_missing", "%s is not part of the admin bundle" % source.name)
    script = service_dir / "miga-site.py"
    write_atomic(script, source.read_bytes(), 0o644)
    os.chmod(script, 0o644)
    for page_dependency in ("miga_site_page.py", "miga_fastcgi.py"):
        dependency = HERE / page_dependency
        if dependency.is_file():
            write_atomic(service_dir / page_dependency, dependency.read_bytes(), 0o644)
            os.chmod(service_dir / page_dependency, 0o644)

    if getattr(arguments, "nginx", False) or (service_dir / "nginx-managed").is_file():
        site_root.mkdir(parents=True, exist_ok=True)
        _ensure_mode(site_root.parent, 0o755, strict=True)
        _ensure_mode(site_root, 0o755)
        # The bootstrap page may have been created by root with umask 077.
        public = site_root / "miga"
        if public.is_symlink():
            raise MirrorError("site_permissions_invalid", "unexpected public directory link")
        if public.is_dir():
            _ensure_mode(public, 0o755)
        template = SITE_UNIT_TEMPLATE.read_text()
        unit = (template.replace("@RUN_USER@", run_user).replace("@ROOT@", str(site_root))
                .replace("@SERVICE_SCRIPT@", str(script)).replace("@SERVICE_DIR@", str(service_dir))
                .replace(" --certificate @TLS_DIR@/cert.pem --private-key @TLS_DIR@/key.pem --port @PORT@", " --nginx")
                .replace(" @TLS_DIR@", "")
                .replace("Group=" + run_user + "\n", "Group=www-data\nSupplementaryGroups=" + run_user +
                         "\nRuntimeDirectory=miga-site-nginx\nRuntimeDirectoryMode=0750\n")
                .replace("=CAP_NET_BIND_SERVICE", "="))
        target = unit_dir / SERVICE_NAME
        write_atomic(target, unit.encode())
        return {"service_script": str(script), "unit": str(target), "run_user": run_user,
                "site_port": port, "site_root": str(site_root), "tls_dir": str(tls_dir)}

    # 2. TLS material: certificate public, private key readable by the service group only.
    # Parent traversal is part of the contract: /etc/miga-site must be traversable by the
    # service user, otherwise the private key is unreadable even with correct file bits.
    tls_dir.mkdir(parents=True, exist_ok=True)
    parent = tls_dir.parent
    try:
        mode = os.stat(parent).st_mode
    except OSError as error:
        raise MirrorError("site_permissions_invalid", "cannot inspect %s: %s" % (parent, error)) from error
    if not (mode & 0o011):
        # Only the site-owned TLS parent is adjusted; ancestors above it are checked but never
        # chmod-ed (that would weaken unrelated system directories). Review P3 for admins: a
        # parent created as 0700 becomes 0711 — the service user can traverse it but cannot
        # list it, so the TLS directory stays private and its exact path must be known.
        _ensure_mode(parent, mode | 0o011, strict=True)
    for ancestor in parent.parents:
        try:
            ancestor_mode = os.stat(ancestor).st_mode
        except OSError as error:
            raise MirrorError("site_permissions_invalid", "cannot inspect %s: %s" % (ancestor, error)) from error
        if not (ancestor_mode & 0o011):
            raise MirrorError("site_permissions_invalid",
                              "%s is not traversable for the service user (fix its permissions manually)" % ancestor)
    _ensure_mode(tls_dir, 0o750, run_user, strict=True)
    certificate = tls_dir / "cert.pem"
    private_key = tls_dir / "key.pem"
    if not certificate.is_file() or not private_key.is_file():
        raise MirrorError("tls_identity_missing",
                          "%s and %s must exist before the site can be enabled" % (certificate, private_key))
    _ensure_mode(certificate, 0o644)
    _ensure_mode(private_key, 0o640, run_user, strict=True)

    # 3. Published tree readable/traversable by the service user.
    site_root.mkdir(parents=True, exist_ok=True)
    if site_root == DEFAULT_SITE_ROOT:
        _ensure_mode(site_root.parent, 0o755, strict=True)
    for directory, _dirs, files in os.walk(site_root):
        _ensure_mode(Path(directory), 0o755)
        for name in files:
            path = Path(directory) / name
            if not path.is_symlink():
                _ensure_mode(path, 0o644)

    # 4. Unit: ExecStart points at the readable copy, never at the root-only bundle.
    template = SITE_UNIT_TEMPLATE.read_text(encoding="utf-8")
    unit = template.replace("@ROOT@", str(site_root)) \
        .replace("@TLS_DIR@", str(tls_dir)) \
        .replace("@PORT@", str(port)) \
        .replace("@SERVICE_SCRIPT@", str(script)) \
        .replace("@SERVICE_DIR@", str(service_dir)) \
        .replace("@RUN_USER@", run_user)
    unit_dir.mkdir(parents=True, exist_ok=True)
    target = unit_dir / SERVICE_NAME
    write_atomic(target, unit.encode("utf-8"), 0o644)
    os.chmod(target, 0o644)

    # 5. Verify the permissions the unit depends on (fail-closed before systemctl).
    if not os.access(script, os.R_OK):
        raise MirrorError("site_permissions_invalid", "%s is not readable" % script)
    if not (os.stat(private_key).st_mode & 0o040):
        raise MirrorError("site_permissions_invalid", "%s is not group-readable" % private_key)
    if not (os.stat(script).st_mode & 0o004):
        raise MirrorError("site_permissions_invalid", "%s is not world-readable" % script)
    # Ask the actual service account (POSIX root) or check mode bits/ancestors elsewhere.
    _verify_run_user_access([script, tls_dir, certificate, private_key,
                             site_root / "miga" / "index.html"], run_user,
                            probe=getattr(arguments, "access_probe", None))
    return {"service_script": str(script), "unit": str(target), "run_user": run_user,
            "site_port": port, "site_root": str(site_root), "tls_dir": str(tls_dir)}


def _install_service(arguments) -> dict:
    """Prepares and (when systemd is present) starts the site service.

    Returns the runtime facts; `service_started` is true only after `systemctl is-active`
    confirms the unit. Failures are reported in `service_error` instead of hiding the fact
    that the release itself was published (review P2 §5.4).
    """
    import subprocess

    prepared = prepare_site_runtime(arguments)
    prepared["service_started"] = False
    prepared["service_error"] = None
    if not (_is_root() and Path("/run/systemd/system").is_dir()):
        prepared["service_error"] = "systemd is unavailable on this host" if _is_root() else "not running as root"
        return prepared
    subprocess.run(["systemctl", "daemon-reload"], check=False,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    enable = subprocess.run(["systemctl", "enable", "--now", SERVICE_NAME], check=False,
                            stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    active = subprocess.run(["systemctl", "is-active", "--quiet", SERVICE_NAME], check=False,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if enable.returncode != 0 or active.returncode != 0:
        prepared["service_error"] = "systemctl enable --now failed (exit %d; is-active exit %d): %s" % (
            enable.returncode, active.returncode,
            (enable.stderr or b"").decode("utf-8", "replace")[:200])
        return prepared
    prepared["service_started"] = True
    return prepared


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def _download(url: str, destination: Path, limit: int) -> None:
    if not url.startswith("https://"):
        raise MirrorError("insecure_upstream", url)
    request = urllib.request.Request(url, method="GET")
    try:
        with urllib.request.build_opener(_NoRedirect()).open(request, timeout=120) as response:
            length = response.headers.get("Content-Length")
            if length is not None and int(length) > limit:
                raise MirrorError("artifact_too_large", url)
            destination.parent.mkdir(parents=True, exist_ok=True)
            written = 0
            with open(destination, "wb") as stream:
                while True:
                    chunk = response.read(256 * 1024)
                    if not chunk:
                        break
                    written += len(chunk)
                    if written > limit:
                        raise MirrorError("artifact_too_large", url)
                    stream.write(chunk)
                stream.flush()
                os.fsync(stream.fileno())
    except urllib.error.HTTPError as error:
        raise MirrorError("upstream_http_error", "HTTP %d for %s" % (error.code, url)) from error
    except (urllib.error.URLError, OSError) as error:
        raise MirrorError("upstream_unreachable", str(error)) from error


RELEASE_KEYS = {'schema': 1, 'keys': [{'key_id': 'miga-upd-2026a', 'alg': 'ES256-DER', 'public_key_spki': 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEoY/KEGh9oFtBQGJjbDXGBnKICu/r9Cd6SrDiI6KJ2esSXHjC7wA0pKhHjGATGY/dnPoXWB2QT2UEOoDB4UK/Tg==', 'spki_sha256': 'c2f6bad3bc70de167766c05e68bb50a8b626069e9b06bf782e6e259776b7357a', 'valid_from': '2026-01-01T00:00:00Z', 'valid_to': '2031-01-01T00:00:00Z'}, {'key_id': 'miga-upd-2026b', 'alg': 'ES256-DER', 'public_key_spki': 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAESr7dFyx5JVbsK9eVpHU4scB9MR4JkfV3m0Tz5F7Vg5tZFz7affHSnv9xcTUGgF08AXgLNJT0ZlIWB5KKNNJmPw==', 'spki_sha256': '251c8989b20daf4b2abd1ab80fb731b6de72818232b31c23510facad0366374b', 'valid_from': '2026-01-01T00:00:00Z', 'valid_to': '2031-01-01T00:00:00Z'}]}


GITHUB_REPO = "Nspection/miga"
GITHUB_ORIGIN = "https://github.com"
GITHUB_API = "https://api.github.com/repos/" + GITHUB_REPO + "/releases"
UNIT_MARKER = "# Managed by MIGA GitHub mirror\n"


class ReleaseRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        url = urllib.parse.urlsplit(newurl)
        if url.scheme != "https" or url.netloc not in {
                "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"}:
            raise MirrorError("github_unavailable")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def github_fetch(url, dest, limit, timeout=60):
    try:
        request = urllib.request.Request(url, headers={"User-Agent": "MIGA-site/1.4.2"})
        with urllib.request.build_opener(ReleaseRedirect()).open(request, timeout=timeout) as response:
            dest.parent.mkdir(parents=True, exist_ok=True)
            with dest.open("wb") as stream:
                size = 0
                while chunk := response.read(256 * 1024):
                    size += len(chunk)
                    if size > limit:
                        raise MirrorError("artifact_too_large")
                    stream.write(chunk)
    except (OSError, ValueError, urllib.error.URLError) as exc:
        raise MirrorError("github_unavailable") from exc


def github_release(channel, folder, keyring, staging, preview=False):
    # The tag selects a candidate. Only a signed v2 manifest authorizes its files.
    index = staging / "releases.json"
    def fetch(url, dest, limit):
        if preview:
            github_fetch(url, dest, limit, timeout=4)
        else:
            github_fetch(url, dest, limit)
    if not preview or not index.exists():
        fetch(GITHUB_API + "?per_page=50", index, 8 * 1024 * 1024)
    try:
        releases = json.loads(index.read_bytes())
    except ValueError as exc:
        raise MirrorError("github_unavailable") from exc
    if not isinstance(releases, list):
        raise MirrorError("github_unavailable")
    if folder:
        for name in ("MIGA.msi", "MIGA.apk"):
            path = folder / name
            if not path.is_file() or path.is_symlink() or path.stat().st_size > MAX_ARTIFACT_BYTES:
                raise MirrorError("folder_signature_mismatch")
        pair = (sha256_file(folder / "MIGA.msi"), sha256_file(folder / "MIGA.apk"))
    for item in releases:
        if not isinstance(item, dict) or item.get("draft") is not False:
            continue
        if item.get("prerelease") is not (channel == "qa"):
            continue
        tag = item.get("tag_name", "")
        if not isinstance(tag, str) or not NAME.fullmatch(tag):
            continue
        entries = item.get("assets")
        if not isinstance(entries, list):
            raise MirrorError("github_release_missing")
        assets = {a["name"] for a in entries if isinstance(a, dict) and isinstance(a.get("name"), str)}
        name = next((x for x in ("manifest-" + channel + ".json", "manifest.json") if x in assets), None)
        if not name:
            if folder:
                continue
            raise MirrorError("github_release_missing")
        base = f"{GITHUB_ORIGIN}/{GITHUB_REPO}/releases/download/{tag}/"
        path = staging / "manifest.json"
        fetch(base + name, path, MAX_MANIFEST_BYTES)
        raw = path.read_bytes()
        manifest = verify_signed_manifest(raw, keyring, now_utc(), channel)
        if not manifest["windows_path"] or not manifest["android_path"]:
            raise MirrorError("github_release_missing")
        release = _release_from_path(manifest["windows_path"])
        if _release_from_path(manifest["android_path"]) != release:
            raise MirrorError("github_release_missing")
        if folder and pair != (manifest["windows_sha256"], manifest["android_sha256"]):
            continue
        return manifest, raw, base, assets
    raise MirrorError("folder_signature_mismatch" if folder else "github_release_missing")


def site_asset_name(origin, portal):
    digest = hashlib.sha256(_require_origin(origin).encode("utf-8")).hexdigest()
    return "miga-site-%s-%s.zip" % (digest, "full" if portal else "light")


ISSUER_ASSET = "miga-issuer.json"


def issuer_url(staging, base, keyring, origin, manifest, portal):
    # Never disclose a site to an endpoint supplied only by GitHub metadata.
    path = staging / ISSUER_ASSET
    github_fetch(base + ISSUER_ASSET, path, MAX_BUNDLE_BYTES)
    try:
        envelope = mv.parse_envelope(read_bounded(path, MAX_BUNDLE_BYTES))
        mv.verify_signatures(envelope, mv.TrustStore.load(keyring), now_utc())
        doc = json.loads(envelope.payload)
        if (not isinstance(doc, dict) or doc.get("schema") != 1 or doc.get("purpose") != "miga-issuer-v1" or
                doc.get("manifest") != manifest["manifest_sha256"] or
                mv.canonicalize(doc).encode("utf-8") != envelope.payload):
            raise MirrorError("site_issuer_invalid")
        endpoint = _require_origin(doc.get("issuer"))
    except (ValueError, mv.VerifyError) as exc:
        raise MirrorError("site_issuer_invalid") from exc
    query = urllib.parse.urlencode({"origin": _require_origin(origin),
                                    "mode": "full" if portal else "light"})
    return endpoint + "/v1/installers/" + manifest["manifest_sha256"] + "?" + query


def github_installers(staging, url, keyring, origin, channel, manifest, portal, artifacts, *, direct=False):
    """Only the signed envelope authorizes installer bytes, never the ZIP or its name."""
    import zipfile
    import zlib
    archive = staging / "site.zip"
    limit = 2 * MAX_ARTIFACT_BYTES + MAX_BUNDLE_BYTES + 65536
    if direct:  # Direct issuer requests must not follow redirects.
        _download(url, archive, limit)
    else:
        github_fetch(url, archive, limit)
    release = _release_from_path(manifest["windows_path"])
    prefix = "MIGA-%s-%s" % (release, "full" if portal else "light")
    names = {"windows": prefix + ".msi", "android": prefix + ".apk"}
    installers = []
    try:
        with zipfile.ZipFile(archive) as z:
            if len(z.infolist()) != 3 or set(z.namelist()) != {"site-bundle.json", *names.values()}:
                raise MirrorError("site_bundle_installers_invalid")
            if any(info.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
                   or info.flag_bits & 1 for info in z.infolist()):
                raise MirrorError("site_bundle_installers_invalid")
            if z.getinfo("site-bundle.json").file_size > MAX_BUNDLE_BYTES:
                raise MirrorError("site_bundle_installers_invalid")
            bundle = verify_site_bundle(z.read("site-bundle.json"), keyring, now_utc(), origin, channel)
            if bundle["update_manifest_sha256"] != manifest["manifest_sha256"] or bundle["release"] != release:
                raise MirrorError("site_bundle_manifest_hash_mismatch")
            if bundle["sequence"] != manifest["sequence"]:
                raise MirrorError("site_bundle_sequence_mismatch")
            if len(bundle["installers"]) != 2:
                raise MirrorError("site_bundle_installers_invalid")
            for item in bundle["installers"]:
                name = names[item["platform"]]
                if item["name"] != name or z.getinfo(name).file_size != item["size"]:
                    raise MirrorError("site_bundle_installer_invalid")
                path = release_directory(release) + "/site/" + name
                target = staging / name
                with z.open(name) as src, target.open("xb") as dst:
                    shutil.copyfileobj(src, dst, 256 * 1024)
                verify_artifact(target, item["size"], item["sha256"])
                artifacts[path] = (target, item["size"], item["sha256"])
                installers.append(dict(item, path=path))
    except (zipfile.BadZipFile, zlib.error, EOFError, NotImplementedError) as exc:
        raise MirrorError("site_bundle_installers_invalid") from exc
    return installers


def ensure_timer(args):
    import subprocess
    if args.unit_dir != DEFAULT_UNIT_DIR or not _is_root():
        raise MirrorError("github_timer_failed")
    # Use the active module, so a module upgrade also updates scheduled jobs.
    executable = "/usr/local/lib/miga-mirror/current/miga-mirror.py"
    if not Path(executable).is_file():
        executable = "/usr/local/lib/miga-admin/current/miga-mirror.py"
    service = ("[Unit]\nDescription=MIGA signed GitHub releases\nAfter=network-online.target\n"
               "[Service]\nType=oneshot\nUMask=0077\nTimeoutStartSec=15min\n"
               f"ExecStart=/usr/bin/python3 {executable} github --scheduled --json\n")
    timer = ("[Timer]\nOnCalendar=hourly\nPersistent=true\nRandomizedDelaySec=60\n"
             "Unit=miga-github.service\n[Install]\nWantedBy=timers.target\n")
    try:
        units = [(args.unit_dir / ("miga-github." + ext), UNIT_MARKER + content)
                 for ext, content in (("service", service), ("timer", timer))]
        for path, content in units:
            if path.is_symlink() or (path.exists() and not path.read_text().startswith(UNIT_MARKER)):
                raise MirrorError("github_timer_failed")
        for path, content in units:
            write_atomic(path, content.encode("ascii"))
        for command in (["daemon-reload"], ["enable", "--now", "miga-github.timer"]):
            subprocess.run(["systemctl", *command], timeout=30, check=True, stdout=subprocess.DEVNULL)
    except (subprocess.SubprocessError, OSError, ValueError) as exc:
        raise MirrorError("github_timer_failed") from exc


def op_github(args):
    with publication_lock(args, cleanup=not args.check_only):
        state = load_state(args.state_dir)
        if args.scheduled:
            if state.get("source") != "github" or not state.get("enabled"):
                return {"ok": True, "skipped": True}
            args.origin, args.channel = state["origin"], state.get("source_channel") or state["channel"]
        if not args.origin:
            raise MirrorError("invalid_origin")
        origin = _require_origin(args.origin)
        configured = args.service_dir / "site-origin"
        if not args.check_only and (state.get("origin") not in (None, origin) or
                not configured.is_file() or configured.read_text().strip() != origin):
            raise MirrorError("site_origin_mismatch")
        try:
            return sync_locked(args, origin, GITHUB_ORIGIN, github=True)
        except (mv.VerifyError, MirrorError, OSError) as error:
            if not args.check_only and state.get("origin") == origin:
                current = load_state(args.state_dir)
                current["checked_at"] = iso(now_utc())
                current["last_error"] = getattr(error, "code", "github_unavailable")
                save_state(args.state_dir, current)
            if isinstance(error, OSError):
                raise MirrorError("github_unavailable") from error
            raise


def op_owner_or_remove(args):
    import miga_portal
    with publication_lock(args, cleanup=False):
        try:
            if args.operation == "site-owner":
                return miga_portal.owner_access(args, sys.modules[__name__])
            args.origin = _require_origin(args.origin)
            return miga_portal.remove_site(args, sys.modules[__name__])
        except miga_portal.PortalError as error:
            raise MirrorError(error.code, error.detail) from error
        except (OSError, ValueError) as error:
            raise MirrorError("site_operation_failed") from error


def refresh_portal_links(arguments, mirror_module):
    try:
        import miga_portal
        code = miga_portal.update_download_links(arguments, mirror_module)
    except Exception:
        code = "portal_links_failed"
    if not isinstance(code, str):
        code = "portal_links_failed"
    try:
        if code == "ok":
            state = load_state(arguments.state_dir)
            if state.pop("portal_links_error", None) is not None:
                save_state(arguments.state_dir, state)
        elif code != "light":
            journal(arguments.state_dir, "portal_links", code)
            state = load_state(arguments.state_dir)
            if state.get("portal_links_error") != code:
                state["portal_links_error"] = code
                save_state(arguments.state_dir, state)
    except (MirrorError, OSError):
        pass
    return code


def release_key(release):
    if not isinstance(release, str) or not VERSION.fullmatch(release):
        return ()
    return tuple(int(part) for part in release.split("."))


def _version_newer(latest, published):
    latest_release = latest.get("release") if isinstance(latest, dict) else latest
    if not published or not published.get("release"):
        return True
    left, right = release_key(latest_release), release_key(published["release"])
    if not left or not right:
        return False
    width = max(len(left), len(right))
    left += (0,) * (width - len(left))
    right += (0,) * (width - len(right))
    return left > right


def _published_summary(state):
    if not state.get("release"):
        return None
    return {"release": state.get("release"), "channel": state.get("channel"),
            "sequence": state.get("sequence"), "manifest_sha256": state.get("manifest_sha256")}


def save_source_locked(args):
    state = load_state(args.state_dir)
    origin = _require_origin(args.origin)
    if state.get("origin") != origin or args.channel not in CHANNELS:
        raise MirrorError("site_changed")
    if args.source == "github" and (state.get("source") != "github" or
                                    not (args.unit_dir / "miga-github.timer").is_file()):
        ensure_timer(args)
    # The top-level publication still describes the files actually being served.
    state.update(source=args.source, source_channel=args.channel, last_error=None, checked_at=None)
    save_state(args.state_dir, state)
    return {"ok": True, "source": args.source, "channel": args.channel}


def op_site_source(args):
    with publication_lock(args):
        return save_source_locked(args)


def release_context(args, state, channel):
    if not getattr(args, "release_only", False):
        return _published_summary(state)
    if (args.origin != state["origin"] or not args.channel or
            channel != (state.get("source_channel") or state.get("channel")) or
            state.get("source") != ("folder" if args.folder else "github")):
        raise MirrorError("site_changed")
    return _published_summary(state) if state.get("channel") == channel else None


def release_candidate(args, channel, keyring, staging):
    folder = getattr(args, "folder", None)
    if not folder or not getattr(args, "release_only", False):
        return github_release(channel, folder, keyring, staging)
    path = folder / ("manifest-" + channel + ".json")
    if not path.exists():
        path = folder / "manifest.json"
    if not path.is_file() or path.is_symlink():
        raise MirrorError("folder_signature_mismatch")
    raw = read_bounded(path, MAX_MANIFEST_BYTES)
    manifest = verify_signed_manifest(raw, keyring, now_utc(), channel)
    if not manifest["windows_path"] or not manifest["android_path"] or (
            _release_from_path(manifest["windows_path"]) != _release_from_path(manifest["android_path"])):
        raise MirrorError("folder_signature_mismatch")
    for platform, filename in (("windows", "MIGA.msi"), ("android", "MIGA.apk"),
                               ("msp", Path(manifest["msp_path"] or "").name)):
        if filename:
            if (folder / filename).is_symlink():
                raise MirrorError("folder_signature_mismatch")
            verify_artifact(folder / filename, manifest[platform + "_size"], manifest[platform + "_sha256"])
    return manifest, raw, "", set()


def _trusted_latest(arguments, channel):
    keyring = (RELEASE_KEYS if getattr(arguments, "keyring", DEFAULT_KEYRING) == DEFAULT_KEYRING
               and not DEFAULT_KEYRING.exists() else load_keyring(getattr(arguments, "keyring", DEFAULT_KEYRING)))
    with tempfile.TemporaryDirectory(prefix="miga-site-update-") as tmp:
        manifest, manifest_bytes, base, assets = release_candidate(arguments, channel, keyring, Path(tmp))
        release = _release_from_path(manifest.get("windows_path") or manifest["android_path"])
        return {"release": release, "channel": channel, "sequence": manifest["sequence"],
                "manifest_sha256": manifest["manifest_sha256"]}


def op_site_update_check(arguments):
    with MirrorLock(arguments.lock):
        state = load_state(arguments.state_dir)
        origin = state.get("origin")
        if not origin:
            raise MirrorError("not_configured")
        if getattr(arguments, "origin", None):
            requested = _require_origin(arguments.origin)
            if requested != origin:
                raise MirrorError("site_origin_mismatch")
        channel = getattr(arguments, "channel", None) or state.get("channel") or "qa"
        if channel not in CHANNELS:
            raise MirrorError("invalid_channel")
        published = release_context(arguments, state, channel)
        try:
            latest = _trusted_latest(arguments, channel)
        except MirrorError as error:
            if error.code == "github_release_missing" and published is None:
                return {"ok": True, "state": "no_release", "origin": origin, "channel": channel,
                        "published": None, "latest": None}
            raise
        latest["supports_target_hash"] = True
        if published is None:
            result_state = "not_published"
        elif (_version_newer(latest, published) and
              (not isinstance(published.get("sequence"), int) or
               latest["sequence"] > published["sequence"])):
            result_state = "update_available"
        else:
            result_state = "up_to_date"
        return {"ok": True, "state": result_state, "origin": origin, "channel": channel,
                "published": published, "latest": latest}


def op_site_update(arguments):
    with publication_lock(arguments):
        state = load_state(arguments.state_dir)
        if not state.get("origin"):
            raise MirrorError("not_configured")
        origin = _require_origin(arguments.origin)
        if origin != state.get("origin"):
            raise MirrorError("site_changed")
        channel = getattr(arguments, "channel", None) or state.get("channel") or "qa"
        strict = getattr(arguments, "release_only", False)
        if channel not in CHANNELS or (not strict and state.get("channel") not in (None, channel)):
            raise MirrorError("site_changed")
        expected_release = getattr(arguments, "expected_release", None)
        expected_hash = getattr(arguments, "expected_manifest_sha256", None)
        published = release_context(arguments, state, channel)
        if strict and (not arguments.target_manifest_sha256 or (published and not (expected_release and expected_hash))):
            raise MirrorError("site_changed")
        if expected_release and (published or {}).get("release") != expected_release:
            raise MirrorError("site_changed")
        if expected_hash and (published or {}).get("manifest_sha256") != expected_hash:
            raise MirrorError("site_changed")
        latest = _trusted_latest(arguments, channel)
        target_hash = getattr(arguments, "target_manifest_sha256", None)
        if target_hash and (target_hash != latest["manifest_sha256"] or
                            (not expected_release and published is not None)):
            raise MirrorError("site_changed")
        newer = _version_newer(latest, published)
        if published is not None and not (newer and
                (not isinstance(published.get("sequence"), int) or
                 latest["sequence"] > published["sequence"])):
            if not strict:
                refresh_runtime_safe(arguments)
                refresh_portal_links(arguments, sys.modules[__name__])
            return {"ok": True, "up_to_date": True, "release": published["release"],
                    "channel": channel, "origin": origin, "published": published, "latest": latest}
        preserve_source = state.get("source") == "folder"
        arguments.channel = channel
        if not strict:
            arguments.folder = None
        arguments.check_only = False
        arguments.scheduled = False
        arguments.origin = origin
        result = sync_locked(arguments, origin, GITHUB_ORIGIN, github=True,
                             preserve_source=preserve_source, target_hash=latest["manifest_sha256"])
        new_state = load_state(arguments.state_dir)
        result = dict(result, origin=origin, channel=channel,
                      previous_release=published.get("release") if published else None,
                      published=_published_summary(new_state), latest=latest)
        result.setdefault("up_to_date", False)
        return result


def op_site_owner_check(arguments):
    import miga_portal
    with MirrorLock(arguments.lock):
        try:
            _require_origin(arguments.origin)
            return miga_portal.owner_check(arguments, sys.modules[__name__])
        except miga_portal.PortalError as error:
            raise MirrorError(error.code, error.detail) from error


def op_sync(arguments) -> dict:
    origin = _require_origin(arguments.origin)
    upstream = _require_origin(arguments.upstream)
    with publication_lock(arguments):
        return sync_locked(arguments, origin, upstream)


def sync_locked(arguments, origin, upstream, github=False, preserve_source=False, target_hash=None):
    channel = arguments.channel
    keyring = (RELEASE_KEYS if github and arguments.keyring == DEFAULT_KEYRING and not DEFAULT_KEYRING.exists()
               else load_keyring(arguments.keyring))
    manifest_url = upstream.rstrip("/") + "/update/%s/v2/manifest.json" % channel
    source = {}
    try:
        name = "sync-" + os.urandom(16).hex()
        staging = arguments.state_dir / name
        write_atomic(arguments.state_dir / "sync.pending", name.encode(), 0o600)
        staging.mkdir(mode=0o700)
    except OSError as error:
        raise MirrorError("staging_unavailable", "cannot create sync staging directory") from error
    try:
        manifest_file = staging / "manifest.json"
        now = now_utc()
        if github:
            manifest, manifest_bytes, base, assets = release_candidate(arguments, channel, keyring, staging)
            if target_hash and manifest["manifest_sha256"] != target_hash:
                raise MirrorError("site_changed")
            source = {"source": "folder" if arguments.folder else "github", "checked_at": iso(now), "last_error": None}
            if arguments.check_only:
                return {"ok": True, "release": _release_from_path(manifest["windows_path"]), "channel": channel}
        else:
            _download(manifest_url, manifest_file, MAX_MANIFEST_BYTES)
            manifest_bytes = manifest_file.read_bytes()
            manifest = verify_signed_manifest(manifest_bytes, keyring, now, channel)
        release_only = github and (arguments.scheduled or getattr(arguments, "release_only", False))
        current = load_state(arguments.state_dir)
        if github and preserve_source and current.get("source") == "folder":
            source["source"] = "folder"
        records = publication_history(arguments, current)
        previous = records.get(channel, {})
        portal = (Path(getattr(arguments, "service_dir", DEFAULT_SERVICE_DIR)) / "portal-host").is_file()
        if getattr(arguments, "operation", None) == "site-mode":
            portal = arguments.mode == "full"
        asset = site_asset_name(origin, portal)
        online = github and not arguments.folder
        dynamic = online and ISSUER_ASSET in assets and asset not in assets
        personalized = online and (dynamic or asset in assets)

        def site_pair(artifacts):
            if not personalized:
                return []
            url = (issuer_url(staging, base, keyring, origin, manifest, portal)
                   if dynamic else base + asset)
            return github_installers(staging, url, keyring, origin, channel, manifest, portal,
                                     artifacts, direct=dynamic)

        # Switching back to an already served channel may reselect its exact
        # signed publication. Never let this bypass the per-channel sequence floor.
        reselect = (github and current.get("channel") != channel and
                    previous.get("manifest_sha256") == manifest["manifest_sha256"])
        if not reselect and isinstance(previous.get("sequence"), int) and manifest["sequence"] <= previous["sequence"]:
            # SIGKILL can leave page and state committed before the final
            # manifest rename. Complete only that exact signed publication.
            published = published_manifest_path(arguments.site_root, channel)
            if not current.get("enabled"):
                write_atomic(arguments.site_root / ".manifests-disabled", b"")
                published = published.with_suffix(".json.disabled")
            expected = previous.get("manifest_sha256")
            recovered = not published.is_file() or sha256_file(published) != expected
            if github and current.get("channel") != channel:
                raise MirrorError("github_channel_conflict")
            if recovered:
                if (manifest["sequence"] != previous["sequence"]
                        or manifest["manifest_sha256"] != expected):
                    raise MirrorError("published_manifest_mismatch")
                verify_published_artifacts(arguments.site_root, manifest)
                write_atomic(published, manifest_bytes)
                journal(arguments.state_dir, "sync", "recovered manifest sequence=%s" % previous["sequence"])
                if not github:
                    refresh_runtime_safe(arguments)
                    refresh_portal_links(arguments, sys.modules[__name__])
                    return {"ok": True, "recovered": True, "release": previous.get("release"),
                            "sequence": previous["sequence"]}
            if manifest["sequence"] != previous["sequence"] or manifest["manifest_sha256"] != expected:
                raise MirrorError("published_manifest_mismatch")
            if github:
                if not recovered:
                    verify_published_artifacts(arguments.site_root, manifest)
                if not arguments.folder and not release_only:
                    ensure_timer(arguments)
                current.update(source)
                if not arguments.scheduled:
                    current.pop("source_channel", None)
                # Packages can be attached after the common release. Do not fetch
                # them every hour or replace a previously verified pair on a retry.
                if (current.get("mode") == "pull" and
                        (current.get("full_portal") != portal or
                         (personalized and current.get("site_asset") != asset))):
                    artifacts = {}
                    entries = site_pair(artifacts)
                    current.update(full_portal=portal, site_asset=asset if entries else None)
                    links = page_entries(origin, current["release"], "push" if entries else "pull",
                                         entries, current["shared"])
                    publish_release(arguments.state_dir, arguments.site_root, current,
                                    manifest_bytes, artifacts, links, "pull")
            if github or current.get("upstream") != upstream:
                current["upstream"] = upstream
                save_state(arguments.state_dir, current)
            # Even an up-to-date/recovered check is a successful recovery point: recheck the
            # runtime scripts and clear a stale runtime_error warning when they are healthy.
            if not release_only:
                refresh_runtime_safe(arguments)
            journal(arguments.state_dir, "sync", "up-to-date sequence=%s" % manifest["sequence"])
            refresh_portal_links(arguments, sys.modules[__name__])
            return {"ok": True, "up_to_date": True, "recovered": recovered, "release": previous.get("release"),
                    "sequence": previous.get("sequence")}
        shared = []
        artifacts: dict[str, tuple[Path, int, str]] = {}
        for path_key, size_key, sha_key, kind, platform in (
                ("windows_path", "windows_size", "windows_sha256", "msi", "windows"),
                ("android_path", "android_size", "android_sha256", "apk", "android"),
                ("msp_path", "msp_size", "msp_sha256", "msp", "windows")):
            path = manifest.get(path_key)
            if not path:
                continue
            target = staging / path.lstrip("/")
            if github:
                name = Path(path).name
                if arguments.folder and release_only and kind == "msp":
                    target = arguments.folder / name
                elif arguments.folder and kind in ("msi", "apk"):
                    target = arguments.folder / ("MIGA." + kind)
                else:
                    if name not in assets or not NAME.fullmatch(name):
                        raise MirrorError("github_release_missing")
                    github_fetch(base + name, target, MAX_ARTIFACT_BYTES)
            else:
                _download(upstream.rstrip("/") + path, target, MAX_ARTIFACT_BYTES)
            verify_artifact(target, manifest[size_key], manifest[sha_key])
            artifacts[path] = (target, manifest[size_key], manifest[sha_key])
            shared.append({"kind": kind, "platform": platform, "name": Path(path).name,
                           "path": path, "size": manifest[size_key], "sha256": manifest[sha_key]})
        if not shared:
            raise MirrorError("manifest_has_no_artifacts")
        release = _release_from_path(manifest.get("windows_path") or manifest["android_path"])
        state = {
            "schema": 1,
            "origin": origin,
            "host": urllib.parse.urlsplit(origin).hostname,
            "channel": channel,
            "release": release,
            "previous_release": (previous.get("previous_release") if previous.get("release") == release
                             else previous.get("release")),
            "publications": records,
            "enabled": not current.get("origin") or bool(current.get("enabled")),
            "sequence": manifest["sequence"],
            "mode": "pull",
            "upstream": upstream,
            "generated_at": iso(now),
            "notes_ru": manifest.get("window_notes"),
            "shared": shared,
            "installers": [],
        }
        entries = site_pair(artifacts)
        state.update(full_portal=portal, site_asset=asset if entries else None)
        state.update(source)
        if getattr(arguments, "operation", None) == "site-update" and current.get("source_channel"):
            state["source_channel"] = current["source_channel"]
        if current.get("runtime_error"):
            state["runtime_error"] = current["runtime_error"]
        if github and not arguments.folder and not release_only:
            ensure_timer(arguments)
        state = publish_release(arguments.state_dir, arguments.site_root, state, manifest_bytes,
                                artifacts, page_entries(origin, release, "push" if entries else "pull", entries, shared), "pull")
        if not release_only:
            refresh_runtime_safe(arguments)
        journal(arguments.state_dir, "sync", "release=%s sequence=%s upstream=%s"
                % (release, manifest["sequence"], upstream))
        refresh_portal_links(arguments, sys.modules[__name__])
        return {"ok": True, "release": release, "sequence": manifest["sequence"], "mode": "pull",
                "origin": origin, "upstream": upstream, "url": origin.rstrip("/") + "/miga/"}
    finally:
        recover_sync(arguments.state_dir)


def _release_from_path(path: str) -> str:
    parts = path.strip("/").split("/")
    if len(parts) >= 4 and parts[0] == "update" and parts[1] == "releases" and VERSION.fullmatch(parts[2]):
        return parts[2]
    raise MirrorError("manifest_path_invalid", path)


def set_enabled(arguments, enabled: bool) -> dict:
    with publication_lock(arguments):
        state = load_state(arguments.state_dir)
        if not state.get("origin"):
            raise MirrorError("not_configured")
        root = arguments.site_root
        gate = root / ".manifests-disabled"
        try:
            # The HTTPS reader sees a single switch. Interrupted changes stay
            # closed until a successful retry, including on the first migration.
            if not enabled:
                write_atomic(gate, b"")
            records = publication_history(arguments, state)
            moves = []
            for channel in CHANNELS:
                public = published_manifest_path(root, channel)
                hidden = public.with_suffix(".json.disabled")
                if enabled and channel in records:
                    expected = records[channel]["manifest_sha256"]
                    source = hidden
                    if public.is_file() and not public.is_symlink() and sha256_file(public) == expected:
                        source = public
                    if not source.is_file():
                        raise MirrorError("nothing_to_enable", channel)
                    if source.is_symlink() or sha256_file(source) != expected:
                        raise MirrorError("published_manifest_mismatch", channel)
                    for item in records[channel].get("shared") or []:
                        verify_artifact(root / item["path"].lstrip("/"), item["size"], item["sha256"])
                    if source == hidden:
                        moves.append((hidden, public))
                elif public.exists() or public.is_symlink():
                    # An old, already-disabled mirror may have a stale public copy.
                    # Preserve the recorded bytes for recovery in that case.
                    if (hidden.is_file() and not hidden.is_symlink()
                            and sha256_file(hidden) == records.get(channel, {}).get("manifest_sha256")):
                        hidden = public.with_suffix(".json.untracked")
                    moves.append((public, hidden))
            if enabled and moves:
                write_atomic(gate, b"")
            state.update(enabled=enabled, publications=records)
            if not enabled:
                # Persist verified legacy hashes before hiding the first URL.
                save_state(arguments.state_dir, state)
            for source, target in moves:
                os.replace(source, target)
            if enabled:
                save_state(arguments.state_dir, state)
            page_state = state if enabled else dict(state, installers=[])
            write_atomic(root / "miga" / "index.html", page.render(page_state).encode("utf-8"))
            if enabled:
                gate.unlink(missing_ok=True)
        except OSError as error:
            raise MirrorError("site_toggle_failed", str(error)) from error
        journal(arguments.state_dir, "enable" if enabled else "disable", "release=%s" % state.get("release"))
        return {"ok": True, "enabled": enabled, "release": state.get("release")}


def op_disable(arguments) -> dict:
    return set_enabled(arguments, False)


def op_enable(arguments) -> dict:
    return set_enabled(arguments, True)


def protected_files(root, state):
    active = {item["path"] for item in state.get("installers", [])}
    releases = set()
    for record in publications(state).values():
        releases.update((record.get("release"), record.get("previous_release")))
        active.update(item["path"] for item in record.get("shared") or [])
    # A disabled channel or an unadopted old manifest can still reference artifacts.
    # Untrusted metadata can only add protection, never authorize removal.
    for channel in CHANNELS:
        for suffix in ("", ".disabled", ".untracked"):
            path = checked_path(root, "update/%s/v2/manifest.json%s" % (channel, suffix))
            if not path.exists():
                continue
            raw = read_bounded(path, MAX_MANIFEST_BYTES)
            if hashlib.sha256(raw).hexdigest() == publications(state).get(channel, {}).get("manifest_sha256"):
                continue
            payload = mv.parse_payload(mv.parse_envelope(raw).payload)
            for platform in (payload.windows, payload.android, (payload.windows or {}).get("msp")):
                if platform:
                    active.add(platform["path"])
    releases.update(_release_from_path(url) for url in active)
    return active, releases


def remove_verified(path, item):
    if not path.exists():
        return False
    if (path.is_symlink() or path.stat().st_nlink != 1 or path.is_mount()
            or not isinstance(item["sha256"], str) or not HEX64.fullmatch(item["sha256"])
            or type(item["size"]) is not int or not 0 < item["size"] <= MAX_ARTIFACT_BYTES):
        raise MirrorError("cleanup_unverified", path.name)
    verify_artifact(path, item["size"], item["sha256"])
    path.unlink()
    return True


def cleanup_files(args, state, collect=False):
    root = args.site_root
    if not state.get("release"):
        return []
    if state.get("portal_links_error"):
        raise MirrorError("cleanup_waiting_for_portal")
    pair = full_pair(state["installers"])
    for item in pair:
        verify_artifact(checked_path(root, item["path"][1:]), item["size"], item["sha256"])
    active, protected = protected_files(root, state)
    releases = checked_path(root, "update/releases")
    retired = set()
    if collect:
        keep = max(DEFAULT_KEEP, args.keep)
        candidates = sorted((entry for entry in releases.iterdir() if RELEASE_DIR.fullmatch(entry.name)
                             and entry.name not in protected and not entry.is_symlink() and entry.is_dir()),
                            key=lambda path: list(map(int, path.name.split("."))), reverse=True)
        for directory in candidates[keep:]:
            age = now_utc() - datetime.fromtimestamp(directory.stat().st_mtime, timezone.utc)
            if age >= timedelta(days=max(RETENTION_DAYS, args.min_age_days)):
                retired.add(directory.name)
    records = {item["path"]: item for item in state.get("managed_files", [])}
    # Optional administrator attestations for pre-registry MIGA installations.
    import_path = checked_path(args.state_dir, "legacy-downloads.json")
    legacy = []
    if import_path.exists():
        data = json.loads(read_bounded(import_path, 1024 * 1024))
        if data["origin"] != state["origin"]:
            raise MirrorError("cleanup_origin_mismatch")
        for item in data["files"]:
            if item["path"].startswith("/miga-"):
                legacy.append(item)
            else:
                records.setdefault(item["path"], file_record(item))
    failed, removed = [], set()
    for name, item in list(records.items()):
        match = ARTIFACT.fullmatch(name)
        if not match or name in active or (not match[2] and match[1] not in retired):
            continue
        try:
            path = checked_path(root, name[1:])
            if path.parent.is_mount() or (releases / match[1]).is_mount():
                raise MirrorError("unsafe_publish_path")
            if remove_verified(path, item):
                prune_empty(path.parent, releases)
                if not (releases / match[1]).exists():
                    removed.add(match[1])
            del records[name]
        except (OSError, MirrorError):
            failed.append(name)
    if legacy and root == DEFAULT_SITE_ROOT and args.state_dir == DEFAULT_STATE_DIR:
        failed.extend(nginx.retire_old_downloads(state["host"], legacy, remove_verified, MirrorError))
    if state.get("managed_files", []) != list(records.values()):
        state["managed_files"] = list(records.values())
        save_state(args.state_dir, state)
    if failed:
        raise MirrorError("cleanup_incomplete", ", ".join(failed[:4]))
    return sorted(removed)


def retry_cleanup(args, collect=False):
    state = load_state(args.state_dir)
    try:
        removed = cleanup_files(args, state, collect)
        if state.pop("cleanup_error", None):
            save_state(args.state_dir, state)
        return removed
    except (OSError, KeyError, TypeError, ValueError, MirrorError, mv.VerifyError) as error:
        code = getattr(error, "code", "cleanup_incomplete")
        args.cleanup_error = code
        try:
            journal(args.state_dir, "cleanup", "%s %s" % (code, str(error)[:512]))
            state["cleanup_error"] = code
            save_state(args.state_dir, state)
        except OSError:
            pass
        if collect:
            raise MirrorError("cleanup_incomplete", code) from error
        return []


@contextmanager
def publication_lock(args, cleanup=True):
    with MirrorLock(args.lock):
        try:
            recover_publication(args.state_dir, args.site_root)
            recover_sync(args.state_dir)
            if cleanup and load_state(args.state_dir).get("portal_links_error"):
                refresh_portal_links(args, sys.modules[__name__])
            yield
            if cleanup:
                args.cleanup_error = None
                retry_cleanup(args)
        except OSError as error:
            raise MirrorError("publish_failed", str(error)) from error


def recover_sync(private):
    marker = checked_path(private, "sync.pending")
    if not marker.exists():
        return
    name = marker.read_text("ascii")
    if not re.fullmatch(r"sync-[0-9a-f]{32}", name):
        raise MirrorError("state_invalid")
    staging = checked_path(private, name)
    if staging.exists():
        shutil.rmtree(staging)
    marker.unlink()


def op_gc(arguments) -> dict:
    with publication_lock(arguments, cleanup=False):
        if load_state(arguments.state_dir).get("portal_links_error"):
            refresh_portal_links(arguments, sys.modules[__name__])
        removed = retry_cleanup(arguments, collect=True)
        if removed:
            journal(arguments.state_dir, "gc", "removed=" + ",".join(removed))
        return {"ok": True, "removed": removed}


def op_journal(arguments) -> dict:
    return {"lines": journal_tail(arguments.state_dir, arguments.lines)}


MIRROR_CURRENT = Path("/usr/local/lib/miga-mirror/current")
ADMIN_CURRENT = Path("/usr/local/lib/miga-admin/current")


def activate_site(args, portal):
    # Run from immutable staged files. Keep the old entry point until we own
    # the same lock as the hourly publisher and have checked the installed revision.
    previous = MIRROR_CURRENT.resolve(strict=True) if MIRROR_CURRENT.is_symlink() else None
    installed = (previous or ADMIN_CURRENT) / "miga-mirror.py"
    revision = re.search(r'^MODULE_REVISION = "([0-9.]+)"', installed.read_text("utf8"), re.M)
    if (not revision or revision[1] != args.expected_revision or
            not release_key(revision[1]) or not _version_newer(MODULE_REVISION, {"release": revision[1]})):
        raise MirrorError("site_changed")
    state = load_state(args.state_dir)
    args.origin = _require_origin(state.get("origin") or "")
    if (args.service_dir / "site-origin").read_text().strip() != args.origin:
        raise MirrorError("site_changed")
    args.mode = "full" if (args.service_dir / "portal-host").is_file() else "light"
    link = MIRROR_CURRENT.with_name(".activate-" + os.urandom(8).hex())
    link.symlink_to(HERE)
    link.replace(MIRROR_CURRENT)
    try:
        return portal.manage(args, sys.modules[__name__])
    except BaseException:
        if previous:
            link.symlink_to(previous)
            link.replace(MIRROR_CURRENT)
        else:
            MIRROR_CURRENT.unlink()
        raise


def op_site(arguments):
    import miga_portal
    with publication_lock(arguments, cleanup=arguments.operation == "site-mode"):
        try:
            if arguments.operation == "site-activate":
                return activate_site(arguments, miga_portal)
            arguments.origin = _require_origin(arguments.origin)
            return miga_portal.manage(arguments, sys.modules[__name__])
        except miga_portal.PortalError as error:
            raise MirrorError(error.code, error.detail) from error
        except (OSError, ValueError, miga_portal.zipfile.BadZipFile) as error:
            raise MirrorError("site_setup_failed", type(error).__name__) from error


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="MIGA mirror site management (public keys only).")
    parser.add_argument("--state-dir", type=Path, default=DEFAULT_STATE_DIR)
    parser.add_argument("--site-root", type=Path, default=DEFAULT_SITE_ROOT)
    parser.add_argument("--tls-dir", type=Path, default=DEFAULT_TLS_DIR)
    parser.add_argument("--lock", type=Path, default=DEFAULT_LOCK)
    parser.add_argument("--service-dir", type=Path, default=DEFAULT_SERVICE_DIR,
                        help="world-readable directory with the site service script")
    parser.add_argument("--unit-dir", type=Path, default=DEFAULT_UNIT_DIR)
    parser.add_argument("--run-user", default=DEFAULT_RUN_USER)
    parser.add_argument("--site-port", type=int, default=DEFAULT_SITE_PORT)
    subparsers = parser.add_subparsers(dest="operation", required=True)

    def common(sub, with_keyring: bool = False) -> None:
        sub.add_argument("--channel", choices=CHANNELS, default="qa")
        if with_keyring:
            sub.add_argument("--keyring", type=Path, default=DEFAULT_KEYRING)
        sub.add_argument("--json", action="store_true")

    sub = subparsers.add_parser("site-activate")
    sub.add_argument("--expected-revision", required=True)
    sub.set_defaults(handler=op_site, channel=None, folder=None, replace_legacy=False,
                     scheduled=False, check_only=False, keyring=DEFAULT_KEYRING)

    for name in ("site-preflight", "site-mode"):
        sub = subparsers.add_parser(name)
        common(sub)
        sub.add_argument("--origin", required=True)
        sub.add_argument("--mode", required=name == "site-mode", default="full", choices=("light", "full"))
        sub.add_argument("--folder", type=Path)
        sub.add_argument("--no-publish", action="store_true")
        sub.add_argument("--source", choices=("github", "folder"), default="github")
        sub.add_argument("--replace-legacy", action="store_true")
        sub.set_defaults(handler=op_site, channel=None, keyring=DEFAULT_KEYRING, scheduled=False, check_only=False, folder=None)

    sub = subparsers.add_parser("github")
    common(sub, True)
    sub.set_defaults(handler=op_github, channel="stable")
    sub.add_argument("--origin")
    modes = sub.add_mutually_exclusive_group()
    modes.add_argument("--scheduled", action="store_true")
    modes.add_argument("--check-only", action="store_true")
    modes.add_argument("--folder", type=Path)
    sub = subparsers.add_parser("site-owner")
    common(sub)
    sub.add_argument("--reset", action="store_true")
    sub.set_defaults(handler=op_owner_or_remove)
    sub = subparsers.add_parser("site-remove")
    common(sub)
    sub.add_argument("--origin", required=True)
    sub.set_defaults(handler=op_owner_or_remove)

    sub = subparsers.add_parser("site-owner-check")
    common(sub)
    sub.add_argument("--origin", required=True)
    sub.add_argument("--login", required=True)
    sub.set_defaults(handler=op_site_owner_check)

    sub = subparsers.add_parser("site-source")
    common(sub)
    sub.add_argument("--origin", required=True)
    sub.add_argument("--source", choices=("github", "folder"), required=True)
    sub.set_defaults(handler=op_site_source, channel=None)

    sub = subparsers.add_parser("site-update-check")
    sub.add_argument("--release-only", action="store_true")
    sub.add_argument("--folder", type=Path)
    common(sub, True)
    sub.add_argument("--origin")
    sub.set_defaults(handler=op_site_update_check, folder=None, scheduled=False, check_only=False,
                     channel=None)

    sub = subparsers.add_parser("site-update")
    sub.add_argument("--release-only", action="store_true")
    sub.add_argument("--folder", type=Path)
    common(sub, True)
    sub.add_argument("--origin", required=True)
    sub.add_argument("--target-manifest-sha256")
    sub.add_argument("--expected-release", dest="expected_release")
    sub.add_argument("--expected-manifest-sha256", dest="expected_manifest_sha256")
    sub.set_defaults(handler=op_site_update, folder=None, scheduled=False, check_only=False,
                     channel=None)

    sub = subparsers.add_parser("status")
    common(sub)
    sub.set_defaults(handler=op_status)

    sub = subparsers.add_parser("check-https")
    common(sub)
    sub.set_defaults(handler=op_check_https)

    sub = subparsers.add_parser("deploy")
    common(sub, with_keyring=True)
    sub.add_argument("--origin", required=True)
    sub.add_argument("--staging", required=True)
    sub.add_argument("--manage-service", action="store_true")
    for option, kwargs in (
            ("--site-port", {"type": int}),
            ("--service-dir", {"type": Path}),
            ("--unit-dir", {"type": Path}),
            ("--run-user", {})):
        sub.add_argument(option, default=argparse.SUPPRESS, **kwargs)
    sub.set_defaults(handler=op_deploy)

    # `publish` is an alias of deploy but historically lacked the service options;
    # they are global now, so --manage-service works for both (review finding B4).

    sub = subparsers.add_parser("publish")
    common(sub, with_keyring=True)
    sub.add_argument("--origin", required=True)
    sub.add_argument("--staging", required=True)
    sub.add_argument("--manage-service", action="store_true")
    for option, kwargs in (
            ("--site-port", {"type": int}),
            ("--service-dir", {"type": Path}),
            ("--unit-dir", {"type": Path}),
            ("--run-user", {})):
        sub.add_argument(option, default=argparse.SUPPRESS, **kwargs)
    sub.set_defaults(handler=op_deploy)

    sub = subparsers.add_parser("sync")
    common(sub, with_keyring=True)
    sub.add_argument("--origin", required=True)
    sub.add_argument("--upstream", required=True)
    sub.set_defaults(handler=op_sync)

    sub = subparsers.add_parser("disable")
    common(sub, with_keyring=True)
    sub.set_defaults(handler=op_disable)

    sub = subparsers.add_parser("enable")
    common(sub, with_keyring=True)
    sub.set_defaults(handler=op_enable)

    sub = subparsers.add_parser("gc")
    common(sub)
    sub.add_argument("--keep", type=int, default=DEFAULT_KEEP)
    sub.add_argument("--min-age-days", type=int, default=RETENTION_DAYS)
    sub.set_defaults(handler=op_gc)

    sub = subparsers.add_parser("journal")
    common(sub)
    sub.add_argument("--lines", type=int, default=80)
    sub.set_defaults(handler=op_journal)
    return parser


def journal_sync_failure(arguments, code: str) -> None:
    if arguments.handler is not op_sync:
        return
    try:
        # The diagnostic detail can include paths or remote input. Keep only the stable code.
        journal(arguments.state_dir, "sync_failed", code if re.fullmatch(r"[a-z0-9_]+", code) else "unknown")
    except OSError:
        # Preserve the original RPC failure if the journal cannot be written.
        pass


def main(argv: list[str]) -> int:
    parser = build_parser()
    arguments = parser.parse_args(argv)
    if getattr(arguments, "folder", None) and arguments.operation in ("site-update-check", "site-update") and not arguments.release_only:
        parser.error("--folder requires --release-only")
    try:
        result = arguments.handler(arguments)
        if getattr(arguments, "cleanup_error", None):
            result["cleanup_error"] = arguments.cleanup_error
    except MirrorError as error:
        journal_sync_failure(arguments, error.code)
        payload = {"ok": False, "error": error.code, "detail": error.detail}
        print(json.dumps(payload, ensure_ascii=False))
        return 1
    except mv.VerifyError as error:
        journal_sync_failure(arguments, "signature_invalid")
        print(json.dumps({"ok": False, "error": "signature_invalid", "detail": error.detail},
                         ensure_ascii=False))
        return 1
    print(json.dumps(result, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
