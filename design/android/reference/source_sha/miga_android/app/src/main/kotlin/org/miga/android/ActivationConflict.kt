package org.miga.android

import org.miga.core.Ipv4Interval
import java.math.BigInteger.ONE
import java.util.UUID

internal class ActivationConflict(
    val list: RuleList,
    val target: ServerProfile,
    val peers: Map<ServerProfile, List<PeerOverlap>>,
    val trim: SavedSettings?,
    val preview: List<String>,
    private val original: RuleLibrary,
    private val proposed: SavedSettings
) {
    val involved = listOf(target to list) + peers.flatMap { (server, lists) -> lists.map { server to it.list } }
    val anchors = involved.filter { (server, rule) -> server.id == rule.id }.mapTo(mutableSetOf()) { it.first.id }
    val destinations = proposed.enabledVpnProfiles.filter { anchors.isEmpty() || anchors == setOf(it.id) }

    fun moveTo(destination: String): SavedSettings {
        require(destinations.any { it.id == destination }) { "Выберите доступный сервер с учётом ручных списков" }
        val ids = involved.mapTo(mutableSetOf()) { it.second.id } - anchors
        val links = proposed.library.assignments.toMutableMap()
        // Keep every prior binding, including a source row provisionally removed by reassign().
        // A destination tried only in the dialog must not leave behind a spurious inactive link.
        for (server in proposed.profiles) {
            val current = links[server.id].orEmpty().toMutableMap()
            val previous = original.assignments[server.id].orEmpty()
            for (id in ids) when {
                server.id == destination -> current[id] = true
                id in previous -> current[id] = false
                else -> current.remove(id)
            }
            if (current.isEmpty()) links.remove(server.id) else links[server.id] = current
        }
        return proposed.copy(library = proposed.library.copy(assignments = links))
            .requireConflictFree().also(SettingsCodec::validate)
    }
}

internal class ManualConflict(val original: SavedSettings, val conflict: ActivationConflict) :
    IllegalArgumentException("Правила пересекаются с активными списками другого сервера")

internal fun SavedSettings.checkManualChange(before: SavedSettings, serverId: String): SavedSettings {
    val server = routeProfiles.find { it.id == serverId } ?: return this
    activationConflict(library, serverId, server)?.let { throw ManualConflict(before, it) }
    return requireConflictFree()
}

internal class PeerOverlap(
    val list: RuleList,
    val apps: List<String>,
    val domains: List<String>,
    val subjectDomains: List<String>,
    val ips: List<Ipv4Interval>
)

// Collapse overlapping ranges before comparing them to avoid a Cartesian product of nested rules.
private fun mergedRanges(lists: List<RuleList>): List<Ipv4Interval> {
    val merged = mutableListOf<Ipv4Interval>()
    for (range in lists.flatMap { it.ips }.map(Ipv4Interval::parse).sortedBy { it.first }) {
        val last = merged.lastOrNull()
        if (last == null || last.last < range.first) merged.add(range)
        else if (last.last < range.last) merged[merged.lastIndex] = Ipv4Interval(last.first, range.last)
    }
    return merged
}

private class PeerRules(lists: List<RuleList>) {
    val packages = lists.flatMap { it.apps }.toSet()
    val domains = DomainIndex(lists.flatMap { it.domains })
    val ranges = mergedRanges(lists)

    fun overlap(subject: RuleList, peer: RuleList): PeerOverlap? {
        val apps = peer.apps.filter { it in packages }
        val patterns = peer.domains.filter(domains::conflicts)
        val ips = mutableListOf<Ipv4Interval>()
        if (ranges.isNotEmpty() && peer.ips.isNotEmpty()) {
            val other = mergedRanges(listOf(peer))
            var i = 0
            var j = 0
            while (i < ranges.size && j < other.size) {
                val left = ranges[i]
                val right = other[j]
                if (left.overlaps(right)) ips.add(Ipv4Interval(maxOf(left.first, right.first), minOf(left.last, right.last)))
                if (left.last <= right.last) i++
                if (right.last <= left.last) j++
            }
        }
        if (apps.isEmpty() && patterns.isEmpty() && ips.isEmpty()) return null
        val subjectDomains = if (patterns.isEmpty()) emptyList() else {
            val index = DomainIndex(patterns)
            val identical = patterns.toSet()
            subject.domains.filter { it !in identical && index.conflicts(it) }
        }
        return PeerOverlap(peer, apps, patterns, subjectDomains, ips)
    }
}

