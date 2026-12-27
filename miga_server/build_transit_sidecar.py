"""Build the optional offline Linux transit asset from approved runtime inputs."""

import argparse
import email.parser
import gzip
import io
import json
from pathlib import Path
import re
import tarfile
import tempfile

from miga_transit_install import ARCHIVE, HELPER, MODULES, archive_files, member_name, sha
from verify_bundle import verify_elf


SERVER = Path(__file__).resolve().parent
ROOT = SERVER.parent
DEPENDENCIES = ROOT / "dependencies"


def text(data):
    return data.decode("utf-8-sig").replace("\r\n", "\n").replace("\r", "\n").encode("utf-8")


def license_text(name, member, manifest):
    source = manifest[name]
    archive = (DEPENDENCIES / source["archive"]).read_bytes()
    if sha(archive) != source["sha256"]:
        raise ValueError("transit_dependency_archive_checksum")
    directory = source["archive"].removesuffix(".tar.gz")
    with tarfile.open(fileobj=io.BytesIO(archive), mode="r:gz") as data:
        with data.extractfile(f"{directory}/{member}") as license_file:
            return text(license_file.read())


def vendor_files(directory):
    if not directory.is_dir() or directory.is_symlink():
        raise ValueError("transit_vendor_missing")
    files, versions = {}, {}
    for path in sorted(directory.rglob("*")):
        relative = path.relative_to(directory)
        if relative.parts[0] == "bin" or "__pycache__" in relative.parts or path.suffix == ".pyc":
            continue
        if path.is_symlink():
            raise ValueError(f"transit_vendor_symlink {relative}")
        if path.is_dir():
            continue
        name = f"vendor/{relative.as_posix()}"
        if not path.is_file() or not member_name(name):
            raise ValueError(f"transit_vendor_file {relative}")
        files[name] = path.read_bytes()
        if len(relative.parts) == 2 and relative.parts[0].endswith(".dist-info") and path.name == "METADATA":
            metadata = email.parser.BytesParser().parsebytes(files[name])
            key = re.sub(r"[-_.]+", "-", metadata["Name"].lower())
            if key in versions:
                raise ValueError(f"transit_vendor_duplicate {key}")
            versions[key] = metadata["Version"]
    if not {"aioquic", "h2"} <= versions.keys():
        raise ValueError("transit_vendor_missing_aioquic_or_h2")
    return files, versions


def build(helper, vendor, output):
    binary = helper.read_bytes()
    verify_elf(binary)
    files, versions = vendor_files(vendor)
    files.update({name: text((SERVER / name).read_bytes()) for name in MODULES})
    manifest = json.loads((DEPENDENCIES / "manifest.json").read_text(encoding="utf-8-sig"))
    files[HELPER] = binary
    files["LICENSE.txt"] = text((ROOT / "LICENSE.txt").read_bytes())
    files["Noise-C-LICENSE.txt"] = license_text("noise_c", "COPYING", manifest)
    files["libsodium-LICENSE.txt"] = license_text("libsodium", "LICENSE", manifest)
    files["manifest.json"] = json.dumps({"schema": 1, "abi": "cp311-linux-x86_64", "distributions": versions,
                                         "files": {name: sha(data) for name, data in files.items()}},
                                        sort_keys=True, separators=(",", ":")).encode("ascii") + b"\n"
    blob = io.BytesIO()
    with gzip.GzipFile(fileobj=blob, mode="wb", filename="", mtime=0) as compressed:
        with tarfile.open(fileobj=compressed, mode="w") as archive:
            for name, data in sorted(files.items()):
                entry = tarfile.TarInfo(name)
                entry.size = len(data)
                entry.mode = 0o700 if name == HELPER else 0o600
                archive.addfile(entry, io.BytesIO(data))
    data = blob.getvalue()
    digest = sha(data)
    output.mkdir(parents=True, exist_ok=True)
    archive = output / ARCHIVE
    checksum = output / (ARCHIVE + ".sha256")
    with tempfile.TemporaryDirectory(prefix=".transit-build-", dir=output) as scratch:
        candidate = Path(scratch) / ARCHIVE
        candidate.write_bytes(data)
        archive_files(candidate, digest)
        checksum_candidate = Path(scratch) / checksum.name
        checksum_candidate.write_bytes(f"{digest}  {ARCHIVE}\n".encode("ascii"))
        candidate.replace(archive)
        checksum_candidate.replace(checksum)
    print(f"{digest}  {archive}")
    for name, version in sorted(versions.items()):
        print(f"{name}=={version}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--helper", type=Path, required=True)
    parser.add_argument("--vendor", type=Path, required=True, help="Approved pip --target tree for Linux x86-64 CPython 3.11")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    build(args.helper, args.vendor, args.output)


if __name__ == "__main__":
    main()
