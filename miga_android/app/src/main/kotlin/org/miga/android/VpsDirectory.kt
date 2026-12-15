package org.miga.android

import android.content.ActivityNotFoundException
import androidx.activity.compose.BackHandler
import android.content.Intent
import android.net.Uri
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.snapshots.Snapshot
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import kotlinx.coroutines.delay
import org.json.JSONArray
import org.json.JSONObject
import kotlinx.coroutines.launch
import kotlinx.coroutines.CancellationException
import androidx.compose.ui.text.input.PasswordVisualTransformation
import java.net.URI
import java.util.UUID

internal data class Vps(val id: String, val name: String, val host: String, val port: Int, val user: String, val identity: VpnIdentity? = null, val pin: String = "", val verified: Boolean = true) {
    val confirmedIdentity get() = identity?.takeIf { verified && pin.isNotBlank() }
    fun observeIdentity(observed: VpnIdentity?, fingerprint: String = pin): Vps {
        val sameHostKey = pin.isNotBlank() && pin.trim().removePrefix("SHA256:") == fingerprint.trim().removePrefix("SHA256:")
        return copy(identity = observed ?: identity?.takeIf { sameHostKey }, pin = fingerprint.trim(),
            verified = observed != null || (sameHostKey && confirmedIdentity != null))
    }
    val credentialRef get() = UUID.nameUUIDFromBytes(id.toByteArray(Charsets.UTF_8)).toString()
    fun credentialContext(fingerprint: String) =
        JSONArray(listOf(id, host, port, user, fingerprint.trim().removePrefix("SHA256:"))).toString()
    fun uri() = URI("ssh", user.ifBlank { null }, host, port, null, null, null)
    fun json() = JSONObject().put("id", id).put("name", name).put("host", host).put("port", port).put("user", user).put("pin", pin).put("verified", verified).apply {
        identity?.let { put("vpnHost", it.host); put("vpnKey", it.publicKey) }
    }
}

private fun lifecycleMessage(reply: JSONObject): String = when (reply.optString("reason", reply.optString("error"))) {
    "identity_changed" -> "Ключ VPS изменился. Проверьте сервер."
    "root_required" -> "Для действия со службой нужны права root через SSH."
    "pending_ports" -> "Дождитесь завершения смены управляющих портов."
    "changed" -> "Состав установки изменился. Откройте новый план удаления."
    "busy", "service_transition" -> "На сервере уже выполняется действие со службой."
    "foreign_files", "foreign_unit", "foreign_process", "foreign_firewall", "persistent_firewall" ->
        "На VPS обнаружены изменения штатной установки. Проверьте состав службы."
    else -> if (reply.optString("status") == "partial") "Удаление выполнено частично. Проверьте состояние службы."
        else "Не удалось подтвердить штатную установку MIGA."
}

@Composable
private fun QuickDialog(title: String, subtitle: String, close: () -> Unit, body: @Composable ColumnScope.() -> Unit) {
    Dialog(onDismissRequest = close, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        Surface(modifier = Modifier.widthIn(max = 440.dp).fillMaxWidth().padding(horizontal = 16.dp),
            shape = RoundedCornerShape(16.dp), tonalElevation = 0.dp) {
            Column(Modifier.verticalScroll(rememberScrollState()).padding(18.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(title, Modifier.weight(1f), style = MaterialTheme.typography.titleLarge)
                    IconButton(close, Modifier.size(40.dp).semantics { contentDescription = "Закрыть" }) { Text("×") }
                }
                Text(subtitle, style = MaterialTheme.typography.bodySmall)
                Spacer(Modifier.height(4.dp))
                body()
            }
        }
    }
}

@Composable
private fun QuickAction(label: String, enabled: Boolean = true, destructive: Boolean = false, click: () -> Unit) {
    OutlinedButton(onClick = click, enabled = enabled, modifier = Modifier.fillMaxWidth(),
        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 4.dp), shape = RoundedCornerShape(6.dp)) {
        Text(label, Modifier.fillMaxWidth(),
            color = if (destructive && enabled) MaterialTheme.colorScheme.error else LocalContentColor.current)
    }
}

