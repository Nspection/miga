package org.miga.android

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.IDN
import java.util.Base64
import java.util.Locale
import java.util.UUID
import org.miga.core.DomainNames
import org.miga.core.Ipv4Interval

/**
 * Named routing lists. The library is stored as a separate `routing_lists` document; the ordinary
 * settings document stays schema 6 and is always written together with the library.
 */

enum class RoutesMode { ORDINARY, LISTS }

data class ListEntries(
    val apps: List<String> = emptyList(),
    val ipv4: List<String> = emptyList(),
    val ipv6: List<String> = emptyList(),
    val domains: List<String> = emptyList(),
)

data class NamedList(
    val id: String,
    val name: String,
    val serverId: String? = null,
    val enabled: Boolean = false,
    val entries: ListEntries = ListEntries(),
)

data class OrdinaryRoutes(
    val assignments: Map<String, String> = emptyMap(),
    val ipv4: List<SavedIpv4Rule> = emptyList(),
    val domains: List<SavedDomainRule> = emptyList(),
)

data class RoutingLists(
    val schemaVersion: Int = 1,
    val mode: RoutesMode = RoutesMode.ORDINARY,
    val seeded: Boolean = false,
    val lists: List<NamedList> = emptyList(),
    val ordinary: OrdinaryRoutes = OrdinaryRoutes(),
)

data class CompiledRoutes(
    val assignments: Map<String, String>,
    val ipv4: List<SavedIpv4Rule>,
    val domains: List<SavedDomainRule>,
)

/** Result of one list operation: both documents plus conflicts that blocked it. */
class ListUpdate(
    val settings: SavedSettings,
    val lists: RoutingLists,
    val conflicts: List<ListConflict> = emptyList(),
    val createdListId: String? = null,
)

/** The three exits offered by A7/W7. Each one is applied as a single atomic write. */
sealed interface ListConflictFix {
    data class MoveServer(val serverId: String) : ListConflictFix
    data class DisableOther(val listId: String) : ListConflictFix
    data class RemoveCommon(val otherListId: String) : ListConflictFix
}

/**
 * A routing overlap between two enabled lists bound to different servers. `count` is the number of
 * conflicting elements of the subject list, `samples` at most three normalized values from it.
 */
enum class ConflictReason { SERVER, COMPOSITION }

data class ListConflict(
    val listId: String,
    val listName: String,
    val serverId: String?,
    val otherListId: String,
    val otherName: String,
    val otherServerId: String?,
    val count: Int,
    val samples: List<String>,
    val exact: Boolean,
    val reason: ConflictReason = ConflictReason.SERVER,
)

/**
 * The last-resort conflict gate: compilation and snapshot throw it, ordinary operations return
 * [ListConflict] instead. It extends IllegalArgumentException so the existing MigaViewModel.safeMessage
 * shows the text unchanged.
 */
class ListConflictException(message: String) : IllegalArgumentException(message)

/**
 * The stored `routing_lists` document cannot be read. Operations that need the library refuse with
 * [LISTS_UNAVAILABLE]; the bytes stay untouched and the VPN keeps the main-document routes.
 */
class ListsUnavailableException(message: String = LISTS_UNAVAILABLE) : IllegalArgumentException(message)

/** What actually routes for one list; name and IPv6 are deliberately excluded. */
internal data class RoutingContribution(val serverId: String, val entries: ListEntries)

internal fun contributionOf(list: NamedList?, profiles: List<ServerProfile>): RoutingContribution? {
    if (list == null || !list.enabled) return null
    val server = list.serverId ?: return null
    if (profiles.none { it.id == server && !it.requiresInvitation }) return null
    return RoutingContribution(server, RoutingListsCompiler.contribution(list, profiles))
}

internal fun routingContributions(library: RoutingLists?, profiles: List<ServerProfile>): Map<String, RoutingContribution> =
    library?.lists?.mapNotNull { list -> contributionOf(list, profiles)?.let { list.id to it } }?.toMap().orEmpty()

/** Routing equality: renamed and disabled drafts do not create pending work. */
internal fun sameRouting(left: RoutingLists?, right: RoutingLists?, profiles: List<ServerProfile>): Boolean {
    if (left == null || right == null) return left == right
    return routingContributions(left, profiles) == routingContributions(right, profiles)
}

/** Pending work is measured only against the last installed snapshot, never against a draft. */
internal fun routesPending(saved: SavedSettings, library: RoutingLists?, applied: AppliedState?): Boolean {
    if (applied == null) return false
    val appliedMode = applied.lists?.mode ?: RoutesMode.ORDINARY
    val currentMode = library?.mode ?: RoutesMode.ORDINARY
    if (currentMode != appliedMode) return true
    return if (currentMode == RoutesMode.LISTS)
        !sameRouting(library, applied.lists, saved.profiles)
    else !saved.sameRoutes(applied.settings)
}

