package org.miga.android

import org.junit.Assert.*
import org.junit.Test

class DeviceAccessTest {
    private val id = VpnIdentity("192.0.2.1", "key")
    private val grant = ServerProfile("admin", "A", id.host, 12000, 12001, "a", hiddenFromRoutes = true)
    private val vpn = grant.copy(id = "vpn", hiddenFromRoutes = false, secretRef = "v")
    private val directory = VpnDirectoryProfiles(listOf(grant), mapOf(grant.id to id), setOf(grant.id))

    @Test fun emptyOwnerNeedsVerifiedRoute() {
        val state = VpnDirectoryProfiles().deviceAccess(id, true)
        assertTrue(state.canAdd(true))
        assertFalse(state.canAdd(false))
        assertFalse(state.canRemove)
        assertFalse(VpnDirectoryProfiles().deviceAccess(id, false).canAdd(true))
    }

    @Test fun grantWinsAndLocalRemovalDoesNotRequireSession() {
        assertTrue(directory.deviceAccess(id, false).canAdd(true))
        assertFalse(directory.deviceAccess(id, false).canRemove)
        val both = directory.deviceAccess(id, true)
        assertEquals(listOf(grant), both.grants)
        assertTrue(both.canRemove)
        assertFalse(both.canAdd(false))
        assertFalse(directory.copy(removed = setOf(grant.id)).deviceAccess(id, true).canRemove)
    }

    @Test fun existingAccessHidesAddEvenWithHiddenGrant() {
        val both = directory.copy(profiles = listOf(grant, vpn), identities = directory.identities + (vpn.id to id))
        assertFalse(both.deviceAccess(id, true).canAdd(true))
        assertTrue(both.deviceAccess(id, true).canRemove)
        assertFalse(both.copy(grants = emptySet()).deviceAccess(id, true).canRemove)
        assertFalse(directory.copy(profiles = listOf(grant, vpn)).deviceAccess(id, true).canAdd(true))
    }

    @Test fun placeholdersKeepIdentityAndRequireChoiceWhenAmbiguous() {
        val placeholder = vpn.copy(requiresInvitation = true)
        val one = directory.copy(profiles = listOf(grant, placeholder))
        assertEquals(placeholder, one.deviceAccess(id, true).destinations.single())
        assertFalse(one.deviceAccess(id, true).conflict)
        val two = one.copy(profiles = one.profiles + placeholder.copy(id = "other"))
        assertTrue(two.deviceAccess(id, true).conflict)
        assertEquals(2, two.deviceAccess(id, true).destinations.size)
    }

    @Test fun completionRequiresExactClientAndServerRegardlessOfRowId() {
        val actual = VpnAdminTarget("existing", id, "client")
        assertTrue(matchesDeviceReceipt(actual, id, "client"))
        assertFalse(matchesDeviceReceipt(actual, id, "other"))
        assertFalse(matchesDeviceReceipt(actual, id.copy(publicKey = "changed"), "client"))
        assertFalse(matchesDeviceReceipt(null, id, "client"))
    }
}
