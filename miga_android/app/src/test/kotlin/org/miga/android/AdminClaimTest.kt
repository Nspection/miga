package org.miga.android

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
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
        val admin = ImportInvitation("VPS", qr, InvitationOrigin.ADMINISTRATION)
        val text = planInvitation(admin, qr, SavedSettings(), emptyMap(), emptySet(), null).description
        assertTrue(text.contains(qr.address) && text.contains("Одноразовый") && text.contains("этому устройству"))
        assertTrue(text.contains("Администрирование"))
        assertFalse(text.contains("Мои серверы"))
        assertFalse(text.contains(qr.clientId) || text.contains(qr.invitation))
    }

    private fun encode(bytes: ByteArray) = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    private fun source(): ServerQr {
        val fields = invitationFields(testInvitation()).put("protocol", "2.0")
            .put("client_id", encode("MIGA16".encodeToByteArray() + ByteArray(10)))
        return parseServerQr("miga2:" + encode(fields.toString().encodeToByteArray()))
    }
    private fun key(value: Int) = SecretKeySpec(ByteArray(32) { value.toByte() }, "HmacSHA256")

    @Test fun readerDeliversMirrorRefusalsToTheCallerBeforeAndAfterCleanup() = runBlocking {
        for (reason in listOf(1, 2)) {
            val state = AdministrationReaderState()
            val failure = SshMirrorFailure(mirrorLimitMessage(reason))
            val reader = launch(Dispatchers.IO) { state.read { throw failure } }
            reader.join()
            assertFalse(reader.isCancelled)
            for (active in listOf(true, false)) {
                val error = assertThrows(SshMirrorFailure::class.java) { state.requireActive(active) }
                assertSame(failure, error)
                assertTrue(error.message.orEmpty().contains("зеркала"))
            }
        }
    }

    @Test fun readerKeepsCancellationAndOrdinaryDisconnectSeparate() = runBlocking {
        val state = AdministrationReaderState()
        val cancelled = CancellationException("cancelled")
        assertSame(cancelled, runCatching { state.read { throw cancelled } }.exceptionOrNull())
        state.read { throw java.io.IOException() }
        assertNull(state.refusal)
        assertEquals("Соединение с сервером закрыто",
            assertThrows(IllegalStateException::class.java) { state.requireActive(false) }.message)
    }

    @Test fun busyMirrorNeverTriggersAClaimAndPreservesAnUncertainOutcome() = runBlocking {
        val failure = SshMirrorFailure(mirrorLimitMessage(2))
        for (started in listOf(false, true)) {
            val operations = mutableListOf<String>()
            val result = runCatching {
                claimAdminInvitation(source(), key(1), canClaim = { !started }) { _, command ->
                    operations.add(command.getString("operation"))
                    throw failure
                }
            }
            assertEquals(listOf("capabilities"), operations)
            val error = result.exceptionOrNull()
            if (started) {
                assertTrue(error is UnconfirmedInvitationClaim)
                assertTrue(error?.message.orEmpty().contains(mirrorLimitMessage(2)))
            } else assertSame(failure, error)
        }
    }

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
            val verified = accepted?.getString("id") == hex("client_id") &&
                accepted?.getString("secret") == hex("client_secret")
            return JSONObject().put("management", if (verified) 1 else 0)
        }
        val first = claimAdminInvitation(source(), key(1), canClaim = { claims == 0 }, request = ::send)
        assertEquals(1, claims)
        assertTrue(first.deviceBound)
        assertFalse(first.needsClaim)
        assertTrue(runCatching { first.requireShareable() }.isFailure)
        assertEquals(first, claimAdminInvitation(source(), key(1), canClaim = { claims == 0 }, request = ::send))
        assertTrue(runCatching {
            claimAdminInvitation(source(), key(2), canClaim = { claims == 0 }, request = ::send)
        }.isFailure)
        assertEquals(1, claims)
    }

    @Test fun deferredAccessAndManagementArePlannedIndependentlyForEveryOrigin() {
        val pending = source()
        val bound = boundAdminInvitation(pending, key(1))
        val plain = parseServerQr(testInvitation())
        val profile = ServerProfile("existing", "VPS", bound.address, bound.firstPort, bound.lastPort, "saved",
            enabled = false, hiddenFromRoutes = true)
        val target = VpnAdminTarget(profile.id, VpnIdentity(bound.address, bound.publicKey), bound.clientId)
        for (origin in InvitationOrigin.entries) {
            val input = ImportInvitation("VPS", pending, origin)
            val fresh = planInvitation(input, bound, SavedSettings(), emptyMap(), emptySet(), null)
            assertEquals(origin == InvitationOrigin.MY_SERVERS, fresh.vpn)
            assertTrue(fresh.admin)
            val adminOnly = planInvitation(input, bound, SavedSettings(profiles = listOf(profile)),
                mapOf(profile.id to target), setOf(profile.id), null)
            assertEquals(origin == InvitationOrigin.MY_SERVERS, adminOnly.vpn)
            assertFalse(adminOnly.admin)
            val vpnOnly = planInvitation(input, bound, SavedSettings(profiles = listOf(profile.copy(hiddenFromRoutes = false))),
                mapOf(profile.id to target), emptySet(), null)
            assertFalse(vpnOnly.vpn)
            assertTrue(vpnOnly.admin)
            val other = planInvitation(input.copy(qr = plain), plain, SavedSettings(), emptyMap(), emptySet(), null)
            assertTrue(other.vpn)
            assertFalse(other.admin)
        }
    }

    @Test fun adminReplacementKeepsSelectedRowOrRetiresOnlyItsGrant() {
        val pending = source()
        val next = boundAdminInvitation(pending, key(1))
        val prior = boundAdminInvitation(pending, key(2))
        val neighboring = boundAdminInvitation(pending, key(3))
        val chosen = ServerProfile("chosen", "VPS", prior.address, prior.firstPort, prior.lastPort, "first",
            enabled = false, hiddenFromRoutes = true)
        val other = chosen.copy(id = "other", secretRef = "second")
        val targets = mapOf(
            chosen.id to VpnAdminTarget(chosen.id, VpnIdentity(prior.address, prior.publicKey), prior.clientId),
            other.id to VpnAdminTarget(other.id, VpnIdentity(neighboring.address, neighboring.publicKey), neighboring.clientId),
        )
        val input = ImportInvitation("VPS", pending, InvitationOrigin.REPLACEMENT, chosen.id)
        val saved = SavedSettings(profiles = listOf(chosen, other))
        val replaced = planInvitation(input, next, saved, targets, targets.keys, "replace-admin")
        assertEquals(chosen, replaced.target)
        assertTrue(replaced.replace && replaced.admin && !replaced.vpn)
        val split = planInvitation(input, next, saved.copy(profiles = listOf(chosen.copy(hiddenFromRoutes = false), other)),
            targets, targets.keys, "replace-admin")
        assertEquals(chosen.id, split.replaceAdministrationId)
        assertNull(split.target)
        val separate = planInvitation(input, next, saved, targets, targets.keys, "separate")
        assertNull(separate.replaceAdministrationId)
        assertNull(separate.target)
    }

    @Test fun unfinishedMarkerDoesNotResendAndOneUnreadableRecordDoesNotHideOthers() = runBlocking {
        var claims = 0
        val failed = runCatching {
            claimAdminInvitation(source(), key(1), canClaim = { false }) { _, command ->
                if (command.getString("operation") == "claim") claims++
                JSONObject().put("management", 0)
            }
        }
        assertTrue(failed.exceptionOrNull() is UnconfirmedInvitationClaim)
        assertEquals(0, claims)
        val input = ImportInvitation("Вторая операция", source(), InvitationOrigin.MY_SERVERS)
        val items = readInvitationRecovery(listOf("a", "b")) {
            if (it == "a") throw SecretUnavailable()
            ContinuingInvitation(input, null, "", "")
        }
        assertEquals(listOf("a", "b"), items.map { it.id })
        assertNull(items[0].operation)
        assertEquals(input, items[1].operation?.input)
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
