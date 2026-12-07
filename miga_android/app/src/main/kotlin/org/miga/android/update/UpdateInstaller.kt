package org.miga.android.update

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.net.Uri
import android.provider.Settings
import androidx.core.content.IntentCompat
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.withContext
import java.io.File

internal sealed interface InstallEvent {
    data object UserActionRequired : InstallEvent
    data object Succeeded : InstallEvent
    data class Failed(val code: String, val message: String?) : InstallEvent
}

/** In-process channel from the install broadcast receiver to the update card. */
internal object UpdateInstallEvents {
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
    )

    fun writeCommitted(fromVersionCode: Long, toVersionCode: Long, toVersionName: String, vpnWasActive: Boolean) {
        preferences.edit()
            .putLong("from", fromVersionCode)
            .putLong("to", toVersionCode)
            .putString("to_name", toVersionName)
            .putBoolean("vpn", vpnWasActive)
            .putString("stage", STAGE_COMMITTED)
            .putInt("status", -1)
            .remove("message")
            .putLong("at", System.currentTimeMillis())
            .commit()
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
        )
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

    suspend fun install(apk: File, beforeCommit: suspend () -> Unit = {}): Int = withContext(Dispatchers.IO) {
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
                    apk.inputStream().use { input -> input.copyTo(output) }
                    session.fsync(output)
                }
                // R3.1 path 4: revalidate immediately before the session is committed.
                beforeCommit()
                val callback = Intent(context, UpdateInstallReceiver::class.java)
                    .setAction(UpdateInstallReceiver.ACTION_RESULT)
                val pending = android.app.PendingIntent.getBroadcast(
                    context,
                    sessionId,
                    callback,
                    android.app.PendingIntent.FLAG_UPDATE_CURRENT or android.app.PendingIntent.FLAG_MUTABLE,
                )
                session.commit(pending.intentSender)
            }
        } catch (exception: UpdateException) {
            runCatching { installer.abandonSession(sessionId) }
            throw exception
        } catch (exception: Exception) {
            runCatching { installer.abandonSession(sessionId) }
            updateFailure(UpdateCodes.INSTALL, exception.message ?: "install session failed")
        }
        sessionId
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
        val marker = UpdateMarker(context)
        when (status) {
            PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                marker.writeResult(status, message)
                UpdateInstallEvents.emit(InstallEvent.UserActionRequired)
                val confirmation = IntentCompat.getParcelableExtra(intent, Intent.EXTRA_INTENT, Intent::class.java)
                if (confirmation == null) {
                    UpdateInstallEvents.emit(InstallEvent.Failed(UpdateCodes.INSTALL, "installer dialog intent is missing"))
                } else {
                    try {
                        context.startActivity(confirmation.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    } catch (exception: Exception) {
                        UpdateInstallEvents.emit(InstallEvent.Failed(UpdateCodes.INSTALL, exception.message))
                    }
                }
            }
            PackageInstaller.STATUS_SUCCESS -> {
                marker.writeResult(status, message)
                UpdateInstallEvents.emit(InstallEvent.Succeeded)
            }
            else -> {
                marker.writeResult(status, message)
                UpdateInstallEvents.emit(InstallEvent.Failed(codeFor(status), message))
            }
        }
    }

    companion object {
        const val ACTION_RESULT = "org.miga.android.update.INSTALL_RESULT"

        internal fun codeFor(status: Int): String = when (status) {
            PackageInstaller.STATUS_FAILURE_ABORTED -> UpdateCodes.CANCELLED
            PackageInstaller.STATUS_FAILURE_BLOCKED -> UpdateCodes.INSTALL_BUSY
            PackageInstaller.STATUS_FAILURE_INCOMPATIBLE -> UpdateCodes.APK_SIGNER
            PackageInstaller.STATUS_FAILURE_INVALID -> UpdateCodes.APK_IDENTITY
            PackageInstaller.STATUS_FAILURE_STORAGE -> UpdateCodes.STORAGE
            PackageInstaller.STATUS_FAILURE_CONFLICT -> UpdateCodes.INSTALL_BUSY
            else -> UpdateCodes.INSTALL
        }
    }
}
