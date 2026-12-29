package org.miga.android.update

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.net.Uri
import android.provider.Settings
import androidx.core.content.IntentCompat
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.withContext
import java.io.File

internal sealed interface InstallEvent {
    /** Every event carries the PackageInstaller session it belongs to (null if unknown). */
    val sessionId: Int?

    data class UserActionRequired(override val sessionId: Int?) : InstallEvent
    data class Succeeded(override val sessionId: Int?) : InstallEvent
    data class Failed(val code: String, val message: String?, override val sessionId: Int?) : InstallEvent
}

/** In-process channel from the install broadcast receiver to the update card. */
internal object UpdateInstallEvents {
    val confirmation = InstallConfirmation<Intent>()
    private val mutable = MutableSharedFlow<InstallEvent>(extraBufferCapacity = 8, replay = 0)
    val events: SharedFlow<InstallEvent> = mutable.asSharedFlow()

    fun emit(event: InstallEvent) {
        mutable.tryEmit(event)
    }
}

/**
 * Persisted marker so the result survives the process death that a successful package
 * install causes. Written with commit() before the session is committed and updated by
 * [UpdateInstallReceiver] on every status callback.
 */
// -1 is STATUS_PENDING_USER_ACTION, not an unconfirmed commit.
private const val STATUS_COMMITTING = Int.MIN_VALUE

internal class UpdateMarker(context: Context) {
    private val preferences = context.getSharedPreferences("update_marker", Context.MODE_PRIVATE)

    internal data class Marker(
        val fromVersionCode: Long,
        val toVersionCode: Long,
        val toVersionName: String,
        val vpnWasActive: Boolean,
        val stage: String,
        val status: Int,
        val message: String?,
        val at: Long,
        val sessionId: Int,
        val stoppedForInstall: Boolean,
        val foundDelivery: UpdateDelivery? = null,
        val downloadedDelivery: UpdateDelivery? = null,
    )

    fun writeCommitted(
        fromVersionCode: Long, toVersionCode: Long, toVersionName: String, vpnWasActive: Boolean, sessionId: Int,
        foundDelivery: UpdateDelivery? = null, downloadedDelivery: UpdateDelivery? = null,
    ) {
        val saved = preferences.edit()
            .putLong("from", fromVersionCode)
            .putLong("to", toVersionCode)
            .putString("to_name", toVersionName)
            .putBoolean("vpn", vpnWasActive)
            .putBoolean("stoppedForInstall", false)
            .remove("backgroundAttempt")
            .remove("foregroundAttempt")
            .putString("stage", STAGE_COMMITTED)
            .putInt("status", STATUS_COMMITTING)
            .putInt("session", sessionId)
            .putString("found_delivery", foundDelivery?.name)
            .putString("downloaded_delivery", downloadedDelivery?.name)
            .remove("message")
            .putLong("at", System.currentTimeMillis())
            .commit()
        if (!saved) updateFailure(UpdateCodes.STORAGE, "could not save the install marker")
    }

    fun writeResult(status: Int, message: String?) {
        val editor = preferences.edit().putInt("status", status).putLong("at", System.currentTimeMillis())
        when (status) {
            PackageInstaller.STATUS_SUCCESS -> editor.putString("stage", STAGE_SUCCEEDED)
            PackageInstaller.STATUS_PENDING_USER_ACTION -> Unit
            else -> editor.putString("stage", STAGE_FAILED)
        }
        if (message.isNullOrBlank()) editor.remove("message") else editor.putString("message", message)
        editor.commit()
    }

    fun read(): Marker? {
        if (!preferences.contains("stage")) return null
        return Marker(
            fromVersionCode = preferences.getLong("from", 0),
            toVersionCode = preferences.getLong("to", 0),
            toVersionName = preferences.getString("to_name", "").orEmpty(),
            vpnWasActive = preferences.getBoolean("vpn", false),
            stage = preferences.getString("stage", "").orEmpty(),
            status = preferences.getInt("status", -1),
            message = preferences.getString("message", null),
            at = preferences.getLong("at", 0),
            sessionId = preferences.getInt("session", 0),
            // Older clients deliberately stopped the service before committing.
            stoppedForInstall = preferences.getBoolean("stoppedForInstall", true),
            foundDelivery = UpdateDelivery.entries.firstOrNull { it.name == preferences.getString("found_delivery", null) },
            downloadedDelivery = UpdateDelivery.entries.firstOrNull { it.name == preferences.getString("downloaded_delivery", null) },
        )
    }

