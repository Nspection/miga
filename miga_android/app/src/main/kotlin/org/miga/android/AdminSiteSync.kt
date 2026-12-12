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

    fun encode(): String = JSONObject().put("id", id).put("body", body).toString()

    companion object {
        fun decode(raw: String): SiteSyncRequest {
            val record = JSONObject(raw)
            return SiteSyncRequest(record.getString("id"), record.getString("body"))
        }
    }
}

/** Saves the command before execute, scoped to the installation and the administrator grant. */
internal class SiteSyncJournal(context: Context, profile: AdminProfile) {
    private val storage = ProtectedFiles(context, "miga-admin-mirror-sync", "miga_admin_mirror_sync_v1")
    private val binding = profile.endpoint.installation + "/" + profile.grant
    private val ref = UUID.nameUUIDFromBytes(binding.encodeToByteArray()).toString()

    fun read(): SiteSyncRequest? = synchronized(lock) {
        if (storage.exists(ref)) SiteSyncRequest.decode(storage.read(ref, binding)) else null
    }

    fun open(body: () -> String): SiteSyncRequest = synchronized(lock) {
        read() ?: SiteSyncRequest(adminOperationId(), body()).also { storage.put(ref, binding, it.encode(), replace = false) }
    }

    fun finish(request: SiteSyncRequest) = synchronized(lock) {
        if (read() == request) storage.delete(ref)
    }

    private companion object { val lock = Any() }
}

internal sealed interface SiteSyncReceipt {
    data class Completed(val reply: JSONObject) : SiteSyncReceipt
    data class Failed(val reason: String) : SiteSyncReceipt
    data object Accepted : SiteSyncReceipt
    data object Unknown : SiteSyncReceipt
    data object AccessDenied : SiteSyncReceipt
}

internal fun siteSyncReceipt(answer: Any): SiteSyncReceipt? {
    val receipt = answer as? JSONObject ?: return null
    return when (receipt.optString("state")) {
        "accepted" -> SiteSyncReceipt.Accepted
        "unknown" -> SiteSyncReceipt.Unknown
        "failed" -> receipt.optJSONObject("reply")?.let {
            SiteSyncReceipt.Failed(it.optString("error", "invalid_response"))
        }
        "", "succeeded" -> {
            val reply = try {
                confirmedSiteReply(receipt)
            } catch (_: AdminCommandFailure) {
                return null
            }
            reply.takeIf { it.opt("up_to_date") == true || !it.optString("release").isBlank() }
                ?.let { SiteSyncReceipt.Completed(it) }
        }
        else -> null
    }
}

/** A stopped observer can rejoin any outstanding HTTPS attempt; each probe uses the original command. */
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
