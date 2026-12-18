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
        persistent.renameRuleList(list.id, "Новое")
        editor.renameSavedRuleList(list.id, "Новое")
        draft.commitRoutes(editor.read().decode(), renamed)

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
