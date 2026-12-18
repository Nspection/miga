@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class, androidx.compose.material3.ExperimentalMaterial3Api::class)

package org.miga.android

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.*
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.relocation.BringIntoViewRequester
import androidx.compose.foundation.relocation.bringIntoViewRequester
import androidx.compose.foundation.selection.triStateToggleable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.blur
import androidx.compose.ui.text.style.LineHeightStyle
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.focus.*
import androidx.compose.ui.graphics.*
import androidx.compose.ui.graphics.drawscope.*
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.input.key.*
import androidx.compose.ui.platform.*
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.semantics.*
import androidx.compose.ui.state.ToggleableState
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.*
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.*
import androidx.compose.ui.window.*
import androidx.core.view.WindowCompat

private class RuleColors(val dark: Boolean) {
    val fg = if (dark) Color(0xffedf4fe) else Color(0xff15253b)
    val panel = if (dark) Color(0xff192230) else Color.White
    val soft = if (dark) Color(0xff202d3d) else Color(0xfff4f7fb)
    val sub = if (dark) Color(0xffb2c2d8) else Color(0xff55687d)
    val line = if (dark) Color(0xff35455a) else Color(0xffdae3ec)
    val control = if (dark) Color(0xff91a5be) else Color(0xff65778c)
    val accent = if (dark) Color(0xff008cff) else Color(0xff1674c5)
    val link = if (dark) Color(0xff83caff) else Color(0xff1167af)
    val on = if (dark) Color(0xff031629) else Color.White
    val red = if (dark) Color(0xffff9eaa) else Color(0xffb12c39)
    val good = if (dark) Color(0xff77dbb6) else Color(0xff087852)
    val tint = if (dark) Color(0xff183959) else Color(0xffe6f3ff)
}

private val Palette = staticCompositionLocalOf { RuleColors(false) }
private val colors @Composable get() = Palette.current
private val round = RoundedCornerShape(8.dp)
private val large @Composable get() = LocalDensity.current.fontScale > 1.12f
private val categories = listOf("Приложения", "Домены", "IP")

private fun style(size: Int, bold: Boolean = false) = TextStyle(
    fontSize = size.sp, lineHeight = (if (size == 13) 18.0 else size * 1.4).sp,
    lineHeightStyle = LineHeightStyle(LineHeightStyle.Alignment.Center, LineHeightStyle.Trim.None),
    letterSpacing = if (size == 17) (-.4).sp else 0.sp,
    fontWeight = if (bold) FontWeight.Bold else FontWeight.Normal
)

@Composable
private fun Label(text: String, modifier: Modifier = Modifier, color: Color = colors.fg,
                  size: Int = 14, bold: Boolean = false, center: Boolean = false,
                  lineHeight: TextUnit = TextUnit.Unspecified) {
    Text(text, modifier, color, style = style(size, bold), lineHeight = lineHeight,
        textAlign = if (center) TextAlign.Center else TextAlign.Start)
}

private enum class Glyph(val data: String) {
    Search("M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0M15 15l6 6"),
    Delete("M3 6h18M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7"),
    Add("M5 12h14M12 5v14"),
    Edit("M4 16L17 3l4 4L8 20l-5 1zM14 6l4 4"),
    Close("M5 5l14 14M5 19L19 5"),
    Write("M3 5h18M3 11h18M3 17h10m5-3v7m-3-3h6"),
    Down("M6 9l6 6 6-6"), Check("M5 12L10 17L19 6"), Some("M5 12H19")
}

@Composable
private fun Draw(glyph: Glyph, color: Color, side: Int = 19) {
    val path = remember(glyph) { PathParser().parsePathString(glyph.data).toPath() }
    Canvas(Modifier.size(side.dp)) {
        scale(size.width / 24f, pivot = androidx.compose.ui.geometry.Offset.Zero) {
            drawPath(path, color, style = Stroke(if (side == 19) 1.8f else 2f, cap = StrokeCap.Round, join = StrokeJoin.Round))
        }
    }
}

@Composable
private fun Modifier.focusFrame(primary: Boolean = false): Modifier {
    var focused by remember { mutableStateOf(false) }
    val ink = if (primary) colors.on else colors.accent
    return onFocusChanged { focused = it.isFocused }
        .then(if (focused) Modifier.border(2.dp, ink, round) else Modifier)
}

