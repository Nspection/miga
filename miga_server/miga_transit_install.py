"""Install the optional Linux transit release without changing Access files or units."""

import argparse
from contextlib import closing
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import sqlite3
import stat
import subprocess
import sys
import tarfile
import tempfile


ARCHIVE = "miga-transit-linux-x86_64.tar.gz"
MODULES = ("miga_transit_runtime.py", "miga_paths.py", "miga_masque.py", "miga_relay.py",
           "miga_v3_relay.py", "miga_transport.py", "miga_transport_state.py")
HELPER = "miga-transit-v3"
LICENSES = ("LICENSE.txt", "Noise-C-LICENSE.txt", "libsodium-LICENSE.txt")
REQUIRED = {*MODULES, HELPER, *LICENSES}
MAX_ARCHIVE = 32 * 1024 * 1024
MAX_FILES = 4000
MAX_UNPACKED = 96 * 1024 * 1024
HASH = re.compile(r"[0-9a-f]{64}")
KEY = re.compile(r"[a-zA-Z0-9_.+-]+")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def member_name(name):
    parts = name.split("/")
    return (len(parts) > 1 and parts[0] == "vendor" and all(KEY.fullmatch(p) and p not in (".", "..") for p in parts)
            and not parts[-1].endswith((".pyc", ".pth")) and "__pycache__" not in parts and parts[1] != "bin")


def archive_files(path, expected):
    with path.open("rb") as source:
        blob = source.read(MAX_ARCHIVE + 1)
    if len(blob) > MAX_ARCHIVE or not HASH.fullmatch(expected) or sha(blob) != expected:
        raise ValueError("transit_archive_checksum_or_size")
    files = {}
    balance = MAX_UNPACKED
    with tarfile.open(fileobj=io.BytesIO(blob), mode="r:gz") as archive:
        for member in archive:
            if (not member.isfile() or not 0 <= member.size <= balance or len(files) >= MAX_FILES or
                    member.name in files or (member.name not in REQUIRED | {"manifest.json"} and
                                             not member_name(member.name))):
                raise ValueError("transit_archive_entry")
            balance -= member.size
            with archive.extractfile(member) as source:
                files[member.name] = source.read()
    manifest = json.loads(files.pop("manifest.json"))
    if (not isinstance(manifest, dict) or manifest.get("schema") != 1 or manifest.get("abi") != "cp311-linux-x86_64" or
            not isinstance(manifest.get("distributions"), dict) or
            not {"aioquic", "h2"} <= manifest["distributions"].keys() or not all(files.get(name) for name in REQUIRED) or
            manifest.get("files") != {path: sha(data) for path, data in files.items()}):
        raise ValueError("transit_archive_manifest")
    return files


def sync_dir(path):
    descriptor = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


