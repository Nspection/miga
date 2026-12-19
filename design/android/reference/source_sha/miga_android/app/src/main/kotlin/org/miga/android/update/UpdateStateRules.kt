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
    /** Sequence of the signed `revoked:true` manifest that paused the channel; 0 = not paused. */
    val pauseSequence: Long = 0,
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
 * MIGA-11 point 10: local-APK fallback is offered only after a failed download when a
 * signed manifest was already verified and is still held in memory. A user-picked
 * manifest is never accepted in the normal flow.
 */
internal object UpdateFallback {
    private val downloadCodes = setOf(
        UpdateCodes.FETCH, UpdateCodes.SOURCE_UNREACHABLE, UpdateCodes.TLS, UpdateCodes.STORAGE,
        UpdateCodes.SIZE, UpdateCodes.HASH, UpdateCodes.URL, UpdateCodes.LOCAL_SOURCE,
    )
    private val rejectedLocalFileCodes = setOf(UpdateCodes.APK_IDENTITY, UpdateCodes.APK_SIGNER)

    fun isDownloadError(state: UpdateUiState): Boolean =
        state.stage == UpdateStage.FAILED && state.failurePhase == UpdateFailurePhase.BEFORE_INSTALL &&
            (state.errorCode in downloadCodes ||
                state.errorCode in rejectedLocalFileCodes && state.fallbackManifestAvailable)

    fun visible(state: UpdateUiState): Boolean = isDownloadError(state)

    fun canInstall(state: UpdateUiState): Boolean = isDownloadError(state) && state.fallbackManifestAvailable
}

/**
 * MIGA-11 point 10: one-shot presentation rules for a manual check result. The UI keeps
 * the last handled check id in hoisted saveable state, so background checks and returning
 * to the screen never trigger the scroll/toast again.
 */
internal object UpdateManualResult {
    fun scrollTarget(state: UpdateUiState, pageVisible: Boolean, handledId: Long): Long? =
        if (pageVisible && state.manualCheck && state.stage == UpdateStage.AVAILABLE &&
            state.checkId != 0L && state.checkId != handledId) state.checkId else null

    fun shouldToastNoUpdate(state: UpdateUiState, pageVisible: Boolean, handledId: Long): Boolean =
        pageVisible && state.manualCheck && state.stage == UpdateStage.NO_UPDATE &&
            state.checkId != 0L && state.checkId != handledId

    fun isCheckFailure(state: UpdateUiState): Boolean =
        state.stage == UpdateStage.FAILED && state.failurePhase == UpdateFailurePhase.CHECK

    fun shouldConsumeCheckFailure(state: UpdateUiState, handledId: Long): Boolean =
        state.manualCheck && isCheckFailure(state) && state.checkId != 0L && state.checkId != handledId

    fun shouldConsumeAway(state: UpdateUiState, pageVisible: Boolean, handledId: Long): Boolean =
        !pageVisible && state.manualCheck && state.checkId != 0L && state.checkId != handledId &&
            state.stage in setOf(UpdateStage.AVAILABLE, UpdateStage.NO_UPDATE, UpdateStage.FAILED)
}

/**
 * Signed pause (`revoked:true`). The pause is authenticated and persisted, so it survives a
 * restart and blocks every install from a cached artifact. It is lifted only by a newer
 * trusted manifest (`sequence > pauseSequence`, `revoked:false`) that passes the full
 * policy; a newer revocation-only manifest keeps the channel paused.
 */
internal object PauseRules {
    fun isPaused(stored: StoredUpdateState): Boolean = stored.pauseSequence > 0

    /** P0: a `revoked:true` refusal with an active pause is a channel state, not an error. */
    fun isPausedState(code: String, pausedWarning: String?): Boolean =
        code == UpdateCodes.REVOKED && pausedWarning != null

    fun blocks(stored: StoredUpdateState, candidateSequence: Long): Boolean =
        isPaused(stored) && candidateSequence <= stored.pauseSequence

    fun recordPause(stored: StoredUpdateState, sequence: Long): StoredUpdateState =
        stored.copy(pauseSequence = maxOf(stored.pauseSequence, sequence))

    fun lift(stored: StoredUpdateState): StoredUpdateState =
        if (stored.pauseSequence == 0L) stored else stored.copy(pauseSequence = 0)
}

/**
 * Codex round 4: rejecting a *new* manifest invalidates the previously allowed install so
 * retry, return-from-settings and pre-commit cannot reuse the old APK. Transport failures
 * keep the already verified manifest; an ordinary system-dialog cancel stays retryable.
 */
internal object InstallInvalidation {
    private val keep = setOf(
        UpdateCodes.FETCH,
        UpdateCodes.TLS,
        UpdateCodes.CANCELLED,
        UpdateCodes.STORAGE,
    )

    fun shouldInvalidate(code: String): Boolean = code !in keep
}

/** Guards one PackageInstaller hand-off against double taps and repeated onResume calls. */
internal class SingleFlight {
    @Volatile
    private var active = false

    val inFlight: Boolean get() = active

    fun tryEnter(): Boolean {
        if (active) return false
        active = true
        return true
    }

    fun exit() {
        active = false
    }
}

/** Keeps PackageInstaller status callbacks bound to the session that produced them. */
internal object SessionRouting {
    fun accepts(activeSessionId: Int?, eventSessionId: Int?): Boolean =
        activeSessionId == null || eventSessionId == null || activeSessionId == eventSessionId
}

/** Decides whether a pending permission continuation is restored after process death. */
internal object PendingRestoreRules {
    fun shouldRestore(
        pendingVersionCode: Long,
        installedVersionCode: Long,
        paused: Boolean,
    ): Boolean = !paused && installedVersionCode < pendingVersionCode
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

/** Only an explicit settings launch in this process can resume installation automatically. */
internal class PermissionReturn {
    private var waiting = false

    fun arm() { waiting = true }
    fun consume(): Boolean = waiting.also { waiting = false }
}

internal enum class InstallSessionState { PROMPT, RUNNING, GONE, UNKNOWN }

internal fun classifySession(exists: Boolean, active: Boolean, isSealed: Boolean, requestedConfirmation: Boolean) = when {
    !exists -> InstallSessionState.GONE
    // Process death can leave a marker before Android receives commit().
    !active && (!isSealed || requestedConfirmation) -> InstallSessionState.PROMPT
    else -> InstallSessionState.RUNNING
}
