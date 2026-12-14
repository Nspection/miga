"""Adopt only the previous MIGA IP vhost. Leave ACME and other hosts alone."""
import ipaddress
import re
import socket
import ssl
from pathlib import Path

VHOST = Path("/etc/nginx/sites-enabled/default")
CONFIG = Path("/etc/nginx/sites-available/default")
ROOT = Path("/var/www/html")
SOCKET = "/run/miga-site-nginx/http.sock"
EMPTY = "location / { return 404; } # MIGA removed site"
STATIC = "location / { try_files $uri $uri/ =404; }"
PROXY = """location / {
        # MIGA managed site v2
        client_max_body_size 8m;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header Connection close;
        proxy_pass http://unix:/run/miga-site-nginx/http.sock;
    }"""


def listeners(run):
    result = {}
    for port in ("80", "443"):
        data = run("ss", "-H", "-ltnp", "sport = :" + port, optional=True) or ""
        names = sorted(set(re.findall(r'\("([a-zA-Z0-9_.-]{1,48})",pid=', data)))
        if data:
            result[port] = ", ".join(names) or "unknown"
    return result


def legacy(host=None):
    """Return the exact on-disk config only for the known dedicated layout."""
    try:
        if VHOST.resolve(strict=True) != CONFIG or ROOT.resolve() != ROOT:
            return None
        st = CONFIG.stat()
        if st.st_uid or st.st_mode & 0o022 or st.st_size > 65536:
            return None
        text = CONFIG.read_text()
        clean = re.sub(r"#.*", "", text)
        names = re.findall(r"(?m)^\s*server_name\s+([^;]+);", clean)
        if len(names) != 2 or names[0] != "_":
            return None
        ip = str(ipaddress.IPv4Address(names[1]))
        if host and host != ip:
            return None
        if (clean.count("server {") != 2 or clean.count("root /var/www/html;") != 2
                or "location ^~ /.well-known/acme-challenge/" not in clean
                or f"return 308 https://{ip}$request_uri;" not in clean
                or f"ssl_certificate /var/lib/miga-site-acme/certificates/{ip}.crt;" not in clean
                or f"ssl_certificate_key /var/lib/miga-site-acme/certificates/{ip}.key;" not in clean
                or re.search(r"(?m)^\s*(include|alias)\s", clean)
                or len(re.findall(r"(?m)^\s*location\s", clean)) != 3):
            return None
        if PROXY in text or EMPTY in text:
            return text
        page = ROOT / "index.html"
        if page.is_symlink() or page.stat().st_size > 1024 * 1024:
            return None
        html = page.read_text().lower()
        if (text.count(STATIC) == 1 and STATIC in clean and
                all(word in html for word in ("miga", ".msi", ".apk"))):
            return text
    except (OSError, ValueError, RuntimeError):
        pass
    return None


def trusted(host):
    with socket.create_connection(("127.0.0.1", 443), timeout=4) as raw:
        with ssl.create_default_context().wrap_socket(raw, server_hostname=host) as tls:
            return tls.getpeercert()


def switch(before, after, run, write, error):
    if not before or before == after:
        return
    if CONFIG.read_bytes() != before.encode():
        raise error("nginx_conflict")
    write(CONFIG, after.encode(), 0o644)
    try:
        run("nginx", "-t")
        run("systemctl", "reload", "nginx")
    except Exception as exc:
        write(CONFIG, before.encode(), 0o644)
        run("systemctl", "reload", "nginx", optional=True)
        raise error("nginx_reload_failed") from exc


def retire_old_downloads():
    # Never recursively delete the document root or unknown user content.
    if ROOT.resolve() != ROOT:
        return
    index = ROOT / "index.html"
    if index.is_symlink() or not index.is_file():
        return
    html = index.read_text().lower()
    if not all(word in html for word in ("miga", ".msi", ".apk")):
        return
    index.unlink()
    for folder in ROOT.iterdir():
        if (not re.fullmatch(r"miga-[a-z0-9.-]+", folder.name) or folder.is_symlink()
                or not folder.is_dir() or folder.is_mount()):
            continue
        contents = list(folder.iterdir())
        if not any(re.fullmatch(r"(?i)miga-[\w.-]+\.(?:msi|apk)", p.name) for p in contents):
            continue
        for item in contents:
            if item.is_file() and not item.is_symlink() and re.fullmatch(
                    r"(?i)miga-[\w.-]+\.(?:msi|apk|tar\.gz)|SHA256SUMS\.txt", item.name):
                item.unlink()
        if not any(folder.iterdir()):
            folder.rmdir()
