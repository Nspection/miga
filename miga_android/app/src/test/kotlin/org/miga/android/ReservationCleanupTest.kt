package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class ReservationCleanupTest {
    private val binding = "a".repeat(64)
    private val id = "1".repeat(32)
    private fun side(mode: String) = JSONObject().put("id", id).put("found", true).put("mode", mode)
        .put("target_ip", "2.2.2.2").put("mirror_ip", "1.1.1.1").put("binding", binding)
        .put("issued", false).put("revoked", 0).put("pending", 0).put("revision", 7)
    private val target = side("target").put("revoked", 1).put("proof", "abcd")
    private val mirror = side("mirror").put("proof", "ef01")
    private val writes = mutableListOf<String>()
    private var denied = false
    private var breakAfterCancel = false
    private var breakAfterConfirm = false
    private var falseAck = false

    private fun reconcile() = runBlocking {
        verifyCancelledReservation(id, "2.2.2.2", "1.1.1.1", binding) { peer, op, params ->
            assertEquals(id, params.getString("id"))
            val row = if (peer) mirror else target
            if (peer && denied) throw AdministrationError("permission_denied")
            when (op) {
                "inspect" -> JSONObject(row.toString())
                "cancel" -> {
                    assertTrue(peer)
                    assertEquals(7, params.getInt("revision"))
                    writes += op
                    mirror.put("revoked", 1).put("pending", 1)
                    if (breakAfterCancel) throw IOException()
                    throw AdministrationError("mirror_cleanup_pending")
                }
                "confirm" -> {
                    writes += op
                    assertEquals(if (peer) "abcd" else "ef01", params.getString("proof"))
                    if (!falseAck) row.put("pending", 0)
                    if (breakAfterConfirm) throw IOException()
                    JSONObject().put("ok", true)
                }
                else -> error(op)
            }
        }
    }

    @Test fun lostReserveThenRightsRestoredOfflineTransit() {
        denied = true
        assertFalse(reconcile())
        assertTrue(writes.isEmpty())
        denied = false
        assertTrue(reconcile())
        assertEquals(listOf("cancel", "confirm"), writes)
        assertEquals(0, mirror.getInt("pending"))
    }

    @Test fun brokenCancelAndConfirmRepliesResumeWithoutSecondCancel() {
        breakAfterCancel = true
        assertFalse(reconcile())
        breakAfterCancel = false
        breakAfterConfirm = true
        assertFalse(reconcile())
        assertTrue(reconcile())
        assertEquals(listOf("cancel", "confirm"), writes)
    }

    @Test fun okReplyWithoutReleasedResourcesDoesNotComplete() {
        falseAck = true
        assertFalse(reconcile())
        assertEquals(1, mirror.getInt("pending"))
        falseAck = false
        assertTrue(reconcile())
    }

    @Test fun wrongBindingOrReplacementOrIssuedRouteNeverModified() {
        mirror.put("binding", "b".repeat(64))
        assertFalse(reconcile())
        target.put("binding", "b".repeat(64))
        assertFalse(reconcile())
        mirror.put("binding", binding).put("issued", true)
        target.put("binding", binding)
        assertFalse(reconcile())
        mirror.put("issued", false).put("target_ip", "3.3.3.3")
        assertFalse(reconcile())
        assertTrue(writes.isEmpty())
    }

    @Test fun missingProofOrPendingFlagKeepsJournal() {
        target.remove("proof")
        assertFalse(reconcile())
        mirror.remove("pending")
        assertFalse(reconcile())
        assertEquals(listOf("cancel"), writes)
    }

    @Test fun bothSidesPendingReceiveOppositeProof() {
        target.put("pending", 1)
        assertTrue(reconcile())
        assertEquals(listOf("cancel", "confirm", "confirm"), writes)
    }
}
