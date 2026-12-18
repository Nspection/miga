package org.miga.android

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog

internal fun matchingServerOptions(choices: Map<String, String>, query: String): List<Map.Entry<String, String>> {
    val search = query.trim()
    return choices.entries.filter { it.value.contains(search, ignoreCase = true) }
}

@Composable
private fun RoutingPicker(title: String, choices: Map<String, String>, current: String?, dismiss: () -> Unit,
    extra: (@Composable () -> Unit)? = null, pick: (String) -> Unit) {
    var query by rememberSaveable { mutableStateOf("") }
    val options = remember(choices, query) { matchingServerOptions(choices, query) }
    Dialog(onDismissRequest = dismiss) {
        Surface(shape = MaterialTheme.shapes.large) {
            Column(Modifier.fillMaxWidth().padding(16.dp)) {
                Text(title, style = MaterialTheme.typography.titleMedium, maxLines = 2, overflow = TextOverflow.Ellipsis)
                OutlinedTextField(query, { query = it }, Modifier.fillMaxWidth(), singleLine = true,
                    label = { Text("Поиск сервера") })
                key(query) {
                    LazyColumn(Modifier.fillMaxWidth().weight(1f, fill = false).heightIn(max = 240.dp)) {
                        if (options.isEmpty()) item { Text("Сервер не найден", Modifier.padding(vertical = 12.dp)) }
                        items(options, key = { it.key }) { (id, name) ->
                            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).selectable(id == current, role = Role.Button) {
                                dismiss()
                                if (id != current) pick(id)
                            }, verticalAlignment = Alignment.CenterVertically) {
                                Text(name, Modifier.weight(1f))
                                if (id == current) Text("✓", color = MaterialTheme.colorScheme.primary)
                            }
                        }
                    }
                }
                extra?.invoke()
                TextButton(dismiss, Modifier.align(Alignment.End)) { Text("Отмена") }
            }
        }
    }
}

@Composable
internal fun RoutingSearch(search: String, query: (String) -> Unit, filters: Map<String, String>,
    selected: String, setFilter: (String) -> Unit) {
    var open by rememberSaveable { mutableStateOf(false) }
    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        OutlinedTextField(search, query, Modifier.weight(1f), singleLine = true,
            label = { Text("Название или правило") }, trailingIcon = {
                if (search.isNotEmpty()) IconButton({ query("") },
                    Modifier.semantics { contentDescription = "Очистить поиск" }) { Text("×") }
            })
        IconButton({ open = true }, Modifier.size(48.dp)) {
            Icon(painterResource(R.drawable.ic_filter), "Фильтр списков")
        }
    }
    if (selected != ALL_LISTS) {
        val name = filters.getValue(selected)
        InputChip(true, { setFilter(ALL_LISTS) }, { Text(name, maxLines = 2, overflow = TextOverflow.Ellipsis) },
            Modifier.semantics { contentDescription = "Сбросить фильтр · $name" }, trailingIcon = { Text("×") })
    }
    if (open) RoutingPicker("Показать списки", filters, selected, { open = false }, pick = setFilter)
}

@Composable
internal fun RoutingCard(row: RoutingRow, labels: Map<String, String>, locked: Boolean, canToggle: Boolean,
    available: Map<String, String>, toggle: (Boolean) -> Unit, assign: (String, Boolean) -> Unit,
    edit: () -> Unit, update: () -> Unit, delete: () -> Unit) {
    val list = row.list
    val server = row.server
    val name = if (row.manual) "Ручной список" else list.name
    val title = if (server == null) name else "$name · ${labels.getValue(server.id)}"
    var open by rememberSaveable { mutableStateOf(false) }
    var adding by rememberSaveable { mutableStateOf(false) }
    Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).then(
        if (server == null) Modifier else Modifier.toggleable(row.active, enabled = canToggle, role = Role.Switch,
            onValueChange = toggle).semantics { contentDescription = "Активность · $title" }
    ).padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(1f)) {
            Text(name, style = MaterialTheme.typography.titleMedium)
            val origin = when {
                row.manual -> "Ручной"
                list.source.isEmpty() -> "На устройстве"
                else -> "Каталог · v${list.version}"
            }
            Text("$origin · Правил ${list.count}", style = MaterialTheme.typography.bodySmall)
            if (server?.enabled == false) Text("Сервер выключен", style = MaterialTheme.typography.bodySmall)
        }
        if (server != null) Switch(row.active, null, enabled = canToggle)
    }
    Row(Modifier.fillMaxWidth().padding(start = 12.dp), verticalAlignment = Alignment.CenterVertically) {
        if (row.manual) Text(labels.getValue(requireNotNull(server).id), Modifier.weight(1f))
        else {
            val enabled = !locked && (server != null || available.isNotEmpty())
            Row(Modifier.weight(1f).heightIn(min = 48.dp).clickable(enabled, role = Role.Button,
                onClickLabel = "Выбрать сервер для «${list.name}»") { open = true },
                verticalAlignment = Alignment.CenterVertically) {
                Text(server?.let { labels.getValue(it.id) } ?: "Назначить сервер", Modifier.weight(1f, fill = false),
                    color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.labelLarge,
                    maxLines = 2, overflow = TextOverflow.Ellipsis)
                Icon(painterResource(R.drawable.ic_chevron_down), null, Modifier.size(18.dp), tint = MaterialTheme.colorScheme.primary)
            }
            if (open && enabled) {
                fun close() { open = false; adding = false }
                val addAnother = adding
                val choices = if (addAnother) available - requireNotNull(server).id else available + (FREE_LISTS to "Без назначения")
                key(adding) {
                    RoutingPicker(if (adding) "Ещё один сервер" else "${list.name} · Сервер", choices,
                        if (adding) null else server?.id ?: FREE_LISTS, ::close, extra = {
                            if (!adding && server != null && available.size > 1)
                                TextButton({ adding = true }) { Text("＋ Ещё один сервер") }
                        }) { id -> assign(id, addAnother) }
                }
            }
        }
        if (list.source.isNotEmpty()) IconButton(update, Modifier.size(48.dp), enabled = !locked) {
            Icon(painterResource(R.drawable.ic_refresh), "Обновить список · $title")
        }
        IconButton(edit, Modifier.size(48.dp), enabled = !locked) {
            Icon(painterResource(R.drawable.ic_edit), if (row.manual) "Открыть · $title" else "Изменить список · $title")
        }
        if (!row.manual) IconButton(delete, Modifier.size(48.dp), enabled = !locked) {
            Icon(painterResource(R.drawable.ic_trash), "Удалить список «$title» с устройства",
                tint = if (locked) LocalContentColor.current else MaterialTheme.colorScheme.error)
        }
    }
}
