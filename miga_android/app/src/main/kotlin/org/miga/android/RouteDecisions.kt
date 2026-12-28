package org.miga.android

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

@Composable
private fun RoutePrimaryButton(onClick: () -> Unit, enabled: Boolean, modifier: Modifier = Modifier,
                               compact: Boolean = false, content: @Composable RowScope.() -> Unit) {
    VpsButton(onClick, enabled = enabled, modifier = modifier, primary = enabled, compact = compact, content = content)
}

internal enum class UnassignedRoute(val label: String) {
    PREVIOUS("Сохранится прежний маршрут"),
    BLOCKED("Заблокирован до назначения сервера"),
    RESET("Будет заблокирован")
}

// The editor can already contain the new decision when updating the VPN or saving fails.
internal class AppliedDecisions(
    private val committed: RuleLibrary,
    private val live: RuleLibrary?
) {
    private fun RuleLibrary.choice(row: RouteSection): String? {
        // Inactive modes retain their decisions for the next switch.
        if (!row.key.startsWith("${mode?.name ?: "COMBINED"}/")) return null
        return decisions[row.key]?.takeIf { it.signature == row.signature }?.destination?.takeIf { it in row.candidates }
    }

    fun current(row: RouteSection) = committed.choice(row)?.takeIf { live == null || live.choice(row) == it }
    fun pending(row: RouteSection) = row.selected != committed.choice(row) ||
        (live != null && row.selected != live.choice(row))
    fun unresolved(rows: List<RouteSection>) = rows.count { current(it) == null }
}

internal class RouteDraft {
    private var revision: Map<String, String> = emptyMap()
    private val history = ArrayDeque<Map<String, RouteDecision>>()
    var edits by mutableStateOf<Map<String, RouteDecision>>(emptyMap())
        private set
    var notice by mutableStateOf("")
    var staged by mutableStateOf(false)

    fun reconcile(rows: List<RouteSection>) {
        val next = rows.associate { it.key to it.signature }
        if (revision != next) {
            if (revision.isNotEmpty()) {
                notice = "Состав изменился. Проверьте участки и заново выберите сервер."
                staged = false
            }
            revision = next
            history.clear()
            edits = edits.filter { (key, choice) -> next[key] == choice.signature }
        }
    }

    fun destination(row: RouteSection) = edits[row.key]?.let {
        if (it.signature == row.signature) it.destination.orEmpty() else null
    } ?: row.selected.orEmpty()

    fun outcome(row: RouteSection): UnassignedRoute? =
        if (destination(row).isEmpty()) withoutChoice(row) else null

    private fun withoutChoice(row: RouteSection) = when {
        row.previous != null -> UnassignedRoute.PREVIOUS
        row.selected != null -> UnassignedRoute.RESET
        else -> UnassignedRoute.BLOCKED
    }

    fun outcomeText(row: RouteSection, labels: Map<String, String>): String =
        labels[destination(row)] ?: withoutChoiceText(row, labels)

    fun withoutChoiceText(row: RouteSection, labels: Map<String, String>): String =
        withoutChoice(row).label + (row.previous?.let { " · " + labels.getValue(it) } ?: "")

    fun summary(rows: List<RouteSection>): String {
        val counts = IntArray(UnassignedRoute.entries.size)
        rows.forEach { row -> outcome(row)?.let { counts[it.ordinal]++ } }
        return UnassignedRoute.entries.filter { counts[it.ordinal] > 0 }
            .joinToString("\n") { "${it.label} · ${counts[it.ordinal]}" }
    }

    fun assign(rows: List<RouteSection>, server: String) {
        require(rows.all { revision[it.key] == it.signature && (server.isEmpty() || server in it.candidates) }) {
            "Состав изменился. Повторите выбор."
        }
        val next = edits.toMutableMap()
        for (row in rows) {
            if (row.selected.orEmpty() == server) next.remove(row.key)
            else next[row.key] = row.decision(server.ifEmpty { null })
        }
        if (next == edits) return
        if (history.size >= 30) history.removeFirst()
        history.addLast(edits)
        edits = next
        notice = ""
    }

    fun undo() { history.removeLastOrNull()?.let { edits = it } }
    fun submitted() {
        history.clear()
        edits = emptyMap()
        staged = true
        notice = ""
    }
}

private fun List<RouteSection>.ruleCount() = flatMap { row ->
    row.sources.map { Triple(it.server, it.list.id, it.value) }
}.toSet().size

internal data class RouteSearchResult(val rows: List<RouteSection>, val hidesAssigned: Boolean)

