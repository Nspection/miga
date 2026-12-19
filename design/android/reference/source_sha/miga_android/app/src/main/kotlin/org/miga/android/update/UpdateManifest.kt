package org.miga.android.update

import java.net.URI
import java.security.MessageDigest
import java.time.Instant
import java.util.Base64

/**
 * Signed manifest (envelope + payload) for the Android update channel.
 * Wire format and validation order: ARCH-A-SECURITY.md §2–§6.
 */
internal class UpdateEnvelope(
    val schema: Int,
    val payloadBytes: ByteArray,
    val signatures: List<SignatureEntry>,
)

internal class SignatureEntry(
    val keyId: String,
    val algorithm: String,
    val signature: ByteArray,
)

internal data class AndroidRelease(
    val versionCode: Long,
    val versionName: String,
    val url: String,
    val size: Long,
    val sha256: String,
    val minSdk: Int,
    val minSupportedCode: Long,
    val signerSha256: String,
    val notesRu: String,
)

internal data class UpdatePayload(
    val schema: Int,
    val purpose: String,
    val product: String,
    val channel: String,
    val keyId: String,
    val sequence: Long,
    val generatedAt: Long,
    val notBefore: Long,
    val notAfter: Long,
    val revoked: Boolean,
    val revokedReleases: List<String>,
    val revokedKeys: List<String>,
    val revocationSequence: Long,
    val android: AndroidRelease?,
)

internal object UpdateManifestParser {
    const val MAX_ENVELOPE_BYTES = 96 * 1024
    const val MAX_PAYLOAD_BYTES = 64 * 1024
    private const val MAX_SIGNATURES = 2

    private val timestamp = Regex("\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}Z")
    private val hex64 = Regex("[0-9a-f]{64}")
    private val keyIdPattern = Regex("[a-z0-9._-]{1,48}")

    fun parseEnvelope(bytes: ByteArray): UpdateEnvelope {
        if (bytes.isEmpty()) updateFailure(UpdateCodes.ENVELOPE, "manifest is empty")
        if (bytes.size > MAX_ENVELOPE_BYTES) updateFailure(UpdateCodes.ENVELOPE, "manifest is larger than 96 KiB")
        val text = decodeUtf8(bytes, UpdateCodes.ENVELOPE)
        val root = CanonicalJson.parse(text, UpdateCodes.ENVELOPE) as? JObject
            ?: updateFailure(UpdateCodes.ENVELOPE, "manifest root is not an object")
        requireNoExtra(root, setOf("schema", "payload", "signatures"), UpdateCodes.ENVELOPE)
        val schema = root.requireInteger("schema", UpdateCodes.ENVELOPE)
        if (schema != 1L) updateFailure(UpdateCodes.ENVELOPE, "unsupported envelope schema")
        val payloadText = root.requireString("payload", UpdateCodes.ENVELOPE)
        val payload = StrictBase64.decode(payloadText, UpdateCodes.BASE64, MAX_PAYLOAD_BYTES)
        val signaturesJson = root["signatures"] as? JArray
            ?: updateFailure(UpdateCodes.ENVELOPE, "signatures are missing")
        if (signaturesJson.values.isEmpty() || signaturesJson.values.size > MAX_SIGNATURES) {
            updateFailure(UpdateCodes.ENVELOPE, "manifest must carry one or two signatures")
        }
        val seen = HashSet<String>()
        val signatures = signaturesJson.values.map { element ->
            val entry = element as? JObject ?: updateFailure(UpdateCodes.ENVELOPE, "signature entry is not an object")
            requireNoExtra(entry, setOf("key_id", "alg", "sig"), UpdateCodes.ENVELOPE)
            val keyId = entry.requireString("key_id", UpdateCodes.ENVELOPE)
            if (!keyIdPattern.matches(keyId)) updateFailure(UpdateCodes.ENVELOPE, "signature key id is invalid")
            val algorithm = entry.requireString("alg", UpdateCodes.ENVELOPE)
            if (algorithm != "ES256-DER") updateFailure(UpdateCodes.SIG_INVALID, "unsupported signature algorithm")
            val signature = StrictBase64.decode(entry.requireString("sig", UpdateCodes.ENVELOPE), UpdateCodes.BASE64, 512)
            if (!seen.add(keyId)) updateFailure(UpdateCodes.ENVELOPE, "duplicate signature key id")
            SignatureEntry(keyId, algorithm, signature)
        }
        return UpdateEnvelope(schema.toInt(), payload, signatures)
    }

