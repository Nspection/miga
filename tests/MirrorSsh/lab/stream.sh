#!/bin/bash
# Executed only in the private guest, with SLIRP restricted and Docker --network none.
set -euo pipefail
cd /root
test -x /root/stream-probe
test ! -e /etc/miga/config.json
ip addr add 8.8.8.8/32 dev lo
# Same firewall fixtures as CheckNegotiation. No guest firewall lifecycle is under test.
mkdir -m700 /root/fixture
ln -s /usr/bin/true /root/fixture/iptables
ln -s /usr/bin/true /root/fixture/conntrack
ssh-keygen -q -t ed25519 -N '' -f /root/.ssh/stream
cat /root/.ssh/stream.pub >>/root/.ssh/authorized_keys
echo "isolated-target $(cat /etc/ssh/ssh_host_ed25519_key.pub)" >/root/.ssh/stream_known
cat >/root/proxy.py <<'PY'
import fcntl, os, struct, subprocess
fd = os.open('/dev/net/tun', os.O_RDWR)
name = fcntl.ioctl(fd, 0x400454ca, struct.pack('16sH22x', b'stream%d', 0x1001)).split(b'\0')[0].decode()
subprocess.run(['ip', 'link', 'set', name, 'up'], check=True)
subprocess.run(['ip','route','replace','10.64.0.0/16','dev',name],check=True)
if fd != 3: os.dup2(fd,3)
os.set_inheritable(3, True)
os.environ['PATH'] = '/root/fixture:' + os.environ['PATH']
os.execv('/root/stream-probe',['stream-probe'])
PY
cat > /root/stream.conf <<'CFG'
Host isolated-target
    Hostname 8.8.8.8
    HostKeyAlias isolated-target
    BatchMode yes
    PreferredAuthentications publickey
    IdentityFile /root/.ssh/stream
    IdentitiesOnly yes
    HostKeyAlgorithms ssh-ed25519
    StrictHostKeyChecking yes
    UserKnownHostsFile /root/.ssh/stream_known
    ConnectTimeout 50
    ProxyCommand python3 /root/proxy.py
CFG
ssh -F /root/stream.conf isolated-target 'test "$(id -u)" = 0'
echo "PASS ordinary MIGA user / one slot / pinned OpenSSH command"
head -c 131072 /dev/urandom >/root/payload
printf 'put /root/payload /tmp/upload\nget /tmp/upload /root/returned\n' | timeout 150 sftp -F /root/stream.conf -b - isolated-target
cmp /root/payload /root/returned
echo "PASS SFTP 131072 bytes in both directions"
