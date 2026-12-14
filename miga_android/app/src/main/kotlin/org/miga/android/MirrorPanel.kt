@file:OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)

package org.miga.android

import android.content.Context
import android.content.ContextWrapper
import android.net.Uri
import android.app.Activity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import androidx.lifecycle.viewmodel.compose.viewModel
import kotlinx.coroutines.*
import org.json.JSONObject
import org.miga.android.update.UpdateDefaults
import org.miga.android.update.UpdateOrigin
import java.util.UUID
import kotlin.properties.ReadWriteProperty
import kotlin.reflect.KProperty

internal fun siteArguments(origin: String, mode: String?, lightCheck: Boolean = false,
                           channel: String? = null, replaceLegacy: Boolean = false,
                           folder: String? = null): List<String> {
    val url = requireNotNull(UpdateOrigin.normalizeOrNull(origin))
    require(mode == null || mode == "light" || mode == "full")
    require(!lightCheck || mode == null)
    require(channel == null || mode != null && channel in setOf("qa", "stable"))
    require(!replaceLegacy || mode != null)
    require(folder == null || channel != null && validSiteStage(folder))
    return if (mode == null) listOf("site-preflight", "--origin", url, "--json") +
        (if (lightCheck) listOf("--mode", "light") else emptyList())
        else listOf("site-mode", "--origin", url, "--mode", mode, "--json") +
            (if (channel != null) listOf("--channel", channel) else emptyList()) +
            (if (replaceLegacy) listOf("--replace-legacy") else emptyList()) +
            (if (folder != null) listOf("--folder", folder) else emptyList())
}

internal fun mirrorArguments(body: JSONObject): List<String> {
    val origin = requireNotNull(UpdateOrigin.normalizeOrNull(body.getString("origin")))
    val channel = body.getString("channel")
    require(channel == "qa" || channel == "stable")
    return listOf("sync", "--origin", origin, "--channel", channel, "--upstream", UpdateDefaults.OFFICIAL_ORIGIN)
}

internal enum class MirrorPage { SUMMARY, SETTINGS }
internal enum class MirrorTab { SITE, UPDATES, OWNER, ADVANCED }
internal enum class OwnerPurpose { FIRST_SETUP, FIRST_APPLY }

internal data class OwnerDialog(
    val purpose: OwnerPurpose,
    val origin: String,
    val login: String,
    val password: String,
    val request: String,
    val fromReplace: Boolean = false,
    val show: Boolean = false,
    val busy: Boolean = false,
    val loginError: String? = null,
    val passwordError: String? = null,
    val availabilityError: String? = null,
)

internal data class SiteUpdateResult(val title: String, val message: String, val error: Boolean)

/**
 * Hoisted state and operations of the site management panel. This is a ViewModel, so rotation
 * and Activity recreation keep the whole panel state and any in-flight operation. Non-secret
 * form fields are also written to SavedStateHandle; passwords and pending owner credentials
 * are only ever held in memory in this ViewModel.
 */
internal class MirrorController(private val savedState: SavedStateHandle) : ViewModel() {
    private var boundContext: Context? = null
    private var boundConnection: VpsAccess.Connection? = null
    private var boundIdentity by mutableStateOf<VpnIdentity?>(null)
    private var boundJournal: SiteSyncJournal? = null
    private var boundSync: MirrorSync? = null
    private val context get() = boundContext ?: error("MirrorController is not bound")
    private val connection get() = boundConnection ?: error("MirrorController is not bound")
    private val identity get() = boundIdentity ?: error("MirrorController is not bound")
    private val journal get() = boundJournal ?: error("MirrorController is not bound")
    private val sync get() = boundSync ?: error("MirrorController is not bound")
    private val scope get() = scopeOverride ?: viewModelScope
    val host get() = boundIdentity?.host.orEmpty()

    private fun <T> saved(key: String, default: T): ReadWriteProperty<Any?, T> {
        val live = mutableStateOf(savedState.get<T>(key) ?: default)
        return object : ReadWriteProperty<Any?, T> {
            override fun getValue(thisRef: Any?, property: KProperty<*>): T = live.value
            override fun setValue(thisRef: Any?, property: KProperty<*>, value: T) {
                live.value = value
                if (value == null) removeKey(key) else savedState[key] = value
            }
        }
    }

    private fun removeKey(key: String) {
        savedState.remove<Any?>(key)
    }

    /** Test seam: allows JVM tests to run guarded tasks without an Android main dispatcher. */
    internal var scopeOverride: CoroutineScope? = null

    private fun <T : Enum<T>> savedEnum(key: String, fallback: T, parse: (String) -> T?): ReadWriteProperty<Any?, T> {
        val initial = savedState.get<String>(key)?.let(parse) ?: fallback
        val live = mutableStateOf(initial)
        return object : ReadWriteProperty<Any?, T> {
            override fun getValue(thisRef: Any?, property: KProperty<*>): T = live.value
            override fun setValue(thisRef: Any?, property: KProperty<*>, value: T) {
                live.value = value
                savedState[key] = value.name
            }
        }
    }

    private fun readPanel(): SitePanelState {
        val reply = savedState.get<String>("mirror.panel.reply")?.let {
            runCatching { JSONObject(it) }.getOrNull()
        }
        val httpsState = savedState.get<String>("mirror.panel.https.state").orEmpty()
        val https = if (httpsState.isNotEmpty()) {
            SiteHttpsStatus(httpsState, savedState.get<String>("mirror.panel.https.until"),
                savedState.get<Int>("mirror.panel.https.days") ?: -1)
        } else null
        return SitePanelState(
            reply = reply,
            statusText = savedState.get<String>("mirror.panel.status") ?: "Проверяем состояние сайта…",
            https = https,
            syncResult = savedState.get<String>("mirror.panel.sync"),
        )
    }

    private val panelLive = mutableStateOf(readPanel())
    var panel: SitePanelState
        get() = panelLive.value
        set(value) {
            panelLive.value = value
            val reply = value.reply
            if (reply == null) removeKey("mirror.panel.reply") else savedState["mirror.panel.reply"] = reply.toString()
            savedState["mirror.panel.status"] = value.statusText
            val syncResult = value.syncResult
            if (syncResult == null) removeKey("mirror.panel.sync") else savedState["mirror.panel.sync"] = syncResult
            val https = value.https
            if (https != null && https.state.isNotEmpty()) {
                savedState["mirror.panel.https.state"] = https.state
                val until = https.expiresAt
                if (until == null) removeKey("mirror.panel.https.until") else savedState["mirror.panel.https.until"] = until
                savedState["mirror.panel.https.days"] = https.daysLeft
            } else {
                removeKey("mirror.panel.https.state")
                removeKey("mirror.panel.https.until")
                removeKey("mirror.panel.https.days")
            }
        }

    private fun readFolder(): SiteFolder? {
        val msiName = savedState.get<String>("mirror.folder.msi.name") ?: return null
        val msiUri = savedState.get<String>("mirror.folder.msi.uri") ?: return null
        val apkName = savedState.get<String>("mirror.folder.apk.name") ?: return null
        val apkUri = savedState.get<String>("mirror.folder.apk.uri") ?: return null
        return runCatching {
            SiteFolder(SiteDocument(msiName, Uri.parse(msiUri)), SiteDocument(apkName, Uri.parse(apkUri)))
        }.getOrNull()
    }

    private val folderLive = mutableStateOf(readFolder())
    var folder: SiteFolder?
        get() = folderLive.value
        set(value) {
            folderLive.value = value
            if (value == null) {
                listOf("mirror.folder.msi.name", "mirror.folder.msi.uri",
                    "mirror.folder.apk.name", "mirror.folder.apk.uri").forEach { removeKey(it) }
            } else {
                savedState["mirror.folder.msi.name"] = value.msi.name
                savedState["mirror.folder.msi.uri"] = value.msi.uri.toString()
                savedState["mirror.folder.apk.name"] = value.apk.name
                savedState["mirror.folder.apk.uri"] = value.apk.uri.toString()
            }
        }

    private val reportLive = mutableStateOf(savedState.get<String>("mirror.report")?.let {
        runCatching { JSONObject(it) }.getOrNull()
    })
    var report: JSONObject?
        get() = reportLive.value
        set(value) {
            reportLive.value = value
            if (value == null) removeKey("mirror.report") else savedState["mirror.report"] = value.toString()
        }

    var opened by saved("mirror.opened", false)
    var page by savedEnum("mirror.page", MirrorPage.SUMMARY) { runCatching { MirrorPage.valueOf(it) }.getOrNull() }
    var tab by savedEnum("mirror.tab", MirrorTab.SITE) { runCatching { MirrorTab.valueOf(it) }.getOrNull() }
    var pending by mutableStateOf<PendingSiteSync?>(null)
    var action by saved<String?>("mirror.action", null)
    var task by mutableStateOf<Job?>(null)
    var log by mutableStateOf("")
    var notice by saved("mirror.notice", "")
    var stableMissing by saved("mirror.stableMissing", false)
    var ready by mutableStateOf(false)
    var missingTool by saved("mirror.missingTool", false)
    var domain by saved("mirror.domain", "")
    var lightCheck by saved("mirror.lightCheck", false)
    var sourceFolder by saved("mirror.sourceFolder", false)
    var chosenChannel by saved<String?>("mirror.chosenChannel", null)
    var lightSite by saved("mirror.lightSite", false)
    var waitingAccess by mutableStateOf<SiteAccess?>(null)
    var access by mutableStateOf<SiteAccess?>(null)
    var existingLogin by saved("mirror.existingLogin", "")
    var showDetails by saved("mirror.showDetails", false)
    var domainEdited by saved("mirror.domainEdited", false)
    var typeEdited by saved("mirror.typeEdited", false)
    var sourceEdited by saved("mirror.sourceEdited", false)

    var ownerDialog by mutableStateOf<OwnerDialog?>(null)
    var ownerWasReset by mutableStateOf(false)
    var ownerShowPassword by mutableStateOf(false)
    var ownerCloseWarning by mutableStateOf(false)
    var ownerCopyStatus by mutableStateOf<String?>(null)
    var ownerSecretNotice by saved<String?>("mirror.ownerSecretNotice", null)
    private var closePanelAfterOwner by mutableStateOf(false)

    var updateCheck by mutableStateOf(SiteUpdateCheck())
    private var updateCheckJob: Job? = null
    private var updateCheckGeneration = 0
    private var generation = 0
    private var needsResume = false
    var updateConfirm by mutableStateOf<SiteUpdateCheck?>(null)
    var siteUpdateProgress by mutableStateOf(false)
    var progressTitle by mutableStateOf("Обновляем сайт…")
    var siteUpdateResult by mutableStateOf<SiteUpdateResult?>(null)
    var adminService by mutableStateOf<Boolean?>(null)
    var runtimeError by saved<String?>("mirror.runtimeError", null)

    fun bind(context: Context, connection: VpsAccess.Connection, identity: VpnIdentity,
             journal: SiteSyncJournal, sync: MirrorSync) {
        val fresh = boundIdentity == null
        boundContext = context
        boundConnection = connection
        boundIdentity = identity
        boundJournal = journal
        boundSync = sync
        if (task == null && ((fresh && opened && !ready) || (needsResume && opened))) {
            // A restored (process death) or returned-to panel refreshes the server state.
            needsResume = false
            run("status")
        }
        applyPendingSecretNotice()
    }

    /** Shows the non-secret notice about the password cleared when the panel was left. */
    internal fun applyPendingSecretNotice() {
        val text = ownerSecretNotice ?: return
        ownerSecretNotice = null
        notice = text
    }

    /** Applies `status.runtime_error`; a status without it clears the previous error. */
    internal fun applyStatusRuntimeError(status: JSONObject?) {
        runtimeError = siteRuntimeError(status)
    }

