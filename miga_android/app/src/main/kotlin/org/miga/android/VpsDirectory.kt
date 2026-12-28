@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)

package org.miga.android

import androidx.compose.foundation.clickable

import androidx.activity.compose.BackHandler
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
import androidx.compose.ui.input.pointer.pointerInput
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

@Composable
private fun MaintenanceHeader() {
    VpsTitle("Обслуживание")
    VpsHint("Ключи, настройки и доступы сохранятся. При аварии или после полного удаления нужен SSH владельца.")
}

private const val removeLocal = "Удалить из администрирования"

internal enum class SshServiceCommand(val operation: String, val title: String, val running: Boolean) {
    START("start", "Запустить службу", false),
    STOP("stop", "Остановить службу", true),
    RESTART("restart", "Перезапустить MIGA", true),
}

internal fun sshServiceControls(serviceActive: Boolean?, ownerConfirmed: Boolean, blocked: Boolean) =
    SshServiceCommand.entries.associateWith { ownerConfirmed && !blocked && serviceActive == it.running }

internal data class Vps(val id: String, val name: String, val host: String, val port: Int, val user: String,
                        val identity: VpnIdentity? = null, val pin: String = "", val verified: Boolean = true,
                        val credentialRef: String? = legacySshCredentialRef(id), val adminMirrorId: String? = null) {
    val confirmedIdentity get() = identity?.takeIf { verified && pin.isNotBlank() }
    fun observeIdentity(observed: VpnIdentity?, fingerprint: String = pin): Vps {
        val sameHostKey = pin.isNotBlank() && pin.trim().removePrefix("SHA256:") == fingerprint.trim().removePrefix("SHA256:")
        return copy(identity = observed ?: identity?.takeIf { sameHostKey }, pin = fingerprint.trim(),
            verified = observed != null || (sameHostKey && confirmedIdentity != null))
    }
    fun credentialContext(fingerprint: String) =
        JSONArray(listOf(id, host, port, user, fingerprint.trim().removePrefix("SHA256:"))).toString()
    fun uri() = URI("ssh", user.ifBlank { null }, host, port, null, null, null)
    fun json() = JSONObject().put("id", id).put("name", name).put("host", host).put("port", port).put("user", user).put("pin", pin).put("verified", verified).apply {
        adminMirrorId?.let { put("adminMirrorProfileId", it) }
        identity?.let { put("vpnHost", it.host); put("vpnKey", it.publicKey) }
        if (credentialRef != legacySshCredentialRef(id)) put("sshCredential", credentialRef ?: JSONObject.NULL)
    }
}

private fun legacySshCredentialRef(id: String) =
    UUID.nameUUIDFromBytes(id.toByteArray(Charsets.UTF_8)).toString()

internal fun readVpsRows(encoded: String): List<Vps> {
    val array = JSONArray(encoded)
    return List(array.length()) { index -> array.getJSONObject(index).let {
        val id = it.getString("id")
        val credential = when {
            !it.has("sshCredential") -> legacySshCredentialRef(id)
            it.isNull("sshCredential") -> null
            else -> readSshCredentialReference(it.get("sshCredential"))
        }
        Vps(id, it.getString("name"), it.getString("host"), it.getInt("port"), it.getString("user"),
            if (it.has("vpnKey")) VpnIdentity(it.getString("vpnHost"), it.getString("vpnKey")) else null,
            it.optString("pin"), it.optBoolean("verified", true), credential,
            when {
                it.has("adminMirrorProfileId") -> (it.get("adminMirrorProfileId") as String).also { id -> require(id.isNotBlank()) }
                // A development build stored SSH endpoint IDs. Never silently reuse one as a VPN profile.
                it.has("adminMirrorId") -> "obsolete-ssh:" + it.getString("adminMirrorId")
                else -> null
            })
    } }
}

// Lifecycle results can already contain a confirmed installation key or a cleared identity.
internal fun List<Vps>.withServiceStatus(row: Vps, observed: VpnIdentity?, pin: String): List<Vps> {
    val saved = firstOrNull { it.id == row.id } ?: return this
    val updated = row.observeIdentity(observed.takeIf { row.confirmedIdentity == it }, pin)
    if (updated == saved) return this
    return map { if (it.id == row.id) updated else it }
}

internal fun sshFailureMessage(failure: String, hasInvitation: Boolean, connectedByInvitation: Boolean): String =
    when {
        connectedByInvitation -> "$failure. Подключились по приглашению администратора."
        !hasInvitation -> "$failure. Нет действующего приглашения."
        else -> failure
    }

