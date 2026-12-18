@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)

package org.miga.android

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.*
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.input.key.*
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.semantics.*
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
internal fun SiteAction(label: String, onClick: () -> Unit, enabled: Boolean = true,
                        primary: Boolean = false, modifier: Modifier = Modifier) {
    VpsButton(onClick, active.current && enabled, modifier, primary) {
        Text(label, textAlign = TextAlign.Center)
    }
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
    VpsPanel {
        if (tone == Tone.Error || tone == Tone.Offer || check.isBusy || c.publishedNow != null) {
            Banner(tone, title, desc, last)
        } else if (c.page == MirrorPage.SUMMARY) {
            VpsTitle(title)
            VpsHint(listOf(c.checked, if (folder) "С устройства" else "GitHub Releases",
                channelName(c.channel)).filter { it.isNotBlank() }.joinToString(" · "))
            if (check.state != SiteUpdateState.UP_TO_DATE && data != null) VpsHint(desc)
            VpsHint(when {
                folder -> "Ручная публикация из папки. Автопубликация отключена."
                !c.enabled -> "Ежечасные проверки приостановлены до включения сайта."
                else -> "Сервер проверяет GitHub и публикует новые релизы раз в час. Ручная проверка не меняет расписание."
            })
        } else if (data != null && check.state != SiteUpdateState.UP_TO_DATE) VpsHint(desc)
        if (folder) SiteAction("Выбрать папку", pick, c.canChange, !check.available, Modifier.fillMaxWidth())
        else SiteAction("Проверить обновления", { c.run("probe") }, c.canChange,
            c.page == MirrorPage.SUMMARY && !check.available, Modifier.fillMaxWidth())
        if (c.page == MirrorPage.SETTINGS && check.state == SiteUpdateState.UP_TO_DATE && c.checked.isNotBlank())
            VpsHint("$title · ${c.checked}")
        if (check.available) SiteAction("Опубликовать $latest", { c.run("publish") },
            c.canChange, true, Modifier.fillMaxWidth())
    }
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
            else if (c.upgraded)
                Banner(Tone.Ok, "Сайт обновлён",
                    "Версия $bundled. Опубликованные релизы сохранены.")
        -1 -> Banner(if (c.upgradeError) Tone.Error else Tone.Info,
            if (c.upgradeError) "Ошибка установки. Повторите попытку." else "Доступно обновление сайта",
            (if (!c.compatible) "Для публикации релизов сначала обновите сайт. " else "") +
                "Версия ${c.revision} → $bundled. Релизы не изменятся.") {
            SiteAction("Обновить сайт", { c.action = "components" }, c.canChange,
                !c.updateCheck.available, Modifier.fillMaxWidth())
        }
    }
    Column(Modifier.fillMaxWidth()) {
        Column(Modifier.fillMaxWidth().clickable(enabled = active.current, role = Role.Button,
            onClickLabel = "Подробнее") { c.showDetails = !c.showDetails }) {
            Label("Модуль сайта · ${c.revision ?: "версия неизвестна"}", 14, true)
            VpsHint(if (c.comparison == 0 && c.compatible) "Установлена актуальная версия" else "Подробнее")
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
    if (!c.configured) {
        VpsPanel {
            if (!c.ready) {
                Label(c.panel.statusText)
                if (c.task == null) SiteAction("Проверить состояние", { c.run("status") })
            } else {
                VpsTitle("Сайт ещё не настроен")
                VpsHint("Укажите адрес, чтобы настроить публикацию релизов.")
                SiteAction("Настроить сайт", { c.page = MirrorPage.SETTINGS; c.tab = MirrorTab.SITE },
                    primary = true, modifier = Modifier.fillMaxWidth())
            }
        }
        return
    }
    VpsPanel {
        val url = c.links.siteUrl
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Label(if (c.enabled) "● Сайт включён" else "● Сайт отключён", 14, true,
                Modifier.align(Alignment.CenterVertically),
                if (!c.enabled) cs.onSurfaceVariant else if (dark) Color(0xFF70DFBA) else Color(0xFF007959))
            Label(when (c.reply?.optString("site_mode")) {
                "full" -> "Полный"
                "light" -> "Лёгкий"
                else -> "Режим неизвестен"
            }, 12, modifier = Modifier.background(cs.surfaceContainer, RoundedCornerShape(6.dp)).padding(5.dp))
        }
        VpsTitle(url ?: c.origin)
        c.panel.https?.takeIf { it.state != "working" }?.let { VpsHint(it.text) }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            SiteAction("Открыть сайт", { open(url) }, url != null, modifier = Modifier.weight(42f))
            SiteAction("Копировать ссылку", { c.copyLink(url) }, url != null, modifier = Modifier.weight(56f))
        }
    }
    VpsPanel {
        val release = siteReleaseRef(c.reply)
        VpsTitle("Публикация" + (release?.sequence?.takeIf { it > 0 }?.let { " №$it" } ?: ""))
        if (release == null) VpsHint("Релизы ещё не опубликованы.")
        else for (platform in listOf("Windows · MSI", "Android · APK")) {
            Column {
                HorizontalDivider(color = cs.outlineVariant)
                Row(Modifier.padding(top = 5.dp, bottom = 3.dp)) {
                    Label(platform, modifier = Modifier.weight(1f))
                    Label(release.release, bold = true)
                }
            }
        }
        VpsHint(if (c.channel == c.publishedChannel || release == null) "Канал · ${channelName(c.channel)}" else c.channelLabel)
    }
    if (c.comparison == -1 && c.compatible && c.updateCheck.available)
        Label("Обновления независимы. Порядок любой, рекомендуем сначала опубликовать релиз.",
            modifier = Modifier.padding(bottom = 7.dp))
    Releases(c, pick)
    VpsPanel {
        Portal(c)
        SiteAction("Полная настройка…", { c.page = MirrorPage.SETTINGS; c.tab = MirrorTab.SITE },
            modifier = Modifier.fillMaxWidth())
    }
}

