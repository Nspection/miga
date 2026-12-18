package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

/** MIGA-32 round-2 review fixes (Android F3/F4/F6/F8). */
class MIGA32Round2Test {
    private class Store : SettingsStore {
        var value: String? = null
        var full = FullPreferences()
        override suspend fun read() = StoredSettings(value, full)
        override suspend fun write(document: String, full: FullPreferences) {
            value = document
            this.full = full
        }
    }

    private class Secrets : SecretStore {
        val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun get(ref: String) = values[ref] ?: throw SecretUnavailable()
        override suspend fun delete(ref: String) { values.remove(ref) }
    }

    @Test fun ruleListRenameIsImmediateMetadataWhileCompositionStaysDraft() = runBlocking {
        val store = Store()
        val secrets = Secrets()
        val persistent = SettingsRepository(store, secrets) { false }
        val list = RuleList(UUID.randomUUID().toString(), "Старое", apps = listOf("org.example.app"))
        persistent.changeLists { it.store(list) }
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val draft = SettingsRepository(editor, editor) { false }

        val before = editor.read().decode()
        val renamed = before.copy(library = before.library.copy(lists = before.library.lists.map {
            if (it.id == list.id) it.copy(name = "Новое", domains = listOf("work.example")) else it
        }))
        // Name → durable immediately; composition → only the network draft.
        editor.submitRuleList(before, renamed, persistent, draft)

        val committed = store.read().decode().library.lists.single()
        assertEquals("Новое", committed.name)
        assertTrue("the name rename must not persist the composition", committed.domains.isEmpty())
        val pending = editor.read().decode().library.lists.single()
        assertEquals("Новое", pending.name)
        assertEquals(listOf("work.example"), pending.domains)
        assertTrue(editor.networkChanged)
        assertTrue(pendingSummary(editor.original, editor.read().decode(), false).isNotEmpty())

        // Discard rolls back only the composition; the immediately saved name stays.
        editor.discard()
        assertFalse(editor.networkChanged)
        assertEquals("Новое", editor.read().decode().library.lists.single().name)
        assertTrue(editor.read().decode().library.lists.single().domains.isEmpty())
        assertEquals("Новое", store.read().decode().library.lists.single().name)
    }

    @Test fun renamingUnsavedListStaysInDraft() = runBlocking {
        val store = Store()
        val secrets = Secrets()
        val persistent = SettingsRepository(store, secrets) { false }
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val draft = SettingsRepository(editor, editor) { false }
        val list = RuleList(UUID.randomUUID().toString(), "Первое")
        val before = draft.changeLists { it.store(list) }
        val renamed = before.copy(library = before.library.store(list.copy(name = "Второе")))

        editor.submitRuleList(before, renamed, persistent, draft)
        assertEquals("Второе", editor.read().decode().library.lists.single().name)
        assertTrue(store.read().decode().library.lists.isEmpty())
        editor.discard()
        assertTrue(editor.read().decode().library.lists.isEmpty())
    }

    @Test fun discardingProfileDeletionRestoresSavedRuleAndProfileWithVpnOff() = runBlocking {
        val a = ServerProfile(UUID.randomUUID().toString(), "A", "192.0.2.1", 443, 443, UUID.randomUUID().toString())
        val b = ServerProfile(UUID.randomUUID().toString(), "B", "192.0.2.2", 443, 443, UUID.randomUUID().toString())
        val store = Store()
        val secrets = Secrets()
        store.write(SettingsCodec.encode(SavedSettings(profiles = listOf(a, b),
            assignments = mapOf("org.example.app" to b.id))), FullPreferences())
        val editor = SettingsEditor(secrets)
        editor.load(store.read())
        val saved = editor.original
        val draft = saved.copy(assignments = emptyMap(), profiles = listOf(a, b.copy(enabled = false)))
        editor.write(SettingsCodec.encode(draft), draft.full)
        assertFalse(analyzeRemoveProfile(b.id, draft, null, false, false, saved).isNeutral)
        val persistent = SettingsRepository(store, secrets) { false }
        for (hide in listOf(false, true)) {
            val rejected = runCatching {
                persistent.removeNeutralConnection(b.id, saved, draft, hide, { null }, { false })
            }
            assertTrue(rejected.exceptionOrNull() is IllegalArgumentException)
            assertEquals(saved, store.read().decode())
        }
        SettingsRepository(editor, editor) { false }.deleteConnection(b.id) { true }
        assertTrue(editor.read().decode().profiles.none { it.id == b.id })
        editor.discard()
        assertEquals(saved, editor.read().decode())
        assertEquals(b.id, editor.read().decode().assignments["org.example.app"])
    }

    @Test fun neutralRemovalRechecksSavedAndLiveStateBeforeWriting() = runBlocking {
        val profile = ServerProfile(UUID.randomUUID().toString(), "B", "192.0.2.2", 443, 443, UUID.randomUUID().toString(), enabled = false)
        val store = Store()
        val secrets = Secrets()
        val initial = SavedSettings(profiles = listOf(profile))
        store.write(SettingsCodec.encode(initial), initial.full)
        val saved = store.read().decode()
        val persistent = SettingsRepository(store, secrets) { false }

        val changed = saved.copy(profiles = listOf(profile.copy(enabled = true)))
        store.write(SettingsCodec.encode(changed), changed.full)
        val stale = runCatching {
            persistent.removeNeutralConnection(profile.id, saved, saved, false, { null }, { false })
        }
        assertTrue(stale.exceptionOrNull() is IllegalArgumentException)
        assertEquals(changed, store.read().decode())

        store.write(SettingsCodec.encode(saved), saved.full)
        var checks = 0
        val started = runCatching {
            persistent.removeNeutralConnection(profile.id, saved, saved, false, { null }, { ++checks > 1 })
        }
        assertTrue(started.exceptionOrNull() is IllegalArgumentException)
        assertEquals(saved, store.read().decode())
    }

    @Test fun applySessionErrorClearedOnDiscard() {
        val holder = ApplySessionState()
        assertTrue(holder.tryBegin())
        holder.fail("Не удалось применить изменения")
        holder.finish()
        assertEquals("Не удалось применить изменения", holder.error.value)
        holder.clearError()
        assertTrue(holder.error.value.isEmpty())
        assertEquals(ApplyActionKind.HIDDEN, applyActionState(false, false, false, holder.error.value.isNotBlank()).kind)
    }
}
