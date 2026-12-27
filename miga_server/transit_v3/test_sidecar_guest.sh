#!/bin/bash
set -euo pipefail
test "$(ls /sys/class/net)" = lo
mkdir -p /guest/{sidecar-test,var/lib/miga,usr/local/libexec/miga-access}
cp /artifact/miga-transit-linux-x86_64.tar.gz{,.sha256} /guest/sidecar-test/
PYTHONPATH=/source/miga_server python3 -B - <<'PY'
from pathlib import Path
import runpy

bundle = runpy.run_path('/source/miga_server/build-vpn-install-bundle.py')
assert 'miga_transit_install.py' not in bundle['SERVER_FILES']
Path('/guest/sidecar-test/install-access.sh').write_bytes(bundle['access_installer']())
PY
cp /source/miga_server/transit_v3/test_sidecar_install.py /guest/sidecar-test/test.py
cp /source/miga_server/{miga_transit.py,miga_awg.py} /guest/usr/local/libexec/miga-access/
cat >/guest/sidecar-test/boot <<'SH'
#!/bin/bash
set -eu
mount -t proc proc /proc || true
uname -r
python3 -V
if ! python3 -Bu /sidecar-test/test.py; then printf 'SIDECAR FAIL\n'; fi
exec sleep infinity
SH
chmod 700 /guest/sidecar-test/boot
mkfs.ext4 -q -F -d /guest /disk 960M
qemu-system-x86_64 -nodefaults -display none -no-reboot -serial file:/console -m 640M -smp 2 -accel tcg \
    -kernel /kernel -initrd /initrd -append 'root=/dev/vda rw noresume init=/sidecar-test/boot console=ttyS0 panic=1 random.trust_cpu=on quiet' \
    -drive file=/disk,format=raw,if=virtio &
guest=$!
trap 'kill "$guest" 2>/dev/null || true' EXIT
for ((attempt=0; attempt<75; ++attempt)); do
    if grep -qsE 'SIDECAR (PASS|FAIL)|Kernel panic' /console; then break; fi
    sleep 2
done
tail -40 /console
grep -q 'SIDECAR PASS' /console