internal const val EMPTY_SET_CANNOT_APPLY =
    "Изменения сохранены, но пустой набор применить нельзя. Добавьте правило или выключите режим списков"

/**
 * Whether the current draft can produce a snapshot at all. The snapshot requires at least one
 * applicable route: applications in the assigned-apps mode, or any route when public capture is
 * available. An empty library is a legal library, but not a legal tunnel configuration.
 */
internal fun canApplySet(saved: SavedSettings, library: RoutingLists?, directAvailable: Boolean,
                         full: Boolean = saved.full.enabled): Boolean {
    if (full) return true
    val apps: Boolean
    val ips: Boolean
    val domains: Boolean
    if (library?.mode == RoutesMode.LISTS) {
        val usable = saved.profiles.filterNot { it.requiresInvitation }.map { it.id }.toSet()
        val active = library.lists.filter { it.enabled && it.serverId != null && it.serverId in usable }
        apps = active.any { it.entries.apps.isNotEmpty() }
        ips = active.any { it.entries.ipv4.isNotEmpty() }
        domains = active.any { it.entries.domains.isNotEmpty() }
    } else {
        apps = saved.assignments.isNotEmpty()
        ips = saved.ipv4Rules.isNotEmpty()
        domains = saved.domainRules.isNotEmpty()
    }
    return if (directAvailable && (ips || domains)) true else apps
}

/** What the lists screen must show above the library; null means no strip at all. */
internal data class PendingStripState(
    val clean: Boolean,
    val canApply: Boolean,
    val showApply: Boolean,
    val reason: String?,
)

internal fun pendingStripState(saved: SavedSettings, library: RoutingLists?, applied: AppliedState?,
                               directAvailable: Boolean, connected: Boolean): PendingStripState? {
    if (applied == null) return null
    val pending = routesPending(saved, library, applied)
    val libraryNotEmpty = library?.lists?.isNotEmpty() == true
    val appliedNotEmpty = applied.lists?.lists?.isNotEmpty() == true
    if (!pending && !libraryNotEmpty && !appliedNotEmpty) return null
    val canApply = canApplySet(saved, library, directAvailable, applied.settings.full.enabled)
    return PendingStripState(
        clean = !pending,
        canApply = canApply,
        showApply = pending && connected && canApply,
        reason = if (pending && !canApply) EMPTY_SET_CANNOT_APPLY else null,
    )
}

/** Everything that has to be shown to the user because the lists cannot be applied. */
internal fun ListConflict.describe(serverName: String?, otherServerName: String?): String {
    val mine = serverName ?: "без сервера"
    val theirs = otherServerName ?: "без сервера"
    return "На «$mine» список «$listName» пересекается с «$otherName» → $theirs: $count общих элементов. " +
        "Один элемент не может идти сразу на два сервера."
}

internal fun conflictSummary(conflicts: List<ListConflict>, profiles: List<ServerProfile> = emptyList()): String {
    if (conflicts.isEmpty()) return ""
    fun profile(id: String?) = profiles.firstOrNull { it.id == id }?.name
    val first = conflicts.first()
    val head = first.describe(profile(first.serverId), profile(first.otherServerId))
    val rest = conflicts.drop(1)
    if (rest.isEmpty()) return head
    return head + "\nЕщё пересечения: " + rest.joinToString(", ") { "«${it.listName}» → «${it.otherName}»" } + "."
}

internal fun ListConflict.examples(): String = samples.joinToString(" · ")

internal const val LISTS_CORRUPT = "Списки маршрутов повреждены. Данные не изменены."
internal const val LISTS_LIMIT =
    "На Android в маршрутах может быть не больше 1000 приложений, адресов или доменов. Сократите включённые списки."
internal const val LISTS_MODE_GUARD = "Маршруты по спискам включены. Изменяйте состав списков."
internal const val RECONCILE_NOTICE = "Маршруты изменены другой версией MIGA и заменены списками."
internal const val LISTS_IMPORT_MODE = "Файл содержит списки. Включите режим списков, чтобы импортировать его."
internal const val ORDINARY_IMPORT_MODE =
    "Файл содержит правила обычного режима. Включите обычный режим, чтобы импортировать его."
internal const val LISTS_EXPORT_UNAVAILABLE = "Экспорт списков пока не поддерживается. Включите обычный режим."
internal const val LISTS_UNAVAILABLE =
    "Списки маршрутов недоступны. VPN работает по маршрутам основного документа, библиотека списков сохранена без изменений."
