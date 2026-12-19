package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Codex round 4 regressions: signed pause (`revoked:true`), invalidation of an old allowed
 * install when a new manifest is rejected, single-flight hand-off and pending-restore rules.
 */
class UpdatePauseAndHandoffTest {
    @Test
    fun permissionReturnIsExplicitAndConsumedOnce() {
        val permission = PermissionReturn()
        assertFalse(permission.consume())
        permission.arm()
        assertTrue(permission.consume())
        assertFalse(permission.consume())
        permission.arm()
        assertFalse(PermissionReturn().consume()) // process recreation with a cached APK
    }

    private val now = UpdateFixture.NOW
    private val installed = UpdateFixture.installed()
    private val hash = UpdateFixture.HASH
    private val size = 23_525_421L

    private fun expect(code: String, block: () -> Unit) {
        val error = assertThrows(UpdateException::class.java) { block() }
        assertEquals(code, error.code)
    }

    private fun gate(
        envelope: ByteArray,
        stored: StoredUpdateState,
        verifiedAt: Long = now,
        nowSeconds: Long = now,
    ) = verifierForTests().verifyInstall(envelope, installed, stored, hash, size, verifiedAt, nowSeconds)

    // ===== signed pause =====

    @Test
    fun revokedManifestRecordsPauseAndOffersNoInstall() {
        val fixture = ManifestFixture(
            sequence = 5,
            revoked = true,
            includeAndroid = false,
            revokedReleases = listOf("24"),
        )
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        verifierForTests().verifySignerAuthority(authentic, StoredUpdateState())
        val paused = PauseRules.recordPause(StoredUpdateState(), authentic.payload.sequence)
        assertEquals(5, paused.pauseSequence)
        assertTrue(PauseRules.isPaused(paused))
        expect(UpdateCodes.REVOKED) {
            verifierForTests().verifyPolicy(authentic, installed, paused)
        }
    }

    @Test
    fun signedPauseBlocksCachedArtifactAtRevalidation() {
        // Codex scenario: dialog cancelled, then a valid signed revoked:true manifest arrives;
        // "retry" must not hand the old APK to PackageInstaller.
        val oldEnvelope = ManifestFixture(sequence = 5).build()
        val paused = StoredUpdateState(pauseSequence = 6)
        expect(UpdateCodes.REVOKED) { gate(oldEnvelope, paused) }
    }

    @Test
    fun pauseBlocksEvenEqualSequence() {
        val envelope = ManifestFixture(sequence = 6).build()
        expect(UpdateCodes.REVOKED) { gate(envelope, StoredUpdateState(pauseSequence = 6)) }
    }

    @Test
    fun newerTrustedManifestLiftsPause() {
        val envelope = ManifestFixture(sequence = 7).build()
        val paused = StoredUpdateState(pauseSequence = 6)
        val result = gate(envelope, paused)
        assertEquals(7, result.payload.sequence)
        val lifted = PauseRules.lift(paused)
        assertFalse(PauseRules.isPaused(lifted))
        assertEquals(0, lifted.pauseSequence)
    }

    @Test
    fun newerRevocationOnlyManifestKeepsPause() {
        val fixture = ManifestFixture(sequence = 7, includeAndroid = false, revoked = true)
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        val paused = PauseRules.recordPause(StoredUpdateState(pauseSequence = 6), authentic.payload.sequence)
        assertEquals(7, paused.pauseSequence)
        assertTrue(PauseRules.isPaused(paused))
    }

    @Test
    fun revocationMergeDoesNotClearPause() {
        val stored = StoredUpdateState(revocationSequence = 2, pauseSequence = 5)
        val payload = ManifestFixture(revocationSequence = 3).payloadJson()
            .let { UpdateManifestParser.toPayload(it) }
        val merged = UpdateStateRules.mergeRevocation(stored, payload)
        assertEquals(5, merged.pauseSequence)
        assertEquals(3, merged.revocationSequence)
    }

    @Test
    fun pauseIsAStateNotAnError() {
        // P0: a REVOKED refusal with an active pause maps to the PAUSED UI state.
        assertTrue(PauseRules.isPausedState(UpdateCodes.REVOKED, "paused"))
        assertFalse(PauseRules.isPausedState(UpdateCodes.REVOKED, null))
        assertFalse(PauseRules.isPausedState(UpdateCodes.KEY_REVOKED, "paused"))
    }

    // ===== invalidation of the previously allowed install =====

    @Test
    fun rejectingNewManifestInvalidatesCachedInstall() {
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.REVOKED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.KEY_REVOKED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.REVOKED_OFFERED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.SEQUENCE_CONFLICT))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.EXPIRED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.VERIFICATION_STALE))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.DOWNGRADE))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.PLATFORM))
    }

    @Test
    fun transportFailureAndOrdinaryCancelKeepTheVerifiedInstall() {
        assertFalse(InstallInvalidation.shouldInvalidate(UpdateCodes.FETCH))
        assertFalse(InstallInvalidation.shouldInvalidate(UpdateCodes.TLS))
        assertFalse(InstallInvalidation.shouldInvalidate(UpdateCodes.CANCELLED))
    }

    @Test
    fun rejectedManifestDropsArmedHandoff() {
        val handoff = UpdateHandoff()
        val envelope = ManifestFixture().build()
        val authentic = verifierForTests().verifyAuthentic(envelope, now)
        handoff.arm(
            verifierForTests().verifyPolicy(authentic, installed, StoredUpdateState()),
            hash,
        )
        assertTrue(handoff.armed)
        // Coordinator applies invalidateInstall() on a rejected new manifest.
        handoff.reset()
        assertFalse(handoff.armed)
        assertTrue(handoff.current() == null)
    }

    @Test
    fun ordinaryCancelKeepsSameReleaseRetryable() {
        // After STATUS_FAILURE_ABORTED the artifact and verified manifest must survive, so the
        // same allowed release can be retried (sequence equality + same SHA-256).
        val envelope = ManifestFixture(sequence = 2).build()
        val stored = StoredUpdateState(
            sequence = 2,
            manifestSha256 = UpdateManifestParser.sha256Hex(envelope),
        )
        val result = gate(envelope, stored)
        assertTrue(result.retry)
    }

    // ===== single hand-off and session routing =====

    @Test
    fun duplicateHandoffIsIgnored() {
        val flight = SingleFlight()
        assertTrue(flight.tryEnter())
        assertTrue(flight.inFlight)
        assertFalse(flight.tryEnter())
        flight.exit()
        assertTrue(flight.tryEnter())
    }

    @Test
    fun resultsAreBoundToTheirSession() {
        assertTrue(SessionRouting.accepts(7, 7))
        assertFalse(SessionRouting.accepts(7, 8))
        // Unknown session ids (older callbacks) are not discarded.
        assertTrue(SessionRouting.accepts(7, null))
        assertTrue(SessionRouting.accepts(null, 8))
    }

    // ===== pending permission continuation =====

    @Test
    fun pendingIsRestoredOnlyBeforeTheTargetVersion() {
        assertTrue(PendingRestoreRules.shouldRestore(26, 25, paused = false))
        assertFalse(PendingRestoreRules.shouldRestore(26, 26, paused = false))
        assertFalse(PendingRestoreRules.shouldRestore(26, 27, paused = false))
    }

    @Test
    fun pendingIsNotRestoredWhilePaused() {
        assertFalse(PendingRestoreRules.shouldRestore(26, 25, paused = true))
    }
}
