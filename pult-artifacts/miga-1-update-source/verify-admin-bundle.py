"""Record SHA-256 evidence for an approved Linux admin bundle."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import tarfile


DISTRIBUTION = "miga-server-admin-linux-x86_64-qa.tar.gz"
REQUIRED = {
    "miga_server", "miga-mirror.py", "miga-site.py", "miga_site_page.py",
    "miga-site.service", "miga_manifest_verify.py",
}


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def verify(bundle, elf_sha256):
    with bundle.open("rb") as source:
        bundle_sha256 = hashlib.file_digest(source, "sha256").hexdigest()
    if (bundle.parent / "SHA256SUMS").read_text(encoding="ascii").splitlines() != [
        f"{bundle_sha256}  {DISTRIBUTION}"
    ]:
        raise ValueError("Archive SHA256SUMS mismatch")

    with tarfile.open(bundle, mode="r:gz") as archive:
        files = {}
        for member in archive:
            if not member.isfile() or "/" in member.name or member.name in files:
                raise ValueError(f"Unexpected archive member: {member.name!r}")
            files[member.name] = member

        with archive.extractfile(files.pop("SHA256SUMS")) as manifest:
            entries = {}
            for line in manifest.read().decode("ascii").splitlines():
                match = re.fullmatch(r"([a-f0-9]{64})  ([^/]+)", line)
                if match is None or match[2] in entries:
                    raise ValueError("Malformed or duplicate SHA256SUMS entry")
                entries[match[2]] = match[1]

        if entries.keys() != files.keys() or not REQUIRED.issubset(entries):
            raise ValueError("SHA256SUMS does not cover the required and archived files")
        if entries["miga_server"] != elf_sha256.lower():
            raise ValueError("Bundled ELF does not match the approved release input")

        for name, member in files.items():
            with archive.extractfile(member) as source:
                if sha256(source.read()) != entries[name]:
                    raise ValueError(f"SHA-256 mismatch: {name}")

    return bundle_sha256, entries


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    parser.add_argument("elf_sha256")
    parser.add_argument("build_environment")
    parser.add_argument("report", type=Path)
    args = parser.parse_args()
    bundle_sha, entries = verify(args.bundle, args.elf_sha256)
    report = {
        "linux_elf_sha256": entries["miga_server"],
        "linux_build_environment": args.build_environment,
        "bundle_sha256": bundle_sha,
        "verified_sha256sums": entries,
    }
    args.report.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
