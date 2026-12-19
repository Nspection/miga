package org.miga.android.update

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateCheckFlightTest {
    @Test fun savingBStartsOneCheckBeforeACompletesAndDropsAsLate503() = runBlocking {
        val flight = UpdateCheckFlight()
        val aStarted = CompletableDeferred<Unit>()
        val releaseA = CompletableDeferred<Unit>()
        val requests = mutableListOf<String>()
        val stored = mutableListOf<String>()
        val displayed = mutableListOf<String>()

        val a = flight.create(this) {
            requests += "A"
            aStarted.complete(Unit)
            // Model a socket that supplies its response after the request job was cancelled.
            withContext(NonCancellable) { releaseA.await() }
            flight.serialized {
                stored += "A 503"
                displayed += "A 503"
            }
        }
        a.start()
        aStarted.await()
        val owner = this
        val b = flight.serialized {
            flight.create(owner) {
                requests += "B"
                flight.serialized {
                    stored += "B"
                    displayed += "B"
                }
            }
        }
        b.start()
        b.join()
        assertEquals(listOf("A", "B"), requests)
        releaseA.complete(Unit)
        a.join()
        assertEquals(listOf("B"), stored)
        assertEquals(listOf("B"), displayed)
    }

    @Test fun sourceCheckRemainsDeferredAfterCommitAndPreservesTerminalResults() {
        var state = UpdateUiState(stage = UpdateStage.INSTALLING, busy = true, tunnelWasActive = true)
        assertFalse(UpdateInstallCheckRules.canStart(null, state, preserveInstallResult = true))

        val sessionId = 42
        state = state.copy(stage = UpdateStage.WAITING_USER)
        // A source check queued behind the install job reaches the gate after commit returns.
        assertFalse(UpdateInstallCheckRules.canStart(sessionId, state, preserveInstallResult = true))
        assertFalse(UpdateInstallCheckRules.canStart(null, state, preserveInstallResult = true))
        assertFalse(UpdateInstallCheckRules.canStart(sessionId, UpdateUiState(), preserveInstallResult = false))
        assertTrue(SessionRouting.accepts(sessionId, sessionId))
        assertFalse(SessionRouting.accepts(sessionId, sessionId + 1))

        val terminalStates = listOf(
            state.copy(stage = UpdateStage.SUCCEEDED, busy = false, successVersionName = "1.3.40"),
            state.copy(stage = UpdateStage.FAILED, busy = false, failurePhase = UpdateFailurePhase.INSTALL,
                errorCode = UpdateCodes.CANCELLED),
        )
        for (terminal in terminalStates) {
            assertFalse(UpdateInstallCheckRules.canStart(null, terminal, preserveInstallResult = true))
            assertTrue(UpdateInstallCheckRules.canStart(null, terminal, preserveInstallResult = false))
        }
        assertTrue(UpdateInstallCheckRules.canStart(null, UpdateUiState(stage = UpdateStage.NEEDS_PERMISSION),
            preserveInstallResult = true))
    }
}
