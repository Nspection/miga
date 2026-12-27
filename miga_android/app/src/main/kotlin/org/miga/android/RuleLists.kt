package org.miga.android

import org.miga.core.DomainNames
import org.miga.core.Ipv4Interval
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.URI
import java.util.UUID

data class RuleList(
    val id: String = UUID.randomUUID().toString(),
    val name: String = "",
    val apps: List<String> = emptyList(),
    val domains: List<String> = emptyList(),
    val ips: List<String> = emptyList(),
    val source: String = "",
    val remoteId: Long = 0,
    val version: Long = 0
) {
    val count get() = apps.size + domains.size + ips.size

    fun normalized(): RuleList {
        require(name.isNotBlank() && name.length <= 100) { "Укажите название списка" }
        require(apps.all { it.matches(packageName) && it.length <= 255 }) { "Проверьте имена пакетов Android" }
        require(source.isEmpty() || validSource(source) && remoteId > 0 && version > 0) { "Некорректный источник" }
        return copy(name = name.trim(), apps = apps.distinct(), domains = domains.map(DomainNames::pattern).distinct(),
            ips = ips.map(Ipv4Interval::normalize).distinct()).also {
            require(maxOf(it.apps.size, it.domains.size, it.ips.size) <= 1000) { "Допустимо до 1000 правил в категории" }
        }
    }

    fun overlap(other: RuleList): String? {
        val packages = other.apps.toSet()
        apps.firstOrNull { it in packages }?.let { return it }
        domains.firstOrNull { a -> other.domains.any { DomainNames.overlap(a, it) } }?.let { return it }
        val ranges = other.ips.map(Ipv4Interval::parse)
        return ips.firstOrNull { ip ->
            val interval = Ipv4Interval.parse(ip)
            ranges.any(interval::overlaps)
        }
    }

    companion object {
        private val packageName = Regex("[A-Za-z0-9_]+(\\.[A-Za-z0-9_]+)+")
        fun validSource(value: String) = runCatching {
            val uri = URI(value)
            value.length <= 1024 && uri.scheme == "https" && uri.host != null && uri.userInfo == null &&
                uri.query == null && uri.fragment == null && uri.port in -1..65535 && uri.port != 0 &&
                uri.normalize().rawPath == uri.rawPath && uri.path.split('/').none { it == "." || it == ".." }
        }.getOrDefault(false)
    }
}

