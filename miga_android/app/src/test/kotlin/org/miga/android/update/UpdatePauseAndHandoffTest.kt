package org.miga.android.update

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.runBlocking
import java.time.Instant
import org.junit.Assert.assertNull
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Codex round 4 regressions: signed pause (`revoked:true`), invalidation of an old allowed
 * install when a new manifest is rejected, single-flight hand-off and pending-restore rules.
 */
class UpdatePauseAndHandoffTest {
    @Test
    fun permissionReturnIsExplicitAndConsumedOnce() {
        val permission = PermissionReturn()
        assertFalse(permission.consume())
        permission.arm()
        assertTrue(permission.consume())
        assertFalse(permission.consume())
        permission.arm()
        assertFalse(PermissionReturn().consume()) // process recreation with a cached APK
    }

    private val now = UpdateFixture.NOW
    private val installed = UpdateFixture.installed()
    private val hash = UpdateFixture.HASH
    private val size = 23_525_421L

    private fun expect(code: String, block: () -> Unit) {
        val error = assertThrows(UpdateException::class.java) { block() }
        assertEquals(code, error.code)
    }

    private fun gate(
        envelope: ByteArray,
        stored: StoredUpdateState,
        verifiedAt: Long = now,
        nowSeconds: Long = now,
    ) = verifierForTests().verifyInstall(envelope, installed, stored, hash, size, verifiedAt, nowSeconds)

    @Test
    fun revokedWarningTracksOnlyTheCurrentProposal() {
        val source = UpdateSource(UpdateSourceKind.SITE, "https://example.org", UpdateSourcePriority.SELECTED)
        fun fix(code: Long) = verifierForTests().verify(
            ManifestFixture(versionCode = code, versionName = "1.3.$code-qa", revokedReleases = listOf("24")).build(),
            installed, 0, now)
        fun offer(update: VerifiedUpdate) = UpdateOffer.from(source, update, installed, source.channel)
        val first = fix(25)
        val next = fix(26)
        val available = UpdateUiState(stage = UpdateStage.AVAILABLE, installedVersionName = installed.versionName,
            installedVersionCode = installed.versionCode, installedRevoked = first.installedRevoked, release = first.release)
            .withCurrentProposal(first, offer(first), true, false)
        val warning = UpdateTexts.revokedInstalled(installed.versionName)
        val firstWarning = UpdateTexts.revokedInstalledFix(installed.versionName, first.release.versionName)
        assertEquals(firstWarning, available.revokedWarning)
        for (lost in listOf(
            available.copy(stage = UpdateStage.IDLE, release = null),
            available.copy(stage = UpdateStage.IDLE, release = null, manualCheckCancelled = true),
            available.copy(stage = UpdateStage.FAILED, release = null, failurePhase = UpdateFailurePhase.BEFORE_INSTALL),
            available.copy(stage = UpdateStage.FAILED, failurePhase = UpdateFailurePhase.INSTALL),
            available.copy(stage = UpdateStage.NEEDS_PERMISSION).withoutPendingInstall(),
        )) {
            assertEquals(warning, lost.withCurrentProposal(null, null, false, false).revokedWarning)
        }
        val failed = available.copy(stage = UpdateStage.FAILED, failurePhase = UpdateFailurePhase.CHECK)
            .withCurrentProposal(first, null, true, false)
        assertTrue(failed.fallbackManifestAvailable)
        assertEquals(warning, failed.revokedWarning)
        assertEquals(warning, available.withCurrentProposal(first, null, true, false).revokedWarning)
        assertEquals(firstWarning, available.copy(localSource = true)
            .withCurrentProposal(first, null, true, true).revokedWarning)
        val replacement = available.copy(release = next.release)
        assertEquals(warning, replacement.withCurrentProposal(next, offer(first), true, false).revokedWarning)
        assertEquals(UpdateTexts.revokedInstalledFix(installed.versionName, next.release.versionName),
            replacement.withCurrentProposal(next, offer(next), true, false).revokedWarning)
        assertNull(replacement.copy(installedRevoked = false).withCurrentProposal(next, offer(next), true, false).revokedWarning)
    }

    // ===== signed pause =====

    @Test
    fun revokedManifestRecordsPauseAndOffersNoInstall() {
        val fixture = ManifestFixture(
            sequence = 5,
            revoked = true,
            includeAndroid = false,
            revokedReleases = listOf("24"),
        )
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        verifierForTests().verifySignerAuthority(authentic, StoredUpdateState())
        val paused = PauseRules.recordPause(StoredUpdateState(), authentic.payload.sequence)
        assertEquals(5, paused.pauseSequence)
        assertTrue(PauseRules.isPaused(paused))
        expect(UpdateCodes.REVOKED) {
            verifierForTests().verifyPolicy(authentic, installed, paused)
        }
    }

