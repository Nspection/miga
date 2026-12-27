package org.miga.android

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.util.UUID

internal enum class TransitMode(val wire: String, val title: String) {
    AUTO("auto", "Автоматически"), MIGA("miga", "MIGA 3.0"),
    HTTPS("https", "HTTPS (MASQUE)"), TLS("tls", "TLS 1.3");

    companion object {
        fun read(value: String) = entries.firstOrNull { it.wire == value }
    }
}

internal data class TransitEditorRefresh(val mode: TransitMode, val conflict: Boolean)

internal fun refreshTransitEditor(detail: JSONObject, choice: TransitMode, editedRevision: Long?): TransitEditorRefresh {
    val saved = checkNotNull(TransitMode.read(detail.getString("mode")))
    val revision = detail.getLong("revision")
    return if (editedRevision == null) TransitEditorRefresh(saved, false)
    else TransitEditorRefresh(choice, editedRevision != revision)
}

internal fun displayTransitEditorMode(current: TransitMode, confirmed: Boolean,
                                      pending: TransitChange?, editedRevision: Long?): TransitMode? =
    pending?.mode ?: current.takeIf { confirmed || editedRevision != null }

internal fun UUID.accessId() = toString().replace("-", "")

internal data class TransitCapabilities(val modern: Boolean, val modes: Set<TransitMode>, val upgrade: Boolean = false)

internal suspend fun readTransitCapabilities(call: suspend () -> JSONObject): TransitCapabilities {
    val result = try { call() } catch (failure: AdministrationError) {
        if (failure.code != "unknown_operation") throw failure
        return TransitCapabilities(false, emptySet())
    }
    if (result.opt("version") != 2 || !result.flag("legacy_compatible") ||
        !result.flag("automatic_intent") || !result.flag("issue_status"))
        throw AdministrationError("transport_compatibility_unknown")
    val modes = result.getJSONArray("managed_modes")
    return TransitCapabilities(true, (0 until modes.length()).mapNotNull { TransitMode.read(modes.getString(it)) }.toSet(),
        result.flag("legacy_upgrade"))
}

internal data class TransitIssuePlan(val mode: TransitMode, val targetV2: Boolean, val mirrorV2: Boolean, val managed: Boolean) {
    fun encode() = JSONObject().put("mode", mode.wire).put("target", targetV2).put("mirror", mirrorV2).put("managed", managed)

    companion object {
        fun decode(record: JSONObject) = TransitIssuePlan(checkNotNull(TransitMode.read(record.getString("mode"))),
            record.getBoolean("target"), record.getBoolean("mirror"), record.getBoolean("managed"))

        fun choose(mode: TransitMode, target: TransitCapabilities, mirror: TransitCapabilities): TransitIssuePlan {
            val managed = target.modern && mirror.modern && mode in target.modes && mode in mirror.modes
            if (mode == TransitMode.AUTO && !target.modern && !mirror.modern)
                throw AdministrationError("transport_legacy_only")
            if (mode in setOf(TransitMode.MIGA, TransitMode.HTTPS) && !managed)
                throw AdministrationError(if (!target.modern || !mirror.modern) "transport_legacy_manual"
                    else if (mode == TransitMode.HTTPS) "https_not_configured" else "transport_unavailable")
            return TransitIssuePlan(mode, target.modern, mirror.modern, managed)
        }
    }
}

internal fun transitCommand(action: String, fields: JSONObject) =
    JSONObject(fields.toString()).put("version", 2).put("action", action)

internal suspend fun ProfileAdministration.transit(action: String, fields: JSONObject, request: UUID? = null,
                                                   route: AdministrationRoute = currentRemovalRoute()) =
    this.request("access", "transport_v2", JSONObject().put("params", transitCommand(action, fields)),
        route = route, operationId = request)

internal suspend fun ProfileAdministration.transitCapabilities(id: String? = null) =
    readTransitCapabilities { accessCommand("transport_capabilities", JSONObject().put("id", id), mutation = false) }

