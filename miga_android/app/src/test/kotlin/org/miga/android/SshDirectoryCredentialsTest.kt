package org.miga.android

import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.IOException
import java.nio.file.Files
import java.nio.file.Path

class SshDirectoryCredentialsTest {
    @get:Rule val temporary = TemporaryFolder()

    private val old = Vps("working-ssh", "Original", "192.0.2.10", 22, "operator", pin = "old-pin")
    private val edited = old.copy(user = "replacement")
    private val initialPassword = "synthetic old password"
    private val newPassword = "synthetic new password"

    @Test fun brokenDirectoryAfterOpeningEditorPreservesWorkingPasswordForChangeForgetAndRemoval() {
        val files = fixture()
        val existing = files.store.read()!!.sshRows().single()
        assertEquals(old, existing)
        val original = Files.readString(files.primary)
        Files.writeString(files.primary, "<map")
        val operations = SshDirectoryCredentials(files.store, files.passwords)
        assertThrows(IllegalStateException::class.java) {
            operations.replace(existing, edited, SshPasswordChange.Remember(newPassword))
        }
        assertThrows(IllegalStateException::class.java) { operations.replace(existing, edited, SshPasswordChange.Forget) }
        assertThrows(IllegalStateException::class.java) { operations.remove(listOf(existing)) }
        assertEquals("<map", Files.readString(files.primary))
        assertTrue(files.passwords.exists(checkNotNull(old.credentialRef)))
        assertEquals(setOf(old.credentialRef), files.passwords.refs)
        Files.writeString(files.primary, original)
        SshDirectoryCredentials(files.reopened(), files.passwords).recover()
        assertOldPassword(files)
    }

    @Test fun fullWriteFailureAfterStagingKeepsTheOldRowAndPasswordAfterRestart() {
        val files = fixture()
        var writes = 0
        val failed = files.reopened { if (it == files.primary && ++writes == 2) throw IOException("denied metadata") }
        assertThrows(IllegalStateException::class.java) {
            SshDirectoryCredentials(failed, files.passwords).replace(old, edited, SshPasswordChange.Remember(newPassword))
        }
        SshDirectoryCredentials(files.reopened(), files.passwords).recover()
        assertOldPassword(files)
        assertEquals(setOf(old.credentialRef), files.passwords.refs)
    }

    @Test fun restartReconcilesEveryReplacementBoundaryAndKeepsTheRowReadable() {
        for (boundary in 1..4) {
            val files = fixture()
            var writes = 0
            val stopAtWrite = if (boundary == 4) 3 else boundary
            val interrupted = files.reopened {
                if (it == files.primary && ++writes == stopAtWrite) throw SimulatedStop()
            }
            val secretWriteStops = boundary == 3
            if (secretWriteStops) files.passwords.afterPut = { throw SimulatedStop() }
            assertThrows(SimulatedStop::class.java) {
                SshDirectoryCredentials(interrupted, files.passwords).replace(old, edited, SshPasswordChange.Remember(newPassword))
            }
            files.passwords.afterPut = {}
            val reopened = files.reopened()
            val row = reopened.read()!!.sshRows().single()
            assertEquals(if (boundary == 4) edited.user else old.user, row.user)
            SshDirectoryCredentials(reopened, files.passwords).recover()
            val ref = checkNotNull(row.credentialRef)
            assertEquals(if (boundary == 4) newPassword else initialPassword, files.passwords.read(ref, row.credentialContext(row.pin)))
            assertEquals(setOf(ref), files.passwords.refs)
            assertFalse(reopened.read()!!.containsKey(retiredSshCredentials))
        }
    }

    @Test fun forgetAndRemoveRetirePasswordsOnlyAfterDurableMetadataAndRetryFailedCleanup() {
        for (removeRow in listOf(false, true)) {
            val files = fixture()
            val denied = SshDirectoryCredentials(files.reopened { if (it == files.primary) throw IOException("denied") }, files.passwords)
            assertThrows(IllegalStateException::class.java) {
                if (removeRow) denied.remove(listOf(old)) else denied.replace(old, edited, SshPasswordChange.Forget)
            }
            assertOldPassword(files)
            files.passwords.failDelete = true
            val operations = SshDirectoryCredentials(files.store, files.passwords)
            val rows = if (removeRow) operations.remove(listOf(old)) else operations.replace(old, edited, SshPasswordChange.Forget)
            if (removeRow) assertTrue(rows.isEmpty()) else assertNull(rows.single().credentialRef)
            val restarted = files.reopened()
            assertTrue(restarted.read()!!.containsKey(retiredSshCredentials))
            assertEquals(rows, restarted.read()!!.sshRows())
            assertEquals(setOf(old.credentialRef), files.passwords.refs)
            files.passwords.failDelete = false
            SshDirectoryCredentials(restarted, files.passwords).recover()
            assertTrue(files.passwords.refs.isEmpty())
            assertFalse(restarted.read()!!.containsKey(retiredSshCredentials))
        }
    }