@Composable
private fun Action(text: String, modifier: Modifier = Modifier, glyph: Glyph? = null,
                   primary: Boolean = false, flat: Boolean = false, tint: Boolean = false,
                   mode: Boolean = false, danger: Boolean = false, enabled: Boolean = true, click: () -> Unit) {
    val ink = when { primary -> colors.on; danger -> colors.red; tint -> colors.link; mode -> colors.sub; else -> colors.fg }
    val fill = when { primary -> colors.accent; tint -> colors.tint; flat -> Color.Transparent; else -> colors.panel }
    Row(modifier.heightIn(min = 48.dp).alpha(if (enabled) 1f else .45f)
        .background(fill, round).then(if (primary || flat || mode) Modifier else Modifier.border(1.dp, colors.control, round))
        .focusFrame(primary).clickable(enabled, role = Role.Button, onClick = click).padding(horizontal = 5.dp),
        horizontalArrangement = Arrangement.spacedBy(6.dp, Alignment.CenterHorizontally),
        verticalAlignment = Alignment.CenterVertically) {
        glyph?.let { Draw(it, ink) }
        Label(text, color = ink, bold = true, center = true)
    }
}

@Composable
private fun Tool(label: String, glyph: Glyph, framed: Boolean = false, click: () -> Unit) {
    TooltipBox(TooltipDefaults.rememberPlainTooltipPositionProvider(), { PlainTooltip { Text(label) } },
        rememberTooltipState()) {
        Box(Modifier.size(48.dp).semantics { contentDescription = label }.focusFrame()
            .clickable(role = Role.Button, onClick = click), contentAlignment = Alignment.Center) {
            if (framed) Box(Modifier.size(36.dp).border(1.dp, colors.red.copy(alpha = .65f), round))
            Draw(glyph, if (framed) colors.red else colors.sub, if (framed) 20 else 19)
        }
    }
}

@Composable
private fun Check(state: ToggleableState, enabled: Boolean) {
    val active = state != ToggleableState.Off
    val dark = colors.dark
    val shape = RoundedCornerShape(2.dp)
    val muted = if (dark) Color(0xff777777) else Color(0xffd1d1d1)
    val fill = when {
        !active -> if (dark) Color(0xff3b3b3b) else Color.White
        enabled -> colors.accent
        else -> muted
    }
    Box(Modifier.size(18.dp), contentAlignment = Alignment.Center) {
        if (enabled && state != ToggleableState.On) {
            Box(Modifier.requiredSize(20.dp).background(colors.control))
        }
        Box(Modifier.size(18.dp).background(fill, shape)
            .border(1.dp, if (active) fill else if (enabled) Color(0xff888888) else muted, shape)) {
            if (active) Draw(if (state == ToggleableState.On) Glyph.Check else Glyph.Some,
                if (enabled) colors.on else if (dark) Color(0xff3b3b3b) else Color.White, 18)
        }
    }
}
@Composable
private fun Footer(action: String, cancel: () -> Unit, enabled: Boolean = true, editor: Boolean = false,
                   retry: Boolean = false, danger: Boolean = false, accept: () -> Unit) {
    HorizontalDivider(color = colors.line)
    val focus = remember { FocusRequester() }
    Row(Modifier.fillMaxWidth().padding(10.dp, 6.dp), horizontalArrangement = Arrangement.spacedBy(4.dp)) {
        if (editor && !large) Spacer(Modifier.weight(1f))
        Action("Отмена", if (large) Modifier.weight(1f) else Modifier.width(74.dp), flat = true, click = cancel)
        if (!editor && !large) Spacer(Modifier.weight(1f))
        Action(action, (if (large) Modifier.weight(1.5f) else Modifier.widthIn(min = 118.dp)).focusRequester(focus),
            primary = !danger, danger = danger, enabled = enabled, click = accept)
    }
    LaunchedEffect(retry) { if (retry) focus.requestFocus() }
}

