@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)

package org.miga.android

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** Android UI for named routing lists (A1, A3–A14, N1–N2, composition 01–05). */

private sealed interface PendingListOperation {
    data class Add(val tab: RouteTab, val values: Set<String>) : PendingListOperation
    data class Replace(val values: List<String>) : PendingListOperation
    data class Edit(val tab: RouteTab, val old: String, val new: String) : PendingListOperation
}

private val pendingColor = Color(0xFF7A4E00)
private val pendingBackground = Color(0xFFFFF7E8)
private val pendingBorder = Color(0xFFE6D4A9)

@Composable
internal fun ListsScreen(saved: SavedSettings, library: RoutingLists, appliedState: AppliedState?,
    connected: Boolean, directAvailable: Boolean, catalog: AppCatalogState, locked: Boolean, applying: Boolean,
    onApply: () -> Unit, onAddServer: () -> Unit, onReloadApps: () -> Unit,
    model: MigaViewModel, applyError: String = "") {
    val applied = appliedState?.lists
    var opened by rememberSaveable { mutableStateOf<String?>(null) }
    var replaceOnOpen by remember { mutableStateOf(false) }
    var conflictTitle by remember { mutableStateOf("Список нельзя включить") }
    var pendingServer by remember { mutableStateOf<Pair<String, String?>?>(null) }
    var serverFixes by remember { mutableStateOf<List<ListConflictFix>>(emptyList()) }
    var add by rememberSaveable { mutableStateOf(false) }
    var rename by remember { mutableStateOf<NamedList?>(null) }
    var delete by remember { mutableStateOf<NamedList?>(null) }
    var clear by remember { mutableStateOf<NamedList?>(null) }
    var serverFor by remember { mutableStateOf<NamedList?>(null) }
    val conflicts by model.listConflicts.collectAsStateWithLifecycle()

    val current = opened?.let { id -> library.lists.find { it.id == id } }
    BackHandler(enabled = opened != null && current != null) {
        opened = null
        replaceOnOpen = false
    }
    if (opened != null && current == null) LaunchedEffect(opened) { opened = null }
    if (current != null) {
        ListComposition(saved, library, current, applied, catalog, locked, applying,
            onBack = { opened = null }, startReplace = replaceOnOpen,
            onReplaceStarted = { replaceOnOpen = false }, onServer = { serverFor = current },
            onReloadApps = onReloadApps, model = model)
    } else {
        val active = library.lists.count { list ->
            list.enabled && list.serverId != null &&
                saved.profiles.any { it.id == list.serverId && !it.requiresInvitation }
        }
        val strip = pendingStripState(saved, library, appliedState, directAvailable, connected)
        Column(Modifier.fillMaxSize()) {
            ListsHeader(onAdd = { add = true })
            Column(Modifier.weight(1f)) {
                Row(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically) {
                    Text("${library.lists.size} ${plural(library.lists.size, "список", "списка", "списков")} · $active " +
                        "действует", Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(horizontal = 16.dp, vertical = 4.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    if (!directAvailable) item {
                        Text("DIRECT недоступен на этом устройстве: списки сохранятся, но применить их не получится.",
                            color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                    }
                    if (strip != null) item {
                        PendingStrip(strip, appliedState, connected, applying, applyError, onApply)
                    }
                    if (saved.profiles.isEmpty()) item {
                        VariantPanel {
                            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                Text("Серверов нет", style = MaterialTheme.typography.titleMedium)
                                Text("Списки сохранятся, но не будут действовать, пока не выбран сервер.")
                                VariantPrimaryButton("Добавить сервер", onAddServer)
                            }
                        }
                    }
                    if (library.lists.isEmpty()) item {
                        VariantPanel {
                            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                Text("Списков пока нет", style = MaterialTheme.typography.titleMedium)
                                Text("Список — это домены, адреса и приложения, которые идут через один сервер.")
                                VariantPrimaryButton("Новый список", { add = true })
                            }
                        }
                    }
                    item {
                        Text("Списки действуют, пока включён раздельный режим. Применяйте изменения в Туннеле.",
                            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    items(library.lists, key = { it.id }) { list ->
                        ListCard(list, saved.profiles, applied?.lists?.find { it.id == list.id },
                            onOpen = { opened = list.id }, onServer = { serverFor = list },
                            onReplace = { opened = list.id; replaceOnOpen = true },
                            onEnabled = { enabled ->
                                conflictTitle = "Список нельзя включить"
                                pendingServer = null
                                serverFixes = emptyList()
                                model.setListEnabled(list.id, enabled)
                            },
                            onRename = { rename = list }, onDelete = { delete = list }, onClear = { clear = list })
                    }
                }
            }
        }
    }

    if (add) {
        var name by remember { mutableStateOf("") }
        AlertDialog(onDismissRequest = { add = false }, title = { Text("Новый список") },
            text = { Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("Название нужно только вам. Состав и сервер выберете в списке.")
                OutlinedTextField(name, { name = it.take(RoutingListsCodec.NAME_LENGTH) }, Modifier.fillMaxWidth(),
                    label = { Text("Название") }, singleLine = true)
            } },
            confirmButton = { TextButton(enabled = name.trim().isNotEmpty(), onClick = {
                add = false
                model.createList(name.trim(), onCreated = { opened = it })
            }) { Text("Создать") } },
            dismissButton = { TextButton({ add = false }) { Text("Отмена") } })
    }
    rename?.let { list ->
        var name by remember(list.id) { mutableStateOf(list.name) }
        AlertDialog(onDismissRequest = { rename = null }, title = { Text("Переименовать список") },
            text = { Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("Название нужно только вам. Состав и сервер не изменятся.")
                OutlinedTextField(name, { name = it.take(RoutingListsCodec.NAME_LENGTH) }, Modifier.fillMaxWidth(),
                    label = { Text("Название") }, singleLine = true)
            } },
            confirmButton = { TextButton(enabled = name.trim().isNotEmpty(), onClick = {
                rename = null
                model.renameList(list.id, name.trim())
            }) { Text("Сохранить") } },
            dismissButton = { TextButton({ rename = null }) { Text("Отмена") } })
    }
    delete?.let { list -> DeleteListDialog(list, library, saved.profiles, { delete = null }, {
        delete = null
        if (opened == list.id) opened = null
        model.deleteList(list.id)
    }) }
    clear?.let { list ->
        AlertDialog(onDismissRequest = { clear = null }, title = { Text("Очистить список «${list.name}»?") },
            text = { Text("Правила исчезнут, список и сервер останутся. Нажмите «Применить», чтобы изменения вступили в силу.") },
            confirmButton = { TextButton({ clear = null; model.clearList(list.id) }) { Text("Очистить") } },
            dismissButton = { TextButton({ clear = null }) { Text("Отмена") } })
    }
    serverFor?.let { list ->
        ServerPicker(list, saved.profiles, library, { serverFor = null }, { serverId ->
            serverFor = null
            conflictTitle = "Список нельзя переключить"
            pendingServer = list.id to serverId
            serverFixes = emptyList()
            model.setListServer(list.id, serverId)
        })
    }
    conflicts?.let { items ->
        // Composition conflicts are shown by the open composition form, which still has the input.
        if (opened == null || items.first().reason != ConflictReason.COMPOSITION) {
            ConflictDialog(items, saved.profiles, title = conflictTitle,
                onDismiss = { model.clearListConflicts(); pendingServer = null; serverFixes = emptyList() },
                onFix = { fix ->
                    val selected = pendingServer
                    if (selected == null) {
                        model.clearListConflicts()
                        model.setListEnabled(items.first().listId, true, fix)
                    } else {
                        val fixes = serverFixes + fix
                        model.setListServer(selected.first, selected.second, fixes) { update ->
                            if (update.conflicts.isEmpty()) {
                                pendingServer = null
                                serverFixes = emptyList()
                            } else {
                                serverFixes = fixes
                            }
                        }
                    }
                })
        }
    }
}

@Composable
private fun ListsHeader(onAdd: () -> Unit) {
    Column {
        Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).padding(horizontal = 16.dp),
            verticalAlignment = Alignment.CenterVertically) {
            Text("Списки", Modifier.weight(1f), style = MaterialTheme.typography.titleLarge,
                fontWeight = FontWeight.Bold)
            IconButton(onClick = onAdd, modifier = Modifier.semantics { contentDescription = "Новый список" }) {
                Text("＋", style = MaterialTheme.typography.titleLarge)
            }
        }
        HorizontalDivider()
    }
}

