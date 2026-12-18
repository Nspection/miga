package org.miga.android.update

import java.io.File
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class UpdateConsentTest {
    @get:Rule val folder = TemporaryFolder()
    private val bytes = byteArrayOf(1, 2, 3, 4)
    private val size = bytes.size.toLong()
    private val sha = UpdateManifestParser.sha256Hex(bytes)
    private val cached by lazy { folder.newFile("update.apk").apply { writeBytes(bytes) } }
    private var currentKey: String? = "offer-a"
    private var downloads = 0

    private suspend fun resolve(
        consent: UpdateConsent,
        artifact: File? = null,
        expectedKey: String? = "offer-a",
        hash: (File) -> String = UpdateNetwork::hashFile,
    ) = UpdateCachedArtifact.resolve(
        artifact = artifact,
        cached = cached,
        size = size,
        sha256 = sha,
        hash = hash,
        consent = consent,
        expectedOfferKey = expectedKey,
        currentOfferKey = { currentKey },
        download = {
            downloads++
            cached.apply { writeBytes(bytes) }
        },
    )

    @Test
    fun offlineCheckAfterFallbackImportRequiresNewCheckAndDismissesToIdle() {
        val offline = UpdateRecovery(verified = true, local = false, currentOfferKey = null)
        assertEquals(UpdateRecovery.Retry.CHECK, offline.retry(null, hasArtifact = true))
        assertEquals(UpdateRecovery.Retry.CHECK, offline.retry("offer-a", hasArtifact = true))
        assertEquals(UpdateStage.IDLE, offline.dismissStage)

        val refreshed = UpdateRecovery(verified = true, local = false, currentOfferKey = "offer-b")
        assertEquals(UpdateRecovery.Retry.IGNORE, refreshed.retry("offer-a", hasArtifact = true))
        assertEquals(UpdateRecovery.Retry.INSTALL_ONLY, refreshed.retry("offer-b", hasArtifact = true))
        assertEquals(UpdateStage.AVAILABLE, refreshed.dismissStage)

        val local = UpdateRecovery(verified = true, local = true, currentOfferKey = null)
        assertEquals(UpdateRecovery.Retry.INSTALL_ONLY, local.retry(null, hasArtifact = true))
        assertEquals(UpdateStage.AVAILABLE, local.dismissStage)
    }

    @Test
    fun missingAfterInstallPromptNeedsExplicitDownloadConsent() = runBlocking {
        assertTrue(UpdateCachedArtifact.matches(cached, size, sha, UpdateNetwork::hashFile))
        assertTrue(cached.delete())
        assertNull(resolve(UpdateConsent.INSTALL_ONLY))
        assertEquals(0, downloads)
        assertEquals(cached, resolve(UpdateConsent.DOWNLOAD_AND_INSTALL))
        assertEquals(1, downloads)
    }

    @Test
    fun sameSizeCorruptionOfRememberedArtifactCannotTriggerDownloadOnInstallOrRetry() = runBlocking {
        assertTrue(UpdateCachedArtifact.matches(cached, size, sha, UpdateNetwork::hashFile))
        cached.writeBytes(byteArrayOf(4, 3, 2, 1))
        assertNull(resolve(UpdateConsent.INSTALL_ONLY, artifact = cached))
        assertNull(resolve(UpdateConsent.INSTALL_ONLY))
        assertEquals(0, downloads)
        assertEquals(cached, resolve(UpdateConsent.DOWNLOAD_AND_INSTALL))
        assertEquals(1, downloads)
        assertEquals(sha, UpdateNetwork.hashFile(cached))
    }

    @Test
    fun intactCacheSkipsDownloadForEitherConsent() = runBlocking {
        assertEquals(cached, resolve(UpdateConsent.INSTALL_ONLY))
        assertEquals(cached, resolve(UpdateConsent.DOWNLOAD_AND_INSTALL, artifact = cached))
        assertEquals(0, downloads)
    }

    @Test
    fun changedOrAbsentOfferCannotReuseConsent() = runBlocking {
        currentKey = "offer-b"
        assertNull(resolve(UpdateConsent.INSTALL_ONLY, artifact = cached))
        assertTrue(cached.delete())
        assertNull(resolve(UpdateConsent.DOWNLOAD_AND_INSTALL))
        currentKey = null
        assertNull(resolve(UpdateConsent.DOWNLOAD_AND_INSTALL))
        assertNull(resolve(UpdateConsent.DOWNLOAD_AND_INSTALL, expectedKey = null))
        assertEquals(0, downloads)
    }

    @Test
    fun offerChangeDuringHashCheckStopsDownload() = runBlocking {
        cached.writeBytes(byteArrayOf(4, 3, 2, 1))
        assertNull(resolve(UpdateConsent.DOWNLOAD_AND_INSTALL, hash = {
            currentKey = "offer-b"
            UpdateNetwork.hashFile(it)
        }))
        assertEquals("offer-b", currentKey)
        assertEquals(0, downloads)
    }
}
