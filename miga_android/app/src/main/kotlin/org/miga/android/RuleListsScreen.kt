package org.miga.android

import android.content.Context
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewmodel.compose.viewModel

private val Context.catalogPreferences get() = getSharedPreferences("rule_catalog", Context.MODE_PRIVATE)

internal fun Context.rulesSource() = RuleCatalog.resolveSource(catalogPreferences.getString("source", null))

@Composable
internal fun RulesSource(locked: Boolean) {
    val context = LocalContext.current
    var url by rememberSaveable { mutableStateOf(context.rulesSource()) }
    var message by remember { mutableStateOf("") }
    VariantPanel {
        OutlinedTextField(url, { url = it; message = "" }, singleLine = true, enabled = !locked,
            modifier = Modifier.fillMaxWidth().padding(start = 12.dp, top = 10.dp, end = 12.dp),
            label = { Text("Источник правил") }, placeholder = { Text("https://") })
        TextButton({
            val value = url.trim()
            if (value.isNotEmpty() && !RuleList.validSource(value)) message = "Проверьте HTTPS-адрес"
            else {
                val edit = context.catalogPreferences.edit()
                if (value.isEmpty()) edit.remove("source") else edit.putString("source", value.trimEnd('/'))
                edit.apply()
                url = context.rulesSource()
                message = if (value.isEmpty()) "Выбран источник по умолчанию" else "Источник сохранён"
            }
        }, enabled = !locked) { Text("Сохранить") }
        TextButton({
            context.catalogPreferences.edit().remove("source").apply()
            url = context.rulesSource()
            message = "Выбран источник по умолчанию"
        }, enabled = !locked) { Text("Вернуть источник по умолчанию") }
        if (message.isNotEmpty()) Text(message, Modifier.padding(start = 12.dp, end = 12.dp, bottom = 10.dp),
            style = MaterialTheme.typography.bodyMedium)
    }
}

internal fun serverLabels(profiles: List<ServerProfile>): Map<String, String> {
    val names = profiles.groupingBy { it.name }.eachCount()
    val addresses = profiles.groupingBy { it.name to it.address }.eachCount()
    return profiles.mapIndexed { index, profile ->
        val label = when {
            names[profile.name] == 1 -> profile.name
            addresses[profile.name to profile.address] == 1 -> "${profile.name} · ${profile.address}"
            else -> "№${index + 1} · ${profile.name} · ${profile.address} · UDP ${profile.firstPort}–${profile.lastPort}"
        }
        profile.id to label
    }.toMap()
}

