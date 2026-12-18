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



/**
 * Hoisted state and operations of the site management panel. This is a ViewModel, so rotation
 * and Activity recreation keep the whole panel state and any in-flight operation. Non-secret
 * form fields are also written to SavedStateHandle; passwords and pending owner credentials
 * are only ever held in memory in this ViewModel.
 */
internal class MirrorController(private val savedState: SavedStateHandle) : ViewModel() {
    private var boundContext: Context? = null
    private var boundConnection: SiteConnection? = null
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
    private var generation = 0
    private var needsResume = false
    var updateConfirm by mutableStateOf<SiteUpdateCheck?>(null)
    var siteUpdateProgress by mutableStateOf(false)
    var progressTitle by mutableStateOf("Обновляем сайт…")
    var runtimeError by saved<String?>("mirror.runtimeError", null)

    fun bind(context: Context, connection: SiteConnection, identity: VpnIdentity,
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
            run("open")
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
        task?.cancel()
        task = null
        updateCheck = SiteUpdateCheck()
        updateConfirm = null
        siteUpdateProgress = false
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
    val channel get() = reply?.searchChannel().orEmpty()
    val publishedChannel get() = (reply?.opt("channel") as? String).orEmpty()
    private val differentChannels get() = siteReleaseRef(reply) != null && publishedChannel.isNotBlank() &&
        publishedChannel != channel
    val channelLabel get() = if (differentChannels)
        "Канал ${publishedChannel.uppercase()}. Для обновлений выбран ${channel.uppercase()}."
        else "Канал ${channel.uppercase()}."
    val publicationLabel get() = siteReleaseRef(reply)?.release?.let {
        if (differentChannels) "$it (${publishedChannel.uppercase()})" else it
    }
    val source get() = reply?.opt("source") as? String
    val selectedChannel get() = siteChannel(reply, chosenChannel ?: channel, BuildConfig.UPDATE_CHANNEL)
    val planAddress get() = UpdateOrigin.normalizeOrNull(domain).orEmpty()
    val siteAddress get() = origin.ifBlank {
        if (!configured && (reply?.opt("origin") as? String).isNullOrBlank()) publicSiteOrigin(host).orEmpty() else ""
    }
    val canChange get() = ready && pending == null && task == null

    fun togglePanel() {
        if (!opened) {
            opened = true
            page = MirrorPage.SUMMARY
            if (task != null) needsResume = true else run("open")
        } else {
            if (hasOwnerSecret()) {
                closePanelAfterOwner = true
                ownerCloseWarning = true
            } else closePanel()
        }
    }

    private fun closePanel() {
        generation++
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
        updateCheck = SiteUpdateCheck()
        updateConfirm = null
        siteUpdateProgress = false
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
        action = "setup"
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

    val revision get() = (reply?.opt("module_revision") as? String)?.takeIf(::validRevision)
    val comparison get() = if (ready && configured) compareSite(revision, BuildConfig.SITE_REVISION) else null
    val compatible get() = configured && !legacy && reply?.opt("release_only_supported") == true && modern
    val github get() = canSearchGithub(reply)
    val draftSource get() = if (sourceFolder) "folder" else "github"
    val siteDirty get() = (domainEdited && domain != origin) ||
        (typeEdited && lightSite != (configured && !full))
    val updatesDirty get() = (sourceEdited && draftSource != (source ?: "github")) ||
        (chosenChannel != null && selectedChannel != siteChannel(reply, channel, BuildConfig.UPDATE_CHANNEL))
    val dirty get() = siteDirty || updatesDirty
    var exitToSummary by mutableStateOf<Boolean?>(null)
    var checked by mutableStateOf("")
    var publishedNow by mutableStateOf<String?>(null)
    var upgraded by mutableStateOf(false)
    var upgradeError by mutableStateOf(false)

    fun leave(summary: Boolean, discard: Boolean = false) {
        if (task != null) return
        if (!discard && dirty) {
            exitToSummary = summary
            return
        }
        exitToSummary = null
        domain = origin.ifBlank { publicSiteOrigin(host).orEmpty() }
        sourceFolder = source == "folder"
        chosenChannel = null
        lightSite = configured && !full
        domainEdited = false
        typeEdited = false
        sourceEdited = false
        report = null
        notice = ""
        if (summary) page = MirrorPage.SUMMARY else togglePanel()
    }

    private fun resetRelease() {
        publishedNow = null
        checked = ""
        updateConfirm = null
        updateCheck = SiteUpdateCheck()
    }

    internal suspend fun search(target: SiteReleaseRef? = null,
                                request: suspend (List<String>, SiteFolder?) -> JSONObject = { args, pair ->
                                    connection.releaseOperation(context, identity, args, pair)
                                }) {
        if (!ready || !compatible || pending != null || (!github && source != "folder")) return
        val pair = if (source == "folder") folder ?: return else null
        val address = origin
        val selected = channel
        if (address.isBlank() || selected !in setOf("stable", "qa")) return
        publishedNow = null
        notice = if (pair != null) "Проверяем комплект MSI и APK…"
            else "Проверяем обновления в GitHub · ${selected.uppercase()}…"
        updateCheck = SiteUpdateCheck(SiteUpdateState.CHECKING, address, selected, siteReleaseRef(reply))
        val parsed = try {
            val raw = request(siteUpdateCheckArguments(address, selected) + "--release-only", pair)
            parseSiteUpdateCheck(raw, address, selected)
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (error: Exception) {
            SiteUpdateCheck(SiteUpdateState.ERROR, address, selected,
                errorCode = (error as? AdminCommandFailure)?.reason ?: "check_failed")
        }
        applySearchResult(parsed, target)
    }

    internal fun applySearchResult(parsed: SiteUpdateCheck, target: SiteReleaseRef? = null) {
        val address = parsed.origin ?: return
        val selected = parsed.channel ?: return
        if (address != origin || selected != channel) return
        notice = ""
        checked = java.time.LocalTime.now().format(java.time.format.DateTimeFormatter.ofPattern("HH:mm:ss"))
        updateCheck = parsed
        // published describes the selected channel only. A different channel may still be live.
        if (parsed.published != null && parsed.state != SiteUpdateState.ERROR) {
            val fresh = JSONObject(checkNotNull(reply).toString())
            fresh.put("release", parsed.published.release)
            fresh.put("channel", selected)
            fresh.put("manifest_sha256", parsed.published.manifestSha256)
            if (publishedChannel != selected)
                fresh.put("update_url", "$address/update/$selected/v2/manifest.json")
            panel = panel.copy(reply = fresh)
        }
        if (target != null && parsed.available) {
            if (target == parsed.latest) updateConfirm = parsed
            else notice = "За время проверки появился другой релиз. Проверьте версию перед публикацией."
        }
    }

    fun cancelPublication() {
        updateConfirm = null
        notice = "Публикация отменена. Релизы не изменились."
    }

    internal fun publicationConfirmed(check: SiteUpdateCheck): Boolean =
        check.origin == origin && check.channel == channel && publishedChannel == channel &&
            check.latest != null && siteReleaseRef(reply)?.release == check.latest.release

    fun confirmSiteUpdate() {
        val check = updateConfirm ?: return
        if (!canChange || !compatible || check != updateCheck) return
        updateConfirm = null
        startTask("site-update") {
            progressTitle = "Загружаем MSI и APK, проверяем подпись и целостность релиза…"
            siteUpdateProgress = true
            val pair = if (source == "folder") checkNotNull(folder) else null
            val result = connection.releaseOperation(context, identity, releaseArguments(check), pair)
            if (result.opt("ok") != true) {
                updateCheck = check.copy(state = SiteUpdateState.ERROR,
                    errorCode = result.optString("error"), detail = result.optString("detail"))
                return@startTask
            }
            resetRelease()
            refresh()
            val actual = siteReleaseRef(reply)
            if (actual != null && publicationConfirmed(check)) {
                publishedNow = actual.release
                updateCheck = SiteUpdateCheck(SiteUpdateState.UP_TO_DATE, origin, channel, actual, actual)
                checked = java.time.LocalTime.now().format(java.time.format.DateTimeFormatter.ofPattern("HH:mm:ss"))
            } else notice = "Проверьте состояние сайта. Версия публикации изменилась."
        }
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
            if (domain.isBlank() && !domainEdited) domain = publicSiteOrigin(identity.host).orEmpty()
            ready = true
            updateCheck = SiteUpdateCheck()
            return
        }
        missingTool = false
        if (status.siteOrigin() != origin || status.searchChannel() != channel ||
            status.opt("channel") != publishedChannel || status.opt("source") != source ||
            siteReleaseRef(status)?.release != siteReleaseRef(reply)?.release || !configured ||
            status.opt("release_only_supported") != true) resetRelease()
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
        if (!domainEdited && (domain.isBlank() || status.opt("configured") == true)) {
            domain = status.siteOrigin().orEmpty().ifBlank {
                if (status.opt("configured") == false && (status.opt("origin") as? String).isNullOrBlank())
                    publicSiteOrigin(identity.host).orEmpty() else ""
            }
        }
        if (!typeEdited && status.opt("configured") == true) lightSite = status.optString("site_mode") != "full"
        if (!sourceEdited && status.opt("configured") == true) sourceFolder = status.opt("source") == "folder"
        ready = true
    }

    private suspend fun ensureCurrentModule() {
        if (reply?.opt("release_only_supported") == true && modern) return
        // Bootstrapping a new site is explicitly confirmed. Existing sites have a separate update.
        val installed = revision
        if (configured || (installed != null && compareSite(installed, BuildConfig.SITE_REVISION) != -1))
            throw AdminCommandFailure("components_outdated")
        notice = "Подготавливаем модуль сайта…"
        connection.updateSiteTool(context, identity, null)
        refresh()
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
        ensureCurrentModule()
        notice = "Проверяем сервер, адрес и порты…"
        val current = connection.site(identity, "status")
        val replace = confirmSiteTarget(panel.reply, current, target)
        waitingAccess = owner
        notice = "Подключаем сайт…"
        val mode = if (lightSite) "light" else "full"
        val result = connection.setupSite(identity, target, mode, selectedChannel, replace, owner, draftSource)
        if (owner != null && result.opt("owner_created") == true) {
            access = owner
            waitingAccess = null
            ownerWasReset = false
            ownerShowPassword = false
            ownerCloseWarning = false
            ownerCopyStatus = null
        }
        chosenChannel = null
        notice = "Проверяем HTTPS…"
        domainEdited = false
        typeEdited = false
        sourceEdited = false
        refresh()
        val published = checkNotNull(panel.reply)
        check(published.opt("site_mode") == mode)
        if (owner != null && access == null) waitingAccess = null
        notice = "Сайт настроен. Проверьте обновления."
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

    private suspend fun performComponentsUpdate() {
        if (comparison != -1 || pending != null) return
        val blocked = !compatible
        progressTitle = "Устанавливаем модуль и портал…"
        siteUpdateProgress = true
        upgraded = false
        upgradeError = true
        connection.updateSiteTool(context, identity, checkNotNull(revision))
        refresh()
        if (comparison != 0 || runtimeError != null) throw AdminCommandFailure("components_outdated")
        upgraded = true
        upgradeError = false
        siteUpdateProgress = false
        if (blocked && github) search()
    }

    private fun canManageCache() = configured && ready && !dirty && pending == null

    fun run(operation: String) {
        if (task != null) return
        if (operation == "components" && (!canChange || comparison != -1)) return
        if (operation == "status") upgradeError = false
        notice = ""
        stableMissing = false
        startTask(operation) {
            when (operation) {
                "status" -> refresh()
                "gc" -> {
                    check(canManageCache())
                    val result = connection.site(identity, "gc")
                    check(result.optBoolean("ok"))
                    notice = "Старых выпусков удалено: ${result.getJSONArray("removed").length()}."
                }
                "setup" -> performSetupFlow()
                "applyPreflight" -> performApplyPreflight()
                "apply" -> performApplyConfirmed()
                "open" -> {
                    resetRelease()
                    upgraded = false
                    upgradeError = false
                    refresh()
                    if (github) search()
                }
                "probe" -> search()
                "publish" -> if (updateCheck.available) search(updateCheck.latest)
                "source" -> {
                    check(compatible && pending == null)
                    connection.saveSource(identity, origin, selectedChannel, draftSource)
                    sourceEdited = false
                    chosenChannel = null
                    folder = null
                    resetRelease()
                    refresh()
                    notice = "Источник и канал сохранены."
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
                    runtimeError = null
                    notice = "Сайт снят с публикации. Архив на VPS · $archive"
                    refresh()
                }
                "https" -> panel = panel.copy(https = SiteHttpsStatus.fromReply(connection.site(identity, "check-https")))
                "preflight", "preflight-light" -> {
                    val site = requireNotNull(UpdateOrigin.normalizeOrNull(domain))
                    lightCheck = operation == "preflight-light"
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
                    check(status.opt("origin") == origin && status.searchChannel() == channel &&
                        status.opt("enabled") == enabled)
                    if (operation == "enable") check(connection.site(identity, "check-https").let {
                        SiteHttpsStatus.fromReply(it).canEnable
                    })
                    check(connection.site(identity, operation).opt("enabled") == (operation == "enable"))
                    refresh()
                }
                "components" -> performComponentsUpdate()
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
                    if (operation in setOf("open", "status")) panel = panel.refreshFailed("Проверьте версию службы сайта.")
                    if (operation !in setOf("open", "status")) {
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
                            "source", "folder", "components", "site-update", "ownerLogin", "gc")) {
                        notice = "Результат неизвестен. Проверьте состояние сайта и журнал перед повтором."
                    } else if (operation.startsWith("preflight")) {
                        notice = "Проверка недоступна. Проверьте адрес и версию службы сайта."
                    } else if (operation == "sync" || operation == "recover") {
                        notice = "Результат не подтверждён. Обновите состояние и проверьте журнал."
                    }
                    if (notice.isEmpty()) notice = "Не удалось получить состояние сайта. Повторите проверку."
                    panel = panel.refreshFailed("Обновите состояние, проверьте настройки сайта и права управления.")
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
        resetRelease()
        folder = null
        notice = "Проверяем папку…"
        startTask("folder") {
            try {
                folder = withContext(Dispatchers.IO) { readSiteFolder(context, tree) }
                notice = ""
                if (source == "folder") search()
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
    Surface(modifier.fillMaxWidth(), shape = RoundedCornerShape(8.dp),
        color = MaterialTheme.colorScheme.surfaceVariant,
        border = BorderStroke(1.dp, if (error) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.outlineVariant)) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp), content = content)
    }
}

@Composable
internal fun SiteNotice(c: MirrorController) {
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
internal fun RuntimeErrorNote(c: MirrorController) {
    val text = siteRuntimeErrorText(c.runtimeError) ?: return
    SiteCard(error = true) {
        Text("Служба сайта обновлена с ошибкой", style = MaterialTheme.typography.titleSmall,
            color = MaterialTheme.colorScheme.error)
        Text(text, style = MaterialTheme.typography.bodySmall)
    }
}

@Composable
internal fun SiteBusy(c: MirrorController) {
    val job = c.task ?: return
    if (c.siteUpdateProgress) return
    Text("Если прекратить ожидание, сервер может продолжить работу.", style = MaterialTheme.typography.bodySmall)
    LinearProgressIndicator(Modifier.fillMaxWidth())
    TextButton(onClick = { job.cancel() }, modifier = Modifier.heightIn(min = 48.dp)) {
        Text("Прекратить ожидание")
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
internal fun MirrorSiteTab(c: MirrorController) {
    VpsPanel {
        VpsTitle("Сайт")
        VpsInput("Адрес HTTPS", c.domain.removePrefix("https://"), c.canChange) {
            val address = it.trim()
            c.domain = if (address.isEmpty() || "://" in address) address else "https://$address"
            c.domainEdited = true
            c.report = null
        }
        VpsHint("Домен без https://. Проверим сертификат перед включением.")
        SiteChoice("Режим", listOf("Лёгкий", "Полный"), if (c.lightSite) 0 else 1, c.canChange) {
            c.lightSite = it == 0
            c.typeEdited = true
            c.report = null
        }
        VpsHint("Лёгкий — скачивание файлов. Полный — с кабинетом владельца.")
    }
    VpsPanel {
        SiteAction("Проверить HTTPS", { c.run("https") }, c.canChange && c.origin.isNotBlank() && c.planAddress == c.origin)
        SiteAction("Проверить состояние", { c.run("status") })
        SiteAction("Проверка без изменений", { c.run(if (c.lightSite) "preflight-light" else "preflight") },
            c.canChange && c.planAddress.isNotBlank())
        c.panel.https?.let { VpsHint(it.text) }
    }
    c.report?.let { SitePreflightReport(c, it) }
}

@Composable
internal fun MirrorOwnerTab(c: MirrorController, onOpen: (String?) -> Unit) {
    VpsPanel {
        VpsTitle("Доступ владельца")
        if (!c.full) {
            VpsHint("Для кабинета владельца сохраните полный режим сайта.")
            return@VpsPanel
        }
        Text("Логин владельца", style = MaterialTheme.typography.labelMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant)
        SelectionContainer {
            Text(c.existingLogin.ifBlank { "—" }, style = MaterialTheme.typography.bodyLarge,
                fontWeight = FontWeight.SemiBold)
        }
        c.links.loginUrl?.let { link ->
            Text(link, style = MaterialTheme.typography.bodyMedium)
            FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                SiteAction("Войти на сайт", { onOpen(link) })
                SiteAction("Копировать адрес входа", { c.copyLink(link) })
            }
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
        }
    }
}

@Composable
internal fun MirrorAdvancedTab(c: MirrorController, pick: () -> Unit) {
    VpsPanel {
        VpsTitle("Дополнительно")
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            if (c.configured || c.legacy) {
                if (c.enabled) SiteAction("Отключить", { c.action = "disable" }, c.canChange)
                else SiteAction("Включить", { c.action = "enable" }, c.canChange && c.panel.https?.canEnable == true)
            }
            if (c.configured) SiteAction("Очистить кэш", { c.action = "gc" }, c.canChange && !c.dirty)
        }
        if (c.compatible) {
            SiteAction("Загрузить MSI и APK", {
                c.selectTab(MirrorTab.UPDATES)
                if (c.source == "folder") pick() else {
                    c.sourceFolder = true
                    c.sourceEdited = true
                }
            }, c.canChange && !c.dirty, modifier = Modifier.fillMaxWidth())
            VpsHint(if (c.source == "folder") "Выберите папку с подписанным комплектом."
                else "Для публикации с устройства сохраните ручной источник на вкладке «Обновления».")
        }
    }
    VpsPanel {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            VpsTitle("Журнал", Modifier.weight(1f))
            TextButton({ c.run("journal") },
                enabled = c.ready && c.task == null && (c.configured || c.legacy || c.origin.isNotBlank())) {
                Text("Обновить журнал")
            }
        }
        SelectionContainer { VpsHint(c.log.ifBlank { c.panel.statusText }) }
    }
    if (c.pending != null || (c.configured && c.ready && c.source == null && c.origin.isNotBlank())) {
        VpsPanel {
            if (c.pending?.legacy == true) {
                Text("Осталась незавершённая синхронизация прежней версии. Её результат недоступен. Проверьте журнал сайта.",
                    style = MaterialTheme.typography.bodySmall)
            } else if (c.pending != null) {
                SiteAction("Проверить результат синхронизации", { c.run("recover") }, enabled = c.ready && c.task == null)
            }
            if (c.pending?.legacy == true || c.pending?.unknown == true) {
                SiteAction("Завершить проверку после просмотра журнала", { c.action = "ack" },
                    enabled = c.log.isNotEmpty() && c.ready && c.task == null)
            } else if (c.pending == null && c.configured && c.ready) {
                if (c.source == null) {
                    SiteAction("Синхронизировать", { c.action = "sync" }, enabled = c.enabled && c.canChange)
                }
            }
        }
    }
    if (c.configured && c.supported) {
        VpsPanel {
            VpsTitle("Удаление сайта")
            VpsHint("Данные и публикации перенесутся в закрытый архив на VPS. VPN и другие сайты сохранятся.")
            VpsButton({ c.action = "remove" }, c.canChange, Modifier.fillMaxWidth()) {
                Text("Удалить сайт", color = MaterialTheme.colorScheme.error)
            }
        }
    }
}

@Composable
internal fun OwnerFirstDialog(c: MirrorController) {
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
            TextButton({ c.cancelOwnerDialog() }, enabled = !dialog.busy, modifier = safeDialogFocus().heightIn(min = 48.dp)) {
                Text("Отмена")
            }
        },
    )
}

@Composable
internal fun OwnerSuccessDialog(c: MirrorController, onOpen: (String?) -> Unit) {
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
internal fun OwnerCloseWarningDialog(c: MirrorController) {
    if (!c.ownerCloseWarning) return
    AlertDialog(
        onDismissRequest = { c.ownerStay() },
        title = { Text("Пароль не сохранён") },
        text = { Text("Пароль ещё не сохранён. Закрыть без сохранения? После закрытия пароль больше не покажем.") },
        confirmButton = {
            Button({ c.ownerStay() }, modifier = safeDialogFocus().heightIn(min = 48.dp)) { Text("Остаться") }
        },
        dismissButton = {
            TextButton({ c.ownerForceClose() }, modifier = Modifier.heightIn(min = 48.dp)) {
                Text("Закрыть без сохранения")
            }
        },
    )
}

@Composable
internal fun MirrorActionDialog(c: MirrorController) {
    val operation = c.action ?: return
    var confirmation by remember(operation, c.origin) { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = { c.action = null },
        title = { Text("Сайт загрузок") },
        text = {
            Column(Modifier.heightIn(max = 420.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(when (operation) {
                    "setup" -> if (!c.legacy) "Настроить сайт ${c.planAddress}? Публикация выполняется отдельно." else "Заменить сайт MIGA на ${c.planAddress.ifBlank { c.origin }}? После успешной проверки " +
                        "MIGA заменит прежнюю главную страницу и пакеты MIGA на этом адресе. Неизвестные файлы и VPN не изменятся."
                    "apply-full" -> "Применить настройки полного портала на ${c.planAddress.ifBlank { c.domain }}? " +
                        "MIGA проверит адрес, порты 80 и 443 и сертификат. VPN не перезапускается, настройки подключения не меняются."
                    "apply-light" -> "Применить настройки лёгкого сайта на ${c.planAddress.ifBlank { c.domain }}? " +
                        "Публичный доступ к порталу будет отключён. Сервер повторно проверит условия. VPN не перезапустится."
                    "reset" -> "Сбросить пароль владельца ${c.existingLogin.ifBlank { "" }} на ${c.origin}? " +
                        "Прежний пароль перестанет действовать. Двухфакторная проверка сохранится, остальные сеансы завершатся."
                    "gc" -> "Очистить старые выпуски из кэша? Действующая публикация сохранится."
                    "remove" -> "Удалить сайт ${c.origin}? Сайт будет снят с публикации, данные архивированы на VPS. VPN не изменится."
                    "source" -> "Сохранить источник ${if (c.sourceFolder) "из папки" else "GitHub"} и канал ${c.selectedChannel}? Релизы не изменятся."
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
                    "setup" -> if (c.legacy) "Заменить сайт MIGA" else "Настроить сайт"
                    "reset" -> "Получить доступ"
                    "disable" -> "Отключить сайт"
                    "enable" -> "Включить сайт"
                    else -> "Подтвердить"
                })
            }
        },
        dismissButton = {
            TextButton({ c.action = null }, modifier = safeDialogFocus().heightIn(min = 48.dp)) { Text("Отмена") }
        },
    )
}

@Composable
internal fun MirrorProgressDialog(c: MirrorController) {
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

/** One ViewModel per VPS identity; several SSH cards may show their panels side by side. */
internal fun mirrorViewModelKey(identity: VpnIdentity): String =
    "mirror:${identity.host}:${identity.publicKey}"

private tailrec fun Context.findActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findActivity()
    else -> null
}

@Composable
internal fun MirrorPanel(connection: SiteConnection, identity: VpnIdentity, detail: String, onClose: () -> Unit) {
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
    var started by remember(controller) { mutableStateOf(false) }
    LaunchedEffect(controller) {
        if (!controller.opened) controller.togglePanel()
        started = true
    }
    if (controller.opened) MirrorWindow(controller, pickFolder, ::open, detail)
    else if (started) LaunchedEffect(controller) { onClose() }
}
