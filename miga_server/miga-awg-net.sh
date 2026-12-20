#!/bin/bash
# Only rules recorded by a dedicated MIGA engine are removed on teardown.
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077
state=/run/miga-awg
tag=miga-access-v1
change() {
    local table=$1 chain=$2
    shift 2
    local base=(iptables -w 3 -t "$table")
    local args=("$@" -m comment --comment "$tag")
    if "${base[@]}" -C "$chain" "${args[@]}" 2>/dev/null; then
        if [[ $op == down ]]; then "${base[@]}" -D "$chain" "${args[@]}"; fi
    elif [[ $op == up ]]; then
        "${base[@]}" -I "$chain" 1 "${args[@]}"
    fi
}
op=${1:-}
case "$op" in
    guard|cleanup)
        if [[ $op == cleanup ]]; then
            for path in "$state"/miga*.net; do
                [[ -f $path && ! -L $path ]] || continue
                read -r iface subnet wan < "$path"
                "$0" down "$iface" "$subnet"
            done
            op=down
        else
            op=up
        fi
        change raw PREROUTING '!' -i lo -s 127.37.0.0/16 -j DROP
        exit 0 ;;
    up|down) [[ $# == 3 ]] || exit 2 ;;
    *) exit 2 ;;
esac
iface=$2
subnet=$3
[[ $iface =~ ^miga(20|31)([1-9][0-9]{0,2})?$ ]] || exit 2
version=${BASH_REMATCH[1]}
slot=${BASH_REMATCH[2]}
if [[ -z $slot ]]; then
    if [[ $version == 20 ]]; then slot=0; else slot=1; fi
elif ((slot < 2 || slot > 255)); then exit 2; fi
[[ $subnet == "10.212.$slot.0/24" ]] || exit 2
file=$state/$iface.net
[[ ! -L $state && ! -L $file ]] || exit 1
if [[ $op == up ]]; then
    [[ ! -e $file && -f /sys/class/net/$iface/tun_flags ]] || exit 1
    [[ -z $(ip -4 route show exact "$subnet") ]] || exit 1
    wan=$(ip -4 route show default | awk '/^default/ {for(i=1;i<NF;i++) if($i=="dev"){print $(i+1);exit}}')
else
    [[ -f $file ]] || exit 0
    read -r name addr wan < "$file"
    [[ $name == "$iface" && $addr == "$subnet" ]] || exit 1
fi
[[ $wan =~ ^[a-zA-Z0-9_.:-]{1,15}$ && $wan != "$iface" ]] || exit 1
if [[ $op == up ]]; then
    printf '%s %s %s\n' "$iface" "$subnet" "$wan" > "$file"
    trap '"$0" down "$iface" "$subnet"' ERR
    ip -4 addr add "10.212.$slot.1/24" dev "$iface"
fi
change filter INPUT -i "$iface" -j DROP
change filter FORWARD -i "$iface" -j DROP
change filter FORWARD -o "$iface" -j DROP
change filter FORWARD -i "$iface" -s "$subnet" -o "$wan" -j ACCEPT
change filter FORWARD -i "$wan" -d "$subnet" -o "$iface" -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
change nat POSTROUTING -s "$subnet" -o "$wan" -j MASQUERADE
if [[ $op == up ]]; then
    ip link set dev "$iface" mtu 1280 up
else
    rm -f -- "$file"
fi

