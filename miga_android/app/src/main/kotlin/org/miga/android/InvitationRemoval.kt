package org.miga.android

import android.content.Context
import kotlinx.coroutines.CancellationException
import org.json.JSONObject
import java.io.File
import java.util.UUID

internal const val DELETE_INVITATION = "Удалить приглашение"
private const val WAITING_SERVER = "Ждём связи с основным сервером"
private const val WAITING_PEER = "Доступ закрыт на этом сервере. Ждём подтверждения очистки второго сервера."
private const val PEER_CLOSED = "Доступ закрыт на втором сервере. Ждём связи с основным сервером."
private const val LEGACY = "Для полного удаления обновите MIGA на сервере."

internal class InvitationRemovals(context: Context, private val server: String) {
    private val ref = UUID.nameUUIDFromBytes(server.encodeToByteArray())
    private val folder = "invitation-removals/$ref"
    private val directory = File(context.noBackupFilesDir, folder)
    private val files = ProtectedFiles(context, folder, "miga_invitation_removal_v1")

    private fun ref(record: JSONObject) = UUID.nameUUIDFromBytes(
        removalKey(record.getJSONObject("row")).encodeToByteArray()).toString()

    fun load() = directory.list().orEmpty().mapNotNull { id ->
        runCatching { JSONObject(files.read(id, "$server/$id")).takeIf { ref(it) == id } }.getOrNull()
    }

    fun save(record: JSONObject) {
        val id = ref(record)
        files.put(id, "$server/$id", record.toString(), true)
    }

    fun complete(record: JSONObject) = files.delete(ref(record))

    fun prepare(row: JSONObject, name: String, initiator: String, peer: AdministrationCard?): JSONObject {
        val target = JSONObject()
        for (field in listOf("id", "revision", "role", "client_id", "issued", "revoked", "disabled",
            "expires_at", "protocol", "binding", "mirror_ip", "target_ip", "limit", "sessions",
            "active", "pending", "one_time")) {
            if (row.has(field)) target.put(field, row.get(field))
        }
        target.put("name", name)
        return JSONObject().put("operation", UUID.randomUUID().toString()).put("row", target)
            .put("legacy", UUID.randomUUID().toString()).put("peer_operation", UUID.randomUUID().toString())
            .put("initiator", initiator).put("peer", peer?.id).put("peer_key", peer?.identity?.publicKey)
            .put("status", "Удаляем приглашение…")
    }
}

internal fun removalKey(row: JSONObject): String = (if (row.has("protocol")) "access/" else "client/") + row.getString("id")

internal fun withInvitationRemovals(rows: List<JSONObject>, removals: List<JSONObject>): List<JSONObject> {
    val items = rows.associateByTo(linkedMapOf(), ::removalKey)
    for (removal in removals) {
        val row = removal.getJSONObject("row")
        if (removal.flag("closed")) items.remove(removalKey(row))
        else if (!removal.flag("stopped")) items.putIfAbsent(removalKey(row), row)
    }
    return items.values.toList()
}

private data class RemovalState(val closed: Boolean, val complete: Boolean)

