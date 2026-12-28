package org.miga.android

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.produceState
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.UUID

internal data class VpnIdentity(val host: String, val publicKey: String) {
    val cardId get() = "miga:$host/$publicKey"
}

internal fun vpsPortDraft(saved: Int?): String = saved?.toString() ?: "22"

@Suppress("DEPRECATION")
internal fun ConnectivityManager.availableNetworks(): Array<Network> = allNetworks

/** The reader outlives the opening coroutine on success. Publish refusals before cleanup
 * so the caller never starts a claim after the mirror has declined this connection. */
internal class AdministrationReaderState {
    @Volatile var refusal: SshMirrorFailure? = null
        private set

    suspend fun read(loop: suspend () -> Unit) {
        try { loop() }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (failure: SshMirrorFailure) { refusal = failure }
        catch (_: java.io.IOException) { }
    }

    fun requireActive(active: Boolean) {
        refusal?.let { throw it }
        check(active) { "Соединение с сервером закрыто" }
    }
}

internal data class VpnAdminTarget(val profileId: String, val identity: VpnIdentity, val clientId: String)

internal fun requireMatchingAdminSession(session: ServerSession, profile: ServerProfile, target: VpnAdminTarget) {
    val login = session.loginKey.split('/')
    if (login.size != 3 || login[1] != target.identity.publicKey || session.serverAddress != target.identity.host)
        throw AdministrationError("identity_changed")
    if (login[0] != target.profileId || login[2] != target.clientId || !session.matchesAdminMirror(profile))
        throw AdministrationError("admin_route_changed")
}

internal val VpnAdminTarget.grantKey get() = "grant:" + UUID.nameUUIDFromBytes(
    "${identity.cardId}/$clientId".encodeToByteArray())

internal const val removedAdminProfilesKey = "removed_administration_profiles"
internal const val legacyAdminProfilesKey = "legacy_administration_profiles"

internal val ServerProfile.adminCredentialKey get() = "$id:$secretRef"

internal fun VpnAdminTarget.profileGrantKey(profile: ServerProfile): String =
    grantKey + ":" + UUID.nameUUIDFromBytes(profile.adminCredentialKey.encodeToByteArray())

internal fun ServerProfile.canRecoverLegacyAdministration(cohort: Set<String>, removed: Set<String>): Boolean =
    !requiresInvitation && id !in removed && adminCredentialKey in cohort

internal fun ServerProfile.hasLegacyAdministrationProof(cohort: Set<String>, removed: Set<String>,
                                                        response: JSONObject?): Boolean =
    canRecoverLegacyAdministration(cohort, removed) && response != null &&
        !response.has("error") && response.optInt("management") == 1

internal fun saveSshDirectory(store: VpsDirectoryState, serialized: String, aliases: Map<String, String> = emptyMap(),
                              expected: List<Vps>? = null) {
    check(store.update {
        if (expected != null) {
            check(it.sshRows() == expected)
            val previous = expected.associateBy(Vps::id)
            val next = readVpsRows(serialized)
            check(next.map(Vps::id).toSet() == previous.keys && next.size == previous.size && next.all { row ->
                val old = previous[row.id]
                old != null && row.credentialRef == old.credentialRef &&
                    (row.credentialRef == null || row.credentialContext(row.pin) == old.credentialContext(old.pin))
            })
        }
        it["servers"] = serialized
        it.putAll(aliases)
    }) { "Не удалось сохранить список серверов. Проверьте хранилище администрирования." }
}

internal fun removedAfterAdminImport(removed: Set<String>, importedId: String, replacedId: String?): Set<String> =
    (if (replacedId == null) removed else removed + replacedId) - importedId

internal data class VpnDirectoryProfiles(val profiles: List<ServerProfile> = emptyList(),
                                         val identities: Map<String, VpnIdentity> = emptyMap(),
                                         val grants: Set<String> = emptySet(),
                                         val targets: Map<String, VpnAdminTarget> = emptyMap(),
                                         val removed: Set<String> = emptySet()) {
    suspend fun refresh(next: List<ServerProfile>, resolve: suspend (String) -> VpnIdentity?): VpnDirectoryProfiles {
        if (next == profiles) return this
        val previous = profiles.associateBy { it.id }
        val verified = next.filterNot { it.requiresInvitation }.mapNotNull { profile ->
            val before = previous[profile.id]
            val known = identities[profile.id]?.takeIf { before?.requiresInvitation == false &&
                before.secretRef == profile.secretRef && it.host == profile.address }
            (known ?: resolve(profile.id))?.let { profile.id to it }
        }
        return VpnDirectoryProfiles(next, verified.toMap())
    }
}