data class RuleLibrary(
    val lists: List<RuleList> = emptyList(),
    val assignments: Map<String, Map<String, Boolean>> = emptyMap(),
    val muted: Set<String> = emptySet(),
    // null means the author's combined manual + named list mode.
    val mode: RoutesMode? = null,
    val seeded: Boolean = false,
    val dormantIpv6: Map<String, List<String>> = emptyMap(),
    val unboundEnabled: Set<String> = emptySet(),
    val decisions: Map<String, RouteDecision> = emptyMap()
) {
    fun localCopy(source: String, remoteId: Long): RuleList? {
        if (remoteId <= 0 || source.isEmpty()) return null
        val catalog = URI(source).normalize()
        fun URI.portOrDefault() = if (port < 0) 443 else port
        return lists.firstOrNull { list ->
            if (list.remoteId != remoteId || list.source.isEmpty()) return@firstOrNull false
            val saved = URI(list.source).normalize()
            saved.host.equals(catalog.host, ignoreCase = true) && saved.portOrDefault() == catalog.portOrDefault() &&
                saved.rawPath.trimEnd('/') == catalog.rawPath.trimEnd('/')
        }
    }

    fun store(list: RuleList): RuleLibrary {
        if (lists.any { it.id == list.id })
            return copy(lists = lists.map { if (it.id == list.id) list else it })
        require(localCopy(list.source, list.remoteId) == null) { "Этот список уже добавлен." }
        return copy(lists = lists + list)
    }

    fun without(id: String) = copy(assignments = assignments - id, muted = muted - id)

    fun assign(server: String, list: String, active: Boolean?): RuleLibrary {
        val entries = assignments[server].orEmpty().toMutableMap()
        if (active == null) entries.remove(list) else entries[list] = active
        return copy(assignments = if (entries.isEmpty()) assignments - server else assignments + (server to entries))
    }

    fun availableFor(server: String) = lists.filterNot { it.id in assignments[server].orEmpty() }

    fun transfersTo(target: ServerProfile, profiles: List<ServerProfile>, selected: Set<String>): Map<String, ServerProfile> {
        if (!target.enabled) return emptyMap()
        return buildMap {
            for (profile in profiles) {
                if (!profile.enabled || profile.id == target.id) continue
                assignments[profile.id]?.forEach { (id, active) ->
                    if (active && id in selected) put(id, profile)
                }
            }
        }
    }

    fun activate(server: String, selected: Set<String>, transfers: Map<String, ServerProfile>): RuleLibrary {
        val next = assignments.toMutableMap()
        for ((id, previous) in transfers) {
            if (id in selected && assignments[previous.id]?.get(id) == true) {
                next[previous.id] = next.getValue(previous.id) + (id to false)
            }
        }
        next[server] = assignments[server].orEmpty() + selected.associateWith { true }
        return copy(assignments = next)
    }

    fun remove(id: String) = assignments.keys.fold(copy(lists = lists.filterNot { it.id == id }, dormantIpv6 = dormantIpv6 - id, unboundEnabled = unboundEnabled - id)) { lib, server ->
        lib.assign(server, id, null)
    }

    fun validate(settings: SavedSettings) {
        val ids = lists.map { it.id }.toSet()
        require(ids.size == lists.size && ids.size <= 1000 && ids.containsAll(dormantIpv6.keys + unboundEnabled))
        require(settings.profiles.none { it.id in ids }) { "ID списка совпадает с ID сервера" }
        require(mode != null || (!seeded && dormantIpv6.isEmpty() && unboundEnabled.isEmpty()))
        require(dormantIpv6.values.all { it.size <= 1000 }) { "Допустимо до 1000 IPv6 в категории" }
        require(lists.all { UUID.fromString(it.id).toString() == it.id && it.normalized() == it })
        require(lists.map { it.name.lowercase() }.distinct().size == lists.size) { "Такое название уже занято" }
        val profiles = settings.profiles.associateBy { it.id }
        require(profiles.keys.containsAll(muted) && profiles.keys.containsAll(assignments.keys))
        val owners = mutableSetOf<String>()
        assignments.forEach { (server, refs) ->
            require(ids.containsAll(refs.keys))
            if (profiles.getValue(server).enabled) refs.forEach { (id, active) ->
                require(!active || owners.add(id)) { "Список уже активен на другом сервере. Отключите его в маршрутах." }
            }
        }
    }

    fun write(out: DataOutputStream) {
        fun strings(items: Collection<String>) { out.writeInt(items.size); items.forEach(out::writeUTF) }
        out.writeInt(lists.size)
        lists.forEach {
            out.writeUTF(it.id); out.writeUTF(it.name)
            strings(it.apps); strings(it.domains); strings(it.ips)
            out.writeUTF(it.source); out.writeLong(it.remoteId); out.writeLong(it.version)
        }
        out.writeInt(assignments.size)
        assignments.forEach { (server, refs) ->
            out.writeUTF(server); out.writeInt(refs.size)
            refs.forEach { (id, active) -> out.writeUTF(id); out.writeBoolean(active) }
        }
        strings(muted)
        if (mode != null) {
            out.writeUTF("nspection/1")
            out.writeUTF(mode.name)
            out.writeBoolean(seeded)
            strings(unboundEnabled)
            out.writeInt(dormantIpv6.size)
            dormantIpv6.forEach { (id, values) -> out.writeUTF(id); strings(values) }
        }
        if (decisions.isNotEmpty()) {
            out.writeUTF("route-decisions/1")
            out.writeInt(decisions.size)
            for ((key, row) in decisions.toSortedMap()) {
                out.writeUTF(key)
                out.writeUTF(row.signature)
                out.writeUTF(row.destination.orEmpty())
                out.writeUTF(row.previous.orEmpty())
                out.writeBoolean(row.stale)
            }
        }
    }

    companion object {
        fun read(input: DataInputStream): RuleLibrary {
            fun count() = input.readInt().also { require(it in 0..1000) }
            fun strings() = List(count()) { input.readUTF() }
            val lists = List(count()) {
                RuleList(input.readUTF(), input.readUTF(), strings(), strings(), strings(),
                    input.readUTF(), input.readLong(), input.readLong())
            }
            val refs = mutableMapOf<String, Map<String, Boolean>>()
            repeat(count()) {
                val server = input.readUTF()
                val map = mutableMapOf<String, Boolean>()
                repeat(count()) { require(map.put(input.readUTF(), input.readBoolean()) == null) }
                require(refs.put(server, map) == null)
            }
            val library = RuleLibrary(lists, refs, strings().toSet())
            if (input.available() == 0) return library
            var result = library
            var extension = input.readUTF()
            if (extension == "nspection/1") {
                val mode = RoutesMode.valueOf(input.readUTF())
                val seeded = input.readBoolean()
                val unbound = strings().toSet()
                val dormant = mutableMapOf<String, List<String>>()
                repeat(count()) { require(dormant.put(input.readUTF(), strings()) == null) }
                result = library.copy(mode = mode, seeded = seeded, unboundEnabled = unbound, dormantIpv6 = dormant)
                if (input.available() == 0) return result
                extension = input.readUTF()
            }
            require(extension == "route-decisions/1")
            val decisions = mutableMapOf<String, RouteDecision>()
            repeat(input.readInt().also { require(it in 1..input.available() / 8) }) {
                val key = input.readUTF()
                val row = RouteDecision(input.readUTF(), input.readUTF().ifEmpty { null }, input.readUTF().ifEmpty { null }, input.readBoolean())
                require(decisions.put(key, row) == null)
            }
            return result.copy(decisions = decisions)
        }
    }
}

