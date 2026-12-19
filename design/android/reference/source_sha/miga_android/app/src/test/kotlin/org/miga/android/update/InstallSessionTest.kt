package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Test

class InstallSessionTest {
    @Test fun interruptedBeforeCommitCanResumeOnceInactive() {
        assertEquals(InstallSessionState.PROMPT, classifySession(true, false, false, false))
        assertEquals(InstallSessionState.RUNNING, classifySession(true, true, false, false))
        assertEquals(InstallSessionState.RUNNING, classifySession(true, false, true, false))
    }

    @Test fun sealedSessionCanOnlyBeReplacedAtInactivePrompt() {
        for (active in listOf(true, false)) for (prompt in listOf(true, false)) {
            assertEquals(InstallSessionState.GONE, classifySession(false, active, true, prompt))
            val expected = if (!active && prompt) InstallSessionState.PROMPT else InstallSessionState.RUNNING
            assertEquals(expected, classifySession(true, active, true, prompt))
        }
    }
}
