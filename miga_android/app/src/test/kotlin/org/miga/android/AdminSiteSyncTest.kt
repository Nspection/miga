package org.miga.android

import java.net.SocketTimeoutException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AdminSiteSyncTest {
    @Test fun mirrorSourceIsFixedAndOriginAndChannelAreValidated() {
        val body = JSONObject().put("origin", "https://example.org").put("channel", "qa")
            .put("upstream", "https://other.example")
        assertEquals(listOf("sync", "--origin", "https://example.org", "--channel", "qa",
            "--upstream", "https://45.90.16.221"), mirrorArguments(body))
        assertTrue(runCatching { mirrorArguments(body.put("channel", "custom")) }.isFailure)
        body.put("channel", "stable")
        for (invalid in listOf("http://example.org", "https://user:pass@example.org", "https://example.org/path"))
            assertTrue(runCatching { mirrorArguments(body.put("origin", invalid)) }.isFailure)
    }

    private val command = SiteSyncRequest("1".repeat(32), "{\"origin\": \"https://example.org\"}")

    @Test fun timeoutAndAcceptedReceiptAreRetriedWithExactPersistedCommand() = runBlocking {
        val restored = PendingSiteSync.decode(PendingSiteSync(command).encode()).request
        val executed = mutableSetOf<SiteSyncRequest>()
        var probes = 0
        val observer = SiteSyncObserver(this) { probe ->
            assertEquals(command, probe)
            executed += probe
            when (++probes) {
                1 -> throw SocketTimeoutException("first reply lost")
                2 -> JSONObject().put("state", "accepted")
                else -> success()
            }
        }
        val completed = observer.waitForReceipt(restored, timeoutMillis = 8_000, intervalMillis = 1)
        assertTrue(completed is SiteSyncReceipt.Completed)
        assertEquals(3, probes)
        assertEquals(setOf(command), executed)
    }

    @Test fun deadlineLeavesAnOutstandingAttemptThatCanBeRejoined() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        var probes = 0
        val observer = SiteSyncObserver(this) {
            probes++
            started.complete(Unit)
            release.await()
            success()
        }
        assertNull(observer.waitForReceipt(command, timeoutMillis = 100))
        started.await()
        release.complete(Unit)
        assertTrue(observer.waitForReceipt(command, timeoutMillis = 8_000) is SiteSyncReceipt.Completed)
        assertEquals(1, probes)
    }

    @Test fun explicitStopKeepsTheSameCommandAvailableForReadback() = runBlocking {
        val executed = CompletableDeferred<SiteSyncRequest>()
        val release = CompletableDeferred<Unit>()
        var probes = 0
        val observer = SiteSyncObserver(this) {
            probes++
            executed.complete(it)
            release.await()
            JSONObject().put("state", "failed").put("reply", JSONObject().put("error", "staging_unavailable"))
        }
        val waiting = launch { observer.waitForReceipt(command) }
        assertEquals(command, executed.await())
        waiting.cancelAndJoin()
        release.complete(Unit)
        assertEquals(SiteSyncReceipt.Failed("staging_unavailable"), observer.waitForReceipt(command))
        assertEquals(1, probes)
    }

    @Test fun restartReceiptAllowsOnlyExplicitLocalAcknowledgementOfTheSavedCommand() = runBlocking {
        // Read a journal entry from the previous client and reopen the same storage on restart.
        val oldFormat = JSONObject().put("id", command.id).put("body", command.body).toString()
        val storage = MemoryStorage(oldFormat)
        val journal = SiteSyncJournal(storage)
        val staleCommand = command.copy(id = "2".repeat(32))
        assertEquals(PendingSiteSync(command), journal.open { error("must reuse the old body") })
        assertFalse(journal.acknowledgeUnknown(command))
        val badReply = JSONObject().put("state", "unknown").put("reply", JSONObject().put("reason", "executor_restarted"))
        assertEquals(SiteSyncReceipt.Unknown, siteSyncReceipt(badReply))
        assertNull(siteSyncReceipt(JSONObject().put("state", "failed").put("reply", JSONObject())))
        assertNull(siteSyncReceipt(JSONObject().put("state", "succeeded").put("reply", JSONObject().put("release", 42))))
        val revoked = SiteSyncObserver(this) { throw AdminCommandFailure("access_denied") }.waitForReceipt(command)
        assertEquals(SiteSyncReceipt.AccessDenied, revoked)
        assertFalse(journal.acknowledgeUnknown(command))
        assertEquals(PendingSiteSync(command), journal.read())

        val executed = mutableListOf<SiteSyncRequest>()
        val observer = SiteSyncObserver(this) {
            executed += it
            JSONObject().put("state", "unknown").put("reply", JSONObject()
                .put("status", "unknown").put("reason", "executor_restarted"))
        }
        val receipt = requireNotNull(observer.waitForReceipt(command))
        assertEquals(SiteSyncReceipt.ExecutorRestarted, receipt)
        journal.recordExecutorRestart(command, receipt)

        val restored = SiteSyncJournal(storage)
        assertEquals(PendingSiteSync(command, executorRestarted = true), restored.read())
        assertFalse(restored.acknowledgeUnknown(staleCommand))
        assertFalse(restored.acknowledgeUnknown(command.copy(body = "{}")))
        assertEquals(PendingSiteSync(command, executorRestarted = true), restored.read())
        assertTrue(restored.acknowledgeUnknown(command))
        assertNull(restored.read())
        assertEquals(listOf(command), executed)

        val next = restored.open { "{}" }
        assertNotEquals(command.id, next.request.id)
        assertFalse(restored.acknowledgeUnknown(command))
        assertFalse(restored.acknowledgeUnknown(next.request))
    }

    private class MemoryStorage(private var raw: String?) : SiteSyncStorage {
        override fun read(): String? = raw
        override fun put(raw: String) { this.raw = raw }
        override fun clear() { raw = null }
    }

    private fun success(): JSONObject = JSONObject().put("state", "succeeded")
        .put("reply", JSONObject().put("ok", true).put("release", "1.3.40"))
}