@Composable
private fun RuleWindow(title: String, cancel: () -> Unit, overlay: Boolean = false, body: @Composable BoxWithConstraintsScope.() -> Unit) {
    val light = MaterialTheme.colorScheme.ruleDialogUsesDarkIcons
    val density = LocalDensity.current
    Dialog(cancel, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        val window = (LocalView.current.parent as? DialogWindowProvider)?.window
        SideEffect {
            if (overlay) window?.setDimAmount(0f)
            if (window != null) WindowCompat.getInsetsController(window, window.decorView).apply {
                isAppearanceLightStatusBars = light
                isAppearanceLightNavigationBars = light
            }
        }
        CompositionLocalProvider(LocalDensity provides density, Palette provides remember(light) { RuleColors(!light) }) {
            BoxWithConstraints(Modifier.fillMaxSize().semantics { paneTitle = title }
                .background(if (overlay) Color(0x7004122c) else colors.panel)
                .windowInsetsPadding(WindowInsets.safeDrawing.union(WindowInsets.ime)),
                contentAlignment = Alignment.Center, content = body)
        }
    }
}

@Composable
private fun RuleListDraft.Header(counts: List<Int>, status: String, mode: RoutesMode?, manual: (() -> Unit)?) {
    val focus = remember { FocusRequester() }
    var field by remember(this) { mutableStateOf(TextFieldValue(name)) }
    Column(Modifier.fillMaxWidth().background(colors.soft)) {
        Column(Modifier.padding(10.dp, 4.dp)) {
            Row(Modifier.selectableGroup(), horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                Action("Списки", Modifier.weight(1f).border(1.dp, colors.accent, round)
                    .semantics { this.selected = true }, mode = true, tint = true) { focus.requestFocus() }
                Action("Вручную", Modifier.weight(1f), flat = true, mode = true, enabled = manual != null) { manual?.invoke() }
            }
            Label(when (mode) {
                RoutesMode.LISTS -> "Ручные правила приостановлены"
                RoutesMode.ORDINARY -> "Списки выключены · назначения сохранены"
                null -> "Ручные правила и списки"
            }, Modifier.fillMaxWidth(), colors.sub, 13, center = true)
        }
        HorizontalDivider(color = colors.line)
        Row(Modifier.padding(10.dp, 4.dp), verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(4.dp)) {
            Column(Modifier.weight(1f)) {
                BasicTextField(field, { field = it; name = it.text; error = "" },
                    Modifier.fillMaxWidth().heightIn(min = 48.dp).semantics {
                        heading(); contentDescription = "Название списка"
                    }.keepVisibleWithKeyboard().focusRequester(focus).focusFrame(), textStyle = style(18, true).copy(color = colors.fg),
                    singleLine = true, cursorBrush = SolidColor(colors.accent)) { input ->
                    Box(contentAlignment = Alignment.CenterStart) {
                        if (field.text.isEmpty()) Label("Название списка", color = colors.sub, size = 18, bold = true)
                        input()
                        HorizontalDivider(Modifier.align(Alignment.BottomCenter), color = colors.control)
                    }
                }
                Label(status, color = colors.sub, size = 13)
            }
            Tool("Изменить название", Glyph.Edit) {
                field = field.copy(selection = TextRange(0, name.length))
                focus.requestFocus()
            }
        }
        HorizontalDivider(color = colors.line)
    }
    val tabs = remember { categories.map { FocusRequester() } }
    fun activate(i: Int) {
        if (raw != null || i == tab) return
        tab = i
        query = ""
        selected = emptySet()
        error = ""
    }
    FlowRow(Modifier.fillMaxWidth().selectableGroup().padding(horizontal = 10.dp, vertical = 6.dp),
        horizontalArrangement = Arrangement.spacedBy(4.dp)) {
        categories.forEachIndexed { i, title ->
            val active = i == tab
            val ink = if (active) colors.link else colors.sub
            val line = colors.accent
            val width = if (large && i == 0) Modifier.fillMaxWidth() else Modifier.weight(listOf(1.45f, 1f, .65f)[i])
            FlowRow(width.heightIn(min = 48.dp)
                .drawBehind { if (active) drawRect(line, topLeft = androidx.compose.ui.geometry.Offset(0f, size.height - 3.dp.toPx())) }
                .alpha(if (raw == null) 1f else .45f).focusRequester(tabs[i]).focusFrame()
                .semantics { this.selected = active }.onPreviewKeyEvent {
                    val delta = when (it.key) { Key.DirectionLeft -> -1; Key.DirectionRight -> 1; else -> 0 }
                    if (delta == 0 || it.type != KeyEventType.KeyDown || raw != null) false else {
                        val next = (i + delta + categories.size) % categories.size
                        tabs[next].requestFocus()
                        activate(next)
                        true
                    }
                }.clickable(raw == null, role = Role.Tab) { activate(i) }.padding(vertical = 5.dp),
                horizontalArrangement = Arrangement.spacedBy(3.dp, Alignment.CenterHorizontally),
                verticalArrangement = Arrangement.Center, itemVerticalAlignment = Alignment.CenterVertically) {
                Label(title, color = ink, size = 13, bold = true)
                Label(counts[i].toString(), Modifier.background(if (active) colors.tint else colors.soft,
                    RoundedCornerShape(6.dp)).padding(6.dp, 2.dp), ink, 12, true)
            }
        }
    }
    HorizontalDivider(color = colors.line)
}