internal suspend fun isAdminClient(clientId: String, requireActive: Boolean = false,
                                   request: suspend (JSONObject) -> JSONObject): Boolean {
    val cursors = mutableSetOf<String>()
    var cursor: String? = null
    do {
        val command = JSONObject().put("operation", "list")
        cursor?.let { command.put("after", it) }
        val page = request(command)
        val clients = page.getJSONArray("clients")
        for (index in 0 until clients.length()) {
            val client = clients.getJSONObject(index)
            if (client.getString("id") != clientId) continue
            if (client.optString("role") != "admin") return false
            if (!requireActive) return true
            // Older servers omit these fields. Never coerce malformed values to false or zero.
            if (client.has("one_time") && client.opt("one_time") != false) return false
            if (!client.has("expires_at")) return true
            val until = when (val value = client.opt("expires_at")) {
                is Int -> value.toLong()
                is Long -> value
                else -> return false
            }
            return until == 0L || until > System.currentTimeMillis() / 1000L
        }
        cursor = if (page.isNull("next")) null else page.getString("next")
        check(cursor == null || cursors.add(cursor)) { "Сервер повторил страницу приглашений" }
    } while (cursor != null)
    return false
}

internal fun <T> administrationCandidates(ssh: T?, vpn: List<T>): List<T> =
    if (ssh == null) vpn else listOf(ssh)

internal fun preferredSshEndpoint(endpoints: List<Vps>, preferredId: String?,
                                  active: (Vps) -> Boolean): Vps? {
    val preferred = endpoints.firstOrNull { it.id == preferredId }
    return preferred?.takeIf(active) ?: endpoints.firstOrNull(active) ?: preferred ?: endpoints.firstOrNull()
}

internal data class AdministrationSsh<T : Any>(val endpoint: Vps?, val connection: T?, val checking: Boolean) {
    fun permits(expectedConnection: T?) = !checking && connection === expectedConnection
}

internal fun <T : Any> administrationSsh(endpoints: List<Vps>, preferredId: String?,
                                         connected: (String) -> T?, checking: (String) -> Boolean): AdministrationSsh<T> {
    val endpoint = preferredSshEndpoint(endpoints, preferredId) { connected(it.id) != null || checking(it.id) }
    return AdministrationSsh(endpoint, endpoint?.let { connected(it.id) }, endpoint?.let { checking(it.id) } == true)
}

internal data class AdministrationCard(
    val id: String, val identity: VpnIdentity?, val ssh: List<Vps>, val profiles: List<ServerProfile>,
    val grantIds: Set<String> = emptySet(), val alias: String? = null,
) {
    val grants: List<ServerProfile> get() = profiles.filter { it.id in grantIds }
    val profile get() = profiles.firstOrNull()
    val name get() = alias ?: ssh.firstOrNull()?.name ?: grants.firstOrNull()?.name ?: checkNotNull(profile).name
    val address get() = identity?.host ?: ssh.firstOrNull()?.host ?: checkNotNull(profile).address
}

internal fun administrationCards(rows: List<Vps>, profiles: List<ServerProfile>,
                                 identities: Map<String, VpnIdentity>,
                                 removedProfileIds: Set<String> = emptySet(), grantIds: Set<String> = emptySet()): List<AdministrationCard> {
    val ssh = rows.groupBy { it.confirmedIdentity?.cardId ?: it.id }
    val vpn = profiles.mapNotNull { profile -> identities[profile.id]?.let { it to profile } }.groupBy { (identity, profile) ->
        if (!profile.pinned) identity.cardId else rows.mapNotNull { it.confirmedIdentity }
            .filter { it.publicKey == identity.publicKey }.distinct().singleOrNull()?.cardId ?: identity.cardId
    }
    val confirmed = (ssh.keys + vpn.keys).map { id ->
        val endpoints = ssh[id].orEmpty()
        val matches = vpn[id].orEmpty()
        AdministrationCard(id, endpoints.firstOrNull()?.confirmedIdentity ?: matches.firstOrNull()?.first,
            endpoints, matches.map { it.second }, grantIds - removedProfileIds)
    }
    return confirmed.filter { it.ssh.isNotEmpty() || it.grants.isNotEmpty() }
}