@Composable
internal fun RuleListsScreen(saved: SavedSettings, model: MigaViewModel, locked: Boolean, direct: Boolean,
    filter: String, setFilter: (String) -> Unit, manual: (String) -> Unit, add: () -> Unit) {
    val lib = saved.library
    val profiles = saved.routeProfiles
    val labels = remember(saved.profiles) { serverLabels(saved.profiles) }
    val filters = remember(labels) {
        mapOf(ALL_LISTS to "Все списки") + labels +
            mapOf(ASSIGNED_LISTS to "С назначением", FREE_LISTS to "Без назначения")
    }
    val selected = filter.takeIf { it in filters } ?: ALL_LISTS
    val preferences = LocalContext.current.getSharedPreferences("routing_ui", Context.MODE_PRIVATE)
    var hide by remember { mutableStateOf(preferences.getBoolean("hideDisabled", false)) }
    fun hideDisabled(value: Boolean) {
        hide = value
        preferences.edit().putBoolean("hideDisabled", value).apply()
    }
    var search by rememberSaveable { mutableStateOf("") }
    val editor = viewModel<RuleListEditor>()
    var browse by rememberSaveable { mutableStateOf(false) }
    var updatingId by rememberSaveable { mutableStateOf<String?>(null) }
    var confirm by remember { mutableStateOf<RuleAction?>(null) }
    var resolution by remember { mutableStateOf<PendingResolution?>(null) }
    val plan = remember(saved) { RoutePlan(saved) }
    val rows = remember(saved) { saved.routingRows() }
    val matched = remember(rows, selected, search, labels) { rows.filter { it.matches(selected, search.trim(), labels) } }
    val visible = remember(matched, hide) { if (hide) matched.filterNot { it.disabled } else matched }
    val scroll = rememberLazyListState()
    LaunchedEffect(search, selected, hide) { scroll.scrollToItem(0) }

    fun clearFilters() {
        search = ""
        setFilter(ALL_LISTS)
    }
    fun change(row: RoutingRow, server: ServerProfile?, activate: Boolean = false) {
        val id = row.list.id
        val next = if (row.manual) {
            lib.copy(muted = lib.muted - requireNotNull(server).id)
        } else if (activate) {
            requireNotNull(server)
            lib.activate(server.id, setOf(id), lib.transfersTo(server, saved.profiles, setOf(id)))
        } else lib.reassign(row, server, saved.profiles)
        val previous = saved.profiles.filter {
            it.id != server?.id && lib.assignments[it.id]?.get(id) == true && next.assignments[it.id]?.get(id) == false
        }
        fun apply() = model.commitRoutes(saved, saved.copy(library = next))
        val conflict = server?.let { saved.activationConflict(next, id, it) }
        if (conflict != null) {
            resolution = PendingResolution(conflict, saved, {}) { model.commitRoutes(saved, it) }
            return
        }
        if (activate && previous.isEmpty()) return apply()
        val details = buildString {
            appendLine("«${row.list.name}»")
            val from = if (activate) previous.singleOrNull()?.id else row.server?.id
            if (activate && from == null) appendLine(labels[server?.id])
            else appendLine("${labels[from] ?: "Без назначения"} → ${labels[server?.id] ?: "Без назначения"}")
            if (server != null) {
                appendLine(if (row.manual || next.assignments[server.id]?.get(id) == true) "Список будет активен." else "Список будет выключен.")
                if (!server.enabled) appendLine("Сервер останется выключенным.")
            } else appendLine("Список останется на устройстве.")
            previous.forEach { appendLine("На сервере «${labels[it.id]}» список останется выключенным.") }
        }
        confirm = RuleAction(details, if (previous.isEmpty()) "Подтвердить" else "Перенести", ::apply)
    }
    fun submit(updated: RuleLibrary, changed: List<RuleList>, success: () -> Unit, failure: (String) -> Unit) {
        val proposed = saved.copy(library = updated)
        val changedIds = changed.mapTo(hashSetOf()) { it.id }
        val issue = if (RoutePlan(proposed).conflicts.isEmpty()) null else saved.routeProfiles.firstNotNullOfOrNull { profile ->
            proposed.activeLists(profile).firstNotNullOfOrNull { list ->
                if (list.id in changedIds) saved.activationConflict(updated, list.id, profile) else null
            }
        }
        if (issue == null) model.commitRoutes(saved, proposed, success, failure)
        else resolution = PendingResolution(issue, saved, { failure("Изменения отменены") }) {
            model.commitRoutes(saved, it, success, failure)
        }
    }
    fun delete(list: RuleList) {
        val note = if (list.source.isEmpty()) "" else " Публикация в каталоге сохранится."
        confirm = RuleAction("Удалить список «${list.name}» с устройства и снять его со всех серверов?$note", "Удалить") {
            model.changeLists { it.remove(list.id) }
            editor.draft = null
        }
    }
    LazyColumn(state = scroll, verticalArrangement = Arrangement.spacedBy(8.dp), contentPadding = PaddingValues(vertical = 8.dp)) {
        item {
            if (saved.full.enabled) Text("Полный режим приостанавливает правила до возврата в раздельный режим.")
            lib.mode?.let { mode ->
                Text(if (mode == RoutesMode.LISTS) "Правила из списков. Ручные правила сохранены."
                    else "Обычные правила. Привязки списков сохранены и приостановлены.")
                TextButton({
                    val next = if (mode == RoutesMode.LISTS) RoutesMode.ORDINARY else RoutesMode.LISTS
                    confirm = RuleAction("Сменить набор правил в черновике? Для сохранения нажмите «Применить изменения».", "Сменить") {
                        model.changeLists { it.copy(mode = next) }
                    }
                }, enabled = !locked) { Text(if (mode == RoutesMode.LISTS) "Перейти к обычным правилам" else "Вернуться к спискам") }
            }
            if (profiles.isEmpty()) {
                Text("Добавьте сервер, чтобы назначить списки.")
                Button(add, enabled = !locked) { Text("Добавить подключение") }
            }
            if (!direct) Text("В этой сборке доступны только правила приложений")
            OutlinedTextField(search, { search = it }, singleLine = true, modifier = Modifier.fillMaxWidth(),
                label = { Text("Название, сервер или правило") }, trailingIcon = {
                    if (search.isNotEmpty()) IconButton({ search = "" },
                        Modifier.semantics { contentDescription = "Очистить поиск" }) { Text("×") }
                })
            ServerPicker("Показать", filters, selected, true, setFilter)
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(hide, role = Role.Checkbox, onValueChange = ::hideDisabled),
                verticalAlignment = Alignment.CenterVertically) {
                Checkbox(hide, null)
                Text("Скрыть отключённые", Modifier.padding(start = 8.dp).weight(1f))
                if (matched.size > visible.size) Text("Скрыто · ${matched.size - visible.size}")
            }
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedButton({ editor.draft = RuleListDraft(RuleList()) }, enabled = !locked) { Text("＋ Создать") }
                Button({ updatingId = null; browse = true }, enabled = !locked) { Text("Из каталога…") }
            }
            if (plan.conflicts.isNotEmpty()) {
                Text("Конфликты маршрутов · ${plan.conflicts.size}", color = MaterialTheme.colorScheme.error)
                Text(plan.conflicts.first())
                TextButton({ confirm = RuleAction(plan.conflicts.joinToString("\n") +
                    "\n\nИзмените правила или отключите лишние назначения перед запуском раздельного режима.", "Закрыть") }) {
                    Text("Показать конфликты")
                }
            }
            if (visible.isEmpty()) {
                Text("Ничего не найдено")
                TextButton({ clearFilters(); hideDisabled(false) }) { Text("Сбросить фильтры") }
            }
        }
        items(visible, key = { it.key }) { row ->
            val list = row.list
            val server = row.server
            VariantPanel {
                Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp)) {
                    Text(list.name, style = MaterialTheme.typography.titleMedium)
                    val origin = when {
                        row.manual -> "Ручной"
                        list.source.isEmpty() -> "На устройстве"
                        else -> "Каталог · v${list.version}"
                    }
                    Text("$origin · Правил ${list.count}", style = MaterialTheme.typography.bodyMedium)
                    lib.dormantIpv6[list.id]?.let { Text("IPv6 из прежней версии сохранены без активации · " + it.joinToString()) }
                    if (row.manual) Text(labels.getValue(requireNotNull(server).id))
                    else {
                        val available = remember(lib, profiles, server, list.id) {
                            labels.filterKeys { id -> id == server?.id || profiles.any { it.id == id } && list.id !in lib.assignments[id].orEmpty() }
                        }
                        ServerPicker("Сервер", available + (FREE_LISTS to "Без назначения"), server?.id ?: FREE_LISTS,
                            !locked && available.isNotEmpty()) { id -> change(row, profiles.find { it.id == id }) }
                        if (server != null && available.size > 1) {
                            var adding by remember { mutableStateOf(false) }
                            if (adding) ServerPicker("Ещё один сервер", (available - server.id) + (FREE_LISTS to "Выберите сервер"),
                                FREE_LISTS, !locked) { id ->
                                adding = false
                                change(RoutingRow(list, null, false), profiles.first { it.id == id })
                            }
                            else TextButton({ adding = true }, enabled = !locked) { Text("＋ Ещё один сервер") }
                        }
                    }
                    if (server == null) Text("Не назначен")
                    else {
                        if (!server.enabled) Text("Сервер выключен")
                        val editable = !locked && (!row.manual || lib.mode == null)
                        Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(row.active, enabled = editable, role = Role.Checkbox) { checked ->
                            when {
                                checked -> change(row, server, activate = true)
                                row.manual -> model.changeLists { it.copy(muted = it.muted + server.id) }
                                else -> model.changeLists { it.assign(server.id, list.id, false) }
                            }
                        }, verticalAlignment = Alignment.CenterVertically) {
                            Checkbox(row.active, null, enabled = editable)
                            Text("Активен", Modifier.padding(start = 8.dp))
                        }
                    }
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        TextButton({ if (row.manual) manual(list.id) else editor.draft = RuleListDraft(list) }, enabled = !locked) {
                            Text(if (row.manual) "Открыть" else "Изменить")
                        }
                        if (list.source.isNotEmpty()) TextButton({ updatingId = list.id; browse = true }, enabled = !locked) { Text("Обновить") }
                        Spacer(Modifier.weight(1f))
                        if (!row.manual) IconButton({ delete(list) }, enabled = !locked) {
                            Icon(painterResource(R.drawable.ic_trash), "Удалить список «${list.name}» с устройства")
                        }
                    }
                }
            }
        }
    }
    editor.draft?.let { draft ->
        EditRules(draft, { editor.draft = null }, { list ->
            val updated = lib.store(list)
            updated.validate(saved)
            submit(updated, listOf(list), {
                if (draft.list !in lib.lists) clearFilters()
                editor.draft = null
            }, { draft.error = it })
        }, if (draft.list !in lib.lists) null else ({ delete(draft.list) }))
    }
    if (browse) CatalogDialog(saved, lib.lists.find { it.id == updatingId }, { browse = false }) { batch, failure ->
        if (batch.original != lib) failure("Списки изменились. Повторите просмотр.")
        else submit(batch.applyTo(lib), batch.changes.map { it.after }, {
            if (batch.changes.any { it.before == null }) clearFilters()
            browse = false
        }, failure)
    }
    resolution?.let { ResolveActivation(it) { resolution = null } }
    confirm?.let { request ->
        AlertDialog(onDismissRequest = { confirm = null }, text = { Text(request.message, Modifier.verticalScroll(rememberScrollState())) },
            confirmButton = { TextButton({ request.run?.invoke(); confirm = null }, enabled = !locked || request.run == null) { Text(request.label) } },
            dismissButton = { if (request.run != null) TextButton({ confirm = null }) { Text("Отмена") } })
    }
}

