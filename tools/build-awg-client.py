"""Build native packet helpers against the same verified Go sources as the server."""
import argparse
import hashlib
import os
from pathlib import Path
import runpy
import subprocess
import tempfile
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SOURCES = runpy.run_path(str(ROOT / 'miga_server/build-awg.py'))['SOURCES']
parser = argparse.ArgumentParser()
parser.add_argument('--cache', type=Path, default=ROOT / 'Build/awg-sources')
parser.add_argument('--go', default='go')
parser.add_argument('--platform', choices=['linux','windows','android'], required=True)
parser.add_argument('--ndk',type=Path)
parser.add_argument('--arch', default='amd64')
parser.add_argument('--out', type=Path, required=True)
args = parser.parse_args()
args.cache.mkdir(parents=True, exist_ok=True)
args.out.mkdir(parents=True, exist_ok=True)
for suffix, tag, commit, checksum in SOURCES:
    archive = args.cache / (tag + '.zip')
    if not archive.exists():
        url = 'https://codeload.github.com/amnezia-vpn/amneziawg-go/zip/' + commit
        archive.write_bytes(urllib.request.urlopen(url, timeout=90).read())
    if hashlib.sha256(archive.read_bytes()).hexdigest() != checksum:
        raise ValueError('source mismatch')
    with tempfile.TemporaryDirectory() as tmp:
        with zipfile.ZipFile(archive) as z:
            z.extractall(tmp)
        src = Path(tmp) / ('amneziawg-go-' + commit)
        if args.platform == "windows":
            # Packet-only adapter. No virtual adapter, dependency on WinTun or driver installation.
            (src / "tun/tun_windows.go").unlink()
        package = src / 'cmd/migapacket'
        package.mkdir(parents=True)
        module = (src / 'go.mod').read_text().split()[1]
        template = (ROOT / 'Shared/AwgPacket.go.in').read_text(encoding='utf8')
        (package / 'main.go').write_text(template.replace('MOD/', module+'/').replace('VERSION',suffix),encoding='utf8')
        name = {'linux':'migaawg%s','windows':'migaawg%s.exe','android':'libmigaawg%s.so'}[args.platform] % suffix
        env = dict(os.environ,GOOS=args.platform,GOARCH=args.arch,CGO_ENABLED='0',GOWORK='off')
        if args.platform == 'android' and args.ndk:
            arch = {'arm':'armv7a-linux-androideabi','arm64':'aarch64-linux-android',
                    '386':'i686-linux-android','amd64':'x86_64-linux-android'}[args.arch]
            llvm = next((args.ndk / 'toolchains/llvm/prebuilt').glob('*/bin'))
            cc = llvm / (arch + '24-clang' + ('.cmd' if os.name=='nt' else ''))
            env.update(CGO_ENABLED='1', CC='"'+str(cc)+'"', CGO_LDFLAGS='-Wl,-z,max-page-size=16384')
        subprocess.run([args.go,'build','-trimpath','-mod=readonly','-buildvcs=false','-ldflags=-s -w -buildid=',
                        '-o',str(args.out.resolve()/name),'./cmd/migapacket'], cwd=src, check=True,
                       env=env)
        print(name)

