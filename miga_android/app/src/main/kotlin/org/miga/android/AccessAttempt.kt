package org.miga.android

import kotlinx.coroutines.CancellationException
import org.json.JSONObject
import java.util.UUID

internal class ReservationRejected(code: String, val cleanupPending: Boolean) : AdministrationError(code)

private val rejectedReservation = setOf("mirror_limit", "port_in_use", "certificate_invalid",
    "certificate_expired", "clock_skew", "route_cycle", "invalid_limit", "unsupported_protocol",
    "server_limit", "vpn_paused", "route_limit", "awg_unavailable", "awg_network_conflict", "awg_slot_limit", "transport_profile_unavailable", "transport_unavailable")

internal fun accessPhaseId(id: String, key: String): UUID =
    UUID.nameUUIDFromBytes("$id/$key".encodeToByteArray())

internal suspend fun runAccessAttempt(
    operation: UUID, params: JSONObject, resumed: Boolean, status: JSONObject, remote: JSONObject?,
    begin: suspend () -> Unit, clear: suspend () -> Unit,
    deferCleanup: suspend (String?) -> Unit,
    call: suspend (peer: Boolean, op: String, payload: JSONObject, request: UUID?) -> JSONObject
): JSONObject {
    val id = operation.toString().replace("-", "")
    val mirror = params.opt("mirror_ip") as? String
    check((mirror != null) == (remote != null))
    fun phase(key: String) = accessPhaseId(id, key)
    suspend fun inspect(peer: Boolean): JSONObject {
        val result = call(peer, "inspect", JSONObject().put("id", id), null)
        check(result.opt("found") is Boolean)
        if (result.flag("found")) {
            check(result.getString("id") == id && result.getString("mode") == if (peer) "mirror" else "target")
            if (mirror != null) check(result.opt("mirror_ip") == mirror)
        }
        return result
    }
    suspend fun preflight() {
        val count = params.getLong("limit")
        checkAccessStatus(status, count, remote != null)
        if (remote != null && (!remote.flag("preflight_v1") || !status.flag("preflight_v1")))
            throw AdministrationError("recovery_required")
        if (!status.flag("preflight_v1")) return // Direct access on a supported earlier server.
        val query = JSONObject().put("protocol", params.getString("protocol")).put("limit", count)
        val target = call(false, "preflight", query.put("mirror_ip", mirror), null)
        check(target.flag("ok"))
        if (remote == null) return
        val effective = target.getLong("effective_limit")
        check(effective > 0 && effective == if (count == 0L) target.getLong("max_sessions") else count)
        if (effective > remote.getLong("max_sessions")) throw AdministrationError("mirror_limit")
        checkAccessStatus(remote, effective, true)
        val entry = call(true, "preflight", JSONObject().put("protocol", params.getString("protocol"))
            .put("limit", effective).put("transit", true), null)
        check(entry.flag("ok") && entry.getLong("effective_limit") == effective)
        if (kotlin.math.abs(entry.getLong("server_time") - target.getLong("server_time")) > 300)
            throw AdministrationError("clock_skew")
    }
    suspend fun cancelPending(peer: Boolean, row: JSONObject) {
        if (!row.flag("found") || row.flag("revoked")) return
        check(row.opt("issued") == false || row.opt("issued") == 0)
        val revision = row.getLong("revision")
        try {
            call(peer, "cancel", JSONObject().put("id", id).put("revision", revision),
                phase("cancel/$peer/$revision"))
        } catch (failure: AdministrationError) {
            if (failure.code != "mirror_cleanup_pending") throw failure
        }
    }
    suspend fun verify(rejection: String?): Boolean {
        val reject = rejection != null
        val target = inspect(false)
        // A definite refusal of reserve cannot be turned into an unknown local
        // result just because the same credentials no longer allow mirror reads.
        suspend fun finishMirrorCancellation(): Boolean {
            val binding = target.opt("binding") as? String
            var checked = false
            try {
                checked = verifyCancelledReservation(id, target.optString("target_ip"), checkNotNull(mirror), binding) {
                    peer, op, payload ->
                    val request = when (op) {
                        "cancel" -> phase("cancel/$peer/" + payload.getLong("revision"))
                        "confirm" -> phase("confirm/$peer")
                        else -> null
                    }
                    call(peer, op, payload, request)
                }
            } finally {
                if (!checked) deferCleanup(binding)
            }
            return checked
        }
        if (remote != null && target.flag("found") && !target.flag("issued") && (reject || target.flag("revoked"))) {
            cancelPending(false, target)
            val checked = finishMirrorCancellation()
            clear()
            if (rejection != null) throw ReservationRejected(rejection, !checked)
            throw AdministrationError(if (checked) "setup_cancelled" else "setup_cleanup_pending")
        }
        val entry = if (remote != null) inspect(true) else null
        if (target.flag("issued") && !target.flag("revoked")) {
            if (entry != null && (!entry.flag("found") || entry.flag("revoked")))
                throw AdministrationError("access_incomplete")
            return true
        }
        if (entry?.flag("issued") == true && !entry.flag("revoked")) throw AdministrationError("access_incomplete")
        if (target.flag("revoked") || entry?.flag("revoked") == true || reject) {
            // Cancel the target first using its current revision. A concurrent commit wins.
            cancelPending(false, target)
            if (entry != null && !target.flag("found") && entry.flag("found")) throw AdministrationError("access_incomplete")
            val checked = entry == null || !target.flag("found") || finishMirrorCancellation()
            clear()
            if (!checked) throw AdministrationError("setup_cleanup_pending")
            if (!reject) throw AdministrationError("setup_cancelled")
            return false
        }
        return target.flag("found")
    }

    val canInspect = status.flag("recovery_v1")
    if (!resumed || (canInspect && !verify(null))) preflight()
    begin()
    var step = "create"
    suspend fun replay(): JSONObject {
        step = "create"
        val offer = call(false, step, params, operation)
        if (remote == null) return offer
        check(offer.getString("route_id") == id)
        step = "reserve"
        val reserved = call(true, step, offer, phase(step))
        check(reserved.getString("entry_ip") == mirror && reserved.getString("route_id") == id)
        step = "commit"
        return call(false, step, reserved, phase(step))
    }
    // At most one automatic replay. The encrypted journal remains until the caller has parsed the result.
    for (pass in 0..1) {
        try { return replay() }
        catch (failure: CancellationException) { throw failure }
        catch (failure: Exception) {
            if (!canInspect || failure is TransitPending) throw failure
            val code = (failure as? AdministrationError)?.code
            val rejected = (step != "commit" && code in rejectedReservation) ||
                (step == "reserve" && code == "permission_denied")
            val recorded = verify(code.takeIf { rejected })
            if (!recorded || pass == 1) throw failure
        }
    }
    error("Unreachable")
}
