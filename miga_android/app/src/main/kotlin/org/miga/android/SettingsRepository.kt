package org.miga.android

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.util.Base64
import java.util.UUID
import org.miga.core.Ipv4Interval
import org.miga.core.StaticIpv4Rule
import org.miga.core.StaticIpv4RuleSet
import org.miga.core.DomainNames
import org.miga.core.DomainRule
import org.miga.core.DomainRuleSet

data class ServerProfile(
    val id: String,
    val name: String,
    val address: String,
    val firstPort: Int,
    val lastPort: Int,
    val secretRef: String,
    val requiresInvitation: Boolean = false,
)

enum class CaptureMode { ASSIGNED_APPS, PUBLIC_IPV4_RULES, FULL_PUBLIC_IPV4 }

data class SavedIpv4Rule(val id: String, val profileId: String, val expression: String)
data class SavedDomainRule(val id: String, val profileId: String, val pattern: String)

data class SavedSettings(
    val schemaVersion: Int = 6,
    val profiles: List<ServerProfile> = emptyList(),
    val activeProfileId: String? = null,
    val assignments: Map<String, String> = emptyMap(),
    val dnsProfileId: String? = null,
    val captureMode: CaptureMode = CaptureMode.ASSIGNED_APPS,
    val ipv4Rules: List<SavedIpv4Rule> = emptyList(),
    val domainRules: List<SavedDomainRule> = emptyList(),
    val full: FullPreferences = FullPreferences(),
) {
    val vpnProfiles get() = profiles.filterNot { it.requiresInvitation }
    val primaryVpnProfile get() = vpnProfiles.let { available ->
        available.find { it.id == full.profileId } ?: available.find { it.id == activeProfileId } ?: available.firstOrNull()
    }
    val selectedPackages: Set<String> get() = assignments.keys
}

// Local row IDs and insertion order are not part of a routing decision.
internal fun SavedSettings.sameRoutes(other: SavedSettings): Boolean =
    assignments == other.assignments &&
        ipv4Rules.map { it.profileId to Ipv4Interval.parse(it.expression) }.toSet() ==
        other.ipv4Rules.map { it.profileId to Ipv4Interval.parse(it.expression) }.toSet() &&
        domainRules.map { it.profileId to it.pattern }.toSet() == other.domainRules.map { it.profileId to it.pattern }.toSet()

internal fun SavedSettings.withRoutesFrom(other: SavedSettings) = copy(assignments = other.assignments,
    ipv4Rules = other.ipv4Rules, domainRules = other.domainRules, dnsProfileId = other.dnsProfileId)

