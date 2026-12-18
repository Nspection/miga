package org.miga.android

import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import org.junit.Assert.*
import org.junit.Test

class RuleListEditorTest {
    @Test fun replacingDomainsRetainsCatalogAndOtherCategories() {
        val list = RuleList(name = "Каталог", source = "https://example.org", remoteId = 7, version = 3,
            apps = listOf("org.example.work"), domains = listOf("old.org"), ips = listOf("9.9.9.9"))
        val draft = RuleListDraft(list)
        val invalid = previewRules(1, list.domains, "new.org\n!\n\n!", true)
        assertEquals(listOf("Строка 2 · !", "Строка 4 · !"), invalid.errors)
        assertEquals(listOf(2, 4), invalid.invalidLines)
        assertEquals(list, draft.result())
        val valid = previewRules(1, list.domains, "new.org\nNEW.ORG", true)
        draft.fields[1] = valid.next.joinToString("\n")
        assertEquals(list.copy(domains = listOf("new.org")), draft.result())
        assertEquals(1, valid.added)
        assertEquals(1, valid.removed)
    }
    @Test fun delayedWriteKeepsTheSubmittedDraftAndIgnoresStaleCompletion() {
        val editor = RuleListEditor()
        val first = RuleListDraft(RuleList(name = "Original"))
        first.name = "Edited"
        first.fields[1] = "keep.org"
        editor.draft = first
        var successes = 0
        lateinit var complete: () -> Unit
        lateinit var reject: (String) -> Unit
        editor.commit(first, { successes++ }) { done, failed -> complete = done; reject = failed }
        assertTrue(first.saving)
        editor.dismiss(first)
        assertSame(first, editor.draft)
        editor.commit(first, {}) { _, _ -> fail("Duplicate submission") }
        reject("Ошибка записи")
        assertFalse(first.saving)
        assertTrue(first.writeFailed)
        assertEquals("Ошибка записи", first.error)
        assertEquals("Edited", first.name)
        assertEquals("keep.org", first.fields[1])
        val late = complete
        editor.commit(first, { successes++ }) { done, _ -> complete = done }
        late()
        assertSame(first, editor.draft)
        assertTrue(first.saving)
        assertFalse(first.writeFailed)
        assertEquals("", first.error)
        complete()
        assertNull(editor.draft)
        assertEquals(1, successes)

        editor.draft = first
        editor.commit(first, { successes++ }) { done, _ -> complete = done }
        val other = RuleListDraft(RuleList(name = "New"))
        editor.draft = other
        complete()
        assertSame(other, editor.draft)
        assertEquals(1, successes)
    }

    @Test fun compositionShowsPausedAndDisabledOwnersSeparately() {
        val base = RoutingListsGoldenFixture.saved()
        val server = base.profiles.first()
        val list = RuleList(name = "Named", apps = listOf("org.example.legacy"))
        val library = RuleLibrary(listOf(list)).assign(server.id, list.id, true)
        fun state(manual: Boolean, lib: RuleLibrary = library, full: Boolean = false, enabled: Boolean = true): String {
            val settings = base.copy(profiles = listOf(server.copy(enabled = enabled)) + base.profiles.drop(1),
                library = lib, full = FullPreferences(enabled = full))
            return settings.compositionOwners().entries.single { it.key.server?.id == server.id && it.key.manual == manual }.value
        }
        for (manual in listOf(false, true)) {
            assertTrue(state(manual).endsWith(" · активно"))
            assertTrue(state(manual, full = true).endsWith(" · приостановлено · полный режим"))
            assertTrue(state(manual, enabled = false, full = true).endsWith(" · отключено"))
        }
        assertTrue(state(true, library.copy(muted = setOf(server.id))).endsWith(" · отключено"))
        assertTrue(state(true, library.copy(mode = RoutesMode.LISTS)).endsWith(" · отключено"))
        assertTrue(state(false, library.copy(mode = RoutesMode.ORDINARY)).endsWith(" · отключено"))
    }

    @Test fun selectAppsAndRemoveRulesWithoutLosingOtherDraftFields() {
        val list = RuleList(name = "Работа", apps = listOf("org.local.app"),
            domains = listOf("keep.org", "remove.org"), ips = listOf("9.9.9.9"))
        val draft = RuleListDraft(list)
        draft.fields[1] = " keep.org \nremove.org\n"
        draft.editSelection(0, setOf("org.local.app", "org.extra.app"), true)
        draft.editSelection(1, setOf("remove.org"), false)
        assertEquals(" keep.org \n", draft.fields[1])
        val next = draft.result()
        assertEquals(list.ips, next.ips)
        assertEquals(listOf("org.local.app", "org.extra.app"), next.apps)
        assertEquals(listOf("+ Приложение · org.extra.app", "− Домен · remove.org"), ruleDiff(list, next))
        assertEquals(listOf("keep.org", "remove.org"), list.domains)
    }
    @Test fun recreationKeepsRawInputAndDismissalClearsIt() {
        val store = ViewModelStore()
        fun editor() = ViewModelProvider(store, ViewModelProvider.NewInstanceFactory())[RuleListEditor::class.java]
        val list = RuleList(name = "Original", domains = listOf("example.org"), version = 3)
        val input = listOf("org.example.app\n", " partially typed ", "10.0.")
        editor().draft = RuleListDraft(list).apply {
            name = "Renamed"
            input.forEachIndexed { index, value -> fields[index] = value }
            tab = 2
        }

        // Activity recreation creates a new provider backed by the same store.
        val recreated = editor()
        val draft = requireNotNull(recreated.draft)
        assertEquals(list, draft.list)
        assertEquals("Renamed", draft.name)
        assertEquals(input, draft.fields)
        assertEquals(2, draft.tab)
        recreated.draft = null
        assertNull(editor().draft)
        store.clear()
    }
}
