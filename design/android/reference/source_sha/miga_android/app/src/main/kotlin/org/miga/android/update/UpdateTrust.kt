package org.miga.android.update

import java.security.KeyFactory
import java.security.MessageDigest
import java.security.interfaces.ECPublicKey
import java.security.spec.X509EncodedKeySpec
import java.util.Base64

/**
 * Pinned update verification keys (ARCH-A-SECURITY.md §5).
 *
 * Only SubjectPublicKeyInfo bytes are stored here; the private halves live offline
 * outside the repository and are used by tools/update-android/UpdateTool.java.
 * The SPKI SHA-256 is re-checked before a key is used, so a corrupted or swapped
 * constant cannot silently widen the trust store.
 */
internal object UpdateTrust {
    internal class Pin(val keyId: String, val spkiBase64: String, val spkiSha256: String)

    val pins: List<Pin> = listOf(
        Pin(
            keyId = "miga-upd-2026a",
            spkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEoY/KEGh9oFtBQGJjbDXGBnKICu/r9Cd6SrDiI6KJ2esSXHjC7wA0pKhHjGATGY/dnPoXWB2QT2UEOoDB4UK/Tg==",
            spkiSha256 = "c2f6bad3bc70de167766c05e68bb50a8b626069e9b06bf782e6e259776b7357a",
        ),
        Pin(
            keyId = "miga-upd-2026b",
            spkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAESr7dFyx5JVbsK9eVpHU4scB9MR4JkfV3m0Tz5F7Vg5tZFz7affHSnv9xcTUGgF08AXgLNJT0ZlIWB5KKNNJmPw==",
            spkiSha256 = "251c8989b20daf4b2abd1ab80fb731b6de72818232b31c23510facad0366374b",
        ),
    )

    /** key_id to public key; built once and never mutated at runtime. */
    val keys: Map<String, ECPublicKey> by lazy { load() }

    private fun load(): Map<String, ECPublicKey> {
        val factory = KeyFactory.getInstance("EC")
        val loaded = LinkedHashMap<String, ECPublicKey>()
        for (pin in pins) {
            val encoded = Base64.getDecoder().decode(pin.spkiBase64)
            val digest = MessageDigest.getInstance("SHA-256").digest(encoded)
            val actual = digest.joinToString("") { "%02x".format(it) }
            check(MessageDigest.isEqual(actual.toByteArray(), pin.spkiSha256.toByteArray())) {
                "pinned update key ${pin.keyId} does not match its SPKI digest"
            }
            val key = factory.generatePublic(X509EncodedKeySpec(encoded))
            loaded[pin.keyId] = requireP256(key)
        }
        return loaded
    }

    /**
     * The curve is pinned by the SPKI digest; this guard rejects any key whose field
     * size is not 256 bits so a non-P-256 key can never be used by mistake.
     */
    internal fun requireP256(key: java.security.PublicKey): ECPublicKey {
        val ec = key as? ECPublicKey ?: updateFailure(UpdateCodes.SIG_INVALID, "update key is not an EC key")
        if (ec.params.curve.field.fieldSize != 256) {
            updateFailure(UpdateCodes.SIG_INVALID, "update key is not P-256")
        }
        return ec
    }
}
