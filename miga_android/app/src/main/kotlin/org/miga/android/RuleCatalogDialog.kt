package org.miga.android

import androidx.compose.foundation.background
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import kotlinx.coroutines.CancellationException

@Composable
internal fun CatalogDialog(library: RuleLibrary, before: RuleList?, dismiss: () -> Unit, save: (RuleList, String?) -> Unit) {
    val context = LocalContext.current
    val source = before?.source ?: context.rulesSource()
    val browser = remember(context, source) { CatalogBrowser(context) }
    DisposableEffect(browser) { onDispose { browser.close() } }
    var search by rememberSaveable { mutableStateOf("") }
    var query by rememberSaveable { mutableStateOf("") }
    var page by rememberSaveable { mutableIntStateOf(1) }
    var reload by remember { mutableIntStateOf(0) }
    var selectedId by rememberSaveable { mutableLongStateOf(0L) }
    var previewId by rememberSaveable { mutableLongStateOf(before?.remoteId ?: 0L) }
    val scroll = rememberScrollState()
    val results = remember(browser, query, page, reload) { CatalogResult() }
    LaunchedEffect(results) {
        if (before == null) {
            results.load(browser, source, query, page, 0)
        }
    }
    fun back() {
        if (before == null && previewId != 0L) previewId = 0L else dismiss()
    }
    Dialog(onDismissRequest = ::back, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        val focus = LocalFocusManager.current
        fun request(nextPage: Int, nextQuery: String = query) {
            if (results.loading) return
            results.loading = true
            selectedId = 0
            focus.clearFocus()
            query = nextQuery
            page = nextPage
            reload++
        }
        fun find() = request(1, search.trim())
        Surface(Modifier.imePadding().padding(8.dp).widthIn(max = 680.dp).heightIn(max = 720.dp).fillMaxWidth(),
            shape = MaterialTheme.shapes.extraLarge) {
            Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp)) {
                Text(if (before == null) "Каталог правил" else "Обновление списка",
                    Modifier.padding(vertical = 6.dp), style = MaterialTheme.typography.titleLarge)
                if (previewId != 0L) {
                    val existing = if (before == null) library.localCopy(source, previewId) else null
                    key(previewId) { CatalogPreview(browser, source, previewId, before, existing, ::back, save) }
                } else {
                    Column(Modifier.weight(1f, fill = false).verticalScroll(scroll)) {
                        Text(source, style = MaterialTheme.typography.bodySmall)
                        Row(Modifier.padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            OutlinedTextField(search, { search = it.take(100) }, Modifier.weight(1f),
                                label = { Text("Поиск") }, singleLine = true,
                                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
                                keyboardActions = KeyboardActions(onSearch = { find() }))
                            FilledTonalButton(::find, enabled = !results.loading) { Text("Найти") }
                        }
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text("Страница $page" + if (results.ready) " · Найдено " + results.rows.size else "",
                                Modifier.weight(1f), style = MaterialTheme.typography.bodySmall)
                            TextButton({ request(page - 1) }, enabled = page > 1 && !results.loading) { Text("←") }
                            TextButton({ request(page + 1) }, enabled = !results.loading && results.rows.size == 20) { Text("→") }
                        }
                        when {
                            results.loading -> Text("Загрузка…")
                            results.error != null -> Text(results.error.orEmpty(), color = MaterialTheme.colorScheme.error)
                            else -> {
                                if (results.rows.isNotEmpty()) Text("Выберите строку и нажмите «Просмотр» или коснитесь строки дважды.",
                                    Modifier.padding(bottom = 8.dp), style = MaterialTheme.typography.bodySmall)
                                CatalogTable(results.rows, library, source, selectedId, { focus.clearFocus(); selectedId = it },
                                    { focus.clearFocus(); selectedId = it; previewId = it })
                                if (results.rows.isEmpty()) Text("Ничего не найдено", Modifier.padding(vertical = 8.dp))
                            }
                        }
                    }
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                        TextButton(dismiss) { Text("Отмена") }
                        Button({ previewId = selectedId }, enabled = !results.loading && results.rows.any { it.id == selectedId }) { Text("Просмотр") }
                    }
                }
            }
        }
    }
}

private class CatalogResult {
    var rows by mutableStateOf(emptyList<CatalogItem>())
    var error by mutableStateOf<String?>(null)
    var loading by mutableStateOf(true)
    val ready get() = !loading && error == null

