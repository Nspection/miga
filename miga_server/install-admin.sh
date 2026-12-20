#!/bin/bash
set -euo pipefail
umask 077

[[ $(id -u) = 0 ]] || { echo root_required >&2; exit 1; }
[[ $(uname -s) = Linux && $(uname -m) = x86_64 ]] || { echo linux_x86_64_required >&2; exit 1; }
[[ ( $# = 2 && $1 = --mirror-only && $2 =~ ^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?$ ) ||
   $# = 1 && ( $1 = --retire-existing || $1 = --update-existing || $1 = --mirror-only || $1 =~ ^[0-9]{1,5}$ ) ]] ||
    { echo 'usage: install-admin.sh HTTPS_PORT | --retire-existing | --update-existing | --mirror-only [EXPECTED_REVISION]' >&2; exit 1; }
if [[ $1 = --update-existing && ! -e /var/lib/miga-admin && ! -L /var/lib/miga-admin &&
      ! -e /etc/systemd/system/miga-admin.service && ! -L /etc/systemd/system/miga-admin.service ]]; then
    exit 0
fi
for tool in python3 flock sha256sum sync stat; do command -v "$tool" >/dev/null; done
package=$(cd -- "$(dirname -- "$0")"; pwd)
cd "$package"
sha256sum -c SHA256SUMS --quiet
state=/var/lib/miga-admin
root=/usr/local/lib/miga-admin
config=/etc/miga/config.json
valid_regular_path() {
    [[ ! -L "$1" && ( ! -e "$1" || ( -f "$1" && $(stat -c '%u:%h' -- "$1") == 0:1 ) ) ]]
}

valid_directory_path() {
    local directory=$1
    while [[ "$directory" != / ]]; do
        [[ ! -L "$directory" ]] || return 1
        if [[ -e "$directory" ]]; then
            [[ -d "$directory" && $(stat -c '%u' -- "$directory") == 0 ]] || return 1
        fi
        directory=$(dirname -- "$directory")
    done
}
valid_directory_path /run && valid_regular_path /run/miga-admin-install.lock &&
    valid_regular_path /run/miga-update.lock || { echo unsafe_admin_lock_paths >&2; exit 1; }
exec 9>>/run/miga-admin-install.lock
flock -n 9 || { echo admin_install_busy >&2; exit 1; }
# A restart terminates the Admin cgroup, including any running VPN maintenance
# command. Take the same nonblocking lock before changing files or the service.
# The core installer completes and releases this lock before calling this script.
exec 8>>/run/miga-update.lock
flock -n 8 || { echo server_maintenance_busy >&2; exit 1; }
if [[ $1 = --mirror-only ]]; then
    # SSH owners can manage downloads without provisioning a grant service,
    # creating TLS keys or opening a listener. Keep the previous version.
    mirror=/usr/local/lib/miga-mirror
    valid_directory_path "$mirror/versions" || { echo unsafe_mirror_install_paths >&2; exit 1; }
    install -d -m 0700 "$mirror" "$mirror/versions"
    version=$(sha256sum SHA256SUMS | cut -d ' ' -f 1)
    target="$mirror/versions/$version"
    [[ ! -L "$target" && ( ! -e "$mirror/current" || -L "$mirror/current" ) ]] ||
        { echo unsafe_mirror_install_paths >&2; exit 1; }
    files=(miga-mirror.py miga-site.py miga_site_page.py miga-site.service miga_manifest_verify.py miga_portal.py miga_runtime.py miga_acme.py miga_nginx.py miga_fastcgi.py miga_rules.zip)
    if [[ ! -d "$target" ]]; then
        staged=$(mktemp -d "$mirror/versions/.new.XXXXXX")
        trap 'rm -rf -- "$staged"' EXIT
        install -m 0600 "${files[@]}" "$staged/"
        mv -T -- "$staged" "$target"
        trap - EXIT
    fi
    for file in "${files[@]}"; do
        valid_regular_path "$target/$file" && cmp -- "$file" "$target/$file" ||
            { echo invalid_mirror_package >&2; exit 1; }
    done
    if [[ $# = 2 ]]; then
        exec python3 "$target/miga-mirror.py" site-activate --expected-revision "$2"
    fi
    valid_regular_path /run/miga-mirror.lock || exit 1
    exec 7>>/run/miga-mirror.lock
    flock -n 7 || { echo mirror_busy >&2; exit 1; }
    installed="$mirror/current/miga-mirror.py"
    [[ -f "$installed" ]] || installed="$root/current/miga-mirror.py"
    if [[ -f "$installed" ]]; then
        python3 - "$installed" "$target/miga-mirror.py" <<'PY'
import pathlib, re, sys
def revision(path):
    match = re.search(r'^MODULE_REVISION = "([0-9.]+)"', pathlib.Path(path).read_text("utf8"), re.M)
    return tuple(map(int, match[1].split("."))) if match else ()
if revision(sys.argv[1]) > revision(sys.argv[2]):
    raise SystemExit("site_downgrade")
PY
    fi
    ln -sfnT -- "$target" "$mirror/.next"
    mv -Tf -- "$mirror/.next" "$mirror/current"
    # The static HTTPS service runs from its own readable copy. Refresh it together with
    # the module so a new page script is not blocked by the previous CSP hash.
    site=/usr/local/lib/miga-site
    if [[ -f "$site/miga-site.py" ]]; then
        for file in miga-site.py miga_site_page.py miga_fastcgi.py; do
            install -m 0644 "$mirror/current/$file" "$site/$file"
        done
        if [[ -f /etc/systemd/system/miga-site.service ]]; then
            if systemctl is-active --quiet miga-site.service; then
                systemctl try-restart miga-site.service && systemctl is-active --quiet miga-site.service ||
                    { echo restart_failed >&2; exit 1; }
            fi
        fi
    fi
    exit 0
fi
unit=/etc/systemd/system/miga-admin.service
valid_directory_path "$state" && valid_directory_path "$root/versions" &&
    valid_directory_path "$(dirname -- "$unit")" || { echo unsafe_admin_install_paths >&2; exit 1; }
admin_unit() {
cat <<UNIT
[Unit]
Description=MIGA administration
After=network.target
[Service]
Type=simple
Environment=PYTHONDONTWRITEBYTECODE=1
Environment=PATH=/usr/sbin:/usr/bin:/sbin:/bin
ExecStart=/usr/bin/python3 $target/admin_https.py --state $state --identity-config $config serve --listen 0.0.0.0 --port $port --certificate $state/tls.pem --private-key $state/tls-key.pem --server-cli /usr/local/miga_server --server-config $config --server-package $target
UMask=0077
KillMode=control-group
Restart=on-failure
RestartSec=5
[Install]
WantedBy=multi-user.target
UNIT
}

# SSH maintenance only. Keep the historical database, TLS material and journal
# for recovery. Never import a legacy grant into the UDP access model.
if [[ $1 = --retire-existing ]]; then
    service=miga-admin.service
    valid_directory_path /usr/local/libexec && valid_regular_path /usr/local/libexec/miga-lifecycle.py ||
        { echo unsafe_lifecycle_path >&2; exit 1; }
    [[ -d /usr/local/libexec ]] || install -d -m 0755 /usr/local/libexec
    helper=$(mktemp /usr/local/libexec/.miga-lifecycle.XXXXXX)
    trap 'rm -f -- "$helper"' EXIT
    install -m 0600 server-lifecycle.py "$helper"
    mv -T -- "$helper" /usr/local/libexec/miga-lifecycle.py
    for module in vpn-update site-transfer; do
        destination="/usr/local/libexec/miga-$module.py"
        valid_regular_path "$destination" || { echo unsafe_module_path >&2; exit 1; }
        helper=$(mktemp /usr/local/libexec/.miga-module.XXXXXX)
        install -m 0600 "$module.py" "$helper"
        mv -T -- "$helper" "$destination"
    done
    trap - EXIT
    if [[ -e "$unit" || -L "$unit" ]]; then
        valid_regular_path "$unit" && valid_regular_path "$state/port" &&
            [[ -f "$state/port" && -L "$root/current" ]] ||
            { echo unsafe_admin_unit >&2; exit 1; }
        port=$(cat "$state/port")
        target=$(readlink -f -- "$root/current")
        version=$(basename -- "$target")
        [[ $port =~ ^[0-9]{1,5}$ && $version =~ ^[0-9a-f]{64}$ &&
           "$target" = "$root/versions/$version" ]] &&
            cmp -s -- "$unit" <(admin_unit) &&
            [[ $(systemctl show -p FragmentPath --value "$service") = "$unit" ]] &&
            dropins=$(systemctl show -p DropInPaths --value "$service") && [[ -z "$dropins" ]] ||
            { echo foreign_admin_unit >&2; exit 1; }
        systemctl stop "$service"
        systemctl disable "$service"
        rm -- "$unit"
    fi
    systemctl daemon-reload
    load=$(systemctl show -p LoadState --value "$service" || true)
    active=$(systemctl show -p ActiveState --value "$service" || true)
    [[ "$load" = not-found && "$active" = inactive && ! -e "$unit" && ! -L "$unit" ]] ||
        { echo admin_retirement_incomplete >&2; exit 1; }
    exit 0
fi
for tool in openssl systemctl; do command -v "$tool" >/dev/null; done
install -d -m 0700 "$state" "$root" "$root/versions"
transaction="$state/.admin-install-transaction"
new_unit=
new_port=
staged=
tls=
snapshot=

mark() {
    : > "$transaction/$1"
    sync -f "$transaction"
}

valid_current() {
    local value=$1
    [[ -z "$value" ]] || {
        [[ "$value" == "$root/versions/"* && "${value##*/}" =~ ^[a-f0-9]{64}$ &&
           "$value" == "$root/versions/${value##*/}" && -d "$value" && ! -L "$value" ]]
    }
}

clear_transaction() {
    local discarded
    discarded=$(mktemp -d "$state/.admin-install-discard.XXXXXX") || return
    mv -Tf -- "$transaction" "$discarded" || return
    sync -f "$state" || return
    rm -rf -- "$discarded"
}

restore_file() {
    local saved=$1 destination=$2 temporary
    if [[ -f "$saved" ]]; then
        temporary=$(mktemp "${destination}.miga-restore.XXXXXX") || return
        if ! cp -p -- "$saved" "$temporary" || ! mv -Tf -- "$temporary" "$destination"; then
            rm -f -- "$temporary"
            return 1
        fi
    else
        rm -f -- "$destination"
    fi
}

validate_transaction() {
    # Never follow paths stored in a journal or use a foreign filesystem object.
    local entry name
    [[ -d "$transaction" && ! -L "$transaction" && $(stat -c '%u:%a' -- "$transaction") == 0:700 ]] || return 1
    for entry in "$transaction"/*; do
        name=${entry##*/}
        case "$name" in old|active|enabled|unit|port|activated|restart|enable|installation|tls|committed) ;; *) return 1 ;; esac
        [[ -f "$entry" && ! -L "$entry" && $(stat -c '%u:%h' -- "$entry") == 0:1 ]] || return 1
    done
    for name in old active enabled; do [[ -f "$transaction/$name" ]] || return 1; done
    valid_current "$(cat -- "$transaction/old")"
}

valid_destinations() {
    local item
    for item in "$unit" "$state/port" "$state/installation" "$state/tls-key.pem" "$state/tls.pem"; do
        valid_regular_path "$item" || return 1
    done
    [[ ! -e "$root/current" || -L "$root/current" ]]
}

recover_transaction() {
    local failures=0 old old_active old_enabled live
    if [[ ! -e "$transaction" && ! -L "$transaction" ]]; then return 0; fi
    validate_transaction && valid_destinations || { echo unsafe_admin_install_transaction >&2; return 1; }
    if [[ -f "$transaction/committed" ]]; then clear_transaction; return; fi
    old=$(cat -- "$transaction/old") || return
    old_active=$(cat -- "$transaction/active") || return
    old_enabled=$(cat -- "$transaction/enabled") || return
    case "$old_active" in active|inactive|failed) ;; *) return 1 ;; esac
    case "$old_enabled" in enabled|disabled|not-found|"") ;; *) return 1 ;; esac
    if [[ -f "$transaction/activated" ]]; then
        if [[ -f "$transaction/restart" ]]; then
            live=$(systemctl is-active miga-admin.service || true)
            case "$live" in
                inactive|failed) ;;
                *) systemctl stop miga-admin.service || return ;;
            esac
        fi
        if [[ -f "$transaction/enable" && "$old_enabled" != enabled && -f "$unit" ]]; then
            systemctl disable miga-admin.service || failures=1
        fi
        if [[ -n "$old" ]]; then
            ln -sfnT -- "$old" "$root/.next" && mv -Tf -- "$root/.next" "$root/current" || failures=1
        else
            rm -f -- "$root/current" || failures=1
        fi
        restore_file "$transaction/unit" "$unit" || failures=1
        restore_file "$transaction/port" "$state/port" || failures=1
        systemctl daemon-reload || failures=1
        if [[ -f "$transaction/enable" && "$old_enabled" = enabled ]]; then
            systemctl enable miga-admin.service || failures=1
        fi
        if (( ! failures )) && [[ -f "$transaction/restart" && "$old_active" = active ]]; then
            systemctl start miga-admin.service || failures=1
        fi
    fi
    if [[ -f "$transaction/tls" ]]; then rm -f -- "$state/tls-key.pem" "$state/tls.pem" || failures=1; fi
    if [[ -f "$transaction/installation" ]]; then rm -f -- "$state/installation" || failures=1; fi
    if (( failures )); then return 1; fi
    sync -f "$(dirname -- "$unit")" "$root" "$state" || return
    clear_transaction
}

