package org.miga.core

import java.io.Closeable
import java.io.IOException
import java.util.WeakHashMap
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.Semaphore
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

// A worker may hand off one already admitted reply before it returns. Reserve
// only those slots, keeping the admission limit at 128 even during a handoff.
internal class OwnerWorkers(parallelism: Int) {
    private val pool = ThreadPoolExecutor(parallelism, parallelism, 10, TimeUnit.SECONDS,
        ArrayBlockingQueue<Runnable>(128 + parallelism)) { task -> Thread(task, "miga-owner") }
        .apply { allowCoreThreadTimeOut(true) }

    @Synchronized fun execute(task: Runnable) {
        if (pool.queue.size >= 128) throw RejectedExecutionException()
        pool.execute(task)
    }

    @Synchronized fun handoff(task: Runnable) {
        if (!pool.isShutdown) pool.execute(task)
    }

    @Synchronized fun shutdownNow() { pool.shutdownNow() }
}

fun interface ConnectionOwnerResolver { fun ownerUid(flow: FlowKey): Int }

interface DirectPacketStack : Closeable {
    /** Must use a bounded queue and return false when it cannot accept a packet. */
    fun send(packet: ByteArray): Boolean
}

data class DirectCounters(
    val sent: Long = 0,
    val received: Long = 0,
    val unavailable: Long = 0,
    val queueDrops: Long = 0,
    val ambiguousOwner: Long = 0,
    val serverUnavailable: Long = 0,
    val rejectedReplies: Long = 0,
)

data class ServerTransport(
    val profileId: String,
    val generation: Long,
    val transport: DatagramTransport,
    val codec: SessionCodec,
    val serverIp: Int,
)

