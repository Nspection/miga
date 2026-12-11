package org.miga.android

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.CompletableDeferred
import org.miga.android.update.UpdateCoordinator

class MigaViewModel(application: Application) : AndroidViewModel(application) {
    private val repository = SettingsRepository(DataStoreSettings(application), KeystoreSecretStore(application)) {
        VpnState.status.value.phase in setOf(Phase.PREPARING, Phase.STARTING, Phase.RUNNING, Phase.PARTIAL,
            Phase.NO_RESPONSE, Phase.REPLIED, Phase.LEGACY_REPLY, Phase.NETWORK_LOST, Phase.WAITING, Phase.RETRYING, Phase.BUSY, Phase.STOPPING)
    }
    private val mutableSettings = MutableStateFlow<SavedSettings?>(null)
    val settings = mutableSettings.asStateFlow()
    private val mutableLists = MutableStateFlow<RoutingLists?>(null)
    val lists = mutableLists.asStateFlow()
    private val mutableListsUnavailable = MutableStateFlow(false)
    val listsUnavailable = mutableListsUnavailable.asStateFlow()
    private val mutableListConflicts = MutableStateFlow<List<ListConflict>?>(null)
    val listConflicts = mutableListConflicts.asStateFlow()
    private val mutableMessage = MutableStateFlow("Loading settings")
    val message = mutableMessage.asStateFlow()
    val status = VpnState.status
    /** Signed-manifest updater shown in the About card. */
    internal val update = UpdateCoordinator(application, viewModelScope)

    init {
        // MIGA-1 (D8): due at process start and every 24 h while the process is alive.
        update.startAutomaticChecks()
    }
    internal val startCoordinator = StartCoordinator()
    internal var queuedRequestId: Long? = null
    internal var preparedSettings: SessionSettings? = null
    internal var incomingAdminInvitation: AdminInvitation? = null

    init { viewModelScope.launch {
        try {
            mutableSettings.value = repository.load()
            mutableLists.value = repository.library
            mutableListsUnavailable.value = repository.libraryUnavailable
            mutableMessage.value = repository.lastNotice.orEmpty()
        }
        catch (ex: CancellationException) { throw ex }
        catch (ex: Exception) { mutableMessage.value = safeMessage(ex) }
    } }

    private fun safeMessage(ex: Exception): String = when (ex) {
        is org.json.JSONException -> "Server configuration is invalid"
        is SettingsCorrupt, is SecretUnavailable, is IllegalArgumentException, is IllegalStateException ->
            ex.message ?: "Operation failed"
        else -> "Settings could not be saved or loaded (${ex.javaClass.simpleName})"
    }

    fun importInvitation(id: String?, name: String, value: String, onSuccess: () -> Unit, onFailure: (String) -> Unit) {
        change(onSuccess, onFailure) {
            val invitation = parseServerQr(value.trim())
            repository.saveProfile(id, name, invitation.address, invitation.firstPort.toString(),
                invitation.lastPort.toString(), InvitationSecret(invitation.invitation), firstInvitation = true)
        }
    }

    fun renameProfile(id: String, name: String, address: String, onSuccess: () -> Unit, onFailure: (String) -> Unit) =
        change(onSuccess, onFailure) { repository.renameProfile(id, name, address) }

    internal suspend fun vpnIdentities(profiles: List<ServerProfile>): Map<String, VpnIdentity> =
        profiles.filterNot { it.requiresInvitation }.associate { it.id to checkNotNull(repository.invitationIdentity(it.id)) }

    private val pendingDevices = application.getSharedPreferences("pending_device_issuance", 0)
    private val pendingSecrets = KeystoreSecretStore(application)
    private fun key(identity: VpnIdentity) = identity.host + "/" + identity.publicKey
    internal fun pendingDevice(identity: VpnIdentity) = pendingDevices.getString(key(identity), null)

    internal suspend fun portTargets(update: PortUpdate) = repository.portTargets(update)

    internal suspend fun applyPorts(profileId: String, update: PortUpdate) {
        mutableSettings.value = repository.applyPorts(profileId, update)
    }

    internal suspend fun loginPolicyKey(id: String) = repository.loginPolicyKey(id)

