@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)

package org.miga.android

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

private val palette @Composable get() = MaterialTheme.colorScheme
private val labelStyle = TextStyle(fontSize = 14.sp, lineHeight = 20.sp, letterSpacing = 0.14.sp)
private val actionStyle = labelStyle.copy(fontWeight = FontWeight.Medium)
private val smallStyle = TextStyle(fontSize = 13.sp, lineHeight = 18.sp, letterSpacing = 0.12.sp)
private val rounded = RoundedCornerShape(9.dp)

// Reserve the same trailing space across tabs, including short pages.
internal fun Modifier.vpsScroll(state: ScrollState): Modifier = drawWithContent {
    drawContent()
    val range = state.maxValue
    if (range > 0 && range < Int.MAX_VALUE && size.height > 0f) {
        val thumb = (size.height * size.height / (size.height + range)).coerceIn(24.dp.toPx().coerceAtMost(size.height), size.height)
        val top = (size.height - thumb) * state.value / range
        drawRoundRect(Color(0xFF898989), Offset(size.width - 11.dp.toPx(), top),
            Size(8.dp.toPx(), thumb), CornerRadius(4.dp.toPx()))
    }
}.padding(end = 16.dp).verticalScroll(state)

@Composable
internal fun VpsChevron(expanded: Boolean, color: Color, small: Boolean = false) {
    Canvas(Modifier.size(if (small) 10.dp else 14.dp)) {
        val y = size.height * if (expanded) .7f else .3f
        val center = Offset(size.width / 2, size.height - y)
        drawLine(color, Offset(1.dp.toPx(), y), center, 2.dp.toPx())
        drawLine(color, center, Offset(size.width - 1.dp.toPx(), y), 2.dp.toPx())
    }
}

@Composable
internal fun VpsHeader(title: String, back: () -> Unit, settings: (() -> Unit)? = null, detail: String? = null) {
    Row(Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Box(Modifier.widthIn(min = 72.dp).heightIn(min = 48.dp).clickable(role = Role.Button, onClick = back),
            contentAlignment = Alignment.Center) {
            Text("‹ Назад", style = actionStyle, color = palette.onSecondaryContainer)
        }
        Column(Modifier.weight(1f)) {
            Text(title, Modifier.semantics { heading() }, color = palette.onSurface,
                style = TextStyle(fontSize = 17.sp, lineHeight = 24.sp, letterSpacing = 0.24.sp, fontWeight = FontWeight.Bold))
            if (detail != null) VpsHint(detail)
        }
        if (settings != null) IconButton(settings, Modifier.size(48.dp).semantics { contentDescription = "Настройки" }) {
            Text("⚙", color = palette.onSecondaryContainer, fontSize = 16.sp)
        }
    }
}

@Composable
internal fun VpsTabs(admin: Boolean, select: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth().selectableGroup().height(IntrinsicSize.Min)) {
        listOf("Мои серверы", "Администрирование").forEachIndexed { index, label ->
            val selected = (index == 1) == admin
            Box(Modifier.weight(1f).heightIn(min = 48.dp).fillMaxHeight()
                .selectable(selected, role = Role.Tab) { select(index == 1) }, contentAlignment = Alignment.Center) {
                Text(label, Modifier.padding(4.dp), style = smallStyle,
                    fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Medium,
                    color = if (selected) palette.onSecondaryContainer else palette.onSurface, textAlign = TextAlign.Center)
                HorizontalDivider(Modifier.align(Alignment.BottomCenter), thickness = if (selected) 3.dp else 1.dp,
                    color = if (selected) palette.primary else palette.outlineVariant)
            }
        }
    }
}

@Composable
internal fun VpsTitle(title: String, modifier: Modifier = Modifier) {
    Text(title, modifier.semantics { heading() }, style = TextStyle(fontSize = 18.sp, lineHeight = 25.sp, letterSpacing = 0.24.sp,
        fontWeight = FontWeight.Bold), color = palette.onSurface)
}

@Composable
internal fun VpsHint(text: String) {
    Text(text, style = smallStyle, color = palette.onSurfaceVariant)
}

@Composable
internal fun VpsPanel(content: @Composable ColumnScope.() -> Unit) {
    Surface(Modifier.fillMaxWidth(), shape = RoundedCornerShape(12.dp), color = palette.surface,
        border = BorderStroke(1.dp, palette.outlineVariant)) {
        Column(Modifier.padding(13.dp), verticalArrangement = Arrangement.spacedBy(12.dp), content = content)
    }
}

@Composable
internal fun VpsWarning(text: String) {
    Text(text, Modifier.padding(top = 12.dp).fillMaxWidth().border(1.dp, palette.error, RoundedCornerShape(12.dp))
        .padding(16.dp), color = palette.error, style = labelStyle)
}

