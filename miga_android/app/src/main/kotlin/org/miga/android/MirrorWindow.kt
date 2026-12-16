@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)

package org.miga.android

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.focus.*
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.input.key.*
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties

private val dark @Composable get() = MaterialTheme.colorScheme.background.luminance() < .45f
private val cs @Composable get() = MaterialTheme.colorScheme
private val active = compositionLocalOf { true }

@Composable
private fun Label(value: String, size: Int = 14, bold: Boolean = false, modifier: Modifier = Modifier,
                  color: Color = cs.onSurface, center: Boolean = false) {
    Text(value, modifier, color, fontWeight = if (bold) FontWeight.Bold else FontWeight.Normal,
        fontSize = size.sp, lineHeight = (size * 1.4).sp, letterSpacing = 0.sp,
        textAlign = if (center) TextAlign.Center else TextAlign.Start)
}

@Composable
private fun Small(value: String) = Label(value, 12, modifier = Modifier.padding(vertical = 6.dp),
    color = cs.onSurfaceVariant)

@Composable
private fun Actions(content: @Composable FlowRowScope.() -> Unit) =
    FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp),
        verticalArrangement = Arrangement.spacedBy(6.dp), content = content)

@Composable
internal fun SiteAction(label: String, onClick: () -> Unit, enabled: Boolean = true,
                        primary: Boolean = false, modifier: Modifier = Modifier) {
    val interactive = active.current && enabled
    val shape = RoundedCornerShape(4.dp)
    var focused by remember { mutableStateOf(false) }
    Box(modifier.heightIn(min = 46.dp).alpha(if (interactive) 1f else .48f)
        .background(if (primary) cs.primary else if (dark) Color(0x10FFFFFF) else Color.White, shape)
        .border(if (focused) 2.dp else 1.dp, when {
            focused -> cs.onSurface
            primary -> cs.primary
            else -> cs.outline
        }, shape).onFocusChanged { focused = it.isFocused }
        .clickable(enabled = interactive, role = Role.Button, onClick = onClick)
        .padding(horizontal = 13.dp, vertical = 6.dp), contentAlignment = Alignment.Center) {
        Label(label, 13, primary, color = if (primary) cs.onPrimary else cs.onSurface, center = true)
    }
}

@Composable
private fun CardBlock(content: @Composable ColumnScope.() -> Unit) {
    Column(Modifier.fillMaxWidth().padding(bottom = 13.dp)
        .background(cs.surfaceVariant, RoundedCornerShape(8.dp))
        .border(1.dp, cs.outlineVariant, RoundedCornerShape(8.dp)).padding(11.dp),
        content = content)
}

private enum class Tone(val symbol: String, val bg: Long, val line: Long, val icon: Long, val night: Long) {
    Offer("↑", 0xFFFFF8E6, 0xFFE9D296, 0xFF885700, 0xFFFFCC66),
    Error("!", 0xFFFFF1F0, 0xFFF1C1BB, 0xFFA91C19, 0xFFFF9898),
    Info("ⓘ", 0xFFEDF6FF, 0xFFBDD9EF, 0xFF00619C, 0xFF69CAFF),
    Ok("✓", 0xFFECF8ED, 0xFFBCDDC0, 0xFF19652C, 0xFF76CE6A)
}

@Composable
private fun Banner(tone: Tone, title: String, text: String, last: String = "",
                   actions: (@Composable ColumnScope.() -> Unit)? = null) {
    val shape = RoundedCornerShape(8.dp)
    val icon = Color(if (dark) tone.night else tone.icon)
    Column(Modifier.fillMaxWidth().padding(top = 10.dp, bottom = 8.dp)
        .background(if (dark) Color(0xFF292929) else Color(tone.bg), shape)
        .border(1.dp, if (dark) icon else Color(tone.line), shape).padding(11.dp)) {
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            Label(tone.symbol, 17, true, Modifier.clearAndSetSemantics {}, icon)
            Column(Modifier.weight(1f).semantics(mergeDescendants = true) { liveRegion = LiveRegionMode.Polite }) {
                Label(title, 14, true)
                Label(text, 13)
                if (last.isNotBlank()) Label(last, 12, modifier = Modifier.padding(top = 6.dp), color = cs.onSurfaceVariant)
            }
        }
        if (actions != null) {
            Spacer(Modifier.height(10.dp))
            Column(verticalArrangement = Arrangement.spacedBy(6.dp), content = actions)
        }
    }
}

