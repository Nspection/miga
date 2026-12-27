package org.miga.android

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.text.BasicText
import androidx.compose.foundation.text.TextAutoSize
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.ScrollState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.launch
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.miga.core.ConnectionState
import org.miga.android.update.*

private const val githubUrl = "https://github.com/exzod-ik/miga"
private val activePhases = setOf(Phase.RUNNING, Phase.PARTIAL, Phase.NO_RESPONSE, Phase.REPLIED, Phase.LEGACY_REPLY,
    Phase.NETWORK_LOST, Phase.WAITING, Phase.RETRYING, Phase.BUSY)
internal fun editsLocked(phase: Phase) = phase in activePhases || phase in
    setOf(Phase.PREPARING, Phase.STARTING, Phase.STOPPING)
internal fun tunnelOn(phase: Phase) = phase in activePhases

private enum class Page { TUNNEL, PRIMARY_SERVER, SERVERS, SERVER_DETAILS, VPS, TRANSFER, ROUTES, SETTINGS, DIAGNOSTICS, ABOUT, UPDATES, UPDATE_SOURCE }
internal enum class RouteTab { APPS, DOMAINS, IP }
internal enum class Editor { NONE, ADD, ADD_ADMIN, SERVER, IP, DOMAIN }

@Composable
internal fun MigaApp(model: MigaViewModel, catalog: AppCatalogState, directAvailable: Boolean,
            onStart: (VpnLaunchSource) -> Unit, onStop: () -> Unit, onApply: (Boolean) -> Unit, onExit: () -> Unit,
            onDeleteConnection: (String, Boolean) -> Unit, applying: Boolean, applyError: String, onRoutesVisible: (Boolean) -> Unit,
            onThemeApplied: (dark: Boolean) -> Unit,
            externalFile: android.net.Uri? = null, onFileConsumed: () -> Unit = {}) {
    val context = LocalContext.current
    val uriHandler = LocalUriHandler.current
    val saved by model.settings.collectAsStateWithLifecycle()
    val applied by VpnState.applied.collectAsStateWithLifecycle()
    val status by model.status.collectAsStateWithLifecycle()
    val autoRestoreFailure by model.autoRestoreFailure.collectAsStateWithLifecycle()
    val startUpdateTunnel by rememberUpdatedState(onStart)
    DisposableEffect(model.update, saved != null) {
        if (saved == null) return@DisposableEffect onDispose { }
        val control = object : TunnelControl {
            override fun isActive() = editsLocked(model.status.value.phase)
            override fun start() = startUpdateTunnel(VpnLaunchSource.UPDATE_FOREGROUND)
        }
        model.update.tunnel = control
        onDispose {
            if (model.update.tunnel === control) model.update.tunnel = null
        }
    }
    val message by model.message.collectAsStateWithLifecycle()
    val theme by model.theme.collectAsStateWithLifecycle()
    val dirty by model.dirty.collectAsStateWithLifecycle()
    val pendingItems by model.pendingChanges.collectAsStateWithLifecycle()
    var pendingOpen by remember { mutableStateOf(false) }
    val hasAppliedLag = saved?.let { current -> applied?.let { live -> !sameAppliedNetwork(live, current) } } == true
    val applyAction = applyActionState(dirty, hasAppliedLag, applying, applyError.isNotBlank())
    val splitPrompt by model.splitPrompt.collectAsStateWithLifecycle()
    var exitPrompt by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    // MIGA-22: the presentation state (and its confirmed in-memory mark) is owned by the
    // long-lived coordinator (model.update.notice), not by this composition: switching pages,
    // returning from the background or recreating the activity never forgets an open card.
    val dark = when (theme) {
        ThemeChoice.SYSTEM -> androidx.compose.foundation.isSystemInDarkTheme()
        ThemeChoice.DARK -> true
        ThemeChoice.LIGHT -> false
    }
    SideEffect { onThemeApplied(dark) }
    val appColors = when {
        android.os.Build.VERSION.SDK_INT >= 31 && dark -> dynamicDarkColorScheme(context)
        android.os.Build.VERSION.SDK_INT >= 31 -> dynamicLightColorScheme(context)
        dark -> darkColorScheme()
        else -> lightColorScheme()
    }.withMigaBrand(dark)
    var openedProfile by rememberSaveable { mutableStateOf<String?>(null) }
    var pageName by rememberSaveable { mutableStateOf(Page.TUNNEL.name) }
    var settingsReturnPage by rememberSaveable { mutableStateOf(Page.SERVERS.name) }
    var editorName by rememberSaveable { mutableStateOf(Editor.NONE.name) }
    var sshVpsId by rememberSaveable { mutableStateOf<String?>(null) }
    var newSshServer by remember { mutableStateOf(false) }
    var newSshMirror by rememberSaveable { mutableStateOf<String?>(null) }
    var editingId by rememberSaveable { mutableStateOf<String?>(null) }
    var serverDetailsId by rememberSaveable { mutableStateOf<String?>(null) }
    var routeTabName by rememberSaveable { mutableStateOf(RouteTab.APPS.name) }
    var routeProfile by rememberSaveable { mutableStateOf<String?>(null) }
    var routeProfileChosen by rememberSaveable { mutableStateOf(false) }
    var manualOpen by rememberSaveable { mutableStateOf(false) }
    var listsFilter by rememberSaveable { mutableStateOf(ALL_LISTS) }
    var conflictPrompt by remember { mutableStateOf(false) }
    fun applyRules(exit: Boolean) {
        val config = saved
        if (config != null && !config.full.enabled && RoutePlan(config).conflicts.isNotEmpty()) conflictPrompt = true
        else onApply(exit)
    }
    var leaveAfterRename by remember(serverDetailsId, pageName) { mutableStateOf<(() -> Unit)?>(null) }
    val details = saved?.routeProfiles?.firstOrNull { it.id == serverDetailsId && pageName == Page.SERVER_DETAILS.name }
    var draftName by rememberSaveable(details?.id, details?.name) { mutableStateOf(details?.name.orEmpty()) }
    var renameError by remember(details?.id) { mutableStateOf("") }
    var renameBusy by remember(details?.id) { mutableStateOf(false) }
    // Read the live draft on every exit, including callbacks retained by nested rows.
    fun nameChanged() = details != null && draftName.trim() != details.name
    fun leaveDetails(next: () -> Unit) {
        if (renameBusy) return
        if (nameChanged()) leaveAfterRename = next else next()
    }
    fun saveName(next: () -> Unit = {}) {
        val profile = details ?: return
        if (renameBusy || applying) return
        leaveAfterRename = null
        val value = draftName.trim()
        if (value.isEmpty()) {
            renameError = "Введите название сервера."
            return
        }
        renameBusy = true
        renameError = ""
        model.renameProfile(profile.id, value, profile.address,
            onSuccess = { renameBusy = false; next() },
            onFailure = { renameBusy = false; renameError = it })
    }
    if (conflictPrompt) {
        AlertDialog(onDismissRequest = { conflictPrompt = false }, title = { Text("Конфликт маршрутов") },
            text = { Text("Перед применением раздельного режима исправьте пересечения активных правил разных серверов.") },
            confirmButton = { TextButton({
                conflictPrompt = false
                leaveDetails {
                    manualOpen = false
                    listsFilter = ALL_LISTS
                    pageName = Page.ROUTES.name
                }
            }) { Text("К спискам") } },
            dismissButton = { TextButton({ conflictPrompt = false }) { Text("Отмена") } })
    }
    var advanced by rememberSaveable { mutableStateOf(false) }
    var search by rememberSaveable { mutableStateOf("") }
    var assignedOnly by rememberSaveable { mutableStateOf(false) }
    fun addConnection() {
        editingId = null
        editorName = Editor.ADD.name
    }
    val snack = remember { SnackbarHostState() }
    val pendingInvitations by model.invitationRecovery.collectAsStateWithLifecycle()
    var recoverInvitation by remember { mutableStateOf<ContinuingInvitation?>(null) }
    var recoveryList by remember { mutableStateOf(false) }
    var unavailableRecovery by remember { mutableStateOf<InvitationRecoveryEntry?>(null) }
    LaunchedEffect(model) {
        try { model.refreshInvitationRecovery() }
        catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
        catch (_: Exception) { snack.showSnackbar("Не удалось прочитать журнал импорта приглашений.") }
    }
    val serverScroll = rememberScrollState()
    val updateScroll = rememberScrollState()
    val updateUi by model.update.state.collectAsStateWithLifecycle()
    var handledUpdateCheckId by rememberSaveable { mutableStateOf(0L) }
    val needInvitation = stringResource(R.string.invitation_required)
    val needRoutes = stringResource(R.string.need_routes)
    val needPublicRules = stringResource(R.string.need_public_rules)
    val selectFullServer = stringResource(R.string.select_full_server)
    val startFailed = stringResource(R.string.state_unavailable)
    val githubOpenFailed = stringResource(R.string.github_open_failed)
    val page = Page.valueOf(pageName)
    var managing by rememberSaveable(sshVpsId) { mutableStateOf(false) }
    val editor = Editor.entries.firstOrNull { it.name == editorName } ?: Editor.NONE
    val invitationEditor = editor == Editor.ADD || editor == Editor.ADD_ADMIN || editor == Editor.SERVER
    val colors = if (page == Page.VPS || page == Page.SERVERS || invitationEditor) appColors.administrationColors(dark) else appColors
    val locked = editsLocked(status.phase)
    val selectedServer = details
    LaunchedEffect(page, selectedServer?.id, saved != null) {
        if (page == Page.SERVER_DETAILS && saved != null && selectedServer == null) pageName = Page.SERVERS.name
    }
    LaunchedEffect(externalFile) {
        if (externalFile != null) {
            leaveDetails {
                pageName = Page.SERVERS.name
                editorName = Editor.ADD.name
                editingId = null
            }
        }
    }
    LaunchedEffect(page, directAvailable) {
        if (page == Page.ROUTES && !directAvailable) routeTabName = RouteTab.APPS.name
    }
    LaunchedEffect(page) { onRoutesVisible(page == Page.ROUTES) }
    LaunchedEffect(page, updateUi.manualCheck, updateUi.checkId, updateUi.stage, updateUi.failurePhase) {
        val visible = page == Page.UPDATES
        if (UpdateManualResult.shouldToastNoUpdate(updateUi, visible, handledUpdateCheckId)) {
            handledUpdateCheckId = updateUi.checkId
            snack.showSnackbar("Нет доступных обновлений")
        } else if (UpdateManualResult.shouldConsumeAway(updateUi, visible, handledUpdateCheckId)) {
            // The result arrived while another page was open: consume it so returning to
            // the updates screen never scrolls or toasts unexpectedly.
            handledUpdateCheckId = updateUi.checkId
        } else if (visible && UpdateManualResult.shouldConsumeCheckFailure(updateUi, handledUpdateCheckId)) {
            handledUpdateCheckId = updateUi.checkId
        }
    }
    BackHandler(enabled = editor == Editor.NONE && page in setOf(Page.SETTINGS, Page.DIAGNOSTICS, Page.ABOUT, Page.UPDATES, Page.UPDATE_SOURCE)) {
        pageName = when (page) {
            Page.SETTINGS -> settingsReturnPage
            Page.UPDATE_SOURCE -> Page.UPDATES.name
            else -> Page.SETTINGS.name
        }
    }
    BackHandler(enabled = editor == Editor.NONE && page == Page.VPS && sshVpsId == null) {
        pageName = Page.SERVERS.name
    }
    BackHandler(enabled = editor == Editor.NONE && page in setOf(Page.PRIMARY_SERVER, Page.SERVER_DETAILS)) {
        leaveDetails { pageName = if (page == Page.PRIMARY_SERVER) Page.TUNNEL.name else Page.SERVERS.name }
    }
    BackHandler(enabled = dirty && editor == Editor.NONE && page in listOf(Page.TUNNEL, Page.SERVERS, Page.ROUTES, Page.TRANSFER)) {
        if (!applying) exitPrompt = true
    }
    LaunchedEffect(message) { if (message.isNotBlank() && message != "Loading settings") snack.showSnackbar(message) }
    LaunchedEffect(status.phase, status.message) {
        if (status.phase == Phase.UNAVAILABLE) snack.showSnackbar(startFailed)
    }
    val noticePageAllowed = !exitPrompt && !splitPrompt && !conflictPrompt
    val updateNotice: @Composable (Modifier) -> Unit = { noticeModifier ->
        UpdateOfferBanner(
            coordinator = model.update,
            dark = dark,
            tunnelActive = tunnelOn(status.phase),
            pageAllowed = noticePageAllowed,
            onOpenUpdates = {
                // After consent in the card open the standard Updates screen and make sure its
                // top (progress/permission/errors) is visible without a manual search.
                leaveDetails {
                    pageName = Page.UPDATES.name
                    scope.launch { updateScroll.scrollTo(0) }
                }
            },
            modifier = noticeModifier,
        )
    }
    MaterialTheme(colorScheme = colors) {
        leaveAfterRename?.let { next ->
            AlertDialog(onDismissRequest = { leaveAfterRename = null },
                title = { Text("Сохранить изменения имени?") },
                text = { Text("Название сервера изменено.") },
                confirmButton = { TextButton(enabled = !applying, onClick = { saveName(next) }) { Text("Сохранить") } },
                dismissButton = {
                    TextButton(onClick = {
                        leaveAfterRename = null
                        draftName = details?.name.orEmpty()
                        renameError = ""
                        next()
                    }) { Text("Не сохранять") }
                    TextButton(onClick = { leaveAfterRename = null }) { Text("Остаться") }
                })
        }
        recoverInvitation?.let { pending ->
            InvitationImportDialog(pending.input, model, applying, { recoverInvitation = null }, { deferred ->
                recoverInvitation = null
                scope.launch { snack.showSnackbar(if (deferred) "Замена VPN ожидает применения." else "Доступ сохранён.") }
            }, recovery = pending)
        }
        if (recoveryList) AlertDialog(onDismissRequest = { recoveryList = false },
            title = { Text("Незавершённые импорты") },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState())) {
                    pendingInvitations.forEach { entry ->
                        val input = entry.operation?.input
                        TextButton(onClick = {
                            recoveryList = false
                            if (entry.operation == null) unavailableRecovery = entry else recoverInvitation = entry.operation
                        }, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp), enabled = !applying) {
                            Text(if (input == null) entry.name else "${entry.name}\n${input.qr.address}:${input.qr.firstPort}–${input.qr.lastPort}")
                        }
                    }
                }
            }, confirmButton = { TextButton({ recoveryList = false }) { Text("Закрыть") } })
        unavailableRecovery?.let { entry ->
            AlertDialog(onDismissRequest = { unavailableRecovery = null },
                title = { Text("Недоступное приглашение") },
                text = { Text("Защищённые данные этой операции не удалось прочитать. Можно закрыть запись и попросить выдать новое приглашение.") },
                confirmButton = { TextButton({
                    scope.launch {
                        try { model.closeInvitationRecovery(entry.id); unavailableRecovery = null }
                        catch (cancelled: kotlinx.coroutines.CancellationException) { throw cancelled }
                        catch (_: Exception) { snack.showSnackbar("Не удалось закрыть запись импорта.") }
                    }
                }) { Text("Закрыть запись") } },
                dismissButton = { TextButton({ unavailableRecovery = null }) { Text("Позже") } })
        }
        if (exitPrompt) AlertDialog(onDismissRequest = { exitPrompt = false },
            title = { Text("Применить изменения перед выходом?") },
            confirmButton = { TextButton({ exitPrompt = false; applyRules(true) }) { Text("Применить") } },
            dismissButton = {
                Row {
                    TextButton({ exitPrompt = false; onExit() }) { Text("Выйти без сохранения") }
                    TextButton({ exitPrompt = false }) { Text("Отмена") }
                }
            })
        if (splitPrompt) AlertDialog(onDismissRequest = { model.answerSplit(false) },
            title = { Text("Включить раздельное туннелирование?") },
            text = { Text("Добавлено первое правило маршрутизации.") },
            confirmButton = { TextButton({ model.answerSplit(true) }) { Text("Включить") } },
            dismissButton = { TextButton({ model.answerSplit(false) }) { Text("Отмена") } })
        if (pendingOpen) AlertDialog(onDismissRequest = { pendingOpen = false },
            title = { Text("Что ожидает применения") },
            text = { Column {
                pendingItems.forEach { Text("• $it", Modifier.padding(vertical = 2.dp)) }
                if (hasAppliedLag) Text("Сохранённые настройки ещё не применены к текущему подключению.")
                if (pendingItems.isNotEmpty()) TextButton({ pendingOpen = false; model.discardChanges()
                    scope.launch { snack.showSnackbar(if (hasAppliedLag) "Несохранённые изменения отменены" else "Изменения отменены") }
                }) { Text("Отменить изменения") }
            } },
            confirmButton = { TextButton({ pendingOpen = false }) { Text("Закрыть") } })
        Scaffold(
            modifier = Modifier.fillMaxSize(),
            containerColor = colors.background,
            contentColor = colors.onBackground,
            snackbarHost = { SnackbarHost(snack) },
            topBar = {
                if (editor == Editor.NONE && pendingInvitations.isNotEmpty() && saved != null) {
                    Column(Modifier.fillMaxWidth().statusBarsPadding().padding(horizontal = 12.dp)) {
                        TextButton({ recoveryList = true }, Modifier.heightIn(min = 48.dp), enabled = !applying) {
                            Text("Продолжить импорт (${pendingInvitations.size})")
                        }
                    }
                }
            },
            bottomBar = {
                if (editor == Editor.NONE)
                    BoxWithConstraints {
                        val section = when (page) {
                            Page.VPS, Page.SERVER_DETAILS -> Page.SERVERS
                            Page.PRIMARY_SERVER -> Page.TUNNEL
                            else -> page
                        }
                        val navPages = listOf(Page.TUNNEL, Page.SERVERS, Page.ROUTES, Page.TRANSFER)
                        val perRow = if (maxWidth / LocalDensity.current.fontScale < 200.dp) 2 else 4
                        Column(Modifier.background(colors.surface).windowInsetsPadding(NavigationBarDefaults.windowInsets)) {
                            HorizontalDivider(color = colors.outlineVariant)
                            if (page != Page.TUNNEL && (pendingItems.isNotEmpty() || applyAction.visible))
                                TextButton(onClick = { pendingOpen = true }, modifier = Modifier.fillMaxWidth().semantics {
                                    contentDescription = "Что ожидает применения · ${pendingItems.size + if (hasAppliedLag) 1 else 0}"
                                    liveRegion = LiveRegionMode.Polite
                                }) { Text("Что ожидает применения · ${pendingItems.size + if (hasAppliedLag) 1 else 0}") }
                            if (page != Page.TUNNEL && applyAction.visible) Button(onClick = { applyRules(false) },
                                enabled = applyAction.enabled,
                                modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 4.dp).semantics {
                                    contentDescription = applyAction.label
                                    stateDescription = applyAction.status
                                    liveRegion = LiveRegionMode.Polite
                                }) {
                                Text(applyAction.label)
                            }
                            navPages.chunked(perRow).forEach { row ->
                                Row(Modifier.fillMaxWidth().padding(horizontal = 6.dp, vertical = 2.dp),
                                    horizontalArrangement = Arrangement.spacedBy(3.dp)) {
                                    row.forEach { item ->
                                        val selected = section == item
                                        val text = when {
                                            selected -> colors.onSecondaryContainer
                                            dark -> colors.onSurfaceVariant
                                            else -> Color(0xFF15253B)
                                        }
                                        Column(Modifier.weight(1f).heightIn(min = 54.dp).clip(RoundedCornerShape(10.dp))
                                            .background(if (selected) colors.secondaryContainer else Color.Transparent)
                                            .selectable(selected = selected, role = Role.Tab, onClick = { leaveDetails { pageName = item.name } })
                                            .padding(horizontal = 3.dp, vertical = 3.dp),
                                            verticalArrangement = Arrangement.spacedBy(1.dp, Alignment.CenterVertically),
                                            horizontalAlignment = Alignment.CenterHorizontally) {
                                            Icon(painterResource(pageIcon(item)), null, tint = text, modifier = Modifier.size(18.dp))
                                            Text(if (item == Page.ROUTES) "Маршруты" else pageTitle(item),
                                                style = MaterialTheme.typography.labelSmall.copy(letterSpacing = 0.sp),
                                                color = text, textAlign = TextAlign.Center, maxLines = 2,
                                                fontWeight = if (selected) FontWeight.Medium else FontWeight.Normal)
                                        }
                                    }
                                }
                            }
                        }
                    }
            }
        ) { padding ->
            Box(Modifier.fillMaxSize().padding(padding)) {
            val base = Modifier.fillMaxSize()
            if (invitationEditor && saved != null) {
                fun leave() { editingId = null; onFileConsumed(); editorName = Editor.NONE.name }
                BackHandler { leave() }
                Column(base.imePadding()) {
                    val target = saved!!.profiles.firstOrNull { it.id == editingId }.takeIf { editor == Editor.SERVER || editor == Editor.ADD_ADMIN }
                    val administration = editor == Editor.ADD_ADMIN
                    VpsHeader("Импорт приглашения", back = ::leave)
                    Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(12.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        PackageActions(saved!!, applying, model, adding = true, replacing = target, externalFile = externalFile,
                            importingAdmin = administration,
                            onNewServer = if (!administration && target == null && externalFile == null) ({
                                leave()
                                sshVpsId = null
                                newSshMirror = it
                                newSshServer = true
                                pageName = Page.VPS.name
                            }) else null,
                            onFinish = {
                                leave()
                                if (target == null) pageName = if (administration) Page.VPS.name else Page.SERVERS.name
                            }, onFileConsumed = onFileConsumed)
                    }
                }
            } else if (editor != Editor.NONE && saved != null) {
                EditScreen(editor, editingId, saved!!, applying, model,
                    onClose = { editorName = Editor.NONE.name }, modifier = base)
            } else when (page) {
                Page.TUNNEL -> {
                    fun startTunnel() {
                        val settings = saved
                        when {
                            settings == null -> scope.launch { snack.showSnackbar(startFailed) }
                            settings.routeProfiles.isEmpty() -> addConnection()
                            settings.full.enabled -> {
                                val selected = settings.primaryVpnProfile
                                when {
                                    selected == null -> scope.launch { snack.showSnackbar(selectFullServer) }
                                    selected.requiresInvitation -> { pageName = Page.SERVERS.name; scope.launch { snack.showSnackbar(needInvitation) } }
                                    else -> onStart(VpnLaunchSource.USER)
                                }
                            }
                            RoutePlan(settings).conflicts.isNotEmpty() -> {
                                pageName = Page.ROUTES.name
                                listsFilter = ALL_LISTS
                                manualOpen = false
                                scope.launch { snack.showSnackbar("Устраните конфликты перед запуском VPN.") }
                            }
                            !settings.hasRoutingRules(directAvailable) -> {
                                pageName = Page.ROUTES.name
                                scope.launch { snack.showSnackbar(if (directAvailable)
                                    needPublicRules else needRoutes) }
                            }
                            settings.profiles.any { profile -> profile.requiresInvitation &&
                                settings.activeLists(profile).any { it.apps.isNotEmpty() || directAvailable &&
                                    (it.ips.isNotEmpty() || it.domains.isNotEmpty()) } } -> {
                                pageName = Page.SERVERS.name
                                scope.launch { snack.showSnackbar(needInvitation) }
                            }
                            else -> onStart(VpnLaunchSource.USER)
                        }
                    }
                    CenteredTunnelPage(base, onSettings = {
                        settingsReturnPage = Page.TUNNEL.name; pageName = Page.SETTINGS.name
                    }, notice = {
                        updateNotice(Modifier.fillMaxWidth().padding(top = 8.dp))
                        val failure = autoRestoreFailure
                        if (noticePageAllowed && failure != null && !tunnelOn(status.phase)) {
                            AutoRestoreFailureCard(
                                reason = failure,
                                dark = dark,
                                busy = applying || status.phase in setOf(Phase.PREPARING, Phase.STARTING, Phase.STOPPING),
                                applying = applying,
                                onGoServers = { pageName = Page.SERVERS.name },
                                onGoRoutes = { pageName = Page.ROUTES.name },
                                onEnableVpn = ::startTunnel,
                                onOpenVpnSettings = {
                                    val opened = runCatching {
                                        context.startActivity(
                                            android.content.Intent(android.provider.Settings.ACTION_VPN_SETTINGS)
                                                .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK),
                                        )
                                        true
                                    }.getOrElse {
                                        runCatching {
                                            context.startActivity(
                                                android.content.Intent(android.provider.Settings.ACTION_WIRELESS_SETTINGS)
                                                    .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK),
                                            )
                                            true
                                        }.getOrDefault(false)
                                    }
                                    if (!opened) {
                                        scope.launch {
                                            snack.showSnackbar(context.getString(R.string.auto_restore_vpn_settings_unavailable))
                                        }
                                    }
                                },
                                onDismiss = model::dismissAutoRestoreFailure,
                                modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                            )
                        }
                    }) {
                    val incompatible = status.phase in activePhases && status.servers.values.any { it.revision == -1 }
                    val changedProtocol = incompatible && saved?.protocolLimit != ProtocolLimit.V30
                    if (incompatible && !changedProtocol) {
                        Text("Сервер не поддерживает 3.0. В настройках выберите «Автоматически» и подключитесь снова.")
                        TextButton(onClick = {
                            settingsReturnPage = Page.TUNNEL.name
                            pageName = Page.SETTINGS.name
                        }) { Text("Открыть настройки") }
                    }
                    TunnelScreen(status.phase, saved, applying,
                        onStart = ::startTunnel, onStop = onStop, modifier = Modifier.fillMaxWidth())
                    val shownSettings = applied ?: saved
                    Text(if (applying) "Применяем изменения…" else when (status.phase) {
                        Phase.REPLIED -> if (applied?.full?.enabled == false) "Подключено · Трафик по правилам"
                            else applied?.primaryVpnProfile?.name?.let { "Подключено · " + it } ?: phaseLabel(status.phase)
                        Phase.RUNNING -> when {
                            changedProtocol -> "Настройка сохранена. Отключитесь и подключитесь снова."
                            incompatible -> "Версия протокола не поддерживается"
                            status.servers.size > 1 -> stringResource(R.string.connection_progress, status.readyCount, status.servers.size)
                            else -> "Ожидаем ответа сервера"
                        }
                        else -> phaseLabel(status.phase)
                    },
                        Modifier.align(Alignment.CenterHorizontally), textAlign = TextAlign.Center,
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                    saved?.routeProfiles?.find { it.id == openedProfile && it.id != saved?.primaryVpnProfile?.id }?.let {
                        Text("Открыто подключение: " + it.name, Modifier.align(Alignment.CenterHorizontally))
                    }
                    if (saved?.profiles?.any { it.requiresInvitation } == true) Text(stringResource(R.string.migration_rules_kept))
                    saved?.let { settings ->
                        if (settings.routeProfiles.isEmpty()) {
                            Text("Добавьте приглашение MIGA, чтобы подключиться к VPN.")
                        } else {
                            HomeRouting(settings, status.phase, applying, model::configureRouting,
                                onPick = { pageName = Page.PRIMARY_SERVER.name }, onAdd = ::addConnection)

                        }
                    }
                    if (applyAction.visible) {
                        HorizontalDivider()
                        TextButton(onClick = { pendingOpen = true }, modifier = Modifier.fillMaxWidth().semantics {
                            contentDescription = "Что ожидает применения · ${pendingItems.size + if (hasAppliedLag) 1 else 0}"
                            liveRegion = LiveRegionMode.Polite
                        }) { Text("Что ожидает применения · ${pendingItems.size + if (hasAppliedLag) 1 else 0}") }
                        Button(onClick = { applyRules(false) }, enabled = applyAction.enabled,
                            modifier = Modifier.fillMaxWidth().semantics {
                                contentDescription = applyAction.label
                                stateDescription = applyAction.status
                                liveRegion = LiveRegionMode.Polite
                            }) {
                            Text(applyAction.label)
                        }
                    }
                    if (applyError.isNotEmpty()) Text(applyError, color = MaterialTheme.colorScheme.error)
                    if (applying) LinearProgressIndicator(Modifier.fillMaxWidth())
                    if (shownSettings?.let { it.enabledVpnProfiles.isNotEmpty() && !it.full.enabled } == true) {
                        TextButton(onClick = { pageName = Page.ROUTES.name }) {
                            Text("Выбрать, что направить через VPN")
                        }
                    }
                    shownSettings?.full?.takeIf { it.enabled }?.let { full ->
                        Text(stringResource(R.string.full_scope))
                    }
                    }
                }
                Page.PRIMARY_SERVER -> PageColumn(base) {
                    Header("Основной сервер", onBack = { pageName = Page.TUNNEL.name })
                    updateNotice(Modifier.fillMaxWidth())
                    saved?.let { settings ->
                        PrimaryServerPicker(settings, !applying && (!locked || tunnelOn(status.phase))) { profile ->
                            if (settings.primaryVpnProfile?.id != profile.id)
                                model.configureRouting(settings.full.copy(profileId = profile.id))
                            pageName = Page.TUNNEL.name
                        }
                    }
                }
                Page.TRANSFER -> PageColumn(base) {
                    Header(pageTitle(page), onSettings = { settingsReturnPage = page.name; pageName = Page.SETTINGS.name })
                    updateNotice(Modifier.fillMaxWidth())
                    saved?.let { PackageActions(it, applying, model) }
                }
                Page.SERVERS -> Column(base.imePadding()) {
                    ServerListHeader(back = { pageName = Page.TUNNEL.name }, settings = {
                        settingsReturnPage = Page.SERVERS.name
                        pageName = Page.SETTINGS.name
                    })
                    updateNotice(Modifier.fillMaxWidth().padding(start = 13.dp, end = 13.dp, top = 8.dp))
                    VpsTabs(false) { administration ->
                        if (administration) { sshVpsId = null; pageName = Page.VPS.name }
                    }
                    Column(Modifier.weight(1f).verticalScroll(serverScroll).padding(12.dp)) {
                        val settings = saved
                        if (settings == null) Text(stringResource(R.string.settings_unavailable))
                        else ServersScreen(settings, status, model, applying, ::addConnection,
                            onEdit = { editingId = it; editorName = Editor.SERVER.name },
                            onAdmin = { sshVpsId = "profile:$it"; pageName = Page.VPS.name },
                            onRoutes = {
                                routeProfile = it
                                manualOpen = false
                                listsFilter = it
                                routeProfileChosen = true
                                advanced = false
                                pageName = Page.ROUTES.name
                            }, onDelete = onDeleteConnection) { id ->
                            serverDetailsId = id
                            pageName = Page.SERVER_DETAILS.name
                        }
                    }
                }
                Page.SERVER_DETAILS -> PageColumn(base) {
                    Header(selectedServer?.name ?: "Настройки сервера", onBack = { leaveDetails { pageName = Page.SERVERS.name } })
                    updateNotice(Modifier.fillMaxWidth())
                    val settings = saved
                    val profile = selectedServer
                    if (settings != null && profile != null) key(profile.id) {
                        ServerDetails(settings, profile, applying, model,
                            name = draftName, nameChanged = nameChanged(), renameBusy = renameBusy, renameError = renameError,
                            onNameChange = { draftName = it; renameError = "" }, onSaveName = { saveName() },
                            leave = { action -> leaveDetails(action) },
                            onEditInvitation = { editingId = profile.id; editorName = Editor.SERVER.name },
                            onAdministration = { sshVpsId = "profile:${profile.id}"; pageName = Page.VPS.name },
                            onRoutes = {
                                routeProfile = profile.id
                                manualOpen = false
                                listsFilter = profile.id
                                routeProfileChosen = true
                                advanced = false
                                pageName = Page.ROUTES.name
                            },
                            onDeleteConnection = onDeleteConnection)
                    } else Text(stringResource(R.string.settings_unavailable))
                }
                Page.VPS -> Column(base.imePadding()) {
                    if (sshVpsId == null) {
                        ServerListHeader(back = { pageName = Page.SERVERS.name }, settings = {
                            settingsReturnPage = Page.VPS.name; pageName = Page.SETTINGS.name
                        })
                        updateNotice(Modifier.fillMaxWidth().padding(start = 13.dp, end = 13.dp, top = 8.dp))
                        VpsTabs(true) { if (!it) pageName = Page.SERVERS.name }
                    }
                    val settings = saved
                    if (settings == null) Text(stringResource(R.string.settings_unavailable))
                    else {
                        VpsDirectory(settings, model, managing, { managing = it }, selectedId = sshVpsId, onSelect = { sshVpsId = it },
                            createRequested = newSshServer, onCreateShown = { newSshServer = false },
                            initialVpnMirrorId = newSshMirror,
                            onImportInvitation = { editingId = null; editorName = Editor.ADD_ADMIN.name },
                            onReplaceInvitation = { editingId = it; editorName = Editor.ADD_ADMIN.name },
                            canEditProfiles = !applying)
                    }
                }
                Page.ROUTES -> Column(base.imePadding().padding(horizontal = 15.dp, vertical = 12.dp)) {
                    Header(pageTitle(page), onSettings = { settingsReturnPage = Page.ROUTES.name; pageName = Page.SETTINGS.name })
                    updateNotice(Modifier.fillMaxWidth())
                    if (saved == null) Text(stringResource(R.string.settings_unavailable))
                    else if (!manualOpen || saved!!.routeProfiles.isEmpty()) {
                        RuleListsScreen(saved!!, model, catalog, applying, directAvailable, listsFilter, { listsFilter = it },
                            { routeProfile = it; routeProfileChosen = true; advanced = false; manualOpen = true }, ::addConnection)
                    } else {
                        BackHandler { manualOpen = false }
                        TextButton({ manualOpen = false }) { Text("← Назад к маршрутам") }
                        val fullMode = (applied ?: saved)?.full?.enabled == true
                        val routeStatus: @Composable () -> Unit = {
                            if (fullMode) Text("Правила действуют в раздельном режиме.")
                            if (tunnelOn(status.phase) && applied?.let { current -> saved?.sameRoutes(current) == false } == true)
                                Text("Есть неприменённые маршруты.", color = MaterialTheme.colorScheme.primary)
                        }
                        val view by model.routing.collectAsStateWithLifecycle()
                        val routing = view.draft
                        if (routing.unavailable) Text(LISTS_UNAVAILABLE_NOTICE)
                        routing.library?.let {
                            VariantPanel {
                                VariantRow(view.sourceLabel,
                                    if (routing.compiled) "Перейти к обычным правилам" else "Вернуться к спискам",
                                    enabled = !applying, onClick = model::switchRouting)
                            }
                        }
                        if (routing.compiled || routing.unavailable) {
                            routeStatus()
                            val current = saved!!
                            val visibleLists = routing.library?.lists.orEmpty().filter { list ->
                                list.enabled && current.routeProfiles.any { it.id == list.serverId }
                            }
                            LazyColumn(Modifier.weight(1f)) {
                                if (visibleLists.isEmpty() && !routing.unavailable) item {
                                    val reason = if (routing.library?.lists.isNullOrEmpty()) "Библиотека списков пуста."
                                        else "Нет включённых списков для доступных серверов."
                                    Text("$reason Чтобы вернуть обычные правила, нажмите «Перейти к обычным правилам», затем «Применить изменения».",
                                        modifier = Modifier.padding(vertical = 12.dp))
                                }
                                visibleLists.forEach { list ->
                                    val profile = current.routeProfiles.find { it.id == list.serverId } ?: return@forEach
                                    item { Text(list.name + " · " + profile.name +
                                        (if (!profile.enabled || profile.requiresInvitation) " · неактивен" else ""),
                                        style = MaterialTheme.typography.titleMedium, modifier = Modifier.padding(vertical = 8.dp)) }
                                    items(list.entries.apps + list.entries.domains + list.entries.ipv4) { Text(it) }
                                }
                                if (routing.unavailable) {
                                    items(current.assignments.keys.toList() + current.domainRules.map { it.pattern } +
                                        current.ipv4Rules.map { it.expression }) { Text(it) }
                                }
                            }
                        } else {
                            if (advanced) TextButton(onClick = { advanced = false }) { Text("Вернуться к простому списку") }
                            if (!advanced) SimpleRoutes(saved!!, catalog, applying, directAvailable, model,
                                if (routeProfileChosen) routeProfile else saved?.primaryVpnProfile?.id ?: saved?.routeProfiles?.firstOrNull()?.id,
                                { routeProfile = it; routeProfileChosen = true }, routeStatus, onAdvanced = { advanced = true },
                                onTunnel = if (fullMode) ({ pageName = Page.TUNNEL.name }) else null)
                            else {
                                routeStatus()
                                RoutesScreen(saved!!, catalog, applying, directAvailable, model, search, { search = it },
                                    assignedOnly, { assignedOnly = it },
                                    if (directAvailable) RouteTab.valueOf(routeTabName) else RouteTab.APPS,
                                    { routeTabName = it.name }, onEdit = { kind, id -> editingId = id; editorName = kind.name },
                                    onReloadApps = { onRoutesVisible(true) }, modifier = Modifier.weight(1f))
                            }
                        }
                    }
                }
                Page.SETTINGS -> PageColumn(base) {
                    Header(pageTitle(page), onBack = { pageName = settingsReturnPage })
                    updateNotice(Modifier.fillMaxWidth())
                    RulesSource(applying)
                    var themeMenu by remember { mutableStateOf(false) }
                    var connectionDetails by rememberSaveable { mutableStateOf(false) }
                    VariantPanel {
                        Box {
                            VariantRow(stringResource(R.string.theme), themeLabel(theme), enabled = !applying,
                                onClick = { themeMenu = true })
                            DropdownMenu(themeMenu, { themeMenu = false }) {
                                ThemeChoice.entries.forEach { choice ->
                                    DropdownMenuItem(text = { Text(themeLabel(choice)) }, onClick = {
                                        themeMenu = false
                                        model.selectTheme(choice)
                                    }, trailingIcon = {
                                        if (choice == theme) RadioButton(true, onClick = null)
                                    })
                                }
                            }
                        }
                    }
                    VariantPanel {
                        VariantRow(stringResource(R.string.diagnostics), "Проверка выбранного подключения",
                            onClick = { pageName = Page.DIAGNOSTICS.name })
                        HorizontalDivider()
                        VariantRow("Параметры соединения", onClick = { connectionDetails = !connectionDetails })
                        if (connectionDetails) Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            saved?.let { settings ->
                                var limitMenu by remember { mutableStateOf(false) }
                                fun label(limit: ProtocolLimit) = if (limit == ProtocolLimit.Automatic)
                                    "Автоматически (рекомендуется)" else if (limit == ProtocolLimit.V30) "Только 3.0" else "Только 2.x"
                                Box {
                                    VariantRow("Протокол", label(settings.protocolLimit),
                                        enabled = !applying, onClick = { limitMenu = true })
                                    DropdownMenu(limitMenu, { limitMenu = false }) {
                                        listOf(ProtocolLimit.Automatic, ProtocolLimit.V21, ProtocolLimit.V30).forEach { limit ->
                                            DropdownMenuItem(text = { Text(label(limit)) }, onClick = {
                                                limitMenu = false
                                                model.setProtocolLimit(limit)
                                            }, trailingIcon = {
                                                if (settings.protocolLimit == limit) RadioButton(true, onClick = null)
                                            })
                                        }
                                    }
                                }
                            }
                            Text("Системный DNS VPN · 1.1.1.1")
                            Text("MSS · до ${org.miga.core.TunnelPacketLimits.TUNNEL_MAX_MSS} байт. " +
                                "Максимальный объём данных в одном TCP-сегменте.")
                        }
                        HorizontalDivider()
                        if (BuildConfig.APPLICATION_ID == UpdateDefaults.PACKAGE_NAME) {
                            UpdatesSettingsRow(model.update) { pageName = Page.UPDATES.name }
                            HorizontalDivider()
                        }
                        VariantRow("О приложении", onClick = { pageName = Page.ABOUT.name })
                    }
                }
                Page.UPDATES -> PageColumn(base, updateScroll) {
                    Header(pageTitle(page), onBack = { pageName = Page.SETTINGS.name })
                    VariantPanel {
                        UpdateSourcePanel(
                            coordinator = model.update,
                            onMessage = { text -> scope.launch { snack.showSnackbar(text) } },
                            onOpenChange = { pageName = Page.UPDATE_SOURCE.name },
                        )
                    }
                    if (dirty || applying) Text("Перед установкой примените или отмените изменения.")
                    else UpdateSection(
                        coordinator = model.update,
                        tunnelActive = tunnelOn(status.phase),
                        onMessage = { text -> scope.launch { snack.showSnackbar(text) } },
                        scrollToResultCheckId = UpdateManualResult.scrollTarget(
                            updateUi, page == Page.UPDATES, handledUpdateCheckId),
                        onAutoScrollDone = { id -> handledUpdateCheckId = id },
                    )
                }
                Page.UPDATE_SOURCE -> PageColumn(base) {
                    Header(pageTitle(page), onBack = { pageName = Page.UPDATES.name })
                    VariantPanel {
                        UpdateSourceScreen(
                            coordinator = model.update,
                            onBack = { pageName = Page.UPDATES.name },
                            onSaved = {
                                pageName = Page.UPDATES.name
                                scope.launch { snack.showSnackbar(UpdateSourceTexts.SAVED) }
                            },
                        )
                    }
                }
                Page.ABOUT -> PageColumn(base) {
                    Header(pageTitle(page), onBack = { pageName = Page.SETTINGS.name })
                    updateNotice(Modifier.fillMaxWidth())
                    VariantPanel {
                        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Text(stringResource(R.string.version,
                                context.packageManager.getPackageInfo(context.packageName, 0).versionName.orEmpty()))
                            Text(stringResource(R.string.author_info))
                            Text("Дополнения Nspection · Обновления, сайт и совместимость списков")
                            Text(stringResource(R.string.license_info))
                        }
                        HorizontalDivider()
                        VariantRow(stringResource(R.string.github_label), githubUrl, onClick = {
                            runCatching { uriHandler.openUri(githubUrl) }
                                .onFailure { scope.launch { snack.showSnackbar(githubOpenFailed) } }
                        })
                    }
                }
                Page.DIAGNOSTICS -> PageColumn(base) {
                    Header(pageTitle(page), onBack = { pageName = Page.SETTINGS.name })
                    updateNotice(Modifier.fillMaxWidth())
                    VariantPanel {
                        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            Text("Состояние", style = MaterialTheme.typography.titleMedium)
                            DiagnosticsScreen(status, applied ?: saved)
                            Text("В раздельном режиме адреса 198.18.0.0/15 могут быть виртуальными. Отсутствие ответа на ping не означает сбой DNS. Проверьте разрешение имени и доступ к сайту по HTTPS отдельно.")
                        }
                    }
                    JournalControls(onWarmupStaged = model::refreshPendingFromDraft)
                }
            }
            }
        }
    }
    model.pendingManual.value?.let { ResolveActivation(it) { model.pendingManual.value = null } }
}

