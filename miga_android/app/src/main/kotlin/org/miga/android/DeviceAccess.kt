package org.miga.android

internal data class DeviceAccess(
    val connected: Boolean, val unknown: Boolean, val grants: List<ServerProfile>,
    val destinations: List<ServerProfile>, val conflict: Boolean, val owner: Boolean,
) {
    val canRemove get() = owner && grants.isNotEmpty()
    fun canAdd(ready: Boolean) = ready && !connected && !unknown && (owner || grants.isNotEmpty())
}

internal fun VpnDirectoryProfiles.deviceAccess(identity: VpnIdentity, owner: Boolean): DeviceAccess {
    val same = profiles.filter { identities[it.id] == identity }
    val related = profiles.filter {
        !it.hiddenFromRoutes && (it.address.equals(identity.host, true) ||
            identities[it.id]?.publicKey == identity.publicKey)
    }
    return DeviceAccess(
        connected = same.any { !it.hiddenFromRoutes && !it.requiresInvitation },
        unknown = profiles.any { it.address.equals(identity.host, true) && !it.requiresInvitation && identities[it.id] == null },
        grants = same.filter { it.id in grants && it.id !in removed },
        destinations = related.filter { it.requiresInvitation },
        conflict = related.size > 1 || related.any { !it.requiresInvitation },
        owner = owner,
    )
}

internal fun matchesDeviceReceipt(target: VpnAdminTarget?, identity: VpnIdentity, clientId: String) =
    target != null && target.identity == identity && target.clientId == clientId
