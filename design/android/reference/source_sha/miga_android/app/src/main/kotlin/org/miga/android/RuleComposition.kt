package org.miga.android

import androidx.compose.material3.ColorScheme
import androidx.compose.runtime.*
import androidx.compose.ui.graphics.luminance

internal class RuleListDraft(val list: RuleList, val original: RuleLibrary? = null) {
    var writeFailed by mutableStateOf(false)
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

internal data class RuleInput(val next: List<String>, val errors: List<String>, val added: Int, val removed: Int,
                              val invalidLines: List<Int> = emptyList())

internal fun previewRules(tab: Int, old: List<String>, text: String, replace: Boolean): RuleInput {
    val errors = mutableListOf<String>()
    val invalidLines = mutableListOf<Int>()
    val next = if (replace) linkedSetOf() else old.toCollection(linkedSetOf())
    text.lineSequence().forEachIndexed { index, line ->
        val value = line.trim()
        if (value.isNotEmpty()) try {
            next.add(when (tab) {
                0 -> RuleList(name = "App", apps = listOf(value)).normalized().apps.single()
                1 -> org.miga.core.DomainNames.pattern(value)
                else -> org.miga.core.Ipv4Interval.normalize(value)
            })
        } catch (_: IllegalArgumentException) {
            invalidLines.add(index + 1)
            errors.add("Строка ${index + 1} · $value")
        }
    }
    if (next.size > 1000) errors.add("Допустимо до 1000 правил в категории")
    val removed = old.count { it !in next }
    return RuleInput(next.toList(), errors, next.size - old.size + removed, removed, invalidLines)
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
