package org.miga.android

import android.content.SharedPreferences
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.IOException
import java.util.UUID

internal const val vpsDirectoryPreferences = "vps_directory"

internal class LegacyAdministrationProfiles(private val preferences: () -> SharedPreferences) {
    fun load(stored: StoredSettings, settings: SavedSettings): Set<String> {
        val frozen = stored.legacyAdministrationProfiles
        if (!frozen.isNullOrEmpty()) return frozen
        return optional {
            readSnapshot() ?: if (frozen == null) {
                val initial = eligible(settings)
                if (preferences().edit().putStringSet(legacyAdminProfilesKey, initial).commit()) initial else emptySet()
            } else emptySet()
        }.orEmpty()
    }

    fun freezeForSave(stored: StoredSettings): Set<String> {
        val frozen = stored.legacyAdministrationProfiles
        if (!frozen.isNullOrEmpty()) return frozen
        // The DataStore write captures existing profiles before it can persist new credentials.
        return optional { readSnapshot() ?: frozen ?: eligible(stored.decode()) }.orEmpty()
    }

    fun removed(): Set<String>? = optional {
        val values: Set<*> = preferences().getStringSet(removedAdminProfilesKey, null).orEmpty()
        check(values.all { it is String && isUuid(it) })
        values.filterIsInstance<String>().toSet()
    }

    fun hasGrant(key: String): Boolean = optional { preferences().getBoolean(key, false) } == true

    fun rememberGrant(key: String): Boolean = optional { preferences().edit().putBoolean(key, true).commit() } == true

    fun grants(profiles: List<ServerProfile>, targets: Map<String, VpnAdminTarget>, cohort: Set<String>,
               removed: Set<String>?): Set<String> {
        if (removed == null) return emptySet()
        return profiles.mapNotNullTo(HashSet()) { profile ->
            val target = targets[profile.id] ?: return@mapNotNullTo null
            profile.id.takeIf {
                it !in removed && (isBoundClientId(target.clientId) || hasGrant(target.profileGrantKey(profile)) ||
                    (profile.canRecoverLegacyAdministration(cohort, removed) && hasGrant(target.grantKey)))
            }
        }
    }

    private fun readSnapshot() = preferences().getStringSet(legacyAdminProfilesKey, null)?.let(::checkedLegacyProfiles)

    private fun eligible(settings: SavedSettings) = settings.profiles.filterNot { it.requiresInvitation }
        .mapTo(HashSet()) { it.adminCredentialKey }

    private inline fun <T> optional(block: () -> T): T? = try {
        block()
    } catch (cancelled: CancellationException) { throw cancelled }
    catch (_: IOException) { null }
    catch (_: IllegalStateException) { null }
    catch (_: IllegalArgumentException) { null }
    catch (_: SecurityException) { null }
    catch (_: ClassCastException) { null }
}

internal fun checkedLegacyProfiles(values: Set<*>): Set<String> {
    if (values.size > 1000) return emptySet()
    return values.mapTo(HashSet()) { value ->
        val key = value as? String ?: return emptySet()
        val parts = key.split(':')
        if (parts.size != 2 || !parts.all(::isUuid)) return emptySet()
        key
    }
}

private fun isUuid(value: String) = try {
    UUID.fromString(value).toString() == value
} catch (_: IllegalArgumentException) { false }

internal suspend fun loadInitialVpnSettings(store: SettingsStore, editor: SettingsEditor,
                                           roles: LegacyAdministrationProfiles,
                                           publish: suspend (StoredSettings, SavedSettings, Set<String>) -> Unit) {
    val stored = store.read()
    editor.load(stored)
    val settings = routingDefaults(stored.decode())
    val legacyProfiles = withContext(Dispatchers.IO) { roles.load(stored, settings) }
    publish(stored, settings, legacyProfiles)
}