internal const val LISTS_UNAVAILABLE_NOTICE =
    "Списки маршрутов недоступны: документ повреждён. VPN запустится по маршрутам основного документа, списки сохранены без изменений."
internal const val LISTS_EXPORT_CONFIRM =
    "Файл перенесёт только обычные настройки. Именованные списки останутся на этом устройстве."

/** Android package name validation shared by ordinary rules and list composition. */
internal fun androidPackage(value: String): String? =
    value.takeIf { it.matches(Regex("[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)+")) }

/** Deterministic UUIDs keep both documents byte-stable for the same model. */
internal fun listUuid(seed: String): String = UUID.nameUUIDFromBytes(seed.toByteArray(Charsets.UTF_8)).toString()

internal fun ruleUuid(seed: String): String = UUID.nameUUIDFromBytes(seed.toByteArray(Charsets.UTF_8)).toString()

/** The `routing_lists` DataStore value: Base64 of a versioned big-endian document. */
object RoutingListsCodec {
    const val MAX_BYTES = 1_000_000
    const val MAX_LISTS = 100
    const val MAX_ENTRIES = 1000
    const val NAME_LENGTH = 80

    fun encode(library: RoutingLists): String {
        validate(library)
        val bytes = ByteArrayOutputStream()
        DataOutputStream(bytes).use { out ->
            out.writeInt(library.schemaVersion)
            out.writeUTF(library.mode.name)
            out.writeBoolean(library.seeded)
            out.writeInt(library.lists.size)
            library.lists.forEach { list ->
                out.writeUTF(list.id)
                out.writeUTF(list.name)
                out.writeBoolean(list.serverId != null)
                list.serverId?.let(out::writeUTF)
                out.writeBoolean(list.enabled)
                writeValues(out, list.entries.apps)
                writeValues(out, list.entries.ipv4)
                writeValues(out, list.entries.ipv6)
                writeValues(out, list.entries.domains)
            }
            out.writeInt(library.ordinary.assignments.size)
            library.ordinary.assignments.toSortedMap().forEach { (name, id) ->
                out.writeUTF(name)
                out.writeUTF(id)
            }
            out.writeInt(library.ordinary.ipv4.size)
            library.ordinary.ipv4.forEach { rule ->
                out.writeUTF(rule.id)
                out.writeUTF(rule.profileId)
                out.writeUTF(rule.expression)
            }
            out.writeInt(library.ordinary.domains.size)
            library.ordinary.domains.forEach { rule ->
                out.writeUTF(rule.id)
                out.writeUTF(rule.profileId)
                out.writeUTF(rule.pattern)
            }
        }
        val encoded = bytes.toByteArray()
        // Never write a document the decoder would refuse to read.
        if (encoded.size > MAX_BYTES) throw SettingsCorrupt(LISTS_CORRUPT)
        return Base64.getEncoder().encodeToString(encoded)
    }

    fun decode(raw: String?): RoutingLists {
        if (raw == null) return RoutingLists()
        try {
            val bytes = Base64.getDecoder().decode(raw)
            if (bytes.size > MAX_BYTES) corrupt()
            val input = DataInputStream(ByteArrayInputStream(bytes))
            val version = input.readInt()
            if (version != 1) corrupt()
            val modeName = input.readUTF()
            val mode = RoutesMode.entries.firstOrNull { it.name == modeName } ?: corrupt()
            val seeded = input.readBoolean()
            val count = input.readInt()
            if (count !in 0..MAX_LISTS) corrupt()
            val lists = List(count) {
                val id = canonicalUuid(input.readUTF())
                val name = input.readUTF()
                val serverId = if (input.readBoolean()) canonicalUuid(input.readUTF()) else null
                val enabled = input.readBoolean()
                val apps = readValues(input).map { androidPackage(it) ?: corrupt() }
                val ipv4 = readValues(input).map { interval(it) }
                val ipv6 = readValues(input).map { ipv6(it) }
                val domains = readValues(input).map { domain(it) }
                NamedList(id, name, serverId, enabled, ListEntries(apps, ipv4, ipv6, domains))
            }
            val assignments = List(input.readInt().also { if (it !in 0..MAX_ENTRIES) corrupt() }) {
                val name = input.readUTF()
                androidPackage(name) ?: corrupt()
                name to canonicalUuid(input.readUTF())
            }.toMap()
            val ipv4 = List(input.readInt().also { if (it !in 0..MAX_ENTRIES) corrupt() }) {
                val id = canonicalUuid(input.readUTF())
                val profileId = canonicalUuid(input.readUTF())
                val expression = interval(input.readUTF())
                SavedIpv4Rule(id, profileId, expression)
            }
            val domains = List(input.readInt().also { if (it !in 0..MAX_ENTRIES) corrupt() }) {
                val id = canonicalUuid(input.readUTF())
                val profileId = canonicalUuid(input.readUTF())
                val pattern = domain(input.readUTF())
                SavedDomainRule(id, profileId, pattern)
            }
            if (input.available() != 0) corrupt()
            return RoutingLists(1, mode, seeded, lists, OrdinaryRoutes(assignments, ipv4, domains)).also(::validate)
        } catch (ex: SettingsCorrupt) {
            throw ex
        } catch (_: Exception) {
            corrupt()
        }
    }