private fun pageIcon(page: Page) = when (page) {
    Page.TUNNEL -> R.drawable.ic_nav_tunnel
    Page.SERVERS -> R.drawable.ic_nav_servers
    Page.TRANSFER -> R.drawable.ic_nav_transfer
    else -> R.drawable.ic_nav_routes
}

@Composable private fun pageTitle(page: Page) = when (page) {
    Page.TRANSFER -> "Импорт / Экспорт"
    Page.TUNNEL -> stringResource(R.string.tunnel)
    Page.SERVERS -> stringResource(R.string.servers)
    Page.VPS -> "Администрирование"
    Page.ROUTES -> "Маршрутизация"
    Page.SETTINGS -> stringResource(R.string.settings)
    Page.DIAGNOSTICS -> stringResource(R.string.diagnostics)
    Page.UPDATES -> "Обновления"
    Page.UPDATE_SOURCE -> "Источник обновлений"
    Page.ABOUT -> "О приложении"
    Page.PRIMARY_SERVER -> "Основной сервер"
    Page.SERVER_DETAILS -> "Настройки сервера"
}

private fun ColorScheme.administrationColors(dark: Boolean): ColorScheme {
    val panel = if (dark) Color(0xFF192230) else Color.White
    val ink = if (dark) Color(0xFFEDF4FE) else Color(0xFF15253B)
    val line = if (dark) Color(0xFF35455A) else Color(0xFFDAE3EC)
    return copy(surface = panel, background = panel, surfaceVariant = panel, surfaceContainerHigh = panel,
        surfaceContainer = if (dark) Color(0xFF202D3D) else Color(0xFFF4F7FB),
        onSurface = ink, onBackground = ink, outline = line, outlineVariant = line,
        onSurfaceVariant = if (dark) Color(0xFFB2C2D8) else Color(0xFF55687D),
        primary = if (dark) Color(0xFF008CFF) else Color(0xFF1674C5),
        onPrimary = if (dark) Color(0xFF031629) else Color.White,
        error = if (dark) Color(0xFFFF9EAA) else Color(0xFFB12C39),
        secondaryContainer = if (dark) Color(0xFF183959) else Color(0xFFE6F3FF),
        onSecondaryContainer = if (dark) Color(0xFF83CAFF) else Color(0xFF1167AF))
}

