"""Build the deterministic Linux VPN installation asset consumed by Android."""

import argparse
import ast
import gzip
import hashlib
import io
import json
from pathlib import Path
import tarfile
import zipfile

from verify_bundle import verify_elf, verify_archive


ROOT = Path(__file__).resolve().parents[1]
SERVER = ROOT / "miga_server"
DEPENDENCIES = ROOT / "dependencies"
DISTRIBUTION_NAME = "miga-server-linux-x86_64.tar.gz"
SERVER_FILES = (
    "miga_access.py", "miga_awg.py", "miga_transit.py", "miga-awg-net.sh",
    "install-access.sh", "miga-access.service",
    "ADMIN_GRANT_PROTOCOL.md", "ServerVersion.inc", "admin_grants.py",
    "admin_host_ops.py", "admin_https.py", "admin_proof.py", "admin_rpc.py",
    "admin_vpn_ops.py", "install-admin.sh", "install-v2.sh", "install.sh",
    "prepare-dependencies.sh", "update-v2.py", "vpn-update.py", "site-transfer.py",
    # MIGA-1 (D6/D7): the download-site mirror, its page generator and the static HTTPS
    # service unit. miga_manifest_verify.py is the shared stdlib-only verifier.
    "miga-mirror.py", "miga-site.py", "miga_site_page.py", "miga-site.service",
    "miga_portal.py", "miga_runtime.py", "miga_acme.py", "miga_nginx.py", "miga_fastcgi.py",
)
# Files that live outside miga_server/ but must be part of the verified bundle.
EXTRA_FILES = {
    "miga_manifest_verify.py": ROOT / "tools" / "update-manifest" / "python" / "miga_manifest_verify.py",
}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def canonical_text(data):
    return data.decode("utf-8-sig").replace("\r\n", "\n").replace("\r", "\n").encode("utf-8")


def access_source():
    """Bundle the helpers without changing the installed access file inventory."""
    access = canonical_text((SERVER / "miga_access.py").read_bytes()).decode()
    controller = canonical_text((SERVER / "miga_transport.py").read_bytes()).decode().strip()
    state = canonical_text((SERVER / "miga_transport_state.py").read_bytes()).decode()
    state_import = "from miga_transport import MODES\n"
    access_imports = ("from miga_transport import MODES, RouteTransport\n"
                      "from miga_transport_state import TransportConflict, TransportState\n")
    if access.count(access_imports) != 1 or state.count(state_import) != 1:
        raise ValueError("Unexpected access transport imports")
    state = state.replace(state_import, "", 1).strip()
    embedded = f"\n# MIGA access transport contract 2\n{controller}\n\n{state}\n"
    source = access.replace(access_imports, embedded, 1)
    ast.parse(source, filename="miga_access.py", feature_version=(3, 9))
    return source.encode("utf-8")


def access_installer():
    source = canonical_text((SERVER / "install-access.sh").read_bytes()).decode()
    installer = canonical_text((SERVER / "miga_transit_install.py").read_bytes()).decode().rstrip()
    ast.parse(installer, filename="miga_transit_install.py", feature_version=(3, 9))
    invocation = '    python3 -I -B ./miga_transit_install.py "$@"\n'
    boundary = "MIGA_TRANSIT_SIDECAR_INSTALLER"
    if source.count(invocation) != 1 or boundary in installer.splitlines():
        raise ValueError("Unexpected access sidecar installer")
    return source.replace(invocation, f"    python3 -I -B - \"$@\" <<'{boundary}'\n{installer}\n{boundary}\n", 1).encode()


def dependency_license(dependency, member):
    filename = dependency["archive"]
    archive = (DEPENDENCIES / filename).read_bytes()
    if digest(archive) != dependency["sha256"]:
        raise ValueError(f"Dependency archive SHA-256 mismatch: {filename}")
    directory = filename.removesuffix(".tar.gz")
    with tarfile.open(fileobj=io.BytesIO(archive), mode="r:gz") as source:
        with source.extractfile(f"{directory}/{member}") as license_file:
            return canonical_text(license_file.read())


def portal_bundle():
    root = ROOT / "miga_rules"
    output = io.BytesIO()
    with zipfile.ZipFile(output, "w") as archive:
        paths = [root / "public" / name for name in ("index.php", "api.php", "favicon.ico", "style.css")]
        paths.extend(sorted((root / "src").glob("*.php")))
        for path in paths:
            data = path.read_bytes()
            if path.suffix != ".ico":
                data = canonical_text(data)
            entry = zipfile.ZipInfo(path.relative_to(root).as_posix())
            entry.create_system = 3
            archive.writestr(entry, data, compress_type=zipfile.ZIP_DEFLATED)
    return output.getvalue()