    fun validate(library: RoutingLists) {
        if (library.schemaVersion != 1) corrupt()
        if (library.lists.size > MAX_LISTS) corrupt()
        val ids = library.lists.map { it.id }
        if (ids.toSet().size != ids.size) corrupt()
        library.lists.forEach { list ->
            canonicalUuid(list.id)
            validName(list.name) ?: corrupt()
            list.serverId?.let(::canonicalUuid)
            if (list.entries.apps.size > MAX_ENTRIES || list.entries.ipv4.size > MAX_ENTRIES ||
                list.entries.ipv6.size > MAX_ENTRIES || list.entries.domains.size > MAX_ENTRIES) corrupt()
            if (list.entries.apps.any { androidPackage(it) != it }) corrupt()
            if (list.entries.apps.distinct().size != list.entries.apps.size) corrupt()
            val intervals = list.entries.ipv4.map { interval(it) }
            if (intervals.distinct().size != intervals.size) corrupt()
            list.entries.ipv6.forEach { ipv6(it) }
            if (list.entries.ipv6.distinct().size != list.entries.ipv6.size) corrupt()
            val patterns = list.entries.domains.map { domain(it) }
            if (patterns.distinct().size != patterns.size) corrupt()
        }
        val ordinary = library.ordinary
        if (ordinary.assignments.size > MAX_ENTRIES) corrupt()
        if (ordinary.assignments.keys.any { androidPackage(it) != it }) corrupt()
        ordinary.assignments.values.forEach { canonicalUuid(it) }
        if (ordinary.ipv4.size > MAX_ENTRIES || ordinary.domains.size > MAX_ENTRIES) corrupt()
        ordinary.ipv4.forEach { canonicalUuid(it.id); canonicalUuid(it.profileId); interval(it.expression) }
        ordinary.domains.forEach { canonicalUuid(it.id); canonicalUuid(it.profileId); domain(it.pattern) }
        if (ordinary.ipv4.map { it.id }.toSet().size != ordinary.ipv4.size ||
            ordinary.domains.map { it.id }.toSet().size != ordinary.domains.size) corrupt()
        if (ordinary.ipv4.map { it.profileId to Ipv4Interval.parse(it.expression) }.toSet().size != ordinary.ipv4.size) corrupt()
        if (ordinary.domains.map { it.profileId to it.pattern }.toSet().size != ordinary.domains.size) corrupt()
    }

    private fun writeValues(out: DataOutputStream, values: List<String>) {
        out.writeInt(values.size)
        values.forEach(out::writeUTF)
    }

    private fun readValues(input: DataInputStream): List<String> {
        val size = input.readInt()
        if (size !in 0..MAX_ENTRIES) corrupt()
        return List(size) { input.readUTF() }
    }

    private fun canonicalUuid(value: String): String {
        if (runCatching { UUID.fromString(value) }.getOrNull()?.toString() != value) corrupt()
        return value
    }

    private fun interval(value: String): String {
        val canonical = Ipv4Interval.normalize(value)
        if (canonical != value) corrupt()
        return canonical
    }

    private fun domain(value: String): String {
        if (DomainNames.pattern(value) != value) corrupt()
        return value
    }

    private fun ipv6(value: String): String {
        if (Ipv6Text.normalize(value) != value) corrupt()
        return value
    }

    internal fun validName(value: String): String? =
        value.takeIf { it.isNotBlank() && it.length <= NAME_LENGTH && it.none(Char::isISOControl) }

    private fun corrupt(): Nothing = throw SettingsCorrupt(LISTS_CORRUPT)
}

/** Ordinary rules currently held by the main document, saved as the inactive set. */
internal fun SavedSettings.ordinaryRoutes(): OrdinaryRoutes =
    OrdinaryRoutes(assignments.toMap(), ipv4Rules.toList(), domainRules.toList())

