package org.miga.android

import android.content.Context
import com.jcraft.jsch.ChannelExec
import com.jcraft.jsch.HostKey
import com.jcraft.jsch.HostKeyRepository
import com.jcraft.jsch.Session
import com.jcraft.jsch.JSch
import com.jcraft.jsch.UserInfo
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.security.MessageDigest
import java.util.Base64
import java.util.UUID

// The lifecycle runner embeds another script. Repeating it in the two shell branches can exceed MAX_ARG_STRLEN.
internal fun sshPythonDispatch(script: String, probeRights: Boolean, stdin: ByteArray?,
                              scriptOnStdin: Boolean): Pair<String, ByteArray?> {
    require(!scriptOnStdin || stdin == null) { "Стандартный ввод уже занят данными операции" }
    val invoke = if (scriptOnStdin) "python3 -" else "python3 -c '" + script.replace("'", "'\"'\"'") + "'"
    val unprivileged = if (probeRights) {
        "if ! command -v sudo >/dev/null || ! sudo -n -l -- $invoke >/dev/null 2>&1; then echo '{\"state\":\"denied\"}'; else sudo -n $invoke; fi"
    } else "sudo -n $invoke"
    val command = "if [ \"\$(id -u)\" = 0 ]; then $invoke; else $unprivileged; fi"
    return command to if (scriptOnStdin) script.encodeToByteArray() else stdin
}

private val adminCommands = mapOf(
    "access" to setOf("inspect", "preflight", "dependencies", "receipt", "confirm", "ports", "check_ports", "set_ports", "create", "reserve", "commit", "list", "devices", "status", "router_status", "router", "reissue",
        "revoke_device", "update", "revoke", "cancel", "delete", "delete_status", "transport_capabilities", "transport_v2"),
    "client" to setOf("capabilities", "list", "add", "update", "disconnect", "revoke", "delete", "delete_status"),
    "session" to setOf("list", "disconnect"),
    "server" to setOf("status", "version", "network", "time", "sync_time", "pause", "start"),
    "settings" to setOf("get", "set"),
    "udp_probe" to setOf("prepare"),
    "control_ports" to setOf("get", "check", "begin", "status", "package"),
)
private val adminOptions = mapOf(
    "id" to "--id", "after" to "--after", "name" to "--name", "limit" to "--limit", "role" to "--role",
    "expires_at" to "--expires-at", "revision" to "--revision", "dns_server" to "--dns-server", "log_level" to "--log-level",
    "max_sessions" to "--max-sessions", "first_port" to "--first-port", "last_port" to "--last-port",
)

internal fun adminCliArguments(id: UUID, command: JSONObject): List<String> {
    val scope = command.optString("scope", "client")
    val operation = command.getString("operation")
    require(adminCommands[scope]?.contains(operation) == true)
    return buildList {
        add(scope)
        add(operation)
        if (scope == "client" && operation == "list") add("--page")
        add("--json")
        // Linux 1.3.0.8 accepts request IDs only for client add. The probe is read-only.
        if (scope != "client" || operation != "capabilities") {
            add("--request-id")
            add(id.toString().replace("-", ""))
        }
        command.keys().asSequence().sorted().forEach { key ->
            if (scope == "access" && key == "params") return@forEach
            if (key == "one_time") {
                require(scope == "client" && operation == "add" && command.getString("role") == "admin" && command.get(key) == true)
                add("--one-time")
            } else if (key != "scope" && key != "operation") {
                add(adminOptions.getValue(key))
                val value = command.get(key)
                require(value is String || value is Int || value is Long)
                add(value.toString())
            }
        }
    }
}

internal fun adminCliDispatch(id: UUID, command: JSONObject): Pair<List<String>, ByteArray?> {
    val arguments = adminCliArguments(id, command)
    val params = if (command.optString("scope") == "access")
        (command.getJSONObject("params").toString() + "\n").encodeToByteArray() else null
    return arguments to params
}

internal fun outgoingInterfaces(names: List<String>) = names.filter {
    it != "lo" && !it.startsWith("tun") && it.matches(Regex("[A-Za-z0-9_.:-]{1,15}"))
}.distinct().sorted()

internal fun installInterface(value: String, choices: List<String>): String {
    require(value.isEmpty() || value in outgoingInterfaces(choices)) { "Обновите список интерфейсов VPS" }
    return value
}

internal fun postUploadVersionCheck(updateFrom: String?): String {
    if (updateFrom == null) return ""
    require(serviceVersionParts(updateFrom) != null)
    return """
        current = subprocess.check_output(["/usr/local/miga_server", "--version"], text=True, timeout=15).strip()
        if current != "$updateFrom": raise ValueError("service_version_changed")
    """.trimIndent() + "\n"
}

internal object VpsAccess {
    class UnknownHostKey(val fingerprint: String) : IllegalStateException()
    class HostKeyChanged(val fingerprint: String) : IllegalStateException("Отпечаток SSH-хоста не совпал")
    class AuthenticationRejected : IllegalStateException("Сервер отклонил вход по паролю")

    fun confirmed(context: Context): Set<VpnIdentity> {
        val rows = JSONArray(VpsDirectoryStore(context).read()?.get("servers") as? String ?: "[]")
        return (0 until rows.length()).mapNotNull { index ->
            val row = rows.getJSONObject(index)
            if (row.optBoolean("verified", true) && row.optString("pin").isNotBlank() &&
                row.has("vpnHost") && row.has("vpnKey")) VpnIdentity(row.getString("vpnHost"), row.getString("vpnKey")) else null
        }.toSet()
    }