    private fun hasOwnerSecret(): Boolean =
        access != null || waitingAccess != null || ownerDialog?.password?.isNotEmpty() == true

    /**
     * Called when the panel leaves the composition without a configuration change
     * (navigation, another card, removed SSH card). Rotation keeps this ViewModel and its
     * in-flight operation; leaving the screen must not keep passwords in memory.
     */
    fun onPanelLeft() {
        val hadAccess = access != null || waitingAccess != null
        val hadDialogPassword = ownerDialog?.password?.isNotEmpty() == true
        if (hadAccess) {
            ownerSecretNotice = "Пароль владельца очищен при уходе с экрана; получите доступ заново."
        } else if (hadDialogPassword) {
            ownerSecretNotice = "Пароль владельца очищен при уходе с экрана. Создание сайта нужно начать заново."
        } else {
            ownerSecretNotice = null
        }
        generation++
        updateCheckGeneration++
        task?.cancel()
        task = null
        updateCheckJob?.cancel()
        updateCheckJob = null
        updateCheck = SiteUpdateCheck()
        updateConfirm = null
        siteUpdateProgress = false
        siteUpdateResult = null
        ownerDialog = null
        access = null
        waitingAccess = null
        ownerShowPassword = false
        ownerCloseWarning = false
        ownerCopyStatus = null
        closePanelAfterOwner = false
        notice = ""
        needsResume = opened
        ready = false
    }

    override fun onCleared() {
        generation++
        updateCheckGeneration++
        updateCheckJob?.cancel()
        task?.cancel()
        access = null
        waitingAccess = null
        ownerDialog = null
        super.onCleared()
    }

    val reply get() = panel.reply
    val configured get() = reply?.opt("configured") == true
    val legacy get() = reply?.opt("legacy_site") == true
    val installing get() = !configured || legacy
    val enabled get() = reply?.opt("enabled") == true
    // `site_setup_v2` was introduced before site-update/site-owner-check. Old b53dc4e
    // modules advertise it without the new capabilities, so only the new marker (and a
    // current portal schema) makes the module modern.
    val modern get() = siteModuleModern(reply)
    val supported get() = reply?.opt("github_supported") == true
    val origin get() = reply?.siteOrigin().orEmpty()
    val links get() = siteLinks(reply)
    val full get() = reply?.optString("site_mode") == "full"
    val channel get() = reply?.optString("channel").orEmpty()
    val source get() = reply?.opt("source") as? String
    val selectedChannel get() = siteChannel(reply, chosenChannel, BuildConfig.UPDATE_CHANNEL)
    val planAddress get() = UpdateOrigin.normalizeOrNull(domain).orEmpty()
    val siteAddress get() = origin.ifBlank {
        if (!configured && (reply?.opt("origin") as? String).isNullOrBlank()) publicSiteOrigin(host).orEmpty() else ""
    }
    val canChange get() = ready && pending == null && task == null

    fun togglePanel() {
        if (!opened) {
            opened = true
            page = MirrorPage.SUMMARY
            if (task != null) needsResume = true else run("status")
        } else {
            if (hasOwnerSecret()) {
                closePanelAfterOwner = true
                ownerCloseWarning = true
            } else closePanel()
        }
    }

    private fun closePanel() {
        generation++
        updateCheckGeneration++
        opened = false
        page = MirrorPage.SUMMARY
        ownerDialog = null
        ownerCloseWarning = false
        ownerShowPassword = false
        access = null
        waitingAccess = null
        report = null
        notice = ""
        task?.cancel()
        task = null
        updateCheckJob?.cancel()
        updateCheckJob = null
        updateCheck = SiteUpdateCheck()
        updateConfirm = null
        siteUpdateProgress = false
        siteUpdateResult = null
        ready = false
    }

    fun selectTab(value: MirrorTab) {
        tab = value
        if (value == MirrorTab.OWNER && full && configured && supported && existingLogin.isBlank() && canChange) {
            run("ownerLogin")
        }
    }

    fun openOwnerTab() {
        page = MirrorPage.SETTINGS
        selectTab(MirrorTab.OWNER)
    }

    fun startSetup() {
        if (task != null) return
        if (legacy) action = "setup" else run("setup")
    }

    fun requestApply() {
        if (task != null) return
        if (installing) startSetup() else run("applyPreflight")
    }

    fun requestOwnerLogin() {
        if (task != null || !full || !configured || !supported) return
        if (existingLogin.isBlank()) run("ownerLogin")
    }

    fun copyValue(value: String, secret: Boolean = false, success: String = "Скопировано") {
        notice = if (copySiteValue(context, value, secret)) success else "Копирование недоступно."
    }

    fun copyLink(value: String?) {
        if (value.isNullOrBlank()) return
        notice = if (copySiteValue(context, value)) "Ссылка скопирована" else "Копирование недоступно."
    }

    fun copyOwner(value: String, secret: Boolean) {
        ownerCopyStatus = if (copySiteValue(context, value, secret)) "Скопировано" else "Не удалось скопировать."
    }

    fun checkUpdateNow() {
        if (!opened) return
        scheduleUpdateCheck()
    }

    private fun scheduleUpdateCheck() {
        updateCheckJob?.cancel()
        updateCheckJob = null
        val checkToken = ++updateCheckGeneration
        val current = reply
        val isConfigured = current?.opt("configured") == true
        val isLegacy = current?.opt("legacy_site") == true
        val targetOrigin = current?.siteOrigin()
        val targetChannel = siteChannel(current, null, BuildConfig.UPDATE_CHANNEL)
        if (current == null) {
            updateCheck = SiteUpdateCheck()
            return
        }
        // The component check applies to new/legacy sites too: an old module without
        // site-update/site-owner-check must offer the update before the owner is chosen.
        if (siteComponentsOutdated(current)) {
            updateCheck = componentsOutdatedCheck(current, targetChannel)
            return
        }
        if (!isConfigured || isLegacy || targetOrigin == null) {
            updateCheck = SiteUpdateCheck()
            return
        }
        val published = siteReleaseRef(current)
        updateCheck = SiteUpdateCheck(SiteUpdateState.CHECKING, targetOrigin, targetChannel, published)
        val job = scope.launch {
            val parsed = try {
                val raw = withContext(Dispatchers.IO) {
                    connection.checkSiteUpdate(identity, targetOrigin, targetChannel)
                }
                parseSiteUpdateCheck(raw, targetOrigin, targetChannel, published)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: AdminCommandFailure) {
                SiteUpdateCheck(SiteUpdateState.ERROR, targetOrigin, targetChannel, published,
                    errorCode = failure.reason)
            } catch (_: Exception) {
                SiteUpdateCheck(SiteUpdateState.ERROR, targetOrigin, targetChannel, published,
                    errorCode = "check_failed", detail = "Не удалось связаться с VPS")
            }
            if (checkToken == updateCheckGeneration && stillCurrentSite(targetOrigin, targetChannel)) {
                updateCheck = parsed
            }
        }
        updateCheckJob = job
    }

    private fun stillCurrentSite(targetOrigin: String, targetChannel: String): Boolean {
        val current = reply ?: return false
        return current.opt("configured") == true && current.opt("legacy_site") != true &&
            current.siteOrigin() == targetOrigin &&
            siteChannel(current, null, BuildConfig.UPDATE_CHANNEL) == targetChannel
    }

    fun requestSiteUpdate(check: SiteUpdateCheck) {
        if (check.state != SiteUpdateState.UPDATE_AVAILABLE && check.state != SiteUpdateState.NOT_PUBLISHED) return
        updateConfirm = check
    }

    fun confirmSiteUpdate() {
        val check = updateConfirm ?: return
        if (task != null) return
        updateConfirm = null
        startTask("site-update") { performSiteUpdate(check) }
    }

    fun confirmAction(operation: String) {
        when (operation) {
            "apply-full", "apply-light" -> run("apply")
            else -> run(operation)
        }
    }

    private suspend fun refresh() {
        ready = false
        val saved = withContext(Dispatchers.IO) { journal.read() }
        if (pending != saved) log = ""
        pending = saved
        val status = try {
            connection.site(identity, "status")
        } catch (failure: AdminCommandFailure) {
            if (failure.reason != "missing_tool") throw failure
            missingTool = true
            panel = SitePanelState(statusText = "Модуль сайта не установлен на этом VPS.")
            runtimeError = null
            if (domain.isBlank()) domain = publicSiteOrigin(identity.host).orEmpty()
            ready = true
            updateCheck = SiteUpdateCheck()
            return
        }
        missingTool = false
        panel = panel.refreshed(status)
        // Parsed on every successful status: a later status without runtime_error clears it.
        applyStatusRuntimeError(status)
        waitingAccess?.let {
            if (it.confirmedBy(status)) {
                access = it
                waitingAccess = null
                ownerShowPassword = false
                ownerCloseWarning = false
                ownerCopyStatus = null
            }
        }
        if (domain.isBlank() || (status.opt("configured") == true && !domainEdited)) {
            domain = status.siteOrigin().orEmpty().ifBlank {
                if (status.opt("configured") == false && (status.opt("origin") as? String).isNullOrBlank())
                    publicSiteOrigin(identity.host).orEmpty() else ""
            }
        }
        if (!typeEdited && status.opt("configured") == true) lightSite = status.optString("site_mode") != "full"
        if (!sourceEdited && status.opt("configured") == true) sourceFolder = status.opt("source") == "folder"
        ready = true
        scheduleUpdateCheck()
    }

    /** Old modules (no site-update/site-owner-check or outdated portal schema) must be
     * updated before owner selection, owner check, publication or type changes. */
    private suspend fun ensureCurrentModule() {
        if (modern) return
        notice = "Обновляем модуль сайта без перезапуска VPN…"
        connection.updateSiteTool(context, identity)
        refresh()
    }

    /**
     * Publication/check entry must not use a full portal whose PHP components are still on
     * an old schema (github --scheduled publishes). Update the module, then apply the
     * ownerless site-mode with the current origin/type/channel, and block if still incomplete.
     */
    private suspend fun ensureComponentsForPublication() {
        val current = reply ?: return
        when (sitePublicationReadiness(current)) {
            SitePublicationReadiness.READY -> return
            SitePublicationReadiness.NOT_CONFIGURED -> return
            SitePublicationReadiness.NEEDS_COMPONENTS -> Unit
        }
        notice = "Обновляем компоненты сайта без перезапуска VPN…"
        connection.updateSiteTool(context, identity)
        refresh()
        val status = reply
        if (status != null && status.opt("configured") == true && siteComponentsOutdated(status)) {
            val target = status.siteOrigin() ?: throw AdminCommandFailure("not_configured")
            val mode = if (status.optString("site_mode") == "full") "full" else "light"
            val targetChannel = siteChannel(status, null, BuildConfig.UPDATE_CHANNEL)
            notice = "Применяем компоненты сайта…"
            connection.applySiteMode(identity, target, mode, targetChannel)
            refresh()
        }
        val after = reply
        if (after != null && after.opt("configured") == true && siteComponentsOutdated(after)) {
            throw AdminCommandFailure("components_outdated")
        }
    }

    private suspend fun publish(site: String, releaseChannel: String, preview: Boolean = false, pair: SiteFolder? = null) {
        // Publication must never reuse an old module/runtime (N1).
        if (!preview) ensureComponentsForPublication()
        notice = if (pair == null) "Проверяем GitHub и подписи пакетов…" else "Отправляем MSI и APK для проверки подписей…"
        val result = connection.publishSite(context, identity, site, releaseChannel, preview, pair)
        if (preview) {
            notice = "Доступен выпуск ${result.getString("release")}. Публикация после применения."
            return
        }
        sourceEdited = false
        refresh()
        val published = checkNotNull(panel.reply)
        notice = publicationNotice(result, published, site, releaseChannel, pair != null)
        if (published.opt("source") == "folder" && pair != null) folder = null
    }

