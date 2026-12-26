package org.miga.android.update

import android.content.Context
import org.miga.android.VpnState
import org.miga.android.tunnelOn
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.SystemClock
import android.util.Log
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.miga.android.BuildConfig
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.net.HttpURLConnection
import java.time.Instant

/** Reject a long stream without copying its excess bytes into the app cache. */
internal fun copySelectedApk(input: InputStream, output: OutputStream, expectedSize: Long) {
    val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
    var remaining = expectedSize
    while (remaining > 0) {
        val count = input.read(buffer, 0, minOf(remaining, buffer.size.toLong()).toInt())
        if (count <= 0) updateFailure(UpdateCodes.SIZE, "selected file is shorter than the manifest")
        output.write(buffer, 0, count)
        remaining -= count
    }
    if (input.read() != -1) updateFailure(UpdateCodes.SIZE, "selected file exceeds the manifest size")
}

/**
 * Reuse decision for an already downloaded APK (MIGA-22 review 4): a cached package is only
 * reused when its size and SHA-256 match the freshly verified signed manifest. The same
 * helper is used by the card's cache probe and by confirmDownload, so a suitable cached
 * package goes straight to verification instead of being downloaded a second time.
 */
internal object UpdateCachedArtifact {
    fun matches(file: File, size: Long, sha256: String, hash: (File) -> String): Boolean {
        if (!file.isFile || file.length() != size) return false
        return runCatching { hash(file) == sha256 }.getOrDefault(false)
    }

    fun find(artifact: File?, cached: File, size: Long, sha256: String, hash: (File) -> String): File? =
        listOfNotNull(artifact, cached).distinct().firstOrNull { matches(it, size, sha256, hash) }

    suspend fun resolve(
        artifact: File?, cached: File, size: Long, sha256: String, hash: (File) -> String,
        consent: UpdateConsent, expectedOfferKey: String?, currentOfferKey: () -> String?,
        download: suspend () -> File,
    ): File? {
        if (expectedOfferKey.isNullOrBlank() || currentOfferKey() != expectedOfferKey) return null
        val existing = withContext(Dispatchers.IO) { find(artifact, cached, size, sha256, hash) }
        if (existing != null) return existing.takeIf { currentOfferKey() == expectedOfferKey }
        if (!consent.allowsDownload(expectedOfferKey, currentOfferKey())) return null
        return download()
    }
}

internal enum class UpdateConsent {
    INSTALL_ONLY, DOWNLOAD_AND_INSTALL;

    fun allowsDownload(expectedOfferKey: String?, currentOfferKey: String?): Boolean =
        this == DOWNLOAD_AND_INSTALL && !expectedOfferKey.isNullOrBlank() && expectedOfferKey == currentOfferKey

}

/** A failed offline check can retain a verified fallback APK but withdraw the remote offer. */
internal class UpdateRecovery(verified: Boolean, local: Boolean, currentOfferKey: String?) {
    private val key = if (local) null else currentOfferKey
    val dismissStage = if (verified && (local || key != null)) UpdateStage.AVAILABLE else UpdateStage.IDLE

    enum class Retry { CHECK, INSTALL_ONLY, IGNORE }

    fun retry(expectedOfferKey: String?, hasArtifact: Boolean): Retry = when {
        key != null && expectedOfferKey != null && key != expectedOfferKey -> Retry.IGNORE
        dismissStage == UpdateStage.IDLE || !hasArtifact -> Retry.CHECK
        key != expectedOfferKey -> Retry.IGNORE
        else -> Retry.INSTALL_ONLY
    }
}

internal enum class UpdateStage {
    IDLE,
    CHECKING,
    AVAILABLE,
    DOWNLOADING,
    VERIFYING,
    NEEDS_PERMISSION,
    INSTALLING,
    WAITING_USER,
    SUCCEEDED,
    NO_UPDATE,
    PAUSED,
    FAILED,
}

/** R3.1: the four paths that must pass through the same pre-install revalidation. */
internal enum class RevalidationReason {
    FRESH_DOWNLOAD,
    RETRY_CACHED,
    RETURN_FROM_SETTINGS,
    BEFORE_COMMIT,
}

internal enum class UpdateFailurePhase { CHECK, BEFORE_INSTALL, INSTALL }

internal data class UpdateUiState(
    val stage: UpdateStage = UpdateStage.IDLE,
    val installedVersionName: String = "",
    val installedVersionCode: Long = 0,
    val release: AndroidRelease? = null,
    val releaseDate: Long = 0,
    val downloaded: Long = 0,
    val total: Long = 0,
    val errorCode: String? = null,
    val details: String? = null,
    val failurePhase: UpdateFailurePhase? = null,
    val sourceBusy: Boolean = false,
    val checkOrigin: String? = null,
    val checkedAt: Long = 0,
    val successVersionName: String? = null,
    val tunnelWasActive: Boolean = false,
    val localSource: Boolean = false,
    val localManifestName: String? = null,
    val localApkName: String? = null,
    val artifactReady: Boolean = false,
    /** Monotonic id of the latest check; lets the UI react once to a manual result. */
    val checkId: Long = 0,
    /** True when the current check was started by the user ("Проверить сейчас"). */
    val manualCheck: Boolean = false,
    /** A verified signed manifest is still in memory for the local-APK fallback. */
    val fallbackManifestAvailable: Boolean = false,
    val busy: Boolean = false,
    /** Persistent warning when the installed version was revoked by a saved manifest. */
    val revokedWarning: String? = null,
    /** Persistent warning while a signed `revoked:true` manifest pauses the channel. */
    val pausedWarning: String? = null,
)

/** Restore through the normal foreground start path once settings are loaded. */
internal interface TunnelControl {
    fun isActive(): Boolean
    fun start()
}

/**
 * Update state machine for the About card: check -> (signer/applicability gate) -> download ->
 * verify -> PackageInstaller. All verification is delegated to [UpdateVerifier] and
 * [ApkIdentityCheck]; the coordinator only sequences side effects.
 *
 * Revocation from every authenticated manifest is persisted before any policy early-return
 * (ARCH-A-REVOCATION.md R1). The artifact `sequence` is still recorded only after the APK
 * passed size/hash/identity (F-04/R2.4), so a retry with the same manifest is allowed.
 */