@Composable private fun themeLabel(theme: ThemeChoice) = stringResource(when (theme) {
    ThemeChoice.SYSTEM -> R.string.theme_system
    ThemeChoice.DARK -> R.string.theme_dark
    ThemeChoice.LIGHT -> R.string.theme_light
})

@Composable private fun PageColumn(modifier: Modifier, scroll: ScrollState = rememberScrollState(),
                                    content: @Composable ColumnScope.() -> Unit) {
    Column(modifier.imePadding().verticalScroll(scroll).padding(horizontal = 15.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp), content = content)
}

@Composable private fun CenteredTunnelPage(modifier: Modifier, onSettings: () -> Unit,
                                           notice: @Composable () -> Unit = {},
                                           content: @Composable ColumnScope.() -> Unit) {
    Column(modifier.padding(horizontal = 15.dp, vertical = 12.dp)) {
        Header(stringResource(R.string.tunnel_page_title), onSettings = onSettings)
        notice()
        BoxWithConstraints(Modifier.fillMaxWidth().weight(1f)) {
            val viewportHeight = maxHeight
            Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState())
                .heightIn(min = viewportHeight).padding(vertical = 12.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp, Alignment.CenterVertically), content = content)
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable private fun AutoRestoreFailureCard(
    reason: AutoRestoreFailureReason,
    dark: Boolean,
    busy: Boolean,
    applying: Boolean,
    onGoServers: () -> Unit,
    onGoRoutes: () -> Unit,
    onEnableVpn: () -> Unit,
    onOpenVpnSettings: () -> Unit,
    onDismiss: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val colors = MaterialTheme.colorScheme
    val container = if (dark) lerp(colors.surfaceVariant, colors.errorContainer, 0.34f)
    else lerp(colors.surface, colors.errorContainer, 0.62f)
    val border = if (dark) lerp(colors.outlineVariant, colors.error, 0.55f)
    else lerp(colors.outlineVariant, colors.error, 0.45f)
    val title = stringResource(R.string.auto_restore_failure_title)
    val messageRes = when (reason) {
        AutoRestoreFailureReason.NO_PROFILE -> R.string.auto_restore_no_profile
        AutoRestoreFailureReason.INVITATION_REQUIRED -> R.string.auto_restore_invitation_required
        AutoRestoreFailureReason.INVALID_ROUTING -> R.string.auto_restore_invalid_routing
        AutoRestoreFailureReason.PERMISSION_REVOKED -> R.string.auto_restore_permission_revoked
        AutoRestoreFailureReason.OTHER_VPN_ACTIVE -> R.string.auto_restore_other_vpn_active
        AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED -> R.string.auto_restore_bg_restricted
        AutoRestoreFailureReason.START_FAILED -> R.string.auto_restore_start_failed
    }
    Surface(
        modifier = modifier.semantics { contentDescription = title },
        shape = RoundedCornerShape(13.dp),
        color = container,
        border = BorderStroke(1.dp, border),
    ) {
        Column(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalAlignment = Alignment.Top,
            ) {
                Icon(
                    painter = painterResource(R.drawable.ic_warning),
                    contentDescription = null,
                    tint = colors.error,
                    modifier = Modifier.padding(top = 1.dp).size(20.dp),
                )
                Column(
                    modifier = Modifier.weight(1f),
                    verticalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    Text(
                        text = title,
                        style = MaterialTheme.typography.titleMedium.copy(
                            fontSize = 15.sp,
                            fontWeight = FontWeight.SemiBold,
                        ),
                        color = colors.onSurface,
                    )
                    Text(
                        text = stringResource(messageRes),
                        style = MaterialTheme.typography.bodyMedium.copy(
                            fontSize = 13.sp,
                            lineHeight = 18.sp,
                        ),
                        color = colors.onSurfaceVariant,
                    )
                }
            }
            FlowRow(
                modifier = Modifier.padding(start = 28.dp),
                horizontalArrangement = Arrangement.spacedBy(6.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                when (reason) {
                    AutoRestoreFailureReason.NO_PROFILE,
                    AutoRestoreFailureReason.INVITATION_REQUIRED -> {
                        Button(onClick = onGoServers, enabled = !applying, contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp)) {
                            Text(stringResource(R.string.auto_restore_go_servers))
                        }
                    }
                    AutoRestoreFailureReason.INVALID_ROUTING -> {
                        Button(onClick = onGoRoutes, enabled = !applying, contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp)) {
                            Text(stringResource(R.string.auto_restore_go_routes))
                        }
                    }
                    AutoRestoreFailureReason.PERMISSION_REVOKED,
                    AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED,
                    AutoRestoreFailureReason.START_FAILED -> {
                        Button(onClick = onEnableVpn, enabled = !busy, contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp)) {
                            Text(stringResource(R.string.auto_restore_enable_vpn))
                        }
                    }
                    AutoRestoreFailureReason.OTHER_VPN_ACTIVE -> {
                        Button(onClick = onEnableVpn, enabled = !busy, contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp)) {
                            Text(stringResource(R.string.auto_restore_enable_vpn))
                        }
                        OutlinedButton(onClick = onOpenVpnSettings, enabled = !applying, contentPadding = PaddingValues(horizontal = 14.dp, vertical = 6.dp)) {
                            Text(stringResource(R.string.auto_restore_vpn_settings))
                        }
                    }
                }
                TextButton(onClick = onDismiss, contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp)) {
                    Text(stringResource(R.string.auto_restore_dismiss))
                }
            }
        }
    }
}