/** One TUN reader and writer. UDP readers only enqueue tagged datagrams. */
class MultiTunnelEngine(
    private val device: PacketDevice,
    private val owner: ConnectionOwnerResolver,
    uidProfiles: Map<Int, String?>,
    private val dnsProfileId: String,
    private val clock: Clock,
    private val onStats: (String, Long, TunnelStats) -> Unit,
    private val onFailure: (String, Long) -> Unit,
    private val onFatal: () -> Unit = {},
    queueCapacity: Int = 128,
    private val maxFlows: Int = 4096,
    private val flowTtlMillis: Long = 120_000,
    private val rules: StaticIpv4RuleSet = StaticIpv4RuleSet(emptyList()),
    private val allowDirect: Boolean = false,
    domainRules: DomainRuleSet? = null,
    private val auxiliaryDnsTcp: ((DnsRouting.TcpQuery) -> Unit)? = null,
    private val fullProfileId: String? = null,
    private val packetClockNanos: () -> Long = System::nanoTime,
    private val exchangeEcho: ((DirectEcho) -> ByteArray?)? = null,
    private val udpObserver: ConnectionOwnerResolver? = null,
    syntheticSlots: SyntheticSlots? = null,
) : Closeable {
    init { require(queueCapacity > 0 && maxFlows > 0 && flowTtlMillis > 0) }

    private sealed interface Event {
        class Out(val bytes: ByteArray, val receivedAtNanos: Long, val receivedAtMillis: Long, val sequence: Long,
                  val policy: StaticRoutePolicy, val direct: DirectActive?, val servers: Map<String, ServerTransport>,
                  val network: Long, var expectedUid: Int? = null,
                  var oneShot: Pair<SyntheticDns.Zone, List<IpAddress>>? = null) : Event
        data class In(val id: String, val generation: Long, val datagram: ReceivedDatagram, val receivedAtNanos: Long) : Event
        data class DirectIn(val generation: Long, val bytes: ByteArray) : Event
        data class Resolved(val key: FlowKey, val request: Request, val uid: Int) : Event
        class DnsChecked(val token: Any, val decoded: Long, val uid: Int) : Event
        class Checked(val batch: ReplyBatch, val uid: Int) : Event
        data class Lookup(val query: DnsRouting.TcpQuery, val bytes: ByteArray) : Event
        data class EchoIn(val bytes: ByteArray) : Event
    }
    private data class Active(val server: ServerTransport, val reader: Thread)
    private data class DirectActive(val stack: DirectPacketStack, val generation: Long)
    private data class AuxiliaryPort(val profileId: String, val generation: Long, var observed: Boolean = false)
    private data class Pin(val id: String?, val generation: Long, var seen: Long, val uid: Int,
                           val syn: Long?, var checked: Long, var capturedThrough: Long, val actualIp: IpAddress? = null,
                           var wirePort: Int = 0, var socketClosed: Boolean = false)
    private class Request(val packet: Event.Out) {
        var tail = ArrayDeque<Event.Out>()
    }
    private data class ServerFlow(val id: String, val generation: Long, val wire: FlowKey)
    private class ReplyBatch(val key: FlowKey, val flow: ServerFlow, val pin: Pin, val started: Long) {
        val packets = ArrayList<Pair<ByteArray, Long>>()
    }
    private class Watch(val pin: Pin, val started: Long, var misses: Int = 0)
    private sealed interface Target {
        data class Server(val value: ServerTransport) : Target
        data class Direct(val value: DirectActive) : Target
    }
    private val lock = Any()
    private val active = mutableMapOf<String, Active>()
    private var capturedSequence = 0L
    private var serverSnapshot = emptyMap<String, ServerTransport>()
    private val deadReaders = mutableSetOf<String>()
    private var direct: DirectActive? = null
    @Volatile private var uidProfiles = uidProfiles.toMap()
    @Volatile private var routePolicy = StaticRoutePolicy(this.uidProfiles, rules)

    // Captured packets hold their immutable policy until they leave the queues.
    // Remember every intervening change (including A -> B -> A) only for those
    // snapshots, without keeping old policies or removed UIDs alive indefinitely.
    private val changedOwners = WeakHashMap<StaticRoutePolicy, MutableSet<Int>>()

    // Called under lock. A negative UID cannot prove independence from a change.
    private fun stale(event: Event.Out, uid: Int): Boolean =
        event.policy !== routePolicy && (uid < 0 || changedOwners[event.policy]?.contains(uid) != false)

    fun updateUidProfiles(profiles: Map<Int, String?>) = synchronized(lock) {
        val previous = uidProfiles
        if (previous != profiles) {
            val changed = (previous.keys + profiles.keys).filterTo(HashSet()) { uid ->
                previous[uid] != profiles[uid] || (uid in previous) != (uid in profiles)
            }
            changedOwners.values.forEach { it.addAll(changed) }
            changedOwners[routePolicy] = changed
            uidProfiles = profiles.toMap()
            routePolicy = StaticRoutePolicy(uidProfiles, rules)
            removePins { _, pin -> pin.uid in changed }
            dnsRouting.discardChangedOwners(previous, profiles)
            synthetic?.reset()
            lookups.clear()
            localDns.clear()
            unknown.clear()
        }
    }
    private val synthetic = syntheticSlots?.let { SyntheticDns(clock, it) }
    private val localDns = LocalDnsTcp(clock)
    private var dnsToken = 0L
    private var networkVersion = 0L
    private data class LookupRequest(val zone: SyntheticDns.Zone, val expires: Long,
                                     val client: LocalDnsTcp.Client?,
                                     val waiting: MutableList<Event.Out> = ArrayList())
    private val lookups = LinkedHashMap<Long, LookupRequest>()

    fun networkChanged(poolAvailable: Boolean) = synchronized(lock) {
        networkVersion++
        synthetic?.reset(poolAvailable)
        dnsRouting.clear()
        lookups.clear()
        localDns.clear()
        if (!poolAvailable) removePins { key, _ -> SyntheticPool.contains(key.destination) }
    }

    fun resetRouteDns(id: String, generation: Long, retireSockets: () -> Unit = {}) = synchronized(lock) {
        if (active[id]?.server?.generation != generation) return@synchronized
        discardRouteDns(id, generation)
        // Release the old sockets before another lookup can use the unchanged generation.
        retireSockets()
    }

    private fun discardRouteDns(id: String, generation: Long) {
        lookups.values.removeIf { request ->
            if (request.zone.profile != id || request.zone.generation != generation) false
            else {
                request.client?.let { localDns.cancel(it, ::writeLocal) }
                true
            }
        }
        synthetic?.discardRoute(id, generation)
        dnsRouting.detach(id, generation)
    }

    private val dnsRules = domainRules ?: DomainRuleSet(emptyList())
    private val dnsRouting = DnsRouting(clock, dnsRules, dnsProfileId)
    private val pins = LinkedHashMap<FlowKey, Pin>(16, .75f, true)
    private val wireToOriginal = HashMap<ServerFlow, FlowKey>()
    private val retiredUdp = LinkedHashMap<ServerFlow, Long>()
    private var overflowUntil: LongArray? = null
    private var nextUdpPort = 49152
    private val checking = mutableMapOf<ServerFlow, ReplyBatch>()
    // Workers hold only the token so detach releases the DNS packet immediately.
    private val checkingDns = mutableMapOf<Any, DnsRouting.PendingAnswer>()
    private var pendingReplies = 0
    private var evictedReplies = 0L
    private var detachedReplies = 0L
    // Evictions are a subset of inputDrops.queue. Detach cancellations are separate.
    internal data class ReplyCounters(val pending: Int, val evicted: Long, val detached: Long)
    internal val replyCounters get() = synchronized(lock) {
        ReplyCounters(pendingReplies, evictedReplies, detachedReplies)
    }
    private val watches = LinkedHashMap<FlowKey, Watch>()
    private val observerThread = udpObserver?.let {
        java.util.concurrent.ScheduledThreadPoolExecutor(1) { task -> Thread(task, "miga-udp-watch") }
    }
    private var scheduled = false
    private val unknown = LinkedHashMap<FlowKey, Long>(16, .75f, true)
    private val auxiliaryPorts = HashMap<Int, AuxiliaryPort>()
    private val retiredAuxiliaryPorts = LinkedHashMap<Int, Long>()
    private val queue = ArrayBlockingQueue<Event>(queueCapacity)
    // Lookup completions must not evict a TUN packet from a full data queue.
    private val completedOwners = ArrayBlockingQueue<Event>(128)
    private val available = Semaphore(0)

    private fun offerPacket(event: Event): Boolean {
        if (!queue.offer(event)) return false
        available.release()
        return true
    }

    // Only the packet worker owns pending requests and their per-flow FIFO.
    private val pendingOwners = HashMap<FlowKey, Request>()
    private var waitingPackets = 0
    // The OS-filtered single-UID path has just one possible application.
    // Mixed mode must let other applications progress while a lookup is blocked.
    private val ownerParallelism = if (!allowDirect && uidProfiles.size == 1) 1 else 3
    private val ownerWorkers = OwnerWorkers(ownerParallelism)
    private val echoWorkers = ThreadPoolExecutor(0, 8, 10, TimeUnit.SECONDS, SynchronousQueue()) {
        task -> Thread(task, "miga-direct-echo")
    }
    private val running = AtomicBoolean(false)
    private val queueDrops = AtomicLong()
    private val decodedAt = LongArray(1)
    private val submittedAt = LongArray(1)
    private var tunReader: Thread? = null
    private var worker: Thread? = null
    private val stats = mutableMapOf<String, TunnelStats>()
    private var unknownOwner = 0L
    private var directCounts = DirectCounters()
    private val malformedOutgoing = AtomicLong()
    private val oversizedOutgoing = AtomicLong()
    val inputDrops get() = InputDrops(queueDrops.get(), malformedOutgoing.get(), oversizedOutgoing.get())
    val unknownOwnerDrops: Long get() = synchronized(lock) { unknownOwner }
    val directCounters: DirectCounters get() = synchronized(lock) { directCounts }
    val dnsCounters: DnsCounters get() = dnsRouting?.counters ?: DnsCounters()

    /** Register before the OS TCP stack emits SYN through this VPN. */
    fun registerAuxiliaryDnsPort(port: Int, profile: String, generation: Long): Boolean = synchronized(lock) {
        if (!running.get() || port !in 1..65535 || auxiliaryPorts.size >= 32 ||
            port in auxiliaryPorts || active[profile]?.server?.generation != generation) false
        else {
            removePins { key, _ -> key.protocol == 6 && key.sourcePort == port &&
                key.destinationPort == 53 && key.destinationIp == DNS_ADDRESS }
            val key = FlowKey(6, IpAddress(VPN_ADDRESS), port, IpAddress(DNS_ADDRESS), 53)
            unknown.remove(key)
            dnsRouting.resetTcp(key)
            retiredAuxiliaryPorts.remove(port)
            auxiliaryPorts[port] = AuxiliaryPort(profile, generation)
            true
        }
    }

    fun unregisterAuxiliaryDnsPort(port: Int, profile: String, generation: Long) = synchronized(lock) {
        if (auxiliaryPorts[port]?.let { it.profileId == profile && it.generation == generation } == true)
            auxiliaryPorts.remove(port).also {
                removePin(FlowKey(6, IpAddress(VPN_ADDRESS), port, IpAddress(DNS_ADDRESS), 53))
                retireAuxiliaryPort(port)
            }
    }

    fun auxiliaryDnsPortObserved(port: Int, profile: String, generation: Long): Boolean =
        synchronized(lock) { auxiliaryPorts[port]?.let {
            it.profileId == profile && it.generation == generation && it.observed
        } == true }

    fun auxiliaryDnsAnswer(query: DnsRouting.TcpQuery, answer: ByteArray): Boolean =
        if (query.token < 0) offerPacket(Event.Lookup(query, answer))
        else dnsRouting?.auxiliaryTcpAnswer(query.token, query.profileId, query.generation, answer) ?: false

    fun start() {
        check(running.compareAndSet(false, true))
        worker = Thread(::process, "miga-multi-worker").also { it.start() }
        tunReader = Thread(::readTun, "miga-tun-reader").also { it.start() }
    }

    fun attach(server: ServerTransport) {
        check(running.get())
        val reader = Thread({ readUdp(server) }, "miga-udp-${server.profileId.take(8)}")
        synchronized(lock) {
            check(server.profileId !in active)
            active[server.profileId] = Active(server, reader)
            serverSnapshot = active.mapValues { it.value.server }
            stats[server.profileId] = TunnelStats()
            deadReaders.remove(server.profileId)
        }
        reader.start()
    }

    fun detach(id: String, generation: Long) {
        val old = synchronized(lock) {
            val current = active[id] ?: return
            if (current.server.generation != generation) return
            active.remove(id)
            queue.removeIf { it is Event.In && it.id == id && it.generation == generation }
            serverSnapshot = active.mapValues { it.value.server }
            deadReaders.remove(id)
            auxiliaryPorts.entries.removeIf {
                if (it.value.profileId == id && it.value.generation == generation) {
                    retireAuxiliaryPort(it.key); true
                } else false
            }
            discardRouteDns(id, generation)
            removePins { _, pin -> pin.id == id && pin.generation == generation }
            deferredChecks.removeAll { it.id == id && it.generation == generation }
            checking.values.removeAll { batch ->
                if (batch.flow.id != id || batch.flow.generation != generation) return@removeAll false
                pendingReplies -= batch.packets.size
                detachedReplies += batch.packets.size
                batch.packets.clear()
                true
            }
            checkingDns.values.removeAll {
                if (it.profile != id || it.generation != generation) return@removeAll false
                pendingReplies--
                detachedReplies++
                true
            }
            current
        }
        try { old.server.transport.close() }
        finally { if (old.reader !== Thread.currentThread()) old.reader.join(1_500) }
    }

    fun attachDirect(stack: DirectPacketStack, generation: Long) {
        check(allowDirect && running.get())
        synchronized(lock) {
            check(direct == null)
            direct = DirectActive(stack, generation)
        }
    }

    fun detachDirect(generation: Long) {
        val previous = synchronized(lock) {
            val current = direct ?: return
            if (current.generation != generation) return
            direct = null
            queue.removeIf { it is Event.DirectIn && it.generation == generation }
            removePins { _, pin -> pin.id == null }
            current
        }
        previous.stack.close()
    }

    fun offerDirectResponse(generation: Long, bytes: ByteArray) {
        synchronized(lock) {
            if (!running.get()) return
            if (direct?.generation != generation) {
                rejectDirectReply()
                return
            }
            if (!offerPacket(Event.DirectIn(generation, bytes))) {
                queueDrops.incrementAndGet()
                directCounts = directCounts.copy(queueDrops = directCounts.queueDrops + 1)
            }
        }
    }

    private fun readTun() {
        val receivedAt = LongArray(1)
        try {
            while (running.get()) {
                receivedAt[0] = Long.MIN_VALUE
                val bytes = device.read(receivedAt)
                if (bytes == null) { if (running.get()) onFatal(); break }
                val arrived = receivedAt[0].takeUnless { it == Long.MIN_VALUE } ?: packetClockNanos()
                val captured = clock.elapsedMillis()
                val event = synchronized(lock) {
                    Event.Out(bytes, arrived, captured, ++capturedSequence, routePolicy, direct, serverSnapshot, networkVersion)
                }
                if (!offerPacket(event)) queueDrops.incrementAndGet()
            }
        } catch (_: Exception) { if (running.get()) onFatal() }
    }

    private fun readUdp(server: ServerTransport) {
        var attempt = 0
        try {
            while (running.get()) {
                try {
                    val received = server.transport.receive()
                    if (received == null) break
                    attempt = 0
                    val arrived = received.receivedAtNanos ?: packetClockNanos()
                    synchronized(lock) {
                        if (active[server.profileId]?.server !== server) return
                        if (!offerPacket(Event.In(server.profileId, server.generation, received, arrived)))
                            queueDrops.incrementAndGet()
                    }
                } catch (_: Exception) {
                    if (++attempt > 3) break
                    try {
                        Thread.sleep(when (attempt) { 1 -> 100L; 2 -> 300L; else -> 600L })
                    } catch (_: InterruptedException) {
                        break
                    }
                }
            }
        } finally {
            val notify = synchronized(lock) {
                running.get() && active[server.profileId]?.server === server && deadReaders.add(server.profileId)
            }
            if (notify) onFailure(server.profileId, server.generation)
        }
    }

    fun readerAlive(id: String, generation: Long): Boolean =
        synchronized(lock) { active[id]?.server?.generation == generation && id !in deadReaders }

    private fun signalFailure(id: String, generation: Long) {
        val current = synchronized(lock) { running.get() && active[id]?.server?.generation == generation }
        if (current) onFailure(id, generation)
    }

    private fun process() {
        while (running.get()) {
            try { available.acquire() } catch (_: InterruptedException) { break }
            // Detach may have removed the event since the wakeup.
            val event = completedOwners.poll() ?: queue.poll() ?: continue
            if (!running.get()) break
            when (event) {
                is Event.Out -> outgoing(event)
                is Event.Resolved -> finishOwner(event)
                is Event.Checked -> finishReplies(event)
                is Event.DnsChecked -> {
                    val answer = synchronized(lock) {
                        checkingDns.remove(event.token)?.also { pendingReplies-- }
                    } ?: continue
                    decodedAt[0] = event.decoded
                    deliverDns(answer, event.uid)
                }
                is Event.Lookup -> completeLookup(event)
                is Event.In -> incoming(event)
                is Event.DirectIn -> incomingDirect(event)
                is Event.EchoIn -> {
                    try { device.write(event.bytes) } catch (_: Exception) { onFatal(); return }
                    synchronized(lock) { directCounts = directCounts.copy(received = directCounts.received + 1) }
                }
            }
        }
    }

    private fun directOther(bytes: ByteArray) {
        if (bytes.size >= 20) {
            val version = Ipv4Packet.u8(bytes, 0) ushr 4
            val protocol = Ipv4Packet.u8(bytes, if (version == 6) 6 else 9)
            val unsupported = when (version) {
                4 -> protocol != 1 && Ipv4Packet.u16(bytes, 2) == bytes.size
                6 -> protocol != 58 && Ipv4Packet.u16(bytes, 4) == bytes.size - 40
                else -> false
            }
            if (unsupported && protocol != 6 && protocol != 17) {
                synchronized(lock) { directCounts = directCounts.copy(unavailable = directCounts.unavailable + 1) }
                return
            }
        }
        val echo = DirectEcho.parse(bytes)
        if (echo == null) { malformedOutgoing.incrementAndGet(); return }
        val exchange = exchangeEcho
        // Android cannot identify an ICMP owner. A possible application assignment must fail closed.
        val directAllowed = allowDirect && fullProfileId == null &&
            uidProfiles.isEmpty() && routePolicy.decide(0, echo.destination) == RouteDecision.Direct &&
            dnsRouting?.lookup(echo.destination, null, synchronized(lock) {
                active.mapValues { it.value.server.generation }
            })?.let { it !is DnsRouting.Lookup.Match && it != DnsRouting.Lookup.Ambiguous } != false
        if (exchange == null || !directAllowed) {
            synchronized(lock) { directCounts = directCounts.copy(unavailable = directCounts.unavailable + 1) }
            return
        }
        try {
            echoWorkers.execute {
                if (!running.get()) return@execute
                val response = try { exchange(echo) } catch (_: Exception) { null }
                if (!running.get()) return@execute
                if (response == null) {
                    synchronized(lock) { directCounts = directCounts.copy(unavailable = directCounts.unavailable + 1) }
                    return@execute
                }
                val reply = echo.restore(response)
                if (reply == null) rejectDirectReply()
                else if (!offerPacket(Event.EchoIn(reply))) queueDrops.incrementAndGet()
            }
            synchronized(lock) { directCounts = directCounts.copy(sent = directCounts.sent + 1) }
        } catch (_: RejectedExecutionException) {
            synchronized(lock) { directCounts = directCounts.copy(queueDrops = directCounts.queueDrops + 1) }
        }
    }

    private fun resolveOwner(key: FlowKey, event: Event.Out) {
        val current = pendingOwners[key]
        // Reserve half the global budget for other keys during a single-flow burst.
        if (waitingPackets >= 128 || (current?.tail?.size ?: 0) >= 63) {
            queueDrops.incrementAndGet()
            return
        }
        if (current != null) {
            current.tail.addLast(event)
            waitingPackets++
            return
        }
        val request = Request(event)
        pendingOwners[key] = request
        waitingPackets++
        try {
            ownerWorkers.execute {
                val uid = try { owner.ownerUid(key) } catch (_: Exception) { -1 }
                if (running.get()) try {
                    completedOwners.put(Event.Resolved(key, request, uid))
                    available.release()
                } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
            }
        } catch (_: RejectedExecutionException) {
            pendingOwners.remove(key)
            waitingPackets--
            queueDrops.incrementAndGet()
        }
    }

    private fun finishOwner(result: Event.Resolved) {
        val request = result.request
        if (!pendingOwners.remove(result.key, request)) return
        waitingPackets -= 1 + request.tail.size
        val now = clock.elapsedMillis()
        if (now < request.packet.receivedAtMillis || now - request.packet.receivedAtMillis >= 1000) {
            queueDrops.addAndGet(1L + request.tail.size)
            return
        }
        if (synchronized(lock) { stale(request.packet, result.uid) }) {
            // A later lookup cannot establish who sent packets captured under
            // the invalidated assignment. Keep packets from newer policies.
            queueDrops.incrementAndGet()
            while (request.tail.firstOrNull()?.policy === request.packet.policy) {
                request.tail.removeFirst()
                queueDrops.incrementAndGet()
            }
        } else outgoing(request.packet, result)
        // A UID observation only covers the packet that started the lookup.
        // Hand the remaining FIFO to the next asynchronous request unchanged.
        while (request.tail.isNotEmpty()) {
            outgoing(request.tail.removeFirst())
            val next = pendingOwners[result.key] ?: continue
            next.tail = request.tail
            waitingPackets += request.tail.size
            break
        }
    }

    private fun outgoing(event: Event.Out, resolved: Event.Resolved? = null) {
        val bytes = event.bytes
        val now = clock.elapsedMillis()
        if (fullProfileId == null && (now < event.receivedAtMillis ||
                now - event.receivedAtMillis >= 1000)) {
            queueDrops.incrementAndGet()
            return
        }
        if (bytes.size > TunnelPacketLimits.MAX_INNER_PACKET) { oversizedOutgoing.incrementAndGet(); return }
        val packet = Ipv4Packet.parseOwned(bytes) ?: return directOther(bytes)
        val key = FlowKey.from(packet)
        if (fullProfileId != null && !PublicRoutes.isPublic(key.destination)) return
        if (SyntheticPool.contains(key.destination) && (synthetic == null || !synthetic.enabled)) return
        val syn = if (packet.protocol == 6 && bytes[packet.headerLength + 13].toInt() and 0x12 == 2)
            (Ipv4Packet.u16(bytes, packet.headerLength + 4).toLong() shl 16) or
                Ipv4Packet.u16(bytes, packet.headerLength + 6).toLong() else null
        val serviceDns = key.destinationIp == DNS_ADDRESS && key.destinationPort == 53
        val auxiliary = serviceDns && key.protocol == 6 && key.sourceIp == VPN_ADDRESS &&
            synchronized(lock) { key.sourcePort in auxiliaryPorts }
        if (fullProfileId == null && !auxiliary && resolved == null) {
            if (key in pendingOwners) return resolveOwner(key, event)
            val needsOwner = synchronized(lock) {
                val pin = livePin(key, now)
                if (syn != null && pin != null && pin.syn != syn) {
                    removePin(key)
                    if (serviceDns) dnsRouting.resetTcp(key)
                }
                if (unknown[key]?.let { now >= it && now - it < 50 } == true) return
                event.expectedUid != null || pin == null || (syn != null && syn != pin.syn) ||
                    // A platform socket observer can detect replacement even after
                    // the previous response in the same tick. Never call it on TUN.
                    (key.protocol == 17 && (udpObserver != null || serviceDns || now != pin.checked ||
                        (allowDirect && event.sequence <= pin.capturedThrough)))
            }
            if (needsOwner) return resolveOwner(key, event)
        }
        val uid = resolved?.uid ?: -1
        if (resolved != null) synchronized(lock) {
            if (stale(event, uid) || event.expectedUid?.let { it != uid } == true) {
                queueDrops.incrementAndGet()
                return
            }
            if (auxiliary) return
            if (uid < 0) {
                if (!serviceDns || key.protocol != 17) unknownOwner++
                unknown[key] = now
                if (unknown.size > 1024) unknown.remove(unknown.keys.first())
                return
            }
            unknown.remove(key)
            val pin = livePin(key, now)
            if (pin != null && pin.uid != uid) removePin(key)
            else if (pin != null) {
                pin.checked = event.receivedAtMillis
                pin.capturedThrough = capturedSequence
            }
        }
        if (synthetic != null && !auxiliary && fullProfileId == null && serviceDns &&
            packet.protocol == 6 && dnsRules.isNotEmpty()) {
            if (uid < 0 || uid in uidProfiles && uidProfiles[uid] == null) return
            synchronized(lock) {
                if (stale(event, uid) || event.network != networkVersion) return
                localDns.accept(packet, uid, ::writeLocal) { client, wire ->
                    val message = DnsParser.parse(wire) ?: return@accept
                    if (message.response || message.truncated) return@accept
                    val route = uidProfiles[uid] ?: dnsRules.routeFor(message.question.name)
                    if (route == "") return@accept
                    val id = route.orEmpty()
                    val generation = if (id.isEmpty()) direct?.generation else active[id]?.server?.generation
                    if (generation != null) lookup(SyntheticDns.Zone(message.question, id, generation), wire, client)
                }
            }
            return
        }
        if (fullProfileId == null && packet.protocol == 17 && key.destinationPort == 53 &&
            key.destinationIp == DNS_ADDRESS) {
            val wire = packet.bytes.copyOfRange(packet.headerLength + 8, packet.bytes.size)
            val message = DnsParser.parse(wire)
            if (message == null || message.response || message.truncated) return
            if (uid < 0 || uid in uidProfiles && uidProfiles[uid] == null) return
            dnsRouting.discardPreviousOwner(key, uid)
            val selected = uidProfiles[uid] ?: dnsRules.routeFor(message.question.name)
            if (selected == "") return
            if (selected == null) {
                val target = choose(key, now, uid, syn, resolved?.request?.packet)
                if (target is Target.Direct) {
                    val accepted = try { target.value.stack.send(bytes) } catch (_: Exception) { false }
                    synchronized(lock) { directCounts = directCounts.copy(
                        sent = directCounts.sent + if (accepted) 1 else 0,
                        queueDrops = directCounts.queueDrops + if (accepted) 0 else 1) }
                }
                return
            }
            val sends = synchronized(lock) {
                if (stale(event, uid) || event.network != networkVersion ||
                    event.servers[selected] !== active[selected]?.server) return
                val servers = if (synthetic != null || uidProfiles.isEmpty())
                    mapOf(selected to (active[selected]?.server?.generation ?: return))
                else active.mapValues { it.value.server.generation }
                dnsRouting.queryParsed(packet, servers, selected, wire, message, uid) ?: emptyList()
            }
            for (send in sends) {
                val server = synchronized(lock) { active[send.profileId]?.server?.takeIf { it.generation == send.generation } }
                    ?: continue
                try {
                    val port = server.codec.port
                    val encoded = server.codec.encode(send.packet, port)
                    if (encoded == null) { update(server.profileId, server.generation) { it.copy(encodeDrops = it.encodeDrops + 1) }; continue }
                    val delay = submitToTunnel(server, encoded, port, event.receivedAtNanos)
                    update(server.profileId, server.generation) { it.copy(sent = it.sent + 1,
                        outboundDelay = it.outboundDelay.record(delay),
                        unansweredSinceMillis = if (it.unansweredSinceMillis == 0L) now else it.unansweredSinceMillis) }
                } catch (_: Exception) { signalFailure(server.profileId, server.generation) }
            }
            return
        }
        val target = choose(key, now, uid, syn, resolved?.request?.packet) ?: return
        if (target is Target.Direct) {
            val accepted = try { target.value.stack.send(bytes) } catch (_: Exception) { false }
            synchronized(lock) {
                if (direct?.generation == target.value.generation) directCounts = directCounts.copy(
                    sent = directCounts.sent + if (accepted) 1 else 0,
                    queueDrops = directCounts.queueDrops + if (accepted) 0 else 1)
            }
            return
        }
        val server = (target as Target.Server).value
        // A selected IPv6 flow may only use the confirmed VPN session. Do not defer it
        // or retry on DIRECT while that session is unavailable or supports IPv4 only.
        if (packet.ipv6 && !server.codec.ipv6Ready) {
            update(server.profileId, server.generation) { it.copy(encodeDrops = it.encodeDrops + 1) }
            return
        }
        val maxMss = (TunnelPacketLimits.MAX_INNER_PACKET - packet.headerLength - packet.transportHeaderLength)
            .coerceAtMost(TunnelPacketLimits.TUNNEL_MAX_MSS)
        if (maxMss < 1) return
        val clamped = packet.clampMssForSend(maxMss) ?: return
        val pin = synchronized(lock) { pins[key] } ?: return
        val actualIp = pin.actualIp
        val translated = if (actualIp != null && actualIp != key.destination)
            PacketRewrite.address(packet.copy(bytes = clamped), actualIp, true) else clamped
        val payload = if (pin.wirePort != 0) wirePort(translated, packet.headerLength, pin.wirePort, source = true) else translated
        if (fullProfileId == null && packet.protocol == 6 && key.destinationPort == 53 && key.destinationIp == DNS_ADDRESS) {
            val generations = synchronized(lock) { active.mapValues { it.value.server.generation } }
            val observation = dnsRouting.observeTcpChecked(packet, true, server.generation,
                if (auxiliary || synthetic != null) emptyMap() else generations, server.profileId, applicationRule = true, auxiliary = auxiliary)
            if (observation?.accepted == false) return
            observation?.queries?.forEach {
                runCatching { auxiliaryDnsTcp?.invoke(it) }
            }
        }
        try {
            val port = server.codec.port
            val encoded = server.codec.encode(payload, port)
            if (encoded == null) {
                if (port == 0 && packet.protocol == 6 && server.transport.deferTcp(payload)) return
                update(server.profileId, server.generation) { it.copy(encodeDrops = it.encodeDrops + 1) }
                return
            }
            val delay = try {
                submitToTunnel(server, encoded, port, event.receivedAtNanos)
            } catch (error: IOException) {
                if (packet.protocol == 6) server.transport.deferTcp(payload)
                throw error
            }
            if (udpObserver != null && key.protocol == 17 && pin.uid >= 0) watch(key, pin, now)
            if (packet.protocol == 6 && packet.bytes[packet.headerLength + 13].toInt() and 2 != 0 &&
                key.destinationPort == 53 && key.destinationIp == DNS_ADDRESS &&
                key.sourceIp == VPN_ADDRESS) synchronized(lock) {
                auxiliaryPorts[key.sourcePort]?.takeIf {
                    it.profileId == server.profileId && it.generation == server.generation
                }?.observed = true
            }
            update(server.profileId, server.generation) { it.copy(sent = it.sent + 1,
                outboundDelay = it.outboundDelay.record(delay),
                unansweredSinceMillis = if (it.unansweredSinceMillis == 0L) now else it.unansweredSinceMillis) }
        } catch (_: Exception) { signalFailure(server.profileId, server.generation) }
    }

    private fun submitToTunnel(server: ServerTransport, packet: ByteArray, port: Int, receivedAtNanos: Long): Long {
        submittedAt[0] = packetClockNanos()
        server.transport.send(packet, port, submittedAt)
        return submittedAt[0] - receivedAtNanos
    }

    private fun submitToTun(packet: ByteArray): Long {
        submittedAt[0] = packetClockNanos()
        device.write(packet, submittedAt)
        return submittedAt[0] - decodedAt[0]
    }

    private fun choose(key: FlowKey, now: Long, uid: Int, syn: Long?, request: Event.Out?): Target? {
        synchronized(lock) {
            if (request != null && stale(request, uid)) return null
            livePin(key, now)?.let {
                it.seen = now
                return targetFor(it)
            }
            pruneExpiredPins(now)
        }
        if (syn == null && key.protocol == 6 && key.sourceIp == VPN_ADDRESS && key.destinationIp == DNS_ADDRESS &&
            key.destinationPort == 53 && synchronized(lock) {
                retiredAuxiliaryPorts[key.sourcePort]?.let { now < it } == true
            }) return null
        var mappedIp: IpAddress? = null
        val auxiliary = if (key.protocol == 6 && key.destinationPort == 53 &&
            key.destinationIp == DNS_ADDRESS && key.sourceIp == VPN_ADDRESS)
            synchronized(lock) { auxiliaryPorts[key.sourcePort] } else null
        val decision = if (fullProfileId != null) RouteDecision.Server(fullProfileId)
            else if (auxiliary != null) RouteDecision.Server(auxiliary.profileId)
            else if (key.destinationPort == 53 && key.destinationIp == DNS_ADDRESS) {
                when {
                    uid < 0 -> RouteDecision.UnknownOwner
                    uid in uidProfiles -> uidProfiles[uid]?.let(RouteDecision::Server)
                        ?: RouteDecision.AmbiguousOwner
                    // The domain is unknown at TCP SYN. Without an application assignment,
                    // a domain rule cannot safely select this connection's server.
                    key.protocol == 6 && dnsRules.isNotEmpty() -> RouteDecision.AmbiguousDns
                    else -> RouteDecision.Direct
                }
            } else if (synthetic != null && SyntheticPool.contains(key.destination)) {
                if (uid < 0 || key.protocol == 6 && syn == null) return null
                val binding = synthetic.binding(key.destination) ?: return null
                val profile = if (uid in uidProfiles) uidProfiles[uid] else dnsRules.profileFor(binding.question.name)
                if (profile == null) return null
                synchronized(lock) {
                    val server = active[profile]?.server ?: return null
                    if (request == null || request.network != networkVersion || request.servers[profile] !== server ||
                        stale(request, uid)) return null
                    val generation = server.generation
                    val zone = SyntheticDns.Zone(binding.question, profile, generation)
                    val fresh = request.oneShot?.takeIf { it.first == zone }?.second
                    mappedIp = fresh?.get(binding.index % fresh.size) ?: synthetic.actual(zone, binding.index)
                    if (fresh == null) synthetic.refresh(zone) { lookup(zone, it, null) }
                    if (mappedIp == null) {
                        val pending = lookups.values.lastOrNull { it.client == null && it.zone == zone }
                        if (pending != null && pending.waiting.size < 8 && request.expectedUid == null) {
                            request.expectedUid = uid
                            pending.waiting.add(request)
                        }
                        return null
                    }
                }
                RouteDecision.Server(profile)
            } else if (synthetic != null) routePolicy.decide(uid, key.destination)
            else {
                val basic = routePolicy.decide(uid, key.destination)
                val lookup = when (basic) {
                    is RouteDecision.Server -> if (uid in uidProfiles) dnsRouting?.lookup(key.destination, basic.profileId,
                        synchronized(lock) { active.mapValues { it.value.server.generation } }) else null
                    RouteDecision.Direct -> dnsRouting?.lookup(key.destination, null,
                        synchronized(lock) { active.mapValues { it.value.server.generation } })
                    else -> null
                }
                when (lookup) {
                    is DnsRouting.Lookup.Match -> { mappedIp = lookup.actualIp
                        if (basic == RouteDecision.Direct) RouteDecision.Server(lookup.profileId) else basic }
                    DnsRouting.Lookup.Ambiguous -> if (basic is RouteDecision.Server) basic
                        else RouteDecision.AmbiguousDns
                    else -> basic
                }
            }
        return synchronized(lock) {
            if (request != null && (stale(request, uid) ||
                mappedIp != null && request.network != networkVersion)) return@synchronized null
            livePin(key, now)?.let { return@synchronized targetFor(it) }
            val target = when (decision) {
                is RouteDecision.Server -> active[decision.profileId]?.server?.takeIf {
                    auxiliary == null || it.generation == auxiliary.generation
                }?.let(Target::Server).also {
                    if (it == null) directCounts = directCounts.copy(serverUnavailable = directCounts.serverUnavailable + 1)
                }
                RouteDecision.Direct -> if (allowDirect) direct?.let(Target::Direct).also {
                    if (it == null) directCounts = directCounts.copy(unavailable = directCounts.unavailable + 1)
                } else {
                    unknownOwner++
                    null
                }
                RouteDecision.UnknownOwner, RouteDecision.AmbiguousOwner, RouteDecision.AmbiguousDns -> {
                    unknownOwner++
                    if (decision == RouteDecision.AmbiguousOwner)
                        directCounts = directCounts.copy(ambiguousOwner = directCounts.ambiguousOwner + 1)
                    null
                }
            }
            if (target != null) {
                if (request != null && when (target) {
                    is Target.Direct -> request.direct !== target.value
                    is Target.Server -> request.servers[target.value.profileId] !== target.value
                }) return@synchronized null
                if (request == null && fullProfileId == null && auxiliary == null) return@synchronized null
                val pin = when (target) {
                    is Target.Server -> Pin(target.value.profileId, target.value.generation, now, uid, syn, request?.receivedAtMillis ?: now, capturedSequence, mappedIp)
                    is Target.Direct -> Pin(null, target.value.generation, now, uid, syn, request?.receivedAtMillis ?: now, capturedSequence)
                }
                if (pin.id != null && uid >= 0 && (key.protocol == 17 || synthetic != null && mappedIp != null) && !allocatePort(key, pin, now))
                    return@synchronized null
                val wire = serverFlow(key, pin)
                if (wire != null) {
                    val previous = wireToOriginal[wire]
                    if (previous != null && previous != key && livePin(previous, now) != null)
                        return@synchronized null
                    wireToOriginal[wire] = key
                }
                pins[key] = pin
                if (pins.size > maxFlows) removePin(pins.keys.first())
            }
            target
        }
    }

    private fun targetFor(pin: Pin): Target? = if (pin.id == null)
        direct?.takeIf { it.generation == pin.generation }?.let(Target::Direct)
    else active[pin.id]?.server?.takeIf { it.generation == pin.generation }?.let(Target::Server)

    private fun incomingDirect(event: Event.DirectIn) {
        if (event.bytes.isEmpty() || event.bytes.size > TunnelPacketLimits.MAX_INNER_PACKET) {
            rejectDirectReply(); return
        }
        val packet = Ipv4Packet.parse(event.bytes) ?: run { rejectDirectReply(); return }
        val key = FlowKey.from(packet).reverse()
        val now = clock.elapsedMillis()
        val owned = synchronized(lock) {
            val pin = livePin(key, now)
            if (direct?.generation != event.generation || pin == null || pin.id != null ||
                pin.generation != event.generation) false
            else { pin.seen = now; true }
        }
        if (!owned) { rejectDirectReply(); return }
        try { device.write(event.bytes) }
        catch (_: Exception) { onFatal(); return }
        synchronized(lock) {
            if (direct?.generation == event.generation)
                directCounts = directCounts.copy(received = directCounts.received + 1)
        }
    }

    private fun rejectDirectReply() = synchronized(lock) {
        directCounts = directCounts.copy(rejectedReplies = directCounts.rejectedReplies + 1)
    }

    // Every queued check owns a slot in pendingReplies. Keep a worker available
    // for another profile or an outgoing packet whose owner is still unknown.
    private class ReplyCheck(val id: String, val generation: Long, val batch: ReplyBatch?, val dnsToken: Any?, val run: () -> Unit)
    private val deferredChecks = ArrayDeque<ReplyCheck>()
    private val activeChecks = mutableMapOf<Pair<String, Long>, Int>()

    private fun scheduleCheck(id: String, generation: Long, batch: ReplyBatch?, dnsToken: Any? = null, run: () -> Unit) {
        synchronized(lock) {
            if (active[id]?.server?.generation != generation) return
            val check = ReplyCheck(id, generation, batch, dnsToken, run)
            if (ownerParallelism == 1) {
                ownerWorkers.execute { performCheck(check) }
                return
            }
            val session = id to generation
            val count = activeChecks[session] ?: 0
            if (count >= ownerParallelism - 1) {
                deferredChecks.addLast(check)
                return
            }
            ownerWorkers.execute { runChecks(check) }
            activeChecks[session] = count + 1
        }
    }

    private fun performCheck(check: ReplyCheck) {
        if (synchronized(lock) { active[check.id]?.server?.generation == check.generation }) check.run()
    }

    private fun runChecks(current: ReplyCheck) {
        performCheck(current)
        val next = synchronized(lock) {
            val pending = deferredChecks.firstOrNull { it.id == current.id && it.generation == current.generation }
            if (pending == null) {
                val session = current.id to current.generation
                val remaining = activeChecks.getValue(session) - 1
                if (remaining == 0) activeChecks.remove(session) else activeChecks[session] = remaining
                return
            }
            deferredChecks.remove(pending)
            pending
        }
        ownerWorkers.handoff { runChecks(next) }
    }

    // Called under lock. Rebalance only on saturation. Keep running checks intact.
    // Prefer dropping duplicate packets, then deferred singletons, then deferred DNS.
    private fun reserveReply(id: String): Boolean {
        if (pendingReplies >= 128) {
            queueDrops.incrementAndGet()
            val totals = mutableMapOf<String, Int>()
            for (batch in checking.values) {
                val profile = batch.flow.id
                totals[profile] = (totals[profile] ?: 0) + batch.packets.size
            }
            for (answer in checkingDns.values) {
                totals[answer.profile] = (totals[answer.profile] ?: 0) + 1
            }
            val minimum = (totals[id] ?: 0) + 2
            var donor: ReplyBatch? = null
            var best = minimum
            for (batch in checking.values) {
                if (batch.packets.size < 2) continue
                val count = totals.getValue(batch.flow.id)
                if (count > best || count == best && batch.packets.size > (donor?.packets?.size ?: 0)) {
                    donor = batch
                    best = count
                }
            }
            val largest = donor
            if (largest != null) {
                largest.packets.removeAt(largest.packets.lastIndex)
            } else {
                // A full queue can also consist entirely of one-packet flows.
                val victim = deferredChecks.lastOrNull {
                    it.batch?.packets?.size == 1 && (totals[it.id] ?: 0) >= minimum
                } ?: deferredChecks.lastOrNull {
                    it.dnsToken != null && (totals[it.id] ?: 0) >= minimum
                } ?: return false
                deferredChecks.remove(victim)
                val batch = victim.batch
                if (batch != null) checking.remove(batch.flow, batch)
                else checkingDns.remove(checkNotNull(victim.dnsToken))
            }
            evictedReplies++
        } else pendingReplies++
        return true
    }

    private fun checkDnsOwner(answer: DnsRouting.PendingAnswer, decoded: Long, observer: ConnectionOwnerResolver) {
        val token = Any()
        val key = answer.key
        synchronized(lock) {
            if (active[answer.profile]?.server?.generation != answer.generation || !reserveReply(answer.profile)) return
            checkingDns[token] = answer
        }
        try {
            scheduleCheck(answer.profile, answer.generation, null, token) {
                val uid = try { observer.ownerUid(key) } catch (_: Exception) { -1 }
                if (running.get()) try {
                    completedOwners.put(Event.DnsChecked(token, decoded, uid))
                    available.release()
                } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
            }
        } catch (_: RejectedExecutionException) {
            synchronized(lock) { if (checkingDns.remove(token) != null) pendingReplies-- }
            queueDrops.incrementAndGet()
        }
    }

    private fun writeLocal(bytes: ByteArray) {
        try { submitToTun(bytes) } catch (_: Exception) { onFatal() }
    }

    private fun lookup(zone: SyntheticDns.Zone, wire: ByteArray, client: LocalDnsTcp.Client?) {
        val now = clock.elapsedMillis()
        lookups.entries.removeIf { now >= it.value.expires }
        if (lookups.size >= 32) return
        val token = --dnsToken
        lookups[token] = LookupRequest(zone, now + 10_000, client)
        auxiliaryDnsTcp?.invoke(DnsRouting.TcpQuery(token, zone.profile, zone.generation, wire))
    }

    private fun completeLookup(event: Event.Lookup) {
        val dns = DnsParser.parse(event.bytes) ?: return
        val query = event.query
        if (!dns.response || dns.id != Ipv4Packet.u16(query.message, 0)) return
        synchronized(lock) {
            val request = lookups.remove(query.token) ?: return
            val zone = request.zone
            val server = active[zone.profile]?.server
            if (clock.elapsedMillis() >= request.expires || zone.question != dns.question ||
                (if (zone.profile.isEmpty()) direct?.generation else server?.generation) != zone.generation) return
            if (request.client == null) {
                val now = clock.elapsedMillis()
                val ips = synthetic?.remember(zone, dns, now) ?: return
                // A zero-TTL response is usable by the waiting requests only.
                if (ips.isNotEmpty()) request.waiting.forEach {
                    if (dns.addresses.any { address -> address.ttl == 0L }) it.oneShot = zone to ips
                    if (now - it.receivedAtMillis in 0 until 1000 && !offerPacket(it)) queueDrops.incrementAndGet()
                }
                return
            }
            val bytes = if (dnsRules.profileFor(dns.question.name) == null) event.bytes else
                synthetic?.present(zone, dns, clock.elapsedMillis(), dns.id,
                    server?.codec?.ipv6Ready == true, DnsParser.MAX_BYTES) ?: return
            localDns.reply(request.client, bytes, ::writeLocal)
        }
    }

    private fun deliverDns(answer: DnsRouting.PendingAnswer, uid: Int?) {
        val result = if (synthetic == null) dnsRouting.finishAnswer(answer, uid)
        else synchronized(lock) {
            val server = active[answer.profile]?.server?.takeIf { it.generation == answer.generation } ?: return
            dnsRouting.finishAnswer(answer, uid) { id ->
                val q = answer.dns.question
                if (dnsRules.profileFor(q.name) == null) PacketRewrite.dnsId(answer.packet, id)
                else {
                    val message = synthetic.present(SyntheticDns.Zone(q, answer.profile, answer.generation),
                        answer.dns, answer.received, id, server.codec.ipv6Ready, 512)
                    val offset = answer.packet.headerLength
                    answer.packet.bytes.copyOf(offset + 8 + message.size).also {
                        message.copyInto(it, offset + 8)
                        Ipv4Packet.put16(it, 2, it.size)
                        Ipv4Packet.put16(it, offset + 4, 8 + message.size)
                        Checksum.writeIpv4(it, offset)
                        Checksum.writeTransport(it, offset, 17)
                    }
                }
            }
        }
        if (!result.accepted && uid != null) {
            update(answer.profile, answer.generation) { it.copy(unknownFlow = it.unknownFlow + 1) }
            return
        }
        val bytes = result.packet ?: return
        val delay = try { submitToTun(bytes) } catch (_: Exception) { onFatal(); return }
        update(answer.profile, answer.generation) { stat -> stat.copy(received = stat.received + 1,
            inboundDelay = stat.inboundDelay.record(delay),
            lastReplyMillis = clock.elapsedMillis(), unansweredSinceMillis = 0) }
    }

    private fun incoming(event: Event.In) {
        val server = synchronized(lock) { active[event.id]?.server?.takeIf { it.generation == event.generation } } ?: return
        val datagram = event.datagram
        if (datagram.sourceIp != server.serverIp || datagram.sourcePort != server.codec.port) {
            update(event.id, event.generation) { it.copy(unknownEndpoint = it.unknownEndpoint + 1) }; return
        }
        if (datagram.bytes.isEmpty() || datagram.bytes.size > 65507) {
            update(event.id, event.generation) { it.copy(oversized = it.oversized + 1) }; return
        }
        decodedAt[0] = event.receivedAtNanos
        val decoded = server.codec.decode(datagram.bytes, datagram.sourcePort, decodedAt) ?: return
        val packet = Ipv4Packet.parse(decoded)
        if (packet == null) { update(event.id, event.generation) { it.copy(malformed = it.malformed + 1) }; return }
        if (fullProfileId == null && packet.protocol == 17 && packet.sourcePort == 53 &&
            FlowKey.from(packet).sourceIp == DNS_ADDRESS) {
            val answer = dnsRouting.prepareAnswer(packet, event.id, event.generation) ?: return
            if (udpObserver == null) deliverDns(answer, null)
            else checkDnsOwner(answer, decodedAt[0], udpObserver)
            return
        }
        val wireKey = FlowKey.from(packet).reverse()
        val flow = ServerFlow(event.id, event.generation, wireKey)
        val now = clock.elapsedMillis()
        val key = synchronized(lock) {
            wireToOriginal[flow]?.takeIf { livePin(it, now) != null }
        }
        if (key == null) { update(event.id, event.generation) { it.copy(unknownFlow = it.unknownFlow + 1) }; return }
        val maxMss = (TunnelPacketLimits.MAX_INNER_PACKET - packet.headerLength - packet.transportHeaderLength)
            .coerceAtMost(TunnelPacketLimits.TUNNEL_MAX_MSS)
        val clamped = if (maxMss > 0) packet.clampMssForSend(maxMss) else null
        if (clamped == null) { update(event.id, event.generation) { it.copy(malformed = it.malformed + 1) }; return }
        val translated = if (key.destination != wireKey.destination)
            PacketRewrite.address(packet.copy(bytes = clamped), key.destination, false) else clamped
        val payload = if (key.sourcePort != wireKey.sourcePort)
            wirePort(translated, packet.headerLength, key.sourcePort, source = false) else translated
        if (udpObserver != null && fullProfileId == null && key.protocol == 17) {
            checkReply(flow, key, payload, now, udpObserver)
            return
        }
        val stillOwned = synchronized(lock) {
            val pin = livePin(key, now)
            if (active[event.id]?.server?.generation != event.generation || pin == null ||
                wireToOriginal[flow] != key) false
            else { pin.seen = now; true }
        }
        if (!stillOwned) return
        if (fullProfileId == null && packet.protocol == 6 && key.destinationPort == 53 && key.destinationIp == DNS_ADDRESS) {
            if (!dnsRouting.observeTcpChecked(packet, false, event.generation,
                primary = event.id).accepted) return
        }
        val delay = try { submitToTun(payload) }
        catch (_: Exception) { onFatal(); return }
        update(event.id, event.generation) { it.copy(received = it.received + 1,
            inboundDelay = it.inboundDelay.record(delay), lastReplyMillis = now, unansweredSinceMillis = 0) }
    }

    private fun update(id: String, generation: Long, change: (TunnelStats) -> TunnelStats) {
        val next = synchronized(lock) {
            if (active[id]?.server?.generation != generation) return@synchronized null
            val updated = change(stats[id] ?: TunnelStats())
            stats[id] = updated
            updated
        } ?: return
        onStats(id, generation, next)
    }

    private fun serverFlow(key: FlowKey, pin: Pin): ServerFlow? = pin.id?.let {
        val address = pin.actualIp
        val wire = if (address != null && address != key.destination) key.copy(destination = address) else key
        ServerFlow(it, pin.generation, if (pin.wirePort == 0) wire else wire.copy(sourcePort = pin.wirePort))
    }

    // Only validated TCP and UDP packets reach this point. Recompute the
    // transport checksum over the final address and port in either family.
    private fun wirePort(bytes: ByteArray, header: Int, port: Int, source: Boolean): ByteArray = bytes.copyOf().also {
        Ipv4Packet.put16(it, if (source) header else header + 2, port)
        Checksum.writeTransport(it, header, Ipv4Packet.u8(it, if (Ipv4Packet.u8(it, 0) ushr 4 == 6) 6 else 9))
    }

    private fun allocatePort(key: FlowKey, pin: Pin, now: Long): Boolean {
        val expired = retiredUdp.entries.iterator()
        while (expired.hasNext() && expired.next().value <= now) expired.remove()
        val original = serverFlow(key, pin) ?: return false
        if (availablePort(original, now)) return true
        // A replacement socket must not inherit a live or recently retired
        // reverse tuple. Keep one translation for its entire lifetime.
        repeat(16384) {
            val port = nextUdpPort
            nextUdpPort = if (port == 65535) 49152 else port + 1
            val candidate = original.copy(wire = original.wire.copy(sourcePort = port))
            if (availablePort(candidate, now)) {
                pin.wirePort = port
                return true
            }
        }
        return false
    }

    private fun availablePort(flow: ServerFlow, now: Long): Boolean {
        if (flow in wireToOriginal || flow in checking) return false
        // A replacement connection to the same profile can reuse an external address.
        val key = flow.copy(generation = 0)
        return key !in retiredUdp && (overflowUntil?.get(key.hashCode() and 65535) ?: 0) <= now
    }

    private fun releaseWire(key: FlowKey, pin: Pin) {
        val flow = serverFlow(key, pin) ?: return
        wireToOriginal.remove(flow)
        if (key.protocol != 17 && (synthetic == null || pin.actualIp == null) || pin.uid < 0) return
        watches.remove(key)
        retiredUdp[flow.copy(generation = 0)] = clock.elapsedMillis() + 120_000
        if (retiredUdp.size > 8192) {
            // On overflow retain the deadline in a bounded table. A hash collision
            // can require another port but cannot release an old port too early.
            val oldest = retiredUdp.keys.first()
            val deadlines = overflowUntil ?: LongArray(65536).also { overflowUntil = it }
            val slot = oldest.hashCode() and 65535
            deadlines[slot] = maxOf(deadlines[slot], retiredUdp.remove(oldest)!!)
        }
    }

    // Android exposes the UID but no socket cookie. Check for an observable
    // gap while waiting for a response, never rotating a live port on a timer.
    private fun watch(key: FlowKey, pin: Pin, now: Long) = synchronized(lock) {
        if (!running.get() || pins[key] !== pin) return@synchronized
        if (key !in watches && watches.size >= 64) return@synchronized
        watches[key] = Watch(pin, now)
        if (!scheduled) scheduleWatch()
    }

    private fun scheduleWatch() {
        if (watches.isEmpty() || !running.get()) { scheduled = false; return }
        scheduled = true
        observerThread?.schedule(::observeSockets, 100, TimeUnit.MILLISECONDS)
    }

    private fun observeSockets() {
        val samples = synchronized(lock) { watches.entries.take(8).map { it.key to it.value } }
        for ((key, watch) in samples) {
            if (!running.get()) return
            val uid = try { udpObserver?.ownerUid(key) } catch (_: Exception) { null }
            synchronized(lock) {
                if (watches[key] !== watch) return@synchronized
                watches.remove(key)
                if (uid == -1) watch.misses++ else watch.misses = 0
                if (watch.misses >= 2 || (uid != null && uid >= 0 && uid != watch.pin.uid)) {
                    // Only the packet worker retires a flow. An observation that
                    // races a newer send cannot invalidate its replacement.
                    watch.pin.socketClosed = true
                } else if (clock.elapsedMillis() - watch.started in 0 until 5000L) {
                    watches[key] = watch
                }
            }
        }
        synchronized(lock) { scheduleWatch() }
    }

    // Coalesce a bounded burst into one asynchronous owner check. The packet
    // worker alone consumes the batch and writes accepted replies to the TUN.
    private fun checkReply(flow: ServerFlow, key: FlowKey, bytes: ByteArray, now: Long, observer: ConnectionOwnerResolver) {
        val batch = synchronized(lock) {
            val pin = pins[key] ?: return
            if (wireToOriginal[flow] != key) return
            val pending = checking[flow]
            if ((pending?.packets?.size ?: 0) >= 64) {
                queueDrops.incrementAndGet()
                return
            }
            if (!reserveReply(flow.id)) return
            if (pending != null) {
                pending.packets.add(bytes to decodedAt[0])
                return
            }
            ReplyBatch(key, flow, pin, now).also {
                it.packets.add(bytes to decodedAt[0])
                checking[flow] = it
            }
        }
        try {
            scheduleCheck(flow.id, flow.generation, batch) {
                val uid = try { observer.ownerUid(key) } catch (_: Exception) { -1 }
                if (running.get()) try {
                    completedOwners.put(Event.Checked(batch, uid))
                    available.release()
                } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
            }
        } catch (_: RejectedExecutionException) {
            synchronized(lock) { if (checking.remove(flow, batch)) pendingReplies-- }
            queueDrops.incrementAndGet()
        }
    }

    private fun finishReplies(result: Event.Checked) {
        val batch = result.batch
        val flow = batch.flow
        val now = clock.elapsedMillis()
        val accepted = synchronized(lock) {
            if (!checking.remove(flow, batch)) return
            pendingReplies -= batch.packets.size
            val pin = livePin(batch.key, now)
            if (pin !== batch.pin || wireToOriginal[flow] != batch.key || now - batch.started !in 0 until 1000L) false
            else if (pin.uid != result.uid) {
                if (result.uid >= 0) removePin(batch.key)
                false
            } else {
                watches.remove(batch.key)
                pin.seen = now
                true
            }
        }
        if (!accepted) {
            update(flow.id, flow.generation) { it.copy(unknownFlow = it.unknownFlow + batch.packets.size) }
            return
        }
        for ((payload, received) in batch.packets) {
            if (!running.get() || synchronized(lock) { batch.pin.socketClosed || pins[batch.key] !== batch.pin }) return
            decodedAt[0] = received
            val delay = try { submitToTun(payload) } catch (_: Exception) { onFatal(); return }
            update(flow.id, flow.generation) { it.copy(received = it.received + 1,
                inboundDelay = it.inboundDelay.record(delay), lastReplyMillis = now, unansweredSinceMillis = 0) }
        }
    }

    private fun removePin(key: FlowKey) {
        val pin = pins.remove(key) ?: return
        releaseWire(key, pin)
    }

    private fun removePins(predicate: (FlowKey, Pin) -> Boolean) {
        val iterator = pins.entries.iterator()
        while (iterator.hasNext()) {
            val (key, pin) = iterator.next()
            if (predicate(key, pin)) {
                releaseWire(key, pin)
                iterator.remove()
            }
        }
    }

    private fun expired(pin: Pin, now: Long): Boolean =
        pin.socketClosed || now < pin.seen || now - pin.seen >=
            if (synthetic != null && pin.syn != null && pin.actualIp != null) maxOf(flowTtlMillis, 7_200_000L)
            else flowTtlMillis

    private fun livePin(key: FlowKey, now: Long): Pin? {
        val pin = pins[key] ?: return null
        if (!expired(pin, now)) return pin
        removePin(key)
        return null
    }

    private fun pruneExpiredPins(now: Long) {
        val iterator = pins.entries.iterator()
        repeat(8) {
            if (!iterator.hasNext()) return
            val (key, pin) = iterator.next()
            if (!expired(pin, now)) return
            releaseWire(key, pin)
            iterator.remove()
        }
    }

    private fun retireAuxiliaryPort(port: Int) {
        retiredAuxiliaryPorts[port] = clock.elapsedMillis() + 30_000
        if (retiredAuxiliaryPorts.size > 128) retiredAuxiliaryPorts.remove(retiredAuxiliaryPorts.keys.first())
    }

    override fun close() {
        if (!running.compareAndSet(true, false)) return
        val (old, oldDirect) = synchronized(lock) {
            val servers = active.values.toList()
            val stack = direct
            deferredChecks.clear()
            active.clear(); serverSnapshot = emptyMap(); direct = null; pins.clear(); wireToOriginal.clear(); unknown.clear()
            auxiliaryPorts.clear(); retiredAuxiliaryPorts.clear()
            watches.clear(); retiredUdp.clear(); overflowUntil = null
            dnsRouting?.clear()
            servers to stack
        }
        observerThread?.shutdownNow()
        ownerWorkers.shutdownNow()
        echoWorkers.shutdownNow()
        val errors = mutableListOf<Throwable>()
        runCatching { check(echoWorkers.awaitTermination(1_000, TimeUnit.MILLISECONDS)) }.onFailure(errors::add)
        old.forEach { runCatching { it.server.transport.close() }.onFailure(errors::add) }
        runCatching { oldDirect?.stack?.close() }.onFailure(errors::add)
        runCatching { device.close() }.onFailure(errors::add)
        worker?.interrupt()
        (old.map { it.reader } + listOfNotNull(tunReader, worker)).forEach {
            if (it !== Thread.currentThread()) runCatching {
                it.join(1_500)
                check(!it.isAlive) { "VPN packet thread did not finish" }
            }.onFailure(errors::add)
        }
        queue.clear()
        completedOwners.clear()
        if (worker?.isAlive != true) synchronized(lock) {
            checking.clear()
            checkingDns.clear()
            pendingReplies = 0
        }
        if (errors.isNotEmpty()) throw IOException("Multi-server tunnel cleanup failed").also { failure ->
            errors.forEach(failure::addSuppressed)
        }
    }

    companion object { private const val DNS_ADDRESS = 0x01010101; private const val VPN_ADDRESS = 0x0afe5302 }
}