@Composable
private fun PendingStrip(state: PendingStripState, applied: AppliedState?, connected: Boolean,
    applying: Boolean, applyError: String, onApply: () -> Unit) {
    val clean = state.clean
    val appliedAt = applied?.at
    val label = when {
        clean -> if (appliedAt == null) "Применено" else "Применено в ${clock(appliedAt)}"
        !connected -> "Изменения вступят в силу после подключения"
        else -> "Есть неприменённые изменения"
    }
    Surface(Modifier.fillMaxWidth(), shape = RoundedCornerShape(12.dp),
        color = if (clean) MaterialTheme.colorScheme.primaryContainer else pendingBackground,
        border = BorderStroke(1.dp, if (clean) MaterialTheme.colorScheme.outlineVariant else pendingBorder)) {
        Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(label, Modifier.weight(1f), color = if (clean) MaterialTheme.colorScheme.onSurface else pendingColor,
                    style = MaterialTheme.typography.bodyMedium)
                if (!clean && connected) TextButton(onClick = onApply, enabled = state.showApply && !applying) {
                    Text(if (applying) "Применяем…" else "Применить")
                }
            }
            state.reason?.let {
                Text(it, color = pendingColor, style = MaterialTheme.typography.bodySmall)
            }
            if (applyError.isNotEmpty()) {
                Text(applyError, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
            }
        }
    }
}