@Composable
private fun Releases(c: MirrorController, pick: () -> Unit) {
    val folder = c.source == "folder"
    if (!c.compatible) return
    if ((!folder && !c.github) || c.origin.isBlank() || c.channel !in listOf("qa", "stable")) {
        Banner(Tone.Info, "Проверьте источник и канал", "Откройте «Полная настройка…» → «Обновления».")
        return
    }
    val check = c.updateCheck
    val latest = check.latest?.release.orEmpty()
    val data = siteUpdateBanner(check, c.enabled, c.publicationLabel)
    val title = when {
        c.publishedNow != null -> "Опубликован ${c.publishedNow}"
        check.isBusy -> "Проверка обновлений"
        folder && check.available -> "Комплект $latest проверен"
        check.errorCode == "github_unavailable" -> "GitHub недоступен"
        check.errorCode == "signature_invalid" -> "Неверная подпись релиза"
        else -> data?.title ?: if (folder) "Релизы из папки" else "Проверьте обновления"
    }
    val desc = when {
        c.publishedNow != null -> "Windows MSI и Android APK доступны для скачивания."
        check.errorCode == "github_unavailable" -> "Проверьте соединение и повторите проверку."
        check.isBusy || data == null -> if (folder) "Выберите папку с подписанным комплектом MSI и APK."
            else "Источник · GitHub, канал ${c.channel.uppercase()}"
        else -> data.text
    }
    val tone = when {
        data?.warning == true -> Tone.Offer
        data?.error == true -> Tone.Error
        data?.success == true -> Tone.Ok
        else -> Tone.Info
    }
    val last = if (c.checked.isBlank() || check.isBusy) "" else
        "Последняя проверка · ${c.checked} · " + when {
            check.available -> "Найден релиз $latest"
            c.publishedNow != null -> "Обновлений нет"
            else -> title
        }
    Banner(tone, title, desc, last) {
        if (folder) SiteAction("Выбрать папку", pick, c.canChange, !check.available, Modifier.fillMaxWidth())
        else SiteAction("Проверить обновления", { c.run("probe") }, c.canChange, modifier = Modifier.fillMaxWidth())
        if (check.available) SiteAction("Опубликовать $latest", { c.run("publish") },
            c.canChange, true, Modifier.fillMaxWidth())
    }
    Small(when {
        folder -> "Ручная публикация из папки. Автопубликация отключена."
        !c.enabled -> "Ежечасные проверки приостановлены до включения сайта."
        else -> "Сервер проверяет GitHub и публикует новые релизы раз в час. Ручная проверка и публикация не меняют расписание."
    })
    (c.reply?.opt("last_error") as? String)?.takeIf { it.isNotBlank() }?.let { Small(siteFailure(it)) }
}

@Composable
private fun Portal(c: MirrorController) {
    val bundled = BuildConfig.SITE_REVISION
    val blocked = "Совместимость не подтверждена. Публикация заблокирована. Нажмите «Проверить состояние»."
    when (c.comparison) {
        null -> Banner(Tone.Info, "Версия сайта неизвестна", if (!c.compatible || !c.ready) blocked else
            "Совместимость подтверждена. Релизы можно публиковать независимо от версии сайта. Нажмите «Проверить состояние», чтобы уточнить версию.")
        1 -> Banner(Tone.Info, "На сервере более новая версия сайта", "Понижение версии отключено." +
            if (c.compatible) "" else " $blocked")
        0 -> if (!c.compatible) Banner(Tone.Info, "Проверьте состояние сайта", blocked)
            else if (c.upgraded || c.page == MirrorPage.SETTINGS)
                Banner(Tone.Ok, if (c.upgraded) "Сайт обновлён" else "Сайт актуален",
                    "Версия $bundled. Опубликованные релизы сохранены.")
        -1 -> Banner(if (c.upgradeError) Tone.Error else Tone.Info,
            if (c.upgradeError) "Ошибка установки. Повторите попытку." else "Доступно обновление сайта",
            (if (!c.compatible) "Для публикации релизов сначала обновите сайт. " else "") +
                "Версия ${c.revision} → $bundled. Релизы не изменятся.") {
            SiteAction("Обновить сайт", { c.action = "components" }, c.canChange,
                !c.updateCheck.available || c.page == MirrorPage.SETTINGS, Modifier.fillMaxWidth())
        }
    }
    val shape = RoundedCornerShape(4.dp)
    Column(Modifier.fillMaxWidth().background(cs.surfaceVariant, shape).border(1.dp, cs.outlineVariant, shape)) {
        Row(Modifier.fillMaxWidth().heightIn(min = 46.dp).clickable(enabled = active.current, role = Role.Button) {
            c.showDetails = !c.showDetails
        }.padding(11.dp), horizontalArrangement = Arrangement.SpaceBetween) {
            Label("Подробнее", 13)
            Label(if (c.showDetails) "⌃" else "⌄", 13)
        }
        if (c.showDetails) {
            val source = when (c.source) {
                "folder" -> "Папка"
                "github" -> "GitHub Releases · Nspection/miga"
                else -> "не выбран"
            }
            Label("Источник релизов · $source\nПоставка сайта — модуль и портал. На сервере · " +
                "${c.revision ?: "неизвестна"}, в установленном APK · ${bundled.ifBlank { "неизвестна" }}.\n" +
                "Схема определяет совместимость данных. Схема ${c.reply?.opt("portal_schema") as? Number ?: "неизвестна"}. " +
                "Версии модуля могут отличаться при одной схеме.\nЛокальный клиент · ${BuildConfig.VERSION_NAME}. " +
                "Проверка состояния ничего не публикует.", 13, modifier = Modifier.padding(12.dp))
        }
    }
}

