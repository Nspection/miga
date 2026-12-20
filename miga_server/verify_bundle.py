"""Portable release checks shared by Linux, Windows MSI and Android packaging."""
import argparse
import hashlib
import io
from pathlib import Path
import re
import struct
import tarfile


def digest(data):
    return hashlib.sha256(data).hexdigest()


def verify_elf(data):
    # Read program headers (not section names) so stripped binaries work on Windows too.
    if (len(data) < 64 or data[:7] != b"\x7fELF\x02\x01\x01" or
            struct.unpack_from("<HH", data, 16) not in ((2, 62), (3, 62))):
        raise ValueError("Expected Linux x86-64 ELF")
    start, = struct.unpack_from("<Q", data, 32)
    stride, count = struct.unpack_from("<HH", data, 54)
    if stride != 56 or start + count * stride > len(data):
        raise ValueError("Invalid ELF program headers")
    loads, dynamic, interpreters = [], [], []
    for index in range(count):
        kind, _, offset, address, _, size, _, _ = struct.unpack_from("<II6Q", data, start + index * stride)
        if offset + size > len(data):
            raise ValueError("Truncated ELF segment")
        if kind == 1:
            loads.append((address, offset, size))
        elif kind == 2:
            dynamic.append(data[offset:offset + size])
        elif kind == 3:
            interpreters.append(data[offset:offset + size])
    if interpreters != [b"/lib64/ld-linux-x86-64.so.2\0"] or len(dynamic) != 1 or len(dynamic[0]) % 16:
        raise ValueError("Expected glibc x86-64 executable")
    needed, strings, length = [], None, None
    for tag, value in struct.iter_unpack("<QQ", dynamic[0]):
        if tag == 0:
            break
        if tag == 1:
            needed.append(value)
        elif tag == 5:
            strings = value
        elif tag == 10:
            length = value
    else:
        raise ValueError("Unterminated ELF dynamic table")
    if not strings or not length or not needed:
        raise ValueError("Missing ELF dependencies")
    for address, offset, size in loads:
        if address <= strings and strings + length <= address + size:
            first = offset + strings - address
            table = data[first:first + length]
            break
    else:
        raise ValueError("Missing ELF dynamic strings")
    allowed = {b"libc.so.6", b"libm.so.6", b"libdl.so.2", b"libpthread.so.0",
               b"librt.so.1", b"ld-linux-x86-64.so.2"}
    for index in needed:
        name = table[index:table.index(b"\0", index)]
        if name not in allowed:
            raise ValueError(f"Non-portable runtime dependency {name!r}. Run build-server-linux.ps1.")
    versions = [s for s in table.split(b"\0") if s.startswith(b"GLIBC_")]
    if not versions or any(not re.fullmatch(rb"GLIBC_\d+\.\d+(\.\d+)?", s) or
                           tuple(map(int, s[6:].split(b"."))) > (2, 31, 0) for s in versions):
        raise ValueError("Expected glibc <= 2.31 (Debian 11)")
    if b"GLIBCXX_" in table or b"CXXABI_" in table:
        raise ValueError("Expected static C++ runtime")


def verify_access(files, modes):
    required = {"install-access.sh", "miga-access.service", "miga-awg-net.sh",
                "miga_access.py", "miga_awg.py", "miga_transit.py", "install-v2.sh",
                "install.sh", "update-v2.py", "prepare-dependencies.sh"}
    if not required.issubset(files) or b"access_v1" not in files["miga_server"]:
        raise ValueError("Missing MIGA access v1 service")
    for name in required:
        if not files[name] or name.endswith(".sh") and not modes[name] & 0o100:
            raise ValueError("Incomplete access service: " + name)
    for engine in ("miga-awg20", "miga-awg31"):
        image = files.get(engine, b"")
        if (len(image) < 64 or image[:7] != b"\x7fELF\x02\x01\x01" or image[18:20] != b"\x3e\x00"
                or b"/run/miga-awg" not in image or b"MIGA_AWG_LOOPBACK" not in image or b"MIGA_SLOT_SOCKET" not in image
                or not modes[engine] & 0o100 or not files.get(engine + "-LICENSE.txt")):
            raise ValueError("Incomplete Linux AmneziaWG engine: " + engine)


def verify_archive(blob, expected, binary_hash=None, require_access=False):
    if len(blob) > 16_000_000 or digest(blob) != expected:
        raise ValueError("Invalid archive size or SHA-256")
    files, modes = {}, {}
    remaining = 64_000_000
    with tarfile.open(fileobj=io.BytesIO(blob), mode="r:gz") as archive:
        for entry in archive:
            if (not entry.isfile() or not re.fullmatch(r"[\w.-]+", entry.name, re.ASCII)
                    or entry.name in files or not 0 <= entry.size <= remaining):
                raise ValueError("Invalid archive entry")
            remaining -= entry.size
            files[entry.name] = archive.extractfile(entry).read()
            modes[entry.name] = entry.mode
    manifest = files.pop("SHA256SUMS")
    if manifest != "".join(f"{digest(content)}  {name}\n" for name, content in sorted(files.items())).encode():
        raise ValueError("Invalid archive member SHA-256")
    if files["ServerVersion.inc"].strip() != Path(__file__).with_name("ServerVersion.inc").read_bytes().strip():
        raise ValueError("Unexpected Linux server version")
    binary = files["miga_server"]
    if binary_hash and digest(binary) != binary_hash:
        raise ValueError("Bundled server does not match MSI executable")
    verify_elf(binary)
    if require_access:
        verify_access(files, modes)
    print(f"Verified archive SHA-256 {expected}, ELF SHA-256 {digest(binary)}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("archive", type=Path)
    parser.add_argument("checksum", type=Path)
    parser.add_argument("--server", type=Path)
    parser.add_argument("--require-access", action="store_true")
    args = parser.parse_args()
    checksum = args.checksum.read_text(encoding="ascii").strip()
    if not re.fullmatch(r"[a-f0-9]{64}  miga-server-linux-x86_64\.tar\.gz", checksum):
        parser.error("Invalid SHA256SUMS")
    verify_archive(args.archive.read_bytes(), checksum[:64], digest(args.server.read_bytes()) if args.server else None, args.require_access)
