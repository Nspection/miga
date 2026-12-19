package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.foundation.background
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.input.key.*
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun ServerPicker(label: String, choices: Map<String, String>, current: String, enabled: Boolean, select: (String) -> Unit) {
    val focus = LocalFocusManager.current
    val title = choices.getValue(current)
    var input by remember(title) { mutableStateOf(TextFieldValue(title, TextRange(0, title.length))) }
    var edited by remember(title) { mutableStateOf(false) }
    var expanded by remember(title) { mutableStateOf(false) }
    LaunchedEffect(expanded) {
        if (expanded && !edited) input = TextFieldValue(title, TextRange(0, title.length))
    }
    val options = remember(choices, input.text, edited) {
        choices.entries.filter { !edited || it.value.contains(input.text.trim(), ignoreCase = true) }
    }
    var cursor by remember(options, expanded, current) { mutableIntStateOf(if (edited) 0 else options.indexOfFirst { it.key == current }) }
    val scroll = rememberScrollState()
    val rowHeight = with(LocalDensity.current) { 48.dp.roundToPx() }
    LaunchedEffect(cursor, expanded) {
        if (expanded && cursor >= 0) {
            val top = rowHeight * cursor
            scroll.scrollTo(scroll.value.coerceIn((top - 4 * rowHeight).coerceAtLeast(0), top))
        }
    }
    fun close() {
        expanded = false
        edited = false
        input = TextFieldValue(title, TextRange(0, title.length))
        focus.clearFocus()
    }
    fun pick(id: String) {
        close()
        if (id != current) select(id)
    }
    ExposedDropdownMenuBox(expanded, { if (it && enabled) expanded = true else close() }) {
        OutlinedTextField(input, {
            if (input.text != it.text) {
                edited = true
                expanded = true
            }
            input = it
        }, singleLine = true, enabled = enabled, label = { Text(label) },
            trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded) },
            modifier = Modifier.fillMaxWidth().onPreviewKeyEvent { event ->
                if (event.type != KeyEventType.KeyDown) return@onPreviewKeyEvent false
                when (event.key) {
                    Key.Escape -> close()
                    Key.DirectionDown, Key.DirectionUp -> {
                        if (!expanded) expanded = true
                        else cursor = (cursor + if (event.key == Key.DirectionDown) 1 else -1)
                            .coerceIn(0, options.lastIndex.coerceAtLeast(0))
                    }
                    Key.Enter, Key.NumPadEnter -> if (expanded) options.getOrNull(cursor)?.let { pick(it.key) }
                        else expanded = true
                    else -> return@onPreviewKeyEvent false
                }
                true
            }.onFocusChanged {
                if (!it.isFocused && (edited || expanded)) {
                    expanded = false
                    edited = false
                    input = TextFieldValue(title, TextRange(0, title.length))
                }
            }.menuAnchor(ExposedDropdownMenuAnchorType.PrimaryEditable, enabled))
        ExposedDropdownMenu(expanded, ::close, modifier = Modifier.heightIn(max = 256.dp), scrollState = scroll) {
            if (options.isEmpty()) Text("Сервер не найден", Modifier.padding(12.dp))
            options.forEachIndexed { index, option ->
                DropdownMenuItem(text = { Text(option.value, maxLines = 2, overflow = TextOverflow.Ellipsis) },
                    modifier = Modifier.height(48.dp).background(
                        if (index == cursor) MaterialTheme.colorScheme.secondaryContainer else Color.Transparent),
                    onClick = { pick(option.key) })
            }
        }
    }
}
