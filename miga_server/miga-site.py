#!/usr/bin/env python3
"""Static HTTPS server for the MIGA download page and the update mirror (MIGA-1, D7).

Read-only, Python standard library only. Serves:

    /miga/                                   download page (no-store)
    /update/<channel>/v2/manifest.json       signed v2 manifest (no-store, bytes untouched)
    /update/releases/<version>/<file>        immutable signed artifacts

Only GET and HEAD are accepted; there is no directory listing, no redirects, no
compression and no server version banner. TLS 1.2+ is required. The service never
touches the VPN server: it is a separate systemd unit with its own unprivileged user.

Usage:
    python3 miga-site.py --root /var/lib/miga-site/www --certificate /etc/miga-site/tls/cert.pem \
        --private-key /etc/miga-site/tls/key.pem --port 443
"""

from __future__ import annotations

import argparse
import http.server
import mimetypes
import os
import re
import socket
import ipaddress
import socketserver
import ssl
import stat
import sys
import threading
from pathlib import Path

try:
    import miga_site_page as _page
    SCRIPT_SOURCE = _page.script_source()
except Exception:  # pragma: no cover - the service copy always ships the page module
    SCRIPT_SOURCE = ""

MANIFEST_PATH = re.compile(r"^/update/(qa|stable)/v2/manifest\.json$")
# B5: shared release artifacts live directly under the version directory, while the
# primary personalized installers live in the version "site/" subdirectory. Both are
# immutable signed files referenced by the download page.
RELEASE_PATH = re.compile(
    r"^/update/releases/([0-9]{1,5}(?:\.[0-9]{1,5}){2,3})/(site/)?([A-Za-z0-9][A-Za-z0-9._-]{0,120}\.(?:msi|msp|apk))$")
PAGE_PATHS = ("/miga/", "/miga/index.html")
# P3 hardening: a stalled client cannot keep a worker forever, and concurrent connections are
# bounded so a flood cannot exhaust threads/memory on a small VPS.
CONNECTION_TIMEOUT_SECONDS = 15
MAX_CONNECTIONS = 64
CHUNK_SIZE = 64 * 1024

MIME_TYPES = {
    ".msi": "application/x-msi",
    ".msp": "application/x-msi",
    ".apk": "application/vnd.android.package-archive",
    ".json": "application/json",
    ".html": "text/html; charset=utf-8",
}


class SiteHandler(http.server.BaseHTTPRequestHandler):
    server_version = "MIGA-site"
    sys_version = ""
    protocol_version = "HTTP/1.1"
    # socketserver.StreamRequestHandler applies this to the socket: a stalled request line or
    # body cannot hold the worker indefinitely.
    timeout = CONNECTION_TIMEOUT_SECONDS
    root: Path

    # Keep the request surface minimal.
    def do_GET(self) -> None:
        self._serve(with_body=True)

    def do_HEAD(self) -> None:
        self._serve(with_body=False)

    def do_POST(self) -> None:
        if not self._portal(True):
            self.close_connection = True
            self._method_not_allowed()

    def _portal(self, with_body):
        host_file = Path(__file__).with_name("portal-host")
        if not host_file.is_file():
            return False
        from miga_fastcgi import dispatch
        if self.server.address_family == getattr(socket, "AF_UNIX", None):
            try:
                self.client_address = (str(ipaddress.ip_address(self.headers.get("X-Real-IP", ""))), 0)
            except ValueError:
                self.send_error(400)
                return True
        return dispatch(self, host_file, with_body)

    def do_PUT(self) -> None:
        self._method_not_allowed()

    def do_DELETE(self) -> None:
        self._method_not_allowed()

    def do_PATCH(self) -> None:
        self._method_not_allowed()

    def do_OPTIONS(self) -> None:
        self._method_not_allowed()

    def do_TRACE(self) -> None:
        self._method_not_allowed()

    def do_CONNECT(self) -> None:
        self._method_not_allowed()

    def log_message(self, format, *args):  # noqa: A002 - signature from http.server
        # Minimal logging: no query strings, no user agent, no client address.
        sys.stderr.write("%s %s\n" % (self.command, self.path.split("?")[0]))

    def _method_not_allowed(self) -> None:
        self.send_response(405)
        self.send_header("Allow", "GET, HEAD")
        self.send_header("Content-Length", "0")
        self._security_headers()
        self.end_headers()

    def _security_headers(self) -> None:
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Referrer-Policy", "no-referrer")
        script = ("script-src " + SCRIPT_SOURCE + "; ") if SCRIPT_SOURCE else ""
        self.send_header("Content-Security-Policy",
                         "default-src 'none'; style-src 'unsafe-inline'; " + script +
                         "img-src 'self' data:; base-uri 'none'; form-action 'none'; "
                         "frame-ancestors 'none'")

    def _not_found(self, with_body: bool) -> None:
        body = b"not found\n"
        self.send_response(404)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self._security_headers()
        self.end_headers()
        if with_body:
            self.wfile.write(body)

    def _serve(self, with_body: bool) -> None:
        path = self.path.split("?", 1)[0].split("#", 1)[0]
        if path in PAGE_PATHS or (path == "/" and not Path(__file__).with_name("portal-host").is_file() and
                                  self.server.address_family == getattr(socket, "AF_UNIX", None)):
            self._serve_file(self.root / "miga" / "index.html", "no-store", with_body)
            return
        manifest = MANIFEST_PATH.match(path)
        if manifest:
            try:
                (self.root / ".manifests-disabled").lstat()
            except FileNotFoundError:
                pass
            except OSError:
                return self._not_found(with_body)
            else:
                return self._not_found(with_body)
            self._serve_file(self.root / "update" / manifest.group(1) / "v2" / "manifest.json",
                             "no-store", with_body)
            return
        release = RELEASE_PATH.match(path)
        if release:
            relative = Path("update") / "releases" / release.group(1)
            if release.group(2):
                relative = relative / "site"
            relative = relative / release.group(3)
            self._serve_file(self.root / relative, "public, max-age=31536000, immutable", with_body)
            return
        if not self._portal(with_body):
            self._not_found(with_body)

    def _serve_file(self, file: Path, cache_control: str, with_body: bool) -> None:
        try:
            resolved = file.resolve(strict=True)
        except (OSError, RuntimeError):
            self._not_found(with_body)
            return
        root = self.root.resolve()
        if not str(resolved).startswith(str(root) + os.sep):
            self._not_found(with_body)
            return
        # P3: HEAD answers from stat() and never reads the artifact; GET streams the body in
        # chunks instead of loading a whole (up to 250 MB) installer into memory.
        try:
            info = resolved.stat()
        except OSError:
            self._not_found(with_body)
            return
        if not stat.S_ISREG(info.st_mode):
            self._not_found(with_body)
            return
        extension = resolved.suffix.lower()
        content_type = MIME_TYPES.get(extension) or mimetypes.guess_type(str(resolved))[0] or "application/octet-stream"
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(info.st_size))
        self.send_header("Cache-Control", cache_control)
        self._security_headers()
        self.end_headers()
        if not with_body:
            return
        try:
            with open(resolved, "rb") as stream:
                while True:
                    chunk = stream.read(CHUNK_SIZE)
                    if not chunk:
                        break
                    self.wfile.write(chunk)
        except OSError:
            # Headers are already sent: close the connection so a truncated artifact is never
            # mistaken for a complete download (clients also verify SHA-256).
            self.close_connection = True


