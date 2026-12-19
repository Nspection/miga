package org.miga.android

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.SystemClock
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.security.MessageDigest
import java.util.UUID
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

internal data class FullRemovalPlan(val host: String, val token: String, val site: String,
                                    val backups: Int, val invitations: Int) {
    companion object {
        fun parse(reply: JSONObject, host: String): FullRemovalPlan {
            require(reply.optString("status") == "preview" && reply.getString("host") == host)
            return FullRemovalPlan(host, reply.getString("token"), reply.getString("site"),
                reply.getInt("backups"), reply.getInt("invitations")).also {
                require(it.token.matches(Regex("[0-9a-f]{64}")) && it.backups >= 0 && it.invitations >= 0)
            }
        }
    }
}

internal enum class RemovalOutcome(val message: String) {
    NOT_STARTED("Удаление не запущено. Не удалось подтвердить готовность канала проверки."),
    UNKNOWN("Исход неизвестен. Проверьте VPS по SSH до повторной попытки."),
    PARTIAL("MIGA удалена частично. Проверьте VPS по SSH."),
    FAILED("Сервер сообщил об ошибке удаления. Проверьте VPS по SSH."),
    CHANGED("План изменился. Откройте план заново и повторно подтвердите удаление."),
    REMOVED("MIGA полностью удалена с VPS.")
}

internal class RemovalTicket(reply: JSONObject) : AutoCloseable {
    val id = reply.getString("id").also { require(it.matches(Regex("[0-9a-f]{32}"))) }
    val port = reply.getInt("port").also { require(it in 1024..65535) }
    private val key = reply.getString("key").let { text ->
        require(text.matches(Regex("[0-9a-f]{64}")))
        ByteArray(32) { text.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
    }

    fun verify(packet: ByteArray): String? {
        val state = packet.toString(Charsets.US_ASCII).substringBefore(':')
        if (state !in setOf("ready", "running", "removed", "partial", "changed", "failed")) return null
        val hmac = Mac.getInstance("HmacSHA256")
        hmac.init(SecretKeySpec(key, "HmacSHA256"))
        val digest = hmac.doFinal("$id:$state".toByteArray(Charsets.US_ASCII))
        val hex = digest.joinToString("") { (it.toInt() and 255).toString(16).padStart(2, '0') }
        return state.takeIf { MessageDigest.isEqual("$state:$hex".toByteArray(Charsets.US_ASCII), packet) }
    }

    override fun close() = key.fill(0)
}

internal suspend fun trackRemoval(
    now: () -> Long,
    sleep: suspend (Long) -> Unit,
    poll: suspend (Int) -> String?,
    commit: suspend () -> Unit
): RemovalOutcome {
    var sent = false
    var deadline = now() + 10_000L
    while (now() < deadline) {
        val start = now()
        val state = try { poll((deadline - start).coerceIn(1, 1500).toInt()) }
        catch (_: IOException) { null }
        if (now() >= deadline) break
        when {
            !sent && state == "ready" -> {
                sent = true
                deadline = now() + 300_000L
                // A lost acknowledgement does not authorize a second commit.
                try { commit() }
                catch (e: CancellationException) { throw e }
                catch (_: Exception) { }
            }
            sent && state == "removed" -> return RemovalOutcome.REMOVED
            state == "changed" -> return RemovalOutcome.CHANGED
            state == "failed" -> return RemovalOutcome.FAILED
            sent && state == "partial" -> return RemovalOutcome.PARTIAL
        }
        val next = minOf(start + 2000L, deadline)
        sleep((next - now()).coerceAtLeast(0L))
    }
    return if (sent) RemovalOutcome.UNKNOWN else RemovalOutcome.NOT_STARTED
}

internal suspend fun removeWithReceipt(context: Context, plan: FullRemovalPlan, route: AdministrationRoute,
                                       current: () -> Boolean): RemovalOutcome {
    require(route !is AdministrationRoute.Ssh)
    suspend fun send(operation: String, fields: JSONObject = JSONObject()): JSONObject {
        requireAdministrationRoute(current)
        return route.request(UUID.randomUUID(), fields.put("scope", "lifecycle").put("operation", operation), current)
    }
    val response = send("preview")
    if (response.has("error")) return RemovalOutcome.NOT_STARTED
    val next = FullRemovalPlan.parse(response, plan.host)
    if (next != plan) return RemovalOutcome.CHANGED
    val reply = send("prepare", JSONObject().put("token", plan.token))
    if (reply.has("error")) return RemovalOutcome.NOT_STARTED
    return RemovalTicket(reply).use { ticket ->
        withContext(Dispatchers.IO) {
            val manager = checkNotNull(context.getSystemService(ConnectivityManager::class.java))
            val network = manager.availableNetworks().first { network ->
                manager.getNetworkCapabilities(network)?.let {
                    it.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                        it.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                        !it.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                } == true
            }
            val host = InetAddress.getByAddress(plan.host.split('.').map {
                it.toInt().also { octet -> require(octet in 0..255) }.toByte()
            }.toByteArray())
            DatagramSocket(null).use { socket ->
                check(MigaVpnService.current?.protect(socket) != false)
                network.bindSocket(socket)
                socket.connect(host, ticket.port)
                val query = ticket.id.toByteArray(Charsets.US_ASCII)
                trackRemoval(SystemClock::elapsedRealtime, { delay(it) }, { timeout ->
                    socket.soTimeout = timeout
                    socket.send(DatagramPacket(query, query.size))
                    val packet = DatagramPacket(ByteArray(128), 128)
                    socket.receive(packet)
                    ticket.verify(packet.data.copyOf(packet.length))
                }) {
                    withTimeoutOrNull(10_000L) {
                        send("commit", JSONObject().put("token", plan.token).put("id", ticket.id))
                    }
                }
            }
        }
    }
}
