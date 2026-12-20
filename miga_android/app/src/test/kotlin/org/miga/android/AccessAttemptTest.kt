package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException
import java.util.UUID

class AccessAttemptTest {
    private val operation = UUID.randomUUID()
    private val id = operation.toString().replace("-", "")
    private val params = JSONObject().put("limit", 0).put("protocol", "awg31").put("mirror_ip", "1.1.1.1")
    private val status = JSONObject().put("recovery_v1", true).put("preflight_v1", true)
        .put("max_sessions", 10).put("server_time", 100)
    private val calls = mutableListOf<String>()
    private var cleared = false
    private var started = false
    private var target = false
    private var revoked = false
    private var mirror = false
    private var issued = false
    private var portBusy = false
    private var reject: String? = null
    private var deferred = false
    private var peerDenied = false
    private var reserveLost = false
    private var lost = false
    private var unavailable = false
    private val requests = mutableMapOf<String, UUID?>()

    private fun run(resume: Boolean = false, capacity: Int = 10) = runBlocking {
        runAccessAttempt(operation, params, resume, status, JSONObject(status.toString()).put("max_sessions", capacity),
            { started = true }, { cleared = true }, { deferred = true }) { peer, op, payload, request ->
            val command = JSONObject().put("scope", "access").put("operation", op).put("params", payload)
            val args = adminCliArguments(request ?: UUID.randomUUID(), command)
            assertEquals(listOf("access", op), args.take(2))
            calls += (if (peer) "mirror." else "target.") + op
            if (request != null) {
                if (op in requests) assertEquals(requests[op], request)
                requests[op] = request
            }
            when (op) {
                "preflight" -> {
                    assertFalse(started)
                    assertEquals(if (peer) 10 else 0, payload.getInt("limit"))
                    if (peer && portBusy) throw AdministrationError("port_in_use")
                    JSONObject(status.toString()).put("ok", true).put("effective_limit", 10)
                }
                "create" -> {
                    assertEquals(operation, request)
                    target = true
                    JSONObject().put("route_id", id)
                }
                "reserve" -> {
                    reject?.let { throw AdministrationError(it) }
                    if (reserveLost) throw IOException()
                    mirror = true
                    JSONObject().put("route_id", id).put("entry_ip", "1.1.1.1")
                }
                "commit" -> {
                    issued = true
                    if (lost) { lost = false; throw IOException() }
                    JSONObject().put("versioned_invitation", "restored")
                }
                "inspect" -> {
                    if (unavailable) throw IOException()
                    if (peer && peerDenied) throw AdministrationError("permission_denied")
                    JSONObject().put("found", if (peer) mirror else target || revoked).put("id", id)
                        .put("mode", if (peer) "mirror" else "target").put("issued", issued)
                        .put("revision", 7).put("mirror_ip", "1.1.1.1").put("target_ip", "2.2.2.2")
                        .put("revoked", !peer && revoked).put("pending", 0).put("binding", "a".repeat(64))
                }
                "cancel" -> {
                    assertFalse(issued)
                    assertEquals(7, payload.getInt("revision"))
                    if (peer) mirror = false else { target = false; revoked = true }
                    JSONObject().put("ok", true)
                }
                else -> error(op)
            }
        }
    }

    @Test fun zeroMeansActualTargetMaximumAndBothPortsCheckedBeforeWriting() {
        assertEquals("mirror_limit", assertThrows(AdministrationError::class.java) { run(capacity = 5) }.code)
        portBusy = true
        assertEquals("port_in_use", assertThrows(AdministrationError::class.java) { run() }.code)
        assertFalse(started)
        assertFalse(target)
    }

    @Test fun confirmedReservationRejectionReleasesTarget() {
        reject = "mirror_limit"
        assertThrows(AdministrationError::class.java) { run() }
        assertTrue(cleared)
        assertFalse(target)
        assertEquals(listOf("target.inspect", "target.cancel", "target.inspect", "mirror.inspect"), calls.takeLast(4))
    }

    private fun checkDeniedInspection(code: String) {
        reject = code
        peerDenied = true
        val outcome = assertThrows(ReservationRejected::class.java) { run() }
        assertEquals(code, outcome.code)
        assertTrue(outcome.cleanupPending)
        assertTrue(deferred)
        assertTrue(cleared)
        assertFalse(target)
        assertEquals(listOf("target.inspect", "target.cancel", "target.inspect", "mirror.inspect"), calls.takeLast(4))
    }

    @Test fun mirrorPausedBeforeReserve() = checkDeniedInspection("vpn_paused")
    @Test fun mirrorRightsLostBeforeReserve() = checkDeniedInspection("permission_denied")

    @Test fun lostReserveAndDeniedInspectionAreNotProofOfRefusal() {
        reserveLost = true
        peerDenied = true
        assertThrows(AdministrationError::class.java) { run() }
        assertTrue(target)
        assertFalse(deferred || cleared || calls.any { it.endsWith(".cancel") })
    }

    @Test fun issuedTargetSurvivesDeniedInspection() {
        issued = true
        reject = "permission_denied"
        peerDenied = true
        assertThrows(AdministrationError::class.java) { run() }
        assertTrue(target)
        assertFalse(deferred || cleared || calls.any { it.endsWith(".cancel") })
    }

    @Test fun commitResponseLostIsRecoveredWithoutRevocation() {
        lost = true
        assertEquals("restored", run().getString("versioned_invitation"))
        assertEquals(listOf("target.inspect", "mirror.inspect"), calls.drop(5).take(2))
        assertFalse(cleared)
        assertTrue(issued)
    }

    @Test fun restartAfterUnknownOutcomeKeepsJournalAndInspectsFirst() {
        lost = true
        unavailable = true
        assertThrows(IOException::class.java) { run() }
        assertFalse(cleared)
        unavailable = false
        calls.clear()
        assertEquals("restored", run(true).getString("versioned_invitation"))
        assertEquals(listOf("target.inspect", "mirror.inspect", "target.create", "mirror.reserve", "target.commit"), calls)
    }

    @Test fun dependenciesAllowedOnSsh() {
        val command = JSONObject().put("scope", "access").put("operation", "dependencies")
            .put("params", JSONObject().put("client_id", "id"))
        assertEquals("dependencies", adminCliArguments(operation, command)[1])
    }
}