restore() {
    local result=$?
    trap - EXIT
    trap '' HUP INT TERM
    set +e
    if [[ -n "$new_unit" ]]; then rm -f -- "$new_unit"; fi
    if [[ -n "$new_port" ]]; then rm -f -- "$new_port"; fi
    if [[ -n "$staged" && -d "$staged" ]]; then rm -rf -- "$staged"; fi
    if [[ -n "$tls" && -d "$tls" ]]; then rm -rf -- "$tls"; fi
    if [[ -n "$snapshot" && -d "$snapshot" ]]; then rm -rf -- "$snapshot"; fi
    rm -f -- "$root/.next"
    if ! recover_transaction; then
        echo "admin_rollback_incomplete backup=$transaction" >&2
        exit 1
    fi
    exit "$result"
}

if ! recover_transaction; then
    echo "admin_recovery_failed backup=$transaction" >&2
    exit 1
fi
valid_destinations || { echo unsafe_admin_install_paths >&2; exit 1; }
requested_port=$1
if [[ $1 = --update-existing ]]; then
    # Never bootstrap a new grant store, change a TLS pin or restore an
    # intentionally disabled listener as a side effect of a VPN upgrade.
    if [[ ! -f "$unit" || $(systemctl is-active miga-admin.service || true) != active ||
          $(systemctl is-enabled miga-admin.service || true) != enabled ]]; then
        echo admin_update_skipped_inactive
        exit 0
    fi
    for item in port installation tls-key.pem tls.pem admin-grants.sqlite3; do
        [[ -s "$state/$item" ]] || { echo incomplete_admin_installation >&2; exit 1; }
    done
    requested_port=$(cat "$state/port")
