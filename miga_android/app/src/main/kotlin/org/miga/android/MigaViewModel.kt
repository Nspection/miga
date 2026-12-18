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
    private val repository = SettingsRepository(editor, editor) { false }
    // MIGA-32 §3.4: durable access journal (operationId/credentialRef/state, never secrets).
    private val accessJournal = SharedPreferencesAccessJournal(application.getSharedPreferences("access_operations", 0))
    private val access = AccessOperations(persistent, accessJournal)
    private val editLock = Mutex()
    private val mutableRouting = MutableStateFlow(RoutingView(StoredSettings(null), null, false))
    internal val routing = mutableRouting.asStateFlow()
    internal fun switchRouting() = change { editor.switchRouting() }
    private val catalogImports = CatalogImports()

    internal val pendingManual = androidx.compose.runtime.mutableStateOf<PendingResolution?>(null)
    private val mutableSettings = MutableStateFlow<SavedSettings?>(null)
    val settings = mutableSettings.asStateFlow()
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
    internal val startCoordinator = StartCoordinator()
    internal var queuedRequestId: Long? = null
    internal var preparedSettings: SessionSettings? = null
    internal val vpsConnections = SshSessionService.connections
    internal val directAdministration = mutableStateMapOf<String, AdministrationRoute.Direct>()
    internal val authenticatingVps = mutableStateMapOf<String, Any>()
    internal val vpsOutcomes = mutableStateMapOf<String, String>()
    private val directory = application.getSharedPreferences("vps_directory", 0)
    private val adminJournal = application.getSharedPreferences("server_admin_operations", 0)
    private val lifecycleStorage = application.getSharedPreferences("vps_lifecycle_operations", 0)
    internal val lifecycleJournal = VpsLifecycleJournal(lifecycleStorage.all.values.filterIsInstance<String>()
        .map(VpsLifecycleAttempt::decode)) { endpointId, attempt ->
        val edit = lifecycleStorage.edit()
        if (attempt == null) edit.remove(endpointId) else edit.putString(endpointId, attempt.encode())
        check(edit.commit()) { "Не удалось сохранить состояние действия со службой" }
    }
    private val adminOperations = mutableMapOf<String, AdminOperationIds>()
    private val administrationScreens = mutableMapOf<String, AdministrationScreenState>()

    internal fun adminOperations(cardId: String) = adminOperations.getOrPut(cardId) {
        AdminOperationIds(cardId, read = { key ->
            withContext(Dispatchers.IO) { adminJournal.getString(key, null) }
        }, write = { key, value ->
            withContext(NonCancellable + Dispatchers.IO) {
                val edit = adminJournal.edit()
                if (value == null) edit.remove(key) else edit.putString(key, value)
                check(edit.commit()) { "Не удалось сохранить состояние команды управления" }
            }
        })
    }
    internal fun administrationScreen(cardId: String) = administrationScreens.getOrPut(cardId, ::AdministrationScreenState)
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
        val target = checkNotNull(persistent.administrationTarget(id)) { "VPN-профиль изменился" }
        check(target.identity == identity) { "VPN-профиль изменился" }
        val profile = persistent.hiddenAdministrationSession(id)
        check(profile.transport != "2.0") { "Для управления сервером через MIGA нужна версия протокола не ниже 2.1." }
        openAdministration(target, profile) { route, reader ->
            val reply = route.request(java.util.UUID.randomUUID(), JSONObject().put("operation", "capabilities")) { reader.isActive }
            check(reply.optInt("management") == 1) { "Сервер не подтвердил права администратора по этому приглашению" }
            check(persistent.administrationTarget(id) == target && profile.transport == editor.original.protocolLimit.transport &&
                mutableSettings.value?.profiles?.any {
                it.id == id && id in vpnDirectoryProfiles.value.grants
            } == true && reader.isActive) { "Профиль управления изменился" }
            directAdministration.put(identity.cardId, route)?.transport?.close()
        }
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
            withContext(Dispatchers.IO) { opening = protocols.open(context, network, profile, PhysicalPathProbe(context, profile).measure(network)) }
        } catch (error: Throwable) {
            opening?.close()
            throw error
        }
        val transport = checkNotNull(opening)
        val route = AdministrationRoute.Direct(target, transport)
        val reader = viewModelScope.launch(Dispatchers.IO) {
            try {
                while (isActive) {
                    val datagram = transport.receive() ?: break
                    if (datagram.sourceIp == profile.serverIp && datagram.sourcePort == transport.port)
                        transport.decode(datagram.bytes, datagram.sourcePort)
                }
            } catch (error: CancellationException) { throw error }
            catch (_: java.io.IOException) { }
            finally {
                transport.close()
                withContext(NonCancellable + Dispatchers.Main.immediate) {
                    if (directAdministration[identity.cardId] === route) directAdministration.remove(identity.cardId)
                }
            }
        }
        try {
            currentCoroutineContext().ensureActive()
            check(withTimeoutOrNull(12_000) {
                while (!transport.sessionReady()) {
                    check(reader.isActive) { "Соединение с сервером закрыто" }
                    delay(100)
                }
                true
            } == true) { "Сервер не ответил на подключение MIGA" }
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
        viewModelScope.launch {
            try {
                editLock.withLock {
                    // Close access operations interrupted by process death before showing state.
                    try { access.recover() }
                    catch (cancelled: CancellationException) { throw cancelled }
                    catch (_: Exception) { }
                    val stored = savedStore.read()
                    editor.load(stored)
                    mutableTheme.value = stored.theme
                    publish(routingDefaults(stored.decode()))
                    mutableMessage.value = if (stored.unavailable) LISTS_UNAVAILABLE_NOTICE else ""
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
                MigaVpnService.current?.updateControlPorts(profileId, commit.session, commit.settings)
                publish(editor.updateControlPorts(profileId, commit.settings))
            }
        }
    }

    internal suspend fun deviceInvitation(identity: VpnIdentity, connection: VpsAccess.Connection?): ServerQr {
        val previous = pendingDevice(identity)
        val request = previous ?: java.util.UUID.randomUUID().toString().also {
            check(connection?.connected == true && connection.ready)
            check(pendingDevices.edit().putString(key(identity), it).commit()) { "Не удалось сохранить запрос выдачи" }
        }
        val cached = try { pendingSecrets.get(request) } catch (_: SecretUnavailable) { null }
        val qr = if (cached == null) {
            check(connection?.connected == true && connection.identity == identity && connection.ready) { "Для продолжения подключитесь к этому VPS" }
            connection.issue(getApplication(), request.replace("-", "")).also { pendingSecrets.put(request, InvitationSecret(it.invitation)) }
        } else parseServerQr(cached.invitation)
        check(VpnIdentity(qr.address, qr.publicKey) == identity) { "Приглашение относится к другому VPS" }
        return qr
    }

    internal suspend fun importDevice(name: String, qr: ServerQr) {
        val identity = VpnIdentity(qr.address, qr.publicKey)
        val request = checkNotNull(pendingDevice(identity))
        editLock.withLock {
            val updated = normalize(access.importInvitation(editor, null, name, qr.invitation,
                operationId = request, deviceRequest = request))
            publish(updated)
            // The issue request is complete: neither the cached invitation nor the request id
            // may trigger a second issue on retry (the profile id equals the request id).
            try { finishDevice(identity) }
            catch (cancelled: CancellationException) { throw cancelled }
            catch (_: Exception) { }
        }
    }

    internal suspend fun saveInstalledAdmin(name: String, identity: VpnIdentity, connection: VpsAccess.Connection,
                                            installRequest: java.util.UUID) {
        val request = installRequest.toString()
        check(connection.connected && connection.ready && connection.identity == identity)
        val qr = connection.issue(getApplication(), request.replace("-", ""), admin = true)
        check(isAdminClient(qr.clientId) { command ->
            connection.admin(identity, java.util.UUID.randomUUID(), command) {
                connection.connected && connection.identity == identity
            }
        }) { "Сервер не подтвердил роль выданного приглашения" }
        saveHiddenAdminProfile(name, qr, request)
    }

    private suspend fun claimRequest(qr: ServerQr, command: JSONObject): JSONObject {
        val id = java.util.UUID.randomUUID().toString()
        val target = VpnAdminTarget(id, VpnIdentity(qr.address, qr.publicKey), qr.clientId)
        val profile = ServerProfile(id, "MIGA", qr.address, qr.firstPort, qr.lastPort, id)
        val session = SessionValidator.server(profile, InvitationSecret(qr.invitation), ProtocolLimit.V21.transport)
        var reply: JSONObject? = null
        openAdministration(target, session) { route, reader ->
            try {
                reply = route.request(java.util.UUID.randomUUID(), command) { reader.isActive }
            } finally {
                reader.cancel()
                route.transport.close()
            }
        }
        return checkNotNull(reply)
    }

    // Pre-1.4.9 profiles did not persist the server-confirmed role. A matching host or
    // hiddenFromRoutes alone is insufficient. Reuse an authenticated session when possible.
    internal suspend fun recoverAdministrationGrants() {
        val snapshot = vpnDirectoryProfiles.value
        for (profile in snapshot.profiles) {
            val target = snapshot.targets[profile.id] ?: continue
            if (profile.id in snapshot.grants || profile.id in
                directory.getStringSet("removed_administration_profiles", null).orEmpty()) continue
            val service = MigaVpnService.current
            val command = JSONObject().put("operation", "capabilities")
            val confirmed = try {
                when {
                    service != null && service.adminTarget(profile.id, target.identity) == target ->
                        service.requestSessionAdmin(target, java.util.UUID.randomUUID(), command) {
                            vpnDirectoryProfiles.value.targets[profile.id] == target
                        }.optInt("management") == 1
                    profile.hiddenFromRoutes && profile in editor.original.profiles -> {
                        val qr = parseServerQr(secretStore.get(profile.secretRef).invitation)
                        claimRequest(qr, command).optInt("management") == 1
                    }
                    else -> false
                }
            } catch (cancelled: CancellationException) { throw cancelled }
            catch (_: Exception) { false }
            if (confirmed) editLock.withLock {
                val current = vpnDirectoryProfiles.value
                if (current.targets[profile.id] == target && profile.id !in
                    directory.getStringSet("removed_administration_profiles", null).orEmpty()) {
                    directory.edit().putBoolean(target.grantKey, true).apply()
                    mutableVpnDirectoryProfiles.value = current.copy(grants = current.grants + profile.id)
                }
            }
        }
    }

    internal suspend fun importAdministrativeInvitation(name: String, invitation: String, replacing: ServerProfile? = null) {
        require(name.isNotBlank() && name.length <= 80) { "Проверьте имя сервера" }
        val source = parseServerQr(invitation)
        val identity = VpnIdentity(source.address, source.publicKey)
        if (replacing != null) {
            require(replacing.id in vpnDirectoryProfiles.value.grants &&
                persistent.administrationTarget(replacing.id)?.identity == identity) {
                "Для замены выберите приглашение администратора этого VPS"
            }
        }
        val fingerprint = accessFingerprint(source.invitation)
        val completed = accessJournal.findCompleted(fingerprint)
        if (completed != null && persistent.hasUsableProfile(completed.targetProfileId)) return
        val operation = java.util.UUID.randomUUID().toString()
        fun record(state: AccessJournalState, profile: ServerProfile? = null, error: String? = null) {
            runCatching {
                accessJournal.save(AccessJournalEntry(operation, fingerprint, source.clientId,
                    profile?.id ?: "", profile?.secretRef ?: "", state, error))
            }
        }
        val verified = if (source.needsClaim) {
            val key = withContext(Dispatchers.IO) { deviceClaimKey() }
            // The bound client id is derived deterministically from the device key: a repeated
            // import after a successful claim must not ask the server to claim again.
            val bound = boundAdminInvitation(source, key)
            if (persistent.findAccessProfile(bound.address, bound.publicKey, bound.clientId) != null) return
            record(AccessJournalState.PREPARED)
            try { claimAdminInvitation(source, key, ::claimRequest) }
            catch (ex: Exception) {
                record(AccessJournalState.FAILED, error = "Не удалось подтвердить права администратора")
                throw ex
            }
        } else {
            val proof = try { claimRequest(source, JSONObject().put("operation", "capabilities")) }
                catch (error: AdministrationError) { JSONObject().put("error", error.code) }
            if (proof.optString("error") == "permission_denied" && replacing == null) {
                editLock.withLock {
                    if (vpnDirectoryProfiles.value.targets.values.none {
                        it.identity == identity && it.clientId == source.clientId
                    }) publish(normalize(access.importInvitation(editor, null, name, source.invitation)))
                }
                return
            }
            require(proof.optInt("management") == 1) { "Сервер не подтвердил права администратора" }
            source
        }
        try { saveHiddenAdminProfile(name, verified, java.util.UUID.randomUUID().toString(), checkDraft = true, replacing = replacing) }
        catch (ex: Exception) {
            record(AccessJournalState.FAILED, error = "Не удалось сохранить административный доступ")
            throw ex
        }
        val savedProfile = persistent.findAccessProfile(verified.address, verified.publicKey, verified.clientId)
        record(AccessJournalState.COMPLETED, savedProfile)
    }

    private suspend fun saveHiddenAdminProfile(name: String, qr: ServerQr, request: String, checkDraft: Boolean = false, replacing: ServerProfile? = null) {
        editLock.withLock {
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
            val removed = directory.getStringSet("removed_administration_profiles", null).orEmpty()
            val old = replacing?.takeIf { it.id != id }
            val nextRemoved = removedAfterAdminImport(removed, id, old?.id)
            directory.edit().putBoolean(target.grantKey, true)
                .putStringSet("removed_administration_profiles", nextRemoved).apply()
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

    internal suspend fun restoreRouteProfile(id: String, identity: VpnIdentity) {
        editLock.withLock {
            check(repository.administrationTarget(id)?.identity == identity) { "VPN-профиль изменился" }
            publish(normalize(repository.setRouteVisibility(id, hidden = false)))
        }
    }

    internal suspend fun removeAdministrationInvitations(profiles: List<ServerProfile>): Set<String> = editLock.withLock {
        val draft = editor.read().decode()
        val candidates = draft.profiles.filter {
            it in profiles && draft.administrationOnly(it) && MigaVpnService.current?.usesProfile(it.id) != true
        }.associate { it.id to it.secretRef }
        if (candidates.isEmpty()) return@withLock emptySet()
        val committed = persistent.deleteAdministrationInvitations(candidates) { MigaVpnService.current?.usesProfile(it) != true }
        val retained = committed.profiles.mapTo(HashSet()) { it.id }
        val deleted = candidates.keys - retained
        publish(editor.removeCommittedProfiles(committed, deleted))
        deleted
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
        if (committedSettings().profiles.none { it.id == request && !it.requiresInvitation }) return
        pendingSecrets.delete(request)
        check(pendingDevices.edit().remove(key(identity)).commit()) { "Не удалось завершить выдачу" }
    }

    internal suspend fun administers(id: String): Boolean {
        return id in vpnDirectoryProfiles.value.grants &&
            id !in directory.getStringSet("removed_administration_profiles", null).orEmpty()
    }

    private fun neutralRemoval(settings: SavedSettings, id: String): Boolean {
        val profile = settings.profiles.firstOrNull { it.id == id } ?: return false
        if (profile.requiresInvitation || profile.enabled || profile.hiddenFromRoutes) return false
        if (settings.full.profileId == id || settings.activeProfileId == id || settings.dnsProfileId == id ||
            settings.primaryVpnProfile?.id == id) return false
        if (id in settings.assignments.values || settings.ipv4Rules.any { it.profileId == id } ||
            settings.domainRules.any { it.profileId == id }) return false
        if (settings.library.assignments[id]?.values?.any { it } == true) return false
        return true
    }

    internal fun deleteConnection(id: String) {
        viewModelScope.launch {
            try {
                if (applySession.isApplying) {
                    mutableMessage.value = "Дождитесь завершения применения."
                    return@launch
                }
                editLock.withLock {
                    val draft = editor.read().decode()
                    val committed = editor.original
                    val admin = administers(id)
                    val plan = analyzeRemoveProfile(id, draft, VpnState.applied.value,
                        MigaVpnService.current?.usesProfile(id) == true, admin)
                    if (plan.isNeutral) {
                        if (plan.adminOnly) {
                            // Preserve the admin/SSH binding; immediately hide only the VPN projection.
                            val updated = persistent.setRouteVisibility(id, hidden = true, allowDuringSession = true)
                            editor.syncCommittedProfile(updated, id)
                            publish(editor.read().decode())
                        } else {
                            val updated = persistent.deleteConnection(id) { true }
                            publish(editor.removeCommittedProfiles(updated, setOf(id), cascade = false))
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
            MigaVpnService.current?.usesProfile(id) == true, administers(id))
    }
    fun setFullMode(enabled: Boolean) = change { repository.setFullMode(enabled) }
    fun setFullProfile(id: String) = change { repository.setFullProfile(id) }
    // Protocol limit affects the VPN/next connection: it is only a network draft and
    // becomes durable after Apply. Hidden admin sessions are synchronized on Apply.
    fun setProtocolLimit(limit: ProtocolLimit) = change(offerSplit = false) {
        repository.setProtocolLimit(limit)
    }
    fun setStrictFullMode(strict: Boolean) = change { repository.setStrictFullMode(strict) }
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
        change(success, failure) {
            val current = editor.read().decode()
            require(current == expected || routingDefaults(current) == expected) { "Настройки изменились. Повторите просмотр." }
            val oldNames = current.library.lists.associate { it.id to it.name }
            for (list in result.library.lists) {
                val oldName = oldNames[list.id] ?: continue
                if (oldName != list.name) {
                    val committed = persistent.renameRuleList(list.id, list.name)
                    editor.renameSavedRuleList(list.id, committed.library.lists.first { it.id == list.id }.name)
                }
            }
            repository.commitRoutes(routingDefaults(editor.read().decode()), result)
        }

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
        directAdministration.filterValues { route ->
            val before = mutableSettings.value?.profiles?.find { it.id == route.target.profileId }
            settings.profiles.none { it.id == route.target.profileId && it == before }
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
        val removed = directory.getStringSet("removed_administration_profiles", null).orEmpty()
        mutableVpnDirectoryProfiles.value = resolved.copy(targets = targets,
            grants = targets.filterValues { isBoundClientId(it.clientId) ||
                directory.getBoolean(it.grantKey, false) }.keys - removed)
        mutableRouting.value = editor.routingView()
        mutableSettings.value = settings
        mutableTheme.value = editor.theme
        mutableDirty.value = editor.networkChanged || hasUdpWarmupDraft()
        _pendingChanges.value = pendingSummary(editor.original, editor.read().decode(), hasUdpWarmupDraft())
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
            if (!changes.after.full.enabled) {
                val conflicts = RoutePlan(changes.after).conflicts
                require(conflicts.isEmpty()) { "Устраните конфликты маршрутов. " + conflicts.take(3).joinToString() }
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
                         committed: Boolean = false): SessionSettings =
        (if (committed) persistent else repository).snapshot(availablePackages, directAvailable, source)
    fun report(ex: Exception) { mutableMessage.value = safeMessage(ex) }
}
