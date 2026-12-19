package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.util.Base64
import java.util.UUID
import javax.crypto.spec.SecretKeySpec

class AdminClaimTest {
    @Test fun previewIdentifiesServerAndConsequencesWithoutCredentials() {
        val qr = source()
        val text = administrationImportNotice(qr)
        assertTrue(text.contains(qr.address) && text.contains("Одноразовое") && text.contains("устройстве") && text.contains("сразу после"))
        assertTrue(text.contains("VPN не включится") && text.contains("Маршруты"))
        assertFalse(text.contains(qr.clientId) || text.contains(qr.invitation))
    }

    private fun encode(bytes: ByteArray) = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    private fun source(): ServerQr {
        val fields = invitationFields(testInvitation()).put("protocol", "2.0")
            .put("client_id", encode("MIGA16".encodeToByteArray() + ByteArray(10)))
        return parseServerQr("miga2:" + encode(fields.toString().encodeToByteArray()))
    }
    private fun key(value: Int) = SecretKeySpec(ByteArray(32) { value.toByte() }, "HmacSHA256")

    @Test fun lostReplyIsRecoveredByAuthenticatingNewSecretAndOnlyOnSameDevice() = runBlocking {
        var accepted: JSONObject? = null
        var claims = 0
        suspend fun send(qr: ServerQr, command: JSONObject): JSONObject {
            assertEquals("2.1", qr.protocol)
            assertEquals("client", command.getString("scope"))
            if (qr.needsClaim) {
                assertEquals("claim", command.getString("operation"))
                ++claims
                if (accepted == null) accepted = command
                throw java.io.IOException()
            }
            assertEquals("capabilities", command.getString("operation"))
            fun hex(field: String) = Base64.getUrlDecoder().decode(invitationFields(qr.invitation)
                .getString(field)).joinToString("") { "%02x".format(it) }
            val verified = accepted!!.getString("id") == hex("client_id") &&
                accepted!!.getString("secret") == hex("client_secret")
            return JSONObject().put("management", if (verified) 1 else 0)
        }
        val first = claimAdminInvitation(source(), key(1), ::send)
        assertEquals(1, claims)
        assertTrue(first.deviceBound)
        assertFalse(first.needsClaim)
        assertTrue(runCatching { first.requireShareable() }.isFailure)
        assertEquals(first, claimAdminInvitation(source(), key(1), ::send))
        assertTrue(runCatching { claimAdminInvitation(source(), key(2), ::send) }.isFailure)
    }

    @Test fun claimAcknowledgementIsInsufficientAndLegacyInvitationsBypassClaim() = runBlocking {
        val result = runCatching {
            claimAdminInvitation(source(), key(1)) { _, _ -> JSONObject().put("ok", true).put("claimed", true) }
        }
        assertTrue(result.isFailure)
        val legacy = parseServerQr(testInvitation())
        assertFalse(legacy.needsClaim)
        legacy.requireShareable()
    }

    @Test fun sshFlagIsRestrictedToIssuingAnAdministrator() {
        val command = JSONObject().put("operation", "add").put("role", "admin").put("one_time", true)
        val args = adminCliArguments(UUID.randomUUID(), command)
        assertTrue("--one-time" in args)
        assertFalse("true" in args)
        command.put("role", "user")
        assertTrue(runCatching { adminCliArguments(UUID.randomUUID(), command) }.isFailure)
    }
}