private fun lifecycleMessage(reply: JSONObject): String = when (reply.optString("reason", reply.optString("error"))) {
    "identity_changed" -> "Ключ VPS изменился. Проверьте сервер."
    "root_required" -> "Для действия со службой нужны права root через SSH."
    "forwarding" -> "Удаление выполнено частично. Не удалось восстановить сетевые настройки VPS."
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
                                     administration: Boolean, setAdministration: (Boolean) -> Unit,
                                     selectedId: String?, onSelect: (String?) -> Unit,
                                     createRequested: Boolean, onCreateShown: () -> Unit,
                                     onImportInvitation: () -> Unit,
                                     onReplaceInvitation: (String) -> Unit,
                                     canEditProfiles: Boolean, initialVpnMirrorId: String? = null) {
    val context = LocalContext.current
    val store = remember { VpsDirectoryStore(context) }
    val passwords = remember { ProtectedFiles(context.applicationContext, "vps-ssh", "miga_vps_ssh_v1") }
    val credentialsStore = remember { SshDirectoryCredentials(store, passwords) }
    var rows by remember {
        mutableStateOf(readVpsRows(store.read()?.get("servers") as? String ?: "[]"))
    }
    fun save(next: List<Vps>, names: Map<String, String> = emptyMap()) {
        saveSshDirectory(store, encodeSshRows(next), names, expected = rows)
        rows = next
    }
    model.removedServer.value?.let { identity ->
        LaunchedEffect(identity) {
            try {
                save(rows.map { if (it.identity == identity) it.copy(identity = null, verified = false) else it })
                model.removedServer.value = null
                onSelect(null)
            } catch (error: IllegalStateException) { model.report(error) }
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
    var requestedMirror by rememberSaveable { mutableStateOf<String?>(null) }
    LaunchedEffect(createRequested) {
        if (createRequested) {
            requestedMirror = initialVpnMirrorId
            edit = ""
            onCreateShown()
        }
    }
    val scope = rememberCoroutineScope()
    var verifying by remember { mutableStateOf<Vps?>(null) }
    var pendingAddition by remember { mutableStateOf<String?>(null) }
    var replacePassword by remember { mutableStateOf(false) }
    val kitVersion = BuildConfig.BUNDLED_SERVICE_VERSION
    val kitAvailable = kitVersion.isNotEmpty()
    val currentSelection by rememberUpdatedState(selectedId)
    var updating by remember { mutableStateOf<String?>(null) }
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
        // Existing credentials prove SSH access, not consent to replace the saved VPN identity.
        val next = rows.withServiceStatus(row, session.identity, pin)
        if (next !== rows) save(next)
    }
    val mirrorChoice = rememberSaveable(selectedId, saver = androidx.compose.runtime.saveable.Saver<CardMirrorChoice, String>(
        save = { it.owner.orEmpty() }, restore = { CardMirrorChoice(it.takeIf(String::isNotEmpty)) }
    )) { CardMirrorChoice() }
    fun checkService(row: Vps, fallback: (() -> Unit)? = null) {
        if (!mirrorChoice.canConnect) return
        if (SshSessionService.changedHost(context, row.id) != null) {
            replacePassword = false
            verifying = row
            return
        }
        if (opening != null || verifying != null) return
        opening = row.id
        val selection = currentSelection
        scope.launch {
            val attempt = Any()
            var sshLease: Long? = null
            var useInvitation = false
            try {
                val current = connections[row.id]?.takeIf { it.connected }
                val refreshed = current?.refreshService()
                val stuck = current != null && refreshed?.identity == null &&
                    refreshed?.status?.contains("Не удалось проверить") == true && !current.responds()
                if (stuck) {
                    check(connections[row.id] === current && currentSelection == selection && current?.handlingCommand != true)
                    SshSessionService.disconnect(row.id)
                }
                val session = if (refreshed != null && !stuck) refreshed else {
                    val credential = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                        try { row.credentialRef?.let { passwords.read(it, row.credentialContext(row.pin)) } }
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
                    val app = context.applicationContext
                    val mirror = row.readMirror(app)
                    suspend fun openChecked() = VpsAccess.connect(row.host, row.port, row.user, row.pin, credential, mirror) {
                        authenticating[row.id] = attempt
                    }
                    val replacement = try { openChecked() }
                    catch (failure: SshMirrorFailure) {
                        if (!stuck || failure.message !in setOf(mirrorLimitMessage(1), mirrorLimitMessage(2))) throw failure
                        delay(1500)
                        check(currentSelection == selection && rows.contains(row) && !connections.containsKey(row.id))
                        openChecked()
                    }
                    replacement.also { opened ->
                            if (currentSelection != selection || !rows.contains(row)) {
                                opened.close()
                                return@launch
                            }
                            SshSessionService.replace(row.id, opened, checkNotNull(sshLease)) {
                                VpsAccess.connect(row.host, row.port, row.user, row.pin, credential, row.readMirror(app)) {}
                            }
                        }
                }
                if (current != null && !stuck) {
                    if (connections[row.id] !== current || currentSelection != selection) return@launch
                    connections[row.id] = session
                }
                showServiceStatus(row, session)
            } catch (error: CancellationException) { throw error }
            catch (error: VpsAccess.HostKeyChanged) {
                SshSessionService.markChangedHost(context, row.id, error.fingerprint)
                SshSessionService.disconnect(row.id)
                outcomes[row.id] = "Ключ SSH изменился. Сверьте новый отпечаток с владельцем."
            } catch (error: Exception) {
                useInvitation = fallback != null && row.adminMirrorId == null
                outcomes[row.id] = "SSH недоступен · " + (error.message ?: "Ошибка соединения")
            }
            finally {
                if (sshLease != null) SshSessionService.finish()
                if (authenticating[row.id] === attempt || authenticating[row.id] === row) authenticating.remove(row.id)
                opening = null
                if (useInvitation && currentSelection == selection && rows.any { it == row }) fallback?.invoke()
            }
        }
    }
    var working by remember { mutableStateOf(false) }
    var revision by remember { mutableIntStateOf(0) }
    var message by remember { mutableStateOf("") }
    val directoryProfiles by model.vpnDirectoryProfiles.collectAsState()
    val status by model.status.collectAsState()
    val removedProfileIds = directoryProfiles.removed
    LaunchedEffect(model) {
        while (true) {
            model.refreshAdministrationExclusions()
            delay(1500)
        }
    }
    LaunchedEffect(directoryProfiles.targets, status.phase, status.servers.keys) {
        model.recoverLegacyAdministrationGrants()
    }
    var aliases by remember { mutableStateOf(store.read().orEmpty().filterKeys { it.startsWith("name:") }) }
    var renaming by remember { mutableStateOf<String?>(null) }
    val cards = administrationCards(rows, directoryProfiles.profiles, directoryProfiles.identities, removedProfileIds,
        directoryProfiles.grants).map { card ->
        card.copy(alias = aliases["name:" + card.id] as? String)
    }
    var siteDetails by rememberSaveable(selectedId) { mutableStateOf(false) }
    var serviceDetails by rememberSaveable(selectedId) { mutableStateOf(false) }
    var loginGrantId by remember(selectedId) { mutableStateOf<String?>(null) }
    var invitationLogin by remember(selectedId) { mutableStateOf<InvitationSshForm?>(null) }
    val credentials = rows.find { it.id == edit }
    var savingCredentials by remember(edit) { mutableStateOf(false) }
    val editingCredentials = credentials != null || invitationLogin != null
    val scroll = key(selectedId, serviceDetails, credentials?.id, invitationLogin) { rememberScrollState() }
    fun onNavigate() { scope.launch { scroll.scrollTo(0) } }
    fun back() {
        when {
            invitationLogin != null -> if (!savingCredentials) invitationLogin = null
            credentials != null -> if (!savingCredentials) edit = null
            serviceDetails -> serviceDetails = false
            else -> onSelect(null)
        }
    }
    if (selectedId != null && !administration && !siteDetails && !serviceDetails) {
        BackHandler { back() }
        VpsHeader(when {
            invitationLogin == InvitationSshForm.CONNECT -> "Вход по SSH"
            editingCredentials -> "Реквизиты SSH"
            else -> "Управление VPS"
        }, ::back)
    }
    val contentModifier = when {
        administration || siteDetails || serviceDetails -> Modifier
        selectedId != null && !editingCredentials -> Modifier.vpsScroll(scroll).padding(12.dp)
        else -> Modifier.verticalScroll(scroll).padding(horizontal = 12.dp).padding(top = 12.dp, bottom = 14.dp)
    }
    var activity by remember(selectedId) { mutableLongStateOf(android.os.SystemClock.elapsedRealtime()) }
    Column(Modifier.fillMaxWidth().then(contentModifier).pointerInput(selectedId) {
        awaitPointerEventScope {
            while (true) {
                val event = awaitPointerEvent(androidx.compose.ui.input.pointer.PointerEventPass.Initial)
                if (event.changes.any { it.pressed && !it.previousPressed }) activity = android.os.SystemClock.elapsedRealtime()
            }
        }
    },
        verticalArrangement = Arrangement.spacedBy(if (administration || siteDetails || serviceDetails) 0.dp else 12.dp)) {
    if (selectedId == null) ServerListPanel {
        FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            ServerListButton("Добавить сервер") { requestedMirror = null; edit = "" }
            ServerListButton("Импорт приглашения", primary = true, enabled = canEditProfiles, click = onImportInvitation)
        }
        if (cards.isEmpty()) {
            Spacer(Modifier.height(12.dp))
            VpsHint("Нет сохранённых серверов")
        }
        var expandedId by remember(cards.map { it.id }) { mutableStateOf<String?>(null) }
        BackHandler(enabled = expandedId != null) { expandedId = null }
        cards.forEachIndexed { index, card -> key(card.id) {
            val ssh = currentSsh(card.id, null)
            val description = when {
                ssh.connection?.serviceActive == false -> "Служба остановлена"
                ssh.connection != null -> "SSH владельца"
                ssh.checking -> "Проверяем SSH…"
                card.id in model.directAdministration -> "Администратор"
                card.ssh.isNotEmpty() -> "SSH владельца"
                card.grants.isNotEmpty() -> "Администратор"
                else -> "Нет подключения"
            }
            val expanded = expandedId == card.id
            fun open() {
                expandedId = null
                onSelect(ssh.endpoint?.id ?: card.id)
                onNavigate()
            }
            Column {
                ServerListRow(card.name, card.address, description, divider = index > 0, open = ::open,
                    menu = { expandedId = if (expanded) null else card.id })
                if (expanded) VpsMenu {
                    VpsMenuAction("Открыть управление", click = ::open)
                    VpsMenuAction("Переименовать") { expandedId = null; renaming = card.id }
                    VpsMenuAction(removeLocal, destructive = true, enabled = canEditProfiles && !removingBusy &&
                        opening == null && model.lifecycleJournal.pending(card.id, card.ssh) == null && !model.administrationReadIncomplete(card.identity)) {
                        expandedId = null
                        removing = card.id
                    }
                    VpsMenuAction("Отмена", last = true) { expandedId = null }
                }
            }
        } }
    }
    cards.find { it.id == renaming }?.let { card ->
        var name by remember(card.id) { mutableStateOf(card.name) }
        AlertDialog({ renaming = null }, title = { Text("Переименовать") },
            text = { OutlinedTextField(name, { name = it }, singleLine = true, label = { Text("Название") }) },
            confirmButton = { TextButton(enabled = name.trim().length in 1..80, onClick = {
                val keys = card.ssh.map { it.id } + card.id
                val changes = keys.associate { "name:$it" to name.trim() }
                try {
                    save(rows.map { if (it.id in keys) it.copy(name = name.trim()) else it }, changes)
                    aliases = aliases + changes
                    renaming = null
                } catch (error: IllegalStateException) { model.report(error) }
            }) { Text("Сохранить") } },
            dismissButton = { TextButton({ renaming = null }) { Text("Отмена") } })
    }
    val selected = cards.firstOrNull { card -> card.id == selectedId ||
        card.ssh.any { it.id == selectedId } || card.profiles.any { "profile:${it.id}" == selectedId } }
    LaunchedEffect(selectedId, cards, directoryProfiles) {
        if (selectedId != null && selected == null && directoryProfiles.profiles == saved.profiles) onSelect(null)
    }
    listOfNotNull(selected).forEach { card -> key(card.id) {
        val latestCard by rememberUpdatedState(card)
        DisposableEffect(card.id) {
            val token = Any()
            model.enterAdministration(card.id, token)
            onDispose { model.leaveAdministration(latestCard, token) }
        }
        var endpointId by rememberSaveable { mutableStateOf<String?>(null) }
        val ssh = currentSsh(card.id, endpointId)
        var detached by rememberSaveable(card.id) { mutableStateOf(false) }
        fun isCurrent(route: AdministrationRoute): Boolean {
            if (!mirrorChoice.canConnect) return false
            val snapshot = Snapshot.takeSnapshot()
            val active = try { snapshot.enter { currentSsh(card.id, endpointId) } }
            finally { snapshot.dispose() }
            if (card.ssh.any { SshSessionService.changedHost(context, it.id) != null }) return false
            return when (route) {
                is AdministrationRoute.Ssh -> active.permits(route.connection) &&
                    active.endpoint?.confirmedIdentity == route.identity &&
                    active.endpoint.credentialContext(active.endpoint.pin) == route.endpoint.credentialContext(route.endpoint.pin) &&
                    active.endpoint.adminMirrorId == route.endpoint.adminMirrorId && active.endpoint.credentialRef == route.endpoint.credentialRef
                is AdministrationRoute.Vpn -> !detached &&
                    (active.endpoint?.adminMirrorId == null || card.grants.any { it.id == route.target.profileId && it.pinned }) &&
                    active.permits(null) && MigaVpnService.current === route.service &&
                    model.vpnDirectoryProfiles.value.targets[route.target.profileId] == route.target &&
                    model.vpnDirectoryProfiles.value.profiles.any {
                        it.id == route.target.profileId && route.service.adminTarget(it, route.target.identity) == route.target
                    } &&
                    route.target.profileId in card.grantIds && model.allowsAdministration(route.target.profileId)
                is AdministrationRoute.Direct -> {
                    val snapshot = Snapshot.takeSnapshot()
                    try { snapshot.enter { active.permits(null) && model.directAdministration[card.id] === route } &&
                        model.allowsAdministration(route.target.profileId) }
                    finally { snapshot.dispose() }
                }
            }
        }
        fun routerOwner(binding: RouterAdminBinding, current: AdministrationAccess): String? {
            current.bindingFailure?.let { throw AdministrationError(it) }
            if (!mirrorChoice.canConnect || detached) throw AdministrationError("admin_route_changed")
            val active = currentSsh(card.id, endpointId)
            if (latestCard.ssh.any { SshSessionService.changedHost(context, it.id) != null })
                throw AdministrationError("identity_changed")
            val selectedBinding = current.route?.routerBinding(latestCard)
            if (binding.ssh != null) {
                val endpoint = active.endpoint
                if (active.connection?.identity != null && active.connection.identity != binding.ssh.confirmedIdentity)
                    throw AdministrationError("identity_changed")
                return binding.selectOwner(endpoint?.let { RouterAdminBinding(latestCard.id, ssh = it) },
                    endpoint != null, active.connection != null, selectedBinding)
            }
            val target = checkNotNull(binding.target)
            val directory = model.vpnDirectoryProfiles.value
            val profile = directory.profiles.singleOrNull { it.id == target.profileId }
            if (active.connection != null || active.endpoint?.adminMirrorId != null && profile?.pinned != true)
                throw AdministrationError("admin_route_changed")
            val directRoute = model.directAdministration[card.id]
            if (directRoute != null && (!binding.direct || directRoute.target != target))
                throw AdministrationError("admin_route_changed")
            val live = if (binding.direct) directRoute != null else
                profile != null && MigaVpnService.current?.hasAdministrationTransport(profile, target) == true
            return binding.selectOwner(RouterAdminBinding(latestCard.id, target = directory.targets[target.profileId],
                profile = profile, direct = binding.direct), model.allowsAdministration(target.profileId), live, selectedBinding)
        }
        val row = card.ssh.firstOrNull { it.id == endpointId } ?: ssh.endpoint
        val connection = row?.let { connections[it.id] }
        val direct = model.directAdministration[card.id]?.takeIf { route ->
            card.grants.any { it.id == route.target.profileId }
        }
        val changedHost = card.ssh.firstNotNullOfOrNull { SshSessionService.changedHost(context, it.id) }
        var capabilityRefresh by remember(card.id) { mutableIntStateOf(0) }
        val access = if (changedHost != null) AdministrationAccess(bindingFailure = "identity_changed", reason =
            "Ключ SSH изменился. Автоматический вход заблокирован до сверки отпечатка.")
        else if (detached && ssh.connection == null && !ssh.checking) AdministrationAccess(reason = "Сеанс управления закрыт")
        else key(capabilityRefresh, card.identity) { rememberAdministrationAccess(card, ssh, status, direct, ::isCurrent) }
        val sshConnected = ssh.connection != null
        val sshRequested = card.ssh.firstOrNull { SshSessionService.isRequested(it.id) }
        val sshHasConnection = sshConnected || sshRequested != null
        val migaConnected = direct != null || access.route is AdministrationRoute.Vpn
        val rowOutcome = row?.let { outcomes[it.id] }?.takeUnless {
            it.startsWith("SSH отключён") && sshHasConnection ||
                it.startsWith("SSH подключён") && (connection?.connected != true ||
                    it.contains("Управление доступно") && access.route !is AdministrationRoute.Ssh)
        }
        val displayedOutcome = if (row?.adminMirrorId == null && rowOutcome != null && rowOutcome.startsWith("SSH недоступен · "))
            sshFailureMessage(rowOutcome, card.grants.any { !it.requiresInvitation },
                access.route is AdministrationRoute.Direct || access.route is AdministrationRoute.Vpn)
        else rowOutcome
        fun disconnectSsh() {
            val id = (sshRequested ?: ssh.endpoint)?.id ?: return
            SshSessionService.disconnect(id)
            outcomes.remove(id)
        }
        var directConnecting by remember(card.id) { mutableStateOf(false) }
        var lastGrant by rememberSaveable(card.id) { mutableStateOf<String?>(null) }
        var chooseDirect by remember(card.id) { mutableStateOf(false) }
        fun connectDirect(profile: ServerProfile) {
            if (!mirrorChoice.canConnect) return
            if (currentSsh(card.id, endpointId).let { it.connection != null || it.checking } ||
                card.ssh.any { SshSessionService.isRequested(it.id) } ||
                opening != null || verifying != null || directConnecting || migaConnected) return
            val identity = card.identity ?: return
            lastGrant = profile.id
            chooseDirect = false
            detached = false
            directConnecting = true
            scope.launch {
                try { model.connectHiddenAdministration(profile.id, identity) }
                catch (error: CancellationException) { throw error }
                catch (error: Exception) { model.report(error) }
                finally { directConnecting = false }
            }
        }
        fun useInvitation() {
            if (!mirrorChoice.canConnect) return
            if (card.ssh.any { SshSessionService.changedHost(context, it.id) != null } ||
                direct != null || access.route is AdministrationRoute.Vpn) return
            val available = card.grants.filterNot { it.requiresInvitation }
            val identity = card.identity ?: return
            if (available.any { grant ->
                (row?.adminMirrorId == null || grant.pinned) && MigaVpnService.current?.adminTarget(grant,
                    if (grant.pinned) identity.copy(host = grant.address) else identity) != null
            }) return
            if (available.size == 1) connectDirect(available.single())
            else if (available.size > 1) chooseDirect = true
        }
        val grantOwner = when (val active = access.route) {
            is AdministrationRoute.Direct -> active.target.profileId
            is AdministrationRoute.Vpn -> active.target.profileId
            else -> direct?.target?.profileId ?: lastGrant
        }
        val selectedGrant = card.grants.firstOrNull { it.id == grantOwner } ?: card.grants.firstOrNull()
        val pinnedGrant = selectedGrant?.takeIf { it.pinned }
        var idle by remember(card.id) { mutableStateOf(false) }
        val hiddenGrant = card.grants.firstOrNull { it.id == direct?.target?.profileId && (it.pinned || it.adminMirrorId != null) }
        val occupied = working || directConnecting || opening != null || updating != null || removingBusy ||
            savingCredentials || siteDetails || serviceDetails
        LaunchedEffect(activity, occupied, hiddenGrant, row, sshHasConnection) {
            if (occupied || idle || row?.adminMirrorId == null && hiddenGrant == null) return@LaunchedEffect
            if (!sshHasConnection && hiddenGrant == null) return@LaunchedEffect
            delay(60_000)
            while (!model.releaseMirroredChannels(latestCard)) delay(500)
            idle = true
        }
        LaunchedEffect(activity) {
            if (idle && !detached && changedHost == null) {
                idle = false
                val previous = card.grants.firstOrNull { it.id == lastGrant }
                if (previous != null && row?.adminMirrorId == null) connectDirect(previous)
                else if (row != null) checkService(row)
            }
        }
        var initial by remember(selectedId) { mutableStateOf(true) }
        LaunchedEffect(selectedId, opening) {
            if (!initial || opening != null) return@LaunchedEffect
            initial = false
            if (!mirrorChoice.canConnect) return@LaunchedEffect
            if (!sshHasConnection && changedHost == null && opening == null && verifying == null && !detached) {
                if (row != null && row.pin.isNotBlank() && pinnedGrant == null) {
                    authenticating[row.id] = row
                    checkService(row, if (row.adminMirrorId == null) ::useInvitation else null)
                } else useInvitation()
            }
        }
        if (!editingCredentials) {
        if (chooseDirect) QuickDialog("Выберите приглашение для управления", card.name, { chooseDirect = false }) {
            card.grants.forEach { profile ->
                QuickAction(profile.name + " · " + profile.id.take(8)) { connectDirect(profile) }
            }
        }
        val pendingAction = model.lifecycleJournal.pending(card.id, card.ssh)
        val partial = model.administrationReadIncomplete(card.identity)
        val stopped = access.route == null && (access.stopped || connection?.serviceActive == false)
        val mismatch = row?.identity != null && connection?.identity != null && row.identity != connection.identity
        val recovering = !mismatch && row != null && row.pin.isNotBlank() && row.confirmedIdentity == null &&
            connection?.connected == true && connection.identity != null && changedHost == null
        val updateAvailable = access.legacy && !stopped && connection?.serviceActive == true && connection.supportsBundle &&
            newerService(connection.serviceVersion, kitVersion)
        var confirmBinding by remember(row, connection) { mutableStateOf(false) }
        if (confirmBinding && recovering) {
            AlertDialog({ confirmBinding = false }, title = { Text("Восстановить управление?") },
                text = { Text("${row.name} · ${row.host}\nПодтвердите привязку владельца через SSH. Переустановка не требуется.") },
                confirmButton = { TextButton({
                    confirmBinding = false
                    opening = row.id
                    scope.launch {
                        try {
                            val observed = connection.verifiedIdentity()
                            check(connections[row.id] === connection && observed == connection.identity &&
                                rows.contains(row) && SshSessionService.changedHost(context, row.id) == null)
                            save(rows.map { if (it == row) row.observeIdentity(observed) else it })
                        } catch (cancelled: CancellationException) { throw cancelled }
                        catch (_: Exception) { outcomes[row.id] = "Не удалось подтвердить ключ сервера. Проверьте VPS." }
                        finally { opening = null }
                    }
                }) { Text("Восстановить") } },
                dismissButton = { TextButton({ confirmBinding = false }) { Text("Отмена") } })
        }
        val siteSsh = connection?.takeIf { it.connected && row?.confirmedIdentity == card.identity && it.identity == card.identity &&
            !mismatch && !recovering && !stopped && pendingAction == null && changedHost == null }
        val siteRoute = access.route?.takeIf { !stopped && access.siteTransfer }
        val canShowSite = card.identity != null && (siteSsh != null || siteRoute != null)
        val hasManagementBinding = row != null || card.grants.isNotEmpty()
        fun checkCapabilities() {
            if (opening != null || verifying != null || directConnecting) return
            if (changedHost == null && row != null && pinnedGrant == null && access.route == null && !sshConnected) checkService(row)
            capabilityRefresh++
        }
        if (siteDetails) {
            val identity = card.identity
            if (identity != null && canShowSite) {
                val active by rememberUpdatedState(::isCurrent)
                val site = siteSsh ?: remember(siteRoute, identity) {
                    val route = checkNotNull(siteRoute)
                    SessionSite(context.applicationContext, identity, route) { active(route) }
                }
                key(site, identity) {
                    MirrorPanel(site, identity, card.name + " · " +
                        if (siteSsh != null) "SSH · владелец" else access.description) { siteDetails = false }
                }
            } else {
                BackHandler { siteDetails = false }
                VpsHeader("Сайт загрузок", back = { siteDetails = false }, detail = card.name + " · " + access.description)
                Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(12.dp)) {
                    VpsPanel {
                        VpsTitle("HTTPS и публикации")
                        val active by rememberUpdatedState(::isCurrent)
                        val latest by rememberUpdatedState(access)
                        val statusRoute = access.route?.takeIf { access.siteStatus && !stopped }
                        val controller = remember(card.id) {
                            ProfileAdministration(model.adminOperations, { latest }) { active(it) }
                        }
                        var siteStatus by remember(statusRoute) { mutableStateOf<String?>(null) }
                        LaunchedEffect(statusRoute, capabilityRefresh) {
                            if (statusRoute != null) try {
                                val reply = controller.request("site", "status", route = statusRoute)
                                if (active(statusRoute)) siteStatus = (if (reply.getBoolean("enabled")) "Сайт включён" else "Сайт выключен") +
                                    reply.optString("origin").takeIf { it.isNotBlank() }?.let { " · $it" }.orEmpty()
                            } catch (cancelled: CancellationException) { throw cancelled }
                            catch (failure: Exception) { siteStatus = adminMessage(failure) }
                        }
                        if (statusRoute != null) VpsHint(siteStatus ?: "Проверяем состояние сайта…")
                        else VpsWarning(access.reason.ifBlank { if (stopped) "Запустите службу в разделе «Служба MIGA»."
                            else "Эта команда не поддерживается сервером." })
                        VpsButton(::checkCapabilities, enabled = !access.checking) { Text("Проверить состояние") }
                        VpsButton({}, enabled = false) { Text("Изменить сайт") }
                        VpsHint("Для изменения сайта войдите по SSH владельца.")
                    }
                }
            }
        } else if (administration) {
            ServerAdministrationScreen(card, access, model, saved, ::isCurrent, cards, ::routerOwner, ::checkCapabilities) {
                setAdministration(false)
                model.closeAdministration(card.id)
                onNavigate()
            }
        } else {
        val latest by rememberUpdatedState(access)
        val current by rememberUpdatedState(::isCurrent)
        val controller = remember(card.id) {
            ProfileAdministration(model.adminOperations, { latest }, { latestCard }) { current(it) }
        }
        val vpn = remember(access.route, access.accessV1) { VpsStatus(controller, access.accessV1) }
        val sshPicker: @Composable () -> Unit = {
                if (row != null) key(row.id) {
                    MirrorPicker(saved.sshMirrorOptions(row, directoryProfiles.identities), row.adminMirrorId, administration = true,
                        choosing = mirrorChoice.owner == row.id, onChoosing = { mirrorChoice.set(row.id, it) },
                        enabled = !directConnecting && opening == null && verifying == null && !vpn.busy && !working &&
                            pendingAction == null && !removingBusy && !savingCredentials,
                        error = rowOutcome?.takeIf { row.adminMirrorId != null && it.startsWith("SSH недоступен") },
                        retry = { id -> if (row.adminMirrorId == id) checkService(row) }) { id ->
                        if (row.adminMirrorId != id) {
                            val next = row.copy(adminMirrorId = id)
                            try {
                                next.resolveMirror(saved, directoryProfiles.identities)
                                val shared = if (pinnedGrant != null) emptyList() else card.grants.filter { !it.pinned && it.adminMirrorId != id }
                                working = true
                                scope.launch {
                                    val changed = mutableListOf<ServerProfile>()
                                    try {
                                        for (grant in shared) {
                                            model.saveProfileMirror(grant, id, true)
                                            changed.add(grant)
                                        }
                                        save(rows.map { if (it.id == row.id) next else it })
                                        mirrorChoice.set(row.id, false)
                                        if (pinnedGrant == null || sshHasConnection) {
                                            SshSessionService.disconnect(row.id)
                                            outcomes.remove(row.id)
                                            if (pinnedGrant == null && direct != null)
                                                model.disconnectHiddenAdministration(card.id)
                                            detached = false
                                            checkService(next)
                                        }
                                    } catch (failure: Exception) {
                                        for (previous in changed.asReversed()) runCatching {
                                            model.saveProfileMirror(previous.copy(adminMirrorId = id), previous.adminMirrorId, true)
                                        }
                                        model.report(failure)
                                    } finally { working = false }
                                }
                            } catch (error: IllegalStateException) { model.report(error) }
                        }
                    }
                }
        }
        var serviceAction by remember(row, connection) { mutableStateOf<String?>(null) }
        if (serviceDetails) {
            BackHandler { back() }
            VpsHeader("Служба MIGA", back = ::back, detail = card.name + " · " +
                if (sshConnected) "SSH · владелец" else access.description)
        }
        val body = if (serviceDetails) Modifier.verticalScroll(scroll).padding(12.dp) else Modifier
        Column(Modifier.fillMaxWidth().then(body), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        LaunchedEffect(access.route, serviceDetails) {
            if (access.route != null && !stopped) vpn.refresh()
        }
        val statusLine = when {
            mismatch -> "Ключ сервера изменился. Проверьте VPS."
            recovering -> "Подтвердите привязку владельца для управления через SSH."
            stopped -> "Служба остановлена"
            updateAvailable -> "${access.reason} Доступно обновление до $kitVersion."
            vpn.busy -> "Проверяем состояние…"
            vpn.message.isNotBlank() -> vpn.message
            access.route == null -> if (opening != null || directConnecting || access.checking) "Проверяем возможности VPS…" else access.reason
            else -> vpn.value?.description.orEmpty()
        }
        if (directConnecting || opening != null || vpn.busy) LinearProgressIndicator(Modifier.fillMaxWidth())
        if (serviceDetails) {
            val ownerConfirmed = row?.confirmedIdentity != null && connection?.connected == true &&
                connection.identity == row.confirmedIdentity && changedHost == null
            val serviceActive = if (stopped) false else connection?.serviceActive
            val serviceControls = sshServiceControls(serviceActive, ownerConfirmed,
                pendingAction != null || opening != null || verifying != null)
            val invitationRoute = access.route != null && access.route !is AdministrationRoute.Ssh
            VpsPanel {
                VpsTitle("Состояние службы")
                VpsHint(statusLine.ifBlank { "Проверяем состояние службы…" })
                VpsButton({ if (access.route != null) scope.launch { vpn.refresh() } else checkCapabilities() },
                    enabled = !access.checking && !vpn.busy && opening == null) { Text("Проверить состояние") }
                if (!stopped && access.route != null) VpsHint("Встроенное управление доступно")
                if (invitationRoute && !ownerConfirmed) VpsHint("Для запуска и остановки службы войдите по SSH владельца.")
                if (pendingAction != null) VpsHint("Сначала получите результат предыдущего действия.")
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    serviceControls.forEach { (command, enabled) ->
                        if (command != SshServiceCommand.RESTART || !invitationRoute) {
                            VpsButton({ serviceAction = command.operation }, enabled = enabled,
                                primary = command == SshServiceCommand.START && enabled) {
                                Text(command.title, color = if (command == SshServiceCommand.STOP && enabled)
                                    MaterialTheme.colorScheme.error else LocalContentColor.current)
                            }
                        }
                    }
                    ServerActions(card, access, model, controller, vpn, VpsSection.VPN, ::isCurrent)
                }
            }
            if (!sshConnected) {
                VpsPanel {
                    MaintenanceHeader()
                    if (access.vpnUpdate && !stopped && pendingAction == null) VpnUpdate(card.id, controller) { vpn.refresh() }
                    else VpsButton({}, enabled = false) { Text("Обновить MIGA") }
                    VpsButton({}, enabled = false) { Text("Переустановить с сохранением данных") }
                    VpsHint("Для обслуживания войдите по SSH владельца.")
                }
                ServerActions(card, access, model, controller, vpn, VpsSection.REMOVE, ::isCurrent)
            }
        } else {
            VpsPanel {
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    VpsTitle(card.name, Modifier.weight(1f))
                    VpsHint(card.address)
                }
                VpsHint(when {
                        sshConnected -> "SSH · Ключ проверен" + (connection?.serviceVersion?.let { " · $it" } ?: "") +
                            if (card.grants.isNotEmpty()) " · Есть приглашение" else ""
                        access.route != null -> "MIGA · администратор"
                        else -> "Управление не подключено"
                })
                if (statusLine.isNotBlank() && (access.route != null || sshConnected || changedHost != null || card.grants.isNotEmpty())) {
                    if (changedHost != null || mismatch) VpsWarning(statusLine) else VpsHint(statusLine)
                }
                if (partial) VpsWarning("Ответ неполный. Удаление и импорт временно недоступны. Повторите чтение во вкладке «Приглашения» или «Порты».")
                vpn.counters?.let {
                    VpsHint("Свои (MIGA и AmneziaWG) · " + it.metric("own") + "   Транзит · " + it.metric("transit"))
                    VpsHint("Всего · " + it.metric("total") + " из " + it.metric("max_sessions"))
                }
                if (pinnedGrant != null) {
                    VpsHint("Через зеркало · " + pinnedGrant.address)
                    if (!migaConnected && !sshConnected && !directConnecting && !detached) {
                        VpsWarning("Нет соединения через зеркало.")
                        VpsButton({ connectDirect(pinnedGrant) }) { Text("Повторить") }
                    }
                }
                if (row == null && pinnedGrant == null) card.grants.filterNot { it.pinned }.forEach { profile -> key(profile.id) {
                    var failure by remember { mutableStateOf<String?>(null) }
                    fun reconnect(id: String?) {
                        if (!mirrorChoice.canChoose(profile.id) || directConnecting || working) return
                        working = true
                        failure = null
                        scope.launch {
                            try {
                                if (profile.adminMirrorId != id) model.saveProfileMirror(profile, id, true)
                                mirrorChoice.set(profile.id, false)
                                detached = false
                                model.connectHiddenAdministration(profile.id, checkNotNull(card.identity))
                            } catch (cancelled: CancellationException) { throw cancelled }
                            catch (error: Exception) { failure = error.message ?: "Не удалось подключиться через зеркало." }
                            finally { working = false }
                        }
                    }
                    if (card.grants.size > 1) VpsHint(profile.name)
                    MirrorPicker(saved.vpnMirrorOptions(profile.id, profile.address, true, directoryProfiles.identities),
                        profile.adminMirrorId, administration = true, choosing = mirrorChoice.owner == profile.id,
                        onChoosing = { mirrorChoice.set(profile.id, it) },
                        enabled = mirrorChoice.canChoose(profile.id) && !working && !directConnecting && !vpn.busy && pendingAction == null,
                        error = failure, retry = ::reconnect, onChange = ::reconnect)
                } }
                if (pinnedGrant == null) sshPicker()
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        if (changedHost == null && !sshHasConnection && card.grants.isNotEmpty()) {
                            if (migaConnected) VpsButton({
                                detached = true
                                model.disconnectHiddenAdministration(card.id)
                            }) { Text("Отключить MIGA") }
                            else VpsButton({
                                detached = false
                                useInvitation()
                            }, enabled = mirrorChoice.canConnect && !directConnecting && opening == null && verifying == null) { Text("Подключиться по MIGA") }
                        }
                        if (access.route != null) VpsButton({ scope.launch { vpn.refresh() } },
                            enabled = mirrorChoice.canConnect && !vpn.busy && opening == null && !directConnecting) { Text("Проверить состояние") }
                        VpsButton({ removing = card.id }, enabled = canEditProfiles && !directConnecting &&
                            opening == null && verifying == null && pendingAction == null && !removingBusy && !partial) {
                            Text(removeLocal, color = MaterialTheme.colorScheme.error)
                        }
                }
            }
            VpsPanel {
                VpsItem("Приглашения и настройки", "Приглашения, Сеансы, Проверка, Настройки, Порты", "☷",
                    enabled = hasManagementBinding && access.role != "Пользователь") {
                    setAdministration(true)
                    onNavigate()
                }
                VpsItem("Служба MIGA", "Состояние, запуск и обслуживание", "↻", green = true,
                    enabled = hasManagementBinding && (row != null || access.role != "Пользователь") || pendingAction != null) {
                    serviceDetails = true
                    onNavigate()
                }
                VpsItem("Сайт загрузок", when {
                    canShowSite || access.siteStatus && !stopped -> "HTTPS и публикации"
                    stopped -> "Запустите службу в разделе «Служба MIGA»."
                    access.checking -> "Проверяем возможности VPS…"
                    access.route != null || access.legacy -> "Для управления сайтом войдите по SSH владельца."
                    else -> access.reason.ifBlank { "HTTPS и публикации" }
                }, "↗", enabled = canShowSite || access.siteStatus && !stopped) { siteDetails = true }
                if (access.route == null && row != null && pendingAction == null) {
                    when {
                        recovering -> VpsButton({ confirmBinding = true }, primary = true) { Text("Восстановить управление") }
                        mismatch || connection?.status?.contains("Недостаточно прав") == true ->
                            VpsButton({ edit = row.id }) { Text("Изменить реквизиты SSH") }
                        stopped || updateAvailable -> VpsHint("Откройте «Служба MIGA» для обслуживания.")
                        else -> VpsButton(::checkCapabilities, enabled = mirrorChoice.canConnect && opening == null && verifying == null && !access.checking,
                            primary = true) { Text("Повторить") }
                    }
                }
                if (pendingAction != null) VpsHint("Действие ещё не подтверждено. Откройте «Служба MIGA» → «Получить результат».")
                if (access.route == null && !sshConnected) {
                    VpsTitle("Доступ к управлению")
                    if (card.grants.isEmpty()) VpsButton(onImportInvitation, enabled = canEditProfiles,
                        modifier = Modifier.fillMaxWidth(), primary = true) { Text("Импорт приглашения") }
                    else VpsHint("Подключитесь по MIGA выше.")
                }
            }
        }
        val identity = card.identity
        val device = identity?.let { id ->
            directoryProfiles.deviceAccess(id, card.ssh.any { it.confirmedIdentity == id })
        }
        val pending = remember(identity, revision) { identity?.let(model::pendingDevice) }
        LaunchedEffect(device, pending, working) {
            if (!working && device?.connected == true && pending != null) {
                try { model.finishDevice(identity); revision++ }
                catch (ex: CancellationException) { throw ex }
                catch (ex: Exception) { model.report(ex) }
            }
        }
        val route = access.route
        val ready = route != null && vpn.value != null && !vpn.busy && !stopped && !mismatch && pendingAction == null &&
            (route !is AdministrationRoute.Ssh || route.connection.ready)
        var expanded by rememberSaveable(card.id) { mutableStateOf(false) }
        var addingDevice by remember(card.id, device, route) { mutableStateOf(false) }
        var removingGrant by remember(card.id, device) { mutableStateOf(false) }
        val enabled = mirrorChoice.canConnect && !working && !directConnecting && opening == null && verifying == null && !removingBusy
        if (addingDevice && device != null && route != null && device.canAdd(ready)) {
            var grant by remember { mutableStateOf(device.grants.singleOrNull()) }
            var destination by remember { mutableStateOf(device.destinations.singleOrNull().takeUnless { device.conflict }) }
            val options = saved.vpnMirrorOptions(destination?.id ?: grant?.id, card.address,
                identities = directoryProfiles.identities, key = card.identity?.publicKey)
            val suggested = when (route) {
                is AdministrationRoute.Ssh -> route.endpoint.adminMirrorId?.takeIf { id -> options.any { it.id == id } }
                else -> grant?.adminMirrorId?.takeIf { id -> options.any { it.id == id } }
            }
            var deviceMirror by rememberSaveable(destination?.id, grant?.id) {
                mutableStateOf(destination?.vpnMirrorId ?: suggested)
            }
            QuickDialog("Подключить это устройство?", card.name, { addingDevice = false }) {
                Text("Добавить сервер в «Мои серверы»? VPN не включится автоматически.")
                if (device.grants.size > 1) {
                    Text("Выберите приглашение")
                    device.grants.forEach { item ->
                        QuickAction((if (grant == item) "✓ " else "") + item.name + " · " + item.id.take(8)) { grant = item }
                    }
                }
                if (device.conflict && device.destinations.isNotEmpty()) {
                    Text("В какую запись добавить доступ?")
                    device.destinations.forEach { item ->
                        QuickAction((if (destination == item) "✓ " else "") + item.name + " · " + item.id.take(8)) { destination = item }
                    }
                } else if (device.conflict) Text("Существующее подключение отличается. Будет создана отдельная запись.")
                else destination?.let { Text("Добавим доступ в «${it.name}». Имя и правила сохранятся.") }
                MirrorPicker(options, deviceMirror, enabled = enabled) { deviceMirror = it }
                QuickAction(if (device.conflict && device.destinations.isEmpty()) "Добавить отдельно" else "Добавить",
                    enabled && (deviceMirror == null || options.any { it.id == deviceMirror }) &&
                        (grant != null || device.grants.isEmpty()) &&
                        (destination != null || device.destinations.isEmpty())) {
                    if (!working && addingDevice) {
                        addingDevice = false
                        working = true
                        scope.launch {
                            try {
                                model.addDevice(card, device, grant, destination, route, deviceMirror) { isCurrent(route) }
                                message = "Доступ добавлен в «Мои серверы»."
                            } catch (ex: CancellationException) { throw ex }
                            catch (ex: Exception) { message = ex.message ?: "Не удалось подтвердить доступ. Повторите проверку." }
                            finally { working = false; revision++ }
                        }
                    }
                }
                QuickAction("Отмена") { addingDevice = false }
            }
        }
        if (removingGrant && device?.canRemove == true) {
            QuickDialog("Удалить приглашение?", card.name, { removingGrant = false }) {
                Text("Приглашение исчезнет только из администрирования на этом устройстве. SSH, доступ в «Моих серверах» и приглашение на VPS сохранятся.")
                device.grants.forEach { item ->
                    QuickAction(if (device.grants.size == 1) "Удалить" else "Удалить · ${item.name} · ${item.id.take(8)}",
                        enabled, destructive = true) {
                        if (!working && removingGrant) {
                            removingGrant = false
                            working = true
                            scope.launch {
                                try {
                                    model.removeAdministrationInvitations(listOf(item)) {
                                        rows.any { it in card.ssh && it.confirmedIdentity == identity }
                                    }
                                    message = "Приглашение удалено из администрирования."
                                } catch (ex: CancellationException) { throw ex }
                                catch (ex: Exception) { model.report(ex) }
                                finally { working = false }
                            }
                        }
                    }
                }
                QuickAction("Отмена") { removingGrant = false }
            }
        }
        val localActions: @Composable () -> Unit = {
            VpsPanel {
                VpsTitle((if (expanded) "▾ " else "▸ ") + "Дополнительные действия",
                    Modifier.fillMaxWidth().clickable { expanded = !expanded }.padding(vertical = 12.dp))
                if (expanded) {
                    if (device?.unknown == true) VpsWarning("Не удалось проверить сохранённый доступ. Повторите проверку.")
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        if (device?.canAdd(ready) == true) VpsButton({ addingDevice = true }, enabled = enabled) {
                            Text(if (pending == null || device.grants.isNotEmpty()) "Подключить это устройство" else "Продолжить добавление")
                        }
                        if (device?.canRemove == true) VpsButton({ removingGrant = true }, enabled = enabled && !partial) {
                            Text("Удалить приглашение", color = MaterialTheme.colorScheme.error)
                        }
                        PortUpdateImport(model, local = true, card = card, locked = partial || pendingAction != null)
                        VpsButton({ renaming = card.id }) { Text("Переименовать") }
                        card.grants.forEach { profile ->
                            VpsButton({ onReplaceInvitation(profile.id) }, enabled = canEditProfiles) {
                                Text("Заменить приглашение администратора" +
                                    if (card.grants.size == 1) "" else " · ${profile.name} · ${profile.id.take(8)}")
                            }
                        }
                    }
                    if (card.grants.isNotEmpty()) VpsHint("При замене приглашения администратора VPN и маршруты сохранятся.")
                }
            }
        }
        if (row == null) {
            if (!serviceDetails) {
                VpsPanel {
                    VpsTitle("SSH владельца")
                    VpsHint(card.address)
                    val enabled = mirrorChoice.canConnect && opening == null && verifying == null && !directConnecting && !working
                    fun beginLogin(form: InvitationSshForm) {
                        if (!mirrorChoice.canConnect) return
                        loginGrantId = when (route) {
                            is AdministrationRoute.Direct -> route.target.profileId
                            is AdministrationRoute.Vpn -> route.target.profileId
                            else -> selectedGrant?.id
                        }
                        invitationLogin = form
                    }
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        VpsButton({ beginLogin(InvitationSshForm.CONNECT) }, enabled = enabled) { Text("Подключиться по SSH") }
                        VpsButton({ beginLogin(InvitationSshForm.EDIT) }, enabled = enabled) { Text("Реквизиты SSH") }
                    }
                    VpsHint("Для управления по приглашению вводить пароль SSH не нужно.")
                }
                localActions()
            }
        } else {
        var install by rememberSaveable { mutableStateOf(false) }
        var removalPlan by remember { mutableStateOf<JSONObject?>(null) }
        val lifecycleJournal = model.lifecycleJournal
        val pendingLifecycle = lifecycleJournal.pending(card.id, card.ssh)
        val clean = connection?.connected == true && connection.status.contains("Есть права на установку")
        val lifecycleIdentity = row.confirmedIdentity?.takeIf {
            connection?.connected == true && connection.identity == it && changedHost == null
        }
        suspend fun finishLifecycle(target: Vps, session: VpsAccess.Connection, attempt: VpsLifecycleAttempt,
                                    result: VpsLifecycleResult) {
            val receipt = result.receipt
            if (!receipt.terminal || lifecycleJournal.atEndpoint(attempt.endpointId) != attempt) {
                outcomes[target.id] = if (receipt == VpsLifecycleReceipt.BUSY) "Действие ещё выполняется. Проверьте исход позднее."
                    else "Исход действия не подтверждён. Повтор заблокирован."
                return
            }
            var refreshed = session.refreshService()
            if (receipt == VpsLifecycleReceipt.SUCCEEDED && attempt.action in setOf("update", "start", "restart")) {
                for (retry in 1..4) {
                    if (refreshed.serviceActive == true && refreshed.ready) break
                    delay(1000)
                    refreshed = session.refreshService()
                }
            }
            connections[target.id] = refreshed
            val cleared = receipt == VpsLifecycleReceipt.SUCCEEDED && attempt.action == "remove-full"
            var confirmed = attempt
            if (receipt == VpsLifecycleReceipt.SUCCEEDED && attempt.action == "install") {
                try {
                    confirmed = lifecycleJournal.confirmInstallation(attempt, result, refreshed.identity)
                    showServiceStatus(target.copy(identity = confirmed.installedIdentity, verified = true), refreshed)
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
                    "update" -> if (refreshed.ready) "Служба обновлена"
                        else "Обновление завершено. Служба ещё не ответила. Повторите проверку."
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
            if (!mirrorChoice.canConnect) return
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
        displayedOutcome?.takeUnless { it == connection?.status ||
            !serviceDetails && row.adminMirrorId != null && it.startsWith("SSH недоступен") }
            ?.let { Text(it, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        if (serviceDetails) {
            if (sshConnected || pendingLifecycle != null) VpsPanel {
                if (pendingLifecycle != null) {
                    val origin = card.ssh.firstOrNull(pendingLifecycle::canRecover)
                    VariantRow("Получить результат", "№ ${pendingLifecycle.id} · повтор заблокирован до подтверждения",
                        enabled = origin != null && opening == null && verifying == null) { recoverLifecycle(pendingLifecycle) }
                    if (origin != null && origin.id != row.id) outcomes[origin.id]?.let { Text(it, Modifier.padding(12.dp)) }
                }
                val canControl = lifecycleIdentity != null && pendingLifecycle == null && opening == null && verifying == null
                if (clean && kitAvailable && pendingLifecycle == null) {
                    VpsButton({ install = true }, enabled = opening == null, primary = true) { Text("Установить MIGA") }
                } else if (!stopped) {
                    MaintenanceHeader()
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        VpsButton({ serviceAction = "update" }, enabled = canControl && kitAvailable) { Text("Обновить MIGA") }
                        VpsButton({ serviceAction = "reinstall" }, enabled = canControl && kitAvailable) {
                            Text("Переустановить с сохранением данных")
                        }
                    }
                    VpsHint("Выходной интерфейс · " + (connection?.outgoing?.ifBlank { null } ?: "Автоматически"))
                }
                if (lifecycleIdentity != null && pendingLifecycle == null) {
                    VariantRow("Полностью удалить MIGA с VPS", destructive = true,
                        enabled = opening == null && verifying == null && !partial, onClick = ::prepareRemoval)
                }
            }
        } else {
            VpsPanel {
                    VpsTitle("SSH владельца")
                    if (pinnedGrant != null) sshPicker()
                    VpsHint("${row.user}@${row.host}:${row.port} · " + if (connection?.connected == true) "ключ проверен" else "нет сеанса")
                    if (card.ssh.size > 1) card.ssh.forEach { endpoint ->
                        VariantRow(endpoint.name, "${endpoint.user}@${endpoint.host}:${endpoint.port}",
                            enabled = mirrorChoice.canConnect && endpoint != row && opening == null && verifying == null) { endpointId = endpoint.id }
                    }
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        if (sshHasConnection) VpsButton({
                            disconnectSsh()
                            detached = false
                            useInvitation()
                        }, enabled = opening == null) { Text("Отключить SSH") }
                        else VpsButton({ if (mirrorChoice.canConnect) { replacePassword = false; verifying = row } },
                            enabled = mirrorChoice.canConnect && opening == null && verifying == null && !directConnecting) {
                            Text(if (changedHost != null) "Сверить отпечаток" else "Подключиться по SSH")
                        }
                        VpsButton({ edit = row.id }, enabled = opening == null && verifying == null &&
                            pendingLifecycle == null && !ssh.checking) { Text("Реквизиты SSH") }
                    }
                    VpsHint(if (sshConnected) "Доступны установка и аварийное восстановление."
                        else "Для управления по приглашению вводить пароль SSH не нужно.")
            }
            localActions()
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
                title = { Text(if (action == "stop") "Остановить службу MIGA на сервере „${card.name}“?"
                    else if (reviewed) "Окончательно удалить MIGA с ${card.name}?" else "$title · ${card.name}") },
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
                        Text("Подключения временно прервутся. Настройки, ключи, клиенты и приглашения сохранятся.")
                    } else if (action == "stop") Text("Все VPN-сеансы прервутся. Управление по приглашению станет недоступно. Чтобы снова запустить службу, потребуется вход по SSH.")
                    else if (action != "start") Text("Действующие VPN-сеансы будут прерваны.")
                },
                confirmButton = { TextButton(enabled = pendingLifecycle == null && opening == null &&
                    lifecycleIdentity != null && (action != "remove-full" || consent && !partial), onClick = {
                    if (action == "remove-full" && !reviewed) {
                        reviewed = true
                        return@TextButton
                    }
                    val session = connection ?: return@TextButton
                    val expected = lifecycleIdentity ?: return@TextButton
                    if (opening != null || connections[row.id] !== session || !current(AdministrationRoute.Ssh(row, session, expected)) ||
                        action == "remove-full" && model.administrationReadIncomplete(card.identity)) return@TextButton
                    opening = row.id
                    if (action == "update") updating = row.id
                    serviceAction = null
                    scope.launch {
                        try {
                            var updateFrom: String? = null
                            if (action == "remove-full") {
                                val current = session.lifecycle(context, expected, "preview-full")
                                check(validFullRemovalPlan(current) && current.getString("token") == plan?.getString("token") &&
                                    current.optString("site") == plan?.optString("site")) {
                                    "План изменился. Откройте полное удаление заново и проверьте состав."
                                }
                            } else {
                                val state = session.lifecycle(context, expected, "inspect")
                                check(state.optString("status") == "installed") { lifecycleMessage(state) }
                                if (action == "update") {
                                    updateFrom = state.optString("version")
                                    check(newerService(updateFrom, kitVersion)) {
                                        "Более новая версия службы недоступна. Повторите проверку."
                                    }
                                }
                                if (action == "update" && !serviceDetails) {
                                    val caps = session.admin(expected, UUID.randomUUID(),
                                        JSONObject().put("operation", "capabilities")) {
                                        isCurrent(AdministrationRoute.Ssh(row, session, expected))
                                    }
                                    check(state.optBoolean("active") && legacyCapabilities(caps)) {
                                        "Состояние службы изменилось. Повторите проверку."
                                    }
                                }
                            }
                            check(current(AdministrationRoute.Ssh(row, session, expected))) { "Условия изменились. Подтвердите действие заново." }
                            val attempt = lifecycleJournal.begin(card.id, row, action)
                            val reply = when (action) {
                                "remove-full" -> session.lifecycle(context, expected, "remove-full", checkNotNull(plan).getString("token"), attempt.id)
                                "update", "reinstall" -> session.installVpn(context, expected.host, update = expected, id = attempt.id, updateFrom = updateFrom)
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
                            updating = null
                            opening = null
                        }
                    }
                }) { Text(if (action == "stop") "Остановить службу" else if (action == "remove-full" && !reviewed) "Продолжить" else "Подтвердить") } },
                dismissButton = { TextButton({ serviceAction = null }, modifier = safeDialogFocus(), enabled = opening == null) { Text("Отмена") } })
        }
        }
        }
        }
    } } }
    if (message.isNotEmpty() && !editingCredentials && !siteDetails) Text(message)
    if (selected != null) invitationLogin?.let { form ->
        val draft = remember(selected.id, form, loginGrantId) { selected.newOwnerLogin(loginGrantId) }
        SshLogin(draft, false, model, passwords, saved, adding = true, dismiss = { invitationLogin = null },
            invitation = form, separateMirror = (selected.grants.firstOrNull { it.id == loginGrantId } ?: selected.grants.firstOrNull())?.pinned == true, saving = { savingCredentials = it }, validate = { candidate, identity ->
                check(selected.identity == draft.identity) { "Сервер изменился" }
                selected.validateOwnerLogin(candidate, identity, rows)
            }) { row, session, pin, change ->
            val endpoint = rows.withNewSshEndpoint(row, session.identity, pin).last()
            rows = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                credentialsStore.replace(null, endpoint, change, clearHostWarning = true)
            }
            outcomes[row.id] = session.status
            onSelect(row.id)
        }
    }
    verifying?.let { row ->
        val adding = row.id == pendingAddition
        SshLogin(row, replacePassword, model, passwords, saved, adding, dismiss = {
            verifying = null
            pendingAddition = null
        }) { candidate, session, pin, change ->
            val endpoint = if (adding) rows.withNewSshEndpoint(candidate, session.identity, pin).last()
                else row.observeIdentity(session.identity?.takeIf { row.confirmedIdentity == it }, pin)
            rows = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                credentialsStore.replace(row.takeUnless { adding }, endpoint, change, clearHostWarning = true)
            }
            outcomes[row.id] = session.status
            if (adding) onSelect(row.id)
        }
    }
    cards.firstOrNull { it.id == removing }?.let { card ->
        val endpoints = card.ssh.associate { it.id to "SSH · ${it.user}@${it.host}:${it.port}" +
            if (it.credentialRef?.let(passwords::exists) == true) " и сохранённый пароль" else "" }
        val grants = card.grants.associate { it.id to "Приглашение администратора · ${it.name} · ${it.id.take(8)}" +
            if (saved.administrationOnly(it)) "" else " (только управление)" }
        var chosenSsh by remember(card) { mutableStateOf(endpoints.keys.toSet()) }
        var chosenGrants by remember(card) { mutableStateOf(grants.keys.toSet()) }
        AlertDialog(onDismissRequest = { if (!removingBusy) removing = null }, title = { Text(removeLocal) },
            text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                Text("${card.name} · ${card.address}")
                Text("Удалить с этого устройства")
                endpoints.forEach { (id, label) ->
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Checkbox(id in chosenSsh, { checked -> chosenSsh = if (checked) chosenSsh + id else chosenSsh - id }, enabled = !removingBusy)
                        Text(label)
                    }
                }
                grants.forEach { (id, label) ->
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Checkbox(id in chosenGrants, { checked -> chosenGrants = if (checked) chosenGrants + id else chosenGrants - id }, enabled = !removingBusy)
                        Text(label)
                    }
                }
                Text("VPN-профили и маршруты сохранятся. Служба на VPS и доступ других устройств не изменятся.")
            } },
            confirmButton = { TextButton({
                if (model.administrationReadIncomplete(card.identity)) return@TextButton
                removingBusy = true
                scope.launch {
                    try {
                        val selectedGrants = card.grants.filter { it.id in chosenGrants }
                        model.removeAdministrationInvitations(selectedGrants)
                        val selectedSsh = card.ssh.filter { it.id in chosenSsh }
                        if (selectedSsh.isNotEmpty()) rows = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                            credentialsStore.remove(selectedSsh)
                        }
                        selectedSsh.forEach { endpoint ->
                            SshSessionService.clearChangedHost(endpoint.id)
                            SshSessionService.disconnect(endpoint.id)
                            outcomes.remove(endpoint.id)
                        }
                        if (model.directAdministration[card.id]?.target?.profileId in chosenGrants)
                            model.disconnectHiddenAdministration(card.id)
                        model.closeAdministration(card.id)
                        onSelect(null)
                    } catch (ex: CancellationException) { throw ex }
                    catch (ex: Exception) { model.report(ex) }
                    finally {
                        removingBusy = false
                        removing = null
                    }
                }
            }, enabled = (chosenSsh.isNotEmpty() || chosenGrants.isNotEmpty()) && canEditProfiles && !removingBusy &&
                model.lifecycleJournal.pending(card.id, card.ssh) == null && !model.administrationReadIncomplete(card.identity)) { Text("Удалить") } },
            dismissButton = { TextButton({ removing = null }, enabled = !removingBusy) { Text("Отмена") } })
    }
    edit?.let { id -> key(id) {
        val row = rows.find { it.id == id }
        if (row != null) {
            CredentialsScreen(row, passwords, { edit = null }, { savingCredentials = it }, validate = { updated ->
                check(rows.none { it.id != row.id && it.uri() == updated.uri() }) { "Такое подключение уже есть" }
                check(model.lifecycleJournal.atEndpoint(row.id) == null) { "Сначала проверьте исход действия со службой" }
            }) { updated, change ->
                rows = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                    credentialsStore.replace(row, updated, change)
                }
                if (row.user != updated.user) SshSessionService.disconnect(row.id)
                else SshSessionService.forgetReconnect(row.id)
                outcomes[row.id] = if (row.user != updated.user) "Логин изменён. Подключитесь по SSH заново." else "Реквизиты SSH сохранены"
                edit = null
            }
        } else if (id.isEmpty()) {
            var name by rememberSaveable { mutableStateOf(selected?.name.orEmpty()) }
            var host by rememberSaveable { mutableStateOf(selected?.address.orEmpty()) }
            var port by rememberSaveable { mutableStateOf(vpsPortDraft(null)) }
            var user by rememberSaveable { mutableStateOf("root") }
            var mirrorId by rememberSaveable { mutableStateOf(requestedMirror) }
            var error by remember { mutableStateOf("") }
            AlertDialog(onDismissRequest = { edit = null }, title = { Text("Сервер владельца") },
                text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                    OutlinedTextField(name, { name = it }, label = { Text("Название") }, singleLine = true)
                    OutlinedTextField(host, { host = it }, label = { Text("Имя хоста или IP") }, singleLine = true)
                    OutlinedTextField(port, { port = it }, label = { Text("Порт SSH") }, singleLine = true)
                    OutlinedTextField(user, { user = it }, label = { Text("Пользователь SSH") }, singleLine = true)
                    MirrorPicker(saved.sshMirrorOptions(Vps("", name, host.trim(), port.toIntOrNull() ?: 22, user), directoryProfiles.identities), mirrorId) {
                        mirrorId = it
                        error = ""
                    }
                    if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
                } }, confirmButton = { TextButton({
                    val n = port.toIntOrNull()
                    if (name.isBlank() || name.length > 80 || host.isBlank() || n == null || n !in 1..65535 ||
                        !user.matches(Regex("[a-zA-Z0-9._-]{1,64}"))) { error = "Проверьте название, адрес, порт и имя пользователя"; return@TextButton }
                    val value = Vps(UUID.randomUUID().toString(), name.trim(), host.trim(), n, user, adminMirrorId = mirrorId)
                    try { value.resolveMirror(saved, directoryProfiles.identities) }
                    catch (failure: SshMirrorFailure) {
                        error = failure.message.orEmpty()
                        return@TextButton
                    }
                    if (runCatching { value.uri().host }.getOrNull() == null) { error = "Проверьте адрес VPS"; return@TextButton }
                    if (rows.any { it.id != value.id && it.uri() == value.uri() }) { error = "Такое подключение уже есть"; return@TextButton }
                    edit = null
                    pendingAddition = value.id
                    replacePassword = false
                    verifying = value
                }) { Text("Добавить") } }, dismissButton = { TextButton({ edit = null }) { Text("Отмена") } })
        }
    } }
    }
}

