package org.miga.android

import org.json.JSONObject

internal open class AdministrationError(val code: String) : Exception()
internal class AdministrationPreflightError(code: String, val staleSelection: Boolean = false) : AdministrationError(code)

// Only negative evidence may outlive a lost channel. Never attach the original response
// (which might contain credentials) or infer revocation from a missing row.
internal data class RevokedAccess(val route: String, val device: String? = null)

internal fun revokedAccess(op: String, params: JSONObject, response: JSONObject): Set<RevokedAccess> {
    if (response.optString("error").isNotEmpty()) return emptySet()
    val route = params.opt("id") as? String
    if (op == "revoke_device" && route != null && response.opt("ok") == true) {
        val device = params.opt("device_id") as? String ?: return emptySet()
        return setOf(RevokedAccess(route, device))
    }
    if (op != "devices" && op != "list") return emptySet()
    val rows = response.optJSONArray("rows") ?: return emptySet()
    return buildSet {
        repeat(rows.length()) { index ->
            val row = rows.optJSONObject(index) ?: return@repeat
            val id = row.opt("id") as? String ?: return@repeat
            if (!row.flag("revoked")) return@repeat
            if (op == "devices" && route != null) add(RevokedAccess(route, id))
            if (op == "list" && !row.isTransit) add(RevokedAccess(id))
        }
    }
}

// A post-dispatch failure must remain distinct from a preflight rejection for mutation journals.
internal class AdministrationTransportLost(
    val revoked: Set<RevokedAccess> = emptySet(), val denial: String? = null
) : AdministrationError("session_changed")

// A confirmed revoke is final for this device. Resolve its journal entry without
// returning any data from the stale channel or completing an unrelated mutation.
internal fun AdministrationTransportLost.revokeReceipt(command: JSONObject): JSONObject {
    if (command.opt("scope") == "access" && command.opt("operation") == "revoke_device") {
        val params = command.optJSONObject("params") ?: throw this
        val route = params.opt("id") as? String ?: throw this
        val device = params.opt("device_id") as? String ?: throw this
        if (RevokedAccess(route, device) in revoked) return JSONObject().put("ok", true)
    }
    throw this
}

internal fun verifyAdministrationTransport(before: Any, after: Any?, sameBinding: Boolean,
                                          command: JSONObject? = null, response: JSONObject? = null) {
    if (!sameBinding) throw AdministrationError("session_changed")
    if (after == null) {
        if (command?.opt("scope") == "access" && response != null) {
            val denial = response.optString("error").takeIf {
                it in setOf("permission_denied", "device_revoked", "device_not_found", "client_revoked", "route_not_found",
                    "identity_changed", "identity_unavailable", "admin_route_changed")
            }
            val revoked = revokedAccess(command.optString("operation"), command.optJSONObject("params") ?: JSONObject(), response)
            throw AdministrationTransportLost(revoked, denial)
        }
        throw AdministrationTransportLost()
    }
    if (after !== before) throw AdministrationError("session_changed")
}
