package org.miga.android

import android.app.Application
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import androidx.compose.runtime.mutableStateMapOf
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject

class MigaViewModel(application: Application) : AndroidViewModel(application) {
    private val savedStore = DataStoreSettings(application)
    private val secretStore = KeystoreSecretStore(application)
    private val persistent = SettingsRepository(savedStore, secretStore) {
        VpnState.status.value.phase in setOf(Phase.PREPARING, Phase.STARTING, Phase.RUNNING, Phase.PARTIAL,
            Phase.NO_RESPONSE, Phase.REPLIED, Phase.LEGACY_REPLY, Phase.NETWORK_LOST, Phase.WAITING, Phase.RETRYING, Phase.BUSY, Phase.STOPPING)
    }
    private val editor = SettingsEditor(secretStore)
    private val repository = SettingsRepository(editor, editor) { false }.also { it.installedUids = ::installedUids }
    internal suspend fun installedUids() = withContext(Dispatchers.IO) {
        getApplication<Application>().packageManager.getInstalledApplications(0).associate { it.packageName to it.uid }
    }
    internal val routeDrafts = mutableMapOf<RoutesMode?, RouteDraft>()
    // MIGA-32 §3.4: durable access journal (operationId/credentialRef/state, never secrets).
    private val accessJournal = SharedPreferencesAccessJournal(application.getSharedPreferences("access_operations", 0))
    private val invitationImports = InvitationImportJournal(application)
    private val mutableInvitationRecovery = MutableStateFlow<List<InvitationRecoveryEntry>>(emptyList())
    internal val invitationRecovery = mutableInvitationRecovery.asStateFlow()
    private val invitationImportLock = Mutex()
    private val access = AccessOperations(persistent, accessJournal)
    private val editLock = Mutex()
    private val mutableRouting = MutableStateFlow(RoutingView(StoredSettings(null), null, false))
    internal val routing = mutableRouting.asStateFlow()
    internal fun switchRouting() = change { editor.switchRouting() }
    private val catalogImports = CatalogImports()

    internal val pendingManual = androidx.compose.runtime.mutableStateOf<PendingResolution?>(null)
    private val mutableSettings = MutableStateFlow<SavedSettings?>(null)
    val settings = mutableSettings.asStateFlow()
    internal val committedRoutes = MutableStateFlow(RuleLibrary())
    private val mutableVpnDirectoryProfiles = MutableStateFlow(VpnDirectoryProfiles())
    internal val vpnDirectoryProfiles = mutableVpnDirectoryProfiles.asStateFlow()
    private val mutableDirty = MutableStateFlow(false)
    private val applySession = ApplySessionState()
    internal val applying = applySession.applying
    internal val applyError = applySession.error
    private val _pendingChanges = MutableStateFlow<List<String>>(emptyList())
    internal val pendingChanges = _pendingChanges.asStateFlow()
    internal val update = org.miga.android.update.UpdateCoordinator(application, viewModelScope,
        hasDraft = { mutableSettings.value == null || mutableDirty.value })
    internal val dirty = mutableDirty.asStateFlow()
    private val mutableTheme = MutableStateFlow(ThemeChoice.SYSTEM)
    internal val theme = mutableTheme.asStateFlow()
    private val mutableSplitPrompt = MutableStateFlow(false)
    internal val splitPrompt = mutableSplitPrompt.asStateFlow()
    private val directAvailable get() = DirectSupport.available(getApplication())
    private val mutableMessage = MutableStateFlow("Loading settings")
    val message = mutableMessage.asStateFlow()
    val status = VpnState.status
    val autoRestoreFailure = VpnBootStateStore.failureState(application)
    fun dismissAutoRestoreFailure() { VpnBootStateStore.dismissFailure(getApplication()) }
    internal val startCoordinator = StartCoordinator()
    internal var queuedRequestId: Long? = null
    internal var preparedSettings: SessionSettings? = null
    internal val vpsConnections = SshSessionService.connections
    internal val directAdministration = mutableStateMapOf<String, AdministrationRoute.Direct>()
    internal val authenticatingVps = mutableStateMapOf<String, Any>()
    internal val vpsOutcomes = mutableStateMapOf<String, String>()
    private val directory = VpsDirectoryStore(application)
    private val legacyAdministration = LegacyAdministrationProfiles(directory)
    private var legacyProfiles = emptySet<String>()
    private val adminJournal = application.getSharedPreferences("server_admin_operations", 0)
    private val lifecycleStorage = application.getSharedPreferences("vps_lifecycle_operations", 0)
    internal val lifecycleJournal = VpsLifecycleJournal(lifecycleStorage.all.values.filterIsInstance<String>()
        .map(VpsLifecycleAttempt::decode)) { endpointId, attempt ->
        val edit = lifecycleStorage.edit()
        if (attempt == null) edit.remove(endpointId) else edit.putString(endpointId, attempt.encode())
        check(edit.commit()) { "Не удалось сохранить состояние действия со службой" }
    }
    private val administrationScreens = mutableMapOf<String, AdministrationScreenState>()
    private val incompleteAdministrationReads = mutableStateMapOf<String, Set<String>>()

    internal fun administrationReadIncomplete(identity: VpnIdentity?) =
        identity != null && !incompleteAdministrationReads[identity.publicKey].isNullOrEmpty()

    internal fun markAdministrationRead(identity: VpnIdentity?, section: String, incomplete: Boolean) {
        val key = identity?.publicKey ?: return
        val current = incompleteAdministrationReads[key].orEmpty()
        if (incomplete) incompleteAdministrationReads[key] = current + section
        else if (current.contains(section)) incompleteAdministrationReads[key] = current - section
    }

    internal val adminOperations = AdminOperationIds(read = { key ->
            withContext(Dispatchers.IO) { adminJournal.getString(key, null) }
        }, write = { key, value ->
            withContext(NonCancellable + Dispatchers.IO) {
                val edit = adminJournal.edit()
                if (value == null) edit.remove(key) else edit.putString(key, value)
                check(edit.commit()) { "Не удалось сохранить состояние команды управления" }
            }
        })
    internal fun administrationScreen(cardId: String, target: VpnIdentity? = null, owner: String? = null): AdministrationScreenState {
        val previous = administrationScreens[cardId]
        if (previous != null && previous.target == target && (owner == null || owner == previous.owner)) return previous
        return AdministrationScreenState(target, owner).also {
            it.tab.intValue = previous?.tab?.intValue ?: 0
            administrationScreens[cardId] = it
        }
    }
    private val administrationOwners = mutableMapOf<String, MutableSet<Any>>()

    internal fun enterAdministration(cardId: String, token: Any) {
        administrationOwners.getOrPut(cardId) { mutableSetOf() }.add(token)
    }

