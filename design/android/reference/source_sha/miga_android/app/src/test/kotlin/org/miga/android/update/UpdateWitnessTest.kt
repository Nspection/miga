package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import javax.crypto.spec.SecretKeySpec

class UpdateWitnessTest {
    @get:Rule val folder = TemporaryFolder()

    private val storage by lazy {
        UpdateStateStore.WitnessStorage(folder.root, { SecretKeySpec(ByteArray(32), "HmacSHA256") }) {}
    }
    private val sequence by lazy { UpdateStateStore.SequenceWitness(storage) }
    private val revocation by lazy { UpdateStateStore.RevocationWitness(storage) }

    @Test
    fun legacyQaAndStableRecoverIndependentlyWithoutPreferences() {
        // Original QA format, signed independently with the all-zero test key.
        val stateMac = "b60f5d33050908a80e145080b85af7f83c177a44b8c1f399204a6735754b2f71"
        val revocationMac = "abf5a3a384fe9a775a996418d6747eb942f7c79be14f149df52c7be9d67d1bd5"
        folder.newFile("state.bin").writeText(
            """{"channel":"qa","hmac":"$stateMac","key_id":"old","manifest_sha256":"abc","sequence":7}""",
        )
        folder.newFile("revocation.bin").writeText(
            """{"channel":"qa","hmac":"$revocationMac","pause_sequence":9,"revocation_sequence":5,"revoked_keys":["k"],"revoked_releases":["24"]}""",
        )
        sequence.write("stable", 11, "new", "def")
        revocation.write("stable", StoredUpdateState(revocationSequence = 3, revokedKeys = setOf("other")))
        assertEquals(UpdateStateStore.SequenceWitness.Record(7, "abc", "old"), sequence.read("qa"))
        assertEquals(UpdateStateStore.RevocationWitness.Record(5, setOf("k"), setOf("24"), 9), revocation.read("qa"))

        sequence.write("qa", 12, "old", "xyz")
        revocation.write("qa", StoredUpdateState(revocationSequence = 6))
        assertEquals(UpdateStateStore.SequenceWitness.Record(11, "def", "new"), sequence.read("stable"))
        assertEquals(UpdateStateStore.RevocationWitness.Record(3, setOf("other"), emptySet(), 0), revocation.read("stable"))
        assertEquals(12L, sequence.read("qa")?.sequence)
        assertEquals(6L, revocation.read("qa")?.revocationSequence)
    }

    @Test
    fun rejectsSwappedFilesAndRelabelledPayloads() {
        sequence.write("qa", 7, "old", "abc")
        revocation.write("qa", StoredUpdateState(revocationSequence = 5))
        for (channel in listOf("qa", "stable")) {
            for (name in listOf("state", "revocation")) {
                val original = folder.root.resolve("$name.bin").readText()
                folder.root.resolve("$name-stable.bin").writeText(original.replace("qa", channel))
            }
            assertNull(sequence.read("stable"))
            assertNull(revocation.read("stable"))
        }
    }

    @Test
    fun unknownChannelCannotSelectAFile() {
        assertThrows(UpdateException::class.java) { sequence.write("../qa", 1, "old", "abc") }
        assertThrows(UpdateException::class.java) { revocation.write("../qa", StoredUpdateState()) }
    }
}
