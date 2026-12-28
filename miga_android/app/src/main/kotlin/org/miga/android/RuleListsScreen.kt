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
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp
import org.miga.core.Ipv4Interval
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
internal fun RuleListsScreen(saved: SavedSettings, model: MigaViewModel, catalog: AppCatalogState, locked: Boolean, direct: Boolean,
    filter: String, setFilter: (String) -> Unit, manual: (String) -> Unit, add: () -> Unit, applyRoutes: () -> Unit) {
    val lib = saved.library
    val profiles = saved.routeProfiles
    val labels = remember(saved.profiles) { serverLabels(saved.profiles) }
    val filters = remember(labels) {
        mapOf(ALL_LISTS to "Все списки") +
            mapOf(ASSIGNED_LISTS to "С назначением", FREE_LISTS to "Без назначения") + labels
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
    val planState by produceState<RoutePlan?>(null, saved, catalog.apps) {
        value = null
        val uids = if (saved.assignments.isNotEmpty() || lib.lists.any { it.apps.isNotEmpty() })
            model.installedUids() else emptyMap()
        value = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.Default) { RoutePlan(saved, uids) }
    }
    val plan = planState
    val draft = model.routeDrafts.getOrPut(lib.mode) { RouteDraft() }
    val committed by model.committedDecisions.collectAsState()
    val live by VpnState.applied.collectAsState()
    val liveDecisions = live?.library?.decisions
    val applied = remember(committed, liveDecisions) { AppliedDecisions(committed, liveDecisions) }
    var onlyNew by rememberSaveable(lib.mode) { mutableStateOf<Boolean?>(null) }
    LaunchedEffect(plan) { if (plan != null) draft.reconcile(plan.sections) }
    if (onlyNew != null && plan == null) {
        LinearProgressIndicator(Modifier.fillMaxWidth())
        return
    }
    if (onlyNew != null && plan != null && plan.sections.isNotEmpty()) {
        RouteDecisions(saved, plan, draft, applied, onlyNew == true, locked, model, applyRoutes) { onlyNew = null }
        return
    }
    val rows = remember(saved) { saved.routingRows() }
    val matched = remember(rows, selected, search) { rows.filter { it.matches(selected, search.trim()) } }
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
    fun submit(updated: RuleLibrary, changed: List<RuleList>, success: () -> Unit, failure: (String) -> Unit,
               draft: RuleListDraft? = null) {
        fun commit(next: SavedSettings) {
            if (draft == null) model.submitRuleList(saved, next, success, failure)
            else editor.commit(draft, success) { done, failed -> model.submitRuleList(saved, next, done, failed) }
        }
        val proposed = saved.copy(library = updated)
        val changedIds = changed.mapTo(hashSetOf()) { it.id }
        val issue = if (RoutePlan(proposed).conflicts.isEmpty()) null else saved.routeProfiles.firstNotNullOfOrNull { profile ->
            proposed.activeLists(profile).firstNotNullOfOrNull { list ->
                if (list.id in changedIds) saved.activationConflict(updated, list.id, profile) else null
            }
        }
        if (issue == null) commit(proposed)
        else resolution = PendingResolution(issue, saved, { failure("Изменения отменены") }, ::commit)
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
            plan?.diagnostic?.let { Text(it, color = MaterialTheme.colorScheme.error) }
            if (plan != null && plan.sections.isNotEmpty()) {
                RouteNotice(plan, draft, applied, locked) { onlyNew = it }
            }
            if (profiles.isEmpty()) {
                Text("Добавьте сервер, чтобы назначить списки.")
                Button(add, enabled = !locked) { Text("Добавить подключение") }
            }
            if (!direct) Text("В этой сборке доступны только правила приложений")
            RoutingSearch(search, { search = it }, filters, selected, setFilter)
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(hide, role = Role.Switch, onValueChange = ::hideDisabled),
                verticalAlignment = Alignment.CenterVertically) {
                val count = matched.size - visible.size
                Text(if (count > 0) "Скрыть отключённые · $count" else "Скрыть отключённые", Modifier.weight(1f))
                Switch(hide, null)
            }
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedButton({ editor.draft = RuleListDraft(RuleList(), lib) }, enabled = !locked) { Text("＋ Создать") }
                Button({ updatingId = null; browse = true }, enabled = !locked) { Text("Из каталога…") }
            }
            if (visible.isEmpty()) {
                Text("Ничего не найдено")
                TextButton({ clearFilters(); hideDisabled(false) }) { Text("Сбросить фильтры") }
            }
        }
        items(visible, key = { it.key }) { row ->
            val list = row.list
            val server = row.server
            val available = remember(lib, profiles, labels, server, list.id) {
                if (row.manual) emptyMap() else labels.filterKeys { id ->
                    id == server?.id || profiles.any { it.id == id } && list.id !in lib.assignments[id].orEmpty()
                }
            }
            VariantPanel {
                RoutingCard(row, labels, locked, !locked && (!row.manual || lib.mode == null), available,
                    toggle = { checked ->
                        requireNotNull(server)
                        when {
                            checked -> change(row, server, activate = true)
                            row.manual -> model.changeLists { it.copy(muted = it.muted + server.id) }
                            else -> model.changeLists { it.assign(server.id, list.id, false) }
                        }
                    },
                    assign = { id, adding ->
                        val target = if (id == FREE_LISTS) null else profiles.first { it.id == id }
                        change(if (adding) RoutingRow(list, null, false) else row, target)
                    },
                    edit = { if (row.manual) manual(list.id) else editor.draft = RuleListDraft(list, lib) },
                    update = { updatingId = list.id; browse = true }, delete = { delete(list) })
                lib.dormantIpv6[list.id]?.let {
                    Text("IPv6 из прежней версии сохранены без активации · " + it.joinToString(), Modifier.padding(12.dp))
                }
            }
        }
    }
    editor.draft?.let { draft ->
        EditRules(draft, catalog, saved, { editor.dismiss(draft) }, { list ->
            require(draft.original == lib) { "Списки изменились. Откройте редактор заново." }
            val updated = lib.store(list)
            updated.validate(saved)
            submit(updated, listOf(list), {
                if (draft.list !in lib.lists) clearFilters()
            }, { draft.error = it }, draft)
        }, profiles.firstOrNull()?.let { server -> { manual(server.id) } })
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

internal class PendingResolution(val conflict: ActivationConflict, val original: SavedSettings,
    val cancel: () -> Unit, val save: (SavedSettings) -> Unit)

@Composable
internal fun ResolveActivation(request: PendingResolution, close: () -> Unit) {
    val issue = request.conflict
    val labels = remember(request) { serverLabels(request.original.profiles) }
    var selecting by remember(request) { mutableStateOf(false) }
    var destination by remember(request) { mutableStateOf("") }
    var selected by remember(request) { mutableStateOf<SavedSettings?>(null) }
    var error by remember(request) { mutableStateOf("") }
    val options = remember(request) {
        mapOf("" to "Выберите сервер") + issue.destinations.associate { it.id to labels.getValue(it.id) }
    }
    val expanded = remember(request) { mutableStateMapOf<PeerOverlap, Boolean>() }
    val result = selected
    fun cancel() { close(); request.cancel() }
    AlertDialog(onDismissRequest = ::cancel, title = { Text("Конфликт маршрутов") }, text = {
        key(selecting, result) {
            LazyColumn(Modifier.fillMaxWidth()) {
                item { Text("«${issue.list.name}» · ${labels[issue.target.id]}") }
                if (selecting && result == null) item { Column {
                    ServerPicker("Общий сервер", options, destination, true) { id ->
                        destination = id
                        error = ""
                    }
                    if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
                    Text("На один сервер будут направлены все перечисленные списки.")
                } }
                if (result == null) {
                    issue.peers.forEach { (server, overlaps) ->
                        overlaps.forEach { match ->
                            item {
                                Text("Пересечение с «${match.list.name}» · ${labels[server.id]}",
                                    Modifier.padding(top = 8.dp), style = MaterialTheme.typography.titleSmall)
                            }
                            val all = expanded[match] == true
                            fun visible(size: Int) = if (all) size else minOf(3, size)
                            items(visible(match.apps.size)) { Text("Приложение · ${match.apps[it]}") }
                            items(visible(match.domains.size)) { Text("Домен · ${match.domains[it]}") }
                            items(visible(match.subjectDomains.size)) { Text("В «${issue.list.name}» · ${match.subjectDomains[it]}") }
                            items(visible(match.ips.size)) { Text("IP · ${Ipv4Interval.canonical(match.ips[it])}") }
                            val total = match.apps.size + match.domains.size + match.subjectDomains.size + match.ips.size
                            if (maxOf(match.apps.size, match.domains.size, match.subjectDomains.size, match.ips.size) > 3) item {
                                TextButton({ expanded[match] = !all }) {
                                    Text(if (all) "Свернуть" else "Показать все строки ($total)")
                                }
                            }
                        }
                    }
                    item { Column {
                        if (issue.anchors.isNotEmpty()) Text(if (issue.anchors.size > 1)
                            "Ручные списки привязаны к разным серверам. Перенос невозможен."
                            else "Ручной список останется на сервере «${labels[issue.anchors.single()]}».")
                        if (!selecting) {
                            TextButton({ selecting = true }, enabled = issue.destinations.isNotEmpty()) {
                                Text("Выбрать общий сервер…")
                            }
                            TextButton({ selected = issue.trim }, enabled = issue.trim != null) {
                                Text("Удалить пересечения из «${issue.list.name}»…")
                            }
                            if (issue.trim == null) Text("Автоматическое удаление не устраняет конфликт или превышает лимит правил.")
                        }
                    } }
                } else if (selecting) {
                    item { Text("Общий сервер · ${labels[destination]}", style = MaterialTheme.typography.titleMedium) }
                    items(issue.involved) { (owner, rule) ->
                        val old = request.original.profiles.firstOrNull {
                            it.enabled && request.original.library.assignments[it.id]?.get(rule.id) == true
                        }
                        val previous = if (owner.id == rule.id) owner else old
                        Text("«${rule.name}» · " + when {
                            owner.id == rule.id -> "ручной список остаётся на месте"
                            previous == null -> "включить на «${labels[destination]}»"
                            previous.id == destination -> "останется на «${labels[destination]}»"
                            else -> "${labels[previous.id]} → ${labels[destination]}"
                        })
                    }
                    item { Text("Прежние назначения на других серверах сохранятся выключенными.") }
                } else {
                    item { Text("Удалить правила только из «${issue.list.name}» и включить на «${labels[issue.target.id]}»? Свободные части диапазонов сохранятся.") }
                    items(issue.preview) { Text(it) }
                    val previous = request.original.library.assignments.filter { (server, links) ->
                        links[issue.list.id] == true && result.library.assignments[server]?.get(issue.list.id) != true
                    }
                    if (previous.isNotEmpty()) item { Text("Прежняя активность будет снята · " +
                        previous.keys.joinToString { labels.getValue(it) }) }
                }
            }
        }
    }, confirmButton = {
        if (result == null && !selecting) Button({ close(); request.save(issue.proposed) }) {
            Text("Сохранить оба правила")
        } else if (result != null) Button({ close(); request.save(result) }) {
            Text(if (selecting) "Подтвердить перенос" else "Удалить и включить")
        } else if (selecting) Button({
            try { selected = issue.moveTo(destination) }
            catch (ex: IllegalArgumentException) { error = ex.message ?: "Перенос невозможен" }
            catch (ex: SettingsCorrupt) { error = "Перенос невозможен. Проверьте правила." }
        }, enabled = destination.isNotEmpty()) { Text("Просмотр") }
    }, dismissButton = {
        Row {
            if (selecting || result != null) TextButton({
                if (result == null) selecting = false
                selected = null
                error = ""
            }) { Text("Назад") }
            TextButton(::cancel) { Text("Отмена") }
        }
    })
}

// Keep raw rule text across Activity recreation without putting large lists into the saved state Bundle.
internal class RuleListEditor : ViewModel() {
    var draft by mutableStateOf<RuleListDraft?>(null)

    fun dismiss(current: RuleListDraft) {
        if (draft === current && !current.saving) draft = null
    }

    // Start only after any conflict has been resolved. A recreated Activity keeps the pending draft.
    fun commit(current: RuleListDraft, success: () -> Unit, write: (() -> Unit, (String) -> Unit) -> Unit) {
        if (draft !== current || current.saving) return
        current.writeFailed = false
        current.saving = true
        current.error = ""
        var finished = false
        fun finish(error: String?) {
            if (finished) return
            finished = true
            current.saving = false
            if (draft !== current) return
            if (error != null) {
                current.error = error
                current.writeFailed = true
            } else {
                draft = null
                success()
            }
        }
        try { write({ finish(null) }, { finish(it) }) }
        catch (ex: Exception) {
            current.saving = false
            throw ex
        }
    }
}
