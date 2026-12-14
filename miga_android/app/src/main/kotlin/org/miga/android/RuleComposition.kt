package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

internal class RuleListDraft(val list: RuleList) {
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

@Composable
internal fun EditRules(draft: RuleListDraft, catalog: AppCatalogState, dismiss: () -> Unit,
    save: (RuleList) -> Unit, remove: (() -> Unit)?) = with(draft) {
    val titles = listOf("Приложения", "Домены", "IP")
    var selecting by remember(draft) { mutableStateOf<Boolean?>(null) }
    var clear by remember(draft) { mutableStateOf(false) }
    var pending by remember(draft) { mutableStateOf<RuleList?>(null) }
    val counts = fields.mapIndexed { i, text -> remember(i, text) { lines(i).distinct().size } }
    fun store(next: RuleList) {
        try { save(next) }
        catch (ex: IllegalArgumentException) { error = ex.message ?: "Проверьте правила" }
    }
    AlertDialog(onDismissRequest = dismiss, title = { Text(if (remove == null) "Создать список" else "Изменить список") },
        text = { Column(Modifier.verticalScroll(rememberScrollState())) {
            OutlinedTextField(name, { name = it; error = "" }, label = { Text("Название") }, singleLine = true)
            PrimaryScrollableTabRow(tab, edgePadding = 0.dp, minTabWidth = 48.dp) {
                titles.forEachIndexed { i, label -> Tab(i == tab, { tab = i }, text = { Text("$label · ${counts[i]}", maxLines = 1) }) }
            }
            if (tab == 0) TextButton({ selecting = true }) { Text("Добавить приложения…") }
            OutlinedTextField(fields[tab], { fields[tab] = it; error = "" }, minLines = 4, maxLines = 8, label = {
                Text(if (tab == 0) "Пакеты Android" else titles[tab])
            }, supportingText = { Text("По одному правилу в строке · Всего ${counts.sum()} из 1000") })
            if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
            if (counts[tab] > 0) TextButton({ selecting = false }) { Text("Поиск и удаление правил…") }
            if (counts.sum() > 0) TextButton({ clear = true }) { Text("Очистить список…") }
            remove?.let { TextButton(it) { Text("Удалить список…") } }
        } }, confirmButton = { TextButton({
            try {
                val next = result()
                if (ruleDiff(list, next).any { it.startsWith("−") }) pending = next else store(next)
            } catch (ex: IllegalArgumentException) { error = ex.message ?: "Проверьте правила" }
        }) { Text("Готово") } }, dismissButton = { TextButton(dismiss) { Text("Отмена") } })

    selecting?.let { add ->
        CompositionSelection(catalog, draft, add, { selecting = null }) { selected ->
            editSelection(tab, selected, add)
            selecting = null
        }
    }
    if (clear) AlertDialog(onDismissRequest = { clear = false }, title = { Text("Очистить список?") },
        text = { Text("Удалить из черновика все правила трёх типов? Название и назначения сохранятся.") },
        confirmButton = { TextButton({
            fields.indices.forEach { fields[it] = "" }
            error = ""
            clear = false
        }) { Text("Очистить") } }, dismissButton = { TextButton({ clear = false }) { Text("Отмена") } })
    pending?.let { next ->
        AlertDialog(onDismissRequest = { pending = null }, title = { Text("Изменить состав списка?") },
            text = { LazyColumn {
                item { Text("Было ${list.count} · станет ${next.count}") }
                items(ruleDiff(list, next)) { Text(it) }
            } },
            confirmButton = { TextButton({ pending = null; store(next) }) { Text("Подтвердить") } },
            dismissButton = { TextButton({ pending = null }) { Text("Назад") } })
    }
}

@Composable
private fun CompositionSelection(catalog: AppCatalogState, draft: RuleListDraft, add: Boolean,
    dismiss: () -> Unit, apply: (Set<String>) -> Unit) {
    val apps = remember(catalog.apps) { catalog.apps.toMap() }
    val packages = draft.tab == 0
    val existing = remember(draft.fields[draft.tab]) { draft.lines(draft.tab).toSet() }
    val available = remember(add, existing, apps) { if (add) apps.keys - existing else existing }
    var query by remember { mutableStateOf("") }
    var selection by remember { mutableStateOf(emptySet<String>()) }
    val matches = remember(available, query, apps) {
        available.filter { it.contains(query.trim(), true) || packages && apps[it]?.contains(query.trim(), true) == true }
    }
    AlertDialog(onDismissRequest = dismiss, title = { Text(if (add) "Добавить приложения" else "Выбрать правила") },
        text = { Column {
            OutlinedTextField(query, { query = it }, singleLine = true,
                label = { Text(if (packages) "Название или пакет" else "Поиск по составу") })
            Text("Найдено ${matches.size} · Выбрано ${selection.size}")
            if (add && catalog.loading) Text("Загрузка приложений…")
            if (add && catalog.error) Text("Не удалось получить приложения. Введите названия пакетов вручную.")
            TextButton({
                selection = if (selection.containsAll(matches)) selection - matches.toSet() else selection + matches
            }, enabled = matches.isNotEmpty()) {
                Text(when {
                    selection.containsAll(matches) -> "Снять выделение"
                    query.isBlank() -> "Выбрать все"
                    else -> "Выбрать найденные"
                })
            }
            LazyColumn(Modifier.weight(1f, fill = false)) {
                items(matches, key = { it }) { rule ->
                    val label = if (packages && rule in apps) "${apps[rule]}\n$rule" else rule
                    RuleChoice(label, rule in selection, rule.takeIf { packages && it in apps }) {
                        selection = if (rule in selection) selection - rule else selection + rule
                    }
                }
            }
        } },
        confirmButton = { Button({ apply(selection) }, enabled = selection.isNotEmpty()) {
            Text(if (add) "Добавить (${selection.size})" else "Удалить (${selection.size})")
        } }, dismissButton = { TextButton(dismiss) { Text("Отмена") } })
}