@Composable
private fun Summary(c: MirrorController, pick: () -> Unit, open: (String?) -> Unit) {
    Label("Сайт загрузок", 18, true, Modifier.padding(bottom = 10.dp).semantics { heading() })
    if (!c.configured) {
        CardBlock {
            if (!c.ready) {
                Label(c.panel.statusText)
                if (c.task == null) SiteAction("Проверить состояние", { c.run("status") })
            } else {
                Label("Сайт ещё не настроен", 17, true)
                Label("Укажите адрес, чтобы настроить публикацию релизов.", modifier = Modifier.padding(vertical = 7.dp))
            }
        }
        return
    }
    CardBlock {
        val url = c.links.siteUrl
        Label(url ?: c.origin, 17, true)
        val https = c.panel.https
        val state = if (!c.enabled) "Сайт отключён." else "Сайт включён."
        Label("$state " + (if (https?.state == "working") "HTTPS работает." else https?.text.orEmpty()) +
            " ${c.channelLabel}", modifier = Modifier.padding(top = 7.dp))
        val v = siteReleaseRef(c.reply)?.release
        Label(if (v == null) "Релизы ещё не опубликованы." else "Windows · MSI $v　 Android · APK $v",
            modifier = Modifier.padding(vertical = 7.dp))
        Actions {
            SiteAction("Открыть сайт", { open(url) }, url != null)
            SiteAction("Копировать ссылку", { c.copyLink(url) }, url != null)
            SiteAction("Проверить состояние", { c.run("status") })
        }
    }
    if (c.comparison == -1 && c.compatible && c.updateCheck.available)
        Label("Обновления независимы. Порядок любой, рекомендуем сначала опубликовать релиз.",
            modifier = Modifier.padding(bottom = 7.dp))
    Releases(c, pick)
    Portal(c)
}

@Composable
internal fun AddressField(c: MirrorController) {
    Label("Адрес сайта", 15, true)
    Label("Адрес HTTPS", modifier = Modifier.padding(top = 7.dp))
    BasicTextField(c.domain, {
        c.domain = it
        c.domainEdited = true
        c.report = null
    }, Modifier.fillMaxWidth().padding(bottom = 7.dp).semantics { contentDescription = "Адрес HTTPS" }
        .heightIn(min = 46.dp).background(if (dark) Color(0xFF404040) else Color.White, RoundedCornerShape(4.dp))
        .border(1.dp, cs.outline, RoundedCornerShape(4.dp)).padding(horizontal = 13.dp, vertical = 13.dp),
        enabled = c.canChange, singleLine = true, textStyle = TextStyle(color = cs.onSurface, fontSize = 13.sp),
        cursorBrush = SolidColor(cs.primary))
}

