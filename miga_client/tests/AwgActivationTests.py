"""Local-only MIGA activation checks for the bundled Windows TLS helper."""
import argparse
import datetime as dt
import json
import os
from pathlib import Path
import socket
import ssl
import subprocess
import tempfile
import threading

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import NameOID


def check(exe, case):
    key = ec.generate_private_key(ec.SECP256R1())
    cn = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, 'local test')])
    now = dt.datetime.now(dt.timezone.utc)
    cert = (x509.CertificateBuilder().subject_name(cn).issuer_name(cn)
            .public_key(key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - dt.timedelta(hours=2))
            .not_valid_after(now + dt.timedelta(hours=-1 if case == 'expired' else 1))
            .sign(key, hashes.SHA256()))
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    if case == 'old_tls':
        tls.maximum_version = ssl.TLSVersion.TLSv1_2
    with tempfile.TemporaryDirectory() as tmp:
        pem = Path(tmp) / 'test.pem'
        pem.write_bytes(cert.public_bytes(serialization.Encoding.PEM) +
                        key.private_bytes(serialization.Encoding.PEM,
                                          serialization.PrivateFormat.PKCS8,
                                          serialization.NoEncryption()))
        tls.load_cert_chain(pem)
    pin = cert.fingerprint(hashes.SHA256()).hex().upper()
    received = []
    errors = []
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        listener.listen(1)
        listener.settimeout(5)
        def serve():
            try:
                sock, _ = listener.accept()
                sock.settimeout(5)
                with tls.wrap_socket(sock, server_side=True) as stream:
                    request = stream.makefile('rb').readline(2048)
                    if request:
                        received.append(json.loads(request))
                        stream.sendall(b'{"result":"local"}\n')
            except (ssl.SSLError, ConnectionResetError) as e:
                if case == 'ok':
                    errors.append(str(e))
            except Exception as e:
                errors.append(str(e))
        server = threading.Thread(target=serve)
        server.start()
        request = dict(id='test', name='Windows', activation='demo')
        data = dict(host='127.0.0.1', port=listener.getsockname()[1],
                    pin='0'*64 if case == 'wrong_pin' else pin, request=request)
        result = subprocess.run([exe, '--activate-tls13'], timeout=16, capture_output=True,
                                input=(json.dumps(data)+'\n').encode())
        server.join(7)
        assert not server.is_alive() and not errors, errors
        if case == 'ok':
            assert result.returncode == 0 and received == [request]
            assert json.loads(result.stdout) == dict(result='local')
        else:
            assert result.returncode != 0 and not result.stdout and not received, case
        assert not result.stderr
        print('PASS', exe.name, case)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('folder', type=Path)
    args = parser.parse_args()
    for version in ('20', '31'):
        helper = args.folder / ('migaawg'+version+('.exe' if os.name == 'nt' else ''))
        for test in ('ok', 'wrong_pin', 'expired', 'old_tls'):
            check(helper, test)
