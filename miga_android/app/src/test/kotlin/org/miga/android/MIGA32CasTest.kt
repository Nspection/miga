package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * MIGA-32 §3.5: a persisted write is guarded by the expected document read before it.
 * A concurrent rename/log/access/Apply write must survive and the stale writer must fail
 * with SettingsConflictException instead of silently overwriting it.
 */
class MIGA32CasTest {
    private class CasStore : SettingsStore {
        var value: String? = null
        var full = FullPreferences()
        var routing: String? = null
        /** Fires once at the moment just before a compare-and-swap write is validated. */
        var concurrent: (suspend () -> Unit)? = null

        override suspend fun read() = StoredSettings(value, full, routing = routing)
        override suspend fun write(document: String, full: FullPreferences) {
            this.value = document
            this.full = full
        }
        override suspend fun write(document: String, full: FullPreferences, theme: ThemeChoice?) = write(document, full)
        override suspend fun writeExpected(expected: StoredSettings, document: String, full: FullPreferences, theme: ThemeChoice?) {
            val hook = concurrent
            if (hook != null) {
                concurrent = null
                hook()
            }
            val current = read()
            if (current.document != expected.document || current.full != expected.full || current.routing != expected.routing)
                throw SettingsConflictException()
            write(document, full, theme)
        }
    }

    private class Secrets : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun put(ref: String, keys: InvitationSecret) {
            require(ref !in values)
            values[ref] = keys
        }
        override suspend fun get(ref: String) = values[ref] ?: throw SecretUnavailable()
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    private class Journal : AccessJournalStore {
        val entries = linkedMapOf<String, AccessJournalEntry>()
        override fun readAll(): List<AccessJournalEntry> = entries.values.toList()
        override fun save(entry: AccessJournalEntry) { entries[entry.operationId] = entry }
        override fun remove(operationId: String) { entries.remove(operationId) }
    }

    private suspend fun fixture(): Triple<CasStore, Secrets, SettingsRepository> {
        val store = CasStore()
        val secrets = Secrets()
        val repo = SettingsRepository(store, secrets) { false }
        val a = repo.saveProfile(null, "A", "8.8.8.8", "12000", "12000", InvitationSecret(testInvitation())).profiles.single()
        repo.configureRouting(a.id, true)
        return Triple(store, secrets, repo)
    }

    private suspend fun renamed(store: CasStore, name: String) {
        val current = store.read().decode()
        store.value = SettingsCodec.encode(current.copy(profiles = current.profiles.map { it.copy(name = name) }))
    }

    @Test fun staleMetadataWriteIsRejectedAndConcurrentRenameSurvives() = runBlocking {
        val (store, _, repo) = fixture()
        val a = store.read().decode().profiles.single()
        store.concurrent = { renamed(store, "Переименовано параллельно") }
        var conflict = false
        try {
            repo.saveProfile(a.id, "Старое имя", a.address, "12000", "12000", null)
        } catch (_: SettingsConflictException) {
            conflict = true
        }
        assertTrue("a stale write must fail the expected-document check", conflict)
        assertEquals("the concurrent rename must survive", "Переименовано параллельно", store.read().decode().profiles.single().name)
    }

    @Test fun concurrentRenameIsNotLostByAccessCommitAndRetryKeepsBoth() = runBlocking {
        val (store, secrets, repo) = fixture()
        val journal = Journal()
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val access = AccessOperations(repo, journal)
        store.concurrent = { renamed(store, "Новое имя") }

        var conflict = false
        try {
            access.importInvitation(editor, null, "B", testInvitation("9.9.9.9"))
        } catch (_: SettingsConflictException) {
            conflict = true
        }
        assertTrue("the access commit must not overwrite a concurrent metadata write", conflict)
        val afterConflict = store.read().decode()
        assertEquals("Новое имя", afterConflict.profiles.single { it.id == store.read().decode().profiles.first().id }.name)
        assertFalse("the conflicted access must not leave a profile", afterConflict.profiles.any { it.name == "B" })
        assertEquals("the conflicted access must not leak its credential", 1, secrets.values.size)
        assertTrue(journal.readAll().any { it.state == AccessJournalState.FAILED })

        // The caller re-reads the fresh state and retries: both the rename and the access stay.
        editor.load(store.read())
        access.importInvitation(editor, null, "B", testInvitation("9.9.9.9"))
        val after = store.read().decode()
        assertEquals("Новое имя", after.profiles.first { it.name == "Новое имя" }.name)
        assertTrue(after.profiles.any { it.name == "B" && !it.enabled && !it.requiresInvitation })
        assertEquals(2, secrets.values.size)
        assertTrue(journal.readAll().any { it.state == AccessJournalState.COMPLETED })
    }

    @Test fun concurrentChangeDuringApplyIsNotOverwritten() = runBlocking {
        val (store, secrets, repo) = fixture()
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        SettingsRepository(editor, editor) { false }.setProtocolLimit(ProtocolLimit.V30)
        val changes = editor.changes()
        store.concurrent = { renamed(store, "Во время применения") }
        var conflict = false
        try {
            repo.applyPackage(changes, allowDuringSession = true, draft = editor.read(),
                expectedRouting = editor.originalRouting)
        } catch (_: SettingsConflictException) {
            conflict = true
        }
        assertTrue("Apply must fail the expected-document check instead of overwriting", conflict)
        val after = store.read().decode()
        assertEquals("Во время применения", after.profiles.single().name)
        assertEquals("the stale draft must not be persisted over the concurrent write", ProtocolLimit.Automatic, after.protocolLimit)
        assertTrue("the draft stays available for correction", editor.networkChanged)
    }
}