    @Test
    fun signedPauseBlocksCachedArtifactAtRevalidation() {
        // Codex scenario: dialog cancelled, then a valid signed revoked:true manifest arrives;
        // "retry" must not hand the old APK to PackageInstaller.
        val oldEnvelope = ManifestFixture(sequence = 5).build()
        val paused = StoredUpdateState(pauseSequence = 6)
        expect(UpdateCodes.REVOKED) { gate(oldEnvelope, paused) }
    }

    @Test
    fun pauseBlocksEvenEqualSequence() {
        val envelope = ManifestFixture(sequence = 6).build()
        expect(UpdateCodes.REVOKED) { gate(envelope, StoredUpdateState(pauseSequence = 6)) }
    }

    @Test
    fun newerTrustedManifestLiftsPause() {
        val envelope = ManifestFixture(sequence = 7).build()
        val paused = StoredUpdateState(pauseSequence = 6)
        val result = gate(envelope, paused)
        assertEquals(7, result.payload.sequence)
        val lifted = PauseRules.lift(paused)
        assertFalse(PauseRules.isPaused(lifted))
        assertEquals(0, lifted.pauseSequence)
    }

    @Test
    fun newerRevocationOnlyManifestKeepsPause() {
        val fixture = ManifestFixture(sequence = 7, includeAndroid = false, revoked = true)
        val authentic = verifierForTests().verifyAuthentic(fixture.build(), now)
        val paused = PauseRules.recordPause(StoredUpdateState(pauseSequence = 6), authentic.payload.sequence)
        assertEquals(7, paused.pauseSequence)
        assertTrue(PauseRules.isPaused(paused))
    }

    @Test
    fun revocationMergeDoesNotClearPause() {
        val stored = StoredUpdateState(revocationSequence = 2, pauseSequence = 5)
        val payload = ManifestFixture(revocationSequence = 3).payloadJson()
            .let { UpdateManifestParser.toPayload(it) }
        val merged = UpdateStateRules.mergeRevocation(stored, payload)
        assertEquals(5, merged.pauseSequence)
        assertEquals(3, merged.revocationSequence)
    }

    @Test
    fun revokedHandoffWithdrawsLocalAndOnlineOffersBeforeHistoryWrite() = runBlocking {
        val source = UpdateSource(UpdateSourceKind.SITE, "https://a.example.org", UpdateSourcePriority.SELECTED,
            revision = 9)
        val bytes = ManifestFixture(sequence = 6).build()
        val candidate = gate(bytes, StoredUpdateState())
        val old = UpdateLastCheckRecord(Instant.EPOCH, UpdateLastCheckRecord.OUTCOME_AVAILABLE, null,
            candidate.release.versionName, origin = source.origin, revision = source.revision,
            versionCode = candidate.release.versionCode)
        assertFalse(UpdateException(UpdateCodes.HASH, "bad APK").isRevocation)
        for (stored in listOf(StoredUpdateState(pauseSequence = 7),
                StoredUpdateState(revokedKeys = setOf(UpdateFixture.KEY_ID)),
                StoredUpdateState(revokedReleases = setOf(candidate.release.versionCode.toString())))) {
            var rejected: UpdateException? = null
            assertNull(recoverDownloadAuthorization(UpdateManifestAuthorization(bytes, candidate), null,
                verifierForTests(), installed, stored, now) { rejected = it })
            val error = requireNotNull(rejected)
            assertTrue(error.isRevocation)
            for (stage in listOf(UpdateStage.DOWNLOADING, UpdateStage.VERIFYING,
                    UpdateStage.NEEDS_PERMISSION, UpdateStage.INSTALLING)) {
                for (local in listOf(true, false)) {
                    val origin = source.origin.takeUnless { local }
                    val snapshot = source.revocationSnapshot(error, origin)
                    val state = UpdateUiState(stage = stage, busy = true, release = candidate.release,
                        artifactReady = true, fallbackManifestAvailable = true, localSource = local,
                        localManifestName = "manifest", localApkName = "apk", transferStatus = "download",
                        latestCheck = UpdateCheckSnapshot(source, old))
                        .finishRevocationCheck(snapshot, error, stored = null)
                    assertNull(state.release)
                    assertNull(state.localManifestName)
                    assertNull(state.localApkName)
                    assertNull(state.transferStatus)
                    assertFalse(state.busy || state.localSource || state.artifactReady || state.fallbackManifestAvailable)
                    val history = state.checkHistory(source, UpdateCheckHistory(old))
                    val record = requireNotNull(history.completed)
                    assertEquals(origin, record.origin)
                    assertEquals(source.revision, record.revision)
                    assertNull(record.version)
                    assertEquals(if (error.signedPause) UpdateStage.PAUSED else UpdateStage.FAILED, state.stage)
                    assertTrue(snapshot.writeHistory { throw java.io.IOException() } is java.io.IOException)
                    assertEquals(history, state.checkHistory(source, UpdateCheckHistory(old)))
                }
            }
        }
    }

