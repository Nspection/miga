package org.miga.android

import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import org.miga.core.SyntheticPool
import org.miga.core.SyntheticSlots
import java.net.InetAddress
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

internal fun shouldCaptureSyntheticPool(available: Boolean, hasDomainRules: Boolean, hasReservations: Boolean): Boolean =
    hasReservations || available && hasDomainRules

internal enum class SyntheticPoolAvailability { AVAILABLE, CONFLICT, UNKNOWN }

internal fun reconcileSyntheticCapture(captured: Boolean, availability: SyntheticPoolAvailability, hasDomainRules: Boolean,
                                       dnsEnabled: Boolean, networkChanged: Boolean,
                                       hasReservations: () -> Boolean, updateDns: (Boolean) -> Unit,
                                       replaceCapture: () -> Unit) {
    val available = availability == SyntheticPoolAvailability.AVAILABLE
    val enableDns = captured && available
    if (networkChanged || dnsEnabled != enableDns) updateDns(enableDns)
    // A network can disappear between snapshots, including during TUN replacement.
    if (availability == SyntheticPoolAvailability.UNKNOWN) return
    // Disabling DNS waits for in-flight answers. Read history after that barrier.
    val shouldCapture = shouldCaptureSyntheticPool(available, hasDomainRules, hasReservations())
    if (captured != shouldCapture) replaceCapture()
}

internal const val TUN_IPV4_ADDRESS = "10.254.83.2"
internal const val TUN_IPV6_ADDRESS = "fd53:4d49:4741:1::2"
private val tunAddresses = listOf(TUN_IPV4_ADDRESS, TUN_IPV6_ADDRESS).map(InetAddress::getByName)

@Suppress("DEPRECATION")
internal fun syntheticPoolAvailability(manager: ConnectivityManager): SyntheticPoolAvailability = runCatching {
    val first = listOf(false, true).map { SyntheticPool.address(1, it).inet() }
    var complete = true
    for (network in manager.allNetworks) {
        val properties = manager.getLinkProperties(network)
        val caps = manager.getNetworkCapabilities(network)
        if (properties == null || caps == null) {
            complete = false
            continue
        }
        if (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
            tunAddresses.all { address -> properties.linkAddresses.any { it.address == address } }) continue
        val routeConflict = properties.routes.any { route ->
            val prefix = route.destination
            prefix.prefixLength > 0 && (first.any { prefix.contains(it) } ||
                SyntheticPool.contains(org.miga.core.IpAddress.read(prefix.address.address, 0,
                    prefix.address.address.size == 16)))
        }
        val addressConflict = (properties.linkAddresses.map { it.address } + properties.dnsServers).any {
            SyntheticPool.contains(org.miga.core.IpAddress.read(it.address, 0, it.address.size == 16))
        }
        if (routeConflict || addressConflict) return@runCatching SyntheticPoolAvailability.CONFLICT
    }
    if (complete) SyntheticPoolAvailability.AVAILABLE else SyntheticPoolAvailability.UNKNOWN
}.getOrDefault(SyntheticPoolAvailability.UNKNOWN)

internal fun poolAvailable(manager: ConnectivityManager): Boolean =
    syntheticPoolAvailability(manager) == SyntheticPoolAvailability.AVAILABLE
