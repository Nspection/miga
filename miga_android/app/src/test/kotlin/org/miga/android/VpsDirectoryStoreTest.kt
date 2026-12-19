package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.nio.file.Files
import java.util.Base64
import java.util.UUID
import javax.crypto.spec.SecretKeySpec

class VpsDirectoryStoreTest {
    @get:Rule val temporary = TemporaryFolder()

    private val removedId = UUID.nameUUIDFromBytes("removed".encodeToByteArray()).toString()
    private val nextId = UUID.nameUUIDFromBytes("next".encodeToByteArray()).toString()
    private val original = """<?xml version='1.0' encoding='utf-8' standalone='yes' ?>
        <map><set name="$removedAdminProfilesKey"><string>$removedId</string></set>
        <string name="servers">[]</string><boolean name="grant:existing" value="true" /></map>""".trimIndent()

    @Test fun freshInstallAndValidEmptyXmlAllowFirstInvitationButLostEstablishedStoreDoesNot() {
        val files = fixture()
        assertEquals(emptyMap<String, Any>(), files.store.read())
        assertEquals(emptySet<String>(), files.store.prepareInvitation(adminInvitation()))
        assertTrue(Files.isRegularFile(files.primary))
        Files.writeString(files.primary, """<map><set name="$removedAdminProfilesKey" /></map>""")
        assertEquals(emptySet<String>(), files.store.prepareInvitation(adminInvitation()))
        Files.delete(files.primary)
        val reopened = VpsDirectoryStore(files.primary, files.witness)
        assertNull(reopened.read())
        assertThrows(AdministrationExclusionsUnavailable::class.java) { reopened.prepareInvitation(adminInvitation()) }
        assertFalse(reopened.update { it["servers"] = "[]" })
    }

    @Test fun physicalDirectoryInEitherLocationIsNeverTreatedAsEmpty() {
        for (fault in listOf("primary", "backup", "both")) {
            val files = fixture()
            if (fault == "primary" || fault == "both") {
                Files.createDirectory(files.primary)
                Files.writeString(files.primary.resolve("marker"), "physical obstacle")
            } else Files.writeString(files.primary, original)
            if (fault != "primary") {
                Files.createDirectory(files.backup)
                Files.writeString(files.backup.resolve("marker"), "physical obstacle")
            }
            assertNull("physical fault at $fault", files.store.read())
            assertThrows(AdministrationExclusionsUnavailable::class.java) { files.store.prepareInvitation(adminInvitation()) }
            assertNull(files.store.prepareInvitation(parseServerQr(testInvitation())))
            assertFalse(files.store.update { it["changed:ssh"] = "fingerprint" })
            assertTrue(Files.isRegularFile(files.witness))
            if (fault != "backup") assertEquals("physical obstacle", Files.readString(files.primary.resolve("marker")))
            if (fault != "primary") assertEquals("physical obstacle", Files.readString(files.backup.resolve("marker")))
        }
    }

    @Test fun validBackupRecoversMissingPrimaryButBrokenOrCompetingBackupBlocksWrites() {
        val files = fixture()
        Files.writeString(files.backup, original)
        assertEquals(setOf(removedId), files.store.prepareInvitation(adminInvitation()))
        saveSshDirectory(files.store, """[{"name":"a&b"}]""")
        assertFalse(Files.exists(files.backup))
        assertEquals(setOf(removedId), files.store.read()?.removedAdministrationIds())
        assertEquals("""[{"name":"a&b"}]""", files.store.read()?.get("servers"))
        val primaryBefore = Files.readString(files.primary)
        for (backup in listOf("<map", "<map />")) {
            Files.writeString(files.backup, backup)
            assertNull(files.store.read())
            assertFalse(files.store.update { it["name:ssh"] = "changed" })
            assertEquals(primaryBefore, Files.readString(files.primary))
            assertEquals(backup, Files.readString(files.backup))
        }
    }

    @Test fun staleCopiesCannotUndoAnEstablishedExclusion() {
        val files = fixture()
        Files.writeString(files.primary, original)
        assertEquals(setOf(removedId), files.store.read()?.removedAdministrationIds())
        Files.delete(files.primary)
        val outdated = "<map />"
        Files.writeString(files.backup, outdated)
        assertNull(files.store.read())
        assertThrows(AdministrationExclusionsUnavailable::class.java) { files.store.prepareInvitation(adminInvitation()) }
        assertEquals(outdated, Files.readString(files.backup))

        Files.writeString(files.backup, original)
        assertEquals(setOf(removedId), files.store.read()?.removedAdministrationIds())
        Files.delete(files.backup)
        Files.writeString(files.primary, outdated)
        assertNull(files.store.read())

        Files.writeString(files.primary, original)
        assertTrue(files.store.update { it[removedAdminProfilesKey] = emptySet<String>() })
        assertEquals(emptySet<String>(), files.store.read()?.removedAdministrationIds())
    }

