package org.miga.android.update

import android.content.Context
import android.content.pm.PackageInstaller
import android.net.Uri
import android.util.Log
import org.miga.android.BuildConfig
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File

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
    FAILED,
}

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
    val checkedAt: Long = 0,
    val successVersionName: String? = null,
    val tunnelWasActive: Boolean = false,
    val localSource: Boolean = false,
    val localManifestName: String? = null,
    val localApkName: String? = null,
    val artifactReady: Boolean = false,
    val busy: Boolean = false,
)

/** Called by the UI so the coordinator can stop and restore the tunnel around install. */
internal interface TunnelControl {
    fun isActive(): Boolean
    fun stop()
    fun start()
}

/**
 * Update state machine for the About card: check Р В Р вЂ Р Р†Р вЂљР’В Р Р†Р вЂљРІвЂћСћ (signer/applicability gate) Р В Р вЂ Р Р†Р вЂљР’В Р Р†Р вЂљРІвЂћСћ download Р В Р вЂ Р Р†Р вЂљР’В Р Р†Р вЂљРІвЂћСћ
 * verify Р В Р вЂ Р Р†Р вЂљР’В Р Р†Р вЂљРІвЂћСћ PackageInstaller. All verification is delegated to [UpdateVerifier] and
 * [ApkIdentityCheck]; the coordinator only sequences side effects.
 */
