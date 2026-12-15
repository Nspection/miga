"""One site action, authorized by the active MIGA administrator connection."""
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import socket
import sqlite3
import ssl
import subprocess
import sys
import tempfile
import time
from contextlib import closing

TOOL = "/usr/local/lib/miga-mirror/current/miga-mirror.py"
SCRIPT = "/usr/local/libexec/miga-site-transfer.py"
MAX_FILE = 512 * 1024 * 1024
MAX_REPLY = 512 * 1024
FLAGS = {"--json", "--reset", "--no-publish", "--replace-legacy", "--release-only", "--check-only"}
OPTIONS = {
    "status": "", "enable": "", "disable": "", "check-https": "", "journal": "lines", "sync": "origin channel upstream", "gc": "",
    "site-preflight": "origin mode channel", "site-mode": "origin mode channel no-publish source replace-legacy",
    "site-owner": "reset", "site-owner-check": "origin login", "site-remove": "origin",
    "site-source": "origin source channel", "github": "origin channel check-only",
    "site-update-check": "origin channel release-only",
    "site-update": "origin channel release-only target-manifest-sha256 expected-release expected-manifest-sha256",
}


def allowed(actor):
    with closing(sqlite3.connect("file:/var/lib/miga/clients.sqlite3?mode=ro", uri=True, timeout=2)) as db:
        return bool(db.execute("SELECT 1 FROM clients WHERE id=? AND role='admin' AND revoked=0 "
                               "AND (expires_at=0 OR expires_at>CAST(strftime('%s','now') AS INTEGER))",
                               (bytes.fromhex(actor),)).fetchone())


def validate(request):
    if not isinstance(request, dict) or request.keys() - {"key", "args", "files", "stdin"}:
        raise ValueError()
    args = request["args"]
    if (not isinstance(args, list) or not args or len(args) > 24 or
            not all(isinstance(s, str) and 0 < len(s) <= 1024 and not re.search(r"[\x00-\x1f]", s) for s in args)):
        raise ValueError()
    action = args[0]
    options = {"--" + name for name in OPTIONS[action].split()} | {"--json"}
    it = iter(args[1:])
    for flag in it:
        if flag not in options:
            raise ValueError()
        options.remove(flag)
        if flag not in FLAGS:
            value = next(it, "")
            if not value or value.startswith("-"):
                raise ValueError()
    owner = request.get("stdin")
    if owner is not None and (action not in ("site-mode", "site-owner") or not isinstance(owner, dict)
                              or not {"login", "password"} <= owner.keys()
                              or not all(isinstance(v, str) for v in owner.values())):
        raise ValueError()
    files = request.get("files", [])
    if not isinstance(files, list) or len(files) > 16:
        raise ValueError()
    if files:
        if action not in ("github", "site-mode", "site-update", "site-update-check") or "--check-only" in args:
            raise ValueError()
        types = set()
        names = set()
        total = 0
        for entry in files:
            if (not isinstance(entry, dict) or entry.keys() != {"name", "size"} or
                    type(entry["size"]) is not int or not 0 < entry["size"] <= MAX_FILE or
                    not re.fullmatch(r"[\w][\w .()+-]{0,180}\.(?:apk|msi|msp|json)", entry["name"], re.I)):
                raise ValueError()
            name = entry["name"].lower()
            suffix = Path(name).suffix
            total += entry["size"]
            if (name in names or total > 2 * MAX_FILE or
                    (suffix == ".json" and not re.fullmatch("manifest(?:-qa|-stable)?[.]json", name))):
                raise ValueError()
            names.add(name)
            if suffix in (".apk", ".msi"):
                if suffix in types:
                    raise ValueError()
                types.add(suffix)
        if types != {".apk", ".msi"}:
            raise ValueError()
    return list(args), owner, files


