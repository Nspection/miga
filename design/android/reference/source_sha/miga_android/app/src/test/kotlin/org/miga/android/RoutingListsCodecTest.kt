package org.miga.android

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.util.Base64
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class RoutingListsCodecTest {
    private val first = uuid("profile/1")
    private val second = uuid("profile/2")
    private val listId = uuid("list/one")
    private val secondListId = uuid("list/two")

    private fun uuid(seed: String): String = UUID.nameUUIDFromBytes(seed.toByteArray()).toString()

    private fun library() = RoutingLists(
        schemaVersion = 1,
        mode = RoutesMode.LISTS,
        seeded = true,
        lists = listOf(
            NamedList(
                id = listId, name = "openai-work", serverId = first, enabled = true,
                entries = ListEntries(
                    apps = listOf("com.openai.chatgpt", "org.example.one"),
                    ipv4 = listOf("8.8.9.0/24", "8.8.9.7"),
                    ipv6 = listOf("2001:db8::/32", "::1"),
                    domains = listOf("openai.com", "*.oaistatic.com"),
                ),
            ),
            NamedList(id = secondListId, name = "draft", enabled = false),
        ),
        ordinary = OrdinaryRoutes(
            assignments = mapOf("org.example.one" to first),
            ipv4 = listOf(SavedIpv4Rule(uuid("rule/ip/1"), first, "8.8.9.7")),
            domains = listOf(SavedDomainRule(uuid("rule/domain/1"), second, "*.example.org")),
        ),
    )

    @Test fun roundTripKeepsEveryFieldAndIsIdempotent() {
        val encoded = RoutingListsCodec.encode(library())
        val decoded = RoutingListsCodec.decode(encoded)
        assertEquals(library(), decoded)
        assertEquals(encoded, RoutingListsCodec.encode(decoded))
        assertEquals(listOf("2001:db8::/32", "::1"), decoded.lists.first().entries.ipv6)
    }

    @Test fun emptyDocumentIsOrdinaryMode() {
        assertEquals(RoutingLists(), RoutingListsCodec.decode(null))
    }

    @Test fun rejectsWrongVersion() {
        assertCorrupt(raw(list(version = 2)))
    }

    @Test fun rejectsMoreThanOneHundredLists() {
        val lists = List(101) { list() }
        assertCorrupt(raw(lists))
    }

    @Test fun rejectsMoreThanOneThousandEntriesInACategory() {
        assertCorrupt(raw(list(ipv4 = addresses(1001))))
    }

    @Test fun rejectsNonCanonicalUuid() {
        assertCorrupt(raw(list(id = "not-a-uuid")))
        assertCorrupt(raw(list(id = listId.uppercase())))
        assertCorrupt(raw(list(serverId = "not-a-uuid")))
    }

    @Test fun rejectsInvalidAndLongNames() {
        assertCorrupt(raw(list(name = "")))
        assertCorrupt(raw(list(name = "x".repeat(81))))
        assertCorrupt(raw(list(name = "bad\u0000name")))
    }

    @Test fun rejectsNonCanonicalEntriesAndDuplicates() {
        assertCorrupt(raw(list(apps = listOf("com.example.one", "com.example.one"))))
        assertCorrupt(raw(list(apps = listOf("bad package"))))
        assertCorrupt(raw(list(ipv4 = listOf("8.8.9.9/24"))))
        assertCorrupt(raw(list(ipv4 = listOf("8.8.9.7", "8.8.9.7"))))
        assertCorrupt(raw(list(domains = listOf("EXAMPLE.COM"))))
        assertCorrupt(raw(list(domains = listOf("openai.com", "openai.com"))))
        assertCorrupt(raw(list(ipv6 = listOf("2001:DB8::"))))
        assertCorrupt(raw(list(ipv6 = listOf("::1", "::1"))))
    }

    @Test fun rejectsOrdinaryRulesWithNonCanonicalValues() {
        assertCorrupt(raw(list(), ordinaryIpv4 = listOf(Triple(uuid("rule/1"), first, "8.8.9.9/24"))))
        assertCorrupt(raw(list(), ordinaryDomains = listOf(Triple(uuid("rule/1"), first, "EXAMPLE.COM"))))
        assertCorrupt(raw(list(), ordinaryAssignments = listOf("bad package" to first)))
        assertCorrupt(raw(list(), ordinaryAssignments = listOf("com.example.one" to "not-a-uuid")))
    }

    @Test fun rejectsTrailingBytesAndOversizedDocuments() {
        assertCorrupt(raw(list(trailing = 1)))
        assertCorrupt(Base64.getEncoder().encodeToString(ByteArray(1_000_001)))
    }

    @Test fun corruptRoutingOpensTheAppAndKeepsTheLibraryBytes() = runBlocking {
        val main = SettingsCodec.encode(SavedSettings())
        val damaged = raw(list(ipv4 = addresses(1001)))
        val store = Store(main, damaged)
        val repository = SettingsRepository(store, Secrets()) { false }
        val loaded = repository.load()
        assertEquals(SavedSettings(), loaded)
        assertTrue(store.read().unavailable)
        // The unreadable library is preserved byte-for-byte and the main document is not rewritten.
        assertEquals(damaged, store.routing)
        assertEquals(main, store.document)
    }

    private fun assertCorrupt(raw: String) {
        val failure = assertThrows(SettingsCorrupt::class.java) { RoutingListsCodec.decode(raw) }
        assertEquals(LISTS_CORRUPT, failure.message)
    }

    private fun addresses(count: Int): List<String> = List(count) { "8.8.${it / 256}.${it % 256}" }

    private data class RawList(
        val version: Int = 1,
        val id: String = "",
        val name: String = "list",
        val serverId: String? = null,
        val enabled: Boolean = false,
        val apps: List<String> = emptyList(),
        val ipv4: List<String> = emptyList(),
        val ipv6: List<String> = emptyList(),
        val domains: List<String> = emptyList(),
        val trailing: Int = 0,
    )

    private fun list(
        version: Int = 1,
        id: String = listId,
        name: String = "list",
        serverId: String? = null,
        enabled: Boolean = false,
        apps: List<String> = emptyList(),
        ipv4: List<String> = emptyList(),
        ipv6: List<String> = emptyList(),
        domains: List<String> = emptyList(),
        trailing: Int = 0,
    ) = RawList(version, id, name, serverId, enabled, apps, ipv4, ipv6, domains, trailing)

    private fun raw(one: RawList, ordinaryIpv4: List<Triple<String, String, String>> = emptyList(),
                    ordinaryDomains: List<Triple<String, String, String>> = emptyList(),
                    ordinaryAssignments: List<Pair<String, String>> = emptyList()): String =
        document(one.version, listOf(one), ordinaryIpv4, ordinaryDomains, ordinaryAssignments)

    private fun raw(lists: List<RawList>): String = document(1, lists)

    private fun document(version: Int, lists: List<RawList>,
                         ordinaryIpv4: List<Triple<String, String, String>> = emptyList(),
                         ordinaryDomains: List<Triple<String, String, String>> = emptyList(),
                         ordinaryAssignments: List<Pair<String, String>> = emptyList()): String {
        val bytes = ByteArrayOutputStream()
        DataOutputStream(bytes).use { out ->
            out.writeInt(version)
            out.writeUTF("ORDINARY")
            out.writeBoolean(false)
            out.writeInt(lists.size)
            lists.forEach {
                out.writeUTF(it.id)
                out.writeUTF(it.name)
                out.writeBoolean(it.serverId != null)
                it.serverId?.let(out::writeUTF)
                out.writeBoolean(it.enabled)
                write(out, it.apps)
                write(out, it.ipv4)
                write(out, it.ipv6)
                write(out, it.domains)
                repeat(it.trailing) { out.writeByte(0) }
            }
            out.writeInt(ordinaryAssignments.size)
            ordinaryAssignments.forEach { (name, id) -> out.writeUTF(name); out.writeUTF(id) }
            out.writeInt(ordinaryIpv4.size)
            ordinaryIpv4.forEach { (id, profile, expression) ->
                out.writeUTF(id); out.writeUTF(profile); out.writeUTF(expression)
            }
            out.writeInt(ordinaryDomains.size)
            ordinaryDomains.forEach { (id, profile, pattern) ->
                out.writeUTF(id); out.writeUTF(profile); out.writeUTF(pattern)
            }
        }
        return Base64.getEncoder().encodeToString(bytes.toByteArray())
    }

    private fun write(out: DataOutputStream, values: List<String>) {
        out.writeInt(values.size)
        values.forEach(out::writeUTF)
    }

    private class Store(var document: String?, var routing: String? = null) : SettingsStore {
        override suspend fun read() = StoredSettings(document, routing = routing)
        override suspend fun write(document: String, full: FullPreferences) {
            this.document = document
        }
        override suspend fun writeRouting(document: String, full: FullPreferences, theme: ThemeChoice?, expected: String?, routing: String) {
            this.document = document
            this.routing = routing
        }
    }

    private class Secrets : SecretStore {
        override suspend fun get(ref: String): InvitationSecret = throw SecretUnavailable()
        override suspend fun put(ref: String, keys: InvitationSecret) = Unit
        override suspend fun delete(ref: String) = Unit
    }
}
