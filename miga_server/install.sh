#!/bin/bash
set -euo pipefail

configure_rx_ring() {
    install -d -m 0755 /usr/local/libexec || return 1
    local helper
    helper=$(mktemp /usr/local/libexec/miga-rx-ring.XXXXXX) || return 1
    if ! cat > "$helper" <<'RX_SCRIPT'
#!/bin/bash
python3 - "$@" <<'RX_PY'
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile

os.environ["LC_ALL"] = "C"
record = Path("/var/lib/miga/rx-before.json")
devices = Path("/sys/class/net")


def valid(value):
    return type(value) is int and 0 < value <= 0xffffffff


def load():
    directory = record.parent.lstat()
    if not stat.S_ISDIR(directory.st_mode) or directory.st_uid or directory.st_mode & 0o022:
        raise ValueError("unsafe_rx_directory")
    if not os.path.lexists(record):
        return {}
    info = record.lstat()
    if (not stat.S_ISREG(info.st_mode) or info.st_uid or info.st_nlink != 1 or
            stat.S_IMODE(info.st_mode) != 0o600 or info.st_size > 1048576):
        raise ValueError("unsafe_rx_snapshot")
    data = json.loads(record.read_bytes())
    if not isinstance(data, dict) or set(data) != {"miga_rx_v1"} or not isinstance(data["miga_rx_v1"], dict):
        raise ValueError("foreign_rx_snapshot")
    for name, row in data["miga_rx_v1"].items():
        if (not re.fullmatch(r"[A-Za-z0-9_.:][A-Za-z0-9_.:-]{0,14}", name) or name in (".", "..")
                or not isinstance(row, dict) or set(row) != {"device", "before", "applied", "boot"}
                or not isinstance(row["device"], str) or not row["device"]
                or not isinstance(row["boot"], str) or not valid(row["before"]) or not valid(row["applied"])):
            raise ValueError("invalid_rx_snapshot")
    return data["miga_rx_v1"]


def save(rows):
    with tempfile.NamedTemporaryFile(dir=record.parent, delete=False) as stream:
        try:
            stream.write(json.dumps({"miga_rx_v1": rows}, sort_keys=True).encode())
            stream.flush()
            os.fsync(stream.fileno())
            os.replace(stream.name, record)
        finally:
            if os.path.exists(stream.name):
                os.unlink(stream.name)


def settings(name):
    output = subprocess.run(["ethtool", "-g", name], check=True, capture_output=True, text=True, timeout=10).stdout
    maximum, current = output.split("Current hardware settings:", 1)
    def rx(section):
        line = re.search(r"^RX:\s*(\d+)\s*$", section, re.MULTILINE)
        if not line or not valid(int(line[1])):
            raise ValueError("rx_ring_invalid_settings")
        return int(line[1])
    return rx(maximum), rx(current)


def apply(path, rows, restoring):
    if (path / "device/driver").resolve().name != "vmxnet3":
        return
    name = path.name
    device = (path / "device").resolve(strict=True).name
    row = rows.get(name)
    if row is not None and row["device"] != device:
        return
    if restoring and row is None:
        return
    maximum, current = settings(name)
    if restoring:
        if current != row["applied"] or current == row["before"]:
            return
        target = row["before"]
    else:
        boot = (Path("/proc/") / "sys/kernel/random/boot_id").read_text().strip()
        if row:
            if current == row["applied"]:
                return
            # The driver may revert to its initial setting on reboot. Never
            # reapply over a manual change observed during the current boot.
            if boot == row["boot"] or current != row["before"]:
                return
        target = min(4096, maximum)
        if not re.fullmatch(r"[A-Za-z0-9_.:][A-Za-z0-9_.:-]{0,14}", name):
            raise ValueError("invalid_rx_interface")
        # Also remember an already large ring so subsequent manual changes
        # are not mistaken for a newly discovered adapter on update.
        rows[name] = dict(device=device, before=current, applied=max(current, target), boot=boot)
        save(rows)
        if current >= target:
            return
    result = subprocess.run(["ethtool", "-G", name, "rx", str(target)], timeout=10)
    actual = settings(name)[1]
    if not restoring and actual != target:
        rows[name]["applied"] = actual
        save(rows)
    result.check_returncode()
    if actual != target and (restoring or not current < actual < target):
        raise ValueError("rx_ring_verify_failed")
    print(f"rx_ring_ready interface={name} rx={actual}")


rows = load()
if sys.argv[1:] == ["--check"]:
    sys.exit(0)
restoring = sys.argv[1:] == ["--restore"]
failed = False
for path in sorted(devices.iterdir()):
    try:
        apply(path, rows, restoring)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"rx_ring_failed interface={path.name} detail={error}", file=sys.stderr)
        failed = True
