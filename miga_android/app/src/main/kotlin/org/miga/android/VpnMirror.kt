package org.miga.android

/** One local reference, never included in exported invitations or packages. */
internal fun SavedSettings.vpnMirrorOptions(targetId: String?, address: String?, administration: Boolean = false,
                                             identities: Map<String, VpnIdentity> = emptyMap(),
                                             key: String? = identities[targetId]?.publicKey): List<MirrorOption> =
    profiles.filter { row ->
        row.id != targetId && !row.requiresInvitation && !row.hiddenFromRoutes &&
            row.address != address && (key == null || identities[row.id]?.publicKey != key) &&
            row.vpnMirrorId == null && (!administration || row.adminMirrorId == null)
    }.map { MirrorOption(it.id, it.name, it.address) }

internal fun SavedSettings.requireMirror(id: String?, targetId: String?, address: String, administration: Boolean = false,
                                         identities: Map<String, VpnIdentity> = emptyMap(),
                                         key: String? = identities[targetId]?.publicKey): ServerProfile? {
    if (id == null) return null
    require(id.isNotBlank()) { "Выберите зеркало." }
    val server = profiles.singleOrNull { it.id == id } ?: error("Зеркало удалено. Выберите другое.")
    check(vpnMirrorOptions(targetId, address, administration, identities, key).any { it.id == id }) {
        "Зеркало ${server.name} не подходит. Выберите другой сервер без своего зеркала."
    }
    return server
}

internal fun ServerProfile.mirrorId(administration: Boolean) = if (administration) adminMirrorId else vpnMirrorId

internal fun ServerProfile.withMirror(id: String?, administration: Boolean) =
    if (administration) copy(adminMirrorId = id) else copy(vpnMirrorId = id)

internal fun SavedSettings.withMirror(profileId: String, id: String?, administration: Boolean): SavedSettings {
    val target = profiles.single { it.id == profileId }
    requireMirror(id, profileId, target.address, administration)
    return copy(profiles = profiles.map { if (it == target) it.withMirror(id, administration) else it })
}

// Only this boundary may turn a mirrored target into a transport session. Refuse before
// physical route probing, native socket creation or marking a one-time claim as started.
internal object VpnMirrorTransport {
    fun requireAvailable(mirror: ServerProfile): Nothing {
        error("Для зеркала ${mirror.name} пока недоступна пересылка MIGA. Выберите другое зеркало или отключите его.")
    }

    fun prepare(mirror: ServerProfile, target: ServerSession): ServerSession {
        check(mirror.address != target.serverAddress) { "Нельзя выбрать сам сервер." }
        requireAvailable(mirror)
    }
}
