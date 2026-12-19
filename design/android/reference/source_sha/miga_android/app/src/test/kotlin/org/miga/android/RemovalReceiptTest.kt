package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class RemovalReceiptTest {
    @Test fun onlyTheExactStateAndIdHaveAValidMac() {
        val fields = JSONObject().put("id", "a".repeat(32)).put("port", 42000).put("key", "01".repeat(32))
        val mac = "b968f379720e9c29382e24fa6b7d08ddd52b2f1e865379a18df226a3c4b4fd22"
        RemovalTicket(fields).use { ticket ->
            assertEquals("removed", ticket.verify("removed:$mac".encodeToByteArray()))
            assertNull(ticket.verify("failed:$mac".encodeToByteArray()))
            assertNull(ticket.verify("removed:${mac.uppercase()}".encodeToByteArray()))
            assertNull(ticket.verify("removed:$mac:extra".encodeToByteArray()))
        }
        RemovalTicket(fields.put("id", "b".repeat(32))).use { ticket ->
            assertNull(ticket.verify("removed:$mac".encodeToByteArray()))
        }
    }

    @Test fun unverifiedOrAbsentReadyPreventsCommit() = runBlocking {
        var now = 0L
        val outcome = trackRemoval({ now }, { now += it }, { if (now == 0L) "removed" else null }) { fail() }
        assertEquals(RemovalOutcome.NOT_STARTED, outcome)
        assertEquals(10_000L, now)
    }

    @Test fun lostCommitReplyAndTransientNetworkLossNeverReplayCommit() = runBlocking {
        var now = 0L
        var commits = 0
        val outcome = trackRemoval({ now }, { now += it }, {
            when (now) {
                0L, 2000L -> "ready"
                4000L -> throw IOException()
                6000L -> "running"
                else -> "removed"
            }
        }) { commits++; throw IOException() }
        assertEquals(1, commits)
        assertEquals(RemovalOutcome.REMOVED, outcome)
        assertEquals(8000L, now)
    }

    @Test fun partialFailureOrTimeoutNeverReportsSuccess() = runBlocking {
        for ((state, expected) in mapOf("partial" to RemovalOutcome.PARTIAL, "failed" to RemovalOutcome.FAILED,
            "changed" to RemovalOutcome.CHANGED, "running" to RemovalOutcome.UNKNOWN)) {
            var now = 0L
            var commits = 0
            val outcome = trackRemoval({ now }, { now += it }, { if (now == 0L) "ready" else state }) { commits++ }
            assertEquals(expected, outcome)
            assertEquals(1, commits)
            if (state == "running") assertEquals(300_000L, now)
        }
    }
}
