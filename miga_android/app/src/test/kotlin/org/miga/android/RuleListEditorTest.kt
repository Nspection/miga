package org.miga.android

import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import org.junit.Assert.*
import org.junit.Test

class RuleListEditorTest {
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