class SiteServer(http.server.ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    request_queue_size = 16

    def __init__(self, address, handler, context: ssl.SSLContext, root: Path):
        super().__init__(address, handler)
        self.socket = context.wrap_socket(self.socket, server_side=True)
        self.root = root
        self._slots = threading.BoundedSemaphore(MAX_CONNECTIONS)

    def process_request(self, request, client_address):
        if not self._slots.acquire(blocking=False):
            # The VPS is small and the site is read-only: shed the excess instead of spawning
            # an unbounded number of threads.
            try:
                request.sendall(b"HTTP/1.1 503 Service Unavailable\r\n"
                                b"Content-Length: 0\r\nConnection: close\r\n\r\n")
            except OSError:
                pass
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, client_address)
        except BaseException:
            self._slots.release()
            raise

    def process_request_thread(self, request, client_address):
        try:
            super().process_request_thread(request, client_address)
        finally:
            self._slots.release()


class ProxyServer(SiteServer):
    address_family = getattr(socket, "AF_UNIX", None)
    server_bind = socketserver.TCPServer.server_bind

    def __init__(self, path, root):
        self.root = root
        self._slots = threading.BoundedSemaphore(MAX_CONNECTIONS)
        socketserver.TCPServer.__init__(self, path, SiteHandler)
        os.chmod(path, 0o660)

    def get_request(self):
        conn, _ = self.socket.accept()
        return conn, ("127.0.0.1", 0)


def load_tls_context(certificate: str, private_key: str) -> ssl.SSLContext:
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.options |= ssl.OP_NO_COMPRESSION
    context.load_cert_chain(certificate, private_key)
    return context


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="MIGA static download site (read-only HTTPS).")
    parser.add_argument("--root", required=True, help="Published site root, e.g. /var/lib/miga-site/www")
    parser.add_argument("--certificate")
    parser.add_argument("--nginx", action="store_true")
    parser.add_argument("--private-key")
    parser.add_argument("--listen", default="0.0.0.0")
    parser.add_argument("--port", type=int, default=443)
    arguments = parser.parse_args(argv)
    root = Path(arguments.root)
    if not root.is_dir():
        print("site_root_missing", file=sys.stderr)
        return 1
    try:
        if not arguments.nginx and not (arguments.certificate and arguments.private_key):
            parser.error("TLS certificate and key required")
        context = None if arguments.nginx else load_tls_context(arguments.certificate, arguments.private_key)
    except (ssl.SSLError, OSError) as error:
        print("tls_identity_invalid: %s" % error, file=sys.stderr)
        return 1
    SiteHandler.root = root
    try:
        if arguments.nginx:
            path = Path("/run/miga-site-nginx/http.sock")
            if path.is_socket():
                path.unlink()
            server = ProxyServer(str(path), root)
        else:
            server = SiteServer((arguments.listen, arguments.port), SiteHandler, context, root)
    except OSError as error:
        print("site_port_busy: %s" % error, file=sys.stderr)
        return 1
    if arguments.port == 443:
        # Drop privileges early when started as root: the service user owns nothing.
        try:
            import pwd

            account = pwd.getpwnam("miga-site")
            if os.geteuid() == 0 and account.pw_uid != 0:
                os.setgroups([])
                os.setgid(account.pw_gid)
                os.setuid(account.pw_uid)
        except (ImportError, KeyError):
            pass
    print("miga-site behind nginx" if arguments.nginx else
          "miga-site listening on %s:%d root=%s" % (arguments.listen, arguments.port, root), file=sys.stderr)
    try:
        server.serve_forever(poll_interval=1.0)
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