@Composable
private fun RuleListDraft.Tools(empty: Boolean, clear: () -> Unit, picker: Boolean) {
    val hint = if (picker) "Название или пакет" else "Поиск в списке"
    val search = if (picker) pickQuery else query
    Column(Modifier.padding(10.dp, 4.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        BasicTextField(search, { if (picker) pickQuery = it else query = it },
            Modifier.fillMaxWidth().heightIn(min = 48.dp).keepVisibleWithKeyboard().semantics { contentDescription = hint }
                .background(colors.soft, round).border(1.dp, colors.control, round).focusFrame(),
            singleLine = true, textStyle = style(16).copy(color = colors.fg), cursorBrush = SolidColor(colors.accent)) { input ->
            Row(Modifier.padding(horizontal = 10.dp), horizontalArrangement = Arrangement.spacedBy(5.dp),
                verticalAlignment = Alignment.CenterVertically) {
                Draw(Glyph.Search, colors.sub)
                Box(Modifier.weight(1f), contentAlignment = Alignment.CenterStart) {
                    if (search.isEmpty()) Label(hint, color = colors.sub, size = 16)
                    input()
                }
            }
        }
        if (!picker) BoxWithConstraints(Modifier.fillMaxWidth()) {
            val stack = large
            val narrow = maxWidth < 300.dp
            // At 320 dp the toolbar has 300 dp inside its margins. Each button gets
            // one third of the extra space. Round cumulative edges to avoid pixel drift.
            val extra = (maxWidth - 300.dp).coerceAtLeast(0.dp) / 3
            val choose = 115.4.dp + extra
            val firstTwo = 207.73.dp + extra * 2
            val enter = with(LocalDensity.current) { (firstTwo.roundToPx() - choose.roundToPx()).toDp() }
            FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(4.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp)) {
                if (tab == 0) Action("Выбрать…",
                    when {
                        stack -> Modifier.fillMaxWidth()
                        narrow -> Modifier.weight(115f)
                        else -> Modifier.width(choose)
                    }, Glyph.Add, tint = true) {
                    picked = emptySet()
                    pickQuery = ""
                    picking = true
                }
                Action(if (tab == 0) "Ввести" else "Ввести правила",
                    when {
                        stack -> Modifier.fillMaxWidth()
                        tab != 0 -> Modifier.weight(170f)
                        narrow -> Modifier.weight(93f)
                        else -> Modifier.width(enter)
                    },
                    Glyph.Write) { raw = ""; replace = false }
                Action("Очистить", if (stack) Modifier.fillMaxWidth() else Modifier.weight(if (tab == 0) 84f else 126f),
                    flat = true, enabled = !empty, click = clear)
            }
        }
    }
}

