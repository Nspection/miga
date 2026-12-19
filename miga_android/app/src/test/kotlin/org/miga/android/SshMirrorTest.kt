package org.miga.android

import com.jcraft.jsch.ChannelExec
import com.jcraft.jsch.ChannelSftp
import org.junit.Assert.*
import org.junit.Assume.assumeNotNull
import org.junit.Test
import java.security.MessageDigest
import java.util.Base64

class SshMirrorTest {
    private val target = Vps("target", "Target", "target.invalid", 22, "root")
    private val mirror = Vps("jump", "Finland", "127.0.0.1", 22, "root", pin = "verified")

    @Test fun saveReopenAndDisable() {
        val legacy = readVpsRows("""[{"id":"target","name":"Target","host":"target.invalid","port":22,"user":"root"}]""").single()
        assertNull(legacy.resolveMirror(listOf(mirror)))
        val routed = target.copy(adminMirrorId = mirror.id)
        val reopened = readVpsRows(encodeSshRows(listOf(routed, mirror.copy(name = "Renamed"))))
        assertEquals("Renamed", reopened.first().resolveMirror(reopened)?.name)
        assertEquals(legacy, reopened.first().copy(adminMirrorId = null))
    }

    @Test fun invalidMirrorNeverMeansDirect() {
        val row = target.copy(adminMirrorId = mirror.id)
        listOf(emptyList(), listOf(mirror.copy(adminMirrorId = row.id)), listOf(mirror.copy(pin = "")),
            listOf(mirror.copy(host = "TARGET.INVALID.")), listOf(mirror, mirror)).forEach { rows ->
            assertThrows(SshMirrorFailure::class.java) { row.resolveMirror(rows) }
        }
        assertFalse(mirror.canMirror(mirror))
        assertFalse(mirror.copy(identity = VpnIdentity("one", "key")).canMirror(row.copy(identity = VpnIdentity("two", "key"))))
    }

    // Run with tests/MirrorSsh/run.ps1 -Android, using a target hidden inside the test network.
    @Test fun twoOpenSshContainers() {
        assumeNotNull(System.getenv("MIGA33_PORT"))
        fun env(name: String) = checkNotNull(System.getenv(name))
        fun pin(name: String) = Base64.getEncoder().withoutPadding().encodeToString(
            MessageDigest.getInstance("SHA-256").digest(Base64.getDecoder().decode(env(name))))
        val jump = SshMirror(mirror.copy(port = env("MIGA33_PORT").toInt(), pin = pin("MIGA33_OUTER")),
            env("MIGA33_JUMP"))
        val key = pin("MIGA33_INNER")
        val password = env("MIGA33_TARGET")
        fun open(proxy: SshMirror = jump, expected: String = key) =
            VpsAccess.openSession(target.host, 22, "root", expected, password, proxy)
        repeat(2) {
            val session = open()
            try {
                val command = session.openChannel("exec") as ChannelExec
                command.setCommand("hostname")
                val result = command.inputStream
                command.connect(8000)
                assertEquals("miga33-target", result.bufferedReader().readText().trim())
                command.disconnect()
                val files = session.openChannel("sftp") as ChannelSftp
                files.connect(8000)
                val data = java.security.SecureRandom().generateSeed(128 * 1024)
                files.put(data.inputStream(), "/tmp/roundtrip")
                assertArrayEquals(data, files.get("/tmp/roundtrip").use { it.readBytes() })
                files.disconnect()
            } finally { session.disconnect() }
        }
        assertThrows(VpsAccess.HostKeyChanged::class.java) { open(expected = jump.server.pin) }
        assertThrows(SshMirrorFailure::class.java) { open(SshMirror(jump.server.copy(pin = key), jump.password)) }
        assertThrows(SshMirrorFailure::class.java) {
            VpsAccess.openSession(jump.server.host, jump.server.port, "root", jump.server.pin, jump.password, jump)
        }
    }
}
