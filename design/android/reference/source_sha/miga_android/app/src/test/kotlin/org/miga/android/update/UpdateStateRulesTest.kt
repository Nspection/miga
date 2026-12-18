package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * JVM tests for the pure state rules that back the DataStore/witness store:
 * R2 retry matrix and R1 monotonic revocation merge (ARCH-A-REVOCATION.md §3–§4).
 */
class UpdateStateRulesTest {
    private val savedSha = "a".repeat(64)
    private val otherSha = "b".repeat(64)

    private fun stored(
        sequence: Long = 5,
        sha: String? = savedSha,
        revocationSequence: Long = 0,
        keys: Set<String> = emptySet(),
        releases: Set<String> = emptySet(),
    ) = StoredUpdateState(
        sequence = sequence,
        manifestSha256 = sha,
        revocationSequence = revocationSequence,
        revokedKeys = keys,
        revokedReleases = releases,
    )

    @Test
    fun firstManifestIsAccepted() {
        assertEquals(SequenceDecision.ACCEPT, UpdateStateRules.sequenceDecision(stored(sequence = 0, sha = null), 1, otherSha))
    }

    @Test
    fun higherSequenceIsAccepted() {
        assertEquals(SequenceDecision.ACCEPT, UpdateStateRules.sequenceDecision(stored(sequence = 5), 6, otherSha))
    }

    @Test
    fun equalSequenceWithSameHashIsRetry() {
        assertEquals(SequenceDecision.RETRY, UpdateStateRules.sequenceDecision(stored(sequence = 5), 5, savedSha))
    }

    @Test
    fun equalSequenceWithOtherHashIsConflict() {
        assertEquals(SequenceDecision.CONFLICT, UpdateStateRules.sequenceDecision(stored(sequence = 5), 5, otherSha))
    }

    @Test
    fun equalSequenceWithoutSavedHashIsConflict() {
        assertEquals(SequenceDecision.CONFLICT, UpdateStateRules.sequenceDecision(stored(sequence = 5, sha = null), 5, savedSha))
    }

    @Test
    fun lowerSequenceIsReplay() {
        assertEquals(SequenceDecision.REPLAY, UpdateStateRules.sequenceDecision(stored(sequence = 6), 5, savedSha))
    }

    @Test
    fun revocationMergeGrowsSetsAndKeepsTheHigherCounter() {
        val current = stored(sequence = 5, revocationSequence = 4, keys = setOf("old-key"), releases = setOf("23"))
        val payload = ManifestFixture(
            revokedKeys = listOf("new-key"),
            revokedReleases = listOf("24"),
            revocationSequence = 6,
        ).payloadJson().let { UpdateManifestParser.toPayload(it) }
        val merged = UpdateStateRules.mergeRevocation(current, payload)
        assertEquals(6, merged.revocationSequence)
        assertEquals(setOf("old-key", "new-key"), merged.revokedKeys)
        assertEquals(setOf("23", "24"), merged.revokedReleases)
        // R1.3: the artifact counter is untouched by a revocation write.
        assertEquals(5, merged.sequence)
    }

    @Test
    fun olderRevocationManifestCannotRollBackStoredState() {
        val current = stored(revocationSequence = 7, keys = setOf("old-key"), releases = setOf("24"))
        val payload = ManifestFixture(revocationSequence = 3, revokedKeys = listOf("unrelated")).payloadJson()
            .let { UpdateManifestParser.toPayload(it) }
        val merged = UpdateStateRules.mergeRevocation(current, payload)
        assertEquals(current.revocationSequence, merged.revocationSequence)
        assertEquals(current.revokedKeys, merged.revokedKeys)
        assertEquals(current.revokedReleases, merged.revokedReleases)
    }

    @Test
    fun acceptedArtifactKeepsRevocation() {
        val current = stored(sequence = 4, revocationSequence = 6, keys = setOf("old-key"), releases = setOf("24"))
        val accepted = UpdateStateRules.acceptArtifact(current, sequence = 5, keyId = "key", manifestSha256 = otherSha)
        assertEquals(5, accepted.sequence)
        assertEquals(otherSha, accepted.manifestSha256)
        assertEquals(6, accepted.revocationSequence)
        assertEquals(setOf("old-key"), accepted.revokedKeys)
        assertEquals(setOf("24"), accepted.revokedReleases)
    }

    @Test
    fun releaseRevocationMatchesCodeAndName() {
        assertTrue(UpdateStateRules.isReleaseRevoked(setOf("24"), 24, "1.3.18-qa"))
        assertTrue(UpdateStateRules.isReleaseRevoked(setOf("1.3.18-qa"), 24, "1.3.18-qa"))
        assertFalse(UpdateStateRules.isReleaseRevoked(setOf("23", "1.3.17-qa"), 24, "1.3.18-qa"))
    }

    @Test
    fun divergenceUsesTheMaximum() {
        assertEquals(9, UpdateStateRules.effective(3, 9))
        assertEquals(7, UpdateStateRules.effective(7, 3))
        assertTrue(UpdateStateRules.diverges(3, 5))
        assertFalse(UpdateStateRules.diverges(5, 3))
        assertFalse(UpdateStateRules.diverges(null, 3))
    }
}
