package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.KeyFactory
import java.security.interfaces.ECPublicKey
import java.security.spec.X509EncodedKeySpec
import java.time.Instant
import java.util.Base64

/**
 * Frozen cross-language update vectors.
 *
 * The schema-2 manifest in `update-v2-vector.json` is the same byte sequence verified by the
 * .NET library (`tools/update-manifest/testdata-v2`) and by the Python verifier
 * (`tools/update-manifest/python/test_miga_manifest_verify.py`), so the Kotlin parser is
 * checked for parity with the two other implementations. The v1 Stage 1 envelope is kept as
 * a negative vector: a MIGA-1 client reads schema 2 only and must reject it.
 */
class UpdateGoldenEnvelopeTest {
    @Test fun envelopeAllowsTheFullPayloadWithoutRelaxingDecodedJsonLimits() {
        fun envelope(size: Int): ByteArray {
            val data = Base64.getEncoder().encodeToString(ByteArray(size))
            return """{"schema":1,"payload":"$data","signatures":[{"key_id":"test","alg":"ES256-DER","sig":"AQ=="}]}""".toByteArray()
        }
        for (size in listOf(6144, 6189, UpdateManifestParser.MAX_PAYLOAD_BYTES)) {
            assertEquals(size, UpdateManifestParser.parseEnvelope(envelope(size)).payloadBytes.size)
        }
        assertThrows(UpdateException::class.java) {
            UpdateManifestParser.parseEnvelope(envelope(UpdateManifestParser.MAX_PAYLOAD_BYTES + 1))
        }
        assertThrows(UpdateException::class.java) {
            CanonicalJson.parse("\"" + "a".repeat(8193) + "\"", UpdateCodes.SCHEMA)
        }
    }

    private fun resource(name: String): ByteArray =
        checkNotNull(javaClass.getResourceAsStream("/$name")) { "$name is missing" }.use { it.readBytes() }

    private val installed = InstalledApp(
        packageName = "org.miga.android",
        versionCode = 28,
        versionName = "1.3.39-qa",
        signerSha256 = "d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04",
        sdkInt = 34,
        debuggable = false,
    )

    private fun vectorKeys(): Map<String, ECPublicKey> {
        val root = CanonicalJson.parse(String(resource("update-v2-keyring.json"), Charsets.UTF_8),
            UpdateCodes.SCHEMA) as JObject
        val keys = root.values["keys"] as JArray
        return keys.values.associate { element ->
            val entry = element as JObject
            val keyId = (entry.values["key_id"] as JString).value
            val spki = Base64.getDecoder().decode((entry.values["public_key_spki"] as JString).value)
            val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(spki)) as ECPublicKey
            keyId to key
        }
    }

    @Test
    fun frozenV2VectorIsAcceptedByTheSharedKeyring() {
        val now = Instant.parse("2026-12-07T12:00:00Z").epochSecond
        val verifier = UpdateVerifier(keys = vectorKeys(), channel = "qa")
        val result = verifier.verify(resource("update-v2-vector.json"), installed, lastSequence = 0, nowSeconds = now)
        assertEquals("stage1-v2-fixture-2026a", result.payload.keyId)
        assertEquals(100L, result.payload.sequence)
        assertEquals(29L, result.release.versionCode)
        assertEquals("1.3.40-qa", result.release.versionName)
        assertEquals("qa", result.payload.channel)
        // D1: the artifact resolves on the manifest origin through the signed path.
        assertTrue(result.release.url.endsWith("/update/releases/1.3.40/MIGA-1.3.40.apk"))
        assertTrue(result.manifestSha256.length == 64)
    }

    @Test
    fun frozenV2VectorPayloadIsCanonicalAndSignatureIsDer() {
        val envelope = UpdateManifestParser.parseEnvelope(resource("update-v2-vector.json"))
        val payload = UpdateManifestParser.parsePayload(envelope.payloadBytes)
        CanonicalJson.requireCanonical(payload, envelope.payloadBytes)
        assertTrue(envelope.signatures.single().signature.first() == 0x30.toByte())
        assertEquals(1, envelope.schema)
        val payloadRoot = payload as JObject
        assertEquals(2L, (payloadRoot.values["schema"] as JNumber).value)
    }

    @Test
    fun legacyV1EnvelopeIsRejectedByTheSchema2Client() {
        val now = Instant.parse("2026-12-07T12:00:00Z").epochSecond
        val failure = assertThrows(UpdateException::class.java) {
            UpdateVerifier().verify(resource("update-stage1-envelope.json"), installed, 0, now)
        }
        assertEquals(UpdateCodes.SCHEMA, failure.code)
    }

    @Test
    fun v2VectorIsRejectedByAnotherTrustStore() {
        val now = Instant.parse("2026-12-07T12:00:00Z").epochSecond
        val other = UpdateVerifier(keys = UpdateFixture.keys(), channel = "qa")
        val failure = assertThrows(UpdateException::class.java) {
            other.verify(resource("update-v2-vector.json"), installed, 0, now)
        }
        assertEquals(UpdateCodes.KEY_UNKNOWN, failure.code)
    }
}