    internal suspend fun deviceInvitation(identity: VpnIdentity, connection: VpsAccess.Connection?): ServerQr {
        val previous = pendingDevice(identity)
        val request = previous ?: java.util.UUID.randomUUID().toString().also {
            check(connection?.connected == true && connection.ready)
            check(pendingDevices.edit().putString(key(identity), it).commit()) { "Не удалось сохранить запрос выдачи" }
        }
        val cached = try { pendingSecrets.get(request) } catch (_: SecretUnavailable) { null }
        val qr = if (cached == null) {
            check(connection?.connected == true && connection.identity == identity && connection.ready) { "Для продолжения подключитесь к этому VPS" }
            connection.issue(request.replace("-", "")).also { pendingSecrets.put(request, InvitationSecret(it.invitation)) }
        } else parseServerQr(cached.invitation)
        check(VpnIdentity(qr.address, qr.publicKey) == identity) { "Приглашение относится к другому VPS" }
        return qr
    }

    internal suspend fun importDevice(name: String, qr: ServerQr) {
        val identity = VpnIdentity(qr.address, qr.publicKey)
        val request = checkNotNull(pendingDevice(identity))
        mutableSettings.value = repository.saveProfile(null, name, qr.address, qr.firstPort.toString(),
            qr.lastPort.toString(), InvitationSecret(qr.invitation), firstInvitation = true, deviceRequest = request)
        finishDevice(identity)
    }

    internal suspend fun finishDevice(identity: VpnIdentity) {
        val request = pendingDevice(identity) ?: return
        pendingSecrets.delete(request)
        check(pendingDevices.edit().remove(key(identity)).commit()) { "Не удалось завершить выдачу" }
    }

    internal suspend fun administers(id: String): Boolean {
        val known = VpsAccess.confirmed(getApplication())
        if (known.isEmpty()) return false
        return repository.invitationIdentity(id) in known
    }

    internal suspend fun deleteConnection(id: String) {
        // A crash can leave a committed device profile with an outstanding receipt.
        // Ordinary local deletion must still work when the invitation secret is unavailable.
        pendingDevices.all.entries.firstOrNull { it.value == id }?.let { entry ->
            pendingSecrets.delete(id)
            check(pendingDevices.edit().remove(entry.key).commit()) { "Не удалось завершить выдачу" }
        }
        val updated = repository.deleteConnection(id) {
            val service = MigaVpnService.current
            VpnState.appliedState.value != null && service != null && !service.usesProfile(id)
        }
        val raw = getApplication<Application>().getSharedPreferences("route_input", 0).edit()
        RouteTab.entries.forEach { raw.remove("$id/${it.name}") }
        raw.apply()
        MigaVpnService.current?.forgetUnusedProfile(id)
        mutableSettings.value = updated
    }
    fun setFullMode(enabled: Boolean) = change { repository.setFullMode(enabled) }
    fun setFullProfile(id: String) = change { repository.setFullProfile(id) }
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

    // ===== Named routing lists =====
    // Every wrapper follows change {}: one suspend call, then settings and lists are published.
    // Gates 1-3 publish conflicts instead of an error; the screen shows the A7/W7 dialog.

    fun switchRoutesMode(mode: RoutesMode, onFailure: (String) -> Unit = {}) =
        changeLists(onFailure = onFailure) { repository.switchRoutesMode(mode) }
    fun createList(name: String, onCreated: (String) -> Unit = {}, onFailure: (String) -> Unit = {}) =
        changeLists(onSuccess = { update -> update.createdListId?.let(onCreated) }, onFailure = onFailure) {
            repository.createList(name)
        }
    fun renameList(id: String, name: String) = changeLists { repository.renameList(id, name) }
    fun deleteList(id: String) = changeLists { repository.deleteList(id) }
    fun clearList(id: String) = changeLists { repository.clearList(id) }
    fun setListEnabled(id: String, enabled: Boolean, fix: ListConflictFix? = null) =
        changeLists { repository.setListEnabled(id, enabled, fix) }
    fun setListServer(id: String, serverId: String?, fix: ListConflictFix? = null) =
        changeLists { repository.setListServer(id, serverId, fix) }
    internal fun setListServer(id: String, serverId: String?, fixes: List<ListConflictFix>,
                               onDone: (ListUpdate) -> Unit = {}) =
        changeLists(onSuccess = onDone) { repository.setListServer(id, serverId, fixes) }
    internal fun addListEntries(id: String, tab: RouteTab, values: Set<String>, skipConflicting: Boolean = false,
                                onDone: (ListUpdate) -> Unit = {}) =
        changeLists(onSuccess = onDone) { repository.addListEntries(id, tab, values, skipConflicting) }
    internal fun removeListEntries(id: String, tab: RouteTab, values: Set<String>) =
        changeLists { repository.removeListEntries(id, tab, values) }
    internal fun replaceListEntry(id: String, tab: RouteTab, old: String, new: String,
                                  skipConflicting: Boolean = false, onDone: (ListUpdate) -> Unit = {}) =
        changeLists(onSuccess = onDone) {
            val update = repository.replaceListEntry(id, tab, old, new)
            if (!skipConflicting || update.conflicts.isEmpty()) return@changeLists update
            // "Remove common" retries by keeping the old rule when the replacement itself conflicts.
            ListUpdate(update.settings, update.lists)
        }
    fun replaceListHosts(id: String, hosts: List<String>, skipConflicting: Boolean = false,
                         onDone: (ListUpdate) -> Unit = {}) =
        changeLists(onSuccess = onDone) { repository.replaceListHosts(id, hosts, skipConflicting) }
    fun clearListConflicts() { mutableListConflicts.value = null }