    internal fun releaseMirroredChannels(card: AdministrationCard): Boolean {
        val screen = administrationScreens[card.id]
        if (screen?.busy?.value == true || screen?.routerConfig?.value?.busy == true ||
            removalBusy.value || lifecycleJournal.pending(card.id, card.ssh) != null) return false
        val ssh = card.ssh.filter { it.adminMirrorId != null }
        val direct = directAdministration[card.id]?.takeIf { route ->
            card.grants.any { it.id == route.target.profileId && (it.pinned || it.adminMirrorId != null) }
        }
        if (direct?.handlingCommand == true || ssh.any { vpsConnections[it.id]?.handlingCommand == true }) return false
        if (direct != null) disconnectHiddenAdministration(card.id)
        ssh.forEach { SshSessionService.disconnect(it.id) }
        return true
    }

    internal fun leaveAdministration(card: AdministrationCard, token: Any) {
        val owners = administrationOwners[card.id] ?: return
        owners.remove(token)
        if (owners.isNotEmpty()) return
        administrationOwners.remove(card.id)
        viewModelScope.launch {
            // Allow the replacement composition to acquire its lease during rotation.
            kotlinx.coroutines.delay(1000)
            while (card.id !in administrationOwners && !releaseMirroredChannels(card)) kotlinx.coroutines.delay(500)
        }
    }

    internal fun closeAdministration(cardId: String) { administrationScreens.remove(cardId) }

    override fun onCleared() {
        directAdministration.values.toList().forEach { it.transport.close() }
        // B4 review 6: remove the default-network callback registered by the update coordinator
        // (and stop its timer job). Without this the callback retains the coordinator and the
        // Activity/Context after the ViewModel is cleared.
        update.close()
        super.onCleared()
    }

    internal suspend fun connectHiddenAdministration(id: String, identity: VpnIdentity) {
        check(allowsAdministration(id)) { "Профиль управления изменился" }
        val target = checkNotNull(persistent.administrationTarget(id)) { "VPN-профиль изменился" }
        check(target.identity == identity || target.identity.publicKey == identity.publicKey &&
            mutableSettings.value?.profiles?.any { it.id == id && it.pinned } == true) { "VPN-профиль изменился" }
        val profile = persistent.hiddenAdministrationSession(id)
        check(profile.transport != "2.0") { "Для управления сервером через MIGA нужна версия протокола не ниже 2.1." }
        openAdministration(target, profile) { route, reader ->
            val reply = route.request(java.util.UUID.randomUUID(), JSONObject().put("operation", "capabilities")) {
                reader.isActive && allowsAdministration(id) &&
                    mutableSettings.value?.profiles?.any { it.id == id && profile.matchesAdminMirror(it) } == true
            }
            check(reply.optInt("management") == 1) { "Сервер не подтвердил права администратора по этому приглашению" }
            check(persistent.administrationTarget(id) == target && profile.transport == editor.original.protocolLimit.transport &&
                mutableSettings.value?.profiles?.any {
                it.id == id && profile.matchesAdminMirror(it) && allowsAdministration(id)
            } == true && reader.isActive) { "Профиль управления изменился" }
            directAdministration.put(identity.cardId, route)?.transport?.close()
        }
    }

    internal suspend fun withEntryGrant(grant: ServerProfile, identity: VpnIdentity,
        block: suspend (AdministrationRoute, () -> Boolean) -> JSONObject): JSONObject {
        val target = checkNotNull(persistent.administrationTarget(grant.id))
        check(target.identity == identity && allowsAdministration(grant.id))
        val session = persistent.hiddenAdministrationSession(grant.id)
        var result: JSONObject? = null
        openAdministration(target, session) { route, reader ->
            try {
                result = block(route) { reader.isActive && allowsAdministration(grant.id) &&
                    mutableSettings.value?.profiles?.any { it == grant } == true }
            } finally { route.transport.close() }
        }
        return checkNotNull(result)
    }

    private suspend fun openAdministration(target: VpnAdminTarget, profile: ServerSession,
                                          connected: suspend (AdministrationRoute.Direct, kotlinx.coroutines.Job) -> Unit) {
        val identity = target.identity
        val context = getApplication<Application>()
        val manager = checkNotNull(context.getSystemService(ConnectivityManager::class.java))
        fun physical(network: android.net.Network) = manager.getNetworkCapabilities(network)?.let {
            it.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                it.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                !it.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        } == true
        val network = manager.activeNetwork?.takeIf(::physical)
            ?: manager.availableNetworks().firstOrNull(::physical)
            ?: error("Нет доступной сети для подключения к серверу")
        var opening: ProtocolTransport? = null
        try {
            withContext(Dispatchers.IO) {
                opening = protocols.open(context, network, profile, PhysicalPathProbe(context, profile).measure(network), "admin")
            }
        } catch (error: Throwable) {
            opening?.close()
            throw error
        }
        val transport = checkNotNull(opening)
        val route = AdministrationRoute.Direct(target, transport)
        val readState = AdministrationReaderState()
        val reader = viewModelScope.launch(Dispatchers.IO) {
            try {
                readState.read {
                    while (isActive) {
                        val datagram = transport.receive() ?: break
                        if (datagram.sourceIp == profile.serverIp && datagram.sourcePort == transport.port)
                            transport.decode(datagram.bytes, datagram.sourcePort)
                    }
                }
            } finally {
                transport.close()
                withContext(NonCancellable + Dispatchers.Main.immediate) {
                    directAdministration.keys.firstOrNull { directAdministration[it] === route }?.let { key ->
                        directAdministration.remove(key)
                        readState.refusal?.let(::report)
                    }
                }
            }
        }
        try {
            currentCoroutineContext().ensureActive()
            check(withTimeoutOrNull(if (profile.outer == null) 12_000L else 30_000L) {
                while (!transport.sessionReady()) {
                    readState.requireActive(reader.isActive)
                    delay(100)
                }
                true
            } == true) { "Сервер не ответил на подключение MIGA" }
            readState.requireActive(reader.isActive)
            connected(route, reader)
        } catch (error: Throwable) {
            reader.cancel()
            transport.close()
            throw error
        }
    }

    internal fun disconnectHiddenAdministration(cardId: String) {
        directAdministration.remove(cardId)?.transport?.close()
    }

    init {
        if (BuildConfig.APPLICATION_ID == org.miga.android.update.UpdateDefaults.PACKAGE_NAME) update.startAutomaticChecks()
        viewModelScope.launch(Dispatchers.IO) {
            SshDirectoryCredentials(directory, ProtectedFiles(application, "vps-ssh", "miga_vps_ssh_v1")).recover()
        }
        viewModelScope.launch {
            try {
                editLock.withLock {
                    // Close access operations interrupted by process death before showing state.
                    try { access.recover() }
                    catch (cancelled: CancellationException) { throw cancelled }
                    catch (_: Exception) { }
                    loadInitialVpnSettings(savedStore, editor, legacyAdministration) { stored, settings, originalProfiles ->
                        legacyProfiles = originalProfiles
                        mutableTheme.value = stored.theme
                        publish(settings)
                        mutableMessage.value = if (stored.unavailable) LISTS_UNAVAILABLE_NOTICE else ""
                    }
                }
            } catch (ex: CancellationException) {
                throw ex
            } catch (ex: Exception) {
                mutableMessage.value = safeMessage(ex)
            }
        }
    }

