package org.miga.android

import org.miga.core.Ipv4Interval
import java.math.BigInteger.ONE
import java.util.UUID

internal data class ActivationConflict(
    val list: RuleList,
    val target: ServerProfile,
    val peers: Map<ServerProfile, List<String>>,
    val move: SavedSettings?,
    val trim: SavedSettings?,
    val preview: List<String>,
    val manual: Boolean
)

private class PeerRules(lists: List<RuleList>) {
    val packages = lists.flatMap { it.apps }.toSet()
    val domains = DomainIndex(lists.flatMap { it.domains })
    val ranges = lists.flatMap { it.ips }.map(Ipv4Interval::parse).sortedBy { it.first }

    fun overlaps(list: RuleList) = list.apps.any { it in packages } ||
        list.domains.any(domains::conflicts) || list.ips.any { ip -> ranges.any(Ipv4Interval.parse(ip)::overlaps) }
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
        val overlaps = proposed.activeLists(server).filter(current::overlaps)
        if (overlaps.isEmpty()) null else server to overlaps
    }.toMap()
    if (peers.isEmpty()) return null

    fun checked(candidate: () -> SavedSettings): SavedSettings? = try {
        candidate().requireConflictFree().also(SettingsCodec::validate)
    } catch (_: IllegalArgumentException) { null }
    catch (_: SettingsCorrupt) { null }

    val peer = peers.keys.singleOrNull()
    val move = if (manual || peer == null) null else checked {
        var moved = next
        for (id in library.assignments.keys + next.assignments.keys) {
            if (listId in library.assignments[id].orEmpty() || listId in next.assignments[id].orEmpty())
                moved = moved.assign(id, listId, if (listId in library.assignments[id].orEmpty()) false else null)
        }
        copy(library = moved.assign(peer.id, listId, true))
    }
    val rules = PeerRules(peers.values.flatten())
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
    return ActivationConflict(list, target, peers.mapValues { it.value.map(RuleList::name) }, move, trim, preview, manual)
}
