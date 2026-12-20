"""Build isolated MIGA AmneziaWG engines from checked upstream archives (Go 1.25+)."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SOURCES = (
    ("20", "v0.2.19", "1cc94272ca8e9e223a5fe76382f5880f09d3c12d",
     "79b178414a43a23fc08738e4a514cccc7fa30604c74e7c9ff92450a61ea8049b"),
    ("31", "v3.1.20261116", "08fe3d33bbb116be09a6183d02609311b8b0c9e8",
     "47601107fdd52eace37e46b7ae64d7769639b1b612c1e132208f61069bcb8a16"),
)


def install_admission(src):
    # All injection points must match once in each verified source version.
    def patch(file, before, after):
        path = src / "device" / file
        code = path.read_text(encoding="utf8")
        if code.count(before) != 1:
            raise ValueError("Unknown AmneziaWG admission hook in " + file)
        path.write_text(code.replace(before, after), encoding="utf8")

    shutil.copyfile(Path(__file__).with_name("AwgSlot.go.in"), src / "device/miga_slot_linux.go")
    patch("peer.go", "type Peer struct {", "type Peer struct {\n\tmigaSlot migaSlot")
    patch("peer.go", "peer.timersStop()", "peer.migaSlot.stop()\n\tpeer.timersStop()")
    patch("receive.go", "validTailPacket = i",
          "if !peer.migaIncoming() { continue }\n\t\t\tvalidTailPacket = i")
    patch("receive.go", "if len(bufs) > 0 {\n\t\t\t_, err := device.tun.device.Write(",
          "if len(bufs) > 0 && peer.migaAllowed() {\n\t\t\t_, err := device.tun.device.Write(")
    # Control handshakes still have to run before an authenticated packet can arrive.
    patch("send.go", "err := peer.SendBuffers(bufs)",
          "var err error\n\t\tif peer.migaAllowed() { err = peer.SendBuffers(bufs) }")


def build(output, cache, go):
    output.mkdir(parents=True, exist_ok=True)
    cache.mkdir(parents=True, exist_ok=True)
    for suffix, tag, commit, checksum in SOURCES:
        archive = cache / (tag + ".zip")
        if not archive.exists():
            url = "https://codeload.github.com/amnezia-vpn/amneziawg-go/zip/" + commit
            with urllib.request.urlopen(url, timeout=60) as src:
                data = src.read(16000000)
            if hashlib.sha256(data).hexdigest() != checksum:
                raise ValueError("Unexpected AmneziaWG archive " + tag)
            archive.write_bytes(data)
        if hashlib.sha256(archive.read_bytes()).hexdigest() != checksum:
            raise ValueError("Invalid cached archive " + tag)
        with tempfile.TemporaryDirectory() as tmp:
            with zipfile.ZipFile(archive) as z:
                z.extractall(tmp)
            src = Path(tmp) / ("amneziawg-go-" + commit)
            module = (src / "go.mod").read_text().split()[1]
            # A pinned route must never listen on the public interface, even at startup.
            path = src / "conn/bind_std.go"
            code = path.read_text(encoding="utf8")
            old = 'conn, err := listenConfig().ListenPacket(context.Background(), network, ":"+strconv.Itoa(port))'
            if code.count(old) != 1:
                raise ValueError("Unknown upstream listener")
            path.write_text(code.replace('"net/netip"', '"net/netip"\n\t"os"').replace(old, '''host := ""
    if os.Getenv("MIGA_AWG_LOOPBACK") == "1" {
        if network != "udp4" { return nil, port, syscall.EAFNOSUPPORT }
        host = "127.0.0.1"
    }
    conn, err := listenConfig().ListenPacket(context.Background(), network, net.JoinHostPort(host, strconv.Itoa(port)))'''), encoding="utf8")
            install_admission(src)
            target = output.resolve() / ("miga-awg" + suffix)
            subprocess.run([go, "build", "-mod=readonly", "-trimpath", "-buildvcs=false",
                            "-ldflags=-s -w -buildid= -X " + module + "/ipc.socketDirectory=/run/miga-awg",
                            "-o", str(target), "."], cwd=src, check=True,
                           env=dict(os.environ, CGO_ENABLED="0", GOOS="linux", GOARCH="amd64", GOWORK="off"))
            shutil.copyfile(src / "LICENSE", str(target) + "-LICENSE.txt")
            print(tag, hashlib.sha256(target.read_bytes()).hexdigest())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, default=ROOT / "Build/awg-sources")
    parser.add_argument("--output", type=Path, default=ROOT / "Build/awg-linux")
    parser.add_argument("--go", default="go")
    args = parser.parse_args()
    build(args.output, args.cache, args.go)

