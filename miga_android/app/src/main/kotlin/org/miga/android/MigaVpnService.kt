package org.miga.android

import android.app.Notification
import org.miga.android.update.UpdateMarker
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.IntentFilter
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.graphics.drawable.Icon
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.VpnService
import android.os.Build
import android.os.Handler
import androidx.core.app.ServiceCompat
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import android.util.Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import org.miga.core.ConnectionController
import org.miga.core.ConnectionOwnerResolver
import org.miga.core.ConnectionState
import org.miga.core.MultiTunnelEngine
import org.miga.core.PublicRoutes
import org.miga.core.RetryScheduler
import org.miga.core.ServerTransport
import org.miga.core.StaticIpv4RuleSet
import org.miga.core.StatsTaskScheduler
import org.miga.core.TunnelPacketLimits
import java.io.Closeable
import java.net.InetAddress
import java.util.UUID
import java.util.concurrent.ThreadLocalRandom

class MigaVpnService : VpnService() {
    private val main = Handler(Looper.getMainLooper())
    private var tun: ParcelFileDescriptor? = null
    private val history = lazy { SyntheticHistory(applicationContext) }
    private val syntheticHistory by history
    private var poolCaptured = false
    private var syntheticDnsEnabled = false
    private var engine: MultiTunnelEngine? = null
    private var auxiliaryDnsTcp: AuxiliaryDnsTcpClient? = null
    private var eventDispatcher: ServerEventDispatcher? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var probeScope: CoroutineScope? = null
    private val physicalPaths = mutableMapOf<Network, Map<String, PhysicalPath?>>()
    private val progress = ConnectionProgress()
    private val controllers = linkedMapOf<String, ConnectionController<Network>>()
    private val transports = mutableMapOf<String, ProtocolTransport>()
    private var directController: ConnectionController<Network>? = null
    private var captureMode = CaptureMode.ASSIGNED_APPS
    private var replyCheck: Runnable? = null
    private var generation = 0L
    private var captureGeneration = 0L

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            VpnLaunchCoordinator.cancelAll(this)
            stopSession()
            return START_NOT_STICKY
        }
        ensureForeground()
        val requestId = intent?.getLongExtra(EXTRA_REQUEST_ID, -1L) ?: -1L
        if (tun != null || controllers.isNotEmpty()) {
            PendingSession.discard(requestId)
            return START_NOT_STICKY
        }
        val queued = PendingSession.take(requestId)
        if (queued == null ||
            (queued.source == VpnLaunchSource.UPDATE_BACKGROUND &&
                UpdateMarker(this).read()?.vpnWasActive != true)) {
            release()
            stopSelf(startId)
            return START_NOT_STICKY
        }
        try {
            install(queued.settings)
            // A successful establish + applied snapshot acknowledges the handoff.
            // Do not consume the intent of a newer APK still awaiting confirmation.
            val marker = UpdateMarker(this)
            val saved = marker.read()
            if (saved != null && (saved.toVersionCode == BuildConfig.VERSION_CODE.toLong() ||
                    saved.stage == UpdateMarker.STAGE_FAILED)) marker.cancelVpnRestore()
        } catch (ex: Exception) {
            release()
            if (queued.source == VpnLaunchSource.BOOT) {
                val reason = if (ex is EstablishNullException) {
                    when {
                        VpnLaunchCoordinator.isAnotherVpnActive(this) -> AutoRestoreFailureReason.OTHER_VPN_ACTIVE
                        VpnService.prepare(this) != null -> AutoRestoreFailureReason.PERMISSION_REVOKED
                        else -> AutoRestoreFailureReason.START_FAILED
                    }
                } else {
                    VpnLaunchCoordinator.classifyAutoRestoreFailure(ex)
                }
                VpnBootStateStore.recordBootFailure(this, VpnBootStateStore.bootKey(this), reason)
                VpnState.update(Phase.IDLE, "VPN is off")
            } else {
                VpnState.update(Phase.UNAVAILABLE, "VPN startup failed: ${ex.javaClass.simpleName}")
            }
            stopSelf(startId)
        }
        return START_NOT_STICKY
    }

    private fun ensureForeground() {
        val type = if (Build.VERSION.SDK_INT >= 34) ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE else 0
        ServiceCompat.startForeground(this, NOTIFICATION_ID, notification(), type)
    }

    private class EstablishNullException : IllegalStateException("VPN TUN was not established")

    private var installed: SessionSettings? = null

    internal fun usesProfile(id: String) = installed?.profiles?.containsKey(id) == true

    internal fun transitProfile(route: String, client: String?, mirror: String, port: Int?): String? =
        installed?.profiles?.entries?.singleOrNull { (_, session) ->
            if (session.outer != null) return@singleOrNull false
            val entry = runCatching { parseServerQr(session.invitation) }.getOrNull() ?: return@singleOrNull false
            entry.pinned && entry.address == mirror && (port == null || (entry.entryPort ?: entry.firstPort) == port) &&
                (entry.clientId == route || entry.clientId == client)
        }?.key

    internal fun adminTarget(profile: ServerProfile, expected: VpnIdentity): VpnAdminTarget? {
        if (installed?.profiles?.get(profile.id)?.matchesAdminMirror(profile) != true) return null
        return adminTarget(profile.id, expected)
    }

    private fun adminTarget(profileId: String, expected: VpnIdentity): VpnAdminTarget? {
        val profile = installed?.profiles?.get(profileId) ?: return null
        val (_, key, client) = profile.loginKey.split('/').takeIf { it.size == 3 } ?: return null
        val identity = VpnIdentity(profile.serverAddress, key)
        if (identity != expected || transports[profileId]?.sessionReady() != true) return null
        return VpnAdminTarget(profileId, identity, client)
    }

    internal fun hasAdministrationTransport(profile: ServerProfile, target: VpnAdminTarget): Boolean {
        val session = installed?.profiles?.get(target.profileId) ?: return false
        requireMatchingAdminSession(session, profile, target)
        return administrationTransport(target) != null
    }

    private fun administrationTransport(target: VpnAdminTarget): ProtocolTransport? =
        transports[target.profileId]?.takeIf {
            current === this && adminTarget(target.profileId, target.identity) == target
        }

    internal suspend fun requestSessionAdmin(target: VpnAdminTarget, operation: UUID, command: JSONObject,
                                             isCurrent: () -> Boolean): JSONObject {
        val payload = command.toString().toByteArray(Charsets.UTF_8)
        return withContext(Dispatchers.Main.immediate) {
            requireAdministrationRoute(isCurrent)
            val transport = administrationTransport(target)
                ?: throw AdministrationPreflightError("session_not_ready")
            val original = installed?.profiles?.get(target.profileId)
            val response = withContext(Dispatchers.IO) { transport.requestSessionAdmin(operation, payload, isCurrent) }
            val remaining = installed?.profiles?.get(target.profileId)
            verifyAdministrationTransport(transport, administrationTransport(target),
                (current === this@MigaVpnService && original != null && remaining === original) ||
                    (current == null && installed == null), command, response)
            response
        }
    }

    internal suspend fun checkAdministrationUdp(target: VpnAdminTarget, ticket: JSONObject, confirmEntry: Boolean, measurement: UdpMeasurement?,
                                                isCurrent: () -> Boolean): Boolean =
        withContext(Dispatchers.Main.immediate) {
            requireAdministrationRoute(isCurrent)
            val transport = administrationTransport(target) ?: throw AdministrationError("session_changed")
            val confirmed = withContext(Dispatchers.IO) { transport.checkAdministrationUdp(ticket, confirmEntry, measurement, isCurrent) }
            if (administrationTransport(target) !== transport) throw AdministrationError("session_changed")
            confirmed
        }

    internal fun updateControlPorts(profileId: String, profile: ServerSession, saved: SavedSettings) {
        val previous = installed ?: return
        val active = previous.profiles[profileId] ?: return
        if (active.outer != null) return // Keep the applied mirror until a complete session refresh.
        transports[profileId]?.setControlPorts(profile)
        installed = previous.withControlPorts(profileId, profile, saved)
        if (refreshJob?.isActive == true) refreshPackages()
        VpnState.applied(saved)
    }

    internal fun forgetUnusedProfile(id: String) {
        val previous = installed ?: return
        installed = previous.withoutUnusedProfile(id)
        if (refreshJob?.isActive == true) refreshPackages()
        VpnState.applied(installed?.source)
    }

    override fun onCreate() {
        super.onCreate()
        current = this
        val filter = IntentFilter().apply {
            addAction(Intent.ACTION_PACKAGE_ADDED)
            addAction(Intent.ACTION_PACKAGE_REMOVED)
            addAction(Intent.ACTION_PACKAGE_REPLACED)
            addDataScheme("package")
        }
        androidx.core.content.ContextCompat.registerReceiver(this, packagesChanged, filter,
            androidx.core.content.ContextCompat.RECEIVER_NOT_EXPORTED)
    }

    internal fun replace(expected: SavedSettings, next: SessionSettings): SessionSettings {
        check(Looper.myLooper() == Looper.getMainLooper())
        val previous = checkNotNull(installed) { "VPN отключён" }
        check(previous.source === expected && tun != null) { "Сессия уже изменилась" }
        if (mayKeepTransport(previous, next)) {
            replaceKeepingTransport(previous, next)
            return previous
        }
        try {
            install(next)
        } catch (ex: Exception) {
            if (installed !== previous) {
                release(keepForeground = true)
                try { install(previous) }
                catch (rollback: Exception) {
                    release()
                    VpnState.update(Phase.UNAVAILABLE, "Не удалось восстановить VPN")
                    stopSelf()
                    throw IllegalStateException("VPN отключён. Восстановить прежний маршрут не удалось.", rollback)
                }
            }
            throw IllegalStateException("Изменения не применены. Действует прежняя конфигурация VPN.", ex)
        }
        return previous
    }

    private data class PreparedCapture(val builder: Builder, val uidProfiles: Map<Int, String?>,
                                       val allowed: Map<String, Int>, val capturePool: Boolean)
    private var allowedPackages = emptyMap<String, Int>()
    private var refreshJob: Job? = null
    private var refreshControllers: ((SessionSettings) -> Unit)? = null
    private val packagesChanged = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            if (intent.action == Intent.ACTION_PACKAGE_REMOVED && intent.getBooleanExtra(Intent.EXTRA_REPLACING, false)) return
            refreshPackages()
        }
    }

    private fun refreshPackages(retry: Boolean = true) {
        refreshJob?.cancel()
        val previous = installed ?: return
        val saved = previous.source ?: return
        if (previous.captureMode == CaptureMode.FULL_PUBLIC_IPV4) return
        val mixed = previous.captureMode == CaptureMode.PUBLIC_IPV4_RULES
        refreshJob = probeScope?.launch {
            if (!retry) kotlinx.coroutines.delay(1_000)
            try {
                val (apps, assignments) = withContext(Dispatchers.IO) {
                    packageManager.getInstalledApplications(0).associate { it.packageName to it.uid }.let { it to RoutePlan(saved, it).captureApps() }
                }
                if (installed !== previous) return@launch
                val active = assignments.filterKeys { it in apps }
                val allowed = apps.filterKeys { it in active }
                val owners = assignedUidProfiles(active, apps)
                // Publish owner changes before secret lookup. Unavailable assigned
                // profiles must never be treated as unassigned DIRECT traffic.
                engine?.updateUidProfiles(owners)
                if (!mixed && allowed.isEmpty()) return@launch // Never establish an unrestricted TUN.
                if (active == previous.assignments && (mixed || allowed == allowedPackages)) return@launch
                val next = withContext(Dispatchers.IO) {
                    SettingsRepository(DataStoreSettings(applicationContext), KeystoreSecretStore(applicationContext)) { true }
                        .snapshot(apps.keys, mixed, saved, packageUids = apps)
                }
                if (installed !== previous) return@launch
                if (mixed) {
                    installed = next
                    refreshControllers?.invoke(next)
                    updateOverall()
                } else {
                    replace(saved, next)
                }
            } catch (cancelled: kotlinx.coroutines.CancellationException) {
                throw cancelled
            } catch (failure: Exception) {
                Log.w("MigaVpnService", "Package refresh failed: ${failure.javaClass.simpleName}")
                if (retry && installed === previous) refreshPackages(retry = false)
            }
        }
    }

    private fun prepareCapture(settings: SessionSettings, syntheticPoolAvailable: Boolean? = null): PreparedCapture {
        val builder = Builder().setSession("M.I.G.A.").setMtu(TunnelPacketLimits.TUN_MTU)
            .setBlocking(false).addAddress(TUN_IPV4_ADDRESS, 32).addDnsServer("1.1.1.1")
            .setUnderlyingNetworks(null)
        // Always capture public IPv6 for apps covered by this VPN, even before
        // the server is ready. The engine gates selected packets on capability.
        builder.addAddress(TUN_IPV6_ADDRESS, 128).addRoute("2000::", 3)
        for (route in PublicRoutes.publicCidrs()) builder.addRoute(route.address.toAddress(), route.prefix)
        val hasDomainRules = settings.domainRules.isNotEmpty()
        val available = syntheticPoolAvailable ?: (hasDomainRules && poolAvailable(getSystemService(ConnectivityManager::class.java)))
        val capturePool = shouldCaptureSyntheticPool(available, hasDomainRules, syntheticHistory.hasReservations)
        val installedPackages = packageManager.getInstalledApplications(0).associate { it.packageName to it.uid }
        val assignments = settings.captureAssignments(installedPackages)
        val captured = assignments.toMutableMap()
        if (settings.captureMode == CaptureMode.ASSIGNED_APPS) {
            captured.keys.retainAll(installedPackages.keys)
            val names = captured.keys.iterator()
            while (names.hasNext()) {
                try { builder.addAllowedApplication(names.next()) }
                catch (_: PackageManager.NameNotFoundException) { names.remove() }
            }
            check(captured.isNotEmpty()) { "Ни одно из выбранных приложений не установлено. Правила сохранены." }
        }
        val uidProfiles = assignedUidProfiles(captured, installedPackages)
        return PreparedCapture(builder, uidProfiles.toMap(), installedPackages.filterKeys { it in captured }, capturePool)
    }

    private fun establishPreparedCapture(prepared: PreparedCapture): Pair<ParcelFileDescriptor, Boolean> {
        val pauseDns = !prepared.capturePool && syntheticDnsEnabled
        if (pauseDns) updateSyntheticDns(false)
        // A DNS worker may have reserved its first slot while the builder was being prepared.
        val capturePool = prepared.capturePool || syntheticHistory.hasReservations
        try {
            if (capturePool) prepared.builder.addRoute("198.18.0.0", 15).addRoute("fd53:4d49:4741:24::", 64)
            val replacement = prepared.builder.establish() ?: throw EstablishNullException()
            return replacement to capturePool
        } catch (failure: Exception) {
            if (pauseDns) updateSyntheticDns(poolCaptured && poolAvailable(getSystemService(ConnectivityManager::class.java)))
            throw failure
        }
    }

    private fun mayKeepTransport(previous: SessionSettings, next: SessionSettings): Boolean {
        if (!sameSimpleModeTransport(previous, next)) return false
        val id = next.profiles.keys.single()
        return controllers[id]?.let { controller ->
            transportIsReady(id, controller.token)
        } == true
    }

    private fun transportIsReady(id: String, token: Long) =
        controllers[id]?.token == token && transports[id]?.sessionReady() == true

    private fun replaceKeepingTransport(previous: SessionSettings, next: SessionSettings) {
        val oldEngine = checkNotNull(engine)
        val delivery = checkNotNull(eventDispatcher)
        val id = next.profiles.keys.single()
        val token = checkNotNull(controllers[id]).token
        val transport = checkNotNull(transports[id])
        val prepared = prepareCapture(next)
        ++captureGeneration
        runCatching { auxiliaryDnsTcp?.close() }
        auxiliaryDnsTcp = null
        try { oldEngine.close() }
        catch (error: Exception) {
            release()
            VpnState.update(Phase.UNAVAILABLE, "Не удалось остановить предыдущую обработку трафика")
            stopSelf()
            throw IllegalStateException("VPN отключён. Предыдущую обработку трафика остановить не удалось.", error)
        }
        engine = null
        try {
            installCapture(next, prepared, id, token, transport, delivery)
        } catch (error: Exception) {
            try {
                engine?.close()
                engine = null
                installCapture(previous, prepareCapture(previous), id, token, transport, delivery)
            } catch (rollback: Exception) {
                release()
                VpnState.update(Phase.UNAVAILABLE, "Не удалось восстановить VPN")
                stopSelf()
                throw IllegalStateException("VPN отключён. Восстановить прежний маршрут не удалось.", rollback)
            }
            throw IllegalStateException("Изменения не применены. Действует прежняя конфигурация VPN.", error)
        }
    }

    private fun installCapture(settings: SessionSettings, prepared: PreparedCapture, id: String, token: Long,
                               transport: ProtocolTransport, delivery: ServerEventDispatcher) {
        val previousTun = checkNotNull(tun)
        val (replacement, capturePool) = establishPreparedCapture(prepared)
        tun = replacement
        previousTun.close()
        poolCaptured = capturePool
        val created = createEngine(settings, prepared.uidProfiles, delivery)
        created.attach(ServerTransport(id, token, transport.lease(), transport, settings.profiles.getValue(id).serverIp))
        if (settings.domainRules.isNotEmpty()) auxiliaryDnsTcp = AuxiliaryDnsTcpClient(created) { socket -> protect(socket) }
        captureMode = settings.captureMode
        installed = settings
        allowedPackages = prepared.allowed
        VpnState.applied(settings.source)
        refreshPackages()
        updateOverall()
    }

    private fun install(settings: SessionSettings, prepared: PreparedCapture = prepareCapture(settings)) {
        if (settings.captureMode == CaptureMode.PUBLIC_IPV4_RULES)
            check(DirectSupport.available(this)) { "DIRECT native library is missing for this ABI" }
        ensureForeground()
        val (replacement, capturePool) = establishPreparedCapture(prepared)
        val cleanup = if (tun != null) release(keepForeground = true) else null
        tun = replacement
        check(cleanup == null) { cleanup.orEmpty() }
        VpnBootStateStore.markEstablished(this)
        val session = ++generation
        captureMode = settings.captureMode
        progress.reset()
        VpnState.begin()
        val manager = getSystemService(ConnectivityManager::class.java)
        val sendRecovery = SendRecovery()
        val knownIds = settings.profiles.keys + settings.source?.profiles.orEmpty().map { it.id }
        val delivery = ServerEventDispatcher(knownIds, object : StatsTaskScheduler {
            override fun post(task: Runnable, delayMillis: Long) { main.postDelayed(task, delayMillis) }
            override fun remove(task: Runnable) { main.removeCallbacks(task) }
        }, { id, token, stats ->
            if (generation == session && controllers[id]?.token == token) {
                val noResponse = VpnState.status.value.servers[id]?.noResponse == true
                val priorReplies = VpnState.status.value.servers[id]?.stats?.received ?: 0
                VpnState.updateServerStats(id, stats)
                VpnState.updateServerResponse(id, transports[id]?.dataPathNoResponse(SystemClock.elapsedRealtime()) == true)
                if ((priorReplies == 0L && stats.received > 0) ||
                    noResponse && VpnState.status.value.servers[id]?.noResponse == false) updateOverall()
            }
        }, { id, token ->
            if (generation == session && controllers[id]?.token == token) safeConnectionEvent {
                val sent = VpnState.status.value.servers[id]?.stats?.sent ?: 0L
                if (sendRecovery.allow(id, token, sent, SystemClock.elapsedRealtime(),
                        engine?.readerAlive(id, token) == true)) controllers[id]?.failed(token)
            }
        })
        eventDispatcher = delivery
        poolCaptured = capturePool
        val created = createEngine(settings, prepared.uidProfiles, delivery)
        if (settings.domainRules.isNotEmpty()) auxiliaryDnsTcp = AuxiliaryDnsTcpClient(created) { socket -> protect(socket) }
        val scheduler = RetryScheduler { delay, task ->
            val runnable = Runnable { task() }
            main.postDelayed(runnable, delay)
            Closeable { main.removeCallbacks(runnable) }
        }
        val retiredTokens = mutableMapOf<String, Long>()
        fun addServer(id: String, profile: ServerSession) {
            // Local to this controller, including across its transport replacements.
            var verifyRoute = false
            VpnState.updateServerState(id, ConnectionState.WAITING_NETWORK)
            controllers[id] = ConnectionController(scheduler,
                { base -> ThreadLocalRandom.current().nextLong(-base / 5, base / 5 + 1) },
                { network: Network -> network.networkHandle },
                { network: Network, token: Long ->
                    openTransport(id, profile, network, session, token, verifyRoute) { verifyRoute = it }
                },
                { state, _ -> if (generation == session) {
                    VpnState.updateServerState(id, state)
                    updateOverall()
                } },
                rebind = { network: Network, token: Long -> rebindTransport(id, network, token, force = false) },
                recover = { network: Network, token: Long -> rebindTransport(id, network, token, force = true) },
                networkLossGraceMillis = 3_000, initialToken = retiredTokens[id] ?: 0L)
        }
        settings.profiles.forEach { (id, profile) -> addServer(id, profile) }
        if (settings.captureMode == CaptureMode.PUBLIC_IPV4_RULES) {
            VpnState.updateDirectState(ConnectionState.WAITING_NETWORK)
            directController = ConnectionController(scheduler,
                { base -> ThreadLocalRandom.current().nextLong(-base / 5, base / 5 + 1) },
                { network: Network -> network.networkHandle },
                { network: Network, token: Long -> openDirect(network, created, session, token) },
                { state, _ -> if (generation == session) {
                    VpnState.updateDirectState(state)
                    updateOverall()
                } })
        }
        val seen = mutableSetOf<Network>()
        val ranks = mutableMapOf<Network, Int>()
        val pending = mutableMapOf<Network, Job>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
        probeScope = scope
        fun measure(network: Network) {
            if (network in pending) return
            val profiles = (installed ?: settings).profiles
            val job = scope.launch(start = CoroutineStart.LAZY) {
                val paths = measurePhysicalPaths(profiles) { profile ->
                    PhysicalPathProbe(this@MigaVpnService, profile).measure(network)
                }
                pending.remove(network)
                val currentRank = ranks[network] ?: return@launch
                if (generation != session || network !in seen) return@launch
                physicalPaths[network] = paths
                safeConnectionEvent {
                    controllers.forEach { (id, controller) ->
                        controller.available(network, currentRank)
                        if (controller.activeNetwork == network && transports[id]?.updatePhysicalPath(network, paths[id]) == true)
                            controller.failed(controller.token)
                    }
                }
            }
            pending[network] = job
            job.start()
        }
        refreshControllers = { next ->
            val profiles = next.profiles
            for (id in controllers.keys - profiles.keys) {
                val removed = controllers.remove(id)!!
                retiredTokens[id] = removed.token
                removed.close()
                VpnState.removeServer(id)
            }
            for (id in profiles.keys - controllers.keys) {
                addServer(id, profiles.getValue(id))
            }
            ranks.keys.forEach(::measure)
        }
        fun forget(network: Network) {
            pending.remove(network)?.cancel()
            ranks.remove(network)
            physicalPaths.remove(network)
            controllers.values.forEach { it.lost(network) }
        }
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { if (generation == session) seen.add(network) }
            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                if (generation == session && network in seen) safeConnectionEvent {
                    val priority = rank(caps)
                    directController?.available(network, priority)
                    if (priority == null) forget(network) else {
                        ranks[network] = priority
                        pending.remove(network)?.cancel()
                        measure(network)
                    }
                }
            }
            override fun onLinkPropertiesChanged(network: Network, properties: android.net.LinkProperties) {
                if (generation == session) safeConnectionEvent { refreshSyntheticCapture(manager, session) }
            }
            override fun onLost(network: Network) {
                if (generation == session) {
                    seen.remove(network)
                    safeConnectionEvent {
                        refreshSyntheticCapture(manager, session)
                        if (generation != session) return@safeConnectionEvent
                        forget(network)
                        directController?.lost(network)
                    }
                }
            }
        }
        val request = NetworkRequest.Builder().addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN).build()
        show(Phase.WAITING, "Waiting for a physical network")
        manager.registerNetworkCallback(request, callback, main)
        networkCallback = callback
        replyCheck = object : Runnable {
            override fun run() {
                if (generation != session) return
                val now = SystemClock.elapsedRealtime()
                safeConnectionEvent {
                    // getAllNetworks also checks visible VPNs outside the physical-network callback.
                    refreshSyntheticCapture(manager, session, networkChanged = false)
                    if (generation != session) return@safeConnectionEvent
                    ranks.keys.forEach(::measure)
                    controllers.forEach { (id, controller) ->
                        val transport = transports[id] ?: return@forEach
                        if (controller.activeNetwork != null && engine?.readerAlive(id, controller.token) == false) {
                            controller.failed(controller.token)
                            return@forEach
                        }
                        if (transport.checkDataPath(now)) {
                            controller.failed(controller.token)
                        }
                        VpnState.updateRevision(id, transports[id]?.negotiatedRevision() ?: 0)
                        VpnState.updateServerResponse(id, transports[id]?.dataPathNoResponse(now) == true)
                        val refusal = transport.refusal()
                        VpnState.updateServerRefusal(id, refusal?.reason ?: 0, refusal?.retryAfterMs ?: 0)
                    }
                }
                if (generation != session) return
                engine?.let {
                    VpnState.updateInputDrops(it.inputDrops)
                    VpnState.addUnknownOwnerDrops(it.unknownOwnerDrops)
                    VpnState.updateDirectCounters(it.directCounters)
                    VpnState.updateDnsCounters(it.dnsCounters)
                }
                updateOverall()
                main.postDelayed(this, 5_000)
            }
        }.also { main.postDelayed(it, 5_000) }
        installed = settings
        allowedPackages = prepared.allowed
        VpnState.applied(settings.source)
        refreshPackages()
    }

    private fun refreshSyntheticCapture(manager: ConnectivityManager, session: Long, networkChanged: Boolean = true) {
        if (generation != session) return
        val settings = installed ?: return
        if (engine == null) return
        val hasDomainRules = settings.domainRules.isNotEmpty()
        if (!networkChanged && !poolCaptured && !hasDomainRules) return
        val availability = syntheticPoolAvailability(manager)
        reconcileSyntheticCapture(poolCaptured, availability, hasDomainRules, syntheticDnsEnabled, networkChanged,
            hasReservations = { syntheticHistory.hasReservations }, updateDns = ::updateSyntheticDns) {
            val previousTun = tun
            try {
                // VPN routes are fixed at establish(). Keep the applied settings and app allowlist.
                val prepared = prepareCapture(settings, availability == SyntheticPoolAvailability.AVAILABLE)
                if (prepared.capturePool != poolCaptured) install(settings, prepared)
            } catch (failure: Exception) {
                if (generation != session || tun !== previousTun) throw failure
                // The old capture is still active with synthetic DNS disabled. Retry
                // on the next network event or the existing periodic connection check.
                Log.w("MigaVpnService", "Synthetic DNS capture update failed", failure)
            }
        }
    }

    private fun createEngine(settings: SessionSettings, uidProfiles: Map<Int, String?>,
                             delivery: ServerEventDispatcher): MultiTunnelEngine {
        val capture = ++captureGeneration
        delivery.beginCapture(capture)
        val full = settings.captureMode == CaptureMode.FULL_PUBLIC_IPV4
        val manager = getSystemService(ConnectivityManager::class.java)
        val duplicate = ParcelFileDescriptor.dup(tun!!.fileDescriptor)
        val device = try { TunPacketDevice(duplicate) } catch (ex: Exception) { duplicate.close(); throw ex }
        val adapter = AndroidConnectionOwnerResolver(manager)
        val resolver = ConnectionOwnerResolver { flow -> adapter.ownerUid(flow) }
        val created = MultiTunnelEngine(device, resolver, uidProfiles, "",
            { SystemClock.elapsedRealtime() },
            { id, token, stats -> delivery.offerStats(id, token, stats, capture) },
            { id, token -> delivery.offerFailure(id, token, capture) },
            { main.post {
                if (captureGeneration == capture) {
                    val cleanup = release()
                    VpnState.update(Phase.UNAVAILABLE, "VPN TUN failed${cleanup?.let { "; $it" } ?: ""}")
                    stopSelf()
                }
            } },
            rules = StaticIpv4RuleSet(if (settings.captureMode == CaptureMode.PUBLIC_IPV4_RULES)
                settings.ipv4Rules else emptyList()),
            allowDirect = settings.captureMode == CaptureMode.PUBLIC_IPV4_RULES,
            domainRules = org.miga.core.DomainRuleSet(if (settings.captureMode == CaptureMode.PUBLIC_IPV4_RULES)
                settings.domainRules else emptyList(), skipConflicts = true),
            fullProfileId = if (full) settings.profiles.keys.single() else null,
            udpObserver = if (full) null else resolver,
            exchangeEcho = { request -> exchangeDirectEcho(this, request) },
            syntheticSlots = syntheticHistory,
            auxiliaryDnsTcp = { query -> auxiliaryDnsTcp?.submit(query) })
        engine = created
        updateSyntheticDns(poolCaptured && poolAvailable(manager))
        created.start()
        return created
    }

    private fun updateSyntheticDns(enabled: Boolean) {
        engine?.networkChanged(enabled)
        syntheticDnsEnabled = enabled
    }

    internal fun readyPath3(id: String): Pair<Network, Long>? =
        transports[id]?.readyPath3()?.takeIf { it.first == controllers[id]?.activeNetwork }

    private fun rebindTransport(id: String, network: Network, token: Long, force: Boolean): Boolean {
        val transport = transports[id] ?: return false
        if (controllers[id]?.token != token) return false
        if (engine?.readerAlive(id, token) != true) return false
        val path = physicalPaths[network]?.get(id)
        if (!force && !transport.updatePhysicalPath(network, path)) return true
        if (!transport.canRebind()) return false
        return try {
            val enabled = poolCaptured && poolAvailable(getSystemService(ConnectivityManager::class.java))
            if (!force || enabled != syntheticDnsEnabled) updateSyntheticDns(enabled)
            if (force) engine?.resetRouteDns(id, token) { auxiliaryDnsTcp?.retire(id, token) }
            transport.rebind(network, path)
            true
        } catch (ex: Exception) {
            false
        }
    }

    private fun openTransport(id: String, profile: ServerSession, network: Network,
                              session: Long, token: Long, verifyRoute: Boolean,
                              onRetired: (Boolean) -> Unit): Closeable {
        val transport = protocols.open(this, network, profile, physicalPaths[network]?.get(id))
        try {
            val recoveredRoute = transport as? ProtocolV2Transport
            if (verifyRoute) recoveredRoute?.requireRouteVerification()
            val server = ServerTransport(id, token, transport.lease(), transport, profile.serverIp)
            check(generation == session)
            eventDispatcher?.advance(id, token)
            checkNotNull(engine).attach(server)
            transports[id] = transport
            return Closeable {
                if (transports.remove(id, transport)) onRetired(recoveredRoute?.needsRouteVerification() == true)
                try { engine?.detach(id, token) }
                finally {
                    auxiliaryDnsTcp?.retire(id, token)
                    transport.close()
                }
            }
        } catch (ex: Exception) {
            transport.close()
            throw ex
        }
    }

    private fun openDirect(network: Network, created: MultiTunnelEngine,
                           session: Long, token: Long): Closeable {
        val stack = HevDirectPacketStack(this, network,
            { bytes -> created.offerDirectResponse(token, bytes) },
            { main.post {
                if (generation == session && directController?.token == token)
                    safeConnectionEvent { directController?.failed(token) }
            } })
        try {
            check(generation == session)
            created.attachDirect(stack, token)
            return Closeable { created.detachDirect(token) }
        } catch (ex: Exception) { stack.close(); throw ex }
    }

    private fun updateOverall() {
        val servers = VpnState.status.value.servers
        val states = servers.values.map { it.state }
        val noReply = servers.values.count { it.noResponse }
        val busy = servers.values.count { it.refusalReason != 0 }
        val directState = VpnState.status.value.directState
        val summary = progress.measure(servers, if (captureMode == CaptureMode.PUBLIC_IPV4_RULES) directState
            else ConnectionState.RUNNING, { transports[it]?.dataPathReady() == true },
            { transports[it]?.legacyDataPathActive() == true })
        val phase = summary.phase
        val authenticated = summary.authenticated
        val running = states.count { it == ConnectionState.RUNNING }
        val message = "$running/${states.size} local transports running; $authenticated authenticated; $noReply without valid replies; $busy busy" +
            if (captureMode == CaptureMode.PUBLIC_IPV4_RULES) "; DIRECT ${directState ?: "waiting"}" else ""
        if (VpnState.status.value.phase != phase || VpnState.status.value.message != message ||
            VpnState.status.value.readyCount != summary.ready) show(phase, message, summary.ready)
    }

    private fun safeConnectionEvent(action: () -> Unit) {
        try { action() } catch (ex: Exception) {
            val cleanup = release()
            VpnState.update(Phase.UNAVAILABLE, "Connection cleanup failed: ${ex.javaClass.simpleName}${cleanup?.let { "; $it" } ?: ""}")
            stopSelf()
        }
    }

    private fun rank(caps: NetworkCapabilities?): Int? {
        if (caps == null || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) ||
            !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) ||
            !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return null
        return when {
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> 0
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> 1
            caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> 2
            else -> null
        }
    }

    private fun show(phase: Phase, message: String, ready: Int = 0) {
        if (VpnState.status.value.phase != phase) Log.i("MigaVpnState", "phase=$phase $message")
        VpnState.update(phase, message, ready)
        ensureForeground()
    }

    override fun onRevoke() {
        if (Looper.myLooper() != main.looper) {
            main.post { onRevoke() }
            return
        }
        if (current !== this) return
        VpnBootStateStore.markRevoked(this)
        UpdateMarker(this).cancelVpnRestore()
        val cleanup = release()
        VpnState.update(Phase.REVOKED, "VPN permission revoked${cleanup?.let { "; $it" } ?: ""}")
        stopSelf()
        super.onRevoke()
    }

    override fun onDestroy() {
        unregisterReceiver(packagesChanged)
        if (current === this) current = null
        val cleanup = release()
        if (cleanup != null) VpnState.update(Phase.UNAVAILABLE, cleanup)
        if (history.isInitialized()) syntheticHistory.close()
        super.onDestroy()
    }

    private fun stopSession() {
        VpnState.update(Phase.STOPPING, "Stopping")
        val cleanup = release()
        if (cleanup == null) VpnState.update(Phase.STOPPED, "Stopped by user")
        else VpnState.update(Phase.UNAVAILABLE, cleanup)
        stopSelf()
    }

    private fun release(keepForeground: Boolean = false): String? {
        refreshJob?.cancel()
        refreshJob = null
        refreshControllers = null
        allowedPackages = emptyMap()
        probeScope?.cancel()
        probeScope = null
        physicalPaths.clear()
        installed = null
        VpnState.applied(null)
        generation++
        captureGeneration++
        val problems = mutableListOf<String>()
        val callback = networkCallback
        networkCallback = null
        if (callback != null) runCatching { getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(callback) }
            .onFailure { problems.add("network callback ${it.javaClass.simpleName}") }
        replyCheck?.let { main.removeCallbacks(it) }; replyCheck = null
        runCatching { auxiliaryDnsTcp?.close() }.onFailure { problems.add("DNS TCP ${it.javaClass.simpleName}") }
        auxiliaryDnsTcp = null
        runCatching { eventDispatcher?.close() }.onFailure { problems.add("statistics ${it.javaClass.simpleName}") }
        eventDispatcher = null
        val oldControllers = controllers.values.toList()
        controllers.clear()
        val oldDirect = directController
        directController = null
        runCatching { oldDirect?.close() }.onFailure { problems.add("DIRECT ${it.javaClass.simpleName}") }
        oldControllers.forEach { runCatching { it.close() }.onFailure { ex -> problems.add("transport ${ex.javaClass.simpleName}") } }
        runCatching { engine?.close() }.onFailure { problems.add("engine ${it.javaClass.simpleName}") }
        engine = null
        syntheticDnsEnabled = false
        captureMode = CaptureMode.ASSIGNED_APPS
        VpnState.updateDirectState(null)
        val original = tun
        tun = null
        runCatching { original?.close() }.onFailure { problems.add("TUN ${it.javaClass.simpleName}") }
        if (!keepForeground) runCatching { stopForeground(STOP_FOREGROUND_REMOVE) }
            .onFailure { problems.add("foreground ${it.javaClass.simpleName}") }
        return if (problems.isEmpty()) null else "Cleanup failed: ${problems.joinToString()}"
    }

    private fun notification(): Notification {
        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel(CHANNEL, "M.I.G.A. VPN", NotificationManager.IMPORTANCE_LOW))
        val stop = Intent(this, MigaVpnService::class.java).setAction(ACTION_STOP)
        val pending = PendingIntent.getService(this, 1, stop, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val open = PendingIntent.getActivity(this, 2, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val status = VpnState.status.value
        val active = status.phase in setOf(Phase.RUNNING, Phase.PARTIAL, Phase.NO_RESPONSE, Phase.REPLIED, Phase.LEGACY_REPLY,
            Phase.NETWORK_LOST, Phase.WAITING, Phase.RETRYING, Phase.BUSY)
        val running = status.readyCount
        val summary = if (status.phase == Phase.RUNNING && status.servers.size > 1)
            getString(R.string.connection_progress, running, status.servers.size)
            else if (status.phase == Phase.PARTIAL || status.phase == Phase.NO_RESPONSE)
            getString(R.string.notification_problem, running, status.servers.size)
            else if (status.phase == Phase.BUSY) getString(R.string.server_busy)
            else if (active) getString(R.string.notification_servers, running, status.servers.size)
            else if (status.phase == Phase.UNAVAILABLE) getString(R.string.state_unavailable)
            else getString(R.string.state_connecting)
        return Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle(getString(if (active) R.string.notification_title else R.string.notification_starting))
            .setContentText(summary)
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(Icon.createWithResource(this, android.R.drawable.ic_media_pause), getString(R.string.notification_stop), pending).build())
            .build()
    }

    private fun Int.toAddress(): InetAddress = InetAddress.getByAddress(byteArrayOf(
        (this ushr 24).toByte(), (this ushr 16).toByte(), (this ushr 8).toByte(), toByte()))

    companion object {
        @Volatile
        internal var current: MigaVpnService? = null
            private set
        const val ACTION_STOP = "org.miga.android.STOP"
        const val EXTRA_REQUEST_ID = "org.miga.android.REQUEST_ID"
        private const val CHANNEL = "miga_vpn"
        private const val NOTIFICATION_ID = 1001
    }
}