def secure_dir(path):
    info = path.lstat()
    if (not stat.S_ISDIR(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022):
        raise ValueError("transit_unsafe_directory")


def preflight(release, access):
    if sys.version_info[:2] != (3, 11) or os.uname().machine != "x86_64":
        raise ValueError("transit_requires_python311_x86_64")
    subprocess.run([sys.executable, "-I", "-B", "-c", """
import sys
sys.path[:0] = [sys.argv[1], sys.argv[1] + '/vendor', sys.argv[2]]
import miga_transit
import miga_masque
import miga_paths
import miga_transit_runtime
from aioquic.h3.connection import H3Connection
from cryptography.hazmat.primitives.asymmetric import x25519
from h2.connection import H2Connection
""", str(release), str(access)], check=True, timeout=15)
    if subprocess.run([release / HELPER], timeout=5).returncode != 2:
        raise ValueError("transit_helper_not_executable")


def check_downgrade(database):
    if database.is_symlink():
        raise ValueError("transit_unsafe_database")
    if not database.exists():
        return
    with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
        if not db.execute("SELECT 1 FROM sqlite_master WHERE name='access_transport_settings'").fetchone():
            return
        if any(row[1] == "data" for row in db.execute("PRAGMA table_info(access_routes)")):
            for (raw,) in db.execute("SELECT data FROM access_routes WHERE revoked=0 OR pending<>0"):
                data = json.loads(raw)
                if data.get("transport_managed") or data.get("transport_upgrade", {}).get("phase") in (
                        "prepared", "decided", "commit_observed", "applied"):
                    raise ValueError("transit_rollback_requires_reconciliation")
        if db.execute("""
            SELECT 1 FROM access_routes r LEFT JOIN access_transport_settings s ON s.route=r.id
            WHERE (r.revoked=0 OR r.pending<>0) AND (
                s.mode NOT IN ('auto','tls') OR s.generation>0 OR EXISTS (
                    SELECT 1 FROM access_transport_switches o WHERE o.route=r.id AND (
                        o.phase IN ('prepared','barrier','committed') OR
                        (o.phase='cancelled' AND (o.local_barrier<>0 OR o.peer_barrier<>0)))))
            LIMIT 1
        """).fetchone():
            raise ValueError("transit_rollback_requires_reconciliation")


class Installation:
    def __init__(self, base, database):
        self.base = base
        self.database = database
        self.active = base / "miga-transit"
        self.releases = base / "miga-transit.releases"
        self.journal = self.releases / "rollback.json"

    def current(self):
        if not self.active.is_symlink():
            if self.active.exists():
                raise ValueError("transit_path_conflict")
            return None
        target = PurePosixPath(os.readlink(self.active))
        if len(target.parts) != 2 or target.parts[0] != self.releases.name or not HASH.fullmatch(target.parts[1]):
            raise ValueError("transit_unmanaged_symlink")
        secure_dir(self.releases / target.parts[1])
        return target.parts[1]

    def activate(self, version):
        if version is None:
            self.active.unlink()
        else:
            secure_dir(self.releases / version)
            with tempfile.TemporaryDirectory(prefix=".transit-link-", dir=self.base) as scratch:
                link = Path(scratch) / "current"
                link.symlink_to(f"{self.releases.name}/{version}")
                os.replace(link, self.active)
        sync_dir(self.base)

    def save_journal(self, current, next_version):
        with tempfile.NamedTemporaryFile(mode="w", dir=self.releases, delete=False) as record:
            temp = Path(record.name)
            try:
                json.dump([current, next_version], record)
                record.flush()
                os.fsync(record.fileno())
                os.replace(temp, self.journal)
            finally:
                temp.unlink(missing_ok=True)
        sync_dir(self.releases)

    def install(self, source, version):
        old = self.current()
        release = self.releases / version
        files = archive_files(source, version)
        if release.exists() or release.is_symlink():
            secure_dir(release)
            actual = {p.relative_to(release).as_posix(): p for p in release.rglob("*") if not p.is_dir() or p.is_symlink()}
            if actual.keys() != files.keys() or any(actual[name].is_symlink() or actual[name].read_bytes() != data
                                                     for name, data in files.items()):
                raise ValueError("transit_release_conflict")
            if old != version:
                preflight(release, self.base / "miga-access")
        else:
            stage = Path(tempfile.mkdtemp(prefix=".transit-stage-", dir=self.releases))
            try:
                for name, data in files.items():
                    output = stage / name
                    output.parent.mkdir(parents=True, exist_ok=True)
                    with output.open("xb") as member:
                        os.fchmod(member.fileno(), 0o700 if name == HELPER else 0o600)
                        member.write(data)
                        member.flush()
                        os.fsync(member.fileno())
                preflight(stage, self.base / "miga-access")
                for directory, _, _ in os.walk(stage, topdown=False):
                    sync_dir(directory)
                stage.rename(release)
                sync_dir(self.releases)
            finally:
                if stage.exists():
                    shutil.rmtree(stage)
        if old != version:
            self.save_journal(old, version)
            self.activate(version)
        print(f"transit_current {version}")

    def rollback(self):
        current = self.current()
        if self.journal.is_symlink():
            raise ValueError("transit_unsafe_journal")
        if not self.journal.exists():
            return
        previous, new = json.loads(self.journal.read_text(encoding="ascii"))
        if (previous is not None and not HASH.fullmatch(previous) or not HASH.fullmatch(new) or
                current not in (previous, new)):
            raise ValueError("transit_rollback_journal_conflict")
        if current == new:
            if previous is None:
                check_downgrade(self.database)
            self.activate(previous)
        self.journal.unlink()
        sync_dir(self.releases)
        print(f"transit_current {previous or 'absent'}")


def main():
    import fcntl

    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    install = commands.add_parser("install")
    install.add_argument("archive", type=Path)
    install.add_argument("sha256")
    commands.add_parser("rollback")
    args = parser.parse_args()
    if os.geteuid() != 0:
        parser.error("root required")
    os.umask(0o077)
    base = Path("/usr/local/libexec")
    secure_dir(base)
    transaction = Installation(base, Path("/var/lib/miga/clients.sqlite3"))
    transaction.releases.mkdir(exist_ok=True)
    secure_dir(transaction.releases)
    lock = os.open(transaction.releases / ".lock", os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    try:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if args.command == "install":
            transaction.install(args.archive, args.sha256)
        else:
            transaction.rollback()
    except (OSError, ValueError, KeyError, sqlite3.Error, tarfile.TarError, subprocess.SubprocessError) as exc:
        parser.exit(1, f"{exc}\n")
    finally:
        os.close(lock)


if __name__ == "__main__":
    main()
