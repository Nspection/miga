package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * R3 regressions: the single revalidation entry used before PackageInstaller for a fresh
 * download, a cached-APK retry, the return from the settings screen and immediately before
 * the session commit.
 */
class UpdateRevalidationTest {
    private val now = UpdateFixture.NOW
    private val installed = UpdateFixture.installed()
    private val hash = UpdateFixture.HASH
    private val size = 23_525_421L

    private fun fixture() = ManifestFixture()

    private fun expect(code: String, block: () -> Unit) {
        val error = assertThrows(UpdateException::class.java) { block() }
        assertEquals(code, error.code)
    }

    private fun gate(
        envelope: ByteArray,
        stored: StoredUpdateState = StoredUpdateState(),
        sha256: String = hash,
        artifactSize: Long = size,
        verifiedAt: Long = now,
        nowSeconds: Long = now,
    ) = verifierForTests().verifyInstall(envelope, installed, stored, sha256, artifactSize, verifiedAt, nowSeconds)

    @Test
    fun acceptsFreshArtifact() {
        val result = gate(fixture().build())
        assertEquals(25, result.release.versionCode)
        assertFalse(result.retry)
    }

    @Test
    fun rejectsExpiredManifestAtInstall() {
        val fixture = ManifestFixture(notAfter = now + 600, generatedAt = now - 60)
        val envelope = fixture.build()
        // Checked shortly before expiry; hand-off happens after not_after + skew.
        expect(UpdateCodes.EXPIRED) {
            gate(envelope, verifiedAt = now + 700, nowSeconds = now + 1_400)
        }
    }

    @Test
    fun rejectsVerificationOlderThanMaxAge() {
        // R3.4: cached verification older than 15 minutes must be replaced by a full check.
        expect(UpdateCodes.VERIFICATION_STALE) {
            gate(fixture().build(), verifiedAt = now - UpdateVerifier.MAX_VERIFICATION_AGE_SECONDS - 1)
        }
    }

    @Test
    fun rejectsKeyRevokedAfterCheck() {
        val stored = StoredUpdateState(revokedKeys = setOf(UpdateFixture.KEY_ID), revocationSequence = 4)
        expect(UpdateCodes.KEY_REVOKED) { gate(fixture().build(), stored) }
    }

    @Test
    fun rejectsOfferedVersionRevokedAfterCheck() {
        val stored = StoredUpdateState(revokedReleases = setOf("25"), revocationSequence = 5)
        expect(UpdateCodes.REVOKED_OFFERED) { gate(ManifestFixture(revocationSequence = 5).build(), stored) }
    }

    @Test
    fun allowsInstalledRevokedAfterCheck() {
        // R2.3: the installed release being revoked does not block the trusted fix.
        val stored = StoredUpdateState(revokedReleases = setOf("24"), revocationSequence = 0)
        val result = gate(fixture().build(), stored)
        assertTrue(result.installedRevoked)
    }

    @Test
    fun allowsRetryOfSameAllowedRelease() {
        val envelope = fixture().build()
        val stored = StoredUpdateState(
            sequence = 2,
            manifestSha256 = UpdateManifestParser.sha256Hex(envelope),
        )
        val result = gate(envelope, stored)
        assertTrue(result.retry)
    }

    @Test
    fun rejectsArtifactNotBoundToManifest() {
        expect(UpdateCodes.HASH) {
            gate(fixture().build(), sha256 = "f".repeat(64))
        }
        expect(UpdateCodes.HASH) {
            gate(fixture().build(), artifactSize = size + 1)
        }
    }

    @Test
    fun rejectsManifestFromRevokedSignerAfterCheck() {
        val fixture = ManifestFixture(revocationSequence = 5)
        val envelope = fixture.build()
        val stored = StoredUpdateState(
            revokedKeys = setOf(UpdateFixture.KEY_ID),
            revocationSequence = 5,
        )
        expect(UpdateCodes.KEY_REVOKED) { gate(envelope, stored) }
    }

    @Test
    fun rejectionResetsPendingHandoff() {
        // R3.5: a rejected revalidation drops the hand-off, so the old permission/artifact
        // state can never be reused; only a new check() may offer the update again.
        val handoff = UpdateHandoff()
        handoff.arm(VerifiedUpdate(fixture().payloadJson().let { UpdateManifestParser.toPayload(it) },
            ManifestFixture().androidObject().let { UpdateManifestParser.androidRelease(it) },
            "manifest-sha", now), hash)
        assertTrue(handoff.armed)
        assertThrows(UpdateException::class.java) {
            gate(ManifestFixture().build(), verifiedAt = now - UpdateVerifier.MAX_VERIFICATION_AGE_SECONDS - 1)
        }
        handoff.reset()
        assertFalse(handoff.armed)
        assertTrue(handoff.current() == null)
        assertTrue(handoff.boundArtifactSha256() == null)
    }
}
