package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/**
 * End-to-end check of the committed Stage 1 manifest against the production pinned keys.
 * The envelope was produced by tools/update-android/UpdateTool.java with the offline key
 * miga-upd-2026a; only the public key is in the repository.
 */
class UpdateGoldenEnvelopeTest {
    private fun envelope(): ByteArray =
        checkNotNull(javaClass.getResourceAsStream("/update-stage1-envelope.json")) { "fixture is missing" }
            .use { it.readBytes() }

    private val installed = InstalledApp(
        packageName = "org.miga.android",
        versionCode = 24,
        versionName = "1.3.18-qa",
        signerSha256 = "d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04",
        sdkInt = 34,
        debuggable = false,
    )

    @Test
    fun pinnedTrustStoreAcceptsCommittedEnvelope() {
        val now = Instant.parse("2026-12-07T12:00:00Z").epochSecond
        val result = UpdateVerifier().verify(envelope(), installed, lastSequence = 0, nowSeconds = now)
        assertEquals("miga-upd-2026a", result.payload.keyId)
        assertEquals(1, result.payload.sequence)
        assertEquals(25, result.release.versionCode)
        assertEquals("1.3.19-qa", result.release.versionName)
        assertEquals("qa", result.payload.channel)
        assertEquals(19_270_363, result.release.size)
        assertEquals(64, result.manifestSha256.length)
    }

    @Test
    fun committedPayloadIsCanonicalAndSignatureIsDer() {
        val envelope = UpdateManifestParser.parseEnvelope(envelope())
        val payload = UpdateManifestParser.parsePayload(envelope.payloadBytes)
        CanonicalJson.requireCanonical(payload, envelope.payloadBytes)
        assertTrue(envelope.signatures.single().signature.first() == 0x30.toByte())
        assertTrue(String(envelope.payloadBytes, Charsets.UTF_8).contains("notes_ru"))
    }

    @Test
    fun committedEnvelopeIsRejectedByAnotherTrustStore() {
        val other = UpdateVerifier(keys = UpdateFixture.keys(), channel = "qa")
        val error = org.junit.Assert.assertThrows(UpdateException::class.java) {
            other.verify(envelope(), installed, 0, Instant.parse("2026-12-07T12:00:00Z").epochSecond)
        }
        assertEquals(UpdateCodes.KEY_UNKNOWN, error.code)
    }
}