    private val readIdentity = """
        import base64, json, os, stat
        if os.geteuid() != 0: raise ValueError()
        with open("/etc/miga/config.json") as f: config = json.load(f)
        path = os.path.join(config.get("state_directory", "/var/lib/miga"), "identity")
        with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW), "rb") as f:
            st = os.fstat(f.fileno())
            if not stat.S_ISREG(st.st_mode) or st.st_uid != 0 or st.st_mode & 0o077 or st.st_size != 96: raise ValueError()
            f.seek(32)
            public = base64.urlsafe_b64encode(f.read(32)).decode().rstrip("=")
        print(json.dumps(dict(host=config["host"], public=public)))
    """.trimIndent()

    class Connection internal constructor(private val session: Session, val identity: VpnIdentity?, val ready: Boolean, val status: String,
                                          val serviceActive: Boolean? = null,
                                          val interfaces: List<String> = emptyList(),
                                          val outgoing: String? = null,
                                          val serviceVersion: String? = null,
                                          val supportsBundle: Boolean = false) : SiteConnection {
        val connected get() = session.isConnected
        val handlingCommand get() = synchronized(commands) { commands.containsKey(session) }
        fun close() = session.disconnect()

        suspend fun verifiedIdentity(): VpnIdentity = withContext(Dispatchers.IO) {
            val reply = execute(session, readIdentity)
            val address = SessionValidator.endpoint(reply.getString("host"), "1024", "1024").first
            val public = reply.getString("public")
            require(public.matches(Regex("[A-Za-z0-9_-]{43}")))
            VpnIdentity(address, public)
        }

        suspend fun responds(): Boolean = withContext(Dispatchers.IO) {
            try { execute(session, "print('{}')", timeoutMillis = 3000); true }
            catch (e: kotlinx.coroutines.CancellationException) { throw e }
            catch (_: Exception) { false }
        }

        suspend fun refreshService(): Connection = inspectService(session)

        private fun requireIdentity(expected: VpnIdentity): String {
            check(connected)
            val arguments = encodedArguments(listOf(expected.host, expected.publicKey))
            return readIdentity.substringBefore("print(json.dumps") + """
                import subprocess, sys
                expected = json.loads(base64.b64decode("$arguments"))
                if [config["host"], public] != expected:
                    print(json.dumps(dict(error="identity_changed")))
                    sys.exit(0)
            """.trimIndent() + "\n"
        }

        suspend fun admin(expected: VpnIdentity, id: UUID, command: JSONObject,
                          isCurrent: () -> Boolean): JSONObject = withContext(Dispatchers.IO) {
            requireAdministrationRoute(isCurrent)
            if (!connected) throw AdministrationPreflightError("admin_connection_unavailable")
            if (identity != null && identity != expected) throw AdministrationPreflightError("identity_changed")
            val (argv, params) = adminCliDispatch(id, command)
            val arguments = encodedArguments(argv)
            val input = if (params != null) "input=__import__('sys').stdin.buffer.read()," else ""
            val script = requireIdentity(expected) + """
                if subprocess.run(["/usr/bin/systemctl", "is-active", "--quiet", "miga_server.service"]).returncode != 0:
                    print(json.dumps(dict(preflight="server_not_running")))
                else:
                    socket = os.path.join(config.get("state_directory", "/var/lib/miga"), "admin.sock")
                    if not os.path.exists(socket) or not stat.S_ISSOCK(os.lstat(socket).st_mode):
                        print(json.dumps(dict(preflight="admin_socket_unavailable")))
                    else:
                        result = subprocess.run(["/usr/local/miga_server"] + json.loads(base64.b64decode("$arguments")),
                                                $input stdout=subprocess.PIPE)
                        try:
                            print(json.dumps(dict(result=json.loads(result.stdout))))
                        except ValueError:
                            print(json.dumps(dict(error="admin_response_unavailable")))
            """.trimIndent()
            val answer = execute(session, script, probeRights = true, timeoutMillis = 35000, maxReplyBytes = 128 * 1024, stdin = params) {
                requireAdministrationRoute(isCurrent)
            }
            answer.optJSONObject("result")?.let { return@withContext it }
            if (answer.optString("state") == "denied") throw AdministrationPreflightError("permission_denied")
            if (answer.optString("error") == "identity_changed") throw AdministrationPreflightError("identity_changed")
            answer.optString("preflight").takeIf { it.isNotEmpty() }?.let { throw AdministrationPreflightError(it) }
            throw AdministrationError("admin_response_unavailable")
        }

        suspend fun legacySettings(expected: VpnIdentity, changes: JSONObject?, isCurrent: () -> Boolean): JSONObject =
            withContext(Dispatchers.IO) {
                val arguments = encodedArguments(listOf(changes?.toString().orEmpty()))
                val reply = execute(session, """
                    import fcntl, os
                    lock = os.open('/run/miga-update.lock', os.O_WRONLY | os.O_CREAT | os.O_NOFOLLOW, 0o600)
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                """.trimIndent() + "\n" + requireIdentity(expected) + """
                    import hashlib, ipaddress, tempfile
                    path = '/etc/miga/config.json'
                    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW), 'rb') as source:
                        info = os.fstat(source.fileno())
                        if not stat.S_ISREG(info.st_mode) or info.st_uid != 0: raise ValueError()
                        raw = source.read()
                    data = json.loads(raw)
                    if data != config or data.get('protocol') != 2: raise ValueError()
                    params = json.loads(base64.b64decode('$arguments'))[0]
                    revision = hashlib.sha256(raw).hexdigest()
                    if params:
                        params = json.loads(params)
                        if params['baseline'] != revision:
                            print(json.dumps(dict(error='revision_conflict')))
                            sys.exit(0)
                        if os.path.lexists('/etc/miga/.miga-control-ports.journal'):
                            print(json.dumps(dict(error='control_port_recovery_required')))
                            sys.exit(0)
                        if 'dns_server' in params:
                            dns = params['dns_server']
                            data['dns_server'] = str(ipaddress.IPv4Address(dns)) if dns else ''
                        if 'log_level' in params:
                            if params['log_level'] not in ('none', 'error', 'warning', 'info', 'debug'): raise ValueError()
                            data['log_level'] = params['log_level']
                        fd, tmp = tempfile.mkstemp(prefix='config.json.', dir='/etc/miga')
                        try:
                            raw = json.dumps(data, ensure_ascii=False).encode('utf-8')
                            with os.fdopen(fd, 'wb') as output:
                                os.fchown(output.fileno(), info.st_uid, info.st_gid)
                                os.fchmod(output.fileno(), stat.S_IMODE(info.st_mode))
                                output.write(raw)
                                output.flush()
                                os.fsync(output.fileno())
                            os.replace(tmp, path)
                        finally:
                            if os.path.exists(tmp): os.unlink(tmp)
                        if subprocess.run(['/usr/bin/systemctl', 'restart', 'miga_server.service']).returncode != 0:
                            print(json.dumps(dict(error='operation_outcome_unknown')))
                            sys.exit(0)
                        revision = hashlib.sha256(raw).hexdigest()
                    print(json.dumps(dict(dns_server=data.get('dns_server', ''), log_level=data.get('log_level', 'none'),
                                          legacy_baseline=revision)))
                """.trimIndent(), probeRights = true, timeoutMillis = 60000) { requireAdministrationRoute(isCurrent) }
                if (reply.optString("state") == "denied") throw AdministrationPreflightError("permission_denied")
                reply.optString("error").takeIf { it.isNotEmpty() }?.let { throw AdministrationError(it) }
                reply
            }

        private fun siteCommand(expected: VpnIdentity, args: List<String>): String {
            check(connected && identity == expected)
            val arguments = encodedArguments(args)
            return requireIdentity(expected) + """
                tool = "/usr/local/lib/miga-mirror/current/miga-mirror.py"
                if not os.path.isfile(tool):
                    tool = "/usr/local/lib/miga-admin/current/miga-mirror.py"
                if not os.path.isfile(tool):
                    print(json.dumps(dict(ok=False, error="missing_tool")))
                    sys.exit(0)
                result = subprocess.run(["/usr/bin/python3", tool] + json.loads(base64.b64decode("$arguments")),
                                        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
                response = json.loads(result.stdout)
                if result.returncode != 0:
                    response = dict(ok=False, error=response.get("error", "mirror_failed"),
                                    detail=response.get("detail", ""))
                print(json.dumps(response))
            """.trimIndent()
        }

        override suspend fun site(expected: VpnIdentity, operation: String): JSONObject = withContext(Dispatchers.IO) {
            require(operation in setOf("status", "journal", "enable", "disable", "check-https", "gc"))
            val result = execute(session, siteCommand(expected, listOf(operation)), probeRights = true,
                timeoutMillis = 35000, maxReplyBytes = 128 * 1024)
            if (result.has("error")) throw AdminCommandFailure(result.optString("error"))
            check(result.optString("state") != "denied" && result.opt("ok") != false)
            result
        }

        override suspend fun manageSite(expected: VpnIdentity, origin: String, mode: String?,
                               owner: JSONObject?, lightCheck: Boolean): JSONObject = withContext(Dispatchers.IO) {
            require(owner == null || mode == "full")
            val args = siteArguments(origin, mode, lightCheck)
            val secret = owner?.toString()?.toByteArray()
            try {
                val result = execute(session, siteCommand(expected, args), probeRights = true,
                    timeoutMillis = if (mode == null) 60_000 else 900_000,
                    maxReplyBytes = 128 * 1024, stdin = secret ?: byteArrayOf())
                if (result.opt("ok") != true) throw AdminCommandFailure(result.optString("error"))
                check(mode == null || result.optString("mode") == mode)
                result
            } finally {
                secret?.fill(0)
            }
        }

        /** Applies the site type/address/channel on an existing site without owner credentials. */
        suspend fun applySiteMode(expected: VpnIdentity, origin: String, mode: String,
                                  channel: String): JSONObject = withContext(Dispatchers.IO) {
            siteAction(expected, siteArguments(origin, mode, channel = channel)).also {
                check(it.optString("mode") == mode)
            }
        }

        /**
         * Read-only first-owner login availability check. No password is read or sent;
         * only `site-owner-check --origin ... --login ... --json` runs.
         */
        override suspend fun siteOwnerCheck(expected: VpnIdentity, origin: String, login: String): String =
            withContext(Dispatchers.IO) {
                val result = siteRaw(expected, siteOwnerCheckArguments(origin, login), 60_000)
                ownerCheckState(result)
            }

        override suspend fun releaseOperation(context: Context, expected: VpnIdentity, args: List<String>,
                                     pair: SiteFolder?) = withContext(Dispatchers.IO) {
            withSiteFolder(context, expected, pair) { stage ->
                val command = if (stage == null) args else args + listOf("--folder", stage)
                siteRaw(expected, command, 900_000)
            }
        }

        override suspend fun saveSource(expected: VpnIdentity, origin: String, channel: String, source: String) =
            withContext(Dispatchers.IO) {
                siteAction(expected, listOf("site-source", "--origin", origin, "--channel", channel,
                    "--source", source, "--json"))
            }

        /** Raw mirror reply: `ok:false` error/detail is preserved for the UI instead of thrown. */
        private suspend fun siteRaw(expected: VpnIdentity, args: List<String>, timeoutMillis: Long): JSONObject {
            val result = execute(session, siteCommand(expected, args), probeRights = true,
                timeoutMillis = timeoutMillis, maxReplyBytes = 256 * 1024)
            if (result.optString("state") == "denied") throw AdminCommandFailure("permission_denied")
            if (!result.has("ok") && result.has("error")) throw AdminCommandFailure(result.optString("error"))
            return result
        }

        private suspend fun siteAction(expected: VpnIdentity, args: List<String>, access: SiteAccess? = null): JSONObject {
            val secret = access?.stdin()?.toString()?.encodeToByteArray()
            try {
                val result = execute(session, siteCommand(expected, args), probeRights = true,
                    timeoutMillis = 900_000, maxReplyBytes = 128 * 1024, stdin = secret ?: byteArrayOf())
                if (result.opt("ok") != true) throw AdminCommandFailure(result.optString("error"))
                return result
            } finally { secret?.fill(0) }
        }

        override suspend fun siteOwner(expected: VpnIdentity, reset: SiteAccess?) = withContext(Dispatchers.IO) {
            val result = siteAction(expected, listOf("site-owner", "--json") +
                if (reset == null) emptyList() else listOf("--reset"), reset)
            val login = result.getString("login")
            check(login.isNotBlank() && (reset == null || login == reset.login && result.opt("owner_reset") == true))
            login
        }

        override suspend fun removeSite(expected: VpnIdentity, origin: String) = withContext(Dispatchers.IO) {
            siteAction(expected, listOf("site-remove", "--origin", origin, "--json")).getString("archive")
        }

        override suspend fun setupSite(expected: VpnIdentity, origin: String, mode: String, channel: String,
                              replace: Boolean, owner: SiteAccess?, source: String) = withContext(Dispatchers.IO) {
            require(owner == null || mode == "full")
            val args = siteArguments(origin, mode, channel = channel, replaceLegacy = replace) +
                listOf("--no-publish", "--source", source)
            siteAction(expected, args, owner).also { check(it.opt("mode") == mode) }
        }

        private suspend fun withSiteFolder(context: Context, expected: VpnIdentity, folder: SiteFolder?,
                                           action: suspend (String?) -> JSONObject): JSONObject {
            if (folder == null) return action(null)
            val stage = execute(session, requireIdentity(expected) + """
                import tempfile
                path = tempfile.mkdtemp(prefix="miga-site-", dir="/tmp")
                os.chown(path, int(os.environ.get("SUDO_UID", "0")), int(os.environ.get("SUDO_GID", "0")))
                print(json.dumps(dict(stage=path)))
            """.trimIndent()).getString("stage")
            require(validSiteStage(stage))
            return try {
                val upload = session.openChannel("sftp") as com.jcraft.jsch.ChannelSftp
                try {
                    upload.connect(8000)
                    val job = kotlinx.coroutines.currentCoroutineContext()[kotlinx.coroutines.Job]
                    val monitor = object : com.jcraft.jsch.SftpProgressMonitor {
                        override fun init(op: Int, src: String?, dest: String?, max: Long) {}
                        override fun count(count: Long) = job?.isActive != false
                        override fun end() {}
                    }
                    for ((doc, name) in listOf(folder.msi to "MIGA.msi", folder.apk to "MIGA.apk") +
                        folder.extra.map { it to it.name }) {
                        checkNotNull(context.contentResolver.openInputStream(doc.uri)).use {
                            upload.put(it, "$stage/$name", monitor)
                        }
                        kotlinx.coroutines.currentCoroutineContext().ensureActive()
                    }
                } finally { upload.disconnect() }
                action(stage)
            } finally {
                withContext(kotlinx.coroutines.NonCancellable) {
                    runCatching { execute(session, """
                        import shutil
                        shutil.rmtree("$stage")
                        print("{}")
                    """.trimIndent()) }
                }
            }
        }

        override suspend fun syncMirror(context: Context, expected: VpnIdentity, command: SiteSyncRequest): VpsLifecycleReceipt =
            withContext(Dispatchers.IO) {
                val script = siteCommand(expected, mirrorArguments(JSONObject(command.body)))
                VpsLifecycleReceipt.read(lifecycleRequest(context, command.operationId, script, timeoutMillis = 300_000))
            }

        override suspend fun recoverMirror(context: Context, expected: VpnIdentity, id: UUID): VpsLifecycleReceipt =
            withContext(Dispatchers.IO) {
                check(identity == expected && verifiedIdentity() == expected)
                recoverLifecycle(context, id).receipt
            }

        private fun lifecycleSource(context: Context) =
            context.assets.open("ssh-lifecycle.py").use { Base64.getEncoder().encodeToString(it.readBytes()) }

        private suspend fun lifecycleRequest(context: Context, id: UUID, command: String? = null,
                                             timeoutMillis: Long = 10000): JSONObject {
            val runner = lifecycleSource(context)
            val work = Base64.getEncoder().encodeToString(command.orEmpty().encodeToByteArray())
            val operation = id.toString().replace("-", "")
            val mode = if (command == null) "recover" else "run"
            return execute(session, """
                import base64, json
                exec(compile(base64.b64decode("$runner"), "ssh-lifecycle.py", "exec"))
                receipt = lifecycle("$mode", "$operation", "$work")
                print(json.dumps(receipt))
            """.trimIndent(), timeoutMillis = timeoutMillis, maxReplyBytes = 16384, scriptOnStdin = true)
        }

        suspend fun recoverLifecycle(context: Context, id: UUID): VpsLifecycleResult = withContext(Dispatchers.IO) {
            VpsLifecycleResult.read(lifecycleRequest(context, id))
        }

        suspend fun controlService(context: Context, expected: VpnIdentity, action: String, id: UUID): JSONObject =
            withContext(Dispatchers.IO) {
            require(action in setOf("start", "stop", "restart"))
            lifecycleRequest(context, id, requireIdentity(expected) + """
                subprocess.run(["/usr/bin/flock", "-n", "/run/miga-update.lock", "/usr/bin/systemctl",
                                "$action", "miga_server.service"], check=True)
                print(json.dumps(dict(ok=True)))
            """.trimIndent(), timeoutMillis = 65000)
        }

        suspend fun lifecycle(context: Context, expected: VpnIdentity, operation: String,
                              token: String? = null, id: UUID? = null): JSONObject = withContext(Dispatchers.IO) {
            require(operation in setOf("inspect", "preview-full", "remove-full"))
            require(if (operation == "remove-full") token?.matches(Regex("[0-9a-f]{64}")) == true else token == null)
            val arguments = encodedArguments(listOfNotNull(operation, token))
            val script = context.assets.open("server-lifecycle.py").use {
                Base64.getEncoder().encodeToString(it.readBytes())
            }
            val command = requireIdentity(expected) + """
                subprocess.run(["/usr/bin/python3", "-"] + json.loads(base64.b64decode("$arguments")),
                               input=base64.b64decode("$script"), check=True)
            """.trimIndent()
            if (operation == "remove-full") lifecycleRequest(context, checkNotNull(id), command, timeoutMillis = 300000)
            else execute(session, command, timeoutMillis = 30000, maxReplyBytes = 16384)
        }

        suspend fun probeServer(expected: VpnIdentity, ports: IntRange, measurement: UdpMeasurement,
                                current: () -> Boolean, exchange: suspend (JSONObject) -> Unit): String =
            withContext(Dispatchers.IO) {
                require(ports.first in 1024..65535 && ports.last in ports.first..65535)
                // The test socket exists only for this SSH request. Accept each random ticket once.
                val script = requireIdentity(expected) + """
                    import hashlib, hmac, socket, time
                    def encode(data):
                        return base64.urlsafe_b64encode(data).decode().rstrip("=")
                    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                        for port in range(@FIRST@, @LAST@ + 1):
                            try:
                                sock.bind(("0.0.0.0", port))
                                break
                            except OSError:
                                continue
                        else:
                            print(json.dumps(dict(error="probe_no_port")), flush=True)
                            sys.exit(0)
                        keys = {os.urandom(16): os.urandom(32) for _ in range(3)}
                        tickets = [dict(id=encode(i),key=encode(k),port=port) for i,k in keys.items()]
                        print(json.dumps(dict(tickets=tickets)), flush=True)
                        deadline = time.monotonic() + 10
                        received = sent = 0
                        while keys and time.monotonic() < deadline:
                            sock.settimeout(max(0.01, deadline - time.monotonic()))
                            try:
                                data, source = sock.recvfrom(385)
                            except socket.timeout:
                                break
                            key = keys.get(data[:16])
                            if len(data) != 384 or not key: continue
                            tag = hmac.digest(key, bytes([0]) + data[:352], "sha256")
                            if not hmac.compare_digest(data[352:], tag): continue
                            del keys[data[:16]]
                            received += 1
                            body = os.urandom(352)
                            reply = body + hmac.digest(key, bytes([1]) + tag + body, "sha256")
                            try:
                                sent += int(sock.sendto(reply, source) == len(reply))
                            except OSError:
                                pass
                        print(json.dumps(dict(port=port, received=received, sent=sent)))
                """.trimIndent().replace("@FIRST@", ports.first.toString()).replace("@LAST@", ports.last.toString())
                val reply = execute(session, script, timeoutMillis = 15_000, onReady = { ready ->
                    if (ready.has("error")) throw AdministrationError(ready.getString("error"))
                    val tickets = ready.getJSONArray("tickets")
                    require(tickets.length() == 3)
                    repeat(3) { index ->
                        requireAdministrationRoute(current)
                        val ticket = tickets.getJSONObject(index)
                        require(ticket.getInt("port") in ports)
                        exchange(ticket)
                    }
                }) { requireAdministrationRoute(current) }
                if (reply.has("error")) throw AdministrationError(reply.getString("error"))
                measurement.report(reply.getInt("port"), reply.getInt("received"), reply.getInt("sent"))
            }

        suspend fun installVpn(context: Context, host: String, update: VpnIdentity? = null,
                               id: UUID = UUID.randomUUID(), outgoingName: String = "", updateFrom: String? = null): JSONObject =
            installServerBundle(context, host, update, id, mirrorOnly = false, updateFrom = updateFrom,
                outgoingName = installInterface(outgoingName, interfaces))

        override suspend fun updateSiteTool(context: Context, expected: VpnIdentity, revision: String?) {
            require(revision == null || validRevision(revision))
            check(identity == expected)
            val result = installServerBundle(context, expected.host, expected, UUID.randomUUID(), mirrorOnly = true, revision = revision)
            check(result.optString("state") != "candidate_failed") {
                "Комплект MIGA не прошёл проверку на VPS. Проверьте совместимость с Linux x86-64."
            }
            check(result.opt("state") == "installed")
        }

        private suspend fun installServerBundle(context: Context, host: String, update: VpnIdentity?,
                                                id: UUID, mirrorOnly: Boolean, revision: String? = null, outgoingName: String = "", updateFrom: String? = null): JSONObject = withContext(Dispatchers.IO) {
            require(!mirrorOnly || update != null)
            val prefix = "vpn-server/"
            val filename = "server-bundle.dat"
            val archive = context.assets.open(prefix + filename).use { it.readBytes() }
            val checksum = context.assets.open(prefix + "SHA256SUMS").bufferedReader().use {
                it.readLine().substringBefore("  ")
            }
            val actual = java.security.MessageDigest.getInstance("SHA-256").digest(archive)
                .joinToString("") { "%02x".format(it) }
            check(checksum.matches(Regex("[0-9a-f]{64}")) && checksum == actual) { "Хеш комплекта MIGA не совпал" }
            val address = SessionValidator.endpoint(host, "1024", "1024").first
            val precondition = if (update != null) requireIdentity(update) else """
                import json, os, stat
                if os.geteuid() != 0: raise ValueError()
                if any(os.path.lexists(path) for path in ("/etc/miga/config.json","/var/lib/miga/identity",
                       "/usr/local/miga_server","/etc/systemd/system/miga_server.service")): raise ValueError()
            """.trimIndent() + "\n"
            val preflight = precondition + """
                import platform,tempfile
                if platform.system() != "Linux" or platform.machine() != "x86_64":
                    print(json.dumps(dict(state="unsupported")))
                else:
                    directory=tempfile.mkdtemp(prefix="miga-vpn-install-",dir="/tmp")
                    os.chown(directory,int(os.environ.get("SUDO_UID", "0")),int(os.environ.get("SUDO_GID", "0")))
                    print(json.dumps(dict(state="ready",stage=directory)))
            """.trimIndent()
            val directory = execute(session, preflight)
            check(directory.getString("state") == "ready") { "Серверный комплект рассчитан на Linux x86-64" }
            val stage = directory.getString("stage")
            check(stage.matches(Regex("/tmp/miga-vpn-install-[a-zA-Z0-9_]{8}")))
            val upload = session.openChannel("sftp") as com.jcraft.jsch.ChannelSftp
            try {
                upload.connect(8000)
                archive.inputStream().use { upload.put(it, "$stage/package.tar.gz") }
                val installer = if (mirrorOnly) """
                    subprocess.run(["bash", private + "/install-admin.sh", "--mirror-only"${revision?.let { ", \"$it\"" }.orEmpty()}], check=True,
                                   stdout=subprocess.DEVNULL)
                    result = dict(state="installed")
                """.trimIndent() else if (update != null) postUploadVersionCheck(updateFrom) + """
                    subprocess.run(["bash", private + "/install.sh", "--update", clean], check=True,
                                   stdout=subprocess.DEVNULL)
                    result = dict(state="installed")
                """.trimIndent() else """
                    installed = subprocess.check_output(["bash", private + "/install.sh", "--install", clean, "$outgoingName",
                                                         "--install-receipt"])
                    marker = b"miga_install_receipt="
                    proof, = [line[len(marker):] for line in installed.splitlines() if line.startswith(marker)]
                    result = dict(state="installed", vpn_identity=json.loads(proof))
                """.trimIndent()
                val apply = precondition + """
                    import hashlib,subprocess,tempfile
                    stage="STAGE_EXPECTED"
                    clean="CLEAN_ADDRESS"
                    fd = os.open(stage + "/package.tar.gz",os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
                    with os.fdopen(fd,"rb") as f:
                        if not stat.S_ISREG(os.fstat(f.fileno()).st_mode): raise ValueError()
                        archive=f.read(16000001)
                    if len(archive) > 16000000 or hashlib.sha256(archive).hexdigest() != "HASH_EXPECTED": raise ValueError()
                    with tempfile.TemporaryDirectory(prefix="miga-vpn-unpack-") as private:
                        payload=private + "/package.tar.gz"
                        with open(payload,"wb") as f: f.write(archive)
                        subprocess.run(["tar","-xzf",payload,"-C",private],check=True)
                        try:
                            subprocess.run(["sha256sum","-c","SHA256SUMS"],cwd=private,check=True,
                                           stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
                            with open(private + "/ServerVersion.inc") as f: expected=json.load(f)
                            version=subprocess.check_output([private + "/miga_server","--version"],
                                                            stderr=subprocess.DEVNULL,text=True,timeout=15)
                            if version.strip() != expected: raise ValueError()
                        except (OSError,ValueError,subprocess.SubprocessError):
                            print(json.dumps(dict(state="candidate_failed")))
                            raise SystemExit(0)
                """.trimIndent() + "\n" + installer.prependIndent("    ") + "\nprint(json.dumps(result))"
                val script = apply.replace("CLEAN_ADDRESS", address)
                    .replace("STAGE_EXPECTED", stage).replace("HASH_EXPECTED", actual)
                if (mirrorOnly) execute(session, script, probeRights = true, timeoutMillis = 120_000)
                else lifecycleRequest(context, id, script, timeoutMillis = if (update == null) 420_000 else 900_000)
            } finally {
                upload.disconnect()
                runCatching { execute(session, """
                    import json,shutil
                    shutil.rmtree("$stage",ignore_errors=True)
                    print(json.dumps(dict(ok=True)))
                """.trimIndent()) }
            }
        }

        suspend fun issue(context: Context, request: String, admin: Boolean = false, limit: Int = 5): ServerQr = withContext(Dispatchers.IO) {
            require(request.matches(Regex("[0-9a-f]{32}")) && ready)
            val identity = requireNotNull(identity)
            val runner = lifecycleSource(context)
            val arguments = encodedArguments(listOf(identity.host, identity.publicKey, request))
            val script = """
                import base64, json
                exec(compile(base64.b64decode("$runner"), "ssh-lifecycle.py", "exec"))
                result = issue_bound_invitation(*json.loads(base64.b64decode("$arguments")), ${if (admin) "True" else "False"}, $limit)
                print(json.dumps(result))
            """.trimIndent()
            val result = execute(session, script)
            if (result.has("error")) throw AdministrationError(result.getString("error"))
            val field = if (result.has("versioned_invitation")) "versioned_invitation" else "invitation"
            val qr = parseServerQr(result.getString(field))
            check(result.getString("id") == qr.clientId) { "Идентификатор выданного доступа не совпал" }
            check(VpnIdentity(qr.address, qr.publicKey) == identity) { "Идентичность VPS изменилась" }
            qr
        }
    }