fi
[[ $requested_port =~ ^[0-9]{1,5}$ ]] || { echo invalid_port >&2; exit 1; }
port=$((10#$requested_port))
(( port >= 1024 && port <= 65535 )) || { echo invalid_port >&2; exit 1; }
identity=$(PYTHONPATH="$package" python3 - "$config" "$port" <<'PY'
from admin_host_ops import InstalledIdentity
from pathlib import Path
import json,sys
path=sys.argv[1]
public,_=InstalledIdentity(path).current()
cfg=json.loads(Path(path).read_text())
first,last=cfg.get('control_ports',[10000,15000])
if first <= int(sys.argv[2]) <= last:
    raise SystemExit("management_port_conflict")
print(public)
PY
)
old=$(readlink "$root/current" || true)
valid_current "$old" || { echo invalid_current_package >&2; exit 1; }
old_active=$(systemctl is-active miga-admin.service || true)
old_enabled=$(systemctl is-enabled miga-admin.service 2>/dev/null || true)
case "$old_active" in active|inactive|failed) ;; *) echo unstable_admin_service >&2; exit 1 ;; esac
case "$old_enabled" in enabled|disabled|not-found|"") ;; *) echo unsupported_admin_service >&2; exit 1 ;; esac
trap restore EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
snapshot=$(mktemp -d "$state/.admin-install-save.XXXXXX")
printf '%s\n' "$old" > "$snapshot/old"
printf '%s\n' "$old_active" > "$snapshot/active"
printf '%s\n' "$old_enabled" > "$snapshot/enabled"
if [[ -f "$unit" ]]; then cp -p -- "$unit" "$snapshot/unit"; fi
if [[ -f "$state/port" ]]; then cp -p -- "$state/port" "$snapshot/port"; fi
sync -f "$snapshot"
mv -T -- "$snapshot" "$transaction"
snapshot=
sync -f "$state"
if [[ -e "$state/installation" ]]; then
    [[ $(cat "$state/installation") = "$identity" ]] || { echo installation_changed >&2; exit 1; }