private fun channelName(channel: String) = when (channel) {
    "stable" -> "Стабильный"
    "qa" -> "Тестовый (qa)"
    else -> channel.ifBlank { "не выбран" }
}

@Composable
internal fun SiteChoice(label: String, options: List<String>, selected: Int, enabled: Boolean, select: (Int) -> Unit) {
    var expanded by remember { mutableStateOf(false) }
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Label(label)
        Box {
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp)
                .border(1.dp, cs.outlineVariant, RoundedCornerShape(9.dp))
                .semantics { contentDescription = label }.clickable(enabled, role = Role.Button) {
                    expanded = true
                }.padding(start = 15.dp, end = 6.dp), verticalAlignment = Alignment.CenterVertically) {
                Label(options[selected], modifier = Modifier.weight(1f))
                VpsChevron(expanded, cs.onSurface, small = true)
            }
            DropdownMenu(expanded, { expanded = false }) {
                options.forEachIndexed { index, option ->
                    DropdownMenuItem({ Label(option) }, { select(index); expanded = false })
                }
            }
        }
    }
}

@Composable
private fun Updates(c: MirrorController, pick: () -> Unit) {
    VpsPanel {
        VpsTitle("Обновления")
        SiteChoice("Источник", listOf("Официальный", "С устройства"), if (c.sourceFolder) 1 else 0, c.canChange) {
            c.sourceFolder = it == 1
            c.sourceEdited = true
        }
        VpsHint("Официальный — GitHub Releases раз в час. С устройства — вручную.")
        val channels = listOf("stable", "qa")
        SiteChoice("Канал", channels.map(::channelName), channels.indexOf(c.selectedChannel).coerceAtLeast(0), c.canChange) {
            c.chosenChannel = channels[it]
        }
        VpsHint("Опубликованные файлы сохранятся до следующей публикации.")
        if (c.sourceFolder) c.folder?.let { VpsHint(it.msi.name) }
    }
    if (c.dirty || !c.compatible) VpsHint("Для публикации нужен настроенный сайт с актуальным модулем и сохранёнными параметрами.")
    else Releases(c, pick)
    if (c.configured) {
        val url = (c.reply?.opt("update_url") as? String) ?: "${c.origin}/update/${c.publishedChannel.ifBlank { c.channel }}/v2/manifest.json"
        var expanded by remember { mutableStateOf(false) }
        TextButton({ expanded = !expanded }) { Text("Адрес обновлений ⌄") }
        if (expanded) VpsPanel {
            Label(url)
            SiteAction("Копировать адрес", { c.copyLink(url) })
        }
    }
}

