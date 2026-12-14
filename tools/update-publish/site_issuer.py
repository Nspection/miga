"""Publisher-side WSGI endpoint. Run one isolated process per trusted release."""
import hashlib
import ipaddress
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import threading
import time
from urllib.parse import parse_qs
from wsgiref.util import FileWrapper


def owns_address(host, peer):
    # Use transport identity only. Never fetch a URL provided by the requester.
    try:
        remote = ipaddress.ip_address(peer)
        if not remote.is_global or remote.is_multicast:
            return False
        return any(ipaddress.ip_address(item[4][0]) == remote
                   for item in socket.getaddrinfo(host, 443, type=socket.SOCK_STREAM))
    except (ValueError, OSError):
        return False


def create_app(directory, manifest_hash, msi, key, cli, *, server_assets=None,
               apk_signer=None, certificate=None, max_pairs=64):
    directory = Path(directory).resolve(strict=True)
    manifest = directory / "manifest.json"
    if hashlib.sha256(manifest.read_bytes()).hexdigest() != manifest_hash:
        raise ValueError("Release does not match publisher summary")
    publisher = Path(__file__).with_name("publish-sites.ps1").resolve(strict=True)
    cache = directory.parent / (".issuer-" + manifest_hash)
    cache.mkdir(exist_ok=True)
    lock = threading.Lock()
    command = ["pwsh", "-NoProfile", "-NonInteractive", "-File", str(publisher),
               "-ManifestSha256", manifest_hash, "-Msi", str(msi), "-KeyFile", str(key),
               "-Cli", str(cli)]
    for flag, value in [("-ServerAssets", server_assets), ("-ApkSigner", apk_signer),
                        ("-CertificateThumbprint", certificate)]:
        if value:
            command.extend([flag, str(value)])

    def build(target, origin, mode):
        if target.exists() and time.time() - target.stat().st_mtime < 28 * 86400:
            return
        with tempfile.TemporaryDirectory(dir=cache) as temp:
            stage = Path(temp)
            (stage / "manifest.json").write_bytes(manifest.read_bytes())
            args = command + ["-GitHubReleaseDir", temp, "-SiteOrigin", origin]
            if mode == "full":
                args.append("-FullPortal")
            subprocess.run(args, check=True, timeout=600, stdin=subprocess.DEVNULL,
                           stdout=subprocess.DEVNULL, cwd=publisher.parent)
            os.replace(stage / target.name, target)
        for old in sorted(cache.glob("*.zip"), key=lambda f: f.stat().st_mtime)[:-max_pairs]:
            old.unlink(missing_ok=True)

    def app(env, start_response):
        def error(status):
            start_response(status, [("Content-Length", "0")])
            return []
        if env["REQUEST_METHOD"] != "GET" or env["PATH_INFO"] != "/v1/installers/" + manifest_hash:
            return error("404 Not Found")
        try:
            query = parse_qs(env["QUERY_STRING"], strict_parsing=True, max_num_fields=2)
            origin, = query["origin"]
            mode, = query["mode"]
        except (ValueError, KeyError):
            return error("400 Bad Request")
        host = origin[8:]
        if (mode not in ("full", "light") or not origin.startswith("https://") or
                len(host) > 253 or "." not in host or
                any(not re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", part)
                    for part in host.split("."))):
            return error("400 Bad Request")
        if not owns_address(host, env["REMOTE_ADDR"]):
            return error("403 Forbidden")
        digest = hashlib.sha256(origin.encode()).hexdigest()
        target = cache / f"miga-site-{digest}-{mode}.zip"
        if not lock.acquire(timeout=5):
            return error("503 Service Unavailable")
        try:
            build(target, origin, mode)
            stream = target.open("rb")
        except (OSError, subprocess.SubprocessError):
            return error("503 Service Unavailable")
        finally:
            lock.release()
        start_response("200 OK", [("Content-Type", "application/zip"),
                                   ("Content-Length", str(os.fstat(stream.fileno()).st_size)),
                                   ("Cache-Control", "no-store")])
        return FileWrapper(stream, 262144)
    return app


def from_environment():
    return create_app(os.environ["MIGA_EXPORT_DIR"], os.environ["MIGA_MANIFEST_SHA256"],
                      os.environ["MIGA_SHARED_MSI"], os.environ["MIGA_MANIFEST_KEY"],
                      os.environ["MIGA_MANIFEST_CLI"], server_assets=os.getenv("MIGA_SERVER_ASSETS"),
                      apk_signer=os.getenv("MIGA_APK_SIGNER"), certificate=os.getenv("MIGA_MSI_CERT"))