    @Test fun cachedSnapshotCannotOverwriteRestoredExclusionsAndBoundProfileStaysExcluded() {
        val files = fixture()
        Files.writeString(files.primary, "<map />")
        val stale = files.store.read()
        assertEquals(emptySet<String>(), stale?.removedAdministrationIds())
        val wrongType = """<map><string name="$removedAdminProfilesKey">broken</string></map>"""
        Files.writeString(files.primary, wrongType)
        assertThrows(IllegalStateException::class.java) { saveSshDirectory(files.store, "[]", mapOf("name:ssh" to "edited")) }
        assertEquals(wrongType, Files.readString(files.primary))
        val restored = original.replace("</set>", "<string>$nextId</string></set>")
        Files.writeString(files.primary, restored)
        saveSshDirectory(files.store, "[]", mapOf("name:ssh" to "edited"))
        assertEquals(setOf(removedId, nextId), files.store.read()?.removedAdministrationIds())
        assertEquals("edited", files.store.read()?.get("name:ssh"))
        assertEquals(true, files.store.read()?.get("grant:existing"))

        val bound = boundAdminInvitation(adminInvitation(), claimKey())
        val profile = ServerProfile(removedId, "VPS", bound.address, bound.firstPort, bound.lastPort, UUID.randomUUID().toString())
        val target = VpnAdminTarget(profile.id, VpnIdentity(bound.address, bound.publicKey), bound.clientId)
        val roles = LegacyAdministrationProfiles(files.store)
        assertTrue(roles.grants(listOf(profile), mapOf(profile.id to target), emptySet(), roles.removed()).isEmpty())
        Files.writeString(files.primary, "<map")
        assertNull(roles.removed())
        assertTrue(roles.grants(listOf(profile), mapOf(profile.id to target), emptySet(), roles.removed()).isEmpty())
    }

    @Test fun unavailableStateDoesNotReachJournalOrNetworkAndRestoredStateResumesWithoutClaim() = runBlocking {
        val files = fixture()
        val source = adminInvitation()
        var prepared = 0
        var network = 0
        var claims = 0
        suspend fun resume(alreadyStarted: Boolean): ServerQr {
            val removed = files.store.prepareInvitation(source)
            prepared++
            return claimAdminInvitation(source, claimKey(), canClaim = { !alreadyStarted }) { qr, command ->
                requireAdministrationExclusions(files.store.read()?.removedAdministrationIds(), removed)
                network++
                if (command.getString("operation") == "claim") claims++
                JSONObject().put("management", if (qr.deviceBound) 1 else 0)
            }
        }
        Files.createDirectory(files.primary)
        Files.createDirectory(files.backup)
        for (started in listOf(false, true)) {
            assertTrue(runCatching { resume(started) }.exceptionOrNull() is AdministrationExclusionsUnavailable)
        }
        assertEquals(0, prepared)
        assertEquals(0, network)
        Files.delete(files.primary)
        Files.delete(files.backup)
        Files.writeString(files.primary, original)
        assertTrue(resume(true).deviceBound)
        assertEquals(1, prepared)
        assertEquals(1, network)
        assertEquals(0, claims)
        assertEquals(setOf(removedId), files.store.read()?.removedAdministrationIds())
    }

    @Test fun failureDuringRecoveryProbeIsPropagatedBeforeClaim() = runBlocking {
        var requests = 0
        val failure = runCatching {
            claimAdminInvitation(adminInvitation(), claimKey(), canClaim = { true }) { _, _ ->
                requests++
                throw AdministrationExclusionsUnavailable()
            }
        }.exceptionOrNull()
        assertTrue(failure is AdministrationExclusionsUnavailable)
        assertEquals(1, requests)
    }

    private data class Fixture(val primary: java.nio.file.Path, val backup: java.nio.file.Path,
                               val witness: java.nio.file.Path, val store: VpsDirectoryStore)

    private fun fixture(): Fixture {
        val root = temporary.newFolder().toPath()
        val primary = root.resolve("vps_directory.xml")
        val backup = root.resolve("vps_directory.xml.bak")
        val witness = root.resolve("established")
        return Fixture(primary, backup, witness, VpsDirectoryStore(primary, witness))
    }

    private fun claimKey() = SecretKeySpec(ByteArray(32) { 6 }, "HmacSHA256")

    private fun adminInvitation(): ServerQr {
        val encoder = Base64.getUrlEncoder().withoutPadding()
        val fields = invitationFields(testInvitation())
            .put("client_id", encoder.encodeToString("MIGA16".encodeToByteArray() + ByteArray(10)))
        return parseServerQr("miga2:" + encoder.encodeToString(fields.toString().encodeToByteArray()))
    }
}
