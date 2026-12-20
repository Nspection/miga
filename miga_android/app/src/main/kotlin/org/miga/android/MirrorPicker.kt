package org.miga.android

import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.PopupProperties

internal data class MirrorOption(val id: String, val name: String, val host: String) {
    val label get() = if (name.isBlank()) host else "$name · $host"
}

internal class CardMirrorChoice(initial: String? = null) {
    var owner by mutableStateOf(initial)
        private set
    val canConnect get() = owner == null
    fun canChoose(id: String) = canConnect || owner == id
    fun set(id: String, choosing: Boolean) {
        if (canChoose(id)) owner = id.takeIf { choosing }
    }
}

internal fun mirrorRetryAction(options: List<MirrorOption>, selectedId: String?,
                              retry: ((String) -> Unit)?): (() -> Unit)? {
    if (retry == null || selectedId.isNullOrBlank() || options.singleOrNull { it.id == selectedId } == null) return null
    return { retry(selectedId) }
}

// null is direct. An empty draft means the user enabled the toggle but has not chosen a server.
@Composable
internal fun MirrorPicker(options: List<MirrorOption>, selectedId: String?, administration: Boolean = false,
                          enabled: Boolean = true, error: String? = null, retry: ((String) -> Unit)? = null,
                          choosing: Boolean = false, onChoosing: (Boolean) -> Unit = {},
                          caption: String = "Использовать зеркало",
                          onChange: (String?) -> Unit) {
    val active = selectedId != null || choosing
    val selected = options.firstOrNull { it.id == selectedId }
    var query by remember { mutableStateOf<String?>(null) }
    var expanded by remember { mutableStateOf(false) }
    var pending by remember(selectedId) { mutableStateOf<MirrorOption?>(null) }
    val visible = options.filter { it.label.contains(query.orEmpty().trim(), ignoreCase = true) }
    fun toggle(value: Boolean) {
        if (administration) onChoosing(value && selectedId == null)
        expanded = false
        query = null
        if (!administration || !value && selectedId != null) onChange(if (value) "" else null)
    }
    fun choose(option: MirrorOption) {
        query = null
        expanded = false
        if (!enabled || option.id == selectedId) return
        if (administration && !selectedId.isNullOrBlank()) pending = option else onChange(option.id)
    }
    Column(Modifier.fillMaxWidth().padding(top = 10.dp, bottom = 4.dp)) {
        Text(caption, Modifier.clickable(enabled = enabled) { toggle(!active) }, style = MaterialTheme.typography.bodyMedium)
        Row(Modifier.height(48.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            Switch(active, ::toggle, enabled = enabled, modifier = Modifier.semantics { contentDescription = caption })
            if (active) {
                var width by remember { mutableIntStateOf(0) }
                Box(Modifier.weight(1f).onSizeChanged { width = it.width }) {
                    BasicTextField(query ?: selected?.label.orEmpty(), { value ->
                        query = value
                        expanded = true
                        if (!administration && !selectedId.isNullOrBlank()) onChange("")
                    }, enabled = enabled, singleLine = true,
                        modifier = Modifier.fillMaxWidth().height(38.dp)
                            .border(1.dp, MaterialTheme.colorScheme.outline, RoundedCornerShape(7.dp))
                            .onFocusChanged { if (it.isFocused && enabled) expanded = true }
                            .semantics { contentDescription = "Имя или IP зеркала" },
                        textStyle = MaterialTheme.typography.bodySmall.copy(color = MaterialTheme.colorScheme.onSurface),
                        cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                        keyboardActions = KeyboardActions(onDone = { visible.firstOrNull()?.let(::choose) }),
                        decorationBox = { inner ->
                            Row(Modifier.padding(horizontal = 9.dp), verticalAlignment = Alignment.CenterVertically) {
                                Box(Modifier.weight(1f)) {
                                    if ((query ?: selected?.label).isNullOrEmpty())
                                        Text("Имя или IP сервера", style = MaterialTheme.typography.bodySmall, maxLines = 1)
                                    inner()
                                }
                                Text("⌄", Modifier.clickable(enabled = enabled) { expanded = !expanded }.padding(4.dp))
                            }
                        })
                    DropdownMenu(expanded && enabled, { expanded = false; query = null },
                        modifier = Modifier.width(with(LocalDensity.current) { width.toDp() }).heightIn(max = 228.dp),
                        properties = PopupProperties(focusable = false)) {
                        if (visible.isEmpty()) Text(if (options.isEmpty()) "Нет подходящих серверов" else "Ничего не найдено",
                            Modifier.padding(10.dp), style = MaterialTheme.typography.bodySmall)
                        visible.forEach { option ->
                            DropdownMenuItem({ Text(option.label, style = MaterialTheme.typography.bodySmall) }, { choose(option) })
                        }
                    }
                }
            }
        }
        val problem = error ?: when {
            active && !selectedId.isNullOrBlank() && selected == null -> "Зеркало удалено или недоступно. Выберите другое."
            active && options.isEmpty() -> "Нет подходящих серверов"
            else -> null
        }
        if (problem != null) Row(verticalAlignment = Alignment.CenterVertically) {
            Text(problem, Modifier.weight(1f), color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
            mirrorRetryAction(options, selectedId, retry)?.let { action ->
                TextButton(action, enabled = enabled) { Text("Повторить") }
            }
        }
    }
    pending?.let { next ->
        AlertDialog({ pending = null }, title = { Text("Переподключиться?") },
            text = { Text("Сменить зеркало с ${selected?.label ?: "недоступного сервера"} на ${next.label}?") },
            confirmButton = { TextButton({ pending = null; onChange(next.id) }, enabled = enabled && next in options) { Text("Переподключиться") } },
            dismissButton = { TextButton({ pending = null }) { Text("Отмена") } })
    }
}