    private fun safeMessage(ex: Exception): String = when (ex) {
        is org.json.JSONException -> "Server configuration is invalid"
        is SettingsCorrupt, is SecretUnavailable, is IllegalArgumentException, is IllegalStateException ->
            ex.message ?: "Operation failed"
        else -> "Settings could not be saved or loaded (${ex.javaClass.simpleName})"
    }

    fun importInvitation(id: String?, name: String, value: String, onSuccess: () -> Unit, onFailure: (String) -> Unit) {
        // MIGA-32 D1: a confirmed invitation is durable access first; only a real network
        // difference stays in the draft.
        change(onSuccess, onFailure, offerSplit = false) {
            access.importInvitation(editor, id, name, value)
        }
    }

    internal suspend fun saveProfileMirror(profile: ServerProfile, mirrorId: String?, administration: Boolean) =
        editLock.withLock {
            check(!applySession.isApplying) { "Дождитесь завершения применения." }
            val draft = editor.read().decode()
            check(profile in draft.profiles) { "Профиль изменился. Откройте его заново." }
            val original = editor.original.profiles.single { it.id == profile.id }
            check(original.secretRef == profile.secretRef) { "Сначала завершите замену приглашения." }
            withContext(Dispatchers.IO) {
                draft.requireMirrorAssignment(mirrorId, profile.id, profile.address, administration,
                    vpnDirectoryProfiles.value.identities, ssh = legacyAdministration::sshMirrorUsers)
            }
            val next = draft.withMirror(profile.id, mirrorId, administration)
            withContext(NonCancellable) {
                val committed = persistent.saveMirror(original, mirrorId, administration)
                editor.applyAccessCommit(committed, next)
                publish(next)
            }
        }

    fun renameProfile(id: String, name: String, address: String, onSuccess: () -> Unit, onFailure: (String) -> Unit) {
        if (applySession.isApplying) {
            onFailure("Дождитесь завершения применения.")
            return
        }
        if (mutableSettings.value == null) {
            onFailure("Настройки ещё не загружены. Повторите сохранение.")
            return
        }
        viewModelScope.launch {
            try {
                editLock.withLock {
                    // A name is metadata. Persist it immediately without disconnecting the
                    // tunnel, then synchronize both editor baselines so Discard keeps it.
                    val updated = persistent.renameProfile(id, name, address)
                    editor.renameSavedProfile(id, updated.profiles.single { it.id == id }.name)
                    publish(editor.read().decode())
                }
                mutableMessage.value = ""
                onSuccess()
            } catch (ex: CancellationException) { throw ex }
            catch (ex: Exception) {
                val reason = safeMessage(ex)
                mutableMessage.value = reason
                onFailure(reason)
            }
        }
    }

    private val pendingDevices = application.getSharedPreferences("pending_device_issuance", 0)
    private val pendingSecrets = KeystoreSecretStore(application)
    private fun key(identity: VpnIdentity) = identity.host + "/" + identity.publicKey
    internal fun pendingDevice(identity: VpnIdentity) = pendingDevices.getString(key(identity), null)

    internal suspend fun portTargets(update: PortUpdate) = repository.portTargets(update)

    internal suspend fun applyPorts(profileId: String, update: PortUpdate) {
        check(!applySession.isApplying) { "Дождитесь завершения применения." }
        editLock.withLock {
            // Ports belong to the credential: the signed update is durable immediately and
            // the editor baseline adopts it; a running tunnel keeps the old applied snapshot.
            val commit = persistent.commitPortAccess(profileId, update, accessJournal)
            publish(editor.updateControlPorts(profileId, commit.settings))
        }
    }

    internal suspend fun applyOnlinePorts(profileId: String, text: String) {
        check(!applySession.isApplying) { "Дождитесь завершения применения." }
        val update = withContext(Dispatchers.IO) { PortUpdate.parse(text) }
        editLock.withLock {
            withContext(NonCancellable + Dispatchers.Main.immediate) {
                val commit = persistent.commitPortAccess(profileId, update, accessJournal)
                if (commit.profile.vpnMirrorId == null) MigaVpnService.current?.updateControlPorts(profileId, commit.session, commit.settings)
                publish(editor.updateControlPorts(profileId, commit.settings))
            }
        }
    }

    internal suspend fun deviceInvitation(identity: VpnIdentity, connection: VpsAccess.Connection?,
                                          destination: String? = null): ServerQr {
        val key = key(identity)
        val previous = pendingDevice(identity)
        val request = previous ?: java.util.UUID.randomUUID().toString().also {
            check(connection?.connected == true && connection.ready && connection.identity == identity)
            check(pendingDevices.edit().putString(key, it).putInt("$key/limit", 5)
                .putString("$key/target", destination.orEmpty()).commit()) { "Не удалось сохранить запрос выдачи" }
        }
        val limit = pendingDevices.getInt("$key/limit", 1)
        if (!pendingDevices.contains("$key/target")) {
            check(pendingDevices.edit().putString("$key/target", destination.orEmpty()).commit())
        }
        check(pendingDevices.getString("$key/target", "") == destination.orEmpty()) {
            "Продолжите добавление в ранее выбранный профиль."
        }
        val cached = try { pendingSecrets.get(request) } catch (_: SecretUnavailable) { null }
        val qr = if (cached == null) {
            check(connection?.connected == true && connection.identity == identity && connection.ready) {
                "Для продолжения подключитесь к этому VPS"
            }
            connection.issue(getApplication(), request.replace("-", ""), limit = limit).also {
                pendingSecrets.put(request, InvitationSecret(it.invitation))
            }
        } else parseServerQr(cached.invitation)
        check(VpnIdentity(qr.address, qr.publicKey) == identity && !qr.needsClaim && !qr.deviceBound) {
            "Не удалось подтвердить обычное приглашение для этого VPS"
        }
        return qr
    }