@Composable
private fun Updates(c: MirrorController, pick: () -> Unit) {
    CardBlock {
        Label("Канал выпусков", 15, true)
        Label("Канал", modifier = Modifier.padding(top = 7.dp))
        var expanded by remember { mutableStateOf(false) }
        Box {
            Row(Modifier.fillMaxWidth().heightIn(min = 46.dp)
                .background(if (dark) Color(0xFF404040) else Color.White, RoundedCornerShape(4.dp))
                .border(1.dp, cs.outline, RoundedCornerShape(4.dp))
                .semantics { contentDescription = "Канал" }.clickable(enabled = c.canChange, role = Role.Button) {
                    expanded = true
                }.padding(horizontal = 13.dp), horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically) {
                Label(c.selectedChannel, 13)
                Label("⌄")
            }
            DropdownMenu(expanded, { expanded = false }) {
                listOf("qa", "stable").forEach {
                    DropdownMenuItem({ Label(it) }, { c.chosenChannel = it; expanded = false })
                }
            }
        }
    }
    CardBlock {
        Column(Modifier.fillMaxWidth().border(1.dp, cs.outlineVariant, RoundedCornerShape(6.dp))
            .selectableGroup().semantics { contentDescription = "Источник обновлений" }.padding(10.dp)) {
            Label("Источник обновлений", 15, true)
            listOf("Автоматически (GitHub)", "Из папки").forEachIndexed { i, text ->
                val chosen = (i == 1) == c.sourceFolder
                Row(Modifier.heightIn(min = 46.dp).fillMaxWidth().selectable(chosen, c.canChange, Role.RadioButton) {
                    c.sourceFolder = i == 1
                    c.sourceEdited = true
                }, verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.size(18.dp).border(if (chosen) 5.dp else 1.5.dp,
                        if (chosen) cs.primary else cs.outline, CircleShape))
                    Label(text, modifier = Modifier.padding(start = 6.dp))
                }
            }
        }
        Label(if (c.sourceFolder) "Подписанный набор MSI и APK · " + (c.folder?.msi?.name ?: "папка не выбрана")
            else "GitHub Releases · Nspection/miga. Сервер публикует новые релизы каждый час.",
            modifier = Modifier.padding(vertical = 7.dp))
        if (c.configured) SiteAction("Сохранить источник и канал", { c.action = "source" }, c.canChange && c.compatible)
        else Small("Источник и канал сохранятся при настройке сайта.")
    }
    if (c.dirty || !c.compatible) Label("Для публикации нужен настроенный сайт с актуальным модулем и сохранёнными параметрами.")
    else Releases(c, pick)
    if (c.configured) CardBlock {
        Label("Адрес обновлений", 15, true)
        val url = (c.reply?.opt("update_url") as? String) ?: "${c.origin}/update/${c.publishedChannel.ifBlank { c.channel }}/v2/manifest.json"
        BasicTextField(url, {}, Modifier.padding(vertical = 7.dp).fillMaxWidth().heightIn(min = 46.dp)
            .semantics { contentDescription = "Адрес обновлений" }
            .background(if (dark) Color(0xFF373737) else Color(0xFFF1F3F5), RoundedCornerShape(4.dp))
            .border(1.dp, cs.outline, RoundedCornerShape(4.dp)).padding(13.dp),
            singleLine = true, readOnly = true, textStyle = TextStyle(color = cs.onSurface, fontSize = 13.sp))
        SiteAction("Копировать адрес", { c.copyLink(url) })
    }
}

