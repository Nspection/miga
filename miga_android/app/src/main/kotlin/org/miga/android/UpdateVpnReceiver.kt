package org.miga.android

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.net.VpnService
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.miga.android.update.UpdateMarker
import org.miga.android.update.restoreAfterUpdate

/** Only our own verified update may resume a previously active, still authorized VPN. */
class UpdateVpnReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        val app = context.applicationContext
        val marker = UpdateMarker(app)
        val saved = marker.read() ?: return
        if (saved.stage !in setOf(UpdateMarker.STAGE_COMMITTED, UpdateMarker.STAGE_SUCCEEDED) ||
            !restoreAfterUpdate(saved.vpnWasActive, true, false, BuildConfig.VERSION_CODE.toLong(), saved.toVersionCode) ||
            editsLocked(VpnState.status.value.phase) ||
            runCatching { VpnService.prepare(app) == null }.getOrDefault(false).not() ||
            !marker.reserveRestore(background = true)) return

        val result = goAsync()
        VpnState.update(Phase.PREPARING, "Checking session settings")
        CoroutineScope(Dispatchers.Main.immediate).launch {
            try {
                val settings = withTimeout(6000) {
                    withContext(Dispatchers.IO) {
                        val store = DataStoreSettings(app)
                        val source = routingDefaults(store.read().decode())
                        val packages = if (source.full.enabled || source.assignments.isEmpty() &&
                            source.library.lists.none { it.apps.isNotEmpty() }) emptySet()
                        else app.packageManager.getInstalledApplications(0).mapTo(HashSet()) { it.packageName }
                        SettingsRepository(store, KeystoreSecretStore(app)) { false }
                            .snapshot(packages, DirectSupport.available(app), source)
                    }
                }
                // A stop from the notification, app or OS during IO wins.
                if (VpnState.status.value.phase != Phase.PREPARING) return@launch
                val current = marker.read()
                check(current?.sessionId == saved.sessionId && current.vpnWasActive && VpnService.prepare(app) == null)
                VpnState.begin()
                PendingSession.put(REQUEST, settings)
                ContextCompat.startForegroundService(app, Intent(app, MigaVpnService::class.java)
                    .putExtra(MigaVpnService.EXTRA_REQUEST_ID, REQUEST))
            } catch (_: Exception) {
                PendingSession.discard(REQUEST)
                if (VpnState.status.value.phase in setOf(Phase.PREPARING, Phase.STARTING))
                    VpnState.update(Phase.UNAVAILABLE, "Could not resume VPN after update")
            } finally {
                result.finish()
            }
        }
    }

    internal companion object {
        const val REQUEST = -44L
    }
}