    suspend fun load(browser: CatalogBrowser, source: String, query: String, page: Int, id: Long, before: RuleList? = null, importing: Boolean = false) {
        try {
            val items = RuleCatalog.load(browser, source, query, page, id, importing)
            if (id != 0L) {
                val item = requireNotNull(items.singleOrNull()?.list) { "Список недоступен" }
                require(before == null || item.version >= before.version) { "Получена более старая версия" }
            }
            rows = items
        } catch (e: CancellationException) { throw e }
        catch (e: Exception) { error = e.message ?: "Источник недоступен" }
        finally { loading = false }
    }
}

@Composable
private fun CatalogTable(rows: List<CatalogItem>, library: RuleLibrary, source: String, selectedId: Long, select: (Long) -> Unit, preview: (Long) -> Unit) {
    BoxWithConstraints(Modifier.fillMaxWidth()) {
        val width = maxOf(maxWidth, 320.dp * LocalDensity.current.fontScale)
        Column(Modifier.horizontalScroll(rememberScrollState()).width(width)) {
            CatalogRow(null, MaterialTheme.colorScheme.surfaceVariant)
            rows.forEach { item ->
                val added = remember(library, source, item.id) { library.localCopy(source, item.id) != null }
                val chosen = item.id == selectedId
                val color = if (chosen) MaterialTheme.colorScheme.secondaryContainer else MaterialTheme.colorScheme.surface
                CatalogRow(item, color, Modifier.semantics { selected = chosen }
                    .combinedClickable(onClick = { select(item.id) }, onDoubleClick = { preview(item.id) },
                        onClickLabel = "Выбрать список"), added = added)
                HorizontalDivider()
            }
        }
    }
}

@Composable
private fun CatalogRow(item: CatalogItem?, color: Color, modifier: Modifier = Modifier, added: Boolean = false) {
    val style = if (item == null) MaterialTheme.typography.labelMedium else MaterialTheme.typography.bodySmall
    val textColor = contentColorFor(color)
    Row(modifier.background(color).fillMaxWidth().heightIn(min = if (item == null) 36.dp else 48.dp).padding(vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically) {
        Column(Modifier.weight(32f).padding(horizontal = 4.dp)) {
            Text(item?.name ?: "Название", style = style, color = textColor)
            if (added) Text("Уже добавлен", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary)
        }
        Text(item?.author ?: "Автор", Modifier.weight(19f).padding(horizontal = 4.dp), style = style, color = textColor)
        Text(item?.platformLabel ?: "Платформа", Modifier.weight(32f).padding(horizontal = 4.dp), style = style, color = textColor)
        Text(item?.version?.toString() ?: "Версия", Modifier.weight(17f).padding(horizontal = 4.dp), style = style, color = textColor)
    }
}

@Composable
private fun ColumnScope.CatalogPreview(browser: CatalogBrowser, source: String, id: Long, before: RuleList?, existing: RuleList?, back: () -> Unit, save: (RuleList, String?) -> Unit) {
    val result = remember(browser, id) { CatalogResult() }
    // Asking for a receipt would start a device attribution workflow. Keep it disabled.
    LaunchedEffect(result) { result.load(browser, source, "", 1, id, before, importing = false) }
    val item = result.rows.singleOrNull()
    val list = item?.list
    Column(Modifier.weight(1f, fill = false).verticalScroll(rememberScrollState())) {
        Text(source, style = MaterialTheme.typography.bodySmall)
        if (existing != null) {
            Text("Список уже добавлен как «${existing.name}». Для обновления нажмите «Обновить» в «Списках правил».",
                color = MaterialTheme.colorScheme.primary, modifier = Modifier.padding(vertical = 8.dp))
        }
        if (result.loading) Text("Загрузка…")
        result.error?.let { Text(it, color = MaterialTheme.colorScheme.error) }
        if (item != null && list != null) {
            Text(item.name, Modifier.padding(vertical = 6.dp), style = MaterialTheme.typography.titleMedium)
            Text("Автор · " + item.author)
            Text("Платформа · " + item.platformLabel)
            Text("Версия · " + item.version)
            HorizontalDivider(Modifier.padding(vertical = 8.dp))
            val diff = remember(list, before) {
                fun RuleList.values() = (apps.map { "Приложение · " + it } + domains.map { "Домен · " + it } +
                    ips.map { "IP · " + it }).toSet()
                val old = before?.values().orEmpty()
                val next = list.values()
                ((next - old).map { "+ " + it } + (old - next).map { "− " + it }).joinToString("\n").ifEmpty { "Состав не изменился" }
            }
            Text(diff)
        }
    }
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
        TextButton(back) { Text(if (before == null) "Назад" else "Отмена") }
        if (list != null && existing == null) Button({ if (before == null) save(list, item.importKey) else save(list.copy(id = before.id), null) }) {
            Text(if (before == null) "Импортировать" else "Обновить")
        }
    }
}
