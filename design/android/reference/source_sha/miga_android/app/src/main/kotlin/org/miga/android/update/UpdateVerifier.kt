package org.miga.android.update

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

/**
 * Result of the authentication step: the payload is signed, canonical, schema-valid and
 * inside its validity window. No policy (sequence/revocation/applicability) was applied.
 */
internal class AuthenticManifest(
    val payload: UpdatePayload,
    val manifestSha256: String,
    val verifiedAt: Long,
    /** Every key id that signed the envelope; the authority gate checks all of them. */
    val signerKeyIds: Set<String> = emptySet(),
)

internal class VerifiedUpdate(
    val payload: UpdatePayload,
    val release: AndroidRelease,
    val manifestSha256: String,
    val verifiedAt: Long,
    /** True when the same manifest (sequence + SHA-256) was accepted again after a retry. */
    val retry: Boolean = false,
    /** True when the installed release is revoked: updating to a trusted fix is still allowed. */
    val installedRevoked: Boolean = false,
    /** True when the offered release is revoked: installation is refused. */
    val offeredRevoked: Boolean = false,
)

/**
 * Fail-closed verifier for the update manifest: ARCH-A-SECURITY.md §6 and
 * ARCH-A-REVOCATION.md §3–§4.
 *
 * Verification is split so revocation can be persisted before any policy early-return:
 *  - [verifyAuthentic]: envelope limits/base64 → bounded payload peek → key selection →
 *    signature over the exact payload bytes → canonical re-serialisation → closed schema →
 *    channel → validity window;
 *  - [verifyPolicy]: replay/retry matrix → revocation → platform/applicability/signer.
 * [verify] keeps the single-call facade used by tests.
 */
