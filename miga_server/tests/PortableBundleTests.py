import io
from pathlib import Path
import struct
import sys
import tarfile
import unittest

server = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(server))
from verify_bundle import verify_elf, verify_archive, digest


def elf(runtime=b"libc.so.6", version=b"GLIBC_2.31"):
    data = bytearray(512)
    data[:7] = b"\x7fELF\x02\x01\x01"
    struct.pack_into("<HH", data, 16, 3, 62)
    struct.pack_into("<Q", data, 32, 64)
    struct.pack_into("<HH", data, 54, 56, 3)
    interpreter = b"/lib64/ld-linux-x86-64.so.2\0"
    table = b"\0" + runtime + b"\0" + version + b"\0"
    for i, (kind, offset, size) in enumerate([(1, 0, 512), (2, 240, 64), (3, 304, len(interpreter))]):
        struct.pack_into("<II6Q", data, 64 + i * 56, kind, 0, offset, offset, 0, size, size, 1)
    struct.pack_into("<8Q", data, 240, 1, 1, 5, 352, 10, len(table), 0, 0)
    data[304:304 + len(interpreter)] = interpreter
    data[352:352 + len(table)] = table
    return bytes(data)


def bundle(binary, tamper=False):
    files = {"ServerVersion.inc": (server / "ServerVersion.inc").read_bytes(), "miga_server": binary}
    files["SHA256SUMS"] = "".join(f"{digest(v)}  {k}\n" for k, v in sorted(files.items())).encode()
    if tamper:
        files["miga_server"] += b"x"
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w:gz") as archive:
        for name, data in files.items():
            member = tarfile.TarInfo(name)
            member.size = len(data)
            archive.addfile(member, io.BytesIO(data))
    return output.getvalue()


class BundleTests(unittest.TestCase):
    def test_reject_dependencies_even_with_matching_hashes(self):
        for runtime in [b"libstdc++.so.6", b"libssl.so.1.1", b"libcrypto.so.3", b"libgcc_s.so.1"]:
            blob = bundle(elf(runtime))
            with self.subTest(runtime=runtime), self.assertRaisesRegex(ValueError, "Non-portable"):
                verify_archive(blob, digest(blob))

    def test_versions_and_truncation(self):
        for binary in [elf()[:150], elf(version=b"GLIBC_2.32"), elf(version=b"GLIBC_2.31\0GLIBCXX_3.4.29"),
                       elf(version=b"GLIBC_2.31\0CXXABI_1.3.13")]:
            with self.assertRaises(ValueError):
                verify_elf(binary)

    def test_hashes(self):
        binary = elf()
        blob = bundle(binary)
        verify_archive(blob, digest(blob), digest(binary))
        with self.assertRaisesRegex(ValueError, "Missing MIGA access"):
            verify_archive(blob, digest(blob), digest(binary), require_access=True)
        with self.assertRaisesRegex(ValueError, "archive size or SHA"):
            verify_archive(blob, "0" * 64)
        with self.assertRaisesRegex(ValueError, "MSI executable"):
            verify_archive(blob, digest(blob), "0" * 64)
        changed = bundle(binary, tamper=True)
        with self.assertRaisesRegex(ValueError, "member SHA"):
            verify_archive(changed, digest(changed))


if __name__ == "__main__":
    unittest.main()