sys.exit(int(failed))
RX_PY
RX_SCRIPT
    then
        rm -f -- "$helper"
        return 1
    fi
    local unit
    unit=$(mktemp /etc/systemd/system/miga-rx-ring.service.XXXXXX) || { rm -f -- "$helper"; return 1; }
    if ! cat > "$unit" <<'RX_UNIT'
[Unit]
Description=MIGA VMXNET3 receive ring configuration
Wants=network-online.target
After=network-online.target
Before=miga_server.service

[Service]
Type=oneshot
ExecStart=/usr/local/libexec/miga-rx-ring
RemainAfterExit=yes

[Install]
WantedBy=multi-user.target
RX_UNIT
    then
        rm -f -- "$unit" "$helper"
        return 1
    fi
    if ! python3 - "$helper" "$unit" <<'CHECK_RX'
import hashlib
import os
from pathlib import Path
import stat
import sys

for dest, source in zip(("/usr/local/libexec/miga-rx-ring", "/etc/systemd/system/miga-rx-ring.service"), sys.argv[1:]):
    if not os.path.lexists(dest):
        continue
    path = Path(dest)
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_uid or info.st_mode & 0o022 or info.st_nlink != 1:
        raise SystemExit("foreign_rx_file")
    data = path.read_bytes()
    if data != Path(source).read_bytes() and not (
            dest.endswith("miga-rx-ring") and hashlib.sha256(data).hexdigest() == "7ccaee6a198960218153f325f906bd4b51b88a9892c26184ba65b6953dceda13"):
        raise SystemExit("foreign_rx_file")
CHECK_RX
    then
        rm -f -- "$helper" "$unit"
        return 1
    fi
    chmod 0755 "$helper" && mv -f -- "$helper" /usr/local/libexec/miga-rx-ring || { rm -f -- "$helper" "$unit"; return 1; }
    chmod 0644 "$unit" && mv -f -- "$unit" /etc/systemd/system/miga-rx-ring.service || { rm -f -- "$unit"; return 1; }
    systemctl daemon-reload || return 1
    systemctl enable miga-rx-ring.service || return 1
    systemctl restart miga-rx-ring.service
}

if [ "${1:-}" = "--configure-rx-ring" ]; then
    [ "$EUID" -eq 0 ] || exit 1
    configure_rx_ring
    exit $?
fi
directory=$(cd -- "$(dirname -- "$0")" && pwd)
case "${1:-}" in
    --install|--protocol-v2)
        shift
        bash "$directory/install-v2.sh" "$@" || exit $?
        ;;
    --update)
        shift
        python3 "$directory/update-v2.py" "$@" || exit $?
        ;;
    *)
        printf '%s\n' 'Usage: install.sh --install HOST OUTGOING_INTERFACE | --update HOST' >&2
        exit 1
        ;;
esac

if [ -f "$directory/install-admin.sh" ]; then
    bash "$directory/install-admin.sh" --retire-existing || {
        echo vpn_installed_admin_retirement_failed >&2
        exit 1
    }
    bash "$directory/install-admin.sh" --mirror-only
elif [[ -e /etc/systemd/system/miga-admin.service || -L /etc/systemd/system/miga-admin.service ]]; then
    echo missing_admin_migration_package >&2
    exit 1
fi
