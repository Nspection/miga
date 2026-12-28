package org.miga.android

import org.miga.core.Ipv4Interval
import org.miga.core.DomainRule
import org.miga.core.DomainRuleSet
import java.math.BigInteger
import java.security.MessageDigest
import java.util.Base64

data class RouteDecision(val signature: String, val destination: String?, val previous: String? = null, val stale: Boolean = false)

internal data class RouteOrigin(val server: String, val list: RuleList, val value: String) {
    val description get() = when {
        list.id == server -> "Обычные правила"
        list.source.isNotEmpty() -> "Каталог · ${list.name} · №${list.remoteId} · v${list.version}"
        else -> "Локальный список · ${list.name}"
    }
}

internal data class RouteSection(
    val key: String, val tab: RouteTab, val value: String, val sources: List<RouteOrigin>,
    val candidates: Set<String>, val signature: String, val selected: String?, val previous: String?,
    val stale: Boolean
) {
    fun decision(server: String?): RouteDecision {
        require(server == null || server in candidates) { "Состав серверов изменился. Повторите выбор." }
        return RouteDecision(signature, server, previous)
    }
}

private const val MAX_IP_ORIGINS = 200_000L

private fun fingerprint(values: List<String>): String {
    val digest = MessageDigest.getInstance("SHA-256")
    values.forEach { value ->
        digest.update(value.length.toString().toByteArray())
        digest.update(0.toByte())
        digest.update(value.toByteArray())
    }
    return Base64.getEncoder().encodeToString(digest.digest())
}

private fun masksFor(pattern: String): Sequence<String> = sequence {
    var suffix = pattern.removePrefix("*.")
    while ('.' in suffix) {
        val mask = "*.$suffix"
        if (mask != pattern) yield(mask)
        suffix = suffix.substringAfter('.')
    }
}

/** Compile source rules into non-overlapping public IPv4/IPv6 ranges and explicit DNS policy boundaries. */
internal class RoutePlan(saved: SavedSettings, packageUids: Map<String, Int> = emptyMap()) {
    val sections = mutableListOf<RouteSection>()
    val conflicts = mutableListOf<String>()
    val apps = mutableMapOf<String, String>()
    val ips = mutableListOf<SavedIpv4Rule>()
    val domains = mutableListOf<SavedDomainRule>()
    val modePrefix = "${saved.library.mode?.name ?: "COMBINED"}/"

    fun noRouteAfterConflicts(directAvailable: Boolean) = conflicts.isNotEmpty() && apps.isEmpty() &&
        (!directAvailable || ips.isEmpty() && domains.none { it.profileId.isNotEmpty() })

    // Denials are compiled boundaries only. Never export them as a server assignment.
    private val deniedApps = mutableSetOf<String>()
    private val deniedIps = mutableListOf<SavedIpv4Rule>()
    private val deniedDomains = mutableListOf<SavedDomainRule>()
    fun captureApps() = if (deniedApps.isEmpty()) apps else apps + deniedApps.associateWith { "" }
    fun captureIps() = if (deniedIps.isEmpty()) ips else ips + deniedIps
    val needsMixedCapture get() = deniedIps.isNotEmpty() || deniedDomains.isNotEmpty()
    fun dnsRules() = (domains + deniedDomains).map { DomainRule(it.id, it.profileId, it.pattern, partitioned = true) }

    private val dnsIndex by lazy { DomainRuleSet(dnsRules()) }
    private val ipIndex by lazy { ips.map { Ipv4Interval.parse(it.expression) to it.profileId } }

    /** Read only the two adjacent lookups from this snapshot. No DNS queries or re-compilation. */
    fun neighbors(row: RouteSection): List<Pair<String, String>> = when (row.tab) {
        RouteTab.IP -> {
            val ip = Ipv4Interval.parse(row.value)
            listOf(ip.first - BigInteger.ONE, ip.last + BigInteger.ONE).mapNotNull { address ->
                val index = ipIndex.binarySearch { (range, _) ->
                    when {
                        address < range.first -> 1
                        address > range.last -> -1
                        else -> 0
                    }
                }
                ipIndex.getOrNull(index)?.let {
                    Ipv4Interval.canonical(Ipv4Interval(address, address)) to it.second
                }
            }
        }
        RouteTab.DOMAINS -> {
            masksFor(row.value).firstOrNull { mask -> row.sources.any { it.value == mask } }?.let { mask ->
                val suffix = mask.removePrefix("*.")
                val example = (if (row.value == "mail.$suffix") "www." else "mail.") + suffix
                if (example.length > 253) null else dnsIndex.profileFor(example)?.let { listOf(example to it) }
            }.orEmpty()
        }
        RouteTab.APPS -> emptyList()
    }

