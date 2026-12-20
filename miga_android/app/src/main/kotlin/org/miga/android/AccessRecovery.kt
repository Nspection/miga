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
                val here = local.accessCommand("inspect", query, false)
                val there = remote.accessCommand("inspect", query, false)
                check(here.flag("revoked") && there.flag("revoked"))
                if (!here.flag("pending") && !there.flag("pending")) return@withEntry JSONObject().put("ok", true)
                if ((!here.flag("pending") || !there.isNull("proof")) &&
                    (!there.flag("pending") || !here.isNull("proof"))) {
                    suspend fun confirm(side: ProfileAdministration, proof: JSONObject) {
                        side.accessCommand("confirm", JSONObject().put("id", query.getString("id"))
                            .put("proof", proof.get("proof")))
                    }
                    if (here.flag("pending")) confirm(local, there)
                    if (there.flag("pending")) confirm(remote, here)
                    return@withEntry JSONObject().put("ok", true)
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

internal class AccessJournal(context: Context, private val key: String) {
    private val files = ProtectedFiles(context, "access-drafts", "miga_access_drafts_v1")
    private val ref = UUID.nameUUIDFromBytes(key.encodeToByteArray()).toString()
    fun load() = if (files.exists(ref)) JSONObject(files.read(ref, key)) else null
    fun save(value: JSONObject) = files.put(ref, key, value.toString(), true)
    fun clear() = files.delete(ref)

    // Cleanup must not occupy the single creation draft or prevent another route.
    private val cleanupFolder = "access-cleanup/$ref"
    private val cleanupDir = java.io.File(context.noBackupFilesDir, cleanupFolder)
    private val cleanup = ProtectedFiles(context, cleanupFolder, "miga_access_drafts_v1")
    fun defer(attempt: JSONObject) {
        val id = attempt.getString("id")
        val record = JSONObject().put("id", id).put("mirror", attempt.getString("mirror"))
            .put("address", attempt.getJSONObject("params").getString("mirror_ip"))
        cleanup.put(id, "$key/$id", record.toString(), true)
    }
    fun deferred() = cleanupDir.list().orEmpty().mapNotNull { id ->
        runCatching { JSONObject(cleanup.read(id, "$key/$id")) }.getOrNull()
    }
    fun complete(record: JSONObject) = cleanup.delete(record.getString("id"))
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
    val query = JSONObject().put("id", id)
    return optionalAccess {
        val target = local.accessCommand("inspect", query, false)
        check(target.flag("found") && target.flag("revoked") && target.opt("id") == id &&
            target.opt("mode") == "target" && target.opt("mirror_ip") == peer.address)
        withEntry(context, model, peer) { remote ->
            val entry = remote.accessCommand("inspect", query, false)
            check(entry.opt("found") is Boolean)
            if (entry.flag("found")) {
                check(entry.opt("id") == id && entry.opt("mode") == "mirror" &&
                    entry.opt("target_ip") == host && entry.opt("mirror_ip") == peer.address)
                check(entry.opt("issued") == false || entry.opt("issued") == 0)
                remote.stopAccess(entry, true)
            }
            JSONObject().put("ok", true)
        }.flag("ok")
    } == true
}
