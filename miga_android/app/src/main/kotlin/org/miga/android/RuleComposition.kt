package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.border
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.clickable
import androidx.compose.ui.Alignment
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.*
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

internal class RuleListDraft(val list: RuleList, val original: RuleLibrary? = null) {
    var picking by mutableStateOf(false)
    var picked by mutableStateOf(emptySet<String>())
    var selected by mutableStateOf(emptySet<String>())
    var query by mutableStateOf("")
    var pickQuery by mutableStateOf("")
    var raw by mutableStateOf<String?>(null)
    var replace by mutableStateOf(false)
    var name by mutableStateOf(list.name)
    val fields = mutableStateListOf(list.apps.joinToString("\n"), list.domains.joinToString("\n"), list.ips.joinToString("\n"))
    var tab by mutableIntStateOf(0)
    var error by mutableStateOf("")

    fun lines(index: Int) = fields[index].lines().map(String::trim).filter(String::isNotEmpty)

    fun editSelection(index: Int, items: Set<String>, add: Boolean) {
        if (items.isEmpty()) return
        val raw = fields[index]
        if (add) {
            val missing = items - lines(index).toSet()
            if (missing.isNotEmpty()) fields[index] = raw + (if (raw.isEmpty() || raw.endsWith('\n')) "" else "\n") +
                missing.joinToString("\n")
        } else fields[index] = raw.lines().filterNot { it.trim() in items }.joinToString("\n")
        error = ""
    }

    fun result() = list.copy(name = name, apps = lines(0), domains = lines(1), ips = lines(2)).normalized()
}

internal data class RuleInput(val next: List<String>, val errors: List<String>, val added: Int, val removed: Int)

internal fun previewRules(tab: Int, old: List<String>, text: String, replace: Boolean): RuleInput {
    val errors = mutableListOf<String>()
    val next = if (replace) linkedSetOf() else old.toCollection(linkedSetOf())
    text.lineSequence().forEachIndexed { index, line ->
        val value = line.trim()
        if (value.isNotEmpty()) try {
            next.add(when (tab) {
                0 -> RuleList(name = "App", apps = listOf(value)).normalized().apps.single()
                1 -> org.miga.core.DomainNames.pattern(value)
                else -> org.miga.core.Ipv4Interval.normalize(value)
            })
        } catch (_: IllegalArgumentException) { errors.add("Строка ${index + 1} · $value") }
    }
    if (next.size > 1000) errors.add("Допустимо до 1000 правил в категории")
    val removed = old.count { it !in next }
    return RuleInput(next.toList(), errors, next.size - old.size + removed, removed)
}