internal fun searchRouteSections(
    rows: List<RouteSection>, query: String, filter: String, labels: Map<String, String>, applied: AppliedDecisions
): RouteSearchResult {
    val term = query.trim()
    var hidesAssigned = false
    val found = rows.filter { row ->
        val matches = row.value.contains(term, true) || row.sources.any {
            it.description.contains(term, true) || it.value.contains(term, true) ||
                labels[it.server].orEmpty().contains(term, true)
        }
        if (!matches) return@filter false
        val assigned = applied.current(row) != null
        if (filter == "Не назначен" && assigned) hidesAssigned = true
        filter == "Все" || assigned == (filter == "Назначен")
    }
    return RouteSearchResult(found, hidesAssigned)
}

@Composable
internal fun RouteNotice(plan: RoutePlan, draft: RouteDraft, applied: AppliedDecisions, locked: Boolean, open: (Boolean) -> Unit) {
    val count = plan.sections.size
    val left = applied.unresolved(plan.sections)
    val pending = plan.sections.count { it.key in draft.edits || applied.pending(it) }
    val summary = remember(plan, draft.edits, applied) {
        draft.summary(plan.sections.filter { applied.current(it) == null && !applied.pending(it) })
    }
    val rules = remember(plan) { plan.sections.ruleCount() }
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Text(if (left == 0) "Пересечения" else "Пересечения маршрутов", style = MaterialTheme.typography.titleMedium)
        if (left > 0) Text("Не решено $left из $count · Исходных правил $rules")
        if (pending > 0) Text("В черновике · $pending")
        Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
            if (left > 0) RoutePrimaryButton({ open(true) }, enabled = !locked, compact = true, modifier = Modifier.weight(1.1f)) {
                Text("Открыть новые ($left)")
            }
            VpsButton({ open(false) }, enabled = !locked, compact = true, modifier = Modifier.weight(1f)) { Text("Открыть все ($count)") }
        }
        if (left > 0) Text("Можно применять по одному участку.\n$summary",
            style = MaterialTheme.typography.bodySmall)
    }
}

