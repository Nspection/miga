package org.miga.android

import java.net.SocketTimeoutException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AdminSiteSyncTest {
    private val command = SiteSyncRequest("1".repeat(32), "{\"origin\": \"https://example.org\"}")

    @Test fun timeoutAndAcceptedReceiptAreRetriedWithExactPersistedCommand() = runBlocking {
        val restored = SiteSyncRequest.decode(command.encode())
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

    private fun success(): JSONObject = JSONObject().put("state", "succeeded")
        .put("reply", JSONObject().put("ok", true).put("release", "1.3.40"))
}