internal class TransitPending(val partial: Boolean, val reason: String? = null) :
    AdministrationError(if (partial) "transport_partial" else "transport_result_unknown")

internal suspend fun <T : Any> waitTransit(read: suspend () -> T?): T? = withTimeoutOrNull(15_000L) {
    var interval = 250L
    while (true) {
        read()?.let { return@withTimeoutOrNull it }
        delay(interval)
        interval = (interval * 2).coerceAtMost(2_000L)
    }
    @Suppress("UNREACHABLE_CODE")
    null
}

internal suspend fun checkTransitIssue(
    id: String, commitId: UUID,
    status: suspend (JSONObject) -> JSONObject,
): JSONObject? {
    val reply = status(JSONObject().put("id", id))
    require(reply.opt("version") == 2 && reply.getString("id") == id)
    return when (reply.getString("phase")) {
        "peer_issued" -> {
            check(reply.getString("request_id") == commitId.accessId())
            status(JSONObject().put("id", id).put("recover", true)).also {
                check(it.opt("version") == 2 && it.getString("phase") == "peer_issued" && it.getString("id") == id &&
                    it.getString("request_id") == commitId.accessId() && it.getString("versioned_invitation").isNotBlank())
            }
        }
        "revoked" -> throw AdministrationError("setup_cancelled")
        "created", "commit_pending", "issued" -> null
        else -> error("Unexpected issue phase")
    }
}

internal suspend fun recoverTransitIssue(id: String, status: suspend (JSONObject) -> JSONObject): JSONObject? {
    val receipt = try { status(JSONObject().put("id", id)) }
    catch (failure: AdministrationError) {
        if (failure.code != "access_not_found") throw failure
        return null
    }
    check(receipt.opt("version") == 2 && receipt.getString("id") == id)
    if (receipt.getString("phase") !in setOf("commit_pending", "issued", "peer_issued")) return null
    val commit = accessPhaseId(id, "commit")
    check(receipt.getString("request_id") == commit.accessId())
    return waitTransit { checkTransitIssue(id, commit, status) } ?: throw TransitPending(true)
}

internal suspend fun runTransitIssueStep(
    plan: TransitIssuePlan, peer: Boolean, operation: String, params: JSONObject, request: UUID?,
    call: suspend (Boolean, String, JSONObject, UUID?) -> JSONObject
): JSONObject {
    val modern = if (peer) plan.mirrorV2 else plan.targetV2
    if (!modern || operation !in setOf("create", "reserve", "commit")) return call(peer, operation, params, request)
    val fields = JSONObject().put("params", params)
    if (operation != "commit") fields.put("mode", plan.mode.wire)
    if (operation != "create") fields.put("managed", plan.managed)
    if (operation != "commit") {
        val result = call(peer, "transport_v2", transitCommand(operation, fields), request)
        check(result.opt("version") == 2 && result.getString("mode") == plan.mode.wire)
        if (!result.flag("managed") && plan.managed) throw AdministrationError("transport_profile_unavailable")
        return result.getJSONObject(if (operation == "create") "offer" else "reservation")
    }
    val id = params.getString("route_id")
    val commitId = checkNotNull(request)
    // Check the durable receipt first. This also handles a lost or oversized commit response.
    suspend fun status(fields: JSONObject) = call(false, "transport_v2", transitCommand("status", fields), null)
    checkTransitIssue(id, commitId, ::status)?.let { return it }
    val receipt = call(false, "transport_v2", transitCommand("commit", fields), commitId)
    check(receipt.opt("version") == 2 && receipt.getString("id") == id &&
        receipt.getString("request_id") == commitId.accessId())
    return waitTransit { checkTransitIssue(id, commitId, ::status) } ?: throw TransitPending(true)
}

internal fun transitEditorRevision(detail: JSONObject, mode: TransitMode): Long? =
    detail.getLong("revision").takeIf {
        detail.getString("mode") != mode.wire || mode == TransitMode.AUTO && !detail.flag("managed")
    }