@Composable
internal fun RouteDecisions(saved: SavedSettings, plan: RoutePlan, draft: RouteDraft, applied: AppliedDecisions, onlyNew: Boolean, locked: Boolean,
                            model: MigaViewModel, apply: () -> Unit, close: () -> Unit) {
    val rows = plan.sections
    val labels = remember(saved.profiles) { serverLabels(saved.profiles) }
    val options = remember(saved.profiles) { saved.enabledVpnProfiles.associate {
        val label = labels.getValue(it.id)
        it.id to if (it.address in label) label else "$label · ${it.address}"
    } }
    var detail by remember(plan) { mutableStateOf<RouteSection?>(null) }
    var query by remember { mutableStateOf("") }
    var filter by remember { mutableStateOf(if (onlyNew) "Не назначен" else "Все") }
    var expanded by remember { mutableStateOf(false) }
    var page by remember(query, filter) { mutableIntStateOf(0) }
    var marked by remember(plan, query, filter) { mutableStateOf(setOf<String>()) }
    var bulk by remember(marked) { mutableStateOf("") }
    var submitting by remember { mutableStateOf(false) }
    val error by model.applyError.collectAsState()
    val busy = locked || submitting
    val current = detail
    fun back() { if (current == null) close() else detail = null }
    BackHandler { back() }
    fun assign(chosen: List<RouteSection>, server: String) {
        if (!busy) {
            try {
                draft.assign(chosen, server)
                if (filter != "Все") marked = marked - chosen.map { it.key }.toSet()
                detail = null
            } catch (ex: IllegalArgumentException) { draft.notice = ex.message.orEmpty() }
        }
    }

    if (current != null) {
        LazyColumn(verticalArrangement = Arrangement.spacedBy(8.dp)) {
            item {
                VpsButton(::back) { Text("← Назад") }
                Text(current.value, style = MaterialTheme.typography.titleLarge)
                Text("Исходных правил ${current.sources.size}")
                if (current.stale) Text("Выбор устарел. Состав правил или доступ изменились.", color = MaterialTheme.colorScheme.error)
                applied.current(current)?.let { Text("Применено · ${labels[it]}") }
                if (applied.pending(current) || current.key in draft.edits)
                    Text("Черновик · ${draft.outcomeText(current, labels)}")
                if (draft.destination(current).isEmpty()) Text(draft.outcomeText(current, labels))
                Text("Через какой сервер направить трафик?")
            }
            items(current.sources.groupBy { it.server }.entries.toList()) { (id, sources) ->
                OutlinedCard(onClick = { assign(listOf(current), id) }, enabled = !busy && id in current.candidates,
                    modifier = Modifier.fillMaxWidth()) {
                    Column(Modifier.padding(12.dp)) {
                        Text(labels.getValue(id), style = MaterialTheme.typography.titleMedium)
                        Text(saved.profiles.first { it.id == id }.address)
                        sources.forEach { Text(it.value); Text(it.description, style = MaterialTheme.typography.bodySmall) }
                        Text(when {
                            id !in current.candidates -> "Нужно приглашение"
                            draft.destination(current) == id -> "✓ Выбрано"
                            else -> "Выбрать"
                        }, color = MaterialTheme.colorScheme.primary)
                    }
                }
            }
            item {
                VpsButton({ assign(listOf(current), "") }, enabled = !busy) { Text("Сбросить назначение") }
                val neighbors by produceState(emptyList<Pair<String, String>>(), current, plan) {
                    value = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.Default) { plan.neighbors(current) }
                }
                neighbors.forEach { (value, owner) -> Text("$value → ${labels[owner]}") }
                Text("Выбор действует только для этого участка. Остальные назначения и исходные правила сохраняются.")
                if (draft.destination(current).isNotEmpty()) {
                    Text("При сбросе · ${draft.withoutChoiceText(current, labels)}")
                }
            }
        }
        return
    }
    val (found, hidesAssigned) = remember(plan, query, filter, labels, applied) {
        searchRouteSections(rows, query, filter, labels, applied)
    }
    val offset = if (page < found.size) page else 0
    val visible = found.drop(offset).take(100)
    val selected = found.filter { it.key in marked }
    val unassigned = found.filter { draft.destination(it).isEmpty() }
    val common = selected.map { it.candidates }.reduceOrNull { a, b -> a.intersect(b) }.orEmpty()
    val scroll = rememberLazyListState()
    LaunchedEffect(offset, filter) { scroll.scrollToItem(0) }
    val changes = draft.edits
    val left = applied.unresolved(rows)
    val count = remember(plan) { rows.ruleCount() }
    val retry = draft.staged && error.isNotBlank()
    val complete = draft.staged && !busy && !retry && left == 0 && changes.isEmpty() && rows.none(applied::pending)
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
        VpsButton(::back, primary = complete) { Text(if (complete) "Готово" else "← Назад") }
        Text("Пересечения маршрутов", Modifier.weight(1f), style = MaterialTheme.typography.titleMedium)
    }
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
        Text("Не решено $left из ${rows.size} · Исходных правил $count ▾",
            Modifier.weight(1f).clickable { expanded = !expanded }.padding(vertical = 10.dp))
        if (changes.isNotEmpty()) RoutePrimaryButton({
            submitting = true
            val updated = saved.copy(library = saved.library.copy(decisions = saved.library.decisions + changes))
            model.commitRoutes(saved, updated, {
                submitting = false
                draft.submitted()
                apply()
            }, {
                submitting = false
                draft.notice = it
            })
        }, enabled = !busy, compact = true, modifier = Modifier.weight(1f)) { Text("Применить (${changes.size})") }
        else if (retry) RoutePrimaryButton(apply, enabled = !busy) { Text("Повторить") }
    }
    if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
    if (error.isNotBlank()) Text(error, color = MaterialTheme.colorScheme.error)
    if (draft.notice.isNotBlank()) Text(draft.notice, color = MaterialTheme.colorScheme.error)
    if (complete) Text("Маршруты сохранены. Решено ${rows.size} из ${rows.size}. Исходные правила не изменены.")
    LazyColumn(state = scroll, verticalArrangement = Arrangement.spacedBy(6.dp)) {
        if (expanded) items(rows) { row ->
            Text("${row.value} → ${draft.outcomeText(row, labels)}")
        }
        item {
            Column(verticalArrangement = Arrangement.spacedBy(5.dp)) {
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    VpsButton({ draft.undo() }, enabled = changes.isNotEmpty() && !busy,
                        compact = true, modifier = Modifier.weight(1f)) { Text("Отменить") }
                    VpsButton({ assign(selected, "") }, enabled = selected.isNotEmpty() && !busy,
                        compact = true, modifier = Modifier.weight(1.6f)) { Text("Сбросить выбранные") }
                }
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                    OutlinedTextField(query, { query = it }, Modifier.weight(1f), singleLine = true,
                        label = { Text("Поиск") }, placeholder = { Text("Правило или источник") })
                    Box(Modifier.weight(0.85f)) {
                        RoutePicker(filter, listOf("Все", "Не назначен", "Назначен").associateWith { it }, true) { filter = it }
                    }
                }
                if (hidesAssigned)
                    VpsButton({ filter = "Все" }) { Text("Назначенные участки скрыты. Показать все") }
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    VpsButton({ marked = found.map { it.key }.toSet() }, enabled = found.isNotEmpty(),
                        compact = true, modifier = Modifier.weight(1.5f)) { Text("Выбрать все (${found.size})") }
                    VpsButton({ marked = emptySet() }, enabled = marked.isNotEmpty(),
                        compact = true, modifier = Modifier.weight(1f)) { Text("Снять все") }
                }
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    VpsButton({ marked = unassigned.map { it.key }.toSet() }, enabled = unassigned.isNotEmpty(),
                        compact = true, modifier = Modifier.weight(2f)) { Text("Выбрать неназначенные (${unassigned.size})") }
                    if (found.size > 100) VpsButton({ marked = visible.map { it.key }.toSet() },
                        compact = true, modifier = Modifier.weight(1f)) { Text("Видимые ${visible.size}") }
                }
                val elsewhere = selected.size - visible.count { it.key in marked }
                Text("Выбрано ${selected.size} из ${found.size}" + if (elsewhere > 0) " · На других страницах $elsewhere" else "")
                Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.weight(1.5f)) {
                        RoutePicker(bulk.takeIf { it in common }.orEmpty(),
                            mapOf("" to "Выберите сервер") + options.filterKeys { it in common },
                            !busy && common.isNotEmpty()) { bulk = it }
                    }
                    RoutePrimaryButton({ assign(selected, bulk) }, enabled = !busy && selected.isNotEmpty() && bulk in common,
                        compact = true, modifier = Modifier.weight(1f)) { Text("Заполнить") }
                }
                if (selected.isNotEmpty() && common.isEmpty()) Text("Нет общего сервера для выбранных участков")
                if (found.isEmpty()) Text("Нет совпадений. Измените поиск или фильтр.")
            }
        }
        items(visible, key = { it.key }) { row ->
            val destination = draft.destination(row)
            HorizontalDivider()
            Row(verticalAlignment = Alignment.CenterVertically) {
                Checkbox(row.key in marked, { marked = if (it) marked + row.key else marked - row.key })
                Column(Modifier.weight(1f).clickable { detail = row }.padding(vertical = 8.dp)) {
                    Text(row.value + " ›", style = MaterialTheme.typography.titleSmall)
                    val state = when {
                        row.key in changes || applied.pending(row) -> if (destination.isEmpty()) "К сбросу · " else "Черновик · "
                        row.stale -> "Выбор устарел · "
                        row.selected != null -> "Применено · "
                        else -> ""
                    }
                    Text(state + "Исходных правил ${row.sources.size}", style = MaterialTheme.typography.bodySmall)
                    if (applied.pending(row) || row.key in changes)
                        applied.current(row)?.let { Text("Применено · ${labels[it]}", style = MaterialTheme.typography.bodySmall) }
                    if (destination.isEmpty()) Text(draft.outcomeText(row, labels), style = MaterialTheme.typography.bodySmall)
                }
            }
            RoutePicker(destination, mapOf("" to "Не назначен") + options.filterKeys { it in row.candidates },
                !busy) { assign(listOf(row), it) }
        }
        if (found.size > 100) item {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(4.dp),
                verticalAlignment = Alignment.CenterVertically) {
                VpsButton({ page = offset - 100 }, enabled = offset > 0) { Text("Назад") }
                Text("${offset + 1}–${offset + visible.size} из ${found.size}", Modifier.weight(1f))
                VpsButton({ page = offset + 100 }, enabled = offset + 100 < found.size) { Text("Далее") }
            }
        }
    }
}

@Composable
private fun RoutePicker(current: String, choices: Map<String, String>, enabled: Boolean, select: (String) -> Unit) {
    var open by remember { mutableStateOf(false) }
    Box(Modifier.fillMaxWidth()) {
        VpsButton({ open = true }, enabled = enabled, compact = true, modifier = Modifier.fillMaxWidth()) {
            Text(choices.getValue(current), Modifier.weight(1f).padding(start = 8.dp))
            Text("▾", Modifier.padding(horizontal = 6.dp))
        }
        DropdownMenu(expanded = open && enabled, onDismissRequest = { open = false }) {
            choices.forEach { (id, label) ->
                DropdownMenuItem(text = { Text(label) }, onClick = { open = false; select(id) })
            }
        }
    }
}
