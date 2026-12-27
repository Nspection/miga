#!/bin/bash
set -euo pipefail
test "$(ls /sys/class/net)" = lo
installed=false
if [[ ${1:-} == --installed ]]; then
    installed=true
    set -- --access
fi
export PYTHONPATH=/source/miga_server
python3 -B /source/miga_server/transit_v3/test_adapter.py --offer
cp -a /usr/lib/python3/dist-packages/{cryptography*,_cffi_backend*,cffi*,pycparser*} \
    /guest/usr/lib/python3/dist-packages/ 2>/dev/null || test -d /guest/usr/lib/python3/dist-packages/cryptography
cp /source/miga_server/miga_{relay,transit,v3_relay}.py /guest/
success="PAIR PASS MIGA 3.0 UDP"
if [[ ${1:-} == --switch || ${1:-} == --access ]]; then
    success="PAIR PASS TRANSIT"
    cp /source/miga_server/miga_{masque,paths,transport,transport_state}.py /guest/
    if [[ ${1:-} == --access ]]; then
        success="PAIR PASS ACCESS"
        cp /source/miga_server/{miga_access,miga_awg,miga_transit_runtime,test_miga_access}.py /guest/
        cp /source/miga_server/transit_v3/test_access_pair.py /guest/probe.py
    else
        cp /source/miga_server/transit_v3/test_switch.py /guest/probe.py
    fi
    cp -r /artifact/py /guest/
    PYTHONPATH=/artifact/py:$PYTHONPATH python3 -B -c 'from test_miga_masque import certificate;certificate("/guest/web.pem","/tmp/web.key")'
else
    cp /source/miga_server/transit_v3/test_guest.py /guest/probe.py
fi
install -m 755 /artifact/miga-transit-v3 /guest/miga-transit-v3
mkdir /guest/identity
cat >/guest/lab <<'SH'
#!/bin/bash
set -eu
mount -t proc proc /proc || true
mount -t sysfs sysfs /sys || true
modprobe virtio_net
ip link set lo up
ip link set eth0 up
ip addr add 192.0.2.$1/24 dev eth0
uname -r
export PYTHONPATH=/py
if ! python3 -Bu /probe.py "$1"; then
    printf 'PAIR FAIL guest %s\n' "$1"
fi
exec sleep infinity
SH
if $installed; then
    base=/guest/usr/local/libexec/miga-access
    mkdir -p "$base" /guest/fixture /guest/var/lib/miga
    cp /source/miga_server/{miga_transit.py,miga_awg.py} "$base/"
    python3 -B -c 'import runpy;open("/guest/usr/local/libexec/miga-access/miga_access.py","wb").write(runpy.run_path("/source/miga_server/build-vpn-install-bundle.py")["access_source"]())'
    cp /guest/{test_miga_access.py,probe.py} /guest/fixture/
    python3 -B -c 'import runpy;open("/guest/fixture/install-access.sh","wb").write(runpy.run_path("/source/miga_server/build-vpn-install-bundle.py")["access_installer"]())'
    cp /artifact/miga-transit-linux-x86_64.tar.gz{,.sha256} /guest/fixture/
    sed -i 's@export PYTHONPATH=/py@export PYTHONPATH=/usr/local/libexec/miga-access\ncd /fixture\nread -r sha rest <miga-transit-linux-x86_64.tar.gz.sha256\nbash install-access.sh transit-install miga-transit-linux-x86_64.tar.gz "$sha"@;s@-Bu /probe.py@-Bu /fixture/probe.py@' /guest/lab
    sed -i 's@/miga-transit-v3@/usr/local/libexec/miga-transit/miga-transit-v3@' /guest/fixture/probe.py
fi
chmod 700 /guest/lab
python3 -B - <<'PY'
import miga_transit

for node in (10, 11):
    miga_transit.generate('42' * 16, f'/tmp/identity-{node}')
PY
for node in 10 11; do
    peer=$((21-node))
    if [[ ${1:-} == --switch || ${1:-} == --access ]]; then
        if [[ $node == 10 ]]; then install -m 600 /tmp/web.key /guest/web.key
        else rm /guest/web.key; fi
    fi
    cp -r /tmp/identity-"$node"/* /guest/identity/
    cp /tmp/identity-"$peer"/*/cert.pem /guest/other.pem
    mkfs.ext4 -q -F -d /guest /disk"$node" 960M
done
start() {
    qemu-system-x86_64 -nodefaults -display none -no-reboot -serial file:/console"$1" \
        -m 640M -smp 2 -accel tcg -kernel /kernel -initrd /initrd \
        -append "root=/dev/vda rw noresume init=/lab net.ifnames=0 console=ttyS0 panic=1 random.trust_cpu=on quiet -- $1" \
        -drive file=/disk"$1",format=raw,if=virtio \
        -device virtio-net-pci,netdev=n,mac=52:54:00:42:42:"$1" -netdev socket,id=n,"$2"=127.0.0.1:4242 &
}
start 10 listen
target_pid=$!
sleep 2
start 11 connect
mirror_pid=$!
trap 'kill "$target_pid" "$mirror_pid" 2>/dev/null || true' EXIT
for ((attempt=0; attempt<120; ++attempt)); do
    if grep -qs "$success" /console11 ||
        grep -qsE 'PAIR FAIL|Kernel panic' /console{10,11}; then break; fi
    sleep 2
done
for node in 10 11; do
    printf 'Guest %s\n' "$node"
    tail -55 /console"$node"
done
grep -q "$success" /console11
