"""Private Docker runtime for portal installations without suitable native packages."""
import hashlib
import os
import re
import secrets
import shutil
import tempfile
import time

# Official multi-platform manifests. Compile PDO from the exact matching PHP source
# shipped in the image, without a build context, registry writes or package mirrors.
PHP = "php:8.4-fpm-bookworm@sha256:54ce0ded7582385bf6b522aff920d2eff5ec60da9476d8c52ce6aa69c9c5c7cb"
DB = "mariadb:11.8@sha256:f9c8e1499321d4fef75cd16828bfa6e64a108710ab50c27a27e27812f22afc24"
DOCKER = ("/usr/bin/docker", "--host=unix:///var/run/docker.sock")
CURRENT = "/var/lib/miga-rules/current"
SOCKET = "/run/mysqld"
FPM = "/run/miga-rules"
ADMIN = 'export MYSQL_PWD="$(cat /run/miga-password)"; exec "$@"'
INI = ("-d", "extension=/opt/pdo_mysql.so", "-d", "pdo_mysql.default_socket=/run/mysqld/mysqld.sock")


def account(name):
    import pwd
    user = pwd.getpwnam(name)
    return str(user.pw_uid), str(user.pw_gid)


def mount(source, target, writable=False):
    return "--mount", "type=bind,src=%s,dst=%s%s" % (source, target, "" if writable else ",readonly")


def docker_preflight(run, errors, packages, candidate):
    if "docker_unavailable" in errors or "docker.io" in packages:
        return
    if not shutil.which(DOCKER[0]):
        if candidate("docker.io") >= (20, 10):
            packages.append("docker.io")
        else:
            errors.append("docker_unavailable")
    elif run(*DOCKER, "info", "--format", "{{.OSType}}", optional=True) != "linux":
        errors.append("docker_unavailable")