    // Main-thread only. Reserve at most one package-replaced attempt and one
    // foreground fallback, including across process death.
    fun reserveRestore(background: Boolean): Boolean {
        val key = if (background) "backgroundAttempt" else "foregroundAttempt"
        if (!preferences.getBoolean("vpn", false) || preferences.getBoolean(key, false) ||
            (background && preferences.getBoolean("foregroundAttempt", false))) return false
        return preferences.edit().putBoolean(key, true).commit()
    }

    fun cancelVpnRestore() {
        if (preferences.getBoolean("vpn", false)) preferences.edit().putBoolean("vpn", false).commit()
    }

    fun clear() {
        preferences.edit().clear().commit()
    }

    companion object {
        const val STAGE_COMMITTED = "committed"
        const val STAGE_SUCCEEDED = "succeeded"
        const val STAGE_FAILED = "failed"
    }
}

/**
 * Pending permission continuation: the verified artifact path, the authenticated manifest and
 * the accepted time. It survives process death while the user is on the settings screen, and
 * is cleared on success, on any rejection and when the signed pause is active.
 */
internal class UpdatePending(context: Context) {
    private val preferences = context.getSharedPreferences("update_pending", Context.MODE_PRIVATE)
    private val manifestFile = File(File(context.cacheDir, "update"), "pending-manifest.json")

    internal data class Record(
        val artifact: File,
        val manifestBytes: ByteArray,
        val acceptedAt: Long,
        val sequence: Long,
        val toVersionCode: Long,
        val offerKey: String? = null,
        val discovery: UpdateDelivery? = null,
        val downloaded: UpdateDelivery? = null,
        val authorization: UpdateDelivery? = null,
        val releaseId: Long? = null,
        val assetId: Long? = null,
        val offline: Boolean = false,
    )

    fun save(artifact: File, manifestBytes: ByteArray, acceptedAt: Long, sequence: Long, toVersionCode: Long,
             offer: UpdateOfferContext?, discovery: UpdateDelivery?, downloaded: UpdateDelivery?, offline: Boolean) {
        val saved = runCatching {
            manifestFile.parentFile?.mkdirs()
            val target = android.util.AtomicFile(manifestFile)
            val stream = target.startWrite()
            try {
                stream.write(manifestBytes)
                target.finishWrite(stream)
            } catch (e: Exception) {
                target.failWrite(stream)
                throw e
            }
            val edit = preferences.edit()
                .putString("artifact", artifact.absolutePath)
                .putLong("accepted_at", acceptedAt)
                .putLong("sequence", sequence)
                .putLong("to_version_code", toVersionCode)
            edit.putString("offer_key", offer?.key)
                .putString("discovery", discovery?.name)
                .putString("downloaded", downloaded?.name)
                .putString("authorization", offer?.delivery?.name)
                .putLong("release_id", offer?.releaseId ?: 0)
                .putLong("asset_id", offer?.assetId ?: 0)
                .putBoolean("offline", offline)
            edit.commit()
        }.getOrDefault(false)
        if (!saved) updateFailure(UpdateCodes.STORAGE, "cannot persist update")
    }

    fun artifactPath() = preferences.getString("artifact", null)?.let(::File)

    fun hasRecord() = preferences.contains("artifact")

