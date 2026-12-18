package org.miga.android

import java.net.SocketTimeoutException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AdminSiteSyncTest {
    @Test fun mirrorSourceIsFixedAndOriginAndChannelAreValidated() {
        val body = JSONObject().put("origin", "https://example.org").put("channel", "qa")
            .put("upstream", "https://other.example")
        assertEquals(listOf("sync", "--origin", "https://example.org", "--channel", "qa",
            "--upstream", "https://45.90.16.221"), mirrorArguments(body))
        assertTrue(runCatching { mirrorArguments(body.put("channel", "custom")) }.isFailure)
        body.put("channel", "stable")
        for (invalid in listOf("http://example.org", "https://user:pass@example.org", "https://example.org/path"))
            assertTrue(runCatching { mirrorArguments(body.put("origin", invalid)) }.isFailure)
    }

    private val origin = "https://example.org"
    private val identity = VpnIdentity("new.example.org", "A".repeat(43))
    private val storage = MemoryStorage()
    private val journal = SiteSyncJournal(storage, identity) { null }
    private fun status() = JSONObject().put("configured", true).put("enabled", true)
        .put("origin", origin).put("channel", "qa")

    @Test fun lostReplyAndDisabledSiteNeverTriggerASecondPublication() = runBlocking {
        var current = status()
        val launches = mutableListOf<SiteSyncRequest>()
        val sync = MirrorSync(journal, { current }, {
            launches += it
            throw SocketTimeoutException()
        }, { error("unexpected recovery") })
        assertTrue(runCatching { sync.startConfirmed(origin, "qa") }.exceptionOrNull() is SocketTimeoutException)
        val saved = checkNotNull(journal.read())
        assertEquals(launches.single(), saved.request)
        current = status().put("enabled", false)
        val restored = MirrorSync(SiteSyncJournal(storage, identity) { null }, { current }, {
            launches += it
            VpsLifecycleReceipt.SUCCEEDED
        }, { id ->
            assertEquals(saved.request.id, id.toString().replace("-", ""))
            VpsLifecycleReceipt.NOT_STARTED
        })
        assertEquals(VpsLifecycleReceipt.NOT_STARTED, restored.checkResult(saved))
        assertNull(journal.read())
        assertTrue(runCatching { restored.checkResult(saved) }.isFailure)
        for ((key, value) in listOf("enabled" to false, "configured" to false, "origin" to "https://other.org",
                "channel" to "stable")) {
            current = status().put(key, value)
            assertTrue(runCatching { restored.startConfirmed(origin, "qa") }.isFailure)
            assertNull(journal.read())
        }
        assertEquals(1, launches.size)
        current = status()
        assertEquals(VpsLifecycleReceipt.SUCCEEDED, restored.startConfirmed(origin, "qa"))
        assertNotEquals(saved.request.id, launches.last().id)
        assertNull(journal.read())
    }

    @Test fun busyAndUnknownRemainPendingUntilResolution() = runBlocking {
        val request = journal.begin(origin, "qa", status())
        var result = VpsLifecycleReceipt.BUSY
        val sync = MirrorSync(journal, { status() }, { error("unexpected publication") }, {
            assertEquals(request.operationId, it)
            result
        })
        val saved = checkNotNull(journal.read())
        assertEquals(VpsLifecycleReceipt.BUSY, sync.checkResult(saved))
        assertTrue(runCatching { journal.acknowledgeUnknown(saved) }.isFailure)
        assertTrue(runCatching { journal.begin(origin, "qa", status()) }.isFailure)
        result = VpsLifecycleReceipt.UNKNOWN
        assertEquals(result, sync.checkResult(saved))
        val unknown = checkNotNull(journal.read())
        assertTrue(unknown.unknown)
        assertTrue(runCatching { journal.acknowledgeUnknown(saved) }.isFailure)
        result = VpsLifecycleReceipt.SUCCEEDED
        assertEquals(result, sync.checkResult(unknown))
        assertNull(journal.read())
        val next = journal.begin(origin, "qa", status())
        assertTrue(runCatching { journal.acknowledgeUnknown(unknown) }.isFailure)
        journal.record(next, VpsLifecycleReceipt.UNKNOWN)
        journal.acknowledgeUnknown(checkNotNull(journal.read()))
        assertNull(journal.read())
    }

    @Test fun stoppedWaitKeepsOriginalIdForRecovery() = runBlocking {
        val started = CompletableDeferred<SiteSyncRequest>()
        val sync = MirrorSync(journal, { status() }, {
            started.complete(it)
            kotlinx.coroutines.awaitCancellation()
        }, {
            assertEquals(started.await().operationId, it)
            VpsLifecycleReceipt.FAILED
        })
        val waiting = launch { sync.startConfirmed(origin, "qa") }
        started.await()
        waiting.cancelAndJoin()
        assertEquals(VpsLifecycleReceipt.FAILED, sync.checkResult(checkNotNull(journal.read())))
        assertNull(journal.read())
    }

    @Test fun upgradeFrom1341PreservesAndBlocksLegacyGrantEvenWhenHostChanged() = runBlocking {
        // 967b490, versionCode 30: miga_admin_profiles[installation] and decrypted ProtectedFiles value.
        val profile = """{"host":"old.example.org","port":4567,"installation":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA","pin":"dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd","grant":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}"""
        val entry = """{"id":"cccccccccccccccccccccccccccccccc","body":"{\"actor\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\",\"origin\":\"https://example.org\",\"channel\":\"qa\",\"upstream\":\"https://45.90.16.221\"}","executorRestarted":false}"""
        val binding = "A".repeat(43) + "/" + "b".repeat(32)
        assertEquals("4350544d-880a-3f37-b139-15f4e6d64460", siteSyncReference(binding))
        storage.put(binding, entry)
        fun upgraded(server: VpnIdentity = identity) = SiteSyncJournal(storage, server) { key ->
            profile.takeIf { key == identity.publicKey }
        }
        val migrated = upgraded()
        val old = checkNotNull(migrated.read())
        assertTrue(old.legacy)
        assertNull(upgraded(identity.copy(publicKey = "B".repeat(43))).read())
        var calls = 0
        val sync = MirrorSync(migrated, { status() }, { calls++; VpsLifecycleReceipt.SUCCEEDED },
            { calls++; VpsLifecycleReceipt.NOT_STARTED })
        assertTrue(runCatching { sync.startConfirmed(origin, "qa") }.isFailure)
        assertTrue(runCatching { sync.checkResult(old) }.isFailure)
        assertEquals(old, upgraded().read())
        assertEquals(0, calls)
        migrated.acknowledgeUnknown(old)
        assertEquals(entry, storage.read(binding))
        assertNull(upgraded().read())
        assertEquals(0, calls)
        assertEquals(VpsLifecycleReceipt.SUCCEEDED, sync.startConfirmed(origin, "qa"))
        assertEquals(1, calls)
        storage.put(binding, entry.replace("c".repeat(32), "e".repeat(32)))
        assertTrue(checkNotNull(upgraded().read()).legacy)
    }

    private class MemoryStorage : SiteSyncStorage {
        private val entries = mutableMapOf<String, String>()
        override fun read(binding: String) = entries[binding]
        override fun put(binding: String, raw: String) { entries[binding] = raw }
        override fun clear(binding: String) { entries.remove(binding) }
    }
}