internal fun requireAdministrationRoute(isCurrent: () -> Boolean) {
    if (!isCurrent()) throw AdministrationPreflightError("admin_route_changed", staleSelection = true)
}

internal sealed interface AdministrationRoute {
    val initiator: String
    val label: String
    suspend fun request(id: UUID, command: JSONObject, isCurrent: () -> Boolean = { true }): JSONObject
    suspend fun checkUdp(context: Context, ticket: JSONObject, confirmEntry: Boolean = false, measurement: UdpMeasurement? = null,
                         isCurrent: () -> Boolean = { true }): Boolean

    data class Ssh(val endpoint: Vps, val connection: VpsAccess.Connection,
                   val identity: VpnIdentity) : AdministrationRoute {
        override val initiator = "ssh:${endpoint.credentialContext(endpoint.pin)}"
        override val label = "SSH"
        override suspend fun request(id: UUID, command: JSONObject, isCurrent: () -> Boolean): JSONObject {
            if (endpoint.adminMirrorId != null) requireMirroredAdminCommand(command)
            return connection.admin(identity, id, command, isCurrent)
        }
        override suspend fun checkUdp(context: Context, ticket: JSONObject, confirmEntry: Boolean, measurement: UdpMeasurement?,
                                      isCurrent: () -> Boolean): Boolean {
            requireAdministrationRoute(isCurrent)
            if (endpoint.adminMirrorId != null) throw AdministrationError("mirror_udp_probe_unavailable")
            if (connection.verifiedIdentity() != identity) throw AdministrationError("identity_changed")
            val manager = checkNotNull(context.getSystemService(ConnectivityManager::class.java))
            fun physical(caps: NetworkCapabilities?) = caps != null &&
                caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)

            val network = manager.activeNetwork?.takeIf { physical(manager.getNetworkCapabilities(it)) }
                ?: manager.availableNetworks().filter { physical(manager.getNetworkCapabilities(it)) }.maxByOrNull {
                    val caps = manager.getNetworkCapabilities(it)
                    if (caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) == true) 1 else 0
                } ?: throw AdministrationError("physical_network_unavailable")
            val server = InetAddress.getByAddress(identity.host.split('.').map { it.toInt().toByte() }.toByteArray())
            return withContext(Dispatchers.IO) {
                checkAdministrationUdp(server, ticket, confirmEntry, isCurrent = isCurrent, measurement = measurement) { socket: DatagramSocket ->
                    requireAdministrationRoute(isCurrent)
                    val service = MigaVpnService.current
                    check(service == null || service.protect(socket))
                    network.bindSocket(socket)
                }
            }
        }
    }

    data class Vpn(val service: MigaVpnService, val target: VpnAdminTarget) : AdministrationRoute {
        override val initiator = "vpn:${target.clientId}"
        override val label = "MIGA"
        override suspend fun request(id: UUID, command: JSONObject, isCurrent: () -> Boolean) =
            service.requestSessionAdmin(target, id, command, isCurrent)
        override suspend fun checkUdp(context: Context, ticket: JSONObject, confirmEntry: Boolean, measurement: UdpMeasurement?, isCurrent: () -> Boolean) =
            service.checkAdministrationUdp(target, ticket, confirmEntry, measurement, isCurrent)
    }

    class Direct(val target: VpnAdminTarget, internal val transport: ProtocolTransport) : AdministrationRoute {
        override val initiator = "vpn:${target.clientId}"
        override val label = "MIGA"

        private val users = java.util.concurrent.atomic.AtomicInteger()
        val handlingCommand get() = users.get() > 0
        private suspend fun <T> useTransport(action: suspend () -> T): T {
            users.incrementAndGet()
            try { return withContext(Dispatchers.IO) { action() } }
            finally { users.decrementAndGet() }
        }
        override suspend fun request(id: UUID, command: JSONObject, isCurrent: () -> Boolean): JSONObject =
            useTransport { transport.requestSessionAdmin(id, command.toString().toByteArray(Charsets.UTF_8), isCurrent) }

        override suspend fun checkUdp(context: Context, ticket: JSONObject, confirmEntry: Boolean, measurement: UdpMeasurement?, isCurrent: () -> Boolean) =
            useTransport { transport.checkAdministrationUdp(ticket, confirmEntry, measurement, isCurrent) }
    }
}

