package org.miga.android.update

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.miga.android.BuildConfig

class UpdateGatingTest {
    @Test fun selectedApkIsBoundedByTheSignedSize() {
        val data = ByteArray(20000) { it.toByte() }
        for (size in listOf(10000, 20000, 30000)) {
            val input = data.inputStream()
            val output = java.io.ByteArrayOutputStream()
            val failure = runCatching { copySelectedApk(input, output, size.toLong()) }.exceptionOrNull()
            if (size == data.size) {
                assertNull(failure)
                assertTrue(data.contentEquals(output.toByteArray()))
            } else {
                assertEquals(UpdateCodes.SIZE, (failure as UpdateException).code)
                assertEquals(minOf(size, data.size), output.size())
                assertEquals(maxOf(0, data.size - size - 1), input.available())
            }
        }
    }

    @Test fun localStandGatingDoesNotDependOnDebugBuild() {
        // The unit-test variant is a debug build (BuildConfig.DEBUG == true). Without the explicit
        // gradle property -PmigaUpdateLocalSource=true the stand must stay hidden.
        assertTrue(BuildConfig.DEBUG)
        assertFalse(BuildConfig.UPDATE_LOCAL_SOURCE)
        assertFalse(BuildConfigBinding.localSourceEnabled())
        assertEquals(BuildConfig.UPDATE_LOCAL_SOURCE, BuildConfigBinding.localSourceEnabled())
    }

    private fun downloadError(code: String? = UpdateCodes.FETCH, manifest: Boolean = true) = UpdateUiState(
        stage = UpdateStage.FAILED, failurePhase = UpdateFailurePhase.BEFORE_INSTALL,
        errorCode = code, fallbackManifestAvailable = manifest,
    )

    @Test fun fallbackIsOnlyOfferedForDownloadErrorsWithAVerifiedManifest() {
        val withManifest = downloadError()
        assertTrue(UpdateFallback.visible(withManifest))
        assertTrue(UpdateFallback.canInstall(withManifest))

        val withoutManifest = downloadError(manifest = false)
        assertTrue(UpdateFallback.visible(withoutManifest))
        assertFalse(UpdateFallback.canInstall(withoutManifest))

        listOf(UpdateCodes.FETCH, UpdateCodes.SOURCE_UNREACHABLE, UpdateCodes.TLS,
            UpdateCodes.STORAGE, UpdateCodes.STORAGE_SPACE, UpdateCodes.SIZE, UpdateCodes.HASH, UpdateCodes.APK_IDENTITY,
            UpdateCodes.APK_SIGNER).forEach { code ->
            assertTrue("$code should allow fallback", UpdateFallback.visible(downloadError(code)))
        }
    }

    @Test fun missingSiteManifestOffersImportOnlyAfterDownloadFailureWithRetainedAuthorization() {
        val failedDownload = downloadError(UpdateCodes.NO_MANIFEST)
        assertTrue(UpdateFallback.visible(failedDownload))
        assertTrue(UpdateFallback.canInstall(failedDownload))

        val denied = listOf(
            failedDownload.copy(fallbackManifestAvailable = false),
            failedDownload.copy(failurePhase = UpdateFailurePhase.CHECK),
            failedDownload.copy(failurePhase = UpdateFailurePhase.INSTALL),
            failedDownload.copy(stage = UpdateStage.DOWNLOADING),
            failedDownload.copy(errorCode = UpdateCodes.ENVELOPE),
            failedDownload.copy(errorCode = UpdateCodes.REVOKED),
            failedDownload.copy(errorCode = UpdateCodes.KEY_REVOKED),
            failedDownload.copy(errorCode = UpdateCodes.REVOKED_OFFERED),
            failedDownload.copy(errorCode = UpdateCodes.FALLBACK_MISMATCH),
        )
        for (state in denied) {
            assertFalse(UpdateFallback.visible(state))
            assertFalse(UpdateFallback.canInstall(state))
        }
    }