@Composable internal fun Header(title: String, onBack: (() -> Unit)? = null, onSettings: (() -> Unit)? = null) {
    val titleStyle = MaterialTheme.typography.titleLarge.copy(fontWeight = FontWeight.Bold)
    Column {
        Row(Modifier.fillMaxWidth().heightIn(min = 48.dp), verticalAlignment = Alignment.CenterVertically) {
            if (onBack != null) BackArrow(onClick = onBack)
            if (title == stringResource(R.string.routes)) {
                BasicText(title, Modifier.weight(1f), style = titleStyle.copy(color = LocalContentColor.current),
                    maxLines = 1, autoSize = TextAutoSize.StepBased(14.sp, 22.sp))
            } else Text(title, Modifier.weight(1f), style = titleStyle)
            if (onSettings != null) IconButton(onClick = onSettings, modifier = Modifier.size(48.dp)) {
                Icon(painterResource(R.drawable.ic_settings), contentDescription = stringResource(R.string.settings))
            }
        }
        HorizontalDivider()
    }
}

@Composable internal fun BackArrow(onClick: () -> Unit) {
    IconButton(onClick = onClick, modifier = Modifier.size(48.dp)) {
        Icon(painterResource(R.drawable.ic_arrow_back), contentDescription = stringResource(R.string.back))
    }
}