@Composable
internal fun EditRules(draft: RuleListDraft, catalog: AppCatalogState, saved: SavedSettings, dismiss: () -> Unit,
    save: (RuleList) -> Unit, remove: (() -> Unit)?) = with(draft) {
    val titles = listOf("Приложения", "Домены", "IP")
    val apps = remember(catalog.apps) { catalog.apps.toMap() }
    val owners = remember(saved, list.id) {
        val labels = serverLabels(saved.profiles)
        saved.routingRows().associateWith { row ->
            val s = row.server
            if (s == null) "Без назначения" else {
                val active = row.active && s.enabled && !s.hiddenFromRoutes && (row.manual || saved.library.mode != RoutesMode.ORDINARY)
                "${labels[s.id] ?: s.name} · " + if (active) "активно" else "отключено"
            }
        }
    }
    val usage = remember(owners) {
        buildMap<String, MutableList<String>> {
            owners.forEach { (row, state) ->
                if (row.list.id != list.id) row.list.apps.forEach {
                    getOrPut(it) { mutableListOf() }.add("${row.list.name} · $state")
                }
            }
        }
    }
    val values = fields.mapIndexed { i, text -> remember(i, text) { lines(i).distinct() } }
    val current = values[tab]
    var clear by remember(draft) { mutableStateOf(false) }
    var discard by remember(draft) { mutableStateOf(false) }
    fun cancel() {
        when {
            picking -> picking = false
            raw != null -> raw = null
            name != list.name || values != listOf(list.apps, list.domains, list.ips) -> discard = true
            else -> dismiss()
        }
    }
    fun apply(values: Collection<String>) {
        fields[tab] = values.joinToString("\n")
        error = ""
        raw = null
        picking = false
        query = ""
        selected = emptySet()
    }
    Dialog(::cancel, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        Surface(Modifier.fillMaxSize()) {
            Column(Modifier.safeDrawingPadding().imePadding().padding(horizontal = 10.dp)) {
                if (!picking) {
                    Column(Modifier.heightIn(max = 156.dp).verticalScroll(rememberScrollState())) {
                        OutlinedTextField(name, { name = it; error = "" }, Modifier.fillMaxWidth(),
                            label = { Text("Название") }, singleLine = true)
                        Text(listOfNotNull(if (list.source.isEmpty()) null else "Каталог v${list.version}",
                            owners.filterKeys { it.list.id == list.id }.values.joinToString("\n").ifEmpty { "Без назначения" }
                        ).joinToString(" · "), style = MaterialTheme.typography.bodySmall)
                        PrimaryScrollableTabRow(tab, edgePadding = 0.dp, minTabWidth = 48.dp) {
                            titles.forEachIndexed { i, label ->
                                Tab(i == tab, { tab = i; query = ""; selected = emptySet(); error = "" },
                                    enabled = raw == null, text = { Text("$label · ${values[i].size}", maxLines = 1) })
                            }
                        }
                    }
                } else Text("Выбор приложений", style = MaterialTheme.typography.titleLarge)
                if (raw != null) {
                    val preview = remember(raw, replace, tab, current) { previewRules(tab, current, raw.orEmpty(), replace) }
                    Column(Modifier.weight(2f).verticalScroll(rememberScrollState())) {
                        listOf("Добавить к существующим", "Заменить существующие").forEachIndexed { i, title ->
                            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).clickable { replace = i == 1 },
                                verticalAlignment = Alignment.CenterVertically) {
                                RadioButton(replace == (i == 1), null)
                                Text(title, Modifier.padding(start = 8.dp))
                            }
                        }
                        Text(listOf("org.mozilla.firefox", "site.org\n*.example.org", "192.0.2.5\n192.0.2.0/24")[tab])
                        OutlinedTextField(raw.orEmpty(), { raw = it }, Modifier.fillMaxWidth(), minLines = 3, maxLines = 8,
                            label = { Text("По одному правилу в строке") })
                        preview.errors.forEach { Text(it, color = MaterialTheme.colorScheme.error) }
                    }
                    if (preview.errors.isEmpty()) Text("+${preview.added}  −${preview.removed} · станет ${preview.next.size}")
                    else Text("Ошибок · ${preview.errors.size}", color = MaterialTheme.colorScheme.error)
                    Row {
                        TextButton(::cancel) { Text("Отмена") }
                        Button({ apply(preview.next) }, enabled = preview.errors.isEmpty() && !raw.isNullOrBlank()) { Text("Применить") }
                    }
                } else {
                    if (!picking) Row(Modifier.horizontalScroll(rememberScrollState()), verticalAlignment = Alignment.CenterVertically) {
                        if (tab == 0) TextButton({ picked = emptySet(); pickQuery = ""; picking = true }) { Text("+ Приложения") }
                        TextButton({ raw = ""; replace = false }) { Text(if (tab == 0) "Ввести" else "Ввести правила") }
                        TextButton({ clear = true }, enabled = current.isNotEmpty()) { Text("Очистить") }
                    }
                    val search = if (picking) pickQuery else query
                    val checked = if (picking) picked else selected
                    fun select(next: Set<String>) { if (picking) picked = next else selected = next }
                    val existing = remember(current) { current.toSet() }
                    val found = remember(search, current, picking, apps, tab) {
                        (if (picking) apps.keys else current).filter {
                            it.contains(search.trim(), true) || tab == 0 && apps[it]?.contains(search.trim(), true) == true
                        }
                    }
                    val available = remember(found, picking, existing) { if (picking) found - existing else found }
                    OutlinedTextField(search, { if (picking) pickQuery = it else query = it }, Modifier.fillMaxWidth(),
                        singleLine = true, label = { Text(if (tab == 0) "Название или пакет" else "Поиск") })
                    if (picking && catalog.loading) Text("Загрузка приложений…")
                    if (picking && catalog.error) Text("Не удалось получить приложения. Введите пакеты вручную.")
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        val all = available.isNotEmpty() && checked.containsAll(available)
                        Checkbox(all, { select(if (it) checked + available else checked - available.toSet()) },
                            Modifier.semantics { contentDescription = "Все найденные" }, enabled = available.isNotEmpty())
                        val hidden = checked.size - available.count { it in checked }
                        Text(if (checked.isEmpty()) "Все (${available.size})" else "Выбрано ${checked.size}" +
                            if (hidden > 0) " · скрыто $hidden" else "", Modifier.weight(1f), style = MaterialTheme.typography.labelMedium)
                        if (checked.isNotEmpty()) {
                            IconButton({ select(emptySet()) }, Modifier.semantics { contentDescription = "Снять выделение" }) {
                                Box(Modifier.size(36.dp).border(1.dp, MaterialTheme.colorScheme.error, MaterialTheme.shapes.small),
                                    contentAlignment = Alignment.Center) { Text("×", color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.titleLarge) }
                            }
                            if (!picking) DeleteIcon("Удалить выбранные") { apply(current - checked) }
                        }
                    }
                    LazyColumn(Modifier.weight(2f)) {
                        if (found.isEmpty()) item { Text(if (search.isBlank()) "Нет правил" else "Ничего не найдено") }
                        items(found, key = { it }) { value ->
                            val included = picking && value in existing
                            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                Box(Modifier.weight(1f)) {
                                    val label = if (tab != 0) value else listOfNotNull(apps[value], value,
                                        if (included) "Уже в списке" else null, usage[value]?.joinToString("\n")).joinToString("\n")
                                    RuleChoice(label, included || value in checked, value.takeIf { tab == 0 }) {
                                        if (!included) select(if (value in checked) checked - value else checked + value)
                                    }
                                }
                                if (!picking) DeleteIcon("Удалить $value") {
                                    editSelection(tab, setOf(value), false)
                                    selected = selected - value
                                }
                            }
                        }
                    }
                    if (picking && picked.size + current.size > 1000) Text("Допустимо до 1000 приложений", color = MaterialTheme.colorScheme.error)
                    if (!picking && error.isNotEmpty()) Text(error, Modifier.heightIn(max = 80.dp).verticalScroll(rememberScrollState()), color = MaterialTheme.colorScheme.error)
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        if (!picking && remove != null) DeleteIcon("Удалить список") { remove() }
                        Spacer(Modifier.weight(1f))
                        TextButton(::cancel) { Text("Отмена") }
                        if (picking) Button({ apply(current + picked) }, enabled = picked.isNotEmpty() && picked.size + current.size <= 1000) {
                            Text("Добавить (${picked.size})")
                        } else Button({
                            try { save(result()) } catch (ex: IllegalArgumentException) { error = ex.message ?: "Проверьте правила" }
                        }) { Text("Сохранить") }
                    }
                }
            }
        }
    }
    if (clear || discard) {
        fun close() { clear = false; discard = false }
        AlertDialog(onDismissRequest = ::close,
            title = { Text(if (clear) "Очистить «${titles[tab]}»?" else "Отбросить изменения?") },
            text = { Text(if (clear) "Будут удалены все правила категории (${current.size}), включая скрытые. Остальные категории сохранятся."
                else "Черновик не будет сохранён.") },
            confirmButton = { TextButton({ if (clear) apply(emptyList()) else dismiss(); close() }) { Text(if (clear) "Очистить" else "Отбросить") } },
            dismissButton = { TextButton(::close) { Text("Отмена") } })
    }
}

@Composable
private fun DeleteIcon(label: String, action: () -> Unit) {
    IconButton(action) { Icon(painterResource(R.drawable.ic_trash), label, tint = MaterialTheme.colorScheme.error) }
}
