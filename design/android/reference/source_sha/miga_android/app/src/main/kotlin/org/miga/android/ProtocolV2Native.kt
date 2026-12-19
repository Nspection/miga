package org.miga.android

import java.util.function.BooleanSupplier

internal object ProtocolV2Native {
    init { System.loadLibrary("miga-v2") }
    external fun open(invitation: String, ip: Int, data: Int, control: Int, legacyUtc: Boolean,
                      mobile: Boolean, warmupCount: Int, warmupSize: Int, warmupFill: Int,
                      warmupPause: Int, warmupContent: Int, automatic: Boolean = false, limitToV20: Boolean = false, strict: Boolean = false): Long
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