internal class UpdateCoordinator(
    private val context: Context,
    private val scope: CoroutineScope,
    private val verifier: UpdateVerifier = UpdateVerifier(),
    private val installer: UpdateInstaller = UpdateInstaller(context),
    private val inspector: ApkInspector = ApkInspector(context),
    private val stateStore: UpdateStateStore = UpdateStateStore(context),
    private val marker: UpdateMarker = UpdateMarker(context),
    private val manifestUrl: String = UpdateDefaults.MANIFEST_URL,
) {
    private val mutable = MutableStateFlow(UpdateUiState())
    val state: StateFlow<UpdateUiState> = mutable.asStateFlow()

    var tunnel: TunnelControl? = null
    private var job: Job? = null
    private var verified: VerifiedUpdate? = null
    private var artifact: File? = null
    private var localManifest: ByteArray? = null

    init {
        scope.launch(Dispatchers.IO) {
            refreshInstalled()
            replayMarker()
        }
        scope.launch {
            UpdateInstallEvents.events.collect { event ->
                when (event) {
                    InstallEvent.UserActionRequired -> publish {
                        it.copy(stage = UpdateStage.WAITING_USER, busy = true, details = null)
                    }
                    InstallEvent.Succeeded -> {
                        val installed = currentInstalled()
                        publish {
                            it.copy(
                                stage = UpdateStage.SUCCEEDED,
                                busy = false,
                                successVersionName = installed?.versionName ?: it.release?.versionName,
                                tunnelWasActive = it.tunnelWasActive,
                            )
                        }
                        marker.clear()
                    }
                    is InstallEvent.Failed -> {
                        publish {
                            it.copy(
                                stage = UpdateStage.FAILED,
                                busy = false,
                                errorCode = event.code,
                                details = event.message,
                            )
                        }
                        restoreTunnel()
                    }
                }
            }
        }
    }

    fun refresh() {
        scope.launch(Dispatchers.IO) { refreshInstalled() }
    }

    /** Checks the channel manifest. A locally selected manifest wins for the stand flow. */
    fun check() {
        if (job?.isActive == true) return
        job = scope.launch {
            publish { it.copy(stage = UpdateStage.CHECKING, busy = true, errorCode = null, details = null, successVersionName = null) }
            try {
                val installed = installedApp()
                val now = System.currentTimeMillis() / 1000
                val stored = stateStore.readState(UpdateDefaults.CHANNEL)
                val bytes = localManifest ?: withContext(Dispatchers.IO) { UpdateNetwork.fetchManifest(manifestUrl) }
                val result = verifier.verify(bytes, installed, stored.sequence, now, stored.revocationSequence, stored.revokedKeys)
                verified = result
                artifact = null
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
                    )
                }
            } catch (exception: CancellationException) {
                throw exception
            } catch (exception: UpdateException) {
                if (exception.code == UpdateCodes.DOWNGRADE || exception.code == UpdateCodes.PLATFORM) {
                    publish { it.copy(stage = UpdateStage.NO_UPDATE, busy = false, errorCode = null, details = null) }
                    return@launch
                }
                fail(exception.code, exception.message)
            } catch (exception: Exception) {
                Log.w(TAG, "update check failed", exception)
                fail(UpdateCodes.FETCH, exception.message)
            }
        }
    }

    /** Resolves the artifact if needed, then hands it to PackageInstaller. */
    fun confirmDownload() {
        val release = verified?.release ?: return
        if (job?.isActive == true) return
        val existing = artifact
        val wasActive = tunnel?.isActive() == true
        job = scope.launch {
            try {
                var file = existing
                if (file == null || !file.isFile) {
                    if (localManifest != null) {
                        fail(UpdateCodes.LOCAL_SOURCE, "Р В Р Р‹Р В РЎвЂњР В Р’В Р В РІР‚В¦Р В Р’В Р вЂ™Р’В°Р В Р Р‹Р Р†Р вЂљР Р‹Р В Р’В Р вЂ™Р’В°Р В Р’В Р вЂ™Р’В»Р В Р’В Р вЂ™Р’В° Р В Р’В Р В РІР‚В Р В Р Р‹Р Р†Р вЂљРІвЂћвЂ“Р В Р’В Р вЂ™Р’В±Р В Р’В Р вЂ™Р’ВµР В Р Р‹Р В РІР‚С™Р В Р’В Р РЋРІР‚ВР В Р Р‹Р Р†Р вЂљРЎв„ўР В Р’В Р вЂ™Р’Вµ APK Р В Р’В Р РЋРІР‚ВР В Р’В Р вЂ™Р’В· Р В Р Р‹Р Р†Р вЂљРЎвЂєР В Р’В Р вЂ™Р’В°Р В Р’В Р Р†РІР‚С›РІР‚вЂњР В Р’В Р вЂ™Р’В»Р В Р’В Р вЂ™Р’В°")
                        return@launch
                    }
                    val space = withContext(Dispatchers.IO) { UpdateNetwork.availableBytes(context.cacheDir) }
                    if (space < release.size * 2.2) {
                        fail(UpdateCodes.STORAGE, "needs ${release.size} bytes, available $space")
                        return@launch
                    }
                    publish { it.copy(stage = UpdateStage.DOWNLOADING, busy = true, downloaded = 0, total = release.size, errorCode = null) }
                    file = withContext(Dispatchers.IO) {
                        UpdateNetwork.download(release, cacheFile(release)) { downloaded, total ->
                            publish { it.copy(downloaded = downloaded, total = total) }
                        }
                    }
                    publish { it.copy(stage = UpdateStage.VERIFYING, downloaded = release.size) }
                }
                val verifiedRelease = verified ?: return@launch
                val inspected = withContext(Dispatchers.IO) { inspector.inspect(file) }
                withContext(Dispatchers.IO) {
                    if (file.length() != release.size) updateFailure(UpdateCodes.SIZE, "artifact size changed before install")
                    if (UpdateNetwork.hashFile(file) != release.sha256) {
                        updateFailure(UpdateCodes.HASH, "artifact hash changed before install")
                    }
                }
                ApkIdentityCheck.check(inspected, installedApp(), verifiedRelease.release, UpdateDefaults.PACKAGE_NAME)
                // F-04: record the sequence only after the downloaded APK passed size/hash/identity.
                // A failed download or hash stays retryable with the same manifest.
                stateStore.write(
                    UpdateDefaults.CHANNEL,
                    verifiedRelease.payload.sequence,
                    verifiedRelease.payload.keyId,
                    verifiedRelease.manifestSha256,
                    verifiedRelease.payload.revocationSequence,
                    verifiedRelease.payload.revokedKeys.toSet(),
                )
                artifact = file
                publish { it.copy(stage = UpdateStage.VERIFYING, busy = true, artifactReady = true, details = null) }
                if (!installer.canInstallPackages()) {
                    publish { it.copy(stage = UpdateStage.NEEDS_PERMISSION, busy = false) }
                    return@launch
                }
                beginInstall(file, wasActive)
            } catch (exception: CancellationException) {
                throw exception
            } catch (exception: UpdateException) {
                if (exception.code == UpdateCodes.HASH || exception.code == UpdateCodes.SIZE) {
                    artifact?.delete()
                    artifact = null
                }
                fail(exception.code, exception.message)
            } catch (exception: Exception) {
                Log.w(TAG, "update download failed", exception)
                fail(UpdateCodes.FETCH, exception.message)
            }
        }
    }

    /** Called when the user returns from the "install unknown apps" settings screen. */
    fun onResumed() {
        if (mutable.value.stage != UpdateStage.NEEDS_PERMISSION) return
        if (!installer.canInstallPackages()) return
        val file = artifact ?: return
        scope.launch {
            try {
                val release = verified ?: return@launch
                val inspected = withContext(Dispatchers.IO) { inspector.inspect(file) }
                ApkIdentityCheck.check(inspected, installedApp(), release.release, UpdateDefaults.PACKAGE_NAME)
                beginInstall(file, tunnel?.isActive() == true)
            } catch (exception: UpdateException) {
                fail(exception.code, exception.message)
            }
        }
    }

    fun openInstallPermissionSettings() {
        if (!installer.openInstallPermissionSettings()) fail(UpdateCodes.NOT_ALLOWED, null)
    }

    fun cancelDownload() {
        job?.cancel()
        job = null
        artifact?.delete()
        artifact = null
        publish { it.copy(stage = if (verified != null) UpdateStage.AVAILABLE else UpdateStage.IDLE, busy = false, downloaded = 0) }
    }

    fun retry() {
        if (verified != null && artifact != null) confirmDownload() else check()
    }

    fun dismiss() {
        if (verified != null) publish { it.copy(stage = UpdateStage.AVAILABLE, busy = false, errorCode = null, details = null) }
        else publish { it.copy(stage = UpdateStage.IDLE, busy = false, errorCode = null, details = null) }
    }

    fun consumeSuccess() {
        publish { it.copy(stage = UpdateStage.IDLE, successVersionName = null) }
    }

    fun allowLocalSource(): Boolean = BuildConfigBinding.localSourceEnabled()

    /** Stand-only path: verify a manifest picked from a local file instead of HTTPS. */
    fun selectLocalManifest(uri: Uri, displayName: String?) {
        if (!allowLocalSource()) return
        scope.launch {
            try {
                val bytes = withContext(Dispatchers.IO) { readUri(uri, UpdateManifestParser.MAX_ENVELOPE_BYTES) }
                val installed = installedApp()
                val now = System.currentTimeMillis() / 1000
                val stored = stateStore.readState(UpdateDefaults.CHANNEL)
                val result = verifier.verify(bytes, installed, stored.sequence, now, stored.revocationSequence, stored.revokedKeys)
                Log.i(TAG, "local manifest accepted sequence=${result.payload.sequence} version=${result.release.versionName}")
                verified = result
                localManifest = bytes
                artifact = null
                publish {
                    it.copy(
                        stage = UpdateStage.AVAILABLE, busy = false, localSource = true,
                        localManifestName = displayName, localApkName = null, artifactReady = false,
                        installedVersionName = installed.versionName, installedVersionCode = installed.versionCode,
                        release = result.release, releaseDate = result.payload.generatedAt, total = result.release.size, downloaded = 0, checkedAt = now,
                        errorCode = null, details = null,
                    )
                }
            } catch (exception: CancellationException) {
                throw exception
            } catch (exception: UpdateException) {
                Log.w(TAG, "local manifest rejected code=${exception.code}: ${exception.message}")
                fail(exception.code, exception.message)
            } catch (exception: Exception) {
                Log.w(TAG, "local manifest failed", exception)
                fail(UpdateCodes.LOCAL_SOURCE, exception.message)
            }
        }
    }

    /** Stand-only path: verify a working-copy APK picked from storage against the manifest. */
    fun selectLocalApk(uri: Uri, displayName: String?) {
        val release = verified?.release ?: return
        if (!allowLocalSource()) return
        scope.launch {
            try {
                val destination = cacheFile(release)
                withContext(Dispatchers.IO) {
                    destination.parentFile?.mkdirs()
                    context.contentResolver.openInputStream(uri)?.use { input ->
                        destination.outputStream().use { output -> input.copyTo(output) }
                    } ?: updateFailure(UpdateCodes.LOCAL_SOURCE, "file could not be opened")
                    if (destination.length() != release.size) updateFailure(UpdateCodes.SIZE, "selected file size differs from the manifest")
                    if (UpdateNetwork.hashFile(destination) != release.sha256) {
                        destination.delete()
                        updateFailure(UpdateCodes.HASH, "selected file hash differs from the manifest")
                    }
                }
                val inspected = withContext(Dispatchers.IO) { inspector.inspect(destination) }
                ApkIdentityCheck.check(inspected, installedApp(), release, UpdateDefaults.PACKAGE_NAME)
                val accepted = verified ?: return@launch
                stateStore.write(
                    UpdateDefaults.CHANNEL,
                    accepted.payload.sequence,
                    accepted.payload.keyId,
                    accepted.manifestSha256,
                    accepted.payload.revocationSequence,
                    accepted.payload.revokedKeys.toSet(),
                )
                artifact = destination
                publish { it.copy(stage = UpdateStage.AVAILABLE, busy = false, localApkName = displayName, artifactReady = true, errorCode = null, details = null) }
            } catch (exception: CancellationException) {
                throw exception
            } catch (exception: UpdateException) {
                fail(exception.code, exception.message)
            } catch (exception: Exception) {
                fail(UpdateCodes.LOCAL_SOURCE, exception.message)
            }
        }
    }

    private suspend fun beginInstall(file: File, tunnelWasActive: Boolean) {
        val release = verified ?: return
        publish { it.copy(stage = UpdateStage.INSTALLING, busy = true, tunnelWasActive = tunnelWasActive) }
        marker.writeCommitted(
            fromVersionCode = currentInstalled()?.versionCode ?: 0,
            toVersionCode = release.release.versionCode,
            toVersionName = release.release.versionName,
            vpnWasActive = tunnelWasActive,
        )
        if (tunnelWasActive) tunnel?.stop()
        try {
            installer.install(file)
            publish { it.copy(stage = UpdateStage.WAITING_USER, busy = true) }
        } catch (exception: UpdateException) {
            marker.clear()
            if (tunnelWasActive) tunnel?.start()
            fail(exception.code, exception.message)
        }
    }

    private fun restoreTunnel() {
        if (mutable.value.tunnelWasActive) tunnel?.start()
    }

    private fun fail(code: String, details: String?) {
        if (code == UpdateCodes.CANCELLED) restoreTunnel()
        publish { it.copy(stage = UpdateStage.FAILED, busy = false, errorCode = code, details = details) }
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
                publish {
                    it.copy(
                        stage = UpdateStage.SUCCEEDED,
                        successVersionName = installed.versionName,
                        tunnelWasActive = stored.vpnWasActive,
                    )
                }
                marker.clear()
            }
            UpdateMarker.STAGE_FAILED -> {
                publish {
                    it.copy(
                        stage = UpdateStage.FAILED,
                        errorCode = UpdateInstallReceiver.codeFor(stored.status),
                        details = stored.message,
                        tunnelWasActive = stored.vpnWasActive,
                    )
                }
                marker.clear()
                restoreTunnel()
            }
            UpdateMarker.STAGE_COMMITTED -> if (installed != null && installed.versionCode >= stored.toVersionCode) {
                publish { it.copy(stage = UpdateStage.SUCCEEDED, successVersionName = installed.versionName, tunnelWasActive = stored.vpnWasActive) }
                marker.clear()
            }
            else -> Unit
        }
    }

    private fun currentInstalled(): InstalledApp? = runCatching { inspector.installedApp() }.getOrNull()

    private fun installedApp(): InstalledApp = inspector.installedApp()

    private fun cacheFile(release: AndroidRelease): File =
        File(File(context.cacheDir, "update"), "MIGA-${release.versionName}.apk")

    private fun readUri(uri: Uri, limit: Int): ByteArray {
        val bytes = context.contentResolver.openInputStream(uri)?.use { it.readBytes() }
            ?: updateFailure(UpdateCodes.LOCAL_SOURCE, "file could not be opened")
        if (bytes.size > limit) updateFailure(UpdateCodes.ENVELOPE, "selected manifest is too large")
        return bytes
    }

    private fun publish(transform: (UpdateUiState) -> UpdateUiState) {
        mutable.value = transform(mutable.value)
    }

    private companion object {
        const val TAG = "MigaUpdate"
    }
}

/** Build-time switch for the local-file stand flow, kept in one place. */
internal object BuildConfigBinding {
    fun localSourceEnabled(): Boolean = BuildConfig.DEBUG || BuildConfig.UPDATE_LOCAL_SOURCE
}

