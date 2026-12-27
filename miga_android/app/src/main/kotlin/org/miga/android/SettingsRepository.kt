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
import org.miga.core.DomainNames
import org.miga.core.DomainRule

data class ServerProfile(
    val id: String,
    val name: String,
    val address: String,
    val firstPort: Int,
    val lastPort: Int,
    val secretRef: String,
    val requiresInvitation: Boolean = false,
    val enabled: Boolean = true,
    val hiddenFromRoutes: Boolean = false,
    val vpnMirrorId: String? = null,
    val adminMirrorId: String? = null,
    val pinned: Boolean = false,
    val awg: Boolean = false,
)

enum class ProtocolLimit(val value: String, val transport: String) {
    Automatic("auto", "auto"), V30("3.0", "3.0"), V21("2.1", "v2"), V20("2.0", "2.0")
}

enum class CaptureMode { ASSIGNED_APPS, PUBLIC_IPV4_RULES, FULL_PUBLIC_IPV4 }

data class SavedIpv4Rule(val id: String, val profileId: String, val expression: String)
data class SavedDomainRule(val id: String, val profileId: String, val pattern: String)

data class SavedSettings(
    val schemaVersion: Int = 11,
    val profiles: List<ServerProfile> = emptyList(),
    val activeProfileId: String? = null,
    val assignments: Map<String, String> = emptyMap(),
    val dnsProfileId: String? = null,
    val captureMode: CaptureMode = CaptureMode.ASSIGNED_APPS,
    val ipv4Rules: List<SavedIpv4Rule> = emptyList(),
    val domainRules: List<SavedDomainRule> = emptyList(),
    val full: FullPreferences = FullPreferences(),
    val library: RuleLibrary = RuleLibrary(),
    val protocolLimit: ProtocolLimit = ProtocolLimit.Automatic,
) {
    val vpnProfiles get() = profiles.filterNot { it.requiresInvitation }
    val routeProfiles get() = profiles.filterNot { it.hiddenFromRoutes }
    val enabledVpnProfiles get() = routeProfiles.filter { !it.requiresInvitation && it.enabled }
    val primaryVpnProfile get() = enabledVpnProfiles.let { available ->
        available.find { it.id == full.profileId } ?: available.find { it.id == activeProfileId } ?: available.firstOrNull()
    }
    val selectedPackages: Set<String> get() = assignments.keys
}

internal fun SavedSettings.sameRoutes(other: SavedSettings): Boolean =
    library == other.library && assignments == other.assignments &&
        ipv4Rules.map { it.profileId to Ipv4Interval.parse(it.expression) }.toSet() ==
        other.ipv4Rules.map { it.profileId to Ipv4Interval.parse(it.expression) }.toSet() &&
        domainRules.map { it.profileId to it.pattern }.toSet() == other.domainRules.map { it.profileId to it.pattern }.toSet()

// Empty split routing must block startup until rules are selected. Only an explicit
// mode change or the first standalone invitation can opt into full capture.
internal fun routingDefaults(settings: SavedSettings): SavedSettings {
    val pending = settings.profiles.firstOrNull { it.id == settings.full.profileId && it.enabled && it.requiresInvitation }
    val primary = pending?.id ?: settings.primaryVpnProfile?.id
    val enabled = primary != null && settings.full.enabled
    if (settings.full.enabled == enabled && settings.full.profileId == primary) return settings
    return settings.copy(full = settings.full.copy(enabled = enabled, profileId = primary))
}

/** R2/AC-F: every profile referenced by an ordinary rule or an active library list. */
internal fun SavedSettings.ruleUsers(): Set<String> {
    val users = mutableSetOf<String>()
    users.addAll(assignments.values)
    ipv4Rules.forEach { users.add(it.profileId) }
    domainRules.forEach { users.add(it.profileId) }
    library.assignments.forEach { (server, links) -> if (links.values.any { it }) users.add(server) }
    return users
}

/**
 * MIGA-32 v4 activation reasons:
 * desiredEnabled = manualOverride ?? (BASE || PRIMARY || RULE).
 * RULE/PRIMARY enable an inactive server in the draft; removing the last automatic
 * reason reverts only the automatic part. Explicit user choices (manualOverrides) win.
 */
internal fun SavedSettings.activationReconciled(baseline: SavedSettings,
                                                manual: Map<String, Boolean>): SavedSettings {
    val users = ruleUsers()
    val changed = profiles.map { profile ->
        if (profile.hiddenFromRoutes || profile.requiresInvitation) return@map profile
        val base = baseline.profiles.firstOrNull { it.id == profile.id } ?: return@map profile
        val primary = full.profileId == profile.id || activeProfileId == profile.id
        val usesRules = profile.id in users
        // Fail-closed manual veto (§3.11.1): after an explicit manual off, a rule or a
        // PRIMARY selection must not be added to this server; the whole mutation is rejected.
        if (manual[profile.id] == false && (primary || usesRules))
            throw IllegalArgumentException("Сервер «${profile.name}» отключён вручную. " +
                "Включите его явно, чтобы использовать в правиле или выбрать основным.")
        val desired = manual[profile.id] ?: (base.enabled || primary || usesRules)
        when {
            desired == profile.enabled -> profile
            desired -> profile.copy(enabled = true)
            primary || usesRules -> profile // never derive a disabled state while reasons exist
            else -> profile.copy(enabled = false)
        }
    }
    return if (changed == profiles) this else copy(profiles = changed)
}

internal fun SavedSettings.hasRoutingRules(directAvailable: Boolean): Boolean {
    return routeProfiles.any { profile -> activeLists(profile).any {
        it.apps.isNotEmpty() || directAvailable && (it.ips.isNotEmpty() || it.domains.isNotEmpty())
    } }
}

internal fun SavedSettings.administrationOnly(profile: ServerProfile): Boolean =
    profile.hiddenFromRoutes && !profile.enabled && !profile.requiresInvitation &&
        profile.id != activeProfileId && profile.id != full.profileId && profile.id != dnsProfileId &&
        profile.id !in assignments.values && ipv4Rules.none { it.profileId == profile.id } &&
        domainRules.none { it.profileId == profile.id }

internal fun SavedSettings.withRoutesFrom(other: SavedSettings) = copy(library = other.library, assignments = other.assignments,
    ipv4Rules = other.ipv4Rules, domainRules = other.domainRules, dnsProfileId = other.dnsProfileId)

