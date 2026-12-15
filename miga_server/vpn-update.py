"""Authenticated update jobs. The transport supplies the actor, never a package URL or key."""
from contextlib import closing
import fcntl
import hashlib
import io
import json
import os
from pathlib import Path
import re
import runpy
import sqlite3
import subprocess
import sys
import tarfile
import tempfile
import time
from types import SimpleNamespace
import zipfile

STATE = Path("/var/lib/miga")
JOBS = STATE / "vpn-updates"
MIRROR = Path("/usr/local/lib/miga-mirror/current/miga-mirror.py")
HELPER = "/usr/local/libexec/miga-vpn-update.py"
BINARY = Path("/usr/local/miga_server")
CONFIG = Path("/etc/miga/config.json")
LOCK = "/run/miga-vpn-update.lock"
MAX_BUNDLE = 16_000_000


def require(ok, code="invalid_request"):
    if not ok:
        raise ValueError(code)


def version(text):
    require(isinstance(text, str) and re.fullmatch(r"[0-9]{1,8}(?:\.[0-9]{1,8}){2,3}", text), "invalid_version")
    numbers = tuple(map(int, text.split(".")))
    return numbers + (0,) * (4 - len(numbers))


def module_revision(path):
    match = re.search(r'^MODULE_REVISION = "([0-9.]+)"', path.read_text("utf8"), re.M)
    require(match, "invalid_version")
    return match[1]


def authorize(actor):
    with closing(sqlite3.connect((STATE / "clients.sqlite3").as_uri() + "?mode=ro", uri=True, timeout=1)) as db:
        require(db.execute("SELECT 1 FROM clients WHERE id=? AND role='admin' AND revoked=0 "
                           "AND (expires_at=0 OR expires_at>?)", (bytes.fromhex(actor), int(time.time()))).fetchone(),
                "permission_denied")


def save(name, value):
    temporary = JOBS / ("." + name.removesuffix(".json") + ".tmp")
    fd = os.open(temporary, os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW | os.O_WRONLY, 0o600)
    with os.fdopen(fd, "w") as output:
        json.dump(value, output)
        output.flush()
        os.fsync(fd)
    os.replace(temporary, JOBS / name)
    directory = os.open(JOBS, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(directory)
    finally:
        os.close(directory)


def unpack(apk, expected, destination):
    with zipfile.ZipFile(apk) as package:
        entries = [entry for entry in package.infolist() if entry.filename == "assets/vpn-server/server-bundle.dat"]
        require(len(entries) == 1 and 0 < entries[0].file_size <= MAX_BUNDLE, "invalid_bundle")
        blob = package.read(entries[0])
    require(hashlib.sha256(blob).hexdigest() == expected, "bundle_mismatch")
    remaining = 64_000_000
    with tarfile.open(fileobj=io.BytesIO(blob), mode="r:gz") as archive:
        for entry in archive:
            require(entry.isfile() and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]*", entry.name)
                    and 0 <= entry.size <= remaining, "invalid_bundle")
            remaining -= entry.size
            path = destination / entry.name
            with path.open("xb") as output:
                output.write(archive.extractfile(entry).read())
    (destination / "miga_server").chmod(0o700)


def download(mirror, staging, job):
    channel = job["channel"]
    manifest, _, base, assets = mirror.github_release(channel, None, mirror.RELEASE_KEYS, staging)
    name = Path(manifest["android_path"]).name
    require(name in assets and mirror.NAME.fullmatch(name) and manifest["channel"] == channel, "invalid_manifest")
    sequence = JOBS / ("sequence-" + channel)
    require(not sequence.exists() or manifest["sequence"] >= int(sequence.read_text()), "rollback")
    apk = staging / "release.apk"
    mirror.github_fetch(base + name, apk, mirror.MAX_ARTIFACT_BYTES)
    mirror.verify_artifact(apk, manifest["android_size"], manifest["android_sha256"])
    package = staging / "package"
    package.mkdir()
    unpack(apk, job["sha256"], package)
    return package, sequence.name, manifest["sequence"]


def read_version(binary):
    result = subprocess.run([str(binary), "--version"], check=True, timeout=10, stdout=subprocess.PIPE, text=True)
    return result.stdout.strip()


