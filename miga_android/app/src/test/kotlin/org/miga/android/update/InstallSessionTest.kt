package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Test

class InstallSessionTest {
    @Test fun onlyInactivePromptCanBeReplaced() {
        for (active in listOf(true, false)) for (prompt in listOf(true, false)) {
            assertEquals(InstallSessionState.GONE, classifySession(false, active, prompt))
            val expected = if (!active && prompt) InstallSessionState.PROMPT else InstallSessionState.RUNNING
            assertEquals(expected, classifySession(true, active, prompt))
        }
    }
}
