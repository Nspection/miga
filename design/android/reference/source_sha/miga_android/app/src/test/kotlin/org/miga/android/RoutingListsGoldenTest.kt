package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Test

class RoutingListsGoldenTest {
    @Test fun compiledDocumentMatchesCommittedFixture() {
        assertEquals(RoutingListsGoldenFixture.compiledDocument(),
            SettingsCodec.decode(text("lists-android-document.b64").trim()))
    }

    @Test fun libraryStoreMatchesCommittedFixture() {
        assertEquals(text("lists-android-store.b64").trim(),
            RoutingListsCodec.encode(RoutingListsGoldenFixture.library()))
    }

    private fun text(name: String): String =
        checkNotNull(javaClass.getResourceAsStream("/$name")) { "missing fixture $name" }
            .use { it.readBytes().decodeToString() }
}