@Composable
private fun ColumnScope.Settings(c: MirrorController, pick: () -> Unit, open: (String?) -> Unit) {
    Actions {
        SiteAction("← Сайт загрузок", { c.leave(true) }, modifier = Modifier.align(Alignment.CenterVertically))
        Label("Полная настройка", 18, true, Modifier.align(Alignment.CenterVertically).semantics { heading() })
    }
    val names = listOf("Сайт", "Обновления", "Доступ владельца", "Дополнительно")
    val focus = remember { List(4) { FocusRequester() } }
    Column(Modifier.padding(top = 10.dp, bottom = 4.dp).selectableGroup()
        .semantics { contentDescription = "Настройки сайта" }) {
        repeat(2) { row ->
            Row {
                repeat(2) { column ->
                    val i = row * 2 + column
                    val selected = c.tab.ordinal == i
                    val shape = RoundedCornerShape(4.dp)
                    Box(Modifier.weight(1f).heightIn(min = 48.dp)
                        .background(if (selected) cs.surfaceVariant else Color.Transparent, shape)
                        .border(1.dp, if (selected) cs.outline else Color.Transparent, shape)
                        .focusRequester(focus[i]).onPreviewKeyEvent {
                            val delta = when (it.key) {
                                Key.DirectionRight -> 1
                                Key.DirectionLeft -> -1
                                Key.DirectionUp, Key.DirectionDown -> 2
                                else -> 0
                            }
                            if (delta == 0 || it.type != KeyEventType.KeyDown || c.task != null) false else {
                                val next = (i + delta + 4) % 4
                                c.selectTab(MirrorTab.entries[next])
                                focus[next].requestFocus()
                                true
                            }
                        }.selectable(selected, active.current, Role.Tab) { c.selectTab(MirrorTab.entries[i]) },
                        contentAlignment = Alignment.Center) {
                        Label(names[i], 13, modifier = Modifier.padding(4.dp), center = true)
                        if (selected) Box(Modifier.align(Alignment.BottomCenter).fillMaxWidth().height(3.dp).background(cs.primary))
                    }
                }
            }
        }
    }
    val shape = RoundedCornerShape(6.dp)
    Column(Modifier.fillMaxWidth().weight(1f).verticalScroll(key(c.tab) { rememberScrollState() })
        .background(if (dark) cs.surface else Color(0xFFF3F5F7), shape)
        .border(1.dp, cs.outlineVariant, shape).padding(11.dp)
        .semantics { paneTitle = names[c.tab.ordinal] }) {
        Small("Изменения применяются после подтверждения. VPN и служба MIGA не перезапускаются.")
        if (c.dirty) Label("Есть несохранённые изменения", 14, true,
            Modifier.semantics { liveRegion = LiveRegionMode.Polite }, if (dark) Color(0xFFFFCE70) else Color(0xFF844900))
        RuntimeErrorNote(c)
        SiteBusy(c)
        SiteNotice(c)
        when (c.tab) {
            MirrorTab.SITE -> CardBlock { MirrorSiteTab(c) }
            MirrorTab.UPDATES -> Updates(c, pick)
            MirrorTab.OWNER -> if (c.configured) MirrorOwnerTab(c, open) else CardBlock { Label("Сначала настройте сайт.") }
            MirrorTab.ADVANCED -> {
                if (c.configured) {
                    CardBlock {
                        Label("Состояние сайта", 15, true)
                        Label("Обновление модуля и портала сохраняет опубликованные релизы и настройки.",
                            modifier = Modifier.padding(vertical = 7.dp))
                        SiteAction("Проверить состояние", { c.run("status") })
                    }
                    Portal(c)
                }
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) { MirrorAdvancedTab(c) }
            }
        }
    }
}

@Composable
internal fun safeDialogFocus(): Modifier {
    val focus = remember { FocusRequester() }
    val focused = LocalWindowInfo.current.isWindowFocused
    // Android touch mode normally excludes clickable controls from focus. Make the
    // safe choice eligible even before the first hardware key enters the dialog.
    LaunchedEffect(focused) {
        if (focused) focus.requestFocus()
    }
    return Modifier.focusProperties { canFocus = true }.focusRequester(focus)
}

@Composable
private fun Confirmation(title: String, body: String, yes: String, cancel: () -> Unit,
                         discard: Boolean = false, confirm: () -> Unit) {
    Dialog(cancel, DialogProperties(usePlatformDefaultWidth = false)) {
        Surface(Modifier.fillMaxWidth(.94f), shape = RoundedCornerShape(9.dp), border = BorderStroke(1.dp, cs.outlineVariant)) {
            Column(Modifier.verticalScroll(rememberScrollState()).padding(16.dp)) {
                Label(title, 17, true, Modifier.semantics { heading() })
                Label(body, modifier = Modifier.padding(top = 7.dp, bottom = 22.dp))
                FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp, Alignment.End),
                    verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    SiteAction(yes, confirm, primary = !discard)
                    SiteAction(if (discard) "Остаться" else "Отмена", cancel, primary = discard,
                        modifier = safeDialogFocus())
                }
            }
        }
    }
}