    fun parsePayload(raw: ByteArray): JsonValue {
        if (raw.isEmpty()) updateFailure(UpdateCodes.ENVELOPE, "payload is empty")
        if (raw.size > MAX_PAYLOAD_BYTES) updateFailure(UpdateCodes.ENVELOPE, "payload is larger than 64 KiB")
        val text = decodeUtf8(raw, UpdateCodes.ENVELOPE)
        return CanonicalJson.parse(text, UpdateCodes.SCHEMA)
    }

    /** Bounded peek used to select the verification key before the signature is checked. */
    fun peekKeyId(payload: JsonValue): String {
        val root = payload as? JObject ?: updateFailure(UpdateCodes.SCHEMA, "payload root is not an object")
        val schema = root.requireInteger("schema")
        if (schema != 2L) updateFailure(UpdateCodes.SCHEMA, "unsupported payload schema")
        return root.requireString("key_id")
    }

    fun toPayload(payload: JsonValue): UpdatePayload {
        val root = payload as? JObject ?: updateFailure(UpdateCodes.SCHEMA, "payload root is not an object")
        requireNoExtra(root, setOf(
            "schema", "purpose", "product", "channel", "key_id", "sequence", "generated_at",
            "not_before", "not_after", "revoked", "revoked_releases", "revoked_keys",
            "revocation_sequence", "windows", "android",
        ))
        val schema = root.requireInteger("schema")
        if (schema != 2L) updateFailure(UpdateCodes.SCHEMA, "unsupported payload schema")
        val purpose = root.requireString("purpose")
        if (purpose != "miga-update-manifest-v2") updateFailure(UpdateCodes.SCHEMA, "unexpected purpose")
        val product = root.requireString("product")
        if (product != "miga") updateFailure(UpdateCodes.SCHEMA, "unexpected product")
        val channel = root.requireString("channel")
        if (channel != "qa" && channel != "stable") updateFailure(UpdateCodes.SCHEMA, "unexpected channel")
        val keyId = root.requireString("key_id")
        if (!keyIdPattern.matches(keyId)) updateFailure(UpdateCodes.SCHEMA, "invalid key id")
        val sequence = root.requireInteger("sequence")
        if (sequence < 1) updateFailure(UpdateCodes.SCHEMA, "sequence must be positive")
        val generatedAt = root.requireTimestamp("generated_at")
        val notBefore = root.requireTimestamp("not_before")
        val notAfter = root.requireTimestamp("not_after")
        if (notAfter <= notBefore) updateFailure(UpdateCodes.SCHEMA, "not_after is not after not_before")
        if (generatedAt < notBefore || generatedAt > notAfter) {
            updateFailure(UpdateCodes.SCHEMA, "generated_at is outside the validity window")
        }
        val revoked = root.requireBoolean("revoked")
        val revokedReleases = (root["revoked_releases"] as? JArray
            ?: updateFailure(UpdateCodes.SCHEMA, "revoked_releases is missing"))
            .values.map { element ->
                when (element) {
                    is JNumber -> element.value.toString()
                    is JString -> element.value
                    else -> updateFailure(UpdateCodes.SCHEMA, "revoked_releases holds an unsupported value")
                }
            }
        val revokedKeys = (root["revoked_keys"] as? JArray
            ?: updateFailure(UpdateCodes.SCHEMA, "revoked_keys is missing"))
            .values.map { element -> (element as? JString)?.value ?: updateFailure(UpdateCodes.SCHEMA, "revoked_keys holds a non-string") }
        val revocationSequence = root.requireInteger("revocation_sequence")
        if (revocationSequence < 0) updateFailure(UpdateCodes.SCHEMA, "revocation_sequence must not be negative")
        (root["windows"] as? JObject)?.let { windows ->
            requireNoExtra(windows, setOf(
                "product_version", "path", "size", "sha256", "app_sha256", "service_sha256",
                "windivert_sha256", "min_os_build", "min_supported", "notes_ru", "msp",
            ))
            (windows["msp"] as? JObject)?.let { msp ->
                requireNoExtra(msp, setOf("path", "size", "sha256", "base_product_version"))
            }
        }
        val android = (root["android"] as? JObject)?.let { block -> androidRelease(block) }
        return UpdatePayload(
            schema = schema.toInt(), purpose = purpose, product = product, channel = channel,
            keyId = keyId, sequence = sequence, generatedAt = generatedAt, notBefore = notBefore,
            notAfter = notAfter, revoked = revoked, revokedReleases = revokedReleases,
            revokedKeys = revokedKeys, revocationSequence = revocationSequence, android = android,
        )
    }