internal fun SavedSettings.withoutProfile(id: String): SavedSettings {
    val remaining = profiles.filterNot { it.id == id }
    val apps = assignments.filterValues { it != id }
    val ips = ipv4Rules.filterNot { it.profileId == id }
    val domains = domainRules.filterNot { it.profileId == id }
    val used = apps.values.toSet() + ips.map { it.profileId } + domains.map { it.profileId }
    val fallback = remaining.firstOrNull { !it.requiresInvitation }?.id ?: remaining.firstOrNull()?.id
    return copy(profiles = remaining, assignments = apps, ipv4Rules = ips, domainRules = domains,
        full = full.copy(profileId = if (full.profileId == id) null else full.profileId),
        activeProfileId = if (activeProfileId == id) fallback else activeProfileId,
        dnsProfileId = dnsProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
}

data class InvitationSecret(val invitation: String)

data class FullPreferences(val enabled: Boolean = false, val profileId: String? = null, val strict: Boolean = false)

data class StoredSettings(val document: String?, val full: FullPreferences = FullPreferences(), val routing: String? = null) {
    fun decode(): SavedSettings {
        val settings = SettingsCodec.decode(document)
        // A previous APK may have removed the selected profile without knowing about this preference.
        return settings.copy(full = full.copy(profileId = full.profileId?.takeIf { id -> settings.profiles.any { it.id == id } }))
    }
}

interface SettingsStore {
    suspend fun read(): StoredSettings
    suspend fun write(document: String, full: FullPreferences)
    /**
     * Atomically replaces both documents. Abstract on purpose: a silent default that drops the lists
     * document would delete the library on the next ordinary save.
     */
    suspend fun writeBoth(document: String, full: FullPreferences, routing: String?)
}

interface SecretStore {
    suspend fun put(ref: String, keys: InvitationSecret)
    suspend fun get(ref: String): InvitationSecret
    suspend fun delete(ref: String)
}

class SettingsCorrupt(message: String) : Exception(message)
class SecretUnavailable : Exception("Saved keys are unavailable; enter them again")

/** Result of a v1 settings export: bytes ready to save, or the F-47 warning about named lists. */
internal sealed interface PackageExport {
    class Ready(val bytes: ByteArray) : PackageExport
    data object ListsConfirmation : PackageExport
}

/** Raised by [SettingsRepository.exportPackage] when named lists would stay behind. */
class ListsExportConfirmationRequired : IllegalStateException(LISTS_EXPORT_CONFIRM)

/** A single versioned binary document in DataStore. Secret bytes never enter this codec. */
object SettingsCodec {
    fun encode(settings: SavedSettings): String {
        validate(settings)
        val bytes = ByteArrayOutputStream()
        DataOutputStream(bytes).use { out ->
            out.writeInt(settings.schemaVersion)
            out.writeInt(settings.profiles.size)
            settings.profiles.forEach { profile ->
                out.writeUTF(profile.id)
                out.writeUTF(profile.name)
                out.writeUTF(profile.address)
                out.writeInt(profile.firstPort)
                out.writeInt(profile.lastPort)
                out.writeUTF(profile.secretRef)
                out.writeBoolean(profile.requiresInvitation)
            }
            out.writeBoolean(settings.activeProfileId != null)
            settings.activeProfileId?.let(out::writeUTF)
            out.writeInt(settings.assignments.size)
            settings.assignments.toSortedMap().forEach { (name, id) -> out.writeUTF(name); out.writeUTF(id) }
            out.writeBoolean(settings.dnsProfileId != null)
            settings.dnsProfileId?.let(out::writeUTF)
            out.writeUTF(settings.captureMode.name)
            out.writeInt(settings.ipv4Rules.size)
            settings.ipv4Rules.forEach { rule ->
                out.writeUTF(rule.id)
                out.writeUTF(rule.profileId)
                out.writeUTF(rule.expression)
            }
            out.writeInt(settings.domainRules.size)
            settings.domainRules.forEach { rule ->
                out.writeUTF(rule.id); out.writeUTF(rule.profileId); out.writeUTF(rule.pattern)
            }
        }
        return Base64.getEncoder().encodeToString(bytes.toByteArray())
    }

    fun decode(raw: String?): SavedSettings {
        if (raw == null) return SavedSettings()
        try {
            val bytes = Base64.getDecoder().decode(raw)
            if (bytes.size > 1_000_000) throw SettingsCorrupt("Settings are too large")
            val input = DataInputStream(ByteArrayInputStream(bytes))
            val version = input.readInt()
            if (version !in 1..6) throw SettingsCorrupt("Unsupported settings version $version; settings were kept")
            val count = input.readInt()
            if (count !in 0..100) throw SettingsCorrupt("Invalid profile count")
            val profiles = List(count) {
                ServerProfile(input.readUTF(), input.readUTF(), input.readUTF(), input.readInt(), input.readInt(), input.readUTF(),
                    if (version >= 6) input.readBoolean() else version < 5)
            }
            val active = if (input.readBoolean()) input.readUTF() else null
            val selectedCount = input.readInt()
            if (selectedCount !in 0..1000) throw SettingsCorrupt("Invalid application count")
            val assignments = if (version == 1) {
                val packages = List(selectedCount) { input.readUTF() }
                if (packages.size != packages.toSet().size || (packages.isNotEmpty() && active == null))
                    throw SettingsCorrupt("Ambiguous legacy application selection")
                packages.associateWith { active!! }
            } else List(selectedCount) { input.readUTF() to input.readUTF() }.also { rows ->
                if (rows.map { it.first }.toSet().size != rows.size) throw SettingsCorrupt("Duplicate application assignment")
            }.toMap()
            val dns = if (version == 1) active?.takeIf { it in assignments.values }
                else if (input.readBoolean()) input.readUTF() else null
            val mode = if (version >= 3) CaptureMode.valueOf(input.readUTF()) else CaptureMode.ASSIGNED_APPS
            val rules = if (version >= 3) {
                val size = input.readInt()
                if (size !in 0..1000) throw SettingsCorrupt("Invalid IPv4 rule count")
                List(size) { SavedIpv4Rule(input.readUTF(), input.readUTF(), input.readUTF()) }
            } else emptyList()
            val domains = if (version >= 4) {
                val size = input.readInt()
                if (size !in 0..1000) throw SettingsCorrupt("Invalid domain rule count")
                List(size) { SavedDomainRule(input.readUTF(), input.readUTF(), input.readUTF()) }
            } else emptyList()
            if (input.available() != 0) throw SettingsCorrupt("Invalid settings document")
            val profileIds = profiles.map { it.id }.toSet()
            require(rules.all { it.profileId in profileIds && UUID.fromString(it.id).toString() == it.id })
            require(domains.all { it.profileId in profileIds && UUID.fromString(it.id).toString() == it.id })
            require(rules.map { it.id }.distinct().size == rules.size && domains.map { it.id }.distinct().size == domains.size)
            // Retain the earliest equivalent legacy row, as in the former ordered lookup.
            val normalizedRules = rules.map { it.copy(expression = Ipv4Interval.normalize(it.expression)) }
                .distinctBy { Ipv4Interval.parse(it.expression) }
            val normalizedDomains = domains.map { it.copy(pattern = DomainNames.pattern(it.pattern)) }
                .distinctBy { it.pattern }
            return SavedSettings(6, profiles, active, assignments, dns, mode, normalizedRules, normalizedDomains).also(::validate)
        } catch (ex: SettingsCorrupt) {
            throw ex
        } catch (_: Exception) {
            throw SettingsCorrupt("Settings are damaged; existing data was kept")
        }
    }

    fun validate(settings: SavedSettings) {
        if (settings.schemaVersion != 6 || settings.captureMode == CaptureMode.FULL_PUBLIC_IPV4) throw SettingsCorrupt("Unsupported settings version; settings were kept")
        if (settings.profiles.size > 100 || settings.profiles.map { it.id }.toSet().size != settings.profiles.size ||
            settings.profiles.map { it.secretRef }.toSet().size != settings.profiles.size) throw SettingsCorrupt("Invalid profiles")
        settings.profiles.forEach {
            if (runCatching { UUID.fromString(it.id) }.getOrNull()?.toString() != it.id ||
                runCatching { UUID.fromString(it.secretRef) }.getOrNull()?.toString() != it.secretRef ||
                it.name.isBlank() || it.name.length > 80) throw SettingsCorrupt("Invalid profile identity or name")
            try { SessionValidator.endpoint(it.address, it.firstPort.toString(), it.lastPort.toString()) }
            catch (_: IllegalArgumentException) { throw SettingsCorrupt("Invalid server endpoint") }
        }
        if (settings.activeProfileId != null && settings.profiles.none { it.id == settings.activeProfileId })
            throw SettingsCorrupt("Active profile is missing")
        if (settings.assignments.size > 1000 || settings.assignments.keys.any { androidPackage(it) == null } ||
            settings.assignments.values.any { id -> settings.profiles.none { it.id == id } })
            throw SettingsCorrupt("Invalid application assignment")
        val used = settings.assignments.values.toSet() + settings.ipv4Rules.map { it.profileId } +
            settings.domainRules.map { it.profileId }
        // Legacy DNS selection is retained in the document format, but never selects a route.
        if (settings.ipv4Rules.size > 1000) throw SettingsCorrupt("Invalid IPv4 rule count")
        val parsed = try {
            settings.ipv4Rules.map { rule ->
                if (runCatching { UUID.fromString(rule.id) }.getOrNull()?.toString() != rule.id ||
                    settings.profiles.none { it.id == rule.profileId }) throw IllegalArgumentException()
                val interval = Ipv4Interval.parse(rule.expression)
                if (Ipv4Interval.normalize(rule.expression) != rule.expression) throw IllegalArgumentException()
                StaticIpv4Rule(rule.id, rule.profileId, interval)
            }
        } catch (_: IllegalArgumentException) { throw SettingsCorrupt("Invalid IPv4 rule") }
        if (parsed.map { it.interval }.distinct().size != parsed.size) throw SettingsCorrupt("Duplicate IPv4 assignment")
        try { StaticIpv4RuleSet(parsed) }
        catch (_: IllegalArgumentException) { throw SettingsCorrupt("IPv4 rules for different profiles overlap") }
        if (settings.domainRules.size > 1000) throw SettingsCorrupt("Invalid domain rule count")
        val domains = try { settings.domainRules.map { rule ->
            if (runCatching { UUID.fromString(rule.id) }.getOrNull()?.toString() != rule.id ||
                settings.profiles.none { it.id == rule.profileId }) throw IllegalArgumentException()
            DomainRule(rule.id, rule.profileId, rule.pattern)
        } } catch (_: IllegalArgumentException) { throw SettingsCorrupt("Invalid domain rule") }
        try { DomainRuleSet(domains) }
        catch (_: IllegalArgumentException) { throw SettingsCorrupt("Domain rules overlap or are duplicated") }
    }
}

class SettingsRepository(
    private val settingsStore: SettingsStore,
    private val secretStore: SecretStore,
    private val isSessionActive: () -> Boolean,
) {
    private val mutex = Mutex()
    private var lists: RoutingLists = RoutingLists()
    private var listsLoaded = false

    /** Library in memory. Safe to read after any suspending operation completed. */
    internal val library: RoutingLists get() = lists

    /** Text shown once after load() repaired a document changed by another build. */
    internal var lastNotice: String? = null
        private set

    /**
     * True when the stored `routing_lists` document cannot be decoded. The bytes stay untouched;
     * the VPN uses the routes of the main document until a valid library is written.
     */
    internal var libraryUnavailable: Boolean = false
        private set

    suspend fun load(): SavedSettings = mutex.withLock {
        lastNotice = null
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = libraryOrNull(stored.routing)
        if (current == null) {
            // A damaged library must not brick the app: the main document still opens and the VPN
            // runs on its routes. The stored routing_lists bytes are never rewritten here.
            lists = RoutingLists()
            listsLoaded = true
            lastNotice = LISTS_UNAVAILABLE_NOTICE
            return@withLock saved
        }
        libraryUnavailable = false
        lists = current
        listsLoaded = true
        var result = saved
        if (current.mode == RoutesMode.LISTS) {
            val compiled = runCatching { RoutingListsCompiler.compile(saved, current) }
            if (compiled.isSuccess) result = saved.withCompiledRoutes(compiled.getOrThrow())
        }
        val encoded = SettingsCodec.encode(result)
        var write = false
        if (stored.document != null) {
            if (result != saved) {
                if (!isSessionActive()) {
                    write = true
                    lastNotice = RECONCILE_NOTICE
                }
            } else if (stored.document != encoded) {
                requireDisconnected()
                write = true
            }
        }
        if (write) {
            currentCoroutineContext().ensureActive()
            withContext(NonCancellable) {
                settingsStore.writeBoth(encoded, result.full, RoutingListsCodec.encode(current))
            }
        }
        result
    }

    private fun requireDisconnected() {
        check(!isSessionActive()) { "Disconnect the tunnel before changing settings" }
    }

    /**
     * Decodes the stored library for an operation that needs it. A damaged document is refused
     * explicitly instead of being replaced by an empty library.
     */
    private fun requireLibrary(raw: String?): RoutingLists {
        if (raw == null) return RoutingLists()
        if (libraryUnavailable) throw ListsUnavailableException()
        return try {
            RoutingListsCodec.decode(raw)
        } catch (ex: SettingsCorrupt) {
            libraryUnavailable = true
            throw ListsUnavailableException()
        }
    }

    /** Decodes the library if possible; null means "damaged", with [libraryUnavailable] remembered. */
    private fun libraryOrNull(raw: String?): RoutingLists? {
        if (raw == null) return RoutingLists()
        if (libraryUnavailable) return null
        return try {
            RoutingListsCodec.decode(raw)
        } catch (ex: SettingsCorrupt) {
            libraryUnavailable = true
            null
        }
    }

    suspend fun saveProfile(id: String?, name: String, address: String, first: String, last: String,
                            replacement: InvitationSecret?, firstInvitation: Boolean = false,
                            deviceRequest: String? = null, expectedSecretRef: String? = null): SavedSettings = mutex.withLock {
        if (deviceRequest == null) requireDisconnected()
        else require(id == null && replacement != null && UUID.fromString(deviceRequest).toString() == deviceRequest)
        val stored = settingsStore.read()
        val old = stored.decode()
        if (deviceRequest != null) {
            val incoming = parseServerQr(checkNotNull(replacement).invitation)
            val installed = old.profiles.filter { !it.requiresInvitation && it.address == incoming.address }
                .any { parseServerQr(secretStore.get(it.secretRef).invitation).publicKey == incoming.publicKey }
            if (installed) return@withLock old
            require(old.profiles.none { it.id == deviceRequest })
        }
        val existing = old.profiles.firstOrNull { it.id == id }
        require(id == null || existing != null) { "Profile no longer exists" }
        require(expectedSecretRef == null || existing?.secretRef == expectedSecretRef) { "VPN-профиль изменился" }
        require(name.isNotBlank() && name.length <= 80) { "Enter a profile name (up to 80 characters)" }
        val endpoint = SessionValidator.endpoint(address, first, last)
        require(existing != null || replacement != null) { "Import a v2 invitation" }
        require(replacement != null || (existing!!.address == endpoint.first && existing.firstPort == endpoint.second && existing.lastPort == endpoint.third)) { "Import a new invitation to change the endpoint" }
        replacement?.let {
            val invitation = parseServerQr(it.invitation)
            require(invitation.address == endpoint.first && invitation.firstPort == endpoint.second && invitation.lastPort == endpoint.third) { "Invitation endpoint mismatch" }
        }
        val newRef = if (replacement != null) UUID.randomUUID().toString() else existing!!.secretRef
        val profile = ServerProfile(existing?.id ?: deviceRequest ?: UUID.randomUUID().toString(), name.trim(), endpoint.first,
            endpoint.second, endpoint.third, newRef, existing?.requiresInvitation == true && replacement == null)
        val profiles = if (existing == null) old.profiles + profile else old.profiles.map { if (it.id == id) profile else it }
        val updated = old.copy(profiles = profiles, activeProfileId = old.activeProfileId ?: profile.id,
            full = when {
                firstInvitation && replacement != null && stored.document == null -> old.full.copy(enabled = true, profileId = profile.id)
                old.full.enabled && old.profiles.isEmpty() -> old.full.copy(profileId = profile.id)
                else -> old.full
            })
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        // Once a new key may exist, finish the write before observing caller cancellation.
        // A write exception does not prove that DataStore did not commit: keep the new key.
        withContext(NonCancellable) {
            if (replacement != null) secretStore.put(newRef, replacement)
            settingsStore.writeBoth(encoded, updated.full, stored.routing)
            if (existing != null && replacement != null) {
                try { secretStore.delete(existing.secretRef) }
                catch (ex: CancellationException) { throw ex }
                catch (_: Exception) { /* An unused old key is safe to retain. */ }
            }
            updated
        }
    }

    internal suspend fun portTargets(update: PortUpdate): List<ServerProfile> = mutex.withLock {
        settingsStore.read().decode().vpnProfiles.filter { profile ->
            profile.address == update.host && profile.firstPort == update.oldFirst && profile.lastPort == update.oldLast &&
                update.matches(parseServerQr(secretStore.get(profile.secretRef).invitation))
        }
    }

    internal suspend fun applyPorts(profileId: String, update: PortUpdate): SavedSettings {
        val (profile, replacement) = mutex.withLock {
            requireDisconnected()
            val profile = settingsStore.read().decode().vpnProfiles.single { it.id == profileId }
            profile to update.apply(parseServerQr(secretStore.get(profile.secretRef).invitation))
        }
        return saveProfile(profile.id, profile.name, profile.address, update.first.toString(), update.last.toString(),
            replacement, expectedSecretRef = profile.secretRef)
    }

    suspend fun renameProfile(id: String, name: String, address: String): SavedSettings = mutex.withLock {
        requireDisconnected()
        val stored = settingsStore.read()
        val old = stored.decode()
        val existing = old.profiles.firstOrNull { it.id == id }
            ?: throw IllegalArgumentException("Profile no longer exists")
        require(name.isNotBlank() && name.length <= 80) { "Enter a profile name (up to 80 characters)" }
        require(SessionValidator.endpoint(address, "1", "1").first == existing.address) {
            "Server address changed; import a new v2 invitation"
        }
        val updated = old.copy(profiles = old.profiles.map { if (it.id == id) it.copy(name = name.trim()) else it })
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) { settingsStore.writeBoth(encoded, updated.full, stored.routing); updated }
    }

    suspend fun deleteProfile(id: String): SavedSettings = deleteProfile(id, cascade = false) { false }

    internal suspend fun loginPolicyKey(id: String): String = mutex.withLock {
        val profile = settingsStore.read().decode().profiles.single { it.id == id }
        SessionValidator.loginKey(profile.id, parseServerQr(secretStore.get(profile.secretRef).invitation))
    }

    internal suspend fun invitationIdentity(id: String): VpnIdentity? = mutex.withLock {
        val profile = settingsStore.read().decode().profiles.singleOrNull { it.id == id }
            ?: error("Профиль уже удалён")
        if (profile.requiresInvitation) return@withLock null
        val qr = parseServerQr(secretStore.get(profile.secretRef).invitation)
        VpnIdentity(qr.address, qr.publicKey)
    }

    internal suspend fun deleteConnection(id: String, unusedBySession: () -> Boolean) =
        deleteProfile(id, cascade = true, unusedBySession)

    private suspend fun deleteProfile(id: String, cascade: Boolean, unusedBySession: () -> Boolean): SavedSettings = mutex.withLock {
        val stored = settingsStore.read()
        val old = stored.decode()
        if (!cascade || !unusedBySession()) requireDisconnected()
        val profile = old.profiles.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Профиль уже удалён")
        val current = libraryOrNull(stored.routing)
        if (!cascade) {
            require(id !in old.assignments.values && old.ipv4Rules.none { it.profileId == id } &&
                old.domainRules.none { it.profileId == id }) { "Remove rules before deleting this profile" }
            // A damaged library cannot be checked for bindings; its bytes are kept as they are.
            if (current != null && current.mode == RoutesMode.LISTS) require(current.lists.none { it.serverId == id }) {
                "Remove rules before deleting this profile"
            }
        }
        if (current == null) {
            val updated = old.withoutProfile(id)
            val encoded = SettingsCodec.encode(updated)
            currentCoroutineContext().ensureActive()
            withContext(NonCancellable) {
                settingsStore.writeBoth(encoded, updated.full, stored.routing)
                try { secretStore.delete(profile.secretRef) }
                catch (ex: CancellationException) { throw ex }
                catch (_: Exception) { /* An unused key is safe to retain. */ }
                updated
            }
        } else {
            // A deleted profile must not stay bound to a list nor keep rules in the inactive set.
            val updatedLibrary = current.copy(
                lists = current.lists.map { if (it.serverId == id) it.copy(serverId = null) else it },
                ordinary = OrdinaryRoutes(
                    assignments = current.ordinary.assignments.filterValues { it != id },
                    ipv4 = current.ordinary.ipv4.filterNot { it.profileId == id },
                    domains = current.ordinary.domains.filterNot { it.profileId == id },
                ),
            )
            var updated = old.withoutProfile(id)
            if (updatedLibrary.mode == RoutesMode.LISTS) {
                updated = updated.withCompiledRoutes(RoutingListsCompiler.compile(updated, updatedLibrary))
            }
            val encoded = SettingsCodec.encode(updated)
            currentCoroutineContext().ensureActive()
            withContext(NonCancellable) {
                settingsStore.writeBoth(encoded, updated.full, RoutingListsCodec.encode(updatedLibrary))
                lists = updatedLibrary
                listsLoaded = true
                // If write throws, its commit status is unknown. Retain the old key.
                try { secretStore.delete(profile.secretRef) }
                catch (ex: CancellationException) { throw ex }
                catch (_: Exception) { /* An unused key is safe to retain. */ }
                updated
            }
        }
    }

    suspend fun setFullMode(enabled: Boolean) = mutate {
        it.copy(full = it.full.copy(enabled = enabled, profileId = it.full.profileId ?: it.activeProfileId))
    }

    suspend fun setFullProfile(id: String) = mutate {
        require(it.profiles.any { profile -> profile.id == id }) { "Profile no longer exists" }
        it.copy(full = it.full.copy(profileId = id))
    }

    internal suspend fun configureRouting(profileId: String?, full: Boolean) = mutate { old ->
        require(!full || profileId != null) { "Добавьте VPN-сервер" }
        require(profileId == null || old.vpnProfiles.any { it.id == profileId }) { "Профиль недоступен" }
        old.copy(full = old.full.copy(enabled = full, profileId = profileId))
    }

    internal suspend fun confirmMode(installed: FullPreferences) = mutate(allowDuringSession = true) {
        it.copy(full = installed)
    }

    /**
     * Read-only copy of the stored mode. Unlike [load] it never repairs the document and never
     * requires a disconnected session, so it can classify a failed write while the VPN runs.
     */
    internal suspend fun storedFull(): FullPreferences? = try {
        settingsStore.read().full
    } catch (ex: CancellationException) {
        throw ex
    } catch (_: Exception) {
        null
    }

    /** Read-only saved document without [load]'s repair; safe while a session is active. */
    internal suspend fun storedSettings(): SavedSettings? = try {
        settingsStore.read().decode()
    } catch (ex: CancellationException) {
        throw ex
    } catch (_: Exception) {
        null
    }

    internal suspend fun editRules(profileId: String, type: RouteTab, values: Set<String>, add: Boolean,
        approved: Map<String, String> = emptyMap()) = mutate(allowDuringSession = true, requireOrdinaryMode = true) { old ->
        require(old.profiles.any { it.id == profileId }) { "Профиль удалён" }
        if (add) old.requireRuleApproval(type, values, profileId, approved)
        val updated = when (type) {
            RouteTab.APPS -> {
                val own = old.assignments.filterValues { it == profileId }.keys
                if (add) {
                    values.forEach { name ->
                        require(!name.endsWith(".exe", ignoreCase = true)) { "Файлы EXE относятся к Windows. Введите имя пакета Android." }
                        require(androidPackage(name) != null) { "Недопустимое имя пакета Android: $name" }
                    }
                    old.copy(assignments = old.assignments + values.associateWith { profileId })
                } else old.copy(assignments = old.assignments - values.intersect(own))
            }
            RouteTab.IP -> {
                val rules = if (add) {
                    val byInterval = old.ipv4Rules.associateBy { Ipv4Interval.parse(it.expression) }
                    val requested = values.map(Ipv4Interval::normalize).associateBy(Ipv4Interval::parse)
                    val fixed = old.ipv4Rules.filterNot { Ipv4Interval.parse(it.expression) in requested }
                    requested.forEach { (interval, value) ->
                        require(fixed.none { it.profileId != profileId && Ipv4Interval.parse(it.expression).overlaps(interval) }) {
                            "Диапазон пересекает другое правило другого сервера: $value"
                        }
                    }
                    fixed + requested.map { (interval, value) ->
                        byInterval[interval]?.let { it.copy(profileId = profileId) }
                            ?: SavedIpv4Rule(UUID.randomUUID().toString(), profileId, value)
                    }
                } else old.ipv4Rules.filterNot { it.profileId == profileId && it.expression in values }
                old.copy(ipv4Rules = rules)
            }
            RouteTab.DOMAINS -> {
                val rules = if (add) {
                    val requested = values.map(DomainNames::pattern).toSet()
                    val fixed = old.domainRules.filterNot { it.pattern in requested }
                    requested.forEach { value ->
                        require(fixed.none { it.profileId != profileId && DomainNames.overlap(it.pattern, value) }) {
                            "Домен пересекает другое правило другого сервера: $value"
                        }
                    }
                    val byPattern = old.domainRules.associateBy { it.pattern }
                    fixed + requested.map { value ->
                        byPattern[value]?.let { it.copy(profileId = profileId) }
                            ?: SavedDomainRule(UUID.randomUUID().toString(), profileId, value)
                    }
                } else old.domainRules.filterNot { it.profileId == profileId && it.pattern in values }
                old.copy(domainRules = rules)
            }
        }
        val used = updated.assignments.values.toSet() + updated.ipv4Rules.map { it.profileId } + updated.domainRules.map { it.profileId }
        updated.copy(dnsProfileId = updated.dnsProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
    }

    suspend fun setStrictFullMode(strict: Boolean) = mutate { it.copy(full = it.full.copy(strict = strict)) }

    suspend fun selectProfile(id: String): SavedSettings = mutate {
        require(it.profiles.any { profile -> profile.id == id }) { "Profile no longer exists" }
        it.copy(activeProfileId = id)
    }


    suspend fun togglePackage(name: String): SavedSettings = mutate(requireOrdinaryMode = true) {
        require(androidPackage(name) != null) { "Invalid package name" }
        val id = it.activeProfileId ?: throw IllegalArgumentException("Choose a profile")
        val assignments = if (name in it.assignments) it.assignments - name else it.assignments + (name to id)
        val used = assignments.values.toSet() + it.ipv4Rules.map { rule -> rule.profileId } +
            it.domainRules.map { rule -> rule.profileId }
        it.copy(assignments = assignments, dnsProfileId = it.dnsProfileId?.takeIf { dns -> dns in used }
            ?: id.takeIf { it in used } ?: used.sorted().firstOrNull())
    }

    suspend fun assignPackage(name: String, profileId: String?, approved: Map<String, String> = emptyMap()): SavedSettings = mutate(allowDuringSession = true, requireOrdinaryMode = true) {
        require(androidPackage(name) != null) { "Invalid package name" }
        require(profileId == null || it.profiles.any { profile -> profile.id == profileId }) { "Profile no longer exists" }
        if (profileId != null) it.requireRuleApproval(RouteTab.APPS, setOf(name), profileId, approved)
        val assignments = if (profileId == null) it.assignments - name else it.assignments + (name to profileId)
        val used = assignments.values.toSet() + it.ipv4Rules.map { rule -> rule.profileId } +
            it.domainRules.map { rule -> rule.profileId }
        it.copy(assignments = assignments, dnsProfileId = it.dnsProfileId?.takeIf { dns -> dns in used }
            ?: it.activeProfileId?.takeIf { active -> active in used } ?: used.sorted().firstOrNull())
    }

    suspend fun selectDnsProfile(id: String): SavedSettings = mutate {
        require(id in it.assignments.values || it.ipv4Rules.any { rule -> rule.profileId == id } ||
            it.domainRules.any { rule -> rule.profileId == id }) {
            "Assign an application, IPv4, or domain rule to this DNS profile first"
        }
        it.copy(dnsProfileId = id)
    }

    suspend fun saveIpv4Rule(id: String?, profileId: String, expression: String, approved: Map<String, String> = emptyMap()): SavedSettings = mutate(allowDuringSession = true, requireOrdinaryMode = true) { old ->
        require(old.profiles.any { it.id == profileId }) { "Profile no longer exists" }
        val canonical = Ipv4Interval.normalize(expression)
        val existing = old.ipv4Rules.firstOrNull { it.id == id }
        require(id == null || existing != null) { "Rule no longer exists" }
        old.requireRuleApproval(RouteTab.IP, setOf(expression), profileId, approved)
        val interval = Ipv4Interval.parse(canonical)
        val exact = old.ipv4Rules.firstOrNull { Ipv4Interval.parse(it.expression) == interval }
        val rule = SavedIpv4Rule(exact?.id ?: existing?.id ?: UUID.randomUUID().toString(), profileId, canonical)
        val remaining = old.ipv4Rules.filterNot { it.id == id || it.id == exact?.id }
        if (remaining.any { it.profileId != profileId && Ipv4Interval.parse(it.expression).overlaps(interval) }) {
            throw SettingsCorrupt("Диапазон пересекает другое правило другого сервера: $canonical")
        }
        val rules = remaining + rule
        val used = old.assignments.values.toSet() + rules.map { it.profileId } + old.domainRules.map { it.profileId }
        old.copy(ipv4Rules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used } ?: profileId)
    }

    suspend fun deleteIpv4Rule(id: String): SavedSettings = mutate(allowDuringSession = true, requireOrdinaryMode = true) { old ->
        require(old.ipv4Rules.any { it.id == id }) { "Rule no longer exists" }
        val rules = old.ipv4Rules.filterNot { it.id == id }
        val used = old.assignments.values.toSet() + rules.map { it.profileId } + old.domainRules.map { it.profileId }
        old.copy(ipv4Rules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used }
            ?: old.activeProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
    }

    suspend fun saveDomainRule(id: String?, profileId: String, pattern: String, approved: Map<String, String> = emptyMap()): SavedSettings = mutate(allowDuringSession = true, requireOrdinaryMode = true) { old ->
        require(old.profiles.any { it.id == profileId }) { "Profile no longer exists" }
        val existing = old.domainRules.firstOrNull { it.id == id }
        require(id == null || existing != null) { "Rule no longer exists" }
        old.requireRuleApproval(RouteTab.DOMAINS, setOf(pattern), profileId, approved)
        val canonical = DomainNames.pattern(pattern)
        val exact = old.domainRules.firstOrNull { it.pattern == canonical }
        val rule = SavedDomainRule(exact?.id ?: existing?.id ?: UUID.randomUUID().toString(), profileId, canonical)
        val remaining = old.domainRules.filterNot { it.id == id || it.id == exact?.id }
        if (remaining.any { it.profileId != profileId && DomainNames.overlap(it.pattern, canonical) }) {
            throw SettingsCorrupt("Домен пересекает другое правило другого сервера: $canonical")
        }
        val rules = remaining + rule
        val used = old.assignments.values.toSet() + old.ipv4Rules.map { it.profileId } + rules.map { it.profileId }
        old.copy(domainRules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used } ?: profileId)
    }

    suspend fun deleteDomainRule(id: String): SavedSettings = mutate(allowDuringSession = true, requireOrdinaryMode = true) { old ->
        require(old.domainRules.any { it.id == id }) { "Rule no longer exists" }
        val rules = old.domainRules.filterNot { it.id == id }
        val used = old.assignments.values.toSet() + old.ipv4Rules.map { it.profileId } + rules.map { it.profileId }
        old.copy(domainRules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used }
            ?: old.activeProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
    }

    // ===== Named routing lists =====
    //
    // Every operation reads stored.routing (the source of truth), mutates the library in memory,
    // recompiles the mirror and writes both documents in one writeBoth. Operations of gates 1-3
    // return ListConflict instead of throwing.

    suspend fun switchRoutesMode(mode: RoutesMode): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        if (current.mode == mode) return@withLock ListUpdate(saved, current)
        val updated = when (mode) {
            RoutesMode.LISTS -> {
                val seeded = if (current.seeded) current else RoutingListsCompiler.seed(saved).copy(seeded = true)
                seeded.copy(mode = RoutesMode.LISTS, ordinary = saved.ordinaryRoutes())
            }
            RoutesMode.ORDINARY -> current.copy(mode = RoutesMode.ORDINARY)
        }
        val settings = when (updated.mode) {
            RoutesMode.LISTS -> saved.withCompiledRoutes(RoutingListsCompiler.compile(saved, updated))
            RoutesMode.ORDINARY -> saved.withOrdinaryRoutes(updated.ordinary)
        }
        saveLists(settings, updated)
    }

    suspend fun createList(name: String): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        require(RoutingListsCodec.validName(name.trim()) != null) { "Введите название списка (до 80 символов)" }
        require(current.lists.size < RoutingListsCodec.MAX_LISTS) { "Списков может быть не больше 100." }
        val list = NamedList(UUID.randomUUID().toString(), name.trim())
        val updated = current.copy(lists = current.lists + list)
        saveLists(rewritten(saved, updated), updated, createdListId = list.id)
    }

    suspend fun renameList(id: String, name: String): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        require(current.lists.any { it.id == id }) { "Список не найден" }
        require(RoutingListsCodec.validName(name.trim()) != null) { "Введите название списка (до 80 символов)" }
        val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(name = name.trim()) else it })
        saveLists(rewritten(saved, updated), updated)
    }

    suspend fun deleteList(id: String): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        require(current.lists.any { it.id == id }) { "Список не найден" }
        val updated = current.copy(lists = current.lists.filterNot { it.id == id })
        saveLists(rewritten(saved, updated), updated)
    }

    suspend fun clearList(id: String): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        require(current.lists.any { it.id == id }) { "Список не найден" }
        val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(entries = ListEntries()) else it })
        saveLists(rewritten(saved, updated), updated)
    }

    /** Gate 1: enabling checks conflicts; [fix] resolves one conflict atomically. */
    suspend fun setListEnabled(id: String, enabled: Boolean, fix: ListConflictFix? = null): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        val subject = current.lists.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Список не найден")
        if (!enabled) {
            val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(enabled = false) else it })
            return@withLock saveLists(rewritten(saved, updated), updated)
        }
        var draft = current
        if (fix != null) draft = applyFix(draft, id, fix)
        val candidate = draft.lists.first { it.id == id }.copy(enabled = true)
        val remaining = RoutingListsCompiler.conflicts(draft, saved.profiles, candidate)
        if (remaining.isEmpty()) {
            val updated = draft.copy(lists = draft.lists.map { if (it.id == id) it.copy(enabled = true) else it })
            return@withLock saveLists(rewritten(saved, updated), updated)
        }
        if (fix == null || draft == current) return@withLock ListUpdate(saved, current, conflicts = remaining)
        saveLists(rewritten(saved, draft), draft, conflicts = remaining)
    }

    /** Gate 2: changing the server of an enabled list checks conflicts. */
    suspend fun setListServer(id: String, serverId: String?, fix: ListConflictFix? = null): ListUpdate =
        setListServer(id, serverId, listOfNotNull(fix))

    /** All server-change fixes are applied to a clone and written once, or not at all. */
    suspend fun setListServer(id: String, serverId: String?, fixes: List<ListConflictFix>): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        val subject = current.lists.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Список не найден")
        val moved = current.copy(lists = current.lists.map { if (it.id == id) it.copy(serverId = serverId) else it })
        if (!subject.enabled && fixes.isEmpty()) return@withLock saveLists(rewritten(saved, moved), moved)
        var draft = moved
        for (fix in fixes) draft = applyFix(draft, id, fix)
        val candidate = draft.lists.first { it.id == id }.copy(enabled = true)
        val remaining = RoutingListsCompiler.conflicts(draft, saved.profiles, candidate)
        if (remaining.isNotEmpty()) return@withLock ListUpdate(saved, current, conflicts = remaining)
        val updated = draft.copy(lists = draft.lists.map { if (it.id == id) it.copy(enabled = true) else it })
        saveLists(rewritten(saved, updated), updated)
    }

    /** Gate 3: saving the content of an enabled list checks conflicts for the new elements. */
    internal suspend fun addListEntries(id: String, tab: RouteTab, values: Set<String>, skipConflicting: Boolean = false): ListUpdate =
        mutex.withLock {
            val stored = settingsStore.read()
            val saved = stored.decode()
            val current = requireLibrary(stored.routing)
            val subject = current.lists.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Список не найден")
            val normalized = values.map { normalizeEntry(tab, it) }
            if (normalized.isEmpty()) return@withLock ListUpdate(saved, current)
            val additions = linkedMapOf<EntryKind, List<String>>()
            for ((kind, typed) in normalized.groupBy({ it.first }, { it.second })) {
                var candidates = distinctEntries(kind, typed)
                if (subject.enabled && subject.serverId != null) {
                    var conflicts = conflictsForEntries(current, saved.profiles, subject, kind, candidates)
                    if (conflicts.isNotEmpty()) {
                        if (!skipConflicting) return@withLock ListUpdate(saved, current, conflicts = conflicts)
                        for (conflict in conflicts) {
                            val other = current.lists.first { it.id == conflict.otherListId }
                            candidates = candidates.filterNot { exactEntry(kind, it, other.entries) }
                        }
                        conflicts = conflictsForEntries(current, saved.profiles, subject, kind, candidates)
                        if (conflicts.isNotEmpty()) return@withLock ListUpdate(saved, current, conflicts = conflicts)
                    }
                }
                additions[kind] = candidates
            }
            var entries = subject.entries
            for ((kind, typed) in additions) entries = merged(entries, kind, typed)
            if (entries == subject.entries) return@withLock ListUpdate(saved, current)
            if (entries.apps.size > RoutingListsCodec.MAX_ENTRIES || entries.ipv4.size > RoutingListsCodec.MAX_ENTRIES ||
                entries.ipv6.size > RoutingListsCodec.MAX_ENTRIES || entries.domains.size > RoutingListsCodec.MAX_ENTRIES
            ) throw SettingsCorrupt(LISTS_LIMIT)
            val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(entries = entries) else it })
            saveLists(rewritten(saved, updated), updated)
        }

    internal suspend fun removeListEntries(id: String, tab: RouteTab, values: Set<String>): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        val subject = current.lists.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Список не найден")
        val keys = values.mapNotNull { ListInput.key(tab, it) }.toSet()
        val entries = when (tab) {
            RouteTab.APPS -> subject.entries.copy(
                apps = subject.entries.apps.filterNot { ListInput.key(RouteTab.APPS, it) in keys })
            RouteTab.IP -> subject.entries.copy(
                ipv4 = subject.entries.ipv4.filterNot { ListInput.key(RouteTab.IP, it) in keys },
                ipv6 = subject.entries.ipv6.filterNot { ListInput.key(RouteTab.IP, it) in keys })
            RouteTab.DOMAINS -> subject.entries.copy(
                domains = subject.entries.domains.filterNot { ListInput.key(RouteTab.DOMAINS, it) in keys })
        }
        if (entries == subject.entries) return@withLock ListUpdate(saved, current)
        val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(entries = entries) else it })
        saveLists(rewritten(saved, updated), updated)
    }

    /** Atomic canonical replacement: normalize, deduplicate, limit-check and conflict-check before one write. */
    internal suspend fun replaceListEntry(id: String, tab: RouteTab, old: String, new: String): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        val subject = current.lists.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Список не найден")
        val oldKey = ListInput.key(tab, old) ?: throw IllegalArgumentException("Недопустимое старое значение")
        val (newKind, newValue) = normalizeEntry(tab, new)
        val newKey = ListInput.key(tab, newValue) ?: throw IllegalArgumentException("Недопустимое новое значение")
        if (oldKey == newKey) return@withLock ListUpdate(saved, current)

        fun replaced(values: List<String>, valueTab: RouteTab): Pair<List<String>, Boolean> {
            var hit = false
            val mapped = values.map {
                if (ListInput.key(valueTab, it) == oldKey) { hit = true; newValue } else it
            }
            return mapped to hit
        }

        val entries = when (tab) {
            RouteTab.APPS -> {
                var (apps, hit) = replaced(subject.entries.apps, RouteTab.APPS)
                if (!hit) apps = apps + newValue
                subject.entries.copy(apps = apps.distinctBy { ListInput.key(RouteTab.APPS, it) })
            }
            RouteTab.IP -> {
                val ipv4 = subject.entries.ipv4.filterNot { ListInput.key(RouteTab.IP, it) == oldKey }.toMutableList()
                val ipv6 = subject.entries.ipv6.filterNot { ListInput.key(RouteTab.IP, it) == oldKey }.toMutableList()
                when (newKind) {
                    EntryKind.IPV4 -> if (ipv4.none { ListInput.key(RouteTab.IP, it) == newKey }) ipv4 += newValue
                    EntryKind.IPV6 -> if (ipv6.none { ListInput.key(RouteTab.IP, it) == newKey }) ipv6 += newValue
                    EntryKind.APP, EntryKind.DOMAIN -> throw IllegalArgumentException("Недопустимое новое значение")
                }
                subject.entries.copy(
                    ipv4 = ipv4.distinctBy { ListInput.key(RouteTab.IP, it) },
                    ipv6 = ipv6.distinctBy { ListInput.key(RouteTab.IP, it) })
            }
            RouteTab.DOMAINS -> {
                var (domains, hit) = replaced(subject.entries.domains, RouteTab.DOMAINS)
                if (!hit) domains = domains + newValue
                subject.entries.copy(domains = domains.distinctBy { ListInput.key(RouteTab.DOMAINS, it) })
            }
        }
        if (entries.apps.size > RoutingListsCodec.MAX_ENTRIES || entries.ipv4.size > RoutingListsCodec.MAX_ENTRIES ||
            entries.ipv6.size > RoutingListsCodec.MAX_ENTRIES || entries.domains.size > RoutingListsCodec.MAX_ENTRIES
        ) throw SettingsCorrupt(LISTS_LIMIT)
        val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(entries = entries) else it })
        if (subject.enabled && subject.serverId != null) {
            val conflicts = RoutingListsCompiler.conflicts(updated, saved.profiles)
                .filter { it.listId == id || it.otherListId == id }
            if (conflicts.isNotEmpty()) return@withLock ListUpdate(saved, current, conflicts = conflicts)
        }
        saveLists(rewritten(saved, updated), updated)
    }

    /**
     * Replaces addresses and domains (A11). Values are classified as IPv4, IPv6 or domain, so one
     * multiline field can hold all hosts; applications are kept.
     */
    suspend fun replaceListHosts(id: String, hosts: List<String>, skipConflicting: Boolean = false): ListUpdate = mutex.withLock {
        val stored = settingsStore.read()
        val saved = stored.decode()
        val current = requireLibrary(stored.routing)
        val subject = current.lists.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Список не найден")
        val ipv4 = mutableListOf<String>()
        val ipv6 = mutableListOf<String>()
        val domains = mutableListOf<String>()
        for (raw in hosts) {
            val value = raw.trim()
            if (value.isEmpty()) continue
            when {
                ':' in value -> ipv6 += Ipv6Text.normalize(value)
                    ?: throw IllegalArgumentException("неверный формат IPv6")
                runCatching { Ipv4Interval.normalize(value) }.isSuccess -> ipv4 += Ipv4Interval.normalize(value)
                else -> domains += DomainNames.pattern(value)
            }
        }
        val entries = ListEntries(
            apps = subject.entries.apps,
            ipv4 = ipv4.distinctBy { Ipv4Interval.parse(it) }.sortedBy { Ipv4Interval.parse(it).first },
            ipv6 = ipv6.distinct().sorted(),
            domains = domains.distinct().sorted(),
        )
        if (entries.apps.size > RoutingListsCodec.MAX_ENTRIES || entries.ipv4.size > RoutingListsCodec.MAX_ENTRIES ||
            entries.ipv6.size > RoutingListsCodec.MAX_ENTRIES || entries.domains.size > RoutingListsCodec.MAX_ENTRIES
        ) throw SettingsCorrupt(LISTS_LIMIT)
        var replacement = entries
        if (subject.enabled && subject.serverId != null) {
            var candidate = subject.copy(enabled = true, entries = replacement.copy(apps = emptyList()))
            var conflicts = RoutingListsCompiler.conflicts(current, saved.profiles, candidate)
            if (conflicts.isNotEmpty() && skipConflicting) {
                val filteredIpv4 = replacement.ipv4.toMutableList()
                val filteredDomains = replacement.domains.toMutableList()
                for (conflict in conflicts) {
                    val other = current.lists.firstOrNull { it.id == conflict.otherListId } ?: continue
                    val otherIps = other.entries.ipv4.map { Ipv4Interval.parse(it) }.toSet()
                    filteredIpv4.removeAll { value -> Ipv4Interval.parse(value) in otherIps }
                    filteredDomains.removeAll { value -> value in other.entries.domains }
                }
                replacement = replacement.copy(ipv4 = filteredIpv4, domains = filteredDomains)
                candidate = subject.copy(enabled = true, entries = replacement.copy(apps = emptyList()))
                conflicts = RoutingListsCompiler.conflicts(current, saved.profiles, candidate)
            }
            if (conflicts.isNotEmpty()) return@withLock ListUpdate(saved, current,
                conflicts = conflicts.map { it.copy(reason = ConflictReason.COMPOSITION) })
        }
        val updated = current.copy(lists = current.lists.map { if (it.id == id) it.copy(entries = replacement) else it })
        saveLists(rewritten(saved, updated), updated)
    }

    private fun rewritten(saved: SavedSettings, library: RoutingLists): SavedSettings =
        if (library.mode == RoutesMode.LISTS) saved.withCompiledRoutes(RoutingListsCompiler.compile(saved, library)) else saved

    private suspend fun saveLists(settings: SavedSettings, library: RoutingLists,
        conflicts: List<ListConflict> = emptyList(), createdListId: String? = null): ListUpdate {
        val encoded = SettingsCodec.encode(settings)
        val routing = RoutingListsCodec.encode(library)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            settingsStore.writeBoth(encoded, settings.full, routing)
            lists = library
            listsLoaded = true
        }
        return ListUpdate(settings, library, conflicts, createdListId)
    }

    private fun applyFix(library: RoutingLists, listId: String, fix: ListConflictFix): RoutingLists = when (fix) {
        is ListConflictFix.MoveServer -> library.copy(lists = library.lists.map {
            if (it.id == listId) it.copy(serverId = fix.serverId) else it
        })
        is ListConflictFix.DisableOther -> library.copy(lists = library.lists.map {
            if (it.id == fix.listId) it.copy(enabled = false) else it
        })
        is ListConflictFix.RemoveCommon -> {
            val other = library.lists.firstOrNull { it.id == fix.otherListId }
            if (other == null) library else library.copy(lists = library.lists.map { list ->
                if (list.id != listId) list else list.copy(entries = subtractEntries(list.entries, other.entries))
            })
        }
    }

    private fun subtractEntries(entries: ListEntries, other: ListEntries): ListEntries {
        val otherApps = other.apps.toSet()
        val otherIps = other.ipv4.map { Ipv4Interval.parse(it) }.toSet()
        val otherDomains = other.domains.toSet()
        return entries.copy(
            apps = entries.apps.filterNot { it in otherApps },
            ipv4 = entries.ipv4.filterNot { Ipv4Interval.parse(it) in otherIps },
            domains = entries.domains.filterNot { it in otherDomains },
        )
    }

    private fun normalizeEntry(tab: RouteTab, value: String): Pair<EntryKind, String> = when (tab) {
        RouteTab.APPS -> EntryKind.APP to (androidPackage(value.trim())
            ?: throw IllegalArgumentException("Недопустимое имя пакета Android: $value"))
        RouteTab.IP -> if (':' in value) EntryKind.IPV6 to (Ipv6Text.normalize(value)
            ?: throw IllegalArgumentException("неверный формат IPv6"))
            else EntryKind.IPV4 to Ipv4Interval.normalize(value)
        RouteTab.DOMAINS -> EntryKind.DOMAIN to DomainNames.pattern(value)
    }

    private fun conflictsForEntries(library: RoutingLists, profiles: List<ServerProfile>, subject: NamedList,
        kind: EntryKind, values: List<String>): List<ListConflict> {
        if (values.isEmpty()) return emptyList()
        val candidate = subject.copy(enabled = true, entries = when (kind) {
            EntryKind.APP -> ListEntries(apps = values)
            EntryKind.IPV4 -> ListEntries(ipv4 = values)
            EntryKind.IPV6 -> ListEntries(ipv6 = values)
            EntryKind.DOMAIN -> ListEntries(domains = values)
        })
        return RoutingListsCompiler.conflicts(library, profiles, candidate)
            .map { it.copy(reason = ConflictReason.COMPOSITION) }
    }

    private fun exactEntry(kind: EntryKind, value: String, other: ListEntries): Boolean = when (kind) {
        EntryKind.APP -> value in other.apps
        EntryKind.IPV4 -> other.ipv4.any { Ipv4Interval.parse(it) == Ipv4Interval.parse(value) }
        EntryKind.IPV6 -> value in other.ipv6
        EntryKind.DOMAIN -> value in other.domains
    }

    private fun merged(entries: ListEntries, kind: EntryKind, values: List<String>): ListEntries = when (kind) {
        EntryKind.APP -> entries.copy(apps = (entries.apps + values).distinct().sorted())
        EntryKind.IPV4 -> entries.copy(ipv4 = (entries.ipv4 + values).distinctBy { Ipv4Interval.parse(it) }
            .sortedBy { Ipv4Interval.parse(it).first })
        EntryKind.IPV6 -> entries.copy(ipv6 = (entries.ipv6 + values).distinct().sorted())
        EntryKind.DOMAIN -> entries.copy(domains = (entries.domains + values).distinct().sorted())
    }

    private fun distinctEntries(kind: EntryKind, values: List<String>): List<String> = when (kind) {
        EntryKind.IPV4 -> values.distinctBy { Ipv4Interval.parse(it) }
        else -> values.distinct()
    }

    private enum class EntryKind { APP, IPV4, IPV6, DOMAIN }

    internal suspend fun exportInvitation(id: String): String = mutex.withLock {
        val profile = settingsStore.read().decode().profiles.singleOrNull { it.id == id }
            ?: error("Выбранный профиль больше недоступен")
        invitationForShare(profile)
    }

    private suspend fun invitationForShare(profile: ServerProfile): String {
        require(!profile.requiresInvitation) { "У профиля нет действующего приглашения" }
        return SessionValidator.server(profile, secretStore.get(profile.secretRef)).invitation
    }

    /**
     * Prepares a v1 export. When the ordinary-mode library still holds named lists, the caller has
     * to show the F-47 warning and repeat the call with [listsConfirmed] = true.
     */
    internal suspend fun requestExport(ids: Set<String>, withAccess: Set<String>,
        listsConfirmed: Boolean = false): PackageExport = mutex.withLock {
        val stored = settingsStore.read()
        val library = requireLibrary(stored.routing)
        // v2 with `lists` is not implemented yet; exporting compiled rules as v1 would lie about the mode.
        require(library.mode == RoutesMode.ORDINARY) { LISTS_EXPORT_UNAVAILABLE }
        if (!listsConfirmed && library.lists.isNotEmpty()) return@withLock PackageExport.ListsConfirmation
        val saved = stored.decode()
        val profiles = saved.profiles.filter { it.id in ids }
        require(withAccess.size <= 1) { "Разрешена копия доступа только для одного профиля" }
        require(profiles.isNotEmpty() && profiles.size == ids.size && ids.containsAll(withAccess)) { "Проверьте выбор серверов" }
        val rows = profiles.map { profile ->
            val invitation = if (profile.id in withAccess) invitationForShare(profile) else null
            SharedServer(profile.id, profile.name, profile.address, profile.firstPort, profile.lastPort,
                saved.assignments.filterValues { it == profile.id }.keys.sorted(),
                saved.ipv4Rules.filter { it.profileId == profile.id }.map { it.expression }.distinctBy(Ipv4Interval::parse),
                saved.domainRules.filter { it.profileId == profile.id }.map { it.pattern }, invitation)
        }
        val primary = saved.full.profileId ?: saved.activeProfileId
        val routing = primary?.takeIf { it in ids }?.let { SharedRouting(it, !saved.full.enabled) }
        val bytes = UserPackageCodec.encode(UserPackage(rows, "android", routing))
        UserPackageCodec.read(bytes.inputStream()) // Ensure legacy local values satisfy the portable contract.
        PackageExport.Ready(bytes)
    }

    internal suspend fun exportPackage(ids: Set<String>, withAccess: Set<String>): ByteArray =
        when (val result = requestExport(ids, withAccess)) {
            is PackageExport.Ready -> result.bytes
            PackageExport.ListsConfirmation -> throw ListsExportConfirmationRequired()
        }

    internal suspend fun suggestPackageTargets(pack: UserPackage): Map<String, ImportTarget?> = mutex.withLock {
        suggestImportTargets(settingsStore.read().decode(), pack) { secretStore.get(it) }
    }

    internal suspend fun previewPackage(pack: UserPackage, replace: Boolean, routing: Boolean,
        targets: Map<String, ImportTarget>? = null): PackagePreview = mutex.withLock {
        requireDisconnected()
        val stored = settingsStore.read()
        // The portable v1 format carries ordinary rules only; the v2 exchange is not wired up yet.
        require(requireLibrary(stored.routing).mode == RoutesMode.ORDINARY) { ORDINARY_IMPORT_MODE }
        val preview = planImport(stored.decode(), pack, replace, routing, stored.document == null, targets) { secretStore.get(it) }
        PackagePreview(preview.before, preview.after, preview.changes, preview.secrets, preview.replacedRefs, stored.routing)
    }

    internal suspend fun applyPackage(preview: PackagePreview): SavedSettings = mutex.withLock {
        requireDisconnected()
        val stored = settingsStore.read()
        // Re-check the mode: lists can be enabled between preview and apply.
        require(requireLibrary(stored.routing).mode == RoutesMode.ORDINARY) { ORDINARY_IMPORT_MODE }
        check(stored.routing == preview.beforeRouting) { "Настройки изменились. Повторите предпросмотр." }
        check(stored.decode() == preview.before) { "Настройки изменились. Повторите предпросмотр." }
        val updated = preview.after
        val document = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            val staged = mutableListOf<String>()
            suspend fun discard(refs: Iterable<String>) {
                for (ref in refs) try { secretStore.delete(ref) } catch (_: Exception) { /* Unreferenced fresh file. */ }
            }
            try {
                for ((ref, value) in preview.secrets) {
                    staged += ref
                    secretStore.put(ref, value)
                }
            } catch (ex: Exception) {
                discard(staged)
                throw ex
            }
            try {
                settingsStore.writeBoth(document, updated.full, stored.routing)
            } catch (ex: Exception) {
                // A failed acknowledgement can follow a durable commit.
                val latest = runCatching { settingsStore.read().decode() }.getOrNull()
                if (latest != updated) {
                    if (latest == preview.before) discard(staged)
                    throw ex
                }
            }
            discard(preview.replacedRefs)
            updated
        }
    }

    private suspend fun mutate(allowDuringSession: Boolean = false, requireOrdinaryMode: Boolean = false,
        change: (SavedSettings) -> SavedSettings): SavedSettings = mutex.withLock {
        if (!allowDuringSession) requireDisconnected()
        val stored = settingsStore.read()
        if (requireOrdinaryMode) require(requireLibrary(stored.routing).mode == RoutesMode.ORDINARY) {
            LISTS_MODE_GUARD
        }
        val updated = change(stored.decode())
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            settingsStore.writeBoth(encoded, updated.full, stored.routing)
            updated
        }
    }

    suspend fun snapshot(availablePackages: Set<String>, directAvailable: Boolean, source: SavedSettings? = null): SessionSettings = mutex.withLock {
        if (source != null && listsLoaded) return@withLock snapshotOf(source, availablePackages, directAvailable)
        val stored = settingsStore.read()
        if (!listsLoaded) {
            lists = libraryOrNull(stored.routing) ?: RoutingLists()
            listsLoaded = true
            if (libraryUnavailable) lastNotice = LISTS_UNAVAILABLE_NOTICE
        }
        snapshotOf(source ?: stored.decode(), availablePackages, directAvailable)
    }

    /** Compiles an already confirmed snapshot; never reads or updates the current routing library. */
    suspend fun snapshotConfirmed(source: SavedSettings, availablePackages: Set<String>, directAvailable: Boolean,
                                  confirmedLists: RoutingLists?): SessionSettings = mutex.withLock {
        snapshotOf(source, availablePackages, directAvailable, confirmedLists, useConfirmed = true)
    }

    private suspend fun snapshotOf(input: SavedSettings, availablePackages: Set<String>, directAvailable: Boolean,
                                   confirmedLists: RoutingLists? = null, useConfirmed: Boolean = false): SessionSettings {
        // An unreadable library stays out of the way: compile nothing and use the main document routes.
        val routing = if (useConfirmed) confirmedLists else if (libraryUnavailable) null else lists
        val saved = if (routing?.mode == RoutesMode.LISTS)
            input.withCompiledRoutes(RoutingListsCompiler.compile(input, routing)) else input
        if (saved.full.enabled) {
            val profile = requireNotNull(saved.primaryVpnProfile) { "Выберите сервер" }
            require(!profile.requiresInvitation) { "Введите новое приглашение miga2 для сервера ${profile.name}" }
            val session = SessionValidator.server(profile, secretStore.get(profile.secretRef))
            return SessionSettings(mapOf(profile.id to session), emptyMap(), captureMode = CaptureMode.FULL_PUBLIC_IPV4,
                strictFullMode = saved.full.strict, source = saved, routingLists = routing?.takeIf { it.mode == RoutesMode.LISTS })
        }
        // App-only routing must leave unassigned UIDs on their physical network.
        val mode = if (directAvailable && (saved.ipv4Rules.isNotEmpty() || saved.domainRules.isNotEmpty()))
            CaptureMode.PUBLIC_IPV4_RULES else CaptureMode.ASSIGNED_APPS
        if (mode == CaptureMode.ASSIGNED_APPS)
            require(saved.assignments.isNotEmpty()) { "Choose at least one application" }
        else require(saved.assignments.isNotEmpty() || saved.ipv4Rules.isNotEmpty() || saved.domainRules.isNotEmpty()) {
            "Choose an application or add an IPv4 or domain rule before public capture"
        }
        val activeAssignments = saved.assignments.filterKeys { it in availablePackages }
        if (mode == CaptureMode.ASSIGNED_APPS) require(activeAssignments.isNotEmpty()) {
            "Ни одно из выбранных приложений не установлено. Правила сохранены."
        }
        val needed = activeAssignments.values.toSet() +
            if (mode == CaptureMode.PUBLIC_IPV4_RULES)
                saved.ipv4Rules.map { it.profileId } + saved.domainRules.map { it.profileId }
            else emptySet()
        val required = saved.profiles.filter { it.id in needed }
        val pending = required.filter { it.requiresInvitation }
        require(pending.isEmpty()) {
            "Введите новое приглашение miga2 для серверов: ${pending.joinToString { it.name }}. Правила сохранены."
        }
        val profiles = required.associate { profile ->
            profile.id to SessionValidator.server(profile, secretStore.get(profile.secretRef))
        }
        val rules = if (mode == CaptureMode.PUBLIC_IPV4_RULES)
            saved.ipv4Rules.map { StaticIpv4Rule(it.id, it.profileId, Ipv4Interval.parse(it.expression)) }
        else emptyList()
        val domains = if (mode == CaptureMode.PUBLIC_IPV4_RULES)
            saved.domainRules.map { DomainRule(it.id, it.profileId, it.pattern) }
        else emptyList()
        return SessionSettings(profiles, activeAssignments, captureMode = mode,
            ipv4Rules = rules, domainRules = domains, source = saved,
            routingLists = routing?.takeIf { it.mode == RoutesMode.LISTS })
    }
}