    @Test
    fun pauseIsAStateNotAnError() {
        val source = UpdateSource(UpdateSourceKind.SITE, "https://a.example.org", UpdateSourcePriority.SELECTED)
        val paused = StoredUpdateState(pauseSequence = 6)
        val error = assertThrows(UpdateException::class.java) {
            gate(ManifestFixture(sequence = 6).build(), paused)
        }
        val snapshot = source.revocationSnapshot(error, source.origin)
        val state = UpdateUiState().finishRevocationCheck(snapshot, error, stored = null)
        assertEquals(UpdateStage.PAUSED, state.stage)
        assertNull(state.errorCode)
        assertEquals(UpdateTexts.paused(), state.pausedWarning)
        val lifted = PauseRules.lift(paused)
        val newer = gate(ManifestFixture(sequence = 7).build(), paused)
        val offer = UpdateLastCheckRecord(Instant.now(), UpdateLastCheckRecord.OUTCOME_AVAILABLE, null,
            newer.release.versionName, origin = source.origin, versionCode = newer.release.versionCode)
        val accepted = state.withWarnings(lifted).copy(stage = UpdateStage.AVAILABLE,
            latestCheck = UpdateCheckSnapshot(source, offer), installedVersionName = installed.versionName,
            installedVersionCode = installed.versionCode)
        assertNull(accepted.pausedWarning)
        val effective = accepted.checkHistory(source, UpdateCheckHistory(snapshot.completed))
        assertTrue(updatesSettingsStatus(accepted, effective).second)
    }

    @Test
    fun pauseAndRevocationReplaceOfferCancellationAndBusyHistory() = runBlocking {
        val source = UpdateSource(UpdateSourceKind.SITE, "https://a.example.org", UpdateSourcePriority.SELECTED,
            revision = 7)
        val paused = StoredUpdateState(pauseSequence = 6, revokedReleases = setOf("24"))
        val pause = assertThrows(UpdateException::class.java) {
            gate(ManifestFixture(sequence = 6).build(), paused)
        }
        assertTrue(pause.signedPause)
        val contradiction = assertThrows(UpdateException::class.java) {
            gate(ManifestFixture(sequence = 7, revoked = true).build(), paused)
        }
        assertEquals(UpdateCodes.REVOKED, contradiction.code)
        assertFalse(contradiction.signedPause)
        val offer = UpdateLastCheckRecord(Instant.EPOCH, UpdateLastCheckRecord.OUTCOME_AVAILABLE,
            null, "1.4.21", origin = source.origin, revision = source.revision, versionCode = 52)
        val busy = offer.copy(outcome = UpdateLastCheckRecord.OUTCOME_FAILED, code = UpdateCodes.SOURCE_UNREACHABLE,
            busyOrigin = source.origin)
        for (old in listOf(UpdateCheckHistory(offer), UpdateCheckHistory(offer, true), UpdateCheckHistory(busy))) {
            for (error in listOf(pause, contradiction, UpdateException(UpdateCodes.KEY_REVOKED, "key"),
                    UpdateException(UpdateCodes.REVOKED_OFFERED, "release"))) {
                val snapshot = source.revocationSnapshot(error, source.origin)
                val record = requireNotNull(snapshot.completed)
                val state = UpdateUiState(stage = UpdateStage.CHECKING, busy = true, checkingDelivery = UpdateDelivery.SITE,
                    installedVersionName = installed.versionName, installedVersionCode = installed.versionCode,
                    manualCheckCancelled = old.cancelled, sourceBusy = old.completed == busy,
                    latestCheck = UpdateCheckSnapshot(source, old.completed, old.cancelled),
                    pausedWarning = "old", installedRevoked = true, fixAvailable = true, artifactReady = true)
                    .finishRevocationCheck(snapshot, error, paused)
                assertFalse(state.busy || state.sourceBusy || state.manualCheckCancelled || state.artifactReady)
                assertNull(state.checkingDelivery)
                assertEquals(source.origin, state.checkOrigin)
                assertEquals(source.revision, record.revision)
                assertEquals(UpdateTexts.revokedInstalled(installed.versionName), state.revokedWarning)
                assertEquals(UpdateTexts.paused(), state.pausedWarning)
                assertEquals(error === pause, checkFailureSourceStatus(UpdateDelivery.SITE, error.code, error.signedPause) == null)
                if (error === pause) {
                    assertEquals(UpdateStage.PAUSED, state.stage)
                    assertNull(state.errorCode)
                    assertNull(state.failurePhase)
                    assertEquals("Обновления приостановлены.", lastResultText(record))
                } else {
                    assertEquals(UpdateStage.FAILED, state.stage)
                    assertEquals(error.code, state.errorCode)
                    assertEquals(UpdateFailurePhase.CHECK, state.failurePhase)
                    assertEquals(UpdateSourceTexts.REVOKED, lastResultText(record))
                }
                for (reject in listOf(false, true)) {
                    var disk = old
                    val failure = snapshot.writeHistory {
                        if (reject) throw java.io.IOException("disk full")
                        disk = UpdateCheckHistory(it)
                    }
                    assertEquals(reject, failure != null)
                    assertEquals(if (reject) old else UpdateCheckHistory(record), disk)
                    val history = state.checkHistory(source, disk)
                    assertEquals(UpdateCheckHistory(record), history)
                    assertFalse(record.isSourceBusy(source.origin))
                    assertEquals((if (error === pause) "Обновления приостановлены"
                        else "Проверка не удалась · источник не изменён") to false, updatesSettingsStatus(state, history))
                    assertEquals(old, state.checkHistory(source.copy(revision = 8), old))
                }
                val cleared = state.withWarnings(PauseRules.lift(StoredUpdateState(pauseSequence = 6)))
                assertNull(cleared.pausedWarning)
                assertNull(cleared.revokedWarning)
            }
        }
    }