    internal fun androidRelease(block: JObject): AndroidRelease {
        requireNoExtra(block, setOf(
            "version_code", "version_name", "path", "size", "sha256", "min_sdk",
            "min_supported_code", "signer_sha256", "notes_ru",
        ))
        val versionCode = block.requireInteger("version_code")
        if (versionCode < 1) updateFailure(UpdateCodes.SCHEMA, "version_code must be positive")
        val versionName = block.requireString("version_name")
        if (versionName.isBlank() || versionName.length > 64) updateFailure(UpdateCodes.SCHEMA, "version_name is invalid")
        val path = block.requireString("path")
        requireArtifactPath(path, ".apk")
        val size = block.requireInteger("size")
        if (size <= 0 || size > UpdateDefaults.MAX_ARTIFACT_BYTES) updateFailure(UpdateCodes.SCHEMA, "artifact size is out of range")
        val sha256 = block.requireString("sha256")
        if (!hex64.matches(sha256)) updateFailure(UpdateCodes.SCHEMA, "sha256 is invalid")
        val minSdk = block.requireInteger("min_sdk")
        if (minSdk < 1 || minSdk > 100) updateFailure(UpdateCodes.SCHEMA, "min_sdk is invalid")
        val minSupportedCode = block.requireInteger("min_supported_code")
        if (minSupportedCode < 0) updateFailure(UpdateCodes.SCHEMA, "min_supported_code is invalid")
        val signerSha256 = block.requireString("signer_sha256")
        if (!hex64.matches(signerSha256)) updateFailure(UpdateCodes.SCHEMA, "signer_sha256 is invalid")
        val notesRu = (block["notes_ru"] as? JString)?.value
        if (notesRu != null && notesRu.length > 2000) updateFailure(UpdateCodes.SCHEMA, "notes_ru is too long")
        return AndroidRelease(
            versionCode = versionCode, versionName = versionName, url = path, size = size,
            sha256 = sha256, minSdk = minSdk.toInt(), minSupportedCode = minSupportedCode,
            signerSha256 = signerSha256, notesRu = notesRu.orEmpty(),
        )
    }

    /**
     * D1: the artifact is addressed by an origin-relative path with exactly one level of
     * decoding. The path never carries a scheme, host, query, fragment, backslash, dot
     * segment or percent-encoding, so it always resolves on the manifest origin.
     */
    private fun requireArtifactPath(path: String, extension: String) {
        if (path.isEmpty() || path.length > 512) updateFailure(UpdateCodes.SCHEMA, "artifact path length is out of range")
        for (character in path) {
            val code = character.code
            if (code < 0x20 || code > 0x7e) updateFailure(UpdateCodes.SCHEMA, "artifact path contains a control or non-ASCII character")
            if (character in "%\\?#") updateFailure(UpdateCodes.SCHEMA, "artifact path contains a forbidden character")
        }
        if (!path.startsWith("/update/releases/")) updateFailure(UpdateCodes.SCHEMA, "artifact path must start with /update/releases/")
        if (path.contains("//") || path.contains("://")) updateFailure(UpdateCodes.SCHEMA, "artifact path has an empty segment or scheme")
        for (segment in path.substring(1).split("/")) {
            if (segment.isEmpty() || segment == "." || segment == ".." || segment.length > 128) {
                updateFailure(UpdateCodes.SCHEMA, "artifact path has an invalid segment")
            }
            val allowed = segment.all { it.isLetterOrDigit() || it in "._-" }
            if (!allowed || !segment.first().isLetterOrDigit()) {
                updateFailure(UpdateCodes.SCHEMA, "artifact path segment is invalid")
            }
        }
        if (!path.endsWith(extension)) updateFailure(UpdateCodes.SCHEMA, "artifact path has an unexpected extension")
    }