def build(server):
    verify_elf(server)
    paths = {name: SERVER / name for name in SERVER_FILES}
    paths.update(EXTRA_FILES)
    paths.update({name: ROOT / "MIGA Agent" / "Administration" / name
                  for name in ("control-ports.py", "server-lifecycle.py")})
    paths["LICENSE.txt"] = ROOT / "LICENSE.txt"
    paths["OpenSSL-LICENSE.txt"] = ROOT / "MigaInstaller.Wix" / "OpenSSL-LICENSE.txt"
    files = {name: canonical_text(path.read_bytes()) for name, path in paths.items()}
    files["miga_access.py"] = access_source()
    files["install-access.sh"] = access_installer()
    manifest = json.loads((DEPENDENCIES / "manifest.json").read_text(encoding="utf-8-sig"))
    files["Noise-C-LICENSE.txt"] = dependency_license(manifest["noise_c"], "COPYING")
    files["libsodium-LICENSE.txt"] = dependency_license(manifest["libsodium"], "LICENSE")
    for name in ("miga-awg20", "miga-awg31"):
        binary = ROOT / "Build" / "awg-linux" / name
        if not binary.is_file():
            raise ValueError("Run python miga_server/build-awg.py before packaging")
        data = binary.read_bytes()
        if data[:7] != b"\x7fELF\x02\x01\x01" or data[18:20] != b"\x3e\x00" or b"/run/miga-awg" not in data or b"MIGA_SLOT_SOCKET" not in data:
            raise ValueError(f"Unexpected MIGA engine {name}")
        files[name] = data
        files[name + "-LICENSE.txt"] = binary.with_name(name + "-LICENSE.txt").read_bytes()
    files["miga_server"] = server
    files["miga_rules.zip"] = portal_bundle()
    files["SHA256SUMS"] = "".join(
        f"{digest(data)}  {name}\n" for name, data in sorted(files.items())
    ).encode("ascii")

    output = io.BytesIO()
    with gzip.GzipFile(fileobj=output, mode="wb", filename="", mtime=0) as compressed:
        with tarfile.open(fileobj=compressed, mode="w", format=tarfile.PAX_FORMAT) as archive:
            for name, data in sorted(files.items()):
                entry = tarfile.TarInfo(name)
                entry.size = len(data)
                entry.mode = 0o755 if name in ("miga_server", "miga-awg20", "miga-awg31") or name.endswith(".sh") else 0o644
                archive.addfile(entry, io.BytesIO(data))
    return output.getvalue()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True, help="Approved Linux x86-64 miga_server ELF")
    parser.add_argument("--server-sha256", required=True, help="Expected SHA-256 of that ELF")
    parser.add_argument("--assets-dir", type=Path, required=True, help="Root passed to -PmigaServerAssets")
    parser.add_argument("--transit-helper", type=Path, help="Optional Linux MIGA 3.0 helper ELF")
    parser.add_argument("--transit-vendor", type=Path, help="Optional CPython 3.11 vendor tree")
    parser.add_argument("--transit-output", type=Path, help="Directory for the detached optional Linux transit asset")
    args = parser.parse_args()
    options = (args.transit_helper, args.transit_vendor, args.transit_output)
    if any(options) and not all(options):
        parser.error("provide --transit-helper, --transit-vendor and --transit-output together")

    server = args.server.read_bytes()
    if digest(server) != args.server_sha256.lower():
        parser.error("Server ELF SHA-256 mismatch")
    if any(not (ROOT / "Build/awg-linux" / (engine + ext)).is_file()
           for engine in ("miga-awg20", "miga-awg31") for ext in ("", "-LICENSE.txt")):
        import subprocess
        import sys
        subprocess.run([sys.executable, str(SERVER / "build-awg.py")], check=True)
    bundle = build(server)
    verify_archive(bundle, digest(bundle), args.server_sha256.lower(), require_access=True)
    output = args.assets_dir / "vpn-server"
    output.mkdir(parents=True, exist_ok=True)
    (output / "server-bundle.dat").write_bytes(bundle)
    checksum = f"{digest(bundle)}  {DISTRIBUTION_NAME}\r\n"
    (output / "SHA256SUMS").write_bytes(checksum.encode("ascii"))
    print(checksum.rstrip())
    if all(options):
        from build_transit_sidecar import build as build_sidecar

        build_sidecar(*options)


if __name__ == "__main__":
    main()
