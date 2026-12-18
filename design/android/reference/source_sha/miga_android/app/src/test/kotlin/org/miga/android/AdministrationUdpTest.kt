package org.miga.android

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketAddress
import java.util.Base64
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

class AdministrationUdpTest {
    private val entry = 20001
    private val scheduled = 20002
    private val key = ByteArray(32) { it.toByte() }
    private val encoder = Base64.getUrlEncoder()
    private val baseTicket = JSONObject().put("id", encoder.encodeToString(ByteArray(16)))
        .put("key", encoder.encodeToString(key))

    @Test
    fun checkStopsBeforeFirstProbeWhenChannelChangesAfterBinding() {
        val socket = RecordingSocket(confirm = false)
        var current = true
        val ticket = JSONObject(baseTicket.toString()).put("port", entry)
        val failure = assertThrows(AdministrationPreflightError::class.java) {
            checkAdministrationUdp(InetAddress.getLoopbackAddress(), ticket, false, isCurrent = { current },
                socketFactory = { socket }) { current = false }
        }
        assertEquals("admin_route_changed", failure.code)
        assertEquals(emptyList<Int>(), socket.sentPorts)
    }

    @Test
    fun confirmationChecksPriorityBeforeHelloCheckAndEveryAck() {
        val ticket = JSONObject(baseTicket.toString()).put("bootstrap_port", entry)
            .put("scheduled_ports", JSONArray(listOf(scheduled)))
        val expected = listOf(entry, scheduled, scheduled, scheduled, scheduled)
        for (allow in expected.indices) {
            val socket = RecordingSocket(confirm = true)
            val failure = assertThrows(AdministrationPreflightError::class.java) {
                checkAdministrationUdp(InetAddress.getLoopbackAddress(), ticket, true,
                    isCurrent = { socket.sentPorts.size < allow }, socketFactory = { socket }) {}
            }
            assertEquals("admin_route_changed", failure.code)
            assertEquals(expected.take(allow), socket.sentPorts)
        }
        val socket = RecordingSocket(confirm = true)
        assertEquals(true, checkAdministrationUdp(InetAddress.getLoopbackAddress(), ticket, true,
            isCurrent = { true }, socketFactory = { socket }) {})
        assertEquals(expected, socket.sentPorts)
    }

    @Test fun validRangeAndUnknownCountersAreDistinctFromZero() {
        assertEquals(1024..1024, probeRange("1024", ""))
        assertEquals(1024..65535, probeRange("1024", "65535"))
        for (pair in listOf("0" to "", "65536" to "", "1201" to "1200", "+1234" to "", "" to "")) {
            assertThrows(AdministrationError::class.java) { probeRange(pair.first, pair.second) }
        }
        val reply = JSONObject().put("udp_receive_errors", 0).put("tun_read_errors", -1)
            .put("udp_send_errors", JSONObject.NULL).put("tun_write_errors", "0")
        assertEquals("0", reply.metric("udp_receive_errors"))
        assertEquals("нет данных", reply.metric("udp_sent"))
        assertEquals(true, networkDiagnostics(reply).contains("0 / нет данных"))
        assertEquals(true, networkDiagnostics(reply).contains("нет данных / нет данных"))
    }

    @Test fun sshInterfaceMustBelongToServerAndBeSafeForInstaller() {
        val names = listOf("lo", "tun_miga", "eth0", "ens3", "eth0", "invalid/name", "x".repeat(16))
        assertEquals(listOf("ens3", "eth0"), outgoingInterfaces(names))
        assertEquals("", installInterface("", names))
        assertEquals("ens3", installInterface("ens3", names))
        for (invalid in listOf("eth1", "lo", "tun_miga", "invalid/name", "x".repeat(16))) {
            assertThrows(IllegalArgumentException::class.java) { installInterface(invalid, names) }
        }
    }

    @Test fun countsVerifiedPacketsAndDoesNotInventReturnPathOnTimeout() {
        val measurement = UdpMeasurement()
        val ticket = JSONObject(baseTicket.toString()).put("port", entry)
        repeat(3) {
            assertEquals(true, checkAdministrationUdp(InetAddress.getLoopbackAddress(), ticket, false,
                isCurrent = { true }, measurement = measurement, socketFactory = { RecordingSocket(false) }) {})
        }
        assertEquals(true, measurement.report(entry).contains("пакетов · 6 · доставлено · 6 · потеряно · 0"))
        measurement.sent++
        assertEquals(true, measurement.report(entry).contains("потеряно · нет данных"))
        assertEquals(true, measurement.report(entry, 4, 4).contains("потеряно · 1"))
    }

    @Test fun selectedVpsRangeUsesAutomaticPhonePortAndRejectsOutsideTickets() {
        val range = probeRange("12012", "12025")
        val server = UdpMeasurement(serverPorts = range)
        assertEquals(null, server.localPorts)
        val args = server.prepare(true)
        assertEquals(true, args.getBoolean("report"))
        assertEquals(12012, args.getInt("server_low"))
        assertEquals(12025, args.getInt("server_high"))
        assertEquals(true, server.permits(12025, 12000))
        assertEquals(false, server.permits(12000, 12000))
        assertThrows(IllegalArgumentException::class.java) { server.prepare(false) }
        val phone = UdpMeasurement(localPorts = range)
        assertEquals(0, phone.prepare(false).length())
        assertEquals(false, phone.permits(12025, 12000))
        assertEquals(true, phone.permits(12000, 12000))
        assertThrows(IllegalArgumentException::class.java) { UdpMeasurement(range, range) }
        assertThrows(IllegalArgumentException::class.java) { UdpMeasurement(serverPorts = 0..0) }
        assertEquals(1, UdpMeasurement().prepare(true).length())
    }

    @Test fun serverTicketChecksSelectedRangeBeforeSendingAndVerifiesResponse() {
        val measurement = UdpMeasurement(serverPorts = 13000..13002)
        val ticket = JSONObject(baseTicket.toString()).put("port", 13002)
        val socket = RecordingSocket(false)
        assertEquals(true, checkAdministrationUdp(InetAddress.getLoopbackAddress(), ticket, false,
            expectedPort = entry, isCurrent = { true }, measurement = measurement, socketFactory = { socket }) {})
        assertEquals(listOf(13002), socket.sentPorts)
        assertEquals(1, measurement.confirmed)
        assertThrows(IllegalArgumentException::class.java) {
            checkAdministrationUdp(InetAddress.getLoopbackAddress(), ticket.put("port", entry), false,
                expectedPort = entry, isCurrent = { true }, measurement = measurement,
                socketFactory = { error("Unexpected socket for non-selected port") }) {}
        }
    }

    private inner class RecordingSocket(private val confirm: Boolean) : DatagramSocket(null as SocketAddress?) {
        val sentPorts = mutableListOf<Int>()
        private var destination = 0
        private var request: ByteArray? = null

        override fun bind(address: SocketAddress?) = Unit
        override fun connect(address: InetAddress?, port: Int) { destination = port }
        override fun setSoTimeout(timeout: Int) = Unit

        override fun send(packet: DatagramPacket) {
            sentPorts.add(destination)
            request = packet.data.copyOfRange(packet.offset, packet.offset + packet.length)
        }

        override fun receive(packet: DatagramPacket) {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(key, "HmacSHA256"))
            val direction = if (!confirm) 1 else if (destination == entry) 3 else 5
            mac.update(direction.toByte())
            mac.update(checkNotNull(request).copyOfRange(352, 384))
            val response = ByteArray(384)
            mac.update(response, 0, 352)
            mac.doFinal().copyInto(response, 352)
            packet.setData(response)
        }
    }
}