internal val AdministrationRoute.commandBinding: String
    get() = when (this) {
        is AdministrationRoute.Ssh -> org.json.JSONArray(listOf("ssh", initiator, endpoint.adminMirrorId,
            identity.host, identity.publicKey)).toString()
        is AdministrationRoute.Vpn -> org.json.JSONArray(listOf("vpn", initiator, target.profileId,
            target.identity.host, target.identity.publicKey)).toString()
        is AdministrationRoute.Direct -> org.json.JSONArray(listOf("direct", initiator, target.profileId,
            target.identity.host, target.identity.publicKey)).toString()
    }

internal val AdministrationRoute.operationTarget: VpnIdentity
    get() = when (this) {
        is AdministrationRoute.Ssh -> identity
        is AdministrationRoute.Vpn -> target.identity
        is AdministrationRoute.Direct -> target.identity
    }

// Capture the administrator and path without retaining a live SSH/VPN transport in the window.
internal data class RouterAdminBinding(
    val cardId: String, val ssh: Vps? = null, val target: VpnAdminTarget? = null,
    val profile: ServerProfile? = null, val direct: Boolean = false
) {
    fun selectOwner(current: RouterAdminBinding?, authorized: Boolean, transportPresent: Boolean,
                    selected: RouterAdminBinding?): String? {
        if (!authorized) throw AdministrationError("permission_denied")
        if (this != current || selected != null && selected != this)
            throw AdministrationError("admin_route_changed")
        if (!transportPresent || selected == null) return null
        return if (ssh != null) "ssh:${ssh.credentialContext(ssh.pin)}" else "vpn:${checkNotNull(target).clientId}"
    }
}

internal fun AdministrationRoute.routerBinding(card: AdministrationCard): RouterAdminBinding {
    if (this is AdministrationRoute.Ssh) return RouterAdminBinding(card.id, ssh = endpoint)
    val target = when (this) {
        is AdministrationRoute.Direct -> this.target
        is AdministrationRoute.Vpn -> this.target
        else -> error("Unsupported transport")
    }
    return RouterAdminBinding(card.id, target = target,
        profile = card.grants.single { it.id == target.profileId }, direct = this is AdministrationRoute.Direct)
}

internal fun serviceVersionParts(value: String?): List<Int>? {
    if (value == null || !value.matches(Regex("""[0-9]+(\.[0-9]+){2,3}"""))) return null
    val numbers = value.split('.').map { it.toIntOrNull() ?: return null }
    return if (numbers.size == 3) numbers + 0 else numbers
}

internal fun newerService(installed: String?, bundled: String): Boolean {
    val from = serviceVersionParts(installed) ?: return false
    val to = serviceVersionParts(bundled) ?: return false
    val index = from.indices.firstOrNull { from[it] != to[it] } ?: return false
    return to[index] > from[index]
}

internal fun legacyCapabilities(reply: JSONObject): Boolean =
    !reply.has("error") && reply.opt("add_request_id") == true &&
        (!reply.has("management") || reply.opt("management") == 0)

internal data class AdministrationAccess(
    val route: AdministrationRoute? = null,
    val channel: String = "Недоступен",
    val role: String = "Не подтверждена",
    val reason: String = "",
    val checking: Boolean = false,
    val legacy: Boolean = false,
    val stopped: Boolean = false,
    val ports: Boolean = false,
    val udpPort: Boolean = false,
    val udpReport: Boolean = false,
    val accessV1: Boolean = false,
    val adminClaim: Boolean = false,
    val expiry: Boolean = false,
    val vpnControl: Boolean = false,
    val vpnUpdate: Boolean = false,
    val restart: Boolean = false,
    val siteStatus: Boolean = false,
    val siteTransfer: Boolean = false,
    val removalPreview: Boolean = false,
    val removalReceipt: Boolean = false,
    val sessionId: String? = null,
    val sessionSelf: Boolean = false,
    val bindingFailure: String? = null,
    val legacySsh: AdministrationRoute.Ssh? = null,
) {
    val description get() = when {
        channel == "Недоступен" -> "Управление не подключено"
        role == "Не подтверждена" -> listOf(channel, reason).filter { it.isNotEmpty() }.joinToString(" · ")
        else -> listOf(channel, role, reason).filter { it.isNotEmpty() }.joinToString(" · ")
    }
}

