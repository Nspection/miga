package org.miga.android

import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * F-47: a v1 settings export cannot carry named lists. When the library is not empty the user must
 * confirm that lists stay on the device; cancel must not produce any bytes or open the share sheet.
 */
class PackageExportTest {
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
        val repository = SettingsRepository(store, secrets) { false }

        suspend fun add(name: String, host: String): String =
            repository.saveProfile(null, name, host, "12000", "12000",
                InvitationSecret(testInvitation(host, 12000, 12000))).profiles.last().id
    }

    private suspend fun configured(): Fixture {
        val fixture = Fixture()
        val id = fixture.add("Amsterdam", "8.8.8.8")
        fixture.repository.assignPackage("org.example.one", id)
        fixture.repository.saveDomainRule(null, id, "example.org")
        return fixture
    }

    private fun warning(result: PackageExport) =
        assertTrue("Ожидалось предупреждение о списках, получено $result", result is PackageExport.ListsConfirmation)

    private fun ready(result: PackageExport): ByteArray {
        assertTrue("Предупреждение о списках не ожидалось, получено $result", result is PackageExport.Ready)
        return (result as PackageExport.Ready).bytes
    }

    @Test fun nonEmptyOrdinaryLibraryRequiresConfirmation() = runBlocking {
        val fixture = configured()
        val id = fixture.repository.load().profiles.single().id
        fixture.repository.switchRoutesMode(RoutesMode.LISTS)
        val ordinary = fixture.repository.switchRoutesMode(RoutesMode.ORDINARY)
        assertTrue(ordinary.lists.lists.isNotEmpty())
        val routing = fixture.store.routing
        val writes = fixture.store.writes
        val request = fixture.repository.requestExport(setOf(id), emptySet())
        warning(request)
        // Отмена: байтов нет, файл не создан, оба документа не изменились.
        assertEquals(routing, fixture.store.routing)
        assertEquals(writes, fixture.store.writes)
        assertThrows(ListsExportConfirmationRequired::class.java) {
            runBlocking { fixture.repository.exportPackage(setOf(id), emptySet()) }
        }
        assertEquals(routing, fixture.store.routing)
    }

    @Test fun disabledAndUnboundListsStillRequireConfirmation() = runBlocking {
        val fixture = Fixture()
        val id = fixture.add("Amsterdam", "8.8.8.8")
        fixture.store.routing = RoutingListsCodec.encode(RoutingLists(lists = listOf(
            NamedList(id = UUID.nameUUIDFromBytes("list/draft".toByteArray()).toString(), name = "draft",
                serverId = null, enabled = false))))
        warning(fixture.repository.requestExport(setOf(id), emptySet()))
    }

    @Test fun emptyLibraryExportsWithoutWarning() = runBlocking {
        val fixture = configured()
        val id = fixture.repository.load().profiles.single().id
        val bytes = ready(fixture.repository.requestExport(setOf(id), emptySet()))
        val pack = UserPackageCodec.read(bytes.inputStream())
        assertEquals("android", pack.platform)
        assertEquals(setOf(id), pack.servers.map { it.id }.toSet())
        assertEquals(listOf("org.example.one"), pack.servers.single().apps)
        assertEquals(listOf("example.org"), pack.servers.single().domains)
    }

    @Test fun confirmedExportKeepsThePreviousV1Format() = runBlocking {
        val fixture = configured()
        val id = fixture.repository.load().profiles.single().id
        val before = ready(fixture.repository.requestExport(setOf(id), emptySet()))
        fixture.repository.switchRoutesMode(RoutesMode.LISTS)
        fixture.repository.switchRoutesMode(RoutesMode.ORDINARY)
        warning(fixture.repository.requestExport(setOf(id), emptySet()))
        val after = ready(fixture.repository.requestExport(setOf(id), emptySet(), listsConfirmed = true))
        assertArrayEquals(before, after)
        val pack = UserPackageCodec.read(after.inputStream())
        assertEquals(id, pack.routing?.primary)
        assertEquals(setOf(id), pack.servers.map { it.id }.toSet())
        assertEquals(listOf("org.example.one"), pack.servers.single().apps)
    }

    @Test fun listsModeStillRefusesExport() = runBlocking {
        val fixture = configured()
        val id = fixture.repository.load().profiles.single().id
        fixture.repository.switchRoutesMode(RoutesMode.LISTS)
        val failure = assertThrows(IllegalArgumentException::class.java) {
            runBlocking { fixture.repository.requestExport(setOf(id), emptySet()) }
        }
        assertEquals(LISTS_EXPORT_UNAVAILABLE, failure.message)
    }
}