    suspend fun connect(host: String, port: Int, user: String, pin: String, password: String,
                        mirror: SshMirror? = null, onAuthenticated: suspend () -> Unit): Connection = withContext(Dispatchers.IO) {
        var opened: Session? = null
        try {
            val session = openSession(host, port, user, pin, password, mirror)
            opened = session
            withContext(Dispatchers.Main.immediate) { onAuthenticated() }
            inspectService(session)
        } catch (error: Throwable) {
            opened?.disconnect()
            throw error
        }
    }

    internal fun openSession(host: String, port: Int, user: String, pin: String, password: String,
                             mirror: SshMirror? = null): Session {
        val proxy = mirror?.let { SshMirrorProxy(it) }
        try {
            return authenticate(host, port, user, pin, password, proxy)
        } catch (failure: Throwable) {
            proxy?.close()
            proxy?.refusal?.let { throw it }
            if (proxy != null && failure is Exception && failure !is UnknownHostKey &&
                failure !is HostKeyChanged && failure !is AuthenticationRejected)
                throw SshMirrorFailure("Не удалось открыть SSH к $host через ${mirror.name}. Проверьте приглашение, свободный сеанс на зеркале и доступность цели.", failure)
            throw failure
        }
    }

    private fun authenticate(host: String, port: Int, user: String, pin: String, password: String,
                             proxy: SshMirrorProxy?): Session {
        val digest = pin.trim().removePrefix("SHA256:")
        require(pin.isEmpty() || digest.matches(Regex("[A-Za-z0-9+/]{43}"))) { "Введите отпечаток SSH-хоста в формате SHA256" }
        require(user.isNotBlank() && password.isNotEmpty()) { "Введите пользователя и пароль SSH" }
        val client = JSch()
        var observedFingerprint: String? = null
        client.hostKeyRepository = object : HostKeyRepository {
            override fun check(hostname: String, key: ByteArray): Int {
                val actual = Base64.getEncoder().withoutPadding().encodeToString(MessageDigest.getInstance("SHA-256").digest(key))
                observedFingerprint = actual
                return when {
                    digest.isEmpty() -> HostKeyRepository.NOT_INCLUDED
                    actual != digest -> HostKeyRepository.CHANGED
                    else -> HostKeyRepository.OK
                }
            }
            override fun add(hostkey: HostKey, ui: UserInfo?) = Unit
            override fun remove(host: String?, type: String?) = Unit
            override fun remove(host: String?, type: String?, key: ByteArray?) = Unit
            override fun getKnownHostsRepositoryID() = "MIGA"
            override fun getHostKey() = emptyArray<HostKey>()
            override fun getHostKey(host: String?, type: String?) = emptyArray<HostKey>()
        }
        val session = client.getSession(user, host, port)
        try {
            session.setConfig("StrictHostKeyChecking", "yes")
            session.setConfig("PreferredAuthentications", "password")
            if (digest.isNotEmpty()) session.setPassword(password)
            session.timeout = 8000
            // Stream-backed JSch proxies have no Socket.soTimeout during the handshake.
            if (proxy != null) session.setProxy(proxy)
            val deadline = proxy?.let { java.util.Timer(true) }
            try {
                deadline?.schedule(object : java.util.TimerTask() {
                    override fun run() { proxy?.close() }
                }, 35_000)
                session.connect(8000)
            } finally { deadline?.cancel() }
            session.serverAliveInterval = 15_000
            session.serverAliveCountMax = 3
            return session
        } catch (e: com.jcraft.jsch.JSchException) {
            session.disconnect()
            val fingerprint = observedFingerprint
            if (digest.isEmpty() && fingerprint != null) throw UnknownHostKey("SHA256:" + fingerprint)
            if (fingerprint != null && fingerprint != digest) throw HostKeyChanged("SHA256:" + fingerprint)
            val message = e.message.orEmpty()
            if (message.contains("Auth fail", ignoreCase = true)) throw AuthenticationRejected()
            error(when {
                message.contains("Algorithm negotiation", ignoreCase = true) -> "Не удалось согласовать алгоритмы SSH с VPS"
                e.cause is java.net.ConnectException -> "SSH-порт недоступен"
                e.cause is java.net.SocketTimeoutException -> "Истекло время ожидания SSH"
                else -> "Не удалось установить SSH-соединение. Проверьте адрес VPS и настройки SSH."
            })
        } catch (ex: Throwable) { session.disconnect(); throw ex }
    }

