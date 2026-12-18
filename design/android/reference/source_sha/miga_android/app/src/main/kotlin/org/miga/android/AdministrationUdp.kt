package org.miga.android

import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

internal enum class SessionAdminDelivery(val code: Int) { NOT_SENT(1), SENT(2), REPLY(3) }

internal fun sessionAdminReply(dispatch: Int, response: JSONObject?): JSONObject {
    if (dispatch == SessionAdminDelivery.NOT_SENT.code)
        throw AdministrationPreflightError(response?.optString("error")?.ifEmpty { null } ?: "admin_send_failed")
    if (dispatch == SessionAdminDelivery.REPLY.code && response != null) return response
    throw AdministrationError("operation_outcome_unknown")
}

internal fun probeRange(low: String, high: String): IntRange {
    val first = low.toIntOrNull()
    val last = high.ifEmpty { low }.toIntOrNull()
    if (first == null || last == null || first !in 1024..65535 || last !in first..65535 ||
        (low + high).any { it !in '0'..'9' }) throw AdministrationError("invalid_probe_range")
    return first..last
}

internal class UdpMeasurement(val localPorts: IntRange? = null, val serverPorts: IntRange? = null) {
    init {
        require(localPorts == null || serverPorts == null)
        for (ports in listOfNotNull(localPorts, serverPorts))
            require(ports.first in 1024..65535 && ports.last in ports.first..65535)
    }

    fun prepare(report: Boolean) = JSONObject().apply {
        if (report) put("report", true)
        serverPorts?.let {
            require(report)
            put("server_low", it.first)
            put("server_high", it.last)
        }
    }

    fun permits(port: Int, expected: Int?) = port in 1024..65535 &&
        (serverPorts?.contains(port) ?: (expected == null || expected == port))

    var port: Int? = null
    var sent = 0
    var confirmed = 0
    private var elapsed = 0L
    fun bind(socket: DatagramSocket) {
        if (port != null) socket.bind(InetSocketAddress(checkNotNull(port)))
        else if (localPorts == null) socket.bind(InetSocketAddress(0))
        else {
            for (candidate in localPorts) {
                try {
                    socket.bind(InetSocketAddress(candidate))
                    break
                } catch (_: java.net.BindException) { }
            }
            if (!socket.isBound) throw AdministrationError("probe_no_port")
        }
        port = socket.localPort
    }
    fun received(nanos: Long) {
        confirmed++
        elapsed += nanos
    }
    fun report(remotePort: Int, serverReceived: Int? = null, serverSent: Int? = null): String {
        val forward = serverReceived ?: sent.takeIf { confirmed == sent }
        val backward = serverSent ?: confirmed.takeIf { confirmed == sent }
        val total = backward?.plus(sent)
        val delivered = forward?.plus(confirmed)
        val lost = if (total != null && delivered != null) total - delivered else null
        val unknown = "нет данных"
        return "Телефон UDP " + (port ?: unknown) + " · сервер UDP " + remotePort +
            "\nОтправлено пакетов · " + (total ?: unknown) + " · доставлено · " + (delivered ?: unknown) +
            " · потеряно · " + (lost ?: unknown) +
            "\nКлиент → сервер · " + (forward ?: unknown) + " из " + sent +
            " · обратно · " + confirmed + " из " + (backward ?: unknown) +
            if (confirmed > 0) " · " + (elapsed / confirmed / 1_000_000) + " мс"
            else "\nОтвет не получен. Проверьте сеть и повторите."
    }
}

internal fun checkAdministrationUdp(server: InetAddress, ticket: JSONObject, confirmControlEntry: Boolean,
                                    expectedPort: Int? = null, isCurrent: () -> Boolean,
                                    measurement: UdpMeasurement? = null,
                                    socketFactory: () -> DatagramSocket = { DatagramSocket(null) },
                                    bind: (DatagramSocket) -> Unit): Boolean {
    val entryPort = ticket.getInt(if (confirmControlEntry) "bootstrap_port" else "port")
    val scheduled = if (confirmControlEntry) {
        val values = ticket.getJSONArray("scheduled_ports")
        require(values.length() in 1..2)
        List(values.length()) { values.getInt(it) }
    } else emptyList()
    val id = Base64.getUrlDecoder().decode(ticket.getString("id"))
    val key = Base64.getUrlDecoder().decode(ticket.getString("key"))
    try {
        require(id.size == 16 && key.size == 32 &&
            (if (confirmControlEntry) entryPort in 1024..65535 &&
                scheduled.distinct().size == scheduled.size && scheduled.all { it in 1024..65535 && it != entryPort }
            else measurement?.permits(entryPort, expectedPort)
                ?: (entryPort in 1024..65535 && (expectedPort == null || entryPort == expectedPort))))
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        val random = SecureRandom()
        fun tag(direction: Byte, body: ByteArray, previous: ByteArray?): ByteArray {
            mac.update(direction)
            if (previous != null) mac.update(previous)
            mac.update(body, 0, 352)
            return mac.doFinal()
        }
        fun newMessage(direction: Byte, previous: ByteArray?): ByteArray {
            val message = ByteArray(384).also(random::nextBytes)
            id.copyInto(message)
            tag(direction, message, previous).copyInto(message, 352)
            return message
        }
        socketFactory().use { probe ->
            if (measurement == null) probe.bind(InetSocketAddress(0)) else measurement.bind(probe)
            bind(probe)
            probe.soTimeout = 2500
            fun send(bytes: ByteArray) {
                val packet = DatagramPacket(bytes, bytes.size)
                requireAdministrationRoute(isCurrent)
                probe.send(packet)
            }
            fun exchange(port: Int, direction: Byte, replyDirection: Byte, previous: ByteArray?): ByteArray? {
                probe.connect(server, port)
                val request = newMessage(direction, previous)
                val started = System.nanoTime()
                send(request)
                if (measurement != null) measurement.sent++
                val response = DatagramPacket(ByteArray(request.size + 1), request.size + 1)
                probe.receive(response)
                if (response.length != request.size) return null
                val expected = tag(replyDirection, response.data, request.copyOfRange(352, 384))
                if (!MessageDigest.isEqual(expected, response.data.copyOfRange(352, 384))) return null
                measurement?.received(System.nanoTime() - started)
                return expected
            }
            val ready = exchange(entryPort, if (confirmControlEntry) 2 else 0,
                if (confirmControlEntry) 3 else 1, null) ?: return false
            for (port in scheduled) {
                val path = exchange(port, 4, 5, ready) ?: return false
                val ack = newMessage(6, path)
                repeat(3) {
                    send(ack)
                    if (it < 2) Thread.sleep(50)
                }
            }
            return true
        }
    } catch (_: java.io.IOException) {
        return false
    } finally {
        key.fill(0)
    }
}