    @Test fun restartAfterForgettingOrRemovingBeforeCleanupFinishesKeepsTheCommittedRow() {
        for (removeRow in listOf(false, true)) {
            val files = fixture()
            var writes = 0
            val interrupted = files.reopened { if (it == files.primary && ++writes == 2) throw SimulatedStop() }
            val operations = SshDirectoryCredentials(interrupted, files.passwords)
            assertThrows(SimulatedStop::class.java) {
                if (removeRow) operations.remove(listOf(old)) else operations.replace(old, edited, SshPasswordChange.Forget)
            }
            val restarted = files.reopened()
            val rows = restarted.read()!!.sshRows()
            if (removeRow) assertTrue(rows.isEmpty()) else assertEquals(edited.copy(credentialRef = null), rows.single())
            assertTrue(restarted.read()!!.containsKey(retiredSshCredentials))
            SshDirectoryCredentials(restarted, files.passwords).recover()
            assertEquals(rows, restarted.read()!!.sshRows())
            assertTrue(files.passwords.refs.isEmpty())
        }
    }

    @Test fun staleAddressBookCannotPutBackAnOldCredentialReference() {
        val files = fixture()
        val saved = SshDirectoryCredentials(files.store, files.passwords)
            .replace(old, edited, SshPasswordChange.Remember(newPassword)).single()
        assertNotEquals(old.credentialRef, saved.credentialRef)
        assertThrows(IllegalStateException::class.java) {
            saveSshDirectory(files.store, encodeSshRows(listOf(old.copy(name = "stale edit"))), expected = listOf(old))
        }
        assertEquals(saved, files.reopened().read()!!.sshRows().single())
        assertEquals(newPassword, files.passwords.read(checkNotNull(saved.credentialRef), saved.credentialContext(saved.pin)))
    }

    private fun assertOldPassword(files: Fixture) {
        val row = files.reopened().read()!!.sshRows().single()
        assertEquals(old, row)
        assertEquals(initialPassword, files.passwords.read(checkNotNull(row.credentialRef), row.credentialContext(row.pin)))
    }

    private fun fixture(): Fixture {
        val parent = temporary.newFolder().toPath()
        val primary = parent.resolve("vps_directory.xml")
        val witness = parent.resolve("vps-directory-known")
        val store = VpsDirectoryStore(primary, witness)
        assertTrue(store.update { it["servers"] = encodeSshRows(listOf(old)) })
        val passwords = TestPasswords()
        passwords.put(checkNotNull(old.credentialRef), old.credentialContext(old.pin), initialPassword, replace = false)
        return Fixture(primary, witness, store, passwords)
    }

    private data class Fixture(val primary: Path, val witness: Path, val store: VpsDirectoryStore, val passwords: TestPasswords) {
        fun reopened(beforeReplace: (Path) -> Unit = {}) = VpsDirectoryStore(primary, witness, beforeReplace)
    }

    private class TestPasswords : SshCredentialFiles {
        private val values = mutableMapOf<String, Pair<String, String>>()
        val refs get() = values.keys.toSet()
        var afterPut: () -> Unit = {}
        var failDelete = false
        override fun put(ref: String, contextKey: String, value: String, replace: Boolean) {
            check(replace || ref !in values)
            values[ref] = contextKey to value
            afterPut()
        }
        override fun read(ref: String, contextKey: String): String =
            values[ref]?.takeIf { it.first == contextKey }?.second ?: throw SecretUnavailable()
        override fun exists(ref: String): Boolean = ref in values
        override fun delete(ref: String) {
            if (failDelete) throw IOException("denied password cleanup")
            values.remove(ref)
        }
    }

    private class SimulatedStop : Error()
}
