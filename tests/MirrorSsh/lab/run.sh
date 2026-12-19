#!/bin/bash
set -euo pipefail
umask 077
test -f /bundle.dat || test -x /stream-probe
test "$(ls /sys/class/net)" = lo || { echo "Use --network none"; exit 1; }
mkdir -p /root/.ssh /guest/root/.ssh
ssh-keygen -q -t ed25519 -N '' -f /root/.ssh/id_ed25519
cp /root/.ssh/id_ed25519.pub /root/.ssh/authorized_keys
cp /root/.ssh/id_ed25519.pub /guest/root/.ssh/authorized_keys
ssh-keygen -q -t ed25519 -N '' -f /guest/etc/ssh/ssh_host_ed25519_key
ssh-keygen -A
for peer in '2222 /etc' '2223 /guest/etc'; do
  read -r port dir <<< "$peer"
  echo "[127.0.0.1]:$port $(cat "$dir/ssh/ssh_host_ed25519_key.pub")" >> /root/.ssh/known_hosts
done
/usr/sbin/sshd -p 2222 -o ListenAddress=127.0.0.1 -o PermitOpen=127.0.0.1:2223 -o PasswordAuthentication=no
# Guest runs with its own kernel. No privileged container or writable host mounts.
sed -i 's/\r$//; s/^mount -t .*/& || true/; /ip link set eth0/i modprobe virtio_net' /guest/lab
if test -f /stream-probe; then
    install -m755 /stream-probe /guest/root/stream-probe
    sed 's/\r$//' /lab/stream.sh >/guest/root/stream.sh
fi
mkfs.ext4 -q -F -d /guest /disk 2G
qemu-system-x86_64 -nodefaults -display none -no-reboot -serial file:/console -m 1024M -smp 2 -cpu max -accel tcg \
 -kernel /kernel -initrd /initrd -append "root=/dev/vda rw noresume init=/lab net.ifnames=0 console=ttyS0 panic=1 random.trust_cpu=on" \
 -drive file=/disk,format=raw,if=virtio -device virtio-net-pci,netdev=n \
 -netdev user,id=n,net=192.0.2.0/24,restrict=on,hostfwd=tcp:127.0.0.1:2223-192.0.2.10:22 &
vm=$!
trap 'kill "$vm" 2>/dev/null || true' EXIT
opts=(-o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=8 -o HostKeyAlgorithms=ssh-ed25519 -J root@127.0.0.1:2222)
remote() { ssh "${opts[@]}" -p 2223 root@127.0.0.1 "$@"; }
for i in {1..90}; do
    if remote true 2>/tmp/check; then break; fi
    if ! kill -0 "$vm" || [ "$i" = 90 ]; then cat /tmp/check; tail -40 /console; exit 1; fi
    sleep 2
done
remote 'set -e; test ! -e /usr/local/miga_server; test ! -e /etc/miga/config.json; cat /proc/1/comm; uname -r; mkdir -m700 /root/install'
echo "PASS clean guest via pinned SSH jump"
if test -f /stream-probe; then
    remote 'bash /root/stream.sh'
    exit
fi
scp -q "${opts[@]}" -P 2223 /bundle.dat root@127.0.0.1:/root/install/bundle.dat
test "$(sha256sum /bundle.dat | cut -d" " -f1)" = "$(remote 'sha256sum /root/install/bundle.dat' | cut -d" " -f1)"
echo "PASS bundle SFTP"
remote 'set -e; cd /root/install; tar xzf bundle.dat; bash install.sh --protocol-v2 192.0.2.10 eth0; /usr/local/miga_server --version; systemctl is-active miga_server; systemctl stop miga_server; test "$(systemctl is-active miga_server)" = inactive'
echo "PASS installed and stopped"
remote 'set -e; systemctl start miga_server; systemctl is-active miga_server; systemctl is-enabled miga_server'
check_admin() {
remote "python3 - <<'PY'
import json,socket,time,subprocess
deadline=time.monotonic()+90
while True:
    try:
        s=socket.socket(socket.AF_UNIX,socket.SOCK_SEQPACKET)
        s.settimeout(5)
        s.connect('/var/lib/miga/admin.sock')
        break
    except (FileNotFoundError, ConnectionRefusedError):
        s.close()
        if time.monotonic()>=deadline:
            subprocess.run(['systemctl','show','miga_server','-p','ActiveState,SubState,Result,NRestarts'])
            raise
        time.sleep(1)
with s:
    s.sendall(b'{\"scope\":\"settings\",\"operation\":\"get\"}')
    assert type(json.loads(s.recv(65536))['max_sessions']) is int
PY"
remote 'systemctl is-active miga_server; systemctl show miga_server -p NRestarts'
}

check_admin
echo "PASS recovered via fresh SSH with working admin socket"

# Only the ephemeral guest receives this optional non-release build.
if test -f /candidate; then
    scp -q "${opts[@]}" -P 2223 /candidate root@127.0.0.1:/root/install/candidate
    test "$(sha256sum /candidate | cut -d" " -f1)" = "$(remote 'sha256sum /root/install/candidate' | cut -d" " -f1)"
    remote 'set -eu
        cd /root/install
        systemctl stop miga_server
        cp -p /usr/local/miga_server baseline
        sha256sum /etc/miga/config.json /var/lib/miga/identity > before.sha
        install -m755 candidate /usr/local/miga_server
        systemctl start miga_server'
    check_admin
    remote 'cd /root/install && sha256sum -c before.sha'
    echo "PASS candidate binary and unchanged identity/config"
    remote 'set -eu
        cd /root/install
        systemctl stop miga_server
        install -m755 baseline /usr/local/miga_server
        cmp baseline /usr/local/miga_server
        systemctl start miga_server'
    check_admin
    remote 'cd /root/install && sha256sum -c before.sha'
    echo "PASS rollback to original binary and working admin socket"
fi
