package org.miga.android

import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/**
 * Deleting the last active list leaves a saved library that differs from the applied routing.
 * The Routes screen must keep the pending strip and the Apply action, explain why an empty set
 * cannot be applied, and leave the working tunnel untouched.
 */
class PendingStripTest {
    @Before fun clearAppliedState() { VpnState.applied(null) }

    @After fun resetAppliedState() { VpnState.applied(null) }

    @Test fun deletingTheLastListKeepsTheStripAndBlocksTheEmptyApply() = runBlocking {
        val fixture = fixture()
        val saved = fixture.repository.load()
        val library = fixture.repository.library
        val applied = AppliedState(saved, library, 456L)
        VpnState.restoreApplied(applied)
        val cleanState = pendingStripState(saved, library, applied, directAvailable = true, connected = true)
        assertNotNull("the fixture must start with a visible strip", cleanState)
        assertTrue("the fixture must start clean", cleanState!!.clean)

        val update = fixture.repository.deleteList(library.lists.single().id)
        val after = update.settings
        val afterLibrary = update.lists
        assertTrue("the fixture must end with an empty library", afterLibrary.lists.isEmpty())
        assertTrue("an empty library must still be pending", routesPending(after, afterLibrary, applied))

        val state = pendingStripState(after, afterLibrary, applied, directAvailable = true, connected = true)
        assertNotNull("the pending strip must survive an empty library", state)
        assertFalse("the strip must report pending work", state!!.clean)
        assertFalse("an empty set cannot be applied", state.canApply)
        assertFalse("the empty set has no enabled action", state.showApply)
        assertEquals("the strip must explain the refusal next to the action", EMPTY_SET_CANNOT_APPLY, state.reason)

        var refused = false
        try {
            fixture.repository.snapshot(setOf("org.example.one"), true, after)
        } catch (_: IllegalArgumentException) {
            refused = true
        }
        assertTrue("the snapshot must refuse the empty set before replacing the tunnel", refused)
        assertEquals("the working tunnel must stay installed", applied, VpnState.appliedState.value)
    }

    @Test fun stripDisappearsOnlyWhenBothSavedAndAppliedLibrariesAreEmpty() = runBlocking {
        val fixture = fixture()
        val saved = fixture.repository.load()
        val library = fixture.repository.library
        val applied = AppliedState(saved, library, 456L)

        val update = fixture.repository.deleteList(library.lists.single().id)
        val emptyApplied = AppliedState(update.settings, update.lists, 456L)
        assertNull("nothing is pending when the saved and applied libraries are both empty",
            pendingStripState(update.settings, update.lists, emptyApplied, directAvailable = true, connected = true))
    }

    @Test fun fullModeCanStillApplyAnEmptyRouteSet() = runBlocking {
        val fixture = fixture()
        val saved = fixture.repository.load()
        val empty = saved.copy(full = FullPreferences(enabled = true, profileId = fixture.first))
        assertTrue("full mode does not depend on routed rules",
            canApplySet(empty, RoutingLists(mode = RoutesMode.LISTS), directAvailable = false, full = true))
    }

    private suspend fun fixture(): Fixture {
        val fixture = Fixture()
        fixture.first = fixture.repository.saveProfile(null, "Amsterdam", "8.8.8.8", "12000", "12000",
            InvitationSecret(testInvitation("8.8.8.8", 12000, 12000)), firstInvitation = true).profiles.last().id
        fixture.repository.assignPackage("org.example.one", fixture.first)
        fixture.repository.setFullMode(false)
        fixture.repository.switchRoutesMode(RoutesMode.LISTS)
        return fixture
    }

    private class Fixture {
        val store = Store()
        val secrets = Secrets()
        val repository = SettingsRepository(store, secrets) { false }
        lateinit var first: String
    }

    private class Store : SettingsStore {
        var document: String? = null
        var routing: String? = null
        var preferences = FullPreferences()
        override suspend fun read() = StoredSettings(document, preferences, routing)
        override suspend fun write(document: String, full: FullPreferences) {
            this.document = document
            preferences = full
        }
        override suspend fun writeBoth(document: String, full: FullPreferences, routing: String?) {
            this.document = document
            this.routing = routing
            preferences = full
        }
    }

    private class Secrets : SecretStore {
        private val values = mutableMapOf<String, InvitationSecret>()
        override suspend fun get(ref: String): InvitationSecret = values[ref] ?: throw SecretUnavailable()
        override suspend fun put(ref: String, keys: InvitationSecret) { values[ref] = keys }
        override suspend fun delete(ref: String) { values.remove(ref) }
    }
}
