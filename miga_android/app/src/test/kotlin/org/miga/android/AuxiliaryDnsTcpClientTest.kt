package org.miga.android

import java.net.Socket
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.core.DnsRouting
import org.miga.core.MultiTunnelEngine
import org.miga.core.PacketDevice

class AuxiliaryDnsTcpClientTest {
    @Test fun retiredGenerationClosesSocketsAndReleasesCapacityImmediately() {
        val engine = MultiTunnelEngine(object : PacketDevice {
            override fun read(): ByteArray? = null
            override fun write(packet: ByteArray) {}
            override fun close() {}
        }, { 0 }, emptyMap(), "", { 0 }, { _, _, _ -> }, { _, _ -> })
        val entered = LinkedBlockingQueue<Socket>()
        val finish = CountDownLatch(1)
        val client = AuxiliaryDnsTcpClient(engine) { socket ->
            // Observe the socket before connect without touching the network.
            entered.add(socket)
            finish.await()
            false
        }
        var token = 0L
        fun submit(generation: Long) = client.submit(DnsRouting.TcpQuery(--token, "", generation, byteArrayOf()))
        fun socket(): Socket = entered.poll(2, TimeUnit.SECONDS).also { assertNotNull(it) }!!
        try {
            val retired = List(15) { submit(1); socket() }
            submit(2)
            val surviving = socket()
            submit(2)
            assertNull(entered.poll(100, TimeUnit.MILLISECONDS))

            client.retire("", 1)
            assertTrue(retired.all { it.isClosed })
            assertFalse(surviving.isClosed)
            submit(2)
            val replacement = socket()
            client.retire("", 1)
            assertFalse(surviving.isClosed)
            assertFalse(replacement.isClosed)
        } finally {
            finish.countDown()
            client.close()
        }
    }
}
