package org.miga.android

import android.app.ForegroundServiceStartNotAllowedException
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.VpnService
import android.os.Build
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.miga.android.update.UpdateMarker
import java.util.IdentityHashMap

internal class AutoRestoreException(
    val reason: AutoRestoreFailureReason,
    message: String,
    cause: Throwable? = null,
) : IllegalStateException(message, cause)

internal data class LaunchEnvironment(
    val isServiceRunning: () -> Boolean = { MigaVpnService.current != null },
    val isAppliedActive: () -> Boolean = { VpnState.applied.value != null },
    val currentPhase: () -> Phase = { VpnState.status.value.phase },
    val updatePhase: (Phase, String) -> Unit = { phase, msg -> VpnState.update(phase, msg) },
    val beginVpnState: () -> Unit = { VpnState.begin() },
    val isAnotherVpnActive: (Context) -> Boolean = { ctx -> VpnLaunchCoordinator.isAnotherVpnActive(ctx) },
    val isVpnPrepared: (Context) -> Boolean = { ctx -> runCatching { VpnService.prepare(ctx) == null }.getOrDefault(false) },
    val prepareSnapshot: suspend (Context) -> SessionSettings = { ctx -> VpnLaunchCoordinator.prepareBackgroundSnapshot(ctx) },
    val enqueueSession: (VpnLaunchSource, SessionSettings) -> Long = { src, s -> PendingSession.put(src, s) },
    val discardSession: (Long) -> Unit = { id -> PendingSession.discard(id) },
    val clearAllSessions: () -> Unit = { PendingSession.clearAll() },
    val startVpnService: (Context, Long) -> Unit = { ctx, requestId ->
        ContextCompat.startForegroundService(
            ctx,
            Intent(ctx, MigaVpnService::class.java).putExtra(MigaVpnService.EXTRA_REQUEST_ID, requestId),
        )
    },
    val cancelUpdateMarker: (Context) -> Unit = { ctx -> UpdateMarker(ctx).cancelVpnRestore() },
    val readUpdateMarker: (Context) -> UpdateMarker.Marker? = { ctx -> UpdateMarker(ctx).read() },
    val markStoppedByUser: (Context) -> Unit = { ctx -> VpnBootStateStore.markStoppedByUser(ctx) },
    val recordBootFailure: (Context, String, AutoRestoreFailureReason) -> Unit = { ctx, key, reason ->
        VpnBootStateStore.recordBootFailure(ctx, key, reason)
    },
    val mainDispatcher: CoroutineDispatcher = Dispatchers.Main.immediate,
)

internal class LaunchCoordinatorEngine(private val env: LaunchEnvironment) {
    private val scope = CoroutineScope(SupervisorJob() + env.mainDispatcher)
    @Volatile
    private var activeBackgroundJob: Job? = null
    private val lock = Any()

    fun isBackgroundLaunchActive(): Boolean = activeBackgroundJob?.isActive == true

    fun canAcceptAutoLaunch(): Boolean =
        !env.isServiceRunning() &&
            !env.isAppliedActive() &&
            !editsLocked(env.currentPhase()) &&
            !isBackgroundLaunchActive()

    fun launchFromBoot(context: Context, bootKey: String, onFinished: () -> Unit = {}) {
        val app = context.applicationContext ?: context
        scope.launch {
            var finishNotified = false
            fun finishOnce() {
                if (!finishNotified) {
                    finishNotified = true
                    onFinished()
                }
            }
            val currentJob = coroutineContext[Job]
            val accepted = synchronized(lock) {
                if (!canAcceptAutoLaunch()) false
                else {
                    activeBackgroundJob = currentJob
                    true
                }
            }
            if (!accepted) {
                finishOnce()
                return@launch
            }
            try {
                if (env.isAnotherVpnActive(app)) {
                    env.recordBootFailure(app, bootKey, AutoRestoreFailureReason.OTHER_VPN_ACTIVE)
                    return@launch
                }
                if (!env.isVpnPrepared(app)) {
                    env.recordBootFailure(app, bootKey, AutoRestoreFailureReason.PERMISSION_REVOKED)
                    return@launch
                }
                env.updatePhase(Phase.PREPARING, "Checking session settings")
                val settings = try {
                    env.prepareSnapshot(app)
                } catch (timeout: TimeoutCancellationException) {
                    env.recordBootFailure(app, bootKey, AutoRestoreFailureReason.START_FAILED)
                    resetPreparingToIdle()
                    return@launch
                } catch (cancelled: CancellationException) {
                    throw cancelled
                } catch (ex: Throwable) {
                    env.recordBootFailure(app, bootKey, VpnLaunchCoordinator.classifyAutoRestoreFailure(ex))
                    resetPreparingToIdle()
                    return@launch
                }
                if (env.currentPhase() != Phase.PREPARING || !env.isVpnPrepared(app) || env.isAnotherVpnActive(app)) {
                    if (env.isAnotherVpnActive(app)) {
                        env.recordBootFailure(app, bootKey, AutoRestoreFailureReason.OTHER_VPN_ACTIVE)
                        resetPreparingToIdle()
                    } else if (!env.isVpnPrepared(app)) {
                        env.recordBootFailure(app, bootKey, AutoRestoreFailureReason.PERMISSION_REVOKED)
                        resetPreparingToIdle()
                    }
                    return@launch
                }
                env.beginVpnState()
                val requestId = env.enqueueSession(VpnLaunchSource.BOOT, settings)
                try {
                    env.startVpnService(app, requestId)
                } catch (ex: Throwable) {
                    env.discardSession(requestId)
                    val reason = if (VpnLaunchCoordinator.isBackgroundStartRestricted(ex)) {
                        AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED
                    } else {
                        AutoRestoreFailureReason.START_FAILED
                    }
                    env.recordBootFailure(app, bootKey, reason)
                    resetPreparingToIdle()
                }
            } finally {
                synchronized(lock) {
                    if (activeBackgroundJob === currentJob) activeBackgroundJob = null
                }
                finishOnce()
            }
        }
    }

