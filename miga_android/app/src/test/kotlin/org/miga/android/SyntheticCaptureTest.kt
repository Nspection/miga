package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.android.SyntheticPoolAvailability.AVAILABLE
import org.miga.android.SyntheticPoolAvailability.CONFLICT
import org.miga.android.SyntheticPoolAvailability.UNKNOWN

class SyntheticCaptureTest {
    private class Capture(private val hasDomainRules: Boolean = true,
                          var captured: Boolean = false, var dnsEnabled: Boolean = false) {
        var hasReservations = false
        var replacements = 0
        var dnsResets = 0
        var onDisableDns: () -> Unit = {}

        fun refresh(availability: SyntheticPoolAvailability, networkChanged: Boolean = false) {
            reconcileSyntheticCapture(captured, availability, hasDomainRules, dnsEnabled, networkChanged,
                hasReservations = { hasReservations }, updateDns = {
                    dnsEnabled = it
                    dnsResets++
                    if (!it) onDisableDns()
                }) {
                assertFalse(dnsEnabled)
                captured = !captured
                dnsEnabled = captured && availability == AVAILABLE
                replacements++
            }
        }
    }

    @Test fun returnsPoolRoutesAfterAConflictAndReleasesThemAtTheNextConflictBeforeAnyReservation() {
        val capture = Capture()
        capture.refresh(CONFLICT, networkChanged = true)
        assertFalse(capture.captured)

        capture.refresh(AVAILABLE)
        assertTrue(capture.captured)
        assertTrue(capture.dnsEnabled)
        assertEquals(1, capture.replacements)
        capture.refresh(AVAILABLE, networkChanged = true)
        assertEquals(1, capture.replacements)

        capture.refresh(CONFLICT)
        assertFalse(capture.captured)
        assertFalse(capture.dnsEnabled)
        capture.refresh(CONFLICT, networkChanged = true)
        assertEquals(2, capture.replacements)
    }

    @Test fun periodicChecksKeepReservedRoutesAndOnlyResetDnsWhenAvailabilityChanges() {
        val capture = Capture(captured = true, dnsEnabled = true).apply { hasReservations = true }
        capture.refresh(AVAILABLE)
        assertEquals(0, capture.dnsResets)
        capture.refresh(CONFLICT)
        assertTrue(capture.captured)
        assertFalse(capture.dnsEnabled)
        capture.refresh(CONFLICT)
        assertEquals(1, capture.dnsResets)
        capture.refresh(AVAILABLE)
        assertTrue(capture.dnsEnabled)
        assertEquals(2, capture.dnsResets)
        assertEquals(0, capture.replacements)
    }

    @Test fun keepsPoolRoutesWhenTheFirstReservationFinishesWhileDnsIsBeingDisabled() {
        val capture = Capture(captured = true, dnsEnabled = true)
        capture.onDisableDns = { capture.hasReservations = true }
        capture.refresh(CONFLICT)
        assertTrue(capture.hasReservations)
        assertTrue(capture.captured)
        assertFalse(capture.dnsEnabled)
        assertEquals(0, capture.replacements)
    }

    @Test fun anIncompleteNetworkSnapshotPausesDnsWithoutReplacingTheTun() {
        val capture = Capture(captured = true, dnsEnabled = true)
        capture.refresh(UNKNOWN, networkChanged = true)
        assertTrue(capture.captured)
        assertFalse(capture.dnsEnabled)
        capture.refresh(AVAILABLE, networkChanged = true)
        assertTrue(capture.dnsEnabled)
        assertEquals(0, capture.replacements)
    }

    @Test fun aSessionWithoutDomainRulesDoesNotAddPoolRoutesOnNetworkChange() {
        val capture = Capture(hasDomainRules = false)
        capture.refresh(AVAILABLE, networkChanged = true)
        assertFalse(capture.dnsEnabled)
        assertEquals(0, capture.replacements)
    }
}
