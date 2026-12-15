@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class, androidx.compose.foundation.ExperimentalFoundationApi::class)

package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.border
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.semantics.Role
import androidx.compose.foundation.clickable
import androidx.compose.ui.Alignment
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.*
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.DialogWindowProvider
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.platform.LocalView
import androidx.core.view.WindowCompat
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

internal class RuleListDraft(val list: RuleList, val original: RuleLibrary? = null) {
    var saving by mutableStateOf(false)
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

internal fun SavedSettings.compositionOwners(): Map<RoutingRow, String> {
    val labels = serverLabels(profiles)
    return routingRows().associateWith { row ->
        val server = row.server ?: return@associateWith "Без назначения"
        val status = when {
            !row.active || !server.enabled || server.hiddenFromRoutes || server.requiresInvitation ||
                !row.manual && library.mode == RoutesMode.ORDINARY -> "отключено"
            full.enabled -> "приостановлено · полный режим"
            else -> "активно"
        }
        "${labels[server.id] ?: server.name} · $status"
    }
}

internal val ColorScheme.ruleDialogUsesDarkIcons: Boolean
    get() = surface.luminance() > onSurface.luminance()

@Composable
internal fun EditRules(draft: RuleListDraft, catalog: AppCatalogState, saved: SavedSettings, dismiss: () -> Unit,
    save: (RuleList) -> Unit, remove: (() -> Unit)?) = with(draft) {
    val titles = listOf("Приложения", "Домены", "IP")
    val apps = remember(catalog.apps) { catalog.apps.toMap() }
    val owners = remember(saved, list.id) {
        saved.compositionOwners()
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
        if (saving) return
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
    Dialog(::cancel, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false,
        dismissOnBackPress = !saving, dismissOnClickOutside = !saving)) {
        // This edge-to-edge dialog owns a different window from MainActivity.
        val window = (LocalView.current.parent as? DialogWindowProvider)?.window
        val darkIcons = MaterialTheme.colorScheme.ruleDialogUsesDarkIcons
        SideEffect {
            if (window != null) {
                val bars = WindowCompat.getInsetsController(window, window.decorView)
                bars.isAppearanceLightStatusBars = darkIcons
                bars.isAppearanceLightNavigationBars = darkIcons
            }
        }
        Surface(Modifier.fillMaxSize()) {
            Column(Modifier.fillMaxSize().windowInsetsPadding(WindowInsets.safeDrawing.union(WindowInsets.ime))
                .padding(horizontal = 10.dp)) {
                if (saving) {
                    Column(Modifier.fillMaxSize(), verticalArrangement = Arrangement.Center,
                        horizontalAlignment = Alignment.CenterHorizontally) {
                        CircularProgressIndicator()
                        Text("Сохранение…", Modifier.semantics { liveRegion = LiveRegionMode.Polite })
                    }
                } else if (raw != null) {
                    val preview = remember(raw, replace, tab, current) { previewRules(tab, current, raw.orEmpty(), replace) }
                    Column(Modifier.fillMaxWidth().weight(1f).verticalScroll(rememberScrollState())) {
                        Text(titles[tab], style = MaterialTheme.typography.titleMedium)
                        listOf("Добавить к существующим", "Заменить существующие").forEachIndexed { i, title ->
                            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).clickable { replace = i == 1 },
                                verticalAlignment = Alignment.CenterVertically) {
                                RadioButton(replace == (i == 1), null)
                                Text(title, Modifier.padding(start = 8.dp))
                            }
                        }
                        Text(listOf("org.mozilla.firefox", "site.org\n*.example.org", "192.0.2.5\n192.0.2.0/24")[tab])
                        OutlinedTextField(raw.orEmpty(), { raw = it }, Modifier.fillMaxWidth(), minLines = 3, maxLines = 8,
                            label = { Text("По одному в строке") })
                    }
                    if (preview.errors.isEmpty()) Text("+${preview.added}  −${preview.removed} · станет ${preview.next.size}")
                    else Column(Modifier.heightIn(max = 84.dp).verticalScroll(rememberScrollState())
                        .semantics { liveRegion = LiveRegionMode.Polite }) {
                        preview.errors.forEach { Text(it, color = MaterialTheme.colorScheme.error) }
                    }
                    FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                        TextButton(::cancel) { Text("Отмена") }
                        Button({ apply(preview.next) }, enabled = preview.errors.isEmpty() && !raw.isNullOrBlank(),
                            contentPadding = PaddingValues(horizontal = 12.dp)) { Text("Применить") }
                    }
                } else {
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
                    val scroll = key(picking) { rememberLazyListState() }
                    LazyColumn(Modifier.weight(1f), state = scroll) {
                        if (!picking) {
                            item {
                                OutlinedTextField(name, { name = it; error = "" }, Modifier.fillMaxWidth(),
                                    label = { Text("Название") }, singleLine = true)
                                Text(listOfNotNull(if (list.source.isEmpty()) null else "Каталог v${list.version}",
                                    owners.filterKeys { it.list.id == list.id }.values.joinToString("\n").ifEmpty { "Без назначения" }
                                ).joinToString(" · "), style = MaterialTheme.typography.bodySmall)
                            }
                            item {
                                FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                                    titles.forEachIndexed { i, label ->
                                        val active = i == tab
                                        val color = MaterialTheme.colorScheme.primary
                                        TextButton({ tab = i; query = ""; selected = emptySet(); error = "" },
                                            Modifier.semantics { role = Role.Tab; this.selected = active },
                                            contentPadding = PaddingValues(horizontal = 4.dp)) {
                                            Column(horizontalAlignment = Alignment.CenterHorizontally) {
                                                Text("$label · ${values[i].size}")
                                                if (active) HorizontalDivider(Modifier.width(40.dp), 3.dp, color)
                                            }
                                        }
                                    }
                                }
                            }
                            item {
                                FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                                    val padding = PaddingValues(horizontal = 4.dp)
                                    if (tab == 0) TextButton({ picked = emptySet(); pickQuery = ""; picking = true },
                                        contentPadding = padding) { Text("+ Приложения") }
                                    TextButton({ raw = ""; replace = false }, contentPadding = padding) {
                                        Text(if (tab == 0) "Ввести" else "Ввести правила")
                                    }
                                    TextButton({ clear = true }, enabled = current.isNotEmpty(), contentPadding = padding) {
                                        Text("Очистить")
                                    }
                                }
                            }
                        } else item { Text("Выбор приложений", style = MaterialTheme.typography.titleLarge) }
                        item {
                            OutlinedTextField(search, { if (picking) pickQuery = it else query = it }, Modifier.fillMaxWidth(),
                                singleLine = true, label = { Text(if (tab == 0) "Название или пакет" else "Поиск") })
                            if (picking && catalog.loading) Text("Загрузка приложений…")
                            if (picking && catalog.error) Text("Не удалось получить приложения. Введите пакеты вручную.")
                        }
                        stickyHeader {
                            Surface {
                                SelectionBar(available, checked, ::select,
                                    if (picking) null else ({ apply(current - checked) }))
                            }
                        }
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
                    FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                        val padding = PaddingValues(horizontal = 6.dp)
                        if (!picking && remove != null) TextButton(remove, contentPadding = padding) {
                            Text("Удалить список", color = MaterialTheme.colorScheme.error)
                        }
                        TextButton(::cancel, contentPadding = padding) { Text("Отмена") }
                        if (picking) Button({ apply(current + picked) }, enabled = picked.isNotEmpty() && picked.size + current.size <= 1000,
                            contentPadding = padding) { Text("Добавить (${picked.size})") }
                        else Button({
                            try { save(result()) } catch (ex: IllegalArgumentException) { error = ex.message ?: "Проверьте правила" }
                        }, contentPadding = padding) { Text("Сохранить") }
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
private fun SelectionBar(available: List<String>, checked: Set<String>, select: (Set<String>) -> Unit,
                         remove: (() -> Unit)?) {
    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        val all = available.isNotEmpty() && checked.containsAll(available)
        Checkbox(all, { select(if (it) checked + available else checked - available.toSet()) },
            Modifier.semantics { contentDescription = "Все найденные" }, enabled = available.isNotEmpty())
        val hidden = checked.size - available.count { it in checked }
        Text(if (checked.isEmpty()) "Все (${available.size})" else "Выбрано ${checked.size}" +
            if (hidden > 0) " · скрыто $hidden" else "", Modifier.weight(1f), style = MaterialTheme.typography.labelMedium)
        if (checked.isNotEmpty()) {
            val red = MaterialTheme.colorScheme.error
            Box(Modifier.size(48.dp).clickable(role = Role.Button) { select(emptySet()) }
                .semantics { contentDescription = "Снять выделение" }, contentAlignment = Alignment.Center) {
                Canvas(Modifier.size(36.dp).border(1.dp, red, MaterialTheme.shapes.small).padding(11.dp)) {
                    drawLine(red, Offset.Zero, Offset(size.width, size.height), 2.dp.toPx())
                    drawLine(red, Offset(size.width, 0f), Offset(0f, size.height), 2.dp.toPx())
                }
            }
            if (remove != null) DeleteIcon("Удалить выбранные", remove)
        }
    }
}

@Composable
private fun DeleteIcon(label: String, action: () -> Unit) {
    IconButton(action) { Icon(painterResource(R.drawable.ic_trash), label, tint = MaterialTheme.colorScheme.error) }
}
