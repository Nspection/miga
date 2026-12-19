package org.miga.android.update

import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.time.Instant
import java.util.Base64

/** Test-only keys and manifest builders. No production private key is involved. */
internal object UpdateFixture {
    const val KEY_ID = "miga-test-key"
    const val ROTATION_KEY_ID = "miga-test-rotation"
    const val SIGNER = "d35c82d75ece6f1e69d035934c5603a18d8a78a4a01ef69968005f34aeea1e04"
    const val OTHER_SIGNER = "b6b424d2c0f2b8d6dfae2c7cbd78d3f2ce0b1d1fdf1c0f8e0bcf3e8c1f6a4d2b"
    const val PACKAGE = "org.miga.android"
    const val HASH = "1111111111111111111111111111111111111111111111111111111111111111"

    /** 2027-01-15T08:00:00Z */
    const val NOW = 1_800_000_000L

    val keyPair: KeyPair = generate()
    val rotationKeyPair: KeyPair = generate()

    fun keys(): Map<String, ECPublicKey> = mapOf(
        KEY_ID to keyPair.public as ECPublicKey,
        ROTATION_KEY_ID to rotationKeyPair.public as ECPublicKey,
    )

    fun installed(
        versionCode: Long = 24,
        versionName: String = "1.3.18-qa",
        signer: String = SIGNER,
        sdkInt: Int = 34,
        debuggable: Boolean = false,
    ) = InstalledApp(PACKAGE, versionCode, versionName, signer, sdkInt, debuggable)

    fun sign(bytes: ByteArray, keyPair: KeyPair = this.keyPair): ByteArray {
        val signature = Signature.getInstance("SHA256withECDSA")
        signature.initSign(keyPair.private)
        signature.update(bytes)
        return signature.sign()
    }

    fun base64(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)

    private fun generate(): KeyPair {
        val generator = KeyPairGenerator.getInstance("EC")
        generator.initialize(ECGenParameterSpec("secp256r1"))
        return generator.generateKeyPair()
    }
}

/** One signed manifest with overridable fields; every override maps to a negative test. */
internal class ManifestFixture(
    val versionCode: Long = 25,
    val versionName: String = "1.3.19-qa",
    val path: String = "/update/releases/1.3.19/MIGA-1.3.19-qa.apk",
    val size: Long = 23_525_421,
    val sha256: String = UpdateFixture.HASH,
    val minSdk: Int = 29,
    val minSupportedCode: Long = 23,
    val signerSha256: String = UpdateFixture.SIGNER,
    val keyId: String = UpdateFixture.KEY_ID,
    val sequence: Long = 2,
    val channel: String = "qa",
    val product: String = "miga",
    val purpose: String = "miga-update-manifest-v2",
    val revoked: Boolean = false,
    val revokedReleases: List<String> = emptyList(),
    val revokedKeys: List<String> = emptyList(),
    val revocationSequence: Long = 0,
    val generatedAt: Long = UpdateFixture.NOW - 60,
    val notBefore: Long = UpdateFixture.NOW - 3600,
    val notAfter: Long = UpdateFixture.NOW + 86_400,
    val includeAndroid: Boolean = true,
    val extraFields: Map<String, JsonValue> = emptyMap(),
) {
    fun androidObject(): JObject = JObject(linkedMapOf(
        "min_sdk" to JNumber(minSdk.toLong()),
        "min_supported_code" to JNumber(minSupportedCode),
        "notes_ru" to JString("Обновление механизма обновлений."),
        "sha256" to JString(sha256),
        "signer_sha256" to JString(signerSha256),
        "size" to JNumber(size),
        "path" to JString(path),
        "version_code" to JNumber(versionCode),
        "version_name" to JString(versionName),
    ))

    fun payloadJson(): JObject {
        val values = linkedMapOf<String, JsonValue>(
            "channel" to JString(channel),
            "generated_at" to JString(timestamp(generatedAt)),
            "key_id" to JString(keyId),
            "not_after" to JString(timestamp(notAfter)),
            "not_before" to JString(timestamp(notBefore)),
            "product" to JString(product),
            "purpose" to JString(purpose),
            "revocation_sequence" to JNumber(revocationSequence),
            "revoked" to JBool(revoked),
            "revoked_keys" to JArray(revokedKeys.map { JString(it) }),
            "revoked_releases" to JArray(revokedReleases.map { JString(it) }),
            "schema" to JNumber(2),
            "sequence" to JNumber(sequence),
        )
        if (includeAndroid) values["android"] = androidObject()
        extraFields.forEach { (name, value) -> values[name] = value }
        return JObject(values)
    }

    fun payloadBytes(): ByteArray = CanonicalJson.write(payloadJson())

    fun envelope(
        payload: ByteArray = payloadBytes(),
        keyPair: KeyPair = UpdateFixture.keyPair,
        signatureKeyId: String = keyId,
    ): ByteArray = envelopeOf(payload, listOf(Triple("ES256-DER", signatureKeyId, UpdateFixture.sign(payload, keyPair))))

    fun envelopeOf(payload: ByteArray, signatures: List<Triple<String, String, ByteArray>>): ByteArray {
        val entries = signatures.joinToString(",") { (algorithm, signKeyId, bytes) ->
            "{\"alg\":\"$algorithm\",\"key_id\":\"$signKeyId\",\"sig\":\"${UpdateFixture.base64(bytes)}\"}"
        }
        val text = "{\"payload\":\"${UpdateFixture.base64(payload)}\",\"schema\":1,\"signatures\":[$entries]}"
        return text.toByteArray(Charsets.UTF_8)
    }

    fun build(): ByteArray = envelope()

    private fun timestamp(epochSeconds: Long): String = Instant.ofEpochSecond(epochSeconds).toString()
}

internal fun verifierForTests() = UpdateVerifier(keys = UpdateFixture.keys(), channel = "qa")