    fun load(): Record? {
        val path = preferences.getString("artifact", null) ?: return null
        val artifact = File(path)
        if (!artifact.isFile || !manifestFile.isFile) {
            clear()
            return null
        }
        val bytes = runCatching { manifestFile.readBytes() }.getOrNull() ?: run {
            clear()
            return null
        }
        fun delivery(key: String) = UpdateDelivery.entries.firstOrNull { it.name == preferences.getString(key, null) }
        return Record(
            artifact = artifact,
            manifestBytes = bytes,
            acceptedAt = preferences.getLong("accepted_at", 0),
            sequence = preferences.getLong("sequence", 0),
            toVersionCode = preferences.getLong("to_version_code", 0),
            offerKey = preferences.getString("offer_key", null),
            discovery = delivery("discovery"), downloaded = delivery("downloaded"),
            authorization = delivery("authorization"),
            releaseId = preferences.getLong("release_id", 0).takeIf { it > 0 },
            assetId = preferences.getLong("asset_id", 0).takeIf { it > 0 },
            offline = preferences.getBoolean("offline", false),
        )
    }

    fun clear() {
        preferences.edit().clear().commit()
        runCatching { manifestFile.delete() }
    }
}

/**
 * Hand-off to the platform installer. The app never starts an installer service itself:
 * it creates a MODE_FULL_INSTALL session, streams the verified APK into it and commits
 * with an explicit, mutable PendingIntent to [UpdateInstallReceiver].
 */
internal class UpdateInstaller(private val context: Context) {
    fun canInstallPackages(): Boolean = context.packageManager.canRequestPackageInstalls()

    fun openInstallPermissionSettings(): Boolean = try {
        val intent = Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        context.startActivity(intent)
        true
    } catch (_: Exception) {
        false
    }

    suspend fun install(apk: File, commit: suspend (Int, () -> Unit) -> Unit): Int = withContext(Dispatchers.IO) {
        if (!canInstallPackages()) updateFailure(UpdateCodes.NOT_ALLOWED, "install permission is missing")
        val installer = context.packageManager.packageInstaller
        val parameters = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL)
        parameters.setAppPackageName(context.packageName)
        val sessionId = try {
            installer.createSession(parameters)
        } catch (exception: SecurityException) {
            updateFailure(UpdateCodes.NOT_ALLOWED, exception.message ?: "install session was refused")
        } catch (exception: Exception) {
            updateFailure(UpdateCodes.INSTALL, exception.message ?: "install session was refused")
        }
        try {
            installer.openSession(sessionId).use { session ->
                session.openWrite(WRITE_NAME, 0, apk.length()).use { output ->
                    apk.inputStream().use { input ->
                        val buffer = ByteArray(64 * 1024)
                        while (true) {
                            kotlinx.coroutines.currentCoroutineContext().ensureActive()
                            val count = input.read(buffer)
                            if (count < 0) break
                            output.write(buffer, 0, count)
                        }
                    }
                    session.fsync(output)
                }
                val callback = Intent(context, UpdateInstallReceiver::class.java)
                    .setAction(UpdateInstallReceiver.ACTION_RESULT)
                    .putExtra(UpdateInstallReceiver.EXTRA_SESSION, sessionId)
                val pending = android.app.PendingIntent.getBroadcast(
                    context,
                    sessionId,
                    callback,
                    android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_MUTABLE,
                )
                // Revalidate and persist the session before any result can be delivered.
                commit(sessionId) { session.commit(pending.intentSender) }
            }
        } catch (exception: kotlinx.coroutines.CancellationException) {
            runCatching { installer.abandonSession(sessionId) }
            throw exception
        } catch (exception: UpdateException) {
            runCatching { installer.abandonSession(sessionId) }
            throw exception
        } catch (exception: Exception) {
            runCatching { installer.abandonSession(sessionId) }
            updateFailure(UpdateCodes.INSTALL, exception.message ?: "install session failed")
        }
        sessionId
    }

    fun sessionState(id: Int, status: Int): InstallSessionState = try {
        val session = context.packageManager.packageInstaller.getSessionInfo(id)
        classifySession(session != null, session?.isActive == true, session?.isSealed == true,
            status == PackageInstaller.STATUS_PENDING_USER_ACTION)
    } catch (_: Exception) {
        InstallSessionState.UNKNOWN
    }

    // Never replace a session while Android is installing the package.
    fun retirePrompt(id: Int, status: Int): Boolean {
        val api = context.packageManager.packageInstaller
        return runCatching {
            val session = api.getSessionInfo(id) ?: return true
            if (session.isActive || (session.isSealed && status != PackageInstaller.STATUS_PENDING_USER_ACTION)) return false
            api.abandonSession(id)
            api.getSessionInfo(id) == null
        }.getOrDefault(false)
    }

    /** Drops a created session when a pre-install re-check rejects the hand-off. */
    fun abandon(sessionId: Int) {
        runCatching { context.packageManager.packageInstaller.abandonSession(sessionId) }
    }

    private companion object {
        const val WRITE_NAME = "miga-update.apk"
    }
}