    internal suspend fun addDevice(card: AdministrationCard, expected: DeviceAccess, grant: ServerProfile?,
                                   destination: ServerProfile?, route: AdministrationRoute, mirrorId: String? = null, current: () -> Boolean) =
        editLock.withLock {
            val identity = checkNotNull(card.identity)
            fun validate() {
                val state = vpnDirectoryProfiles.value.deviceAccess(identity, expected.owner)
                requireAdministrationRoute(current)
                requireAdministrationExclusions(legacyAdministration.removed())
                check(!applySession.isApplying && state == expected && state.canAdd(true) &&
                    (if (grant == null) state.grants.isEmpty() else grant in state.grants) &&
                    (destination == null || destination in state.destinations)) {
                    "Доступ изменился. Откройте карточку заново."
                }
            }
            validate()
            val before = persistent.load()
            val known = vpnDirectoryProfiles.value
            check(before.profiles.none { profile ->
                !profile.hiddenFromRoutes && !profile.requiresInvitation &&
                    (profile.address == identity.host || known.identities[profile.id] == identity) &&
                    (profile !in known.profiles || known.identities[profile.id] == identity)
            }) { "Сначала завершите изменения в «Моих серверах»." }
            val target = destination ?: grant
            val draft = editor.read().decode()
            withContext(Dispatchers.IO) {
                before.requireMirrorAssignment(mirrorId, target?.id, identity.host, false, known.identities,
                    identity.publicKey, legacyAdministration::sshMirrorUsers)
                if (draft != before) draft.requireMirrorAssignment(mirrorId, target?.id, identity.host, false,
                    known.identities, identity.publicKey)
            }
            check(target == null || target in before.profiles) { "Сначала примените изменения профиля." }
            val qr = if (grant != null) {
                check(allowsAdministration(grant.id) && grant in before.profiles)
                parseServerQr(persistent.hiddenAdministrationSession(grant.id).invitation).also {
                    check(!it.needsClaim && matchesDeviceReceipt(known.targets[grant.id], identity, it.clientId))
                    // The management session may outlive the selected invitation.
                    check(isAdminClient(it.clientId, requireActive = true) { command ->
                        route.request(java.util.UUID.randomUUID(), command, current)
                    }) { "Сервер не подтвердил действующее приглашение администратора. Проверьте срок и активацию." }
                }
            } else {
                val ssh = route as? AdministrationRoute.Ssh ?: error("Подключитесь по SSH владельца.")
                check(ssh.identity == identity && ssh.connection.verifiedIdentity() == identity)
                validate()
                deviceInvitation(identity, ssh.connection, destination?.id).also {
                    check(ssh.connection.verifiedIdentity() == identity) { "Изменился ключ VPS." }
                }
            }
            check(VpnIdentity(qr.address, qr.publicKey) == identity)
            validate()
            withContext(NonCancellable) {
                if (grant != null && destination != null) {
                    // Only the original grant owns administration, even for device-bound credentials.
                    val removed = requireAdministrationExclusions(legacyAdministration.removed())
                    legacyAdministration.saveExclusions(removed, removed + destination.id)
                }
                val plan = InvitationPlan(ImportInvitation(card.name, qr, InvitationOrigin.LOCAL_ISSUE,
                    mirrorId = mirrorId, configureMirror = true),
                    before, target, vpn = true, admin = false, replace = false, choices = emptyList())
                val ref = java.util.UUID.randomUUID().toString()
                val committed = persistent.commitInvitation(plan, qr, ref)
                publish(mergeInvitationAccess(committed, plan))
                if (grant == null) finishDevice(identity)
            }
        }

    internal suspend fun saveInstalledAdmin(name: String, identity: VpnIdentity, connection: VpsAccess.Connection,
                                            installRequest: java.util.UUID) {
        val removed = requireAdministrationExclusions(withContext(Dispatchers.IO) { directory.prepareAdministration() })
        val request = installRequest.toString()
        check(connection.connected && connection.ready && connection.identity == identity)
        val qr = connection.issue(getApplication(), request.replace("-", ""), admin = true)
        check(isAdminClient(qr.clientId) { command ->
            connection.admin(identity, java.util.UUID.randomUUID(), command) {
                connection.connected && connection.identity == identity && legacyAdministration.removed() == removed
            }
        }) { "Сервер не подтвердил роль выданного приглашения" }
        saveHiddenAdminProfile(name, qr, request, removed)
    }

    private suspend fun claimRequest(qr: ServerQr, command: JSONObject, gate: () -> Unit,
                                     onConnected: (() -> Unit)? = null, mirror: ServerProfile? = null): JSONObject {
        gate()
        val id = java.util.UUID.randomUUID().toString()
        val target = VpnAdminTarget(id, VpnIdentity(qr.address, qr.publicKey), qr.clientId)
        val profile = ServerProfile(id, "MIGA", qr.address, qr.firstPort, qr.lastPort, id)
        val limit = if (mirror == null) ProtocolLimit.V21 else editor.original.protocolLimit
        val targetSession = SessionValidator.server(profile, InvitationSecret(qr.invitation), limit.transport)
        val session = if (mirror == null) targetSession else VpnMirrorTransport.prepare(mirror, targetSession, secretStore.get(mirror.secretRef))
        var reply: JSONObject? = null
        openAdministration(target, session) { route, reader ->
            try {
                gate()
                onConnected?.invoke()
                reply = route.request(java.util.UUID.randomUUID(), command) { gate(); reader.isActive }
            } finally {
                reader.cancel()
                route.transport.close()
            }
        }
        return checkNotNull(reply)
    }

    internal suspend fun refreshInvitationRecovery() {
        mutableInvitationRecovery.value = invitationImports.pending()
    }

    internal suspend fun closeInvitationRecovery(id: String) = invitationImportLock.withLock {
        invitationImports.complete(id)
        refreshInvitationRecovery()
    }

    internal suspend fun prepareInvitation(input: ImportInvitation, choice: String?): InvitationPlan {
        val (snapshot, targets, identicalVpn) = persistent.readInvitationPlanState(input.qr)
        val removed = withContext(Dispatchers.IO) { legacyAdministration.removed() }
        if (input.qr.needsClaim || input.qr.deviceBound) requireAdministrationExclusions(removed)
        val identity = if (input.qr.needsClaim) withContext(Dispatchers.IO) {
            deviceClaimKey(create = false)?.let { boundAdminInvitation(input.qr, it) } ?: input.qr
        } else input.qr
        val grants = withContext(Dispatchers.IO) { legacyAdministration.grants(snapshot.profiles, targets, legacyProfiles, removed) }
        return planInvitation(input, identity, snapshot, targets, grants, choice, identicalVpn)
    }

    internal suspend fun recoverLegacyAdministrationGrants() {
        val snapshot = vpnDirectoryProfiles.value
        val cohort = legacyProfiles
        val removed = legacyAdministration.removed() ?: return
        for (profile in snapshot.profiles) {
            val target = snapshot.targets[profile.id] ?: continue
            if (!profile.canRecoverLegacyAdministration(cohort, removed)) continue
            if (profile.id in snapshot.grants) {
                val key = target.profileGrantKey(profile)
                if (!isBoundClientId(target.clientId) && !legacyAdministration.hasGrant(key) &&
                    legacyAdministration.hasGrant(target.grantKey)) {
                    editLock.withLock {
                        val current = vpnDirectoryProfiles.value
                        val currentRemoved = legacyAdministration.removed() ?: return@withLock
                        if (current.targets[profile.id] == target && profile in current.profiles &&
                            profile.canRecoverLegacyAdministration(legacyProfiles, currentRemoved)) {
                            legacyAdministration.rememberGrant(key, profile.id)
                        }
                    }
                }
                continue
            }
            val service = MigaVpnService.current
            val command = JSONObject().put("operation", "capabilities")
            val reply = try {
                when {
                    service != null && service.adminTarget(profile, target.identity) == target ->
                        service.requestSessionAdmin(target, java.util.UUID.randomUUID(), command) {
                            vpnDirectoryProfiles.value.targets[profile.id] == target &&
                                profile in vpnDirectoryProfiles.value.profiles && legacyAdministration.removed() == removed
                        }
                    profile.hiddenFromRoutes && profile in editor.original.profiles -> {
                        val qr = parseServerQr(secretStore.get(profile.secretRef).invitation)
                        val mirror = editor.original.requireMirror(profile.adminMirrorId, profile.id, profile.address, true)
                        claimRequest(qr, command, gate = { requireAdministrationExclusions(legacyAdministration.removed(), removed) }, mirror = mirror)
                    }
                    else -> null
                }
            } catch (cancelled: CancellationException) { throw cancelled }
            catch (_: Exception) { null }
            if (profile.hasLegacyAdministrationProof(cohort, removed, reply)) editLock.withLock {
                val current = vpnDirectoryProfiles.value
                val now = current.profiles.firstOrNull { it.id == profile.id }
                val currentRemoved = legacyAdministration.removed() ?: return@withLock
                if (now?.secretRef == profile.secretRef && current.targets[profile.id] == target &&
                    profile.hasLegacyAdministrationProof(legacyProfiles, currentRemoved, reply)) {
                    if (legacyAdministration.rememberGrant(target.profileGrantKey(profile), profile.id)) {
                        mutableVpnDirectoryProfiles.value = current.copy(grants = current.grants + profile.id)
                    }
                }
            }
        }
    }