    var diagnostic: String? = null
        private set

    init { compile(saved, packageUids) }

    private fun compile(saved: SavedSettings, packageUids: Map<String, Int>) {
        val names = serverLabels(saved.profiles)
        val profiles = saved.profiles.associateBy { it.id }
        val manualDomains = saved.domainRules.associateBy { it.profileId to it.pattern }
        val manualIps = saved.ipv4Rules.associateBy { it.profileId to Ipv4Interval.parse(it.expression) }
        val packages = sortedMapOf<String, MutableList<RouteOrigin>>()
        val patterns = sortedMapOf<String, MutableList<RouteOrigin>>()
        val points = sortedMapOf<BigInteger, MutableList<Pair<RouteOrigin, Boolean>>>()
        saved.routeProfiles.forEach { profile ->
            saved.activeLists(profile).forEach { list ->
                fun origin(value: String) = RouteOrigin(profile.id, list, value)
                list.apps.forEach { app ->
                    val key = packageUids[app]?.let { "UID $it" } ?: app
                    packages.getOrPut(key) { mutableListOf() }.add(origin(app))
                }
                list.domains.forEach { patterns.getOrPut(it) { mutableListOf() }.add(origin(it)) }
                list.ips.forEach {
                    val ip = Ipv4Interval.parse(it)
                    val source = origin(it)
                    points.getOrPut(ip.first) { mutableListOf() }.add(source to true)
                    points.getOrPut(ip.last + BigInteger.ONE) { mutableListOf() }.add(source to false)
                }
            }
        }
        // A staircase of N nested ranges can expand to O(N²) origin references even for
        // only 2N endpoints. Count before copying, ordering or hashing any disputed set.
        val counts = mutableMapOf<String, Int>()
        fun adjust(source: RouteOrigin, add: Boolean) {
            val n = counts.getOrDefault(source.server, 0) + if (add) 1 else -1
            if (n == 0) counts.remove(source.server) else counts[source.server] = n
        }
        var depth = 0
        var references = 0L
        for (changes in points.values) {
            if (counts.size > 1) references += depth
            if (references > MAX_IP_ORIGINS) {
                diagnostic = "Слишком много вложенных пересечений IP. Сократите перекрывающиеся диапазоны или отключите часть списков. Прежние настройки сохранены."
                conflicts.add(checkNotNull(diagnostic))
                return
            }
            for ((source, add) in changes) {
                adjust(source, add)
                depth += if (add) 1 else -1
            }
        }
        val order = compareBy<RouteOrigin>({ it.server }, { it.list.id }, { it.value })
        fun resolve(tab: RouteTab, value: String, sources: Collection<RouteOrigin>, excluded: List<String> = emptyList()): String? {
            val owners = sources.mapTo(sortedSetOf()) { it.server }
            if (owners.size == 1) return owners.single()
            val scope = if (tab == RouteTab.APPS) fingerprint(listOf(value)) else value
            val key = "$modePrefix$tab/$scope"
            val ordered = if (tab == RouteTab.IP) sources.toList() else sources.sortedWith(order)
            val signature = fingerprint(buildList {
                add(key)
                ordered.forEach {
                    add(it.server)
                    val profile = profiles.getValue(it.server)
                    add(profile.secretRef)
                    add(profile.requiresInvitation.toString())
                    if (tab == RouteTab.APPS) add(packageUids[it.value]?.toString().orEmpty())
                    add(it.list.id)
                    add(it.list.source)
                    add(it.list.remoteId.toString())
                    add(it.value)
                }
                addAll(excluded)
            })
            val candidates = owners.filterTo(sortedSetOf()) { !profiles.getValue(it).requiresInvitation }
            val stored = saved.library.decisions[key]
            val valid = stored?.takeIf { it.signature == signature }
            val selected = valid?.destination?.takeIf { it in candidates }
            val previous = valid?.previous?.takeIf { it in candidates }
            sections += RouteSection(key, tab, value, ordered, candidates, signature, selected, previous,
                stored?.stale == true || stored?.destination != null && selected == null)
            if (selected == null) conflicts.add(value + " · " + owners.joinToString { names.getValue(it) })
            return selected ?: previous
        }
        packages.forEach { (key, sources) ->
            val appsInGroup = sources.map { it.value }.distinct().sorted()
            val label = if (appsInGroup.size == 1) appsInGroup.single() else "$key · " + appsInGroup.joinToString()
            val owner = resolve(RouteTab.APPS, label, sources)
            if (owner == null) deniedApps.addAll(appsInGroup) else appsInGroup.forEach { apps[it] = owner }
        }
        val exclusions = mutableMapOf<String, MutableList<String>>()
        patterns.keys.forEach { name ->
            masksFor(name).firstOrNull { it in patterns }?.let {
                exclusions.getOrPut(it) { mutableListOf() }.add(name)
            }
        }
        patterns.forEach { (name, rows) ->
            val sources = rows + masksFor(name).flatMap { patterns[it].orEmpty() }
            val owner = resolve(RouteTab.DOMAINS, name, sources, exclusions[name].orEmpty())
            if (owner == null) deniedDomains.add(SavedDomainRule("deny-domain-" + deniedDomains.size, "", name))
            else
                domains.add(manualDomains[owner to name] ?: SavedDomainRule("domain-" + domains.size, owner, name))
        }
        // Maintain canonical order across boundaries. Same-owner coverage needs only
        // the counted owner, regardless of the depth of its overlapping sources.
        val current = sortedSetOf(order)
        var start = BigInteger.ZERO
        points.forEach { (point, changes) ->
            if (current.isNotEmpty()) {
                val interval = Ipv4Interval(start, point - BigInteger.ONE)
                val range = Ipv4Interval.canonical(interval)
                val target = if (counts.size == 1) counts.keys.first() else resolve(RouteTab.IP, range, current)
                if (target == null) deniedIps.add(SavedIpv4Rule("deny-ip-" + deniedIps.size, "", range))
                else target.let { owner ->
                    ips.add(manualIps[owner to interval] ?: SavedIpv4Rule("ip-" + ips.size, owner, range))
                }
            }
            changes.forEach { (source, add) ->
                adjust(source, add)
                if (add) current.add(source) else current.remove(source)
            }
            start = point
        }
    }
}