@Composable
private fun SelectionBar(available: List<String>, restricted: Boolean, checked: Set<String>,
                         select: (Set<String>) -> Unit, remove: (() -> Unit)?) {
    val count = available.count { it in checked }
    val hidden = checked.size - count
    val state = when (count) {
        0 -> ToggleableState.Off
        available.size -> ToggleableState.On
        else -> ToggleableState.Indeterminate
    }
    Column(Modifier.background(colors.soft)) {
        HorizontalDivider(color = colors.line)
        FlowRow(Modifier.fillMaxWidth().padding(horizontal = 6.dp), itemVerticalAlignment = Alignment.CenterVertically) {
            Row(Modifier.heightIn(min = 48.dp).focusFrame().triStateToggleable(state,
                enabled = available.isNotEmpty(), role = Role.Checkbox) {
                select(if (state == ToggleableState.On) checked - available.toSet() else checked + available)
            }.padding(start = 4.dp), verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                Check(state, available.isNotEmpty())
                Label((if (restricted) "Доступно" else "Все") + " (${available.size})", color = colors.sub, size = 13)
            }
            if (checked.isNotEmpty()) {
                Row(if (large) Modifier.fillMaxWidth() else Modifier.weight(1f),
                    verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.End) {
                    Column(Modifier.weight(1f, fill = false).padding(end = 2.dp)) {
                        Label("Выбрано ${checked.size}", size = 13, bold = true,
                            lineHeight = if (hidden > 0) 1.3.em else TextUnit.Unspecified)
                        if (hidden > 0) Label("скрыто $hidden", color = colors.sub, size = 12,
                            bold = true, lineHeight = 1.3.em)
                    }
                    Tool("Снять выделение", Glyph.Close, true) { select(emptySet()) }
                    if (remove != null) Tool("Удалить выбранные (${checked.size})", Glyph.Delete, true, remove)
                }
            }
        }
        HorizontalDivider(color = colors.line)
    }
}

@Composable
private fun RuleRow(value: String, app: Boolean, name: String?, index: Int, included: Boolean,
                    selected: Boolean, owners: List<String>, remove: (() -> Unit)?, toggle: () -> Unit) {
    val ink = if (selected) colors.link else colors.fg
    Column(Modifier.padding(horizontal = 10.dp)) {
        Row(Modifier.background(if (selected) colors.tint else Color.Transparent).padding(vertical = 4.dp),
            verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Column(Modifier.weight(1f).heightIn(min = 48.dp).focusFrame()
                .triStateToggleable(ToggleableState(included || selected), !included, Role.Checkbox, onClick = toggle),
                verticalArrangement = Arrangement.spacedBy(6.dp, Alignment.CenterVertically)) {
                Row(Modifier.padding(start = 4.dp), verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    Check(ToggleableState(included || selected), !included)
                    if (app) RouteAppIcon(value, Modifier.size(30.dp)) {
                        val hue = (((if (index < 0) value.first().code else index) * 71 + 210) % 360).toFloat()
                        Box(Modifier.size(30.dp).background(Color.hsl(hue, .65f, .91f), RoundedCornerShape(10.dp)),
                            contentAlignment = Alignment.Center) {
                            Label((name ?: value.substringAfterLast('.')).take(1).uppercase(), color = Color.hsl(hue, .65f, .31f),
                                size = 17, bold = true)
                        }
                    }
                    Column(Modifier.weight(1f)) {
                        Label(name ?: value, color = ink, bold = true)
                        if (name != null) Label(value, color = colors.sub, size = 13)
                        if (included) Label("Уже в списке", color = colors.good, size = 13)
                    }
                }
                if (owners.isNotEmpty()) Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    owners.forEach { Label(it, color = if (it.endsWith(" · активен")) colors.good else colors.sub, size = 13) }
                }
            }
            if (remove != null) Tool("Удалить $value", Glyph.Delete, click = remove)
        }
        HorizontalDivider(color = colors.line)
    }
}

