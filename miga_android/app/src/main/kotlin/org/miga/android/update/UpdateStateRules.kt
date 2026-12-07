package org.miga.android.update

/**
 * Persisted update state: two independent counters (ARCH-A-REVOCATION.md §3).
 *
 * [sequence] is the accepted-artifact counter (F-04), [revocationSequence] is the
 * revocation counter. Evidence files for R2: [manifestSha256] is the SHA-256 of the
 * signed envelope that produced [sequence].
 */
internal data class StoredUpdateState(
    val sequence: Long = 0,
    val manifestSha256: String? = null,
    val keyId: String? = null,
    val revocationSequence: Long = 0,
    val revokedKeys: Set<String> = emptySet(),
    val revokedReleases: Set<String> = emptySet(),
)

internal enum class SequenceDecision { ACCEPT, RETRY, CONFLICT, REPLAY }

/**
 * Pure rules for replay protection. Kept free of Android types so the JVM tests cover
 * exactly the same decisions the DataStore-backed store performs.
 */
internal object UpdateStateRules {
    /** ARCH-A-SECURITY.md §9: on divergence the maximum of both stores wins. */
    fun effective(primary: Long?, witness: Long?): Long = maxOf(primary ?: 0L, witness ?: 0L)

    fun diverges(primary: Long?, witness: Long?): Boolean =
        primary != null && witness != null && primary != witness && witness > primary

    /**
     * R2 matrix (ARCH-A-REVOCATION.md §4):
     *  - candidate > saved → accept;
     *  - candidate == saved and the same manifest SHA-256 → idempotent retry;
     *  - candidate == saved with another SHA-256 (or without a saved hash) → conflict;
     *  - candidate < saved → replay.
     */
    fun sequenceDecision(
        stored: StoredUpdateState,
        candidateSequence: Long,
        candidateSha256: String?,
    ): SequenceDecision = when {
        candidateSequence > stored.sequence -> SequenceDecision.ACCEPT
        candidateSequence < stored.sequence -> SequenceDecision.REPLAY
        stored.manifestSha256 == null -> SequenceDecision.CONFLICT
        candidateSha256 != null && stored.manifestSha256 == candidateSha256 -> SequenceDecision.RETRY
        else -> SequenceDecision.CONFLICT
    }

    /**
     * R1.3/R1.4: counters never decrease and the revocation sets only grow. A manifest
     * with an older `revocation_sequence` cannot roll the stored revocation back.
     */
    fun mergeRevocation(stored: StoredUpdateState, payload: UpdatePayload): StoredUpdateState {
        if (payload.revocationSequence < stored.revocationSequence) return stored
        return stored.copy(
            revocationSequence = payload.revocationSequence,
            revokedKeys = stored.revokedKeys + payload.revokedKeys,
            revokedReleases = stored.revokedReleases + payload.revokedReleases,
        )
    }

    /** Records an accepted artifact without touching the revocation counter (F-04/R2.4). */
    fun acceptArtifact(
        stored: StoredUpdateState,
        sequence: Long,
        keyId: String,
        manifestSha256: String,
    ): StoredUpdateState = stored.copy(sequence = sequence, keyId = keyId, manifestSha256 = manifestSha256)

    /** Release identifiers use both the numeric code and the human version name. */
    fun isReleaseRevoked(
        revokedReleases: Set<String>,
        versionCode: Long,
        versionName: String,
    ): Boolean = versionCode.toString() in revokedReleases || versionName in revokedReleases
}

/**
 * B: state of a pending hand-off to PackageInstaller. It is armed only after the pre-install
 * gate accepted the manifest and the artifact; any rejection (expiry, revocation,
 * applicability, binding mismatch) resets it together with the cached artifact and session,
 * so a stale install permission or a saved APK can never be reused.
 */
internal class UpdateHandoff {
    private var update: VerifiedUpdate? = null
    private var boundSha256: String? = null

    val armed: Boolean get() = update != null && boundSha256 != null

    fun arm(update: VerifiedUpdate, artifactSha256: String) {
        this.update = update
        this.boundSha256 = artifactSha256
    }

    fun current(): VerifiedUpdate? = update

    fun boundArtifactSha256(): String? = boundSha256

    fun reset() {
        update = null
        boundSha256 = null
    }
}