@Composable
internal fun VpsItem(name: String, info: String, symbol: String, enabled: Boolean = true, green: Boolean = false, chevron: Boolean = true,
                     onClick: () -> Unit) {
    Column {
        Row(Modifier.fillMaxWidth().clickable(enabled, role = Role.Button, onClick = onClick)
            .padding(horizontal = 2.dp, vertical = 12.dp),
            horizontalArrangement = Arrangement.spacedBy(7.dp), verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.size(38.dp).background(if (green) Color(0xFFDCF7ED) else palette.secondaryContainer,
                RoundedCornerShape(12.dp)), contentAlignment = Alignment.Center) {
                Text(symbol, fontWeight = FontWeight.Bold, fontSize = 18.sp,
                    color = if (green) Color(0xFF11694A) else palette.onSecondaryContainer)
            }
            Column(Modifier.weight(1f)) {
                Text(name, style = actionStyle, color = if (enabled) palette.onSurface else palette.onSurfaceVariant)
                VpsHint(info)
            }
            if (chevron) Text("›", fontSize = 21.sp, color = palette.onSurfaceVariant)
        }
        HorizontalDivider(color = palette.outlineVariant)
    }
}

@Composable
internal fun VpsButton(onClick: () -> Unit, enabled: Boolean = true, modifier: Modifier = Modifier,
                       primary: Boolean = false, compact: Boolean = false, content: @Composable RowScope.() -> Unit) {
    val background = when {
        !enabled && !primary -> palette.surfaceContainer
        primary -> palette.primary
        else -> palette.surface
    }
    val ink = when {
        primary -> palette.onPrimary
        !enabled -> palette.onSurfaceVariant
        else -> palette.onSurface
    }
    Surface(onClick = onClick, modifier = modifier.heightIn(min = 48.dp), enabled = enabled,
        shape = rounded, color = background, contentColor = ink,
        border = if (primary) null else BorderStroke(1.dp, palette.outlineVariant)) {
        ProvideTextStyle(if (primary) actionStyle.copy(fontWeight = FontWeight.Bold) else actionStyle) {
            Row(Modifier.padding(horizontal = if (compact) 2.dp else 11.dp, vertical = 7.dp),
                verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.Center, content = content)
        }
    }
}

@Composable
internal fun VpsMenu(content: @Composable ColumnScope.() -> Unit) {
    Surface(Modifier.fillMaxWidth(), color = palette.surface, shape = rounded,
        border = BorderStroke(1.dp, palette.outlineVariant)) {
        Column(Modifier.heightIn(max = 240.dp).verticalScroll(rememberScrollState()), content = content)
    }
}

@Composable
internal fun VpsMenuAction(label: String, enabled: Boolean = true, destructive: Boolean = false,
                           last: Boolean = false, click: () -> Unit) {
    val color = when {
        !enabled -> palette.onSurfaceVariant
        destructive -> palette.error
        else -> palette.onSurface
    }
    Box(Modifier.fillMaxWidth().heightIn(min = 48.dp)
        .clickable(enabled = enabled, role = Role.Button, onClick = click)
        .padding(horizontal = 12.dp, vertical = 8.dp), contentAlignment = Alignment.CenterStart) {
        Text(label, color = color, style = actionStyle)
    }
    if (!last) HorizontalDivider(color = palette.outlineVariant)
}

@Composable
internal fun VpsInput(label: String, value: String, enabled: Boolean, password: Boolean = false,
                      placeholder: String = "", onValue: (String) -> Unit) {
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Text(label, style = labelStyle)
        BasicTextField(value, onValue, Modifier.fillMaxWidth().heightIn(min = 48.dp)
            .border(1.dp, palette.outlineVariant, rounded).padding(horizontal = 12.dp, vertical = 7.dp)
            .semantics { contentDescription = label },
            textStyle = labelStyle.copy(color = palette.onSurface), cursorBrush = SolidColor(palette.primary),
            singleLine = true, enabled = enabled,
            keyboardOptions = if (password) KeyboardOptions(keyboardType = KeyboardType.Password,
                autoCorrectEnabled = false) else KeyboardOptions.Default,
            visualTransformation = if (password) PasswordVisualTransformation() else VisualTransformation.None,
            decorationBox = { inner ->
                Box(contentAlignment = Alignment.CenterStart) {
                    if (value.isEmpty()) Text(placeholder, style = labelStyle, color = palette.onSurfaceVariant)
                    inner()
                }
            })
    }
}

@Composable
internal fun VpsPasswordToggle(checked: Boolean, enabled: Boolean, change: (Boolean) -> Unit) {
    Row(Modifier.heightIn(min = 48.dp).toggleable(checked, enabled, Role.Checkbox, onValueChange = change).padding(start = 4.dp, end = 12.dp),
        horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
        Checkbox(checked, null, enabled = enabled)
        Text("Сохранять пароль", style = labelStyle)
    }
}
