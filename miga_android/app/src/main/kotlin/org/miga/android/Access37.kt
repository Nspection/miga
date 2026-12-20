package org.miga.android

import android.content.Context
import android.net.Network
import android.net.VpnService
import org.json.JSONObject
import org.miga.core.ReceivedDatagram
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.util.Base64

internal fun String.accessEnvelope(): JSONObject {
    require(startsWith("miga37:") && length <= 8192)
    val raw = Base64.getUrlDecoder().decode(substring(7))
    require(Base64.getUrlEncoder().withoutPadding().encodeToString(raw) == substring(7))
    val json = raw.decodeToString(throwOnInvalidSequence = true)
    UserPackageCodec.strictObject(json)
    return JSONObject(json)
}

internal fun String.innerInvitation() = if (startsWith("miga37:"))
    accessEnvelope().getString("invitation").also { require(it.startsWith("miga2:")) } else this

internal fun ServerQr.withInner(text: String): ServerQr {
    if (!pinned) return parseServerQr(text)
    val data = invitation.accessEnvelope().put("invitation", text)
    return parseAccess37("miga37:" + Base64.getUrlEncoder().withoutPadding().encodeToString(data.toString().toByteArray()))
}

internal val ServerQr.awg get() = protocol == "awg2" || protocol == "awg31"
internal val ServerQr.entryPort get() = if (invitation.startsWith("miga37:") && !awg)
    invitation.accessEnvelope().getInt("mirror_port") else null
internal val ServerQr.pinned get() = if (awg) invitation.accessEnvelope().getBoolean("pinned") else entryPort != null
internal val ServerQr.fixedRoute get() = awg || pinned
internal fun protocolTitle(type: String) = when (type) {
    "awg2" -> "AmneziaWG 2.0"
    "awg31" -> "AmneziaWG 3.1"
    else -> "MIGA"
}
internal val ServerQr.protocolLabel get() = protocolTitle(protocol.orEmpty())

internal fun parseAccess37(text: String): ServerQr {
    val body = text.accessEnvelope()
    val type = body.getString("protocol")
    if (type == "miga") {
        require(body.length() == 3 && body.get("mirror_port") is Int && body.getInt("mirror_port") in 1024..65535)
        return parseV2Invitation(text.innerInvitation()).copy(invitation = text)
    }
    require(type in listOf("awg2", "awg31")) { "Обновите MIGA для этого протокола." }
    require(body.length() == 7 && body.get("port") is Int)
    val port = body.getInt("port")
    val ip = SessionValidator.endpoint(body.getString("host"), port.toString(), port.toString()).first
    val id = body.getString("id")
    val pin = body.getString("certificate_sha256")
    require(body.get("pinned") is Boolean && port >= 1024 && id.matches(Regex("[0-9a-f]{32}")) &&
        pin.matches(Regex("[0-9a-f]{64}")) && body.getString("activation").matches(Regex("[A-Za-z0-9_-]{43}")))
    return ServerQr(ip, port, port, text, pin, id, type)
}

internal abstract class AccessTransport(protected val context: Context, protected val profile: ServerSession,
                                        final override val port: Int) : ProtocolTransport {
    protected val peer = InetSocketAddress(profile.serverAddress, port)
    protected fun open(network: Network) = DatagramSocket().also {
        try {
            check(((context as? VpnService) ?: MigaVpnService.current)?.protect(it) != false)
            network.bindSocket(it)
            it.connect(peer)
        } catch (failure: Throwable) { it.close(); throw failure }
    }
    override fun lease(): org.miga.core.DatagramTransport = this
    override fun refusal(): SessionRefusal? = null
    override fun sessionReady() = true
    override fun dataPathReady() = sessionReady()
    override fun dataPathNoResponse(now: Long) = false
    override fun checkDataPath(now: Long) = false
    override fun updatePhysicalPath(target: Network, observed: PhysicalPath?) = false
}

// Preserve separate source ports for MIGA data and control. Only the port prefix
// and the encrypted payload cross the network. The IP header stays inside MirrorLink.
internal class PinnedTransport(context: Context, network: Network, profile: ServerSession, port: Int) :
    AccessTransport(context, profile, port) {
    private val sockets = arrayOf(open(network), open(network))
    private val queue = java.util.concurrent.ArrayBlockingQueue<ByteArray>(128)
    init {
        sockets.forEachIndexed { index, socket ->
            kotlin.concurrent.thread(isDaemon = true, name = "MIGA entry") {
                val bytes = ByteArray(65535)
                try {
                    while (!socket.isClosed) {
                        val packet = DatagramPacket(bytes, bytes.size)
                        socket.receive(packet)
                        if (packet.length !in 3..65473) continue
                        val size = packet.length + 26
                        val frame = ByteBuffer.allocate(size)
                        frame.putShort(0x4500).putShort(size.toShort()).putInt(0).putInt(0x40110000)
                            .putInt(profile.serverIp).putInt(0x0afe5302).put(bytes, 0, 2)
                            .putShort((30001 + index).toShort()).putShort((size - 20).toShort()).putShort(0)
                            .put(bytes, 2, packet.length - 2)
                        queue.offer(frame.array())
                    }
                } catch (_: java.io.IOException) { close() }
            }
        }
    }
    override fun receive(): ReceivedDatagram? = queue.take().takeIf { it.isNotEmpty() }?.let {
        ReceivedDatagram(it, profile.serverIp, port)
    }
    override fun encode(packet: ByteArray, port: Int) = packet
    override fun decode(datagram: ByteArray, port: Int) = datagram
    override fun send(bytes: ByteArray, destinationPort: Int) {
        val source = ByteBuffer.wrap(bytes).getShort(20).toInt()
        val payload = bytes.copyOfRange(26, bytes.size)
        payload[0] = bytes[22]
        payload[1] = bytes[23]
        sockets[source - 30001].send(DatagramPacket(payload, payload.size, peer))
    }
    override fun updatePhysicalPath(target: Network, observed: PhysicalPath?) = target != current
    private var current = network
    override fun rebind(target: Network, path: PhysicalPath?) {
        if (target != current) {
            close()
            throw java.net.SocketException("Повторное подключение к зеркалу")
        }
    }
    override fun close() {
        sockets.forEach { it.close() }
        queue.clear()
        queue.offer(ByteArray(0))
    }
}