/** Restores the inactive set into the main document; profiles removed meanwhile are dropped. */
internal fun SavedSettings.withOrdinaryRoutes(routes: OrdinaryRoutes): SavedSettings {
    val ids = profiles.map { it.id }.toSet()
    val restored = copy(
        assignments = routes.assignments.filterValues { it in ids },
        ipv4Rules = routes.ipv4.filter { it.profileId in ids },
        domainRules = routes.domains.filter { it.profileId in ids },
    )
    val used = restored.assignments.values.toSet() + restored.ipv4Rules.map { it.profileId } +
        restored.domainRules.map { it.profileId }
    val result = restored.copy(dnsProfileId = restored.dnsProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
    SettingsCodec.validate(result)
    return result
}

/** Replaces the routing fields of the main document with a compiled union. */
internal fun SavedSettings.withCompiledRoutes(compiled: CompiledRoutes): SavedSettings {
    val used = compiled.assignments.values.toSet() + compiled.ipv4.map { it.profileId } + compiled.domains.map { it.profileId }
    val result = copy(
        assignments = compiled.assignments,
        ipv4Rules = compiled.ipv4,
        domainRules = compiled.domains,
        dnsProfileId = used.sorted().firstOrNull(),
        captureMode = if (compiled.ipv4.isEmpty() && compiled.domains.isEmpty())
            CaptureMode.ASSIGNED_APPS else CaptureMode.PUBLIC_IPV4_RULES,
    )
    SettingsCodec.validate(result)
    return result
}

object RoutingListsCompiler {
    /**
     * The union of enabled lists that are bound to a profile that still exists. Disabled, unbound and
     * dangling lists are ignored (INV-3). Conflicts between different servers throw; overlapping
     * rules for one server stay as separate rows.
     */
    fun compile(saved: SavedSettings, library: RoutingLists): CompiledRoutes {
        if (library.lists.any { list ->
                list.entries.apps.size > RoutingListsCodec.MAX_ENTRIES ||
                    list.entries.ipv4.size > RoutingListsCodec.MAX_ENTRIES ||
                    list.entries.ipv6.size > RoutingListsCodec.MAX_ENTRIES ||
                    list.entries.domains.size > RoutingListsCodec.MAX_ENTRIES
            }) throw SettingsCorrupt(LISTS_LIMIT)
        RoutingListsCodec.validate(library)
        val profiles = saved.profiles.associateBy { it.id }
        val active = library.lists.filter { it.enabled && it.serverId != null && it.serverId in profiles }
        val conflicts = conflicts(library, saved.profiles)
        if (conflicts.isNotEmpty()) throw ListConflictException(conflictSummary(conflicts, saved.profiles))
        val apps = LinkedHashMap<String, String>()
        val ipv4 = LinkedHashMap<Ipv4Interval, SavedIpv4Rule>()
        val domains = LinkedHashMap<String, SavedDomainRule>()
        for (list in active.sortedBy { it.id }) {
            val serverId = checkNotNull(list.serverId)
            for (value in list.entries.apps.sorted()) {
                val packageName = androidPackage(value) ?: throw IllegalArgumentException("Недопустимое имя пакета Android: $value")
                val owner = apps.putIfAbsent(packageName, serverId)
                check(owner == null || owner == serverId) { "Дубли приложений между серверами" }
            }
            for (value in list.entries.ipv4.sortedBy { Ipv4Interval.parse(it).first }) {
                val normalized = Ipv4Interval.normalize(value)
                val parsed = Ipv4Interval.parse(normalized)
                val existing = ipv4[parsed]
                if (existing == null) {
                    ipv4[parsed] = SavedIpv4Rule(ruleUuid("miga-list/${list.id}/ipv4/$normalized"), serverId, normalized)
                } else check(existing.profileId == serverId) { "Диапазоны пересекаются между серверами" }
            }
            for (value in list.entries.domains.sorted()) {
                val pattern = DomainNames.pattern(value)
                val existing = domains[pattern]
                if (existing == null) {
                    domains[pattern] = SavedDomainRule(ruleUuid("miga-list/${list.id}/domain/$pattern"), serverId, pattern)
                } else check(existing.profileId == serverId) { "Домены пересекаются между серверами" }
            }
        }
        if (apps.size > RoutingListsCodec.MAX_ENTRIES || ipv4.size > RoutingListsCodec.MAX_ENTRIES ||
            domains.size > RoutingListsCodec.MAX_ENTRIES) throw SettingsCorrupt(LISTS_LIMIT)
        return CompiledRoutes(apps, ipv4.values.toList(), domains.values.toList())
    }

    /** One list per saved VPN server. Invitation-only profiles stay in Ordinary. */
    fun seed(saved: SavedSettings): RoutingLists {
        val lists = saved.profiles.filterNot { it.requiresInvitation }.sortedBy { it.id }.map { profile ->
            val apps = saved.assignments.filterValues { it == profile.id }.keys.sorted()
            val ipv4 = saved.ipv4Rules.filter { it.profileId == profile.id }
                .map { Ipv4Interval.normalize(it.expression) }.distinct()
                .sortedBy { Ipv4Interval.parse(it).first }
            val domains = saved.domainRules.filter { it.profileId == profile.id }.map { it.pattern }.distinct().sorted()
            NamedList(
                id = listUuid("miga-list/seed/${profile.id}"),
                name = profile.name,
                serverId = profile.id,
                enabled = apps.isNotEmpty() || ipv4.isNotEmpty() || domains.isNotEmpty(),
                entries = ListEntries(apps, ipv4, emptyList(), domains),
            )
        }
        return RoutingLists(lists = lists)
    }

    /** All conflicts of the library, only between enabled lists bound to existing, different servers. */
    fun conflicts(library: RoutingLists, profiles: List<ServerProfile>): List<ListConflict> {
        val available = profiles.map { it.id }.toSet()
        val eligible = library.lists.filter { it.enabled && it.serverId != null && it.serverId in available }
        val result = mutableListOf<ListConflict>()
        for (index in eligible.indices) {
            for (other in index + 1 until eligible.size) {
                conflict(eligible[index], eligible[other])?.let(result::add)
            }
        }
        return result
    }

    /** Conflicts of one candidate list against every other enabled list on another server. */
    fun conflicts(library: RoutingLists, profiles: List<ServerProfile>, candidate: NamedList): List<ListConflict> {
        val available = profiles.map { it.id }.toSet()
        if (!candidate.enabled || candidate.serverId == null || candidate.serverId !in available) return emptyList()
        return library.lists.filter { it.id != candidate.id && it.enabled && it.serverId != null && it.serverId in available }
            .mapNotNull { other -> conflict(candidate, other) }
    }

    /** What a list contributes to the routing table: nothing unless enabled and bound. */
    fun contribution(list: NamedList, profiles: List<ServerProfile>): ListEntries {
        if (!list.enabled || list.serverId == null ||
            profiles.none { it.id == list.serverId && !it.requiresInvitation }) return ListEntries()
        return ListEntries(
            apps = list.entries.apps.distinct().sorted(),
            ipv4 = list.entries.ipv4.map { Ipv4Interval.canonical(Ipv4Interval.parse(it)) }.distinct()
                .sortedBy { Ipv4Interval.parse(it).first },
            ipv6 = emptyList(),
            domains = list.entries.domains.map { DomainNames.pattern(it) }.distinct().sorted(),
        )
    }

    private fun conflict(subject: NamedList, other: NamedList): ListConflict? {
        if (subject.serverId == null || other.serverId == null || subject.serverId == other.serverId) return null
        val otherApps = other.entries.apps.toHashSet()
        val apps = subject.entries.apps.filter { it in otherApps }
        val subjectIps = subject.entries.ipv4.map { Ipv4Interval.parse(it) }
        val otherIps = other.entries.ipv4.map { Ipv4Interval.parse(it) }
        val ipConflicts = subjectIps.filter { ip -> otherIps.any { it.overlaps(ip) } }
        val exactIps = ipConflicts.all { ip -> otherIps.any { it == ip } }
        val otherDomains = DomainIndex(other.entries.domains)
        val otherPatterns = other.entries.domains.toHashSet()
        val domainConflicts = subject.entries.domains.filter { otherDomains.conflicts(it) }
        val exactDomains = domainConflicts.all { !it.startsWith("*.") && it in otherPatterns }
        val count = apps.size + ipConflicts.size + domainConflicts.size
        if (count == 0) return null
        val samples = buildList {
            addAll(apps.take(3))
            if (size < 3) addAll(ipConflicts.take(3 - size).map(Ipv4Interval::canonical))
            if (size < 3) addAll(domainConflicts.take(3 - size))
        }
        return ListConflict(
            listId = subject.id,
            listName = subject.name,
            serverId = subject.serverId,
            otherListId = other.id,
            otherName = other.name,
            otherServerId = other.serverId,
            count = count,
            samples = samples,
            exact = exactIps && exactDomains,
        )
    }
}

/** Hash index that answers "does this pattern cross any of my domains" in O(labels). */
internal class DomainIndex(domains: List<String>) {
    private val exact = HashSet<String>()
    private val wild = HashSet<String>()
    private val underWild = HashSet<String>()

    init {
        for (pattern in domains) {
            if (pattern.startsWith("*.")) {
                val suffix = pattern.substring(2)
                wild += suffix
                addAncestors(suffix)
            } else {
                exact += pattern
                addAncestors(pattern)
            }
        }
    }

    fun conflicts(pattern: String): Boolean {
        val wildcard = pattern.startsWith("*.")
        val name = if (wildcard) pattern.substring(2) else pattern
        if (name in exact || name in wild) return true
        var index = name.indexOf('.')
        while (index >= 0) {
            if (name.substring(index + 1) in wild) return true
            index = name.indexOf('.', index + 1)
        }
        return wildcard && name in underWild
    }

    private fun addAncestors(domain: String) {
        var index = domain.indexOf('.')
        while (index >= 0) {
            underWild += domain.substring(index + 1)
            index = domain.indexOf('.', index + 1)
        }
    }
}

/** RFC 5952-style IPv6 canonicalization without DNS lookups. IPv6 is stored, never routed. */
internal object Ipv6Text {
    fun normalize(text: String): String? {
        val value = text.trim()
        if (value.isEmpty() || ':' !in value) return null
        val parts = value.split('/')
        if (parts.size > 2) return null
        val groups = parse(parts[0]) ?: return null
        if (parts.size == 1) return format(groups)
        val prefix = parts[1].toIntOrNull() ?: return null
        if (parts[1].isEmpty() || parts[1].any { it !in '0'..'9' } || prefix !in 0..128) return null
        return format(groups) + "/" + prefix
    }

    private fun parse(text: String): IntArray? {
        if (text.isEmpty()) return null
        val halves = text.split("::")
        if (halves.size > 2) return null
        val left = groups(halves[0]) ?: return null
        val right = if (halves.size == 2) groups(halves[1]) ?: return null else emptyList()
        val total = left.size + right.size
        if (halves.size == 2) {
            if (total > 7) return null
            return (left + List(8 - total) { 0 } + right).toIntArray()
        }
        return if (left.size == 8) left.toIntArray() else null
    }

    private fun groups(part: String): List<Int>? {
        if (part.isEmpty()) return emptyList()
        val items = part.split(':')
        val result = mutableListOf<Int>()
        for ((index, item) in items.withIndex()) {
            if (item.contains('.')) {
                if (index != items.lastIndex) return null
                val address = runCatching { Ipv4Interval.address(item) }.getOrNull() ?: return null
                result += ((address shr 16) and 0xffff).toInt()
                result += (address and 0xffff).toInt()
                continue
            }
            if (item.length !in 1..4) return null
            if (item.any { it !in '0'..'9' && it !in 'a'..'f' && it !in 'A'..'F' }) return null
            result += item.toInt(16)
        }
        return result
    }

    private fun format(groups: IntArray): String {
        var bestStart = -1
        var bestLength = 0
        var index = 0
        while (index < groups.size) {
            if (groups[index] != 0) {
                index++
                continue
            }
            var end = index
            while (end < groups.size && groups[end] == 0) end++
            if (end - index > bestLength) {
                bestStart = index
                bestLength = end - index
            }
            index = end
        }
        val hex = groups.map { Integer.toHexString(it) }
        if (bestLength < 2) return hex.joinToString(":")
        val head = hex.subList(0, bestStart).joinToString(":")
        val tail = hex.subList(bestStart + bestLength, hex.size).joinToString(":")
        return when {
            head.isEmpty() && tail.isEmpty() -> "::"
            head.isEmpty() -> "::$tail"
            tail.isEmpty() -> "$head::"
            else -> "$head::$tail"
        }
    }
}

/**
 * Line-oriented parser for the composition screen. Pure and testable without UI; line numbers are
 * 1-based and errors stay attached to the line that produced them.
 */
data class ParsedLine(
    val line: Int,
    val raw: String,
    val normalized: String?,
    val note: String? = null,
    val error: String? = null,
    val ownerList: String? = null,
)

data class ListParseResult(
    val lines: List<ParsedLine>,
    val parsed: Int,
    val added: Int,
    val duplicates: Int,
    val owners: Int,
    val errors: Int,
) {
    fun summary(): String {
        val parts = mutableListOf("Разобрано $parsed")
        if (added > 0) parts += "добавятся $added"
        lines.filter { it.ownerList != null }.groupingBy { it.ownerList!! }.eachCount()
            .toSortedMap().forEach { (name, count) -> parts += "у «$name» $count" }
        if (duplicates > 0) parts += "повторов $duplicates"
        if (errors > 0) parts += "ошибок $errors"
        return parts.joinToString(" · ")
    }
}

internal object ListInput {
    fun parse(
        tab: RouteTab,
        text: String,
        existing: List<String> = emptyList(),
        owners: Map<String, String> = emptyMap(),
    ): ListParseResult {
        val seen = existing.mapNotNull { key(tab, it) }.toMutableSet()
        val lines = mutableListOf<ParsedLine>()
        var parsed = 0
        var added = 0
        var duplicates = 0
        var ownerCount = 0
        var errorCount = 0
        for ((index, rawLine) in text.split('\n').withIndex()) {
            for (part in rawLine.split(';', ',')) {
                val raw = part.trim()
                if (raw.isEmpty()) continue
                val line = index + 1
                val outcome = when (tab) {
                    RouteTab.APPS -> application(raw)
                    RouteTab.IP -> address(raw)
                    RouteTab.DOMAINS -> domain(raw)
                }
                if (outcome.error != null) {
                    errorCount++
                    lines += ParsedLine(line, raw, null, outcome.note, outcome.error)
                    continue
                }
                val normalized = checkNotNull(outcome.value)
                parsed++
                val key = key(tab, normalized)
                val duplicate = key != null && !seen.add(key)
                if (duplicate) duplicates++
                val owner = if (duplicate) null else key?.let { owners[it] }
                if (owner != null) ownerCount++
                if (!duplicate) added++
                lines += ParsedLine(line, raw, normalized, outcome.note, null, owner)
            }
        }
        return ListParseResult(lines, parsed, added, duplicates, ownerCount, errorCount)
    }

    /** Normalized key used for exact equality inside one list. IPv4 is keyed by its interval. */
    fun key(tab: RouteTab, value: String): String? = when (tab) {
        RouteTab.APPS -> androidPackage(value.trim())
        RouteTab.IP -> if (':' in value) Ipv6Text.normalize(value)
            else runCatching { ruleKey(RouteTab.IP, value) }.getOrNull()
        RouteTab.DOMAINS -> runCatching { DomainNames.pattern(value) }.getOrNull()
    }

    private class Outcome(val value: String?, val note: String? = null, val error: String? = null)

    private fun application(raw: String): Outcome {
        if (raw.endsWith(".exe", ignoreCase = true)) {
            return Outcome(null, error = "Файлы EXE относятся к Windows. Введите имя пакета Android.")
        }
        return androidPackage(raw)?.let { Outcome(it) } ?: Outcome(null, error = "Недопустимое имя пакета Android: $raw")
    }

    private fun address(raw: String): Outcome {
        if (':' in raw) {
            val value = Ipv6Text.normalize(raw) ?: return Outcome(null, error = "неверный формат IPv6")
            return Outcome(value, note = "IPv6 — сохраняется, но не маршрутизируется")
        }
        val text = raw.replace('–', '-').replace('—', '-')
        return try {
            val value = Ipv4Interval.normalize(text)
            val note = if (value != raw) "канонический вид: $value" else null
            Outcome(value, note)
        } catch (ex: IllegalArgumentException) {
            if (ex.message?.contains("excluded", ignoreCase = true) == true) {
                Outcome(null, error = "исключённый диапазон: локальные и служебные сети не идут через VPN")
            } else Outcome(null, error = "неверный адрес или диапазон")
        }
    }

    private fun domain(raw: String): Outcome {
        var value = raw
        var fromLink = false
        if ("://" in value) {
            fromLink = true
            value = runCatching { java.net.URI(value).host }.getOrNull()
                ?: return Outcome(null, error = "неверный формат ссылки")
        }
        if (value.any { it.isWhitespace() || it.isISOControl() }) return Outcome(null, error = "пробел внутри домена")
        val notes = mutableListOf<String>()
        if (fromLink) notes += "из ссылки взят домен"
        if (value.endsWith('.')) {
            value = value.dropLast(1)
            notes += "убрана точка в конце"
        }
        val wildcard = value.startsWith("*.")
        val host = if (wildcard) value.substring(2) else value
        if (host.isEmpty()) return Outcome(null, error = "неверный формат домена")
        val ascii = try {
            IDN.toASCII(host, IDN.USE_STD3_ASCII_RULES)
        } catch (_: IllegalArgumentException) {
            return Outcome(null, error = "неверный формат домена")
        }
        val lowered = ascii.lowercase(Locale.ROOT)
        if (lowered != host) notes += if (ascii != host) "IDN в латиницу" else "строчные буквы"
        val labels = lowered.split('.')
        if (labels.size < 2) return Outcome(null, error = "нужно минимум две части: имя.зона")
        if (lowered.length > 253 || labels.any { it.isEmpty() || it.length > 63 }) {
            return Outcome(null, error = "неверный формат домена")
        }
        val canonical = if (wildcard) "*.$lowered" else lowered
        val pattern = runCatching { DomainNames.pattern(canonical) }.getOrNull()
            ?: return Outcome(null, error = "неверный формат домена")
        return Outcome(pattern, notes.takeIf { it.isNotEmpty() }?.joinToString(" · "))
    }
}
