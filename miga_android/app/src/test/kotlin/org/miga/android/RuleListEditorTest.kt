package org.miga.android

import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import org.junit.Assert.*
import org.junit.Test

class RuleListEditorTest {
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
