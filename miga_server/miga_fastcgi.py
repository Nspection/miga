"""HTTPS front end for the two fixed MIGA Rules entry points. No client-selected filenames."""
import socket
import struct

SOCKET = "/run/miga-rules/php.sock"
ROOT = "/var/lib/miga-rules/current/public"
MAX_OUTPUT = 16 * 1024 * 1024
HEADER = struct.Struct("!BBHHBB")


def record(kind, data=b""):
    return HEADER.pack(1, kind, 1, len(data), 0, 0) + data


def length(n):
    return bytes([n]) if n < 128 else struct.pack("!I", n | 0x80000000)


def exact(stream, count):
    data = stream.read(count)
    if len(data) != count:
        raise ValueError("incomplete FastCGI response")
    return data


def request(params, body):
    data = bytearray()
    for key, value in params.items():
        key, value = key.encode(), value.encode("latin1")
        data.extend(length(len(key)) + length(len(value)) + key + value)
    if len(data) > 65535:
        raise ValueError("headers too large")
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as conn:
        conn.settimeout(25)
        conn.connect(SOCKET)
        conn.sendall(record(1, struct.pack("!HB5x", 1, 0)) + record(4, data) + record(4))
        for start in range(0, len(body), 60000):
            conn.sendall(record(5, body[start:start + 60000]))
        conn.sendall(record(5))
        output = bytearray()
        with conn.makefile("rb") as stream:
            while True:
                version, kind, rid, size, pad, _ = HEADER.unpack(exact(stream, 8))
                if version != 1 or rid != 1:
                    raise ValueError("unexpected FastCGI record")
                data = exact(stream, size)
                exact(stream, pad)
                if kind == 3:
                    if len(data) != 8 or any(data[:5]):
                        raise ValueError("PHP failure")
                    return bytes(output)
                if kind == 6:
                    output.extend(data)
                    if len(output) > MAX_OUTPUT:
                        raise ValueError("oversized PHP response")


def parse_response(data):
    head, sep, body = data.partition(b"\r\n\r\n")
    if not sep or len(head) > 65536:
        raise ValueError("invalid FastCGI headers")
    status = 200
    headers = []
    for line in head.decode("latin1").split("\r\n"):
        if "\r" in line or "\n" in line or ":" not in line:
            raise ValueError("invalid PHP header")
        name, value = line.split(":", 1)
        if name.lower() == "status":
            status = int(value.strip().split()[0])
        elif name.lower() not in ("content-length", "connection", "transfer-encoding", "x-powered-by"):
            headers.append((name, value.strip()))
    return status, headers, body


def dispatch(handler, host_file, with_body):
    path, _, query = handler.path.partition("?")
    if path not in ("/", "/index.php", "/api.php", "/style.css", "/favicon.ico"):
        return False
    handler.close_connection = True
    try:
        host = host_file.read_text("ascii").strip()
        if handler.headers.get("Host", "").lower() not in (host, host + ":443"):
            raise ValueError("unknown host")
        if path in ("/style.css", "/favicon.ico"):
            if handler.command == "POST":
                return False
            body = (host_file.parent / path[1:]).read_bytes()
            status = 200
            headers = [("Content-Type", "text/css" if path.endswith("css") else "image/x-icon")]
        else:
            size = int(handler.headers.get("Content-Length", "0"))
            if (handler.headers.get("Transfer-Encoding") or not 0 <= size <= 8 * 1024 * 1024
                    or len(handler.headers.get_all("Content-Length", [])) > 1):
                raise ValueError("invalid body")
            script = "/index.php" if path == "/" else path
            params = {
                "SCRIPT_FILENAME": ROOT + script, "SCRIPT_NAME": script, "DOCUMENT_ROOT": ROOT,
                "REQUEST_METHOD": handler.command, "QUERY_STRING": query, "REQUEST_URI": handler.path,
                "HTTPS": "on", "SERVER_NAME": host, "HTTP_HOST": host, "SERVER_PORT": "443",
                "SERVER_PROTOCOL": "HTTP/1.1", "REMOTE_ADDR": handler.client_address[0],
                "HTTP_COOKIE": handler.headers.get("Cookie", ""), "CONTENT_LENGTH": str(size),
                "CONTENT_TYPE": handler.headers.get("Content-Type", ""),
            }
            status, headers, body = parse_response(request(params, exact(handler.rfile, size)))
    except (OSError, ValueError, IndexError):
        status, headers, body = 503, [("Cache-Control", "no-store")], b"catalog unavailable\n"
    handler.send_response(status)
    for name, value in headers:
        handler.send_header(name, value)
    handler.send_header("Content-Length", str(len(body)))
    handler.send_header("Connection", "close")
    handler.end_headers()
    if with_body:
        handler.wfile.write(body)
    return True
