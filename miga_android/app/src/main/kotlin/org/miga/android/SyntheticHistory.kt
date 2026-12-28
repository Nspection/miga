package org.miga.android

import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import org.miga.core.SyntheticPool
import org.miga.core.SyntheticSlots
import java.security.MessageDigest

/** Local tombstones only. Never store a DNS answer, server, profile or UID.
 * A failed insert cannot expose a new address. Never recycle slots on restart. */
internal class SyntheticHistory(context: Context) : SyntheticSlots {
    private val file = context.noBackupFilesDir.resolve("synthetic-slots-v1.db")
    val hasReservations get() = file.exists()
    private val database = lazy {
        SQLiteDatabase.openOrCreateDatabase(file.absolutePath, null) { error("Invalid synthetic address history") }.apply {
            execSQL("CREATE TABLE IF NOT EXISTS slots (id INTEGER PRIMARY KEY, name TEXT UNIQUE NOT NULL)")
        }
    }
    private val db by database

    @Synchronized fun close() {
        if (database.isInitialized()) db.close()
    }

    private val recent = LinkedHashMap<String, Int>(128, .75f, true)

    @Synchronized override fun reserve(name: String, index: Int): Int? {
        val key = "$name#$index"
        recent[key]?.let { return it }
        val digest = android.util.Base64.encodeToString(
            MessageDigest.getInstance("SHA-256").digest(key.toByteArray()), android.util.Base64.NO_WRAP)
        val slot = db.rawQuery("SELECT id FROM slots WHERE name=?", arrayOf(digest)).use {
            if (it.moveToFirst()) it.getInt(0) else null
        } ?: db.compileStatement("INSERT INTO slots(name) SELECT ? WHERE " +
            "(SELECT coalesce(max(id),0) FROM slots) < " + SyntheticPool.SIZE).use {
            it.bindString(1, digest)
            it.executeInsert().toInt()
        }
        if (slot !in 1..SyntheticPool.SIZE) return null
        if (recent.size >= 4096) recent.remove(recent.keys.first())
        recent[key] = slot
        return slot
    }
}

internal fun reconcileSyntheticCapture(captured: Boolean, available: Boolean, hasDomainRules: Boolean,
                                       updateDns: (Boolean) -> Unit, restoreCapture: () -> Unit) {
    updateDns(captured && available)
    if (!captured && available && hasDomainRules) restoreCapture()
}

@Suppress("DEPRECATION")
internal fun poolAvailable(manager: ConnectivityManager): Boolean = runCatching {
    val first = listOf(false, true).map { SyntheticPool.address(1, it).inet() }
    manager.allNetworks.all { network ->
        val properties = manager.getLinkProperties(network) ?: return@all false
        val caps = manager.getNetworkCapabilities(network) ?: return@all false
        if (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
            properties.linkAddresses.any { it.address.hostAddress == "10.254.83.2" }) return@all true
        properties.routes.none { route ->
            val prefix = route.destination
            prefix.prefixLength > 0 && (first.any { prefix.contains(it) } ||
                SyntheticPool.contains(org.miga.core.IpAddress.read(prefix.address.address, 0,
                    prefix.address.address.size == 16)))
        } && (properties.linkAddresses.map { it.address } + properties.dnsServers).none {
            SyntheticPool.contains(org.miga.core.IpAddress.read(it.address, 0, it.address.size == 16))
        }
    }
}.getOrDefault(false)
