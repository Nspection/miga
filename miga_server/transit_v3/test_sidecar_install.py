"""Exercise the sidecar release in the disposable Linux guest filesystem."""

import hashlib
import io
import json
from pathlib import Path
import sqlite3
import subprocess
import tarfile


ROOT = Path("/sidecar-test")
ARCHIVE = ROOT / "miga-transit-linux-x86_64.tar.gz"
MANAGER = ROOT / "install-access.sh"
BASE = Path("/usr/local/libexec")
ACTIVE = BASE / "miga-transit"
JOURNAL = BASE / "miga-transit.releases" / "rollback.json"
ACCESS = BASE / "miga-access"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def run(operation, *args, error=None):
    result = subprocess.run(["bash", MANAGER, operation, *args], text=True, capture_output=True)
    assert result.returncode == (0 if error is None else 1), result.stderr
    if error:
        assert error in result.stderr, result.stderr


def amended(name, appended):
    with tarfile.open(ARCHIVE, "r:gz") as source:
        files = {entry.name: source.extractfile(entry).read() for entry in source}
    manifest = json.loads(files["manifest.json"])
    runtime = "miga_transit_runtime.py"
    files[runtime] += appended
    manifest["files"][runtime] = sha(files[runtime])
    files["manifest.json"] = json.dumps(manifest).encode("ascii")
    archive = ROOT / name
    with tarfile.open(archive, "w:gz") as output:
        for path, data in files.items():
            entry = tarfile.TarInfo(path)
            entry.size = len(data)
            output.addfile(entry, io.BytesIO(data))
    return archive, sha(archive.read_bytes())


def main():
    digest = Path(str(ARCHIVE) + ".sha256").read_text().split()[0]
    standard = {p.name: sha(p.read_bytes()) for p in ACCESS.iterdir()}
    assert not ACTIVE.exists()
    run("transit-install", ARCHIVE, "0" * 64, error="transit_archive_checksum_or_size")
    assert not ACTIVE.exists()
    run("transit-install", ARCHIVE, digest)
    assert ACTIVE.is_symlink() and ACTIVE.resolve().name == digest
    old = ACTIVE.resolve()
    run("transit-install", ARCHIVE, digest)
    assert json.loads(JOURNAL.read_text()) == [None, digest]
    print("PASS fresh installation, corrupted SHA rejection and idempotent replay")

    database = Path("/var/lib/miga/clients.sqlite3")
    with sqlite3.connect(database) as db:
        db.executescript("""
            CREATE TABLE access_routes(id TEXT, revoked INTEGER, pending INTEGER);
            CREATE TABLE access_transport_settings(route TEXT, mode TEXT, generation INTEGER);
            CREATE TABLE access_transport_switches(route TEXT, phase TEXT, local_barrier INTEGER, peer_barrier INTEGER);
            INSERT INTO access_routes VALUES('route',0,0);
            INSERT INTO access_transport_settings VALUES('route','miga',0);
        """)
    run("transit-rollback", error="transit_rollback_requires_reconciliation")
    assert ACTIVE.resolve() == old
    with sqlite3.connect(database) as db:
        db.execute("UPDATE access_transport_settings SET mode='tls'")
        db.execute("ALTER TABLE access_routes ADD COLUMN data TEXT")
        db.execute("UPDATE access_routes SET data=?", (json.dumps({"transport_managed": True}),))
    run("transit-rollback", error="transit_rollback_requires_reconciliation")
    assert ACTIVE.resolve() == old
    with sqlite3.connect(database) as db:
        db.execute("UPDATE access_routes SET data='{}'")
    run("transit-rollback")
    assert not ACTIVE.exists()
    print("PASS rollback to absent fenced by manual route, then completed after reconciliation")

    run("transit-install", ARCHIVE, digest)
    broken, broken_sha = amended("broken.tar.gz", b"\nraise ImportError('sidecar_fixture_import')\n")
    run("transit-install", broken, broken_sha, error="sidecar_fixture_import")
    assert ACTIVE.resolve() == old and json.loads(JOURNAL.read_text()) == [None, digest]
    assert not list(JOURNAL.parent.glob(".transit-stage-*"))
    second, second_sha = amended("second.tar.gz", b"\n# second test release\n")
    run("transit-install", second, second_sha)
    assert ACTIVE.resolve().name == second_sha
    run("transit-rollback")
    assert ACTIVE.resolve() == old and not JOURNAL.exists()
    JOURNAL.write_text(json.dumps([digest, second_sha]))
    run("transit-rollback")
    assert ACTIVE.resolve() == old and not JOURNAL.exists()
    assert {p.name: sha(p.read_bytes()) for p in ACCESS.iterdir()} == standard
    print("PASS failed import, atomic replacement, previous release rollback and interrupted activation recovery")
    print("SIDECAR PASS")


if __name__ == "__main__":
    main()