private class RuleAction(val message: String, val label: String, val run: (() -> Unit)? = null)

private class PendingResolution(val conflict: ActivationConflict, val original: SavedSettings,
    val cancel: () -> Unit, val save: (SavedSettings) -> Unit)

@Composable
private fun ResolveActivation(request: PendingResolution, close: () -> Unit) {
    val issue = request.conflict
    val labels = serverLabels(request.original.profiles)
    var choice by remember(request) { mutableStateOf<SavedSettings?>(null) }
    val selected = choice
    val destination = issue.peers.keys.singleOrNull()?.let { labels[it.id] }
    fun cancel() { close(); request.cancel() }
    AlertDialog(onDismissRequest = ::cancel, title = { Text("Конфликт маршрутов") }, text = {
        Column(Modifier.verticalScroll(rememberScrollState())) {
            Text("«${issue.list.name}» · ${labels[issue.target.id]}")
            issue.peers.forEach { (server, names) ->
                Text("Пересечение с «${names.joinToString("», «")}» · ${labels[server.id]}")
            }
            if (selected == null) {
                issue.preview.filter { it.startsWith("−") }.take(3).forEach { Text(it.removePrefix("− ")) }
                TextButton({ choice = issue.move }, enabled = issue.move != null) {
                    Text(if (destination != null) "Оба на сервер «$destination»" else "Оба на один сервер")
                }
                if (issue.move == null) Text(when {
                    issue.manual -> "Ручной список привязан к своему серверу."
                    issue.peers.size > 1 -> "Правила пересекаются с несколькими серверами."
                    else -> "После переноса останутся конфликты."
                })
                TextButton({ choice = issue.trim }, enabled = issue.trim != null) {
                    Text("Удалить конфликтующие правила из «${issue.list.name}»…")
                }
                if (issue.trim == null) Text("Автоматическое удаление не устраняет конфликт или превышает лимит правил.")
            } else if (selected == issue.move) {
                Text("Перенести «${issue.list.name}» на «$destination»? Остальные назначения этого списка сохранятся выключенными.")
            } else {
                Text("Из «${issue.list.name}» будут удалены следующие правила. Свободные части диапазонов останутся в списке.")
                issue.preview.forEach { Text(it) }
            }
            if (selected != null) {
                val previous = request.original.library.assignments.filter { (server, links) ->
                    links[issue.list.id] == true && selected.library.assignments[server]?.get(issue.list.id) != true
                }
                if (previous.isNotEmpty()) Text("Прежняя активность будет снята · " +
                    previous.keys.joinToString { labels.getValue(it) })
            }
        }
    }, confirmButton = {
        if (selected != null) Button({ close(); request.save(selected) }) {
            Text(if (selected == issue.move) "Перенести" else "Удалить и включить")
        }
    }, dismissButton = { TextButton(::cancel) { Text("Отмена") } })
}