@Composable private fun TunnelScreen(phase: Phase, saved: SavedSettings?, applying: Boolean,
    onStart: () -> Unit, onStop: () -> Unit, modifier: Modifier = Modifier) {
    val on = tunnelOn(phase)
    val off = phase == Phase.IDLE || phase == Phase.STOPPED
    val confirmed = phase == Phase.REPLIED || phase == Phase.PARTIAL || phase == Phase.LEGACY_REPLY
    val waiting = phase == Phase.PREPARING || phase == Phase.STARTING
    val stopping = phase == Phase.STOPPING
    val label = when {
        stopping -> stringResource(R.string.stopping)
        waiting -> stringResource(R.string.cancel_start)
        on -> "Отключиться"
        else -> "Подключиться"
    }
    val colors = MaterialTheme.colorScheme
    if (!on && !waiting && !stopping && saved?.routeProfiles?.isEmpty() == true) {
        VariantPrimaryButton("Добавить сервер", onStart, enabled = !applying, modifier = modifier)
        return
    }
    BoxWithConstraints(modifier.padding(top = 10.dp, bottom = 5.dp), contentAlignment = Alignment.Center) {
        val diameter = minOf(208.dp, maxWidth - 16.dp).coerceAtLeast(72.dp)
        Surface(onClick = { if (waiting || on) onStop() else onStart() }, enabled = !stopping && !applying,
            modifier = Modifier.size(diameter).semantics { contentDescription = label },
            shape = CircleShape, border = BorderStroke(2.dp, colors.primary),
            color = if (confirmed) colors.primary else colors.surface,
            contentColor = if (confirmed) Color.White else colors.onSurface) {
            Column(Modifier.fillMaxSize().padding(horizontal = 18.dp),
                verticalArrangement = Arrangement.spacedBy(6.dp, Alignment.CenterVertically),
                horizontalAlignment = Alignment.CenterHorizontally) {
                Icon(painterResource(R.drawable.ic_nav_tunnel), contentDescription = null, modifier = Modifier.size(30.dp))
                BasicText(label, style = MaterialTheme.typography.titleLarge.copy(
                    color = LocalContentColor.current, textAlign = TextAlign.Center,
                    fontWeight = if (off) FontWeight.Bold else FontWeight.Normal),
                    maxLines = 2, autoSize = TextAutoSize.StepBased(12.sp, 20.sp))
            }
        }
    }
}