/** A fallback is never inferred from source order. Only carry forward a covering route with unchanged access. */
internal fun SavedSettings.withPreviousRoutes(baseline: SavedSettings, uids: Map<String, Int> = emptyMap()): SavedSettings {
    val plan = RoutePlan(this, uids)
    plan.diagnostic?.let { throw IllegalArgumentException(it) }
    val decisions = library.decisions.filterKeys { !it.startsWith(plan.modePrefix) }.toMutableMap()
    if (plan.sections.isNotEmpty()) {
        val old = RoutePlan(baseline.copy(library = baseline.library.copy(mode = library.mode)), uids)
        val oldDomains by lazy { DomainRuleSet(old.dnsRules()) }
        val oldMasks by lazy { old.dnsRules().associate { it.pattern to it.profileId } }
        val mergedDomainOwners by lazy {
            val currentPatterns = plan.dnsRules().mapTo(mutableSetOf()) { it.pattern }
            val owners = mutableMapOf<String, MutableSet<String>>()
            for ((pattern, owner) in oldMasks) {
                if (pattern in currentPatterns) continue
                val parent = masksFor(pattern).firstOrNull { it in currentPatterns } ?: continue
                owners.getOrPut(parent) { mutableSetOf() }.add(owner)
            }
            owners
        }
        val oldRanges by lazy {
            java.util.TreeMap<BigInteger, Pair<BigInteger, String>>().apply {
                old.ips.forEach {
                    val ip = Ipv4Interval.parse(it.expression)
                    put(ip.first, ip.last to it.profileId)
                }
            }
        }
        val access = baseline.enabledVpnProfiles.associateBy { it.id }
        val unchanged = enabledVpnProfiles.filter { access[it.id]?.secretRef == it.secretRef }.map { it.id }.toSet()
        for (section in plan.sections) {
            val stored = library.decisions[section.key]
            var stale = section.stale
            val previous = if (stored?.signature == section.signature) section.previous else when (section.tab) {
                RouteTab.APPS -> section.sources.map { old.apps[it.value] }.distinct().singleOrNull()
                RouteTab.DOMAINS -> if (section.value.startsWith("*.")) {
                    val coveringOwner = (sequenceOf(section.value) + masksFor(section.value))
                        .mapNotNull { oldMasks[it] }.firstOrNull()
                    // Removed child boundaries now share the wildcard's decision. A
                    // different prior owner (including a denial) requires a new choice.
                    if (mergedDomainOwners[section.value]?.any { it != coveringOwner } == true) stale = true
                    coveringOwner.takeUnless { stale }
                } else oldDomains.profileFor(section.value)
                RouteTab.IP -> {
                    val ip = Ipv4Interval.parse(section.value)
                    oldRanges.floorEntry(ip.first)?.value?.takeIf { it.first >= ip.last }?.second
                }
            }?.takeIf { it in unchanged && it in section.candidates }
            if (section.selected != null || previous != null || stale)
                decisions[section.key] = RouteDecision(section.signature, section.selected, previous, stale)
        }
    }
    return copy(library = library.copy(decisions = decisions))
}