internal suspend fun advanceInvitationRemoval(
    context: Context,
    model: MigaViewModel,
    controller: ProfileAdministration,
    card: AdministrationCard,
    peers: List<AdministrationCard>,
    record: JSONObject,
    save: suspend () -> Unit,
): Boolean {
    if (record.flag("stopped")) return false
    val original = record.getJSONObject("row")
    val id = original.getString("id")
    val query = JSONObject().put("id", id)
    fun operation(field: String) = UUID.fromString(record.getString(field))
    suspend fun checkpoint(name: String, value: Any) { record.put(name, value); save() }
    fun status(message: String) { record.put("status", message) }

    suspend fun removeOrdinary(): Boolean {
        val route = controller.removalRoute(record.getString("initiator"))
        suspend fun request(op: String, params: JSONObject = JSONObject(), operation: UUID? = null) =
            controller.request("client", op, params, route = route, operationId = operation)
        val features = request("capabilities")
        val target = JSONObject().put("id", id).put("revision", original.opt("revision"))
        if (features.flag("client_delete_v1")) {
            val current = request("delete_status", query)
            var state = current.getString("state")
            if (state == "existing") {
                if (!original.has("revision") || current.getLong("revision") != original.getLong("revision"))
                    throw AdministrationError("revision_conflict")
                state = request("delete", target, operation("operation")).getString("state")
            }
            record.put("closed", state == "removed" || state == "blocked")
            status("Сверяем результат удаления…")
            return state == "removed"
        }
        if (record.flag("legacy_unsupported")) {
            status(LEGACY)
            return false
        }
        if (!record.flag("legacy_accepted")) {
            try {
                checkpoint("legacy_accepted", request("revoke", target, operation("legacy")).flag("ok"))
            } catch (failure: AdministrationError) {
                if (failure.code !in setOf("client_not_found", "client_revoked", "operation_outcome_unknown")) throw failure
                checkpoint("legacy_unsupported", true)
                status(LEGACY)
                return false
            }
        }
        val cursors = mutableSetOf<String>()
        var after: String? = null
        do {
            val page = request("list", JSONObject().put("after", after))
            val rows = page.getJSONArray("clients")
            if ((0 until rows.length()).any { rows.getJSONObject(it).getString("id") == id }) {
                status(if (record.flag("legacy_accepted")) "Сверяем результат удаления…" else LEGACY)
                return false
            }
            after = if (page.isNull("next")) null else page.getString("next")
            check(after == null || (after.isNotBlank() && cursors.add(after)))
        } while (after != null)
        record.put("closed", record.flag("legacy_accepted"))
        status(LEGACY)
        return record.flag("legacy_accepted")
    }

    suspend fun apply(
        send: suspend (String, JSONObject, UUID?) -> JSONObject,
        current: JSONObject,
        expected: Long,
        request: UUID,
    ): RemovalState {
        val caps = send("status", JSONObject(), null)
        if (caps.flag("route_delete_v1")) {
            var state = send("delete_status", query, null).getString("state")
            if (state == "existing") {
                if (current.getLong("revision") != expected) throw AdministrationError("revision_conflict")
                state = send("delete", JSONObject().put("id", id).put("revision", expected), request).getString("state")
            }
            return RemovalState(state == "removed" || state == "blocked", state == "removed")
        }
        var verified = current
        if (!current.flag("revoked")) {
            if (current.getLong("revision") != expected) throw AdministrationError("revision_conflict")
            try {
                send(if (current.flag("issued")) "revoke" else "cancel",
                    JSONObject().put("id", id).put("revision", expected), request)
            } catch (failure: AdministrationError) {
                if (failure.code != "mirror_cleanup_pending") throw failure
            }
            verified = send("inspect", query, null)
        }
        return RemovalState(verified.flag("revoked"), verified.flag("revoked") && !verified.flag("pending"))
    }

    suspend fun removeRoute(): Boolean {
        var local: AdministrationRoute? = null
        suspend fun send(op: String, params: JSONObject, request: UUID?): JSONObject =
            controller.request("access", op, JSONObject().put("params", params),
                route = checkNotNull(local), operationId = request)
        val own = try {
            local = controller.removalRoute(record.getString("initiator"))
            val here = send("inspect", query, null)
            if (!here.flag("found") || here.optString("mode") != (if (original.isTransit) "mirror" else "target") ||
                (!original.isNull("binding") && original.getString("binding") != here.optString("binding")))
                throw AdministrationError("revision_conflict")
            apply(::send, here, original.getLong("revision"), operation("operation"))
        } catch (failure: CancellationException) { throw failure }
        catch (failure: Exception) {
            if ((failure as? AdministrationError)?.code in setOf("revision_conflict", "request_conflict",
                    "permission_denied", "identity_changed", "admin_route_changed")) throw failure
            local = null
            status(if (record.flag("closed")) WAITING_PEER else WAITING_SERVER)
            RemovalState(record.flag("closed"), false)
        }
        record.put("closed", own.closed)
        if (original.peerIp == null) {
            status(if (own.closed) "Доступ закрыт. Завершаем очистку на сервере." else "Сверяем результат удаления…")
            return own.complete
        }
        if (own.closed) status(WAITING_PEER)
        val peer = peers.singleOrNull {
            it.id == record.opt("peer") && it.identity?.publicKey == record.opt("peer_key") && it.address == original.peerIp
        } ?: return false
        return withEntry(context, model, peer) { remote ->
            val bound = remote.currentRemovalRoute()
            suspend fun request(op: String, params: JSONObject, id: UUID?): JSONObject =
                remote.request("access", op, JSONObject().put("params", params), route = bound, operationId = id)
            val there = request("inspect", query, null)
            if (original.isNull("binding")) {
                fun closedMirror(row: JSONObject) = row.flag("found") && row.flag("revoked") &&
                    row.optString("id") == id && row.optString("mode") == "mirror" &&
                    row.optString("mirror_ip") == peer.address && row.optString("target_ip") == card.address &&
                    (row.opt("pending") == 0 || row.opt("pending") == false)
                if (!own.closed || original.isTransit || local == null || !closedMirror(there))
                    return@withEntry JSONObject().put("complete", false)
                val receipt = request("receipt", query, null)
                if (receipt.optString("id") != id) return@withEntry JSONObject().put("complete", false)
                send("confirm", receipt, null)
                val confirmed = request("inspect", query, null)
                return@withEntry JSONObject().put("complete", own.complete && closedMirror(confirmed))
            }
            if (!there.flag("found") || !original.matchesPeer(there, card.address))
                return@withEntry JSONObject().put("complete", false)
            if (!record.has("peer_revision")) checkpoint("peer_revision", there.getLong("revision"))
            val other = apply(::request, there, record.getLong("peer_revision"), operation("peer_operation"))
            record.put("peer_closed", other.closed)
            if (own.complete && other.complete) return@withEntry JSONObject().put("complete", true)
            if (other.closed && !own.closed)
                status(PEER_CLOSED)
            if (local != null && own.closed && other.closed) {
                val newHere = send("inspect", query, null)
                val newThere = request("inspect", query, null)
                if (newHere.flag("pending") && !newThere.isNull("proof"))
                    send("confirm", JSONObject().put("id", id).put("proof", newThere.getString("proof")), null)
                if (newThere.flag("pending") && !newHere.isNull("proof"))
                    request("confirm", JSONObject().put("id", id).put("proof", newHere.getString("proof")), null)
            }
            JSONObject().put("complete", false)
        }.flag("complete")
    }

    return try {
        if (original.has("protocol")) removeRoute() else removeOrdinary()
    } catch (failure: CancellationException) { throw failure }
    catch (failure: Exception) {
        when ((failure as? AdministrationError)?.code) {
            "revision_conflict", "request_conflict", "access_update_required", "invalid_id" -> {
                status("Приглашение изменилось. Обновите список и подтвердите удаление заново.")
                record.put("stopped", true)
            }
            "permission_denied", "identity_changed" -> status(if (record.flag("closed"))
                "Доступ закрыт на этом сервере. Нет подтверждённых прав на очистку второго сервера."
            else "Нет подтверждённых прав на удаление приглашения.")
            else -> status(when {
                record.flag("closed") -> WAITING_PEER
                record.flag("peer_closed") -> PEER_CLOSED
                else -> WAITING_SERVER
            })
        }
        false
    }
}
