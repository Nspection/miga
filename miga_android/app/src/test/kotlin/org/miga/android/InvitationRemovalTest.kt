package org.miga.android

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class InvitationRemovalTest {
    @Test
    fun returningPeerRequiresTheStoredRouteBindingAndKeepsItsIdentityAfterRestart() = runBlocking {
        for (transit in listOf(false, true)) {
            val primary = "192.0.2.1"
            val peer = "192.0.2.2"
            val binding = "a".repeat(64)
            val route = JSONObject().put("id", "route").put("binding", binding)
                .put(if (transit) "target_ip" else "mirror_ip", peer)
            val record = JSONObject().put("row", route).put("peer_operation", "stable-peer-operation")
            val card = AdministrationCard("trusted", VpnIdentity(peer, "peer-key"), emptyList(), emptyList())
            val replacement = card.copy(id = "replacement", identity = VpnIdentity(peer, "replaced-key"))
            val verified = JSONObject().put("found", true).put("id", "route").put("binding", binding)
                .put("mode", if (transit) "target" else "mirror").put("revision", 7)
                .put("target_ip", if (transit) peer else primary).put("mirror_ip", if (transit) primary else peer)
            var committed: String? = null
            assertNull(removalPeerCandidate(record, emptyList()))
            assertEquals(card, removalPeerCandidate(record, listOf(card)))
            assertFalse(confirmRemovalPeer(record, replacement, JSONObject(verified.toString())
                .put("binding", "b".repeat(64)), primary) { committed = record.toString() })
            assertNull(committed)
            rememberPrimaryRemovalFailure(record, AdministrationError("permission_denied"))
            assertTrue(confirmRemovalPeer(record, card, verified, primary) { committed = record.toString() })
            val resumed = JSONObject(checkNotNull(committed))
            assertEquals("stable-peer-operation", resumed.getString("peer_operation"))
            assertEquals(7, resumed.getInt("peer_revision"))
            assertNull(removalPeerCandidate(resumed, listOf(replacement)))
            assertEquals(card, removalPeerCandidate(resumed, listOf(card, replacement)))
            assertTrue(resumed.flag("primary_denied"))
            resumed.put("peer_closed", true)
            assertEquals("Доступ закрыт на втором сервере. Нет подтверждённых прав на основном сервере.",
                primaryRemovalStatus(resumed))
            assertThrows(AdministrationError::class.java) {
                rememberPrimaryRemovalFailure(resumed, AdministrationError("revision_conflict"))
            }
        }
    }

    @Test
    fun waitingRemovalsRemainVisibleAndClosedRemovalsHideOnlyTheirOwnRows() {
        val direct = JSONObject().put("id", "same").put("name", "Tablet")
        val route = JSONObject(direct.toString()).put("protocol", "miga")
        val other = JSONObject(direct.toString()).put("id", "other")
        val removal = JSONObject().put("row", route)
        assertEquals(listOf(other, route), withInvitationRemovals(listOf(other), listOf(removal)))
        assertEquals(listOf(direct, other), withInvitationRemovals(listOf(direct, route, other),
            listOf(removal.put("closed", true))))
    }

    @Test
    fun heldMirrorDoesNotDelayAfterLocalClosureOrAnotherInvitation() = runBlocking {
        for (bFirst in listOf(false, true)) withTimeout(5000) {
            val route = JSONObject().put("id", "a").put("protocol", "awg31")
            val ordinary = JSONObject().put("id", "b")
            val initialRows = listOf(route, ordinary)
            val journal = linkedMapOf(
                "a" to JSONObject().put("operation", "a").put("row", route),
                "b" to JSONObject().put("operation", "b").put("row", ordinary),
            )
            val hidden = mutableSetOf<String>()
            val complete = mutableSetOf<String>()
            val mirrorRequested = CompletableDeferred<Unit>()
            val mirrorReply = CompletableDeferred<Unit>()
            val allowB = CompletableDeferred<Unit>()
            val startedB = CompletableDeferred<Unit>()
            val completedB = CompletableDeferred<Unit>()
            val server = "test-$bFirst"
            var localWrites = 0

            suspend fun publish(record: JSONObject, done: Boolean): Boolean {
                val row = record.getJSONObject("row")
                val id = row.getString("id")
                if (record.flag("closed")) hidden += removalKey(row)
                if (done) {
                    journal.remove(id)
                    complete += id
                    assertFalse(withInvitationRemovals(initialRows, journal.values.toList(), hidden)
                        .any { removalKey(it) == removalKey(row) })
                    if (id == "b") completedB.complete(Unit)
                } else journal[id] = record
                return true
            }
            suspend fun stepA(record: JSONObject, publish: suspend () -> Unit): Boolean {
                if (!record.flag("closed")) localWrites++
                beforeMirrorCleanup(record, true, publish)
                mirrorRequested.complete(Unit)
                mirrorReply.await()
                return true
            }
            fun startA() = launch { runInvitationRemoval(server, journal.getValue("a"), ::stepA, ::publish) }
            fun startB() = launch {
                runInvitationRemoval(server, journal.getValue("b"), advance = { record, _ ->
                    startedB.complete(Unit)
                    allowB.await()
                    record.put("closed", true)
                    true
                }, publish = ::publish)
            }
            val b = if (bFirst) startB().also { startedB.await() } else null
            val a = startA()
            mirrorRequested.await()
            assertTrue(journal.getValue("a").flag("closed"))
            assertTrue(journal.getValue("a").getString("status").contains("Ждём подтверждения"))
            assertEquals(listOf(ordinary), withInvitationRemovals(initialRows, journal.values.toList(), hidden))
            assertFalse(mirrorReply.isCompleted)
            val duplicate = startA()
            yield()
            assertEquals(1, localWrites)
            duplicate.cancelAndJoin()

            val other = b ?: startB()
            allowB.complete(Unit)
            completedB.await()
            other.join()
            assertEquals(setOf("b"), complete)
            assertTrue(withInvitationRemovals(initialRows, journal.values.toList(), hidden).isEmpty())
            assertFalse(a.isCompleted)

            // Restore A from its last persisted state while its mirror is unavailable.
            a.cancelAndJoin()
            val restored = startA()
            yield()
            mirrorReply.complete(Unit)
            restored.join()
            assertEquals(setOf("a", "b"), complete)
            assertEquals(1, localWrites)
            assertTrue(journal.isEmpty())
        }
    }
}