internal fun SavedSettings.withoutProfile(id: String): SavedSettings {
    val remaining = profiles.filterNot { it.id == id }
    val apps = assignments.filterValues { it != id }
    val ips = ipv4Rules.filterNot { it.profileId == id }
    val domains = domainRules.filterNot { it.profileId == id }
    val used = apps.values.toSet() + ips.map { it.profileId } + domains.map { it.profileId }
    val fallback = remaining.firstOrNull { !it.requiresInvitation }?.id ?: remaining.firstOrNull()?.id
    return copy(library = library.without(id), profiles = remaining, assignments = apps, ipv4Rules = ips, domainRules = domains,
        full = full.copy(profileId = if (full.profileId == id) null else full.profileId),
        activeProfileId = if (activeProfileId == id) fallback else activeProfileId,
        dnsProfileId = dnsProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
}

data class InvitationSecret(val invitation: String)

data class FullPreferences(val enabled: Boolean = false, val profileId: String? = null, val strict: Boolean = false)

data class StoredSettings(val document: String?, val full: FullPreferences = FullPreferences(),
                          val theme: ThemeChoice = ThemeChoice.SYSTEM, val routing: String? = null,
                          val legacyAdministrationProfiles: Set<String>? = null) {
    private val resolved by lazy {
        routing?.let { raw ->
            runCatching {
                val lists = RoutingListsCodec.decode(raw)
                val base = SettingsCodec.decode(document)
                val active = if (lists.mode == RoutesMode.LISTS)
                    base.withCompiledRoutes(RoutingListsCompiler.compile(base, lists)) else base
                lists to if (active.sameRoutes(base)) base else active
            }.getOrNull()
        }
    }
    val library get() = resolved?.first
    val unavailable get() = routing != null && library == null
    val compiled get() = library?.mode == RoutesMode.LISTS

    fun checkWrite(next: SavedSettings, target: String? = routing) {
        if (routing == null && target == null) return
        val current = decode()
        val original = library ?: throw ListsUnavailableException()
        val remaining = next.profiles.mapTo(HashSet()) { it.id }
        val references = original.lists.mapNotNull { it.serverId }.toSet() + original.ordinary.assignments.values +
            original.ordinary.ipv4.map { it.profileId } + original.ordinary.domains.map { it.profileId }
        require(current.profiles.none { it.id in references && it.id !in remaining }) {
            "Сервер используется в сохранённых списках или правилах. Удаление отменено."
        }
        val destination = if (target == routing) original else RoutingListsCodec.decode(requireNotNull(target))
        if (target != routing) {
            require(original.lists == destination.lists && original.seeded == destination.seeded)
        }
        if (destination.mode == RoutesMode.LISTS) {
            require(next.sameRoutes(next.withCompiledRoutes(RoutingListsCompiler.compile(next, destination)))) { LISTS_MODE_GUARD }
        }
    }

    fun decode(): SavedSettings {
        val settings = resolved?.second ?: SettingsCodec.decode(document)
        return settings.copy(full = full.copy(profileId = full.profileId?.takeIf { id -> settings.profiles.any { it.id == id } }))
    }
}

interface SettingsStore {
    suspend fun read(): StoredSettings
    suspend fun write(document: String, full: FullPreferences)
    suspend fun writeRouting(document: String, full: FullPreferences, theme: ThemeChoice?, expected: String?, routing: String) {
        error("Хранилище не поддерживает обновление списков")
    }
    suspend fun write(document: String, full: FullPreferences, theme: ThemeChoice?) = write(document, full)

    /**
     * Expected-document CAS (MIGA-32 §3.5). A persisted store must reject the write when the
     * stored document/full/routing changed since [expected] was read. The draft editor has no
     * concurrent writers (single editLock) and is allowed to use the default optimistic path.
     */
    suspend fun writeExpected(expected: StoredSettings, document: String, full: FullPreferences, theme: ThemeChoice? = null) {
        write(document, full, theme)
    }

    suspend fun writeRoutingExpected(expected: StoredSettings, document: String, full: FullPreferences, theme: ThemeChoice?, routing: String) {
        writeRouting(document, full, theme, expected.routing, routing)
    }
}

/** The stored state changed between read and write: the caller keeps its input and retries. */
class SettingsConflictException(message: String = "Настройки изменились. Повторите действие.") : IllegalStateException(message)

interface SecretStore {
    suspend fun put(ref: String, keys: InvitationSecret)
    suspend fun get(ref: String): InvitationSecret
    suspend fun delete(ref: String)
}

class SettingsCorrupt(message: String) : Exception(message)
class SecretUnavailable : Exception("Saved keys are unavailable; enter them again")

/** A single versioned binary document in DataStore. Secret bytes never enter this codec. */
object SettingsCodec {
    // Previously separate settings and routing documents plus migration metadata.
    private const val MAX_SETTINGS_BYTES = 1_000_000 + RoutingListsCodec.MAX_BYTES + 64 * 1024
    fun encode(settings: SavedSettings): String {
        validate(settings)
        val bytes = ByteArrayOutputStream()
        DataOutputStream(bytes).use { out ->
            // Keep the exact v11 wire format for direct-only installations.
            val extended = settings.profiles.any { it.pinned || it.awg }
            val mirrors = extended || settings.profiles.any { it.vpnMirrorId != null || it.adminMirrorId != null }
            out.writeInt(if (extended) 13 else if (mirrors) 12 else settings.schemaVersion)
            out.writeInt(settings.profiles.size)
            settings.profiles.forEach { profile ->
                out.writeUTF(profile.id)
                out.writeUTF(profile.name)
                out.writeUTF(profile.address)
                out.writeInt(profile.firstPort)
                out.writeInt(profile.lastPort)
                out.writeUTF(profile.secretRef)
                out.writeBoolean(profile.requiresInvitation)
                out.writeBoolean(profile.enabled)
                out.writeBoolean(profile.hiddenFromRoutes)
                if (mirrors) {
                    out.writeUTF(profile.vpnMirrorId.orEmpty())
                    out.writeUTF(profile.adminMirrorId.orEmpty())
                    if (extended) {
                        out.writeBoolean(profile.pinned)
                        out.writeBoolean(profile.awg)
                    }
                }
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
            out.writeUTF(settings.protocolLimit.value)
            settings.library.write(out)
        }
        require(bytes.size() <= MAX_SETTINGS_BYTES) { "Настройки превышают допустимый размер" }
        return Base64.getEncoder().encodeToString(bytes.toByteArray())
    }

    fun decode(raw: String?): SavedSettings {
        if (raw == null) return SavedSettings()
        try {
            val bytes = Base64.getDecoder().decode(raw)
            if (bytes.size > MAX_SETTINGS_BYTES) throw SettingsCorrupt("Settings are too large")
            val input = DataInputStream(ByteArrayInputStream(bytes))
            val version = input.readInt()
            if (version !in 1..13) throw SettingsCorrupt("Unsupported settings version $version; settings were kept")
            val count = input.readInt()
            if (count !in 0..100) throw SettingsCorrupt("Invalid profile count")
            var limit = ProtocolLimit.Automatic
            val profiles = List(count) {
                ServerProfile(input.readUTF(), input.readUTF(), input.readUTF(), input.readInt(), input.readInt(), input.readUTF(),
                    if (version >= 6) input.readBoolean() else version < 5, if (version >= 7) input.readBoolean() else true,
                    if (version >= 8) input.readBoolean() else false,
                    if (version >= 12) input.readUTF().ifEmpty { null } else null,
                    if (version >= 12) input.readUTF().ifEmpty { null } else null,
                    version >= 13 && input.readBoolean(), version >= 13 && input.readBoolean()).also {
                    if (version == 10) when (input.readUTF()) {
                        "v2" -> limit = ProtocolLimit.V21
                        "auto", "3.0" -> Unit
                        else -> throw SettingsCorrupt("Invalid transport")
                    }
                }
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
            if (version >= 11) {
                val value = input.readUTF()
                limit = ProtocolLimit.entries.singleOrNull { it.value == value } ?: throw SettingsCorrupt("Invalid protocol limit")
            }
            // The optional routing list extension consumes the remainder of the document.
            val library = if (version >= 9) RuleLibrary.read(input) else RuleLibrary()
            if (input.available() != 0) throw SettingsCorrupt("Invalid settings document")
            val profileIds = profiles.map { it.id }.toSet()
            require(rules.all { it.profileId in profileIds && UUID.fromString(it.id).toString() == it.id })
            require(domains.all { it.profileId in profileIds && UUID.fromString(it.id).toString() == it.id })
            require(rules.map { it.id }.distinct().size == rules.size && domains.map { it.id }.distinct().size == domains.size)
            val normalizedRules = rules.map { it.copy(expression = Ipv4Interval.normalize(it.expression)) }
                .distinctBy { it.profileId to Ipv4Interval.parse(it.expression) }
            val normalizedDomains = domains.map { it.copy(pattern = DomainNames.pattern(it.pattern)) }
                .distinctBy { it.profileId to it.pattern }
            return SavedSettings(11, profiles, active, assignments, dns, mode, normalizedRules, normalizedDomains, library = library, protocolLimit = limit).also(::validate)
        } catch (ex: SettingsCorrupt) {
            throw ex
        } catch (_: Exception) {
            throw SettingsCorrupt("Settings are damaged; existing data was kept")
        }
    }

    fun validate(settings: SavedSettings) {
        if (settings.schemaVersion != 11 || settings.captureMode == CaptureMode.FULL_PUBLIC_IPV4) throw SettingsCorrupt("Unsupported settings version; settings were kept")
        settings.library.validate(settings)
        if (settings.profiles.size > 100 || settings.profiles.map { it.id }.toSet().size != settings.profiles.size ||
            settings.profiles.map { it.secretRef }.toSet().size != settings.profiles.size) throw SettingsCorrupt("Invalid profiles")
        settings.profiles.forEach {
            for (id in listOfNotNull(it.vpnMirrorId, it.adminMirrorId))
                if (id == it.id || runCatching { UUID.fromString(id).toString() }.getOrNull() != id)
                    throw SettingsCorrupt("Invalid mirror reference")
            if (it.hiddenFromRoutes && it.enabled) throw SettingsCorrupt("Invalid hidden profile")
            if (runCatching { UUID.fromString(it.id) }.getOrNull()?.toString() != it.id ||
                runCatching { UUID.fromString(it.secretRef) }.getOrNull()?.toString() != it.secretRef ||
                it.name.isBlank() || it.name.length > 80) throw SettingsCorrupt("Invalid profile identity or name")
            try { SessionValidator.endpoint(it.address, it.firstPort.toString(), it.lastPort.toString()) }
            catch (_: IllegalArgumentException) { throw SettingsCorrupt("Invalid server endpoint") }
        }
        if (settings.activeProfileId != null && settings.profiles.none { it.id == settings.activeProfileId })
            throw SettingsCorrupt("Active profile is missing")
        if (settings.assignments.size > 1000 || settings.assignments.keys.any { !it.matches(Regex("[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)+")) } ||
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
        if (parsed.distinctBy { it.profileId to it.interval }.size != parsed.size) throw SettingsCorrupt("Duplicate IPv4 assignment")
        if (parsed.distinctBy { it.id }.size != parsed.size) throw SettingsCorrupt("Duplicate IPv4 rule ID")
        if (settings.domainRules.size > 1000) throw SettingsCorrupt("Invalid domain rule count")
        val domains = try { settings.domainRules.map { rule ->
            if (runCatching { UUID.fromString(rule.id) }.getOrNull()?.toString() != rule.id ||
                settings.profiles.none { it.id == rule.profileId }) throw IllegalArgumentException()
            DomainRule(rule.id, rule.profileId, rule.pattern)
        } } catch (_: IllegalArgumentException) { throw SettingsCorrupt("Invalid domain rule") }
        if (domains.distinctBy { it.id }.size != domains.size || domains.distinctBy { it.profileId to it.pattern }.size != domains.size ||
            domains.any { runCatching { DomainNames.pattern(it.pattern) }.getOrNull() != it.pattern })
            throw SettingsCorrupt("Invalid or duplicate domain rule")
    }
}

class SettingsRepository(
    private val settingsStore: SettingsStore,
    private val secretStore: SecretStore,
    private val isSessionActive: () -> Boolean,
) {
    internal var installedUids: suspend () -> Map<String, Int> = { emptyMap() }
    private val mutex = Mutex()
    // MIGA-32 AC-F: explicit user decisions about a profile's activity survive rule removal
    // and are never overridden by the automatic RULE/PRIMARY activation.
    private val manualOverrides = mutableMapOf<String, Boolean>()
    suspend fun load(): SavedSettings = mutex.withLock {
        val raw = settingsStore.read()
        val saved = raw.decode()
        val encoded = SettingsCodec.encode(saved)
        if (!raw.unavailable && raw.document != null && raw.document != encoded) {
            requireDisconnected()
            currentCoroutineContext().ensureActive()
            withContext(NonCancellable) { settingsStore.writeExpected(raw, encoded, saved.full) }
        }
        saved
    }

    private fun requireDisconnected() {
        check(!isSessionActive()) { "Disconnect the tunnel before changing settings" }
    }

    suspend fun saveProfile(id: String?, name: String, address: String, first: String, last: String,
                            replacement: InvitationSecret?, firstInvitation: Boolean = false,
                            deviceRequest: String? = null, expectedSecretRef: String? = null,
                            allowDuringSession: Boolean = false, hiddenAdmin: Boolean = false): SavedSettings = mutex.withLock {
        require(!hiddenAdmin || deviceRequest != null)
        if (deviceRequest == null && !allowDuringSession) requireDisconnected()
        if (deviceRequest != null) require(id == null && replacement != null && UUID.fromString(deviceRequest).toString() == deviceRequest)
        val stored = settingsStore.read()
        val old = stored.decode()
        if (deviceRequest != null) {
            val incoming = parseServerQr(checkNotNull(replacement).invitation)
            val installed = old.profiles.filter { !it.requiresInvitation && it.address == incoming.address }
                .any {
                    val storedInvitation = parseServerQr(secretStore.get(it.secretRef).invitation)
                    storedInvitation.publicKey == incoming.publicKey &&
                        (!hiddenAdmin || storedInvitation.clientId == incoming.clientId)
                }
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
            require(!invitation.needsClaim) { "Откройте приглашение в разделе администрирования" }
            require(invitation.address == endpoint.first && invitation.firstPort == endpoint.second && invitation.lastPort == endpoint.third) { "Invitation endpoint mismatch" }
        }
        val newRef = if (replacement != null) UUID.randomUUID().toString() else existing!!.secretRef
        val profile = ServerProfile(existing?.id ?: deviceRequest ?: UUID.randomUUID().toString(), name.trim(), endpoint.first,
            endpoint.second, endpoint.third, newRef, existing?.requiresInvitation == true && replacement == null,
            !hiddenAdmin && existing?.enabled != false, hiddenAdmin || existing?.hiddenFromRoutes == true,
            existing?.vpnMirrorId, existing?.adminMirrorId)
        val profiles = if (existing == null) old.profiles + profile else old.profiles.map { if (it.id == id) profile else it }
        val updated = old.copy(profiles = profiles,
            activeProfileId = old.activeProfileId ?: profile.id.takeUnless { profile.hiddenFromRoutes },
            full = when {
                profile.hiddenFromRoutes -> old.full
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
            settingsStore.writeExpected(stored, encoded, updated.full)
            if (existing != null && replacement != null) {
                try { secretStore.delete(existing.secretRef) }
                catch (ex: CancellationException) { throw ex }
                catch (_: Exception) { /* An unused old key is safe to retain. */ }
            }
            updated
        }
    }

    private suspend fun sameAccessIdentity(profile: ServerProfile, qr: ServerQr): Boolean {
        if (profile.requiresInvitation) return false
        val secret = try { secretStore.get(profile.secretRef) }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (_: Exception) { return false }
        val stored = try { parseServerQr(secret.invitation) } catch (_: Exception) { return false }
        return stored.address == qr.address && stored.publicKey == qr.publicKey && stored.clientId == qr.clientId
    }

    internal suspend fun readInvitationState(bound: ServerQr? = null): Pair<SavedSettings, Map<String, VpnAdminTarget>> = mutex.withLock {
        val (saved, targets) = readInvitationSnapshot(bound = bound)
        saved to targets
    }

    internal suspend fun readInvitationPlanState(incoming: ServerQr): InvitationProfileSnapshot = mutex.withLock {
        readInvitationSnapshot(bound = incoming.takeIf { it.deviceBound }, incoming = incoming)
    }

    private suspend fun readInvitationSnapshot(bound: ServerQr? = null, incoming: ServerQr? = null): InvitationProfileSnapshot {
        val saved = settingsStore.read().decode()
        var installed = bound == null
        val identicalVpn = mutableSetOf<String>()
        val targets = saved.profiles.filterNot { it.requiresInvitation }.mapNotNull { profile ->
            try {
                val qr = parseServerQr(secretStore.get(profile.secretRef).invitation)
                if (bound != null && qr.deviceBound && qr.sameBoundAccess(bound)) installed = true
                if (incoming != null && qr.sameVpnInvitation(incoming) &&
                    profile.address.equals(incoming.address, ignoreCase = true) && profile.firstPort == incoming.firstPort &&
                    profile.lastPort == incoming.lastPort) identicalVpn.add(profile.id)
                profile.id to VpnAdminTarget(profile.id, VpnIdentity(qr.address, qr.publicKey), qr.clientId)
            } catch (_: SecretUnavailable) { null }
            catch (_: IllegalArgumentException) { null }
        }.toMap()
        if (!installed) throw UnverifiedBoundInvitation()
        return InvitationProfileSnapshot(saved, targets, identicalVpn)
    }

    internal suspend fun commitInvitation(plan: InvitationPlan, qr: ServerQr, ref: String): AccessCommitResult = mutex.withLock {
        check(!plan.deferredVpnReplacement) { "Замена VPN должна пройти через черновик." }
        val stored = settingsStore.read()
        val before = stored.decode()
        check(before == plan.before) { "Настройки изменились. Проверьте действия импорта." }
        val target = plan.target
        val useNew = target == null || target.requiresInvitation || plan.replace
        val name = plan.input.name.trim()
        require(name.isNotBlank() && name.length <= 80) { "Проверьте имя сервера" }
        val imported = if (target == null) ServerProfile(ref, name, qr.address, qr.firstPort, qr.lastPort, ref,
            enabled = false, hiddenFromRoutes = !plan.vpn)
        else target.copy(
            address = if (useNew) qr.address else target.address,
            firstPort = if (useNew) qr.firstPort else target.firstPort,
            lastPort = if (useNew) qr.lastPort else target.lastPort,
            secretRef = if (useNew) ref else target.secretRef,
            requiresInvitation = false,
            enabled = target.enabled && !target.requiresInvitation && !target.hiddenFromRoutes,
            hiddenFromRoutes = target.hiddenFromRoutes && !plan.vpn,
        )
        plan.validateMirrors(before)
        val next = imported.copy(
            pinned = qr.pinned, awg = qr.awg,
            vpnMirrorId = if (qr.fixedRoute) null else if (plan.vpn) plan.mirrorFor(false) else imported.vpnMirrorId,
            adminMirrorId = if (qr.fixedRoute) null else if (plan.admin) plan.mirrorFor(true) else imported.adminMirrorId,
        )
        val updated = before.copy(profiles = if (target == null) before.profiles + next else
            before.profiles.map { if (it.id == next.id) next else it })
        updated.checkMirrorChangesFrom(before)
        if (updated == before) return@withLock AccessCommitResult(before, next.id, created = false, repeated = true)
        withContext(NonCancellable) {
            if (useNew) {
                val staged = try { secretStore.get(ref) } catch (_: SecretUnavailable) { null }
                if (staged == null) secretStore.put(ref, InvitationSecret(qr.invitation))
                else check(parseServerQr(staged.invitation).sameVpnInvitation(qr)) {
                    "Сохранённый доступ относится к другому приглашению."
                }
            }
            settingsStore.writeExpected(stored, SettingsCodec.encode(updated), updated.full)
            if (target != null && useNew && target.secretRef != ref && updated.profiles.none { it.secretRef == target.secretRef })
                runCatching { secretStore.delete(target.secretRef) }
        }
        AccessCommitResult(updated, next.id, created = target == null, repeated = false)
    }

    /**
     * MIGA-32 §3.4: a confirmed invitation becomes durable access immediately. The written
     * row is network-neutral (new profile disabled, no primary/rule changes). The journal is
     * best effort and never holds the invitation: the persisted settings CAS is the record.
     */
    internal suspend fun commitAccessInvitation(
        id: String?, name: String, invitation: InvitationSecret, journal: AccessJournalStore,
        operationId: String = UUID.randomUUID().toString(), deviceRequest: String? = null,
    ): AccessCommitResult = mutex.withLock {
        val qr = parseServerQr(invitation.invitation.trim())
        require(!qr.needsClaim) { "Откройте приглашение в разделе администрирования" }
        require(name.isNotBlank() && name.length <= 80) { "Enter a profile name (up to 80 characters)" }
        val endpoint = SessionValidator.endpoint(qr.address, qr.firstPort.toString(), qr.lastPort.toString())
        if (deviceRequest != null) {
            require(id == null && runCatching { UUID.fromString(deviceRequest).toString() == deviceRequest }.getOrDefault(false)) {
                "Неверный запрос выдачи"
            }
        }
        val stored = settingsStore.read()
        val old = stored.decode()
        if (id == null) {
            val existing = old.profiles.firstOrNull { sameAccessIdentity(it, qr) }
            if (existing != null) return@withLock AccessCommitResult(old, existing.id, created = false, repeated = true)
        } else {
            val existing = old.profiles.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Profile no longer exists")
            if (sameAccessIdentity(existing, qr)) return@withLock AccessCommitResult(old, existing.id, created = false, repeated = true)
        }
        val existing = id?.let { old.profiles.firstOrNull { profile -> profile.id == it } ?: throw IllegalArgumentException("Profile no longer exists") }
        val newProfileId = existing?.id ?: deviceRequest ?: UUID.randomUUID().toString()
        val newRef = UUID.randomUUID().toString()
        val previousRef = existing?.secretRef
        val profile = if (existing != null) {
            existing.copy(
                name = name.trim(), address = endpoint.first, firstPort = endpoint.second, lastPort = endpoint.third,
                secretRef = newRef, requiresInvitation = false,
                enabled = if (existing.requiresInvitation) false else existing.enabled && !existing.hiddenFromRoutes,
            )
        } else {
            ServerProfile(newProfileId, name.trim(), endpoint.first, endpoint.second, endpoint.third, newRef,
                requiresInvitation = false, enabled = false)
        }
        val updated = routingDefaults(old.copy(
            profiles = if (existing == null) old.profiles + profile else old.profiles.map { if (it.id == profile.id) profile else it },
        ))
        val encoded = SettingsCodec.encode(updated)
        var entry = AccessJournalEntry(operationId, accessFingerprint(qr.invitation), qr.clientId, newProfileId, "",
            AccessJournalState.PREPARED)
        fun record(next: AccessJournalEntry) { runCatching { journal.save(next) } }
        currentCoroutineContext().ensureActive()
        val saved = withContext(NonCancellable) {
            record(entry)
            try {
                secretStore.put(newRef, InvitationSecret(qr.invitation))
            } catch (ex: Exception) {
                record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось сохранить доступ"))
                throw ex
            }
            entry = entry.copy(state = AccessJournalState.SECRET_STORED, credentialRef = newRef)
            record(entry)
            try {
                settingsStore.writeExpected(stored, encoded, updated.full)
            } catch (ex: Exception) {
                val committed = runCatching { settingsStore.read().decode() }.getOrNull()
                if (committed != updated) {
                    // The write did not commit: do not leak the fresh, still unreferenced credential.
                    runCatching { secretStore.delete(newRef) }
                    record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось сохранить настройки"))
                    throw ex
                }
            }
            entry = entry.copy(state = AccessJournalState.ACCESS_STORED)
            record(entry)
            val readBack = try { settingsStore.read().decode() } catch (ex: Exception) {
                record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось проверить сохранение"))
                throw ex
            }
            if (readBack.profiles.none { it.secretRef == newRef && !it.requiresInvitation }) {
                record(entry.copy(state = AccessJournalState.FAILED, error = "Сохранение доступа не подтверждено"))
                throw IllegalStateException("Не удалось подтвердить сохранение доступа. Повторите импорт.")
            }
            if (previousRef != null && previousRef != newRef) {
                try { secretStore.delete(previousRef) }
                catch (cancelled: CancellationException) { throw cancelled }
                catch (_: Exception) { /* An unused old key is safe to retain. */ }
            }
            record(entry.copy(state = AccessJournalState.COMPLETED, error = null))
            updated
        }
        AccessCommitResult(saved, profile.id, created = existing == null, repeated = false)
    }

    /** Closes or fails access operations interrupted by process death without touching referenced keys. */
    internal suspend fun recoverAccessJournal(journal: AccessJournalStore): List<AccessJournalEntry> = mutex.withLock {
        val pending = journal.readAll().filter {
            it.state != AccessJournalState.COMPLETED && it.state != AccessJournalState.FAILED
        }
        if (pending.isEmpty()) return@withLock emptyList()
        val stored = try { settingsStore.read().decode() }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (_: Exception) { return@withLock emptyList() }
        val finished = mutableListOf<AccessJournalEntry>()
        for (entry in pending) {
            val referenced = entry.credentialRef.isNotEmpty() && stored.profiles.any { it.secretRef == entry.credentialRef }
            val next = if (referenced) entry.copy(state = AccessJournalState.COMPLETED, error = null)
            else {
                if (entry.credentialRef.isNotEmpty()) runCatching { secretStore.delete(entry.credentialRef) }
                entry.copy(state = AccessJournalState.FAILED, error = "Сохранение доступа было прервано. Повторите импорт.")
            }
            runCatching { journal.save(next) }
            finished += next
        }
        finished
    }

    /**
     * MIGA-32 §3.4/D6: a signed control-port update stores the new credential durably. On
     * Android the port range is part of the credential, so the saved profile adopts it too;
     * a running tunnel keeps the old applied snapshot and shows the saved-not-applied state.
     */
    internal suspend fun commitPortAccess(
        profileId: String, update: PortUpdate, journal: AccessJournalStore,
        operationId: String = UUID.randomUUID().toString(),
    ): PortAccessCommit = mutex.withLock {
        val stored = settingsStore.read()
        val current = stored.decode()
        val profile = current.vpnProfiles.singleOrNull { it.id == profileId }
            ?: throw IllegalArgumentException("Профиль уже удалён")
        val secret = secretStore.get(profile.secretRef)
        val invitation = parseServerQr(secret.invitation)
        if (invitation.address == update.host && invitation.publicKey == update.key &&
            invitation.firstPort == update.first && invitation.lastPort == update.last) {
            val session = SessionValidator.server(profile, secret, current.protocolLimit.transport)
            return@withLock PortAccessCommit(current, profile, session, changed = false)
        }
        val replacement = update.apply(invitation)
        val newRef = UUID.randomUUID().toString()
        val newInvitation = parseServerQr(replacement.invitation)
        val updatedProfile = profile.copy(firstPort = update.first, lastPort = update.last, secretRef = newRef)
        val updated = current.copy(profiles = current.profiles.map { if (it.id == profileId) updatedProfile else it })
        val encoded = SettingsCodec.encode(updated)
        var entry = AccessJournalEntry(operationId, accessFingerprint(replacement.invitation), newInvitation.clientId,
            profileId, "", AccessJournalState.PREPARED)
        fun record(next: AccessJournalEntry) { runCatching { journal.save(next) } }
        currentCoroutineContext().ensureActive()
        val saved = withContext(NonCancellable) {
            record(entry)
            try {
                secretStore.put(newRef, replacement)
            } catch (ex: Exception) {
                record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось сохранить доступ"))
                throw ex
            }
            entry = entry.copy(state = AccessJournalState.SECRET_STORED, credentialRef = newRef)
            record(entry)
            try {
                settingsStore.writeExpected(stored, encoded, updated.full)
            } catch (ex: Exception) {
                val committed = runCatching { settingsStore.read().decode() }.getOrNull()
                if (committed != updated) {
                    runCatching { secretStore.delete(newRef) }
                    record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось сохранить порты"))
                    throw ex
                }
            }
            entry = entry.copy(state = AccessJournalState.ACCESS_STORED)
            record(entry)
            val readBack = try { settingsStore.read().decode() } catch (ex: Exception) {
                record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось проверить сохранение"))
                throw ex
            }
            if (readBack.profiles.none { it.id == profileId && it.secretRef == newRef && it.firstPort == update.first && it.lastPort == update.last }) {
                record(entry.copy(state = AccessJournalState.FAILED, error = "Обновление портов не подтверждено"))
                throw IllegalStateException("Не удалось подтвердить обновление портов. Повторите импорт.")
            }
            try { secretStore.delete(profile.secretRef) }
            catch (cancelled: CancellationException) { throw cancelled }
            catch (_: Exception) { /* An unused old key is safe to retain. */ }
            record(entry.copy(state = AccessJournalState.COMPLETED, error = null))
            updated
        }
        val savedProfile = saved.profiles.single { it.id == profileId }
        val session = SessionValidator.server(savedProfile, replacement, saved.protocolLimit.transport)
        PortAccessCommit(saved, savedProfile, session, changed = true)
    }

    /**
     * MIGA-32 §3.4: durable access part of a confirmed package import. Every new/replaced
     * credential is written to SecretStore + neutral profile row in Persisted together with
     * its journal operation; routing, rules and activity of the package stay in the draft.
     */
    internal suspend fun commitPackageAccess(
        after: SavedSettings, secrets: Map<String, InvitationSecret>, replacedRefs: Set<String>,
        journal: AccessJournalStore, operationId: String = UUID.randomUUID().toString(),
    ): PackageAccessCommit = mutex.withLock {
        val before = settingsStore.read()
        if (secrets.isEmpty()) return@withLock PackageAccessCommit(before.decode(), emptySet(), changed = false)
        var stored = before
        var updated = stored.decode()
        after.checkMirrorChangesFrom(updated)
        var changed = false
        val imported = mutableSetOf<String>()
        var index = 0
        for ((ref, secret) in secrets) {
            index++
            val target = after.profiles.firstOrNull { it.secretRef == ref }
                ?: throw IllegalArgumentException("Профиль приглашения не найден")
            val invite = parseServerQr(secret.invitation)
            require(!invite.needsClaim) { "Откройте приглашение в разделе администрирования" }
            SessionValidator.endpoint(invite.address, invite.firstPort.toString(), invite.lastPort.toString())
            require(invite.address == target.address && invite.firstPort == target.firstPort && invite.lastPort == target.lastPort) {
                "Invitation endpoint mismatch"
            }
            imported += target.id
            val existing = updated.profiles.firstOrNull { it.id == target.id }
            if (existing != null && existing.secretRef == ref && !existing.requiresInvitation) continue
            val previousRef = existing?.secretRef
            val profile = if (existing != null) {
                existing.copy(
                    name = target.name, address = target.address, firstPort = target.firstPort, lastPort = target.lastPort,
                    vpnMirrorId = target.vpnMirrorId,
                    secretRef = ref, requiresInvitation = false,
                    enabled = if (existing.requiresInvitation) false else existing.enabled && !existing.hiddenFromRoutes,
                )
            } else {
                ServerProfile(target.id, target.name, target.address, target.firstPort, target.lastPort, ref,
                    requiresInvitation = false, enabled = false, vpnMirrorId = target.vpnMirrorId)
            }
            val next = routingDefaults(updated.copy(profiles = if (existing == null) updated.profiles + profile
                else updated.profiles.map { if (it.id == profile.id) profile else it }))
            next.checkMirrorChangesFrom(updated)
            val encoded = SettingsCodec.encode(next)
            var entry = AccessJournalEntry("$operationId#$index", accessFingerprint(secret.invitation), invite.clientId,
                profile.id, "", AccessJournalState.PREPARED)
            fun record(e: AccessJournalEntry) { runCatching { journal.save(e) } }
            currentCoroutineContext().ensureActive()
            val saved = withContext(NonCancellable) {
                record(entry)
                try { secretStore.put(ref, secret) } catch (ex: Exception) {
                    record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось сохранить доступ")); throw ex
                }
                entry = entry.copy(state = AccessJournalState.SECRET_STORED, credentialRef = ref); record(entry)
                try { settingsStore.writeExpected(stored, encoded, next.full) } catch (ex: Exception) {
                    val committed = runCatching { settingsStore.read().decode() }.getOrNull()
                    if (committed != next) {
                        runCatching { secretStore.delete(ref) }
                        record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось сохранить настройки"))
                        throw ex
                    }
                }
                entry = entry.copy(state = AccessJournalState.ACCESS_STORED); record(entry)
                val readBack = try { settingsStore.read() } catch (ex: Exception) {
                    record(entry.copy(state = AccessJournalState.FAILED, error = "Не удалось проверить сохранение")); throw ex
                }
                if (readBack.decode().profiles.none { it.id == profile.id && it.secretRef == ref && !it.requiresInvitation }) {
                    record(entry.copy(state = AccessJournalState.FAILED, error = "Сохранение доступа не подтверждено"))
                    throw IllegalStateException("Не удалось подтвердить сохранение доступа. Повторите импорт.")
                }
                if (previousRef != null && previousRef != ref) {
                    try { secretStore.delete(previousRef) }
                    catch (cancelled: CancellationException) { throw cancelled }
                    catch (_: Exception) { /* An unused old key is safe to retain. */ }
                }
                record(entry.copy(state = AccessJournalState.COMPLETED, error = null))
                readBack
            }
            stored = saved
            updated = saved.decode()
            changed = true
        }
        for (ref in replacedRefs) if (updated.profiles.none { it.secretRef == ref }) runCatching { secretStore.delete(ref) }
        PackageAccessCommit(updated, imported, changed)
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

    internal suspend fun applyOnlinePorts(profileId: String, update: PortUpdate): Pair<SavedSettings, ServerSession> {
        val (before, profile, secret) = mutex.withLock {
            val current = settingsStore.read().decode()
            val profile = current.vpnProfiles.single { it.id == profileId }
            Triple(current, profile, secretStore.get(profile.secretRef))
        }
        val invitation = parseServerQr(secret.invitation)
        if (invitation.address == update.host && invitation.publicKey == update.key &&
            invitation.firstPort == update.first && invitation.lastPort == update.last)
            return before to SessionValidator.server(profile, secret, before.protocolLimit.transport)
        val replacement = update.apply(invitation)
        val saved = saveProfile(profile.id, profile.name, profile.address, update.first.toString(), update.last.toString(),
            replacement, expectedSecretRef = profile.secretRef, allowDuringSession = true)
        val updated = saved.vpnProfiles.single { it.id == profileId }
        return saved to SessionValidator.server(updated, replacement, saved.protocolLimit.transport)
    }

    suspend fun renameProfile(id: String, name: String, address: String): SavedSettings = mutex.withLock {
        // A display name is metadata: it may be saved immediately even while the tunnel
        // is active. Endpoint changes remain a network edit with their own validation.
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
        withContext(NonCancellable) { settingsStore.writeExpected(stored, encoded, updated.full); updated }
    }

    suspend fun deleteProfile(id: String): SavedSettings = deleteProfile(id, cascade = false) { false }

    internal suspend fun loginPolicyKey(id: String): String = mutex.withLock {
        val profile = settingsStore.read().decode().profiles.single { it.id == id }
        SessionValidator.loginKey(profile.id, parseServerQr(secretStore.get(profile.secretRef).invitation))
    }

    internal suspend fun invitationIdentity(id: String): VpnIdentity? =
        administrationTarget(id)?.identity

    internal suspend fun saveMirror(expected: ServerProfile, mirrorId: String?, administration: Boolean) =
        mutate(allowDuringSession = true) { settings ->
            check(expected in settings.profiles) { "Профиль изменился. Откройте его заново." }
            settings.withMirror(expected.id, mirrorId, administration)
        }

    private suspend fun sessionFor(saved: SavedSettings, profile: ServerProfile, administration: Boolean = false): ServerSession {
        val target = SessionValidator.server(profile, secretStore.get(profile.secretRef), saved.protocolLimit.transport)
        if (parseServerQr(target.invitation).fixedRoute) return target
        val mirror = saved.requireMirror(profile.mirrorId(administration), profile.id, profile.address, administration)
        return if (mirror == null) target else VpnMirrorTransport.prepare(mirror, target, secretStore.get(mirror.secretRef))
    }

    internal suspend fun hiddenAdministrationSession(id: String): ServerSession = mutex.withLock {
        val saved = settingsStore.read().decode()
        val profile = saved.profiles.single { it.id == id && !it.requiresInvitation }
        sessionFor(saved, profile, administration = true)
    }

    internal suspend fun administrationTarget(id: String): VpnAdminTarget? = mutex.withLock {
        val profile = settingsStore.read().decode().profiles.singleOrNull { it.id == id }
            ?: error("Профиль уже удалён")
        if (profile.requiresInvitation) return@withLock null
        val qr = parseServerQr(secretStore.get(profile.secretRef).invitation)
        VpnAdminTarget(id, VpnIdentity(qr.address, qr.publicKey), qr.clientId)
    }

    internal suspend fun deleteConnection(id: String, unusedBySession: () -> Boolean) =
        deleteProfile(id, cascade = true, unusedBySession)

    internal suspend fun removeNeutralConnection(
        id: String, expected: SavedSettings, draft: SavedSettings, hide: Boolean,
        applied: () -> SavedSettings?, usedBySession: () -> Boolean,
    ): SavedSettings = mutex.withLock {
        val stored = settingsStore.read()
        val old = stored.decode()
        require(old == expected) { "Настройки изменились. Повторите удаление." }
        val plan = analyzeRemoveProfile(id, draft, applied(), usedBySession(), hide, saved = old)
        require(plan.isNeutral) { plan.dependencies.joinToString(" ") }
        val profile = old.profiles.single { it.id == id }
        val updated = if (hide) old.copy(profiles = old.profiles.map {
            if (it.id == id) it.copy(hiddenFromRoutes = true) else it
        }) else old.copy(profiles = old.profiles.filterNot { it.id == id }, library = old.library.without(id))
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            require(!usedBySession()) { "Профиль используется действующим VPN-подключением." }
            settingsStore.writeExpected(stored, encoded, updated.full)
            if (!hide) deleteUnusedSecret(profile.secretRef)
            updated
        }
    }

    internal suspend fun deleteAdministrationInvitations(targets: Map<String, String>,
                                                           unusedBySession: (String) -> Boolean): SavedSettings = mutex.withLock {
        val stored = settingsStore.read()
        val old = stored.decode()
        val removed = old.profiles.filter { targets[it.id] == it.secretRef && old.administrationOnly(it) && unusedBySession(it.id) }
        if (removed.isEmpty()) return@withLock old
        val updated = old.copy(profiles = old.profiles - removed.toSet())
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            settingsStore.writeExpected(stored, encoded, updated.full)
            removed.forEach { profile ->
                try { secretStore.delete(profile.secretRef) }
                catch (ex: CancellationException) { throw ex }
                catch (_: Exception) { }
            }
            updated
        }
    }

    private suspend fun deleteProfile(id: String, cascade: Boolean, unusedBySession: () -> Boolean): SavedSettings = mutex.withLock {
        val stored = settingsStore.read()
        val old = stored.decode()
        if (!cascade || !unusedBySession()) requireDisconnected()
        val profile = old.profiles.firstOrNull { it.id == id } ?: throw IllegalArgumentException("Профиль уже удалён")
        if (!cascade) require(id !in old.assignments.values && old.ipv4Rules.none { it.profileId == id } &&
            old.domainRules.none { it.profileId == id }) { "Remove rules before deleting this profile" }
        val updated = old.withoutProfile(id)
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            settingsStore.writeExpected(stored, encoded, updated.full)
            deleteUnusedSecret(profile.secretRef)
            updated
        }
    }

    private suspend fun deleteUnusedSecret(ref: String) {
        // If the settings write throws, its commit status is unknown. Retain the old key.
        try { secretStore.delete(ref) }
        catch (ex: CancellationException) { throw ex }
        catch (_: Exception) { /* An unused key is safe to retain. */ }
    }

    internal suspend fun commitRoutes(expected: SavedSettings, result: SavedSettings) = mutate(allowDuringSession = true) {
        // Manual conflicts retain the raw snapshot. The UI displays defaults even before the first edit.
        require(it == expected || routingDefaults(it) == expected) { "Настройки изменились. Повторите просмотр." }
        result
    }
    internal suspend fun changeLists(update: (RuleLibrary) -> RuleLibrary) = mutate(allowDuringSession = true) {
        val next = it.copy(library = update(it.library))
        next
    }

    /**
     * MIGA-32 F6: a rule-list name is metadata and is saved immediately and durably; the
     * list composition and assignments stay in the network draft. Works while the tunnel
     * runs and does not touch the applied snapshot.
     */
    internal suspend fun renameRuleList(id: String, name: String): SavedSettings = mutex.withLock {
        val trimmed = name.trim()
        require(trimmed.isNotEmpty() && trimmed.length <= 100) { "Укажите название списка" }
        val stored = settingsStore.read()
        val old = stored.decode()
        val existing = old.library.lists.firstOrNull { it.id == id }
            ?: throw IllegalArgumentException("Список уже удалён")
        require(old.library.lists.none { it.id != id && it.name.equals(trimmed, ignoreCase = true) }) {
            "Список с таким именем уже есть."
        }
        if (existing.name == trimmed) return@withLock old
        val updated = old.copy(library = old.library.copy(lists = old.library.lists.map {
            if (it.id == id) it.copy(name = trimmed) else it
        }))
        val encoded = SettingsCodec.encode(updated)
        val newRouting = stored.routing?.let { raw ->
            val decoded = RoutingListsCodec.decode(raw)
            RoutingListsCodec.encode(decoded.copy(lists = decoded.lists.map {
                if (it.id == id) it.copy(name = trimmed) else it
            }))
        }
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            if (newRouting != null) settingsStore.writeRoutingExpected(stored, encoded, updated.full, null, newRouting)
            else settingsStore.writeExpected(stored, encoded, updated.full)
            updated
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
        // R2/PRIMARY: choosing an inactive reserve as the main server enables it in the draft.
        require(profileId == null || old.routeProfiles.any { it.id == profileId && !it.requiresInvitation }) { "Сервер недоступен" }
        old.copy(full = old.full.copy(enabled = full, profileId = profileId))
    }

    internal suspend fun setRouteVisibility(id: String, hidden: Boolean, allowDuringSession: Boolean = false) = mutate(allowDuringSession = allowDuringSession) { old ->
        val profile = old.vpnProfiles.single { it.id == id }
        if (profile.hiddenFromRoutes == hidden) return@mutate old
        val next = old.copy(profiles = old.profiles.map {
            if (it.id == id) it.copy(hiddenFromRoutes = hidden, enabled = !hidden) else it
        })
        val fallback = next.primaryVpnProfile?.id
        next.copy(activeProfileId = if (hidden && old.activeProfileId == id) fallback else old.activeProfileId,
            full = next.full.copy(
                enabled = next.full.enabled && fallback != null,
                profileId = if (hidden && old.full.profileId == id) fallback else old.full.profileId))
    }

    internal suspend fun setServerEnabled(id: String, enabled: Boolean): SavedSettings {
        val previous = manualOverrides.put(id, enabled)
        try { return setServerEnabledValue(id, enabled) }
        catch (error: Throwable) {
            if (previous == null) manualOverrides.remove(id) else manualOverrides[id] = previous
            throw error
        }
    }

    /** Draft boundary: after Apply/Discard the persisted baseline is the new truth. */
    internal fun resetActivationOverrides() = manualOverrides.clear()

    private suspend fun setServerEnabledValue(id: String, enabled: Boolean) = mutate { old ->
        require(old.profiles.any { it.id == id }) { "Сервер удалён" }
        require(old.routeProfiles.any { it.id == id }) { "Сервер недоступен" }
        if (!enabled) {
            val profile = old.profiles.single { it.id == id }
            require(!(old.full.enabled && old.full.profileId == id)) {
                "Нельзя отключить основной сервер. Сначала выберите другой основной сервер."
            }
            val ruleUsers = buildList {
                old.assignments.filterValues { it == id }.keys.forEach { add("Приложения: $it") }
                old.ipv4Rules.filter { it.profileId == id }.forEach { add("IP: ${it.expression}") }
                old.domainRules.filter { it.profileId == id }.forEach { add("Домен: ${it.pattern}") }
                old.library.lists.filter { old.library.assignments[id]?.get(it.id) == true }.forEach { add("Список: ${it.name}") }
            }
            require(ruleUsers.isEmpty()) {
                "Сервер «${profile.name}» используется правилами: ${ruleUsers.joinToString("; ")}. " +
                    "Сначала переназначьте или удалите эти правила."
            }
        }
        val next = old.copy(profiles = old.profiles.map { if (it.id == id) it.copy(enabled = enabled) else it })
        next
    }

    internal suspend fun confirmMode(installed: FullPreferences) = mutate(allowDuringSession = true) {
        it.copy(full = installed)
    }

    internal suspend fun editRules(profileId: String, type: RouteTab, values: Set<String>, add: Boolean,
        approved: Map<String, String> = emptyMap()) = mutate(allowDuringSession = true) { old ->
        require(old.profiles.any { it.id == profileId }) { "Профиль удалён" }
        if (add) old.requireRuleApproval(type, values, profileId, approved)
        val updated = when (type) {
            RouteTab.APPS -> {
                val own = old.assignments.filterValues { it == profileId }.keys
                if (add) {
                    values.forEach { name ->
                        require(!name.endsWith(".exe", ignoreCase = true)) { "Файлы EXE относятся к Windows. Введите имя пакета Android." }
                        require(name.matches(Regex("[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)+"))) { "Недопустимое имя пакета Android: $name" }
                    }
                    old.copy(assignments = old.assignments + values.associateWith { profileId })
                } else old.copy(assignments = old.assignments - values.intersect(own))
            }
            RouteTab.IP -> {
                val rules = if (add) {
                    val byInterval = old.ipv4Rules.associateBy { Ipv4Interval.parse(it.expression) }
                    val requested = values.map(Ipv4Interval::normalize).associateBy(Ipv4Interval::parse)
                    val fixed = old.ipv4Rules.filterNot { Ipv4Interval.parse(it.expression) in requested }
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
        updated.copy(dnsProfileId = updated.dnsProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull()).also { next ->
            if (add) next.checkManualChange(old, profileId)
        }
    }


    suspend fun setProtocolLimit(limit: ProtocolLimit) = mutate(allowDuringSession = true) {
        it.copy(protocolLimit = limit)
    }

    suspend fun selectProfile(id: String): SavedSettings = mutate {
        require(it.profiles.any { profile -> profile.id == id }) { "Profile no longer exists" }
        it.copy(activeProfileId = id)
    }


    suspend fun togglePackage(name: String): SavedSettings = mutate {
        require(name.matches(Regex("[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)+"))) { "Invalid package name" }
        val id = it.activeProfileId ?: throw IllegalArgumentException("Choose a profile")
        val assignments = if (name in it.assignments) it.assignments - name else it.assignments + (name to id)
        val used = assignments.values.toSet() + it.ipv4Rules.map { rule -> rule.profileId } +
            it.domainRules.map { rule -> rule.profileId }
        it.copy(assignments = assignments, dnsProfileId = it.dnsProfileId?.takeIf { dns -> dns in used }
            ?: id.takeIf { it in used } ?: used.sorted().firstOrNull()).also { next ->
            if (name in assignments) next.checkManualChange(it, id)
        }
    }

    suspend fun assignPackage(name: String, profileId: String?, approved: Map<String, String> = emptyMap()): SavedSettings = mutate(allowDuringSession = true) {
        require(name.matches(Regex("[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)+"))) { "Invalid package name" }
        require(profileId == null || it.profiles.any { profile -> profile.id == profileId }) { "Profile no longer exists" }
        if (profileId != null) it.requireRuleApproval(RouteTab.APPS, setOf(name), profileId, approved)
        val assignments = if (profileId == null) it.assignments - name else it.assignments + (name to profileId)
        val used = assignments.values.toSet() + it.ipv4Rules.map { rule -> rule.profileId } +
            it.domainRules.map { rule -> rule.profileId }
        it.copy(assignments = assignments, dnsProfileId = it.dnsProfileId?.takeIf { dns -> dns in used }
            ?: it.activeProfileId?.takeIf { active -> active in used } ?: used.sorted().firstOrNull()).also { next ->
            if (profileId != null) next.checkManualChange(it, profileId)
        }
    }

    suspend fun selectDnsProfile(id: String): SavedSettings = mutate {
        require(id in it.assignments.values || it.ipv4Rules.any { rule -> rule.profileId == id } ||
            it.domainRules.any { rule -> rule.profileId == id }) {
            "Assign an application, IPv4, or domain rule to this DNS profile first"
        }
        it.copy(dnsProfileId = id)
    }

    suspend fun saveIpv4Rule(id: String?, profileId: String, expression: String, approved: Map<String, String> = emptyMap()): SavedSettings = mutate(allowDuringSession = true) { old ->
        require(old.profiles.any { it.id == profileId }) { "Profile no longer exists" }
        val canonical = Ipv4Interval.normalize(expression)
        val existing = old.ipv4Rules.firstOrNull { it.id == id }
        require(id == null || existing != null) { "Rule no longer exists" }
        old.requireRuleApproval(RouteTab.IP, setOf(expression), profileId, approved)
        val interval = Ipv4Interval.parse(canonical)
        val exact = old.ipv4Rules.firstOrNull { Ipv4Interval.parse(it.expression) == interval }
        val rule = SavedIpv4Rule(exact?.id ?: existing?.id ?: UUID.randomUUID().toString(), profileId, canonical)
        val remaining = old.ipv4Rules.filterNot { it.id == id || it.id == exact?.id }
        val rules = remaining + rule
        val used = old.assignments.values.toSet() + rules.map { it.profileId } + old.domainRules.map { it.profileId }
        old.copy(ipv4Rules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used } ?: profileId).checkManualChange(old, profileId)
    }

    suspend fun deleteIpv4Rule(id: String): SavedSettings = mutate(allowDuringSession = true) { old ->
        require(old.ipv4Rules.any { it.id == id }) { "Rule no longer exists" }
        val rules = old.ipv4Rules.filterNot { it.id == id }
        val used = old.assignments.values.toSet() + rules.map { it.profileId } + old.domainRules.map { it.profileId }
        old.copy(ipv4Rules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used }
            ?: old.activeProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
    }

    suspend fun saveDomainRule(id: String?, profileId: String, pattern: String, approved: Map<String, String> = emptyMap()): SavedSettings = mutate(allowDuringSession = true) { old ->
        require(old.profiles.any { it.id == profileId }) { "Profile no longer exists" }
        val existing = old.domainRules.firstOrNull { it.id == id }
        require(id == null || existing != null) { "Rule no longer exists" }
        old.requireRuleApproval(RouteTab.DOMAINS, setOf(pattern), profileId, approved)
        val canonical = DomainNames.pattern(pattern)
        val exact = old.domainRules.firstOrNull { it.pattern == canonical }
        val rule = SavedDomainRule(exact?.id ?: existing?.id ?: UUID.randomUUID().toString(), profileId, canonical)
        val remaining = old.domainRules.filterNot { it.id == id || it.id == exact?.id }
        val rules = remaining + rule
        val used = old.assignments.values.toSet() + old.ipv4Rules.map { it.profileId } + rules.map { it.profileId }
        old.copy(domainRules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used } ?: profileId).checkManualChange(old, profileId)
    }

    suspend fun deleteDomainRule(id: String): SavedSettings = mutate(allowDuringSession = true) { old ->
        require(old.domainRules.any { it.id == id }) { "Rule no longer exists" }
        val rules = old.domainRules.filterNot { it.id == id }
        val used = old.assignments.values.toSet() + old.ipv4Rules.map { it.profileId } + rules.map { it.profileId }
        old.copy(domainRules = rules, dnsProfileId = old.dnsProfileId?.takeIf { it in used }
            ?: old.activeProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
    }

    internal suspend fun exportInvitation(id: String, expectedHiddenSecretRef: String? = null): String = mutex.withLock {
        val profile = settingsStore.read().decode().profiles.singleOrNull { it.id == id }
            ?: error("Выбранный профиль больше недоступен")
        require(expectedHiddenSecretRef == null || profile.hiddenFromRoutes && profile.secretRef == expectedHiddenSecretRef) {
            "Скрытое приглашение изменилось"
        }
        invitationForShare(profile)
    }

    private suspend fun invitationForShare(profile: ServerProfile): String {
        require(!profile.requiresInvitation) { "У профиля нет действующего приглашения" }
        return SessionValidator.server(profile, secretStore.get(profile.secretRef)).invitation.also {
            parseServerQr(it).requireShareable()
        }
    }

    internal suspend fun exportPackage(ids: Set<String>, withAccess: Set<String>): ByteArray = mutex.withLock {
        val saved = settingsStore.read().decode()
        val profiles = saved.profiles.filter { it.id in ids }
        require(withAccess.size <= 1) { "Разрешена копия доступа только для одного профиля" }
        require(profiles.isNotEmpty() && profiles.size == ids.size && ids.containsAll(withAccess)) { "Проверьте выбор серверов" }
        val plan = RoutePlan(saved)
        require(plan.conflicts.isEmpty()) { "Перед экспортом устраните конфликты маршрутов." }
        val rows = profiles.map { profile ->
            val invitation = if (profile.id in withAccess) invitationForShare(profile) else null
            SharedServer(profile.id, profile.name, profile.address, profile.firstPort, profile.lastPort,
                plan.apps.filterValues { it == profile.id }.keys.sorted(),
                plan.ips.filter { it.profileId == profile.id && ':' !in it.expression }.map { it.expression }.distinctBy(Ipv4Interval::parse),
                plan.domains.filter { it.profileId == profile.id }.map { it.pattern }, invitation)
        }
        val primary = saved.full.profileId ?: saved.activeProfileId
        val routing = primary?.takeIf { it in ids }?.let { SharedRouting(it, !saved.full.enabled) }
        val bytes = UserPackageCodec.encode(UserPackage(rows, "android", routing))
        UserPackageCodec.read(bytes.inputStream())
        bytes
    }

    internal suspend fun suggestPackageTargets(pack: UserPackage): Map<String, ImportTarget?> = mutex.withLock {
        suggestImportTargets(settingsStore.read().decode(), pack) { secretStore.get(it) }
    }

    internal suspend fun previewPackage(pack: UserPackage, replace: Boolean, routing: Boolean,
        targets: Map<String, ImportTarget>? = null): PackagePreview = mutex.withLock {
        requireDisconnected()
        val stored = settingsStore.read()
        planImport(stored.decode(), pack, replace, routing, stored.document == null, targets) { secretStore.get(it) }
    }

    internal suspend fun applyPackage(preview: PackagePreview, allowDuringSession: Boolean = false,
                                      theme: ThemeChoice? = null, draft: StoredSettings? = null,
                                      expectedRouting: String? = null): SavedSettings = mutex.withLock {
        if (!allowDuringSession) requireDisconnected()
        val before = settingsStore.read()
        check(before.decode() == preview.before && (draft == null || before.routing == expectedRouting)) { "Настройки изменились. Повторите предпросмотр." }
        val updated = preview.after
        updated.checkMirrorChangesFrom(preview.before)
        val target = draft?.routing ?: before.routing
        before.checkWrite(updated, target)
        val document = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            val staged = mutableListOf<String>()
            suspend fun discard(refs: Iterable<String>) {
                for (ref in refs) try { secretStore.delete(ref) } catch (_: Exception) { /* Unreferenced fresh file. */ }
            }
            try {
                for ((ref, value) in preview.secrets) {
                    if (runCatching { secretStore.get(ref) }.getOrNull() != value) {
                        staged += ref
                        secretStore.put(ref, value)
                    }
                }
            } catch (ex: Exception) {
                discard(staged)
                throw ex
            }
            try {
                if (target != null && target != before.routing)
                    settingsStore.writeRoutingExpected(before, document, updated.full, theme, target)
                else settingsStore.writeExpected(before, document, updated.full, theme)
            } catch (ex: Exception) {
                val stored = runCatching { settingsStore.read().let { Triple(it.decode(), it.theme, it.routing) } }.getOrNull()
                if (stored?.first != updated || stored.third != target || theme != null && stored.second != theme) {
                    if (stored?.first == preview.before) discard(staged)
                    throw ex
                }
            }
            discard(preview.replacedRefs)
            updated
        }
    }

    private suspend fun mutate(allowDuringSession: Boolean = false, change: (SavedSettings) -> SavedSettings): SavedSettings = mutex.withLock {
        if (!allowDuringSession) requireDisconnected()
        val stored = settingsStore.read()
        val baseline = (settingsStore as? SettingsEditor)?.original
        val before = stored.decode()
        val changed = change(before)
        val reconciled = if (baseline != null) changed.activationReconciled(baseline, manualOverrides) else changed
        val changedSources = !reconciled.sameRoutes(before) ||
            reconciled.enabledVpnProfiles.map { it.id } != before.enabledVpnProfiles.map { it.id }
        val updated = if (baseline != null && changedSources) {
            val uids = if (reconciled.assignments.isNotEmpty() || reconciled.library.lists.any { it.apps.isNotEmpty() })
                installedUids() else emptyMap()
            val checked = reconciled.withPreviousRoutes(baseline, uids)
            for ((key, decision) in reconciled.library.decisions) {
                if (decision != before.library.decisions[key]) {
                    val actual = checked.library.decisions[key]
                    require(actual?.destination == decision.destination && actual?.stale != true) {
                        "Состав маршрутов изменился. Повторите выбор."
                    }
                }
            }
            checked
        } else reconciled
        val encoded = SettingsCodec.encode(updated)
        currentCoroutineContext().ensureActive()
        withContext(NonCancellable) {
            settingsStore.writeExpected(stored, encoded, updated.full)
            updated
        }
    }

    suspend fun snapshot(availablePackages: Set<String>, directAvailable: Boolean, source: SavedSettings? = null,
                         packageUids: Map<String, Int> = emptyMap()): SessionSettings = mutex.withLock {
        val saved = source ?: settingsStore.read().decode()
        if (saved.full.enabled) {
            val profile = requireNotNull(saved.primaryVpnProfile) { "Выберите сервер" }
            require(!profile.requiresInvitation) { "Введите новое приглашение MIGA для сервера ${profile.name}" }
            val session = sessionFor(saved, profile)
            return@withLock SessionSettings(mapOf(profile.id to session), emptyMap(), captureMode = CaptureMode.FULL_PUBLIC_IPV4,
                source = saved)
        }
        // App-only routing must leave unassigned UIDs on their physical network.
        val plan = RoutePlan(saved, packageUids)
        plan.diagnostic?.let { throw IllegalArgumentException(it) }
        require(!plan.noRouteAfterConflicts(directAvailable)) { "Назначьте сервер хотя бы одному участку в «Маршрутизации»." }
        require(directAvailable || !plan.needsMixedCapture) {
            "Невозможно защитить неназначенные IP и домены в режиме только для приложений."
        }
        val assignments = plan.captureApps()
        val ipRules = plan.captureIps()
        val domainRules = plan.dnsRules()
        val mode = if (directAvailable && (ipRules.isNotEmpty() || domainRules.isNotEmpty()))
            CaptureMode.PUBLIC_IPV4_RULES else CaptureMode.ASSIGNED_APPS
        if (mode == CaptureMode.ASSIGNED_APPS)
            require(assignments.isNotEmpty()) { "Choose at least one application" }
        else require(assignments.isNotEmpty() || ipRules.isNotEmpty() || domainRules.isNotEmpty()) {
            "Choose an application or add an IPv4 or domain rule before public capture"
        }
        val activeAssignments = assignments.filterKeys { it in availablePackages }
        if (mode == CaptureMode.ASSIGNED_APPS) require(activeAssignments.isNotEmpty()) {
            "Ни одно из выбранных приложений не установлено. Правила сохранены."
        }
        val needed = activeAssignments.values.filter { it.isNotEmpty() }.toSet() +
            if (mode == CaptureMode.PUBLIC_IPV4_RULES)
                (ipRules.map { it.profileId } + domainRules.map { it.profileId }).filter { it.isNotEmpty() }
            else emptySet()
        val required = saved.profiles.filter { it.id in needed }
        require(required.none { !it.enabled || it.hiddenFromRoutes }) {
            "Правила ссылаются на неактивный сервер: " +
                required.filter { !it.enabled || it.hiddenFromRoutes }.joinToString { it.name } +
                ". Сначала переназначьте или удалите эти правила."
        }
        val pending = required.filter { it.requiresInvitation }
        require(pending.isEmpty()) {
            "Введите новое приглашение MIGA для серверов: ${pending.joinToString { it.name }}. Правила сохранены."
        }
        require(required.isNotEmpty()) { "Назначьте сервер хотя бы одному доступному участку." }
        val profiles = required.associate { profile ->
            profile.id to sessionFor(saved, profile)
        }
        val rules = if (mode == CaptureMode.PUBLIC_IPV4_RULES)
            ipRules.map { StaticIpv4Rule(it.id, it.profileId, Ipv4Interval.parse(it.expression)) }
        else emptyList()
        val domains = if (mode == CaptureMode.PUBLIC_IPV4_RULES)
            domainRules
        else emptyList()
        SessionSettings(profiles, activeAssignments, captureMode = mode,
            ipv4Rules = rules, domainRules = domains, source = saved)
    }
}