class Runtime:
    def __init__(self, base, run, error):
        self.root = base / "docker"
        self.password = self.root / "password"
        self.extension = self.root / ("pdo_mysql-" + PHP.split(":")[-1] + ".so")
        self.release = base / "current"
        self.run = run
        self.error = error

    def selected(self):
        return os.path.lexists(self.root)

    def preflight(self, checks, errors, packages, candidate):
        checks.update(runtime="docker", php="PHP 8.4.28 FPM PDO MySQL session", database="MariaDB 11.8.10")
        if self.selected() and (self.root.is_symlink() or not self.root.is_dir()):
            errors.append("docker_runtime_invalid")
        docker_preflight(self.run, errors, packages, candidate)

    def prepare(self):
        if self.root.is_symlink():
            raise self.error("docker_runtime_invalid")
        self.root.mkdir(mode=0o700, exist_ok=True)
        self.root.chmod(0o700)
        for name in ("data", "socket"):
            path = self.root / name
            if path.is_symlink():
                raise self.error("docker_runtime_invalid")
            path.mkdir(exist_ok=True)
        # The parent is root-only on the host. MariaDB drops to mysql during init.
        (self.root / "socket").chmod(0o755)
        if self.password.is_symlink() or self.extension.is_symlink():
            raise self.error("docker_runtime_invalid")
        if not self.password.exists():
            if self.release.is_symlink() or any((self.root / "data").iterdir()):
                raise self.error("docker_runtime_invalid")
            with tempfile.TemporaryDirectory(dir=self.root) as staging:
                key = os.path.join(staging, "password")
                with open(key, "x") as stream:
                    stream.write(secrets.token_hex(32))
                os.chmod(key, 0o444)
                os.replace(key, self.password)
        self._name()
        for image in (PHP, DB):
            if self.run(*DOCKER, "image", "inspect", image, "--format", "{{.Id}}", optional=True) is None:
                self.run(*DOCKER, "pull", image, timeout=600)
        if not self.extension.is_file():
            with tempfile.TemporaryDirectory(dir=self.root) as build:
                self.run(*DOCKER, "run", "--rm", "--network=none", *mount(build, "/output", True),
                         PHP, "sh", "-ec", 'docker-php-ext-install pdo_mysql; '
                         'cp "$(php-config --extension-dir)/pdo_mysql.so" /output/module.so', timeout=300)
                os.replace(os.path.join(build, "module.so"), self.extension)
        self.start()

    def _name(self):
        if self.password.is_symlink() or not self.password.is_file():
            raise self.error("docker_runtime_invalid")
        key = self.password.read_bytes()
        if not re.fullmatch(b"[a-f0-9]{64}", key):
            raise self.error("docker_runtime_invalid")
        return "miga-db-" + hashlib.sha256(key).hexdigest()[:24]

    def _state(self):
        name = self._name()
        state = self.run(*DOCKER, "container", "inspect", "--format",
                         '{{index .Config.Labels "miga.runtime"}} {{.State.Running}} {{.Id}}', name, optional=True)
        if state is None:
            return None, False
        match = re.fullmatch(re.escape(name) + r" (true|false) ([0-9a-f]{64})", state)
        if not match:
            raise self.error("docker_runtime_invalid")
        return match[2], match[1] == "true"

    def start(self):
        container, running = self._state()
        if not container:
            name = self._name()
            self.run(*DOCKER, "run", "-d", "--name", name, "--label", "miga.runtime=" + name,
                     "--network=none", "--restart=unless-stopped", "--stop-timeout=60",
                     *mount(self.root / "data", "/var/lib/mysql", True),
                     *mount(self.root / "socket", SOCKET, True),
                     *mount(self.password, "/run/miga-password"),
                     "-e", "MARIADB_ROOT_PASSWORD_FILE=/run/miga-password", "-e", "MARIADB_ROOT_HOST=localhost",
                     DB, "--skip-networking", "--socket=/run/mysqld/mysqld.sock")
        elif not running:
            self.run(*DOCKER, "start", container)
        # The entrypoint briefly starts a temporary server while creating accounts.
        for _ in range(90):
            version = self.run(*DOCKER, "exec", self._name(), "sh", "-ec",
                               'test "$(cat /proc/1/comm)" = mariadbd; ' + ADMIN, "miga",
                               "mariadb", "--protocol=socket", "-uroot", "-NBe", "SELECT VERSION()", optional=True)
            if version and version.startswith("11.8.") and "MariaDB" in version:
                return
            time.sleep(1)
        raise self.error("docker_database_unavailable")

    def stop(self):
        if not self.password.exists():
            if self.release.is_symlink() and self.selected():
                raise self.error("docker_runtime_invalid")
            return
        container, running = self._state()
        if running:
            self.run(*DOCKER, "stop", container, timeout=90)
        if container:
            self.run(*DOCKER, "rm", container)
        else:
            # Never move a live data directory if the daemon is unavailable.
            if self.run(*DOCKER, "ps", "-aq", "--filter", "name=^/" + self._name() + "$"):
                raise self.error("docker_runtime_invalid")

    def sql(self, statement):
        self.run(*DOCKER, "exec", "-i", self._name(), "sh", "-ec", ADMIN, "miga",
                 "mariadb", "--protocol=socket", "-uroot", data=statement + ";\n")

    def restore(self, name, sql_text):
        self.run(*DOCKER, "exec", "-i", self._name(), "sh", "-ec", ADMIN, "miga",
                 "mariadb", "--protocol=socket", "-uroot", name, data=sql_text, timeout=300)

    def dump(self, name, dump):
        _, running = self._state()
        try:
            self.start()
            self.run(*DOCKER, "exec", self._name(), "sh", "-ec", ADMIN, "miga", "mariadb-dump",
                     "--protocol=socket", "-uroot", "--single-transaction", "--no-tablespaces", "--hex-blob",
                     name, output=dump, timeout=300)
            if not dump.tell():
                raise self.error("database_backup_failed")
        finally:
            if not running:
                self.stop()

    def _php_mounts(self, directory):
        return (*mount(directory or self.release, CURRENT, directory is not None),
                *mount(self.root / "socket", SOCKET), *mount(self.extension, "/opt/pdo_mysql.so"))

    def php(self, code, data, directory=None):
        user = "0:0" if directory is not None else ":".join(account("miga-rules"))
        return self.run(*DOCKER, "run", "--rm", "-i", "--network=none", "--user", user,
                        *self._php_mounts(directory), "--workdir", CURRENT, PHP, "php", *INI, "-r", code, data=data)

    def fpm_conf(self, template):
        uid, gid = account("miga-rules")
        site, _ = account("miga-site")
        return (template.replace("user = miga-rules", "user = " + uid)
                .replace("group = miga-rules", "group = " + gid)
                .replace("listen.owner = miga-site", "listen.owner = " + site))

    def unit(self):
        # Keep outbound SMTP available. FPM only listens on a Unix socket.
        command = (*DOCKER, "run", "--rm", "--read-only", "--tmpfs", "/tmp:mode=1777",
                   *self._php_mounts(None), *mount(FPM, FPM, True),
                   PHP, "php-fpm", *INI, "-F", "-y", CURRENT + "/php-fpm.conf")
        return """[Unit]
Description=MIGA Rules PHP (Docker)
Requires=docker.service
After=docker.service
PartOf=docker.service
[Service]
RuntimeDirectory=miga-rules
ExecStart=%s
Restart=always
RestartSec=2
[Install]
WantedBy=multi-user.target
""" % " ".join(command)