    private suspend fun performSetupFlow() {
        check(ready && pending == null && planAddress.isNotBlank() && installing)
        ensureCurrentModule()
        notice = "Проверяем сервер, адрес и порты…"
        val current = connection.site(identity, "status")
        val replace = confirmSiteTarget(panel.reply, current, planAddress)
        val conditions = connection.manageSite(identity, planAddress, lightCheck = lightSite)
        report = conditions
        if (conditions.opt("ready") != true) {
            notice = sitePreflightErrors(conditions)
            refresh()
            return
        }
        if (!lightSite && conditions.optBoolean("owner_required")) {
            openOwnerDialog(OwnerPurpose.FIRST_SETUP, planAddress, fromReplace = replace)
            return
        }
        performSetup(null)
    }

    private suspend fun performSetup(owner: SiteAccess?) {
        val target = planAddress
        val pair = if (sourceFolder) checkNotNull(folder) else null
        ensureCurrentModule()
        notice = "Проверяем сервер, адрес и порты…"
        val current = connection.site(identity, "status")
        val replace = confirmSiteTarget(panel.reply, current, target)
        waitingAccess = owner
        notice = if (pair == null) "Подготавливаем компоненты, проверяем подписи и подключаем сайт…"
        else "Отправляем MSI и APK, проверяем подписи и подключаем сайт…"
        val mode = if (lightSite) "light" else "full"
        val result = connection.setupSite(context, identity, target, mode, selectedChannel, replace, owner, pair)
        if (owner != null && result.opt("owner_created") == true) {
            access = owner
            waitingAccess = null
            ownerWasReset = false
            ownerShowPassword = false
            ownerCloseWarning = false
            ownerCopyStatus = null
        }
        notice = "Проверяем HTTPS и загрузки…"
        domainEdited = false
        typeEdited = false
        sourceEdited = false
        refresh()
        val published = checkNotNull(panel.reply)
        check(published.opt("site_mode") == mode)
        if (owner != null && access == null) waitingAccess = null
        notice = publicationNotice(result, published, target, selectedChannel, pair != null)
        if (pair != null && published.opt("source") == "folder") folder = null
    }

    private suspend fun performApplyPreflight() {
        check(ready && pending == null && planAddress.isNotBlank() && configured)
        ensureCurrentModule()
        notice = "Проверяем сервер, адрес и порты…"
        val conditions = connection.manageSite(identity, planAddress, lightCheck = lightSite)
        report = conditions
        if (conditions.opt("ready") != true) {
            notice = sitePreflightErrors(conditions)
            return
        }
        notice = ""
        action = if (lightSite) "apply-light" else "apply-full"
    }

    private suspend fun performApplyConfirmed() {
        check(ready && pending == null && planAddress.isNotBlank() && configured)
        ensureCurrentModule()
        val conditions = connection.manageSite(identity, planAddress, lightCheck = lightSite)
        report = conditions
        if (conditions.opt("ready") != true) {
            notice = sitePreflightErrors(conditions)
            refresh()
            return
        }
        if (!lightSite && conditions.optBoolean("owner_required")) {
            openOwnerDialog(OwnerPurpose.FIRST_APPLY, planAddress, fromReplace = false)
            return
        }
        performApply(null, if (lightSite) "light" else "full")
    }

    private suspend fun performApply(owner: SiteAccess?, mode: String) {
        val target = planAddress
        waitingAccess = owner
        val result = connection.manageSite(identity, target, mode, owner?.stdin(), lightCheck = false)
        if (owner != null && result.opt("owner_created") == true) {
            access = owner
            waitingAccess = null
            ownerWasReset = false
            ownerShowPassword = false
            ownerCloseWarning = false
            ownerCopyStatus = null
        }
        notice = "Сервер подтвердил изменение. Проверьте публикацию сайта."
        domainEdited = false
        typeEdited = false
        refresh()
        if (owner != null && access == null) {
            val published = panel.reply
            if (published != null && owner.confirmedBy(published)) {
                access = owner
                ownerWasReset = false
                ownerShowPassword = false
            }
            waitingAccess = null
        }
    }

    private fun openOwnerDialog(purpose: OwnerPurpose, targetOrigin: String, fromReplace: Boolean) {
        val generated = SiteAccess.generate()
        ownerWasReset = false
        ownerDialog = OwnerDialog(
            purpose = purpose, origin = targetOrigin, login = generated.login,
            password = generated.password, request = generated.request, fromReplace = fromReplace,
        )
        ownerCopyStatus = null
        ownerShowPassword = false
    }

    fun updateOwnerLogin(value: String) {
        ownerDialog = ownerDialog?.copy(login = value, loginError = null, availabilityError = null)
    }

    fun updateOwnerPassword(value: String) {
        ownerDialog = ownerDialog?.copy(password = value, passwordError = null)
    }

    fun toggleOwnerDialogShow() {
        ownerDialog = ownerDialog?.let { it.copy(show = !it.show) }
    }

    fun copyOwnerDialogPassword() {
        val password = ownerDialog?.password ?: return
        copyOwner(password, secret = true)
    }

    fun cancelOwnerDialog() {
        val dialog = ownerDialog ?: return
        if (dialog.busy) return
        ownerDialog = null
        ownerCopyStatus = null
        ownerCloseWarning = false
        notice = if (dialog.purpose == OwnerPurpose.FIRST_SETUP) "Создание сайта отменено." else "Изменение отменено."
    }

    fun submitOwner() {
        val dialog = ownerDialog ?: return
        if (dialog.busy || task != null) return
        val login = dialog.login.trim()
        val loginError = SiteOwnerRules.loginError(login)
        val passwordError = SiteOwnerRules.passwordError(dialog.password)
        if (loginError != null || passwordError != null) {
            ownerDialog = dialog.copy(login = login, loginError = loginError, passwordError = passwordError,
                availabilityError = null)
            return
        }
        ownerDialog = dialog.copy(login = login, loginError = null, passwordError = null,
            availabilityError = null, busy = true)
        startTask("ownerSubmit") {
            // A dialog opened from restored state must still update an old module before
            // calling the new site-owner-check command.
            try {
                ensureCurrentModule()
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: AdminCommandFailure) {
                ownerDialog = ownerDialog?.copy(busy = false,
                    availabilityError = "Не удалось обновить модуль сайта: ${siteFailure(failure.reason)}")
                return@startTask
            } catch (_: Exception) {
                ownerDialog = ownerDialog?.copy(busy = false,
                    availabilityError = "Не удалось обновить модуль сайта. Проверьте соединение и повторите.")
                return@startTask
            }
            val availability = try {
                connection.siteOwnerCheck(identity, dialog.origin, login)
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: AdminCommandFailure) {
                ownerDialog = ownerDialog?.copy(busy = false,
                    availabilityError = "Не удалось проверить логин: ${siteFailure(failure.reason)}")
                return@startTask
            } catch (_: Exception) {
                ownerDialog = ownerDialog?.copy(busy = false,
                    availabilityError = "Не удалось проверить логин. Проверьте соединение и повторите.")
                return@startTask
            }
            if (availability != "available") {
                ownerDialog = ownerDialog?.copy(busy = false, loginError = when (availability) {
                    "taken" -> "Этот логин уже занят. Выберите другой."
                    else -> SiteOwnerRules.loginError(login) ?: "Проверьте логин."
                })
                return@startTask
            }
            val credentials = SiteAccess.of(login, dialog.password, dialog.request)
            try {
                when (dialog.purpose) {
                    OwnerPurpose.FIRST_SETUP -> performSetup(credentials)
                    OwnerPurpose.FIRST_APPLY -> performApply(credentials, "full")
                }
                ownerDialog = null
                ownerCopyStatus = null
            } catch (failure: AdminCommandFailure) {
                waitingAccess = null
                // The owner was already created and its password is shown; a later status
                // refresh failure must not discard it as if it were a refusal.
                if (access != null) throw failure
                // The server refused the operation (or one of the credentials). Never keep
                // the secret in memory after an explicit refusal; keep the non-secret
                // address/login and ask for the password again with a fresh request id.
                val reason = siteFailure(failure.reason)
                ownerDialog = (ownerDialog ?: dialog).copy(
                    busy = false, password = "", passwordError = null,
                    request = UUID.randomUUID().toString().replace("-", ""),
                    loginError = when (failure.reason) {
                        "owner_taken" -> "Этот логин уже занят. Выберите другой."
                        "owner_invalid" -> "Проверьте логин и пароль владельца: логин 3–64 символа, пароль 12–72 байта."
                        else -> null
                    },
                    availabilityError = if (failure.reason == "owner_taken" || failure.reason == "owner_invalid")
                        null else "Сайт не изменён: $reason",
                )
                notice = reason
                ready = false
                runCatching { refresh() }.onFailure { if (it is CancellationException) throw it }
            }
        }
    }

    fun toggleOwnerShow() {
        ownerShowPassword = !ownerShowPassword
    }

    fun ownerWarnClose() {
        ownerCloseWarning = true
    }

    fun ownerStay() {
        ownerCloseWarning = false
        closePanelAfterOwner = false
    }

    fun ownerSaved() {
        access = null
        ownerShowPassword = false
        ownerCloseWarning = false
        closePanelAfterOwner = false
        ownerCopyStatus = null
        notice = "Данные владельца сохранены."
    }

    fun ownerForceClose() {
        access = null
        waitingAccess = null
        ownerDialog = null
        ownerShowPassword = false
        ownerCloseWarning = false
        ownerCopyStatus = null
        notice = "Пароль больше не показывается."
        if (closePanelAfterOwner) {
            closePanelAfterOwner = false
            closePanel()
        }
    }

    private fun surfaceRuntimeErrorAfterUpdate() {
        val code = runtimeError ?: return
        val text = siteRuntimeErrorText(code) ?: return
        val result = siteUpdateResult
        if (result == null || !result.error) {
            siteUpdateResult = SiteUpdateResult("Обновление выполнено с ошибкой службы сайта", text, error = true)
        }
        notice = text
    }