internal class UpdateCoordinator(
    private val context: Context,
    private val scope: CoroutineScope,
    private var verifier: UpdateVerifier = UpdateVerifier(),
    private val installer: UpdateInstaller = UpdateInstaller(context),
    private val inspector: ApkInspector = ApkInspector(context),
    private val stateStore: UpdateStateStore = UpdateStateStore(context),
    private val marker: UpdateMarker = UpdateMarker(context),
    private val sourceStore: UpdateSourceStore = UpdateSourceStore(context),
    private val hasDraft: () -> Boolean = { false },
) {
    private val mutable = MutableStateFlow(UpdateUiState())
    val state: StateFlow<UpdateUiState> = mutable.asStateFlow()
    private val mutableOffer = MutableStateFlow<UpdateOffer?>(null)
    /** Verified in-memory proposal for the in-app card; null until a check succeeds. */
    val offer: StateFlow<UpdateOffer?> = mutableOffer.asStateFlow()
    private val lastShown = UpdateLastShownStore(context)
    /**
     * Long-lived presentation state of the in-app update card (MIGA-22 D1). It lives as long
     * as the coordinator (ViewModel/application), not as long as the page composable, so the
     * confirmed show and its in-memory mark survive page switches, background and
     * configuration changes.
     */
    val notice = UpdateNoticeController()
    private val noticeOwner = UpdateNoticeOwner(notice, scope, lastShown)
    private val autoChecks = UpdateAutoCheckSchedule(
        networkAvailable = { networkAvailableForUpdate() },
        // B4 review 6: the continuous INTERNET && VALIDATED period is measured by the
        // monotonic elapsedRealtime clock, not by wall time (which can jump).
        monotonicClock = { SystemClock.elapsedRealtime() },
    )
    private var sourceGeneration = 0L
    @Volatile private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private val networkLock = Any()
    @Volatile private var closed = false

    var tunnel: TunnelControl? = null
        set(value) {
            field = value
            if (value != null && restorePending) restoreTunnel()
        }
    private var resumed = false
    private var restorePending = false
    private val permissionReturn = PermissionReturn()
    private var job: Job? = null
    private val checks = UpdateCheckFlight()
    private var queuedSourceCheck: Job? = null
    private var drainingDownload = false
    private var verified: VerifiedUpdate? = null
    private var artifact: File? = null
    /** Offer context the user confirmed and the artifact/session belongs to. */
    private var acceptedOfferKey: String? = null
    private var localManifest: ByteArray? = null
    /** Authenticated envelope bytes kept for the pre-handoff re-check (R3). */
    private var manifestBytes: ByteArray? = null
    /** When the manifest was first accepted; bounds how long a cached verification is valid. */
    private var acceptedAt: Long = 0
    private val handoff = UpdateHandoff()
    private var activeSessionId: Int? = null
    private val installFlight = SingleFlight()
    private val pending = UpdatePending(context)
    private val cacheState = context.getSharedPreferences("update_cache", Context.MODE_PRIVATE)
    private val cache = UpdateApkCache(File(context.cacheDir, "update"), { file ->
        val apk = inspector.inspect(file)
        val installed = installedApp()
        apk.packageName == installed.packageName && apk.packageName == UpdateDefaults.PACKAGE_NAME &&
            apk.signerSha256 == listOf(installed.signerSha256) &&
            (file.name == "verified.apk" || file.name == "MIGA-${apk.versionName}.apk")
    }, { Log.w(TAG, it) },
        verifiedHash = { cacheState.getString("verified_sha256", null) },
        rememberHash = { cacheState.edit().putString("verified_sha256", it).apply() },
    )

    private fun cacheJob(block: suspend UpdateApkCache.Transaction.() -> Unit) = scope.launch {
        cache.serialized(pending::artifactPath, block)
    }
    private var monitor: Job? = null
    private fun retryCacheCleanup() {
        cacheJob { /* The serialized operation always sweeps on exit. */ }
    }

    fun needsInstallPermission() = !installer.canInstallPackages()

    private fun watchSession(id: Int) {
        monitor?.cancel()
        monitor = scope.launch {
            while (activeSessionId == id) {
                delay(1500)
                if (activeSessionId != id) break
                reconcileSession(id)
            }
        }
    }

    private fun reconcileSession(id: Int) {
        val stored = marker.read() ?: return
        if (stored.sessionId != id) return
        if (stored.stage != UpdateMarker.STAGE_COMMITTED ||
            (currentInstalled()?.versionCode ?: 0) >= stored.toVersionCode) {
            activeSessionId = null
            replayMarker()
            return
        }
        when (installer.sessionState(id, stored.status)) {
            InstallSessionState.GONE -> {
                UpdateInstallEvents.confirmation.finish(id)
                activeSessionId = null
                finishFailedInstall()
                showContinuation()
            }
            InstallSessionState.UNKNOWN -> publish {
                it.copy(stage = UpdateStage.WAITING_USER, busy = true, errorCode = UpdateCodes.INSTALL_BUSY)
            }
            InstallSessionState.PROMPT -> {
                if (artifact?.isFile == true) showContinuation()
                else if (initialization.isCompleted && leavePrompt())
                    resetHandoff(UpdateCodes.MISSING_APK, null)
            }
            InstallSessionState.RUNNING -> publish { it.copy(stage = UpdateStage.WAITING_USER, busy = true, errorCode = null) }
        }
    }

    private fun showContinuation() {
        if (artifact?.isFile == true) {
            publish { it.copy(stage = UpdateStage.NEEDS_PERMISSION, busy = false, artifactReady = true) }
        } else if (activeSessionId == null) {
            resetHandoff(UpdateCodes.MISSING_APK, null)
        }
    }

    // A pending confirmation cannot be replayed after process death. Release only
    // its inactive session before handing the verified bytes back to Android.
    private fun leavePrompt(): Boolean {
        val id = activeSessionId ?: return true
        val stored = marker.read() ?: return false
        if (stored.sessionId != id || stored.stage != UpdateMarker.STAGE_COMMITTED ||
            installer.sessionState(id, stored.status) != InstallSessionState.PROMPT ||
            !installer.retirePrompt(id, stored.status)) {
            return false
        }
        UpdateInstallEvents.confirmation.finish(id)
        activeSessionId = null
        finishFailedInstall()
        return true
    }

    fun discardPending() {
        if (mutable.value.stage != UpdateStage.NEEDS_PERMISSION || job?.isActive == true || !leavePrompt()) return
        invalidateInstall()
        retryCacheCleanup()
        localManifest = null
        publish { UpdateUiState(installedVersionName = it.installedVersionName, installedVersionCode = it.installedVersionCode) }
    }

    private var autoJob: Job? = null
    @Volatile private var currentSource: UpdateSource =
        UpdateSource(UpdateSourceKind.OFFICIAL, UpdateDefaults.OFFICIAL_ORIGIN, UpdateSourcePriority.DEFAULT)

    /**
     * B4: startup is always verified again (last-check is only display state), then the
     * planner drives the 24 h daily interval and the 1/5/15/60 min network retry ladder.
     * A single wall-clock loop also notices clock changes in either direction.
     */
    fun startAutomaticChecks() {
        if (closed || autoJob?.isActive == true) return
        registerNetworkRecovery()
        autoJob = scope.launch {
            initialization.join()
            while (isActive) {
                automaticTick()
                delay(500)
            }
        }
    }

    private fun automaticTick() {
        autoChecks.automaticTick(
            canStart = { !operationInFlight && canStartCheck(preserveInstallResult = true) },
            startAutomatic = { startCheck(manual = false) },
        )
    }

    private fun networkAvailableForUpdate(): Boolean {
        val manager = context.getSystemService(ConnectivityManager::class.java) ?: return false
        val capabilities = manager.getNetworkCapabilities(manager.activeNetwork) ?: return false
        return capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
            capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
    }

    private fun registerNetworkRecovery() {
        if (BuildConfig.APPLICATION_ID != UpdateDefaults.PACKAGE_NAME) return
        synchronized(networkLock) {
            if (closed || networkCallback != null) return
            val manager = context.getSystemService(ConnectivityManager::class.java) ?: return
            val callback = object : ConnectivityManager.NetworkCallback() {
                // B4 review 6: onAvailable only announces the network. It is NOT a validated
                // connectivity signal: the schedule starts its monotonic stability period on
                // the first INTERNET && VALIDATED capability confirmation for this network.
                override fun onAvailable(network: Network) {
                    if (isActiveDefaultNetwork(network)) autoChecks.onNetworkAvailable(network.networkHandle)
                }
                override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
                    // Ignore late capability callbacks of a network that is no longer the
                    // active default; only the current network may validate or revoke.
                    if (!isActiveDefaultNetwork(network)) return
                    // The active default network is authoritative here even if its
                    // onAvailable was missed or raced with the activeNetwork query. For the
                    // already tracked network this is a no-op (same id); a different id is a
                    // real switch and resets the previous network's stability.
                    autoChecks.onNetworkAvailable(network.networkHandle)
                    autoChecks.onNetworkCapabilitiesChanged(
                        network.networkHandle,
                        capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET),
                        capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED),
                    )
                }
                override fun onLost(network: Network) {
                    // The schedule ignores a lost id that is not the currently tracked
                    // network, so a late onLost of a replaced network changes nothing.
                    autoChecks.onNetworkLost(network.networkHandle)
                }
            }
            try {
                manager.registerDefaultNetworkCallback(callback)
                networkCallback = callback
            } catch (error: Exception) {
                Log.w(TAG, "network recovery callback unavailable: ${error.message}")
            }
        }
    }

    private fun isActiveDefaultNetwork(network: Network): Boolean {
        val manager = context.getSystemService(ConnectivityManager::class.java) ?: return false
        return manager.activeNetwork?.networkHandle == network.networkHandle
    }

    /**
     * Releases the long-lived resources owned by this coordinator. MigaViewModel.onCleared
     * calls this: the registered default-network callback was previously never removed and
     * kept the coordinator, its Context and scope alive after the Activity went away.
     * Idempotent and safe against a close racing with startAutomaticChecks/registration.
     */
    fun close() {
        if (closed) return
        closed = true
        autoJob?.cancel()
        autoJob = null
        synchronized(networkLock) {
            val callback = networkCallback
            networkCallback = null
            if (callback != null) {
                try {
                    context.getSystemService(ConnectivityManager::class.java)
                        ?.unregisterNetworkCallback(callback)
                } catch (error: Exception) {
                    Log.w(TAG, "network recovery callback could not be unregistered: ${error.message}")
                }
            }
        }
    }

    /**
     * One read attempt of the reminder mark. A failure is returned as
     * [UpdateLastShownRead.Failed]; it is not an empty history and the caller must not
     * admit a card from it. Only CancellationException escapes.
     */
    suspend fun readLastShownMark(): UpdateLastShownRead = lastShown.read()

    /**
     * True when the package of this exact verified offer is already available locally: either
     * the in-memory artifact verified by this process, or a cached APK whose size and SHA-256
     * match the freshly verified signed manifest. The confirmation dialog uses this to show
     * the mockup's "Пакет уже скачан." wording and "Установить"; confirmDownload performs the
     * same check and does not download a second time.
     */
    suspend fun hasUsableCachedArtifact(offerKey: String): Boolean {
        val current = mutableOffer.value ?: return false
        if (current.context.key != offerKey) return false
        val gate = verified ?: return false
        if (gate.manifestSha256 != current.manifestSha256) return false
        val existing = artifact
        val release = gate.release
        return withContext(Dispatchers.IO) {
            val cached = cache.candidate(release)
            UpdateCachedArtifact.find(existing, cached, release.size, release.sha256, UpdateNetwork::hashFile) != null
        }
    }

    /**
     * MIGA-22 D1: called synchronously by the card right after two real rendered frames.
     * Validates the current offer/operation context, lets [UpdateNoticeOwner] commit
     * openKey + lastShownUtcMillis to memory BEFORE any suspension, and hands the DataStore
     * write to the coordinator's long-lived scope. Dismissal, navigation, background or
     * install confirmation can cancel the composable's effect (or the whole page) without
     * losing that mark or re-admitting the same offer. There is a single owner for the
     * write (this coordinator), and [UpdateLastShownStore.reserve] additionally serializes
     * and atomically compares the persisted mark so competing grabs never lower it.
     */
    fun confirmNoticeShown(
        offerKey: String,
        eligible: Boolean,
        nowUtcMillis: Long = System.currentTimeMillis(),
    ): Boolean {
        val current = mutableOffer.value
        val state = mutable.value
        val valid = current != null && current.context.key == offerKey &&
            current.isFreshAt(nowUtcMillis / 1000) && !state.busy &&
            state.stage in setOf(UpdateStage.AVAILABLE, UpdateStage.CHECKING)
        return noticeOwner.confirmFirstFrames(offerKey, eligible && valid, nowUtcMillis)
    }

    /**
     * D4/MIGA-2 п.18: the source is resolved before every check and persistence of the
     * installer seed as a saved choice happens exactly once (see [adoptSeed]).
     */
    private suspend fun effectiveSource(): UpdateSource = withContext(Dispatchers.IO) {
        val resolved = sourceStore.resolve()
        val origin = UpdateSourceAdoption.adopt(resolved, sourceStore.selection())
        if (origin == null) return@withContext resolved
        try {
            // Mirrors Windows UpdateCoordinator.AdoptSeed: adoption is a durability improvement,
            // a failed write must not block checks.
            sourceStore.saveAdoptedSeed(origin)
            Log.i(TAG, "installer seed adopted as saved update source: $origin")
            sourceStore.resolve()
        } catch (error: CancellationException) {
            throw error
        } catch (error: Exception) {
            Log.w(TAG, "installer seed adoption failed: ${error.message}")
            resolved
        }
    }

    suspend fun resolveSource(): UpdateSource = checks.serialized { effectiveSource() }

    /** Last resolved source, for synchronous UI checks (duplicate address etc.). */
    val CurrentSourceSnapshot: UpdateSource
        get() = currentSource

    suspend fun readStoredState(): StoredUpdateState =
        withContext(Dispatchers.IO) { stateStore.readState(UpdateDefaults.CHANNEL) }

    suspend fun sourceAndLastCheck(): Pair<UpdateSource, UpdateLastCheckRecord?>? = checks.serialized {
        val source = try {
            effectiveSource().also { currentSource = it }
        } catch (error: CancellationException) {
            throw error
        } catch (error: Exception) {
            Log.w(TAG, "update source could not be read", error)
            return@serialized null
        }
        val record = withContext(Dispatchers.IO) {
            try {
                sourceStore.lastCheck()?.forSource(source.origin, sourceStore.selection())
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                Log.w(TAG, "last update check could not be read", error)
                null
            }
        }
        source to record
    }

    suspend fun lastCheckRecord(): UpdateLastCheckRecord? = sourceAndLastCheck()?.second

    /** Explicit user choice; only a fully successful preflight may call this. */
    suspend fun saveSiteSource(origin: String): SourceSaveResult =
        selectSource(UpdateSourceKind.SITE, origin) { sourceStore.saveSite(origin) }

    /** «Вернуть по умолчанию» writes an explicit official choice: the installer seed stops applying. */
    suspend fun saveOfficialSource(): SourceSaveResult =
        selectSource(UpdateSourceKind.OFFICIAL, UpdateDefaults.OFFICIAL_ORIGIN) { sourceStore.saveOfficial() }

    private suspend fun selectSource(
        kind: UpdateSourceKind, origin: String, save: suspend () -> Unit,
    ): SourceSaveResult {
        initialization.join()
        return checks.serialized {
            // Once started, finish reconciling the write even if rotation disposes the screen.
            withContext(NonCancellable) {
                val result = withContext(Dispatchers.IO) {
                    persistSource(kind, origin, sourceStore::resolve, save)
                }
                result.actual?.let { source ->
                    val changed = !UpdateOrigin.sameOrigin(currentSource.origin, source.origin) ||
                        currentSource.channel != source.channel
                    if (changed) {
                        sourceGeneration++
                        mutableOffer.value = null
                    }
                    currentSource = source
                    if (result.saved && (changed || result.attempted)) checkSelectedSource(source)
                }
                result
            }
        }
    }

    private fun checkSelectedSource(source: UpdateSource) {
        queuedSourceCheck?.cancel()
        // The saved choice is used by the next manual check if PackageInstaller owns the update.
        if (!canStartCheck(preserveInstallResult = true)) return
        val active = job
        if (active?.isActive == true && !checks.owns(active)) {
            // Let the download or pre-commit validation finish. Recheck ownership after join.
            publish { it.copy(sourceBusy = false, checkOrigin = null) }
            queuedSourceCheck = scope.launch {
                active.join()
                checks.serialized { startCheck(source) }
            }
        } else {
            startCheck(source)
        }
    }

    private suspend fun recordCheck(
        outcome: String, code: String?, version: String?, origin: String?, sourceBusy: Boolean = false,
    ) {
        try {
            withContext(Dispatchers.IO) {
                sourceStore.recordLastCheck(Instant.now(), outcome, code, version, origin, sourceBusy)
            }
        } catch (error: CancellationException) {
            throw error
        } catch (error: Exception) {
            Log.w(TAG, "last update check could not be saved", error)
        }
    }

    suspend fun lastCheckWasBusy(): Boolean {
        val (source, record) = sourceAndLastCheck() ?: return false
        return record?.isSourceBusy(source.origin) == true
    }

    private val initialization: Job = scope.launch {
        withContext(Dispatchers.IO) { refreshInstalled() }
        replayMarker()
        loadStoredRevocation()
        cache.serialized(pending::artifactPath) { loadPendingInstall() }
    }

    init {
        // The Activity can attach while MY_PACKAGE_REPLACED is still preparing
        // the profile. A terminal failure must wake the single foreground retry.
        scope.launch {
            combine(VpnState.status, VpnState.applied) { status, applied -> status.phase to (applied != null) }
                .collect { if (restorePending) restoreTunnel() }
        }
        scope.launch {
            UpdateInstallEvents.events.collect { event ->
                // Results are applied only to the session that produced them.
                if (!SessionRouting.accepts(activeSessionId, event.sessionId)) {
                    Log.w(TAG, "ignoring install event for stale session ${event.sessionId}")
                    return@collect
                }
                if (activeSessionId == null) {
                    // B4.3: after process death accept a callback only when it matches the
                    // persisted committed marker (and its recorded session, when present).
                    val persisted = marker.read()
                    val markerSession = persisted?.sessionId ?: 0
                    val matches = persisted != null &&
                        (markerSession == 0 || event.sessionId == null || event.sessionId == markerSession)
                    if (!matches) {
                        Log.w(TAG, "ignoring install event without a matching committed marker")
                        return@collect
                    }
                }
                when (event) {
                    is InstallEvent.UserActionRequired -> publish {
                        it.copy(stage = UpdateStage.WAITING_USER, busy = true, details = null)
                    }
                    is InstallEvent.Succeeded -> {
                        activeSessionId = null
                        pending.clear()
                        retryCacheCleanup()
                        acceptedOfferKey = null
                        mutableOffer.value = null
                        val installed = currentInstalled()
                        publish {
                            it.copy(
                                stage = UpdateStage.SUCCEEDED,
                                busy = false,
                                successVersionName = installed?.versionName ?: it.release?.versionName,
                                tunnelWasActive = it.tunnelWasActive,
                            )
                        }
                        requestRestore(success = true)
                    }
                    is InstallEvent.Failed -> {
                        val vpnWasActive = marker.read()?.vpnWasActive ?: mutable.value.tunnelWasActive
                        reportInstallFailure(event.code, event.message, vpnWasActive)
                    }
                }
            }
        }
    }

    fun refresh() {
        scope.launch(Dispatchers.IO) { refreshInstalled() }
    }

    private val operationInFlight: Boolean
        get() = job?.isActive == true || queuedSourceCheck?.isActive == true || mutable.value.busy

    /** Checks the channel manifest of the effective source. A local stand manifest wins. */
    fun check() {
        // Manual path: never gated by the automatic planner/backoff. While another operation
        // owns the update flow this is a Busy no-op (not a check outcome, no deadline moves).
        if (operationInFlight) return
        startCheck(manual = true)
    }

    private fun canStartCheck(preserveInstallResult: Boolean): Boolean =
        mutable.value.stage != UpdateStage.NEEDS_PERMISSION &&
            UpdateInstallCheckRules.canStart(activeSessionId, mutable.value, preserveInstallResult)

    /**
     * Returns true only when the check attempt was really registered and started. The
     * automatic schedule uses this as the second admission gate: after its own [canStart]
     * returned true, a refused start keeps the armed network recovery pending (B-1).
     */
    private fun startCheck(selected: UpdateSource? = null, manual: Boolean = false): Boolean {
        if (!canStartCheck(preserveInstallResult = selected != null)) return false
        clearFailedMarker()
        publish {
            it.copy(stage = UpdateStage.CHECKING, busy = true, errorCode = null, details = null,
                sourceBusy = false, checkOrigin = selected?.origin, failurePhase = null, successVersionName = null,
                checkId = it.checkId + 1, manualCheck = manual)
        }
        job = checks.create(scope) {
            // D2: every started check - automatic or manual, with or without a resolved
            // source origin - registers one attempt here and its outcome is reported exactly
            // once, also when the body throws before `origin` is known.
            autoChecks.runAttempt(manual) { executeCheck(selected) }
        }
        job?.start()
        return true
    }

    /**
     * Body of one started check. Returns the outcome for the automatic schedule (or CANCELLED
     * when the result was superseded by a newer source check). CancellationException is
     * rethrown and never swallowed; [startCheck] reports the returned outcome to the
     * long-lived schedule exactly once, whether or not [origin] was resolved.
     */
    private suspend fun executeCheck(selected: UpdateSource?): UpdateCheckOutcome {
        var origin = selected?.origin
        try {
            var generation = sourceGeneration
            val source = checks.serialized {
                (selected ?: effectiveSource()).also {
                    val changed = !UpdateOrigin.sameOrigin(currentSource.origin, it.origin) ||
                        currentSource.channel != it.channel
                    if (changed) {
                        sourceGeneration++
                        mutableOffer.value = null
                    }
                    currentSource = it
                    generation = sourceGeneration
                    publish { state -> state.copy(checkOrigin = it.origin) }
                }
            }
            origin = source.origin
            val installed = installedApp()
            val now = System.currentTimeMillis() / 1000
            val checkVerifier = UpdateVerifier(origin = source.origin)
            val bytes = localManifest ?: withContext(Dispatchers.IO) { UpdateNetwork.fetchManifest(source.origin) }
            val applied = checks.serialized {
                if (generation != sourceGeneration ||
                    !UpdateOrigin.sameOrigin(source.origin, currentSource.origin)) {
                    // A late response from a replaced source must never become the offer.
                    Log.i(TAG, "stale update check result dropped origin=${source.origin}")
                    false
                } else {
                    completeCheck(source, checkVerifier, bytes, installed, now)
                    true
                }
            }
            return if (applied) UpdateCheckOutcome.SUCCESS else UpdateCheckOutcome.CANCELLED
        } catch (exception: CancellationException) {
            throw exception
        } catch (exception: UpdateException) {
            // handleCheckFailure reports the failure state/last-check, also when origin is
            // null; the schedule outcome below no longer depends on the origin being known.
            checks.serialized { handleCheckFailure(exception, origin) }
            return UpdateCheckOutcome.forFailure(exception.code)
        } catch (exception: Exception) {
            Log.w(TAG, "update check failed", exception)
            val code = UpdateCodes.FETCH
            checks.serialized { fail(code, exception.message, UpdateFailurePhase.CHECK, checkOrigin = origin) }
            return UpdateCheckOutcome.forFailure(code)
        }
    }

    private suspend fun completeCheck(
        source: UpdateSource, checkVerifier: UpdateVerifier, bytes: ByteArray, installed: InstalledApp, now: Long,
    ) {
        val authentic = checkVerifier.verifyAuthentic(bytes, now)
        // B1.2: a check is never blocked by a pending permission continuation. A
        // different manifest annuls the cached install; only the same manifest may
        // keep it (and is revalidated again before hand-off).
        if (verified?.manifestSha256 != authentic.manifestSha256) invalidateInstall()
        // A: authority is checked against saved state before any revocation is written.
        val storedBefore = stateStore.readState(UpdateDefaults.CHANNEL)
        checkVerifier.verifySignerAuthority(authentic, storedBefore)
        recordRevocation(authentic)
        recordPauseIfSigned(authentic)
        val stored = stateStore.readState(UpdateDefaults.CHANNEL)
        val result = checkVerifier.verifyPolicy(authentic, installed, stored)
        if (result.retry) {
            Log.i(TAG, "retry allowed seq=${result.payload.sequence} sha=${result.manifestSha256}")
        }
        // R4: a newer trusted manifest without revoked:true lifts the persisted pause.
        if (PauseRules.isPaused(stored) && result.payload.sequence > stored.pauseSequence) {
            stateStore.clearPause(UpdateDefaults.CHANNEL)
        }
        verifier = checkVerifier
        manifestBytes = bytes
        acceptedAt = result.verifiedAt
        val sameManifest = verified?.manifestSha256 == result.manifestSha256
        verified = result
        if (!sameManifest) artifact = null
        recordCheck(UpdateLastCheckRecord.OUTCOME_AVAILABLE, null, result.release.versionName, source.origin)
        publish {
            it.copy(
                stage = UpdateStage.AVAILABLE,
                busy = false,
                installedVersionName = installed.versionName,
                installedVersionCode = installed.versionCode,
                release = result.release,
                releaseDate = result.payload.generatedAt,
                checkedAt = now,
                downloaded = 0,
                total = result.release.size,
                errorCode = null,
                details = null,
                artifactReady = false,
                pausedWarning = null,
                revokedWarning = if (result.installedRevoked) {
                    UpdateTexts.revokedInstalledFix(installed.versionName, result.release.versionName)
                } else it.revokedWarning,
            )
        }
        mutableOffer.value = UpdateOffer.from(source, result, installed, UpdateDefaults.CHANNEL)
    }

    /**
     * Resolves the artifact if needed, then hands it to PackageInstaller. [expectedOfferKey]
     * is the context the user actually confirmed from the card; a changed context or a
     * changed offer at any point of the operation aborts it without installing the old file.
     */
    fun confirmDownload(expectedOfferKey: String?, consent: UpdateConsent) {
        val proposal = verified ?: return
        val release = proposal.release
        val local = localManifest != null
        fun currentKey(): String? = mutableOffer.value?.takeIf {
            localManifest == null && verified === proposal && it.manifestSha256 == proposal.manifestSha256
        }?.context?.key
        if (local) {
            if (expectedOfferKey != null || consent != UpdateConsent.INSTALL_ONLY) return
        } else if (expectedOfferKey == null || expectedOfferKey != currentKey()) return
        if (activeSessionId != null) return
        if (mutable.value.busy || mutable.value.stage in setOf(
                UpdateStage.DOWNLOADING, UpdateStage.VERIFYING, UpdateStage.INSTALLING,
                UpdateStage.WAITING_USER, UpdateStage.NEEDS_PERMISSION, UpdateStage.SUCCEEDED,
            )) return
        if (afterCleanup { confirmDownload(expectedOfferKey, consent) }) return
        acceptedOfferKey = expectedOfferKey
        job = cacheJob {
            var downloading = false
            try {
                var reason = RevalidationReason.RETRY_CACHED
                val candidate = if (local) {
                    artifact?.takeIf { it.isFile } ?: run {
                        fail(UpdateCodes.LOCAL_SOURCE, "сначала выберите APK из файла")
                        return@cacheJob
                    }
                } else {
                    val cached = withContext(Dispatchers.IO) { cache.candidate(release) }
                    UpdateCachedArtifact.resolve(
                        artifact, cached, release.size, release.sha256, UpdateNetwork::hashFile,
                        consent, expectedOfferKey, ::currentKey,
                    ) {
                        val space = withContext(Dispatchers.IO) { UpdateNetwork.availableBytes(context.cacheDir) }
                        if (!consent.allowsDownload(expectedOfferKey, currentKey())) {
                            updateFailure(UpdateCodes.VERIFICATION_STALE, "offer changed before download")
                        }
                        if (space < release.size * 2.2) {
                            updateFailure(UpdateCodes.STORAGE, "needs ${release.size} bytes, available $space")
                        }
                        publish { it.copy(stage = UpdateStage.DOWNLOADING, busy = true, downloaded = 0, total = release.size, errorCode = null) }
                        downloading = true
                        val downloadedFile = withContext(Dispatchers.IO) {
                            UpdateNetwork.download(release, stage()) { downloaded, total ->
                                publish { it.copy(downloaded = downloaded, total = total) }
                            }
                        }
                        downloading = false
                        reason = RevalidationReason.FRESH_DOWNLOAD
                        publish { it.copy(stage = UpdateStage.VERIFYING, downloaded = release.size) }
                        downloadedFile
                    } ?: run {
                        if (currentKey() != expectedOfferKey) return@cacheJob
                        // Installation-only consent cannot authorize replacing a lost or corrupt APK.
                        artifact = null
                        acceptedOfferKey = null
                        handoff.reset()
                        clearPendingInstall()
                        publish {
                            it.copy(stage = UpdateStage.AVAILABLE, busy = false, artifactReady = false,
                                downloaded = 0, errorCode = UpdateCodes.MISSING_APK, details = null, failurePhase = null)
                        }
                        return@cacheJob
                    }
                }
                val gate = revalidateBeforeInstall(candidate, reason)
                if (expectedOfferKey != null && mutableOffer.value?.context?.key != expectedOfferKey) {
                    resetHandoff(UpdateCodes.VERIFICATION_STALE, "offer context changed during download")
                    return@cacheJob
                }
                // F-04/R2.4: record the sequence only after revalidation and identity passed.
                // A failed download or hash stays retryable with the same manifest.
                stateStore.write(
                    UpdateDefaults.CHANNEL,
                    gate.payload.sequence,
                    gate.payload.keyId,
                    gate.manifestSha256,
                    gate.payload.revocationSequence,
                    gate.payload.revokedKeys.toSet(),
                    gate.payload.revokedReleases.toSet(),
                )
                currentCoroutineContext().ensureActive()
                val file = promote(candidate, gate.release.sha256)
                verified = gate
                artifact = file
                handoff.arm(gate, gate.release.sha256)
                publish {
                    it.copy(
                        stage = UpdateStage.VERIFYING, busy = true, artifactReady = true, details = null,
                        revokedWarning = if (gate.installedRevoked) {
                            UpdateTexts.revokedInstalledFix(
                                currentInstalled()?.versionName ?: it.installedVersionName,
                                gate.release.versionName,
                            )
                        } else it.revokedWarning,
                    )
                }
                if (!installer.canInstallPackages()) {
                    savePendingInstall(file)
                    publish { it.copy(stage = UpdateStage.NEEDS_PERMISSION, busy = false) }
                    return@cacheJob
                }
                beginInstall(file)
            } catch (exception: CancellationException) {
                throw exception
            } catch (exception: UpdateException) {
                // A failed download must keep the already verified signed manifest so the
                // user can install the same release from a local APK (point 10 fallback).
                if (downloading || exception.code in TRANSIENT_CODES) fail(exception.code, exception.message)
                else resetHandoff(exception.code, exception.message)
            } catch (exception: Exception) {
                Log.w(TAG, "update download failed", exception)
                if (downloading) fail(UpdateCodes.FETCH, exception.message)
                else resetHandoff(UpdateCodes.FETCH, exception.message)
            }
        }
    }

    // A ready state can be published before the cache transaction finishes its IO sweep.
    // Preserve one click for that exact operation and proposal, then rerun all entry gates.
    private val installAfterCleanup = InstallAfterCleanup(scope)
    private fun afterCleanup(action: () -> Unit): Boolean {
        val current = job
        val proposal = verified
        val file = artifact
        val stage = mutable.value.stage
        return installAfterCleanup.defer(current, {
            !closed && job === current && verified === proposal && artifact === file && mutable.value.stage == stage
        }, action)
    }

    fun onPaused() {
        resumed = false
    }

    fun onResumed() {
        resumed = true
        restoreTunnel()
        activeSessionId?.let { reconcileSession(it) }
        // B1/B5: session and permission continuation are evaluated before any offer/card can
        // be presented. A pending permission/install stage is never treated as AVAILABLE.
        if (permissionReturn.consume() && mutable.value.stage == UpdateStage.NEEDS_PERMISSION &&
            installer.canInstallPackages()) {
            resumePermissionInstall()
        }
        // Real return from background wakes the same single automatic schedule. It re-checks
        // only when there is no fresh verified in-memory offer; a valid one is reused.
        if (initialization.isCompleted) automaticTick()
    }

    /**
     * Explicit "continue installation" for the pending-permission state. Works from the saved
     * APK and manifest without a network check, and still passes the full revalidation.
     */
    fun continueInstall() {
        if (mutable.value.stage != UpdateStage.NEEDS_PERMISSION || afterCleanup { continueInstall() }) return
        val file = artifact
        if (file == null || !file.isFile) {
            if (leavePrompt()) resetHandoff(UpdateCodes.MISSING_APK, null)
            return
        }
        if (!installer.canInstallPackages()) {
            openInstallPermissionSettings()
            return
        }
        if (leavePrompt()) startInstallFromArtifact(file, RevalidationReason.RETRY_CACHED)
    }

    /**
     * R4: the return-from-settings callback and the "continue" button share one guarded path,
     * so a repeated onResume or a fast double tap cannot create a second PackageInstaller
     * session. The result is bound to [activeSessionId].
     */
    private fun startInstallFromArtifact(file: File, reason: RevalidationReason) {
        if (job?.isActive == true) {
            Log.i(TAG, "install hand-off already in flight; ignoring duplicate request")
            return
        }
        publish { it.copy(stage = UpdateStage.VERIFYING, busy = true) }
        job = cacheJob {
            try {
                val gate = revalidateBeforeInstall(file, reason)
                verified = gate
                beginInstall(file)
            } catch (exception: UpdateException) {
                resetHandoff(exception.code, exception.message)
            } catch (exception: Exception) {
                resetHandoff(UpdateCodes.INSTALL, exception.message)
            }
        }
    }

    private fun resumePermissionInstall() {
        if (mutable.value.stage != UpdateStage.NEEDS_PERMISSION ||
            afterCleanup { resumePermissionInstall() } || !installer.canInstallPackages()) return
        val file = artifact ?: return
        if (leavePrompt()) startInstallFromArtifact(file, RevalidationReason.RETURN_FROM_SETTINGS)
    }

    fun openInstallPermissionSettings() {
        if (mutable.value.stage != UpdateStage.NEEDS_PERMISSION) return
        if (installer.openInstallPermissionSettings()) permissionReturn.arm()
        else scope.launch { fail(UpdateCodes.NOT_ALLOWED, null) }
    }

    fun cancelDownload() {
        val download = job ?: return
        if (drainingDownload || mutable.value.stage != UpdateStage.DOWNLOADING) return
        drainingDownload = true
        job = scope.launch {
            try {
                download.cancelAndJoin()
                artifact = null
                handoff.reset()
                clearPendingInstall()
                publish { it.copy(stage = if (verified != null) UpdateStage.AVAILABLE else UpdateStage.IDLE, busy = false, downloaded = 0) }
            } finally {
                drainingDownload = false
            }
        }
    }

    private fun recovery() = UpdateRecovery(verified != null, localManifest != null, mutableOffer.value?.context?.key)

    fun retry(expectedOfferKey: String?) {
        if (mutable.value.busy || afterCleanup { retry(expectedOfferKey) }) return
        when (recovery().retry(expectedOfferKey, artifact != null)) {
            UpdateRecovery.Retry.CHECK -> check()
            UpdateRecovery.Retry.IGNORE -> return
            UpdateRecovery.Retry.INSTALL_ONLY -> {
                clearFailedMarker()
                confirmDownload(expectedOfferKey, UpdateConsent.INSTALL_ONLY)
            }
        }
    }

    fun dismiss() {
        clearFailedMarker()
        clearPendingInstall()
        publish { it.copy(stage = recovery().dismissStage, busy = false, errorCode = null, details = null) }
    }

    fun consumeSuccess() {
        clearPendingInstall()
        mutableOffer.value = null
        acceptedOfferKey = null
        publish { it.copy(stage = UpdateStage.IDLE, successVersionName = null) }
    }

    fun allowLocalSource(): Boolean = BuildConfigBinding.localSourceEnabled()

    /** Stand-only path: verify a manifest picked from a local file instead of HTTPS. */
    fun selectLocalManifest(uri: Uri, displayName: String?) {
        if (!allowLocalSource() || operationInFlight) return
        job = scope.launch {
            try {
                val bytes = withContext(Dispatchers.IO) { readUri(uri, UpdateManifestParser.MAX_ENVELOPE_BYTES) }
                val installed = installedApp()
                val now = System.currentTimeMillis() / 1000
                val authentic = verifier.verifyAuthentic(bytes, now)
                // A: authority is checked against saved state before any revocation is written.
                val storedBefore = stateStore.readState(UpdateDefaults.CHANNEL)
                verifier.verifySignerAuthority(authentic, storedBefore)
                recordRevocation(authentic)
                recordPauseIfSigned(authentic)
                val stored = stateStore.readState(UpdateDefaults.CHANNEL)
                val result = verifier.verifyPolicy(authentic, installed, stored)
                if (PauseRules.isPaused(stored) && result.payload.sequence > stored.pauseSequence) {
                    stateStore.clearPause(UpdateDefaults.CHANNEL)
                }
                Log.i(TAG, "local manifest accepted sequence=${result.payload.sequence} version=${result.release.versionName}")
                manifestBytes = bytes
                acceptedAt = result.verifiedAt
                verified = result
                localManifest = bytes
                artifact = null
                publish {
                    it.copy(
                        stage = UpdateStage.AVAILABLE, busy = false, localSource = true,
                        localManifestName = displayName, localApkName = null, artifactReady = false,
                        installedVersionName = installed.versionName, installedVersionCode = installed.versionCode,
                        release = result.release, releaseDate = result.payload.generatedAt, total = result.release.size,
                        downloaded = 0, checkedAt = now, errorCode = null, details = null,
                        pausedWarning = null,
                        revokedWarning = if (result.installedRevoked) {
                            UpdateTexts.revokedInstalledFix(installed.versionName, result.release.versionName)
                        } else it.revokedWarning,
                    )
                }
            } catch (exception: CancellationException) {
                throw exception
            } catch (exception: UpdateException) {
                Log.w(TAG, "local manifest rejected code=${exception.code}: ${exception.message}")
                handleCheckFailure(exception, origin = null)
            } catch (exception: Exception) {
                Log.w(TAG, "local manifest failed", exception)
                fail(UpdateCodes.LOCAL_SOURCE, exception.message)
            }
        }
    }

    /** Stand-only path: verify a working-copy APK picked from storage against the manifest. */
    fun selectLocalApk(uri: Uri, displayName: String?) {
        if (!allowLocalSource()) return
        startApkImport(uri, displayName)
    }

    /**
     * User-facing fallback (point 10): after a failed download, verify an APK picked by
     * the user against the already verified signed manifest. No manifest is accepted
     * here and the file follows the same normal install path.
     */
    fun selectFallbackApk(uri: Uri, displayName: String?) {
        if (!UpdateFallback.canInstall(mutable.value)) return
        startApkImport(uri, displayName)
    }

    private fun startApkImport(uri: Uri, displayName: String?) {
        if (operationInFlight || manifestBytes == null || !canStartCheck(preserveInstallResult = true)) return
        val accepted = verified ?: return
        publish { it.copy(stage = UpdateStage.VERIFYING, busy = true, errorCode = null, details = null) }
        job = cacheJob { acceptApkFromUri(uri, displayName, accepted) }
    }

    private suspend fun UpdateApkCache.Transaction.acceptApkFromUri(uri: Uri, displayName: String?, accepted: VerifiedUpdate) {
        val release = accepted.release
        try {
            val staged = stage()
            withContext(Dispatchers.IO) {
                context.contentResolver.openInputStream(uri)?.use { input ->
                    staged.outputStream().use { output ->
                        copySelectedApk(input, output, release.size)
                        output.fd.sync()
                    }
                } ?: updateFailure(UpdateCodes.LOCAL_SOURCE, "file could not be opened")
            }
            val gate = revalidateBeforeInstall(staged, RevalidationReason.RETRY_CACHED)
            if (gate.manifestSha256 != accepted.manifestSha256) {
                updateFailure(UpdateCodes.VERIFICATION_STALE, "manifest changed during import")
            }
            stateStore.write(
                UpdateDefaults.CHANNEL,
                accepted.payload.sequence,
                accepted.payload.keyId,
                accepted.manifestSha256,
                accepted.payload.revocationSequence,
                accepted.payload.revokedKeys.toSet(),
                accepted.payload.revokedReleases.toSet(),
            )
            currentCoroutineContext().ensureActive()
            artifact = promote(staged, gate.release.sha256)
            publish { it.copy(stage = UpdateStage.AVAILABLE, busy = false, localApkName = displayName, artifactReady = true, errorCode = null, details = null) }
        } catch (exception: CancellationException) {
            throw exception
        } catch (exception: UpdateException) {
            fail(exception.code, exception.message)
        } catch (exception: Exception) {
            fail(UpdateCodes.LOCAL_SOURCE, exception.message)
        }
    }

    /**
     * R1: persist the authenticated revocation data before any policy check. A write failure
     * is fatal for the check (fail-closed, `UPD_STATE`), but the status stays readable.
     */
    private suspend fun recordRevocation(authentic: AuthenticManifest) {
        stateStore.recordRevocation(
            UpdateDefaults.CHANNEL,
            authentic.payload.revocationSequence,
            authentic.payload.revokedKeys.toSet(),
            authentic.payload.revokedReleases.toSet(),
        )
        // A later applicability failure must not hide the newly persisted warning.
        revokedWarning()?.let { warning -> publish { it.copy(revokedWarning = warning) } }
    }

    private suspend fun handleCheckFailure(exception: UpdateException, origin: String?) {
        // A completed check that did not produce a new AVAILABLE result annuls the old card
        // proposal; an offline start therefore has no card until a verified manifest arrives.
        mutableOffer.value = null
        // Codex round 4: rejecting a new manifest annuls the previously allowed install, so
        // retry / return-from-settings / pre-commit cannot keep using the old APK.
        if (InstallInvalidation.shouldInvalidate(exception.code)) invalidateInstall()
        when (exception.code) {
            UpdateCodes.SEQUENCE_CONFLICT -> {
                // R2.5: log saved/candidate SHA-256 and the sequence for diagnostics.
                Log.w(TAG, "retry conflict: ${exception.message}")
                fail(exception.code, exception.message, UpdateFailurePhase.CHECK, checkOrigin = origin)
            }
            UpdateCodes.DOWNGRADE, UpdateCodes.PLATFORM -> {
                recordCheck(UpdateLastCheckRecord.OUTCOME_UP_TO_DATE, null, mutable.value.installedVersionName, origin)
                publish { it.copy(stage = UpdateStage.NO_UPDATE, busy = false, errorCode = null, details = null) }
            }
            UpdateCodes.REVOKED, UpdateCodes.KEY_REVOKED, UpdateCodes.REVOKED_OFFERED -> {
                val revoked = revokedWarning()
                val paused = pausedWarning()
                if (PauseRules.isPausedState(exception.code, paused)) {
                    // P0: a signed pause is a channel state, not an error.
                    publish {
                        it.copy(
                            stage = UpdateStage.PAUSED,
                            busy = false,
                            errorCode = null,
                            details = exception.message,
                            revokedWarning = revoked ?: it.revokedWarning,
                            pausedWarning = paused,
                        )
                    }
                    return
                }
                publish {
                    it.copy(
                        stage = UpdateStage.FAILED,
                        busy = false,
                        errorCode = exception.code,
                        details = exception.message,
                        revokedWarning = revoked ?: it.revokedWarning,
                        pausedWarning = paused ?: it.pausedWarning,
                    )
                }
            }
            else -> fail(exception.code, exception.message, UpdateFailurePhase.CHECK,
                sourceBusy = exception.httpStatus == HttpURLConnection.HTTP_UNAVAILABLE, checkOrigin = origin)
        }
    }

    private suspend fun recordPauseIfSigned(authentic: AuthenticManifest) {
        // B2.5: only a revocation-only `revoked:true` is a signed pause; with a platform
        // block the manifest is contradictory and must not pause the channel.
        if (!authentic.payload.revoked || authentic.payload.android != null) return
        stateStore.recordPause(UpdateDefaults.CHANNEL, authentic.payload.sequence)
        Log.i(TAG, "signed pause recorded seq=${authentic.payload.sequence}; cached install invalidated")
    }

    /** Drops the artifact reference, hand-off, session and pending continuation (not revocation). */
    private fun invalidateInstall() {
        permissionReturn.consume()
        activeSessionId?.let {
            UpdateInstallEvents.confirmation.finish(it)
            installer.abandon(it)
        }
        activeSessionId = null
        handoff.reset()
        verified = null
        artifact = null
        acceptedOfferKey = null
        mutableOffer.value = null
        manifestBytes = null
        acceptedAt = 0
        pending.clear()
    }

    private suspend fun pausedWarning(): String? {
        val stored = runCatching { stateStore.readState(UpdateDefaults.CHANNEL) }.getOrNull() ?: return null
        return if (PauseRules.isPaused(stored)) UpdateTexts.paused() else null
    }

    private suspend fun revokedWarning(): String? {
        val installed = currentInstalled() ?: return null
        val stored = runCatching { stateStore.readState(UpdateDefaults.CHANNEL) }.getOrNull() ?: return null
        return if (UpdateStateRules.isReleaseRevoked(stored.revokedReleases, installed.versionCode, installed.versionName)) {
            UpdateTexts.revokedInstalled(installed.versionName)
        } else null
    }

    private suspend fun loadStoredRevocation() {
        revokedWarning()?.let { warning -> publish { it.copy(revokedWarning = warning) } }
        pausedWarning()?.let { warning -> publish { it.copy(pausedWarning = warning) } }
    }

    private suspend fun beginInstall(file: File) {
        if (hasDraft()) {
            fail(UpdateCodes.CANCELLED, "Примените или отмените изменения перед установкой")
            return
        }
        val release = verified ?: return
        // B3: one SingleFlight covers every entry into beginInstall (confirm/continue/resume).
        if (!installFlight.tryEnter()) {
            Log.i(TAG, "beginInstall ignored: another hand-off is in flight")
            return
        }
        val tunnelWasActive = tunnel?.isActive() == true
        try {
            savePendingInstall(file)
            publish {
                it.copy(stage = UpdateStage.INSTALLING, busy = true, tunnelWasActive = tunnelWasActive,
                    failurePhase = null, errorCode = null, details = null)
            }
            // Keep the VPN up through copying, verification and the system dialog.
            // Android itself stops the old process when replacing the package.
            // R3.1 path 4: the same revalidation runs again inside the session, immediately
            // before PackageInstaller.commit().
            val sessionId = installer.install(file) { sessionId ->
                revalidateBeforeInstall(file, RevalidationReason.BEFORE_COMMIT)
                if (hasDraft()) updateFailure(UpdateCodes.CANCELLED, "Есть неприменённые изменения")
                withContext(Dispatchers.Main.immediate) {
                    marker.writeCommitted(
                        fromVersionCode = currentInstalled()?.versionCode ?: 0,
                        toVersionCode = release.release.versionCode,
                        toVersionName = release.release.versionName,
                        vpnWasActive = tunnelOn(VpnState.status.value.phase),
                        sessionId = sessionId,
                    )
                }
            }
            // A terminal callback can arrive before install() returns to the main thread.
            if (mutable.value.stage in setOf(UpdateStage.INSTALLING, UpdateStage.WAITING_USER)) {
                activeSessionId = sessionId
                watchSession(sessionId)
                publish { it.copy(stage = UpdateStage.WAITING_USER, busy = true) }
            }
        } catch (exception: UpdateException) {
            activeSessionId = null
            finishFailedInstall()
            resetHandoff(exception.code, exception.message)
        } finally {
            installFlight.exit()
        }
    }

    /**
     * R3: the single revalidation entry used by all four hand-off paths (fresh install, retry
     * of the cached APK, return from the settings screen, immediately before commit). It
     * re-reads the current time, the saved revocation state, the installed version and the
     * APK bytes, re-runs authentication/authority/policy/artifact binding, enforces
     * [UpdateVerifier.MAX_VERIFICATION_AGE_SECONDS], and repeats the APK identity check.
     */
    private suspend fun revalidateBeforeInstall(file: File, reason: RevalidationReason): VerifiedUpdate {
        if (!cache.regular(file)) updateFailure(UpdateCodes.MISSING_APK, "saved APK is missing")
        val expectedKey = acceptedOfferKey
        if (expectedKey != null && mutableOffer.value?.context?.key != expectedKey) {
            updateFailure(UpdateCodes.VERIFICATION_STALE, "offer context changed before install")
        }
        val bytes = manifestBytes ?: localManifest
            ?: updateFailure(UpdateCodes.STATE, "verified manifest is unavailable")
        val installed = installedApp()
        val stored = stateStore.readState(UpdateDefaults.CHANNEL)
        val sha256 = withContext(Dispatchers.IO) { UpdateNetwork.hashFile(file) }
        val size = file.length()
        val now = System.currentTimeMillis() / 1000
        val gate = verifier.verifyInstall(bytes, installed, stored, sha256, size, acceptedAt, now)
        val inspected = withContext(Dispatchers.IO) { inspector.inspect(file) }
        ApkIdentityCheck.check(inspected, installed, gate.release, UpdateDefaults.PACKAGE_NAME)
        Log.i(TAG, "revalidation ok reason=$reason seq=${gate.payload.sequence} sha=$sha256")
        return gate
    }

    /**
     * B/R4: discard installation authority on rejection. Bytes remain reusable only
     * against a freshly verified matching offer.
     */
    private fun resetHandoff(code: String, details: String?) {
        invalidateInstall()
        localManifest = null
        publish {
            it.copy(
                stage = UpdateStage.FAILED, busy = false, errorCode = code, details = details,
                failurePhase = UpdateFailurePhase.BEFORE_INSTALL,
                artifactReady = false, downloaded = 0, total = 0, release = null, releaseDate = 0,
                localSource = false, localManifestName = null, localApkName = null,
            )
        }
    }

    private fun finishFailedInstall() = requestRestore(success = false)

    private fun requestRestore(success: Boolean) {
        val saved = marker.read()
        restorePending = saved != null && restoreAfterUpdate(
            saved.vpnWasActive, success, saved.stoppedForInstall,
            if (success) currentInstalled()?.versionCode else null, saved.toVersionCode,
        )
        if (restorePending) restoreTunnel() else {
            marker.clear()
            publish { it.copy(tunnelWasActive = false) }
        }
    }

    private fun restoreTunnel() {
        if (!resumed || !restorePending) return
        val control = tunnel ?: return
        val decision = foregroundRestore(
            marker.read()?.vpnWasActive == true, control.isActive(), VpnState.applied.value != null,
        )
        if (decision == ForegroundRestore.WAIT) return
        restorePending = false
        if (decision == ForegroundRestore.DONE) {
            marker.clear()
            publish { it.copy(tunnelWasActive = false) }
            return
        }
        if (!marker.reserveRestore(background = false)) return
        // The service acknowledges the applied profile. Do not discard the intent
        // merely because permission or service startup has been requested.
        publish { it.copy(tunnelWasActive = false) }
        control.start()
    }

    private fun reportInstallFailure(code: String, details: String?, vpnWasActive: Boolean) {
        activeSessionId = null
        retryCacheCleanup()
        if (code == UpdateCodes.CANCELLED && pending.hasRecord()) {
            publish { it.copy(tunnelWasActive = vpnWasActive) }
            finishFailedInstall()
            if (artifact != null) showContinuation()
            return
        }
        if (InstallInvalidation.shouldInvalidate(code)) invalidateInstall()
        publish {
            it.copy(
                stage = UpdateStage.FAILED, busy = false, failurePhase = UpdateFailurePhase.INSTALL,
                errorCode = code, details = details, tunnelWasActive = vpnWasActive,
                artifactReady = artifact != null, sourceBusy = false,
            )
        }
        finishFailedInstall()
    }

    private fun clearFailedMarker() {
        if (marker.read()?.stage == UpdateMarker.STAGE_FAILED) marker.clear()
    }

    /**
     * Designer P1: while the user is on the system settings screen the process can be killed.
     * The verified artifact path and the authenticated manifest are kept so "continue
     * installation" works after restart without a network check (the revalidation still runs).
     */
    private fun savePendingInstall(file: File) {
        val bytes = manifestBytes ?: localManifest ?: return
        val release = verified?.release ?: return
        pending.save(file, bytes, acceptedAt, verified?.payload?.sequence ?: 0, release.versionCode,
            offerKey = acceptedOfferKey ?: mutableOffer.value?.context?.key)
    }

    /**
     * R4: a pending continuation is not restored when it is stale: the update already
     * succeeded, or the channel is paused by a signed `revoked:true` manifest.
     */
    private suspend fun loadPendingInstall() {
        if (!pending.hasRecord()) return
        val record = pending.load()
        if (record == null) {
            if (mutable.value.stage != UpdateStage.SUCCEEDED && activeSessionId == null)
                resetHandoff(UpdateCodes.MISSING_APK, null)
            return
        }
        val installed = currentInstalled()
        val stored = runCatching { stateStore.readState(UpdateDefaults.CHANNEL) }.getOrNull()
        val paused = stored != null && PauseRules.isPaused(stored)
        if (!PendingRestoreRules.shouldRestore(record.toVersionCode, installed?.versionCode ?: 0, paused)) {
            Log.i(TAG, "stale pending install dropped (installed=${installed?.versionCode}, to=${record.toVersionCode}, paused=$paused)")
            pending.clear()
            return
        }
        manifestBytes = record.manifestBytes
        acceptedAt = record.acceptedAt
        artifact = record.artifact
        if (activeSessionId != null) return
        val restoredSource = runCatching { effectiveSource() }.getOrNull() ?: currentSource
        currentSource = restoredSource
        // A pending continuation belongs to the offer context the user confirmed. Source or
        // version changes while awaiting permission must not install the old package.
        acceptedOfferKey = null
        mutableOffer.value = null
        verifier = UpdateVerifier(origin = restoredSource.origin)
        try {
            verified = revalidateBeforeInstall(record.artifact, RevalidationReason.RETRY_CACHED)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            resetHandoff((e as? UpdateException)?.code ?: UpdateCodes.STATE, e.message)
            return
        }
        val restoredOffer = verified?.let { gate ->
            val apps = installed ?: currentInstalled()
            if (apps == null) null else UpdateOffer.from(restoredSource, gate, apps, UpdateDefaults.CHANNEL)
        }
        if (record.offerKey != null && restoredOffer?.context?.key != record.offerKey) {
            resetHandoff(UpdateCodes.VERIFICATION_STALE, "pending offer context changed")
            return
        }
        if (restoredOffer != null) {
            mutableOffer.value = restoredOffer
            if (record.offerKey != null) acceptedOfferKey = record.offerKey
        }
        publish {
            it.copy(
                stage = UpdateStage.NEEDS_PERMISSION, release = verified?.release,
                busy = false,
                artifactReady = true,
                installedVersionName = installed?.versionName ?: it.installedVersionName,
                installedVersionCode = installed?.versionCode ?: it.installedVersionCode,
                errorCode = null,
                details = null,
            )
        }
        Log.i(TAG, "pending install restored sequence=${record.sequence}")
    }

    private fun clearPendingInstall() {
        permissionReturn.consume()
        pending.clear()
    }

    private suspend fun fail(
        code: String,
        details: String?,
        phase: UpdateFailurePhase? = null,
        sourceBusy: Boolean = false,
        checkOrigin: String? = null,
    ) {
        val wasChecking = phase == UpdateFailurePhase.CHECK
        if (wasChecking) {
            mutableOffer.value = null
            // Display-only: the source is never changed by a failed check (D9/F-01).
            // D2: the schedule outcome is reported exactly once by the started attempt
            // (executeCheck/runAttempt), not from this UI/persistence helper and not only
            // when the source origin was already resolved.
            recordCheck(
                if (code == UpdateCodes.CANCELLED) UpdateLastCheckRecord.OUTCOME_CANCELLED
                else UpdateLastCheckRecord.OUTCOME_FAILED,
                code, null, checkOrigin, sourceBusy,
            )
        }
        publish {
            it.copy(stage = UpdateStage.FAILED, busy = false, errorCode = code, details = details,
                failurePhase = phase ?: if (wasChecking) UpdateFailurePhase.CHECK else UpdateFailurePhase.BEFORE_INSTALL,
                sourceBusy = sourceBusy, checkOrigin = checkOrigin)
        }
    }

    private suspend fun refreshInstalled() {
        try {
            val installed = installedApp()
            publish { it.copy(installedVersionName = installed.versionName, installedVersionCode = installed.versionCode) }
        } catch (exception: Exception) {
            Log.w(TAG, "installed identity is unavailable", exception)
        }
    }

    private fun replayMarker() {
        val stored = marker.read() ?: return
        val installed = currentInstalled()
        when (stored.stage) {
            UpdateMarker.STAGE_SUCCEEDED -> if (installed != null && installed.versionCode >= stored.toVersionCode) {
                mutableOffer.value = null
                acceptedOfferKey = null
                publish {
                    it.copy(
                        stage = UpdateStage.SUCCEEDED, busy = false,
                        successVersionName = installed.versionName,
                        tunnelWasActive = stored.vpnWasActive,
                    )
                }
                requestRestore(success = true)
            }
            UpdateMarker.STAGE_FAILED -> {
                if (installed != null && installed.versionCode >= stored.toVersionCode) {
                    marker.clear()
                } else if (mutable.value.failurePhase != UpdateFailurePhase.INSTALL) {
                    reportInstallFailure(UpdateInstallReceiver.codeFor(stored.status), stored.message, stored.vpnWasActive)
                }
            }
            UpdateMarker.STAGE_COMMITTED -> if (installed != null && installed.versionCode >= stored.toVersionCode) {
                pending.clear()
                mutableOffer.value = null
                acceptedOfferKey = null
                publish { it.copy(stage = UpdateStage.SUCCEEDED, busy = false, successVersionName = installed.versionName, tunnelWasActive = stored.vpnWasActive) }
                requestRestore(success = true)
            } else if (stored.sessionId > 0 && installer.sessionState(stored.sessionId, stored.status) != InstallSessionState.GONE) {
                activeSessionId = stored.sessionId
                watchSession(stored.sessionId)
                publish { it.copy(stage = UpdateStage.WAITING_USER, busy = true, tunnelWasActive = stored.vpnWasActive) }
            } else {
                publish { it.copy(tunnelWasActive = stored.vpnWasActive) }
                finishFailedInstall()
            }
            else -> Unit
        }
    }

    private fun currentInstalled(): InstalledApp? = runCatching { inspector.installedApp() }.getOrNull()

    private fun installedApp(): InstalledApp = inspector.installedApp()

    private fun readUri(uri: Uri, limit: Int): ByteArray {
        val bytes = context.contentResolver.openInputStream(uri)?.use { it.readBytes() }
            ?: updateFailure(UpdateCodes.LOCAL_SOURCE, "file could not be opened")
        if (bytes.size > limit) updateFailure(UpdateCodes.ENVELOPE, "selected manifest is too large")
        return bytes
    }

    private fun publish(transform: (UpdateUiState) -> UpdateUiState) {
        val next = transform(mutable.value)
        // Derived, never persisted: the fallback needs both the authenticated envelope
        // and a release accepted by the policy gate.
        mutable.value = next.copy(fallbackManifestAvailable = verified != null && manifestBytes != null)
    }

    private companion object {
        const val TAG = "MigaUpdate"
        /** Download/transport failures keep the verified manifest for a retry. */
        val TRANSIENT_CODES = setOf(UpdateCodes.FETCH, UpdateCodes.STORAGE, UpdateCodes.CANCELLED)
    }
}