@Composable
private fun RuleListDraft.Rows(picker: Boolean, catalog: AppCatalogState, current: List<String>,
    usage: Map<String, List<String>>, clear: () -> Unit, header: @Composable () -> Unit) {
    val apps = remember(catalog.apps) { catalog.apps.toMap() }
    val indices = remember(apps) { apps.keys.withIndex().associate { it.value to it.index } }
    val search = if (picker) pickQuery else query
    val checked = if (picker) picked else selected
    fun select(next: Set<String>) { if (picker) picked = next else selected = next }
    val existing = remember(current) { current.toSet() }
    val found = remember(search, current, picker, apps, tab) {
        val term = search.trim()
        (if (picker) apps.keys else current).filter {
            it.contains(term, true) || tab == 0 && apps[it]?.contains(term, true) == true
        }
    }
    val available = remember(found, picker, existing) { if (picker) found - existing else found }
    val scroll = rememberLazyListState()
    LaunchedEffect(search, tab) { scroll.scrollToItem(0) }
    BoxWithConstraints(Modifier.fillMaxSize().semantics { paneTitle = if (picker) "Выбор приложений" else categories[tab] }) {
        var controlsHeight by remember { mutableIntStateOf(0) }
        val compact = !large && constraints.maxHeight >= controlsHeight + with(LocalDensity.current) { 108.dp.roundToPx() }
        val controls: @Composable () -> Unit = {
            header()
            Tools(current.isEmpty(), clear, picker)
            if (picker && catalog.loading) Label("Загрузка приложений…")
            if (picker && catalog.error) Label("Не удалось получить приложения. Введите пакеты вручную.", color = colors.red)
        }
        val selection: @Composable () -> Unit = {
            SelectionBar(available, available.size < found.size, checked, ::select,
                if (picker) null else ({
                    editSelection(tab, checked, false)
                    selected = emptySet()
                }))
        }
        Column {
            val panel: @Composable () -> Unit = {
                Column(Modifier.fillMaxWidth().background(colors.panel).onSizeChanged { controlsHeight = it.height }) {
                    controls()
                    selection()
                }
            }
            LazyColumn(Modifier.fillMaxWidth().weight(1f), state = scroll) {
                if (compact) stickyHeader(key = 0) { panel() } else item(key = 0) { panel() }
                if (found.isEmpty() && !(picker && (catalog.loading || catalog.error))) item {
                    Column(Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 36.dp),
                        horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Label(if (search.isEmpty()) "Пока нет правил" else "Ничего не найдено", size = 17, bold = true)
                        if (search.isNotEmpty()) Action("Сбросить поиск", flat = true) {
                            if (picker) pickQuery = "" else query = ""
                        } else Label(if (tab == 0) "Выберите приложения или введите пакеты"
                            else "Введите правила вручную или вставьте список", color = colors.sub, center = true)
                    }
                }
                items(found, key = { it }) { value ->
                    Box(Modifier.padding(end = 15.dp)) {
                        RuleRow(value, tab == 0, if (tab == 0) apps[value] else null, indices[value] ?: -1,
                            picker && value in existing, value in checked, if (picker) usage[value].orEmpty() else emptyList(),
                            if (picker) null else ({
                                editSelection(tab, setOf(value), false)
                                selected = selected - value
                            })) { select(if (value in checked) checked - value else checked + value) }
                    }
                }
            }
        }
    }
}

@Composable
private fun Modifier.keepVisibleWithKeyboard(): Modifier {
    val requester = remember { BringIntoViewRequester() }
    var focused by remember { mutableStateOf(false) }
    val keyboard = WindowInsets.ime.getBottom(LocalDensity.current)
    LaunchedEffect(focused, keyboard) {
        if (focused && keyboard > 0) {
            withFrameNanos { }
            requester.bringIntoView()
        }
    }
    return bringIntoViewRequester(requester).onFocusChanged { focused = it.isFocused }
}

