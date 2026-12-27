package org.miga.android

import android.content.Intent
import org.miga.android.update.UpdateInstallEvents
import android.net.VpnService
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.collectAsState
import androidx.core.view.WindowCompat
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.Job
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

internal data class AppCatalogState(
    val apps: List<Pair<String, String>> = emptyList(),
    val loading: Boolean,
    val error: Boolean = false,
)

class MainActivity : ComponentActivity() {
    private val showInstaller: (Intent) -> Unit = { startActivity(it) }

    override fun onPostResume() {
        super.onPostResume()
        model.update.onResumed()
        UpdateInstallEvents.confirmation.attach(showInstaller)
    }

    override fun onPause() {
        UpdateInstallEvents.confirmation.detach(showInstaller)
        model.update.onPaused()
        super.onPause()
    }

    private val model by viewModels<MigaViewModel>()
    private val appsState = mutableStateOf(AppCatalogState(loading = true))
    private var catalogJob: Job? = null
    private val applyError = mutableStateOf("")
    private val applying = mutableStateOf(false)
    private var startJob: Job? = null
    private var startSource = VpnLaunchSource.USER
    private val permission = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val id = model.startCoordinator.vpnResult() ?: return@registerForActivityResult
        if (result.resultCode == RESULT_OK) startServiceIfSafe(id)
        else if (model.startCoordinator.finish(id)) {
            model.preparedSettings = null
            VpnState.update(Phase.IDLE, "VPN permission was declined")
        }
    }

    private var externalFile = mutableStateOf<android.net.Uri?>(null)

    private fun receiveFile(intent: Intent?) {
        val uri = when (intent?.action) {
            Intent.ACTION_VIEW -> intent.data
            Intent.ACTION_SEND -> androidx.core.content.IntentCompat.getParcelableExtra(intent,
                Intent.EXTRA_STREAM, android.net.Uri::class.java)
            else -> null
        }
        externalFile.value = uri?.takeIf { it.scheme == "content" }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        receiveFile(intent)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        receiveFile(intent)
        enableEdgeToEdge()
        val systemBars = WindowCompat.getInsetsController(window, window.decorView)
        setContent {
            val applyingState = model.applying.collectAsState().value
            val applyErrorState = model.applyError.collectAsState().value
            MigaApp(model, appsState.value, DirectSupport.available(this),
                onStart = { source -> prepareStart(source = source) }, onStop = ::stopRequested,
                onDeleteConnection = { id, _ -> model.deleteConnection(id) }, onApply = ::applySettings,
                onExit = ::finish, applying = applyingState, applyError = applyErrorState,
                onRoutesVisible = ::routesVisible,
                onThemeApplied = { dark ->
                    systemBars.isAppearanceLightStatusBars = !dark
                    systemBars.isAppearanceLightNavigationBars = !dark
                },
                externalFile = externalFile.value,
                onFileConsumed = { externalFile.value = null; setIntent(Intent(Intent.ACTION_MAIN)) })
        }
    }

    private fun routesVisible(visible: Boolean) {
        catalogJob?.cancel()
        if (!visible) {
            appsState.value = AppCatalogState(loading = true)
            return
        }
        appsState.value = AppCatalogState(loading = true)
        catalogJob = lifecycleScope.launch {
            try {
                appsState.value = AppCatalogState(apps = withContext(Dispatchers.IO) { catalog() }, loading = false)
            } catch (ex: CancellationException) { throw ex }
            catch (_: Exception) { appsState.value = AppCatalogState(loading = false, error = true) }
        }
    }

    override fun onDestroy() {
        catalogJob?.cancel()
        val pending = if (!isChangingConfigurations || startJob?.isActive == true)
            model.startCoordinator.cancel() else null
        if (pending != null) {
            startJob?.cancel()
            model.preparedSettings = null
            model.queuedRequestId?.let(PendingSession::discard)
            model.queuedRequestId = null
            VpnState.update(Phase.IDLE, "VPN start cancelled")
        }
        super.onDestroy()
    }

    private fun catalog(): List<Pair<String, String>> {
        val launcher = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        return packageManager.queryIntentActivities(launcher, 0)
            .map { it.activityInfo.packageName to it.loadLabel(packageManager).toString() }
            .distinctBy { it.first }.sortedBy { it.second.lowercase() }
    }

    private suspend fun prepareSnapshot(source: SavedSettings, committed: Boolean = false): SessionSettings {
        val installed = withContext(Dispatchers.IO) {
            if (source.full.enabled || source.assignments.isEmpty() && source.library.lists.none { it.apps.isNotEmpty() }) emptyMap()
            else packageManager.getInstalledApplications(0).associate { it.packageName to it.uid }
        }
        return model.snapshot(installed.keys, source, committed, installed)
    }

    private fun applySettings(exit: Boolean) {
        if (model.applying.value) return
        lifecycleScope.launch {
            try {
                withContext(kotlinx.coroutines.NonCancellable) {
                    if (model.performApply { next -> updateVpn(next) } && exit) finish()
                }
            } catch (ex: CancellationException) { throw ex }
            catch (_: Exception) { /* performApply already published applyError */ }
        }
    }

    private suspend fun updateVpn(next: SavedSettings): (suspend () -> Unit)? {
        val live = VpnState.applied.value
        if (live == null) {
            check(!editsLocked(VpnState.status.value.phase)) { "Дождитесь завершения операции VPN." }
            return null
        }
        if (!requiresVpnUpdate(live, next)) return null
        // An incomplete plan must fail preparation before touching the running tunnel.
        if (next.enabledVpnProfiles.isEmpty()) {
            stopRequested()
            val stopped = kotlinx.coroutines.withTimeoutOrNull(15000) { VpnState.status.first { !editsLocked(it.phase) } }
            check(stopped?.phase == Phase.STOPPED) { "Остановка VPN не подтверждена." }
            return { prepareStart(allowDirty = true) }
        }
        val prepared = prepareSnapshot(next)
        val service = checkNotNull(MigaVpnService.current) { "Служба VPN недоступна." }
        val previous = service.replace(live, prepared)
        return { service.replace(next, previous) }
    }

    private fun prepareStart(allowDirty: Boolean = false, source: VpnLaunchSource = VpnLaunchSource.USER) {
        if (source != VpnLaunchSource.USER && !VpnLaunchCoordinator.canAcceptAutoLaunch()) return
        if (VpnLaunchCoordinator.isBackgroundLaunchActive()) return
        if (model.dirty.value && !allowDirty) {
            model.report(IllegalStateException("Сначала примените изменения."))
            return
        }
        val id = model.startCoordinator.begin() ?: return
        startSource = source
        VpnState.update(Phase.PREPARING, "Checking session settings")
        startJob = lifecycleScope.launch {
            try {
                val settings = model.startCoordinator.prepare(id) {
                    prepareSnapshot(model.committedSettings(), committed = true)
                } ?: return@launch
                model.preparedSettings = settings
                val request = VpnService.prepare(this@MainActivity)
                if (!model.startCoordinator.isCurrent(id)) return@launch
                if (request == null) startServiceIfSafe(id) else {
                    VpnState.update(Phase.PREPARING, "Waiting for VPN permission")
                    model.startCoordinator.expectVpnResult(id)
                    permission.launch(request)
                }
            } catch (ex: CancellationException) {
                if (model.startCoordinator.isCurrent(id)) throw ex
            } catch (ex: Exception) {
                model.startCoordinator.forgetVpnResult(id)
                if (model.startCoordinator.finish(id)) {
                    model.preparedSettings = null
                    model.report(ex)
                    VpnState.update(Phase.UNAVAILABLE, "Could not prepare VPN")
                }
            }
        }
    }

    private fun startServiceIfSafe(id: Long) {
        if (!model.startCoordinator.isCurrent(id)) return
        try {
            if (VpnService.prepare(this) != null) {
                if (model.startCoordinator.finish(id)) {
                    model.preparedSettings = null
                    VpnState.update(Phase.IDLE, "VPN permission is required")
                }
                return
            }
            val settings = model.preparedSettings ?: error("Session settings are unavailable")
            if (!model.startCoordinator.isCurrent(id)) return
            VpnState.update(Phase.STARTING, "Starting local tunnel")
            val requestId = VpnLaunchCoordinator.launchForeground(this, startSource, settings)
            model.queuedRequestId = requestId
            model.preparedSettings = null
            model.startCoordinator.finish(id)
        } catch (ex: Exception) {
            model.queuedRequestId?.let(PendingSession::discard)
            model.queuedRequestId = null
            if (model.startCoordinator.finish(id)) {
                model.preparedSettings = null
                VpnState.update(Phase.UNAVAILABLE, "Could not start VPN")
                model.report(ex)
            }
        }
    }

    private fun stopRequested() {
        val preparingOnly = VpnState.status.value.phase == Phase.PREPARING
        model.startCoordinator.cancel()
        startJob?.cancel()
        startJob = null
        model.preparedSettings = null
        model.queuedRequestId?.let(PendingSession::discard)
        model.queuedRequestId = null
        VpnLaunchCoordinator.cancelAll(this)
        if (preparingOnly) VpnState.update(Phase.STOPPED, "Stopped by user")
        else startService(Intent(this, MigaVpnService::class.java).setAction(MigaVpnService.ACTION_STOP))
    }
}