    private fun changeLists(onSuccess: (ListUpdate) -> Unit = {}, onFailure: (String) -> Unit = {},
                            action: suspend () -> ListUpdate) {
        if (mutableSettings.value == null) return
        viewModelScope.launch {
            try {
                val update = action()
                currentCoroutineContext().ensureActive()
                mutableSettings.value = update.settings
                mutableLists.value = update.lists
                mutableListsUnavailable.value = repository.libraryUnavailable
                mutableListConflicts.value = update.conflicts.ifEmpty { null }
                mutableMessage.value = if (update.conflicts.isEmpty()) "Saved" else ""
                onSuccess(update)
            } catch (ex: CancellationException) { throw ex }
            catch (ex: Exception) { val reason = safeMessage(ex); mutableMessage.value = reason; onFailure(reason) }
        }
    }

    internal suspend fun configureRouting(profile: String?, full: Boolean) {
        mutableSettings.value = repository.configureRouting(profile, full)
    }

    internal suspend fun confirmMode(mode: FullPreferences): ModeCommit {
        val commit = confirmModeCommit(repository, mode)
        if (commit !is ModeCommit.Committed) return commit
        // confirmMode only changes the mode field, so the open document is a valid fallback when
        // the store committed but cannot be re-read right now.
        val settings = commit.settings ?: mutableSettings.value?.copy(full = mode)
        if (settings != null) mutableSettings.value = settings
        return ModeCommit.Committed(settings)
    }

    internal fun editRules(profile: String, type: RouteTab, values: Set<String>, add: Boolean,
                           success: () -> Unit, failure: (String) -> Unit, approved: Map<String, String> = emptyMap()) =
        change(success, failure) { repository.editRules(profile, type, values, add, approved) }

    internal suspend fun exportInvitation(id: String) = repository.exportInvitation(id)
    internal var pendingPackageExport: ByteArray? = null
    internal suspend fun exportPackage(ids: Set<String>, access: Set<String>) = repository.exportPackage(ids, access)
    internal suspend fun requestPackageExport(ids: Set<String>, access: Set<String>, listsConfirmed: Boolean = false) =
        repository.requestExport(ids, access, listsConfirmed)
    internal suspend fun suggestPackageTargets(pack: UserPackage) = repository.suggestPackageTargets(pack)
    internal suspend fun previewPackage(pack: UserPackage, replace: Boolean, routing: Boolean,
        targets: Map<String, ImportTarget>? = null) = repository.previewPackage(pack, replace, routing, targets)
    internal fun applyPackage(preview: PackagePreview, success: () -> Unit, failure: (String) -> Unit) =
        change(success, failure) { repository.applyPackage(preview) }

    private fun change(onSuccess: () -> Unit = {}, onFailure: (String) -> Unit = {},
                       action: suspend () -> SavedSettings) {
        if (mutableSettings.value == null) return
        viewModelScope.launch {
            try {
                val updated = action()
                currentCoroutineContext().ensureActive()
                mutableSettings.value = updated
                mutableMessage.value = "Saved"
                onSuccess()
            } catch (ex: CancellationException) { throw ex }
            catch (ex: Exception) { val reason = safeMessage(ex); mutableMessage.value = reason; onFailure(reason) }
        }
    }

    suspend fun snapshot(availablePackages: Set<String>, source: SavedSettings? = null): SessionSettings =
        repository.snapshot(availablePackages, DirectSupport.available(getApplication()), source)

    internal suspend fun snapshotConfirmed(availablePackages: Set<String>, source: SavedSettings,
                                           confirmedLists: RoutingLists?): SessionSettings =
        repository.snapshotConfirmed(source, availablePackages, DirectSupport.available(getApplication()), confirmedLists)
    fun report(ex: Exception) { mutableMessage.value = safeMessage(ex) }
}