@Composable internal fun LocalDeleteDialog(profile: ServerProfile, disconnect: Boolean, hide: Boolean, close: () -> Unit,
                                          onDeleteConnection: (String, Boolean) -> Unit, dependencies: List<String> = emptyList()) {
    AlertDialog(onDismissRequest = close,
        title = { Text("Удалить подключение «${profile.name}»?") },
        text = { Text(localDeleteMessage(disconnect, hide, dependencies)) },
        confirmButton = { TextButton(onClick = {
            close()
            onDeleteConnection(profile.id, disconnect)
        }) { Text("Удалить") } },
        dismissButton = { TextButton(onClick = close) { Text("Отмена") } })
}

@Composable private fun ServersScreen(saved: SavedSettings, status: VpnStatus, model: MigaViewModel,
    applying: Boolean, add: () -> Unit, onEdit: (String) -> Unit, onAdmin: (String) -> Unit,
    onRoutes: (String) -> Unit, onDelete: (String, Boolean) -> Unit, onOpen: (String) -> Unit) {
    var expanded by remember { mutableStateOf<String?>(null) }
    BackHandler(expanded != null) { expanded = null }
    ServerListPanel {
        ServerListButton("Добавить сервер", enabled = !applying, click = add)
        if (saved.routeProfiles.isEmpty()) {
            Spacer(Modifier.height(12.dp))
            VpsHint("Нет VPN-профилей. Добавьте сервер по приглашению.")
        }
        saved.routeProfiles.forEachIndexed { index, profile -> key(profile.id) {
            var sharing by remember { mutableStateOf(false) }
            var renaming by remember { mutableStateOf(false) }
            var confirmRemoval by remember { mutableStateOf(false) }
            val server = status.servers[profile.id]
            val state = when {
                !profile.enabled -> "Отключён"
                profile.requiresInvitation -> stringResource(R.string.invitation_required)
                server != null && server.refusalReason != 0 -> busyDescription(server.refusalReason, server.retryAfterMs)
                server != null && server.noResponse -> stringResource(R.string.no_server_reply)
                server?.state == ConnectionState.CONNECTING -> "Подключение…"
                server?.state == ConnectionState.RUNNING && server.stats.lastReplyMillis > 0 -> "Подключён"
                server != null -> connectionLabel(server.state)
                else -> "Активный"
            }
            val id = profile.id
            ServerListRow(profile.name, profile.address, state, divider = index > 0,
                open = { onOpen(id) }, menu = { expanded = if (expanded == id) null else id },
                checked = profile.enabled, enabled = !applying, toggle = { model.setServerEnabled(id, it) })
            if (expanded == id) VpsMenu {
                val directory by model.vpnDirectoryProfiles.collectAsState()
                val canManage by produceState(false, profile, directory) {
                    value = !profile.requiresInvitation && model.administers(id)
                }
                VpsMenuAction("Переименовать", !applying) { expanded = null; renaming = true }
                VpsMenuAction("Поделиться", !applying && !profile.requiresInvitation) { expanded = null; sharing = true }
                VpsMenuAction(if (profile.requiresInvitation) "Добавить приглашение" else "Изменить приглашение",
                    !applying) { expanded = null; onEdit(id) }
                VpsMenuAction("Правила маршрутизации") { expanded = null; onRoutes(id) }
                if (canManage) VpsMenuAction("Администрирование", !applying) { expanded = null; onAdmin(id) }
                VpsMenuAction("Удалить подключение с этого устройства", !applying, destructive = true, last = true) {
                    expanded = null
                    confirmRemoval = true
                }
            }
            if (renaming) {
                var name by remember { mutableStateOf(profile.name) }
                var error by remember { mutableStateOf("") }
                AlertDialog({ renaming = false }, title = { Text("Переименовать") },
                    text = { Column {
                        OutlinedTextField(name, { name = it }, singleLine = true, label = { Text("Название сервера") })
                        if (error.isNotEmpty()) VpsWarning(error)
                    } },
                    confirmButton = { TextButton(enabled = !applying && name.trim().length in 1..80, onClick = {
                        model.renameProfile(id, name.trim(), profile.address, { renaming = false }, { error = it })
                    }) { Text("Сохранить") } },
                    dismissButton = { TextButton({ renaming = false }) { Text("Отмена") } })
            }
            if (sharing) PackageActions(saved, applying, model, sharing = profile, onFinish = { sharing = false })
            if (confirmRemoval) ConfirmProfileRemoval(profile, model, onDelete) { confirmRemoval = false }
        } }
    }
}