@Composable
internal fun MirrorWindow(c: MirrorController, pick: () -> Unit, open: (String?) -> Unit) {
    val palette = if (dark) darkColorScheme(
        background = Color(0xFF151617), surface = Color(0xFF202020), surfaceVariant = Color(0xFF2C2C2C),
        onSurface = Color(0xFFFAFAFA), onSurfaceVariant = Color(0xFFD0D0D0), primary = Color(0xFF60CDFF),
        onPrimary = Color(0xFF101010), outline = Color(0xFF9A9A9A), outlineVariant = Color(0xFF454545))
    else lightColorScheme(background = Color(0xFFE7EBEF), surface = Color(0xFFF6F7F8), surfaceVariant = Color.White,
        onSurface = Color(0xFF202124), onSurfaceVariant = Color(0xFF4E5862), primary = Color(0xFF0067A5),
        onPrimary = Color.White, outline = Color(0xFF747B83), outlineVariant = Color(0xFFD9DFE4))
    val settings = c.page == MirrorPage.SETTINGS
    MaterialTheme(colorScheme = palette) {
        Dialog({ c.leave(settings) }, DialogProperties(usePlatformDefaultWidth = false)) {
            Surface(Modifier.fillMaxSize(), color = cs.background) {
                val scroll = key(c.page) { rememberScrollState() }
                Box(Modifier.fillMaxSize().then(if (settings) Modifier else Modifier.verticalScroll(scroll)).padding(6.dp), contentAlignment = Alignment.TopCenter) {
                    CompositionLocalProvider(active provides (c.task == null)) {
                        Surface(Modifier.widthIn(max = 390.dp).fillMaxWidth(), shape = RoundedCornerShape(9.dp),
                            border = BorderStroke(1.dp, cs.outlineVariant)) {
                            Column(Modifier.then(if (settings) Modifier.fillMaxHeight() else Modifier).padding(horizontal = 11.dp).padding(bottom = 13.dp)) {
                                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                                    Label("M", 12, true, Modifier.size(17.dp).background(cs.primary, RoundedCornerShape(4.dp)), cs.onPrimary, true)
                                    Label("MIGA", 12, modifier = Modifier.weight(1f).padding(start = 8.dp))
                                    Box(Modifier.size(46.dp).semantics { contentDescription = "Закрыть окно" }
                                        .clickable(enabled = active.current, role = Role.Button) { c.leave(false) },
                                        contentAlignment = Alignment.Center) { Label("×", 17) }
                                }
                                Spacer(Modifier.height(6.dp))
                                if (settings) Settings(c, pick, open) else {
                                    Summary(c, pick, open)
                                    RuntimeErrorNote(c)
                                    SiteBusy(c)
                                    SiteNotice(c)
                                }
                                Spacer(Modifier.height(12.dp))
                                Actions {
                                    if (!settings && (c.configured || c.ready)) SiteAction(
                                        if (c.configured) "Полная настройка…" else "Настроить сайт",
                                        { c.page = MirrorPage.SETTINGS; c.tab = MirrorTab.SITE }, primary = !c.configured)
                                    SiteAction("Закрыть", { c.leave(false) })
                                }
                            }
                        }
                    }
                }
            }
        }
        c.exitToSummary?.let { summary ->
            Confirmation("Выйти без сохранения?", "Изменения адреса, канала или источника будут потеряны.",
                "Отказаться от изменений", { c.exitToSummary = null }, true) { c.leave(summary, true) }
        }
        c.updateConfirm?.let {
            val v = it.latest?.release
            Confirmation("Опубликовать релиз $v ${if (c.source == "folder") "из папки" else "с GitHub"}?",
                "${c.links.siteUrl} · ${c.channel.uppercase()}\n\nWindows MSI и Android APK · " +
                    (c.publicationLabel?.let { current -> "$current → " } ?: "") + "$v\n\nMIGA проверит подпись и целостность файлов. " +
                    "При ошибке текущая публикация сохранится.\n\nСайт, локальный клиент и VPN не изменятся.",
                "Опубликовать $v", { c.cancelPublication() }) {
                c.confirmSiteUpdate()
            }
        }
        if (c.action == "components") Confirmation("Обновить сайт до версии ${BuildConfig.SITE_REVISION}?",
            "${c.links.siteUrl}\n\nМодуль и портал · ${c.revision} → ${BuildConfig.SITE_REVISION} из установленного APK.\n\n" +
                "Настройки, опубликованные MSI и APK останутся без изменений. Служба VPN не перезапускается.",
            "Обновить", { c.action = null; c.notice = "Обновление сайта отменено." }) {
            c.action = null
            c.run("components")
        } else MirrorActionDialog(c)
        OwnerFirstDialog(c)
        OwnerSuccessDialog(c, open)
        OwnerCloseWarningDialog(c)
        MirrorProgressDialog(c)
    }
}