internal data class AdministrationProbe<K, T>(private val source: K, private val result: T) {
    fun forSource(current: K): T? = result.takeIf { source == current }
}

@Composable
internal fun rememberAdministrationAccess(card: AdministrationCard, ssh: AdministrationSsh<VpsAccess.Connection>,
                                          status: VpnStatus, direct: AdministrationRoute.Direct?,
                                          isCurrent: (AdministrationRoute) -> Boolean): AdministrationAccess {
    val source = Triple(ssh, status.phase to status.servers.keys, direct) to card.grants
    val cached by produceState<AdministrationProbe<Pair<Triple<AdministrationSsh<VpsAccess.Connection>, Pair<Phase, Set<String>>, AdministrationRoute.Direct?>, List<ServerProfile>>,
        AdministrationAccess>?>(null, source, card) {
        while (true) {
            value = AdministrationProbe(source, resolveAdministrationAccess(card, ssh, direct, isCurrent))
            delay(5000)
        }
    }
    return cached?.forSource(source) ?: AdministrationAccess(checking = true, reason = "Проверяем права управления")
}

private suspend fun resolveAdministrationAccess(card: AdministrationCard,
                                                selectedSsh: AdministrationSsh<VpsAccess.Connection>,
                                                direct: AdministrationRoute.Direct?,
                                                isCurrent: (AdministrationRoute) -> Boolean): AdministrationAccess {
    if (selectedSsh.checking) return AdministrationAccess(checking = true, channel = "SSH", reason = "Проверяем права управления")
    val endpoint = selectedSsh.endpoint
    val connection = selectedSsh.connection
    val identity = card.identity
    val sshActive = endpoint != null && connection?.connected == true
    val ssh = if (endpoint != null && connection?.connected == true && identity != null && connection.identity == identity && endpoint.confirmedIdentity == identity)
        AdministrationRoute.Ssh(endpoint, checkNotNull(connection), identity) else null
    if (sshActive && ssh == null) return AdministrationAccess(channel = "SSH", reason = checkNotNull(connection).status,
        bindingFailure = if (identity != null && connection.identity != null && connection.identity != identity)
            "identity_changed" else null)
    val service = MigaVpnService.current
    // A failed mirrored SSH connection must not trigger an implicit capabilities request over another route.
    val vpn = if (identity == null || service == null) emptyList() else card.grants.mapNotNull {
        if (!it.pinned && endpoint?.adminMirrorId != null) return@mapNotNull null
        service.adminTarget(it, if (it.pinned) identity.copy(host = it.address) else identity)?.let { target -> AdministrationRoute.Vpn(service, target) }
    }
    var rejected: AdministrationAccess? = null
    for (route in administrationCandidates(ssh, listOfNotNull(direct) + vpn)) {
        val reply = try {
            route.request(UUID.randomUUID(), JSONObject().put("operation", "capabilities")) { isCurrent(route) }
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (error: AdministrationError) {
            // A stale local selection needs a fresh binding check, not a permanent key mismatch.
            val stale = (error as? AdministrationPreflightError)?.staleSelection == true
            JSONObject().put("error", if (stale) "admin_route_unavailable" else error.code)
        }
        catch (_: Exception) { JSONObject().put("error", "admin_connection_unavailable") }
        if (!reply.has("error") && reply.optInt("management") == 1)
            return AdministrationAccess(route, route.label,
                if (route is AdministrationRoute.Ssh) "Администратор по SSH" else "Администратор",
                ports = reply.optInt("control_ports") == 1,
                udpPort = reply.optBoolean("udp_probe_port"),
                udpReport = reply.optBoolean("udp_probe_report"),
                accessV1 = reply.optBoolean("access_v1"), adminClaim = reply.optBoolean("admin_claim"),
                expiry = reply.optBoolean("client_expiry"),
                vpnControl = reply.optBoolean("vpn_control"),
                vpnUpdate = reply.optBoolean("vpn_update"),
                restart = reply.optBoolean("server_restart"),
                siteStatus = reply.optBoolean("site_status"),
                siteTransfer = reply.optBoolean("site_transfer"),
                removalPreview = reply.optBoolean("removal_preview"),
                removalReceipt = reply.optBoolean("removal_receipt"),
                sessionId = reply.optString("current_session_id").takeIf { !reply.isNull("current_session_id") && it.isNotBlank() },
                sessionSelf = reply.optBoolean("session_self"))
        if (route is AdministrationRoute.Ssh && legacyCapabilities(reply))
            return AdministrationAccess(channel = route.label, legacy = true, legacySsh = route,
                reason = "Эта команда не поддерживается сервером.")
        val code = reply.optString("error")
        if (code in setOf("identity_changed", "identity_unavailable", "admin_route_changed"))
            return AdministrationAccess(channel = route.label, reason = adminMessage(AdministrationError(code)), bindingFailure = code)
        val denied = code == "permission_denied" || code.isEmpty() && reply.optInt("management", -1) == 0
        val reason = when (code) {
            "permission_denied" -> if (route is AdministrationRoute.Ssh) "Для управления нужны права root через SSH"
                else "Нужна роль администратора"
            "identity_unavailable" -> "Невозможно подтвердить ключ сервера через SSH"
            "identity_changed" -> "Ключ сервера изменился. Проверьте VPS"
            "admin_timeout", "operation_outcome_unknown", "session_changed", "session_not_ready" -> "Сеанс управления не ответил"
            "admin_socket_unavailable" -> "Служба не открыла канал управления. Повторите проверку."
            "admin_response_unavailable" -> "Служба вернула непонятный ответ. Повторите проверку."
            "admin_send_failed" -> "Не удалось отправить запрос управления."
            "admin_connection_unavailable" -> "Не удалось связаться со службой. Проверьте подключение."
            "admin_path_mtu_too_small", "admin_payload_too_large" -> "Текущий MTU слишком мал для запроса управления"
            "admin_route_changed" -> "Проверяем права управления после смены канала"
            "server_not_running" -> "Служба MIGA остановлена"
            else -> "Не удалось подтвердить возможности управления. Повторите проверку."
        }
        val failure = AdministrationAccess(channel = route.label, stopped = code == "server_not_running",
            role = if (code == "permission_denied" && route !is AdministrationRoute.Ssh) "Пользователь" else "Не подтверждена",
            reason = reason, bindingFailure = if (denied) "permission_denied" else null)
        if (rejected == null || failure.role == "Пользователь") rejected = failure
    }
    return rejected ?: AdministrationAccess(reason = when {
        connection?.connected == true && connection.serviceActive == false -> "Служба MIGA остановлена"
        connection?.connected == true -> connection.status
        card.profiles.isEmpty() -> "Для управления войдите по SSH или импортируйте приглашение администратора."
        card.profiles.all { it.requiresInvitation } -> "Добавьте приглашение к VPN-профилю"
        identity == null -> "Ключ сервера в VPN-профиле недоступен"
        card.profiles.none { it.enabled } -> "VPN-профиль отключён"
        service == null -> "VPN отключён"
        card.profiles.none { service.usesProfile(it.id) } -> "VPN подключён к другому серверу"
        else -> "VPN-сеанс этого сервера ещё не готов"
    })
}

internal val AdministrationAccess.clientId: String?
    get() = when (route) {
        is AdministrationRoute.Vpn -> route.target.clientId
        is AdministrationRoute.Direct -> route.target.clientId
        else -> null
    }

internal fun AdministrationAccess.ownSession(row: JSONObject) =
    row.optBoolean("self") || sessionId != null && row.optString("id") == sessionId

internal fun AdministrationAccess.canDisconnect(row: JSONObject, currentClient: String? = clientId) =
    !ownSession(row) && (sessionId != null || sessionSelf && row.has("self") ||
        currentClient == null || currentClient != row.optString("client_id"))