internal fun SavedSettings.manual(server: ServerProfile) = RuleList(server.id, "Ручной список · " + server.name,
    assignments.filterValues { it == server.id }.keys.toList(), domainRules.filter { it.profileId == server.id }.map { it.pattern },
    ipv4Rules.filter { it.profileId == server.id }.map { it.expression })

internal fun SavedSettings.activeLists(profile: ServerProfile): List<RuleList> {
    if (!profile.enabled || profile.hiddenFromRoutes) return emptyList()
    when (library.mode) {
        RoutesMode.ORDINARY -> return listOf(manual(profile))
        RoutesMode.LISTS -> return library.lists.filter { library.assignments[profile.id]?.get(it.id) == true }
        null -> Unit
    }
    val links = library.assignments[profile.id].orEmpty()
    return listOfNotNull(manual(profile).takeUnless { profile.id in library.muted }) +
        library.lists.filter { links[it.id] == true }
}

/**
 * MIGA-11 point 9: the "с правилами" counter counts servers, not lists.
 * The denominator is every non-invitation server with at least one non-empty list assigned
 * (manual rules or a named library list, regardless of the enabled flag, mute or mode).
 * The numerator is the servers where at least one non-empty list is actually active
 * (honouring the profile enabled flag, mute, mode and assignment flags via activeLists).
 * Hidden administrative profiles count only when they carry assigned rules.
 */
internal data class RoutingCounter(val servers: Int, val active: Int)

internal fun SavedSettings.routingCounter(): RoutingCounter {
    fun assignedRules(profile: ServerProfile): Boolean {
        if (manual(profile).count > 0) return true
        val links = library.assignments[profile.id].orEmpty().keys
        return links.any { id -> library.lists.any { it.id == id && it.count > 0 } }
    }
    val considered = profiles.filterNot { it.requiresInvitation }.filter { profile ->
        !profile.hiddenFromRoutes || assignedRules(profile)
    }
    val withRules = considered.filter(::assignedRules)
    return RoutingCounter(
        servers = withRules.size,
        active = withRules.count { profile -> activeLists(profile).any { it.count > 0 } },
    )
}
