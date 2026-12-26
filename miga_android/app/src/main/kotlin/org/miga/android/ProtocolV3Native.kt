package org.miga.android

import android.content.Context
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress

// JNI returns null when idle, an encoded packet for this link, or an empty
// array when only this link must be retired. Never send the retirement signal.
internal inline fun handleMirrorCheck(packet: ByteArray?, send: (ByteArray) -> Unit): Boolean {
    if (packet == null) return true
    if (packet.isEmpty()) return false
    send(packet)
    return true
}

internal object ProtocolV3Native {
    init { System.loadLibrary("miga-v2") }
    external fun open(invitation: String, previous: Long, seed: ByteArray?, role: String, target: String?): Long
    external fun close(handle: Long)
    external fun port(handle: Long): Int
    external fun phase(handle: Long): Int
    external fun status(handle: Long): String
    external fun generation(handle: Long): Long
    external fun poll(handle: Long): ByteArray?
    external fun checkDataPath(handle: Long, verifyNow: Boolean): ByteArray?
    external fun hasDataReply(handle: Long): Boolean
    external fun discoveryExpired(handle: Long): Boolean
    external fun earlyChannelBind(handle: Long): ByteArray?
    external fun receive(handle: Long, bytes: ByteArray): ByteArray?
    external fun encode(handle: Long, bytes: ByteArray): ByteArray?
    external fun request(handle: Long, kind: Int, high: Long, low: Long, command: ByteArray?): Boolean
    external fun reply(handle: Long): ByteArray?
    external fun replied(handle: Long): Boolean
}

internal class ProtocolV3Path(profile: ServerSession, val socket: DatagramSocket, private val server: InetAddress,
                              context: Context, previous: ProtocolV3Path? = null, private val mirror: MirrorLink? = null,
                              purposeRole: String = "", purposeTarget: String? = null) {
    private var handle: Long = run {
        val seed = DeviceSeatKey.read(context)
        try {
            ProtocolV3Native.open(profile.invitation.innerInvitation(), previous?.handle ?: 0L,
                seed, purposeRole, purposeTarget?.innerInvitation()).also { check(it != 0L) }
        } finally { seed?.fill(0) }
    }
    val port = ProtocolV3Native.port(handle)
    val generation get() = ProtocolV3Native.generation(handle)
    val status get() = ProtocolV3Native.status(handle)
    val failed get() = when (ProtocolV3Native.phase(handle)) { 10, 12 -> true; else -> false }
    val awaitingChallenge get() = ProtocolV3Native.phase(handle) == 1
    val committing get() = when (ProtocolV3Native.phase(handle)) { 7, 8, 9, 11 -> true; else -> false }
    fun send(bytes: ByteArray) {
        if (mirror != null) mirror.send(port, bytes)
        else socket.send(DatagramPacket(bytes, bytes.size, server, port))
    }

    fun tick() {
        val bytes = ProtocolV3Native.poll(handle) ?: return
        send(bytes)
        if (ProtocolV3Native.phase(handle) == 2) {
            val bind = ProtocolV3Native.earlyChannelBind(handle) ?: return
            send(bind)
        }
    }
    fun encode(packet: ByteArray) = ProtocolV3Native.encode(handle, packet)
    fun receive(bytes: ByteArray) = ProtocolV3Native.receive(handle, bytes)
    fun replied() = ProtocolV3Native.replied(handle)
    fun queueProbe() = ProtocolV3Native.request(handle, 0, 0, 0, null)
    fun checkMirrorPath(verifyNow: Boolean) =
        handleMirrorCheck(ProtocolV3Native.checkDataPath(handle, verifyNow), ::send)
    fun hasDataReply() = ProtocolV3Native.hasDataReply(handle)
    fun discoveryExpired() = ProtocolV3Native.discoveryExpired(handle)
    fun beginTargetClose() = ProtocolV3Native.request(handle, 2, 0, 0, null)

    // The replacement inherits both the socket and the transit link. Never start
    // a separate close reader or release those resources during this handoff.
    fun releaseTarget() {
        check(mirror != null && handle != 0L)
        ProtocolV3Native.close(handle)
        handle = 0L
    }
    fun request(id: java.util.UUID, command: ByteArray): Boolean {
        if (!ProtocolV3Native.request(handle, 1, id.mostSignificantBits, id.leastSignificantBits, command)) return false
        tick()
        return true
    }
    fun reply() = ProtocolV3Native.reply(handle)
    fun close(notify: Boolean) {
        if (handle == 0L) return
        val closing = handle
        handle = 0L
        fun release() {
            try { ProtocolV3Native.close(closing) }
            finally {
                socket.close()
                mirror?.close()
            }
        }
        if (!notify || ProtocolV3Native.phase(closing) != 9) {
            release()
            return
        }
        // Keep the outer pump running until Closed is received or the close deadline expires.
        kotlin.concurrent.thread(name = "miga-close", isDaemon = true) {
            val reply = DatagramPacket(ByteArray(2048), 2048)
            try {
                finishV3Close(
                    prepare = { if (mirror != null) mirror.takeCloseReceiver() else socket.soTimeout = 120 },
                    ready = { ProtocolV3Native.phase(closing) == 9 },
                    request = { ProtocolV3Native.request(closing, 2, 0, 0, null) },
                    transmit = { ProtocolV3Native.poll(closing)?.let(::send) },
                    receive = {
                        reply.length = reply.data.size
                        if (mirror != null) mirror.receive(reply, server, closing = true) else socket.receive(reply)
                        if (reply.address == server && reply.port == port)
                            ProtocolV3Native.receive(closing, reply.data.copyOf(reply.length))
                    },
                    release = ::release,
                )
            } catch (_: java.io.IOException) {
                android.util.Log.w("MigaUdpBuffer", "3.0 close interrupted by network loss")
            } catch (_: SshMirrorFailure) {
                android.util.Log.w("MigaUdpBuffer", "3.0 close interrupted by mirror refusal")
            }
        }
    }
}

internal fun finishV3Close(prepare: () -> Unit, ready: () -> Boolean, request: () -> Boolean,
                           transmit: () -> Unit, receive: () -> Unit, release: () -> Unit) {
    try {
        prepare()
        val until = System.nanoTime() + 1_500_000_000L
        var requested = false
        while (System.nanoTime() < until && ready()) {
            if (!requested) requested = request()
            transmit()
            try { receive() } catch (_: java.net.SocketTimeoutException) { continue }
        }
    } finally {
        release()
    }
}