    fun sha256Hex(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    private fun decodeUtf8(bytes: ByteArray, code: String): String {
        val text = String(bytes, Charsets.UTF_8)
        if (!text.toByteArray(Charsets.UTF_8).contentEquals(bytes)) {
            updateFailure(code, "text is not valid UTF-8")
        }
        if (text.startsWith('\uFEFF')) updateFailure(code, "byte order mark is not allowed")
        return text
    }

    private fun requireNoExtra(root: JObject, allowed: Set<String>, code: String = UpdateCodes.SCHEMA) {
        root.values.keys.firstOrNull { it !in allowed }?.let { unknown ->
            updateFailure(code, "unknown field '$unknown'")
        }
    }

    private operator fun JObject.get(name: String): JsonValue? = values[name]

    private fun JObject.requireString(name: String, code: String = UpdateCodes.SCHEMA): String =
        (values[name] as? JString)?.value ?: updateFailure(code, "field '$name' must be a string")

    private fun JObject.requireInteger(name: String, code: String = UpdateCodes.SCHEMA): Long =
        (values[name] as? JNumber)?.value ?: updateFailure(code, "field '$name' must be an integer")

    private fun JObject.requireBoolean(name: String): Boolean =
        (values[name] as? JBool)?.value ?: updateFailure(UpdateCodes.SCHEMA, "field '$name' must be a boolean")

    private fun JObject.requireTimestamp(name: String): Long {
        val text = requireString(name)
        if (!timestamp.matches(text)) updateFailure(UpdateCodes.SCHEMA, "field '$name' is not an RFC 3339 UTC timestamp")
        val instant = try {
            Instant.parse(text)
        } catch (_: Exception) {
            updateFailure(UpdateCodes.SCHEMA, "field '$name' is not a valid timestamp")
        }
        if (instant.toString() != text) updateFailure(UpdateCodes.SCHEMA, "field '$name' is not in canonical form")
        return instant.epochSecond
    }

    /** Strict standard base64: padding required, no whitespace, canonical re-encoding. */
    internal object StrictBase64 {
        private val alphabet = Regex("[A-Za-z0-9+/]+={0,2}")

        fun decode(text: String, code: String, maxBytes: Int): ByteArray {
            if (text.isEmpty() || text.length % 4 != 0 || !alphabet.matches(text)) {
                updateFailure(code, "base64 value is not canonical")
            }
            val bytes = try {
                Base64.getDecoder().decode(text)
            } catch (_: IllegalArgumentException) {
                updateFailure(code, "base64 value is not canonical")
            }
            if (bytes.size > maxBytes) updateFailure(code, "decoded value is too large")
            if (Base64.getEncoder().encodeToString(bytes) != text) updateFailure(code, "base64 value is not canonical")
            return bytes
        }
    }
}

internal object UpdateDefaults {
    /**
     * MIGA-1 (D4): the official origin from the build, overridden only by the trusted
     * packaging system through the Gradle parameter `migaUpdateSourceOrigin` (seed).
     * The manifest lives at the fixed path below on every source; artifacts are resolved by
     * the signed origin-relative `path` of the manifest.
     */
    const val OFFICIAL_ORIGIN = "https://45.90.16.221"
    @JvmField
    val SOURCE_ORIGIN: String = org.miga.android.BuildConfig.UPDATE_SOURCE_ORIGIN.ifBlank { OFFICIAL_ORIGIN }
    const val CHANNEL = org.miga.android.BuildConfig.UPDATE_CHANNEL
    const val MANIFEST_PATH = "/update/$CHANNEL/v2/manifest.json"
    const val PACKAGE_NAME = "org.miga.android"
    const val MAX_ARTIFACT_BYTES = 250L * 1024 * 1024
    const val MANIFEST_TIMEOUT_MS = 20_000
    const val DOWNLOAD_TIMEOUT_MS = 60_000
    const val MAX_RESPONSE_BYTES = UpdateManifestParser.MAX_ENVELOPE_BYTES
}