    private suspend fun performSiteUpdate(check: SiteUpdateCheck) {
        progressTitle = "Обновляем сайт…"
        siteUpdateProgress = true
        val targetOrigin = check.origin ?: origin
        val targetChannel = check.channel ?: siteChannel(reply, null, BuildConfig.UPDATE_CHANNEL)
        val expectedRelease = check.published?.release.orEmpty()
        val expectedSha = check.published?.manifestSha256.orEmpty()
        val published = check.published?.release ?: reply?.optString("release")?.takeIf { it.isNotBlank() }
        val currentPublication = if (published.isNullOrBlank()) "Текущая публикация не изменена; сайт продолжает работать."
        else "Текущая публикация $published (канал $targetChannel) не изменена; сайт продолжает работать."
        try {
            ensureComponentsForPublication()
            val result = connection.updateSite(identity, targetOrigin, targetChannel, expectedRelease, expectedSha)
            siteUpdateProgress = false
            if (result.opt("ok") == true) {
                val release = result.optString("release").takeIf { it.isNotBlank() } ?: check.latest?.release.orEmpty()
                if (result.opt("up_to_date") == true) {
                    siteUpdateResult = SiteUpdateResult(
                        "Сайт актуален",
                        "Опубликована $release (канал $targetChannel). Текущая публикация не изменена.",
                        error = false,
                    )
                    notice = "Сайт уже актуален: опубликована $release."
                } else {
                    siteUpdateResult = SiteUpdateResult(
                        "Сайт обновлён до $release",
                        "Опубликован выпуск $release (канал $targetChannel). Прямые ссылки на MSI и APK обновлены. " +
                            "Адрес, тип и канал сохранены, VPN не перезапускался." +
                            if (!enabled) " Сайт остаётся отключённым." else "",
                        error = false,
                    )
                    notice = "Сайт обновлён до $release."
                }
            } else {
                val code = result.optString("error").takeIf { it.isNotBlank() } ?: "site_update_failed"
                val detail = result.optString("detail").takeIf { it.isNotBlank() }
                val reason = siteUpdateFailureReason(code, detail)
                siteUpdateResult = SiteUpdateResult(
                    "Не удалось обновить сайт",
                    "$reason. $currentPublication",
                    error = true,
                )
                notice = "Не удалось обновить сайт: $reason"
            }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: AdminCommandFailure) {
            siteUpdateProgress = false
            val reason = siteUpdateFailureReason(failure.reason, null)
            siteUpdateResult = SiteUpdateResult(
                "Не удалось обновить сайт",
                "$reason. $currentPublication",
                error = true,
            )
            notice = "Не удалось обновить сайт: $reason"
        } catch (_: Exception) {
            siteUpdateProgress = false
            siteUpdateResult = SiteUpdateResult(
                "Не удалось обновить сайт",
                "Результат неизвестен. Проверьте состояние сайта и журнал перед повтором. $currentPublication",
                error = true,
            )
            notice = "Результат обновления сайта неизвестен. Проверьте состояние и журнал."
        }
        try {
            refresh()
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: AdminCommandFailure) {
            notice = siteFailure(failure.reason)
        } catch (_: Exception) {
            panel = panel.refreshFailed("Обновите состояние, проверьте настройки сайта и права SSH.")
        }
        surfaceRuntimeErrorAfterUpdate()
    }

    private suspend fun performComponentsUpdate() {
        progressTitle = "Обновляем компоненты сайта…"
        siteUpdateProgress = true
        try {
            notice = "Обновляем модуль сайта без перезапуска VPN…"
            connection.updateSiteTool(context, identity)
            val status = connection.site(identity, "status")
            if (status.opt("configured") != true) {
                // A new/legacy site has no portal to migrate yet; the module update is the
                // whole action. Creation/replacement will use the new module afterwards.
                siteUpdateProgress = false
                siteUpdateResult = SiteUpdateResult(
                    "Компоненты сайта обновлены",
                    "Модуль сайта обновлён. Сайт ещё не создан, поэтому переносить нечего. " +
                        "Владелец и пароль не изменялись, VPN не перезапускался.",
                    error = false,
                )
                notice = "Модуль сайта обновлён."
                try {
                    refresh()
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (failure: AdminCommandFailure) {
                    notice = siteFailure(failure.reason)
                } catch (_: Exception) {
                    panel = panel.refreshFailed("Обновите состояние, проверьте настройки сайта и права SSH.")
                }
                surfaceRuntimeErrorAfterUpdate()
                return
            }
            val target = status.siteOrigin() ?: throw AdminCommandFailure("not_configured")
            val mode = if (status.optString("site_mode") == "full") "full" else "light"
            val targetChannel = siteChannel(status, null, BuildConfig.UPDATE_CHANNEL)
            notice = "Применяем компоненты сайта…"
            connection.applySiteMode(identity, target, mode, targetChannel)
            siteUpdateProgress = false
            siteUpdateResult = SiteUpdateResult(
                "Компоненты сайта обновлены",
                "Модуль сайта и портал обновлены. Пользователи, 2FA, списки, настройки, адрес, канал и выпуск сохранены. " +
                    "Владелец и пароль не изменялись, VPN не перезапускался.",
                error = false,
            )
            notice = "Компоненты сайта обновлены."
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: AdminCommandFailure) {
            siteUpdateProgress = false
            val reason = siteFailure(failure.reason)
            siteUpdateResult = SiteUpdateResult("Не удалось обновить компоненты сайта", reason, error = true)
            notice = "Не удалось обновить компоненты сайта: $reason"
        } catch (_: Exception) {
            siteUpdateProgress = false
            siteUpdateResult = SiteUpdateResult(
                "Не удалось обновить компоненты сайта",
                "Операция не подтверждена. Проверьте состояние сайта и журнал.",
                error = true,
            )
            notice = "Результат обновления компонентов неизвестен. Проверьте состояние и журнал."
        }
        try {
            refresh()
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: AdminCommandFailure) {
            notice = siteFailure(failure.reason)
        } catch (_: Exception) {
            panel = panel.refreshFailed("Обновите состояние, проверьте настройки сайта и права SSH.")
        }
        surfaceRuntimeErrorAfterUpdate()
    }

    fun run(operation: String) {
        if (task != null) return
        notice = ""
        stableMissing = false
        startTask(operation) {
            when (operation) {
                "status" -> refresh()
                "setup" -> performSetupFlow()
                "applyPreflight" -> performApplyPreflight()
                "apply" -> performApplyConfirmed()
                "preview" -> publish(UpdateOrigin.normalizeOrNull(domain) ?: siteAddress, selectedChannel, preview = true)
                "check" -> {
                    if (!configured || legacy) throw AdminCommandFailure("not_configured")
                    ensureComponentsForPublication()
                    notice = "Проверяем GitHub и подписи пакетов…"
                    val result = connection.checkActiveSite(identity)
                    refresh()
                    notice = if (result.opt("skipped") == true) "Проверка пропущена. Состояние сайта изменилось."
                    else publicationNotice(result, checkNotNull(panel.reply), origin, channel, folder = false)
                }
                "github", "folder" -> {
                    if (!modern) {
                        ensureComponentsForPublication()
                        if (panel.reply?.siteOrigin() != origin || panel.reply?.opt("site_setup_v2") != true)
                            throw AdminCommandFailure("site_changed")
                    }
                    publish(origin, selectedChannel, pair = if (operation == "folder") checkNotNull(folder) else null)
                }
                "ownerLogin" -> existingLogin = connection.siteOwner(identity)
                "reset" -> {
                    if (existingLogin.isBlank()) existingLogin = connection.siteOwner(identity)
                    val generated = SiteAccess.generate(existingLogin)
                    waitingAccess = generated
                    connection.siteOwner(identity, generated)
                    notice = "Пароль владельца изменён."
                    // The server records owner_request_id, so a fresh status confirms the
                    // password change; keep the generated password if the refresh fails.
                    runCatching { refresh() }.onFailure {
                        if (it is CancellationException) throw it
                    }
                    if (access == null) access = generated
                    waitingAccess = null
                    ownerWasReset = true
                    ownerShowPassword = false
                    ownerCloseWarning = false
                    ownerCopyStatus = null
                }
                "remove" -> {
                    val archive = connection.removeSite(identity, origin)
                    access = null
                    waitingAccess = null
                    ownerDialog = null
                    ownerCloseWarning = false
                    report = null
                    domain = ""
                    domainEdited = false
                    typeEdited = false
                    sourceEdited = false
                    chosenChannel = null
                    sourceFolder = false
                    folder = null
                    lightSite = false
                    updateConfirm = null
                    adminService = null
                    runtimeError = null
                    notice = "Сайт снят с публикации. Архив на VPS · $archive"
                    refresh()
                }
                "https" -> panel = panel.copy(https = SiteHttpsStatus.fromReply(connection.site(identity, "check-https")))
                "preflight", "preflight-light" -> {
                    val site = requireNotNull(UpdateOrigin.normalizeOrNull(domain))
                    lightCheck = operation == "preflight-light"
                    ensureCurrentModule()
                    report = connection.manageSite(identity, site, mode = null, lightCheck = lightCheck)
                }
                "journal" -> {
                    val lines = connection.site(identity, "journal").getJSONArray("lines")
                    log = (0 until lines.length()).joinToString("\n") { lines.getString(it) }.ifBlank { "Журнал пуст." }
                }
                "sync", "recover" -> {
                    log = ""
                    ready = false
                    val outcome = if (operation == "sync") {
                        check(pending == null)
                        sync.startConfirmed(origin, channel)
                    } else sync.checkResult(checkNotNull(pending))
                    notice = when (outcome) {
                        VpsLifecycleReceipt.SUCCEEDED -> "Синхронизация подтверждена."
                        VpsLifecycleReceipt.FAILED -> "Синхронизация не удалась. Проверьте журнал."
                        VpsLifecycleReceipt.NOT_STARTED -> "Синхронизация не запускалась. Новый запуск требует подтверждения."
                        VpsLifecycleReceipt.BUSY -> "Сервер занят. Проверьте результат позже."
                        VpsLifecycleReceipt.UNKNOWN -> "Результат неизвестен. Проверьте журнал сайта."
                    }
                    refresh()
                }
                "ack" -> {
                    val reviewed = checkNotNull(pending)
                    check(log.isNotEmpty())
                    withContext(Dispatchers.IO) { journal.acknowledgeUnknown(reviewed) }
                    notice = "Проверка завершена. Новая синхронизация не запускалась."
                    refresh()
                }
                "enable", "disable" -> {
                    ready = false
                    val status = connection.site(identity, "status")
                    check(status.opt("origin") == origin && status.opt("channel") == channel &&
                        status.opt("enabled") == enabled)
                    if (operation == "enable") check(connection.site(identity, "check-https").let {
                        SiteHttpsStatus.fromReply(it).canEnable
                    })
                    check(connection.site(identity, operation).opt("enabled") == (operation == "enable"))
                    refresh()
                }
                "components" -> performComponentsUpdate()
                "site-update" -> {
                    val check = updateConfirm
                    if (check != null) {
                        updateConfirm = null
                        performSiteUpdate(check)
                    }
                }
                "checkAdminService" -> {
                    val state = connection.adminServiceActive(identity)
                    adminService = state
                    notice = when (state) {
                        true -> "Служба администрирования работает."
                        false -> "Служба администрирования не запущена."
                        null -> "Состояние службы администрирования недоступно."
                    }
                }
                else -> refresh()
            }
        }
    }

    internal fun startTask(operation: String, block: suspend () -> Unit) {
        if (task != null) return
        needsResume = false
        val token = generation
        val job = scope.launch(start = CoroutineStart.LAZY) {
            try {
                block()
            } catch (cancelled: CancellationException) {
                if (token == generation) {
                    ready = false
                    notice = "Ожидание прекращено. Проверьте результат на сервере."
                    siteUpdateProgress = false
                    val dialog = ownerDialog
                    ownerDialog = if (operation == "ownerSubmit" && dialog != null && access == null) {
                        dialog.copy(busy = false, password = "", passwordError = null,
                            request = UUID.randomUUID().toString().replace("-", ""),
                            availabilityError = "Ожидание прекращено. Проверьте состояние сайта на сервере.")
                    } else null
                    waitingAccess = null
                }
                throw cancelled
            } catch (failure: AdminCommandFailure) {
                if (token == generation) {
                    stableMissing = failure.reason == "github_release_missing" && selectedChannel == "stable"
                    notice = if (stableMissing) "В стабильном канале пока нет подписанного выпуска."
                    else siteFailure(failure.reason)
                    val dialog = ownerDialog
                    ownerDialog = if (operation == "ownerSubmit" && dialog != null && access == null) {
                        dialog.copy(busy = false, password = "", passwordError = null,
                            request = UUID.randomUUID().toString().replace("-", ""),
                            availabilityError = "Сайт не изменён: ${siteFailure(failure.reason)}")
                    } else null
                    waitingAccess = null
                    if (operation == "status") panel = panel.refreshFailed("Проверьте версию службы сайта.")
                    if (operation !in setOf("preview", "status")) {
                        ready = false
                        runCatching { refresh() }.onFailure { if (it is CancellationException) throw it }
                    }
                }
            } catch (_: Exception) {
                if (token == generation) {
                    ready = false
                    val dialog = ownerDialog
                    ownerDialog = if (operation == "ownerSubmit" && dialog != null && access == null) {
                        dialog.copy(busy = false, password = "", passwordError = null,
                            request = UUID.randomUUID().toString().replace("-", ""),
                            availabilityError = "Результат неизвестен. Проверьте состояние сайта и повторите.")
                    } else null
                    waitingAccess = null
                    siteUpdateProgress = false
                    if (operation in setOf("apply", "applyPreflight", "setup", "ownerSubmit", "reset", "remove",
                            "check", "github", "folder", "components", "site-update", "ownerLogin", "checkAdminService")) {
                        notice = "Результат неизвестен. Проверьте состояние сайта и журнал перед повтором."
                    } else if (operation.startsWith("preflight")) {
                        notice = "Проверка недоступна. Проверьте адрес и версию службы сайта."
                    } else if (operation == "sync" || operation == "recover") {
                        notice = "Результат не подтверждён. Обновите состояние и проверьте журнал."
                    }
                    panel = panel.refreshFailed("Обновите состояние, проверьте настройки сайта и права SSH.")
                }
            } finally {
                if (token == generation) {
                    siteUpdateProgress = false
                    // Pending owner credentials are only meaningful during the operation that
                    // submits them; never keep them in memory after success, refusal or cancel.
                    waitingAccess = null
                    task = null
                }
            }
        }
        task = job
        job.start()
    }

    fun onFolderPicked(tree: Uri?) {
        if (tree == null || task != null) return
        folder = null
        notice = "Проверяем папку…"
        startTask("folder") {
            try {
                folder = withContext(Dispatchers.IO) { readSiteFolder(context, tree) }
                notice = ""
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: AdminCommandFailure) {
                notice = siteFailure(failure.reason)
            } catch (_: Exception) {
                notice = "Не удалось прочитать папку. Выберите её снова."
            }
        }
    }
}

@Composable
private fun SiteCard(modifier: Modifier = Modifier, error: Boolean = false,
                     content: @Composable ColumnScope.() -> Unit) {
    Surface(modifier.fillMaxWidth(), shape = RoundedCornerShape(14.dp),
        color = MaterialTheme.colorScheme.surfaceVariant,
        border = BorderStroke(1.dp, if (error) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.outlineVariant)) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp), content = content)
    }
}

