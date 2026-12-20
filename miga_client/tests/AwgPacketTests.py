"""Run two packet helpers via pipes only. No driver, network or persistent keys."""
import argparse
import base64
import ipaddress
import os
from pathlib import Path
import queue
import struct
import subprocess
import threading
import time

from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

def b64(raw):
    return base64.b64encode(raw).decode()

def run(exe,version):
    inbox=queue.Queue()
    def receive(i,stream):
        while header:=stream.read(3):
            kind,n=struct.unpack('!BH',header)
            data=stream.read(n)
            if len(data)!=n:
                break
            inbox.put((i,kind,data))
        inbox.put((i,-1,b''))
    def send(i,kind,data):
        streams[i].stdin.write(struct.pack('!BH',kind,len(data))+data)
        streams[i].stdin.flush()
    streams=[]
    addresses=['10.212.2.2','10.212.2.3']
    keys=[os.urandom(32),os.urandom(32)]
    public=[X25519PrivateKey.from_private_bytes(k).public_key().public_bytes(Encoding.Raw,PublicFormat.Raw) for k in keys]
    header='HeaderProtectionKey = '+b64(os.urandom(32))+'\n' if version=='31' else ''
    try:
        for i in range(2):
            child=subprocess.Popen([exe],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL)
            streams.append(child)
            threading.Thread(target=receive,args=(i,child.stdout),daemon=True).start()
            conf=f"""[Interface]
PrivateKey = {b64(keys[i])}
Address = {addresses[i]}/32
DNS = 1.1.1.1
MTU = 1280
Jc = 4
Jmin = 40
Jmax = 80
S1 = 32
S2 = 24
S3 = 16
S4 = 12
H1 = 1
H2 = 2
H3 = 3
H4 = 4
{header}
[Peer]
PublicKey = {b64(public[1-i])}
AllowedIPs = 0.0.0.0/0
Endpoint = 192.0.2.5:49200
PersistentKeepalive = 25
"""
            send(i,0,conf.encode())
        def packet(i):
            return bytes.fromhex('4500001c0000000040110000')+b''.join(ipaddress.ip_address(addresses[n]).packed for n in (i,1-i))+bytes.fromhex('0001000200080000')
        start=time.monotonic()
        ready=set()
        passed=set()
        while len(passed)<2 and time.monotonic()-start<15:
            try:
                i,kind,p=inbox.get(timeout=.25)
            except queue.Empty:
                if len(ready)==2:
                    for side in range(2):
                        send(side,1,packet(side))
                continue
            if kind==2:
                send(1-i,2,p)
            elif kind==0:
                ready.add(i)
            elif kind==1 and p==packet(1-i):
                passed.add(i)
            else:
                raise RuntimeError(f'bad frame type {kind}')
        if len(passed)!=2:
            raise RuntimeError('missing return traffic')
        print('PASS',version,'bidirectional IPv4')
    finally:
        for child in streams:
            child.kill()
            child.wait()

if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('folder',type=Path)
    args=parser.parse_args()
    for version in ['20','31']:
        run(args.folder/('migaawg'+version+('.exe' if os.name=='nt' else '')),version)

