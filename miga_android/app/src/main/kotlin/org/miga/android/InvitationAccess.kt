package org.miga.android

import android.content.Context
import androidx.compose.runtime.*
import kotlinx.coroutines.*
import org.json.JSONObject
import java.util.UUID

internal suspend fun ProfileAdministration.accessCommand(op: String, params: JSONObject = JSONObject(),
                                                        mutation: Boolean = true, operationId: UUID? = null) =
    request("access", op, JSONObject().put("params", params), mutation, operationId = operationId)

internal suspend fun ProfileAdministration.accessRows(id: String? = null) =
    readAccessPages(id) { op, params -> accessCommand(op, params, false) }

internal data class InvitationSnapshot(val rows: List<JSONObject>, val status: JSONObject?, val complete: Boolean = true)

internal fun Throwable.accessBindingFailed() = this is AdministrationError && code in setOf(
    "admin_route_changed", "identity_changed", "identity_unavailable")

internal suspend fun readInvitationSnapshot(
    accessV1: Boolean,
    clients: suspend () -> List<JSONObject>,
    fetch: suspend (String, JSONObject) -> JSONObject
): InvitationSnapshot {
    suspend fun load(retryExpired: Boolean): InvitationSnapshot {
        val original = clients()
        if (!accessV1) return InvitationSnapshot(original, null)
        // A missing summary must not prevent owners of older servers from managing invitations.
        val status = try { fetch("status", JSONObject()) }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (failure: Exception) {
            if (failure.accessBindingFailed() || retryExpired && (failure as? AdministrationError)?.code == "snapshot_expired") throw failure
            null
        }
        return try {
            val snapshot = if (status?.flag("snapshot_v1") == true) status.getString("snapshot") else null
            val routes = readAccessPages(null, snapshot, fetch)
            InvitationSnapshot(mergeAccessRows(original, routes), status)
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (failure: Exception) {
            if (failure.accessBindingFailed() || retryExpired && (failure as? AdministrationError)?.code == "snapshot_expired") throw failure
            InvitationSnapshot(original, status, complete = false)
        }
    }
    return try { load(retryExpired = true) }
    catch (failure: AdministrationError) {
        if (failure.code != "snapshot_expired") throw failure
        // Discard all rows, the cursor and the summary before the single retry.
        load(retryExpired = false)
    }
}

internal suspend fun readAccessPages(id: String?, snapshot: String? = null, fetch: suspend (String, JSONObject) -> JSONObject): List<JSONObject> {
    val rows = mutableListOf<JSONObject>()
    val params = JSONObject().put("id", id).put("snapshot", snapshot)
    val cursors = mutableSetOf<String>()
    do {
        val result = fetch(if (id == null) "list" else "devices", params)
        if (snapshot != null && result.optString("snapshot") != snapshot) throw AdministrationError("snapshot_expired")
        val records = result.getJSONArray("rows")
        repeat(records.length()) { rows.add(records.getJSONObject(it)) }
        if (result.isNull("next")) break
        val next = result.getString("next")
        check(records.length() > 0 && rows.last().getString("id") == next)
        check(cursors.size < 512 && next.isNotBlank() && cursors.add(next))
        params.put("after", next)
    } while (true)
    check(rows.distinctBy { it.getString("id") }.size == rows.size)
    return rows
}

internal class AccessDraft {
    var issuedAt: Long? = null
    var expanded by mutableStateOf(false)
    var protocol by mutableStateOf("miga")
    var mirror by mutableStateOf<String?>(null)
    var transitMode by mutableStateOf(TransitMode.AUTO)
    var transitEditedRevision by mutableStateOf<Long?>(null)
    var transitDetail by mutableStateOf<JSONObject?>(null)
    var transitLegacyConfirmed by mutableStateOf(false)
    var transitChange by mutableStateOf<TransitChange?>(null)
    var transitConflict by mutableStateOf(false)
    var transitNotice by mutableStateOf("")
    var showTransitDetails by mutableStateOf(false)
    var timed by mutableStateOf(false)
    var changed by mutableStateOf(false)
    var attempt by mutableStateOf<JSONObject?>(null)
    var devices by mutableStateOf<List<JSONObject>?>(null)
    var router by mutableStateOf(false)
    var deviceName by mutableStateOf("Keenetic")
}

internal suspend fun issueAccess(context: Context, controller: ProfileAdministration,
                                model: MigaViewModel, mirror: AdministrationCard?, fields: JSONObject,
                                form: AccessDraft, journal: AccessJournal, days: String, status: JSONObject,
                                begin: () -> Unit, rememberAttempt: (JSONObject?) -> Unit): JSONObject {
    fields.remove("one_time")
    fields.put("protocol", form.protocol)
    if (form.mirror != mirror?.id) throw AdministrationError("entry_incompatible")
    if (mirror != null) fields.put("mirror_ip", mirror.address)

    val previous = withContext(Dispatchers.IO) { journal.load() }
    if (previous?.getString("id") != form.attempt?.getString("id"))
        throw AdministrationError("access_incomplete")
    val origin = controller.currentRemovalRoute()
    val initiator = origin.initiator
    if (previous != null && previous.has("initiator") && previous.getString("initiator") != initiator)
        throw AdministrationError("admin_retry_mismatch")
    if (previous != null && previous.has("command_binding") && previous.getString("command_binding") != origin.commandBinding)
        throw AdministrationError("admin_retry_mismatch")
    if (previous != null) {
        val original = previous.getJSONObject("params")
        val changed = original.optLong("limit") != fields.optLong("limit") ||
            listOf("name", "role", "protocol", "mirror_ip").any { original.opt(it) != fields.opt(it) }
        if (changed || (original.optLong("expires_at") > 0) != (fields.optLong("expires_at") > 0) ||
            fields.optLong("expires_at") > 0 && previous.getString("days") != days)
            throw AdministrationError("admin_retry_mismatch")
    }
    val persistedPlan = previous?.optJSONObject("transport")?.let(TransitIssuePlan::decode)
    if (previous != null && persistedPlan?.targetV2 == true) {
        if (previous.getJSONObject("params").opt("mirror_ip") != mirror?.address)
            throw AdministrationError("entry_incompatible")
        val id = UUID.fromString(previous.getString("id")).accessId()
        recoverTransitIssue(id) { controller.transit("status", it) }?.let { return it }
    }

    suspend fun issue(entry: ProfileAdministration?): JSONObject {
        val attempt = previous ?: JSONObject().put("id", UUID.randomUUID().toString())
            .put("params", fields).put("mirror", mirror?.id).put("days", days)
        val mirrorRoute = entry?.currentRemovalRoute()
        val mirrorInitiator = mirrorRoute?.initiator
        if (previous == null) attempt.put("initiator", initiator).put("command_binding", origin.commandBinding)
            .put("mirror_initiator", mirrorInitiator).put("mirror_binding", mirrorRoute?.commandBinding)
        else if (attempt.has("mirror_initiator") && attempt.getString("mirror_initiator") != mirrorInitiator)
            throw AdministrationError("admin_retry_mismatch")
        if (attempt.has("mirror_binding") && attempt.getString("mirror_binding") != mirrorRoute?.commandBinding)
            throw AdministrationError("admin_retry_mismatch")
        val operation = UUID.fromString(attempt.getString("id"))
        val params = attempt.getJSONObject("params")
        if (params.opt("mirror_ip") != mirror?.address) throw AdministrationError("entry_incompatible")
        val remote = entry?.accessCommand("status", mutation = false)
        suspend fun clear() {
            withContext(Dispatchers.IO) { journal.clear() }
            form.attempt = null
            rememberAttempt(null)
        }
        val plan = if (previous != null) persistedPlan
        else entry?.let {
            val selected = TransitIssuePlan.choose(form.transitMode, controller.transitCapabilities(), it.transitCapabilities())
            attempt.put("transport", selected.encode())
            selected
        }
        return runAccessAttempt(operation, params, previous != null, status, remote,
            begin = {
                currentCoroutineContext().ensureActive()
                begin()
                if (previous == null) withContext(NonCancellable + Dispatchers.IO) { journal.save(attempt) }
                form.attempt = attempt
                rememberAttempt(attempt)
            },
            clear = { clear() },
            deferCleanup = { binding -> withContext(NonCancellable + Dispatchers.IO) { journal.defer(attempt, binding) } }
        ) { peer, op, payload, request ->
            suspend fun call(onMirror: Boolean, command: String, data: JSONObject, requestId: UUID?): JSONObject {
                val side = if (onMirror) checkNotNull(entry) else controller
                return side.accessCommand(command, data, mutation = requestId != null && command != "transport_v2",
                    operationId = requestId)
            }
            if (plan == null) call(peer, op, payload, request)
            else runTransitIssueStep(plan, peer, op, payload, request, ::call)
        }
    }
    if (mirror == null) return issue(null)
    return withEntry(context, model, mirror) { entry -> issue(entry) }
}

internal suspend fun withEntry(context: Context, model: MigaViewModel, mirror: AdministrationCard,
                               action: suspend (ProfileAdministration) -> JSONObject): JSONObject {
    val identity = checkNotNull(mirror.identity)
    suspend fun issue(route: AdministrationRoute, valid: () -> Boolean): JSONObject {
        val caps = route.request(UUID.randomUUID(), JSONObject().put("operation", "capabilities"), valid)
        if (!caps.optBoolean("access_v1") || caps.optInt("management") != 1)
            throw AdministrationError("entry_incompatible")
        val access = AdministrationAccess(route = route)
        val entry = ProfileAdministration(model.adminOperations, { access }, { mirror }) { valid() }
        return action(entry)
    }
    val grant = mirror.grants.firstOrNull { !it.awg && !it.pinned && !it.requiresInvitation }
    var entered = false
    if (grant != null) try {
        return model.withEntryGrant(grant, identity) { route, valid ->
            entered = true
            issue(route, valid)
        }
    } catch (failure: CancellationException) { throw failure }
    catch (failure: Exception) {
        if (entered || mirror.ssh.none { it.confirmedIdentity == identity && it.credentialRef != null }) throw failure
    }
    val endpoint = mirror.ssh.firstOrNull { it.confirmedIdentity == identity && it.credentialRef != null }
        ?: throw AdministrationError("entry_incompatible")
    val password = withContext(Dispatchers.IO) {
        ProtectedFiles(context, "vps-ssh", "miga_vps_ssh_v1")
            .read(checkNotNull(endpoint.credentialRef), endpoint.credentialContext(endpoint.pin))
    }
    val connection = VpsAccess.connect(endpoint.host, endpoint.port, endpoint.user, endpoint.pin,
        password, endpoint.readMirror(context)) {}
    try {
        return issue(AdministrationRoute.Ssh(endpoint, connection, identity)) {
            connection.connected && connection.identity == identity
        }
    } finally { connection.close() }
}

internal data class AwgPorts(val v2: Int, val v31: Int) {
    init {
        if (v2 !in 1..65535 || v31 !in 1..65535 || v2 == v31) throw AdministrationError("invalid_port")
    }
    fun params(before: AwgPorts? = null): JSONObject = JSONObject().put("awg2", v2).put("awg31", v31).apply {
        if (before != null) put("expected_awg2", before.v2).put("expected_awg31", before.v31)
    }
    companion object {
        fun read(reply: JSONObject) = AwgPorts(reply.getInt("awg2"), reply.getInt("awg31"))
    }
}

internal val JSONObject.isTransit get() = !isNull("target_ip")

internal data class TransitInvitation(val title: String, val description: String)

internal fun JSONObject.transitInvitation(now: Long): TransitInvitation? {
    if (!isTransit) return null
    val status = when {
        flag("revoked") -> "Транзит закрыт. Ждём подтверждения второго сервера."
        optInt("disabled") != 0 || optBoolean("disabled") -> "Отключено"
        optLong("expires_at") in 1..now -> "Срок истёк"
        !optBoolean("issued", true) -> "Настройка не завершена"
        else -> "Действует"
    }
    val active = metric("active").replaceFirstChar { it.uppercaseChar() }
    val protocol = protocolTitle(getString("protocol"))
    return TransitInvitation(getString("name") + " — Зеркало " + getString("target_ip"),
        "$status · $protocol\n" + if (getString("protocol") == "miga") "Подключено $active / " + metric("limit") else awgCount())
}

internal fun JSONObject.isOwnAccess(client: String?): Boolean =
    !isTransit && client != null && (optString("id") == client || optString("client_id") == client)

internal fun List<JSONObject>.sessionClient(id: String): JSONObject? =
    firstOrNull { !it.isTransit && (it.opt("client_id") as? String ?: it.optString("id")) == id }

internal fun mergeAccessRows(clients: List<JSONObject>, routes: List<JSONObject>): List<JSONObject> {
    val rows = clients.toMutableList()
    val index = clients.mapIndexed { position, client -> client.getString("id") to position }.toMap()
    for (route in routes) {
        val position = if (route.isTransit) null else (route.opt("client_id") as? String)?.let { index[it] }
        if (position == null) rows.add(route)
        else {
            val client = clients[position]
            val merged = JSONObject(client.toString())
            for (key in route.keys()) {
                if (key == "role" && client.has(key)) continue
                merged.put(key, route.get(key))
            }
            rows[position] = merged
        }
    }
    check(rows.distinctBy { it.getString("id") }.size == rows.size)
    return rows
}
