package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.core.ConnectionState

class ConnectionProgressTest {
    @Test fun onlyOrdinaryVpnMirrorIsEligibleForDataPathChecks() {
        assertTrue(shouldCheckVpnMirrorData(hasOuter = true, pinned = false, purposeRole = ""))
        assertFalse(shouldCheckVpnMirrorData(hasOuter = false, pinned = false, purposeRole = ""))
        assertFalse(shouldCheckVpnMirrorData(hasOuter = false, pinned = true, purposeRole = ""))
        assertFalse(shouldCheckVpnMirrorData(hasOuter = true, pinned = true, purposeRole = ""))
        for (role in listOf("admin", "vpn-transit", "admin-transit")) {
            assertFalse(shouldCheckVpnMirrorData(hasOuter = true, pinned = false, purposeRole = role))
        }
    }

    @Test fun echoTimeoutRetiresOnlyTheMirrorAndDoesNotTransmitAnEmptyPacket() {
        val sent = mutableListOf<ByteArray>()
        val probe = byteArrayOf(1, 2)
        assertTrue(handleMirrorCheck(null) { sent.add(it) })
        assertTrue(handleMirrorCheck(probe) { sent.add(it) })
        assertEquals(Phase.REPLIED, measure(running, setOf("a", "b")).phase)
        assertFalse(handleMirrorCheck(byteArrayOf()) { sent.add(it) })
        assertEquals(listOf(probe), sent)
        val partial = measure(running.copy(state = ConnectionState.RETRYING), setOf("a"))
        assertEquals(Phase.PARTIAL, partial.phase)
        assertEquals(1, partial.ready)
        assertEquals(Phase.REPLIED, measure(running, setOf("a", "b")).phase)
    }

    private val running = ServerStatus(ConnectionState.RUNNING)
    private val progress = ConnectionProgress()
    private fun measure(second: ServerStatus, ready: Set<String>, direct: ConnectionState = ConnectionState.RUNNING) =
        progress.measure(mapOf("a" to running, "b" to second), direct, { it in ready }, { false })

    @Test fun eitherProtocolMayFinishFirst() {
        for (first in listOf("a", "b")) {
            progress.reset()
            val start = measure(running, setOf(first))
            assertEquals(Phase.RUNNING, start.phase)
            assertEquals(1, start.ready)
            assertEquals(Phase.REPLIED, measure(running, setOf("a", "b")).phase)
            assertEquals(Phase.PARTIAL, measure(running, setOf(first)).phase)
        }
    }

    @Test fun errorsPersistUntilRecoveryAndResetOnRestart() {
        for (failure in listOf(running.copy(noResponse = true), running.copy(refusalReason = 1),
            running.copy(state = ConnectionState.RETRYING), running.copy(revision = -1))) {
            progress.reset()
            assertEquals(Phase.PARTIAL, measure(failure, setOf("a", "b")).phase)
            assertEquals(Phase.PARTIAL, measure(running, setOf("a")).phase)
            assertEquals(Phase.REPLIED, measure(running, setOf("a", "b")).phase)
        }
        progress.reset()
        assertEquals(Phase.RUNNING, measure(running, setOf("a")).phase)
        assertEquals(Phase.PARTIAL, measure(running, setOf("a"), ConnectionState.RETRYING).phase)
    }

    @Test fun pathsCountOnceAndLegacyRepliesStillWork() {
        val summary = progress.measure(mapOf("a" to running, "b" to running), ConnectionState.RUNNING,
            { it == "a" }, { true })
        assertEquals(Phase.LEGACY_REPLY, summary.phase)
        assertEquals(2, summary.ready)
    }

    @Test fun mirrorReadinessAndConnectionProgressFollowTheOuterSession() {
        for (legacy in listOf(false, true)) {
            progress.reset()
            var outerReady = true
            val target = MirrorPathReadiness({ outerReady }, { true }, { !legacy }, { legacy })
            fun measureMirror() = progress.measure(
                mapOf("direct" to running, "target" to running), ConnectionState.RUNNING,
                { it == "direct" || target.dataPathReady() }, { it == "target" && target.legacyDataPathActive() },
            )
            val ready = if (legacy) Phase.LEGACY_REPLY else Phase.REPLIED
            assertTrue(target.sessionReady())
            assertEquals(ready, measureMirror().phase)

            outerReady = false
            assertFalse(target.sessionReady())
            assertFalse(target.dataPathReady())
            assertFalse(target.legacyDataPathActive())
            assertEquals(Phase.PARTIAL, measureMirror().phase)

            outerReady = true
            assertTrue(target.sessionReady())
            assertEquals(ready, measureMirror().phase)
            assertEquals(2, measureMirror().ready)
        }
    }
}
