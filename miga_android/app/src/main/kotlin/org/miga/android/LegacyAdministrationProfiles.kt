package org.miga.android

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.util.UUID

internal class LegacyAdministrationProfiles(private val directory: VpsDirectoryState) {
    fun load(stored: StoredSettings, settings: SavedSettings): Set<String> {
        val frozen = stored.legacyAdministrationProfiles
        if (!frozen.isNullOrEmpty()) return frozen
        val values = directory.read() ?: return emptySet()
        if (legacyAdminProfilesKey in values) return readSnapshot(values)
        if (frozen != null) return emptySet()
        val initial = eligible(settings)
        if (!directory.update { it.putIfAbsent(legacyAdminProfilesKey, initial) }) return emptySet()
        return directory.read()?.let(::readSnapshot).orEmpty()
    }

    fun freezeForSave(stored: StoredSettings): Set<String> {
        val frozen = stored.legacyAdministrationProfiles
        if (!frozen.isNullOrEmpty()) return frozen
        // The DataStore write captures existing profiles before it can persist new credentials.
        val values = directory.read() ?: return emptySet()
        if (legacyAdminProfilesKey in values) return readSnapshot(values)
        return frozen ?: eligible(stored.decode())
    }

    fun sshMirrorUsers(): List<Vps> = checkNotNull(directory.read()) {
        "Не удалось проверить, какие подключения SSH используют зеркало."
    }.sshRows()

    fun removed(): Set<String>? = directory.read()?.removedAdministrationIds()

    fun saveExclusions(expected: Set<String>, next: Set<String>, grant: String? = null) {
        check(directory.update {
            check(it.removedAdministrationIds() == expected)
            if (grant != null) it[grant] = true
            it[removedAdminProfilesKey] = next
        }) { "Не удалось сохранить исключения администрирования. Проверьте список и повторите действие." }
    }

    fun hasGrant(key: String): Boolean = directory.read()?.get(key) == true

    fun rememberGrant(key: String, profileId: String): Boolean = directory.update {
        check(profileId !in checkNotNull(it.removedAdministrationIds()))
        it[key] = true
    }

    fun grants(profiles: List<ServerProfile>, targets: Map<String, VpnAdminTarget>, cohort: Set<String>,
               removed: Set<String>?): Set<String> {
        val values = directory.read() ?: return emptySet()
        if (removed == null || removed != values.removedAdministrationIds()) return emptySet()
        return profiles.mapNotNullTo(HashSet()) { profile ->
            val target = targets[profile.id] ?: return@mapNotNullTo null
            profile.id.takeIf {
                it !in removed && (isBoundClientId(target.clientId) || values[target.profileGrantKey(profile)] == true ||
                    (profile.canRecoverLegacyAdministration(cohort, removed) && values[target.grantKey] == true))
            }
        }
    }

    private fun readSnapshot(values: Map<String, Any>) =
        (values[legacyAdminProfilesKey] as? Set<*>)?.let(::checkedLegacyProfiles).orEmpty()

    private fun eligible(settings: SavedSettings) = settings.profiles.filterNot { it.requiresInvitation }
        .mapTo(HashSet()) { it.adminCredentialKey }

}

internal class AdministrationExclusionsUnavailable :
    IllegalStateException("Не удалось прочитать исключения администрирования. Восстановите список и повторите импорт.")

internal fun requireAdministrationExclusions(current: Set<String>?, expected: Set<String>? = null): Set<String> {
    if (current == null || expected != null && current != expected) throw AdministrationExclusionsUnavailable()
    return current
}

internal fun Map<String, Any>.removedAdministrationIds(): Set<String>? {
    val value = this[removedAdminProfilesKey] ?: return emptySet()
    if (value !is Set<*> || value.any { it !is String || !isUuid(it) }) return null
    return value.filterIsInstance<String>().toSet()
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