else
    mark installation
    printf '%s\n' "$identity" > "$state/installation"
fi
if [[ -e "$state/tls-key.pem" || -e "$state/tls.pem" ]]; then
    [[ -f "$state/tls-key.pem" && -f "$state/tls.pem" ]] || { echo incomplete_tls_identity >&2; exit 1; }
else
    tls=$(mktemp -d "$state/tls.XXXXXX")
    openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -x509 -days 3650 \
        -subj /CN=MIGA-Admin -keyout "$tls/key" -out "$tls/cert" >/dev/null 2>&1
    mark tls
    install -m 0600 "$tls/key" "$state/tls-key.pem"
    install -m 0600 "$tls/cert" "$state/tls.pem"
    rm -f "$tls/key" "$tls/cert"
    rmdir "$tls"
fi
version=$(sha256sum SHA256SUMS | cut -d ' ' -f 1)
target="$root/versions/$version"
[[ ! -L "$target" ]] || { echo unsafe_admin_package_path >&2; exit 1; }
if [[ ! -d "$target" ]]; then
    staged=$(mktemp -d "$root/versions/.new.XXXXXX")
    for file in miga_access.py miga_awg.py miga_transit.py miga-awg-net.sh install-access.sh miga-access.service \
        miga-awg20 miga-awg31 miga-awg20-LICENSE.txt miga-awg31-LICENSE.txt \
        admin_grants.py admin_proof.py admin_rpc.py admin_https.py admin_vpn_ops.py admin_host_ops.py \
        server-lifecycle.py control-ports.py site-transfer.py vpn-update.py install.sh install-v2.sh update-v2.py prepare-dependencies.sh \
        ServerVersion.inc miga_server SHA256SUMS ADMIN_GRANT_PROTOCOL.md install-admin.sh OpenSSL-LICENSE.txt Noise-C-LICENSE.txt libsodium-LICENSE.txt LICENSE.txt \
        miga-mirror.py miga-site.py miga_site_page.py miga-site.service miga_manifest_verify.py miga_portal.py miga_runtime.py miga_acme.py miga_nginx.py miga_fastcgi.py miga_rules.zip; do
        install -m 0600 "$file" "$staged/$file"
    done
    chmod 0700 "$staged/miga_server"
    mv -T "$staged" "$target"
