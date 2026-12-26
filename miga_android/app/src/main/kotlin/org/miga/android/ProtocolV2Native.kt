package org.miga.android

import java.util.function.BooleanSupplier

internal object ProtocolV2Native {
    init { System.loadLibrary("miga-v2") }
    external fun open(invitation: String, ip: Int, data: Int, control: Int, legacyUtc: Boolean,
                      mobile: Boolean, warmupCount: Int, warmupSize: Int, warmupFill: Int,
                      warmupPause: Int, warmupContent: Int, automatic: Boolean = false, limitToV20: Boolean = false, strict: Boolean = false,
                      seed: ByteArray? = null, role: String = "", target: String? = null): Long
    external fun tcpCreate(targetIp: Int, port: Int): Long
    external fun tcpPoll(id: Long, timeoutMs: Int): ByteArray?
    external fun tcpAccept(id: Long, packet: ByteArray): Boolean
    external fun tcpWrite(id: Long, data: ByteArray): Int
    external fun tcpRead(id: Long, timeoutMs: Int): ByteArray?
    external fun tcpReady(id: Long): Boolean
    external fun tcpClose(id: Long)
    external fun mirrorCreate(targetIp: Int, firstPort: Int): Long
    external fun mirrorReady(link: Long): Boolean
    external fun mirrorPoll(link: Long, timeoutMs: Int): ByteArray?
    external fun mirrorAccept(link: Long, packet: ByteArray): Boolean
    external fun mirrorSend(link: Long, port: Int, bytes: ByteArray): Boolean
    external fun mirrorReceive(link: Long, timeoutMs: Int): ByteArray?
    external fun mirrorClose(link: Long)
    external fun openMirror(invitation: String, ip: Int, data: Int, control: Int, legacyUtc: Boolean,
                            mobile: Boolean, warmupCount: Int, warmupSize: Int, warmupFill: Int,
                            warmupPause: Int, warmupContent: Int, automatic: Boolean, limitToV20: Boolean,
                            strict: Boolean, link: Long, seed: ByteArray?, role: String, target: String?): Long
    external fun incompatible(handle: Long): Boolean
    external fun transfer(handle: Long): Boolean
    external fun rebind(handle: Long, data: Int, control: Int, mobile: Boolean,
                        warmupCount: Int, warmupSize: Int, warmupFill: Int,
                        warmupPause: Int, warmupContent: Int): Boolean
    external fun port(handle: Long): Int
    external fun negotiatedRevision(handle: Long): Int
    external fun ready(handle: Long): Boolean
    external fun hasNegotiatedUpgrade(handle: Long): Boolean
    external fun refusalReason(handle: Long): Int
    external fun refusalRetryAfterMs(handle: Long): Int
    external fun sendStale(handle: Long): Boolean
    external fun dataSent(handle: Long, port: Int)
    external fun probePath(handle: Long): Long
    external fun authenticatedPath(handle: Long, path: Long, latestDecode: Boolean): Boolean
    external fun legacyPath(handle: Long, path: Long): Boolean
    external fun sendProbe(handle: Long, path: Long, ip: Int): Boolean
    external fun encode(handle: Long, packet: ByteArray, port: Int): ByteArray?
    external fun decode(handle: Long, packet: ByteArray, port: Int, receivedAtNanos: LongArray? = null): ByteArray?
    external fun retainAdminSession(handle: Long): Long
    external fun sessionAdmin(retained: Long, operationHigh: Long, operationLow: Long,
                              datagramLimit: Int, command: ByteArray, canSend: BooleanSupplier, dispatch: IntArray): ByteArray?
    external fun verifyControlPorts(key: ByteArray, message: ByteArray, proof: ByteArray): Boolean
    external fun setControlPorts(handle: Long, first: Int, last: Int)
    external fun close(handle: Long)
}