    @Test
    fun warningReadPropagatesCancellation() {
        assertThrows(CancellationException::class.java) {
            runBlocking { readWarningState { throw CancellationException() } }
        }
        assertNull(runBlocking { readWarningState { throw java.io.IOException() } })
    }

    // ===== invalidation of the previously allowed install =====

    @Test
    fun rejectingNewManifestInvalidatesCachedInstall() {
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.REVOKED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.KEY_REVOKED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.REVOKED_OFFERED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.SEQUENCE_CONFLICT))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.EXPIRED))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.VERIFICATION_STALE))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.DOWNGRADE))
        assertTrue(InstallInvalidation.shouldInvalidate(UpdateCodes.PLATFORM))
    }

    @Test
    fun transportFailureAndOrdinaryCancelKeepTheVerifiedInstall() {
        assertFalse(InstallInvalidation.shouldInvalidate(UpdateCodes.FETCH))
        assertFalse(InstallInvalidation.shouldInvalidate(UpdateCodes.TLS))
        assertFalse(InstallInvalidation.shouldInvalidate(UpdateCodes.CANCELLED))
    }

    @Test
    fun rejectedManifestDropsArmedHandoff() {
        val handoff = UpdateHandoff()
        val envelope = ManifestFixture().build()
        val authentic = verifierForTests().verifyAuthentic(envelope, now)
        handoff.arm(
            verifierForTests().verifyPolicy(authentic, installed, StoredUpdateState()),
            hash,
        )
        assertTrue(handoff.armed)
        // Coordinator applies invalidateInstall() on a rejected new manifest.
        handoff.reset()
        assertFalse(handoff.armed)
        assertTrue(handoff.current() == null)
    }

    @Test
    fun ordinaryCancelKeepsSameReleaseRetryable() {
        // After STATUS_FAILURE_ABORTED the artifact and verified manifest must survive, so the
        // same allowed release can be retried (sequence equality + same SHA-256).
        val envelope = ManifestFixture(sequence = 2).build()
        val stored = StoredUpdateState(
            sequence = 2,
            manifestSha256 = UpdateManifestParser.sha256Hex(envelope),
        )
        val result = gate(envelope, stored)
        assertTrue(result.retry)
    }

    // ===== single hand-off and session routing =====

    @Test
    fun duplicateHandoffIsIgnored() {
        val flight = SingleFlight()
        assertTrue(flight.tryEnter())
        assertTrue(flight.inFlight)
        assertFalse(flight.tryEnter())
        flight.exit()
        assertTrue(flight.tryEnter())
    }

    @Test
    fun resultsAreBoundToTheirSession() {
        assertTrue(SessionRouting.accepts(7, 7))
        assertFalse(SessionRouting.accepts(7, 8))
        // Unknown session ids (older callbacks) are not discarded.
        assertTrue(SessionRouting.accepts(7, null))
        assertTrue(SessionRouting.accepts(null, 8))
    }

    // ===== pending permission continuation =====

    @Test
    fun pendingIsRestoredOnlyBeforeTheTargetVersion() {
        assertTrue(PendingRestoreRules.shouldRestore(26, 25, paused = false))
        assertFalse(PendingRestoreRules.shouldRestore(26, 26, paused = false))
        assertFalse(PendingRestoreRules.shouldRestore(26, 27, paused = false))
    }

    @Test
    fun pendingIsNotRestoredWhilePaused() {
        assertFalse(PendingRestoreRules.shouldRestore(26, 25, paused = true))
    }
}
