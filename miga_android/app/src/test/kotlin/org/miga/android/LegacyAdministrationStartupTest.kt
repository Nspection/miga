package org.miga.android

import android.content.SharedPreferences
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.preferencesOf
import androidx.datastore.preferences.core.stringPreferencesKey
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.Proxy
import java.util.UUID

class LegacyAdministrationStartupTest {
    private val old = profile("old")
    private val removed = profile("removed")
    private val added = profile("new")
    private val repositorySettings = SavedSettings(profiles = listOf(old, removed), activeProfileId = old.id,
        assignments = mapOf("org.example.app" to old.id), dnsProfileId = old.id,
        domainRules = listOf(SavedDomainRule(stableId("rule"), old.id, "*.example.com")))
    private val targets = repositorySettings.profiles.plus(added).associate { profile ->
        profile.id to VpnAdminTarget(profile.id, VpnIdentity(profile.address, "test-server-key"), "test-client-id")
    }

    @Test fun startAfterFailedCohortCommitAndRestartWithANewVpn() = runBlocking {
        val preferences = DirectoryPreferences().apply { failWrites = true }
        val data = newDataStore()
        val roles = LegacyAdministrationProfiles { preferences.store }
        val repository = DataStoreSettings(data, roles)
        val initial = startup(repository, roles)
        assertTrue(initial.cohort.isEmpty())
        assertEquals(1, preferences.commitCalls)
        val original = repository.read()
        val changed = original.decode().copy(profiles = original.decode().profiles + added)
        repository.writeExpected(original, SettingsCodec.encode(changed), changed.full)

        preferences.failWrites = false
        val newRoles = LegacyAdministrationProfiles { preferences.store }
        val restarted = startup(DataStoreSettings(data, newRoles), newRoles)
        assertEquals(setOf(old.adminCredentialKey, removed.adminCredentialKey), restarted.cohort)
        assertEquals(listOf(old, removed, added), restarted.settings.profiles)
        assertFalse(added.canRecoverLegacyAdministration(restarted.cohort, emptySet()))
        assertEquals(1, preferences.commitCalls)
    }

    @Test fun corruptOrUnreadableAuxiliaryStateDoesNotBlockVpnOrResurrectRoles() = runBlocking {
        val preferences = DirectoryPreferences()
        val originalCohort = setOf(old.adminCredentialKey, removed.adminCredentialKey)
        preferences.values[legacyAdminProfilesKey] = "wrong type"
        preferences.values[removedAdminProfilesKey] = setOf(removed.id)
        preferences.values[targets.getValue(old.id).profileGrantKey(old)] = true
        preferences.values[targets.getValue(removed.id).profileGrantKey(removed)] = true
        preferences.values[targets.getValue(old.id).grantKey] = true
        val data = newDataStore()
        val roles = LegacyAdministrationProfiles { preferences.store }
        val repository = DataStoreSettings(data, roles)
        val corrupt = startup(repository, roles)
        assertTrue(corrupt.cohort.isEmpty())
        assertEquals(setOf(old.id), roles.grants(corrupt.settings.profiles, targets, corrupt.cohort, roles.removed()))

        preferences.values[removedAdminProfilesKey] = "wrong type"
        val brokenExclusions = startup(repository, roles)
        assertTrue(roles.grants(brokenExclusions.settings.profiles, targets, brokenExclusions.cohort, roles.removed()).isEmpty())
        preferences.values[removedAdminProfilesKey] = setOf(removed.id)

        preferences.failReads = true
        val unavailable = startup(repository, roles)
        assertTrue(roles.grants(unavailable.settings.profiles, targets, unavailable.cohort, roles.removed()).isEmpty())
        val original = repository.read()
        val changed = original.decode().copy(profiles = original.decode().profiles + added)
        repository.writeExpected(original, SettingsCodec.encode(changed), changed.full)

        preferences.failReads = false
        preferences.values.remove(legacyAdminProfilesKey)
        val withoutState = startup(repository, roles)
        assertTrue(withoutState.cohort.isEmpty())
        assertEquals(0, preferences.commitCalls)

        preferences.values[legacyAdminProfilesKey] = originalCohort
        val newRoles = LegacyAdministrationProfiles { preferences.store }
        val restored = startup(DataStoreSettings(data, newRoles), newRoles)
        assertEquals(originalCohort, restored.cohort)
        assertEquals(listOf(old, removed, added), restored.settings.profiles)
        assertEquals(setOf(old.id), newRoles.grants(restored.settings.profiles, targets, restored.cohort, newRoles.removed()))
    }

    private suspend fun startup(store: SettingsStore, roles: LegacyAdministrationProfiles): Started {
        val editor = SettingsEditor(object : SecretStore {
            override suspend fun put(ref: String, keys: InvitationSecret) = error("Unexpected access write")
            override suspend fun get(ref: String): InvitationSecret = throw SecretUnavailable()
            override suspend fun delete(ref: String) = error("Unexpected access deletion")
        })
        var published: Started? = null
        loadInitialVpnSettings(store, editor, roles) { stored, settings, cohort ->
            assertEquals(old, settings.profiles.first())
            assertEquals(old.id, settings.activeProfileId)
            assertEquals(repositorySettings.assignments, settings.assignments)
            assertEquals(repositorySettings.domainRules, settings.domainRules)
            assertEquals(ThemeChoice.DARK, stored.theme)
            assertEquals(settings.profiles, editor.original.profiles)
            published = Started(settings, cohort)
        }
        assertNotNull("VPN state should be published", published)
        return checkNotNull(published)
    }

    private fun newDataStore(): DataStore<Preferences> = object : DataStore<Preferences> {
        override val data = MutableStateFlow(preferencesOf(
            stringPreferencesKey("document") to SettingsCodec.encode(repositorySettings),
            stringPreferencesKey("nspection_v9_sha256") to "already-migrated-for-test",
            stringPreferencesKey("theme") to ThemeChoice.DARK.name
        ))
        override suspend fun updateData(transform: suspend (Preferences) -> Preferences): Preferences =
            transform(data.value).also { data.value = it }
    }

    private fun profile(name: String) = ServerProfile(stableId(name), name, "8.8.8.8", 12000, 12001,
        stableId("secret-$name"))

    private fun stableId(name: String) = UUID.nameUUIDFromBytes(name.encodeToByteArray()).toString()

    private data class Started(val settings: SavedSettings, val cohort: Set<String>)

    private class DirectoryPreferences {
        val values = mutableMapOf<String, Any>()
        var failReads = false
        var failWrites = false
        var commitCalls = 0

        private val updates = mutableMapOf<String, Any>()
        private val editor = Proxy.newProxyInstance(SharedPreferences.Editor::class.java.classLoader,
            arrayOf(SharedPreferences.Editor::class.java)) { proxy, method, args ->
            when (method.name) {
                "putStringSet", "putBoolean" -> proxy.also { updates[args[0] as String] = args[1] }
                "commit" -> {
                    commitCalls++
                    if (!failWrites) values.putAll(updates)
                    updates.clear()
                    !failWrites
                }
                else -> error(method.name)
            }
        } as SharedPreferences.Editor

        val store = Proxy.newProxyInstance(SharedPreferences::class.java.classLoader,
            arrayOf(SharedPreferences::class.java)) { _, method, args ->
            if (failReads) throw SecurityException("test directory unavailable")
            when (method.name) {
                "getStringSet", "getBoolean" -> values[args[0] as String] ?: args[1]
                "edit" -> editor
                else -> error(method.name)
            }
        } as SharedPreferences
    }
}