@Composable private fun ServerDetails(saved: SavedSettings, profile: ServerProfile, applying: Boolean, model: MigaViewModel,
    name: String, nameChanged: Boolean, renameBusy: Boolean, renameError: String,
    onNameChange: (String) -> Unit, onSaveName: () -> Unit, leave: (() -> Unit) -> Unit,
    onEditInvitation: () -> Unit, onAdministration: () -> Unit, onRoutes: () -> Unit,
    onDeleteConnection: (String, Boolean) -> Unit) {
    var sharing by remember { mutableStateOf(false) }
    var more by remember { mutableStateOf(false) }
    var confirmRemoval by remember { mutableStateOf(false) }
    VariantPanel {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedTextField(name, { value -> if (value.length <= 80) onNameChange(value) },
                Modifier.fillMaxWidth(), enabled = !applying && !renameBusy, singleLine = true,
                label = { Text("Название сервера") }, isError = name.isBlank() || renameError.isNotEmpty())
            if (renameError.isNotEmpty()) VpsWarning(renameError)
            if (nameChanged) TextButton(enabled = !applying && !renameBusy && name.isNotBlank(),
                onClick = onSaveName) { Text(if (renameBusy) "Сохраняем…" else "Сохранить имя") }
            Text(profile.address, style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("Активный", Modifier.weight(1f))
                Switch(profile.enabled, { model.setServerEnabled(profile.id, it) }, enabled = !applying,
                    modifier = Modifier.semantics { contentDescription = "Активный сервер" })
            }
        }
    }
    VariantPanel {
        val ruleCount = saved.activeLists(profile).sumOf { it.count }
        VariantRow("Правила маршрутизации", "Правил: $ruleCount", leadingIcon = R.drawable.ic_nav_routes, onClick = { leave(onRoutes) })
        HorizontalDivider()
        VariantRow("Поделиться приглашением", enabled = !applying && !profile.requiresInvitation,
            leadingIcon = R.drawable.ic_nav_share, onClick = { sharing = true })
        HorizontalDivider()
        VariantRow(if (profile.requiresInvitation) "Добавить приглашение" else "Изменить приглашение",
            enabled = !applying, onClick = { leave(onEditInvitation) })
        val directory by model.vpnDirectoryProfiles.collectAsState()
        val canManage by produceState(false, profile, directory) {
            value = !profile.requiresInvitation && model.administers(profile.id)
        }
        if (canManage) {
            HorizontalDivider()
            VariantRow("Управление VPS", enabled = !applying, onClick = { leave(onAdministration) })
        }
    }
    Box {
        TextButton(onClick = { more = true }, enabled = !applying) { Text("Дополнительные действия") }
        DropdownMenu(more, { more = false }) {
            DropdownMenuItem(text = { Text("Удалить подключение с этого устройства") },
                onClick = { more = false; leave { confirmRemoval = true } })
        }
    }
    if (sharing) PackageActions(saved, applying, model, sharing = profile, onFinish = { sharing = false })
    if (confirmRemoval) ConfirmProfileRemoval(profile, model, onDeleteConnection) { confirmRemoval = false }
}

@Composable private fun ConfirmProfileRemoval(profile: ServerProfile, model: MigaViewModel,
    onDeleteConnection: (String, Boolean) -> Unit, close: () -> Unit) {
        val plan by produceState<AndroidRemovalPlan?>(null, profile.id) {
            try { value = model.removalPlan(profile.id) }
            catch (error: kotlinx.coroutines.CancellationException) { throw error }
            catch (error: Exception) { model.report(error); close() }
        }
        plan?.let {
            LocalDeleteDialog(profile, !it.isNeutral, it.adminOnly, close, onDeleteConnection,
                it.dependencies)
        }
}