internal enum class InvitationSshField { SERVER, LOGIN, PORT, MASKED_PASSWORD, KEEP_PASSWORD }

internal enum class InvitationSshForm(val fields: List<InvitationSshField>, val action: String) {
    EDIT(listOf(InvitationSshField.LOGIN, InvitationSshField.MASKED_PASSWORD, InvitationSshField.KEEP_PASSWORD), "Изменить"),
    CONNECT(listOf(InvitationSshField.SERVER, InvitationSshField.LOGIN, InvitationSshField.PORT,
        InvitationSshField.MASKED_PASSWORD, InvitationSshField.KEEP_PASSWORD), "Подключиться")
}

internal fun AdministrationCard.newOwnerLogin(grantId: String? = null): Vps {
    val selected = grants.singleOrNull { it.id == grantId }
    val choices = grants.map { it.adminMirrorId }.distinct()
    val mirrorId = when {
        selected != null -> selected.adminMirrorId
        choices.size > 1 -> "" // Conflicting invitations require an explicit choice.
        else -> choices.singleOrNull()
    }
    return Vps(UUID.randomUUID().toString(), name, address, 22, "root", identity, verified = false, adminMirrorId = mirrorId)
}

internal fun AdministrationCard.validateOwnerLogin(row: Vps, observed: VpnIdentity?, rows: List<Vps>) {
    check(identity != null && (observed == identity && row.host == address || grants.any { it.pinned } && observed?.publicKey == identity.publicKey && observed.host == row.host)) {
        "Не удалось подтвердить, что это сервер из приглашения. Проверьте порт SSH и права пользователя."
    }
    check(rows.none { it.uri() == row.uri() }) { "Такое подключение уже есть" }
}

