#!/bin/bash
# Called under the MIGA installation/update lock. No system AmneziaWG paths.
set -euo pipefail
umask 077
cd -- "$(dirname -- "$0")"
transit_sidecar() {
    python3 -I -B ./miga_transit_install.py "$@"
}
case "${1:-}" in
    transit-install) shift; transit_sidecar install "$@"; exit ;;
    transit-rollback) shift; transit_sidecar rollback "$@"; exit ;;
esac
base=/usr/local/libexec
target=$base/miga-access
unit=/etc/systemd/system/miga-access.service
old=$target.previous
marker=.miga-access-v1
modules=(miga_access.py miga_transit.py miga_awg.py miga-awg-net.sh miga-awg20 miga-awg31)
owned() {
    [[ -d $1 && ! -L $1 && -f $1/$marker && ! -L $1/$marker && $(stat -c %u:%a "$1") == 0:700 ]] || return 1
    local file
    for file in "$1"/* "$1"/.[!.]* "$1"/..?*; do
        [[ -e $file || -L $file ]] || continue
        [[ -f $file && ! -L $file && $(stat -c %u:%h "$file") == 0:1 ]] || return 1
        case "${file##*/}" in
            "$marker"|miga_access.py|miga_transit.py|miga_awg.py|miga-awg-net.sh|miga-awg20|miga-awg31) ;;
            *) return 1 ;;
        esac
    done
}
discard() {
    owned "$1" || return 1
    local name
    for name in "${modules[@]}" "$marker"; do rm -f -- "$1/$name"; done
    rmdir -- "$1"
}
legacy_rollback_allowed() {
    if grep -qx '# MIGA access transport contract 2' "$old/miga_access.py"; then return 0; fi
    local database=/var/lib/miga/clients.sqlite3
    [[ ! -L $database ]] || return 1
    [[ -e $database ]] || return 0
    python3 -B - "$database" <<'PY'
from contextlib import closing
from pathlib import Path
import sqlite3
import sys

with closing(sqlite3.connect(Path(sys.argv[1]).as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
    if not db.execute("SELECT 1 FROM sqlite_master WHERE name='access_transport_settings'").fetchone():
        sys.exit(0)
    import json
    if any(row[1] == "data" for row in db.execute("PRAGMA table_info(access_routes)")):
        for (raw,) in db.execute("SELECT data FROM access_routes WHERE revoked=0 OR pending<>0"):
            data = json.loads(raw)
            if data.get("transport_managed") or data.get("transport_upgrade", {}).get("phase") in (
                    "prepared", "decided", "commit_observed", "applied"):
                sys.exit("transport_rollback_requires_reconciliation")
    unsafe = db.execute("""
        SELECT 1 FROM access_routes r LEFT JOIN access_transport_settings s ON s.route=r.id
        WHERE (r.revoked=0 OR r.pending<>0) AND (
            s.mode NOT IN ('auto','tls') OR s.generation>0 OR EXISTS (
                SELECT 1 FROM access_transport_switches o WHERE o.route=r.id AND (
                    o.phase IN ('prepared','barrier','committed') OR
                    (o.phase='cancelled' AND (o.local_barrier<>0 OR o.peer_barrier<>0)))))
        LIMIT 1
    """).fetchone()
    if unsafe:
        sys.exit("transport_rollback_requires_reconciliation")
PY
}
restore() {
    [[ ! -L $unit && ! -L $old && ! -L $target ]] || return 1
    if [[ -e $old ]]; then
        owned "$old" || return 1
        legacy_rollback_allowed || return 1
        if [[ -e $target ]]; then discard "$target"; fi
        mv -T "$old" "$target"
        install -m 0644 "$target/$marker" "$unit"
    elif [[ -f $target/$marker && -e $target.fresh ]]; then
        owned "$target" || return 1
        systemctl disable miga-access.service || true
        rm -f -- "$unit"
        discard "$target"
    fi
    rm -f -- "$target.fresh"
    systemctl daemon-reload
}
[[ $EUID == 0 && ! -L $base && ! -L $target && ! -L $unit && ! -L $old ]] || exit 1
case "${1:-}" in
    rollback) restore; exit ;;
    commit)
        if [[ -e $old ]]; then discard "$old"; fi
        rm -f -- "$target.fresh"
        exit ;;
    install|preflight) ;;
    *) exit 2 ;;
esac
[[ ! -e $old && ! -e $target.fresh && ! -L $target.fresh ]] || exit 1
[[ ! -L $target.fresh && ! -e $unit.d && ! -L $unit.d ]] || exit 1
if [[ -e $target || -e $unit ]]; then
    owned "$target" && cmp -s "$target/$marker" "$unit" || exit 1
fi
for name in "${modules[@]}" miga-access.service; do
    [[ -f $name && ! -L $name && -s $name ]] || exit 1
done
python3 -B - <<'PY'
from cryptography.hazmat.primitives.asymmetric import x25519
import sys
if sys.version_info < (3, 9):
    sys.exit("Python 3.9+ required")
import miga_access
miga_access.transit.self_test()
PY
# During update preflight the existing unit can still own its TUNs. At install
# the main service and its dependent unit have stopped, so none may remain.
if [[ $1 == install || ! -e $target ]]; then
    for iface in miga20 miga31; do
        if [[ -e /sys/class/net/$iface ]]; then
            echo "awg_interface_conflict interface=$iface" >&2
            exit 1
        fi
    done
fi
if [[ $1 == preflight ]]; then exit 0; fi
[[ -d $base ]] || install -d -m 0755 "$base"
stage=$(mktemp -d "$target.new.XXXXXXXX")
clear_stage() {
    if [[ -d $stage && ! -L $stage ]]; then
        local name
        for name in "${modules[@]}" "$marker"; do rm -f -- "$stage/$name"; done
        rmdir -- "$stage"
    fi
}
trap clear_stage EXIT
for name in "${modules[@]}"; do
    mode=0700
    if [[ $name == *.py ]]; then mode=0600; fi
    install -m "$mode" "$name" "$stage/$name"
done
install -m 0600 miga-access.service "$stage/$marker"
if [[ -e $target ]]; then mv -T "$target" "$old"; else touch "$target.fresh"; fi
trap restore ERR
mv -T "$stage" "$target"
install -m 0644 "$target/$marker" "$unit"
systemctl daemon-reload
systemctl enable miga-access.service
trap - ERR