def install(package, job, sequence, number):
    declared = json.loads((package / "ServerVersion.inc").read_text())
    current = read_version(BINARY)
    require(version(declared) >= version(current), "rollback")
    require(read_version(package / "miga_server") == declared, "invalid_version")
    installed = module_revision(MIRROR)
    candidate = module_revision(package / "miga-mirror.py")
    require(version(candidate) >= version(installed), "rollback")
    if job["target"] == "site":
        require(version(candidate) > version(installed), "site_not_newer")
        command = ["/bin/bash", "install-admin.sh", "--mirror-only", installed]
    else:
        host = json.loads(CONFIG.read_text())["host"]
        require(isinstance(host, str) and host and not host.startswith("-"), "invalid_host")
        command = ["/bin/bash", "install.sh", "--update", host]
    authorize(job["actor"])
    save(sequence, number)
    subprocess.run(command, cwd=package, check=True, timeout=600, stdin=subprocess.DEVNULL,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if job["target"] == "site":
        require(module_revision(MIRROR) == candidate, "verification_failed")
        return candidate
    require(read_version(BINARY) == declared and BINARY.read_bytes() == (package / "miga_server").read_bytes(),
            "verification_failed")
    return declared


def execute(name, job):
    job.update(state="running")
    save(name, job)
    try:
        mirror = SimpleNamespace(**runpy.run_path(str(MIRROR)))
        with tempfile.TemporaryDirectory(prefix="miga-update-", dir="/var/tmp") as folder:
            package, sequence, number = download(mirror, Path(folder), job)
            result = install(package, job, sequence, number)
        job.update(state="succeeded", version=result)
    except Exception as error:
        reason = str(error)
        safe = {"invalid_version", "invalid_bundle", "bundle_mismatch", "invalid_manifest", "rollback",
                "permission_denied", "site_not_newer", "verification_failed"}
        job.update(state="failed", error=reason if reason in safe else "update_failed")
    save(name, job)


def response(job):
    return {key: job[key] for key in ("state", "error", "version") if key in job}


def request(mode, actor, job_id, *options):
    require(mode in ("update", "update_status", "worker") and re.fullmatch("[a-f0-9]{32}", actor)
            and re.fullmatch("[a-f0-9]{32}", job_id))
    authorize(actor)
    JOBS.mkdir(mode=0o700, exist_ok=True)
    require(not JOBS.is_symlink() and JOBS.stat().st_uid == os.geteuid() and not JOBS.stat().st_mode & 0o077)
    name = job_id + ".json"
    path = JOBS / name
    if mode == "update_status":
        if not path.exists():
            return {"state": "unknown"}
        job = json.loads(path.read_text())
        require(job["actor"] == actor, "permission_denied")
        if job["state"] in ("accepted", "running") and time.time() - job["created"] > 1000:
            return {"state": "unknown"}
        return response(job)
    with os.fdopen(os.open(LOCK, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600), "r+") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX if mode == "worker" else fcntl.LOCK_EX | fcntl.LOCK_NB)
        if mode == "worker":
            job = json.loads(path.read_text())
            require(job["actor"] == actor and job["state"] == "accepted")
            execute(name, job)
            return response(job)
        require(len(options) == 3 and options[0] in ("qa", "stable") and re.fullmatch("[a-f0-9]{64}", options[1])
                and options[2] in ("site", "vpn"))
        fields = dict(actor=actor, channel=options[0], sha256=options[1], target=options[2])
        if path.exists():
            job = json.loads(path.read_text())
            require(all(job.get(k) == v for k, v in fields.items()), "request_conflict")
            return response(job)
        job = dict(fields, created=time.time(), state="accepted")
        save(name, job)
        try:
            subprocess.run(["/usr/bin/systemd-run", "--quiet", "--collect", "--unit=miga-vpn-update",
                            "--property=RuntimeMaxSec=950", "--property=UMask=0077",
                            "/usr/bin/python3", "-I", "-B", HELPER, "worker", actor, job_id],
                           check=True, timeout=2, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except subprocess.CalledProcessError:
            job.update(state="failed", error="busy")
            save(name, job)
        return response(job)


if __name__ == "__main__":
    os.umask(0o077)
    try:
        require(os.geteuid() == 0)
        result = request(*sys.argv[1:])
    except BlockingIOError:
        result = {"state": "failed", "error": "busy"}
    except Exception as failure:
        code = str(failure)
        result = {"state": "unknown", "error": code if code in ("permission_denied", "request_conflict") else "update_unavailable"}
    print(json.dumps(result))