    // Returns a changed plan when the user needs to agree to different consequences.
    internal suspend fun confirmInvitation(plan: InvitationPlan, choice: String?): InvitationPlan? =
        invitationImportLock.withLock {
            editLock.withLock confirm@{
                check(!applySession.isApplying) { "Дождитесь завершения применения." }
                val input = plan.input
                val source = input.qr
                val removed = withContext(Dispatchers.IO) { directory.prepareInvitation(source) }
                fun gate() {
                    if (removed != null) requireAdministrationExclusions(legacyAdministration.removed(), removed)
                }
                val current = prepareInvitation(plan.input, choice)
                gate()
                if (current.empty) {
                    invitationImports.complete(plan.input.id)
                    refreshInvitationRecovery()
                    return@confirm current
                }
                if (current.effects != plan.effects || current.choices.isNotEmpty() && current.choices.none { it.id == choice })
                    return@confirm current
                val draft = editor.read().decode()
                val mirror = withContext(Dispatchers.IO) {
                    val identities = vpnDirectoryProfiles.value.identities
                    if (draft != current.before) current.validateMirrors(draft, identities)
                    current.validateMirrors(current.before, identities, legacyAdministration::sshMirrorUsers)
                }
                checkProfileCapacity(current.before.profiles.size, draft.profiles.size,
                    current.target == null, draft.profiles.none { it.id == current.target?.id })
                if (current.deferredVpnReplacement) {
                    publish(editor.stageVpnReplacement(checkNotNull(current.target), input.qr, current.mirrorFor(false)))
                    invitationImports.complete(input.id)
                    refreshInvitationRecovery()
                    return@confirm null
                }
                if (source.awg) withContext(Dispatchers.IO) { activateAwg(getApplication(), source) }
                val pending = invitationImports.prepare(input, choice, current.effects, ::gate)
                refreshInvitationRecovery()
                withContext(NonCancellable) {
                    val access = when {
                        source.needsClaim -> {
                            val key = withContext(Dispatchers.IO) { checkNotNull(deviceClaimKey()) }
                            if (current.target != null && !current.admin && !current.target.requiresInvitation && !current.replace)
                                boundAdminInvitation(source, key)
                            else claimAdminInvitation(source, key, canClaim = { !invitationImports.claimStarted(input.id) }) { qr, command ->
                                val onConnected: (() -> Unit)? = if (command.optString("operation") == "claim") {
                                    { invitationImports.markClaimStarted(input.id) }
                                } else null
                                claimRequest(qr, command, ::gate, onConnected, mirror)
                            }
                        }
                        source.deviceBound && current.admin -> {
                            check(verifyBoundInvitation(source) { qr, command -> claimRequest(qr, command, ::gate, mirror = mirror) }) {
                                "Сервер не подтвердил права администратора."
                            }
                            source
                        }
                        else -> source
                    }
                    gate()
                    val committed = persistent.commitInvitation(current, access, pending.credentialRef)
                    val next = mergeInvitationAccess(committed, current)
                    val base = committed.settings.profiles.single { it.id == committed.profileId }
                    if (current.admin) {
                        val target = checkNotNull(persistent.administrationTarget(base.id))
                        val previous = checkNotNull(removed)
                        val nextRemoved = removedAfterAdminImport(previous, base.id, current.replaceAdministrationId)
                        legacyAdministration.saveExclusions(previous, nextRemoved, target.profileGrantKey(base))
                    }
                    publish(next)
                    invitationImports.complete(input.id)
                    refreshInvitationRecovery()
                }
                null
            }
        }

    private suspend fun mergeInvitationAccess(committed: AccessCommitResult, current: InvitationPlan): SavedSettings {
        val base = committed.settings.profiles.single { it.id == committed.profileId }
        val draft = editor.read().decode()
        val edited = draft.profiles.firstOrNull { it.id == base.id }
        val next = if (edited == null) draft.copy(profiles = draft.profiles + base) else
            draft.copy(profiles = draft.profiles.map { profile -> if (profile.id != base.id) profile else
                profile.copy(
                    address = if (current.replace || profile.requiresInvitation) base.address else profile.address,
                    firstPort = if (current.replace || profile.requiresInvitation) base.firstPort else profile.firstPort,
                    lastPort = if (current.replace || profile.requiresInvitation) base.lastPort else profile.lastPort,
                    secretRef = base.secretRef, requiresInvitation = false, pinned = base.pinned, awg = base.awg,
                    vpnMirrorId = if (current.vpn) base.vpnMirrorId else profile.vpnMirrorId,
                    adminMirrorId = if (current.admin) base.adminMirrorId else profile.adminMirrorId,
                    enabled = profile.enabled && !profile.requiresInvitation && !profile.hiddenFromRoutes,
                    hiddenFromRoutes = if (current.vpn) false else profile.hiddenFromRoutes,
                )
            })
        editor.applyAccessCommit(committed.settings, next)
        return next
    }

    private suspend fun saveHiddenAdminProfile(name: String, qr: ServerQr, request: String, expectedRemoved: Set<String>,
                                               checkDraft: Boolean = false, replacing: ServerProfile? = null) {
        editLock.withLock {
            val removed = requireAdministrationExclusions(legacyAdministration.removed(), expectedRemoved)
            if (checkDraft) {
                val committedRefs = persistent.load().profiles.associate { it.id to it.secretRef }
                val identity = VpnIdentity(qr.address, qr.publicKey)
                val pending = editor.read().decode().profiles.filter {
                    !it.requiresInvitation && it.address == qr.address && committedRefs[it.id] != it.secretRef
                }
                require(pending.none {
                    repository.administrationTarget(it.id)?.let { target ->
                        target.identity == identity && target.clientId == qr.clientId
                    } == true
                }) { "Это приглашение уже добавлено в несохранённые изменения." }
            }
            if (replacing != null) require(replacing in editor.read().decode().profiles &&
                replacing in persistent.load().profiles && replacing.id in vpnDirectoryProfiles.value.grants) {
                "Доступ изменился. Откройте карточку заново."
            }
            val committed = persistent.saveProfile(null, name, qr.address, qr.firstPort.toString(),
                qr.lastPort.toString(), InvitationSecret(qr.invitation), deviceRequest = request, hiddenAdmin = true)
            val id = committed.profiles.first { profile ->
                !profile.requiresInvitation && profile.address == qr.address &&
                    persistent.administrationTarget(profile.id)?.let {
                        it.clientId == qr.clientId && it.identity.publicKey == qr.publicKey
                    } == true
            }.id
            val target = checkNotNull(persistent.administrationTarget(id))
            val old = replacing?.takeIf { it.id != id }
            val nextRemoved = removedAfterAdminImport(removed, id, old?.id)
            val profile = committed.profiles.single { it.id == id }
            legacyAdministration.saveExclusions(removed, nextRemoved, target.profileGrantKey(profile))
            var next = editor.addCommittedProfile(committed, request)
            if (old != null) {
                disconnectHiddenAdministration(target.identity.cardId)
                if (next.administrationOnly(old)) {
                    val updated = persistent.deleteAdministrationInvitations(mapOf(old.id to old.secretRef)) {
                        MigaVpnService.current?.usesProfile(it) != true
                    }
                    if (updated.profiles.none { it.id == old.id })
                        next = editor.removeCommittedProfiles(updated, setOf(old.id))
                }
            }
            publish(next)
        }
    }