@Composable
private fun RuleListDraft.Bulk(current: List<String>, header: @Composable () -> Unit,
                               cancel: () -> Unit, apply: (Collection<String>) -> Unit) {
    val preview = remember(raw, replace, tab, current) { previewRules(tab, current, raw.orEmpty(), replace) }
    val examples = listOf("org.mozilla.firefox\ncom.example.app", "example.org\n*.example.org",
        "192.0.2.1\n198.51.100.0/24\n203.0.113.1-203.0.113.9")[tab]
    val methods = listOf("Добавить к существующим", "Заменить существующие")
    var open by remember { mutableStateOf(false) }
    BoxWithConstraints(Modifier.fillMaxSize()) {
        Column {
            BoxWithConstraints(Modifier.weight(1f)) {
                val height = maxHeight
                Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).heightIn(min = height)) {
                    header()
                    Column(Modifier.padding(10.dp, 6.dp)) {
                        Box {
                            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).border(1.dp, colors.control, round)
                                .semantics { contentDescription = "Способ ввода" }
                                .focusFrame().clickable(role = Role.DropdownList) { open = true }.padding(horizontal = 12.dp),
                                verticalAlignment = Alignment.CenterVertically) {
                                Label(methods[if (replace) 1 else 0], Modifier.weight(1f))
                                Draw(Glyph.Down, colors.fg)
                            }
                            DropdownMenu(open, { open = false }, containerColor = colors.panel) {
                                methods.forEachIndexed { i, text ->
                                    DropdownMenuItem({ Label(text) }, { replace = i == 1; open = false })
                                }
                            }
                        }
                        Label("Например, " + examples.replace("\n", ", "), Modifier.padding(top = 8.dp), color = colors.sub, size = 13)
                        BasicTextField(raw.orEmpty(), { raw = it }, Modifier.fillMaxWidth().padding(vertical = 10.dp)
                            .height(if (large) 180.dp else maxOf(120.dp, height - (if (preview.errors.isEmpty()) 359 else 379).dp)).keepVisibleWithKeyboard().semantics { contentDescription = "Правила" }
                            .border(1.dp, colors.control, round).focusFrame().padding(12.dp, 6.dp),
                            textStyle = style(14).copy(color = colors.fg, fontFamily = FontFamily.Monospace, lineHeight = 22.4.sp),
                            cursorBrush = SolidColor(colors.accent)) { input ->
                            Box {
                                if (raw.isNullOrEmpty()) Label(examples, color = colors.sub)
                                input()
                            }
                        }
                        Column(Modifier.padding(top = 8.dp).semantics { liveRegion = LiveRegionMode.Polite }) {
                            val bad = preview.invalidLines
                            val repeats = raw.orEmpty().lineSequence().count { it.isNotBlank() } - bad.size - preview.added
                            Label("Добавится ${preview.added} · удалится ${preview.removed}", bold = true)
                            Label("Итого ${preview.next.size} из 1000 · Повторов $repeats", color = colors.sub, size = 13)
                            if (bad.isNotEmpty()) Label("Проверьте строки " + bad.joinToString(), color = colors.red)
                            else if (preview.next.size > 1000) Label("Превышен лимит на ${preview.next.size - 1000}", color = colors.red)
                        }
                    }
                }
            }
            Footer("Применить", cancel, preview.errors.isEmpty() && !raw.isNullOrBlank()) { apply(preview.next) }
        }
    }
}

@Composable
private fun PopupHeader(title: String, close: () -> Unit) {
    Row(Modifier.fillMaxWidth().background(colors.soft).padding(10.dp, 4.dp),
        verticalAlignment = Alignment.CenterVertically) {
        Label(title, Modifier.weight(1f).semantics { heading() }, size = 17, bold = true)
        Tool("Закрыть", Glyph.Close, click = close)
    }
    HorizontalDivider(color = colors.line)
}

@Composable
private fun Popup(title: String, cancel: () -> Unit, content: @Composable ColumnScope.() -> Unit) {
    RuleWindow(title, cancel, overlay = true) {
        val shape = RoundedCornerShape(16.dp)
        val height = if (maxHeight < 400.dp || large) maxHeight else minOf(740.dp, maxHeight * .92f)
        Column(Modifier.widthIn(max = 360.dp).fillMaxWidth().heightIn(max = height)
            .clip(shape).background(colors.panel).border(1.dp, colors.line, shape).padding(1.dp), content = content)
    }
}