@Composable internal fun VpsDirectory(saved: SavedSettings, model: MigaViewModel,
                                     selectedId: String?, onSelect: (String?) -> Unit, onNavigate: () -> Unit,
                                     createRequested: Boolean, onCreateShown: () -> Unit,
                                     onImportInvitation: () -> Unit,
                                     onReplaceInvitation: (String) -> Unit,
                                     onOpen: (String) -> Unit, canEditProfiles: Boolean) {
    val context = LocalContext.current
    val store = remember { context.getSharedPreferences("vps_directory", 0) }
    val passwords = remember { ProtectedFiles(context.applicationContext, "vps-ssh", "miga_vps_ssh_v1") }
    var rows by remember {
        val array = JSONArray(store.getString("servers", "[]"))
        mutableStateOf(List(array.length()) { index -> array.getJSONObject(index).let {
            Vps(it.getString("id"), it.getString("name"), it.getString("host"), it.getInt("port"), it.getString("user"),
                if (it.has("vpnKey")) VpnIdentity(it.getString("vpnHost"), it.getString("vpnKey")) else null, it.optString("pin"), it.optBoolean("verified", true))
        } })
    }
    var removedProfileIds by remember { mutableStateOf(store.getStringSet("removed_administration_profiles", null).orEmpty().toSet()) }
    fun save(next: List<Vps>, removed: Set<String> = removedProfileIds) {
        store.edit().putString("servers", JSONArray(next.map { it.json() }).toString())
            .putStringSet("removed_administration_profiles", removed).apply()
        rows = next
        removedProfileIds = removed
    }
    model.removedServer.value?.let { identity ->
        LaunchedEffect(identity) {
            save(rows.map { if (it.identity == identity) it.copy(identity = null, verified = false) else it })
            model.removedServer.value = null
            onSelect(null)
        }
    }
    model.removalMessage.value?.let { text ->
        val running = model.removalBusy.value
        AlertDialog(onDismissRequest = { if (!running) model.removalMessage.value = null },
            title = { Text("Полное удаление MIGA") },
            text = { Column { if (running) LinearProgressIndicator(Modifier.fillMaxWidth()); Text(text) } },
            confirmButton = { if (!running) TextButton({ model.removalMessage.value = null }) { Text("Закрыть") } })
    }
    var edit by rememberSaveable { mutableStateOf<String?>(null) }
    LaunchedEffect(createRequested) {
        if (createRequested) {
            edit = ""
            onCreateShown()
        }
    }
    val scope = rememberCoroutineScope()
    var verifying by remember { mutableStateOf<Vps?>(null) }
    var replacePassword by remember { mutableStateOf(false) }
    var credentialRevision by remember { mutableIntStateOf(0) }
    val kitAvailable = remember { context.assets.list("vpn-server")?.isNotEmpty() == true }
    var opening by remember { mutableStateOf<String?>(null) }
    var removing by remember { mutableStateOf<String?>(null) }
    var removingBusy by remember { mutableStateOf(false) }
    val connections = model.vpsConnections
    val authenticating = model.authenticatingVps
    val outcomes = model.vpsOutcomes
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    LaunchedEffect(model, lifecycle) {
        lifecycle.repeatOnLifecycle(Lifecycle.State.RESUMED) {
            SshSessionService.retryOnResume()
            while (true) {
                connections.entries.filterNot { it.value.connected }.map { it.key }.forEach { id ->
                    connections.remove(id)?.close()
                    if (outcomes[id]?.startsWith("SSH подключён") == true)
                        outcomes[id] = "SSH отключён · Соединение закрыто"
                }
                delay(1_000)
            }
        }
    }
    fun currentSsh(cardId: String, preferred: String?) = administrationSsh(
        rows.filter { (it.confirmedIdentity?.cardId ?: it.id) == cardId }, preferred,
        connected = { id -> connections[id]?.takeIf { it.connected } }, checking = authenticating::containsKey)
    fun showServiceStatus(row: Vps, session: VpsAccess.Connection, pin: String = row.pin) {
        outcomes[row.id] = session.status
        val updated = row.observeIdentity(session.identity, pin)
        if (updated != row) save(rows.map { if (it.id == row.id) updated else it })
    }
    fun checkService(row: Vps, fallback: (() -> Unit)? = null) {
        if (SshSessionService.changedHost(context, row.id) != null) {
            replacePassword = false
            verifying = row
            return
        }
        if (opening != null || verifying != null) return
        opening = row.id
        scope.launch {
            val attempt = Any()
            var sshLease: Long? = null
            var useInvitation = false
            try {
                val current = connections[row.id]?.takeIf { it.connected }
                val session = if (current != null) current.refreshService() else {
                    val credential = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                        try { passwords.read(row.credentialRef, row.credentialContext(row.pin)) }
                        catch (_: SecretUnavailable) { null }
                    }
                    if (credential == null) {
                        if (fallback != null) {
                            useInvitation = true
                            return@launch
                        }
                        replacePassword = false
                        verifying = row
                        return@launch
                    }
                    sshLease = SshSessionService.begin(context)
                    VpsAccess.connect(row.host, row.port, row.user, row.pin, credential) { authenticating[row.id] = attempt }
                        .also { opened ->
                            SshSessionService.replace(row.id, opened, checkNotNull(sshLease)) {
                                VpsAccess.connect(row.host, row.port, row.user, row.pin, credential) {}
                            }
                        }
                }
                if (current != null) connections[row.id] = session
                showServiceStatus(row, session)
            } catch (error: CancellationException) { throw error }
            catch (error: VpsAccess.HostKeyChanged) {
                SshSessionService.markChangedHost(context, row.id, error.fingerprint)
                SshSessionService.disconnect(row.id)
                outcomes[row.id] = "Ключ SSH изменился. Сверьте новый отпечаток с владельцем."
            } catch (error: Exception) {
                useInvitation = fallback != null
                outcomes[row.id] = "SSH недоступен · " + (error.message ?: "Ошибка соединения") +
                    if (useInvitation) ". Проверяем доступ по приглашению." else ""
            }
            finally {
                if (sshLease != null) SshSessionService.finish()
                if (authenticating[row.id] === attempt || authenticating[row.id] === row) authenticating.remove(row.id)
                opening = null
                if (useInvitation && rows.any { it == row }) fallback?.invoke()
            }
        }
    }
    var preview by remember { mutableStateOf<Pair<Vps, ServerQr>?>(null) }
    var working by remember { mutableStateOf(false) }
    var revision by remember { mutableIntStateOf(0) }
    var message by remember { mutableStateOf("") }
    val directoryProfiles by model.vpnDirectoryProfiles.collectAsState()
    if (selectedId == null) {
        OutlinedButton(onClick = { edit = "" }, modifier = Modifier.fillMaxWidth()) { Text("Добавить сервер") }
        Button(onClick = onImportInvitation, modifier = Modifier.fillMaxWidth(), enabled = canEditProfiles) {
            Text("Импорт приглашения")
        }
    }
    val status by model.status.collectAsState()
    val legacyGrants = remember { context.getSharedPreferences("miga_admin_profiles", 0).all.size }
    if (selectedId == null && legacyGrants > 0) VariantPanel {
        VariantRow("Сохранённые доступы прежней версии · $legacyGrants",
            "Старые приглашения администратора сохранены на устройстве. Эта версия не использует их для управления. " +
                "Запросите у владельца новое приглашение с правами администратора или подключитесь по SSH.")
    }
    val cards = administrationCards(rows, directoryProfiles.profiles, directoryProfiles.identities, removedProfileIds)
    val selected = cards.firstOrNull { card -> card.id == selectedId ||
        card.ssh.any { it.id == selectedId } || card.profiles.any { "profile:${it.id}" == selectedId } }
    LaunchedEffect(selectedId, cards, directoryProfiles) {
        if (selectedId != null && selected == null && directoryProfiles.profiles == saved.profiles) onSelect(null)
    }
    cards.filter { selectedId == null || it == selected }.forEach { card -> key(card.id) {
        var endpointId by rememberSaveable { mutableStateOf<String?>(null) }
        val ssh = currentSsh(card.id, endpointId)
        fun isCurrent(route: AdministrationRoute): Boolean {
            val snapshot = Snapshot.takeSnapshot()
            val active = try { snapshot.enter { currentSsh(card.id, endpointId) } }
            finally { snapshot.dispose() }
            if (card.ssh.any { SshSessionService.changedHost(context, it.id) != null }) return false
            return when (route) {
                is AdministrationRoute.Ssh -> active.permits(route.connection) &&
                    active.endpoint?.confirmedIdentity == route.identity && active.endpoint.id == route.endpoint.id
                is AdministrationRoute.Vpn -> active.permits(null) && MigaVpnService.current === route.service &&
                    model.vpnDirectoryProfiles.value.identities[route.target.profileId] == route.target.identity
                is AdministrationRoute.Direct -> {
                    val snapshot = Snapshot.takeSnapshot()
                    try { snapshot.enter { active.permits(null) && model.directAdministration[card.id] === route } }
                    finally { snapshot.dispose() }
                }
            }
        }
        val row = card.ssh.firstOrNull { it.id == endpointId } ?: ssh.endpoint
        val connection = row?.let { connections[it.id] }
        val direct = model.directAdministration[card.id]
        val changedHost = card.ssh.firstNotNullOfOrNull { SshSessionService.changedHost(context, it.id) }
        val access = if (changedHost != null) AdministrationAccess(reason =
            "Ключ SSH изменился. Автоматический вход заблокирован до сверки отпечатка.")
        else rememberAdministrationAccess(card, ssh, status, direct, ::isCurrent)
        val sshConnected = ssh.connection != null
        val sshRequested = card.ssh.firstOrNull { SshSessionService.isRequested(it.id) }
        val sshHasConnection = sshConnected || sshRequested != null
        val migaConnected = direct != null || access.route is AdministrationRoute.Vpn
        val rowOutcome = row?.let { outcomes[it.id] }?.takeUnless {
            it.startsWith("SSH отключён") && sshHasConnection ||
                it.startsWith("SSH подключён") && (connection?.connected != true ||
                    it.contains("Управление доступно") && access.route !is AdministrationRoute.Ssh)
        }
        fun disconnectSsh() {
            val id = (sshRequested ?: ssh.endpoint)?.id ?: return
            SshSessionService.disconnect(id)
            outcomes.remove(id)
        }
        val expanded = selected == card
        val hiddenProfiles = card.profiles.filter { it.hiddenFromRoutes }
        val visibleProfiles = card.profiles.filterNot { it.hiddenFromRoutes }
        val canRestore = card.identity != null && hiddenProfiles.isNotEmpty()
        var directConnecting by remember(card.id) { mutableStateOf(false) }
        var chooseDirect by remember(card.id) { mutableStateOf(false) }
        fun connectDirect(profile: ServerProfile) {
            if (currentSsh(card.id, endpointId).let { it.connection != null || it.checking } ||
                card.ssh.any { SshSessionService.isRequested(it.id) } ||
                opening != null || verifying != null || directConnecting || migaConnected) return
            val identity = card.identity ?: return
            chooseDirect = false
            directConnecting = true
            scope.launch {
                try { model.connectHiddenAdministration(profile.id, identity) }
                catch (error: CancellationException) { throw error }
                catch (error: Exception) { model.report(error) }
                finally { directConnecting = false }
            }
        }
        fun useInvitation() {
            if (card.ssh.any { SshSessionService.changedHost(context, it.id) != null } ||
                direct != null || access.route is AdministrationRoute.Vpn) return
            val available = hiddenProfiles.filterNot { it.requiresInvitation }
            if (available.size == 1) connectDirect(available.single())
            else if (available.size > 1) chooseDirect = true
        }
        fun openCard() {
            onSelect(row?.id ?: card.id)
            onNavigate()
            if (sshHasConnection || changedHost != null || opening != null || verifying != null) return
            if (row != null && row.pin.isNotBlank()) {
                authenticating[row.id] = row
                checkService(row, ::useInvitation)
            } else useInvitation()
        }
        val directAction: @Composable () -> Unit = {
            if (changedHost == null && !sshHasConnection && (direct != null || canRestore && !migaConnected)) {
                VariantPanel {
                    if (direct != null) {
                        VariantRow("Отключить MIGA") { model.disconnectHiddenAdministration(card.id) }
                    } else {
                        VariantRow("Подключиться по MIGA", enabled = !directConnecting &&
                            opening == null && verifying == null && !ssh.checking) {
                            if (hiddenProfiles.size == 1) connectDirect(hiddenProfiles.single()) else chooseDirect = true
                        }
                    }
                }
            }
        }
        if (expanded && chooseDirect) QuickDialog("Выберите приглашение для управления", card.name, { chooseDirect = false }) {
            hiddenProfiles.forEach { profile ->
                QuickAction(profile.name + " · " + profile.id.take(8)) { connectDirect(profile) }
            }
        }
        var chooseRestore by remember(card.id) { mutableStateOf(false) }
        fun restoreProfile(profile: ServerProfile) {
            val identity = card.identity ?: return
            chooseRestore = false
            scope.launch {
                try { model.restoreRouteProfile(profile.id, identity) }
                catch (ex: CancellationException) { throw ex }
                catch (ex: Exception) { model.report(ex) }
            }
        }
        fun restoreConnection() {
            if (hiddenProfiles.size == 1) restoreProfile(hiddenProfiles.single())
            else if (hiddenProfiles.isNotEmpty()) chooseRestore = true
        }
        if (expanded && chooseRestore) {
                QuickDialog("Какое подключение восстановить?", card.name, { chooseRestore = false }) {
                    hiddenProfiles.forEach { profile ->
                        QuickAction(profile.name + " · " + profile.address + " · " + profile.id.take(8)) {
                            restoreProfile(profile)
                        }
                    }
                }
        }
        var chooseShare by remember(card.id) { mutableStateOf(false) }
        var sharingProfile by remember(card.id) { mutableStateOf<ServerProfile?>(null) }
        fun shareInvitation(profile: ServerProfile) {
            chooseShare = false
            sharingProfile = profile
        }
        val shareable by produceState(emptyList<ServerProfile>(), expanded, card.profiles) {
            value = if (expanded) card.profiles.filter { profile ->
                !profile.requiresInvitation && model.canShareInvitation(profile.id)
            } else emptyList()
        }
        val shareInvitationAction: @Composable () -> Unit = {
            if (shareable.isNotEmpty()) VariantPanel {
                VariantRow("Поделиться приглашением VPN", enabled = canEditProfiles && !removingBusy,
                    leadingIcon = R.drawable.ic_nav_share) {
                    if (shareable.size == 1) shareInvitation(shareable.single()) else chooseShare = true
                }
            }
        }
        if (expanded && chooseShare) QuickDialog("Каким приглашением поделиться?", card.name, { chooseShare = false }) {
            shareable.forEach { profile ->
                QuickAction(profile.name + " · " + profile.address + " · " + profile.id.take(8)) { shareInvitation(profile) }
            }
        }
        if (expanded) sharingProfile?.let { profile ->
            PackageActions(saved, !canEditProfiles, model, sharing = profile, onFinish = { sharingProfile = null })
        }
        var administration by rememberSaveable { mutableStateOf(false) }
        if (administration && expanded) {
            ServerAdministrationScreen(card, access, model, saved, ::isCurrent) {
                administration = false
                model.closeAdministration(card.id)
                onNavigate()
            }
        } else {
        val cardActions: @Composable () -> Unit = {
            if (directConnecting || opening != null) LinearProgressIndicator(Modifier.fillMaxWidth())
            if (access.route != null) {
                VariantPanel {
                    VariantRow("Управление сервером",
                        "Приглашения, сеансы, проверка, настройки" + if (access.ports) ", порты" else "",
                        leadingIcon = R.drawable.ic_settings) { administration = true; onNavigate() }
                }
                ServerActions(card, access, model, ::isCurrent)
            } else if (!sshHasConnection && !directConnecting && opening == null && changedHost == null) {
                Button(onClick = onImportInvitation, enabled = canEditProfiles, modifier = Modifier.fillMaxWidth()) {
                    Text("Импорт приглашения")
                }
            }
        }
        val localActions: @Composable () -> Unit = {
            Text("На этом устройстве", style = MaterialTheme.typography.titleMedium)
            VariantPanel {
                visibleProfiles.firstOrNull()?.let { profile ->
                    VariantRow("Открыть в Туннеле", profile.name) { onOpen(profile.id) }
                }
                visibleProfiles.forEach { profile ->
                    VariantRow("Заменить приглашение", profile.name + " · маршруты сохранятся", enabled = canEditProfiles) {
                        onReplaceInvitation(profile.id)
                    }
                }
                PortUpdateImport(model)
                if (access.route != null && !sshHasConnection)
                    VariantRow("Импорт приглашения", enabled = canEditProfiles) { onImportInvitation() }
                VariantRow("Забыть на устройстве", enabled = canEditProfiles && !directConnecting &&
                    opening == null && verifying == null && model.lifecycleJournal.pending(card.id, card.ssh) == null,
                    destructive = true) { removing = card.id }
            }
        }
        val connectDeviceButton: @Composable (String, Boolean, () -> Unit) -> Unit = { label, enabled, connect ->
            Button(onClick = connect, enabled = enabled, modifier = Modifier.fillMaxWidth()) { Text(label) }
        }
        if (row == null) {
            if (expanded) {
                BackHandler { onSelect(null) }
                Header("Управление VPS", onBack = { onSelect(null) })
                VariantIdentity(card.name, card.address, details = listOf("Канал" to access.channel, "Роль" to access.role))
                if (access.reason.isNotEmpty()) Text(access.reason)
                directAction()
                cardActions()
                VariantPanel {
                    VariantRow("Подключиться по SSH", "Добавить реквизиты владельца") { edit = "" }
                }
                if (canRestore) connectDeviceButton("Подключить это устройство", canEditProfiles, ::restoreConnection)
                shareInvitationAction()
                localActions()
            } else VariantPanel { VariantRow(card.name, "${card.address} · ${access.description}") { openCard() } }
        } else {
        var menu by remember { mutableStateOf(false) }
        var sshDetails by rememberSaveable(selectedId) { mutableStateOf(false) }
        var serviceDetails by rememberSaveable(selectedId) { mutableStateOf(false) }
        var install by rememberSaveable { mutableStateOf(false) }
        var serviceAction by rememberSaveable { mutableStateOf<String?>(null) }
        var removalPlan by remember { mutableStateOf<JSONObject?>(null) }
        val matches = visibleProfiles
        val identity = card.identity
        val lifecycleJournal = model.lifecycleJournal
        val pendingLifecycle = lifecycleJournal.pending(card.id, card.ssh)
        val clean = connection?.connected == true && connection.status.contains("Есть права на установку")
        val active = connection?.serviceActive
        val lifecycleIdentity = row.confirmedIdentity?.takeIf {
            connection?.connected == true && connection.identity == it && changedHost == null
        }
        val serviceState = when {
            active == true -> "Работает"
            active == false -> "Остановлена"
            clean -> "Не установлена"
            else -> "Не проверена"
        }
        val hasCredential by produceState(false, row, credentialRevision) {
            value = false
            if (row.pin.isNotBlank()) value = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                try { passwords.read(row.credentialRef, row.credentialContext(row.pin)); true }
                catch (_: SecretUnavailable) { false }
            }
        }
        fun openSsh(change: Boolean = false) {
            if (directConnecting || sshHasConnection && (!change || !sshConnected)) return
            replacePassword = change
            verifying = row
        }
        val pending = remember(identity, revision) { identity?.let(model::pendingDevice) }
        val configChanged by model.dirty.collectAsState()
        LaunchedEffect(matches.map { it.id }, pending, working, configChanged) {
            if (!working && matches.isNotEmpty() && pending != null && identity != null) {
                try { model.finishDevice(identity); revision++ }
                catch (ex: CancellationException) { throw ex }
                catch (ex: Exception) { model.report(ex) }
            }
        }
        val canIssue = identity != null && hiddenProfiles.isEmpty() && matches.isEmpty() &&
            (connection?.let { it.connected && it.ready && it.identity == identity } == true || pending != null)
        val offer = canRestore || canIssue
        val canConnect = !working && (!canRestore || canEditProfiles)
        val action = if (canRestore || pending == null) "Подключить это устройство" else "Продолжить добавление"
        fun connectDevice() {
            menu = false
            if (!offer || !canConnect) return
            if (canRestore) {
                restoreConnection()
                return
            }
            val confirmedIdentity = identity ?: return
            working = true
            scope.launch {
                try { preview = row to model.deviceInvitation(confirmedIdentity, connection) }
                catch (ex: CancellationException) { throw ex }
                catch (ex: Exception) { message = ex.message ?: "Не удалось получить приглашение" }
                finally { working = false; revision++ }
            }
        }
        fun goBack() {
            when {
                sshDetails -> { sshDetails = false; onNavigate() }
                serviceDetails -> { serviceDetails = false; onNavigate() }
                else -> onSelect(null)
            }
        }
        suspend fun finishLifecycle(target: Vps, session: VpsAccess.Connection, attempt: VpsLifecycleAttempt,
                                    result: VpsLifecycleResult) {
            val receipt = result.receipt
            if (!receipt.terminal || lifecycleJournal.atEndpoint(attempt.endpointId) != attempt) {
                outcomes[target.id] = if (receipt == VpsLifecycleReceipt.BUSY) "Действие ещё выполняется. Проверьте исход позднее."
                    else "Исход действия не подтверждён. Повтор заблокирован."
                return
            }
            val refreshed = session.refreshService()
            connections[target.id] = refreshed
            val cleared = receipt == VpsLifecycleReceipt.SUCCEEDED && attempt.action == "remove-full"
            var confirmed = attempt
            if (receipt == VpsLifecycleReceipt.SUCCEEDED && attempt.action == "install") {
                try {
                    confirmed = lifecycleJournal.confirmInstallation(attempt, result, refreshed.identity)
                    showServiceStatus(target, refreshed)
                    model.saveInstalledAdmin(target.name, checkNotNull(confirmed.installedIdentity), refreshed, confirmed.id)
                } catch (cancelled: CancellationException) { throw cancelled }
                catch (failure: Exception) {
                    outcomes[target.id] = if (confirmed.installedIdentity == null || confirmed.installedIdentity != refreshed.identity)
                        failure.message ?: "Не удалось подтвердить ключ завершённой установки."
                    else "MIGA установлена. Проверьте исход выдачи приглашения администратора."
                    return
                }
            } else showServiceStatus(if (cleared) target.copy(identity = null, verified = false) else target, refreshed)
            if (cleared) {
                if (card.identity != null) model.forgetRemovedInstallation(card)
            }
            check(lifecycleJournal.reconcile(confirmed, receipt))
            outcomes[target.id] = when (receipt) {
                VpsLifecycleReceipt.SUCCEEDED -> when (attempt.action) {
                    "install" -> "MIGA установлена. Профиль администратора сохранён"
                    "remove-full" -> "MIGA полностью удалена с VPS"
                    "restart" -> "Перезапуск службы подтверждён"
                    else -> "Действие со службой подтверждено"
                }
                VpsLifecycleReceipt.FAILED -> if (result.candidateFailed)
                    "Комплект MIGA не прошёл проверку на VPS. Проверьте целостность пакета и совместимость с Linux x86-64. Службу не останавливали."
                else "Сервер подтвердил ошибку действия. Состояние службы проверено."
                VpsLifecycleReceipt.NOT_STARTED -> "Сервер подтвердил, что действие не запускалось."
                else -> error("Неопределённый исход действия")
            }
        }
        fun recoverLifecycle(attempt: VpsLifecycleAttempt) {
            val target = card.ssh.firstOrNull(attempt::canRecover) ?: return
            val session = connections[target.id]
            if (session?.connected != true) {
                replacePassword = false
                verifying = target
                return
            }
            opening = target.id
            scope.launch {
                try { finishLifecycle(target, session, attempt, session.recoverLifecycle(context, attempt.id)) }
                catch (cancelled: CancellationException) { throw cancelled }
                catch (_: Exception) { outcomes[target.id] = "Не удалось проверить исход. Повтор заблокирован." }
                finally { opening = null }
            }
        }
        fun prepareRemoval() {
            val session = connection ?: return
            val expected = lifecycleIdentity ?: return
            if (pendingLifecycle != null) return
            opening = row.id
            scope.launch {
                try {
                    val plan = session.lifecycle(context, expected, "preview-full")
                    check(validFullRemovalPlan(plan)) {
                        lifecycleMessage(plan)
                    }
                    removalPlan = plan
                    serviceAction = "remove-full"
                } catch (cancelled: CancellationException) { throw cancelled }
                catch (failure: Exception) { outcomes[row.id] = failure.message ?: "Не удалось проверить состав установки" }
                finally { opening = null }
            }
        }
        if (expanded) {
            BackHandler { goBack() }
            Header(when {
                sshDetails -> "Реквизиты SSH"
                serviceDetails -> "Действия службы"
                else -> "Управление VPS"
            }, onBack = ::goBack)
            val sshState = when {
                connection?.connected == true -> "Подключён"
                hasCredential -> "Пароль сохранён"
                else -> "Нет активной сессии"
            }
            val overview = when {
                sshDetails -> listOf("SSH" to sshState)
                serviceDetails -> listOf("Служба MIGA" to serviceState)
                else -> listOf("Служба MIGA" to serviceState, "Канал управления" to access.channel, "Роль" to access.role)
            }
            val egress = connection?.outgoing?.takeIf { !sshDetails && connection.connected }
            VariantIdentity(card.name, if (sshDetails) row.host + ":" + row.port else card.address, details = if (egress != null) overview + ("Выходной интерфейс" to egress) else overview)
            if (sshDetails) {
                VariantPanel {
                    VariantRow("Пользователь SSH", row.user.ifBlank { "По умолчанию" })
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                    VariantRow("Пароль SSH", if (hasCredential) "Сохранён на этом устройстве" else "Не сохранён")
                }
                rowOutcome?.let { Text(it, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                VariantPanel {
                    VariantRow("Редактировать реквизиты") { edit = row.id }
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                    if (hasCredential) {
                        VariantRow("Изменить пароль SSH", enabled = opening == null && verifying == null) { openSsh(change = true) }
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                    }
                    VariantRow("Открыть в SSH-клиенте") {
                        try { context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(row.uri().toASCIIString()))) }
                        catch (_: ActivityNotFoundException) { message = "На устройстве нет приложения для SSH-ссылок" }
                        catch (_: SecurityException) { message = "Android запретил открыть SSH-клиент" }
                    }
                }
            } else if (serviceDetails) {
                rowOutcome?.let { Text(it, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                VariantPanel {
                    VariantRow("Проверить состояние службы", enabled = opening == null && verifying == null &&
                        !migaConnected && !directConnecting && (!sshHasConnection || connection?.connected == true)) { checkService(row) }
                    if (pendingLifecycle != null) {
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                        val origin = card.ssh.firstOrNull(pendingLifecycle::canRecover)
                        VariantRow("Проверить исход действия", "Повтор заблокирован до подтверждения",
                            enabled = origin != null && opening == null && verifying == null) { recoverLifecycle(pendingLifecycle) }
                        if (origin != null && origin.id != row.id) {
                            outcomes[origin.id]?.let { Text(it, Modifier.padding(12.dp)) }
                        }
                    }
                    if (clean && kitAvailable && pendingLifecycle == null) {
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                        VariantRow("Установить MIGA", enabled = opening == null) { install = true }
                    }
                    val canControl = lifecycleIdentity != null && pendingLifecycle == null && opening == null && verifying == null
                    listOf(
                        "Запустить службу" to "start",
                        "Остановить службу" to "stop",
                        "Перезапустить службу" to "restart",
                        "Обновить службу" to "update",
                        "Переустановить службу" to "reinstall",
                    ).forEach { (label, action) ->
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                        val applicable = when (action) {
                            "start" -> active == false
                            "stop", "restart" -> active == true
                            else -> kitAvailable
                        }
                        VariantRow(label, if (lifecycleIdentity == null) "Требуется проверенный SSH" else null,
                            enabled = canControl && applicable) { serviceAction = action }
                    }
                }
            } else {
                rowOutcome?.let { Text(it, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                if (access.reason.isNotEmpty()) Text(access.reason, color = MaterialTheme.colorScheme.onSurfaceVariant)
                if (card.ssh.size > 1) {
                    VariantPanel {
                        card.ssh.forEach { endpoint ->
                            VariantRow(endpoint.name, "${endpoint.user}@${endpoint.host}:${endpoint.port}",
                                enabled = endpoint != row && opening == null && verifying == null) { endpointId = endpoint.id }
                        }
                    }
                }
                directAction()
                cardActions()
                if (clean && kitAvailable && pendingLifecycle == null) {
                    VariantPanel { VariantRow("Установить MIGA", enabled = opening == null) { install = true } }
                }
                if (connection != null && lifecycleIdentity != null && pendingLifecycle == null && changedHost == null)
                    key(connection, lifecycleIdentity) { MirrorPanel(connection, lifecycleIdentity) }
                Text("SSH владельца", style = MaterialTheme.typography.titleMedium)
                VariantPanel {
                    if (sshHasConnection)
                        VariantRow("Отключить SSH", detail = if (sshConnected) null else "Восстанавливаем SSH…",
                            onClick = { disconnectSsh(); useInvitation() })
                    else VariantRow(if (changedHost != null) "Сверить отпечаток" else "Подключиться по SSH",
                        enabled = opening == null && verifying == null && !directConnecting) { openSsh() }
                    HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                    VariantRow("Реквизиты SSH", symbol = "⌘") { sshDetails = true; onNavigate() }
                    if (sshConnected || pendingLifecycle != null) {
                        HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
                        VariantRow("Действия службы", symbol = "↻") {
                            serviceDetails = true
                            onNavigate()
                        }
                    }
                }
                if (offer) connectDeviceButton(action, canConnect, ::connectDevice)
                shareInvitationAction()
                localActions()
                if (lifecycleIdentity != null && pendingLifecycle == null) VariantPanel {
                    VariantRow("Полностью удалить MIGA с VPS", "Требуется подтверждение плана удаления",
                        destructive = true, enabled = opening == null && verifying == null, onClick = ::prepareRemoval)
                }
            }
        } else {
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.weight(1f)) {
                    VariantPanel {
                        VariantRow(card.name, "${card.address} · ${access.description}") { openCard() }
                    }
                }
            Box {
                IconButton({ menu = true }, Modifier.semantics { contentDescription = "Действия VPS ${row.name}" }) { Text("⋮") }
                if (menu) QuickDialog("Действия с VPS", row.name + " · " + row.host + ":" + row.port + " · " + row.user,
                    { menu = false }) {
                    QuickAction("Открыть управление") { menu = false; openCard() }
                    if (offer) QuickAction(action, canConnect) { connectDevice() }
                    if (matches.isNotEmpty()) {
                        QuickAction("Открыть в Туннеле") {
                            menu = false
                            onOpen((matches.find { it.id == saved.primaryVpnProfile?.id } ?: matches.first()).id)
                        }
                    }
                    QuickAction("Редактировать VPS") { menu = false; edit = row.id }
                    QuickAction("Забыть на устройстве", enabled = canEditProfiles && pendingLifecycle == null &&
                        opening == null && verifying == null && !directConnecting,
                        destructive = true) { menu = false; removing = card.id }
                }
            }
            }
        }
        if (install && connection != null) {
            var publicHost by rememberSaveable(row.id) { mutableStateOf(row.host) }
            var outgoing by remember(connection) { mutableStateOf("") }
            var choose by remember { mutableStateOf(false) }
            AlertDialog(onDismissRequest = { if (opening == null) install = false },
                title = { Text("Установить MIGA · " + row.name) },
                text = {
                    Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(publicHost, { publicHost = it }, enabled = opening == null, singleLine = true,
                            label = { Text("Публичный IPv4 VPS") })
                        Text("Выходной сетевой интерфейс сервера")
                        Box {
                            OutlinedButton({ choose = true }, enabled = opening == null) {
                                Text(outgoing.ifEmpty { "Автоматически · по маршруту IPv4" })
                            }
                            DropdownMenu(expanded = choose, onDismissRequest = { choose = false }) {
                                (listOf("") + connection.interfaces).forEach { name ->
                                    DropdownMenuItem(text = { Text(name.ifEmpty { "Автоматически" }) },
                                        onClick = { outgoing = name; choose = false })
                                }
                            }
                        }
                        Text("Новая установка создаёт новые ключи. Прежние приглашения недействительны. Сайт устанавливается отдельно.")
                    }
                },
                confirmButton = { TextButton(enabled = pendingLifecycle == null && opening == null && publicHost.isNotBlank(), onClick = {
                    opening = row.id
                    scope.launch {
                        try {
                            val attempt = lifecycleJournal.begin(card.id, row, "install")
                            val reply = connection.installVpn(context, publicHost, id = attempt.id, outgoingName = outgoing)
                            finishLifecycle(row, connection, attempt, VpsLifecycleResult.read(reply))
                            install = false
                        } catch (error: CancellationException) { throw error }
                        catch (_: Exception) {
                            outcomes[row.id] = "Установка не подтверждена. Проверьте исход действия."
                            install = false
                        } finally { opening = null }
                    }
                }) { Text("Установить") } },
                dismissButton = { TextButton(enabled = opening == null, onClick = { install = false }) { Text("Отмена") } })
        }
        serviceAction?.let { action ->
            val title = when (action) {
                "start" -> "Запустить службу"
                "stop" -> "Остановить службу"
                "restart" -> "Перезапустить службу"
                "update" -> "Обновить службу"
                "reinstall" -> "Переустановить службу"
                else -> "Полностью удалить MIGA с VPS"
            }
            val plan = removalPlan
            var reviewed by remember(plan, lifecycleIdentity, connection) { mutableStateOf(false) }
            var consent by remember(plan, lifecycleIdentity, connection) { mutableStateOf(false) }
            if (action == "remove" || action == "remove-full" && plan == null) {
                LaunchedEffect(Unit) { serviceAction = null }
            } else AlertDialog(onDismissRequest = { if (opening == null) serviceAction = null },
                title = { Text(if (reviewed) "Окончательно удалить MIGA с ${card.name}?" else "$title · ${card.name}") },
                text = {
                    if (action == "remove-full") {
                        Column(Modifier.heightIn(max = 240.dp).verticalScroll(rememberScrollState())) {
                            Text("Удалятся служба, ключи, приглашения и настройки MIGA. VPN-сеансы завершатся. Для новой установки потребуется SSH.")
                            plan?.optString("site")?.takeIf { it.isNotBlank() }?.let {
                                Text("Сайт $it будет отключён, данные сохранятся в архиве на VPS")
                            }
                            if (!reviewed) Row(verticalAlignment = Alignment.CenterVertically) {
                                Checkbox(consent, { consent = it })
                                Text("Я понимаю, что удаление необратимо")
                            }
                            if (!reviewed) listOf("files", "directories", "units", "chains", "hooks").forEach { name ->
                                val items = plan?.optJSONArray(name)
                                repeat(items?.length() ?: 0) { Text(checkNotNull(items).getString(it)) }
                            }
                        }
                    } else if (action == "update" || action == "reinstall") {
                        Text("Ключи, приглашения и настройки сохранятся. Работающая служба перезапустится.")
                    } else if (action != "start") Text("Действующие VPN-сеансы будут прерваны.")
                },
                confirmButton = { TextButton(enabled = pendingLifecycle == null && opening == null &&
                    lifecycleIdentity != null && (action != "remove-full" || consent), onClick = {
                    if (action == "remove-full" && !reviewed) {
                        reviewed = true
                        return@TextButton
                    }
                    val session = connection ?: return@TextButton
                    val expected = lifecycleIdentity ?: return@TextButton
                    opening = row.id
                    serviceAction = null
                    scope.launch {
                        try {
                            if (action == "remove-full") {
                                val current = session.lifecycle(context, expected, "preview-full")
                                check(validFullRemovalPlan(current) && current.getString("token") == plan?.getString("token") &&
                                    current.optString("site") == plan?.optString("site")) {
                                    "План изменился. Откройте полное удаление заново и проверьте состав."
                                }
                            } else {
                                val state = session.lifecycle(context, expected, "inspect")
                                check(state.optString("status") == "installed") { lifecycleMessage(state) }
                            }
                            val attempt = lifecycleJournal.begin(card.id, row, action)
                            val reply = when (action) {
                                "remove-full" -> session.lifecycle(context, expected, "remove-full", checkNotNull(plan).getString("token"), attempt.id)
                                "update", "reinstall" -> session.installVpn(context, expected.host, update = expected, id = attempt.id)
                                else -> session.controlService(context, expected, action, attempt.id)
                            }
                            finishLifecycle(row, session, attempt, VpsLifecycleResult.read(reply))
                        } catch (cancelled: CancellationException) { throw cancelled }
                        catch (failure: Exception) {
                            outcomes[row.id] = if (lifecycleJournal.atEndpoint(row.id) != null)
                                "Действие не подтверждено. Проверьте исход перед повтором."
                            else failure.message ?: "Действие не выполнено"
                        } finally {
                            removalPlan = null
                            opening = null
                        }
                    }
                }) { Text(if (action == "remove-full" && !reviewed) "Продолжить" else "Подтвердить") } },
                dismissButton = { TextButton({ serviceAction = null }, enabled = opening == null) { Text("Отмена") } })
        }
        HorizontalDivider()
        }
    } } }
    if (message.isNotEmpty()) Text(message)
    preview?.let { (row, qr) ->
        QuickDialog("Сохранить VPN-профиль?", row.name + " · " + row.host + ":" + row.port + " · " + row.user,
            { if (!working) preview = null }) {
            Text("Доступ для этого устройства готов. Сохраните подключение в список VPN-профилей.")
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                OutlinedButton(enabled = !working, onClick = { preview = null }) { Text("Отмена") }
                Spacer(Modifier.width(8.dp))
                Button(enabled = !working, onClick = {
                    if (!working) {
                        working = true
                        scope.launch {
                            try { model.importDevice(row.name, qr); preview = null }
                            catch (ex: CancellationException) { throw ex }
                            catch (ex: Exception) { message = ex.message ?: "Не удалось сохранить профиль" }
                            finally { working = false; revision++ }
                        }
                    }
                }) { Text("Сохранить профиль") }
            }
        }
    }
    verifying?.let { row ->
        SshLogin(row, replacePassword, model, passwords, dismiss = { verifying = null }) { session, pin ->
            credentialRevision++
            showServiceStatus(row, session, pin)
        }
    }
    cards.firstOrNull { it.id == removing }?.let { card ->
        AlertDialog(onDismissRequest = { if (!removingBusy) removing = null }, title = { Text("Забыть на устройстве «${card.name}»?") },
            text = { Text("Записи SSH и приглашения только для администрирования будут удалены с устройства. Приглашения для маршрутизации и правила сохранятся.") },
            confirmButton = { TextButton({
                removingBusy = true
                scope.launch {
                    try {
                        val deleted = model.removeAdministrationInvitations(card.profiles)
                        val endpoints = card.ssh.map { it.id }.toSet()
                        card.ssh.forEach { endpoint ->
                            passwords.delete(endpoint.credentialRef)
                            SshSessionService.markChangedHost(context, endpoint.id, null)
                            SshSessionService.disconnect(endpoint.id)
                            outcomes.remove(endpoint.id)
                        }
                        model.disconnectHiddenAdministration(card.id)
                        model.closeAdministration(card.id)
                        save(rows.filterNot { it.id in endpoints }, (removedProfileIds + card.profiles.map { it.id }) - deleted)
                        onSelect(null)
                    } catch (ex: CancellationException) { throw ex }
                    catch (ex: Exception) { model.report(ex) }
                    finally {
                        removingBusy = false
                        removing = null
                    }
                }
            }, enabled = canEditProfiles && !removingBusy && model.lifecycleJournal.pending(card.id, card.ssh) == null) { Text("Удалить") } },
            dismissButton = { TextButton({ removing = null }, enabled = !removingBusy) { Text("Отмена") } })
    }
    edit?.let { id -> key(id) {
        val row = rows.find { it.id == id }
        var name by rememberSaveable { mutableStateOf(row?.name ?: selected?.name.orEmpty()) }
        var host by rememberSaveable { mutableStateOf(row?.host ?: selected?.address.orEmpty()) }
        var port by rememberSaveable { mutableStateOf(vpsPortDraft(row?.port)) }
        var user by rememberSaveable { mutableStateOf(row?.user ?: "root") }
        var error by remember { mutableStateOf("") }
        AlertDialog(onDismissRequest = { edit = null }, title = { Text(if (row == null) "Сервер владельца" else "Реквизиты SSH") },
            text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                OutlinedTextField(name, { name = it }, label = { Text("Название") }, singleLine = true)
                OutlinedTextField(host, { host = it }, label = { Text("Имя хоста или IP") }, singleLine = true)
                OutlinedTextField(port, { port = it }, label = { Text("Порт SSH") }, singleLine = true)
                OutlinedTextField(user, { user = it }, label = { Text("Пользователь SSH") }, singleLine = true)
                if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
            } }, confirmButton = { TextButton({
                val n = port.toIntOrNull()
                if (name.isBlank() || name.length > 80 || host.isBlank() || n == null || n !in 1..65535 ||
                    !user.matches(Regex("[a-zA-Z0-9._-]{0,64}"))) { error = "Проверьте название, адрес, порт и имя пользователя"; return@TextButton }
                val value = Vps(row?.id ?: UUID.randomUUID().toString(), name.trim(), host.trim(), n, user)
                if (runCatching { value.uri().host }.getOrNull() == null) { error = "Проверьте адрес VPS"; return@TextButton }
                if (rows.any { it.id != value.id && it.uri() == value.uri() }) { error = "Такое подключение уже есть"; return@TextButton }
                if (row != null && row.uri() != value.uri() && model.lifecycleJournal.atEndpoint(row.id) != null) {
                    error = "Сначала проверьте исход действия со службой"
                    return@TextButton
                }
                if (row != null && row.uri() != value.uri()) {
                    passwords.delete(row.credentialRef)
                    SshSessionService.disconnect(row.id)
                    SshSessionService.markChangedHost(context, row.id, null)
                    outcomes.remove(row.id)
                }
                val updated = if (row != null && row.uri() == value.uri()) value.copy(identity = row.identity, pin = row.pin, verified = row.verified) else value
                save(if (row == null) rows + updated else rows.map { if (it.id == updated.id) updated else it })
                edit = null
                outcomes[updated.id] = "Реквизиты SSH сохранены"
                if (row == null) {
                    onSelect(updated.id)
                    replacePassword = false
                    verifying = updated
                }
            }) { Text(if (row == null) "Продолжить по SSH" else "Сохранить сервер") } }, dismissButton = { TextButton({ edit = null }) { Text("Отмена") } })
    } }
}