@Composable
private fun ColumnScope.Settings(c: MirrorController, pick: () -> Unit, open: (String?) -> Unit) {
    val names = listOf("Сайт", "Обновления", "Доступ владельца", "Дополнительно")
    val focus = remember { List(4) { FocusRequester() } }
    Column(Modifier.padding(horizontal = 12.dp, vertical = 6.dp).selectableGroup()
        .semantics { contentDescription = "Настройки сайта" }, verticalArrangement = Arrangement.spacedBy(4.dp)) {
        repeat(2) { row ->
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                repeat(2) { column ->
                    val i = row * 2 + column
                    val selected = c.tab.ordinal == i
                    val shape = RoundedCornerShape(9.dp)
                    Box(Modifier.weight(1f).heightIn(min = 48.dp)
                        .background(if (selected) cs.secondaryContainer else Color.Transparent, shape)
                        .border(1.dp, cs.outlineVariant, shape)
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
                        Text(names[i], Modifier.padding(4.dp), fontWeight = FontWeight.Medium, fontSize = 14.sp,
                            lineHeight = 20.sp, letterSpacing = 0.14.sp, textAlign = TextAlign.Center,
                            color = if (selected) cs.onSecondaryContainer else cs.onSurface)
                    }
                }
            }
        }
    }
    HorizontalDivider(color = cs.outlineVariant)
    Column(Modifier.fillMaxWidth().weight(1f).vpsScroll(key(c.tab) { rememberScrollState() })
        .padding(12.dp).semantics { paneTitle = names[c.tab.ordinal] },
        verticalArrangement = Arrangement.spacedBy(12.dp)) {
        if (c.dirty) Label("Есть несохранённые изменения", 14, true,
            Modifier.semantics { liveRegion = LiveRegionMode.Polite }, if (dark) Color(0xFFFFCE70) else Color(0xFF844900))
        RuntimeErrorNote(c)
        SiteBusy(c)
        SiteNotice(c)
        when (c.tab) {
            MirrorTab.SITE -> MirrorSiteTab(c)
            MirrorTab.UPDATES -> Updates(c, pick)
            MirrorTab.OWNER -> if (c.configured) MirrorOwnerTab(c, open) else VpsPanel { Label("Сначала настройте сайт.") }
            MirrorTab.ADVANCED -> MirrorAdvancedTab(c, pick)
        }
    }
    HorizontalDivider(color = cs.outlineVariant)
    val saveSource = !c.installing && c.updatesDirty && (!c.siteDirty || c.tab == MirrorTab.UPDATES)
    FlowRow(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 6.dp),
        horizontalArrangement = Arrangement.spacedBy(4.dp, Alignment.End)) {
        SiteAction(if (!c.installing && c.siteDirty && c.updatesDirty) {
            if (saveSource) "Сохранить обновления" else "Сохранить сайт"
        } else "Сохранить настройки",
            { if (saveSource) c.action = "source" else c.requestApply() },
            c.canChange && (if (saveSource) c.compatible else c.planAddress.isNotBlank()), primary = true)
        SiteAction("Закрыть", { c.leave(true) })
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
internal fun MirrorWindow(c: MirrorController, pick: () -> Unit, open: (String?) -> Unit, detail: String) {
    val settings = c.page == MirrorPage.SETTINGS
    androidx.activity.compose.BackHandler { c.leave(settings) }
    CompositionLocalProvider(active provides (c.task == null)) {
        Column(Modifier.fillMaxSize().background(cs.surface).imePadding()) {
            VpsHeader(if (settings) "Полная настройка" else "Сайт загрузок", { c.leave(settings) },
                detail = if (settings) null else detail)
            if (settings) HorizontalDivider(color = cs.outlineVariant)
            if (settings) Settings(c, pick, open)
            else Column(Modifier.weight(1f).fillMaxWidth().vpsScroll(rememberScrollState()).padding(12.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Summary(c, pick, open)
                RuntimeErrorNote(c)
                SiteBusy(c)
                SiteNotice(c)
            }
        }
    }
    CompositionLocalProvider(active provides true) {
        c.exitToSummary?.let { summary ->
            Confirmation("Выйти без сохранения?", "Изменения адреса, режима, канала или источника будут потеряны.",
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