internal fun List<Vps>.withNewSshEndpoint(row: Vps, identity: VpnIdentity?, pin: String): List<Vps> {
    require(pin.isNotBlank()) { "Сначала подтвердите отпечаток SSH-хоста" }
    require(none { it.id == row.id || it.uri() == row.uri() }) { "Такое подключение уже есть" }
    return this + row.observeIdentity(identity, pin)
}

internal fun validSshEdit(old: Vps, login: String, password: String, saved: Boolean, keep: Boolean): Boolean =
    login.matches(Regex("[a-zA-Z0-9._-]{1,64}")) && (login != old.user || password.isNotEmpty() || saved != keep) &&
        (!keep || password.isNotEmpty() || saved && login == old.user)

@Composable
private fun CredentialsScreen(row: Vps, passwords: ProtectedFiles, dismiss: () -> Unit, saving: (Boolean) -> Unit,
                              validate: (Vps) -> Unit, apply: suspend (Vps, SshPasswordChange) -> Unit) {
    val saved = remember(row) { row.credentialRef?.let(passwords::exists) == true }
    var login by remember(row) { mutableStateOf(row.user) }
    var password by remember(row) { mutableStateOf("") }
    var keep by remember(row) { mutableStateOf(saved) }
    var error by remember(row) { mutableStateOf("") }
    var busy by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val demo = BuildConfig.APPLICATION_ID == "org.miga.android.qa18"
    VpsPanel {
        VpsInput("Логин SSH", login, !busy) { login = it }
        Column(Modifier.padding(top = 4.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            VpsInput("Пароль SSH", password, !busy, password = true,
                placeholder = if (saved) "••••••••" else if (demo) "DEMO" else "") { password = it }
            VpsHint((if (demo) "Только DEMO. " else "") +
                "Меняются данные на устройстве, пароль на сервере останется прежним.")
        }
        VpsPasswordToggle(keep, !busy) { keep = it }
        if (keep && password.isEmpty() && (!saved || row.user != login)) VpsHint("Введите пароль SSH")
        if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            VpsButton(primary = true, enabled = !busy && validSshEdit(row, login, password, saved, keep), onClick = {
                busy = true
                saving(true)
                scope.launch {
                    try {
                        val updated = row.copy(user = login)
                        validate(updated)
                        kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                            val change = when {
                                !keep -> SshPasswordChange.Forget
                                password.isEmpty() -> SshPasswordChange.Keep
                                else -> SshPasswordChange.Remember(password)
                            }
                            apply(updated, change)
                        }
                    } catch (cancelled: CancellationException) { throw cancelled }
                    catch (failure: SshDirectoryWriteFailed) { error = failure.message.orEmpty() }
                    catch (_: Exception) { error = "Проверьте логин и доступ к защищённому хранилищу устройства." }
                    finally { busy = false; saving(false) }
                }
            }) { Text("Изменить") }
            VpsButton(dismiss, enabled = !busy) { Text("Отмена") }
        }
    }
}