    fun launchFromUpdate(context: Context, savedMarker: UpdateMarker.Marker, onFinished: () -> Unit = {}) {
        val app = context.applicationContext ?: context
        scope.launch {
            var finishNotified = false
            fun finishOnce() {
                if (!finishNotified) {
                    finishNotified = true
                    onFinished()
                }
            }
            val currentJob = coroutineContext[Job]
            val accepted = synchronized(lock) {
                if (!canAcceptAutoLaunch()) false
                else {
                    activeBackgroundJob = currentJob
                    true
                }
            }
            if (!accepted) {
                finishOnce()
                return@launch
            }
            var requestId: Long? = null
            try {
                env.updatePhase(Phase.PREPARING, "Checking session settings")
                val settings = env.prepareSnapshot(app)
                // A stop from the notification, app or OS during IO wins.
                if (env.currentPhase() != Phase.PREPARING) return@launch
                val current = env.readUpdateMarker(app)
                check(current?.sessionId == savedMarker.sessionId && current.vpnWasActive && env.isVpnPrepared(app))
                env.beginVpnState()
                requestId = env.enqueueSession(VpnLaunchSource.UPDATE_BACKGROUND, settings)
                env.startVpnService(app, requestId)
            } catch (cancelled: CancellationException) {
                if (cancelled is TimeoutCancellationException) {
                    requestId?.let(env.discardSession)
                    if (env.currentPhase() in setOf(Phase.PREPARING, Phase.STARTING)) {
                        env.updatePhase(Phase.UNAVAILABLE, "Could not resume VPN after update")
                    }
                } else {
                    requestId?.let(env.discardSession)
                    throw cancelled
                }
            } catch (_: Exception) {
                requestId?.let(env.discardSession)
                if (env.currentPhase() in setOf(Phase.PREPARING, Phase.STARTING)) {
                    env.updatePhase(Phase.UNAVAILABLE, "Could not resume VPN after update")
                }
            } finally {
                synchronized(lock) {
                    if (activeBackgroundJob === currentJob) activeBackgroundJob = null
                }
                finishOnce()
            }
        }
    }

    fun launchForeground(context: Context, source: VpnLaunchSource, settings: SessionSettings): Long {
        val requestId = env.enqueueSession(source, settings)
        try {
            env.startVpnService(context, requestId)
            return requestId
        } catch (ex: Throwable) {
            env.discardSession(requestId)
            throw ex
        }
    }

    fun cancelAll(context: Context) {
        val jobToCancel = synchronized(lock) {
            activeBackgroundJob.also { activeBackgroundJob = null }
        }
        jobToCancel?.cancel()
        env.clearAllSessions()
        env.cancelUpdateMarker(context)
        env.markStoppedByUser(context)
    }

    private fun resetPreparingToIdle() {
        if (env.currentPhase() in setOf(Phase.PREPARING, Phase.STARTING)) {
            env.updatePhase(Phase.IDLE, "VPN is off")
        }
    }
}

object VpnLaunchCoordinator {
    private val engine = LaunchCoordinatorEngine(LaunchEnvironment())

    fun isBackgroundLaunchActive(): Boolean = engine.isBackgroundLaunchActive()

    fun canAcceptAutoLaunch(): Boolean = engine.canAcceptAutoLaunch()

    fun launchFromBoot(context: Context, bootKey: String, onFinished: () -> Unit = {}) =
        engine.launchFromBoot(context, bootKey, onFinished)

    internal fun launchFromUpdate(context: Context, savedMarker: UpdateMarker.Marker, onFinished: () -> Unit = {}) =
        engine.launchFromUpdate(context, savedMarker, onFinished)

    fun launchForeground(context: Context, source: VpnLaunchSource, settings: SessionSettings): Long =
        engine.launchForeground(context, source, settings)

