"""Standalone short-lived IP certificates isolated from the host Certbot."""
import ipaddress
import os
from pathlib import Path
import re

from miga_runtime import DOCKER, docker_preflight, mount

IMAGE = "certbot/certbot@sha256:4f127fb6dd85678252f90895a50ff724508d0623f159c8c846fb4203a012b430"
LE = Path("/var/lib/miga-acme")
MARKER = ".miga-docker-acme"
TIMER = "miga-acme.timer"
SERVICE = "miga-acme.service"
HEADER = "# Managed by MIGA IP certificate renewal\n"
SCHEDULE = HEADER + """[Unit]
Description=Check MIGA IP certificate
[Timer]
OnBootSec=5min
OnUnitActiveSec=6h
RandomizedDelaySec=15min
[Install]
WantedBy=timers.target
"""


def root(directory, native):
    return LE if os.path.lexists(directory / MARKER) else native


def command():
    # The standalone HTTP-01 server needs port 80 for the challenge only.
    return (*DOCKER, "run", "--rm", "--network=host", *mount(LE, "/etc/letsencrypt", True),
            IMAGE, "--non-interactive", "--no-directory-hooks")


class Acme:
    def __init__(self, args, run, error):
        self.args, self.run, self.error = args, run, error

    def _check(self):
        marker = self.args.tls_dir / MARKER
        if os.path.lexists(marker) and (marker.is_symlink() or not marker.is_file() or
                                      marker.read_bytes() != HEADER.encode()):
            raise self.error("certificate_exists")
        if LE.is_symlink() or (LE.exists() and (not LE.is_dir() or not marker.exists())):
            raise self.error("certificate_exists")
        for name in (TIMER, SERVICE):
            path = self.args.unit_dir / name
            if os.path.lexists(path) and (path.is_symlink() or not path.is_file() or
                                          not path.read_text().startswith(HEADER)):
                raise self.error("foreign_service")

    def preflight(self, checks, errors, packages, candidate):
        checks["renewal"] = TIMER
        try:
            self._check()
        except self.error as exc:
            errors.append(exc.code)
        docker_preflight(self.run, errors, packages, candidate)

    def reserve(self, mirror):
        self._check()
        mirror.write_atomic(self.args.tls_dir / MARKER, HEADER.encode(), 0o600)
        LE.mkdir(mode=0o700, exist_ok=True)

    def _validate(self, host, name):
        if str(ipaddress.IPv4Address(host)) != host or not re.fullmatch("miga-downloads-[0-9a-f]{32}", name):
            raise self.error("tls_identity_invalid")
        self._check()
        if not (self.args.tls_dir / MARKER).is_file() or not LE.is_dir():
            raise self.error("tls_identity_invalid")

    def issue(self, host, name):
        self._validate(host, name)
        self.run(*command(), "certonly", "--standalone", "--agree-tos",
                 "--register-unsafely-without-email", "--cert-name", name,
                 "--ip-address", host, "--preferred-profile", "shortlived", timeout=300)

    def enable(self, mirror, host, name):
        self._validate(host, name)
        source = LE / "live" / name
        hook = LE / "renewal-hooks/deploy/miga-downloads"
        guard = '[ "$RENEWED_LINEAGE" = ' + source.as_posix() + ' ] || exit 0'
        if hook.is_symlink() or not hook.is_file() or guard not in hook.read_text().replace("\\", "/").splitlines():
            raise self.error("certificate_incomplete")
        # The container cannot control systemd. Run the restricted deploy hook on
        # the host after renewal, including retries of a previously failed deploy.
        deploy = LE / "deploy"
        script = f"""#!/bin/sh
set -eu
export RENEWED_LINEAGE={source}
cd {self.args.tls_dir}
cert="$RENEWED_LINEAGE/fullchain.pem"
key="$RENEWED_LINEAGE/privkey.pem"
if cmp -s "$cert" cert.pem && cmp -s "$key" key.pem; then exit 0; fi
openssl verify -verify_ip {host} -purpose sslserver -untrusted "$cert" "$cert"
public=$(openssl x509 -in "$cert" -pubkey -noout)
private=$(openssl pkey -in "$key" -pubout)
[ "$public" = "$private" ]
tmp=$(mktemp -d .renew-XXXXXXXX)
trap 'rm -f "$tmp/key.pem" "$tmp/cert.pem"; rmdir "$tmp"' EXIT
cp -p key.pem cert.pem "$tmp/"
if ! {hook}; then
    mv "$tmp/key.pem" key.pem
    mv "$tmp/cert.pem" cert.pem
    systemctl restart miga-site.service
    exit 1
fi
"""
        unit = HEADER + f"""[Unit]
Description=Renew MIGA IP certificate
After=network-online.target docker.service
Requires=docker.service
ConditionPathExists={self.args.unit_dir}/miga-site.service
[Service]
Type=oneshot
TimeoutStartSec=10min
ExecStart={" ".join(command())} renew --cert-name {name}
ExecStartPost={deploy}
"""
        mirror.write_atomic(deploy, script.encode(), 0o700)
        mirror.write_atomic(self.args.unit_dir / SERVICE, unit.encode())
        mirror.write_atomic(self.args.unit_dir / TIMER, SCHEDULE.encode())
        self.run("systemctl", "daemon-reload")
        self.run("systemctl", "enable", "--now", TIMER)
        if self.run("systemctl", "is-enabled", TIMER) != "enabled" or self.run("systemctl", "is-active", TIMER) != "active":
            raise self.error("certbot_renewal_unavailable")
