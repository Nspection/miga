package org.miga.android

import android.os.SystemClock
import java.net.DatagramPacket
import java.net.InetAddress
import java.net.SocketException
import java.net.SocketTimeoutException
import kotlin.concurrent.thread

/** The outer session owns physical sockets. The inner session sees only native UDP queues. */
internal class MirrorLink(private val endpoint: ServerSession, val outer: ProtocolTransport, target: ServerSession) {
    val id = ProtocolV2Native.mirrorCreate(target.serverIp, target.firstPort).also { check(it != 0L) }
    @Volatile private var stopped = false
    @Volatile var failed = false
        private set

    fun start() {
        pump("receive") {
            while (!stopped) {
                val datagram = outer.receive() ?: break
                if (datagram.sourceIp != endpoint.serverIp || datagram.sourcePort != outer.port) continue
                val packet = outer.decode(datagram.bytes, datagram.sourcePort) ?: continue
                ProtocolV2Native.mirrorAccept(id, packet)
            }
        }
        pump("send") {
            val deadline = SystemClock.elapsedRealtime() + 18_000
            var nextProbe = 0L
            var nextHealth = 0L
            while (!stopped) {
                val now = SystemClock.elapsedRealtime()
                if (now >= nextHealth) {
                    check(!outer.checkDataPath(now) && outer.refusal() == null && outer.negotiatedRevision() >= 0)
                    nextHealth = now + 1000
                }
                val ready = ProtocolV2Native.mirrorReady(id)
                check(ready || now < deadline)
                if (!outer.sessionReady()) {
                    Thread.sleep(40)
                    continue
                }
                if (!ready && now >= nextProbe) {
                    // mirrorCreate already queued the first probe.
                    if (nextProbe != 0L) check(ProtocolV2Native.mirrorProbe(id) || ProtocolV2Native.mirrorReady(id))
                    nextProbe = now + 1000
                }
                val packet = ProtocolV2Native.mirrorPoll(id, 80) ?: continue
                val port = outer.port
                if (port == 0) continue
                val bytes = outer.encode(packet, port) ?: continue
                outer.send(bytes, port)
            }
        }
    }

    private fun pump(direction: String, operation: () -> Unit) {
        thread(name = "MIGA mirror $direction", isDaemon = true) {
            try { operation() }
            catch (_: Exception) { /* Surface failure to the owner through its normal receive path. */ }
            finally {
                if (!stopped) failed = true
                stopped = true
            }
        }
    }

    fun awaitProbe(): Boolean {
        checkAlive()
        if (ProtocolV2Native.mirrorReady(id)) return true
        Thread.sleep(30)
        return false
    }

    fun send(port: Int, bytes: ByteArray) {
        checkAlive()
        if (!ProtocolV2Native.mirrorSend(id, port, bytes)) throw SocketException("Mirror send failed")
    }

    fun receive(packet: DatagramPacket, server: InetAddress) {
        checkAlive()
        val frame = ProtocolV2Native.mirrorReceive(id, 80) ?: throw SocketTimeoutException()
        unpackMirrorDatagram(frame, packet, server)
    }

    private fun checkAlive() {
        if (stopped) throw SocketException("Mirror disconnected")
    }

    fun close() {
        stopped = true
        try { outer.close() } finally { ProtocolV2Native.mirrorClose(id) }
    }
}

internal fun unpackMirrorDatagram(frame: ByteArray, packet: DatagramPacket, server: InetAddress) {
    if (frame.size < 3 || frame.size - 2 > packet.length) throw SocketException("Invalid mirror datagram")
    val port = ((frame[0].toInt() and 255) shl 8) or (frame[1].toInt() and 255)
    if (port == 0) throw SocketException("Invalid mirror port")
    frame.copyInto(packet.data, packet.offset, 2)
    packet.length = frame.size - 2
    packet.address = server
    packet.port = port
}
