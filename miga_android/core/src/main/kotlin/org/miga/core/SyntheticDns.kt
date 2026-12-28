package org.miga.core

/** One durable, never reassigned slot per normalized name and answer index.
 * The allocator must persist the reservation before returning it. */
fun interface SyntheticSlots {
    fun reserve(name: String, index: Int): Int?
}

object SyntheticPool {
    const val SIZE = 131070
    private val v4 = 0xc6120000.toInt()
    private val v6 = byteArrayOf(0xfd.toByte(), 0x53, 0x4d, 0x49, 0x47, 0x41, 0, 0x24)
    fun contains(ip: IpAddress): Boolean = ip.ipv6?.address?.let { bytes ->
        v6.indices.all { bytes[it] == v6[it] }
    } ?: (ip.ipv4 ushr 17 == v4 ushr 17)

    fun address(slot: Int, ipv6: Boolean): IpAddress {
        require(slot in 1..SIZE)
        if (!ipv6) return IpAddress(v4 + slot)
        val bytes = v6.copyOf(16)
        Ipv4Packet.put16(bytes, 12, slot ushr 16)
        Ipv4Packet.put16(bytes, 14, slot)
        return IpAddress.read(bytes, 0, true)
    }
}

internal class SyntheticDns(private val clock: Clock, private val slots: SyntheticSlots) {
    data class Binding(val question: DnsQuestion, val index: Int, val until: Long)
    data class Zone(val question: DnsQuestion, val profile: String, val generation: Long)
    private data class Entry(val addresses: List<IpAddress>, val expires: Long, val refresh: Long)
    private val bindings = LinkedHashMap<IpAddress, Binding>(128, .75f, true)
    private val answers = LinkedHashMap<Zone, Entry>(128, .75f, true)
    private val refreshing = LinkedHashMap<Zone, Long>()
    @Volatile var enabled = true
        private set

    @Synchronized fun reset(available: Boolean = enabled) {
        enabled = available
        answers.clear()
        refreshing.clear()
    }

    @Synchronized fun discardRoute(profile: String, generation: Long) {
        answers.keys.removeIf { it.profile == profile && it.generation == generation }
        refreshing.keys.removeIf { it.profile == profile && it.generation == generation }
    }

    @Synchronized fun binding(ip: IpAddress): Binding? =
        bindings[ip]?.takeIf { enabled && clock.elapsedMillis() < it.until }

    @Synchronized fun actual(zone: Zone, index: Int): IpAddress? {
        val answer = answers[zone] ?: return null
        if (!enabled || clock.elapsedMillis() >= answer.expires) return null
        return answer.addresses[index % answer.addresses.size]
    }

    @Synchronized fun refresh(zone: Zone, send: (ByteArray) -> Unit) {
        val now = clock.elapsedMillis()
        val cached = answers[zone]
        if (!enabled || cached != null && now < cached.refresh) return
        refreshing.entries.removeIf { now >= it.value }
        if (zone in refreshing || refreshing.size >= if (cached != null && now < cached.expires) 3 else 12) return
        refreshing[zone] = now + 2000
        send(questionBytes(zone.question, java.util.concurrent.ThreadLocalRandom.current().nextInt(65536)))
    }

    @Synchronized fun remember(zone: Zone, dns: DnsMessage, received: Long): List<IpAddress> {
        if (!enabled || dns.question != zone.question || !dns.response || dns.truncated || dns.rcode != 0)
            return emptyList()
        val records = dns.addresses.filter { PublicRoutes.isPublic(it.address) && !SyntheticPool.contains(it.address) }
        val ttl = records.minOfOrNull { it.ttl } ?: return emptyList()
        val ips = records.map { it.address }
        if (answers.size >= 8192 && zone !in answers) answers.remove(answers.keys.first())
        answers[zone] = Entry(ips, received + ttl * 1000, received + ttl * 850)
        refreshing.remove(zone)
        return ips
    }

    /** Build a new RRset from only the reachable addresses. Never retain AD,
     * signatures, glue or SVCB hints for a modified response. */
    @Synchronized fun present(zone: Zone, dns: DnsMessage, received: Long, id: Int,
                              ipv6Ready: Boolean, limit: Int): ByteArray {
        val q = zone.question
        val result = questionBytes(q, id)
        fun empty(flags: Int): ByteArray {
            Ipv4Packet.put16(result, 2, 0x8180 or flags)
            return result
        }
        if (dns.truncated) return empty(0x200)
        if (dns.rcode != 0) return empty(dns.rcode)
        if (q.klass != 1 || q.type !in listOf(1, 28) || dns.addresses.isEmpty() ||
            q.type == 28 && !ipv6Ready) return empty(0)
        val ips = remember(zone, dns, received)
        if (ips.isEmpty()) return empty(2)
        val width = if (q.type == 28) 16 else 4
        val count = minOf(ips.size, 16)
        if (result.size + count * (12 + width) > limit) return empty(0x200)
        val out = empty(0).copyOf(result.size + count * (12 + width))
        Ipv4Packet.put16(out, 6, count)
        val ttl = ((answers.getValue(zone).expires - clock.elapsedMillis()) / 1000).coerceIn(0, 60).toInt()
        repeat(count) { index ->
            val slot = runCatching { slots.reserve(q.name, index) }.getOrNull()
                ?.takeIf { it in 1..SyntheticPool.SIZE } ?: return empty(2)
            val ip = SyntheticPool.address(slot, q.type == 28)
            val binding = Binding(q, index, clock.elapsedMillis() + 86_400_000)
            val old = bindings[ip]
            if (old != null && (old.question != q || old.index != index)) return empty(2)
            if (bindings.size >= 32768 && old == null) bindings.remove(bindings.keys.first())
            bindings[ip] = binding
            val pos = result.size + index * (12 + width)
            listOf(0xc00c, q.type, 1, 0, ttl, width).forEachIndexed { i, value ->
                Ipv4Packet.put16(out, pos + i * 2, value)
            }
            ip.inet().address.copyInto(out, pos + 12)
        }
        return out
    }

    companion object {
        fun questionBytes(q: DnsQuestion, id: Int): ByteArray {
            val result = ByteArray(18 + q.name.length)
            Ipv4Packet.put16(result, 0, id)
            result[2] = 1
            result[5] = 1
            var offset = 12
            for (label in q.name.split('.')) {
                result[offset++] = label.length.toByte()
                label.toByteArray().copyInto(result, offset)
                offset += label.length
            }
            Ipv4Packet.put16(result, offset + 1, q.type)
            Ipv4Packet.put16(result, offset + 3, q.klass)
            return result
        }
    }
}