    @Test fun fallbackIsNotOfferedForCheckErrorsOrInstallFailures() {
        assertFalse(UpdateFallback.visible(downloadError().copy(stage = UpdateStage.AVAILABLE)))
        assertFalse(UpdateFallback.visible(downloadError().copy(failurePhase = UpdateFailurePhase.CHECK)))
        assertFalse(UpdateFallback.visible(downloadError().copy(failurePhase = UpdateFailurePhase.INSTALL)))
        assertFalse(UpdateFallback.visible(downloadError(UpdateCodes.CANCELLED)))
        assertFalse(UpdateFallback.visible(downloadError("UPD_OTHER")))
    }

    private fun state(
        stage: UpdateStage = UpdateStage.AVAILABLE,
        phase: UpdateFailurePhase? = null,
        manual: Boolean = true,
        checkId: Long = 2L,
    ) = UpdateUiState(stage = stage, failurePhase = phase, manualCheck = manual, checkId = checkId)

    @Test fun manualAvailableResultScrollsOnceAndOnlyWhileVisible() {
        val available = state()
        assertEquals(2L, UpdateManualResult.scrollTarget(available, pageVisible = true, handledId = 0L))
        assertNull(UpdateManualResult.scrollTarget(available, pageVisible = true, handledId = 2L))
        assertNull(UpdateManualResult.scrollTarget(available, pageVisible = false, handledId = 0L))
        assertNull(UpdateManualResult.scrollTarget(state(manual = false), pageVisible = true, handledId = 0L))
        assertNull(UpdateManualResult.scrollTarget(state(checkId = 0L), pageVisible = true, handledId = 0L))
        assertTrue(UpdateManualResult.shouldConsumeAway(available, pageVisible = false, handledId = 0L))
        assertFalse(UpdateManualResult.shouldConsumeAway(available, pageVisible = true, handledId = 0L))
    }

    @Test fun manualNoUpdateShowsToastWithoutScrolling() {
        val none = state(stage = UpdateStage.NO_UPDATE)
        assertNull(UpdateManualResult.scrollTarget(none, pageVisible = true, handledId = 0L))
        assertTrue(UpdateManualResult.shouldToastNoUpdate(none, pageVisible = true, handledId = 0L))
        assertFalse(UpdateManualResult.shouldToastNoUpdate(none, pageVisible = true, handledId = 2L))
        assertFalse(UpdateManualResult.shouldToastNoUpdate(none, pageVisible = false, handledId = 0L))
        assertFalse(UpdateManualResult.shouldToastNoUpdate(state(stage = UpdateStage.NO_UPDATE, manual = false),
            pageVisible = true, handledId = 0L))
    }

    @Test fun backgroundChecksAndCheckErrorsNeverTriggerScroll() {
        val automatic = state(stage = UpdateStage.AVAILABLE, manual = false)
        assertNull(UpdateManualResult.scrollTarget(automatic, pageVisible = true, handledId = 0L))
        val failedCheck = state(stage = UpdateStage.FAILED, phase = UpdateFailurePhase.CHECK)
        assertNull(UpdateManualResult.scrollTarget(failedCheck, pageVisible = true, handledId = 0L))
        assertTrue(UpdateManualResult.isCheckFailure(failedCheck))
        assertTrue(UpdateManualResult.shouldConsumeCheckFailure(failedCheck, handledId = 0L))
        assertFalse(UpdateManualResult.shouldConsumeCheckFailure(failedCheck, handledId = 2L))
        assertFalse(UpdateManualResult.shouldConsumeCheckFailure(
            state(stage = UpdateStage.FAILED, phase = UpdateFailurePhase.BEFORE_INSTALL), handledId = 0L))
    }

    @Test fun freshStateStartsIdleWithoutManualMarkersOrFallback() {
        val initial = UpdateUiState()
        assertEquals(0L, initial.checkId)
        assertFalse(initial.manualCheck)
        assertFalse(initial.fallbackManifestAvailable)
    }
}