    fun cancelAll(context: Context) = engine.cancelAll(context)

    fun isAnotherVpnActive(context: Context): Boolean {
        if (MigaVpnService.current != null) return false
        return runCatching {
            val manager = context.getSystemService(ConnectivityManager::class.java) ?: return false
            isAnotherVpnActive(
                serviceRunning = false,
                activeNetwork = manager.activeNetwork,
                hasVpnTransport = { net ->
                    manager.getNetworkCapabilities(net)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
                },
            )
        }.getOrDefault(false)
    }

    internal fun isAnotherVpnActive(
        serviceRunning: Boolean,
        activeNetwork: Network?,
        hasVpnTransport: (Network) -> Boolean,
    ): Boolean {
        if (serviceRunning || activeNetwork == null) return false
        return hasVpnTransport(activeNetwork)
    }

    internal fun isBackgroundStartRestricted(throwable: Throwable): Boolean {
        if (Build.VERSION.SDK_INT >= 31 && throwable is ForegroundServiceStartNotAllowedException) return true
        return throwable is SecurityException
    }

    internal suspend fun prepareBackgroundSnapshot(app: Context): SessionSettings = withTimeout(6_000L) {
        withContext(Dispatchers.IO) {
            val store = DataStoreSettings(app)
            val raw = store.read().decode()
            validateAutoRestoreSource(raw)
            val source = routingDefaults(raw)
            val packages = if (source.full.enabled || source.assignments.isEmpty() &&
                source.library.lists.none { it.apps.isNotEmpty() }) emptyMap()
            else app.packageManager.getInstalledApplications(0).associate { it.packageName to it.uid }
            SettingsRepository(store, KeystoreSecretStore(app)) { false }
                .snapshot(packages.keys, DirectSupport.available(app), source, packages)
        }
    }

    internal fun validateAutoRestoreSource(raw: SavedSettings) {
        if (raw.routeProfiles.isEmpty()) {
            throw AutoRestoreException(AutoRestoreFailureReason.NO_PROFILE, "Нет активного сервера")
        }
        if (raw.full.enabled) {
            if (raw.primaryVpnProfile == null) {
                val awaitingInvite = raw.routeProfiles.firstOrNull {
                    (it.id == raw.full.profileId || it.enabled) && it.requiresInvitation
                }
                if (awaitingInvite != null) {
                    throw AutoRestoreException(
                        AutoRestoreFailureReason.INVITATION_REQUIRED,
                        "Введите новое приглашение MIGA для сервера ${awaitingInvite.name}",
                    )
                }
                throw AutoRestoreException(AutoRestoreFailureReason.NO_PROFILE, "Выберите сервер")
            }
            return
        }
        if (raw.enabledVpnProfiles.isEmpty()) {
            val plan = RoutePlan(raw)
            val referenced = plan.apps.values.toSet() + plan.ips.map { it.profileId } + plan.domains.map { it.profileId }
            val awaitingInvite = raw.routeProfiles.firstOrNull { it.requiresInvitation && it.id in referenced }
                ?: raw.routeProfiles.firstOrNull { it.requiresInvitation && referenced.isEmpty() }
            if (awaitingInvite != null) {
                throw AutoRestoreException(
                    AutoRestoreFailureReason.INVITATION_REQUIRED,
                    "Введите новое приглашение MIGA для сервера ${awaitingInvite.name}",
                )
            }
            throw AutoRestoreException(AutoRestoreFailureReason.NO_PROFILE, "Нет активного сервера")
        }
    }

    fun classifyAutoRestoreFailure(throwable: Throwable): AutoRestoreFailureReason {
        val seen = IdentityHashMap<Throwable, Boolean>()
        var current: Throwable? = throwable
        var depth = 0
        while (current != null && depth < 8 && seen.put(current, true) == null) {
            if (current is AutoRestoreException) return current.reason
            if (current is SecretUnavailable) return AutoRestoreFailureReason.INVITATION_REQUIRED
            val message = current.message?.lowercase().orEmpty()
            when {
                message.contains("приглашени") ||
                    message.contains("invitation") ||
                    message.contains("saved keys") -> return AutoRestoreFailureReason.INVITATION_REQUIRED
                message.contains("выберите сервер") ||
                    message.contains("неактивный сервер") ||
                    message.contains("нет активного сервера") ||
                    message.contains("профиль уже удал") ||
                    message.contains("профиль не найден") -> return AutoRestoreFailureReason.NO_PROFILE
                message.contains("конфликт") ||
                    message.contains("choose at least one application") ||
                    message.contains("choose an application") ||
                    message.contains("приложений не установлено") ||
                    message.contains("маршрут") ||
                    message.contains("правил") -> return AutoRestoreFailureReason.INVALID_ROUTING
            }
            current = current.cause
            depth++
        }
        return AutoRestoreFailureReason.START_FAILED
    }
}