    private suspend fun inspectService(session: Session): Connection = withContext(Dispatchers.IO) {
        try {
            val script = """
                import os, json, sys
                if not any(os.path.lexists(p) for p in ("/etc/miga/config.json", "/usr/local/miga_server", "/etc/systemd/system/miga_server.service", "/var/lib/miga/identity")):
                    import socket
                    try: interfaces = [name for _, name in socket.if_nameindex()]
                    except OSError: interfaces = []
                    print(json.dumps(dict(state="clean", interfaces=interfaces)))
                    sys.exit(0)
            """.trimIndent() + "\n" + readIdentity.substringBefore("print(json.dumps") + """
                import subprocess
                cli = "/usr/local/miga_server"
                state = subprocess.run(["systemctl", "is-active", "--quiet", "miga_server.service"]).returncode
                if state not in (0, 3): raise ValueError()
                ready = False
                import platform
                version = None
                if state == 0:
                    try:
                        pid = int(subprocess.check_output(["systemctl", "show", "-p", "MainPID", "--value", "miga_server.service"]))
                        if pid > 0 and os.path.samefile("/proc/%d/exe" % pid, cli):
                            version = subprocess.check_output([cli, "--version"], timeout=2).decode().strip()
                    except (ValueError, OSError, subprocess.SubprocessError): pass
                    try:
                        probe = subprocess.run([cli, "client", "capabilities", "--json"], stdout=subprocess.PIPE, timeout=4)
                        ready = probe.returncode == 0 and json.loads(probe.stdout).get("add_request_id") is True
                    except (ValueError, AttributeError, OSError, subprocess.SubprocessError): pass
                print(json.dumps(dict(state="managed", version=version, supports_bundle=platform.system()=="Linux" and platform.machine()=="x86_64", host=config["host"], public=public, ready=ready, active=state == 0, outgoing=config.get("interface"))))
            """.trimIndent()
            val obj = execute(session, script, probeRights = true)
            when (obj.getString("state")) {
                "denied" -> Connection(session, null, false, "SSH подключён · Недостаточно прав")
                "clean" -> {
                    val names = obj.getJSONArray("interfaces")
                    Connection(session, null, false, "SSH подключён · MIGA не установлена · Есть права на установку",
                        interfaces = outgoingInterfaces(List(names.length()) { names.getString(it) }))
                }
                "managed" -> {
                    val address = SessionValidator.endpoint(obj.getString("host"), "1024", "1024").first
                    val key = obj.getString("public")
                    require(key.matches(Regex("[A-Za-z0-9_-]{43}")))
                    Connection(session, VpnIdentity(address, key), obj.getBoolean("ready"),
                        "SSH подключён · Служба обнаружена", obj.getBoolean("active"),
                        supportsBundle = obj.optBoolean("supports_bundle"),
                        serviceVersion = (obj.opt("version") as? String)?.takeIf { serviceVersionParts(it) != null },
                        outgoing = (obj.opt("outgoing") as? String)?.takeIf { it.isNotBlank() })
                }
                else -> error("Неизвестный ответ VPS")
            }
        } catch (e: kotlinx.coroutines.CancellationException) { throw e }
        catch (_: Exception) { Connection(session, null, false, "SSH подключён · Не удалось проверить состояние службы MIGA") }
    }

