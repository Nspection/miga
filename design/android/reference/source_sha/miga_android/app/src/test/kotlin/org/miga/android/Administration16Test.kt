package org.miga.android

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class Administration16Test {
    @Test fun serverReportCannotConfirmTheReturnPathByItself() {
        val fields = JSONObject().put("received", 1)
        assertTrue(runCatching { serverProbeCounts(fields) }.isFailure)
        val (received, sent) = serverProbeCounts(fields.put("sent", 1))
        val measurement = UdpMeasurement().apply { this.sent = 1 }
        assertTrue(measurement.report(12000, received, sent).contains("обратно · 0 из 1"))
        assertTrue(runCatching { serverProbeCounts(fields.put("received", 0)) }.isFailure)
    }

    @Test fun sharedVpnNeverGainsAdminAndPendingMustBeRevoked() {
        val shared = JSONObject().put("role", "user")
        val pending = JSONObject().put("role", "admin").put("one_time", true)
        val fields = JSONObject()
        assertTrue(runCatching { applyInvitationRole(shared, true, true, fields) }.isFailure)
        assertTrue(runCatching { applyInvitationRole(pending, false, true, fields) }.isFailure)
        assertTrue(runCatching { applyInvitationRole(null, true, false, fields) }.isFailure)
        applyInvitationRole(shared, false, true, fields)
        assertTrue(fields.length() == 0)
        applyInvitationRole(null, true, true, fields)
        assertTrue(fields.getString("role") == "admin" && fields.getBoolean("one_time"))
        assertTrue(shared.getString("role") == "user")
    }

    @Test fun updatePollCarriesOnlyTheOriginalId() {
        val id = "a".repeat(32)
        val checksum = "b".repeat(64)
        val request = vpnUpdateCommand(id, checksum)
        val poll = vpnUpdateCommand(id)
        assertTrue(request.getString("sha256") == checksum)
        assertTrue(request.getString("id") == poll.getString("id"))
        assertFalse(poll.has("sha256") || poll.has("channel"))
        assertTrue(request.getString("channel") == BuildConfig.UPDATE_CHANNEL)
        assertTrue(runCatching { vpnUpdateCommand("other", checksum) }.isFailure)
    }

    @Test fun expiryUsesSecondsAndRejectsInvalidOrOverflowingDurations() {
        assertTrue(invitationExpiry("7", 100) == 604900L)
        listOf("", "0", "-1", "1.5", Long.MAX_VALUE.toString()).forEach { text ->
            assertTrue(runCatching { invitationExpiry(text, 100) }.exceptionOrNull() is AdministrationError)
        }
    }

    @Test fun selfIsMatchedBySessionIdEvenWhenClientAndNameAreShared() {
        val access = AdministrationAccess(sessionId = "one", sessionSelf = true)
        val row = JSONObject().put("client_id", "abc").put("name", "shared").put("id", "one")
        assertTrue(access.ownSession(row))
        assertFalse(access.canDisconnect(row, "abc"))
        row.put("id", "two")
        assertFalse(access.ownSession(row))
        assertTrue(access.canDisconnect(row, "abc"))
        row.put("self", true)
        assertFalse(access.canDisconnect(row, "abc"))
    }

    @Test fun olderServersProtectAllSessionsOfTheSameInvitation() {
        val access = AdministrationAccess()
        val row = JSONObject().put("client_id", "abc").put("id", "one")
        assertFalse(access.canDisconnect(row, "abc"))
        assertTrue(access.canDisconnect(row, "other"))
        assertFalse(access.vpnControl || access.removalPreview || access.siteStatus || access.restart)
    }

    @Test fun partialRemovalPreviewCannotAuthorizeFullRemoval() {
        val plan = JSONObject().put("status", "preview").put("files", JSONArray().put("/etc/miga"))
            .put("token", "a".repeat(64))
        assertFalse(validFullRemovalPlan(plan))
        plan.put("directories", JSONArray())
        assertTrue(validFullRemovalPlan(plan))
        plan.put("token", "invalid")
        assertFalse(validFullRemovalPlan(plan))
    }
}
