package org.miga.android.update

import java.security.MessageDigest
import java.security.Signature
import java.security.interfaces.ECPublicKey

/** Installed application identity used by the verifier (filled from PackageManager). */
internal data class InstalledApp(
    val packageName: String,
    val versionCode: Long,
    val versionName: String,
    val signerSha256: String,
    val sdkInt: Int,
    val debuggable: Boolean,
)

internal class VerifiedUpdate(
    val payload: UpdatePayload,
    val release: AndroidRelease,
    val manifestSha256: String,
    val verifiedAt: Long,
)

/**
 * Fail-closed verifier for the update manifest: ARCH-A-SECURITY.md §6 steps 2–11.
 *
 * Pipeline: envelope limits/base64 → bounded payload peek → key selection → signature
 * over the exact payload bytes → canonical re-serialisation → closed schema → channel →
 * monotonic sequence → validity window → revocation → platform/applicability/signer.
 * Any failure throws [UpdateException] and nothing is downloaded or installed.
 */
internal class UpdateVerifier(
    private val keys: Map<String, ECPublicKey> = UpdateTrust.keys,
    private val channel: String = UpdateDefaults.CHANNEL,
    private val packageName: String = UpdateDefaults.PACKAGE_NAME,
) {
    fun verify(
        envelopeBytes: ByteArray,
        installed: InstalledApp,
        lastSequence: Long,
        nowSeconds: Long,
        lastRevocationSequence: Long = 0,
        lastRevokedKeys: Set<String> = emptySet(),
    ): VerifiedUpdate {
        if (installed.packageName != packageName) {
            updateFailure(UpdateCodes.APK_IDENTITY, "installed package is not $packageName")
        }
        val envelope = UpdateManifestParser.parseEnvelope(envelopeBytes)
        val payloadJson = UpdateManifestParser.parsePayload(envelope.payloadBytes)
        val keyId = UpdateManifestParser.peekKeyId(payloadJson)
        keys[keyId] ?: updateFailure(UpdateCodes.KEY_UNKNOWN, "manifest key is not trusted")
        verifySignatures(envelope, keyId)
        CanonicalJson.requireCanonical(payloadJson, envelope.payloadBytes)
        val payload = UpdateManifestParser.toPayload(payloadJson)
        if (payload.keyId != keyId) updateFailure(UpdateCodes.SIG_INVALID, "envelope and payload key ids differ")
        if (payload.channel != channel) updateFailure(UpdateCodes.CHANNEL, "manifest channel differs from the build channel")
        if (payload.sequence <= lastSequence) updateFailure(UpdateCodes.SEQUENCE, "manifest sequence is not newer")
        verifyTime(payload, nowSeconds)
        verifyRevocation(payload, installed)
        if (payload.revocationSequence < lastRevocationSequence) {
            updateFailure(UpdateCodes.REVOKED, "revocation_sequence is lower than saved")
        }
        for (key in lastRevokedKeys) {
            if (key !in payload.revokedKeys) {
                updateFailure(UpdateCodes.KEY_REVOKED, "manifest drops previously revoked key $key")
            }
        }
        val release = verifyApplicability(payload, installed, nowSeconds)
        return VerifiedUpdate(
            payload = payload,
            release = release,
            manifestSha256 = UpdateManifestParser.sha256Hex(envelopeBytes),
            verifiedAt = nowSeconds,
        )
    }

    private fun verifySignatures(envelope: UpdateEnvelope, keyId: String) {
        if (envelope.signatures.isEmpty()) updateFailure(UpdateCodes.SIG_INVALID, "manifest is not signed")
        var coversPayloadKey = false
        for (entry in envelope.signatures) {
            val key = keys[entry.keyId] ?: updateFailure(UpdateCodes.KEY_UNKNOWN, "signature key is not trusted")
            if (entry.keyId == keyId) coversPayloadKey = true
            requireDerEcdsa(entry.signature)
            val verifier = try {
                Signature.getInstance("SHA256withECDSA").apply {
                    initVerify(key)
                    update(envelope.payloadBytes)
                }
            } catch (exception: Exception) {
                updateFailure(UpdateCodes.SIG_INVALID, "signature verifier is unavailable: ${exception.message}")
            }
            val valid = try {
                verifier.verify(entry.signature)
            } catch (_: Exception) {
                false
            }
            if (!valid) updateFailure(UpdateCodes.SIG_INVALID, "manifest signature is invalid")
        }
        if (!coversPayloadKey) updateFailure(UpdateCodes.SIG_INVALID, "payload key id is not covered by a signature")
    }

    /** Structural DER check so a P1363 (r||s) signature can never reach the JCA verifier. */
    private fun requireDerEcdsa(signature: ByteArray) {
        if (signature.size < 8 || signature.size > 80) updateFailure(UpdateCodes.SIG_INVALID, "signature length is invalid")
        if (signature[0] != 0x30.toByte()) updateFailure(UpdateCodes.SIG_INVALID, "signature is not a DER sequence")
        val contentLength = signature[1].toInt() and 0xFF
        if (contentLength and 0x80 != 0) updateFailure(UpdateCodes.SIG_INVALID, "signature length is not DER short form")
        if (2 + contentLength != signature.size) updateFailure(UpdateCodes.SIG_INVALID, "signature length is inconsistent")
        var position = readInteger(signature, 2)
        position = readInteger(signature, position)
        if (position != signature.size) updateFailure(UpdateCodes.SIG_INVALID, "signature has trailing bytes")
    }

    /** Validates one DER INTEGER at [offset] and returns the offset after it. */
    private fun readInteger(bytes: ByteArray, offset: Int): Int {
        if (offset + 2 > bytes.size || bytes[offset] != 0x02.toByte()) {
            updateFailure(UpdateCodes.SIG_INVALID, "signature integer is malformed")
        }
        val length = bytes[offset + 1].toInt() and 0xFF
        if (length < 1 || length > 33) updateFailure(UpdateCodes.SIG_INVALID, "signature integer is malformed")
        val end = offset + 2 + length
        if (end > bytes.size) updateFailure(UpdateCodes.SIG_INVALID, "signature integer is truncated")
        val first = bytes[offset + 2].toInt() and 0xFF
        if (first and 0x80 != 0) updateFailure(UpdateCodes.SIG_INVALID, "signature integer is negative")
        if (length > 1 && first == 0 && (bytes[offset + 3].toInt() and 0x80) == 0) {
            updateFailure(UpdateCodes.SIG_INVALID, "signature integer is not minimally encoded")
        }
        return end
    }

    private fun verifyTime(payload: UpdatePayload, nowSeconds: Long) {
        if (payload.generatedAt > nowSeconds + GENERATED_FUTURE_SECONDS) {
            updateFailure(UpdateCodes.NOT_YET, "manifest was generated in the future")
        }
        if (nowSeconds + CLOCK_SKEW_SECONDS < payload.notBefore) {
            updateFailure(UpdateCodes.NOT_YET, "manifest is not valid yet")
        }
        if (nowSeconds - CLOCK_SKEW_SECONDS > payload.notAfter) {
            updateFailure(UpdateCodes.EXPIRED, "manifest has expired")
        }
    }

    private fun verifyRevocation(payload: UpdatePayload, installed: InstalledApp) {
        if (payload.keyId in payload.revokedKeys) updateFailure(UpdateCodes.KEY_REVOKED, "signing key is revoked")
        if (payload.revoked) {
            val installedRevoked = installed.versionCode.toString() in payload.revokedReleases ||
                installed.versionName in payload.revokedReleases
            val message = if (installedRevoked) "installed version ${installed.versionName} is revoked" else "updates are revoked"
            updateFailure(UpdateCodes.REVOKED, message)
        }
        if (installed.versionCode.toString() in payload.revokedReleases ||
            installed.versionName in payload.revokedReleases
        ) {
            updateFailure(UpdateCodes.REVOKED, "installed version ${installed.versionName} is revoked")
        }
    }

    private fun verifyApplicability(payload: UpdatePayload, installed: InstalledApp, nowSeconds: Long): AndroidRelease {
        val release = payload.android
            ?: updateFailure(UpdateCodes.PLATFORM, "manifest has no Android update")
        if (release.versionCode <= installed.versionCode) {
            updateFailure(UpdateCodes.DOWNGRADE, "manifest version is not newer than the installed version")
        }
        if (installed.versionCode < release.minSupportedCode) {
            updateFailure(UpdateCodes.APPLICABILITY, "installed version is below min_supported_code")
        }
        if (installed.sdkInt < release.minSdk) {
            updateFailure(UpdateCodes.APPLICABILITY, "device SDK is below min_sdk")
        }
        if (release.signerSha256 != installed.signerSha256) {
            updateFailure(UpdateCodes.APK_SIGNER, "update signer differs from the installed signer")
        }
        if (release.versionName.isBlank()) updateFailure(UpdateCodes.SCHEMA, "version_name is empty")
        return release
    }

    companion object {
        const val CLOCK_SKEW_SECONDS = 600L
        const val GENERATED_FUTURE_SECONDS = 3600L
    }
}
