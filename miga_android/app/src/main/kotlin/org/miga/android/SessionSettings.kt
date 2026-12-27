package org.miga.android

import org.miga.core.StaticIpv4Rule
import org.miga.core.DomainRule
import java.util.Base64
import java.util.concurrent.atomic.AtomicLong

internal fun assignedUidProfiles(assignments: Map<String, String>, installed: Map<String, Int>): Map<Int, String?> {
    val profiles = mutableMapOf<Int, String?>()
    for ((name, profile) in assignments) {
        val uid = installed[name] ?: continue
        if (uid !in profiles) profiles[uid] = profile.ifEmpty { null }
        else if (profiles[uid] != profile) profiles[uid] = null
    }
    for ((name, uid) in installed) {
        if (uid in profiles && assignments[name] != profiles[uid]) profiles[uid] = null
    }
    return profiles
}

// A package can appear between preparing the session and establishing the TUN.
// Keep the saved policy even while the required server is still being opened.
internal fun SessionSettings.captureAssignments(packageUids: Map<String, Int> = emptyMap()): Map<String, String> =
    if (captureMode == CaptureMode.PUBLIC_IPV4_RULES && source != null) RoutePlan(source, packageUids).captureApps()
    else assignments

class SessionSettings(
    profiles: Map<String, ServerSession>,
    assignments: Map<String, String>,
    val dnsProfileId: String? = null, // Legacy document field; ignored by routing.
    val captureMode: CaptureMode = CaptureMode.ASSIGNED_APPS,
    ipv4Rules: List<StaticIpv4Rule> = emptyList(),
    domainRules: List<DomainRule> = emptyList(),
    val source: SavedSettings? = null,
) {
    private val profileSnapshot = profiles.toMap()
    private val assignmentSnapshot = assignments.toMap()
    val profiles: Map<String, ServerSession> get() = profileSnapshot.toMap()
    val assignments: Map<String, String> get() = assignmentSnapshot.toMap()
    val packages: Set<String> get() = assignments.keys
    private val rulesSnapshot = ipv4Rules.toList()
    val ipv4Rules: List<StaticIpv4Rule> get() = rulesSnapshot.toList()
    private val domainsSnapshot = domainRules.toList()
    val domainRules: List<DomainRule> get() = domainsSnapshot.toList()
    internal fun withoutUnusedProfile(id: String): SessionSettings {
        require(id !in profileSnapshot)
        return SessionSettings(profileSnapshot, assignmentSnapshot, dnsProfileId, captureMode,
            rulesSnapshot, domainsSnapshot, source?.withoutProfile(id))
    }
    internal fun withControlPorts(id: String, profile: ServerSession, saved: SavedSettings): SessionSettings {
        require(id in profileSnapshot)
        return SessionSettings(profileSnapshot + (id to profile), assignmentSnapshot, dnsProfileId, captureMode,
            rulesSnapshot, domainsSnapshot, saved)
    }
    // Compatibility accessors for the single-profile validator and its regression tests.
    private val first: ServerSession get() = profiles.values.first()
    val serverAddress: String get() = first.serverAddress
    val serverIp: Int get() = first.serverIp
    val firstPort: Int get() = first.firstPort
    val lastPort: Int get() = first.lastPort
}

class ServerSession(
    val serverAddress: String,
    val serverIp: Int,
    val firstPort: Int,
    val lastPort: Int,
    val invitation: String,
    val loginKey: String = "",
    val protocol: String? = null,
    val transport: String = "auto",
    val outer: ServerSession? = null,
)

enum class VpnLaunchSource { USER, UPDATE_BACKGROUND, UPDATE_FOREGROUND, BOOT }

data class QueuedSession(
    val requestId: Long,
    val source: VpnLaunchSource,
    val settings: SessionSettings,
)

object PendingSession {
    private val nextId = AtomicLong(1L)
    private val entries = LinkedHashMap<Long, QueuedSession>()

    @Synchronized
    fun put(source: VpnLaunchSource, settings: SessionSettings): Long {
        val requestId = nextId.getAndIncrement()
        entries[requestId] = QueuedSession(requestId, source, settings)
        return requestId
    }

    @Synchronized
    fun take(requestId: Long): QueuedSession? = entries.remove(requestId)

    @Synchronized
    fun discard(requestId: Long) {
        entries.remove(requestId)
    }

    @Synchronized
    fun clearAll() {
        entries.clear()
    }
}

object SessionValidator {
    internal fun loginKey(profileId: String, qr: ServerQr) = "$profileId/${qr.publicKey}/${qr.clientId}"

    fun endpoint(address: String, first: String, last: String): Triple<String, Int, Int> {
        val octets = address.trim().split('.')
        require(octets.size == 4 && octets.all { it.isNotEmpty() && it.length <= 3 && it.all(Char::isDigit) && it.toIntOrNull() in 0..255 }) { "Enter a numeric IPv4 server address" }
        val start = first.toIntOrNull()
        val end = last.toIntOrNull()
        require(start != null && end != null && start in 1..65535 && end in start..65535) { "Enter a valid UDP port range" }
        return Triple(octets.joinToString(".") { it.toInt().toString() }, start, end)
    }

    fun server(profile: ServerProfile, secret: InvitationSecret, transport: String = "auto"): ServerSession {
        require(!profile.requiresInvitation) { "Введите новое приглашение MIGA для сервера ${profile.name}" }
        val (address, first, last) = endpoint(profile.address, profile.firstPort.toString(), profile.lastPort.toString())
        val invitation = parseServerQr(secret.invitation)
        require(invitation.address == address && invitation.firstPort == first && invitation.lastPort == last) { "Invitation endpoint mismatch" }
        val ip = address.split('.').fold(0) { result, part -> (result shl 8) or part.toInt() }
        return ServerSession(address, ip, first, last, secret.invitation, loginKey(profile.id, invitation), invitation.protocol, transport)
    }
}

internal fun sameSimpleModeTransport(previous: SessionSettings, next: SessionSettings): Boolean {
    if (setOf(previous.captureMode, next.captureMode) !=
        setOf(CaptureMode.FULL_PUBLIC_IPV4, CaptureMode.ASSIGNED_APPS)) return false
    val old = previous.profiles.entries.singleOrNull() ?: return false
    val replacement = next.profiles.entries.singleOrNull() ?: return false
    return old.key == replacement.key &&
        old.value.outer?.loginKey == replacement.value.outer?.loginKey &&
        old.value.outer?.invitation == replacement.value.outer?.invitation &&
        old.value.outer?.transport == replacement.value.outer?.transport &&
        old.value.loginKey == replacement.value.loginKey &&
        old.value.transport == replacement.value.transport && old.value.invitation == replacement.value.invitation && old.value.serverIp == replacement.value.serverIp &&
        old.value.firstPort == replacement.value.firstPort && old.value.lastPort == replacement.value.lastPort
}