internal fun validFullRemovalPlan(plan: JSONObject) =
    plan.optString("status") == "preview" && plan.optJSONArray("directories") != null &&
        (plan.optJSONArray("files")?.length() ?: 0) > 0 && plan.optString("token").matches(Regex("[0-9a-f]{64}"))

@Composable
private fun SshLogin(initial: Vps, replacePassword: Boolean, model: MigaViewModel, passwords: ProtectedFiles, saved: SavedSettings, adding: Boolean,
                     dismiss: () -> Unit, invitation: InvitationSshForm? = null, separateMirror: Boolean = false, saving: (Boolean) -> Unit = {},
                     validate: (Vps, VpnIdentity?) -> Unit = { _, _ -> },
                     connected: suspend (Vps, VpsAccess.Connection, String, SshPasswordChange) -> Unit) {
    var login by remember(initial) { mutableStateOf(initial.user) }
    var port by remember(initial) { mutableStateOf(initial.port.toString()) }
    val sshPort = port.toIntOrNull()?.takeIf { it in 1..65535 }
    var mirrorId by remember(initial) { mutableStateOf(initial.adminMirrorId) }
    var serverHost by remember(initial) { mutableStateOf(if (separateMirror) "" else initial.host) }
    val row = initial.copy(host = serverHost.trim(), user = login, port = sshPort ?: initial.port, adminMirrorId = mirrorId)
    val directoryProfiles by model.vpnDirectoryProfiles.collectAsState()
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val authenticating = model.authenticatingVps
    val outcomes = model.vpsOutcomes
    val changed = SshSessionService.changedHost(context, row.id)
    var firstFingerprint by remember(row.id, changed) { mutableStateOf(changed) }
    var password by remember(row.id) { mutableStateOf("") }
    var rememberPassword by remember(row.id) { mutableStateOf(replacePassword) }
    var changingPassword by remember(row.id) { mutableStateOf(replacePassword) }
    val hasPassword by produceState<Boolean?>(null, row.credentialRef, row.credentialContext(row.pin)) {
        value = null
        value = kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
            try { row.credentialRef?.let { passwords.read(it, row.credentialContext(row.pin)) } != null }
            catch (_: SecretUnavailable) { false }
        }
    }
    val useStored = hasPassword == true && !changingPassword
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf("") }
    val canSubmit = serverHost.isNotBlank() && !busy && hasPassword != null && (useStored || password.isNotBlank()) &&
        mirrorId != "" &&
        (invitation == null || sshPort != null && login.matches(Regex("[a-zA-Z0-9._-]{1,64}")))
    fun submit() {
        saving(true)
        busy = true
        val connectionPin = firstFingerprint ?: row.pin
        error = ""
        scope.launch {
            val attempt = Any()
            var sshLease: Long? = null
            try {
                val credential = if (useStored) kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                    passwords.read(checkNotNull(row.credentialRef), row.credentialContext(row.pin))
                } else password
                sshLease = SshSessionService.begin(context)
                val app = context.applicationContext
                val mirror = row.readMirror(app)
                val session = VpsAccess.connect(row.host, row.port, row.user, connectionPin, credential, mirror) {
                    authenticating[row.id] = attempt
                    if (!adding) outcomes[row.id] = "SSH подключён · Проверяем права MIGA…"
                }
                try {
                    validate(row, session.identity)
                    val change = when {
                        session.status.contains("Не удалось") -> SshPasswordChange.Keep
                        useStored && row.credentialContext(row.pin) == row.credentialContext(connectionPin) ->
                            SshPasswordChange.Keep
                        rememberPassword || useStored -> SshPasswordChange.Remember(credential)
                        else -> SshPasswordChange.Forget
                    }
                    kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                        connected(row, session, connectionPin, change)
                    }
                } catch (e: Exception) { session.close(); throw e }
                SshSessionService.replace(row.id, session, checkNotNull(sshLease)) {
                    VpsAccess.connect(row.host, row.port, row.user, connectionPin, credential, row.readMirror(app)) {}
                }
                SshSessionService.clearChangedHost(row.id)
                dismiss()
            } catch (e: SshMirrorFailure) {
                error = e.message.orEmpty()
                firstFingerprint = null
            } catch (e: VpsAccess.UnknownHostKey) {
                firstFingerprint = e.fingerprint
            } catch (e: CancellationException) { throw e }
            catch (e: Exception) {
                password = ""
                firstFingerprint = null
                val hostKeyChanged = e is VpsAccess.HostKeyChanged
                if (adding) {
                    error = e.message ?: "Не удалось подключиться по SSH"
                    return@launch
                }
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
                saving(false)
                busy = false
            }
        }
    }
    val mirrorFields: @Composable () -> Unit = {
        if (adding && (separateMirror || invitation == null && (initial.adminMirrorId != null || mirrorId != null || error.isNotEmpty())))
            MirrorPicker(saved.sshMirrorOptions(row, directoryProfiles.identities), mirrorId, enabled = !busy) {
                mirrorId = it
                firstFingerprint = null
                error = ""
            }
    }
    if (invitation != null) {
        VpsPanel {
            invitation.fields.forEach { field ->
                when (field) {
                    InvitationSshField.SERVER -> if (separateMirror) VpsInput("Имя хоста или IP", serverHost, !busy) { serverHost = it; firstFingerprint = null } else VpsHint("${initial.name} · ${initial.host}")
                    InvitationSshField.LOGIN -> VpsInput("Логин SSH", login, !busy) { login = it }
                    InvitationSshField.PORT -> VpsInput("Порт SSH", port, !busy) { port = it }
                    InvitationSshField.MASKED_PASSWORD ->
                        VpsInput("Пароль SSH", password, !busy, password = true) { password = it }
                    InvitationSshField.KEEP_PASSWORD -> VpsPasswordToggle(rememberPassword, !busy) { rememberPassword = it }
                }
            }
            mirrorFields()
            if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                VpsButton(::submit, primary = true, enabled = canSubmit) {
                    Text(if (invitation == InvitationSshForm.CONNECT && error.isNotEmpty()) "Повторить" else invitation.action)
                }
                VpsButton(dismiss, enabled = !busy) { Text("Отмена") }
            }
        }
        firstFingerprint?.let { fingerprint ->
            AlertDialog(
                onDismissRequest = { if (!busy) firstFingerprint = null },
                title = { Text("Проверка отпечатка SSH") },
                text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                    Text("Сверьте отпечаток SSH для ${row.uri().rawAuthority} с владельцем.")
                    Text(fingerprint)
                } },
                confirmButton = {
                    TextButton(onClick = ::submit, enabled = canSubmit) { Text("Доверять и подключиться") }
                },
                dismissButton = {
                    TextButton(onClick = { firstFingerprint = null }, enabled = !busy) { Text("Отмена") }
                })
        }
        return
    }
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
            if (fingerprint == null) mirrorFields()
            if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
        } },
        confirmButton = { TextButton(enabled = canSubmit, onClick = ::submit) { Text(if (firstFingerprint == null) "Подключиться" else "Доверять и подключиться") } },
        dismissButton = { TextButton({ dismiss() }, enabled = !busy) { Text("Отмена") } })
}
