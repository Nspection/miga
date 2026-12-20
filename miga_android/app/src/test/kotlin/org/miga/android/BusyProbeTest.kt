package org.miga.android

import org.junit.Assert.*
import org.junit.Test

class BusyProbeTest {
    @Test fun transientPressureAndPathChangesResetLocalTimer() {
        val health = DataPathHealth()
        health.usePath(1)
        assertFalse(health.probeBlocked(0))
        assertFalse(health.probeBlocked(29_999))
        health.usePath(2)
        assertFalse(health.probeBlocked(30_000))
        assertTrue(health.probeBlocked(60_000))
        assertFalse(health.probeBlocked(90_000))
        health.replied()
        assertFalse(health.probeBlocked(120_000))
        assertTrue(health.probeBlocked(150_000))
    }

    @Test fun sustainedLocalFailureReportsOnceWithoutBlamingServer() {
        val health = DataPathHealth()
        health.usePath(1)
        val signals = mutableListOf<Long>()
        var attempts = 0
        for (now in 0L..120_000 step 5_000) {
            health.sent(now)
            if (health.check(now) { attempts++; false }) signals.add(now)
            assertFalse(health.noResponse(now))
        }
        println("busy probes=$attempts signals=$signals")
        assertEquals(listOf(45_000L), signals)
    }
}
