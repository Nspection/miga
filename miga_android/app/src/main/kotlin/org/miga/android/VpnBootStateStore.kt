package org.miga.android

import android.content.Context
import android.content.SharedPreferences
import android.provider.Settings
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.File

enum class AutoRestoreFailureReason {
    NO_PROFILE,
    INVITATION_REQUIRED,
    INVALID_ROUTING,
    PERMISSION_REVOKED,
    OTHER_VPN_ACTIVE,
    BACKGROUND_START_RESTRICTED,
    START_FAILED,
}

/**
 * Synchronous CE SharedPreferences store for boot auto-restore intent and failure UI state.
 * Uses [SharedPreferences.Editor.commit] on every transition so state survives immediate
 * reboot or process death.
 */
internal class BootRestoreStore(
    private val prefs: SharedPreferences,
    private val clock: () -> Long = System::currentTimeMillis,
) {
    private val lock = Any()
    private val mutableFailure = MutableStateFlow(readFailure())
    val failure: StateFlow<AutoRestoreFailureReason?> = mutableFailure.asStateFlow()

    val schemaVersion: Int
        get() = synchronized(lock) { prefs.getInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION) }

    val desiredOn: Boolean
        get() = synchronized(lock) { prefs.getBoolean(KEY_DESIRED_ON, false) }

    val lastBootKey: String?
        get() = synchronized(lock) { prefs.getString(KEY_LAST_BOOT_KEY, null) }

    val failureBootKey: String?
        get() = synchronized(lock) { prefs.getString(KEY_FAILURE_BOOT_KEY, null) }

    val failureAtMs: Long
        get() = synchronized(lock) { prefs.getLong(KEY_FAILURE_AT_MS, 0L) }

    fun tryClaimBootAttempt(bootKey: String): Boolean = synchronized(lock) {
        if (bootKey.isEmpty()) return false
        if (!prefs.getBoolean(KEY_DESIRED_ON, false)) return false
        if (prefs.getString(KEY_LAST_BOOT_KEY, null) == bootKey) return false
        prefs.edit()
            .putInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION)
            .putString(KEY_LAST_BOOT_KEY, bootKey)
            .commit()
    }

    fun markEstablished() = synchronized(lock) {
        prefs.edit()
            .putInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION)
            .putBoolean(KEY_DESIRED_ON, true)
            .remove(KEY_FAILURE_REASON)
            .commit()
        mutableFailure.value = null
    }

    fun markStoppedByUser() = synchronized(lock) {
        prefs.edit()
            .putInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION)
            .putBoolean(KEY_DESIRED_ON, false)
            .remove(KEY_FAILURE_REASON)
            .commit()
        mutableFailure.value = null
    }

    fun markRevoked() = synchronized(lock) {
        prefs.edit()
            .putInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION)
            .putBoolean(KEY_DESIRED_ON, false)
            .remove(KEY_FAILURE_REASON)
            .commit()
        mutableFailure.value = null
    }

    fun recordBootFailure(bootKey: String, reason: AutoRestoreFailureReason) = synchronized(lock) {
        val keepDesiredOn = reason == AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED
        prefs.edit()
            .putInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION)
            .putBoolean(KEY_DESIRED_ON, keepDesiredOn)
            .putString(KEY_FAILURE_REASON, reason.name)
            .putString(KEY_FAILURE_BOOT_KEY, bootKey)
            .putLong(KEY_FAILURE_AT_MS, clock())
            .commit()
        mutableFailure.value = reason
    }

    fun dismissFailure() = synchronized(lock) {
        prefs.edit()
            .putInt(KEY_SCHEMA_VERSION, SCHEMA_VERSION)
            .remove(KEY_FAILURE_REASON)
            .commit()
        mutableFailure.value = null
    }

    private fun readFailure(): AutoRestoreFailureReason? = synchronized(lock) {
        val raw = prefs.getString(KEY_FAILURE_REASON, null) ?: return null
        AutoRestoreFailureReason.entries.firstOrNull { it.name == raw }
    }

    companion object {
        const val SCHEMA_VERSION = 1
        const val KEY_SCHEMA_VERSION = "schema_version"
        const val KEY_DESIRED_ON = "desired_on"
        const val KEY_LAST_BOOT_KEY = "last_boot_key"
        const val KEY_FAILURE_REASON = "failure_reason"
        const val KEY_FAILURE_BOOT_KEY = "failure_boot_key"
        const val KEY_FAILURE_AT_MS = "failure_at_ms"
    }
}

object VpnBootStateStore {
    private const val PREFS_NAME = "vpn_boot_restore"
    private const val BOOT_ID_PATH = "/proc/sys/kernel/random/boot_id"

    @Volatile
    private var cached: BootRestoreStore? = null

    internal fun store(context: Context): BootRestoreStore {
        cached?.let { return it }
        return synchronized(this) {
            cached ?: BootRestoreStore(
                context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE),
            ).also { cached = it }
        }
    }

    internal fun useForTests(store: BootRestoreStore?) {
        synchronized(this) { cached = store }
    }

    internal fun formatBootKey(bootCount: Int, bootId: String): String =
        "bc:$bootCount:bid:${bootId.trim()}"

    fun bootKey(context: Context): String {
        val bootCount = runCatching {
            Settings.Global.getInt(context.contentResolver, Settings.Global.BOOT_COUNT, -1)
        }.getOrDefault(-1)
        val bootId = runCatching {
            File(BOOT_ID_PATH).readText(Charsets.UTF_8)
        }.getOrDefault("")
        return formatBootKey(bootCount, bootId)
    }

    fun failureState(context: Context): StateFlow<AutoRestoreFailureReason?> = store(context).failure

    fun desiredOn(context: Context): Boolean = store(context).desiredOn

    fun tryClaimBootAttempt(context: Context, bootKey: String): Boolean =
        store(context).tryClaimBootAttempt(bootKey)

    fun markEstablished(context: Context) = store(context).markEstablished()

    fun markStoppedByUser(context: Context) = store(context).markStoppedByUser()

    fun markRevoked(context: Context) = store(context).markRevoked()

    fun recordBootFailure(context: Context, bootKey: String, reason: AutoRestoreFailureReason) =
        store(context).recordBootFailure(bootKey, reason)

    fun dismissFailure(context: Context) = store(context).dismissFailure()
}
