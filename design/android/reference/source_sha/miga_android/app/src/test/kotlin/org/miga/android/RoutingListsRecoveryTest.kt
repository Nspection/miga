package org.miga.android

import org.junit.Assert.*
import org.junit.Test

class RoutingListsRecoveryTest {
    private val fixture = RoutingListsGoldenFixture
    private val document = SettingsCodec.encode(fixture.compiledDocument())

    @Test fun corruptedOrUnsupportedLibraryLeavesFlatRoutesIntactAndBlocksOverwrite() {
        for (raw in listOf("broken", "AAAAAg==")) {
            val stored = StoredSettings(document, routing = raw)
            assertTrue(stored.unavailable)
            assertEquals(fixture.compiledDocument(), stored.decode())
            assertThrows(ListsUnavailableException::class.java) { stored.checkWrite(fixture.saved()) }
            assertEquals(raw, stored.routing)
        }
    }

    @Test fun previousVersionDataCanBeMigratedWithoutReencodingTheLibrary() {
        fun read(name: String) = checkNotNull(javaClass.getResourceAsStream("/$name")).bufferedReader().use { it.readText().trim() }
        val stored = StoredSettings(read("lists-android-document.b64"), routing = read("lists-android-store.b64"))
        assertTrue(stored.compiled)
        stored.checkWrite(stored.decode())
        val migrated = stored.copy(document = SettingsCodec.encode(stored.decode()))
        assertEquals(stored.routing, migrated.routing)
        assertEquals(stored.decode(), migrated.decode())
        assertEquals(fixture.library(), migrated.library)
        assertNotEquals(stored.document, migrated.document)
    }
}