/** Build-time switch for the local-file stand flow, kept in one place. */
internal object BuildConfigBinding {
    /** Explicit developer flag only: normal and QA debug builds must not expose the stand UI. */
    fun localSourceEnabled(): Boolean = BuildConfig.UPDATE_LOCAL_SOURCE
}

internal data class SourceSaveResult(val actual: UpdateSource?, val saved: Boolean, val attempted: Boolean)

/** Called under the check lock. An error may occur after commit, so verify before retrying. */
internal suspend fun persistSource(
    kind: UpdateSourceKind, origin: String, resolve: suspend () -> UpdateSource, save: suspend () -> Unit,
): SourceSaveResult {
    val target = UpdateOrigin.normalizeOrNull(origin) ?: return SourceSaveResult(null, saved = false, attempted = false)
    fun matches(source: UpdateSource?) = source != null && source.priority == UpdateSourcePriority.SELECTED &&
        source.kind == kind && UpdateOrigin.sameOrigin(source.origin, target)

    suspend fun read(): UpdateSource? = try {
        resolve()
    } catch (error: CancellationException) {
        throw error
    } catch (_: Exception) {
        null
    }

    val before = read() ?: return SourceSaveResult(null, saved = false, attempted = false)
    if (matches(before)) return SourceSaveResult(before, saved = true, attempted = false)
    try {
        save()
    } catch (error: CancellationException) {
        throw error
    } catch (_: Exception) {
        // The read below distinguishes a failed write from a lost acknowledgement.
    }
    val actual = read()
    return SourceSaveResult(actual, saved = matches(actual), attempted = true)
}

/** Serializes source selection with check results while allowing a superseded fetch to drain. */
internal class UpdateCheckFlight {
    private val lock = Mutex()
    private var active: Job? = null

    fun owns(job: Job): Boolean = active === job

    fun create(scope: CoroutineScope, block: suspend CoroutineScope.() -> Unit): Job {
        active?.cancel()
        return scope.launch(start = CoroutineStart.LAZY, block = block).also { active = it }
    }

    suspend fun <T> serialized(block: suspend () -> T): T = lock.withLock {
        currentCoroutineContext().ensureActive()
        block()
    }
}

internal object UpdateInstallCheckRules {
    fun canStart(sessionId: Int?, state: UpdateUiState, preserveInstallResult: Boolean): Boolean {
        if (sessionId != null || state.stage == UpdateStage.INSTALLING || state.stage == UpdateStage.WAITING_USER) {
            return false
        }
        return !preserveInstallResult || (state.stage != UpdateStage.SUCCEEDED && state.failurePhase != UpdateFailurePhase.INSTALL)
    }
}