internal fun validFullRemovalPlan(plan: JSONObject) =
    plan.optString("status") == "preview" && plan.optJSONArray("directories") != null &&
        (plan.optJSONArray("files")?.length() ?: 0) > 0 && plan.optString("token").matches(Regex("[0-9a-f]{64}"))

@Composable
private fun SshLogin(row: Vps, replacePassword: Boolean, model: MigaViewModel, passwords: ProtectedFiles,
                     dismiss: () -> Unit, connected: (VpsAccess.Connection, String) -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val authenticating = model.authenticatingVps
    val outcomes = model.vpsOutcomes
    val changed = SshSessionService.changedHost(context, row.id)
    var firstFingerprint by remember(row.id, changed) { mutableStateOf(changed) }
    var password by remember(row.id) { mutableStateOf("") }
    var rememberPassword by remember(row.id) { mutableStateOf(replacePassword) }
    var changingPassword by remember(row.id) { mutableStateOf(replacePassword) }
    val hasPassword by produceState<Boolean?>(null, row.credentialRef, row.pin) {
        value = null
        value = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
            try { passwords.read(row.credentialRef, row.credentialContext(row.pin)); true }
            catch (_: SecretUnavailable) { false }
        }
    }
    val useStored = hasPassword == true && !changingPassword
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf("") }
    AlertDialog(onDismissRequest = { if (!busy) dismiss() },
        title = { Text("Подключиться по SSH · ${row.name}") },
        text = { Column(Modifier.verticalScroll(rememberScrollState())) {
            val fingerprint = firstFingerprint
            if (fingerprint != null) {
                if (changed != null) Text("Ключ SSH изменился. Сверьте новый отпечаток независимо перед входом. Прежний ключ: ${row.pin}")
                else Text("Первое подключение к ${row.uri().rawAuthority}. Доверяете этому SSH-хосту?")
                Text(fingerprint)
            } else {
                Text("Вход по SSH для ${row.uri().rawAuthority}")
            }
            if (fingerprint == null && useStored) Row(verticalAlignment = Alignment.CenterVertically) {
                Text("••••••••", Modifier.weight(1f))
                TextButton(enabled = !busy, onClick = {
                    password = ""; changingPassword = true; rememberPassword = true
                }) { Text("Изменить") }
            } else if (fingerprint == null || changed != null && !useStored) {
                OutlinedTextField(password, { password = it }, label = { Text("Пароль SSH") },
                    singleLine = true, enabled = !busy, visualTransformation = PasswordVisualTransformation())
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Checkbox(checked = rememberPassword, onCheckedChange = { rememberPassword = it }, enabled = !busy)
                    Text("Сохранить пароль на этом устройстве")
                }
            }
            if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
        } },
        confirmButton = { TextButton(enabled = !busy && hasPassword != null && (useStored || password.isNotBlank()), onClick = {
            busy = true
            val connectionPin = firstFingerprint ?: row.pin
            error = ""
            scope.launch {
                val attempt = Any()
                var sshLease: Long? = null
                try {
                    val credential = if (useStored) kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                        passwords.read(row.credentialRef, row.credentialContext(row.pin))
                    } else password
                    sshLease = SshSessionService.begin(context)
                    val session = VpsAccess.connect(row.host, row.port, row.user, connectionPin, credential) {
                        authenticating[row.id] = attempt
                        outcomes[row.id] = "SSH подключён · Проверяем права MIGA…"
                    }
                    try {
                        if ((changed != null || !useStored) && !session.status.contains("Не удалось")) {
                            kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                                if (rememberPassword || useStored) passwords.put(row.credentialRef, row.credentialContext(connectionPin), credential, replace = true)
                                else passwords.delete(row.credentialRef)
                            }
                        }
                    } catch (e: Exception) { session.close(); throw e }
                    SshSessionService.replace(row.id, session, checkNotNull(sshLease)) {
                        VpsAccess.connect(row.host, row.port, row.user, connectionPin, credential) {}
                    }
                    SshSessionService.markChangedHost(context, row.id, null)
                    connected(session, connectionPin)
                    dismiss()
                } catch (e: VpsAccess.UnknownHostKey) {
                    firstFingerprint = e.fingerprint
                } catch (e: CancellationException) { throw e }
                catch (e: Exception) {
                    password = ""
                    firstFingerprint = null
                    val hostKeyChanged = e is VpsAccess.HostKeyChanged
                    if (changingPassword && !hostKeyChanged) {
                        error = e.message ?: "Не удалось заменить пароль SSH"
                        return@launch
                    }
                    SshSessionService.disconnect(row.id)
                    if (e is VpsAccess.HostKeyChanged) SshSessionService.markChangedHost(context, row.id, e.fingerprint)
                    outcomes[row.id] = "Не удалось подключиться по SSH · " +
                        (e.message ?: "Ошибка соединения")
                    dismiss()
                } finally {
                    if (sshLease != null) SshSessionService.finish()
                    if (authenticating[row.id] === attempt) authenticating.remove(row.id)
                    busy = false
                }
            }
        }) { Text(if (firstFingerprint == null) "Подключиться" else "Доверять и подключиться") } },
        dismissButton = { TextButton({ dismiss() }, enabled = !busy) { Text("Отмена") } })
}
