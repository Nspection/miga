package org.miga.android

internal const val ALL_LISTS = "all"
internal const val ASSIGNED_LISTS = "assigned"
internal const val FREE_LISTS = "free"

internal data class RoutingRow(val list: RuleList, val server: ServerProfile?, val active: Boolean, val manual: Boolean = false) {
    val key get() = list.id + "/" + server?.id
    val disabled get() = server != null && !active

    fun matches(filter: String, search: String): Boolean {
        val included = when (filter) {
            ALL_LISTS -> true
            ASSIGNED_LISTS -> server != null
            FREE_LISTS -> server == null
            else -> filter == server?.id
        }
        fun String.matchesQuery() = contains(search, ignoreCase = true)
        return included && (search.isBlank() || list.name.matchesQuery() ||
            list.apps.any { it.matchesQuery() } ||
            list.domains.any { it.matchesQuery() } || list.ips.any { it.matchesQuery() })
    }
}

internal fun SavedSettings.routingRows(): List<RoutingRow> = buildList {
    val byId = profiles.associateBy { it.id }
    val named = library.lists.associateBy { it.id }
    val assigned = mutableSetOf<String>()
    val disabledEmpty = mutableListOf<RoutingRow>()
    for (server in routeProfiles) {
        val active = library.mode != RoutesMode.LISTS && (library.mode != null || server.id !in library.muted)
        val row = RoutingRow(manual(server), server, active, manual = true)
        if (row.disabled && row.list.count == 0) disabledEmpty.add(row) else add(row)
    }
    for ((id, links) in library.assignments) {
        for ((listId, active) in links) {
            add(RoutingRow(named.getValue(listId), byId.getValue(id), active))
            assigned.add(listId)
        }
    }
    library.lists.filterNot { it.id in assigned }.forEach { add(RoutingRow(it, null, false)) }
    addAll(disabledEmpty)
}

internal fun RuleLibrary.reassign(row: RoutingRow, target: ServerProfile?, profiles: List<ServerProfile>): RuleLibrary {
    require(!row.manual && row.list in lists)
    val id = row.list.id
    val old = row.server
    if (old?.id == target?.id) return this
    val cleared = if (old == null) this else assign(old.id, id, null)
    if (target == null) return cleared
    require(!target.hiddenFromRoutes && target in profiles && id !in assignments[target.id].orEmpty())
    if (old != null && !row.active) return cleared.assign(target.id, id, false)
    return cleared.activate(target.id, setOf(id), cleared.transfersTo(target, profiles, setOf(id)))
}

internal fun CatalogItem.selectable(before: RuleList?) = before == null || version > before.version

internal fun RuleLibrary.selectableIds(source: String, rows: List<CatalogItem>): Set<Long> =
    rows.filter { it.selectable(localCopy(source, it.id)) }.mapTo(mutableSetOf()) { it.id }

internal fun Set<Long>.togglePage(ids: Set<Long>, checked: Boolean) = if (checked) this + ids else this - ids

internal data class CatalogChange(val item: CatalogItem, val before: RuleList?, val after: RuleList) {
    val diff by lazy { ruleDiff(before, after) }
}

internal fun ruleDiff(before: RuleList?, after: RuleList): List<String> {
    fun RuleList.values() = (apps.map { "Приложение · $it" } + domains.map { "Домен · $it" } +
        ips.map { "IP · $it" }).toSet()
    val old = before?.values().orEmpty()
    val next = after.values()
    return (next - old).map { "+ $it" } + (old - next).map { "− $it" }
}

internal data class CatalogBatch(val original: RuleLibrary, val updated: RuleLibrary, val changes: List<CatalogChange>) {
    fun applyTo(current: RuleLibrary): RuleLibrary {
        require(current == original) { "Списки изменились. Повторите просмотр." }
        return updated
    }
}

internal suspend fun SavedSettings.prepareCatalog(source: String, ids: Set<Long>, singleUpdate: Boolean,
    load: suspend (Long) -> CatalogItem): CatalogBatch {
    require(ids.isNotEmpty() && ids.size <= 1000) { "Выберите от 1 до 1000 списков" }
    require(!singleUpdate || ids.size == 1)
    val names = library.lists.mapTo(mutableSetOf()) { it.name.lowercase() }
    var count = library.lists.sumOf { it.count } + library.dormantIpv6.values.sumOf { it.size }
    var incoming = 0
    val changes = ids.map { id ->
        val item = load(id)
        val list = requireNotNull(item.list) { "Список недоступен" }.normalized()
        require(item.id == id && list.remoteId == id && list.source == source && list.version == item.version)
        val before = library.localCopy(source, id)
        require(!singleUpdate || before != null)
        require(item.selectable(before) || singleUpdate && item.version == before?.version) {
            "Нет новой версии «${list.name}». Обновите результаты поиска."
        }
        if (before == null) {
            require(names.add(list.name.lowercase())) { "Название «${list.name}» уже занято" }
            require(names.size <= 1000) { "В библиотеке больше 1000 списков" }
        }
        incoming += list.count
        require(incoming <= 10000) { "В пакете больше 10 000 правил" }
        count += list.count - (before?.count ?: 0)
        val after = if (before == null) list else list.copy(id = before.id, source = before.source, name = before.name)
        CatalogChange(item, before, after)
    }
    require(count <= 10000) { "В библиотеке больше 10 000 правил" }
    val replacements = changes.associate { it.after.id to it.after }
    val updated = library.copy(lists = library.lists.map { replacements[it.id] ?: it } +
        changes.filter { it.before == null }.map { it.after })
    updated.validate(this)
    return CatalogBatch(library, updated, changes)
}

internal fun SavedSettings.newRouteConflicts(next: RuleLibrary, current: RoutePlan = RoutePlan(this)): List<String> =
    RoutePlan(copy(library = next)).conflicts - current.conflicts.toSet()