    internal suspend fun removeAdministrationInvitations(profiles: List<ServerProfile>, ownerPresent: (() -> Boolean)? = null) = editLock.withLock {
        check(ownerPresent == null || ownerPresent()) { "Привязка SSH изменилась." }
        val draft = editor.read().decode()
        val selected = draft.profiles.filter { it in profiles && it.id in vpnDirectoryProfiles.value.grants }
        check(ownerPresent == null || selected == profiles) { "Приглашение изменилось." }
        if (selected.isEmpty()) return@withLock
        val removed = requireAdministrationExclusions(legacyAdministration.removed())
        legacyAdministration.saveExclusions(removed, removed + selected.map { it.id })
        directAdministration.filterValues { route -> selected.any { it.id == route.target.profileId } }
            .keys.toList().forEach(::disconnectHiddenAdministration)
        publish(draft)
        val candidates = selected.filter {
            draft.administrationOnly(it) && MigaVpnService.current?.usesProfile(it.id) != true
        }.associate { it.id to it.secretRef }
        if (candidates.isEmpty()) return@withLock
        val committed = persistent.deleteAdministrationInvitations(candidates) { MigaVpnService.current?.usesProfile(it) != true }
        val retained = committed.profiles.mapTo(HashSet()) { it.id }
        val deleted = candidates.keys - retained
        publish(editor.removeCommittedProfiles(committed, deleted))
    }

    internal val removalMessage = androidx.compose.runtime.mutableStateOf<String?>(null)
    internal val removalBusy = androidx.compose.runtime.mutableStateOf(false)
    internal val removedServer = androidx.compose.runtime.mutableStateOf<VpnIdentity?>(null)

    internal suspend fun forgetRemovedInstallation(card: AdministrationCard) = editLock.withLock {
        val identity = checkNotNull(card.identity)
        disconnectHiddenAdministration(card.id)
        closeAdministration(card.id)
        val draft = editor.read().decode()
        val committed = persistent.load()
        val matched = card.profiles.filter { profile ->
            draft.profiles.any { it.id == profile.id && it.secretRef == profile.secretRef } &&
                committed.profiles.any { it.id == profile.id && it.secretRef == profile.secretRef } &&
                persistent.administrationTarget(profile.id)?.identity == identity
        }
        for (profile in matched) {
            val updated = persistent.deleteConnection(profile.id) { true }
            publish(editor.removeCommittedProfiles(updated, setOf(profile.id), cascade = true))
        }
        removedServer.value = identity
    }