    private fun encodedArguments(arguments: List<String>): String =
        Base64.getEncoder().encodeToString(JSONArray(arguments).toString().toByteArray(Charsets.UTF_8))

    private val commands = mutableMapOf<Session, Int>()

    private suspend fun execute(session: Session, script: String, probeRights: Boolean = false,
                                timeoutMillis: Long = 10_000, maxReplyBytes: Int = 8192, stdin: ByteArray? = null,
                                onReady: (suspend (JSONObject) -> Unit)? = null,
                                scriptOnStdin: Boolean = false,
                                beforeDispatch: () -> Unit = {}) : JSONObject {
        val channel = session.openChannel("exec") as ChannelExec
        synchronized(commands) { commands[session] = (commands[session] ?: 0) + 1 }
        try {
            val (command, inputBytes) = sshPythonDispatch(script, probeRights, stdin, scriptOnStdin)
            channel.setCommand(command)
            channel.setInputStream(inputBytes?.inputStream())
            val input = channel.inputStream
            beforeDispatch()
            channel.connect(8000)
            val stop = android.os.SystemClock.elapsedRealtime() + timeoutMillis
            var ready = onReady
            val buf = java.io.ByteArrayOutputStream()
            while (true) {
                val available = input.available()
                if (available > 0) {
                    require(available <= maxReplyBytes - buf.size()) { "Недопустимый ответ VPS" }
                    val bytes = ByteArray(available); val n = input.read(bytes)
                    if (n > 0) buf.write(bytes, 0, n)
                    val callback = ready
                    if (callback != null && bytes.take(n.coerceAtLeast(0)).contains(10.toByte())) {
                        val content = buf.toByteArray()
                        val end = content.indexOf(10.toByte())
                        buf.reset()
                        buf.write(content, end + 1, content.size - end - 1)
                        ready = null
                        callback(JSONObject(content.decodeToString(endIndex = end)))
                    }
                } else if (channel.isClosed) break
                if (android.os.SystemClock.elapsedRealtime() >= stop)
                    throw java.net.SocketTimeoutException("Истекло время проверки VPS")
                kotlinx.coroutines.delay(25)
            }
            check(channel.exitStatus == 0) { "VPS отклонил операцию. Проверьте службу, права и версию сервера." }
            return JSONObject(buf.toString("UTF-8"))
        } finally {
            synchronized(commands) {
                val pending = commands.getValue(session) - 1
                if (pending == 0) commands.remove(session) else commands[session] = pending
            }
            channel.disconnect()
        }
    }

}
