package org.miga.android

import android.os.SystemClock
import java.net.DatagramPacket
import java.net.InetAddress
import java.net.SocketException
import java.net.SocketTimeoutException
import kotlin.concurrent.thread

internal class MirrorPathReadiness(
    private val outerReady: () -> Boolean,
    private val innerSessionReady: () -> Boolean,
    private val innerDataPathReady: () -> Boolean,
    private val innerLegacyDataPathActive: () -> Boolean,
) {
    fun sessionReady() = outerReady() && innerSessionReady()
    fun dataPathReady() = outerReady() && innerDataPathReady()
    fun legacyDataPathActive() = outerReady() && innerLegacyDataPathActive()
}

/** Single consumer. A poll already in progress at shutdown could have observed an empty
 * queue before native Stop enqueued Close. Only a fresh poll can finish the sender. */
internal class MirrorSender(private val poll: () -> ByteArray?, private val send: (ByteArray) -> Boolean) {
    private var pending: ByteArray? = null
    @Volatile var draining = false
        private set

    fun step(): Boolean {
        val finalPoll = draining
        val packet = pending ?: poll() ?: return !finalPoll
        pending = if (send(packet)) null else packet
        return true
    }

    fun drain(worker: Thread, release: () -> Unit) {
        draining = true
        try { worker.join(1500) }
        finally { release() }
    }
}

/** The outer session owns physical sockets. The inner session sees only native UDP queues. */
internal class MirrorChannel(private val endpoint: ServerSession, val outer: ProtocolTransport) {
    @Volatile private var stopped = false
    @Volatile var refusal: SessionRefusal? = null
        private set
    @Volatile var failed = false
        private set

    private var worker: Thread? = null
    private lateinit var sender: MirrorSender

    fun start(accept: (ByteArray) -> Unit, poll: () -> ByteArray?) {
        pump("receive") {
            while (!stopped) {
                val datagram = outer.receive() ?: break
                if (datagram.sourceIp != endpoint.serverIp || datagram.sourcePort != outer.port) continue
                val packet = outer.decode(datagram.bytes, datagram.sourcePort) ?: continue
                accept(packet)
            }
        }
        sender = MirrorSender(poll) { packet ->
            // A rebind can retire the port while poll is waiting. Keep the dequeued
            // datagram until the outer transport has a confirmed port again.
            val port = outer.port
            val bytes = if (port != 0) outer.encode(packet, port) else null
            if (bytes != null) {
                outer.send(bytes, port)
                true
            } else if (!sender.draining && port != 0 && outer.sessionReady() && outer.port == port) {
                true // Normal encode drop on an otherwise healthy path.
            } else {
                Thread.sleep(20)
                false
            }
        }
        worker = pump("send") {
            var deadline = SystemClock.elapsedRealtime() + 18_000
            var nextHealth = 0L
            while (!stopped) {
                val now = SystemClock.elapsedRealtime()
                if (now >= nextHealth) {
                    refusal = outer.refusal()
                    check(refusal == null && !outer.checkDataPath(now) && outer.negotiatedRevision() >= 0)
                    nextHealth = now + 1000
                }
                if (!outer.sessionReady()) {
                    check(now < deadline)
                    Thread.sleep(40)
                    continue
                }
                // Allow a running resume to finish, but never leave the inner
                // tunnel waiting forever after an earlier successful connection.
                deadline = now + 45_000
                if (!sender.step()) stopped = true
            }
        }
    }

    private fun pump(direction: String, operation: () -> Unit): Thread =
        thread(name = "MIGA mirror $direction", isDaemon = true) {
            try { operation() }
            catch (_: Exception) { /* Surface failure to the owner through its normal receive path. */ }
            finally {
                if (!stopped) failed = true
                stopped = true
            }
        }

    fun drainAndClose(release: () -> Unit) {
        val sending = worker
        if (sending == null || !sending.isAlive) return release()
        thread(name = "MIGA mirror close", isDaemon = true) {
            sender.drain(sending, release)
        }
    }

    fun checkAlive() {
        refusal?.let { throw SshMirrorFailure(mirrorLimitMessage(it.reason)) }
        if (stopped) throw SocketException("Mirror disconnected")
    }

    fun sessionReady() = !stopped && outer.sessionReady()

    fun close() {
        stopped = true
        outer.close()
    }
}

// Called only after the 2.x producer has been retired, before native Stop queues Close.
// The native queue holds at most 128 packets. Do not let a saturated queue drop Close.
internal fun discardRetiredData(poll: () -> ByteArray?) {
    repeat(128) { if (poll() == null) return }
}

internal class MirrorLink(endpoint: ServerSession, val outer: ProtocolTransport, target: ServerSession) {
    private val channel = MirrorChannel(endpoint, outer)
    val id = ProtocolV2Native.mirrorCreate(target.serverIp, target.firstPort).also { check(it != 0L) }
    val failed get() = channel.failed
    val refusal get() = channel.refusal

    fun start() = channel.start({ ProtocolV2Native.mirrorAccept(id, it) }, { ProtocolV2Native.mirrorPoll(id, 80) })
    fun sessionReady() = channel.sessionReady()

    fun awaitOuter(): Boolean {
        channel.checkAlive()
        if (sessionReady() && ProtocolV2Native.mirrorReady(id)) return true
        Thread.sleep(30)
        return false
    }

    fun send(port: Int, bytes: ByteArray) {
        channel.checkAlive()
        if (!ProtocolV2Native.mirrorSend(id, port, bytes)) throw SocketException("Mirror send failed")
    }

    private var retiring = false

    // The close worker waits out the last receive (at most 80 ms) off the UI thread.
    // A retiring TUN reader must not consume the Close acknowledgement.
    @Synchronized fun takeCloseReceiver() { retiring = true }

    @Synchronized fun receive(packet: DatagramPacket, server: InetAddress, closing: Boolean = false) {
        if (retiring != closing) throw SocketException("Mirror receiver retired")
        channel.checkAlive()
        val frame = ProtocolV2Native.mirrorReceive(id, 80) ?: throw SocketTimeoutException()
        unpackMirrorDatagram(frame, packet, server)
    }

    // Native 2.x Stop joins its control thread before returning, so Close is now
    // either queued or in flight. Never compete with the sender for the last packet.
    fun prepareNativeStop() = discardRetiredData { ProtocolV2Native.mirrorPoll(id, 0) }

    fun closeAfterNativeStop() = channel.drainAndClose(::close)

    fun close() {
        try { channel.close() } finally { ProtocolV2Native.mirrorClose(id) }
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