@Composable
internal fun EditRules(draft: RuleListDraft, catalog: AppCatalogState, saved: SavedSettings, dismiss: () -> Unit,
    save: (RuleList) -> Unit, manual: (() -> Unit)?) = with(draft) {
    val owners = remember(saved) { saved.compositionOwners().mapValues { (_, state) ->
        when {
            state.endsWith(" · активно") -> state.removeSuffix("активно") + "активен"
            state.endsWith(" · отключено") -> state.removeSuffix("отключено") + "отключён"
            else -> state
        }
    } }
    val status = (if (list.source.isEmpty()) "Локальный" else "Каталог · v${list.version}") + " · " +
        owners.filterKeys { it.list.id == list.id }.values.joinToString("\n").ifEmpty { "Без назначения" }
    val usage = remember(owners, list.id) {
        buildMap<String, MutableList<String>> {
            owners.forEach { (row, state) ->
                if (row.list.id != list.id) row.list.apps.forEach {
                    getOrPut(it) { mutableListOf() }.add("${row.list.name} · $state")
                }
            }
        }
    }
    val values = fields.mapIndexed { i, text -> remember(i, text) { lines(i).distinct() } }
    val current = values[tab]
    var clear by remember(draft) { mutableStateOf(false) }
    var discard by remember(draft) { mutableStateOf(false) }
    fun cancel() {
        if (saving) return
        when {
            picking -> picking = false
            raw != null -> raw = null
            name != list.name || values != listOf(list.apps, list.domains, list.ips) -> discard = true
            else -> dismiss()
        }
    }
    fun submit() {
        writeFailed = false
        error = ""
        try { save(result()) } catch (ex: IllegalArgumentException) { error = ex.message ?: "Проверьте правила" }
    }
    fun apply(values: Collection<String>) {
        fields[tab] = values.joinToString("\n")
        error = ""
        raw = null
        picking = false
        query = ""
        selected = emptySet()
    }
    val header: @Composable () -> Unit = { Header(values.map { it.size }, status, saved.library.mode, manual) }
    val title = if (list.name.isEmpty()) "Новый список" else "Редактирование списка"
    RuleWindow(title, ::cancel) {
        val modal = picking || clear || discard || saving || writeFailed
        Column(Modifier.fillMaxSize().then(if (modal) Modifier.blur(3.dp) else Modifier).background(colors.panel)) {
            if (raw != null) Bulk(current, header, ::cancel, ::apply) else {
                Box(Modifier.weight(1f)) { Rows(false, catalog, current, usage, { clear = true }, header) }
                if (error.isNotEmpty() && !writeFailed) Label(error,
                    Modifier.heightIn(max = 64.dp).verticalScroll(rememberScrollState()).semantics { liveRegion = LiveRegionMode.Polite },
                    colors.red)
                Footer("Сохранить", ::cancel, editor = true, accept = ::submit)
            }
        }
    }
    if (picking) Popup("Выбор приложений", ::cancel) {
        Box(Modifier.weight(1f)) {
            Rows(true, catalog, current, usage, {}) { PopupHeader("Выбор приложений", ::cancel) }
        }
        val limit = picked.size + current.size > 1000
        if (limit) Label("Допустимо до 1000 приложений", color = colors.red)
        Footer("Добавить ${picked.size}", ::cancel, picked.isNotEmpty() && !limit) { apply(current + picked) }
    }
    if (saving) Popup("Сохранение…", {}) {
        Label("Сохранение…", Modifier.padding(10.dp).semantics { heading(); liveRegion = LiveRegionMode.Polite }, size = 17, bold = true)
        LinearProgressIndicator(Modifier.fillMaxWidth().padding(10.dp), color = colors.accent)
    } else if (clear || discard || writeFailed) {
        fun close() {
            clear = false
            discard = false
            if (writeFailed) { writeFailed = false; error = "" }
        }
        val caption = when { clear -> "Очистить «${categories[tab]}»?"; discard -> "Отменить изменения?"; else -> "Сбой записи" }
        Popup(caption, ::close) {
            PopupHeader(caption, ::close)
            Label(when {
                clear -> "Будут удалены все правила категории (${current.size}), включая скрытые поиском. Остальные вкладки и назначение сохранятся."
                discard -> "Черновик будет удалён. Сохранённые списки останутся без изменений."
                else -> "$error\nПовторите попытку или вернитесь к редактированию."
            }, Modifier.weight(1f, fill = false).verticalScroll(rememberScrollState()).padding(10.dp, 6.dp))
            Footer(when { clear -> "Удалить все ${current.size}"; discard -> "Отбросить"; else -> "Повторить" },
                ::close, retry = writeFailed, danger = !writeFailed) {
                when { clear -> apply(emptyList()); discard -> dismiss(); else -> submit() }
                clear = false
                discard = false
            }
        }
    }
}