    internal fun removeServer(card: AdministrationCard, plan: FullRemovalPlan, route: AdministrationRoute,
                              current: () -> Boolean) {
        if (removalBusy.value) return
        removalBusy.value = true
        removalMessage.value = "Проверяем план и ожидаем подтверждение сервера. Не закрывайте приложение."
        viewModelScope.launch {
            try {
                val result = removeWithReceipt(getApplication(), plan, route, current)
                removalMessage.value = result.message
                if (result == RemovalOutcome.REMOVED) {
                    try { forgetRemovedInstallation(card) }
                    catch (e: CancellationException) { throw e }
                    catch (_: Exception) {
                        removalMessage.value = "MIGA удалена с VPS. Локальные профили не удалось очистить полностью."
                    }
                }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { removalMessage.value = RemovalOutcome.UNKNOWN.message }
            finally { removalBusy.value = false }
        }
    }

    internal suspend fun finishDevice(identity: VpnIdentity) {
        val request = pendingDevice(identity) ?: return
        val key = key(identity)
        val target = pendingDevices.getString("$key/target", null)?.takeIf { it.isNotEmpty() }
        val cached = try { pendingSecrets.get(request) } catch (_: SecretUnavailable) { return }
        val qr = parseServerQr(cached.invitation)
        val match = committedSettings().vpnProfiles.any {
            !it.requiresInvitation && (target == null || it.id == target) &&
                matchesDeviceReceipt(persistent.administrationTarget(it.id), identity, qr.clientId)
        }
        if (!match || pendingDevice(identity) != request) return
        check(pendingDevices.edit().remove(key).remove("$key/limit").remove("$key/target").commit()) {
            "Не удалось завершить выдачу"
        }
        pendingSecrets.delete(request)
    }

    internal fun allowsAdministration(id: String): Boolean = id in vpnDirectoryProfiles.value.grants &&
        legacyAdministration.removed()?.let { id !in it } == true

    internal suspend fun administers(id: String): Boolean = withContext(Dispatchers.IO) { allowsAdministration(id) }

    internal suspend fun refreshAdministrationExclusions() = editLock.withLock {
        val current = vpnDirectoryProfiles.value
        val (removed, grants) = withContext(Dispatchers.IO) {
            val excluded = legacyAdministration.removed()
            excluded to legacyAdministration.grants(current.profiles, current.targets, legacyProfiles, excluded)
        }
        directAdministration.filterValues { it.target.profileId !in grants }.keys.forEach(::disconnectHiddenAdministration)
        mutableVpnDirectoryProfiles.value = current.copy(removed = removed.orEmpty(), grants = grants)
    }

    private fun sessionUsesProfile(id: String): Boolean =
        preparedSettings?.profiles?.containsKey(id) == true ||
            VpnState.status.value.phase in setOf(Phase.PREPARING, Phase.STARTING) ||
            MigaVpnService.current?.usesProfile(id) == true

    internal fun deleteConnection(id: String) {
        viewModelScope.launch {
            try {
                if (applySession.isApplying) {
                    mutableMessage.value = "Дождитесь завершения применения."
                    return@launch
                }
                editLock.withLock {
                    check(!applySession.isApplying) { "Дождитесь завершения применения." }
                    val draft = editor.read().decode()
                    val committed = editor.original
                    val admin = administers(id)
                    val plan = analyzeRemoveProfile(id, draft, VpnState.applied.value,
                        sessionUsesProfile(id), admin, saved = committed)
                    if (plan.isNeutral) {
                        withContext(NonCancellable) {
                            val updated = persistent.removeNeutralConnection(id, committed, draft, plan.adminOnly,
                                applied = { VpnState.applied.value }, usedBySession = { sessionUsesProfile(id) })
                            if (plan.adminOnly) {
                                editor.syncCommittedProfile(updated, id)
                                publish(editor.read().decode())
                            } else {
                                publish(editor.removeCommittedProfiles(updated, setOf(id)))
                            }
                        }
                    } else {
                        val updated = if (admin) repository.setRouteVisibility(id, hidden = true)
                            else repository.deleteConnection(id) { true }
                        publish(normalize(updated))
                    }
                }
                mutableMessage.value = ""
            } catch (ex: CancellationException) { throw ex }
            catch (ex: Exception) { val reason = safeMessage(ex); mutableMessage.value = reason }
        }
    }

    internal suspend fun removalPlan(id: String): AndroidRemovalPlan = editLock.withLock {
        analyzeRemoveProfile(id, editor.read().decode(), VpnState.applied.value,
            sessionUsesProfile(id), administers(id), saved = editor.original)
    }
    fun setFullMode(enabled: Boolean) = change { repository.setFullMode(enabled) }
    fun setFullProfile(id: String) = change { repository.setFullProfile(id) }
    // Protocol limit affects the VPN/next connection: it is only a network draft and
    // becomes durable after Apply. Hidden admin sessions are synchronized on Apply.
    fun setProtocolLimit(limit: ProtocolLimit) = change(offerSplit = false) {
        repository.setProtocolLimit(limit)
    }
    fun selectProfile(id: String) = change { repository.selectProfile(id) }
    fun togglePackage(name: String) = change { repository.togglePackage(name) }
    fun assignPackage(name: String, profileId: String?, approved: Map<String, String> = emptyMap()) =
        change { repository.assignPackage(name, profileId, approved) }
    fun selectDnsProfile(id: String) = change { repository.selectDnsProfile(id) }
    fun saveDomainRule(id: String?, profileId: String, pattern: String, onSuccess: () -> Unit = {},
                       onFailure: (String) -> Unit = {}, approved: Map<String, String> = emptyMap()) =
        change(onSuccess, onFailure) { repository.saveDomainRule(id, profileId, pattern, approved) }
    fun deleteDomainRule(id: String) = change { repository.deleteDomainRule(id) }
    fun saveIpv4Rule(id: String?, profileId: String, expression: String, onSuccess: () -> Unit,
                     onFailure: (String) -> Unit = {}, approved: Map<String, String> = emptyMap()) = change(onSuccess, onFailure) {
        repository.saveIpv4Rule(id, profileId, expression, approved)
    }
    fun deleteIpv4Rule(id: String) = change { repository.deleteIpv4Rule(id) }

    internal fun configureRouting(mode: FullPreferences) =
        change(offerSplit = false) { repository.configureRouting(mode.profileId, mode.enabled) }

    internal fun setServerEnabled(id: String, enabled: Boolean) = change { repository.setServerEnabled(id, enabled) }

    internal fun editRules(profile: String, type: RouteTab, values: Set<String>, add: Boolean,
                           success: () -> Unit, failure: (String) -> Unit, approved: Map<String, String> = emptyMap()) =
        change(success, failure) { repository.editRules(profile, type, values, add, approved) }

    internal suspend fun canShareInvitation(id: String): Boolean {
        val target = try { repository.administrationTarget(id) }
        catch (e: CancellationException) { throw e }
        catch (_: Exception) { null }
        return target != null && !isBoundClientId(target.clientId)
    }

    internal suspend fun exportInvitation(id: String, expectedHiddenSecretRef: String? = null) =
        repository.exportInvitation(id, expectedHiddenSecretRef)
    internal suspend fun includeAccess(pack: UserPackage, selected: ServerProfile): UserPackage = editLock.withLock {
        check(!selected.hiddenFromRoutes && editor.read().decode().vpnProfiles.single { it.id == selected.id } == selected)
        pack.includeAccess(selected.id, repository.exportInvitation(selected.id))
    }

    internal var pendingPackageExport: ByteArray? = null
    internal suspend fun suggestPackageTargets(pack: UserPackage) = repository.suggestPackageTargets(pack)
    internal suspend fun previewPackage(pack: UserPackage, replace: Boolean, routing: Boolean,
        targets: Map<String, ImportTarget>? = null): PackagePreview {
        val preview = repository.previewPackage(pack, replace, routing, targets)
        val normalized = routingDefaults(preview.after)
        return PackagePreview(preview.before, normalized, preview.changes, preview.secrets, preview.replacedRefs)
    }
    internal fun applyPackage(preview: PackagePreview, success: () -> Unit, failure: (String) -> Unit,
                              hasImportedMode: Boolean = false, importedTheme: ThemeChoice? = null) =
        change(success, failure, offerSplit = !hasImportedMode) {
            // Access (invitations/replaced credentials) is durable first; the package network
            // (rules, routing, activity) stays a draft for the separate Apply.
            withContext(Dispatchers.IO) {
                preview.after.checkMirrorChangesFrom(preview.before, legacyAdministration::sshMirrorUsers)
            }
            access.applyPackage(editor, preview, importedTheme, savedStore::writeTheme)
        }

    private fun change(onSuccess: () -> Unit = {}, onFailure: (String) -> Unit = {}, offerSplit: Boolean = true,
                       action: suspend () -> SavedSettings) {
        if (applySession.isApplying) {
            onFailure("Дождитесь завершения применения.")
            return
        }
        if (mutableSettings.value == null) {
            onFailure("Настройки ещё не загружены. Повторите сохранение.")
            return
        }
        viewModelScope.launch {
            try {
                editLock.withLock {
                    val previous = checkNotNull(mutableSettings.value)
                    val updated = normalize(action())
                    currentCoroutineContext().ensureActive()
                    publish(updated)
                    if (!updated.hasRoutingRules(directAvailable)) mutableSplitPrompt.value = false
                    else if (offerSplit && !previous.hasRoutingRules(directAvailable) && updated.full.enabled)
                        mutableSplitPrompt.value = true
                }
                mutableMessage.value = ""
                onSuccess()
            } catch (ex: CancellationException) { throw ex }
            catch (ex: ManualConflict) {
                pendingManual.value = PendingResolution(ex.conflict, ex.original, { onFailure("Изменения отменены") }) {
                    commitRoutes(ex.original, it, onSuccess, onFailure)
                }
            }
            catch (ex: Exception) { val reason = safeMessage(ex); mutableMessage.value = reason; onFailure(reason) }
        }
    }

    internal fun commitRoutes(expected: SavedSettings, result: SavedSettings,
        success: () -> Unit = {}, failure: (String) -> Unit = {}) =
        change(onSuccess = success, onFailure = failure) { repository.commitRoutes(expected, result) }
    /**
     * MIGA-32 F6: list names are metadata and are persisted immediately (even when the same
     * edit also changes the composition); the composition/assignments stay a network draft.
     */
    internal fun submitRuleList(expected: SavedSettings, result: SavedSettings,
                                success: () -> Unit = {}, failure: (String) -> Unit = {}) =
        change(success, failure) { editor.submitRuleList(expected, result, persistent, repository) }

    internal fun changeLists(list: RuleList? = null, importKey: String? = null, update: (RuleLibrary) -> RuleLibrary) = change {
        val updated = repository.changeLists(update)
        if (list != null && importKey != null) catalogImports.stage(list, importKey)
        updated
    }


    private suspend fun normalize(settings: SavedSettings): SavedSettings {
        val updated = routingDefaults(settings)
        if (updated != settings) editor.write(SettingsCodec.encode(updated), updated.full)
        return updated
    }

    private suspend fun publish(settings: SavedSettings) {
        val previousSettings = mutableSettings.value
        mutableRouting.value = editor.routingView()
        val original = editor.original
        committedRoutes.value = original.library
        mutableSettings.value = settings
        mutableTheme.value = editor.theme
        mutableDirty.value = editor.networkChanged || hasUdpWarmupDraft()
        _pendingChanges.value = pendingSummary(original, editor.read().decode(), hasUdpWarmupDraft())
        directAdministration.filterValues { route ->
            val before = previousSettings?.profiles?.find { it.id == route.target.profileId }
            val mirrorId = before?.adminMirrorId
            settings.profiles.none { it.id == route.target.profileId && it.copy(vpnMirrorId = before?.vpnMirrorId) == before } ||
                (mirrorId != null && settings.profiles.find { it.id == mirrorId } != previousSettings?.profiles?.find { it.id == mirrorId })
        }.keys.forEach(::disconnectHiddenAdministration)
        val previous = mutableVpnDirectoryProfiles.value
        val targets = previous.targets.toMutableMap()
        val resolved = previous.refresh(settings.profiles) { id ->
            targets.remove(id)
            try { repository.administrationTarget(id)?.also { targets[id] = it }?.identity }
            catch (_: SecretUnavailable) { null }
            catch (_: IllegalArgumentException) { null }
        }
        targets.keys.retainAll(resolved.identities.keys)
        val removed = legacyAdministration.removed()
        mutableVpnDirectoryProfiles.value = resolved.copy(targets = targets,
            grants = legacyAdministration.grants(settings.profiles, targets, legacyProfiles, removed), removed = removed.orEmpty())
    }

    /**
     * MIGA-32 F5: the UDP warmup draft lives outside SavedSettings. After the journal dialog
     * stages it, recompute the UI-visible dirty/pending so Apply appears and prepareStart
     * sees the dirty gate immediately.
     */
    internal fun refreshPendingFromDraft() {
        if (mutableSettings.value == null) return
        mutableDirty.value = editor.networkChanged || hasUdpWarmupDraft()
        _pendingChanges.value = pendingSummary(editor.original, editor.draftSettings, hasUdpWarmupDraft())
    }

    internal fun answerSplit(enable: Boolean) {
        mutableSplitPrompt.value = false
        if (enable) settings.value?.let { configureRouting(it.full.copy(enabled = false)) }
    }

    internal fun selectTheme(choice: ThemeChoice) {
        viewModelScope.launch {
            try {
                editLock.withLock {
                    editor.saveTheme(choice, savedStore::writeTheme)
                    mutableTheme.value = choice
                    mutableSettings.value?.let { publish(it) }
                }
                if (mutableSettings.value != null) mutableMessage.value = ""
            } catch (ex: CancellationException) { throw ex }
            catch (_: Exception) { mutableMessage.value = "Не удалось сохранить тему приложения." }
        }
    }

    internal fun discardChanges() {
        viewModelScope.launch {
            editLock.withLock {
                editor.discard()
                routeDrafts.clear()
                repository.resetActivationOverrides()
                discardUdpWarmupDraft()
                catalogImports.discard()
                applySession.clearError()
                mutableSplitPrompt.value = false
                publish(routingDefaults(editor.original))
            }
        }
    }

    internal suspend fun applyEdits(updateVpn: suspend (SavedSettings) -> (suspend () -> Unit)?) {
        editLock.withLock {
            if (!editor.networkChanged && !hasUdpWarmupDraft()) {
                // After a durable access update (new credential or port range) the saved
                // settings may lag the running tunnel. "Применить сохранённое" must really
                // hand the saved snapshot to the service; there is no draft to commit here.
                val saved = editor.original
                val live = VpnState.applied.value ?: return
                if (sameAppliedNetwork(live, saved)) return
                updateVpn(saved)
                return
            }
            val changes = editor.changes()
            val draft = editor.read()
            withContext(Dispatchers.IO) {
                changes.after.checkMirrorChangesFrom(changes.before, legacyAdministration::sshMirrorUsers)
                for (profile in changes.after.profiles.filter { it.awg }) {
                    val invitation = changes.secrets[profile.secretRef]?.invitation ?: continue
                    activateAwg(getApplication(), parseServerQr(invitation))
                }
            }
            val rollback = updateVpn(changes.after)
            try {
                val importedTheme = editor.theme.takeIf { it != editor.originalTheme }
                persistent.applyPackage(changes, allowDuringSession = true, theme = importedTheme,
                    draft = draft, expectedRouting = editor.originalRouting)
                commitUdpWarmupConfig(getApplication())
            } catch (e: Exception) {
                rollback?.invoke()
                throw e
            }
            editor.load(draft)
            repository.resetActivationOverrides()
            publish(changes.after)
            val imports = catalogImports.committed(changes.after.library.lists)
            if (imports.isNotEmpty()) {
                withContext(NonCancellable) { runCatching { catalogImports.enqueue(getApplication(), imports) } }
            }
            val requests = pendingDevices.all.values.filterIsInstance<String>().toSet()
            for (profile in changes.after.vpnProfiles.filter { it.id in requests }) {
                val invitation = changes.secrets[profile.secretRef]?.invitation ?: continue
                runCatching {
                    val qr = parseServerQr(invitation)
                    finishDevice(VpnIdentity(qr.address, qr.publicKey))
                }.onFailure { error -> if (error is Exception) report(error) }
            }
        }
    }

    /** Apply state lives in the ViewModel and survives Activity rotation. */
    internal suspend fun performApply(updateVpn: suspend (SavedSettings) -> (suspend () -> Unit)?): Boolean {
        if (!applySession.tryBegin()) return false
        return try {
            applyEdits(updateVpn)
            true
        } catch (ex: CancellationException) { throw ex }
        catch (ex: Exception) {
            applySession.fail(safeMessage(ex))
            report(ex)
            false
        } finally { applySession.finish() }
    }

    internal fun committedSettings(): SavedSettings = routingDefaults(editor.original)

    suspend fun snapshot(availablePackages: Set<String>, source: SavedSettings? = null,
                         committed: Boolean = false, packageUids: Map<String, Int> = emptyMap()): SessionSettings =
        (if (committed) persistent else repository).snapshot(availablePackages, directAvailable, source, packageUids)
    fun report(ex: Exception) { mutableMessage.value = safeMessage(ex) }
}
