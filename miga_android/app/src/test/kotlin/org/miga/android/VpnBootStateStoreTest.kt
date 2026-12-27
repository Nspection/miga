package org.miga.android

import android.content.SharedPreferences
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

internal class InMemorySharedPreferences : SharedPreferences {
    val data = linkedMapOf<String, Any?>()
    var commitCount = 0
    var applyCount = 0

    override fun getAll(): MutableMap<String, *> = LinkedHashMap(data)
    override fun getString(key: String?, defValue: String?): String? =
        if (key != null && data.containsKey(key)) data[key] as? String else defValue
    @Suppress("UNCHECKED_CAST")
    override fun getStringSet(key: String?, defValues: MutableSet<String>?): MutableSet<String>? =
        if (key != null && data.containsKey(key)) (data[key] as? Set<String>)?.toMutableSet() else defValues
    override fun getInt(key: String?, defValue: Int): Int =
        if (key != null && data.containsKey(key)) (data[key] as? Int) ?: defValue else defValue
    override fun getLong(key: String?, defValue: Long): Long =
        if (key != null && data.containsKey(key)) (data[key] as? Long) ?: defValue else defValue
    override fun getFloat(key: String?, defValue: Float): Float =
        if (key != null && data.containsKey(key)) (data[key] as? Float) ?: defValue else defValue
    override fun getBoolean(key: String?, defValue: Boolean): Boolean =
        if (key != null && data.containsKey(key)) (data[key] as? Boolean) ?: defValue else defValue
    override fun contains(key: String?): Boolean = key != null && data.containsKey(key)
    override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) {}
    override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) {}

    override fun edit(): SharedPreferences.Editor = object : SharedPreferences.Editor {
        private var clear = false
        private val pending = linkedMapOf<String, Any?>()
        private val removed = hashSetOf<String>()

        override fun putString(key: String?, value: String?) = apply { if (key != null) pending[key] = value }
        override fun putStringSet(key: String?, values: MutableSet<String>?) = apply { if (key != null) pending[key] = values?.toSet() }
        override fun putInt(key: String?, value: Int) = apply { if (key != null) pending[key] = value }
        override fun putLong(key: String?, value: Long) = apply { if (key != null) pending[key] = value }
        override fun putFloat(key: String?, value: Float) = apply { if (key != null) pending[key] = value }
        override fun putBoolean(key: String?, value: Boolean) = apply { if (key != null) pending[key] = value }
        override fun remove(key: String?) = apply { if (key != null) { removed.add(key); pending.remove(key) } }
        override fun clear() = apply { clear = true; pending.clear(); removed.clear() }

        private fun flush() {
            if (clear) data.clear()
            removed.forEach { data.remove(it) }
            pending.forEach { (k, v) -> if (v == null) data.remove(k) else data[k] = v }
        }

        override fun commit(): Boolean {
            flush()
            commitCount++
            return true
        }

        override fun apply() {
            flush()
            applyCount++
        }
    }
}

class VpnBootStateStoreTest {
    @Test fun upgradeFromLegacyDefaultsToDesiredOffAndNoFailure() {
        val prefs = InMemorySharedPreferences()
        val store = BootRestoreStore(prefs) { 1000L }

        assertFalse(store.desiredOn)
        assertNull(store.failure.value)
        assertNull(store.lastBootKey)
        assertFalse(store.tryClaimBootAttempt("bc:1:bid:boot-1"))
        assertEquals(0, prefs.commitCount)
        assertEquals(0, prefs.applyCount)
    }

    @Test fun bootKeyFormatCombinesBootCountAndBootId() {
        assertEquals("bc:12:bid:uuid-1234", VpnBootStateStore.formatBootKey(12, "uuid-1234\n"))
        assertEquals("bc:-1:bid:", VpnBootStateStore.formatBootKey(-1, ""))
    }

