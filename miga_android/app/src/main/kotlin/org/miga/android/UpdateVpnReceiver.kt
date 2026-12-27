package org.miga.android

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.net.VpnService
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
            !VpnLaunchCoordinator.canAcceptAutoLaunch() ||
            runCatching { VpnService.prepare(app) == null }.getOrDefault(false).not() ||
            !marker.reserveRestore(background = true)) return

        val result = goAsync()
        VpnLaunchCoordinator.launchFromUpdate(app, saved) {
            result.finish()
        }
    }
}
