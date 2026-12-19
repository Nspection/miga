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

// These operations require a separate physical UDP socket on the phone.
// Reject before creating a ticket or starting a server-side port change.
internal fun requireMirroredAdminCommand(command: org.json.JSONObject) {
    when (command.optString("scope") to command.optString("operation")) {
        "udp_probe" to "prepare", "control_ports" to "begin" ->
            throw AdministrationPreflightError("mirror_udp_probe_unavailable")
    }
}

internal fun ServerSession.matchesAdminMirror(profile: ServerProfile): Boolean =
    outer?.loginKey?.substringBefore('/') == profile.adminMirrorId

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
    fun prepare(mirror: ServerProfile, target: ServerSession, secret: InvitationSecret): ServerSession {
        require(target.outer == null && mirror.vpnMirrorId == null && !mirror.hiddenFromRoutes)
        val outer = SessionValidator.server(mirror, secret, target.transport)
        val invitation = parseServerQr(outer.invitation)
        require(!invitation.needsClaim) { "Сначала активируйте приглашение зеркала ${mirror.name}." }
        require(outer.serverIp != target.serverIp && invitation.publicKey != parseServerQr(target.invitation).publicKey) {
            "Нельзя выбрать сам сервер."
        }
        return ServerSession(target.serverAddress, target.serverIp, target.firstPort, target.lastPort,
            target.invitation, target.loginKey, target.protocol, target.transport, outer)
    }
}