// Keep raw rule text across Activity recreation without putting large lists into the saved state Bundle.
internal class RuleListEditor : ViewModel() {
    var draft by mutableStateOf<RuleListDraft?>(null)
}

internal class RuleListDraft(val list: RuleList) {
    var name by mutableStateOf(list.name)
    val fields = mutableStateListOf(list.apps.joinToString("\n"), list.domains.joinToString("\n"), list.ips.joinToString("\n"))
    var tab by mutableIntStateOf(0)
    var error by mutableStateOf("")
}

@Composable
private fun EditRules(draft: RuleListDraft, dismiss: () -> Unit, save: (RuleList) -> Unit, remove: (() -> Unit)?) = with(draft) {
    val titles = listOf("Приложения", "Домены", "IP")
    AlertDialog(onDismissRequest = dismiss, title = { Text(if (remove == null) "Создать список" else "Изменить список") },
        text = { Column(Modifier.verticalScroll(rememberScrollState())) {
            OutlinedTextField(name, { name = it; error = "" }, label = { Text("Название") }, singleLine = true)
            PrimaryScrollableTabRow(tab, edgePadding = 0.dp, minTabWidth = 48.dp) {
                titles.forEachIndexed { i, label -> Tab(i == tab, { tab = i }, text = { Text(label, maxLines = 1) }) }
            }
            OutlinedTextField(fields[tab], { fields[tab] = it; error = "" }, minLines = 4, maxLines = 8, label = {
                Text(if (tab == 0) "Пакеты Android" else titles[tab])
            }, supportingText = { Text("По одному правилу в строке") })
            if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
            remove?.let { TextButton(it) { Text("Удалить список…") } }
        } }, confirmButton = { TextButton({
            fun lines(i: Int) = fields[i].lines().map(String::trim).filter(String::isNotEmpty)
            try { save(list.copy(name = name, apps = lines(0), domains = lines(1), ips = lines(2)).normalized()) }
            catch (ex: IllegalArgumentException) { error = ex.message ?: "Проверьте правила" }
        }) { Text("Готово") } }, dismissButton = { TextButton(dismiss) { Text("Отмена") } })
}