@Composable
private fun ListCard(list: NamedList, profiles: List<ServerProfile>, applied: NamedList?,
    onOpen: () -> Unit, onServer: () -> Unit, onReplace: () -> Unit, onEnabled: (Boolean) -> Unit,
    onRename: () -> Unit, onDelete: () -> Unit, onClear: () -> Unit) {
    var menu by remember { mutableStateOf(false) }
    val pending = applied != null && contributionOf(list, profiles) != contributionOf(applied, profiles)
    VariantPanel {
        Column {
            Row(Modifier.fillMaxWidth().clickable(onClick = onOpen).padding(start = 12.dp, top = 10.dp, end = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.Top) {
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Text(list.name, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold,
                            maxLines = 2, overflow = TextOverflow.Ellipsis)
                        StatusChip(list, profiles)
                        if (pending) PendingChip()
                    }
                    Text(compositionSummary(list), color = MaterialTheme.colorScheme.onSurfaceVariant,
                        style = MaterialTheme.typography.bodyMedium)
                }
                Box {
                    TextButton(onClick = { menu = true },
                        modifier = Modifier.semantics { contentDescription = "Меню списка «${list.name}»" }) { Text("⋮") }
                    DropdownMenu(menu, { menu = false }) {
                        DropdownMenuItem(text = { Text("Добавить элементы…") }, onClick = { menu = false; onOpen() })
                        DropdownMenuItem(text = { Text("Редактировать список…") }, onClick = { menu = false; onReplace() })
                        DropdownMenuItem(text = { Text("Очистить список") }, onClick = { menu = false; onClear() })
                        DropdownMenuItem(text = { Text("Переименовать") }, onClick = { menu = false; onRename() })
                        DropdownMenuItem(text = { Text("Удалить список", color = MaterialTheme.colorScheme.error) },
                            onClick = { menu = false; onDelete() })
                    }
                }
            }
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).clickable(enabled = profiles.isNotEmpty(), onClick = onServer)
                .padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("Сервер", color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodyMedium)
                val serverId = list.serverId
                val unavailable = serverId != null && !usableServer(serverId, profiles)
                Text(if (serverId == null) "Сервер не выбран" else if (unavailable) "Сервер недоступен"
                    else serverName(serverId, profiles) ?: "Сервер недоступен", Modifier.weight(1f),
                    color = if (serverId == null || unavailable) pendingColor else MaterialTheme.colorScheme.onSurface,
                    style = MaterialTheme.typography.bodyMedium)
                Text("▾", Modifier.semantics { contentDescription = "Выбрать сервер" },
                    color = MaterialTheme.colorScheme.primary)
            }
            Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                Text(if (list.enabled) "Включён" else "Выключен", Modifier.weight(1f),
                    style = MaterialTheme.typography.bodyMedium)
                Switch(list.enabled, { onEnabled(it) },
                    enabled = list.serverId?.let { id -> usableServer(id, profiles) } == true)
            }
            Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 2.dp),
                verticalAlignment = Alignment.CenterVertically) {
                Text("Состав", Modifier.weight(1f), style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                TextButton(onClick = onOpen) { Text("Состав ›") }
            }
        }
    }
}

@Composable
private fun StatusChip(list: NamedList, profiles: List<ServerProfile>) {
    val serverId = list.serverId
    val (text, color) = when {
        serverId == null -> "Нет сервера" to pendingColor
        !usableServer(serverId, profiles) -> "Сервер недоступен" to MaterialTheme.colorScheme.error
        list.enabled -> "Действует" to Color(0xFF11603D)
        else -> "Черновик" to MaterialTheme.colorScheme.onSurfaceVariant
    }
    Surface(shape = RoundedCornerShape(999.dp), color = MaterialTheme.colorScheme.surface,
        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant)) {
        Text(text, Modifier.padding(horizontal = 7.dp, vertical = 2.dp), color = color,
            style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.SemiBold)
    }
}

@Composable
private fun PendingChip() {
    Surface(shape = RoundedCornerShape(999.dp), color = pendingBackground, border = BorderStroke(1.dp, pendingBorder)) {
        Text("не применено", Modifier.padding(horizontal = 7.dp, vertical = 2.dp), color = pendingColor,
            style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.SemiBold)
    }
}

