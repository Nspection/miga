package org.miga.android

import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AdministrationPortsTest {
    @Test fun repeatedPartialFailuresKeepTheConfirmedAwgPortsUntilRecovery() = runBlocking {
        val ports = AdministrationPortsState()
        val prior = AwgPorts(51820, 51831)
        ports.portsStale = false
        ports.refreshAwg(true, { true }) { prior }
        assertTrue(ports.canChange)

        repeat(2) {
            ports.refreshAwg(true, { true }) {
                assertFalse(ports.canChange)
                throw AdministrationError("admin_timeout")
            }
            assertEquals(prior, ports.awgPorts)
            assertTrue(ports.portsPartial)
            assertFalse(ports.canChange)
        }

        val recovered = AwgPorts(52020, 52031)
        ports.refreshAwg(true, { true }) { recovered }
        assertEquals(recovered, ports.awgPorts)
        assertTrue(ports.canChange)
    }

    @Test fun deniedReadClearsTheSnapshotAndPackage() = runBlocking {
        val ports = AdministrationPortsState()
        ports.portsStale = false
        ports.controlPorts.value = JSONObject()
        ports.packageId.value = "package"
        ports.refreshAwg(true, { true }) { AwgPorts(51820, 51831) }

        val failure = runCatching {
            ports.refreshAwg(true, { true }) { throw AdministrationError("permission_denied") }
        }.exceptionOrNull() as? AdministrationError

        assertEquals("permission_denied", failure?.code)
        assertNull(ports.awgPorts)
        assertNull(ports.controlPorts.value)
        assertNull(ports.packageId.value)
        assertFalse(ports.canChange)
    }

    @Test fun aLateReplyCannotPopulateAnotherBindingAndLegacySkipsTheAwgRequest() = runBlocking {
        val previous = AdministrationPortsState()
        val current = AdministrationPortsState()
        var sameBinding = true
        previous.refreshAwg(true, { sameBinding }) {
            sameBinding = false
            AwgPorts(51820, 51831)
        }
        assertNull(previous.awgPorts)
        assertNull(current.awgPorts)
        assertFalse(current.canChange)

        current.portsStale = false
        current.refreshAwg(false, { true }) { error("Legacy servers have no access/ports request") }
        assertTrue(current.canChange)
    }
}
