package org.miga.android

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SyntheticCaptureTest {
    @Test fun recoversOnlyWhenThePoolBecomesAvailableAndDisablesDnsWhenTheConflictReturns() {
        var captured = false
        var dnsEnabled = true
        var replacements = 0
        fun networkChanged(available: Boolean) = reconcileSyntheticCapture(
            captured, available, hasDomainRules = true, updateDns = { dnsEnabled = it }
        ) {
            assertFalse(dnsEnabled)
            captured = true
            replacements++
        }

        networkChanged(available = false)
        assertFalse(captured)
        assertFalse(dnsEnabled)
        assertEquals(0, replacements)

        networkChanged(available = true)
        assertTrue(captured)
        assertEquals(1, replacements)
        // Creating the replacement engine and receiving its network callback
        // use the established capture, so neither needs another replacement.
        networkChanged(available = true)
        assertTrue(dnsEnabled)
        assertEquals(1, replacements)

        networkChanged(available = false)
        assertFalse(dnsEnabled)
        assertEquals(1, replacements)

        networkChanged(available = true)
        assertTrue(dnsEnabled)
        assertEquals(1, replacements)
    }

    @Test fun aSessionWithoutDomainRulesDoesNotAddPoolRoutesOnNetworkChange() {
        reconcileSyntheticCapture(captured = false, available = true, hasDomainRules = false,
            updateDns = { assertFalse(it) }, restoreCapture = { error("Unexpected capture replacement") })
    }
}
