package org.miga.android

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class AccessRecoveryTest {
    private val binding = "a".repeat(64)
    private val target = JSONObject().put("id", "route").put("binding", binding)
        .put("mirror_ip", "1.1.1.1").put("issued", true)
    private val mirror = JSONObject().put("id", "route").put("binding", binding)
        .put("target_ip", "2.2.2.2").put("issued", true)

    @Test fun labelsFollowRoleAndIssuance() {
        assertEquals("Удалить с зеркала", mirror.removalLabel())
        assertEquals("Отозвать доступ", target.removalLabel())
        assertEquals("Отменить настройку", mirror.put("issued", 0).removalLabel())
        assertEquals("Отменить настройку", target.put("issued", false).removalLabel())
    }

    @Test fun requiresBoundPeerInBothDirections() {
        val inspect = JSONObject().put("id", "route").put("binding", binding)
            .put("target_ip", "2.2.2.2").put("mirror_ip", "1.1.1.1")
        assertTrue(target.matchesPeer(inspect.put("mode", "mirror"), "2.2.2.2"))
        assertTrue(mirror.matchesPeer(inspect.put("mode", "target"), "1.1.1.1"))
        assertFalse(target.matchesPeer(inspect, "2.2.2.2"))
        assertFalse(mirror.matchesPeer(inspect, "3.3.3.3"))
        assertFalse(mirror.matchesPeer(inspect.put("binding", "b".repeat(64)), "1.1.1.1"))
        assertFalse(mirror.matchesPeer(inspect.put("binding", binding).put("id", "other"), "1.1.1.1"))
    }

    @Test fun utf8LimitsAndInvalidInput() {
        for (size in 255..257) {
            val value = "Я".repeat(size / 2) + "A".repeat(size % 2)
            assertEquals(size <= 256, invitationNameError(value) == null)
        }
        for (value in listOf("", "  ", "a\nb", "a\u0000", "\uD800"))
            assertNotNull(invitationNameError(value))
    }

    @Test fun diagnosticsDoNotBlockOrdinaryLegacyServer() {
        val status = JSONObject()
        checkAccessStatus(status, 1, false)
        assertThrows(AdministrationError::class.java) { checkAccessStatus(status, 1, true) }
        status.put("recovery_v1", true).put("max_sessions", 5)
        checkAccessStatus(status, 5, true)
        assertThrows(AdministrationError::class.java) { checkAccessStatus(status, 6, true) }
        assertThrows(AdministrationError::class.java) { checkAccessStatus(status.put("paused", true), 1, true) }
    }

    @Test fun localCapacityIncludesHiddenAndStagedProfiles() {
        checkProfileCapacity(99, 99, true, true)
        checkProfileCapacity(100, 100, false, false)
        assertThrows(IllegalStateException::class.java) { checkProfileCapacity(100, 99, true, true) }
        assertThrows(IllegalStateException::class.java) { checkProfileCapacity(99, 100, true, true) }
    }

    @Test fun optionalReadDoesNotHideCancellation() {
        assertThrows(CancellationException::class.java) {
            runBlocking { optionalAccess<Unit> { throw CancellationException() } }
        }
    }
}
