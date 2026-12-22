package org.miga.core

interface SessionCodec {
    val port: Int
    val ipv6Ready: Boolean get() = false
    fun encode(packet: ByteArray, port: Int): ByteArray?
    fun decode(datagram: ByteArray, port: Int): ByteArray?
    fun decode(datagram: ByteArray, port: Int, receivedAtNanos: LongArray): ByteArray? = decode(datagram, port)
}
