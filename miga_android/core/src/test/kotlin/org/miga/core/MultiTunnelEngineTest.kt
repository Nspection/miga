package org.miga.core

import java.io.Closeable
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class MultiTunnelEngineTest {
    private class Device(private val onRead: () -> Unit = {}) : PacketDevice {
        val input = LinkedBlockingQueue<ByteArray>()
        val output = LinkedBlockingQueue<ByteArray>()
        val readObserved = LinkedBlockingQueue<Unit>()
        @Volatile var closed = false
        override fun read(): ByteArray? {
            onRead()
            while (!closed) input.poll(10, TimeUnit.MILLISECONDS)?.let { readObserved.add(Unit); return it }
            return null
        }
        override fun write(packet: ByteArray) { output.add(packet) }
        override fun close() { closed = true }
    }
    private class Transport(private val onReceive: () -> Unit = {}) : DatagramTransport {
        val input = LinkedBlockingQueue<ReceivedDatagram>()
        val output = LinkedBlockingQueue<ByteArray>()
        @Volatile var closed = false
        @Volatile var failSend = false
        @Volatile var failReceive = false
        @Volatile var endReceive = false
        var sendGate: CountDownLatch? = null
        val sendEntered = CountDownLatch(1)
        val blockedSendEntered = LinkedBlockingQueue<Unit>()
        var lateFailureGate: CountDownLatch? = null
        val receiveEntered = CountDownLatch(1)
        override fun receive(): ReceivedDatagram? {
            onReceive()
            lateFailureGate?.let { gate ->
                receiveEntered.countDown()
                gate.await()
                throw java.io.IOException("late failure from old reader")
            }
            while (!closed) {
                if (failReceive) throw java.io.IOException("simulated receive failure")
                if (endReceive) return null
                input.poll(10, TimeUnit.MILLISECONDS)?.let { return it }
            }
            return null
        }
        override fun send(bytes: ByteArray, destinationPort: Int) {
            if (failSend) throw java.io.IOException("simulated transport failure")
            sendEntered.countDown()
            sendGate?.let { blockedSendEntered.add(Unit); it.await() }
            output.add(bytes)
        }
        override fun close() { closed = true; sendGate?.countDown() }
    }
    private fun packet(src: Int, dst: Int, srcPort: Int, dstPort: Int, protocol: Int = 17,
                       payload: ByteArray = byteArrayOf()): ByteArray {
        val bytes = ByteArray((if (protocol == 17) 28 else 40) + payload.size)
        bytes[0] = 0x45
        Ipv4Packet.put16(bytes, 2, bytes.size)
        bytes[8] = 64
        bytes[9] = protocol.toByte()
        for (i in 0..3) {
            bytes[12+i] = (src ushr (24-8*i)).toByte()
            bytes[16+i] = (dst ushr (24-8*i)).toByte()
        }
        Ipv4Packet.put16(bytes, 20, srcPort)
        Ipv4Packet.put16(bytes, 22, dstPort)
        if (protocol == 17) Ipv4Packet.put16(bytes, 24, 8 + payload.size) else bytes[32] = 0x50
        payload.copyInto(bytes, if (protocol == 17) 28 else 40)
        Checksum.writeTransport(bytes, 20, protocol)
        Checksum.writeIpv4(bytes, 20)
        return bytes
    }
    private class TestCodec(override val port: Int = 6000) : SessionCodec {
        override val ipv6Ready = true
        override fun encode(packet: ByteArray, port: Int) = ByteArray(8) + packet
        override fun decode(datagram: ByteArray, port: Int) = datagram.copyOfRange(8, datagram.size)
    }
    private val codec = TestCodec()
    private fun server(id: String, generation: Long, transport: Transport, ip: Int, port: Int) =
        ServerTransport(id, generation, transport, TestCodec(port), ip)

    private fun packet6(last: Int, protocol: Int, port: Int, reply: Boolean = false): ByteArray {
        val bytes = ByteArray(if (protocol == 17) 48 else 60)
        bytes[0] = 0x6a
        bytes[5] = (bytes.size - 40).toByte()
        bytes[6] = protocol.toByte()
        bytes[7] = 64
        java.net.InetAddress.getByName("fd53:4d49:4741:1::2").address.copyInto(bytes, if (reply) 24 else 8)
        java.net.InetAddress.getByName("2001:db8::" + last.toString(16)).address.copyInto(bytes, if (reply) 8 else 24)
        Ipv4Packet.put16(bytes, 40, if (reply) 443 else port)
        Ipv4Packet.put16(bytes, 42, if (reply) port else 443)
        if (protocol == 17) bytes[45] = 8 else bytes[52] = 0x50
        Checksum.writeTransport(bytes, 40, protocol)
        return bytes
    }

    @Test fun detachedGenerationReleasesQueueSlotsForOtherProfiles() {
        val device = Device()
        val gate = CountDownLatch(1)
        val vpn = Transport().apply { sendGate = gate }
        val engine = MultiTunnelEngine(device, { 42 }, mapOf(42 to "vpn"), "vpn", { 0 },
            { _, _, _ -> }, { _, _ -> }, queueCapacity = 2, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("vpn", 1, vpn, 1, 6000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = true
                override fun close() {}
            }, 1)
            device.input.add(packet(1, 2, 3333, 443))
            assertTrue(vpn.sendEntered.await(2, TimeUnit.SECONDS))
            repeat(2) { engine.offerDirectResponse(1, packet(2, 1, 443, 3334)) }
            engine.detachDirect(1)
            device.input.add(packet(1, 2, 3333, 443))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            Thread.sleep(50)
            gate.countDown()
            repeat(2) { assertNotNull(vpn.output.poll(1, TimeUnit.SECONDS)) }
        } finally { gate.countDown(); engine.close() }
    }

    @Test fun readerAlreadyStoppedOnEofNotification() {
        val observed = LinkedBlockingQueue<Boolean>()
        lateinit var engine: MultiTunnelEngine
        engine = MultiTunnelEngine(Device(), { 41 }, emptyMap(), "a", { 0 }, { _, _, _ -> },
            { id, generation -> observed.add(engine.readerAlive(id, generation)) })
        engine.start()
        try {
            engine.attach(server("a", 1, Transport().apply { endReceive = true }, 1, 6000))
            assertEquals(false, observed.poll(2, TimeUnit.SECONDS))
        } finally { engine.close() }
    }

    private fun checkOwnerChange(protocol: Int, initial: Int = 41) {
        val uid = AtomicInteger(initial)
        val device = Device()
        val vpn = Transport()
        val direct = LinkedBlockingQueue<ByteArray>()
        val now = AtomicLong(0)
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val engine = MultiTunnelEngine(device, { key ->
            if (key.sourcePort == 1002) {
                entered.countDown()
                release.await()
            }
            uid.get()
        }, mapOf(42 to "a"), "a", now::get, { _, _, _ -> }, { _, _ -> }, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("a", 1, vpn, 1, 6000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet)
                override fun close() {}
            }, 1)
            fun request(seq: Long) = if (protocol == 6) tcpPacket(1, 2, 1001, 443, seq, 2)
                else packet(1, 2, 1001, 443)
            device.input.add(request(10))
            if (initial < 0) {
                val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
                while (engine.unknownOwnerDrops == 0L && System.nanoTime() < deadline) Thread.sleep(1)
                assertEquals(1L, engine.unknownOwnerDrops)
            } else {
                assertNotNull(direct.poll(2, TimeUnit.SECONDS))
            }
            now.set(if (initial < 0) 100 else 10000)
            if (protocol == 6) {
                device.input.add(request(10))
                assertNotNull(direct.poll(2, TimeUnit.SECONDS))
            }
            uid.set(42)
            device.input.add(request(77))
            assertNotNull(vpn.output.poll(1, TimeUnit.SECONDS))
            assertTrue(direct.isEmpty())
            engine.offerDirectResponse(1, packet(2, 1, 443, 1001, protocol))
            device.input.add(packet(1, 2, 1002, 443))
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            device.input.add(request(77))
            assertNotNull(vpn.output.poll(1, TimeUnit.SECONDS))
            assertTrue(device.output.isEmpty())
        } finally { release.countDown(); engine.close() }
    }

    @Test fun inboundActivityDoesNotExtendOwnerProofOrChangeOtherProfiles() {
        val uid = AtomicInteger(41)
        val device = Device()
        val one = Transport()
        val two = Transport()
        val now = AtomicLong(0)
        val direct = LinkedBlockingQueue<ByteArray>()
        val engine = MultiTunnelEngine(device, { uid.get() }, mapOf(42 to "a", 43 to "b"), "a",
            now::get, { _, _, _ -> }, { _, _ -> }, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("a", 1, one, 1, 6000))
            engine.attach(server("b", 1, two, 2, 6000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet)
                override fun close() {}
            }, 1)
            val request = packet(1, 2, 1001, 443)
            val reply = packet(2, 1, 443, 1001)
            device.input.add(request)
            assertNotNull(direct.poll(2, TimeUnit.SECONDS))
            now.set(110000)
            engine.offerDirectResponse(1, reply)
            assertContentEquals(reply, device.output.poll(2, TimeUnit.SECONDS))
            uid.set(42)
            now.set(150000)
            device.input.add(request)
            assertNotNull(one.output.poll(2, TimeUnit.SECONDS))
            uid.set(43)
            now.incrementAndGet()
            device.input.add(request)
            assertNotNull(two.output.poll(2, TimeUnit.SECONDS))
            one.input.add(ReceivedDatagram(codec.encode(reply, 6000), 1, 6000))
            engine.updateUidProfiles(mapOf(42 to "a"))
            device.input.add(request)
            assertContentEquals(request, direct.poll(2, TimeUnit.SECONDS))
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    private fun delayedUdp(initial: Int, next: Int, delay: Long, count: Int = 2, changePolicy: Boolean = false) {
        val device = Device()
        val vpn = Transport()
        val direct = LinkedBlockingQueue<Int>()
        val now = AtomicLong(100)
        val uid = AtomicInteger(initial)
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val engine = MultiTunnelEngine(device, { key ->
            if (key.sourcePort == 1002) 41 else {
                val captured = uid.get()
                entered.countDown()
                release.await()
                captured
            }
        }, mapOf(42 to "a"), "a", now::get, { _, _, _ -> }, { _, _ -> }, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("a", 1, vpn, 1, 6000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet.last().toInt())
                override fun close() {}
            }, 1)
            fun enqueue(marker: Int, port: Int = 1001) {
                device.input.add(packet(1, 2, port, 443, payload = byteArrayOf(marker.toByte())))
            }
            enqueue(1)
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            uid.set(next)
            now.addAndGet(minOf(delay, 10L))
            for (marker in 2..count) enqueue(marker)
            enqueue(99, 1002)
            assertEquals(99, direct.poll(2, TimeUnit.SECONDS)) // FIFO barrier and independent progress
            if (changePolicy) engine.updateUidProfiles(emptyMap())
            now.set(100 + delay)
            release.countDown()
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.inputDrops.queue + direct.size + vpn.output.size < count &&
                System.nanoTime() < deadline) Thread.sleep(1)
            val valid = if (changePolicy || delay >= 1000) emptyList() else (1..count).toList()
            assertEquals(valid.filter { (if (it == 1) initial else next) == 41 }, direct.toList())
            assertEquals(valid.filter { (if (it == 1) initial else next) == 42 }, vpn.output.map { it.last().toInt() })
            assertEquals((count - valid.size).toLong(), engine.inputDrops.queue)
        } finally { release.countDown(); engine.close() }
    }

    @Test fun delayedUdpDirectToVpn() = delayedUdp(41, 42, 10)
    @Test fun delayedUdpVpnToDirect() = delayedUdp(42, 41, 10)
    @Test fun delayedUdpSameTick() = delayedUdp(41, 42, 0)
    @Test fun delayedUdpPolicyChanged() = delayedUdp(42, 42, 10, changePolicy = true)
    @Test fun delayedUdpExpired() = delayedUdp(42, 41, 1000)
    @Test fun delayedUdpStableOwner() = delayedUdp(41, 41, 50)
    @Test fun delayedUdpBurst() = delayedUdp(42, 42, 10, 17)

    private fun policyDuringLookup(protocol: Int, owner: Int, aba: Boolean) {
        val device = Device()
        val vpn = Transport()
        val direct = LinkedBlockingQueue<Int>()
        val now = AtomicLong(100)
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val original = mapOf(42 to "a")
        val engine = MultiTunnelEngine(device, { key ->
            if (key.sourcePort == 1002) 41 else {
                val captured = owner
                entered.countDown()
                release.await()
                captured
            }
        }, original, "a", now::get, { _, _, _ -> }, { _, _ -> }, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("a", 1, vpn, 1, 6000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet.last().toInt())
                override fun close() {}
            }, 1)
            fun enqueue(marker: Int) {
                val payload = byteArrayOf(marker.toByte())
                device.input.add(if (protocol == 6) tcpPacket(1, 2, 1001, 443, 10, 2, payload)
                    else packet(1, 2, 1001, 443, payload = payload))
            }
            enqueue(1)
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            enqueue(2)
            device.input.add(packet(1, 2, 1002, 443, payload = byteArrayOf(99)))
            assertEquals(99, direct.poll(2, TimeUnit.SECONDS))
            if (aba) {
                engine.updateUidProfiles(if (owner == 41) original + (41 to "a") else emptyMap())
                engine.updateUidProfiles(original)
            } else engine.updateUidProfiles(original + (43 to "a"))
            now.set(110)
            release.countDown()
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.inputDrops.queue + direct.size + vpn.output.size < 2 &&
                System.nanoTime() < deadline) Thread.sleep(1)
            assertEquals(if (aba) 2L else 0L, engine.inputDrops.queue)
            val expected = if (aba) emptyList() else listOf(1, 2)
            val directPackets = mutableListOf<Int>()
            val tunnelPackets = mutableListOf<ByteArray>()
            direct.drainTo(directPackets)
            vpn.output.drainTo(tunnelPackets)
            assertEquals(if (owner == 41) expected else emptyList(), directPackets)
            assertEquals(if (owner == 42) expected else emptyList(), tunnelPackets.map { it.last().toInt() })
            enqueue(3)
            if (owner == 41) assertEquals(3, direct.poll(2, TimeUnit.SECONDS))
            else assertEquals(3, vpn.output.poll(2, TimeUnit.SECONDS)?.last()?.toInt())
        } finally { release.countDown(); engine.close() }
    }

    @Test fun unrelatedPolicyKeepsUdpDirect() = policyDuringLookup(17, 41, false)
    @Test fun unrelatedPolicyKeepsUdpVpn() = policyDuringLookup(17, 42, false)
    @Test fun unrelatedPolicyKeepsTcpDirect() = policyDuringLookup(6, 41, false)
    @Test fun unrelatedPolicyKeepsTcpVpn() = policyDuringLookup(6, 42, false)
    @Test fun changedPolicyRejectsUdpDirectAba() = policyDuringLookup(17, 41, true)
    @Test fun changedPolicyRejectsUdpVpnAba() = policyDuringLookup(17, 42, true)
    @Test fun changedPolicyRejectsTcpDirectAba() = policyDuringLookup(6, 41, true)
    @Test fun changedPolicyRejectsTcpVpnAba() = policyDuringLookup(6, 42, true)

    private fun delayedVpnReply(ipv6: Boolean, sameUid: Boolean = false, silent: Boolean = false) {
        val device = Device()
        val vpn = Transport()
        val uid = AtomicInteger(41)
        val missing = CountDownLatch(2)
        val stats = LinkedBlockingQueue<TunnelStats>()
        val observer = ConnectionOwnerResolver {
            uid.get().also { if (it < 0) missing.countDown() }
        }
        val engine = MultiTunnelEngine(device, observer, mapOf(41 to "a", 42 to "a"), "a",
            { 1000L }, { _, _, s -> stats.add(s) }, { _, _ -> }, allowDirect = true, udpObserver = observer)
        val source = 32403
        fun request() = if (ipv6) packet6(1, 17, source) else packet(1, 2, source, 443)
        fun reply(port: Int) = if (ipv6) packet6(1, 17, port, true) else packet(2, 1, 443, port)
        fun send(): Int {
            device.input.add(request())
            val encoded = assertNotNull(vpn.output.poll(2, TimeUnit.SECONDS))
            val parsed = assertNotNull(Ipv4Packet.parse(codec.decode(encoded, 6000)))
            return parsed.sourcePort
        }
        fun receive(port: Int) {
            vpn.input.add(ReceivedDatagram(codec.encode(reply(port), 6000), 1, 6000))
        }
        engine.start()
        try {
            engine.attach(server("a", 1, vpn, 1, 6000))
            val old = send()
            assertEquals(source, old)
            if (sameUid) {
                uid.set(-1)
                assertTrue(missing.await(2, TimeUnit.SECONDS))
                uid.set(41)
            } else uid.set(42)
            if (!silent) {
                val fresh = send()
                assertNotEquals(old, fresh)
                assertEquals(fresh, send()) // keep a live socket stable
                receive(fresh)
                assertContentEquals(reply(source), device.output.poll(2, TimeUnit.SECONDS))
            }
            receive(old)
            awaitStat(stats) { it.unknownFlow > 0 }
            assertTrue(device.output.isEmpty())
        } finally { engine.close() }
    }

    @Test fun lateVpnReplyChangedUid() = delayedVpnReply(false)
    @Test fun lateVpnReplyChangedUidV6() = delayedVpnReply(true)
    @Test fun lateVpnReplyReopenedSocket() = delayedVpnReply(false, sameUid = true)
    @Test fun lateVpnReplySilentOwner() = delayedVpnReply(false, silent = true)

    @Test fun thirdServerMakesProgressWhenTwoServersEachHoldHalfTheReplyQueue() {
        val device = Device()
        val blocked = CountDownLatch(2)
        val release = CountDownLatch(1)
        val stats = LinkedBlockingQueue<TunnelStats>()
        val resolver = ConnectionOwnerResolver { it.sourcePort - 1000 }
        val observer = ConnectionOwnerResolver {
            if (it.sourcePort in 1001..1002 && Thread.currentThread().name == "miga-owner") {
                blocked.countDown()
                release.await()
            }
            resolver.ownerUid(it)
        }
        val profiles = mapOf(1 to "a", 2 to "b", 3 to "c")
        val engine = MultiTunnelEngine(device, resolver, profiles, "c", { 1000L },
            { _, _, stat -> stats.add(stat) }, { _, _ -> }, udpObserver = observer)
        engine.start()
        try {
            val senders = profiles.mapValues { (ip, id) ->
                val transport = Transport()
                val endpoint = 6000 + ip
                engine.attach(server(id, ip.toLong(), transport, ip, endpoint))
                device.input.add(packet(1, 2, 1000 + ip, 443))
                val data = assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
                val wire = assertNotNull(Ipv4Packet.parse(codec.decode(data, endpoint))).sourcePort
                fun reply(marker: Int) {
                    val payload = packet(2, 1, 443, wire, payload = byteArrayOf(marker.toByte()))
                    val source = if (marker < 0) 9 else ip
                    transport.input.add(ReceivedDatagram(codec.encode(payload, endpoint), source, endpoint))
                }
                ::reply
            }
            for (ip in 1..2) {
                val send = senders.getValue(ip)
                repeat(64, send)
                send(-1) // Invalid endpoint acts as a FIFO barrier on this transport.
                awaitStat(stats) { it.unknownEndpoint == 1L }
                assertEquals(MultiTunnelEngine.ReplyCounters(ip * 64, 0, 0), engine.replyCounters)
            }
            assertTrue(blocked.await(2, TimeUnit.SECONDS))
            assertEquals(0L, engine.inputDrops.queue)
            repeat(3) { marker ->
                senders.getValue(3)(marker)
                assertContentEquals(packet(2, 1, 443, 1003, payload = byteArrayOf(marker.toByte())),
                    device.output.poll(2, TimeUnit.SECONDS), "C blocked while A and B hold the queue")
                assertEquals(MultiTunnelEngine.ReplyCounters(127, 1, 0), engine.replyCounters)
                assertEquals(1L, engine.inputDrops.queue)
            }
            release.countDown()
            val replies = List(127) {
                assertNotNull(Ipv4Packet.parse(assertNotNull(device.output.poll(2, TimeUnit.SECONDS))))
            }.groupBy { it.destinationPort }
            assertEquals(setOf(1001, 1002), replies.keys)
            assertEquals(listOf(63, 64), replies.values.map { it.size }.sorted())
            replies.values.forEach { packets ->
                assertEquals(packets.indices.toList(), packets.map { it.bytes.last().toInt() })
            }
            assertTrue(device.output.isEmpty())
            assertEquals(MultiTunnelEngine.ReplyCounters(0, 1, 0), engine.replyCounters)
            assertEquals(1L, engine.inputDrops.queue)
        } finally { release.countDown(); engine.close() }
    }

    @Test fun fullReplyBatchesDoNotStarveOtherServersBeforeOrAfterDetach() = fullReplyBatches(detach = true)
    @Test fun fullReplyBatchesRetainOrderAfterOneCountedEviction() = fullReplyBatches()
    @Test fun singleOwnerWorkerDrainsBothBatchesBeforeDeadline() = fullReplyBatches(single = true)
    @Test fun singleOwnerWorkerRejectsExpiredBatchesAndRecovers() = fullReplyBatches(single = true, delay = 1000)

    @Test fun handoffGoesBehindEarlierOutboundChecks() {
        val workers = OwnerWorkers(1)
        val release = CountDownLatch(1)
        val order = LinkedBlockingQueue<Int>()
        try {
            workers.execute {
                release.await()
                workers.handoff { order.add(2) }
            }
            workers.execute { order.add(1) }
            release.countDown()
            assertEquals(1, order.poll(2, TimeUnit.SECONDS))
            assertEquals(2, order.poll(2, TimeUnit.SECONDS))
        } finally {
            release.countDown()
            workers.shutdownNow()
        }
    }

    @Test fun fullOwnerQueueKeepsAllOutboundChecksAndThreeHandoffs() {
        val workers = OwnerWorkers(3)
        val entered = CountDownLatch(3)
        val release = CountDownLatch(1)
        val handed = CountDownLatch(3)
        val drain = CountDownLatch(1)
        val done = CountDownLatch(3)
        val outbound = CountDownLatch(128)
        try {
            repeat(3) {
                workers.execute {
                    entered.countDown()
                    release.await()
                    workers.handoff { done.countDown() }
                    handed.countDown()
                    drain.await()
                }
            }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            repeat(128) { workers.execute { outbound.countDown() } }
            assertTrue(runCatching { workers.execute {} }.exceptionOrNull() is
                java.util.concurrent.RejectedExecutionException)
            release.countDown()
            assertTrue(handed.await(2, TimeUnit.SECONDS))
            assertEquals(128L, outbound.count)
            drain.countDown()
            assertTrue(done.await(2, TimeUnit.SECONDS))
            assertTrue(outbound.await(2, TimeUnit.SECONDS))
        } finally {
            release.countDown()
            drain.countDown()
            workers.shutdownNow()
        }
    }

    @Test fun singletonRepliesDoNotBlockOtherProfiles() = fullReplyBatches(singles = true)

    @Test fun fullDnsChecksDoNotBlockOtherProfiles() = fullReplyBatches(dnsBurst = true)

    private fun fullReplyBatches(detach: Boolean = false, single: Boolean = false, delay: Long = 999, singles: Boolean = false, dnsBurst: Boolean = false) {
        val clock = AtomicLong(1000)
        val device = Device()
        val a = Transport()
        val b = Transport()
        val entered = CountDownLatch(if (single) 1 else 2)
        val release = CountDownLatch(1)
        val returned = CountDownLatch(if (single) 1 else 2)
        val stats = LinkedBlockingQueue<TunnelStats>()
        val direct = LinkedBlockingQueue<ByteArray>()
        val resolver = ConnectionOwnerResolver { when (it.sourcePort) {
            in 1001..1129 -> 11
            2001 -> 22
            else -> 33
        } }
        val observer = ConnectionOwnerResolver {
            if (it.sourcePort in 1001..1128 && Thread.currentThread().name == "miga-owner") {
                entered.countDown()
                release.await()
                returned.countDown()
            }
            resolver.ownerUid(it)
        }
        val profiles = if (single) mapOf(11 to "a") else mapOf(11 to "a", 22 to "b")
        val engine = MultiTunnelEngine(device, resolver, profiles, if (single) "a" else "b",
            { clock.get() }, { id, _, stat -> if (id == "a") stats.add(stat) }, { _, _ -> },
            allowDirect = !single, udpObserver = observer)
        fun open(port: Int, transport: Transport, endpoint: Int): Int {
            device.input.add(packet(1, 2, port, 443))
            val data = assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            return assertNotNull(Ipv4Packet.parse(codec.decode(data, endpoint))).sourcePort
        }
        fun reply(transport: Transport, ip: Int, endpoint: Int, wire: Int, marker: Int) {
            val data = packet(2, 1, 443, wire, payload = byteArrayOf(marker.toByte()))
            transport.input.add(ReceivedDatagram(codec.encode(data, endpoint), ip, endpoint))
        }
        fun control(marker: Int) {
            val probe = packet(1, 2, 3001, 443, payload = byteArrayOf(marker.toByte()))
            device.input.add(probe)
            assertContentEquals(probe, direct.poll(2, TimeUnit.SECONDS))
            reply(b, 2, 7000, open(2001, b, 7000), marker)
            val received = device.output.poll(2, TimeUnit.SECONDS)
            assertContentEquals(packet(2, 1, 443, 2001, payload = byteArrayOf(marker.toByte())),
                received, "B blocked at step $marker, drops=${engine.inputDrops.queue}")
            device.input.add(packet(0x0afe5302, 0x01010101, 2001, 53, payload = dns(marker, false)))
            val query = codec.decode(assertNotNull(b.output.poll(2, TimeUnit.SECONDS)), 7000)
            val id = DnsParser.parse(query.copyOfRange(28, query.size))!!.id
            val answer = packet(0x01010101, 0x0afe5302, 53, 2001, payload = dns(id, true, 0x09090909))
            b.input.add(ReceivedDatagram(codec.encode(answer, 7000), 2, 7000))
            val fresh = assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            assertEquals(marker, DnsParser.parse(fresh.copyOfRange(28, fresh.size))!!.id)
        }
        engine.start()
        try {
            engine.attach(server("a", 1, a, 1, 6000))
            if (!single) {
                engine.attach(server("b", 2, b, 2, 7000))
                engine.attachDirect(object : DirectPacketStack {
                    override fun send(packet: ByteArray) = direct.add(packet)
                    override fun close() = Unit
                }, 3)
            }
            if (dnsBurst) {
                device.input.add(packet(0x0afe5302, 0x01010101, 1001, 53, payload = dns(17, false)))
                val request = codec.decode(assertNotNull(a.output.poll(2, TimeUnit.SECONDS)), 6000)
                // Consume the auxiliary DNS request before reading B's first UDP flow.
                val helper = codec.decode(assertNotNull(b.output.poll(2, TimeUnit.SECONDS)), 7000)
                assertEquals(53, assertNotNull(Ipv4Packet.parse(helper)).destinationPort)
                val id = DnsParser.parse(request.copyOfRange(28, request.size))!!.id
                val answer = packet(0x01010101, 0x0afe5302, 53, 1001, payload = dns(id, true, 0x09090909))
                repeat(2) { burst ->
                    repeat(64) { a.input.add(ReceivedDatagram(codec.encode(answer, 6000), 1, 6000)) }
                    reply(a, 9, 6000, 1001, 0)
                    awaitStat(stats) { it.unknownEndpoint == burst + 1L }
                }
                assertTrue(entered.await(2, TimeUnit.SECONDS))
                assertEquals(128, engine.replyCounters.pending)
                control(1)
                clock.addAndGet(250)
                control(2)
                assertEquals(MultiTunnelEngine.ReplyCounters(127, 1, 0), engine.replyCounters)
                engine.detach("a", 1)
                assertEquals(MultiTunnelEngine.ReplyCounters(0, 1, 127), engine.replyCounters)
                return
            }
            if (singles) {
                val wires = (1001..1128).map { open(it, a, 6000) }
                wires.chunked(64).forEachIndexed { index, group ->
                    group.forEach { reply(a, 1, 6000, it, 1) }
                    reply(a, 9, 6000, group.first(), 0)
                    awaitStat(stats) { it.unknownEndpoint == index + 1L }
                }
                assertTrue(entered.await(2, TimeUnit.SECONDS))
                assertEquals(128, engine.replyCounters.pending)
                control(1)
                assertEquals(MultiTunnelEngine.ReplyCounters(127, 1, 0), engine.replyCounters)
                engine.detach("a", 1)
                control(2)
                // Reuse the profile while the old generation is still blocked.
                val replacement = Transport()
                engine.attach(server("a", 4, replacement, 1, 6000))
                reply(replacement, 1, 6000, open(1129, replacement, 6000), 3)
                assertContentEquals(packet(2, 1, 443, 1129, payload = byteArrayOf(3)),
                    device.output.poll(2, TimeUnit.SECONDS))
                assertEquals(MultiTunnelEngine.ReplyCounters(0, 1, 127), engine.replyCounters)
                return
            }
            val ports = listOf(open(1001, a, 6000), open(1002, a, 6000))
            ports.forEachIndexed { index, wire ->
                repeat(65) { reply(a, 1, 6000, wire, it) }
                // Invalid endpoint acts as a FIFO barrier without taking a reply slot.
                reply(a, 9, 6000, wire, 0)
                awaitStat(stats) { it.unknownEndpoint == index + 1L }
                assertEquals(index + 1L, engine.inputDrops.queue)
                assertEquals((index + 1) * 64, engine.replyCounters.pending)
            }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            // Two per-flow refusals. Only competition for the 129th slot displaces a tail.
            if (!single) control(1)
            val drops = if (single) 2L else 3L
            assertEquals(drops, engine.inputDrops.queue)
            assertEquals(if (single) 0L else 1L, engine.replyCounters.evicted)
            if (detach) {
                engine.detach("a", 1)
                assertEquals(MultiTunnelEngine.ReplyCounters(0, 1, 127), engine.replyCounters)
                control(2)
            }
            clock.addAndGet(delay)
            release.countDown()
            assertTrue(returned.await(2, TimeUnit.SECONDS))
            if (!detach && delay < 1000) {
                val replies = List(if (single) 128 else 127) {
                    assertNotNull(Ipv4Packet.parse(assertNotNull(device.output.poll(2, TimeUnit.SECONDS))))
                }
                val groups = replies.groupBy { it.destinationPort }
                assertEquals(setOf(1001, 1002), groups.keys)
                assertEquals(if (single) listOf(64, 64) else listOf(63, 64), groups.values.map { it.size }.sorted())
                groups.values.forEach { packets ->
                    assertEquals(packets.indices.toList(), packets.map { it.bytes.last().toInt() })
                }
            } else if (!detach) awaitStat(stats) { it.unknownFlow == 128L }
            if (single) {
                reply(a, 1, 6000, open(1001, a, 6000), 99)
                assertContentEquals(packet(2, 1, 443, 1001, payload = byteArrayOf(99)),
                    device.output.poll(2, TimeUnit.SECONDS))
            } else control(3)
            assertTrue(device.output.isEmpty())
            assertEquals(drops, engine.inputDrops.queue)
            assertEquals(MultiTunnelEngine.ReplyCounters(0, if (single) 0 else 1, if (detach) 127 else 0),
                engine.replyCounters)
        } finally { release.countDown(); engine.close() }
    }


    @Test fun lateVpnReplyCannotSurviveAnInFlightOwnerCheck() {
        val device = Device()
        val vpn = Transport()
        val uid = AtomicInteger(41)
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val stats = LinkedBlockingQueue<TunnelStats>()
        val observer = ConnectionOwnerResolver {
            val captured = uid.get()
            if (captured == 41) {
                entered.countDown()
                release.await()
            }
            captured
        }
        val engine = MultiTunnelEngine(device, { uid.get() }, mapOf(41 to "a", 42 to "a"), "a",
            { 1000L }, { _, _, s -> stats.add(s) }, { _, _ -> }, allowDirect = true, udpObserver = observer)
        fun send(): Int {
            device.input.add(packet(1, 2, 32403, 443))
            val bytes = assertNotNull(vpn.output.poll(2, TimeUnit.SECONDS))
            return assertNotNull(Ipv4Packet.parse(codec.decode(bytes, 6000))).sourcePort
        }
        fun reply(port: Int, marker: Int) {
            val bytes = packet(2, 1, 443, port, payload = byteArrayOf(marker.toByte()))
            vpn.input.add(ReceivedDatagram(codec.encode(bytes, 6000), 1, 6000))
        }
        engine.start()
        try {
            engine.attach(server("a", 1, vpn, 1, 6000))
            reply(send(), 1)
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            uid.set(42)
            val fresh = send()
            assertNotEquals(32403, fresh)
            release.countDown()
            awaitStat(stats) { it.unknownFlow > 0 }
            reply(fresh, 2)
            val actual = assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            assertContentEquals(packet(2, 1, 443, 32403, payload = byteArrayOf(2)), actual)
            assertTrue(device.output.isEmpty())
        } finally { release.countDown(); engine.close() }
    }

    @Test fun newSynRechecksUid() = checkOwnerChange(6)
    @Test fun udpRechecksUid() = checkOwnerChange(17)
    @Test fun temporaryUnknownRetriesPromptly() = checkOwnerChange(17, -1)

    @Test fun firstIpv6ConnectionsUseOnlyTheChosenServerWhileIpv4RemainsAvailable() {
        for (full in listOf(false, true)) for (supportsIpv6 in listOf(false, true)) {
            val device = Device()
            val vpn = Transport()
            val direct = LinkedBlockingQueue<ByteArray>()
            val stats = LinkedBlockingQueue<TunnelStats>()
            val selected = if (full) emptyMap() else mapOf(42 to "chosen")
            val engine = MultiTunnelEngine(device, { 42 }, selected, "chosen", { 1000L },
                { _, _, value -> stats.add(value) }, { _, _ -> }, allowDirect = true,
                fullProfileId = "chosen".takeIf { full })
            val negotiatedCodec = object : SessionCodec by codec {
                override val ipv6Ready = supportsIpv6
                override fun encode(packet: ByteArray, port: Int): ByteArray {
                    check(ipv6Ready || Ipv4Packet.u8(packet, 0) ushr 4 != 6) { "IPv6 reached an unconfirmed codec" }
                    return codec.encode(packet, port)
                }
            }
            engine.use {
                engine.start()
                engine.attachDirect(object : DirectPacketStack {
                    override fun send(packet: ByteArray) = direct.add(packet)
                    override fun close() = Unit
                }, 1)
                val firstIpv6 = listOf(packet6(1, 17, 35000), packet6(1, 6, 35001).also {
                    it[53] = 0x02
                    Checksum.writeTransport(it, 40, 6)
                })
                for (request in firstIpv6) device.input.add(request)
                val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
                while (engine.directCounters.serverUnavailable < firstIpv6.size && System.nanoTime() < deadline)
                    Thread.yield()
                assertEquals(firstIpv6.size.toLong(), engine.directCounters.serverUnavailable)
                assertTrue(direct.isEmpty())

                engine.attach(ServerTransport("chosen", 1, vpn, negotiatedCodec, 7))
                for (request in firstIpv6) device.input.add(request)
                val v4 = packet(0x0afe5302, 0x08080808, 35002, 443)
                device.input.add(v4)
                val count = if (supportsIpv6) firstIpv6.size + 1 else 1
                val forwarded = List(count) {
                    codec.decode(assertNotNull(vpn.output.poll(2, TimeUnit.SECONDS)), codec.port)
                }.map { assertNotNull(Ipv4Packet.parse(it)) }
                assertTrue(forwarded.any { !it.ipv6 })
                assertEquals(if (supportsIpv6) setOf(6, 17) else emptySet(),
                    forwarded.filter { it.ipv6 }.map { it.protocol }.toSet())
                if (!supportsIpv6) awaitStat(stats) { it.encodeDrops == firstIpv6.size.toLong() }
                assertTrue(direct.isEmpty() && vpn.output.isEmpty())
            }
        }
    }

    @Test fun aaaaDomainRouteKeepsFirstQuicPacketOutOfDirectOnIpv4OnlyServer() {
        val device = Device()
        val vpn = Transport()
        val direct = LinkedBlockingQueue<ByteArray>()
        val stats = LinkedBlockingQueue<TunnelStats>()
        val serverIp = 0x08080808
        val ipv4Only = object : SessionCodec by codec {
            override val ipv6Ready = false
        }
        val engine = MultiTunnelEngine(device, { 42 }, emptyMap(), "chosen", { 1000L },
            { _, _, value -> stats.add(value) }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "chosen", "www.example.com"))))
        fun question(id: Int, response: Boolean) = dnsSet(id, response, emptyList()).also {
            it[it.size - 3] = 28
            if (response) it[7] = 1
        }
        engine.use {
            engine.start()
            engine.attach(ServerTransport("chosen", 1, vpn, ipv4Only, serverIp))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet)
                override fun close() = Unit
            }, 1)
            device.input.add(packet(0x0afe5302, 0x01010101, 53000, 53, payload = question(7, false)))
            val request = codec.decode(assertNotNull(vpn.output.poll(2, TimeUnit.SECONDS)), codec.port)
            val wireId = requireNotNull(DnsParser.parse(request.copyOfRange(28, request.size))).id
            val quic = packet6(1, 17, 35000)
            val rdata = quic.copyOfRange(24, 40)
            val answer = question(wireId, true) +
                byteArrayOf(0xc0.toByte(), 12, 0, 28, 0, 1, 0, 0, 0, 60, 0, 16) + rdata
            val reply = packet(0x01010101, 0x0afe5302, 53, 53000, payload = answer)
            vpn.input.add(ReceivedDatagram(codec.encode(reply, codec.port), serverIp, codec.port))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            device.input.add(quic)
            awaitStat(stats) { it.encodeDrops == 1L }
            assertTrue(vpn.output.isEmpty() && direct.isEmpty())
        }
    }

    @Test fun fullModeKeepsIpv4AndIpv6RepliesOnTheirFlows() {
        val device = Device()
        val chosen = Transport()
        val engine = MultiTunnelEngine(device, { error("Full mode does not use UID routes") },
            emptyMap(), "", { 1000L }, { _, _, _ -> }, { _, _ -> },
            fullProfileId = "chosen")
        engine.start()
        try {
            engine.attach(server("chosen", 1, chosen, 7, codec.port))
            for (protocol in listOf(6, 17)) {
                val v6 = packet6(1, protocol, 35000)
                val v4 = packet(0x0afe5302, 0x08080808, 35000, 443, protocol)
                device.input.add(v6)
                device.input.add(v4)
                fun next() = codec.decode(chosen.output.poll(2, TimeUnit.SECONDS) ?: error("No request"), codec.port)
                assertTrue(v6.contentEquals(next()))
                assertTrue(v4.contentEquals(next()))
                val reply6 = packet6(1, protocol, 35000, reply = true)
                val reply4 = packet(0x08080808, 0x0afe5302, 443, 35000, protocol)
                for (reply in listOf(reply6, reply4))
                    chosen.input.add(ReceivedDatagram(codec.encode(reply, codec.port), 7, codec.port))
                assertTrue(reply6.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
                assertTrue(reply4.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
            }
        } finally { engine.close() }
    }

    private fun echo(v6: Boolean): ByteArray {
        val header = if (v6) 40 else 20
        val bytes = ByteArray(header + 13)
        if (v6) {
            bytes[0] = 0x60
            bytes[5] = 13
            bytes[6] = 58
            bytes[7] = 32
            java.net.InetAddress.getByName("fd53:4d49:4741:1::2").address.copyInto(bytes, 8)
            java.net.InetAddress.getByName("2001:db8::1").address.copyInto(bytes, 24)
            bytes[40] = 128.toByte()
        } else {
            bytes[0] = 0x45
            bytes[2] = 0
            bytes[3] = bytes.size.toByte()
            bytes[8] = 32
            bytes[9] = 1
            byteArrayOf(10, -2, 83, 2, 8, 8, 4, 4).copyInto(bytes, 12)
            bytes[20] = 8
            Checksum.writeIpv4(bytes, 20)
        }
        Ipv4Packet.put16(bytes, header + 4, 1234)
        Ipv4Packet.put16(bytes, header + 6, 7)
        bytes[bytes.lastIndex] = 42
        Ipv4Packet.put16(bytes, header + 2, Checksum.echo(bytes, header, v6))
        return bytes
    }

    @Test fun echoRequiresAnUnambiguousDirectRoute() {
        for (mode in listOf("direct", "full", "assigned")) {
            val device = Device()
            val transport = Transport()
            val lookups = AtomicInteger()
            val engine = MultiTunnelEngine(device, { lookups.incrementAndGet(); 123 }, if (mode == "assigned") mapOf(123 to "server") else emptyMap(),
                "server", { 0L }, { _, _, _ -> }, { _, _ -> }, allowDirect = true,
                fullProfileId = "server".takeIf { mode == "full" },
                exchangeEcho = { request ->
                    request.message.copyOf().also {
                        it[0] = if (request.ipv6) 129.toByte() else 0
                        Ipv4Packet.put16(it, 4, 777)
                    }
                })
            engine.use {
                engine.start()
                engine.attach(server("server", 1, transport, 1, 6000))
                for (v6 in listOf(false, true)) {
                    val original = echo(v6)
                    device.input.add(original)
                    if (mode != "direct") {
                        assertTrue(device.output.poll(200, TimeUnit.MILLISECONDS) == null)
                        assertTrue(engine.directCounters.sent == 0L)
                        continue
                    }
                    val reply = requireNotNull(device.output.poll(2, TimeUnit.SECONDS))
                    val header = if (v6) 40 else 20
                    val source = if (v6) 8 else 12
                    val target = if (v6) 24 else 16
                    assertTrue(IpAddress.read(reply, source, v6) == IpAddress.read(original, target, v6))
                    assertTrue(IpAddress.read(reply, target, v6) == IpAddress.read(original, source, v6))
                    assertTrue(Ipv4Packet.u8(reply, header) == (if (v6) 129 else 0))
                    assertTrue(Ipv4Packet.u16(reply, header + 4) == 1234)
                    assertTrue(Ipv4Packet.u16(reply, header + 6) == 7 && reply.last().toInt() == 42)
                    assertTrue(Checksum.echo(reply, header, v6) == 0)
                    assertTrue(v6 || Checksum.valid(reply, 0, 20))
                }
                assertTrue(lookups.get() == 0 && transport.output.isEmpty())
            }
        }
    }

    @Test fun unsupportedProtocolSkipsRulesAndStopCancelsEcho() {
        val device = Device()
        val started = CountDownLatch(1)
        val stopped = CountDownLatch(1)
        val engine = MultiTunnelEngine(device, { error("Unexpected UID lookup") }, emptyMap(), "",
            { 0L }, { _, _, _ -> }, { _, _ -> }, allowDirect = true, exchangeEcho = {
                started.countDown()
                try { CountDownLatch(1).await(5, TimeUnit.SECONDS) } finally { stopped.countDown() }
                null
            })
        engine.use {
            engine.start()
            val generic = echo(false)
            generic[9] = 47
            Checksum.writeIpv4(generic, 20)
            device.input.add(generic)
            device.input.add(echo(false))
            assertTrue(started.await(2, TimeUnit.SECONDS))
            assertTrue(engine.directCounters.unavailable == 1L)
            assertTrue(engine.inputDrops.malformed == 0L)
        }
        assertTrue(stopped.count == 0L && device.output.isEmpty())
    }

    @Test fun echoRejectsInvalidPacketsAndUnrelatedReplies() {
        for (v6 in listOf(false, true)) {
            val packet = echo(v6)
            val request = requireNotNull(DirectEcho.parse(packet))
            val reply = request.message.copyOf()
            assertTrue(request.restore(reply) == null)
            reply[0] = if (v6) 129.toByte() else 0
            reply[7] = 9
            assertTrue(request.restore(reply) == null)
            reply[7] = 7
            reply[8] = 1
            assertTrue(request.restore(reply) == null)
            packet[packet.lastIndex] = 0
            assertTrue(DirectEcho.parse(packet) == null)
            assertTrue(DirectEcho.parse(packet.copyOf(25)) == null)
        }
        val fragmented = echo(false)
        fragmented[6] = 32
        Checksum.writeIpv4(fragmented, 20)
        assertTrue(DirectEcho.parse(fragmented) == null)
    }

    @Test fun dualStackTcpUdpRespectAssignmentsIntervalsAndDirect() {
        val device = Device()
        val app = Transport()
        val rule = Transport()
        val direct = LinkedBlockingQueue<ByteArray>()
        val rules = StaticIpv4RuleSet(listOf(
            StaticIpv4Rule("ipv4", "rule", Ipv4Interval.parse("8.8.8.4/30")),
            StaticIpv4Rule("cidr", "rule", Ipv4Interval.parse("2001:db8::7/126")),
            StaticIpv4Rule("range", "rule", Ipv4Interval.parse("2001:db8::a-2001:db8::f"))))
        val engine = MultiTunnelEngine(device, { if (it.sourcePort == 4500) 42 else 41 },
            mapOf(42 to "app"), "app", { 1000 }, { _, _, _ -> }, { _, _ -> }, rules = rules, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("app", 1, app, 7, 6000))
            engine.attach(server("rule", 1, rule, 8, 6001))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet)
                override fun close() {}
            }, 2)
            for (protocol in listOf(6, 17)) {
                for (last in listOf(3, 4, 7, 8, 9, 10, 15, 16)) {
                    val request = packet6(last, protocol, 4400)
                    device.input.add(request)
                    if (last in 4..7 || last in 10..15) {
                        val sent = rule.output.poll(2, TimeUnit.SECONDS) ?: error("missing range match")
                        assertTrue(request.contentEquals(codec.decode(sent, 6001)))
                    } else assertTrue(request.contentEquals(direct.poll(2, TimeUnit.SECONDS)))
                }
                val request = packet6(4, protocol, 4500)
                device.input.add(request)
                assertTrue(request.contentEquals(codec.decode(app.output.poll(2, TimeUnit.SECONDS), 6000)))
                val reply = packet6(4, protocol, 4500, true)
                app.input.add(ReceivedDatagram(codec.encode(reply, 6000), 7, 6000))
                assertTrue(reply.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
                val local = 0x0afe5302
                val remote = 0x08080804
                val payload = byteArrayOf(1, 2, 3)
                val viaRule = packet(local, remote, 4400, 443, protocol, payload)
                device.input.add(viaRule)
                assertTrue(viaRule.contentEquals(codec.decode(rule.output.poll(2, TimeUnit.SECONDS), 6001)))
                val bypass = packet(local, remote + 4, 4400, 443, protocol, payload)
                device.input.add(bypass)
                assertTrue(bypass.contentEquals(direct.poll(2, TimeUnit.SECONDS)))
                val viaApp = packet(local, remote, 4500, 443, protocol, payload)
                device.input.add(viaApp)
                assertTrue(viaApp.contentEquals(codec.decode(app.output.poll(2, TimeUnit.SECONDS), 6000)))
                val reply4 = packet(remote, local, 443, 4500, protocol, payload)
                app.input.add(ReceivedDatagram(codec.encode(reply4, 6000), 7, 6000))
                assertTrue(reply4.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
                app.input.add(ReceivedDatagram(codec.encode(reply, 6000), 7, 6000))
                assertTrue(reply.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
                assertTrue(Ipv4Packet.parse(reply.copyOf(reply.size - 1)) == null)
                reply[8] = 0
                assertTrue(Ipv4Packet.parse(reply) == null)
            }
            val invalid = packet6(4, 17, 4500)
            Ipv4Packet.put16(invalid, 46, 0)
            assertTrue(Ipv4Packet.parse(invalid) == null)
        } finally { engine.close() }
    }

    @Test fun fullModePinsDnsAndDataToOneServerWithoutOwnerOrFallback() {
        val device = Device()
        val chosen = Transport()
        val other = Transport()
        val engine = MultiTunnelEngine(device, { error("Full mode must skip the UID lookup") },
            emptyMap(), "", { 1000L }, { _, _, _ -> }, { _, _ -> }, fullProfileId = "chosen")
        val local = 0x0afe5302
        val resolver = 0x01010101
        engine.start()
        try {
            engine.attach(server("chosen", 1, chosen, 7, 6000))
            engine.attach(server("other", 1, other, 8, 6001))
            device.input.add(packet(local, 0x0a000001, 35001, 443))
            for ((protocol, port) in listOf(17 to 53, 6 to 53, 17 to 443, 6 to 443)) {
                val destination = if (port == 53) resolver else 0x08080808
                val request = packet(local, destination, 35000, port, protocol)
                device.input.add(request)
                val sent = chosen.output.poll(2, TimeUnit.SECONDS) ?: error("Missing request")
                assertTrue(request.contentEquals(codec.decode(sent, codec.port)))
                val reply = packet(destination, local, port, 35000, protocol)
                chosen.input.add(ReceivedDatagram(codec.encode(reply, codec.port), 7, 6000))
                assertTrue(reply.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
            }
            engine.detach("chosen", 1)
            device.input.add(packet(local, resolver, 35000, 53))
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.directCounters.serverUnavailable == 0L) {
                check(System.nanoTime() < deadline)
                Thread.yield()
            }
            assertTrue(other.output.isEmpty())
        } finally { engine.close() }
    }

    @Test fun invalidInputAndEncodingFailureKeepDistinctCounts() {
        val device = Device()
        val stats = LinkedBlockingQueue<TunnelStats>()
        val engine = MultiTunnelEngine(device, { error("Unexpected UID lookup") }, emptyMap(), "", { 1000L },
            { _, _, value -> stats.add(value) }, { _, _ -> }, fullProfileId = "server")
        val rejecting = object : SessionCodec by codec {
            override fun encode(packet: ByteArray, port: Int): ByteArray? = null
        }
        engine.start()
        try {
            engine.attach(ServerTransport("server", 1, Transport(), rejecting, 7))
            device.input.add(byteArrayOf(0))
            device.input.add(ByteArray(TunnelPacketLimits.MAX_INNER_PACKET + 1))
            device.input.add(packet(0x0afe5302, 0x08080808, 35000, 443))
            awaitStat(stats) { it.encodeDrops == 1L }
            assertTrue(engine.inputDrops == InputDrops(malformed = 1, oversized = 1))
        } finally { engine.close() }
    }

    @Test fun isolatedPacketIsMeasuredInBothDirectionsAtTheStrictThreshold() {
        val device = Device()
        val transport = Transport()
        val stats = LinkedBlockingQueue<TunnelStats>()
        val clock = AtomicLong()
        val engine = MultiTunnelEngine(device, { error("Unexpected UID lookup") }, emptyMap(), "", { 1_000L },
            { _, _, value -> stats.add(value) }, { _, _ -> }, fullProfileId = "server", packetClockNanos = clock::get)
        val local = 0x0afe5302
        val remote = 0x08080808
        engine.start()
        try {
            engine.attach(server("server", 1, transport, 7, 6000))
            device.input.add(packet(local, remote, 35000, 443))
            assertTrue(transport.output.poll(2, TimeUnit.SECONDS) != null)
            awaitStat(stats) { it.outboundDelay == PacketDelayStats(samples = 1) }

            clock.set(50_000_000)
            val reply = packet(remote, local, 443, 35000)
            transport.input.add(ReceivedDatagram(codec.encode(reply, codec.port), 7, 6000, receivedAtNanos = 0))
            assertTrue(reply.contentEquals(device.output.poll(2, TimeUnit.SECONDS)))
            awaitStat(stats) { it.inboundDelay == PacketDelayStats(samples = 1, maxNanos = 50_000_000) }
        } finally { engine.close() }
    }

    @Test fun queuedBurstRetainsCaptureTimeInBothDirections() {
        val tunReads = LinkedBlockingQueue<Unit>()
        val udpReads = LinkedBlockingQueue<Unit>()
        val device = Device { tunReads.add(Unit) }
        val transport = Transport { udpReads.add(Unit) }
        val gate = CountDownLatch(1)
        transport.sendGate = gate
        val stats = LinkedBlockingQueue<TunnelStats>()
        val clock = AtomicLong()
        val engine = MultiTunnelEngine(device, { error("Unexpected UID lookup") }, emptyMap(), "", { 1_000L },
            { _, _, value -> stats.add(value) }, { _, _ -> }, fullProfileId = "server", packetClockNanos = clock::get)
        val local = 0x0afe5302
        val remote = 0x08080808
        val burst = 16
        engine.start()
        try {
            engine.attach(server("server", 1, transport, 7, 6000))
            device.input.add(packet(local, remote, 35000, 443))
            assertTrue(transport.blockedSendEntered.poll(2, TimeUnit.SECONDS) != null)
            repeat(burst) {
                device.input.add(packet(local, remote, 35000, 443))
                transport.input.add(ReceivedDatagram(codec.encode(packet(remote, local, 443, 35000), codec.port), 7, 6000))
            }
            repeat(burst + 2) { assertTrue(tunReads.poll(2, TimeUnit.SECONDS) != null) }
            repeat(burst + 1) { assertTrue(udpReads.poll(2, TimeUnit.SECONDS) != null) }
            clock.set(65_000_000)
            gate.countDown()

            awaitStat(stats) {
                it.outboundDelay == PacketDelayStats(samples = 17, maxNanos = 65_000_000, over50Millis = 16) &&
                    it.inboundDelay == PacketDelayStats(samples = 16, maxNanos = 65_000_000, over50Millis = 16) &&
                    it.encodeDrops == 0L
            }
            assertTrue(transport.output.size == burst + 1 && device.output.size == burst)
        } finally {
            gate.countDown()
            engine.close()
        }
    }

    @Test fun fullRoutesPreserveSystemLan() {
        val routes = PublicRoutes.publicCidrs()
        for (local in listOf(0x0a000001, 0xa9fe0001.toInt(), 0xc0a80101.toInt()))
            assertTrue(routes.none { PublicRoutes.contains(it, local) })
        assertTrue(routes.any { PublicRoutes.contains(it, 0x08080808) })
    }

    private fun awaitStat(queue: LinkedBlockingQueue<TunnelStats>, predicate: (TunnelStats) -> Boolean) {
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
        while (true) {
            val remaining = deadline - System.nanoTime()
            check(remaining > 0) { "Timed out waiting for statistics" }
            val value = queue.poll(remaining, TimeUnit.NANOSECONDS) ?: error("Timed out waiting for statistics")
            if (predicate(value)) return
        }
    }

    private fun awaitDnsStale(engine: MultiTunnelEngine, previous: Long) {
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
        while (engine.dnsCounters.stale <= previous) {
            check(System.nanoTime() < deadline) { "Timed out waiting for duplicate DNS answer" }
            Thread.yield()
        }
    }

    private fun dns(id: Int, response: Boolean, ip: Int = 0): ByteArray =
        dnsSet(id, response, if (response) listOf(ip) else emptyList())

    private fun dnsSet(id: Int, response: Boolean, ips: List<Int>,
                       domain: String = "www.example.com"): ByteArray {
        val out = java.io.ByteArrayOutputStream()
        fun word(value: Int) { out.write(value ushr 8); out.write(value) }
        word(id); word(if (response) 0x8000 else 0); word(1); word(if (response) ips.size else 0)
        word(0); word(0)
        for (part in domain.split('.')) { out.write(part.length); out.write(part.toByteArray()) }
        out.write(0); word(1); word(1)
        ips.forEach { ip ->
            word(0xc00c); word(1); word(1); word(0); word(60); word(4)
            for (shift in 24 downTo 0 step 8) out.write(ip ushr shift)
        }
        return out.toByteArray()
    }

    private fun framed(bytes: ByteArray) = byteArrayOf((bytes.size ushr 8).toByte(), bytes.size.toByte()) + bytes

    private fun tcpPacket(src: Int, dst: Int, srcPort: Int, dstPort: Int,
                          sequence: Long, flags: Int = 0x10,
                          payload: ByteArray = byteArrayOf()): ByteArray {
        val bytes = packet(src, dst, srcPort, dstPort, 6, payload)
        Ipv4Packet.put16(bytes, 24, (sequence ushr 16).toInt())
        Ipv4Packet.put16(bytes, 26, sequence.toInt())
        bytes[33] = flags.toByte()
        Checksum.writeTransport(bytes, 20, 6)
        return bytes
    }

    @Test fun resetOrTimedOutDnsFlowLeavesIndependentDnsAndDirectUsable() {
        for (reset in listOf(true, false)) {
            val now = AtomicLong(1000)
            val device = Device(); val primary = Transport(); val secondary = Transport()
            val directPackets = LinkedBlockingQueue<ByteArray>()
            val direct = object : DirectPacketStack {
                override fun send(packet: ByteArray): Boolean = directPackets.add(packet)
                override fun close() = Unit
            }
            val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { now.get() },
                { _, _, _ -> }, { _, _ -> }, allowDirect = true,
                domainRules = DomainRuleSet(listOf(DomainRule("rule", "secondary", "www.example.com"))))
            engine.start()
            try {
                engine.attach(server("primary", 1, primary, 0x04040404, 6000))
                engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
                engine.attachDirect(direct, 3)
                val unrelated = framed(dnsSet(9, false, emptyList(), "unrelated.example.net"))
                device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53, 100, payload = unrelated))
                assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
                if (reset) {
                    primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                        53, 12345, 200, flags = 0x14), 6000), 0x04040404, 6000))
                    assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
                } else now.set(31_001)
                val directPacket = packet(0x0afe5302, 0x04040404, 34567, 443)
                device.input.add(directPacket)
                assertContentEquals(directPacket, directPackets.poll(2, TimeUnit.SECONDS))
                device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12346, 53, 100,
                    payload = framed(dns(10, false))))
                assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
                primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                    53, 12346, 200, payload = framed(dns(10, true, 0x08080808))), 6000),
                    0x04040404, 6000))
                assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            } finally { engine.close() }
        }
    }

    @Test fun dnsHalfCloseKeepsPendingResponse() {
        val device = Device(); val primary = Transport()
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "secondary", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            val query = framed(dns(7, false))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53, 100, payload = query))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53,
                100L + query.size, flags = 0x11))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12345, 200, payload = framed(dns(7, true, 0x08080808))), 6000),
                0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
        } finally { engine.close() }
    }

    @Test fun primaryFinAfterAnswerKeepsAuxiliaryResolutionAndRoute() {
        val device = Device(); val primary = Transport(); val secondary = Transport()
        val queries = LinkedBlockingQueue<DnsRouting.TcpQuery>()
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "secondary", "www.example.com"))),
            auxiliaryDnsTcp = { queries.add(it) })
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
            val query = framed(dns(7, false))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53, 100, payload = query))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            val auxiliary = assertNotNull(queries.poll(2, TimeUnit.SECONDS))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53,
                100L + query.size, flags = 0x11))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12345, 200, flags = 0x11, payload = framed(dns(7, true, 0x08080808))),
                6000), 0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            assertTrue(engine.auxiliaryDnsAnswer(auxiliary, dns(7, true, 0x09090909)))
            device.input.add(packet(0x0afe5302, 0x08080808, 34567, 443, 6))
            val selected = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x09090909, FlowKey.from(Ipv4Packet.parse(selected)!!).destinationIp)
        } finally { engine.close() }
    }

    @Test fun lateRejectedTcpAnswerPreservesNewerRouteInEngine() {
        val device = Device(); val primary = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean = directPackets.add(packet)
            override fun close() = Unit
        }
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "primary", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attachDirect(direct, 3)
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53, 100,
                payload = framed(dns(1, false))))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12345, 200, flags = 0x14), 6000), 0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12346, 53, 100,
                payload = framed(dns(2, false))))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12346, 200, payload = framed(dns(2, true, 0x08080808))), 6000),
                0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            val stale = engine.dnsCounters.stale
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12345, 200, payload = framed(dns(1, true, 0x08080808))), 6000),
                0x04040404, 6000))
            awaitDnsStale(engine, stale)
            device.input.add(packet(0x0afe5302, 0x08080808, 34567, 443, 6))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            assertNull(directPackets.poll(200, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun halfSequenceSpaceSegmentDoesNotStopOtherDnsFlow() {
        val device = Device(); val primary = Transport()
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "secondary", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53, 0,
                payload = byteArrayOf(0)))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12345, 53,
                0x8000_0001L, payload = ByteArray(12)))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12346, 53, 100,
                payload = framed(dns(10, false))))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12346, 200, payload = framed(dns(10, true, 0x08080808))), 6000),
                0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
        } finally { engine.close() }
    }

    @Test fun tcpQuestionOverflowDropsUndecodableAnswerAndCannotUseDirect() {
        val device = Device(); val primary = Transport(); val secondary = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean = directPackets.add(packet)
            override fun close() = Unit
        }
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "secondary", "www.example.com"))))
        fun framed(bytes: ByteArray) = byteArrayOf((bytes.size ushr 8).toByte(), bytes.size.toByte()) + bytes
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
            engine.attachDirect(direct, 3)
            var sequence = 100
            repeat(33) { id ->
                val frame = framed(dns(id, false))
                val query = packet(0x0afe5302, 0x01010101, 12345, 53, 6, frame)
                Ipv4Packet.put16(query, 24, sequence ushr 16)
                Ipv4Packet.put16(query, 26, sequence)
                Checksum.writeTransport(query, 20, 6)
                device.input.add(query)
                if (id < 32) assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
                sequence += frame.size
            }
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.dnsCounters.limits == 0L) check(System.nanoTime() < deadline)
            val answer = packet(0x01010101, 0x0afe5302, 53, 12345, 6,
                framed(dns(0, true, 0x08080808)))
            Ipv4Packet.put16(answer, 26, 200)
            Checksum.writeTransport(answer, 20, 6)
            primary.input.add(ReceivedDatagram(codec.encode(answer, 6000), 0x04040404, 6000))
            assertNull(device.output.poll(200, TimeUnit.MILLISECONDS))
            device.input.add(packet(0x0afe5302, 0x08080808, 34567, 443, 6))
            assertNull(directPackets.poll(200, TimeUnit.MILLISECONDS))
            val unrelated = packet(0x0afe5302, 0x04040404, 34568, 443)
            device.input.add(unrelated)
            assertContentEquals(unrelated, directPackets.poll(2, TimeUnit.SECONDS))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 12346, 53, 100,
                payload = framed(dns(40, false))))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(tcpPacket(0x01010101, 0x0afe5302,
                53, 12346, 200, payload = framed(dns(40, true, 0x07070707))), 6000),
                0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
        } finally { engine.close() }
    }

    @Test fun auxiliaryTcpUsesSelectedTunnelAndDoesNotReplacePrimaryAnswer() {
        val device = Device(); val primary = Transport(); val secondary = Transport()
        val queries = LinkedBlockingQueue<DnsRouting.TcpQuery>()
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 11 else 22 }, mapOf(11 to "primary"), "primary", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("domain", "secondary", "www.example.com"))),
            auxiliaryDnsTcp = { queries.add(it) })
        fun framed(bytes: ByteArray) = byteArrayOf((bytes.size ushr 8).toByte(), bytes.size.toByte()) + bytes
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, 6,
                framed(dns(33, false))))
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            val query = assertNotNull(queries.poll(2, TimeUnit.SECONDS))
            assertEquals("secondary", query.profileId)
            assertTrue(engine.registerAuxiliaryDnsPort(23456, "secondary", 2))
            assertFalse(engine.auxiliaryDnsPortObserved(23456, "secondary", 2))
            val syn = packet(0x0afe5302, 0x01010101, 23456, 53, 6)
            syn[33] = 2
            Checksum.writeTransport(syn, 20, 6)
            device.input.add(syn)
            val auxiliarySyn = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(23456, FlowKey.from(Ipv4Packet.parse(auxiliarySyn)!!).sourcePort)
            val observedDeadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (!engine.auxiliaryDnsPortObserved(23456, "secondary", 2) && System.nanoTime() < observedDeadline)
                Thread.sleep(10)
            assertTrue(engine.auxiliaryDnsPortObserved(23456, "secondary", 2))
            device.input.add(tcpPacket(0x0afe5302, 0x01010101, 23456, 53, 1,
                payload = framed(query.message)))
            assertNotNull(secondary.output.poll(2, TimeUnit.SECONDS))
            assertNull(queries.poll(100, TimeUnit.MILLISECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, 6, framed(dns(33, true, 0x08080808))), 6000), 0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            assertTrue(engine.auxiliaryDnsAnswer(query, dns(33, true, 0x09090909)))
            device.input.add(packet(0x0afe5302, 0x08080808, 34567, 443, 6))
            val selected = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x09090909, FlowKey.from(Ipv4Packet.parse(selected)!!).destinationIp)
            engine.unregisterAuxiliaryDnsPort(23456, "secondary", 2)
            engine.detach("secondary", 2)
            assertFalse(engine.registerAuxiliaryDnsPort(23457, "secondary", 2))
            device.input.add(packet(0x0afe5302, 0x01010101, 23456, 53, 6))
            assertNull(primary.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun reorderedAnswersKeepPacketIdentityAndHigherPriorityRoutes() {
        val device = Device(); val primary = Transport(); val secondary = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean { directPackets.add(packet); return true }
            override fun close() {}
        }
        val engine = MultiTunnelEngine(device,
            { flow -> when (flow.sourcePort) { 1003 -> 12; 1005 -> -1; else -> 11 } },
            mapOf(12 to "primary"), "primary", { 1000 }, { _, _, _ -> }, { _, _ -> },
            rules = StaticIpv4RuleSet(listOf(StaticIpv4Rule("static", "primary",
                Ipv4Interval.parse("9.9.9.9")))), allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("domain", "secondary", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
            engine.attachDirect(direct, 1)
            fun answer(id: Int, secondaryOrder: List<Int>) {
                device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53,
                    payload = dns(id, false)))
                val one = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
                val two = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
                val oneId = DnsParser.parse(one.copyOfRange(28, one.size))!!.id
                val twoId = DnsParser.parse(two.copyOfRange(28, two.size))!!.id
                secondary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                    53, 12345, payload = dnsSet(twoId, true, secondaryOrder)), 7000), 0x05050505, 7000))
                primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                    53, 12345, payload = dnsSet(oneId, true, listOf(0x08080808, 0x09090909))),
                    6000), 0x04040404, 6000))
                val reply = device.output.poll(2, TimeUnit.SECONDS)
                assertEquals(id, DnsParser.parse(reply.copyOfRange(28, reply.size))!!.id)
                assertNotNull(Ipv4Packet.parse(reply))
            }
            answer(21, listOf(0x09090909, 0x08080808))
            answer(22, listOf(0x08080808, 0x09090909))
            device.input.add(packet(0x0afe5302, 0x08080808, 1001, 443)) // domain
            device.input.add(packet(0x0afe5302, 0x09090909, 1002, 443)) // static
            device.input.add(packet(0x0afe5302, 0x08080808, 1003, 443)) // app
            device.input.add(packet(0x0afe5302, 0x07070707, 1004, 443)) // DIRECT
            device.input.add(packet(0x0afe5302, 0x08080808, 1005, 443)) // unknown owner
            val domainPacket = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x08080808, FlowKey.from(Ipv4Packet.parse(domainPacket)!!).destinationIp)
            val staticPacket = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            val appPacket = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            assertEquals(setOf(0x09090909, 0x08080808),
                setOf(FlowKey.from(Ipv4Packet.parse(staticPacket)!!).destinationIp,
                    FlowKey.from(Ipv4Packet.parse(appPacket)!!).destinationIp))
            assertEquals(0x07070707, FlowKey.from(Ipv4Packet.parse(directPackets.poll(2, TimeUnit.SECONDS))!!).destinationIp)
            assertNull(secondary.output.poll(100, TimeUnit.MILLISECONDS))
            val unchecksummed = packet(0x08080808, 0x0afe5302, 443, 1001)
            Ipv4Packet.put16(unchecksummed, 10, 0)
            Ipv4Packet.put16(unchecksummed, 26, 0)
            secondary.input.add(ReceivedDatagram(codec.encode(unchecksummed, 7000), 0x05050505, 7000))
            assertNull(device.output.poll(150, TimeUnit.MILLISECONDS))
            secondary.input.add(ReceivedDatagram(codec.encode(packet(0x08080808, 0x0afe5302, 443, 1001), 7000), 0x05050505, 7000))
            val restored = device.output.poll(2, TimeUnit.SECONDS)
            assertEquals(0x08080808, FlowKey.from(Ipv4Packet.parse(restored)!!).sourceIp)
        } finally { engine.close() }
    }

    @Test fun applicationAssignmentWinsWhileOrdinaryDomainRouteIsUnresolved() {
        val device = Device(); val primary = Transport(); val secondary = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean { directPackets.add(packet); return true }
            override fun close() {}
        }
        val engine = MultiTunnelEngine(device, { flow -> when (flow.sourcePort) {
            1003 -> 12; 12345 -> 13; else -> 11 } },
            mapOf(12 to "secondary", 13 to "primary"), "primary", { 1000 }, { _, _, _ -> }, { _, _ -> },
            allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("domain", "secondary", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
            engine.attachDirect(direct, 1)
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, payload = dns(33, false)))
            val mainQuery = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            assertNotNull(secondary.output.poll(2, TimeUnit.SECONDS)) // auxiliary query is unanswered
            val wireId = DnsParser.parse(mainQuery.copyOfRange(28, mainQuery.size))!!.id
            primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302, 53, 12345,
                payload = dns(wireId, true, 0x08080808)), 6000), 0x04040404, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            device.input.add(packet(0x0afe5302, 0x08080808, 1001, 443))
            device.input.add(packet(0x0afe5302, 0x08080808, 1003, 443))
            val assigned = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(1003, FlowKey.from(Ipv4Packet.parse(assigned)!!).sourcePort)
            assertNull(secondary.output.poll(100, TimeUnit.MILLISECONDS))
            assertNull(directPackets.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun syntheticNamesOverrideIpButNeverClaimALiteralAndKeepCollisionRepliesSeparate() {
        val device = Device()
        val first = Transport()
        val second = Transport()
        val real = 0x08080808
        val source = 0x0afe5302
        val clock = AtomicLong(1000)
        val lookup = LinkedBlockingQueue<DnsRouting.TcpQuery>()
        val engine = MultiTunnelEngine(device, { if (it.sourcePort == 15000) 22 else 11 },
            mapOf(22 to "ip"), "", clock::get, { _, _, _ -> }, { _, _ -> },
            rules = StaticIpv4RuleSet(listOf(StaticIpv4Rule("rule", "ip", Ipv4Interval.parse("8.8.8.8")))),
            domainRules = DomainRuleSet(listOf(DomainRule("domain", "name", "*.example.com"))),
            syntheticSlots = SyntheticSlots { name, _ -> if (name == "a.example.com") 1 else 2 },
            auxiliaryDnsTcp = { lookup.add(it) })
        engine.start()
        try {
            engine.attach(server("name", 1, first, real, 6000))
            engine.attach(server("ip", 2, second, 0x09090909, 7000))
            fun ask(name: String): Int {
                device.input.add(packet(source, 0x01010101, 12345, 53, payload = dnsSet(7, false, emptyList(), name)))
                val request = codec.decode(first.output.poll(2, TimeUnit.SECONDS), 6000)
                val id = Ipv4Packet.u16(request, 28)
                first.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, source, 53, 12345,
                    payload = dnsSet(id, true, listOf(real), name)), 6000), real, 6000))
                val response = Ipv4Packet.parse(device.output.poll(2, TimeUnit.SECONDS))!!.bytes
                val parsed = DnsParser.parse(response.copyOfRange(28, response.size))!!
                assertEquals(7, parsed.id)
                return parsed.addresses.single().address.ipv4
            }
            val a = ask("a.example.com")
            val b = ask("b.example.com")
            assertTrue(a != b && !PublicRoutes.isPublic(a) && !PublicRoutes.isPublic(b))
            assertTrue(second.output.isEmpty())
            device.input.add(packet(source, real, 12001, 443))
            val literal = codec.decode(second.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(real, FlowKey.from(Ipv4Packet.parse(literal)!!).destinationIp)
            for (protocol in listOf(6, 17)) {
                val ports = mutableSetOf<Int>()
                for (fake in listOf(a, b)) {
                    device.input.add(if (protocol == 6) tcpPacket(source, fake, 12002, 443, 12, 2)
                        else packet(source, fake, 12002, 443))
                    val sent = FlowKey.from(Ipv4Packet.parse(codec.decode(first.output.poll(2, TimeUnit.SECONDS), 6000))!!)
                    assertEquals(real, sent.destinationIp)
                    assertTrue(ports.add(sent.sourcePort))
                    first.input.add(ReceivedDatagram(codec.encode(packet(real, source, 443, sent.sourcePort, protocol),
                        6000), real, 6000))
                    val reply = FlowKey.from(Ipv4Packet.parse(device.output.poll(2, TimeUnit.SECONDS))!!)
                    assertEquals(fake, reply.sourceIp)
                    assertEquals(12002, reply.destinationPort)
                }
            }
            device.input.add(packet(source, a, 15000, 443))
            val query = lookup.poll(2, TimeUnit.SECONDS)
            assertEquals("ip", query.profileId)
            assertTrue(second.output.isEmpty())
            engine.auxiliaryDnsAnswer(query, dnsSet(Ipv4Packet.u16(query.message, 0), true,
                listOf(0x07070707), "a.example.com"))
            val assigned = codec.decode(second.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x07070707, FlowKey.from(Ipv4Packet.parse(assigned)!!).destinationIp)
            clock.set(150000)
            device.input.add(tcpPacket(source, a, 12002, 443, 13))
            assertNotNull(first.output.poll(2, TimeUnit.SECONDS))
            engine.networkChanged(false)
            device.input.add(tcpPacket(source, a, 12002, 443, 14))
            assertNull(first.output.poll(100, TimeUnit.MILLISECONDS))
            assertTrue(second.output.isEmpty())
        } finally { engine.close() }
    }

    @Test fun segmentedDnsTcpSelectsEachQuestionAndRejectsAnswersFromAnOldNetwork() {
        val device = Device()
        val queries = LinkedBlockingQueue<DnsRouting.TcpQuery>()
        val source = 0x0afe5302
        val engine = MultiTunnelEngine(device, { 11 }, emptyMap(), "", { 1000 },
            { _, _, _ -> }, { _, _ -> }, syntheticSlots = SyntheticSlots { _, _ -> 1 },
            auxiliaryDnsTcp = { queries.add(it) },
            domainRules = DomainRuleSet(listOf(DomainRule("a", "one", "a.example.com"),
                DomainRule("b", "two", "b.example.com"))))
        engine.start()
        try {
            engine.attach(server("one", 1, Transport(), 0x08080808, 6000))
            engine.attach(server("two", 2, Transport(), 0x09090909, 7000))
            device.input.add(tcpPacket(source, 0x01010101, 13000, 53, 100, 2))
            assertNotNull(Ipv4Packet.parse(device.output.poll(2, TimeUnit.SECONDS)))
            val data = framed(dnsSet(10, false, emptyList(), "a.example.com")) +
                framed(dnsSet(11, false, emptyList(), "b.example.com"))
            device.input.add(tcpPacket(source, 0x01010101, 13000, 53, 101, payload = data.copyOf(1)))
            device.input.add(tcpPacket(source, 0x01010101, 13000, 53, 102, payload = data.copyOfRange(1, data.size)))
            val one = queries.poll(2, TimeUnit.SECONDS)
            val two = queries.poll(2, TimeUnit.SECONDS)
            assertEquals("one", one.profileId)
            assertEquals("two", two.profileId)
            repeat(2) { assertNotNull(Ipv4Packet.parse(device.output.poll(2, TimeUnit.SECONDS))) }
            engine.auxiliaryDnsAnswer(one, dnsSet(10, true, listOf(0x08080808), "a.example.com"))
            val response = Ipv4Packet.parse(device.output.poll(2, TimeUnit.SECONDS))!!.bytes
            val ip = DnsParser.parse(response.copyOfRange(42, response.size))!!.addresses.single().address
            assertTrue(SyntheticPool.contains(ip))
            engine.networkChanged(true)
            engine.auxiliaryDnsAnswer(two, dnsSet(11, true, listOf(0x08080808), "b.example.com"))
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun detachingSyntheticDnsReleasesOnlyThatGenerationsLookupSlots() =
        checkSyntheticDnsRouteReset(replaceTransport = true)

    @Test fun resumingOneRouteKeepsOtherProfilesTcpDnsAndCachedAddress() =
        checkSyntheticDnsRouteReset(replaceTransport = false)

    private fun checkSyntheticDnsRouteReset(replaceTransport: Boolean) {
        val device = Device()
        val controlTransport = Transport()
        val requests = LinkedBlockingQueue<DnsRouting.TcpQuery>()
        val source = 0x0afe5302
        val dnsAddress = 0x01010101
        val a = "a.example.com"
        val b = "b.example.com"
        val engine = MultiTunnelEngine(device, { 11 }, emptyMap(), "", { 1000 },
            { _, _, _ -> }, { _, _ -> },
            domainRules = DomainRuleSet(listOf(DomainRule("a", "one", a), DomainRule("b", "two", b))),
            syntheticSlots = SyntheticSlots { name, _ -> if (name == a) 1 else 2 },
            auxiliaryDnsTcp = { requests.add(it) })
        val sequences = mutableMapOf<Int, Long>()
        fun query(port: Int, names: List<String>): List<DnsRouting.TcpQuery> {
            val sequence = sequences[port] ?: run {
                device.input.add(tcpPacket(source, dnsAddress, port, 53, 100, 2))
                assertEquals(0x12, assertNotNull(device.output.poll(2, TimeUnit.SECONDS))[33].toInt())
                101L
            }
            val payload = names.mapIndexed { index, name -> framed(dnsSet(index + 1, false, emptyList(), name)) }
                .reduce(ByteArray::plus)
            device.input.add(tcpPacket(source, dnsAddress, port, 53, sequence, payload = payload))
            assertEquals(0x10, assertNotNull(device.output.poll(2, TimeUnit.SECONDS))[33].toInt())
            sequences[port] = sequence + payload.size
            return List(names.size) { assertNotNull(requests.poll(2, TimeUnit.SECONDS)) }
        }
        fun query(port: Int, name: String, count: Int) = query(port, List(count) { name })
        fun answer(query: DnsRouting.TcpQuery, name: String) {
            val id = Ipv4Packet.u16(query.message, 0)
            assertTrue(engine.auxiliaryDnsAnswer(query, dnsSet(id, true, listOf(0x08080808), name)))
        }
        fun expectAnswer(port: Int, slot: Int) {
            val packet = assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            assertEquals(port, Ipv4Packet.u16(packet, 22))
            val reply = assertNotNull(DnsParser.parse(packet.copyOfRange(42, packet.size)))
            assertEquals(SyntheticPool.address(slot, false), reply.addresses.single().address)
        }
        engine.start()
        try {
            engine.attach(server("one", 1, Transport(), 0x08080808, 6000))
            engine.attach(server("two", 1, controlTransport, 0x09090909, 7000))
            answer(query(13005, b, 1).single(), b)
            expectAnswer(13005, 2)
            val mixed = query(13000, List(15) { a } + b)
            val retired = mixed.dropLast(1) + query(13001, a, 16)
            val control = mixed.last()
            if (replaceTransport) {
                engine.detach("one", 1)
                engine.attach(server("one", 2, Transport(), 0x08080808, 6000))
            } else {
                var socketResets = 0
                engine.resetRouteDns("one", 0) { socketResets++ }
                assertEquals(0, socketResets)
                engine.resetRouteDns("one", 1) { socketResets++ }
                assertEquals(1, socketResets)
            }
            device.input.add(packet(source, SyntheticPool.address(2, false).ipv4, 14000, 443))
            val outbound = assertNotNull(controlTransport.output.poll(2, TimeUnit.SECONDS))
            assertEquals(0x08080808, FlowKey.from(assertNotNull(Ipv4Packet.parse(codec.decode(outbound, 7000)))).destinationIp)

            val freshControl = query(13000, b, 2)
            val replacement = query(13004, a, 1).single()
            assertTrue(freshControl.all { it.generation == 1L })
            assertEquals(if (replaceTransport) 2L else 1L, replacement.generation)
            if (replaceTransport) engine.detach("one", 1)

            answer(retired.first(), a)
            answer(control, b)
            freshControl.forEach { answer(it, b) }
            answer(replacement, a)
            repeat(3) { expectAnswer(13000, 2) }
            expectAnswer(13004, 1)
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun domainOnlyQueryGoesToItsOwnerWithoutFanout() {
        val device = Device()
        val primary = Transport()
        val secondary = Transport()
        val engine = MultiTunnelEngine(device, { 11 }, emptyMap(), "one", { 1000 },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "two", "*.example.com"))))
        engine.start()
        try {
            engine.attach(server("one", 1, primary, 0x08080808, 6000))
            engine.attach(server("two", 2, secondary, 0x09090909, 7000))
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, payload = dns(42, false)))
            assertNotNull(secondary.output.poll(2, TimeUnit.SECONDS))
            assertNull(primary.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun dnsAuxiliaryBeforePrimaryRoutesAndRewritesPinnedFlow() {
        val device = Device(); val primary = Transport(); val auxiliary = Transport()
        val engine = MultiTunnelEngine(device, { flow -> if (flow.destinationPort == 53) 12 else 11 },
            mapOf(12 to "one"), "one", { 1000 }, { _, _, _ -> }, { _, _ -> },
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "two", "*.example.com"))), allowDirect = true)
        engine.start()
        try {
            engine.attach(server("one", 1, primary, 0x08080808, 6000))
            engine.attach(server("two", 2, auxiliary, 0x09090909, 7000))
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, payload = dns(42, false)))
            val oneQuery = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            val twoQuery = codec.decode(auxiliary.output.poll(2, TimeUnit.SECONDS), 7000)
            val oneId = DnsParser.parse(oneQuery.copyOfRange(28, oneQuery.size))!!.id
            val twoId = DnsParser.parse(twoQuery.copyOfRange(28, twoQuery.size))!!.id
            auxiliary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302, 53, 12345,
                payload = dns(twoId, true, 0x09090909)), 7000), 0x09090909, 7000))
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302, 53, 12345,
                payload = dns(oneId, true, 0x08080808)), 6000), 0x08080808, 6000))
            val answer = device.output.poll(2, TimeUnit.SECONDS)
            assertNotNull(answer)
            assertEquals(42, DnsParser.parse(answer.copyOfRange(28, answer.size))!!.id)
            assertNotNull(Ipv4Packet.parse(answer))
            device.input.add(packet(0x0afe5302, 0x08080808, 12346, 443))
            val sent = codec.decode(auxiliary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x09090909, FlowKey.from(Ipv4Packet.parse(sent)!!).destinationIp)
            auxiliary.input.add(ReceivedDatagram(codec.encode(packet(0x09090909, 0x0afe5302, 443, 12346),
                7000), 0x09090909, 7000))
            val restored = device.output.poll(2, TimeUnit.SECONDS)
            assertEquals(0x08080808, FlowKey.from(Ipv4Packet.parse(restored)!!).sourceIp)
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, payload = dns(43, false)))
            val changedPrimary = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            val changedAuxiliary = codec.decode(auxiliary.output.poll(2, TimeUnit.SECONDS), 7000)
            val primaryWire = DnsParser.parse(changedPrimary.copyOfRange(28, changedPrimary.size))!!.id
            val auxiliaryWire = DnsParser.parse(changedAuxiliary.copyOfRange(28, changedAuxiliary.size))!!.id
            auxiliary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, payload = dns(auxiliaryWire, true, 0x07070707)), 7000), 0x09090909, 7000))
            primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, payload = dns(primaryWire, true, 0x08080808)), 6000), 0x08080808, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            device.input.add(packet(0x0afe5302, 0x08080808, 12346, 443)) // established pin
            device.input.add(packet(0x0afe5302, 0x08080808, 12347, 443)) // new ambiguous flow
            val retained = codec.decode(auxiliary.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x09090909, FlowKey.from(Ipv4Packet.parse(retained)!!).destinationIp)
            assertNull(auxiliary.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun identicalRewrittenTuplesAreIsolatedByServerAndGeneration() {
        val device = Device()
        val primary = Transport()
        val one = Transport()
        val two = Transport()
        val vpnIp = 0x0afe5302
        val dnsIp = 0x01010101
        val first = 0x08080808
        val second = 0x07070707
        val wireIp = 0x09090909
        val engine = MultiTunnelEngine(device, { flow ->
            when (flow.destinationIp) { first -> 1; second -> 2; else -> 3 }
        }, mapOf(1 to "one", 2 to "two", 3 to "primary"), "primary",
            { 1000 }, { _, _, _ -> }, { _, _ -> })
        fun answer(transport: Transport, ip: Int, port: Int, localPort: Int, address: Int, domain: String) {
            val query = codec.decode(transport.output.poll(2, TimeUnit.SECONDS), port)
            val id = DnsParser.parse(query.copyOfRange(28, query.size))!!.id
            val response = packet(dnsIp, vpnIp, 53, localPort,
                payload = dnsSet(id, true, listOf(address), domain))
            transport.input.add(ReceivedDatagram(codec.encode(response, port), ip, port))
        }
        fun reply(transport: Transport, ip: Int, port: Int, expected: Int) {
            val response = packet(wireIp, vpnIp, 443, 12346)
            transport.input.add(ReceivedDatagram(codec.encode(response, port), ip, port))
            val restored = Ipv4Packet.parse(device.output.poll(2, TimeUnit.SECONDS))!!
            assertEquals(expected, FlowKey.from(restored).sourceIp)
        }
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("one", 1, one, 0x05050505, 7000))
            engine.attach(server("two", 1, two, 0x06060606, 8000))
            listOf(first, second).forEachIndexed { index, address ->
                val domain = "srv$index.example.com"
                val port = 12340 + index
                device.input.add(packet(vpnIp, dnsIp, port, 53,
                    payload = dnsSet(index, false, emptyList(), domain)))
                answer(one, 0x05050505, 7000, port, wireIp, domain)
                answer(two, 0x06060606, 8000, port, wireIp, domain)
                answer(primary, 0x04040404, 6000, port, address, domain)
                assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            }
            val expectedRecords = 2 * 3
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.dnsCounters.active < expectedRecords) {
                check(System.nanoTime() < deadline) { "Timed out waiting for the DNS mappings" }
                Thread.yield()
            }
            device.input.add(packet(vpnIp, first, 12346, 443))
            device.input.add(packet(vpnIp, second, 12346, 443))
            val sentOne = codec.decode(one.output.poll(2, TimeUnit.SECONDS), 7000)
            val sentTwo = codec.decode(two.output.poll(2, TimeUnit.SECONDS), 8000)
            assertContentEquals(sentOne, sentTwo)
            assertEquals(wireIp, FlowKey.from(Ipv4Packet.parse(sentOne)!!).destinationIp)

            reply(two, 0x06060606, 8000, second)
            reply(one, 0x05050505, 7000, first)
            reply(one, 0x05050505, 7000, first)
            reply(two, 0x06060606, 8000, second)

            engine.detach("two", 1)
            val replacement = Transport()
            engine.attach(server("two", 2, replacement, 0x06060606, 8000))
            val stale = packet(wireIp, vpnIp, 443, 12346)
            replacement.input.add(ReceivedDatagram(codec.encode(stale, 8000), 0x06060606, 8000))
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            reply(one, 0x05050505, 7000, first)
        } finally { engine.close() }
    }

    @Test fun detachedAuxiliaryCannotSendOldDnsRouteToDirectOrOldTransport() {
        val device = Device(); val primary = Transport(); val secondary = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean { directPackets.add(packet); return true }
            override fun close() {}
        }
        val engine = MultiTunnelEngine(device, { flow -> when (flow.sourcePort) {
            12348 -> 12; 12345 -> 13; else -> 11 } },
            mapOf(12 to "primary", 13 to "primary"), "primary", { 1000 }, { _, _, _ -> }, { _, _ -> },
            allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "secondary", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("primary", 1, primary, 0x04040404, 6000))
            engine.attach(server("secondary", 2, secondary, 0x05050505, 7000))
            engine.attachDirect(direct, 1)
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, payload = dns(42, false)))
            val oldPrimary = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            val oldSecondary = codec.decode(secondary.output.poll(2, TimeUnit.SECONDS), 7000)
            val primaryId = DnsParser.parse(oldPrimary.copyOfRange(28, oldPrimary.size))!!.id
            val secondaryId = DnsParser.parse(oldSecondary.copyOfRange(28, oldSecondary.size))!!.id
            val oldAuxiliaryAnswer = ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, payload = dns(secondaryId, true, 0x09090909)), 7000), 0x05050505, 7000)
            secondary.input.add(oldAuxiliaryAnswer)
            secondary.input.add(oldAuxiliaryAnswer)
            awaitDnsStale(engine, 0)
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            val unrelatedFlow = packet(0x0afe5302, 0x06060606, 12348, 443)
            device.input.add(unrelatedFlow)
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS))
            engine.detach("secondary", 2)
            val replacement = Transport()
            engine.attach(server("secondary", 3, replacement, 0x05050505, 7000))
            primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, payload = dns(primaryId, true, 0x08080808)), 6000), 0x04040404, 6000))
            val delivered = device.output.poll(2, TimeUnit.SECONDS)
            assertEquals(42, DnsParser.parse(delivered.copyOfRange(28, delivered.size))!!.id)
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            device.input.add(packet(0x0afe5302, 0x08080808, 12346, 443)) // stale domain route
            device.input.add(packet(0x0afe5302, 0x07070707, 12347, 443)) // queue barrier
            val directPacket = directPackets.poll(2, TimeUnit.SECONDS)
            assertEquals(0x07070707, FlowKey.from(Ipv4Packet.parse(directPacket)!!).destinationIp)
            assertNull(directPackets.poll(100, TimeUnit.MILLISECONDS))
            assertNull(secondary.output.poll(100, TimeUnit.MILLISECONDS))
            assertNull(replacement.output.poll(100, TimeUnit.MILLISECONDS))

            device.input.add(unrelatedFlow)
            assertNotNull(primary.output.poll(2, TimeUnit.SECONDS)) // established pin on another profile survives
            device.input.add(packet(0x0afe5302, 0x01010101, 12345, 53, payload = dns(43, false)))
            val newPrimary = codec.decode(primary.output.poll(2, TimeUnit.SECONDS), 6000)
            val newSecondary = codec.decode(replacement.output.poll(2, TimeUnit.SECONDS), 7000)
            val newPrimaryId = DnsParser.parse(newPrimary.copyOfRange(28, newPrimary.size))!!.id
            val newSecondaryId = DnsParser.parse(newSecondary.copyOfRange(28, newSecondary.size))!!.id
            val newAuxiliaryAnswer = ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, payload = dns(newSecondaryId, true, 0x09090909)), 7000), 0x05050505, 7000)
            val stale = engine.dnsCounters.stale
            replacement.input.add(newAuxiliaryAnswer)
            replacement.input.add(newAuxiliaryAnswer)
            awaitDnsStale(engine, stale)
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            primary.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302,
                53, 12345, payload = dns(newPrimaryId, true, 0x08080808)), 6000), 0x04040404, 6000))
            val freshAnswer = device.output.poll(2, TimeUnit.SECONDS)
            assertEquals(43, DnsParser.parse(freshAnswer.copyOfRange(28, freshAnswer.size))!!.id)
            device.input.add(packet(0x0afe5302, 0x08080808, 12349, 443))
            val routed = codec.decode(replacement.output.poll(2, TimeUnit.SECONDS), 7000)
            assertEquals(0x09090909, FlowKey.from(Ipv4Packet.parse(routed)!!).destinationIp)
        } finally { engine.close() }
    }

    @Test fun twoProfilesPinFlowsAndRejectAlienOrOldReplies() {
        val device = Device()
        val first = Transport(); val second = Transport()
        val lookups = AtomicInteger()
        val engine = MultiTunnelEngine(device, { flow -> lookups.incrementAndGet(); if (flow.sourcePort == 1001) 11 else 22 },
            mapOf(11 to "one", 22 to "two"), "one", { 1000 }, { _, _, _ -> }, { _, _ -> })
        engine.start()
        try {
            engine.attach(server("one", 1, first, 0x08080808, 6000))
            engine.attach(server("two", 1, second, 0x09090909, 7000))
            val a = packet(0x0afe5302, 0x04040404, 1001, 443)
            val b = packet(0x0afe5302, 0x05050505, 1002, 443, protocol = 6)
            device.input.add(a); device.input.add(b); device.input.add(a)
            assertNotNull(first.output.poll(2, TimeUnit.SECONDS))
            assertNotNull(first.output.poll(2, TimeUnit.SECONDS))
            assertNotNull(second.output.poll(2, TimeUnit.SECONDS))
            assertEquals(2, lookups.get())
            val reply = packet(0x04040404, 0x0afe5302, 443, 1001)
            second.input.add(ReceivedDatagram(codec.encode(reply, 7000), 0x09090909, 7000))
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            first.input.add(ReceivedDatagram(codec.encode(reply, 6000), 0x08080808, 6000))
            assertContentEquals(reply, device.output.poll(2, TimeUnit.SECONDS))
            engine.detach("one", 1)
            val replacement = Transport()
            engine.attach(server("one", 2, replacement, 0x08080808, 6000))
            replacement.input.add(ReceivedDatagram(codec.encode(reply, 6000), 0x08080808, 6000))
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            device.input.add(b)
            assertNotNull(second.output.poll(2, TimeUnit.SECONDS))
            assertEquals(2, lookups.get())
        } finally { engine.close() }
    }

    @Test fun invalidUidExceptionConflictAndDnsPolicyFailClosed() {
        val device = Device(); val first = Transport(); val second = Transport()
        val calls = AtomicInteger()
        val engine = MultiTunnelEngine(device, { flow ->
            calls.incrementAndGet()
            if (flow.sourcePort == 1002) throw IllegalStateException("lookup failed")
            if (flow.sourcePort == 1003) 33 else -1
        }, mapOf(33 to null), "one", { 1000 }, { _, _, _ -> }, { _, _ -> })
        engine.start()
        try {
            engine.attach(server("one", 1, first, 0x08080808, 6000))
            engine.attach(server("two", 1, second, 0x09090909, 7000))
            for (port in 1001..1003) device.input.add(packet(0x0afe5302, 0x04040404, port, 443))
            device.input.add(packet(0x0afe5302, 0x01010101, 1004, 53,
                payload = dns(9, false)))
            assertNull(first.output.poll(100, TimeUnit.MILLISECONDS))
            assertNull(second.output.poll(100, TimeUnit.MILLISECONDS))
            assertEquals(4, calls.get()) // DNS also checks the sender's UID.
            assertEquals(3L, engine.unknownOwnerDrops)
        } finally { engine.close() }
    }

    @Test fun defersOnlyUnsentInnerTcpOnSendFailureOrCommit() {
        for (committing in listOf(false, true)) {
            val device = Device()
            val deferred = LinkedBlockingQueue<ByteArray>()
            val failures = LinkedBlockingQueue<String>()
            val failing = Transport().apply { failSend = true }
            val transport = object : DatagramTransport by failing {
                override fun deferTcp(packet: ByteArray) = deferred.add(packet)
            }
            val session = object : SessionCodec by codec {
                override val port = if (committing) 0 else 6000
                override fun encode(packet: ByteArray, port: Int) =
                    if (committing) null else codec.encode(packet, port)
            }
            val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { 1000 },
                { _, _, _ -> }, { id, _ -> failures.add(id) })
            engine.use {
                engine.start()
                engine.attach(ServerTransport("one", 1, transport, session, 0x08080808))
                val tcp = packet(0x0afe5302, 0x04040404, 1001, 443, 6, byteArrayOf(42))
                device.input.add(packet(0x0afe5302, 0x04040404, 1002, 443))
                device.input.add(tcp)
                assertTrue(tcp.contentEquals(deferred.poll(2, TimeUnit.SECONDS)))
                if (committing) assertTrue(failures.isEmpty())
                else repeat(2) { assertEquals("one", failures.poll(2, TimeUnit.SECONDS)) }
            }
        }
    }

    @Test fun failedServerDoesNotFailOverAndKnownFlowKeepsOtherRoute() {
        val device = Device(); val first = Transport(); val second = Transport()
        val failures = LinkedBlockingQueue<String>()
        val engine = MultiTunnelEngine(device, { flow -> if (flow.sourcePort == 1001) 11 else 22 },
            mapOf(11 to "one", 22 to "two"), "one", { 1000 }, { _, _, _ -> },
            { id, _ -> failures.add(id) })
        engine.start()
        try {
            engine.attach(server("one", 1, first, 0x08080808, 6000))
            engine.attach(server("two", 1, second, 0x09090909, 7000))
            first.failSend = true
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            assertEquals("one", failures.poll(2, TimeUnit.SECONDS))
            engine.detach("one", 1)
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            device.input.add(packet(0x0afe5302, 0x05050505, 1002, 443))
            assertNotNull(second.output.poll(2, TimeUnit.SECONDS))
            assertNull(second.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun unknownCacheExpiresAndFlowPinsEvictBySizeAndAge() {
        val device = Device(); val transport = Transport()
        val now = AtomicLong(1000)
        val lookups = AtomicInteger()
        val engine = MultiTunnelEngine(device, { flow ->
            lookups.incrementAndGet(); if (flow.sourcePort == 1000) -1 else 11
        }, mapOf(11 to "one"), "one", { now.get() }, { _, _, _ -> }, { _, _ -> }, maxFlows = 1,
            flowTtlMillis = 100)
        engine.start()
        try {
            engine.attach(server("one", 1, transport, 0x08080808, 6000))
            val unknown = packet(0x0afe5302, 0x04040404, 1000, 443)
            val first = packet(0x0afe5302, 0x04040404, 1001, 443)
            val second = packet(0x0afe5302, 0x04040404, 1002, 443)
            device.input.add(unknown); device.input.add(unknown); device.input.add(first)
            assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            assertEquals(2, lookups.get())
            device.input.add(second)
            assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            device.input.add(first) // maxFlows=1 evicted this pin.
            assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            assertEquals(4, lookups.get())
            now.addAndGet(5_001)
            device.input.add(unknown); device.input.add(first)
            assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            assertEquals(6, lookups.get())
            now.decrementAndGet()
            device.input.add(first)
            assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            assertEquals(7, lookups.get())
        } finally { engine.close() }
    }

    @Test fun repeatedValidInboundPacketsExtendFlowBeyondOriginalTtl() {
        val device = Device(); val transport = Transport(); val now = AtomicLong(1000)
        val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { now.get() },
            { _, _, _ -> }, { _, _ -> }, flowTtlMillis = 100)
        engine.start()
        try {
            engine.attach(server("one", 1, transport, 0x08080808, 6000))
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            val reply = packet(0x04040404, 0x0afe5302, 443, 1001)
            for (time in listOf(1050L, 1101L, 1180L)) {
                now.set(time)
                transport.input.add(ReceivedDatagram(codec.encode(reply, 6000), 0x08080808, 6000))
                assertContentEquals(reply, device.output.poll(2, TimeUnit.SECONDS))
            }
        } finally { engine.close() }
    }

    @Test fun idleFlowExpiresAndForeignOrOldGenerationCannotRefreshIt() {
        val device = Device(); val first = Transport(); val foreign = Transport(); val now = AtomicLong(1000)
        val oneStats = LinkedBlockingQueue<TunnelStats>()
        val otherStats = LinkedBlockingQueue<TunnelStats>()
        val replacementStats = LinkedBlockingQueue<TunnelStats>()
        val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { now.get() },
            { id, generation, stats ->
                if (id == "two") otherStats.add(stats)
                else if (generation == 2L) replacementStats.add(stats) else oneStats.add(stats)
            },
            { _, _ -> }, flowTtlMillis = 100)
        engine.start()
        try {
            engine.attach(server("one", 1, first, 0x08080808, 6000))
            engine.attach(server("two", 1, foreign, 0x09090909, 7000))
            val outbound = packet(0x0afe5302, 0x04040404, 1001, 443)
            val reply = packet(0x04040404, 0x0afe5302, 443, 1001)
            device.input.add(outbound)
            assertNotNull(first.output.poll(2, TimeUnit.SECONDS))
            now.set(1050)
            foreign.input.add(ReceivedDatagram(codec.encode(reply, 7000), 0x09090909, 7000))
            awaitStat(otherStats) { it.unknownFlow == 1L }
            now.set(1101)
            first.input.add(ReceivedDatagram(codec.encode(reply, 6000), 0x08080808, 6000))
            awaitStat(oneStats) { it.unknownFlow == 1L }
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            device.input.add(outbound)
            assertNotNull(first.output.poll(2, TimeUnit.SECONDS))
            engine.detach("one", 1)
            val replacement = Transport()
            engine.attach(server("one", 2, replacement, 0x08080808, 6000))
            now.set(1150)
            replacement.input.add(ReceivedDatagram(codec.encode(reply, 6000), 0x08080808, 6000))
            awaitStat(replacementStats) { it.unknownFlow == 1L }
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun fullPacketQueueStillDeliversReceiveFailureAndAllowsRetry() {
        val reads = CountDownLatch(3)
        val device = Device { reads.countDown() }
        val fillerConsumed = CountDownLatch(1)
        val fillerPort = 1003
        val gate = CountDownLatch(1)
        val first = Transport().apply { sendGate = gate }
        val replacement = Transport()
        val failures = LinkedBlockingQueue<Pair<String, Long>>()
        val scheduled = mutableListOf<() -> Unit>()
        val engine = MultiTunnelEngine(device, { flow ->
            if (flow.sourcePort == fillerPort) {
                fillerConsumed.countDown()
                -1
            } else 11
        }, mapOf(11 to "one"), "one", { 1000 },
            { _, _, _ -> }, { id, token -> failures.add(id to token) }, queueCapacity = 1)
        engine.start()
        var opens = 0
        val controller = ConnectionController(RetryScheduler { _, task ->
            scheduled.add(task)
            Closeable { scheduled.remove(task) }
        }, { 0 }, { _: Int -> 1L }, { _: Int, token: Long ->
            val transport = if (opens++ == 0) first else replacement
            engine.attach(server("one", token, transport, 0x08080808, 6000))
            Closeable { engine.detach("one", token) }
        }, { _, _ -> })
        try {
            controller.available(1, 0)
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            assertTrue(first.sendEntered.await(2, TimeUnit.SECONDS))
            device.input.add(packet(0x0afe5302, 0x04040404, fillerPort, 443))
            assertTrue("The filler must occupy the only queue slot", reads.await(2, TimeUnit.SECONDS))
            first.failReceive = true
            val failure = failures.poll(2, TimeUnit.SECONDS)
            assertEquals("one" to controller.token, failure)
            controller.failed(failure!!.second)
            assertEquals(1, scheduled.size)
            scheduled.single().invoke()
            assertTrue("The queue must have room for the retry", fillerConsumed.await(2, TimeUnit.SECONDS))
            device.input.add(packet(0x0afe5302, 0x05050505, 1002, 443))
            assertNotNull(replacement.output.poll(2, TimeUnit.SECONDS))
        } finally { controller.close(); engine.close() }
    }

    @Test fun oldReaderFailureAndStopWithFullQueueNeverStartAnotherTransport() {
        val device = Device()
        val oldGate = CountDownLatch(1)
        val first = Transport().apply { lateFailureGate = oldGate }
        val next = Transport()
        val failures = LinkedBlockingQueue<Pair<String, Long>>()
        val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { 1000 },
            { _, _, _ -> }, { id, token -> failures.add(id to token) }, queueCapacity = 1)
        engine.start()
        try {
            engine.attach(server("one", 1, first, 0x08080808, 6000))
            assertTrue(first.receiveEntered.await(2, TimeUnit.SECONDS))
            engine.detach("one", 1)
            engine.attach(server("one", 2, next, 0x08080808, 6000))
            oldGate.countDown()
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            assertNotNull(next.output.poll(2, TimeUnit.SECONDS))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            assertNull(failures.poll(100, TimeUnit.MILLISECONDS))
            val busyGate = CountDownLatch(1)
            next.sendGate = busyGate
            device.input.add(packet(0x0afe5302, 0x05050505, 1002, 443))
            assertNotNull(next.blockedSendEntered.poll(2, TimeUnit.SECONDS))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            device.input.add(byteArrayOf(1))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            engine.close()
            next.failReceive = true
            assertNull(failures.poll(100, TimeUnit.MILLISECONDS))
        } finally { oldGate.countDown(); engine.close() }
    }

    @Test fun unexpectedReceiveEndFailsActiveTransportButDetachEndDoesNot() {
        val device = Device(); val first = Transport(); val failures = LinkedBlockingQueue<Pair<String, Long>>()
        val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { 1000 },
            { _, _, _ -> }, { id, token -> failures.add(id to token) })
        engine.start()
        try {
            engine.attach(server("one", 1, first, 0x08080808, 6000))
            first.endReceive = true
            assertEquals("one" to 1L, failures.poll(2, TimeUnit.SECONDS))
            engine.detach("one", 1)
            val next = Transport()
            engine.attach(server("one", 2, next, 0x08080808, 6000))
            engine.detach("one", 2)
            assertNull(failures.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun oldBlockedSendCannotPublishStatisticsForReplacementGeneration() {
        val device = Device(); val gate = CountDownLatch(1)
        val old = Transport().apply { sendGate = gate }
        val replacement = Transport()
        val snapshots = LinkedBlockingQueue<Pair<Long, TunnelStats>>()
        val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { 1000 },
            { _, generation, stats -> snapshots.add(generation to stats) }, { _, _ -> })
        engine.start()
        try {
            engine.attach(server("one", 1, old, 0x08080808, 6000))
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            assertNotNull(old.blockedSendEntered.poll(2, TimeUnit.SECONDS))
            engine.detach("one", 1) // Releases the blocked old send.
            engine.attach(server("one", 2, replacement, 0x08080808, 6000))
            device.input.add(packet(0x0afe5302, 0x05050505, 1002, 443))
            assertNotNull(replacement.output.poll(2, TimeUnit.SECONDS))
            val latest = assertNotNull(snapshots.poll(2, TimeUnit.SECONDS))
            assertEquals(2L, latest.first)
            assertEquals(1L, latest.second.sent)
            assertNull(snapshots.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun stopWithFullQueueCancelsRetryAndCannotReopen() {
        val device = Device(); val gate = CountDownLatch(1)
        val first = Transport().apply { sendGate = gate }
        val failures = LinkedBlockingQueue<Pair<String, Long>>()
        val scheduled = mutableListOf<() -> Unit>()
        val engine = MultiTunnelEngine(device, { 11 }, mapOf(11 to "one"), "one", { 1000 },
            { _, _, _ -> }, { id, token -> failures.add(id to token) }, queueCapacity = 1)
        engine.start()
        var opens = 0
        val controller = ConnectionController(RetryScheduler { _, task ->
            scheduled.add(task)
            Closeable { /* Deliberately fire a stale callback after Stop. */ }
        }, { 0 }, { _: Int -> 1L }, { _: Int, token: Long ->
            opens++
            engine.attach(server("one", token, first, 0x08080808, 6000))
            Closeable { engine.detach("one", token) }
        }, { _, _ -> })
        try {
            controller.available(1, 0)
            device.input.add(packet(0x0afe5302, 0x04040404, 1001, 443))
            assertTrue(first.sendEntered.await(2, TimeUnit.SECONDS))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            device.input.add(byteArrayOf(1))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            first.failReceive = true
            val failure = assertNotNull(failures.poll(2, TimeUnit.SECONDS))
            controller.failed(failure.second)
            assertEquals(1, scheduled.size)
            controller.close()
            engine.close()
            scheduled.single().invoke()
            assertEquals(1, opens)
            assertNull(failures.poll(100, TimeUnit.MILLISECONDS))
        } finally { controller.close(); engine.close() }
    }

    @Test fun packetWorkerAppliesIpRulesPinsDirectAndRejectsStaleReplies() {
        val device = Device()
        val app = Transport(); val ip = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            @Volatile var closed = false
            override fun send(packet: ByteArray): Boolean { directPackets.add(packet); return true }
            override fun close() { closed = true }
        }
        val ownerUid = AtomicInteger(11)
        val lookups = AtomicInteger()
        val rules = StaticIpv4RuleSet(listOf(StaticIpv4Rule("rule", "ip", Ipv4Interval.parse("8.8.8.8"))))
        val engine = MultiTunnelEngine(device, { key ->
            lookups.incrementAndGet()
            when (key.sourcePort) {
                1001 -> 11
                1004 -> -1
                1005 -> 22
                else -> ownerUid.get()
            }
        }, mapOf(11 to "app", 22 to null), "app", { 1000 }, { _, _, _ -> }, { _, _ -> },
            rules = rules, allowDirect = true)
        engine.start()
        try {
            engine.attach(server("app", 1, app, 0x04040404, 6000))
            engine.attach(server("ip", 1, ip, 0x05050505, 7000))
            engine.attachDirect(direct, 9)
            val assigned = packet(0x0afe5302, 0x08080808, 1001, 443)
            val byIp = packet(0x0afe5302, 0x08080808, 1002, 443)
            val byDirect = packet(0x0afe5302, 0x09090909, 1003, 443)
            ownerUid.set(44)
            device.input.add(assigned); device.input.add(byIp); device.input.add(byDirect)
            assertNotNull(app.output.poll(2, TimeUnit.SECONDS))
            assertNotNull(ip.output.poll(2, TimeUnit.SECONDS))
            assertContentEquals(byDirect, directPackets.poll(2, TimeUnit.SECONDS))
            ownerUid.set(11)
            device.input.add(byDirect)
            assertContentEquals(byDirect, directPackets.poll(2, TimeUnit.SECONDS))
            assertEquals(3, lookups.get())
            device.input.add(packet(0x0afe5302, 0x09090909, 1004, 443))
            device.input.add(packet(0x0afe5302, 0x08080808, 1005, 443))
            assertNotNull(device.readObserved.poll(2, TimeUnit.SECONDS))
            val reply = packet(0x09090909, 0x0afe5302, 443, 1003)
            engine.offerDirectResponse(9, reply)
            assertContentEquals(reply, device.output.poll(2, TimeUnit.SECONDS))
            // The fake device publishes the packet before write returns. Let the worker
            // account for it while generation 9 is still attached.
            val receivedDeadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.directCounters.received == 0L && System.nanoTime() < receivedDeadline)
                Thread.sleep(10)
            assertEquals(1L, engine.directCounters.received)
            engine.detachDirect(9)
            assertTrue(direct.closed)
            engine.offerDirectResponse(9, reply)
            assertNull(device.output.poll(100, TimeUnit.MILLISECONDS))
            ownerUid.set(44)
            engine.detach("ip", 1)
            device.input.add(packet(0x0afe5302, 0x08080808, 1006, 443))
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (engine.directCounters.serverUnavailable == 0L && System.nanoTime() < deadline)
                Thread.sleep(10)
            assertEquals(1L, engine.directCounters.serverUnavailable)
            assertNull(directPackets.poll(100, TimeUnit.MILLISECONDS))
            assertEquals(1L, engine.directCounters.received)
            assertEquals(1L, engine.directCounters.rejectedReplies)
            assertEquals(1L, engine.directCounters.ambiguousOwner)
        } finally { engine.close() }
    }

    @Test fun lateDnsBeforeNewOwnerQueryCannotDeliverOrInstallRoute() {
        val device = Device()
        val vpn = Transport()
        val uid = AtomicInteger(11)
        val resolver = ConnectionOwnerResolver { uid.get() }
        val processed = CountDownLatch(1)
        val direct = LinkedBlockingQueue<ByteArray>()
        val engine = MultiTunnelEngine(device, resolver, emptyMap(), "one", { 1000L },
            { _, _, stats -> if (stats.received + stats.unknownFlow > 0) processed.countDown() },
            { _, _ -> }, allowDirect = true, udpObserver = resolver,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "one", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("one", 1, vpn, 0x08080808, 6000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet)
                override fun close() = Unit
            }, 2)
            fun query(id: Int): Int {
                device.input.add(packet(0x0afe5302, 0x01010101, 1001, 53, payload = dns(id, false)))
                val wire = codec.decode(vpn.output.poll(2, TimeUnit.SECONDS), 6000)
                return DnsParser.parse(wire.copyOfRange(28, wire.size))!!.id
            }
            fun reply(id: Int) {
                val answer = packet(0x01010101, 0x0afe5302, 53, 1001, payload = dns(id, true, 0x09090909))
                vpn.input.add(ReceivedDatagram(codec.encode(answer, 6000), 0x08080808, 6000))
            }
            val oldId = query(7)
            uid.set(22)
            reply(oldId)
            assertTrue(processed.await(2, TimeUnit.SECONDS))
            val probe = packet(0x0afe5302, 0x09090909, 2000, 443)
            device.input.add(probe)
            val routedDirect = direct.poll(2, TimeUnit.SECONDS)
            assertTrue("late reply: TUN=${device.output.size}, VPN=${vpn.output.size}, DNS=${engine.dnsCounters}",
                device.output.isEmpty() && vpn.output.isEmpty() && engine.dnsCounters.active == 0)
            assertContentEquals(probe, routedDirect)
            reply(query(8))
            val fresh = device.output.poll(2, TimeUnit.SECONDS)!!
            assertTrue(DnsParser.parse(fresh.copyOfRange(28, fresh.size))!!.id == 8)
            device.input.add(packet(0x0afe5302, 0x09090909, 2001, 443))
            assertNotNull(vpn.output.poll(2, TimeUnit.SECONDS))
        } finally { engine.close() }
    }

    @Test fun slowDnsOwnerCheckCannotOutliveReusedPortOrBlockIndependentTraffic() {
        val device = Device()
        val one = Transport()
        val two = Transport()
        val uid = AtomicInteger(11)
        val entered = CountDownLatch(1)
        val release = CountDownLatch(1)
        val observer = ConnectionOwnerResolver {
            val snapshot = uid.get()
            if (snapshot == 11) {
                entered.countDown()
                release.await()
            }
            snapshot
        }
        val direct = LinkedBlockingQueue<ByteArray>()
        val engine = MultiTunnelEngine(device, { uid.get() }, emptyMap(), "one", { 1000L },
            { _, _, _ -> }, { _, _ -> }, allowDirect = true, udpObserver = observer,
            domainRules = DomainRuleSet(listOf(DomainRule("a", "one", "www.example.com"),
                DomainRule("b", "two", "other.example.net"))))
        engine.start()
        try {
            engine.attach(server("one", 1, one, 0x08080808, 6000))
            engine.attach(server("two", 2, two, 0x09090909, 7000))
            engine.attach(server("three", 3, Transport(), 0x07070707, 8000))
            engine.attachDirect(object : DirectPacketStack {
                override fun send(packet: ByteArray) = direct.add(packet)
                override fun close() = Unit
            }, 4)
            fun exchange(transport: Transport, ip: Int, port: Int, id: Int, name: String) {
                device.input.add(packet(0x0afe5302, 0x01010101, 1001, 53,
                    payload = dnsSet(id, false, emptyList(), name)))
                val query = codec.decode(transport.output.poll(2, TimeUnit.SECONDS), port)
                val wireId = DnsParser.parse(query.copyOfRange(28, query.size))!!.id
                val reply = packet(0x01010101, 0x0afe5302, 53, 1001,
                    payload = dnsSet(wireId, true, listOf(ip), name))
                transport.input.add(ReceivedDatagram(codec.encode(reply, port), ip, port))
            }
            exchange(one, 0x08080808, 6000, 7, "www.example.com")
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            uid.set(22)
            engine.detach("three", 3)
            val probe = packet(0x0afe5302, 0x07070707, 2000, 443)
            device.input.add(probe)
            assertContentEquals(probe, direct.poll(2, TimeUnit.SECONDS))
            exchange(two, 0x09090909, 7000, 8, "other.example.net")
            val fresh = device.output.poll(2, TimeUnit.SECONDS)!!
            assertTrue(DnsParser.parse(fresh.copyOfRange(28, fresh.size))!!.id == 8)
            release.countDown()
            awaitDnsStale(engine, 0)
            assertTrue(device.output.isEmpty() && engine.dnsCounters.completed == 1L)
            val unclaimed = packet(0x0afe5302, 0x08080808, 2001, 443)
            device.input.add(unclaimed)
            assertContentEquals(unclaimed, direct.poll(2, TimeUnit.SECONDS))
        } finally { release.countDown(); engine.close() }
    }

    @Test fun deniedPartitionsCannotUseDirectOrAnotherServer() {
        for (synthetic in listOf(false, true)) {
            val device = Device()
            val vpn = Transport()
            val direct = LinkedBlockingQueue<ByteArray>()
            val engine = MultiTunnelEngine(device, { if (it.sourcePort == 1001) 11 else 22 },
                mapOf(11 to null), "", { 1000 }, { _, _, _ -> }, { _, _ -> },
                rules = StaticIpv4RuleSet(listOf(StaticIpv4Rule("deny", "", Ipv4Interval.parse("9.9.9.9")))),
                domainRules = DomainRuleSet(listOf(DomainRule("parent", "vpn", "*.example.com", true),
                    DomainRule("deny", "", "www.example.com", true))),
                syntheticSlots = if (synthetic) SyntheticSlots { _, _ -> 1 } else null, allowDirect = true)
            engine.start()
            try {
                engine.attach(server("vpn", 1, vpn, 0x04040404, 6000))
                engine.attachDirect(object : DirectPacketStack {
                    override fun send(packet: ByteArray) = direct.add(packet)
                    override fun close() = Unit
                }, 2)
                device.input.add(packet(0x0afe5302, 0x08080808, 1001, 443))
                device.input.add(packet(0x0afe5302, 0x09090909, 1002, 443))
                device.input.add(packet(0x0afe5302, 0x01010101, 1003, 53, payload = dns(7, false)))
                val allowed = packet(0x0afe5302, 0x09090908, 1004, 443)
                device.input.add(allowed)
                assertContentEquals(allowed, direct.poll(2, TimeUnit.SECONDS))
                assertNull(direct.poll(150, TimeUnit.MILLISECONDS))
                assertNull(vpn.output.poll(100, TimeUnit.MILLISECONDS))
            } finally { engine.close() }
        }
    }

    @Test fun dnsRuleSelectionUsesSenderThenDomainAndLeavesUnruledQueryDirect() {
        val device = Device(); val one = Transport(); val two = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean = directPackets.add(packet)
            override fun close() = Unit
        }
        val engine = MultiTunnelEngine(device, { flow -> if (flow.sourcePort == 1001) 11 else 22 },
            mapOf(11 to "one"), "ignored", { 1000 }, { _, _, _ -> }, { _, _ -> },
            allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("rule", "two", "www.example.com"))))
        engine.start()
        try {
            engine.attach(server("one", 1, one, 0x08080808, 6000))
            engine.attach(server("two", 2, two, 0x09090909, 7000))
            engine.attachDirect(direct, 3)
            device.input.add(packet(0x0afe5302, 0x01010101, 1001, 53, payload = dns(7, false)))
            val appPrimary = codec.decode(one.output.poll(2, TimeUnit.SECONDS), 6000)
            assertNotNull(two.output.poll(2, TimeUnit.SECONDS))
            val appId = DnsParser.parse(appPrimary.copyOfRange(28, appPrimary.size))!!.id
            one.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302, 53,
                1001, payload = dns(appId, true, 0x08080808)), 6000), 0x08080808, 6000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            device.input.add(packet(0x0afe5302, 0x01010101, 1002, 53, payload = dns(7, false)))
            assertNotNull(one.output.poll(2, TimeUnit.SECONDS))
            val domainPrimary = codec.decode(two.output.poll(2, TimeUnit.SECONDS), 7000)
            val domainId = DnsParser.parse(domainPrimary.copyOfRange(28, domainPrimary.size))!!.id
            two.input.add(ReceivedDatagram(codec.encode(packet(0x01010101, 0x0afe5302, 53,
                1002, payload = dns(domainId, true, 0x09090909)), 7000), 0x09090909, 7000))
            assertNotNull(device.output.poll(2, TimeUnit.SECONDS))
            val unruled = packet(0x0afe5302, 0x01010101, 1003, 53,
                payload = dnsSet(8, false, emptyList(), "unruled.example.net"))
            device.input.add(unruled)
            assertContentEquals(unruled, directPackets.poll(2, TimeUnit.SECONDS))
            val directReply = packet(0x01010101, 0x0afe5302, 53, 1003,
                payload = dnsSet(8, true, listOf(0x07070707), "unruled.example.net"))
            engine.offerDirectResponse(3, directReply)
            assertContentEquals(directReply, device.output.poll(2, TimeUnit.SECONDS))
            assertNull(one.output.poll(100, TimeUnit.MILLISECONDS))
            assertNull(two.output.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun assignedApplicationDnsAndTrafficWinWhileBrowserUsesDirect() {
        val device = Device(); val app = Transport(); val rules = Transport()
        val directPackets = LinkedBlockingQueue<ByteArray>()
        val direct = object : DirectPacketStack {
            override fun send(packet: ByteArray): Boolean = directPackets.add(packet)
            override fun close() = Unit
        }
        val engine = MultiTunnelEngine(device, { flow -> if (flow.sourcePort == 1001 ||
            flow.sourcePort == 1002) 11 else 22 }, mapOf(11 to "app"), "app", { 1000 },
            { _, _, _ -> }, { _, _ -> },
            rules = StaticIpv4RuleSet(listOf(StaticIpv4Rule("ip", "rules", Ipv4Interval.parse("9.9.9.9")))),
            allowDirect = true,
            domainRules = DomainRuleSet(listOf(DomainRule("domain", "rules", "other.example"))))
        engine.start()
        try {
            engine.attach(server("app", 1, app, 0x04040404, 6000))
            engine.attach(server("rules", 2, rules, 0x05050505, 7000))
            engine.attachDirect(direct, 3)
            val appDns = packet(0x0afe5302, 0x01010101, 1001, 53,
                payload = dnsSet(7, false, emptyList(), "youtube.com"))
            val browserDns = packet(0x0afe5302, 0x01010101, 2001, 53,
                payload = dnsSet(8, false, emptyList(), "youtube.com"))
            device.input.add(appDns)
            assertNotNull(app.output.poll(2, TimeUnit.SECONDS))
            assertNotNull(rules.output.poll(2, TimeUnit.SECONDS)) // auxiliary observation
            device.input.add(browserDns)
            assertContentEquals(browserDns, directPackets.poll(2, TimeUnit.SECONDS))
            val appTraffic = packet(0x0afe5302, 0x09090909, 1002, 443)
            val browserTraffic = packet(0x0afe5302, 0x08080808, 2002, 443)
            val browserIpRule = packet(0x0afe5302, 0x09090909, 2003, 443)
            device.input.add(appTraffic)
            assertContentEquals(appTraffic, codec.decode(app.output.poll(2, TimeUnit.SECONDS), 6000))
            device.input.add(browserTraffic)
            assertContentEquals(browserTraffic, directPackets.poll(2, TimeUnit.SECONDS))
            device.input.add(browserIpRule)
            assertContentEquals(browserIpRule, codec.decode(rules.output.poll(2, TimeUnit.SECONDS), 7000))
            assertNull(directPackets.poll(100, TimeUnit.MILLISECONDS))
        } finally { engine.close() }
    }

    @Test fun fullFlowTableRejectsLateUdpReplyWithoutBlockingAnotherServer() {
        val device = Device()
        val a = Transport()
        val b = Transport()
        val engine = MultiTunnelEngine(device, ConnectionOwnerResolver { if (it.sourcePort == 20000) 22 else 11 },
            mapOf(11 to "a", 22 to "b"), "a", { 1000L }, { _, _, _ -> }, { _, _ -> })
        fun send(port: Int, transport: Transport, endpoint: Int): Int {
            device.input.add(packet(1, 2, port, 443))
            val sent = assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            return assertNotNull(Ipv4Packet.parse(codec.decode(sent, endpoint))).sourcePort
        }
        fun reply(transport: Transport, ip: Int, port: Int, marker: Int) {
            val bytes = packet(2, 1, 443, port, payload = byteArrayOf(marker.toByte()))
            transport.input.add(ReceivedDatagram(codec.encode(bytes, 6000 + ip), ip, 6000 + ip))
        }
        engine.start()
        try {
            engine.attach(server("a", 1, a, 1, 6001))
            engine.attach(server("b", 2, b, 2, 6002))
            repeat(4096) { assertEquals(10000 + it, send(10000 + it, a, 6001)) }
            assertEquals(20000, send(20000, b, 6002))
            val replacement = send(10000, a, 6001)
            assertTrue(replacement in 49152..65535)
            reply(a, 1, 10000, 1)
            reply(a, 1, replacement, 2)
            assertContentEquals(packet(2, 1, 443, 10000, payload = byteArrayOf(2)),
                device.output.poll(2, TimeUnit.SECONDS))
            reply(b, 2, 20000, 3)
            assertContentEquals(packet(2, 1, 443, 20000, payload = byteArrayOf(3)),
                device.output.poll(2, TimeUnit.SECONDS))
            assertEquals(0L, engine.inputDrops.queue)
        } finally { engine.close() }
    }

    @Test fun retiredUdpOverflowProtectsFirstPortUntilItsOriginalDeadline() {
        val clock = AtomicLong(1000)
        val device = Device()
        val transport = Transport()
        val engine = MultiTunnelEngine(device, ConnectionOwnerResolver { 11 }, mapOf(11 to "a"),
            "a", { clock.get() }, { _, _, _ -> }, { _, _ -> }, maxFlows = 1)
        fun wirePort(port: Int): Int {
            device.input.add(packet(1, 2, port, 443))
            val sent = assertNotNull(transport.output.poll(2, TimeUnit.SECONDS))
            return assertNotNull(Ipv4Packet.parse(codec.decode(sent, 6000))).sourcePort
        }
        engine.start()
        try {
            engine.attach(server("a", 1, transport, 1, 6000))
            // With one live pin each new tuple retires its predecessor after allocation.
            val first = 10000
            val second = first + 1
            repeat(8192) { assertEquals(first + it, wirePort(first + it)) }
            clock.addAndGet(119_999)
            val translated = wirePort(first) // 8191 retired before allocation.
            assertTrue(translated in 49152..65535)
            assertTrue(wirePort(second) in 49152..65535) // 8192 retired.
            // 8193 retired. The oldest tuple now relies on the overflow deadline.
            val afterOverflow = wirePort(first)
            assertTrue(afterOverflow in 49152..65535 && afterOverflow != translated)
            clock.incrementAndGet()
            // Rotate the live pin before checking the original tuple at exactly 120 s.
            assertEquals(second, wirePort(second))
            assertEquals(first, wirePort(first))
            assertEquals(0L, engine.inputDrops.queue)
        } finally { engine.close() }
    }
}