fi
(cd "$target"; cmp -- "$package/SHA256SUMS" SHA256SUMS && sha256sum -c SHA256SUMS --quiet)
mark activated
ln -sfnT -- "$target" "$root/.next"
mv -Tf "$root/.next" "$root/current"
new_unit=$(mktemp /etc/systemd/system/.miga-admin.XXXXXX)
admin_unit > "$new_unit"
chmod 0644 "$new_unit"
mv -Tf "$new_unit" "$unit"
systemctl daemon-reload
mark restart
if ! systemctl restart miga-admin.service || ! python3 - "$port" "$state/tls.pem" <<'PY'
import hashlib,socket,ssl,sys,time
port=int(sys.argv[1])
expected=hashlib.sha256(ssl.PEM_cert_to_DER_cert(open(sys.argv[2]).read())).digest()
ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
ctx.check_hostname=False
ctx.verify_mode=ssl.CERT_NONE
for attempt in range(12):
    try:
        with socket.create_connection(("127.0.0.1",port),1) as connection, ctx.wrap_socket(connection) as tls:
            if hashlib.sha256(tls.getpeercert(binary_form=True)).digest() == expected:
                break
    except OSError:
        pass
    time.sleep(1)
else:
    raise SystemExit("admin_listener_unavailable")
PY
then
    echo admin_service_update_failed >&2
    exit 1
fi
mark enable
systemctl enable miga-admin.service
new_port=$(mktemp "$state/.port.XXXXXX")
printf '%s\n' "$port" > "$new_port"
mv -Tf -- "$new_port" "$state/port"
fingerprint=$(openssl x509 -in "$state/tls.pem" -outform DER | sha256sum | cut -d ' ' -f 1)
sync -f "$(dirname -- "$unit")" "$root" "$state"
mark committed
printf 'installation=%s port=%s tls_sha256=%s\n' "$identity" "$port" "$fingerprint"
