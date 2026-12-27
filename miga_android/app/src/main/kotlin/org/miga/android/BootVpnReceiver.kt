package org.miga.android

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.UserManager

/** Restores an active VPN tunnel after device reboot once CE storage is unlocked. */
class BootVpnReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action
        if (action != Intent.ACTION_BOOT_COMPLETED && action != ACTION_QUICKBOOT_POWERON) return
        val app = context.applicationContext ?: return
        val userManager = app.getSystemService(UserManager::class.java)
        if (userManager?.isUserUnlocked == false) return
        val bootKey = VpnBootStateStore.bootKey(app)
        if (!VpnBootStateStore.tryClaimBootAttempt(app, bootKey)) return
        val result = goAsync()
        VpnLaunchCoordinator.launchFromBoot(app, bootKey) {
            result.finish()
        }
    }

    internal companion object {
        const val ACTION_QUICKBOOT_POWERON = "android.intent.action.QUICKBOOT_POWERON"
    }
}
