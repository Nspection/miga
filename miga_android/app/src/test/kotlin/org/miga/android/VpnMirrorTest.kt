package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.nio.ByteBuffer
import java.util.Base64
import java.util.UUID

class VpnMirrorTest {
    private val local = object : SettingsStore {
        var stored = StoredSettings(null)
        override suspend fun read() = stored
        override suspend fun write(document: String, full: FullPreferences) { stored = StoredSettings(document, full) }
    }
    private val secrets = object : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun get(ref: String) = values[ref] ?: throw SecretUnavailable()
        override suspend fun delete(ref: String) { values.remove(ref) }
    }
    private val repository = SettingsRepository(local, secrets) { false }
    private suspend fun add(name: String, host: String) =
        repository.saveProfile(null, name, host, "12000", "12000", InvitationSecret(testInvitation(host))).profiles.last()

    private fun wireVersion() = ByteBuffer.wrap(Base64.getDecoder().decode(local.stored.document)).int

    @Test fun mirrorOnlyEditPreservesCredentialsRulesAndBothModes() = runBlocking {
        val target = add("Target", "8.8.8.8")
        val jump = add("Finland", "9.9.9.9")
        val original = repository.editRules(target.id, RouteTab.DOMAINS, setOf("target.example"), true)
        val access = secrets.values.toMap()
        assertEquals(11, wireVersion())
        val routed = repository.saveMirror(target, jump.id, false)
        assertEquals(12, wireVersion())
        assertEquals(routed, repository.load())
        assertEquals(original.domainRules, routed.domainRules)
        assertEquals(access, secrets.values)
        assertFalse(sameAppliedNetwork(original, routed))
        val row = routed.profiles.first { it.id == target.id }
        assertNull(row.adminMirrorId)
        assertEquals(target, row.copy(vpnMirrorId = null))
        for (full in listOf(false, true)) {
            val source = routed.copy(full = FullPreferences(full, target.id))
            val failure = runCatching { repository.snapshot(emptySet(), true, source) }.exceptionOrNull()
            assertTrue(failure?.message.orEmpty(), failure?.message?.contains("Finland") == true)
        }
        val both = repository.saveMirror(row, jump.id, true)
        assertTrue(sameAppliedNetwork(routed, both))
        val adminOnly = repository.saveMirror(both.profiles.first { it.id == target.id }, null, false)
        assertEquals(jump.id, adminOnly.profiles.first().adminMirrorId)
        assertTrue(runCatching { repository.hiddenAdministrationSession(target.id) }.isFailure)
        assertEquals(target.address, repository.snapshot(emptySet(), true,
            adminOnly.copy(full = FullPreferences(true, target.id))).profiles.getValue(target.id).serverAddress)
        assertEquals(original, repository.saveMirror(adminOnly.profiles.first(), null, true))
        assertEquals(11, wireVersion())
    }

    @Test fun singleUseClaimStopsBeforeSendingAnything() = runBlocking {
        val mirror = add("Finland", "9.9.9.9")
        val failure = runCatching { VpnMirrorTransport.requireAvailable(mirror) }.exceptionOrNull()
        assertTrue(failure?.message?.contains("Finland") == true)
        assertFalse(repository.load().vpnMirrorOptions(null, "8.8.8.8",
            identities = mapOf(mirror.id to VpnIdentity(mirror.address, "same-key")), key = "same-key").isNotEmpty())
    }

    @Test fun importedAndDeviceIssuedAccessKeepsStableMirrorIdAndRejectsDeletedMirror() = runBlocking {
        val jump = add("Finland", "9.9.9.9")
        val qr = parseServerQr(testInvitation())
        for (origin in listOf(InvitationOrigin.MY_SERVERS, InvitationOrigin.LOCAL_ISSUE)) {
            val before = repository.load()
            val input = ImportInvitation("Target", qr, origin, mirrorId = jump.id)
            val plan = InvitationPlan(input, before, null, true, false, false, emptyList())
            val result = repository.commitInvitation(plan, qr, UUID.randomUUID().toString())
            val target = result.settings.profiles.last()
            assertEquals(jump.id, target.vpnMirrorId)
            assertFalse(target.enabled)
            assertEquals(jump.id, repository.load().profiles.last().vpnMirrorId)
            assertTrue(result.settings.vpnMirrorOptions(jump.id, jump.address).isEmpty())
            assertTrue(runCatching { repository.saveMirror(jump, target.id, false) }.isFailure)
            val editor = SettingsEditor(secrets)
            editor.load(local.read())
            val changed = editor.stageVpnReplacement(target, parseServerQr(testInvitation(first = 12001)))
            assertEquals(jump.id, changed.profiles.last().vpnMirrorId)
        }
        repository.renameProfile(jump.id, "Renamed", jump.address)
        val saved = repository.load()
        val row = saved.profiles.last()
        assertEquals("Renamed", saved.requireMirror(row.vpnMirrorId, row.id, row.address)?.name)
        val missing = saved.copy(profiles = saved.profiles - saved.profiles.first())
        assertTrue(runCatching { missing.requireMirror(row.vpnMirrorId, row.id, row.address) }.isFailure)
        assertTrue(runCatching { saved.withMirror(row.id, row.id, false) }.isFailure)
        assertTrue(runCatching { saved.withMirror(row.id, "", false) }.isFailure)
    }
}