@Composable
private fun ServerPicker(list: NamedList, profiles: List<ServerProfile>, library: RoutingLists,
    onDismiss: () -> Unit, onPick: (String?) -> Unit) {
    AlertDialog(onDismissRequest = onDismiss, title = { Text("Сервер списка «${list.name}»") },
        text = { Column(Modifier.heightIn(max = 440.dp).verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text("Состав не изменится", color = MaterialTheme.colorScheme.onSurfaceVariant)
            profiles.filterNot { it.requiresInvitation }.forEach { profile ->
                val owner = commonWith(list, profile.id, library)
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).clickable { onPick(profile.id) }
                    .padding(horizontal = 4.dp), verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    RadioButton(selected = list.serverId == profile.id, onClick = { onPick(profile.id) })
                    Column(Modifier.weight(1f)) {
                        Text(profile.name)
                        Text(if (owner == null) "свободно" else "${owner.second} общих элементов с «${owner.first}»",
                            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            }
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).clickable { onPick(null) }
                .padding(horizontal = 4.dp), verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                RadioButton(selected = list.serverId == null, onClick = { onPick(null) })
                Column { Text("Без сервера"); Text("список сохранится, но действовать не будет",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            }
        } },
        confirmButton = { TextButton(onClick = onDismiss) { Text("Готово") } })
}

@Composable
private fun ListComposition(saved: SavedSettings, library: RoutingLists, list: NamedList, applied: RoutingLists?,
    catalog: AppCatalogState, locked: Boolean, applying: Boolean,
    onBack: () -> Unit, startReplace: Boolean, onReplaceStarted: () -> Unit, onServer: () -> Unit,
    onReloadApps: () -> Unit, model: MigaViewModel) {
    var tabName by rememberSaveable(list.id) { mutableStateOf(RouteTab.DOMAINS.name) }
    val tab = RouteTab.valueOf(tabName)
    var search by rememberSaveable(list.id) { mutableStateOf("") }
    var input by remember(list.id, tab) { mutableStateOf("") }
    var selected by remember(list.id, tab) { mutableStateOf(emptySet<String>()) }
    var edit by remember { mutableStateOf<String?>(null) }
    var picker by remember { mutableStateOf(false) }
    var replace by remember { mutableStateOf(false) }
    var pendingReplace by remember { mutableStateOf<List<String>?>(null) }
    var pendingOperation by remember { mutableStateOf<PendingListOperation?>(null) }
    var compositionStatus by remember { mutableStateOf("") }
    var manual by remember(list.id, tab) { mutableStateOf(false) }
    LaunchedEffect(startReplace) {
        if (startReplace) {
            replace = true
            onReplaceStarted()
        }
    }
    val own = entries(list, tab)
    val owners = remember(library, list.id, tab) { ownersFor(library, list.id, tab) }
    val parsed = remember(input, tab, own, owners) { ListInput.parse(tab, input, own, owners) }
    val visible = own.filter { it.contains(search.trim(), ignoreCase = true) }
    val checked = selected.intersect(visible.toSet())
    val localConflicts by model.listConflicts.collectAsStateWithLifecycle()
    val compositionConflict = localConflicts?.takeIf { it.firstOrNull()?.reason == ConflictReason.COMPOSITION }
    val pending = applied != null &&
        contributionOf(list, saved.profiles) != contributionOf(applied.lists.find { it.id == list.id }, saved.profiles)

    Column(Modifier.fillMaxSize()) {
        Header("Состав · ${list.name}", onBack = onBack)
        LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(horizontal = 16.dp, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)) {
            item {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    StatusChip(list, saved.profiles)
                    if (pending) PendingChip()
                    val boundServer = list.serverId
                    Text(if (boundServer == null) "Сервер не выбран"
                        else if (!usableServer(boundServer, saved.profiles)) "Сервер недоступен"
                        else serverName(boundServer, saved.profiles) ?: "Сервер недоступен",
                        Modifier.weight(1f), color = if (boundServer == null) pendingColor else MaterialTheme.colorScheme.onSurfaceVariant)
                    TextButton(onClick = onServer) { Text("Сервер") }
                }
                Text("Приоритет: приложение → IP → домен", style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                Text("До ${RoutingListsCodec.MAX_ENTRIES} элементов на категорию", style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            item {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    listOf(RouteTab.DOMAINS, RouteTab.IP, RouteTab.APPS).forEach { item ->
                        val count = entries(list, item).size
                        FilterChip(selected = tab == item, onClick = { tabName = item.name; selected = emptySet() },
                            label = { Text("${tabTitle(item)} · $count") })
                    }
                }
                OutlinedTextField(search, { search = it }, Modifier.fillMaxWidth(), singleLine = true,
                    label = { Text("Поиск по составу") })
            }
            item {
                VariantPanel {
                    Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text("Добавить ${when (tab) { RouteTab.APPS -> "приложения"; RouteTab.IP -> "адреса"; else -> "домены" }}",
                            style = MaterialTheme.typography.titleMedium)
                        if (tab == RouteTab.APPS) {
                            VariantPrimaryButton("Добавить приложения", { picker = true }, enabled = !locked)
                            TextButton({ manual = !manual }) { Text(if (manual) "Скрыть ручной ввод" else "Ввести имя пакета вручную") }
                        }
                        if (tab != RouteTab.APPS || manual) {
                            OutlinedTextField(input, { input = it.take(65536) }, Modifier.fillMaxWidth(),
                                label = { Text(when (tab) { RouteTab.APPS -> "Имя пакета Android"; RouteTab.IP -> "Адрес, CIDR или диапазон"; else -> "Домен или *.example.org" }) },
                                supportingText = { Text(when (tab) {
                                    RouteTab.APPS -> "По одному в строке"
                                    RouteTab.IP -> "По одному адресу в строке; служебные диапазоны исключены"
                                    else -> "По одному в строке; *.example.com — вместе с поддоменами"
                                }) }, minLines = 2, maxLines = 5)
                            if (parsed.parsed > 0 || parsed.errors > 0) {
                                Text(parsed.summary(), style = MaterialTheme.typography.bodySmall)
                                parsed.lines.filter { it.error != null }.take(3).forEach { line ->
                                    Text("строка ${line.line} · ${line.raw} — ${line.error}", color = MaterialTheme.colorScheme.error,
                                        style = MaterialTheme.typography.bodySmall)
                                }
                                parsed.lines.filter { it.normalized != null && it.raw != it.normalized }.take(3).forEach { line ->
                                    Text("строка ${line.line} → ${line.normalized}" +
                                        (line.note?.let { " — $it" } ?: ""), style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                                if (parsed.duplicates > 0) Text("Повторов: ${parsed.duplicates} — объединены",
                                    style = MaterialTheme.typography.bodySmall)
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                Button(enabled = !locked && parsed.lines.any { it.normalized != null }, onClick = {
                                    val values = parsed.lines.mapNotNull { it.normalized }.toSet()
                                    model.addListEntries(list.id, tab, values) { update ->
                                        if (update.conflicts.isEmpty()) {
                                            input = ""
                                            pendingOperation = null
                                            compositionStatus = ""
                                        } else pendingOperation = PendingListOperation.Add(tab, values)
                                    }
                                }) { Text("Добавить ${parsed.added}") }
                                TextButton(onClick = { input = "" }, enabled = input.isNotEmpty()) { Text("Очистить поле") }
                            }
                        }
                    }
                }
            }
            item {
                Text("В списке ${own.size} · выбрано ${checked.size}", style = MaterialTheme.typography.titleSmall)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                    TextButton(onClick = { selected = if (checked.size == visible.size) emptySet() else visible.toSet() }) {
                        Text(if (checked.size == visible.size && visible.isNotEmpty()) "Снять выделение" else "Выбрать все")
                    }
                    TextButton(enabled = checked.isNotEmpty() && !locked, onClick = {
                        model.removeListEntries(list.id, tab, checked)
                        selected = emptySet()
                    }) { Text("Удалить выбранные (${checked.size})") }
                    TextButton(enabled = own.isNotEmpty() && !locked, onClick = {
                        model.removeListEntries(list.id, tab, own.toSet())
                        selected = emptySet()
                    }) { Text("Удалить все правила этого типа (${own.size})") }
                }
            }
            item { Text("Правила · в списке ${own.size}", style = MaterialTheme.typography.titleSmall) }
            if (compositionStatus.isNotEmpty()) item {
                Text(compositionStatus, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    style = MaterialTheme.typography.bodySmall)
            }
            if (visible.isEmpty()) item {
                Text(if (search.isNotBlank()) "Ничего не найдено" else "Правил пока нет",
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            items(visible, key = { it }) { value ->
                val owner = owners[ListInput.key(tab, value)]
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp), verticalAlignment = Alignment.CenterVertically) {
                    Checkbox(value in checked, onCheckedChange = {
                        selected = if (value in checked) checked - value else checked + value
                    })
                    if (tab == RouteTab.APPS) RouteAppIcon(value)
                    Column(Modifier.weight(1f).clickable { edit = value }) {
                        Text(value, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        if (tab == RouteTab.IP && value.contains(':')) {
                            Text("не маршрутизируется", style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        if (owner != null) Text("уже в «$owner» · дубль допустим", style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            }
            item {
                HorizontalDivider()
                VariantPrimaryButton("Готово", onBack)
            }
        }
    }

    if (picker) {
        AppPickerDialog(list, library, catalog, locked, onDismiss = { picker = false }, onReload = onReloadApps) { values ->
            model.addListEntries(list.id, RouteTab.APPS, values) { update ->
                if (update.conflicts.isEmpty()) {
                    picker = false
                    pendingOperation = null
                    compositionStatus = ""
                } else pendingOperation = PendingListOperation.Add(RouteTab.APPS, values)
            }
        }
    }
    compositionConflict?.let { items ->
        ConflictDialog(items, saved.profiles, title = "Состав не сохранён",
            onDismiss = { model.clearListConflicts(); pendingOperation = null },
            onFix = { _ -> },
            onCompositionRetry = {
                val operation = pendingOperation
                if (operation != null) {
                    model.clearListConflicts()
                    when (operation) {
                    is PendingListOperation.Add -> {
                        val before = entries(list, operation.tab).size
                        model.addListEntries(list.id, operation.tab, operation.values, skipConflicting = true) { update ->
                            if (update.conflicts.isEmpty()) {
                                pendingOperation = null
                                val updated = update.lists.lists.find { it.id == list.id }
                                val after = updated?.let { entries(it, operation.tab).size } ?: before
                                if (after > before) {
                                    input = ""
                                    compositionStatus = "Добавлено ${after - before}, совпадающие пропущены."
                                } else {
                                    compositionStatus = "Все элементы уже есть в других списках. Ничего не добавлено."
                                }
                            }
                        }
                    }
                    is PendingListOperation.Replace -> {
                        model.replaceListHosts(list.id, operation.values, skipConflicting = true) { update ->
                            if (update.conflicts.isEmpty()) {
                                pendingOperation = null
                                compositionStatus = "Состав заменён, совпадающие элементы пропущены."
                            }
                        }
                    }
                    is PendingListOperation.Edit -> {
                        model.replaceListEntry(list.id, operation.tab, operation.old, operation.new,
                            skipConflicting = true) { update ->
                            if (update.conflicts.isEmpty()) {
                                pendingOperation = null
                                compositionStatus = "Изменения сохранены."
                            }
                        }
                    }
                }
                }
            })
    }
    edit?.let { old ->
        var value by remember(old) { mutableStateOf(old) }
        AlertDialog(onDismissRequest = { edit = null }, title = { Text("Изменить правило") },
            text = { OutlinedTextField(value, { value = it }, Modifier.fillMaxWidth(),
                label = { Text(if (tab == RouteTab.APPS) "Имя пакета Android" else if (tab == RouteTab.IP) "Адрес или диапазон" else "Домен") }, singleLine = true) },
            confirmButton = { TextButton(enabled = value.trim().isNotEmpty() && value != old, onClick = {
                edit = null
                model.replaceListEntry(list.id, tab, old, value.trim(), onDone = { update ->
                    if (update.conflicts.isEmpty()) {
                        pendingOperation = null
                        compositionStatus = "Изменения сохранены."
                    } else pendingOperation = PendingListOperation.Edit(tab, old, value.trim())
                })
            }) { Text("Сохранить") } },
            dismissButton = { TextButton({ edit = null }) { Text("Отмена") } })
    }
    if (replace) {
        val prefill = (list.entries.ipv4 + list.entries.ipv6 + list.entries.domains).joinToString("\n")
        var text by remember(list.id) { mutableStateOf(prefill) }
        AlertDialog(onDismissRequest = { replace = false }, title = { Text("Редактировать список") },
            text = { Column(Modifier.heightIn(max = 460.dp).verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("Домены и адреса — по одному в строке. Приложения здесь не меняются.")
                OutlinedTextField(text, { text = it }, Modifier.fillMaxWidth().heightIn(min = 180.dp), minLines = 6, maxLines = 10)
                Text("Замена целиком: поле предзаполнено текущим составом. Дубли между списками допустимы — проверим при включении.",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            } },
            confirmButton = { TextButton(onClick = {
                replace = false
                pendingReplace = text.split('\n').map { it.trim() }.filter { it.isNotEmpty() }
            }) { Text("Проверить замену") } },
            dismissButton = { TextButton({ replace = false }) { Text("Отмена") } })
    }
    pendingReplace?.let { values ->
        val current = (list.entries.ipv4 + list.entries.ipv6 + list.entries.domains).toSet()
        val added = values.toSet() - current
        val removed = current - values.toSet()
        AlertDialog(onDismissRequest = { pendingReplace = null }, title = { Text("Заменить состав списка?") },
            text = { Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("Было ${current.size} · станет ${values.toSet().size}. Удалить ${removed.size} · добавить ${added.size}.")
                added.take(3).forEach { Text("+ $it") }
                removed.take(3).forEach { Text("− $it") }
                Text("Строки, которых нет в поле, удалятся из списка. Приложения не изменятся.",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            } },
            confirmButton = { TextButton(onClick = {
                pendingReplace = null
                model.replaceListHosts(list.id, values, onDone = { update ->
                    if (update.conflicts.isEmpty()) {
                        pendingOperation = null
                        compositionStatus = "Состав заменён."
                    } else pendingOperation = PendingListOperation.Replace(values)
                })
            }) { Text("Заменить состав") } },
            dismissButton = { TextButton({ pendingReplace = null }) { Text("Отмена") } })
    }
}

@Composable
private fun AppPickerDialog(list: NamedList, library: RoutingLists, catalog: AppCatalogState, locked: Boolean,
    onDismiss: () -> Unit, onReload: () -> Unit, onAdd: (Set<String>) -> Unit) {
    var filter by remember { mutableStateOf("") }
    var picks by remember { mutableStateOf(emptySet<String>()) }
    var manual by remember { mutableStateOf(false) }
    var manualText by remember { mutableStateOf("") }
    var assignedOnly by remember { mutableStateOf(false) }
    val own = list.entries.apps.toSet()
    val ownerOf = remember(library, list.id) {
        buildMap {
            for (other in library.lists) {
                if (other.id == list.id) continue
                for (value in other.entries.apps) putIfAbsent(value, other.name)
            }
        }
    }
    val available = catalog.apps.map { it.first }
        .filter { it !in own && it.contains(filter.trim(), true) && (!assignedOnly || it in ownerOf) }
    val chosen = picks.intersect(available.toSet())
    AlertDialog(onDismissRequest = onDismiss, title = { Text("Добавить приложения") },
        text = { Column(Modifier.heightIn(max = 480.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text("Список «${list.name}» · установлено ${catalog.apps.size}", style = MaterialTheme.typography.bodySmall)
            OutlinedTextField(filter, { filter = it; picks = emptySet() }, Modifier.fillMaxWidth(), singleLine = true,
                label = { Text("Поиск по названию или package name") })
            FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                FilterChip(selected = !assignedOnly, onClick = { assignedOnly = false; picks = emptySet() },
                    label = { Text("Все доступные") })
                FilterChip(selected = assignedOnly, onClick = { assignedOnly = true; picks = emptySet() },
                    label = { Text("Назначенные") })
            }
            FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                TextButton(onClick = { picks = available.toSet() }) { Text("Выбрать все") }
                TextButton(onClick = { picks = emptySet() }) { Text("Снять выделение") }
            }
            Text("Найдено ${available.size} · выбрано ${chosen.size}", style = MaterialTheme.typography.bodySmall)
            if (catalog.loading) Text("Загрузка приложений…")
            if (catalog.error) {
                Text("Не удалось загрузить приложения. Состав списка не изменился.")
                TextButton(onClick = onReload) { Text("Повторить") }
            }
            LazyColumn(Modifier.heightIn(max = 250.dp)) {
                items(available, key = { it }) { value ->
                    val owner = ownerOf[value]
                    Row(Modifier.fillMaxWidth().heightIn(min = 48.dp), verticalAlignment = Alignment.CenterVertically) {
                        Checkbox(value in chosen, onCheckedChange = {
                            picks = if (value in chosen) chosen - value else chosen + value
                        })
                        RouteAppIcon(value)
                        Column(Modifier.weight(1f).padding(start = 8.dp)) {
                            Text(catalog.apps.firstOrNull { it.first == value }?.second ?: value)
                            Text(value, style = MaterialTheme.typography.bodySmall)
                            if (owner != null) Text("уже в «$owner» · дубль допустим",
                                style = MaterialTheme.typography.bodySmall, color = pendingColor)
                        }
                    }
                }
            }
            TextButton({ manual = !manual }) { Text(if (manual) "Скрыть ручной ввод" else "Ввести имя пакета вручную") }
            if (manual) OutlinedTextField(manualText, { manualText = it }, Modifier.fillMaxWidth(), singleLine = true,
                label = { Text("Имя пакета") })
        } },
        confirmButton = { TextButton(enabled = !locked && (chosen.isNotEmpty() || manualText.trim().isNotEmpty()), onClick = {
            val manualValues = manualText.split('\n', ',', ';').map { it.trim() }.filter { it.isNotEmpty() }.toSet()
            onAdd(chosen + manualValues)
        }) { Text("Добавить (${chosen.size + manualText.split('\n', ',', ';').count { it.trim().isNotEmpty() }})") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Отмена") } })
}

@Composable
private fun ConflictDialog(conflicts: List<ListConflict>, profiles: List<ServerProfile>, title: String,
    onDismiss: () -> Unit, onFix: (ListConflictFix) -> Unit, onCompositionRetry: (() -> Unit)? = null) {
    val first = conflicts.first()
    val composition = first.reason == ConflictReason.COMPOSITION
    val effectiveTitle = if (composition) "Состав не сохранён" else title
    AlertDialog(onDismissRequest = onDismiss, title = { Text(effectiveTitle) },
        text = { Column(Modifier.heightIn(max = 480.dp).verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(8.dp)) {
            if (composition) {
                val server = serverName(first.serverId, profiles) ?: "без сервера"
                Text("В списке «${first.listName}» есть элементы, которые уже идут через «$server» " +
                    "в списке «${first.otherName}»: ${first.examples()}. Один элемент не может идти сразу на два сервера.")
                if (first.exact) {
                    TextButton(onClick = {
                        if (onCompositionRetry != null) onCompositionRetry()
                        else onFix(ListConflictFix.RemoveCommon(first.otherListId))
                    }) {
                        Text("Убрать совпадающие элементы", fontWeight = FontWeight.Bold)
                    }
                } else {
                    Text("Пересекающиеся диапазоны нельзя разделить автоматически — измените состав вручную.",
                        color = pendingColor, style = MaterialTheme.typography.bodySmall)
                }
            } else {
                Text(conflictSummary(conflicts, profiles))
                Text(first.examples(), style = MaterialTheme.typography.bodySmall)
                if (first.otherServerId != null) {
                    val otherServer = first.otherServerId!!
                    TextButton(onClick = { onFix(ListConflictFix.MoveServer(otherServer)) }) {
                        Column(Modifier.fillMaxWidth()) {
                            Text("Сменить сервер на «${serverName(otherServer, profiles)}»", fontWeight = FontWeight.Bold)
                            Text("тогда списки идут на один сервер и не мешают друг другу",
                                style = MaterialTheme.typography.bodySmall)
                        }
                    }
                }
                TextButton(onClick = { onFix(ListConflictFix.DisableOther(first.otherListId)) }) {
                    Column(Modifier.fillMaxWidth()) {
                        Text("Выключить «${first.otherName}»", fontWeight = FontWeight.Bold)
                        Text("он останется, но перестанет действовать", style = MaterialTheme.typography.bodySmall)
                    }
                }
                if (first.exact) {
                    TextButton(onClick = { onFix(ListConflictFix.RemoveCommon(first.otherListId)) }) {
                        Column(Modifier.fillMaxWidth()) {
                            Text("Убрать ${first.count} общих элементов из этого списка", fontWeight = FontWeight.Bold)
                            Text("они останутся в «${first.otherName}»", style = MaterialTheme.typography.bodySmall)
                        }
                    }
                } else {
                    Text("Пересекающиеся диапазоны нельзя разделить автоматически — измените состав вручную.",
                        color = pendingColor, style = MaterialTheme.typography.bodySmall)
                }
            }
        } },
        confirmButton = { TextButton(onClick = onDismiss) { Text("Отмена") } })
}

@Composable
private fun DeleteListDialog(list: NamedList, library: RoutingLists, profiles: List<ServerProfile>,
    onDismiss: () -> Unit, onConfirm: () -> Unit) {
    val apps = list.entries.apps.size
    val ipv4 = list.entries.ipv4.size
    val ipv6 = list.entries.ipv6.size
    val domains = list.entries.domains.size
    val only = list.serverId != null && library.lists.count { it.serverId == list.serverId && it.id != list.id } == 0
    val serverLabel = if (list.serverId == null) "не выбран"
        else serverName(list.serverId, profiles) ?: "недоступен"
    AlertDialog(onDismissRequest = onDismiss, title = { Text("Удалить список «${list.name}»?") },
        text = { Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text("В нём ${plural(domains, "домен", "домена", "доменов")}, " +
                "${plural(ipv4 + ipv6, "адрес", "адреса", "адресов")} и " +
                "${plural(apps, "приложение", "приложения", "приложений")}. Правила исчезнут, сервер " +
                "«$serverLabel» останется.")
            if (list.enabled) Text(if (list.serverId == null)
                "Список действует: его правила перестанут действовать."
            else "Список действует: его адреса перестанут идти через «$serverLabel».")
            if (only) Text("Это единственный список на сервере «$serverLabel» — сервер останется без правил.")
        } },
        confirmButton = { TextButton(onClick = onConfirm) { Text("Удалить", color = MaterialTheme.colorScheme.error) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Отмена") } })
}

private fun entries(list: NamedList, tab: RouteTab): List<String> = when (tab) {
    RouteTab.APPS -> list.entries.apps
    RouteTab.IP -> list.entries.ipv4 + list.entries.ipv6
    RouteTab.DOMAINS -> list.entries.domains
}

private fun ownersFor(library: RoutingLists, selfId: String, tab: RouteTab): Map<String, String> {
    val result = mutableMapOf<String, String>()
    for (other in library.lists) {
        if (other.id == selfId) continue
        for (value in entries(other, tab)) {
            val key = ListInput.key(tab, value) ?: continue
            if (key !in result) result[key] = other.name
        }
    }
    return result
}

private fun commonWith(list: NamedList, serverId: String, library: RoutingLists): Pair<String, Int>? {
    var best: Pair<String, Int>? = null
    for (other in library.lists) {
        if (other.id == list.id || !other.enabled || other.serverId == null || other.serverId == serverId) continue
        var count = 0
        for (tab in RouteTab.entries) {
            val mine = entries(list, tab).mapNotNull { ListInput.key(tab, it) }.toSet()
            val theirs = entries(other, tab).mapNotNull { ListInput.key(tab, it) }.toSet()
            count += (mine intersect theirs).size
        }
        if (count > 0 && (best == null || count > best!!.second)) best = other.name to count
    }
    return best
}

private fun compositionSummary(list: NamedList): String {
    val domains = list.entries.domains.size
    val addresses = list.entries.ipv4.size + list.entries.ipv6.size
    val apps = list.entries.apps.size
    return buildList {
        if (domains > 0) add("$domains ${plural(domains, "домен", "домена", "доменов")}")
        if (addresses > 0) add("$addresses ${plural(addresses, "адрес", "адреса", "адресов")}")
        if (apps > 0) add("$apps ${plural(apps, "приложение", "приложения", "приложений")}")
    }.joinToString(" · ").ifEmpty { "Состав пуст" }
}

private fun tabTitle(tab: RouteTab): String = when (tab) {
    RouteTab.APPS -> "Приложения"
    RouteTab.IP -> "Адреса"
    RouteTab.DOMAINS -> "Домены"
}

private fun serverName(id: String?, profiles: List<ServerProfile>): String? =
    id?.let { profileId -> profiles.find { it.id == profileId }?.name }

private fun usableServer(id: String, profiles: List<ServerProfile>): Boolean =
    profiles.any { it.id == id && !it.requiresInvitation }

private fun clock(at: Long?): String =
    if (at == null) "—" else SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date(at))

private fun plural(n: Int, one: String, few: String, many: String): String {
    val mod100 = n % 100
    val mod10 = n % 10
    return when {
        mod100 in 11..14 -> many
        mod10 == 1 -> one
        mod10 in 2..4 -> few
        else -> many
    }
}
