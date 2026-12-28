package org.miga.android

import android.content.Context
import kotlinx.coroutines.CancellationException
import org.json.JSONObject
import java.util.UUID

internal fun JSONObject.flag(key: String) = optBoolean(key) || optInt(key) == 1
internal val JSONObject.peerIp get() = opt(if (isTransit) "target_ip" else "mirror_ip") as? String

internal fun JSONObject.removalLabel() = when {
    !flag("issued") -> "Отменить настройку"
    isTransit -> "Удалить с зеркала"
    else -> "Отозвать доступ"
}

internal fun JSONObject.removalDetail(host: String) = getString("name") + " · " + host + "\n" + when {
    !flag("issued") -> "Доступ ещё не выдан. Освободим зарезервированные места."
    isTransit -> "На $host прекратятся подключения по этому маршруту. Другие доступы на $peerIp сохранятся."
    else -> "Все устройства по этому приглашению будут отключены. Приглашение перестанет работать."
} + if (peerIp == null) "" else " Если второй сервер недоступен, завершим синхронизацию автоматически после восстановления связи."

internal fun JSONObject.matchesPeer(remote: JSONObject, host: String): Boolean {
    val binding = opt("binding") as? String ?: return false
    return binding.matches(Regex("[a-f0-9]{64}")) && remote.opt("binding") == binding &&
        remote.opt("id") == getString("id") && remote.optString("mode") == (if (isTransit) "target" else "mirror") &&
        remote.opt("target_ip") == (if (isTransit) peerIp else host) &&
        remote.opt("mirror_ip") == (if (isTransit) host else peerIp)
}

internal suspend fun ProfileAdministration.stopAccess(row: JSONObject, cancel: Boolean) {
    if (row.flag("revoked")) return
    if (cancel && row.flag("issued")) throw AdministrationError("revision_conflict")
    val fields = JSONObject().put("id", row.getString("id")).put("revision", row.getLong("revision"))
    try {
        accessCommand(if (cancel) "cancel" else "revoke", fields)
    } catch (failure: AdministrationError) {
        if (failure.code != "mirror_cleanup_pending") throw failure
    }
}

internal suspend fun <T> optionalAccess(action: suspend () -> T): T? = try {
    action()
} catch (failure: CancellationException) { throw failure }
catch (_: Exception) { null }

// Local revocation has already succeeded. Never use an IP address alone to revoke a peer.
internal suspend fun reconcileAccess(context: Context, model: MigaViewModel, local: ProfileAdministration,
                                    host: String, row: JSONObject, entries: List<AdministrationCard>): Boolean {
    val peer = entries.singleOrNull { it.address == row.peerIp } ?: return false
    val query = JSONObject().put("id", row.getString("id"))
    return optionalAccess {
        withEntry(context, model, peer) { remote ->
            val target = if (row.isTransit) remote else local
            val mirror = if (row.isTransit) local else remote
            val other = optionalAccess { remote.accessCommand("inspect", query, false) }
            if (other != null && other.flag("found")) {
                check(row.matchesPeer(other, host))
                remote.stopAccess(other, !row.flag("issued"))
                suspend fun inspectRevoked(): Pair<JSONObject, JSONObject> {
                    val here = local.accessCommand("inspect", query, false)
                    val there = remote.accessCommand("inspect", query, false)
                    check(here.flag("found") && there.flag("found") && here.flag("revoked") && there.flag("revoked"))
                    check(here.opt("id") == row.opt("id") && here.opt("binding") == row.opt("binding") &&
                        here.opt("mode") == (if (row.isTransit) "mirror" else "target") && row.matchesPeer(there, host))
                    check(!here.isNull("pending") && !there.isNull("pending"))
                    return here to there
                }
                val (here, there) = inspectRevoked()
                if (!here.flag("pending") && !there.flag("pending")) return@withEntry JSONObject().put("ok", true)
                if ((!here.flag("pending") || !there.isNull("proof")) &&
                    (!there.flag("pending") || !here.isNull("proof"))) {
                    suspend fun confirm(side: ProfileAdministration, proof: JSONObject) {
                        side.accessCommand("confirm", JSONObject().put("id", query.getString("id"))
                            .put("proof", proof.get("proof")))
                    }
                    if (here.flag("pending")) confirm(local, there)
                    if (there.flag("pending")) confirm(remote, here)
                    val (afterLocal, afterRemote) = inspectRevoked()
                    return@withEntry JSONObject().put("ok", !afterLocal.flag("pending") && !afterRemote.flag("pending"))
                }
            }
            val receipt = mirror.accessCommand("receipt", query, false)
            check(receipt.getString("id") == query.getString("id"))
            target.accessCommand("confirm", receipt)
        }.flag("ok")
    } == true
}

internal fun invitationNameError(name: String): String? = when {
    name.toByteArray().size > 256 -> "Сократите имя до 256 байт UTF-8."
    name.isBlank() || name.any { it.isISOControl() } ||
        !Charsets.UTF_8.newEncoder().canEncode(name) -> "Введите имя без управляющих символов."
    else -> null
}

internal fun checkAccessStatus(status: JSONObject, count: Long, mirrored: Boolean) {
    if (mirrored && !status.flag("recovery_v1")) throw AdministrationError("recovery_required")
    if (status.flag("paused")) throw AdministrationError("vpn_paused")
    if (count > status.optLong("max_sessions", Long.MAX_VALUE)) throw AdministrationError("server_limit")
}

internal class AccessJournal(context: Context, private val key: String, previousKeys: Set<String> = emptySet()) {
    private val files = ProtectedFiles(context, "access-drafts", "miga_access_drafts_v1")
    private val ref = UUID.nameUUIDFromBytes(key.encodeToByteArray()).toString()
    private val references = ((previousKeys - key).associateWith {
        UUID.nameUUIDFromBytes(it.encodeToByteArray()).toString()
    } + (key to ref))
    private companion object {
        val storageLock = Any()
    }

