package org.miga.android

import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.net.SocketException

class SshMirrorTest {
    private val mirror = ServerProfile("vpn-id", "Finland", "9.9.9.9", 12000, 12000, "secret", enabled = false)
    private val saved = SavedSettings(profiles = listOf(mirror))
    private val target = Vps("target", "Target", "8.8.8.8", 22, "root", adminMirrorId = mirror.id)

    @Test fun saveReopenAndDisable() {
        val legacy = readVpsRows("""[{"id":"target","name":"Target","host":"8.8.8.8","port":22,"user":"root"}]""").single()
        assertNull(legacy.resolveMirror(saved))
        val reopened = readVpsRows(encodeSshRows(listOf(target))).single()
        val renamed = saved.copy(profiles = listOf(mirror.copy(name = "Renamed")))
        assertEquals("Renamed", reopened.resolveMirror(renamed)?.name)
        assertEquals(legacy, reopened.copy(adminMirrorId = null))
        val old = readVpsRows(encodeSshRows(listOf(target)).replace("adminMirrorProfileId", "adminMirrorId")).single()
        assertThrows(SshMirrorFailure::class.java) { old.resolveMirror(saved) }
    }

    @Test fun ordinaryVpnInvitationSufficesWithoutMirrorSshOrAdminGrant() {
        val secret = InvitationSecret(testInvitation(mirror.address))
        for (limit in ProtocolLimit.entries) {
            val session = target.mirrorSession(saved.copy(protocolLimit = limit), secret)
            assertEquals(limit.transport, session.transport)
            assertEquals(mirror.address, session.serverAddress)
            assertNull(session.outer)
            assertEquals(secret.invitation, session.invitation)
        }
        val alias = target.copy(identity = VpnIdentity(target.host, parseServerQr(secret.invitation).publicKey))
        assertThrows(SshMirrorFailure::class.java) { alias.mirrorSession(saved, secret) }
    }

    @Test fun invalidMirrorNeverMeansDirect() {
        listOf(emptyList(), listOf(mirror.copy(adminMirrorId = "x")), listOf(mirror.copy(vpnMirrorId = "x")),
            listOf(mirror.copy(requiresInvitation = true)), listOf(mirror.copy(hiddenFromRoutes = true)),
            listOf(mirror.copy(address = target.host)), listOf(mirror, mirror)).forEach { rows ->
            assertThrows(SshMirrorFailure::class.java) { target.resolveMirror(saved.copy(profiles = rows)) }
        }
        assertThrows(SshMirrorFailure::class.java) { target.copy(host = "target.invalid").resolveMirror(saved) }
        assertThrows(SshMirrorFailure::class.java) { target.copy(host = "192.168.1.1").resolveMirror(saved) }
        assertThrows(SshMirrorFailure::class.java) { target.copy(host = "009.9.9.9").resolveMirror(saved) }
    }

    private class FakeStream : SshTunnel {
        val sent = ByteArrayOutputStream()
        var calls = 0
        var closes = 0
        var rejected = false
        var reads = 0
        override fun start() { if (rejected) throw SocketException() }
        override fun write(bytes: ByteArray): Int {
            if (rejected) return -1
            if (calls++ == 0) return 0
            return minOf(997, bytes.size).also { sent.write(bytes, 0, it) }
        }
        override fun read(): ByteArray? = when (reads++) {
            0 -> null
            1 -> byteArrayOf(-1, 2, 3, 4)
            2 -> byteArrayOf(5, 6)
            else -> byteArrayOf()
        }
        override fun close() { closes++ }
    }

    @Test fun streamHandlesBackpressurePartialWritesOffsetReadsTimeoutAndEof() {
        val stream = FakeStream()
        val proxy = SshMirrorProxy(SshMirror("Mirror") { stream })
        proxy.connect(null, target.host, target.port, 1000)
        assertNull(proxy.socket)
        val data = ByteArray(128 * 1024 + 8) { it.toByte() }
        proxy.outputStream.write(data, 4, data.size - 8)
        assertArrayEquals(data.copyOfRange(4, data.size - 4), stream.sent.toByteArray())
        val input = proxy.inputStream
        assertEquals(255, input.read())
        val buffer = ByteArray(4)
        assertEquals(2, input.read(buffer, 1, 2))
        assertArrayEquals(byteArrayOf(0, 2, 3, 0), buffer)
        assertArrayEquals(byteArrayOf(4, 5, 6), input.readBytes())
        assertEquals(-1, input.read())
        stream.rejected = true
        assertThrows(SocketException::class.java) { proxy.outputStream.write(1) }
        proxy.close()
        proxy.close()
        assertEquals(1, stream.closes)
    }

    @Test fun failedMirrorClosesAndDoesNotRetryDirectly() {
        val stream = FakeStream().apply { rejected = true }
        val selected = SshMirror("Mirror") { stream }
        assertThrows(SshMirrorFailure::class.java) {
            VpsAccess.openSession("target.invalid", 22, "root", "", "password", selected)
        }
        assertEquals(1, stream.closes)
    }
}