def invoke(actor, request, stream):
    args, owner, files = validate(request)
    if not allowed(actor):
        return {"error": "permission_denied"}
    with tempfile.TemporaryDirectory(prefix="miga-site-", dir="/tmp") as folder:
        for entry in files:
            remaining = entry["size"]
            with (Path(folder) / entry["name"]).open("xb") as out:
                while remaining:
                    block = stream.read(min(65536, remaining))
                    if not block:
                        raise ValueError()
                    out.write(block)
                    remaining -= len(block)
        if files:
            args.extend(["--folder", folder])
        if not allowed(actor):
            return {"error": "permission_denied"}
        result = subprocess.run([sys.executable, TOOL, *args],
                                input=json.dumps(owner).encode() if owner else b"",
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=900)
        if len(result.stdout) > MAX_REPLY:
            raise ValueError()
        reply = json.loads(result.stdout)
        if not isinstance(reply, dict) or (result.returncode and "error" not in reply):
            raise ValueError()
        return reply


def credentials(folder):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    cert, key = folder / "cert", folder / "key"
    subprocess.run(["/usr/bin/openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt",
                    "ec_paramgen_curve:prime256v1", "-nodes", "-days", "1", "-subj", "/CN=MIGA",
                    "-out", cert, "-keyout", key], check=True, timeout=5,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    context.load_cert_chain(cert, key)
    pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest()
    key.unlink()
    cert.unlink()
    return context, pin


def serve(actor, folder, host="0.0.0.0"):
    context, pin = credentials(folder)
    key = secrets.token_hex(32)
    with socket.socket() as listener:
        listener.bind((host, 0))
        listener.listen(4)
        ready = folder / "initial"
        ready.write_text(json.dumps(dict(port=listener.getsockname()[1], key=key, pin=pin)))
        ready.replace(folder / "ready")
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            listener.settimeout(max(0.1, deadline - time.monotonic()))
            try:
                conn, _ = listener.accept()
                with conn:
                    conn.settimeout(5)
                    with context.wrap_socket(conn, server_side=True) as tls, tls.makefile("rb") as stream:
                        line = stream.readline(16385)
                        if len(line) > 16384 or not line.endswith(b"\n"):
                            continue
                        req = json.loads(line)
                        if not isinstance(req, dict) or not hmac.compare_digest(key, req.get("key", "")):
                            continue
                        listener.close()
                        tls.settimeout(45)
                        try:
                            reply = invoke(actor, req, stream)
                            data = json.dumps(reply, ensure_ascii=False, separators=(",", ":")).encode()
                            if len(data) > MAX_REPLY:
                                raise ValueError()
                        except (ValueError, KeyError, TypeError, OSError, sqlite3.Error, subprocess.SubprocessError):
                            data = b'{"ok":false,"error":"operation_unconfirmed"}'
                        tls.sendall(data + b"\n")
                        return
            except (ValueError, OSError, TypeError):
                if listener.fileno() < 0:
                    return


def start(actor):
    if not allowed(actor):
        return {"error": "permission_denied"}
    unit = "miga-site-transfer-" + actor + "-" + secrets.token_hex(8)
    folder = Path("/run") / unit
    subprocess.run(["systemd-run", "--quiet", "--collect", "--unit=" + unit,
                    "--property=BindsTo=miga_server.service", "--property=After=miga_server.service",
                    "--property=RuntimeDirectory=" + unit, "--property=RuntimeDirectoryMode=0700",
                    "--property=UMask=0077", "--property=RuntimeMaxSec=1200",
                    "/usr/bin/python3", "-I", "-B", SCRIPT, "serve", actor, unit],
                   check=True, timeout=4, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    for _ in range(80):
        try:
            return json.loads((folder / "ready").read_bytes())
        except FileNotFoundError:
            time.sleep(.025)
    return {"error": "transfer_unavailable"}


if __name__ == "__main__":
    os.umask(0o077)
    if os.geteuid() != 0 or len(sys.argv) not in (3, 4) or not re.fullmatch("[0-9a-f]{32}", sys.argv[2]):
        sys.exit(1)
    actor = sys.argv[2]
    if sys.argv[1] == "serve" and len(sys.argv) == 4 and re.fullmatch("miga-site-transfer-" + actor + "-[0-9a-f]{16}", sys.argv[3]):
        serve(actor, Path("/run") / sys.argv[3])
    elif sys.argv[1] == "open":
        try:
            print(json.dumps(start(actor)))
        except (OSError, sqlite3.Error, subprocess.SubprocessError, ValueError):
            print('{"error":"transfer_unavailable"}')
