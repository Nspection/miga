package org.miga.android

import android.content.Context
import java.util.UUID
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject

internal data class SiteSyncRequest(val id: String, val body: String) {
    val operationId: UUID get() = UUID(id.take(16).toULong(16).toLong(), id.takeLast(16).toULong(16).toLong())

    init {
        require(id.matches(Regex("[0-9a-f]{32}")) && body.encodeToByteArray().size in 1..16384)
    }
}

internal data class PendingSiteSync(val request: SiteSyncRequest, val unknown: Boolean = false,
                                    val legacy: Boolean = false) {
    fun encode(): String = JSONObject().put("id", request.id).put("body", request.body)
        .put("executorRestarted", unknown).toString()

    companion object {
        fun decode(raw: String): PendingSiteSync {
            val record = JSONObject(raw)
            val request = SiteSyncRequest(record.getString("id"), record.getString("body"))
            return PendingSiteSync(request, record.opt("executorRestarted") == true)
        }
    }
}

internal interface SiteSyncStorage {
    fun read(binding: String): String?
    fun put(binding: String, raw: String)
    fun clear(binding: String)
}

internal fun siteSyncReference(binding: String) = UUID.nameUUIDFromBytes(binding.encodeToByteArray()).toString()

private class ProtectedSiteSyncStorage(context: Context) : SiteSyncStorage {
    private val storage = ProtectedFiles(context, "miga-admin-mirror-sync", "miga_admin_mirror_sync_v1")

    override fun read(binding: String): String? {
        val ref = siteSyncReference(binding)
        return if (storage.exists(ref)) storage.read(ref, binding) else null
    }
    override fun put(binding: String, raw: String) = storage.put(siteSyncReference(binding), binding, raw, replace = true)
    override fun clear(binding: String) = storage.delete(siteSyncReference(binding))
}

/** The 1.3.41 admin installation is the VPN public key. Its operations have no SSH receipt. */
internal class SiteSyncJournal(
    private val storage: SiteSyncStorage,
    private val identity: VpnIdentity,
    private val previousProfile: (String) -> String?,
) {
    constructor(context: Context, identity: VpnIdentity) : this(ProtectedSiteSyncStorage(context), identity, { key ->
        context.getSharedPreferences("miga_admin_profiles", 0).getString(key, null)
    })

    private val binding = "ssh/${identity.host}/${identity.publicKey}"

    private fun legacyBinding(): String? {
        val profile = JSONObject(previousProfile(identity.publicKey) ?: return null)
        val grant = profile.getString("grant")
        check(profile.getString("installation") == identity.publicKey && grant.matches(Regex("[0-9a-f]{32}")))
        return "${identity.publicKey}/$grant"
    }

    fun read(): PendingSiteSync? = synchronized(lock) {
        storage.read(binding)?.let { return@synchronized PendingSiteSync.decode(it) }
        val old = legacyBinding() ?: return@synchronized null
        val entry = storage.read(old)?.let(PendingSiteSync::decode) ?: return@synchronized null
        if (storage.read("reviewed/$old") == entry.request.id) null else entry.copy(legacy = true)
    }

    fun begin(origin: String, channel: String, status: JSONObject): SiteSyncRequest = synchronized(lock) {
        check(read() == null)
        check(status.opt("configured") == true && status.opt("enabled") == true &&
            status.opt("origin") == origin && status.opt("channel") == channel)
        val body = JSONObject().put("origin", origin).put("channel", channel)
        mirrorArguments(body)
        val request = SiteSyncRequest(UUID.randomUUID().toString().replace("-", ""), body.toString())
        storage.put(binding, PendingSiteSync(request).encode())
        request
    }

    fun record(request: SiteSyncRequest, receipt: VpsLifecycleReceipt) = synchronized(lock) {
        val current = checkNotNull(read())
        check(!current.legacy && current.request == request)
        when {
            receipt.terminal -> storage.clear(binding)
            receipt == VpsLifecycleReceipt.UNKNOWN -> storage.put(binding, current.copy(unknown = true).encode())
            current.unknown -> storage.put(binding, current.copy(unknown = false).encode())
            else -> Unit
        }
    }

    fun acknowledgeUnknown(reviewed: PendingSiteSync) = synchronized(lock) {
        check((reviewed.legacy || reviewed.unknown) && read() == reviewed)
        // Preserve the encrypted entry for an older client. Never replay it through SSH.
        if (reviewed.legacy) storage.put("reviewed/${checkNotNull(legacyBinding())}", reviewed.request.id)
        else storage.clear(binding)
    }

    private companion object { val lock = Any() }
}

internal class MirrorSync(
    private val journal: SiteSyncJournal,
    private val status: suspend () -> JSONObject,
    private val publish: suspend (SiteSyncRequest) -> VpsLifecycleReceipt,
    private val recover: suspend (UUID) -> VpsLifecycleReceipt,
) {
    suspend fun startConfirmed(origin: String, channel: String): VpsLifecycleReceipt = withContext(Dispatchers.IO) {
        val request = journal.begin(origin, channel, status())
        publish(request).also { journal.record(request, it) }
    }

    suspend fun checkResult(pending: PendingSiteSync): VpsLifecycleReceipt = withContext(Dispatchers.IO) {
        check(!pending.legacy && journal.read() == pending)
        recover(pending.request.operationId).also { journal.record(pending.request, it) }
    }
}