    @Test fun bootClaimIsIdempotentPerBootAndAllowsNextBoot() {
        val prefs = InMemorySharedPreferences()
        val store = BootRestoreStore(prefs) { 2000L }

        store.markEstablished()
        assertTrue(store.desiredOn)
        assertNull(store.failure.value)
        assertEquals(BootRestoreStore.SCHEMA_VERSION, store.schemaVersion)

        // First boot event (BOOT_COMPLETED) claims attempt.
        assertTrue(store.tryClaimBootAttempt("bc:5:bid:boot-a"))
        // Second broadcast in the same boot (QUICKBOOT_POWERON) is rejected.
        assertFalse(store.tryClaimBootAttempt("bc:5:bid:boot-a"))
        // Next reboot with a new bootKey succeeds.
        assertTrue(store.tryClaimBootAttempt("bc:6:bid:boot-b"))
        assertEquals("bc:6:bid:boot-b", store.lastBootKey)
        assertEquals(0, prefs.applyCount)
    }

    @Test fun stoppedByUserAndRevokedClearDesiredOnAndFailure() {
        val prefs = InMemorySharedPreferences()
        val store = BootRestoreStore(prefs) { 3000L }

        store.markEstablished()
        store.recordBootFailure("bc:1:bid:a", AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED)
        assertTrue(store.desiredOn)
        assertEquals(AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED, store.failure.value)

        store.markStoppedByUser()
        assertFalse(store.desiredOn)
        assertNull(store.failure.value)
        assertFalse(store.tryClaimBootAttempt("bc:2:bid:b"))

        store.markEstablished()
        assertTrue(store.desiredOn)
        store.markRevoked()
        assertFalse(store.desiredOn)
        assertNull(store.failure.value)
        assertFalse(store.tryClaimBootAttempt("bc:3:bid:c"))
    }

    @Test fun failureTransitionsFollowPolicyAndPersistAcrossRecreation() {
        var now = 5000L
        val prefs = InMemorySharedPreferences()
        val store = BootRestoreStore(prefs) { now }

        for (reason in AutoRestoreFailureReason.entries) {
            now += 100L
            store.markEstablished()
            val key = "bc:10:bid:${reason.name}"
            store.recordBootFailure(key, reason)

            val expectedDesiredOn = reason == AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED
            assertEquals("desiredOn for $reason", expectedDesiredOn, store.desiredOn)
            assertEquals(reason, store.failure.value)
            assertEquals(key, store.failureBootKey)
            assertEquals(now, store.failureAtMs)

            // Reopen store to verify persistence via commit().
            val reopened = BootRestoreStore(prefs) { now }
            assertEquals(reason, reopened.failure.value)
            assertEquals(expectedDesiredOn, reopened.desiredOn)
        }
        assertEquals(0, prefs.applyCount)
    }

    @Test fun dismissFailureClearsOnlyReasonWithoutChangingDesiredOn() {
        val prefs = InMemorySharedPreferences()
        val store = BootRestoreStore(prefs) { 7000L }

        store.markEstablished()
        store.recordBootFailure("bc:1:bid:a", AutoRestoreFailureReason.BACKGROUND_START_RESTRICTED)
        assertTrue(store.desiredOn)
        store.dismissFailure()
        assertNull(store.failure.value)
        assertTrue("BACKGROUND_START_RESTRICTED keeps desiredOn=true after dismiss", store.desiredOn)

        store.recordBootFailure("bc:2:bid:b", AutoRestoreFailureReason.OTHER_VPN_ACTIVE)
        assertFalse(store.desiredOn)
        store.dismissFailure()
        assertNull(store.failure.value)
        assertFalse("OTHER_VPN_ACTIVE keeps desiredOn=false after dismiss", store.desiredOn)
    }

    @Test fun markEstablishedClearsPreviousFailureAndCorruptStoredReasonIsIgnored() {
        val prefs = InMemorySharedPreferences()
        prefs.data[BootRestoreStore.KEY_FAILURE_REASON] = "UNKNOWN_FUTURE_REASON"
        val store = BootRestoreStore(prefs)
        assertNull(store.failure.value)

        store.recordBootFailure("bc:1:bid:a", AutoRestoreFailureReason.START_FAILED)
        assertEquals(AutoRestoreFailureReason.START_FAILED, store.failure.value)
        store.markEstablished()
        assertTrue(store.desiredOn)
        assertNull(store.failure.value)
    }
}