@Composable
private fun SiteAction(label: String, onClick: () -> Unit, enabled: Boolean = true,
                       primary: Boolean = false, modifier: Modifier = Modifier) {
    val min = modifier.heightIn(min = 48.dp)
    if (primary) {
        Button(onClick = onClick, enabled = enabled, modifier = min) {
            Text(label, textAlign = TextAlign.Center)
        }
    } else {
        OutlinedButton(onClick = onClick, enabled = enabled, modifier = min) {
            Text(label, textAlign = TextAlign.Center)
        }
    }
}

@Composable
private fun SiteMenuRow(title: String, subtitle: String, enabled: Boolean = true, onClick: () -> Unit) {
    Row(Modifier.fillMaxWidth().heightIn(min = 48.dp)
        .clickable(enabled = enabled, role = Role.Button, onClick = onClick)
        .padding(horizontal = 4.dp, vertical = 6.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(title, style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Medium)
            Text(subtitle, style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Text("›", style = MaterialTheme.typography.titleLarge, color = MaterialTheme.colorScheme.primary)
    }
}

@Composable
private fun SitePill(text: String, ok: Boolean = false) {
    val colors = MaterialTheme.colorScheme
    Surface(shape = RoundedCornerShape(50), color = if (ok) colors.primaryContainer else colors.surface,
        border = BorderStroke(1.dp, colors.outlineVariant)) {
        Text(text, Modifier.padding(horizontal = 10.dp, vertical = 4.dp),
            style = MaterialTheme.typography.labelMedium, color = if (ok) colors.onPrimaryContainer else colors.onSurfaceVariant)
    }
}

@Composable
private fun SiteNotice(c: MirrorController) {
    if (c.notice.isNotBlank()) Text(c.notice, style = MaterialTheme.typography.bodyMedium)
    if (c.stableMissing && c.selectedChannel == "stable" && !c.sourceFolder && c.canChange) {
        SiteAction("Выбрать тестовую версию (qa)", {
            c.chosenChannel = "qa"
            c.stableMissing = false
            c.notice = ""
        })
    }
}

@Composable
private fun RuntimeErrorNote(c: MirrorController) {
    val text = siteRuntimeErrorText(c.runtimeError) ?: return
    SiteCard(error = true) {
        Text("Служба сайта обновлена с ошибкой", style = MaterialTheme.typography.titleSmall,
            color = MaterialTheme.colorScheme.error)
        Text(text, style = MaterialTheme.typography.bodySmall)
    }
}

@Composable
private fun SiteBusy(c: MirrorController) {
    val job = c.task ?: return
    if (c.siteUpdateProgress) return
    Text("Если прекратить ожидание, сервер может продолжить работу.", style = MaterialTheme.typography.bodySmall)
    LinearProgressIndicator(Modifier.fillMaxWidth())
    TextButton(onClick = { job.cancel() }, modifier = Modifier.heightIn(min = 48.dp)) {
        Text("Прекратить ожидание")
    }
}

@Composable
private fun SiteDetails(c: MirrorController) {
    TextButton(onClick = { c.showDetails = !c.showDetails }, modifier = Modifier.heightIn(min = 48.dp)) {
        Text(if (c.showDetails) "Свернуть" else "Подробнее")
    }
    if (c.showDetails) {
        Text("Сайт обновляется автоматически каждый час из подписанного выпуска выбранного канала. " +
            "Обновление сайта не перезапускает VPN и не меняет настройки подключения.", style = MaterialTheme.typography.bodySmall)
        Text("Пароль владельца в приложении не хранится и не пишется в журнал, трекер и команды. " +
            "Служба администрирования, журнал и удаление — в «Полной настройке» → «Дополнительно».",
            style = MaterialTheme.typography.bodySmall)
    }
}

@Composable
private fun SiteUpdateBannerView(c: MirrorController, check: SiteUpdateCheck, enabled: Boolean,
                                publishedFallback: String?, onOpen: (String?) -> Unit) {
    val banner = siteUpdateBanner(check, enabled, publishedFallback) ?: return
    SiteCard(error = banner.error) {
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            if (check.state == SiteUpdateState.CHECKING) {
                CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
            }
            Text(banner.title, Modifier.weight(1f), style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
        }
        Text(banner.text, style = MaterialTheme.typography.bodySmall)
        val actionLabel = banner.action
        if (actionLabel != null) {
            when {
                banner.retry -> SiteAction(actionLabel, { c.checkUpdateNow() }, modifier = Modifier.fillMaxWidth())
                actionLabel == "Обновить компоненты сайта" ->
                    SiteAction(actionLabel, { c.action = "components" }, primary = true, modifier = Modifier.fillMaxWidth())
                else -> SiteAction(actionLabel, { c.requestSiteUpdate(check) }, primary = true,
                    modifier = Modifier.fillMaxWidth())
            }
            banner.actionDetail?.let {
                Text(it, style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
    }
}

@Composable
private fun SitePreflightReport(c: MirrorController, result: JSONObject) {
    SiteCard {
        val light = result.optString("mode") == "light" || c.lightCheck
        Text(if (light) "Сейчас выбран лёгкий сайт" else "Сейчас выбран полный сайт")
        val checks = result.optJSONObject("checks")
        listOf("os" to "ОС", "ports" to "Порты", "domain" to "Домен", "tls" to "HTTPS",
            "php" to "PHP ≥ 8.2, PDO MySQL, сеансы", "database" to "MySQL 8 или MariaDB 11")
            .filter { !light || it.first !in setOf("php", "database") }
            .forEach { (key, name) ->
                Text(name + " · " + (checks?.optString(key)?.takeIf { it.isNotBlank() } ?: "нет данных"),
                    style = MaterialTheme.typography.bodySmall)
            }
        val packages = result.optJSONArray("packages")
        if (packages != null && packages.length() > 0) {
            val names = (0 until packages.length()).map { packages.optString(it) }.filter { it.isNotBlank() }
            if (names.isNotEmpty()) Text("Пакеты для установки · " + names.joinToString(", "),
                style = MaterialTheme.typography.bodySmall)
        }
        val available = result.optBoolean("ready")
        val needsOwner = result.optBoolean("owner_required")
        if (!available) Text(sitePreflightErrors(result), color = MaterialTheme.colorScheme.error)
        if (available && needsOwner && !light) {
            Text("Для нового полного портала потребуется владелец: логин и пароль будут запрошены при применении.",
                style = MaterialTheme.typography.bodySmall)
        }
        if (available) {
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (light) SiteAction("Настроить лёгкий сайт", {
                    c.lightSite = true
                    c.typeEdited = true
                    c.requestApply()
                }, enabled = c.canChange)
                else SiteAction("Настроить полный сайт", {
                    c.lightSite = false
                    c.typeEdited = true
                    c.requestApply()
                }, enabled = c.canChange)
            }
        }
    }
}

@Composable
private fun MirrorSummary(c: MirrorController, onOpen: (String?) -> Unit) {
    val reply = c.reply
    val links = c.links
    if (c.installing) {
        SiteCard {
            Text(if (c.legacy) "На этом адресе уже есть сайт MIGA." else c.panel.statusText,
                style = MaterialTheme.typography.bodyMedium)
            if (c.legacy) {
                Text("После успешной проверки прежняя главная страница и пакеты MIGA будут заменены. VPN продолжит работать.",
                    style = MaterialTheme.typography.bodySmall)
            }
            Text("Адрес будущего сайта", style = MaterialTheme.typography.labelMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
            SelectionContainer {
                Text(plannedSiteUrl(c.planAddress, c.lightSite) ?: c.planAddress.ifBlank { "Укажите адрес в полной настройке" },
                    style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.SemiBold)
            }
            Text("Тип: ${if (c.lightSite) "Лёгкий сайт" else "Полный портал"} · канал ${c.selectedChannel.uppercase()}",
                style = MaterialTheme.typography.bodySmall)
            if (!c.legacy) {
                Text("Сервер ${c.host}. Тип и адрес меняются в полной настройке.",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            val setupLabel = if (c.legacy) "Заменить сайт MIGA" else siteSetupLabel(reply)
            SiteAction(setupLabel, { c.startSetup() },
                enabled = c.canChange && c.planAddress.isNotBlank() && (!c.sourceFolder || c.folder != null),
                primary = true, modifier = Modifier.fillMaxWidth())
            SiteAction("Полная настройка", {
                c.page = MirrorPage.SETTINGS
                c.tab = MirrorTab.SITE
            }, enabled = c.canChange)
        }
        if (c.updateCheck.state == SiteUpdateState.COMPONENTS_OUTDATED) {
            // New and legacy sites on an old module also need the component update
            // (site_update_supported / site-owner-check) before a full portal can be created.
            SiteUpdateBannerView(c, c.updateCheck, c.enabled, null, onOpen)
        }
        RuntimeErrorNote(c)
        SiteNotice(c)
        SiteBusy(c)
        SiteDetails(c)
        return
    }
    SiteCard {
        FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            SitePill(if (c.enabled) "Сайт работает" else "Сайт отключён", ok = c.enabled)
            SitePill("HTTPS")
            SitePill(if (c.full) "Полный портал" else "Лёгкий сайт")
            if (c.runtimeError != null) SitePill("Компоненты: ошибка")
        }
        SelectionContainer {
            Text(links.siteUrl ?: c.origin.ifBlank { "—" }, style = MaterialTheme.typography.bodyLarge,
                fontWeight = FontWeight.SemiBold)
        }
        c.panel.https?.let { Text(it.text, style = MaterialTheme.typography.bodySmall) }
        val release = reply?.optString("release")?.takeIf { it.isNotBlank() }
        Text("Опубликовано: " + if (release != null) "$release · канал ${c.channel.uppercase()}" else "ещё не опубликован",
            style = MaterialTheme.typography.bodyMedium)
        if (!c.enabled) {
            Text("Загрузки временно недоступны. Сайт и публикации сохранены.", style = MaterialTheme.typography.bodySmall)
        }
    }
    RuntimeErrorNote(c)
    if (c.updateCheck.state != SiteUpdateState.IDLE) {
        val fallback = reply?.optString("release")?.takeIf { it.isNotBlank() }
        SiteUpdateBannerView(c, c.updateCheck, c.enabled, fallback, onOpen)
    }
    FlowRow(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp)) {
        if (c.enabled) {
            SiteAction("Открыть сайт ↗", { onOpen(links.siteUrl) }, enabled = links.siteUrl != null, primary = true)
        } else {
            SiteAction("Включить сайт", { c.action = "enable" },
                enabled = c.canChange && c.panel.https?.canEnable == true, primary = true)
        }
        SiteAction("Копировать ссылку", { c.copyLink(links.siteUrl) }, enabled = links.siteUrl != null)
        SiteAction("Обновления", {
            c.page = MirrorPage.SETTINGS
            c.tab = MirrorTab.UPDATES
        })
    }
    if (c.full && c.supported) {
        SiteMenuRow("Доступ владельца", "Логин, «Получить доступ»", enabled = c.task == null) { c.openOwnerTab() }
    }
    SiteMenuRow("Полная настройка", "Сайт · Обновления · Дополнительно", enabled = c.task == null) {
        c.page = MirrorPage.SETTINGS
        c.tab = MirrorTab.SITE
    }
    SiteNotice(c)
    SiteBusy(c)
    SiteDetails(c)
}

@Composable
private fun MirrorSiteTab(c: MirrorController) {
    Text("Адрес сайта", style = MaterialTheme.typography.titleMedium)
    OutlinedTextField(c.domain, {
        c.domain = it
        c.domainEdited = true
        c.report = null
    }, singleLine = true, enabled = c.canChange, modifier = Modifier.fillMaxWidth(),
        label = { Text("Адрес HTTPS") })
    Text("Только адрес сайта без пути, параметров и пароля. Например https://45.90.16.221.",
        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    Text("Тип сайта", style = MaterialTheme.typography.titleMedium)
    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        FilterChip(!c.lightSite, {
            c.lightSite = false
            c.typeEdited = true
            c.report = null
        }, { Text("Полный портал") }, enabled = c.canChange, modifier = Modifier.heightIn(min = 48.dp))
        FilterChip(c.lightSite, {
            c.lightSite = true
            c.typeEdited = true
            c.report = null
        }, { Text("Лёгкий сайт") }, enabled = c.canChange, modifier = Modifier.heightIn(min = 48.dp))
    }
    Text(if (c.lightSite) "Только загрузки и зеркало. Каталога и входа нет."
    else "Каталог правил, учётные записи, личный кабинет и владелец.",
        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    SiteCard {
        Text("HTTPS", style = MaterialTheme.typography.titleSmall)
        Text(c.panel.https?.text ?: "HTTPS ещё не проверялось.", style = MaterialTheme.typography.bodyMedium)
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            SiteAction("Проверить HTTPS", { c.run("https") },
                enabled = c.canChange && c.origin.isNotBlank())
            SiteAction(if (c.installing) siteSetupLabel(c.reply) else "Применить", { c.requestApply() },
                enabled = c.canChange && c.planAddress.isNotBlank() && (!c.sourceFolder || c.folder != null),
                primary = true)
        }
    }
    Text("Применение проверяет адрес, порты 80 и 443 и сертификат. VPN не перезапускается, настройки подключения не меняются.",
        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    Text("Проверка без изменений", style = MaterialTheme.typography.titleMedium)
    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        SiteAction("Проверить полный сайт без изменений", { c.run("preflight") },
            enabled = c.canChange && UpdateOrigin.normalizeOrNull(c.domain) != null)
        SiteAction("Проверить лёгкий сайт без изменений", { c.run("preflight-light") },
            enabled = c.canChange && UpdateOrigin.normalizeOrNull(c.domain) != null)
    }
    c.report?.let { SitePreflightReport(c, it) }
}

@Composable
private fun MirrorUpdatesTab(c: MirrorController, onPickFolder: () -> Unit, onOpen: (String?) -> Unit) {
    val reply = c.reply
    Text("Канал выпусков", style = MaterialTheme.typography.titleMedium)
    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        FilterChip(c.selectedChannel == "stable", { c.chosenChannel = "stable" }, { Text("Стабильный (stable)") },
            enabled = c.canChange, modifier = Modifier.heightIn(min = 48.dp))
        FilterChip(c.selectedChannel == "qa", { c.chosenChannel = "qa" }, { Text("Тестовый (qa)") },
            enabled = c.canChange, modifier = Modifier.heightIn(min = 48.dp))
    }
    Text("Источник обновлений", style = MaterialTheme.typography.titleMedium)
    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        FilterChip(!c.sourceFolder, {
            if (c.sourceFolder) {
                c.sourceFolder = false
                c.sourceEdited = true
            }
        }, { Text("Автоматически (GitHub)") }, enabled = c.canChange, modifier = Modifier.heightIn(min = 48.dp))
        FilterChip(c.sourceFolder, {
            if (!c.sourceFolder) {
                c.sourceFolder = true
                c.sourceEdited = true
            }
        }, { Text("Из папки") }, enabled = c.canChange, modifier = Modifier.heightIn(min = 48.dp))
    }
    if (c.sourceFolder) {
        SiteCard {
            Text("Папка с MSI и APK", style = MaterialTheme.typography.titleSmall)
            Text("Выберите папку с одним MSI и одним APK из одного подписанного выпуска MIGA. " +
                "Сервер проверит подпись выпуска на GitHub и сверит оба файла. После публикации автоматическая замена отключится.",
                style = MaterialTheme.typography.bodySmall)
            SiteAction(if (c.folder == null) "Выбрать папку…" else "Сменить папку…", onPickFolder,
                enabled = c.canChange)
            c.folder?.let { Text("Windows · ${it.msi.name}\nAndroid · ${it.apk.name}", style = MaterialTheme.typography.bodySmall) }
        }
    } else {
        Text("Автоматически (GitHub): сайт проверяет подписанные выпуски каждый час.",
            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
    if (!c.installing) {
        val release = reply?.optString("release")?.takeIf { it.isNotBlank() }
        val source = c.source
        val channel = c.channel
        val enabled = c.enabled
        if (source == "folder") {
            Text("Из папки · автоматическая замена выключена.")
        } else {
            Text("GitHub Releases · Nspection/miga · ${if (channel == "qa") "QA" else "Стабильный"}")
            Text(when {
                source == "github" && !enabled -> "Ежечасные проверки приостановлены до включения сайта."
                source == "github" -> "Сайт проверяет выпуски каждый час, даже когда телефон выключен."
                else -> "После применения сайт будет каждый час получать подписанные релизы MIGA."
            }, style = MaterialTheme.typography.bodySmall)
        }
        if (release != null) Text("Windows · MSI $release\nAndroid · APK $release", style = MaterialTheme.typography.bodySmall)
        (reply?.opt("checked_at") as? String)?.let {
            Text("Последняя проверка · ${localSiteCheckTime(it)}", style = MaterialTheme.typography.bodySmall)
        }
        (reply?.opt("last_error") as? String)?.takeIf { it.isNotBlank() }?.let {
            Text(siteFailure(it), color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
        }
        val same = c.origin.isNotBlank() && UpdateOrigin.normalizeOrNull(c.domain) == c.origin && c.canChange
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            if (c.sourceFolder) {
                SiteAction("Опубликовать", { c.action = "folder" },
                    enabled = c.canChange && same && c.folder != null, primary = true)
            } else {
                if (c.supported) {
                    SiteAction("Проверить выпуск без публикации", { c.run("preview") },
                        enabled = c.canChange && c.planAddress.isNotBlank())
                }
                SiteAction("Применить источник", { c.action = "github" }, enabled = c.canChange && same, primary = true)
                if (c.supported && source == "github" && enabled) {
                    SiteAction("Проверить обновления на сервере", { c.action = "check" },
                        enabled = c.canChange && c.siteAddress.isNotBlank())
                }
            }
        }
        if (c.updateCheck.state != SiteUpdateState.IDLE) {
            SiteUpdateBannerView(c, c.updateCheck, c.enabled, release, onOpen)
        }
        SiteAction("Проверить сейчас", { c.checkUpdateNow() },
            enabled = c.ready && c.updateCheck?.isBusy != true && c.task == null)
    } else {
        if (!c.sourceFolder && c.supported) {
            SiteAction("Проверить выпуск без публикации", { c.run("preview") },
                enabled = c.canChange && c.planAddress.isNotBlank())
        }
        if (c.updateCheck.state == SiteUpdateState.COMPONENTS_OUTDATED) {
            SiteUpdateBannerView(c, c.updateCheck, c.enabled, null, onOpen)
        }
        if (c.sourceFolder) {
            Text("Папка будет проверена при создании сайта.", style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@Composable
private fun MirrorOwnerTab(c: MirrorController, onOpen: (String?) -> Unit) {
    if (!c.full) {
        SiteCard {
            Text("Лёгкий сайт не содержит учётных записей и личного кабинета. Владелец и вход доступны только в полном портале.",
                style = MaterialTheme.typography.bodySmall)
            SiteAction("Открыть «Сайт»", { c.tab = MirrorTab.SITE })
        }
        return
    }
    SiteCard {
        Text("Доступ владельца", style = MaterialTheme.typography.titleSmall)
        Text("Логин владельца", style = MaterialTheme.typography.labelMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant)
        SelectionContainer {
            Text(c.existingLogin.ifBlank { "—" }, style = MaterialTheme.typography.bodyLarge,
                fontWeight = FontWeight.SemiBold)
        }
        Text("«Получить доступ» задаёт новый пароль владельцу. Старый пароль перестанет работать. " +
            "Двухфакторная проверка сохранится, остальные сеансы завершатся.", style = MaterialTheme.typography.bodySmall)
        Text("Пароль не хранится в приложении, не пишется в журнал, трекер и команды. После смены MIGA покажет новый пароль один раз.",
            style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (!c.supported) {
            Text("Обновите компоненты сайта, чтобы управлять владельцем.", style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.error)
        }
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            SiteAction("Получить доступ", { c.action = "reset" }, enabled = c.canChange && c.supported, primary = true)
            SiteAction("Войти на сайт", { onOpen(c.links.loginUrl) }, enabled = c.links.loginUrl != null)
        }
    }
}

@Composable
private fun MirrorAdvancedTab(c: MirrorController) {
    val reply = c.reply
    if (reply != null) {
        SiteCard {
            Text("Компоненты сайта", style = MaterialTheme.typography.titleSmall)
            val module = reply.optString("module_revision").takeIf { it.isNotBlank() }
            val schema = (reply.opt("portal_schema") as? Number)?.toInt()
            val required = (reply.opt("portal_schema_required") as? Number)?.toInt()
            val release = reply.optString("release").takeIf { it.isNotBlank() }
            val parts = mutableListOf<String>()
            parts += if (module != null) "модуль сайта $module" else "модуль сайта неизвестен"
            when {
                schema != null && required != null -> parts += "схема портала $schema (нужна $required)"
                schema != null -> parts += "схема портала $schema"
                required != null -> parts += "нужна схема портала $required"
            }
            if (release != null) parts += "выпуск $release"
            Text(parts.joinToString(" · "), style = MaterialTheme.typography.bodySmall)
            if (siteComponentsOutdated(reply)) {
                Text("Компоненты устарели: обновление сохранит пользователей, 2FA, списки и настройки.",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                SiteAction("Обновить компоненты", { c.action = "components" }, enabled = c.canChange, primary = true)
            } else {
                SiteAction("Проверить компоненты", { c.run("status") }, enabled = c.canChange)
            }
        }
        SiteCard {
            Text("Служба администрирования", style = MaterialTheme.typography.titleSmall)
            Text(when (c.adminService) {
                true -> "Работает · miga-admin.service"
                false -> "Не запущена"
                null -> "Состояние не проверялось"
            }, style = MaterialTheme.typography.bodySmall)
            SiteAction("Проверить службу", { c.run("checkAdminService") }, enabled = c.canChange)
        }
    }
    SiteCard {
        Text("Журнал", style = MaterialTheme.typography.titleSmall)
        SiteAction("Обновить журнал", { c.run("journal") },
            enabled = c.canChange && (c.configured || c.legacy || c.origin.isNotBlank()))
        if (c.log.isNotEmpty()) {
            SelectionContainer { Text(c.log, style = MaterialTheme.typography.bodySmall) }
        }
    }
    SiteCard {
        Text("Состояние", style = MaterialTheme.typography.titleSmall)
        if (reply != null) {
            val release = reply.optString("release").takeIf { it.isNotBlank() }
            val channel = reply.optString("channel").takeIf { it.isNotBlank() }
            Text("Выпуск: " + (release ?: "ещё не опубликован") +
                if (channel != null) " · канал $channel" else "", style = MaterialTheme.typography.bodySmall)
            (reply.opt("checked_at") as? String)?.let {
                Text("Последняя проверка · ${localSiteCheckTime(it)}", style = MaterialTheme.typography.bodySmall)
            }
            (reply.opt("last_error") as? String)?.takeIf { it.isNotBlank() }?.let {
                Text(siteFailure(it), style = MaterialTheme.typography.bodySmall)
            }
            c.runtimeError?.let {
                Text(siteRuntimeErrorText(it) ?: it, color = MaterialTheme.colorScheme.error,
                    style = MaterialTheme.typography.bodySmall)
            }
        } else {
            Text(c.panel.statusText, style = MaterialTheme.typography.bodySmall)
        }
        SiteAction("Проверить состояние", { c.run("status") }, enabled = c.task == null)
    }
    if (c.configured || c.legacy) {
        SiteCard {
            Text("Доступность сайта", style = MaterialTheme.typography.titleSmall)
            Text(if (c.enabled) "Сайт включён. Загрузки доступны."
            else "Сайт отключён. Загрузки временно недоступны. Сайт и публикации сохранены.",
                style = MaterialTheme.typography.bodySmall)
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (c.enabled) {
                    SiteAction("Отключить сайт", { c.action = "disable" }, enabled = c.canChange)
                } else {
                    SiteAction("Включить сайт", { c.action = "enable" },
                        enabled = c.canChange && c.panel.https?.canEnable == true, primary = true)
                }
                SiteAction("К сводке", { c.page = MirrorPage.SUMMARY })
            }
        }
    }
    if (c.origin.isNotBlank() || c.pending != null) {
        SiteCard {
            if (c.pending?.legacy == true) {
                Text("Осталась незавершённая синхронизация прежней версии. Её результат недоступен через SSH. Проверьте журнал сайта.",
                    style = MaterialTheme.typography.bodySmall)
            } else if (c.pending != null) {
                SiteAction("Проверить результат синхронизации", { c.run("recover") }, enabled = c.canChange)
            }
            if (c.pending?.legacy == true || c.pending?.unknown == true) {
                SiteAction("Завершить проверку после просмотра журнала", { c.action = "ack" },
                    enabled = c.log.isNotEmpty() && c.canChange)
            } else if (c.pending == null && c.configured && c.ready) {
                if (c.source == null) {
                    SiteAction("Синхронизировать", { c.action = "sync" }, enabled = c.enabled && c.canChange)
                }
            }
        }
    }
    if (c.configured && c.supported) {
        SiteCard(error = true) {
            Text("Удаление сайта", style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.error)
            Text("Сайт, службы публикации и каталог будут сняты с публикации. Данные перенесутся в закрытый архив на VPS, " +
                "путь будет показан. VPN продолжит работать.", style = MaterialTheme.typography.bodySmall)
            SiteAction("Удалить сайт…", { c.action = "remove" }, enabled = c.canChange)
        }
    }
}

@Composable
private fun MirrorSettings(c: MirrorController, onPickFolder: () -> Unit, onOpen: (String?) -> Unit) {
    val full = c.full
    LaunchedEffect(c.tab, full) {
        if (c.tab == MirrorTab.OWNER && !full) c.tab = MirrorTab.SITE
    }
    TextButton(onClick = { c.page = MirrorPage.SUMMARY }, modifier = Modifier.heightIn(min = 48.dp)) {
        Text("‹ Сайт загрузок")
    }
    Text("Полная настройка", style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.Bold)
    Text("Сервер ${c.host} · ${if (full) "полный портал" else "лёгкий сайт"}",
        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    val tabs = buildList {
        add(MirrorTab.SITE to "Сайт")
        add(MirrorTab.UPDATES to "Обновления")
        if (full) add(MirrorTab.OWNER to "Доступ владельца")
        add(MirrorTab.ADVANCED to "Дополнительно")
    }
    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        tabs.forEach { (value, label) ->
            FilterChip(c.tab == value, { c.selectTab(value) }, { Text(label) },
                modifier = Modifier.heightIn(min = 48.dp))
        }
    }
    HorizontalDivider()
    SiteNotice(c)
    SiteBusy(c)
    when (c.tab) {
        MirrorTab.SITE -> MirrorSiteTab(c)
        MirrorTab.UPDATES -> MirrorUpdatesTab(c, onPickFolder, onOpen)
        MirrorTab.OWNER -> MirrorOwnerTab(c, onOpen)
        MirrorTab.ADVANCED -> MirrorAdvancedTab(c)
    }
}

@Composable
private fun OwnerFirstDialog(c: MirrorController) {
    val dialog = c.ownerDialog ?: return
    AlertDialog(
        onDismissRequest = { if (!dialog.busy) c.cancelOwnerDialog() },
        title = { Text("Первый владелец сайта") },
        text = {
            Column(Modifier.heightIn(max = 480.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text("Создаём полный портал на ${plannedSiteUrl(dialog.origin, light = false) ?: dialog.origin}. " +
                    "Логин и пароль сгенерированы — их можно изменить до создания сайта.",
                    style = MaterialTheme.typography.bodySmall)
                if (dialog.busy) {
                    Row(verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                        Text(if (dialog.purpose == OwnerPurpose.FIRST_SETUP) "Создаём сайт и проверяем подписанный выпуск…"
                        else "Применяем настройки сайта…", Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
                    }
                }
                OutlinedTextField(dialog.login, { c.updateOwnerLogin(it) }, singleLine = true,
                    enabled = !dialog.busy, isError = dialog.loginError != null,
                    modifier = Modifier.fillMaxWidth(), label = { Text("Логин") })
                Text("От 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание.",
                    style = MaterialTheme.typography.bodySmall)
                dialog.loginError?.let {
                    Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                }
                OutlinedTextField(dialog.password, { c.updateOwnerPassword(it) }, singleLine = true,
                    enabled = !dialog.busy, isError = dialog.passwordError != null,
                    visualTransformation = if (dialog.show) VisualTransformation.None else PasswordVisualTransformation(),
                    modifier = Modifier.fillMaxWidth(), label = { Text("Пароль") })
                Text("От 12 до 72 байт. Пароль не попадёт в журнал, трекер и команды и не сохраняется в приложении.",
                    style = MaterialTheme.typography.bodySmall)
                dialog.passwordError?.let {
                    Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                }
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    TextButton({ c.toggleOwnerDialogShow() }, enabled = !dialog.busy,
                        modifier = Modifier.heightIn(min = 48.dp)) {
                        Text(if (dialog.show) "Скрыть" else "Показать")
                    }
                    TextButton({ c.copyOwnerDialogPassword() }, enabled = !dialog.busy,
                        modifier = Modifier.heightIn(min = 48.dp)) { Text("Копировать пароль") }
                }
                dialog.availabilityError?.let {
                    Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                }
                Text("Нажмите «Назад» или «Отмена», чтобы отменить: сервер не изменится.",
                    style = MaterialTheme.typography.bodySmall)
                if (dialog.busy) {
                    TextButton({ c.task?.cancel() }, modifier = Modifier.heightIn(min = 48.dp)) {
                        Text("Прекратить ожидание")
                    }
                }
                c.ownerCopyStatus?.let { Text(it, style = MaterialTheme.typography.bodySmall) }
            }
        },
        confirmButton = {
            Button({ c.submitOwner() }, enabled = !dialog.busy, modifier = Modifier.heightIn(min = 48.dp)) {
                Text(when {
                    dialog.purpose == OwnerPurpose.FIRST_SETUP && dialog.fromReplace -> "Заменить сайт MIGA"
                    dialog.purpose == OwnerPurpose.FIRST_SETUP -> "Создать сайт"
                    else -> "Применить"
                })
            }
        },
        dismissButton = {
            TextButton({ c.cancelOwnerDialog() }, enabled = !dialog.busy, modifier = Modifier.heightIn(min = 48.dp)) {
                Text("Отмена")
            }
        },
    )
}

@Composable
private fun OwnerSuccessDialog(c: MirrorController, onOpen: (String?) -> Unit) {
    val credentials = c.access ?: return
    val loginUrl = c.links.loginUrl ?: c.origin.takeIf { it.isNotBlank() }?.let { "$it/?p=login" }
    val reset = c.ownerWasReset
    AlertDialog(
        onDismissRequest = { c.ownerWarnClose() },
        title = { Text(if (reset) "Новый пароль владельца" else "Владелец сайта создан") },
        text = {
            Column(Modifier.heightIn(max = 480.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(if (reset) "Пароль владельца изменён. Старый пароль больше не действует."
                else "Сайт создан. Войдите в личный кабинет владельца.",
                    style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.SemiBold)
                Text("Сохраните данные сейчас. После закрытия пароль больше не покажем.",
                    style = MaterialTheme.typography.bodySmall)
                Text("Адрес входа", style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                SelectionContainer { Text(loginUrl ?: "—", style = MaterialTheme.typography.bodyMedium) }
                TextButton({ c.copyOwner(loginUrl.orEmpty(), secret = false) }, enabled = loginUrl != null,
                    modifier = Modifier.heightIn(min = 48.dp)) { Text("Копировать адрес входа") }
                Text("Логин", style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                SelectionContainer {
                    Text(credentials.login, style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.SemiBold)
                }
                TextButton({ c.copyOwner(credentials.login, secret = false) },
                    modifier = Modifier.heightIn(min = 48.dp)) { Text("Копировать логин") }
                Text("Пароль", style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
                SelectionContainer {
                    Text(if (c.ownerShowPassword) credentials.password else "••••••••••••",
                        style = MaterialTheme.typography.bodyMedium)
                }
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    TextButton({ c.toggleOwnerShow() }, modifier = Modifier.heightIn(min = 48.dp)) {
                        Text(if (c.ownerShowPassword) "Скрыть пароль" else "Показать пароль")
                    }
                    TextButton({ c.copyOwner(credentials.password, secret = true) },
                        modifier = Modifier.heightIn(min = 48.dp)) { Text("Копировать пароль") }
                }
                Text("Пароль передаётся в форму входа вручную: MIGA не подставляет его в адрес и запросы.",
                    style = MaterialTheme.typography.bodySmall)
                if (reset) {
                    Text("Двухфакторная проверка (2FA) сохраняется.", style = MaterialTheme.typography.bodySmall)
                }
                Text("Для повторного применения этого сайта пароль не запрашивается.",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                c.ownerCopyStatus?.let { Text(it, style = MaterialTheme.typography.bodySmall) }
            }
        },
        confirmButton = {
            Button({ c.ownerSaved() }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Данные сохранены") }
        },
        dismissButton = {
            TextButton({ onOpen(loginUrl) }, enabled = loginUrl != null,
                modifier = Modifier.heightIn(min = 48.dp)) { Text("Войти на сайт") }
        },
    )
}

@Composable
private fun OwnerCloseWarningDialog(c: MirrorController) {
    if (!c.ownerCloseWarning) return
    AlertDialog(
        onDismissRequest = { c.ownerStay() },
        title = { Text("Пароль не сохранён") },
        text = { Text("Пароль ещё не сохранён. Закрыть без сохранения? После закрытия пароль больше не покажем.") },
        confirmButton = {
            Button({ c.ownerStay() }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Остаться") }
        },
        dismissButton = {
            TextButton({ c.ownerForceClose() }, modifier = Modifier.heightIn(min = 48.dp)) {
                Text("Закрыть без сохранения")
            }
        },
    )
}

@Composable
private fun MirrorActionDialog(c: MirrorController) {
    val operation = c.action ?: return
    var confirmation by remember(operation, c.origin) { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = { c.action = null },
        title = { Text("Сайт загрузки") },
        text = {
            Column(Modifier.heightIn(max = 420.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(when (operation) {
                    "setup" -> "Заменить сайт MIGA на ${c.planAddress.ifBlank { c.origin }}? После успешной проверки " +
                        "MIGA заменит прежнюю главную страницу и пакеты MIGA на этом адресе. Неизвестные файлы и VPN не изменятся."
                    "apply-full" -> "Применить настройки полного портала на ${c.planAddress.ifBlank { c.domain }}? " +
                        "MIGA проверит адрес, порты 80 и 443 и сертификат. VPN не перезапускается, настройки подключения не меняются."
                    "apply-light" -> "Применить настройки лёгкого сайта на ${c.planAddress.ifBlank { c.domain }}? " +
                        "Публичный доступ к порталу будет отключён. Сервер повторно проверит условия. VPN не перезапустится."
                    "reset" -> "Сбросить пароль владельца ${c.existingLogin.ifBlank { "" }} на ${c.origin}? " +
                        "Прежний пароль перестанет действовать. Двухфакторная проверка сохранится, остальные сеансы завершатся."
                    "remove" -> "Удалить сайт ${c.origin}? Сайт будет снят с публикации, данные архивированы на VPS. VPN не изменится."
                    "github" -> "Получить выпуск ${c.selectedChannel} из Nspection/miga для ${c.origin} и включить ежечасную проверку? " +
                        "Сборки из папки могут быть заменены."
                    "folder" -> "Опубликовать выбранные MSI и APK на ${c.origin} (${c.selectedChannel})? Автоматическая замена отключится."
                    "check" -> "Проверить обновления сайта ${c.origin} на сервере и опубликовать новый подписанный выпуск, если он доступен? " +
                        "Текущая публикация сохранится при ошибке."
                    "components" -> "Обновить компоненты сайта" +
                        (c.origin.ifBlank { c.planAddress.ifBlank { c.host } }.takeIf { it.isNotBlank() }?.let { " на $it" } ?: "") +
                        "? MIGA обновит модуль сайта" + (if (c.configured || c.legacy) " и портал" else "") +
                        ". Пользователи, 2FA, списки, настройки, адрес и канал сохранятся. Владелец и пароль не изменятся."
                    "sync" -> "Обновить зеркало ${c.origin} с официального источника? Канал ${c.channel}."
                    "ack" -> "Результат остался неизвестным. Снять блокировку повтора после проверки журнала?"
                    "disable" -> "Отключить сайт ${c.origin}? VPN продолжит работать."
                    "enable" -> "Включить сайт ${c.origin}?"
                    else -> "Подтвердить операцию?"
                })
                if (operation == "remove") {
                    OutlinedTextField(confirmation, { confirmation = it }, singleLine = true,
                        modifier = Modifier.fillMaxWidth(),
                        label = { Text("Для подтверждения введите адрес сайта") })
                }
            }
        },
        confirmButton = {
            TextButton({
                c.action = null
                c.confirmAction(operation)
            }, enabled = operation != "remove" || c.origin.isNotEmpty() && confirmation.trim() == c.origin,
                modifier = Modifier.heightIn(min = 48.dp)) {
                Text(when (operation) {
                    "remove" -> "Удалить сайт"
                    "apply-full", "apply-light" -> "Применить"
                    "setup" -> "Заменить сайт MIGA"
                    "components" -> "Обновить компоненты"
                    "check" -> "Проверить"
                    "reset" -> "Получить доступ"
                    "disable" -> "Отключить сайт"
                    "enable" -> "Включить сайт"
                    else -> "Подтвердить"
                })
            }
        },
        dismissButton = {
            TextButton({ c.action = null }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Отмена") }
        },
    )
}

@Composable
private fun MirrorUpdateConfirmDialog(c: MirrorController) {
    val check = c.updateConfirm ?: return
    val channel = check.channel ?: c.channel
    val published = check.published?.release
    val latest = check.latest?.release
    AlertDialog(
        onDismissRequest = { c.updateConfirm = null },
        title = { Text("Обновить сайт?") },
        text = {
            Column(Modifier.heightIn(max = 420.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("MIGA проверит подпись и целостность выпуска, загрузит и опубликует его на сайте. " +
                    "Это действие выполняется только после вашего подтверждения.", style = MaterialTheme.typography.bodySmall)
                Text("Адрес сайта: ${c.links.siteUrl ?: c.origin}", style = MaterialTheme.typography.bodySmall)
                Text("Тип сайта: ${if (c.full) "Полный портал" else "Лёгкий сайт"}", style = MaterialTheme.typography.bodySmall)
                Text("Канал: $channel", style = MaterialTheme.typography.bodySmall)
                Text("Версия: ${published ?: "нет публикации"} → ${latest ?: "—"} ($channel)",
                    style = MaterialTheme.typography.bodySmall)
                if (!c.enabled) {
                    Text("Сайт отключён: после обновления он останется отключённым.", style = MaterialTheme.typography.bodySmall)
                }
                Text("Ошибка сохранит текущую публикацию. Адрес, тип, канал, настройки и VPN не изменятся.",
                    style = MaterialTheme.typography.bodySmall)
            }
        },
        confirmButton = {
            Button({ c.confirmSiteUpdate() }, enabled = c.task == null, modifier = Modifier.heightIn(min = 48.dp)) {
                Text("Обновить сайт")
            }
        },
        dismissButton = {
            TextButton({ c.updateConfirm = null }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Отмена") }
        },
    )
}

@Composable
private fun MirrorProgressDialog(c: MirrorController) {
    if (!c.siteUpdateProgress) return
    AlertDialog(
        onDismissRequest = { },
        title = { Text(c.progressTitle) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("${c.links.siteUrl ?: c.origin} · ${if (c.full) "полный портал" else "лёгкий сайт"} · канал ${c.channel}",
                    style = MaterialTheme.typography.bodySmall)
                LinearProgressIndicator(Modifier.fillMaxWidth())
                Text("VPN не перезапускается. Настройки, адрес, тип и канал сохраняются.",
                    style = MaterialTheme.typography.bodySmall)
                TextButton({ c.task?.cancel() }, modifier = Modifier.heightIn(min = 48.dp)) {
                    Text("Прекратить ожидание")
                }
            }
        },
        confirmButton = { },
    )
}

@Composable
private fun MirrorSiteUpdateResultDialog(c: MirrorController, onOpen: (String?) -> Unit) {
    val result = c.siteUpdateResult ?: return
    AlertDialog(
        onDismissRequest = { c.siteUpdateResult = null },
        title = { Text(result.title) },
        text = {
            Column(Modifier.heightIn(max = 420.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(result.message, style = MaterialTheme.typography.bodyMedium)
                if (result.error) {
                    Text("Проверьте канал, подключение к GitHub и ключи подписи, затем повторите. " +
                        "Недостоверный выпуск опубликован не будет.", style = MaterialTheme.typography.bodySmall)
                }
            }
        },
        confirmButton = {
            Button({ c.siteUpdateResult = null }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Готово") }
        },
        dismissButton = {
            if (result.error) {
                TextButton({
                    c.siteUpdateResult = null
                    c.checkUpdateNow()
                }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Повторить проверку") }
            } else {
                TextButton({
                    c.siteUpdateResult = null
                    onOpen(c.links.siteUrl)
                }, modifier = Modifier.heightIn(min = 48.dp)) { Text("Открыть сайт") }
            }
        },
    )
}

/** One ViewModel per VPS identity; several SSH cards may show their panels side by side. */
internal fun mirrorViewModelKey(identity: VpnIdentity): String =
    "mirror:${identity.host}:${identity.publicKey}"

private tailrec fun Context.findActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findActivity()
    else -> null
}

@Composable
internal fun MirrorPanel(connection: VpsAccess.Connection, identity: VpnIdentity) {
    val hostContext = LocalContext.current
    val activity = hostContext.findActivity()
    val context = hostContext.applicationContext
    val journal = remember(identity) { SiteSyncJournal(context, identity) }
    val sync = remember(connection, identity) {
        MirrorSync(journal, { connection.site(identity, "status") },
            { connection.syncMirror(context, identity, it) },
            { connection.recoverMirror(context, identity, it) })
    }
    val controller: MirrorController = viewModel(key = mirrorViewModelKey(identity))
    SideEffect { controller.bind(context, connection, identity, journal, sync) }
    DisposableEffect(controller) {
        onDispose {
            // Rotation keeps the ViewModel (and an in-flight operation). Leaving the screen
            // or removing this SSH card must drop secrets and stale work.
            if (activity?.isChangingConfigurations != true) controller.onPanelLeft()
        }
    }
    val uri = LocalUriHandler.current
    fun open(url: String?) {
        if (url.isNullOrBlank()) return
        runCatching { uri.openUri(url) }.onFailure { controller.notice = "Не удалось открыть браузер." }
    }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { tree ->
        controller.onFolderPicked(tree)
    }
    val pickFolder: () -> Unit = {
        if (controller.canChange) picker.launch(null)
    }
    androidx.activity.compose.BackHandler(enabled = controller.opened && controller.page == MirrorPage.SETTINGS) {
        controller.page = MirrorPage.SUMMARY
    }
    VariantPanel {
        VariantRow("Сайт загрузок", if (controller.opened) "Свернуть" else "Управление через SSH") {
            controller.togglePanel()
        }
        if (controller.opened) {
            Column(Modifier.fillMaxWidth().padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                when (controller.page) {
                    MirrorPage.SUMMARY -> MirrorSummary(controller, ::open)
                    MirrorPage.SETTINGS -> MirrorSettings(controller, pickFolder, ::open)
                }
            }
        }
    }
    OwnerFirstDialog(controller)
    OwnerSuccessDialog(controller, ::open)
    OwnerCloseWarningDialog(controller)
    MirrorActionDialog(controller)
    MirrorUpdateConfirmDialog(controller)
    MirrorProgressDialog(controller)
    MirrorSiteUpdateResultDialog(controller, ::open)
}