internal class UpdateVerifier(
    private val keys: Map<String, ECPublicKey> = UpdateTrust.keys,
    private val channel: String = UpdateDefaults.CHANNEL,
    private val packageName: String = UpdateDefaults.PACKAGE_NAME,
    /**
     * D1: the origin the manifest was fetched from. Artifacts resolve as origin + signed
     * `path`, so the same signed manifest works on the official host and on any owner VPS
     * while the artifact can never move to a different host.
     */
    private val origin: String = UpdateDefaults.SOURCE_ORIGIN,
    private val allowLocalSource: Boolean = BuildConfigBinding.localSourceEnabled(),
) {
    fun verifyAuthentic(envelopeBytes: ByteArray, nowSeconds: Long): AuthenticManifest {
        val envelope = UpdateManifestParser.parseEnvelope(envelopeBytes)
        val payloadJson = UpdateManifestParser.parsePayload(envelope.payloadBytes)
        val keyId = UpdateManifestParser.peekKeyId(payloadJson)
        keys[keyId] ?: updateFailure(UpdateCodes.KEY_UNKNOWN, "manifest key is not trusted")
        verifySignatures(envelope, keyId)
        CanonicalJson.requireCanonical(payloadJson, envelope.payloadBytes)
        val payload = UpdateManifestParser.toPayload(payloadJson)
        if (payload.keyId != keyId) updateFailure(UpdateCodes.SIG_INVALID, "envelope and payload key ids differ")
        if (payload.channel != channel) updateFailure(UpdateCodes.CHANNEL, "manifest channel differs from the build channel")
        verifyTime(payload, nowSeconds)
        return AuthenticManifest(
            payload = payload,
            manifestSha256 = UpdateManifestParser.sha256Hex(envelopeBytes),
            verifiedAt = nowSeconds,
            signerKeyIds = envelope.signatures.map { it.keyId }.toSet(),
        )
    }

    /**
     * R1 authority gate (read-only). It uses only already saved revocation state:
     *  - any signer key id in saved `revokedKeys` → `UPD_KEY_REVOKED`, nothing may be written;
     *  - a manifest that revokes its own signing key is allowed only as a revocation-only
     *    manifest (no platform block); if it offers an install it is refused with no writes.
     * A still-trusted key is allowed to publish new revocations.
     */
    fun verifySignerAuthority(authentic: AuthenticManifest, stored: StoredUpdateState) {
        val payload = authentic.payload
        val signers = authentic.signerKeyIds + payload.keyId
        val revokedSigners = signers.filter { it in stored.revokedKeys }
        if (revokedSigners.isNotEmpty()) {
            updateFailure(UpdateCodes.KEY_REVOKED, "manifest signer is already revoked: ${revokedSigners.first()}")
        }
        val selfRevoked = signers.any { it in payload.revokedKeys }
        if (selfRevoked && payload.android != null) {
            updateFailure(UpdateCodes.KEY_REVOKED, "a self-revoked key cannot offer an install")
        }
    }

    fun verifyPolicy(
        authentic: AuthenticManifest,
        installed: InstalledApp,
        stored: StoredUpdateState,
    ): VerifiedUpdate {
        if (installed.packageName != packageName) {
            updateFailure(UpdateCodes.APK_IDENTITY, "installed package is not $packageName")
        }
        verifySignerAuthority(authentic, stored)
        val payload = authentic.payload
        // R4: a signed pause blocks any manifest that is not strictly newer than the pause.
        if (PauseRules.blocks(stored, payload.sequence)) {
            updateFailure(
                UpdateCodes.REVOKED,
                "channel is paused by the signed manifest seq=${stored.pauseSequence}",
            )
        }
        val decision = UpdateStateRules.sequenceDecision(stored, payload.sequence, authentic.manifestSha256)
        when (decision) {
            SequenceDecision.REPLAY ->
                updateFailure(UpdateCodes.SEQUENCE, "manifest sequence is lower than the saved sequence")
            SequenceDecision.CONFLICT -> updateFailure(
                UpdateCodes.SEQUENCE_CONFLICT,
                "manifest changed without sequence increase: saved=${stored.manifestSha256}, " +
                    "candidate=${authentic.manifestSha256}, sequence=${payload.sequence}",
            )
            SequenceDecision.ACCEPT, SequenceDecision.RETRY -> Unit
        }
        val effectiveReleases = stored.revokedReleases + payload.revokedReleases
        val installedRevoked = UpdateStateRules.isReleaseRevoked(
            effectiveReleases, installed.versionCode, installed.versionName,
        )
        verifyRevocation(payload, stored)
        val release = verifyApplicability(payload, installed, installedRevoked)
        val offeredRevoked = UpdateStateRules.isReleaseRevoked(
            effectiveReleases, release.versionCode, release.versionName,
        )
        if (offeredRevoked) {
            val both = if (installedRevoked) "installed and offered versions are revoked" else "offered version is revoked"
            updateFailure(UpdateCodes.REVOKED_OFFERED, both)
        }
        return VerifiedUpdate(
            payload = payload,
            release = release,
            manifestSha256 = authentic.manifestSha256,
            verifiedAt = authentic.verifiedAt,
            retry = decision == SequenceDecision.RETRY,
            installedRevoked = installedRevoked,
            offeredRevoked = false,
        )
    }

    /**
     * R3: single revalidation entry before PackageInstaller. Re-runs authentication (TTL,
     * signature), the signer authority, current key/version revocation, applicability,
     * sequence/retry binding and the artifact binding against freshly read state, and
     * rejects a verification older than [MAX_VERIFICATION_AGE_SECONDS].
     *
     * @param verifiedAt the moment the manifest was first accepted by `check()`.
     */
    fun verifyInstall(
        envelopeBytes: ByteArray,
        installed: InstalledApp,
        stored: StoredUpdateState,
        artifactSha256: String,
        artifactSize: Long,
        verifiedAt: Long,
        nowSeconds: Long,
    ): VerifiedUpdate {
        if (nowSeconds - verifiedAt > MAX_VERIFICATION_AGE_SECONDS) {
            updateFailure(UpdateCodes.VERIFICATION_STALE, "verification is older than ${MAX_VERIFICATION_AGE_SECONDS / 60} minutes")
        }
        val authentic = verifyAuthentic(envelopeBytes, nowSeconds)
        val release = authentic.payload.android
            ?: updateFailure(UpdateCodes.PLATFORM, "manifest has no Android update")
        if (release.sha256 != artifactSha256 || release.size != artifactSize) {
            updateFailure(UpdateCodes.HASH, "artifact is not bound to the signed manifest")
        }
        return verifyPolicy(authentic, installed, stored)
    }

    fun verify(
        envelopeBytes: ByteArray,
        installed: InstalledApp,
        stored: StoredUpdateState,
        nowSeconds: Long,
    ): VerifiedUpdate = verifyPolicy(verifyAuthentic(envelopeBytes, nowSeconds), installed, stored)

    /** Facade with primitive state, kept for tests and simple call sites. */
    fun verify(
        envelopeBytes: ByteArray,
        installed: InstalledApp,
        lastSequence: Long,
        nowSeconds: Long,
        lastManifestSha256: String? = null,
        lastRevocationSequence: Long = 0,
        lastRevokedKeys: Set<String> = emptySet(),
        lastRevokedReleases: Set<String> = emptySet(),
        lastKeyId: String? = null,
    ): VerifiedUpdate = verify(
        envelopeBytes,
        installed,
        StoredUpdateState(
            sequence = lastSequence,
            manifestSha256 = lastManifestSha256,
            keyId = lastKeyId,
            revocationSequence = lastRevocationSequence,
            revokedKeys = lastRevokedKeys,
            revokedReleases = lastRevokedReleases,
        ),
        nowSeconds,
    )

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

    /**
     * R1.7/R2.5: monotonic revocation and the "no forgotten revocation" rule stay in force.
     * The candidate release is checked separately by the caller (R2.1 `offeredRevoked`), and
     * a revoked installed release is never a refusal by itself (R2.3).
     */
    private fun verifyRevocation(payload: UpdatePayload, stored: StoredUpdateState) {
        if (payload.revocationSequence < stored.revocationSequence) {
            updateFailure(UpdateCodes.REVOKED, "revocation_sequence is lower than the saved one")
        }
        val droppedKeys = stored.revokedKeys - payload.revokedKeys
        if (droppedKeys.isNotEmpty()) {
            updateFailure(UpdateCodes.KEY_REVOKED, "manifest drops previously revoked key ${droppedKeys.first()}")
        }
        val effectiveKeys = stored.revokedKeys + payload.revokedKeys
        if (payload.keyId in effectiveKeys) updateFailure(UpdateCodes.KEY_REVOKED, "signing key is revoked")
        if (payload.revoked) {
            val message = if (payload.android != null) {
                "revoked:true contradicts an offered release for this platform"
            } else {
                "updates are revoked"
            }
            updateFailure(UpdateCodes.REVOKED, message)
        }
    }

    private fun verifyApplicability(payload: UpdatePayload, installed: InstalledApp, installedRevoked: Boolean): AndroidRelease {
        val release = payload.android
            ?: updateFailure(UpdateCodes.PLATFORM, "manifest has no Android update")
        if (release.versionCode <= installed.versionCode) {
            updateFailure(UpdateCodes.DOWNGRADE, "manifest version is not newer than the installed version")
        }
        // R2.6: a revoked installed release may move to a non-revoked fix even below min_supported.
        if (!installedRevoked && installed.versionCode < release.minSupportedCode) {
            updateFailure(UpdateCodes.APPLICABILITY, "installed version is below min_supported_code")
        }
        if (installed.sdkInt < release.minSdk) {
            updateFailure(UpdateCodes.APPLICABILITY, "device SDK is below min_sdk")
        }
        if (release.signerSha256 != installed.signerSha256) {
            updateFailure(UpdateCodes.APK_SIGNER, "update signer differs from the installed signer")
        }
        if (release.versionName.isBlank()) updateFailure(UpdateCodes.SCHEMA, "version_name is empty")
        // D1: the artifact URL is the manifest origin plus the signed origin-relative path;
        // the source site is transport only and cannot redirect the artifact elsewhere.
        if (!allowLocalSource && !release.url.startsWith("/update/releases/")) {
            updateFailure(UpdateCodes.URL, "artifact path is not origin-relative")
        }
        return release.copy(url = UpdateOrigin.trim(origin) + release.url)
    }

    companion object {
        const val CLOCK_SKEW_SECONDS = 600L
        const val GENERATED_FUTURE_SECONDS = 3600L
        /** R3.4: a cached verification older than this must be replaced by a full check. */
        const val MAX_VERIFICATION_AGE_SECONDS = 900L
    }
}
