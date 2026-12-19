package org.miga.android.update

import androidx.compose.runtime.saveable.SaverScope
import java.io.IOException
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateSourceRecoveryTest {
    private val site = UpdateSource(UpdateSourceKind.SITE, "https://site.example.org", UpdateSourcePriority.SELECTED, "qa")
    private val official = UpdateSource(UpdateSourceKind.OFFICIAL, "https://miga.example.org", UpdateSourcePriority.SELECTED, "qa")

    @Test fun rotationRestoresExactDraftButNeverPermissionToSave() {
        val input = "  https://Site.example.org:443/ "
        for (phase in DraftPhase.entries) {
            val saved = with(sourceDraftSaver) { SaverScope { true }.save(SourceDraft(input, phase)) }
            val restored = requireNotNull(sourceDraftSaver.restore(requireNotNull(saved)))
            assertEquals(input, restored.address)
            assertFalse(restored.canSave)
            val expected = when (phase) {
                DraftPhase.CHECKING, DraftPhase.CHECKED -> DraftPhase.INTERRUPTED
                DraftPhase.SAVING -> DraftPhase.UNCONFIRMED
                else -> phase
            }
            assertEquals(expected, restored.phase)
        }
        assertTrue(SourceDraft(input, DraftPhase.CHECKED).canSave)
    }

    @Test fun failedSaveOrResetReadsBackPreviousChoiceAndAllowsRetry() = runBlocking {
        for ((old, target) in listOf(site to official, official to site)) {
            var disk = old
            var reads = 0
            var writes = 0
            suspend fun attempt() = persistSource(target.kind, target.origin, { reads++; disk }) {
                if (++writes == 1) throw IOException("disk full")
                disk = target
            }
            val failure = attempt()
            assertEquals(2, reads)
            assertFalse(failure.saved)
            assertEquals(old, failure.actual)
            assertTrue(attempt().saved)
            assertEquals(target, disk)
            assertEquals(2, writes)
        }
    }

    @Test fun simultaneousRequestsAndLostAcknowledgementCommitOnlyOnce() = runBlocking {
        val flight = UpdateCheckFlight()
        var disk = official
        var writes = 0
        val requests = List(2) {
            async {
                flight.serialized {
                    persistSource(site.kind, "https://Site.example.org:443/", { disk }) {
                        writes++
                        yield()
                        disk = site
                        throw IOException("lost acknowledgement")
                    }
                }
            }
        }
        for (request in requests) assertTrue(request.await().saved)
        assertEquals(1, writes)
    }

    @Test fun unreadableResultNeverReportsSuccessOrBlindlyRepeatsTheWrite() = runBlocking {
        var disk = site
        var readable = true
        var writes = 0
        suspend fun attempt() = persistSource(official.kind, official.origin, {
            if (!readable) throw IOException()
            disk
        }) {
            writes++
            disk = official
            readable = false
        }
        val result = attempt()
        assertNull(result.actual)
        assertFalse(result.saved)
        assertFalse(attempt().saved)
        readable = true
        assertTrue(attempt().saved)
        assertEquals(1, writes)
    }
}
