package org.miga.android

import org.junit.Assert.*
import org.junit.Test
import org.json.JSONObject
import java.util.Base64
import java.util.UUID
import javax.crypto.spec.SecretKeySpec

class Access37Test {
    private fun encode(bytes: ByteArray) = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    private fun envelope(body: JSONObject) = "miga37:" + encode(body.toString().toByteArray())
    private fun pinned(): ServerQr {
        val inner = invitationFields(testInvitation("8.8.8.8", 12000, 12002))
            .put("client_id", encode("MIGA16".encodeToByteArray() + ByteArray(10)))
        return parseServerQr(envelope(JSONObject().put("protocol", "miga").put("mirror_port", 41000)
            .put("invitation", "miga2:" + encode(inner.toString().toByteArray()))))
    }

    @Test fun claimPreservesEntryAndOverridesLocalChoice() {
        val qr = pinned()
        assertTrue(qr.needsClaim)
        val bound = boundAdminInvitation(qr, SecretKeySpec(ByteArray(32), "HmacSHA256"))
        assertTrue(bound.deviceBound)
        assertEquals(41000, bound.entryPort)
        assertEquals(qr.address, bound.address)
        val input = ImportInvitation("Server", qr, InvitationOrigin.ADMINISTRATION, mirrorId = "obsolete")
        val plan = planInvitation(input, bound, SavedSettings(), emptyMap(), emptySet(), null)
        assertNull(plan.mirrorFor(true))
        assertNull(plan.validateMirrors(plan.before))
        assertThrows(BoundInvitation::class.java) { bound.requireShareable() }
    }

    @Test fun protocolAndPortCannotBeDowngraded() {
        val body = JSONObject().put("protocol","awg31").put("port",49201).put("host","8.8.8.8")
            .put("id","0".repeat(32)).put("pinned",true).put("activation","a".repeat(43))
            .put("certificate_sha256","b".repeat(64))
        val qr = parseServerQr(envelope(body))
        assertTrue(qr.awg && qr.pinned)
        assertEquals("AmneziaWG 3.1", qr.protocolLabel)
        assertThrows(IllegalArgumentException::class.java) { parseServerQr(envelope(body.put("protocol","awg30"))) }
        assertThrows(IllegalArgumentException::class.java) { parseServerQr(envelope(body.put("protocol","awg2").put("port",0))) }
    }

    @Test fun routesMergeByClientAndKeepOwnAccessProtected() {
        val client = JSONObject().put("id", "admin").put("revision", 2).put("role", "admin")
        val route = JSONObject().put("id", "route").put("client_id", "admin").put("revision", 3)
        val merged = mergeAccessRows(listOf(client), listOf(route)).single()
        assertTrue(merged.isOwnAccess("admin"))
        assertFalse(merged.isOwnAccess(null))
        assertEquals("route", merged.getString("id"))
        assertEquals(3, merged.getInt("revision"))
        assertEquals("admin", merged.getString("role"))
        assertEquals("admin", client.getString("id"))
    }

    @Test fun sessionUsesClientIdAfterRouteMerge() {
        val direct = JSONObject().put("id", "direct").put("name", "Local")
        val client = JSONObject().put("id", "client").put("name", "Mobile")
        val route = JSONObject().put("id", "route").put("client_id", "client")
        val rows = mergeAccessRows(listOf(client, direct), listOf(route))
        assertEquals("Mobile", rows.sessionClient("client")?.getString("name"))
        assertEquals("Local", rows.sessionClient("direct")?.getString("name"))
        assertNull(rows.sessionClient("route"))
    }

    @Test fun portsValidateAndUseExpectedPair() {
        val next = AwgPorts(50000, 50001)
        val params = next.params(AwgPorts(49200,49201))
        assertEquals(49200, params.getInt("expected_awg2"))
        assertEquals(49201, params.getInt("expected_awg31"))
        assertEquals(next, AwgPorts.read(params))
        assertThrows(AdministrationError::class.java) { AwgPorts(0, 12345) }
        assertThrows(AdministrationError::class.java) { AwgPorts(12345,12345) }
        val args = adminCliArguments(UUID.randomUUID(), JSONObject().put("scope","access")
            .put("operation","set_ports").put("params",params))
        assertTrue("set_ports" in args && "50000" !in args)
    }

    @Test fun fixedProfilesCannotBeMirrorsAfterRestart() {
        val id = UUID.randomUUID().toString()
        val profile = ServerProfile(id,"Pinned","8.8.8.8",12000,12002,id,pinned = true)
        val saved = SavedSettings(profiles = listOf(profile))
        val restored = SettingsCodec.decode(SettingsCodec.encode(saved))
        assertEquals(saved, restored)
        assertTrue(restored.vpnMirrorOptions(null, "1.1.1.1").isEmpty())
    }
}
