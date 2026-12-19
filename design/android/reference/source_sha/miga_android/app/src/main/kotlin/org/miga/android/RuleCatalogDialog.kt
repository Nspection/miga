package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

internal fun CatalogBatch.actionLabel(): String {
    val additions = changes.count { it.before == null }
    val updates = changes.count { it.before != null && it.before != it.after }
    return when {
        additions == 0 -> "Обновить ($updates)"
        updates == 0 -> "Добавить ($additions)"
        else -> "Добавить ($additions) и обновить ($updates)"
    }
}

@Composable
internal fun CatalogDialog(saved: SavedSettings, before: RuleList?, dismiss: () -> Unit,
    save: (CatalogBatch, (String) -> Unit) -> Unit) {
    val context = LocalContext.current
    val source = before?.source ?: context.rulesSource()
    val browser = remember(context, source) { CatalogBrowser(context) }
    DisposableEffect(browser) { onDispose { browser.close() } }
    var search by rememberSaveable { mutableStateOf("") }
    var query by rememberSaveable { mutableStateOf("") }
    var page by rememberSaveable { mutableIntStateOf(1) }
    var reload by remember { mutableIntStateOf(0) }
    var selected by rememberSaveable(source) { mutableStateOf(longArrayOf()) }
    val selection = remember(selected) { selected.toSet() }
    var preview by remember { mutableStateOf(before?.let { setOf(it.remoteId) }) }
    var saving by remember { mutableStateOf(false) }
    var error by remember(preview, reload) { mutableStateOf<String?>(null) }
    var batch by remember(preview, reload) { mutableStateOf<CatalogBatch?>(null) }
    var rows by remember { mutableStateOf(emptyList<CatalogItem>()) }
    var loading by remember { mutableStateOf(true) }
    var progress by remember(preview, reload) { mutableIntStateOf(0) }

    LaunchedEffect(browser, preview, reload) {
        val ids = preview
        loading = true
        try {
            if (ids == null) {
                rows = emptyList()
                rows = RuleCatalog.load(browser, source, query, page).distinctBy { it.id }
            } else {
                batch = withContext(Dispatchers.Default) {
                    saved.prepareCatalog(source, ids, before != null) { id ->
                        // Preview never requests a receipt or starts device attribution.
                        val item = RuleCatalog.load(browser, source, id = id, importing = false).singleOrNull()
                        requireNotNull(item) { "Список недоступен" }
                        withContext(Dispatchers.Main) { progress++ }
                        item
                    }
                }
            }
        } catch (e: CancellationException) { throw e }
        catch (e: Exception) { error = e.message ?: "Источник недоступен" }
        finally { loading = false }
    }
    fun back() {
        if (saving) return
        if (before == null && preview != null) preview = null else dismiss()
    }
    Dialog(onDismissRequest = ::back, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        val focus = LocalFocusManager.current
        fun request(nextPage: Int, nextQuery: String = query) {
            if (loading) return
            loading = true
            focus.clearFocus()
            query = nextQuery
            page = nextPage
            reload++
        }
        fun find() = request(1, search.trim())
        Surface(Modifier.imePadding().padding(8.dp).widthIn(max = 680.dp).heightIn(max = 720.dp).fillMaxWidth(),
            shape = MaterialTheme.shapes.extraLarge) {
            Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp)) {
                Text(when {
                    before != null -> "Обновление списка"
                    preview != null -> "Просмотр изменений"
                    else -> "Списки из каталога"
                }, style = MaterialTheme.typography.titleLarge)
                val prepared = batch
                val ids = preview
                if (ids == null) {
                    val copies = remember(rows, source, saved.library) {
                        rows.associate { it.id to saved.library.localCopy(source, it.id) }
                    }
                    val available = remember(rows, source, saved.library) { saved.library.selectableIds(source, rows) }
                    key(reload) {
                        LazyColumn(Modifier.weight(1f)) {
                            item {
                                Text(source, style = MaterialTheme.typography.bodySmall)
                                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                    OutlinedTextField(search, { search = it.take(100) }, Modifier.weight(1f),
                                        label = { Text("Поиск") }, singleLine = true,
                                        keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
                                        keyboardActions = KeyboardActions(onSearch = { find() }))
                                    FilledTonalButton(::find, enabled = !loading) { Text("Найти") }
                                }
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Text("Страница $page", Modifier.weight(1f))
                                    TextButton({ request(page - 1) }, enabled = page > 1 && !loading) { Text("Назад") }
                                    TextButton({ request(page + 1) }, enabled = !loading && rows.size == 20) { Text("Далее") }
                                }
                                if (loading) Text("Загрузка…")
                                error?.let {
                                    Text(it, color = MaterialTheme.colorScheme.error)
                                    TextButton({ request(page) }) { Text("Повторить") }
                                }
                                if (!loading && error == null && rows.isEmpty()) Text("Ничего не найдено")
                                if (!loading && rows.isNotEmpty()) {
                                    CatalogCheck(available.isNotEmpty() && selection.containsAll(available), available.isNotEmpty(), {
                                        focus.clearFocus()
                                        selected = selection.togglePage(available, it).toLongArray()
                                    }) { Text("Вся страница · ${selection.count { it in available }} из ${available.size}") }
                                }
                            }
                            if (!loading) items(rows, key = { it.id }) { item ->
                                val local = copies[item.id]
                                HorizontalDivider()
                                CatalogCheck(item.id in selection, item.id in selection || item.selectable(local), {
                                    focus.clearFocus()
                                    selected = selection.togglePage(setOf(item.id), it).toLongArray()
                                }) {
                                    Text(item.name, style = MaterialTheme.typography.titleMedium)
                                    Text("${item.author} · ${item.platformLabel}", style = MaterialTheme.typography.bodySmall)
                                    Text(when {
                                        local == null -> "Добавить · v${item.version}"
                                        item.selectable(local) -> "Обновить · v${local.version} → v${item.version}"
                                        else -> "Уже добавлен · v${local.version}"
                                    }, style = MaterialTheme.typography.labelLarge)
                                }
                            }
                        }
                    }
                    Text("Выбрано · ${selection.size}. Новые списки появятся без назначения на сервер.",
                        style = MaterialTheme.typography.bodySmall)
                } else {
                    LazyColumn(Modifier.weight(1f)) {
                        item {
                            Text(source, style = MaterialTheme.typography.bodySmall)
                            if (loading) Text("Загрузка · $progress из ${ids.size}")
                            error?.let {
                                Text(it, color = MaterialTheme.colorScheme.error)
                                TextButton({ reload++ }, enabled = !saving) { Text("Повторить") }
                            }
                            if (prepared?.changes?.any { it.before != null && it.before != it.after } == true)
                                Text("Местные правки в обновляемых списках будут заменены. Названия, назначения и активность сохранятся.",
                                    color = MaterialTheme.colorScheme.error)
                        }
                        prepared?.changes?.forEach { change ->
                            val old = change.before
                            val list = change.after
                            item {
                                HorizontalDivider(Modifier.padding(vertical = 8.dp))
                                Text(list.name, style = MaterialTheme.typography.titleMedium)
                                Text("${change.item.author} · ${change.item.platformLabel}")
                                Text(when {
                                    old == null -> "Добавить · v${list.version}"
                                    old == list -> "Установлена последняя версия v${list.version}"
                                    else -> "Обновить · v${old.version} → v${list.version}"
                                })
                                if (change.diff.isEmpty()) Text(if (old == null) "Правил нет" else "Состав правил не изменился")
                            }
                            items(change.diff) { Text(it) }
                        }
                    }
                }
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                    TextButton(::back, enabled = !saving) { Text(if (ids != null && before == null) "Назад" else "Отмена") }
                    if (ids == null) Button({ focus.clearFocus(); preview = selection }, enabled = !loading && selection.isNotEmpty()) {
                        Text("Просмотр (${selection.size})")
                    }
                    else if (prepared != null && prepared.updated != prepared.original)
                        Button({
                            saving = true
                            save(prepared) { saving = false; error = it }
                        }, enabled = !saving) {
                            Text(prepared.actionLabel())
                        }
                }
            }
        }
    }
}

@Composable
private fun CatalogCheck(checked: Boolean, enabled: Boolean, change: (Boolean) -> Unit, content: @Composable ColumnScope.() -> Unit) {
    Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(checked, enabled = enabled, role = Role.Checkbox, onValueChange = change),
        verticalAlignment = Alignment.CenterVertically) {
        Checkbox(checked, null, enabled = enabled)
        Column(Modifier.padding(start = 10.dp, top = 8.dp, bottom = 8.dp), content = content)
    }
}
