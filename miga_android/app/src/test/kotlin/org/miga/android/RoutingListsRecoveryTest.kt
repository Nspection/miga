package org.miga.android

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.util.Base64
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.core.Ipv4Interval

/**
 * A damaged `routing_lists` value must not brick the app: the main document still opens, the VPN
 * starts on its routes, and the library bytes stay untouched until a valid library is written.
 */
class RoutingListsRecoveryTest {
    private class Store : SettingsStore {
        var document: String? = null
        var routing: String? = null
        var preferences = FullPreferences()
        var writes = 0
        override suspend fun read() = StoredSettings(document, preferences, routing)
        override suspend fun write(document: String, full: FullPreferences) {
            this.document = document
            preferences = full
            writes++
        }
        override suspend fun writeBoth(document: String, full: FullPreferences, routing: String?) {
            this.document = document
            this.routing = routing
            preferences = full
            writes++
        }
    }

    private class Secrets : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun get(ref: String): InvitationSecret = values[ref] ?: throw SecretUnavailable()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    private class Fixture {
        val store = Store()
        val secrets = Secrets()
        var sessionActive = false
        val repository = SettingsRepository(store, secrets) { sessionActive }

        suspend fun add(name: String, host: String): String {
            val profile = repository.saveProfile(null, name, host, "12000", "12000",
                InvitationSecret(testInvitation(host, 12000, 12000))).profiles.last()
            return profile.id
        }
    }

    private suspend fun configured(): Fixture {
        val fixture = Fixture()
        val first = fixture.add("Amsterdam", "8.8.8.8")
        fixture.repository.assignPackage("org.example.one", first)
        fixture.repository.saveIpv4Rule(null, first, "8.8.9.7")
        return fixture
    }

    private fun damagedLibrary(): String =
        Base64.getEncoder().encodeToString(byteArrayOf(1, 2, 3))

    private fun unsupportedLibrary(version: Int): String {
        val bytes = ByteArrayOutputStream()
        DataOutputStream(bytes).use { out ->
            out.writeInt(version)
            out.writeUTF("ORDINARY")
            out.writeBoolean(false)
            out.writeInt(0)
            out.writeInt(0)
            out.writeInt(0)
            out.writeInt(0)
        }
        return Base64.getEncoder().encodeToString(bytes.toByteArray())
    }

    private fun assertUnavailable(fixture: Fixture, damaged: String, beforeWrites: Int, beforeDocument: String?) {
        assertEquals(damaged, fixture.store.routing)
        assertEquals(beforeDocument, fixture.store.document)
        assertEquals(beforeWrites, fixture.store.writes)
        assertTrue(fixture.repository.libraryUnavailable)
        assertEquals(LISTS_UNAVAILABLE_NOTICE, fixture.repository.lastNotice)
    }

    @Test fun corruptLibraryKeepsTheAppOpenAndPreservesTheBytes() = runBlocking {
        val fixture = configured()
        val damaged = damagedLibrary()
        fixture.store.routing = damaged
        val document = fixture.store.document
        val writes = fixture.store.writes
        val loaded = fixture.repository.load()
        assertEquals(SettingsCodec.decode(document), loaded)
        assertUnavailable(fixture, damaged, writes, document)
    }

    @Test fun unsupportedLibraryVersionIsUnavailableToo() = runBlocking {
        val fixture = configured()
        val damaged = unsupportedLibrary(2)
        fixture.store.routing = damaged
        val document = fixture.store.document
        val writes = fixture.store.writes
        fixture.repository.load()
        assertUnavailable(fixture, damaged, writes, document)
    }

    @Test fun snapshotRunsOnTheMainDocumentRoutes() = runBlocking {
        val fixture = configured()
        fixture.store.routing = damagedLibrary()
        fixture.repository.load()
        val session = fixture.repository.snapshot(setOf("org.example.one"), directAvailable = true)
        assertEquals(setOf("org.example.one"), session.packages)
        assertEquals(CaptureMode.PUBLIC_IPV4_RULES, session.captureMode)
        assertEquals("8.8.9.7", Ipv4Interval.canonical(session.ipv4Rules.single().interval))
        assertNull(session.routingLists)
    }

    @Test fun ordinaryWriteKeepsTheUnreadableLibraryBytes() = runBlocking {
        val fixture = configured()
        val damaged = damagedLibrary()
        fixture.store.routing = damaged
        val loaded = fixture.repository.load()
        val id = loaded.profiles.single().id
        val writes = fixture.store.writes
        val renamed = fixture.repository.renameProfile(id, "Renamed", "8.8.8.8")
        assertEquals("Renamed", renamed.profiles.single().name)
        assertEquals(damaged, fixture.store.routing)
        assertEquals(writes + 1, fixture.store.writes)
        assertEquals("Renamed", SettingsCodec.decode(fixture.store.document).profiles.single().name)
        assertTrue(fixture.repository.libraryUnavailable)
    }

    @Test fun libraryOperationsRefuseExplicitly() = runBlocking {
        val fixture = configured()
        fixture.store.routing = damagedLibrary()
        val loaded = fixture.repository.load()
        val id = loaded.profiles.single().id
        val failure = assertThrows(IllegalArgumentException::class.java) {
            runBlocking { fixture.repository.saveDomainRule(null, id, "example.org") }
        }
        assertEquals(LISTS_UNAVAILABLE, failure.message)
        assertEquals(damagedLibrary(), fixture.store.routing)
        assertTrue(fixture.repository.libraryUnavailable)
    }

    @Test fun deletingAConnectionKeepsTheUnreadableLibraryBytes() = runBlocking {
        val fixture = configured()
        val damaged = damagedLibrary()
        fixture.store.routing = damaged
        val loaded = fixture.repository.load()
        val id = loaded.profiles.single().id
        val deleted = fixture.repository.deleteConnection(id) { true }
        assertTrue(deleted.profiles.isEmpty())
        assertEquals(damaged, fixture.store.routing)
    }

    @Test fun aValidLibraryOnTheNextLoadClearsTheState() = runBlocking {
        val fixture = configured()
        fixture.store.routing = damagedLibrary()
        fixture.repository.load()
        assertTrue(fixture.repository.libraryUnavailable)
        val valid = RoutingListsCodec.encode(RoutingLists(lists = listOf(
            NamedList(id = java.util.UUID.nameUUIDFromBytes("list/one".toByteArray()).toString(), name = "one"))))
        fixture.store.routing = valid
        val reopened = SettingsRepository(fixture.store, fixture.secrets) { false }
        val loaded = reopened.load()
        assertFalse(reopened.libraryUnavailable)
        assertNull(reopened.lastNotice)
        assertEquals(RoutesMode.ORDINARY, reopened.library.mode)
        assertEquals(1, reopened.library.lists.size)
        assertEquals(SettingsCodec.decode(fixture.store.document), loaded)
        assertEquals(valid, RoutingListsCodec.encode(reopened.library))
    }

    @Test fun aCorruptMainDocumentStillRefuses() = runBlocking {
        val fixture = configured()
        fixture.store.routing = RoutingListsCodec.encode(RoutingLists())
        val routing = fixture.store.routing
        fixture.store.document = "garbage"
        assertThrows(SettingsCorrupt::class.java) {
            runBlocking { SettingsRepository(fixture.store, fixture.secrets) { false }.load() }
        }
        assertEquals("garbage", fixture.store.document)
        assertEquals(routing, fixture.store.routing)
    }
}
