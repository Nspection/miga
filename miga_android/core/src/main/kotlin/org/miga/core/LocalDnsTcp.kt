package org.miga.core

/** Small local IPv4 DNS endpoint. No upstream socket is opened until a whole
 * question has been received. The VPN worker serializes input and replies. */
internal class LocalDnsTcp(private val clock: Clock) {
    class Client(val key: FlowKey, val uid: Int, val syn: Long, var seen: Long) {
        val frames = DnsTcpFramer().apply { begin(syn + 1) }
        var next = java.util.concurrent.ThreadLocalRandom.current().nextLong() and 0xffffffffL
        var finished = false
        var pending = 0
        var ack = (syn + 1) and 0xffffffffL
    }

    private val clients = LinkedHashMap<FlowKey, Client>(16, .75f, true)
    fun clear() = clients.clear()

    fun accept(packet: Ipv4Packet, uid: Int, write: (ByteArray) -> Unit,
               query: (Client, ByteArray) -> Unit) {
        val flow = FlowKey.from(packet)
        val offset = packet.headerLength
        val flags = Ipv4Packet.u8(packet.bytes, offset + 13)
        val seq = (Ipv4Packet.u16(packet.bytes, offset + 4).toLong() shl 16) or
            Ipv4Packet.u16(packet.bytes, offset + 6).toLong()
        val now = clock.elapsedMillis()
        clients.entries.removeIf { now - it.value.seen >= 120_000 }
        if (flags and 4 != 0) { clients.remove(flow); return }
        if (flags and 2 != 0) {
            if (flags and 16 != 0) return
            val old = clients[flow]
            val state = if (old != null && old.uid == uid && old.syn == seq) old else {
                if (clients.size >= 128) clients.remove(clients.keys.first())
                Client(flow, uid, seq, now).also { clients[flow] = it }
            }
            if (state === old) state.next = (state.next - 1) and 0xffffffffL
            send(state, 0x12, byteArrayOf(), write)
            return
        }
        val client = clients[flow]?.takeIf { it.uid == uid && !it.finished } ?: return
        client.seen = now
        val data = packet.bytes.copyOfRange(offset + packet.transportHeaderLength, packet.bytes.size)
        val messages = client.frames.offer(seq, data)
        if (client.frames.failed || client.pending + messages.size > 16) {
            clients.remove(flow)
            send(client, 0x14, byteArrayOf(), write)
            return
        }
        client.ack = client.frames.acknowledgement ?: return
        if (flags and 1 != 0 && client.ack == ((seq + data.size) and 0xffffffffL)) {
            client.finished = true
            client.ack = (client.ack + 1) and 0xffffffffL
        }
        client.pending += messages.size
        if (data.isNotEmpty() || client.finished) send(client, 0x10, byteArrayOf(), write)
        messages.forEach { query(client, it) }
        closeIfFinished(client, write)
    }

    fun reply(client: Client, message: ByteArray, write: (ByteArray) -> Unit) {
        if (clients[client.key] !== client || client.pending <= 0) return
        client.pending--
        val frame = ByteArray(message.size + 2)
        Ipv4Packet.put16(frame, 0, message.size)
        message.copyInto(frame, 2)
        var start = 0
        while (start < frame.size) {
            val end = minOf(start + 536, frame.size)
            send(client, 0x18, frame.copyOfRange(start, end), write)
            start = end
        }
        closeIfFinished(client, write)
    }

    fun cancel(client: Client, write: (ByteArray) -> Unit) {
        if (clients[client.key] !== client || client.pending <= 0) return
        client.pending--
        closeIfFinished(client, write)
    }

    private fun closeIfFinished(client: Client, write: (ByteArray) -> Unit) {
        if (client.finished && client.pending == 0) {
            clients.remove(client.key)
            send(client, 0x11, byteArrayOf(), write)
        }
    }

    private fun send(client: Client, flags: Int, data: ByteArray, write: (ByteArray) -> Unit) {
        val packet = ByteArray(40 + data.size)
        packet[0] = 0x45
        Ipv4Packet.put16(packet, 2, packet.size)
        packet[8] = 64
        packet[9] = 6
        client.key.destination.inet().address.copyInto(packet, 12)
        client.key.source.inet().address.copyInto(packet, 16)
        Ipv4Packet.put16(packet, 20, 53)
        Ipv4Packet.put16(packet, 22, client.key.sourcePort)
        Ipv4Packet.put16(packet, 24, (client.next ushr 16).toInt())
        Ipv4Packet.put16(packet, 26, client.next.toInt())
        Ipv4Packet.put16(packet, 28, (client.ack ushr 16).toInt())
        Ipv4Packet.put16(packet, 30, client.ack.toInt())
        packet[32] = 0x50
        packet[33] = flags.toByte()
        Ipv4Packet.put16(packet, 34, 8192)
        data.copyInto(packet, 40)
        Checksum.writeIpv4(packet, 20)
        Checksum.writeTransport(packet, 20, 6)
        client.next = (client.next + data.size + (if (flags and 3 != 0) 1 else 0)) and 0xffffffffL
        write(packet)
    }
}
