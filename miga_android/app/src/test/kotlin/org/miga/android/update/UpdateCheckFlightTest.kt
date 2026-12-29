package org.miga.android.update

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateCheckFlightTest {
    @Test fun manualCancellationDropsLateResultsAndAllowsImmediateRetry() = runBlocking {
        for (delivery in UpdateDelivery.entries) {
            val flight = UpdateCheckFlight()
            val started = CompletableDeferred<Unit>()
            val lateResponse = CompletableDeferred<Unit>()
            val offers = mutableListOf<String>()
            val a = flight.create(this) {
                started.complete(Unit)
                withContext(NonCancellable) { lateResponse.await() }
                flight.serialized { offers += "cancelled request" }
            }
            a.start()
            started.await()
            val checking = UpdateUiState(stage = UpdateStage.CHECKING, busy = true,
                manualCheck = true, checkId = 1, checkingDelivery = delivery,
                installedVersionName = "1.4.20", installedVersionCode = 51)
            val previous = UpdateCheckHistory(UpdateLastCheckRecord(java.time.Instant.EPOCH,
                UpdateLastCheckRecord.OUTCOME_AVAILABLE, null, "1.4.21", versionCode = 52))
            assertEquals("Доступна версия 1.4.21" to true,
                updatesSettingsStatus(checking.copy(stage = UpdateStage.AVAILABLE), previous))
            assertEquals("Проверяем обновления…" to false, updatesSettingsStatus(checking, previous))
            assertNull(flight.cancelManual(a, checking.copy(manualCheck = false), checkId = 1))
            assertNull(flight.cancelManual(a, checking, checkId = 2))
            assertTrue(a.isActive)

            val cancelled = requireNotNull(flight.cancelManual(a, checking, checkId = 1))
            assertEquals(UpdateStage.IDLE, cancelled.stage)
            assertTrue(cancelled.manualCheckCancelled)
            assertEquals(UpdateSourceTexts.CANCELLED to false, updatesSettingsStatus(cancelled, previous))
            assertFalse(cancelled.busy)
            assertFalse(flight.owns(a))
            val retry = flight.create(this) { flight.serialized { offers += "retry" } }
            retry.start()
            retry.join()
            lateResponse.complete(Unit)
            a.join()
            assertEquals(listOf("retry"), offers)
        }
    }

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