    fun load() = synchronized(storageLock) {
        val records = references.mapNotNull { (previousKey, previousRef) ->
            if (files.exists(previousRef)) JSONObject(files.read(previousRef, previousKey)) else null
        }
        if (records.map { it.getString("id") }.distinct().size > 1) throw AdministrationError("admin_retry_mismatch")
        records.lastOrNull()
    }
    fun save(value: JSONObject) = synchronized(storageLock) { files.put(ref, key, value.toString(), true) }
    fun clear() = synchronized(storageLock) { references.values.forEach { if (files.exists(it)) files.delete(it) } }

    fun finishRemovedDraft(route: JSONObject): Boolean = synchronized(storageLock) {
        val current = load() ?: return@synchronized false
        if (current.getString("id").replace("-", "") != route.getString("id")) return@synchronized false
        if (!route.flag("issued") && !current.isNull("mirror")) defer(current, route.opt("binding") as? String)
        clear()
        true
    }

    // Cleanup must not occupy the single creation draft or prevent another route.
    private val cleanup = references.mapValues { (_, value) ->
        val folder = "access-cleanup/$value"
        java.io.File(context.noBackupFilesDir, folder) to ProtectedFiles(context, folder, "miga_access_drafts_v1")
    }
    fun defer(attempt: JSONObject, binding: String?) {
        val id = attempt.getString("id")
        val record = JSONObject().put("id", id).put("mirror", attempt.getString("mirror")).put("binding", binding)
            .put("address", attempt.getJSONObject("params").getString("mirror_ip"))
        cleanup.getValue(key).second.put(id, "$key/$id", record.toString(), true)
    }
    fun deferred() = cleanup.flatMap { (previousKey, storage) ->
        storage.first.list().orEmpty().mapNotNull { id ->
            runCatching { JSONObject(storage.second.read(id, "$previousKey/$id")) }.getOrNull()
        }
    }.distinctBy { it.getString("id") }
    fun complete(record: JSONObject) {
        val id = record.getString("id")
        cleanup.values.forEach { (_, storage) -> if (storage.exists(id)) storage.delete(id) }
    }
}

internal fun checkProfileCapacity(saved: Int, draft: Int, addsSaved: Boolean, addsDraft: Boolean) {
    check((!addsSaved || saved < 100) && (!addsDraft || draft < 100)) {
        "Достигнут лимит в 100 профилей. Удалите ненужный профиль или замените существующий."
    }
}

internal suspend fun checkDeferredCleanup(context: Context, model: MigaViewModel, local: ProfileAdministration,
                                          host: String, record: JSONObject, entries: List<AdministrationCard>): Boolean {
    val peer = entries.singleOrNull { it.id == record.getString("mirror") && it.address == record.getString("address") }
        ?: return false
    val id = UUID.fromString(record.getString("id")).toString().replace("-", "")
    return optionalAccess {
        withEntry(context, model, peer) { remote ->
            val complete = verifyCancelledReservation(id, host, peer.address, record.opt("binding") as? String) {
                onMirror, op, payload ->
                val side = if (onMirror) remote else local
                side.accessCommand(op, payload, mutation = op != "inspect")
            }
            JSONObject().put("ok", complete)
        }.flag("ok")
    } == true
}

// A successful cancel is local. Only fresh, matching tombstones establish that
// both servers have released the route, even when confirm itself returned OK.
internal suspend fun verifyCancelledReservation(
    id: String, host: String, address: String, expectedBinding: String?,
    call: suspend (onMirror: Boolean, op: String, payload: JSONObject) -> JSONObject
): Boolean = optionalAccess {
    fun query() = JSONObject().put("id", id)
    fun JSONObject.zero(key: String) = opt(key) == false || opt(key) == 0
    suspend fun inspect(peer: Boolean): JSONObject {
        val row = call(peer, "inspect", query())
        check(row.opt("found") is Boolean)
        if (row.flag("found")) {
            check(row.opt("id") == id && row.opt("target_ip") == host && row.opt("mirror_ip") == address)
            check(row.opt("mode") == (if (peer) "mirror" else "target"))
            check(row.zero("issued"))
        }
        return row
    }
    val target = inspect(false)
    check(target.flag("found") && target.flag("revoked"))
    val binding = target.opt("binding") as? String
    if (expectedBinding != null) check(binding == expectedBinding)
    val entry = inspect(true)
    if (!entry.flag("found")) return@optionalAccess target.zero("pending")
    check(binding != null && binding.matches(Regex("[0-9a-f]{64}")) && entry.opt("binding") == binding)
    if (!entry.flag("revoked")) {
        check(entry.zero("revoked"))
        try {
            call(true, "cancel", query().put("revision", entry.getLong("revision")))
        } catch (failure: AdministrationError) {
            if (failure.code != "mirror_cleanup_pending") throw failure
        }
    }
    suspend fun tombstone(peer: Boolean) = inspect(peer).also {
        check(it.flag("found") && it.flag("revoked") && it.opt("binding") == binding)
    }
    val here = tombstone(false)
    val there = tombstone(true)
    suspend fun confirm(peer: Boolean, proof: JSONObject) {
        val signed = proof.opt("proof") as? String
        check(!signed.isNullOrEmpty())
        call(peer, "confirm", query().put("proof", signed))
    }
    if (here.flag("pending")) confirm(false, there)
    if (there.flag("pending")) confirm(true, here)
    tombstone(false).zero("pending") && tombstone(true).zero("pending")
} == true