@Composable private fun RoutesScreen(saved: SavedSettings, catalog: AppCatalogState, locked: Boolean,
    directAvailable: Boolean, model: MigaViewModel, search: String, onSearch: (String) -> Unit,
    assignedOnly: Boolean, onAssignedOnly: (Boolean) -> Unit, tab: RouteTab, onTab: (RouteTab) -> Unit,
    onEdit: (Editor, String?) -> Unit, onReloadApps: () -> Unit, modifier: Modifier = Modifier) {
    var transferApp by remember { mutableStateOf<Triple<String, String, Map<String, String>>?>(null) }
    transferApp?.let { (app, target, transfers) ->
        RuleTransferDialog(saved.transferDescription(transfers, target),
            onConfirm = { transferApp = null; model.assignPackage(app, target, transfers) },
            onCancel = { transferApp = null })
    }
    val packageManager = LocalContext.current.packageManager
    val sharedUidConflict by produceState(emptySet<String>(), saved.assignments) {
        value = withContext(Dispatchers.IO) {
            val installed = packageManager.getInstalledApplications(0).associate { it.packageName to it.uid }
            val byUid = assignedUidProfiles(saved.assignments, installed)
            saved.assignments.keys.filterTo(mutableSetOf()) { name ->
                installed[name]?.let { uid -> uid in byUid && byUid[uid] == null } == true
            }
        }
    }
    Column(modifier, verticalArrangement = Arrangement.spacedBy(12.dp)) {
        if (locked) Text(stringResource(R.string.stop_to_edit), color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (!directAvailable) Text(stringResource(R.string.direct_unavailable), color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (directAvailable)
            Text(stringResource(R.string.route_priority), color = MaterialTheme.colorScheme.onSurfaceVariant)
        PrimaryTabRow(selectedTabIndex = tab.ordinal, indicator = {
            TabRowDefaults.PrimaryIndicator(Modifier.tabIndicatorOffset(tab.ordinal, matchContentSize = true),
                color = MaterialTheme.colorScheme.primary)
        }) {
            RouteTab.entries.forEach { item -> Tab(selected = item == tab, onClick = { onTab(item) },
                enabled = directAvailable || item == RouteTab.APPS,
                text = { Text(when (item) { RouteTab.APPS -> stringResource(R.string.applications)
                    RouteTab.IP -> stringResource(R.string.ip_rules); RouteTab.DOMAINS -> stringResource(R.string.domains) },
                    color = if (!directAvailable && item != RouteTab.APPS)
                        MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.5f) else Color.Unspecified) }) }
        }
        Surface(
            modifier = Modifier.fillMaxWidth().weight(1f),
            shape = RoundedCornerShape(12.dp),
            color = MaterialTheme.colorScheme.surface,
            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outline)
        ) {
            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                when (tab) {
                    RouteTab.APPS -> {
                        OutlinedTextField(search, onSearch, modifier = Modifier.fillMaxWidth(),
                            label = { Text(stringResource(R.string.search_apps)) }, singleLine = true)
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            FilterChip(!assignedOnly, { onAssignedOnly(false) }, label = { Text(stringResource(R.string.available)) })
                            FilterChip(assignedOnly, { onAssignedOnly(true) }, label = { Text(stringResource(R.string.assigned)) })
                        }
                        when {
                            catalog.loading -> {
                                CircularProgressIndicator()
                                Text(stringResource(R.string.loading_apps))
                            }
                            catalog.error -> {
                                Text(stringResource(R.string.apps_load_failed), color = MaterialTheme.colorScheme.error)
                                TextButton(onClick = onReloadApps) { Text(stringResource(R.string.retry)) }
                            }
                            else -> {
                                val visible = catalog.apps.map { it.first }.toSet()
                                val routeIds = saved.routeProfiles.mapTo(HashSet()) { it.id }
                                val shownAssignments = saved.assignments.filterValues { it in routeIds }
                                val unavailable = (shownAssignments.keys - visible).toList()
                                val filtered = catalog.apps.filter { (name, label) ->
                                    (!assignedOnly || name in shownAssignments) &&
                                        (search.isBlank() || name.contains(search, true) || label.contains(search, true))
                                }
                                LazyColumn(Modifier.fillMaxSize(), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                                    items(unavailable, key = { "missing:$it" }) { name ->
                                        Row(verticalAlignment = Alignment.CenterVertically,
                                            horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                                            RouteAppIcon(name, Modifier.size(40.dp))
                                            Text(stringResource(R.string.unavailable_app, name))
                                        }
                                        TextButton(enabled = !locked, onClick = { model.assignPackage(name, null) }) {
                                            Text(stringResource(R.string.remove_assignment))
                                        }
                                    }
                                    items(filtered, key = { it.first }) { (name, label) ->
                                        Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                            Row(verticalAlignment = Alignment.CenterVertically,
                                                horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                                                RouteAppIcon(name, Modifier.size(40.dp))
                                                Column {
                                                    Text(label, style = MaterialTheme.typography.titleMedium)
                                                    Text(name, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                                }
                                            }
                                            if (name in sharedUidConflict) Text(stringResource(R.string.shared_uid_conflict),
                                                color = MaterialTheme.colorScheme.error)
                                            ProfileSelector(saved, shownAssignments[name], locked, includeNone = true) {
                                                val transfers = it?.let { target -> saved.ruleTransfers(RouteTab.APPS, setOf(name), target) }.orEmpty()
                                                if (it != null && transfers.isNotEmpty()) transferApp = Triple(name, it, transfers)
                                                else model.assignPackage(name, it)
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    RouteTab.IP -> {
                        Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            saved.ipv4Rules.filter { rule -> saved.routeProfiles.any { it.id == rule.profileId } }.forEach { rule -> RuleRow(rule.expression, saved.profiles.firstOrNull { it.id == rule.profileId }?.name.orEmpty(),
                            locked, { onEdit(Editor.IP, rule.id) }, { model.deleteIpv4Rule(rule.id) }) }
                            Button(onClick = { onEdit(Editor.IP, null) }, enabled = !locked) { Text(stringResource(R.string.add_rule)) }
                        }
                    }
                    RouteTab.DOMAINS -> {
                        Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Text(stringResource(R.string.domain_note), color = MaterialTheme.colorScheme.onSurfaceVariant)
                            saved.domainRules.filter { rule -> saved.routeProfiles.any { it.id == rule.profileId } }.forEach { rule -> RuleRow(rule.pattern, saved.profiles.firstOrNull { it.id == rule.profileId }?.name.orEmpty(),
                            locked, { onEdit(Editor.DOMAIN, rule.id) }, { model.deleteDomainRule(rule.id) }) }
                            Button(onClick = { onEdit(Editor.DOMAIN, null) }, enabled = !locked) { Text(stringResource(R.string.add_rule)) }
                        }
                    }
                }
            }
        }
    }
}

@Composable private fun RuleRow(expression: String, profile: String, locked: Boolean, onEdit: () -> Unit, onDelete: () -> Unit) {
    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant)) {
        Column(Modifier.fillMaxWidth().padding(12.dp)) {
            Text("$expression → $profile")
            Row {
                TextButton(onClick = onEdit, enabled = !locked) { Text(stringResource(R.string.edit)) }
                TextButton(onClick = onDelete, enabled = !locked) { Text(stringResource(R.string.delete)) }
            }
        }
    }
}

@Composable private fun ProfileSelector(saved: SavedSettings, selected: String?, locked: Boolean,
    includeNone: Boolean = false, onSelect: (String?) -> Unit) {
    var expanded by remember { mutableStateOf(false) }
    Box {
        OutlinedButton(onClick = { expanded = true }, enabled = !locked, modifier = Modifier.heightIn(min = 48.dp)) {
            Text(saved.routeProfiles.firstOrNull { it.id == selected }?.name ?: stringResource(R.string.unassigned))
        }
        DropdownMenu(expanded, onDismissRequest = { expanded = false }) {
            if (includeNone) DropdownMenuItem(text = { Text(stringResource(R.string.unassigned)) }, onClick = { expanded = false; onSelect(null) })
            saved.routeProfiles.forEach { profile -> DropdownMenuItem(text = { Text(profile.name) }, onClick = { expanded = false; onSelect(profile.id) }) }
        }
    }
}

@Composable private fun DiagnosticsScreen(status: VpnStatus, saved: SavedSettings?) {
    Text(stringResource(R.string.local_state, phaseLabel(status.phase)), style = MaterialTheme.typography.titleMedium)
    Text(status.message)
    Text(stringResource(R.string.packet_counts, status.stats.sent, status.stats.received))
    if (status.stats.outboundDelay.samples + status.stats.inboundDelay.samples > 0) {
        Text(stringResource(R.string.tunnel_packet_delay,
            status.stats.outboundDelay.maxNanos / 1_000_000.0, status.stats.outboundDelay.over50Millis,
            status.stats.inboundDelay.maxNanos / 1_000_000.0, status.stats.inboundDelay.over50Millis))
    }
    status.servers.forEach { (id, server) ->
        val name = saved?.profiles?.firstOrNull { it.id == id }?.name ?: id
        Text("$name · ${connectionLabel(server.state)}", style = MaterialTheme.typography.titleMedium)
        when (server.revision) {
            22 -> Text("Протокол 2.2 · согласована передача публичного IPv6")
            20, 21 -> Text("Протокол 2." + (server.revision - 20) + " · выбранный IPv6 заблокирован, IPv4 доступен по правилам")
        }
        if (server.refusalReason != 0) Text(busyDescription(server.refusalReason, server.retryAfterMs))
        Text(stringResource(R.string.packet_counts, server.stats.sent, server.stats.received))
        if (server.noResponse) Text(stringResource(R.string.no_server_reply))
    }
    Text(stringResource(R.string.direct_counts, status.directState?.let { connectionLabel(it) } ?: "—", status.direct.sent, status.direct.received))
    Text(stringResource(R.string.direct_details, status.direct.unavailable, status.direct.queueDrops,
        status.direct.rejectedReplies, status.direct.ambiguousOwner, status.direct.serverUnavailable))
    Text(stringResource(R.string.dns_counts, status.dns.pending, status.dns.completed, status.dns.timeouts))
    Text(stringResource(R.string.dns_details, status.dns.auxiliary, status.dns.malformed, status.dns.stale,
        status.dns.active, status.dns.expired, status.dns.ambiguous, status.dns.limits))
    Text(stringResource(R.string.drop_counts, status.stats.malformed + status.inputDrops.malformed, status.stats.fragments,
        status.stats.unknownEndpoint, status.stats.unknownFlow, status.stats.oversized + status.inputDrops.oversized, status.inputDrops.queue,
        status.unknownOwnerDrops, status.stats.encodeDrops))
}

@Composable private fun connectionLabel(state: ConnectionState) = when (state) {
    ConnectionState.WAITING_NETWORK -> stringResource(R.string.state_network_wait)
    ConnectionState.CONNECTING -> stringResource(R.string.state_connecting)
    ConnectionState.RETRYING -> stringResource(R.string.state_retrying)
    ConnectionState.RUNNING -> stringResource(R.string.state_running)
}

@Composable private fun busyDescription(reason: Int, retryAfterMs: Int): String {
    val seconds = (retryAfterMs + 999) / 1000
    return when {
        reason == 2 && seconds > 0 -> stringResource(R.string.invitation_busy_limit, seconds)
        reason == 1 && seconds > 0 -> stringResource(R.string.server_busy_limit, seconds)
        else -> stringResource(R.string.server_busy)
    }
}

@Composable internal fun phaseLabel(phase: Phase) = when (phase) {
    Phase.IDLE, Phase.STOPPED -> stringResource(R.string.tunnel_state_off)
    Phase.PREPARING -> stringResource(R.string.state_preparing)
    Phase.STARTING -> stringResource(R.string.state_connecting)
    Phase.RUNNING -> stringResource(R.string.state_running)
    Phase.REPLIED -> stringResource(R.string.server_replied)
    Phase.LEGACY_REPLY -> stringResource(R.string.legacy_data_replied)
    Phase.PARTIAL -> stringResource(R.string.state_partial)
    Phase.NO_RESPONSE -> stringResource(R.string.no_server_reply)
    Phase.BUSY -> stringResource(R.string.server_busy)
    Phase.NETWORK_LOST, Phase.WAITING -> stringResource(R.string.state_network_wait)
    Phase.RETRYING -> stringResource(R.string.state_retrying)
    Phase.STOPPING -> stringResource(R.string.stopping)
    Phase.UNAVAILABLE -> stringResource(R.string.state_unavailable)
    Phase.REVOKED -> stringResource(R.string.state_revoked)
}