internal fun transitModeSaveRequested(detail: JSONObject?, editedRevision: Long?, conflict: Boolean, loading: Boolean): Boolean =
    editedRevision != null && detail != null && !conflict && !loading &&
        !detail.flag("pending") && detail.getLong("revision") == editedRevision

internal enum class TransitEditAction { NONE, SET_MODE, UPGRADE }

internal fun planTransitEdit(detail: JSONObject, mode: TransitMode, caps: TransitCapabilities?): TransitEditAction {
    val current = checkNotNull(TransitMode.read(detail.getString("mode")))
    if (!detail.flag("managed")) {
        val canUpgrade = caps?.upgrade == true && TransitMode.TLS in caps.modes && current in caps.modes
        if (mode == TransitMode.AUTO && canUpgrade && mode in caps.modes) return TransitEditAction.UPGRADE
        if (mode == TransitMode.MIGA || mode == TransitMode.HTTPS) {
            if (!canUpgrade) throw AdministrationError("transport_upgrade_unavailable")
            if (mode !in checkNotNull(caps).modes)
                throw AdministrationError(if (mode == TransitMode.HTTPS) "https_not_configured" else "transport_unavailable")
            return TransitEditAction.UPGRADE
        }
    }
    return if (mode == current) TransitEditAction.NONE else TransitEditAction.SET_MODE
}

internal data class TransitChange(
    val id: String, val initiator: String, val mode: TransitMode, val revision: Long,
    val request: UUID, val upgrade: Boolean, val requiresManaged: Boolean = false,
) {
    fun fields() = JSONObject().put("id", id).put("revision", revision).apply {
        if (!upgrade) put("mode", mode.wire)
    }

    fun query() = JSONObject().put("id", id).put("request", request.accessId())
    fun encode() = fields().put("mode", mode.wire).put("request", request.toString())
        .put("initiator", initiator).put("upgrade", upgrade).put("requires_managed", requiresManaged)

    companion object {
        fun decode(raw: String) = JSONObject(raw).let {
            TransitChange(it.getString("id"), it.getString("initiator"),
                checkNotNull(TransitMode.read(it.getString("mode"))), it.getLong("revision"),
                UUID.fromString(it.getString("request")), it.getBoolean("upgrade"), it.optBoolean("requires_managed"))
        }
    }
}

internal suspend fun settleTransitChange(
    change: TransitChange, resumed: Boolean,
    call: suspend (String, JSONObject, UUID?) -> JSONObject,
): JSONObject {
    suspend fun read() = call("status", change.query(), null)
    var receipt = if (resumed) try { read() } catch (failure: AdministrationError) {
        // An absent request falls through to issue status, which this route's editor may not read.
        // The same request can be replayed under the server's write authorization.
        if (failure.code == "permission_denied") null else throw failure
    } else null
    if (receipt == null || receipt.optString("phase") == "unknown") {
        receipt = call(if (change.upgrade) "upgrade" else "set_mode", change.fields(), change.request)
    }
    fun terminal(candidate: JSONObject): JSONObject? {
        check(candidate.opt("version") == 2 && candidate.getString("id") == change.id &&
            candidate.getString("request_id") == change.request.accessId())
        receipt = candidate
        return candidate.takeIf { it.getString("phase") in if (change.upgrade) setOf("managed", "cancelled")
            else setOf("peer_committed", "legacy_committed", "cancelled") }
    }
    return terminal(checkNotNull(receipt)) ?: waitTransit { terminal(read()) } ?: run {
        val last = checkNotNull(receipt)
        throw TransitPending(last.getString("phase") in setOf("prepared", "committed", "decided", "starting_managed"),
            last.opt("reason") as? String)
    }
}

internal suspend fun <T> transitReadOrNull(action: suspend () -> T): T? =
    try { action() } catch (cancelled: CancellationException) { throw cancelled }
    catch (_: Exception) { null }
