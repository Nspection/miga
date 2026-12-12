package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

internal class RoutingListsRepositoryTest {
    private val fixture = RoutingListsGoldenFixture
    private val original = StoredSettings(SettingsCodec.encode(fixture.compiledDocument()),
        routing = RoutingListsCodec.encode(fixture.library()))
    private val editor = SettingsEditor(object : SecretStore {
        override suspend fun put(ref: String, keys: InvitationSecret) = error("unexpected")
        override suspend fun get(ref: String): InvitationSecret {
            val profile = fixture.saved().profiles.single { it.secretRef == ref }
            return InvitationSecret(testInvitation(profile.address))
        }
        override suspend fun delete(ref: String) = error("unexpected")
    }).apply { load(this@RoutingListsRepositoryTest.original) }

    @Test fun switchingIsStagedAndDiscardable() = runBlocking {
        assertTrue(editor.switchRouting().sameRoutes(fixture.saved()))
        assertTrue(editor.hasChanges)
        assertEquals(fixture.library().lists, editor.read().library?.lists)
        editor.discard()
        assertEquals(original, editor.read())
        assertFalse(editor.hasChanges)
    }

    @Test fun ordinaryEditsStaySeparateAfterSwitchAndRestart() = runBlocking {
        val changed = editor.switchRouting().copy(assignments = emptyMap())
        editor.write(SettingsCodec.encode(changed), changed.full)
        assertEquals(fixture.compiledDocument(), editor.switchRouting())
        original.checkWrite(editor.read().decode(), editor.read().routing)
        editor.load(editor.read())
        assertTrue(changed.sameRoutes(editor.switchRouting()))
        assertEquals(fixture.library().lists, editor.read().library?.lists)
    }

    @Test fun compiledRoutesCannotBeOverwrittenOrDetached() = runBlocking {
        val repository = SettingsRepository(editor, editor) { false }
        assertTrue(runCatching { repository.assignPackage("org.example.test", fixture.SECOND) }.isFailure)
        assertTrue(runCatching { original.checkWrite(original.decode().withoutProfile(fixture.SECOND)) }.isFailure)
        assertEquals(original, editor.read())
    }

    @Test fun staleFlatRoutesAreRecompiledBeforeBuildingTheVpnSession() = runBlocking {
        editor.load(original.copy(document = SettingsCodec.encode(fixture.saved())))
        val repository = SettingsRepository(editor, editor) { false }
        val installed = setOf("org.example.legacy", "com.openai.chatgpt")
        val compiled = repository.snapshot(installed, true)
        assertEquals(fixture.compiledDocument().assignments, compiled.assignments)
        assertEquals(2, compiled.domainRules.size)
        assertEquals(1, compiled.ipv4Rules.size)
        repository.setFullMode(true)
        val full = repository.snapshot(installed, true)
        assertEquals(CaptureMode.FULL_PUBLIC_IPV4, full.captureMode)
        assertTrue(full.assignments.isEmpty() && full.domainRules.isEmpty() && full.ipv4Rules.isEmpty())
        repository.setFullMode(false)
        editor.switchRouting()
        val ordinary = repository.snapshot(installed, true)
        assertEquals(fixture.saved().assignments, ordinary.assignments)
        assertEquals(1, ordinary.domainRules.size)
    }

    @Test fun interruptedCommitAndConcurrentLibraryAreDetected() = runBlocking {
        val store = object : SettingsStore {
            var saved = original
            var failBeforeWrite = true
            override suspend fun read() = saved
            override suspend fun write(document: String, full: FullPreferences) = error("must write atomically")
            override suspend fun writeRouting(document: String, full: FullPreferences, theme: ThemeChoice?,
                                              expected: String?, routing: String) {
                check(expected == saved.routing)
                if (failBeforeWrite) error("before commit")
                saved = saved.copy(document = document, full = full, routing = routing)
                error("after commit")
            }
        }
        val repository = SettingsRepository(store, editor) { false }
        editor.switchRouting()
        suspend fun apply() = repository.applyPackage(editor.changes(), draft = editor.read(), expectedRouting = original.routing)
        assertTrue(runCatching { apply() }.isFailure)
        assertEquals(original, store.saved)
        store.failBeforeWrite = false
        store.saved = original.copy(routing = RoutingListsCodec.encode(fixture.library().copy(seeded = false)))
        assertTrue(runCatching { apply() }.isFailure)
        store.saved = original
        assertTrue(apply().sameRoutes(fixture.saved()))
        assertEquals(editor.read(), store.saved)
    }

    @Test fun fullModePreservesLibraryBytes() = runBlocking {
        val repository = SettingsRepository(editor, editor) { false }
        repository.setFullMode(true)
        assertEquals(original.routing, editor.read().routing)
        repository.setFullMode(false)
        assertEquals(original.routing, editor.read().routing)
        assertTrue(original.decode().sameRoutes(editor.read().decode()))
    }
}