/** Receives PackageInstaller status callbacks for the committed session. */
class UpdateInstallReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != ACTION_RESULT) return
        val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
        val message = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)
        val sessionId = intent.getIntExtra(EXTRA_SESSION, -1).takeIf { it >= 0 }
        val marker = UpdateMarker(context.applicationContext)
        val committed = marker.read()
        // Earlier builds could write the marker before assigning a session ID.
        if (committed?.stage != UpdateMarker.STAGE_COMMITTED || sessionId == null ||
            (committed.sessionId != 0 && sessionId != committed.sessionId)
        ) {
            android.util.Log.w(TAG, "ignoring stale install callback session=$sessionId committed=${committed?.sessionId}")
            return
        }
        fun failInstall(failureStatus: Int, detail: String?) {
            UpdateInstallEvents.confirmation.finish(sessionId)
            marker.writeResult(failureStatus, detail)
            UpdateInstallEvents.emit(InstallEvent.Failed(codeFor(failureStatus), detail, sessionId))
        }
        when (status) {
            PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                marker.writeResult(status, message)
                UpdateInstallEvents.emit(InstallEvent.UserActionRequired(sessionId))
                val confirmation = IntentCompat.getParcelableExtra(intent, Intent.EXTRA_INTENT, Intent::class.java)
                UpdateInstallEvents.confirmation.offer(sessionId) { launch ->
                    val current = marker.read()
                    if (current?.stage != UpdateMarker.STAGE_COMMITTED ||
                        current.sessionId != committed.sessionId ||
                        current.status != PackageInstaller.STATUS_PENDING_USER_ACTION) return@offer
                    if (confirmation == null) {
                        failInstall(PackageInstaller.STATUS_FAILURE, "installer dialog intent is missing")
                    } else try {
                        launch(confirmation)
                    } catch (exception: Exception) {
                        failInstall(PackageInstaller.STATUS_FAILURE, exception.message)
                    }
                }
            }
            PackageInstaller.STATUS_SUCCESS -> {
                UpdateInstallEvents.confirmation.finish(sessionId)
                marker.writeResult(status, message)
                // The process usually dies here: drop the pending permission continuation so a
                // stale "continue installation" screen is never restored after the update.
                UpdatePending(context).clear()
                UpdateInstallEvents.emit(InstallEvent.Succeeded(sessionId))
            }
            else -> failInstall(status, message)
        }
    }

    companion object {
        const val ACTION_RESULT = "org.miga.android.update.INSTALL_RESULT"
        const val EXTRA_SESSION = "org.miga.android.update.SESSION_ID"
        private const val TAG = "MigaUpdateInstall"

        internal fun codeFor(status: Int): String = when (status) {
            PackageInstaller.STATUS_FAILURE_ABORTED -> UpdateCodes.CANCELLED
            PackageInstaller.STATUS_FAILURE_BLOCKED -> UpdateCodes.INSTALL_BUSY
            PackageInstaller.STATUS_FAILURE_INCOMPATIBLE -> UpdateCodes.INSTALL_INCOMPATIBLE
            PackageInstaller.STATUS_FAILURE_INVALID -> UpdateCodes.INSTALL_INVALID
            PackageInstaller.STATUS_FAILURE_STORAGE -> UpdateCodes.STORAGE
            PackageInstaller.STATUS_FAILURE_CONFLICT -> UpdateCodes.INSTALL_CONFLICT
            else -> UpdateCodes.INSTALL
        }
    }
}