private fun subtract(input: String, ranges: List<Ipv4Interval>): List<String> {
    val source = Ipv4Interval.parse(input)
    val free = mutableListOf<String>()
    var start = source.first
    for (range in ranges) {
        if (range.last < start) continue
        if (range.first > source.last) break
        if (range.first > start) free.add(Ipv4Interval.canonical(Ipv4Interval(start, range.first - ONE)))
        start = range.last + ONE
        if (start > source.last) return free
    }
    if (start == source.first) return listOf(input)
    free.add(Ipv4Interval.canonical(Ipv4Interval(start, source.last)))
    return free
}

private fun SavedSettings.withManualRules(server: ServerProfile, list: RuleList): SavedSettings {
    val retained = assignments.filter { (app, owner) -> owner != server.id || app in list.apps }
    val domains = domainRules.filter { it.profileId != server.id || it.pattern in list.domains }
    val previous = ipv4Rules.filter { it.profileId == server.id }.associateBy { it.expression }
    val ips = ipv4Rules.filterNot { it.profileId == server.id } + list.ips.distinctBy(Ipv4Interval::parse).map {
        previous[it] ?: SavedIpv4Rule(UUID.randomUUID().toString(), server.id, it)
    }
    val used = retained.values.toSet() + domains.map { it.profileId } + ips.map { it.profileId }
    return copy(assignments = retained, domainRules = domains, ipv4Rules = ips,
        dnsProfileId = dnsProfileId?.takeIf { it in used } ?: used.sorted().firstOrNull())
}

internal fun SavedSettings.requireConflictFree(): SavedSettings {
    val errors = RoutePlan(this).conflicts
    require(errors.isEmpty()) { "Конфликт активных маршрутов. Изменения не внесены. " + errors.take(3).joinToString() }
    return this
}

// Build both alternatives from the same snapshot. No edits are published until the chosen result is confirmed.
internal fun SavedSettings.activationConflict(next: RuleLibrary, listId: String, target: ServerProfile): ActivationConflict? {
    val proposed = copy(library = next)
    val list = proposed.activeLists(target).singleOrNull { it.id == listId } ?: return null
    val manual = listId == target.id
    val current = PeerRules(listOf(list))
    val peers = proposed.routeProfiles.filter { it.id != target.id && it.enabled }.mapNotNull { server ->
        val overlaps = proposed.activeLists(server).mapNotNull { current.overlap(list, it) }
        if (overlaps.isEmpty()) null else server to overlaps
    }.toMap()
    if (peers.isEmpty()) return null

    fun checked(candidate: () -> SavedSettings): SavedSettings? = try {
        candidate().requireConflictFree().also(SettingsCodec::validate)
    } catch (_: IllegalArgumentException) { null }
    catch (_: SettingsCorrupt) { null }

    val rules = PeerRules(peers.values.flatten().map { it.list })
    val preview = mutableListOf<String>()
    val trim = checked {
        val apps = list.apps.filterNot { it in rules.packages }
        val domains = list.domains.filterNot(rules.domains::conflicts)
        (list.apps - apps.toSet()).forEach { preview.add("− Приложение · $it") }
        (list.domains - domains.toSet()).forEach {
            preview.add("− Домен · $it" + if (it.startsWith("*.")) " (весь шаблон со всеми поддоменами)" else "")
        }
        val ips = mutableSetOf<String>()
        list.ips.forEach { ip ->
            val remaining = subtract(ip, rules.ranges)
            if (remaining.singleOrNull() != ip) {
                preview.add("− IP · $ip")
                remaining.forEach { preview.add("+ IP · $it") }
            }
            ips.addAll(remaining)
            require(ips.size <= 1000)
        }
        val trimmed = list.copy(apps = apps, domains = domains, ips = ips.toList())
        if (manual) proposed.withManualRules(target, trimmed)
        else proposed.copy(library = next.store(trimmed))
    }
    return ActivationConflict(list, target, peers, trim, preview, library, proposed)
}
