package org.miga.android

import android.content.Context
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject

internal data class SiteSyncRequest(val id: String, val body: String) {
    init {
        require(id.matches(Regex("[0-9a-f]{32}")) && body.encodeToByteArray().size in 1..16384)
    }
}

internal data class PendingSiteSync(val request: SiteSyncRequest, val executorRestarted: Boolean = false) {
    fun encode(): String = JSONObject().put("id", request.id).put("body", request.body)
        .put("executorRestarted", executorRestarted).toString()

    companion object {
        fun decode(raw: String): PendingSiteSync {
            val record = JSONObject(raw)
            val request = SiteSyncRequest(record.getString("id"), record.getString("body"))
            return PendingSiteSync(request, record.opt("executorRestarted") == true)
        }
    }
}

internal interface SiteSyncStorage {
    fun read(): String?
    fun put(raw: String)
    fun clear()
}

private class ProtectedSiteSyncStorage(context: Context, identity: VpnIdentity) : SiteSyncStorage {
    private val storage = ProtectedFiles(context, "miga-admin-mirror-sync", "miga_admin_mirror_sync_v1")
    private val binding = "ssh/" + identity.host + "/" + identity.publicKey
    private val ref = UUID.nameUUIDFromBytes(binding.encodeToByteArray()).toString()

    override fun read(): String? = if (storage.exists(ref)) storage.read(ref, binding) else null
    override fun put(raw: String) = storage.put(ref, binding, raw, replace = true)
    override fun clear() = storage.delete(ref)
}

/** Saves the command before execute, scoped to the confirmed SSH server identity. */
internal class SiteSyncJournal(private val storage: SiteSyncStorage) {
    constructor(context: Context, identity: VpnIdentity) : this(ProtectedSiteSyncStorage(context, identity))

    fun read(): PendingSiteSync? = synchronized(lock) {
        storage.read()?.let(PendingSiteSync::decode)
    }

    fun open(body: () -> String): PendingSiteSync = synchronized(lock) {
        read() ?: PendingSiteSync(SiteSyncRequest(UUID.randomUUID().toString().replace("-", ""), body())).also { storage.put(it.encode()) }
    }

    fun recordExecutorRestart(request: SiteSyncRequest, receipt: SiteSyncReceipt): PendingSiteSync = synchronized(lock) {
        require(receipt == SiteSyncReceipt.ExecutorRestarted)
        val current = checkNotNull(read())
        check(current.request == request)
        current.copy(executorRestarted = true).also { storage.put(it.encode()) }
    }

    fun finish(request: SiteSyncRequest, receipt: SiteSyncReceipt) = synchronized(lock) {
        require(receipt is SiteSyncReceipt.Completed || receipt is SiteSyncReceipt.Failed)
        if (read()?.request == request) storage.clear()
    }

    fun acknowledgeUnknown(request: SiteSyncRequest): Boolean = synchronized(lock) {
        if (read() != PendingSiteSync(request, executorRestarted = true)) return@synchronized false
        storage.clear()
        true
    }

    private companion object { val lock = Any() }
}

internal sealed interface SiteSyncReceipt {
    data class Completed(val reply: JSONObject) : SiteSyncReceipt
    data class Failed(val reason: String) : SiteSyncReceipt
    data object Accepted : SiteSyncReceipt
    data object Unknown : SiteSyncReceipt
    data object ExecutorRestarted : SiteSyncReceipt
    data object AccessDenied : SiteSyncReceipt
}

internal fun siteSyncReceipt(answer: Any): SiteSyncReceipt? {
    val receipt = answer as? JSONObject ?: return null
    return when (receipt.optString("state")) {
        "accepted" -> SiteSyncReceipt.Accepted
        "unknown" -> {
            val reply = receipt.optJSONObject("reply")
            if (reply?.opt("status") == "unknown" && reply.opt("reason") == "executor_restarted") {
                SiteSyncReceipt.ExecutorRestarted
            } else SiteSyncReceipt.Unknown
        }
        "failed" -> (receipt.optJSONObject("reply")?.opt("error") as? String)
            ?.takeIf { it.isNotBlank() }?.let { reason ->
                if (reason == "access_denied") SiteSyncReceipt.AccessDenied else SiteSyncReceipt.Failed(reason)
            }
        "", "succeeded" -> {
            val reply = try {
                confirmedSiteReply(receipt)
            } catch (_: AdminCommandFailure) {
                return null
            }
            reply.takeIf { it.opt("up_to_date") == true || (it.opt("release") as? String)?.isNotBlank() == true }
                ?.let { SiteSyncReceipt.Completed(it) }
        }
        else -> null
    }
}

/** A stopped observer can rejoin any outstanding SSH attempt; each probe uses the original command. */
internal class SiteSyncObserver(
    private val scope: CoroutineScope,
    private val execute: suspend (SiteSyncRequest) -> Any,
) {
    private var attempt: Pair<SiteSyncRequest, Deferred<SiteSyncReceipt?>>? = null

    suspend fun waitForReceipt(
        request: SiteSyncRequest,
        timeoutMillis: Long = 90_000,
        intervalMillis: Long = 2_000,
    ): SiteSyncReceipt? = withTimeoutOrNull(timeoutMillis) {
        var receipt: SiteSyncReceipt?
        do {
            val current = attempt?.let { (original, response) ->
                check(original == request)
                response
            } ?: scope.async {
                try {
                    siteSyncReceipt(execute(request))
                } catch (error: CancellationException) {
                    throw error
                } catch (error: AdminCommandFailure) {
                    SiteSyncReceipt.AccessDenied.takeIf { error.reason == "access_denied" }
                } catch (_: Exception) {
                    null
                }
            }.also { attempt = request to it }
            receipt = current.await()
            attempt = null
            if (receipt == null || receipt == SiteSyncReceipt.Accepted) delay(intervalMillis)
        } while (receipt == null || receipt == SiteSyncReceipt.Accepted)
        receipt
    }
}
